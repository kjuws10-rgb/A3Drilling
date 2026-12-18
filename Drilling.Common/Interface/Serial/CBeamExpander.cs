using System.Globalization;
using System.IO;
using System.Text;
using Drilling.Common.Alarm;
using Drilling.Common.Interface;
using Drilling.Common.InterLock;
using Drilling.Common.Managers;
using Drilling.Common.Motion;
using Drilling.Common.Station;

namespace Drilling.Common.Interface;
[CCommType("Serial", "Bet")]
[CCommType("ModbusSerial", "Bet")]
internal sealed class CBeamExpander(ST_INTERFACE_DATA data, ST_INTERFACE_CONNECT_OPTION option) : CSerialComm(data, option)
{
    private const int CommandAckTimeoutMs = 500;
    private const int AxisSettleTimeoutMs = 30000;
    private const double AxisSettleTolerance = 1;
    private const string MoveTimeoutPrefix = "ERR:BET_MOVE_TIMEOUT:";
    private const string AckTimeoutPrefix = "ERR:BET_ACK_TIMEOUT:";
    private const int ResponseQuietTimeoutMs = 50;
    private const int ResponsePollIntervalMs = 5;
    private const int MaxResponseLength = 128;
    public static string Build(EN_BET_COMMAND command, double magnification = 0.0, double divergence = 0.0)
    {
        return command switch
        {
            EN_BET_COMMAND.InitMotor => "#I:",
            EN_BET_COMMAND.MoveManual => string.Join(":", "MOVE", magnification.ToString("F3", CultureInfo.InvariantCulture), divergence.ToString("F3", CultureInfo.InvariantCulture)),
            EN_BET_COMMAND.MoveMagnification => $"#2:{ToMotorStep(magnification).ToString(CultureInfo.InvariantCulture)}",
            EN_BET_COMMAND.MoveDivergence => $"#1:{ToMotorStep(divergence).ToString(CultureInfo.InvariantCulture)}",
            EN_BET_COMMAND.Refresh => "#8:",
            EN_BET_COMMAND.PollMagnificationPosition => "#8:",
            EN_BET_COMMAND.PollDivergencePosition => "#7:",
            EN_BET_COMMAND.ResetAlarm => "#0:",
            _ => ""
        };
    }

    public static string BuildLogText(EN_BET_COMMAND command, double magnification = 0.0, double divergence = 0.0)
    {
        return command switch
        {
            EN_BET_COMMAND.MoveManual => string.Join(" / ", $"#1:{ToMotorStep(divergence).ToString(CultureInfo.InvariantCulture)}", $"#2:{ToMotorStep(magnification).ToString(CultureInfo.InvariantCulture)}"),
            EN_BET_COMMAND.MoveMagnification => $"#2:{ToMotorStep(magnification).ToString(CultureInfo.InvariantCulture)}",
            EN_BET_COMMAND.MoveDivergence => $"#1:{ToMotorStep(divergence).ToString(CultureInfo.InvariantCulture)}",
            _ => Build(command, magnification, divergence)};
    }

    public static bool IsSuccessResponse(string response)
    {
        return !string.IsNullOrWhiteSpace(response) && !response.StartsWith("ERR:", StringComparison.OrdinalIgnoreCase);
    }

