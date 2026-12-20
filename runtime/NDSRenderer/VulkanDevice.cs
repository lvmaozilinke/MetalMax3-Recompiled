using Silk.NET.Core.Contexts;
using Silk.NET.Core.Native;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;

namespace NDSRenderer;

internal sealed unsafe class VulkanDevice : IDisposable
{
    private const string PortabilityEnumeration = "VK_KHR_portability_enumeration";
    private const string PortabilitySubset = "VK_KHR_portability_subset";

    public VulkanDevice(IReadOnlyList<string> instanceExtensions, Func<nint, ulong>? createSurface, IRenderHooks? hooks,
        INativeContext? nativeContext = null)
    {
        // On Android the Vulkan loader is libvulkan.so and Silk.NET's default per-desktop-OS probing does not
        // find it, so the host may supply its own INativeContext (see docs/ANDROID_PORT_PLAN.md §7.1).
        // Desktop keeps calling Vk.GetApi() exactly as before.
        Api = nativeContext is null ? Vk.GetApi() : new Vk(nativeContext);
        Instance = CreateInstance(instanceExtensions);
        if (createSurface is not null)
        {
            Surface = new SurfaceKHR(createSurface(Instance.Handle));
            SurfaceApi = InstanceExtension<KhrSurface>();
        }

        PhysicalDevice = ChoosePhysicalDevice(hooks, out uint queueFamily);
        QueueFamily = queueFamily;
        DeviceConfiguration? configuration = null;
        if (hooks is not null)
        {
            configuration = new DeviceConfiguration();
            hooks.Configure(configuration);
        }

        TargetUsage = configuration?.TargetUsage ?? 0;
        Device = CreateDevice(configuration);
        Api.GetDeviceQueue(Device, QueueFamily, 0, out var queue);
        Queue = queue;
        if (createSurface is not null)
        {
            SwapchainApi = DeviceExtension<KhrSwapchain>();
        }
    }

    public Vk Api { get; }

    public Instance Instance { get; }

    public PhysicalDevice PhysicalDevice { get; }

    public Device Device { get; }

    public Queue Queue { get; }

    public uint QueueFamily { get; }

    public SurfaceKHR Surface { get; }

    public KhrSurface? SurfaceApi { get; }

    public KhrSwapchain? SwapchainApi { get; }

    public ImageUsageFlags TargetUsage { get; }

    public static void Check(Result result, string call)
    {
        if (result != Result.Success)
        {
            throw new InvalidOperationException($"{call} failed with {result}.");
        }
    }

    public uint FindMemoryType(uint typeBits, MemoryPropertyFlags properties)
    {
        Api.GetPhysicalDeviceMemoryProperties(PhysicalDevice, out var memory);
        for (uint i = 0; i < memory.MemoryTypeCount; i++)
        {
            if ((typeBits & (1u << (int)i)) != 0 && (memory.MemoryTypes[(int)i].PropertyFlags & properties) == properties)
            {
                return i;
            }
        }

        throw new InvalidOperationException($"The GPU has no memory that is {properties}.");
    }

    public void Dispose()
    {
        Api.DestroyDevice(Device, null);
        SurfaceApi?.DestroySurface(Instance, Surface, null);
        Api.DestroyInstance(Instance, null);
        Api.Dispose();
    }

    private Instance CreateInstance(IReadOnlyList<string> requiredExtensions)
    {
        bool enumeratesPortability = InstanceExtensions().Contains(PortabilityEnumeration);
        string[] extensions = enumeratesPortability ? [.. requiredExtensions, PortabilityEnumeration] : [.. requiredExtensions];

        // Ask for Vulkan 1.2 only when the loader/driver offers it. Android 9 devices and some older drivers are
        // limited to Vulkan 1.1, and requesting 1.2 there makes vkCreateInstance fail with
        // VK_ERROR_INCOMPATIBLE_DRIVER instead of running (see docs/ANDROID_PORT_PLAN.md §7.3).
        uint driverVersion = Vk.Version10;
        if (Api.EnumerateInstanceVersion(&driverVersion) != Result.Success || driverVersion == 0)
        {
            driverVersion = Vk.Version10;
        }

        SupportsVulkan12 = driverVersion >= Vk.Version12;
        uint requestedVersion = SupportsVulkan12 ? Vk.Version12 : driverVersion;

        nint names = SilkMarshal.StringArrayToPtr(extensions);
        try
        {
            var application = new ApplicationInfo { SType = StructureType.ApplicationInfo, ApiVersion = requestedVersion };
            var info = new InstanceCreateInfo
            {
                SType = StructureType.InstanceCreateInfo,
                PApplicationInfo = &application,
                EnabledExtensionCount = (uint)extensions.Length,
                PpEnabledExtensionNames = (byte**)names,
                Flags = enumeratesPortability ? InstanceCreateFlags.EnumeratePortabilityBitKhr : 0,
            };

            Check(Api.CreateInstance(in info, null, out var instance), "vkCreateInstance");
            return instance;
        }
        finally
        {
            SilkMarshal.Free(names);
        }
    }

