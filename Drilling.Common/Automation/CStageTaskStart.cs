namespace Drilling.Common.Automation;

// Start permission is separate from the running + current run ID handshake and completion.
internal static class CStageTaskStart
{
    internal static bool CanStart(string state, bool simulated = false) =>
        state.ToUpperInvariant() switch
        {
            "IDLE" or "PROGRAMREADY" or "PROGRAMCOMPLETE" => true,
            "STOPPED" or "QUEUECOMPLETE" => simulated,
            _ => false
        };

    // Only the controller owner may send this response, before Run or the first BeginCommandQueue.
    // A timeout or a lost response never proves that a script did not start.
    internal const string Rejected = "ERROR:AUTOMATION1:START_REJECTED:";

    internal static void CheckRejection(string response, int controller)
    {
        if (response?.StartsWith(Rejected, StringComparison.Ordinal) == true)
            throw new CStageStartRejectedException($"A{controller} · {response[Rejected.Length..]}");
    }
}

internal sealed class CStageStartRejectedException(string message) : InvalidOperationException(message);