    public static ST_BET_STATUS Apply(EN_BET_COMMAND command, double magnification, double divergence, string response, ST_BET_STATUS current, bool simulation)
    {
        var value = simulation ? CreateSimulationResponse(command, magnification, divergence, current) : response.Trim();
        if (!simulation && !IsSuccessResponse(value))
        {
            return current with
            {
                CommOk = false,
                LastError = ReadError(value),
                UpdatedAt = DateTimeOffset.Now
            };
        }

        var ok = current with
        {
            CommOk = true,
            LastError = EN_BET_ERROR.Ok,
            UpdatedAt = DateTimeOffset.Now
        };
        return command switch
        {
            EN_BET_COMMAND.InitMotor => ok with
            {
                IsMoving = false,
                MagHomeCompleted = true,
                DivHomeCompleted = true,
                LastCommand = "INIT"
            },
            EN_BET_COMMAND.MoveManual => ok with
            {
                CurrentMagnification = simulation ? magnification : ok.CurrentMagnification,
                TargetMagnification = magnification,
                CurrentDivergence = simulation ? divergence : ok.CurrentDivergence,
                TargetDivergence = divergence,
                MagnificationAxisPosition = simulation ? magnification : ok.MagnificationAxisPosition,
                DivergenceAxisPosition = simulation ? divergence : ok.DivergenceAxisPosition,
                IsMoving = false,
                LastCommand = "MOVE"
            },
            EN_BET_COMMAND.MoveMagnification => ok with
            {
                CurrentMagnification = simulation ? magnification : ok.CurrentMagnification,
                TargetMagnification = magnification,
                MagnificationAxisPosition = simulation ? magnification : ok.MagnificationAxisPosition,
                IsMoving = false,
                LastCommand = "MOVE MAG"
            },
            EN_BET_COMMAND.MoveDivergence => ok with
            {
                CurrentDivergence = simulation ? divergence : ok.CurrentDivergence,
                TargetDivergence = divergence,
                DivergenceAxisPosition = simulation ? divergence : ok.DivergenceAxisPosition,
                IsMoving = false,
                LastCommand = "MOVE DIV"
            },
            EN_BET_COMMAND.Stop => ok with
            {
                IsMoving = false,
                LastCommand = "STOP"
            },
            EN_BET_COMMAND.ResetAlarm => ok with
            {
                AlarmOn = false,
                LastCommand = "RESET"
            },
            EN_BET_COMMAND.Refresh or EN_BET_COMMAND.PollMagnificationPosition => ok with
            {
                CurrentMagnification = ReadTaggedDouble(value, "M2", ok.CurrentMagnification),
                MagnificationAxisPosition = ReadTaggedDouble(value, "M2", ok.MagnificationAxisPosition),
                IsMoving = false
            },
            EN_BET_COMMAND.PollDivergencePosition => ok with
            {
                CurrentDivergence = ReadTaggedDouble(value, "M1", ok.CurrentDivergence),
                DivergenceAxisPosition = ReadTaggedDouble(value, "M1", ok.DivergenceAxisPosition),
                IsMoving = false
            },
            _ => ok
        };
    }

