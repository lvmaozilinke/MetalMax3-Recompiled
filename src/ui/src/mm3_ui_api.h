#pragma once

#include <cstdint>

#if defined(_WIN32)
  #if defined(MM3_UI_EXPORTS)
    #define MM3_UI_API extern "C" __declspec(dllexport)
  #else
    #define MM3_UI_API extern "C" __declspec(dllimport)
  #endif
#else
  #define MM3_UI_API extern "C" __attribute__((visibility("default")))
#endif

enum Mm3Action : int32_t {
    MM3_ACT_NONE = 0,
    MM3_ACT_LAUNCH_GAME = 1,
    MM3_ACT_RESUME_GAME = 2,
    MM3_ACT_PAUSE_GAME = 3,
    MM3_ACT_RESET_GAME = 4,
    MM3_ACT_QUIT = 5,
    MM3_ACT_SETTINGS_CHANGED = 6,
    MM3_ACT_SAVE_BATTERY = 7,
    MM3_ACT_SELECT_ROM = 8,
    MM3_ACT_STEP_FRAME = 9,
    MM3_ACT_FORCE_BRIGHT_CLEAR = 10,
    MM3_ACT_TOGGLE_FULLSCREEN = 11,
    MM3_ACT_IMPORT_SAVE = 12,
    MM3_ACT_EXPORT_SAVE = 13,
    MM3_ACT_CYCLE_LAYOUT = 14,
    MM3_ACT_TOGGLE_SWAP = 15,
    MM3_ACT_CYCLE_FILTER = 16,
    MM3_ACT_RESTART_APP = 17,   // 设置窗口关闭时确认「立即重启」:保存设置/存档后重启进程
    MM3_ACT_WAN_HOST = 18,          // arg: force_relay(0/1), path: nullptr
    MM3_ACT_WAN_JOIN = 19,          // arg: force_relay(0/1), path: 6位房间码(若为空则由宿主提示)
    MM3_ACT_WAN_LEAVE = 20,         // 离开/关闭当前房间
    MM3_ACT_WAN_COPY_CODE = 21,     // 复制当前房间码到剪贴板
    MM3_ACT_WAN_SET_SERVER = 22,    // arg: 0=默认公网(https://mm3.ffzsws.top:2053), 1=192.168.1.77:8787, 2=127.0.0.1:8787
    MM3_ACT_WAN_TOGGLE_RELAY = 23,  // 切换强制中继模式
    MM3_ACT_WAN_SEND_CHAT = 24,     // arg=0, path=UTF-8 聊天文本(昵称由宿主补上)
    MM3_ACT_SAVE_SLOT = 25,         // arg: 槽位 1..8(0=用宿主当前槽位)
    MM3_ACT_LOAD_SLOT = 26,         // arg: 槽位 1..8(0=用宿主当前槽位)
    MM3_ACT_NEXT_SLOT = 27,         // 切换到下一槽位
    MM3_ACT_PREV_SLOT = 28,         // 切换到上一槽位
    MM3_ACT_DELETE_SLOT = 29,       // 删除指定槽位的即时存档与缩略图（arg=槽位 1..8）
    MM3_ACT_SET_SLOT = 30,          // 把指定槽位设为当前槽位（arg=槽位 1..8，供 F5/F8 使用）
    MM3_ACT_CUSTOM_CHEATS_SAVE = 31,   // path=UTF-8 自定义金手指文件全文（菜单内编辑器保存）
    MM3_ACT_CUSTOM_CHEATS_RELOAD = 32, // 强制重新读取 data/cheats/custom.txt
    MM3_ACT_CUSTOM_CHEATS_OPEN = 33,   // 用系统默认编辑器打开自定义金手指文件
    MM3_ACT_CUSTOM_CHEATS_TOGGLE = 34, // arg=(分组索引<<1)|目标启用状态，path=分组标题
    MM3_ACT_CUSTOM_CHEATS_DISABLE_ALL = 35, // 一键关闭全部分组的自定义金手指（写回 off 标记并重载）
    MM3_ACT_NATIVE_GAME_REFRESH = 36,       // 立即强制重读背包/战车数据并推送给「游戏数据」页
    MM3_ACT_NATIVE_SET_VEHICLE_ITEM = 37,   // 改战车装备/容量ID: arg=车辆ID, path="E:槽:新ID" / "C:槽:新ID"
    MM3_ACT_NATIVE_SET_ITEM_QUANTITY = 38,  // 改背包数量: arg=分类(0..3), path="槽:数量"
    MM3_ACT_NATIVE_SET_VEHICLE_RAW = 39,    // 改装备槽u16字段: arg=车辆ID, path="槽:字偏移:值"
    MM3_ACT_NATIVE_SET_VEHICLE_BYTE = 40,   // 改装备槽字节: arg=车辆ID, path="槽:字节偏移:值"
    MM3_ACT_ROGUELIKE = 41,                 // arg=0, path=肉鸽命令（open/new/continue/route:... 等）
    MM3_ACT_WAN_REFRESH_ROOMS = 42,         // 刷新在线联机房间列表
    MM3_ACT_WAN_START_BATTLE = 43,          // 从联机大厅发起/进入原生对战模式
    MM3_ACT_WAN_GUEST_READY = 44,           // 客机发送准备就绪消息
    MM3_ACT_WAN_SELECT_SAVE = 45,           // 联机房间外部选择 1..3 号电池存档 (arg=0..2)
    MM3_ACT_WAN_SET_READY = 46,             // 切换联机房间准备状态 (arg=1 准备, 0 取消)
    MM3_ACT_WAN_OPEN_LOBBY = 47,            // 打开联机大厅时通知宿主预热后台 DS 并读取 3 槽存档
    MM3_ACT_WAN_SELECT_CHAR = 48,           // 单人战模式外部选择出战角色 (arg=0..2)
    MM3_ACT_LOAD_AUTO_SAVE = 49,            // path=自动存档 ID
    MM3_ACT_DELETE_AUTO_SAVE = 50,          // path=自动存档 ID
    MM3_ACT_PROMOTE_AUTO_SAVE = 51,         // arg=目标手动槽位 1..8(0=当前槽位), path=自动存档 ID
    MM3_ACT_TOGGLE_AUTO_SAVE = 52,          // arg=0/1: 开关后台自动保存
    MM3_ACT_WAN_EDIT_SERVER = 53,           // 安卓专属: 宿主弹出原生输入框编辑联机服务器地址
    MM3_ACT_WAN_JOIN_PROMPT = 54,           // 安卓专属: 宿主弹出原生输入框输入 6 位房间码加入
    MM3_ACT_EDIT_CUSTOM_LAYOUT = 55,        // 关闭菜单并进入自定义上下屏交互式布局编辑器
};

