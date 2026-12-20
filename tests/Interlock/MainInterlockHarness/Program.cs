using Drilling.Common.Alarm;
using Drilling.Common.InterLock;
using Drilling.File.JHMI;
using Drilling.UI.Menu.Menus;

static class Program
{
    static async Task Main(string[] args)
    {
        var items = Enumerable.Range(1, 8).SelectMany(head => new[]
        {
            Check(head, $"H{head:00} Laser ON"),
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
            Require(head.Item == $"HEAD {number}" && head.Details.Count == 5, "drill down");
            Require(head.Details[0].Item == $"H{number:00} Laser ON" && head.Details[^1].Item == $"H{number:00} USE", "head isolation");
            Require(head.Details.All(row => row.OpensHead is null), "leaf");
        }
        Require(root.ForHead(null) == root && root.SameContent(Head(items)), "back and unchanged refresh");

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
            (EN_INTERLOCK_LEVEL.Error, "ALIVE ALARM", "W4000 ALIVE 10초 이상 동일값 수신", false),
            (EN_INTERLOCK_LEVEL.Warn, "INVALID", "W400A = 1", false),
            (EN_INTERLOCK_LEVEL.Warn, "INVALID", "W4000 STALE / W400A = 101", false),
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
        await OpticAutoTests.Run();
    }

    // Optional argument: path to the matching Config folder. Tests never update that folder.
    static async Task VerifyOpticAlarm(string? config)
    {
        const string id = "OPTIC_ALIVE_TIMEOUT";
        const string runId = "OPTIC_EQ_RUN_UNABLE";
        var temp = System.IO.Directory.CreateTempSubdirectory("optic-alarm-");
        try
        {
            var catalog = new CAlarmListFile(temp.FullName);
            System.IO.File.WriteAllText(catalog.FilePath,
                "CODE,GROUP,ID,LEVEL,CAUSE,SOLUTION,CIM_ADRESS\n1,TEST,TEST,LIGHT,test,test,\n");
            var defaults = catalog.Load();
            var fallback = defaults.Single(r => r.Id == id);
            var runFallback = defaults.Single(r => r.Id == runId);
            Require(runFallback is { Code: 1320, Group: "OPTIC", Level: "LIGHT" }, "W400A legacy fallback");
            if (config != null)
            {
                catalog = new CAlarmListFile(config);
                Require(System.IO.File.ReadLines(catalog.FilePath).Count(line => line.StartsWith($"1319,OPTIC,{id},LIGHT,")) == 1,
                    "Config alarm entry");
                Require(System.IO.File.ReadLines(catalog.FilePath).Count(line => line.StartsWith($"1320,OPTIC,{runId},LIGHT,")) == 1,
                    "W400A Config alarm entry");
                var configured = catalog.Load();
                Require(configured.Single(r => r.Id == id) == fallback && configured.Single(r => r.Id == runId) == runFallback,
                    "Config and legacy defaults differ");
            }
            var history = new History();
            var alarms = new CAlarmManager(history);
            alarms.InitializeDefinitions(catalog);
            Require(alarms.SetAlarm(id) && !alarms.SetAlarm(id), "Suppress duplicate ALIVE alarms");
            Require(alarms.CurAlarm.Single() is { Code: 1319, Severity: EN_ALARM_LEVEL.Warning }, "ALIVE level");
            await alarms.FlushHistoryAsync();
            Require(history.Count == 1, "Duplicate ALIVE history");
            alarms.Reset();
            Require(alarms.CurAlarm.Count == 0 && alarms.SetAlarm(id), "Re-arm on RESET");
            await alarms.FlushHistoryAsync();
            Require(history.Count == 2, "Record recurrence");
            Console.WriteLine("PASS OPTIC_ALIVE_TIMEOUT 1319 LIGHT, catalog, deduplication, history and RESET");

            Require(alarms.SetAlarm(runId) && !alarms.SetAlarm(runId), "Suppress duplicate W400A alarms");
            Require(alarms.CurAlarm.Count == 2 && alarms.CurAlarm.Single(a => a.Id == runId) is
                { Code: 1320, Severity: EN_ALARM_LEVEL.Warning }, "W400A is independent of ALIVE");
            await alarms.FlushHistoryAsync();
            Require(history.Count == 3, "Duplicate W400A history");
            alarms.Reset();
            Require(alarms.CurAlarm.Count == 0 && alarms.SetAlarm(runId), "Re-arm W400A on RESET");
            await alarms.FlushHistoryAsync();
            Require(history.Count == 4 && alarms.CurAlarm.Single().Id == runId, "Standalone W400A recurrence");
            Console.WriteLine("PASS OPTIC_EQ_RUN_UNABLE 1320 LIGHT, independent history, deduplication and RESET");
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
