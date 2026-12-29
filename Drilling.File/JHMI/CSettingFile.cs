using Drilling.Common.Log;
using System.Globalization;
using Drilling.Common.Managers;
using Drilling.Common.Interface;
using Drilling.Common.Interface.Vision;
using Drilling.Common.Motion;
using Drilling.Common.Alarm;
using Drilling.Common.InterLock;
using Drilling.Common.Station;
using Drilling.Common.Review;
using Drilling.File.Parser;

namespace Drilling.File.JHMI;
public sealed partial class CSettingFile(string configRoot) : CSettingFileBase
{
    private static readonly IReadOnlyList<string> FormHeaders = ["TAB", "GROUP", "NAME", "DISPLAY NAME", "DATA TYPE", "UNIT", "SHOW", "USE", "VALUE", "MIN", "MAX", "DESCRIPTION"];
    private static readonly IReadOnlyList<string> ValueHeaders = ["TAB", "NAME", "VALUE"];
    private readonly string _settingDirectory = Path.Combine(configRoot, "Setting");
    private readonly CLogManager _logManager = new(configRoot);
    public override IReadOnlyList<ST_SYSTEM_PARAMETER> Load(EN_SETTING_TAB section, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var values = LoadSettingValues();
        bool ShouldIncludeItem(global::Drilling.File.JHMI.CSettingFile.ST_SETTING_FORM_ITEM item)
        {
            return (item.Use || item.RuntimeSetting is not null) && item.Tab.Equals(ToTabText(section), StringComparison.OrdinalIgnoreCase);
        }

        global::Drilling.Common.Managers.ST_SYSTEM_PARAMETER BuildSystem(global::Drilling.File.JHMI.CSettingFile.ST_SETTING_FORM_ITEM item)
        {
            return new ST_SYSTEM_PARAMETER(
                section, 
                item.DisplayName, 
                item.RuntimeSetting?.Value ?? GetValue(values, item.Tab, item.Name, item.DefaultValue),
                item.Unit, 
                item.Description, 
                item.Group, 
                item.RuntimeSetting?.Key ?? item.Name,
                item.RuntimeSetting?.Value ?? item.DefaultValue,
                item.DataType, 
                item.Min, 
                item.Max, 
                item.Use && item.Show,
                item.Use, 
                item.DisplayOrder, 
                item.Extra
            );
        }

        return LoadFormItems().Where(ShouldIncludeItem).Select(BuildSystem).ToArray();
    }

    public override void Save(EN_SETTING_TAB section, IReadOnlyList<ST_SYSTEM_PARAMETER> parameters, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_settingDirectory);
        var formItems = LoadFormItems();
        var values = LoadSettingValues();
        var sectionTab = ToTabText(section);
        bool ShouldIncludeItem(global::Drilling.File.JHMI.CSettingFile.ST_SETTING_FORM_ITEM item)
        {
            return item.Use && item.Tab.Equals(sectionTab, StringComparison.OrdinalIgnoreCase);
        }

        string SelectName(global::Drilling.File.JHMI.CSettingFile.ST_SETTING_FORM_ITEM item)
        {
            return item.Name;
        }

        string SelectValue(global::Drilling.File.JHMI.CSettingFile.ST_SETTING_FORM_ITEM item)
        {
            return GetValue(values, item.Tab, item.Name, item.DefaultValue);
        }

        var oldValues = formItems.Where(ShouldIncludeItem).ToDictionary(SelectName, SelectValue, StringComparer.OrdinalIgnoreCase);
        bool ShouldIncludeSystem(global::Drilling.Common.Managers.ST_SYSTEM_PARAMETER parameter)
        {
            return parameter.Use && !string.IsNullOrWhiteSpace(GetParameterKey(parameter));
        }

        string SelectEditedParameterValue(global::Drilling.Common.Managers.ST_SYSTEM_PARAMETER parameter)
        {
            return parameter.Value;
        }

        var editedValues = parameters.Where(ShouldIncludeSystem).ToDictionary(GetParameterKey, SelectEditedParameterValue, StringComparer.OrdinalIgnoreCase);
        bool ShouldIncludeSetting(global::Drilling.File.JHMI.CSettingFile.ST_SETTING_FORM_ITEM item)
        {
            return item.Use && item.Tab.Equals(sectionTab, StringComparison.OrdinalIgnoreCase);
        }

        global::Drilling.Common.Managers.ST_SYSTEM_PARAMETER BuildSystem(global::Drilling.File.JHMI.CSettingFile.ST_SETTING_FORM_ITEM item)
        {
            return new ST_SYSTEM_PARAMETER(
                section, 
                item.DisplayName, 
                editedValues.TryGetValue(item.Name, out var editedValue) ? editedValue : GetValue(values, item.Tab, item.Name, item.DefaultValue), 
                item.Unit, 
                item.Description, 
                item.Group, 
                item.Name, 
                item.DefaultValue, 
                item.DataType, 
                item.Min, 
                item.Max, 
                item.Show, 
                item.Use, 
                item.DisplayOrder, 
                item.Extra
            );
        }

