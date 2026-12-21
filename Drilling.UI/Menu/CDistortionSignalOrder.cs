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
        foreach (var index in CDistortionIndex.GateToRear)
        {
            var rank = CDistortionIndex.Slot(index) + 1; // Count and AK (POS0) precede the DK rows.
            ranks[CDistortionIndex.EnableId(index)] = rank;
            ranks[CDistortionIndex.PositionId(index)] = CDistortionIndex.GateToRear.Count + rank;
            foreach (var camera in new[] { 2, 4 })
            foreach (var axis in new[] { "X", "Y" })
                ranks[$"DISTORTION_POS{CDistortionIndex.ResultPosition(index)}_CAM{camera}{axis}"] = rank;
        }
        return ranks;
    }
}
