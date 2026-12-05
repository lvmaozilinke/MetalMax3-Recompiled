namespace NTRModern;

/// <summary>Public entry points for command-line diagnostics that need to touch internal state.</summary>
public static class DebugHooks
{
    /// <summary>Queues a word as if <paramref name="self"/> had written it to IPCFIFOSEND.</summary>
    public static void SendIpc(Processor self, uint value) => IPC.DebugSend(self, value);
}
