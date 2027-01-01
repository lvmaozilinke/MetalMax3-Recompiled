namespace MetalMax3.Experimental;

internal static partial class BattleCommandBar
{
    private static DogMenu? dogMenu;

    private static string RideRow(int id)
    {
        string title = ReadName(0x021A1B8Cu + (uint)id * 0x256, 8);
        if (string.IsNullOrWhiteSpace(title)) title = $"{id + 1:00}";
        int icon = id switch { < 8 => id, < 12 => id + 3, _ => 3 };
        return $"{title}\tride_vehicle_{icon}";
    }

    private sealed class DogMenu
    {
        // 原版队伍仅有一个动物槽。保留单独的选狗页，避免打开菜单即下车。
        private readonly string name = ReadName(Character(3), 6);
        public VehicleBattleTargets.Seat[]? Vehicles;
        public int Index;

        public string Text()
        {
            string dog = string.IsNullOrWhiteSpace(name) ? "波奇" : name;
            if (Vehicles == null) return dog;
            if (Vehicles.Length == 0) return "没有可乘坐的战车";
            return string.Join("\n", Vehicles.Select(seat => RideRow(seat.Id)));
        }
    }

    private static void HandleDogMenu(int pressed, int directions)
    {
        if (dogMenu is not { } menu || !VehiclePassengerCombat.CanCommandDog)
        {
            dogMenu = null;
            other = -1;
            return;
        }
        if ((pressed & 2) != 0)
        {
            if (menu.Vehicles == null) dogMenu = null;
            else { menu.Vehicles = null; menu.Index = 0; }
            return;
        }
        if ((pressed & 1) == 0)
        {
            if (menu.Vehicles is { Length: > 0 } seats)
                menu.Index = (menu.Index + Direction(directions, 64, 128) + seats.Length) % seats.Length;
            return;
        }
        if (menu.Vehicles == null && VehiclePassengerCombat.DogVehicle() < 0)
        {
            menu.Vehicles = VehiclePassengerCombat.BoardingOptions();
            return;
        }
        if (menu.Vehicles is { Length: 0 }) { menu.Vehicles = null; return; }
        int destination = menu.Vehicles == null ? VehicleBattleTargets.OnFoot : menu.Vehicles[menu.Index].Id;
        if (!VehiclePassengerCombat.TrySetDogVehicle(destination))
        {
            menu.Vehicles = null;
            menu.Index = 0;
            return;
        }
        dogMenu = null;
        other = -1;
    }
}
