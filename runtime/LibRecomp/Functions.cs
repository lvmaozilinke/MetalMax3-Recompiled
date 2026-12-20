using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace LibRecomp;

internal sealed class Functions
{
    private readonly Dictionary<uint, RecompFunc> _map = [];
    private readonly List<(int Section, uint Address)> _loadedOverlays = [];
    private readonly List<uint> _overlayExtras = [];

    /// <summary>当前已映射的全部函数入口,升序。用于把「函数中间地址」定位到所属函数。</summary>
    private readonly List<uint> _entries = [];

    /// <summary>
    /// 每个函数入口对应的「可从中间恢复」的目标表(生成器的 <c>Funcs.ResumeTargets</c>)。
    /// 只有这张表里的地址才允许从函数中间进入,避免把任意地址误判成合法续点。
    /// </summary>
    private readonly Dictionary<uint, uint[]> _resumeTargets = [];

    /// <summary>
    /// 待消费的中间续点。按宿主线程隔离:同一个 CPU 的不同 guest 线程跑在不同宿主线程上,
    /// 互不可见。由 <see cref="RunFrom"/> 设置、由生成函数入口的 <c>TakePendingResume</c> 消费。
    /// </summary>
    private readonly ThreadLocal<uint> _pendingResume = new();

    /// <summary>
    /// 驱动模式:函数 epilogue 不再依赖宿主调用栈返回,而是把目标 PC 写回 R14 后直接 return,
    /// 由 <see cref="RunDriver"/> 的循环按 R14 继续。即时存档恢复线程时用它替代宿主栈。
    /// </summary>
    private readonly ThreadLocal<bool> _driverMode = new();

    /// <summary>驱动模式 SP 告警计数(调试用)。</summary>
    private static int s_spWarnings;

    /// <summary>驱动模式下「下一段要进入的 PC」。单独存放,避免覆盖 R14（尾调用/跳转表依赖 R14 作为返回地址）。</summary>
    private readonly ThreadLocal<uint> _driverNextPc = new();

    /// <summary>
    /// 当前宿主线程的 guest 调用深度(只在驱动模式下维护)。生成代码的直接/间接调用会
    /// Push/Pop 它;驱动模式只接管深度为 0 的「最外层激活」的返回与尾调用,嵌套调用保持原语义。
    /// </summary>
    [ThreadStatic]
    private static int s_activeCallDepth;

    private (uint ROMAddress, uint Address, uint Size, (uint Offset, RecompFunc Function)[] Functions)[] _sections = [];
    private int[] _overlaySections = [];
    private uint _unwindTarget;
    private int _activePendingResumes;
    private int _activeDriverModes;

    private const int LookupCacheMask = 511;
    private readonly uint[] _lookupCacheKeys = CreateEmptyLookupCache();
    private readonly RecompFunc?[] _lookupCacheVals = new RecompFunc?[512];

    private static uint[] CreateEmptyLookupCache()
    {
        var keys = new uint[512];
        Array.Fill(keys, uint.MaxValue);
        return keys;
    }

    public bool IsUnwinding { get; private set; }

