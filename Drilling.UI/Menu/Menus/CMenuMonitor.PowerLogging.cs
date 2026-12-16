using Drilling.Common.Interface;

namespace Drilling.UI.Menu.Menus;

public sealed partial class CMenuMonitor
{
    /// <summary>Observes the existing Monitor tuner. No device commands, waiting, or changes to its candidates.</summary>
    private sealed class PowerTuneLog(string recipe, int head, int sensor, bool simulation, ST_POWER_METER_TUNE_SETTINGS settings)
    {
        private readonly string _runId = Guid.NewGuid().ToString("N");
        private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
        private readonly long _clock = System.Diagnostics.Stopwatch.GetTimestamp();
        private readonly List<ST_POWER_MEASURE_TRACE> _trace = [];
        private readonly List<ST_POWER_MEASURE_SAMPLE> _samples = [];
        private double? _lastActual;
        private readonly ST_POWER_MEASURE_TARGET _target = new(head, sensor, settings.TargetPower,
            new(settings.Mode, settings.SettleTimeMs, settings.MeasureCount, settings.MeasureIntervalMs)
            { ToleranceW = settings.ToleranceW, MaximumAttempts = settings.MaxIterations, CoolingTimeMs = 0 });

        public void Add(string state, int attempt, string detail, double? requested = null,
            double? actual = null, ST_POWER_MEASURE_SAMPLE? measured = null, ST_POWER_CORRECTION_DECISION? decision = null)
        {
            _trace.Add(new(_runId, _trace.Count + 1L, DateTimeOffset.UtcNow,
                System.Diagnostics.Stopwatch.GetElapsedTime(_clock).TotalMilliseconds, "MANUAL", head, sensor,
                attempt, state, settings.TargetPower, settings.ToleranceW, detail)
            {
                RequestedAngle = requested, ActualAngle = actual, Measurement = measured, Decision = decision,
                ReferenceAngleBasis = "REQUESTED_SETPOINT"
            });
        }

        public void Decision(int attempt, ST_POWER_METER_TUNE_SETTINGS currentSettings,
            IReadOnlyList<ST_POWER_METER_TUNE_SAMPLE> samples, double chosen)
        {
            if (samples.Count == 0)
            {
                Add("INITIAL_POSITION", attempt, "Existing Monitor initial requested position; no slope yet.", chosen);
                return;
            }
            ST_POWER_MEASURE_REFERENCE Reference(ST_POWER_METER_TUNE_SAMPLE sample) => new(sample.Attempt, sample.AttPosition, sample.Power);
            var current = samples[^1].AttPosition;
            ST_POWER_CORRECTION_DECISION decision;
            if (TryFindPowerMeterTuneBracket(samples, out var a, out var b) && a is not null && b is not null)
            {
                var first = Reference(a); var second = Reference(b);
                var raw = CalculatePowerMeterBracketCandidate(a, b);
                decision = new("MONITOR_GUARDED_BRACKET", first, second, CPowerMeasureEvidence.Slope(first, second),
                    raw, chosen, current, null,
                    "Reference angles are commanded setpoints. RawNext is after the existing bracket guard; Next includes rounding/visited-position fallback.")
                { SlopeRoleOverride = "REQUESTED_ANGLE_ESTIMATE" };
            }
            else
            {
                var best = FindBestPowerMeterTuneSample(samples);
                var nearest = samples.Where(sample => sample.Attempt != best.Attempt && Math.Abs(sample.AttPosition - best.AttPosition) >= .0001)
                    .OrderBy(sample => Math.Abs(sample.AttPosition - best.AttPosition)).FirstOrDefault();
                var first = Reference(best); var second = nearest is null ? null : Reference(nearest);
                var direction = SelectPowerMeterTuneDirection(currentSettings, samples, best);
                var boundary = direction > 0 ? currentSettings.AttMaximum : currentSettings.AttMinimum;
                var slope = CPowerMeasureEvidence.Slope(first, second);
                var predicted = slope.HasValue ? -best.Error / slope.Value : double.NaN;
                var usesSlope = slope.HasValue && Math.Abs(slope.Value) >= .000000001 && double.IsFinite(predicted) && Math.Abs(predicted) >= .0001;
                decision = new("MONITOR_BOUNDARY_BISECTION", first, second, slope,
                    (best.AttPosition + boundary) / 2, chosen, current, null,
                    FormattableString.Invariant($"Requested-angle references; Direction={direction}; Boundary_deg={boundary:R}; midpoint then rounding/visited-position fallback."))
                { SlopeRoleOverride = usesSlope ? "REQUESTED_ANGLE_DIRECTION" : "OBSERVATION_ONLY" };
            }
            Add("CORRECTION_DECISION", attempt, decision.Detail, chosen, decision: decision);
        }

        public void Measured(int attempt, double requested, ST_POWER_METER_READ_RESULT result,
            string state, ST_ATTENUATOR_STATUS_SNAPSHOT position)
        {
            // A cached observation is not an arrival fence. Never fill a missing actual with the request.
            var fresh = position.IsFresh(TimeSpan.FromSeconds(2));
            _lastActual = position.IsValid && fresh && position.IsInPosition ? position.Value!.CurrentPosition : null;
            var sample = new ST_POWER_MEASURE_SAMPLE(attempt, requested, result.Power, result.Power - settings.TargetPower, state)
            {
                RequestedAngle = requested, MoveRequested = true, Readings = result.Readings,
                MeasuredAtUtc = result.LastReadCompletedUtc
            };
            _samples.Add(sample);
            Add("MEASURED", attempt,
                $"ReferenceAngle=REQUESTED_SETPOINT; Actual is cached pre-read observation only; ATTState={position.State}; Valid={position.IsValid}; Fresh={fresh}; InPosition={position.IsInPosition}; Version={position.Version}; UpdatedAt={position.UpdatedAt:O}",
                requested, _lastActual, sample);
        }

        public async Task<string?> TrySaveAsync(string configRoot, string state, string message)
        {
            try
            {
                await Task.Run(() => Drilling.File.PowerTable.CPowerUnifiedLogFile.Append(configRoot, Report(state, message))).ConfigureAwait(false);
                return null;
            }
            catch (Exception error)
            {
                // A failed write must not replace the original measurement result or exception.
                return "MONITOR 통합 로그 · " + error.Message;
            }
        }

        public ST_POWER_MEASURE_REPORT Report(string state, string message)
        {
            var headState = state == "WARN" ? "NG" : state;
            Add("HEAD_" + headState, _samples.LastOrDefault()?.Attempt ?? 0,
                message + "; Table/Recipe save NOT_APPLICABLE.");
            var result = new ST_POWER_MEASURE_HEAD(_target, headState, _lastActual, _samples.LastOrDefault()?.Power,
                message, _samples.AsReadOnly()) { Trace = _trace.AsReadOnly(), TableState = "NOT_APPLICABLE" };
            return new(recipe, "MANUAL", _started, DateTimeOffset.UtcNow,
                new(false, new[] { result }, "MONITOR_TUNE") { RunId = _runId, Origin = "MANUAL" },
                new Dictionary<int, bool> { [head] = simulation })
            { Source = "MONITOR_POWER_TUNE", ExecutionMode = "MANUAL", Trigger = "MONITOR_START" };
        }
    }
}
