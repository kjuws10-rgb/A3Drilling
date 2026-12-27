using Drilling.Common.Interface;

namespace Drilling.UI.Menu.Menus;

public static class CMonitorLaserBatch
{
    public static bool IsShutdown(string key) => key is "LASEROFF" or "GATEOFF" or "SHUTTERCLOSE";

    public static string Heads(IEnumerable<int> numbers) =>
        string.Join(", ", numbers.Select(n => $"H{n + 1:00}"));

    public static async Task<ST_DEVICE_COMMAND_RESULT> RunAsync(IReadOnlyList<int> targets, string key,
        Func<int, string?> validate, Func<int, Task<ST_DEVICE_COMMAND_RESULT>> send)
    {
        var shutdown = IsShutdown(key);
        if (!shutdown && key is not ("LASERON" or "GATEON" or "SHUTTEROPEN" or "EXTGATEENABLE" or
            "EXTGATEDISABLE" or "SETQSW" or "SETEPRF" or "SETSHG" or "SETQMODE"))
            return new(false, "복수 선택으로 실행할 수 없는 명령입니다.");
        return await CMonitorHeadBatch.RunAsync(targets, shutdown, validate, send);
    }

    public static EN_TALON_COMMAND Query(string key) => key switch
    {
        "LASERON" or "LASEROFF" => EN_TALON_COMMAND.GetLaserOnOff,
        "GATEON" or "GATEOFF" => EN_TALON_COMMAND.GetGateOpenClose,
        "SHUTTEROPEN" or "SHUTTERCLOSE" => EN_TALON_COMMAND.GetShutterOpenClose,
        "EXTGATEENABLE" or "EXTGATEDISABLE" => EN_TALON_COMMAND.GetExtGateEnableDisable,
        "SETQSW" => EN_TALON_COMMAND.GetQsw,
        "SETEPRF" => EN_TALON_COMMAND.GetEprf,
        "SETSHG" => EN_TALON_COMMAND.GetShg,
        "SETQMODE" => EN_TALON_COMMAND.GetQMode,
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    public static bool Matches(string key, int value, ST_TALON_STATUS status) =>
        status.LastError == EN_TALON_ERROR.Ok && (key switch
        {
            "LASERON" => status.LaserOn,
            "LASEROFF" => !status.LaserOn,
            "GATEON" => status.GateOpen,
            "GATEOFF" => !status.GateOpen,
            "SHUTTEROPEN" => status.ShutterOpen,
            "SHUTTERCLOSE" => !status.ShutterOpen,
            "EXTGATEENABLE" => status.ExtGateEnable,
            "EXTGATEDISABLE" => !status.ExtGateEnable,
            "SETQSW" => status.Qsw == value,
            "SETEPRF" => status.Eprf == value,
            "SETSHG" => status.ShgReadBackCount == value,
            "SETQMODE" => status.QMode == value,
            _ => false
        });
}