enum Mm3ControlIndex : int32_t {
    MM3_CTRL_UP = 0,
    MM3_CTRL_DOWN = 1,
    MM3_CTRL_LEFT = 2,
    MM3_CTRL_RIGHT = 3,
    MM3_CTRL_A = 4,
    MM3_CTRL_B = 5,
    MM3_CTRL_X = 6,
    MM3_CTRL_Y = 7,
    MM3_CTRL_L = 8,
    MM3_CTRL_R = 9,
    MM3_CTRL_SELECT = 10,
    MM3_CTRL_START = 11,
    MM3_CTRL_OPEN_MENU = 12,
    MM3_CTRL_FULLSCREEN = 13,
    MM3_CTRL_FAST_FORWARD = 14,
    MM3_CTRL_SLOT_SAVE = 15,
    MM3_CTRL_SLOT_LOAD = 16,
    MM3_CTRL_SLOT_PREV = 17,
    MM3_CTRL_SLOT_NEXT = 18,
    MM3_CTRL_OPEN_CHEATS = 19,
    MM3_CTRL_DEV_TOOLS = 20,
    MM3_CTRL_COUNT = 21,
};

struct Mm3UiSettings {
    int32_t language;           // 0=zh-CN, 1=zh-TW, 2=en, 3=ja
    int32_t screen_layout;      // 0=Stacked, 1=TopOnly, 2=BottomOnly, 3=Auto, 4=Horizontal, 5=CornerOverlay, 6=Custom
    int32_t swap_screens;       // 0/1
    int32_t window_scale;       // 1..6
    int32_t fullscreen;         // 0/1
    int32_t margin_width;       // 0..64
    int32_t volume;             // 0..100
    int32_t muted;              // 0/1
    int32_t skip_launcher;      // 0/1
    float ui_scale;             // 0.0f = auto display scale, else 0.5..2.0
    int32_t pip_corner;         // 0=TopLeft, 1=TopRight, 2=BottomLeft, 3=BottomRight
    int32_t pip_size;           // 0=25%, 1=33%, 2=42%, 3=52%, 4=62%, 5=72%, 6=12%, 7=16%, 8=20%
    int32_t pip_prefer_outside; // 0=Inside corner, 1=Prefer outer black bars
    int32_t graphics_filter;    // 0=Auto, 1=Pixel(Nearest), 2=Smooth(Linear)
    int32_t fast_forward_speed; // 0=2x, 1=4x, 2=Unlimited
    int32_t pause_unfocused;    // 0/1
    int32_t field_camera_dist;  // 0=100%, 1=115%, 2=130%, 3=145%
    int32_t battle_camera_zoom; // 0=100%(Off), 1=115%, 2=125%, 3=135%
    int32_t battle_hud_split;   // 0/1: split bottom-screen status strips to right edge in battle
    int32_t encounter_rate_opt; // 0/1: 遇敌率优化(低遇敌,默认开启)
    int32_t show_perf_overlay;  // 0/1: show FPS & frame-time performance overlay
    int32_t key_bindings[MM3_CTRL_COUNT]; // SDL_Scancode
    int32_t pad_bindings[MM3_CTRL_COUNT]; // encoded pad button/axis
    // 追加字段:必须与 C# 端 Mm3UiSettings 末尾字段顺序/类型完全一致。
    int32_t render_scale_3d;   // 1=1x(原版 256x192), 2=2x(512x384), 4=4x(1024x768), 6=6x(1536x1152), 默认 4
    int32_t cpu_budget_mode;   // 兼容旧 INI 的保留字段(宿主恒按满速 2.0x 注入), 默认 0
    int32_t hd_battle_bg;      // 0/1: 战斗 3D 高清背景材质包开关, 默认 0
    // 追加字段(第二批):必须与 C# 端 Mm3UiSettings 末尾字段顺序/类型完全一致。
    int32_t overlay_flags;     // 位掩码(默认 0x0F): bit0=分辨率/3D, bit1=FPS/帧时间, bit2=GPU/内存, bit3=联机状态/延迟/质量
    uint32_t cheat_flags;      // 单人金手指位掩码低 32 位(bit0..bit31, 默认 0)
    int32_t wan_udp_port;      // 联机 UDP 端口(默认 8788, 1..65535)
char wan_server_url[128];  // 可配置联机服务器 URL(默认 "https://mm3.ffzsws.top:2053")
    char wan_nickname[32];     // 联机玩家昵称(默认 "猎人")
    // 金手指高 32 位:bit0..bit8 <=> 全局 bit32..bit40(布尔开关);bit9 <=> 全局 bit41(按住 B 键行走立刻遇敌);
    // bit10..bit12 <=> 全局 bit42..bit44(战斗结算经验倍率 0..7);bit13..bit15 <=> 全局 bit45..bit47(战斗结算金钱倍率 0..5);
    // bit16..bit17 <=> 全局 bit48..bit49(移动速度倍率 0..3);bit18 <=> 全局 bit50(战后敌人全物品掉落);
    // bit19..bit22 <=> 全局 bit51..bit54(恢复/战斗/特殊道具/装备首格数量锁定 99)。
    // 默认 0,有效位仅低 23 位(0x7FFFFF)。
    uint32_t cheat_flags_hi;
    // 追加字段(第三批):必须与 C# 端 Mm3UiSettings 末尾字段顺序/类型完全一致。
    int32_t fps_120_experimental; // 0/1: 实验性 120FPS 模式(3D 帧间插值 + 高刷呈现), 默认 0
    int32_t tank_menu_y_switch;
    int32_t guide_encounter;
    int32_t enemy_hp_scope, enemy_hp_style;
    // 左右并排(横屏)的上/下屏比例偏移:1..301 = -150..150,151=均等;0=旧版宿主未写该字段。
    int32_t horizontal_split_bias;
    // 横屏小屏垂直位置偏移:1=居上,2=居中,3=居下;0=旧版宿主未写该字段。
    int32_t horizontal_small_pos_bias;
    // 后处理滤镜强度:0..100;0=旧版宿主未写该字段时使用默认 100。
    int32_t filter_strength;
    // 下屏独立滤镜:0=Auto,1=Pixel,2=Smooth,3=Sharp,4=Scanline,5=Lcd,6=NdsColor;0=旧版未写。
    int32_t bottom_filter;
    // 下屏滤镜强度:0..100;0=旧版未写时使用默认 100。
    int32_t bottom_filter_strength;
    // 多人共乘
    int32_t vehicle_passengers;
    // 载具乘坐调整子项:顺序/类型必须与 C# 端 Mm3UiSettings 末尾字段完全一致。
    int32_t allow_dog_vehicle;        // 0/1: 允许狗上车,默认 0(关)
    int32_t vehicle_seat_limits[15];  // 各车座位上限 1..4,默认 4(按内部车辆槽位)
    // 战斗调试:敌人入场 HP 覆盖(0=关闭,1..9999999)与敌方伤害倍率(1=原版,2..5)。
    // 顺序/类型必须与 C# 端 Mm3UiSettings 末尾字段完全一致。
    int32_t battle_enemy_hp_override;
    int32_t battle_enemy_damage_mult;
    // 追加字段(第四批):必须与 C# 端 Mm3UiSettings 末尾字段顺序/类型完全一致。
    int32_t hd_status_overlay;        // 0/1: 战斗中显示高清场景资产加载进度叠加层,默认 0(关)
    int32_t battle_attack_memory_mode;
    int32_t battle_transform_control;
    int32_t battle_transform_auto_release;
    int32_t battle_transform_release_hp_percent;
    int32_t battle_roar_armor_percent;
    int32_t battle_roar_extra_action_percent;
    int32_t battle_steel_claw_damage_percent;
    int32_t battle_at_slash_damage_percent;
    int32_t battle_hunter_killer_damage_percent;
    int32_t bounty_encounter;
    int32_t guide_encounter_mix_neighbors;
    int32_t guide_encounter_max_enemies;
	int32_t rmi_windowed;
    int32_t rmi_windowed_debug;
	
