using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.UI.Popup;

namespace Drilling.UI.Menu.Menus;

public sealed partial class CMenuMonitor
{
    // Polling and the parameter display still follow one head. Only checked targets receive commands.
    private readonly SortedSet<int> _laserTargets = [];
    private bool _multiLaser;
    public bool IsLaserCommandBusy { get; private set; }
    public bool CanEditLaserSelection => !IsLaserCommandBusy;
    internal Func<string?>? LaserBatchBlockReason { get; set; }
    public CButtonCommand ToggleLaserTargetsCommand { get; }
    public string LaserAllLabel => _laserTargets.Count == 0 ? "All" : "Clear";
    public string LaserTargetSummary => MultiLaser ? $"View H{_selectedLaserNumber + 1:00}   ·   선택 {_laserTargets.Count}대" : $"View   {SelectedLaserName}";
    public string LaserDisplayTitle => $"Laser Control / Command   ·   H{_selectedLaserNumber + 1:00} 상태";

    public bool MultiLaser
    {
        get => _multiLaser;
        set
        {
            if (IsLaserCommandBusy || _multiLaser == value) return;
            _multiLaser = value;
            _laserTargets.Clear();
            RefreshLaserSelection();
        }
    }

    private void ToggleLaserTargets()
    {
        if (!IsLaser || !MultiLaser || IsLaserCommandBusy) return;
        if (_laserTargets.Count != 0) _laserTargets.Clear();
        else
        {
            foreach (var row in HeadSelectRows.Where(r => r.IsEnabled && r.IsRegistered))
                _laserTargets.Add(row.Number);
        }
        RefreshLaserSelection();
        UpdatePollingContext(SelectedTab);
    }

    private void RefreshLaserSelection()
    {
        _lastLiveRefreshHash = null;
        if (IsLaser)
        {
            HeadSelectRows = CreateHeadSelectRows("LASER", _selectedLaserNumber, EN_EQP_MODULE.TalonLaser, "TALON");
            OnPropertyChanged(nameof(HeadSelectRows));
        }
        OnPropertyChanged(nameof(MultiLaser));
        OnPropertyChanged(nameof(LaserAllLabel));
        OnPropertyChanged(nameof(LaserTargetSummary));
        OnPropertyChanged(nameof(LaserDisplayTitle));
        OnPropertyChanged(nameof(CanEditLaserSelection));
        SelectHeadDeviceCommand.NotifyCanExecuteChanged();
        ExecuteOperationCommand.NotifyCanExecuteChanged();
        ToggleLaserTargetsCommand.NotifyCanExecuteChanged();
    }

    private static bool NeedsLaserPermit(string key) =>
        key is "LASERON" or "GATEON" or "SHUTTEROPEN" or "EXTGATEON" or "EXTGATEENABLE";

