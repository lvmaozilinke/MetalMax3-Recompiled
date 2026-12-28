using MetalMax3.NativeGame.Entity.Item;
using MetalMax3.NativeGame.Service;

namespace MetalMax3.Experimental;

internal static partial class DeveloperTools
{
    // 只搜索静态资源。车号绑定到打开时选择的车辆，提交时服务重新核实车号和空间。
    private static string Catalog(string kind,string query,int offset,int vehicle)
    {
        query=query.Trim();
        bool Match(int id,string text)=>int.TryParse(query,out var n)?id==n:text.Contains(query,StringComparison.OrdinalIgnoreCase);
        IEnumerable<string> Rows()
        {
            if(kind=="skill")
            {
                foreach(var s in NativeSkillService.All.Where(s=>Match(s.Id,s.Name)))
                    yield return $"choose|{s.Id}|{s.Base}\t#{s.Id}　{s.Name}　等级 {s.Level}　基础 {s.Base}　间隔 {s.Step}　行动 #{s.Action}\t选择";
                yield break;
            }
            if(kind=="map")
            {
                foreach(var m in NativeMapService.Maps.Where(m=>Match(m.Id,m.Name+" "+m.Code)))
                {
                    var door=m.Entrances.FirstOrDefault(e=>NativeMapService.Verified(m.Id,e.Id));
                    var entry=door?.Id ?? m.Entrances.FirstOrDefault()?.Id ?? 0;
                    var state=NativeMapService.Verified(m.Id,entry)?"可用入口 "+entry:"未开放";
                    yield return $"choose|{m.Id}|{entry}\t#{m.Id}　{m.Name}　{m.Code}　{m.Entrances.Length} 个入口　{state}\t选择";
                }
                yield break;
            }
            if(kind is "models" or "parts")
            {
                foreach(var part in NativeGame.Entity.Vehicle.VehicleEquipmentCatalog.Entries)
                {
                    if(!Match(part.ItemId,part.Name+" "+part.CategoryLabel))continue;
                    if(kind=="parts" && !NativeVehicleWorkshop.CanCreate(part.ItemId))continue;
                    var title=$"#{part.ItemId}　{part.Name}　{part.CategoryLabel}　{part.WeightHundredths/100.0:F2} t";
                    yield return kind=="models"?$"choose|{part.ItemId}|0\t{title}\t详情":$"createpart|{vehicle}|{part.ItemId}\t{title}\t添加";
                }
                yield break;
            }
            foreach(var i in NativeItemCatalog.Entries)
            {
                if(!Match(i.ItemId,i.Name)) continue;
                if(kind!="all" && (string.IsNullOrWhiteSpace(i.Name) || i.Name=="空")) continue;
                bool allowed=kind switch {
                    "gear"=>i.Category is >=1 and <=6, "bag" or "item"=>i.Category is >=1 and <=9,
                    "cargo"=>i.Category is >=20 and <=23, "all"=>true, _=>false };
                if(!allowed) continue;
                string label=i.Category switch {1=>"武器",2=>"头部",3=>"身体",4=>"脚部",5=>"手部",6=>"饰品",7=>"特殊",8=>"恢复",9=>"战斗",_=>NativeItemInfoService.Get(i.ItemId).KindLabel};
                string name=$"#{i.ItemId}　{i.Name}　{label}　{i.Price} G";
                yield return kind switch {
                    "bag"=>$"addbag|0|{i.ItemId}\t{name}\t添加\t1",
                    "cargo"=>$"addcar|{vehicle}|{i.ItemId}\t{name}\t添加\t1",
                    _=>$"choose|{i.ItemId}|{i.Category}\t{name}\t选择" };
            }
        }
        var rows=Rows().ToArray();
        const int size=30;
        offset=Math.Min(offset,Math.Max(0,(rows.Length-1)/size));
        var title=kind switch {"models"=>"战车图鉴", "parts"=>$"战车 #{vehicle} 部件","bag" or "item"=>"背包物品", "cargo"=>$"战车 #{vehicle}", "map"=>"地图", "skill"=>"特技", "gear"=>"人物装备",_=>"物品总表"};
        return $"@rows\nhead\t{title}　共 {rows.Length} 条　{offset+1} / {Math.Max(1,(rows.Length+size-1)/size)} 页\t操作\n"+string.Join("\n",rows.Skip(offset*size).Take(size));
    }
}
