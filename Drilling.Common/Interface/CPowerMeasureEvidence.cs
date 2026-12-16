using System.Globalization;
using System.Threading.Channels;

namespace Drilling.Common.Interface;

/// <summary>An observed point, not a universal optical transfer coefficient. Attempt is null for a table point.</summary>
public sealed record ST_POWER_MEASURE_REFERENCE(int? Attempt, double Angle, double Power);

/// <summary>The unchanged controller's proposed next position. It does not prove that an ATT move occurred.</summary>
public sealed record ST_POWER_CORRECTION_DECISION(
    string Method, ST_POWER_MEASURE_REFERENCE Reference1, ST_POWER_MEASURE_REFERENCE? Reference2,
    double? SlopeWPerDegree, double RawNextAngle, double NextAngle, double CurrentAngle,
    double? ProbeStep, string Detail)
{
    public double RequestedDeltaAngle => NextAngle - CurrentAngle;
    public bool WasClamped => RawNextAngle != NextAngle;
    public string SlopeRole => !SlopeWPerDegree.HasValue ? "UNAVAILABLE"
        : SlopeRoleOverride ?? (Method is "BRACKET" or "SECANT" ? "ANGLE_ESTIMATE" : "OBSERVATION_ONLY");
    public string? SlopeRoleOverride { get; init; }
}

/// <summary>Immutable evidence captured at a control boundary; actual position is observed before measurement.</summary>
public sealed record ST_POWER_MEASURE_TRACE(
    string RunId, long Sequence, DateTimeOffset AtUtc, double ElapsedMs, string Origin,
    int HeadNo, int PowerMeterNo, int Attempt, string Event, double TargetPower, double Tolerance, string Detail)
{
    public double? RequestedAngle { get; init; }
    public double? ActualAngle { get; init; }
    public ST_POWER_MEASURE_SAMPLE? Measurement { get; init; }
    public ST_POWER_CORRECTION_DECISION? Decision { get; init; }
    public ST_POWER_MEASURE_START? Start { get; init; }
    public string ReferenceAngleBasis { get; init; } = "ACTUAL_READBACK";
}

/// <summary>Shared field values for station diagnostics and the readable power log; no device reads or commands.</summary>
public static class CPowerMeasureEvidence
{
    public const string SchemaVersion = "12.11.0";
    public static IReadOnlyList<string> FieldNames { get; } = Array.AsReadOnly(new[]
    {
        "SchemaVersion", "RunId", "Sequence", "TimestampUtc", "Elapsed_ms", "Recipe", "Origin", "Head", "Sensor", "Simulation",
        "Event", "Attempt", "Target_W", "Tolerance_W", "Requested_ATT_deg", "Actual_ATT_deg", "Power_W", "Diff_W", "Result", "Readings_W",
        "Method", "Ref1_Attempt", "Ref1_ATT_deg", "Ref1_W", "Ref2_Attempt", "Ref2_ATT_deg", "Ref2_W", "Ref_Delta_deg", "Ref_Delta_W",
        "Slope_W_per_deg", "RawNext_ATT_deg", "Next_ATT_deg", "RequestedDelta_ATT_deg", "Clamped", "ProbeStep_deg", "TableSource", "Detail", "LastReadCompletedUtc", "SlopeRole", "ReferenceAngleBasis"
    });

    public static double? Slope(ST_POWER_MEASURE_REFERENCE first, ST_POWER_MEASURE_REFERENCE? second)
    {
        if (second is null || second.Angle == first.Angle) return null;
        var value = (second.Power - first.Power) / (second.Angle - first.Angle);
        return double.IsFinite(value) ? value : null;
    }

    // Retain the old field-projection API for callers; neither alias writes a CSV file.
    public static IReadOnlyList<string> CsvHeaders => FieldNames;
    public static IReadOnlyList<string> CsvValues(ST_POWER_MEASURE_TRACE trace, string recipeId, bool simulation)
        => FieldValues(trace, recipeId, simulation);