	// 战斗进入过渡字段:必须与 C# 端 Mm3UiSettings 末尾字段顺序/类型完全一致。
    int32_t battle_transition_mode;     // 0=旧版未写, 1=关闭, 2..10=九种转场(2弹簧臂/3波纹/4EVA警戒/5风车/6超时空/7墨染/8像素崩解/9镜面碎裂/10显像管)
    int32_t battle_transition_strength; // 0=旧版未写, 1..100=强度
    int32_t tank_replace_confirm;       // 0/1: 战车装载列表覆盖已有物品前弹出原生确认框
    int32_t ui_style;                   // 1=荒原终端（新版）, 2=经典版；0=旧版 UI 未写。
    // 追加字段(第五批):必须与 C# 端 Mm3UiSettings 末尾字段顺序/类型完全一致。
    int32_t stamp_shop_sell_ui;         // 0/1: 优化售出界面（1:1 下屏多选窗口），重启后生效
    int32_t stamp_shop_sell_ui_debug;   // 0/1: 优化售出界面调试日志，重启后生效
    // 5: 下屏叠加黑边宽度，偏移编码：0=旧版 UI 未写，1..65 对应 -32..+32 像素，33=默认 0。
    int32_t pip_border_width_bias;
    int32_t npc_dialogue_glyph_debug;
    int32_t disabled_npc_dialogue_modes;
    int32_t hd_dialog_text;
    int32_t hd_dialog_font, hd_dialog_size, hd_dialog_tint;
    int32_t battle_action_gap, battle_message_speed;
    int32_t battle_animation_speed;
    int32_t battle_settlement;
    int32_t subjobs;
    int32_t subjob_dedup;
    int32_t battle_bike_skills;
    int32_t scrap_transfer;
    int32_t enemy_hp_pct, enemy_attack_pct, enemy_defense_pct, enemy_speed_pct, enemy_stats_hud;
    int32_t ng_difficulty, enemy_force_defaults;
    int32_t battle_actor_highlight;
    int32_t actor_color, actor_speed, actor_width, actor_red, actor_green, actor_blue;
    int32_t battle_commands;
    int32_t allow_unsafe_savestate;     // 0=半即时存档(安全限制), 1=即时存档(任意时机内存保存)
};

