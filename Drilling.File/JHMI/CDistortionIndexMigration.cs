namespace Drilling.File.JHMI;

// Old and new keys 1 and 2 mean different physical rows. Only a complete triplet identifies
// the schema unambiguously. Capture original row numbers before renaming any item.
internal static class CDistortionIndexMigration
{
    public static int[]? LegacyRows<T>(IReadOnlyList<T> rows, Func<T, string?> name, string oldZero,
        Func<int, string> key, string path)
    {
        string[] names = [oldZero, key(1), key(2), key(3)];
        int[] at = [-1, -1, -1, -1];
        for (var row = 0; row < rows.Count; row++)
        {
            var id = name(rows[row]);
            if (id == null || id.Length != oldZero.Length) continue;
            for (var n = 0; n < names.Length; n++)
            {
                if (!id.Equals(names[n], StringComparison.OrdinalIgnoreCase)) continue;
                if (at[n] >= 0)
                    throw new InvalidDataException($"{Path.GetFileName(path)} · {id} 중복 항목을 확인하세요.");
                at[n] = row;
                break;
            }
        }

        if (at.All(row => row < 0)) return null;
        if (at[1] < 0 || at[2] < 0 || (at[0] >= 0) == (at[3] >= 0))
            throw new InvalidDataException($"{Path.GetFileName(path)} · Distortion Index 누락 또는 혼합. {names[3]} 계열의 구형 0/1/2 또는 신규 3/2/1 세 항목을 확인하세요.");
        return at[0] >= 0 ? at[..3] : null;
    }
}
