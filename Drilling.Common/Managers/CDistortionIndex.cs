namespace Drilling.Common.Managers;

/// <summary>
/// Gate → Rear is always Index 3, 2, 1. Slots, masks and DK key pairs keep their physical order.
/// A public index of zero is invalid. POS0 is reserved for the four AK cameras.
/// </summary>
public static class CDistortionIndex
{
    public static IReadOnlyList<int> GateToRear { get; } = Array.AsReadOnly(new[] { 3, 2, 1 });

    public static int Slot(int index) => 3 - Checked(index);
    public static int FromSlot(int slot) => GateToRear[slot];
    public static int Bit(int index) => 1 << Slot(index);
    public static int FirstKey(int index) => 2 * Slot(index) + 1;

    // The Stage PLC addresses are physical slots. A missing middle row never shifts the others.
    public static int ResultPosition(int index) => Slot(index) + 1;
    public static int FromResultPosition(int position) => FromSlot(position - 1);
    public static int EnableAddress(int index) => 0x80C2 + 2 * Slot(index);
    public static int PositionAddress(int index) => 0x80C8 + 2 * Slot(index);

    private static int Checked(int index) => index is >= 1 and <= 3
        ? index : throw new ArgumentOutOfRangeException(nameof(index));
    public static string EnableId(int index) => $"PROCESS_DISTORTION_INDEX_{Checked(index)}";
    public static string PositionId(int index) => $"{EnableId(index)}_POSITION";
    public static string UseKey(int index) => $"RUNOPTION_DISTORTION_GROUP{Checked(index)}_USE";
    public static string MotorKey(int index) => $"DK{Checked(index)}_STAGE_Y_POSITION";
    public static string PairKey(int index) => $"DISTORTION_PAIR{Checked(index)}_Y";
}
