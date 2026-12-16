namespace Drilling.Common.Interface;

/// <summary>Run-level event. Sequence is local to lifecycle rows, separate from per-head evidence.</summary>
public sealed record ST_POWER_MEASURE_LIFECYCLE(long Sequence, DateTimeOffset AtUtc, string Event, string Detail);

/// <summary>Measurement snapshot, with lifecycle information for the unified log.</summary>
public sealed record ST_POWER_MEASURE_REPORT(string RecipeId, string Origin, DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt, ST_POWER_MEASURE_SNAPSHOT Snapshot, IReadOnlyDictionary<int, bool> Simulation)
{
    public string Source { get; init; } = "POWER_MEASURE_RUN";
    public string ExecutionMode { get; init; } = "";
    public string Trigger { get; init; } = "";
    public bool IncludeHeadResults { get; init; } = true;
    public IReadOnlyList<ST_POWER_MEASURE_LIFECYCLE> Lifecycle { get; init; } = Array.Empty<ST_POWER_MEASURE_LIFECYCLE>();
}

/// <summary>One best-effort, nonblocking notification after a power operation.</summary>
public static class CPowerLogWarning
{
    public static void Notify(Action<string>? callback, string reason)
    {
        if (callback is null || string.IsNullOrWhiteSpace(reason)) return;
        _ = Task.Run(() =>
        {
            try { callback("파워 측정 로그 저장에 실패했습니다." + Environment.NewLine + reason); }
            catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); }
        });
    }
}
