using Drilling.Common.Interface;

internal static class ShutdownTests
{
    private const string Id = "HANDSHAKE_STG_PROCESS_ABLE";

    private enum Scenario { Poll, Direct, BitWrite, Readback, Opening }

    private static readonly ST_MELSEC_MAP_DATA Signal = new(Id, true, "STAGE", Id, 0, "WC10A",
        EN_MELSEC_DATA_TYPE.DWord, EN_MELSEC_DIRECTION.In, EN_MELSEC_ACCESS.Read, 1, 1, 2, 60000, "");

    public static async Task Run()
    {
        foreach (var scenario in Enum.GetValues<Scenario>())
            await BlockReceive(scenario);
        PauseAndReconnect();
        Console.WriteLine("PASS: bounded MELSEC shutdown, no late feedback or writes, worker-owned close, pause and reconnect");
    }

    private static void PauseAndReconnect()
    {
        var api = new BlockedApi();
        using var plc = new CMelsec(new CInterfaceManager(), map: [Signal], melsecNetApi: api);
        plc.Initialize();
        plc.Open();
        plc.Pause();
        plc.DeInitialize();
        Check(!plc.IsRunning && api.Closes == 1 && !api.UnsafeClose, "paused worker did not close");
        plc.Initialize();
        plc.Open();
        Check(plc.ReadWordNoLog(Id) == 0, "reconnect after ordinary shutdown failed");
        plc.Dispose();
        Check(!plc.IsRunning && api.Closes == 2 && !api.UnsafeClose, "normal close after reconnect");
        RequireDisposed(plc);
    }

    private static void RequireDisposed(CMelsec plc)
    {
        try { plc.Initialize(); }
        catch (ObjectDisposedException) { return; }
        throw new InvalidOperationException("MELSEC reopened after final shutdown");
    }

    private static async Task BlockReceive(Scenario scenario)
    {
        var writable = Signal with { Direction = EN_MELSEC_DIRECTION.Out, Access = EN_MELSEC_ACCESS.ReadWrite };
        var signal = scenario switch
        {
            Scenario.BitWrite => writable with { Address = "WC10A.0", DataType = EN_MELSEC_DATA_TYPE.Bit, Length = 1 },
            Scenario.Readback => writable,
            _ => Signal
        };
        var api = new BlockedApi { ExpectedBytes = signal.Length * 2 };
        using var plc = new CMelsec(new CInterfaceManager(), map: [signal], melsecNetApi: api);
        plc.Initialize();
        if (scenario != Scenario.Opening)
        {
            plc.Open();
            Check((await plc.RefreshCachedValueAsync(Id)).IsValid, "missing initial sample");
        }
        api.Hold = true;
        int request = scenario == Scenario.Readback ? plc.QueueWriteWord(Id, 1) : 0;
        Task read = scenario switch
        {
            Scenario.Poll => plc.RefreshCachedValueAsync(Id),
            Scenario.Direct => Task.Run(() => plc.ReadWordNoLog(Id)),
            Scenario.BitWrite => Task.Run(() => plc.WriteBit(Id, true)),
            Scenario.Opening => Task.Run(() => plc.Open()),
            _ => Task.CompletedTask
        };
        try
        {
            await api.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var shutdown = Task.Run(plc.Dispose);
            await Task.WhenAll(shutdown, request == 0 ? ExpectStopped(read) : read).WaitAsync(TimeSpan.FromSeconds(2));
            Console.WriteLine($"MELSEC {scenario} shutdown while blocked: {watch.Elapsed.TotalMilliseconds:F1} ms");
            RequireDisposed(plc);
            Check(api.Closes == 0, "closed a channel while ReceiveEx was blocked");
            Check(plc.GetCachedValue(Id) is { State: EN_MELSEC_CACHE_STATE.Offline, Value: null },
                "stale data remained available during shutdown");
        }
        finally { api.Release.TrySetResult(); }

        await api.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(SpinWait.SpinUntil(() => !plc.IsRunning, 5000), "worker did not finish after native return");
        Check(api.HeldReads == 1, "started another read after shutdown");
        Check(api.Sends == (request == 0 ? 0 : 1), "sent a write after shutdown");
        if (request != 0)
            Check(plc.GetWriteStatus(request)?.Result == EN_MELSEC_WRITE_RESULT.Cancelled, "late write confirmation");
        Check(!plc.IsCommunicationAvailable && !plc.TryGetReadSnapshot(Id, out _, out _) &&
            plc.GetCachedValue(Id) is { State: EN_MELSEC_CACHE_STATE.Offline, Value: null },
            "late receive restored communication or published feedback");
        plc.Dispose();
        Check(api.Closes == 1 && !api.UnsafeClose, "expected a single Close on the idle owner thread");
    }

    private static async Task ExpectStopped(Task read)
    {
        try { await read; }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { return; }
        throw new InvalidOperationException("Read reported success during shutdown");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("MELSEC shutdown: " + message);
    }

    private sealed class BlockedApi : CMelsecNetApi
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Hold, UnsafeClose;
        public int Closes, HeldReads, Sends;
        public int ExpectedBytes = 4;
        private int _owner;
        private volatile bool _receiving;

        public override int Open(short channelNo, out int path)
        {
            _owner = Environment.CurrentManagedThreadId;
            path = 17;
            return 0;
        }

        public override int ReceiveEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
        {
            Check(path == 17 && deviceNo == 0xC10A && size == ExpectedBytes &&
                _owner == Environment.CurrentManagedThreadId, "unexpected read or worker");
            Array.Clear(data);
            if (!Hold) return 0;
            _receiving = true;
            Interlocked.Increment(ref HeldReads);
            try
            {
                Entered.TrySetResult();
                if (!Release.Task.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Fake read not released");
                data[0] = 1;
                return 0;
            }
            finally { _receiving = false; }
        }

        public override int Close(int path)
        {
            if (path != 17 || _receiving || _owner != Environment.CurrentManagedThreadId) UnsafeClose = true;
            Interlocked.Increment(ref Closes);
            Closed.TrySetResult();
            return 0;
        }

        public override int SendEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
        {
            Interlocked.Increment(ref Sends);
            Check(path == 17 && deviceNo == 0xC10A && _owner == Environment.CurrentManagedThreadId, "unexpected send");
            return 0;
        }
    }
}
