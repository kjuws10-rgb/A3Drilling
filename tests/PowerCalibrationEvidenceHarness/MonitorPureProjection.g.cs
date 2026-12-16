// Exact pure calculation/DTO projection from production; BOM/EOL normalization only.
#nullable enable
using System.Diagnostics;
using System.Globalization;
using Drilling.Common.Interface;
namespace Drilling.Common.Interface
{
public enum EN_CONEX_AGP_ERROR
{
    Ok = 0,
    Error = 1,
    Timeout = -1,
    InvalidResponse = -2,
    NotSupported = -99
}

// Intentional breaking change during active development.
// ST_ATTENUATOR_STATUS is a solution-local DTO, not a stable external SDK contract.
// Legacy constructor and Deconstruct compatibility are intentionally not preserved.
public sealed record ST_ATTENUATOR_STATUS(
    double CurrentPosition,
    double TargetPosition,
    string CommandState,
    bool CommOk = true,
    EN_CONEX_AGP_ERROR LastError = EN_CONEX_AGP_ERROR.Ok,
    DateTimeOffset? UpdatedAt = null,
    int? HomeType = null,
    double? NegativeSoftwareLimit = null,
    double? PositiveSoftwareLimit = null,
    double? IGain = null,
    double? PGain = null,
    double? InterpolationFactor = null
);
    public sealed record ST_ATTENUATOR_STATUS_SNAPSHOT(int Number, ST_ATTENUATOR_STATUS? Value, bool IsInPosition, long Version, DateTimeOffset UpdatedAt, long CollectedTimestamp, string State, string Detail)
    {
        public bool IsValid => Value is { CommOk: true, LastError: EN_CONEX_AGP_ERROR.Ok } && double.IsFinite(Value.CurrentPosition);

        public bool IsFresh(TimeSpan maximumAge)
        {
            if (CollectedTimestamp <= 0 || maximumAge < TimeSpan.Zero)
                return false;
            var elapsed = Stopwatch.GetElapsedTime(CollectedTimestamp);
            return elapsed >= TimeSpan.Zero && elapsed <= maximumAge;
        }
    }

}
namespace Drilling.UI.Menu.Menus
{
public sealed partial class CMenuMonitor
{
        private sealed record ST_POWER_METER_TUNE_SETTINGS(
            double TargetPower,
            string Mode,
            double ToleranceW,
            int MaxIterations,
            double AttMinimum,
            double AttMaximum,
            int SettleTimeMs,
            int MeasureCount,
            int MeasureIntervalMs
        )
        {
            public double InitialAttPosition { get; init; } = (AttMinimum + AttMaximum) / 2.0;
        }

        private sealed record ST_POWER_METER_READ_RESULT(bool IsSuccess, double Power, string Message)
        {
            public IReadOnlyList<double> Readings { get; init; } = Array.Empty<double>();
            public DateTimeOffset? LastReadCompletedUtc { get; init; }
        }
        private static double SelectNextPowerMeterTuneAtt(ST_POWER_METER_TUNE_SETTINGS settings, IReadOnlyList<ST_POWER_METER_TUNE_SAMPLE> samples)
        {
            if (samples.Count == 0)
            {
                return NormalizePowerMeterTuneAtt(settings.InitialAttPosition, settings);
            }

            if (TryFindPowerMeterTuneBracket(samples, out var firstBracketSample, out var secondBracketSample) && firstBracketSample is not null && secondBracketSample is not null)
            {
                var bracketCandidate = CalculatePowerMeterBracketCandidate(firstBracketSample, secondBracketSample);
                return EnsurePowerMeterTuneCandidate(bracketCandidate, settings, samples);
            }

            var bestSample = FindBestPowerMeterTuneSample(samples);
            var direction = SelectPowerMeterTuneDirection(settings, samples, bestSample);
            var boundary = direction > 0 ? settings.AttMaximum : settings.AttMinimum;
            var candidate = (bestSample.AttPosition + boundary) / 2.0;
            return EnsurePowerMeterTuneCandidate(candidate, settings, samples);
        }

        private static bool TryFindPowerMeterTuneBracket(IReadOnlyList<ST_POWER_METER_TUNE_SAMPLE> samples, out ST_POWER_METER_TUNE_SAMPLE? firstSample, out ST_POWER_METER_TUNE_SAMPLE? secondSample)
        {
            firstSample = null;
            secondSample = null;
            var bestWidth = double.MaxValue;
            for (var firstIndex = 0; firstIndex < samples.Count; firstIndex++)
            {
                for (var secondIndex = firstIndex + 1; secondIndex < samples.Count; secondIndex++)
                {
                    var first = samples[firstIndex];
                    var second = samples[secondIndex];
                    if (Math.Sign(first.Error) == Math.Sign(second.Error))
                    {
                        continue;
                    }

                    var width = Math.Abs(first.AttPosition - second.AttPosition);
                    if (width >= bestWidth)
                    {
                        continue;
                    }

                    bestWidth = width;
                    firstSample = first;
                    secondSample = second;
                }
            }

            return firstSample is not null && secondSample is not null;
        }

        private static double CalculatePowerMeterBracketCandidate(ST_POWER_METER_TUNE_SAMPLE firstSample, ST_POWER_METER_TUNE_SAMPLE secondSample)
        {
            var minimum = Math.Min(firstSample.AttPosition, secondSample.AttPosition);
            var maximum = Math.Max(firstSample.AttPosition, secondSample.AttPosition);
            var errorDelta = secondSample.Error - firstSample.Error;
            if (Math.Abs(errorDelta) < 0.000000001)
            {
                return (minimum + maximum) / 2.0;
            }

            var candidate = firstSample.AttPosition - firstSample.Error * (secondSample.AttPosition - firstSample.AttPosition) / errorDelta;
            if (!double.IsFinite(candidate))
            {
                return (minimum + maximum) / 2.0;
            }

            var guard = Math.Max((maximum - minimum) * 0.1, 0.0001);
            if (maximum - minimum <= guard * 2.0)
            {
                return (minimum + maximum) / 2.0;
            }

            return Math.Clamp(candidate, minimum + guard, maximum - guard);
        }

