using System.Text;

namespace MetalMax3.Roguelike;

/// <summary>
/// 肉鸽远征 RML 生成器（战术 RPG 三段式布局）：
/// - 顶部战区导航条 + 装备商店/战前档/原版菜单/数据工具；
/// - 中央分色三列指令卡 / 装备商店 2x3 货架；
/// - 底部居中三排 Dock：第 1 排金钱 → 第 2 排队员（名字/职业/Lv/progress 血条/乘降）→ 第 3 排战车（每台独立 SP progress 条与装备）。
/// </summary>
internal static class RoguelikeHtml
{
    internal static string Build(
        RogueOriginalSnapshot? snap,
        string tab,
        string? status,
        bool error,
        int enemyId,
        int enemyCount)
    {
        snap ??= new RogueOriginalSnapshot { Connected = false, Status = "正在连接游戏世界…" };
        if (RoguelikeRuntime.CurrentPhase == RogueRunPhase.ResumePrompt)
            return BuildResumePrompt();
        if (RoguelikeRuntime.IsAutoBootActive || (RoguelikeRuntime.CurrentPhase == RogueRunPhase.AwaitingBoot && tab == "run"))
            return BuildBootCover(snap.Status);
        if (tab == "run" || tab == "shop")
            return BuildGameView(snap, tab, status, error);
        return BuildDataToolsView(snap, tab, status, error, enemyId, enemyCount);
    }

    private static string BuildResumePrompt()
    {
        RoguelikeRuntime.TryReadResumeSummary(out var saved);
        string summary = saved?.Summary ?? "检测到上次未完成的远征进度";
        string savedAt = !string.IsNullOrWhiteSpace(saved?.SavedAt) ? $"保存时间：{saved.SavedAt}" : "";
        var sb = new StringBuilder(1024);
        sb.Append("<div class=\"gm-boot-cover\"><div class=\"gm-boot-panel\">")
            .Append("<div class=\"gm-kicker\">METAL MAX 3 // EXPEDITION SAVE</div>")
            .Append("<div class=\"gm-boot-title\">发现上次远征存档</div>")
            .Append($"<div class=\"gm-boot-sub\">{E(summary)}</div>");
        if (!string.IsNullOrWhiteSpace(savedAt))
            sb.Append($"<div class=\"gm-boot-steps\">{E(savedAt)}</div>");
        sb.Append("<div class=\"gm-victory-actions\">")
            .Append(GameBtn("orig_resume_run", "继续上次远征", "gm-cta gm-cta-recruit"))
            .Append(GameBtn("orig_new_run", "重新开始新远征", "gm-cta gm-cta-boss"))
            .Append("</div></div></div>");
        return sb.ToString();
    }

    private static string BuildBootCover(string? status)
    {
        int pct = Math.Clamp(RoguelikeRuntime.AutoBootProgress, 8, 100);
        int step = Math.Clamp(RoguelikeRuntime.AutoBootStepIndex, 1, 4);
        string stepText = !string.IsNullOrWhiteSpace(RoguelikeRuntime.AutoBootStepText)
            ? RoguelikeRuntime.AutoBootStepText
            : (string.IsNullOrWhiteSpace(status) ? "正在后台启动原生游戏世界，请稍候…" : status);
        var sb = new StringBuilder(1536);
        sb.Append("<div class=\"gm-boot-cover\"><div class=\"gm-boot-panel\">")
            .Append("<div class=\"gm-kicker\">METAL MAX 3 // EXPEDITION BACKGROUND LOADER</div>")
            .Append($"<div class=\"gm-boot-title\">{E(RoguelikeNarrative.BootBriefingTitle)}</div>")
            .Append($"<div class=\"gm-boot-sub\">{E(stepText)}</div>")
            .Append($"<div class=\"gm-boot-prog-wrap\"><progress class=\"gm-boot-prog\" value=\"{pct}\" max=\"100\"></progress>")
            .Append($"<div class=\"gm-boot-prog-meta\"><span>STEP {step}/4</span><span>{pct}%</span></div></div>")
            .Append($"<div class=\"gm-boot-brief\">{E(RoguelikeNarrative.BootBriefingBody)}</div>")
            .Append("<div class=\"gm-boot-steps\">后台静默读档 · 同步角色与战车 · 就绪后自动展开</div>")
            .Append("</div></div>");
        return sb.ToString();
    }

    private static string BuildGameView(RogueOriginalSnapshot snap, string tab, string? status, bool error)
    {
        var run = RoguelikeRuntime.RunState;
        var sb = new StringBuilder(28 * 1024);
        sb.Append("<div class=\"rl-shell\"><div class=\"gm-shell\">");

        // 顶部精简 HUD
        sb.Append("<div class=\"gm-hud\"><div class=\"gm-brand\">");
        sb.Append("<div class=\"gm-title-wrap\"><div class=\"gm-kicker\">METAL MAX 3 // EXPEDITION</div><div class=\"gm-title\">荒野远征</div></div>");
        AppendStageTrack(sb, run);
        sb.Append($"<span class=\"gm-diff-pill\">{E(run.CurrentDifficulty.Title)} · 起步Lv.{run.CurrentDifficulty.StartLevel}</span>");
        sb.Append("</div><div class=\"gm-hud-actions\">");
        if (tab == "shop")
            sb.Append(GameBtn("orig_tab:run", "← 返回远征", "gm-btn gm-btn-shop"));
        else if (RoguelikeRuntime.StarterApplied && RoguelikeRuntime.CurrentPhase == RogueRunPhase.Hub)
            sb.Append(GameBtn("orig_tab:shop", "随身商店", "gm-btn gm-btn-shop"));
        sb.Append("<span class=\"gm-select-tip\">Select / F2 切原生</span>");
        sb.Append(GameBtn("orig_native_menu", "原版菜单", "gm-btn gm-btn-gold"));
        sb.Append(GameBtn("orig_tab:char", "数据工具", "gm-btn gm-btn-quiet"));
        sb.Append(GameBtn("orig_close", "返回游戏", "gm-btn"));
        sb.Append("</div></div>");

        if (!snap.Connected)
        {
            sb.Append("<div class=\"gm-arena\"><div class=\"gm-victory\">")
                .Append("<div class=\"gm-hero-title\">正在进入荒野…</div>")
                .Append($"<div class=\"gm-hero-sub\">{E(snap.Status)}</div>")
                .Append("</div></div></div></div>");
            return sb.ToString();
        }

        // 中央战术舞台
        sb.Append("<div class=\"gm-arena\">");

        if (RoguelikeRuntime.LastBattleLost && RoguelikeRuntime.LastFailedNode != null)
        {
            string retryTitle = RoguelikeRuntime.LastFailedNode.Title;
            string retryFocus = RoguelikeRuntime.FocusedCommand == "orig_retry_failed_battle" ? " gm-focused" : "";
            sb.Append("<div class=\"gm-retry-banner\">")
                .Append($"<span class=\"gm-retry-text\">上次战斗失利 · 已自动读回整备存档（可先整备）</span>")
                .Append(GameBtn("orig_retry_failed_battle", $"再战：{retryTitle}", $"gm-cta gm-cta-retry{retryFocus}"))
                .Append("</div>");
        }
        else if (!string.IsNullOrWhiteSpace(status))
        {
            sb.Append($"<div class=\"gm-banner{(error ? " gm-banner-error" : "")}\"><span class=\"gm-banner-pip\"></span><span class=\"gm-banner-text\">{E(status)}</span></div>");
        }

        if (tab == "shop" || RoguelikeRuntime.CurrentPhase == RogueRunPhase.TownShop)
        {
            AppendTownShopView(sb, run, snap, RoguelikeRuntime.CurrentPhase == RogueRunPhase.TownShop);
        }
        else if (!RoguelikeRuntime.StarterApplied)
        {
            AppendStarterDeck(sb, run);
        }
        else if (run.Victory || RoguelikeRuntime.CurrentPhase == RogueRunPhase.Victory)
        {
            AppendVictoryPanel(sb, run, snap);
        }
        else if (RoguelikeRuntime.CurrentPhase == RogueRunPhase.PostBattleEvent && run.PostBattleReport != null)
        {
            AppendPostBattleEventView(sb, run, snap);
        }
        else if (RoguelikeRuntime.CurrentPhase == RogueRunPhase.SupplyStation)
        {
            AppendSupplyStationView(sb, run, snap);
        }
        else if (RoguelikeRuntime.CurrentPhase == RogueRunPhase.VehicleAssign)
        {
            AppendVehicleAssignView(sb, run, snap);
        }
        else if (run.PendingRewards.Count > 0 || RoguelikeRuntime.CurrentPhase == RogueRunPhase.RewardSelect)
        {
            AppendRewardDeck(sb, run, snap);
        }
        else if (RoguelikeRuntime.CurrentPhase == RogueRunPhase.ChoiceEvent && !string.IsNullOrWhiteSpace(run.ActiveChoiceEncounterId))
        {
            AppendChoiceEncounterView(sb, run, snap);
        }
        else
        {
            AppendSpireMapView(sb, run, snap);
        }
        sb.Append("</div>");

        // 底部居中三排 Dock：金钱 -> 角色 -> 战车
        AppendBottomDock(sb, run, snap);

        sb.Append("</div></div>");
        return sb.ToString();
    }

    internal static void AppendStageTrack(StringBuilder sb, RoguelikeRunState run)
    {
        sb.Append("<div class=\"gm-track\">");
        bool endless = run.Stage > RoguelikeRunState.MaxStages;
        if (endless)
            sb.Append("<div class=\"gm-step gm-step-endless\">无尽</div>");
        int cur = run.CurrentActFloor;
        int nextBoss = cur <= 5 ? 5 : cur <= 10 ? 10 : 15;
        int start = Math.Clamp(cur - 2, 1, Math.Max(1, RoguelikeRunState.MaxStages - 4));
        int end = Math.Min(RoguelikeRunState.MaxStages, start + 4);
        sb.Append($"<div class=\"gm-step gm-step-cur\">第 {run.Stage}/{RoguelikeRunState.MaxStages} 层</div>");
        for (int i = start; i <= end; i++)
        {
            sb.Append($"<div class=\"gm-step-sep{(i <= cur || run.Victory ? " gm-step-sep-done" : "")}\"></div>");
            bool isBoss = i is 5 or 10 or 15;
            bool isDone = run.Victory || i < cur;
            bool isCur = !run.Victory && i == cur;
            string cls = "gm-step";
            if (isBoss) cls += " gm-step-boss";
            if (isDone) cls += " gm-step-done";
            else if (isCur) cls += " gm-step-cur";
            string text = isBoss ? $"B{i}" : i.ToString();
            sb.Append($"<div class=\"{cls}\">{text}</div>");
        }
        sb.Append($"<div class=\"gm-step-sep\"></div><div class=\"gm-step gm-step-boss\">BOSS B{nextBoss}</div>");
        sb.Append("</div>");
    }

