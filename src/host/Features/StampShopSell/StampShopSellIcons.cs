namespace MetalMax3.Features.StampShopSell;

/// <summary>出售窗口图标素材（顶部类别大图标与行图标，均为 DrawSvg 支持的 SVG 片段；改图标只改这个文件）。</summary>
internal static class StampShopSellIcons
{
    internal static readonly Dictionary<string, string> HeaderIcons = new(StringComparer.Ordinal)
    {
        ["items"] = """
            <rect x="12" y="6" width="24" height="6" fill="#000"/>
            <rect x="15" y="9" width="18" height="3" fill="#6b8048"/>
            <polygon points="9,12 39,12 45,21 45,42 39,45 9,45 3,42 3,21" fill="#000"/>
            <rect x="9" y="15" width="30" height="27" fill="#7d9652"/>
            <rect x="12" y="15" width="24" height="12" fill="#94ad68"/>
            <rect x="12" y="27" width="24" height="3" fill="#32411d"/>
            <rect x="15" y="24" width="6" height="9" fill="#d7d29f"/>
            <rect x="27" y="24" width="6" height="9" fill="#d7d29f"/>
            <rect x="6" y="21" width="6" height="18" fill="#5e723d"/>
            <rect x="36" y="21" width="6" height="18" fill="#5e723d"/>
            """,
        ["recovery"] = """
            <rect x="9" y="6" width="12" height="6" fill="#000"/>
            <rect x="12" y="9" width="6" height="3" fill="#fff"/>
            <rect x="6" y="12" width="18" height="24" fill="#000"/>
            <rect x="9" y="15" width="12" height="18" fill="#c81e1e"/>
            <rect x="12" y="18" width="3" height="12" fill="#f05a5a"/>
            <rect x="24" y="6" width="15" height="6" fill="#000"/>
            <rect x="21" y="12" width="24" height="24" fill="#000"/>
            <rect x="24" y="15" width="18" height="18" fill="#4f944f"/>
            <rect x="27" y="18" width="12" height="12" fill="#6fb96f"/>
            <rect x="15" y="27" width="21" height="15" fill="#000"/>
            <rect x="18" y="30" width="15" height="9" fill="#ececec"/>
            <rect x="21" y="33" width="9" height="3" fill="#b4b4b4"/>
            """,
        ["battle"] = """
            <polygon points="15,3 24,12 36,3 33,15 45,18 36,27 42,36 27,33 18,42 15,30 3,33 9,21 3,12 12,15" fill="#f2cf24"/>
            <circle cx="15" cy="24" r="9" fill="#000"/>
            <circle cx="15" cy="24" r="6" fill="#e52521"/>
            <rect x="12" y="21" width="3" height="3" fill="#fff"/>
            <rect x="18" y="21" width="3" height="3" fill="#fff"/>
            <rect x="33" y="21" width="12" height="3" fill="#000"/>
            <rect x="27" y="24" width="12" height="6" fill="#1e6bd6"/>
            <rect x="24" y="30" width="21" height="9" fill="#000"/>
            <rect x="27" y="33" width="15" height="3" fill="#4da1ff"/>
            """,
        ["equip"] = """
            <polygon points="9,6 18,6 18,12 30,12 30,6 39,6 42,15 42,42 6,42 6,15" fill="#000"/>
            <polygon points="12,9 15,9 15,15 33,15 33,9 36,9 39,18 39,39 9,39 9,18" fill="#5e6468"/>
            <rect x="12" y="18" width="24" height="18" fill="#464b4f"/>
            <rect x="15" y="21" width="6" height="9" fill="#7c8287"/>
            <rect x="27" y="21" width="6" height="9" fill="#7c8287"/>
            <rect x="15" y="33" width="18" height="3" fill="#2c3033"/>
            """,
    };

