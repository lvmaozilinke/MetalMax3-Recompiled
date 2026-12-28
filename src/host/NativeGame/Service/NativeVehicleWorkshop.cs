using System.Buffers.Binary;
using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Entity.Item;
using MetalMax3.NativeGame.Entity.Vehicle;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.NativeGame.Service;

/// <summary>合并中文版地图战车工坊。写入仅在自由行动模拟线程执行，单位为 0.01t 和 SP。</summary>
internal static partial class NativeVehicleWorkshop
{
    internal readonly record struct Result(bool Ok,string Message);
    private const int Size=0x256, Width=20, Armor=0x12;
    private static int Equipped(int i)=>0x14+i*Width;
    private static int Cargo(int i)=>0xc8+i*Width;
    private static int Word(byte[] b,int i)=>BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i));
    private static void Set(byte[] b,int i,int n)=>BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(i),checked((ushort)n));
    internal static bool CanCreate(int id)=> VehicleEquipmentCatalog.Get(id) is {Category: >=12 and <=16} &&
        NativeItemCatalog.Get(id) is {Price: >2,Name:not "空" and not "无"};
    internal static NativeVehicleInfo? Find(int id)=>NativeVehicleService.FieldVehicles(NativeGameMemory.ReadLiveRam()).FirstOrDefault(v=>v.Id==id);
    private static uint Address(NativeVehicleInfo v)=>v.EquipmentSlots[0].Address-0x14;
    private static byte[] Copy(NativeVehicleInfo v)=>NativeGameMemory.ReadBytes(NativeGameMemory.ReadLiveRam(),Address(v),Size);

    // 对应 020769CC 的双引擎载重与 02076A18(mode=2) 的无装甲余量。货物也计重。
    private static int Capacity(byte[] b)
    {
        int load=0;
        for(int i=0;i<9;i++)
        {
            int p=Equipped(i);
            if(Word(b,p)==0) continue;
            if(i is 2 or 3) load+=Word(b,p+12);
            load-=Word(b,p+18);
        }
        for(int i=0;i<18;i++) if(Word(b,Cargo(i))!=0) load-=Word(b,Cargo(i)+18);
        return load;
    }
    internal static (int Current,int Max) ArmorInfo(NativeVehicleInfo car)
    {
        var record=Copy(car);
        return (Word(record,Armor),Math.Clamp(Capacity(record),0,65535));
    }
    private static Result Modify(int id,Func<byte[],Result> edit)
    {
        if(!NativeFieldService.InFieldCallback || Find(id) is not {} car) return new(false,"请在地图选择驾驶或牵引中的战车。");
        var before=Copy(car);
        if(Word(before,0x20)>18 || !VehicleEquipmentCatalog.ChassisRecords.ContainsKey(Word(before,Equipped(0)))) return new(false,"底盘或货舱容量异常。");
        var after=(byte[])before.Clone();
        var result=edit(after);
        if(!result.Ok) return result;
        if(!NativeGameActions.Ready) return new(false,"模拟现场已变化。");
        int free=Capacity(after)-Word(after,Armor);
        if(free<Math.Min(0,Capacity(before)-Word(before,Armor))) return new(false,$"载重不足，超出 {-free/100.0:F2} t。请先减少装甲或调整载重。");
        var target=NativeGameMemory.ReadLiveRam().AsSpan((int)(Address(car)-NativeGameMemory.MainMemoryBase),Size);
        if(!target.SequenceEqual(before))return new(false,"车辆已变化，请刷新。");
        after.CopyTo(target);
        return result;
    }

    // 不在正式车辆上执行可能失败的初始化。借用游戏堆上的临时槽，按原版 02077798 的参数初始化。
    private static byte[]? Create(RecompContext c,int id,byte[]? existing=null)
    {
        if(c.R13 is <0x027E0500 or >0x027E4000) return null;
        var saved=(c.R0,c.R1,c.R2,c.R3,c.R12,c.R14,c.N,c.Z,c.C,c.V,c.Q);
        uint p=0;
        try
        {
            c.R0=Width; c.R1=0;
            F.FUN_02026C94(c);
            if(!NativeGameActions.Ready || c.R0 is <0x02000000 or >0x023fffec) return null;
            p=c.R0;
            var ram=NativeGameMemory.ReadLiveRam();
            ram.AsSpan((int)(p-NativeGameMemory.MainMemoryBase),Width).Clear();
            NativeGameMemory.WriteU16(ram,p,(ushort)id);
            // mode 1 在副本上重算已有部件。
            if(existing!=null)existing.AsSpan().CopyTo(ram.AsSpan((int)(p-NativeGameMemory.MainMemoryBase),Width));
            c.R0=p; c.R1=existing==null?0u:1u; c.R2=0;
            F.FUN_020772E4(c);
            if(!NativeGameActions.Ready || NativeGameMemory.ReadU16(ram,p)!=id) return null;
            return NativeGameMemory.ReadBytes(ram,p,Width);
        }
        finally
        {
            if(NativeGameActions.Ready && p!=0) { c.R0=p; F.FUN_02026CE8(c); }
            if(NativeGameActions.Ready) (c.R0,c.R1,c.R2,c.R3,c.R12,c.R14,c.N,c.Z,c.C,c.V,c.Q)=saved;
        }
    }
    internal static Result AddCargo(int vehicle,int item,int count)=>Modify(vehicle,b=>
    {
        if(count is <1 or >18 || NativeItemCatalog.Get(item) is not {Category: >=20 and <=23,Name:not "空"})
            return new(false,"车载道具或件数无效。");
        var info=NativeItemInfoService.Get(item);
        if(info.Kind!="cargo")return new(false,"缺少道具重量记录。");
        for(int i=0;i<count;i++)
        {
            int slot=Free(b);
            if(slot<0)return new(false,"货舱空间不足。");
            int p=Cargo(slot);
            b.AsSpan(p,Width).Clear();
            Set(b,p,item);
            Set(b,p+18,info.WeightHundredths);
        }
        return new(true,$"战车 #{vehicle} 已装入 #{item} {info.Name} × {count}");
    });

    internal static Result AddPart(RecompContext ctx,int vehicle,int item)=>Modify(vehicle,b=>
    {
        if(!CanCreate(item))return new(false,"只允许普通可交易部件。");
        int slot=Free(b);
        if(slot<0)return new(false,"货舱已满。");
        var part=Create(ctx,item);
        if(part==null || !NativeGameActions.Ready)return new(false,"原版初始化失败。");
        part.CopyTo(b,Cargo(slot));
        return new(true,$"#{vehicle} 货舱 {slot} 已添加 #{item} {VehicleEquipmentCatalog.GetName(item)}　重量 {Word(part,18)/100.0:F2} t　星级 {part[9]}");
    });
    private static int Free(byte[] b)=>Enumerable.Range(0,Word(b,0x20)).FirstOrDefault(i=>Word(b,Cargo(i))==0,-1);
    // 只允许普通孔。第二引擎同时检查底盘能力和实际开孔。
    private static int Type(byte[] b,int slot)
    {
        if(slot==1)return 13;
        if(slot==2 || (slot==3 && DualType(b) is 1 or 2 && b[0x19]==DualType(b)))return 12;
        if(slot is <4 or >8)return -1;
        int hole=Word(VehicleEquipmentCatalog.ChassisRecords[Word(b,Equipped(0))],6+6*(slot-4));
        return hole is >=1 and <=3?13+hole:-1;
    }
    internal static bool Fits(NativeVehicleInfo car,int slot,int item)=>VehicleEquipmentCatalog.ChassisRecords.ContainsKey(car.ChassisItemId) && Type(Copy(car),slot)==VehicleEquipmentCatalog.Get(item)?.Category;
    internal static Result Equip(int vehicle,int cargo,int item,int slot)=>Modify(vehicle,b=>
    {
        if((uint)cargo>=Word(b,0x20) || Word(b,Cargo(cargo))!=item || !CanCreate(item))return new(false,"请刷新货舱并选择普通部件。");
        int type=Type(b,slot);
        if(type<0 || VehicleEquipmentCatalog.Get(item)?.Category!=type)return new(false,"装备槽类型不匹配、未开孔或固定部件。");
        int old=Word(b,Equipped(slot));
        if(old!=0 && (!CanCreate(old) || VehicleEquipmentCatalog.Get(old)?.Category!=type)) return new(false,"不可替换特殊部件。");
        var src=b.AsSpan(Cargo(cargo),Width);
        var dst=b.AsSpan(Equipped(slot),Width);
        var previous=dst.ToArray();
        src.CopyTo(dst);
        if(old==0)src.Clear(); else previous.CopyTo(src);
        return new(true,$"已安装 #{item} 到槽 {slot}。"+(old==0?"":"原部件返回货舱。"));
    });
    internal static Result Unequip(int vehicle,int slot,int item)=>Modify(vehicle,b=>
    {
        if(!CanCreate(item) || Type(b,slot)!=VehicleEquipmentCatalog.Get(item)?.Category || Word(b,Equipped(slot))!=item)
            return new(false,"固定、特殊或已变化的部件不能卸下。");
        int free=Free(b);
        if(free<0)return new(false,"货舱已满。");
        var src=b.AsSpan(Equipped(slot),Width);
        src.CopyTo(b.AsSpan(Cargo(free),Width));
        src.Clear();
        return new(true,$"已卸下 #{item} 到货舱 {free}。");
    });
    internal static Result Repair(int vehicle)=>Maintain(vehicle,false);
    internal static Result RefillAmmo(int vehicle)=>Maintain(vehicle,true);
    private static Result Maintain(int vehicle,bool ammo)=>Modify(vehicle,b=>
    {
        int changed=0;
        for(int i=0;i<9;i++)
        {
            int p=Equipped(i);
            if(VehicleEquipmentCatalog.Get(Word(b,p)) is not {} part)continue;
            if(ammo)
            {
                int max=Word(b,p+14);
                if(part.Kind!="weapon" || max is <1 or >255 || b[p+8]>=max)continue;
                b[p+8]=(byte)max;
            }
            else { if(b[p+6]==0)continue; b[p+6]=0; }
            changed++;
        }
        return new(true,$"{(ammo?"补弹":"修理")}完成，更新 {changed} 个装备槽。");
    });
    internal static Result RefillArmor(int vehicle)=>Modify(vehicle,b=>
    {
        int max=Capacity(b),old=Word(b,Armor);
        if(max<old)return new(false,"当前超载，请先调整载重。");
        Set(b,Armor,Math.Min(max,65535));
        return new(true,$"装甲 {old} → {Word(b,Armor)} SP");
    });
    internal static Result RemoveArmor(int vehicle,int amount)=>Modify(vehicle,b=>
    {
        int old=Word(b,Armor);
        if(amount<1 || amount>old)return new(false,"请输入不超过当前 SP 的正数。");
        Set(b,Armor,old-amount);
        return new(true,$"装甲 {old} → {old-amount} SP");
    });
}