    public override async Task<string> Execute(string function, CancellationToken cancellationToken = default)
    {
        await SerialLock.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteBeamExpander(function, cancellationToken);
        }
        finally
        {
            SerialLock.Release();
        }
    }

    private async Task<string> ExecuteBeamExpander(string function, CancellationToken cancellationToken)
    {
        if (SerialPort is null || !SerialPort.IsOpen)
        {
            await Connect(cancellationToken);
        }

        if (SerialPort is null || !SerialPort.IsOpen)
        {
            return "";
        }

        LastSent = function;
        string SelectValue()
        {
            return ExecuteCommand(function, cancellationToken);
        }

        try
        {
            LastReceived = await Task.Run(SelectValue, cancellationToken);
            LastError = LastReceived.StartsWith("ERR:", StringComparison.OrdinalIgnoreCase) ? LastReceived : "";
            SetResponseState(LastReceived);
            return LastReceived;
        }
        catch (Exception ex)when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException or ObjectDisposedException)
        {
            CloseSerialPort();
            SetError(ex);
            return "";
        }
    }

    private string ExecuteCommand(string function, CancellationToken token)
    {
        var parts = function.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var text = function.Trim().ToUpperInvariant();
        if (text is "#I:" or "#I:!" or "#0:" or "#0:!")
        {
            if (SendAndWaitAck(text, token, requireStandaloneAck: true))
                return "OK";

            var name = text[1] == 'I' ? "INIT" : "RESET";
            return $"{AckTimeoutPrefix}{name} timeout={CommandAckTimeoutMs} ms";
        }

        if (text.StartsWith("#1:", StringComparison.Ordinal) || text.StartsWith("#2:", StringComparison.Ordinal))
        {
            var value = NormalizeAckWriteCommand(text)[3..];
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var target)
                || target is < 0 or > 4500)
                return "ERR:-2";
            return MoveAxis(text[1] == '1', target, token);
        }

        if (IsPollingCommand(text))
        {
            return SendPolling(text, token);
        }

        return parts.Length > 0 ? parts[0].ToUpperInvariant() switch
        {
            "MOVE" when parts.Length >= 3 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var mag) && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var div) => SendMove(mag, div, token),
            _ => "ERR:-2"
        } : "ERR:-2";
    }

    private string SendMove(double magnification, double divergence, CancellationToken token)
    {
        var divTarget = ToMotorStep(divergence);
        var magTarget = ToMotorStep(magnification);
        LastSent = FormattableString.Invariant($"#1:{divTarget} / #2:{magTarget}");
        var result = MoveAxis(true, divTarget, token);
        return result == "OK" ? MoveAxis(false, magTarget, token) : result;
    }

    private string MoveAxis(bool divergence, int target, CancellationToken token)
    {
        var command = (divergence ? "#1:" : "#2:") + target.ToString(CultureInfo.InvariantCulture);
        var poll = divergence ? "#7:" : "#8:";
        var expiresAt = Environment.TickCount64 + AxisSettleTimeoutMs;
        SendAndWaitAck(command, token);

        // ACK only confirms command reception. Position readback decides success, even if ACK was lost.
        double? last = null;
        while (Environment.TickCount64 < expiresAt)
        {
            token.ThrowIfCancellationRequested();
            var response = PollPosition(poll, expiresAt, token);
            if (Environment.TickCount64 < expiresAt && TryReadBeamPosition(response, out var position, poll))
            {
                last = position;
                if (Math.Abs(position - target) <= AxisSettleTolerance)
                    return "OK";
            }

            WaitUntilNextPoll(expiresAt, ResponseQuietTimeoutMs, token);
        }

        token.ThrowIfCancellationRequested();
        var axis = divergence ? "DIV" : "MAG";
        var actual = last?.ToString("G", CultureInfo.InvariantCulture) ?? "N/A";
        // ERR:-1 changes the serial connection to Offline. A missed target is a command failure only.
        return FormattableString.Invariant($"{MoveTimeoutPrefix}{axis} target={target}, last={actual}, tolerance=±{AxisSettleTolerance} step, timeout={AxisSettleTimeoutMs} ms");
    }

    private bool SendAndWaitAck(string command, CancellationToken token, bool requireStandaloneAck = false)
    {
        token.ThrowIfCancellationRequested();
        SerialPort!.DiscardInBuffer();
        SerialPort.DiscardOutBuffer();
        SerialPort.Write(NormalizeAckWriteCommand(command));
        var expiresAt = Environment.TickCount64 + CommandAckTimeoutMs;
        var hasPayload = false;
        while (Environment.TickCount64 < expiresAt)
        {
            token.ThrowIfCancellationRequested();
            if (SerialPort.BytesToRead > 0)
            {
                // INIT and RESET expect a lone '!'. A position reply can end in '!' across separate reads.
                foreach (var ch in SerialPort.ReadExisting())
                {
                    if (ch == '!' && (!requireStandaloneAck || !hasPayload))
                        return true;
                    if (ch is '\r' or '\n' or '!')
                        hasPayload = false;
                    else if (!char.IsWhiteSpace(ch))
                        hasPayload = true;
                }
            }
            WaitUntilNextPoll(expiresAt, ResponsePollIntervalMs, token);
        }
        token.ThrowIfCancellationRequested();
        return false;
    }

    private string SendPolling(string command, CancellationToken token)
    {
        var poll = NormalizePollingWriteCommand(command);
        var tag = poll == "#7:" ? "M1" : "M2";
        var response = PollPosition(poll, long.MaxValue, token);
        if (string.IsNullOrWhiteSpace(response))
            return "ERR:-1";
        return TryReadBeamPosition(response, out var position) ? $"{tag}:{position.ToString("F3", CultureInfo.InvariantCulture)}" : "ERR:-2";
    }

    private string PollPosition(string command, long expiresAt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        SerialPort!.DiscardInBuffer();
        SerialPort.DiscardOutBuffer();
        SerialPort.Write(command);
        try
        {
            return ReadDeviceResponse(expiresAt, token);
        }
        catch (TimeoutException)
        {
            return SerialPort.ReadExisting();
        }
    }

    private static string NormalizeAckWriteCommand(string command)
    {
        var text = command.Trim();
        return text.EndsWith('!') ? text[..^1] : text;
    }

    private static string NormalizePollingWriteCommand(string command)
    {
        return NormalizePollingCommand(command) switch
        {
            "7" => "#7:",
            "8" => "#8:",
            _ => command
        };
    }

    private static bool IsPollingCommand(string command)
    {
        var normalized = NormalizePollingCommand(command);
        return normalized is "7" or "8";
    }

    private static string NormalizePollingCommand(string command)
    {
        var text = command.Trim().ToUpperInvariant();
        if (text.StartsWith("#7:", StringComparison.Ordinal))
        {
            return "7";
        }

        if (text.StartsWith("#8:", StringComparison.Ordinal))
        {
            return "8";
        }

        return "";
    }

    private string ReadDeviceResponse(long expiresAt, CancellationToken token)
    {
        var builder = new StringBuilder();
        var waitUntil = Math.Min(expiresAt, Environment.TickCount64 + SerialPort!.ReadTimeout);
        while (builder.Length < MaxResponseLength)
        {
            token.ThrowIfCancellationRequested();
            while (SerialPort.BytesToRead == 0 && Environment.TickCount64 < waitUntil)
                WaitUntilNextPoll(waitUntil, ResponsePollIntervalMs, token);
            if (Environment.TickCount64 >= expiresAt || SerialPort.BytesToRead == 0)
                break;
            var value = SerialPort.ReadChar();
            if (value < 0)
                break;
            var character = (char)value;
            if (character is '\r' or '\n')
            {
                if (builder.Length > 0)
                    break;
                continue;
            }

            builder.Append(character);
            if (character == '!')
                break;
            waitUntil = Math.Min(expiresAt, Environment.TickCount64 + ResponseQuietTimeoutMs);
        }

        return builder.ToString();
    }

    private static void WaitUntilNextPoll(long expiresAt, int intervalMs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var delay = (int)Math.Min(intervalMs, expiresAt - Environment.TickCount64);
        if (delay > 0)
            Thread.Sleep(delay);
    }

    private static int ToMotorStep(double value)
    {
        return Math.Clamp((int)Math.Round(value), 0, 4500);
    }

    private static string CreateSimulationResponse(EN_BET_COMMAND command, double magnification, double divergence, ST_BET_STATUS current)
    {
        return command switch
        {
            EN_BET_COMMAND.PollMagnificationPosition or EN_BET_COMMAND.Refresh => $"M2:{current.CurrentMagnification.ToString("F3", CultureInfo.InvariantCulture)}",
            EN_BET_COMMAND.PollDivergencePosition => $"M1:{current.CurrentDivergence.ToString("F3", CultureInfo.InvariantCulture)}",
            EN_BET_COMMAND.MoveManual => $"MOVE:{magnification.ToString("F3", CultureInfo.InvariantCulture)}:{divergence.ToString("F3", CultureInfo.InvariantCulture)}",
            _ => "OK"
        };
    }

    private static EN_BET_ERROR ReadError(string response)
    {
        if (response.StartsWith(MoveTimeoutPrefix, StringComparison.Ordinal) ||
            response.StartsWith(AckTimeoutPrefix, StringComparison.Ordinal))
            return EN_BET_ERROR.Timeout;
        var value = response.StartsWith("ERR:", StringComparison.OrdinalIgnoreCase) ? response[4..] : "";
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
        {
            return EN_BET_ERROR.Error;
        }

        return code switch
        {
            -99 => EN_BET_ERROR.NotSupported,
            -2 => EN_BET_ERROR.InvalidResponse,
            -1 => EN_BET_ERROR.Timeout,
            _ => EN_BET_ERROR.Error
        };
    }

    private static double ReadTaggedDouble(string response, string tag, double defaultValue)
    {
        var prefix = $"{tag}:";
        var value = response.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? response[prefix.Length..] : response;
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : defaultValue;
    }

    private static bool TryReadBeamPosition(string response, out double position, string? poll = null)
    {
        var text = response.Trim();
        var colonIndex = text.IndexOf(':', StringComparison.Ordinal);
        var value = colonIndex >= 0 ? text[(colonIndex + 1)..] : text;
        if (poll is not null)
        {
            // Ignore an echoed move command, errors and replies tagged for the other axis.
            var tag = poll == "#7:" ? "M1:" : "M2:";
            if (colonIndex >= 0 && !text.StartsWith(poll, StringComparison.Ordinal)
                && !text.StartsWith(tag, StringComparison.OrdinalIgnoreCase))
            {
                position = 0;
                return false;
            }

            if (value.EndsWith('!'))
                value = value[..^1];
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out position)
                && double.IsFinite(position);
        }

        bool MatchesChar(char character)
        {
            return char.IsDigit(character) || character == '-' || character == '+' || character == '.';
        }

        value = new string (value.TakeWhile(MatchesChar).ToArray());
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var step) || !double.IsFinite(step))
        {
            position = 0.0;
            return false;
        }

        position = step;
        return true;
    }
}