    /// <summary>
    /// True when the instance was created with Vulkan 1.2 (or newer). Vulkan 1.2 feature structures may only be
    /// chained into <c>VkDeviceCreateInfo</c> when this is true.
    /// </summary>
    public bool SupportsVulkan12 { get; private set; }

    /// <summary>
    /// True when the chosen GPU exposes <c>VkPhysicalDeviceFeatures::shaderInt64</c>. When false, the renderer uses
    /// the <c>Rasterize_NoInt64</c> shader variant, which emulates the 64-bit interpolation maths with 32-bit limb
    /// arithmetic (see docs/ANDROID_PORT_PLAN.md §7.2).
    /// </summary>
    public bool SupportsShaderInt64 { get; private set; }

    private PhysicalDevice ChoosePhysicalDevice(IRenderHooks? hooks, out uint queueFamily)
    {
        uint count = 0;
        Check(Api.EnumeratePhysicalDevices(Instance, &count, null), "vkEnumeratePhysicalDevices");
        var devices = new PhysicalDevice[count];
        fixed (PhysicalDevice* pointer = devices)
        {
            Check(Api.EnumeratePhysicalDevices(Instance, &count, pointer), "vkEnumeratePhysicalDevices");
        }

        var chosen = devices
            .Select(device => (Device: device, QueueFamily: FindQueueFamily(device),
                IsDiscrete: IsDiscrete(device), HasInt64: SupportsInt64(device)))
            .Where(candidate => candidate.QueueFamily >= 0 && (hooks is null || hooks.Supports(Api, candidate.Device)))
            // Prefer a GPU that has native 64-bit shader integers, then a discrete one. A GPU without it is still
            // usable through the emulated shader variant, so it is no longer a hard requirement.
            .OrderByDescending(candidate => candidate.HasInt64)
            .ThenByDescending(candidate => candidate.IsDiscrete)
            .FirstOrDefault();

        SupportsShaderInt64 = chosen.HasInt64;

        if (chosen.Device.Handle == 0)
        {
            string supported = hooks is null ? "" : "the render hooks support ";
            string window = Surface.Handle == 0 ? "" : " and show it in the window";
            throw new InvalidOperationException(
                $"No GPU {supported}can run the Vulkan compute and graphics work{window}. " +
                "A device with a graphics+compute queue family that can present to this surface is required.");
        }

        queueFamily = (uint)chosen.QueueFamily;
        return chosen.Device;
    }

    private bool SupportsInt64(PhysicalDevice device)
    {
        Api.GetPhysicalDeviceFeatures(device, out var features);
        return features.ShaderInt64;
    }

    private bool IsDiscrete(PhysicalDevice device)
    {
        Api.GetPhysicalDeviceProperties(device, out var properties);
        return properties.DeviceType == PhysicalDeviceType.DiscreteGpu;
    }

    private int FindQueueFamily(PhysicalDevice device)
    {
        uint count = 0;
        Api.GetPhysicalDeviceQueueFamilyProperties(device, &count, null);
        var families = new QueueFamilyProperties[count];
        fixed (QueueFamilyProperties* pointer = families)
        {
            Api.GetPhysicalDeviceQueueFamilyProperties(device, &count, pointer);
        }

        var needed = QueueFlags.GraphicsBit | QueueFlags.ComputeBit;
        for (int i = 0; i < families.Length; i++)
        {
            if ((families[i].QueueFlags & needed) == needed && CanPresent(device, (uint)i))
            {
                return i;
            }
        }

        return -1;
    }

