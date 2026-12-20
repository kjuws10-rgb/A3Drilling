using System.Reflection;
using Drilling.Common.Correction;
using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.File.JHMI;
using Selection = Drilling.Common.Managers.ST_WAPAGE_SELECTION;

// dotnet run --project tests/Wapage [-- <Config directory with 12.18.1 defaults>]
// All writes go to the dictionary below or a newly created temporary directory.
static void Check(bool ok, string scenario)
{
    if (!ok) throw new Exception("Failed: " + scenario);
}
static async Task Reject(Func<Task> operation, string scenario)
{
    try { await operation(); }
    catch (Exception e) when (e is InvalidOperationException or InvalidDataException or OperationCanceledException) { return; }
    throw new Exception("Expected rejection: " + scenario);
}

var temp = Directory.CreateTempSubdirectory("wapage-");
const string global = Selection.UseKey;
var ids = Enumerable.Range(1, 4).Select(Selection.CameraKey).Prepend(global).ToArray();
try
{
    var file = new CMelsecMapFile(temp.FullName);
    var rows = file.LoadAll().Where(r => r.Use).ToDictionary(r => r.Id);
    var path = Path.Combine(temp.FullName, "JHMI_MELSEC_MAP.csv");
    var lines = File.ReadAllLines(path);
    var added = ids.Concat(["OPTIC_ALIVE", "OPTIC_EQ_RUN_ABLE"]).ToArray();
    foreach (var id in added)
    {
        var item = rows[id];
        var factor = id is "OPTIC_ALIVE" or "OPTIC_EQ_RUN_ABLE" ? 1d : 10000d;
        Check(item.Length == 2 && item.ReadScale == 1d / factor && item.WriteScale == factor && item.DeviceNo == 0, id);
        CMelsec.ValidateMapData(item);
    }
    Check(rows["OPTIC_ALIVE"].Address == "W4000" && rows["OPTIC_EQ_RUN_ABLE"].Address == "W400A", "Optic inputs");
    var legacy = lines.Where(line => !added.Contains(line.Split(',')[0].Trim('"'))).ToArray();
    Check(lines.Length - legacy.Length == 7, "Seven new rows");
    File.WriteAllLines(path, legacy);
    var previous = File.ReadAllBytes(path);
    var merged = file.LoadAll();
    Check(added.All(id => merged.Single(r => r.Id == id) == rows[id]) && File.ReadAllBytes(path).SequenceEqual(previous), "Non-destructive map upgrade");
    File.AppendAllLines(path, ["RESERVED,0,TEST,Reserved,0,W8073,WORD,OUT,RW,1,1,1,0,reserved"]);
    Check(!file.LoadAll().Any(r => r.Id == ids[1]), "Respect reserved second word");
    if (args.Length == 1)
    {
        foreach (var name in new[] { "JHMI_MELSEC_MAP.csv", "JHMI_SETTING.csv", "Setting/Setting.csv" })
        {
            var target = Path.Combine(temp.FullName, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(args[0], name), target, true);
        }
        var patch = file.LoadAll();
        Check(added.All(id => patch.Single(row => row.Id == id) == rows[id]), "Config / factory map parity");
        rows = patch.Where(r => r.Use).ToDictionary(r => r.Id);
    }
    else
    {
        File.WriteAllText(Path.Combine(temp.FullName, "JHMI_SETTING.csv"),
            "TAB,GROUP,NAME,DISPLAY NAME,DATA TYPE,UNIT,SHOW,USE,VALUE,MIN,MAX,DESCRIPTION\n");
        Directory.CreateDirectory(Path.Combine(temp.FullName, "Setting"));
        File.WriteAllText(Path.Combine(temp.FullName, "Setting/Setting.csv"), "TAB,NAME,VALUE\nOPTION,UNRELATED,keep\n");
    }
    var setting = new CSettingFile(temp.FullName);
    var manager = new CSettingManager(setting, null!, null!);
    var options = setting.Load(EN_SETTING_TAB.Option);
    Check(Selection.Read(options) == new Selection(false, 15), "Default OFF / stored CAM1-4");
    Check(ids.All(id => options.Single(p => p.Key == id).Show == (id == global)), "Setting visibility");
    var saved = options.Where(p => ids.Contains(p.Key)).Select(p => p with
        { Value = p.Key == ids[2] || p.Key == ids[4] ? "OFF" : "ON" }).ToArray();
    string[] UnrelatedRows() => File.ReadAllLines(Path.Combine(temp.FullName, "Setting/Setting.csv"))
        .Where(line => !line.Contains("PROCESS_WAPAGE_")).ToArray();
    var unrelated = UnrelatedRows();
    manager.SaveSection(EN_SETTING_TAB.Option, saved.Where(p => p.Key != global).ToArray());
    Check(Selection.Read(manager.LoadSection(EN_SETTING_TAB.Option)) == new Selection(false, 5), "Store while OFF");
    var visible = manager.LoadSection(EN_SETTING_TAB.Option).Where(p => p.Show && p.Use)
        .Select(p => p.Key == global ? p with { Value = "ON" } : p).ToArray();
    manager.SaveSection(EN_SETTING_TAB.Option, visible);
    Check(Selection.Read(setting.Load(EN_SETTING_TAB.Option)) == new Selection(true, 5), "Reload CAM1+3");
    var enabledFlag = visible.Single(p => p.Key == global);
    manager.SaveSection(EN_SETTING_TAB.Option, [enabledFlag with { Value = "OFF" }]);
    Check(Selection.Read(setting.Load(EN_SETTING_TAB.Option)) == new Selection(false, 5), "Remember CAMs while disabled");
    manager.SaveSection(EN_SETTING_TAB.Option, [enabledFlag]);
    var empty = saved.Where(p => p.Key != global).Select(p => p with { Value = "OFF" }).ToArray();
    await Reject(() => { manager.SaveSection(EN_SETTING_TAB.Option, empty); return Task.CompletedTask; }, "No CAM selected while enabled");
    Check(Selection.Read(setting.Load(EN_SETTING_TAB.Option)) == new Selection(true, 5), "Rejected save does not change file");
    Check(unrelated.SequenceEqual(UnrelatedRows()), "Preserve unrelated config");

    var memory = new Dictionary<string, int>();
    var writes = new List<(string Id, int Raw)>();
    var reads = new List<string>();
    var connected = true;
    string? mismatch = null;
    var io = new CAlignWapageService(() => rows.Values.ToArray(),
        () => connected ? [new(EN_EQP_MODULE.Melsec, "Fake", default, 0, false, EN_COMM_STATE.Simulation, true, "", "", "", "", null)] : [],
        (id, _) =>
        {
            reads.Add(id);
            int raw = memory.GetValueOrDefault(id, 12345);
            return (id == mismatch && raw != 0 ? 0 : raw) * rows[id].ReadScale;
        },
        (id, value, _) =>
        {
            int raw = checked((int)Math.Round(value * rows[id].WriteScale, MidpointRounding.AwayFromZero));
            memory[id] = raw;
            writes.Add((id, raw));
        });
    using var guard = CAlignWapageService.Enter();
    await Reject(() => { using var other = CAlignWapageService.Enter(); return Task.CompletedTask; }, "Concurrent editor");
    var prepare = typeof(CAlignWapageService).GetMethod("PrepareDistortion", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var points = CAlignWapageService.Points;
    foreach (var enabled in new[] { false, true })
    for (int mask = 0; mask <= 15; mask++)
    {
        var selection = new Selection(enabled, mask);
        writes.Clear();
        reads.Clear();
        memory.Clear();
        if (enabled && mask == 0)
        {
            await Reject(() => io.Publish(selection), "Empty CAM set");
            Check(writes.Count == 0, "Empty selection must not write");
            continue;
        }
        await (Task)prepare.Invoke(io, [selection, 25d, new[] { 0, 2 }, new[] { 930d, 730d, 530d }, CancellationToken.None])!;
        Check(writes.First() == (global, 0) && (!enabled || writes.Last() == (global, 10000)), "Global enable order");
        Check(memory["PROCESS_DISTORTION_COUNT"] == 20000, "Independent Distortion");
        for (int index = 0; index < 5; index++)
        {
            bool on = enabled && (index == 0 || (mask & (1 << (index - 1))) != 0);
            Check(rows[ids[index]].Address == $"W{0x8070 + index * 2:X}" && memory[ids[index]] == (on ? 10000 : 0), $"Flag {index} mask {mask}");
        }
        foreach (var point in points)
        {
            bool active = enabled && (mask & (1 << (point.Camera - 1))) != 0;
            Check(reads.Contains(point.VisionId) == active && memory.ContainsKey(point.BaseId) == active &&
                memory.ContainsKey(point.RangeId) == active, $"CAM {point.Camera} mask {mask}");
            if (active) Check(memory[point.BaseId] == 12345 && memory[point.RangeId] == 250000, "X/Y + range");
        }
        if (!enabled) continue;
        var loaded = await io.Load(selection);
        var selected = points.Where(p => selection.Enabled(p.Camera)).ToArray();
        Check(loaded.Count == selected.Length * 3, "Manual load");
        await io.SetBase(selection, selected.ToDictionary(p => p.VisionId, p => loaded[p.VisionId]), default);
        await io.SetRange(selection, CAlignWapageService.ToPixels(0.1, 0.004), default);
        Check(points.Where(p => !selection.Enabled(p.Camera)).All(p => !reads.Contains(p.VisionId) &&
            !memory.ContainsKey(p.BaseId) && !memory.ContainsKey(p.RangeId)), "Skip unselected CAMs");
    }

    writes.Clear();
    var dk = rows["PROCESS_DISTORTION_INDEX_1_POSITION"];
    Task PublishDk() => io.PublishDistortion([0, 2], [930, 730, 530]);
    foreach (var invalid in new[] { dk with { Length = 1 }, dk with { Address = "W80CE" },
        dk with { WriteScale = 1 }, dk with { ReadScale = 1 }, dk with { Use = false },
        dk with { Direction = EN_MELSEC_DIRECTION.In } })
    {
        rows[dk.Id] = invalid;
        await Reject(PublishDk, "Distortion map validation");
    }
    rows.Remove(dk.Id);
    await Reject(PublishDk, "Missing DK1 Y");
    rows[dk.Id] = dk;
    rows.Add("OVERLAP", dk with { Id = "OVERLAP", Address = "W80CB" });
    await Reject(PublishDk, "DK1 Y second word collision");
    rows.Remove("OVERLAP");
    await Reject(() => io.PublishDistortion([1, 1], [930, 730, 530]), "Duplicate DK1");
    await Reject(() => io.PublishDistortion([3], [930, 730, 530]), "Invalid DK3");
    await Reject(() => io.PublishDistortion([2], [930, 730, 214749]), "Last Y overflow");
    await Reject(() => io.PublishDistortion([2], [930, 730, 530], new CancellationToken(true)), "Cancelled DK");
    connected = false;
    await Reject(PublishDk, "Disconnected DK");
    connected = true;
    Check(writes.Count == 0, "No partial DK writes on invalid input");
    Console.WriteLine("PASS Distortion invalid map, overlap, input, cancellation and disconnect before write");

    var choice = new Selection(true, 5);
    writes.Clear();
    var original = rows[global];
    foreach (var bad in new[] { original with { Length = 1 }, original with { Address = "W8080" }, original with { WriteScale = 1 }, original with { Use = false } })
    {
        rows[global] = bad;
        await Reject(() => io.Publish(choice), "Map validation");
    }
    rows[global] = original;
    rows.Add("OVERLAP", original with { Id = "OVERLAP", Address = "W8071" });
    await Reject(() => io.Publish(choice), "Second word collision");
    rows.Remove("OVERLAP");
    connected = false;
    await Reject(() => io.Publish(choice), "Disconnected");
    connected = true;
    await Reject(() => io.Publish(choice, new CancellationToken(true)), "Cancelled");
    Check(writes.Count == 0, "No writes before validation");
    mismatch = ids[1];
    await Reject(() => io.Publish(choice), "Camera readback mismatch");
    Check(memory[global] == 0 && !writes.Contains((global, 10000)), "No enable on failed CAM write");
    mismatch = global;
    await Reject(() => io.Publish(choice), "Global readback mismatch");
    Check(memory[global] == 0 && writes.Contains((global, 10000)), "Rollback global enable");
    Console.WriteLine("PASS Wapage: 32 mode/mask combinations, map, save/reload, manual, auto, faults and recovery.");
}
finally { temp.Delete(true); }
