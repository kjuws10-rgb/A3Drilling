namespace Drilling.Common.Managers
{
    using System.Globalization;
    using Drilling.Common.Automation;
    using Drilling.Common.Review;
    using Drilling.Common.Correction;
    using Drilling.Common.Interface;
    using Drilling.Common.Alarm;
    using Drilling.Common.InterLock;
    using Drilling.Common.Managers;
    using Drilling.Common.Motion;
    using Drilling.Common.Station;
    using System.IO;
    using Drilling.Common.Interface.Vision;

    public sealed class CSettingManager(CSettingFileBase settingFile, CInterfaceFileBase interfaceFile, CInterfaceManager interfaceManager)
    {
        public const string MofShotDirectionKey = "MOF_SHOT_DIRECTION";
        public const int DefaultMofShotDirection = 1;
        public const string MofZeroToleranceKey = "MOF_ZERO_TOLERANCE_COUNT";
        public const int DefaultMofZeroTolerance = 5;
        public const int MaxMofZeroTolerance = CProcessMofZeroOperation.MaximumToleranceCounts;
        public const string AutoRunMofLaserKey = "AUTORUN_MOF_LASER_ON_OFF";
        public const string ManualMofShiftOffsetRangeKey = "MANUAL_MOF_SHIFT_OFFSET_RANGE";
        public const string ReviewCameraResolutionKey = "Review_Camera_Resolution";
        public const string VisionCameraResolutionKey = ReviewCameraResolutionKey;
        public const double DefaultVisionCameraResolution = 0.0025;
        public const string AlignCameraResolutionKey = "Align_Camera_Resolution";
        public const double DefaultAlignCameraResolution = 0.00345;
        public CWapageBaseHistory WapageBases { get; } = new(settingFile as IWapageBaseStore);
        public const string WapageAlignBaseToleranceKey = "Wapage_AlignBase_Tolerance";
        public const double DefaultWapageAlignBaseTolerance = 0.1;
        public static string WapageToleranceKey(int camera, string axis)
        {
            if (camera is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(camera));
            if (axis is not ("X" or "Y")) throw new ArgumentOutOfRangeException(nameof(axis));
            return $"{WapageAlignBaseToleranceKey}_CAM{camera}_{axis}";
        }
        public static bool IsWapageToleranceKey(string key) =>
            CAlignWapageService.Points.Any(p => p.ToleranceKey.Equals(key, StringComparison.OrdinalIgnoreCase));

        private readonly object _cacheLock = new();
        private readonly object _saveLock = new();
        private readonly Dictionary<EN_SETTING_TAB, IReadOnlyList<ST_SYSTEM_PARAMETER>> _sectionCache = new();
        public IReadOnlyList<ST_SYSTEM_PARAMETER> LoadSection(EN_SETTING_TAB section, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_cacheLock)
            {
                if (_sectionCache.TryGetValue(section, out var cachedParameters))
                {
                    return cachedParameters;
                }
            }

            return ReloadSection(section, cancellationToken);
        }

        // @보호 [Setting] 실행 전 대조 - 저장 중간값을 읽거나 다른 설정까지 실행 중인 캐시에 반영하지 않는다.
        public IReadOnlyList<ST_SYSTEM_PARAMETER> ReadPersistedSection(EN_SETTING_TAB section, CancellationToken cancellationToken = default)
        {
            lock (_saveLock)
                return settingFile.Load(section, cancellationToken);
        }

        public IReadOnlyList<ST_SYSTEM_PARAMETER> ReloadSection(EN_SETTING_TAB section, CancellationToken cancellationToken = default)
        {
            // @스레드 [Setting] 재로딩 - Save와 같은 Lock에서 파일을 읽어 저장 중간 상태가 Cache에 보이지 않게 한다.
            lock (_saveLock)
            {
                var loadedParameters = settingFile.Load(section, cancellationToken).ToArray();
                lock (_cacheLock)
                    _sectionCache[section] = loadedParameters;
                return loadedParameters;
            }
        }

        public void LoadAllSections(CancellationToken cancellationToken = default)
        {
            foreach (var section in Enum.GetValues<EN_SETTING_TAB>())
            {
                ReloadSection(section, cancellationToken);
            }
        }

        public string GetValue(EN_SETTING_TAB section, string name, string defaultValue = "", CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            var parameters = LoadSection(section, cancellationToken);
            bool MatchesItem(global::Drilling.Common.Managers.ST_SYSTEM_PARAMETER item)
            {
                return item.Key.Equals(name, StringComparison.OrdinalIgnoreCase) || item.Name.Equals(name, StringComparison.OrdinalIgnoreCase);
            }

            var parameter = parameters.FirstOrDefault(MatchesItem);
            return parameter is null || string.IsNullOrWhiteSpace(parameter.Value) ? defaultValue : parameter.Value;
        }

        public void SetValue(EN_SETTING_TAB section, string name, string value, CancellationToken cancellationToken = default)
        {
            lock (_saveLock)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(name);
                var target = LoadSection(section, cancellationToken).FirstOrDefault(p => p.Use &&
                    (p.Key.Equals(name, StringComparison.OrdinalIgnoreCase) || p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
                if (target is null)
                {
                    throw new InvalidDataException($"Setting parameter is not defined: {section}/{name}");
                }

                // 단일 항목 변경 시 캐시의 다른 설정값을 파일에 덮어쓰지 않는다.
                SaveSection(section, [target with { Value = value }], cancellationToken);
            }
        }

        public static int ReadMofShotDirection(IReadOnlyDictionary<string, string> parameters)
            => parameters.TryGetValue(MofShotDirectionKey, out var value) ? ParseMofShotDirection(value) : DefaultMofShotDirection;

        private static int ParseMofShotDirection(string? value)
        {
            if (value is null) return DefaultMofShotDirection;
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var direction) || direction is < 0 or > 2)
                throw new InvalidDataException("Setting > Scanner > MOF Shot Direction은 0, 1, 2 중 하나로 설정하세요.");
            return direction;
        }

        public int GetMofZeroTolerance(CancellationToken token = default)
        {
            var options = LoadSection(EN_SETTING_TAB.Option, token);
            try { return ReadMofZeroTolerance(options); }
            // Sequence alarm 1223 displays operation failures. Only surface this controlled message.
            catch (InvalidDataException error) { throw new InvalidOperationException(error.Message, error); }
        }

        private static int ReadMofZeroTolerance(IReadOnlyList<ST_SYSTEM_PARAMETER> options)
        {
            var item = options.SingleOrDefault(p => p.Key.Equals(MofZeroToleranceKey, StringComparison.OrdinalIgnoreCase));
            // Legacy forms receive the built-in row. A disabled row must never relax the check.
            if (item is null || !item.Use) return 0;
            if (!int.TryParse(item.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var counts) ||
                counts is < 0 or > MaxMofZeroTolerance)
                throw new InvalidDataException($"MOF Zero Tolerance는 0~{MaxMofZeroTolerance} 사이 정수(count)로 설정하세요.");
            return counts;
        }

        public int GetVisionMaxHoleCountPerLine()
        {
            // GetValue uses the shared Setting cache, never a per-command file read.
            var text = GetValue(EN_SETTING_TAB.Option, CVisionProtocol.MaxHoleCountPerLineSettingKey, CVisionProtocol.DefaultMaxHoleCountPerLine.ToString(CultureInfo.InvariantCulture));
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                throw new InvalidDataException("Setting-Review MaxHoleCountPerLine은 정수여야 합니다.");
            return CVisionProtocol.ValidateLineCapacity(value);
        }

        public double GetVisionCameraResolution() => ParseVisionCameraResolution(GetValue(EN_SETTING_TAB.Option, VisionCameraResolutionKey, DefaultVisionCameraResolution.ToString("R", CultureInfo.InvariantCulture)));

        public ST_ALIGN_KEY_MARGINS GetAlignKeyMargins(CancellationToken cancellationToken = default) =>
            CAlignKeyMarginSettings.Read(LoadSection(EN_SETTING_TAB.Option, cancellationToken));

        private static double ParseVisionCameraResolution(string text)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) || value <= 0)
                throw new InvalidDataException("Setting-Review Review_Camera_Resolution은 0보다 큰 유한한 mm/pixel 값이어야 합니다.");
            return value;
        }

        private CRecipeManager? _distortionRecipes;
        private Func<string>? _selectedRecipeId;

        public void BindDistortionRecipe(CRecipeManager recipes, Func<string> selectedRecipeId)
        {
            _distortionRecipes = recipes;
            _selectedRecipeId = selectedRecipeId;
        }

        // The Main display reads memory only. A send also checks the selected file under the recipe gate.
        public double[]? CachedDistortionPositions()
        {
            if (_selectedRecipeId is null || _distortionRecipes is null) return null;
            var recipe = _distortionRecipes.GetCachedRecipe(_selectedRecipeId());
            return recipe is null ? null : CAlignKeyGeometry.ReadStagePositions(recipe, GetAlignKeyMargins());
        }

        private async Task<double[]> SelectedDistortionPositions(string id, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(id) || _distortionRecipes is null ||
                !id.Equals(_selectedRecipeId?.Invoke(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Distortion 대상 레시피를 선택하세요.");
            var recipe = await _distortionRecipes.LoadDistortionInputs(id, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Distortion 레시피를 찾을 수 없습니다. {id}");
            var targets = CAlignKeyGeometry.ReadStagePositions(recipe, GetAlignKeyMargins(token));
            CheckDistortionSelection(id, targets);
            return targets;
        }

        internal void CheckDistortionSelection(string id, IReadOnlyList<double> targets)
        {
            // Standalone cycles may have no Main panel. In the application never send a different
            // recipe or a target different from the currently displayed recipe cache.
            if (_selectedRecipeId is null) return;
            if (!id.Equals(_selectedRecipeId(), StringComparison.OrdinalIgnoreCase) ||
                CachedDistortionPositions() is not { } shown || !shown.SequenceEqual(targets))
                throw new InvalidOperationException("선택 레시피 또는 DK 좌표가 변경되었습니다. 레시피를 다시 불러오세요.");
        }

        public event Action? DistortionSelectionChanged;
        public event Action? DistortionModeChanged;

        public event Action? DistortionSelectionBusyChanged;
        private volatile bool _distortionSelectionBusy;
        public bool IsDistortionSelectionBusy => _distortionSelectionBusy;

        // Save and notify both views synchronously. Keep AUTO and other writers out until all four values are read back.
        public async Task<string?> SetDistortionIndexAsync(int index, bool selected)
        {
            var guard = CAlignWapageService.Enter();
            try
            {
                _distortionSelectionBusy = true;
                DistortionSelectionBusyChanged?.Invoke();
                SetValue(EN_SETTING_TAB.Option, CDistortionIndex.UseKey(index), selected ? "1" : "0");
                var groups = CRunOptionSettings.Read(this).DistortionGroups;
                DistortionSelectionChanged?.Invoke();

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    await new CAlignWapageService(interfaceManager).PublishDistortionSelection(groups, timeout.Token);
                    return null;
                }
                catch (Exception error)
                {
                    return "Distortion 선택은 저장됐지만 MELSEC Count / Index 반영을 확인하지 못했습니다.\n" +
                        $"연결과 맵을 확인한 뒤 사용 중인 레시피를 다시 저장하세요.\n{error.Message}";
                }
            }
            finally
            {
                guard.Dispose();
                _distortionSelectionBusy = false;
                DistortionSelectionBusyChanged?.Invoke();
            }
        }

        public async Task<string?> PublishRecipeDistortionAsync(string recipeId)
        {
            try
            {
                using var guard = CAlignWapageService.Enter();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var options = LoadSection(EN_SETTING_TAB.Option);
                var mode = CDistortionMode.Read(options);
                var groups = CRunOptionSettings.Read(options).DistortionGroups;
                var positions = await SelectedDistortionPositions(recipeId, timeout.Token).ConfigureAwait(false);
                await new CAlignWapageService(interfaceManager).PublishDistortion(groups, positions, mode, timeout.Token).ConfigureAwait(false);
                CheckDistortionSelection(recipeId, positions);
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        public int GetDistortionMode() => CDistortionMode.Read(LoadSection(EN_SETTING_TAB.Option));

        // Correction > Wapage must never change the active Distortion mode.
        public Task<string?> SaveWapageOptions(IReadOnlyList<ST_SYSTEM_PARAMETER> edits) =>
            SaveAlignOptions(edits, publishMode: false, publishWapage: true);

        public async Task<string?> SaveAlignOptions(IReadOnlyList<ST_SYSTEM_PARAMETER> edits, bool publishMode, bool publishWapage)
        {
            using var guard = CAlignWapageService.Enter();
            var previousMode = LoadSection(EN_SETTING_TAB.Option).FirstOrDefault(p =>
                p.Key.Equals(CDistortionMode.SettingKey, StringComparison.OrdinalIgnoreCase))?.Value;
            SaveSection(EN_SETTING_TAB.Option, edits);
            var options = LoadSection(EN_SETTING_TAB.Option);
            var mode = CDistortionMode.Read(options);
            if (mode.ToString(CultureInfo.InvariantCulture) != previousMode) DistortionModeChanged?.Invoke();
            var io = new CAlignWapageService(interfaceManager);
            var warnings = new List<string>();
            if (publishMode)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await io.PublishDistortionMode(mode, timeout.Token).ConfigureAwait(false); }
                catch (Exception ex) { warnings.Add($"Distortion Mode (W80BE) · {ex.Message}"); }
            }
            if (publishWapage)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    var selection = ST_WAPAGE_SELECTION.Read(options);
                    if (selection.Used)
                        await io.SetRange(selection, CAlignWapageService.ReadRanges(options, selection), timeout.Token).ConfigureAwait(false);
                    else
                        await io.Publish(selection, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) { warnings.Add($"Wapage · {ex.Message}"); }
            }
            return warnings.Count == 0 ? null :
                "설정은 저장됐지만 MELSEC 반영을 확인하지 못했습니다. 연결 상태를 확인하고 Setting > ALIGN에서 다시 저장하세요.\n" +
                string.Join("\n", warnings);
        }

        public void SaveSection(EN_SETTING_TAB section, IReadOnlyList<ST_SYSTEM_PARAMETER> parameters, CancellationToken cancellationToken = default)
        {
            lock (_saveLock)
            {
                // @보호 [Setting] 저장검증 - Option의 해상도, Tolerance, AK Margin, Review Level, Run Option을 파일 Write 전에 검증한다.
                if (section == EN_SETTING_TAB.Option)
                {
                    // 화면에서 전달하지 않는 SHOW=0 항목까지 포함해 저장 후의 설정 조합을 검증한다.
                    var stored = settingFile.Load(section, cancellationToken);
                    var edits = parameters.Where(p => p.Use).ToDictionary(
                        p => string.IsNullOrWhiteSpace(p.Key) ? p.Name : p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
                    var merged = stored.Select(p => p.Use && edits.TryGetValue(p.Key, out var value)
                        ? p with { Value = value } : p).ToArray();
                    _ = CDistortionMode.Read(merged);
                    _ = ReadMofZeroTolerance(merged);
                    _ = ParseMofShotDirection(merged.SingleOrDefault(p => p.Key.Equals(MofShotDirectionKey, StringComparison.OrdinalIgnoreCase))?.Value);
                    var shiftRange = merged.FirstOrDefault(p => p.Key.Equals(ManualMofShiftOffsetRangeKey, StringComparison.OrdinalIgnoreCase));
                    if (shiftRange is not null && !CManualMofShiftOffset.TryParseRange(shiftRange.Value, out _))
                        throw new InvalidDataException(CManualMofShiftOffset.InvalidRangeMessage);
                    var resolution = merged.FirstOrDefault(p => p.Key.Equals(VisionCameraResolutionKey, StringComparison.OrdinalIgnoreCase));
                    if (resolution is not null)
                        _ = ParseVisionCameraResolution(resolution.Value);
                    var alignResolution = merged.FirstOrDefault(p => p.Key.Equals(AlignCameraResolutionKey, StringComparison.OrdinalIgnoreCase));
                    if (alignResolution is not null && (!double.TryParse(alignResolution.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var alignValue) || !double.IsFinite(alignValue) || alignValue <= 0))
                        throw new InvalidDataException("Setting-Align Align_Camera_Resolution은 0보다 큰 유한한 mm/pixel 값이어야 합니다.");
                    if (merged.Any(p => IsWapageToleranceKey(p.Key)))
                    {
                        try { _ = CAlignWapageService.ReadRanges(merged, new(true, 15)); }
                        catch (InvalidOperationException error) { throw new InvalidDataException(error.Message, error); }
                    }
                    if (edits.ContainsKey(ST_WAPAGE_SELECTION.UseKey) || Enumerable.Range(1, 4).Any(n => edits.ContainsKey(ST_WAPAGE_SELECTION.CameraKey(n))))
                        ST_WAPAGE_SELECTION.Read(merged).Validate();
                    _ = CAlignKeyMarginSettings.Read(merged);
                    _ = CReviewResultLevelSettings.Read(merged);
                    var edited = CRunOptionSettings.Read(merged);
                    var current = CRunOptionSettings.Read(stored);
                    var able = interfaceManager?.Melsec.GetCachedValue("HANDSHAKE_PRC_REVIEW_ABLE");
                    if (edited.ReviewOptions != current.ReviewOptions && able?.IsValid == true && Convert.ToDouble(able.Value, System.Globalization.CultureInfo.InvariantCulture) == 1)
                        throw new InvalidDataException("Review ABLE ON 상태에서는 리뷰 Run Option을 변경할 수 없습니다.");
                }

                settingFile.Save(section, parameters, cancellationToken);
                // 저장 성공 후 화면에 없는 항목과 실행 전용 값도 포함해 캐시를 갱신한다.
                ReloadSection(section, CancellationToken.None);
            }
        }

        public IReadOnlyList<ST_SETTING_HISTORY> LoadHistory(EN_SETTING_TAB section, CancellationToken cancellationToken = default)
        {
            return settingFile.LoadHistory(section, cancellationToken);
        }

        public IReadOnlyList<ST_INTERFACE_DATA> LoadInterfaceList(CancellationToken cancellationToken = default)
        {
            return interfaceFile.LoadAll(cancellationToken);
        }

        public async Task SaveInterfaceList(IReadOnlyList<ST_INTERFACE_DATA> interfaces, CancellationToken cancellationToken = default)
        {
            interfaceFile.SaveAll(interfaces, cancellationToken);
            await interfaceManager.Reload(interfaces, reconnect: true, cancellationToken);
        }

        public async Task<ST_INTERFACE_COMM_STATUS> ConnectInterface(EN_EQP_MODULE module, int number, CancellationToken cancellationToken = default)
        {
            await interfaceManager.Connect(module, number, cancellationToken: cancellationToken);
            return interfaceManager.GetInterfaceCommunicationList(module).Single(status => status.Number == number);
        }

        public Task<ST_INTERFACE_CONNECT_RESULT> ConnectOfflineInterfaces(IProgress<ST_INTERFACE_CONNECT_PROGRESS> progress, CancellationToken stopAfterCurrent)
            => interfaceManager.ConnectOfflineInterfaces(progress, stopAfterCurrent: stopAfterCurrent);

        public Task DisconnectInterface(EN_EQP_MODULE module, int number, CancellationToken cancellationToken = default)
        {
            return interfaceManager.Disconnect(module, number, cancellationToken);
        }

        public Task ReconnectInterface(EN_EQP_MODULE module, int number, CancellationToken cancellationToken = default)
        {
            return interfaceManager.Reconnect(module, number, cancellationToken);
        }
    }

    /// <summary>Numeric Setting storage contract; UI labels and execution counts are decoded here.</summary>
    public static class CRunOptionSettings
    {
        public const string ZeroDefence = "RUNOPTION_ZERO_DEFENCE_USE";
        public const string CurrentGroup = "RUNOPTION_CURRENT_GROUP";
        public const string FollowUp = "RUNOPTION_FOLLOWUP_USE";
        public const string ReviewMethod = "RUNOPTION_REVIEW_METHOD";
        public const string ReviewLine = "RUNOPTION_REVIEW_LINE";
        public const string ImmediateRetry = "RUNOPTION_REVIEW_IMMEDIATE_RETRY";
        public const string RetryCount = "RUNOPTION_REVIEW_RETRY_COUNT";
        private static readonly (string Key, int Bit)[] DistortionFlags = CDistortionIndex.GateToRear
            .Select(index => (CDistortionIndex.UseKey(index), CDistortionIndex.Bit(index))).ToArray();
        private static readonly HashSet<string> Keys = new(
            [ZeroDefence, CurrentGroup, FollowUp, .. DistortionFlags.Select(flag => flag.Key),
                ReviewMethod, ReviewLine, ImmediateRetry, RetryCount], StringComparer.OrdinalIgnoreCase);
        public static bool IsKey(string key) => Keys.Contains(key);
        public static ST_RUN_OPTION_SETTINGS Read(CSettingManager settings) => Read(settings.LoadSection(EN_SETTING_TAB.Option));
        public static ST_RUN_OPTION_SETTINGS Read(IReadOnlyList<ST_SYSTEM_PARAMETER> parameters)
        {
            var values = parameters.Where(p => IsKey(p.Key)).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            var mask = 0;
            foreach (var flag in DistortionFlags)
                if (Number(flag.Key, 0, 0, 1) == 1) mask |= flag.Bit;
            return new(
                Number(ZeroDefence, 0, 0, 1) == 1, 
                Number(CurrentGroup, 1, 1, 4), 
                Number(FollowUp, 0, 0, 1) == 1, 
                Number(ReviewMethod, 1, 0, 1), 
                Number(ReviewLine, 0, 0, 3), 
                Number(ImmediateRetry, 0, 0, 1) == 1, 
                Number(RetryCount, 1, 1, 3)
            )
            {
                DistortionGroupMask = mask
            };
            int Number(string key, int fallback, int min, int max)
            {
                if (!values.TryGetValue(key, out var text))
                    return fallback;
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max)
                    return value;
                throw new InvalidDataException($"{key}: {min}~{max} 범위의 정수를 입력해 주세요.");
            }
        }

        public static int EncodeLine(int count) => count switch
        {
            1 => 0,
            3 => 1,
            5 => 2,
            7 => 3,
            _ => throw new ArgumentOutOfRangeException(nameof(count))};
    }

    public sealed record ST_RUN_OPTION_SETTINGS(bool ZeroDefence, int CurrentGroup, bool FollowUp, int ReviewMethod, int ReviewLineIndex, bool ImmediateRetry, int RetryCount)
    {
        public int DistortionGroupMask { get; init; }
        public IReadOnlyList<int> DistortionGroups => CDistortionIndex.GateToRear
            .Where(index => (DistortionGroupMask & CDistortionIndex.Bit(index)) != 0).ToArray();
        public int ReviewLineCount => ReviewLineIndex switch
        {
            0 => 1,
            1 => 3,
            2 => 5,
            3 => 7,
            _ => throw new InvalidDataException("Review Line 설정 오류")};
        public ST_AUTO_REVIEW_OPTIONS ReviewOptions => new(ReviewLineCount, ReviewMethod == 0 ? EN_FINE_INSPECTION_METHOD.PtoP : EN_FINE_INSPECTION_METHOD.Flying, RetryCount, ImmediateRetry);
    }

    public enum EN_SETTING_TAB
    {
        Option,
        Interface,
        Io,
        Motor,
        Alarm
    }

    // @상태 [Wapage] 조건동결 - CAM1~4 선택은 전역 OFF 동안에도 보존하고 실제 측정/전송에는 전역 사용 여부를 함께 적용한다.
    public readonly record struct ST_WAPAGE_SELECTION(bool Used, int CameraMask)
    {
        public const string UseKey = "PROCESS_WAPAGE_USED";
        public static string CameraKey(int camera) => $"PROCESS_WAPAGE_CAM{camera}_USED";
        public bool Selected(int camera) => camera is >= 1 and <= 4 && (CameraMask & (1 << (camera - 1))) != 0;
        public bool Enabled(int camera) => Used && Selected(camera);
        public void Validate()
        {
            if (CameraMask is < 0 or > 15 || Used && CameraMask == 0)
                throw new InvalidDataException("Wapage ON 사용 시 Correction > Wapage Set에서 카메라를 한 대 이상 선택하고 저장하세요.");
        }

        public static ST_WAPAGE_SELECTION Read(IReadOnlyList<ST_SYSTEM_PARAMETER> option)
        {
            bool Flag(string key, bool fallback)
            {
                var item = option.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
                if (item is null) return fallback;
                if (!item.Use) return false;
                return item.Value.Trim().ToUpperInvariant() switch
                {
                    "1" or "ON" or "YES" or "TRUE" => true,
                    "0" or "OFF" or "NO" or "FALSE" => false,
                    _ => throw new InvalidDataException($"{key} 사용 여부는 ON 또는 OFF여야 합니다.")
                };
            }

            var used = Flag(UseKey, false);
            var mask = 0;
            for (var camera = 1; camera <= 4; camera++)
                if (Flag(CameraKey(camera), !used)) mask |= 1 << (camera - 1);
            return new(used, mask);
        }
    }

    public sealed record ST_SYSTEM_PARAMETER(
        EN_SETTING_TAB Section, 
        string Name, 
        string Value, 
        string Unit, 
        string Description, 
        string Group = "", 
        string Key = "", 
        string DefaultValue = "", 
        EN_RECIPE_DATA_TYPE DataType = EN_RECIPE_DATA_TYPE.String, 
        double Min = 0.0, 
        double Max = 0.0, 
        bool Show = true, 
        bool Use = true, 
        int DisplayOrder = 0, 
        IReadOnlyDictionary<string, string>? Extra = null
    );
    public sealed record ST_SETTING_HISTORY(DateTimeOffset ChangedAt, EN_SETTING_TAB Section, string ParameterName, string OldValue, string NewValue, string OperatorId, string Action);
    public abstract class CSettingFileBase
    {
        public abstract IReadOnlyList<ST_SYSTEM_PARAMETER> Load(EN_SETTING_TAB section, CancellationToken cancellationToken = default);
        public abstract void Save(EN_SETTING_TAB section, IReadOnlyList<ST_SYSTEM_PARAMETER> parameters, CancellationToken cancellationToken = default);
        public abstract IReadOnlyList<ST_SETTING_HISTORY> LoadHistory(EN_SETTING_TAB section, CancellationToken cancellationToken = default);
    }

    public abstract class CInterfaceFileBase
    {
        public abstract IReadOnlyList<ST_INTERFACE_DATA> LoadAll(CancellationToken cancellationToken = default);
        public abstract void SaveAll(IReadOnlyList<ST_INTERFACE_DATA> interfaces, CancellationToken cancellationToken = default);
    }
}
