namespace Drilling.UI
{
    using System.Windows;
    using System.Windows.Threading;
    using Drilling.Common.Alarm;
    using Drilling.Common.Automation;
    using Drilling.Common.Managers;
    using Drilling.Common.Review;
    using Drilling.Common.Station;
    using Drilling.UI.Menu;
    using Drilling.UI.Menu.Menus;
    using Drilling.UI.Popup;
    using System.Collections.ObjectModel;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using Drilling.Common.Interface;
    using Drilling.Common.Motion;
    using Drilling.Common.InterLock;
    using Drilling.Common.Product;
    using Drilling.Common.Recipe;
    using Drilling.Common.Correction;
    using Drilling.Common.Log;

    public sealed partial class CRootView : CBindingBase
    {
        public string SoftwareVersion => $"SW v{typeof(CRootView).Assembly.GetName().Version}";

#region 공유 상태·초기값
        private readonly Dispatcher _alarmDispatcher = Dispatcher.CurrentDispatcher;
        private readonly CAlarmNavigationTracker _alarmNavigation = new();
        private readonly HashSet<(int Code, DateTimeOffset Time)> _heavyOccurrences = [];
        private int _alarmRefreshQueued;
        private bool _isAlarmNavigation = false;
        private bool _isHeaderAlarmResetRunning;
        private bool _heavyRecoveryBlocked;
        private Task? _heavyAlarmRecoveryTask;
        private string _alarmRecoveryStatus = "";
        private CAlarmPopupDialog? _alarmPopup;
        private CButtonCommand? _headerAlarmResetCommand;
        private static readonly TimeSpan MainLiveStatusRefreshInterval = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan MainLiveStatusTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MonitorDefaultRefreshInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan MonitorShellStatusRefreshInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan PmLifeStatusRefreshInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan ErrorReportInterval = TimeSpan.FromSeconds(10);
        private const string SelectRecipeSettingKey = "SELECT_RECIPE";
        private const string DefaultRecipeId = "DRILL_A01";
        private const string ShiftOffsetXKey = "SHIFT_OFFSET_X";
        private const string ShiftOffsetYKey = "SHIFT_OFFSET_Y";
        private const string PmUnlockPasswordKey = "PM_UNLOCK_PASSWORD";
        private static readonly IReadOnlyList<EN_MENU> OperatorMenus = [EN_MENU.Main, EN_MENU.Manual, EN_MENU.Recipe, EN_MENU.Setting, EN_MENU.Correction, EN_MENU.Alarm, EN_MENU.Monitor, EN_MENU.Pm];
        private static bool IsAutoMenu(EN_MENU menu) => menu is EN_MENU.Main or EN_MENU.Alarm;
        private static readonly IReadOnlyList<EN_EQP_MODULE> HeaderModules = [
            EN_EQP_MODULE.Automation1, 
            EN_EQP_MODULE.Vision, 
            EN_EQP_MODULE.TalonLaser, 
            EN_EQP_MODULE.Attenuator, 
            EN_EQP_MODULE.Bet, 
            EN_EQP_MODULE.PowerMeter, 
            EN_EQP_MODULE.Motion, 
            EN_EQP_MODULE.PicoMotor, 
            EN_EQP_MODULE.Melsec
        ];
        private readonly CStationManager _stationManager;
        private readonly CManager _manager;
        private readonly CInterfaceManager _interfaceManager;
        private readonly CMotionManager _motionManager;
        private readonly CAlarmManager _alarmManager;
        private readonly CInterLockManager _interLockManager;
        private readonly CRecipeManager _recipeManager;
        private readonly CProductManager _productManager;
        private readonly CReviewManager _reviewManager;
        private readonly IReadOnlyDictionary<EN_MENU, CMenuBase> _menus;

        private readonly Dictionary<EN_MENU, CScreenViewModel> _screenCache = new();
        private readonly object _screenBuildSync = new();
        private readonly SemaphoreSlim _processPreparationGate = new(1, 1);
        private readonly CancellationTokenSource _initialProcessModelCts = new();
        private readonly Task _initialProcessModelTask;
        private CMenuItem _selectedMenu;
        private CMenuItem? _navigationSelectedMenu;
        private CScreenViewModel _currentScreen;
        private ST_SYSTEM_STATUS _systemStatus = CreateFallbackST_SYSTEM_STATUS();
        private IReadOnlyList<ST_INTERFACE_COMM_STATUS> _interfaceCommStatuses = [];
        private string _statusMessage = "Simulation mode ready.";
        private string _currentDateText = DateTime.Now.ToString("yyyy-MM-dd");
        private string _currentTimeText = DateTime.Now.ToString("HH:mm:ss");
        private int _selectedHeadNo = 1;
        private string _selectedManualSettingName = "CIRCLE_TEST.scan";
        private string _selectedRecipeId = "";
        private string _viewRecipeId = "";
        private string _selectedRecipeCategory = "ALL";
        private string _selectedSettingTab = "OPTION";
        private string _selectedSettingGroup = "ALL";
        private string _selectedMonitorTab = "PRODUCT";
        private string _shiftOffsetX = "0";
        private string _shiftOffsetY = "0";
        private bool _isShiftOffsetDialogOpen;
        private bool _isShiftOffsetRelative;
        private readonly CManualShiftOffsetState _manualShiftOffsets = new();
        private volatile EN_SYSTEM_MODE _operationMode = EN_SYSTEM_MODE.Manual;
        private EN_AUTO_CYCLE_STATE _autoCycleState = EN_AUTO_CYCLE_STATE.Ready;
        private bool _isAutoSequenceInitializing;
        private volatile bool _preparingAutoTasks;
        private CancellationTokenSource? _autoCycleCts;
        private TaskCompletionSource<bool>? _autoCycleCompletion;
        private EN_UI_THEME _currentTheme = EN_UI_THEME.Light;
        private bool _statusRefreshRunning;
        private int _screenRefreshRunning;
        private bool _screenRefreshPending;
        private TaskCompletionSource? _recipeRefreshCompletion;
        private bool RecipeOperationInProgress =>
            _menus.TryGetValue(EN_MENU.Recipe, out var recipe) && recipe is CMenuRecipe { IsRecipeOperationInProgress: true };
        private CancellationTokenSource _screenBuildCts = new();
        private bool _monitorLiveRefreshRunning;
        private bool _manualScannerStatusRefreshRunning;
        private bool _mainLiveRefreshRunning;
        private bool _mainLiveStatusErrorActive;
        private CancellationTokenSource? _mainLiveStatusRefreshCts;
        private long _lastMonitorScreenRefreshTimestamp;
        private long _lastRecipeOffsetRefreshTimestamp;
        private long _lastMonitorShellStatusRefreshTimestamp;
        private long _lastMainLiveStatusRefreshTimestamp;
        private long _lastPmLifeStatusRefreshTimestamp;
        private long _lastMainLiveStatusErrorReportTimestamp;
        private long _lastClockTickErrorReportTimestamp;
        private string _lastMainLiveStatusError = "";
        private string _lastClockTickError = "";
        private ST_PM_LOCK_STATUS _pmLockStatus = new(false, null);
        private ST_PM_HISTORY_ENTRY? _activePmSession;
        private bool _isPmUnlocking;
        private bool _isPmNavigationUnlockPromptOpen;
        private static readonly TimeSpan AutoCycleStopTimeout = TimeSpan.FromSeconds(10);
        private CProtectWindowRequestNotice? _protectWindowNotice;
        private CAutoFineReviewCoordinator? _autoFineReview;
        private CAlignDistortionCycle? _autoDistortion;
        private CMelsecStageSimulationDialog? _stageSimulationDialog;
        public event EventHandler? MelsecSimulatorVisibilityChanged;
        private Visibility? _lastSimulatorVisibility;
#endregion
#region 생성·초기화
        public CRootView(
            CManager manager, 
            CStationManager stationManager, 
            CInterfaceManager interfaceManager, 
            CMotionManager motionManager, 
            CAlarmManager alarmManager, 
            CInterLockManager interLockManager, 
            CManualScanFileBase manualScanFile, 
            CRecipeManager recipeManager, 
            CSettingManager settingManager, 
            CProductManager productManager, 
            CReviewManager reviewManager, 
            CAutomationScriptFileBase automationScriptFile
        ) : this(manager, stationManager, interfaceManager, motionManager, alarmManager, interLockManager,
            manualScanFile, recipeManager, settingManager, productManager, reviewManager, automationScriptFile, null)
        {
        }

        internal CRootView(
            CManager manager, CStationManager stationManager, CInterfaceManager interfaceManager,
            CMotionManager motionManager, CAlarmManager alarmManager, CInterLockManager interLockManager,
            CManualScanFileBase manualScanFile, CRecipeManager recipeManager, CSettingManager settingManager,
            CProductManager productManager, CReviewManager reviewManager, CAutomationScriptFileBase automationScriptFile,
            CStartupProgress? startup
        )
        {
            _manager = manager;
            _stationManager = stationManager;
            _interfaceManager = interfaceManager;
            _motionManager = motionManager;
            _alarmManager = alarmManager;
            _interLockManager = interLockManager;
            _recipeManager = recipeManager;
            _productManager = productManager;
            _reviewManager = reviewManager;
            _selectedRecipeId = NormalizeRecipeId(settingManager.GetValue(EN_SETTING_TAB.Option, SelectRecipeSettingKey, DefaultRecipeId));
            if (string.IsNullOrWhiteSpace(_selectedRecipeId))
            {
                _selectedRecipeId = DefaultRecipeId;
            }

            settingManager.BindDistortionRecipe(recipeManager, () => _selectedRecipeId);
            _viewRecipeId = _selectedRecipeId;
            CThemeManager.Apply(_currentTheme);
            global::Drilling.UI.Menu.Menus.CMenuItem BuildCMenuItem(global::Drilling.UI.Menu.Menus.EN_MENU menu)
            {
                return new CMenuItem(menu, GetMenuDisplayName(menu));
            }

            Menus = new ObservableCollection<CMenuItem>(OperatorMenus.Select(BuildCMenuItem));
            _selectedMenu = Menus[0];
            _navigationSelectedMenu = _selectedMenu;
            ApplyMenuAccessForOperationMode();
            HeaderStatusItems = new ObservableCollection<ST_HEADER_STATUS_ITEM>();
            HeaderContextStatusItems = new ObservableCollection<ST_HEADER_STATUS_ITEM>();
            HeaderCommunicationStatusItems = new ObservableCollection<ST_HEADER_STATUS_ITEM>();
            FooterStatusItems = new ObservableCollection<ST_HEADER_STATUS_ITEM>();
            _currentScreen = CreateLoadingScreen(EN_MENU.Main, "MAIN");
            async void StartCallback(object? arg0)
            {
                await StartCycle();
            }

            bool CanExecuteStartCommand(object? arg0)
            {
                return SelectedMenu.Menu == EN_MENU.Main && CanStartAutoCycle();
            }

            StartCommand = new CButtonCommand(StartCallback, CanExecuteStartCommand);
            async void StopCallback(object? arg0)
            {
                await StopCycle();
            }

            bool CanExecuteStopCommand(object? arg0)
            {
                return SelectedMenu.Menu == EN_MENU.Main && CanStopAutoCycle();
            }

            StopCommand = new CButtonCommand(StopCallback, CanExecuteStopCommand);
            async void SelectHeadCallback(object? parameter)
            {
                await SelectHead(parameter);
            }

            bool CanExecuteSelectHeadCommand(object? parameter)
            {
                return CanSelectHead && (parameter is null || CanSelectHeadParameter(parameter));
            }

            SelectHeadCommand = new CButtonCommand(SelectHeadCallback, CanExecuteSelectHeadCommand);
            async void ToggleThemeCallback(object? arg0)
            {
                await ToggleTheme();
            }

            ToggleThemeCommand = new CButtonCommand(ToggleThemeCallback);
            OpenMelsecStageSimulationCommand = new CButtonCommand(_ => OpenMelsecStageSimulation(), _ => !_pmLockStatus.IsLocked);
            async void ToggleOperationModeCallback(object? arg0)
            {
                await ToggleOperationMode();
            }

            bool CanExecuteToggleOperationModeCommand(object? arg0)
            {
                return !_pmLockStatus.IsLocked && !_preparingAutoTasks && _autoCycleState == EN_AUTO_CYCLE_STATE.Ready && !_isAutoSequenceInitializing;
            }

            ToggleOperationModeCommand = new CButtonCommand(ToggleOperationModeCallback, CanExecuteToggleOperationModeCommand);
            async void InitializeAutoSequenceCallback(object? arg0)
            {
                await InitializeAutoSequence();
            }

            bool CanExecuteInitializeAutoSequenceCommand(object? arg0)
            {
                return _operationMode == EN_SYSTEM_MODE.Auto
                    && _autoCycleState == EN_AUTO_CYCLE_STATE.Ready
                    && !_isAutoSequenceInitializing;
            }

            InitializeAutoSequenceCommand = new CButtonCommand(InitializeAutoSequenceCallback, CanExecuteInitializeAutoSequenceCommand);
            _systemStatus = _systemStatus with
            {
                OperationMode = _operationMode
            };
            OnPropertyChanged(nameof(IsManualShiftOffsetVisible));
            RefreshShellStatusItems();
            _menus = CreateMenus(stationManager, interfaceManager, motionManager, alarmManager, interLockManager, manualScanFile, recipeManager, settingManager, productManager, reviewManager, automationScriptFile);
            _menus[_selectedMenu.Menu].OnActivated();
            _alarmManager.CurrentChanged += OnCurrentAlarmsChanged;
            OnCurrentAlarmsChanged();
            StartClock();
            startup?.Complete(EN_STARTUP_STAGE.Menus);
            _initialProcessModelTask = InitializeProcessModel(_initialProcessModelCts.Token, startup);
        }
#endregion

#region 기본 처리
        private enum EN_AUTO_CYCLE_STATE
        {
            Ready,
            Preparing,
            Running,
            Stopping
        }

        public void StopAutomationStatusAcquisition()
        {
            try
            {
                StopDisplayAndManualRequests();
            }
            finally
            {
                try
                {
                    // Stage의 기존 5초 중지/출력 해제 기회를 보장한 후 감시 종료를 기다린다.
                    _manager.StopBackgroundMonitoring().WaitAsync(TimeSpan.FromSeconds(6)).GetAwaiter().GetResult();
                }
                catch (Exception error)
                {
                    CProgramOpenLog.Write("EXIT_MONITOR_STOP_FAILED", error);
                }
                finally
                {
                    // W8111 OFF와 Stage 출력 정리 시도 후에만 통신을 닫는다.
                    var plc = _interfaceManager.Melsec;
                    plc.Dispose();
                    if (plc.IsRunning)
                        CProgramOpenLog.Write("MELSEC_EXIT_PENDING", "Driver call still pending. Channel close deferred to MELSEC_CONTROL.");
                }
            }
        }

        private void StopDisplayAndManualRequests()
        {
            _signalTimer?.Stop();
            _signalTimer = null;
            lock (_screenBuildSync)
            {
                _screenBuildCts.Cancel();
            }
            if (_menus.TryGetValue(EN_MENU.Monitor, out var menu) && menu is CMenuMonitor monitor)
                monitor.SetPollingActive(false);
            if (_menus.TryGetValue(EN_MENU.Manual, out var manualMenu) && manualMenu is CMenuManual manual)
            {
                manual.OnDeactivated();
                manual.FinishManualAlignOnExit();
            }
            _protectWindowNotice?.Dispose();
            _stageSimulationDialog?.Close();
            _alarmPopup?.Close();
            _alarmManager.CurrentChanged -= OnCurrentAlarmsChanged;
        }

        public ObservableCollection<CMenuItem> Menus { get; }
        public ObservableCollection<ST_HEADER_STATUS_ITEM> HeaderStatusItems { get; }
        public ObservableCollection<ST_HEADER_STATUS_ITEM> HeaderContextStatusItems { get; }
        public ObservableCollection<ST_HEADER_STATUS_ITEM> HeaderCommunicationStatusItems { get; }
        public ObservableCollection<ST_HEADER_STATUS_ITEM> FooterStatusItems { get; }

        public CMenuItem SelectedMenu
        {
            get
            {
                return _selectedMenu;
            }

            set
            {
                if (value is not null && IsControllerNavigationLocked(value.Menu))
                {
                    StatusMessage = "ALL HOME 또는 ALL ENABLE 진행 중입니다. 완료 후 메뉴를 이동해 주세요.";
                    OnPropertyChanged(nameof(SelectedMenu));
                    return;
                }

                // A queued command can still reach the setter while the modal progress window is open.
                if (value is not null && value.Menu != _selectedMenu.Menu && RecipeOperationInProgress)
                {
                    OnPropertyChanged(nameof(SelectedMenu));
                    return;
                }

                // Reject delayed navigation before opening a PM or review dialog.
                if (value is not null && _operationMode == EN_SYSTEM_MODE.Auto && !IsAutoMenu(value.Menu))
                {
                    OnPropertyChanged(nameof(SelectedMenu));
                    return;
                }

                if (_pmLockStatus.IsLocked && value is not null && value.Menu != EN_MENU.Pm)
                {
                    RequestPmUnlockForNavigation(value);
                    return;
                }

                if (value is not null
                    && value.Menu == EN_MENU.Pm
                    && _selectedMenu.Menu != EN_MENU.Pm
                    && !_pmLockStatus.IsLocked
                    && !TryEnterPmLock())
                {
                    OnPropertyChanged(nameof(SelectedMenu));
                    return;
                }

                if (!_isAlarmNavigation && value is not null && IsOperationNavigationLocked(value.Menu))
                {
                    var optic = _selectedMenu.Menu == EN_MENU.Monitor && OpticCommandBusy;
                    StatusMessage = optic ? "광학 장치 명령 결과를 확인한 후 이동해 주세요." : "Review is running. Stop the current Review before changing the menu.";
                    OnPropertyChanged(nameof(SelectedMenu));
                    if (optic) CRecipeConfirmDialog.ShowWarning("Monitor", StatusMessage);
                    else CRecipeConfirmDialog.ShowWarning("검사 진행 중", "검사를 중지한 후 이동해 주세요.");
                    return;
                }

                if (value is null || !CanAccessMenu(value.Menu))
                {
                    if (value is not null)
                    {
                        StatusMessage = $"{value.Name} menu is available in MANUAL mode only.";
                        CRecipeConfirmDialog.ShowWarning("메뉴 진입 불가", "Manual Mode에서만 진입 가능합니다.");
                    }

                    OnPropertyChanged(nameof(SelectedMenu));
                    return;
                }

                var previousMenu = _selectedMenu.Menu;
                if (!SetProperty(ref _selectedMenu, value))
                {
                    return;
                }
                SyncNavigationMenuSelection();
                RestartScreenBuild();
                ShowCachedScreenOrLoading(value);

                CUiLogService.WriteClick("CRootView", "MENU_SELECT", value.Name, $"{previousMenu} -> {value.Menu}");
                if (previousMenu == EN_MENU.Main && value.Menu != EN_MENU.Main)
                {
                    CancelMainLiveStatusRefresh();
                    QueueMainScannerStatusPollingStop();
                }

                if (previousMenu == EN_MENU.Manual && value.Menu != EN_MENU.Manual)
                {
                    QueueManualScannerStatusPollingStop();
                }

                if (_menus.TryGetValue(previousMenu, out var previousMenuViewModel))
                {
                    previousMenuViewModel.OnDeactivated();
                }

                if (_menus.TryGetValue(value.Menu, out var selectedMenuViewModel))
                {
                    selectedMenuViewModel.OnActivated();
                }

                ResetMenuStateOnOpen(previousMenu, value.Menu);
                if (_menus.TryGetValue(EN_MENU.Monitor, out var monitorMenu) && monitorMenu is CMenuMonitor monitor)
                {
                    monitor.SetPollingActive(value.Menu == EN_MENU.Monitor);
                }

                StartCommand.NotifyCanExecuteChanged();
                StopCommand.NotifyCanExecuteChanged();
                SelectHeadCommand.NotifyCanExecuteChanged();
                ApplyMenuAccessForOperationMode();
                RefreshShellStatusItems();
                _ = RefreshCurrentScreen();
            }
        }

