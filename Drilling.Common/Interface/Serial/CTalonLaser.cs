using System.Globalization;
using System.IO;
using Drilling.Common.Alarm;
using Drilling.Common.Automation;
using Drilling.Common.Interface;
using Drilling.Common.InterLock;
using Drilling.Common.Managers;
using Drilling.Common.Motion;
using Drilling.Common.Station;

namespace Drilling.Common.Interface;
[CCommType("Serial", "TalonLaser")]
[CCommType("ModbusSerial", "TalonLaser")]
internal sealed class CTalonLaser(ST_INTERFACE_DATA data, ST_INTERFACE_CONNECT_OPTION option) : CSerialComm(data, option)
{
    internal CProtectWindowPermit? ProtectWindow { get; set; }

    internal static bool IsLightCommand(string text)
    {
        var key = text.Trim().ToUpperInvariant();
        if (key is "G:0" or "GEXT:0" or "SHT:0") return false;
        return key == "ON" || key.StartsWith("G:", StringComparison.Ordinal) ||
            key.StartsWith("GEXT:", StringComparison.Ordinal) || key.StartsWith("SHT:", StringComparison.Ordinal);
    }

    // Called with SerialLock held, immediately before the physical write.
    internal static void RequireCommand(string text, CProtectWindowPermit? permit)
    {
        if (text.IndexOfAny(['\r', '\n']) >= 0)
            throw new InvalidOperationException("Talon · 한 번에 하나의 명령만 허용합니다.");
        if (!IsLightCommand(text)) return;
        if (permit is null) throw new InvalidOperationException("PTW · 보호창 확인 기능이 연결되지 않았습니다.");
        permit.RequireEmission();
    }

    protected override string CommandNewLine
    {
        get
        {
            return "\r";
        }
    }

    protected override string FormatCommand(string function)
    {
        return function.Trim();
    }

