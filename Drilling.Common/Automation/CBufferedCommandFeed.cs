using System.Text;

namespace Drilling.Common.Automation;

/// <summary>One cursor per queue, used only on the controller's command thread.</summary>
public sealed class CBufferedCommandFeed : IDisposable
{
    private readonly StreamReader _reader;
    private readonly int _linesPerCommand;
    private bool _failed;

    public CBufferedCommandFeed(byte[] utf8, int linesPerCommand)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(linesPerCommand, 1);
        _reader = new StreamReader(new MemoryStream(utf8, writable: false), new UTF8Encoding(false, true));
        _linesPerCommand = linesPerCommand;
        Complete = _reader.EndOfStream;
    }

    public static void ValidateStageHeader(byte[] utf8, int task, long runId)
    {
        if (runId <= 0) throw new InvalidDataException("Missing MOF run ID.");
        var slot = CMofReadiness.VariableIndex(task);
        var taskTag = FormattableString.Invariant($"// Task={task}");
        var marker = FormattableString.Invariant($"// MOF Ready: GlobalInteger[{slot}], RunId={runId}");
        var clear = FormattableString.Invariant($"$iglobal[{slot}] = 0");
        var publish = FormattableString.Invariant($"$iglobal[{slot}] = {runId}");
        using var reader = new StreamReader(new MemoryStream(utf8, writable: false), new UTF8Encoding(false, true));
        bool taskMatched = false, markerMatched = false, cleared = false;
        while (reader.ReadLine() is { } line)
        {
            var value = line.Trim();
            if (value.StartsWith("// Task=", StringComparison.Ordinal)) taskMatched = value == taskTag;
            if (value.StartsWith("// MOF Ready:", StringComparison.Ordinal)) markerMatched = value == marker;
            if (!value.StartsWith("$iglobal[", StringComparison.OrdinalIgnoreCase)) continue;
            if (!taskMatched || !markerMatched) break;
            if (cleared && value == publish) return;
            if (cleared || value != clear) break;
            cleared = true;
        }
        throw new InvalidDataException($"T{task} MOF 준비 슬롯 또는 실행번호 불일치. DoReady를 다시 진행하세요.");
    }

    public bool Complete { get; private set; }
    public int Submitted { get; private set; }
    public int Lines { get; private set; }

    public bool Drained(bool empty, int pending, int executed) =>
        Complete && Submitted > 0 && empty && pending == 0 && executed == Submitted;

    public int Refill(int capacity, int executed, int pending, Action<string> submit, CancellationToken token)
    {
        // A delayed controller sample may not yet show our most recent submissions.
        var free = capacity - Math.Max(pending, Submitted - executed);
        return Pump(Math.Min(free, Submitted == 0 ? 1 : 4), submit, token);
    }

    public int Pump(int freeSlots, Action<string> submit, CancellationToken token)
    {
        if (_failed) throw new InvalidOperationException("A failed queue cannot be resumed.");
        var sent = 0;
        try
        {
            while (!Complete && sent < freeSlots)
            {
                token.ThrowIfCancellationRequested();
                var command = new StringBuilder();
                var commands = 0;
                while (commands < _linesPerCommand && _reader.ReadLine() is { } line)
                {
                    Lines++;
                    var content = line.AsSpan().TrimStart();
                    if (content.IsEmpty || content.StartsWith("//", StringComparison.Ordinal)) continue;
                    command.Append(line).Append('\n');
                    commands++;
                }
                token.ThrowIfCancellationRequested();
                if (commands == 0)
                {
                    Complete = true;
                    if (Submitted == 0) throw new InvalidOperationException("No executable lines in buffered file.");
                    break;
                }
                submit(command.ToString());
                Submitted++;
                sent++;
                Complete = _reader.EndOfStream;
            }
            return sent;
        }
        catch
        {
            // A rejected/lost acknowledgement must never replay a partially executed command.
            _failed = true;
            throw;
        }
    }

    public void Dispose() => _reader.Dispose();
}
