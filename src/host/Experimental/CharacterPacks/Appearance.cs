using System.Text.Json;
using NDSRenderer;

namespace MetalMax3.Experimental.CharacterPacks;

// Resource indices are specific to ChineseMerged. Packs never specify file offsets.
internal static class Appearance
{
    private record Image(string p, string d, int scale=1, byte[]? hd=null);
    private record Pack(int version, Dictionary<string, Image> assets);
    private record Target(int File, int Entry, int Width, int Height, int Frames = 1, int Slot = -1);
    private static readonly Dictionary<string, Target> Targets = Catalog();

    private static Dictionary<string, Target> Catalog()
    {
        Dictionary<string, Target> result = new();
        int[] walks = [343,359,362,365,368,371,374,378,381,384,387,390,393,396];
        int[] widths = [20,22,20,20,20,24,20,18,24,20,20,26,24,26];
        int[] heights = [30,29,29,30,28,31,30,29,29,28,30,30,29,24];
        int[] portraits = [138,190,162,158,196,134,188,120,196,146,158,146,174,138];
        for (int i = 0; i < walks.Length; i++)
        {
            string id = (i < 7 ? i : i + 2).ToString("D2");
            result["PC"+id] = new(72, walks[i], widths[i], heights[i], 20);
            if (i < 13)
            {
                result["RPC"+id] = new(72,425+i,i is 5 or 11 or 12 ? 24 : 22,30,4);
                result["RPCF"+id] = new(72,438+i,i == 12 ? 24 : 22,25,4);
            }
            result["EYE"+id] = new(77,26,28,16,Slot: int.Parse(id));
            result["DIM"+id] = new(77,143,28,16,Slot: int.Parse(id));
            result["PIC"+id] = new(77, 253+i, portraits[i], 192);
            result["STATUS_"+id] = new(146, i < 7 ? 2*i : 2*i+2, 88, 80);
        }
        return result;
    }

