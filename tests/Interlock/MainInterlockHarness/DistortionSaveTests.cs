using System.IO;
using System.Reflection;
using Drilling.Common.Alarm;
using Drilling.Common.Correction;
using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.Common.Recipe;
using Drilling.Common.Station;
using Drilling.File.Correction;
using Drilling.File.JHMI;
using Drilling.UI.Menu.Menus;

internal static class DistortionSaveTests
{
    private const string Id = "GlassTest";
    private enum Scenario { Normal, OldPitch, Cancel, Conflict, LockedRecipe, AuditBlocked, Missing, Duplicate }

    public static async Task Run()
    {
        foreach (var scenario in Enum.GetValues<Scenario>())
        {
            var root = Directory.CreateTempSubdirectory("distortion-save-");
            try { await CheckCycle(root, scenario, scenario == Scenario.Normal ? 2 : 0); }
            finally { root.Delete(recursive: true); }
        }
        // Exercise sparse and asymmetric physical row masks as well as the middle pair.
        foreach (int mask in new[] { 0, 1, 3, 4, 5, 6, 7 })
        {
            var root = Directory.CreateTempSubdirectory("distortion-mask-");
            try { await CheckCycle(root, Scenario.Normal, mask); }
            finally { root.Delete(recursive: true); }
        }
        Console.WriteLine("PASS all 8 DK masks in V1, legacy audit, Main and Correction");
        Console.WriteLine("PASS Distortion calculation, recipe, cache, audit, DoReady and model pitch");
        Console.WriteLine("PASS Distortion cancellation, recipe conflict, write lock, blocked audit, missing/duplicate shots");
        Console.WriteLine("PASS Distortion legacy, Init, Main and Correction restore and Step 2 inputs");
        Console.WriteLine("PASS Distortion restart, recipe isolation, count/save, failed replacement and external edit rejection");
    }

