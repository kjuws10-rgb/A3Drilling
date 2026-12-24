using Drilling.Common.Automation;
using Drilling.Common.Interface;
using Drilling.Common.InterLock;
using Drilling.Common.Managers;
using Drilling.UI.Menu.Menus;

internal static class HeadStatusTests
{
    public static void Run()
    {
        var heads = Enumerable.Range(1, 8).ToArray();
        var settings = new List<ST_SYSTEM_PARAMETER>();
        var items = new List<ST_INTERLOCK_ITEM>();
        items.AddRange(CInterLockManager.EvaluateDryRunLasers(_ =>
            new(new(false, false, false, 0) { Talon = ST_TALON_STATUS.Empty }, "OK", "", DateTimeOffset.UtcNow)));
        items.AddRange(CInterLockManager.EvaluateHeadUse(heads.ToDictionary(h => $"H{h:00}_USE", _ => "ON")));
        foreach (var h in heads)
        {
            void Set(string key, string value) => settings.Add(new(EN_SETTING_TAB.Option, $"H{h:00}_{key}", value, "", ""));
            Set("AUTOMATION_NO", h <= 4 ? "0" : "1");
            Set("X_AXIS", $"GX{h}");
            Set("Y_AXIS", $"GY{h}");
            Set("SCANNER_Z_USE", "OFF");
            foreach (var name in new[] { "BET Position", "ATT Position" })
                items.Add(new($"H{h:00} {name}", EN_INTERLOCK_LEVEL.Ok, "READY", "") { HeadNo = h });
        }

        ST_INTERLOCK_GROUP Display(string failedAxis = "")
        {
            var home = CScannerAutoHome.EvaluateDisplay(settings, axis =>
                AutoHomeTests.Good(axis, home: axis.AxisReference != failedAxis));
            return CMainInterlockGroups.Build([.. items, .. home]).Single(g => g.Item == "HEAD");
        }

        var ready = Display();
        if (ready.State != "OK" || ready.Heads.Count != 8 || ready.Details.Count != 8)
            throw new Exception("Expected one HEAD summary with 8 ready scanners.");
        string[] names = ["Laser OFF", "Laser Gate", "Laser Shutter", "BET Position", "ATT Position", "USE", "Scanner Home"];
        foreach (var h in heads)
        {
            var detail = ready.ForHead(ready.Details[h - 1].OpensHead);
            if (detail.Details.Count != names.Length ||
                !names.All(name => detail.Details.Any(d => d.Item == $"H{h:00} {name}" && d.State == "OK")))
                throw new Exception($"H{h:00} missing or duplicate status.");

            foreach (var axis in new[] { $"GX{h}", $"GY{h}" })
            {
                var failed = Display(axis);
                if (failed.State != "NOT OK" || failed.SameContent(ready) ||
                    failed.Details.Single(d => !d.IsOk).OpensHead != h ||
                    failed.Heads.Single(g => !g.IsOk).Item != $"HEAD {h}" ||
                    failed.ForHead(h).Details.Single(d => !d.IsOk).Item != $"H{h:00} Scanner Home")
                    throw new Exception($"{axis} HOME failure did not propagate to its HEAD and summary.");
            }
        }
        Console.WriteLine("PASS HEAD dry-run details and Scanner Home propagation on all 16 axes");
    }
}