    private static void AppendBottomDock(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap)
    {
        sb.Append("<div class=\"gm-dock\">");

        // 第 1 排：金钱（居中放在角色上方）
        sb.Append("<div class=\"gm-dock-gold\">")
            .Append($"<span class=\"gm-chip gm-gold-chip\">资金 {snap.Gold} G</span>");
        sb.Append("<div class=\"gm-chip-bar\">")
            .Append($"<span class=\"gm-chip-count\">BS芯片 {run.ActiveChipIds.Count}/{run.EffectiveMaxChips}</span>");
        foreach (string chipId in run.ActiveChipIds)
        {
            var chip = RogueTacticalChips.Find(chipId);
            sb.Append($"<span class=\"gm-chip-pill\">{E(chip?.Title ?? chipId)}</span>");
        }
        sb.Append("</div></div>");

        // 第 2 排：角色（名字 + 职业 + Lv/阵亡 + 原生 <progress> 血条 + 乘降状态）
        sb.Append("<div class=\"gm-members\">");
        var active = snap.Humans.Where(h => h.Active).OrderBy(h => h.PartySlot).ToList();
        if (active.Count == 0)
        {
            sb.Append("<div class=\"gm-member\"><div class=\"gm-member-name\">暂无队员</div></div>");
        }
        else
        {
            foreach (var h in active)
            {
                bool dead = h.Hp <= 0;
                int maxHp = Math.Max(1, h.MaxHp);
                int curHp = Math.Clamp(h.Hp, 0, maxHp);
                int pct = (int)Math.Round(curHp * 100.0 / maxHp);
                string cardCls = dead ? "gm-member gm-member-dead" : "gm-member";
                string progCls = pct <= 25 ? "gm-hp-bar gm-bar-low" : pct <= 55 ? "gm-hp-bar gm-bar-mid" : "gm-hp-bar gm-bar-ok";
                string name = !string.IsNullOrWhiteSpace(h.Name) ? h.Name : (h.IsAnimal ? "波奇" : $"队员 #{h.Record + 1}");
                string job = !string.IsNullOrWhiteSpace(h.JobName) ? h.JobName : "冒险者";
                string lvText = dead ? "阵亡" : $"Lv.{h.Level}";
                string lvCls = dead ? "gm-member-dead-tag" : "gm-member-lv";
                string rideText = "步行";
                if (h.VehicleRecord >= 0)
                {
                    var vObj = snap.Vehicles.FirstOrDefault(v => v.Record == h.VehicleRecord);
                    rideText = vObj != null ? $"乘:{vObj.Name}" : $"乘:战车#{h.VehicleRecord + 1}";
                }
                sb.Append($"<div class=\"{cardCls}\">")
                    .Append($"<div class=\"gm-member-top\"><div class=\"gm-member-id\"><span class=\"gm-member-name\">{E(name)}</span><span class=\"gm-job-tag\">{E(job)}</span></div><span class=\"{lvCls}\">{E(lvText)}</span></div>")
                    .Append($"<progress class=\"{progCls}\" value=\"{curHp}\" max=\"{maxHp}\"></progress>")
                    .Append("<div class=\"gm-member-hp\"><span class=\"gm-hp-num\">HP ")
                    .Append($"{h.Hp}/{h.MaxHp}</span>");
                if (snap.Vehicles.Count > 0)
                {
                    string seatCmd = $"orig_cycle_seat:{h.PartySlot}";
                    string seatCls = RoguelikeRuntime.FocusedCommand == seatCmd ? "gm-ride-btn gm-focused" : "gm-ride-btn";
                    sb.Append(GameBtn(seatCmd, rideText + " ⇄", seatCls, true));
                }
                else
                    sb.Append("<span class=\"gm-ride-tag\">步行</span>");
                sb.Append("</div></div>");
            }
        }
        sb.Append("</div>");

        // 第 3 排：战车（每台独立卡片：名字、驾驶/牵引、原生 <progress> SP 装甲条、装备摘要）
        if (snap.Vehicles.Count > 0)
        {
            sb.Append("<div class=\"gm-vehicles\">");
            foreach (var v in snap.Vehicles)
            {
                int maxSp = Math.Max(1, v.MaxSp > 0 ? v.MaxSp : Math.Max(v.Sp, 1));
                int curSp = Math.Clamp(v.Sp, 0, maxSp);
                int pct = (int)Math.Round(curSp * 100.0 / maxSp);
                string spCls = pct <= 25 ? "gm-sp-bar gm-bar-low" : pct <= 55 ? "gm-sp-bar gm-bar-mid" : "gm-sp-bar gm-bar-sp";
                string riderInfo = v.Riders.Count > 0
                    ? $"驾驶: {string.Join("/", v.Riders)}"
                    : (v.IsTowed ? "牵引位" : "无人");
                string dmgBadge = v.DamagedParts > 0 ? $" · 损{v.DamagedParts}" : "";
                string overloadBadge = v.MaxSp <= 0 ? "<span class=\"gm-veh-overload\">超载!</span>" : "";
                int cargoUsed = v.Slots.Count(s => s.Id != 0);
                string cargoText = $" · 仓{cargoUsed}/{v.Capacity}{(v.Riders.Count > 1 ? "(同乘)" : "")}";
                string partsSummary = v.Parts.Any(p => p.Index > 0)
                    ? string.Join(" / ", v.Parts.Where(p => p.Index > 0).Take(5).Select(p => p.Name))
                    : (v.Parts.Count > 0 ? string.Join(" / ", v.Parts.Take(5).Select(p => p.Name)) : "无已装部件");
                sb.Append("<div class=\"gm-veh-card\">")
                    .Append($"<div class=\"gm-veh-top\"><span class=\"gm-veh-name\">{E(v.Name)}</span><span class=\"gm-veh-rider\">{E(riderInfo)}</span></div>")
                    .Append($"<progress class=\"{spCls}\" value=\"{curSp}\" max=\"{maxSp}\"></progress>")
                    .Append($"<div class=\"gm-veh-sp\">SP {v.Sp}/{v.MaxSp}{E(dmgBadge)}{overloadBadge}{E(cargoText)}</div>")
                    .Append($"<div class=\"gm-veh-parts\">{E(partsSummary)}</div>")
                    .Append("</div>");
            }
            sb.Append("</div>");
        }
        sb.Append("<div class=\"gm-nav-hint\">触屏: 点选卡片确认 | 手柄: 方向/摇杆选择 · A确认 · B返回 · L/R切页签 · Y出发 · X菜单 · Select切换 | 键盘: 同步游戏键位 / F2切换</div>");
        sb.Append("</div>");
    }

    private static void AppendTownShopView(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap, bool isBetweenStage)
    {
        if (run.ShopOffers.Count == 0) run.GenerateShopOffers(snap);
        string title = isBetweenStage
            ? $"荒野驿站 · 准备前往第 {run.Stage} 战区"
            : $"荒野驿站补给 · 第 {run.Stage} 战区";
        var (outpost, npc, bark) = RoguelikeNarrative.GetTownShopNpc(run.Stage, snap, run.CurrentMutator);
        title = $"{outpost} · {title}";
        string mut = $"词缀「{run.CurrentMutator.Title}」：{run.CurrentMutator.Summary}";
        sb.Append($"<div class=\"gm-hero\"><div class=\"gm-hero-title\">{E(title)}</div>")
            .Append($"<div class=\"gm-hero-sub\">{E(mut)}</div></div>");
        sb.Append($"<div class=\"gm-npc-bark\"><span class=\"gm-npc-name\">{E(npc)}：</span><span class=\"gm-npc-line\">{E(bark)}</span></div>");
        string subTab = RoguelikeRuntime.ShopSubTab;
        bool salvage = subTab == "salvage";
        bool modify = subTab == "modify";
        bool lActive = RoguelikeRuntime.LastLrPulseDir < 0 && Environment.TickCount64 - RoguelikeRuntime.LastLrPulseMs < 380;
        bool rActive = RoguelikeRuntime.LastLrPulseDir > 0 && Environment.TickCount64 - RoguelikeRuntime.LastLrPulseMs < 380;
        sb.Append("<div class=\"gm-shop-tabs\">")
            .Append(GameBtn("orig_shop_tab_step:-1", "L", lActive ? "gm-lr-badge gm-lr-active" : "gm-lr-badge", false))
            .Append(GameBtn("orig_shop_subtab:buy", "补给采购", subTab == "buy" ? "gm-shop-tab gm-shop-tab-active" : "gm-shop-tab"))
            .Append(GameBtn("orig_shop_subtab:modify", "战车改造", modify ? "gm-shop-tab gm-shop-tab-active" : "gm-shop-tab"))
            .Append(GameBtn("orig_shop_subtab:salvage", "装备回收换钱", salvage ? "gm-shop-tab gm-shop-tab-active" : "gm-shop-tab"))
            .Append(GameBtn("orig_shop_tab_step:1", "R", rActive ? "gm-lr-badge gm-lr-active" : "gm-lr-badge", false))
            .Append(isBetweenStage ? $"<span class=\"gm-y-hint\">[Y] 前往第 {run.Stage} 战区</span>" : "")
            .Append("</div>");
        if (modify)
        {
            AppendTownModifyView(sb, run, snap, isBetweenStage);
            return;
        }
        if (salvage)
        {
            AppendTownSalvageView(sb, run, snap, isBetweenStage);
            return;
        }
        sb.Append("<div class=\"gm-shop-grid\">");
        string? focused = RoguelikeRuntime.FocusedCommand;
        foreach (var offer in run.ShopOffers)
        {
            var vPart = offer.IsVehiclePart ? RoguelikeOriginalData.VehiclePart(offer.ItemId) : null;
            var item = RoguelikeOriginalData.Item(offer.ItemId);
            string nm = vPart != null ? vPart.Name : (item?.DisplayName ?? $"#{offer.ItemId}");
            string cat = vPart != null
                ? RoguelikeOriginalData.CategoryName(vPart.Cat)
                : (item != null ? RoguelikeOriginalData.CategoryName(item.Cat) : "物品");
            string eff = vPart != null
                ? RoguelikeOriginalData.VehiclePartEffectSummary(offer.ItemId)
                : RoguelikeOriginalData.ItemEffectSummary(offer.ItemId);
            bool canAfford = snap.Gold >= offer.Price;
            string cmd = $"orig_buy:{offer.Id}";
            string cardCls = offer.Sold ? "gm-shop-card gm-shop-sold" : (focused == cmd ? "gm-shop-card gm-focused" : "gm-shop-card");
            bool isGear = vPart != null ? vPart.Cat is >= 12 and <= 16 : item is { Cat: >= 1 and <= 6 };
            int tier = vPart != null ? RoguelikeOriginalData.VehiclePartTier(offer.ItemId) : RoguelikeOriginalData.ItemTier(offer.ItemId);
            string compare = isGear ? BuildCompareHtml(snap, offer.ItemId, offer.IsVehiclePart) : "";
            string focusAttr = offer.Sold ? "" : $" data-focus-cmd=\"{E(cmd)}\"";
            sb.Append($"<div class=\"{cardCls}\"{focusAttr}>")
                .Append($"<div class=\"gm-card-head\"><span class=\"gm-card-tag\">{E(cat)}</span><span class=\"gm-pill gm-pill-gold\">{offer.Price} G</span></div>")
                .Append($"<div class=\"gm-shop-name\">{E(nm)}{(offer.Qty > 1 ? $" ×{offer.Qty}" : "")}</div>")
                .Append($"<div class=\"gm-cmp-line\">{FormatTierBadge(tier)}{compare}</div>")
                .Append($"<div class=\"gm-item-effect\">{E(eff)}</div>")
                .Append("<div class=\"gm-spacer\"></div>");
            if (offer.Sold)
                sb.Append("<button class=\"gm-cta gm-cta-disabled\" disabled=\"disabled\"><span>已售罄</span></button>");
            else if (!canAfford)
                sb.Append("<button class=\"gm-cta gm-cta-disabled\" disabled=\"disabled\"><span>资金不足</span></button>");
            else
                sb.Append(GameBtn(cmd, $"购买 {offer.Price} G", "gm-cta gm-cta-vehicle", false));
            sb.Append("</div>");
        }
        sb.Append("</div>");
        AppendTownActions(sb, run, isBetweenStage, false);
    }

    internal static void AppendTownActions(StringBuilder sb, RoguelikeRunState run, bool isBetweenStage, bool salvage)
    {
        string? focused = RoguelikeRuntime.FocusedCommand;
        sb.Append("<div class=\"gm-town-actions\">");
        if (salvage)
        {
            string buyBackCls = focused == "orig_shop_subtab:buy"
                ? "gm-town-btn gm-town-btn-supply gm-focused"
                : "gm-town-btn gm-town-btn-supply";
            sb.Append(GameBtn("orig_shop_subtab:buy", "返回采购", buyBackCls));
        }
        else
        {
            string rerollLabel = run.EffectiveFreeShopReroll ? "免费刷新货架" : "刷新货架 (50 G)";
            string rerollCls = focused == "orig_reroll_shop"
                ? "gm-town-btn gm-town-btn-supply gm-focused"
                : "gm-town-btn gm-town-btn-supply";
            sb.Append(GameBtn("orig_reroll_shop", rerollLabel, rerollCls));
        }
        try
        {
            byte[]? ram = NTRModern.WanHooks.MainRam;
            if (ram != null && ram.Length >= 0x400000)
            {
                var (missingSp, spCost, missingAmmo, ammoCost) = RoguelikeOriginalNative.ComputeVehicleRefillCosts(ram);
                if (missingSp > 0)
                    sb.Append(GameBtn("orig_refill_sp", $"补SP ({spCost}G)",
                        focused == "orig_refill_sp"
                            ? "gm-town-btn gm-town-btn-refill gm-focused"
                            : "gm-town-btn gm-town-btn-refill"));
                if (missingAmmo > 0)
                    sb.Append(GameBtn("orig_refill_ammo", $"补弹药 ({ammoCost}G)",
                        focused == "orig_refill_ammo"
                            ? "gm-town-btn gm-town-btn-refill gm-focused"
                            : "gm-town-btn gm-town-btn-refill"));
            }
        }
        catch
        {
            // 主存尚未就绪时仅隐藏补给按钮，不影响驿站其他操作。
        }
        if (isBetweenStage)
        {
            string leaveCls = focused == "orig_leave_town"
                ? "gm-town-btn gm-town-btn-go gm-focused"
                : "gm-town-btn gm-town-btn-go";
            sb.Append(GameBtn("orig_leave_town", $"[Y] 前往第 {run.Stage} 战区", leaveCls));
        }
        else
        {
            string backCls = focused == "orig_tab:run"
                ? "gm-town-btn gm-town-btn-go gm-focused"
                : "gm-town-btn gm-town-btn-go";
            sb.Append(GameBtn("orig_tab:run", "← 返回战区", backCls));
        }
        sb.Append("</div>");
    }

