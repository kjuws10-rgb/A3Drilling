using Drilling.Common.Alarm;
using Drilling.Common.InterLock;
using Drilling.File.JHMI;
using Drilling.UI.Menu.Menus;

static class Program
{
    static async Task Main(string[] args)
    {
        if (args is ["--ptw", var ptwConfig])
        {
            await PtwMapTests.Run(ptwConfig);
            await PtwExchangeTests.Run(ptwConfig);
            await PtwPermitTests.Run(ptwConfig);
            PtwLaserTests.Run();
            Console.WriteLine("PTW PASS");
            return;
        }
        if (args is ["--mof-timing"])
        {
            MofTimingTests.Run();
            return;
        }
        if (args is ["--auto-home"])
        {
            await AutoHomeTests.Run();
            HeadStatusTests.Run();
            return;
        }
        if (args is ["--monitor-ui", var appRoot])
        {
            MonitorMultiUiTests.Run(appRoot);
            return;
        }
        if (args is ["--monitor-optics"])
        {
            await AttPreflightTests.Run();
            await OpticPollingTests.Run();
            await MonitorOpticTests.Run();
            return;
        }
        if (args is ["--laser-batch"])
        {
            await LaserBatchTests.Run();
            return;
        }
        if (args is ["--wapage-base", var wapageConfig])
        {
            await WapageBaseTests.Run(wapageConfig);
            return;
        }
        if (args is ["--mof-aux", var configPath])
        {
            MofAuxTests.Run(configPath);
            MofAuxReplayTests.Run();
            return;
        }
        if (args is ["--buffered-run"])
        {
            BufferedFeedTests.Run();
            await StageCleanupTests.Run();
            await StageReadinessTests.Run();
            await ProcessAbleDelayTests.Run();
            return;
        }
        if (args is ["--mof-zero"] or ["--mof-zero", _])
        {
            await MofZeroTests.Run();
            await MofResidualTests.Run();
            if (args.Length == 2) MofZeroTests.CheckSettings(args[1]);
            return;
        }
        if (args is ["--distortion-transfer", var rootPath])
        {
            await DistortionTransferTests.Run(rootPath);
            return;
        }
        if (args is ["--distortion-save"])
        {
            await DistortionSaveTests.Run();
            await DistortionLayoutTests.Run();
            return;
        }
        var items = Enumerable.Range(1, 8).SelectMany(head => new[]
        {
            Check(head, $"H{head:00} Laser ON"),
            Check(head, $"H{head:00} Laser Gate") with { Group = "LASER" },
            Check(head, $"H{head:00} Laser Shutter"),
            Check(head, $"H{head:00} BET Position"),
            Check(head, $"H{head:00} ATT Position"),
            Check(head, "DOE Z Position") with { Group = "HEAD" },
            Check(head, $"H{head:00} USE")
        }).ToArray();
        var groups = CMainInterlockGroups.Build(items);
        var root = groups.Single(group => group.Item.StartsWith("HEAD", StringComparison.Ordinal));
        Require(root.Item == "HEAD" && root.IsOk && root.Details.Count == 8, "single HEAD summary");
        Require(groups.Single(group => group.Item == "BET").Details.Count == 8, "device summary");
        foreach (var number in Enumerable.Range(1, 8))
        {
            var head = root.ForHead(root.Details[number - 1].OpensHead);
            Require(head.Item == $"HEAD {number}" && head.Details.Count == 7, "drill down");
            foreach (var signal in new[] { "Laser ON", "Laser Gate", "Laser Shutter" })
                Require(head.Details.Count(row => row.Item == $"H{number:00} {signal}") == 1, $"HEAD {number} {signal}");
            Require(head.Details[0].Item == $"H{number:00} Laser ON" && head.Details[^1].Item == $"H{number:00} USE", "head isolation");
            Require(head.Details.All(row => row.OpensHead is null), "leaf");
        }
        Require(root.ForHead(null) == root && root.SameContent(Head(items)), "back and unchanged refresh");
        Require(groups.All(g => g.Item != "LASER") && groups.Single(g => g.Item == "ATT").Details.Count == 8,
            "no duplicate LASER summary, ATT remains");
        foreach (var ok in new[] { true, false })
        {
            var shutter = new ST_INTERLOCK_ITEM("Laser Shutter", ok ? EN_INTERLOCK_LEVEL.Ok : EN_INTERLOCK_LEVEL.Warn,
                ok ? "SAFE" : "OPEN", "X003");
            var displayed = CMainInterlockGroups.Build([.. items, shutter]);
            var safety = displayed.Single(g => g.Item == "SAFETY");
            Require(safety.IsOk == ok && safety.Details.Single().Detail == "X003" &&
                displayed.All(g => g.Item != "LASER") && displayed.Single(g => g.Item == "HEAD").IsOk,
                "common shutter X003 appears once in SAFETY, independent of per-head shutters");
        }
        Console.WriteLine("PASS Laser ON/Gate/Shutter under HEAD only, shared X003 in SAFETY");

        foreach (var item in items)
        {
            var failed = Head(items.Select(row => row == item ? row with { Level = EN_INTERLOCK_LEVEL.Error } : row));
            Require(!failed.IsOk && !failed.ForHead(item.HeadNo).IsOk &&
                failed.Details.Count(row => !row.IsOk) == 1, $"single failure {item.HeadNo} {item.Signal}");
        }
        var error = items[3] with { Level = EN_INTERLOCK_LEVEL.Warn };
        var changed = Head(items.Append(error));
        Require(!changed.IsOk && !Head(items.Append(error with { Level = EN_INTERLOCK_LEVEL.Ok, BlocksAutoRun = true })).IsOk, "warning and blocker");
        Require(!changed.SameContent(Head(items.Append(error with { Detail = "updated" }))), "detail-only refresh");
        Require(!Head(items.Where(item => item.Signal != "H02 USE")).ForHead(2).IsOk, "missing USE");
        Require(!Head(items.Where(item => item.HeadNo != 7)).ForHead(7).IsOk, "missing head");
        Require(Head([]).Details.All(row => !row.IsOk), "empty snapshot");
        var common = Head(items.Append(new("Scanner Ready", EN_INTERLOCK_LEVEL.Warn, "OFF", "")));
        Require(!common.IsOk && common.Details.Count == 9 && common.Details[8].OpensHead is null &&
            common.Heads.All(head => head.IsOk), "common scanner signal only once");

        // @보호 [MELSEC] 검증 - Main에는 종합 판정만 표시하고 상세 화면에는 OPTIC 원인을 유지한다.
        foreach (var (level, condition, detail, ok) in new[]
        {
            (EN_INTERLOCK_LEVEL.Ok, "RUN ABLE", "W400A = 101", true),
            (EN_INTERLOCK_LEVEL.Error, "RUN UNABLE", "W400A = 0", false),
            (EN_INTERLOCK_LEVEL.Warn, "INVALID", "W400A = 1", false),
            (EN_INTERLOCK_LEVEL.Warn, "INVALID", "W400A STALE", false),
            (EN_INTERLOCK_LEVEL.Warn, "OFFLINE", "MELSEC OFFLINE", false),
            (EN_INTERLOCK_LEVEL.Warn, "MAP", "W400A MAP", false)
        })
        {
            var optic = new ST_INTERLOCK_ITEM("OPTIC", level, condition, detail) { Group = "OPTIC" };
            var displayed = CMainInterlockGroups.Build([.. items, optic]);
            var summary = displayed.Single(group => group.Item == "OPTIC");
            Require(summary.IsOk == ok && summary.State == (ok ? "OK" : "NOT OK"), $"OPTIC summary {condition}: {summary.State}");
            var row = summary.Details.Single();
            Require(row.IsOk == ok && row.State == summary.State && row.Condition == condition && row.Detail == detail,
                $"OPTIC detail {detail}");
            Require(displayed.Single(group => group.Item == "HEAD").State == "OK" && common.State == "NOT OK", "OPTIC isolation");
        }
        var offline = CInterLockManager.EvaluateOptic(null);
        var offlineGroup = CMainInterlockGroups.Build([offline]).Single(group => group.Item == "OPTIC");
        var mapGroup = CMainInterlockGroups.Build([offline with { State = "MAP" }]).Single(group => group.Item == "OPTIC");
        Require(offlineGroup.State == "NOT OK" && offlineGroup.Details.Single().Condition == "OFFLINE", "OPTIC offline");
        Require(mapGroup.State == "NOT OK" && !offlineGroup.SameContent(mapGroup), "OPTIC cause change must refresh details");
        Console.WriteLine("PASS Main interlock groups and OPTIC OK/NOT OK with diagnostic details");
        await VerifyOpticAlarm(args.SingleOrDefault());
        AutoMenuTests.Run();
        SequenceColorTests.Run();
        WapagePanelTests.Run();
        await OpticAutoTests.Run();
        await ManualAlignTests.Run();
        if (args.Length == 1) await DistortionTransferTests.Run(args[0]);
    }

