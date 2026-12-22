namespace Drilling.Common.Automation;

public partial class CAutomationManager
{
    // Explicitly confirmed AUTO STOP. Ordinary simulated STOP normally keeps the old
    // status for diagnostics, so drop only that same session before the Idle readback.
    internal async Task<string> StopForAutoEntry(int controller, int task, bool simulation, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (simulation != IsSimul(controller) || !IsConnect(controller))
                throw new InvalidOperationException("컨트롤러 연결 상태를 확인해 주세요.");
            if (!simulation)
                return await StopTask(task, controller, token).ConfigureAwait(false);
            if (_stageSimulationTasks.TryGetValue((controller, task), out var session))
            {
                session.Stop();
                _stageSimulationTasks.TryRemove(KeyValuePair.Create((controller, task), session));
            }
            return await ReadTaskStatus(task, controller, token).ConfigureAwait(false);
        }
        finally { StatusSnapshots.InvalidateTask(task, controller); }
    }

    // Manual MOF never issues an unconditional STOP. Only the same completed program may be unloaded.
    internal async Task PrepareManualMofTasks(IEnumerable<(int Controller, int Task)> targets, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var pending = new List<(int Controller, int Task, string Run)>();
        var simulated = new List<(int Controller, int Task, CStageSimulatedTask Session)>();
        foreach (var (controller, task) in targets.Distinct())
        {
            limit.Token.ThrowIfCancellationRequested();
            ValidateTaskIndex(task);
            if (IsSimul(controller))
            {
                // Completed simulation sessions are local and never own a physical program.
                if (_stageSimulationTasks.TryGetValue((controller, task), out var session))
                {
                    var state = session.State;
                    if (!CStageTaskStart.CanStart(state, simulated: true))
                        throw new InvalidOperationException($"Controller {controller + 1} Task {task} · {state}");
                    if (state != "Idle") simulated.Add((controller, task, session));
                }
                continue;
            }

            var result = await Request(controller, task, null).ConfigureAwait(false);
            if (result != "Idle") pending.Add((controller, task, result));
        }

        foreach (var (controller, task, session) in simulated)
        {
            limit.Token.ThrowIfCancellationRequested();
            if (!IsSimul(controller) || !_stageSimulationTasks.TryRemove(KeyValuePair.Create((controller, task), session)))
                throw new InvalidOperationException($"Controller {controller + 1} Task {task} · 실행 상태가 변경되었습니다.");
            StatusSnapshots.InvalidateTask(task, controller);
        }
        foreach (var (controller, task, run) in pending)
        {
            try { await Request(controller, task, run).ConfigureAwait(false); }
            finally { StatusSnapshots.InvalidateTask(task, controller); }
        }

        async Task<string> Request(int controller, int task, string? run)
        {
            var label = $"Controller {controller + 1} Task {task}";
            try
            {
                limit.Token.ThrowIfCancellationRequested();
                if (!IsConnect(controller) || IsSimul(controller))
                    throw new InvalidOperationException("컨트롤러 연결 상태를 확인해 주세요.");
                var command = run is null ? $"CHECK_RELEASE|{task}" : $"RELEASE_OWNED|{task}|{run}";
                var reply = await ExecuteRaw("AUTOMATION1:SCRIPT|" + command, controller, limit.Token).ConfigureAwait(false);
                var prefix = $"OK:RELEASE:{task}:";
                if (reply.StartsWith(prefix, StringComparison.Ordinal))
                {
                    var value = reply[prefix.Length..];
                    if (value == "Idle" || (run is null && Guid.TryParseExact(value, "N", out _)))
                        return value;
                }
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(reply) ? "컨트롤러 응답이 없습니다." : reply);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException($"{label} · Task 정리 시간이 초과되었습니다.");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                throw new InvalidOperationException($"{label} · {error.Message}", error);
            }
        }
    }
}
