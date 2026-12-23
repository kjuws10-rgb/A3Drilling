namespace Drilling.Common.Correction
{
    using Drilling.Common.Recipe;
    using Drilling.Common.Interface;
    using Drilling.Common.Managers;
    using Drilling.Common.Station;
    using System.Globalization;

    // Interpolate each horizontal row linearly in X, then use global Lagrange interpolation in Y.
    // This also handles rows whose left/right X coordinates do not match the AK columns.
    public sealed class CAlignInterpolation
    {
        public const string AlgorithmName = "Lagrange";
        private readonly double[] _normalizedY;
        private readonly double[] _weights;
        public IReadOnlyList<ST_ALIGN_INTERPOLATION_ROW> Rows { get; }

        public CAlignInterpolation(IReadOnlyList<ST_ALIGN_INTERPOLATION_KEY> keys, IReadOnlyCollection<string> selectedDkNames)
        {
            var byName = keys.ToDictionary(key => key.Name, StringComparer.Ordinal);
            ST_ALIGN_INTERPOLATION_KEY Find(string name) => byName.TryGetValue(name, out var key) ? key : throw new InvalidOperationException($"{name} 키 위치가 없습니다.");
            var top = new ST_ALIGN_INTERPOLATION_ROW(Find("AK1"), Find("AK3"));
            var bottom = new ST_ALIGN_INTERPOLATION_ROW(Find("AK2"), Find("AK4"));
            ValidateRow(top);
            ValidateRow(bottom);
            if (bottom.Y - top.Y <= 1e-9)
                throw new InvalidOperationException("위쪽 AK와 아래쪽 AK의 Y 위치가 서로 달라야 합니다.");
            var selected = selectedDkNames.Distinct(StringComparer.Ordinal).Select(Find).ToArray();
            var rows = new List<ST_ALIGN_INTERPOLATION_ROW>
            {
                top
            };
            foreach (var group in selected.GroupBy(key => key.Y).OrderBy(group => group.Key))
            {
                var pair = group.OrderBy(key => key.X).ToArray();
                if (pair.Length != 2)
                    throw new InvalidOperationException($"Y={group.Key:0.###} 행에는 DK가 {pair.Length}개 있습니다. 좌우 DK 두 개로 구성된 행을 선택해 주세요.");
                var row = new ST_ALIGN_INTERPOLATION_ROW(pair[0], pair[1]);
                ValidateRow(row);
                if (row.Y <= top.Y || row.Y >= bottom.Y)
                    throw new InvalidOperationException($"{pair[0].Name} / {pair[1].Name}의 Y 위치가 위·아래 AK 사이에 있어야 합니다.");
                rows.Add(row);
            }

            rows.Add(bottom);
            if (rows.Zip(rows.Skip(1), (first, second) => second.Y - first.Y).Any(span => span <= 1e-9))
                throw new InvalidOperationException("선택한 키 행의 Y 간격이 너무 작습니다.");
            Rows = rows.ToArray();
            _normalizedY = rows.Select(row => (row.Y - top.Y) / (bottom.Y - top.Y)).ToArray();
            _weights = _normalizedY.Select((value, index) => 1.0 / _normalizedY.Where((_, other) => other != index).Aggregate(1.0, (product, other) => product * (value - other))).ToArray();
            if (_weights.Any(weight => !double.IsFinite(weight)))
                throw new InvalidOperationException("선택한 키의 Y 간격으로 라그랑쥬 보간을 계산할 수 없습니다.");
        }

        public bool Contains(double x, double y)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y) || y < Rows[0].Y || y > Rows[^1].Y)
                return false;
            var(first, second, fraction) = FindInterval(y);
            var left = first.Left.X + fraction * (second.Left.X - first.Left.X);
            var right = first.Right.X + fraction * (second.Right.X - first.Right.X);
            return x >= left - 1e-9 && x <= right + 1e-9;
        }

        public void ValidateMeasurements()
        {
            foreach (var row in Rows)
            {
                ReadCorrection(row.Left);
                ReadCorrection(row.Right);
            }
        }

        public ST_ALIGN_CORRECTION Evaluate(double x, double y)
        {
            if (!Contains(x, y))
                throw new InvalidOperationException("검증 위치가 선택한 키로 구성된 보간 범위를 벗어납니다.");
            ValidateMeasurements();
            for (var index = 0; index < Rows.Count; index++)
                if (y == Rows[index].Y)
                    return EvaluateRow(Rows[index], x);
            var normalized = (y - Rows[0].Y) / (Rows[^1].Y - Rows[0].Y);
            double denominator = 0, numeratorX = 0, numeratorY = 0;
            for (var index = 0; index < Rows.Count; index++)
            {
                var term = _weights[index] / (normalized - _normalizedY[index]);
                var value = EvaluateRow(Rows[index], x);
                denominator += term;
                numeratorX += term * value.X;
                numeratorY += term * value.Y;
            }

            return Finite(new ST_ALIGN_CORRECTION(numeratorX / denominator, numeratorY / denominator));
        }

        private (ST_ALIGN_INTERPOLATION_ROW First, ST_ALIGN_INTERPOLATION_ROW Second, double Fraction) FindInterval(double y)
        {
            for (var index = 1; index < Rows.Count; index++)
                if (y <= Rows[index].Y)
                    return (Rows[index - 1], Rows[index], (y - Rows[index - 1].Y) / (Rows[index].Y - Rows[index - 1].Y));
            throw new InvalidOperationException("검증 위치의 Y 구간을 찾을 수 없습니다.");
        }

        private static void ValidateRow(ST_ALIGN_INTERPOLATION_ROW row)
        {
            if (!double.IsFinite(row.Y) || !double.IsFinite(row.Right.Y) || row.Y != row.Right.Y || !double.IsFinite(row.Left.X) || !double.IsFinite(row.Right.X) || row.Right.X - row.Left.X <= 1e-9)
                throw new InvalidOperationException($"{row.Left.Name} / {row.Right.Name}는 같은 Y에서 서로 다른 X 위치에 있어야 합니다.");
        }

        private static ST_ALIGN_CORRECTION ReadCorrection(ST_ALIGN_INTERPOLATION_KEY key) => key.CorrectionX is { } x && key.CorrectionY is { } y && double.IsFinite(x) && double.IsFinite(y) ? new(x, y) : throw new InvalidOperationException($"{key.Name}의 Base / LastLoad X/Y 값이 없습니다. Load 후 다시 확인해 주세요.");
        private static ST_ALIGN_CORRECTION EvaluateRow(ST_ALIGN_INTERPOLATION_ROW row, double x) => Blend(ReadCorrection(row.Left), ReadCorrection(row.Right), (x - row.Left.X) / (row.Right.X - row.Left.X));
        private static ST_ALIGN_CORRECTION Blend(ST_ALIGN_CORRECTION first, ST_ALIGN_CORRECTION second, double fraction) => Finite(new(first.X + fraction * (second.X - first.X), first.Y + fraction * (second.Y - first.Y)));
        private static ST_ALIGN_CORRECTION Finite(ST_ALIGN_CORRECTION value) => double.IsFinite(value.X) && double.IsFinite(value.Y) ? value : throw new InvalidOperationException("보간 계산 결과가 유한한 값이 아닙니다.");
    }

    public sealed record ST_ALIGN_INTERPOLATION_KEY(string Name, double X, double Y, double? CorrectionX = null, double? CorrectionY = null)
    {
        // The calibrated Base and LastLoad share the camera datum. Apply their difference exactly once.
        // Interpolating the displacement at design nodes is equivalent to interpolating displaced
        // marks and subtracting the design point, without losing precision to a large glass coordinate.
        public ST_ALIGN_INTERPOLATION_KEY WithMeasurement(double? baseX, double? baseY, double? loadX, double? loadY) =>
            this with { CorrectionX = baseX - loadX, CorrectionY = baseY - loadY };
        public double? MarkX => X + CorrectionX;
        public double? MarkY => Y + CorrectionY;
    }
    public sealed record ST_ALIGN_INTERPOLATION_ROW(ST_ALIGN_INTERPOLATION_KEY Left, ST_ALIGN_INTERPOLATION_KEY Right)
    {
        public double Y => Left.Y;
    }

    public readonly record struct ST_ALIGN_CORRECTION(double X, double Y);
    public sealed record ST_ALIGN_OFFSET_KEY_LOG(
        string Name, 
        bool Included, 
        double DesignX, 
        double DesignY, 
        double? BaseX, 
        double? BaseY, 
        double? LastLoadX, 
        double? LastLoadY, 
        double? OffsetX, 
        double? OffsetY
    );
    public sealed record ST_ALIGN_OFFSET_LOG(
        string RecipeId, 
        string RecipeName, 
        bool IsInit, 
        DateTimeOffset ChangedAt, 
        DateTimeOffset? LastLoadedAt, 
        bool IsSimulation, 
        IReadOnlyList<ST_ALIGN_OFFSET_KEY_LOG> Keys, 
        IReadOnlyList<ST_ALIGN_SHOT_OFFSET> Shots
    )
    {
        public string GlassId { get; init; } = "";
        public Guid RunId { get; init; }
        public IReadOnlyList<double> StageYPositions { get; init; } = [];
        public ST_ALIGN_KEY_MARGINS AlignKeyMargins { get; init; }
        public double? Tolerance { get; init; }
        public IReadOnlyList<ST_ALIGN_SHOT_OFFSET> CalculatedOffsets { get; init; } = [];
        public IReadOnlyList<ST_ALIGN_SHOT_OFFSET> ExcludedOffsets { get; init; } = [];
    }

    public abstract class CAlignOffsetLogFileBase
    {
        public abstract Task<string> Save(ST_ALIGN_OFFSET_LOG entry, CancellationToken cancellationToken = default);
        public virtual void DiscardUncommitted(string path) { }
    }

    public sealed record ST_ALIGN_OFFSET_TOLERANCE_CHECK(double Tolerance, int TotalShots, IReadOnlyList<ST_ALIGN_SHOT_OFFSET> ExceededShots)
    {
        public int ApplyCount => TotalShots - ExceededShots.Count;
        public bool CanApplyRemaining => ApplyCount > 0;
        public string Summary => $"{CAlignInterpolation.AlgorithmName} / Setting Tolerance : ±{Tolerance.ToString("0.000", CultureInfo.InvariantCulture)} mm\n" + $"전체 {TotalShots:N0} Shot · 초과 {ExceededShots.Count:N0} Shot · 적용 가능 {ApplyCount:N0} Shot";
    }

    public static class CAlignOffsetTolerance
    {
        public const string SettingKey = "ALIGN_OFFSET_TOLERANCE";
        public const double DefaultValue = 0.5;
        public static double Parse(string value)
        {
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var tolerance) || !double.IsFinite(tolerance) || tolerance < 0 || tolerance > 100000)
                throw new InvalidOperationException("Setting > COMMON > ALIGN의 Align Offset Tolerance를 0 ~ 100000 mm 범위로 설정해 주세요.");
            return CAlignShotOffsetData.RoundValue(tolerance);
        }

        // Reject the entire shot, including its other axis, if either axis exceeds the limit.
        public static bool Exceeds(ST_ALIGN_SHOT_OFFSET shot, double tolerance) => Math.Abs(shot.X) > tolerance || Math.Abs(shot.Y) > tolerance;
        public static ST_ALIGN_OFFSET_TOLERANCE_CHECK Check(double tolerance, IReadOnlyList<ST_ALIGN_SHOT_OFFSET> offsets) => new(tolerance, offsets.Count, offsets.Where(shot => Exceeds(shot, tolerance)).ToArray());
    }
    // Stage Y=0 at AK2/AK4. Increasing Y visits POS1 (DK1/2), POS2 (DK3/4), POS3 (DK5/6), then AK1/AK3.
    // Design Y increases downwards, so Stage displacement is subtracted from the lower AK row.
    public static class CAlignKeyGeometry
    {
        // Top view: AK1/3 above AK2/4. The stage datum is POS0 (CAM2/4 at AK2/4).
        // Every target is absolute from that datum, even when intermediate pairs are skipped.
        public static double DesignY(double height, double marginY, double stageY) => height - Math.Clamp(marginY, 0, height / 2) - stageY;

        public static double[] ReadStagePositions(ST_RECIPE_DEFINITION recipe, ST_ALIGN_KEY_MARGINS margins)
        {
            double? Read(string key)
            {
                var text = recipe.Parameters.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value;
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
            }
            return StagePositionsFromAk1(Read("GLASS_SIZE_Y") ?? double.NaN, margins.Y, Read);
        }

        public static double[] StagePositionsFromAk1(double height, double marginY, Func<string, double?> readDistance)
        {
            if (!double.IsFinite(height) || !double.IsFinite(marginY) || marginY < 0 || height <= 2 * marginY ||
                height >= (double)decimal.MaxValue)
                throw new InvalidOperationException("GLASS_SIZE_Y와 AK_MARGIN_Y를 확인하세요. AK1~AK2 간 거리가 0보다 커야 합니다.");

            var span = (decimal)height - 2m * (decimal)marginY;
            var targets = new double[3];
            decimal previous = 0;
            foreach (var index in CDistortionIndex.MeasurementOrder)
            {
                var key = CDistortionIndex.PairKey(index);
                if (readDistance(key) is not { } distance || !double.IsFinite(distance) || distance <= 0 || distance >= height)
                    throw new InvalidOperationException($"Recipe의 {key}에 AK1 기준 설계 거리(mm)를 입력하세요.");
                // The PLC target is quantized. Preserve the entered design coordinate for interpolation.
                var target = decimal.Round(span - (decimal)distance, 4, MidpointRounding.AwayFromZero);
                if (target <= previous || target >= span || target > int.MaxValue / 10000m)
                    throw new InvalidOperationException($"{key}의 Stage Y {target} mm가 유효하지 않습니다. 0 < POS1 < POS2 < POS3 < AK 간 거리({span} mm)를 확인하세요.");
                targets[CDistortionIndex.Slot(index)] = (double)target;
                previous = target;
            }
            return targets;
        }

        public static ST_ALIGN_INTERPOLATION_KEY[] Create(
            IReadOnlyDictionary<string, string> recipe,
            IReadOnlyList<double> stageY,
            ST_ALIGN_KEY_MARGINS alignKeyMargins)
        {
            // @좌표 [얼라인왜곡] 설계 좌표에 AK 여백을 더한다. 구형 측정 이력만 저장 당시의 Stage Y로 복원한다.
            double Read(string key) => recipe.TryGetValue(key, out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)
                ? v : throw new InvalidOperationException($"{key}의 유효한 숫자 값이 필요합니다.");
            var width = Read("GLASS_SIZE_X"); var height = Read("GLASS_SIZE_Y");
            if (width <= 0 || height <= 0) throw new InvalidOperationException("Glass Size는 0보다 커야 합니다.");
            if (stageY.Count != 3 || stageY.Any(v => !double.IsFinite(v)))
                throw new InvalidOperationException("Distortion Stage Y 절대 목표 3개를 확인하세요.");
            var mx = Math.Clamp(alignKeyMargins.X, 0, width / 2);
            var my = Math.Clamp(alignKeyMargins.Y, 0, height / 2);
            return new[] { new ST_ALIGN_INTERPOLATION_KEY("AK1", mx, my), new("AK2", mx, height - my), new("AK3", width - mx, my), new("AK4", width - mx, height - my) }
                .Concat(CDistortionIndex.GateToRear.SelectMany(index =>
                {
                    var first = CDistortionIndex.FirstKey(index);
                    var pair = CDistortionIndex.PairKey(index);
                    var y = recipe.ContainsKey(pair) ? my + Read(pair) : DesignY(height, my, stageY[CDistortionIndex.Slot(index)]);
                    return new[] { new ST_ALIGN_INTERPOLATION_KEY($"DK{first}", mx, y), new($"DK{first + 1}", width - mx, y) };
                })).ToArray();
        }
    }

    public sealed record ST_WAPAGE_ALIGNBASE_POINT(string Label, string VisionId, string BaseId, string RangeId)
    {
        public int Camera { get; init; }
        public required string Axis { get; init; }
        public string ToleranceKey => CSettingManager.WapageToleranceKey(Camera, Axis);
        public string RangeAddress => $"W{0x80A0 + (Axis == "Y" ? 8 : 0) + (Camera - 1) * 2:X}";
    }

    // A complete published frame. The UI never reads the PLC or an editable recipe to display a run.
    public sealed record ST_DISTORTION_MEASUREMENT_SNAPSHOT(Guid RunId, ST_RECIPE_DEFINITION Recipe, string GlassId,
        IReadOnlyList<int> Groups, IReadOnlyDictionary<string, double> LastLoads, DateTimeOffset? LoadedAt)
    {
        public IReadOnlyList<double> StageYPositions { get; init; } = [];
        public bool IsSimulation { get; init; }
        public bool IsLegacy { get; init; }
        public ST_ALIGN_KEY_MARGINS AlignKeyMargins { get; init; } = new(
            CAlignKeyMarginSettings.DefaultMarginX,
            CAlignKeyMarginSettings.DefaultMarginY);
    }

    /// <summary>One real-communication Distortion transaction, called serially by the Stage worker.</summary>
    public sealed class CAlignDistortionCycle(CInterfaceManager interfaces, CSettingManager settings, CRecipeManager recipes,
        CAlignOffsetLogFileBase audit, Func<CancellationToken, Task<ST_STAGE_PROCESS_REQUEST>> capture, Action<string>? log = null)
    {
        private readonly CAlignWapageService _io = new(interfaces);
        private ST_STAGE_PROCESS_REQUEST? _input, _pending;
        private ST_RECIPE_DEFINITION? _recipe;
        private int[] _groups = [];
        private int _distortionMode;
        private IReadOnlyList<double> _stageYPositions = [];
        private ST_ALIGN_KEY_MARGINS _alignKeyMargins = new(
            CAlignKeyMarginSettings.DefaultMarginX,
            CAlignKeyMarginSettings.DefaultMarginY);
        private double _tolerance;
        private IReadOnlyDictionary<string, double>? _results;
        private CAlignInterpolation? _model;
        private IReadOnlyList<ST_ALIGN_SHOT_OFFSET>? _offsets;
        private DateTimeOffset? _loadedAt;
        private bool _saved;
        private ST_DISTORTION_MEASUREMENT_SNAPSHOT? _snapshot;
        public ST_DISTORTION_MEASUREMENT_SNAPSHOT? Snapshot => Volatile.Read(ref _snapshot);
        public string GlassId => _input?.GlassId ?? "";
        public static string ResultId(string parameterKey)
        {
            var parts = parameterKey.Split('_');
            if (parts.Length != 3 || parts[0] != "ALIGNBASE" || parts[2] is not ("X" or "Y") || parts[1].Length < 3
                || !int.TryParse(parts[1].AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                throw new InvalidOperationException($"알 수 없는 Align LastLoad 항목: {parameterKey}");
            if (parts[1].StartsWith("AK", StringComparison.Ordinal) && number is >= 1 and <= 4)
                return $"DISTORTION_POS0_CAM{number}{parts[2]}";
            if (parts[1].StartsWith("DK", StringComparison.Ordinal) && number is >= 1 and <= 6)
            {
                var index = CDistortionIndex.FromKey(number);
                return $"DISTORTION_POS{CDistortionIndex.ResultPosition(index)}_CAM{(number % 2 == 1 ? 2 : 4)}{parts[2]}";
            }
            throw new InvalidOperationException($"알 수 없는 Align LastLoad 항목: {parameterKey}");
        }
        private static string[] Names(IReadOnlyCollection<int> groups) => Enumerable.Range(1, 4).Select(n => $"AK{n}")
            .Concat(CDistortionIndex.GateToRear.Where(groups.Contains).SelectMany(index =>
            {
                var first = CDistortionIndex.FirstKey(index);
                return new[] { $"DK{first}", $"DK{first + 1}" };
            })).ToArray();
        private static string[] ParameterKeys(IReadOnlyCollection<int> groups) => Names(groups).SelectMany(name => new[] { $"ALIGNBASE_{name}_X", $"ALIGNBASE_{name}_Y" }).ToArray();
        private static double Read(IReadOnlyDictionary<string, string> values, string key)
        {
            if (!values.TryGetValue(key, out var text) || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
                throw new InvalidOperationException($"{key}의 유효한 숫자 값이 필요합니다.");
            return value;
        }
        private ST_ALIGN_INTERPOLATION_KEY[] Keys()
        {
            var recipe = _recipe ?? throw new InvalidOperationException("Distortion 레시피가 준비되지 않았습니다.");
            var p = recipe.Parameters.ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
            var keys = CAlignKeyGeometry.Create(p, _stageYPositions, _alignKeyMargins);
            if (_results is not { } loads) return keys;
            return keys.Select(key =>
            {
                var x = $"ALIGNBASE_{key.Name}_X";
                var y = $"ALIGNBASE_{key.Name}_Y";
                return loads.TryGetValue(x, out var lx) && loads.TryGetValue(y, out var ly)
                    ? key.WithMeasurement(Read(p, x), Read(p, y), lx, ly) : key;
            }).ToArray();
        }

        public async Task Prepare(CancellationToken token)
        {
            // @흐름 [얼라인왜곡] 조건동결 - Recipe, DK 그룹, Stage 위치, AK Margin, Tolerance를 측정 전에 고정한다.
            Volatile.Write(ref _snapshot, null);
            _pending = null; _results = null; _offsets = null; _model = null; _loadedAt = null; _saved = false;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            _distortionMode = 0;
            var option = settings.LoadSection(EN_SETTING_TAB.Option).ToArray();
            var mode = CDistortionMode.Read(option);
            CDistortionMode.RequireIps(mode); // Do not signal ABLE for pixel data without an SDC algorithm.
            _input = await capture(token).ConfigureAwait(false);
            _recipe = await recipes.LoadDistortionInputs(_input.RecipeId, token).ConfigureAwait(false) ?? throw new InvalidOperationException("Distortion 레시피를 찾을 수 없습니다.");
            _alignKeyMargins = CAlignKeyMarginSettings.Read(option);
            _stageYPositions = Array.AsReadOnly(CAlignKeyGeometry.ReadStagePositions(_recipe, _alignKeyMargins));
            _groups = CRunOptionSettings.Read(option).DistortionGroups.ToArray();
            var op = option.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            _tolerance = CAlignOffsetTolerance.Parse(op.GetValueOrDefault(CAlignOffsetTolerance.SettingKey, "0.5"));
            var selection = ST_WAPAGE_SELECTION.Read(option);
            selection.Validate();
            var ranges = CAlignWapageService.ReadRanges(option, selection);
            _ = new CAlignInterpolation(Keys(), Names(_groups).Where(name => name.StartsWith("DK", StringComparison.Ordinal)).ToArray());
            var rp = _recipe.Parameters.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            foreach (var key in ParameterKeys(_groups)) _ = Read(rp, key);
            // Keep the viewer frame small: shot offsets/history are unrelated to key measurement display.
            var displayKeys = ParameterKeys(CDistortionIndex.GateToRear).ToHashSet(StringComparer.OrdinalIgnoreCase);
            displayKeys.UnionWith(new[] { "GLASS_SIZE_X", "GLASS_SIZE_Y" });
            displayKeys.UnionWith(CDistortionIndex.MeasurementOrder.Select(CDistortionIndex.PairKey));
            var frozenRecipe = _recipe with { Parameters = Array.AsReadOnly(_recipe.Parameters.Where(p => displayKeys.Contains(p.Key)).ToArray()), History = [] };
            Volatile.Write(ref _snapshot, new(Guid.NewGuid(), frozenRecipe, GlassId, Array.AsReadOnly(_groups.ToArray()),
                new System.Collections.ObjectModel.ReadOnlyDictionary<string, double>(new Dictionary<string, double>()), null)
            {
                StageYPositions = _stageYPositions,
                AlignKeyMargins = _alignKeyMargins,
                IsSimulation = interfaces.GetInterfaceCommunicationList(EN_EQP_MODULE.Melsec).Any(device => device.IsSimulation)
            });
            // @흐름 [Wapage] 조건분리 - 선택 CAM의 Vision/Base/Range만 사용한다. 일반 Distortion의 AK 4개와 선택 DK는 유지한다.
            _io.Validate(ParameterKeys(_groups).Select(ResultId).ToArray(), false);
            var cameras = string.Join(",", Enumerable.Range(1, 4).Where(selection.Enabled));
            var wapage = selection.Used
                ? $"CAM={cameras}; Range(pixel) " + string.Join(", ", CAlignWapageService.SelectedPoints(selection)
                    .Select(p => $"{p.Axis}{p.Camera}={ranges[p.RangeId]:0.####}"))
                : "OFF";
            var order = CDistortionIndex.MeasurementOrder;
            var selected = _groups.Length == 0 ? "AK Only" : string.Join("→", order.Where(_groups.Contains));
            var positions = order.Select(index =>
                $"POS{index} W{CDistortionIndex.PositionAddress(index):X}={rp[CDistortionIndex.PairKey(index)]}({_stageYPositions[CDistortionIndex.Slot(index)]:0.####})");
            Log($"측정 조건 동결 · Mode={mode} IPS (mm) · Recipe={_recipe.Name} · 기판 Gate→Rear · Index={selected} · Count={_groups.Length} · Wapage={wapage} · AK1 Y(POS0 기준 Stage Y) mm · {string.Join(", ", positions)}");
            Log($"측정 조건 준비 완료 · {watch.ElapsedMilliseconds} ms · MELSEC 전송 시작");
            watch.Restart();
            settings.CheckDistortionSelection(_recipe.Id, _stageYPositions);
            var context = selection.Used ? _io.BaseContext(_recipe.Id) : default;
            var readback = await _io.PrepareDistortion(selection, ranges, _groups, _stageYPositions, mode, token).ConfigureAwait(false);
            _distortionMode = mode;
            if (selection.Used)
            {
                var warning = context == _io.BaseContext(_recipe.Id)
                    ? await settings.WapageBases.RememberAsync(context, selection, readback).ConfigureAwait(false)
                    : "MELSEC 모드 변경 · Wapage Base 이력 저장 제외";
                if (warning is not null) Log(warning);
            }
            Log($"Wapage {wapage} · Distortion Mode/Count/Index/Stage Y 기록 및 읽기 확인 완료 · {watch.ElapsedMilliseconds} ms");
        }
        public async Task LoadResults(CancellationToken token)
        {
            if (_recipe is null) throw new InvalidOperationException("Distortion 준비가 필요합니다.");
            CDistortionMode.RequireIps(_distortionMode);
            await _io.VerifyIpsModeAsync(token).ConfigureAwait(false);
            var keys = ParameterKeys(_groups);
            var values = await _io.ReadValues(keys.Select(ResultId).ToArray(), token).ConfigureAwait(false);
            _results = keys.ToDictionary(key => key, key => values[ResultId(key)], StringComparer.OrdinalIgnoreCase);
            _loadedAt = DateTimeOffset.Now;
            if (Snapshot is { } frame)
                Volatile.Write(ref _snapshot, frame with { LastLoads = new System.Collections.ObjectModel.ReadOnlyDictionary<string, double>(
                    new Dictionary<string, double>(_results, StringComparer.OrdinalIgnoreCase)), LoadedAt = _loadedAt });
            foreach (var key in keys) Log($"측정값 취득 · {key}={_results[key]:0.####} mm ({ResultId(key)})");
        }
        public Task Calculate(CancellationToken token) => Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            CDistortionMode.RequireIps(_distortionMode);
            if (_results is null || _recipe is null) throw new InvalidOperationException("Distortion 측정 결과가 없습니다.");
            var measuredKeys = Keys();
            _model = new(measuredKeys, Names(_groups).Where(name => name.StartsWith("DK", StringComparison.Ordinal)).ToArray());
            foreach (var key in measuredKeys)
                if (key.MarkX is { } mx && key.MarkY is { } my)
                    Log($"{key.Name} AK1 기준 mm · 설계 ({key.X - _alignKeyMargins.X:0.####}, {key.Y - _alignKeyMargins.Y:0.####}) → Base−Load 반영 ({mx - _alignKeyMargins.X:0.####}, {my - _alignKeyMargins.Y:0.####})");
            var offsets = CAlignShotOffsetData.Calculate(_recipe, _model, _alignKeyMargins);
            // @보호 [얼라인왜곡] 허용범위 - 한 Shot의 X 또는 Y가 Tolerance를 넘으면 전체 자동 적용을 취소한다.
            var exceeded = CAlignOffsetTolerance.Check(_tolerance, offsets).ExceededShots;
            if (exceeded.Count > 0) throw new InvalidOperationException($"Align Offset Tolerance ±{_tolerance:0.000} mm 초과 {exceeded.Count} Shot. 전체 적용 취소. " + string.Join("; ", exceeded.Take(8).Select(shot => $"Cell{shot.CellNo}/{shot.ShotName}: X={shot.X:0.000}, Y={shot.Y:0.000}")));
            _offsets = offsets;
            Log($"Base−LastLoad 라그랑주 계산 완료 · {offsets.Count} Shot · Tolerance ±{_tolerance:0.000} mm · 설계 좌표 기준");
        }, token);
        public async Task Save(CancellationToken token)
        {
            if (_saved) return;
            CDistortionMode.RequireIps(_distortionMode);
            if (_recipe is null || _input is null || _model is null || _offsets is null || _results is null)
                throw new InvalidOperationException("Distortion 보정 계산이 완료되지 않았습니다.");
            // @파일 [얼라인왜곡] 저장 - 준비 때 읽은 Recipe가 변경되지 않았을 때만 Offset과 감사 로그를 같은 측정 스냅샷으로 남긴다.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var selected = Names(_groups).ToHashSet(StringComparer.Ordinal);
            var p = _recipe.Parameters.ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
            double? OptionalBase(string name, string axis) => p.TryGetValue($"ALIGNBASE_{name}_{axis}", out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;
            var keyLog = Keys().Select(key =>
            {
                var delta = selected.Contains(key.Name) ? new ST_ALIGN_CORRECTION(key.CorrectionX!.Value, key.CorrectionY!.Value) : (ST_ALIGN_CORRECTION?)null;
                return new ST_ALIGN_OFFSET_KEY_LOG(key.Name, selected.Contains(key.Name), key.X, key.Y, OptionalBase(key.Name, "X"), OptionalBase(key.Name, "Y"),
                    _results.GetValueOrDefault($"ALIGNBASE_{key.Name}_X", double.NaN) is var x && double.IsFinite(x) ? x : null,
                    _results.GetValueOrDefault($"ALIGNBASE_{key.Name}_Y", double.NaN) is var y && double.IsFinite(y) ? y : null, delta?.X, delta?.Y);
            }).ToArray();
            var simulation = interfaces.GetInterfaceCommunicationList(EN_EQP_MODULE.Melsec).Any(device => device.IsSimulation);
            var entry = new ST_ALIGN_OFFSET_LOG(_recipe.Id, _recipe.Name, false, DateTimeOffset.Now, _loadedAt, simulation, keyLog, _offsets)
            {
                Tolerance = _tolerance, CalculatedOffsets = _offsets, GlassId = GlassId,
                RunId = Snapshot?.RunId ?? Guid.NewGuid(), StageYPositions = _stageYPositions, AlignKeyMargins = _alignKeyMargins
            };
            Log($"보정 저장 시작 · {_offsets.Count} Shot · Recipe={_recipe.Name}");
            var saved = await recipes.SaveDistortion(_recipe, entry, audit, token).ConfigureAwait(false);
            Log($"레시피 및 이력 저장 완료 · {watch.ElapsedMilliseconds} ms");
            var parameters = new Dictionary<string, string>(_input.Parameters, StringComparer.OrdinalIgnoreCase);
            foreach (var key in parameters.Keys.Where(CAlignShotOffsetData.IsParameterKey).ToArray()) parameters.Remove(key);
            // The live request factory rebuilds parameters from the committed cache at DoReady.
            // Full requests supplied by other callers still get both axes immediately.
            if (_input.Parameters.Count != 0)
                foreach (var item in saved.Parameters.Where(item => CAlignShotOffsetData.IsParameterKey(item.Key))) parameters[item.Key] = item.Value;
            Interlocked.Exchange(ref _pending, _input with { Parameters = parameters });
            _saved = true;
            Log($"이번 Glass Align Offset 갱신 완료 · {_offsets.Count} Shot · {watch.ElapsedMilliseconds} ms");
        }
        public ST_STAGE_PROCESS_REQUEST? TakePreparedRequest(string recipeId)
        {
            var pending = Volatile.Read(ref _pending);
            if (pending is null) return null;
            if (!pending.RecipeId.Equals(recipeId, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Distortion과 DoReady의 레시피가 다릅니다.");
            return Interlocked.CompareExchange(ref _pending, null, pending) == pending ? pending : null;
        }
        private void Log(string text) { try { log?.Invoke(text); } catch (Exception error) { System.Diagnostics.Trace.TraceError("Distortion log failed: " + error); } }
    }

    // @통신 [Wapage] 공통전송 - 자동 시퀀스와 수동 설정은 같은 카메라 선택과 읽기 대조를 사용한다.
    public sealed class CAlignWapageService
    {
        // Vision source addresses stay unchanged. The user-confirmed destination order is
        // CAM1..4 X -> X1..4, then CAM1..4 Y -> Y1..4 (not the interleaved 0.12 sheet remarks).
        public static IReadOnlyList<ST_WAPAGE_ALIGNBASE_POINT> Points { get; } = Enumerable.Range(0, 8).Select(index =>
        {
            var axis = index < 4 ? "X" : "Y";
            var camera = index % 4 + 1;
            return new ST_WAPAGE_ALIGNBASE_POINT($"CAM{camera} {axis} → {axis}{camera}", $"SVID_FINEALN_CAM{camera}_GLS_RESULT_{axis}",
                $"PROCESS_WAPAGE_ALIGNBASE_{axis}{camera}", $"PROCESS_WAPAGE_ALIGNBASE_RAGNE_{axis}{camera}") { Camera = camera, Axis = axis };
        }).ToArray();

        // @보호 [Wapage] 요청직렬화 - 화면별 서비스 인스턴스가 달라도 같은 PLC 조건을 동시에 변경할 수 없다.
        private static readonly SemaphoreSlim Gate = new(1, 1);
        private sealed class Guard : IDisposable
        {
            private int _released;
            public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) Gate.Release(); }
        }
        public static IDisposable Enter() => Gate.Wait(0) ? new Guard()
            : throw new InvalidOperationException("Distortion 측정 또는 Wapage 작업 중입니다. 완료 후 다시 시도하세요.");
        internal static async Task<IDisposable> EnterAuto(CancellationToken token)
        {
            await Gate.WaitAsync(token).ConfigureAwait(false);
            return new Guard();
        }

        public static double ToPixels(double toleranceMm, double resolution)
        {
            if (!(resolution > 0) || !double.IsFinite(resolution) || toleranceMm < 0 || !double.IsFinite(toleranceMm / resolution))
                throw new InvalidOperationException("Align 분해능은 양수, Wapage 허용범위는 0 이상의 유한한 값이어야 합니다.");
            return toleranceMm / resolution;
        }
        // COMMON stores mm per axis. The MELSEC driver applies its own fixed-point scale once.
        public static IReadOnlyDictionary<string, double> ReadRanges(IReadOnlyList<ST_SYSTEM_PARAMETER> options, ST_WAPAGE_SELECTION selection)
        {
            selection.Validate();
            var ranges = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (!selection.Used) return ranges;
            double ReadNumber(string key)
            {
                var text = options.FirstOrDefault(p => p.Use && p.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value;
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                    ? number : throw new InvalidOperationException($"COMMON > ALIGN의 {key} 값을 확인하세요.");
            }
            var resolution = ReadNumber(CSettingManager.AlignCameraResolutionKey);
            if (resolution <= 0) throw new InvalidOperationException("Align Camera Resolution은 0보다 커야 합니다.");
            foreach (var p in SelectedPoints(selection))
            {
                var mm = ReadNumber(p.ToleranceKey);
                if (mm < 0 || Math.Round(mm / resolution * 10000, MidpointRounding.AwayFromZero) > int.MaxValue)
                    throw new InvalidOperationException($"CAM{p.Camera} {p.Axis} Range(mm)는 0 이상이며 MELSEC 전송 범위 안이어야 합니다.");
                ranges.Add(p.RangeId, ToPixels(mm, resolution));
            }
            return ranges;
        }

        public static ST_WAPAGE_ALIGNBASE_POINT[] SelectedPoints(ST_WAPAGE_SELECTION selection) =>
            Points.Where(point => selection.Enabled(point.Camera)).ToArray();
        private static ST_WAPAGE_ALIGNBASE_POINT[] RequiredPoints(ST_WAPAGE_SELECTION selection)
        {
            selection.Validate();
            if (!selection.Used) throw new InvalidOperationException("Setting > COMMON > ALIGN에서 Wapage Use를 ON으로 설정하세요.");
            return SelectedPoints(selection);
        }

        private readonly Func<IReadOnlyList<ST_MELSEC_MAP_DATA>> _map;
        private readonly Func<IReadOnlyList<ST_INTERFACE_COMM_STATUS>> _connections;
        private readonly Func<string, CancellationToken, double> _read;
        private readonly Action<string, double, CancellationToken> _write;
        public CAlignWapageService(CInterfaceManager? manager) : this(() => manager?.Melsec.GetMapList() ?? [],
            () => manager?.GetInterfaceCommunicationList(EN_EQP_MODULE.Melsec) ?? [],
            (id, token) => manager?.Melsec.ReadDoubleNoLog(id, token) ?? throw new InvalidOperationException("MELSEC이 연결되어 있지 않습니다."),
            (id, value, token) => { if (manager is null) throw new InvalidOperationException("MELSEC이 연결되어 있지 않습니다."); manager.Melsec.WriteDouble(id, value, token); }) { }
        public CAlignWapageService(Func<IReadOnlyList<ST_MELSEC_MAP_DATA>> map, Func<IReadOnlyList<ST_INTERFACE_COMM_STATUS>> connections,
            Func<string, CancellationToken, double> read, Action<string, double, CancellationToken> write)
        { _map = map; _connections = connections; _read = read; _write = write; }

        public ST_WAPAGE_BASE_CONTEXT BaseContext(string recipeId)
        {
            var device = _map().FirstOrDefault(row => string.Equals(row.Id, ST_WAPAGE_SELECTION.UseKey, StringComparison.OrdinalIgnoreCase))?.DeviceNo ?? 0;
            var simulation = _connections().Any(d => d.Number == device &&
                (d.IsSimulation || d.ConnectionState == EN_COMM_STATE.Simulation));
            return new ST_WAPAGE_BASE_CONTEXT(recipeId, simulation).Normalized();
        }

        internal Dictionary<string, ST_MELSEC_MAP_DATA> Validate(IReadOnlyCollection<string> ids, bool write)
        {
            var map = _map().ToDictionary(row => row.Id, StringComparer.OrdinalIgnoreCase);
            var connections = _connections();
            foreach (var id in ids)
            {
                if (!map.TryGetValue(id, out var row) || !row.Use || string.IsNullOrWhiteSpace(row.Address) || row.Address.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"{id}의 MELSEC 주소와 USE 설정을 확인하세요.");
                if (row.DataType != EN_MELSEC_DATA_TYPE.Double || row.Access == EN_MELSEC_ACCESS.Write || write && row.Access != EN_MELSEC_ACCESS.ReadWrite)
                    throw new InvalidOperationException($"{id}의 DOUBLE 형식과 {(write ? "읽기/쓰기" : "읽기")} 권한을 확인하세요.");
                if (id.StartsWith("SVID_", StringComparison.Ordinal) || id.StartsWith("DISTORTION_POS", StringComparison.Ordinal) ? row.Direction != EN_MELSEC_DIRECTION.In : row.Direction != EN_MELSEC_DIRECTION.Out)
                    throw new InvalidOperationException($"{id}의 MELSEC 입출력 방향을 확인하세요.");
                CMelsec.ValidateMapData(row);
                var connection = connections.FirstOrDefault(item => item.Module == EN_EQP_MODULE.Melsec && item.Number == row.DeviceNo);
                if (connection is null || !(connection.IsSimulation || connection.ConnectionState is EN_COMM_STATE.Online or EN_COMM_STATE.Simulation))
                    throw new InvalidOperationException("MELSEC이 연결되어 있지 않습니다.");
            }
            return map;
        }

        public Task<IReadOnlyDictionary<string, double>> Load(ST_WAPAGE_SELECTION selection, CancellationToken token = default)
        {
            var points = RequiredPoints(selection);
            return ReadValues(points.SelectMany(point => new[] { point.VisionId, point.BaseId, point.RangeId }).ToArray(), token);
        }
        internal Task<IReadOnlyDictionary<string, double>> ReadValues(string[] ids, CancellationToken token)
        {
            Validate(ids, false);
            return Task.Run<IReadOnlyDictionary<string, double>>(() => Read(ids, token), token);
        }
        private Dictionary<string, double> Read(IEnumerable<string> ids, CancellationToken token)
        {
            var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                token.ThrowIfCancellationRequested();
                var value = _read(id, token); // READ_SCALE is already applied by CMelsec.
                if (!double.IsFinite(value)) throw new InvalidOperationException($"{id}의 MELSEC 값이 유한한 숫자가 아닙니다.");
                values.Add(id, value);
            }
            return values;
        }
        private static (string Id, double Value)[] BaseValues(ST_WAPAGE_ALIGNBASE_POINT[] points, IReadOnlyDictionary<string, double> vision)
        {
            if (vision.Count != points.Length || points.Any(point => !vision.TryGetValue(point.VisionId, out var value) || !double.IsFinite(value)))
                throw new InvalidOperationException("선택한 CAM의 Vision X/Y 값을 먼저 Load해 주세요.");
            return points.Select(point => (point.BaseId, vision[point.VisionId])).ToArray();
        }
        private static (string Id, double Value)[] RangeValues(ST_WAPAGE_ALIGNBASE_POINT[] points, IReadOnlyDictionary<string, double> ranges)
        {
            return points.Select(p =>
            {
                if (!ranges.TryGetValue(p.RangeId, out var pixels) || !double.IsFinite(pixels) || pixels < 0)
                    throw new InvalidOperationException($"CAM{p.Camera} {p.Axis} Range 설정을 확인하세요.");
                return (p.RangeId, pixels);
            }).ToArray();
        }
        public Task<IReadOnlyDictionary<string, double>> SetBase(ST_WAPAGE_SELECTION selection, IReadOnlyDictionary<string, double> vision, CancellationToken token = default)
            => Commit(selection, BaseValues(RequiredPoints(selection), vision), token);
        public Task<IReadOnlyDictionary<string, double>> SetRange(ST_WAPAGE_SELECTION selection, IReadOnlyDictionary<string, double> ranges, CancellationToken token = default)
            => Commit(selection, RangeValues(RequiredPoints(selection), ranges), token);
        public Task Publish(ST_WAPAGE_SELECTION selection, CancellationToken token = default) => Commit(selection, [], token);

        private static (string Id, double Value) ModeValue(int mode)
        {
            if (mode is not (CDistortionMode.Ips or CDistortionMode.Sdc))
                throw new InvalidOperationException("Distortion Mode는 1 (IPS) 또는 2 (SDC)만 가능합니다.");
            return (CDistortionMode.MapId, mode);
        }

        // AK is always measured and excluded from Count. Index slots are fixed even for sparse selections.
        private static (string Id, double Value)[] DistortionSelectionValues(IReadOnlyCollection<int> groups)
        {
            if (groups.Any(index => index is < 1 or > 3) || groups.Distinct().Count() != groups.Count)
                throw new InvalidOperationException("Distortion Index 1~3을 중복 없이 선택하세요.");

            var values = new (string Id, double Value)[4];
            values[0] = ("PROCESS_DISTORTION_COUNT", groups.Count);
            foreach (var index in CDistortionIndex.MeasurementOrder)
                values[1 + CDistortionIndex.TransferSlot(index)] = (CDistortionIndex.EnableId(index), groups.Contains(index) ? 1 : 0);
            return values;
        }

        // Only an active recipe or AUTO preparation supplies absolute Stage Y positions from POS0.
        private (string Id, double Value)[] DistortionValues(IReadOnlyCollection<int> groups, IReadOnlyList<double> positions, int mode)
        {
            if (positions.Count != 3)
                throw new InvalidOperationException("Gate→Rear 순서의 Stage Y 위치 3개를 확인하세요.");

            var values = new (string Id, double Value)[8];
            values[0] = ModeValue(mode);
            DistortionSelectionValues(groups).CopyTo(values, 1);
            foreach (var index in CDistortionIndex.MeasurementOrder)
                values[5 + CDistortionIndex.TransferSlot(index)] = (CDistortionIndex.PositionId(index), positions[CDistortionIndex.Slot(index)]);

            ValidateDistortionOutputs(values);
            return values;
        }

        private void ValidateDistortionOutputs((string Id, double Value)[] values, int firstAddress = CDistortionMode.Address)
        {
            var map = Validate(values.Select(item => item.Id).ToArray(), true);
            for (var i = 0; i < values.Length; i++)
            {
                var row = map[values[i].Id];
                var expected = firstAddress + 2 * i;
                var address = $"W{expected:X}";
                if (row.DeviceNo != 0 || !row.Address.Equals(address, StringComparison.OrdinalIgnoreCase) ||
                    row.Length != 2 || row.ReadScale != 0.0001 || row.WriteScale != 10000)
                    throw new InvalidOperationException($"{row.Id} 매핑을 확인하세요. MELSEC 0 / {address} / 2 Word / Read 0.0001 / Write 10000");
                var alias = map.Values.FirstOrDefault(other => other != row && other.Address.StartsWith('W') && CMelsec.OverlapsWords(row, other));
                if (alias is not null)
                    throw new InvalidOperationException($"{row.Id}({address})와 {alias.Id}({alias.Address})의 MELSEC 영역이 겹칩니다.");
                _ = ExpectedValue(row, values[i].Value);
            }
        }

        // The caller owns Enter() across the settings save and the entire readback.
        public Task PublishDistortionSelection(IReadOnlyCollection<int> groups, CancellationToken token = default)
        {
            var outputs = DistortionSelectionValues(groups);
            ValidateDistortionOutputs(outputs, firstAddress: 0x80C0);
            return Write(outputs, token, "Distortion Count / Index");
        }

        public Task PublishDistortionMode(int mode, CancellationToken token = default)
        {
            var outputs = new[] { ModeValue(mode) };
            ValidateDistortionOutputs(outputs);
            return Write(outputs, token, "Distortion Mode");
        }

        public async Task VerifyIpsModeAsync(CancellationToken token)
        {
            ValidateDistortionOutputs([ModeValue(CDistortionMode.Ips)]);
            var values = await ReadValues([CDistortionMode.MapId], token).ConfigureAwait(false);
            var mode = values[CDistortionMode.MapId];
            if (mode != CDistortionMode.Ips)
                throw new InvalidOperationException($"W80BE Distortion Mode 수신값 {mode:0.####} · IPS (1) 확인이 필요합니다. Setting > ALIGN에서 모드를 저장한 후 다시 측정하세요.");
        }

        public Task PublishDistortion(IReadOnlyCollection<int> groups, IReadOnlyList<double> stageYPositions, CancellationToken token = default) =>
            PublishDistortion(groups, stageYPositions, CDistortionMode.Ips, token);

        public Task PublishDistortion(IReadOnlyCollection<int> groups, IReadOnlyList<double> stageYPositions, int mode, CancellationToken token) =>
            Write(DistortionValues(groups, stageYPositions, mode), token, "Distortion");

        internal async Task<IReadOnlyDictionary<string, double>> PrepareDistortion(ST_WAPAGE_SELECTION selection, IReadOnlyDictionary<string, double> ranges, IReadOnlyCollection<int> groups,
            IReadOnlyList<double> stageYPositions, int mode, CancellationToken token)
        {
            CDistortionMode.RequireIps(mode);
            selection.Validate();
            var control = DistortionValues(groups, stageYPositions, mode).ToList();
            if (selection.Used)
            {
                var points = RequiredPoints(selection);
                var vision = await ReadValues(points.Select(point => point.VisionId).ToArray(), token).ConfigureAwait(false);
                control.AddRange(BaseValues(points, vision));
                control.AddRange(RangeValues(points, ranges));
            }
            return await Commit(selection, control.ToArray(), token).ConfigureAwait(false);
        }

        // @통신 [Wapage] 활성화순서 - 전역 OFF를 확인한 뒤 CAM 4개와 측정 조건을 쓰고 대조한다. 최종 ON은 모든 확인이 끝난 경우에만 쓴다.
        private async Task<IReadOnlyDictionary<string, double>> Commit(ST_WAPAGE_SELECTION selection, (string Id, double Value)[] data, CancellationToken token)
        {
            selection.Validate();
            const string global = ST_WAPAGE_SELECTION.UseKey;
            var cameras = Enumerable.Range(1, 4).Select(n => (Id: ST_WAPAGE_SELECTION.CameraKey(n), Value: selection.Enabled(n) ? 1d : 0d)).ToArray();
            var ids = cameras.Select(item => item.Id).Prepend(global).ToArray();
            var map = Validate(ids.Concat(data.Select(item => item.Id)).ToArray(), true);
            for (var index = 0; index < ids.Length; index++)
            {
                var row = map[ids[index]];
                var address = $"W{0x8070 + index * 2:X}";
                if (!row.Address.Equals(address, StringComparison.OrdinalIgnoreCase) || row.DeviceNo != map[global].DeviceNo ||
                    row.Length != 2 || row.ReadScale != 0.0001 || row.WriteScale != 10000)
                    throw new InvalidOperationException($"{row.Id}의 MELSEC 매핑을 확인하세요. {address} / 2 Word / Read 0.0001 / Write 10000");
                var alias = map.Values.FirstOrDefault(other => other.Use && other != row && CMelsec.OverlapsWords(row, other));
                if (alias is not null)
                    throw new InvalidOperationException($"{row.Id}({address})와 {alias.Id}({alias.Address})의 MELSEC 영역이 겹칩니다.");
            }

            foreach (var (id, value) in data)
            {
                var point = Points.FirstOrDefault(p => p.RangeId == id);
                if (point is null) continue;
                var row = map[id];
                if (!row.Address.Equals(point.RangeAddress, StringComparison.OrdinalIgnoreCase) ||
                    row.DeviceNo != map[global].DeviceNo || row.Length != 2 || row.ReadScale != 0.0001 || row.WriteScale != 10000 ||
                    map.Values.Any(other => other.Use && other != row && CMelsec.OverlapsWords(row, other)))
                    throw new InvalidOperationException($"CAM{point.Camera} {point.Axis} Range 매핑을 확인하세요. {point.RangeAddress} / 2 Word / ×10000");
                _ = ExpectedValue(row, value);
            }

            await Write([(global, 0)], token).ConfigureAwait(false);
            var operation = data.Any(item => item.Id == "PROCESS_DISTORTION_COUNT") ? "Distortion / Wapage" : "Wapage";
            var result = await Write([.. cameras, .. data], token, operation).ConfigureAwait(false);
            if (selection.Used)
            {
                try { await Write([(global, 1)], token).ConfigureAwait(false); }
                catch (Exception enableError)
                {
                    // @보호 [Wapage] 전역복구 - ON 요청 이후 읽기 실패나 취소 시 독립 제한 시간으로 OFF 복구를 확인한다.
                    using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await Write([(global, 0)], recovery.Token).ConfigureAwait(false); }
                    catch (Exception recoveryError)
                    {
                        throw new InvalidOperationException($"Wapage ON 확인과 OFF 복구에 실패했습니다. MELSEC을 확인하세요.\n{enableError.Message}\n{recoveryError.Message}", enableError);
                    }
                    throw;
                }
            }
            return result;
        }
        private static double ExpectedValue(ST_MELSEC_MAP_DATA row, double value)
        {
            var raw = Math.Round(value * row.WriteScale, MidpointRounding.AwayFromZero);
            if (!double.IsFinite(raw) || raw < int.MinValue || raw > int.MaxValue)
                throw new InvalidOperationException($"{row.Id} 값이 MELSEC 저장 범위를 초과합니다.");
            return raw * row.ReadScale;
        }

        private Task<IReadOnlyDictionary<string, double>> Write((string Id, double Value)[] values, CancellationToken token, string operation = "Wapage")
        {
            var map = Validate(values.Select(item => item.Id).ToArray(), true);
            var expected = values.ToDictionary(item => item.Id, item => ExpectedValue(map[item.Id], item.Value), StringComparer.OrdinalIgnoreCase);
            return Task.Run<IReadOnlyDictionary<string, double>>(() =>
            {
                var completed = 0;
                try
                {
                    foreach (var item in values)
                    {
                        token.ThrowIfCancellationRequested();
                        _write(item.Id, item.Value, token); // WRITE_SCALE is applied once, inside CMelsec.
                        completed++;
                    }
                    var readback = Read(values.Select(item => item.Id), token);
                    foreach (var pair in expected)
                        if (Math.Abs(readback[pair.Key] - pair.Value) > 1e-7)
                            throw new InvalidOperationException($"{pair.Key}({map[pair.Key].Address}) 요청 {pair.Value:0.####}, 수신 {readback[pair.Key]:0.####}");
                    return readback;
                }
                catch (Exception exception)
                {
                    throw new InvalidOperationException($"{operation} 전송 확인 실패 (쓰기 완료 {completed}/{values.Length}). 일부 값이 변경되었을 수 있습니다.\n{exception.Message}", exception);
                }
            }, token);
        }
    }


}
