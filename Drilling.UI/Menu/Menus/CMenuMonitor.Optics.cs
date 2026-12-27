using System.Globalization;
using Drilling.Common.Interface;
using Drilling.UI.Popup;

namespace Drilling.UI.Menu.Menus;

public sealed partial class CMenuMonitor
{
    // A STOP refers to the confirmed operation even when the user is already editing the next one.
    private OpticTargets? _activeMotion;
    private Task? _stopTask;
    private CancellationTokenSource? _attMotion;
    private CancellationToken AttMotionToken => _attMotion?.Token ?? CancellationToken.None;
    private bool StopPending => _stopTask is not null;
    private const string BetCancelText = "BET 후속 요청을 취소합니다. 이미 보낸 이동 명령은 정지되지 않습니다.";

    private static bool IsAttenuatorSetting(EN_ATTENUATOR_COMMAND command) => command is
        EN_ATTENUATOR_COMMAND.SetHomeType or EN_ATTENUATOR_COMMAND.SetNegativeSoftwareLimit or
        EN_ATTENUATOR_COMMAND.SetPositiveSoftwareLimit or EN_ATTENUATOR_COMMAND.SetIGain or
        EN_ATTENUATOR_COMMAND.SetPGain or EN_ATTENUATOR_COMMAND.SetInterpolationFactor;

    private sealed record MotionRequest(string Description, EN_ATTENUATOR_COMMAND? Att = null,
        EN_BET_COMMAND? Bet = null, double First = 0, double Second = 0)
    {
        public bool Stop => Att == EN_ATTENUATOR_COMMAND.Stop;

        public Task<ST_DEVICE_COMMAND_RESULT> Send(CInterfaceManager devices, int n, CancellationToken attToken) =>
            Att is { } att ? devices.ExecuteAttenuatorCommand(n, att, First, attToken)
                : devices.ExecuteBETCommand(n, Bet!.Value, First, Second);
    }

