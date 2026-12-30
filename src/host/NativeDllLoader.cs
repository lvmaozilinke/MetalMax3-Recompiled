using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MetalMax3;

/// <summary>
/// 在任何 P/Invoke 触发前，将 <c>lib\</c> 加入原生 DLL 搜索路径并注册解析器，
/// 使发布目录根目录仅保留 <c>mm3.exe</c> 和子文件夹。
/// </summary>
internal static class NativeDllLoader
{
    private const uint LoadLibrarySearchDefaultDirs = 0x00001000;
    private static readonly string LibDir = Path.Combine(AppContext.BaseDirectory, "lib");

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint AddDllDirectory(string newDirectory);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectoryW(string lpPathName);

    [ModuleInitializer]
    internal static void Initialize()
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(LibDir))
            return;

        try
        {
            SetDefaultDllDirectories(LoadLibrarySearchDefaultDirs);
            AddDllDirectory(LibDir);
            SetDllDirectoryW(LibDir);
        }
        catch
        {
            // 回退到 PATH 与 SetDllImportResolver
        }

        string currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        if (!currentPath.Contains(LibDir, StringComparison.OrdinalIgnoreCase))
        {
            Environment.SetEnvironmentVariable("PATH", $"{LibDir};{currentPath}");
        }

        NativeLibrary.SetDllImportResolver(typeof(NativeDllLoader).Assembly, ResolveFromLib);
    }

    private static nint ResolveFromLib(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (Path.IsPathRooted(libraryName))
            return 0;

        string candidate = libraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(LibDir, libraryName)
            : Path.Combine(LibDir, libraryName + ".dll");

        if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out nint handle))
            return handle;

        return 0;
    }
}