    public override async Task<string> Execute(string function, CancellationToken cancellationToken = default)
    {
        await SerialLock.WaitAsync(cancellationToken);
        try
        {
            if (SerialPort is null || !SerialPort.IsOpen)
            {
                await Connect(cancellationToken);
            }

            var port = SerialPort;
            if (port is null || !port.IsOpen)
                return "";

            LastSent = FormatCommand(function);
            var expectsResponse = LastSent.StartsWith("?", StringComparison.Ordinal);
            try
            {
                var response = await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        RequireCommand(LastSent, ProtectWindow);
                    }
                    catch (InvalidOperationException ex)
                    {
                        // A permit denial is not a transport error. Leave OFF/CLOSE available.
                        return $"BLOCKED · {ex.Message}";
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    if (expectsResponse) port.DiscardInBuffer();
                    port.Write(LastSent + "\r");
                    // Non-query commands have no device reply. OK means the port accepted the write.
                    return expectsResponse
                        ? ReadReply(port.ReadByte, ms => port.ReadTimeout = ms, port.ReadTimeout, cancellationToken)
                        : "OK";
                }, cancellationToken).ConfigureAwait(false);
                if (response.StartsWith("BLOCKED · ", StringComparison.Ordinal))
                {
                    SetCommandError(response);
                    return LastReceived = response;
                }
                LastReceived = expectsResponse ? response : "";
                LastError = "";
                SetState(EN_COMM_STATE.Online);
                return response;
            }
            catch (Exception ex) when (expectsResponse && (ex is TimeoutException or InvalidDataException))
            {
                SetCommandError($"Talon {LastSent}: {ex.Message}");
                return LastReceived = "";
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
            {
                CloseSerialPort();
                SetError(ex);
                return LastReceived = "";
            }
        }
        finally
        {
            SerialLock.Release();
        }
    }

    // Talon Rev. C, Appendix A: ECHO 0 = LF, 16 = CRLF, 128 = CR.
    // Do not accept a truncated numeric value on timeout.
    internal static string ReadReply(Func<int> readByte, Action<int> setReadTimeout, int timeoutMs, CancellationToken token)
    {
        const int cancellationPollMs = 50;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        int RemainingMs()
        {
            token.ThrowIfCancellationRequested();
            var remaining = timeoutMs - timer.ElapsedMilliseconds;
            if (remaining <= 0) throw new TimeoutException("Incomplete Talon reply.");
            return (int)remaining;
        }

        var frame = new System.Text.StringBuilder();
        int activeTimeout = timeoutMs;
        try
        {
            while (true)
            {
                int slice = Math.Min(cancellationPollMs, RemainingMs());
                if (slice != activeTimeout)
                {
                    setReadTimeout(slice);
                    activeTimeout = slice;
                }

                int b;
                try { b = readByte(); }
                catch (TimeoutException) { continue; } // Only this slice expired. Keep the partial frame.
                RemainingMs(); // A terminator can arrive after cancellation or the frame deadline.
                if (b is '\r' or '\n')
                {
                    if (frame.Length == 0) continue;
                    return frame.ToString().Trim();
                }
                if (b < 0x20 || b > 0x7e || frame.Length >= 256)
                    throw new InvalidDataException("Invalid Talon reply.");
                frame.Append((char)b);
            }
        }
        finally
        {
            if (activeTimeout != timeoutMs) setReadTimeout(timeoutMs);
        }
    }

    public static bool ExpectsResponse(EN_TALON_COMMAND command)
    {
        return command >= EN_TALON_COMMAND.GetDiodeCurrent && command <= EN_TALON_COMMAND.RequestStatusCode;
    }

    public static string Build(EN_TALON_COMMAND command, double parameter)
    {
        return command switch
        {
            EN_TALON_COMMAND.SetDiodeCurrent => $"C1:{parameter.ToString("F2", CultureInfo.InvariantCulture)}",
            EN_TALON_COMMAND.SetQsw => $"Q:{(int)parameter}",
            EN_TALON_COMMAND.SetEprf => $"EPRF:{(int)parameter}",
            EN_TALON_COMMAND.SetLaserOnOff => parameter > 0 ? "ON" : "OFF",
            EN_TALON_COMMAND.SetShutterOpenClose => $"SHT:{(int)parameter}",
            EN_TALON_COMMAND.SetGateOpenClose => $"G:{(int)parameter}",
            EN_TALON_COMMAND.SetExtGateEnableDisable => $"GEXT:{(int)parameter}",
            EN_TALON_COMMAND.SetShg => $"SHG:{(int)parameter}",
            EN_TALON_COMMAND.SetShgAutotune => $"SAUTO:{(int)parameter}",
            EN_TALON_COMMAND.SetQMode => $"QMODE:{(int)parameter}",
            EN_TALON_COMMAND.GetDiodeCurrent => "?C1",
            EN_TALON_COMMAND.GetQsw => "?Q",
            EN_TALON_COMMAND.GetEprf => "?EPRF",
            EN_TALON_COMMAND.GetShutterOpenClose => "?SHT",
            EN_TALON_COMMAND.GetGateOpenClose => "?G",
            EN_TALON_COMMAND.GetExtGateEnableDisable => "?GEXT",
            EN_TALON_COMMAND.GetOutputPower => "?P",
            EN_TALON_COMMAND.GetShg => "?SHG",
            EN_TALON_COMMAND.GetShgAutotune => "?SAUTO",
            EN_TALON_COMMAND.GetThgSpot => "?MTR:TSPOT",
            EN_TALON_COMMAND.GetThgHour => "?MTR:THR",
            EN_TALON_COMMAND.GetQMode => "?QMODE",
            EN_TALON_COMMAND.GetDiodeTemp => "?T1",
            EN_TALON_COMMAND.GetTowerTemp => "?TT",
            EN_TALON_COMMAND.GetLaserOnOff => "?D",
            EN_TALON_COMMAND.RequestStatusString => "?F",
            EN_TALON_COMMAND.RequestStatusCode => "?FH",
            EN_TALON_COMMAND.RequestSave => "SAVE",
            _ => ""
        };
    }

    public static ST_TALON_STATUS Apply(EN_TALON_COMMAND command, double parameter, string response, ST_TALON_STATUS current, bool simulation)
    {
        if (!simulation && !ExpectsResponse(command))
        {
            // A command can be ignored by the laser (e.g. ON during an interlock).
            // Only a subsequent query may change live feedback.
            return response == "OK" ? current : current with { LastError = EN_TALON_ERROR.InvalidResponse };
        }

        var value = simulation ? CreateSimulationResponse(command, parameter, current) : response.Trim();
        if (!simulation && !IsValidReply(command, value))
            return current with { LastError = EN_TALON_ERROR.InvalidResponse };

        var ok = current with
        {
            LastError = EN_TALON_ERROR.Ok
        };
        return command switch
        {
            EN_TALON_COMMAND.SetDiodeCurrent => ok with
            {
                DiodeCurrent = parameter
            },
            EN_TALON_COMMAND.SetQsw => ok with
            {
                Qsw = (int)parameter
            },
            EN_TALON_COMMAND.SetEprf => ok with
            {
                Eprf = (int)parameter
            },
            EN_TALON_COMMAND.SetLaserOnOff => ok with
            {
                LaserOn = parameter > 0
            },
            EN_TALON_COMMAND.SetShutterOpenClose => ok with
            {
                ShutterOpen = parameter > 0
            },
            EN_TALON_COMMAND.SetGateOpenClose => ok with
            {
                GateOpen = parameter > 0
            },
            EN_TALON_COMMAND.SetExtGateEnableDisable => ok with
            {
                ExtGateEnable = parameter > 0
            },
            EN_TALON_COMMAND.SetShg => ok with
            {
                ShgReadBackCount = (uint)Math.Max(0, parameter)
            },
            EN_TALON_COMMAND.SetShgAutotune => ok with
            {
                ShgAutoTuneActive = parameter > 0
            },
            EN_TALON_COMMAND.SetQMode => ok with
            {
                QMode = (int)parameter
            },
            EN_TALON_COMMAND.GetDiodeCurrent => ok with
            {
                DiodeCurrent = ReadDouble(value)
            },
            EN_TALON_COMMAND.GetQsw => ok with
            {
                Qsw = ReadInt(value)
            },
            EN_TALON_COMMAND.GetEprf => ok with
            {
                Eprf = ReadDouble(value)
            },
            EN_TALON_COMMAND.GetDiodeTemp => ok with
            {
                DiodeTemp = ReadDouble(value)
            },
            EN_TALON_COMMAND.GetTowerTemp => ok with
            {
                TowerTemp = ReadDouble(value)
            },
            EN_TALON_COMMAND.GetOutputPower => ok with
            {
                OutputPower = ReadDouble(value)
            },
            EN_TALON_COMMAND.GetShutterOpenClose => ok with
            {
                ShutterOpen = ReadDouble(value) > 0.5
            },
            EN_TALON_COMMAND.GetGateOpenClose => ok with
            {
                GateOpen = ReadBool(value)
            },
            EN_TALON_COMMAND.GetExtGateEnableDisable => ok with
            {
                ExtGateEnable = ReadBool(value)
            },
            EN_TALON_COMMAND.GetShg => ok with
            {
                ShgReadBackCount = (uint)Math.Max(0, ReadInt(value))
            },
            EN_TALON_COMMAND.GetShgAutotune => ok with
            {
                ShgAutoTuneActive = ReadDouble(value) > 0.5
            },
            EN_TALON_COMMAND.GetThgSpot => ok with
            {
                ThgSpot = ReadInt(value)
            },
            EN_TALON_COMMAND.GetThgHour => ok with
            {
                ThgHour = ReadDouble(value)
            },
            EN_TALON_COMMAND.GetQMode => ok with
            {
                QMode = ReadInt(value)
            },
            EN_TALON_COMMAND.GetLaserOnOff => ok with
            {
                LaserOn = value == "1"
            },
            EN_TALON_COMMAND.RequestStatusString => ok with
            {
                StatusMessage = value
            },
            EN_TALON_COMMAND.RequestStatusCode => ok with
            {
                StatusCode = ReadInt(value.Split(';', ',')[0])
            },
            _ => ok
        };
    }

    private static string CreateSimulationResponse(EN_TALON_COMMAND command, double parameter, ST_TALON_STATUS current)
    {
        return command switch
        {
            EN_TALON_COMMAND.GetDiodeCurrent => current.DiodeCurrent.ToString("F2", CultureInfo.InvariantCulture),
            EN_TALON_COMMAND.GetQsw => current.Qsw.ToString(CultureInfo.InvariantCulture),
            EN_TALON_COMMAND.GetEprf => current.Eprf.ToString(CultureInfo.InvariantCulture),
            EN_TALON_COMMAND.GetDiodeTemp => (current.DiodeTemp <= 0 ? 24.6 : current.DiodeTemp).ToString("F1", CultureInfo.InvariantCulture),
            EN_TALON_COMMAND.GetTowerTemp => (current.TowerTemp <= 0 ? 24.2 : current.TowerTemp).ToString("F1", CultureInfo.InvariantCulture),
            EN_TALON_COMMAND.GetOutputPower => current.OutputPower.ToString("F3", CultureInfo.InvariantCulture),
            EN_TALON_COMMAND.GetShutterOpenClose => current.ShutterOpen ? "1" : "0",
            EN_TALON_COMMAND.GetGateOpenClose => current.GateOpen ? "1" : "0",
            EN_TALON_COMMAND.GetExtGateEnableDisable => current.ExtGateEnable ? "1" : "0",
            EN_TALON_COMMAND.GetShg => current.ShgReadBackCount.ToString(CultureInfo.InvariantCulture),
            EN_TALON_COMMAND.GetShgAutotune => current.ShgAutoTuneActive ? "1" : "0",
            EN_TALON_COMMAND.GetThgSpot => current.ThgSpot.ToString(CultureInfo.InvariantCulture),
            EN_TALON_COMMAND.GetThgHour => current.ThgHour.ToString("F1", CultureInfo.InvariantCulture),
            EN_TALON_COMMAND.GetQMode => current.QMode.ToString(CultureInfo.InvariantCulture),
            EN_TALON_COMMAND.GetLaserOnOff => current.LaserOn ? "1" : "0",
            EN_TALON_COMMAND.RequestStatusString => current.LaserOn ? "Emission" : "Standby",
            EN_TALON_COMMAND.RequestStatusCode => current.StatusCode.ToString(CultureInfo.InvariantCulture),
            EN_TALON_COMMAND.SetLaserOnOff => parameter > 0 ? "Emission" : "Standby",
            _ => "OK"
        };
    }

    private static bool IsValidReply(EN_TALON_COMMAND command, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith("ERR", StringComparison.OrdinalIgnoreCase))
            return false;

        switch (command)
        {
            case EN_TALON_COMMAND.RequestStatusString:
                return char.IsAsciiLetter(value[0]) && !value.Equals("OK", StringComparison.OrdinalIgnoreCase);
            case EN_TALON_COMMAND.RequestStatusCode:
                return int.TryParse(value.Split(';', ',')[0], NumberStyles.None, CultureInfo.InvariantCulture, out _);
            case EN_TALON_COMMAND.GetGateOpenClose:
                return value.ToUpperInvariant() is "OPEN" or "CLOSED" or "CLOSE" or "1" or "0";
            case EN_TALON_COMMAND.GetLaserOnOff:
            case EN_TALON_COMMAND.GetShutterOpenClose:
            case EN_TALON_COMMAND.GetExtGateEnableDisable:
            case EN_TALON_COMMAND.GetShgAutotune:
                return value is "0" or "1";
            default:
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    || !double.IsFinite(number)) return false;
                return command switch
                {
                    EN_TALON_COMMAND.GetQMode => number is 0 or 1 or 2,
                    EN_TALON_COMMAND.GetEprf => number is >= 0 and <= 500_000,
                    EN_TALON_COMMAND.GetQsw or EN_TALON_COMMAND.GetThgSpot or EN_TALON_COMMAND.GetShg
                        => number >= 0 && number <= int.MaxValue && number == Math.Truncate(number),
                    _ => true
                };
        }
    }

    private static double ReadDouble(string value) => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
    private static int ReadInt(string value) => (int)ReadDouble(value);
    private static bool ReadBool(string value) => value == "1" || value.Equals("OPEN", StringComparison.OrdinalIgnoreCase);
}

