using System.Diagnostics;
using Drilling.Common.Interface;

namespace Drilling.UI.Menu.Menus;

// A pure shell around the actual nested observer. No view model, WPF or transport.
public sealed partial class CMenuMonitor
{
    public sealed class SyntheticMonitorLog
    {
        private readonly PowerTuneLog _log;
        private readonly ST_POWER_METER_TUNE_SETTINGS _settings;
        public SyntheticMonitorLog(string recipe = "SYNTHETIC_MONITOR", int head = 1, int sensor = 0,
            double target = 1, double initial = 55, bool simulation = true)
        {
            _settings = new(target, "FINE", .01, 8, 0, 360, 0, 2, 0) { InitialAttPosition = initial };
            _log = new(recipe, head, sensor, simulation, _settings);
        }
        public double SelectAndLog(int attempt, IReadOnlyList<ST_POWER_METER_TUNE_SAMPLE> samples)
        {
            var chosen = SelectNextPowerMeterTuneAtt(_settings, samples);
            _log.Decision(attempt, _settings, samples, chosen); return chosen;
        }
        public void Record(int attempt, double requested, double power, IReadOnlyList<double> readings, ST_ATTENUATOR_STATUS_SNAPSHOT snapshot)
            => _log.Measured(attempt, requested, new(true, power, "synthetic read") { Readings = readings, LastReadCompletedUtc = DateTimeOffset.UtcNow },
                Math.Abs(power - _settings.TargetPower) <= _settings.ToleranceW ? "OK" : power < _settings.TargetPower ? "LOW" : "HIGH", snapshot);
        public ST_POWER_MEASURE_REPORT Finish(string state = "OK", string message = "synthetic monitor result") => _log.Report(state, message);
    }
    public static ST_ATTENUATOR_STATUS_SNAPSHOT SyntheticSnapshot(double actual = 60, bool valid = true, bool fresh = true, bool inPosition = true)
        => new(0, new ST_ATTENUATOR_STATUS(actual, actual, "READY", valid), inPosition, 42, DateTimeOffset.UtcNow,
            fresh ? Stopwatch.GetTimestamp() : Stopwatch.GetTimestamp() - Stopwatch.Frequency * 10, fresh ? "VALID" : "STALE", "synthetic cached status");
}
