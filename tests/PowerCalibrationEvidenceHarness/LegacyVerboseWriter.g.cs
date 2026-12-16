// Real 12.9.2 writer/formatter projection for synthetic comparison only.
#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using Drilling.Common.Interface;
namespace Drilling.File.PowerTable;
internal static class LegacyVerboseEvidence
{
    public const string SchemaVersion = "12.9.2";
    public static IReadOnlyList<string> FieldNames { get; } = Array.AsReadOnly(new[]
    {
        "SchemaVersion", "RunId", "Sequence", "TimestampUtc", "Elapsed_ms", "Recipe", "Origin", "Head", "Sensor", "Simulation",
        "Event", "Attempt", "Target_W", "Tolerance_W", "Requested_ATT_deg", "Actual_ATT_deg", "Power_W", "Diff_W", "Result", "Readings_W",
        "Method", "Ref1_Attempt", "Ref1_ATT_deg", "Ref1_W", "Ref2_Attempt", "Ref2_ATT_deg", "Ref2_W", "Ref_Delta_deg", "Ref_Delta_W",
        "Slope_W_per_deg", "RawNext_ATT_deg", "Next_ATT_deg", "RequestedDelta_ATT_deg", "Clamped", "ProbeStep_deg", "TableSource", "Detail", "LastReadCompletedUtc", "SlopeRole", "ReferenceAngleBasis"
    });

    public static double? Slope(ST_POWER_MEASURE_REFERENCE first, ST_POWER_MEASURE_REFERENCE? second)
    {
        if (second is null || second.Angle == first.Angle) return null;
        var value = (second.Power - first.Power) / (second.Angle - first.Angle);
        return double.IsFinite(value) ? value : null;
    }

    // Retain the old field-projection API for callers; neither alias writes a CSV file.
    public static IReadOnlyList<string> CsvHeaders => FieldNames;
    public static IReadOnlyList<string> CsvValues(ST_POWER_MEASURE_TRACE trace, string recipeId, bool simulation)
        => FieldValues(trace, recipeId, simulation);

    public static IReadOnlyList<string> FieldValues(ST_POWER_MEASURE_TRACE trace, string recipeId, bool simulation)
    {
        var decision = trace.Decision;
        var first = decision?.Reference1 ?? trace.Start?.Reference1;
        var second = decision?.Reference2 ?? trace.Start?.Reference2;
        object?[] fields =
        [
            SchemaVersion, trace.RunId, trace.Sequence, trace.AtUtc.ToString("O", CultureInfo.InvariantCulture), trace.ElapsedMs,
            recipeId, trace.Origin, trace.HeadNo, trace.PowerMeterNo, simulation, trace.Event, trace.Attempt, trace.TargetPower, trace.Tolerance,
            trace.RequestedAngle, trace.ActualAngle, trace.Measurement?.Power, trace.Measurement?.Error, trace.Measurement?.Result,
            trace.Measurement is { } measured ? string.Join('|', measured.Readings.Select(Number)) : null,
            decision?.Method ?? trace.Start?.Kind, first?.Attempt, first?.Angle, first?.Power, second?.Attempt, second?.Angle, second?.Power,
            first is not null && second is not null ? second.Angle - first.Angle : null,
            first is not null && second is not null ? second.Power - first.Power : null,
            decision?.SlopeWPerDegree ?? trace.Start?.SlopeWPerDegree, decision?.RawNextAngle, decision?.NextAngle,
            decision?.RequestedDeltaAngle, decision?.WasClamped, decision?.ProbeStep, trace.Start?.SourcePath, trace.Detail,
            trace.Measurement?.MeasuredAtUtc?.ToString("O", CultureInfo.InvariantCulture),
            decision?.SlopeRole ?? (trace.Start is { } start ? start.SlopeWPerDegree.HasValue ? "TABLE_INTERPOLATION" : "UNAVAILABLE" : null),
            trace.ReferenceAngleBasis
        ];
        return Array.AsReadOnly(fields.Select(value => value switch
        {
            null => "", double number => Number(number), bool flag => flag ? "true" : "false",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
        }).ToArray());
    }

