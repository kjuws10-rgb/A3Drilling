using System.Globalization;
using System.Reflection;
using Drilling.Common.Correction;
using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.File.JHMI;
using Selection = Drilling.Common.Managers.ST_WAPAGE_SELECTION;

// dotnet run --project tests/Wapage [-- <Config directory>]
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
    DistortionSettingsTests.Map(temp.CreateSubdirectory("distortion-map"), lines);
    var added = ids.Concat(["OPTIC_ALIVE", "OPTIC_EQ_RUN_ABLE", "PROCESS_DISTORTION_MODE"]).ToArray();
    foreach (var id in added)
    {
        var item = rows[id];
        var factor = id is "OPTIC_ALIVE" or "OPTIC_EQ_RUN_ABLE" ? 1d : 10000d;
        Check(item.Length == 2 && item.ReadScale == 1d / factor && item.WriteScale == factor && item.DeviceNo == 0, id);
        CMelsec.ValidateMapData(item);
    }
    Check(rows["OPTIC_ALIVE"].Address == "W4000" && rows["OPTIC_EQ_RUN_ABLE"].Address == "W400A", "Optic inputs");
    var legacy = lines.Where(line => !added.Contains(line.Split(',')[0].Trim('"'))).ToArray();
    Check(lines.Length - legacy.Length == 8, "Eight supplemental rows");
    File.WriteAllLines(path, legacy);
    var previous = File.ReadAllBytes(path);
    var merged = file.LoadAll();
    Check(added.All(id => merged.Single(r => r.Id == id) == rows[id]) && File.ReadAllBytes(path).SequenceEqual(previous), "Non-destructive map upgrade");
    File.AppendAllLines(path, ["RESERVED,0,TEST,Reserved,0,W8073,WORD,OUT,RW,1,1,1,0,reserved"]);
    Check(!file.LoadAll().Any(r => r.Id == ids[1]), "Respect reserved second word");
    File.AppendAllLines(path, ["MODE_RESERVED,0,TEST,Reserved,0,W80BF,WORD,OUT,RW,1,1,1,0,reserved"]);
    Check(!file.LoadAll().Any(r => r.Id == "PROCESS_DISTORTION_MODE"), "Respect reserved W80BF");
    if (args.Length == 1)
    {
        await DistortionSettingsTests.Recipe(temp.CreateSubdirectory("distortion-recipe"), args[0]);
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
    DistortionSettingsTests.Run(temp.CreateSubdirectory("distortion-settings"));
    var manager = new CSettingManager(setting, null!, null!);
    var options = setting.Load(EN_SETTING_TAB.Option);
    var points = CAlignWapageService.Points;
    Check(points.Count == 8 && points.Select(p => p.ToleranceKey).Distinct().Count() == 8, "Eight CAM axis settings");
    Check(points.All(p => options.Single(o => o.Key == p.ToleranceKey) is { Use: true, Show: true, Unit: "mm", Group: "ALIGN" }),
        "Eight visible ALIGN tolerances in mm");
    Check(!options.Any(p => p.Show && p.Key == CSettingManager.WapageAlignBaseToleranceKey), "Hide common tolerance");
    // A site's saved ON/OFF state is independent of the factory defaults. Exercise OFF in the disposable copy.
    var defaults = options.Where(p => ids.Contains(p.Key)).Select(p => p with { Value = p.DefaultValue }).ToArray();
    Check(Selection.Read(defaults) == new Selection(false, 15), "Default OFF / CAM1-4");
    Selection.Read(options).Validate();
    manager.SaveSection(EN_SETTING_TAB.Option, defaults);
    Check(Selection.Read(setting.Load(EN_SETTING_TAB.Option)) == new Selection(false, 15), "Reload default OFF / CAM1-4");
    Check(ids.All(id => options.Single(p => p.Key == id).Show == (id == global)), "Setting visibility");
    var saved = options.Where(p => ids.Contains(p.Key)).Select(p => p with
        { Value = p.Key == ids[2] || p.Key == ids[4] ? "OFF" : "ON" }).ToArray();
    string[] UnrelatedRows() => File.ReadAllLines(Path.Combine(temp.FullName, "Setting/Setting.csv"))
        .Where(line => !line.Contains("PROCESS_WAPAGE_")).ToArray();
    // CSettingFile retires this legacy shared entry on save. Require all other rows unchanged.
    var unrelated = UnrelatedRows().Where(line => !line.StartsWith("OPTION,SCAN_ENCODER_SCALE,", StringComparison.Ordinal)).ToArray();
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

    // Legacy form and stored value can differ. Loading must not rewrite the user's files.
    var oldRoot = Directory.CreateDirectory(Path.Combine(temp.FullName, "legacy"));
    var oldForm = Path.Combine(oldRoot.FullName, "JHMI_SETTING.csv");
    var oldPath = Path.Combine(oldRoot.CreateSubdirectory("Setting").FullName, "Setting.csv");
    const string shared = CSettingManager.WapageAlignBaseToleranceKey;
    File.WriteAllLines(oldForm, [
        "TAB,GROUP,NAME,DISPLAY NAME,DATA TYPE,UNIT,SHOW,USE,VALUE,MIN,MAX,DESCRIPTION",
        $"OPTION,ALIGN,{shared},Legacy tolerance,DOUBLE,mm,1,1,0.08,0,0,Legacy"]);
    File.WriteAllLines(oldPath, ["TAB,NAME,VALUE", "OPTION,UNRELATED,keep"]);
    var legacyManager = new CSettingManager(new CSettingFile(oldRoot.FullName), null!, null!);
    ST_SYSTEM_PARAMETER[] OldRanges() => legacyManager.ReloadSection(EN_SETTING_TAB.Option)
        .Where(p => CSettingManager.IsWapageToleranceKey(p.Key)).ToArray();
    Check(OldRanges() is { Length: 8 } initial && initial.All(p => p.Value == "0.08"), "Custom form default without stored value");
    File.AppendAllLines(oldPath, [$"OPTION,{shared},0.05"]);
    var beforeLoad = File.ReadAllBytes(oldPath);
    var beforeForm = File.ReadAllBytes(oldForm);
    Check(OldRanges().All(p => p.Value == "0.05") && beforeLoad.SequenceEqual(File.ReadAllBytes(oldPath)), "Legacy 0.05 mm read only");
    var x2 = CSettingManager.WapageToleranceKey(2, "X");
    var y3 = CSettingManager.WapageToleranceKey(3, "Y");
    File.AppendAllLines(oldPath, [$"OPTION,{x2},0.022"]);
    var edit = OldRanges().Single(p => p.Key == y3);
    legacyManager.SaveSection(EN_SETTING_TAB.Option, [edit with { Value = "0.073" }]);
    Check(OldRanges().All(p => p.Value == (p.Key == x2 ? "0.022" : p.Key == y3 ? "0.073" : "0.05")),
        "Partial edit keeps explicit axes and inherited mm");
    var afterSave = File.ReadAllLines(oldPath);
    Check(afterSave.Contains("OPTION,UNRELATED,keep") && afterSave.Contains($"OPTION,{shared},0.05") &&
        beforeForm.SequenceEqual(File.ReadAllBytes(oldForm)), "Preserve legacy and unrelated settings");
    foreach (var invalid in new[] { "-0.01", "1000000", "NaN" })
    {
        await Reject(() => { legacyManager.SaveSection(EN_SETTING_TAB.Option, [edit with { Value = invalid }]); return Task.CompletedTask; },
            $"Invalid tolerance save {invalid}");
        Check(afterSave.SequenceEqual(File.ReadAllLines(oldPath)), "Rejected range save does not change settings");
    }
    Console.WriteLine("PASS Wapage legacy default, stored tolerance, partial override and preservation");

    // GLS pixel inputs are interleaved by camera. Wapage outputs group X then Y.
    // Distortion AKs have a separate POS0 input bank and must never be used for Wapage.
    var visionRaw = new Dictionary<string, int>();
    void CheckPoint(string id, int address, bool output)
    {
        var row = rows[id];
        Check(row.DeviceNo == 0 && row.Address == $"W{address:X}" && row.Length == 2 &&
            row.DataType == EN_MELSEC_DATA_TYPE.Double && row.ReadScale == 0.0001 && row.WriteScale == 10000 &&
            row.Direction == (output ? EN_MELSEC_DIRECTION.Out : EN_MELSEC_DIRECTION.In) &&
            row.Access == (output ? EN_MELSEC_ACCESS.ReadWrite : EN_MELSEC_ACCESS.Read), $"{id} W{address:X}");
    }
    foreach (var p in points)
    {
        int camera = p.Camera - 1;
        int axis = p.Axis == "X" ? 0 : 1;
        Check(p.VisionId == $"SVID_FINEALN_CAM{p.Camera}_GLS_RESULT_{p.Axis}" &&
            p.BaseId == $"PROCESS_WAPAGE_ALIGNBASE_{p.Axis}{p.Camera}", $"CAM{p.Camera} {p.Axis} IDs");
        CheckPoint(p.VisionId, 0x11A30 + camera * 12 + axis * 2, false);
        CheckPoint(p.BaseId, 0x8080 + camera * 2 + axis * 8, true);
        CheckPoint($"DISTORTION_POS0_CAM{p.Camera}{p.Axis}", 0x10100 + camera * 4 + axis * 2, false);
        visionRaw.Add(p.VisionId, (axis == 0 ? 1 : -1) * (23101 + camera * 317));
    }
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
            int raw = memory.GetValueOrDefault(id, visionRaw.GetValueOrDefault(id, 12345));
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
    Task<IReadOnlyDictionary<string, double>> Auto(Selection selection, IReadOnlyDictionary<string, double> ranges) =>
        (Task<IReadOnlyDictionary<string, double>>)prepare.Invoke(io,
            [selection, ranges, new[] { 3, 2 }, new[] { 930d, 730d, 530d }, 1, CancellationToken.None])!;
    void CheckBaseReadback(IReadOnlyDictionary<string, double> result, Selection selection, string stage)
    {
        Check(!reads.Concat(writes.Select(w => w.Id)).Any(id => id.StartsWith("DISTORTION_POS0_", StringComparison.Ordinal)),
            $"{stage} touched Distortion AK");
        foreach (var p in points)
        {
            var active = selection.Enabled(p.Camera);
            Check(result.ContainsKey(p.BaseId) == active && reads.Contains(p.BaseId) == active &&
                writes.Any(w => w.Id == p.BaseId) == active && !writes.Any(w => w.Id == p.VisionId), $"{stage} {p.BaseId} access");
            if (active)
                Check(memory[p.BaseId] == visionRaw[p.VisionId] &&
                    Math.Abs(result[p.BaseId] - visionRaw[p.VisionId] / 10000d) < 1e-9, $"{stage} {p.BaseId} readback");
        }
    }
    await Reject(() => (Task)prepare.Invoke(io, [new Selection(false, 0), new Dictionary<string, double>(),
        new[] { 3, 2 }, new[] { 930d, 730d, 530d }, 2, CancellationToken.None])!, "SDC not implemented");
    Check(writes.Count == 0 && reads.Count == 0, "SDC started AUTO measurement");
    const string resolution = CSettingManager.AlignCameraResolutionKey;
    const decimal mmPerPixel = 0.00345m;
    var mm = new Dictionary<string, decimal> { [resolution] = mmPerPixel };
    var rawRanges = new Dictionary<string, int>();
    for (int i = 0; i < 8; i++)
    {
        var camera = i % 4 + 1;
        var axis = i < 4 ? "X" : "Y";
        var point = points.Single(p => p.Camera == camera && p.Axis == axis);
        var key = $"{shared}_CAM{camera}_{axis}";
        var address = $"W{0x80A0 + i * 2:X}";
        var row = rows[point.RangeId];
        Check(point.ToleranceKey == key && point.RangeId == $"PROCESS_WAPAGE_ALIGNBASE_RAGNE_{axis}{camera}" &&
            row.Address == address && row.Length == 2 && row.ReadScale == 0.0001 && row.WriteScale == 10000,
            $"CAM{camera} {axis} → {address}");
        mm[key] = (i + 1) * 0.011m;
        rawRanges[point.RangeId] = (int)Math.Round(mm[key] / mmPerPixel * 10000m, MidpointRounding.AwayFromZero);
    }
    var axisOptions = options.Where(p => mm.ContainsKey(p.Key))
        .Select(p => p with { Value = mm[p.Key].ToString(CultureInfo.InvariantCulture) }).ToArray();
    Check(axisOptions.Length == 9 && rawRanges.Values.Distinct().Count() == 8, "Distinct ranges + resolution");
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
            await Reject(() => Task.FromResult(CAlignWapageService.ReadRanges(axisOptions, selection)), "Empty selection range");
            await Reject(() => Auto(selection, new Dictionary<string, double>()), "Empty AUTO CAM set");
            await Reject(() => io.SetRange(selection, new Dictionary<string, double>()), "Empty manual CAM set");
            Check(writes.Count == 0, "Empty selection must not write");
            continue;
        }
        var selected = points.Where(p => selection.Enabled(p.Camera)).ToArray();
        var ranges = CAlignWapageService.ReadRanges(axisOptions, selection);
        Check(ranges.Count == selected.Length && selected.All(p =>
            Math.Abs(ranges[p.RangeId] - (double)(mm[p.ToleranceKey] / mmPerPixel)) < 1e-10), "Selected axis mm → pixels");
        var autoResult = await Auto(selection, ranges);
        CheckBaseReadback(autoResult, selection, "AUTO");
        Check(writes.First() == (global, 0) && (!enabled || writes.Last() == (global, 10000)), "Global enable order");
        Check(memory["PROCESS_DISTORTION_MODE"] == 10000 && memory["PROCESS_DISTORTION_COUNT"] == 20000 &&
            memory["PROCESS_DISTORTION_INDEX_3"] == 10000 && memory["PROCESS_DISTORTION_INDEX_3_POSITION"] == 9300000 &&
            memory["PROCESS_DISTORTION_INDEX_2"] == 10000 && memory["PROCESS_DISTORTION_INDEX_2_POSITION"] == 7300000 &&
            memory["PROCESS_DISTORTION_INDEX_1"] == 0 && memory["PROCESS_DISTORTION_INDEX_1_POSITION"] == 5300000,
            "AUTO Distortion 3+2, disabled 1, independent of Wapage");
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
            if (active) Check(memory[point.RangeId] == rawRanges[point.RangeId], "AUTO range");
        }
        writes.Clear();
        reads.Clear();
        if (!enabled)
        {
            await Reject(() => io.SetRange(selection, ranges), "Manual range while OFF");
            Check(writes.Count == 0 && reads.Count == 0, "Manual OFF has no I/O");
            continue;
        }
        // Force a difference between existing Base and fresh GLS, including the sign.
        foreach (var p in selected) memory[p.BaseId] = -visionRaw[p.VisionId];
        var loaded = await io.Load(selection);
        Check(writes.Count == 0 && reads.Count == selected.Length * 3 && loaded.Count == selected.Length * 3 &&
            reads.All(loaded.ContainsKey) &&
            selected.All(p => Math.Abs(loaded[p.VisionId] - visionRaw[p.VisionId] / 10000d) < 1e-9 &&
                Math.Abs(loaded[p.BaseId] + visionRaw[p.VisionId] / 10000d) < 1e-9 && loaded.ContainsKey(p.RangeId)),
            "Manual Load separates GLS, existing Base and Range");
        reads.Clear();
        var manualResult = await io.SetBase(selection, selected.ToDictionary(p => p.VisionId, p => loaded[p.VisionId]), default);
        CheckBaseReadback(manualResult, selection, "Manual SetBase");
        Check(points.Where(p => !selection.Enabled(p.Camera)).All(p => !reads.Contains(p.VisionId) &&
            !memory.ContainsKey(p.BaseId) && !memory.ContainsKey(p.RangeId)), "Skip unselected CAMs");
        memory.Clear();
        writes.Clear();
        reads.Clear();
        var result = await io.SetRange(selection, ranges);
        Check(writes.First() == (global, 0) && writes.Last() == (global, 10000) && writes.Count == 6 + selected.Length,
            "Manual Range writes flags plus selected axes only");
        Check(selected.All(p => memory[p.RangeId] == rawRanges[p.RangeId] && reads.Contains(p.RangeId) &&
            Math.Abs(result[p.RangeId] - rawRanges[p.RangeId] / 10000d) < 1e-9), "Manual X/Y readback");
        Check(points.Where(p => !selection.Enabled(p.Camera)).All(p =>
            !reads.Contains(p.RangeId) && !memory.ContainsKey(p.RangeId)), "Manual skip unselected range");
    }

    writes.Clear();
    var modeRow = rows["PROCESS_DISTORTION_MODE"];
    foreach (var wrong in new[] { modeRow with { Address = "W80BC" }, modeRow with { ReadScale = 1 },
        modeRow with { WriteScale = 1 }, modeRow with { Length = 4 }, modeRow with { DeviceNo = 1 } })
    {
        rows[modeRow.Id] = wrong;
        await Reject(() => io.PublishDistortionMode(2), "invalid mode map");
    }
    rows[modeRow.Id] = modeRow;
    Check(writes.Count == 0, "bad mode output touched PLC");
    var dk = rows["PROCESS_DISTORTION_INDEX_2_POSITION"];
    Task PublishDk() => io.PublishDistortion([3, 1], [930, 730, 530]);
    foreach (var invalid in new[] { dk with { Length = 1 }, dk with { Address = "W80CE" },
        dk with { WriteScale = 1 }, dk with { ReadScale = 1 }, dk with { Use = false },
        dk with { Direction = EN_MELSEC_DIRECTION.In } })
    {
        rows[dk.Id] = invalid;
        await Reject(PublishDk, "Distortion map validation");
    }
    rows.Remove(dk.Id);
    await Reject(PublishDk, "Missing Index 2 Y");
    rows[dk.Id] = dk;
    rows.Add("OVERLAP", dk with { Id = "OVERLAP", Address = "W80CB" });
    await Reject(PublishDk, "Index 2 Y second word collision");
    rows.Remove("OVERLAP");
    await Reject(() => io.PublishDistortion([1, 1], [930, 730, 530]), "Duplicate Index 1");
    await Reject(() => io.PublishDistortion([0], [930, 730, 530]), "Legacy Index 0");
    await Reject(() => io.PublishDistortion([4], [930, 730, 530]), "Invalid Index 4");
    await Reject(() => io.PublishDistortion([2], [930, 730, 214749]), "Last Y overflow");
    await Reject(() => io.PublishDistortion([2], [930, 730, 530], new CancellationToken(true)), "Cancelled DK");
    connected = false;
    await Reject(PublishDk, "Disconnected DK");
    connected = true;
    Check(writes.Count == 0, "No partial DK writes on invalid input");
    Console.WriteLine("PASS Distortion invalid map, overlap, input, cancellation and disconnect before write");

    var choice = new Selection(true, 5);
    writes.Clear();
    var validRanges = CAlignWapageService.ReadRanges(axisOptions, choice);
    mismatch = "PROCESS_WAPAGE_ALIGNBASE_Y3";
    reads.Clear();
    await Reject(() => Auto(choice, validRanges), "AUTO Base readback mismatch");
    Check(writes.Any(w => w.Id == mismatch) && reads.Contains(mismatch) && memory[global] == 0 &&
        !writes.Contains((global, 10000)), "AUTO must not enable after bad Base readback");
    mismatch = null;
    writes.Clear();
    Console.WriteLine("PASS GLS inputs, Wapage Base outputs, separate Distortion POS0, manual and AUTO Base readback");
    var lastId = points.Single(p => p.Camera == 3 && p.Axis == "Y").RangeId;
    var last = rows[lastId];
    ST_SYSTEM_PARAMETER[] ReplaceOption(string key, string value) =>
        axisOptions.Select(p => p.Key == key ? p with { Value = value } : p).ToArray();
    Task ReadOptions(ST_SYSTEM_PARAMETER[] values) => Task.FromResult(CAlignWapageService.ReadRanges(values, choice));
    await Reject(() => ReadOptions(axisOptions.Where(p => p.Key != y3).ToArray()), "Missing CAM3 Y");
    await Reject(() => ReadOptions(axisOptions.Where(p => p.Key != resolution).ToArray()), "Missing resolution");
    await Reject(() => ReadOptions(ReplaceOption(resolution, "0")), "Zero resolution");
    await Reject(() => ReadOptions(ReplaceOption(y3, "-0.001")), "Negative mm");
    await Reject(() => ReadOptions(ReplaceOption(y3, "Infinity")), "Non-finite mm");
    await Reject(() => ReadOptions(ReplaceOption(y3, "1000")), "Raw Int32 overflow after mm conversion");
    Check(CAlignWapageService.ReadRanges(ReplaceOption(y3, "0"), choice)[lastId] == 0, "Zero mm allowed");
    Check(CAlignWapageService.ReadRanges(ReplaceOption(x2, "-1"), choice).Count == 4, "Ignored unselected CAM2");
    async Task RejectRange(IReadOnlyDictionary<string, double> ranges, string reason)
    {
        await Reject(() => io.SetRange(choice, ranges), "Manual " + reason);
        await Reject(() => Auto(choice, ranges), "AUTO " + reason);
        Check(writes.Count == 0, "Invalid range must not partially write: " + reason);
    }
    var partial = new Dictionary<string, double>(validRanges);
    partial.Remove(lastId);
    await RejectRange(partial, "incomplete axis values");
    foreach (var invalid in new[] { -1d, double.NaN, double.PositiveInfinity, 214748.3648d })
        await RejectRange(new Dictionary<string, double>(validRanges) { [lastId] = invalid }, "invalid pixels");
    foreach (var invalid in new[] { last with { Address = "W80B0" }, last with { Length = 1 }, last with { Use = false },
        last with { ReadScale = 1 }, last with { WriteScale = 1 }, last with { Direction = EN_MELSEC_DIRECTION.In } })
    {
        rows[lastId] = invalid;
        await RejectRange(validRanges, "invalid range map");
    }
    rows.Remove(lastId);
    await RejectRange(validRanges, "missing range map");
    rows[lastId] = last;
    rows.Add("OVERLAP", last with { Id = "OVERLAP", Address = "W80AD" });
    await RejectRange(validRanges, "CAM3 Y second word collision");
    rows.Remove("OVERLAP");
    mismatch = lastId;
    await Reject(() => io.SetRange(choice, validRanges), "Range readback mismatch");
    Check(memory[global] == 0 && !writes.Contains((global, 10000)), "Do not enable after invalid Range readback");
    mismatch = null;
    writes.Clear();
    Console.WriteLine("PASS Wapage eight independent axes, range map, missing data, limits and readback");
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
