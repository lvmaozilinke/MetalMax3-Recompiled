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

    // Field menus keep the character rows and give each occupied vehicle one selectable entry.
    public static uint ReadMenuVehicle(uint address)
    {
        const uint assignments = 0x0219F804;
        byte vehicle = ARM9.Memory.Read8(address);
        uint member = address - assignments;
        if (member < 3 && CanShareNumberedVehicle(vehicle))
        {
            for (uint earlierMember = 0; earlierMember < member; earlierMember++)
            {
                if (ARM9.Memory.Peek<byte>(assignments + earlierMember) == vehicle)
                    return uint.MaxValue;
            }
        }
        return (uint)(sbyte)vehicle;
    }

    public static bool CanShareNumberedVehicle(int slot) =>
        Enabled && slot is >= 0 and < 12 && slot is not (0 or 2 or 8);
}
