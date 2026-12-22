using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Drilling.Common.Managers;
using Drilling.File.JHMI;

internal static class DistortionLayoutTests
{
    public static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory("distortion-layout-");
        try { await Verify(root.CreateSubdirectory("Config")); }
        finally { root.Delete(recursive: true); }
        Console.WriteLine("PASS legacy DK bases, verified LastLoad, same-position migration, repeated save and copy");
    }

    private static async Task Verify(DirectoryInfo config)
    {
        const string marker = "DEFAULT,DISTORTION_DK_LAYOUT,2";
        var path = Path.Combine(config.CreateSubdirectory("RECIPE").FullName, "Original.csv");
        var fields = new List<string> { "COMMON,MAX_CELL_NUMBER,1", "COMMON,GLASS_SIZE_X,100", "COMMON,GLASS_SIZE_Y,100" };
        foreach (var name in new[] { "AK1", "AK2", "AK3", "AK4", "DK1", "DK2", "DK3", "DK4", "DK5", "DK6" })
        foreach (var axis in new[] { "X", "Y" })
            fields.Add($"COMMON,ALIGNBASE_{name}_{axis},{name[2]}{(axis == "X" ? 1 : 2)}");
        var form = fields.Select((line, i) =>
        {
            var parts = line.Split(',');
            return $"{parts[0]},TEST,{parts[1]},{parts[1]},{parts[1]},STRING,,1,1,0,1,0,0,0,,{i + 1}";
        });
        File.WriteAllLines(Path.Combine(config.FullName, "JHMI_RCP.csv"), form.Prepend(
            "TAB,GROUP,NAME,DISPLAY NAME,CIM NAME,DATA TYPE,UNIT,SHOW,USE,VALUE,SCALE,CHANGE LIMIT,MIN,MAX,DESCRIPTION,ORDER"));
        // Freeze the 12.22.0 format, independent of the current state writer. Only physical slot 0 (Gate) was selected.
        var readings = new Dictionary<string, double>();
        foreach (var pair in fields.Skip(3).Take(12).Select(line => line.Split(',')))
            readings.Add(pair[1], int.Parse(pair[2]) - 0.0123);
        var measurement = new
        {
            RunId = Guid.NewGuid(), RecipeId = "Original", GlassId = "Legacy", Simulation = true,
            LoadedAt = DateTimeOffset.UtcNow, StageY = new[] { 80d, 50d, 20d }, Margins = new ST_ALIGN_KEY_MARGINS(5, 5),
            Groups = new[] { 0 }, Readings = readings, Signature = ""
        };
        var signed = new StringBuilder(JsonSerializer.Serialize(measurement)).Append('\n');
        foreach (var pair in fields.Select(line => line.Split(',')))
            signed.Append(pair[1]).Append('\n').Append(pair[2]).Append('\n');
        var signature = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(signed.ToString())));
        var payload = JsonSerializer.Serialize(measurement with { Signature = signature });
        var original = fields.Append("DEFAULT,DISTORTION_LAST_V1,\"" + payload.Replace("\"", "\"\"") + "\"").ToArray();
        File.WriteAllLines(path, original);
        var store = new CJhmiRecipeFile(config.FullName);
        async Task<ST_RECIPE_DEFINITION> Read(string id = "Original")
        {
            var recipe = await store.Find(id) ?? throw new InvalidOperationException("Missing " + id);
            CheckBases(recipe);
            if (id == "Original")
            {
                var frame = recipe.SavedDistortion;
                if (frame == null || !frame.Groups.SequenceEqual(new[] { 3 }) || frame.LastLoads.Count != 12
                    || frame.LastLoads["ALIGNBASE_DK5_X"] != readings["ALIGNBASE_DK1_X"]
                    || frame.LastLoads["ALIGNBASE_DK6_Y"] != readings["ALIGNBASE_DK2_Y"]
                    || frame.LastLoads.ContainsKey("ALIGNBASE_DK1_X"))
                    throw new InvalidOperationException("Legacy Gate LastLoad was lost or reassigned to Rear");
            }
            return recipe;
        }

        var first = await Read();
        CheckBases((await store.LoadDistortionInputs("Original", default))!);
        if (!File.ReadAllLines(path).SequenceEqual(original)) throw new InvalidOperationException("Read modified a recipe");
        await store.Save(first);
        await store.Save(await Read());
        await store.IncrementProtectWindowCount("Original");
        var saved = await Read();
        if (File.ReadAllLines(path).Count(x => x == marker) != 1) throw new InvalidOperationException("Layout marker missing or repeated");
        await store.CreateCopy(saved with { Id = "Copy", Name = "Copy" }, "Original", []);
        await Read("Copy");
        await store.Rename("Copy", "Renamed");
        await Read("Renamed");

        File.WriteAllLines(path, original.Select(row => row.Replace("DK1_X,11", "DK1_X,99")));
        if ((await store.Find("Original"))?.SavedDistortion != null) throw new InvalidOperationException("Changed Base restored obsolete LastLoad");
        foreach (var invalid in new[] { fields.Append("DEFAULT,DISTORTION_DK_LAYOUT,3"), fields.Append(marker).Append(marker),
            fields.SkipLast(1), fields.Append(fields[^1]) })
        {
            File.WriteAllLines(path, invalid);
            try { await store.Find("Original"); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Ambiguous DK layout accepted");
        }
    }

    private static void CheckBases(ST_RECIPE_DEFINITION recipe)
    {
        var originalNumbers = new[] { 5, 6, 3, 4, 1, 2 };
        for (int dk = 1; dk <= 6; dk++)
        foreach (var axis in new[] { "X", "Y" })
        {
            var key = $"ALIGNBASE_DK{dk}_{axis}";
            if (recipe.Parameters.Single(item => item.Key == key).Value != $"{originalNumbers[dk - 1]}{(axis == "X" ? 1 : 2)}")
                throw new InvalidOperationException("Wrong physical DK base at " + key);
        }
    }
}