    /// <summary>当前宿主线程是否处于驱动模式(生成代码的 epilogue 读它)。</summary>
    public bool DriverMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _activeDriverModes != 0 && _driverMode.Value;
    }

    /// <summary>
    /// 读档恢复后为 true:之后由 guest 调度器新建的宿主线程也走驱动模式,
    /// 这样线程切换不再依赖已被丢弃的宿主调用栈。
    /// </summary>
    public bool DriverThreads { get; set; }

    /// <summary>驱动模式的下一段 PC(生成代码的 epilogue 写它,<see cref="RunDriver"/> 读它)。</summary>
    public uint DriverNextPc
    {
        get => _driverNextPc.Value;
        set => _driverNextPc.Value = value;
    }

    /// <summary>当前 guest 调用深度(驱动模式下由生成代码的 Push/PopActiveCall 维护)。</summary>
    public int DriverDepth => s_activeCallDepth;

    /// <summary>生成代码在每次调用前调用;只在驱动模式下累计深度。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushActiveCall(uint address)
    {
        if (_activeDriverModes != 0 && _driverMode.Value)
        {
            s_activeCallDepth++;
        }
    }

    /// <summary>生成代码在每次调用返回后调用。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PopActiveCall()
    {
        if (_activeDriverModes != 0 && _driverMode.Value && s_activeCallDepth > 0)
        {
            s_activeCallDepth--;
        }
    }

    /// <summary>是否有等待消费的中间续点(生成函数入口的分发代码读它)。</summary>
    public bool HasPendingResume
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _activePendingResumes != 0 && _pendingResume.Value != 0;
    }

    /// <summary>生成函数入口的分发代码调用:地址匹配则消费并返回 true,函数随后 goto 到对应标签。</summary>
    public bool TakePendingResume(uint address)
    {
        if ((_pendingResume.Value & ~1u) != (address & ~1u))
        {
            return false;
        }

        _pendingResume.Value = 0;
        return true;
    }

    /// <summary>登记生成器的可恢复目标表(默认可不调用,只影响「从函数中间恢复」)。</summary>
    public void RegisterResumeTargets((uint Address, uint[] Targets)[] targets)
    {
        foreach (var (address, list) in targets)
        {
            _resumeTargets[address & ~1u] = list;
        }
    }

    public void Register(
        (uint ROMAddress, uint Address, uint Size, (uint Offset, RecompFunc Function)[] Functions)[] sections, int[] overlaySections)
    {
        (_sections, _overlaySections) = (sections, overlaySections);
        _map.Clear();
        _loadedOverlays.Clear();
        _overlayExtras.Clear();
        IsUnwinding = false;
        _unwindTarget = 0;
        for (int section = 0; section < sections.Length; section++)
        {
            if (!overlaySections.Contains(section))
            {
                Load(section, sections[section].Address);
            }
        }

        RebuildEntryIndex();
    }

    public void LoadOverlays(uint romAddress, uint ramAddress, uint size)
    {
        foreach (int section in _overlaySections.Where(s => s >= 0))
        {
            var (sectionROMAddress, _, sectionSize, _) = _sections[section];
            if (sectionROMAddress >= romAddress && (ulong)sectionROMAddress + sectionSize <= (ulong)romAddress + size)
            {
                uint address = sectionROMAddress - romAddress + ramAddress;
                UnloadOverlays(address, sectionSize);
                Load(section, address);
                _loadedOverlays.Add((section, address));
            }
        }

        RebuildEntryIndex();
    }

    public void LoadOverlayById(int overlayId)
    {
        if ((uint)overlayId >= (uint)_overlaySections.Length) return;
        int section = _overlaySections[overlayId];
        if (section < 0) return;
        var (_, address, size, _) = _sections[section];
        UnloadOverlays(address, size);
        Load(section, address);
        _loadedOverlays.Add((section, address));
        RebuildEntryIndex();
    }

    public void UnloadOverlays(uint ramAddress, uint size)
    {
        _loadedOverlays.RemoveAll(loaded =>
        {
            var (_, _, loadedSize, functions) = _sections[loaded.Section];
            if ((ulong)ramAddress + size <= loaded.Address || ramAddress >= (ulong)loaded.Address + loadedSize)
            {
                return false;
            }

            foreach (var (offset, _) in functions)
            {
                _map.Remove(loaded.Address + offset);
            }

            return true;
        });

        for (int i = _overlayExtras.Count - 1; i >= 0; i--)
        {
            uint addr = _overlayExtras[i];
            if (addr >= ramAddress && addr < (ulong)ramAddress + size)
            {
                _map.Remove(addr);
                _overlayExtras.RemoveAt(i);
            }
        }

        RebuildEntryIndex();
    }

    public void RegisterOverlayFunc(uint address, RecompFunc function)
    {
        address &= ~1u;
        _map[address] = function;
        _overlayExtras.Add(address);
        RebuildEntryIndex();
    }

    public RecompFunc Lookup(uint address)
    {
        if (TryLookup(address, out var function))
        {
            return function;
        }

        // Observability hook (plan §9.4): lets a front end record the address so the missing recompiled
        // function can be added to the xmap. Null by default, so desktop behaviour is unchanged.
        Game.ReportMissingFunction(address & ~1u, "lookup");
        throw new InvalidOperationException($"No recompiled function at 0x{address & ~1u:X8}.");
    }

    public bool Contains(uint address) => TryLookup(address, out _);

    /// <summary>
    /// 该地址能否作为线程恢复点:函数入口,或登记过的函数中间续点。
    /// 即时存档恢复 guest 线程时,保存的 PC 通常是函数中间,不能再用 <see cref="Contains"/> 判定。
    /// </summary>
    public bool CanRunFrom(uint address) => TryLookup(address, out _) || TryFindMidEntry(address & ~1u, out _);

    public void RunFrom(RecompContext ctx, uint address)
    {
        uint link = ctx.R14;
        uint pc = address & ~1u;
        if (_map.TryGetValue(pc, out var function))
        {
            function(ctx);
        }
        else if (TryFindMidEntry(pc, out function))
        {
            // 从函数中间恢复:置待消费续点,生成函数入口的分发代码会 goto 到真实的基本块标签。
            Interlocked.Increment(ref _activePendingResumes);
            _pendingResume.Value = pc;
            try
            {
                function(ctx);
            }
            finally
            {
                _pendingResume.Value = 0;
                Interlocked.Decrement(ref _activePendingResumes);
            }
        }
        else
        {
            throw new InvalidOperationException(
                $"The game switched to 0x{pc:X8}, which isn't a recompiled function and isn't a registered resume target.");
        }

        while (true)
        {
            ThrowIfUnwinding();
            uint target = link;
            link = ctx.R14;
            IndirectJump(ctx, target);
        }
    }

    /// <summary>
    /// 用「驱动模式」从 <paramref name="pc"/> 开始执行:进入函数(入口或中间续点) → 函数 epilogue
    /// 在驱动模式下直接 return 并把下一段 PC 写回 ctx.R14 → 循环进入下一段。
    /// 这样读档恢复时不需要原来的宿主 C# 调用栈。
    /// </summary>
    public void RunDriver(RecompContext ctx, uint pc)
    {
        bool previous = _driverMode.Value;
        Interlocked.Increment(ref _activeDriverModes);
        _driverMode.Value = true;
        _driverNextPc.Value = 0;
        s_activeCallDepth = 0;
        Console.Error.WriteLine($"[DRIVER] start pc=0x{pc & ~1u:X8}");
        try
        {
            EnterAt(ctx, pc);
            for (int hops = 0; hops < 1_000_000; hops++)
            {
                ThrowIfUnwinding();
                uint target = _driverNextPc.Value & ~1u;
                if (target == 0)
                {
                    Console.Error.WriteLine($"[DRIVER] exit after {hops} hops, pc=0x{pc & ~1u:X8}, sp=0x{ctx.R13:X8}");
                    return;
                }

                _driverNextPc.Value = 0;
                EnterAt(ctx, target);
            }

            throw new InvalidOperationException(
                $"驱动模式在 0x{pc & ~1u:X8} 起的单次运行里连续跳转超过 1000000 次,已中止。");
        }
        finally
        {
            _driverMode.Value = previous;
            _driverNextPc.Value = 0;
            s_activeCallDepth = 0;
            Interlocked.Decrement(ref _activeDriverModes);
        }
    }

    /// <summary>进入函数:函数入口直接调用,函数中间地址用续点分发跳到对应基本块。</summary>
    private void EnterAt(RecompContext ctx, uint pc)
    {
        pc &= ~1u;
        if (_driverMode.Value && ctx.R13 is >= 0x03000000 and < 0x03800000 && s_spWarnings < 40)
        {
            s_spWarnings++;
            Console.Error.WriteLine(
                $"[SPWARN] #{s_spWarnings} thread={Thread.CurrentThread.Name} pc=0x{pc:X8} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8}");
        }

        if (_map.TryGetValue(pc, out RecompFunc? function))
        {
            function(ctx);
            return;
        }

        if (!TryFindMidEntry(pc, out function))
        {
            throw new InvalidOperationException(
                $"驱动模式无法在 0x{pc:X8} 继续:既不是重编译函数入口,也不是登记的续点。");
        }

        Interlocked.Increment(ref _activePendingResumes);
        _pendingResume.Value = pc;
        try
        {
            function(ctx);
        }
        finally
        {
            _pendingResume.Value = 0;
            Interlocked.Decrement(ref _activePendingResumes);
        }
    }

    /// <summary>
    /// 把一个「函数中间地址」解析成所属函数,且要求它出现在生成器的 <c>ResumeTargets</c> 里。
    /// 只认登记过的续点,避免把任意地址当成合法入口。
    /// </summary>
    private bool TryFindMidEntry(uint pc, [MaybeNullWhen(false)] out RecompFunc function)
    {
        function = null;
        int index = FindEntryAtOrBefore(pc);
        if (index < 0)
        {
            return false;
        }

        uint entry = _entries[index];
        if (!_resumeTargets.TryGetValue(entry, out uint[]? targets) || Array.BinarySearch(targets, pc) < 0)
        {
            return false;
        }

        return _map.TryGetValue(entry, out function);
    }

    /// <summary>在已排序的函数入口表里找最后一个 &lt;= <paramref name="pc"/> 的入口。</summary>
    private int FindEntryAtOrBefore(uint pc)
    {
        int low = 0;
        int high = _entries.Count - 1;
        int found = -1;
        while (low <= high)
        {
            int mid = (low + high) >> 1;
            if (_entries[mid] <= pc)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return found;
    }

    /// <summary>函数映射变化后重建入口索引(只在注册/覆盖层加载/卸载这些冷路径调用)。</summary>
    private void RebuildEntryIndex()
    {
        _entries.Clear();
        _entries.AddRange(_map.Keys);
        _entries.Sort();
        Array.Fill(_lookupCacheKeys, uint.MaxValue);
        Array.Clear(_lookupCacheVals);
    }

    public void IndirectJump(RecompContext ctx, uint target)
    {
        if (TryLookup(target, out var function))
        {
            function(ctx);
        }
        else
        {
            (IsUnwinding, _unwindTarget) = (true, target & ~1u);
        }
    }

    public void TailJump(RecompContext ctx, uint link, uint returnAddress)
    {
        while (!IsUnwinding && (link & ~1u) != returnAddress)
        {
            uint target = link;
            link = ctx.R14;
            IndirectJump(ctx, target);
        }
    }

    public bool TryResumeAt(uint address)
    {
        if (_unwindTarget != address)
        {
            return false;
        }

        IsUnwinding = false;
        return true;
    }

    public void ThrowIfUnwinding()
    {
        if (IsUnwinding)
        {
            Game.ReportMissingFunction(_unwindTarget, "jump");
            throw new InvalidOperationException($"The game jumped to 0x{_unwindTarget:X8}, which is not a recompiled function or anywhere a call returns to.");
        }
    }

    public static Exception SwitchError(string function, uint address, uint target)
    {
        return new InvalidOperationException(
            $"The jump table dispatch at 0x{address:X8} in {function} went to 0x{target:X8}, which is not one of its cases.");
    }

    public static Exception JumpError(string function, uint address, uint target)
    {
        return new InvalidOperationException(
            $"The jump at 0x{address:X8} in {function} went to 0x{target:X8}, which the recompiled code can't follow.");
    }

    private void Load(int section, uint address)
    {
        foreach (var (offset, function) in _sections[section].Functions)
        {
            _map[address + offset] = function;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryLookup(uint address, [MaybeNullWhen(false)] out RecompFunc function)
    {
        uint key = address & ~1u;
        int slot = (int)((key >> 1) & LookupCacheMask);
        if (_lookupCacheKeys[slot] == key && _lookupCacheVals[slot] is { } cached)
        {
            function = cached;
            return true;
        }

        if (_map.TryGetValue(key, out function))
        {
            _lookupCacheKeys[slot] = key;
            _lookupCacheVals[slot] = function;
            return true;
        }

        return false;
    }
}
