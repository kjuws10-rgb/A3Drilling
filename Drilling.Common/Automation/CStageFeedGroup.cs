namespace Drilling.Common.Automation;

// One object per Stage RUN, never shared with an unrelated MANUAL/Correction command.
// The communication interface carries only a command string. Flow the owner through
// its awaited call and Task.Run without a process-wide controller registry.
internal sealed class CStageFeedGroup
{
    internal sealed record Failure(int Controller, string Reason);
    private sealed record Owner(CStageFeedGroup Group, int Controller);
    private static readonly AsyncLocal<Owner?> Current = new();
    private Failure? _failure;
    internal Failure? FirstFailure => Volatile.Read(ref _failure);

    internal async Task<string> Run(int controller, Func<Task<string>> worker)
    {
        var previous = Current.Value;
        Current.Value = new Owner(this, controller);
        try
        {
            return await worker().ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Report(error.Message);
            throw;
        }
        finally { Current.Value = previous; }
    }

    // Report before EndCommandQueue can block, retaining the original controller and diagnosis.
    internal static void Report(string reason)
    {
        if (Current.Value is { } owner)
            Interlocked.CompareExchange(ref owner.Group._failure, new Failure(owner.Controller, reason), null);
    }

    internal static Failure? PeerFailure =>
        Current.Value is { } owner && owner.Group.FirstFailure is { } failure && failure.Controller != owner.Controller
            ? failure : null;
}
