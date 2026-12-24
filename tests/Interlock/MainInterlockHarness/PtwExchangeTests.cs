using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Drilling.Common.Interface;
using Drilling.Common.InterLock;
using Drilling.Common.Managers;
using Drilling.Common.Station;
using static Drilling.Common.Station.CProtectWindowUsageRequest;

internal static class PtwExchangeTests
{
    private const string Present = "PTW_EXIST_FLAG";
    private const string Exchange = "PTW_EXCHANGE_COMPLETE";
    private const string Flatness = "PTW_EXCHANGE_FLATNESS_COMPLETE";
    private const string Recipe = "PTW_TEST";

    public static async Task Run(string config)
    {
        VerifyDryRun();
        // Real worker and Recipe manager, memory-only driver and store. Never register vendor drivers.
        ST_MELSEC_MAP_DATA[] map =
        [
            Pair(Present, "WF140"), Pair(CompleteId, "WF150"), Pair(Exchange, "WF152"), Pair(Flatness, "WF154"),
            Pair(RequestId, "W804E", true), Pair(CountId, "W8052", true),
            new(HandoverCountId, true, "IF_PTW", "Count", 0, "WC2B0", EN_MELSEC_DATA_TYPE.Word,
                EN_MELSEC_DIRECTION.In, EN_MELSEC_ACCESS.Read, 1, 1, 1, 100, "")
        ];
        var api = new PtwApi();
        var manager = new CInterfaceManager(simulationMode: false, melsecMap: map, melsecNetApi: api);
        RegisterTestDevice(manager);
        using var plc = manager.Melsec;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        plc.Initialize();
        plc.Open();
        api.Words[0xF140] = 10000;
        api.Words[0xC2B0] = 4;
        foreach (var row in map) await plc.RefreshCachedValueAsync(row.Id, token);
        async Task Input(string id, int raw)
        {
            int address = Convert.ToInt32(map.Single(x => x.Id == id).Address[1..], 16);
            api.Words[address] = raw;
            await plc.RefreshCachedValueAsync(id, token);
        }

        await Input(Present, 0);
        await PtwDryRunTests.Run(manager, config, token);
        await Input(Present, 10000);
        var store = new MemoryRecipes();
        var errors = new List<string>();
        var exhausted = new List<ST_PROTECT_WINDOW_RETRY_EXHAUSTED>();
        var service = new CProtectWindowUsageRequest(new CRecipeManager(store), manager,
            retryExhausted: exhausted.Add) { ExchangeFailed = errors.Add };
        Task Check() => service.CheckCompletion(() => Recipe, token);
        async Task Complete()
        {
            await Input(Exchange, 10000);
            await Input(Flatness, 10000);
            await Input(CompleteId, 10000);
            await Input(Present, 10000);
            await Check();
        }
        async Task Clear()
        {
            await Input(CompleteId, 0);
            await Input(Exchange, 0);
            await Input(Flatness, 0);
            await Check();
        }

        var glass = new object();
        await service.Update(Recipe, token, glass, publishOnly: true);
        Require(api.Requests == 0 && api.Count == 100000, "START must report usage only, even at Max");
        await service.Update(Recipe, token, glass);
        await service.Update(Recipe, token, glass);
        Require(api.Requests == 1 && service.EmissionBlockReason != null, "one request per glass");
        bool blocked = false;
        try { await service.Update(Recipe, token, new object(), publishOnly: true); }
        catch (InvalidOperationException) { blocked = true; }
        Require(blocked, "a pending exchange must block START");

        await Input(CompleteId, 10000);
        await Input(Present, 10000);
        await Check();
        Require(api.Request && store.Counts.Count == 0, "WF150 alone must not acknowledge");
        await Input(Flatness, 10000);
        await Input(Flatness, 0);
        await Check();
        Require(api.Request && store.Counts.Count == 0, "missing WF152 must wait");
        await Input(Exchange, 10000);
        await Input(Exchange, 0);
        await Task.WhenAll(Check(), Check());
        await service.Update(Recipe, token, glass);
        Require(!api.Request && api.Count == 40000 && store.Counts.SequenceEqual([4]) &&
            service.EmissionBlockReason == null && errors.Count == 0, "OK pulses reset before monitor or duplicate completion");

        await Clear();
        await Input(RequestId, 10000); // Manual request.
        await Check();
        await Input(Exchange, 10000);
        await Input(Flatness, 20000);
        await Input(Flatness, 0);
        await Input(CompleteId, 10000);
        await Check();
        await Check();
        Require(errors.Count == 1 && errors[0].Contains("WF154") && store.Counts.Count == 1 &&
            service.EmissionBlockReason != null, "NG survives auto reset and must not persist a Tray Count");

        await Input(RequestId, 0);
        await Clear();
        Require(service.EmissionBlockReason != null, "reset alone must not clear the failed cycle");
        api.Words[0xC2B0] = 10;
        await Input(RequestId, 10000);
        await Check();
        await Complete();
        Require(store.Counts.SequenceEqual([4, 10]) && !api.Request && service.EmissionBlockReason != null,
            "fresh exchange after NG must obey retry count");
        await Check();
        Require(!api.Request && api.Requests == 1, "old completion still high must not trigger retry");
        await Clear();
        Require(api.Request && api.Requests == 2, "one retry after all results reset");
        await Complete();
        Require(!api.Request && exhausted.Count == 1 && exhausted[0].RetryCount == 1 &&
            service.EmissionBlockReason == null && errors.Count == 1, "count retry exhaustion must remain a single warning");

        // A stale result must reset before a new automatic request. No pulse can be reused twice.
        await service.Update(Recipe, token, new object());
        Require(!api.Request, "must not start on unreset feedback");
        await Clear();
        Require(api.Request, "did not start after reset");
        await Input(CompleteId, 10000);
        await Check();
        Require(api.Request && store.Counts.Count == 3, "previous OKs accepted");
        typeof(CProtectWindowUsageRequest).GetField("_started", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(service, Stopwatch.GetTimestamp() - Stopwatch.Frequency * 121);
        await Check();
        Require(errors.Count == 2 && errors[1].Contains("120") && store.Counts.Count == 3, "missing result timeout");

        await Input(RequestId, 0);
        await Clear();
        await Input(RequestId, 10000);
        await Check();
        await Input(Exchange, 20000);
        await Input(Exchange, 0);
        await Check();
        Require(errors.Count == 3 && errors[2].Contains("WF152") && store.Counts.Count == 3, "exchange NG pulse");
        // On restart a retained ON request + retained OK levels cannot prove a new handover.
        await Input(CompleteId, 10000);
        await Input(Exchange, 10000);
        await Input(Flatness, 10000);
        service = new CProtectWindowUsageRequest(new CRecipeManager(store), manager,
            retryExhausted: exhausted.Add) { ExchangeFailed = errors.Add };
        await Check();
        await Check();
        Require(errors.Count == 4 && api.Request && store.Counts.Count == 3, "restart replayed stale result");
        await Input(RequestId, 0);
        await Clear();
        await Input(RequestId, 10000);
        await Check();
        await Complete();
        await Clear();
        Require(api.Request && store.Counts.Count == 4, "second physical exchange did not start");
        await Input(Flatness, 20000);
        await Input(Flatness, 0);
        await Check();
        await Check();
        Require(errors.Count == 5 && store.Counts.Count == 4 && exhausted.Count == 1,
            "retry NG must alarm once, not count again or report a retry-limit warning");

        // Restart during an unfinished request: a zero baseline and fresh results are required.
        await Input(RequestId, 0);
        await Clear();
        await Input(RequestId, 10000);
        service = new CProtectWindowUsageRequest(new CRecipeManager(store), manager) { ExchangeFailed = errors.Add };
        await Check();
        await Input(Exchange, 10000);
        await Input(Flatness, 10000);
        await Input(CompleteId, 10000);
        await Input(Present, 0);
        await Check();
        Require(errors.Count == 6 && errors.Last().Contains("WF140") && store.Counts.Count == 4,
            "presence must be rechecked after completion");
        await Input(RequestId, 0);
        await Clear();
        await Input(RequestId, 10000);
        await Check();
        api.Words[0xC2B0] = 2;
        await Complete();
        Require(!api.Request && api.Count == 20000 && errors.Count == 6 && store.Counts.SequenceEqual([4, 10, 10, 10, 2])
            && service.EmissionBlockReason == null, "clean exchange after failed restart");
        Console.WriteLine("PASS PTW exchange · START gate, count, reset, pulses, retry, duplicate, NG, timeout, restart");
    }

    private static void VerifyDryRun()
    {
        static ST_SHARED_DEVICE_SNAPSHOT<ST_LASER_STATUS> Read(bool on = false, bool gate = false, bool shutter = false) =>
            new(new(on, shutter, gate, 0)
            {
                Talon = ST_TALON_STATUS.Empty with { LaserOn = on, ShutterOpen = shutter, GateOpen = gate }
            }, "OK", "", DateTimeOffset.UtcNow);
        var normal = CInterLockManager.EvaluateDryRunLasers(_ => Read());
        Require(normal.Count == 24 && normal.All(row => !row.BlocksAutoRun), "8 dry-run lasers OFF/CLOSE");
        foreach (var head in Enumerable.Range(1, 8))
        {
            foreach (var sample in new[]
            {
                Read(on: true), Read(gate: true), Read(shutter: true),
                Read() with { State = "OFFLINE", Value = null },
                Read() with { State = "STALE" }, Read() with { UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(-6) },
                Read() with { State = "N/C", Value = null }
            })
            {
                var checks = CInterLockManager.EvaluateDryRunLasers(number => number == head - 1 ? sample : Read());
                Require(checks.Any(row => row.HeadNo == head && row.BlocksAutoRun) &&
                    checks.All(row => row.HeadNo == head || !row.BlocksAutoRun), $"dry-run H{head} unknown/unsafe");
            }
        }

        ST_INTERFACE_DATA laser = new(default, EN_EQP_MODULE.TalonLaser, 0, "T", "T", true, false, []);
        var regular = CInterLockManager.EvaluateOptics(new Dictionary<string, string>(), [laser],
            _ => Read(), _ => throw new NotSupportedException(), _ => throw new NotSupportedException());
        Require(regular.Count == 3 && regular.All(row => row.BlocksAutoRun), "normal laser readiness must still require ON/OPEN");
        Console.WriteLine("PASS PTW dry-run · all 8 Laser/Gate/Shutter closed, invalid, stale and regular checks");
    }

    private static ST_MELSEC_MAP_DATA Pair(string id, string address, bool output = false) =>
        new(id, true, "IF_PTW", id, 0, address, EN_MELSEC_DATA_TYPE.DWord,
            output ? EN_MELSEC_DIRECTION.Out : EN_MELSEC_DIRECTION.In,
            output ? EN_MELSEC_ACCESS.ReadWrite : EN_MELSEC_ACCESS.Read, 0.0001, 10000, 2, 100, "");

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("PTW exchange: " + message);
    }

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
        Require(devices.TryAdd($"{data.Device}:{data.Number}", device), "Test device already registered");
    }

    private sealed class PtwApi : CMelsecNetApi
    {
        public readonly ConcurrentDictionary<int, int> Words = new();
        public int Requests;
        public bool Request => Words.GetValueOrDefault(0x804E) == 10000;
        public int Count => Words.GetValueOrDefault(0x8052) | (Words.GetValueOrDefault(0x8053) << 16);
        public override int Open(short channelNo, out int path) { path = 1; return 0; }
        public override int Close(int path) => 0;
        public override int SendEx(int path, int network, int station, int type, int address, ref int size, short[] data)
        {
            Require(type == 24 && address is 0x804E or 0x8052 && size == 4, $"unexpected write W{address:X}");
            if (address == 0x804E && data[0] == 10000) Requests++;
            Words[address] = (ushort)data[0];
            Words[address + 1] = (ushort)data[1];
            return 0;
        }
        public override int ReceiveEx(int path, int network, int station, int type, int address, ref int size, short[] data)
        {
            for (var i = 0; i < size / 2; i++) data[i] = unchecked((short)Words.GetValueOrDefault(address + i));
            return 0;
        }
    }

    private sealed class MemoryRecipes : CRecipeFileBase
    {
        public List<int> Counts { get; } = [];
        private static ST_RECIPE_PARAMETER Parameter(string key, string value) => new(key, value, "", "", "", Key: key);
        public override Task<IReadOnlyList<ST_RECIPE_DEFINITION>> LoadAll(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ST_RECIPE_DEFINITION>>([new(Recipe, Recipe, [
                Parameter("CURRENT_PROCESS_COUNT", "10"), Parameter("MAX_PROCESS_COUNT", "10"),
                Parameter("PROTECT_WINDOW_RETRY_COUNT", "1")], [])]);
        public override Task<int> SetProtectWindowCount(string recipeId, int count, CancellationToken cancellationToken = default)
        {
            Require(recipeId == Recipe, "wrong recipe");
            Counts.Add(count);
            return Task.FromResult(count);
        }
        public override Task<ST_RECIPE_DEFINITION?> Find(string recipeId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task Save(ST_RECIPE_DEFINITION recipe, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task Rename(string oldRecipeId, string newRecipeId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task Delete(string recipeId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task<IReadOnlyList<ST_RECIPE_HISTORY>> LoadHistory(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task RecordSelection(string previousRecipeId, string recipeId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