    public static IReadOnlyList<string> FieldValues(ST_POWER_MEASURE_TRACE trace, string recipeId, bool simulation)
    {
        var decision = trace.Decision;
        var first = decision?.Reference1 ?? trace.Start?.Reference1;
        var second = decision?.Reference2 ?? trace.Start?.Reference2;
        object?[] fields =
        [
            SchemaVersion, trace.RunId, trace.Sequence, trace.AtUtc.ToString("O", CultureInfo.InvariantCulture), trace.ElapsedMs,
            recipeId, trace.Origin, trace.HeadNo, trace.PowerMeterNo, simulation, trace.Event, trace.Attempt, trace.TargetPower, trace.Tolerance,
            trace.RequestedAngle, trace.ActualAngle, trace.Measurement?.Power, trace.Measurement?.Error, trace.Measurement?.Result,
            trace.Measurement is { } measured ? string.Join('|', measured.Readings.Select(Number)) : null,
            decision?.Method ?? trace.Start?.Kind, first?.Attempt, first?.Angle, first?.Power, second?.Attempt, second?.Angle, second?.Power,
            first is not null && second is not null ? second.Angle - first.Angle : null,
            first is not null && second is not null ? second.Power - first.Power : null,
            decision?.SlopeWPerDegree ?? trace.Start?.SlopeWPerDegree, decision?.RawNextAngle, decision?.NextAngle,
            decision?.RequestedDeltaAngle, decision?.WasClamped, decision?.ProbeStep, trace.Start?.SourcePath, trace.Detail,
            trace.Measurement?.MeasuredAtUtc?.ToString("O", CultureInfo.InvariantCulture),
            decision?.SlopeRole ?? (trace.Start is { } start ? start.SlopeWPerDegree.HasValue ? "TABLE_INTERPOLATION" : "UNAVAILABLE" : null),
            trace.ReferenceAngleBasis
        ];
        return Array.AsReadOnly(fields.Select(value => value switch
        {
            null => "", double number => Number(number), bool flag => flag ? "true" : "false",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
        }).ToArray());
    }

    public static string Format(ST_POWER_MEASURE_TRACE trace, string recipeId, bool simulation)
    {
        var values = FieldValues(trace, recipeId, simulation);
        // Raw readings remain in the dedicated power log. Keep general station messages short.
        return string.Join("; ", FieldNames.Select((name, index) => (name, value: values[index]))
            .Where(pair => pair.name != "Readings_W" && pair.value.Length > 0)
            .Select(pair => pair.name + "=" + pair.value.Replace("\r", "\\r").Replace("\n", "\\n")));
    }

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}

/// <summary>
/// Best-effort live delivery. A slow disk must not hold the control/OFF path.
/// The service snapshot and detailed report remain the complete evidence store.
/// </summary>
public sealed class CPowerMeasureEvidenceWriter
{
    private sealed record Delivery(ST_POWER_MEASURE_TRACE? Trace, string? State = null, string? Message = null);
    private readonly Channel<Delivery> _queue;
    private readonly Action<string, string>? _stateSink;
    private readonly Task _completion;
    private int _dropped, _sinkFailures;
    public int DroppedCount => Volatile.Read(ref _dropped);
    public int SinkFailureCount => Volatile.Read(ref _sinkFailures);
    public bool DrainTimedOut { get; private set; }

    public CPowerMeasureEvidenceWriter(Action<ST_POWER_MEASURE_TRACE> sink, int capacity = 256, Action<string, string>? stateSink = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        _stateSink = stateSink;
        _queue = Channel.CreateBounded<Delivery>(new BoundedChannelOptions(capacity)
        { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
        _completion = Task.Run(async () =>
        {
            await foreach (var entry in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    if (entry.Trace is { } trace) sink(trace);
                    else _stateSink?.Invoke(entry.State!, entry.Message!);
                }
                catch { Interlocked.Increment(ref _sinkFailures); }
            }
        });
    }

    public void Enqueue(ST_POWER_MEASURE_TRACE entry)
    {
        if (!_queue.Writer.TryWrite(new(entry))) Interlocked.Increment(ref _dropped);
    }

    public void EnqueueState(string state, string message)
    {
        if (!_queue.Writer.TryWrite(new(null, state, message))) Interlocked.Increment(ref _dropped);
    }

    /// <summary>Called after device cleanup. A stalled sink may continue in the background after the bounded wait.</summary>
    public async Task<bool> CompleteAsync(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan) throw new ArgumentOutOfRangeException(nameof(timeout));
        _queue.Writer.TryComplete();
        try { await _completion.WaitAsync(timeout).ConfigureAwait(false); return true; }
        catch (TimeoutException) { DrainTimedOut = true; return false; }
    }
}
