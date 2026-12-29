using System.Runtime.InteropServices;
using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace NDSRenderer;

// The original indexed image remains in VRAM. Match its contents, never a fixed
// address: the DS reuses both texture slots and BG tiles between scenes.
public sealed class CharacterArt
{
    public record Surface(byte[] Indexed, byte[] Rgba, int Width, int Height, int Scale, int RowBytes, bool Tiled);
    private record Match(int Offset, byte[] Indexed, uint Header, int Step, int Rows);
    private readonly Dictionary<ulong,List<Match>> signatures = new();
    internal readonly uint[] Words;
    internal const int MapSize = 0xA4000 / 8;

    public CharacterArt(IReadOnlyList<Surface> surfaces)
    {
        int start = 1 + 4*surfaces.Count;
        Words = new uint[start + surfaces.Sum(s => s.Rgba.Length/4)];
        int header = 1;
        foreach (var s in surfaces)
        {
            if (s.Rgba.Length != checked(s.Width*s.Height*s.Scale*s.Scale*4) ||
                s.Indexed.Length < 8 || s.Indexed.Length%8 != 0) throw new InvalidDataException("Character surface");
            Words[header] = (uint)start;
            Words[header+1] = (uint)s.Width;
            Words[header+2] = (uint)s.Height;
            Words[header+3] = (uint)s.Scale | (s.Tiled ? 256u : 0u) | ((uint)s.RowBytes << 16);
            MemoryMarshal.Cast<byte,uint>(s.Rgba).CopyTo(Words.AsSpan(start));
            start += s.Rgba.Length/4;
            var data = MemoryMarshal.Cast<byte,ulong>(s.Indexed);
            int at = 0;
            for (int i=0;i<data.Length;i++)
            {
                if (data[i]==0) continue;
                at=i;
                if (!s.Tiled && i==s.RowBytes/8-1) break;
                if (s.Tiled && data[i] != (data[i]&255)*0x0101010101010101UL) break;
            }
            if (data[at]!=0)
            {
                if (!signatures.TryGetValue(data[at],out var list)) signatures[data[at]]=list=new();
                int step = s.Tiled ? 64 : s.RowBytes;
                list.Add(new(at,s.Indexed,(uint)header,step/8,s.Indexed.Length/step));
            }
            header+=4;
        }
    }

    internal bool Locate(ReadOnlySpan<byte> vram, Span<uint> map)
    {
        map.Clear();
        bool found=false;
        var blocks = MemoryMarshal.Cast<byte,ulong>(vram);
        for(int i=0;i<blocks.Length;i++)
        {
            if (blocks[i]==0 || !signatures.TryGetValue(blocks[i],out var candidates)) continue;
            foreach(var match in candidates)
            {
                int pos=i-match.Offset;
                if (pos<0 || pos*8+match.Indexed.Length>vram.Length ||
                    !vram.Slice(pos*8,match.Indexed.Length).SequenceEqual(match.Indexed)) continue;
                for(int row=0;row<match.Rows;row++)
                    map[pos+row*match.Step]=(match.Header<<8)|(uint)row;
                found=true;
                break;
            }
        }
        return found;
    }
}

public sealed unsafe partial class FrameRenderer
{
    public static volatile CharacterArt? Characters;
    private CharacterArt? _submittedArt, _nextArt, _uploadedArt;
    private readonly uint[] _artMap = new uint[CharacterArt.MapSize];
    private Buffer _artBuffer;
    private DeviceMemory _artMemory;

    private void ReleaseArt()
    {
        if (_artBuffer.Handle==0) return;
        _vulkan.Api.DestroyBuffer(_vulkan.Device,_artBuffer,null);
        _vulkan.Api.FreeMemory(_vulkan.Device,_artMemory,null);
        _artBuffer=default;
        _artMemory=default;
    }

    private void UploadArt(CharacterArt? art)
    {
        if (_artBuffer.Handle!=0 && ReferenceEquals(_uploadedArt,art)) return;
        if (_artBuffer.Handle!=0)
            VulkanDevice.Check(_vulkan.Api.DeviceWaitIdle(_vulkan.Device),"character art idle");
        int bytes=(art?.Words.Length ?? 1)*4;
        var buffer=CreateBuffer(bytes,BufferUsageFlags.StorageBufferBit,
            MemoryPropertyFlags.HostVisibleBit|MemoryPropertyFlags.HostCoherentBit,out var memory);
        void* mapped;
        VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device,memory,0,(ulong)bytes,0,&mapped),"character art upload");
        var target=new Span<uint>(mapped,bytes/4);
        if(art==null) target[0]=0;
        else art.Words.AsSpan().CopyTo(target);
        _vulkan.Api.UnmapMemory(_vulkan.Device,memory);
        ReleaseArt();
        _artBuffer=buffer;
        _artMemory=memory;
        BindStorageBuffer(5,buffer);
        _uploadedArt=art;
    }
}