    private static void AppendTownModifyView(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap, bool isBetweenStage)
    {
        if (snap.Vehicles.Count == 0)
        {
            sb.Append("<div class=\"gm-mod-wrap\"><div class=\"gm-mod-empty\">暂未拥有战车，获取战车后可在此进行火力升星与轻量化改造</div></div>");
            AppendTownActions(sb, run, isBetweenStage, true);
            return;
        }
        string? focused = RoguelikeRuntime.FocusedCommand;
        var modMult = run.EffectiveModCostMultiplier;
        bool discounted = (double)modMult < 0.999;
        sb.Append("<div class=\"gm-mod-wrap\"><div class=\"gm-mod-grid\">");
        foreach (var v in snap.Vehicles)
        {
            int netSp = Math.Max(0, v.MaxSp);
            foreach (var p in v.Parts.Where(p => p.Index >= 4).OrderBy(p => p.Index))
            {
                if (p.Id == 0) continue;
                int stars = Math.Clamp(p.Stars, 0, 3);
                string pn = !string.IsNullOrWhiteSpace(p.Name) ? p.Name : RoguelikeOriginalData.ItemDisplayName(p.Id);
                int atkCost = Math.Max(60, (int)Math.Round((250 + p.Stars * 200) * (double)modMult));
                int lightCost = Math.Max(50, (int)Math.Round(200 * (double)modMult));
                string atkCmd = $"orig_mod_atk:{v.Record}:{p.Index}";
                string lightCmd = $"orig_mod_wt:{v.Record}:{p.Index}";
                string discountTag = discounted ? "<span class=\"gm-mod-discount\">轻量骨架协议 5折</span>" : "";
                bool atkMax = stars >= 3;
                bool lightMax = p.Weight <= 15;
                string atkCls = !atkMax && focused == atkCmd ? "gm-cta gm-cta-vehicle gm-focused" : "gm-cta gm-cta-vehicle";
                string lightCls = !lightMax && focused == lightCmd ? "gm-cta gm-cta-supply gm-focused" : "gm-cta gm-cta-supply";
                sb.Append($"<div class=\"gm-mod-card\" data-vehicle=\"{v.Record}\" data-slot=\"{p.Index}\">")
                    .Append("<div class=\"gm-mod-head\">")
                    .Append($"<span class=\"gm-mod-name\">{E(v.Name)} · {E(pn)}</span>")
                    .Append($"<span class=\"gm-mod-stars\">{stars}★</span>")
                    .Append("</div>")
                    .Append("<div class=\"gm-mod-stats\">")
                    .Append($"<span class=\"gm-mod-stat\">攻击 {p.Atk}</span>")
                    .Append($"<span class=\"gm-mod-stat\">重量 {p.Weight}</span>")
                    .Append($"<span class=\"gm-mod-stat\">战车净SP余量 {netSp}</span>")
                    .Append("</div>")
                    .Append($"<div class=\"gm-mod-note\">火力+14% 攻击 · 轻量化-22% 重量{discountTag}</div>")
                    .Append("<div class=\"gm-mod-btns\">");
                if (atkMax)
                    sb.Append($"<button class=\"gm-cta gm-cta-disabled\" data-focus-cmd=\"{E(atkCmd)}\" disabled=\"disabled\"><span>火力+14%升星 ({atkCost} G) · 已满星</span></button>");
                else
                    sb.Append(GameBtn(atkCmd, $"火力+14%升星 ({atkCost} G)", atkCls));
                if (lightMax)
                    sb.Append($"<button class=\"gm-cta gm-cta-disabled\" data-focus-cmd=\"{E(lightCmd)}\" disabled=\"disabled\"><span>轻量化-22% ({lightCost} G) · 已达极限</span></button>");
                else
                    sb.Append(GameBtn(lightCmd, $"轻量化-22% ({lightCost} G)", lightCls));
                sb.Append("</div></div>");
            }
        }
        sb.Append("</div></div>");
        AppendTownActions(sb, run, isBetweenStage, true);
    }

    private sealed class SalvageRow
    {
        public string Command { get; init; } = "";
        public string Name { get; init; } = "";
        public string Category { get; init; } = "";
        public string Note { get; init; } = "";
        public int Refund { get; init; }
    }

    private static void AppendTownSalvageView(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap, bool isBetweenStage)
    {
        var rows = new List<SalvageRow>();
        int consumableShown = 0;
        foreach (var bag in snap.Bags)
        {
            bool equipmentBag = string.Equals(bag.Key, "equipment", StringComparison.Ordinal);
            bool consumableBag = string.Equals(bag.Key, "recovery", StringComparison.Ordinal)
                || string.Equals(bag.Key, "battle", StringComparison.Ordinal);
            if (!equipmentBag && !consumableBag) continue;
            foreach (var slot in bag.Slots.OrderBy(s => s.Index))
            {
                if (slot.Id == 0 || slot.Qty <= 0) continue;
                if (!equipmentBag)
                {
                    if (consumableShown >= 12) break;
                    consumableShown++;
                }
                var item = RoguelikeOriginalData.Item(slot.Id);
                string nm = RoguelikeOriginalData.ItemDisplayName(slot.Id);
                string cat = item != null
                    ? RoguelikeOriginalData.CategoryName(item.Cat)
                    : (string.IsNullOrWhiteSpace(slot.Category) ? "物品" : slot.Category);
                string bagLabel = string.IsNullOrWhiteSpace(bag.Title) ? bag.Key : bag.Title;
                rows.Add(new SalvageRow
                {
                    Command = $"orig_sell_bag:{bag.Key}:{slot.Index}",
                    Name = nm,
                    Category = cat,
                    Note = $"{bagLabel} · 第 {slot.Index + 1} 槽 · T{RoguelikeOriginalData.ItemTier(slot.Id)}",
                    Refund = (int)Math.Round(EstimateSalvageValue(slot.Id, false) * (double)run.EffectiveSalvageMultiplier),
                });
            }
        }
        foreach (var v in snap.Vehicles)
        {
            foreach (var slot in v.Slots.OrderBy(s => s.Index))
            {
                if (slot.Id == 0) continue;
                var vp = RoguelikeOriginalData.VehiclePart(slot.Id);
                string nm = vp != null && !string.IsNullOrWhiteSpace(vp.Name) ? vp.Name
                    : (!string.IsNullOrWhiteSpace(slot.Name) ? slot.Name : RoguelikeOriginalData.ItemDisplayName(slot.Id));
                string cat = vp != null ? RoguelikeOriginalData.CategoryName(vp.Cat) : "战车装备";
                string weightNote = vp != null && vp.Weight > 0 ? $"减重 -{vp.Weight}" : "减重 -0";
                rows.Add(new SalvageRow
                {
                    Command = $"orig_sell_veh:{v.Record}:{slot.Index}",
                    Name = nm,
                    Category = cat,
                    Note = $"{weightNote} · {v.Name}货架第 {slot.Index + 1} 格",
                    Refund = (int)Math.Round(EstimateSalvageValue(slot.Id, true) * (double)run.EffectiveSalvageMultiplier),
                });
            }
        }

        int total = rows.Count;
        int pageCount = Math.Max(1, (total + RoguelikeRuntime.SalvagePageSize - 1) / RoguelikeRuntime.SalvagePageSize);
        int page = Math.Clamp(RoguelikeRuntime.SalvagePage, 0, pageCount - 1);
        var pageRows = rows.Skip(page * RoguelikeRuntime.SalvagePageSize).Take(RoguelikeRuntime.SalvagePageSize).ToList();
        string? focused = RoguelikeRuntime.FocusedCommand;
        sb.Append("<div class=\"gm-salvage-wrap\">");
        sb.Append("<div class=\"gm-salvage-pager\">")
            .Append($"<span class=\"gm-salvage-count\">可回收 {total} 件 · 第 {page + 1}/{pageCount} 页（方向键自动翻页）</span>");
        if (pageCount > 1)
        {
            string prevCls = focused == "orig_salvage_page:-1" ? "gm-page-btn gm-focused" : "gm-page-btn";
            string nextCls = focused == "orig_salvage_page:1" ? "gm-page-btn gm-focused" : "gm-page-btn";
            sb.Append(GameBtn("orig_salvage_page:-1", "◀ 上一页", prevCls))
                .Append(GameBtn("orig_salvage_page:1", "下一页 ▶", nextCls));
        }
        sb.Append("</div>");
        if (total == 0)
        {
            sb.Append("<div class=\"gm-salvage-empty\">当前背包与战车货架没有闲置装备可回收</div>");
        }
        else
        {
            sb.Append("<div class=\"gm-salvage-grid\">");
            foreach (var row in pageRows)
            {
                string rowCls = focused == row.Command ? "gm-salvage-row gm-focused" : "gm-salvage-row";
                sb.Append($"<div class=\"{rowCls}\" data-focus-cmd=\"{E(row.Command)}\">")
                    .Append("<div class=\"gm-salvage-info\">")
                    .Append("<div class=\"gm-salvage-head\">")
                    .Append($"<span class=\"gm-salvage-name\">{E(row.Name)}</span>")
                    .Append($"<span class=\"gm-salvage-cat\">{E(row.Category)}</span>")
                    .Append("</div>")
                    .Append($"<div class=\"gm-salvage-note\">{E(row.Note)}</div>")
                    .Append("</div>")
                    .Append(GameBtn(row.Command, $"变卖 +{row.Refund} G", "gm-salvage-btn", false))
                    .Append("</div>");
            }
            sb.Append("</div>");
        }
        sb.Append("</div>");
        AppendTownActions(sb, run, isBetweenStage, true);
    }

    private static int EstimateSalvageValue(int itemId, bool isVehiclePart)
    {
        double rate = RoguelikeConfig.Current.Economy.SalvageRefundRate;
        if (!double.IsFinite(rate)) rate = 0.45;
        rate = Math.Clamp(rate, 0.05, 1.0);
        if (isVehiclePart)
        {
            int price = RoguelikeOriginalData.VehiclePart(itemId)?.Price ?? 0;
            int value = price > 0
                ? (int)Math.Round(price * rate)
                : RoguelikeOriginalData.VehiclePartTier(itemId) * 160;
            return Math.Clamp(value, 60, 3500);
        }
        int itemPrice = RoguelikeOriginalData.Item(itemId)?.Price ?? 0;
        int itemValue = itemPrice > 0
            ? (int)Math.Round(itemPrice * rate)
            : RoguelikeOriginalData.ItemTier(itemId) * 90;
        return Math.Clamp(itemValue, 40, 2500);
    }

