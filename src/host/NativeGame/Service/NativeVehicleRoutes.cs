using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Entity.Vehicle;
using F=RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.NativeGame.Service;

internal static partial class NativeVehicleWorkshop
{
    // 合并中文版底盘表。+0x22 是四个直接后继，+0x32 是车系。
    internal static IEnumerable<int> Routes(int chassis)
    {
        var catalog=VehicleEquipmentCatalog.ChassisRecords;
        if(!catalog.TryGetValue(chassis,out var source))yield break;
        for(int p=0x22;p<0x2a;p+=2)
        {
            int id=Word(source,p);
            if(id!=chassis && catalog.TryGetValue(id,out var target) && target[0x32]==source[0x32])yield return id;
        }
    }

    // 普通武器可能换孔或回货舱，按完整实例比较，保留同型号多件的数量。
    private static string[] MovableParts(byte[] car,byte[] chassis)
    {
        var parts=new List<string>();
        for(int i=0;i<5;i++)
        {
            int slot=Equipped(i+4);
            if(Word(chassis,6+i*6)!=4 && Word(car,slot)!=0)parts.Add(Convert.ToHexString(car,slot,Width));
        }
        for(int i=0;i<18;i++)if(Word(car,Cargo(i))!=0)parts.Add(Convert.ToHexString(car,Cargo(i),Width));
        parts.Sort(StringComparer.Ordinal);
        return parts.ToArray();
    }

    private static bool MatchesHoles(byte[] car,byte[] chassis)
    {
        for(int i=0;i<5;i++)
        {
            int kind=Word(chassis,6+i*6),item=Word(car,Equipped(i+4));
            if(kind==4){if(item!=Word(chassis,8+i*6))return false;}
            else if(kind>3 || item!=0 && (kind==0 || VehicleEquipmentCatalog.Get(item)?.Category!=13+kind))return false;
        }
        return true;
    }

    /// <summary>免费执行原版单步底盘转换。禁止跨车系、跳级或覆盖普通装备。</summary>
    internal static Result UpgradeChassis(RecompContext ctx,int vehicle,int current,int target)=>Modify(vehicle,b=>
    {
        if(Word(b,Equipped(0))!=current || !Routes(current).Contains(target))return new(false,"路线不存在或底盘已变化，请刷新。");
        var catalog=VehicleEquipmentCatalog.ChassisRecords;
        var source=catalog[current]; var dest=catalog[target];
        if(!NativeGameActions.Ready || ctx.R13 is <0x027E0500 or >0x027E4000 || b[0x1d]>3 || !MatchesHoles(b,source))
            return new(false,"当前装备或模拟现场不支持转换。");
        var saved=(ctx.R0,ctx.R1,ctx.R2,ctx.R3,ctx.R12,ctx.R14,ctx.N,ctx.Z,ctx.C,ctx.V,ctx.Q);
        uint scratch=0;
        try
        {
            ctx.R0=Size; ctx.R1=0;
            F.FUN_02026C94(ctx);
            if(!NativeGameActions.Ready || ctx.R0<0x02000000 || ctx.R0>0x02400000-Size)return new(false,"临时车辆分配失败。");
            scratch=ctx.R0;
            var ram=NativeGameMemory.ReadLiveRam();
            b.AsSpan().CopyTo(ram.AsSpan((int)(scratch-NativeGameMemory.MainMemoryBase),Size));
            // 同 02048764。由原版处理固定武器、孔位迁移和底盘重算。
            ctx.R0=scratch; ctx.R1=(uint)target; ctx.R14=saved.R14;
            F.FUN_02086C98(ctx);
            // 02086C86 在成功退回普通武器时置 1。货舱满也可能返回 1，必须核对实例。
            if(!NativeGameActions.Ready)return new(false,"模拟现场发生变化。");
            var next=NativeGameMemory.ReadBytes(ram,scratch,Size);
            int capacity=Word(next,0x20);
            if(Word(next,Equipped(0))!=target || !MatchesHoles(next,dest) || capacity>18 || capacity<Word(b,0x20) ||
                Word(next,0x22)<Word(b,0x22) || next[0x19]!=b[0x19] || next[0x19]!=0 && next[0x19]!=dest[0x31] ||
                !next.AsSpan(0,0x14).SequenceEqual(b.AsSpan(0,0x14)) || !next.AsSpan(Equipped(1),3*Width).SequenceEqual(b.AsSpan(Equipped(1),3*Width)) ||
                !next.AsSpan(0x230).SequenceEqual(b.AsSpan(0x230)))return new(false,"孔位、容量或车辆状态不兼容，未写入。");
            if(!MovableParts(b,source).SequenceEqual(MovableParts(next,dest)))return new(false,"无法完整保留普通装备和货物，请检查货舱空位。");
            next.CopyTo(b,0);
            return new(true,$"已升级为 #{target} {VehicleEquipmentCatalog.GetName(target)}，货舱 {capacity} 格。");
        }
        finally
        {
            if(NativeGameActions.Ready && scratch!=0){ctx.R0=scratch; F.FUN_02026CE8(ctx);}
            if(NativeGameActions.Ready)(ctx.R0,ctx.R1,ctx.R2,ctx.R3,ctx.R12,ctx.R14,ctx.N,ctx.Z,ctx.C,ctx.V,ctx.Q)=saved;
        }
    });
}