    // Only the frozen input and camera readings are synthetic. Exercise the actual calculation,
    // recipe manager, JHMI CSV, audit writer and next-cycle request without opening a device.
    private static async Task CheckCycle(DirectoryInfo root, Scenario scenario, int mask)
    {
        var config = root.CreateSubdirectory("Config");
        var path = Path.Combine(config.CreateSubdirectory("RECIPE").FullName, Id + ".csv");
        var values = new List<string>
        {
            $"DEFAULT,RECIPE_ID,{Id}", $"DEFAULT,RECIPE_NAME,{Id}", $"COMMON,RECIPE_NAME,{Id}",
            "COMMON,MAX_CELL_NUMBER,1", "COMMON,GLASS_SIZE_X,100", "COMMON,GLASS_SIZE_Y,100",
            "PROCESS,CURRENT_PROCESS_COUNT,3", "PROCESS,MODEL1_NUM_OF_PIXEL_X,3", "PROCESS,MODEL1_NUM_OF_PIXEL_Y,2",
            "PROCESS,MODEL1_PITCH,1", "PROCESS,SPLITED_BEAM_COUNT,1", "PROCESS,PIXEL_SIZE,1"
        };
        // The old shared pitch must not crop shots from a model whose pitch is smaller.
        if (scenario == Scenario.OldPitch) values.Add("PROCESS,PITCH,2");
        var results = new Dictionary<string, double>();
        var groups = new[] { 3, 2, 1 }.Where((_, slot) => (mask & (1 << slot)) != 0).ToArray();
        foreach (var name in new[] { "AK1", "AK2", "AK3", "AK4", "DK1", "DK2", "DK3", "DK4", "DK5", "DK6" })
        {
            values.Add($"PROCESS,ALIGNBASE_{name}_X,1");
            values.Add($"PROCESS,ALIGNBASE_{name}_Y,1");
            if (name.StartsWith("DK", StringComparison.Ordinal) && (mask & CDistortionIndex.Bit(CDistortionIndex.FromKey(name[2] - '0'))) == 0) continue;
            // The raw LastLoad has a fourth decimal; rounded shot offsets cannot recover this value.
            results[$"ALIGNBASE_{name}_X"] = 0.9877;
            results[$"ALIGNBASE_{name}_Y"] = 1.0207;
        }
        var form = values.Where(line => !line.StartsWith("DEFAULT,", StringComparison.Ordinal)).Select((line, i) =>
        {
            var parts = line.Split(',');
            var key = parts[1];
            return $"{parts[0]},TEST,{key},{key},{key},STRING,,1,1,{parts[2]},1,0,0,0,,{i + 1}";
        });
        File.WriteAllLines(Path.Combine(config.FullName, "JHMI_RCP.csv"),
            form.Prepend("TAB,GROUP,NAME,DISPLAY NAME,CIM NAME,DATA TYPE,UNIT,SHOW,USE,VALUE,SCALE,CHANGE LIMIT,MIN,MAX,DESCRIPTION,ORDER"));
        values.AddRange(["CELL,CELL1_A1_ALIGN_OFFSET_X,0.150", "CELL,CELL1_A1_ALIGN_OFFSET_Y,-0.050",
            "CELL,CELL1_A1_RECIPE_OFFSET_X,0.080"]);
        File.WriteAllLines(path, values);
        var recipes = new CRecipeManager(new CJhmiRecipeFile(config.FullName));
        var original = (await recipes.LoadRecipes()).Single();
        Require(original.SavedDistortion is null && recipes.GetSavedDistortion(Id) is null, "invented a measurement");
        var audit = new CAlignOffsetLogFile(config.FullName);
        var interfaces = new CInterfaceManager(simulationMode: true);
        using var plc = interfaces.Melsec;
        CAlignDistortionCycle EmptyCycle(CRecipeManager manager, CAlignOffsetLogFile? writer = null) =>
            new(interfaces, new CSettingManager(new CSettingFile(config.FullName), null!, interfaces),
                manager, writer ?? audit, _ => throw new InvalidOperationException("Unexpected hardware request"));
        var epoch = DateTimeOffset.Now;
        async Task<CAlignDistortionCycle> Measured(CRecipeManager manager, string glass, int pass,
            CAlignOffsetLogFile? writer = null)
        {
            var measurement = EmptyCycle(manager, writer);
            var recipe = await manager.LoadDistortionInputs(Id, CancellationToken.None)
                ?? throw new InvalidOperationException("Measurement inputs unavailable");
            // Also exercise the live Stage request, which defers building parameters to DoReady.
            var input = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (pass == 0)
            {
                foreach (var p in original.Parameters) input[p.Key] = p.Value;
                input["CELL1_A1_REVIEW_OFFSET_X"] = "0.009";
            }
            var readings = results.ToDictionary(p => p.Key, p => p.Key.EndsWith("_X", StringComparison.Ordinal)
                ? p.Value - 0.02 * pass : p.Value);
            var frame = new ST_DISTORTION_MEASUREMENT_SNAPSHOT(Guid.NewGuid(), recipe with { SavedDistortion = null },
                glass, groups, readings, epoch.AddSeconds(pass))
            {
                StageYPositions = new double[] { 55.321, 40.25, 25.75 },
                AlignKeyMargins = new(12.125, 13.25)
            };
            Field("_recipe").SetValue(measurement, recipe);
            Field("_input").SetValue(measurement, new ST_STAGE_PROCESS_REQUEST("P", Id, glass, "L", input));
            Field("_groups").SetValue(measurement, groups);
            Field("_distortionMode").SetValue(measurement, CDistortionMode.Ips);
            Field("_stageYPositions").SetValue(measurement, frame.StageYPositions);
            Field("_alignKeyMargins").SetValue(measurement, frame.AlignKeyMargins);
            Field("_results").SetValue(measurement, readings);
            Field("_loadedAt").SetValue(measurement, frame.LoadedAt);
            Field("_snapshot").SetValue(measurement, frame);
            Field("_tolerance").SetValue(measurement, 0.5);
            return measurement;
        }
        var cycle = await Measured(recipes, "G", 0);
        if (scenario == Scenario.Normal)
        {
            var pixel = await Measured(recipes, "SDC", 0);
            Field("_distortionMode").SetValue(pixel, CDistortionMode.Sdc);
            var rejected = false;
            try { await pixel.Calculate(CancellationToken.None); }
            catch (InvalidOperationException e) when (e.Message.Contains("SDC")) { rejected = true; }
            Require(rejected && Field("_offsets").GetValue(pixel) is null, "SDC frame entered IPS calculation");
        }
        await cycle.Calculate(CancellationToken.None);
        var shots = ((IReadOnlyList<ST_ALIGN_SHOT_OFFSET>)Field("_offsets").GetValue(cycle)!).ToArray();
        Require(shots.Length == 6 && shots.All(s => s.X == 0.012 && s.Y == -0.021), "calculation");
        if (scenario == Scenario.Missing) Field("_offsets").SetValue(cycle, shots[..^1]);
        if (scenario == Scenario.Duplicate)
        {
            shots[^1] = shots[0];
            Field("_offsets").SetValue(cycle, shots);
        }
        if (scenario == Scenario.AuditBlocked)
        {
            Directory.CreateDirectory(audit.RootPath);
            File.WriteAllText(Path.Combine(audit.RootPath, Id), "directory blocked");
        }
        // A runtime counter increment is not an edit conflict. A changed recipe field is.
        var external = File.ReadAllText(path).Replace("CURRENT_PROCESS_COUNT,3", "CURRENT_PROCESS_COUNT,4");
        if (scenario == Scenario.Conflict) external = external.Replace("GLASS_SIZE_X,100", "GLASS_SIZE_X,120");
        File.WriteAllText(path, external);
        var before = File.ReadAllBytes(path);
        if (scenario is not (Scenario.Normal or Scenario.OldPitch))
        {
            using var locked = scenario == Scenario.LockedRecipe ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            Exception? failure = null;
            try { await cycle.Save(new CancellationToken(scenario == Scenario.Cancel)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                or InvalidOperationException or OperationCanceledException or ArgumentException) { failure = ex; }
            Require(failure != null, "failure was accepted");
            Require(File.ReadAllBytes(path).SequenceEqual(before), "changed recipe after rejection");
            var cached = (await recipes.LoadRecipes()).Single();
            Require(cached.Parameters.SequenceEqual(original.Parameters), "changed cache after rejection");
            Require(cached.SavedDistortion is null && recipes.GetSavedDistortion(Id) is null, "published rejected LastLoad");
            Require(cycle.TakePreparedRequest(Id) == null, "published invalid DoReady request");
            Require(!Directory.Exists(audit.RootPath) || !Directory.EnumerateFiles(audit.RootPath, "*.csv", SearchOption.AllDirectories).Any(),
                "published orphan applied audit");
            return;
        }

        await cycle.Save(CancellationToken.None);
        await cycle.Save(CancellationToken.None); // the same cycle cannot commit twice
        var fresh = await new CJhmiRecipeFile(config.FullName).Find(Id) ?? throw new InvalidOperationException("Recipe lost");
        var disk = fresh.Parameters.ToDictionary(p => p.Key, p => p.Value);
        var cache = (await recipes.LoadRecipes()).Single().Parameters.ToDictionary(p => p.Key, p => p.Value);
        var request = cycle.TakePreparedRequest(Id) ?? throw new InvalidOperationException("DoReady missing");
        Require(request.GlassId == "G" && request.Parameters["CELL1_A1_REVIEW_OFFSET_X"] == "0.009" &&
            cycle.TakePreparedRequest(Id) == null, "request identity or repeated delivery");
        Require(disk["CURRENT_PROCESS_COUNT"] == "4" && disk["CELL1_A1_RECIPE_OFFSET_X"] == "0.080", "other values");
        foreach (var data in new[] { disk, cache, request.Parameters })
        {
            Require(data.Keys.Count(CAlignShotOffsetData.IsParameterKey) == 12, "incomplete X/Y");
            foreach (var shot in new[] { "A1", "B1", "C1", "A2", "B2", "C2" })
                Require(data[$"CELL1_{shot}_ALIGN_OFFSET_X"] == "0.012" && data[$"CELL1_{shot}_ALIGN_OFFSET_Y"] == "-0.021",
                    $"persisted {shot} offset");
        }
        var log = Directory.GetFiles(Path.Combine(audit.RootPath, Id), "*.csv").Single();
        Require(File.ReadLines(log).Count(line => line.Contains(",SHOT,", StringComparison.Ordinal)) == 6, "audit rows");
        var first = cycle.Snapshot!;
        SameFrame(recipes.GetSavedDistortion(Id), first);
        var restarted = await Restart(first);
        if (scenario != Scenario.Normal) return;

        var slim = await restarted.LoadDistortionInputs(Id, CancellationToken.None);
        Require(slim != null && slim.Parameters.All(p => !CAlignShotOffsetData.IsParameterKey(p.Key)) &&
            slim.Parameters.Any(p => p.Key == "ALIGNBASE_AK1_X"), "incorrect Step 2 parameters");
        SameFrame(restarted.GetSavedDistortion(Id), first);
        var backup = File.ReadAllBytes(path);
        File.WriteAllLines(path, File.ReadAllLines(path).Where(line =>
            !line.StartsWith("DEFAULT,DISTORTION_LAST_V1,", StringComparison.Ordinal)));
        var legacy = (await new CJhmiRecipeFile(config.FullName).Find(Id))?.SavedDistortion;
        Require(legacy is { IsLegacy: true } && legacy.Groups.SequenceEqual(groups) &&
            legacy.LastLoads["ALIGNBASE_AK1_X"] == 0.988, "legacy audit restore");
        CheckDisplay(fresh, legacy!);
        File.WriteAllBytes(path, backup);
        if (mask != 2) return;

        // Saving an editor draft without the snapshot must not discard prior measurements.
        var draft = (await restarted.LoadRecipes()).Single() with { SavedDistortion = null };
        await restarted.SaveRecipe(draft);
        SameFrame(restarted.GetSavedDistortion(Id), first);
        Require(await restarted.IncrementProtectWindowCount(Id) == 5, "counter update");
        SameFrame(restarted.GetSavedDistortion(Id), first);
        restarted = await Restart(first);

        var second = await Measured(restarted, "G2", 1);
        await second.Calculate(CancellationToken.None);
        await second.Save(CancellationToken.None);
        var latest = second.Snapshot!;
        Require(latest.RunId != first.RunId && latest.GlassId == "G2", "second run identity");
        var next = second.TakePreparedRequest(Id);
        Require(next is { GlassId: "G2", Parameters.Count: 0 }, "deferred DoReady request");
        Require((await restarted.LoadRecipes()).Single().Parameters.Single(p => p.Key == "CELL1_C2_ALIGN_OFFSET_X").Value
            == "0.032", "second run did not publish full recipe");
        SameFrame(restarted.GetSavedDistortion(Id), latest);
        var latestManager = await Restart(latest);
        var committed = File.ReadAllBytes(path);

        // Keep the two completed audit files intact. Only the third writer has an unusable destination.
        var blocked = new CAlignOffsetLogFile(root.CreateSubdirectory("blocked/Config").FullName);
        Directory.CreateDirectory(blocked.RootPath);
        File.WriteAllText(Path.Combine(blocked.RootPath, Id), "directory blocked");
        var third = await Measured(latestManager, "G3", 2, blocked);
        await third.Calculate(CancellationToken.None);
        Exception? error = null;
        try { await third.Save(CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException) { error = ex; }
        Require(error != null && third.TakePreparedRequest(Id) == null, "third write unexpectedly applied");
        var catalog = new CAlarmListFile(config.FullName);
        File.WriteAllText(catalog.FilePath,
            "CODE,GROUP,ID,LEVEL,CAUSE,SOLUTION,CIM_ADRESS\n1307,DISTORTION,SEQ_DISTORTION_DISTORTION_SAVE_NG,HEAVY,Save NG,Reset,\n");
        var alarms = new CAlarmManager();
        alarms.InitializeDefinitions(catalog);
        alarms.SetSequenceFailure(CSequenceFailureException.Action("DISTORTION_SAVE", error!));
        var alarm = alarms.CurAlarm.Single();
        Require(alarm is { Code: 1307, Severity: EN_ALARM_LEVEL.Critical } &&
            alarm.Message.Contains("측정 이력 CSV 저장") && !alarm.Message.Contains(root.FullName), "1307 diagnosis");
        alarms.Reset();
        alarms.SetSequenceFailure(CSequenceFailureException.Action("DISTORTION_SAVE",
            new TimeoutException("보정 저장 완료 후 Stage 신호 재확인 중 7단계 제한시간 초과")));
        Require(alarms.CurAlarm.Single().Message.Contains("보정 저장 완료 후 Stage"), "post-commit failure diagnosis");
        Console.WriteLine("PASS Distortion 1307 diagnosis for failed audit vs signal timeout after save");
        Require(File.ReadAllBytes(path).SequenceEqual(committed), "failed third write replaced recipe");
        SameFrame(latestManager.GetSavedDistortion(Id), latest);
        await Restart(latest);

        // An external edit can leave the previous measurement invalid even when an audit CSV remains.
        var lines = File.ReadAllLines(path);
        foreach (var key in new[] { "ALIGNBASE_AK1_X", "CELL1_A1_ALIGN_OFFSET_Y" })
        {
            var changed = (string[])lines.Clone();
            int row = Array.FindIndex(changed, line => line.Contains($",{key},", StringComparison.Ordinal));
            Require(row >= 0, $"missing {key} in recipe");
            changed[row] = changed[row][..(changed[row].LastIndexOf(',') + 1)] + "0.321";
            File.WriteAllLines(path, changed);
            var externalManager = new CRecipeManager(new CJhmiRecipeFile(config.FullName));
            var edited = (await externalManager.LoadRecipes()).Single();
            Require(edited.SavedDistortion == null && externalManager.GetSavedDistortion(Id) == null,
                $"displayed invalid measurement after {key} edit");
            File.WriteAllBytes(path, committed);
        }

        var forInit = (await latestManager.LoadRecipes()).Single();
        var zeros = CAlignShotOffsetData.ZeroValues(forInit, latest.AlignKeyMargins);
        var init = new ST_ALIGN_OFFSET_LOG(Id, Id, true, DateTimeOffset.Now, null, true, [], zeros);
        await latestManager.SaveDistortion(forInit, init, audit);
        var afterInit = await new CJhmiRecipeFile(config.FullName).Find(Id);
        Require(afterInit is { SavedDistortion: null } && latestManager.GetSavedDistortion(Id) == null &&
            afterInit.Parameters.Count(p => CAlignShotOffsetData.IsParameterKey(p.Key) && p.Value == "0.000") == 12,
            "Init restored stale data");

        void CheckDisplay(ST_RECIPE_DEFINITION savedRecipe, ST_DISTORTION_MEASUREMENT_SNAPSHOT oldFrame)
        {
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    var frame = savedRecipe.SavedDistortion!;
                    var main = new CMainDistortionResultsPanel();
                    main.Apply(frame, true);
                    Require(main.Header.Contains("저장본") && main.Preview.IsSavedLastLoad &&
                        main.Preview.LastLoadedAt == frame.LoadedAt &&
                        main.Preview.Keys.First(k => k.Name == "AK1").LastLoadRawX == 0.9877 &&
                        main.Preview.DkSelections.Where(d => d.IsSelected).Select(d => d.Index).SequenceEqual(groups),
                        "Main restored frame");
                    main.Apply(frame, false);
                    Require(main.Preview.DkSelections.Where(d => d.IsSelected).Select(d => d.Index).SequenceEqual(groups),
                        "Main live index");
                    main.Apply(null);
                    Require(!main.Preview.IsSavedLastLoad && main.Preview.LastLoadedAt == null, "Main clear");
                    var panel = new CAlignDistortionPanel(_ => Task.CompletedTask);
                    void Update(ST_RECIPE_DEFINITION item) => panel.Update(item, frame.StageYPositions, frame.AlignKeyMargins);
                    var oldRecipe = savedRecipe with { SavedDistortion = oldFrame };
                    var fractional = frame.StageYPositions.Select(v => v + 0.0004).ToArray();
                    panel.Update(oldRecipe, fractional, new(12.1251, 13.25));
                    Require(panel.IsSavedLastLoad, "legacy round-off blocked display");
                    panel.Update(oldRecipe, fractional, new(12.135, 13.25));
                    Require(!panel.IsSavedLastLoad, "legacy mismatch accepted");
                    panel.Update(savedRecipe, fractional, frame.AlignKeyMargins);
                    Require(!panel.IsSavedLastLoad, "new Stage Y mismatch accepted");
                    Update(savedRecipe);
                    Require(panel.DkSelections.Select(d => d.Index).SequenceEqual(new[] { 3, 2, 1 }) &&
                        panel.DkSelections.Where(d => d.IsSelected).Select(d => d.Index).SequenceEqual(groups), "Correction restored index");
                    Require(panel.IsSavedLastLoad && !panel.BaseActionCommand.CanExecute("OFFSET_APPLY") &&
                        panel.BaseActionCommand.CanExecute("LOAD_TO_BASE"), "saved frame must block Apply but allow fresh AK reads");
                    var freshTime = frame.LoadedAt!.Value.AddMinutes(1);
                    panel.ApplyLastLoad(Id, frame.LastLoads, freshTime, panel.LoadParameterKeys);
                    Update(savedRecipe);
                    Require(!panel.IsSavedLastLoad && panel.LastLoadedAt == freshTime, "saved frame overwrote manual read");
                    Update(savedRecipe with { Id = "OtherRecipe", SavedDistortion = null });
                    Require(panel.LastLoadedAt == null, "leaked LastLoad across recipes");
                }
                catch (Exception ex) { failure = ex; }
                finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (failure != null) throw new InvalidOperationException("Distortion display", failure);
        }

        async Task<CRecipeManager> Restart(ST_DISTORTION_MEASUREMENT_SNAPSHOT expected)
        {
            var manager = new CRecipeManager(new CJhmiRecipeFile(config.FullName));
            Require(manager.GetSavedDistortion(Id) == null, "cache lookup performed I/O before LoadRecipes");
            var restored = (await manager.LoadRecipes()).Single();
            SameFrame(restored.SavedDistortion, expected);
            SameFrame(manager.GetSavedDistortion(Id), expected);
            Require(manager.GetSavedDistortion("OtherRecipe") == null, "cross-recipe LastLoad");
            Require(EmptyCycle(manager).TakePreparedRequest(Id) == null, "display snapshot became a new DoReady");
            return manager;
        }

        void SameFrame(ST_DISTORTION_MEASUREMENT_SNAPSHOT? actual, ST_DISTORTION_MEASUREMENT_SNAPSHOT expected)
        {
            if (actual == null) throw new InvalidOperationException($"Missing saved measurement for {expected.GlassId}");
            Require(actual.RunId == expected.RunId && actual.Recipe.Id == Id && actual.GlassId == expected.GlassId &&
                actual.LoadedAt == expected.LoadedAt && actual.IsSimulation == expected.IsSimulation, "restored identity");
            Require(actual.Groups.SequenceEqual(expected.Groups) && actual.StageYPositions.SequenceEqual(expected.StageYPositions) &&
                actual.AlignKeyMargins == expected.AlignKeyMargins, "restored geometry");
            Require(actual.LastLoads.Count == expected.LastLoads.Count && expected.LastLoads.All(p =>
                actual.LastLoads.TryGetValue(p.Key, out var raw) && Math.Abs(raw - p.Value) < 1e-10), "raw LastLoad precision");
        }

        void Require(bool success, string message)
        {
            if (!success) throw new InvalidOperationException($"Distortion save {scenario}: {message}");
        }
    }

    private static FieldInfo Field(string name) =>
        typeof(CAlignDistortionCycle).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(nameof(CAlignDistortionCycle), name);
}
