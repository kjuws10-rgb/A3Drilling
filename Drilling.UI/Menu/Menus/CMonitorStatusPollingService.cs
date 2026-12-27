using System.Diagnostics;
using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.Common.Motion;
using Drilling.Common.Threading;

namespace Drilling.UI.Menu.Menus;
internal sealed class CMonitorStatusPollingService(CInterfaceManager interfaceManager, CMotionManager motionManager) : CtrlThread
{
    private const int HeadCount = 8;
    private static readonly ST_ATTENUATOR_STATUS PendingAttenuator = new(
        double.NaN, double.NaN, "LOADING", CommOk: false, LastError: EN_CONEX_AGP_ERROR.Timeout);
    private static readonly ST_BET_STATUS PendingBet = new(
        double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, false, false, false, false,
        CommOk: false, LastError: EN_BET_ERROR.Timeout, LastCommand: "LOADING");
    private static readonly TimeSpan LoopInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ActiveInterval = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan ActivePowerMeterMeasureInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SlowSafetyInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CommunicationInterval = TimeSpan.FromSeconds(1);
    private readonly object _contextLock = new();
    private readonly object _snapshotLock = new();
    // SchedulePoll serializes active-device work. Keep the selection tied to one immutable map.
    private IReadOnlyList<ST_MELSEC_MAP_DATA>? _projectionMap;
    private string? _projectionGroup;
    private string[] _projectionIds = [];
    public event Action<ST_MONITOR_MELSEC_FRAME>? MelsecSnapshotReady;
    private bool _isActive;
    private readonly SemaphoreSlim _motorPollLock = new(1, 1);
    private ST_MONITOR_POLLING_CONTEXT _context = ST_MONITOR_POLLING_CONTEXT.Default;
    private ST_MONITOR_STATUS_SNAPSHOT _snapshot = ST_MONITOR_STATUS_SNAPSHOT.Empty;
    private DateTimeOffset _lastCommunicationPoll = DateTimeOffset.MinValue;
    private long? _lastSuccessfulMotorPollTimestamp;
    private DateTimeOffset _lastAttenuatorPoll = DateTimeOffset.MinValue;
    private DateTimeOffset _lastBetPoll = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPowerMeterPoll = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPicoMotorPoll = DateTimeOffset.MinValue;
    private int _communicationPollRunning;
    private int _activeDevicePollRunning;
    public void Start()
    {
        base.Start((int)LoopInterval.TotalMilliseconds, "MonitorStatusPolling");
    }

    public void UpdateContext(string selectedTab, int laserNumber, int attenuatorNumber, int betNumber, string melsecGroup)
    {
        var nextContext = new ST_MONITOR_POLLING_CONTEXT(NormalizeTab(selectedTab), Math.Clamp(laserNumber, 0, HeadCount - 1), Math.Clamp(attenuatorNumber, 0, HeadCount - 1), Math.Clamp(betNumber, 0, HeadCount - 1), NormalizeMelsecGroup(melsecGroup));
        lock (_contextLock)
        {
            // Repeating a selection must not invalidate the frame being prepared for that same context.
            if (_context != nextContext) _context = nextContext;
        }
    }

    public void SetActive(bool active)
    {
        lock (_contextLock)
        {
            _isActive = active;
        }
    }

    public ST_MONITOR_STATUS_SNAPSHOT GetSnapshot()
    {
        ST_MONITOR_STATUS_SNAPSHOT snapshot;
        lock (_snapshotLock)
            snapshot = _snapshot;

        var context = GetContext();
        // An in-flight poll can finish after the operator selects a different head.
        if (context.SelectedTab == "ATTENUATOR" && snapshot.AttenuatorNumber != context.AttenuatorNumber)
            return snapshot with { DeviceStatus = snapshot.DeviceStatus with { Attenuator = PendingAttenuator } };
        if (context.SelectedTab == "BET" && snapshot.BetNumber != context.BetNumber)
            return snapshot with { DeviceStatus = snapshot.DeviceStatus with { Bet = PendingBet } };
        if (context.SelectedTab != "LASER")
            return snapshot;

        // The optics reader already polls each head. Use one complete sample from the selected head.
        var number = context.LaserNumber;
        ST_TALON_STATUS talon;
        if (interfaceManager.IsSimul(EN_EQP_MODULE.TalonLaser, number))
            talon = interfaceManager.GetCachedTalonStatus(number);
        else
        {
            var shared = interfaceManager.OpticSnapshots.GetLaser(number);
            talon = shared.State == "OK" && shared.Value?.Talon is { } measured
                ? measured
                : ST_TALON_STATUS.Empty with
                {
                    LastError = EN_TALON_ERROR.Error,
                    StatusMessage = shared.State == "LOADING" ? "조회 대기" : $"{shared.State} · {shared.Detail}"
                };
        }

        return snapshot with
        {
            TalonStatus = talon,
            DeviceStatus = snapshot.DeviceStatus with
            {
                Laser = new(talon.LaserOn, talon.ShutterOpen, talon.GateOpen, talon.OutputPower) { Talon = talon }
            }
        };
    }