    private static int BetStep(string? text)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var step) || step is < 0 or > 4500)
            throw new InvalidOperationException("BET 위치는 0~4500 사이의 정수로 입력하세요.");
        return step;
    }

    private async Task<MotionRequest> ReadMotionRequest(string key)
    {
        if (IsAttenuator)
        {
            var (command, value, name) = ReadAttenuatorCommand(key);
            if (name.Length == 0 || !double.IsFinite(value)) throw new InvalidOperationException("ATT 명령 또는 입력값을 확인하세요.");
            // Controller tuning is head-specific. Never copy a viewed head's limits or gains to the bank.
            if (IsAttenuatorSetting(command))
                throw new InvalidOperationException("Home Type, Limit, Gain, IF는 Head별 설정입니다. Multi를 해제하고 해당 Head에서 설정하세요.");
            var description = command is EN_ATTENUATOR_COMMAND.MoveAbs or EN_ATTENUATOR_COMMAND.MoveRel
                ? FormattableString.Invariant($"{name}  {value:F3}°") : name;
            return new(description, Att: command, First: value);
        }
        if (!IsBet) throw new InvalidOperationException("제어 화면을 확인하세요.");
        if (key.StartsWith("MOVETABLE", StringComparison.Ordinal) &&
            int.TryParse(key["MOVETABLE".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            var row = BetTableRows.SingleOrDefault(row => ReadBETInt(row.No, -1) == index)
                ?? throw new InvalidOperationException("BET Table 번호를 확인하세요.");
            var mag = BetStep(row.Mag);
            var div = BetStep(row.Div);
            var table = await _interfaceManager.LoadBETData();
            var saved = table.SingleOrDefault(item => item.Index == index);
            if (saved is null || saved.Magnification != mag || saved.Divergence != div)
                throw new InvalidOperationException($"BET Table {index}의 화면값과 저장값이 다릅니다. SAVE TABLE 후 다시 시도하세요.");
            // Same DIV -> MAG operation as MoveTable, with one frozen row for the whole selection.
            return new($"TABLE {index}  ·  DIV {div} → MAG {mag} step", Bet: EN_BET_COMMAND.MoveManual, First: mag, Second: div);
        }
        if (key is "SETMAG" or "MOVEMAG" or "SETDIV" or "MOVEDIV")
        {
            var mag = key is "SETMAG" or "MOVEMAG";
            var axis = mag ? "MAG" : "DIV";
            var value = BetStep(OperationFields.SingleOrDefault(row => row.Parameter == $"Target {axis} POS")?.Value);
            return new($"MOVE {axis}  {value} step", Bet: mag ? EN_BET_COMMAND.MoveMagnification : EN_BET_COMMAND.MoveDivergence,
                First: mag ? value : 0, Second: mag ? 0 : value);
        }
        return key switch
        {
            "HOME" => new("HOME", Bet: EN_BET_COMMAND.InitMotor),
            "RESETALARM" => new("RESET ALARM", Bet: EN_BET_COMMAND.ResetAlarm),
            _ => throw new InvalidOperationException("선택한 BET 명령은 일괄 실행할 수 없습니다.")
        };
    }

    private async Task ExecuteMotionBatch(string label, string key)
    {
        var tab = SelectedTab;
        var selection = new OpticTargets(this, tab, IsBet ? EN_EQP_MODULE.Bet : EN_EQP_MODULE.Attenuator, _headTargets.ToArray());
        if (selection.Numbers.Count == 0) throw new InvalidOperationException("명령을 보낼 Head를 선택하세요.");
        var request = await ReadMotionRequest(key);
        if (!selection.StillSelected) return;
        if (!request.Stop)
        {
            if (selection.Mixed) throw new InvalidOperationException("실장비와 SIM 헤드는 나누어 선택하세요.");
            var message = $"{request.Description}  ·  {selection.Numbers.Count}대\n{selection.Names}\n\n" +
                "번호순으로 요청합니다. 오류 시 다음 Head부터 중단하며, 이미 전송한 명령은 취소되지 않습니다.";
            if (!CRecipeConfirmDialog.ShowConfirmation($"{tab} · 선택 Head 제어", message, "실행") ||
                !selection.StillSelected) return;
        }
        SaveOperationFieldValues(tab);
        if (!request.Stop) BeginMotion(selection);
        ST_DEVICE_COMMAND_RESULT result;
        try
        {
            await selection.ReadSettings();
            result = await RunMotion(selection, request);
        }
        finally
        {
            await EndMotion();
        }
        _setStatusMessage($"{label} · {result.Message.Replace(Environment.NewLine, " / ")}");
        if (!result.IsSuccess && selection.Current)
            CRecipeConfirmDialog.ShowWarning($"{tab} · {label} 결과", result.Message);
        if (selection.Current) await RefreshLiveData();
    }

    private async Task<ST_DEVICE_COMMAND_RESULT> RunMotion(OpticTargets selection, MotionRequest request)
    {
        string? Check(int n) => StopPending && !request.Stop ? "후속 요청 취소" : selection.Validate(n);
        // Check all origins before any movement. The driver repeats limit checks under the per-head lock.
        if (request.Att is EN_ATTENUATOR_COMMAND.MoveAbs or EN_ATTENUATOR_COMMAND.MoveRel)
        {
            foreach (var n in selection.Numbers)
            {
                if (Check(n) is { } issue) return new(false, $"전체 미전송 · H{n + 1:00} {issue}");
                var preflight = request.Att == EN_ATTENUATOR_COMMAND.MoveAbs
                    ? _interfaceManager.ValidateAttenuatorAbsoluteMoveTarget(n, request.First)
                    : await _interfaceManager.CheckAttenuatorRelativeMoveAsync(n, request.First, CancellationToken.None);
                if (!preflight.IsSuccess) return new(false, $"전체 미전송 · H{n + 1:00} {preflight.Message}");
            }
        }

        async Task<ST_DEVICE_COMMAND_RESULT> Send(int n)
        {
            _setStatusMessage($"{request.Description} · H{n + 1:00} 요청 중");
            var result = await request.Send(_interfaceManager, n, AttMotionToken);
            if (result.IsSuccess && selection.DeviceIssue(n) is { } reason) return new(false, reason);
            return result;
        }

        return await CMonitorHeadBatch.RunAsync(selection.Numbers, request.Stop, Check, Send);
    }

    private void BeginMotion(OpticTargets selection)
    {
        if (IsAttenuator) _attMotion = new CancellationTokenSource();
        _activeMotion = selection;
        ExecuteOperationCommand.NotifyCanExecuteChanged();
    }

    private async Task EndMotion()
    {
        _activeMotion = null;
        ExecuteOperationCommand.NotifyCanExecuteChanged();
        if (_stopTask is not null) await _stopTask;
        _stopTask = null;
        _attMotion?.Dispose();
        _attMotion = null;
    }

    private async Task StopCurrentMotion()
    {
        if (_activeMotion is not { } selection || StopPending) return;
        // A BET exchange already sent cannot be stopped. Only cancel subsequent requests.
        if (IsBet)
        {
            _stopTask = Task.CompletedTask;
            ExecuteOperationCommand.NotifyCanExecuteChanged();
            _setStatusMessage(BetCancelText);
            return;
        }

        // Prevent ATT moves queued on the per-head lock or awaiting a target read from starting after ST.
        // Hold the batch open until all independent STOP requests have returned.
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _stopTask = stopped.Task;
        ExecuteOperationCommand.NotifyCanExecuteChanged();
        try
        {
            _attMotion?.Cancel();
            var result = await CMonitorHeadBatch.RunAsync(selection.Numbers, true,
                n => !_isManualMode() ? "MANUAL 모드 해제" : selection.DeviceIssue(n),
                n => _interfaceManager.ExecuteAttenuatorCommand(n, EN_ATTENUATOR_COMMAND.Stop));
            _setStatusMessage($"ATT STOP · {result.Message.Replace(Environment.NewLine, " / ")}");
            if (!result.IsSuccess) CRecipeConfirmDialog.ShowWarning("ATT STOP", result.Message);
        }
        catch (Exception ex) { _setStatusMessage($"ATT STOP · {ex.Message}"); }
        finally { stopped.TrySetResult(); }
    }
}
