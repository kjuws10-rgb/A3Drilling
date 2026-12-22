using System.Security.Cryptography;
using System.Text;
using Drilling.Common.Correction;
using Drilling.Common.Managers;
using Drilling.Common.Recipe;
using Drilling.Common.Review;
using Drilling.File.Correction;
using Drilling.File.Parser;
using IOFile = System.IO.File;

namespace Drilling.File.JHMI;

public sealed partial class CJhmiRecipeFile
{
    private const string DistortionStateKey = "DISTORTION_LAST_V1";

    // Step 2 must not parse the previous Glass's potentially one million X/Y rows into
    // editable parameters, or load the entire Recipe change history. Keep a conflict token.
    public Task<ST_RECIPE_DEFINITION?> LoadDistortionInputs(string id, CancellationToken token) =>
        ExecuteFileOperation<ST_RECIPE_DEFINITION?>(() =>
        {
            var path = GetRecipePath(id);
            return IOFile.Exists(path) ? ReadInputs(path, LoadFormItems(), token).Recipe : null;
        }, token);

    private (ST_RECIPE_DEFINITION Recipe, List<string> Retained) ReadInputs(
        string path, IReadOnlyList<ST_RECIPE_FORM_ITEM> form, CancellationToken token)
    {
        var lines = new List<string>();
        var values = new List<ST_RECIPE_VALUE>();
        var layoutRows = new List<(int Line, int Value)>();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var line in RecipeLines(path))
        {
            token.ThrowIfCancellationRequested();
            // Canonical generated lines need neither a CSV field array nor a parameter object.
            if (line.StartsWith("CELL,CELL", StringComparison.Ordinal) &&
                line.Contains("_ALIGN_OFFSET_", StringComparison.Ordinal) && !line.Contains('"'))
            {
                var end = line.IndexOf(',', 5);
                if (end > 5 && CAlignShotOffsetData.IsParameterKey(line[5..end]))
                {
                    AddLine(hash, line);
                    continue;
                }
            }
            var value = ParseRecipeLine(line);
            if (value is not null)
            {
                if (!value.Tab.Equals(CProtectWindowRecipeData.Tab, StringComparison.OrdinalIgnoreCase) ||
                    !value.Name.Equals(CProtectWindowRecipeData.CurrentCountKey, StringComparison.OrdinalIgnoreCase))
                    AddLine(hash, line);
                if (value.Tab.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase) &&
                    value.Name.Equals(DistortionStateKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (value.Tab.Equals("CELL", StringComparison.OrdinalIgnoreCase) && IsCellScopedKey(value.Name) &&
                    CAlignShotOffsetData.IsParameterKey($"CELL{GetCellNo(value.Name)}_{NormalizeCellScopedParameterName(GetCellParameterName(value.Name))}"))
                    continue;
                if (value.Name.StartsWith("ALIGNBASE_DK", StringComparison.OrdinalIgnoreCase) ||
                    value.Name.StartsWith("DISTORTION_PAIR", StringComparison.OrdinalIgnoreCase))
                    layoutRows.Add((lines.Count, values.Count));
                values.Add(value);
            }
            lines.Add(line);
        }
        if (NormalizeDistortionLayout(values, path))
        {
            // Only the staged replacement is upgraded. Keep the conflict hash tied to the original file.
            foreach (var (line, index) in layoutRows)
            {
                var row = values[index];
                lines[line] = string.Join(",", new[] { row.Tab, row.Name, row.Value }.Concat(row.Extra ?? []).Select(Escape));
            }
            lines.Add(FormatRecipeLine("DEFAULT", CDistortionLayout.Marker, CDistortionLayout.Version));
        }
        var recipe = LoadRecipe(path, form, token, values, recipeOnly: true)
            ?? throw new InvalidDataException("측정 대상 레시피가 없습니다.");
        return (recipe with { DistortionRevision = Convert.ToHexString(hash.GetHashAndReset()) }, lines);
    }

    private static IEnumerable<string> RecipeLines(string path)
    {
        // The writer uses UTF-8 BOM. Retain the CSV reader's original encoding detection for older files.
        using var stream = IOFile.OpenRead(path);
        var bom = stream.ReadByte() == 0xEF && stream.ReadByte() == 0xBB && stream.ReadByte() == 0xBF;
        return bom ? IOFile.ReadLines(path, new UTF8Encoding(false, true)) : CCsvParser.ReadLines(path);
    }

