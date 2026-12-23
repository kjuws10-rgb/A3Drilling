namespace Drilling.Common.Managers;

/// <summary>
/// Stored geometry slots and mask bits run Gate → Rear (3, 2, 1).
/// PLC conditions, result POS and DK pairs use fixed 1, 2, 3 slots, even for a partial selection.
/// A public index of zero is invalid. POS0 is reserved for the four AK cameras.
/// </summary>
public static class CDistortionIndex
{
    public static IReadOnlyList<int> GateToRear { get; } = Array.AsReadOnly(new[] { 3, 2, 1 });

    public static int Slot(int index) => 3 - Checked(index);
    public static int FromSlot(int slot) => GateToRear[slot];
    public static int Bit(int index) => 1 << Slot(index);
    public static int FirstKey(int index) => 2 * Checked(index) - 1;
    public static string PairLabel(int index)
    {
        var first = FirstKey(index);
        return $"Index {index} (DK{first}/DK{first + 1})";
    }

    public static int FromKey(int number) => number is >= 1 and <= 6
        ? (number + 1) / 2 : throw new ArgumentOutOfRangeException(nameof(number));
    public static int ResultPosition(int index) => Checked(index);
    public static int FromResultPosition(int position) => Checked(position);

    // POS1 must always receive Index 1 / DK1,2, irrespective of the saved mask bit order.
    public static IReadOnlyList<int> MeasurementOrder { get; } = Array.AsReadOnly(new[] { 1, 2, 3 });
    public static int TransferSlot(int index) => Checked(index) - 1;
    public static int EnableAddress(int index) => 0x80C2 + 2 * TransferSlot(index);
    public static int PositionAddress(int index) => 0x80C8 + 2 * TransferSlot(index);

    private static int Checked(int index) => index is >= 1 and <= 3
        ? index : throw new ArgumentOutOfRangeException(nameof(index));
    public static string EnableId(int index) => $"PROCESS_DISTORTION_INDEX_{Checked(index)}";
    public static string PositionId(int index) => $"{EnableId(index)}_POSITION";
    public static string UseKey(int index) => $"RUNOPTION_DISTORTION_GROUP{Checked(index)}_USE";
    public static string MotorKey(int index) => $"DK{Checked(index)}_STAGE_Y_POSITION";
    public static string PairKey(int index) => $"DISTORTION_PAIR{Checked(index)}_Y";
}
