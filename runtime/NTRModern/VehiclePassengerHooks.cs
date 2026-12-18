namespace NTRModern;

/// <summary>Runtime entry points used by the recompilation patch for vehicle passengers.</summary>
public static class VehiclePassengerHooks
{
    // Saved and requested occupant assignments are compared by the zero-based vehicle slot.
    public static bool Enabled { get; set; }

    internal const uint FirstArmor = 0x021A5F30 + 4 * 0xB0;
    public static Func<uint, uint>? ResolveArmorAddress { get; set; }

    internal static uint TranslateArmorAddress(uint address)
    {
        if (!Enabled || address is not (FirstArmor or FirstArmor + 0xB0 or FirstArmor + 0x160))
            return address;
        return ResolveArmorAddress?.Invoke(address) ?? address;
    }

    public static bool CanShareNumberedVehicle(int slot) =>
        Enabled && slot is >= 0 and < 12 && slot is not (0 or 2 or 8);
}
