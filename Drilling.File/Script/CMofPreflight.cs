using Drilling.Common.Automation;

namespace Drilling.File.Script;

public sealed record CMofHeadCheck(int Head, double Speed, double? TimingLimit, string? TimingFailure,
    string? FieldFailure, int OutsideCount, double ExcessUm, string Axis, string ShotDetail)
{
    public bool Failed => TimingFailure is not null || FieldFailure is not null;
    public string Detail => string.Join(" · ", new[] { TimingFailure, FieldFailure,
        FieldFailure is null ? "" : $"이동 {OutsideCount}곳 · 최대 {ExcessUm:0.###} µm 초과", ShotDetail }
        .Where(x => !string.IsNullOrEmpty(x)));
}

public sealed class CMofPreflight(IReadOnlyList<CMofHeadCheck> heads)
{
    public IReadOnlyList<CMofHeadCheck> Heads { get; } = heads;
    public CMofHeadCheck? Bottleneck => Heads.Where(h => h.TimingLimit.HasValue).MinBy(h => h.TimingLimit);
    public CMofHeadCheck? Field => Heads.Where(h => h.FieldFailure != null).MaxBy(h => h.ExcessUm);
    public bool Failed => Heads.Any(h => h.Failed);

    public string Summary
    {
        get
        {
            var reasons = new List<string>();
            if (Bottleneck is { } time)
                reasons.Add($"H{time.Head:00} 추종 지연 · 입력 {time.Speed:0.###} mm/s · 계산 상한 {time.TimingLimit:0.###} mm/s");
            if (Field is { } field)
                reasons.Add($"H{field.Head:00} {field.Axis} 할당 폭 {field.ExcessUm:0.###} µm 초과");
            return reasons.Count == 0 ? "MOF 시간·할당 폭 검사 통과" : "MOF 준비 불가 · " + string.Join(" · ", reasons);
        }
    }

    public string ActionText => (Bottleneck is null ? "" : "Recipe > PROCESS > SCAN > Stage Speed와 Shot 지연 확인. 계산 상한은 실기 운전값이 아닙니다. ")
        + (Field is null ? "" : "보정 후 좌표와 헤드 할당 범위 확인. ")
        + "조건 검증 후 DoReady를 다시 진행하세요.";

    public string Details => string.Join(Environment.NewLine, Heads.Where(h => h.Failed).Select(h => h.Detail));

    internal void RequireValid(string? reviewDirectory = null)
    {
        if (!Failed) return;
        var saved = reviewDirectory is null ? "" : $"검토본 저장 완료 · {reviewDirectory}{Environment.NewLine}";
        throw new CMofPreflightException($"{saved}{Summary}{Environment.NewLine}{Details}{Environment.NewLine}{ActionText}", Summary, ActionText)
            { ReviewDirectory = reviewDirectory };
    }
}
