using Drilling.Common.Managers;
using Drilling.UI.Menu.Menus;

internal static class WapagePanelTests
{
    public static void Run()
    {
        static void Check(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException($"Wapage panel: {detail}");
        }
        static ST_SYSTEM_PARAMETER Item(string key, string value) =>
            new(EN_SETTING_TAB.Option, key, value, "", "", "ALIGN", key);

        var items = new List<ST_SYSTEM_PARAMETER>
        {
            Item(ST_WAPAGE_SELECTION.UseKey, "ON"),
            Item(CSettingManager.AlignCameraResolutionKey, "0.001")
        };
        for (int n = 1; n <= 4; n++)
        {
            items.Add(Item(ST_WAPAGE_SELECTION.CameraKey(n), n is 1 or 3 ? "ON" : "OFF"));
            items.Add(Item(CSettingManager.WapageToleranceKey(n, "X"), $"0.0{n}"));
            items.Add(Item(CSettingManager.WapageToleranceKey(n, "Y"), $"0.0{n + 4}"));
        }
        var panel = new CAlignWapagePanel();
        panel.UpdateSettings(items);
        Check(panel.CanMeasure && panel.Rows.Count == 4, "camera selection");
        var samples = new Dictionary<string, double>();
        foreach (var row in panel.Rows)
        {
            var p = row.Point;
            Check(p.Camera is 1 or 3, "unselected camera");
            Check(row.CalculatedText == ((p.Camera + (p.Axis == "X" ? 0 : 4)) * 10).ToString(), row.Name);
            samples.Add(p.VisionId, 1);
            samples.Add(p.RangeId, 2);
            samples.Add(p.BaseId, 3);
        }
        panel.ApplyLoad(samples, DateTimeOffset.UtcNow);
        panel.UpdateSettings(items.ToArray());
        Check(panel.LoadedVisionValues != null && panel.Rows.All(r => r.RangeText == "2"), "unchanged reload");
        panel.ApplyRange(panel.CalculatedRanges!);
        Check(panel.Rows.All(r => r.Range == r.Calculated && r.ToleranceMm != null), "range readback");
        var index = items.FindIndex(p => p.Key == CSettingManager.WapageToleranceKey(3, "Y"));
        items[index] = items[index] with { Value = "0.09" };
        panel.UpdateSettings(items);
        Check(panel.LoadedVisionValues == null && panel.Rows.Single(r => r.Name == "CAM3 Y").CalculatedText == "90",
            "range edit kept an obsolete load");
        panel.Camera3 = false;
        Check(!panel.CanMeasure && panel.Rows.Count == 2, "unsaved camera edit");
        items[0] = items[0] with { Value = "OFF" };
        panel.UpdateSettings(items);
        Check(!panel.CanMeasure && panel.Rows.Count == 0 && panel.CalculatedRanges == null, "disabled");
        Console.WriteLine("PASS Wapage panel CAM1/3 X/Y, readback, stale data reset, unsaved selection and OFF");
    }
}
