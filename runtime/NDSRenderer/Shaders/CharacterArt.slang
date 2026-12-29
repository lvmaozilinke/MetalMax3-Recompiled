// Included after Common.slang. The per-frame map indexes 8-byte physical VRAM blocks.
[[vk::binding(7, 0)]]
StructuredBuffer<uint> characterAtlas;
static const uint ArtMapWords = 0xA4000 / 8;

uint CharacterTail()
{
    return frame[MarginPolygonsStartWord] + frame[MarginPolygonCountWord] * 55;
}

uint CharacterEntry(uint line, uint area, uint address)
{
    uint tail = CharacterTail();
    uint flags = frame[tail];
    if ((flags & 64) == 0 || (address & 7) != 0) return 0;
    uint table = tail + ((flags & 1) != 0 ? 2 + 768 * 144 / 4 : 1);
    address &= AreaMasks[area];
    for (uint bank = 0; bank < Banks; bank++)
    {
        uint start = BankStart(line, bank, area);
        if (start != NotMapped && address - start < BankSizes[bank])
            return frame[table + ((BankOffsets[bank] + address - start) >> 3)];
    }
    return 0;
}

uint CharacterSample(uint header, uint x, uint y, float2 fraction)
{
    uint scale = characterAtlas[header+3] & 255;
    uint2 uv = uint2(x,y) * scale + min(uint2(fraction * scale),uint2(scale-1,scale-1));
    return characterAtlas[header] + uv.y * characterAtlas[header+1] * scale + uv.x;
}

uint CharacterColor(uint rgba)
{
    return ((rgba >> 3) & 31) | (((rgba >> 11) & 31) << 5) | (((rgba >> 19) & 31) << 10);
}
