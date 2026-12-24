namespace MetalMax3.Roguelike;

internal static class RoguelikeNarrative
{
    internal sealed record SectorProfile(int Sector, string Code, string Name, string Subtitle, string RadioBriefing);

    internal static string BootBriefingTitle => "红沙禁区 · 绝密清剿令";

    internal static string BootBriefingBody => "猎人公会监测到红沙禁区深处爆发大规模机械变异体潮汐。明奇博士已将你的神经脉冲接入紧急复苏舱（战败自动回溯整备点），空投补给舱已就位——选定难度与起步方案，杀穿六大战区！";

    internal static SectorProfile GetSector(int stage) => stage switch
    {
        <= 1 => new(1, "SECTOR 01", "锈蚀国道", "前哨侦察", "「电台」红沙前线已失联 72 小时，先清剿国道零散变异体，建立桥头堡。"),
        2 => new(2, "SECTOR 02", "枯骨矿脉", "废弃战车空投区", "「电台」矿脉峡谷检测到战前战车信号，建议优先回收装甲载具再推进。"),
        3 => new(3, "SECTOR 03", "钢铁断桥 [B]", "首个赏金首封锁线", "「紧急电台」前方断桥被高危赏金首封锁！务必整备满弹药与 SP 后再强突。"),
        4 => new(4, "SECTOR 04", "焦土高架", "重装防线与增援汇合", "「电台」已突破断桥封锁，焦土高架上有孤立猎人与旧时代战车残骸可收编。"),
        5 => new(5, "SECTOR 05", "冷血党堡垒", "高危精英与黑市据点", "「电台」冷血党精锐正在收拢重火力，留意黑市商队与 BS 战术芯片终端。"),
        6 => new(6, "SECTOR 06", "巨兽坟场 [B]", "主线最终赏金首决战", "「最高警戒」最终赏金首坐镇巨兽坟场深处——全军满编、炮管上膛，终结这场潮汐！"),
        _ => new(stage, $"ENDLESS {stage:00}", $"大破坏深渊 · 第 {stage} 层", "无限深潜", "「深渊频率」已突破常规星图边界，每 2 层将遭遇史诗级赏金首，活下来就是传奇。"),
    };