        // @보호 [Setting] 형식검증 - Form 정의로 입력을 정규화하고 자료형과 범위를 통과한 값만 저장한다.
        var normalizedParameters = formItems.Where(ShouldIncludeSetting).Select(BuildSystem).ToArray();
        // @파일 [Wapage] 부분저장 - 미설정된 다른 옵션의 기본값을 만들거나 변경하지 않는다.
        bool IsWapageOption(string key) => IsWapageFlag(key) || CSettingManager.IsWapageToleranceKey(key);
        var wapageOnly = section == EN_SETTING_TAB.Option && editedValues.Keys.Any(IsWapageOption) &&
            normalizedParameters.All(p => IsWapageOption(p.Key) || oldValues[p.Key] == p.Value);
        if (wapageOnly)
        {
            ST_WAPAGE_SELECTION.Read(normalizedParameters).Validate();
            normalizedParameters = normalizedParameters.Where(p => editedValues.ContainsKey(p.Key) &&
                (IsWapageFlag(p.Key) || CSettingManager.IsWapageToleranceKey(p.Key) && oldValues[p.Key] != p.Value)).ToArray();
        }
        ValidateSectionParameters(sectionTab, normalizedParameters, formItems);
        foreach (var parameter in normalizedParameters)
        {
            values[CreateKey(sectionTab, GetParameterKey(parameter))] = parameter.Value;
        }

        // @파일 [Setting] 저장확인 - 전체 values.csv를 쓴 뒤 대상 Section을 다시 읽어 일치해야 변경 이력을 남긴다.
        if (wapageOnly)
            WriteWapageOptions(normalizedParameters);
        else
            WriteSettingValues(formItems, values);
        ValidateSavedSection(section, normalizedParameters);
        foreach (var parameter in normalizedParameters)
        {
            var oldValue = oldValues.TryGetValue(GetParameterKey(parameter), out var value) ? value : "";
            if (!oldValue.Equals(parameter.Value, StringComparison.Ordinal))
            {
                if (GetParameterKey(parameter).Contains("PASSWORD", StringComparison.OrdinalIgnoreCase))
                    _logManager.WriteSettingModify(section, parameter.Name, "****", "****");
                else
                    _logManager.WriteSettingModify(section, parameter.Name, oldValue, parameter.Value);
            }
        }

