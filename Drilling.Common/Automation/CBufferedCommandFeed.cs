using System.Globalization;
using System.Text;

namespace Drilling.Common.Automation;

/// <summary>One cursor per queue, used only on the controller's command thread.</summary>
public sealed class CBufferedCommandFeed : IDisposable
{
    private readonly StreamReader _reader;
    private readonly int _linesPerCommand;
    private int _sourceLine;
    private readonly bool _stageMof;
    public IReadOnlyList<string> ScannerAxes { get; }
    private string? _deferredOn;
    private bool _failed;

    public CBufferedCommandFeed(byte[] utf8, int linesPerCommand) : this(utf8, linesPerCommand, stageMof: true) { }

    internal CBufferedCommandFeed(byte[] utf8, int linesPerCommand, bool stageMof)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(linesPerCommand, 1);
        _stageMof = stageMof;
        ScannerAxes = ReadScannerAxes(utf8);
        _reader = new StreamReader(new MemoryStream(utf8, writable: false), new UTF8Encoding(false, true));
        _linesPerCommand = linesPerCommand;
        Complete = _reader.EndOfStream;
    }

    // Read only the generated preamble. Axes must be known even if the first submission fails.
    private static List<string> ReadScannerAxes(byte[] bytes)
    {
        var axes = new List<string>(2);
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false), new UTF8Encoding(false, true));
        for (int i = 0; i < 64 && axes.Count < 2 && reader.ReadLine() is { } line; i++)
        {
            var args = Arguments(line.AsSpan().Trim(), "SetupAxisSpeed");
            var comma = args.IndexOf(',');
            if (comma > 0 && IsAxis(args[..comma].Trim()))
                axes.Add(args[..comma].Trim().ToString());
        }
        return axes;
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
    // Original file positions of the current submission, including skipped header/comment lines.
    public int FirstLine { get; private set; }
    public int Lines { get; private set; }

    public bool Drained(bool empty, int pending, int executed) =>
        Complete && Submitted > 0 && empty && pending == 0 && executed == Submitted;

    public int Refill(int capacity, int executed, int pending, Action<string> submit, CancellationToken token)
    {
        // A delayed controller sample may not yet show our most recent submissions.
        var free = capacity - Math.Max(pending, Submitted - executed);
        return Pump(Math.Min(free, 1), submit, token);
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
                while (commands < _linesPerCommand && ReadExecutable(token) is { } line)
                {
                    var content = line.AsSpan().Trim();
                    var laserOn = _stageMof && content.StartsWith("GalvoLaserOutput", StringComparison.OrdinalIgnoreCase)
                        && content.Contains("GalvoLaser.On", StringComparison.OrdinalIgnoreCase);
                    if (laserOn && commands != 0 && _linesPerCommand - commands < 3)
                    {
                        // Leave room for the complete pulse in the next SDK command.
                        _deferredOn = line;
                        break;
                    }
                    if (commands == 0) FirstLine = _sourceLine;
                    Lines = _sourceLine;
                    command.Append(line).Append('\n');
                    commands++;
                    if (!laserOn) continue;

                    // Never submit On without its delay and matching Off, even with a 1- or 2-line budget.
                    var onLine = Lines;
                    var axis = LaserAxis(content, "GalvoLaser.On");
                    var delay = ReadExecutable(token);
                    Lines = _sourceLine;
                    if (!IsAxis(axis) || delay is null || !IsMoveDelay(delay.AsSpan().Trim()))
                        throw new InvalidDataException($"Line {onLine}: expected GalvoLaser.On followed by MoveDelay.");
                    var off = ReadExecutable(token);
                    Lines = _sourceLine;
                    if (off is null || !axis.Equals(LaserAxis(off.AsSpan().Trim(), "GalvoLaser.Off"), StringComparison.Ordinal))
                        throw new InvalidDataException($"Line {onLine}: missing matching GalvoLaser.Off.");
                    command.Append(delay).Append('\n').Append(off).Append('\n');
                    commands += 2;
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
                Complete = _deferredOn is null && _reader.EndOfStream;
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

    private string? ReadExecutable(CancellationToken token)
    {
        if (_deferredOn is { } line)
        {
            _deferredOn = null;
            return line; // Already counted when the previous command reached its budget.
        }
        while (_reader.ReadLine() is { } next)
        {
            token.ThrowIfCancellationRequested();
            _sourceLine++;
            var text = next.AsSpan().TrimStart();
            // Pre-12.21.6 MOF files end with a second queue owner. Preserve the final
            // return-to-center move and wait for it. Only the host ends the queue.
            if (_stageMof && text.TrimEnd().Equals("CommandQueueStop()", StringComparison.OrdinalIgnoreCase))
            {
                if (ScannerAxes.Count != 2 || !_reader.EndOfStream)
                    throw new InvalidDataException($"Line {_sourceLine}: invalid MOF queue terminator.");
                return $"WaitForMotionDone([{ScannerAxes[0]},{ScannerAxes[1]}])";
            }
            if (!text.IsEmpty && !text.StartsWith("//", StringComparison.Ordinal)) return next;
        }
        return null;
    }

    private static ReadOnlySpan<char> Arguments(ReadOnlySpan<char> line, string function)
    {
        if (!line.StartsWith(function, StringComparison.OrdinalIgnoreCase)) return default;
        var call = line[function.Length..].TrimStart();
        return call.Length >= 2 && call[0] == '(' && call[^1] == ')' ? call[1..^1] : default;
    }

    private static ReadOnlySpan<char> LaserAxis(ReadOnlySpan<char> line, string mode)
    {
        var args = Arguments(line, "GalvoLaserOutput");
        var comma = args.IndexOf(',');
        return comma > 0 && args[(comma + 1)..].Trim().Equals(mode, StringComparison.OrdinalIgnoreCase)
            ? args[..comma].Trim() : default;
    }

    private static bool IsAxis(ReadOnlySpan<char> axis)
    {
        if (axis.IsEmpty) return false;
        foreach (var c in axis)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;
        return true;
    }

    private static bool IsMoveDelay(ReadOnlySpan<char> line)
    {
        var args = Arguments(line, "MoveDelay");
        var comma = args.LastIndexOf(',');
        if (comma <= 0 || !double.TryParse(args[(comma + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var delay)
            || !double.IsFinite(delay) || delay < 0) return false;
        var axes = args[..comma].Trim();
        if (axes.Length < 2 || axes[0] != '[' || axes[^1] != ']') return IsAxis(axes);
        axes = axes[1..^1];
        while ((comma = axes.IndexOf(',')) >= 0)
        {
            if (!IsAxis(axes[..comma].Trim())) return false;
            axes = axes[(comma + 1)..];
        }
        return IsAxis(axes.Trim());
    }

    public void Dispose() => _reader.Dispose();
}
