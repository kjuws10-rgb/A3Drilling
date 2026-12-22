using System.Globalization;
using Drilling.Common.Correction;
using Drilling.Common.Recipe;
using Drilling.File.Parser;

namespace Drilling.File.Correction;

public sealed class CDefaultOffsetLogFile(string configRoot)
{
    private static readonly string[] Headers =
        ["HEAD", "BEFORE_X_MM", "BEFORE_Y_MM", "DELTA_X_MM", "DELTA_Y_MM", "AFTER_X_MM", "AFTER_Y_MM"];

    public Task<string> Save(ST_DEFAULT_OFFSET_LOG data, CancellationToken token = default) => Task.Run(() =>
    {
        var heads = data.Results.Select(result => result.Head).Distinct().Order().ToArray();
        if (data.Action != "VERIFIED")
        {
            // 짝별 실행에서는 이전 그룹의 결과가 포함돼 있어도 이번 검증에 해당하는 Head만 기록한다.
            var pair = System.Text.RegularExpressions.Regex.Match(data.Action, @"\APAIR_(0[1-8])(?:_(0[1-8]))?_VERIFIED\z");
            if (!pair.Success) return string.Empty;
            var targets = pair.Groups.Cast<System.Text.RegularExpressions.Group>().Skip(1)
                .Where(group => group.Success).Select(group => int.Parse(group.Value, CultureInfo.InvariantCulture)).ToArray();
            if (targets.Distinct().Count() != targets.Length || targets.Except(heads).Any())
                throw new InvalidDataException("Default Offset 검증 결과와 저장할 Head가 일치하지 않습니다.");
            heads = targets.Order().ToArray();
        }
        if (heads.Length == 0 || heads.Any(head => head is < 1 or > 8))
            throw new InvalidDataException("Default Offset 검증이 완료된 Head를 확인해 주세요.");

        var safeName = string.Concat(data.Recipe.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (safeName is "" or "." or "..") throw new IOException("Default 결과의 레시피명을 확인해 주세요.");
        var directory = Path.Combine(Directory.GetParent(Path.GetFullPath(configRoot))!.FullName, "Data", "DefaultOffset", safeName);
        var name = data.Time.ToString("yyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + "_" + data.Action;
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            CCsvParser.Write(temporary, Headers, heads.Select(BuildRow));
            for (var index = 0; ; index++)
            {
                token.ThrowIfCancellationRequested();
                var path = Path.Combine(directory, index == 0 ? $"{name}.csv" : $"{name}_{index}.csv");
                try { System.IO.File.Move(temporary, path); return path; }
                catch (IOException) when (System.IO.File.Exists(path)) { }
            }
        }
        finally { if (System.IO.File.Exists(temporary)) System.IO.File.Delete(temporary); }

        IReadOnlyDictionary<string, string> BuildRow(int head)
        {
            var id = $"H{head:00}";
            var row = new Dictionary<string, string> { ["HEAD"] = id };
            foreach (var axis in new[] { "X", "Y" })
            {
                var key = $"{id}_DEFAULT_OFFSET_{axis}";
                var before = Read(data.Before, key);
                var after = Read(data.After, key);
                // 검증 시 다시 측정한 잔여 오차 대신 실제 레시피에 반영된 증감량을 기록한다.
                row[$"BEFORE_{axis}_MM"] = Format(before);
                row[$"DELTA_{axis}_MM"] = Format(after - before);
                row[$"AFTER_{axis}_MM"] = Format(after);
            }
            return row;
        }
    }, token);

    private static decimal Read(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var text) && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value : throw new InvalidDataException($"Default Offset 저장값을 확인해 주세요. ({key})");

    private static string Format(decimal value) => value.ToString("0.00000#######################", CultureInfo.InvariantCulture);
}

public sealed class CAlignOffsetLogFile(string configRoot) : CAlignOffsetLogFileBase
{
    internal static readonly string[] Headers =
    [

        "RECIPE_NAME", 
        "ACTION", 
        "ALGORITHM", 
        "APPLIED_AT", 
        "LAST_LOAD_TIME", 
        "SOURCE", 
        "ROW_TYPE", 
        "KEY_NAME", 
        "INCLUDED",

        "CELL_NO", 
        "SHOT_NAME", 
        "DESIGN_X_MM", 
        "DESIGN_Y_MM", 
        "BASE_X_MM", 
        "BASE_Y_MM", 
        "LAST_LOAD_X_MM", 
        "LAST_LOAD_Y_MM",

        "BASE_LOAD_X_MM", 
        "BASE_LOAD_Y_MM", 
        "OFFSET_X_MM", 
        "OFFSET_Y_MM", 
        "TOLERANCE_MM", 
        "APPLY_STATUS",

        "CALCULATED_OFFSET_X_MM", 
        "CALCULATED_OFFSET_Y_MM",
        CDistortionLayout.Marker

    ];

    public string RootPath { get; } = Path.Combine(Directory.GetParent(Path.GetFullPath(configRoot))!.FullName, "Data", "AlignOffset");

    public override Task<string> Save(ST_ALIGN_OFFSET_LOG entry, CancellationToken cancellationToken = default)
        => Task.Run(() => SaveCore(entry, cancellationToken), cancellationToken);

    public override void DiscardUncommitted(string path)
    {
        // Only undo the unique file returned by this Save if recipe replacement failed.
        try
        {
            var file = new FileInfo(path);
            if (file.Directory?.Parent?.FullName.Equals(RootPath, StringComparison.OrdinalIgnoreCase) == true &&
                file.Extension.Equals(".csv", StringComparison.OrdinalIgnoreCase))
                file.Delete();
        }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("Uncommitted Align audit: " + error); }
    }

