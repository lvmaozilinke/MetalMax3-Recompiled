namespace NTRModern;

/// <summary>Runtime entry points used by the recompilation patch for vehicle passengers.</summary>
public static class VehiclePassengerHooks
{
    // Saved and requested occupant assignments are compared by the zero-based vehicle slot.
    public static bool Enabled { get; set; }

    public static bool CanShareNumberedVehicle(int slot) =>
        Enabled && slot is >= 0 and < 12 && slot is not (0 or 2 or 8);
}