    internal static string GetBountyIntel(int leadMonsterId, string monsterName)
    {
        string target = string.IsNullOrWhiteSpace(monsterName) ? "目标赏金首" : monsterName.Trim();

        string? byId = leadMonsterId switch
        {
            14 => $"目击记录：{target}混在锈蚀国道的废铁群中，习惯先让杂兵消耗你的弹药；用范围火力清场，再集中破甲点杀。",
            28 => $"目击记录：{target}常在枯骨矿脉塌方口伏击补给队，沙尘一起就贴脸突进；留一手控制或高爆发，别被它拖进消耗战。",
            45 => $"目击记录：{target}沿钢铁断桥外围巡猎，专挑 SP 见底的战车下手；进战区前修满装甲，备足穿甲火力。",
            88 => $"目击记录：{target}盘踞焦土高架的旧炮位，开场优先压制步兵；让战车顶在前线，步兵抓它装填空档集火。",
            120 => $"目击记录：{target}随冷血党补给车队活动，残血时攻击更凶；先用高伤技能压进斩杀线，别给它反扑回合。",
            180 => $"目击记录：{target}守在冷血党堡垒加固闸门后，物理抗性极高；带破甲手段和属性弹药，别拿普通炮击硬耗。",
            240 => $"目击记录：{target}在巨兽坟场吞食战车残骸，每回合都在叠甲；开局就交爆发和增伤芯片，拖得越久越难打。",
            328 => $"目击记录：{target}伴随沙暴信号出现在深层战区，会打乱我方站位；先处理它的干扰单位，再稳住血线与 SP。",
            344 => $"目击记录：{target}守着深渊补给节点，火力覆盖范围极大；进图先记掩体与回复节奏，HP 过半就别吝啬道具。",
            455 => $"目击记录：{target}是冷血党改造的精英猎杀者，擅长追击残血队员；让护士保住低血线，争取两回合内破盾。",
            476 => $"目击记录：{target}拖着旧时代装甲残片游荡，正面硬碰收益极低；用异常状态和高单发伤害拆掉它的武器模块。",
            513 => $"目击记录：{target}被目击于最终封锁线附近，开场即进入狂怒姿态；全军满 SP、满弹药再进场，先手爆发决定胜负。",
            577 => $"目击记录：{target}在废弃矿道深处发出低频轰鸣，像是把整条坑道都改成了巢穴；带足解毒与回复物资，别在狭窄地形久留。",
            666 => $"目击记录：{target}只在辐射尘最浓时现身，周围机械残骸会随它一同启动；优先切断护卫核心，再集火本体。",
            777 => $"目击记录：{target}的炮击轨迹覆盖整片焦土，落脚点却总留出一线空隙；别贪输出，跟着弹着间隙推进。",
            888 => $"目击记录：{target}披着缴获的猎人装甲，会模仿求救信号引诱队伍靠近；保持警戒距离，先手破甲再压上。",
            _ => null,
        };
        if (byId != null) return byId;

        if (target.Contains("红狼", StringComparison.OrdinalIgnoreCase))
            return $"目击记录：{target}的红色涂装从高架尽头一闪而过，旧时代王牌引擎声压过炮火；别被传说吓住，备好破甲和回复再追。";
        if (target.Contains("冷血", StringComparison.OrdinalIgnoreCase))
            return $"目击记录：{target}带着冷血党制式重火力活动，火力倾泻前会有短暂校准声；听见蓄能就散开站位，别让全队吃满一轮。";
        if (target.Contains("赏金首", StringComparison.OrdinalIgnoreCase) || target.Contains("悬赏", StringComparison.OrdinalIgnoreCase))
            return $"目击记录：{target}的行踪已被猎人公会列为高危目标，附近必有精英护卫；清小怪留 SP，把爆发和增益芯片留给本体。";
        if (target.Contains("机械", StringComparison.OrdinalIgnoreCase) || target.Contains("机神", StringComparison.OrdinalIgnoreCase) || target.Contains("机甲", StringComparison.OrdinalIgnoreCase))
            return $"目击记录：{target}浑身都是旧时代军工零件，装甲厚但关节怕精准打击；破甲技能和穿甲弹先上，再补高额单体伤害。";
        if (target.Contains("战车", StringComparison.OrdinalIgnoreCase) || target.Contains("坦克", StringComparison.OrdinalIgnoreCase))
            return $"目击记录：{target}的主炮需要装填回合，侧后装甲明显更薄；让战车吸引炮口，步兵绕侧翼输出，别正面对着炮管站桩。";
        if (target.Contains("巨兽", StringComparison.OrdinalIgnoreCase) || target.Contains("巨炮", StringComparison.OrdinalIgnoreCase) || target.Contains("巨像", StringComparison.OrdinalIgnoreCase))
            return $"目击记录：{target}的体型让它的横扫覆盖大半个战场，但转身迟缓；保持血线健康，用远程火力慢慢磨掉它的护甲。";
        if (target.Contains("沙虫", StringComparison.OrdinalIgnoreCase) || target.Contains("沙鲛", StringComparison.OrdinalIgnoreCase) || target.Contains("沙虫", StringComparison.OrdinalIgnoreCase))
            return $"目击记录：{target}潜伏在沙面下，地面震动就是它冲出地表的信号；看到沙纹移动立刻让脆皮后撤，坦克顶上吃第一轮突袭。";
        if (target.Contains("猎犬", StringComparison.OrdinalIgnoreCase) || target.Contains("猎狗", StringComparison.OrdinalIgnoreCase) || target.Contains("狗", StringComparison.OrdinalIgnoreCase))
            return $"目击记录：{target}成群结队追着血腥味跑，单体伤害不高却专咬中毒和残血队员；先手范围清掉大半，别让它们越咬越疯。";
        if (target.Contains("变异", StringComparison.OrdinalIgnoreCase) || target.Contains("生化", StringComparison.OrdinalIgnoreCase) || target.Contains("细胞", StringComparison.OrdinalIgnoreCase))
            return $"目击记录：{target}身上挂着不稳定的增生组织，打倒后会喷出污染液；留好回复剂和解毒手段，击杀后立刻拉开站位。";
        if (target.Contains("要塞", StringComparison.OrdinalIgnoreCase) || target.Contains("堡垒", StringComparison.OrdinalIgnoreCase) || target.Contains("炮台", StringComparison.OrdinalIgnoreCase))
            return $"目击记录：{target}固定火力点射界开阔，正面冲锋只会白送 SP；找掩体切进盲区，或用高爆发在它转向前拆掉炮塔。";
        if (target.Contains("幽灵", StringComparison.OrdinalIgnoreCase) || target.Contains("亡灵", StringComparison.OrdinalIgnoreCase) || target.Contains("幽灵", StringComparison.OrdinalIgnoreCase))
            return $"目击记录：{target}不吃常规恐吓，动作却毫无声息；保持队伍间距，别让后排落单，用范围技能把它的走位封死。";

        string[] fallback =
        [
            $"目击记录：{target}沿旧补给线留下新鲜履带印，专挑落单猎人下手；保持队伍满编接敌，别在开阔地耗光 SP。",
            $"目击记录：{target}常在黄昏后袭击营地，得手就钻进废铁堆；先清掉它的随行杂兵，再留控制技能封住退路。",
            $"目击记录：{target}的装甲上有多次交火留下的弹痕，说明常规火力很难穿透；破甲、集火和增伤芯片要留到同一回合爆发。",
            $"目击记录：{target}行动时会发出规律的金属摩擦声，那是它准备重击的前兆；看到起手就让残血队员防御或拉开距离。",
            $"目击记录：{target}喜欢抢占高台和掩体，逼你顶着火力往上冲；优先用远程压制或范围技能逼它离开有利位置。",
            $"目击记录：{target}对声音和闪光极其敏感，经常在队伍调整站位时偷袭；进战区先观察周围废铁堆，别让后排暴露侧翼。",
            $"目击记录：{target}似乎受某种异常信号驱使，越接近战区核心越狂暴；速战速决，别把战斗拖到它进入强化阶段。",
            $"目击记录：{target}的踪迹断在辐射尘边缘，周围散落着被拆解的旧战车零件；修满装甲、带足回复后再循着油渍追。",
        ];
        int index = leadMonsterId == int.MinValue ? 0 : Math.Abs(leadMonsterId) % fallback.Length;
        return fallback[index];
    }

