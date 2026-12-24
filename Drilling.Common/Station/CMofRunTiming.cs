namespace Drilling.Common.Station;

/// <summary>Optimistic timing at the commanded constant Stage speed. Not a drive limit or a motion permit.</summary>
public sealed record CMofRunTiming(int Head, double StageSpeed, double JumpSpeed, double FieldHeight,
    double MinRowMs, double AvailableMs, double LagMm, int Line, string? Error)
{
    public bool ExceedsWindow => LagMm > FieldHeight + 1e-6;
    private string Interval => AvailableMs == 0 ? "마지막 행" : FormattableString.Invariant($"가용 {AvailableMs:0.###} ms");
    public string Summary => FormattableString.Invariant(
        $"H{Head:00} Stage {StageSpeed:0.###} · Jump {JumpSpeed:0.###} mm/s · 행 소요 ≥{MinRowMs:0.###} ms · {Interval} · 누적 지연 {LagMm:0.###} mm · {Line}행");

    public void RequireRunnable(double requestedSpeed)
    {
        if (Error is not null)
            throw new InvalidOperationException($"H{Head:00} MOF 시간 확인 불가 · {Error} · DoReady를 다시 진행하세요.");
        if (!double.IsFinite(requestedSpeed) || requestedSpeed <= 0 || requestedSpeed != StageSpeed)
            throw new InvalidOperationException($"H{Head:00} STAGE_SPEED가 없거나 변경되었습니다. DoReady를 다시 진행하세요.");

        // A persistent backlog larger than the ENTIRE configured scan height cannot be
        // absorbed even using both sides of the field. Do not treat this as a software limit.
        if (ExceedsWindow)
            throw new InvalidOperationException(FormattableString.Invariant(
                $"MOF 실행 전 추종 시간 부족 · {Summary} · 스캔 높이 {FieldHeight:0.###} mm 초과. STAGE_SPEED와 H{Head:00}_SCANNER_JUMP_SPEED, 조사 지연을 확인하고 DoReady를 다시 진행하세요."));
    }
}
