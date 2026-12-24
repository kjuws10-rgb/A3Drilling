namespace Drilling.Common.InterLock
{
    using System.Diagnostics;
    using System.Globalization;
    using Drilling.Common.Automation;
    using Drilling.Common.Alarm;
    using Drilling.Common.Interface;
    using Drilling.Common.InterLock;
    using Drilling.Common.Managers;
    using Drilling.Common.Motion;
    using Drilling.Common.Station;

    public sealed class CInterLockManager
    {
        private static readonly IReadOnlyList<ST_INTERLOCK_RULE> Rules = [
            Rule("Door", "DOOR_LOCK_SENSOR", true, "Closed", "Door is open", EN_INTERLOCK_LEVEL.Error, EN_INTERLOCK_TARGET.AutoRun | EN_INTERLOCK_TARGET.ManualMove | EN_INTERLOCK_TARGET.LaserOn), 
            Rule("EMS", "EMS", true, "Normal", "Emergency stop is active", EN_INTERLOCK_LEVEL.Error, EN_INTERLOCK_TARGET.AutoRun | EN_INTERLOCK_TARGET.ManualMove | EN_INTERLOCK_TARGET.LaserOn), 
            Rule("Key Switch", "KEY_SWITCH_AUTO", true, "AUTO", "Key switch is not AUTO", EN_INTERLOCK_LEVEL.Warn, EN_INTERLOCK_TARGET.AutoRun), 
            Rule("Laser Shutter", "LASER_SHUTTER_CLOSED", true, "SAFE", "Laser shutter is not closed", EN_INTERLOCK_LEVEL.Warn, EN_INTERLOCK_TARGET.LaserOn), 
            Rule("Leak Sensor", "LEAK_SENSOR", true, "OK", "Leak sensor is active", EN_INTERLOCK_LEVEL.Error, EN_INTERLOCK_TARGET.AutoRun | EN_INTERLOCK_TARGET.LaserOn), 
            Rule("Smoke Temp", "SMOKE_TEMP", true, "OK", "Smoke or over temperature input is active", EN_INTERLOCK_LEVEL.Error, EN_INTERLOCK_TARGET.AutoRun | EN_INTERLOCK_TARGET.LaserOn), 
            Rule("PM Lock", "PM_LOCK", true, "READY", "PM lock is active", EN_INTERLOCK_LEVEL.Error, EN_INTERLOCK_TARGET.AutoRun | EN_INTERLOCK_TARGET.ManualMove | EN_INTERLOCK_TARGET.LaserOn), 
            Rule("Scanner Ready", "SCANNER_READY", true, "READY", "Scanner ready signal is off", EN_INTERLOCK_LEVEL.Warn, EN_INTERLOCK_TARGET.AutoRun), 
            Rule("Vision Ready", "VISION_READY", true, "READY", "Vision ready signal is off", EN_INTERLOCK_LEVEL.Warn, EN_INTERLOCK_TARGET.AutoRun), 
            Rule("Panel In Position", "PANEL_IN_POSITION", true, "OK", "Panel is not in position", EN_INTERLOCK_LEVEL.Warn, EN_INTERLOCK_TARGET.AutoRun), 
            Rule("Vacuum Check", "VACUUM_CHECK", true, "OK", "Vacuum check is off", EN_INTERLOCK_LEVEL.Warn, EN_INTERLOCK_TARGET.AutoRun)
        ];
        // @알람 [MELSEC] OPTIC 표시 - Main 표시와 AUTO 전환에만 사용한다. 수동 동작과 공통 가공 인터락에는 포함하지 않는다.
        public static ST_INTERLOCK_ITEM EvaluateOptic(CMelsec? melsec)
        {
            var runAble = melsec?.GetOpticRunAble();
            var (level, state, detail) = runAble switch
            {
                null when melsec is null => (EN_INTERLOCK_LEVEL.Warn, "OFFLINE", "MELSEC 연결 대기"),
                null => (EN_INTERLOCK_LEVEL.Warn, "MAP", "W400A OPTIC 맵 확인 필요"),
                { IsValid: false } => (EN_INTERLOCK_LEVEL.Warn, "INVALID", runAble.ErrorMessage),
                { Value: 101 } => (EN_INTERLOCK_LEVEL.Ok, "RUN ABLE", "W400A EQ RUN ABLE = 101"),
                { Value: 0 } => (EN_INTERLOCK_LEVEL.Error, "RUN UNABLE", "W400A EQ RUN ABLE = 0"),
                _ => (EN_INTERLOCK_LEVEL.Warn, "INVALID", "W400A EQ RUN ABLE 값 오류 (0/101)")
            };
            return new ST_INTERLOCK_ITEM("OPTIC", level, state, detail) { Group = "OPTIC", BlocksAutoRun = false };
        }

        public ST_INTERLOCK_SUMMARY Evaluate(ST_DEVICE_STATUS status)
            => Evaluate(status, null);

        public ST_INTERLOCK_SUMMARY Evaluate(ST_DEVICE_STATUS status, IReadOnlyDictionary<string, ST_AXIS_POSITION_LIMIT>? axisPositionLimits)
        {
            global::Drilling.Common.InterLock.CInterLockManager.ST_INTERLOCK_CHECK EvaluateInterlockRule(global::Drilling.Common.InterLock.ST_INTERLOCK_RULE rule)
            {
                return EvaluateRule(rule, status);
            }

            ST_INTERLOCK_CHECK[] checks = status.Io.Count == 0 ? [] : Rules.Select(EvaluateInterlockRule).ToArray();
            global::Drilling.Common.InterLock.ST_INTERLOCK_ITEM SelectInterlockItem(global::Drilling.Common.InterLock.CInterLockManager.ST_INTERLOCK_CHECK check)
            {
                return check.Item with
                {
                    BlocksAutoRun = !check.IsOk && check.Rule.Targets.HasFlag(EN_INTERLOCK_TARGET.AutoRun)
                };
            }

            var items = checks.Select(SelectInterlockItem).ToList();
            bool IsAlarmOn(global::Drilling.Common.Motion.ST_MOTOR_AXIS_STATUS axis)
            {
                return axis.AlarmOn;
            }

            var motionOk = !status.Motors.Any(IsAlarmOn);
            foreach (var axis in status.Motors)
            {
                var axisName = string.IsNullOrWhiteSpace(axis.Name) ? axis.AxisId : axis.Name;
                items.Add(new ST_INTERLOCK_ITEM(axisName, axis.AlarmOn ? EN_INTERLOCK_LEVEL.Error : EN_INTERLOCK_LEVEL.Ok,
                    axis.IsOffline ? "OFFLINE" : axis.AlarmOn ? "ALARM" : "READY",
                    axis.IsOffline ? $"{axis.AxisId}: OFFLINE" : $"{axis.AxisId}: Alarm {(axis.AlarmOn ? "ON" : "OFF")}") { Group = "MOTION", BlocksAutoRun = axis.AlarmOn });
                if (!axis.IsOffline && axisPositionLimits is { Count: > 0 }
                    && TryGetAxisPositionLimit(axisPositionLimits, axis, out var limit))
                {
                    var lower = limit.SetPosition + limit.Min;
                    var upper = limit.SetPosition + limit.Max;
                    var inRange = double.IsFinite(axis.CurrentPosition) && axis.CurrentPosition >= lower && axis.CurrentPosition <= upper;
                    items.Add(new ST_INTERLOCK_ITEM(AxisPositionRangeSignal, inRange ? EN_INTERLOCK_LEVEL.Ok : EN_INTERLOCK_LEVEL.Warn,
                        inRange ? "IN RANGE" : "POS NG",
                        FormattableString.Invariant($"{axisName}  현재 {axis.CurrentPosition:0.######} mm / 기준 {limit.SetPosition:0.######} mm / 허용 {lower:0.######} ~ {upper:0.######} mm"))
                    { Group = "MOTION", HeadNo = ScannerHeadNo(axisName), BlocksAutoRun = false });
                }
            }

            var betOk = !status.Bet.AlarmOn;
            items.Add(new ST_INTERLOCK_ITEM("BET", betOk ? EN_INTERLOCK_LEVEL.Ok : EN_INTERLOCK_LEVEL.Warn, betOk ? "READY" : "ALARM", betOk ? "Beam expander normal" : "Beam expander alarm is active") { BlocksAutoRun = !betOk });
            bool MatchesItem(global::Drilling.Common.InterLock.ST_INTERLOCK_ITEM item)
            {
                return item.Level == EN_INTERLOCK_LEVEL.Error;
            }

            var hasError = items.Any(MatchesItem);
            var canAutoRun = IsTargetOk(checks, EN_INTERLOCK_TARGET.AutoRun) && motionOk && betOk;
            var canManualMove = IsTargetOk(checks, EN_INTERLOCK_TARGET.ManualMove) && motionOk;
            var canLaserOn = IsTargetOk(checks, EN_INTERLOCK_TARGET.LaserOn);
            return new ST_INTERLOCK_SUMMARY(canAutoRun, canManualMove, canLaserOn, hasError, items);
        }

        private static ST_INTERLOCK_CHECK EvaluateRule(ST_INTERLOCK_RULE rule, ST_DEVICE_STATUS status)
        {
            bool MatchesItem(global::Drilling.Common.Motion.ST_IO_STATUS channel)
            {
                return channel.Id.Equals(rule.IoId, StringComparison.OrdinalIgnoreCase) || channel.Address.Equals(rule.IoId, StringComparison.OrdinalIgnoreCase);
            }

            var io = status.Io.FirstOrDefault(MatchesItem);
            if (io is null)
            {
                return new ST_INTERLOCK_CHECK(rule, false, new ST_INTERLOCK_ITEM(rule.Signal, EN_INTERLOCK_LEVEL.Warn, "UNKNOWN", $"{rule.IoId} is not registered"));
            }

            var isOk = io.IsOn == rule.ExpectedOn;
            return new ST_INTERLOCK_CHECK(rule, isOk, new ST_INTERLOCK_ITEM(rule.Signal, isOk ? EN_INTERLOCK_LEVEL.Ok : rule.NgLevel, isOk ? rule.OkState : (io.IsOn ? "ON" : "OFF"), isOk ? io.Name : rule.NgDetail));
        }

        private static bool IsTargetOk(IEnumerable<ST_INTERLOCK_CHECK> checks, EN_INTERLOCK_TARGET target)
        {
            bool ShouldIncludeItem(global::Drilling.Common.InterLock.CInterLockManager.ST_INTERLOCK_CHECK check)
            {
                return check.Rule.Targets.HasFlag(target);
            }

            bool IsIsOk(global::Drilling.Common.InterLock.CInterLockManager.ST_INTERLOCK_CHECK check)
            {
                return check.IsOk;
            }

            return checks.Where(ShouldIncludeItem).All(IsIsOk);
        }

        private static ST_INTERLOCK_RULE Rule(string signal, string ioId, bool expectedOn, string okState, string ngDetail, EN_INTERLOCK_LEVEL ngLevel, EN_INTERLOCK_TARGET targets)
        {
            return new ST_INTERLOCK_RULE(signal, ioId, expectedOn, okState, ngDetail, ngLevel, targets);
        }

        private sealed record ST_INTERLOCK_CHECK(ST_INTERLOCK_RULE Rule, bool IsOk, ST_INTERLOCK_ITEM Item);
#region AXIS - 기준 위치에 대한 허용 편차
        public const string AxisPositionRangeSignal = "Axis Range";
        public const string AxisPositionLimitMinKey = "AXIS_POS_MIN";
        public const string AxisPositionLimitMaxKey = "AXIS_POS_MAX";
        public const string AxisPositionLimitSetPosSuffix = "_SET_POS";

        public static string NormalizeAxisLimitKey(string name)
        {
            var key = (name ?? "").Trim().ToUpperInvariant().ToCharArray();
            for (var index = 0; index < key.Length; index++)
                if (!char.IsLetterOrDigit(key[index])) key[index] = '_';
            return new string(key);
        }

        public static IReadOnlyDictionary<string, ST_AXIS_POSITION_LIMIT> ReadAxisPositionLimits(IReadOnlyList<ST_SYSTEM_PARAMETER> parameters)
        {
            var settings = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var parameter in parameters)
            {
                if (parameter.Section != EN_SETTING_TAB.Motor || !parameter.Use) continue;
                var key = NormalizeAxisLimitKey(string.IsNullOrWhiteSpace(parameter.Key) ? parameter.Name : parameter.Key);
                if (key != AxisPositionLimitMinKey && key != AxisPositionLimitMaxKey
                    && !key.EndsWith(AxisPositionLimitSetPosSuffix, StringComparison.Ordinal)) continue;
                if (double.TryParse(parameter.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
                    settings[key] = value;
            }

            var limits = new Dictionary<string, ST_AXIS_POSITION_LIMIT>(StringComparer.OrdinalIgnoreCase);
            if (!settings.TryGetValue(AxisPositionLimitMinKey, out var min) || !settings.TryGetValue(AxisPositionLimitMaxKey, out var max)
                || min > 0 || max < 0 || (min == 0 && max == 0)) return limits;
            foreach (var (key, position) in settings)
            {
                if (key.Length > AxisPositionLimitSetPosSuffix.Length && key.EndsWith(AxisPositionLimitSetPosSuffix, StringComparison.Ordinal))
                    limits[key[..^AxisPositionLimitSetPosSuffix.Length]] = new(position, min, max);
            }
            return limits;
        }

        // @호환 [축 위치] 8축 구성의 SCANNER_TILT_Z1과 24축 구성의 SCANNER1_Z만 같은 축으로 본다.
        private static int? LegacyScannerZHead(string key)
        {
            const string prefix = "SCANNER_TILT_Z";
            return key.Length == prefix.Length + 1 && key.StartsWith(prefix, StringComparison.Ordinal)
                && key[^1] is >= '1' and <= '8' ? key[^1] - '0' : null;
        }

        private static int? ScannerHeadNo(string axisName)
        {
            var key = NormalizeAxisLimitKey(axisName);
            const string prefix = "SCANNER";
            return key.Length > prefix.Length + 1 && key.StartsWith(prefix, StringComparison.Ordinal)
                && key[prefix.Length] is >= '1' and <= '8' && key[prefix.Length + 1] == '_'
                ? key[prefix.Length] - '0' : LegacyScannerZHead(key);
        }

        private static bool TryGetAxisPositionLimit(IReadOnlyDictionary<string, ST_AXIS_POSITION_LIMIT> limits,
            ST_MOTOR_AXIS_STATUS axis, out ST_AXIS_POSITION_LIMIT limit)
        {
            var name = NormalizeAxisLimitKey(axis.Name);
            var id = NormalizeAxisLimitKey(axis.AxisId);
            if (limits.TryGetValue(name, out limit!) || limits.TryGetValue(id, out limit!)) return true;
            var head = LegacyScannerZHead(name) ?? LegacyScannerZHead(id);
            return head.HasValue && limits.TryGetValue($"SCANNER{head.Value}_Z", out limit!);
        }
#endregion
#region AUTO - Head USE 판정
        public static IReadOnlyList<ST_INTERLOCK_ITEM> EvaluateHeadUse(IReadOnlyDictionary<string, string>? parameters) => Enumerable.Range(1, 8).Select(head =>
        {
            var key = $"H{head:00}_USE";
            var value = parameters?.GetValueOrDefault(key)?.Trim();
            var enabled = value?.ToUpperInvariant()is "ON" or "TRUE" or "1" or "YES";
            var state = enabled ? "USE" : string.IsNullOrWhiteSpace(value) ? "NOT CONFIGURED" : "NOT USE";
            return new ST_INTERLOCK_ITEM($"H{head:00} USE", enabled ? EN_INTERLOCK_LEVEL.Ok : EN_INTERLOCK_LEVEL.Error, state, $"{key} = {(string.IsNullOrWhiteSpace(value) ? "미설정" : value)}. AUTO는 HEAD 1~8이 모두 USE여야 합니다.")
            {
                HeadNo = head,
                BlocksAutoRun = !enabled
            };
        }).ToArray();
#endregion
#region DOE Z - 현재 위치 판정
        public static IReadOnlyList<ST_INTERLOCK_ITEM> EvaluateDoeZ(IReadOnlyDictionary<string, string> parameters, Func<ST_SCANNER_AXIS_SETTING, ST_AUTOMATION_STATUS_SNAPSHOT<ST_AUTOMATION_AXIS_STATUS>> readSnapshot)
        {
            var items = new List<ST_INTERLOCK_ITEM>();
            for (var head = 1; head <= 8; head++)
            {
                var axis = CScannerAxisConfiguration.BuildAxisDefinitions(parameters, head).FirstOrDefault(axis => axis.AxisName == "Z" && axis.IsUsed);
                if (axis.HeadNo == 0)
                    continue;
                void Add(bool ready, string state, string detail) => items.Add(new("DOE Z Position", ready ? EN_INTERLOCK_LEVEL.Ok : EN_INTERLOCK_LEVEL.Error, state, detail) { Group = "HEAD", HeadNo = head, BlocksAutoRun = !ready });
                if (!string.IsNullOrEmpty(axis.ConfigurationError))
                {
                    Add(false, "AXIS NG", axis.ConfigurationError);
                    continue;
                }

                if (!ReadDoeZNumber(parameters, $"H{head:00}_DOE_Z_POSITION", out var target))
                {
                    Add(false, "TARGET NG", "Recipe의 DOE Z 목표 위치를 확인해 주세요.");
                    continue;
                }

                if (!ReadDoeZNumber(parameters, "DOE_Z_TOLERANCE", out var tolerance) || tolerance < 0)
                {
                    Add(false, "SETTING NG", "Setting의 DOE Z Tolerance는 0 이상의 유한한 값이어야 합니다.");
                    continue;
                }

                var snapshot = readSnapshot(axis);
                var age = snapshot.CollectedTimestamp > 0 ? Stopwatch.GetElapsedTime(snapshot.CollectedTimestamp) : DateTimeOffset.UtcNow - snapshot.UpdatedAt;
                var fresh = snapshot.UpdatedAt != default && age >= TimeSpan.Zero && age <= TimeSpan.FromSeconds(5);
                if (snapshot.State != "OK" || snapshot.Value is not { } status || !fresh)
                {
                    Add(false, snapshot.State == "OK" ? "STALE" : snapshot.State, $"{axis.AxisReference}: 유효한 현재 위치 스냅샷이 필요합니다. {snapshot.Detail}");
                    continue;
                }

                var position = status.PositionFeedback;
                var ready = double.IsFinite(position) && Math.Abs(position - target) <= tolerance + 1e-9;
                Add(ready, ready ? "OK" : "POSITION NG", FormattableString.Invariant($"{axis.AxisReference}: Current {position:0.######} mm / Recipe {target:0.######} mm; Tolerance ±{tolerance:0.######} mm"));
            }

            return items;
        }

        private static bool ReadDoeZNumber(IReadOnlyDictionary<string, string> parameters, string key, out double value)
        {
            value = 0;
            return parameters.TryGetValue(key, out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        }
#endregion

#region Laser·BET·ATT - 레시피 준비 판정
        public const double OpticPositionTolerance = 0.01;
        // SIM evidence is valid only for the entire configured bank, never for one missing
        // physical source. A valid WF140 absence and explicit OFF are checked at each use.
        public static bool IsTalonSimulationBank(CInterfaceManager devices)
        {
            const EN_EQP_MODULE module = EN_EQP_MODULE.TalonLaser;
            for (int number = 0; number < 8; number++)
                if (devices.GetInterfaceData(module, number) is not { IsSimulation: true } ||
                    !devices.IsSimul(module, number))
                    return false;
            return devices.GetInterfaceList(module).Count == 8;
        }

        public static IReadOnlyList<ST_INTERLOCK_ITEM> EvaluateDryRunLasers(CInterfaceManager devices)
        {
            var simulated = IsTalonSimulationBank(devices) &&
                devices.ProtectWindow.Read() is { Absent: true, AutoDryRun: true };
            return EvaluateDryRunLasers(number =>
            {
                var source = devices.GetInterfaceData(EN_EQP_MODULE.TalonLaser, number);
                if (source is null || source.IsSimulation != simulated ||
                    devices.IsSimul(EN_EQP_MODULE.TalonLaser, number) != simulated)
                    return new(null, source is null ? "N/C" : "SIM",
                        "TALON 8대의 설정과 연결 상태, AUTO MOF Laser OFF 조건을 확인해 주세요.", default);
                return devices.OpticSnapshots.GetLaser(number);
            }, simulated);
        }

        public static IReadOnlyList<ST_INTERLOCK_ITEM> EvaluateDryRunLasers(
            Func<int, ST_SHARED_DEVICE_SNAPSHOT<ST_LASER_STATUS>> laser) => EvaluateDryRunLasers(laser, false);

        private static IReadOnlyList<ST_INTERLOCK_ITEM> EvaluateDryRunLasers(
            Func<int, ST_SHARED_DEVICE_SNAPSHOT<ST_LASER_STATUS>> laser, bool simulated)
        {
            var items = new List<ST_INTERLOCK_ITEM>(24);
            for (var head = 1; head <= 8; head++)
            {
                var sample = laser(head - 1);
                var value = sample.Value;
                var age = DateTimeOffset.UtcNow - sample.UpdatedAt;
                var valid = sample.State == "OK" && value is not null &&
                    value.Talon is { LastError: EN_TALON_ERROR.Ok } talon &&
                    talon.LaserOn == value.PowerOn && talon.ShutterOpen == value.ShutterOpen && talon.GateOpen == value.GateOn &&
                    age >= TimeSpan.Zero && age <= TimeSpan.FromSeconds(5);
                void Check(string signal, bool? asserted, string expected, string unexpected)
                {
                    var ok = valid && asserted == false;
                    var state = !valid ? (sample.State == "OK" ? "INVALID" : sample.State) : ok ? expected : unexpected;
                    if (simulated) state = $"SIM · {state}";
                    var detail = $"AUTO · PTW 없음 · {expected} 필요 · {state}";
                    if (!valid && !string.IsNullOrEmpty(sample.Detail)) detail += $" · {sample.Detail}";
                    items.Add(new($"H{head:00} {signal}", ok ? EN_INTERLOCK_LEVEL.Ok : EN_INTERLOCK_LEVEL.Error, state, detail)
                        { HeadNo = head, BlocksAutoRun = !ok });
                }
                Check("Laser OFF", value?.PowerOn, "OFF", "ON");
                Check("Laser Gate", value?.GateOn, "CLOSE", "OPEN");
                Check("Laser Shutter", value?.ShutterOpen, "CLOSE", "OPEN");
            }
            return items;
        }

        public static IReadOnlyList<ST_INTERLOCK_ITEM> EvaluateOptics(
            IReadOnlyDictionary<string, string> parameters, 
            IReadOnlyList<ST_INTERFACE_DATA> devices, 
            Func<int, ST_SHARED_DEVICE_SNAPSHOT<ST_LASER_STATUS>> laser, 
            Func<int, ST_SHARED_DEVICE_SNAPSHOT<ST_BET_STATUS>> bet, 
            Func<int, ST_ATTENUATOR_STATUS_SNAPSHOT> attenuator,
            CInterfaceManager? dryRunDevices = null
        )
        {
            var items = new List<ST_INTERLOCK_ITEM>();
            if (dryRunDevices is not null)
                items.AddRange(EvaluateDryRunLasers(dryRunDevices));
            for (var head = 1; head <= 8; head++)
            {
                if (parameters.TryGetValue($"H{head:00}_USE", out var use) && use.Trim().ToUpperInvariant()is "OFF" or "FALSE" or "0" or "NO")
                    continue;
                var name = $"H{head:00}";
                void Add(string signal, bool ready, string detail, string state = "NOT READY") => items.Add(new($"{name} {signal}", ready ? EN_INTERLOCK_LEVEL.Ok : EN_INTERLOCK_LEVEL.Error, ready ? "READY" : state, detail) { HeadNo = head, BlocksAutoRun = !ready });
                bool Registered(EN_EQP_MODULE module) => devices.Any(device => device.Device == module && device.Number == head - 1);
                if (dryRunDevices is null && Registered(EN_EQP_MODULE.TalonLaser))
                {
                    var laserStatus = laser(head - 1);
                    var laserValid = laserStatus is { State: "OK", Value: not null };
                    var value = laserStatus.Value;
                    Add("Laser ON", laserValid && value!.PowerOn, laserValid ? $"Laser={(value!.PowerOn ? "ON" : "OFF")}" : laserStatus.Detail, laserValid ? "OFF" : laserStatus.State);
                    Add("Laser Gate", laserValid && value!.GateOn, laserValid ? $"Gate={(value!.GateOn ? "OPEN" : "CLOSE")}" : laserStatus.Detail, laserValid ? "CLOSE" : laserStatus.State);
                    Add("Laser Shutter", laserValid && value!.ShutterOpen, laserValid ? $"Shutter={(value!.ShutterOpen ? "OPEN" : "CLOSE")}" : laserStatus.Detail, laserValid ? "CLOSE" : laserStatus.State);
                }

                if (Registered(EN_EQP_MODULE.Bet))
                {
                    if (!ReadOpticNumber(parameters, $"{name}_BET_MAGNIFICATION", out var targetMag) || !ReadOpticNumber(parameters, $"{name}_BET_DIVERGENCE", out var targetDiv))
                        Add("BET Position", false, "레시피의 BET MAG/DIV 목표값을 확인해 주세요.", "TARGET NG");
                    else
                    {
                        var status = bet(head - 1);
                        var current = status.Value;
                        var ready = status.State == "OK" && current is { CommOk: true, AlarmOn: false, IsMoving: false, LastError: EN_BET_ERROR.Ok } && NearOpticPosition(current.CurrentMagnification, targetMag) && NearOpticPosition(current.CurrentDivergence, targetDiv);
                        Add(
                            "BET Position", 
                            ready, 
                            current is null ? status.Detail : FormattableString.Invariant($"MAG {current.CurrentMagnification:0.###} / Recipe {targetMag:0.###}, DIV {current.CurrentDivergence:0.###} / Recipe {targetDiv:0.###}; Tolerance ±{OpticPositionTolerance}; Moving={current.IsMoving}, Alarm={current.AlarmOn}, Error={current.LastError}"), 
                            status.State == "OK" ? "POS NG" : status.State
                        );
                    }
                }

                if (Registered(EN_EQP_MODULE.Attenuator))
                {
                    if (!ReadOpticNumber(parameters, $"{name}_ATTENUATOR_POSITION", out var targetAtt))
                        Add("ATT Position", false, "레시피의 ATT 목표각도를 확인해 주세요.", "TARGET NG");
                    else
                    {
                        var status = attenuator(head - 1);
                        var current = status?.Value;
                        var ready = status is { IsValid: true, IsInPosition: true } && status.IsFresh(TimeSpan.FromSeconds(2)) && current is not null && current.CommandState.Trim().ToUpperInvariant()is not ("MOVING" or "HOMING" or "BUSY") && NearOpticPosition(current.CurrentPosition, targetAtt);
                        Add(
                            "ATT Position", 
                            ready, 
                            current is null ? status?.Detail ?? "ATT가 등록되지 않았습니다." : FormattableString.Invariant($"Current {current.CurrentPosition:0.###}° / Recipe {targetAtt:0.###}°; Tolerance ±{OpticPositionTolerance}°; InPosition={status!.IsInPosition}, State={current.CommandState}"), 
                            status is { IsValid: true } && !status.IsFresh(TimeSpan.FromSeconds(2)) ? "STALE" : status is { IsValid: true } ? "POS NG" : status?.State ?? "N/C"
                        );
                    }
                }
            }

            return items;
        }

        private static bool ReadOpticNumber(IReadOnlyDictionary<string, string> parameters, string key, out double value)
        {
            value = 0;
            return parameters.TryGetValue(key, out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        }

        private static bool NearOpticPosition(double current, double target) => double.IsFinite(current) && Math.Abs(current - target) <= OpticPositionTolerance + 1e-9;
#endregion
    }

    [Flags]
    public enum EN_INTERLOCK_TARGET
    {
        None = 0,
        AutoRun = 1,
        ManualMove = 2,
        LaserOn = 4
    }

    public enum EN_INTERLOCK_LEVEL
    {
        Ok,
        Warn,
        Error
    }

    public sealed record ST_AXIS_POSITION_LIMIT(double SetPosition, double Min, double Max);
    public sealed record ST_INTERLOCK_ITEM(string Signal, EN_INTERLOCK_LEVEL Level, string State, string Detail)
    {
        public string Group { get; init; } = "";
        public bool BlocksAutoRun { get; init; }
        public int? HeadNo { get; init; }
    }

    public sealed record ST_INTERLOCK_RULE(string Signal, string IoId, bool ExpectedOn, string OkState, string NgDetail, EN_INTERLOCK_LEVEL NgLevel, EN_INTERLOCK_TARGET Targets);
    public sealed record ST_INTERLOCK_SUMMARY(bool CanAutoRun, bool CanManualMove, bool CanLaserOn, bool HasError, IReadOnlyList<ST_INTERLOCK_ITEM> Items);
}
