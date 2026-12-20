namespace Drilling.Common.Automation;

// The alarm catalog remains unchanged. Only a rejected MOF build/replay carries these details.
public sealed class CMofPreflightException(string message, string alarmSummary, string actionText)
    : InvalidOperationException(message)
{
    public string AlarmSummary { get; } = alarmSummary;
    public string ActionText { get; } = actionText;
}
