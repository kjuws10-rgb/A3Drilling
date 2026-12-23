using System.Globalization;
using Drilling.Common.Station;

namespace Drilling.File.Script;

// Consume exactly the generated commands, also on Process-only replay. No per-shot
// collection. Start at Ready, including a zero-distance row that has no explicit wait.
internal sealed class CMofCycleBudget(int head, double speed, double jump, double countsPerMm, double height)
{
    private double _x, _y, _threshold, _rowMs, _beforeJumpMs, _lag, _rate;
    private bool _ready, _closed;
    private string? _error;
    private CMofRunTiming? _worst;

    public CMofRunTiming Result()
    {
        if (!Positive(speed)) _error ??= "STAGE_SPEED";
        if (!Positive(jump)) _error ??= "SCANNER_JUMP_SPEED";
        if (!Positive(height)) _error ??= "SCAN_FIELD_HEIGHT_Y";
        if (!Positive(countsPerMm)) _error ??= "ENCODER_SCALE";
        if (!_ready) _error ??= "MOF Ready";
        if (!_closed) _error ??= "MOF 추종 해제 명령 누락";
        var result = _worst ?? new CMofRunTiming(head, speed, jump, height, 0, 0, 0, 0, null);
        return result with { Error = _error };
    }

    public void Observe(ReadOnlySpan<char> line, int number)
    {
        if (_error != null) return;
        line = line.Trim();
        if (!_ready)
        {
            if (line.StartsWith("ParameterSetTaskValue(TaskGetIndex(), TaskParameter.MotionUpdateRate,"))
                _rate = Last(line);
            if (line.StartsWith("$iglobal[") && !line.EndsWith(" = 0")) _ready = true;
            return;
        }
        if (_closed) return;
        if (line.StartsWith("GalvoEncoderScaleFactorSet("))
        {
            // The final return to zero is after encoder coupling has ended.
            if (!line.EndsWith(", 0)")) { Invalid(number); return; }
            Record(0, number);
            _closed = true;
            return;
        }
        if (line.StartsWith("MoveRapid("))
        {
            var start = line.LastIndexOf('[');
            if (start < 0 || start >= line.Length - 3 || !line.EndsWith("])")) { Invalid(number); return; }
            var xy = line[(start + 1)..^2];
            var comma = xy.IndexOf(',');
            if (comma < 1) { Invalid(number); return; }
            var x = Number(xy[..comma]);
            var y = Number(xy[(comma + 1)..]);
            if (!double.IsFinite(x) || !double.IsFinite(y)) { Invalid(number); return; }
            // MoveRapid moves the two axes concurrently. Ignore ramp and host overhead.
            _beforeJumpMs = _rowMs;
            _rowMs += 1000 * Math.Max(Math.Abs(x - _x), Math.Abs(y - _y)) / jump;
            (_x, _y) = (x, y);
        }
        else if (line.StartsWith("MoveDelay("))
        {
            var ms = Last(line);
            if (!double.IsFinite(ms) || ms < 0 || !Positive(_rate)) { Invalid(number); return; }
            // MoveDelay is in milliseconds. MotionUpdateRate is in kHz.
            _rowMs += Math.Round(ms * _rate) / _rate;
        }
        else if (line.StartsWith("wait(StatusGetAxisItem("))
        {
            var distance = Math.Abs(Number(line[(line.LastIndexOf(' ') + 1)..^1])) / countsPerMm;
            if (!double.IsFinite(distance)) { Invalid(number); return; }
            if (distance == _threshold) return; // all shots in this row share a barrier
            if (distance < _threshold) { Invalid(number); return; }
            Record(distance - _threshold, number);
            _threshold = distance;
        }
    }

    private void Record(double travel, int line)
    {
        // Waiting for the next AUX threshold absorbs surplus time. It cannot bank it.
        // A return jump belongs to the row that just finished, even with Laser OFF.
        var available = travel * 1000 / speed;
        // A long gap to the next row cannot undo an overrun before the return jump.
        var beforeReturn = _lag + speed * _beforeJumpMs / 1000;
        _lag = Math.Max(0, _lag + speed * _rowMs / 1000 - travel);
        var peak = Math.Max(beforeReturn, _lag);
        if (!double.IsFinite(peak) || !double.IsFinite(available)) { Invalid(line); return; }
        if (_worst is null || !_worst.ExceedsWindow && (peak > _worst.LagMm ||
            peak == _worst.LagMm && _rowMs > _worst.MinRowMs))
            _worst = new(head, speed, jump, height, _rowMs, available, peak, line, null);
        _rowMs = _beforeJumpMs = 0;
    }

    private void Invalid(int line) => _error = $"{line}행의 이동·지연·AUX 조건";
    private static bool Positive(double n) => double.IsFinite(n) && n > 0;
    private static double Last(ReadOnlySpan<char> line) => Number(line[(line.LastIndexOf(',') + 1)..^1]);
    private static double Number(ReadOnlySpan<char> value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.NaN;
}
