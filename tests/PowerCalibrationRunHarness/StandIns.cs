using Drilling.Common.Interface;

namespace Drilling.Common.Automation { }
namespace Drilling.Common.Station { }
namespace Drilling.Common.Managers
{
    public enum EN_SETTING_TAB { Option }
    public sealed record ST_RECIPE_DEFINITION(string Id);
    public sealed class CSettingManager
    {
        public string GetValue(EN_SETTING_TAB tab, string key, string fallback = "") => fallback;
    }
    public sealed class CManager
    {
        public string ConfigRoot { get; } = Path.Combine(AppContext.BaseDirectory, "synthetic-fixtures", Guid.NewGuid().ToString("N"), "Config");
        public CPowerMeasureService PowerMeasure { get; } = new();
        public Scenario Scenario { get; } = new();
        public FakeRecipe Recipe() => new(Scenario);
        public FakeLog Log() => new();
    }
    public sealed class Scenario
    {
        public bool FailPrepare, FailSave, CancelSave, FailRelease, CancelRead;
        public Action? OnRead;
        public int OffAttempts, Saves, HeadFinishes;
    }
    public sealed class FakeRecipe(Scenario state)
    {
        public Task SavePowerMeasureAngles(string recipe, Dictionary<int, double> angles, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (state.CancelSave) throw new OperationCanceledException("synthetic recipe cancellation");
            if (state.FailSave) throw new IOException("synthetic recipe failure");
            state.Saves++; return Task.CompletedTask;
        }
    }
    public sealed class FakeLog
    {
        public void WriteStationState(string station, string state, string group, string message) { }
    }
}
namespace Drilling.Common.Interface
{
    // No vendor assembly, native library, transport, motion, or real file is used by these stand-ins.
    internal sealed class CPowerMeasureDeviceSession(Drilling.Common.Managers.CManager manager,
        Drilling.Common.Managers.ST_RECIPE_DEFINITION recipe, IReadOnlyList<ST_POWER_MEASURE_TARGET> targets)
        : IPowerMeasureSession, IAsyncDisposable
    {
        public Task PrepareAll(CancellationToken token)
        {
            _ = recipe.Id; _ = targets.Count;
            token.ThrowIfCancellationRequested();
            if (manager.Scenario.FailPrepare) throw new InvalidOperationException("synthetic preparation failure");
            return Task.CompletedTask;
        }
        public Task CheckStageReady(CancellationToken token) { token.ThrowIfCancellationRequested(); return Task.CompletedTask; }
        public void EnsureStageReady() { }
        public Task MaintainStageFeedback(CancellationToken token) => Task.Delay(Timeout.Infinite, token);
        public bool IsSimulation(int head) => true;
        public Task Prepare(ST_POWER_MEASURE_TARGET target, CancellationToken token) => Task.CompletedTask;
        public Task<double> GetAttenuatorPosition(ST_POWER_MEASURE_TARGET target, CancellationToken token) => Task.FromResult(90d);
        public Task MoveAttenuator(ST_POWER_MEASURE_TARGET target, double angle, CancellationToken token) => Task.CompletedTask;
        public Task BeginMeasurement(ST_POWER_MEASURE_TARGET target, CancellationToken token) => Task.CompletedTask;
        public Task EndMeasurement(ST_POWER_MEASURE_TARGET target) => Task.CompletedTask;
        public Task<double> ReadPower(ST_POWER_MEASURE_TARGET target, CancellationToken token)
        {
            manager.Scenario.OnRead?.Invoke();
            token.ThrowIfCancellationRequested();
            if (manager.Scenario.CancelRead) throw new OperationCanceledException("synthetic read cancellation");
            return Task.FromResult(1d);
        }
        public Task Finish(ST_POWER_MEASURE_TARGET target) { manager.Scenario.HeadFinishes++; return Task.CompletedTask; }
        public ValueTask DisposeAsync()
        {
            manager.Scenario.OffAttempts++;
            if (manager.Scenario.FailRelease) throw new IOException("synthetic release failure");
            return ValueTask.CompletedTask;
        }
    }
}
