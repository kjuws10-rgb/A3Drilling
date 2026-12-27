using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.UI.Popup;

namespace Drilling.UI.Menu.Menus;

public sealed partial class CMenuMonitor
{
    private static bool NeedsLaserPermit(string key) =>
        key is "LASERON" or "GATEON" or "SHUTTEROPEN" or "EXTGATEON" or "EXTGATEENABLE";

    private async Task ExecuteLaserBatch(string label, string key, int value)
    {
        const EN_EQP_MODULE module = EN_EQP_MODULE.TalonLaser;
        var targets = _headTargets.ToArray();
        if (targets.Length == 0)
        {
            CRecipeConfirmDialog.ShowWarning("Laser", "명령을 보낼 Head를 선택하세요.");
            return;
        }
        var selection = new OpticTargets(this, SelectedTab, module, targets);
        bool shutdown = CMonitorLaserBatch.IsShutdown(key);
        if (!shutdown && selection.Mixed)
        {
            CRecipeConfirmDialog.ShowWarning("Laser", "실장비와 SIM 헤드는 나누어 선택하세요.");
            return;
        }

        string? Validate(int number)
        {
            if (selection.Validate(number, shutdown) is { } blocked) return blocked;
            if (NeedsLaserPermit(key))
            {
                try { _interfaceManager.ProtectWindow.RequireEmission(); }
                catch (InvalidOperationException ex) { return ex.Message; }
            }
            return null;
        }

        var names = selection.Names;
        var message = $"{label}  ·  {targets.Length}대\n{names}\n\n{GetOperationConfirmationText(label, value)}\n" +
            (shutdown ? "응답이 없는 Head가 있어도 나머지 대상에 순서대로 요청합니다." :
                "번호순으로 실행합니다. 실패 시 이후 명령을 중지하며 앞서 적용한 값은 유지됩니다.");
        if (!CRecipeConfirmDialog.ShowConfirmation("Laser · 선택 Head 제어", message, "실행")) return;
        using var approval = NeedsLaserPermit(key)
            ? _interfaceManager.ProtectWindow.BeginManualEmission($"Monitor · {label} · {names}") : null;
        if (!selection.StillSelected)
        {
            _setStatusMessage("Laser · 화면 또는 선택 변경으로 전체 미전송");
            return;
        }

        async Task<ST_DEVICE_COMMAND_RESULT> Send(int number)
        {
            if (_monitorMenuActive) _setStatusMessage($"{label} · H{number + 1:00} 전송 및 확인 중");
            var sent = await ExecuteLaserOperation(label, number, value);
            if (!sent.IsSuccess) return sent;
            if (selection.DeviceIssue(number) is not null)
                return new(false, "송신 후 장치 정보 변경");
            var status = await _interfaceManager.ReadTalonCommandFeedbackAsync(number, CMonitorLaserBatch.Query(key));
            if (selection.DeviceIssue(number) is not null)
                return new(false, "확인 중 장치 정보 변경");
            return CMonitorLaserBatch.Matches(key, value, status)
                ? new(true, "응답 확인")
                : new(false, status.LastError == EN_TALON_ERROR.Ok ? "송신 후 요청값과 응답이 다릅니다." : status.StatusMessage);
        }

        await selection.ReadSettings();
        var result = await CMonitorLaserBatch.RunAsync(targets, key, Validate, Send);
        _setStatusMessage($"{label} · {result.Message.Replace(Environment.NewLine, " / ")}");
        _refreshShellStatus();
        if (!result.IsSuccess) CRecipeConfirmDialog.ShowWarning($"Laser · {label} 결과", result.Message);
        if (_monitorMenuActive && IsLaser) await _refreshCurrentScreen();
    }
}