    internal static void AppendStarterDeck(StringBuilder sb, RoguelikeRunState run)
    {
        if (run.CurrentStarterChoices.Count == 0) run.RollStarterChoices();
        var diff = run.CurrentDifficulty;
        string? focused = RoguelikeRuntime.FocusedCommand;
        bool lActive = RoguelikeRuntime.LastLrPulseDir < 0 && Environment.TickCount64 - RoguelikeRuntime.LastLrPulseMs < 380;
        bool rActive = RoguelikeRuntime.LastLrPulseDir > 0 && Environment.TickCount64 - RoguelikeRuntime.LastLrPulseMs < 380;
        sb.Append("<div class=\"gm-hero\"><div class=\"gm-hero-title\">部署起步方案（15 层远征 · L/R 切换难度）</div>")
            .Append("<div class=\"gm-hero-sub\">高难度同步提升起步等级、资金、奖励等级与赠送战车</div></div>");
        sb.Append("<div class=\"gm-diff-bar\">")
            .Append(GameBtn("orig_diff_step:-1", "L", lActive ? "gm-lr-badge gm-lr-active" : "gm-lr-badge", false));
        foreach (var d in RogueDifficulties.All)
        {
            string cmd = $"orig_set_difficulty:{d.Id}";
            string cls = "gm-diff-btn"
                + (string.Equals(diff.Id, d.Id, StringComparison.Ordinal) ? " gm-diff-btn-active" : "")
                + (focused == cmd ? " gm-focused" : "");
            sb.Append(GameBtn(cmd, $"{d.Title} (Lv.{d.StartLevel})", cls));
        }
        sb.Append(GameBtn("orig_diff_step:1", "R", rActive ? "gm-lr-badge gm-lr-active" : "gm-lr-badge", false));
        sb.Append("</div>");
        sb.Append($"<div class=\"gm-diff-summary\">{E(diff.Summary)}</div>");
        var jobProf = run.CurrentStarterProfile;
        sb.Append("<div class=\"gm-diff-bar\">");
        sb.Append("<span class=\"gm-lr-badge\">MM3</span>");
        foreach (var p in RogueStarterProfiles.Mm3Jobs)
        {
            string cmd = $"orig_set_job:{p.Id}";
            string cls = "gm-diff-btn"
                + (string.Equals(jobProf.Id, p.Id, StringComparison.Ordinal) ? " gm-diff-btn-active" : "")
                + (focused == cmd ? " gm-focused" : "");
            sb.Append(GameBtn(cmd, p.Title, cls));
        }
        sb.Append("</div>");
        sb.Append("<div class=\"gm-diff-bar\">");
        sb.Append("<span class=\"gm-lr-badge\">MM2R</span>");
        foreach (var p in RogueStarterProfiles.Mm2rPresets)
        {
            string cmd = $"orig_set_job:{p.Id}";
            string cls = "gm-diff-btn"
                + (string.Equals(jobProf.Id, p.Id, StringComparison.Ordinal) ? " gm-diff-btn-active" : "")
                + (focused == cmd ? " gm-focused" : "");
            sb.Append(GameBtn(cmd, p.Title, cls));
        }
        sb.Append("</div>");
        string packHint = jobProf.CharacterPackId == null
            ? ""
            : RoguelikeOriginalNative.IsCharacterPackInstalled(jobProf.CharacterPackId)
                ? $" · 外观包已安装：{jobProf.CharacterPackId}.mmchar"
                : Mm2rRomAssetProvider.IsAvailable
                    ? $" · 2R直读源：{Mm2rRomAssetProvider.GetSummary().Status}"
                    : " · 放入 data/mm2r.nds 可直读 2R 资产";
        sb.Append($"<div class=\"gm-diff-summary\">[{E(jobProf.SourceGame)}] {E(jobProf.Title)}：{E(jobProf.Summary)}{E(packHint)}</div>");
        sb.Append("<div class=\"gm-deck\">");
        int idx = 1;
        foreach (var kit in run.CurrentStarterChoices)
        {
            string cmd = $"orig_apply_starter:{kit.Id}";
            string focusCls = focused == cmd ? " gm-focused" : "";
            bool hasDiffVeh = kit.StarterVehicleRecord < 0 && diff.StarterVehicleOverride >= 0;
            string cardCls = (kit.StarterVehicleRecord >= 0 || hasDiffVeh) ? $"gm-card gm-card-vehicle{focusCls}"
                : kit.StarterRecruitClassId >= 0 ? $"gm-card gm-card-recruit{focusCls}"
                : $"gm-card gm-card-supply{focusCls}";
            string ctaCls = (kit.StarterVehicleRecord >= 0 || hasDiffVeh) ? "gm-cta gm-cta-vehicle"
                : kit.StarterRecruitClassId >= 0 ? "gm-cta gm-cta-recruit"
                : "gm-cta gm-cta-supply";
            int totalGold = kit.BonusGold + diff.BonusGold;
            sb.Append($"<div class=\"{cardCls}\" data-roguelike=\"{E(cmd)}\" data-focus-cmd=\"{E(cmd)}\">")
                .Append($"<div class=\"gm-card-head\"><span class=\"gm-card-code\">KIT-0{idx++}</span><span class=\"gm-card-tag\">{E(kit.Archetype)}</span></div>")
                .Append($"<div class=\"gm-card-title\">{E(kit.Title)}</div>")
                .Append("<div class=\"gm-pills\">");
            sb.Append($"<span class=\"gm-pill gm-pill-gold\">+{totalGold} G</span>");
            sb.Append($"<span class=\"gm-pill gm-pill-stat\">Lv.{diff.StartLevel}</span>");
            if (diff.ExtraRewardLevels > 0) sb.Append($"<span class=\"gm-pill gm-pill-gold\">奖励+{diff.ExtraRewardLevels}级</span>");
            if (kit.StarterVehicleRecord >= 0) sb.Append($"<span class=\"gm-pill gm-pill-gold\">战车:{E(RoguelikeOriginalData.VehicleDefaultName(kit.StarterVehicleRecord))}</span>");
            else if (hasDiffVeh) sb.Append($"<span class=\"gm-pill gm-pill-gold\">难度赠车:{E(RoguelikeOriginalData.VehicleDefaultName(diff.StarterVehicleOverride))}</span>");
            if (kit.StarterRecruitClassId >= 0) sb.Append($"<span class=\"gm-pill gm-pill-stat\">同伴:{E(RoguelikeOriginalData.JobName(kit.StarterRecruitClassId))}</span>");
            if (kit.HpPenaltyPercent > 0) sb.Append($"<span class=\"gm-pill gm-pill-stat\">HP-{kit.HpPenaltyPercent}%</span>");
            sb.Append("</div>");
            if (kit.StarterVehicleRecord >= 0)
            {
                string vehPreview = RoguelikeOriginalNative.BuildVehiclePreviewSummary(kit.StarterVehicleRecord);
                if (!string.IsNullOrWhiteSpace(vehPreview))
                    sb.Append($"<div class=\"gm-veh-spec\">{E(vehPreview)}</div>");
            }
            else if (hasDiffVeh)
            {
                string vehPreview = RoguelikeOriginalNative.BuildVehiclePreviewSummary(diff.StarterVehicleOverride);
                if (!string.IsNullOrWhiteSpace(vehPreview))
                    sb.Append($"<div class=\"gm-veh-spec\">[难度赠车] {E(vehPreview)}</div>");
            }
            AppendItemEffectList(sb, kit.Items);
            sb.Append($"<div class=\"gm-card-desc\">{E(kit.Summary)}</div>")
                .Append("<div class=\"gm-spacer\"></div>")
                .Append(GameBtn(cmd, "确认部署", ctaCls, false))
                .Append("</div>");
        }
        sb.Append("</div>");
        string rerollCls = focused == "orig_reroll_starters" ? "gm-btn gm-btn-shop gm-focused" : "gm-btn gm-btn-shop";
        sb.Append("<div class=\"gm-town-actions\">")
            .Append(GameBtn("orig_reroll_starters", "随机重抽起步方案 (免费)", rerollCls))
            .Append("</div>");
    }

    private static void AppendRewardDeck(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap)
    {
        sb.Append("<div class=\"gm-hero\"><div class=\"gm-hero-title\">战区突破 · 选择补给</div>")
            .Append($"<div class=\"gm-hero-sub\">SECTOR 0{run.Stage} 已清剿 · 三选一立即生效</div></div>");
        sb.Append("<div class=\"gm-deck\">");
        int idx = 1;
        foreach (var r in run.PendingRewards)
        {
            (string cardCls, string ctaCls, string tag) = r.Id switch
            {
                "gear" => ("gm-card gm-card-vehicle", "gm-cta gm-cta-vehicle", "强力武装"),
                "train" => ("gm-card gm-card-recruit", "gm-cta gm-cta-recruit", "特训整备"),
                "chip" => ("gm-card gm-card-chip", "gm-cta gm-cta-chip", "BS 芯片"),
                "chest" => ("gm-card gm-card-supply", "gm-cta gm-cta-supply", "战利宝箱"),
                _ => ("gm-card gm-card-supply", "gm-cta gm-cta-supply", "整备补给"),
            };

            string cmd = $"orig_reward:{r.Id}";
            if (RoguelikeRuntime.FocusedCommand == cmd) cardCls += " gm-focused";
            sb.Append($"<div class=\"{cardCls}\" data-roguelike=\"{E(cmd)}\" data-focus-cmd=\"{E(cmd)}\">")
                .Append($"<div class=\"gm-card-head\"><span class=\"gm-card-code\">RW-0{idx++}</span><span class=\"gm-card-tag\">{tag}</span></div>")
                .Append($"<div class=\"gm-card-title\">{E(r.Title)}</div>")
                .Append("<div class=\"gm-pills\">");
            if (r.LevelGain > 0) sb.Append($"<span class=\"gm-pill gm-pill-gold\">+{r.LevelGain} 级</span>");
            if (r.Gold > 0) sb.Append($"<span class=\"gm-pill gm-pill-gold\">+{r.Gold} G</span>");
            if (r.PartyExp > 0) sb.Append($"<span class=\"gm-pill gm-pill-stat\">+{r.PartyExp} EXP</span>");
            if (r.FullHeal) sb.Append("<span class=\"gm-pill gm-pill-stat\">复活回满</span>");
            if (r.RepairVehicles) sb.Append("<span class=\"gm-pill gm-pill-stat\">全修补弹</span>");
            if (r.FreeWeaponStarUp) sb.Append("<span class=\"gm-pill gm-pill-gold\">免费武器升星</span>");
            if (r.Id == "chip") sb.Append($"<span class=\"gm-pill gm-pill-gold\">BS芯片 {run.ActiveChipIds.Count}/{run.EffectiveMaxChips}</span>");
            sb.Append("</div>");
            if (r.Items.Length > 0 || (r.VehicleItems != null && r.VehicleItems.Length > 0))
            {
                sb.Append("<div class=\"gm-item-list\">");
                foreach (var (itemId, qty) in r.Items)
                {
                    var item = RoguelikeOriginalData.Item(itemId);
                    string nm = item?.DisplayName ?? $"#{itemId}";
                    string catName = item != null ? RoguelikeOriginalData.CategoryName(item.Cat) : "物品";
                    string eff = RoguelikeOriginalData.ItemEffectSummary(itemId);
                    string cmp = BuildCompareHtml(snap, itemId, false);
                    sb.Append("<div class=\"gm-item-box\">")
                        .Append($"<div class=\"gm-item-top\"><span class=\"gm-item-name\">{E(nm)} ×{qty}</span><span class=\"gm-item-cat\">{E(catName)}</span></div>")
                        .Append($"<div class=\"gm-cmp-line\">{FormatTierBadge(RoguelikeOriginalData.ItemTier(itemId))}{cmp}</div>")
                        .Append($"<div class=\"gm-item-effect\">{E(eff)}</div>")
                        .Append("</div>");
                }
                if (r.VehicleItems != null)
                {
                    foreach (var (vItemId, vQty) in r.VehicleItems)
                    {
                        var vp = RoguelikeOriginalData.VehiclePart(vItemId);
                        string nm = vp?.Name ?? $"战车装备 #{vItemId}";
                        string catName = vp != null ? RoguelikeOriginalData.CategoryName(vp.Cat) : "战车武器";
                        string eff = RoguelikeOriginalData.VehiclePartEffectSummary(vItemId);
                        string cmp = BuildCompareHtml(snap, vItemId, true);
                        sb.Append("<div class=\"gm-item-box\">")
                            .Append($"<div class=\"gm-item-top\"><span class=\"gm-item-name\">{E(nm)} ×{vQty}</span><span class=\"gm-item-cat\">{E(catName)}</span></div>")
                            .Append($"<div class=\"gm-cmp-line\">{FormatTierBadge(RoguelikeOriginalData.VehiclePartTier(vItemId))}{cmp}</div>")
                            .Append($"<div class=\"gm-item-effect\">{E(eff)}</div>")
                            .Append("</div>");
                    }
                }
                sb.Append("</div>");
            }
            sb.Append($"<div class=\"gm-card-desc\">{E(r.Description)}</div>")
                .Append("<div class=\"gm-spacer\"></div>")
                .Append(GameBtn($"orig_reward:{r.Id}", "立即领取", ctaCls, false))
                .Append("</div>");
        }
        sb.Append("</div>");
    }

    /* =====================================================================
       v1.2 稀有度徽章与实时装备属性对比（只读原版主存，不写回任何数据）
       ===================================================================== */
    internal static string FormatTierBadge(int tier)
    {
        int t = Math.Clamp(tier <= 0 ? 1 : tier, 1, 5);
        string label = t switch { 1 => "常见", 2 => "精良", 3 => "稀有", 4 => "史诗", _ => "传说" };
        return $"<span class=\"gm-tier-badge gm-tier-{t}\">T{t} {label}</span>";
    }

    private const int RamBaseV12 = 0x02000000;
    private const int RamBytesV12 = 0x400000;
    private const int HumanBaseV12 = 0x021A0BCC;
    private const int HumanStrideV12 = 0x70;
    private const int VehicleBaseV12 = 0x021A1B8C;
    private const int VehicleStrideV12 = 0x256;
    private const int VehiclePartsV12 = 0x14;
    private const int VehicleSlotStrideV12 = 0x14;
    private static int MinVehicleSpMarginV12 => Math.Max(0, RoguelikeConfig.Current.Vehicles.MinSafeSpMargin);

    private static int RamU16(byte[] ram, int address)
    {
        int offset = address - RamBaseV12;
        if (offset < 0 || offset + 1 >= ram.Length) return 0;
        return ram[offset] | (ram[offset + 1] << 8);
    }

    internal static string BuildCompareHtml(RogueOriginalSnapshot snap, int itemId, bool isVehiclePart)
    {
        try
        {
            byte[]? ram = NTRModern.WanHooks.MainRam;
            if (ram == null || ram.Length < RamBytesV12) return "";
            return isVehiclePart
                ? BuildVehicleCompareHtml(snap, itemId, ram)
                : BuildHumanCompareHtml(snap, itemId, ram);
        }
        catch
        {
            return "";
        }
    }

    private static string BuildHumanCompareHtml(RogueOriginalSnapshot snap, int itemId, byte[] ram)
    {
        var item = RoguelikeOriginalData.Item(itemId);
        int cat = item?.Cat ?? 0;
        if (cat is < 1 or > 6) return "";
        int slotOffset = cat switch
        {
            1 => 0x2A,
            2 => 0x30,
            3 => 0x32,
            5 => 0x34,
            4 => 0x36,
            6 => 0x38,
            _ => -1,
        };
        if (slotOffset < 0) return "";
        int rec = snap.Party.Length > 0 ? snap.Party[0] : -1;
        if (rec is < 0 or >= 10) return "";
        int curId = RamU16(ram, HumanBaseV12 + rec * HumanStrideV12 + slotOffset);
        if (curId == 0)
            return "<span class=\"gm-cmp gm-cmp-up\">空槽可直装 ★</span>";
        bool weapon = cat == 1;
        string statLabel = weapon ? "攻" : "防";
        int nextStat = weapon
            ? (RoguelikeOriginalData.ItemEffect(itemId)?.Atk ?? 0)
            : (RoguelikeOriginalData.ItemEffect(itemId)?.Def ?? 0);
        var curEff = RoguelikeOriginalData.ItemEffect(curId);
        int curStat = weapon ? (curEff?.Atk ?? 0) : (curEff?.Def ?? 0);
        int diff = nextStat - curStat;
        if (diff > 0) return $"<span class=\"gm-cmp gm-cmp-up\">{statLabel}+{diff} ▲</span>";
        if (diff < 0) return $"<span class=\"gm-cmp gm-cmp-down\">{statLabel}{diff} ▼</span>";
        return "<span class=\"gm-cmp gm-cmp-eq\">同档</span>";
    }

