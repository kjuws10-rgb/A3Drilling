namespace Drilling.Common.Review
{
    public static class CReviewRulePlanBuilder
    {
        public static ST_REVIEW_RULE_PLAN Build(ST_REVIEW_PLAN plan, ST_REVIEW_RULE_CONFIGURATION configuration)
        {
            ArgumentNullException.ThrowIfNull(plan);
            if (configuration.Rule == EN_REVIEW_CORRECTION_RULE.Fine && !configuration.IsZeroLineFollowUp)
                return BuildFine(plan, configuration);

            var targets = configuration.Rule switch
            {
                EN_REVIEW_CORRECTION_RULE.Simple => BuildSimple(plan, configuration.ReferenceShotKey),
                EN_REVIEW_CORRECTION_RULE.Rough => BuildRough(plan, configuration.RoughReference, configuration.Scope),
                EN_REVIEW_CORRECTION_RULE.Fine => BuildUnshiftedFine(plan, configuration.FineLineCount),
                EN_REVIEW_CORRECTION_RULE.Edge => BuildEdge(plan),
                _ => []
            };
            return new(configuration, targets);
        }

        private static IReadOnlyList<ST_REVIEW_RULE_TARGET> BuildSimple(ST_REVIEW_PLAN plan, string key)
        {
            var point = TryGetPoint(plan, CReviewManager.NormalizeShotKey(key));
            return point is null || point.HeadNo <= 0 ? [] : [CreateTarget(point, "SIMPLE")];
        }

        private static IReadOnlyList<ST_REVIEW_RULE_TARGET> BuildRough(ST_REVIEW_PLAN plan, EN_REVIEW_REFERENCE_LINE reference, EN_REVIEW_CORRECTION_SCOPE scope)
        {
            if (scope == EN_REVIEW_CORRECTION_SCOPE.HeadCell)
            {
                return BuildRoughByHeadCell(plan, reference);
            }

            var cells = EnumerateCells(plan).ToArray();
            var headRanges = new Dictionary<int, (double MinY, double MaxY)>();
            foreach (var cell in cells)
            {
                for (var column = 0; column < cell.Columns; column++)
                {
                    UpdateHeadRange(GetPoint(plan, cell, 0, column), headRanges);
                    if (cell.Rows > 1)
                    {
                        UpdateHeadRange(GetPoint(plan, cell, cell.Rows - 1, column), headRanges);
                    }
                }
            }

            var targetYByHead = headRanges.ToDictionary(item => item.Key, item => ResolveReferenceY(item.Value, reference));
            var selectedByHead = new Dictionary<int, ST_REVIEW_PLAN_POINT>();
            foreach (var cell in cells)
            {
                for (var row = 0; row < cell.Rows; row++)
                    for (var column = 0; column < cell.Columns; column++)
                    {
                        var point = GetPoint(plan, cell, row, column);
                        if (!IsExecutablePoint(point) || !targetYByHead.TryGetValue(point.HeadNo, out var targetY))
                        {
                            continue;
                        }

                        if (!selectedByHead.TryGetValue(point.HeadNo, out var selected) || IsEarlierRoughPoint(point, selected, targetY))
                        {
                            selectedByHead[point.HeadNo] = point;
                        }
                    }
            }

            return selectedByHead.OrderBy(item => item.Key).Select(item => CreateTarget(item.Value, reference.ToString().ToUpperInvariant())).ToArray();
        }

        private static IReadOnlyList<ST_REVIEW_RULE_TARGET> BuildRoughByHeadCell(ST_REVIEW_PLAN plan, EN_REVIEW_REFERENCE_LINE reference)
        {
            // The plan point list is lazy.  Do not materialize every Shot and
            // then group/sort it for HEAD + CELL.  Rough only needs the edge rows
            // and the three rows around its calculated reference position.
            var cells = EnumerateCells(plan).ToArray();
            if (cells.Length == 0)
            {
                return[];
            }

            var headRanges = new Dictionary<int, (double MinY, double MaxY)>();
            foreach (var cell in cells)
            {
                for (var column = 0; column < cell.Columns; column++)
                {
                    UpdateHeadRange(GetPoint(plan, cell, 0, column), headRanges);
                    if (cell.Rows > 1)
                    {
                        UpdateHeadRange(GetPoint(plan, cell, cell.Rows - 1, column), headRanges);
                    }
                }
            }

            if (headRanges.Count == 0)
            {
                return[];
            }

            var selectionYByHead = ResolveRoughCellSelectionY(plan, cells, headRanges, reference);
            var selectedByHeadCell = new Dictionary<(int HeadNo, int CellNo), ST_REVIEW_PLAN_POINT>();
            foreach (var cell in cells)
            {
                if (!TryGetCellYRange(plan, cell, out var minimumCellY, out var maximumCellY))
                {
                    continue;
                }

                foreach (var headNo in headRanges.Keys)
                {
                    if (!selectionYByHead.TryGetValue(headNo, out var selectionY) || selectionY < minimumCellY - 0.000001 || selectionY > maximumCellY + 0.000001)
                    {
                        continue;
                    }

                    for (var row = 0; row < cell.Rows; row++)
                        for (var column = 0; column < cell.Columns; column++)
                        {
                            var point = GetPoint(plan, cell, row, column);
                            if (point.HeadNo != headNo || !IsExecutablePoint(point))
                            {
                                continue;
                            }

                            var key = (headNo, point.CellNo);
                            if (!selectedByHeadCell.TryGetValue(key, out var selected) || IsEarlierRoughPoint(point, selected, selectionY))
                            {
                                selectedByHeadCell[key] = point;
                            }
                        }
                }
            }

            return selectedByHeadCell.Values.OrderBy(point => point.HeadNo).ThenBy(point => point.CellNo).Select(point => CreateTarget(point, $"{reference.ToString().ToUpperInvariant()} / HEAD + CELL")).ToArray();
        }

        private static Dictionary<int, double> ResolveRoughCellSelectionY(ST_REVIEW_PLAN plan, IReadOnlyList<CellSlice> cells, IReadOnlyDictionary<int, (double MinY, double MaxY)> headRanges, EN_REVIEW_REFERENCE_LINE reference)
        {
            var selectionYByHead = new Dictionary<int, double>();
            foreach (var headRange in headRanges)
            {
                var targetY = ResolveReferenceY(headRange.Value, reference);
                var bestDistance = double.MaxValue;
                var selectedY = targetY;
                foreach (var cell in cells)
                {
                    if (!TryGetCellYRange(plan, cell, out var minimumCellY, out var maximumCellY) || !CellContainsHead(plan, cell, headRange.Key))
                    {
                        continue;
                    }

                    var distance = DistanceToRange(targetY, minimumCellY, maximumCellY);
                    var candidateY = Math.Clamp(targetY, minimumCellY, maximumCellY);
                    if (distance < bestDistance - 0.000001 || Math.Abs(distance - bestDistance) <= 0.000001 && PreferRoughCellSelectionY(candidateY, selectedY, reference))
                    {
                        bestDistance = distance;
                        selectedY = candidateY;
                    }
                }

                if (bestDistance < double.MaxValue)
                {
                    selectionYByHead[headRange.Key] = selectedY;
                }
            }

            return selectionYByHead;
        }

        private static bool CellContainsHead(ST_REVIEW_PLAN plan, CellSlice cell, int headNo)
        {
            for (var column = 0; column < cell.Columns; column++)
            {
                if (GetPoint(plan, cell, 0, column).HeadNo == headNo || cell.Rows > 1 && GetPoint(plan, cell, cell.Rows - 1, column).HeadNo == headNo)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool PreferRoughCellSelectionY(double candidateY, double selectedY, EN_REVIEW_REFERENCE_LINE reference)
        {
            return reference == EN_REVIEW_REFERENCE_LINE.Last ? candidateY > selectedY : candidateY < selectedY;
        }

        private static bool TryGetCellYRange(ST_REVIEW_PLAN plan, CellSlice cell, out double minimumY, out double maximumY)
        {
            minimumY = double.MaxValue;
            maximumY = double.MinValue;
            for (var column = 0; column < cell.Columns; column++)
            {
                var firstPoint = GetPoint(plan, cell, 0, column);
                if (double.IsFinite(firstPoint.DesignY))
                {
                    minimumY = Math.Min(minimumY, firstPoint.DesignY);
                    maximumY = Math.Max(maximumY, firstPoint.DesignY);
                }

                if (cell.Rows > 1)
                {
                    var lastPoint = GetPoint(plan, cell, cell.Rows - 1, column);
                    if (double.IsFinite(lastPoint.DesignY))
                    {
                        minimumY = Math.Min(minimumY, lastPoint.DesignY);
                        maximumY = Math.Max(maximumY, lastPoint.DesignY);
                    }
                }
            }

            return minimumY <= maximumY;
        }

        private static double ResolveReferenceY((double MinY, double MaxY) range, EN_REVIEW_REFERENCE_LINE reference)
        {
            return reference switch
            {
                EN_REVIEW_REFERENCE_LINE.Last => range.MaxY,
                EN_REVIEW_REFERENCE_LINE.Center => (range.MinY + range.MaxY) / 2.0,
                _ => range.MinY
            };
        }

        private static void UpdateHeadRange(ST_REVIEW_PLAN_POINT point, IDictionary<int, (double MinY, double MaxY)> headRanges)
        {
            if (point.HeadNo <= 0 || !double.IsFinite(point.DesignX) || !double.IsFinite(point.DesignY))
            {
                return;
            }

            if (headRanges.TryGetValue(point.HeadNo, out var range))
            {
                headRanges[point.HeadNo] = (Math.Min(range.MinY, point.DesignY), Math.Max(range.MaxY, point.DesignY));
            }
            else
            {
                headRanges[point.HeadNo] = (point.DesignY, point.DesignY);
            }
        }

        private static bool IsEarlierRoughPoint(ST_REVIEW_PLAN_POINT candidate, ST_REVIEW_PLAN_POINT selected, double targetY)
        {
            var candidateDistance = Math.Abs(candidate.DesignY - targetY);
            var selectedDistance = Math.Abs(selected.DesignY - targetY);
            var distanceComparison = candidateDistance.CompareTo(selectedDistance);
            if (distanceComparison != 0)
            {
                return distanceComparison < 0;
            }

            var yComparison = candidate.DesignY.CompareTo(selected.DesignY);
            if (yComparison != 0)
            {
                return yComparison < 0;
            }

            var xComparison = candidate.DesignX.CompareTo(selected.DesignX);
            if (xComparison != 0)
            {
                return xComparison < 0;
            }

            var cellComparison = candidate.CellNo.CompareTo(selected.CellNo);
            return cellComparison != 0 ? cellComparison < 0 : candidate.ShotNo < selected.ShotNo;
        }

        private static IReadOnlyList<ST_REVIEW_RULE_TARGET> BuildUnshiftedFine(ST_REVIEW_PLAN plan, int lineCount)
        {
            return plan.Points.Where(point => point.CellNo > 0 && point.HeadNo > 0 && double.IsFinite(point.DesignY)).GroupBy(point => point.CellNo).OrderBy(cell => cell.Key).SelectMany(cell =>
            {
                var rows = cell.GroupBy(point => CoordinateKey(point.DesignY)).OrderBy(row => row.Key).ToArray();
                return FineCellRows(rows, lineCount, rows[0].Key, rows[^1].Key).SelectMany((row, lineIndex) => row.OrderBy(point => point.DesignX).ThenBy(point => point.HeadNo).ThenBy(point => point.ShotNo).Select(point => CreateTarget(point, $"CELL {cell.Key:00} LINE {lineIndex + 1}")));
            }).ToArray();
        }

        private static bool IsExecutablePoint(ST_REVIEW_PLAN_POINT point) => point.HeadNo > 0 && point.Use && string.IsNullOrWhiteSpace(point.ExclusionReason) && double.IsFinite(point.DesignX) && double.IsFinite(point.DesignY);
        private static IReadOnlyList<ST_REVIEW_RULE_TARGET> BuildEdge(ST_REVIEW_PLAN plan)
        {
            var targets = new List<ST_REVIEW_RULE_TARGET>();
            foreach (var cell in EnumerateCells(plan))
            {
                for (var row = 1; row <= cell.Rows; row++)
                    for (var column = 1; column <= cell.Columns; column++)
                    {
                        if (row != 1 && row != cell.Rows && column != 1 && column != cell.Columns)
                        {
                            continue;
                        }

                        var point = GetPoint(plan, cell, row - 1, column - 1);
                        if (point.HeadNo > 0)
                        {
                            targets.Add(CreateTarget(point, "EDGE"));
                        }
                    }
            }

            return targets;
        }

        private static IEnumerable<CellSlice> EnumerateCells(ST_REVIEW_PLAN plan)
        {
            if (plan.Points is IReviewCellPointSource cellSource)
            {
                for (var cellIndex = 0; cellIndex < cellSource.PatternCellCount; cellIndex++)
                {
                    var range = cellSource.GetCellRange(cellIndex);
                    if (range.PointCount <= 0)
                    {
                        continue;
                    }

                    yield return new(range.StartIndex, Math.Max(1, range.ColumnCount), Math.Max(1, range.RowCount));
                }

                yield break;
            }

            foreach (var cellPoints in plan.Points.Where(point => point.CellNo > 0).GroupBy(point => point.CellNo).OrderBy(group => group.Key).Select(group => group.OrderBy(point => point.ShotNo).ToArray()))
            {
                if (cellPoints.Length == 0)
                {
                    continue;
                }

                var first = cellPoints[0];
                var columns = Math.Max(1, first.PixelCountX);
                var rows = Math.Max(1, Math.Min(first.PixelCountY, cellPoints.Length / columns));
                var usableCount = Math.Min(cellPoints.Length, rows * columns);
                if (usableCount <= 0)
                {
                    continue;
                }

                // This overload is only used by materialized non-Recipe plans;
                // their per-cell points are already ordered by ShotNo.
                yield return new CellSlice(0, columns, rows, cellPoints[..usableCount]);
            }
        }

        private static ST_REVIEW_RULE_PLAN BuildFine(ST_REVIEW_PLAN plan, ST_REVIEW_RULE_CONFIGURATION configuration)
        {
            var selected = new List<ST_REVIEW_RULE_TARGET>();
            foreach (var cell in EnumerateFineCells(plan))
            {
                var (cellNo, y, getRow) = cell;
                var rows = Enumerable.Range(0, y.Length).OrderBy(row => y[row]).ToArray();
                var count = Math.Clamp(configuration.FineLineCount, 1, 7);
                var clean = new bool?[rows.Length];
                var hasAssignedPoint = false;
                bool IsClean(int index)
                {
                    if (clean[index] is bool cached) return cached;
                    var hasMask = false;
                    var hasTarget = false;
                    foreach (var point in getRow(rows[index]))
                    {
                        hasAssignedPoint |= point.HeadNo > 0;
                        hasMask |= point.ExclusionReason.StartsWith("MASKING", StringComparison.OrdinalIgnoreCase);
                        hasTarget |= IsExecutablePoint(point);
                    }
                    var eligible = !hasMask && hasTarget && double.IsFinite(y[rows[index]]);
                    clean[index] = eligible;
                    return eligible;
                }

                var indices = Enumerable.Range(0, rows.Length);
                var available = indices.Where(IsClean).Take(count).ToArray();
                if (available.Length < count)
                {
                    if (!hasAssignedPoint) continue;
                    return new(configuration, [])
                    {
                        ValidationMessage = $"CELL {cellNo:00}: FINE {count}줄 검사에 사용할 수 있는 마스킹 없는 줄이 {available.Length}개뿐입니다."
                    };
                }

                var chosen = new int[count];
                IEnumerable<int> Nearest(int start, int end, double targetY) => Enumerable.Range(start, end - start + 1)
                    .OrderBy(index => CoordinateKey(Math.Abs(y[rows[index]] - targetY)));
                int Closest(int start, int end, double targetY)
                {
                    var original = y[rows[Nearest(0, rows.Length - 1, targetY).First()]];
                    return Nearest(start, end, original).First(IsClean);
                }
                void SelectInterior(int left, int right)
                {
                    if (right - left < 2) return;
                    // Choose the middle slot first, leaving enough distinct clean rows on both sides.
                    var slot = (left + right) / 2;
                    var lower = Enumerable.Range(chosen[left] + 1, chosen[right] - chosen[left] - 1)
                        .Where(IsClean).Skip(slot - left - 1).First();
                    var upper = Enumerable.Range(chosen[left] + 1, chosen[right] - chosen[left] - 1).Reverse()
                        .Where(IsClean).Skip(right - slot - 1).First();
                    var targetY = y[rows[0]] + (y[rows[^1]] - y[rows[0]]) * slot / (count - 1);
                    chosen[slot] = Closest(lower, upper, targetY);
                    SelectInterior(left, slot);
                    SelectInterior(slot, right);
                }

                if (count == 1)
                    chosen[0] = Closest(0, rows.Length - 1, (y[rows[0]] + y[rows[^1]]) / 2);
                else
                {
                    chosen[0] = available[0];
                    chosen[^1] = indices.Reverse().First(IsClean);
                    SelectInterior(0, count - 1);
                }

                for (var line = 0; line < chosen.Length; line++)
                    foreach (var point in getRow(rows[chosen[line]]))
                    {
                        if (point.HeadNo > 0 && double.IsFinite(point.DesignX) && double.IsFinite(point.DesignY))
                            selected.Add(CreateTarget(point, $"CELL {point.CellNo:00} LINE {line + 1}"));
                    }
            }

            return new(configuration, selected);
        }

        private static IEnumerable<(int CellNo, double[] Y, Func<int, IEnumerable<ST_REVIEW_PLAN_POINT>> GetRow)> EnumerateFineCells(ST_REVIEW_PLAN plan)
        {
            if (plan.Points is IReviewCellPointSource)
            {
                foreach (var cell in EnumerateCells(plan))
                {
                    var y = Enumerable.Range(0, cell.Rows).Select(row =>
                        (GetPoint(plan, cell, row, 0).DesignY + GetPoint(plan, cell, row, cell.Columns - 1).DesignY) / 2).ToArray();
                    yield return (GetPoint(plan, cell, 0, 0).CellNo, y,
                        row => Enumerable.Range(0, cell.Columns).Select(column => GetPoint(plan, cell, row, column)));
                }
                yield break;
            }

            // AUTO's materialized plan can omit unassigned columns. Keep the original matrix row IDs.
            foreach (var cell in plan.Points.Where(point => point.CellNo > 0).GroupBy(point => point.CellNo).OrderBy(cell => cell.Key))
            {
                var rows = cell.GroupBy(point => (point.ShotNo - 1) / Math.Max(1, point.PixelCountX))
                    .OrderBy(row => row.Key).Select(row => row.OrderBy(point => point.ShotNo).ToArray()).ToArray();
                yield return (cell.Key, rows.Select(row => row.Average(point => point.DesignY)).ToArray(), row => rows[row]);
            }
        }

        private static double DistanceToRange(double value, double minimum, double maximum)
        {
            if (value < minimum)
            {
                return minimum - value;
            }

            return value > maximum ? value - maximum : 0.0;
        }

        private static ST_REVIEW_PLAN_POINT GetPoint(ST_REVIEW_PLAN plan, CellSlice cell, int row, int column) => cell.Points is null ? plan.Points[cell.Start + (row * cell.Columns) + column] : cell.Points[(row * cell.Columns) + column];
        private static IReadOnlyList<IGrouping<double, ST_REVIEW_PLAN_POINT>> FineCellRows(IReadOnlyList<IGrouping<double, ST_REVIEW_PLAN_POINT>> rows, int requestedCount, double minimumY, double maximumY)
        {
            var count = Math.Clamp(requestedCount, 1, Math.Min(7, rows.Count));
            var centerY = minimumY + ((maximumY - minimumY) / 2.0);
            var targets = count == 1 ? [centerY] : Enumerable.Range(0, count).Select(index => minimumY + ((maximumY - minimumY) * index / (count - 1.0))).ToArray();
            if ((count & 1) == 1)
            {
                targets[count / 2] = centerY;
            }

            return targets.Select(target => rows.OrderBy(row => Math.Abs(row.Key - target)).ThenBy(row => row.Key).First()).DistinctBy(row => row.Key).OrderBy(row => row.Key).ToArray();
        }

        private static ST_REVIEW_RULE_TARGET CreateTarget(ST_REVIEW_PLAN_POINT point, string role)
        {
            var columns = Math.Max(1, point.PixelCountX);
            var index = Math.Max(0, point.ShotNo - 1);
            return new(point.ShotKey, point.HeadNo, point.CellNo, (index / columns) + 1, (index % columns) + 1, role);
        }

        private static ST_REVIEW_PLAN_POINT? TryGetPoint(ST_REVIEW_PLAN plan, string key)
        {
            var separator = key.IndexOf("_SHOT", StringComparison.Ordinal);
            if (separator <= 4 || plan.CellCount <= 0 || !int.TryParse(key.AsSpan(4, separator - 4), out var cell) || !int.TryParse(key.AsSpan(separator + 5), out var shot))
                return null;
            return cell >= 1 && cell <= plan.CellCount && shot >= 1 ? plan.FindPoint(cell, shot) : null;
        }

        private static double CoordinateKey(double value) => Math.Round(value, 6);
        private readonly record struct CellSlice(int Start, int Columns, int Rows, IReadOnlyList<ST_REVIEW_PLAN_POINT>? Points = null);
#region 검사점 선택
        public static IReadOnlyCollection<string> SelectEdgeShotKeys(ST_REVIEW_PLAN plan)
        {
            string SelectShotKey(global::Drilling.Common.Review.ST_REVIEW_PLAN_POINT point)
            {
                return point.ShotKey;
            }

            return plan.Points.Where(IsCellEdgeShot).Select(SelectShotKey).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public static IReadOnlyCollection<string> SelectCenterShotKeys(ST_REVIEW_PLAN plan)
        {
            string SelectShotKey(global::Drilling.Common.Review.ST_REVIEW_PLAN_POINT point)
            {
                return point.ShotKey;
            }

            return plan.Points.Where(IsCellCenterShot).Select(SelectShotKey).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static bool IsCellEdgeShot(ST_REVIEW_PLAN_POINT point)
        {
            var columnCount = Math.Max(1, point.PixelCountX);
            var rowCount = Math.Max(1, point.PixelCountY);
            var zeroBasedShotNo = Math.Max(0, point.ShotNo - 1);
            var column = zeroBasedShotNo % columnCount;
            var row = zeroBasedShotNo / columnCount;
            return column == 0 || column == columnCount - 1 || row == 0 || row == rowCount - 1;
        }

        private static bool IsCellCenterShot(ST_REVIEW_PLAN_POINT point)
        {
            return !IsCellEdgeShot(point);
        }
#endregion
    }

    public enum EN_REVIEW_CORRECTION_RULE
    {
        Simple,
        Rough,
        Fine,
        Edge
    }

    public enum EN_REVIEW_CORRECTION_SCOPE
    {
        Head,
        HeadCell
    }

    public enum EN_REVIEW_REFERENCE_LINE
    {
        First,
        Center,
        Last
    }

    public sealed record ST_REVIEW_RULE_CONFIGURATION(
        EN_REVIEW_CORRECTION_RULE Rule, 
        EN_REVIEW_CORRECTION_SCOPE Scope, 
        int BeamNo, 
        string ReferenceShotKey, 
        EN_REVIEW_REFERENCE_LINE RoughReference, 
        int FineLineCount
    )
    {
        public bool IsZeroLineFollowUp { get; init; }
    }
    public sealed record ST_REVIEW_RULE_TARGET(string ShotKey, int HeadNo, int CellNo, int RowNo, int ColumnNo, string Role);
    public sealed record ST_REVIEW_RULE_PLAN(ST_REVIEW_RULE_CONFIGURATION Configuration, IReadOnlyList<ST_REVIEW_RULE_TARGET> Targets)
    {
        public IReadOnlyCollection<string> ShotKeys { get; } = Targets.Select(target => target.ShotKey).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        public string ValidationMessage { get; init; } = "";
    }
}
