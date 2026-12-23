using Drilling.Common.Correction;
using Drilling.Common.Managers;
using Drilling.File.JHMI;

internal static class DistortionSettingsTests
{
    // The old and new formats share two key names. Use different values in every slot
    // and keep an old form in place while the values file is saved and reloaded.
    public static void Run(DirectoryInfo root)
    {
        var form = Path.Combine(root.FullName, "JHMI_SETTING.csv");
        var values = Path.Combine(root.CreateSubdirectory("Setting").FullName, "Setting.csv");
        string[] old =
        [
            "TAB,NAME,VALUE",
            // A full OPTION save requires assigned DIO fields and non-empty PM entries. Use synthetic values.
            .. Enumerable.Range(1, 8).Select(head => $"OPTION,H{head:00}_SCANNER_DIO_NO,0"),
            $"OPTION,XPS_UNLOCK_PASSWORD,{Guid.NewGuid():N}",
            $"OPTION,DOE_TILT_UNLOCK_PASSWORD,{Guid.NewGuid():N}",
            "OPTION,RUNOPTION_DISTORTION_GROUP0_USE,1",
            "OPTION,RUNOPTION_DISTORTION_GROUP1_USE,1",
            "OPTION,RUNOPTION_DISTORTION_GROUP2_USE,0",
            "MOTOR,DK0_STAGE_Y_POSITION,923.5",
            "MOTOR,DK1_STAGE_Y_POSITION,721.5",
            "MOTOR,DK2_STAGE_Y_POSITION,532.5"
        ];
        File.WriteAllLines(form, [
            "TAB,GROUP,NAME,DISPLAY NAME,DATA TYPE,UNIT,SHOW,USE,VALUE,MIN,MAX,DESCRIPTION",
            .. Enumerable.Range(0, 3).Select(n => $"OPTION,RUNOPTION,RUNOPTION_DISTORTION_GROUP{n}_USE,Group {n},BOOL,,1,1,0,0,1,Old"),
            .. Enumerable.Range(0, 3).Select(n => $"MOTOR,ALIGN,DK{n}_STAGE_Y_POSITION,DK{n},DOUBLE,mm,1,1,0,-10000,10000,Old")
        ]);
        File.WriteAllLines(values, old);
        var original = File.ReadAllBytes(form);
        const EN_SETTING_TAB option = EN_SETTING_TAB.Option, motor = EN_SETTING_TAB.Motor;
        var settings = new CSettingFile(root.FullName);
        var run = settings.Load(option);
        Check(CDistortionMode.Read(run) == 1 &&
            run.Single(p => p.Key == "DISTORTION_MODE") is { Show: true, Use: true, Group: "ALIGN", Min: 1, Max: 2 },
            "older settings must default to IPS");
        var axes = settings.Load(motor);
        static IEnumerable<double> Archived(IReadOnlyList<ST_SYSTEM_PARAMETER> rows) =>
            new[] { 3, 2, 1 }.Select(i =>
            {
                var p = rows.Single(row => row.Key == $"DK{i}_STAGE_Y_POSITION");
                Check(!p.Show && p.Use, "legacy MOTOR must be hidden and preserved");
                return double.Parse(p.Value, System.Globalization.CultureInfo.InvariantCulture);
            });
        Check(CRunOptionSettings.Read(run).DistortionGroups.SequenceEqual([3, 2]) &&
            Archived(axes).SequenceEqual([923.5, 721.5, 532.5]) &&
            run.Single(p => p.Key == "RUNOPTION_DISTORTION_GROUP3_USE").Name.Contains("Index 3") &&
            axes.Single(p => p.Key == "DK1_STAGE_Y_POSITION").Name.Contains("Index 1") &&
            File.ReadAllLines(values).SequenceEqual(old), "legacy read-only migration and labels");

        settings.Save(option, [run.Single(p => p.Key == "RUNOPTION_DISTORTION_GROUP3_USE") with { Value = "0" }]);
        var reloaded = new CSettingFile(root.FullName);
        Check(CRunOptionSettings.Read(reloaded.Load(option)).DistortionGroups.SequenceEqual([2]) &&
            Archived(reloaded.Load(motor)).SequenceEqual([923.5, 721.5, 532.5]) &&
            File.ReadAllBytes(form).SequenceEqual(original), "old form with updated settings");
        reloaded.Save(motor, [axes.Single(p => p.Key == "DK1_STAGE_Y_POSITION") with { Value = "548.75" }]);
        Check(Archived(reloaded.Load(motor)).SequenceEqual([923.5, 721.5, 548.75]) &&
            CRunOptionSettings.Read(reloaded.Load(option)).DistortionGroups.SequenceEqual([2]) &&
            File.ReadAllBytes(form).SequenceEqual(original), "MOTOR edit after OPTION migration");
        var saved = File.ReadAllLines(values);
        Check(saved.Contains("OPTION,RUNOPTION_DISTORTION_GROUP3_USE,0") &&
            saved.Contains("MOTOR,DK3_STAGE_Y_POSITION,923.5") && saved.Contains("MOTOR,DK1_STAGE_Y_POSITION,548.75") &&
            !saved.Any(row => row.Contains("DK0_STAGE_Y_POSITION") || row.Contains("DISTORTION_GROUP0_USE")), "canonical keys");

        void Reject(string[] records, EN_SETTING_TAB tab)
        {
            File.WriteAllLines(values, records);
            try { _ = new CSettingFile(root.FullName).Load(tab); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Ambiguous Distortion settings must not be accepted");
        }
        Reject([.. old, "MOTOR,DK3_STAGE_Y_POSITION,1100"], motor);
        Reject(old.Where(row => !row.Contains("DISTORTION_GROUP0_USE")).ToArray(), option);
        Reject([.. old, old[^1]], motor);
        Console.WriteLine("PASS Distortion 0/1/2 → 3/2/1 settings, no repeat conversion, mixed/partial/duplicate rejection");
    }

    public static async Task Recipe(DirectoryInfo root, string suppliedConfig)
    {
        // Copy the supplied form only. The three deliberately unequal distances are synthetic.
        const string id = "DKIndexTest";
        var form = Path.Combine(root.FullName, "JHMI_RCP.csv");
        var path = Path.Combine(root.CreateSubdirectory("RECIPE").FullName, id + ".csv");
        var current = File.ReadAllLines(Path.Combine(suppliedConfig, "JHMI_RCP.csv"));
        var oldForm = current.Select(line =>
        {
            if (line.StartsWith("PROCESS,SCAN,DISTORTION_PAIR3_Y,")) return line.Replace("DISTORTION_PAIR3_Y", "DISTORTION_PAIR0_Y");
            if (line.StartsWith("PROCESS,SCAN,DISTORTION_PAIR2_Y,")) return line.Replace("DISTORTION_PAIR2_Y", "DISTORTION_PAIR1_Y");
            if (line.StartsWith("PROCESS,SCAN,DISTORTION_PAIR1_Y,")) return line.Replace("DISTORTION_PAIR1_Y", "DISTORTION_PAIR2_Y");
            return line;
        }).ToArray();
        string[] old = [
            $"DEFAULT,RECIPE_NAME,{id}", $"DEFAULT,RECIPE_ID,{id}", "COMMON,MAX_CELL_NUMBER,30",
            "PROCESS,DISTORTION_PAIR2_Y,940.5", "PROCESS,DISTORTION_PAIR0_Y,510.5", "PROCESS,DISTORTION_PAIR1_Y,720.5"
        ];
        string[] canonical = ["PROCESS,DISTORTION_PAIR3_Y,510.5", "PROCESS,DISTORTION_PAIR2_Y,720.5", "PROCESS,DISTORTION_PAIR1_Y,940.5"];
        foreach (var template in new[] { current, oldForm })
        {
            File.WriteAllLines(form, template);
            File.WriteAllLines(path, old);
            var store = new CJhmiRecipeFile(root.FullName);
            var recipe = await store.Find(id) ?? throw new InvalidOperationException("Missing synthetic recipe");
            string[] Pairs(ST_RECIPE_DEFINITION data) => data.Parameters.Where(p => p.Key.StartsWith("DISTORTION_PAIR"))
                .Select(p => $"{p.Tab},{p.Key},{p.Value}").ToArray();
            var inputs = await store.LoadDistortionInputs(id, CancellationToken.None);
            Check(inputs != null && Pairs(inputs).SequenceEqual(canonical), "Step 2 legacy pair conversion");
            Check(Pairs(recipe).SequenceEqual(canonical) && File.ReadAllLines(path).SequenceEqual(old), "recipe read-only conversion");
            await store.Save(recipe);
            var persisted = File.ReadAllLines(path).Where(line => line.StartsWith("PROCESS,DISTORTION_PAIR"));
            Check(persisted.SequenceEqual(canonical) && File.ReadAllLines(form).SequenceEqual(template) &&
                Pairs((await store.Find(id))!).SequenceEqual(canonical), "recipe save/reload, retained template");
        }
        File.AppendAllLines(path, ["PROCESS,DISTORTION_PAIR0_Y,0"]);
        try
        {
            _ = await new CJhmiRecipeFile(root.FullName).LoadDistortionInputs(id, CancellationToken.None);
            throw new InvalidOperationException("Step 2 accepted mixed legacy/current recipe");
        }
        catch (InvalidDataException) { }
        try { _ = await new CJhmiRecipeFile(root.FullName).Find(id); }
        catch (InvalidDataException)
        {
            Console.WriteLine("PASS Distortion recipe conversion, old/new form, canonical save/reload and mixed-key rejection");
            return;
        }
        throw new InvalidOperationException("Mixed legacy/current recipe accepted");
    }

    public static void Map(DirectoryInfo root, string[] current)
    {
        const string prefix = "PROCESS_DISTORTION_INDEX_";
        var path = Path.Combine(root.FullName, "JHMI_MELSEC_MAP.csv");
        var old = current.Select(line =>
        {
            for (int slot = 0; slot < 3; slot++)
            {
                var key = prefix + (1 + slot);
                if (line.TrimStart('"').StartsWith(key, StringComparison.Ordinal))
                    return line.Replace(key, prefix + slot);
            }
            return line;
        }).ToArray();
        File.WriteAllLines(path, old);
        var original = File.ReadAllBytes(path);
        var rows = new CMelsecMapFile(root.FullName).LoadAll().ToDictionary(row => row.Id);
        foreach (var (index, use, position) in new[] { (1, "W80C2", "W80C8"), (2, "W80C4", "W80CA"), (3, "W80C6", "W80CC") })
        {
            var id = prefix + index;
            Check(rows[id].Address == use && rows[id].Name == id &&
                rows[id + "_POSITION"].Address == position && rows[id + "_POSITION"].Name == id + "_POSITION",
                "preserve physical PLC slot " + index);
        }
        Check(!rows.ContainsKey(prefix + "0") && original.SequenceEqual(File.ReadAllBytes(path)), "read-only map upgrade");

        var reversed = current.Select(line => line.Replace(prefix + "3", prefix + "X")
            .Replace(prefix + "1", prefix + "3").Replace(prefix + "X", prefix + "1")).ToArray();
        File.WriteAllLines(path, reversed);
        var upgraded = new CMelsecMapFile(root.FullName).LoadAll().ToDictionary(row => row.Id);
        foreach (var index in new[] { 1, 2, 3 })
        {
            var id = prefix + index;
            Check(upgraded[id].Address == rows[id].Address && upgraded[id + "_POSITION"].Address == rows[id + "_POSITION"].Address,
                "12.22.1 map -> POS order " + index);
        }

        void RejectMap(IEnumerable<string> invalid)
        {
            File.WriteAllLines(path, invalid);
            try { _ = new CMelsecMapFile(root.FullName).LoadAll(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Ambiguous Distortion map accepted");
        }
        RejectMap(old.Select(line => line.Replace("W80C2", "W80C6")));
        RejectMap(old.Select(line => line.Replace(prefix + "0_POSITION", prefix + "3_POSITION")));
        RejectMap(current.Where(line => !(line.Contains(prefix) && line.Contains("_POSITION"))));
        RejectMap(current.Select(line => line.Contains("_POSITION") ? line : line.Replace(prefix + "1", prefix + "X").Replace(prefix + "3", prefix + "1").Replace(prefix + "X", prefix + "3")));
        RejectMap(current.Append(old.First(line => line.Contains(prefix + "0_POSITION"))));
        Console.WriteLine("PASS Distortion legacy map, fixed addresses, mixed and missing rows");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Distortion settings: " + message);
    }
}
