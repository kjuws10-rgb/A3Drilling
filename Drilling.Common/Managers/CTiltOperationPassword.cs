namespace Drilling.Common.Managers;

public static class CTiltOperationPassword
{
    public const string XpsKey = "XPS_UNLOCK_PASSWORD";
    public const string DoeKey = "DOE_TILT_UNLOCK_PASSWORD";

    public static bool IsPasswordKey(string key) =>
        XpsKey.Equals(key, StringComparison.OrdinalIgnoreCase) || DoeKey.Equals(key, StringComparison.OrdinalIgnoreCase);
}
