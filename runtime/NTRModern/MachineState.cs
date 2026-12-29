using System.Reflection;
using System.Text;

namespace NTRModern;

/// <summary>
/// 即时存档的「机器状态」快照:主存、显存、调色板/OAM、TCM、WRAM、电池存档 RAM、
/// 视频扫描线、双核调度器周期与事件时间、2D 引擎寄存器。
/// <para>
/// 只负责「数据和硬件寄存器」;guest 线程的恢复点由 <c>LibRecomp</c> 的存档层负责。
/// 快照分成带 key 的块,读档端按 key 应用,便于后续加字段和做版本兼容。
/// </para>
/// </summary>
public static class MachineState
{
    private const uint Magic = 0x4D4D3353; // "MM3S"
    private const int Version = 2;

    private static readonly Dictionary<(string Type, string Field), FieldInfo> s_staticFields = [];
    private static readonly Dictionary<(string Type, string Field), FieldInfo> s_instanceFields = [];

    /// <summary>抓取当前机器状态。必须在一帧边界或线程切换点调用,否则可能抓到半更新状态。</summary>
    public static byte[] Capture()
    {
        PrimeReflectedTypes();
        var chunks = new List<(string Key, byte[] Payload)>();
        AddArray(chunks, "mainMemory", "NTRModern.MainMemory", "Data");
        BattleTransformHooks.RestoreSnapshotLoadout?.Invoke(chunks[0].Payload);
        if (BattleTransformHooks.CaptureBonusCommand?.Invoke() is uint bonusIndex)
            chunks.Add(("battle.bonusCommand", BitConverter.GetBytes(bonusIndex)));
        if (ARM9.EnemyHealth.Capture() is { } health)
            chunks.Add(("battle.enemyHp.v1", health));
        AddArray(chunks, "vram.data", "NTRModern.VRAM", "Data");
        AddArray(chunks, "vram.control", "NTRModern.VRAM", "Control");
        AddArray(chunks, "palettes", "NTRModern.ARM9.Memory", "Palettes");
        AddArray(chunks, "oam", "NTRModern.ARM9.Memory", "OAM");
        AddArray(chunks, "extendedRam", "NTRModern.ARM9.Memory", "ExtendedRAM");
        AddArray(chunks, "itcm", "NTRModern.ARM9.CP15", "ITCM");
        AddArray(chunks, "dtcm", "NTRModern.ARM9.CP15", "DTCM");
        AddArray(chunks, "arm7Wram", "NTRModern.ARM7.Memory", "WRAM");
        AddArray(chunks, "sharedWram", "NTRModern.SharedWRAM", "Data");
        AddArray(chunks, "saveMemory", "NTRModern.SaveMemory", "_data");

        AddPrimitive(chunks, "video.line", "NTRModern.Video", "_line");
        AddPrimitive(chunks, "video.startedAt", "NTRModern.Video", "_startedAt");
        AddArray(chunks, "video.settings", "NTRModern.Video", "Settings");
        AddArray(chunks, "video.hblank", "NTRModern.Video", "IsInHBlank");

        AddPrimitive(chunks, "arm9.cycles", "NTRModern.ARM9.Scheduler", "Cycles");
        AddPrimitive(chunks, "arm9.nextEvent", "NTRModern.ARM9.Scheduler", "NextEvent");
        AddPrimitive(chunks, "arm7.cycles", "NTRModern.ARM7.Scheduler", "Cycles");
        AddPrimitive(chunks, "arm7.nextEvent", "NTRModern.ARM7.Scheduler", "NextEvent");

        AddEngine2D(chunks, "engine2d.a", "NTRModern.Engine2D", "A");
        AddEngine2D(chunks, "engine2d.b", "NTRModern.Engine2D", "B");
        AddEventTimes(chunks);
        AddReflectedState(chunks);

        using var stream = new MemoryStream(8 * 1024 * 1024);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(Version);
        writer.Write(chunks.Count);
        foreach (var (key, payload) in chunks)
        {
            writer.Write(key);
            writer.Write(payload.Length);
            writer.Write(payload);
        }

        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>调试:读取某个 CPU 调度器的下一个事件时间。</summary>
    public static long NextEventOf(Processor processor) => SystemClock.NextEventOf(processor);

    /// <summary>
    /// 读档后重新排程视频/音频/定时器事件。事件表不按索引恢复时,必须调用它,
    /// 否则 VBlank/声音/定时器中断不会再来。
    /// </summary>
    public static void RescheduleAfterLoad()
    {
        Video.RescheduleAfterLoad();
        Sound.RescheduleAfterLoad();
        NTRModern.ARM9.IO.Timers.RescheduleAfterLoad();
        NTRModern.ARM7.IO.Timers.RescheduleAfterLoad();
        SystemClock.RefreshNextEvent();
    }

    /// <summary>把 <see cref="Capture"/> 的结果写回运行时。失败时抛异常,不留下半套状态。</summary>
    /// <param name="restoreEvents">
    /// 是否按索引恢复 SystemClock 事件表。读档时事件集合与保存时不一定一一对应,
    /// 应传 false,由 <c>Video.RescheduleAfterLoad</c> 等按硬件寄存器重新排程。
    /// </param>
    public static void Restore(ReadOnlySpan<byte> snapshot, bool restoreEvents = true)
    {
        PrimeReflectedTypes();
        using var stream = new MemoryStream(snapshot.ToArray(), writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        if (reader.ReadUInt32() != Magic)
        {
            throw new InvalidDataException("不是 MM3 即时存档快照(magic 不匹配)。");
        }

        int version = reader.ReadInt32();
        if (version != Version)
        {
            throw new InvalidDataException($"快照版本 {version} 与运行时 {Version} 不一致。");
        }

        int count = reader.ReadInt32();
        var chunks = new Dictionary<string, byte[]>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string key = reader.ReadString();
            int length = reader.ReadInt32();
            chunks[key] = reader.ReadBytes(length);
        }

        RestoreArray(chunks, "mainMemory", "NTRModern.MainMemory", "Data");
        ARM9.EnemyHealth.Restore(chunks.GetValueOrDefault("battle.enemyHp.v1"));
        BattleTransformHooks.ResetLoadout?.Invoke();
        BattleTransformHooks.RestoreBonusCommand?.Invoke(
            chunks.TryGetValue("battle.bonusCommand", out byte[]? bonus) && bonus.Length == sizeof(uint)
                ? BitConverter.ToUInt32(bonus) : null);
        RestoreArray(chunks, "vram.data", "NTRModern.VRAM", "Data");
        RestoreArray(chunks, "vram.control", "NTRModern.VRAM", "Control");
        // 快照只保存 VRAMCNT。首次 DMA 前就必须使用对应的 CPU 页表。
        VRAM.MapPages();
        RestoreArray(chunks, "palettes", "NTRModern.ARM9.Memory", "Palettes");
        RestoreArray(chunks, "oam", "NTRModern.ARM9.Memory", "OAM");
        RestoreArray(chunks, "extendedRam", "NTRModern.ARM9.Memory", "ExtendedRAM");
        RestoreArray(chunks, "itcm", "NTRModern.ARM9.CP15", "ITCM");
        RestoreArray(chunks, "dtcm", "NTRModern.ARM9.CP15", "DTCM");
        RestoreArray(chunks, "arm7Wram", "NTRModern.ARM7.Memory", "WRAM");
        RestoreArray(chunks, "sharedWram", "NTRModern.SharedWRAM", "Data");
        RestoreArray(chunks, "saveMemory", "NTRModern.SaveMemory", "_data");

        RestorePrimitive(chunks, "video.line", "NTRModern.Video", "_line");
        RestorePrimitive(chunks, "video.startedAt", "NTRModern.Video", "_startedAt");
        RestoreArray(chunks, "video.settings", "NTRModern.Video", "Settings");
        RestoreArray(chunks, "video.hblank", "NTRModern.Video", "IsInHBlank");

        RestorePrimitive(chunks, "arm9.cycles", "NTRModern.ARM9.Scheduler", "Cycles");
        RestorePrimitive(chunks, "arm9.nextEvent", "NTRModern.ARM9.Scheduler", "NextEvent");
        RestorePrimitive(chunks, "arm7.cycles", "NTRModern.ARM7.Scheduler", "Cycles");
        RestorePrimitive(chunks, "arm7.nextEvent", "NTRModern.ARM7.Scheduler", "NextEvent");

        RestoreEngine2D(chunks, "engine2d.a", "NTRModern.Engine2D", "A");
        RestoreEngine2D(chunks, "engine2d.b", "NTRModern.Engine2D", "B");
        RestoreEventTimes(chunks, restoreEvents);
        RestoreReflectedState(chunks);
    }

    /// <summary>需要补进快照的硬件/IO 类;静态字段与其中的 DMA/Timers/Interrupts 实例字段都会被覆盖。</summary>
    private static readonly string[] ReflectedTypes =
    [
        "NTRModern.ARM9.CP15",
        "NTRModern.ARM9.IO",
        "NTRModern.ARM7.IO",
        "NTRModern.SPI",
        "NTRModern.RTC",
        "NTRModern.Sound",
        "NTRModern.Wifi",
        "NTRModern.Timers",
        "NTRModern.Interrupts",
        "NTRModern.DMA",
        "NTRModern.Keypad",
        "NTRModern.IPC",
        "NTRModern.PowerManagement",
        "NTRModern.RenderingEngine",
        "NTRModern.GBASlot",
        "NTRModern.GeometryEngine",
        "NTRModern.TouchScreen",
    ];

    /// <summary>
    /// 捕获前先初始化所有反射类型:否则第一次反射访问会触发静态构造,创建新的
    /// SystemClock 事件,导致事件表长度在捕获前后不一致。
    /// </summary>
    private static void PrimeReflectedTypes()
    {
        Assembly assembly = typeof(MachineState).Assembly;
        foreach (string name in ReflectedTypes)
        {
            Type? type = assembly.GetType(name);
            if (type is not null)
            {
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            }
        }
    }

    private readonly record struct ReflectedAccessor(string Key, FieldInfo Field, object? Target, Array? Container, int Index)
    {
        public object? Get() => Container is null ? Field.GetValue(Target) : Field.GetValue(Container.GetValue(Index));

        public void Set(object? value)
        {
            if (Container is null)
            {
                Field.SetValue(Target, value);
                return;
            }

            object? element = Container.GetValue(Index);
            Field.SetValue(element, value);
            if (Container.GetType().GetElementType()!.IsValueType)
            {
                Container.SetValue(element, Index);
            }
        }
    }

    private static bool IsNtrType(Type type) =>
        type.Namespace is not null && type.Namespace.StartsWith("NTRModern", StringComparison.Ordinal);

    private static FieldInfo[] InstanceLeaves(Type type) => type
        .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        .Where(f => IsReflectableLeaf(f.FieldType))
        .OrderBy(f => f.Name, StringComparer.Ordinal)
        .ToArray();

    private static IEnumerable<ReflectedAccessor> EnumerateReflected()
    {
        Assembly assembly = typeof(MachineState).Assembly;
        foreach (string name in ReflectedTypes)
        {
            Type? type = assembly.GetType(name);
            if (type is null)
            {
                continue;
            }

            foreach (FieldInfo field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                         .OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                if (field.IsLiteral || field.Name is "Banks" or "ReferencePointRegisters" or "ReferencePointSteps")
                {
                    continue;
                }

                Type fieldType = field.FieldType;
                if (IsReflectableLeaf(fieldType))
                {
                    yield return new($"rf.{name}.{field.Name}", field, null, null, -1);
                    continue;
                }

                if (fieldType.IsClass && !fieldType.IsArray && IsNtrType(fieldType))
                {
                    object? instance = field.GetValue(null);
                    if (instance is null)
                    {
                        continue;
                    }

                    foreach (FieldInfo inner in InstanceLeaves(fieldType))
                    {
                        yield return new($"rf.{name}.{field.Name}.{inner.Name}", inner, instance, null, -1);
                    }

                    // 嵌套在静态对象里的通道/定时器数组（例如 IO.DMA._channels、IO.Timers._all）：
                    // InstanceLeaves 只看叶子字段，Array 字段不会递归；这里额外逐元素抓叶字段，
                    // 否则 DMA/定时器状态会丢失，读档后会出现地图加载/计时卡死。
                    foreach (FieldInfo arrayField in fieldType
                                 .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                                 .OrderBy(f => f.Name, StringComparer.Ordinal))
                    {
                        Type arrayType = arrayField.FieldType;
                        if (!arrayType.IsArray || arrayType.GetArrayRank() != 1)
                        {
                            continue;
                        }

                        Type elementType = arrayType.GetElementType()!;
                        if (!elementType.IsClass || !IsNtrType(elementType))
                        {
                            continue;
                        }

                        if (arrayField.GetValue(instance) is not Array array || array.Length > 256)
                        {
                            continue;
                        }

                        FieldInfo[] elementLeaves = InstanceLeaves(elementType);
                        if (elementLeaves.Length == 0)
                        {
                            continue;
                        }

                        for (int i = 0; i < array.Length; i++)
                        {
                            if (array.GetValue(i) is null)
                            {
                                continue;
                            }

                            foreach (FieldInfo elementField in elementLeaves)
                            {
                                yield return new(
                                    $"rf.{name}.{field.Name}.{arrayField.Name}[{i}].{elementField.Name}",
                                    elementField, null, array, i);
                            }
                        }
                    }

                    continue;
                }

                // 通道/定时器数组：DMA.Channel[]、Timers.Timer[]、Sound.Channel[] 等，
                // 逐元素抓叶字段，保证传输中的 DMA/定时器/音频通道状态进快照。
                if (fieldType.IsArray && fieldType.GetArrayRank() == 1 && IsNtrType(fieldType.GetElementType()!))
                {
                    if (field.GetValue(null) is not Array array || array.Length > 256)
                    {
                        continue;
                    }

                    FieldInfo[] leaves = InstanceLeaves(fieldType.GetElementType()!);
                    if (leaves.Length == 0)
                    {
                        continue;
                    }

                    for (int i = 0; i < array.Length; i++)
                    {
                        if (array.GetValue(i) is null)
                        {
                            continue;
                        }

                        foreach (FieldInfo inner in leaves)
                        {
                            yield return new($"rf.{name}.{field.Name}[{i}].{inner.Name}", inner, null, array, i);
                        }
                    }
                }
            }
        }
    }

    private static bool IsReflectableLeaf(Type type)
    {
        if (type.IsEnum || type.IsPrimitive)
        {
            return true;
        }

        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return underlying.IsPrimitive || underlying.IsEnum;
        }

        if (!type.IsArray || type.GetArrayRank() != 1)
        {
            return false;
        }

        Type element = type.GetElementType()!;
        return element.IsPrimitive && element != typeof(bool);
    }