    internal static readonly Dictionary<string, string> RowIcons = new(StringComparer.Ordinal)
    {
        ["cross"] = """
            <polygon points="6,2 12,2 21,11 30,2 36,2 36,8 27,17 36,26 36,32 30,32 21,23 12,32 6,32 6,26 15,17 6,8" fill="#5a0d0d"/>
            <polygon points="8,4 12,4 21,13 30,4 34,4 34,8 25,17 34,26 34,30 30,30 21,21 12,30 8,30 8,26 17,17 8,8" fill="#e52521"/>
            <rect x="10" y="6" width="3" height="3" fill="#ff6b6b"/>
            """,
        ["ok"] = """
            <polygon points="3,0 39,0 42,3 42,33 39,36 3,36 0,33 0,3" fill="#9a3200"/>
            <rect x="3" y="3" width="36" height="30" fill="#c84c00"/>
            <rect x="3" y="3" width="36" height="3" fill="#f07e18"/>
            <rect x="3" y="3" width="3" height="30" fill="#f07e18"/>
            <rect x="9" y="6" width="6" height="3" fill="#fff699"/>
            <rect x="6" y="9" width="3" height="18" fill="#ffd832"/>
            <rect x="15" y="9" width="3" height="18" fill="#ffb818"/>
            <rect x="9" y="27" width="6" height="3" fill="#ffa800"/>
            <rect x="24" y="6" width="3" height="24" fill="#fff280"/>
            <rect x="33" y="6" width="3" height="6" fill="#ffd832"/>
            <rect x="30" y="12" width="3" height="6" fill="#ffd832"/>
            <rect x="27" y="15" width="3" height="6" fill="#ffb818"/>
            <rect x="30" y="21" width="3" height="6" fill="#ffb818"/>
            <rect x="33" y="24" width="3" height="6" fill="#ffa800"/>
            """,
        ["bag"] = """
            <rect x="12" y="0" width="18" height="6" fill="#7d8400"/>
            <rect x="15" y="3" width="12" height="3" fill="#eef018"/>
            <rect x="9" y="6" width="24" height="3" fill="#6b7200"/>
            <polygon points="6,9 36,9 39,15 39,30 33,36 9,36 3,30 3,15" fill="#828a00"/>
            <polygon points="9,12 33,12 36,18 36,27 30,33 12,33 6,27 6,18" fill="#cdd400"/>
            <rect x="12" y="15" width="15" height="6" fill="#f0f626"/>
            <rect x="9" y="24" width="21" height="3" fill="#9ea600"/>
            """,
        ["med"] = """
            <rect x="12" y="0" width="18" height="6" fill="#7d8400"/>
            <rect x="15" y="3" width="12" height="3" fill="#ced400"/>
            <polygon points="6,6 36,6 39,12 39,33 36,36 6,36 3,33 3,12" fill="#7d8400"/>
            <rect x="6" y="9" width="30" height="24" fill="#d0d800"/>
            <rect x="9" y="12" width="24" height="18" fill="#e5ec14"/>
            <rect x="18" y="15" width="6" height="12" fill="#7d8400"/>
            <rect x="15" y="18" width="12" height="6" fill="#7d8400"/>
            <rect x="18" y="15" width="6" height="12" fill="#9da600"/>
            """,
        ["grenade"] = """
            <rect x="15" y="0" width="15" height="6" fill="#7d8400"/>
            <rect x="27" y="3" width="9" height="9" fill="#b4bc00"/>
            <polygon points="9,6 30,6 36,15 36,30 30,36 9,36 3,30 3,15" fill="#7d8400"/>
            <polygon points="12,9 27,9 33,18 33,27 27,33 12,33 6,27 6,18" fill="#d4dc00"/>
            <rect x="12" y="15" width="15" height="3" fill="#eef62a"/>
            <rect x="15" y="21" width="12" height="6" fill="#a2aa00"/>
            """,
        ["equip"] = """
            <polygon points="12,3 30,3 36,9 36,30 30,36 21,36 21,27 12,27 6,21 6,9" fill="#00559c"/>
            <polygon points="12,6 27,6 33,12 33,27 27,33 24,33 24,24 12,24 9,18 9,12" fill="#009cff"/>
            <rect x="15" y="9" width="12" height="6" fill="#3cc4ff"/>
            <rect x="12" y="15" width="9" height="6" fill="#0073c8"/>
            """,
        ["tankBox"] = """
            <polygon points="3,12 12,3 39,3 39,27 30,33 3,33" fill="#007262"/>
            <polygon points="6,12 12,6 36,6 36,24 30,30 6,30" fill="#00b49a"/>
            <rect x="9" y="9" width="21" height="6" fill="#00dcb8"/>
            <rect x="6" y="18" width="21" height="3" fill="#00826f"/>
            <rect x="9" y="24" width="15" height="3" fill="#006e5e"/>
            """,
        ["tankChain"] = """
            <polygon points="3,9 15,3 39,9 27,15" fill="#00dcb8"/>
            <polygon points="3,15 15,9 39,15 27,21" fill="#009a84"/>
            <polygon points="3,21 15,15 39,21 27,27" fill="#00dcb8"/>
            <polygon points="3,27 15,21 39,27 27,33" fill="#008470"/>
            """,
        ["tankScrap"] = """
            <polygon points="3,30 9,12 18,6 30,9 39,21 39,30 33,33 9,33" fill="#007867"/>
            <polygon points="6,27 12,15 18,9 27,12 36,21 36,27 30,30 12,30" fill="#00b49a"/>
            <rect x="15" y="15" width="6" height="3" fill="#00dcb8"/>
            <rect x="24" y="21" width="6" height="3" fill="#007867"/>
            <rect x="12" y="24" width="6" height="3" fill="#008d78"/>
            """,
        ["tankShield"] = """
            <polygon points="6,27 6,15 15,9 24,3 36,9 42,15 42,27 36,33 12,33" fill="#007a68"/>
            <polygon points="9,24 9,18 15,12 24,6 33,12 39,18 39,24 33,30 15,30" fill="#00dcb8"/>
            <polygon points="12,24 12,18 18,12 24,9 30,12 36,18 36,24 30,27 18,27" fill="#060805"/>
            <rect x="27" y="12" width="12" height="3" fill="#00b49a"/>
            <rect x="15" y="18" width="15" height="6" fill="#008a76"/>
            """,
        ["locked"] = """
            <rect x="0" y="6" width="96" height="22" fill="#000000"/>
            <rect x="4" y="8" width="26" height="18" fill="#8a9188"/>
            <rect x="9" y="12" width="16" height="10" fill="#151815"/>
            <rect x="66" y="8" width="26" height="18" fill="#8a9188"/>
            <rect x="71" y="12" width="16" height="10" fill="#151815"/>
            <rect x="28" y="12" width="40" height="10" fill="#8a9188"/>
            <polygon points="42,17 48,12 54,17 54,22 48,27 42,22" fill="#151815"/>
            <rect x="46" y="15" width="4" height="10" fill="#8a9188"/>
            """,
        // ---- 战车特殊物品图标（按物品 ID 匹配，见 StampShopSellPage.ItemIconKey） ----
        // film：666 伪装迷彩 + 667-671 碱性/镜面/隐形/防火/耐寒防护膜（一张防护膜/贴膜）
        ["film"] = """
            <rect x="6" y="8" width="36" height="32" fill="#000000"/>
            <rect x="9" y="11" width="30" height="26" fill="#3a8fa0"/>
            <rect x="12" y="14" width="24" height="20" fill="#7fe3ef"/>
            <rect x="15" y="17" width="18" height="3" fill="#ffffff"/>
            <polygon points="42,34 42,42 34,42" fill="#000000"/>
            <polygon points="39,35 39,39 35,39" fill="#c8f7ff"/>
            <rect x="20" y="10" width="10" height="4" fill="#000000"/>
            <rect x="22" y="11" width="6" height="2" fill="#e6ffff"/>
            """,
        // auxx：672-677 接地链/黑钢锁/毛绒兔兔/安全护符/邻居君/增值君（战车辅助/接地类挂件）
        ["auxx"] = """
            <rect x="4" y="28" width="40" height="12" fill="#000000"/>
            <rect x="7" y="30" width="34" height="8" fill="#8a94a0"/>
            <rect x="10" y="32" width="6" height="4" fill="#d0d8e0"/>
            <rect x="30" y="32" width="6" height="4" fill="#d0d8e0"/>
            <rect x="20" y="10" width="8" height="22" fill="#000000"/>
            <rect x="22" y="12" width="4" height="20" fill="#c9a23a"/>
            <circle cx="24" cy="12" r="6" fill="#000000"/>
            <circle cx="24" cy="12" r="3" fill="#e0c060"/>
            <rect x="10" y="16" width="20" height="3" fill="#000000"/>
            <rect x="12" y="17" width="18" height="1" fill="#a0a8b0"/>
            """,
        // stain：699-702 铅化蘑菇/巨大铅化蘑菇/鸟粪/信件印章（粘在战车物品栏上、只能洗车清除的污物）
        ["stain"] = """
            <rect x="6" y="10" width="36" height="28" fill="#000000"/>
            <rect x="9" y="12" width="30" height="24" fill="#46523c"/>
            <polygon points="18,18 26,12 34,18 36,26 30,32 22,34 14,28 14,22" fill="#9a7a3a"/>
            <polygon points="20,20 26,16 31,20 32,26 28,30 22,31 17,27 17,22" fill="#c9a23a"/>
            <circle cx="23" cy="23" r="2" fill="#5a4520"/>
            <circle cx="28" cy="27" r="2" fill="#e5d08a"/>
            <rect x="12" y="34" width="8" height="3" fill="#c9a23a"/>
            <rect x="26" y="34" width="10" height="3" fill="#9a7a3a"/>
            """,
        // ---- 战车装备页 9 个槽位的专属图标（equip_chassis/equip_cunit/equip_engine1/equip_engine2/equip_1..5） ----
        ["equip_chassis"] = """
            <rect x="4" y="28" width="40" height="10" fill="#000000"/>
            <rect x="6" y="30" width="36" height="6" fill="#8d9a8d"/>
            <rect x="10" y="18" width="28" height="12" fill="#000000"/>
            <rect x="12" y="20" width="24" height="8" fill="#566b3d"/>
            <rect x="20" y="12" width="8" height="8" fill="#000000"/>
            <rect x="21" y="13" width="6" height="6" fill="#9aa894"/>
            <rect x="1" y="38" width="46" height="4" fill="#000000"/>
            """,
        ["equip_cunit"] = """
            <rect x="6" y="10" width="36" height="28" fill="#000000"/>
            <rect x="9" y="13" width="30" height="18" fill="#39908a"/>
            <rect x="13" y="17" width="22" height="10" fill="#061f1c"/>
            <rect x="16" y="20" width="4" height="4" fill="#5ff0c0"/>
            <rect x="24" y="20" width="8" height="4" fill="#5ff0c0"/>
            <rect x="14" y="34" width="20" height="4" fill="#c9a23a"/>
            """,
        ["equip_engine1"] = """
            <rect x="8" y="16" width="30" height="24" fill="#000000"/>
            <rect x="11" y="19" width="24" height="18" fill="#8a94a0"/>
            <rect x="2" y="22" width="8" height="10" fill="#000000"/>
            <rect x="38" y="22" width="8" height="10" fill="#000000"/>
            <rect x="18" y="8" width="8" height="8" fill="#000000"/>
            <rect x="20" y="10" width="4" height="6" fill="#e0aa4c"/>
            <rect x="16" y="25" width="14" height="4" fill="#3a424a"/>
            """,
        ["equip_engine2"] = """
            <rect x="4" y="16" width="40" height="24" fill="#000000"/>
            <rect x="7" y="19" width="16" height="18" fill="#8a94a0"/>
            <rect x="25" y="19" width="16" height="18" fill="#8a94a0"/>
            <rect x="10" y="8" width="6" height="8" fill="#000000"/>
            <rect x="12" y="10" width="2" height="6" fill="#e0aa4c"/>
            <rect x="30" y="8" width="6" height="8" fill="#000000"/>
            <rect x="32" y="10" width="2" height="6" fill="#e0aa4c"/>
            <rect x="9" y="25" width="12" height="4" fill="#3a424a"/>
            <rect x="27" y="25" width="12" height="4" fill="#3a424a"/>
            """,
        ["equip_1"] = """
            <rect x="6" y="18" width="22" height="16" fill="#000000"/>
            <rect x="9" y="21" width="16" height="10" fill="#8a94a0"/>
            <rect x="28" y="20" width="12" height="8" fill="#000000"/>
            <rect x="30" y="23" width="10" height="3" fill="#b0bcc8"/>
            <rect x="40" y="17" width="6" height="14" fill="#000000"/>
            <rect x="41" y="20" width="4" height="8" fill="#c9a23a"/>
            """,
        ["equip_2"] = """
            <rect x="4" y="16" width="24" height="12" fill="#000000"/>
            <rect x="7" y="19" width="18" height="6" fill="#8a94a0"/>
            <rect x="4" y="30" width="24" height="10" fill="#000000"/>
            <rect x="7" y="32" width="18" height="6" fill="#8a94a0"/>
            <rect x="28" y="18" width="14" height="5" fill="#000000"/>
            <rect x="30" y="20" width="12" height="2" fill="#b0bcc8"/>
            <rect x="28" y="32" width="14" height="5" fill="#000000"/>
            <rect x="30" y="34" width="12" height="2" fill="#b0bcc8"/>
            <rect x="40" y="15" width="6" height="24" fill="#000000"/>
            <rect x="41" y="18" width="4" height="18" fill="#c9a23a"/>
            """,
        ["equip_3"] = """
            <rect x="6" y="18" width="22" height="14" fill="#000000"/>
            <rect x="9" y="21" width="16" height="8" fill="#6f8f4a"/>
            <rect x="28" y="12" width="14" height="4" fill="#000000"/>
            <rect x="28" y="23" width="14" height="4" fill="#000000"/>
            <rect x="28" y="34" width="14" height="4" fill="#000000"/>
            <rect x="40" y="10" width="6" height="30" fill="#000000"/>
            <rect x="42" y="13" width="2" height="24" fill="#c9a23a"/>
            """,
        ["equip_4"] = """
            <polygon points="6,38 28,14 38,8 44,14 38,22 16,44" fill="#000000"/>
            <polygon points="10,37 29,17 37,12 40,15 34,21 15,40" fill="#c94a32"/>
            <polygon points="37,10 43,8 43,14" fill="#e8e8e8"/>
            <rect x="4" y="38" width="8" height="8" fill="#000000"/>
            """,
        ["equip_5"] = """
            <polygon points="8,28 8,16 16,10 24,4 32,10 40,16 40,28 34,36 14,36" fill="#000000"/>
            <polygon points="11,27 11,18 17,13 24,8 31,13 37,18 37,27 33,33 15,33" fill="#3a8fa0"/>
            <polygon points="14,26 14,19 18,15 24,11 30,15 34,19 34,26 31,30 17,30" fill="#0a1c22"/>
            <rect x="18" y="18" width="12" height="6" fill="#5fd8e8"/>
            """,
        // ---- 按物品细分类型的行图标（Category 见 StampShopSellPage.ItemIconKey） ----
        ["weapon"] = """
            <polygon points="10,20 36,20 42,26 36,32 10,32" fill="#000000"/>
            <polygon points="12,22 34,22 38,26 34,30 12,30" fill="#dfe4e8"/>
            <rect x="14" y="14" width="5" height="24" fill="#000000"/>
            <rect x="15" y="16" width="3" height="20" fill="#c9a23a"/>
            <rect x="2" y="23" width="10" height="6" fill="#000000"/>
            <rect x="3" y="24" width="8" height="4" fill="#8a5a2c"/>
            """,
        ["helmet"] = """
            <polygon points="8,30 10,14 18,6 30,6 38,14 40,30" fill="#000000"/>
            <polygon points="11,28 13,16 19,9 29,9 35,16 37,28" fill="#b08a40"/>
            <rect x="6" y="27" width="36" height="6" fill="#000000"/>
            <rect x="9" y="28" width="30" height="3" fill="#e0c060"/>
            """,
        ["clothes"] = """
            <polygon points="14,4 20,8 24,4 28,8 34,4 42,14 36,22 32,18 32,42 16,42 16,18 12,22 6,14" fill="#000000"/>
            <polygon points="15,7 20,10 24,6 28,10 33,7 39,14 35,18 30,14 30,40 18,40 18,14 13,18 9,14" fill="#6f9a4a"/>
            <rect x="23" y="14" width="2" height="26" fill="#41602a"/>
            """,
        ["shoes"] = """
            <polygon points="8,36 10,18 20,18 20,26 34,30 42,34 42,40 8,40" fill="#000000"/>
            <polygon points="10,36 12,20 18,20 18,28 33,32 40,35 40,38 10,38" fill="#7a5a34"/>
            <rect x="10" y="37" width="30" height="2" fill="#c9b080"/>
            """,
        ["gloves"] = """
            <polygon points="12,42 6,28 10,24 14,30 14,10 20,10 20,6 26,6 26,10 30,10 30,28 34,20 40,24 36,38 30,42" fill="#000000"/>
            <polygon points="14,40 9,28 12,26 16,34 16,12 20,12 20,8 24,8 24,12 28,12 28,30 34,22 37,25 34,36 28,40" fill="#c9a23a"/>
            """,
        ["accessory"] = """
            <polygon points="24,4 34,14 24,28 14,14" fill="#000000"/>
            <polygon points="24,9 30,14 24,24 18,14" fill="#6fd8ff"/>
            <rect x="22" y="11" width="3" height="3" fill="#d8fbff"/>
            <circle cx="24" cy="34" r="9" fill="#000000"/>
            <circle cx="24" cy="34" r="5" fill="#060805"/>
            """,
        ["chassis"] = """
            <polygon points="4,26 10,14 26,12 34,16 44,20 44,28 38,34 10,34" fill="#000000"/>
            <polygon points="6,26 11,16 25,14 33,18 42,22 42,27 37,32 11,32" fill="#5f7f4a"/>
            <rect x="6" y="30" width="34" height="6" fill="#000000"/>
            <rect x="9" y="31" width="28" height="3" fill="#a9b89a"/>
            """,
        ["engine"] = """
            <rect x="8" y="16" width="30" height="24" fill="#000000"/>
            <rect x="11" y="19" width="24" height="18" fill="#8a94a0"/>
            <rect x="2" y="22" width="8" height="10" fill="#000000"/>
            <rect x="38" y="22" width="8" height="10" fill="#000000"/>
            <rect x="16" y="16" width="6" height="8" fill="#000000"/>
            <rect x="26" y="16" width="6" height="8" fill="#000000"/>
            <rect x="17" y="19" width="4" height="5" fill="#d0d8e0"/>
            <rect x="27" y="19" width="4" height="5" fill="#d0d8e0"/>
            <rect x="16" y="25" width="14" height="4" fill="#3a424a"/>
            """,
        ["cunit"] = """
            <rect x="6" y="10" width="36" height="28" fill="#000000"/>
            <rect x="9" y="13" width="30" height="18" fill="#39908a"/>
            <rect x="13" y="17" width="22" height="10" fill="#061f1c"/>
            <rect x="16" y="20" width="4" height="4" fill="#5ff0c0"/>
            <rect x="24" y="20" width="8" height="4" fill="#5ff0c0"/>
            <rect x="14" y="34" width="20" height="4" fill="#c9a23a"/>
            """,
        ["mainGun"] = """
            <rect x="4" y="14" width="20" height="24" fill="#000000"/>
            <rect x="7" y="17" width="14" height="18" fill="#8a94a0"/>
            <rect x="22" y="20" width="16" height="8" fill="#000000"/>
            <rect x="24" y="22" width="14" height="4" fill="#b0bcc8"/>
            <rect x="36" y="16" width="8" height="16" fill="#000000"/>
            <rect x="38" y="19" width="5" height="10" fill="#c9a23a"/>
            <rect x="4" y="32" width="26" height="6" fill="#000000"/>
            """,
        ["subGun"] = """
            <rect x="4" y="20" width="20" height="16" fill="#000000"/>
            <rect x="7" y="22" width="14" height="12" fill="#8a94a0"/>
            <rect x="22" y="16" width="20" height="4" fill="#000000"/>
            <rect x="22" y="23" width="20" height="4" fill="#000000"/>
            <rect x="22" y="30" width="20" height="4" fill="#000000"/>
            <rect x="38" y="12" width="6" height="26" fill="#000000"/>
            <rect x="40" y="15" width="3" height="20" fill="#c9a23a"/>
            """,
        ["se"] = """
            <polygon points="6,36 28,14 38,8 44,14 36,24 14,44" fill="#000000"/>
            <polygon points="10,35 29,16 37,12 40,15 33,23 14,40" fill="#c93b32"/>
            <polygon points="36,10 42,8 42,14" fill="#e8e8e8"/>
            <rect x="4" y="36" width="8" height="8" fill="#000000"/>
            """,
        ["cargo"] = """
            <rect x="8" y="16" width="32" height="24" fill="#000000"/>
            <rect x="11" y="19" width="26" height="18" fill="#a0783a"/>
            <rect x="18" y="10" width="12" height="6" fill="#000000"/>
            <rect x="20" y="13" width="8" height="3" fill="#a0783a"/>
            <rect x="11" y="26" width="26" height="3" fill="#6b4a20"/>
            """,
        ["scrap"] = """
            <polygon points="3,30 9,12 18,6 30,9 39,21 39,30 33,33 9,33" fill="#007867"/>
            <polygon points="6,27 12,15 18,9 27,12 36,21 36,27 30,30 12,30" fill="#00b49a"/>
            <rect x="15" y="15" width="6" height="3" fill="#00dcb8"/>
            <rect x="24" y="21" width="6" height="3" fill="#007867"/>
            """,
        ["ammo"] = """
            <polygon points="12,6 18,14 18,40 6,40 6,14" fill="#000000"/>
            <polygon points="12,10 16,16 16,38 8,38 8,16" fill="#c9a23a"/>
            <polygon points="32,10 38,18 38,42 26,42 26,18" fill="#000000"/>
            <polygon points="32,14 36,20 36,40 28,40 28,20" fill="#b08a40"/>
            """,
    };
}
