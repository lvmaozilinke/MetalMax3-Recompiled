using System.Reflection;

namespace MetalMax3.Ui;

/// <summary>模块安装上下文（启动时由宿主提供；Settings 供各功能读取自己的设置项）。</summary>
internal readonly record struct UiModuleContext(string? RomHash, bool Debug, HostSettings Settings);

/// <summary>
/// 游戏 UI/功能模块入口。新功能新建一个文件夹，写一个实现该接口并标 <see cref="UiModuleAttribute"/>
/// 的类即可，启动时由 <see cref="UiModuleRegistry"/> 自动扫描安装，不需要改 Program.cs / 宿主。
/// </summary>
internal interface IUiModule
{
    void Install(UiModuleContext context);
}

/// <summary>标记可被自动发现的 UI/功能模块（类似 Java 的 @RestController / @Component 扫描）。</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
internal sealed class UiModuleAttribute : Attribute
{
}

/// <summary>反射扫描当前程序集内所有 [UiModule] 模块并调用 Install（无需依赖注入容器）。</summary>
internal static class UiModuleRegistry
{
    private static bool s_installed;

    internal static void InstallAll(UiModuleContext context)
    {
        if (s_installed) return;
        s_installed = true;
        foreach (Type type in typeof(UiModuleRegistry).Assembly.GetTypes())
        {
            if (type.IsAbstract || type.IsInterface || type.GetCustomAttribute<UiModuleAttribute>() is null)
                continue;
            if (!typeof(IUiModule).IsAssignableFrom(type)) continue;
            if (Activator.CreateInstance(type) is not IUiModule module)
            {
                Console.Error.WriteLine($"[UI-MODULE] 无法创建模块 {type.FullName}（需要无参构造函数）");
                continue;
            }
            try
            {
                module.Install(context);
            }
            catch (Exception ex)
            {
                // 单个功能模块安装失败不影响游戏与其他模块。
                Console.Error.WriteLine($"[UI-MODULE] 模块 {type.Name} 安装失败: {ex}");
            }
        }
    }
}
