using System.Buffers.Binary;
using LibRecomp;
using MetalMax3.NativeGame.Entity.Vehicle;

namespace MetalMax3.NativeGame.Service;

internal static partial class NativeVehicleWorkshop
{
    private static int DualType(byte[] b)=>VehicleEquipmentCatalog.ChassisRecords[Word(b,Equipped(0))][0x31];
    internal static (int Capability,int Mode,int ShellCapacity) Details(NativeVehicleInfo car)
    {
        var b=Copy(car);
        return (DualType(b),b[0x19],Word(b,0x22));
    }

    // 合并中文版 0204B9C0 的开孔标记。开发工具免费，不执行商店结算。
    internal static Result SetDualEngine(RecompContext ctx,int vehicle,int chassis,bool enable)=>Modify(vehicle,b=>
    {
        if(Word(b,Equipped(0))!=chassis || DualType(b)!=1 || b[0x19]>1 || b[0x19]==(enable?1:0))
            return new(false,"底盘已变化或不允许切换双引擎。");
        if(Word(b,Equipped(3))!=0)return new(false,"请先卸下第二引擎。");
        var part=b.AsSpan(Equipped(0),Width).ToArray();
        if(part[9]>3)return new(false,"底盘星级异常。");
        part[5]=(byte)(enable?1:0);
        var next=Create(ctx,chassis,part);
        if(next==null || !next.AsSpan(0,10).SequenceEqual(part.AsSpan(0,10)) || Word(next,12)!=Word(part,12) || Word(next,14)!=Word(part,14))
            return new(false,"重算失败或容量发生变化。");
        next.CopyTo(b,Equipped(0));
        return new(true,enable?"已开第二引擎槽，请从货舱安装。":"已关闭第二引擎槽。");
    });

    // 参数均为目标档位。C 装置的后两项为命中和回避。只接受可拆的普通部件。
    internal static Result Tune(RecompContext ctx,int vehicle,int slot,int item,int stars,int defense,int power=0,int magazine=0)=>Modify(vehicle,b=>
    {
        if(slot is <1 or >8)return new(false,"无效槽位。");
        int type=Type(b,slot);
        if(!CanCreate(item) || type!=VehicleEquipmentCatalog.Get(item)?.Category || Word(b,Equipped(slot))!=item)
            return new(false,"槽位变化或部件不支持改造。");
        if((uint)stars>3 || (uint)defense>20 || (uint)power>20 || (uint)magazine>20)
            return new(false,"星级 0–3，改造档位 0–20。");
        var part=b.AsSpan(Equipped(slot),Width).ToArray();
        if(type==12 && (power!=0 || magazine!=0) || type>=14 && VehicleEquipmentCatalog.Get(item)!.BaseAmmo==0 && magazine!=0)
            return new(false,"引擎仅支持防御，无限弹药武器不能改弹仓。");
        part[9]=(byte)stars; part[2]=(byte)defense;
        if(type!=12){part[3]=(byte)power; part[4]=(byte)magazine;}
        var next=Create(ctx,item,part);
        if(next==null || !next.AsSpan(0,10).SequenceEqual(part.AsSpan(0,10)) || type>=14 && (Word(next,14)>255 || Word(next,14)<part[8] && Word(part,14)>0))
            return new(false,"重算失败、弹仓超限或会损失已有弹药。");
        next.CopyTo(b,Equipped(slot));
        return new(true,$"槽 {slot} 已重算，防御 {Word(next,10)}，重量 {Word(next,18)/100.0:F2} t。");
    });

    // 02076444 按全车总量限容，02077B46 保存十四条稀疏记录。
    internal static Result SetShell(int vehicle,int shell,int quantity)=>Modify(vehicle,b=>
    {
        if(shell is <1 or >14 || (uint)quantity>255)return new(false,"无效弹种或数量。");
        int target=-1,empty=-1,total=0;
        var seen=new HashSet<int>();
        for(int p=0x230;p<0x24c;p+=2)
        {
            int id=b[p],count=b[p+1];
            if(id==0 && count==0){if(empty<0)empty=p;continue;}
            if(id is <1 or >14 || !seen.Add(id))return new(false,"弹仓数据异常。");
            if(id==shell)target=p; else total+=count;
        }
        if(total+quantity>Word(b,0x22))return new(false,"超过全车特殊弹仓容量。");
        if(target<0)target=empty;
        if(target<0)return new(false,"没有空弹位。");
        b[target]=(byte)(quantity==0?0:shell); b[target+1]=(byte)quantity;
        return new(true,$"弹种 #{shell} 已设为 {quantity} 发。");
    });

    internal sealed record Position(int Id,string Name,string Status,int Map,int X,int Y,int Z,bool Located);
    internal static IReadOnlyList<Position> Locations()
    {
        var ram=NativeGameMemory.ReadLiveRam();
        var party=NativeVehicleService.FieldVehicles(ram).Select(v=>(int)v.Id).ToHashSet();
        var rows=new List<Position>();
        for(int id=0;id<15;id++)
        {
            uint p=0x0219C49C+(uint)id*16;
            int flags=NativeGameMemory.ReadU16(ram,p),map=NativeGameMemory.ReadU16(ram,p+2);
            int Coord(int offset)=>BinaryPrimitives.ReadInt32LittleEndian(ram.AsSpan((int)(p-NativeGameMemory.MainMemoryBase)+offset,4));
            int x=Coord(4),y=Coord(8),z=Coord(12);
            bool valid=map!=65535 && x!=int.MaxValue && y!=int.MaxValue && z!=int.MaxValue;
            string status=party.Contains(id)?"随队":(flags&0x101)!=1?"未取得":(flags&12)!=0?"非停放":valid?"停放":"位置未知";
            rows.Add(new(id,NativeChassisRestoration.ReadName(0x021A1B8C+(uint)id*Size),status,map,x,y,z,status=="停放"));
        }
        return rows;
    }
}
