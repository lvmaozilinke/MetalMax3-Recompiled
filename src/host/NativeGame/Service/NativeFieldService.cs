using LibRecomp;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.NativeGame.Service;

// 合并中文版。仅场景初始化可提前运行，排队操作仍等自由行动分支。
internal static class NativeFieldService
{
    internal static Action<RecompContext>? OnEnterField;
    private static Func<long>? clock;
    private static Func<bool>? busy;
    private static long lastFree = -10;
    private static long inputFrame = -10;
    [ThreadStatic] private static bool dispatching;
    internal static bool InFieldCallback => dispatching && NativeGameActions.Ready;
    private static Action<RecompContext>? pending;
    /// <summary>仅排队一次，读档时丢弃。返回是否入队，业务结果应在回调中读取。</summary>
    internal static bool TrySchedule(Action<RecompContext> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return clock != null && Interlocked.CompareExchange(ref pending,action,null) == null;
    }

    internal static void Reset()
    {
        NativeNpcService.ForgetInstances();
        Invalidate();
        Interlocked.Exchange(ref pending,null);
    }
    /// <summary>宿主轮询允许相差一帧，地图输入分支、战斗、对话和未决操作共同决定能否保存。</summary>
    internal static bool CanSave => clock == null ||
        (clock() - Interlocked.Read(ref lastFree) is >= 0 and <= 1 && busy?.Invoke() == false && Volatile.Read(ref pending) == null);

    internal static void Invalidate() => Interlocked.Exchange(ref lastFree,-10);

    internal static void Install(Func<long> frame, Func<bool> blocked)
    {
        Reset();
        inputFrame = -10;
        if (clock != null) return;
        busy = blocked;
        clock = frame;
        NativeNpcService.WatchRemoval();

        // 020633DC 在 02063BB6 调用地面与入口初始化，随后才刷新画面。这里不消费 F8 操作。
        var place=F.Patches.FUN_02060A7C;
        F.Patches.FUN_02060A7C=c=>
        {
            uint caller=c.R14;
            place(c);
            if(caller!=0x02063BBB || OnEnterField==null || !NativeGameActions.Ready || blocked())return;
            bool previous=dispatching,transition=NativeMapService.TransitionRequested;
            try
            {
                dispatching=true;
                NativeMapService.TransitionRequested=false;
                OnEnterField(c);
            }
            finally {dispatching=previous; NativeMapService.TransitionRequested=transition;}
        };
        var input = F.Patches.FUN_020245D0;
        F.Patches.FUN_020245D0 = c =>
        {
            bool field = c.R14 == 0x0206775D;
            if (field) Invalidate();
            input(c);
            if (field) inputFrame = c.R0 == 0 && NativeGameActions.Ready ? frame() : -10;
        };
        var finish = F.Patches.FUN_020646F4;
        F.Patches.FUN_020646F4 = c =>
        {
            bool field = c.R14 == 0x020678EB;
            finish(c);
            if (!field || inputFrame != frame() || !NativeGameActions.Ready || blocked()) return;
            inputFrame = -10;
            NativeMapService.TransitionRequested = false;
            if (!dispatching && OnEnterField is {} enter)
            {
                long before=frame();
                dispatching=true;
                try { enter(c); } finally { dispatching=false; }
                if(!NativeGameActions.Ready || frame()!=before || NativeMapService.TransitionRequested)return;
            }
            if (!dispatching && Interlocked.Exchange(ref pending,null) is { } run)
            {
                dispatching = true;
                long start = frame();
                try { run(c); } finally { dispatching = false; }
                if (!NativeGameActions.Ready || frame() != start || NativeMapService.TransitionRequested) return;
            }
            Interlocked.Exchange(ref lastFree,frame());
        };
    }
}