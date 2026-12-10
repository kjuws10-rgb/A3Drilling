using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Drilling.Common.Interface;

namespace Drilling.File.PowerTable;

/// <summary>One append-only power-correction CSV for all execution modes and sources.</summary>
public static class CPowerUnifiedLogFile
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);
    private static readonly string[] AdditionalHeaders =
    [
        "RecordKind", "ExecutionMode", "Trigger", "RunStartedUtc", "BatchCapturedUtc", "HeadState",
        "Settle_ms", "MeasureCount", "Interval_ms", "MaxAttempts", "Cooling_ms", "Source", "ToleranceMode"
    ];

    public static IReadOnlyList<string> CsvHeaders { get; } = Array.AsReadOnly(
        CPowerMeasureEvidence.CsvHeaders.Concat(AdditionalHeaders).ToArray());

    private static readonly IReadOnlyDictionary<string, int> Columns = CsvHeaders
        .Select((name, index) => (name, index)).ToDictionary(item => item.name, item => item.index, StringComparer.Ordinal);

    public static string GetPath(string configRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configRoot);
        var directory = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(configRoot)))
            ?? throw new ArgumentException("Config 상위 폴더를 확인할 수 없습니다.", nameof(configRoot));
        return Path.Combine(directory, "Log", "PowerMeasure", "PowerCorrection.csv");
    }

    /// <summary>
    /// Appends one preformatted batch while holding both an inter-process mutex and the file's write handle.
    /// A caught write/flush failure truncates to the preceding length when the filesystem permits it.
    /// This is not crash/power-loss atomicity; an interrupted or externally edited file is never repaired silently.
    /// </summary>
    public static string Append(string configRoot, ST_POWER_MEASURE_REPORT report, TimeSpan? lockTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(report.Snapshot);
        if (string.IsNullOrWhiteSpace(report.Snapshot.RunId))
            throw new InvalidDataException("파워 보정 로그에는 비어 있지 않은 RunId가 필요합니다.");
        var timeout = lockTimeout ?? DefaultLockTimeout;
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(lockTimeout), "로그 잠금 대기는 유한한 양수여야 합니다.");

        var path = GetPath(configRoot);
        var batch = BuildBatch(report); // Validate/format every row before creating or changing the log.
        if (batch.Length == 0) return path;
        var payload = Utf8.GetBytes(batch);
        var clock = Stopwatch.StartNew();
        var identity = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
        var hash = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(identity)));
        var mutexName = (OperatingSystem.IsWindows() ? @"Global\" : "") + "A3PowerCorrection_" + hash;
        using var mutex = new Mutex(false, mutexName);
        var owned = false;
        try
        {
            try { owned = mutex.WaitOne(Remaining(timeout, clock)); }
            catch (AbandonedMutexException) { owned = true; }
            if (!owned) throw LockTimeout(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = OpenForAppend(path, timeout, clock);
            var originalLength = stream.Length;
            if (originalLength > 0) ValidateExistingFile(stream, path);
            stream.Position = originalLength;
            try
            {
                if (originalLength == 0) stream.Write(Utf8.GetBytes(CsvLine(CsvHeaders)));
                stream.Write(payload);
                stream.Flush(flushToDisk: true);
            }
            catch (Exception appendError)
            {
                try
                {
                    stream.SetLength(originalLength);
                    stream.Flush(flushToDisk: true);
                }
                catch (Exception rollbackError)
                {
                    var error = new IOException($"파워 보정 로그 추가와 기존 길이 복원이 모두 실패했습니다. 자동 재시도 전에 파일을 확인해 주세요: {path}",
                        new AggregateException(appendError, rollbackError));
                    error.Data["PowerLogRollbackFailed"] = true;
                    throw error;
                }
                throw new IOException($"파워 보정 로그 추가에 실패하여 기존 길이로 복원했습니다: {path}", appendError);
            }
        }
        finally { if (owned) mutex.ReleaseMutex(); }
        return path;
    }

    private static string BuildBatch(ST_POWER_MEASURE_REPORT report)
    {
        var text = new StringBuilder();
        if (report.IncludeHeadResults)
        {
            foreach (var item in report.Snapshot.Heads.SelectMany(head => head.Trace.Select(trace => (head, trace)))
                         .OrderBy(item => item.trace.Sequence))
            {
                if (item.trace.RunId != report.Snapshot.RunId || item.trace.HeadNo != item.head.Target.HeadNo)
                    throw new InvalidDataException("파워 보정 Trace의 RunId/Head가 결과 Snapshot과 다릅니다.");
                var values = EvidenceValues(item.trace, report, Simulation(report, item.head));
                AddContext(values, report, "EVIDENCE", item.head);
                text.Append(CsvLine(values));
            }
            foreach (var head in report.Snapshot.Heads)
            {
                var sample = head.Samples.LastOrDefault();
                var values = EmptyValues(report);
                Set(values, "TimestampUtc", Utc(report.FinishedAt));
                Set(values, "Head", head.Target.HeadNo);
                Set(values, "Sensor", head.Target.PowerMeterNo);
                Set(values, "Simulation", Simulation(report, head) ? "true" : "false");
                Set(values, "Event", "HEAD_RESULT");
                Set(values, "Attempt", sample?.Attempt ?? 0);
                Set(values, "Target_W", head.Target.TargetPower);
                Set(values, "Tolerance_W", head.Target.Options.Tolerance);
                Set(values, "Requested_ATT_deg", sample?.RequestedAngle);
                Set(values, "Actual_ATT_deg", head.Angle); // A requested setpoint must not become fabricated readback.
                Set(values, "Power_W", head.Power);
                Set(values, "Diff_W", head.Power.HasValue ? head.Power.Value - head.Target.TargetPower : null);
                Set(values, "Result", head.State);
                Set(values, "Detail", head.Message);
                Set(values, "Readings_W", sample is null ? "" : string.Join('|', sample.Readings.Select(Number)));
                Set(values, "LastReadCompletedUtc", sample?.MeasuredAtUtc is { } measuredAt ? Utc(measuredAt) : "");
                var reference = head.Trace.LastOrDefault(trace => trace.Measurement is not null) ?? head.Trace.LastOrDefault();
                if (reference is not null && Columns.TryGetValue("ReferenceAngleBasis", out var basis))
                    values[basis] = EvidenceValues(reference, report, Simulation(report, head))[basis];
                AddContext(values, report, "RESULT", head);
                text.Append(CsvLine(values));
            }
        }
        foreach (var item in report.Lifecycle.OrderBy(item => item.Sequence))
        {
            var values = EmptyValues(report);
            Set(values, "Sequence", item.Sequence);
            Set(values, "TimestampUtc", Utc(item.AtUtc));
            Set(values, "Event", item.Event);
            Set(values, "Detail", item.Detail);
            AddContext(values, report, "LIFECYCLE", null); // No invented Head, sensor, Simulation or tolerance mode.
            text.Append(CsvLine(values));
        }
        return text.ToString();
    }

    private static string[] EmptyValues(ST_POWER_MEASURE_REPORT report)
    {
        var values = Enumerable.Repeat("", CsvHeaders.Count).ToArray();
        Set(values, "SchemaVersion", CPowerMeasureEvidence.SchemaVersion);
        Set(values, "RunId", report.Snapshot.RunId);
        Set(values, "Recipe", report.RecipeId);
        Set(values, "Origin", report.Origin);
        return values;
    }

    private static string[] EvidenceValues(ST_POWER_MEASURE_TRACE trace, ST_POWER_MEASURE_REPORT report, bool simulation)
    {
        var source = CPowerMeasureEvidence.CsvValues(trace, report.RecipeId, simulation);
        if (source.Count != CPowerMeasureEvidence.CsvHeaders.Count)
            throw new InvalidDataException("파워 근거 CSV 헤더와 값의 개수가 다릅니다.");
        var values = Enumerable.Repeat("", CsvHeaders.Count).ToArray();
        for (var index = 0; index < source.Count; index++) values[index] = source[index];
        return values;
    }

    private static bool Simulation(ST_POWER_MEASURE_REPORT report, ST_POWER_MEASURE_HEAD head)
        => report.Simulation.TryGetValue(head.Target.HeadNo, out var value) ? value
            : throw new InvalidDataException($"HEAD {head.Target.HeadNo:00}의 Simulation 구분이 없습니다.");

    private static void AddContext(string[] values, ST_POWER_MEASURE_REPORT report, string kind, ST_POWER_MEASURE_HEAD? head)
    {
        Set(values, "RecordKind", kind);
        Set(values, "ExecutionMode", report.ExecutionMode);
        Set(values, "Trigger", report.Trigger);
        Set(values, "RunStartedUtc", Utc(report.StartedAt));
        Set(values, "BatchCapturedUtc", Utc(report.FinishedAt));
        Set(values, "Source", report.Source);
        if (head is null) return;
        Set(values, "HeadState", head.State);
        Set(values, "Settle_ms", head.Target.Options.SettleTimeMs);
        Set(values, "MeasureCount", head.Target.Options.MeasureCount);
        Set(values, "Interval_ms", head.Target.Options.MeasureIntervalMs);
        Set(values, "MaxAttempts", head.Target.Options.MaxAttempts);
        Set(values, "Cooling_ms", head.Target.Options.CoolingTimeMs);
        Set(values, "ToleranceMode", head.Target.Options.Mode);
    }

    private static void Set(string[] values, string column, object? value)
        => values[Columns[column]] = value switch
        {
            null => "", double number => Number(number),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
        };

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    private static string Utc(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static string CsvLine(IEnumerable<string> values)
        => string.Join(',', values.Select(value => "\"" + value.Replace("\"", "\"\"") + "\"")) + "\r\n";

    private static FileStream OpenForAppend(string path, TimeSpan timeout, Stopwatch clock)
    {
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, bufferSize: 1); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
            {
                var remaining = Remaining(timeout, clock);
                if (remaining <= TimeSpan.Zero) throw LockTimeout(path, error);
                Thread.Sleep(remaining < TimeSpan.FromMilliseconds(25) ? remaining : TimeSpan.FromMilliseconds(25));
            }
        }
    }

    private static void ValidateExistingFile(FileStream stream, string path)
    {
        stream.Position = 0;
        var bytes = new List<byte>();
        var newline = false;
        while (bytes.Count < 16384 && stream.ReadByte() is var next && next >= 0)
        {
            if (next == '\n') { newline = true; break; }
            bytes.Add((byte)next);
        }
        string header;
        try { header = Utf8.GetString(bytes.ToArray()).TrimStart('\uFEFF').TrimEnd('\r'); }
        catch (DecoderFallbackException error)
        { throw new InvalidDataException($"기존 파워 보정 CSV 헤더가 유효한 UTF-8이 아닙니다. 덮어쓰지 않았습니다: {path}", error); }
        var quoted = CsvLine(CsvHeaders).TrimEnd('\r', '\n');
        var bare = string.Join(',', CsvHeaders);
        if (!newline || (header != quoted && header != bare))
            throw new InvalidDataException($"기존 파워 보정 CSV의 헤더가 현재 schema와 다릅니다. 덮어쓰지 않았습니다: {path}");
        stream.Position = stream.Length - 1;
        if (stream.ReadByte() != '\n')
            throw new InvalidDataException($"기존 파워 보정 CSV 끝이 완전한 줄이 아닙니다. 복구 후 다시 시도해 주세요: {path}");
    }

    private static TimeSpan Remaining(TimeSpan timeout, Stopwatch clock)
        => timeout > clock.Elapsed ? timeout - clock.Elapsed : TimeSpan.Zero;

    private static TimeoutException LockTimeout(string path, Exception? inner = null)
        => new($"파워 보정 로그 파일의 잠금 대기 시간이 초과되었습니다: {path}", inner);
}