    private static string BuildVehicleCompareHtml(RogueOriginalSnapshot snap, int itemId, byte[] ram)
    {
        var part = RoguelikeOriginalData.VehiclePart(itemId);
        if (part == null) return "";
        if (snap.Vehicles.Count == 0) return "";
        var first = snap.Vehicles[0];
        int v = VehicleBaseV12 + first.Record * VehicleStrideV12;
        if (part.Cat == 12)
        {
            int curId = RamU16(ram, v + 0x3C);
            int curLoad = curId != 0 ? RamU16(ram, v + 0x48) : 0;
            int diff = part.Atk - curLoad;
            if (diff > 0) return $"<span class=\"gm-cmp gm-cmp-up\">载重+{diff} ▲</span>";
            if (diff < 0) return $"<span class=\"gm-cmp gm-cmp-down\">载重{diff} ▼</span>";
            return "<span class=\"gm-cmp gm-cmp-eq\">载重同档</span>";
        }
        if (part.Cat == 13)
        {
            int cAddr = v + 0x28;
            int curId = RamU16(ram, cAddr);
            int curPerf = curId != 0 ? RamU16(ram, cAddr + 0x0C) + RamU16(ram, cAddr + 0x0E) : 0;
            int nextPerf = part.Atk + part.MaxAmmo;
            int diff = nextPerf - curPerf;
            if (diff > 0) return $"<span class=\"gm-cmp gm-cmp-up\">性能+{diff} ▲</span>";
            if (diff < 0) return $"<span class=\"gm-cmp gm-cmp-down\">性能{diff} ▼</span>";
            return "<span class=\"gm-cmp gm-cmp-eq\">性能同档</span>";
        }
        if (part.Cat is < 14 or > 16) return "";
        bool safe = false;
        foreach (var owned in snap.Vehicles)
        {
            int addr = VehicleBaseV12 + owned.Record * VehicleStrideV12;
            int netSp = RoguelikeOriginalNative.ComputeVehicleNetSp(ram, addr);
            if (netSp - part.Weight >= MinVehicleSpMarginV12) { safe = true; break; }
        }
        if (!safe)
            return "<span class=\"gm-cmp gm-cmp-warn\">载重预警 · 需先升引擎</span>";
        int neededHole = part.Cat == 14 ? 1 : part.Cat == 15 ? 2 : 3;
        int bestAtk = -1;
        foreach (var owned in snap.Vehicles)
        {
            int addr = VehicleBaseV12 + owned.Record * VehicleStrideV12;
            int[] holes = RoguelikeOriginalData.VehicleChassisHoles(owned.Record);
            for (int h = 0; h < Math.Min(5, holes.Length); h++)
            {
                if (holes[h] != neededHole) continue;
                int slotAddr = addr + VehiclePartsV12 + (4 + h) * VehicleSlotStrideV12;
                int curId = RamU16(ram, slotAddr);
                if (curId == 0) continue;
                var curPart = RoguelikeOriginalData.VehiclePart(curId);
                if (curPart == null) continue;
                if (curPart.Atk > bestAtk) bestAtk = curPart.Atk;
            }
        }
        if (bestAtk < 0)
            return $"<span class=\"gm-cmp gm-cmp-up\">净载重余量安全 · 攻 {part.Atk}</span>";
        int atkDiff = part.Atk - bestAtk;
        if (atkDiff > 0) return $"<span class=\"gm-cmp gm-cmp-up\">攻+{atkDiff} ▲</span>";
        if (atkDiff < 0) return $"<span class=\"gm-cmp gm-cmp-down\">攻{atkDiff} ▼</span>";
        return "<span class=\"gm-cmp gm-cmp-eq\">同档</span>";
    }

    private static void AppendItemEffectList(StringBuilder sb, (int ItemId, int Qty)[] items)
    {
        sb.Append("<div class=\"gm-item-list\">");
        foreach (var (itemId, qty) in items)
        {
            var item = RoguelikeOriginalData.Item(itemId);
            string nm = item?.DisplayName ?? $"#{itemId}";
            string catName = item != null ? RoguelikeOriginalData.CategoryName(item.Cat) : "物品";
            string eff = RoguelikeOriginalData.ItemEffectSummary(itemId);
            sb.Append("<div class=\"gm-item-box\">")
                .Append($"<div class=\"gm-item-top\"><span class=\"gm-item-name\">{E(nm)} ×{qty}</span><span class=\"gm-item-cat\">{E(catName)}</span></div>")
                .Append($"<div class=\"gm-item-effect\">{E(eff)}</div>")
                .Append("</div>");
        }
        sb.Append("</div>");
    }

    internal static void AppendPostBattleEventView(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap)
    {
        var report = run.PostBattleReport!;
        sb.Append("<div class=\"gm-hero\">")
            .Append($"<div class=\"gm-hero-title\">战斗结算 · 第 {report.Stage} 层突破</div>")
            .Append($"<div class=\"gm-hero-sub\">已击破「{E(report.DefeatedTitle)}」</div>")
            .Append("</div>");

        sb.Append("<div class=\"gm-settle-panel\">");
        sb.Append("<div class=\"gm-settle-stats\">");
        sb.Append("<span class=\"gm-pill gm-pill-gold\">战斗胜利</span>");
        if (report.BountyPayout > 0)
            sb.Append($"<span class=\"gm-pill gm-pill-gold\">悬赏/赏金 +{report.BountyPayout} G</span>");
        if (!string.IsNullOrWhiteSpace(report.RecoveryNote))
            sb.Append($"<span class=\"gm-pill gm-pill-stat\">{E(report.RecoveryNote)}</span>");
        sb.Append("</div>");

        if (report.SpecialEvent is { } ev)
        {
            (string evTag, string evCls, string evBtn) = ev.Kind switch
            {
                RogueEventKind.RecruitAlly => ("队友加入", "gm-settle-event gm-settle-recruit", "邀请入队"),
                RogueEventKind.RecruitPochy => ("救助波奇", "gm-settle-event gm-settle-recruit", "收编波奇"),
                RogueEventKind.AcquireVehicle => ("战车缴获", "gm-settle-event gm-settle-vehicle", "接收战车"),
                _ => ("战后事件", "gm-settle-event", "处理事件"),
            };
            sb.Append($"<div class=\"{evCls}\">")
                .Append($"<div class=\"gm-card-head\"><span class=\"gm-card-code\">POST-EVENT</span><span class=\"gm-card-tag\">{E(evTag)}</span></div>")
                .Append($"<div class=\"gm-card-title\">{E(ev.Title)}</div>")
                .Append($"<div class=\"gm-card-desc\">{E(ev.Description)}</div>");
            if (report.SpecialEventClaimed)
            {
                sb.Append($"<div class=\"gm-settle-done\">已完成：{E(report.SpecialEventNote)}</div>");
            }
            else
            {
                string claimCls = RoguelikeRuntime.FocusedCommand == "orig_post_battle_claim"
                    ? "gm-cta gm-cta-recruit gm-focused"
                    : "gm-cta gm-cta-recruit";
                sb.Append(GameBtn("orig_post_battle_claim", evBtn, claimCls, true));
            }
            sb.Append("</div>");
        }
        else
        {
            sb.Append("<div class=\"gm-settle-empty\">战后巡查完毕 · 周边暂无新的队友或空投信号</div>");
        }

        string nextCls = RoguelikeRuntime.FocusedCommand == "orig_post_battle_next"
            ? "gm-cta gm-cta-vehicle gm-focused"
            : "gm-cta gm-cta-vehicle";
        sb.Append("<div class=\"gm-settle-actions\">")
            .Append(GameBtn("orig_post_battle_next", "前往战利品三选一 →", nextCls, true))
            .Append("</div></div>");
    }

    internal static void AppendVehicleAssignView(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap)
    {
        int pendingRec = RoguelikeRuntime.PendingNewVehicleRecord;
        bool hasPending = pendingRec >= 0;
        string? focused = RoguelikeRuntime.FocusedCommand;

        sb.Append("<div class=\"gm-hero\">")
            .Append($"<div class=\"gm-hero-title\">{(hasPending ? $"战车槽位已满 · 配置/替换新战车「{E(RoguelikeOriginalData.VehicleDefaultName(pendingRec))}」" : "战车乘坐关系配置")}</div>")
            .Append($"<div class=\"gm-hero-sub\">{(hasPending ? "当前 4 个战车位已占用，请选择要替换的现有战车或放弃折算 +500 G" : "可在此直接切换各队员乘坐哪台战车或步行，完成后继续")}</div>")
            .Append("</div>");

        sb.Append("<div class=\"gm-supply-panel\">");
        if (hasPending)
        {
            string preview = RoguelikeOriginalNative.BuildVehiclePreviewSummary(pendingRec);
            if (!string.IsNullOrWhiteSpace(preview))
                sb.Append($"<div class=\"gm-veh-spec\">新战车「{E(RoguelikeOriginalData.VehicleDefaultName(pendingRec))}」 · {E(preview)}</div>");

            sb.Append("<div class=\"gm-supply-list\">");
            byte[]? ram = null;
            try { ram = NTRModern.WanHooks.MainRam; } catch { }
            for (int slot = 0; slot < 4; slot++)
            {
                int oldRec = -1;
                if (ram != null && ram.Length >= 0x400000)
                {
                    oldRec = unchecked((sbyte)ram[0x0219F7FC - 0x02000000 + slot]);
                }
                string slotLabel = slot == 3 ? "牵引位" : $"第 {slot + 1} 驾驶位";
                string oldName = oldRec is >= 0 and < 12
                    ? RoguelikeOriginalData.VehicleDefaultName(oldRec)
                    : "空位";
                string cmd = $"orig_veh_replace:{slot}";
                string cls = focused == cmd ? "gm-supply-row gm-focused" : "gm-supply-row";
                string focusMark = focused == cmd ? "<span class=\"gm-focus-pill\">▶ 替换</span>" : "";
                sb.Append($"<div class=\"{cls}\" data-roguelike=\"{E(cmd)}\" data-focus-cmd=\"{E(cmd)}\">")
                    .Append("<div class=\"gm-supply-info\">")
                    .Append($"<div class=\"gm-supply-head\"><span class=\"gm-card-tag\">{E(slotLabel)}</span><span class=\"gm-supply-title\">替换「{E(oldName)}」</span>{focusMark}</div>")
                    .Append($"<div class=\"gm-supply-desc\">将此槽位更换为新战车「{E(RoguelikeOriginalData.VehicleDefaultName(pendingRec))}」（自动随机配装）</div>")
                    .Append("</div>")
                    .Append("<div class=\"gm-supply-cost\">替换此车</div>")
                    .Append("</div>");
            }
            sb.Append("</div>");

            string disCls = focused == "orig_veh_discard" ? "gm-cta gm-cta-boss gm-focused" : "gm-cta gm-cta-boss";
            sb.Append("<div class=\"gm-settle-actions\">")
                .Append(GameBtn("orig_veh_discard", "放弃新战车 · 折算 +500 G", disCls, true))
                .Append("</div>");
        }
        else
        {
            sb.Append("<div class=\"gm-settle-empty\">可在下方角色面板直接按「乘降 ⇄」自由调整每位队员乘坐哪台战车或步行</div>");
        }

        string doneCls = focused == "orig_veh_done" ? "gm-cta gm-cta-recruit gm-focused" : "gm-cta gm-cta-recruit";
        sb.Append("<div class=\"gm-settle-actions\">")
            .Append(GameBtn("orig_veh_done", "完成乘坐配置 →", doneCls, true))
            .Append("</div></div>");
    }

