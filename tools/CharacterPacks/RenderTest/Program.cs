using NDSRenderer;
using NTRModern;
using System.Reflection;
using var renderer=new FrameRenderer();
renderer.SetScale3D(2);
var v=new VideoFrame();
var bg = new byte[88*80];new Random(1).NextBytes(bg);
bg.CopyTo(v.Copies,0);
for(int j=0;j<1024;j++)v.Copies[0x8000+2*j]=111;
for(int i=0;i<110;i++)v.Copies[0x8000+2*(i%11+i/11*32)]=(byte)i;
var tex=new byte[16*30];Array.Fill(tex,(byte)17);
tex.CopyTo(v.Copies,0x20000);
byte[] Pixels(int w,int h,int ch){
 var data=new byte[w*h*4];
 for(int i=0;i<w*h;i++){data[i*4+ch]=(byte)(i%2==0?255:130);data[i*4+3]=255;}
 return data;
}
for(int i=0;i<192;i++){
 v.Lines[i*70]=0x10308;v.Lines[i*70+2]=0x10810000;
 v.Lines[i*70+66]=0x8381;v.Lines[i*70+67]=0x83;v.Lines[i*70+69]=0x820f;
}
GeometryEngine.Vertex V(int x,int y)=>new(0,0,0,4096,31,31,31,(short)(x*16),(short)(y*16),true,200+2*x,20+2*y);
var regs=new byte[144];regs[0x24]=255;regs[0x25]=127;
var ri=new VideoFrame.RenderingInput([V(0,0),V(20,0),V(20,30),V(0,30)],
 [new(0x201F00C0,0x2C000000u|(2u<<20)|(2u<<23),0,[0,1,2,3],true,[100,100,100,100],[4096,4096,4096,4096])],[],[],0,1,regs);
typeof(VideoFrame).GetProperty("Rendering",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(v,ri);
v.Copies[0x80002]=0xE0;v.Copies[0x80003]=3;
Screenshot Draw()
{
    renderer.Submit(v,ScreenSizing.Even,new FrameMargins());
    renderer.Render(512,768);
    return renderer.TakeScreenshot() ?? throw new Exception("No Vulkan readback");
}
FrameRenderer.Characters=null;
var original=Draw();
foreach(int scale in new[]{2,4,8})
{
    FrameRenderer.Characters=new CharacterArt([
        new(bg,Pixels(88*scale,80*scale,0),88,80,scale,64,true),
        new(tex,Pixels(20*scale,30*scale,1),20,30,scale,16,false)]);
    var shot=Draw();
    for(int y=0;y<384;y++)
    for(int x=0;x<512;x++)
    {
        int i=4*(y*512+x);
        if((shot.Pixels[i]>0)!=(x<176 && y<160)) throw new Exception($"BG moved at {x},{y}");
        if((shot.Pixels[i+1]>0)!=(original.Pixels[i+1]>0)) throw new Exception($"3D moved at {x},{y}");
    }
    int p=4*(35*512+210)+1;
    if(shot.Pixels[p]==0 || (scale==2 && (shot.Pixels[p]==shot.Pixels[p+4] || shot.Pixels[0]==shot.Pixels[4])))
        throw new Exception("Missing subpixel detail");
    Console.WriteLine($"MMCHAR {scale}x bounds OK");
}

