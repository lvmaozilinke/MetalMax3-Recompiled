using System.Runtime.InteropServices;

namespace MetalMax3;

/// <summary>
/// Windows native unhandled-exception filter that writes a lightweight <c>MiniDumpNormal</c> file
/// when a native crash occurs inside <c>mm3_ui.dll</c>, <c>SDL3.dll</c>, <c>dswan.dll</c>, or a GPU driver.
/// </summary>
internal static class WindowsCrashDump
{
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint CreateAlways = 2;
    private const uint FileAttributeNormal = 0x00000080;
    private const int ExceptionContinueSearch = 0;
    private const uint MiniDumpNormal = 0x00000000;

    private static readonly nint InvalidHandleValue = new(-1);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int UnhandledExceptionFilterDelegate(nint exceptionPointers);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MinidumpExceptionInformation
    {
        public uint ThreadId;
        public nint ExceptionPointers;
        [MarshalAs(UnmanagedType.Bool)]
        public bool ClientPointers;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint SetUnhandledExceptionFilter(UnhandledExceptionFilterDelegate filter);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MiniDumpWriteDump(
        nint hProcess,
        uint processId,
        nint hFile,
        uint dumpType,
        ref MinidumpExceptionInformation exceptionParam,
        nint userStreamParam,
        nint callbackParam);

    // Keep delegate alive for the entire process lifetime so GC never collects the native callback.
    private static readonly UnhandledExceptionFilterDelegate s_filterDelegate = OnUnhandledExceptionFilter;
    private static string? s_dumpPath;
    private static int s_dumpWritten;

    /// <summary>
    /// Installs the process-wide Windows unhandled exception filter targeting <paramref name="dumpFilePath"/>.
    /// </summary>
    public static void Install(string dumpFilePath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(dumpFilePath))
        {
            return;
        }

        try
        {
            string? dir = Path.GetDirectoryName(dumpFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            s_dumpPath = dumpFilePath;
            SetUnhandledExceptionFilter(s_filterDelegate);
        }
        catch
        {
            // Never let crash-dump installation block game startup.
        }
    }

    private static int OnUnhandledExceptionFilter(nint exceptionPointers)
    {
        if (Interlocked.Exchange(ref s_dumpWritten, 1) != 0)
        {
            return ExceptionContinueSearch;
        }

        string? path = s_dumpPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return ExceptionContinueSearch;
        }

        nint hFile = InvalidHandleValue;
        try
        {
            hFile = CreateFileW(
                path,
                GenericWrite,
                FileShareRead,
                0,
                CreateAlways,
                FileAttributeNormal,
                0);
            if (hFile == InvalidHandleValue || hFile == 0)
            {
                return ExceptionContinueSearch;
            }

            var info = new MinidumpExceptionInformation
            {
                ThreadId = GetCurrentThreadId(),
                ExceptionPointers = exceptionPointers,
                ClientPointers = false,
            };

            MiniDumpWriteDump(
                GetCurrentProcess(),
                GetCurrentProcessId(),
                hFile,
                MiniDumpNormal,
                ref info,
                0,
                0);
        }
        catch
        {
            // Crash filter must never throw.
        }
        finally
        {
            if (hFile != InvalidHandleValue && hFile != 0)
            {
                try
                {
                    CloseHandle(hFile);
                }
                catch
                {
                    // Ignore close errors during termination.
                }
            }
        }

        return ExceptionContinueSearch;
    }
}
