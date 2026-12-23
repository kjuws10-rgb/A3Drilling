using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Drilling.Common.Correction;
using Drilling.Common.Interface;
using Drilling.File.JHMI;
using Drilling.Common.Managers;
using Drilling.UI.Menu.Menus;
using Drilling.UI.Popup;

internal static class DistortionTransferTests
{
    // Keep the expected addresses independent of the map and production ID builder.
    private const int First = 0x80BE;
    private static readonly int[] GateToRear = [3, 2, 1];
    private static readonly string[] Ids =
    [
        "PROCESS_DISTORTION_MODE", "PROCESS_DISTORTION_COUNT",
        "PROCESS_DISTORTION_INDEX_1", "PROCESS_DISTORTION_INDEX_2", "PROCESS_DISTORTION_INDEX_3",
        "PROCESS_DISTORTION_INDEX_1_POSITION", "PROCESS_DISTORTION_INDEX_2_POSITION", "PROCESS_DISTORTION_INDEX_3_POSITION"
    ];
    private static int[] Selected(int mask) => GateToRear.Where((_, slot) => (mask & (1 << slot)) != 0).ToArray();

    public static async Task Run(string configRoot)
    {
        // CMelsecMapFile generates a default file if missing. Never create one in a supplied Config.
        Require(File.Exists(Path.Combine(configRoot, "JHMI_MELSEC_MAP.csv")), "Config map missing");
        var all = new CMelsecMapFile(configRoot).LoadAll();
        VerifyResults(all);
        VerifyPreview();
        VerifyAk1Coordinates();
        VerifyMeasuredMarks();
        var map = all
            .Where(row => row.Group is "DISTORTION" or "VISION_DISTORTION_DATA" || row.Id.StartsWith("PROCESS_WAPAGE_", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        for (int i = 0; i < Ids.Length; i++)
        {
            var row = map.Single(item => item.Id == Ids[i]);
            Require(row is { Use: true, DeviceNo: 0, DataType: EN_MELSEC_DATA_TYPE.Double, Length: 2,
                Direction: EN_MELSEC_DIRECTION.Out, Access: EN_MELSEC_ACCESS.ReadWrite, ReadScale: 0.0001,
                WriteScale: 10000, PollMs: 0 } && row.Address == $"W{First + i * 2:X}", $"unexpected map for {Ids[i]}");
        }

        var api = new MemoryApi();
        var manager = new CInterfaceManager(simulationMode: false, melsecMap: map, melsecNetApi: api);
        RegisterTestDevice(manager);
        using var plc = manager.Melsec;
        plc.Initialize();
        plc.Open();
        var service = new CAlignWapageService(manager);
        using var guard = CAlignWapageService.Enter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        for (int mask = 0; mask < 8; mask++)
        {
            var groups = Selected(mask);
            double[] positions = [930.1256 + mask, -730.9876, 530.0001];
            int[] expected = [10000, groups.Length * 10000, ((mask >> 2) & 1) * 10000, ((mask >> 1) & 1) * 10000,
                (mask & 1) * 10000, 5300001, -7309876, 9301256 + mask * 10000];

            api.Reset();
            await service.PublishDistortion(groups, positions, timeout.Token);
            Require(api.WriteCount == 8 && api.Raw.SequenceEqual(expected), $"bad raw values, group mask {mask}: {string.Join(",", api.Raw)}");
            for (int i = 0; i < Ids.Length; i++)
            {
                var sample = plc.GetCachedValue(Ids[i]);
                Require(api.ReadAfterWrite[i] && sample is { IsValid: true, Value: double value }
                    && Math.Abs(value - expected[i] / 10000d) < 1e-7, $"missing feedback for {Ids[i]}, group mask {mask}");
            }
            await VerifyInterpolation(manager, mask, timeout.Token);
        }
        Console.WriteLine("PASS IPS default, W80BE..W80CD all 8 masks, signed fractional Y, raw words, POS inputs and interpolation");

        api.Reset();
        await service.PublishDistortion([3, 1], [930, -730.5, 530], 2, timeout.Token);
        Require(api.WriteCount == 8 && api.Raw.SequenceEqual([20000, 20000, 10000, 0, 10000, 5300000, -7305000, 9300000])
            && api.ReadAfterWrite.All(ok => ok), "SDC mode or existing 7 fields changed");
        Require(plc.GetCachedValue("PROCESS_DISTORTION_MODE") is { IsValid: true, Value: double sdc } && sdc == 2,
            "SDC W80BE readback was not scaled to 2");

        // Mismatched operating modes and pixel frames must fail before the very first AK/DK read.
        foreach (var (configuredMode, rawMode) in new[] { (2, 20000), (2, 10000), (1, 20000), (1, 0) })
        {
            api.Reset();
            api.Raw[0] = rawMode;
            var cycle = CreateCycle(manager, 7, configuredMode);
            bool blocked = false;
            try { await cycle.LoadResults(timeout.Token); }
            catch (Exception error) when (error is InvalidOperationException or NotSupportedException or InvalidDataException) { blocked = true; }
            Require(blocked && api.VisionReads == 0 && api.WriteCount == 0,
                $"unexpected Vision access for setting {configuredMode}, raw mode {rawMode}");
        }
        Console.WriteLine("PASS SDC and W80BE mismatch never read AK/DK into the IPS path");

        foreach (int invalid in new[] { 0, 3, -1, 10000 })
        {
            api.Reset();
            bool blocked = false;
            try { await service.PublishDistortion([3, 1], [930, -730.5, 530], invalid, timeout.Token); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException) { blocked = true; }
            Require(blocked && api.WriteCount == 0, $"invalid mode {invalid} must fail before the first write");
        }
        Console.WriteLine("PASS W80BE SDC raw 20000, decoded 2, invalid and pre-scaled modes blocked");

        foreach (var invalid in new int[][] { [0], [1, 4], [2, 2] })
        {
            api.Reset();
            bool blocked = false;
            try { await service.PublishDistortionSelection(invalid, timeout.Token); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException) { blocked = true; }
            Require(blocked && api.WriteCount == 0, "invalid or duplicate Index reached the PLC");
        }
        foreach (int address in new[] { 0x80C0, 0x80C2, 0x80C4, 0x80C6 })
        {
            api.Reset();
            api.CorruptAddress = address;
            bool rejected = false;
            try { await service.PublishDistortionSelection([3, 1], timeout.Token); }
            catch (InvalidOperationException error) when (error.Message.Contains($"W{address:X}", StringComparison.Ordinal))
            {
                rejected = api.Corrupted;
            }
            Require(rejected && api.WriteCount == 4, $"selection did not reject mismatched W{address:X} feedback");
        }
        Console.WriteLine("PASS invalid Index rejected before write, mismatched Count and each Index rejected after write");

        foreach (int address in new[] { 0x80BE, 0x80CA })
        {
            api.Reset();
            api.CorruptAddress = address;
            var rejected = false;
            try { await service.PublishDistortion([3, 1], [930, -730.5, 530], timeout.Token); }
            catch (InvalidOperationException error) when (error.Message.Contains($"W{address:X}", StringComparison.Ordinal))
            {
                rejected = api.Corrupted;
            }
            Require(rejected, $"a successful send with incorrect W{address:X} feedback must fail");
        }
        Require(api.ForeignWrites == 0, "Wapage, handshake or adjacent words were touched");
        Console.WriteLine("PASS Distortion rejects mismatched W80BE/W80CA feedback and isolates non-Distortion outputs");
        guard.Dispose();
        api.Reset();
        await VerifySettings(configRoot, manager, api);
        await RecipeDistortionWorkflowTests.Run(configRoot, manager, api);
        await AlignVisionBaseTests.Run(configRoot);
    }

    private static void VerifyResults(IReadOnlyList<ST_MELSEC_MAP_DATA> map)
    {
        // AK POS0 is independent of the three selectable Distortion indices.
        void Check(string key, int pos, int camera, int address, string label)
        {
            foreach (var axis in new[] { "X", "Y" })
            {
                var id = $"DISTORTION_POS{pos}_CAM{camera}{axis}";
                var row = map.Single(p => p.Id == id);
                Require(CAlignDistortionCycle.ResultId($"ALIGNBASE_{key}_{axis}") == id &&
                    row is { Use: true, Direction: EN_MELSEC_DIRECTION.In, Access: EN_MELSEC_ACCESS.Read,
                        ReadScale: 0.0001, Length: 2, PollMs: 0 } &&
                    row.Address == $"W{address + (axis == "X" ? 0 : 2):X}", $"{key} {axis} result address");
                var simulation = new CMelsecStageSimulationRow(row, _ => { });
                Require(simulation.Name == $"{label} {axis} (mm)", $"simulation label for {id}");
            }
        }
        for (var camera = 1; camera <= 4; camera++)
            Check($"AK{camera}", 0, camera, 0x10100 + (camera - 1) * 4, $"AK{camera}");
        Check("DK1", 1, 2, 0x10114, "Index 1 / DK1");
        Check("DK2", 1, 4, 0x10118, "Index 1 / DK2");
        Check("DK3", 2, 2, 0x10120, "Index 2 / DK3");
        Check("DK4", 2, 4, 0x10124, "Index 2 / DK4");
        Check("DK5", 3, 2, 0x1012C, "Index 3 / DK5");
        Check("DK6", 3, 4, 0x10130, "Index 3 / DK6");
        Console.WriteLine("PASS Distortion AK POS0, DK pairs, 20 X/Y result addresses and simulation labels");
    }

    // Give every camera and axis a unique signed reading. Check the actual input path
    // and the interpolated corrections against physical coordinates, not against ResultId.
    private static CAlignDistortionCycle CreateCycle(CInterfaceManager manager, int mask, int mode)
    {
        static ST_RECIPE_PARAMETER Parameter(string key, string value) => new(key, value, "mm", "", "0", Key: key);
        var recipe = new ST_RECIPE_DEFINITION("test", "test", [
            Parameter("GLASS_SIZE_X", "800"), Parameter("GLASS_SIZE_Y", "1200"),
            .. CAlignBaseData.ParameterKeys.Select(key => Parameter(key, "0"))
        ], []);
        var cycle = new CAlignDistortionCycle(manager, null!, null!, null!, _ => throw new InvalidOperationException());
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void Set(string field, object value) => typeof(CAlignDistortionCycle).GetField(field, flags)!.SetValue(cycle, value);
        Set("_recipe", recipe);
        Set("_distortionMode", mode);
        Set("_groups", Selected(mask));
        Set("_stageYPositions", new double[] { 930, 730, 530 });
        Set("_alignKeyMargins", new ST_ALIGN_KEY_MARGINS(10, 10));
        return cycle;
    }

    private static async Task VerifyInterpolation(CInterfaceManager manager, int mask, CancellationToken token)
    {
        var cycle = CreateCycle(manager, mask, 1);
        await cycle.LoadResults(token);
        var keys = typeof(CAlignDistortionCycle).GetMethod("Keys", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<ST_ALIGN_INTERPOLATION_KEY[]>>(cycle)();
        var selected = keys.Where(k => k.Name.StartsWith("DK") && k.CorrectionX.HasValue).Select(k => k.Name).ToArray();
        var model = new CAlignInterpolation(keys, selected);
        foreach (var (bit, dk, y, address) in new[] { (4, 1, 660, 0x10114), (2, 3, 460, 0x10120), (1, 5, 260, 0x1012C) })
        for (int side = 0; side < 2; side++)
        {
            var key = keys.Single(k => k.Name == $"DK{dk + side}");
            var x = side == 0 ? 10 : 790;
            Require(key.X == x && key.Y == y, $"geometry {key.Name}");
            if ((mask & bit) == 0)
            {
                Require(key.CorrectionX is null && key.CorrectionY is null, $"unselected {key.Name}");
                continue;
            }
            var correction = model.Evaluate(x, y);
            var sample = address + 4 * side - 0x10100 + 1;
            Require(Math.Abs(correction.X + sample * 0.0001) < 1e-9 &&
                Math.Abs(correction.Y - (sample + 2) * 0.0001) < 1e-9, $"interpolation {key.Name}, mask {mask}");
        }
    }

    private static void VerifyPreview()
    {
        static ST_RECIPE_PARAMETER Parameter(string key, string value) => new(key, value, "mm", "", "0", Key: key);
        var recipe = new ST_RECIPE_DEFINITION("test", "test", [
            Parameter("GLASS_SIZE_X", "800"), Parameter("GLASS_SIZE_Y", "1200"),
            .. CAlignBaseData.ParameterKeys.Select(key => Parameter(key, "0"))
        ], []);
        var results = new CMainDistortionResultsPanel();
        double[] positions = [930, 730, 530];
        string[][] pairs = [["DK5", "DK6"], ["DK3", "DK4"], ["DK1", "DK2"]];
        for (int mask = 0; mask < 8; mask++)
        {
            string[] keys = ["AK1", "AK2", "AK3", "AK4",
                .. pairs.Where((_, slot) => (mask & (1 << slot)) != 0).SelectMany(pair => pair)];
            var loads = keys.SelectMany(key => new[] { $"ALIGNBASE_{key}_X", $"ALIGNBASE_{key}_Y" })
                .Select((key, i) => (key, value: 0.01 * (i + 1))).ToDictionary(item => item.key, item => item.value);
            results.Apply(new(Guid.NewGuid(), recipe, "test", Selected(mask), loads, DateTimeOffset.UtcNow)
                { StageYPositions = positions, AlignKeyMargins = new(10, 10) });
            var preview = results.Preview;
            Require(preview.DkSelections.Select(p => p.Index).SequenceEqual(GateToRear) &&
                preview.LoadKeyNames.SequenceEqual(keys), $"selected DK keys for mask {mask}");
            foreach (var key in preview.Keys)
                Require(key.LastLoadRawX == (keys.Contains(key.Name) ? loads[$"ALIGNBASE_{key.Name}_X"] : (double?)null)
                    && key.LastLoadRawY == (keys.Contains(key.Name) ? loads[$"ALIGNBASE_{key.Name}_Y"] : (double?)null),
                    $"missing or stale result for {key.Name}, mask {mask}");
        }
        Require(results.Preview.KeyDistancesY.SequenceEqual(new double[] { 250, 200, 200, 530 }),
            "AK and DK dimensions must follow the physical Gate→Rear rows");
        var correction = results.Preview.DistortionPairs;
        var editor = new CAlignBaseEditPanel(recipe, results.Preview).DistortionPairs;
        for (int slot = 0; slot < 3; slot++)
        {
            var pair = correction[slot];
            Require(pair.Index == GateToRear[slot] && pair.Name == $"Index {GateToRear[slot]}" &&
                pair.Left.Name == pairs[slot][0] && pair.Right.Name == pairs[slot][1] &&
                pair.EditorTop == 80 + slot * 225 &&
                pair.StageY == positions[slot] && pair.Left.GlassY == 1190 - positions[slot] &&
                pair.Right.GlassY == pair.Left.GlassY && editor[slot].Index == pair.Index &&
                editor[slot].Left.Name == pair.Left.Name && editor[slot].Right.Name == pair.Right.Name,
                $"Correction / Base Edit / geometry slot {slot}");
        }
        Console.WriteLine("PASS Distortion Main results, Correction, Base Edit and physical DK pairs for 8 masks");
    }

    // Independent absolute-mark polynomial, with distinct nonzero camera origins on both sides.
    private static void VerifyMeasuredMarks()
    {
        static (double X, double Y) Mark(double x, double y)
        {
            double u = x / 894, v = y / 1469;
            return (x + (1 + u) * (0.002 - 0.006 * v * v * v + 0.009 * Math.Pow(v, 4)),
                    y + (2 - 3 * u) * (0.007 - 0.004 * v + 0.003 * v * v));
        }

        var design = new Dictionary<string, string>
        {
            ["GLASS_SIZE_X"] = "925", ["GLASS_SIZE_Y"] = "1500",
            ["DISTORTION_PAIR1_Y"] = "930", ["DISTORTION_PAIR2_Y"] = "730", ["DISTORTION_PAIR3_Y"] = "530"
        };
        string[] left = ["AK1","DK5","DK3","DK1","AK2"], right = ["AK3","DK6","DK4","DK2","AK4"];
        double[] yRows = [0,530,730,930,1469];
        var loads = new Dictionary<string, double>();
        for (int i = 0; i < yRows.Length; ++i)
        for (int side = 0; side <= 1; ++side)
        {
            var prefix = $"ALIGNBASE_{(side == 0 ? left[i] : right[i])}_";
            double x = side * 894, y = yRows[i], bx = x - 447, by = (i == 0 ? 734.5 : -734.5) + 0.01 * side;
            var mark = Mark(x, y);
            design[prefix + "X"] = bx.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            design[prefix + "Y"] = by.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            loads[prefix + "X"] = bx - (mark.X - x);
            loads[prefix + "Y"] = by - (mark.Y - y);
        }
        var recipe = new ST_RECIPE_DEFINITION("Marks","Marks",design.Select(p =>
            new ST_RECIPE_PARAMETER(p.Key,p.Value,"mm","","0",Key:p.Key)).ToArray(), []);
        var panel = new CMainDistortionResultsPanel().Preview;
        var margins = new ST_ALIGN_KEY_MARGINS(15.5,15.5);
        var stage = CAlignKeyGeometry.ReadStagePositions(recipe, margins);
        panel.Update(recipe, stage, margins);
        foreach (var flag in panel.DkSelections) flag.IsSelected = true;
        panel.ApplyLastLoad(recipe.Id, loads, DateTimeOffset.UtcNow, panel.LoadParameterKeys, true);
        var model = panel.CreateLoadedInterpolationModel();
        Require(model.Rows.Select(r => r.Left.Name).SequenceEqual(left) &&
            model.Rows.Select(r => r.Right.Name).SequenceEqual(right), "mixed camera sides or DK row order");
        foreach (var key in model.Rows.SelectMany(r => new[] { r.Left, r.Right }))
        {
            var result = Mark(key.X - 15.5, key.Y - 15.5);
            Require(key.MarkX is { } x && key.MarkY is { } y && Math.Abs(x - 15.5 - result.X) < 1e-9 &&
                Math.Abs(y - 15.5 - result.Y) < 1e-9, $"calibrated mark {key.Name}");
        }
        foreach (var x in new[] {0d,173.3,447,722,894})
        foreach (var y in yRows.Concat([23.5,530.25,810.75,1069,1388.6]))
        {
            var correction = model.Evaluate(x + 15.5, y + 15.5);
            var absolute = Mark(x,y);
            Require(Math.Abs(x + correction.X - absolute.X) < 1e-9 && Math.Abs(y + correction.Y - absolute.Y) < 1e-9,
                $"absolute mark interpolation at {x}/{y}");
        }
        panel.Update(recipe, [938,739,539], margins);
        Require(panel.LastLoadedAt is null, "measurements survived a changed Stage target");
        Console.WriteLine("PASS calibrated CAM2/4 mark coordinates, Top View 10 keys, asymmetric polynomial at 50 points, stale load rejection");
    }

    private static void VerifyAk1Coordinates()
    {
        double[] Targets(double first, double second, double third, double margin = 15.5) =>
            CAlignKeyGeometry.StagePositionsFromAk1(1500, margin, k => k switch
            {
                "DISTORTION_PAIR1_Y" => first, "DISTORTION_PAIR2_Y" => second, "DISTORTION_PAIR3_Y" => third, _ => null
            });
        Require(Targets(930, 730, 530).SequenceEqual([939d, 739, 539]), "POS0 absolute positions in stored gate-first order");
        Require(Targets(924.00005, 721, 528).SequenceEqual([941d, 748, 545.0000]), "absolute position rounding");
        foreach (var invalid in new Func<double[]>[] {
            () => Targets(double.NaN, 730, 530), () => Targets(530, 730, 930), () => Targets(930, 730, 730),
            () => Targets(930, 730, 729.99999), () => Targets(1469, 730, 530), () => Targets(930, 730, 0),
            () => Targets(930, 730, 530, 750), () => CAlignKeyGeometry.StagePositionsFromAk1(1500, 15.5, _ => null) })
        {
            try { invalid(); }
            catch (InvalidOperationException) { continue; }
            throw new InvalidOperationException("Bad AK1 geometry accepted");
        }
        var draw = typeof(CMenuMain).Assembly.GetType("Drilling.UI.Menu.Menus.CCellPreviewDrawing")!
            .GetMethod("CreateDistortionKeyPreviews")!;
        var preview = (IReadOnlyList<ST_DISTORTION_KEY_PREVIEW>)draw.Invoke(null, [800d, 1500d, 10d, 15.5d,
            (Func<string, double?>)(k => k switch
            {
                "DISTORTION_PAIR1_Y" => 930, "DISTORTION_PAIR2_Y" => 730, "DISTORTION_PAIR3_Y" => 530, _ => null
            })])!;
        Require(preview.Select(p => p.KeyNo).SequenceEqual([5,6,3,4,1,2]) &&
            preview.Select(p => p.GlassY).SequenceEqual([545.5,545.5,745.5,745.5,945.5,945.5]), "Top view key placement");
        Console.WriteLine("PASS AK1 recipe geometry, invalid/duplicate/rounded positions, Top View key order");
    }

    private static async Task VerifySettings(string configRoot, CInterfaceManager manager, MemoryApi api)
    {
        var temp = Directory.CreateTempSubdirectory("dk-settings-");
        try
        {
            temp.CreateSubdirectory("Setting");
            foreach (var name in new[] { "JHMI_SETTING.csv", "Setting/Setting.csv" })
                File.Copy(Path.Combine(configRoot, name), Path.Combine(temp.FullName, name));
            var settings = new CSettingManager(new CSettingFile(temp.FullName), null!, manager);
            var mode = settings.LoadSection(EN_SETTING_TAB.Option).Single(p => p.Key == "DISTORTION_MODE");
            Require(mode is { Use: true, Show: true, Group: "ALIGN", DataType: EN_RECIPE_DATA_TYPE.Int,
                DefaultValue: "1", Min: 1, Max: 2 }, "Setting ALIGN mode metadata");
            settings.SetValue(EN_SETTING_TAB.Option, mode.Key, "1");
            foreach (string bad in new[] { "0", "3", "1.5", "10000", "IPS" })
            {
                bool blocked = false;
                try { settings.SetValue(EN_SETTING_TAB.Option, mode.Key, bad); }
                catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException) { blocked = true; }
                Require(blocked && new CSettingFile(temp.FullName).Load(EN_SETTING_TAB.Option)
                    .Single(p => p.Key == mode.Key).Value == "1", $"invalid Setting mode persisted: {bad}");
            }
            Console.WriteLine("PASS Setting ALIGN Distortion Mode default 1, integer validation and CSV preservation");
            const string id = "Type1_RealTest";
            temp.CreateSubdirectory("RECIPE");
            foreach (var name in new[] { "JHMI_RCP.csv", $"RECIPE/{id}.csv" })
                File.Copy(Path.Combine(configRoot, name), Path.Combine(temp.FullName, name));
            var recipes = new CRecipeManager(new CJhmiRecipeFile(temp.FullName));
            var recipe = (await recipes.LoadRecipes()).Single();
            // Site-specific DK distances change independently of the fixed POS1 / POS2 / POS3 slots.
            decimal Input(string key) => decimal.Parse(recipe.Parameters.Single(p => p.Key == key).Value, CultureInfo.InvariantCulture);
            decimal[] distances = [Input("DISTORTION_PAIR1_Y"), Input("DISTORTION_PAIR2_Y"), Input("DISTORTION_PAIR3_Y")];
            decimal[] Targets(decimal marginY) => distances.Select(distance =>
                decimal.Round(Input("GLASS_SIZE_Y") - 2 * marginY - distance, 4, MidpointRounding.AwayFromZero)).ToArray();
            var targets = Targets((decimal)settings.GetAlignKeyMargins().Y);
            static IEnumerable<string> Display(decimal[] positions) =>
                positions.Reverse().Select(y => FormattableString.Invariant($"{y:0.####} mm"));
            static IEnumerable<int> RawPositions(decimal[] positions) => positions.Select(y => (int)(y * 10000m));
            var selectedId = id;
            settings.BindDistortionRecipe(recipes, () => selectedId);
            var errors = new ConcurrentQueue<string>();
            var panel = new CMainRunOptionPanel(settings: settings, reportError: errors.Enqueue);
            Require(panel.DistortionGroupChoices.Select(p => p.Position).SequenceEqual(Display(targets)), "Main calculated target");
            var correction = new CAlignDistortionPanel(_ => Task.CompletedTask, settings, errors.Enqueue);
            correction.Update(recipe, settings.CachedDistortionPositions(), settings.GetAlignKeyMargins());
            Require(correction.DistortionPairs.Select(p => p.StageYText).SequenceEqual(
                GateToRear.Select(i => FormattableString.Invariant($"POS{i}    Y   {distances[i-1]:0.000#}({targets[i-1]:0.000#}) mm"))),
                "AK1 absolute Y and absolute travel Y on Distortion screen");
            int SavedMask() => CRunOptionSettings.Read(new CSettingFile(temp.FullName).Load(EN_SETTING_TAB.Option)).DistortionGroupMask;
            var before = SavedMask();
            Require(panel.DistortionGroupChoices.Select(p => p.Index).SequenceEqual(GateToRear) &&
                panel.DistortionGroupChoices.All(p => p.Label == $"Index {p.Index}"), "Main Gate→Rear labels");
            using (CAlignWapageService.Enter())
            {
                api.Reset();
                panel.ToggleDistortionGroupCommand.Execute(2);
                var busy = correction.DkSelections.Single(group => group.Index == 1);
                bool wasSelected = busy.IsSelected;
                busy.IsSelected = !wasSelected;
                Require(busy.IsSelected == wasSelected && SavedMask() == before && api.WriteCount == 0,
                    "busy editor changed settings");
                Require(await settings.PublishRecipeDistortionAsync(id) is not null && api.WriteCount == 0, "busy publish");
            }

            int wanted = before;
            void CheckSelection(int writes = 0)
            {
                var selected = Selected(wanted);
                Require(SavedMask() == wanted && panel.CaptureDistortionGroups().SequenceEqual(selected) &&
                    panel.DistortionGroupChoices.Where(p => p.IsSelected).Select(p => p.Index).SequenceEqual(selected) &&
                    correction.DkSelections.Where(g => g.IsSelected).Select(g => g.Index).SequenceEqual(selected) &&
                    api.WriteCount == writes && api.ForeignWrites == 0, $"shared mask {wanted} or unexpected write count {api.WriteCount}");
            }

            async Task Toggle(bool fromMain, int index, int? corruptAddress = null)
            {
                api.Reset();
                errors.Clear();
                api.CorruptAddress = corruptAddress;
                panel.ReloadFromSettings();
                correction.Update(recipe, settings.CachedDistortionPositions(), settings.GetAlignKeyMargins());
                CheckSelection();
                if (fromMain)
                    panel.ToggleDistortionGroupCommand.Execute(index);
                else
                {
                    var group = correction.DkSelections.Single(g => g.Index == index);
                    group.IsSelected = !group.IsSelected;
                }
                wanted ^= index switch { 3 => 1, 2 => 2, _ => 4 };
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                while (settings.IsDistortionSelectionBusy || (corruptAddress.HasValue && errors.IsEmpty))
                    await Task.Delay(5, limit.Token);
                CheckSelection(writes: 4);
                int[] expected = [int.MinValue, Selected(wanted).Length * 10000, ((wanted >> 2) & 1) * 10000,
                    ((wanted >> 1) & 1) * 10000, (wanted & 1) * 10000, int.MinValue, int.MinValue, int.MinValue];
                Require(api.Raw.SequenceEqual(expected) && api.ReadAfterWrite.Skip(1).Take(4).All(ok => ok) && api.VisionReads == 0,
                    $"Count/Index or unrelated address changed for mask {wanted}, fromMain={fromMain}");
                if (corruptAddress is int address)
                    Require(api.Corrupted && errors.Any(message => message.Contains($"W{address:X}")), "missing selection readback warning");
                else
                    Require(errors.IsEmpty, $"selection warning: {string.Join(", ", errors)}");
            }

            // Hold the final PLC read to test cross-panel exclusion and release without assuming device speed.
            api.Reset();
            errors.Clear();
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var release = new ManualResetEventSlim())
            {
                api.OnLastIndexRead = () =>
                {
                    reading.TrySetResult();
                    if (!release.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException("test readback gate");
                };
                try
                {
                    panel.ToggleDistortionGroupCommand.Execute(3);
                    await reading.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    wanted ^= 1;
                    Require(settings.IsDistortionSelectionBusy && !panel.CanEditDistortionIndex && !correction.CanEditDistortionIndex,
                        "editors unlocked before readback");
                    var second = correction.DkSelections.Single(g => g.Index == 1);
                    second.IsSelected = !second.IsSelected;
                    panel.ToggleDistortionGroupCommand.Execute(2);
                    CheckSelection(writes: 4);
                    Require(await settings.PublishRecipeDistortionAsync(id) is not null && api.WriteCount == 4,
                        "recipe write overlapped Index readback");
                }
                finally
                {
                    api.OnLastIndexRead = null;
                    release.Set();
                }
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                while (settings.IsDistortionSelectionBusy) await Task.Delay(5, limit.Token);
            }
            Require(panel.CanEditDistortionIndex && correction.CanEditDistortionIndex && errors.IsEmpty && api.ReadAfterWrite[4],
                "Index editors not restored after feedback");
            await Toggle(false, 3);
            Require(wanted == before, "readback test changed saved mask");
            Console.WriteLine("PASS both Index editors and recipe transfer locked until W80C6 readback");

            // Each real edit sends four fixed fields. Only recipe publication also sends mode and positions.
            foreach (bool fromMain in new[] { true, false })
            foreach (var index in new[] { 3, 2, 3, 1, 3, 2, 3, 1 })
            {
                await Toggle(fromMain, index);
                api.Reset();
                var result = await settings.PublishRecipeDistortionAsync(id);
                Require(result is null && api.WriteCount == 8 && api.Raw[0] == 10000 && api.Raw[1] == Selected(wanted).Length * 10000 &&
                    api.Raw.Skip(5).SequenceEqual(RawPositions(targets)) && api.ReadAfterWrite.All(ok => ok),
                    $"recipe mask {wanted} {result}");
                for (int slot = 0; slot < 3; slot++)
                    Require(api.Raw[4 - slot] == ((wanted >> slot) & 1) * 10000, $"recipe index {GateToRear[slot]}");
            }
            await Toggle(true, 2, 0x80C0);
            await Toggle(false, 2, 0x80C4);
            Require(wanted == before, "toggle round trip");
            Console.WriteLine("PASS Main ↔ Correction, all 8 masks both ways, CSV, Count/Index only, readback warnings and full recipe publish");

            // Pass actual signed 2-word frames through the production MELSEC worker.
            api.Reset();
            api.Raw[0] = 10000;
            var vision = new CAlignLastLoadService(manager);
            var (saved, values) = await vision.SaveVisionBaseAsync(recipes, recipe, () => selectedId, EN_COMM_STATE.Online);
            correction.Update(saved, settings.CachedDistortionPositions(), settings.GetAlignKeyMargins());
            correction.ApplyLastLoad(id, values, DateTimeOffset.Now, CAlignBaseData.AlignParameterKeys);
            foreach (var camera in Enumerable.Range(1, 4))
            {
                var key = correction.Keys.Single(k => k.Name == $"AK{camera}");
                var x = ((camera - 1) * 4 + 1) * 0.0001;
                var y = -((camera - 1) * 4 + 3) * 0.0001;
                Require(key.BaseRawX == key.LastLoadRawX && key.BaseRawY == key.LastLoadRawY &&
                    Math.Abs(key.BaseRawX!.Value - x) < 1e-10 && Math.Abs(key.BaseRawY!.Value - y) < 1e-10 &&
                    key.BaseX == key.LastLoadX && key.BaseY == key.LastLoadY, $"POS0 AK{camera} Base=({key.BaseRawX:R},{key.BaseRawY:R}) LastLoad=({key.LastLoadRawX:R},{key.LastLoadRawY:R})");
            }
            CheckSelection();
            Require(correction.Keys.Single(k => k.Name == "AK1").BaseY == "-0.0003", "lost 4th decimal in UI");
            Console.WriteLine("PASS W10100..W1010E signed POS0 frames, production worker, Base and LastLoad precision, no write");

            // Use the same choice binding as the ALIGN grid. Only the mode address changes.
            var editor = new ST_SYSTEM_PARAMETER_ROW("ALIGN", mode.Name, mode.Value, "", mode.Description,
                key: mode.Key, dataType: mode.DataType, min: 1, max: 2);
            Require(editor.UsesSelectionEditor && editor.SelectionValue == "1 · IPS" &&
                editor.ValueOptions.SequenceEqual(["1 · IPS", "2 · SDC"]), "IPS/SDC editor options");
            editor.SelectionValue = "2 · SDC";
            Require(editor.Value == "2" && editor.IsModified, "numeric SDC save value");
            api.Reset();
            var resultMode = await settings.SaveAlignOptions([mode with { Value = editor.Value }], true, false);
            Require(resultMode is null && settings.GetDistortionMode() == 2 && api.WriteCount == 1 && api.Raw[0] == 20000 &&
                api.ReadAfterWrite[0] && api.Raw.Skip(1).All(v => v == int.MinValue) && api.ForeignWrites == 0 &&
                correction.LastLoadedAt is null && correction.Keys.All(k => k.LastLoadRawX is null && k.LastLoadRawY is null),
                $"SDC mode save or stale LastLoad · {resultMode}");
            bool refused = false;
            try { await vision.SaveVisionBaseAsync(recipes, saved, () => selectedId, EN_COMM_STATE.Online); }
            catch (InvalidOperationException e) when (e.Message.Contains("W80BE")) { refused = true; }
            Require(refused && api.VisionReads == 0, "pixel frame reached Base");
            api.Reset();
            api.CorruptAddress = 0x80BE;
            editor.SelectionValue = "1 · IPS";
            resultMode = await settings.SaveAlignOptions([mode with { Value = editor.Value }], true, false);
            Require(resultMode?.Contains("W80BE") == true && settings.GetDistortionMode() == 1 &&
                api.Corrupted && api.WriteCount == 1, "mode mismatch failed to warn");
            api.Reset();
            Require(await settings.SaveAlignOptions([mode with { Value = "1" }], true, false) is null &&
                api.WriteCount == 1 && api.Raw[0] == 10000 && api.ReadAfterWrite[0], "mode retry");
            Console.WriteLine("PASS ALIGN mode editor, isolated W80BE save, SDC invalidation, blocked pixel Base, retry IPS");

            var motor = settings.LoadSection(EN_SETTING_TAB.Motor).Single(p => p.Key == "DK2_STAGE_Y_POSITION");
            Require(!motor.Show, "archived MOTOR input visible");
            const EN_SETTING_TAB tab = EN_SETTING_TAB.Option;
            var margin = settings.LoadSection(tab).Single(p => p.Key == "AK_MARGIN_Y");
            api.Reset();
            settings.SaveSection(tab, [margin with { Value = "12.3456" }]);
            panel.ReloadFromSettings();
            CheckSelection();
            var warning = await settings.PublishRecipeDistortionAsync(id);
            var adjusted = Targets(12.3456m);
            Require(warning is null && api.WriteCount == 8 && api.Raw[0] == 10000 && api.Raw.Skip(5).SequenceEqual(RawPositions(adjusted)) &&
                panel.DistortionGroupChoices.Select(p => p.Position).SequenceEqual(Display(adjusted)) &&
                api.ReadAfterWrite.All(ok => ok) && SavedMask() == wanted && api.ForeignWrites == 0,
                "margin change / Main / PLC " + warning);
            api.Reset();
            selectedId = "MissingRecipe";
            Require(await settings.PublishRecipeDistortionAsync(id) is not null && api.WriteCount == 0,
                "unselected recipe published positions");
            selectedId = id;
            var path = Path.Combine(temp.FullName, $"RECIPE/{id}.csv");
            File.WriteAllLines(path, File.ReadAllLines(path).Select(line => line.StartsWith("PROCESS,DISTORTION_PAIR1_Y,", StringComparison.Ordinal)
                ? FormattableString.Invariant($"PROCESS,DISTORTION_PAIR1_Y,{distances[0] - 0.1m}") : line));
            Require(await settings.PublishRecipeDistortionAsync(id) is not null && api.Raw.All(w => w == int.MinValue),
                "changed recipe published stale positions");
            File.WriteAllLines(path, File.ReadAllLines(path).Where(row => !row.Contains(",DISTORTION_PAIR")).ToArray());
            var incomplete = await recipes.LoadDistortionInputs(id, CancellationToken.None);
            Require(incomplete is not null && incomplete.Parameters.Where(p => p.Key.StartsWith("DISTORTION_PAIR"))
                .All(p => string.IsNullOrWhiteSpace(p.Value)), "form default used for missing DK");
            Require(await settings.PublishRecipeDistortionAsync(id) is not null && api.Raw.All(w => w == int.MinValue), "missing distances sent");
            Console.WriteLine("PASS absolute Y(travel Y), margin update, stored mask, missing or changed recipe blocks transmission");
        }
        finally { temp.Delete(true); }
    }

    // Do not run CInterfaceDevice's constructor, which discovers real vendor drivers.
    private static void RegisterTestDevice(CInterfaceManager manager)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var data = new ST_INTERFACE_DATA(EN_INTERFACE_TYPE.MelsecNet, EN_EQP_MODULE.Melsec, 0,
            "TEST", "TEST", true, false, ["1", "1", "1", "1000", "0"]);
        var device = (CInterfaceDevice)RuntimeHelpers.GetUninitializedObject(typeof(CInterfaceDevice));
        typeof(CInterfaceDevice).GetField("<Data>k__BackingField", flags)!.SetValue(device, data);
        typeof(CInterfaceDevice).GetField("<ConnectOption>k__BackingField", flags)!.SetValue(device,
            new ST_INTERFACE_CONNECT_OPTION("TEST", "", "", 0, 1000, 0, "", 0, "", 0, "", ""));
        typeof(CInterfaceDevice).GetField("_externalCommunication", flags)!.SetValue(device, true);
        var devices = (ConcurrentDictionary<string, CInterfaceDevice>)typeof(CInterfaceManager)
            .GetField("_devices", flags)!.GetValue(manager)!;
        Require(devices.TryAdd($"{data.Device}:{data.Number}", device), "duplicate test device");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Distortion: " + message);
    }

    internal sealed class MemoryApi : CMelsecNetApi
    {
        public readonly int[] Raw = new int[Ids.Length];
        public readonly bool[] ReadAfterWrite = new bool[Ids.Length];
        public int? CorruptAddress;
        public Action? OnLastIndexRead;
        public bool Corrupted;
        public int ForeignWrites, WriteCount, VisionReads;

        public void Reset()
        {
            CorruptAddress = null;
            Corrupted = false;
            WriteCount = VisionReads = 0;
            Array.Fill(Raw, int.MinValue);
            Array.Clear(ReadAfterWrite);
        }

        public override int Open(short channelNo, out int path) { path = 1; return 0; }
        public override int Close(int path) => 0;

        public override int SendEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
        {
            if (deviceType != 24 || deviceNo < First || deviceNo > 0x80CC || (deviceNo & 1) != 0 || size != 4 || data.Length != 2)
            {
                ForeignWrites++;
                throw new InvalidOperationException($"Unexpected write at W{deviceNo:X}, {size} bytes");
            }
            int index = (deviceNo - First) / 2;
            WriteCount++;
            Raw[index] = (ushort)data[0] | (data[1] << 16);
            ReadAfterWrite[index] = false;
            return 0;
        }

        public override int ReceiveEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
        {
            Array.Clear(data);
            if (deviceNo is >= 0x10100 and <= 0x10132)
            {
                VisionReads++;
                Require(deviceType == 24 && size == 4, "invalid vision frame");
                int sample = (deviceNo - 0x10100 + 1) * ((deviceNo & 2) == 0 ? 1 : -1);
                data[0] = unchecked((short)sample);
                data[1] = unchecked((short)(sample >> 16));
                return 0;
            }
            if (deviceNo < First || deviceNo > 0x80CC) return 0; // Control polling and initial connection probe.
            Require(deviceType == 24 && (deviceNo & 1) == 0 && size == 4, "invalid feedback frame");
            int index = (deviceNo - First) / 2;
            if (deviceNo == 0x80C6) OnLastIndexRead?.Invoke();
            int raw = Raw[index];
            if (deviceNo == CorruptAddress)
            {
                raw += 10000;
                Corrupted = true;
            }
            data[0] = unchecked((short)raw);
            data[1] = unchecked((short)(raw >> 16));
            ReadAfterWrite[index] = true;
            return 0;
        }
    }
}