    private string SaveCore(ST_ALIGN_OFFSET_LOG entry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.Combine(RootPath, SafeRecipeName(entry.RecipeName));
        var name = entry.ChangedAt.ToString("yyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var path = Path.Combine(directory, name + ".csv");
        var temporaryPath = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        // AUTO applies the calculated list as-is. Only manual partial application
        // needs a separate lookup to distinguish calculated and retained offsets.
        var direct = entry.CalculatedOffsets.Count == 0 || ReferenceEquals(entry.CalculatedOffsets, entry.Shots);
        var calculated = new Dictionary<(int CellNo, string ShotName), ST_ALIGN_SHOT_OFFSET>(direct ? 0 : entry.CalculatedOffsets.Count);
        if (!direct)
        {
            foreach (var shot in entry.CalculatedOffsets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                calculated.Add((shot.CellNo, shot.ShotName), shot);
            }
        }
        var excluded = new HashSet<(int CellNo, string ShotName)>();
        foreach (var shot in entry.ExcludedOffsets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            excluded.Add((shot.CellNo, shot.ShotName));
        }
        try
        {
            CCsvParser.WriteFixedColumns(temporaryPath, Headers, Rows());
            for (var duplicate = 1; ; duplicate++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { System.IO.File.Move(temporaryPath, path); return path; }
                catch (IOException) when (System.IO.File.Exists(path))
                {
                    // Keep every operation when two saves occur within the same second.
                    path = Path.Combine(directory, $"{name}_{duplicate}.csv");
                }
            }
        }
        finally
        {
            if (System.IO.File.Exists(temporaryPath)) System.IO.File.Delete(temporaryPath);
        }

        IEnumerable<IReadOnlyDictionary<string, string>> Rows()
        {
            foreach (var key in entry.Keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = CommonRow("KEY");
                SetCoordinates(row, key.DesignX, key.DesignY, key.OffsetX, key.OffsetY);
                row["KEY_NAME"] = key.Name;
                row["INCLUDED"] = key.Included ? "1" : "0";
                row["BASE_X_MM"] = Number(key.BaseX);
                row["BASE_Y_MM"] = Number(key.BaseY);
                row["LAST_LOAD_X_MM"] = Number(key.LastLoadX);
                row["LAST_LOAD_Y_MM"] = Number(key.LastLoadY);
                row["BASE_LOAD_X_MM"] = Number(key.BaseX - key.LastLoadX);
                row["BASE_LOAD_Y_MM"] = Number(key.BaseY - key.LastLoadY);
                yield return row;
            }
            if (entry.Shots.Count == 0) yield break;
            var seen = direct ? new HashSet<(int CellNo, string ShotName)>(entry.Shots.Count) : null;
            var shotRow = CommonRow("SHOT");
            foreach (var shot in entry.Shots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = (shot.CellNo, shot.ShotName);
                if (seen is not null && !seen.Add(id))
                    throw new ArgumentException($"Duplicate Align Offset: Cell{shot.CellNo} / {shot.ShotName}");
                SetCoordinates(shotRow, shot.DesignX, shot.DesignY, shot.X, shot.Y);
                shotRow["CELL_NO"] = shot.CellNo.ToString(CultureInfo.InvariantCulture);
                shotRow["SHOT_NAME"] = shot.ShotName;
                shotRow["APPLY_STATUS"] = entry.IsInit ? "INIT" : excluded.Contains(id) ? "EXCLUDED_KEEP" : "APPLIED";
                var result = direct ? null : calculated.GetValueOrDefault(id);
                shotRow["CALCULATED_OFFSET_X_MM"] = direct ? shotRow["OFFSET_X_MM"] : Number(result?.X);
                shotRow["CALCULATED_OFFSET_Y_MM"] = direct ? shotRow["OFFSET_Y_MM"] : Number(result?.Y);
                yield return shotRow;
            }
        }

        Dictionary<string, string> CommonRow(string type) => new()
        {
            ["RECIPE_NAME"] = entry.RecipeName,
            ["ACTION"] = entry.IsInit ? "Init" : "Apply",
            ["ALGORITHM"] = entry.IsInit ? "" : CAlignInterpolation.AlgorithmName,
            ["APPLIED_AT"] = entry.ChangedAt.ToString("O", CultureInfo.InvariantCulture),
            ["LAST_LOAD_TIME"] = entry.LastLoadedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "",
            ["SOURCE"] = entry.LastLoadedAt is null ? "NOT_LOADED" : entry.IsSimulation ? "SIMULATION" : "MELSEC",
            [CDistortionLayout.Marker] = CDistortionLayout.Version,
            ["TOLERANCE_MM"] = Number(entry.Tolerance),
            ["ROW_TYPE"] = type
        };

        static void SetCoordinates(Dictionary<string, string> row, double x, double y, double? offsetX, double? offsetY)
        {
            row["DESIGN_X_MM"] = Number(x);
            row["DESIGN_Y_MM"] = Number(y);
            // These are the persisted design-coordinate offsets, without head-direction conversion.
            row["OFFSET_X_MM"] = Number(offsetX);
            row["OFFSET_Y_MM"] = Number(offsetY);
        }
    }

    private static string Number(double? value) => value is { } number ? CAlignShotOffsetData.FormatValue(number) : "";

    internal static string SafeRecipeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var result = new string(name.Select(character => invalid.Contains(character) || char.IsControl(character) ? '_' : character).ToArray())
            .Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(result)) throw new InvalidDataException("Align Offset 로그의 레시피명이 없습니다.");
        if (result.Split('.')[0].ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" or
            "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9" or
            "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9")
            result = "_" + result;
        return result;
    }
}
