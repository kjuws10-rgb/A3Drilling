using Drilling.Common.Interface;

namespace Drilling.UI.Menu.Menus;

public static class CMonitorHeadBatch
{
    public static async Task<ST_DEVICE_COMMAND_RESULT> RunAsync(IReadOnlyList<int> targets, bool continueAfterFailure,
        Func<int, string?> validate, Func<int, Task<ST_DEVICE_COMMAND_RESULT>> send)
    {
        var numbers = targets.Order().ToArray();
        if (numbers.Length is < 1 or > 8 || numbers.Any(n => n is < 0 or > 7) || numbers.Distinct().Count() != numbers.Length)
            return new(false, "명령을 보낼 Head를 확인하세요.");

        string? Check(int number)
        {
            try { return validate(number); }
            catch (Exception error) { return error.Message; }
        }

        // Opening and configuration changes require every target to pass before the first write.
        if (!continueAfterFailure)
            foreach (var n in numbers)
                if (Check(n) is { } reason)
                    return new(false, $"전체 미전송 · H{n + 1:00} {reason}");

        var confirmed = new List<int>();
        var failures = new List<string>();
        var skipped = new List<int>();
        foreach (var n in numbers)
        {
            if (!continueAfterFailure && failures.Count != 0)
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
        if (confirmed.Count != 0) summary.Add($"응답 확인 · {CMonitorLaserBatch.Heads(confirmed)}");
        summary.AddRange(failures);
        if (skipped.Count != 0) summary.Add($"미전송 · {CMonitorLaserBatch.Heads(skipped)}");
        return new(failures.Count == 0, string.Join(Environment.NewLine, summary));
    }
}
