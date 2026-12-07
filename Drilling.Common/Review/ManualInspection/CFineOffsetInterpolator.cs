namespace Drilling.Common.Review.ManualInspection;

/// <summary>Fine 보간에 필요한 좌표와 이미 변환된 보정 편차입니다. 편차 단위는 호출자가 유지합니다.</summary>
public readonly record struct ST_FINE_INTERPOLATION_POINT<T>(
    T Value, int CellNo, double DesignX, double DesignY, double ErrorX, double ErrorY)
{
    public int? MatrixColumn { get; init; }
}

/// <summary>Fine 보간 결과입니다. 입력 편차와 같은 단위를 사용합니다.</summary>
public readonly record struct ST_FINE_INTERPOLATION_RESULT<T>(T Value, double X, double Y);

/// <summary>
/// 같은 Cell/X열의 측정점을 Y방향으로 Lagrange 보간합니다.
/// 장비 좌표 변환은 호출 전에 끝내며, Fine 자동 보정과 수동 결과 재계산이 같은 수학을 공유합니다.
/// </summary>
public static class CFineOffsetInterpolator
{
    public static IReadOnlyList<ST_FINE_INTERPOLATION_RESULT<T>> Calculate<T>(
        IReadOnlyList<ST_FINE_INTERPOLATION_POINT<T>> targets,
        IReadOnlyList<ST_FINE_INTERPOLATION_POINT<T>> measurements)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(measurements);
        if (measurements.Count == 0)
            throw new InvalidOperationException("검사 결과가 없습니다.");
        if (measurements.Concat(targets).Any(point => !double.IsFinite(point.DesignX) || !double.IsFinite(point.DesignY))
            || measurements.Any(point => !double.IsFinite(point.ErrorX) || !double.IsFinite(point.ErrorY)))
            throw new InvalidOperationException("Shot 좌표 또는 검사 결과가 올바르지 않습니다.");

        var columns = measurements
            .GroupBy(ColumnKey)
            .ToDictionary(group => group.Key, group => group.OrderBy(point => point.DesignY).ToArray());
        var result = new List<ST_FINE_INTERPOLATION_RESULT<T>>();
        foreach (var column in targets.GroupBy(ColumnKey))
        {
            // Masking/CHESS로 측정 기준점이 없는 열은 기존 보정값을 유지한다.
            if (!columns.TryGetValue(column.Key, out var anchors))
                continue;
            if (anchors.Select(point => Math.Round(point.DesignY, 6)).Distinct().Count() != anchors.Length)
                throw new InvalidOperationException($"Cell{column.Key.Cell:00}의 같은 열/Y에 중복 검사 결과가 있습니다.");

            var xs = anchors.Select(point => point.ErrorX).ToArray();
            var ys = anchors.Select(point => point.ErrorY).ToArray();
            foreach (var target in column)
            {
                var x = Interpolate(anchors, xs, target.DesignY);
                var y = Interpolate(anchors, ys, target.DesignY);
                if (!double.IsFinite(x) || !double.IsFinite(y))
                    throw new InvalidOperationException("FINE 보간 결과가 올바르지 않습니다.");
                result.Add(new(target.Value, x, y));
            }
        }

        if (result.Count == 0)
            throw new InvalidOperationException("적용할 Shot이 없습니다.");
        return result;
    }

    private static (int Cell, int? MatrixColumn, double X) ColumnKey<T>(ST_FINE_INTERPOLATION_POINT<T> point)
        => (point.CellNo, point.MatrixColumn, point.MatrixColumn.HasValue ? 0 : Math.Round(point.DesignX, 6));

    private static double Interpolate<T>(ST_FINE_INTERPOLATION_POINT<T>[] anchors, double[] values, double y)
    {
        if (y <= anchors[0].DesignY)
            return values[0];
        if (y >= anchors[^1].DesignY)
            return values[^1];
        var origin = anchors[0].DesignY;
        var range = anchors[^1].DesignY - origin;
        var at = (y - origin) / range;
        var sum = 0.0;
        // Fine은 최대 7개 기준점이다. Y를 정규화하고 저장 직전까지 정밀도를 유지한다.
        for (var i = 0; i < anchors.Length; i++)
        {
            if (Math.Abs(y - anchors[i].DesignY) < 1e-9)
                return values[i];
            var node = (anchors[i].DesignY - origin) / range;
            var basis = 1.0;
            for (var j = 0; j < anchors.Length; j++)
            {
                if (i == j)
                    continue;
                var other = (anchors[j].DesignY - origin) / range;
                basis *= (at - other) / (node - other);
            }
            sum += basis * values[i];
        }
        return sum;
    }
}
