using Drilling.Common.Recipe;

namespace Drilling.UI.Menu.Menus;

// 선택 색과 무관한 미리보기 집계만 보관한다. 가공 명령의 좌표/검증에는 사용하지 않는다.
internal static class CHeadAssignmentCache
{
    internal readonly record struct Scope(double Width, double Height, double ReferenceX,
        (double X, double Y)? Shift, int Enabled);
    internal sealed record Counts(long Total, long Unassigned, IReadOnlyDictionary<int, long> ByHead, string? Error = null);
    private sealed record Entry(Scope Scope, ST_CELL_PATTERN_DEFINITION Definition,
        (double Start, double End, double Center)[] Fields, long[] Previous, Counts Counts);

    // WPF 스레드별로 CELL당 한 건. SHOT 배열과 화면 객체는 보유하지 않는다.
    [ThreadStatic] private static Dictionary<int, Entry>? _last;

    internal static Counts GetCounts(Scope scope, (double Start, double End, double Center)[] fields,
        ST_CELL_PATTERN_DEFINITION definition, IReadOnlyDictionary<int, long> assigned)
    {
        var cache = _last ??= new();
        int cell = definition.CellNo;
        // 경계의 동률 판정은 앞선 CELL의 배정 수에 의존한다. 부분 표시와 순서 변경도 반영한다.
        var previous = new long[fields.Length + 1];
        foreach (var pair in assigned) previous[pair.Key] = pair.Value;
        if (cache.TryGetValue(cell, out var entry) && entry.Scope == scope && entry.Definition == definition
            && entry.Fields.AsSpan().SequenceEqual(fields) && entry.Previous.AsSpan().SequenceEqual(previous))
            return entry.Counts;

        var layout = CCellPatternCalculator.Calculate(definition);
        var counts = assigned.Keys.ToDictionary(head => head, _ => 0L);
        if (!layout.IsValid) return new(0, 0, counts, layout.ValidationMessage);
        double radius = layout.BeamHalfSpanMillimeters + definition.PixelSizeMillimeters / 2.0;
        if (!double.IsFinite(radius) || radius < 0)
            return new(0, 0, counts, $"Cell{cell} preview radius must be a finite value greater than or equal to 0. Current value: {radius}");

        const double tolerance = 0.000001;
        var shift = scope.Shift.GetValueOrDefault();
        var totals = (long[])previous.Clone();
        long unassigned = 0;
        foreach (var point in layout.ShotCenters)
        {
            double x = point.DesignX + shift.X;
            double y = point.DesignY - shift.Y;
            bool inside = scope.Shift.HasValue
                ? x >= -tolerance && x <= scope.Width + tolerance && y >= -tolerance && y <= scope.Height + tolerance
                : x - radius >= 0 && x + radius <= scope.Width && y - radius >= 0 && y + radius <= scope.Height;
            if (!inside) continue;
            int head = FindHead(x + scope.ReferenceX, fields, totals);
            if (head == 0 || (scope.Enabled & (1 << head)) == 0) { unassigned++; continue; }
            totals[head]++;
        }

        foreach (int head in assigned.Keys) counts[head] = totals[head] - previous[head];
        var result = new Counts(layout.ShotCenters.Count, unassigned, counts);
        if (cache.Count >= 256 && !cache.ContainsKey(cell)) cache.Clear();
        cache[cell] = new(scope, definition, fields, previous, result);
        return result;
    }

    private static int FindHead(double x, (double Start, double End, double Center)[] fields, long[] totals)
    {
        int best = 0;
        double nearest = 0;
        // 거리 → 배정 수 → 번호 순. 미사용 헤드도 후보로 비교한 후 미배정 처리한다.
        for (int i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            if (x < field.Start || x > field.End) continue;
            double distance = Math.Abs(x - field.Center);
            int order = distance.CompareTo(nearest);
            if (best == 0 || order < 0 || (order == 0 && totals[i + 1] < totals[best]))
            {
                best = i + 1;
                nearest = distance;
            }
        }
        return best;
    }
}
