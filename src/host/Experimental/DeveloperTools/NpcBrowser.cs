using MetalMax3.NativeGame.Service;
using N=MetalMax3.NativeGame.Service.NativeNpcService;

namespace MetalMax3.Experimental;

internal static partial class DeveloperTools
{
    private static string NpcBrowser(bool here,int page,string query,int detail=-1,string notice="")
    {
        const int limit=12;
        var scene=N.Current();
        string scope=here?$"#{scene.Map} {NativeMapService.Find(scene.Map)?.Name} / 对象 {(scene.Valid?scene.Objects.Count.ToString():"未读取")}":"全游戏";
        var list=N.Search(query,here?scene.Map:null).OrderBy(x=>x.Row.Map<0?int.MaxValue:x.Row.Map).ThenBy(x=>x.Row.Local).ToArray();
        int pages=Math.Max(1,(list.Length+limit-1)/limit);
        page=Math.Clamp(page,0,pages-1);
        string Page(int n)=>$"npcpage|{(here?1:0)}|{n}";
        var rows=new List<string>();
        string Clean(string s)=>s.Replace('\r',' ').Replace('\n',' ').Replace('\t',' ');
        void Note(string s)=>rows.Add($"head\t{Clean(s)}\t—");
        if(here)Note(PlayerPosition(NativeMapService.Current));
        if(here && detail<0 && page==0)
        {
            if(notice.Length>0)Note(notice);
            int first=N.FirstExtra(scene.Map);
            Note(first>0?$"自定义 NPC 候选号 #{first}–{first+N.ExtraCount-1}　请在自定义 NPC 页管理":"此图暂无可用扩展编号");
            if(scene.Valid && scene.Map==N.LegacyMap)
            {
                var npc=DialogueEvents.CustomNpcRegistry.Find(N.CourierSlot)?.Character;
                if(npc!=null)Note($"{npc.Name}　{npc.Id}　原版载体 #24");
                else Note("未注册 #24，请查看自定义 NPC 页");
                if(N.Owns(scene,N.CourierSlot))
                {
                    var demo=scene.Objects[N.CourierSlot];
                    rows.Add($"npcdrop|{demo.Node}\t● {Clean(npc?.Name??"实验 NPC")}　关闭工具后按 A 交谈\t回收");
                }
                else if(npc!=null && !scene.Objects.ContainsKey(N.CourierSlot))
                    rows.Add("npcspawn|164\t创建方向　0南 1西 2北 3东\t创建\t2");
                else if(npc!=null)Note("#24 已存在，非本次创建，禁止回收");
            }
        }
        if(detail>=0)
        {
            if(notice.Length>0)Note(notice);
            rows.Add($"{Page(page)}\t返回查询结果\t返回");
            if(detail>=N.All.Count)return "请重新搜索。";
            var e=N.All[detail];
            Note($"地图 #{e.Map} {e.MapName}　{e.Code}　{e.Source}");
            if(e.Point.Length==3)Note("配置 XYZ　"+string.Join(", ",e.Point));
            if(e.Map==scene.Map)
            {
                if(scene.Objects.TryGetValue(e.Local,out var obj))
                {
                    string[] dirs=["南","西","北","东"];
                    string facing=(uint)obj.Direction<4?dirs[obj.Direction]:"自动或特殊";
                    Note($"现场 XYZ　{obj.X}, {obj.Y}, {obj.Z}　{facing}　{(obj.Visible?"显示":"隐藏")}　{obj.Binding}");
                    if(obj.Standard)
                    {
                        string key=$"|{(here?1:0)}|{page}|{detail}|{obj.Node}";
                        void Action(string op,string text,string button,params int[] args)=>
                            rows.Add($"npc{op}{key}\t{text}\t{button}"+string.Concat(args.Select(x=>"\t"+x)));
                        Action("move","X / Y / Z","移动",obj.X,obj.Y,obj.Z);
                        if(e.Point.Length==3)Action("reset","使用地图配置坐标","归位");
                        Action(obj.Visible?"hide":"show","仅改变现场显隐",obj.Visible?"隐藏":"显示");
                        Note("方向编号　0 南　1 西　2 北　3 东");
                        int dir=(uint)obj.Direction<4?obj.Direction:0;
                        Action("turn","NPC 朝向","转身",dir);
                        if(obj.Visible)Action("near","步行传送 · 落点侧","传送",dir);
                        if(N.HasCostume(obj.Model))
                        {
                            Action("tex","目标 TEX 编号 · 不改事件","换装",obj.Model);
                            Action("base",$"配置外观 #{obj.Model}","还原");
                            foreach(var alt in AllModels())
                                rows.Add($"npcwear{key}|{alt.Data!.Model}\t{Clean(alt.Name)}　#{alt.Data.Model}\t试穿");
                            IEnumerable<N.Entry> AllModels()=>N.All.Where(x=>x.Map==scene.Map && x.Data is {Texture.Length:>0} a && a.Model!=obj.Model).DistinctBy(x=>x.Data!.Model).Take(6);
                        }
                    }
                }
                else Note(scene.Valid?"当前对象链未找到此编号":"对象链不可用");
            }
            if(e.Data is {} d)
            {
                Note($"{d.Group}.MSG　局部编号 {e.Local}　标志 {d.Flags:X8}");
                Note($"模型参数 #{d.Model}　同号贴图 {(d.Texture.Length>0?d.Texture:"未找到")}");
                Note("回调　"+(d.Binding.Length>0?d.Binding:"无"));
                if(d.Events.Length==0)Note("未解析到本包同名脚本函数");
                foreach(string line in d.Events)Note(line);
                if(d.Default.Length>0){Note($"TEXT +{d.Offset} 候选（可能共享）　"+string.Join(" ",d.Keys));Note(d.Default);}
            }
            else Note("未匹配 NPCT 定义，仅显示对象信息。");
            return Table($"{e.Name}　局部 #{e.Local}","",rows);
        }
        for(int i=page*limit;i<Math.Min(list.Length,(page+1)*limit);i++)
        {
            var (index,e)=list[i];
            string live=e.Map==scene.Map && scene.Objects.ContainsKey(e.Local)?"● ":"";
            string place=e.Map<0?e.Source.Length==0?"未放置":e.Source:$"#{e.Map} {e.MapName}";
            string label=$"{live}{place}　局部 {e.Local}　{e.Name}　{e.Data?.Binding}";
            rows.Add($"npcinfo|{(here?1:0)}|{page}|{index}\t{Clean(label)}\t详情");
        }
        if(page>0)rows.Add($"{Page(page-1)}\t第 {page} 页\t上一页");
        if(page+1<pages)rows.Add($"{Page(page+1)}\t第 {page+2} 页\t下一页");
        if(here && scene.Valid && page==0 && query.Trim().Length==0)
            foreach(var obj in scene.Objects.Values.Where(o=>!list.Any(x=>x.Row.Local==o.Local)))
                Note($"仅现场　局部 {obj.Local}　{obj.Binding}　模型 #{obj.Model}　XYZ {obj.X}, {obj.Y}, {obj.Z}");
        if(list.Length==0)Note("没有匹配的配置。可清空关键词或切换全游戏搜索。");
        return Table($"{scope}　{list.Length} 条　{page+1}/{pages}　● 对象已加载","",rows);
    }
}