    internal static (string OutpostName, string NpcName, string Line) GetTownShopNpc(
        int stage,
        RogueOriginalSnapshot? snap,
        RogueStageMutator mutator)
    {
        int slot = ((stage % 3) + 3) % 3;
        var (outpostName, npcName) = slot switch
        {
            1 => ("老扳手改装铺", "技师巴克"),
            2 => ("沙漠酒馆黑市", "老板娘露西"),
            _ => ("猎人公会前线站", "军需官卡洛斯"),
        };

        // a) 战车超载警告
        if (snap?.Vehicles.Any(v => v.MaxSp <= 0) == true)
            return (outpostName, npcName, "啧，你那台战车的引擎都超载冒黑烟了！先去「战车改造」做轻量化，或者换一台高载重引擎，别开着铁棺材去喂赏金首。");

        // b) 队伍重伤吐槽
        if (snap?.Humans.Any(h => h.Active && (h.Hp <= 0 || (h.MaxHp > 0 && h.Hp * 2 <= h.MaxHp))) == true)
            return (outpostName, npcName, "看看你带的人，个个伤痕累累，连站都站不稳了！先补满回复剂，或者去特训把血线拉起来，别指望残兵替你挡炮弹。");

        // c) 赏金首战前提醒
        if (stage is 3 or 6 || (stage > 6 && stage % 2 == 0))
            return (outpostName, npcName, "下一道封锁线上蹲着赏金首，可不是路边杂鱼。炮弹备足、SP 回满，火力全开再进门，省得回头让明奇博士再给你接一次神经脉冲。");

        // d) 携带足额赏金时的推销
        if ((snap?.Gold ?? 0) >= 1500)
            return (outpostName, npcName, $"看你这钱袋沉得都快把战车压垮了，足足 {snap?.Gold ?? 0}G！带足赏金就别光揣着，直接入 T3/T4 武装，或者给战车升星，花钱换命最划算。");

        // e) 当前荒野异象评价
        if (mutator.Id != "clear")
            return (outpostName, npcName, $"这片荒野正闹「{mutator.Title}」——{mutator.Summary}。异象之下别贪刀，摸清风向再出手，活着回来才配领赏。");

        // f) 默认据点招牌台词
        string line = slot switch
        {
            1 => "老扳手改装铺，专治战车各种不服：引擎、装甲、主炮，缺哪样就补哪样，别等趴窝了才想起我。",
            2 => "沙漠酒馆黑市，消息和好货一样，都只卖给识货的人。想听新鲜情报？先坐下喝一杯，再谈买卖。",
            _ => "猎人公会前线站，只认战功和情报。补给、特训、赏金结算，活着回来的人都能在这儿找到下一单。",
        };
        return (outpostName, npcName, line);
    }