static_assert(sizeof(Mm3UiSettings) == 764);

struct Mm3DebugTelemetry {
    float fps;
    float cpu_speed_pct;
    float frame_ms;
    float max_frame_ms;
    uint32_t arm9_pc;
    uint32_t arm7_pc;
    uint32_t disp_a;
    uint32_t disp_b;
    uint16_t bright_a;
    uint16_t bright_b;
    uint16_t bld_cnt_a;
    uint16_t bld_cnt_b;
    uint32_t disp3d_cnt;
    int32_t polygon_count;
    int32_t vram_nz;
    int32_t pal_nz;
    int32_t oam_nz;
    uint64_t frame_count;
    int32_t paused;
    int32_t game_running;
    int32_t rom_ready;
    int32_t fast_forwarding;
    char rom_label[260];
    // 追加字段:必须与 C# 端 Mm3DebugTelemetry 末尾字段顺序/类型完全一致。
    int32_t win_width;
    int32_t win_height;
    int32_t render_width_3d;
    int32_t render_height_3d;
    int32_t scale_3d;
    float submit_ms;
    int32_t mem_mb;
    int32_t wan_active;       // 0=未连接, 1=房主, 2=客机
    int32_t wan_force_relay;  // 0=自动打洞+中继兜底, 1=强制中继
    int32_t wan_peer_count;   // 已连对端数 (0..7)
    int32_t wan_rtt_ms;       // -1=无, >=0 为毫秒
    char    wan_code[16];     // 6位房间码或空串
    char    wan_link[24];     // "NONE" / "PROBING" / "LAN_DIRECT" / "P2P_DIRECT" / "RELAY"
    char    wan_server[128];  // 当前服务器 URL
    // 追加字段:必须与 C# 端 Mm3DebugTelemetry 末尾字段顺序/类型完全一致。
    int32_t hd_status;        // 0=无/关闭, 1=加载中, 2=已就绪
    int32_t hd_matched;       // 已匹配 HD 张数
    int32_t hd_total;         // 当前背景总张数
    int32_t hd_cache_hits;    // 缓存命中张数
    int32_t hd_ms;            // 本次解码+打包耗时(ms)
    int32_t hd_cache_mb;      // 解码缓存占用(MB)
    uint32_t enemy_stats[10][6]; // ID + 1, HP, max HP, ATK, DEF, SPD
    // 追加字段:联机默认/当前服务器健康检测状态。
    int32_t wan_server_online;   // 0=检测中, 1=在线, -1=离线
    int32_t wan_server_ping_ms;  // -1=未知, >=0 为毫秒
};

