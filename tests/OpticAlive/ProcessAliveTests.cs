using System.Collections.Concurrent;
using System.Diagnostics;
using Drilling.Common.Interface;

internal static class ProcessAliveTests
{
    private static readonly ST_MELSEC_MAP_DATA Alive = new("PROCESS_LDPRO_ALIVE", true, "IF_PROCESS_DATA", "Process Alive",
        0, "W8007", EN_MELSEC_DATA_TYPE.DWord, EN_MELSEC_DIRECTION.Out, EN_MELSEC_ACCESS.ReadWrite, 0.0001, 10000, 2, 0, "");

    public static async Task Run()
    {
        var devices = new CInterfaceManager();
        var api = new PulseApi();
        using var plc = new CMelsec(devices, map: [Alive], melsecNetApi: api);
        plc.Initialize();
        plc.Open();

        async Task CheckPulses(int count)
        {
            int start = api.Writes.Count;
            var watch = Stopwatch.StartNew();
            while (api.Writes.Count < start + count && watch.ElapsedMilliseconds < (count + 2) * 1000)
                await Task.Delay(20);
            var samples = api.Writes.ToArray()[start..];
            if (samples.Length < count)
                throw new TimeoutException($"W8007 expected {count} writes, received {samples.Length}", plc.LastThreadError);
            for (int i = 1; i < samples.Length; i++)
            {
                double gap = Stopwatch.GetElapsedTime(samples[i - 1].At, samples[i].At).TotalMilliseconds;
                Console.WriteLine($"W8007 raw={samples[i].Raw} interval={gap:F1} ms");
                if (gap is < 900 or > 1500 || samples[i].Raw == samples[i - 1].Raw)
                    throw new InvalidOperationException($"W8007 must alternate every second: {gap:F1} ms, raw={samples[i].Raw}");
            }
        }

        await CheckPulses(3);
        try
        {
            plc.WriteWord(Alive.Id, 1);
            throw new InvalidOperationException("Manual writes must not override automatic output");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("W8007")) { }
        plc.Pause();
        await api.ExpectQuiet("paused");
        plc.Resume();
        await CheckPulses(2);
        devices.Online = false;
        await api.ExpectQuiet("disconnected");
        devices.Online = true;
        plc.Open();
        await CheckPulses(2);
        plc.ReloadMap([Alive with { Use = false }]);
        await api.ExpectQuiet("disabled after reload");
        plc.ReloadMap([Alive, Alive with { Id = "ALIAS", Address = "W8008" }]);
        await api.ExpectQuiet("overlapping high word");
        plc.ReloadMap([Alive with { PollMs = 200 }]);
        await CheckPulses(2);

        // A failed write must not advance the phase or cause a busy retry.
        api.FailNext = true;
        var retry = Stopwatch.StartNew();
        while ((api.FailedAt == 0 || api.Writes.Last().At <= api.FailedAt) && retry.ElapsedMilliseconds < 4000)
            await Task.Delay(20);
        long failure = api.FailedAt;
        var received = api.Writes.ToArray();
        int failed = Array.FindIndex(received, p => p.At == failure);
        if (failed < 0 || failed + 1 >= received.Length || received[failed].Raw != received[failed + 1].Raw ||
            Stopwatch.GetElapsedTime(failure, received[failed + 1].At).TotalMilliseconds < 900)
            throw new InvalidOperationException("Expected same phase retry on the next cycle");
        plc.DeInitialize();
        await api.ExpectQuiet("stopped");
        if (api.Writes.Any(p => p.Raw is not (0 or 10000)) || api.Memory[0] != 123 || api.Memory[3] != 456)
            throw new InvalidOperationException("Expected exactly W8007..W8008 DWORD 0/10000 and unchanged W8006/W8009");

        ST_MELSEC_MAP_DATA?[] invalid = [null, Alive with { DeviceNo = 1 }, Alive with { Address = "W8006" }, Alive with { Id = "OTHER" },
            Alive with { WriteScale = 1 }, Alive with { ReadScale = 1 }, Alive with { Length = 1 },
            Alive with { Direction = EN_MELSEC_DIRECTION.In }, Alive with { Access = EN_MELSEC_ACCESS.Read },
            Alive with { DataType = EN_MELSEC_DATA_TYPE.Double }, Alive with { Length = 3 }];
        await Task.WhenAll(invalid.Select(async row =>
        {
            var mock = new PulseApi();
            // A separate readable row allows the device to open even when the output is absent.
            var probe = Alive with { Id = "PROBE", Group = "CHECK", Address = "W8009", DataType = EN_MELSEC_DATA_TYPE.Word,
                Direction = EN_MELSEC_DIRECTION.In, Access = EN_MELSEC_ACCESS.Read, Length = 1, PollMs = 200 };
            using var other = new CMelsec(new CInterfaceManager(), map: row is null ? [probe] : [probe, row], melsecNetApi: mock);
            other.Initialize();
            other.Open();
            await Task.Delay(1350);
            other.DeInitialize();
            if (!mock.Writes.IsEmpty) throw new InvalidOperationException($"Unexpected output for invalid map: {row}");
        }));
        Console.WriteLine("PASS: W8007 1 s raw 0/10000, adjacent words, pause/resume, reconnect, reload, manual guard, send failure, stop and invalid maps");
    }

    private sealed class PulseApi : CMelsecNetApi
    {
        public volatile bool FailNext;
        public long FailedAt;
        public readonly short[] Memory = [123, 0, 0, 456]; // W8006..W8009
        public readonly ConcurrentQueue<(long At, int Raw)> Writes = new();
        public override int Open(short channelNo, out int path) { path = 1; return 0; }
        public override int Close(int path) => 0;
        public override int SendEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
        {
            bool valid = deviceType == 24 && deviceNo == 0x8007 && size == 4 && data is [0 or 10000, 0];
            long at = Stopwatch.GetTimestamp();
            Writes.Enqueue((at, valid ? data[0] : -1));
            if (FailNext)
            {
                FailNext = false;
                Interlocked.Exchange(ref FailedAt, at);
                return -1;
            }
            if (deviceNo >= 0x8006 && deviceNo + data.Length <= 0x800A)
                data.CopyTo(Memory, deviceNo - 0x8006);
            return valid ? 0 : -1;
        }
        public override int ReceiveEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
        {
            if (deviceType != 24 || deviceNo < 0x8006 || deviceNo + data.Length > 0x800A) return -1;
            Array.Copy(Memory, deviceNo - 0x8006, data, 0, data.Length);
            return 0;
        }
        public async Task ExpectQuiet(string phase)
        {
            int before = Writes.Count;
            await Task.Delay(1350);
            if (Writes.Count != before) throw new InvalidOperationException($"Unexpected W8007 output while {phase}");
        }
    }
}