        public bool IsAutoNavigation { get; private set; }
        public event EventHandler? IsAutoNavigationChanged;

        public CMenuItem? NavigationSelectedMenu
        {
            get
            {
                return _navigationSelectedMenu;
            }

            set
            {
                if (value is null || !SetProperty(ref _navigationSelectedMenu, value))
                    return;

                SelectedMenu = value;
                if (!ReferenceEquals(_navigationSelectedMenu, _selectedMenu))
                    QueueNavigationMenuSelectionSync();
            }
        }

        public CScreenViewModel CurrentScreen
        {
            get
            {
                return _currentScreen;
            }

            private set
            {
                // A Recipe or Setting loading callback may finish after AUTO selected MAIN.
                if (_operationMode == EN_SYSTEM_MODE.Auto && (value.Menu != SelectedMenu.Menu || !IsAutoMenu(value.Menu)))
                    return;
                SetProperty(ref _currentScreen, value);
            }
        }

        public string StatusMessage
        {
            get
            {
                return _statusMessage;
            }

            private set
            {
                SetProperty(ref _statusMessage, value);
            }
        }

        public string CurrentDateText
        {
            get
            {
                return _currentDateText;
            }

            private set
            {
                SetProperty(ref _currentDateText, value);
            }
        }

        public string CurrentTimeText
        {
            get
            {
                return _currentTimeText;
            }

            private set
            {
                SetProperty(ref _currentTimeText, value);
            }
        }

        public string CurrentUserText
        {
            get
            {
                return _interfaceManager.IsSimulation && _motionManager.IsSimulation ? "Engineer / Simulation" : "Engineer / Live";
            }
        }

        public string ThemeToggleText
        {
            get
            {
                return _currentTheme == EN_UI_THEME.Light ? "LIGHT MODE" : "DARK MODE";
            }
        }

        public string ThemeModeText
        {
            get
            {
                return _currentTheme == EN_UI_THEME.Light ? "Light Theme" : "Dark Theme";
            }
        }

        public CButtonCommand StartCommand { get; }
        public CButtonCommand StopCommand { get; }
        public CButtonCommand SelectHeadCommand { get; }
        public CButtonCommand ToggleThemeCommand { get; }
        public CButtonCommand ToggleOperationModeCommand { get; }
        public CButtonCommand InitializeAutoSequenceCommand { get; }

        public string ShiftOffsetX
        {
            get
            {
                return _shiftOffsetX;
            }

            set
            {
                if (!CanEditManualShiftOffset) return;
                SetProperty(ref _shiftOffsetX, NormalizeShiftOffsetText(value));
                NotifyManualShiftOffset();
            }
        }

        public string ShiftOffsetY
        {
            get
            {
                return _shiftOffsetY;
            }

            set
            {
                if (!CanEditManualShiftOffset) return;
                SetProperty(ref _shiftOffsetY, NormalizeShiftOffsetText(value));
                NotifyManualShiftOffset();
            }
        }

        public string ShiftOffsetModeText => _isShiftOffsetRelative ? "REL" : "ABS";
        public string ShiftOffsetNextText
        {
            get
            {
                try
                {
                    var next = PreviewManualShiftOffset(_selectedRecipeId, _isShiftOffsetRelative, ReadShiftOffsetValue(ShiftOffsetX), ReadShiftOffsetValue(ShiftOffsetY));
                    return $"다음 적용값  X {next.TotalX:+0.######;-0.######;0} / Y {next.TotalY:+0.######;-0.######;0} mm";
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or OverflowException)
                { return "다음 적용값을 확인해 주세요."; }
            }
        }
        public bool CanEditManualShiftOffset => !_manualShiftOffsets.IsPending && _autoCycleState == EN_AUTO_CYCLE_STATE.Ready
            && _stationManager.ManualMofStatus is { IsRunning: false, RequiresStop: false };

        private void NotifyManualShiftOffset()
        {
            OnPropertyChanged(nameof(ShiftOffsetModeText));
            OnPropertyChanged(nameof(ShiftOffsetNextText));
            // The map follows the next request, even if the completed run ended with a late warning.
            if (!_isShiftOffsetDialogOpen && !_manualShiftOffsets.IsPending && CurrentScreen.Manual is { } manual)
                manual.MofPreview.SetShiftOffset(ReadShiftOffset());
            OnPropertyChanged(nameof(CanEditManualShiftOffset));
            StartCommand?.NotifyCanExecuteChanged();
        }

        public bool IsManualShiftOffsetVisible
        {
            get
            {
                return _operationMode == EN_SYSTEM_MODE.Manual;
            }
        }

        private bool CanSelectHead
        {
            get
            {
                return SelectedMenu.Menu is EN_MENU.Main or EN_MENU.Manual;
            }
        }

        private bool IsSimulationEnvironment
        {
            get
            {
                return _interfaceManager.IsSimulation && _motionManager.IsSimulation;
            }
        }

        private bool OpticCommandBusy => _menus.TryGetValue(EN_MENU.Monitor, out var menu)
            && menu is CMenuMonitor { IsOpticCommandBusy: true };

        private bool CanStartAutoCycle()
        {
            return !OpticCommandBusy && !_preparingAutoTasks && !_isAutoSequenceInitializing && !_isShiftOffsetDialogOpen && !_manualShiftOffsets.IsPending && _autoCycleState == EN_AUTO_CYCLE_STATE.Ready && IsManualStartEligible();
        }

        private bool CanStopAutoCycle()
        {
            return !_isAutoSequenceInitializing
                && (_autoCycleState is EN_AUTO_CYCLE_STATE.Preparing or EN_AUTO_CYCLE_STATE.Running
                    || _operationMode == EN_SYSTEM_MODE.Auto && (_stationManager.StageRequests.IsRunning || _stationManager.StageRequests.NeedsCleanup));
        }

        private bool IsManualStartEligible()
        {
            return _operationMode == EN_SYSTEM_MODE.Manual;
        }