// 背包 / 战车实时快照（宿主每 200ms 仅在数据变化时推送一次）。
// 字段顺序与字节数必须与 C# 端 UiBridge.Mm3NativeGameData 完全一致。
#define MM3_NATIVE_MAX_ITEMS 560
#define MM3_NATIVE_MAX_VEHICLES 12
#define MM3_NATIVE_EQUIP_SLOTS 9
#define MM3_NATIVE_CARGO_SLOTS 18
#define MM3_NATIVE_AMMO_SLOTS 16
#define MM3_NATIVE_VEHICLE_NAME_BYTES 32

struct Mm3NativeGameData {
    int32_t revision;
    int32_t running;        // 0=未运行/读取失败, 1=已读取
    int32_t item_count;     // items 中有效条目数（仅非空道具）
    int32_t vehicle_count;  // 当前可见战车数
    int32_t category_count[4];  // 各分类非空件数：0恢复 1战斗 2特殊 3装备
    int32_t category_slots[4];  // 各分类总格数
    uint16_t item_slot[MM3_NATIVE_MAX_ITEMS];
    uint16_t item_id[MM3_NATIVE_MAX_ITEMS];
    uint16_t item_quantity[MM3_NATIVE_MAX_ITEMS];
    uint16_t item_category[MM3_NATIVE_MAX_ITEMS];
    int32_t vehicle_row[MM3_NATIVE_MAX_VEHICLES];
    int32_t vehicle_id[MM3_NATIVE_MAX_VEHICLES];
    int32_t vehicle_capacity[MM3_NATIVE_MAX_VEHICLES];
    int32_t vehicle_used_capacity[MM3_NATIVE_MAX_VEHICLES];
    char vehicle_name[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_VEHICLE_NAME_BYTES];  // UTF-8, NUL 结尾
    uint16_t vehicle_equip_item_id[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS];
    uint16_t vehicle_equip_status[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS];
    // 每个装备槽 0x14 字节的 10 个 u16 原始字段（对照游戏内属性用）
    uint16_t vehicle_equip_raw[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS][10];
    // 同一槽的 20 个字节视图（星级+9、当前弹+8、改造+2/+3/+4 等字节字段）
    uint8_t vehicle_equip_bytes[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS][20];
    // ROM 静态目录的基础属性（与实例值对照）；0 表示该装备无此项。
    uint16_t vehicle_equip_base_attack[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS];
    uint16_t vehicle_equip_base_defense[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS];
    uint16_t vehicle_equip_base_ammo[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS];
    uint16_t vehicle_equip_base_weight[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS]; // 0.01t
    uint8_t vehicle_equip_range_code[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS];
    uint8_t vehicle_equip_attribute_code[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS];
    uint8_t vehicle_equip_kind[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS]; // 1武器 2引擎 3C装置 4底盘
    uint8_t vehicle_equip_status_level[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS]; // 0正常 1损伤 2破损
    int32_t vehicle_equip_sell_price[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS];     // 卖价=原价*0.75
    char vehicle_equip_tags[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS][96]; // UTF-8: 类型/范围/属性/特性
    uint16_t vehicle_cargo[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_CARGO_SLOTS];
    uint16_t vehicle_cargo_weight[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_CARGO_SLOTS]; // 0.01t
    char vehicle_cargo_name[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_CARGO_SLOTS][32]; // UTF-8 中文名
    uint8_t vehicle_ammo_shell[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_AMMO_SLOTS];
    uint8_t vehicle_ammo_quantity[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_AMMO_SLOTS];
    // 物品目录名称（UTF-8, NUL 结尾），从 ROM 归档导出；与上面的条目一一对应。
    char item_name[MM3_NATIVE_MAX_ITEMS][32];
    char item_description[MM3_NATIVE_MAX_ITEMS][128];
    char vehicle_equip_name[MM3_NATIVE_MAX_VEHICLES][MM3_NATIVE_EQUIP_SLOTS][32];
};

