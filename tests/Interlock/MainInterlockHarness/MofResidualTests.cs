using System.Globalization;
using System.IO;
using Drilling.Common.Automation;

internal static class MofResidualTests
{
    public static async Task Run()
    {
        foreach (var count in new[] { -5, -2, 0, 2, 5 })
            await Check(5, count);
        await Check(5, 6, recovered: 5);
        await Check(5, -6, recovered: -5);
        Console.WriteLine("PASS MOF GX5 +/-2, inclusive +/-5 and +/-6 returning to range without another write");

        await Check(5, 6);
        await Check(5, -6);
        await Check(0, 0);
        await Check(0, 1);
        Console.WriteLine("PASS MOF persistent +/-6 timeout detail and strict zero tolerance");

        await Check(5, double.NaN);
        await Check(5, double.PositiveInfinity);
        await Check(-1, 0);
        await Check(6, 0);
        Console.WriteLine("PASS MOF invalid feedback and tolerances outside 0..5 rejected");
    }

    // A1/T1 GX5 is the field alarm axis. Other axes sit on opposite inclusive limits.
    private static async Task Check(int tolerance, double initial, double? recovered = null)
    {
        ST_MOF_ZERO_TARGET[] axes = [new(0, 1, "GX1"), new(1, 1, "GX5"), new(1, 2, "GX6")];
        int[] writes = [0, 0, 0], reads = [0, 0];
        void Require(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException($"GX5 {initial} (limit {tolerance}): {reason}");
        }

        Task Reset(ST_MOF_ZERO_TARGET target, CancellationToken token)
        {
            Interlocked.Increment(ref writes[Array.IndexOf(axes, target)]);
            return Task.CompletedTask;
        }

        Task<IReadOnlyList<double>> Read(int controller, IReadOnlyList<string> names, CancellationToken token)
        {
            int sample = Interlocked.Increment(ref reads[controller]);
            var current = sample > 1 && recovered.HasValue ? recovered.Value : initial;
            return Task.FromResult<IReadOnlyList<double>>(names.Select(name => name switch
            {
                "GX1" => (double)tolerance,
                "GX5" => current,
                "GX6" => -tolerance,
                _ => throw new InvalidOperationException($"Unknown axis {name}")
            }).ToArray());
        }

        Exception? failure = null;
        try
        {
            var operation = new CProcessMofZeroOperation(Reset, Read)
            {
                ToleranceCounts = tolerance,
                Timeout = TimeSpan.FromMilliseconds(700)
            };
            await operation.Execute(axes, CancellationToken.None);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            failure = ex;
        }

        if (tolerance is < 0 or > 5)
        {
            Require(failure is ArgumentOutOfRangeException && writes.Sum() == 0 && reads.Sum() == 0,
                "out-of-range tolerance must fail before I/O");
            return;
        }
        Require(writes is [1, 1, 1], "every axis must be reset exactly once");
        if (!double.IsFinite(initial))
        {
            Require(failure != null && failure is not TimeoutException && reads[1] == 1, "invalid count");
            return;
        }
        Require(reads.All(n => n > 0), "a controller was not read");
        if (Math.Abs(recovered ?? initial) <= tolerance)
        {
            Require(failure == null, failure?.Message ?? "");
            Require(reads[1] == (recovered.HasValue ? 2 : 1), "in-range count must complete immediately");
            return;
        }
        Require(failure is TimeoutException && reads[1] >= 2, "out-of-range count did not time out");
        if (tolerance == 5)
            Require(failure!.Message.Contains("GX5") && failure.Message.Contains("±5") &&
                failure.Message.Contains(initial.ToString(CultureInfo.InvariantCulture)), "missing axis, value or limit");
    }
}