        _logManager.WriteSettingSave(section);
    }

    public override IReadOnlyList<ST_SETTING_HISTORY> LoadHistory(EN_SETTING_TAB section, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _logManager.ReadSettingRecent(section);
    }

    private IReadOnlyList<ST_SETTING_FORM_ITEM> LoadFormItems()
    {
        string[] SelectItem(string header)
        {
            return new[]
            {
                header
            };
        }

        CCsvParser.ValidateRequiredHeaders(GetFormPath(), "JHMI_SETTING", FormHeaders.Select(SelectItem));
        global::Drilling.File.JHMI.CSettingFile.ST_SETTING_FORM_ITEM BuildSetting(global::System.Collections.Generic.IReadOnlyDictionary<string, string> row, int index)
        {
            var tab = NormalizeTab(CCsvParser.Get(row, "TAB"));
            var group = NormalizeSettingText(CCsvParser.Get(row, "GROUP"), "COMMON");
            var name = CCsvParser.Get(row, "NAME");
            var displayName = GetOrDefault(CCsvParser.Get(row, "DISPLAY NAME"), name);
            if (tab == "OPTION" && name.Equals("ALIGN_OFFSET_TOLERANCE", StringComparison.OrdinalIgnoreCase))
                group = "ALIGN";
            // Retain existing field configuration when an older schema/value file is deployed.
            if (tab == "OPTION" && group.Equals("VISION", StringComparison.OrdinalIgnoreCase))
                group = "REVIEW";
            if (tab == "OPTION" && name.Equals("CameraResolution", StringComparison.OrdinalIgnoreCase))
            {
                name = CSettingManager.ReviewCameraResolutionKey;
                displayName = name;
            }
            // USE=0일 때만 실행 조건을 별도로 전달한다. 원래 저장값은 USE=1 복귀 시 다시 사용한다.
            var use = CCsvParser.Get(row, "USE").Trim();
            (string Key, string Value)? runtimeSetting = null;
            if (tab == "OPTION" && use == "0")
            {
                if (name.Equals(CSettingManager.AutoRunMofLaserKey, StringComparison.OrdinalIgnoreCase))
                    runtimeSetting = (CSettingManager.AutoRunMofLaserKey, "ON");
                else if (name.Equals(CSettingManager.ManualMofShiftOffsetRangeKey, StringComparison.OrdinalIgnoreCase))
                    runtimeSetting = (CManualMofShiftOffset.RangeUseKey, "0");
            }
            var isAxisMin = tab == "MOTOR" && name.Equals(CInterLockManager.AxisPositionLimitMinKey, StringComparison.OrdinalIgnoreCase);
            var isAxisMax = tab == "MOTOR" && name.Equals(CInterLockManager.AxisPositionLimitMaxKey, StringComparison.OrdinalIgnoreCase);
            return new ST_SETTING_FORM_ITEM(
                tab,
                group,
                name,
                displayName,
                isAxisMin || isAxisMax ? EN_RECIPE_DATA_TYPE.Double : ReadDataType(CCsvParser.Get(row, "DATA TYPE")),
                CCsvParser.Get(row, "UNIT"), 
                ReadBool(CCsvParser.Get(row, "SHOW"), true) && !(tab == "OPTION" && name.Equals(CSettingManager.WapageAlignBaseToleranceKey, StringComparison.OrdinalIgnoreCase)),
                ReadBool(use, true),
                CCsvParser.Get(row, "VALUE"), 
                isAxisMin ? -AxisLimit : isAxisMax ? 0 : ReadDouble(CCsvParser.Get(row, "MIN"), 0.0),
                isAxisMin ? 0 : isAxisMax ? AxisLimit : ReadDouble(CCsvParser.Get(row, "MAX"), 0.0),
                isAxisMin ? AxisMinDescription : isAxisMax ? AxisMaxDescription : CCsvParser.Get(row, "DESCRIPTION"),
                index + 1, 
                CCsvParser.GetExtra(row, FormHeaders),
                RuntimeSetting: runtimeSetting
            );
        }

        bool ShouldIncludeItem(global::Drilling.File.JHMI.CSettingFile.ST_SETTING_FORM_ITEM item)
        {
            return !string.IsNullOrWhiteSpace(item.Tab) && !string.IsNullOrWhiteSpace(item.Name);
        }

        var formItems = ReadSettingRows(GetFormPath(), isForm: true).Select(BuildSetting).Where(ShouldIncludeItem).ToArray();
        return AppendBuiltInFormItems(formItems);
    }

    private static IReadOnlyList<ST_SETTING_FORM_ITEM> AppendBuiltInFormItems(IReadOnlyList<ST_SETTING_FORM_ITEM> formItems)
    {
        string SelectItem(global::Drilling.File.JHMI.CSettingFile.ST_SETTING_FORM_ITEM item)
        {
            return CreateKey(item.Tab, item.Name);
        }

        var existingKeys = formItems.Select(SelectItem).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var merged = new List<ST_SETTING_FORM_ITEM>(formItems);
        // Preserve a site-specific legacy form default when the stored values file is incomplete.
        var legacyTolerance = formItems.FirstOrDefault(p => p.Tab == "OPTION" &&
            p.Name.Equals(CSettingManager.WapageAlignBaseToleranceKey, StringComparison.OrdinalIgnoreCase))?.DefaultValue;
        foreach (var item in CreateScannerFormItems().Append(new ST_SETTING_FORM_ITEM(
            "OPTION", "REVIEW", CVisionProtocol.MaxHoleCountPerLineSettingKey, "MaxHoleCountPerLine", EN_RECIPE_DATA_TYPE.Int, "count", true, true,
            CVisionProtocol.DefaultMaxHoleCountPerLine.ToString(CultureInfo.InvariantCulture), 1, CVisionProtocol.MaximumMarkCount,
            "1001 송신·1003 수신 배열의 고정 칸 수; Count는 실제 유효 개수; 송신 잔여 칸은 모든 필드 -1; 수신 Count 초과 시 HEAVY 알람 및 검사 중단", 38)).Append(new ST_SETTING_FORM_ITEM(
            "OPTION", "REVIEW", CSettingManager.VisionCameraResolutionKey, CSettingManager.ReviewCameraResolutionKey, EN_RECIPE_DATA_TYPE.Double, "mm/pixel", true, true,
            CSettingManager.DefaultVisionCameraResolution.ToString("R", CultureInfo.InvariantCulture), 0, 0,
            "리뷰 카메라 1 pixel당 길이(mm); 오차(mm)=이 값 x 수신 nResolution x (Target-Hole); Vision Flip 적용 후 Tolerance 판정; 양의 유한값만 저장", 39))
            .Concat(CreateAlignFormItems(legacyTolerance))
            .Concat(CreateOffsetScaleFormItems())
            .Concat(CreateReviewLevelFormItems())
            .Concat(CDistortionIndex.GateToRear.Select(index => DistortionForm(index, motor: false)))
            .Concat(CreateTiltFormItems())
            .Append(new ST_SETTING_FORM_ITEM(
                "OPTION", "TEST", CSettingManager.AutoRunMofLaserKey, "AutoRun Mof Laser ON OFF", EN_RECIPE_DATA_TYPE.Bool, "", true, true,
                "OFF", 0, 1, "평가기간 오토런 내 Mof시 Laser ON 여부 ( ON = LASER ON / OFF - LASER OFF)", 57))
            .Append(new ST_SETTING_FORM_ITEM(
                "OPTION", "TEST", Drilling.Common.Automation.CProtectWindowPermit.OptionKey, "PTW Manual Emission Exception", EN_RECIPE_DATA_TYPE.Bool, "", true, true,
                "OFF", 0, 1, "기본 OFF · ON은 보호윈도우가 없을 때 수동 작업별 경고 확인 후 해당 작업만 허용합니다. AUTO 출사 및 통신 이상은 예외 불가", 59))
            .Append(new ST_SETTING_FORM_ITEM(
                "OPTION", "TEST", CSettingManager.ManualMofShiftOffsetRangeKey, CManualMofShiftOffset.RangeName, EN_RECIPE_DATA_TYPE.Double, "mm", true, true,
                CManualMofShiftOffset.DefaultRange.ToString(CultureInfo.InvariantCulture), 0, double.MaxValue,
                "Manual MOF 동작시 사용할 Shift Offset의 최대 범위 (+-)", 58)))
        {
            if (existingKeys.Add(CreateKey(item.Tab, item.Name)))
            {
                merged.Add(item);
            }
        }

        return merged;
    }

    private const double AxisLimit = 10000;
    private const string AxisMinDescription = "MIN은 0 또는 음수만 허용. 하한 = Set Pos + MIN. MIN·MAX 모두 0이면 감시 해제.";
    private const string AxisMaxDescription = "MAX는 0 또는 양수만 허용. 상한 = Set Pos + MAX. MIN·MAX 모두 0이면 감시 해제.";

    private static IEnumerable<ST_SETTING_FORM_ITEM> CreateTiltFormItems()
    {
        yield return new("OPTION", "PM", CTiltOperationPassword.XpsKey, "XPS Unlock Password",
            EN_RECIPE_DATA_TYPE.String, "", true, true, "", 0, 0, "MONITOR SCANNER TILT 조작 잠금 해제 비밀번호", 59);
        yield return new("OPTION", "PM", CTiltOperationPassword.DoeKey, "DOE Tilt Unlock Password",
            EN_RECIPE_DATA_TYPE.String, "", true, true, "", 0, 0, "MONITOR DOE TILT 조작 잠금 해제 비밀번호", 60);
        yield return new("MOTOR", "AXIS", CInterLockManager.AxisPositionLimitMinKey, "Axis Pos Min",
            EN_RECIPE_DATA_TYPE.Double, "mm", true, true, "0", -AxisLimit, 0, AxisMinDescription, 61);
        yield return new("MOTOR", "AXIS", CInterLockManager.AxisPositionLimitMaxKey, "Axis Pos Max",
            EN_RECIPE_DATA_TYPE.Double, "mm", true, true, "0", 0, AxisLimit, AxisMaxDescription, 62);

        var order = 63;
        for (var head = 1; head <= 8; head++)
        {
            foreach (var suffix in new[] { "TILT_L", "TILT_R", "Z" })
            {
                var axis = $"SCANNER{head}_{suffix}";
                yield return new("MOTOR", "AXIS", axis + CInterLockManager.AxisPositionLimitSetPosSuffix, axis + " Set Pos",
                    EN_RECIPE_DATA_TYPE.Double, "mm", true, true, "0", -AxisLimit, AxisLimit,
                    "Set Pos + MIN ~ Set Pos + MAX 범위 이탈 시 경고만 표시. AUTO RUN 허용.", order++);
            }
        }
    }

    private static ST_SETTING_FORM_ITEM DistortionForm(int index, bool motor)
    {
        var slot = CDistortionIndex.Slot(index);
        var label = $"{CDistortionIndex.PairLabel(index)} · POS{CDistortionIndex.ResultPosition(index)} · 기판 Gate→Rear 1→2→3";
        var position = CDistortionIndex.MotorKey(index);
        return motor
            ? new("MOTOR", "ALIGN", position, $"Index {index} Stage Y Position", EN_RECIPE_DATA_TYPE.Double, "mm", false, true,
                (2000 - slot * 500).ToString(CultureInfo.InvariantCulture), -10000, 10000,
                $"{label} · 구형 설정 보관용. 측정에는 Recipe의 AK1 기준 DK 거리를 사용합니다.", 44 + slot)
            : new("OPTION", "RUNOPTION", CDistortionIndex.UseKey(index), $"Distortion Index {index}", EN_RECIPE_DATA_TYPE.Bool, "", true, true,
                "0", 0, 1, $"{label} · 0=미선택, 1=선택. Recipe의 {CDistortionIndex.PairKey(index)}에서 POS0 기준 절대 목표를 계산합니다.", 45 + slot);
    }

    private static IEnumerable<ST_SETTING_FORM_ITEM> CreateOffsetScaleFormItems()
    {
        yield return new("OPTION", "REVIEW", "REVIEW_OFFSET_SCALE", "Review Offset Scale", EN_RECIPE_DATA_TYPE.Int, "%", true, true,
            "100", 0, int.MaxValue, "가공 좌표 생성 시 저장된 Review Offset에 적용할 비율; 0%=미적용; 100%=원래 값; 200%=2배; 저장값과 설계 Masking/Chess 판정은 변경하지 않음", 48);
        yield return new("OPTION", "ALIGN", "ALIGN_OFFSET_SCALE", "Align Offset Scale", EN_RECIPE_DATA_TYPE.Int, "%", true, true,
            "100", 0, int.MaxValue, "가공 좌표 생성 시 저장된 Align Offset에 적용할 비율; 0%=미적용; 100%=원래 값; 200%=2배; 저장값과 설계 Masking/Chess 판정은 변경하지 않음", 49);
    }

    private static IEnumerable<ST_SETTING_FORM_ITEM> CreateReviewLevelFormItems()
    {
        yield return new("OPTION", "REVIEW", CReviewResultLevelSettings.Level1MaximumKey, "Review Level 1 Max",
            EN_RECIPE_DATA_TYPE.Double, "mm", true, true,
            CReviewResultLevelSettings.DefaultLevel1Maximum.ToString("R", CultureInfo.InvariantCulture), double.Epsilon, 1000.0,
            "|Result X|와 |Result Y| 중 큰 값이 이 값 이하이면 Level 1", 50);
        yield return new("OPTION", "REVIEW", CReviewResultLevelSettings.Level2MaximumKey, "Review Level 2 Max",
            EN_RECIPE_DATA_TYPE.Double, "mm", true, true,
            CReviewResultLevelSettings.DefaultLevel2Maximum.ToString("R", CultureInfo.InvariantCulture), double.Epsilon, 1000.0,
            "Level 1 Max 초과부터 이 값 이하까지 Level 2", 51);
        yield return new("OPTION", "REVIEW", CReviewResultLevelSettings.Level3MaximumKey, "Review Level 3 Max",
            EN_RECIPE_DATA_TYPE.Double, "mm", true, true,
            CReviewResultLevelSettings.DefaultLevel3Maximum.ToString("R", CultureInfo.InvariantCulture), double.Epsilon, 1000.0,
            "Level 2 Max 초과부터 이 값 이하까지 Level 3; 초과값은 Level 4", 52);
        yield return new("OPTION", "REVIEW", CReviewResultLevelSettings.Level1ColorKey, "Review Level 1 Color",
            EN_RECIPE_DATA_TYPE.String, "color", true, true, CReviewResultLevelSettings.DefaultLevel1Color, 0, 0,
            "Review Level 1 표시 색상 (#RRGGBB)", 53);
        yield return new("OPTION", "REVIEW", CReviewResultLevelSettings.Level2ColorKey, "Review Level 2 Color",
            EN_RECIPE_DATA_TYPE.String, "color", true, true, CReviewResultLevelSettings.DefaultLevel2Color, 0, 0,
            "Review Level 2 표시 색상 (#RRGGBB)", 54);
        yield return new("OPTION", "REVIEW", CReviewResultLevelSettings.Level3ColorKey, "Review Level 3 Color",
            EN_RECIPE_DATA_TYPE.String, "color", true, true, CReviewResultLevelSettings.DefaultLevel3Color, 0, 0,
            "Review Level 3 표시 색상 (#RRGGBB)", 55);
        yield return new("OPTION", "REVIEW", CReviewResultLevelSettings.Level4ColorKey, "Review Level 4 Color",
            EN_RECIPE_DATA_TYPE.String, "color", true, true, CReviewResultLevelSettings.DefaultLevel4Color, 0, 0,
            "Review Level 4 표시 색상 (#RRGGBB)", 56);
    }

    private static IEnumerable<ST_SETTING_FORM_ITEM> CreateAlignFormItems(string? legacyTolerance)
    {
        yield return new("OPTION", "ALIGN", CDistortionMode.SettingKey, "Distortion Mode", EN_RECIPE_DATA_TYPE.Int,
            "", true, true, "1", 1, 2, CDistortionMode.Description, 41);
        yield return new("OPTION", "ALIGN", CSettingManager.AlignCameraResolutionKey, CSettingManager.AlignCameraResolutionKey,
            EN_RECIPE_DATA_TYPE.Double, "mm/pixel", true, true,
            CSettingManager.DefaultAlignCameraResolution.ToString("R", CultureInfo.InvariantCulture), 0, 0,
            "CAM별 X/Y 허용범위(mm)를 이 분해능(mm/pixel)으로 나누어 pixel로 환산합니다.", 40);
        var defaultRange = legacyTolerance ?? CSettingManager.DefaultWapageAlignBaseTolerance.ToString("R", CultureInfo.InvariantCulture);
        for (var camera = 1; camera <= 4; camera++)
        foreach (var axis in new[] { "X", "Y" })
            yield return new("OPTION", "ALIGN", CSettingManager.WapageToleranceKey(camera, axis), $"Warpage CAM{camera} Range {axis}",
                EN_RECIPE_DATA_TYPE.Double, "mm", true, true, defaultRange, 0, 0,
                $"CAM{camera} {axis}축 허용범위입니다. 0 이상의 값을 mm로 입력합니다.", 60 + (camera - 1) * 2 + (axis == "Y" ? 1 : 0));
        yield return new("OPTION", "ALIGN", CAlignKeyMarginSettings.MarginXKey, "AK Margin X",
            EN_RECIPE_DATA_TYPE.Double, "mm", true, true,
            CAlignKeyMarginSettings.DefaultMarginX.ToString("R", CultureInfo.InvariantCulture), 0, 3000,
            "Glass X edge에서 Align Key 중심까지의 공통 설계 거리; 모든 Recipe에 동일 적용", 42);
        yield return new("OPTION", "ALIGN", CAlignKeyMarginSettings.MarginYKey, "AK Margin Y",
            EN_RECIPE_DATA_TYPE.Double, "mm", true, true,
            CAlignKeyMarginSettings.DefaultMarginY.ToString("R", CultureInfo.InvariantCulture), 0, 3000,
            "Glass Y edge에서 Align Key 중심까지의 공통 설계 거리; 모든 Recipe에 동일 적용", 43);
        // @파일 [Wapage] 기본값 - 기존 설정에는 전역 OFF와 CAM 4개 ON을 보완하고 CAM 선택은 Correction에서만 편집한다.
        yield return new("OPTION", "ALIGN", ST_WAPAGE_SELECTION.UseKey, "Wapage Use",
            EN_RECIPE_DATA_TYPE.Bool, "", true, true, "OFF", 0, 1,
            "Wapage 측정 사용 여부. 카메라 선택은 Correction의 Wapage Set에서 저장합니다.", 44);
        for (var camera = 1; camera <= 4; camera++)
            yield return new("OPTION", "ALIGN", ST_WAPAGE_SELECTION.CameraKey(camera), $"Wapage CAM{camera} Use",
                EN_RECIPE_DATA_TYPE.Bool, "", false, true, "ON", 0, 1, $"Wapage CAM{camera} 측정 선택", 44 + camera);
        foreach (var index in CDistortionIndex.GateToRear)
            yield return DistortionForm(index, motor: true);
    }

    private static IEnumerable<ST_SETTING_FORM_ITEM> CreateScannerFormItems()
    {
        yield return new("OPTION", "SCANNER", CSettingManager.MofShotDirectionKey, "MOF Shot Direction",
            EN_RECIPE_DATA_TYPE.Int, "", true, true,
            CSettingManager.DefaultMofShotDirection.ToString(CultureInfo.InvariantCulture), 0, 2,
            "0 = 스캐너별 오름차순 / 1 = 설계기준 - -> + / 2 = 설계기준 + -> -", 83);
        yield return new("OPTION", "SCANNER", CSettingManager.MofZeroToleranceKey, "MOF Zero Tolerance",
            EN_RECIPE_DATA_TYPE.Int, "count", true, true,
            CSettingManager.DefaultMofZeroTolerance.ToString(CultureInfo.InvariantCulture), 0, CSettingManager.MaxMofZeroTolerance,
            "MOF 가공 전 초기화 후 허용할 축별 잔류 카운트의 절댓값입니다. 5는 -5~+5 허용. 0은 정확히 0만 허용.", 84);
        for (var headNo = 1; headNo <= 8; headNo++)
        {
            yield return new ST_SETTING_FORM_ITEM(
                "OPTION", 
                "SCANNER", 
                $"H{headNo:00}_SCANNER_DIO_NO", 
                $"H{headNo:00} Scanner DIO No", 
                EN_RECIPE_DATA_TYPE.Int, 
                "bit", 
                true, 
                true, 
                "-1", 
                0, 
                63, 
                $"H{headNo:00} manual scanner DIO output bit number on GX axis", 
                84 + headNo
            );
            yield return new ST_SETTING_FORM_ITEM("OPTION", "SCANNER", $"H{headNo:00}_SCANNER_Z_USE", $"H{headNo:00} Scanner Z Use", EN_RECIPE_DATA_TYPE.Bool, "", true, true, "OFF", 0, 1, $"H{headNo:00} 스캐너 Z축 사용 여부", 100 + (headNo * 2));
            yield return new ST_SETTING_FORM_ITEM(
                "OPTION", 
                "SCANNER", 
                $"H{headNo:00}_SCANNER_Z_AXIS", 
                $"H{headNo:00} Scanner Z Axis", 
                EN_RECIPE_DATA_TYPE.String, 
                "", 
                true, 
                true, 
                $"Z{headNo}", 
                0, 
                0, 
                $"H{headNo:00} Automation1 스캐너 Z축 이름", 
                101 + (headNo * 2)
            );
        }
    }

    private Dictionary<string, string> LoadSettingValues()
    {
        var valuePath = GetValuePath();
        string[] SelectItem(string header)
        {
            return new[]
            {
                header
            };
        }

        if (System.IO.File.Exists(valuePath))
        {
            CCsvParser.ValidateRequiredHeaders(valuePath, "Setting.csv", ValueHeaders.Select(SelectItem));
        }

        bool HasSettingValueKey(global::System.Collections.Generic.IReadOnlyDictionary<string, string> row)
        {
            return !string.IsNullOrWhiteSpace(CCsvParser.Get(row, "TAB")) && !string.IsNullOrWhiteSpace(CCsvParser.Get(row, "NAME"));
        }

        string SelectGroupKey(global::System.Collections.Generic.IReadOnlyDictionary<string, string> row)
        {
            return CreateKey(CCsvParser.Get(row, "TAB"), CCsvParser.Get(row, "NAME"));
        }

        string SelectKey(global::System.Linq.IGrouping<string, global::System.Collections.Generic.IReadOnlyDictionary<string, string>> group)
        {
            return group.Key;
        }

        string SelectValue(global::System.Linq.IGrouping<string, global::System.Collections.Generic.IReadOnlyDictionary<string, string>> group)
        {
            return CCsvParser.Get(group.Last(), "VALUE");
        }

        return ReadSettingRows(valuePath, isForm: false).Where(HasSettingValueKey).GroupBy(SelectGroupKey, StringComparer.OrdinalIgnoreCase).ToDictionary(SelectKey, SelectValue, StringComparer.OrdinalIgnoreCase);
    }

    // @파일 [Distortion] 구형 0·1·2와 신규 3·2·1은 1·2의 의미가 다르다.
    // 양식/값 파일과 사용 여부/위치 세트를 각각 판별한다. 읽을 때는 원본을 쓰지 않는다.
    // 구형 외부 양식에 남은 공통 배율은 설정 목록과 저장 대상에서 제외한다.
    private static bool IsRetiredEncoderScale(IReadOnlyDictionary<string, string> row) =>
        NormalizeTab(CCsvParser.Get(row, "TAB")) == "OPTION" &&
        CCsvParser.Get(row, "NAME").Trim().Equals("SCAN_ENCODER_SCALE", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<IReadOnlyDictionary<string, string>> ReadSettingRows(string path, bool isForm)
    {
        var rows = CCsvParser.Read(path).Where(row => !IsRetiredEncoderScale(row)).ToArray();
        Normalize("OPTION", "RUNOPTION_DISTORTION_GROUP0_USE", CDistortionIndex.UseKey);
        Normalize("MOTOR", "DK0_STAGE_Y_POSITION", CDistortionIndex.MotorKey);
        return rows;

        void Normalize(string tab, string legacyZero, Func<int, string> key)
        {
            var at = CDistortionIndexMigration.LegacyRows(rows,
                row => NormalizeTab(CCsvParser.Get(row, "TAB")) == tab ? CCsvParser.Get(row, "NAME").Trim() : null,
                legacyZero, key, path);
            if (at is null)
            {
                // Pre-12.22.1 forms already use 3/2/1 names, but describe the old physical DK pairs.
                if (!isForm) return;
                foreach (var index in CDistortionIndex.GateToRear)
                {
                    var row = Array.FindIndex(rows, r => NormalizeTab(CCsvParser.Get(r, "TAB")) == tab &&
                        CCsvParser.Get(r, "NAME").Trim().Equals(key(index), StringComparison.OrdinalIgnoreCase));
                    if (row < 0) continue;
                    var item = DistortionForm(index, motor: tab == "MOTOR");
                    var migrated = new Dictionary<string, string>(rows[row], StringComparer.OrdinalIgnoreCase);
                    if (tab == "MOTOR") migrated["SHOW"] = "0";
                    var description = CCsvParser.Get(rows[row], "DESCRIPTION");
                    if (description.Contains("Stage Y", StringComparison.OrdinalIgnoreCase) ||
                        description.Contains("Rear→Gate", StringComparison.Ordinal))
                        migrated["DESCRIPTION"] = item.Description;
                    rows[row] = migrated;
                }
                return;
            }

            // Rename by original row, not by sequential key replacement (1 and 2 exchange places).
            for (int slot = 0; slot < 3; slot++)
            {
                var index = CDistortionIndex.FromSlot(slot);
                var migrated = new Dictionary<string, string>(rows[at[slot]], StringComparer.OrdinalIgnoreCase) { ["NAME"] = key(index) };
                if (isForm)
                {
                    var item = DistortionForm(index, motor: tab == "MOTOR");
                    migrated["DISPLAY NAME"] = item.DisplayName;
                    if (tab == "MOTOR") migrated["SHOW"] = "0";
                    migrated["DESCRIPTION"] = item.Description;
                }
                rows[at[slot]] = migrated;
            }
        }
    }

    private static bool IsWapageFlag(string key) => key.ToUpperInvariant() is
        ST_WAPAGE_SELECTION.UseKey or "PROCESS_WAPAGE_CAM1_USED" or "PROCESS_WAPAGE_CAM2_USED"
        or "PROCESS_WAPAGE_CAM3_USED" or "PROCESS_WAPAGE_CAM4_USED";

    private void WriteWapageOptions(IReadOnlyList<ST_SYSTEM_PARAMETER> edits)
    {
        var path = GetValuePath();
        var rows = CCsvParser.Read(path).Where(row => !IsRetiredEncoderScale(row)).ToList();
        foreach (var edit in edits)
        {
            var index = rows.FindLastIndex(row => CCsvParser.Get(row, "TAB").Equals("OPTION", StringComparison.OrdinalIgnoreCase) &&
                CCsvParser.Get(row, "NAME").Equals(edit.Key, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                rows.Add(new Dictionary<string, string> { ["TAB"] = "OPTION", ["NAME"] = edit.Key, ["VALUE"] = edit.Value });
            else
                rows[index] = new Dictionary<string, string>(rows[index], StringComparer.OrdinalIgnoreCase) { ["VALUE"] = edit.Value };
        }
        CCsvParser.Write(path, ValueHeaders, rows);
    }

    private void WriteSettingValues(IReadOnlyList<ST_SETTING_FORM_ITEM> formItems, IReadOnlyDictionary<string, string> values)
    {
        bool ShouldWriteValue(ST_SETTING_FORM_ITEM item)
        {
            // 사용 중지한 항목은 기존 저장값만 보존하고 새 기본값을 기록하지 않는다.
            return item.Use || values.ContainsKey(CreateKey(item.Tab, item.Name));
        }

        global::System.Collections.Generic.Dictionary<string, string> BuildSettingValueRow(global::Drilling.File.JHMI.CSettingFile.ST_SETTING_FORM_ITEM item)
        {
            return new Dictionary<string, string>
            {
                ["TAB"] = item.Tab,
                ["NAME"] = item.Name,
                ["VALUE"] = GetValue(values, item.Tab, item.Name, item.DefaultValue)
            };
        }

        var rows = formItems.Where(ShouldWriteValue).Select(BuildSettingValueRow);
        CCsvParser.Write(GetValuePath(), ValueHeaders, rows);
    }

    private void ValidateSavedSection(EN_SETTING_TAB section, IReadOnlyList<ST_SYSTEM_PARAMETER> expectedParameters)
    {
        var actualValues = LoadSettingValues();
        var sectionTab = ToTabText(section);
        foreach (var expectedParameter in expectedParameters)
        {
            var parameterKey = GetParameterKey(expectedParameter);
            var key = CreateKey(sectionTab, parameterKey);
            if (!actualValues.TryGetValue(key, out var actualValue))
            {
                throw new InvalidDataException($"Setting CSV validation failed. Missing parameter: {sectionTab}/{parameterKey}");
            }

            if (!actualValue.Equals(expectedParameter.Value, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Setting CSV validation failed. {sectionTab}/{parameterKey}: expected '{expectedParameter.Value}', actual '{actualValue}'");
            }
        }
    }

    private static void ValidateSectionParameters(string sectionTab, IReadOnlyList<ST_SYSTEM_PARAMETER> parameters, IReadOnlyList<ST_SETTING_FORM_ITEM> formItems)
    {
        bool ShouldIncludeItem(global::Drilling.File.JHMI.CSettingFile.ST_SETTING_FORM_ITEM item)
        {
            return item.Use && item.Tab.Equals(sectionTab, StringComparison.OrdinalIgnoreCase);
        }

        string SelectName(global::Drilling.File.JHMI.CSettingFile.ST_SETTING_FORM_ITEM item)
        {
            return item.Name;
        }

        var formItemsByName = formItems.Where(ShouldIncludeItem).ToDictionary(SelectName, StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parameters)
        {
            var parameterKey = GetParameterKey(parameter);
            if (!formItemsByName.TryGetValue(parameterKey, out var formItem))
            {
                throw new InvalidDataException($"Setting save blocked. Unknown parameter: {sectionTab}/{parameter.Name}");
            }

            var value = parameter.Value.Trim();
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidDataException($"Setting save blocked. {formItem.DisplayName} cannot be empty.");
            }

            var validationMessage = formItem.DataType switch
            {
                EN_RECIPE_DATA_TYPE.Int => ValidateIntParameter(formItem, value),
                EN_RECIPE_DATA_TYPE.Double => ValidateDoubleParameter(formItem, value),
                EN_RECIPE_DATA_TYPE.Bool => ValidateBoolParameter(formItem, value),
                _ => ""
            };
            if (!string.IsNullOrWhiteSpace(validationMessage))
            {
                throw new InvalidDataException(validationMessage);
            }
        }

        if (sectionTab.Equals("OPTION", StringComparison.OrdinalIgnoreCase))
        {
            _ = CReviewResultLevelSettings.Read(parameters);
        }
    }

    private static string GetParameterKey(ST_SYSTEM_PARAMETER parameter)
    {
        return string.IsNullOrWhiteSpace(parameter.Key) ? parameter.Name : parameter.Key;
    }

    private static string ValidateIntParameter(ST_SETTING_FORM_ITEM formItem, string value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return $"Setting save blocked. {formItem.DisplayName} must be an integer.";
        }

        return ValidateNumericRange(formItem, parsed);
    }

    private static string ValidateDoubleParameter(ST_SETTING_FORM_ITEM formItem, string value)
    {
        if (formItem.Tab == "OPTION" && formItem.Name.Equals(CSettingManager.ManualMofShiftOffsetRangeKey, StringComparison.OrdinalIgnoreCase)
            && !CManualMofShiftOffset.TryParseRange(value, out _))
            return CManualMofShiftOffset.InvalidRangeMessage;

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) || !double.IsFinite(parsed))
        {
            return $"Setting save blocked. {formItem.DisplayName} must be numeric.";
        }

        if (formItem.Unit.Equals("sign", StringComparison.OrdinalIgnoreCase) && parsed != -1.0 && parsed != 1.0)
        {
            return $"Setting save blocked. {formItem.DisplayName} must be -1 or +1.";
        }

        if (formItem.Tab == "OPTION" && (formItem.Name.Equals(CSettingManager.ReviewCameraResolutionKey, StringComparison.OrdinalIgnoreCase) || formItem.Name.Equals(CSettingManager.AlignCameraResolutionKey, StringComparison.OrdinalIgnoreCase)) && parsed <= 0)
            return $"Setting save blocked. {formItem.DisplayName} must be greater than 0 mm/pixel.";
        if (formItem.Tab == "OPTION" && (CSettingManager.IsWapageToleranceKey(formItem.Name) || formItem.Name.Equals(CSettingManager.WapageAlignBaseToleranceKey, StringComparison.OrdinalIgnoreCase)) && parsed < 0)
            return $"Setting save blocked. {formItem.DisplayName} must be 0 or greater mm.";

        return ValidateNumericRange(formItem, parsed);
    }

    private static string ValidateBoolParameter(ST_SETTING_FORM_ITEM formItem, string value)
    {
        var normalized = value.Trim().ToUpperInvariant();
        return normalized is "ON" or "OFF" or "TRUE" or "FALSE" or "1" or "0" or "YES" or "NO" ? "" : $"Setting save blocked. {formItem.DisplayName} must be ON/OFF or TRUE/FALSE.";
    }

    private static string ValidateNumericRange(ST_SETTING_FORM_ITEM formItem, double value)
    {
        if (!formItem.Min.Equals(formItem.Max) && (value < formItem.Min || value > formItem.Max))
        {
            return $"Setting save blocked. {formItem.DisplayName} must be between {formItem.Min:0.###} and {formItem.Max:0.###}.";
        }

        return "";
    }

    private string GetFormPath()
    {
        return Path.Combine(configRoot, "JHMI_SETTING.csv");
    }

    private string GetValuePath()
    {
        return Path.Combine(_settingDirectory, "Setting.csv");
    }

    private static string GetValue(IReadOnlyDictionary<string, string> values, string tab, string name, string defaultValue)
    {
        if (values.TryGetValue(CreateKey(tab, name), out var value))
            return value;
        // Apply a shared tolerance only to axes without their own stored value, including on a partial save.
        if (tab.Equals("OPTION", StringComparison.OrdinalIgnoreCase) && CSettingManager.IsWapageToleranceKey(name)
            && values.TryGetValue(CreateKey(tab, CSettingManager.WapageAlignBaseToleranceKey), out var shared))
            return shared;
        // A renamed Review parameter continues to use the previously taught resolution.
        if (tab.Equals("OPTION", StringComparison.OrdinalIgnoreCase) && name.Equals(CSettingManager.ReviewCameraResolutionKey, StringComparison.OrdinalIgnoreCase)
            && values.TryGetValue(CreateKey(tab, "CameraResolution"), out var legacy))
            return legacy;
        return defaultValue;
    }

    private static string CreateKey(string tab, string name)
    {
        return $"{NormalizeTab(tab)}|{name.Trim().ToUpperInvariant()}";
    }

    private static string NormalizeTab(string value)
    {
        var normalized = value.Trim().ToUpperInvariant();
        return normalized switch
        {
            "IO" => "IO",
            "POSITION" => "OPTION",
            "OPTION" or "INTERFACE" or "MOTOR" or "ALARM" => normalized,
            _ => normalized
        };
    }

    private static string NormalizeSettingText(string value, string defaultValue)
    {
        return string.IsNullOrWhiteSpace(value) ? defaultValue : value.Trim().ToUpperInvariant();
    }

    private static string GetOrDefault(string value, string defaultValue)
    {
        return string.IsNullOrWhiteSpace(value) ? defaultValue : value;
    }

    private static EN_RECIPE_DATA_TYPE ReadDataType(string value)
    {
        return value.Trim().ToUpperInvariant() switch
        {
            "INT" => EN_RECIPE_DATA_TYPE.Int,
            "DOUBLE" => EN_RECIPE_DATA_TYPE.Double,
            "BOOL" => EN_RECIPE_DATA_TYPE.Bool,
            _ => EN_RECIPE_DATA_TYPE.String
        };
    }

    private static bool ReadBool(string value, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        return value.Equals("1", StringComparison.OrdinalIgnoreCase) || value.Equals("TRUE", StringComparison.OrdinalIgnoreCase) || value.Equals("USE", StringComparison.OrdinalIgnoreCase) || value.Equals("ON", StringComparison.OrdinalIgnoreCase);
    }

    private static int ReadInt(string value, int defaultValue)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : defaultValue;
    }

    private static double ReadDouble(string value, double defaultValue)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : defaultValue;
    }

    private static string ToTabText(EN_SETTING_TAB section)
    {
        return section switch
        {
            EN_SETTING_TAB.Io => "IO",
            _ => section.ToString().ToUpperInvariant()};
    }

    private sealed record ST_SETTING_FORM_ITEM(
        string Tab, 
        string Group, 
        string Name, 
        string DisplayName, 
        EN_RECIPE_DATA_TYPE DataType, 
        string Unit, 
        bool Show, 
        bool Use, 
        string DefaultValue, 
        double Min, 
        double Max, 
        string Description, 
        int DisplayOrder, 
        IReadOnlyDictionary<string, string>? Extra = null,
        (string Key, string Value)? RuntimeSetting = null
    );
}
