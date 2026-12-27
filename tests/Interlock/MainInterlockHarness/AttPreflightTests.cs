using Drilling.Common.Interface;
using Drilling.Common.Managers;

internal static class AttPreflightTests
{
    public static async Task Run()
    {
        var devices = new CInterfaceManager(simulationMode: true);
        try
        {
            for (var n = 0; n < 8; n++)
            {
                devices.Register(new(EN_INTERFACE_TYPE.Serial, EN_EQP_MODULE.Attenuator, n, $"SIM_{n}", "ATT",
                    false, true, ["SIM_ONLY", "57600", "NONE", "8", "ONE", "", "NONE"]));
                Require(devices.IsSimul(EN_EQP_MODULE.Attenuator, n), "Simulation required");
            }
            Task<ST_DEVICE_COMMAND_RESULT> Check(int n, double offset) =>
                devices.CheckAttenuatorRelativeMoveAsync(n, offset, CancellationToken.None);
            Require(!(await Check(0, 1)).IsSuccess, "Missing limits");

            static ST_SYSTEM_PARAMETER Limit(string key, string value) =>
                new(EN_SETTING_TAB.Option, key, value, "DEG", "", Key: key);
            var maximum = "60";
            devices.ConfigureAttenuatorSoftwareLimits(() =>
                [Limit("ATTENUATOR_DEGREE_MIN_SW_LIMIT", "0"), Limit("ATTENUATOR_DEGREE_MAX_SW_LIMIT", maximum)]);
            Require(!(await Check(8, 1)).IsSuccess, "Unregistered head");
            Require(!(await Check(0, double.NaN)).IsSuccess, "Nonfinite offset");
            Require((await devices.ExecuteAttenuatorCommand(7, EN_ATTENUATOR_COMMAND.MoveAbs, 59)).IsSuccess, "Place H08");
            var before = Enumerable.Range(0, 8).Select(devices.GetCachedAttenuatorStatus).ToArray();
            for (int n = 0; n < 8; n++)
            {
                var result = await Check(n, 5);
                Require(result.IsSuccess == (n != 7), "Per-head origin and upper bound");
                if (n == 7) Require(result.Message.Contains("H08"), "Blocked head label");
                Require((await Check(n, -before[n].CurrentPosition)).IsSuccess, "Lower boundary");
                Require(!(await Check(n, -before[n].CurrentPosition - 0.0001)).IsSuccess, "Raw lower bound");
            }
            maximum = "60.0007";
            Require(!(await Check(7, 1.0006)).IsSuccess, "Rounded target exceeds upper bound");
            maximum = "60";
            Require((await Check(7, 1)).IsSuccess, "Exact upper bound");
            Require(!(await Check(7, 1.0001)).IsSuccess, "Unrounded target exceeds upper bound");
            foreach (var command in new[] { EN_ATTENUATOR_COMMAND.SetHomeType, EN_ATTENUATOR_COMMAND.SetIGain,
                EN_ATTENUATOR_COMMAND.SetPGain, EN_ATTENUATOR_COMMAND.SetInterpolationFactor,
                EN_ATTENUATOR_COMMAND.SetNegativeSoftwareLimit, EN_ATTENUATOR_COMMAND.SetPositiveSoftwareLimit })
            {
                Require(devices.CheckAttenuatorSetting(command, 4).IsSuccess, $"Valid {command}");
                Require(!devices.CheckAttenuatorSetting(command, double.PositiveInfinity).IsSuccess, $"Invalid {command}");
            }
            Require(!devices.CheckAttenuatorSetting(EN_ATTENUATOR_COMMAND.SetHomeType, 4.5).IsSuccess, "Fractional home type");
            Require(!devices.CheckAttenuatorSetting(EN_ATTENUATOR_COMMAND.MoveRel, 1).IsSuccess, "Move is not a setting");
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try
            {
                await devices.CheckAttenuatorRelativeMoveAsync(7, 1, canceled.Token);
                throw new Exception("Canceled check ran");
            }
            catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }

            Require(before.SequenceEqual(Enumerable.Range(0, 8).Select(devices.GetCachedAttenuatorStatus)), "Preflight changed ATT");
            maximum = "59";
            Require(!(await devices.ExecuteAttenuatorCommand(7, EN_ATTENUATOR_COMMAND.MoveRel, 1)).IsSuccess, "Changed limit");
            maximum = "60";
            Require((await devices.ExecuteAttenuatorCommand(7, EN_ATTENUATOR_COMMAND.MoveRel, 1)).IsSuccess, "First move");
            Require(!(await devices.ExecuteAttenuatorCommand(7, EN_ATTENUATOR_COMMAND.MoveRel, 1)).IsSuccess, "Changed origin");
            Require(devices.GetCachedAttenuatorStatus(7).CurrentPosition == 60, "Expected only one move");
            Console.WriteLine("PASS ATT SIM preflight, 8 origins, raw and transmitted limits, no writes, recheck and setting formats");
        }
        finally { await devices.Destroy(); }
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new Exception("ATT preflight: " + message);
    }
}
