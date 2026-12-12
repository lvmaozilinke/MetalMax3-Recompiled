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
    MM3_ACT_WAN_SET_SERVER = 22,    // arg: 0=ffzsws.top:8787, 1=192.168.1.77:8787, 2=127.0.0.1:8787
    MM3_ACT_WAN_TOGGLE_RELAY = 23,  // 切换强制中继模式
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
    MM3_CTRL_COUNT = 15,
};

struct Mm3UiSettings {
    int32_t language;           // 0=zh-CN, 1=zh-TW, 2=en, 3=ja
    int32_t screen_layout;      // 0=Stacked, 1=TopOnly, 2=BottomOnly, 3=Auto, 4=Horizontal, 5=CornerOverlay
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
    int32_t encounter_rate_opt; // 0/1: 遇敌率优化(低遇敌,默认关闭)
    int32_t show_perf_overlay;  // 0/1: show FPS & frame-time performance overlay
    int32_t key_bindings[MM3_CTRL_COUNT]; // SDL_Scancode
    int32_t pad_bindings[MM3_CTRL_COUNT]; // encoded pad button/axis
    // 追加字段:必须与 C# 端 Mm3UiSettings 末尾字段顺序/类型完全一致。
    int32_t render_scale_3d;   // 1=1x(原版 256x192), 2=2x(512x384), 4=4x(1024x768), 6=6x(1536x1152), 默认 4
    int32_t cpu_budget_mode;   // 兼容旧 INI 的保留字段(宿主恒按满速 2.0x 注入), 默认 0
    int32_t hd_battle_bg;      // 0/1: 战斗 3D 高清背景材质包开关, 默认 0
};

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
};

typedef void (*Mm3ActionCallback)(int32_t action, int32_t arg, const char* path);

MM3_UI_API bool mm3_ui_init(void* sdlWindow, const Mm3UiSettings* initialSettings, Mm3ActionCallback onAction);
MM3_UI_API void mm3_ui_shutdown();
MM3_UI_API bool mm3_ui_handle_event(const void* sdlEvent);
MM3_UI_API void mm3_ui_update(const Mm3DebugTelemetry* telemetry);
MM3_UI_API void mm3_ui_get_settings(Mm3UiSettings* outSettings);
MM3_UI_API void mm3_ui_set_settings(const Mm3UiSettings* settings);
MM3_UI_API void mm3_ui_show_toast(const char* type, const char* title, const char* message, int32_t durationMs);
MM3_UI_API bool mm3_ui_is_menu_open();
MM3_UI_API bool mm3_ui_is_game_paused();
MM3_UI_API void mm3_ui_open_prelaunch();
MM3_UI_API void mm3_ui_open_menu_bar();

// Vulkan hooks (bridged from NDSRenderer.IRenderHooks)
MM3_UI_API bool mm3_ui_vk_init(void* vkInstance, void* vkPhysicalDevice, void* vkDevice, void* vkQueue, uint32_t queueFamily);
MM3_UI_API void mm3_ui_vk_draw(void* vkCommandBuffer, void* vkImage, void* vkImageView, uint32_t vkFormat, uint32_t width, uint32_t height, uint32_t currentLayout);
MM3_UI_API void mm3_ui_vk_deinit();