    private static void AddLine(IncrementalHash hash, string line)
    {
        hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(line.AsSpan()));
        hash.AppendData([0x0A, 0x00]);
    }

    public async Task<ST_RECIPE_DEFINITION> SaveDistortion(ST_RECIPE_DEFINITION expected,
        ST_ALIGN_OFFSET_LOG entry, CAlignOffsetLogFileBase audit, CancellationToken token)
    {
        await _fileOperationLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => CommitDistortion(expected, entry, audit, token), token).ConfigureAwait(false);
        }
        finally { _fileOperationLock.Release(); }
    }

    private async Task<ST_RECIPE_DEFINITION> CommitDistortion(ST_RECIPE_DEFINITION expected,
        ST_ALIGN_OFFSET_LOG entry, CAlignOffsetLogFileBase audit, CancellationToken token)
    {
        var path = GetRecipePath(expected.Id);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var phase = "레시피 변경 확인";
        string? auditPath = null;
        try
        {
            var form = LoadFormItems();
            var original = Revision(path);
            var (input, retained) = ReadInputs(path, form, token);
            // Manual Apply can arrive with a complete recipe instead of the slim Step 2 input.
            var current = expected.DistortionRevision == null
                ? LoadRecipe(path, form, token, recipeOnly: true)! : input;
            if (entry.RecipeId != expected.Id || entry.RecipeName != expected.Name ||
                input.DistortionRevision != (expected.DistortionRevision ?? input.DistortionRevision) ||
                !SameParameters(expected, current))
                throw new InvalidOperationException("측정 중 레시피가 변경되었습니다. 다시 측정하세요.");

            phase = "전체 Shot 및 좌표 확인";
            ValidateShots(input, entry.Shots, token);
            phase = "보정값 임시 저장";
            CCsvParser.WriteLines(temporary, retained.Concat(OffsetLines(entry.Shots, token)));

            phase = "저장값 재확인";
            // Verify the staged CSV through the same parser used on restart, including both axes.
            var data = ReadRecipeValues(temporary, token);
            var saved = LoadRecipe(path, form, token, data, recipeOnly: true)!;
            VerifyOffsets(saved, entry.Shots, token);
            var state = EncodeState(saved, entry);
            var marker = FormatRecipeLine("DEFAULT", DistortionStateKey, state);
            var encoded = Encoding.UTF8.GetBytes(marker + Environment.NewLine);
            using (var stream = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var start = stream.Seek(0, SeekOrigin.End);
                stream.Write(encoded);
                stream.Flush(true);
                stream.Position = start;
                var check = new byte[encoded.Length];
                stream.ReadExactly(check);
                if (!check.AsSpan().SequenceEqual(encoded))
                    throw new InvalidDataException("LastLoad 저장값 불일치");
            }
            if (ParseRecipeLine(marker)?.Value != state)
                throw new InvalidDataException("LastLoad 저장 형식 오류");
            var snapshot = RestoreDistortion(saved, state);
            if (!entry.IsInit && snapshot == null)
                throw new InvalidDataException("측정 위치 또는 LastLoad가 불완전합니다.");
            saved = saved with { SavedDistortion = snapshot, History = expected.History };
            phase = "측정 이력 CSV 저장";
            auditPath = await audit.Save(entry, token).ConfigureAwait(false);
            phase = "레시피 최종 교체";
            token.ThrowIfCancellationRequested();
            if (!original.SequenceEqual(Revision(path)))
                throw new InvalidOperationException("저장 중 레시피가 변경되었습니다. 다시 측정하세요.");
            token.ThrowIfCancellationRequested();
            IOFile.Replace(temporary, path, null);
            auditPath = null; // commit point: never cancel or remove a committed measurement
            try
            {
                // Per-Shot records are already present in the audit CSV. Do not duplicate them
                // in the 14-day editor history or reparse that history on the Stage path.
                _logManager.WriteRecipeModify(saved.Name, "CELL", "SHOT_GROUP", "Distortion Align Offset",
                    "-", $"{(entry.IsInit ? "INIT" : "APPLY")} {entry.Shots.Count} Shot");
                _logManager.WriteRecipeSave(saved.Name);
            }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError("Distortion history: " + ex); }
            return saved;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var reason = ex switch
            {
                UnauthorizedAccessException => "폴더 쓰기 권한 또는 읽기 전용 속성을 확인하세요.",
                IOException io when (io.HResult & 0xFFFF) is 32 or 33 => "다른 프로그램에서 CSV 파일을 사용 중입니다.",
                IOException io when (io.HResult & 0xFFFF) is 39 or 112 => "저장 공간이 부족합니다.",
                IOException io => $"파일 경로, 잠금 및 저장 공간을 확인하세요. 오류 {io.HResult & 0xFFFF}",
                InvalidDataException or InvalidOperationException => ex.Message,
                _ => ex.GetType().Name
            };
            throw new InvalidOperationException($"{phase} 실패 · {reason}", ex);
        }
        finally
        {
            if (auditPath is not null) audit.DiscardUncommitted(auditPath);
            try { IOFile.Delete(temporary); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError("Distortion temporary file: " + ex); }
        }
    }

    private static byte[] Revision(string path)
    {
        using var stream = IOFile.OpenRead(path);
        return SHA256.HashData(stream);
    }

    private static bool SameParameters(ST_RECIPE_DEFINITION expected, ST_RECIPE_DEFINITION current)
    {
        if (expected.Name != current.Name || expected.Id != current.Id) return false;
        var values = expected.Parameters.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        values.Remove(CProtectWindowRecipeData.CurrentCountKey);
        foreach (var p in current.Parameters)
            if (!p.Key.Equals(CProtectWindowRecipeData.CurrentCountKey, StringComparison.OrdinalIgnoreCase) &&
                (!values.Remove(p.Key, out var before) || before != p.Value)) return false;
        return values.Count == 0;
    }

    private static void ValidateShots(ST_RECIPE_DEFINITION input, IReadOnlyList<ST_ALIGN_SHOT_OFFSET> shots, CancellationToken token)
    {
        var values = input.Parameters.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        int count = GetActiveCellCount(input.Parameters), i = 0;
        for (int cell = 1; cell <= count; cell++)
        {
            var pattern = CRecipeModelPixelCountReader.ReadPatternForCell(values, cell);
            if (pattern.ProcessPitch <= 0) throw new InvalidDataException($"Cell {cell}의 Pitch를 확인하세요.");
            var nx = pattern.PixelCountX / pattern.ProcessPitch;
            var ny = pattern.PixelCountY / pattern.ProcessPitch;
            if (nx <= 0 || ny <= 0 || (long)nx * ny > shots.Count - i)
                throw new InvalidDataException($"Cell {cell}의 Shot 개수가 일치하지 않습니다.");
            for (int n = 1; n <= nx * ny; n++)
            {
                token.ThrowIfCancellationRequested();
                var shot = shots[i++];
                if (shot.CellNo != cell || shot.CellShotNo != n || shot.ShotName != CReviewShotNameFormatter.ToMatrixName(n, nx))
                    throw new InvalidDataException($"Cell {cell} Shot {n} 좌표가 누락되거나 중복되었습니다.");
            }
        }
        if (i == 0 || i != shots.Count) throw new InvalidDataException("전체 Shot 수가 일치하지 않습니다.");
    }

    private static IEnumerable<string> OffsetLines(IReadOnlyList<ST_ALIGN_SHOT_OFFSET> shots, CancellationToken token)
    {
        foreach (var shot in shots)
        {
            token.ThrowIfCancellationRequested();
            yield return $"CELL,CELL{shot.CellNo}_{shot.ShotName}_ALIGN_OFFSET_X,{CAlignShotOffsetData.FormatValue(shot.X)}";
            yield return $"CELL,CELL{shot.CellNo}_{shot.ShotName}_ALIGN_OFFSET_Y,{CAlignShotOffsetData.FormatValue(shot.Y)}";
        }
    }

    private static void VerifyOffsets(ST_RECIPE_DEFINITION saved, IReadOnlyList<ST_ALIGN_SHOT_OFFSET> shots, CancellationToken token)
    {
        var values = saved.Parameters.Where(p => CAlignShotOffsetData.IsParameterKey(p.Key))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        if (values.Count != 2 * shots.Count) throw new InvalidDataException("저장된 X/Y 개수가 일치하지 않습니다.");
        foreach (var shot in shots)
        {
            token.ThrowIfCancellationRequested();
            Check("X", shot.X);
            Check("Y", shot.Y);
            void Check(string axis, double value)
            {
                var key = CAlignShotOffsetData.ParameterKey(shot.CellNo, shot.ShotName, axis);
                if (!values.TryGetValue(key, out var actual) || actual != CAlignShotOffsetData.FormatValue(value))
                    throw new InvalidDataException($"{key} 저장값 불일치");
            }
        }
    }
}
