using System.Globalization;
using Drilling.Common.Recipe;

namespace Drilling.File.Script;

internal static class CMofFieldDiagnostic
{
    public static string Describe(IReadOnlyList<ST_HEAD_SHOT_POINT> shots,
        IReadOnlyDictionary<string, string> parameters, int head, double halfWidth)
    {
        if (!double.IsFinite(halfWidth) || halfWidth <= 0) return "";
        var transform = CScannerAxisTransform.Read(parameters, head);
        var useGy = transform.XyFlip;
        ST_HEAD_SHOT_POINT? worst = null;
        double largest = 0;
        var count = 0;
        foreach (var shot in shots)
        {
            if (shot.HeadNo != head) continue;
            // Match the generated MoveRapid precision and the tracking check's allowance.
            var target = Math.Round(useGy ? shot.ScannerGy : shot.ScannerGx, 6, MidpointRounding.AwayFromZero);
            if (!double.IsFinite(target) || Math.Abs(target) <= halfWidth + 0.000001) continue;
            count++;
            if (Math.Abs(target) <= Math.Abs(largest)) continue;
            largest = target;
            worst = shot;
        }
        if (worst is null) return "";

        // Default and first beam are stored in recipe coordinates. The other contributions
        // are already in scanner axes, including any Review and Align scaling.
        double Transverse((double X, double Y) value) => useGy ? value.Y : value.X;
        var headDefault = Transverse(transform.Apply(worst.HeadDefaultOffsetX, -worst.HeadDefaultOffsetY));
        var firstBeam = Transverse(transform.Apply(worst.FirstBeamOffsetX, -worst.FirstBeamOffsetY));
        var recipe = useGy ? worst.RecipeOffsetY : worst.RecipeOffsetX;
        var review = useGy ? worst.ReviewOffsetY : worst.ReviewOffsetX;
        var align = useGy ? worst.AlignScannerOffsetY : worst.AlignScannerOffsetX;
        var shift = useGy ? worst.ShiftScannerOffsetY : worst.ShiftScannerOffsetX;
        var baseline = (useGy ? worst.ScannerGy - worst.FinalScannerOffsetY
                              : worst.ScannerGx - worst.FinalScannerOffsetX) - shift;
        var excessUm = (Math.Abs(largest) - halfWidth) * 1000;
        static string Signed(double mm) => mm.ToString("+0.######;-0.######;0", CultureInfo.InvariantCulture);
        return FormattableString.Invariant($"H{head:00} {(useGy ? "GY" : "GX")} 초과 {count}점 · 최대 {excessUm:0.###} µm · Cell {worst.CellNo} Shot {worst.CellShotNo} ({worst.GroupRow + 1}행 {worst.GroupColumn + 1}열)")
            + FormattableString.Invariant($" · 기본 {baseline:0.######} mm · 보정(mm) Recipe {Signed(recipe)}, Default {Signed(headDefault)}, First Beam {Signed(firstBeam)}, Review {Signed(review)}, Align {Signed(align)}, Shift {Signed(shift)} → 최종 {largest:0.######} mm");
    }
}