    private bool CanPresent(PhysicalDevice device, uint queueFamily)
    {
        if (SurfaceApi is null)
        {
            return true;
        }

        Check(SurfaceApi.GetPhysicalDeviceSurfaceSupport(device, queueFamily, Surface, out var supported), "vkGetPhysicalDeviceSurfaceSupportKHR");
        return supported;
    }

    private Device CreateDevice(DeviceConfiguration? configuration)
    {
        var extensions = new List<string>(configuration?.Extensions ?? []);
        if (Surface.Handle != 0)
        {
            extensions.Add(KhrSwapchain.ExtensionName);
        }

        if (DeviceExtensions().Contains(PortabilitySubset))
        {
            extensions.Add(PortabilitySubset);
        }

        float priority = 1;
        var queue = new DeviceQueueCreateInfo
        {
            SType = StructureType.DeviceQueueCreateInfo,
            QueueFamilyIndex = QueueFamily,
            QueueCount = 1,
            PQueuePriorities = &priority,
        };

        var features = (configuration?.Features ?? default) with { ShaderInt64 = SupportsShaderInt64 };
        var vulkan12 = (configuration?.Vulkan12Features ?? default) with { SType = StructureType.PhysicalDeviceVulkan12Features, PNext = null };
        var dynamicRendering = (configuration?.DynamicRenderingFeatures ?? default) with { SType = StructureType.PhysicalDeviceDynamicRenderingFeatures, PNext = null };
        if (dynamicRendering.DynamicRendering)
        {
            vulkan12.PNext = &dynamicRendering;
        }

        extensions = [.. extensions.Distinct()];
        nint names = SilkMarshal.StringArrayToPtr(extensions);
        try
        {
            // A VkPhysicalDeviceVulkan12Features structure is only legal when the instance is 1.2+.
            bool chainVulkan12 = configuration is not null && SupportsVulkan12;
            var info = new DeviceCreateInfo
            {
                SType = StructureType.DeviceCreateInfo,
                PNext = chainVulkan12 ? &vulkan12 : null,
                QueueCreateInfoCount = 1,
                PQueueCreateInfos = &queue,
                EnabledExtensionCount = (uint)extensions.Count,
                PpEnabledExtensionNames = (byte**)names,
                PEnabledFeatures = &features,
            };

            Check(Api.CreateDevice(PhysicalDevice, in info, null, out var device), "vkCreateDevice");
            return device;
        }
        finally
        {
            SilkMarshal.Free(names);
        }
    }

    private HashSet<string> InstanceExtensions()
    {
        uint count = 0;
        Check(Api.EnumerateInstanceExtensionProperties((byte*)null, &count, null), "vkEnumerateInstanceExtensionProperties");
        var properties = new ExtensionProperties[count];
        fixed (ExtensionProperties* pointer = properties)
        {
            Check(Api.EnumerateInstanceExtensionProperties((byte*)null, &count, pointer), "vkEnumerateInstanceExtensionProperties");
        }

        return [.. properties.Select(Name)];
    }

    private HashSet<string> DeviceExtensions()
    {
        uint count = 0;
        Check(Api.EnumerateDeviceExtensionProperties(PhysicalDevice, (byte*)null, &count, null), "vkEnumerateDeviceExtensionProperties");
        var properties = new ExtensionProperties[count];
        fixed (ExtensionProperties* pointer = properties)
        {
            Check(Api.EnumerateDeviceExtensionProperties(PhysicalDevice, (byte*)null, &count, pointer), "vkEnumerateDeviceExtensionProperties");
        }

        return [.. properties.Select(Name)];
    }

    private static string Name(ExtensionProperties properties) => SilkMarshal.PtrToString((nint)properties.ExtensionName)!;

    private T InstanceExtension<T>()
        where T : NativeExtension<Vk>
    {
        return Api.TryGetInstanceExtension<T>(Instance, out var extension)
            ? extension
            : throw new InvalidOperationException($"Could not load {typeof(T).Name}.");
    }

    private T DeviceExtension<T>()
        where T : NativeExtension<Vk>
    {
        return Api.TryGetDeviceExtension<T>(Instance, Device, out var extension)
            ? extension
            : throw new InvalidOperationException($"Could not load {typeof(T).Name}.");
    }
}