    public void RequestMelsecSnapshot() => SchedulePoll(PollMelsec, communicationPoll: false);

    public Task RefreshMotorNowAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => PollMotorSerialized(true, cancellationToken), cancellationToken);

    public override void Run()
    {
        PollDue(CancellationToken.None);
    }

    private void PollDue(CancellationToken cancellationToken)
    {
        if (!IsActive())
        {
            return;
        }

        var context = GetContext();
        var now = DateTimeOffset.Now;
        void PollAttenuatorCallback(global::System.Threading.CancellationToken token)
        {
            PollAttenuator(context.AttenuatorNumber, token);
        }

        void PollBetCallback(global::System.Threading.CancellationToken token)
        {
            PollBet(context.BetNumber, token);
        }


            if (IsDue(ref _lastCommunicationPoll, now, CommunicationInterval))
            {
                SchedulePoll(PollCommunication, communicationPoll: true);
            }

            switch (context.SelectedTab)
            {
                case "XPS":
                    SchedulePoll(PollMotorWhenDue, communicationPoll: false);
                    break;
                case "ATTENUATOR" when IsDue(ref _lastAttenuatorPoll, now, ActiveInterval):
                    SchedulePoll(PollAttenuatorCallback, communicationPoll: false);
                    break;
                case "BET" when IsDue(ref _lastBetPoll, now, ActiveInterval):
                    SchedulePoll(PollBetCallback, communicationPoll: false);
                    break;
                case "POWER METER" when IsDue(ref _lastPowerMeterPoll, now, GetPowerMeterInterval()):
                    //TryPoll(PollPowerMeter, cancellationToken);
                    break;
                case "PICO MOTOR" when IsDue(ref _lastPicoMotorPoll, now, ActiveInterval):
                    SchedulePoll(PollPicoMotor, communicationPoll: false);
                    break;
                case "MELSEC":
                    SchedulePoll(PollMelsec, communicationPoll: false);
                    break;
            }

            if (context.SelectedTab != "POWER METER" && IsDue(ref _lastPowerMeterPoll, now, SlowSafetyInterval))
            {
                //TryPoll(PollPowerMeter, cancellationToken);
            }
    }

    private void TryPoll(Action<CancellationToken> poll, CancellationToken cancellationToken)
    {
        try
        {
            poll(cancellationToken);
        }
        catch (Exception exception)when (exception is not OperationCanceledException)
        {
        }
    }

    private void PollCommunication(CancellationToken cancellationToken)
    {
        var communication = interfaceManager.GetCommunicationStatus(cancellationToken);
        global::Drilling.UI.Menu.Menus.ST_MONITOR_STATUS_SNAPSHOT SelectValue(global::Drilling.UI.Menu.Menus.ST_MONITOR_STATUS_SNAPSHOT snapshot)
        {
            return snapshot with
            {
                Communication = communication
            };
        }

        UpdateSnapshot(SelectValue);
    }

    private void PollMotorWhenDue(CancellationToken cancellationToken)
    {
        PollMotorSerialized(false, cancellationToken);
    }

    private void PollMotorSerialized(bool force, CancellationToken cancellationToken)
    {
        _motorPollLock.Wait(cancellationToken);
        try
        {
            if (!force && _lastSuccessfulMotorPollTimestamp is long lastSuccessfulPollTimestamp && Stopwatch.GetElapsedTime(lastSuccessfulPollTimestamp) < GetMotorInterval())
            {
                return;
            }

            PollMotorCore(cancellationToken);
            _lastSuccessfulMotorPollTimestamp = Stopwatch.GetTimestamp();
        }
        finally
        {
            _motorPollLock.Release();
        }
    }

    private void PollMotorCore(CancellationToken cancellationToken)
    {
        var motors = motionManager.GetAxisStatus(cancellationToken);
        global::Drilling.UI.Menu.Menus.ST_MONITOR_STATUS_SNAPSHOT SelectValue(global::Drilling.UI.Menu.Menus.ST_MONITOR_STATUS_SNAPSHOT snapshot)
        {
            return snapshot with
            {
                DeviceStatus = snapshot.DeviceStatus with
                {
                    Motors = motors
                }
            };
        }

        UpdateSnapshot(SelectValue);
    }

    private void PollAttenuator(int attenuatorNumber, CancellationToken cancellationToken)
    {
        var attenuator = interfaceManager.GetAttenuatorStatus(attenuatorNumber, cancellationToken);
        global::Drilling.UI.Menu.Menus.ST_MONITOR_STATUS_SNAPSHOT SelectValue(global::Drilling.UI.Menu.Menus.ST_MONITOR_STATUS_SNAPSHOT snapshot)
        {
            return snapshot with
            {
                AttenuatorNumber = attenuatorNumber,
                DeviceStatus = snapshot.DeviceStatus with
                {
                    Attenuator = attenuator
                }
            };
        }

        UpdateSnapshot(SelectValue);
    }

    private void PollBet(int betNumber, CancellationToken cancellationToken)
    {
        var bet = interfaceManager.IsConnect(EN_EQP_MODULE.Bet, betNumber)
            ? interfaceManager.RefreshBETStatus(betNumber, cancellationToken, suppressCommandLog: true)
            : interfaceManager.GetCachedBetStatus(betNumber) with { CommOk = false, MagHomeCompleted = false, DivHomeCompleted = false, LastError = EN_BET_ERROR.Timeout };
        global::Drilling.UI.Menu.Menus.ST_MONITOR_STATUS_SNAPSHOT SelectValue(global::Drilling.UI.Menu.Menus.ST_MONITOR_STATUS_SNAPSHOT snapshot)
        {
            return snapshot with
            {
                BetNumber = betNumber,
                DeviceStatus = snapshot.DeviceStatus with
                {
                    Bet = bet
                }
            };
        }

        UpdateSnapshot(SelectValue);
    }

    private void PollPowerMeter(CancellationToken cancellationToken)
    {
        var powerMeter = interfaceManager.GetPowerMeterStatus(cancellationToken);
        global::Drilling.UI.Menu.Menus.ST_MONITOR_STATUS_SNAPSHOT SelectValue(global::Drilling.UI.Menu.Menus.ST_MONITOR_STATUS_SNAPSHOT snapshot)
        {
            return snapshot with
            {
                DeviceStatus = snapshot.DeviceStatus with
                {
                    PowerMeter = powerMeter
                }
            };
        }

        UpdateSnapshot(SelectValue);
    }

    private void PollPicoMotor(CancellationToken cancellationToken)
    {
        var picoMotor = interfaceManager.GetPicoMotorStatus(cancellationToken);
        global::Drilling.UI.Menu.Menus.ST_MONITOR_STATUS_SNAPSHOT SelectValue(global::Drilling.UI.Menu.Menus.ST_MONITOR_STATUS_SNAPSHOT snapshot)
        {
            return snapshot with
            {
                PicoMotorStatus = picoMotor
            };
        }

        UpdateSnapshot(SelectValue);
    }

    private void PollMelsec(CancellationToken cancellationToken)
    {
        var context = GetContext();
        if (!IsActive() || context.SelectedTab != "MELSEC")
            return;

        var plc = interfaceManager.Melsec;
        var group = context.MelsecGroup;
        var map = plc.Map;
        IReadOnlyDictionary<string, ST_MELSEC_CACHED_VALUE> values;
        if (group == "ALL")
        {
            values = plc.GetCachedSnapshot(out map);
        }
        else
        {
            if (!ReferenceEquals(map, _projectionMap) || group != _projectionGroup)
            {
                _projectionIds = map.Where(row => row.Use && row.Access != EN_MELSEC_ACCESS.Write
                    && CMelsec.MatchesMonitorGroup(row, group)).Select(row => row.Id).ToArray();
                _projectionMap = map;
                _projectionGroup = group;
            }

            values = plc.GetCachedSnapshot(_projectionIds, out var sampledMap);
            if (!ReferenceEquals(map, sampledMap))
                return; // The next pass will select IDs from the reloaded map.
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (IsActive() && ReferenceEquals(context, GetContext()))
            MelsecSnapshotReady?.Invoke(new(map, group, values));
    }

    private ST_MONITOR_POLLING_CONTEXT GetContext()
    {
        lock (_contextLock)
        {
            return _context;
        }
    }

    private void SchedulePoll(Action<CancellationToken> poll, bool communicationPoll)
    {
        if (communicationPoll
            ? Interlocked.CompareExchange(ref _communicationPollRunning, 1, 0) != 0
            : Interlocked.CompareExchange(ref _activeDevicePollRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                TryPoll(poll, CancellationToken.None);
            }
            finally
            {
                if (communicationPoll)
                {
                    Interlocked.Exchange(ref _communicationPollRunning, 0);
                }
                else
                {
                    Interlocked.Exchange(ref _activeDevicePollRunning, 0);
                }
            }
        });
    }

    private bool IsActive()
    {
        lock (_contextLock)
        {
            return _isActive;
        }
    }

    private TimeSpan GetMotorInterval()
    {
        return motionManager.IsSimulation ? LoopInterval : ActiveInterval;
    }

    private TimeSpan GetPowerMeterInterval()
    {
        var snapshot = GetSnapshot();
        return snapshot.DeviceStatus.PowerMeter.IsMeasuring ? ActivePowerMeterMeasureInterval : ActiveInterval;
    }

    private void UpdateSnapshot(Func<ST_MONITOR_STATUS_SNAPSHOT, ST_MONITOR_STATUS_SNAPSHOT> update)
    {
        lock (_snapshotLock)
        {
            _snapshot = update(_snapshot);
        }
    }

    private static bool IsDue(ref DateTimeOffset lastPoll, DateTimeOffset now, TimeSpan interval)
    {
        if (now - lastPoll < interval)
        {
            return false;
        }

        lastPoll = now;
        return true;
    }

    private static string NormalizeTab(string tab)
    {
        var normalized = string.IsNullOrWhiteSpace(tab) ? "PRODUCT" : tab.Trim().ToUpperInvariant();
        return normalized switch
        {
            "ATT" => "ATTENUATOR",
            "POWER" or "POWERMETER" or "POWER_METER" => "POWER METER",
            "MOTOR" or "XPS" or "SCANNERTILT" or "SCANNER TILT" or "SCANNER_TILT" => "XPS",
            "PICO" or "PICOMOTOR" or "PICO_MOTOR" or "DOETILT" or "DOE TILT" or "DOE_TILT" => "PICO MOTOR",
            "COORDINATE" or "COORDINATEVIEWER" or "COORDINATE_VIEWER" => "COORDINATE VIEWER",
            "LASER" or "ATTENUATOR" or "BET" or "POWER METER" or "PICO MOTOR" or "PRODUCT" or "MELSEC" or "COORDINATE VIEWER" => normalized,
            _ => "PRODUCT"
        };
    }

    private static string NormalizeMelsecGroup(string group)
    {
        return string.IsNullOrWhiteSpace(group) ? "ALL" : group.Trim().ToUpperInvariant();
    }
}

