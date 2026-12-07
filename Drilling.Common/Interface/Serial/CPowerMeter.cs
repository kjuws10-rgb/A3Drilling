using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Text;
using Drilling.Common.Alarm;
using Drilling.Common.Interface;
using Drilling.Common.InterLock;
using Drilling.Common.Managers;
using Drilling.Common.Motion;
using Drilling.Common.Station;

namespace Drilling.Common.Interface;
[CCommType("Serial", "PowerMeter")]
[CCommType("ModbusSerial", "PowerMeter")]
internal sealed class CPowerMeter(ST_INTERFACE_DATA data, ST_INTERFACE_CONNECT_OPTION option) : CSerialComm(data, option)
{
    private const int ResponsePollIntervalMs = 10;
    private const int MaxResponseLength = 512;
    private const int DiagnosticTailLength = 32;
    private const int MaxReadAttempts = 3;
    private bool _responseRecoveryRequired;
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

    protected override void ConfigureSerialPort(SerialPort serialPort)
    {
        serialPort.RtsEnable = true;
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

            if (SerialPort is null || !SerialPort.IsOpen)
            {
                return "";
            }

            LastSent = FormatCommand(function);
            try
            {
                return await ExecuteWithReceiveRetry(LastSent, async token =>
                {
                    SerialPort.DiscardInBuffer();
                    SerialPort.Write(LastSent + CommandNewLine);
                    if (IsNoResponseCommand(LastSent)) return ("OK", null);
                    return await Task.Run(() => ReadResponse(token), token);
                }, async token =>
                {
                    // Hold SerialLock while allowing a late reply to arrive, then discard it.
                    // A continuous tagged stream need not become idle to recover.
                    await Task.Delay(Math.Max(500, Option.TimeoutMs), token);
                    SerialPort.DiscardInBuffer();
                }, cancellationToken);
            }
            catch (Exception ex)when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Only an actual port/I/O failure closes the connection, never an RX timeout.
                CloseSerialPort();
                LastReceived = "";
                SetError($"PowerMeter I/O failed on {Option.SerialPort} for {LastSent}: {ex.GetType().Name}: {ex.Message}");
                return "";
            }
        }
        finally
        {
            SerialLock.Release();
        }
    }

    internal async Task<string> ExecuteWithReceiveRetry(string command,
        Func<CancellationToken, Task<(string Response, string? Error)>> exchange,
        Func<CancellationToken, Task> recover, CancellationToken token)
    {
        // Replay only read-only commands. Do not resend reset/streaming/settings commands.
        var attempts = command.Trim().ToLowerInvariant() is "pw?" or "*ind" or "msn?" or "wv?" or "pos"
            ? MaxReadAttempts : 1;
        try
        {
            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                (string Response, string? Error) frame;
                try
                {
                    if (_responseRecoveryRequired)
                    {
                        await recover(token);
                        _responseRecoveryRequired = false;
                    }
                    frame = await exchange(token);
                }
                catch (TimeoutException error)
                {
                    // SerialPort can time out even after BytesToRead reported available data.
                    frame = ("", error.Message);
                }

                if (frame.Error is null && !string.IsNullOrWhiteSpace(frame.Response))
                {
                    LastReceived = frame.Response;
                    LastError = "";
                    SetState(EN_COMM_STATE.Online);
                    return LastReceived;
                }

                _responseRecoveryRequired = true;
                LastReceived = "";
                // SetError would mark an otherwise open serial connection OFFLINE.
                LastError = $"PowerMeter RX failed on {Option.SerialPort} for {command} (attempt {attempt}/{attempts}): {frame.Error ?? "Empty reply"}";
            }
            return "";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _responseRecoveryRequired = true;
            LastReceived = "";
            LastError = "PowerMeter command canceled.";
            throw;
        }
    }

    private (string Response, string? Error) ReadResponse(CancellationToken cancellationToken)
    {
        var port = SerialPort ?? throw new InvalidOperationException("Serial port is not open.");
        var deadline = Environment.TickCount64 + Math.Max(500, port.ReadTimeout);
        int ReadNextByte()
        {
            while (Environment.TickCount64 < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!port.IsOpen)
                {
                    throw new InvalidOperationException("Serial port is closed.");
                }

                if (port.BytesToRead > 0)
                {
                    return port.ReadByte();
                }

                Thread.Sleep(ResponsePollIntervalMs);
            }

            return -1;
        }

        return ReadResponseFrame(ReadNextByte);
    }

    internal static (string Response, string? Error) ReadResponseFrame(Func<int> readNextByte)
    {
        var response = new StringBuilder();
        var rxTail = new byte[DiagnosticTailLength];
        var rxCount = 0;
        var streamLength = 0;
        var streamSawCr = false;
        var skippedStreamFrames = 0;

        (string Response, string Error) Fail(string reason)
        {
            var length = Math.Min(rxCount, rxTail.Length);
            Span<byte> tail = stackalloc byte[length];
            for (var i = 0; i < length; i++)
                tail[i] = rxTail[(rxCount - length + i) % rxTail.Length];
            return ("", $"{reason}; ReplyBytes={response.Length}; RxBytes={rxCount}; SkippedStreamFrames={skippedStreamFrames}; "
                + $"PendingStreamBytes={streamLength}; StreamCR={streamSawCr}; RxTailHex={Convert.ToHexString(tail)}");
        }

        while (true)
        {
            var value = readNextByte();
            if (value < 0)
            {
                return Fail(response.Length == 0 ? "Timeout waiting for reply" : "Timeout before reply CR");
            }

            rxTail[rxCount++ % rxTail.Length] = (byte)value;
            // PowerMax tags every byte of an unsolicited SCPI stream frame, including CR/LF, with bit 7.
            // Keep it separate from the reply; do not strip a stray high bit from the reply itself.
            if ((value & 0x80) != 0)
            {
                var payload = value & 0x7F;
                if (payload == '\n' && streamSawCr)
                {
                    streamSawCr = false;
                    streamLength = 0;
                    skippedStreamFrames++;
                }
                else if (payload == '\n' && streamLength == 0 && response.Length == 0)
                {
                    // DiscardInBuffer can leave a delayed LF from a previously received streaming frame.
                }
                else if (streamSawCr)
                {
                    return Fail($"Expected tagged LF after tagged CR, got 0x{value:X2}");
                }
                else if (payload == '\r')
                {
                    streamSawCr = true;
                }
                else if (payload is < ' ' or > '~')
                {
                    return Fail($"Invalid tagged stream byte 0x{value:X2}");
                }
                else if (streamLength >= MaxResponseLength)
                {
                    return Fail($"Tagged stream exceeds {MaxResponseLength} bytes");
                }
                else
                {
                    streamLength++;
                }
                continue;
            }

            if (value == '\r')
            {
                if (response.Length > 0)
                {
                    if (streamSawCr || streamLength > 0)
                        return Fail("Incomplete tagged stream at reply CR");
                    return (response.ToString().Trim(), null);
                }

                continue;
            }

            if (value == '\n' && response.Length == 0)
            {
                continue;
            }

            if (value is < ' ' or > '~')
                return Fail($"Invalid ASCII reply byte 0x{value:X2}");
            if (response.Length >= MaxResponseLength)
                return Fail($"Reply exceeds {MaxResponseLength} bytes");

            response.Append((char)value);
        }
    }

    private static bool IsNoResponseCommand(string command)
    {
        return command.Trim().ToLowerInvariant()is "*rst" or "dst" or "dsp";
    }

    public static string Build(EN_POWER_METER_COMMAND command, double parameter = 0.0)
    {
        return command switch
        {
            EN_POWER_METER_COMMAND.ReadPower => "pw?",
            EN_POWER_METER_COMMAND.QueryHardwareDescription => "*ind",
            EN_POWER_METER_COMMAND.QuerySerialNumber => "msn?",
            EN_POWER_METER_COMMAND.QueryWaveLength => "wv?",
            EN_POWER_METER_COMMAND.SetWaveLength => $"wv {ToMeter(parameter).ToString("F8", CultureInfo.InvariantCulture)}",
            EN_POWER_METER_COMMAND.QueryBeamPosition => "pos",
            EN_POWER_METER_COMMAND.StartStreaming => "dst",
            EN_POWER_METER_COMMAND.StopStreaming => "dsp",
            EN_POWER_METER_COMMAND.Reset => "*rst",
            _ => ""
        };
    }

    public static bool IsSuccessResponse(string response)
    {
        return !string.IsNullOrWhiteSpace(response) && !response.Trim().StartsWith("ERR", StringComparison.OrdinalIgnoreCase);
    }

    public static ST_POWER_METER_STATUS Apply(EN_POWER_METER_COMMAND command, double parameter, string response, ST_POWER_METER_STATUS current, bool simulation, double? simulationPower = null)
    {
        var value = simulation ? CreateSimulationResponse(command, parameter, current, simulationPower) : response.Trim();
        var ok = current with
        {
            LastCommand = command.ToString().ToUpperInvariant(),
            LastError = EN_POWER_METER_ERROR.Ok
        };
        if (!IsSuccessResponse(value))
        {
            return ok with { LastError = EN_POWER_METER_ERROR.InvalidResponse };
        }

        return command switch
        {
            EN_POWER_METER_COMMAND.ReadPower => TryReadPower(value, out var power) ? ApplyPowerValue(ok, power) : ok with { LastError = EN_POWER_METER_ERROR.InvalidResponse },
            EN_POWER_METER_COMMAND.QueryHardwareDescription => IsIdentityReply(value) && char.IsAsciiLetter(value[0])
                ? ok with { ModelName = value }
                : ok with { LastError = EN_POWER_METER_ERROR.InvalidResponse },
            EN_POWER_METER_COMMAND.QuerySerialNumber => IsIdentityReply(value) && value.Any(char.IsAsciiLetterOrDigit)
                && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/')
                ? ok with { SerialNumber = value }
                : ok with { LastError = EN_POWER_METER_ERROR.InvalidResponse },
            EN_POWER_METER_COMMAND.QueryWaveLength => ok with
            {
                WaveLengthNm = ReadWaveLengthNm(value)
            },
            EN_POWER_METER_COMMAND.SetWaveLength => ok with
            {
                WaveLengthNm = parameter
            },
            EN_POWER_METER_COMMAND.QueryBeamPosition => ApplyBeamPosition(ok, value),
            EN_POWER_METER_COMMAND.StartStreaming => ok with
            {
                IsMeasuring = true
            },
            EN_POWER_METER_COMMAND.StopStreaming => ok with
            {
                IsMeasuring = false
            },
            EN_POWER_METER_COMMAND.Reset => ST_POWER_METER_STATUS.Empty with
            {
                Unit = ok.Unit,
                MeasuredAt = DateTimeOffset.Now,
                LastCommand = "RESET"
            },
            _ => ok
        };
    }

    private static ST_POWER_METER_STATUS ApplyPowerValue(ST_POWER_METER_STATUS current, double power)
    {
        var sampleCount = current.SampleCount + 1;
        var average = current.SampleCount <= 0 ? power : ((current.AveragePower * current.SampleCount) + power) / sampleCount;
        var min = current.SampleCount <= 0 ? power : Math.Min(current.MinPower, power);
        var max = current.SampleCount <= 0 ? power : Math.Max(current.MaxPower, power);
        return current with
        {
            MeasuredPower = power,
            AveragePower = average,
            MinPower = min,
            MaxPower = max,
            SampleCount = sampleCount,
            MeasuredAt = DateTimeOffset.Now,
            Unit = "W"
        };
    }

    private static bool IsIdentityReply(string value) =>
        !value.Equals("OK", StringComparison.OrdinalIgnoreCase)
        && value.All(c => c is >= ' ' and <= '~' and not '?');

    private static ST_POWER_METER_STATUS ApplyBeamPosition(ST_POWER_METER_STATUS current, string value)
    {
        var parts = value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            return current;
        }

        return current with
        {
            BeamPositionX = ReadDouble(parts[0]),
            BeamPositionY = ReadDouble(parts[1])
        };
    }

    private static string CreateSimulationResponse(EN_POWER_METER_COMMAND command, double parameter, ST_POWER_METER_STATUS current, double? simulationPower)
    {
        var power = simulationPower ?? (current.MeasuredPower <= 0.0 ? 1.204 : current.MeasuredPower + 0.003);
        return command switch
        {
            EN_POWER_METER_COMMAND.ReadPower => power.ToString("F4", CultureInfo.InvariantCulture),
            EN_POWER_METER_COMMAND.QueryHardwareDescription => string.IsNullOrWhiteSpace(current.ModelName) ? "PowerMax" : current.ModelName,
            EN_POWER_METER_COMMAND.QuerySerialNumber => string.IsNullOrWhiteSpace(current.SerialNumber) ? "PM_SIM_0000" : current.SerialNumber,
            EN_POWER_METER_COMMAND.QueryWaveLength => ToMeter(current.WaveLengthNm).ToString("0.########E+0", CultureInfo.InvariantCulture),
            EN_POWER_METER_COMMAND.SetWaveLength => ToMeter(parameter).ToString("0.########E+0", CultureInfo.InvariantCulture),
            EN_POWER_METER_COMMAND.QueryBeamPosition => $"{current.BeamPositionX.ToString("F3", CultureInfo.InvariantCulture)},{current.BeamPositionY.ToString("F3", CultureInfo.InvariantCulture)}",
            _ => "OK"
        };
    }

    private static double ReadWaveLengthNm(string value)
    {
        var number = ReadDouble(value);
        return number < 0.01 ? number * 1_000_000_000.0 : number;
    }

    private static double ToMeter(double waveLengthNm)
    {
        return waveLengthNm <= 0.0 ? 355e-9 : waveLengthNm * 1e-9;
    }

    internal static bool TryReadPower(string value, out double power)
    {
        return double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out power) && double.IsFinite(power) && power >= 0;
    }

    private static double ReadDouble(string value)
    {
        var normalized = ReadLeadingNumber(value);
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : 0.0;
    }

    private static string ReadLeadingNumber(string value)
    {
        bool MatchesChar(char character)
        {
            return char.IsDigit(character) || character == '-' || character == '+' || character == '.' || character == 'E' || character == 'e';
        }

        var chars = value.Trim().TakeWhile(MatchesChar).ToArray();
        return chars.Length == 0 ? "0" : new string (chars);
    }
}

public enum EN_POWER_METER_COMMAND
{
    ReadPower,
    QueryHardwareDescription,
    QuerySerialNumber,
    QueryWaveLength,
    SetWaveLength,
    QueryBeamPosition,
    StartStreaming,
    StopStreaming,
    Reset,
    Refresh
}

public enum EN_POWER_METER_ERROR
{
    Ok = 0,
    Error = 1,
    Timeout = -1,
    InvalidResponse = -2,
    NotSupported = -99
}
