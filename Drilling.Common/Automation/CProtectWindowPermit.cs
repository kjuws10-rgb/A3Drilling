using Drilling.Common.Interface;
using Drilling.Common.InterLock;
using Drilling.Common.Managers;

namespace Drilling.Common.Automation;

// A dry run and a MANUAL exception are independent. Neither grants AUTO emission.
public readonly record struct ST_PTW_PERMIT(string? EmissionBlockReason, bool Absent, bool ExceptionEnabled, bool AutoDryRun)
{
    public bool NeedsConfirmation => Absent && (AutoDryRun || ExceptionEnabled);
    public bool CanEnterAuto => EmissionBlockReason is null || NeedsConfirmation;
}

public sealed partial class CProtectWindowPermit
{
    public const string OptionKey = "PTW_MANUAL_EMISSION_EXCEPTION_USE";
    private readonly CInterfaceManager _devices;
    private readonly AsyncLocal<Approval?> _approval = new();
    private int _confirming;
    internal Func<string?>? ExchangeBlocker { get; set; }
    internal Action<string>? ExchangeFailed { get; set; }
    internal CSettingManager? Settings { get; set; }
    public Func<bool>? IsManual { get; set; }
    public Func<string, bool>? ConfirmManual { get; set; }
    public bool Confirming => Volatile.Read(ref _confirming) != 0;
    public CProtectWindowPermit(CInterfaceManager devices) => _devices = devices;