        private Task RefreshRecipeScreen()
        {
            // SELECT/SAVE must wait for the queued rebuild as well as any build already in flight.
            if (!RecipeOperationInProgress || Volatile.Read(ref _screenRefreshRunning) == 0)
                return RefreshCurrentScreen();

            _screenRefreshPending = true;
            return (_recipeRefreshCompletion ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        private async Task RefreshCurrentScreen()
        {
            if (Interlocked.Exchange(ref _screenRefreshRunning, 1) != 0)
            {
                _screenRefreshPending = true;
                return;
            }

            var targetMenu = SelectedMenu;
            try
            {
                do
                {
                    targetMenu = SelectedMenu;
                    _screenRefreshPending = false;
                    var buildToken = GetScreenBuildToken();
                    if (!_menus.TryGetValue(targetMenu.Menu, out var menu))
                    {
                        if (SelectedMenu.Menu == targetMenu.Menu)
                        {
                            CurrentScreen = CreateLoadingScreen(targetMenu.Menu, targetMenu.Name);
                        }

                        continue;
                    }

                    try
                    {
                        // 메뉴 선택 표시와 캐시 화면을 먼저 렌더링한 뒤 최신 모델을 만든다.
                        await Dispatcher.Yield(DispatcherPriority.Render);
                        buildToken.ThrowIfCancellationRequested();
                        var screen = await menu.Build(buildToken);
                        buildToken.ThrowIfCancellationRequested();
                        if (SelectedMenu.Menu != targetMenu.Menu)
                        {
                            _screenRefreshPending = true;
                            continue;
                        }

                        _screenCache[targetMenu.Menu] = screen;
                        CurrentScreen = screen;
                        if (targetMenu.Menu == EN_MENU.Manual)
                        {
                            SyncSelectedManualSettingFromScreen();
                        }

                        if (targetMenu.Menu == EN_MENU.Setting)
                        {
                            SyncSelectedSettingSelectionFromScreen();
                        }

                        ApplySystemStatusSnapshot(await GetSystemStatusSnapshot(buildToken), refreshOperationModeAccess: false);
                        if (targetMenu.Menu == EN_MENU.Pm)
                        {
                            StatusMessage = "PM lock entered. Operation commands are blocked.";
                        }
                    }
                    catch (OperationCanceledException) when (buildToken.IsCancellationRequested || targetMenu.Menu == EN_MENU.Recipe)
                    {
                        // Recipe preview may discard an obsolete model/offset read without cancelling
                        // the outer menu token. Rebuild the latest selection in the existing pending loop.
                        // 메뉴 전환으로 취소된 경우 새 메뉴 Build를 같은 루프에서 우선 처리한다.
                        _screenRefreshPending = !GetScreenBuildToken().IsCancellationRequested;
                    }
                }
                while (_screenRefreshPending);
            }
            catch (Exception error)
            {
                _recipeRefreshCompletion?.TrySetException(error);
                throw;
            }
            finally
            {
                Interlocked.Exchange(ref _screenRefreshRunning, 0);
                _recipeRefreshCompletion?.TrySetResult();
                _recipeRefreshCompletion = null;
                if (_screenRefreshPending)
                {
                    _ = RefreshCurrentScreen();
                }
            }
        }

        private void ShowCachedScreenOrLoading(CMenuItem menu)
        {
            CurrentScreen = _screenCache.TryGetValue(menu.Menu, out var cached)
                ? cached
                : menu.Menu == EN_MENU.Correction && _menus[menu.Menu] is CMenuCorrection { IsReviewCorrectionTab: true, SelectedReviewTabIndex: 2 }
                ? new CScreenViewModel(menu.Menu, menu.Name, "검사 데이터 불러오는 중...", [], [])
                : CreateLoadingScreen(menu.Menu, menu.Name);
        }

        private void RestartScreenBuild()
        {
            CancellationTokenSource previous;
            lock (_screenBuildSync)
            {
                previous = _screenBuildCts;
                _screenBuildCts = new CancellationTokenSource();
            }

            previous.Cancel();
            previous.Dispose();
        }

        private CancellationToken GetScreenBuildToken()
        {
            lock (_screenBuildSync)
            {
                return _screenBuildCts.Token;
            }
        }

        private void ResetMenuStateOnOpen(EN_MENU previousMenu, EN_MENU selectedMenu)
        {
            if (selectedMenu == EN_MENU.Manual && previousMenu != EN_MENU.Manual)
            {
                ResetSelectedManualHead();
            }

            if (selectedMenu == EN_MENU.Correction && previousMenu != EN_MENU.Correction
                && _menus.TryGetValue(EN_MENU.Correction, out var correction)
                && correction is CMenuCorrection correctionMenu)
                correctionMenu.Review?.ResetForMenuOpen();
        }

        private void ResetSelectedManualHead()
        {
            try
            {
                var settings = _manager.Setting().LoadSection(EN_SETTING_TAB.Option, CancellationToken.None);
                var enabledHeadNos = CScannerStatusSnapshotReader.BuildEnabledHeadNumbers(settings, 8);
                if (enabledHeadNos.Count > 0)
                {
                    _selectedHeadNo = enabledHeadNos[0];
                    return;
                }
            }
            catch (Exception exception)when (exception is InvalidDataException or IOException)
            {
            }

            _selectedHeadNo = Math.Clamp(_selectedHeadNo, 1, 8);
        }

        private async Task ToggleTheme()
        {
            _currentTheme = CThemeManager.Toggle();
            OnPropertyChanged(nameof(ThemeToggleText));
            OnPropertyChanged(nameof(ThemeModeText));
            RefreshShellStatusItems();
            await RefreshCurrentScreen();
            StatusMessage = $"{ThemeModeText} applied.";
        }

        private static bool ConfirmAutoTaskClear(string tasks, Func<string, string, bool>? confirm)
        {
            const string title = "AUTO 전환 · Task Clear";
            var message = $"다음 Task가 Idle 상태가 아닙니다.\n\n{tasks}\n\n" +
                "목록의 모든 Task에 STOP을 보냅니다. 실행 중인 작업과 외부 프로그램도 중단되며, 대기 중인 Queue 명령은 취소됩니다.\n" +
                "모두 Idle 상태가 되면 Auto 모드로 전환하시겠습니까?";
            return confirm?.Invoke(title, message)
                ?? CRecipeConfirmDialog.ShowConfirmation(title, message, "전체 Clear 후 Auto 전환", useDangerStyle: false);
        }

        private async Task ToggleOperationMode(Func<string, string, bool>? confirm = null, Action<string, string>? warn = null)
        {
            var ptw = _manager.Interface().ProtectWindow;
            if (_preparingAutoTasks || OpticCommandBusy || ptw.Confirming || ptw.IsCounting) return;
            var customConfirm = confirm;
            confirm ??= (title, message) => CRecipeConfirmDialog.ShowConfirmation(title, message);
            warn ??= (title, message) => CRecipeConfirmDialog.ShowWarning(title, message);
            if (_autoCycleState != EN_AUTO_CYCLE_STATE.Ready)
            {
                StatusMessage = "MODE cannot be changed while process is preparing, running, or stopping.";
                return;
            }

            var previousMode = _operationMode;
            var nextMode = previousMode == EN_SYSTEM_MODE.Auto ? EN_SYSTEM_MODE.Manual : EN_SYSTEM_MODE.Auto;
            var nextModeText = OperationModeValue(nextMode);
            var modeQuestion = $"{nextModeText} Mode로 전환하시겠습니까?";
            if (nextMode == EN_SYSTEM_MODE.Auto)
            {
                if (!await CheckAutoModeInterlocks(warn)) return;
            }
            else if (!confirm("MODE 변경", modeQuestion))
                return;
            if (_preparingAutoTasks || OpticCommandBusy || _autoCycleState != EN_AUTO_CYCLE_STATE.Ready || _operationMode != previousMode)
                return;
            try
            {
                if (nextMode == EN_SYSTEM_MODE.Auto)
                {
                    _preparingAutoTasks = true;
                    ToggleOperationModeCommand.NotifyCanExecuteChanged();
                    StartCommand.NotifyCanExecuteChanged();
                    await WaitForInitialProcessModelPreparation(CancellationToken.None);
                    if (_pmLockStatus.IsLocked || _operationMode != previousMode || _autoCycleState != EN_AUTO_CYCLE_STATE.Ready)
                        return;
                    try
                    {
                        long? approvedAbsence = null;
                        bool approvedSimulatedTalon = false;
                        bool ApprovePtw()
                        {
                            var signal = _manager.Interface().Melsec.GetPtwSnapshot().Exist;
                            var status = ptw.Read();
                            if (!status.CanEnterAuto) throw new InvalidOperationException(status.EmissionBlockReason);
                            if (!status.NeedsConfirmation) return true;
                            if (signal.Value != 0) throw new InvalidOperationException("WF140 변경 · 다시 확인해 주세요.");
                            var simulatedTalon = CInterLockManager.IsTalonSimulationBank(_manager.Interface());
                            if (approvedAbsence == signal.Zero && approvedSimulatedTalon == simulatedTalon) return true;
                            const string title = "AUTO 전환 · 보호윈도우 없음";
                            var question = "보호윈도우가 없습니다 (WF140 = 0).\n수동 출사 예외는 AUTO에 적용되지 않습니다.\n"
                                + (simulatedTalon ? "TALON 8대 SIM · 실제 레이저 차단 상태를 별도로 확인해 주세요.\n" : "")
                                + (status.AutoDryRun ? "MOF Laser OFF · 무출사 동작만 가능합니다." : "Laser ON 및 출사 가공이 차단됩니다.")
                                + "\n\nAUTO 모드로 전환하시겠습니까?";
                            var result = customConfirm?.Invoke(title, question)
                                ?? CRecipeConfirmDialog.ConfirmProtectWindow(title, question, "AUTO 전환");
                            QueueStationStateLog("PROTECT_WINDOW", result ? "AUTO_APPROVED" : "AUTO_DENIED", question);
                            if (!result) return false;
                            approvedAbsence = signal.Zero;
                            approvedSimulatedTalon = simulatedTalon;
                            return true;
                        }
                        async Task<bool> ConfirmAuto(string tasks)
                        {
                            if (!ApprovePtw()) return false;
                            var accepted = tasks.Length == 0
                                ? approvedAbsence.HasValue || confirm("MODE 변경", modeQuestion)
                                : ConfirmAutoTaskClear(tasks, customConfirm);
                            return accepted && !_pmLockStatus.IsLocked && _operationMode == previousMode &&
                                _autoCycleState == EN_AUTO_CYCLE_STATE.Ready && await CheckAutoModeInterlocks(warn);
                        }
                        if (!await _stationManager.PrepareAutoTasks(ConfirmAuto)) return;

                        // Only MANUAL -> AUTO. Never issue a Home or reuse evidence from before task cleanup.
                        var settings = _manager.Setting().LoadSection(EN_SETTING_TAB.Option);
                        var home = new CScannerAutoHome(settings, _manager.Automation());
                        await home.WaitForFreshStatus();
                        if (_pmLockStatus.IsLocked || !await CheckAutoModeInterlocks(warn))
                            return;
                        var currentPtw = ptw.Read();
                        if (!currentPtw.CanEnterAuto || ptw.IsCounting || (currentPtw.NeedsConfirmation &&
                            (approvedAbsence != _manager.Interface().Melsec.GetPtwSnapshot().Exist.Zero ||
                             approvedSimulatedTalon != CInterLockManager.IsTalonSimulationBank(_manager.Interface()))))
                            throw new InvalidOperationException(currentPtw.EmissionBlockReason + " · 상태가 변경되었습니다. 다시 확인해 주세요.");
                        if (currentPtw.Absent) ptw.RequireSourcesClosed();
                        home.RequireReady(_manager.Setting().LoadSection(EN_SETTING_TAB.Option));
                    }
                    catch (Exception error)
                    {
                        StatusMessage = $"AUTO 전환 불가 · {error.Message}";
                        warn("AUTO 전환 불가", error.Message);
                        return;
                    }
                    // A mode change, PM lock or alarm can occur while awaiting the final status read.
                    if (_pmLockStatus.IsLocked || OpticCommandBusy || _operationMode != previousMode || _autoCycleState != EN_AUTO_CYCLE_STATE.Ready ||
                        _isAutoSequenceInitializing || !CheckHeavyAlarmForOperation("AUTO"))
                        return;
                    if (_menus.TryGetValue(EN_MENU.Monitor, out var monitorMenu) && monitorMenu is CMenuMonitor monitor)
                        monitor.CancelMelsecRefresh();
                    _stationManager.StartStageRequests(CreateStageProcessRequest, CreateAutoReviewActions(), CreateAutoPowerActions(), CreateAutoDistortionActions());
                }
                else if (!await _stationManager.StageRequests.StopAsync())
                {
                    StatusMessage = "Previous Stage operation is still stopping. MODE change is blocked.";
                    warn("MODE 변경 불가", "Stage 동작의 정지 확인을 기다리고 있습니다.");
                    return;
                }
            }
            catch (Exception exception)
            {
                StatusMessage = $"Stage sequence mode change failed: {exception.Message}";
                warn("MODE 변경 불가", "Stage 시퀀스를 준비할 수 없습니다.");
                return;
            }
            finally
            {
                _preparingAutoTasks = false;
                ToggleOperationModeCommand.NotifyCanExecuteChanged();
                StartCommand.NotifyCanExecuteChanged();
            }

            ApplyOperationMode(nextMode);
            await RefreshCurrentScreen();
        }

        private void ApplyOperationMode(EN_SYSTEM_MODE nextMode)
        {
            _operationMode = nextMode;
            RefreshOperationModeAccess();
            StopCommand.NotifyCanExecuteChanged();
            _systemStatus = _systemStatus with
            {
                OperationMode = _operationMode
            };
            OnPropertyChanged(nameof(IsManualShiftOffsetVisible));
            RefreshShellStatusItems();
            StatusMessage = _operationMode == EN_SYSTEM_MODE.Auto ? "AUTO mode selected. Waiting for Stage PC request." : "MANUAL mode selected. Main START is enabled.";
            if (nextMode == EN_SYSTEM_MODE.Manual)
                FinishOpticAuto();
        }

        private void FinishOpticAuto()
        {
            // AUTO 종료 상태는 정리하되 W400A 이탈은 상태 표시로만 안내한다.
            if (_stationManager.StageRequests.LeaveOpticAuto())
                StatusMessage = "OPTIC W400A Run Able 이상으로 AUTO 해제 · MANUAL";
        }

        private async Task InitializeAutoSequence()
        {
            if (_operationMode != EN_SYSTEM_MODE.Auto || _autoCycleState != EN_AUTO_CYCLE_STATE.Ready || _isAutoSequenceInitializing)
                return;

            const string message = "현재 진행 중인 AUTO 동작을 중지하고\n"
                + "Process PC Handshake 및 Action 상태를 모두 초기화합니다.\n\n"
                + "AUTO Mode는 그대로 유지됩니다.\n\n"
                + "상대쪽 Stage Handshake가 ON 상태인 경우,\n"
                + "초기화 완료 후 새 요청으로 인식되어 AUTO 시퀀스가 자동으로 시작될 수 있습니다.\n\n"
                + "초기화하시겠습니까?";
            if (!CRecipeConfirmDialog.ShowConfirmation("AUTO SEQUENCE INIT", message, "INIT"))
                return;

            // 확인창이 열린 동안 MODE나 실행 상태가 바뀌었으면 초기화 요청을 폐기한다.
            if (_operationMode != EN_SYSTEM_MODE.Auto || _autoCycleState != EN_AUTO_CYCLE_STATE.Ready || _isAutoSequenceInitializing)
                return;

            _isAutoSequenceInitializing = true;
            NotifyOperationCommandStates();
            StatusMessage = "AUTO sequence initialization in progress. Stopping operation and resetting Handshake/Action states.";
            try
            {
                await _stationManager.ResetStageRequestsAsync().ConfigureAwait(true);
                if (_operationMode != EN_SYSTEM_MODE.Auto)
                    throw new InvalidOperationException("AUTO Mode가 해제되어 요청 감시를 다시 시작할 수 없습니다.");

                _stationManager.StartStageRequests(CreateStageProcessRequest, CreateAutoReviewActions(), CreateAutoPowerActions(), CreateAutoDistortionActions());
                StatusMessage = "AUTO sequence initialization completed. Waiting for Stage PC request.";
            }
            catch (Exception error)
            {
                StatusMessage = $"AUTO sequence initialization failed: {error.Message}";
                CRecipeConfirmDialog.ShowWarning("AUTO SEQUENCE INIT 실패", $"초기화 또는 AUTO 요청 감시 재시작에 실패했습니다.\n\n{error.Message}");
            }
            finally
            {
                _isAutoSequenceInitializing = false;
                NotifyOperationCommandStates();
            }
        }

        private async Task<bool> CheckAutoModeInterlocks(Action<string, string> warn)
        {
            if (_menus.TryGetValue(EN_MENU.Correction, out var correction) && correction is CMenuCorrection { DefaultBlocksAuto: true })
            {
                warn("AUTO 전환 불가", "Default 보정 동작을 종료하고 새 가공 검증을 완료하거나 이전값을 복원해 주세요.");
                return false;
            }
            if (!CheckHeavyAlarmForOperation("AUTO"))
                return false;
            if (!CheckStageMotionOwnership(warn, "AUTO"))
                return false;
            try
            {
                var blockers = await ((CMenuMain)_menus[EN_MENU.Main]).GetAutoModeBlockers();
                if (blockers.FirstOrDefault(item => item.Group == "PTW") is { } window)
                {
                    StatusMessage = $"AUTO 전환 불가 · PTW · {window.Detail}";
                    warn("AUTO 전환 불가", StatusMessage);
                    return false;
                }
                if (blockers.FirstOrDefault(item => item.Group == "OPTIC") is { } optic)
                {
                    StatusMessage = $"AUTO 전환 불가 · OPTIC W400A · {optic.Detail}";
                    warn("AUTO 전환 불가", StatusMessage);
                    return false;
                }
                if (blockers.Count == 0)
                    // Status refresh can yield while a Manual move is being accepted.
                    return CheckStageMotionOwnership(warn, "AUTO");
            }
            catch (Exception)
            {
            // A failed status check also blocks AUTO entry.
            }

            StatusMessage = "AUTO mode change blocked by Interlock/Safety.";
            warn("AUTO 전환 불가", "AUTO 모드로 전환할 수 없습니다.\nInterlock/Safety를 확인해 주세요.");
            return false;
        }

        private bool CheckStageMotionOwnership(Action<string, string> warn, string operation)
        {
            if (_menus.TryGetValue(EN_MENU.Correction, out var sampleReviewMenu)
                && sampleReviewMenu is CMenuCorrection { Review.IsSampleReviewActive: true })
            {
                warn("검사 진행 중", "SAMPLE 검사 또는 정지 처리가 끝난 뒤 다시 시도해 주세요.");
                return false;
            }
            if (_menus.TryGetValue(EN_MENU.Correction, out var correctionMenu)
                && correctionMenu is CMenuCorrection { ManualInspection.IsBusy: true })
            {
                warn("작업 진행 중", "Manual Inspection 동작/보정 저장을 완료하거나 STOP 정리가 끝난 후 전환하세요.");
                return false;
            }
            _menus.TryGetValue(EN_MENU.Manual, out var menu);
            if (menu is CMenuManual { IsControllerAxesBusy: true })
            {
                warn(operation == "AUTO" ? "AUTO 전환 불가" : "공정 시작 불가", "ALL HOME 또는 ALL ENABLE 완료 후 실행해 주세요.");
                return false;
            }
            if (menu is CMenuManual { IsMotionAuxZeroBusy: true })
            {
                warn(operation == "AUTO" ? "AUTO 전환 불가" : "공정 시작 불가", "AUX ZERO SET 완료 후 실행해 주세요.");
                return false;
            }
            if (menu is CMenuManual { IsManualAlignPending: true })
            {
                warn(operation == "AUTO" ? "AUTO 전환 불가" : "공정 시작 불가", "수동 ALIGN 요청 해제 후 실행해 주세요.");
                return false;
            }
            var manualMovePending = menu is CMenuManual { IsManualStageMovePending: true };
            if (!manualMovePending && !_interfaceManager.StageReviewSequences.IsActive)
                return true;
            StatusMessage = $"{operation} blocked while Stage/Review motion or cleanup is active.";
            warn(operation == "AUTO" ? "AUTO 전환 불가" : "공정 시작 불가", "Stage/Review 수동 이동 또는 공통 시퀀스 정리가 진행 중입니다.\n이동 완료 또는 STOP 후 신호 정리와 소유권 해제를 확인해 주세요.");
            return false;
        }

        private bool IsControllerNavigationLocked(EN_MENU target) =>
            target != EN_MENU.Manual && _selectedMenu?.Menu == EN_MENU.Manual &&
            _menus.TryGetValue(EN_MENU.Manual, out var menu) && menu is CMenuManual { IsControllerAxesBusy: true };

        private bool CanAccessMenu(EN_MENU menu)
        {
            if (IsControllerNavigationLocked(menu))
                return false;
            if (_operationMode == EN_SYSTEM_MODE.Auto)
                return IsAutoMenu(menu);
            return _pmLockStatus.IsLocked || _autoCycleState == EN_AUTO_CYCLE_STATE.Ready || IsAutoMenu(menu);
        }

        private bool IsOperationNavigationLocked(EN_MENU targetMenu)
        {
            // AUTO Review must not block navigation between MAIN and ALARM.
            if (_operationMode != EN_SYSTEM_MODE.Manual || targetMenu == _selectedMenu.Menu)
                return false;
            // Navigation can resume as soon as the owning manual operation is
            // cancelled. Its execution gate stays held until cleanup finishes.
            return _selectedMenu.Menu switch
            {
                EN_MENU.Monitor => OpticCommandBusy && targetMenu != EN_MENU.Alarm,
                EN_MENU.Correction => _menus.TryGetValue(EN_MENU.Correction, out var correction)
                    && correction is CMenuCorrection { BlocksMenuNavigation: true },
                _ => false
            };
        }

        private void ApplyMenuAccessForOperationMode()
        {
            bool auto = _operationMode == EN_SYSTEM_MODE.Auto;
            foreach (var menu in Menus)
            {
                // MANUAL PM lock dims the items but keeps the unlock prompt clickable.
                menu.IsEnabled = !auto && _pmLockStatus.IsLocked
                    ? menu.Menu == EN_MENU.Pm
                    : CanAccessMenu(menu.Menu);
            }

            if (IsAutoNavigation == auto)
                return;
            IsAutoNavigation = auto;
            IsAutoNavigationChanged?.Invoke(this, EventArgs.Empty);
        }

        private void RefreshOperationModeAccess()
        {
            bool MatchesItem(global::Drilling.UI.Menu.Menus.CMenuItem menu)
            {
                return menu.Menu == EN_MENU.Main;
            }

            if (!CanAccessMenu(SelectedMenu.Menu))
            {
                SelectedMenu = Menus.First(MatchesItem);
            }

            ApplyMenuAccessForOperationMode();
            OnPropertyChanged(nameof(IsManualShiftOffsetVisible));
            StartCommand.NotifyCanExecuteChanged();
            ToggleOperationModeCommand.NotifyCanExecuteChanged();
            InitializeAutoSequenceCommand.NotifyCanExecuteChanged();
            OpenMelsecStageSimulationCommand.NotifyCanExecuteChanged();
        }

        private void RefreshShellStatusItems()
        {
            RefreshMelsecSimulatorVisibility();
            if (MelsecSimulatorVisibility != Visibility.Visible)
                _stageSimulationDialog?.Close();
            var headerStatusItems = CreateHeaderStatusItems();
            Replace(HeaderStatusItems, headerStatusItems);
            Replace(HeaderContextStatusItems, headerStatusItems.Where(IsHeaderContextStatusItem));
            Replace(HeaderCommunicationStatusItems, headerStatusItems.Where(item => !IsHeaderContextStatusItem(item)));
            Replace(FooterStatusItems, CreateFooterStatusItems(SelectedMenu.Menu));
            OnPropertyChanged(nameof(CurrentUserText));
        }

        private async Task RefreshSystemStatus()
        {
            if (_statusRefreshRunning)
            {
                return;
            }

            _statusRefreshRunning = true;
            try
            {
                ApplySystemStatusSnapshot(await GetSystemStatusSnapshot());
            }
            catch
            {
            // Communication polling must not stop the operator UI.
            }
            finally
            {
                _statusRefreshRunning = false;
            }
        }

        private async Task WaitForInitialProcessModelPreparation(CancellationToken cancellationToken)
        {
            try
            {
                await _initialProcessModelTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                Debug.WriteLine("Initial process model preparation did not complete before Start. A fresh preparation will be attempted. " + exception);
            }
        }

        private async Task RefreshMonitorLiveData()
        {
            if (_monitorLiveRefreshRunning)
            {
                return;
            }

            _monitorLiveRefreshRunning = true;
            try
            {
                if (_menus.TryGetValue(EN_MENU.Monitor, out var menu) && menu is CMenuMonitor monitor)
                {
                    await monitor.RefreshLiveData();
                }

                var nowTimestamp = Stopwatch.GetTimestamp();
                if (HasElapsed(_lastMonitorShellStatusRefreshTimestamp, nowTimestamp, MonitorShellStatusRefreshInterval))
                {
                    _lastMonitorShellStatusRefreshTimestamp = nowTimestamp;
                    await RefreshShellCommunicationStatus();
                }
            }
            catch
            {
            // Live monitor polling must not block the operator UI.
            }
            finally
            {
                _monitorLiveRefreshRunning = false;
            }
        }

        private async Task RefreshMainLiveStatus()
        {
            if (_mainLiveRefreshRunning)
            {
                return;
            }

            var startedScreen = CurrentScreen;
            var startedMainOperating = startedScreen.MainOperating;
            if (SelectedMenu.Menu != EN_MENU.Main || startedMainOperating is null)
            {
                return;
            }

            _mainLiveRefreshRunning = true;
            CancellationTokenSource? refreshCts = null;
            try
            {
                refreshCts = new CancellationTokenSource(MainLiveStatusTimeout);
                _mainLiveStatusRefreshCts = refreshCts;
                await startedMainOperating.RefreshLiveStatus(refreshCts.Token);
                if (IsMainLiveStatusTargetCurrent(startedScreen, startedMainOperating))
                {
                    ReportMainLiveStatusRestored();
                }
            }
            catch (OperationCanceledException)when (!IsMainLiveStatusTargetCurrent(startedScreen, startedMainOperating))
            {
            // Screen transition cancels stale Main polling without changing the active UI.
            }
            catch (Exception exception)when (IsMainLiveStatusTargetCurrent(startedScreen, startedMainOperating))
            {
                ReportMainLiveStatusError(exception);
            }
            catch (Exception exception)
            {
                ReportStaleMainLiveStatusError(exception);
            }
            finally
            {
                if (refreshCts is not null)
                {
                    if (ReferenceEquals(_mainLiveStatusRefreshCts, refreshCts))
                    {
                        _mainLiveStatusRefreshCts = null;
                    }

                    refreshCts.Dispose();
                }

                _mainLiveRefreshRunning = false;
            }
        }

        private void RefreshManualScannerStatus()
        {
            if (_manualScannerStatusRefreshRunning)
            {
                return;
            }

            var manualMenu = CurrentScreen.Manual;
            if (SelectedMenu.Menu != EN_MENU.Manual || manualMenu is null)
            {
                return;
            }

            _manualScannerStatusRefreshRunning = true;
            try
            {
                manualMenu.RefreshScannerStatusSnapshot();
            }
            catch
            {
            // Manual scanner live status must not block the operator UI.
            }
            finally
            {
                _manualScannerStatusRefreshRunning = false;
            }
        }

        private void CancelMainLiveStatusRefresh()
        {
            try
            {
                _mainLiveStatusRefreshCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            // A completed polling request may dispose at the same time as menu navigation.
            }
        }

        private void StopMainScannerStatusPolling()
        {
            if (!_menus.TryGetValue(EN_MENU.Main, out var menu) || menu is not CMenuMain mainMenu)
            {
                return;
            }

            mainMenu.StopScannerStatusPolling();
        }

        private void QueueMainScannerStatusPollingStop()
        {
            void StopPolling()
            {
                try
                {
                    StopMainScannerStatusPolling();
                }
                catch (Exception exception)
                {
                    Debug.WriteLine($"Main scanner polling stop failed. {exception}");
                }
            }

            _ = Task.Run(StopPolling);
        }

        private void StopManualScannerStatusPolling()
        {
            if (!_menus.TryGetValue(EN_MENU.Manual, out var menu) || menu is not CMenuManual manualMenu)
            {
                return;
            }

            manualMenu.StopScannerStatusPolling();
        }

        private void QueueManualScannerStatusPollingStop()
        {
            void StopPolling()
            {
                try
                {
                    StopManualScannerStatusPolling();
                }
                catch (Exception exception)
                {
                    Debug.WriteLine($"Manual scanner polling stop failed. {exception}");
                }
            }

            _ = Task.Run(StopPolling);
        }

        private bool IsMainLiveStatusTargetCurrent(CScreenViewModel startedScreen, CMenuMain? startedMainOperating)
        {
            return SelectedMenu.Menu == EN_MENU.Main && ReferenceEquals(CurrentScreen, startedScreen) && ReferenceEquals(CurrentScreen.MainOperating, startedMainOperating);
        }

        private void ReportMainLiveStatusError(Exception exception)
        {
            var nowTimestamp = Stopwatch.GetTimestamp();
            var detail = $"{exception.GetType().Name}: {exception.Message}";
            var shouldLog = !detail.Equals(_lastMainLiveStatusError, StringComparison.Ordinal) || HasElapsed(_lastMainLiveStatusErrorReportTimestamp, nowTimestamp, ErrorReportInterval);
            _mainLiveStatusErrorActive = true;
            StatusMessage = $"Main live status refresh failed. {detail}";
            if (!shouldLog)
            {
                return;
            }

            _lastMainLiveStatusError = detail;
            _lastMainLiveStatusErrorReportTimestamp = nowTimestamp;
            QueueStationStateLog("MAIN_LIVE_STATUS", "ERROR", detail);
        }

        private void ReportStaleMainLiveStatusError(Exception exception)
        {
            if (exception is OperationCanceledException)
            {
                return;
            }

            var detail = $"{exception.GetType().Name}: {exception.Message}";
            QueueStationStateLog("MAIN_LIVE_STATUS", "STALE_ERROR", $"Stale Main live status failure ignored for UI. {detail}");
        }

        private void ReportMainLiveStatusRestored()
        {
            if (!_mainLiveStatusErrorActive)
            {
                return;
            }

            _mainLiveStatusErrorActive = false;
            _lastMainLiveStatusError = "";
            StatusMessage = "Main live status refresh restored.";
            QueueStationStateLog("MAIN_LIVE_STATUS", "INFO", "Main live status refresh restored.");
        }

        private void ReportClockTickError(Exception exception)
        {
            var nowTimestamp = Stopwatch.GetTimestamp();
            var detail = $"{exception.GetType().Name}: {exception.Message}";
            var shouldLog = !detail.Equals(_lastClockTickError, StringComparison.Ordinal) || HasElapsed(_lastClockTickErrorReportTimestamp, nowTimestamp, ErrorReportInterval);
            StatusMessage = $"UI timer refresh failed. {detail}";
            if (!shouldLog)
            {
                return;
            }

            _lastClockTickError = detail;
            _lastClockTickErrorReportTimestamp = nowTimestamp;
            QueueStationStateLog("UI_CLOCK", "ERROR", detail);
        }

        private void QueueStationStateLog(string stateName, string action, string detail)
        {
            var logManager = _manager.Log();
            void WriteStationStateLog()
            {
                try
                {
                    logManager.WriteStationState("UI", stateName, action, detail);
                }
                catch (Exception exception)
                {
                    Debug.WriteLine($"Station state log failed. {exception}");
                }
            }

            _ = Task.Run(WriteStationStateLog);
        }

        private static bool HasElapsed(long lastTimestamp, long currentTimestamp, TimeSpan interval)
        {
            if (lastTimestamp <= 0)
            {
                return true;
            }

            var elapsedTicks = currentTimestamp - lastTimestamp;
            var requiredTicks = interval.TotalSeconds * Stopwatch.Frequency;
            return elapsedTicks >= requiredTicks;
        }

        private Task RefreshShellCommunicationStatus(CancellationToken cancellationToken = default)
        {
            var modules = _interfaceManager.GetCommunicationStatus(cancellationToken);
            _interfaceCommStatuses = _interfaceManager.GetInterfaceCommunicationList();
            _systemStatus = _systemStatus with
            {
                CurrentRecipeId = string.IsNullOrWhiteSpace(_selectedRecipeId) ? DefaultRecipeId : _selectedRecipeId,
                OperationMode = _operationMode,
                Modules = NormalizeCommunicationStatuses(modules)
            };
            RefreshOperationModeAccess();
            RefreshShellStatusItems();
            return Task.CompletedTask;
        }

        private async Task<ST_SYSTEM_STATUS_SNAPSHOT> GetSystemStatusSnapshot(CancellationToken cancellationToken = default)
        {
            var currentRecipeId = string.IsNullOrWhiteSpace(_selectedRecipeId) ? DefaultRecipeId : _selectedRecipeId;
            var operationMode = _operationMode;
            var pmLockState = _pmLockStatus.IsLocked ? EN_PM_LOCK_STATE.Locked : EN_PM_LOCK_STATE.Released;
            ST_SYSTEM_STATUS_SOURCE ReadSystemStatusSource()
            {
                var modules = _interfaceManager.GetCommunicationStatus(cancellationToken);
                var interfaceCommStatuses = _interfaceManager.GetInterfaceCommunicationList();
                return new ST_SYSTEM_STATUS_SOURCE(currentRecipeId, operationMode, pmLockState, NormalizeCommunicationStatuses(modules), interfaceCommStatuses);
            }

            var source = await Task.Run(ReadSystemStatusSource, cancellationToken);
            var alarms = _alarmManager.CurAlarm;
            var status = new ST_SYSTEM_STATUS(source.CurrentRecipeId, source.OperationMode, alarms.Count > 0 ? EN_ALARM_STATE.Occur : EN_ALARM_STATE.Clear, source.PmLockState, source.Modules);
            return new ST_SYSTEM_STATUS_SNAPSHOT(status, source.InterfaceCommunicationStatuses);
        }

        private void ApplySystemStatusSnapshot(ST_SYSTEM_STATUS_SNAPSHOT snapshot, bool refreshOperationModeAccess = true)
        {
            _systemStatus = snapshot.Status with { OperationMode = _operationMode };
            _interfaceCommStatuses = snapshot.InterfaceCommunicationStatuses;
            if (refreshOperationModeAccess)
            {
                RefreshOperationModeAccess();
            }

            RefreshShellStatusItems();
        }

        private ST_PM_LOCK_STATUS GetPMLockStatus()
        {
            return _pmLockStatus;
        }

        private bool TryEnterPmLock()
        {
            if (_operationMode != EN_SYSTEM_MODE.Manual)
            {
                StatusMessage = "PM은 MANUAL Mode에서만 진입할 수 있습니다.";
                CRecipeConfirmDialog.ShowWarning("PM 진입 불가", "PM은 MANUAL MODE에서만 진입할 수 있습니다.\nAUTO 운전을 정지하고 MANUAL MODE로 전환한 후 다시 시도해 주세요.");
                return false;
            }

            if (TryGetManualOperationBlocker(out var blocker))
            {
                StatusMessage = $"PM 진입 불가: {blocker}";
                CRecipeConfirmDialog.ShowWarning("PM 진입 불가", $"진행 중인 Manual 동작이 있습니다.\n동작을 중지한 후 다시 시도해 주세요.\n\n{blocker}");
                return false;
            }

            var dialog = new CRecipeNameDialog(
                "PM 진입",
                "PM LOCK에 진입하면 다른 메뉴 이동과 장비 조작이 제한됩니다.\nPM 진행 사유를 입력해 주세요.",
                "",
                ValidatePmReason)
            {
                Owner = Application.Current?.MainWindow
            };
            if (dialog.ShowDialog() != true)
                return false;

            // 사유 입력 중 시작된 동작과 MODE 변경을 다시 확인한 후 이력을 생성한다.
            if (_operationMode != EN_SYSTEM_MODE.Manual || TryGetManualOperationBlocker(out blocker))
            {
                StatusMessage = "PM 사유 입력 중 장비 상태가 변경되어 진입을 취소했습니다.";
                CRecipeConfirmDialog.ShowWarning("PM 진입 취소", "MODE 또는 Manual 동작 상태가 변경되었습니다.\n현재 상태를 확인한 후 다시 시도해 주세요.");
                return false;
            }

            try
            {
                _activePmSession = _manager.Log().StartPmSession(dialog.RecipeName, CurrentUserText);
                _pmLockStatus = new ST_PM_LOCK_STATUS(true, _activePmSession.LockedAt);
                _systemStatus = _systemStatus with { PMLockState = EN_PM_LOCK_STATE.Locked };
                StatusMessage = "PM LOCK entered. Operation commands are blocked.";
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _activePmSession = null;
                StatusMessage = $"PM 이력 저장 실패: {exception.Message}";
                CRecipeConfirmDialog.ShowWarning("PM 진입 실패", $"PM 이력을 저장하지 못해 LOCK 진입을 취소했습니다.\n\n{exception.Message}");
                return false;
            }
        }

        private bool TryGetManualOperationBlocker(out string blocker)
        {
            if (_autoCycleState != EN_AUTO_CYCLE_STATE.Ready)
            {
                blocker = $"MAIN Cycle 상태: {_autoCycleState}";
                return true;
            }
            if (_stationManager.StageRequests.IsRunning || _stationManager.StageRequests.NeedsCleanup)
            {
                blocker = "Stage 요청 동작 또는 정리 작업 진행 중";
                return true;
            }
            if (_stationManager.ManualMofStatus is { IsRunning: true } or { RequiresStop: true })
            {
                blocker = "Manual MOF 동작 또는 정지 확인 진행 중";
                return true;
            }
            if (_interfaceManager.StageReviewSequences.IsActive)
            {
                blocker = "Stage/Review 이동 또는 정리 작업 진행 중";
                return true;
            }
            if (_reviewManager.SequenceState is EN_REVIEW_SEQUENCE_STATE.Running or EN_REVIEW_SEQUENCE_STATE.Stopping)
            {
                blocker = "Review 검사 또는 정지 처리 진행 중";
                return true;
            }
            if (_manager.PowerMeasure.GetSnapshot().IsRunning)
            {
                blocker = "Power Measure 진행 중";
                return true;
            }
            if (_menus.TryGetValue(EN_MENU.Manual, out var manualMenu)
                && manualMenu is CMenuManual { HasActiveOperation: true })
            {
                blocker = "Manual 화면 동작 진행 중";
                return true;
            }
            if (_menus.TryGetValue(EN_MENU.Correction, out var correctionMenu)
                && correctionMenu is CMenuCorrection { BlocksMenuNavigation: true })
            {
                blocker = "Correction/Review 동작 진행 중";
                return true;
            }
            if (_menus.TryGetValue(EN_MENU.Monitor, out var monitorMenu)
                && monitorMenu is CMenuMonitor { IsPowerMeterTuneRunning: true })
            {
                blocker = "Monitor Power Meter Tune 진행 중";
                return true;
            }

            blocker = "";
            return false;
        }

        private static string ValidatePmReason(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
                return "PM 사유를 입력해 주세요.";
            if (reason.Length > 200)
                return "PM 사유는 200자 이하로 입력해 주세요.";
            return reason.Any(char.IsControl) ? "PM 사유에는 줄바꿈이나 제어문자를 사용할 수 없습니다." : "";
        }

        private async void RequestPmUnlockForNavigation(CMenuItem targetMenu)
        {
            if (_isPmNavigationUnlockPromptOpen || _isPmUnlocking || !_pmLockStatus.IsLocked)
                return;

            _isPmNavigationUnlockPromptOpen = true;
            try
            {
                var dialog = new CPasswordInputDialog
                {
                    Owner = Application.Current?.MainWindow
                };
                if (dialog.ShowDialog() != true)
                {
                    StatusMessage = "PM LOCK remains active.";
                    return;
                }

                await UnlockPm(dialog.ResultPassword, targetMenu);
            }
            finally
            {
                _isPmNavigationUnlockPromptOpen = false;
            }
        }

        private void QueueNavigationMenuSelectionSync()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                SyncNavigationMenuSelection();
                return;
            }

            // ListBox 내부 선택을 먼저 비운 뒤 다음 UI 틱에서 실제 메뉴를 다시 선택한다.
            // 같은 항목을 다시 통지하는 것만으로는 Selector의 IsSelected가 남을 수 있다.
            _ = dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() =>
                {
                    _navigationSelectedMenu = null;
                    OnPropertyChanged(nameof(NavigationSelectedMenu));
                    _ = dispatcher.BeginInvoke(
                        DispatcherPriority.Background,
                        new Action(SyncNavigationMenuSelection));
                }));
        }

        private void SyncNavigationMenuSelection()
        {
            SetProperty(
                ref _navigationSelectedMenu,
                _selectedMenu,
                nameof(NavigationSelectedMenu));
        }

        public async Task<bool> UnlockPm(string password, CMenuItem? targetMenu = null)
        {
            if (_isPmUnlocking)
                return false;
            if (!_pmLockStatus.IsLocked || SelectedMenu.Menu != EN_MENU.Pm)
                return false;

            _isPmUnlocking = true;
            try
            {
                var expectedPassword = _manager.Setting().GetValue(EN_SETTING_TAB.Option, PmUnlockPasswordKey, "");
                if (string.IsNullOrEmpty(expectedPassword))
                {
                    CRecipeConfirmDialog.ShowWarning("PM UNLOCK 불가", "Setting의 PM_UNLOCK_PASSWORD가 설정되어 있지 않습니다.");
                    return false;
                }
                if (!string.Equals(password, expectedPassword, StringComparison.Ordinal))
                {
                    StatusMessage = "PM UNLOCK password mismatch.";
                    CRecipeConfirmDialog.ShowWarning("PM UNLOCK 실패", "입력한 비밀번호가 일치하지 않습니다.");
                    return false;
                }
                if (_activePmSession is null)
                {
                    CRecipeConfirmDialog.ShowWarning("PM UNLOCK 불가", "현재 PM LOCK 세션 이력을 찾을 수 없습니다.");
                    return false;
                }

                _activePmSession = _manager.Log().CompletePmSession(_activePmSession);
                _pmLockStatus = new ST_PM_LOCK_STATUS(false, null);
                _activePmSession = null;
                _systemStatus = _systemStatus with { PMLockState = EN_PM_LOCK_STATE.Released };
                StatusMessage = "PM UNLOCK completed. PM history was updated.";
                RefreshOperationModeAccess();
                SelectedMenu = targetMenu is not null && Menus.Contains(targetMenu)
                    ? targetMenu
                    : Menus.First(item => item.Menu == EN_MENU.Main);
                await RefreshCurrentScreen();
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                StatusMessage = $"PM UNLOCK 이력 저장 실패: {exception.Message}";
                CRecipeConfirmDialog.ShowWarning("PM UNLOCK 실패", $"UNLOCK 이력을 저장하지 못했습니다. PM LOCK을 유지합니다.\n\n{exception.Message}");
                return false;
            }
            finally
            {
                _isPmUnlocking = false;
            }
        }

        private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
        {
            var replacement = items as IReadOnlyList<T> ?? items.ToArray();
            if (target.SequenceEqual(replacement))
            {
                return;
            }

            target.Clear();
            foreach (var item in replacement)
            {
                target.Add(item);
            }
        }

        private IReadOnlyList<ST_HEADER_STATUS_ITEM> CreateHeaderStatusItems()
        {
            var status = _systemStatus;
            var alarmState = AlarmStateValue(_alarmManager.CurAlarm.Count > 0 ? EN_ALARM_STATE.Occur : EN_ALARM_STATE.Clear);
            var items = new List<ST_HEADER_STATUS_ITEM>
            {
                new("MODE", OperationModeHeaderValue(status.OperationMode, IsSimulationEnvironment), OperationModeState(IsSimulationEnvironment), OpenCommand: ToggleOperationModeCommand),
                new("RECIPE", GetHeaderRecipeId(status), "RECIPE")
            };
            global::Drilling.UI.Menu.Menus.ST_HEADER_STATUS_ITEM SelectItem(global::Drilling.Common.Interface.EN_EQP_MODULE module)
            {
                return ModuleHeader(status, module);
            }

            items.AddRange(HeaderModules.Select(SelectItem));
            items.Add(new ST_HEADER_STATUS_ITEM("ALARM", alarmState, alarmState, OpenCommand: HeaderAlarmResetCommand));
            return items;
        }

        private static bool IsHeaderContextStatusItem(ST_HEADER_STATUS_ITEM item)
        {
            return item.Name.Equals("MODE", StringComparison.OrdinalIgnoreCase) || item.Name.Equals("RECIPE", StringComparison.OrdinalIgnoreCase);
        }

        private IReadOnlyList<ST_HEADER_STATUS_ITEM> CreateFooterStatusItems(EN_MENU menu)
        {
            if (menu == EN_MENU.Manual)
            {
                return[
                    new("STATE", "Manual Setting Loaded", "SIM"), 
                    new("HEAD", $"H{_selectedHeadNo:00} Selected", "SIM"), 
                    new("SCRIPT", "Script Created", "ONLINE"), 
                    new("TASK", "Task Running", "WAIT"), 
                    new("SIM", "Simulation PASS", "ONLINE")
                ];
            }

            bool IsIsEdited(global::Drilling.UI.Menu.Menus.ST_RECIPE_PARAMETER_EDITOR_ITEM item)
            {
                return item.IsEdited;
            }

            if (menu == EN_MENU.Recipe)
            {
                var hasRecipeChanges = CurrentScreen.Recipe?.AllManagedItems.Any(IsIsEdited) == true;
                return[
                    new("STATE", hasRecipeChanges ? "Recipe Modified" : "Recipe Loaded", hasRecipeChanges ? "WAIT" : "ONLINE"), 
                    new("RECIPE", GetSelectedRecipeFileText(), "SIM"), 
                    new("SIM", "Simulation PASS", "ONLINE")
                ];
            }

            bool IsIsModified(global::Drilling.UI.Menu.Menus.ST_SYSTEM_PARAMETER_ROW item)
            {
                return item.IsModified;
            }

            if (menu == EN_MENU.Setting)
            {
                var modifiedCount = CurrentScreen.Setting?.AllParameterRows.Count(IsIsModified) ?? 0;
                return[
                    new("STATE", modifiedCount > 0 ? "SETTING Modified" : "SETTING Loaded", modifiedCount > 0 ? "WAIT" : "ONLINE"), 
                    new("GROUP", $"{_selectedSettingTab} / {_selectedSettingGroup}", "SIM"), 
                    new("SIM", "Simulation PASS", "ONLINE")
                ];
            }

            if (menu == EN_MENU.Alarm)
            {
                var alarmState = AlarmStateValue(_systemStatus.AlarmState);
                return[new("STATE", $"Alarm {alarmState}", alarmState), new("BUZZER", "Buzzer OFF", "SIM"), new("SIM", "Simulation PASS", "ONLINE")];
            }

            if (menu == EN_MENU.Monitor)
            {
                return CreateMonitorFooterStatusItems();
            }

            if (menu == EN_MENU.Review)
            {
                return[new("SCREEN", "REVIEW / INSPECTION", "SIM"), new("POINT", "Review Standby", "WAIT"), new("SIM", "Simulation PASS", "ONLINE")];
            }

            if (menu == EN_MENU.Correction)
            {
                return[new("SCREEN", "CORRECTION / OFFSET", "SIM"), new("TABLE", "Correction Standby", "WAIT"), new("SIM", "Simulation PASS", "ONLINE")];
            }

            if (menu == EN_MENU.Pm)
            {
                var isLocked = _systemStatus.PMLockState == EN_PM_LOCK_STATE.Locked;
                return[new("PM", isLocked ? "PM Lock Active" : "PM Lock Ready", isLocked ? "WARN" : "ONLINE"), new("OPERATION", isLocked ? "Operation Disabled" : "Operation Enabled", isLocked ? "OCCUR" : "ONLINE")];
            }

            return[new("SCRIPT", "Script Created", "ONLINE"), new("TASK", "Task Running", "SIM"), new("SIM", "Simulation PASS", "ONLINE"), new("MODE", "Auto Mode", "READY")];
        }

        private async Task InitializeProcessModel(CancellationToken cancellationToken, CStartupProgress? startup)
        {
            try
            {
                await PrepareInitialProcess(cancellationToken: cancellationToken, startup: startup);
                // @화면 [시작] Main 데이터가 준비되면 검사 이력 예열과 별개로 첫 화면을 표시한다.
                startup?.MainPrepared.TrySetResult();
                // Resolve the applied Recipe/Product first. Preloading while CreateMenus runs could
                // capture the configured fallback Recipe instead of the one actually prepared.
                // EnsureLoaded only reads the saved model; it neither measures nor applies offsets.
                if (_menus.TryGetValue(EN_MENU.Correction, out var correction) && correction is CMenuCorrection menu)
                {
                    try { await menu.ManualInspection.EnsureLoaded(cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        StatusMessage = $"Process model prepared. Manual Inspection saved offset load needs attention: {error.Message}";
                        Debug.WriteLine("Manual Inspection startup saved offset read failed. " + error);
                    }
                }
            }
            catch (OperationCanceledException canceled)when (cancellationToken.IsCancellationRequested)
            {
                StatusMessage = "Initial process model preparation was canceled.";
                startup?.MainPrepared.TrySetException(canceled);
            }
            catch (Exception ex)
            {
                StatusMessage = $"Initial process model preparation failed: {ex.Message}";
                startup?.MainPrepared.TrySetException(ex);
                if (startup is null && ex is CReviewOffsetValidationException)
                    Application.Current?.Dispatcher.BeginInvoke(new Action(() => CRecipeConfirmDialog.ShowWarning("Review Offset 확인", ex.Message)));
            }
        }

        private async Task PrepareInitialProcess(bool applyShiftOffset = false, CancellationToken cancellationToken = default, ST_MANUAL_SHIFT_OFFSET_RUN? shiftRun = null, CStartupProgress? startup = null)
        {
            startup?.Begin(EN_STARTUP_STAGE.Recipe, $"Recipe를 읽고 있습니다.  {_selectedRecipeId}");
            await _processPreparationGate.WaitAsync(cancellationToken);
            try
            {
                var recipes = await _recipeManager.LoadRecipes(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var selectedRecipe = FindSelectedRecipe(recipes);
                var recipeId = selectedRecipe?.Id ?? (string.IsNullOrWhiteSpace(_selectedRecipeId) ? DefaultRecipeId : _selectedRecipeId);
                if (startup is not null)
                {
                    string? warning = selectedRecipe is null ? $"저장된 Recipe가 없어 기본 데이터를 사용합니다. (설정값 {_selectedRecipeId})"
                        : !recipeId.Equals(_selectedRecipeId, StringComparison.OrdinalIgnoreCase)
                            ? $"설정된 Recipe({_selectedRecipeId})를 찾지 못해 {recipeId}을(를) 불러왔습니다." : null;
                    startup.Complete(EN_STARTUP_STAGE.Recipe, warning ?? $"Recipe={recipeId}", warning is not null);
                }
                if (shiftRun is not null)
                {
                    if (selectedRecipe is null || !IsManualStartEligible()
                        || !recipeId.Equals(shiftRun.RecipeId, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("확인 후 레시피 또는 운전 모드가 변경됐습니다. 다시 확인해 주세요.");
                    ValidateManualShiftRange(selectedRecipe, shiftRun);
                }
                SetAppliedRecipeId(recipeId);
                if (string.IsNullOrWhiteSpace(_viewRecipeId))
                {
                    _viewRecipeId = recipeId;
                }

                startup?.Begin(EN_STARTUP_STAGE.Process, $"{recipeId}  ·  SHOT 좌표와 헤드 배정을 준비하고 있습니다.");
                var preparedAt = DateTime.Now;
                var processId = $"SCAN-{preparedAt:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
                var activeProduct = _productManager.Current;
                var reusableProduct = activeProduct?.State == EN_PRODUCT_STATE.Completed ? null : activeProduct;
                var fallbackGlassId = $"{(IsSimulationEnvironment ? "SIM" : "DUMMY")}_{preparedAt:yyyyMMdd_HHmmssfff}";
                var glassId = string.IsNullOrWhiteSpace(reusableProduct?.GlassId) ? fallbackGlassId : reusableProduct.GlassId;
                var lotId = reusableProduct?.LotId?.Trim() ?? string.Empty;
                var shiftOffset = applyShiftOffset && IsManualStartEligible()
                    ? shiftRun is not null ? (X: shiftRun.TotalX, Y: shiftRun.TotalY) : ReadShiftOffset()
                    : (X: 0.0, Y: 0.0);
                var parameters = CreateProcessParameters(selectedRecipe, glassId, lotId, shiftOffset.X, shiftOffset.Y);
                if (shiftRun is not null)
                    parameters[CManualShiftOffsetState.RunIdParameter] = shiftRun.RunId.ToString("N");
                // Keep the UI dispatcher available while preparing the full glass and validating the CSV.
                if (!applyShiftOffset)
                    await Task.Run(() => _stationManager.PrepareProcess(processId, recipeId, glassId, lotId, parameters, cancellationToken),
                        cancellationToken);
                else
                    _stationManager.PrepareProcess(processId, recipeId, glassId, lotId, parameters, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                StatusMessage = selectedRecipe is null ? "Process model prepared with fallback data." : $"Process model prepared from {recipeId}.csv.";
                startup?.Complete(EN_STARTUP_STAGE.Process);
                startup?.Begin(EN_STARTUP_STAGE.Main, "Main 화면과 헤드별 가공 정보를 구성하고 있습니다.");
                await RefreshCurrentScreen();
                cancellationToken.ThrowIfCancellationRequested();
                if (startup is not null && CurrentScreen.MainOperating is null)
                    throw new InvalidOperationException("Main 화면에 필요한 가공 정보를 불러오지 못했습니다.");
            }
            finally
            {
                _processPreparationGate.Release();
            }
        }

        private ST_RECIPE_DEFINITION? FindSelectedRecipe(IReadOnlyList<ST_RECIPE_DEFINITION> recipes)
        {
            if (recipes.Count == 0)
            {
                return null;
            }

            bool MatchesItem(global::Drilling.Common.Managers.ST_RECIPE_DEFINITION recipe)
            {
                return recipe.Id.Equals(_selectedRecipeId, StringComparison.OrdinalIgnoreCase);
            }

            if (!string.IsNullOrWhiteSpace(_selectedRecipeId))
            {
                var selectedRecipe = recipes.FirstOrDefault(MatchesItem);
                if (selectedRecipe is not null)
                {
                    return selectedRecipe;
                }
            }

            bool MatchesItem2(global::Drilling.Common.Managers.ST_RECIPE_DEFINITION recipe)
            {
                return recipe.Id.Equals(DefaultRecipeId, StringComparison.OrdinalIgnoreCase);
            }

            return recipes.FirstOrDefault(MatchesItem2) ?? recipes[0];
        }

        private static Dictionary<string, string> CreateProcessParameters(ST_RECIPE_DEFINITION? recipe, string glassId, string lotId, double shiftOffsetX, double shiftOffsetY)
        {
            var parameters = new Dictionary<string, string>(recipe?.Parameters.Count ?? 0, StringComparer.OrdinalIgnoreCase);
            if (recipe != null)
                foreach (var item in recipe.Parameters)
                    if (!string.IsNullOrWhiteSpace(item.Key)) parameters[item.Key] = item.Value;
            parameters["GlassId"] = glassId;
            parameters["LotId"] = lotId;
            parameters[ShiftOffsetXKey] = shiftOffsetX.ToString("0.000000", CultureInfo.InvariantCulture);
            parameters[ShiftOffsetYKey] = shiftOffsetY.ToString("0.000000", CultureInfo.InvariantCulture);
            parameters.Remove(CManualShiftOffsetState.RunIdParameter);
            parameters.TryAdd("DIAMETER", "0.350");
            parameters.TryAdd("HEAD_COUNT", "8");
            return parameters;
        }

        private (double X, double Y) ReadShiftOffset()
        {
            var next = PreviewManualShiftOffset(_selectedRecipeId, _isShiftOffsetRelative, ReadShiftOffsetValue(ShiftOffsetX), ReadShiftOffsetValue(ShiftOffsetY));
            return (next.TotalX, next.TotalY);
        }

        private ST_MANUAL_SHIFT_OFFSET_RUN PreviewManualShiftOffset(string recipeId, bool relative, double x, double y) =>
            _manualShiftOffsets.Preview(string.IsNullOrWhiteSpace(recipeId) ? DefaultRecipeId : recipeId, relative, x, y);

        private ST_MANUAL_SHIFT_OFFSET_RUN BeginManualShiftOffset(ST_RECIPE_DEFINITION recipe)
        {
            if (_isShiftOffsetDialogOpen || !IsManualStartEligible() || _autoCycleState != EN_AUTO_CYCLE_STATE.Ready ||
                !recipe.Id.Equals(_selectedRecipeId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("수동 모드와 선택된 레시피를 확인해 주세요.");
            var run = _manualShiftOffsets.Begin(recipe.Id, _isShiftOffsetRelative, ReadShiftOffsetValue(ShiftOffsetX), ReadShiftOffsetValue(ShiftOffsetY));
            try
            {
                NotifyManualShiftOffset();
                ValidateManualShiftRange(recipe, run);
                return run;
            }
            catch { _manualShiftOffsets.Cancel(run); NotifyManualShiftOffset(); throw; }
        }

        private void ValidateManualShiftRange(ST_RECIPE_DEFINITION recipe, ST_MANUAL_SHIFT_OFFSET_RUN run)
        {
            if (!recipe.Id.Equals(run.RecipeId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Shift를 확인한 레시피와 현재 레시피가 다릅니다.");
            CManualMofShiftOffset.ValidateRequest(run, _manager.Setting().LoadSection(EN_SETTING_TAB.Option));
        }

        private void FinishManualShiftOffset(ST_MANUAL_SHIFT_OFFSET_RUN run, bool completed)
        {
            // Canonical completion wins over a late STOP, display error, or history-file I/O warning.
            // Preview/APPLY, skipped PROCESS, cancelled confirmation and failed runs have no such proof.
            var proof = _stationManager.LastCompletedManualMof;
            if (proof?.ShiftRunId == run.RunId && proof.RecipeId.Equals(run.RecipeId, StringComparison.OrdinalIgnoreCase)
                && proof.ShiftOffsetX == run.TotalX && proof.ShiftOffsetY == run.TotalY)
                _manualShiftOffsets.Commit(run);
            else
                _manualShiftOffsets.Cancel(run);
            NotifyManualShiftOffset();
        }

        private static string DescribeManualShiftOffset(ST_MANUAL_SHIFT_OFFSET_RUN run) =>
            $"Shift 모드  {(run.IsRelative ? "REL (완료 시 누적)" : "ABS (원점 기준)")}\n" +
            $"입력 X/Y  {run.InputX:G} / {run.InputY:G} mm\n" +
            $"이전 가공 완료값 X/Y  {run.BaseX:G} / {run.BaseY:G} mm\n" +
            $"이번 가공 적용값 X/Y  {run.TotalX:0.######} / {run.TotalY:0.######} mm\n";

        public async Task OpenShiftOffsetDialog(Window? owner)
        {
            if (_isShiftOffsetDialogOpen || !CanEditManualShiftOffset)
                return;

            _isShiftOffsetDialogOpen = true;
            try
            {
                var manual = CurrentScreen.Manual;
                var recipeId = _selectedRecipeId;
                bool IsCurrent() => CanEditManualShiftOffset && manual == CurrentScreen.Manual && recipeId == _selectedRecipeId;
                var recipes = await Task.Run(() => _recipeManager.LoadRecipes());
                if (!IsCurrent() || owner is { IsLoaded: false })
                    return;
                var selectedRecipe = FindSelectedRecipe(recipes);
                if (selectedRecipe is null || !selectedRecipe.Id.Equals(recipeId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("현재 선택한 레시피를 불러올 수 없습니다.");
                var baseParameters = CreateShiftOffsetPreviewParameters(selectedRecipe);
                ST_REVIEW_OFFSET_FILE_DATA? savedOffsets = null;

                // @성능 [수동MOF] 입력 미리보기는 축 설정만 사용한다. 저장된 원본 검증은 팝업이 열린 뒤 한 번만 수행한다.
                async Task LoadOffsets(CancellationToken token)
                {
                    if (selectedRecipe is not null && !string.IsNullOrWhiteSpace(selectedRecipe.Id))
                        savedOffsets = await Task.Run(() => _manager.ReviewOffsetFile().LoadLatest(selectedRecipe.Id, token), token);
                }

                IReadOnlyList<ST_SHIFT_OFFSET_HEAD_ROW> BuildRows(double shiftOffsetX, double shiftOffsetY)
                {
                    return BuildShiftOffsetHeadRows(baseParameters, shiftOffsetX, shiftOffsetY);
                }

                async Task<string?> ValidateApply(double shiftOffsetX, double shiftOffsetY, CancellationToken token)
                {
                    var heads = manual?.SelectedManualHeadNos.ToHashSet() ?? [];
                    var error = await Task.Run(() => ValidateShiftOffsetCore(baseParameters, heads, shiftOffsetX, shiftOffsetY, savedOffsets), token);
                    token.ThrowIfCancellationRequested();
                    if (!IsCurrent() || (manual is not null && !heads.SetEquals(manual.SelectedManualHeadNos)))
                        return "레시피 또는 선택한 Head가 변경되었습니다. Shift Offset을 다시 확인해 주세요.";
                    return error;
                }

                var range = CManualMofShiftOffset.ReadRange(baseParameters);
                var dialog = new CShiftOffsetDialog(ShiftOffsetX, ShiftOffsetY, BuildRows, ValidateApply, range,
                    LoadOffsets, _isShiftOffsetRelative, (relative, x, y) =>
                    {
                        var next = PreviewManualShiftOffset(recipeId, relative, x, y);
                        return (next.TotalX, next.TotalY);
                    })
                {
                    Owner = owner
                };
                if (dialog.ShowDialog() != true || !IsCurrent())
                {
                    return;
                }

                _isShiftOffsetRelative = dialog.ResultIsRelative;
                ShiftOffsetX = dialog.ResultShiftOffsetX;
                ShiftOffsetY = dialog.ResultShiftOffsetY;
                NotifyManualShiftOffset();
                CurrentScreen.Manual?.MofPreview.SetShiftOffset(ReadShiftOffset());
            }
            catch (Exception ex)
            {
                CRecipeConfirmDialog.ShowWarning("Shift Offset 설정 실패", ex.Message);
            }
            finally
            {
                _isShiftOffsetDialogOpen = false;
                StartCommand?.NotifyCanExecuteChanged();
            }
        }

        private IReadOnlyDictionary<string, string> CreateShiftOffsetPreviewParameters(ST_RECIPE_DEFINITION? recipe)
        {
            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (recipe is not null)
            {
                foreach (var parameter in recipe.Parameters)
                {
                    if (!string.IsNullOrWhiteSpace(parameter.Key))
                    {
                        parameters[parameter.Key] = parameter.Value;
                    }
                }
            }

            foreach (var setting in _manager.Setting().LoadSection(EN_SETTING_TAB.Option))
            {
                if (!string.IsNullOrWhiteSpace(setting.Key))
                {
                    parameters[setting.Key] = setting.Value;
                }
            }

            foreach (var setting in _manager.Setting().LoadSection(EN_SETTING_TAB.Motor))
            {
                if (!string.IsNullOrWhiteSpace(setting.Key))
                {
                    parameters[setting.Key] = setting.Value;
                }
            }

            // Ignore stale recipe/setting offsets even when the active CSV is empty.
            CReviewOffsetData.RemoveFromParameters(parameters);
            parameters.TryAdd("HEAD_COUNT", "8");
            return parameters;
        }

        private static IReadOnlyList<ST_SHIFT_OFFSET_HEAD_ROW> BuildShiftOffsetHeadRows(IReadOnlyDictionary<string, string> parameters, double shiftOffsetX, double shiftOffsetY)
        {
            var headCount = Math.Clamp(ReadShiftOffsetPreviewInt(parameters, 8, "HEAD_COUNT"), 1, 8);
            var rows = new List<ST_SHIFT_OFFSET_HEAD_ROW>(headCount);
            for (var headNo = 1; headNo <= headCount; headNo++)
            {
                // @성능 [수동MOF] Shift미리보기 - 실제 좌표 변환만 재사용하고 매 입력마다 전체 Shot Plan을 두 번 만들지 않는다.
                var scannerShift = CScannerAxisTransform.DesignOffsetToScanner(parameters, headNo, shiftOffsetX, shiftOffsetY);
                rows.Add(new ST_SHIFT_OFFSET_HEAD_ROW(
                    headNo,
                    $"H{headNo:00}",
                    FormatShiftOffsetPreviewValue(scannerShift.X),
                    FormatShiftOffsetPreviewValue(scannerShift.Y)));
            }

            return rows;
        }

        private static Dictionary<string, string> CreateShiftOffsetParameters(IReadOnlyDictionary<string, string> source, double shiftOffsetX, double shiftOffsetY)
        {
            return new Dictionary<string, string>(source, StringComparer.OrdinalIgnoreCase)
            {
                [ShiftOffsetXKey] = shiftOffsetX.ToString("0.000000", CultureInfo.InvariantCulture),
                [ShiftOffsetYKey] = shiftOffsetY.ToString("0.000000", CultureInfo.InvariantCulture)
            };
        }

        private static string? ValidateShiftOffsetApply(IReadOnlyDictionary<string, string> baseParameters,
            IReadOnlySet<int> selectedHeads, double shiftOffsetX, double shiftOffsetY)
            => ValidateShiftOffsetCore(baseParameters, selectedHeads, shiftOffsetX, shiftOffsetY, null);

        private static string? ValidateShiftOffsetCore(IReadOnlyDictionary<string, string> baseParameters,
            IReadOnlySet<int> selectedHeads, double shiftOffsetX, double shiftOffsetY, ST_REVIEW_OFFSET_FILE_DATA? savedOffsets)
        {
            try
            {
                var range = CManualMofShiftOffset.ReadRange(baseParameters);
                if (CManualMofShiftOffset.RangeError(shiftOffsetX, shiftOffsetY, range) is { } error)
                    return error;
                var parameters = CreateShiftOffsetParameters(baseParameters, shiftOffsetX, shiftOffsetY);
                var inputs = savedOffsets is null ? parameters : CReviewOffsetData.WithOffsets(parameters, savedOffsets);
                _ = CShotCoordinatePlanBuilder.BuildManualMof(inputs, selectedHeads);
                return null;
            }
            catch (InvalidOperationException error)
            {
                return error.Message;
            }
        }

        private static int ReadShiftOffsetPreviewInt(IReadOnlyDictionary<string, string> parameters, int defaultValue, params string[] keys)
        {
            foreach (var key in keys)
            {
                if (parameters.TryGetValue(key, out var value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed;
                }
            }

            return defaultValue;
        }

        private static string FormatShiftOffsetPreviewValue(double value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static double ReadShiftOffsetValue(string value)
        {
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) || !double.IsFinite(parsed))
                throw new ArgumentException("Shift Offset must be a finite number (mm).");
            return parsed;
        }

        private static string NormalizeShiftOffsetText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "0";
            }

            return double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed.ToString("0.###", CultureInfo.InvariantCulture) : value.Trim();
        }

        private async Task StartCycle()
        {
            ST_MANUAL_SHIFT_OFFSET_RUN? shiftRun = null;
            try
            {
                if (!CanStartAutoCycle()) return;
                if (!CheckHeavyAlarmForOperation("START") ||
                    !CheckStageMotionOwnership((title, message) => CRecipeConfirmDialog.ShowWarning(title, message), "START")) return;
                await WaitForInitialProcessModelPreparation(CancellationToken.None);
                var recipe = FindSelectedRecipe(await _recipeManager.LoadRecipes());
                if (recipe is null) throw new InvalidOperationException("현재 선택한 레시피를 불러올 수 없습니다.");
                shiftRun = BeginManualShiftOffset(recipe);
                await RunConfirmedCycle(shiftRun);
            }
            catch (Exception exception)
            {
                StatusMessage = $"Start failed: {exception.Message}";
                CRecipeConfirmDialog.ShowWarning("공정 시작 불가", exception.Message);
            }
            finally
            {
                if (shiftRun is not null) FinishManualShiftOffset(shiftRun, false);
            }
        }

        private async Task RunConfirmedCycle(ST_MANUAL_SHIFT_OFFSET_RUN shiftRun)
        {
            if (!CheckHeavyAlarmForOperation("START"))
                return;
            if (!CheckStageMotionOwnership((title, message) => CRecipeConfirmDialog.ShowWarning(title, message), "START"))
                return;
            var recipeFileText = GetSelectedRecipeFileText();
            var confirmMessage = $"현재 레시피 : {recipeFileText}\n" + DescribeManualShiftOffset(shiftRun) + "Start 하시겠습니까?";
            if (!CRecipeConfirmDialog.ShowConfirmation("공정 시작", confirmMessage))
            {
                return;
            }
            if (!CheckHeavyAlarmForOperation("START")) return;
            if (!CheckStageMotionOwnership((title, message) => CRecipeConfirmDialog.ShowWarning(title, message), "START"))
                return;

            if (_autoCycleState != EN_AUTO_CYCLE_STATE.Ready)
            {
                StatusMessage = "Semi Auto Run is already running or stopping.";
                return;
            }

            if (!IsManualStartEligible())
            {
                StatusMessage = "Main START is available in MANUAL mode only.";
                CRecipeConfirmDialog.ShowWarning("공정 시작 불가", "MAIN START는 MANUAL 모드에서만 사용할 수 있습니다.\nAUTO 모드는 Stage PC 요청을 대기합니다.");
                return;
            }

            var cycleCts = new CancellationTokenSource();
            var cycleCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _autoCycleCts = cycleCts;
            _autoCycleCompletion = cycleCompletion;
            SetAutoCycleState(EN_AUTO_CYCLE_STATE.Preparing);
            try
            {
                await WaitForInitialProcessModelPreparation(cycleCts.Token);
                await PrepareInitialProcess(applyShiftOffset: true, cancellationToken: cycleCts.Token, shiftRun: shiftRun);
                if (!IsManualStartEligible())
                {
                    StatusMessage = "Main START was canceled because AUTO mode was selected.";
                    return;
                }
                if (!CheckStageMotionOwnership((title, message) => CRecipeConfirmDialog.ShowWarning(title, message), "START"))
                    return;

                cycleCts.Token.ThrowIfCancellationRequested();
                if (!CheckHeavyAlarmForOperation("START")) return;
                using var approval = _manager.Interface().ProtectWindow.BeginManualEmission($"MAIN START · {recipeFileText}", cycleCts.Token);
                if (!IsManualStartEligible() || !CheckHeavyAlarmForOperation("START")) return;
                cycleCts.Token.ThrowIfCancellationRequested();
                SetAutoCycleState(EN_AUTO_CYCLE_STATE.Running);
                _stationManager.Start(cycleCts.Token);
                var finalStatus = await WaitForStationCycleFinished(cycleCts.Token);
                cycleCts.Token.ThrowIfCancellationRequested();
                if (finalStatus.State == EN_STATION_STATE.Alarm || finalStatus.SequenceState == EN_STATION_SEQUENCE.Error)
                {
                    StatusMessage = $"Semi Auto Run failed: {finalStatus.LastMessage}";
                    if (finalStatus.LastMessage.Contains("Glass 정보를 생성하지 못해", StringComparison.Ordinal))
                    {
                        CRecipeConfirmDialog.ShowWarning("공정 시작 불가", finalStatus.LastMessage);
                    }

                    return;
                }

                if (finalStatus.State == EN_STATION_STATE.Stopped || finalStatus.SequenceState == EN_STATION_SEQUENCE.Stop)
                {
                    StatusMessage = "Semi Auto Run stopped.";
                    return;
                }

                StatusMessage = IsSimulationEnvironment ? "Cycle completed in simulation mode." : "Cycle completed.";
                SetAutoCycleState(EN_AUTO_CYCLE_STATE.Ready);
                await RefreshCurrentScreen();
            }
            catch (OperationCanceledException)when (cycleCts.IsCancellationRequested)
            {
                StatusMessage = "Semi Auto Run was canceled by Stop.";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Semi Auto Run failed: {ex.Message}";
                var message = ex.Message.StartsWith("공정 시작에 실패했습니다.", StringComparison.Ordinal) ? ex.Message : $"공정 시작에 실패했습니다.\n{ex.Message}";
                CRecipeConfirmDialog.ShowWarning("공정 시작 오류", message);
            }
            finally
            {
                if (ReferenceEquals(_autoCycleCts, cycleCts))
                {
                    _autoCycleCts = null;
                }

                cycleCts.Dispose();
                if (_autoCycleState is not EN_AUTO_CYCLE_STATE.Stopping)
                {
                    SetAutoCycleState(EN_AUTO_CYCLE_STATE.Ready);
                }

                cycleCompletion.TrySetResult(true);
                if (ReferenceEquals(_autoCycleCompletion, cycleCompletion))
                {
                    _autoCycleCompletion = null;
                }
            }
        }

        private async Task StopCycle()
        {
            if (_operationMode == EN_SYSTEM_MODE.Auto && (_stationManager.StageRequests.IsRunning || _stationManager.StageRequests.NeedsCleanup))
            {
                StatusMessage = await _stationManager.StageRequests.StopAsync() ? "Stage sequence stopped. Switch MANUAL → AUTO to resume request monitoring." : "Stage operation is still stopping. Restart remains blocked.";
                StopCommand.NotifyCanExecuteChanged();
                await RefreshCurrentScreen();
                return;
            }

            if (!CanStopAutoCycle())
            {
                return;
            }

            SetAutoCycleState(EN_AUTO_CYCLE_STATE.Stopping);
            var cycleCts = _autoCycleCts;
            var cycleCompletion = _autoCycleCompletion;
            try
            {
                try
                {
                    _stationManager.Stop();
                }
                finally
                {
                    cycleCts?.Cancel();
                }

                await WaitForStationCycleFinished(AutoCycleStopTimeout);
                if (cycleCompletion is not null)
                {
                    await cycleCompletion.Task.WaitAsync(AutoCycleStopTimeout);
                }

                StatusMessage = "Cycle stopped.";
                SetAutoCycleState(EN_AUTO_CYCLE_STATE.Ready);
            }
            catch (TimeoutException)
            {
                StatusMessage = "Stop confirmation timed out. Start has been re-enabled. Verify station status before restarting.";
                SetAutoCycleState(EN_AUTO_CYCLE_STATE.Ready);
                _ = CompleteStopAfterTimeout(cycleCompletion);
            }
            catch (Exception ex)
            {
                SetAutoCycleState(EN_AUTO_CYCLE_STATE.Ready);
                StatusMessage = $"Cycle stop failed: {ex.Message}";
                MessageBox.Show(Application.Current?.MainWindow, $"정지 명령에 실패했습니다. Start는 다시 활성화됩니다. 재시작 전 장비 상태를 확인하세요.\n{ex.Message}", "정지 오류", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            if (_autoCycleState == EN_AUTO_CYCLE_STATE.Ready)
            {
                try
                {
                    await RefreshCurrentScreen();
                }
                catch (Exception ex)
                {
                    if (_autoCycleState == EN_AUTO_CYCLE_STATE.Ready)
                    {
                        StatusMessage = $"Cycle state updated, but screen refresh failed: {ex.Message}";
                    }
                }
            }
        }

        private async Task CompleteStopAfterTimeout(TaskCompletionSource<bool>? cycleCompletion)
        {
            try
            {
                await WaitForStationCycleFinished(CancellationToken.None);
                if (cycleCompletion is not null)
                {
                    await cycleCompletion.Task;
                }

                StatusMessage = "Cycle stop and termination confirmed.";
                SetAutoCycleState(EN_AUTO_CYCLE_STATE.Ready);
            }
            catch (Exception ex)
            {
                SetAutoCycleState(EN_AUTO_CYCLE_STATE.Ready);
                StatusMessage = $"Stop confirmation failed: {ex.Message}";
            }
            finally
            {
                try
                {
                    await RefreshCurrentScreen();
                }
                catch (Exception ex)
                {
                    StatusMessage = $"Stop confirmation completed, but screen refresh failed: {ex.Message}";
                }
            }
        }

        private async Task<ST_STATION_STATUS> WaitForStationCycleFinished(TimeSpan timeout)
        {
            using var timeoutCts = new CancellationTokenSource(timeout);
            try
            {
                return await WaitForStationCycleFinished(timeoutCts.Token);
            }
            catch (OperationCanceledException)when (timeoutCts.IsCancellationRequested)
            {
                throw new TimeoutException("Station sequence did not reach a terminal state within the timeout.");
            }
        }

        private async Task<ST_STATION_STATUS> WaitForStationCycleFinished(CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var status = _stationManager.GetStationStatus(CancellationToken.None).FirstOrDefault();
                if (IsStationCycleFinished(status))
                {
                    return status!;
                }

                await Task.Delay(200, cancellationToken);
            }
        }

        private static bool IsStationCycleFinished(ST_STATION_STATUS? status)
        {
            if (status is null)
            {
                return false;
            }

            if (status.SequenceState == EN_STATION_SEQUENCE.Ready)
            {
                return true;
            }

            return status.State is EN_STATION_STATE.Complete or EN_STATION_STATE.Stopped or EN_STATION_STATE.Alarm;
        }

        private void SetAutoCycleState(EN_AUTO_CYCLE_STATE state)
        {
            if (_autoCycleState == state)
            {
                return;
            }

            _autoCycleState = state;
            NotifyManualShiftOffset();
            RefreshOperationModeAccess();
            NotifyOperationCommandStates();
        }

        private void NotifyOperationCommandStates()
        {
            StartCommand.NotifyCanExecuteChanged();
            StopCommand.NotifyCanExecuteChanged();
            ToggleOperationModeCommand.NotifyCanExecuteChanged();
            InitializeAutoSequenceCommand.NotifyCanExecuteChanged();
        }

        private async Task SelectHead(object? parameter)
        {
            var headNo = parameter switch
            {
                int value => value,
                string text when int.TryParse(text, out var parsed) => parsed,
                ST_HEAD_PREVIEW head => head.HeadNo,
                _ => _selectedHeadNo
            };
            if (headNo <= 0)
            {
                return;
            }

            if (!IsHeadEnabled(headNo))
            {
                StatusMessage = $"HEAD {headNo:00} is disabled by H{headNo:00}_USE.";
                RefreshShellStatusItems();
                await RefreshCurrentScreen();
                return;
            }

            _selectedHeadNo = headNo;
            StatusMessage = $"HEAD {headNo:00} selected. Preview updated.";
            RefreshShellStatusItems();
            await RefreshCurrentScreen();
        }

        private bool CanSelectHeadParameter(object? parameter)
        {
            var headNo = parameter switch
            {
                int value => value,
                string text when int.TryParse(text, out var parsed) => parsed,
                ST_HEAD_PREVIEW head => head.HeadNo,
                _ => _selectedHeadNo
            };
            return headNo > 0 && IsHeadEnabled(headNo);
        }

        private bool IsHeadEnabled(int headNo)
        {
            if (headNo is < 1 or > 8)
            {
                return false;
            }

            try
            {
                var settings = _manager.Setting().LoadSection(EN_SETTING_TAB.Option, CancellationToken.None);
                return CScannerStatusSnapshotReader.IsHeadEnabled(settings, headNo);
            }
            catch (Exception exception)when (exception is InvalidDataException or IOException)
            {
                return true;
            }
        }

        private DispatcherTimer? _signalTimer;
        private void StartClock()
        {
            // Keep card feedback independent of scanner/recipe updates and of the AUTO control loop.
            _signalTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
            _signalTimer.Tick += (_, _) =>
            {
                if (_signalTimer is null || SelectedMenu.Menu != EN_MENU.Main || CurrentScreen?.MainOperating is not { } main)
                    return;
                try { main.RefreshSignalIndicators(); }
                catch (Exception error) { ReportMainLiveStatusError(error); }
            };
            _signalTimer.Start();

            var timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            timer.Tick += async (_, _) =>
            {
                try
                {
                    CurrentDateText = DateTime.Now.ToString("yyyy-MM-dd");
                    CurrentTimeText = DateTime.Now.ToString("HH:mm:ss");
                    if (_operationMode == EN_SYSTEM_MODE.Auto)
                    {
                        var requests = _stationManager.StageRequests;
                        // The sequence defers W400A until Process release. Do not grant manual
                        // access while the worker, signal cleanup or heavy recovery still owns it.
                        if (requests.CheckOpticAuto() && !requests.IsRunning && !requests.NeedsCleanup
                            && !_isAutoSequenceInitializing && !_heavyRecoveryBlocked)
                        {
                            ApplyOperationMode(EN_SYSTEM_MODE.Manual);
                            await RefreshCurrentScreen();
                            return;
                        }
                        var stage = requests.Status;
                        StatusMessage = $"AUTO / {stage.State}: {stage.Detail}";
                        StopCommand.NotifyCanExecuteChanged();
                    }

                    var nowTimestamp = Stopwatch.GetTimestamp();
                    var monitorRefreshInterval = MonitorDefaultRefreshInterval;
                    var shouldRefreshMonitorScreen = SelectedMenu.Menu == EN_MENU.Monitor && HasElapsed(_lastMonitorScreenRefreshTimestamp, nowTimestamp, monitorRefreshInterval);
                    var shouldRefreshRecipeOffsets = SelectedMenu.Menu == EN_MENU.Recipe && HasElapsed(_lastRecipeOffsetRefreshTimestamp, nowTimestamp, monitorRefreshInterval);
                    var shouldRefreshManualScannerStatus = SelectedMenu.Menu == EN_MENU.Manual && CurrentScreen.Manual is not null;
                    var shouldRefreshMainLiveStatus = SelectedMenu.Menu == EN_MENU.Main && HasElapsed(_lastMainLiveStatusRefreshTimestamp, nowTimestamp, MainLiveStatusRefreshInterval);
                    var shouldRefreshPmLifeStatus = SelectedMenu.Menu == EN_MENU.Pm && HasElapsed(_lastPmLifeStatusRefreshTimestamp, nowTimestamp, PmLifeStatusRefreshInterval);
                    if (shouldRefreshMonitorScreen)
                    {
                        _lastMonitorScreenRefreshTimestamp = nowTimestamp;
                        await RefreshMonitorLiveData();
                        return;
                    }

                    if (shouldRefreshRecipeOffsets)
                    {
                        _lastRecipeOffsetRefreshTimestamp = nowTimestamp;
                        if (_menus.TryGetValue(EN_MENU.Recipe, out var recipeMenu) && recipeMenu is CMenuRecipe recipe)
                            await recipe.RefreshSavedReviewOffsetPreview();
                        return;
                    }

                    if (shouldRefreshManualScannerStatus)
                    {
                        RefreshManualScannerStatus();
                        await RefreshSystemStatus();
                        return;
                    }

                    if (shouldRefreshMainLiveStatus)
                    {
                        _lastMainLiveStatusRefreshTimestamp = nowTimestamp;
                        await RefreshMainLiveStatus();
                        await RefreshSystemStatus();
                        return;
                    }

                    if (shouldRefreshPmLifeStatus)
                    {
                        _lastPmLifeStatusRefreshTimestamp = nowTimestamp;
                        await RefreshCurrentScreen();
                        return;
                    }

                    await RefreshSystemStatus();
                }
                catch (Exception exception)
                {
                    ReportClockTickError(exception);
                }
            };
            timer.Start();
        }

        private IReadOnlyDictionary<EN_MENU, CMenuBase> CreateMenus(
            CStationManager stationManager, 
            CInterfaceManager interfaceManager, 
            CMotionManager motionManager, 
            CAlarmManager alarmManager, 
            CInterLockManager interLockManager, 
            CManualScanFileBase manualScanFile, 
            CRecipeManager recipeManager, 
            CSettingManager settingManager, 
            CProductManager productManager, 
            CReviewManager reviewManager, 
            CAutomationScriptFileBase automationScriptFile
        )
        {
            string SelectSelectedRecipeId()
            {
                return _selectedRecipeId;
            }

            void SetMainStatusMessage(string message)
            {
                StatusMessage = message;
            }

            int SelectSelectedHeadNo()
            {
                return _selectedHeadNo;
            }

            string SelectSelectedManualSettingName()
            {
                return _selectedManualSettingName;
            }

            void SetSelectedManualSettingName(string value)
            {
                _selectedManualSettingName = value;
            }

            void SetManualStatusMessage(string message)
            {
                StatusMessage = message;
            }

            string SelectSelectedRecipeId2()
            {
                return _selectedRecipeId;
            }

            void SetSelectedRecipeId(string value)
            {
                SetAppliedRecipeId(NormalizeRecipeId(value));
                NotifyManualShiftOffset();
            }

            string SelectViewRecipeId()
            {
                return _viewRecipeId;
            }

            void SetViewRecipeId(string value)
            {
                _viewRecipeId = NormalizeRecipeId(value);
            }

            global::Drilling.UI.Menu.Menus.CMenuRecipe? SelectRecipe()
            {
                return CurrentScreen.Recipe;
            }

            string SelectSelectedRecipeCategory()
            {
                return _selectedRecipeCategory;
            }

            void SetSelectedRecipeCategory(string value)
            {
                _selectedRecipeCategory = value;
            }

            void SetRecipeStatusMessage(string message)
            {
                StatusMessage = message;
            }

            void ShowRecipeLoadingScreen(global::Drilling.UI.Menu.Menus.EN_MENU menu, string title)
            {
                CurrentScreen = CreateLoadingScreen(menu, title);
            }

            string SelectSelectedSettingTab()
            {
                return _selectedSettingTab;
            }

            void SetSelectedSettingTab(string value)
            {
                _selectedSettingTab = value;
            }

            string SelectSelectedSettingGroup()
            {
                return _selectedSettingGroup;
            }

            void SetSelectedSettingGroup(string value)
            {
                _selectedSettingGroup = value;
            }

            global::Drilling.UI.Menu.Menus.CMenuSetting? SelectSetting()
            {
                return CurrentScreen.Setting;
            }

            void SetSettingStatusMessage(string message)
            {
                StatusMessage = message;
            }

            void ShowSettingLoadingScreen(global::Drilling.UI.Menu.Menus.EN_MENU menu, string title)
            {
                CurrentScreen = CreateLoadingScreen(menu, title);
            }

            void SetAlarmStatusMessage(string message)
            {
                StatusMessage = message;
            }

            string SelectSelectedRecipeId3()
            {
                return _selectedRecipeId;
            }

            string SelectSelectedMonitorTab()
            {
                return _selectedMonitorTab;
            }

            void SetSelectedMonitorTab(string value)
            {
                _selectedMonitorTab = NormalizeMonitorTab(value);
            }

            void SetMonitorStatusMessage(string message)
            {
                StatusMessage = message;
            }

            bool CanExecuteMonitorWriteCommand()
            {
                return _operationMode == EN_SYSTEM_MODE.Manual;
            }

            string SelectSelectedRecipeId4()
            {
                return _selectedRecipeId;
            }

            void SetReviewStatusMessage(string message)
            {
                StatusMessage = message;
            }

            void RefreshMenuAccessAfterReview()
            {
                _ = RefreshCurrentScreen();
            }

            string SelectSelectedRecipeId5()
            {
                return _selectedRecipeId;
            }

            void SetCorrectionStatusMessage(string message)
            {
                StatusMessage = message;
            }

            var correctionMenu = new CMenuCorrection(
                _manager.ReviewResultFile(), 
                _manager.ReviewOffsetFile(), 
                reviewManager, 
                recipeManager, 
                settingManager, 
                SelectSelectedRecipeId5, 
                SetCorrectionStatusMessage, 
                RefreshCurrentScreen, 
                interfaceManager, 
                new Drilling.File.Correction.CAlignOffsetLogFile(_manager.ConfigRoot),
                _manager,
                new Drilling.File.Script.CAutomation1ScriptFile(Path.Combine(Directory.GetParent(Path.GetFullPath(_manager.ConfigRoot))!.FullName, "Data", "Script", "DefaultOffset"))
            );
            bool IsCorrectionMenuItem(CMenuItem menu)
            {
                return menu.Menu == EN_MENU.Correction;
            }

            void OpenCorrectionReview()
            {
                if (!CanAccessMenu(EN_MENU.Correction)) return;
                SelectedMenu = Menus.First(IsCorrectionMenuItem);
                if (SelectedMenu.Menu == EN_MENU.Correction)
                    correctionMenu.SelectTabCommand.Execute("REVIEW");
            }

            var reviewMenu = new CMenuReview(
                reviewManager, 
                recipeManager, 
                stationManager, 
                productManager, 
                SelectSelectedRecipeId4, 
                SetReviewStatusMessage, 
                RefreshMenuAccessAfterReview, 
                ApplyMenuAccessForOperationMode, 
                interfaceManager, 
                settingManager, 
                OpenCorrectionReview
            );
            CMenuBase[] menus = [
                new CMenuMain(stationManager, interfaceManager, _manager.Automation(), recipeManager, settingManager, reviewManager, SelectSelectedRecipeId, SetMainStatusMessage, RefreshCurrentScreen, _manager.PowerMeasure), 
                new CMenuManual(
                _manager, 
                manualScanFile, 
                automationScriptFile, 
                SelectSelectedHeadNo, 
                SelectSelectedRecipeId2, 
                SelectSelectedManualSettingName, 
                SetSelectedManualSettingName, 
                SelectHeadCommand, 
                SetManualStatusMessage, 
                RefreshShellStatusItems, 
                RefreshCurrentScreen, 
                ReadShiftOffset,
                BeginManualShiftOffset,
                FinishManualShiftOffset
            ), 
                new CMenuRecipe(
                recipeManager, 
                settingManager, 
                SelectSelectedRecipeId2, 
                SetSelectedRecipeId, 
                SelectViewRecipeId, 
                SetViewRecipeId, 
                SelectSelectedRecipeCategory, 
                SetSelectedRecipeCategory, 
                SelectRecipe, 
                SetRecipeStatusMessage, 
                ShowRecipeLoadingScreen, 
                RefreshShellStatusItems,
                RefreshRecipeScreen,
                _manager.ReviewOffsetFile()
            ),
                new CMenuSetting(
                settingManager, 
                SelectSelectedSettingTab, 
                SetSelectedSettingTab, 
                SelectSelectedSettingGroup, 
                SetSelectedSettingGroup, 
                SelectSetting, 
                SetSettingStatusMessage, 
                ShowSettingLoadingScreen, 
                RefreshShellStatusItems, 
                RefreshCurrentScreen
            ), 
                new CMenuAlarm(alarmManager, stationManager, SetAlarmStatusMessage, RefreshShellStatusItems, RefreshCurrentScreen, _manager.Log().LogDirectory), 
                new CMenuMonitor(
                interfaceManager, 
                motionManager, 
                interLockManager, 
                productManager, 
                recipeManager, 
                settingManager, 
                _manager.ReviewOffsetFile(),
                SelectSelectedRecipeId3, 
                SelectSelectedMonitorTab, 
                SetSelectedMonitorTab, 
                SetMonitorStatusMessage, 
                RefreshShellStatusItems, 
                RefreshCurrentScreen, 
                CanExecuteMonitorWriteCommand, 
                _manager.Log().LogDirectory,
                powerConfigRoot: _manager.ConfigRoot,
                onPowerLogWarning: CRecipeConfirmDialog.PostPowerLogWarning
            ), 
                correctionMenu, 
                new CMenuPm(interfaceManager, recipeManager, settingManager, _manager.Log(), SelectSelectedRecipeId, GetPMLockStatus)
            ];
            global::Drilling.UI.Menu.Menus.EN_MENU SelectMenu(global::Drilling.UI.Menu.Menus.CMenuBase menu)
            {
                return menu.Menu;
            }

            correctionMenu.ConfigureReview(reviewMenu);
            reviewMenu.SampleReviewBlockReason = () => _operationMode != EN_SYSTEM_MODE.Manual
                ? "MANUAL 모드에서만 검사할 수 있습니다."
                : _pmLockStatus.IsLocked ? "PM 잠금을 해제한 후 검사하세요."
                : correctionMenu.ManualInspection.BlocksNavigation ? "검사·이동 또는 보정 저장이 끝난 후 다시 시도해 주세요."
                : correctionMenu.ManualInspection.IsRefreshingData ? "검사 데이터가 갱신 중입니다. 갱신된 내용을 확인한 후 다시 시도해 주세요."
                : correctionMenu.ManualInspection.IsBusy ? "다른 작업이 끝난 후 다시 시도해 주세요."
                : correctionMenu.DefaultOffset.IsBusy ? "Default Offset 작업이 진행 중입니다."
                : TryGetManualOperationBlocker(out var blocker) ? blocker : null;
            correctionMenu.ManualInspectionBlockReason = () => _operationMode != EN_SYSTEM_MODE.Manual
                ? "MANUAL 모드에서만 Manual Inspection을 실행할 수 있습니다."
                : _pmLockStatus.IsLocked ? "PM 잠금을 해제한 후 실행하세요."
                : _autoCycleState != EN_AUTO_CYCLE_STATE.Ready ? "MAIN Cycle이 진행 중입니다." : null;
            foreach (var menu in menus)
                menu.OperationAllowed = CheckHeavyAlarmForOperation;
            reviewMenu.OperationAllowed = CheckHeavyAlarmForOperation;
            menus.OfType<CMenuMonitor>().Single().OpticBatchBlockReason = () =>
                _preparingAutoTasks || _isAutoSequenceInitializing || _operationMode != EN_SYSTEM_MODE.Manual
                    ? "MANUAL 모드에서만 실행할 수 있습니다."
                    : _pmLockStatus.IsLocked ? "PM LOCK"
                    : _heavyRecoveryBlocked || _alarmManager.CurAlarm.Any(row => row.Severity == EN_ALARM_LEVEL.Critical)
                        ? "HEAVY 알람"
                        : TryGetManualOperationBlocker(out var reason) ? reason : null;
            var mainStatus = menus.OfType<CMenuMain>().Single();
            var ptw = interfaceManager.ProtectWindow;
            ptw.IsManual = () => _operationMode == EN_SYSTEM_MODE.Manual && !_preparingAutoTasks &&
                !_isAutoSequenceInitializing && !_pmLockStatus.IsLocked && !_heavyRecoveryBlocked &&
                !_alarmManager.CurAlarm.Any(row => row.Severity == EN_ALARM_LEVEL.Critical);
            ptw.ConfirmManual = operation =>
            {
                bool Confirm()
                {
                    if (ptw.IsManual() != true) return false;
                    var confirmed = CRecipeConfirmDialog.ConfirmProtectWindow("경고 · 보호윈도우 예외",
                        $"보호윈도우가 없습니다 (WF140 = 0).\n\n{operation}\n\n레이저가 실제로 출사될 수 있습니다. 설비 안전 절차와 작업 구역을 확인하셨습니까?\n이번 작업에 한해 보호윈도우 예외를 적용합니다.",
                        "이번 작업 승인");
                    QueueStationStateLog("PROTECT_WINDOW", confirmed ? "MANUAL_APPROVED" : "MANUAL_DENIED", operation);
                    return confirmed;
                }
                var ui = System.Windows.Application.Current?.Dispatcher;
                return ui is not null && !ui.HasShutdownStarted && (ui.CheckAccess() ? Confirm() : ui.Invoke(Confirm));
            };
            mainStatus.ProtectWindow.CanCount = () => ptw.IsManual() && !ptw.Confirming && !OpticCommandBusy &&
                _autoCycleState == EN_AUTO_CYCLE_STATE.Ready && !_stationManager.StageRequests.IsRunning &&
                !TryGetManualOperationBlocker(out _);
            var manual = menus.OfType<CMenuManual>().Single();
            manual.OperationAllowed = operation => !_preparingAutoTasks && CheckHeavyAlarmForOperation(operation);
            manual.ControllerAxesBusyChanged += ApplyMenuAccessForOperationMode;
            manual.ConfigureAutomationStatusReader(mainStatus.ReadAutomationControllerStatusSnapshot);
            manual.MotionAuxZeroAllowed = () => _operationMode == EN_SYSTEM_MODE.Manual && !_pmLockStatus.IsLocked
                && !TryGetManualOperationBlocker(out _);
            return menus.ToDictionary(SelectMenu);
        }

        private static CScreenViewModel CreateLoadingScreen(EN_MENU menu, string title)
        {
            return new CScreenViewModel(menu, title, "Loading screen state.", [], []);
        }

        private void SetAppliedRecipeId(string recipeId)
        {
            if (_selectedRecipeId.Equals(recipeId, StringComparison.OrdinalIgnoreCase)) return;
            _selectedRecipeId = recipeId;

            // @화면 [Recipe] VIEW 이동은 제외한다. SELECT 또는 활성 Recipe 이름 변경 시
            // 이전 화면과 진행 중인 Build가 새 선택을 덮어쓰지 않도록 함께 무효화한다.
            RestartScreenBuild();
            _screenCache.Clear();
            if (_menus.TryGetValue(EN_MENU.Correction, out var correction) && correction is CMenuCorrection menu)
                menu.OnAppliedRecipeChanged();
        }

        private string GetHeaderRecipeId(ST_SYSTEM_STATUS status)
        {
            return string.IsNullOrWhiteSpace(_selectedRecipeId) ? status.CurrentRecipeId : _selectedRecipeId;
        }

        private void SyncSelectedManualSettingFromScreen()
        {
            var settingName = CurrentScreen.Manual?.LoadedSettingName?.Trim() ?? "";
            if (!string.IsNullOrWhiteSpace(settingName))
            {
                _selectedManualSettingName = settingName;
            }
        }

        private void SyncSelectedSettingSelectionFromScreen()
        {
            if (CurrentScreen.Setting is null)
            {
                return;
            }

            _selectedSettingTab = CurrentScreen.Setting.SelectedTab;
            _selectedSettingGroup = CurrentScreen.Setting.SelectedGroup;
        }

        private string GetSelectedRecipeFileText()
        {
            if (CurrentScreen.Recipe is not null)
            {
                return CurrentScreen.Recipe.RecipeSelectionSummaryText;
            }

            return string.IsNullOrWhiteSpace(_selectedRecipeId) ? "-" : $"{_selectedRecipeId}.csv";
        }

        private static string NormalizeRecipeId(string value)
        {
            return CRecipeId.FromName(value);
        }

        private IReadOnlyList<ST_HEADER_STATUS_ITEM> CreateMonitorFooterStatusItems()
        {
            return _selectedMonitorTab switch
            {
                "XPS" => [new("SCREEN", "MONITOR / SCANNER TILT", "SIM"), new("AXIS", "Selected Axis GX", "SIM"), new("SIM", "Simulation PASS", "ONLINE")],
                "LASER" => [new("SCREEN", "MONITOR / LASER/POWERMETER", "SIM"), new("LASER", "Laser SAFE", "ONLINE"), new("SIM", "Simulation PASS", "ONLINE")],
                "ATTENUATOR" => [new("SCREEN", "MONITOR / ATTENUATOR", "SIM"), new("POSITION", "Position 55.000", "WARN"), new("SIM", "Simulation PASS", "ONLINE")],
                "BET" => [new("SCREEN", "MONITOR / BET", "SIM"), new("BET", "MAG 1.000 / DIV 1.000", "ONLINE"), new("SIM", "Simulation PASS", "ONLINE")],
                "POWER METER" => [new("SCREEN", "MONITOR / POWERMETER", "SIM"), new("POWER", "Power Meter", "ONLINE"), new("SIM", "Simulation PASS", "ONLINE")],
                "PICO MOTOR" => [new("SCREEN", "MONITOR / DOE TILT", "SIM"), new("MOTOR", "PicoMotor", "ONLINE"), new("SIM", "Simulation PASS", "ONLINE")],
                "PRODUCT" => [new("SCREEN", "MONITOR / PRODUCT", "SIM"), new("PRODUCT", "Product Tracking", "ONLINE"), new("SIM", "Simulation PASS", "ONLINE")],
                "MELSEC" => [new("SCREEN", "MONITOR / MELSEC", "SIM"), new("PLC", "Read / Write Map", "WARN"), new("SIM", "Simulation PASS", "ONLINE")],
                "COORDINATE VIEWER" => [new("SCREEN", "MONITOR / COORDINATE VIEWER", "SIM"), new("VIEWER", "Coordinate Viewer", "SIM"), new("SIM", "Simulation PASS", "ONLINE")],
                _ => [new("SCREEN", $"MONITOR / {_selectedMonitorTab}", "SIM"), new("CONTROL", "Status Monitor", "WARN"), new("SIM", "Simulation PASS", "ONLINE")]
            };
        }

        private static string NormalizeMonitorTab(string tab)
        {
            var normalized = string.IsNullOrWhiteSpace(tab) ? "PRODUCT" : tab.Trim().ToUpperInvariant();
            return normalized switch
            {
                "ATT" => "ATTENUATOR",
                "MOTOR" or "XPS" or "SCANNERTILT" or "SCANNER TILT" or "SCANNER_TILT" => "XPS",
                "POWER" or "POWERMETER" or "POWER_METER" or "POWER METER" or "LASER/POWERMETER" => "LASER",
                "PICO" or "PICOMOTOR" or "PICO_MOTOR" or "DOETILT" or "DOE TILT" or "DOE_TILT" => "PICO MOTOR",
                "COORDINATE" or "COORDINATEVIEWER" or "COORDINATE_VIEWER" => "COORDINATE VIEWER",
                "LASER" or "ATTENUATOR" or "BET" or "PICO MOTOR" or "PRODUCT" or "MELSEC" or "COORDINATE VIEWER" or "LOG VIEWER" => normalized,
                _ => "PRODUCT"
            };
        }

        private static ST_SYSTEM_STATUS CreateFallbackST_SYSTEM_STATUS()
        {
            return new ST_SYSTEM_STATUS(
                "DRILL_A01", 
                EN_SYSTEM_MODE.Auto, 
                EN_ALARM_STATE.Clear, 
                EN_PM_LOCK_STATE.Released, 
                [
                new(EN_EQP_MODULE.WonikCtrl, EN_COMM_STATE.Simulation), 
                new(EN_EQP_MODULE.Vision, EN_COMM_STATE.Simulation), 
                new(EN_EQP_MODULE.Automation1, EN_COMM_STATE.Simulation), 
                new(EN_EQP_MODULE.Motion, EN_COMM_STATE.Simulation), 
                new(EN_EQP_MODULE.TalonLaser, EN_COMM_STATE.Simulation), 
                new(EN_EQP_MODULE.Attenuator, EN_COMM_STATE.Simulation), 
                new(EN_EQP_MODULE.Bet, EN_COMM_STATE.Simulation)
            ]
            );
        }

        private static IReadOnlyList<ST_DEVICE_COMM_STATUS> NormalizeCommunicationStatuses(IReadOnlyList<ST_DEVICE_COMM_STATUS> modules)
        {
            global::Drilling.Common.Interface.ST_DEVICE_COMM_STATUS SelectItem(global::Drilling.Common.Interface.EN_EQP_MODULE module)
            {
                bool MatchesItem(global::Drilling.Common.Interface.ST_DEVICE_COMM_STATUS status)
                {
                    return status.Module == module;
                }

                return modules.FirstOrDefault(MatchesItem) ?? new ST_DEVICE_COMM_STATUS(module, EN_COMM_STATE.Offline);
            }

            return Enum.GetValues<EN_EQP_MODULE>().Select(SelectItem).ToArray();
        }

        private ST_HEADER_STATUS_ITEM ModuleHeader(ST_SYSTEM_STATUS status, EN_EQP_MODULE module)
        {
            var moduleStatuses = GetModuleCommunicationStatuses(module);
            if (moduleStatuses.Count == 0)
            {
                var fallbackConnection = status.GetModule(module).ConnectionState;
                var fallbackValue = ConnectionStateValue(fallbackConnection);
                return new ST_HEADER_STATUS_ITEM(ModuleDisplayName(module), fallbackValue, fallbackValue);
            }

            return ST_HEADER_STATUS_ITEM.FromInterfaces(ModuleDisplayName(module), moduleStatuses,
                new CButtonCommand(_ => ShowModuleStatusPopup(module)));
        }

        private IReadOnlyList<ST_INTERFACE_COMM_STATUS> GetModuleCommunicationStatuses(EN_EQP_MODULE module)
        {
            bool ShouldIncludeItem(global::Drilling.Common.Interface.ST_INTERFACE_COMM_STATUS status)
            {
                return status.Module == module;
            }

            int SelectNumber(global::Drilling.Common.Interface.ST_INTERFACE_COMM_STATUS status)
            {
                return status.Number;
            }

            string SelectNickName(global::Drilling.Common.Interface.ST_INTERFACE_COMM_STATUS status)
            {
                return status.NickName;
            }

            return _interfaceCommStatuses.Where(ShouldIncludeItem).OrderBy(SelectNumber).ThenBy(SelectNickName, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private void ShowModuleStatusPopup(EN_EQP_MODULE module)
        {
            var moduleStatuses = GetModuleCommunicationStatuses(module);
            if (moduleStatuses.Count == 0)
            {
                return;
            }

            var dialog = new CInterfaceStatusDialog(ModuleDisplayName(module), moduleStatuses);
            var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? Application.Current.MainWindow;
            if (owner is not null && !ReferenceEquals(owner, dialog))
            {
                dialog.Owner = owner;
            }

            dialog.ShowDialog();
        }

        private static string ModuleDisplayName(EN_EQP_MODULE module)
        {
            return module switch
            {
                EN_EQP_MODULE.WonikCtrl => "WONIK CTRL",
                EN_EQP_MODULE.Vision => "VISION",
                EN_EQP_MODULE.Automation1 => "AUTOMATION",
                EN_EQP_MODULE.Motion => "SCANNER TILT",
                EN_EQP_MODULE.TalonLaser => "LASER",
                EN_EQP_MODULE.Attenuator => "ATT",
                EN_EQP_MODULE.Bet => "BET",
                EN_EQP_MODULE.PowerMeter => "POWERMETER",
                EN_EQP_MODULE.PicoMotor => "DOE TILT",
                EN_EQP_MODULE.Melsec => "MELSEC",
                _ => module.ToString().ToUpperInvariant()};
        }

        private static string ConnectionStateValue(EN_COMM_STATE state)
        {
            return state switch
            {
                EN_COMM_STATE.Online => "ONLINE",
                EN_COMM_STATE.Offline => "OFFLINE",
                _ => "SIMULATION"
            };
        }

        private static string OperationModeValue(EN_SYSTEM_MODE mode)
        {
            return mode switch
            {
                EN_SYSTEM_MODE.Auto => "Auto",
                EN_SYSTEM_MODE.Manual => "Manual",
                _ => "Simulation"
            };
        }

        private static string OperationModeHeaderValue(EN_SYSTEM_MODE mode, bool isSimulationEnvironment)
        {
            var modeText = OperationModeValue(mode);
            return isSimulationEnvironment ? $"{modeText}\n(Simulation)" : modeText;
        }

        private static string OperationModeState(bool isSimulationEnvironment)
        {
            return isSimulationEnvironment ? "SIMULATION" : "ONLINE";
        }

        private static string AlarmStateValue(EN_ALARM_STATE state)
        {
            return state == EN_ALARM_STATE.Occur ? "OCCUR" : "CLEAR";
        }

        private static string GetMenuDisplayName(EN_MENU menu)
        {
            return menu switch
            {
                EN_MENU.Main => "MAIN",
                EN_MENU.Manual => "MANUAL",
                EN_MENU.Recipe => "RECIPE",
                EN_MENU.Setting => "SETTING",
                EN_MENU.Alarm => "ALARM",
                EN_MENU.Monitor => "MONITOR",
                EN_MENU.Review => "REVIEW",
                EN_MENU.Correction => "CORRECTION",
                EN_MENU.Pm => "PM",
                EN_MENU.Exit => "EXIT",
                _ => menu.ToString()};
        }
#endregion

#region Alarm
        private Task EnsureHeavyAlarmRecovery() => _heavyAlarmRecoveryTask is { IsCompleted: false } running ? running : _heavyAlarmRecoveryTask = RecoverHeavyAlarm();
        private CButtonCommand HeaderAlarmResetCommand => _headerAlarmResetCommand ??= new(_ => ShowAlarmPopup());

        private bool CheckHeavyAlarmForOperation(string operation)
        {
            if (_pmLockStatus.IsLocked)
            {
                StatusMessage = $"PM LOCK으로 {operation} 동작이 차단되었습니다.";
                CRecipeConfirmDialog.ShowWarning("PM LOCK", "PM UNLOCK 후 장비를 조작해 주세요.");
                return false;
            }
            if (!_heavyRecoveryBlocked && !_alarmManager.CurAlarm.Any(row => row.Severity == EN_ALARM_LEVEL.Critical))
                return true;
            StatusMessage = $"HEAVY 알람으로 {operation} 동작이 차단되었습니다.";
            ShowAlarmPopup();
            return false;
        }

        internal void AttachStartupAlarm(Window main)
        {
            // @화면 [시작] Main이 표시되기 전에 발생한 알람도 Main 위에 유지하고 함께 닫는다.
            if (_alarmPopup is not { Owner: null, IsVisible: true } popup) return;
            popup.Owner = main;
            if (popup.WindowState != WindowState.Minimized) popup.Activate();
        }

        private void ShowAlarmPopup()
        {
            if (_alarmPopup is { } open)
            {
                open.Panel.Refresh();
                if (open.WindowState == WindowState.Minimized)
                    open.WindowState = WindowState.Normal;
                open.Activate();
                return;
            }

            var panel = new CAlarmPopupPanel(_alarmManager, ConfirmHeaderAlarmReset);
            panel.SetRecoveryStatus(_alarmRecoveryStatus);
            var window = new CAlarmPopupDialog(panel);
            if (Application.Current?.MainWindow is { IsVisible: true } owner)
                window.Owner = owner;
            _alarmPopup = window;
            window.Closed += (_, _) => _alarmPopup = null;
            window.Show();
        }

        private async Task ConfirmHeaderAlarmReset()
        {
            if (_isHeaderAlarmResetRunning)
                return;
            _isHeaderAlarmResetRunning = true;
            try
            {
                if (!CRecipeConfirmDialog.ShowConfirmation("ALARM RESET", "현재 발생한 알람을 RESET하시겠습니까?", "RESET", useDangerStyle: true))
                    return;
                if (_heavyAlarmRecoveryTask is { IsCompleted: false } pending)
                    await pending;
                if (_heavyRecoveryBlocked)
                    await EnsureHeavyAlarmRecovery();
                if (_heavyRecoveryBlocked)
                    return;
                await ((CMenuAlarm)_menus[EN_MENU.Alarm]).ResetAlarmAsync();
                _alarmPopup?.Panel.Refresh();
            }
            finally
            {
                _isHeaderAlarmResetRunning = false;
            }
        }

        private void SetAlarmRecoveryStatus(string text)
        {
            _alarmRecoveryStatus = text;
            _alarmPopup?.Panel.SetRecoveryStatus(text);
        }

        private async Task RecoverHeavyAlarm()
        {
            // @알람 [알람] HEAVY복구 - 진행 동작을 모두 취소하고 우리 Handshake OFF를 확인한 뒤에만 MANUAL 재시작을 허용한다.
            var stageRequest = _stationManager.StageRequests;
            var cleanupScenario = _operationMode == EN_SYSTEM_MODE.Auto
                && (stageRequest.IsRunning || stageRequest.NeedsCleanup || stageRequest.Status.State == "ERROR")
                ? stageRequest.Status.Scenario : null;
            _heavyRecoveryBlocked = true;
            SetAlarmRecoveryStatus("HEAVY · 진행 동작 정지 및 우리 측 Handshake OFF 확인 중");
            try
            {
                _autoCycleCts?.Cancel();
                var failures = new List<Exception>();
                async Task Stop(Func<Task> action)
                {
                    try
                    {
                        await action();
                    }
                    catch (Exception error)
                    {
                        failures.Add(error);
                    }
                }

                // Request every cancellation before awaiting any one driver. Always observe all stop tasks.
                var menuStops = _menus.Values.Select(async menu => await menu.StopForHeavyAlarm()).ToArray();
                await Stop(async () =>
                {
                    if (!await _stationManager.StageRequests.StopAsync())
                        throw new InvalidOperationException("Stage 시퀀스의 정지가 아직 확인되지 않았습니다.");
                });
                if (_stationManager.ManualMofStatus is { IsRunning: true } or { RequiresStop: true })
                    await Stop(_stationManager.StopManualMofAsync);
                if (_stationManager.ManualMofStatus.RequiresStop)
                    failures.Add(new InvalidOperationException("Manual MOF 정지가 확인되지 않았습니다."));
                if (_autoCycleCompletion is { } cycle)
                    await Stop(async () =>
                    {
                        _stationManager.Stop();
                        await cycle.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    });
                await Stop(() => Task.WhenAll(menuStops));
                _reviewManager.Stop();
                await Stop(async () =>
                {
                    var until = DateTimeOffset.UtcNow.AddSeconds(15);
                    while (_reviewManager.SequenceState is EN_REVIEW_SEQUENCE_STATE.Running or EN_REVIEW_SEQUENCE_STATE.Stopping || _interfaceManager.StageReviewSequences.HasRunningSession)
                    {
                        if (DateTimeOffset.UtcNow >= until)
                            throw new TimeoutException("Review/Stage 공통 동작 정지 확인 시간 초과");
                        await Task.Delay(50);
                    }
                });
                if (failures.Count > 0)
                    throw new AggregateException("동작 정지 확인 실패", failures);
                await _interfaceManager.StageReviewSequences.RecoverIdleCleanup();
                await CHandshakeOutputReset.Reset(_interfaceManager, scenario: cleanupScenario);
                // Stage-request AUTO also sets Station=Process; it has no legacy _autoCycleCompletion.
                // Synchronize the stopped station only after every worker and output cleanup succeeded.
                _stationManager.Stop();
                var stationStopDeadline = DateTimeOffset.UtcNow.AddSeconds(15);
                while (!_stationManager.GetStationStatus().All(station => station.State == EN_STATION_STATE.Stopped && station.SequenceState == EN_STATION_SEQUENCE.Ready))
                {
                    if (DateTimeOffset.UtcNow >= stationStopDeadline)
                        throw new TimeoutException("Station 정지 상태 복귀 확인 시간 초과");
                    await Task.Delay(20);
                }
                _heavyRecoveryBlocked = false;
                SetAlarmRecoveryStatus("HEAVY · 동작 정지 / Handshake OFF 확인 완료 · MANUAL");
            }
            catch (Exception error)
            {
                SetAlarmRecoveryStatus("정지 또는 Handshake OFF 확인 실패 · 재시작 차단: " + error.Message);
                try
                {
                    _manager.Log().WriteStationState("PROCESS", "ALARM", "HEAVY_ALARM_RECOVERY", error.Message);
                }
                catch (Exception logError)
                {
                    System.Diagnostics.Trace.TraceError(logError.ToString());
                }
            }
            finally
            {
                _operationMode = EN_SYSTEM_MODE.Manual;
                FinishOpticAuto();
                _systemStatus = _systemStatus with
                {
                    OperationMode = EN_SYSTEM_MODE.Manual
                };
                SetAutoCycleState(EN_AUTO_CYCLE_STATE.Ready);
                RefreshOperationModeAccess();
                OnPropertyChanged(nameof(IsManualShiftOffsetVisible));
                RefreshShellStatusItems();
                StopCommand.NotifyCanExecuteChanged();
            }
        }

        private void OnCurrentAlarmsChanged()
        {
            if (_alarmDispatcher.HasShutdownStarted || Interlocked.Exchange(ref _alarmRefreshQueued, 1) != 0)
                return;
            _alarmDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                Interlocked.Exchange(ref _alarmRefreshQueued, 0);
                var snapshot = _alarmManager.GetCurrentSnapshot();
                _systemStatus = _systemStatus with
                {
                    AlarmState = snapshot.Rows.Count > 0 ? EN_ALARM_STATE.Occur : EN_ALARM_STATE.Clear
                };
                RefreshShellStatusItems();
                var currentHeavy = snapshot.Rows.Where(row => row.Severity == EN_ALARM_LEVEL.Critical).Select(row => (row.Code, row.OccurredAt)).ToHashSet();
                _heavyOccurrences.IntersectWith(currentHeavy);
                var newHeavy = false;
                foreach (var occurrence in currentHeavy)
                    if (_heavyOccurrences.Add(occurrence))
                        newHeavy = true;
                _alarmPopup?.Panel.Refresh();
                if (_alarmNavigation.ShouldNavigate(snapshot))
                    ShowAlarmPopup();
                if (newHeavy)
                    _ = EnsureHeavyAlarmRecovery();
                if (SelectedMenu.Menu == EN_MENU.Alarm)
                    _ = RefreshCurrentScreen();
            }));
        }
#endregion

#region ProtectWindow
        public void StartProtectWindowRequestNotice(Window owner)
        {
            _protectWindowNotice?.Dispose();
            _protectWindowNotice = new(_interfaceManager, owner);
            _protectWindowNotice.Start();
        }
#endregion

#region StageRequests
        private ST_STAGE_TPM_ACTIONS CreateAutoPowerActions()
        {
            CPowerMeasureRun? run = null;
            return new(async token =>
            {
                if (run is not null) await run.DisposeAsync().ConfigureAwait(false);
                var recipe = await _recipeManager.RefreshRecipe(_selectedRecipeId, token).ConfigureAwait(false) ?? throw new InvalidOperationException("선택된 Recipe가 없습니다.");
                run = Drilling.File.PowerTable.CPowerTableFile.CreateRun(_manager, recipe, CPowerMeasureRun.AutoTargets(_manager.Setting()), automatic: true,
                    onLogWarning: CRecipeConfirmDialog.PostPowerLogWarning);
                await run.Prepare(token).ConfigureAwait(false);
            }, token => (run ?? throw new InvalidOperationException("TPM 준비가 필요합니다.")).Measure(token),
               token => (run ?? throw new InvalidOperationException("TPM 측정이 필요합니다.")).Save(token),
               async () => { if (run is not null) await run.DisposeAsync().ConfigureAwait(false); });
        }

        private Guid? _autoReviewZeroLineRunId;
        private ST_STAGE_REVIEW_ACTIONS CreateAutoReviewActions()
        {
            void RaiseDuplicateSourceAlarm(CReviewOffsetDuplicateSourceException duplicate)
            {
                _alarmManager.SetAlarm("AUTO_REVIEW_OFFSET_DUPLICATE_SOURCE");
                _manager.Log().WriteStationState(
                    "REVIEW",
                    "ALARM",
                    "AUTO_REVIEW_OFFSET_DUPLICATE_SOURCE",
                    duplicate.Message);
            }

            _autoFineReview ??= new(
                _reviewManager,
                _manager.ReviewOffsetFile(),
                CreateStageReviewInput,
                simulationMeasurement: null,
                duplicateSourceDetected: RaiseDuplicateSourceAlarm);
            return new(_autoFineReview.Prepare, async token =>
            {
                try
                {
                    await _autoFineReview.Measure(token).ConfigureAwait(false);
                }
                catch (InvalidDataException) when (_autoReviewZeroLineRunId is not null && _autoFineReview.FollowUpInspectionCompleted)
                {
                    // A saved diagnostic NG is a completed inspection, not a request
                    // to repeat or to correct. Preserve the quality alarm after clearing it.
                    await _stationManager.CompleteZeroLineFollowUp(_autoReviewZeroLineRunId.Value, token).ConfigureAwait(false);
                    _autoReviewZeroLineRunId = null;
                    throw;
                }
            }, async token =>
            {
                await _autoFineReview.Save(token).ConfigureAwait(false);
                if (_autoReviewZeroLineRunId is { } runId)
                {
                    await _stationManager.CompleteZeroLineFollowUp(runId, token).ConfigureAwait(false);
                    _autoReviewZeroLineRunId = null;
                }
            });
        }

        private async Task<ST_AUTO_REVIEW_INPUT> CreateStageReviewInput(CancellationToken token)
        {
            _autoReviewZeroLineRunId = null;
            // Called at Stage Review ABLE, before our ABLE. Later UI changes apply to the next request.
            var options = ((CMenuMain)_menus[EN_MENU.Main]).RunOptions.CaptureReviewOptions();
            var station = _stationManager.GetStatus(token);
            var current = station.ProcessModel;
            var recipeId = current?.RecipeId ?? _selectedRecipeId;
            var recipe = (await _recipeManager.LoadRecipes(token).ConfigureAwait(false)).SingleOrDefault(item => item.Id.Equals(recipeId, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException($"Review Recipe를 찾을 수 없습니다: {recipeId}");
            if (current is not null)
                recipe = recipe with
                {
                    Parameters = current.Parameters.Select(pair => new ST_RECIPE_PARAMETER(pair.Key, pair.Value, "", "", pair.Value, Key: pair.Key)).ToArray()
                };
            var glass = current?.GlassId;
            if (string.IsNullOrWhiteSpace(glass))
                glass = (await CreateStageProcessRequestCore(token).ConfigureAwait(false)).GlassId;
            var followUp = station.ZeroLine is { FollowUpRequested: true, Plan: not null };
            Guid? zeroLineRunId = null;
            DateTimeOffset? zeroLineSavedAt = null;
            if (followUp)
            {
                var plan = station.ZeroLine!.Plan!;
                if (!plan.RecipeId.Equals(recipe.Id, StringComparison.OrdinalIgnoreCase) || !plan.GlassId.Equals(glass, StringComparison.Ordinal))
                    throw new InvalidOperationException("0선 후속 검사 대상의 Glass/Recipe가 현재 Review와 다릅니다.");
                _autoReviewZeroLineRunId = plan.RunId;
                zeroLineRunId = plan.RunId;
                zeroLineSavedAt = station.ZeroLine.ResultSavedAt
                    ?? throw new InvalidOperationException("0선 후속 검사 대상의 최초 결과 저장 시각이 없습니다.");
            }
            return new(recipe, glass, options)
            {
                ZeroLineFollowUp = followUp,
                ZeroLineRunId = zeroLineRunId,
                ZeroLineSavedAt = zeroLineSavedAt
            };
        }

        private ST_STAGE_DISTORTION_ACTIONS CreateAutoDistortionActions()
        {
            _autoDistortion = new(_interfaceManager, _manager.Setting(), _recipeManager,
                new Drilling.File.Correction.CAlignOffsetLogFile(_manager.ConfigRoot), token => CreateStageProcessRequestCore(token, identityOnly: true),
                text => _manager.Log().WriteSequence("INFO", "DISTORTION", text,
                    $"Cycle={_stationManager.StageRequests.LogCycleId}; Glass={_autoDistortion?.GlassId}; Recipe={_selectedRecipeId}"));
            return new(_autoDistortion.Prepare, _autoDistortion.LoadResults, _autoDistortion.Calculate, _autoDistortion.Save)
            { GlassId = () => _autoDistortion.GlassId, Snapshot = () => _autoDistortion.Snapshot };
        }

        // Consume only for DoReady/Process preparation, never for a previous Glass's Review.
        private async Task<ST_STAGE_PROCESS_REQUEST> CreateStageProcessRequest(CancellationToken token)
        {
            var prepared = _autoDistortion?.TakePreparedRequest(_selectedRecipeId);
            if (prepared is null) return await CreateStageProcessRequestCore(token).ConfigureAwait(false);
            var recipe = (await _recipeManager.LoadRecipes(token).ConfigureAwait(false)).Single(item => item.Id.Equals(prepared.RecipeId, StringComparison.OrdinalIgnoreCase));
            return prepared with { Parameters = CreateProcessParameters(recipe, prepared.GlassId, prepared.LotId, 0, 0) };
        }

        // Capture identity/conditions only. No UI operation or direct device read.
        private async Task<ST_STAGE_PROCESS_REQUEST> CreateStageProcessRequestCore(CancellationToken token, bool identityOnly = false)
        {
            var recipeId = _selectedRecipeId;
            var recipes = await _recipeManager.LoadRecipes(token).ConfigureAwait(false);
            var recipe = recipes.SingleOrDefault(value => value.Id.Equals(recipeId, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException($"Selected recipe does not exist: {recipeId}.");
            var now = DateTime.Now;
            var product = _productManager.Current;
            if (product?.State == EN_PRODUCT_STATE.Completed)
                product = null;
            var glassId = string.IsNullOrWhiteSpace(product?.GlassId) ? $"{(IsSimulationEnvironment ? "SIM" : "DUMMY")}_{now:yyyyMMdd_HHmmssfff}" : product.GlassId;
            var lotId = product?.LotId?.Trim() ?? "";
            // Distortion captures identity only. DoReady resolves the newly saved offsets once.
            var parameters = identityOnly ? new Dictionary<string, string>() : CreateProcessParameters(recipe, glassId, lotId, 0, 0);
            // TODO: replace the existing local product identity fallback when Stage Glass/Lot mapping is agreed.
            return new($"AUTO-{now:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}", recipe.Id, glassId, lotId, parameters);
        }
#endregion

#region StageSimulation
        public CButtonCommand OpenMelsecStageSimulationCommand { get; }

        private void RefreshMelsecSimulatorVisibility()
        {
            var value = MelsecSimulatorVisibility;
            if (_lastSimulatorVisibility == value)
                return;
            _lastSimulatorVisibility = value;
            MelsecSimulatorVisibilityChanged?.Invoke(this, EventArgs.Empty);
        }

        public Visibility MelsecSimulatorVisibility => _interfaceManager.GetInterfaceCommunicationList(Drilling.Common.Interface.EN_EQP_MODULE.Melsec).Any(device => device.IsSimulation) ? Visibility.Visible : Visibility.Collapsed;

        private void OpenMelsecStageSimulation()
        {
            if (MelsecSimulatorVisibility != Visibility.Visible)
                return;
            if (_stageSimulationDialog is not null)
            {
                if (_stageSimulationDialog.WindowState == WindowState.Minimized)
                    _stageSimulationDialog.WindowState = WindowState.Normal;
                _stageSimulationDialog.Activate();
                return;
            }

            var dialog = new CMelsecStageSimulationDialog(_interfaceManager, token => _recipeManager.RefreshRecipe(_selectedRecipeId, token))
            {
                Owner = Application.Current?.MainWindow
            };
            _stageSimulationDialog = dialog;
            dialog.Closed += (_, _) => _stageSimulationDialog = null;
            dialog.Show(); // Keep MAIN and AUTO controls usable while injecting Stage inputs.
        }
#endregion
    }

    // OccurrenceVersion changes only on a new insertion, including recurrence after RESET.
    public sealed class CAlarmNavigationTracker
    {
        private long _handledOccurrence;
        public bool ShouldNavigate(ST_CURRENT_ALARM_SNAPSHOT snapshot)
        {
            if (snapshot.OccurrenceVersion <= _handledOccurrence)
                return false;
            _handledOccurrence = snapshot.OccurrenceVersion;
            return snapshot.Rows.Count > 0;
        }
    }

    internal sealed record ST_SYSTEM_STATUS_SOURCE(
        string CurrentRecipeId, 
        EN_SYSTEM_MODE OperationMode, 
        EN_PM_LOCK_STATE PmLockState, 
        IReadOnlyList<ST_DEVICE_COMM_STATUS> Modules, 
        IReadOnlyList<ST_INTERFACE_COMM_STATUS> InterfaceCommunicationStatuses
    );
    internal sealed record ST_SYSTEM_STATUS_SNAPSHOT(ST_SYSTEM_STATUS Status, IReadOnlyList<ST_INTERFACE_COMM_STATUS> InterfaceCommunicationStatuses);
}

