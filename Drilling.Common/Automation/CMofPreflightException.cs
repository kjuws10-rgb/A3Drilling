namespace Drilling.Common.Automation;

// A rejected MOF set is never an upload or RUN result.
public sealed class CMofPreflightException(string message, string alarmSummary, string actionText)
    : InvalidOperationException(message)
{
    public string? ReviewDirectory { get; init; }
    public string AlarmSummary { get; } = alarmSummary;
    public string ActionText { get; } = actionText;
}
