namespace Drilling.File.Correction;

// DK numbers on disk used to start at Gate. The Stage position array and selection
// mask still start at Gate, but DK1/2 now belong to Rear, DK5/6 to Gate.
internal static class CDistortionLayout
{
    public const string Marker = "DISTORTION_DK_LAYOUT";
    public const string Version = "2";

    public static string ReverseName(string name) => name switch
    {
        "DK1" => "DK5", "DK2" => "DK6", "DK5" => "DK1", "DK6" => "DK2",
        _ => name
    };

    // Bidirectional so an older signed snapshot can also be checked in its original layout.
    private static readonly Dictionary<string, string> Reversed = (
        from number in Enumerable.Range(1, 6)
        from axis in new[] { "X", "Y" }
        let name = $"DK{number}"
        select (Key: $"ALIGNBASE_{name}_{axis}", Value: $"ALIGNBASE_{ReverseName(name)}_{axis}")
    ).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);

    public static string ReverseBase(string id) => Reversed.GetValueOrDefault(id, id);
    public static bool IsBase(string id) => Reversed.ContainsKey(id);
}
