using System.Reflection;
using Drilling.Common.Automation;
using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.File.JHMI;

internal static class PtwPermitTests
{
    public static async Task Run(string config)
    {
        var idle = new ST_PTW_INPUT(0, "OK", Zero: 1, Sequence: 1);
        var absent = new ST_PTW_SNAPSHOT(1, idle, idle, idle, idle, idle, idle);
        var present = absent with { Exist = idle with { Value = 1, Ok = 2 } };
        foreach (bool dry in new[] { false, true })
        foreach (bool manual in new[] { false, true })
        {
            ST_PTW_PERMIT Check(ST_PTW_SNAPSHOT s) => CProtectWindowPermit.Evaluate(s, manual, dry, false, null);
            Assert(Check(present).EmissionBlockReason is null && !Check(present).NeedsConfirmation);
            Assert(Check(absent).EmissionBlockReason != null && Check(absent).NeedsConfirmation == (manual || dry));
            foreach (var bad in new[] {
                absent with { Exist = new(null, "STALE") }, present with { Exist = new(2, "INVALID") },
                present with { Request = new(1, "OK") }, absent with { SequenceComplete = new(null, "MAP") },
                present with { Flatness = new(2, "OK") }, absent with { Exchange = idle with { Ng = 3 } } })
                Assert(!Check(bad).CanEnterAuto && !Check(bad).Absent && Check(bad).EmissionBlockReason != null);
            Assert(!CProtectWindowPermit.Evaluate(present, manual, dry, true, null).CanEnterAuto);
            Assert(!CProtectWindowPermit.Evaluate(absent, manual, dry, false, "교체 중").CanEnterAuto);
        }
        var manager = PtwMapTests.CreateSimulation(new CMelsecMapFile(config).LoadAll().Where(x => x.Group == "IF_PTW").ToArray());
        using var plc = manager.Melsec;
        var guard = manager.ProtectWindow;
        var setting = new CSettingManager(new CSettingFile(config), null!, manager);
        var option = setting.LoadSection(EN_SETTING_TAB.Option).Single(x => x.Key == CProtectWindowPermit.OptionKey);
        Assert(option is { Use: true, Show: true, Value: "OFF", DefaultValue: "OFF" });
        typeof(CProtectWindowPermit).GetProperty("Settings", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(guard, setting);
        const string exist = "PTW_EXIST_FLAG";
        async Task Signal(string id, int value)
        {
            plc.SetStageProtectWindowSimulationValue(id, value);
            await plc.RefreshCachedValueAsync(id);
        }
        await Signal(exist, 0);
        await Signal("PTW_EXCHANGE_SEQ_COMPLETE", 0);
        await Signal("PTW_EXCHANGE_COMPLETE", 0);
        await Signal("PTW_EXCHANGE_FLATNESS_COMPLETE", 0);
        await plc.RefreshCachedValueAsync("PROCESS_SEQUENCE_TPD_PTW_EXCHANGE_FLAG");
        bool manualMode = true, accept = true;
        var prompts = 0;
        guard.IsManual = () => manualMode;
        guard.ConfirmManual = _ => { prompts++; return accept; };
        Reject(() => guard.BeginManualEmission("blocked"));
        Assert(prompts == 0);
        var cache = (Dictionary<EN_SETTING_TAB, IReadOnlyList<ST_SYSTEM_PARAMETER>>)typeof(CSettingManager)
            .GetField("_sectionCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(setting)!;
        cache[EN_SETTING_TAB.Option] = [option with { Value = "ON" }];
        manualMode = false;
        Reject(() => guard.BeginManualEmission("AUTO"));
        Assert(prompts == 0);
        manualMode = true;
        accept = false;
        Reject(() => guard.BeginManualEmission("cancel"));
        accept = true;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task detached;
        using (guard.BeginManualEmission("one"))
        {
            guard.RequireEmission();
            await Task.Run(guard.RequireEmission);
            Reject(() => guard.RequireAutoEmission());
            Reject(() => guard.WatchScriptDispatch(stageAuto: true));
            detached = Task.Run(async () => { await release.Task; Reject(guard.RequireEmission); });
            manualMode = false;
            Reject(guard.RequireEmission);
            manualMode = true;
        }
        release.SetResult();
        await detached;
        Reject(guard.RequireEmission);
        using (guard.BeginManualEmission("two"))
        {
            guard.RequireEmission();
            await Signal(exist, 1);
            await Signal(exist, 0);
            Reject(guard.RequireEmission);
        }
        Assert(prompts == 3);
        await Signal(exist, 1);
        using (guard.BeginManualEmission("installed")) guard.RequireEmission();
        Assert(prompts == 3);
        cache[EN_SETTING_TAB.Option] = [option with { Key = CSettingManager.AutoRunMofLaserKey, Value = "OFF" }];
        Reject(() => guard.RequireAutoEmission(mof: true));
        guard.RequireAutoDryRun();
        Console.WriteLine("PTW approval, AUTO, dry run, invalid input, cancellation, stale context PASS");
    }

    private static void Reject(Action action)
    {
        try { action(); } catch (InvalidOperationException) { return; }
        throw new Exception("PTW expected refusal");
    }
    private static void Assert(bool ok)
    {
        if (!ok) throw new Exception("PTW permit assertion failed");
    }
}