        private static ST_POWER_METER_TUNE_SAMPLE FindBestPowerMeterTuneSample(IReadOnlyList<ST_POWER_METER_TUNE_SAMPLE> samples)
        {
            var bestSample = samples[0];
            var bestError = Math.Abs(bestSample.Error);
            for (var index = 1; index < samples.Count; index++)
            {
                var error = Math.Abs(samples[index].Error);
                if (error >= bestError)
                {
                    continue;
                }

                bestSample = samples[index];
                bestError = error;
            }

            return bestSample;
        }

        private static int SelectPowerMeterTuneDirection(ST_POWER_METER_TUNE_SETTINGS settings, IReadOnlyList<ST_POWER_METER_TUNE_SAMPLE> samples, ST_POWER_METER_TUNE_SAMPLE bestSample)
        {
            if (samples.Count == 1)
            {
                return bestSample.Error < 0.0 ? 1 : -1;
            }

            var nearestSampleFound = false;
            var nearestSample = bestSample;
            var nearestDistance = double.MaxValue;
            for (var index = 0; index < samples.Count; index++)
            {
                var sample = samples[index];
                if (sample.Attempt == bestSample.Attempt)
                {
                    continue;
                }

                var distance = Math.Abs(sample.AttPosition - bestSample.AttPosition);
                if (distance < 0.0001 || distance >= nearestDistance)
                {
                    continue;
                }

                nearestSample = sample;
                nearestDistance = distance;
                nearestSampleFound = true;
            }

            if (nearestSampleFound)
            {
                var slope = (bestSample.Error - nearestSample.Error) / (bestSample.AttPosition - nearestSample.AttPosition);
                if (double.IsFinite(slope) && Math.Abs(slope) >= 0.000000001)
                {
                    var predictedMove = -bestSample.Error / slope;
                    if (double.IsFinite(predictedMove) && Math.Abs(predictedMove) >= 0.0001)
                    {
                        return predictedMove > 0.0 ? 1 : -1;
                    }
                }
            }

            return bestSample.Error < 0.0 ? 1 : -1;
        }

        private static double EnsurePowerMeterTuneCandidate(double candidate, ST_POWER_METER_TUNE_SETTINGS settings, IReadOnlyList<ST_POWER_METER_TUNE_SAMPLE> samples)
        {
            candidate = NormalizePowerMeterTuneAtt(candidate, settings);
            if (!IsPowerMeterTuneAttSampled(candidate, samples))
            {
                return candidate;
            }

            if (TrySelectPowerMeterLargestGapCandidate(settings, samples, out var fallbackCandidate))
            {
                return fallbackCandidate;
            }

            return candidate;
        }

        private static bool TrySelectPowerMeterLargestGapCandidate(ST_POWER_METER_TUNE_SETTINGS settings, IReadOnlyList<ST_POWER_METER_TUNE_SAMPLE> samples, out double candidate)
        {
            candidate = NormalizePowerMeterTuneAtt((settings.AttMinimum + settings.AttMaximum) / 2.0, settings);
            var positions = new List<double>(samples.Count + 2)
            {
                NormalizePowerMeterTuneAtt(settings.AttMinimum, settings),
                NormalizePowerMeterTuneAtt(settings.AttMaximum, settings)
            };
            foreach (var sample in samples)
            {
                var position = NormalizePowerMeterTuneAtt(sample.AttPosition, settings);
                if (!ContainsPowerMeterTunePosition(positions, position))
                {
                    positions.Add(position);
                }
            }

            positions.Sort();
            var bestGap = 0.0;
            var found = false;
            for (var index = 0; index + 1 < positions.Count; index++)
            {
                var gap = positions[index + 1] - positions[index];
                if (gap <= bestGap || gap < 0.0002)
                {
                    continue;
                }

                var midpoint = NormalizePowerMeterTuneAtt((positions[index] + positions[index + 1]) / 2.0, settings);
                if (IsPowerMeterTuneAttSampled(midpoint, samples))
                {
                    continue;
                }

                bestGap = gap;
                candidate = midpoint;
                found = true;
            }

            return found;
        }

        private static bool ContainsPowerMeterTunePosition(IReadOnlyList<double> positions, double position)
        {
            for (var index = 0; index < positions.Count; index++)
            {
                if (Math.Abs(positions[index] - position) < 0.0001)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsPowerMeterTuneAttSampled(double candidate, IReadOnlyList<ST_POWER_METER_TUNE_SAMPLE> samples)
        {
            for (var index = 0; index < samples.Count; index++)
            {
                if (Math.Abs(samples[index].AttPosition - candidate) < 0.0001)
                {
                    return true;
                }
            }

            return false;
        }

        private static double NormalizePowerMeterTuneAtt(double value, ST_POWER_METER_TUNE_SETTINGS settings)
        {
            if (!double.IsFinite(value))
            {
                value = (settings.AttMinimum + settings.AttMaximum) / 2.0;
            }

            return Math.Round(Math.Clamp(value, settings.AttMinimum, settings.AttMaximum), 4, MidpointRounding.AwayFromZero);
        }

}
    public sealed record ST_POWER_METER_TUNE_SAMPLE(int Attempt, double AttPosition, double Power, double Error, string Result);
}
