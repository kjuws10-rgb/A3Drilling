using System.Security.Cryptography;
using System.Text.Json;
using Drilling.Common.Correction;
using Drilling.Common.Managers;
using Drilling.Common.Recipe;

namespace Drilling.File.JHMI;

public sealed partial class CJhmiRecipeFile
{
    // One private DEFAULT row travels with the recipe. It never becomes a process parameter.
    // Persist raw readings, not rounded Shot values, and never serialize a live Stage request.
    private sealed record SavedMeasurement(Guid RunId, string RecipeId, string GlassId, bool Simulation,
        DateTimeOffset LoadedAt, double[] StageY, ST_ALIGN_KEY_MARGINS Margins, int[] Groups,
        Dictionary<string, double> Readings, string Signature);

    private static string EncodeState(ST_RECIPE_DEFINITION recipe, ST_ALIGN_OFFSET_LOG entry)
    {
        if (entry.IsInit) return "INIT";
        if (entry.LastLoadedAt is not { } at) throw new InvalidDataException("LastLoad 시각이 없습니다.");
        var readings = new Dictionary<string, double>();
        foreach (var key in entry.Keys.Where(k => k.Included))
        {
            if (key.LastLoadX is not { } x || key.LastLoadY is not { } y || !double.IsFinite(x) || !double.IsFinite(y))
                throw new InvalidDataException($"{key.Name} 측정값이 없습니다.");
            readings.Add($"ALIGNBASE_{key.Name}_X", x);
            readings.Add($"ALIGNBASE_{key.Name}_Y", y);
        }
        var groups = Enumerable.Range(0, 3).Where(g => readings.ContainsKey($"ALIGNBASE_DK{2 * g + 1}_X")).ToArray();
        var state = new SavedMeasurement(entry.RunId, recipe.Id, entry.GlassId, entry.IsSimulation, at,
            entry.StageYPositions.ToArray(), entry.AlignKeyMargins, groups, readings, "");
        return JsonSerializer.Serialize(state with { Signature = Signature(recipe, state) });
    }

    private static string Signature(ST_RECIPE_DEFINITION recipe, SavedMeasurement state)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AddLine(hash, JsonSerializer.Serialize(state with { Signature = "" }));
        // LoadRecipe has a deterministic order for form fields and cell rows. Runtime count
        // and unrelated power/operation settings are intentionally outside the geometry.
        foreach (var item in recipe.Parameters)
        {
            var key = item.Key;
            if (key is "GLASS_SIZE_X" or "GLASS_SIZE_Y" or "MAX_CELL_NUMBER" or "PIXEL_SIZE" or "SPLITED_BEAM_COUNT" ||
                key.StartsWith("MODEL", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("ALIGNBASE_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("CELL", StringComparison.OrdinalIgnoreCase))
            {
                AddLine(hash, key);
                AddLine(hash, item.Value);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static ST_DISTORTION_MEASUREMENT_SNAPSHOT? RestoreDistortion(ST_RECIPE_DEFINITION recipe, string state)
    {
        if (state == "INIT" || state.Length > 32768) return null;
        try
        {
            var data = JsonSerializer.Deserialize<SavedMeasurement>(state);
            if (data == null || !recipe.Id.Equals(data.RecipeId, StringComparison.OrdinalIgnoreCase) ||
                data.RunId == Guid.Empty || data.LoadedAt == default || data.GlassId == null ||
                data.StageY is not { Length: 3 } || data.StageY.Any(y => !double.IsFinite(y)) ||
                data.Groups == null || data.Groups.Any(g => g is < 0 or > 2) ||
                data.Groups.Distinct().Count() != data.Groups.Length || data.Readings == null ||
                data.Readings.Count != 8 + data.Groups.Length * 4 || data.Signature != Signature(recipe, data))
                return null;

            var display = recipe with
            {
                Parameters = recipe.Parameters.Where(p => p.Key is "GLASS_SIZE_X" or "GLASS_SIZE_Y" ||
                    p.Key.StartsWith("ALIGNBASE_", StringComparison.OrdinalIgnoreCase)).ToArray(),
                History = [], SavedDistortion = null, DistortionRevision = null
            };
            var names = Enumerable.Range(1, 4).Select(i => $"AK{i}").Concat(data.Groups.SelectMany(g =>
                new[] { $"DK{2 * g + 1}", $"DK{2 * g + 2}" }));
            foreach (var name in names)
            foreach (var axis in new[] { "X", "Y" })
                if (!data.Readings.TryGetValue($"ALIGNBASE_{name}_{axis}", out var v) || !double.IsFinite(v)) return null;
            // The signed V1 payload stores physical slots. Convert only after verification.
            var indices = Array.AsReadOnly(data.Groups.Select(CDistortionIndex.FromSlot).ToArray());
            return new(data.RunId, display, data.GlassId, indices,
                new System.Collections.ObjectModel.ReadOnlyDictionary<string, double>(data.Readings), data.LoadedAt)
            {
                StageYPositions = Array.AsReadOnly(data.StageY), AlignKeyMargins = data.Margins,
                IsSimulation = data.Simulation
            };
        }
        catch (JsonException) { return null; }
    }
}
