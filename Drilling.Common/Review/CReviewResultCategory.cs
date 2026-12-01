namespace Drilling.Common.Review;

public static class CReviewResultCategory
{
    public static IReadOnlyList<string> ManualTypes { get; } =
        Array.AsReadOnly(new[] { "ALL_SHOT", "SELECT", "BEAM_INSPECTION", "ROUGH", "FINE" });

    public static string? Manual(string? type) => Normalize(type) switch
    {
        "SELECT" or "SELECT_SHOT" or "SELECT_LINE" or "ONE_SHOT" or "ONE_LINE" => "SELECT",
        "ALL_SHOT" => "ALL_SHOT",
        "BEAM_INSPECTION" => "BEAM_INSPECTION",
        "ROUGH" => "ROUGH",
        "FINE" => "FINE",
        _ => null
    };

    public static string Normalize(string? type) =>
        (type ?? "").Trim().Replace('-', '_').Replace(' ', '_').ToUpperInvariant();
}
