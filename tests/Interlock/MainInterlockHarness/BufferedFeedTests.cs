using System.IO;
using System.Text;
using Drilling.Common.Automation;

internal static class BufferedFeedTests
{
    private const int ControllerCount = 2;
    private const int TasksPerController = 4;
    private const int HeadCount = ControllerCount * TasksPerController;
    private const int TotalShots = 471_120;
    private const int Capacity = 100;
    private const int LinesPerCommand = 1_000;

    public static void Run()
    {
        CheckEncoderWait();
        Console.WriteLine("PASS buffered feed 2 controllers / 8 queues, 471120 shots, full queues before START, independent drain to EOF");
        CheckBoundaries();
        CheckCancellationAndFailure();
        Console.WriteLine("PASS buffered feed BOM, newlines, command size, cancellation and submit failure without retry");
        using (var probe = new CBufferedCommandFeed(Encoding.UTF8.GetBytes(
            "SetupAxisSpeed(GX6, 1500)\nSetupAxisSpeed(GY_6, 1500)\nwait(false)\n"), 2))
        {
            Require(probe.Refill(10, 0, 0, _ => { }, CancellationToken.None) == 1, "multiple commands per status");
            Require(probe.ScannerAxes.SequenceEqual(["GX6", "GY_6"]), "fault diagnostic axes");
        }
        const string oldTail = "SetupAxisSpeed(GX8, 1500)\nSetupAxisSpeed(GY_8, 1500)\nMoveRapid([GX8,GY_8], [0,0])\nCommandQueueStop()\n";
        using (var legacy = new CBufferedCommandFeed(Encoding.UTF8.GetBytes(oldTail), 2))
        {
            Require(legacy.ScannerAxes.SequenceEqual(["GX8", "GY_8"]), "Missing axes before RUN");
            var sent = new List<string>();
            legacy.Pump(4, sent.Add, CancellationToken.None);
            Require(string.Concat(sent) == oldTail.Replace("CommandQueueStop()", "WaitForMotionDone([GX8,GY_8])"), "Unowned queue stop");
        }
        using (var bad = new CBufferedCommandFeed(Encoding.UTF8.GetBytes(oldTail + "POST\n"), 1000))
        {
            try { bad.Pump(1, _ => throw new Exception("Mid-file stop submitted"), CancellationToken.None); }
            catch (InvalidDataException) { }
            Require(!bad.Complete && bad.Submitted == 0, "Mid-file queue stop accepted");
        }
        Console.WriteLine("PASS H08 scanner axes before first submit and single queue owner for legacy MOF");
        CheckRejectedTaskRange();
        CheckLaserPulses();
        Console.WriteLine("PASS T2 command 12 lines 11010-12009, no replay, complete laser pulses at budgets 1/2/1000");
    }

    private static void CheckEncoderWait()
    {
        var heads = new List<SimulatedHead>();
        try
        {
            // No queue may drain before all heads can reach the first encoder wait.
            for (int controller = 0; controller < ControllerCount; controller++)
            for (int task = 1; task <= TasksPerController; task++)
            {
                var head = new SimulatedHead(controller, task);
                heads.Add(head);
                head.Fill();
                Require(head.Feed.Submitted == 1, "First queue monopolized startup.");
            }
            for (int round = 0; round < Capacity; round++)
                foreach (var head in heads) head.Fill();
            foreach (var head in heads)
            {
                head.Fill();
                Require(head.Waiting && !head.Feed.Complete, "A full queue advanced without START.");
            }

            // Virtual Stage START. Different consumers free different numbers of slots.
            for (int tick = 0; tick < 200 && heads.Any(head => !head.Done); tick++)
            {
                for (int i = 0; i < heads.Count; i++)
                {
                    var head = heads[i];
                    if (head.Done) continue;
                    head.Drain(i + 1);
                    head.Fill();
                }
            }
            Require(heads.All(head => head.Done), "A queue stalled or lost its last command.");
            Require(heads.Sum(head => head.Shots) == TotalShots, "Unexpected number of shots.");
            int lines = 1 + 2 * (TotalShots / HeadCount);
            int chunks = (lines + LinesPerCommand - 1) / LinesPerCommand;
            Require(heads.All(head => head.Feed.Lines == lines && head.Feed.Submitted == chunks), "Incorrect queue accounting.");
        }
        finally
        {
            foreach (var head in heads) head.Dispose();
        }
    }

