using System.Collections.Concurrent;
using Drilling.Common.Interface;

internal static class MonitorGroupTests
{
    public static async Task Run()
    {
        static ST_MELSEC_MAP_DATA Row(string id, string group, string address, bool rw = false, int poll = 0) =>
            new(id, true, group, id, 0, address, EN_MELSEC_DATA_TYPE.DWord, rw ? EN_MELSEC_DIRECTION.Out : EN_MELSEC_DIRECTION.In,
                rw ? EN_MELSEC_ACCESS.ReadWrite : EN_MELSEC_ACCESS.Read, 1, 1, 2, poll, "");

        // Deliberately place different groups at consecutive addresses. Only common IDs cross the filter.
        ST_MELSEC_MAP_DATA[] map = [
            Row("SLOW_STATUS", "OTHER", "W1000", poll: 60000),
            Row("IF_COMMON", "COMMON", "W1100", poll: 60000),
            Row("HANDSHAKE_STG_DISTORTION_ABLE", "COMMON", "W1200"),
            Row("SVID_FINEALN_CAM1_GLS_RESULT_X", "CAM", "W1300"),
            Row("PROCESS_WAPAGE_USED", "WAPAGE", "W8070", rw: true),
            Row("IOF_POS_ARRAY_1", "IF_IOF_DATA", "W8072", rw: true)
        ];
        using var api = new GroupApi();
        using var plc = new CMelsec(new CInterfaceManager(), map: map, melsecNetApi: api);
        plc.Initialize();
        plc.Open();
        await plc.RefreshMonitorAsync(true, CancellationToken.None);
        api.Reads.Clear();
        void Expect(params int[] addresses)
        {
            var reads = api.Reads.ToArray();
            api.Reads.Clear();
            if (!reads.Order().SequenceEqual(addresses.Order()))
                throw new InvalidOperationException($"Expected {string.Join(",", addresses)}, got {string.Join(",", reads)}");
        }

        await plc.RefreshMonitorAsync(false, "cam", CancellationToken.None);
        Expect();
        await plc.RefreshMonitorAsync(true, "cam", CancellationToken.None);
        Expect(0x1100, 0x1200, 0x1300);
        await plc.RefreshMonitorAsync(false, " WAPAGE ", CancellationToken.None);
        Expect(0x8070);
        await plc.RefreshMonitorAsync(false, "IF_IOF_DATA", CancellationToken.None);
        Expect(0x8072);
        await plc.RefreshMonitorAsync(false, "ALL", CancellationToken.None);
        Expect(0x8070, 0x8072);
        await plc.RefreshMonitorAsync(true, CancellationToken.None);
        Expect(0x1000, 0x1100, 0x1200, 0x1300, 0x8070, 0x8072);

        // Hold an in-flight read. A second subscriber shares it, and a cancelled request
        // must not erase an older subscriber waiting on a different queued block.
        api.Resume.Reset();
        var first = plc.RefreshMonitorAsync(false, "WAPAGE", CancellationToken.None);
        if (!api.Started.Wait(2000)) throw new TimeoutException("Fake read was not started");
        var second = plc.RefreshMonitorAsync(false, "WAPAGE", CancellationToken.None);
        var waiting = plc.RefreshMonitorAsync(false, "IF_IOF_DATA", CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var cancelled = plc.RefreshMonitorAsync(false, "IF_IOF_DATA", cts.Token);
        cts.Cancel();
        try { await cancelled; throw new InvalidOperationException("Cancellation expected"); }
        catch (OperationCanceledException) { }
        finally { api.Resume.Set(); }
        await Task.WhenAll(first, second, waiting);
        Expect(0x8070, 0x8072);

        // A late response from the old map must not overwrite pending data on the new map.
        api.Started.Reset();
        api.Resume.Reset();
        var obsolete = plc.RefreshMonitorAsync(false, "WAPAGE", CancellationToken.None);
        if (!api.Started.Wait(2000)) throw new TimeoutException("Fake reload read was not started");
        plc.ReloadMap(map);
        try { await obsolete; throw new InvalidOperationException("Map change must invalidate the request"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("map changed")) { }
        finally { api.Resume.Set(); }
        await plc.RefreshMonitorAsync(true, "CAM", CancellationToken.None);
        if (plc.GetCachedValue("PROCESS_WAPAGE_USED")?.State != EN_MELSEC_CACHE_STATE.Pending)
            throw new InvalidOperationException("Old response published after map reload");
        plc.DeInitialize();
        Console.WriteLine("PASS: MELSEC selected group, common rows, adjacent IOF isolation, ALL, shared reads, cancellation, map reload");

        await VerifyAutoPermit(Row("OPTIC_EQ_RUN_ABLE", "OPTIC", "W400A", poll: 200),
            Row("PROCESS_WAPAGE_USED", "WAPAGE", "W8070", rw: true));
    }

    private static async Task VerifyAutoPermit(ST_MELSEC_MAP_DATA optic, ST_MELSEC_MAP_DATA display)
    {
        using var api = new GroupApi();
        using var plc = new CMelsec(new CInterfaceManager(), map: [optic, display], melsecNetApi: api);
        plc.Initialize();
        plc.Open();
        await plc.RefreshMonitorAsync(true, "ALL", CancellationToken.None);
        var permit = plc.ReadOpticAutoPermit();
        if (!permit.Able || plc.GetCachedValue(display.Id)?.IsValid != true)
            throw new InvalidOperationException("Expected W400A=101 and a readable monitor row");

        // Tab entry runs a full refresh, while the periodic display refresh only asks for RW rows.
        foreach (var full in new[] { true, false })
        {
            api.DisplayError = full ? DisplayFailure.ReturnCode : DisplayFailure.ShortRead;
            try
            {
                await plc.RefreshMonitorAsync(full, full ? "ALL" : "WAPAGE", CancellationToken.None);
                throw new InvalidOperationException($"Monitor did not report {api.DisplayError}");
            }
            catch (IOException) { }
            if (plc.GetCachedValue(display.Id) is not { State: EN_MELSEC_CACHE_STATE.Error, Value: null })
                throw new InvalidOperationException("The failed display row must not retain old data");
            if (!plc.IsCommunicationAvailable || plc.ReadOpticAutoPermit() != permit)
                throw new InvalidOperationException($"Monitor {api.DisplayError} invalidated AUTO despite W400A=101");
            api.DisplayError = DisplayFailure.None;
            await plc.RefreshMonitorAsync(false, "WAPAGE", CancellationToken.None);
            if (plc.GetCachedValue(display.Id)?.IsValid != true || plc.ReadOpticAutoPermit() != permit)
                throw new InvalidOperationException("Monitor recovery changed the AUTO fault revision");
        }

        // Reading the actual permit is a control read, even when requested from the monitor.
        api.OpticError = true;
        try
        {
            await plc.RefreshMonitorAsync(true, "OPTIC", CancellationToken.None);
            throw new InvalidOperationException("Failed W400A read was not reported");
        }
        catch (IOException) { }
        var failed = plc.ReadOpticAutoPermit();
        if (failed.Able || failed.FaultRevision == permit.FaultRevision)
            throw new InvalidOperationException("W400A failure must revoke AUTO and discard the previous 101");
        api.OpticError = false;
        await plc.RefreshCachedValueAsync(optic.Id);
        var recovered = plc.ReadOpticAutoPermit();
        if (!recovered.Able || recovered.FaultRevision == permit.FaultRevision)
            throw new InvalidOperationException("W400A recovery must not erase an actual AUTO fault");
        api.RunAble = 0;
        await plc.RefreshCachedValueAsync(optic.Id);
        var denied = plc.ReadOpticAutoPermit();
        if (denied.Able || denied.FaultRevision == recovered.FaultRevision)
            throw new InvalidOperationException("A real W400A zero must still revoke AUTO");
        Console.WriteLine("PASS: display return code and short read isolated, W400A failure, recovery and zero still detected");
    }

    private enum DisplayFailure { None, ReturnCode, ShortRead }

    private sealed class GroupApi : CMelsecNetApi, IDisposable
    {
        public volatile DisplayFailure DisplayError;
        public volatile bool OpticError;
        public volatile short RunAble = 101;
        public readonly ConcurrentQueue<int> Reads = new();
        public readonly ManualResetEventSlim Started = new(false), Resume = new(true);
        public override int Open(short channelNo, out int path) { path = 1; return 0; }
        public override int Close(int path) => 0;
        public override int SendEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
            => throw new InvalidOperationException("Unexpected write");
        public override int ReceiveEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
        {
            if (size != 4) throw new InvalidOperationException("Read across unrelated groups");
            Reads.Enqueue(deviceNo);
            if (deviceNo == 0x400A)
            {
                if (OpticError) return -1;
                data[0] = RunAble;
            }
            if (deviceNo == 0x8070)
            {
                if (DisplayError == DisplayFailure.ReturnCode) return -1;
                if (DisplayError == DisplayFailure.ShortRead) size = 2;
            }
            if (!Resume.IsSet)
            {
                Started.Set();
                if (!Resume.Wait(4000)) throw new TimeoutException("Fake read was not released");
            }
            return 0;
        }
        public void Dispose() { Started.Dispose(); Resume.Dispose(); }
    }
}