    private static void AddReflectedState(List<(string Key, byte[] Payload)> chunks)
    {
        foreach (ReflectedAccessor accessor in EnumerateReflected())
        {
            FieldInfo field = accessor.Field;
            object? value = accessor.Get();
            if (Nullable.GetUnderlyingType(field.FieldType) is not null)
            {
                if (value is null)
                {
                    chunks.Add((accessor.Key, [0]));
                }
                else
                {
                    byte[] inner = PackPrimitive(value, accessor.Key);
                    byte[] payload = new byte[inner.Length + 1];
                    payload[0] = 1;
                    inner.CopyTo(payload, 1);
                    chunks.Add((accessor.Key, payload));
                }

                continue;
            }

            if (value is null)
            {
                continue;
            }

            if (value is Array array)
            {
                if (array.Length > 2_000_000)
                {
                    continue; // ROM 等只读大块不进快照
                }

                chunks.Add((accessor.Key, PackArray(array)));
            }
            else
            {
                chunks.Add((accessor.Key, PackPrimitive(value, accessor.Key)));
            }
        }
    }

    private static void RestoreReflectedState(Dictionary<string, byte[]> chunks)
    {
        foreach (ReflectedAccessor accessor in EnumerateReflected())
        {
            if (!chunks.TryGetValue(accessor.Key, out byte[]? payload))
            {
                continue;
            }

            FieldInfo field = accessor.Field;
            if (field.FieldType.IsArray)
            {
                if (accessor.Get() is Array array)
                {
                    UnpackArray(payload, array, accessor.Key);
                }
            }
            else if (Nullable.GetUnderlyingType(field.FieldType) is { } underlying)
            {
                accessor.Set(payload[0] == 0
                    ? null
                    : UnpackPrimitive(payload[1..], underlying, accessor.Key));
            }
            else if (!field.IsInitOnly)
            {
                accessor.Set(UnpackPrimitive(payload, field.FieldType, accessor.Key));
            }
        }
    }