    internal static void AppendSupplyStationView(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap)
    {
        int healCost = 100 + run.Stage * 20;
        int missingSp = 0, spCost = 0, missingAmmo = 0, ammoCost = 0;
        try
        {
            byte[]? ram = NTRModern.WanHooks.MainRam;
            if (ram != null && ram.Length >= 0x400000)
                (missingSp, spCost, missingAmmo, ammoCost) = RoguelikeOriginalNative.ComputeVehicleRefillCosts(ram);
        }
        catch { }
        int refillTotal = spCost + ammoCost;
        bool hasVeh = snap.Vehicles.Count > 0;
        string? focused = RoguelikeRuntime.FocusedCommand;

        sb.Append("<div class=\"gm-hero\">")
            .Append($"<div class=\"gm-hero-title\">前线补给点 · 第 {run.Stage} 层整备站</div>")
            .Append($"<div class=\"gm-hero-sub\">当前资金 {snap.Gold} G · 自由选择需要的补给项目（可多选，完毕后离开）</div>")
            .Append("</div>");

        sb.Append("<div class=\"gm-supply-panel\"><div class=\"gm-supply-list\">");

        void AddOpt(string optId, string tag, string title, string desc, string costText, bool disabled)
        {
            string cmd = $"orig_supply_opt:{optId}";
            bool used = run.UsedSupplyOptions.Contains(optId);
            string cls = "gm-supply-row";
            if (used || disabled) cls += " gm-supply-used";
            else if (focused == cmd) cls += " gm-focused";
            string attrs = used || disabled ? "" : $" data-roguelike=\"{E(cmd)}\" data-focus-cmd=\"{E(cmd)}\"";
            string focusMark = !used && !disabled && focused == cmd ? "<span class=\"gm-focus-pill\">▶ 已选中</span>" : "";
            sb.Append($"<div class=\"{cls}\"{attrs}>")
                .Append("<div class=\"gm-supply-info\">")
                .Append($"<div class=\"gm-supply-head\"><span class=\"gm-card-tag\">{E(tag)}</span><span class=\"gm-supply-title\">{E(title)}</span>{focusMark}</div>")
                .Append($"<div class=\"gm-supply-desc\">{E(desc)}</div>")
                .Append("</div>")
                .Append($"<div class=\"gm-supply-cost\">{(used ? "已使用" : E(costText))}</div>")
                .Append("</div>");
        }

        AddOpt("heal_full", "医疗", "全队医疗复活", "复活阵亡队友并回满全队 HP 与技能次数", $"{healCost} G", snap.Gold < healCost);
        AddOpt("refill_veh", "补给", "战车 SP / 弹药补满",
            hasVeh ? (refillTotal > 0 ? $"待补 SP:{missingSp} / 弹药:{missingAmmo}" : "所有战车 SP 与弹药已满") : "当前没有战车",
            refillTotal > 0 ? $"{refillTotal} G" : "无需补给",
            !hasVeh || refillTotal <= 0 || snap.Gold < refillTotal);
        AddOpt("repair_veh", "维修", "战车全修整备",
            hasVeh ? "修复所有破损战车部件并补满状态" : "当前没有战车",
            "180 G", !hasVeh || snap.Gold < 180);
        AddOpt("train_stats", "强化", "战地体能特训", "全队攻击 / 战斗 / 驾驶 / 破坏永久 +4", "220 G", snap.Gold < 220);
        AddOpt("free_rest", "营地", "免费营地小休", "回复存活队员 40% HP 并恢复技能次数（免费兜底）", "免费", false);

        sb.Append("</div>");

        string leaveCls = focused == "orig_leave_supply"
            ? "gm-cta gm-cta-recruit gm-focused"
            : "gm-cta gm-cta-recruit";
        sb.Append("<div class=\"gm-settle-actions\">")
            .Append(GameBtn("orig_leave_supply", "离开补给点 · 继续爬塔 →", leaveCls, true))
            .Append("</div></div>");
    }

    internal static void AppendSpireMapView(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap)
    {
        if (run.MapNodes.Count == 0) run.GenerateNodesForStage(snap);
        var reachableIds = new HashSet<string>(run.GetReachableMapNodes().Select(n => n.Id), StringComparer.Ordinal);
        var visitedIds = new HashSet<string>(run.VisitedMapNodeIds, StringComparer.Ordinal);
        var visibleIds = run.ComputeVisibleMapNodeIds(2);
        var sector = RoguelikeNarrative.GetSector(run.Stage);

        int winStart = RoguelikeRuntime.GetEffectiveMapWindowStart();
        int winEnd = Math.Min(RoguelikeRunState.MaxStages, winStart + 4);
        bool canPanLeft = winStart > 1;
        bool canPanRight = winEnd < RoguelikeRunState.MaxStages;

        sb.Append("<div class=\"gm-hero\">")
            .Append($"<div class=\"gm-hero-title\">15 层爬塔路线图 · 当前第 {winStart}-{winEnd} 层 // {E(sector.Code)} {E(sector.Name)}</div>")
            .Append($"<div class=\"gm-hero-sub\">词缀「{E(run.CurrentMutator.Title)}」：{E(run.CurrentMutator.Summary)} · B5/B10/B15 赏金首 · ↑/↓选分支 · L/R 翻页</div>")
            .Append("</div>");

        // 大尺寸 5 层视窗（dp），保证字大、卡大、连线端点精确对齐
        const double canvasW = 1280.0;
        const double canvasH = 446.0;
        const double topPad = 46.0;
        const double bottomPad = 14.0;
        const double colW = 216.0;
        const double usableW = canvasW - colW - 36.0;
        const double usableH = canvasH - topPad - bottomPad;

        double FloorX(int floor) => 18.0 + (floor - winStart) * (usableW / 4.0);

        var nodeRect = new Dictionary<string, (double X, double Y, double W, double H)>(StringComparer.Ordinal);

        for (int floor = winStart; floor <= winEnd; floor++)
        {
            var floorNodes = run.MapNodes.Where(n => n.Floor == floor).OrderBy(n => n.Lane).ToList();
            int count = Math.Max(1, floorNodes.Count);
            double nodeH = count switch
            {
                1 => 130.0,
                2 => 118.0,
                3 => 104.0,
                _ => 84.0,
            };
            double gap = count > 1 ? Math.Max(8.0, (usableH - count * nodeH) / (count + 1)) : (usableH - nodeH) * 0.5;
            double x = FloorX(floor);
            for (int i = 0; i < floorNodes.Count; i++)
            {
                double y = topPad + (count == 1 ? gap : gap + i * (nodeH + gap));
                nodeRect[floorNodes[i].Id] = (x, y, colW, nodeH);
            }
        }

        sb.Append("<div class=\"gm-spire-toolbar\">")
            .Append(GameBtn("orig_map_pan:-1", canPanLeft ? "◀ [L] 前面的层" : "◀ 已到起点", canPanLeft ? "gm-btn gm-btn-shop" : "gm-btn gm-btn-quiet", false))
            .Append($"<span class=\"gm-spire-range\">视野：{winStart} ~ {winEnd} / {RoguelikeRunState.MaxStages} 层</span>")
            .Append(GameBtn("orig_map_pan:1", canPanRight ? "后面的层 [R] ▶" : "已到终点 ▶", canPanRight ? "gm-btn gm-btn-shop" : "gm-btn gm-btn-quiet", false))
            .Append("</div>");

        sb.Append("<div class=\"gm-spire-canvas-wrap\"><div class=\"gm-spire-canvas\">");

        // 1. 绘制视窗内的连接线
        foreach (var src in run.MapNodes.Where(n => n.Floor >= winStart && n.Floor < winEnd))
        {
            if (!nodeRect.TryGetValue(src.Id, out var r1)) continue;
            double x1 = r1.X + r1.W - 4.0;
            double y1 = r1.Y + r1.H * 0.5;
            bool srcVisited = visitedIds.Contains(src.Id);
            bool srcCur = string.Equals(run.CurrentMapNodeId, src.Id, StringComparison.Ordinal);
            bool srcVisible = visibleIds.Contains(src.Id);

            foreach (string dstId in src.NextIds)
            {
                if (!nodeRect.TryGetValue(dstId, out var r2)) continue;
                double x2 = r2.X + 4.0;
                double y2 = r2.Y + r2.H * 0.5;
                double dx = x2 - x1;
                double dy = y2 - y1;
                double len = Math.Sqrt(dx * dx + dy * dy);
                double deg = Math.Atan2(dy, dx) * (180.0 / Math.PI);

                bool dstVisited = visitedIds.Contains(dstId);
                bool dstReachable = reachableIds.Contains(dstId);
                bool dstVisible = visibleIds.Contains(dstId);
                string edgeCls = (srcVisited && dstVisited) ? "gm-spire-edge gm-spire-edge-done"
                    : (srcCur && dstReachable) || (!visitedIds.Any() && reachableIds.Contains(src.Id) && dstVisible)
                        ? "gm-spire-edge gm-spire-edge-active"
                        : (srcVisible && dstVisible) ? "gm-spire-edge"
                        : "gm-spire-edge gm-spire-edge-fog";

                sb.Append(FormattableString.Invariant(
                    $"<div class=\"{edgeCls}\" style=\"left:{x1:0.0}dp;top:{y1:0.0}dp;width:{len:0.0}dp;transform:rotate({deg:0.00}deg);\"></div>"));
            }
        }

        // 2. 层标题
        for (int floor = winStart; floor <= winEnd; floor++)
        {
            int absStage = run.CurrentActIndex * RoguelikeRunState.MaxStages + floor;
            bool isBossFloor = floor is 5 or 10 or 15;
            double x = FloorX(floor);
            sb.Append(FormattableString.Invariant(
                $"<div class=\"gm-spire-floor-hdr{(isBossFloor ? " gm-spire-floor-boss" : "")}\" style=\"left:{x:0.0}dp;width:{colW:0.0}dp;\">{(isBossFloor ? $"B{absStage} 赏金首" : $"第 {absStage} 层")}</div>"));
        }

        // 3. 大尺寸节点卡片（迷雾隐藏非可达/超距节点）
        string? focused = RoguelikeRuntime.FocusedCommand;
        foreach (var mn in run.MapNodes.Where(n => n.Floor >= winStart && n.Floor <= winEnd).OrderBy(n => n.Floor).ThenBy(n => n.Lane))
        {
            if (!nodeRect.TryGetValue(mn.Id, out var r)) continue;
            var ev = mn.Event;
            bool reachable = reachableIds.Contains(mn.Id);
            bool visited = visitedIds.Contains(mn.Id);
            bool visible = visibleIds.Contains(mn.Id);
            string cmd = $"orig_event:{ev.Id}";
            bool isFocused = reachable && focused == cmd;

            string posStyle = FormattableString.Invariant(
                $"left:{r.X:0.0}dp;top:{r.Y:0.0}dp;width:{r.W:0.0}dp;height:{r.H:0.0}dp;");

            if (!visible)
            {
                sb.Append($"<div class=\"gm-spire-node gm-sn-fog\" style=\"{posStyle}\">")
                    .Append("<div class=\"gm-sn-head\"><span class=\"gm-sn-badge\">未知</span><span class=\"gm-sn-state\">迷雾</span></div>")
                    .Append("<div class=\"gm-sn-title\">？？？</div>")
                    .Append("<div class=\"gm-sn-meta\">前方视野未覆盖</div>")
                    .Append("</div>");
                continue;
            }

            (string badge, string typeCls) = ev.Kind switch
            {
                RogueEventKind.BountyBoss => ("赏金首", "gm-sn-boss"),
                RogueEventKind.EliteBattle => ("精英战", "gm-sn-elite"),
                RogueEventKind.Shop => ("商店", "gm-sn-shop"),
                RogueEventKind.SupplyStation => ("补给点", "gm-sn-supply"),
                RogueEventKind.SupplyCache => ("宝箱", "gm-sn-treasure"),
                RogueEventKind.WastelandEncounter => ("奇遇", "gm-sn-event"),
                _ => ("遭遇战", "gm-sn-battle"),
            };

            string cls = $"gm-spire-node {typeCls}";
            if (visited) cls += " gm-sn-done";
            else if (reachable) cls += " gm-sn-open";
            else cls += " gm-sn-preview";
            if (isFocused) cls += " gm-focused";

            string attrs = reachable
                ? $" data-roguelike=\"{E(cmd)}\" data-focus-cmd=\"{E(cmd)}\""
                : "";
            sb.Append($"<div class=\"{cls}\" style=\"{posStyle}\"{attrs}>");
            sb.Append($"<div class=\"gm-sn-head\"><span class=\"gm-sn-badge\">{E(badge)}</span>");
            if (isFocused) sb.Append("<span class=\"gm-focus-pill\">▶ 选中</span>");
            else if (visited) sb.Append("<span class=\"gm-sn-state\">已通关</span>");
            else if (reachable) sb.Append("<span class=\"gm-sn-state gm-sn-go\">可前往</span>");
            sb.Append("</div>");

            sb.Append($"<div class=\"gm-sn-title\">{E(ev.Title)}</div>");
            if (ev.TargetEnemyHp > 0)
                sb.Append($"<div class=\"gm-sn-meta\">HP ~{ev.TargetEnemyHp} · {ev.EnemyDamageScale:0.##}×</div>");
            else if (ev.BountyRewardGold > 0)
                sb.Append($"<div class=\"gm-sn-meta\">悬赏 +{ev.BountyRewardGold} G</div>");
            else if (ev.BonusGold > 0)
                sb.Append($"<div class=\"gm-sn-meta\">+{ev.BonusGold} G · 补给</div>");
            else if (ev.Kind == RogueEventKind.Shop)
                sb.Append("<div class=\"gm-sn-meta\">武装/改造/回收</div>");
            else if (ev.Kind == RogueEventKind.SupplyStation)
                sb.Append("<div class=\"gm-sn-meta\">付费回复/维修/特训</div>");
            else if (ev.Kind == RogueEventKind.WastelandEncounter)
                sb.Append("<div class=\"gm-sn-meta\">随机事件抉择</div>");
            sb.Append("</div>");
        }

        sb.Append("</div></div>");
    }