// 即时存档槽位元数据：宿主每次保存/删除/切换槽位后更新，UI 直接显示缩略图与时间。
struct Mm3SaveSlotInfo {
    int32_t exists;           // 0=空槽位, 1=已有即时存档
    int32_t save_mode;        // 0=未知/旧版存档, 1=安全(半即时), 2=自由(即时)
    int64_t saved_at_unix;    // UTC Unix 秒；UI 转本地时间显示
    char    screenshot_path[320]; // UTF-8 绝对路径（正斜杠），空串表示没有缩略图
};

// 后台自动即时存档槽位元数据（最多 10 个，按时间由近到远排列）。
#define MM3_AUTO_SAVE_SLOT_COUNT 10
struct Mm3AutoSaveSlotInfo {
    int32_t exists;           // 0=空槽位, 1=已有自动存档
    int32_t tier;             // 0=最近(10分钟), 1=小时, 2=每日
    int32_t save_mode;        // 0=未知/旧版存档, 1=安全(半即时), 2=自由(即时)
    int64_t saved_at_unix;    // UTC Unix 秒；UI 转本地时间显示
    char    id[48];           // 唯一 ID（用于读取/删除/转存）
    char    screenshot_path[320]; // UTF-8 绝对路径（正斜杠），空串表示没有缩略图
};