    private static void AddArray(List<(string Key, byte[] Payload)> chunks, string key, string type, string field)
    {
        if (GetStatic(type, field).GetValue(null) is not Array array)
        {
            throw new InvalidOperationException($"{type}.{field} 不是数组。");
        }

        chunks.Add((key, PackArray(array)));
    }

    private static void RestoreArray(Dictionary<string, byte[]> chunks, string key, string type, string field)
    {
        if (!chunks.TryGetValue(key, out byte[]? payload))
        {
            return;
        }

        if (GetStatic(type, field).GetValue(null) is not Array array)
        {
            throw new InvalidOperationException($"{type}.{field} 不是数组。");
        }

        UnpackArray(payload, array, key);
    }

    private static void AddPrimitive(List<(string Key, byte[] Payload)> chunks, string key, string type, string field)
    {
        object? value = GetStatic(type, field).GetValue(null);
        chunks.Add((key, PackPrimitive(value, $"{type}.{field}")));
    }

    private static void RestorePrimitive(Dictionary<string, byte[]> chunks, string key, string type, string field)
    {
        if (!chunks.TryGetValue(key, out byte[]? payload))
        {
            return;
        }

        FieldInfo info = GetStatic(type, field);
        if (info.IsInitOnly)
        {
            return;
        }

        object? value = UnpackPrimitive(payload, info.FieldType, key);
        try
        {
            info.SetValue(null, value);
        }
        catch (Exception e)
        {
            throw new InvalidDataException(
                $"恢复 {type}.{field} 失败(字段类型 {info.FieldType},快照值类型 {value?.GetType()},负载 {payload.Length} 字节)。", e);
        }
    }

