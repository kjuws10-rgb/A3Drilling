namespace Drilling.Common.Recipe;

using System.Collections;
using System.Globalization;
using Drilling.Common.Review;

// This collection owns both arrays and index. Only rows validated together may share an index.
internal sealed class CReviewOffsetIndex(
    ST_REVIEW_OFFSET_ROW[] rows, Dictionary<(int Cell, string Shot), int> positions) : IReadOnlyList<ST_REVIEW_OFFSET_ROW>
{
    public int Count => rows.Length;
    public ST_REVIEW_OFFSET_ROW this[int index] => rows[index];
    public ST_REVIEW_OFFSET_ROW? Find(int cell, string shot) =>
        positions.TryGetValue((cell, shot), out var i) ? rows[i] : null;
    public IEnumerator<ST_REVIEW_OFFSET_ROW> GetEnumerator() =>
        ((IEnumerable<ST_REVIEW_OFFSET_ROW>)rows).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

// Materialize legacy string fields only when an existing caller explicitly asks for them.
internal sealed class CIndexedReviewParameters : IReadOnlyDictionary<string, string>
{
    internal IReadOnlyDictionary<string, string> Settings { get; }
    internal CReviewOffsetIndex Index { get; }

    public CIndexedReviewParameters(IReadOnlyDictionary<string, string> parameters, CReviewOffsetIndex index)
    {
        var settings = new Dictionary<string, string>(
            parameters is CIndexedReviewParameters old ? old.Settings : parameters, StringComparer.OrdinalIgnoreCase);
        CReviewOffsetData.RemoveFromParameters(settings);
        Settings = settings;
        Index = index;
    }

    public int Count => Settings.Count + 4 * Index.Count;
    public IEnumerable<string> Keys => this.Select(pair => pair.Key);
    public IEnumerable<string> Values => this.Select(pair => pair.Value);
    public string this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);
    public bool ContainsKey(string key) => TryGetValue(key, out _);

    private static string Field(ST_REVIEW_OFFSET_ROW row, string field) => field switch
    {
        "X" => row.ReviewOffsetX.ToString("R", CultureInfo.InvariantCulture),
        "Y" => row.ReviewOffsetY.ToString("R", CultureInfo.InvariantCulture),
        "SPACE" => row.IsDesignCoordinate ? "DESIGN" : "SCANNER",
        "STATE" => row.IsMeasurementOffsetInitialized ? "INITIALIZED" : "MEASURED",
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };

    public bool TryGetValue(string key, out string value)
    {
        if (Settings.TryGetValue(key, out value!)) return true;
        const string marker = "_REVIEW_OFFSET_";
        if (!key.StartsWith("CELL", StringComparison.OrdinalIgnoreCase)) return false;
        int first = key.IndexOf('_'), last = key.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (first <= 4 || last <= first + 1 || key[4] == '0' ||
            !int.TryParse(key.AsSpan(4, first - 4), NumberStyles.None, CultureInfo.InvariantCulture, out int cell))
            return false;
        string field = key[(last + marker.Length)..].ToUpperInvariant();
        if (field is not ("X" or "Y" or "SPACE" or "STATE")) return false;
        var row = Index.Find(cell, key[(first + 1)..last].ToUpperInvariant());
        if (row is null) return false;
        value = Field(row, field);
        return true;
    }

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
    {
        foreach (var pair in Settings) yield return pair;
        foreach (var row in Index)
        {
            string prefix = $"CELL{row.CellId}_{row.ShotId}_REVIEW_OFFSET_";
            yield return new(prefix + "X", Field(row, "X"));
            yield return new(prefix + "Y", Field(row, "Y"));
            yield return new(prefix + "SPACE", Field(row, "SPACE"));
            yield return new(prefix + "STATE", Field(row, "STATE"));
        }
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
