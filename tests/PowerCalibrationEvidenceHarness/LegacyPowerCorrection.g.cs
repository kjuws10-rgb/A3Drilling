// Exact c8 pure correction function; visibility alone changed to public for parity tests.
#nullable enable
namespace Drilling.Common.Interface;
internal static class LegacyPowerCorrection
{
        public static double NextAngle(List<ST_POWER_MEASURE_SAMPLE> samples, double target)
        {
            var below = samples.Where(s => s.Power < target).OrderByDescending(s => s.Power).FirstOrDefault();
            var above = samples.Where(s => s.Power > target).OrderBy(s => s.Power).FirstOrDefault();
            if (below is not null && above is not null)
                return Math.Clamp(below.Angle + (target - below.Power) * (above.Angle - below.Angle) / (above.Power - below.Power), 0, 360);
            var best = samples.MinBy(s => Math.Abs(s.Error))!;
            var other = samples.Where(s => s.Angle != best.Angle && Math.Abs(s.Power - best.Power) > 1e-9).MinBy(s => Math.Abs(s.Angle - best.Angle));
            if (other is not null)
            {
                // Measured slope also supports decreasing ATT curves; do not assume larger angle means more W.
                var estimate = Math.Clamp(best.Angle + (target - best.Power) * (other.Angle - best.Angle) / (other.Power - best.Power), 0, 360);
                if (double.IsFinite(estimate) && samples.All(s => Math.Abs(s.Angle - estimate) > 0.000001))
                    return estimate;
            }

            // No slope yet: probe a nearby angle, widening only if the measured response is flat.
            for (var step = 10.0; step <= 640; step *= 2)
                foreach (var candidate in new[]
                {
                    Math.Clamp(best.Angle + step, 0, 360),
                    Math.Clamp(best.Angle - step, 0, 360)
                }

                )
                    if (samples.All(s => Math.Abs(s.Angle - candidate) > 0.000001))
                        return candidate;
            return best.Angle;
        }

}