internal sealed record ST_MONITOR_POLLING_CONTEXT(string SelectedTab, int LaserNumber, int AttenuatorNumber, int BetNumber, string MelsecGroup)
{
    public static ST_MONITOR_POLLING_CONTEXT Default { get; } = new("PRODUCT", 0, 0, 0, "ALL");
}

internal sealed record ST_MONITOR_STATUS_SNAPSHOT(
    ST_DEVICE_STATUS DeviceStatus, 
    IReadOnlyList<ST_DEVICE_COMM_STATUS> Communication, 
    ST_TALON_STATUS TalonStatus, 
    ST_PICO_MOTOR_STATUS PicoMotorStatus
)
{
    public int? AttenuatorNumber { get; init; }
    public int? BetNumber { get; init; }

    public static ST_MONITOR_STATUS_SNAPSHOT Empty { get; } = new(
        new ST_DEVICE_STATUS(
        [], 
        [], 
        new ST_LASER_STATUS(false, false, false, 0.0), 
        new ST_ATTENUATOR_STATUS(0.0, 0.0, "IDLE", false), 
        new ST_BET_STATUS(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, false, false, false, false, false), 
        ST_POWER_METER_STATUS.Empty
    ), 
        [], 
        ST_TALON_STATUS.Empty with { LastError = EN_TALON_ERROR.Error, StatusMessage = "사용 헤드 없음" },
        ST_PICO_MOTOR_STATUS.Empty
    );
}

internal sealed record ST_MONITOR_MELSEC_FRAME(
    IReadOnlyList<ST_MELSEC_MAP_DATA> Map, string Group,
    IReadOnlyDictionary<string, ST_MELSEC_CACHED_VALUE> Values);
