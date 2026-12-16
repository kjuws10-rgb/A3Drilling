using System.Globalization;
using Drilling.Common.Recipe;

namespace Drilling.Common.Managers;

public static class CManualMofShiftOffset
{
    public const double DefaultRange = 10.0;
    // 런타임에만 전달하는 USE 플래그. 한도 0 mm와 제한 해제는 구분해야 한다.
    public const string RangeUseKey = CSettingManager.ManualMofShiftOffsetRangeKey + "_USE";
    public const string RangeName = "Manual MOF Shift Offset Range";
    public const string InvalidRangeMessage = "Setting-Common-Test의 " + RangeName + " 값을 확인해 주세요. 0 이상의 유한한 숫자만 설정할 수 있습니다.";

    public static bool TryParseRange(string? text, out double range) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out range) && double.IsFinite(range) && range >= 0;

    public static double? ReadRange(IReadOnlyDictionary<string, string> parameters)
    {
        if (parameters.TryGetValue(RangeUseKey, out var use) && use == "0")
            return null;
        if (!parameters.TryGetValue(CSettingManager.ManualMofShiftOffsetRangeKey, out var text))
            return DefaultRange;
        return TryParseRange(text, out var range) ? range : throw new InvalidOperationException(InvalidRangeMessage);
    }

    public static void ValidateRequest(ST_MANUAL_SHIFT_OFFSET_RUN run, IEnumerable<ST_SYSTEM_PARAMETER> options)
    {
        var limits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var option in options)
        {
            if (string.Equals(option.Key, RangeUseKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(option.Key, CSettingManager.ManualMofShiftOffsetRangeKey, StringComparison.OrdinalIgnoreCase))
                limits[option.Key] = option.Value;
        }
        var range = ReadRange(limits);
        if (RangeError(run.InputX, run.InputY, range) is { } inputError)
            throw new InvalidOperationException(inputError);
        if (RangeError(run.TotalX, run.TotalY, range) is { } totalError)
            throw new InvalidOperationException("이번 가공 누적값이 범위를 벗어났습니다.\n" + totalError);
    }

    internal static double ReadAxis(IReadOnlyDictionary<string, string> parameters, string key)
    {
        if (!parameters.TryGetValue(key, out var text))
            return 0.0;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            throw new InvalidOperationException($"Shift Offset 입력값을 확인해 주세요. ({key})");
        return value;
    }

    // @보호 [수동MOF] 제한을 꺼도 X와 Y는 유한한 숫자여야 한다. 한도 0은 두 축 모두 0만 허용한다.
    public static string? RangeError(double x, double y, double? limitMm)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
            return "Shift Offset X, Y 입력값을 확인해 주세요.";
        if (limitMm is not { } range)
            return null;
        if (!double.IsFinite(range) || range < 0)
            return InvalidRangeMessage;
        var invalidX = Math.Abs(x) > range;
        var invalidY = Math.Abs(y) > range;
        if (!invalidX && !invalidY)
            return null;

        var input = invalidX && invalidY ? FormattableString.Invariant($"X {x} mm, Y {y} mm")
            : invalidX ? FormattableString.Invariant($"X {x} mm") : FormattableString.Invariant($"Y {y} mm");
        var limit = range == 0 ? "0" : $"±{range.ToString(CultureInfo.InvariantCulture)}";
        return $"Shift Offset {input} 값이 허용 범위({limit} mm)를 벗어났습니다.\n" +
            $"Setting-Common-Test의 {RangeName} 값을 확인해 주세요.";
    }
}
