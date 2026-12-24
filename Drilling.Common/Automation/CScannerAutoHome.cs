using System.Diagnostics;
using System.Globalization;
using Aerotech.Automation1.DotNet;
using Drilling.Common.InterLock;
using Drilling.Common.Managers;
using AxisSample = Drilling.Common.Automation.ST_AUTOMATION_STATUS_SNAPSHOT<Drilling.Common.Automation.ST_AUTOMATION_AXIS_STATUS>;

namespace Drilling.Common.Automation;

/// <summary>One read-only permit for a single MANUAL -> AUTO transition.</summary>
public sealed class CScannerAutoHome
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly long _requestedAt = Stopwatch.GetTimestamp();
    private readonly IReadOnlyList<ST_SYSTEM_PARAMETER> _settings;
    private readonly ST_SCANNER_AXIS_SETTING[] _axes;
    private readonly Func<ST_SCANNER_AXIS_SETTING, AxisSample> _read;

    public CScannerAutoHome(IReadOnlyList<ST_SYSTEM_PARAMETER> settings, CAutomationManager automation)
        : this(settings, axis => ReadAxis(automation, axis)) { }

    public CScannerAutoHome(IReadOnlyList<ST_SYSTEM_PARAMETER> settings, Func<ST_SCANNER_AXIS_SETTING, AxisSample> read)
    {
        _settings = settings;
        _read = read;
        _axes = ConfiguredAxes(settings);
        var assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var axis in _axes)
        {
            if (ConfigurationIssue(axis) is { } error)
                throw new InvalidOperationException($"HOME · {error}");
            if (!assigned.Add(AxisKey(axis)))
                throw Blocked(axis, "축 중복 설정");
        }
    }

    private static ST_SCANNER_AXIS_SETTING[] ConfiguredAxes(IReadOnlyList<ST_SYSTEM_PARAMETER> settings) =>
        Enumerable.Range(1, 8)
            .SelectMany(head => CScannerAxisConfiguration.BuildConfiguredAxes(settings, head))
            .Where(axis => axis.IsUsed).ToArray();

    private static string AxisKey(ST_SCANNER_AXIS_SETTING axis) => $"{axis.AutomationNo}:{axis.AxisReference}";

    private static string? ConfigurationIssue(ST_SCANNER_AXIS_SETTING axis) =>
        axis.AutomationNo < 0 ? $"H{axis.HeadNo:00}_AUTOMATION_NO 설정 확인 필요"
        : axis.ConfigurationError.Length != 0 ? axis.ConfigurationError : null;

    private static AxisSample ReadAxis(CAutomationManager automation, ST_SCANNER_AXIS_SETTING axis)
    {
        if (!automation.IsConnect(axis.AutomationNo))
            return new(null, "OFFLINE", "", default);
        var snapshot = automation.StatusSnapshots.GetAxis(axis.AxisReference, axis.AutomationNo, axis.AioNo, axis.ReadExtendedStatus);
        if (snapshot.Value is { } status && status.RawResponse.StartsWith("SIM:", StringComparison.Ordinal) != automation.IsSimul(axis.AutomationNo))
            return new(null, "MODE CHANGED", "", default);
        return snapshot;
    }

    // Display uses the latest cache. AUTO separately requires samples collected after its request.
    public static IReadOnlyList<ST_INTERLOCK_ITEM> EvaluateDisplay(
        IReadOnlyList<ST_SYSTEM_PARAMETER> settings, CAutomationManager automation) =>
        EvaluateDisplay(settings, axis => ReadAxis(automation, axis));

    public static IReadOnlyList<ST_INTERLOCK_ITEM> EvaluateDisplay(
        IReadOnlyList<ST_SYSTEM_PARAMETER> settings, Func<ST_SCANNER_AXIS_SETTING, AxisSample> read)
    {
        var axes = ConfiguredAxes(settings);
        var duplicates = axes.Where(axis => ConfigurationIssue(axis) is null)
            .GroupBy(AxisKey, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = new List<ST_INTERLOCK_ITEM>(8);
        foreach (var head in axes.GroupBy(axis => axis.HeadNo))
        {
            var details = new List<string>(3);
            var ok = true;
            foreach (var axis in head)
            {
                var issue = ConfigurationIssue(axis);
                if (issue is null && duplicates.Contains(AxisKey(axis)))
                    issue = "축 중복 설정";
                if (issue is null)
                {
                    try { issue = AxisIssue(axis, read(axis)); }
                    catch (Exception ex) { issue = $"상태 확인 불가 ({ex.GetType().Name})"; }
                }
                ok &= issue is null;
                var name = axis.AxisReference.Length == 0 ? axis.AxisName : axis.AxisReference;
                details.Add($"{name} {issue ?? "OK"}");
            }
            rows.Add(new ST_INTERLOCK_ITEM($"H{head.Key:00} Scanner Home",
                ok ? EN_INTERLOCK_LEVEL.Ok : EN_INTERLOCK_LEVEL.Error, ok ? "HOMED" : "NOT OK", string.Join(" · ", details))
                { Group = "HEAD", HeadNo = head.Key, BlocksAutoRun = !ok });
        }
        return rows;
    }

    // Subscribe all axes in one pass. Only the shared acquisition service reads the controller.
    public async Task WaitForFreshStatus(CancellationToken token = default)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var pending = CheckAxes();
            if (pending is null) return;
            if (Stopwatch.GetElapsedTime(_requestedAt) >= Timeout)
                throw Blocked(pending.Value, "최신 상태 수신 시간 초과");
            await Task.Delay(50, token).ConfigureAwait(false);
        }
    }

    // Check once more after the last asynchronous interlock refresh, without another yield.
    public void RequireReady(IReadOnlyList<ST_SYSTEM_PARAMETER> settings)
    {
        if (!ReferenceEquals(_settings, settings))
            throw new InvalidOperationException("HOME 확인 중 헤드 설정이 변경되었습니다. 다시 시도해 주세요.");
        if (CheckAxes() is { } pending)
            throw Blocked(pending, "최신 상태 확인 불가");
    }

    private ST_SCANNER_AXIS_SETTING? CheckAxes()
    {
        ST_SCANNER_AXIS_SETTING? pending = null;
        foreach (var axis in _axes)
        {
            var sample = _read(axis);
            if (sample.State is "LOADING" or "STALE" || sample.State == "OK" && sample.CollectedTimestamp < _requestedAt)
            {
                pending ??= axis;
                continue;
            }
            if (AxisIssue(axis, sample) is { } issue)
                throw Blocked(axis, issue);
        }
        return pending;
    }

    private static string? AxisIssue(ST_SCANNER_AXIS_SETTING axis, AxisSample sample)
    {
        if (sample.State != "OK" || sample.Value is not { } status)
            return $"상태 확인 불가 ({sample.State})";
        if (!sample.IsFresh(MaxAge))
            return "수신 지연";
        if (status.AutomationNo != axis.AutomationNo || !string.Equals(status.AxisName, axis.AxisReference, StringComparison.OrdinalIgnoreCase))
            return "응답 축 불일치";
        if (status.HasError || string.IsNullOrWhiteSpace(status.Fault))
            return "축 Fault 또는 상태 읽기 실패";
        if (!status.Able || string.IsNullOrWhiteSpace(status.DriveStatus))
            return "Servo Enable 확인 필요";
        if (!status.HomeDone || !HasHomedFlag(status.HomeState))
            return "원점 복귀 미완료";
        return null;
    }

    // MotionDone/WaitDone alone do not mean Homed. Do not accept the legacy substring test.
    private static bool HasHomedFlag(string state)
    {
        if (string.IsNullOrWhiteSpace(state)) return false;
        var text = state.Trim();
        var hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (long.TryParse(hex ? text[2..] : text, hex ? NumberStyles.HexNumber : NumberStyles.Integer, CultureInfo.InvariantCulture, out var word))
            return (word & (long)AxisStatus.Homed) != 0 && (word & (long)AxisStatus.Homing) == 0;
        var flags = text.Split(',', StringSplitOptions.TrimEntries);
        return flags.Contains(nameof(AxisStatus.Homed), StringComparer.OrdinalIgnoreCase)
            && !flags.Contains(nameof(AxisStatus.Homing), StringComparer.OrdinalIgnoreCase);
    }

    private static InvalidOperationException Blocked(ST_SCANNER_AXIS_SETTING axis, string reason) =>
        new($"HOME · H{axis.HeadNo:00} {axis.AxisReference} (A{axis.AutomationNo}) · {reason}");
}
