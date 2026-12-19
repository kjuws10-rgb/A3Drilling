using Drilling.Common.InterLock;
using Drilling.UI.Menu.Menus;

static class Program
{
    static void Main()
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

        // @보호 [MELSEC] 검증 - 운전 불가와 통신 무효는 모두 비정상이지만 Main의 상태 문구로 서로 구분한다.
        foreach (var (level, condition, detail, ok) in new[]
        {
            (EN_INTERLOCK_LEVEL.Ok, "RUN ABLE", "W400A = 101", true),
            (EN_INTERLOCK_LEVEL.Error, "RUN UNABLE", "W400A = 0", false),
            (EN_INTERLOCK_LEVEL.Warn, "INVALID", "W400A = 1", false),
            (EN_INTERLOCK_LEVEL.Warn, "INVALID", "W4000 STALE / W400A = 101", false),
            (EN_INTERLOCK_LEVEL.Warn, "OFFLINE", "MELSEC OFFLINE", false),
            (EN_INTERLOCK_LEVEL.Warn, "MAP", "W400A MAP", false)
        })
        {
            var optic = new ST_INTERLOCK_ITEM("OPTIC", level, condition, detail) { Group = "OPTIC" };
            var displayed = CMainInterlockGroups.Build([.. items, optic]);
            var summary = displayed.Single(group => group.Item == "OPTIC");
            Require(summary.IsOk == ok && summary.State == condition, detail);
            var row = summary.Details.Single();
            Require(row.IsOk == ok && row.Condition == condition && row.Detail == detail, $"OPTIC detail {detail}");
            Require(displayed.Single(group => group.Item == "HEAD").State == "OK" && common.State == "NOT OK", "OPTIC isolation");
        }
        Console.WriteLine("PASS Main interlock groups");
    }

    static ST_INTERLOCK_ITEM Check(int head, string name) => new(name, EN_INTERLOCK_LEVEL.Ok, "READY", "") { HeadNo = head };
    static ST_INTERLOCK_GROUP Head(IEnumerable<ST_INTERLOCK_ITEM> items) =>
        CMainInterlockGroups.Build(items.ToArray()).Single(group => group.Item == "HEAD");

    static void Require(bool condition, string test)
    {
        if (!condition) throw new InvalidOperationException(test);
    }
}
