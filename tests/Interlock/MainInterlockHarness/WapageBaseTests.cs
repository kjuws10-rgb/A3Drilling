using System.IO;
using Drilling.Common.Correction;
using Drilling.Common.Managers;
using Drilling.File.JHMI;
using Drilling.UI.Menu.Menus;

internal static class WapageBaseTests
{
    public static async Task Run(string configRoot)
    {
        var temp = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"wapage-base-{Guid.NewGuid():N}"));
        try
        {
            temp.CreateSubdirectory("Setting");
            foreach (var name in new[] { "JHMI_SETTING.csv", "Setting/Setting.csv" })
                File.Copy(Path.Combine(configRoot, name), Path.Combine(temp.FullName, name));

            CSettingManager Open() => new(new CSettingFile(temp.FullName), null!, null!);
            var all = new ST_WAPAGE_SELECTION(true, 0b1111);
            var even = new ST_WAPAGE_SELECTION(true, 0b1010);
            var live = new ST_WAPAGE_BASE_CONTEXT("RecipeA", false);
            var simulated = new ST_WAPAGE_BASE_CONTEXT("RecipeA", true);
            var other = new ST_WAPAGE_BASE_CONTEXT("RecipeB", false);
            var original = Values(0);
            var simulatedValues = Values(10);
            var otherValues = Values(20);
            var settings = Open();
            var panel = new CAlignWapagePanel();
            UpdateOptions(panel, settings);
            await panel.RestoreBaseAsync(settings.WapageBases, live);
            CheckDisplay(panel, null);

            async Task Save(ST_WAPAGE_BASE_CONTEXT context, ST_WAPAGE_SELECTION selection,
                IReadOnlyDictionary<string, double> values)
            {
                var warning = await settings.WapageBases.RememberAsync(context, selection, values);
                Require(warning is null, $"save {context}: {warning}");
            }

            await Save(live, all, original);
            await Save(simulated, all, simulatedValues);
            await Save(other, all, otherValues);

            // A new manager and view must recover the Base even without a MELSEC connection.
            settings = Open();
            panel = new CAlignWapagePanel();
            UpdateOptions(panel, settings);
            await panel.RestoreBaseAsync(settings.WapageBases, live);
            CheckDisplay(panel, original);
            Require(panel.Rows.Single(row => row.Name == "CAM1 X").BaseText == "0" &&
                panel.Rows.Single(row => row.Name == "CAM1 Y").BaseText == "-1.0625", "zero or signed precision");

            // A real Load produces a usable Vision sample. Switching context must invalidate it.
            var frame = new Dictionary<string, double>(original);
            foreach (var point in CAlignWapageService.Points)
            {
                frame[point.VisionId] = 100 + point.Camera;
                frame[point.RangeId] = 200 + point.Camera;
            }
            panel.ApplyLoad(frame, DateTimeOffset.UtcNow);
            Require(panel.LoadedVisionValues?.Count == 8 && panel.LastLoadedAt.HasValue &&
                panel.Rows.All(r => r.Vision.HasValue && r.Range.HasValue), "fresh Load");
            await panel.RestoreBaseAsync(settings.WapageBases, simulated);
            CheckDisplay(panel, simulatedValues);
            await panel.RestoreBaseAsync(settings.WapageBases, other);
            CheckDisplay(panel, otherValues);
            await panel.RestoreBaseAsync(settings.WapageBases, new ST_WAPAGE_BASE_CONTEXT("RecipeB", true));
            CheckDisplay(panel, null);
            await panel.RestoreBaseAsync(settings.WapageBases, live);
            CheckDisplay(panel, original);

            // Changing CAM2/4 must preserve both axes of CAM1/3, including the saved zero.
            var changed = Values(30);
            panel.ApplyLoad(frame, DateTimeOffset.UtcNow);
            await Save(live, even, changed);
            var merged = new Dictionary<string, double>(original);
            foreach (var point in CAlignWapageService.Points.Where(p => p.Camera is 2 or 4))
                merged[point.BaseId] = changed[point.BaseId];
            // A newer AUTO readback must invalidate a previous manual Vision sample even on the same recipe.
            await panel.RestoreBaseAsync(settings.WapageBases, live);
            CheckDisplay(panel, merged);
            panel.ResetVision();
            CheckDisplay(panel, merged);
            panel.UpdateSettings(settings.LoadSection(EN_SETTING_TAB.Option)
                .Select(p => p.Key == ST_WAPAGE_SELECTION.UseKey ? p with { Value = "OFF" }
                    : Enumerable.Range(1, 4).Any(i => p.Key == ST_WAPAGE_SELECTION.CameraKey(i))
                        ? p with { Value = "ON" } : p).ToArray());
            Require(!panel.CanMeasure && panel.Rows.All(row => row.BaseConfirmedAt.HasValue), "disabled history");
            CheckDisplay(panel, merged);
            UpdateOptions(panel, settings);
            await panel.RestoreBaseAsync(settings.WapageBases, live);
            CheckDisplay(panel, merged);

            var incomplete = Values(40);
            incomplete.Remove(CAlignWapageService.Points.Single(p => p.Camera == 4 && p.Axis == "Y").BaseId);
            Require(await settings.WapageBases.RememberAsync(live, even, incomplete) is not null, "accepted missing CAM4 Y");
            settings = Open();
            panel = new CAlignWapagePanel();
            UpdateOptions(panel, settings);
            await panel.RestoreBaseAsync(settings.WapageBases, live);
            CheckDisplay(panel, merged);
            await panel.RestoreBaseAsync(settings.WapageBases, simulated);
            CheckDisplay(panel, simulatedValues);
            await panel.RestoreBaseAsync(settings.WapageBases, other);
            CheckDisplay(panel, otherValues);
            // A damaged record cannot be used as zero, or replaced by a partial CAM update.
            var dir = Path.Combine(temp.FullName, "Setting", "WapageBase", "REAL");
            var path = Path.Combine(dir, "Base_RECIPEA.json");
            var damaged = File.ReadAllText(path).Replace("\"X\":0,", "");
            Require(damaged != File.ReadAllText(path), "damage fixture");
            File.WriteAllText(path, damaged);
            settings = Open();
            await panel.RestoreBaseAsync(settings.WapageBases, live);
            CheckDisplay(panel, null);
            Require(panel.Status.Contains("실패") &&
                await settings.WapageBases.RememberAsync(live, even, changed) is not null &&
                File.ReadAllText(path) == damaged, "unreadable Base overwrite");
            Console.WriteLine("PASS Wapage Base restart, recipe/SIM isolation, CAM2/4 merge, partial input rejection and stale Vision reset");
            Console.WriteLine("PASS Wapage same-recipe AUTO invalidation, disabled history and damaged file protection");
        }
        finally { temp.Delete(recursive: true); }
    }

    private static Dictionary<string, double> Values(int offset) => CAlignWapageService.Points.ToDictionary(
        p => p.BaseId, p => p.Axis == "X" ? offset + p.Camera - 1d : -offset - p.Camera - 0.0625);

    private static void UpdateOptions(CAlignWapagePanel panel, CSettingManager settings)
    {
        var keys = Enumerable.Range(1, 4).Select(ST_WAPAGE_SELECTION.CameraKey)
            .Append(ST_WAPAGE_SELECTION.UseKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var options = settings.LoadSection(EN_SETTING_TAB.Option)
            .Select(p => keys.Contains(p.Key) ? p with { Value = "ON", Use = true } : p).ToArray();
        panel.UpdateSettings(options);
        Require(panel.CanMeasure && panel.Selection.CameraMask == 15, "test CAM selection");
    }

    private static void CheckDisplay(CAlignWapagePanel panel, IReadOnlyDictionary<string, double>? expected)
    {
        Require(panel.LoadedVisionValues is null && panel.LastLoadedAt is null, "restored a reusable Vision sample");
        Require(panel.Rows.Count == 8, "missing camera rows");
        foreach (var row in panel.Rows)
            Require(row.Base == expected?[row.Point.BaseId] && row.Vision is null && row.Range is null, row.Name);
    }

    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException($"Wapage Base: {detail}");
    }
}
