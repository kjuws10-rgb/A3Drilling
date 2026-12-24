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
        var numbers = targets.Order().ToArray();
        if (numbers.Length is < 1 or > 8 || numbers.Any(n => n is < 0 or > 7) || numbers.Distinct().Count() != numbers.Length)
            return new(false, "명령을 보낼 Head를 확인하세요.");
        var shutdown = IsShutdown(key);
        if (!shutdown && key is not ("LASERON" or "GATEON" or "SHUTTEROPEN" or "EXTGATEENABLE" or
            "EXTGATEDISABLE" or "SETQSW" or "SETEPRF" or "SETSHG" or "SETQMODE"))
            return new(false, "복수 선택으로 실행할 수 없는 명령입니다.");

        string? Check(int number)
        {
            try { return validate(number); }
            catch (Exception error) { return error.Message; }
        }

        // Opening and configuration changes require every target to pass before the first write.
        if (!shutdown)
            foreach (var n in numbers)
                if (Check(n) is { } reason)
                    return new(false, $"전체 미전송 · H{n + 1:00} {reason}");

        var confirmed = new List<int>();
        var failures = new List<string>();
        var skipped = new List<int>();
        foreach (var n in numbers)
        {
            if (!shutdown && failures.Count != 0)
            {
                skipped.Add(n);
                continue;
            }
            if (Check(n) is { } reason)
            {
                failures.Add($"H{n + 1:00} 미전송 · {reason}");
                continue;
            }

            // Never repeat a write when the reply was lost. Closing other heads remains independent.
            try
            {
                var result = await send(n);
                if (result.IsSuccess) confirmed.Add(n);
                else failures.Add($"H{n + 1:00} 미확인 · {result.Message}");
            }
            catch (Exception error) { failures.Add($"H{n + 1:00} 미확인 · {error.Message}"); }
        }

        var summary = new List<string>();
        if (confirmed.Count != 0) summary.Add($"확인 완료 · {Heads(confirmed)}");
        summary.AddRange(failures);
        if (skipped.Count != 0) summary.Add($"미전송 · {Heads(skipped)}");
        return new(failures.Count == 0, string.Join(Environment.NewLine, summary));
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
