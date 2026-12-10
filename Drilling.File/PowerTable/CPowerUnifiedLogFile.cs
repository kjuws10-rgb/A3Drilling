using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Drilling.Common.Interface;

namespace Drilling.File.PowerTable;

/// <summary>A bounded-line, intentionally abbreviated power log; never a lossless evidence export.</summary>
public static class CPowerUnifiedLogFile
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);
    public const string FormatHeader = "# A3 Power Correction Log | CompactLog/1";
    public const int MaxLineLength = 160;
    private const string LegacyFormatHeader = "# A3 Power Correction Log | TextLog/1";

    /// <summary>A short display tag of the entire ID, not a guarantee of collision-free identity.</summary>
    public static string GetRunTag(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        return Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(runId)))[..16].ToLowerInvariant();
    }

    public static string GetPath(string configRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configRoot);
        var directory = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(configRoot)))
            ?? throw new ArgumentException("Config 상위 폴더를 확인할 수 없습니다.", nameof(configRoot));
        return Path.Combine(directory, "Log", "PowerMeasure", "PowerCorrection.log");
    }

    /// <summary>
    /// Appends one preformatted batch while holding both an inter-process mutex and the file's write handle.
    /// A caught write/flush failure truncates to the preceding length when the filesystem permits it.
    /// This is not crash/power-loss atomicity; an interrupted or externally edited file is never repaired silently.
    /// </summary>
    public static string Append(string configRoot, ST_POWER_MEASURE_REPORT report, TimeSpan? lockTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(report.Snapshot);
        if (string.IsNullOrWhiteSpace(report.Snapshot.RunId))
            throw new InvalidDataException("파워 보정 로그에는 비어 있지 않은 RunId가 필요합니다.");
        var timeout = lockTimeout ?? DefaultLockTimeout;
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(lockTimeout), "로그 잠금 대기는 유한한 양수여야 합니다.");

        var path = GetPath(configRoot);
        var batch = BuildBatch(report); // Validate/format every row before creating or changing the log.
        if (batch.Length == 0) return path;
        var payload = Utf8.GetBytes(batch);
        var clock = Stopwatch.StartNew();
        var identity = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
        var hash = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(identity)));
        var mutexName = (OperatingSystem.IsWindows() ? @"Global\" : "") + "A3PowerCorrection_" + hash;
        using var mutex = new Mutex(false, mutexName);
        var owned = false;
        try
        {
            try { owned = mutex.WaitOne(Remaining(timeout, clock)); }
            catch (AbandonedMutexException) { owned = true; }
            if (!owned) throw LockTimeout(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = OpenForAppend(path, timeout, clock);
            var originalLength = stream.Length;
            if (originalLength > 0) ValidateExistingFile(stream, path);
            stream.Position = originalLength;
            try
            {
                if (originalLength == 0) stream.Write(Utf8.GetBytes(FormatHeader + "\r\n"));
                stream.Write(payload);
                stream.Flush(flushToDisk: true);
            }
            catch (Exception appendError)
            {
                try
                {
                    stream.SetLength(originalLength);
                    stream.Flush(flushToDisk: true);
                }
                catch (Exception rollbackError)
                {
                    var error = new IOException($"파워 보정 로그 추가와 기존 길이 복원이 모두 실패했습니다. 자동 재시도 전에 파일을 확인해 주세요: {path}",
                        new AggregateException(appendError, rollbackError));
                    error.Data["PowerLogRollbackFailed"] = true;
                    throw error;
                }
                throw new IOException($"파워 보정 로그 추가에 실패하여 기존 길이로 복원했습니다: {path}", appendError);
            }
        }
        finally { if (owned) mutex.ReleaseMutex(); }
        return path;
    }

    private static string BuildBatch(ST_POWER_MEASURE_REPORT report)
    {
        var lines = new CompactLines(report);
        // The caller controls incremental batches. No cross-run or cross-process context cache is used.
        if (report.IncludeHeadResults || report.Lifecycle.Any(item => item.Sequence == 1))
        {
            lines.Add(report.StartedAt, null, "기준", report.StartedAt.ToLocalTime().ToString("yyyy-MM-dd zzz", CultureInfo.InvariantCulture)
                + $" v{CPowerMeasureEvidence.SchemaVersion} 반올림:G7·각도4자리");
            lines.Add(report.StartedAt, null, "ID", report.Snapshot.RunId);
            lines.Add(report.StartedAt, null, "모델", report.RecipeId.Length == 0 ? "(미지정)" : report.RecipeId);
            lines.Add(report.StartedAt, null, "경로", report.Source + " / " + report.Trigger);
        }
        var causes = new HashSet<(int Head, string Event, string Detail)>();
        var explained = new HashSet<(int Head, string Detail)>();
        if (report.IncludeHeadResults)
        {
            foreach (var head in report.Snapshot.Heads)
            {
                if (!report.Simulation.TryGetValue(head.Target.HeadNo, out var simulation))
                    throw new InvalidDataException($"HEAD {head.Target.HeadNo:00}의 Simulation 구분이 없습니다.");
                var start = head.Trace.FirstOrDefault(item => item.Event == "START");
                var monitor = report.Source == "MONITOR_POWER_TUNE";
                var initial = head.InitialAngle ?? (monitor
                    ? head.Trace.FirstOrDefault(item => item.Event == "INITIAL_POSITION")?.RequestedAngle
                    : start?.Start?.Angle ?? start?.ActualAngle);
                var basis = monitor || start?.Start?.Angle.HasValue == true ? "시작요청" : "시작확인";
                var options = head.Target.Options;
                lines.Add(start?.AtUtc ?? report.StartedAt, head.Target.HeadNo, "시작",
                    $"센서{head.Target.PowerMeterNo} SIM={(simulation ? "Y" : "N")} 목표{N(head.Target.TargetPower)}W 허용±{N(options.Tolerance)}W "
                    + $"{basis}{A(initial)} {options.Mode} 평균{options.MeasureCount}회");
            }
            foreach (var item in report.Snapshot.Heads.SelectMany(head => head.Trace.Select(trace => (head, trace)))
                         .OrderBy(item => item.trace.Sequence))
            {
                var trace = item.trace;
                if (trace.RunId != report.Snapshot.RunId || trace.HeadNo != item.head.Target.HeadNo)
                    throw new InvalidDataException("파워 보정 Trace의 RunId/Head가 결과 Snapshot과 다릅니다.");
                if (trace.Event == "MEASURED" && trace.Measurement is { } sample)
                {
                    var requested = trace.RequestedAngle ?? sample.RequestedAngle;
                    var position = trace.ReferenceAngleBasis == "REQUESTED_SETPOINT"
                        ? $"요청{A(requested)} 관측{A(trace.ActualAngle)}"
                        : requested.HasValue && requested != trace.ActualAngle
                            ? $"요청{A(requested)} 확인{A(trace.ActualAngle)}" : "확인" + A(trace.ActualAngle);
                    lines.Add(trace.AtUtc, trace.HeadNo, "측정",
                        $"{sample.Attempt}회 목표{N(trace.TargetPower)}W 평균{N(sample.Power)}W Δ{S(sample.Error)}W {sample.Result} {position}");
                }
                else if (trace.Event == "CORRECTION_DECISION" && trace.Decision is { } decision)
                    lines.Add(trace.AtUtc, trace.HeadNo, "계산", DecisionText(decision, trace.ReferenceAngleBasis));
                else if (trace.Event is "HEAD_ERROR" or "HEAD_STOPPED" or "HEAD_NG")
                {
                    // Keep distinct sensor and later OFF/Finish failures, even when Head.Message was overwritten.
                    if (causes.Add((trace.HeadNo, trace.Event, trace.Detail)))
                        lines.Add(trace.AtUtc, trace.HeadNo, "오류", trace.Event + ": " + trace.Detail);
                    explained.Add((trace.HeadNo, trace.Detail));
                }
                else if (!SuppressedTrace(trace.Event))
                    lines.Add(trace.AtUtc, trace.HeadNo, "상태", trace.Event + ": " + trace.Detail);
            }
            foreach (var head in report.Snapshot.Heads)
            {
                var last = head.Samples.LastOrDefault();
                var table = head.TableState switch { "NOT_APPLICABLE" => "N/A", "" => "미기록", _ => head.TableState };
                var position = report.Source == "MONITOR_POWER_TUNE"
                    ? $"요청{A(last?.RequestedAngle)} 관측{A(head.Angle)}"
                    : last is null ? "최근확인" + A(head.Angle)
                    : "측정확인" + A(last.Angle) + (head.Angle != last.Angle ? " 최근확인" + A(head.Angle) : "");
                var result = last is null ? $"측정없음 상태={head.State} 목표판정불가 {position} Table={table}"
                    : !double.IsFinite(last.Power) ? $"실측무효 상태={head.State} 목표판정불가 {position} Table={table}"
                    : $"{head.State} 평균{N(last.Power)}W Δ{S(last.Error)}W {position} Table={table}";
                lines.Add(report.FinishedAt, head.Target.HeadNo, "결과", result);
                if (head.State != "OK" && head.Message.Length > 0 && !explained.Contains((head.Target.HeadNo, head.Message)))
                    lines.Add(report.FinishedAt, head.Target.HeadNo, "오류", head.State + ": " + head.Message);
            }
        }
        foreach (var item in report.Lifecycle.OrderBy(item => item.Sequence))
        {
            if (SuppressedLifecycle(item.Event)) continue;
            var message = item.Event switch
            {
                "SAVED" => "Recipe SAVED",
                "RELEASED" => "RELEASED 정리 완료",
                _ => item.Event + ": " + item.Detail
            };
            lines.Add(item.AtUtc, null, item.Event.Contains("FAILED", StringComparison.Ordinal)
                || item.Event.Contains("STOPPED", StringComparison.Ordinal) || item.Event == "FAILED" ? "오류" : "상태", message);
        }
        return lines.ToString();
    }

    private static bool SuppressedTrace(string name) => name is "START" or "INITIAL_POSITION" or "MOVE_REQUEST"
        or "MOVE_CONFIRMED" or "MOVE_COMMAND_ACCEPTED" or "FINISH_REQUEST" or "FINISH_CONFIRMED"
        or "TABLE_SAVE_REQUEST" or "TABLE_SAVED" or "HEAD_OK";

    private static bool SuppressedLifecycle(string name) => name is "PREPARE_REQUEST" or "PREPARED" or "MEASURED"
        or "REPORT_SAVE_REQUEST" or "REPORT_SAVED" or "RECIPE_SAVE_REQUEST" or "RELEASE_REQUEST";

    private static string DecisionText(ST_POWER_CORRECTION_DECISION decision, string basis)
    {
        var current = basis == "REQUESTED_SETPOINT" ? "현재요청" : "현재확인";
        var method = decision.Method switch
        {
            "MONITOR_GUARDED_BRACKET" => "모니터보간",
            "MONITOR_BOUNDARY_BISECTION" => "모니터반분",
            "NO_NEW_ANGLE" => "최선각유지",
            _ => decision.Method
        };
        var note = decision.Method switch
        {
            "PROBE" => " 기울기미사용 탐색" + SA(decision.ProbeStep),
            "NO_NEW_ANGLE" => " 새후보없음·기울기미사용",
            "MONITOR_BOUNDARY_BISECTION" => decision.SlopeRole == "REQUESTED_ANGLE_DIRECTION" ? " 기울기=방향용·경계반분" : " 기울기미사용·경계반분",
            "MONITOR_GUARDED_BRACKET" => " 구간안쪽보간",
            "BRACKET" => " 양쪽점보간",
            "SECANT" => " 두점추정",
            _ => ""
        };
        if (decision.WasClamped)
            note += decision.Method.StartsWith("MONITOR_", StringComparison.Ordinal)
                ? " 후처리(raw" + A(decision.RawNextAngle) + ")" : " 범위제한";
        return $"{method} W/deg={S(decision.SlopeWPerDegree, "미산출")} {current}{A(decision.CurrentAngle)}→요청{A(decision.NextAngle)} "
            + $"Δ{SA(decision.RequestedDeltaAngle)}{note}";
    }

    private static string N(double? value, string missing = "미확인") => value is null ? missing
        : double.IsNaN(value.Value) ? "NaN" : double.IsPositiveInfinity(value.Value) ? "+∞"
        : double.IsNegativeInfinity(value.Value) ? "-∞" : value.Value.ToString("G7", CultureInfo.InvariantCulture);
    private static string S(double? value, string missing = "미확인") => value is > 0 && double.IsFinite(value.Value)
        ? "+" + N(value, missing) : N(value, missing);
    private static string A(double? value) => value is null ? "미확인" : !double.IsFinite(value.Value) ? N(value)
        : value.Value.ToString("0.####", CultureInfo.InvariantCulture) + "°";
    private static string SA(double? value) => value is null ? "미산출" : !double.IsFinite(value.Value) ? N(value)
        : (value > 0 ? "+" : "") + A(value);

    private sealed class CompactLines
    {
        private readonly StringBuilder _text = new();
        private readonly string _actor;
        private readonly string _tag;
        public CompactLines(ST_POWER_MEASURE_REPORT report)
        {
            _tag = GetRunTag(report.Snapshot.RunId);
            var mode = report.ExecutionMode.Length == 0 ? report.Origin : report.ExecutionMode;
            _actor = report.Source == "MONITOR_POWER_TUNE" ? "모니터" : mode is "AUTO" or "AUTO TPM" ? "자동" : mode == "MANUAL" ? "수동" : "실행";
        }

        public void Add(DateTimeOffset time, int? head, string label, string message)
        {
            var position = head is null ? "RUN" : "H" + head.Value.ToString("00", CultureInfo.InvariantCulture);
            var prefix = time.ToLocalTime().ToString("MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                + $" [{_actor}][#{_tag}][{position}]";
            var body = EscapeText(message);
            var lead = prefix + " [" + label + "] ";
            if (lead.Length + body.Length <= MaxLineLength)
            {
                _text.Append(lead).Append(body).Append("\r\n");
                return;
            }
            var count = 2;
            List<string> chunks;
            while (true)
            {
                chunks = Split(body, index => MaxLineLength - (prefix + $" [{label} {index}/{count}] ").Length);
                if (chunks.Count == count) break;
                count = chunks.Count;
            }
            for (var index = 0; index < chunks.Count; index++)
                _text.Append(prefix).Append($" [{label} {index + 1}/{chunks.Count}] ").Append(chunks[index]).Append("\r\n");
        }

        private static List<string> Split(string body, Func<int, int> capacity)
        {
            var result = new List<string>();
            for (var offset = 0; offset < body.Length;)
            {
                var limit = capacity(result.Count + 1);
                if (limit < 2) throw new InvalidDataException("컴팩트 로그의 고정 머리말이 너무 깁니다.");
                var count = Math.Min(limit, body.Length - offset);
                if (offset + count < body.Length && char.IsHighSurrogate(body[offset + count - 1]) && char.IsLowSurrogate(body[offset + count])) count--;
                result.Add(body.Substring(offset, count));
                offset += count;
            }
            return result;
        }

        // Reversible display escapes keep a message on physical lines; this is not a raw-data export.
        private static string EscapeText(string value)
        {
            Utf8.GetByteCount(value); // Reject malformed UTF-16 before any file mutation.
            var text = new StringBuilder(value.Length);
            foreach (var character in value)
                text.Append(character switch
                {
                    '\\' => "\\\\", '\r' => "\\r", '\n' => "\\n", '\t' => "\\t",
                    '\u2028' => "\\u2028", '\u2029' => "\\u2029",
                    _ when char.IsControl(character) => "\\u" + ((int)character).ToString("x4", CultureInfo.InvariantCulture),
                    _ => character.ToString()
                });
            return text.ToString();
        }
        public override string ToString() => _text.ToString();
    }

    private static FileStream OpenForAppend(string path, TimeSpan timeout, Stopwatch clock)
    {
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, bufferSize: 1); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
            {
                var remaining = Remaining(timeout, clock);
                if (remaining <= TimeSpan.Zero) throw LockTimeout(path, error);
                Thread.Sleep(remaining < TimeSpan.FromMilliseconds(25) ? remaining : TimeSpan.FromMilliseconds(25));
            }
        }
    }

    private static void ValidateExistingFile(FileStream stream, string path)
    {
        stream.Position = 0;
        var bytes = new List<byte>();
        var newline = false;
        while (bytes.Count < 16384 && stream.ReadByte() is var next && next >= 0)
        {
            if (next == '\n') { newline = true; break; }
            bytes.Add((byte)next);
        }
        string header;
        try { header = Utf8.GetString(bytes.ToArray()).TrimStart('\uFEFF').TrimEnd('\r'); }
        catch (DecoderFallbackException error)
        { throw new InvalidDataException($"기존 파워 보정 텍스트 로그 헤더가 유효한 UTF-8이 아닙니다. 덮어쓰지 않았습니다: {path}", error); }
        if (!newline || (header != FormatHeader && header != LegacyFormatHeader))
            throw new InvalidDataException($"기존 파워 보정 파일이 CompactLog/1 또는 TextLog/1 형식과 다릅니다. 덮어쓰지 않았습니다: {path}");
        stream.Position = stream.Length - 1;
        if (stream.ReadByte() != '\n')
            throw new InvalidDataException($"기존 파워 보정 텍스트 로그 끝이 완전한 줄이 아닙니다. 복구 후 다시 시도해 주세요: {path}");
    }

    private static TimeSpan Remaining(TimeSpan timeout, Stopwatch clock)
        => timeout > clock.Elapsed ? timeout - clock.Elapsed : TimeSpan.Zero;

    private static TimeoutException LockTimeout(string path, Exception? inner = null)
        => new($"파워 보정 로그 파일의 잠금 대기 시간이 초과되었습니다: {path}", inner);
}