// 联机大厅房间元数据：宿主从 GET /api/lobby 拉取后推送给 UI。
#define MM3_WAN_MAX_ROOMS 32
struct Mm3WanRoomInfo {
    char code[16];
    char name[64];
    char mode[24];
    char mode_label[48];
    char mode_rule[128];
    char host_name[48];
    int32_t players;
    int32_t max_players;
    int32_t is_public;
    int32_t status_full;
    int32_t age_seconds;
};

// 联机模式 3 个原版电池存档（mm3.sav）摘要与备战房间状态。
#define MM3_WAN_BATTERY_SLOTS 3
struct Mm3WanSaveSlotInfo {
    int32_t valid;
    int32_t slot;          // 0..2
    int32_t level;
    int32_t tanks;
    int32_t wanted;
    char name[32];
    char playtime[16];
    char summary[96];
    int32_t char_count;
    char char_label_0[48];
    char char_label_1[48];
    char char_label_2[48];
};

struct Mm3WanRoomState {
    int32_t in_room;         // 0=大厅视图, 1=备战房间视图
    int32_t is_host;         // 0=客机, 1=房主
    int32_t selected_slot;   // 0..2
    int32_t my_ready;        // 0/1
    int32_t host_ready;      // 0/1
    int32_t guest_ready;     // 0/1
    int32_t bg_driver_state; // 0=idle, 1=booting, 2=parked, 3=committing
    int32_t guest_present;   // 0/1
    char code[16];
    char room_name[64];
    char rule_summary[128];
    char host_name[48];
    char host_save[96];
    char guest_name[48];
    char guest_save[96];
    char status_hint[128];
    int32_t is_single_battle; // 0=团队战, 1=单人战
    int32_t selected_char;    // 0..2
};

struct Mm3WanMatchLoadingState {
    int32_t phase;            // 0=hidden, 1=loading, 2=revealing
    int32_t progress;         // 0..100
    int32_t step_index;       // 0..6
    int32_t step_total;       // 6
    char title[64];
    char step_text[128];
    char rule_summary[128];
    char versus_text[128];
};

typedef void (*Mm3ActionCallback)(int32_t action, int32_t arg, const char* path);

MM3_UI_API bool mm3_ui_init(void* sdlWindow, const Mm3UiSettings* initialSettings, Mm3ActionCallback onAction);
MM3_UI_API void mm3_ui_shutdown();
MM3_UI_API bool mm3_ui_handle_event(const void* sdlEvent);
MM3_UI_API void mm3_ui_update(const Mm3DebugTelemetry* telemetry);
MM3_UI_API void mm3_ui_set_native_game_data(const Mm3NativeGameData* data);
MM3_UI_API void mm3_ui_set_save_slots(const Mm3SaveSlotInfo* slots, int32_t count, int32_t revision, int32_t currentSlot);
MM3_UI_API void mm3_ui_set_auto_save_slots(const Mm3AutoSaveSlotInfo* slots, int32_t count, int32_t revision, int32_t enabled, int32_t intervalMinutes);
MM3_UI_API void mm3_ui_set_wan_rooms(const Mm3WanRoomInfo* rooms, int32_t count, int32_t revision);
MM3_UI_API void mm3_ui_set_wan_save_slots(const Mm3WanSaveSlotInfo* slots, int32_t count, int32_t defaultSlot);
MM3_UI_API void mm3_ui_set_wan_room_state(const Mm3WanRoomState* state);
MM3_UI_API void mm3_ui_set_wan_match_loading(const Mm3WanMatchLoadingState* state);
MM3_UI_API void mm3_ui_get_settings(Mm3UiSettings* outSettings);
MM3_UI_API void mm3_ui_set_settings(const Mm3UiSettings* settings);
// durationMs < 0 表示常驻提示，直到下一条普通提示替换或调用方再次推送新提示。
MM3_UI_API void mm3_ui_show_toast(const char* type, const char* title, const char* message, int32_t durationMs);
// Dialog sessions are owned by the SDL UI thread. Text is copied before returning.
struct Mm3DialogOption {
    int32_t id;
    const char* label;
};
typedef void (*Mm3DialogCallback)(uint64_t session, int32_t outcome, int32_t optionId);
// Outcome: 0 = selected, 1 = cancelled. Closing by ID produces no callback.
MM3_UI_API bool mm3_ui_open_dialog(uint64_t session, const char* title, const char* body,
    const Mm3DialogOption* options, int32_t count, Mm3DialogCallback onResult);
