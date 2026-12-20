using Drilling.Common.Interface;

internal static class HandshakeTests
{
    private const string Able = "HANDSHAKE_STG_PROCESS_ABLE";
    private const string Start = "HANDSHAKE_STG_PROCESS_START";

    private static ST_MELSEC_MAP_DATA Signal(string id, string address) =>
        new(id, true, "STAGE", id, 0, address, EN_MELSEC_DATA_TYPE.DWord, EN_MELSEC_DIRECTION.In,
            EN_MELSEC_ACCESS.Read, 1, 1, 2, 60000, "");

    public static async Task Run()
    {
        const string other = "HANDSHAKE_STG_REVIEW_ABLE";
        ST_MELSEC_MAP_DATA[] map = [Signal(Able, "WC10A"), Signal(Start, "WC10C"), Signal(other, "WC220")];
        using var api = new HandshakeApi();
        using var plc = new CMelsec(new CInterfaceManager(), map: map, melsecNetApi: api);
        plc.Initialize();
        plc.Open();
        await plc.RefreshCachedValueAsync(other);
        var initial = await plc.RefreshCachedValueAsync(Able);
        Check(initial is { IsValid: true, Value: 0 }, "initial sample");

        var stage = plc.GetHandshakeSnapshot(out var routes, out var changed);
        Check(routes.Count == 3 && stage[Able].Value is 0 && !changed.IsCompleted, "initial Stage snapshot");
        await plc.RefreshCachedValueAsync(Start);
        Check(!changed.IsCompleted, "unchanged reads must not re-trigger the Stage sequence");

        // Keep the worker in ReceiveEx while additional callers subscribe to the same frame.
        var before = api.Frames;
        api.Level = 1;
        api.Hold();
        var first = plc.RefreshCachedValueAsync(Able);
        Task<ST_MELSEC_CACHED_VALUE> second;
        try
        {
            api.WaitForRead();
            second = plc.RefreshCachedValueAsync(Start);
            using var stop = new CancellationTokenSource();
            var cancelled = plc.RefreshCachedValueAsync(Able, stop.Token);
            stop.Cancel();
            await Expect<OperationCanceledException>(cancelled);
            Check(!first.IsCompleted && !second.IsCompleted, "cancellation affected another waiter");
        }
        finally { api.Release(); }
        var frame = await Task.WhenAll(first, second);
        Check(changed.IsCompletedSuccessfully, "changed input did not wake Stage");
        var latest = plc.GetHandshakeSnapshot(out _, out var next);
        Check(!next.IsCompleted && latest[Able].Value is 1, "Stage notification consumed old signal");
        Check(api.Frames == before + 1 && frame[0].ReadCycleNo > initial.ReadCycleNo &&
            frame[0].ReadCycleNo == frame[1].ReadCycleNo && frame[0].Value is 1 && frame[1].Value is 0,
            "shared read did not return one new pair");

        // A failed attempt must release both waiters without returning the previous valid sample.
        api.Hold();
        var failed = plc.RefreshCachedValueAsync(Able);
        Task<ST_MELSEC_CACHED_VALUE> peer, sibling;
        try
        {
            api.WaitForRead();
            peer = plc.RefreshCachedValueAsync(Start);
            sibling = plc.RefreshCachedValueAsync(other);
            api.Fail = true;
        }
        finally { api.Release(); }
        await Expect<IOException>(failed);
        await Expect<IOException>(peer);
        await Expect<IOException>(sibling);
        Check(next.IsCompletedSuccessfully, "receive error did not wake Stage");
        Check(plc.GetCachedValue(Able) is { IsValid: false, Value: null }, "stale data after failure");
        api.Fail = false;
        plc.Open();
        await plc.RefreshCachedValueAsync(Able);

        // The old receive is still held when reload invalidates its waiter.
        api.Hold();
        var old = plc.RefreshCachedValueAsync(Able);
        try
        {
            api.WaitForRead();
            plc.ReloadMap([Signal(Able, "WC112"), Signal(Start, "WC114")]);
            await Expect<InvalidOperationException>(old);
            Check(plc.GetCachedValue(Able)?.State == EN_MELSEC_CACHE_STATE.Pending, "old generation reused");
        }
        finally { api.Release(); }
        Check((await plc.RefreshCachedValueAsync(Able)).Value is 0, "old response escaped reload");

        // Mix direct reads and central polling. The fake driver must see only the MELSEC worker.
        await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            Check(await Task.Run(() => plc.ReadWordNoLog(Able)) == 0, "wrong direct value");
            Check((await plc.RefreshCachedValueAsync(Start)).Value is 1, "wrong refreshed value");
        }));

        api.Hold();
        var pending = plc.RefreshCachedValueAsync(Able);
        Task? shutdown = null;
        try
        {
            api.WaitForRead();
            shutdown = Task.Run(plc.DeInitialize);
            await Expect<InvalidOperationException>(pending);
        }
        finally
        {
            api.Release();
            if (shutdown != null) await shutdown;
        }
        Check(!plc.IsRunning && plc.GetCachedValue(Able)?.State == EN_MELSEC_CACHE_STATE.Offline,
            "shutdown published an in-flight response");
        Check(!api.WrongThread, "driver called outside the owning worker");
        Console.WriteLine("PASS: handshake fresh shared read, independent cancellation, cross-block failure, map reload, serialized I/O and shutdown");
    }

    private static async Task Expect<T>(Task task) where T : Exception
    {
        try { await task; }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Handshake: " + message);
    }

    private sealed class HandshakeApi : CMelsecNetApi, IDisposable
    {
        private readonly ManualResetEventSlim _entered = new(false), _resume = new(true);
        private int _owner;
        public volatile bool Fail, WrongThread;
        public volatile short Level;
        public int Frames;
        public void Hold() { _entered.Reset(); _resume.Reset(); }
        public void Release() => _resume.Set();
        public void WaitForRead()
        {
            if (!_entered.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Fake read never started");
        }
        public override int Open(short channelNo, out int path)
        {
            _owner = Environment.CurrentManagedThreadId;
            path = 1;
            return 0;
        }
        public override int Close(int path) => 0;
        public override int SendEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
            => throw new InvalidOperationException("Unexpected write");
        public override int ReceiveEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
        {
            if (_owner != Environment.CurrentManagedThreadId) WrongThread = true;
            Check(deviceNo is 0xC10A or 0xC112 or 0xC220 && size is 4 or 8, "unexpected address or transfer size");
            if (size == 8) Interlocked.Increment(ref Frames);
            _entered.Set();
            if (!_resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Fake read not released");
            if (Fail) return -1;
            data[0] = deviceNo == 0xC10A ? Level : (short)0;
            if (size == 8) data[2] = (short)(1 - data[0]);
            return 0;
        }
        public void Dispose() { _resume.Dispose(); _entered.Dispose(); }
    }
}
