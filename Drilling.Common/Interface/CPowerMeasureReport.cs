namespace Drilling.Common.Interface;

/// <summary>Run-level event. Sequence is local to lifecycle rows, separate from per-head evidence.</summary>
public sealed record ST_POWER_MEASURE_LIFECYCLE(long Sequence, DateTimeOffset AtUtc, string Event, string Detail);

/// <summary>A batch appended to the single power log. Head results are sent once; lifecycle events incrementally.</summary>
public sealed record ST_POWER_MEASURE_REPORT(string RecipeId, string Origin, DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt, ST_POWER_MEASURE_SNAPSHOT Snapshot, IReadOnlyDictionary<int, bool> Simulation)
{
    public string Source { get; init; } = "POWER_MEASURE_RUN";
    public string ExecutionMode { get; init; } = "";
    public string Trigger { get; init; } = "";
    public bool IncludeHeadResults { get; init; } = true;
    public IReadOnlyList<ST_POWER_MEASURE_LIFECYCLE> Lifecycle { get; init; } = Array.Empty<ST_POWER_MEASURE_LIFECYCLE>();
}
