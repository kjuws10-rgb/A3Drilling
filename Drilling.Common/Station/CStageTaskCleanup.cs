namespace Drilling.Common.Station;

// Queues own their controller until the worker exits. Never send a Task command to a busy queue.
internal static class CStageTaskCleanup
{
    internal static async Task Run(int[] queueControllers, ST_HEAD_SCRIPT_RESULT[] owned,
        Func<int, CancellationToken, Task> endQueue,
        Func<ST_HEAD_SCRIPT_RESULT, CancellationToken, Task> confirmStop,
        Func<ST_HEAD_SCRIPT_RESULT, CancellationToken, Task> laserOff,
        CancellationToken token)
    {
        // Cancellation callbacks or an individual driver call may block synchronously.
        // Start every controller independently, even if the deadline has already expired.
        var controllers = queueControllers.Union(owned.Select(head => head.AutomationNo)).Order().ToArray();
        var results = await Task.WhenAll(controllers.Select(controller =>
            Task.Run(() => StopController(controller)))).ConfigureAwait(false);
        var failures = results.SelectMany(errors => errors).ToArray();
        if (failures.Length != 0)
            throw new AggregateException("AUTO Task stop failed.", failures);

        async Task<List<Exception>> StopController(int controller)
        {
            var errors = new List<Exception>();
            var heads = owned.Where(head => head.AutomationNo == controller).OrderBy(head => head.TaskNo).ToArray();
            try
            {
                // Always request queue cancellation. A timeout leaves both the queue and its Tasks owned.
                await endQueue(controller, token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                var tasks = string.Join(",", heads.Select(head => $"T{head.TaskNo}"));
                errors.Add(Failure($"A{controller}/{tasks} queue termination", error));
                return errors;
            }

            foreach (var head in heads)
            {
                var phase = "STOP";
                try
                {
                    token.ThrowIfCancellationRequested();
                    await confirmStop(head, token).ConfigureAwait(false);
                    phase = "laser OFF";
                    token.ThrowIfCancellationRequested();
                    await laserOff(head, token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    errors.Add(Failure($"A{controller}/T{head.TaskNo} H{head.HeadNo:00} {phase}", error));
                }
            }
            return errors;
        }

        Exception Failure(string location, Exception error) =>
            error is OperationCanceledException && token.IsCancellationRequested
                ? new TimeoutException($"{location}: cleanup deadline exceeded.", error)
                : new InvalidOperationException($"{location}: {error.Message}", error);
    }
}
