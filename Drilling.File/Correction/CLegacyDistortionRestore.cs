using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Drilling.Common.Correction;
using Drilling.Common.Managers;
using Drilling.Common.Recipe;
using Drilling.Common.Review;
using Drilling.File.Parser;

namespace Drilling.File.Correction;

// A legacy audit is display evidence only. An older file must never revive results
// after an Init, a failed write or a change to the active recipe.
internal static class CLegacyDistortionRestore
{
    internal static ST_DISTORTION_MEASUREMENT_SNAPSHOT? TryRead(
        string configRoot, ST_RECIPE_DEFINITION recipe, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var root = Path.GetFullPath(configRoot);
            if (root.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            var directory = Directory.GetParent(root);
            if (directory == null) return null;
            foreach (var part in new[] { "Data", "AlignOffset", CAlignOffsetLogFile.SafeRecipeName(recipe.Name) })
            {
                directory = new DirectoryInfo(Path.Combine(directory.FullName, part));
                if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            }

            // The writer uses yyMMdd_HHmmss, then numeric suffixes for same-second saves.
            var file = directory.EnumerateFiles("*.csv", SearchOption.TopDirectoryOnly)
                .Where(f => Regex.IsMatch(f.Name, @"^[0-9]{6}_[0-9]{6}(?:_[0-9]+)?\.csv$"))
                .OrderByDescending(f => f.Name[..13], StringComparer.Ordinal)
                .ThenByDescending(f => f.Name.Length).ThenByDescending(f => f.Name, StringComparer.Ordinal)
                .FirstOrDefault();
            if (file == null || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            return Read(file, recipe, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or FormatException or ArgumentException or InvalidOperationException or KeyNotFoundException or OverflowException)
        {
            return null;
        }
    }

    private static ST_DISTORTION_MEASUREMENT_SNAPSHOT? Read(FileInfo file, ST_RECIPE_DEFINITION recipe, CancellationToken token)
    {
        using var reader = new StreamReader(file.FullName, new UTF8Encoding(false, true));
        var headers = CAlignOffsetLogFile.Headers;
        var header = reader.ReadLine();
        var legacy = header == string.Join(",", headers[..^1]);
        if (!legacy && header != string.Join(",", headers)) return null;
        var width = legacy ? headers.Length - 1 : headers.Length;
        string[]? metadata = null;
        var lineNo = 1;
        IReadOnlyList<string> Next(string type)
        {
            token.ThrowIfCancellationRequested();
            var line = reader.ReadLine() ?? throw new EndOfStreamException();
            lineNo++;
            IReadOnlyList<string> row = line.Contains('"') ? CCsvParser.ParseLine(line, file.Name, lineNo) : line.Split(',');
            if (row.Count != width || row[6] != type || (!legacy && row[^1] != CDistortionLayout.Version))
                throw new InvalidDataException();
            metadata ??= row.Take(6).ToArray();
            for (var i = 0; i < metadata.Length; i++)
                if (row[i] != metadata[i]) throw new InvalidDataException();
            return row;
        }

        var parameters = new Dictionary<string, string>(recipe.Parameters.Count, StringComparer.OrdinalIgnoreCase);
        var offsets = 0;
        foreach (var item in recipe.Parameters)
        {
            token.ThrowIfCancellationRequested();
            parameters.Add(item.Key, item.Value);
            if (CAlignShotOffsetData.IsParameterKey(item.Key)) offsets++;
        }
        if (offsets == 0 || offsets % 2 != 0) return null;

        var keys = new Dictionary<string, (double X, double Y, bool Selected)>();
        var loads = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 10; i++)
        {
            var row = Next("KEY");
            var name = legacy ? CDistortionLayout.ReverseName(row[7]) : row[7];
            if (row[8] is not ("0" or "1")) return null;
            var selected = row[8] == "1";
            keys.Add(name, (Number(row[11]), Number(row[12]), selected));
            for (var axis = 0; axis < 2; axis++)
            {
                var key = $"ALIGNBASE_{name}_{(axis == 0 ? "X" : "Y")}";
                if (!selected && row[13 + axis].Length == 0 && !parameters.ContainsKey(key)) continue;
                var baseline = Number(parameters[key]);
                if (CAlignShotOffsetData.RoundValue(baseline) != Number(row[13 + axis])) return null;
                if (!selected) continue;
                var measured = Number(row[15 + axis]);
                if (!Close(baseline - measured, Number(row[17 + axis])) ||
                    !Close(baseline - measured, Number(row[19 + axis]))) return null;
                loads.Add(key, measured);
            }
        }
        if (metadata == null || metadata[0] != recipe.Name || metadata[1] != "Apply" ||
            metadata[2] != CAlignInterpolation.AlgorithmName || metadata[5] is not ("SIMULATION" or "MELSEC")) return null;
        var applied = DateTimeOffset.ParseExact(metadata[3], "O", CultureInfo.InvariantCulture);
        var loaded = DateTimeOffset.ParseExact(metadata[4], "O", CultureInfo.InvariantCulture);
        if (loaded > applied || applied.ToString("yyMMdd_HHmmss", CultureInfo.InvariantCulture) != file.Name[..13]) return null;

        var margins = new ST_ALIGN_KEY_MARGINS(keys["AK1"].X, keys["AK1"].Y);
        if (margins.X < 0 || margins.Y < 0) return null;
        var groups = new List<int>();
        var stages = new double[3];
        foreach (var index in CDistortionIndex.GateToRear)
        {
            var first = CDistortionIndex.FirstKey(index);
            var left = keys[$"DK{first}"];
            var right = keys[$"DK{first + 1}"];
            if (left.Selected != right.Selected || left.Y != right.Y) return null;
            if (left.Selected) groups.Add(index);
            stages[CDistortionIndex.Slot(index)] = CAlignShotOffsetData.RoundValue(keys["AK2"].Y - left.Y);
        }
        var geometry = CAlignKeyGeometry.Create(parameters, stages, margins);
        foreach (var key in geometry)
        {
            var row = keys[key.Name];
            if (key.Name.StartsWith("AK", StringComparison.Ordinal) && !row.Selected) return null;
            if (!Close(row.X, key.X) || !Close(row.Y, key.Y)) return null;
        }
        _ = new CAlignInterpolation(geometry, keys.Where(p => p.Value.Selected && p.Key.StartsWith("DK", StringComparison.Ordinal))
            .Select(p => p.Key).ToArray());

        // Stream in the same cell/row/column order as Calculate. Each expected X and Y
        // must exist explicitly, even if the saved correction is exactly zero.
        if (!CCellPatternCalculator.TryParseCellCount(parameters["MAX_CELL_NUMBER"], out var cells, out _) ||
            cells > offsets / 2) return null;
        for (var cell = 1; cell <= cells; cell++)
        {
            var model = CRecipeModelPixelCountReader.ReadPatternForCell(parameters, cell);
            double Placement(string suffix) => Number(parameters.GetValueOrDefault($"CELL{cell}_{suffix}", "0"));
            var definition = new ST_CELL_PATTERN_DEFINITION(cell, Placement("ALIGN_TO_1ST_PIXEL_X"),
                Placement("ALIGN_TO_1ST_PIXEL_Y"), Placement("ROTATION"), Number(parameters.GetValueOrDefault("PIXEL_SIZE", "0.09")),
                model.PixelCountX, model.PixelCountY, model.ProcessPitch,
                checked((int)Number(parameters.GetValueOrDefault("SPLITED_BEAM_COUNT", "1"))), margins.X, margins.Y);
            var layout = CCellPatternCalculator.Calculate(definition, includeShotCenters: false);
            if (!layout.IsValid) return null;
            for (var y = 0; y < layout.GroupCountY; y++)
            for (var x = 0; x < layout.GroupCountX; x++)
            {
                var row = Next("SHOT");
                var point = CCellPatternCalculator.CalculateShotCenter(definition, x, y, layout);
                var shot = CReviewShotNameFormatter.ToMatrixName(point.CellShotNo, layout.GroupCountX);
                if (row[22] is not ("APPLIED" or "EXCLUDED_KEEP") || row[10] != shot ||
                    int.Parse(row[9], CultureInfo.InvariantCulture) != cell ||
                    !Close(point.DesignX, Number(row[11])) || !Close(point.DesignY, Number(row[12]))) return null;
                for (var axis = 0; axis < 2; axis++)
                {
                    var key = CAlignShotOffsetData.ParameterKey(cell, shot, axis == 0 ? "X" : "Y");
                    var persisted = Number(row[19 + axis]);
                    if (CAlignShotOffsetData.RoundValue(Number(parameters[key])) != persisted ||
                        (row[22] == "APPLIED" && Number(row[23 + axis]) != persisted)) return null;
                    offsets--;
                }
            }
        }
        if (offsets != 0 || reader.ReadLine() != null) return null;
        var display = recipe.Parameters.Where(p => p.Key is "GLASS_SIZE_X" or "GLASS_SIZE_Y" ||
            p.Key.StartsWith("ALIGNBASE_", StringComparison.OrdinalIgnoreCase)).ToArray();
        var preview = new ST_RECIPE_DEFINITION(recipe.Id, recipe.Name, Array.AsReadOnly(display), []);
        return new(Guid.Empty, preview, "",
            groups.AsReadOnly(), new ReadOnlyDictionary<string, double>(loads), loaded)
        {
            AlignKeyMargins = margins, StageYPositions = Array.AsReadOnly(stages),
            IsLegacy = true, IsSimulation = metadata[5] == "SIMULATION"
        };
    }

    // Two independently rounded inputs can differ by up to 0.001 mm in a difference.
    private static bool Close(double a, double b) => Math.Abs(a - b) <= 0.001000001;
    private static double Number(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n)
            ? n : throw new InvalidDataException();
}
