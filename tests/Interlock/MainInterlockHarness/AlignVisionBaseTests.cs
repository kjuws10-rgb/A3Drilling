using System.Globalization;
using System.IO;
using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.File.JHMI;
using Drilling.UI.Menu.Menus;

internal static class AlignVisionBaseTests
{
    public static async Task Run(string configRoot)
    {
        const string id = "Type1_RealTest";
        var temp = Directory.CreateTempSubdirectory("align-vision-base-");
        try
        {
            // Keep every write (including history and any map defaults) inside the disposable Config.
            foreach (var file in new[] { "JHMI_RCP.csv", "JHMI_MELSEC_MAP.csv" })
                File.Copy(Path.Combine(configRoot, file), Path.Combine(temp.FullName, file));
            var path = Path.Combine(temp.CreateSubdirectory("RECIPE").FullName, id + ".csv");
            var dk = Enumerable.Range(0, 12).ToDictionary(i => $"ALIGNBASE_DK{i / 2 + 1}_{(i % 2 == 0 ? "X" : "Y")}",
                i => (-10 - i).ToString(CultureInfo.InvariantCulture) + ".4321");
            File.WriteAllLines(path, File.ReadLines(Path.Combine(configRoot, "RECIPE", id + ".csv")).Select(line =>
            {
                var fields = line.Split(',');
                return fields.Length == 3 && dk.TryGetValue(fields[1], out var value)
                    ? $"{fields[0]},{fields[1]},{value}" : line;
            }));

            var recipes = new CRecipeManager(new CJhmiRecipeFile(temp.FullName));
            var recipe = (await recipes.LoadRecipes()).Single();
            var original = new CMelsecMapFile(temp.FullName).LoadAll();
            IReadOnlyList<ST_MELSEC_MAP_DATA> map = original;
            var connection = new ST_INTERFACE_COMM_STATUS(EN_EQP_MODULE.Melsec, "Mock", default, 0, false,
                EN_COMM_STATE.Online, false, "", "", "", "", null);
            // Expected physical order is independent of the production mapping and UI selection.
            var ak = Enumerable.Range(0, 8).Select(i => new
            {
                Key = $"ALIGNBASE_AK{i / 2 + 1}_{(i % 2 == 0 ? "X" : "Y")}",
                Id = $"DISTORTION_POS0_CAM{i / 2 + 1}{(i % 2 == 0 ? "X" : "Y")}",
                Address = $"W{0x10100 + i * 2:X}"
            }).ToArray();
            foreach (var point in ak)
                Check(original.Single(row => row.Id == point.Id).Address == point.Address, point.Id);

            string selected = id;
            var reads = new List<string>();
            Action<int>? onRead = null;
            double[] samples = [0.0123, -0.1001, 0, 0.0001, -0.0001, 1.5678, -2.9999, 3.4005];
            var service = new CAlignLastLoadService(() => [connection], () => map, (signal, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (signal == "PROCESS_DISTORTION_MODE") return 1;
                reads.Add(signal);
                onRead?.Invoke(reads.Count);
                return samples[Array.FindIndex(ak, point => point.Id == signal)];
            });
            Task<(ST_RECIPE_DEFINITION Saved, IReadOnlyDictionary<string, double> Values)> Save() =>
                service.SaveVisionBaseAsync(recipes, recipe, () => selected, EN_COMM_STATE.Online);

            foreach (var pass in new[] { 1, 2 })
            {
                reads.Clear();
                if (pass == 2) samples = samples.Select(n => n + 1).ToArray();
                var (saved, values) = await Save();
                Check(reads.Count == 8 && reads.ToHashSet().SetEquals(ak.Select(point => point.Id)), "POS0 reads");
                Check(values.Count == 8, "unexpected result count");
                var disk = await new CJhmiRecipeFile(temp.FullName).Find(id) ?? throw new FileNotFoundException(path);
                foreach (var snapshot in new[] { saved, recipes.GetCachedRecipe(id)!, disk })
                {
                    var persisted = snapshot.Parameters.ToDictionary(p => p.Key, p => p.Value);
                    for (var i = 0; i < ak.Length; i++)
                    {
                        var key = ak[i].Key;
                        Check(Math.Abs(values[key] - samples[i]) < 1e-10 &&
                            Math.Abs(double.Parse(persisted[key], CultureInfo.InvariantCulture) - samples[i]) < 1e-10, key);
                    }
                    Check(dk.All(pair => persisted[pair.Key] == pair.Value), "DK changed");
                }
                recipe = saved;
            }

            // Simulation uses the same mapped input, never the Load Data random generator.
            var online = connection;
            connection = online with { IsSimulation = true, ConnectionState = EN_COMM_STATE.Simulation };
            reads.Clear();
            samples[1] = -0.8888;
            var simulated = await service.SaveVisionBaseAsync(recipes, recipe, () => selected, EN_COMM_STATE.Simulation);
            Check(reads.Count == 8 && simulated.Values[ak[1].Key] == -0.8888, "mapped simulation input");
            recipe = simulated.Saved;
            connection = online;
            samples = samples.Select(n => n - 5).ToArray();
            var expectedFile = File.ReadAllBytes(path);
            var cached = recipes.GetCachedRecipe(id);
            async Task Reject(string reason, Action<int>? inject = null)
            {
                selected = id;
                onRead = inject;
                reads.Clear();
                var failed = false;
                try { await Save(); }
                catch (Exception e) when (e is InvalidOperationException or IOException or InvalidDataException or ArgumentException)
                {
                    failed = true;
                }
                Check(failed && File.ReadAllBytes(path).SequenceEqual(expectedFile) &&
                    ReferenceEquals(recipes.GetCachedRecipe(id), cached), reason);
            }

            connection = online with { ConnectionState = EN_COMM_STATE.Offline };
            await Reject("offline");
            Check(reads.Count == 0, "offline read");
            connection = online;
            await Reject("simulation changed during read", n =>
            {
                if (n == 3) connection = online with { IsSimulation = true };
            });
            connection = online;
            map = original.Select(row => row.Id == ak[7].Id ? row with { Address = "W10114" } : row).ToArray();
            await Reject("AK redirected to DK");
            Check(reads.Count == 0, "map must be validated before reading");
            map = original.Select(row => row.Id == ak[1].Id ? row with { ReadScale = 1 } : row).ToArray();
            await Reject("wrong AK scale");
            map = original;
            await Reject("failed partial read", n => { if (n == 5) throw new IOException("Injected read failure"); });
            Check(reads.Count == 5, "read after failure");
            double first = samples[0];
            samples[0] = 10001;
            await Reject("out of range");
            samples[0] = double.NaN;
            await Reject("non-finite value");
            samples[0] = first;
            await Reject("selection changed", n => { if (n == 4) selected = "OtherRecipe"; });
            Check(selected == "OtherRecipe", "selection change not injected");
            await Reject("concurrent DK edit", n =>
            {
                if (n != 4) return;
                File.WriteAllText(path, File.ReadAllText(path).Replace("ALIGNBASE_DK1_X,-10.4321", "ALIGNBASE_DK1_X,17.5678"));
                expectedFile = File.ReadAllBytes(path);
            });
            Check(File.ReadAllText(path).Contains("ALIGNBASE_DK1_X,17.5678"), "external DK edit was lost");
            Console.WriteLine("PASS Vision Base POS0 AK1..4 fresh reads, CSV/cache, DK preservation, simulation, invalid map and concurrent changes");
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void Check(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException("Vision Base test failed: " + step);
    }
}