    private static void AddEngine2D(List<(string Key, byte[] Payload)> chunks, string key, string type, string instanceField)
    {
        object? engine = GetStatic(type, instanceField).GetValue(null)
            ?? throw new InvalidOperationException($"{type}.{instanceField} 为空。");
        foreach (string field in Engine2DFields)
        {
            if (GetInstance(engine.GetType(), field).GetValue(engine) is not Array array)
            {
                throw new InvalidOperationException($"{type}.{instanceField}.{field} 不是数组。");
            }

            chunks.Add(($"{key}.{field}", PackArray(array)));
        }

        object? activeWindows = GetInstance(engine.GetType(), "_activeWindows").GetValue(engine);
        chunks.Add(($"{key}._activeWindows", PackPrimitive(activeWindows, key)));
    }

    private static void RestoreEngine2D(Dictionary<string, byte[]> chunks, string key, string type, string instanceField)
    {
        object? engine = GetStatic(type, instanceField).GetValue(null);
        if (engine is null)
        {
            return;
        }

        foreach (string field in Engine2DFields)
        {
            if (!chunks.TryGetValue($"{key}.{field}", out byte[]? payload))
            {
                continue;
            }

            if (GetInstance(engine.GetType(), field).GetValue(engine) is Array array)
            {
                UnpackArray(payload, array, $"{key}.{field}");
            }
        }

        if (chunks.TryGetValue($"{key}._activeWindows", out byte[]? windows))
        {
            FieldInfo info = GetInstance(engine.GetType(), "_activeWindows");
            info.SetValue(engine, UnpackPrimitive(windows, info.FieldType, key));
        }
    }