    private sealed class SimulatedHead : IDisposable
    {
        private readonly Queue<string> _commands = new();
        private readonly string _ready;
        private readonly int _firstShot;
        private int _lines;
        public CBufferedCommandFeed Feed { get; }
        public int Shots => _lines / 2;
        public bool Waiting => _commands.Count == Capacity && _commands.Peek().StartsWith(_ready + "\n", StringComparison.Ordinal);
        public bool Done => Feed.Complete && _commands.Count == 0 && _lines == 1 + 2 * (TotalShots / HeadCount);

        public SimulatedHead(int controller, int task)
        {
            _ready = $"READY A{controller}/T{task}";
            _firstShot = (controller * TasksPerController + task - 1) * (TotalShots / HeadCount);
            var data = new StringBuilder(_ready).Append('\n');
            for (int i = 0; i < TotalShots / HeadCount; i++)
            {
                data.Append("WAIT ").Append(_firstShot + i).Append('\n');
                data.Append("SHOT ").Append(_firstShot + i).Append('\n');
            }
            Feed = new CBufferedCommandFeed(Encoding.UTF8.GetBytes(data.ToString()), LinesPerCommand);
        }

        public void Fill()
        {
            int before = _commands.Count;
            int submitted = Feed.Refill(Capacity, Feed.Submitted - before, before, command =>
            {
                Require(_commands.Count < Capacity, "Queue capacity exceeded.");
                _commands.Enqueue(command.Replace("\r\n", "\n"));
            }, CancellationToken.None);
            Require(submitted == _commands.Count - before, "Pump count did not match actual submissions.");
        }

        public void Drain(int slots)
        {
            while (slots-- > 0 && _commands.TryDequeue(out var command))
            {
                using var reader = new StringReader(command);
                int count = 0;
                while (reader.ReadLine() is { } line)
                {
                    int shot = _firstShot + (_lines - 1) / 2;
                    string expected = _lines == 0 ? _ready : _lines % 2 == 1 ? $"WAIT {shot}" : $"SHOT {shot}";
                    if (line != expected) throw new InvalidOperationException($"{_ready} line {_lines}: expected {expected}, got {line}");
                    _lines++;
                    count++;
                }
                Require(count is > 0 and <= LinesPerCommand, "Empty or oversized command.");
            }
        }

        public void Dispose() => Feed.Dispose();
    }

    private static void CheckBoundaries()
    {
        using var feed = new CBufferedCommandFeed(Encoding.UTF8.GetBytes("\uFEFF// Header\n\n준비\r\nB\nC"), 1);
        var commands = new List<string>();
        Require(feed.Pump(0, commands.Add, CancellationToken.None) == 0 && !feed.Complete, "Zero free slots must not consume a line.");
        Require(feed.Pump(2, commands.Add, CancellationToken.None) == 2 && !feed.Complete, "Expected two single-line commands.");
        Require(feed.Pump(2, commands.Add, CancellationToken.None) == 1 && feed.Complete, "Lost final line without a newline.");
        Require(feed.Pump(1, commands.Add, CancellationToken.None) == 0, "EOF advanced.");
        Require(!feed.Drained(true, 0, 2) && !feed.Drained(false, 1, 3) && feed.Drained(true, 0, 3), "Premature queue end");
        Require(commands.Select(line => line.TrimEnd('\r', '\n')).SequenceEqual(new[] { "준비", "B", "C" }), "BOM or newline handling failed.");
    }

