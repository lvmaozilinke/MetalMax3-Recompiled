using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using LibRecomp;
using NpcOp=MetalMax3.NativeGame.Service.NativeNpcService.Operation;
using MetalMax3.NativeGame.Entity.Item;
using MetalMax3.NativeGame.Service;
using W = MetalMax3.NativeGame.Service.NativeVehicleWorkshop;
using Player = MetalMax3.NativeGame.Service.NativePlayerService;
using Map = MetalMax3.NativeGame.Service.NativeMapService;
using Shop = MetalMax3.NativeGame.Service.NativeShopService;
using Vehicles = MetalMax3.NativeGame.Service.NativeVehicleService;
using Shortcuts = MetalMax3.NativeGame.Service.NativeItemShortcutService;
using Actions = MetalMax3.NativeGame.Service.NativeGameActions;

namespace MetalMax3.Experimental;

/// <summary>仅命令行显式启用。UI 线程交换字符串，游戏线程完成查询或提交一次业务操作。</summary>
internal static partial class DeveloperTools
{
    internal static readonly bool Enabled = Environment.GetCommandLineArgs().Contains("--dev-tools");
    private static readonly ConcurrentQueue<(int Session,string Text)> replies = new();
    [DllImport("mm3_ui",CallingConvention=CallingConvention.Cdecl)]
    private static extern nint mm3_dev_poll(out int session);
    [DllImport("mm3_ui",CallingConvention=CallingConvention.Cdecl)]
    private static extern void mm3_dev_reply(int session,[MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    internal static void Pump(bool running)
    {
        while (replies.TryDequeue(out var reply)) mm3_dev_reply(reply.Session,reply.Text);
        var ptr = mm3_dev_poll(out int session);
        if (ptr == 0) return;
        string[] a = Marshal.PtrToStringUTF8(ptr)!.Split('|');
        void Reply(string text)
        {
            GameLogger.Info("DEV", $"{a[0]} {text.Split('\n')[0]}");
            replies.Enqueue((session, text));
        }
        // 仅自有行动时可保存
        if (!running || WanMultiplayer.IsActive || !NativeFieldService.CanSave)
        {
            Reply("请在单机地图自由行动时操作，退出暂停、对话或战斗后重试。");
            return;
        }
        long start = Environment.TickCount64;
        if (!NativeFieldService.TrySchedule(ctx =>
        {
            try
            {
                if (WanMultiplayer.IsActive || Environment.TickCount64-start>1500) { Reply("操作已过期，请重新提交。"); return; }
                var result = Execute(ctx,a);
                if (Actions.Ready) Reply(result);
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or IndexOutOfRangeException)
            { Reply("参数错误，请核对编号和数值范围。" ); }
        })) Reply("已有待处理的游戏操作，请稍后重试。");
    }

    // 地图回调中读取队长的世界坐标，与 npc.json 使用同一套原始单位。
    private static string PlayerPosition(Map.Location l) =>
        $"玩家位置　#{l.Map} {Map.Find(l.Map)?.Name ?? "未知地图"}　X {l.X}　Y {l.Y}　Z {l.Z}";

    private static string Execute(RecompContext ctx,string[] a)
    {
        int N(int index,int min=0,int max=int.MaxValue)
        {
            if (!int.TryParse(a[index],out int value) || value<min || value>max) throw new ArgumentOutOfRangeException();
            return value;
        }
        string Done(bool ok) => ok ? "已执行，请重新读取当前数据。" : "操作被拒绝，请检查条件、库存和槽位。";
        string Result(Actions.Result r) => r.Error ?? $"操作完成　{r.Before} → {r.After}";
        string Item(int id) => id==0 ? "空" : $"#{id} {NativeItemCatalog.GetName(id)}";
        string Lines(IEnumerable<string> lines) => string.Join("\n",lines.DefaultIfEmpty("没有匹配的记录"));
        var op=a[0];
        switch(op)
        {
            case "player": case "gear":
                var p = Player.Read(N(1,0,3));
                if (p==null) return "队伍位置为空。";
                return PlayerPosition(Map.Current)+"\n"+$"角色 #{p.Id}　职业 {p.Job}　Lv.{p.Level}　经验 {p.Experience}　HP {p.Hp}/{p.MaxHp}\n"+
                    $"战斗 {p.BattleLevel}　驾驶 {p.DrivingLevel}　伤痕 {p.Scars}　男子气概 {p.BaseManliness} → {p.Manliness}\n"+
                    $"腕力 {p.BaseAttack}　体力 {p.BaseDefense}　防御 {p.Defense}　速度 {p.BaseSpeed} → {p.Speed}　状态 0x{p.Status:X2}\n"+
                    string.Join("　",Enum.GetValues<Player.Element>().Select(e=>$"{ "火冰电音毒光"[(int)e]} {p.Resistance(e)}%"))+"\n"+
                    Lines(p.Equipment.Select((id,i)=>$"槽 {i}　{Item(id)}"+(i<3?$"　攻击 {p.Attack[i]}":"")));
            case "set":
                if(!Player.Set(ctx,N(1),(Player.Stat)N(2,0,6),N(3,-999,9999)))return Done(false);
                return "修改后\n" + Execute(ctx,["player",a[1]]);
            case "res": return Done(Player.SetResistance(N(1),(Player.Element)N(4,0,5),N(3,0,100)));
            case "heal": return Result(Actions.Heal(N(1),N(3,1)));
            case "clear": return Done(Player.ClearAilments(N(1)));
            case "equip": return Result(NativeEquipmentService.Equip(ctx,N(1),N(2),N(3,1)));
            case "remove": return Result(NativeEquipmentService.Unequip(ctx,N(1),N(2)));
            case "wallet": return $"当前余额　{Actions.Money:N0} G";
            case "cash": return Result(Actions.ChangeMoney(ctx,N(1,-int.MaxValue)));
            case "sleep": return NativeInnService.Sleep(ctx)?"原版睡眠事件已完成。":"无法执行睡眠事件。";
            case "catalog": return Catalog(a[1],a[2],N(3,0,1000),N(4,0,19));
            case "routes": return RoutesPage(N(1));
            case "upgrade": return RoutesPage(N(1),W.UpgradeChassis(ctx,N(1),N(2),N(3)).Message);
            case "actors": case "actor": case "actorpreview": case "actornew": case "actorplace":
            case "actordrop": case "actorsave": case "actorturn": case "actorlook": case "actormove":
                return CustomNpcs(ctx,a);
            case "npchere": case "npcall": return NpcBrowser(op=="npchere",0,a[1]);
            case "npcpage": return NpcBrowser(N(1)==1,N(2),a[3]);
            case "npcspawn": case "npcdrop":
            {
                bool remove=op=="npcdrop";
                var error=remove?NativeNpcService.SpawnOrRemove(ctx,24,true,expected:(uint)N(1)):
                    DialogueEvents.CustomNpcRegistry.Find(24) is {} courier?DialogueEvents.CustomNpcRegistry.Create(ctx,courier,N(2,0,3)):"未注册";
                return NpcBrowser(true,0,a[^1],notice:error??(remove?"已回收实验 NPC":"已创建，关闭工具后按 A"));
            }
            case "npcmove": case "npcreset": case "npcturn": case "npchide": case "npcshow":
            case "npcnear": case "npctex": case "npcwear": case "npcbase":
            {
                int npcIndex=N(3,0,NativeNpcService.All.Count-1);
                var e=NativeNpcService.All[npcIndex];
                var target=new NativeNpcService.Target(e.Map,e.Local,(uint)N(4));
                int Coord(int i)=>N(i,-9999999,9999999);
                string? result=op switch
                {
                    "npcmove"=>NativeNpcService.Control(ctx,target,NpcOp.Move,point:new(Coord(5),Coord(6),Coord(7))),
                    "npcreset" when e.Point.Length==3=>NativeNpcService.Control(ctx,target,NpcOp.Move,point:new(e.Point[0],e.Point[1],e.Point[2])),
                    "npcturn"=>NativeNpcService.Control(ctx,target,NpcOp.Turn,N(5,0,3)),
                    "npcnear"=>NativeNpcService.Control(ctx,target,NpcOp.Approach,N(5,0,3)),
                    "npchide"=>NativeNpcService.Control(ctx,target,NpcOp.Hide),
                    "npcshow"=>NativeNpcService.Control(ctx,target,NpcOp.Show),
                    "npctex" or "npcwear"=>NativeNpcService.Control(ctx,target,NpcOp.Costume,N(5)),
                    "npcbase"=>NativeNpcService.Control(ctx,target,NpcOp.Costume,e.Data?.Model??-1),
                    _=>"配置不可用"
                };
                return NpcBrowser(N(1)==1,N(2),a[^1],npcIndex,result??"已执行");
            }
            case "npcinfo": return NpcBrowser(N(1)==1,N(2),a[4],N(3));
            case "parked": return Parking();
            case "shells": return Shells(N(1));
            case "shell": return Shells(N(1),W.SetShell(N(1),N(2),N(3)).Message);
            case "tuning": return Tuning(N(1));
            case "dual": return Tuning(N(1),W.SetDualEngine(ctx,N(1),N(2),N(3,0,1)==1).Message);
            case "tune": return Tuning(N(1),W.Tune(ctx,N(1),N(2,1,8),N(3),N(4),N(5),a.Length>6?N(6):0,a.Length>7?N(7):0).Message);
            case "fleet": return Fleet();
            case "inspectcar": return Workshop(N(1));
            case "createpart": return W.AddPart(ctx,N(1),N(2)).Message;
            case "fit": case "unfit": case "fixcar": case "reloadcar": case "armor": case "shed":
                int vid=N(1,0,19);
                var action=op switch {
                    "fit"=>W.Equip(vid,N(2),N(3),N(4,1,8)), "unfit"=>W.Unequip(vid,N(2),N(3)),
                    "fixcar"=>W.Repair(vid), "reloadcar"=>W.RefillAmmo(vid), "armor"=>W.RefillArmor(vid),
                    _=>W.RemoveArmor(vid,N(2,1,65535)) };
                GameLogger.Info("WORKSHOP",action.Message);
                return Workshop(vid,action.Message);
            case "overview": return $"特技 {NativeSkillService.All.Count} 条　物品 {NativeItemCatalog.Entries.Count()} 条　地图 {Map.Maps.Count} 条\n选择分类查看 ROM 数据，包含未持有物品。";
            case "exchange":
                int position=N(1,0,3), active=N(2,1,9)-1, spare=N(3,10,20)-1;
                var who=Player.Read(position);
                if(who==null)return "队员不存在";
                var first=GetSkill(who.Id,active);
                var second=GetSkill(who.Id,spare);
                if(first.Id>76 || first.Uses>99) return "原版槽数据不支持交换";
                PutSkill(who.Id,active,second);
                PutSkill(who.Id,spare,first);
                (limits[who.Id,active],limits[who.Id,spare])=(limits[who.Id,spare],limits[who.Id,active]);
                return Skills(ctx,position,"已交换　");
            case "rest": return Result(Actions.Rest(ctx,N(1,1)));
            case "detail":
                int key=N(2);
                if(a[1]=="map") return Execute(ctx,["doors",a[2]]);
                if(a[1]=="skill" && NativeSkillService.Find(key) is {} info)
                    return $"#{info.Id}　{info.Name}\n等级参数 {info.Level}　基础次数 {info.Base}　成长间隔 {info.Step}\n入口行动 #{info.Action}　名称偏移 {info.Text}　标志 {info.Flag}\n原始记录 {info.Raw}";
                if(a[1]=="models" && NativeGame.Entity.Vehicle.VehicleEquipmentCatalog.Get(key) is {} model) return ModelDetails(model);
                var entry=NativeItemCatalog.Get(key);
                if(entry==null)return "目录无此记录";
                var data=NativeItemInfoService.Get(key);
                return $"{Item(key)}　{data.KindLabel}\n分类 {entry.Category}　价格 {entry.Price} G　标志 {entry.Flags}\n重量 {data.WeightHundredths/100.0:0.00} t　{data.RangeLabel}　{data.AttributeLabel}　{data.TraitLabel}";
            case "addbag": return Item(N(2))+"　"+Result(Actions.AddToBag(ctx,N(2),N(3,1,99)));
            case "addcar": return W.AddCargo(N(1,0,19),N(2),N(3,1,18)).Message;
            case "skills": return Skills(ctx,N(1,0,3));
            case "saveskill":
                int pos=N(1,0,3), index=N(3,0,TotalSlots-1);
                uint actor=(uint)N(2,0,8);
                if(Player.Read(pos)?.Id!=actor || GetSkill(actor,index)!=new BattleSkill((byte)N(4,0,255),(byte)N(5,0,255)))
                    return "队员或技能已变化，请重新读取。";
                byte skill=(byte)N(6,0,76), left=(byte)N(7,0,99), limit=(byte)N(8,0,99);
                if(skill!=0 && limit>0 && left>limit) return "剩余次数不能超过自定上限。";
                PutSkill(actor,index,new(skill,left));
                limits[actor,index]=skill==0?default:new(skill,limit);
                return Skills(ctx,pos,$"第 {index+1} 格已保存　");
            case "savebag":
                int category=N(1,0,3), cell=N(2), amount=N(5,0,255);
                var snapshot=NativeInventoryService.FromLiveRam();
                var current=(category switch {0=>snapshot.Recovery,1=>snapshot.Battle,2=>snapshot.Special,_=>snapshot.Equipment})[cell];
                if(current.ItemId!=N(3,1) || current.Quantity!=N(4)) return "库存已变化，请重新读取。";
                if(NativeInventoryService.SetQuantity(category,cell,amount)==null) return "保存失败。";
                return Bag(category,$"#{current.ItemId}　{current.Quantity} → {amount}");
            case "bag": return Bag(N(3,0,3));
            case "quantity": case "shortcut":
                var bag=NativeInventoryService.FromLiveRam();
                var items=N(3,0,3) switch {0=>bag.Recovery,1=>bag.Battle,2=>bag.Special,_=>bag.Equipment};
                int slot=N(4,0,items.Count-1);
                if(items[slot].ItemId!=N(1,1)) return "该格物品 ID 不匹配，请先读取分类。";
                if(op=="shortcut") return Done(N(3)==0 && slot<=36 && Shortcuts.TryRegisterRecoveryItem(N(5,0,5),slot));
                return Done(NativeInventoryService.SetQuantity(N(3),slot,N(2,1,99))!=null);
            case "item": return $"{Item(N(1))}　持有 {Actions.Count(N(1))}　满足数量 {N(2,1)}　{(Actions.Has(N(1),N(2))?"是":"否")}";
            case "give": case "take": return Result(Actions.ChangeItem(ctx,N(1,1,255),N(2,1,99)*(op=="give"?1:-1)));
            case "cars":
                var fleet=Vehicles.FieldVehicles(NativeGameMemory.ReadLiveRam());
                return fleet.Count==0 ? "队伍中没有驾驶或牵引的车辆。" : Table("当前车辆","",fleet.Select(v=>$"vehicle|{v.Id}\t#{v.Id}　{v.Name}　货舱 {v.UsedCapacity}/{v.Capacity}\t添加"));
            case "raw": case "byte": case "word": case "part": case "cargo":
            case "plan": case "restore": case "vrows":
            case "car": case "swap": case "register":
                var car=Vehicles.FieldVehicles(NativeGameMemory.ReadLiveRam()).FirstOrDefault(v=>v.Id==N(1,0,19));
                if(car==null)return "当前车辆不可用。";
                if(op=="plan" || op=="restore")
                {
                    var status=NativeChassisRestoration.Prepare(ctx,car.EquipmentSlots[0].Address-0x14,out var plan);
                    if (plan==null || !Actions.Ready) return status switch {
                        NativeChassisRestoration.Status.CargoFull => "货舱空间不足，无法还原底盘。",
                        NativeChassisRestoration.Status.AlreadyOriginal => "底盘已是原型。",
                        _ => "没有可用的底盘还原方案。"
                    };
                    if(op=="restore")return Done(plan.TryApply());
                    return $"费用 {plan.Price} G　孔位变化 {plan.ChangedHoles}　减重 {plan.WeightSaved}\n"+Lines(plan.Holes);
                }
                if(op=="vrows")return Lines(Shop.BuildVehicleSaleRows(car.Id).Select(r=>$"{r.Name}　{r.UnitPrice} G　{r.BlockReason}"));
                if(op=="raw")return Lines(car.EquipmentSlots.Select(e=>$"槽 {e.Slot}　{e.Label}　{Item(e.ItemId)}\n{Convert.ToHexString(e.Raw.ToArray())}"));
                if(op=="byte")return Done(Vehicles.SetByte(car.Id,N(2,0,8),N(3,0,19),N(4,0,255))!=null);
                if(op=="word")return Done(Vehicles.SetRawField(car.Id,N(2,0,8),N(3,0,9),N(4,0,65535))!=null);
                if(op=="part" || op=="cargo")
                {
                    if(N(4)!=0 && NativeItemCatalog.Get(N(4))==null)return "未知物品 ID";
                    return Done(Vehicles.SetItemId(car.Id,op=="part"?'E':'C',N(2,0,op=="part"?8:car.Cargo.Count-1),N(4))!=null);
                }
                if(op=="swap")return Done(Vehicles.SwapFieldCargo(car.Id,N(2,0,17),N(3,0,17)));
                if(op=="register")return Done(Shortcuts.TryRegisterVehicleCargoItem(N(4,0,5),car.Id,N(2,0,17)));
                return $"#{car.Id} {car.Name}　容量 {car.UsedCapacity}/{car.Capacity}\n"+
                    Lines(car.EquipmentSlots.Select((e,i)=>$"{i} {e.Label}　{Item(e.ItemId)}　状态 {e.Status}"))+"\n"+
                    Lines(car.CargoItems.Select(v=>$"货舱 {v.Slot}　{Item(v.ItemId)}"));
            case "here":
                var state=Map.Snapshot();
                return PlayerPosition(state.Location)+$"\n入口 {state.Location.Entrance}　最近入口 {Map.Nearest(state.Location)?.Id}　牵引 {state.Tow}　255 表示无车\n"+
                    Lines(state.Members.Select(m=>$"队员 {m.Position}　角色 {m.Actor}　车 {m.Vehicle}　{m.Point}　朝向 {m.Facing}"));
            case "doors":
                var map=Map.Find(N(1));
                if(map==null)return "地图不存在";
                return $"{map.Id}　{map.Code}　{map.Name}\n"+Lines(map.Entrances.Select(e=>
                    $"入口 {e.Id}　XYZ ({e.X}, {e.Y}, {e.Z})　{(Map.Verified(map.Id,e.Id)?"已验证":"未开放")}"));
            case "search": return Lines(Map.Maps.Where(m=>m.Name.Contains(a[4]) || m.Code.Contains(a[4],StringComparison.OrdinalIgnoreCase) || m.Id.ToString()==a[4]).Select(m=>$"{m.Id}　{m.Code}　{m.Name}　入口 {string.Join(',',m.Entrances.Select(e=>e.Id))}"));
            case "face":return Done(Map.Face((Map.Direction)N(3,0,3)));
            case "travel":case "park":
                if(!Map.Travel(ctx,N(1,1,362),N(2),op=="park"))return "拒绝传送。请核对已验证入口、当前地图和乘车状态。";
                return "原版正在切图。恢复行动后点当前队形核对落点。";
            case "shop":
                var stamps=Shop.GetStampProgress();
                return $"印章 {stamps.Total}　已领奖 {stamps.ClaimedCount}\n"+Lines(stamps.Rewards.Select(r=>$"{r.RequiredStamps}　{Item(r.ItemId)}　{r.Status}"));
            case "quote":
                var quote=Shop.QuoteSaleItem(N(3,1),N(4,1,99));
                return quote==null ? "无法出售" : $"{Item(quote.ItemId)}　单价 {quote.UnitPrice} G　合计 {quote.TotalPrice} G　印章 {quote.EarnedStamps}";
            case "rows":case "sell":case "stamp":
                var rows=Shop.BuildBagSaleRows(NativeInventoryService.FromLiveRam(),N(1,0,3));
                if(op=="rows")return Lines(rows.Select(r=>$"格 {r.Slot}　{Item(r.ItemId)} × {r.Quantity}　{r.UnitPrice} G　{r.BlockReason}"));
                var row=rows.FirstOrDefault(r=>r.Slot==N(2) && r.ItemId==N(3,1) && r.Sellable);
                if(row==null || N(4,1,99)>row.Quantity)return "无法出售，请检查格号、物品 ID 和数量。";
                var sale=Shop.SettleBatchSale([(row,N(4))],op=="stamp");
                return $"出售完成　+{sale.TotalPrice} G　当前印章 {sale.StampTotal}";
            case "seinfo": return SoundInfo();
            case "se": return SoundTest(ctx,a.Length>1?a[1]:"");
            case "sestop": return SoundStop(ctx);
            case "npc": return DialogueEvents.NpcInspector.Latest ?? "尚未记录交谈。关闭工具与 NPC 交谈，再按 F8。";
            case "glyph":return NativeGlyphMap.Decode(a[1].Split(' ',StringSplitOptions.RemoveEmptyEntries).Select(x=>Convert.ToUInt16(x,16)).ToArray());
            default:return "未知操作";
        }
    }
}
