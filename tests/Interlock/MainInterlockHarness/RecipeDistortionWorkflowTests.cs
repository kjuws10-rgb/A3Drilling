using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows.Threading;
using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.File.JHMI;
using Drilling.UI.Menu.Menus;

internal static class RecipeDistortionWorkflowTests
{
    // Exercise the real menu and CSV files, using the harness's in-memory MELSEC endpoint.
    // No Application or Window is created. The normal progress helper runs the delegate directly.
    internal static Task Run(string configRoot, CInterfaceManager manager, DistortionTransferTests.MemoryApi api)
    {
        if (System.Windows.Application.Current is not null)
            throw new InvalidOperationException("Recipe workflow tests require a headless harness.");

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync((Action)(async () =>
            {
                try
                {
                    await Verify(configRoot, manager, api);
                    done.TrySetResult();
                }
                catch (Exception error) { done.TrySetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static async Task Verify(string configRoot, CInterfaceManager manager, DistortionTransferTests.MemoryApi api)
    {
        const string first = "Type1_RealTest", second = "DistortionQA";
        var temp = Directory.CreateTempSubdirectory("dk-recipe-workflow-");
        try
        {
            string Local(string file) => Path.Combine(temp.FullName, file);
            temp.CreateSubdirectory("Setting");
            temp.CreateSubdirectory("RECIPE");
            foreach (var file in new[] { "JHMI_SETTING.csv", "JHMI_RCP.csv" })
                File.Copy(Path.Combine(configRoot, file), Local(file));

            // Index 1 only. Asymmetric flags and targets catch stale recipes and reversed output slots.
            var settingsRows = File.ReadLines(Path.Combine(configRoot, "Setting", "Setting.csv"));
            File.WriteAllLines(Local("Setting/Setting.csv"), settingsRows.Select(line =>
            {
                var fields = line.Split(',');
                if (fields.Length != 3 || fields[0] != "OPTION") return line;
                return fields[1] switch
                {
                    "SELECT_RECIPE" => $"OPTION,SELECT_RECIPE,{first}",
                    "RUNOPTION_DISTORTION_GROUP1_USE" => $"OPTION,{fields[1]},1",
                    "RUNOPTION_DISTORTION_GROUP2_USE" or "RUNOPTION_DISTORTION_GROUP3_USE" => $"OPTION,{fields[1]},0",
                    "AK_MARGIN_Y" => "OPTION,AK_MARGIN_Y,15.5",
                    "DISTORTION_MODE" => "OPTION,DISTORTION_MODE,1",
                    _ => line
                };
            }));
            var source = File.ReadAllLines(Path.Combine(configRoot, "RECIPE", first + ".csv"));
            foreach (var id in new[] { first, second })
            {
                File.WriteAllLines(Local($"RECIPE/{id}.csv"), source.Select(line =>
                {
                    var fields = line.Split(',');
                    if (fields.Length != 3) return line;
                    return fields[1] switch
                    {
                        "RECIPE_ID" or "RECIPE_NAME" => $"{fields[0]},{fields[1]},{id}",
                        "MODEL1_PITCH" => "PROCESS,MODEL1_PITCH,64",
                        "DISTORTION_PAIR1_Y" => "PROCESS,DISTORTION_PAIR1_Y," + (id == first ? "930" : "925"),
                        "DISTORTION_PAIR2_Y" => "PROCESS,DISTORTION_PAIR2_Y," + (id == first ? "730" : "711"),
                        "DISTORTION_PAIR3_Y" => "PROCESS,DISTORTION_PAIR3_Y," + (id == first ? "530" : "509"),
                        _ => line
                    };
                }));
            }

            var settings = new CSettingManager(new CSettingFile(temp.FullName), null!, manager);
            var recipes = new CRecipeManager(new CJhmiRecipeFile(temp.FullName));
            string selected = first, view = first, category = "COMMON", status = "";
            settings.BindDistortionRecipe(recipes, () => selected);
            var menu = new CMenuRecipe(recipes, settings, () => selected, id => selected = id, () => view, id => view = id,
                () => category, name => category = name, () => null, text => status = text,
                (_, _) => { }, () => { }, () => Task.CompletedTask);
            var warnings = new List<string>();
            int completions = 0, confirmations = 0;
            void Check(bool condition, string step)
            {
                if (!condition)
                    throw new InvalidOperationException($"Recipe workflow {step}. {status} {string.Join(" / ", warnings)}");
            }
            void Clear()
            {
                api.Reset();
                warnings.Clear();
                confirmations = completions = 0;
                status = "";
            }
            void NoSend(string step) => Check(api.WriteCount == 0 && api.Raw.All(n => n == int.MinValue) && api.ForeignWrites == 0, step);
            void Sent(int y1, int y2, int y3, string step, int rawMode = 10000)
            {
                Check(api.WriteCount == 8 && api.Raw.SequenceEqual([rawMode, 10000, 10000, 0, 0, y1, y2, y3])
                    && api.ReadAfterWrite.All(ok => ok) && api.ForeignWrites == 0, step + " raw/readback");
                Check(confirmations == 1 && completions == 1 && warnings.Count == 0, step + " completion");
            }
            async Task Invoke(string action, bool accept)
            {
                var method = typeof(CMenuRecipe).GetMethod(action, BindingFlags.Instance | BindingFlags.NonPublic,
                    null, [typeof(Func<string, string, bool>), typeof(Action<string, string>), typeof(Action<string, string>)], null)
                    ?? throw new MissingMethodException(typeof(CMenuRecipe).Name, action);
                Func<string, string, bool> confirm = (_, _) => { confirmations++; return accept; };
                Action<string, string> warn = (title, message) => warnings.Add(title + " " + message);
                Action<string, string> complete = (_, _) => completions++;
                await (Task)method.Invoke(menu, [confirm, warn, complete])!;
            }
            string SavedSelection() => new CSettingFile(temp.FullName).Load(EN_SETTING_TAB.Option)
                .Single(p => p.Key == "SELECT_RECIPE").Value;
            async Task<decimal> SavedPair(string id)
            {
                var saved = await new CJhmiRecipeFile(temp.FullName).Find(id) ?? throw new FileNotFoundException(id);
                return decimal.Parse(saved.Parameters.Single(p => p.Key == "DISTORTION_PAIR1_Y").Value, CultureInfo.InvariantCulture);
            }

            Clear();
            await menu.Build();
            Check(menu.IsViewRecipeSelected && SavedSelection() == first, "initial recipe");
            NoSend("viewing a recipe");
            var pair = menu.DistortionKeyItems.Single(item => item.PairIndex == 1).YItem!;
            Check(pair.Key == "DISTORTION_PAIR1_Y", "CELL AK1 absolute Y editor");
            pair.Value = "931.125";
            await Invoke("Save", false);
            Check(confirmations == 1 && completions == 0 && warnings.Count == 0 && await SavedPair(first) == 930m, "cancel SAVE");
            NoSend("cancel SAVE");

            Clear();
            pair.Value = "730"; // POS1 must be strictly before POS2.
            await Invoke("Save", true);
            Check(confirmations == 1 && warnings.Count == 1 && completions == 0 && await SavedPair(first) == 930m, "invalid SAVE");
            NoSend("invalid SAVE");

            Clear();
            pair.Value = "931.125";
            await Invoke("Save", true);
            Sent(5378750, 7390000, 9390000, "SAVE active recipe");
            Check(await SavedPair(first) == 931.125m && SavedSelection() == first, "SAVE persistence");

            Clear();
            view = second;
            await menu.Build();
            Check(!menu.IsViewRecipeSelected && menu.SelectedRecipeFile == second + ".csv", "view other recipe");
            await Invoke("Save", true);
            Check(confirmations == 0 && completions == 0 && await SavedPair(second) == 925m, "ignore SAVE of inactive recipe");
            NoSend("inactive VIEW");
            await Invoke("Select", false);
            Check(confirmations == 1 && completions == 0 && warnings.Count == 0 && selected == first && SavedSelection() == first, "cancel SELECT");
            NoSend("cancel SELECT");

            // A locked temporary Setting.csv must fail before activation or any PLC output.
            Clear();
            using (File.Open(Local("Setting/Setting.csv"), FileMode.Open, FileAccess.Read, FileShare.None))
                await Invoke("Select", true);
            Check(confirmations == 1 && warnings.Count == 1 && completions == 0 &&
                selected == first && SavedSelection() == first, "failed SELECT changed active recipe");
            NoSend("failed SELECT");

            settings.SetValue(EN_SETTING_TAB.Option, "DISTORTION_MODE", "2");
            Clear();
            await Invoke("Select", true);
            Sent(5440000, 7580000, 9600000, "SDC SELECT other recipe", 20000);
            Check(selected == second && SavedSelection() == second, "SELECT persistence");

            Clear();
            await menu.Build();
            await Invoke("Select", true);
            Check(confirmations == 0 && completions == 0, "ignore SELECT of already active recipe");
            NoSend("already active SELECT");

            Clear();
            api.CorruptAddress = 0x80CA;
            menu.AllManagedItems.Single(p => p.Key == "DISTORTION_PAIR1_Y").Value = "926";
            await Invoke("Save", true);
            Check(api.Corrupted && warnings.Count == 1 && warnings[0].Contains("W80CA")
                && completions == 0 && await SavedPair(second) == 926m, "SAVE readback mismatch must warn without losing CSV");
            Check(api.ForeignWrites == 0, "unexpected adjacent writes");
            Clear();
            await menu.Build();
            await Invoke("Save", true);
            Sent(5430000, 7580000, 9600000, "SDC retry SAVE without retoggling", 20000);
            settings.SetValue(EN_SETTING_TAB.Option, "DISTORTION_MODE", "1");
            Clear();
            api.CorruptAddress = 0x80BE;
            await menu.Build();
            await Invoke("Save", true);
            Check(api.Corrupted && warnings.Count == 1 && warnings[0].Contains("W80BE") && completions == 0 &&
                await SavedPair(second) == 926m, "mode mismatch must warn without losing CSV");
            Clear();
            await menu.Build();
            await Invoke("Save", true);
            Sent(5430000, 7580000, 9600000, "IPS retry SAVE after mode mismatch");
            async Task Rename(string name)
            {
                var method = typeof(CMenuRecipe).GetMethod("Modify", BindingFlags.Instance | BindingFlags.NonPublic)!;
                Func<string, string, string, Func<string, string>, string?> request = (_, _, _, _) => name;
                Func<string, string, bool?> folder = (_, _) => false;
                Action<string, string> warn = (title, message) => warnings.Add(title + " " + message);
                await (Task)method.Invoke(menu, [request, folder, warn])!;
                Check(warnings.Count == 0 && SavedSelection() == name && selected == name, "rename " + name);
            }
            Clear();
            await menu.Build();
            await Rename("RenamedQA");
            NoSend("rename without a draft");
            Clear();
            await menu.Build();
            menu.DistortionKeyItems.Single(item => item.PairIndex == 1).YItem!.Value = "927";
            await Rename("UpdatedQA");
            Check(api.WriteCount == 8 && api.Raw[0] == 10000 && api.Raw[5] == 5420000 && api.ReadAfterWrite.All(ok => ok) &&
                await SavedPair("UpdatedQA") == 927m, "rename with an active draft save");
            Console.WriteLine("PASS Recipe CELL SAVE/SELECT, CSV, IPS/SDC W80BE..W80CC, inactive/cancel/invalid, readback, retry and rename");
        }
        finally
        {
            api.Reset();
            temp.Delete(recursive: true);
        }
    }
}
