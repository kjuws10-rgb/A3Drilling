using Drilling.Common.Managers;

namespace Drilling.Common.Station;

public sealed partial class CStationProcess
{
    private readonly record struct AutoTask(int Controller, int TaskNo, bool Simulation)
    {
        public string Label => $"Controller {Controller + 1} / Task {TaskNo}";
    }

    // Only MODE -> AUTO calls this. Neither the next glass nor a sequence reset should issue STOP.
    public async Task<bool> PrepareAutoTasks(Func<string, Task<bool>> confirm, CancellationToken token = default)
    {
        void CheckStation()
        {
            lock (_sequenceLock)
            {
                RequireStageRequestsAvailable();
                if (StageRequests.IsRunning || StageRequests.NeedsCleanup)
                    throw new InvalidOperationException("기존 AUTO 시퀀스의 정리가 끝나지 않았습니다.");
            }
        }

        CheckStation();
        var settings = _settingManager.LoadSection(EN_SETTING_TAB.Option, token);
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in settings)
            if (!string.IsNullOrWhiteSpace(row.Key)) parameters[row.Key] = row.Value;
        var targets = Enumerable.Range(1, 8).Where(head => ReadHeadUse(parameters, head))
            .Select(head => (Controller: ReadHeadAutomationNo(parameters, head), TaskNo: ReadHeadAutomationTaskNo(parameters, head)))
            .Distinct().OrderBy(key => key.Controller).ThenBy(key => key.TaskNo)
            .Select(key => new AutoTask(key.Controller, key.TaskNo, _automationManager.IsSimul(key.Controller))).ToArray();

        void CheckSettings()
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(settings, _settingManager.LoadSection(EN_SETTING_TAB.Option, token)))
                throw new InvalidOperationException("헤드 설정이 변경되었습니다. 다시 시도해 주세요.");
            CheckStation();
        }

        var before = await ReadAutoTasks(targets, token);
        var lines = before.Where(item => item.Value.State != "Idle").Select(item =>
            $"{item.Key.Label}   {item.Value.State}   {(item.Value.SourceFile.Length == 0 ? "(파일명 미확인)" : item.Value.SourceFile)}");
        // Return to the caller's dispatcher for the single MODE confirmation.
        if (!await confirm(string.Join(Environment.NewLine, lines))) return false;
        CheckSettings();

        var current = await ReadAutoTasks(targets, token).ConfigureAwait(false);
        var pending = current.Where(item => item.Value.State != "Idle").ToArray();
        foreach (var (target, status) in pending)
        {
            var shown = before[target];
            if (shown.State == "Idle" || shown.SourceFile != status.SourceFile || shown.State != status.State)
                throw new InvalidOperationException($"{target.Label} 상태가 변경되었습니다. 다시 확인해 주세요.");
        }

        if (pending.Length != 0)
        {
            CheckSettings();
            // Limit waiting for the command lane as well as the controller's own STOP timeout.
            using var stopLimit = CancellationTokenSource.CreateLinkedTokenSource(token);
            stopLimit.CancelAfter(TimeSpan.FromSeconds(5 * (1 + pending.GroupBy(item => item.Key.Controller).Max(group => group.Count()))));
            // Attempt every confirmed STOP even if a different controller or Task fails.
            async Task<string?> Stop(AutoTask target)
            {
                try
                {
                    ValidateConnection(target);
                    var reply = await _automationManager.StopForAutoEntry(target.Controller, target.TaskNo, target.Simulation, stopLimit.Token).ConfigureAwait(false);
                    ValidateTaskReply(target, reply);
                    return null;
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    var reason = error is OperationCanceledException ? "정지 시간 초과" : error.Message;
                    return $"{target.Label} STOP 실패 · {reason}";
                }
            }
            var failures = await Task.WhenAll(pending.Select(item => Stop(item.Key))).ConfigureAwait(false);
            current = await ReadAutoTasks(targets, token).ConfigureAwait(false);
            var errors = failures.OfType<string>().Concat(current.Where(item => item.Value.State != "Idle")
                .Select(item => $"{item.Key.Label} Idle 확인 실패 · {item.Value.State}")).ToArray();
            if (errors.Length != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
        }
        CheckSettings();
        return true;
    }

    private void ValidateConnection(AutoTask target)
    {
        if (!_automationManager.IsConnect(target.Controller) || _automationManager.IsSimul(target.Controller) != target.Simulation)
            throw new InvalidOperationException("컨트롤러 연결 상태를 확인해 주세요.");
    }

    private static ST_AUTOMATION_TASK_STATUS ValidateTaskReply(AutoTask target, string reply)
    {
        var status = ParseAutomationTaskStatus(reply);
        if (status.TaskNo != target.TaskNo || status.State.Length == 0 || reply.Split(':').Length < 6)
            throw new InvalidOperationException($"Task 응답 오류 · {reply}");
        if (status.State == "Idle" && status.ErrorMessage.Length != 0)
            throw new InvalidOperationException(status.ErrorMessage);
        return status;
    }

    private async Task<Dictionary<AutoTask, ST_AUTOMATION_TASK_STATUS>> ReadAutoTasks(AutoTask[] targets, CancellationToken token)
    {
        var result = new Dictionary<AutoTask, ST_AUTOMATION_TASK_STATUS>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        foreach (var target in targets)
        {
            try
            {
                ValidateConnection(target);
                var response = await _automationManager.ReadTaskStatus(target.TaskNo, target.Controller, limit.Token)
                    .WaitAsync(limit.Token).ConfigureAwait(false);
                result.Add(target, ValidateTaskReply(target, response));
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                var reason = error is OperationCanceledException ? "상태 조회 시간 초과" : error.Message;
                throw new InvalidOperationException($"{target.Label} · {reason}", error);
            }
        }
        return result;
    }
}