    // Optional argument: path to the matching Config folder. Tests never update that folder.
    static async Task VerifyOpticAlarm(string? config)
    {
        static bool IsOpticAlarm(ST_ALARM_DEFINITION row) =>
            row.Code is 1319 or 1320 || row.Id.Equals("OPTIC_ALIVE_TIMEOUT", StringComparison.OrdinalIgnoreCase) ||
            row.Id.Equals("OPTIC_EQ_RUN_UNABLE", StringComparison.OrdinalIgnoreCase);
        const string testId = "TEST";
        var temp = System.IO.Directory.CreateTempSubdirectory("optic-alarm-");
        try
        {
            var catalog = new CAlarmListFile(temp.FullName);
            System.IO.File.WriteAllText(catalog.FilePath,
                "CODE,GROUP,ID,LEVEL,CAUSE,SOLUTION,CIM_ADRESS\n1,TEST,TEST,LIGHT,test,test,\n");
            Require(!catalog.Load().Any(IsOpticAlarm), "Do not inject OPTIC alarms into legacy catalogs");
            if (config != null)
                Require(!new CAlarmListFile(config).Load().Any(IsOpticAlarm), "Unexpected OPTIC alarm in Config");
            Console.WriteLine("PASS no OPTIC alarms 1319 or 1320 in catalog");

            var history = new History();
            var alarms = new CAlarmManager(history);
            alarms.InitializeDefinitions(catalog);
            Require(alarms.SetAlarm(testId) && !alarms.SetAlarm(testId), "Suppress duplicate test alarms");
            Require(alarms.CurAlarm.Single() is { Id: testId, Code: 1, Severity: EN_ALARM_LEVEL.Warning }, "Test warning level");
            await alarms.FlushHistoryAsync();
            Require(history.Count == 1, "Duplicate test alarm history");
            alarms.Reset();
            Require(alarms.CurAlarm.Count == 0 && alarms.SetAlarm(testId), "Re-arm test alarm on RESET");
            await alarms.FlushHistoryAsync();
            Require(history.Count == 2 && alarms.CurAlarm.Single().Id == testId, "Test alarm recurrence");
            Console.WriteLine("PASS LIGHT test alarm history, deduplication and RESET");
        }
        finally { temp.Delete(true); }
    }

    private sealed class History : IAlarmHistoryStore
    {
        public int Count { get; private set; }
        public void Append(ST_ALARM_DATA alarm) => Count++;
        public ST_ALARM_HISTORY_RESULT Read(DateTime from, DateTime through, CancellationToken token = default)
            => throw new NotSupportedException();
    }

    static ST_INTERLOCK_ITEM Check(int head, string name) => new(name, EN_INTERLOCK_LEVEL.Ok, "READY", "") { HeadNo = head };
    static ST_INTERLOCK_GROUP Head(IEnumerable<ST_INTERLOCK_ITEM> items) =>
        CMainInterlockGroups.Build(items.ToArray()).Single(group => group.Item == "HEAD");

    static void Require(bool condition, string test)
    {
        if (!condition) throw new InvalidOperationException(test);
    }
}