    private static void CheckCancellationAndFailure()
    {
        var data = Encoding.UTF8.GetBytes("A\nB\nC\nD\nE\nF\n");
        using var stop = new CancellationTokenSource();
        using var canceled = new CBufferedCommandFeed(data, 2);
        int attempts = 0;
        try
        {
            canceled.Pump(3, _ => { attempts++; stop.Cancel(); }, stop.Token);
            throw new InvalidOperationException("Cancellation was ignored.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Require(attempts == 1, "Another command was sent after cancellation.");

        using var failed = new CBufferedCommandFeed(data, 2);
        var failure = new IOException("Simulated lost acknowledgement");
        attempts = 0;
        try
        {
            failed.Pump(3, _ => { if (++attempts == 2) throw failure; }, CancellationToken.None);
            throw new InvalidOperationException("Submission failure was ignored.");
        }
        catch (IOException error) when (ReferenceEquals(error, failure)) { }
        Require(attempts == 2, "A failed command was retried or skipped.");
        Require(failed.Submitted == 1, "A lost acknowledgement was recorded as a success.");
        bool blocked = false;
        try { failed.Pump(1, _ => attempts++, CancellationToken.None); }
        catch (InvalidOperationException) { blocked = true; }
        Require(blocked && attempts == 2, "A failed queue resumed after an uncertain submission.");
    }

    private static void CheckRejectedTaskRange()
    {
        var script = new StringBuilder();
        for (int i = 0; i < 9; i++) script.AppendLine("// Task=2");
        for (int i = 1; i <= 12_000; i++) script.Append("WAIT ").Append(i).AppendLine();
        using var feed = new CBufferedCommandFeed(Encoding.UTF8.GetBytes(script.ToString()), LinesPerCommand);
        int attempts = 0;
        var rejection = new IOException("T2 command 12 rejected");
        try
        {
            for (int round = 0; round < 12; round++)
                feed.Refill(Capacity, 0, feed.Submitted, command =>
                {
                    if (++attempts != 12) return;
                    Require(command.StartsWith("WAIT 11001\n", StringComparison.Ordinal)
                        && command.EndsWith("WAIT 12000\n", StringComparison.Ordinal), "Wrong T2 payload.");
                    throw rejection;
                }, CancellationToken.None);
            throw new InvalidOperationException("Missing T2 rejection.");
        }
        catch (IOException error) when (ReferenceEquals(error, rejection)) { }
        Require(feed.Submitted == 11 && feed.FirstLine == 11_010 && feed.Lines == 12_009, "Wrong rejected source range.");
        bool blocked = false;
        try { feed.Refill(Capacity, 0, 0, _ => attempts++, CancellationToken.None); }
        catch (InvalidOperationException) { blocked = true; }
        Require(blocked && attempts == 12, "T2 resumed after rejection.");
    }

    private static void CheckLaserPulses()
    {
        const string on = "GalvoLaserOutput(GX2,GalvoLaser.On)\n";
        const string delay = "MoveDelay([GX2,GY2], 0.005)\n";
        const string off = "GalvoLaserOutput(GX2,GalvoLaser.Off)\n";
        const string pulse = on + delay + off;
        foreach (int budget in new[] { 1, 2, LinesPerCommand })
        {
            for (int room = 1; room <= Math.Min(2, budget); room++)
            {
                var script = string.Concat(Enumerable.Repeat("PRE\n", budget - room)) + pulse + "POST\n";
                using var feed = new CBufferedCommandFeed(Encoding.UTF8.GetBytes(script), budget);
                var commands = new List<string>();
                feed.Pump(4, commands.Add, CancellationToken.None);
                Require(feed.Complete && string.Concat(commands) == script && commands.Count(c => c.Contains(pulse)) == 1
                    && commands.All(c => c == pulse || c.Count(ch => ch == '\n') <= budget), $"Split or lost pulse at budget {budget}.");
            }
            foreach (var invalid in new[] { on, on + delay, on + "WAIT\n" + off, on + delay + off.Replace("GX2", "GX3"),
                         pulse.Replace("0.005", "NaN"), pulse.Replace("0.005", "-1") })
            {
                using var feed = new CBufferedCommandFeed(Encoding.UTF8.GetBytes("PRE\n" + invalid), budget);
                var commands = new List<string>();
                try
                {
                    feed.Pump(4, commands.Add, CancellationToken.None);
                    throw new InvalidOperationException("Malformed pulse accepted.");
                }
                catch (InvalidDataException) { }
                Require(commands.All(c => c == "PRE\n"), "Malformed pulse reached the queue.");
            }
        }
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}
