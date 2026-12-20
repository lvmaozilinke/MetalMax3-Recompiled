using System.Runtime.InteropServices;
using Android.Views;
using Silk.NET.Core.Contexts;
using Silk.NET.Vulkan;
using VkResult = Silk.NET.Vulkan.Result;

namespace MetalMax3.Android;

/// <summary>
/// Vulkan bootstrap for Android (plan §7.1).
/// <para>
/// Two problems are solved here:
/// </para>
/// <list type="number">
/// <item>
/// Silk.NET probes <c>libvulkan.so.1</c>/<c>vulkan-1.dll</c> by desktop OS, so on Android it never finds the loader.
/// We hand it an <see cref="INativeContext"/> backed by <c>NativeLibrary.Load("libvulkan.so")</c>.
/// </item>
/// <item>
/// Silk.NET has no <c>VK_KHR_android_surface</c> binding, so <c>vkCreateAndroidSurfaceKHR</c> is resolved through
/// <c>vkGetInstanceProcAddr</c> against the instance the renderer created.
/// </item>
/// </list>
/// </summary>
internal static unsafe class AndroidVulkan
{
    // VK_STRUCTURE_TYPE_ANDROID_SURFACE_CREATE_INFO_KHR
    private const uint AndroidSurfaceCreateInfoKhr = 1_000_008_000u;

    private const string LibAndroid = "libandroid.so";

    [DllImport(LibAndroid, EntryPoint = "ANativeWindow_fromSurface")]
    private static extern nint ANativeWindow_fromSurface(nint jniEnv, nint surface);

    [DllImport(LibAndroid, EntryPoint = "ANativeWindow_release")]
    private static extern void ANativeWindow_release(nint window);

    [StructLayout(LayoutKind.Sequential)]
    private struct VkAndroidSurfaceCreateInfoKHR
    {
        public uint SType;
        public nint PNext;
        public uint Flags;
        public nint Window;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CreateAndroidSurfaceFn(Instance instance, VkAndroidSurfaceCreateInfoKHR* info,
        nint allocator, SurfaceKHR* surface);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint GetInstanceProcAddrFn(nint instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    /// <summary>Vulkan loader context to hand to <c>FrameRenderer</c> on Android.</summary>
    public static INativeContext NativeContext => VulkanContext.Value;

    /// <summary>Turns an Android <see cref="Surface"/> into an <c>ANativeWindow*</c>.</summary>
    public static nint NativeWindowFromSurface(Surface surface)
    {
        nint env = Java.Interop.JniEnvironment.EnvironmentPointer;
        return ANativeWindow_fromSurface(env, surface.Handle);
    }

    /// <summary>
    /// Creates the <c>VkSurfaceKHR</c> the renderer should draw into. Passed to
    /// <c>FrameRenderer</c> as its <c>createSurface</c> callback, which receives the <c>VkInstance</c>.
    /// </summary>
    public static Func<nint, ulong> CreateSurfaceFactory(nint nativeWindow, Action<int, int>? onSurfaceSize)
    {
        // Resolve vkCreateAndroidSurfaceKHR through the loader's vkGetInstanceProcAddr. Silk.NET has no
        // VK_KHR_android_surface binding (verified against Silk.NET.Vulkan 2.23.0), and this avoids building a
        // second Vk dispatch table just for one entry point.
        var context = VulkanContext.Value;
        nint getProcAddr = context.GetProcAddress("vkGetInstanceProcAddr");
        if (getProcAddr == 0)
        {
            throw new InvalidOperationException("libvulkan.so does not export vkGetInstanceProcAddr.");
        }

        var resolve = Marshal.GetDelegateForFunctionPointer<GetInstanceProcAddrFn>(getProcAddr);

        return instanceHandle =>
        {
            nint proc = resolve(instanceHandle, "vkCreateAndroidSurfaceKHR");
            if (proc == 0)
            {
                throw new InvalidOperationException(
                    "vkCreateAndroidSurfaceKHR is unavailable; the device does not expose VK_KHR_android_surface.");
            }

            var create = Marshal.GetDelegateForFunctionPointer<CreateAndroidSurfaceFn>(proc);
            var info = new VkAndroidSurfaceCreateInfoKHR
            {
                SType = AndroidSurfaceCreateInfoKhr,
                PNext = 0,
                Flags = 0,
                Window = nativeWindow,
            };

            SurfaceKHR surface = default;
            // The unmanaged entry point returns the raw VkResult int.
            VkResult result = (VkResult)create(new Instance(instanceHandle), &info, 0, &surface);
            if (result != VkResult.Success)
            {
                throw new InvalidOperationException($"vkCreateAndroidSurfaceKHR failed with {result}.");
            }

            onSurfaceSize?.Invoke(QueryWidth(nativeWindow), QueryHeight(nativeWindow));
            return surface.Handle;
        };
    }

    [DllImport(LibAndroid, EntryPoint = "ANativeWindow_getWidth")]
    private static extern int ANativeWindow_getWidth(nint window);

    [DllImport(LibAndroid, EntryPoint = "ANativeWindow_getHeight")]
    private static extern int ANativeWindow_getHeight(nint window);

    public static int QueryWidth(nint nativeWindow) => nativeWindow == 0 ? 0 : ANativeWindow_getWidth(nativeWindow);

    public static int QueryHeight(nint nativeWindow) => nativeWindow == 0 ? 0 : ANativeWindow_getHeight(nativeWindow);

    public static void ReleaseNativeWindow(nint nativeWindow)
    {
        if (nativeWindow != 0)
        {
            ANativeWindow_release(nativeWindow);
        }
    }

    private static readonly Lazy<AndroidNativeContext> VulkanContext = new(() => new AndroidNativeContext());

    /// <summary>Instance extensions the renderer must enable in order to present into an <c>ANativeWindow</c>.</summary>
    public static readonly string[] InstanceExtensions =
    [
        "VK_KHR_surface",
        "VK_KHR_android_surface",
    ];

    /// <summary>Silk.NET <see cref="INativeContext"/> over the system Vulkan loader.</summary>
    private sealed class AndroidNativeContext : INativeContext
    {
        private readonly nint _library;
        private readonly nint _getInstanceProcAddr;

        public AndroidNativeContext()
        {
            _library = NativeLibrary.Load("libvulkan.so");
            _getInstanceProcAddr = NativeLibrary.GetExport(_library, "vkGetInstanceProcAddr");
        }

        public nint GetProcAddress(string proc, int? slot = null)
        {
            // The Android Vulkan loader exports a trampoline for every core and WSI entry point.
            if (NativeLibrary.TryGetExport(_library, proc, out nint address))
            {
                return address;
            }

            return 0;
        }

        public bool TryGetProcAddress(string proc, out nint addr, int? slot = null)
        {
            addr = GetProcAddress(proc, slot);
            return addr != 0;
        }

        public void Dispose()
        {
            // Never unload libvulkan.so: the loader keeps process-global state.
            _ = _getInstanceProcAddr;
        }
    }
}
