namespace MetalMax3.Experimental;

/// <summary>Maps independent party actions to the physical targets on the field.
/// The caller supplies current seating for each active party member, including the dog.
/// </summary>
internal static class VehicleBattleTargets
{
    public const int PartySize = 4;
    public const int OnFoot = -1;

    // The visible representative can change when the driver gets out. The vehicle
    // record number is the identity that survives that change.
    public readonly record struct Target(int VehicleNumber, int Representative);

    public readonly record struct Rider(bool Active, int VehicleNumber);

    public static int Collect(ReadOnlySpan<Rider> riders, Span<Target> targets)
    {
        int count = 0;
        for (int actor = 0; actor < riders.Length; actor++)
        {
            if (!riders[actor].Active) continue;
            var target = Resolve(riders, actor);
            if (target.Representative == actor) targets[count++] = target;
        }
        return count;
    }

    public static bool DrawRider(ReadOnlySpan<Rider> riders, int actor) =>
        riders[actor].Active && riders[actor].VehicleNumber == OnFoot;

    public static bool DrawVehicleForRider(ReadOnlySpan<Rider> riders, int actor) =>
        riders[actor].Active &&
        riders[actor].VehicleNumber != OnFoot &&
        Resolve(riders, actor).Representative == actor;

    // Armor belongs to the first allocated battle slot for the physical vehicle.
    // Keep the backing slot when its original driver dismounts.
    public static int ResolveVehicleBackingSlot(ReadOnlySpan<short> vehicleNumbers, int slot)
    {
        short vehicle = vehicleNumbers[slot];
        if (vehicle < 0) return slot;
        for (int candidate = 0; candidate < slot; candidate++)
        {
            if (vehicleNumbers[candidate] == vehicle) return candidate;
        }
        return slot;
    }

    public static Target Resolve(ReadOnlySpan<Rider> riders, int actor)
    {
        int vehicle = riders[actor].VehicleNumber;
        if (vehicle == OnFoot) return new(OnFoot, actor);

        for (int candidate = 0; candidate < actor; candidate++)
        {
            if (riders[candidate].Active && riders[candidate].VehicleNumber == vehicle)
                return new(vehicle, candidate);
        }
        return new(vehicle, actor);
    }
}