    private async Task ExecuteLaserBatch(string label, string key, int value)
    {
        const EN_EQP_MODULE module = EN_EQP_MODULE.TalonLaser;
        var targets = _laserTargets.ToArray();
        if (targets.Length == 0)
        {
            CRecipeConfirmDialog.ShowWarning("Laser", "명령을 보낼 Head를 선택하세요.");
            return;
        }
        var devices = targets.ToDictionary(n => n, n => _interfaceManager.GetInterfaceData(module, n));
        var simulation = targets.ToDictionary(n => n, n => _interfaceManager.IsSimul(module, n));
        bool shutdown = CMonitorLaserBatch.IsShutdown(key);
        if (!shutdown && simulation.Values.Distinct().Count() != 1)
        {
            CRecipeConfirmDialog.ShowWarning("Laser", "실장비와 SIM 헤드는 나누어 선택하세요.");
            return;
        }

        IReadOnlyList<ST_SYSTEM_PARAMETER> persisted = [];
        string? Validate(int number)
        {
            if (!_isManualMode()) return "MANUAL 모드 해제";
            // An alarm may switch screens. Only an already confirmed close/off request can continue there.
            if ((_monitorMenuActive || !shutdown) && (!_monitorMenuActive || !IsLaser ||
                NormalizeMonitorScreenTab(_selectedTabAccessor()) != "LASER" || !MultiLaser || !_laserTargets.SetEquals(targets)))
                return "화면 또는 선택 변경";
            if (LaserBatchBlockReason?.Invoke() is { } blocked) return blocked;
            if (NeedsLaserPermit(key))
            {
                try { _interfaceManager.ProtectWindow.RequireEmission(); }
                catch (InvalidOperationException ex) { return ex.Message; }
            }
            if (devices[number] is null || !ReferenceEquals(devices[number], _interfaceManager.GetInterfaceData(module, number)))
                return "장치 등록 정보 변경";
            if (!_interfaceManager.IsConnect(module, number) || simulation[number] != _interfaceManager.IsSimul(module, number))
                return "연결 또는 SIM 상태 변경";
            // The viewer's fallback to eight heads is not permission to write.
            var useKey = $"H{number + 1:00}_USE";
            bool Enabled(IReadOnlyList<ST_SYSTEM_PARAMETER> items) =>
                items.SingleOrDefault(p => p.Key.Equals(useKey, StringComparison.OrdinalIgnoreCase)) is { Use: true } use &&
                use.Value.Trim().ToUpperInvariant() is "1" or "ON" or "TRUE" or "YES";
            if (!Enabled(persisted) || !Enabled(_settingManager.LoadSection(EN_SETTING_TAB.Option)))
                return $"{useKey} 확인 필요";
            return null;
        }

        var names = string.Join(", ", targets.Select(n => $"H{n + 1:00}" + (simulation[n] ? " (SIM)" : " (실기)")));
        var message = $"{label}  ·  {targets.Length}대\n{names}\n\n{GetOperationConfirmationText(label, value)}\n" +
            (shutdown ? "응답이 없는 Head가 있어도 나머지 대상에 순서대로 요청합니다." :
                "번호순으로 실행합니다. 실패 시 이후 명령을 중지하며 앞서 적용한 값은 유지됩니다.");
        if (!CRecipeConfirmDialog.ShowConfirmation("Laser · 선택 Head 제어", message, "실행")) return;
        using var approval = NeedsLaserPermit(key)
            ? _interfaceManager.ProtectWindow.BeginManualEmission($"Monitor · {label} · {names}") : null;
        if (!_monitorMenuActive || !MultiLaser || !_laserTargets.SetEquals(targets))
        {
            _setStatusMessage("Laser · 화면 또는 선택 변경으로 전체 미전송");
            return;
        }

        async Task<ST_DEVICE_COMMAND_RESULT> Send(int number)
        {
            if (_monitorMenuActive) _setStatusMessage($"{label} · H{number + 1:00} 전송 및 확인 중");
            var sent = await ExecuteLaserOperation(label, number, value);
            if (!sent.IsSuccess) return sent;
            if (simulation[number] != _interfaceManager.IsSimul(module, number) ||
                !ReferenceEquals(devices[number], _interfaceManager.GetInterfaceData(module, number)))
                return new(false, "송신 후 장치 정보 변경");
            var status = await _interfaceManager.ReadTalonCommandFeedbackAsync(number, CMonitorLaserBatch.Query(key));
            if (simulation[number] != _interfaceManager.IsSimul(module, number) ||
                !ReferenceEquals(devices[number], _interfaceManager.GetInterfaceData(module, number)))
                return new(false, "확인 중 장치 정보 변경");
            return CMonitorLaserBatch.Matches(key, value, status)
                ? new(true, "응답 확인")
                : new(false, status.LastError == EN_TALON_ERROR.Ok ? "송신 후 요청값과 응답이 다릅니다." : status.StatusMessage);
        }

        persisted = await Task.Run(() => _settingManager.ReadPersistedSection(EN_SETTING_TAB.Option));
        var result = await CMonitorLaserBatch.RunAsync(targets, key, Validate, Send);
        _setStatusMessage($"{label} · {result.Message.Replace(Environment.NewLine, " / ")}");
        _refreshShellStatus();
        if (!result.IsSuccess) CRecipeConfirmDialog.ShowWarning($"Laser · {label} 결과", result.Message);
        if (_monitorMenuActive && IsLaser) await _refreshCurrentScreen();
    }
}
