using System.Collections.Concurrent;
using System.Globalization;

namespace Drilling.Common.Automation;

/// <summary>Reset at the Process boundary. Never wait on a monitor sample to decide whether to write.</summary>
public sealed class CProcessMofZeroOperation(
    Func<ST_MOF_ZERO_TARGET, CancellationToken, Task> zero,
    Func<int, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<double>>> readGroup)
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    public const int MaximumToleranceCounts = 5;
    public int ToleranceCounts { get; init; }

    public async Task<IReadOnlyDictionary<ST_MOF_ZERO_TARGET, double>> Execute(
        IEnumerable<ST_MOF_ZERO_TARGET> targets, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (ToleranceCounts is < 0 or > MaximumToleranceCounts)
            throw new ArgumentOutOfRangeException(nameof(ToleranceCounts));
        // Validate the complete plan before issuing the first command. A shared encoder is reset once.
        var axes = targets.Select(t => t with { Axis = t.Axis?.Trim() ?? "" }).ToArray();
        if (axes.Length == 0) throw new InvalidOperationException("MOF 초기화 대상 축이 없습니다.");
        foreach (var axis in axes)
        {
            if (axis.Controller < 0 || axis.Task < 1 || !CAutomationManager.IsAxisNameOnlyIdentifier(axis.Axis))
                throw new InvalidOperationException($"MOF 대상 오류 A{axis.Controller}/T{axis.Task} {axis.Axis}");
        }
        var unique = axes.DistinctBy(t => (t.Controller, t.Axis.ToUpperInvariant())).ToArray();
        var groups = unique.GroupBy(t => t.Controller).Select(g => g.ToArray()).ToArray();

        var confirmed = new ConcurrentDictionary<ST_MOF_ZERO_TARGET, double>();
        using var timeout = new CancellationTokenSource(Timeout);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        var ct = stop.Token;
        string? lastOutside = null;
        try
        {
            // Do not poll or re-zero a drive while other controllers acknowledge the reset.
            await Task.WhenAll(groups.Select(group => ExecuteGroup(group, verify: false))).ConfigureAwait(false);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // A previously accepted axis may have moved while another controller was pending.
                // Replace every reading on every pass. Only a complete pass can release Task RUN.
                await Task.WhenAll(groups.Select(group => ExecuteGroup(group, verify: true))).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var pending = unique.FirstOrDefault(t => Math.Abs(confirmed[t]) > ToleranceCounts);
                if (pending is null) return confirmed;
                lastOutside = $"MOF 0 확인 (마지막 {confirmed[pending]:G9}, 허용 ±{ToleranceCounts} count) " +
                    $"A{pending.Controller}/T{pending.Task} {pending.Axis}";
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException($"{lastOutside ?? "MOF 0 확인"} · {Timeout.TotalSeconds:0.###}초 초과", ex);
        }

        async Task ExecuteGroup(ST_MOF_ZERO_TARGET[] group, bool verify)
        {
            var target = group[0];
            var phase = verify ? "0 확인" : "초기화 명령";
            string Context() => $"MOF {phase} A{target.Controller}/T{target.Task} {target.Axis}";
            try
            {
                if (!verify)
                {
                    foreach (var axis in group)
                    {
                        target = axis;
                        ct.ThrowIfCancellationRequested();
                        await zero(axis, ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                    }
                    return;
                }

                var names = group.Select(t => t.Axis).ToArray();
                ct.ThrowIfCancellationRequested();
                var values = await readGroup(target.Controller, names, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (values.Count != group.Length)
                    throw new InvalidOperationException($"피드백 {values.Count}/{group.Length}축 수신");
                for (int i = 0; i < values.Count; i++)
                {
                    target = group[i];
                    if (!double.IsFinite(values[i])) throw new InvalidOperationException("유효하지 않은 카운트");
                    confirmed[target] = values[i];
                }
            }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !token.IsCancellationRequested && lastOutside is null)
            {
                throw new TimeoutException($"{Context()} · {Timeout.TotalSeconds:0.###}초 초과", ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                stop.Cancel();
                throw new InvalidOperationException($"{Context()} 실패 · {ex.Message}", ex);
            }
        }
    }
}

public partial class CAutomationManager
{
    public Task<IReadOnlyDictionary<ST_MOF_ZERO_TARGET, double>> ZeroProcessMofFeedback(
        IEnumerable<ST_MOF_ZERO_TARGET> targets, CancellationToken token, int toleranceCounts) =>
        new CProcessMofZeroOperation(
            (axis, ct) => SetAuxiliaryFeedbackZero(axis.Axis, axis.Task, axis.Controller, ct),
            ReadProcessAuxiliaryGroup) { ToleranceCounts = toleranceCounts }.Execute(targets, token);

    private async Task<IReadOnlyList<double>> ReadProcessAuxiliaryGroup(int controller, IReadOnlyList<string> axes,
        CancellationToken token)
    {
        if (IsSimul(controller)) return new double[axes.Count];
        var response = await ExecuteRaw("AUTOMATION1:FEEDBACK|READ_AUX_GROUP|" + string.Join("|", axes),
            controller, token, suppressLog: true).ConfigureAwait(false);
        const string prefix = "OK:AUX_GROUP:";
        if (!response.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"AUX 응답 오류 · {FormatAutomationResponse(response)}");
        var fields = response[prefix.Length..].Split('|');
        if (fields.Length != axes.Count)
            throw new InvalidOperationException($"피드백 {fields.Length}/{axes.Count}축 수신");
        var counts = new double[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            var label = axes[i] + "=";
            if (!fields[i].StartsWith(label, StringComparison.Ordinal) ||
                !double.TryParse(fields[i].AsSpan(label.Length), NumberStyles.Float, CultureInfo.InvariantCulture, out counts[i]) ||
                !double.IsFinite(counts[i]))
                throw new InvalidOperationException($"{axes[i]} 카운트 응답 오류");
        }
        return counts;
    }
}
