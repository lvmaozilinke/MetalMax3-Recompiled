using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NDSRenderer;
using Silk.NET.Vulkan;

namespace MetalMax3;

internal enum Mm3Action : int
{
    None = 0,
    LaunchGame = 1,
    ResumeGame = 2,
    PauseGame = 3,
    ResetGame = 4,
    Quit = 5,
    SettingsChanged = 6,
    SaveBattery = 7,
    SelectRom = 8,
    StepFrame = 9,
    ForceBrightClear = 10,
    ToggleFullscreen = 11,
    ImportSave = 12,
    ExportSave = 13,
    CycleLayout = 14,
    ToggleSwap = 15,
    CycleFilter = 16,
    /// <summary>设置窗口关闭时用户确认“立即重启”：保存设置 / 存档后重启本进程。</summary>
    RestartApp = 17,
    WanHost = 18,
    WanJoin = 19,
    WanLeave = 20,
    WanCopyCode = 21,
    WanSetServer = 22,
    WanToggleRelay = 23,
}

internal static unsafe class UiBridge
{
    public const int ControlCount = 15;

    [StructLayout(LayoutKind.Sequential)]
    public struct Mm3UiSettings
    {
        public int Language;
        public int ScreenLayout;
        public int SwapScreens;
        public int WindowScale;
        public int Fullscreen;
        public int MarginWidth;
        public int Volume;
        public int Muted;
        public int SkipLauncher;
        public float UiScale;
        public int PipCorner;
        public int PipSize;
        public int PipPreferOutside;
        public int GraphicsFilter;
        public int FastForwardSpeed;
        public int PauseUnfocused;
        public int FieldCameraDist;
        public int BattleCameraZoom;
        public int BattleHudSplit;
        public int EncounterRateOpt;
        public int ShowPerfOverlay;
        public fixed int KeyBindings[ControlCount];
        public fixed int PadBindings[ControlCount];

        // 追加字段:必须与 src/ui/src/mm3_ui_api.h 的 Mm3UiSettings 末尾字段顺序/类型完全一致。
        public int RenderScale3D;   // 1=1x(原版 256x192), 2=2x(512x384), 4=4x(1024x768), 6=6x(1536x1152)
        public int CpuBudgetMode;   // 兼容旧 INI 保留字段;宿主默认恒为满速 2.0x,不再由菜单控制
        public int HdBattleBg;      // 0/1: 战斗 3D 高清背景材质包开关
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Mm3DebugTelemetry
    {
        public float Fps;
        public float CpuSpeedPct;
        public float FrameMs;
        public float MaxFrameMs;
        public uint Arm9Pc;
        public uint Arm7Pc;
        public uint DispA;
        public uint DispB;
        public ushort BrightA;
        public ushort BrightB;
        public ushort BldCntA;
        public ushort BldCntB;
        public uint Disp3dCnt;
        public int PolygonCount;
        public int VramNz;
        public int PalNz;
        public int OamNz;
        public ulong FrameCount;
        public int Paused;
        public int GameRunning;
        public int RomReady;
        public int FastForwarding;
        public fixed byte RomLabel[260];

        // 追加字段:必须与 src/ui/src/mm3_ui_api.h 的 Mm3DebugTelemetry 末尾字段顺序/类型完全一致。
        public int WinWidth;
        public int WinHeight;
        public int RenderWidth3D;
        public int RenderHeight3D;
        public int Scale3D;
        public float SubmitMs;
        public int MemMb;

        // WAN 联机状态:顺序与字节数必须与 src/ui/src/mm3_ui_api.h 的 Mm3DebugTelemetry 末尾字段完全一致。
        public int WanActive;          // 0=off, 1=host, 2=guest
        public int WanForceRelay;      // 0/1
        public int WanPeerCount;       // 0..7
        public int WanRttMs;           // -1 or >=0
        public fixed byte WanCode[16];
        public fixed byte WanLink[24];
        public fixed byte WanServer[128];
    }

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_init(
        nint sdlWindow,
        Mm3UiSettings* initialSettings,
        delegate* unmanaged[Cdecl]<int, int, byte*, void> onAction);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_shutdown();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_handle_event(void* sdlEvent);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_update(Mm3DebugTelemetry* telemetry);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_get_settings(Mm3UiSettings* outSettings);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_settings(Mm3UiSettings* settings);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_show_toast(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string type,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string message,
        int durationMs);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_is_menu_open();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_is_game_paused();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_open_prelaunch();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_open_menu_bar();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool mm3_ui_vk_init(
        nint vkInstance, nint vkPhysicalDevice, nint vkDevice, nint vkQueue, uint queueFamily);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mm3_ui_vk_draw(
        nint vkCommandBuffer, nint vkImage, nint vkImageView, uint vkFormat, uint width, uint height, uint currentLayout);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mm3_ui_vk_deinit();

    public sealed class VulkanRenderHooks : IRenderHooks
    {
        public bool Supports(Vk api, PhysicalDevice physicalDevice) => true;

        public void Configure(DeviceConfiguration configuration)
        {
            configuration.TargetUsage |= ImageUsageFlags.ColorAttachmentBit;
        }

        public void Init(RenderDevice device)
        {
            nint instance = device.Api.CurrentInstance?.Handle ?? 0;
            if (!mm3_ui_vk_init(instance, device.PhysicalDevice.Handle, device.Device.Handle, device.Queue.Handle, device.QueueFamily))
            {
                Console.Error.WriteLine("UI: mm3_ui_vk_init failed.");
            }
        }

        public void Draw(CommandBuffer commandBuffer, RenderTarget target)
        {
            mm3_ui_vk_draw(
                commandBuffer.Handle,
                (nint)target.Image.Handle,
                (nint)target.View.Handle,
                (uint)target.Format,
                target.Size.Width,
                target.Size.Height,
                (uint)target.Layout);
        }

        public void Deinit()
        {
            mm3_ui_vk_deinit();
        }
    }
}