MM3_UI_API void mm3_ui_close_dialog(uint64_t session);
MM3_UI_API void mm3_ui_set_dialog_body(uint64_t session, const char* body);
// 通用 RGBA 位图 overlay：宿主把位图贴到指定屏幕矩形（交换链像素坐标）。
// slot 0 = 主页面，slot 1 = 顶部面板，slot 2 = 光标等辅助层（约定由功能包自定义）。
MM3_UI_API bool mm3_ui_overlay_set_bitmap(int32_t slot, const uint8_t* rgba, int32_t width, int32_t height,
    uint32_t x0, uint32_t y0, uint32_t x1, uint32_t y1);
MM3_UI_API void mm3_ui_overlay_set_offset(int32_t slot, float offsetX, float offsetY);
MM3_UI_API void mm3_ui_overlay_clear(int32_t slot);
MM3_UI_API bool mm3_ui_is_menu_open();
MM3_UI_API bool mm3_ui_is_system_menu_open();
MM3_UI_API bool mm3_ui_is_game_paused();
MM3_UI_API void mm3_ui_open_prelaunch();
// 自动加载/自动验证的启动路径不经过启动器按钮；模拟已开始后收起原生覆盖层。
MM3_UI_API void mm3_ui_hide_prelaunch();
MM3_UI_API void mm3_ui_close_wan_window();
MM3_UI_API void mm3_ui_open_wan_window();
MM3_UI_API void mm3_ui_open_menu_bar();
// 宿主把自定义金手指正文/加载状态同步给 UI（设置 → 金手指 页的编辑器、状态行与分组开关使用）。
MM3_UI_API void mm3_ui_set_custom_cheats_text(const char* text);
MM3_UI_API void mm3_ui_set_custom_cheats_status(const char* status);

// 肉鸽（Roguelike）独立界面：宿主拥有玩法状态并生成完整 RML 标记，UI 负责覆盖显示与点击代理。
// mm3_ui_set_roguelike_markup 可在窗口尚未打开时调用，最近一次标记会被缓存并在打开时显示。
MM3_UI_API void mm3_ui_open_roguelike(void);
MM3_UI_API void mm3_ui_set_roguelike_markup(const char* markup);
MM3_UI_API void mm3_ui_set_roguelike_visible(bool visible);
// 当前是否有可见（或处于其他窗口下方、未被关闭）的肉鸽覆盖层；关闭按钮/ESC 本地关闭后立即为 false。
MM3_UI_API bool mm3_ui_is_roguelike_open(void);
// 查询当前活跃输入设备：0=Keyboard, 1=Xbox, 2=PlayStation, 3=Switch。
MM3_UI_API int32_t mm3_ui_get_active_prompt_device(void);
// 肉鸽界面焦点：command 为当前聚焦命令（与标记中 data-focus-cmd 属性值对应，空串清除焦点）。
// 线程安全；窗口仅在下次 update()/show() 时对已有 DOM 增删 gm-focused 类，不重建 DOM。
MM3_UI_API void mm3_ui_set_roguelike_focus(const char* command);
// 肉鸽独立音效：0=Click 1=ItemFocus 2=ItemEnable 3=Play 4=Warning 5=TabChanged；其它值忽略。
MM3_UI_API void mm3_ui_roguelike_play_sound(int32_t soundKind);

// Vulkan hooks (bridged from NDSRenderer.IRenderHooks)
MM3_UI_API bool mm3_ui_vk_init(void* vkInstance, void* vkPhysicalDevice, void* vkDevice, void* vkQueue, uint32_t queueFamily);
MM3_UI_API int mm3_ui_battle_commands(int cursor, int x, int y, int w, int h, int other, int dog, const char* rows, int selected);
MM3_UI_API void mm3_ui_battle_settings();
MM3_UI_API void mm3_ui_vk_draw(void* vkCommandBuffer, void* vkImage, void* vkImageView, uint32_t vkFormat, uint32_t width, uint32_t height, uint32_t currentLayout);
MM3_UI_API void mm3_ui_vk_deinit();
MM3_UI_API void mm3_ui_vk_invalidate_framebuffers();
