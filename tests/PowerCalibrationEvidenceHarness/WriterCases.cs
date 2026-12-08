using System.Collections.Concurrent;
using Drilling.Common.Interface;

internal static partial class Program
{
    private static ST_POWER_MEASURE_TRACE WriterTrace(long sequence) =>
        new("SYNTHETIC_WRITER", sequence, DateTimeOffset.UtcNow, 0, "HARNESS", 1, 0, 0, "WRITER_TEST", 1, .01, "Synthetic writer delivery fixture");
    private static async Task WriterCases()
    {
        await Run("blocked live sink cannot delay actual service cleanup or table completion", async () =>
        {
            using var gate = new ManualResetEventSlim(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writer = new CPowerMeasureEvidenceWriter(trace => { started.TrySetResult(); if (!gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Synthetic gate not released"); }, capacity: 64);
            try
            {
                writer.Enqueue(WriterTrace(0)); await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
                var session = new SyntheticSession((head, angle) => 1); var table = new RecordingTable();
                var snapshot = await Measure("blocked-live-sink", [Target()], session, table, liveSink: writer.Enqueue).WaitAsync(TimeSpan.FromSeconds(3));
                Check(snapshot.Heads.Single().State == "OK" && session.Finishes[1] == 1 && table.Saved.Count == 1, "Blocked writer delayed cleanup/store success");
                Check(!gate.IsSet && writer.DroppedCount == 0, "Writer gate unexpectedly released or dropped fixture evidence");
            }
            finally { gate.Set(); Check(await writer.CompleteAsync(TimeSpan.FromSeconds(2)), "Released writer failed to drain"); }
        });
        await Run("bounded queue records drops timeout and later drains accepted entries", async () =>
        {
            using var gate = new ManualResetEventSlim(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivered = new ConcurrentQueue<long>();
            var writer = new CPowerMeasureEvidenceWriter(trace => { started.TrySetResult(); gate.Wait(TimeSpan.FromSeconds(10)); delivered.Enqueue(trace.Sequence); }, capacity: 2);
            try
            {
                writer.Enqueue(WriterTrace(0)); await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
                writer.Enqueue(WriterTrace(1)); writer.Enqueue(WriterTrace(2)); writer.Enqueue(WriterTrace(3));
                Check(writer.DroppedCount == 1, "Capacity overflow not counted exactly");
                Check(!await writer.CompleteAsync(TimeSpan.FromMilliseconds(30)) && writer.DrainTimedOut, "Blocked drain failed to return bounded timeout");
                writer.Enqueue(WriterTrace(4)); Check(writer.DroppedCount == 2, "Post-completion enqueue drop not counted");
            }
            finally { gate.Set(); Check(await writer.CompleteAsync(TimeSpan.FromSeconds(2)), "Released capacity fixture did not drain"); }
            Check(delivered.SequenceEqual([0L, 1L, 2L]) && writer.SinkFailureCount == 0 && writer.DrainTimedOut, "Accepted FIFO/timeout observation incorrect");
            Evidence.Add(new { caseName = "bounded-writer", synthetic = true, writer.DroppedCount, writer.SinkFailureCount, writer.DrainTimedOut, delivered = delivered.ToArray() });
        });
        await Run("throwing live sink increments failure counter and drains remaining messages", async () =>
        {
            var writer = new CPowerMeasureEvidenceWriter(trace => throw new IOException("synthetic live sink exception"), capacity: 8);
            writer.Enqueue(WriterTrace(1)); writer.Enqueue(WriterTrace(2)); writer.Enqueue(WriterTrace(3));
            Check(await writer.CompleteAsync(TimeSpan.FromSeconds(2)) && writer.SinkFailureCount == 3 && writer.DroppedCount == 0, "Sink throw count or continuation incorrect");
        });
        await Run("trace and lifecycle state use the same accepted FIFO order", async () =>
        {
            var observed = new ConcurrentQueue<string>();
            var writer = new CPowerMeasureEvidenceWriter(trace => observed.Enqueue("TRACE:" + trace.Sequence), capacity: 8,
                stateSink: (state, message) => observed.Enqueue("STATE:" + state + ":" + message));
            writer.Enqueue(WriterTrace(1)); writer.EnqueueState("PREPARED", "one"); writer.Enqueue(WriterTrace(2)); writer.EnqueueState("RELEASED", "two");
            Check(await writer.CompleteAsync(TimeSpan.FromSeconds(2)), "FIFO writer drain failed");
            Check(observed.SequenceEqual(["TRACE:1", "STATE:PREPARED:one", "TRACE:2", "STATE:RELEASED:two"])
                && writer.SinkFailureCount == 0 && writer.DroppedCount == 0, "State/trace queue order crossed");
        });
        await Run("throwing lifecycle state sink cannot terminate trace delivery", async () =>
        {
            var delivered = new ConcurrentQueue<long>();
            var writer = new CPowerMeasureEvidenceWriter(trace => delivered.Enqueue(trace.Sequence), capacity: 8,
                stateSink: (state, message) => throw new IOException("synthetic state sink exception"));
            writer.EnqueueState("ONE", "first"); writer.Enqueue(WriterTrace(1)); writer.EnqueueState("TWO", "last");
            Check(await writer.CompleteAsync(TimeSpan.FromSeconds(2)) && writer.SinkFailureCount == 2 && delivered.SequenceEqual([1L]), "State exception prevented later trace delivery");
        });
        await Run("writer rejects unbounded or invalid configuration and timeout", async () =>
        {
            Throws<ArgumentNullException>(() => new CPowerMeasureEvidenceWriter(null!));
            Throws<ArgumentOutOfRangeException>(() => new CPowerMeasureEvidenceWriter(_ => { }, 0));
            var writer = new CPowerMeasureEvidenceWriter(_ => { });
            Throws<ArgumentOutOfRangeException>(() => writer.CompleteAsync(TimeSpan.Zero).GetAwaiter().GetResult());
            Throws<ArgumentOutOfRangeException>(() => writer.CompleteAsync(Timeout.InfiniteTimeSpan).GetAwaiter().GetResult());
            Check(await writer.CompleteAsync(TimeSpan.FromSeconds(2)), "Empty valid writer did not finish");
        });
        await Run("five-argument Start CLR entry remains callable with original signature", async () =>
        {
            var signature = new[] { typeof(IReadOnlyList<ST_POWER_MEASURE_TARGET>), typeof(IPowerMeasureSession), typeof(IPowerMeasureTable), typeof(CancellationToken), typeof(string) };
            var method = typeof(CPowerMeasureService).GetMethod("Start", signature);
            Check(method is not null && method.ReturnType == typeof(Task), "Original five-argument CLR method removed");
            await using var service = new CPowerMeasureService(); var session = new SyntheticSession((head, angle) => 1);
            await service.Start([Target()], session, null, CancellationToken.None, "LEGACY_FIVE_ARGUMENT");
            var snapshot = service.GetSnapshot(); Check(snapshot.Heads.Single().State == "OK" && snapshot.Origin == "LEGACY_FIVE_ARGUMENT", "CLR shim changed original behavior/origin");
        });
    }
}