    internal static IReadOnlyList<RogueChoiceEncounter> Encounters { get; } =
    [
        new(
            "broken_caravan",
            "抛锚的武装商队",
            "锈蚀国道 · 废弃补给线",
            "一辆焊满钢板的商队卡车歪在路肩，拖车钩断裂，护卫正和远处游荡的变异体抢时间。商队领队举起只剩半格电的无线电向你求援。",
            [
                new("fix_caravan", "动手抢修拖车", "凭手艺挽回商队损失，获得报酬与商队人情。", RequiredJob: "机械师", JobBonusHint: "机械师可无损修复拖车钩并压低材料消耗。"),
                new("loot_caravan", "趁乱搜刮货箱", "立刻拿走部分物资与资金，但商队将把你记进黑名单。"),
                new("escort_safe", "护送商队撤离", "放弃现成货物，换取下一战区的补给线与情报支援。"),
            ]),
        new(
            "minki_lab",
            "明奇博士的野外实验台",
            "锈蚀国道 · 废弃诊所帐篷",
            "临时实验台上的仪器嗡嗡作响，明奇博士头也不抬地招手：“来得正好！我这儿有一套还没做过人体试验的神经增幅装置，你要不要试试？”",
            [
                new("shock_upgrade", "接受电击增幅实验", "风险与收益并存：可能获得临时强化，也可能被电得外焦里嫩。"),
                new("decline_heal", "婉拒实验，请博士做常规治疗", "稳定回复队伍状态，并听取明奇对复苏舱的唠叨。"),
            ]),
        new(
            "prewar_armory",
            "战前弹药库密码锁",
            "枯骨矿脉 · 旧军械掩体",
            "半埋在矿渣里的厚重防爆门挡住了去路，门上的电子锁还闪着待机蓝光。门后隐约能闻到无烟火药和机油混合的味道。",
            [
                new("hack_lock", "拆面板旁路解锁", "无损开启弹药库，尽量保留门内弹药与稀有零件。", RequiredJob: "机械师", JobBonusHint: "机械师可绕过自毁回路，避免爆破损失。"),
                new("blast_door", "布设定向爆破强拆", "必定破门，但会炸毁部分弹药并惊动附近游荡的机械体。"),
            ]),
        new(
            "field_medic",
            "流浪战地医生",
            "枯骨矿脉 · 风蚀岩棚",
            "一位背着褪色医疗箱的流浪医生正在给伤口换药，见你靠近便晃了晃消毒钳：“救治、药品、手术，价格好说，只要别把血滴进我的药箱。”",
            [
                new("collab_treat", "搭手协助处理重伤员", "以专业护理换取折扣治疗，全队回复效果更佳。", RequiredJob: "护士", JobBonusHint: "护士可提高救治成功率并免去部分诊金。"),
                new("buy_meds", "直接购买战地急救包", "花费资金补充回复剂等医疗物资。"),
            ]),
        new(
            "wasteland_arena",
            "废土地下斗技场",
            "焦土高架 · 旧地铁站底层",
            "生锈铁笼里爆发出叫好声，一个满身机油和彩绘的场务掀开帘子：“三回合定胜负！赢家拿走赏金，输家留下绷带钱。哪位勇士敢下场？”",
            [
                new("enter_ring", "报名下场单挑", "凭硬实力赢取高额赏金，但会消耗当前状态。", RequiredJob: "摔跤手", JobBonusHint: "摔跤手熟悉近身缠斗，胜率更高且可少掉血。"),
                new("bet_small", "只在场边小赌一把", "投入少量资金押注，低风险博取额外赏金。"),
            ]),
        new(
            "rad_pod",
            "辐射空投补给舱",
            "焦土高架 · 辐射尘降区",
            "一具空投舱斜插在焦土中，外壳上的辐射警示灯忽明忽暗。舱门完好，但周围空气里飘着刺鼻的臭氧味，盖革计数器正疯狂作响。",
            [
                new("crack_pod", "趁辐射间隙撬开舱门", "冒险取走舱内核心补给与高价值物资，可能受到辐射侵蚀。"),
                new("salvage_outer", "只回收外层装甲与散落零件", "稳妥拿走废铁与少量补给，不碰仍在泄漏的辐射源。"),
            ]),
        new(
            "engine_wreck",
            "遗弃战车残骸",
            "枯骨矿脉 · 干涸河床",
            "一台硕大的战车引擎半埋在砂砾里，铸铁外壳裂开一道焦黑缝隙。懂行的人一眼就能看出：主轴和化油器似乎还能抢救，旁边还漏着几滴燃油。",
            [
                new("strip_engine", "拆解引擎核心部件", "获得稀有战车改造零件，需要扎实的机械功底。", RequiredJob: "机械师", JobBonusHint: "机械师可精准拆出完整核心，避免零件报废。"),
                new("refuel_sp", "拆下完好装甲片", "从残骸上拆下可用的「装甲片100」放入战车仓库（无战车或满仓则折算赏金）。", RequiredJob: "机械师", JobBonusHint: "机械师可多拆下 1 份完好装甲片。"),
            ]),
        new(
            "coldblood_smuggler",
            "冷血党走私卡车",
            "冷血党堡垒 · 隐蔽盘山道",
            "一辆涂着冷血党徽记的卡车停在弯道阴影里，司机正靠着车门抽烟，后厢帆布下露出成箱军火。只要你露头够快，对方连拔枪的机会都没有。",
            [
                new("ambush_truck", "先发制人截停卡车", "以强硬姿态夺取军火与赏金，失败将引发恶战。", RequiredJob: "战士", JobBonusHint: "战士突击凶狠，能在对方反应前压制司机与护卫。"),
                new("trade_black", "假扮买家与司机交易", "花费资金换取黑市军火，不惊动冷血党巡逻队。"),
            ]),
        new(
            "sandstorm_bunker",
            "沙暴避难所",
            "冷血党堡垒 · 风蚀防空洞",
            "遮天沙暴压境，前方一座半埋的旧防空洞正好能挡风。洞内黑得伸手不见五指，角落堆着看不出年代的补给箱，深处偶尔传来金属摩擦声。",
            [
                new("rest_deep", "深入洞穴安全休整", "彻底恢复队伍状态，但洞内未必只有你们在避风。"),
                new("search_bunker", "顶着风沙搜索物资箱", "搜刮补给与资金，同时可能触发旧时代防御机关。"),
            ]),
        new(
            "old_chip_terminal",
            "旧时代 BS 芯片终端",
            "冷血党堡垒 · 废弃战术机房",
            "机房中央的老式终端竟然还亮着磷光屏，插槽旁堆满烧毁的继电器。屏幕上滚动着未加密的 BS 战术芯片目录，以及一份不断刷新的远程下载进度条。",
            [
                new("download_chip", "接入终端下载战术芯片", "从目录中获取一枚 BS 战术芯片，终端可能有反制程序。"),
                new("extract_data", "拷贝数据转卖黑市", "放弃芯片实物，把底层数据卖给黑市换取资金。"),
            ]),
        new(
            "caravan_guard",
            "商队护卫委托",
            "焦土高架 · 商队临时营地",
            "一支伤痕累累的商队正在捆扎货物，领队焦急地看向前方的高架桥：“我们的护卫跑了，可这批货今天必须送到。要是你们肯搭把手，报酬绝不会亏待。”",
            [
                new("guard_heavy", "护送重货车队走完全程", "连续承担护卫压力，完成后获得丰厚赏金与商队信誉。"),
                new("take_supplies", "只收下预付补给并指条近路", "不接全程护卫，拿走一笔基础物资与少量报酬。"),
            ]),
        new(
            "cunit_cache",
            "破损 C 装置残片",
            "巨兽坟场 · 金属残骸堆",
            "焦黑的装甲碎片堆里嵌着一枚尚未完全失活的 C 装置残片，表面裂纹正渗出微光。它的回路仍有修复价值，只是需要极其精细的校准手段。",
            [
                new("calibrate_cunit", "校准残片回路", "修复 C 装置残片，换取战车强化所需的适配部件。", RequiredJob: "艺术家", JobBonusHint: "艺术家对精密波形的感知可稳定校准，避免残片过载。"),
                new("sell_chips", "拆出芯片卖作零件", "放弃修复，直接拆解换取一笔稳定资金。"),
            ]),
        new(
            "pochy_tracks",
            "荒野猎犬足迹",
            "巨兽坟场 · 干燥沙沟",
            "沙沟里留着一串新鲜的犬类足迹，从步幅看并不像普通野狗。足迹绕着废弃补给箱打转，仿佛在指引又像是在挑衅。",
            [
                new("track_hound", "循着足迹追踪猎犬", "找到隐藏的荒野猎犬，可能收编它或发现它守护的物资。", RequiredJob: "随行犬", JobBonusHint: "随行犬熟悉同类气味与习性，不易被伏击且更容易接近。"),
                new("mark_map", "标记足迹并记录路线", "不贸然追踪，把坐标卖给猎人公会换取情报报酬。"),
            ]),
        new(
            "tavern_broker",
            "荒野酒馆情报贩",
            "沙漠酒馆黑市 · 吧台角落",
            "酒馆最暗的角落里，一个戴兜帽的情报贩把一枚储存卡推到你面前：“前方战区的赏金首、暗雷、补给点，这里有你要的一切。现金还是酒杯，你选一个。”",
            [
                new("buy_intel", "付钱购买核心情报", "花费资金获取下一战区关键情报与路线提示。"),
                new("share_drinks", "请情报贩喝一杯套话", "省下现金，凭酒量换来零散但同样有用的消息。"),
            ]),
        new(
            "behemoth_bones",
            "巨兽遗骸搜寻",
            "巨兽坟场 · 中央骨架谷",
            "半座山谷被一具巨兽的肋骨覆盖，森白骨缝间卡着不少战车残骸与金属碎片。北风穿过骨架发出低鸣，不知名的东西似乎仍在暗处盯着这里。",
            [
                new("harvest_core", "冒险提取遗骸核心", "深入骨架获取高价值核心素材，可能惊动盘踞的守卫。"),
                new("scavenge_parts", "在外围搜集残骸零件", "风险较低，稳定获得废铁与可用零件。"),
            ]),
        new(
            "satellite_relay",
            "坠落卫星中继站",
            "巨兽坟场 · 坠毁通信塔",
            "半截卫星中继站像一把折断的刀插在沙丘上，抛物面天线歪向远空。控制台仍有微弱信号闪烁，只是频率漂移得厉害。",
            [
                new("align_dish", "手调天馈校准中继", "有机会接通旧时代通信网，获得稀有情报或补给坐标。", RequiredJob: "艺术家", JobBonusHint: "艺术家对信号节奏和角度极其敏感，可大幅提高校准成功率。"),
                new("strip_gold", "拆解控制台贵金属", "不管什么信号，先把镀金接点与高价零件拆走换钱。"),
            ]),
    ];

    internal static RogueChoiceEncounter? FindEncounter(string? id)
        => Encounters.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));
}
