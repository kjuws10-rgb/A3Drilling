using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.UI.Popup;

namespace Drilling.UI.Menu.Menus;

public sealed partial class CMenuMonitor
{
    // One tab is active at a time. The view head, the next selection and the approved
    // targets are independent. Only the last of these can issue device commands.
    private readonly SortedSet<int> _headTargets = [];
    private bool _multiHead;
    public bool IsOpticCommandBusy { get; private set; }
    internal Func<string?>? OpticBatchBlockReason { get; set; }
    public CButtonCommand ToggleHeadTargetsCommand { get; }
    private bool IsOpticTab => IsLaser || IsBet || IsAttenuator;

    public bool MultiHead
    {
        get => _multiHead;
        set
        {
            if (value == _multiHead || (value && !IsOpticTab)) return;
            _multiHead = value;
            _headTargets.Clear();
            RefreshHeadSelection();
        }
    }

    private IEnumerable<int> EligibleNumbers => HeadSelectRows
        .Where(row => row.IsEnabled && row.IsRegistered).Select(row => row.Number);
    public string HeadAllLabel => MultiHead && _headTargets.Count != 0 && _headTargets.SetEquals(EligibleNumbers)
        ? "Clear" : "All";
    public string HeadTargetSummary => MultiHead
        ? $"View H{GetSelectedHeadNumber(SelectedTab) + 1:00}   ·   선택 {_headTargets.Count}대"
        : $"View   {SelectedHeadDeviceName}";
    public string LaserDisplayTitle => $"Laser Control / Command   ·   H{_selectedLaserNumber + 1:00} 상태";

    private void ToggleHeadTargets()
    {
        if (!IsOpticTab) return;
        // All uses the displayed rows. Command validation separately checks live and stored settings.
        var clear = HeadAllLabel == "Clear";
        _multiHead = true;
        _headTargets.Clear();
        if (!clear) _headTargets.UnionWith(EligibleNumbers);
        RefreshHeadSelection();
    }

    private void RebuildHeadRows()
    {
        var tab = SelectedTab;
        HeadSelectRows = CreateHeadSelectRows(tab, GetSelectedHeadNumber(tab), GetHeadDeviceModule(tab), GetHeadDeviceNickPrefix(tab));
        OnPropertyChanged(nameof(HeadSelectRows));
    }

    private void RefreshHeadSelection()
    {
        _lastLiveRefreshHash = null;
        if (IsOpticTab) RebuildHeadRows();
        NotifySelection();
    }

    private void NotifySelection()
    {
        OnPropertyChanged(nameof(MultiHead));
        OnPropertyChanged(nameof(HeadAllLabel));
        OnPropertyChanged(nameof(HeadTargetSummary));
        OnPropertyChanged(nameof(LaserDisplayTitle));
        SelectHeadDeviceCommand.NotifyCanExecuteChanged();
        ExecuteOperationCommand.NotifyCanExecuteChanged();
    }

    private static bool ViewerOnly(string key) =>
        key is "REFRESH" or "READSETTINGS" or "READCONFIG" or "SAVETABLE";

    private bool CanExecuteMonitorOperation(object? parameter)
    {
        var key = NormalizeMonitorOperation(GetMonitorOperationLabel(parameter));
        if (IsOpticCommandBusy)
            return ((IsAttenuator && key == "STOP") || (IsBet && key == "CANCELQUEUE")) &&
                _activeMotion is not null && !StopPending;
        if (key == "CANCELQUEUE") return false;
        if (!IsOpticTab || !MultiHead || parameter is ST_PWM_DEVICE_ROW || ViewerOnly(key)) return true;
        return _headTargets.Count > 0;
    }

    private async void ExecuteMonitorOperation(object? parameter)
    {
        if (!CanExecuteMonitorOperation(parameter)) return;
        if (IsOpticCommandBusy)
        {
            await StopCurrentMotion();
            return;
        }

        bool optic = IsOpticTab && parameter is not ST_PWM_DEVICE_ROW;
        try
        {
            if (optic)
            {
                IsOpticCommandBusy = true;
                NotifySelection();
            }
            await ExecuteOperation(parameter);
        }
        catch (Exception exception)
        {
            _setStatusMessage($"Monitor operation failed. {exception.Message}");
            if (optic) CRecipeConfirmDialog.ShowWarning(SelectedTab, exception.Message);
        }
        finally
        {
            if (optic)
            {
                IsOpticCommandBusy = false;
                RefreshHeadSelection();
            }
        }
    }

    // Read registration and transport mode before confirmation. The persisted and
    // live USE flags must both allow a write, even if the viewer used fallback data.
    private sealed class OpticTargets(CMenuMonitor owner, string tab, EN_EQP_MODULE module, int[] numbers)
    {
        private readonly Dictionary<int, ST_INTERFACE_DATA?> _devices = numbers.ToDictionary(n => n,
            n => owner._interfaceManager.GetInterfaceData(module, n));
        private readonly Dictionary<int, bool> _simulation = numbers.ToDictionary(n => n,
            n => owner._interfaceManager.IsSimul(module, n));
        private IReadOnlyList<ST_SYSTEM_PARAMETER> _persisted = [];
        public IReadOnlyList<int> Numbers => numbers;
        public bool Mixed => _simulation.Values.Distinct().Count() > 1;
        public string Names => string.Join(", ", numbers.Select(n => $"H{n + 1:00}" + (_simulation[n] ? " (SIM)" : " (실기)")));
        public bool Current => owner._monitorMenuActive && owner.SelectedTab == tab &&
            NormalizeMonitorScreenTab(owner._selectedTabAccessor()) == tab;
        public bool StillSelected => Current && owner.MultiHead && owner._headTargets.SetEquals(numbers);
        public async Task ReadSettings() => _persisted = await Task.Run(() =>
            owner._settingManager.ReadPersistedSection(EN_SETTING_TAB.Option));
        public string? DeviceIssue(int n)
        {
            if (_devices[n] is null || !ReferenceEquals(_devices[n], owner._interfaceManager.GetInterfaceData(module, n)))
                return "장치 등록 정보 변경";
            if (!owner._interfaceManager.IsConnect(module, n) || _simulation[n] != owner._interfaceManager.IsSimul(module, n))
                return "연결 또는 SIM 상태 변경";
            return null;
        }
        public string? Validate(int n, bool closing = false)
        {
            if (!owner._isManualMode()) return "MANUAL 모드 해제";
            if (!Current && (!closing || owner._monitorMenuActive)) return "화면 변경";
            if (owner.OpticBatchBlockReason?.Invoke() is { } blocked) return blocked;
            if (DeviceIssue(n) is { } issue) return issue;
            var key = $"H{n + 1:00}_USE";
            bool Enabled(IReadOnlyList<ST_SYSTEM_PARAMETER> items) =>
                items.SingleOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) is { Use: true } use &&
                use.Value.Trim().ToUpperInvariant() is "1" or "ON" or "TRUE" or "YES";
            return Enabled(_persisted) && Enabled(owner._settingManager.LoadSection(EN_SETTING_TAB.Option))
                ? null : $"{key} 확인 필요";
        }
    }
}
