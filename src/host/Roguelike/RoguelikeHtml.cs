using System.Text;
using MetalMax3.NativeGame;

namespace MetalMax3.Roguelike;

/// <summary>
/// 把 <see cref="RogueRunState"/> 渲染成 RmlUi 使用的 RML 片段（不带 &lt;rml&gt;/&lt;body&gt;）。
/// RmlUi 窗口只负责把片段塞进挂载点和代理 data-roguelike 点击；所有显示文本都来自宿主。
/// </summary>
internal static class RoguelikeHtml
{
    internal const int WaitTimeoutSeconds = 90;

    internal static string Build(
        RogueRunState? run,
        RogueProfile profile,
        bool atTitle,
        bool setupMode,
        string selectedRoleId,
        string selectedVehicleId,
        string? status,
        bool statusError)
    {
        var sb = new StringBuilder(24576);
        sb.Append("<div class=\"rl-shell\">");
        AppendTopbar(sb, run, profile, atTitle, setupMode);
        sb.Append("<div class=\"rl-body\">");
        AppendSidebar(sb, run, profile, atTitle, setupMode, selectedRoleId, selectedVehicleId);
        sb.Append("<div class=\"rl-main\">");
        if (!string.IsNullOrEmpty(status)) AppendStatus(sb, status!, statusError);

        if (atTitle)
        {
            if (setupMode) AppendSetup(sb, run, selectedRoleId, selectedVehicleId);
            else AppendTitle(sb, run);
        }
        else if (run != null)
        {
            AppendRunMain(sb, run);
        }
        else
        {
            AppendTitle(sb, run);
        }

        sb.Append("<div class=\"rl-foot rl-muted\">独立存档 saves/roguelike；不会写入原版存档。战斗与敌群数据来自当前加载的《重装机兵 3》ROM。</div>");
        sb.Append("</div></div></div>");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ 外壳

    private static void AppendTopbar(StringBuilder sb, RogueRunState? run, RogueProfile profile, bool atTitle, bool setupMode)
    {
        sb.Append("<div class=\"rl-topbar\">");
        sb.Append("<div class=\"rl-brand\"><span class=\"rl-brand-mark\">MM3</span><span>肉鸽远征</span><span class=\"rl-brand-sub\">ROGUELIKE EXPEDITION</span></div>");
        sb.Append("<div class=\"rl-resources\">");
        if (run != null && !atTitle)
        {
            sb.Append(Chip("金币", run.Gold.ToString(), "rl-gold"));
            sb.Append(Chip("进度", RogueContent.StageLabel(run.Stage)));
            sb.Append(Chip("火力", RogueContent.FirepowerFor(run).ToString(), "rl-gold"));
            sb.Append(Chip("装甲", RogueContent.ArmorFor(run).ToString() + "%", "rl-armor"));
        }
        else if (setupMode)
        {
            sb.Append(Chip("状态", "新远征整备"));
            sb.Append(Chip("通关", profile.Victories.ToString()));
        }
        else
        {
            sb.Append(Chip("最高记录", profile.Runs <= 0 ? "尚未出发" : RogueContent.StageLabel(Math.Max(1, profile.BestStage))));
            sb.Append(Chip("通关", profile.Victories.ToString()));
        }
        sb.Append(Button("关闭", "close", "rl-btn rl-btn-ghost rl-btn-small"));
        sb.Append("</div></div>");
    }

    private static void AppendSidebar(
        StringBuilder sb,
        RogueRunState? run,
        RogueProfile profile,
        bool atTitle,
        bool setupMode,
        string selectedRoleId,
        string selectedVehicleId)
    {
        sb.Append("<div class=\"rl-side\">");
        if (run != null && !atTitle)
        {
            AppendDossier(sb, run);
            AppendEquipment(sb, run);
            AppendInventory(sb, run);
            AppendTrail(sb, run);
        }
        else if (setupMode)
        {
            AppendSetupPreview(sb, selectedRoleId, selectedVehicleId);
            AppendProfilePanel(sb, profile);
        }
        else
        {
            AppendProfilePanel(sb, profile);
            AppendRules(sb);
        }
        sb.Append("</div>");
    }

    private static void AppendFooter(StringBuilder sb)
    {
        // 页脚在 Build 内统一追加；保留空方法方便之后放快捷键提示。
    }

    // ------------------------------------------------------------------ 标题 / 设置

    private static void AppendTitle(StringBuilder sb, RogueRunState? run)
    {
        AppendHero(
            sb,
            "ROGUELIKE EXPEDITION",
            "肉鸽远征",
            "驶入九站废土，在每一次出发里重写结局。原版回合战斗、图鉴敌群、战车火力与悬赏金，被重新装进一段只属于你的远征。",
            Tag("九站征途") + Tag("原版战斗") + Tag("图鉴敌群") + Tag("独立存档"));

        sb.Append("<div class=\"rl-panel\">");
        if (run != null && !run.Finished)
        {
            var role = RogueContent.Role(run.RoleId);
            var vehicle = RogueContent.Vehicle(run.VehicleId);
            sb.Append("<div class=\"rl-panel-title\">正在进行的远征</div>");
            AppendStat(sb, "猎手", role.Name + " · " + role.Callsign);
            AppendStat(sb, "战车", vehicle.Name);
            AppendStat(sb, "当前进度", RogueContent.StageLabel(run.Stage) + " · " + RogueContent.ActName(run.Stage));
            AppendStat(sb, "持有金币", run.Gold.ToString(), "rl-gold");
            sb.Append("<div class=\"rl-actions\">");
            sb.Append(Button("继续远征 · " + RogueContent.StageLabel(run.Stage), "continue", "rl-btn rl-btn-primary"));
            sb.Append(Button("开始新远征", "new_run", "rl-btn rl-btn-ghost"));
            sb.Append(Button("关闭面板", "close", "rl-btn rl-btn-ghost"));
            sb.Append("</div>");
        }
        else
        {
            sb.Append("<div class=\"rl-panel-title\">新的征途</div>");
            if (run != null && run.Finished)
                sb.Append("<div class=\"rl-item-desc\">上一次远征已经结束，战绩已记入远征档案。重新选择猎手与战车，再出发吧。</div>");
            else
                sb.Append("<div class=\"rl-item-desc\">从三位猎手与三辆战车中选出你的起点。战斗沿用原版系统，敌群由当前图鉴实时生成；每一次路线选择都会改变下一场遭遇。</div>");
            sb.Append("<div class=\"rl-actions\">");
            sb.Append(Button("开始新远征", "new_run", "rl-btn rl-btn-primary"));
            sb.Append(Button("关闭面板", "close", "rl-btn rl-btn-ghost"));
            sb.Append("</div>");
        }
        sb.Append("</div>");

        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">出发前须知</div><div class=\"rl-list\">");
        AppendRuleItem(sb, "九站征途", "每一站从遭遇战、精英战、特殊事件、流浪商店与休整营地里选择一条路；第 3、6、9 站为首领战，击破第 9 站首领即通关。");
        AppendRuleItem(sb, "原版战斗", "点击出击后，肉鸽面板会暂时收起。回到原版大世界，在可遇敌的野外行走，下一场随机遇敌会替换成当前敌群；" + WaitTimeoutSeconds + " 秒内没有进入战斗会自动取消并返回准备界面。");
        AppendRuleItem(sb, "战车火力", "火力决定开场炮击的伤害，装甲减伤抵消敌方攻击，悬赏与幸运提高金币收益；武器与装备可以在商店购买，也会从精英、首领与事件中掉落。");
        sb.Append("</div></div>");
    }