    private static void AddEventTimes(List<(string Key, byte[] Payload)> chunks)
    {
        long[] times = SystemClock.CaptureEventTimes();
        byte[] payload = new byte[times.Length * sizeof(long)];
        Buffer.BlockCopy(times, 0, payload, 0, payload.Length);
        chunks.Add(("systemClock.eventTimes", payload));
    }

    private static void RestoreEventTimes(Dictionary<string, byte[]> chunks, bool restoreEvents)
    {
        if (!restoreEvents || !chunks.TryGetValue("systemClock.eventTimes", out byte[]? payload))
        {
            return;
        }

        long[] times = new long[payload.Length / sizeof(long)];
        Buffer.BlockCopy(payload, 0, times, 0, payload.Length);
        SystemClock.RestoreEventTimes(times);
    }

    private static readonly string[] Engine2DFields = ["_registers", "_written", "_referencePoints"];

    private static FieldInfo GetStatic(string type, string field)
    {
        var key = (type, field);
        if (s_staticFields.TryGetValue(key, out FieldInfo? info))
        {
            return info;
        }

        Type? declared = typeof(MachineState).Assembly.GetType(type);
        info = declared?.GetField(field, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"找不到静态字段 {type}.{field}。");
        s_staticFields[key] = info;
        return info;
    }

