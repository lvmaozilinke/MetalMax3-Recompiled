using MetalMax3.NativeGame.Entity.Vehicle;
using MetalMax3.NativeGame.Entity.Item;
using MetalMax3.NativeGame.Service;
using W=MetalMax3.NativeGame.Service.NativeVehicleWorkshop;

namespace MetalMax3.Experimental;

internal static partial class DeveloperTools
{
    private static string RoutesPage(int id,string note="")
    {
        if(W.Find(id) is not {} car)return "请先选择随队战车。";
        int current=car.ChassisItemId;
        var catalog=VehicleEquipmentCatalog.ChassisRecords;
        if(!catalog.ContainsKey(current))return "未知底盘。";
        var rows=new List<string>();
        if(note.Length>0)rows.Add($"head\t{note}\t—");
        string Hole(int model,int i)
        {
            var data=catalog[model];
            int weapon=data[8+i*6]+256*data[9+i*6];
            return data[6+i*6]==4?$"固定 #{weapon} {VehicleEquipmentCatalog.GetName(weapon)}":NativeChassisRestoration.HoleLabel(data,i);
        }
        rows.Add("head\t"+string.Join("　",Enumerable.Range(0,5).Select(i=>$"穴{i+1} {Hole(current,i)}"))+"\t—");
        var routes=W.Routes(current).Distinct().ToArray();
        if(routes.Length==0)rows.Add("head\t当前底盘没有后续路线。\t—");
        foreach(int target in routes)
        {
            rows.Add($"upgrade|{id}|{current}|{target}\t#{target} {VehicleEquipmentCatalog.GetName(target)}　基础重量 {VehicleEquipmentCatalog.Get(target)!.WeightHundredths/100.0:F2} t\t升级");
            for(int i=0;i<5;i++)if(Hole(current,i)!=Hole(target,i))
                rows.Add($"head\t穴{i+1}　{Hole(current,i)} → {Hole(target,i)}\t—");
        }
        return Table($"车 {id}　#{current} {VehicleEquipmentCatalog.GetName(current)}　免费升级，固定件随底盘替换","",rows);
    }
    private static string Parking()
    {
        var cars=W.Locations();
        return Table($"停放 {cars.Count(v=>v.Located)} 辆　地图与原始 XYZ（只读）","",cars.OrderByDescending(v=>v.Located).Select(v=>
            $"head\t#{v.Id} {v.Name}　{v.Status}"+(v.Located?$"　#{v.Map} {NativeMapService.Find(v.Map)?.Name}　{v.X}, {v.Y}, {v.Z}":"")+"\t—"));
    }
    private static string Shells(int id,string note="")
    {
        if(W.Find(id) is not {} car)return "请先选择随队战车。";
        return Table($"#{id} 特殊弹 {car.Ammo.Sum(a=>a.Quantity)}/{W.Details(car).ShellCapacity}　0 清除　{note}","数量",
            Enumerable.Range(1,14).Select(i=>$"shell|{id}|{i}\t#{i} {NativeItemCatalog.GetName(i)}\t保存\t{car.Ammo.FirstOrDefault(a=>a.ShellId==i)?.Quantity??0}"));
    }
    private static string Tuning(int id,string note="")
    {
        if(W.Find(id) is not {} car)return "请先选择随队战车。";
        var (type,mode,_)=W.Details(car);
        var rows=new List<string>();
        if(W.Shop(car.EquipmentSlots[0]) is {} chassis)
            rows.Add($"head\t底盘　{string.Join("　",chassis.Grades)}　基费 {chassis.BaseFee} G\t店铺");
        if(note.Length>0)rows.Add($"head\t{note}\t—");
        rows.Add(type==1 && mode<=1?$"dual|{id}|{car.ChassisItemId}|{1-mode}\t第二引擎槽　{(mode==1?"已开":"未开")}\t{(mode==1?"关闭":"开启")}":
            $"head\t{(type==2?"原生双引擎":"不可扩展双引擎")}\t—");
        rows.Add("head\tC 装置后两列为命中、回避。引擎只改星级和防御。\t—");
        foreach(var e in car.EquipmentSlots.Where(e=>W.CanCreate(e.ItemId) && W.Fits(car,e.Slot,e.ItemId)))
        {
            var r=e.Raw;
            string label=$"{e.Slot}　#{e.ItemId} {e.Name}　防 {r[10]+256*r[11]}";
            label+=e.Slot switch {1=>$" 命 {r[12]} 避 {r[14]}",2 or 3=>$" 载 {(r[12]+256*r[13])/100.0:F2}t",_=>$" 攻 {r[12]+256*r[13]} 弹 {r[8]}/{r[14]+256*r[15]}"};
            if(W.Shop(e) is {} shop)
                rows.Add($"head\t槽 {e.Slot}　{string.Join("　",shop.Grades.OrderBy(g=>g.Offset))}　基费 {shop.BaseFee} G\t店铺");
            string extra=e.Slot is 2 or 3?"\t—\t—":$"\t{r[3]}\t{r[4]}";
            if(r[2]>20 || (e.Slot is not (2 or 3) && (r[3]>20 || r[4]>20)))
            {
                rows.Add($"head\t{label}　当前档位超出工具范围\t只读");
                continue;
            }
            rows.Add($"tune|{id}|{e.Slot}|{e.ItemId}\t{label}\t重算\t{r[9]}\t{r[2]}{extra}");
        }
        return Table($"#{id} 调试 0–20　免费，店铺范围仅参考","星0–3\t防御\t攻击\t弹仓",rows);
    }
    private static string Fleet()
    {
        var list=NativeVehicleService.FieldVehicles(NativeGameMemory.ReadLiveRam());
        return list.Count==0?"当前没有驾驶或牵引的战车。":Table("选择车辆","",list.Select(v=>
            $"inspectcar|{v.Id}\t#{v.Id}　{v.Name}　货舱 {v.UsedCapacity}/{v.Capacity}\t进入"));
    }
    private static string Workshop(int id,string note="")
    {
        var car=W.Find(id);
        if(car==null)return "战车不在队伍中。";
        var (sp,max)=W.ArmorInfo(car);
        var rows=new List<string>();
        foreach(var e in car.EquipmentSlots)
        {
            var r=e.Raw;
            string ammo=e.Info.Kind=="weapon" && r[14]>0?$"　弹 {r[8]}/{r[14]+256*r[15]}":"";
            string label=$"槽 {e.Slot}　{e.Label}　"+(e.IsEmpty?"空":$"#{e.ItemId} {e.Name}　损伤 {e.Status}{ammo}");
            rows.Add(W.CanCreate(e.ItemId) && W.Fits(car,e.Slot,e.ItemId)?$"unfit|{id}|{e.Slot}|{e.ItemId}\t{label}\t卸下":$"head\t{label}\t—");
        }
        foreach(var p in car.CargoItems.Where(p=>W.CanCreate(p.ItemId)))
        {
            var model=VehicleEquipmentCatalog.Get(p.ItemId)!;
            int slot=model.Category switch {12=>car.EquipmentSlots[3].IsEmpty && !car.EquipmentSlots[2].IsEmpty && W.Fits(car,3,p.ItemId)?3:2,13=>1,_=>Enumerable.Range(4,5).OrderBy(i=>!car.EquipmentSlots[i].IsEmpty).FirstOrDefault(i=>W.Fits(car,i,p.ItemId),4)};
            rows.Add($"fit|{id}|{p.Slot}|{p.ItemId}\t货舱 {p.Slot}　#{p.ItemId} {model.Name}　{model.CategoryLabel}\t安装\t{slot}");
        }
        return Table($"{note}　#{id} {car.Name}　SP {sp}/{max}　货舱 {car.UsedCapacity}/{car.Capacity}","目标槽",rows);
    }
    private static string ModelDetails(VehicleEquipmentEntry p)
    {
        string info=$"#{p.ItemId}　{p.Name}　{p.CategoryLabel}\n基础重量 {p.WeightHundredths/100.0:F2} t　防御 {p.BaseDefense}";
        if(p.Kind=="chassis") info=$"#{p.ItemId}　{p.Name}　底盘　基础重量 {p.WeightHundredths/100.0:F2} t";
        if(p.Kind=="weapon")return info+$"　攻击 {p.BaseAttack}　弹仓 {p.BaseAmmo}\n{p.RangeLabel}　{p.AttributeLabel}";
        if(p.Kind=="engine")return info+$"　载重 {p.LoadHundredths/100.0:F2} t";
        if(p.Kind=="controlUnit")return info+$"　特性 #{p.TraitId} {p.TraitLabel}";
        return info+"\n"+string.Join("　",Enumerable.Range(0,5).Select(i=>$"穴{i+1} {NativeChassisRestoration.HoleLabel(VehicleEquipmentCatalog.ChassisRecords[p.ItemId],i)}"));
    }
}