    internal static byte[] Apply(byte[] rom, string data)
    {
        FrameRenderer.Characters = null;
        string dir = Path.Combine(data,"character_packs");
        if (!Directory.Exists(dir)) return rom;
        try
        {
            Dictionary<Target,(byte[] Pal,byte[] Pixels,Image Art)> changes = new();
            var surfaces = new List<CharacterArt.Surface>();
            long used=0;
            foreach (string path in Directory.EnumerateFiles(dir,"*.mmchar").Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (new FileInfo(path).Length > 128*1024*1024) throw new InvalidDataException("包过大");
                    var pack = JsonSerializer.Deserialize<Pack>(File.ReadAllBytes(path));
                    if (pack?.version != 1 || pack.assets is not { Count: > 0 and <= 96 }) throw new InvalidDataException("包格式错误");
                    var edits = pack.assets.Select(pair =>
                    {
                        var t = Targets[pair.Key];
                        var pal = Convert.FromBase64String(pair.Value.p);
                        var pixels = Convert.FromBase64String(pair.Value.d);
                        int colors = t.File == 72 || t.Entry == 143 ? 16 : t.Slot >= 0 ? 64 : 256;
                        if (pal.Length != colors*2 || pixels.Length != t.Width*t.Height*t.Frames
                            || (colors < 256 && pixels.Any(x => x >= colors))) throw new InvalidDataException(pair.Key);
                        var art=pair.Value;
                        if (art.scale is not (1 or 2 or 4 or 8) ||
                            (art.hd != null && art.hd.Length != pixels.Length*4*art.scale*art.scale) ||
                            (art.scale>1 && art.hd==null)) throw new InvalidDataException("高清尺寸错误 "+pair.Key);
                        return (t,pal,pixels,art);
                    }).ToArray();
                    long next=used;
                    foreach (var edit in edits)
                    {
                        if (changes.TryGetValue(edit.t,out var old)) next-=old.Art.hd?.Length??0;
                        next+=edit.art.hd?.Length??0;
                    }
                    if(next>120L*1024*1024) throw new InvalidDataException("高清外观合计超过 120 MiB");
                    used=next;
                    foreach (var edit in edits) changes[edit.t] = (edit.pal, edit.pixels,edit.art);
                    GameLogger.Info("MMCHAR", $"{Path.GetFileName(path)} {string.Join(",",pack.assets.Keys)}");
                }
                catch (Exception e) { GameLogger.Warn("MMCHAR",$"跳过 {path} {e.Message}"); }
            }
            if (changes.Count == 0) return rom;
            var packages = new List<(int Fat, int Start, byte[] Data)>();
            int total = rom.Length;
            foreach (var group in changes.GroupBy(x => x.Key.File))
            {
                int fat = BitConverter.ToInt32(rom,64+8)+8*group.Key;
                int start = BitConverter.ToInt32(rom,fat);
                int end = BitConverter.ToInt32(rom,fat+4);
                int table = BitConverter.ToUInt16(rom,start+2);
                using var pak = new MemoryStream();
                pak.Write(rom,start,end-start);
                using var writer = new BinaryWriter(pak);
                byte[] Read(int index)
                {
                    int entry = start+table+8*index;
                    return rom.AsSpan(start+BitConverter.ToInt32(rom,entry+4),BitConverter.ToInt32(rom,entry)).ToArray();
                }
                void Replace(int index,byte[] bytes)
                {
                    int pos = ((int)pak.Length+3)&~3;
                    pak.Position = table+8*index;
                    writer.Write(bytes.Length);
                    writer.Write(pos);
                    pak.Position = pos;
                    writer.Write(bytes);
                }
                // Each menu strip shares one palette and texture across all 16 slots.
                Dictionary<int,byte[]> strips = new();
                foreach (var (t,(pal,pixels,art)) in group)
                {
                    if (t.Slot >= 0)
                    {
                        if (!strips.TryGetValue(t.Entry,out var strip)) strips[t.Entry] = strip = Read(t.Entry);
                        for (int y=0;y<16;y++)
                            for (int x=0;x<28;x++)
                            {
                                int index = (t.Slot*17+y+1)*32+x;
                                byte v = pixels[y*28+x];
                                if (t.Entry == 26) strip[56+index] = v;
                                else
                                {
                                    int shift = (index%2)*4;
                                    ref byte pair = ref strip[56+index/2];
                                    pair = (byte)((pair & ~(15 << shift)) | (v << shift));
                                }
                            }
                        if (art.hd!=null)
                        {
                            int stride=t.Entry==26 ? 32 : 16;
                            var indexed=strip.AsSpan(56+(17*t.Slot+1)*stride,16*stride);
                            TagPadding(indexed,stride,t,t.Slot);
                            surfaces.Add(new(indexed.ToArray(),art.hd,28,16,art.scale,stride,false));
                        }
                    }
                    else if (t.File == 146)
                    {
                        // STATUS_02 is an uncompressed NCGR with the same 11x10 tile layout.
                        var tiles = Read(4);
                        var colors = Read(t.Entry+1);
                        pal.CopyTo(colors,40);
                        for (int y=0;y<80;y++)
                            for (int x=0;x<88;x++)
                                tiles[48+64*(y/8*11+x/8)+y%8*8+x%8] = pixels[y*88+x];
                        if(art.hd!=null) surfaces.Add(new(tiles[48..],art.hd,88,80,art.scale,64,true));
                        Replace(t.Entry,tiles);
                        Replace(t.Entry+1,colors);
                    }
                    else Replace(t.Entry,Texture(Read(t.Entry),t,pal,pixels,art,surfaces));
                }
                foreach (var (entry,strip) in strips) Replace(entry,strip);
                total = (total+511)&~511;
                packages.Add((fat,total,pak.ToArray()));
                total += (int)pak.Length;
            }
            byte[] copy = new byte[(total+511)&~511];
            rom.CopyTo(copy,0);
            foreach (var (fat,start,bytes) in packages)
            {
                bytes.CopyTo(copy,start);
                BitConverter.TryWriteBytes(copy.AsSpan(fat),start);
                BitConverter.TryWriteBytes(copy.AsSpan(fat+4),start+bytes.Length);
            }
            if(surfaces.Count>0)
            {
                FrameRenderer.Characters=new CharacterArt(surfaces);
                GameLogger.Info("MMCHAR",$"HD {surfaces.Count} frames, {used} bytes");
            }
            return copy;
        }
        catch (Exception e) { GameLogger.Warn("MMCHAR","恢复原版 "+e.Message); return rom; }
    }

    // Distinguish frames whose indexed fallback looks identical. Both TEX and
    // menu rows have at least two unused bytes beyond their visible width.
    private static void TagPadding(Span<byte> data,int stride,Target t,int frame)
    {
        int visible = t.File==72 || t.Entry==143 ? (t.Width+1)/2 : t.Width;
        if (stride-visible < 2) return;
        data[stride-1]=(byte)(t.Entry & 255);
        data[stride-2]=(byte)(0x80 | ((t.Entry >> 8) << 5) | frame);
    }

    private static byte[] Texture(byte[] source,Target t,byte[] pal,byte[] pixels,Image art,List<CharacterArt.Surface> surfaces)
    {
        int size = BitConverter.ToInt32(source,20), frame = 0;
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        for (int pos=0;pos<source.Length;)
        {
            int length = BitConverter.ToInt32(source,pos+12);
            var tag = source.AsSpan(pos+8,4);
            if (tag.SequenceEqual("TXPL"u8) || tag.SequenceEqual("TXIM"u8))
            {
                byte[] raw = pal;
                if (tag.SequenceEqual("TXIM"u8))
                {
                    raw = new byte[size];
                    for (int y=0;y<t.Height;y++)
                        for (int x=0;x<t.Width;x++)
                        {
                            byte index = pixels[(frame*t.Height+y)*t.Width+x];
                            int row = y*(size/t.Height);
                            if (t.File == 72) raw[row+x/2] |= (byte)(index << (4*(x%2)));
                            else raw[row+x] = index;
                        }
                    if(art.hd!=null)
                    {
                        TagPadding(raw,size/t.Height,t,frame);
                        int frameBytes=art.hd.Length/t.Frames;
                        surfaces.Add(new(raw,art.hd.AsSpan(frame*frameBytes,frameBytes).ToArray(),t.Width,t.Height,art.scale,size/t.Height,false));
                    }
                    frame++;
                }
                writer.Write("CHNK"u8);
                writer.Write(0); // uncompressed
                writer.Write(tag);
                writer.Write(raw.Length);
                writer.Write(raw);
            }
            else writer.Write(source,pos,16+length);
            pos += 16+length;
        }
        if (frame != t.Frames) throw new InvalidDataException("TXIM");
        return output.ToArray();
    }
}