    public static string Format(ST_POWER_MEASURE_TRACE trace, string recipeId, bool simulation)
    {
        var values = FieldValues(trace, recipeId, simulation);
        // Raw readings remain in the dedicated power log. Keep general station messages short.
        return string.Join("; ", FieldNames.Select((name, index) => (name, value: values[index]))
            .Where(pair => pair.name != "Readings_W" && pair.value.Length > 0)
            .Select(pair => pair.name + "=" + pair.value.Replace("\r", "\\r").Replace("\n", "\\n")));
    }

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}


public static class LegacyVerbosePowerLog
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);
    public const string FormatHeader = "# A3 Power Correction Log | TextLog/1";
    private static readonly string[] AdditionalFields =
    [
        "RecordKind", "ExecutionMode", "Trigger", "RunStartedUtc", "BatchCapturedUtc", "HeadState",
        "Settle_ms", "MeasureCount", "Interval_ms", "MaxAttempts", "Cooling_ms", "Source", "ToleranceMode"
    ];

    public static IReadOnlyList<string> FieldNames { get; } = Array.AsReadOnly(
        LegacyVerboseEvidence.FieldNames.Concat(AdditionalFields).ToArray());

    private static readonly IReadOnlyDictionary<string, int> Columns = FieldNames
        .Select((name, index) => (name, index)).ToDictionary(item => item.name, item => item.index, StringComparer.Ordinal);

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
        var text = new StringBuilder();
        if (report.IncludeHeadResults)
        {
            foreach (var item in report.Snapshot.Heads.SelectMany(head => head.Trace.Select(trace => (head, trace)))
                         .OrderBy(item => item.trace.Sequence))
            {
                if (item.trace.RunId != report.Snapshot.RunId || item.trace.HeadNo != item.head.Target.HeadNo)
                    throw new InvalidDataException("파워 보정 Trace의 RunId/Head가 결과 Snapshot과 다릅니다.");
                var values = EvidenceValues(item.trace, report, Simulation(report, item.head));
                AddContext(values, report, "EVIDENCE", item.head);
                text.Append(FormatRecord(values, item.trace.Decision));
            }
            foreach (var head in report.Snapshot.Heads)
            {
                var sample = head.Samples.LastOrDefault();
                var values = EmptyValues(report);
                Set(values, "TimestampUtc", Utc(report.FinishedAt));
                Set(values, "Head", head.Target.HeadNo);
                Set(values, "Sensor", head.Target.PowerMeterNo);
                Set(values, "Simulation", Simulation(report, head) ? "true" : "false");
                Set(values, "Event", "HEAD_RESULT");
                Set(values, "Attempt", sample?.Attempt ?? 0);
                Set(values, "Target_W", head.Target.TargetPower);
                Set(values, "Tolerance_W", head.Target.Options.Tolerance);
                Set(values, "Requested_ATT_deg", sample?.RequestedAngle);
                Set(values, "Actual_ATT_deg", head.Angle); // A requested setpoint must not become fabricated readback.
                Set(values, "Power_W", head.Power);
                Set(values, "Diff_W", head.Power.HasValue ? head.Power.Value - head.Target.TargetPower : null);
                Set(values, "Result", head.State);
                Set(values, "Detail", head.Message);
                Set(values, "Readings_W", sample is null ? "" : string.Join('|', sample.Readings.Select(Number)));
                Set(values, "LastReadCompletedUtc", sample?.MeasuredAtUtc is { } measuredAt ? Utc(measuredAt) : "");
                var reference = head.Trace.LastOrDefault(trace => trace.Measurement is not null) ?? head.Trace.LastOrDefault();
                if (reference is not null && Columns.TryGetValue("ReferenceAngleBasis", out var basis))
                    values[basis] = EvidenceValues(reference, report, Simulation(report, head))[basis];
                AddContext(values, report, "RESULT", head);
                text.Append(FormatRecord(values));
            }
        }
        foreach (var item in report.Lifecycle.OrderBy(item => item.Sequence))
        {
            var values = EmptyValues(report);
            Set(values, "Sequence", item.Sequence);
            Set(values, "TimestampUtc", Utc(item.AtUtc));
            Set(values, "Event", item.Event);
            Set(values, "Detail", item.Detail);
            AddContext(values, report, "LIFECYCLE", null); // No invented Head, sensor, Simulation or tolerance mode.
            text.Append(FormatRecord(values));
        }
        return text.ToString();
    }

    private static string[] EmptyValues(ST_POWER_MEASURE_REPORT report)
    {
        var values = Enumerable.Repeat("", FieldNames.Count).ToArray();
        Set(values, "SchemaVersion", LegacyVerboseEvidence.SchemaVersion);
        Set(values, "RunId", report.Snapshot.RunId);
        Set(values, "Recipe", report.RecipeId);
        Set(values, "Origin", report.Origin);
        return values;
    }

    private static string[] EvidenceValues(ST_POWER_MEASURE_TRACE trace, ST_POWER_MEASURE_REPORT report, bool simulation)
    {
        var source = LegacyVerboseEvidence.FieldValues(trace, report.RecipeId, simulation);
        if (source.Count != LegacyVerboseEvidence.FieldNames.Count)
            throw new InvalidDataException("파워 근거 필드 이름과 값의 개수가 다릅니다.");
        var values = Enumerable.Repeat("", FieldNames.Count).ToArray();
        for (var index = 0; index < source.Count; index++) values[index] = source[index];
        return values;
    }

    private static bool Simulation(ST_POWER_MEASURE_REPORT report, ST_POWER_MEASURE_HEAD head)
        => report.Simulation.TryGetValue(head.Target.HeadNo, out var value) ? value
            : throw new InvalidDataException($"HEAD {head.Target.HeadNo:00}의 Simulation 구분이 없습니다.");

    private static void AddContext(string[] values, ST_POWER_MEASURE_REPORT report, string kind, ST_POWER_MEASURE_HEAD? head)
    {
        Set(values, "RecordKind", kind);
        Set(values, "ExecutionMode", report.ExecutionMode);
        Set(values, "Trigger", report.Trigger);
        Set(values, "RunStartedUtc", Utc(report.StartedAt));
        Set(values, "BatchCapturedUtc", Utc(report.FinishedAt));
        Set(values, "Source", report.Source);
        if (head is null) return;
        Set(values, "HeadState", head.State);
        Set(values, "Settle_ms", head.Target.Options.SettleTimeMs);
        Set(values, "MeasureCount", head.Target.Options.MeasureCount);
        Set(values, "Interval_ms", head.Target.Options.MeasureIntervalMs);
        Set(values, "MaxAttempts", head.Target.Options.MaxAttempts);
        Set(values, "Cooling_ms", head.Target.Options.CoolingTimeMs);
        Set(values, "ToleranceMode", head.Target.Options.Mode);
    }

    private static void Set(string[] values, string column, object? value)
        => values[Columns[column]] = value switch
        {
            null => "", double number => Number(number),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
        };

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    private static string Utc(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static string FormatRecord(string[] values, ST_POWER_CORRECTION_DECISION? decision = null)
    {
        string Get(string name) => values[Columns[name]];
        var source = Get("Source");
        var mode = Get("ExecutionMode");
        if (mode.Length == 0) mode = Get("Origin");
        var actor = source == "MONITOR_POWER_TUNE" ? "Monitor"
            : mode is "AUTO" or "AUTO TPM" ? "자동시퀀스" : mode == "MANUAL" ? "수동" : "실행";
        var head = int.TryParse(Get("Head"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? "H" + number.ToString("00", CultureInfo.InvariantCulture) : "RUN";
        var kind = Get("RecordKind");
        var category = kind == "RESULT" ? "결과" : Get("Event") == "CORRECTION_DECISION" ? "보정계산"
            : Get("Event") == "MEASURED" ? "측정" : "상태";
        var time = Get("TimestampUtc");
        if (time.Length == 0) time = Get("BatchCapturedUtc");
        var summary = Summary(values, decision);
        var recipe = Get("Recipe").Length == 0 ? "미지정" : Get("Recipe");
        var context = Get("Trigger").Length == 0 ? "" : "; 시작=" + Get("Trigger");
        var recipeLabel = OneLine(recipe).Replace('[', '［').Replace(']', '］');
        var text = new StringBuilder($"[{OneLine(time)}] [{actor}] [Recipe={recipeLabel}] [{head}] [{category}] {OneLine(summary + context)} | ");
        var first = true;
        for (var index = 0; index < FieldNames.Count; index++)
        {
            if (values[index].Length == 0) continue;
            // Reject invalid UTF-16 rather than letting JSON replace an unpaired surrogate silently.
            Utf8.GetByteCount(values[index]);
            if (!first) text.Append(' ');
            text.Append(FieldNames[index]).Append('=').Append(JsonSerializer.Serialize(values[index], JsonOptions));
            first = false;
        }
        return text.Append("\r\n").ToString();
    }

    private static string Summary(string[] values, ST_POWER_CORRECTION_DECISION? decision)
    {
        string Get(string name) => values[Columns[name]];
        string Value(string name, string missing = "미확인") => Get(name).Length == 0 ? missing : Get(name);
        string Angle(string field) => Get(field).Length == 0 ? "미확인" : Get(field) + "°";
        string SignedAngle(string field) => Get(field).Length == 0 ? "미산출" : Signed(Get(field)) + "°";
        var name = Get("Event");
        if (name == "CORRECTION_DECISION")
        {
            var method = Get("Method");
            var basis = Get("ReferenceAngleBasis") switch
            {
                "REQUESTED_SETPOINT" => "요청각", "ACTUAL_READBACK" => "실측각", _ => "기준 미상 각도"
            };
            var slope = Get("Slope_W_per_deg").Length == 0 ? "1°당 변화 미산출(유효 두 점 부족/동일 각도)"
                : $"1°당 변화 {Signed(Get("Slope_W_per_deg"))} W/deg({basis} 두 점의 관측 기울기)";
            var current = decision is null ? Angle("Actual_ATT_deg") : Number(decision.CurrentAngle) + "°";
            var reason = method switch
            {
                "BRACKET" => "목표 양쪽 관측점 사이 보간",
                "SECANT" => "유효한 관측 두 점으로 목표 각도 추정",
                "PROBE" => "주변 탐색: 실측 기울기로 각도를 계산하지 않음",
                "NO_NEW_ANGLE" => "새 후보 없음: 최선 관측각 유지, 기울기로 각도 계산하지 않음",
                "MONITOR_GUARDED_BRACKET" => "요청각 기준 Bracket의 구간 안쪽 보간 후 정규화/기방문 후보 검사",
                "MONITOR_BOUNDARY_BISECTION" => Get("SlopeRole") == "REQUESTED_ANGLE_DIRECTION"
                    ? "요청각 기울기는 방향 판단용; best와 선택 경계의 중간값을 기준으로 정규화·기방문 후보 대체 반영"
                    : "기울기는 관측 참고(각도/방향 계산에 사용하지 않음); 출력 오차로 방향 선택 후 경계 중간값 기준으로 정규화·기방문 후보 대체 반영",
                _ => "계산 근거와 방식 확인"
            };
            var references = $"근거1 {Angle("Ref1_ATT_deg")}/{Value("Ref1_W")} W";
            if (Get("Ref2_ATT_deg").Length > 0) references += $", 근거2 {Angle("Ref2_ATT_deg")}/{Value("Ref2_W")} W";
            var probe = Get("ProbeStep_deg").Length > 0 ? $"; 탐색간격 {SignedAngle("ProbeStep_deg")}" : "";
            return $"{references} → {slope} → 현재 {basis} {current} → 목표 {Value("Target_W")} W의 선택각 {Angle("Next_ATT_deg")} "
                + $"(요구회전 {SignedAngle("RequestedDelta_ATT_deg")}); {reason} ({method}){probe}";
        }
        if (Get("RecordKind") == "RESULT" || name == "MEASURED")
        {
            var state = Get("RecordKind") == "RESULT" ? Value("HeadState") : Value("Result");
            return $"목표 {Value("Target_W")} W / 실측평균 {Value("Power_W")} W / 오차 {Signed(Get("Diff_W"))} W / 판정 {state}; "
                + $"요청각 {Angle("Requested_ATT_deg")} / 관측각 {Angle("Actual_ATT_deg")}"
                + (Get("Actual_ATT_deg").Length == 0 ? "(요청값으로 대체하지 않음)" : "")
                + (Get("RecordKind") == "RESULT" ? "; " + Get("Detail") : "");
        }
        return name switch
        {
            "MOVE_REQUEST" => $"ATT 이동 요청 {Angle("Requested_ATT_deg")}; 실제 이동/도착 완료의 증거 아님",
            "MOVE_CONFIRMED" => $"ATT 이동 후 관측: 요청 {Angle("Requested_ATT_deg")} / 관측 {Angle("Actual_ATT_deg")}; 측정 전 확인값",
            "MOVE_COMMAND_ACCEPTED" => $"ATT 요청각 {Angle("Requested_ATT_deg")} 명령 응답 수신; 실제 도착 확인과 구분",
            "START" when Get("Method") == "TABLE_INTERPOLATED" => $"Table 근거1 {Angle("Ref1_ATT_deg")}/{Value("Ref1_W")} W, "
                + $"근거2 {Angle("Ref2_ATT_deg")}/{Value("Ref2_W")} W → 1°당 변화 {Signed(Get("Slope_W_per_deg"))} W/deg → "
                + $"목표 {Value("Target_W")} W의 시작 요청각 {Angle("Requested_ATT_deg")}; Table 보간이며 현재 실측/이동 완료 아님",
            "START" when Get("Method") == "TABLE_EXACT" => $"Table 일치점 {Angle("Ref1_ATT_deg")}/{Value("Ref1_W")} W → "
                + $"목표 {Value("Target_W")} W의 시작 요청각 {Angle("Requested_ATT_deg")}; 1°당 변화 미산출(한 점 조회), 현재 실측/이동 완료 아님",
            "START" when Get("Method") == "CURRENT_FALLBACK" => $"시작 추정각 없음 → 현재 관측각 {Angle("Actual_ATT_deg")}에서 첫 측정; "
                + $"목표 {Value("Target_W")} W; 1°당 변화 미산출(측정 근거 필요); {Get("Detail")}",
            "INITIAL_POSITION" => $"Monitor 현재 위치 기반 첫 요청각 {Angle("Requested_ATT_deg")}; 1°당 변화 미산출(측정 근거 필요)",
            "START" => $"보정 시작; 목표 {Value("Target_W")} W; {Get("Detail")}",
            _ => name + ": " + Get("Detail")
        };
    }

    private static string Signed(string value)
        => value.Length == 0 ? "미산출" : double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number > 0
            ? "+" + value : value;

    private static string OneLine(string value)
    {
        var text = new StringBuilder(value.Length);
        foreach (var character in value)
            text.Append(character switch
            {
                '\r' => "\\r", '\n' => "\\n", '\t' => "\\t", '|' => "｜",
                '\u2028' => "\\u2028", '\u2029' => "\\u2029",
                _ when char.IsControl(character) => "\\u" + ((int)character).ToString("x4", CultureInfo.InvariantCulture),
                _ => character.ToString()
            });
        return text.ToString();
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
        if (!newline || header != FormatHeader)
            throw new InvalidDataException($"기존 파워 보정 파일이 TextLog/1 형식과 다릅니다. 덮어쓰지 않았습니다: {path}");
        stream.Position = stream.Length - 1;
        if (stream.ReadByte() != '\n')
            throw new InvalidDataException($"기존 파워 보정 텍스트 로그 끝이 완전한 줄이 아닙니다. 복구 후 다시 시도해 주세요: {path}");
    }

    private static TimeSpan Remaining(TimeSpan timeout, Stopwatch clock)
        => timeout > clock.Elapsed ? timeout - clock.Elapsed : TimeSpan.Zero;

    private static TimeoutException LockTimeout(string path, Exception? inner = null)
        => new($"파워 보정 로그 파일의 잠금 대기 시간이 초과되었습니다: {path}", inner);
}
