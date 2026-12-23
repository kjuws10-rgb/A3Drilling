using Drilling.Common.Managers;

namespace Drilling.UI.Menu;

// Sort only the display rows. Actual MELSEC addresses and IDs always come from the map.
internal static class CDistortionSignalOrder
{
    private static readonly Dictionary<string, int> Ranks = BuildRanks();

    public static int Rank(string id) => Ranks.GetValueOrDefault(id);

    private static Dictionary<string, int> BuildRanks()
    {
        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        ranks[CDistortionMode.MapId] = -1; // W80BE precedes COUNT at W80C0.
        foreach (var index in CDistortionIndex.MeasurementOrder)
        {
            // COUNT, enables 1..3, absolute Stage Y targets 1..3. POS0 precedes the three DK rows.
            var rank = CDistortionIndex.TransferSlot(index) + 1;
            ranks[CDistortionIndex.EnableId(index)] = rank;
            ranks[CDistortionIndex.PositionId(index)] = CDistortionIndex.MeasurementOrder.Count + rank;
            var position = CDistortionIndex.ResultPosition(index);
            foreach (var camera in new[] { 2, 4 })
            foreach (var axis in new[] { "X", "Y" })
                ranks[$"DISTORTION_POS{position}_CAM{camera}{axis}"] = position;
        }
        return ranks;
    }
}
