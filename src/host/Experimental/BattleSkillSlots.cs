using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal readonly record struct BattleSkill(byte Id, byte Uses);

/// <summary>Reads and changes the nine native skill slots for a party character.</summary>
internal static class BattleSkillSlots
{
    private const uint Characters = 0x021A0BCCu;
    private const uint CharacterStride = 0x70u;
    private const uint SkillOffset = 0x3Au;
    private const byte LastNativeSkill = 0x4C;
    public const int Count = 9;

    public static uint Address(uint character)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(character, 9u);
        return Characters + character * CharacterStride + SkillOffset;
    }

    public static BattleSkill Get(uint character, int slot)
    {
        uint address = SlotAddress(character, slot);
        return new BattleSkill(Memory.Peek<byte>(address), Memory.Peek<byte>(address + 1));
    }

    public static void Set(uint character, int slot, BattleSkill skill)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(skill.Id, LastNativeSkill);
        Write(SlotAddress(character, slot), skill);
    }

    public static void Remove(uint character, int slot) => Set(character, slot, default);

    public static void Replace(uint character, ReadOnlySpan<BattleSkill> skills)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(skills.Length, Count);
        foreach (BattleSkill skill in skills)
            ArgumentOutOfRangeException.ThrowIfGreaterThan(skill.Id, LastNativeSkill);
        uint address = Address(character);
        for (int i = 0; i < Count; i++)
            Write(address + 2u * (uint)i, i < skills.Length ? skills[i] : default);
    }

    public static byte[] Capture(uint character)
    {
        uint address = Address(character);
        var snapshot = new byte[Count * 2];
        for (int i = 0; i < snapshot.Length; i++)
            snapshot[i] = Memory.Peek<byte>(address + (uint)i);
        return snapshot;
    }

    public static void Restore(uint character, ReadOnlySpan<byte> snapshot)
    {
        if (snapshot.Length != Count * 2) throw new ArgumentException("Invalid skill slot snapshot length.", nameof(snapshot));
        uint address = Address(character);
        for (int i = 0; i < snapshot.Length; i++)
            Memory.Poke<byte>(address + (uint)i) = snapshot[i];
    }

    private static uint SlotAddress(uint character, int slot)
    {
        if ((uint)slot >= Count) throw new ArgumentOutOfRangeException(nameof(slot));
        return Address(character) + 2u * (uint)slot;
    }

    private static void Write(uint address, BattleSkill skill)
    {
        Memory.Poke<byte>(address) = skill.Id;
        Memory.Poke<byte>(address + 1) = skill.Id == 0 ? (byte)0 : skill.Uses;
    }
}