    private static void AppendSetup(StringBuilder sb, RogueRunState? run, string selectedRoleId, string selectedVehicleId)
    {
        AppendHero(
            sb,
            "组建远征队",
            "选一位猎手，挑一辆战车",
            "猎手带来初始补给与被动特长，战车决定初始火力与防护。角色与战车只决定起点，武器、装备和金币会在九站征途中逐步累积。",
            Tag("初始金币 " + RogueContent.BaseStartingGold) + Tag("九站征途") + Tag("原版战斗"));

        var roleDef = RogueContent.Role(selectedRoleId);
        var vehicleDef = RogueContent.Vehicle(selectedVehicleId);

        sb.Append("<div class=\"rl-panel-title\">选择猎手 <span class=\"rl-muted\">· 点击切换</span></div>");
        sb.Append("<div class=\"rl-grid\">");
        foreach (var role in RogueContent.Roles)
        {
            bool selected = role.Id == roleDef.Id;
            string desc = role.Description + " 初始：" + StartItemSummary(role) + "。";
            AppendChoiceCard(
                sb,
                role.Icon,
                role.Name + " · " + role.Callsign,
                desc,
                (selected ? "已选择 · " : "") + role.Trait,
                "select_role:" + role.Id,
                selected ? "rl-active" : "",
                selected ? "rl-good" : "");
        }
        sb.Append("</div>");

        sb.Append("<div class=\"rl-panel-title\">选择战车</div>");
        sb.Append("<div class=\"rl-grid\">");
        foreach (var vehicle in RogueContent.Vehicles)
        {
            bool selected = vehicle.Id == vehicleDef.Id;
            string tag = (selected ? "已选择 · " : "") + "火力 +" + vehicle.Firepower + " · 装甲减伤 +" + vehicle.ArmorPercent + "%"
                         + (vehicle.BountyPercent > 0 ? " · 赏金 +" + vehicle.BountyPercent + "%" : "");
            AppendChoiceCard(
                sb,
                vehicle.Icon,
                vehicle.Name,
                vehicle.Tagline + "：" + vehicle.Description,
                tag,
                "select_vehicle:" + vehicle.Id,
                selected ? "rl-active" : "",
                selected ? "rl-good" : "");
        }
        sb.Append("</div>");

        var preview = BuildPreview(roleDef, vehicleDef);
        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">出发配置</div>");
        AppendStat(sb, "猎手", roleDef.Name + " · " + roleDef.Callsign);
        AppendStat(sb, "战车", vehicleDef.Name);
        AppendStat(sb, "初始火力", preview.Firepower.ToString(), "rl-gold");
        AppendStat(sb, "初始装甲减伤", preview.Armor + "% / " + RogueContent.ArmorCap + "%", "rl-armor");
        AppendBar(sb, "rl-armor", preview.Armor * 100 / RogueContent.ArmorCap);
        AppendStat(sb, "初始赏金加成", preview.Bounty + "%");
        AppendStat(sb, "初始商店折扣", preview.Discount + "%");
        AppendStat(sb, "初始金币", RogueContent.BaseStartingGold.ToString(), "rl-gold");
        sb.Append("<div class=\"rl-item-desc\">初始携带：").Append(E(StartItemSummary(roleDef))).Append("</div>");
        if (run != null && !run.Finished)
            sb.Append("<div class=\"rl-note rl-warn\"><span class=\"rl-note-label\">注意</span><span>已有进行中的远征。出发后将覆盖当前远征进度，原版存档不受影响。</span></div>");
        sb.Append("<div class=\"rl-actions\">");
        sb.Append(Button("出发 · 开始新远征", "start_run", "rl-btn rl-btn-primary"));
        sb.Append(Button(run != null && !run.Finished ? "返回标题" : "返回", "to_title", "rl-btn rl-btn-ghost"));
        sb.Append("</div></div>");
    }

    private readonly record struct SetupPreview(int Firepower, int Armor, int Bounty, int Discount);

    private static SetupPreview BuildPreview(RogueRoleDef role, RogueVehicleDef vehicle)
    {
        int firepower = vehicle.Firepower;
        int armor = vehicle.ArmorPercent + role.ArmorPercent;
        int bounty = role.BountyPercent + vehicle.BountyPercent;
        var gear = RogueContent.Item(role.StartEquipment);
        if (gear != null)
        {
            firepower += gear.Firepower;
            armor += gear.ArmorPercent;
            bounty += gear.BountyPercent;
        }
        return new SetupPreview(firepower, Math.Clamp(armor, 0, RogueContent.ArmorCap), bounty, role.DiscountPercent);
    }

    // ------------------------------------------------------------------ 主界面分发

    private static void AppendRunMain(StringBuilder sb, RogueRunState state)
    {
        switch (state.Phase)
        {
            case RoguePhase.Routes:
                AppendRoutes(sb, state);
                break;
            case RoguePhase.BattlePrep:
                AppendBattlePrep(sb, state);
                break;
            case RoguePhase.BattleWaiting:
                AppendBattleWaiting(sb, state);
                break;
            case RoguePhase.Event:
                AppendEvent(sb, state);
                break;
            case RoguePhase.EventResult:
                AppendEventResult(sb, state);
                break;
            case RoguePhase.Shop:
                AppendShop(sb, state);
                break;
            case RoguePhase.Rest:
                AppendRest(sb, state);
                break;
            case RoguePhase.RestResult:
                AppendRestResult(sb, state);
                break;
            case RoguePhase.Result:
                AppendBattleResult(sb, state);
                break;
            case RoguePhase.RunOver:
                AppendRunOver(sb, state);
                break;
            case RoguePhase.Victory:
                AppendVictory(sb, state);
                break;
            default:
                AppendHero(sb, "肉鸽远征", "远征状态已更新", "请选择一个行动，或返回标题重新出发。", Tag(RogueContent.StageLabel(state.Stage)));
                AppendActions(sb, Button("返回标题", "to_title", "rl-btn rl-btn-ghost"));
                break;
        }
    }

    private static void AppendRoutes(StringBuilder sb, RogueRunState state)
    {
        AppendHero(
            sb,
            "路线选择 · " + RogueContent.StageLabel(state.Stage),
            "选择下一站",
            "每一条岔路都通向不同的考验。首领区就在前方，但补给与装备同样重要——下一站，由你决定。",
            Tag(RogueContent.ActName(state.Stage)) + Tag("首领：" + RogueContent.StageLabel(NextBossStage(state.Stage)) + " 后") + Tag("金币 " + state.Gold));

        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">岔路情报 <span class=\"rl-muted\">三选一，选定后必须完成该站</span></div>");
        if (state.RouteChoices.Count == 0)
        {
            sb.Append("<div class=\"rl-item-desc\">没有可选的路线。请返回标题后重新开始远征。</div>");
            AppendActions(sb, Button("返回标题", "to_title", "rl-btn rl-btn-ghost"));
            sb.Append("</div>");
            return;
        }
        if (state.PendingSmoke > 0)
            sb.Append("<div class=\"rl-note rl-good\"><span class=\"rl-note-label\">烟幕</span><span>已备好烟幕弹 ×").Append(state.PendingSmoke).Append("：下一场战斗每个敌群各少 1 名敌人（每群至少保留 1 名），以下敌群组合已按生效后的数量显示。</span></div>");
        sb.Append("<div class=\"rl-grid\">");
        for (int i = 0; i < state.RouteChoices.Count; i++)
        {
            var room = state.RouteChoices[i];
            string desc = room.Subtitle;
            if (room.Encounter != null)
            {
                string comp = Composition(room.Encounter, state.PendingSmoke);
                if (!string.IsNullOrEmpty(comp)) desc = (string.IsNullOrEmpty(desc) ? "" : desc + " ") + "敌群：" + comp + "。";
            }
            if (!string.IsNullOrEmpty(desc) && !desc.EndsWith('。') && !desc.EndsWith('！') && !desc.EndsWith('？') && !desc.EndsWith('.')) desc += "。";
            string icon = string.IsNullOrWhiteSpace(room.Icon) ? KindIcon(room.Kind) : room.Icon;
            AppendChoiceCard(
                sb,
                icon,
                string.IsNullOrWhiteSpace(room.Title) ? RogueContent.KindDisplay(room.Kind) : room.Title,
                desc,
                room.Tag + " · 第 " + state.Stage + " 站",
                "choose_room:" + i,
                room.Kind == RogueRoomKind.Boss ? "rl-danger-card" : "",
                room.Kind == RogueRoomKind.Boss ? "rl-danger" : room.Kind == RogueRoomKind.Elite ? "rl-warn" : "");
        }
        sb.Append("</div>");
        sb.Append("<div class=\"rl-item-desc\">点击一张卡片即进入该站。战斗站会先进入出击准备界面，确认敌群后再出击。</div>");
        sb.Append("</div>");
    }

    private static void AppendBattlePrep(StringBuilder sb, RogueRunState state)
    {
        var enc = state.CurrentEncounter;
        if (enc == null)
        {
            AppendHero(sb, "出击准备", "没有待出击的敌群", "返回路线选择，重新决定下一站。", Tag(RogueContent.StageLabel(state.Stage)));
            AppendActions(sb, Button("返回路线选择", "back_to_map", "rl-btn rl-btn-primary"));
            return;
        }

        var room = state.CurrentRoom;
        string kind = RogueContent.KindDisplay(room?.Kind ?? (enc.Boss ? RogueRoomKind.Boss : enc.Elite ? RogueRoomKind.Elite : RogueRoomKind.Battle));
        var groups = RogueContent.EffectiveGroups(enc, state.PendingSmoke);
        int total = groups.Sum(g => g.Count);
        string intro = enc.Boss
            ? "首领就在前方。击破它，通往下一幕的道路才会打开；但先看清它的数值与随从，再决定用什么姿态迎战。"
            : enc.Elite
                ? "精英敌群的队长比普通敌人更难缠，击破后大概率掉落武器或装备与补给。"
                : "这些敌群来自当前图鉴。确认编队、火力与装甲后，把战斗交给原版系统。";
        AppendHero(
            sb,
            kind + " · " + RogueContent.StageLabel(state.Stage),
            enc.Title,
            intro,
            Tag(RogueContent.ActName(state.Stage)) + Tag("共 " + total + " 名敌人") + Tag("基础赏金 " + enc.BaseGold, enc.Boss ? "rl-danger" : ""));

        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">敌群情报 <span class=\"rl-muted\">来自图鉴，按原版编队生成</span></div>");
        if (state.PendingSmoke > 0)
            sb.Append("<div class=\"rl-note rl-good\"><span class=\"rl-note-label\">烟幕生效</span><span>烟幕弹 ×").Append(state.PendingSmoke).Append(" 已计入以下编队：每个敌群各少 1 名敌人。</span></div>");
        sb.Append("<div class=\"rl-list\">");
        foreach (var group in groups)
        {
            var info = NativeEncounterCatalog.GetEnemy(group.MonsterId);
            string name = RogueContent.EnemyName(group.MonsterId);
            sb.Append("<div class=\"rl-offer\">");
            sb.Append("<div class=\"rl-row\"><span class=\"rl-item-title\">").Append(E(name)).Append(" <span class=\"rl-muted\">×").Append(group.Count).Append("</span></span>");
            if (info != null) sb.Append("<span class=\"rl-tag\">Lv ").Append(info.Level).Append("</span>");
            sb.Append("</div>");
            if (info != null)
            {
                sb.Append("<div class=\"rl-item-desc\">生命 ").Append(info.Hp)
                    .Append(" · 攻击 ").Append(info.Attack)
                    .Append(" · 防御 ").Append(info.Defense)
                    .Append(" · 击破赏金 ").Append(info.Money).Append("</div>");
            }
            else
            {
                sb.Append("<div class=\"rl-item-desc\">图鉴中没有编号 ").Append(group.MonsterId).Append(" 的数据；仍会尝试按原版编队生成。</div>");
            }
            sb.Append("</div>");
        }
        sb.Append("</div>");
        if (!enc.Boss && !enc.Elite)
            sb.Append("<div class=\"rl-item-desc\">普通遭遇的敌群可能随幕数增加而变得更多、更强；出击前可以返回路线选择改走其它房间。</div>");
        else
            sb.Append("<div class=\"rl-item-desc\">首领战与精英战的敌群固定，不会因返回路线选择而改变；如需调整，请先在左侧使用道具或更换装备。</div>");
        sb.Append("</div>");

        int firepower = RogueContent.FirepowerFor(state);
        int armor = RogueContent.ArmorFor(state);
        int bombard = RogueContent.BombardDamageFor(state);
        int bounty = RogueContent.BountyPercentFor(state);
        int fortune = 50 * Math.Max(0, state.PendingFortune);
        int discount = RogueContent.DiscountPercentFor(state);
        int expectedGold = EstimateGold(enc.BaseGold, state);
        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">战车战术面板</div>");
        AppendStatBar(sb, "火力", firepower.ToString(), "rl-gold", Math.Min(100, Math.Max(0, firepower) * 5));
        AppendStatBar(sb, "装甲减伤", armor + "% / " + RogueContent.ArmorCap + "%", "rl-armor", armor * 100 / RogueContent.ArmorCap);
        AppendStat(sb, "开场炮击", "每名敌人 -" + bombard + " HP（至少保留 1 HP）", "rl-gold");
        AppendStat(sb, "战斗金币加成", "+" + bounty + "% 赏金" + (fortune > 0 ? " · +" + fortune + "% 幸运" : ""));
        if (discount > 0) AppendStat(sb, "商店折扣", "-" + discount + "%");
        AppendStat(sb, "预计胜利金币", expectedGold + "（基础 " + enc.BaseGold + "）", "rl-gold");
        string pending = PendingSummary(state);
        if (!string.IsNullOrEmpty(pending))
            sb.Append("<div class=\"rl-note rl-good\"><span class=\"rl-note-label\">已生效</span><span>").Append(E(pending)).Append("</span></div>");
        if (state.PendingScanner > 0)
            sb.Append("<div class=\"rl-note rl-good\"><span class=\"rl-note-label\">扫描仪</span><span>拾荒扫描仪 ×").Append(state.PendingScanner).Append("：胜利后必定额外掉落一件武器或装备。</span></div>");
        sb.Append("<div class=\"rl-item-desc\">开场炮击由宿主在原版战斗开始前施加，不会直接击倒敌人；之后全部由原版战斗系统结算。左侧背包可在出击前使用消耗品、更换武器与装备。</div>");
        sb.Append("</div>");

        sb.Append("<div class=\"rl-note\"><span class=\"rl-note-label\">出击提示</span><span>点击出击后，肉鸽面板会暂时收起并回到原版大世界。请在可遇敌的野外行走，下一场随机遇敌会替换为当前敌群；").Append(WaitTimeoutSeconds).Append(" 秒内没有进入战斗会自动取消并返回这里。战斗结束（胜利或战败）后会自动展开肉鸽界面结算。</span></div>");
        AppendActions(
            sb,
            Button(enc.Boss ? "出击 · 挑战首领" : "出击 · 进入原版战斗", "engage", "rl-btn rl-btn-primary"),
            Button("返回路线选择", "back_to_map", "rl-btn rl-btn-ghost"));
    }

    private static void AppendBattleWaiting(StringBuilder sb, RogueRunState state)
    {
        var enc = state.CurrentEncounter;
        AppendHero(
            sb,
            "等待原版遇敌",
            enc?.Title ?? "遇敌信号已发出",
            "遇敌请求已就绪，正在等待原版大世界触发下一场随机遇敌。面板开着时原版只屏蔽大世界按键、模拟仍在运行，但请在关闭面板后移动到野外，遇敌才会开始。",
            Tag(RogueContent.StageLabel(state.Stage)) + Tag("等待触发"));

        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">如何进入战斗</div><div class=\"rl-list\">");
        AppendRuleItem(sb, "关闭面板并回到大世界", "按右上角「关闭」或 Esc 收起肉鸽界面，原版游戏会继续运行。");
        AppendRuleItem(sb, "在野外行走", "下一场随机遇敌会被替换成当前肉鸽敌群。请在可遇敌的野外区域移动；城镇、菜单里不会触发。");
        AppendRuleItem(sb, "取消等待", "如果暂时不想出战，点击下方「取消本次出击」可撤回尚未被原版流程取走的遇敌请求。");
        sb.Append("</div>");
        AppendActions(
            sb,
            Button("取消本次出击 · 返回准备", "cancel_engage", "rl-btn rl-btn-primary"),
            Button("关闭面板 · 继续等待", "close", "rl-btn rl-btn-ghost"));
        sb.Append("</div>");
    }

    private static void AppendEvent(StringBuilder sb, RogueRunState state)
    {
        var def = RogueContent.Event(state.CurrentEventId);
        if (def == null)
        {
            AppendHero(sb, "特殊事件 · " + RogueContent.StageLabel(state.Stage), "风沙中的插曲", "这里没有可处理的事件，继续前进吧。", Tag("事件"));
            AppendActions(sb, Button("继续前进", "advance", "rl-btn rl-btn-primary"));
            return;
        }

        AppendHero(sb, "特殊事件 · " + RogueContent.StageLabel(state.Stage), def.Title, def.Text, Tag("事件") + Tag(RogueContent.ActName(state.Stage)));
        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">你的选择 <span class=\"rl-muted\">· 选定后立即生效</span></div><div class=\"rl-grid\">");
        for (int i = 0; i < def.ChoiceLabels.Length; i++)
        {
            string label = def.ChoiceLabels[i];
            string hint = i < def.ChoiceHints.Length ? def.ChoiceHints[i] : "";
            AppendChoiceCard(sb, "择", label, hint, "事件选项 " + (i + 1), "event_choice:" + i);
        }
        sb.Append("</div>");
        if (def.ChoiceLabels.Length == 0) sb.Append("<div class=\"rl-item-desc\">没有可选回应。</div>");
        sb.Append("<div class=\"rl-item-desc\">事件结果有可能消耗金币或道具，也有可能直接强化战车。选择前请留意左侧背包与当前金币。</div>");
        sb.Append("</div>");
    }

    private static void AppendEventResult(StringBuilder sb, RogueRunState state)
    {
        var def = RogueContent.Event(state.CurrentEventId);
        AppendHero(
            sb,
            "事件结果 · " + RogueContent.StageLabel(state.Stage),
            def?.Title ?? "事件结果",
            "你的决定已经在废土上留下了痕迹。",
            Tag("事件") + Tag("金币 " + state.Gold));
        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">发生了什么</div>");
        AppendLines(sb, state.EventOutcome.Count > 0 ? state.EventOutcome : new List<string> { "风沙吹散了脚印，什么也没有发生。" });
        sb.Append("<div class=\"rl-actions\">").Append(Button("继续前进", "advance", "rl-btn rl-btn-primary")).Append("</div></div>");
    }

    private static void AppendShop(StringBuilder sb, RogueRunState state)
    {
        int discount = RogueContent.DiscountPercentFor(state);
        AppendHero(
            sb,
            "流浪商店 · " + RogueContent.StageLabel(state.Stage),
            "把废铁换成继续活下去的资本",
            "商店只在这里停靠一次。武器和装备会一直留在背包里，消耗品则会在战斗前生效；金币不够时，也许该先考虑下一站。",
            Tag("金币 " + state.Gold, "rl-gold") + Tag(discount > 0 ? "机师折扣 -" + discount + "%" : "明码标价") + Tag(RogueContent.ActName(state.Stage)));

        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">今日货架 <span class=\"rl-muted\">· 每件限购一次</span></div>");
        if (state.ShopOffers.Count == 0)
        {
            sb.Append("<div class=\"rl-item-desc\">货架已经空了。</div>");
        }
        else
        {
            sb.Append("<div class=\"rl-list\">");
            for (int i = 0; i < state.ShopOffers.Count; i++)
            {
                var offer = state.ShopOffers[i];
                var def = RogueContent.Item(offer.ItemId);
                if (def == null) continue;
                bool affordable = state.Gold >= offer.Price;
                sb.Append("<div class=\"rl-offer").Append(offer.Sold ? " rl-sold" : "").Append("\">");
                sb.Append("<div class=\"rl-row\"><span class=\"rl-item-title\">").Append(E(def.Name)).Append("</span>");
                sb.Append("<span class=\"rl-tag\">").Append(E(ItemKindDisplay(def.Kind))).Append("</span>");
                if (offer.Sold)
                    sb.Append("<span class=\"rl-tag rl-good\">已售出</span>");
                else
                    sb.Append("<span class=\"rl-gold\">").Append(offer.Price).Append(" 金币</span>");
                sb.Append("</div>");
                sb.Append("<div class=\"rl-item-desc\">").Append(E(def.Description)).Append("</div>");
                if (!offer.Sold)
                {
                    string label = affordable ? "购买 · " + offer.Price + " 金币" : "金币不足 · 需要 " + offer.Price;
                    sb.Append("<div class=\"rl-actions\">").Append(Button(label, "buy:" + i, "rl-btn rl-btn-small", !affordable)).Append("</div>");
                }
                sb.Append("</div>");
            }
            sb.Append("</div>");
        }
        sb.Append("</div>");

        int armor = RogueContent.ArmorFor(state);
        int repairAdded = Math.Min(RogueContent.ShopRepairAmount, RogueContent.ArmorCap - armor);
        bool canRepair = armor < RogueContent.ArmorCap && state.Gold >= RogueContent.ShopRepairPrice;
        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">战车检修</div>");
        AppendStatBar(sb, "装甲减伤", armor + "% / " + RogueContent.ArmorCap + "%", "rl-armor", armor * 100 / RogueContent.ArmorCap);
        AppendStat(sb, "检修效果", repairAdded > 0 ? "装甲减伤 +" + repairAdded + "%" : "装甲减伤已达上限", "rl-armor");
        AppendStat(sb, "检修费用", RogueContent.ShopRepairPrice.ToString(), "rl-gold");
        sb.Append("<div class=\"rl-item-desc\">每次检修最多恢复 ").Append(RogueContent.ShopRepairAmount).Append(" 点装甲减伤，不会超过 ").Append(RogueContent.ArmorCap).Append("% 上限。若只差少量点数，请自行权衡金币。</div>");
        string repairLabel = armor >= RogueContent.ArmorCap ? "装甲已满" : state.Gold < RogueContent.ShopRepairPrice ? "金币不足 · 需要 " + RogueContent.ShopRepairPrice : "检修 · " + RogueContent.ShopRepairPrice + " 金币";
        sb.Append("<div class=\"rl-actions\">").Append(Button(repairLabel, "shop_repair", "rl-btn rl-btn-small", !canRepair)).Append("</div>");
        sb.Append("</div>");

        AppendActions(sb, Button("离开商店 · 继续前进", "advance", "rl-btn rl-btn-primary"));
    }

    private static readonly (string Icon, string Title, string Desc, string Tag)[] RestChoices =
    {
        ("修", "加固装甲", "修复装甲接缝，装甲减伤 +" + RogueContent.RestHealAmount + "%（不会超过 " + RogueContent.ArmorCap + "% 上限；已满时只做例行检查）。", "整备 · 防护"),
        ("炮", "调校火力", "重新校准炮管与冷却回路，永久火力 +1。火力同时提高开场炮击伤害。", "整备 · 成长"),
        ("箱", "翻找补给", "在旧补给箱里翻找可用的消耗品，随机获得一种 ×1。", "整备 · 补给"),
    };

    private static void AppendRest(StringBuilder sb, RogueRunState state)
    {
        AppendHero(
            sb,
            "休整营地 · " + RogueContent.StageLabel(state.Stage),
            "在下一场战斗前喘口气",
            "这里没有敌人，只有一次整备机会。加固装甲、调校火力，或者翻找可能用得上的补给——三选一，立即生效。",
            Tag("休整") + Tag(RogueContent.ActName(state.Stage)) + Tag("金币 " + state.Gold));
        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">选择整备项目 <span class=\"rl-muted\">· 三选一</span></div><div class=\"rl-grid\">");
        for (int i = 0; i < RestChoices.Length; i++)
        {
            var choice = RestChoices[i];
            AppendChoiceCard(sb, choice.Icon, choice.Title, choice.Desc, choice.Tag, "rest:" + i);
        }
        sb.Append("</div><div class=\"rl-item-desc\">整备完成后本日营地就会关闭，所以请只选一项最适合当前战车的整备。</div></div>");
    }

    private static void AppendRestResult(StringBuilder sb, RogueRunState state)
    {
        AppendHero(
            sb,
            "休整完成 · " + RogueContent.StageLabel(state.Stage),
            "战车重新发动",
            "营地被你甩在了后视镜里。前路还长，检查一下状态再继续。",
            Tag("休整") + Tag("金币 " + state.Gold));
        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">整备结果</div>");
        AppendLines(sb, new List<string> { state.RestOutcome ?? "你短暂休息了一会儿，重新发动战车。" });
        AppendStat(sb, "当前火力", RogueContent.FirepowerFor(state).ToString(), "rl-gold");
        AppendStat(sb, "当前装甲减伤", RogueContent.ArmorFor(state) + "% / " + RogueContent.ArmorCap + "%", "rl-armor");
        sb.Append("<div class=\"rl-actions\">").Append(Button("继续前进", "advance", "rl-btn rl-btn-primary")).Append("</div></div>");
    }

    private static void AppendBattleResult(StringBuilder sb, RogueRunState state)
    {
        var result = state.Result;
        if (result == null)
        {
            AppendHero(sb, "战斗结算", "正在整理战报", "请选择继续前进。", Tag(RogueContent.StageLabel(state.Stage)));
            AppendActions(sb, Button("继续前进", "advance", "rl-btn rl-btn-primary"));
            return;
        }

        string kicker = (result.Boss ? "首领击破" : result.Elite ? "精英击破" : "遭遇战胜利") + " · " + RogueContent.StageLabel(result.Stage);
        AppendHero(
            sb,
            kicker,
            result.Title,
            result.Boss
                ? "强敌倒下了。战后清点战利品，下一幕的荒原正在前方等待。"
                : result.Elite
                    ? "精英敌群被清扫干净。战车重新挂上挡位，继续向前。"
                    : "又一场胜利。清点战利品，然后选择下一站。",
            Tag("胜利", "rl-good") + Tag("击杀 " + result.EnemyDefeated + " / " + result.EnemyTotal) + Tag("金币 +" + result.Gold, "rl-gold"));

        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">战报</div>");
        AppendLines(sb, result.Lines);
        AppendStat(sb, "我方存活", result.PartyAlive + " / " + result.PartyTotal);
        AppendStat(sb, "击破敌人", result.EnemyDefeated + " / " + result.EnemyTotal);
        AppendStat(sb, "本场金币", "+" + result.Gold, "rl-gold");
        sb.Append("</div>");

        if (result.Boss && state.Stage < RogueContent.FinalStage)
            sb.Append("<div class=\"rl-note rl-good\"><span class=\"rl-note-label\">道路开启</span><span>第 ").Append(state.Stage).Append(" 站的首领已被击破，下一幕的路线即将展开。</span></div>");
        else if (state.Stage >= RogueContent.FinalStage)
            sb.Append("<div class=\"rl-note rl-good\"><span class=\"rl-note-label\">最后的首领</span><span>点击下方按钮完成远征，战绩将写入远征档案。</span></div>");
        else
            sb.Append("<div class=\"rl-note\"><span class=\"rl-note-label\">下一步</span><span>点击下方按钮前往第 ").Append(state.Stage + 1).Append(" 站，新的路线会立即生成。</span></div>");

        string label = state.Stage >= RogueContent.FinalStage ? "完成远征 · 返回结算" : "继续前进 · 前往第 " + (state.Stage + 1) + " 站";
        AppendActions(sb, Button(label, "advance", "rl-btn rl-btn-primary"));
    }

    private static void AppendRunOver(StringBuilder sb, RogueRunState state)
    {
        var result = state.Result;
        AppendHero(
            sb,
            "远征中止",
            "战车停下了",
            "废土不会为谁停下，但这一次的路线、战利品与击破数都会留在远征档案里。下一次出发，你会走得更远。",
            Tag("第 " + state.Stage + " 站") + Tag("击破 " + state.Kills) + Tag("首领 " + state.BossKills, state.BossKills > 0 ? "rl-danger" : ""));

        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">最后一份战报</div>");
        if (result != null) AppendLines(sb, result.Lines);
        else AppendLines(sb, new List<string> { "战车在废土上停下了。" });
        AppendStat(sb, "止步", "第 " + state.Stage + " / " + RogueContent.FinalStage + " 站 · " + RogueContent.ActName(state.Stage));
        AppendStat(sb, "经历战斗", state.Battles.ToString());
        AppendStat(sb, "累计击破", state.Kills.ToString());
        AppendStat(sb, "累计金币", state.GoldEarned.ToString(), "rl-gold");
        AppendStat(sb, "剩余金币", state.Gold.ToString(), "rl-gold");
        sb.Append("</div>");

        AppendActions(
            sb,
            Button("重整旗鼓 · 新远征", "new_run", "rl-btn rl-btn-primary"),
            Button("返回标题", "to_title", "rl-btn rl-btn-ghost"));
    }

    private static void AppendVictory(StringBuilder sb, RogueRunState state)
    {
        AppendHero(
            sb,
            "远征通关",
            "九站尽头的归途",
            "最后的首领倒下了。废土的风里，终于有了归途的方向。这一趟远征，到此画上句号。",
            Tag("通关", "rl-good") + Tag("击破首领 " + state.BossKills, "rl-danger") + Tag("累计金币 " + state.GoldEarned, "rl-gold"));

        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">远征总结</div><div class=\"rl-list\">");
        AppendRuleItem(sb, "九站征途", "你走完了全部 " + RogueContent.FinalStage + " 站，经历 " + state.Battles + " 场战斗，击破 " + state.Kills + " 名敌人。");
        AppendRuleItem(sb, "战果", "累计获得金币 " + state.GoldEarned + "，剩余金币 " + state.Gold + "。当前装备：主武器「" + RogueContent.GearName(state.WeaponId) + "」、配件「" + RogueContent.GearName(state.EquipmentId) + "」。");
        sb.Append("</div>");
        AppendStat(sb, "猎手", RogueContent.Role(state.RoleId).Name + " · " + RogueContent.Role(state.RoleId).Callsign);
        AppendStat(sb, "战车", RogueContent.Vehicle(state.VehicleId).Name);
        AppendStat(sb, "最终火力", RogueContent.FirepowerFor(state).ToString(), "rl-gold");
        AppendStat(sb, "最终装甲减伤", RogueContent.ArmorFor(state) + "% / " + RogueContent.ArmorCap + "%", "rl-armor");
        AppendStat(sb, "最高记录", "第 " + Math.Max(1, state.HighestStage) + " 站");
        sb.Append("</div>");

        AppendActions(
            sb,
            Button("再次出发 · 新远征", "new_run", "rl-btn rl-btn-primary"),
            Button("返回标题", "to_title", "rl-btn rl-btn-ghost"));
    }

    // ------------------------------------------------------------------ 侧栏

    private static void AppendDossier(StringBuilder sb, RogueRunState state)
    {
        var role = RogueContent.Role(state.RoleId);
        var vehicle = RogueContent.Vehicle(state.VehicleId);
        int firepower = RogueContent.FirepowerFor(state);
        int armor = RogueContent.ArmorFor(state);
        var room = state.CurrentRoom;
        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">远征档案</div>");
        AppendStat(sb, "猎手", role.Name + " · " + role.Callsign);
        AppendStat(sb, "战车", vehicle.Name);
        AppendStat(sb, "当前进度", RogueContent.StageLabel(state.Stage));
        AppendStat(sb, "所在区域", RogueContent.ActName(state.Stage));
        if (room != null) AppendStat(sb, "当前房间", room.Title + "（" + RogueContent.KindDisplay(room.Kind) + "）");
        AppendStatBar(sb, "火力", firepower.ToString(), "rl-gold", Math.Min(100, Math.Max(0, firepower) * 5));
        AppendStatBar(sb, "装甲减伤", armor + "% / " + RogueContent.ArmorCap + "%", "rl-armor", armor * 100 / RogueContent.ArmorCap);
        AppendStat(sb, "持有金币", state.Gold.ToString(), "rl-gold");
        AppendStat(sb, "赏金加成", "+" + RogueContent.BountyPercentFor(state) + "%");
        int discount = RogueContent.DiscountPercentFor(state);
        if (discount > 0) AppendStat(sb, "商店折扣", "-" + discount + "%");
        AppendStat(sb, "累计击破", state.Kills + "（首领 " + state.BossKills + "）");
        string pending = PendingSummary(state);
        if (state.PendingScanner > 0) pending = (pending.Length > 0 ? pending + " · " : "") + "扫描仪 ×" + state.PendingScanner;
        if (!string.IsNullOrEmpty(pending))
            sb.Append("<div class=\"rl-note rl-good\"><span class=\"rl-note-label\">下战生效</span><span>").Append(E(pending)).Append("</span></div>");
        sb.Append("</div>");
    }

    private static void AppendEquipment(StringBuilder sb, RogueRunState state)
    {
        var weapon = RogueContent.Item(state.WeaponId);
        var gear = RogueContent.Item(state.EquipmentId);
        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">武器与装备</div><div class=\"rl-list\">");
        sb.Append("<div class=\"rl-item\"><div class=\"rl-row\"><span class=\"rl-item-title\">主武器</span><span class=\"rl-tag rl-gold\">").Append(E(weapon?.Name ?? "未装备")).Append("</span></div>");
        sb.Append("<div class=\"rl-item-desc\">").Append(E(weapon?.Description ?? "还没有主武器。战斗掉落或商店里可以找到。")).Append("</div></div>");
        sb.Append("<div class=\"rl-item\"><div class=\"rl-row\"><span class=\"rl-item-title\">装甲配件</span><span class=\"rl-tag rl-armor\">").Append(E(gear?.Name ?? "未装备")).Append("</span></div>");
        sb.Append("<div class=\"rl-item-desc\">").Append(E(gear?.Description ?? "还没有装甲配件。").Replace("。", "") + "。").Append("</div></div>");
        sb.Append("</div></div>");
    }

    private static void AppendInventory(StringBuilder sb, RogueRunState state)
    {
        bool canUse = CanUseInventory(state);
        var entries = state.Items
            .Where(kv => kv.Value > 0 && RogueContent.Item(kv.Key) != null)
            .Select(kv => (Def: RogueContent.Item(kv.Key)!, Count: kv.Value))
            .OrderBy(e => ItemKindOrder(e.Def.Kind))
            .ThenBy(e => e.Def.Name, StringComparer.Ordinal)
            .ToList();

        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">背包 <span class=\"rl-muted\">").Append(entries.Count == 0 ? "空" : "共 " + entries.Count + " 种").Append("</span></div>");
        if (entries.Count == 0)
        {
            sb.Append("<div class=\"rl-item-desc\">背包里还没有物品。战斗奖励、事件与商店都会补充装备和补给。</div>");
            sb.Append("</div>");
            return;
        }
        sb.Append("<div class=\"rl-list\">");
        foreach (var entry in entries)
        {
            var def = entry.Def;
            sb.Append("<div class=\"rl-item\"><div class=\"rl-row\"><span class=\"rl-item-title\">").Append(E(def.Name));
            if (def.Kind == RogueItemKind.Consumable || entry.Count > 1) sb.Append(" <span class=\"rl-muted\">×").Append(entry.Count).Append("</span>");
            sb.Append("</span>");
            if (def.Kind == RogueItemKind.Weapon)
            {
                bool equipped = state.WeaponId == def.Id;
                sb.Append(Button(equipped ? "已装备" : "装备", "equip_weapon:" + def.Id, "rl-btn rl-btn-small", !canUse || equipped));
            }
            else if (def.Kind == RogueItemKind.Equipment)
            {
                bool equipped = state.EquipmentId == def.Id;
                sb.Append(Button(equipped ? "已装备" : "装备", "equip_gear:" + def.Id, "rl-btn rl-btn-small", !canUse || equipped));
            }
            else
            {
                sb.Append(Button("使用", "use_item:" + def.Id, "rl-btn rl-btn-small", !canUse));
            }
            sb.Append("</div><div class=\"rl-item-desc\">").Append(E(def.Description)).Append("</div></div>");
        }
        sb.Append("</div>");
        if (!canUse) sb.Append("<div class=\"rl-item-desc\">当前阶段不能使用或更换物品。</div>");
        else sb.Append("<div class=\"rl-item-desc\">消耗品的效果只对下一场战斗生效；战斗结束后无论胜负都会清空已生效的消耗品。</div>");
        sb.Append("</div>");
    }

    private static void AppendTrail(StringBuilder sb, RogueRunState state)
    {
        if (state.Trail.Count == 0) return;
        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">远征履历</div><div class=\"rl-list\">");
        foreach (var entry in state.Trail.Skip(Math.Max(0, state.Trail.Count - 7)).Reverse())
        {
            sb.Append("<div class=\"rl-item\"><div class=\"rl-row\"><span class=\"rl-item-title\">第 ").Append(entry.Stage).Append(" 站 · ").Append(E(entry.Title)).Append("</span>");
            sb.Append("<span class=\"rl-tag").Append(entry.Boss ? " rl-danger" : "").Append("\">").Append(E(RogueContent.KindDisplay(entry.Kind))).Append("</span></div></div>");
        }
        sb.Append("</div></div>");
    }

    private static void AppendSetupPreview(StringBuilder sb, string selectedRoleId, string selectedVehicleId)
    {
        var role = RogueContent.Role(selectedRoleId);
        var vehicle = RogueContent.Vehicle(selectedVehicleId);
        var preview = BuildPreview(role, vehicle);
        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">出发预览</div>");
        AppendStat(sb, "猎手", role.Name + " · " + role.Callsign);
        AppendStat(sb, "战车", vehicle.Name);
        AppendStatBar(sb, "初始火力", preview.Firepower.ToString(), "rl-gold", Math.Min(100, Math.Max(0, preview.Firepower) * 5));
        AppendStatBar(sb, "初始装甲", preview.Armor + "% / " + RogueContent.ArmorCap + "%", "rl-armor", preview.Armor * 100 / RogueContent.ArmorCap);
        AppendStat(sb, "初始赏金", "+" + preview.Bounty + "%");
        AppendStat(sb, "商店折扣", preview.Discount > 0 ? "-" + preview.Discount + "%" : "无");
        AppendStat(sb, "初始金币", RogueContent.BaseStartingGold.ToString(), "rl-gold");
        sb.Append("<div class=\"rl-item-desc\">初始携带：").Append(E(StartItemSummary(role))).Append("</div></div>");
    }

    private static void AppendProfilePanel(StringBuilder sb, RogueProfile profile)
    {
        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">远征档案</div>");
        AppendStat(sb, "远征次数", profile.Runs.ToString());
        AppendStat(sb, "通关次数", profile.Victories.ToString(), profile.Victories > 0 ? "rl-good" : "");
        AppendStat(sb, "最高到达", profile.Runs <= 0 ? "尚未出发" : RogueContent.StageLabel(Math.Max(1, profile.BestStage)));
        AppendStat(sb, "首领击破", profile.BossKills.ToString());
        AppendStat(sb, "累计金币", profile.TotalGoldEarned.ToString(), "rl-gold");
        if (profile.Runs > 0)
        {
            int rate = profile.Victories * 100 / Math.Max(1, profile.Runs);
            sb.Append("<div class=\"rl-item-desc\">通关率 ").Append(rate).Append("%（").Append(profile.Victories).Append(" / ").Append(profile.Runs).Append("）</div>");
        }
        else
        {
            sb.Append("<div class=\"rl-item-desc\">还没有远征记录。选择一位猎手和一辆战车，开启第一次九站征途。</div>");
        }
        sb.Append("</div>");
    }

    private static void AppendRules(StringBuilder sb)
    {
        sb.Append("<div class=\"rl-panel\"><div class=\"rl-panel-title\">玩法说明</div><div class=\"rl-list\">");
        AppendRuleItem(sb, "九站征途", "每一站选择一个房间；第 3、6、9 站为首领战。战斗分为普通、精英与首领，击破第 9 站首领即通关。");
        AppendRuleItem(sb, "原版战斗", "肉鸽只负责生成敌群、战前炮击与装甲减伤。进入战斗后，命中、行动顺序、胜负与敌方掉落全部沿用原版系统。");
        AppendRuleItem(sb, "战车成长", "火力提高开场炮击伤害；装甲减伤降低受到的伤害并封顶 " + RogueContent.ArmorCap + "%；赏金与幸运提高胜利金币；商店折扣只影响购买与检修价格。");
        AppendRuleItem(sb, "消耗品", "穿甲弹、烟幕弹、幸运徽章、拾荒扫描仪在战斗前使用，只对下一场战斗生效；击败敌人后，无论胜负都会清空已生效的消耗品。");
        AppendRuleItem(sb, "独立存档", "远征进度保存在 saves/roguelike/run.json，历史战绩保存在 profile.json；不会写入或覆盖原版存档。");
        sb.Append("</div></div>");
    }

    // ------------------------------------------------------------------ 通用小件

    private static void AppendHero(StringBuilder sb, string kicker, string title, string text, string tagsHtml = "")
    {
        sb.Append("<div class=\"rl-panel rl-hero\">");
        sb.Append("<div class=\"rl-kicker\">").Append(E(kicker)).Append("</div>");
        sb.Append("<div class=\"rl-big-title\">").Append(E(title)).Append("</div>");
        if (!string.IsNullOrEmpty(text)) sb.Append("<div class=\"rl-stage\">").Append(E(text)).Append("</div>");
        if (!string.IsNullOrEmpty(tagsHtml)) sb.Append("<div class=\"rl-route\">").Append(tagsHtml).Append("</div>");
        sb.Append("</div>");
    }

    private static void AppendStatus(StringBuilder sb, string message, bool error)
    {
        bool warn = !error && message.Contains("覆盖", StringComparison.Ordinal);
        string cls = error ? "rl-error" : warn ? "rl-warn" : "rl-good";
        string label = error ? "注意" : warn ? "提醒" : "提示";
        sb.Append("<div class=\"rl-note ").Append(cls).Append("\"><span class=\"rl-note-label\">").Append(label).Append("</span><span>").Append(E(message)).Append("</span></div>");
    }

    private static void AppendStat(StringBuilder sb, string label, string value, string valueClass = "")
    {
        sb.Append("<div class=\"rl-stat-row\"><span class=\"rl-stat-label\">").Append(E(label)).Append("</span><span class=\"rl-stat-value");
        if (!string.IsNullOrEmpty(valueClass)) sb.Append(' ').Append(valueClass);
        sb.Append("\">").Append(E(value)).Append("</span></div>");
    }

    private static void AppendStatBar(StringBuilder sb, string label, string value, string barClass, int percent)
    {
        AppendStat(sb, label, value, barClass);
        AppendBar(sb, barClass, percent);
    }

    private static void AppendBar(StringBuilder sb, string barClass, int percent)
    {
        int width = Math.Clamp(percent, 0, 100);
        sb.Append("<div class=\"rl-bar\"><div class=\"rl-bar-fill ").Append(barClass).Append("\" style=\"width: ").Append(width).Append("%;\"></div></div>");
    }

    private static void AppendRuleItem(StringBuilder sb, string title, string desc)
    {
        sb.Append("<div class=\"rl-item\"><div class=\"rl-item-title\">").Append(E(title)).Append("</div><div class=\"rl-item-desc\">").Append(E(desc)).Append("</div></div>");
    }

    private static void AppendLines(StringBuilder sb, IEnumerable<string> lines)
    {
        sb.Append("<div class=\"rl-list\">");
        foreach (string line in lines)
            sb.Append("<div class=\"rl-item\"><div class=\"rl-item-desc\">").Append(E(line)).Append("</div></div>");
        sb.Append("</div>");
    }

    private static void AppendActions(StringBuilder sb, params string[] buttons)
    {
        sb.Append("<div class=\"rl-actions\">");
        foreach (string button in buttons) sb.Append(button);
        sb.Append("</div>");
    }

    private static void AppendChoiceCard(
        StringBuilder sb,
        string icon,
        string title,
        string desc,
        string tag,
        string command,
        string cardClass = "",
        string tagClass = "")
    {
        sb.Append("<button class=\"rl-choice-card");
        if (!string.IsNullOrEmpty(cardClass)) sb.Append(' ').Append(cardClass);
        sb.Append("\" data-roguelike=\"").Append(E(command)).Append("\">");
        sb.Append("<span class=\"rl-choice-icon\">").Append(E(icon)).Append("</span>");
        sb.Append("<span class=\"rl-choice-title\">").Append(E(title)).Append("</span>");
        sb.Append("<span class=\"rl-choice-desc\">").Append(E(desc)).Append("</span>");
        if (!string.IsNullOrEmpty(tag))
        {
            sb.Append("<span class=\"rl-choice-tag");
            if (!string.IsNullOrEmpty(tagClass)) sb.Append(' ').Append(tagClass);
            sb.Append("\">").Append(E(tag)).Append("</span>");
        }
        sb.Append("</button>");
    }

    private static string Button(string label, string command, string cls = "rl-btn", bool disabled = false)
    {
        var sb = new StringBuilder(160);
        sb.Append("<button class=\"").Append(cls);
        if (disabled) sb.Append(" rl-disabled");
        sb.Append("\" aria-disabled=\"").Append(disabled ? "true" : "false").Append("\" data-roguelike=\"").Append(E(command)).Append("\">");
        sb.Append(E(label)).Append("</button>");
        return sb.ToString();
    }

    private static string Chip(string label, string value, string valueClass = "")
    {
        var sb = new StringBuilder(128);
        sb.Append("<span class=\"rl-chip\"><span class=\"rl-muted\">").Append(E(label)).Append("</span><span");
        if (!string.IsNullOrEmpty(valueClass)) sb.Append(" class=\"").Append(valueClass).Append("\"");
        sb.Append('>').Append(E(value)).Append("</span></span>");
        return sb.ToString();
    }

    private static string Tag(string text, string extraClass = "")
    {
        return "<span class=\"rl-tag" + (string.IsNullOrEmpty(extraClass) ? "" : " " + extraClass) + "\">" + E(text) + "</span>";
    }

    // ------------------------------------------------------------------ 内容辅助

    private static bool CanUseInventory(RogueRunState state) =>
        !state.Finished && state.Phase is RoguePhase.Routes or RoguePhase.BattlePrep or RoguePhase.Event
            or RoguePhase.EventResult or RoguePhase.Shop or RoguePhase.Rest or RoguePhase.RestResult;

    private static int ItemKindOrder(RogueItemKind kind) => kind switch
    {
        RogueItemKind.Weapon => 0,
        RogueItemKind.Equipment => 1,
        _ => 2,
    };

    private static string StartItemSummary(RogueRoleDef role)
    {
        var parts = new List<string>();
        foreach (var group in role.StartItems.GroupBy(id => id))
        {
            var def = RogueContent.Item(group.Key);
            if (def != null) parts.Add(group.Count() > 1 ? def.Name + " ×" + group.Count() : def.Name);
        }
        if (role.StartEquipment != null)
        {
            var def = RogueContent.Item(role.StartEquipment);
            if (def != null) parts.Add(def.Name + "（已装备）");
        }
        return parts.Count == 0 ? "无" : string.Join("、", parts);
    }

    private static string PendingSummary(RogueRunState state)
    {
        var parts = new List<string>();
        if (state.PendingArmorPiercing > 0) parts.Add("穿甲弹 ×" + state.PendingArmorPiercing);
        if (state.PendingSmoke > 0) parts.Add("烟幕弹 ×" + state.PendingSmoke);
        if (state.PendingFortune > 0) parts.Add("幸运徽章 ×" + state.PendingFortune);
        return string.Join(" · ", parts);
    }

    private static string ItemKindDisplay(RogueItemKind kind) => kind switch
    {
        RogueItemKind.Weapon => "武器",
        RogueItemKind.Equipment => "装备",
        _ => "消耗品",
    };

    private static string KindIcon(RogueRoomKind kind) => kind switch
    {
        RogueRoomKind.Battle => "战",
        RogueRoomKind.Elite => "精",
        RogueRoomKind.Boss => "首",
        RogueRoomKind.Event => "事",
        RogueRoomKind.Shop => "商",
        RogueRoomKind.Rest => "整",
        _ => "路",
    };

    private static int NextBossStage(int stage) => stage <= 3 ? 3 : stage <= 6 ? 6 : 9;

    private static string Composition(RogueEncounter encounter, int smoke)
    {
        var groups = RogueContent.EffectiveGroups(encounter, smoke);
        return string.Join("、", groups.Select(g => RogueContent.EnemyName(g.MonsterId) + " ×" + g.Count));
    }

    private static int EstimateGold(int baseGold, RogueRunState state)
    {
        int bounty = RogueContent.BountyPercentFor(state);
        int fortune = 50 * Math.Max(0, state.PendingFortune);
        double multiplier = (100 + Math.Max(0, bounty)) * (100 + Math.Max(0, fortune)) / 10000.0;
        return Math.Max(5, (int)Math.Round(Math.Max(1, baseGold) * multiplier, MidpointRounding.AwayFromZero));
    }

    private static string E(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&#39;", StringComparison.Ordinal);
    }
}
