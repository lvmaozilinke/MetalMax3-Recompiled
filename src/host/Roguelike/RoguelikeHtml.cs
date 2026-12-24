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
        var sb = new StringBuilder(1024);
        sb.Append("<div class=\"gm-boot-cover\"><div class=\"gm-boot-panel\">")
            .Append("<div class=\"gm-kicker\">METAL MAX 3 // EXPEDITION</div>")
            .Append("<div class=\"gm-boot-title\">荒野远征 · 正在进入战场</div>")
            .Append($"<div class=\"gm-boot-sub\">{E(string.IsNullOrWhiteSpace(status) ? "正在自动载入肉鸽专属存档、初始化 15 级主角与职业技能，请稍候…" : status)}</div>")
            .Append("<div class=\"gm-boot-steps\">自动读档 → 同步 Lv.15 与职业技能 → 展开战区指令</div>")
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
        sb.Append("</div><div class=\"gm-hud-actions\">");
        if (tab == "shop")
            sb.Append(GameBtn("orig_tab:run", "← 返回远征", "gm-btn gm-btn-shop"));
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
        else if (run.PendingRewards.Count > 0 || RoguelikeRuntime.CurrentPhase == RogueRunPhase.RewardSelect)
        {
            AppendRewardDeck(sb, run);
        }
        else if (run.Victory || RoguelikeRuntime.CurrentPhase == RogueRunPhase.Victory)
        {
            AppendVictoryPanel(sb, run, snap);
        }
        else
        {
            AppendEventDeck(sb, run, snap);
        }
        sb.Append("</div>");

        // 底部居中三排 Dock：金钱 -> 角色 -> 战车
        AppendBottomDock(sb, snap);

        sb.Append("</div></div>");
        return sb.ToString();
    }

    internal static void AppendStageTrack(StringBuilder sb, RoguelikeRunState run)
    {
        sb.Append("<div class=\"gm-track\">");
        bool endless = run.Stage > RoguelikeRunState.MaxStages;
        int start = endless ? ((run.Stage - 1) / 6) * 6 + 1 : 1;
        if (endless)
            sb.Append("<div class=\"gm-step gm-step-endless\">无尽</div>");
        for (int offset = 0; offset < 6; offset++)
        {
            int i = start + offset;
            if (offset > 0)
                sb.Append($"<div class=\"gm-step-sep{(i <= run.Stage || run.Victory ? " gm-step-sep-done" : "")}\"></div>");
            bool isBoss = endless ? (i % 2 == 0) : (i is 3 or 6);
            bool isDone = run.Victory || i < run.Stage;
            bool isCur = !run.Victory && i == run.Stage;
            string cls = "gm-step";
            if (isBoss) cls += " gm-step-boss";
            if (isDone) cls += " gm-step-done";
            else if (isCur) cls += " gm-step-cur";
            string text = isBoss ? $"B{i}" : i.ToString();
            sb.Append($"<div class=\"{cls}\">{text}</div>");
        }
        if (endless)
            sb.Append($"<div class=\"gm-step gm-step-cur\">第{run.Stage}层</div>");
        sb.Append("</div>");
    }

    private static void AppendBottomDock(StringBuilder sb, RogueOriginalSnapshot snap)
    {
        sb.Append("<div class=\"gm-dock\">");

        // 第 1 排：金钱（居中放在角色上方）
        sb.Append("<div class=\"gm-dock-gold\">")
            .Append($"<span class=\"gm-chip gm-gold-chip\">资金 {snap.Gold} G</span>")
            .Append("</div>");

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
                    .Append($"<div class=\"gm-member-hp\"><span class=\"gm-hp-num\">HP {h.Hp}/{h.MaxHp}</span><span class=\"gm-ride-tag\">{E(rideText)}</span></div>")
                    .Append("</div>");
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
                string partsSummary = v.Parts.Any(p => p.Index > 0)
                    ? string.Join(" / ", v.Parts.Where(p => p.Index > 0).Take(5).Select(p => p.Name))
                    : (v.Parts.Count > 0 ? string.Join(" / ", v.Parts.Take(5).Select(p => p.Name)) : "无已装部件");
                sb.Append("<div class=\"gm-veh-card\">")
                    .Append($"<div class=\"gm-veh-top\"><span class=\"gm-veh-name\">{E(v.Name)}</span><span class=\"gm-veh-rider\">{E(riderInfo)}</span></div>")
                    .Append($"<progress class=\"{spCls}\" value=\"{curSp}\" max=\"{maxSp}\"></progress>")
                    .Append($"<div class=\"gm-veh-sp\">SP {v.Sp}/{v.MaxSp}{E(dmgBadge)}{overloadBadge}</div>")
                    .Append($"<div class=\"gm-veh-parts\">{E(partsSummary)}</div>")
                    .Append("</div>");
            }
            sb.Append("</div>");
        }
        sb.Append("<div class=\"gm-nav-hint\">手柄: 方向键选择 · A确认 · B返回 · Select切换UI/游戏 · 键盘: F9切换</div>");
        sb.Append("</div>");
    }

    private static void AppendTownShopView(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap, bool isBetweenStage)
    {
        if (run.ShopOffers.Count == 0) run.GenerateShopOffers(snap);
        string title = isBetweenStage
            ? $"荒野驿站 · 准备前往第 {run.Stage} 战区"
            : $"荒野驿站补给 · 第 {run.Stage} 战区";
        string mut = $"词缀「{run.CurrentMutator.Title}」：{run.CurrentMutator.Summary}";
        sb.Append($"<div class=\"gm-hero\"><div class=\"gm-hero-title\">{E(title)}</div>")
            .Append($"<div class=\"gm-hero-sub\">{E(mut)}</div></div>");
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
            sb.Append($"<div class=\"{cardCls}\">")
                .Append($"<div class=\"gm-card-head\"><span class=\"gm-card-tag\">{E(cat)}</span><span class=\"gm-pill gm-pill-gold\">{offer.Price} G</span></div>")
                .Append($"<div class=\"gm-shop-name\">{E(nm)}{(offer.Qty > 1 ? $" ×{offer.Qty}" : "")}</div>")
                .Append($"<div class=\"gm-item-effect\">{E(eff)}</div>")
                .Append("<div class=\"gm-spacer\"></div>");
            if (offer.Sold)
                sb.Append("<button class=\"gm-cta gm-cta-disabled\" disabled=\"disabled\"><span>已售罄</span></button>");
            else if (!canAfford)
                sb.Append("<button class=\"gm-cta gm-cta-disabled\" disabled=\"disabled\"><span>资金不足</span></button>");
            else
                sb.Append(GameBtn(cmd, $"购买 {offer.Price} G", "gm-cta gm-cta-vehicle"));
            sb.Append("</div>");
        }
        sb.Append("</div>");
        sb.Append("<div class=\"gm-town-actions\">");
        string rerollLabel = run.CurrentMutator.FreeShopReroll ? "免费刷新货架" : "刷新货架 (50 G)";
        string rerollCls = focused == "orig_reroll_shop" ? "gm-cta gm-cta-supply gm-focused" : "gm-cta gm-cta-supply";
        sb.Append(GameBtn("orig_reroll_shop", rerollLabel, rerollCls));
        if (isBetweenStage)
        {
            string leaveCls = focused == "orig_leave_town" ? "gm-cta gm-cta-recruit gm-focused" : "gm-cta gm-cta-recruit";
            sb.Append(GameBtn("orig_leave_town", $"前往第 {run.Stage} 战区 →", leaveCls));
        }
        else
        {
            string backCls = focused == "orig_tab:run" ? "gm-cta gm-cta-battle gm-focused" : "gm-cta gm-cta-battle";
            sb.Append(GameBtn("orig_tab:run", "← 返回战区", backCls));
        }
        sb.Append("</div>");
    }

    private static void AppendStarterDeck(StringBuilder sb, RoguelikeRunState run)
    {
        if (run.CurrentStarterChoices.Count == 0) run.RollStarterChoices();
        string? focused = RoguelikeRuntime.FocusedCommand;
        sb.Append("<div class=\"gm-hero\"><div class=\"gm-hero-title\">部署起步方案（32 种随机抽取）</div>")
            .Append("<div class=\"gm-hero-sub\">包含战车直发、同伴双人、富豪/高危权衡等多样开局</div></div>");
        sb.Append("<div class=\"gm-deck\">");
        int idx = 1;
        foreach (var kit in run.CurrentStarterChoices)
        {
            string cmd = $"orig_apply_starter:{kit.Id}";
            string focusCls = focused == cmd ? " gm-focused" : "";
            string cardCls = kit.StarterVehicleRecord >= 0 ? $"gm-card gm-card-vehicle{focusCls}"
                : kit.StarterRecruitClassId >= 0 ? $"gm-card gm-card-recruit{focusCls}"
                : $"gm-card gm-card-supply{focusCls}";
            string ctaCls = kit.StarterVehicleRecord >= 0 ? "gm-cta gm-cta-vehicle"
                : kit.StarterRecruitClassId >= 0 ? "gm-cta gm-cta-recruit"
                : "gm-cta gm-cta-supply";
            sb.Append($"<div class=\"{cardCls}\">")
                .Append($"<div class=\"gm-card-head\"><span class=\"gm-card-code\">KIT-0{idx++}</span><span class=\"gm-card-tag\">{E(kit.Archetype)}</span></div>")
                .Append($"<div class=\"gm-card-title\">{E(kit.Title)}</div>")
                .Append("<div class=\"gm-pills\">");
            if (kit.BonusGold > 0) sb.Append($"<span class=\"gm-pill gm-pill-gold\">+{kit.BonusGold} G</span>");
            else sb.Append("<span class=\"gm-pill gm-pill-stat\">0 G</span>");
            if (kit.StarterVehicleRecord >= 0) sb.Append($"<span class=\"gm-pill gm-pill-gold\">战车:{E(RoguelikeOriginalData.VehicleDefaultName(kit.StarterVehicleRecord))}</span>");
            if (kit.StarterRecruitClassId >= 0) sb.Append($"<span class=\"gm-pill gm-pill-stat\">同伴:{E(RoguelikeOriginalData.JobName(kit.StarterRecruitClassId))}</span>");
            if (kit.StartLevelOverride > 0) sb.Append($"<span class=\"gm-pill gm-pill-stat\">Lv.{kit.StartLevelOverride}</span>");
            if (kit.HpPenaltyPercent > 0) sb.Append($"<span class=\"gm-pill gm-pill-stat\">HP-{kit.HpPenaltyPercent}%</span>");
            sb.Append("</div>");
            AppendItemEffectList(sb, kit.Items);
            sb.Append($"<div class=\"gm-card-desc\">{E(kit.Summary)}</div>")
                .Append("<div class=\"gm-spacer\"></div>")
                .Append(GameBtn(cmd, "确认部署", ctaCls))
                .Append("</div>");
        }
        sb.Append("</div>");
        string rerollCls = focused == "orig_reroll_starters" ? "gm-btn gm-btn-shop gm-focused" : "gm-btn gm-btn-shop";
        sb.Append("<div class=\"gm-town-actions\">")
            .Append(GameBtn("orig_reroll_starters", "随机重抽起步方案 (免费)", rerollCls))
            .Append("</div>");
    }

    private static void AppendRewardDeck(StringBuilder sb, RoguelikeRunState run)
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
                "chest" => ("gm-card gm-card-supply", "gm-cta gm-cta-supply", "战利宝箱"),
                _ => ("gm-card gm-card-supply", "gm-cta gm-cta-supply", "整备补给"),
            };

            string cmd = $"orig_reward:{r.Id}";
            if (RoguelikeRuntime.FocusedCommand == cmd) cardCls += " gm-focused";
            sb.Append($"<div class=\"{cardCls}\">")
                .Append($"<div class=\"gm-card-head\"><span class=\"gm-card-code\">RW-0{idx++}</span><span class=\"gm-card-tag\">{tag}</span></div>")
                .Append($"<div class=\"gm-card-title\">{E(r.Title)}</div>")
                .Append("<div class=\"gm-pills\">");
            if (r.LevelGain > 0) sb.Append($"<span class=\"gm-pill gm-pill-gold\">+{r.LevelGain} 级</span>");
            if (r.Gold > 0) sb.Append($"<span class=\"gm-pill gm-pill-gold\">+{r.Gold} G</span>");
            if (r.PartyExp > 0) sb.Append($"<span class=\"gm-pill gm-pill-stat\">+{r.PartyExp} EXP</span>");
            if (r.FullHeal) sb.Append("<span class=\"gm-pill gm-pill-stat\">复活回满</span>");
            if (r.RepairVehicles) sb.Append("<span class=\"gm-pill gm-pill-stat\">全修补弹</span>");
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
                    sb.Append("<div class=\"gm-item-box\">")
                        .Append($"<div class=\"gm-item-top\"><span class=\"gm-item-name\">{E(nm)} ×{qty}</span><span class=\"gm-item-cat\">{E(catName)}</span></div>")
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
                        sb.Append("<div class=\"gm-item-box\">")
                            .Append($"<div class=\"gm-item-top\"><span class=\"gm-item-name\">{E(nm)} ×{vQty}</span><span class=\"gm-item-cat\">{E(catName)}</span></div>")
                            .Append($"<div class=\"gm-item-effect\">{E(eff)}</div>")
                            .Append("</div>");
                    }
                }
                sb.Append("</div>");
            }
            sb.Append($"<div class=\"gm-card-desc\">{E(r.Description)}</div>")
                .Append("<div class=\"gm-spacer\"></div>")
                .Append(GameBtn($"orig_reward:{r.Id}", "立即领取", ctaCls))
                .Append("</div>");
        }
        sb.Append("</div>");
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

    private static void AppendEventDeck(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap)
    {
        if (run.CurrentNodes.Count == 0) run.GenerateNodesForStage(snap);
        bool isBossStage = run.CurrentNodes.Any(n => n.Kind == RogueEventKind.BountyBoss);
        string subTitle = isBossStage
            ? $"高危赏金首现身 · 词缀「{run.CurrentMutator.Title}」"
            : $"词缀「{run.CurrentMutator.Title}」：{run.CurrentMutator.Summary}";
        sb.Append($"<div class=\"gm-hero\"><div class=\"gm-hero-title\">SECTOR 0{run.Stage} // 选择指令</div>")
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
                RogueEventKind.AcquireVehicle => ("空投战车", "gm-card gm-card-vehicle", "gm-cta gm-cta-vehicle", "接收战车"),
                RogueEventKind.SupplyCache => ("战前整备", "gm-card gm-card-supply", "gm-cta gm-cta-supply", "领取整备"),
                _ => ("遭遇战", "gm-card gm-card-battle", "gm-cta gm-cta-battle", "出发迎战"),
            };

            string evCmd = $"orig_event:{node.Id}";
            if (RoguelikeRuntime.FocusedCommand == evCmd) cardCls += " gm-focused";
            sb.Append($"<div class=\"{cardCls}\">")
                .Append($"<div class=\"gm-card-head\"><span class=\"gm-card-code\">OP-0{idx++}</span><span class=\"gm-card-tag\">{E(tag)}</span></div>")
                .Append($"<div class=\"gm-card-title\">{E(node.Title)}</div>");

            if (node.LeadMonsterId > 0)
            {
                string? pngPath = RoguelikeRunState.ResolveMonsterPortraitPath(node.LeadMonsterId);
                if (pngPath != null)
                {
                    string src = pngPath.Replace('\\', '/');
                    sb.Append($"<div class=\"gm-mon-frame\"><img class=\"gm-mon-img\" src=\"{E(src)}\"/></div>");
                }
            }

            sb.Append("<div class=\"gm-pills\">");
            if (node.TargetEnemyHp > 0)
            {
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
                .Append(GameBtn($"orig_event:{node.Id}", btnLabel, ctaCls))
                .Append("</div>");
        }
        sb.Append("</div>");
    }

    private static void AppendVictoryPanel(StringBuilder sb, RoguelikeRunState run, RogueOriginalSnapshot snap)
    {
        sb.Append("<div class=\"gm-victory\">")
            .Append("<span class=\"gm-card-tag\">远征制霸</span>")
            .Append("<div class=\"gm-hero-title\">肉鸽远征通关！</div>")
            .Append($"<div class=\"gm-hero-sub\">已完成全部 {RoguelikeRunState.MaxStages} 战区主线挑战</div>")
            .Append("<div class=\"gm-pills\">")
            .Append($"<span class=\"gm-pill gm-pill-gold\">胜场 {run.ClearedBattles}</span>")
            .Append($"<span class=\"gm-pill gm-pill-gold\">{snap.Gold} G</span>")
            .Append($"<span class=\"gm-pill gm-pill-stat\">战车 {snap.Vehicles.Count} 台</span>")
            .Append("</div><div class=\"gm-victory-actions\">")
            .Append(GameBtn("orig_continue_endless", "继续无尽远征", "gm-cta gm-cta-vehicle"))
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

    private static string GameBtn(string command, string label, string cls)
        => $"<button class=\"{cls}\" data-roguelike=\"{E(command)}\"><span>{E(label)}</span></button>";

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