public enum EN_TALON_COMMAND
{
    SetDiodeCurrent,
    SetQsw,
    SetEprf,
    SetLaserOnOff,
    SetShutterOpenClose,
    SetGateOpenClose,
    SetExtGateEnableDisable,
    SetShg,
    SetShgAutotune,
    SetQMode,
    GetDiodeCurrent,
    GetQsw,
    GetEprf,
    GetShutterOpenClose,
    GetGateOpenClose,
    GetExtGateEnableDisable,
    GetOutputPower,
    GetShg,
    GetShgAutotune,
    GetThgSpot,
    GetThgHour,
    GetQMode,
    GetDiodeTemp,
    GetTowerTemp,
    GetLaserOnOff,
    RequestStatusString,
    RequestStatusCode,
    RequestSave
}

public enum EN_TALON_ERROR
{
    Ok = 0,
    Warning = 1,
    Error = 2,
    Timeout = -1,
    InvalidResponse = -2
}

public sealed record ST_LASER_STATUS(bool PowerOn, bool ShutterOpen, bool GateOn, double OutputPower)
{
    public ST_TALON_STATUS? Talon { get; init; }
}
public sealed record ST_TALON_STATUS(
    double DiodeCurrent, 
    int Qsw, 
    double Eprf,
    double DiodeTemp, 
    double TowerTemp, 
    double OutputPower, 
    bool LaserOn, 
    bool ShutterOpen, 
    bool GateOpen, 
    bool ExtGateEnable, 
    bool ShgAutoTuneActive, 
    int ThgSpot, 
    double ThgHour, 
    int QMode, 
    uint ShgReadBackCount, 
    string StatusMessage, 
    int StatusCode, 
    EN_TALON_ERROR LastError
)
{
    public static ST_TALON_STATUS Empty { get; } = new(0.0, 0, 0, 0.0, 0.0, 0.0, false, false, false, false, false, 0, 0.0, 0, 0, "", 0, EN_TALON_ERROR.Ok);
}
