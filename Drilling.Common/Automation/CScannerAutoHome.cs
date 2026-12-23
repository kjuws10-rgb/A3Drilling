using System.Diagnostics;
using System.Globalization;
using Aerotech.Automation1.DotNet;
using Drilling.Common.Managers;

namespace Drilling.Common.Automation;

/// <summary>One read-only permit for a single MANUAL -> AUTO transition.</summary>
public sealed class CScannerAutoHome
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly long _requestedAt = Stopwatch.GetTimestamp();
    private readonly IReadOnlyList<ST_SYSTEM_PARAMETER> _settings;
    private readonly ST_SCANNER_AXIS_SETTING[] _axes;
    private readonly Func<ST_SCANNER_AXIS_SETTING, ST_AUTOMATION_STATUS_SNAPSHOT<ST_AUTOMATION_AXIS_STATUS>> _read;

    public CScannerAutoHome(IReadOnlyList<ST_SYSTEM_PARAMETER> settings, CAutomationManager automation)
        : this(settings, axis =>
        {
            if (!automation.IsConnect(axis.AutomationNo))
                return new(null, "OFFLINE", "", default);
            var snapshot = automation.StatusSnapshots.GetAxis(axis.AxisReference, axis.AutomationNo, axis.AioNo, axis.ReadExtendedStatus);
            if (snapshot.Value is { } status && status.RawResponse.StartsWith("SIM:", StringComparison.Ordinal) != automation.IsSimul(axis.AutomationNo))
                return new(null, "MODE CHANGED", "", default);
            return snapshot;
        }) { }

    public CScannerAutoHome(IReadOnlyList<ST_SYSTEM_PARAMETER> settings,
        Func<ST_SCANNER_AXIS_SETTING, ST_AUTOMATION_STATUS_SNAPSHOT<ST_AUTOMATION_AXIS_STATUS>> read)
    {
        _settings = settings;
        _read = read;
        _axes = Enumerable.Range(1, 8)
            .SelectMany(head => CScannerAxisConfiguration.BuildConfiguredAxes(settings, head))
            .Where(axis => axis.IsUsed).ToArray();
        var assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var axis in _axes)
        {
            if (axis.AutomationNo < 0)
                throw new InvalidOperationException($"HOME · H{axis.HeadNo:00}_AUTOMATION_NO 설정 확인 필요");
            if (axis.ConfigurationError.Length != 0)
                throw new InvalidOperationException($"HOME · {axis.ConfigurationError}");
            if (!assigned.Add($"{axis.AutomationNo}:{axis.AxisReference}"))
                throw Blocked(axis, "축 중복 설정");
        }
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
            if (sample.State != "OK" || sample.Value is not { } status)
                throw Blocked(axis, $"상태 확인 불가 ({sample.State})");
            if (!sample.IsFresh(MaxAge))
                throw Blocked(axis, "수신 지연");
            if (status.AutomationNo != axis.AutomationNo || !string.Equals(status.AxisName, axis.AxisReference, StringComparison.OrdinalIgnoreCase))
                throw Blocked(axis, "응답 축 불일치");
            if (status.HasError || string.IsNullOrWhiteSpace(status.Fault))
                throw Blocked(axis, "축 Fault 또는 상태 읽기 실패");
            if (!status.Able || string.IsNullOrWhiteSpace(status.DriveStatus))
                throw Blocked(axis, "Servo Enable 확인 필요");
            if (!status.HomeDone || !HasHomedFlag(status.HomeState))
                throw Blocked(axis, "원점 복귀 미완료");
        }
        return pending;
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