public enum EN_BET_COMMAND
{
    InitMotor,
    MoveManual,
    MoveMagnification,
    MoveDivergence,
    MoveTable,
    Stop,
    ResetAlarm,
    Refresh,
    PollMagnificationPosition,
    PollDivergencePosition
}

public enum EN_BET_ERROR
{
    Ok = 0,
    Error = 1,
    Timeout = -1,
    InvalidResponse = -2,
    NotSupported = -99
}

public sealed record ST_BET_STATUS(
    double CurrentMagnification, 
    double TargetMagnification, 
    double CurrentDivergence, 
    double TargetDivergence, 
    double MagnificationAxisPosition, 
    double DivergenceAxisPosition, 
    bool IsMoving, 
    bool MagHomeCompleted, 
    bool DivHomeCompleted, 
    bool AlarmOn, 
    bool CommOk = true, 
    EN_BET_ERROR LastError = EN_BET_ERROR.Ok, 
    DateTimeOffset? UpdatedAt = null, 
    string LastCommand = ""
);
public sealed record ST_BET_TABLE_DATA(int Index, int Magnification, int Divergence, string Description)
{
    private const double DefaultRowBeamSize = 32.64;
    public double SpotSize
    {
        get
        {
            return Magnification == 0.0 ? 0.001 : (DefaultRowBeamSize / Magnification) / 1000.0;
        }
    }
}