    internal static void AppendEventDeck(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap)
    {
        if (run.CurrentNodes.Count == 0) run.GenerateNodesForStage(snap);
        bool isBossStage = run.CurrentNodes.Any(n => n.Kind == RogueEventKind.BountyBoss);
        var sector = RoguelikeNarrative.GetSector(run.Stage);
        string subTitle = isBossStage
            ? $"{sector.RadioBriefing} · 高危赏金首现身 · 词缀「{run.CurrentMutator.Title}」"
            : $"{sector.RadioBriefing} · 词缀「{run.CurrentMutator.Title}」：{run.CurrentMutator.Summary}";
        sb.Append($"<div class=\"gm-hero\"><div class=\"gm-hero-title\">{E(sector.Code)} · {E(sector.Name)} // 选择指令</div>")
            .Append($"<div class=\"gm-hero-sub\">{E(subTitle)}</div></div>");
        sb.Append("<div class=\"gm-deck\">");
        int idx = 1;
        foreach (var node in run.CurrentNodes)
        {
            (string tag, string cardCls, string ctaCls, string btnLabel) = node.Kind switch
            {
                RogueEventKind.BountyBoss => ("赏金首", "gm-card gm-card-boss", "gm-cta gm-cta-boss", "迎战赏金首"),
                RogueEventKind.EliteBattle => ("精英战", "gm-card gm-card-elite", "gm-cta gm-cta-elite", "迎战精英"),
                RogueEventKind.RecruitAlly => ("增援", "gm-card gm-card-recruit", "gm-cta gm-cta-recruit", "编入队伍"),
                RogueEventKind.RecruitPochy => ("救助波奇", "gm-card gm-card-recruit", "gm-cta gm-cta-recruit", "收编波奇"),
                RogueEventKind.AcquireVehicle => ("空投战车", "gm-card gm-card-vehicle", "gm-cta gm-cta-vehicle", "接收战车"),
                RogueEventKind.SupplyCache => ("战前整备", "gm-card gm-card-supply", "gm-cta gm-cta-supply", "领取整备"),
                RogueEventKind.WastelandEncounter => ("废土奇遇", "gm-card gm-card-encounter", "gm-cta gm-cta-encounter", "调查奇遇"),
                _ => ("遭遇战", "gm-card gm-card-battle", "gm-cta gm-cta-battle", "出发迎战"),
            };
            if (node.SavedRemainingHp > 0) btnLabel = "追击再战";

            string evCmd = $"orig_event:{node.Id}";
            if (RoguelikeRuntime.FocusedCommand == evCmd) cardCls += " gm-focused";
            bool isBountyBoss = node.Kind == RogueEventKind.BountyBoss;
            string wantedStrip = "";
            string bountyIntel = "";
            if (isBountyBoss)
            {
                string bountyText = node.BountyRewardGold > 0 ? $" · 悬赏 +{node.BountyRewardGold} G" : "";
                wantedStrip = $"<div class=\"gm-wanted-strip\">WANTED // 赏金通缉令{bountyText}</div>";
                bountyIntel = $"<div class=\"gm-bounty-intel\">{E(RoguelikeNarrative.GetBountyIntel(node.LeadMonsterId, node.Title))}</div>";
            }
            sb.Append($"<div class=\"{cardCls}\" data-roguelike=\"{E(evCmd)}\" data-focus-cmd=\"{E(evCmd)}\">")
                .Append($"<div class=\"gm-card-head\"><span class=\"gm-card-code\">OP-0{idx++}</span><span class=\"gm-card-tag\">{E(tag)}</span></div>")
                .Append(wantedStrip)
                .Append(bountyIntel)
                .Append($"<div class=\"gm-card-title\">{E(node.Title)}</div>");

            if (node.LeadMonsterId > 0)
            {
                string? pngPath = RoguelikeRunState.ResolveMonsterPortraitPath(node.LeadMonsterId);
                if (pngPath != null)
                {
                    string src = pngPath.Replace('\\', '/');
                    string frameCls = isBountyBoss ? "gm-mon-frame gm-mon-frame-boss" : "gm-mon-frame";
                    sb.Append($"<div class=\"{frameCls}\"><img class=\"gm-mon-img\" src=\"{E(src)}\"/></div>");
                }
            }

            sb.Append("<div class=\"gm-pills\">");
            if (node.TargetEnemyHp > 0 || node.SavedRemainingHp > 0)
            {
                if (node.SavedRemainingHp > 0)
                    sb.Append($"<span class=\"gm-pill gm-pill-gold\">残血追击：剩 {node.SavedRemainingHp}/{node.TargetEnemyHp} HP</span>");
                else
                    sb.Append($"<span class=\"gm-pill gm-pill-gold\">HP ~{node.TargetEnemyHp}</span>");
                sb.Append($"<span class=\"gm-pill gm-pill-stat\">伤害 {node.EnemyDamageScale:0.##}×</span>");
            }
            if (node.EnemyGroups is { Length: > 0 })
            {
                foreach (var g in node.EnemyGroups)
                {
                    if (g.Length < 2) continue;
                    var mon = RoguelikeOriginalData.Monster(g[0]);
                    if (mon != null)
                        sb.Append($"<span class=\"gm-pill gm-pill-stat\">{E(mon.DisplayName)} ×{g[1]}</span>");
                }
            }
            if (node.BonusGold > 0)
                sb.Append($"<span class=\"gm-pill gm-pill-gold\">+{node.BonusGold} G</span>");
            if (!isBountyBoss && node.BountyRewardGold > 0)
                sb.Append($"<span class=\"gm-pill gm-pill-gold\">赏金 +{node.BountyRewardGold} G</span>");
            if (node.Kind == RogueEventKind.RecruitAlly && node.RecruitRecord >= 0)
            {
                var rec = snap.Humans.FirstOrDefault(h => h.Record == node.RecruitRecord);
                if (rec != null)
                    sb.Append($"<span class=\"gm-pill gm-pill-stat\">{E(rec.JobName)} · Lv.同步主角</span>");
            }
            if (node.Kind == RogueEventKind.AcquireVehicle && node.VehicleRecord >= 0)
            {
                sb.Append($"<span class=\"gm-pill gm-pill-stat\">随机战车 #{node.VehicleRecord + 1}</span>");
            }
            sb.Append("</div>");

            if (node.DirectItems is { Length: > 0 })
                AppendItemEffectList(sb, node.DirectItems);

            sb.Append($"<div class=\"gm-card-desc\">{E(node.Description)}</div>")
                .Append("<div class=\"gm-spacer\"></div>")
                .Append(GameBtn($"orig_event:{node.Id}", btnLabel, ctaCls, false))
                .Append("</div>");
        }
        sb.Append("</div>");
    }

    internal static void AppendChoiceEncounterView(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap)
    {
        var enc = RoguelikeNarrative.FindEncounter(run.ActiveChoiceEncounterId);
        if (enc == null) return;
        sb.Append("<div class=\"gm-choice-panel\">")
            .Append($"<div class=\"gm-choice-location\">{E(enc.Location)}</div>")
            .Append($"<div class=\"gm-choice-title\">{E(enc.Title)}</div>")
            .Append($"<div class=\"gm-choice-narrative\">{E(enc.Narrative)}</div>")
            .Append("<div class=\"gm-choice-grid\">");
        foreach (var opt in enc.Options)
        {
            string cmd = $"orig_choice:{opt.Id}";
            string cls = "gm-choice-card" + (RoguelikeRuntime.FocusedCommand == cmd ? " gm-focused" : "");
            sb.Append($"<div class=\"{cls}\" data-roguelike=\"{E(cmd)}\" data-focus-cmd=\"{E(cmd)}\">")
                .Append($"<div class=\"gm-choice-label\">{E(opt.Label)}</div>")
                .Append($"<div class=\"gm-choice-hint\">{E(opt.EffectHint)}</div>");
            if (opt.RequiredJob != null)
            {
                bool met = (snap.Humans != null && snap.Humans.Any(h => h.Active &&
                    (string.Equals(h.JobName, opt.RequiredJob, StringComparison.Ordinal) ||
                     (opt.RequiredJob == "随行犬" && h.IsAnimal)))) ||
                    (opt.RequiredJob == "随行犬" && snap.Party is { Length: > 3 } && snap.Party[3] >= 0);
                if (met)
                    sb.Append($"<div class=\"gm-job-pass\">职业检定生效：{E(opt.RequiredJob)} · {E(opt.JobBonusHint ?? "额外加成")}</div>");
                else
                    sb.Append($"<div class=\"gm-job-miss\">职业检定：{E(opt.RequiredJob)}（当前未满足，按常规结算）</div>");
            }
            sb.Append("<div class=\"gm-spacer\"></div>")
                .Append(GameBtn(cmd, "执行抉择", "gm-cta gm-cta-encounter", false))
                .Append("</div>");
        }
        sb.Append("</div></div>");
    }

    internal static void AppendVictoryPanel(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap)
    {
        var diff = run.CurrentDifficulty;
        sb.Append("<div class=\"gm-dossier\">")
            .Append("<div class=\"gm-dossier-head\"><span class=\"gm-card-tag\">远征档案战报</span>")
            .Append($"<div class=\"gm-dossier-title\">{E(diff.ClearTitle)}</div>")
            .Append($"<div class=\"gm-hero-sub\">{E(diff.Title)} · {E(diff.Badge)} · 已完成 {RoguelikeRunState.MaxStages} 大战区主线</div></div>")
            .Append("<div class=\"gm-dossier-grid\">")
            .Append("<div class=\"gm-dossier-box\"><div class=\"gm-dossier-label\">远征战绩</div><div class=\"gm-dossier-list\">")
            .Append($"<div>通关难度：{E(diff.Title)}</div>")
            .Append($"<div>胜场：{run.ClearedBattles}</div>")
            .Append($"<div>化解奇遇：{run.ChoicesResolved}</div>")
            .Append($"<div>累计赏金：{run.TotalGoldEarned} G</div>")
            .Append($"<div>当前资金：{snap.Gold} G</div></div></div>")
            .Append("<div class=\"gm-dossier-box\"><div class=\"gm-dossier-label\">已击破赏金首</div><div class=\"gm-dossier-list\">");
        if (run.DefeatedBounties.Count == 0)
            sb.Append("<div>暂无通缉目标记录</div>");
        else
            foreach (var bounty in run.DefeatedBounties)
                sb.Append($"<div>◆ {E(Convert.ToString(bounty) ?? "")}</div>");
        sb.Append("</div></div>")
            .Append("<div class=\"gm-dossier-box\"><div class=\"gm-dossier-label\">已装配 BS 芯片</div><div class=\"gm-dossier-list gm-dossier-chips\">");
        if (run.ActiveChipIds.Count == 0)
            sb.Append("<div>未装配战术芯片</div>");
        else
            foreach (string chipId in run.ActiveChipIds)
            {
                var chip = RogueTacticalChips.Find(chipId);
                sb.Append($"<div>◇ {E(chip?.Title ?? chipId)}</div>");
            }
        sb.Append("</div></div>")
            .Append("<div class=\"gm-dossier-box\"><div class=\"gm-dossier-label\">最终阵容</div><div class=\"gm-dossier-list\">");
        var active = snap.Humans.Where(h => h.Active).OrderBy(h => h.PartySlot).ToList();
        if (active.Count == 0)
            sb.Append("<div>暂无队员记录</div>");
        else
            foreach (var h in active)
            {
                string name = !string.IsNullOrWhiteSpace(h.Name) ? h.Name : (h.IsAnimal ? "波奇" : $"队员 #{h.Record + 1}");
                string job = !string.IsNullOrWhiteSpace(h.JobName) ? h.JobName : "冒险者";
                sb.Append($"<div>{E(name)} / {E(job)} / Lv.{h.Level}</div>");
            }
        sb.Append("</div></div>")
            .Append("<div class=\"gm-dossier-box\"><div class=\"gm-dossier-label\">远征战车</div><div class=\"gm-dossier-list\">");
        if (snap.Vehicles.Count == 0)
            sb.Append("<div>本次远征未携战车</div>");
        else
            foreach (var v in snap.Vehicles)
                sb.Append($"<div>{E(v.Name)} · SP {v.Sp}/{v.MaxSp}</div>");
        sb.Append("</div></div></div><div class=\"gm-victory-actions\">")
            .Append(GameBtn("orig_continue_endless", "继续无尽远征", "gm-cta gm-cta-vehicle"))
            .Append(GameBtn("orig_new_run", "开始新远征", "gm-cta gm-cta-recruit"))
            .Append(GameBtn("orig_reset_seed", "重置种子档", "gm-btn"))
            .Append("</div></div>");
    }

    /* =====================================================================
       数据工具视图（保留全部原有 .ow-* 原始编辑页签与兼容性）
       ===================================================================== */
    private static string BuildDataToolsView(
        RogueOriginalSnapshot snap,
        string tab,
        string? status,
        bool error,
        int enemyId,
        int enemyCount)
    {
        var sb = new StringBuilder(24 * 1024);
        sb.Append("<div class=\"rl-shell\"><div class=\"ow-shell\">");
        sb.Append("<div class=\"ow-head\"><div><div class=\"ow-kicker\">DATA INSPECTOR · ORIGINAL RAM</div><div class=\"ow-title\">原版数据工具</div></div>");
        sb.Append("<div class=\"ow-actions\">");
        sb.Append(Button("orig_tab:run", "← 返回游戏界面", "btn-primary btn-sm"));
        sb.Append(Button("orig_native_menu", "打开原版菜单", "btn-ghost btn-sm"));
        sb.Append(Button("orig_refresh", "刷新", "btn-ghost btn-sm"));
        sb.Append(Button("orig_close", "关闭", "btn-ghost btn-sm"));
        sb.Append("</div></div>");
        AppendStatus(sb, string.IsNullOrEmpty(status) ? (snap.Connected ? snap.Status : null) : status, error);
        if (!snap.Connected)
        {
            sb.Append("<div class=\"ow-offline\"><div class=\"ow-offline-title\">原版主存尚未就绪</div><div class=\"ow-offline-text\">")
                .Append(E(snap.Status)).Append("</div></div></div></div>");
            return sb.ToString();
        }
        sb.Append("<div class=\"ow-status\">").Append(E(snap.Status)).Append("</div>");
        sb.Append("<div class=\"ow-toolbar\"><div class=\"ow-gold\"><span>原版金钱</span>")
            .Append(OrigInput("orig.gold", snap.Gold, "0..9999999，回车写回原版"))
            .Append("<span>G</span></div><div class=\"ow-tabs\">");
        string[] tabs = ["char", "pair", "bag", "vehicle", "enemy"];
        string[] labels = ["角色属性", "队伍配对", "原版背包", "战车装备", "指定敌人"];
        for (int i = 0; i < tabs.Length; i++)
            sb.Append($"<button class=\"ow-tab{(tab == tabs[i] ? " ow-tab-active" : "")}\" data-roguelike=\"orig_tab:{tabs[i]}\"><span>{labels[i]}</span></button>");
        sb.Append("</div></div><div class=\"ow-body\">");
        switch (tab)
        {
            case "pair": AppendOriginalParty(sb, snap); break;
            case "bag": AppendOriginalBags(sb, snap); break;
            case "vehicle": AppendOriginalVehicles(sb, snap); break;
            case "enemy": AppendOriginalMonsters(sb, snap, enemyId, enemyCount); break;
            default: AppendOriginalHumans(sb, snap); break;
        }
        sb.Append("</div></div></div>");
        return sb.ToString();
    }

