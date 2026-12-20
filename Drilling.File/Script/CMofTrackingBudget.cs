using System.Globalization;

namespace Drilling.File.Script;

// Check the actual commands on both Build and Process-only replay. The configured scan
// field is an optical budget, not an assertion about a drive's physical limit switches.
internal static class CMofTrackingBudget
{
    private readonly record struct Step(double Seconds, double Distance);

    public static CMofHeadCheck Check(IReadOnlyList<string> lines, int head, double speed, double height, double width, bool xyFlip,
        string encoderAxis, string scaleText, CancellationToken token)
    {
        var reset = $"GalvoEncoderScaleFactorSet({encoderAxis}, 0)";
        var enable = $"GalvoEncoderScaleFactorSet({encoderAxis}, ParameterGetAxisValue({encoderAxis}, AxisParameter.CountsPerUnit) / {scaleText})";
        var scale = Math.Abs(Number(scaleText));
        var resetSeen = false;
        var tracking = false;
        var released = false;
        var finished = false;
        var centered = false;
        string? overrun = null;
        string? outside = null;
        var schedule = new List<Step>();
        double elapsed = 0, worstExcess = 0;
        int outsideCount = 0;
        var jump = double.PositiveInfinity;
        double x = 0, y = 0, distance = 0, advance = 0, rate = 0;
        for (int i = 0; i < lines.Count; ++i)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            var text = lines[i].AsSpan().Trim();
            if (finished)
            {
                // A premature reset in a stored file must not hide later shots.
                if (text.IsEmpty || text.SequenceEqual("end") || text.SequenceEqual("CommandQueueStop()")
                    || text.StartsWith("WaitForMotionDone(")) continue;
                if (!centered && text.StartsWith("GalvoEncoderScaleFactorSet(") && text.EndsWith(", 0)")) continue;
                if (!centered && text.StartsWith("MoveRapid(") && text.EndsWith(", [0,0])"))
                {
                    centered = true;
                    continue;
                }
                throw new InvalidDataException($"H{head:00} 추종 해제 후 예상하지 않은 명령({i + 1}행). DoReady를 다시 진행해 주세요.");
            }
            if (!tracking)
            {
                if (text.SequenceEqual(reset)) resetSeen = true;
                else if (text.StartsWith("MoveRapid(") && !resetSeen)
                    throw new InvalidDataException($"H{head:00} 이전 MOF 설정 해제 명령이 없습니다. DoReady를 다시 진행해 주세요.");
                else if (text.StartsWith("ParameterSetTaskValue(TaskGetIndex(), TaskParameter.MotionUpdateRate,"))
                    rate = LastArgument(text);
                else if (text.StartsWith("SetupAxisSpeed("))
                    jump = Math.Min(jump, LastArgument(text));
                else if (text.StartsWith("GalvoEncoderScaleFactorSet("))
                {
                    if (!resetSeen || !text.SequenceEqual(enable) || !double.IsFinite(scale) || scale <= 0)
                        throw new InvalidDataException($"H{head:00} MOF 축 또는 배율이 일치하지 않습니다. DoReady를 다시 진행해 주세요.");
                    if (!double.IsFinite(speed) || speed <= 0 || !double.IsFinite(height) || height <= 0
                        || !double.IsFinite(width) || width <= 0 || !double.IsFinite(jump) || jump <= 0 || rate <= 0)
                        throw new InvalidDataException($"H{head:00} Stage 속도, 점프 속도, MotionUpdateRate 및 Scan Field 폭·높이를 확인한 뒤 DoReady를 다시 진행해 주세요.");
                    tracking = true;
                }
                continue;
            }
            if (text.SequenceEqual(reset))
            {
                finished = true;
                continue;
            }
            // Stage can start as soon as the script publishes its run ID. A zero-count
            // first point has no explicit encoder wait, but still consumes tracking time.
            if (text.StartsWith("$iglobal[")) released = true;
            if (text.StartsWith("MoveRapid("))
            {
                if (!released || !text.EndsWith("])") || text.LastIndexOf('[') < 0)
                    throw new InvalidDataException($"H{head:00} MOF 준비번호 또는 이동 명령 오류({i + 1}행). DoReady를 다시 진행해 주세요.");
                var pair = text[(text.LastIndexOf('[') + 1)..^2];
                var comma = pair.IndexOf(',');
                if (comma <= 0) throw new InvalidDataException($"H{head:00} MoveRapid {i + 1}행을 확인하세요.");
                var nextX = Number(pair[..comma]);
                var nextY = Number(pair[(comma + 1)..]);
                // The transverse axis has no Stage travel term. Check the final command, including
                // per-shot corrections, against the configured field, never by clamping a point.
                var transverse = xyFlip ? nextY : nextX;
                var excess = Math.Abs(transverse) - width / 2;
                if (excess > 0.000001)
                {
                    outsideCount++;
                    if (excess > worstExcess)
                    {
                        worstExcess = excess;
                        outside = FormattableString.Invariant($"H{head:00} {(xyFlip ? "GY" : "GX")} 목표 {transverse:0.######} mm · 할당 폭 ±{width / 2:0.######} mm 초과 · {i + 1}행");
                    }
                }
                // Even with instantaneous acceleration, both axes must finish the jump.
                var seconds = Math.Max(Math.Abs(nextX - x), Math.Abs(nextY - y)) / jump;
                elapsed += seconds;
                advance += speed * seconds;
                x = nextX;
                y = nextY;
                continue;
            }
            if (text.StartsWith("wait(StatusGetAxisItem(") && text.Contains("AxisStatusItem.AuxiliaryFeedback", StringComparison.Ordinal))
            {
                var target = Math.Abs(Number(text[(text.LastIndexOf(' ') + 1)..^1])) / scale;
                if (target < distance - 0.000001)
                    throw new InvalidDataException($"H{head:00} MOF 대기 위치가 역순입니다. {i + 1}행을 확인하세요.");
                distance = target;
                // Waiting can absorb a gap. It cannot undo an overrun already incurred.
                advance = Math.Max(advance, target);
                released = true;
            }
            else if (released && text.StartsWith("MoveDelay("))
            {
                var delay = LastArgument(text);
                if (delay < 0) throw new InvalidDataException($"H{head:00} MoveDelay {i + 1}행을 확인하세요.");
                var milliseconds = Math.Round(delay * rate, MidpointRounding.AwayFromZero) / rate;
                elapsed += milliseconds / 1000;
                advance += speed * milliseconds / 1000;
            }
            else continue;

            // Keep the first AND last instant for each distinct AUX target. A wait
            // can absorb incoming travel, never the delays incurred after it.
            if (schedule.Count >= 2 && schedule[^1].Distance == distance && schedule[^2].Distance == distance)
                schedule[^1] = new Step(elapsed, distance);
            else
                schedule.Add(new Step(elapsed, distance));
            var lag = advance - distance;
            if (overrun is null && (!double.IsFinite(lag) || lag > height / 2 + 0.000001))
                overrun = FormattableString.Invariant($"H{head:00} MOF 추종 지연 예상 {lag:0.###} mm > 설정 반높이 {height / 2:0.###} mm · {i + 1}행 · Stage {speed:0.###} mm/s · Jump {jump:0.###} mm/s");
        }
        if (!finished || !released || !centered)
            throw new InvalidDataException($"H{head:00} MOF 설정·해제·복귀 명령이 누락되었습니다. DoReady를 다시 진행해 주세요.");
        var limit = overrun is null ? (double?)null : TimingCeiling(schedule, speed, height / 2, token);
        return new CMofHeadCheck(head, speed, limit, overrun, outside, outsideCount, worstExcess * 1000,
            xyFlip ? "GY" : "GX", "");
    }

    // Calculate a nominal bound, never a setpoint. Replaying the time/distance pairs
    // preserves the full lag history including gaps, row returns and irregular spacing.
    private static double TimingCeiling(List<Step> steps, double requested, double halfHeight, CancellationToken token)
    {
        var low = 0d;
        var high = requested;
        for (var i = 0; i < 40 && high - low > 0.000001; i++)
        {
            token.ThrowIfCancellationRequested();
            var candidate = (high + low) / 2;
            double stage = 0, previous = 0;
            var fits = true;
            foreach (var step in steps)
            {
                stage = Math.Max(step.Distance, stage + candidate * (step.Seconds - previous));
                previous = step.Seconds;
                if (!double.IsFinite(stage) || stage - step.Distance > halfHeight)
                {
                    fits = false;
                    break;
                }
            }
            if (fits) low = candidate;
            else high = candidate;
        }
        return Math.Floor(low * 1000) / 1000;
    }

    private static double LastArgument(ReadOnlySpan<char> text) => Number(text[(text.LastIndexOf(',') + 1)..^1]);

    private static double Number(ReadOnlySpan<char> text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) && double.IsFinite(result)
            ? result : throw new InvalidDataException("MOF 시간 계산에 필요한 수치가 유효하지 않습니다.");
}
