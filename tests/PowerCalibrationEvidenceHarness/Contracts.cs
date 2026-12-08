using Drilling.Common.Interface;

namespace Drilling.Common.Managers
{
    // Only referenced by CPowerTableFile.CreateRun, which the harness cannot call.
    public sealed class CManager { public string ConfigRoot => throw new NotSupportedException("No equipment manager in this harness."); }
    public sealed record ST_RECIPE_DEFINITION;
}

namespace Drilling.Common.Interface
{
    public sealed record ST_POWER_MEASURE_REPORT(string RecipeId, string Origin, DateTimeOffset StartedAt,
        DateTimeOffset FinishedAt, ST_POWER_MEASURE_SNAPSHOT Snapshot, IReadOnlyDictionary<int, bool> Simulation);
    public sealed class CPowerMeasureRun
    {
        public CPowerMeasureRun(Drilling.Common.Managers.CManager manager, Drilling.Common.Managers.ST_RECIPE_DEFINITION recipe,
            IReadOnlyList<ST_POWER_MEASURE_TARGET> targets, bool automatic, Func<int, bool, IPowerMeasureTable> tables,
            Action<ST_POWER_MEASURE_REPORT> report) => throw new NotSupportedException("Equipment Run factory is intentionally unavailable; use pure service/session tests.");
    }
}