    private static string E(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
            .Replace("\"", "&quot;").Replace("'", "&#39;");
    }

    private static string GameBtn(string command, string label, string cls, bool focusCmd = true)
        => $"<button class=\"{cls}\" data-roguelike=\"{E(command)}\"{(focusCmd ? $" data-focus-cmd=\"{E(command)}\"" : "")}><span>{E(label)}</span></button>";

    private static string Button(string command, string label, string style = "", bool disabled = false)
        => $"<button class=\"btn {style}\" data-roguelike=\"{E(command)}\"{(disabled ? " disabled=\"disabled\"" : "")}><span>{E(label)}</span></button>";

    private static string OrigInput(string path, int value, string hint = "")
        => $"<input class=\"ow-input\" type=\"text\" inputmode=\"numeric\" value=\"{value}\" maxlength=\"8\" data-roguelike-field=\"{E(path)}\" title=\"{E(hint)}\"/>";

    private static void AppendStatus(StringBuilder sb, string? text, bool error)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        sb.Append($"<div class=\"status{(error ? " status-error" : "")}\"><span class=\"status-dot\"></span><span class=\"status-text\">")
            .Append(E(text)).Append("</span></div>");
    }

    private static void AppendOriginalHumans(StringBuilder sb, RogueOriginalSnapshot snap)
    {
        sb.Append("<div class=\"ow-note\">直接编辑原版角色记录：等级、经验、当前/最大 HP、腕力、体力、速度、战斗等级、驾驶等级、破坏、男子气概。输入后按回车写回当前原版主存。</div>");
        if (snap.Humans.Count == 0)
        {
            sb.Append("<div class=\"ow-empty\">当前原版存档里没有已初始化的角色记录。</div>");
            return;
        }
        sb.Append("<div class=\"ow-human-grid\">");
        foreach (var h in snap.Humans)
        {
            string tag = h.Active ? $"出战 · {h.JobName} · 第 {h.PartySlot + 1} 位" : $"后备 · {h.JobName}";
            sb.Append($"<div class=\"ow-card{(h.Active ? " ow-card-active" : "")}\"><div class=\"ow-card-head\"><div class=\"ow-card-title\">{E(h.Label)}</div><span class=\"ow-badge\">{E(tag)}</span></div>");
            sb.Append("<div class=\"ow-field-row\"><label>等级</label>").Append(OrigInput($"orig.human.{h.Record}.level", h.Level, "原版 u16 等级，1..99")).Append("</div>");
            sb.Append("<div class=\"ow-field-row\"><label>经验</label>").Append(OrigInput($"orig.human.{h.Record}.exp", h.Exp, "原版 u32 经验")).Append("</div>");
            foreach (var st in h.Stats)
                sb.Append($"<div class=\"ow-field-row\"><label>{E(st.Label)}</label>").Append(OrigInput($"orig.human.{h.Record}.{st.Key}", st.Value, st.Key == "hp" ? "当前 HP，原版偏移 +0x18" : "原版角色记录原始字段")).Append("</div>");
            sb.Append("</div>");
        }
        sb.Append("</div>");
    }

    private static void AppendOriginalParty(StringBuilder sb, RogueOriginalSnapshot snap)
    {
        sb.Append("<div class=\"ow-note\">编辑原版队伍数组：第 1..3 位是人类出战位，第 4 位是原版随行犬位；填 1..10 指向原版角色记录，0 清空。</div><div class=\"ow-party-grid\">");
        for (int i = 0; i < 4; i++)
        {
            int shown = snap.Party[i] + 1;
            string role = i == 3 ? "第四位 · 原版动物位" : $"第 {i + 1} 位 · 人类";
            string who = snap.Party[i] < 0 ? "空位" : (i == 3 ? $"波奇 · 原版记录 {shown}" : $"{snap.Humans.FirstOrDefault(h => h.Record == snap.Party[i])?.Name ?? $"原版角色记录 {shown}"}");
            sb.Append($"<div class=\"ow-party-card\"><div class=\"ow-kicker\">PARTY SLOT {i + 1}</div><div class=\"ow-party-title\">{E(role)}</div><div class=\"ow-party-who\">{E(who)}</div><label>原版记录号（1..10；0 清空）</label>")
                .Append(OrigInput($"orig.party.{i}", Math.Max(0, shown), "0 = 空位；1..10 = 原版角色记录编号")).Append("</div>");
        }
        sb.Append("</div>");
    }

    private static void AppendOriginalBags(StringBuilder sb, RogueOriginalSnapshot snap)
    {
        sb.Append("<div class=\"ow-note\">以下全部是原版背包槽的实时内容。修改物品 ID 或数量后按回车写回；数量设为 0 清空该槽。</div><div class=\"ow-bags\">");
        foreach (var bag in snap.Bags)
        {
            sb.Append($"<div class=\"ow-bag\"><div class=\"ow-bag-head\"><div class=\"ow-bag-title\">{E(bag.Title)}</div><span class=\"ow-badge\">{bag.Used} / {bag.Capacity}</span></div><div class=\"ow-bag-note\">{E(bag.Note)}</div>");
            sb.Append("<div class=\"ow-slot-head\"><span>槽</span><span>原版物品 ID</span><span>数量</span><span>游戏原始名称</span></div>");
            var rows = new List<RogueOriginalBagSlot>(bag.Slots);
            int added = 0;
            for (int i = 0; i < bag.Capacity && added < 4; i++)
            {
                if (rows.Any(r => r.Index == i)) continue;
                rows.Add(new RogueOriginalBagSlot { Index = i, Id = 0, Qty = 0, Name = "空槽（输入原版物品 ID 添加）" });
                added++;
            }
            foreach (var s in rows.OrderBy(r => r.Index))
            {
                sb.Append($"<div class=\"ow-slot{(s.Id == 0 ? " ow-slot-empty" : "")}\"><span class=\"ow-slot-no\">{s.Index + 1}</span>");
                sb.Append(OrigInput($"orig.bag.{bag.Key}.{s.Index}.id", s.Id, "原版 ITEMLIST 物品 ID；0 清空"));
                sb.Append(OrigInput($"orig.bag.{bag.Key}.{s.Index}.qty", s.Qty, "数量；0 清空"));
                sb.Append($"<span class=\"ow-slot-name\">{E(s.Name)}<small>{E(s.Category)}</small></span></div>");
            }
            sb.Append("</div>");
        }
        sb.Append("</div>");
    }

    private static void AppendOriginalVehicles(StringBuilder sb, RogueOriginalSnapshot snap)
    {
        sb.Append("<div class=\"ow-note\">只显示原版队伍实际占用的战车记录。9 个装备槽位与原版货架均为 20 字节缓存记录，部件与货架只读；卸下货架物品会清空整条原版缓存。</div>");
        if (snap.Vehicles.Count == 0)
        {
            sb.Append("<div class=\"ow-empty\">当前原版队伍没有占用任何战车。</div>");
            return;
        }
        sb.Append("<div class=\"ow-bags\">");
        foreach (var v in snap.Vehicles)
        {
            sb.Append($"<div class=\"ow-bag\"><div class=\"ow-bag-head\"><div class=\"ow-bag-title\">{E(v.Label)}</div><span class=\"ow-badge\">SP {v.Sp}/{v.MaxSp} · 损 {v.DamagedParts} · 货架 {v.Slots.Count}/{v.Capacity}</span></div>");
            sb.Append("<div class=\"ow-slot-head\"><span>装备槽</span><span>原版 ID</span><span>当前装备</span></div>");
            for (int i = 0; i < 9; i++)
            {
                var part = v.Parts.FirstOrDefault(x => x.Index == i);
                sb.Append($"<div class=\"ow-slot{(part == null ? " ow-slot-empty" : "")}\"><span class=\"ow-slot-no\">{i + 1}</span><span class=\"ow-slot-no\">{part?.Id ?? 0}</span><span class=\"ow-slot-name\">{E(part?.Name ?? "空部件槽")}</span></div>");
            }
            sb.Append("<div class=\"ow-slot-head\"><span>货架</span><span>原版 ID</span><span>当前物品 / 操作</span></div>");
            for (int i = 0; i < v.Capacity; i++)
            {
                var s = v.Slots.FirstOrDefault(x => x.Index == i);
                sb.Append("<div class=\"ow-slot\"><span class=\"ow-slot-no\">").Append(i + 1).Append("</span><span class=\"ow-slot-no\">").Append(s?.Id ?? 0).Append("</span><span class=\"ow-slot-name\">").Append(E(s?.Name ?? "空槽")).Append("</span>");
                if (s != null) sb.Append(Button($"orig_clear_vehicle:{v.Record}:{i}", "卸下", "btn-ghost btn-sm"));
                sb.Append("</div>");
            }
            sb.Append("</div>");
        }
        sb.Append("</div>");
    }

    private static void AppendOriginalMonsters(StringBuilder sb, RogueOriginalSnapshot snap, int enemyId, int enemyCount)
    {
        sb.Append("<div class=\"ow-note\">从原版 ENE_MONSTER 表选择敌群，由原版战斗桥注入遇敌队列。</div>");
        sb.Append("<div class=\"ow-duel\"><div class=\"ow-duel-fields\"><label>敌人编号</label>").Append(OrigInput("orig.enemy.id", enemyId, "原版 ENE_MONSTER 编号")).Append("<label>同种数量（1..6）</label>").Append(OrigInput("orig.enemy.count", enemyCount, "原版单场最多 6 个可见敌人槽")).Append("</div>");
        var chosen = RoguelikeOriginalData.Monster(enemyId);
        if (chosen != null && chosen.Lvl > 0 && chosen.Hp > 0 && chosen.Id is >= 1 and <= RoguelikeOriginalData.MaxNativeBattleMonsterId)
        {
            string drops = chosen.Drops.Length == 0 ? "无" : string.Join(" / ", chosen.Drops.Select(d => $"{RoguelikeOriginalData.Item(d[0])?.DisplayName ?? $"#{d[0]}"}（原版值 {d[1]}）"));
            sb.Append("<div class=\"ow-duel-target\"><div class=\"ow-card-title\">当前指定：").Append($"#{chosen.Id} {E(chosen.DisplayName)}</div><div class=\"ow-mon-stats\">Lv.{chosen.Lvl} · HP {chosen.Hp} · 攻 {chosen.Atk} · 防 {chosen.Defense} · 速 {chosen.Spd} · 经验 {chosen.Exp} · {chosen.Money}G</div><div class=\"ow-mon-drops\">原版掉落项（原版值不是数量）：{E(drops)}</div></div>");
            sb.Append("<div class=\"ow-duel-action\">").Append(Button("orig_fight", $"约战 {chosen.DisplayName} ×{enemyCount}", "btn-primary")).Append("</div>");
        }
        else sb.Append("<div class=\"ow-empty\">当前编号没有可约战的有效怪物记录。</div>");
        sb.Append("</div><div class=\"ow-mon-grid\">");
        foreach (var m in RoguelikeOriginalData.Monsters.Where(m => m.Id is >= 1 and <= RoguelikeOriginalData.MaxNativeBattleMonsterId && m.Lvl > 0 && m.Hp > 0).Take(160))
        {
            string drops = m.Drops.Length == 0 ? "无" : string.Join(" / ", m.Drops.Select(d => $"{RoguelikeOriginalData.Item(d[0])?.DisplayName ?? $"#{d[0]}"}（原版值 {d[1]}）"));
            sb.Append($"<div class=\"ow-mon{(m.Id == enemyId ? " ow-mon-selected" : "")}\" data-roguelike=\"field:orig.enemy.id|{m.Id}\"><div class=\"ow-mon-name\"><span>#{m.Id}</span> {E(m.DisplayName)}</div><div class=\"ow-mon-stats\">Lv.{m.Lvl} · HP {m.Hp} · 攻 {m.Atk} · 防 {m.Defense} · 速 {m.Spd} · 经验 {m.Exp} · {m.Money}G</div><div class=\"ow-mon-drops\">掉落项（值）：{E(drops)}</div></div>");
        }
        sb.Append("</div>");
    }
}