    private bool OptionIs(string key, string expected) =>
        string.Equals(Settings?.LoadSection(EN_SETTING_TAB.Option)
            .FirstOrDefault(p => p.Use && p.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value?.Trim(),
            expected, StringComparison.OrdinalIgnoreCase);
    public bool AutoDryRun => OptionIs(CSettingManager.AutoRunMofLaserKey, "OFF");

    public ST_PTW_PERMIT Read() => Read(_devices.Melsec.GetPtwSnapshot());

    private ST_PTW_PERMIT Read(ST_PTW_SNAPSHOT s, bool ignoreCount = false)
    {
        var allSimulated = _devices.IsSimulation;
        var mixed = !allSimulated && (_devices.IsSimul(EN_EQP_MODULE.Melsec, 0)
            || _devices.GetInterfaceData(EN_EQP_MODULE.Melsec, 0) is null);
        // Offline fixtures have no PLC map. Explicit simulated inputs still apply.
        if (allSimulated && s.Exist.State == "MAP" && s.SequenceComplete.State == "MAP")
            return new(null, false, false, AutoDryRun);
        var counting = !ignoreCount && (IsCounting ||
            (s.ManualRequest.State != "MAP" && s.ManualRequest.Value != 0));
        return Evaluate(s, OptionIs(OptionKey, "ON"), AutoDryRun, mixed,
            counting ? "수동 매수 처리 중" : ExchangeBlocker?.Invoke());
    }

    public static ST_PTW_PERMIT Evaluate(ST_PTW_SNAPSHOT s, bool exception, bool dryRun, bool mixedSimulation, string? pending)
    {
        ST_PTW_PERMIT Block(string reason) => new(reason, false, exception, dryRun);
        if (mixedSimulation) return Block("실장비에서 Stage 유무 신호 확인 불가");
        if (s.Exist.Value is not (0 or 1)) return Block($"WF140 유무 확인 불가 ({s.Exist.State})");
        if (s.Request.Value != 0) return Block(s.Request.Value is null ? "W804E 교체요청 확인 불가" : "W804E 교체 요청 중");
        if (s.Exchange.Value is not (0 or 1 or 2) || s.Flatness.Value is not (0 or 1 or 2) ||
            s.SequenceComplete.Value is not (0 or 1))
            return Block("WF150/152/154 교체 상태 확인 불가");
        if (s.Exchange.Value == 2 || s.Exchange.Ng > s.Exchange.Ok) return Block("WF152 보호윈도우 교체 NG");
        if (s.Flatness.Value == 2 || s.Flatness.Ng > s.Flatness.Ok) return Block("WF154 평탄도 NG");
        if (pending is not null) return Block(pending);
        if (s.Exist.Value == 0) return new("WF140 보호윈도우 없음", true, exception, dryRun);
        return new(null, false, exception, dryRun);
    }

    public string? EmissionBlockReason => Read().EmissionBlockReason;

    // AUTO never consumes a manual approval, even if called from an inherited execution context.
    public void RequireAutoEmission(bool mof = false)
    {
        var p = Read();
        if (p.EmissionBlockReason is { } reason)
            throw new InvalidOperationException($"PTW AUTO 출사 차단 · {reason}");
        if (mof && p.AutoDryRun)
            throw new InvalidOperationException("MOF Laser OFF 설정과 출사 스크립트가 다릅니다. DoReady를 다시 진행하세요.");
    }

    public void RequireSourcesClosed()
    {
        if (CInterLockManager.EvaluateDryRunLasers(_devices).FirstOrDefault(i => i.BlocksAutoRun) is { } failure)
            throw new InvalidOperationException($"PTW 무출사 확인 실패 · {failure.Signal} · {failure.Detail}");
    }

    // The caller has inspected the generated commands and found no exposure.
    public void RequireAutoDryRun()
    {
        var p = Read();
        if (p.EmissionBlockReason is null) return;
        if (!p.Absent || !p.AutoDryRun) throw new InvalidOperationException($"PTW AUTO 차단 · {p.EmissionBlockReason}");
        RequireSourcesClosed();
    }

    // Approval flows only with this UI operation, including its child tasks. Revocation
    // invalidates captured contexts too. A sample gap or a new presence edge revokes it.
    private sealed class Approval(CProtectWindowPermit owner, long revision, CancellationToken token) : IDisposable
    {
        private int _revoked;
        public bool Valid(ST_PTW_SNAPSHOT s) => Volatile.Read(ref _revoked) == 0 && !token.IsCancellationRequested &&
            s.Sequence >= revision && s.Exist.Zero <= revision && s.Exist.Invalid <= revision &&
            s.Request.Ok <= revision && s.Request.Invalid <= revision && s.SequenceComplete.Invalid <= revision &&
            s.Exchange.Invalid <= revision && s.Flatness.Invalid <= revision &&
            s.Exchange.Ng <= revision && s.Flatness.Ng <= revision;
        public void Dispose()
        {
            Interlocked.Exchange(ref _revoked, 1);
            if (ReferenceEquals(owner._approval.Value, this)) owner._approval.Value = null;
        }
    }

    public IDisposable? BeginManualEmission(string operation, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var s = _devices.Melsec.GetPtwSnapshot();
        var p = Read(s);
        if (p.EmissionBlockReason is null) return null;
        if (!p.Absent || !p.ExceptionEnabled || IsManual?.Invoke() != true)
            throw new InvalidOperationException($"PTW 출사 차단 · {p.EmissionBlockReason}");
        if (_approval.Value?.Valid(s) == true) return null;
        if (Interlocked.CompareExchange(ref _confirming, 1, 0) != 0)
            throw new InvalidOperationException("PTW 예외 확인 중");
        try
        {
            if (ConfirmManual?.Invoke(operation) != true)
                throw new InvalidOperationException("PTW 수동 출사 예외를 승인하지 않았습니다.");
            token.ThrowIfCancellationRequested();
            var current = _devices.Melsec.GetPtwSnapshot();
            var check = Read(current);
            var approval = new Approval(this, s.Sequence, token);
            if (!check.Absent || !check.ExceptionEnabled || !approval.Valid(current) || IsManual?.Invoke() != true)
                throw new InvalidOperationException("확인 중 보호윈도우 상태 또는 모드가 변경되었습니다. 다시 확인하세요.");
            return _approval.Value = approval;
        }
        finally { Volatile.Write(ref _confirming, 0); }
    }

    public void RequireEmission()
    {
        var s = _devices.Melsec.GetPtwSnapshot();
        var permit = Read(s);
        if (permit.EmissionBlockReason is null) return;
        if (permit.Absent && permit.ExceptionEnabled && IsManual?.Invoke() == true && _approval.Value?.Valid(s) == true)
            return;
        throw new InvalidOperationException($"PTW 출사 차단 · {permit.EmissionBlockReason}");
    }
}