    private static FieldInfo GetInstance(Type type, string field)
    {
        var key = (type.FullName ?? type.Name, field);
        if (s_instanceFields.TryGetValue(key, out FieldInfo? info))
        {
            return info;
        }

        info = type.GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"找不到实例字段 {type.Name}.{field}。");
        s_instanceFields[key] = info;
        return info;
    }

    private static byte[] PackArray(Array array)
    {
        Type element = array.GetType().GetElementType()
            ?? throw new InvalidOperationException("数组没有元素类型。");
        if (element == typeof(bool))
        {
            var booleans = (bool[])array;
            var bytes = new byte[booleans.Length];
            for (int i = 0; i < booleans.Length; i++)
            {
                bytes[i] = booleans[i] ? (byte)1 : (byte)0;
            }

            return bytes;
        }

        if (!element.IsPrimitive)
        {
            throw new NotSupportedException($"不支持序列化数组元素类型 {element}。");
        }

        int size = System.Runtime.InteropServices.Marshal.SizeOf(element);
        var buffer = new byte[array.Length * size];
        Buffer.BlockCopy(array, 0, buffer, 0, buffer.Length);
        return buffer;
    }

    private static void UnpackArray(byte[] payload, Array array, string key)
    {
        Type element = array.GetType().GetElementType()
            ?? throw new InvalidOperationException("数组没有元素类型。");
        if (element == typeof(bool))
        {
            var booleans = (bool[])array;
            int count = Math.Min(booleans.Length, payload.Length);
            for (int i = 0; i < count; i++)
            {
                booleans[i] = payload[i] != 0;
            }

            return;
        }

        int size = System.Runtime.InteropServices.Marshal.SizeOf(element);
        int expected = array.Length * size;
        if (payload.Length != expected)
        {
            throw new InvalidDataException($"快照块 {key} 长度 {payload.Length} != 期望 {expected}。");
        }

        Buffer.BlockCopy(payload, 0, array, 0, expected);
    }

    private static byte[] PackPrimitive(object? value, string key)
    {
        return value switch
        {
            null => throw new InvalidOperationException($"快照字段 {key} 为空。"),
            bool b => [(byte)(b ? 1 : 0)],
            byte u8 => [u8],
            sbyte s8 => [(byte)s8],
            short s16 => BitConverter.GetBytes(s16),
            ushort u16 => BitConverter.GetBytes(u16),
            int s32 => BitConverter.GetBytes(s32),
            uint u32 => BitConverter.GetBytes(u32),
            long s64 => BitConverter.GetBytes(s64),
            ulong u64 => BitConverter.GetBytes(u64),
            float f => BitConverter.GetBytes(f),
            double d => BitConverter.GetBytes(d),
            Enum e => BitConverter.GetBytes(Convert.ToInt64(e)),
            _ => throw new NotSupportedException($"不支持序列化类型 {value.GetType()}（{key}）。"),
        };
    }

    private static object UnpackPrimitive(byte[] payload, Type type, string key)
    {
        if (type.IsEnum)
        {
            return Enum.ToObject(type, UnpackPrimitive(payload, Enum.GetUnderlyingType(type), key));
        }

        return Type.GetTypeCode(type) switch
        {
            TypeCode.Boolean => payload[0] != 0,
            TypeCode.Byte => payload[0],
            TypeCode.SByte => (sbyte)payload[0],
            TypeCode.Int16 => BitConverter.ToInt16(payload),
            TypeCode.UInt16 => BitConverter.ToUInt16(payload),
            TypeCode.Int32 => BitConverter.ToInt32(payload),
            TypeCode.UInt32 => BitConverter.ToUInt32(payload),
            TypeCode.Int64 => BitConverter.ToInt64(payload),
            TypeCode.UInt64 => BitConverter.ToUInt64(payload),
            TypeCode.Single => BitConverter.ToSingle(payload),
            TypeCode.Double => BitConverter.ToDouble(payload),
            _ => throw new NotSupportedException($"不支持反序列化类型 {type}（{key}）。"),
        };
    }
}
