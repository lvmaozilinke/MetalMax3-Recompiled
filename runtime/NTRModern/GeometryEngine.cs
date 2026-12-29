using System.Runtime.InteropServices;

namespace NTRModern;

// A transient tag follows queued GX commands, even when they execute after the ARM9 draw call returns.
public sealed class BattleSprite(byte[] pixels)
{
    public const int Size = 64;
    public readonly byte[] Pixels = pixels;
    public static BattleSprite? Drawing;
    internal static BattleSprite? Executing;
    public static bool Enabled;
}

internal static partial class GeometryEngine
{
    public const uint RegistersStart = 0x400;
    public const uint RegistersEnd = 0x700;

    private const uint GXFIFO = 0x400;
    private const uint CommandPorts = 0x440;
    private const uint CommandPortsEnd = 0x600;
    private const uint GXSTAT = 0x600;
    private const uint RAM_COUNT = 0x604;
    private const uint DISP_1DOT_DEPTH = 0x610;
    private const uint POS_RESULT = 0x620;
    private const uint TestResultsEnd = 0x638;
    private const uint CLIPMTX_RESULT = 0x640;
    private const uint VECMTX_RESULT = 0x680;
    private const uint VECMTX_RESULTEnd = 0x6A4;
    private const int FIFOSize = 256;
    private const int PIPESize = 4;
    private const int PIPERefillBelow = 3;
    private const int PIPERefill = 2;
    private const int One = 1 << 12;
    private const uint MatrixStackBusy = 1 << 14;
    private const uint MatrixStackError = 1 << 15;
    private const uint FIFOLessThanHalfFull = 1 << 25;
    private const uint FIFOEmpty = 1 << 26;
    private const uint GeometryEngineBusy = 1 << 27;
    private const int FIFOIRQShift = 30;
    private const int FIFOIRQLessThanHalfFull = 1;
    private const int FIFOIRQEmpty = 2;
    private const int FIFOIRQReserved = 3;
    private const int SimultaneousSetExtraCycles = 30;
    private const ushort OneDotDepthMask = 0x7FFF;
    private const ushort OneDotDepthAtBoot = OneDotDepthMask;

    private const byte NOP = 0x00;
    private const byte MTX_MODE = 0x10;
    private const byte MTX_PUSH = 0x11;
    private const byte MTX_POP = 0x12;
    private const byte MTX_STORE = 0x13;
    private const byte MTX_RESTORE = 0x14;
    private const byte MTX_IDENTITY = 0x15;
    private const byte MTX_LOAD_4x4 = 0x16;
    private const byte MTX_LOAD_4x3 = 0x17;
    private const byte MTX_MULT_4x4 = 0x18;
    private const byte MTX_MULT_4x3 = 0x19;
    private const byte MTX_MULT_3x3 = 0x1A;
    private const byte MTX_SCALE = 0x1B;
    private const byte MTX_TRANS = 0x1C;
    private const byte COLOR = 0x20;
    private const byte NORMAL = 0x21;
    private const byte TEXCOORD = 0x22;
    private const byte VTX_16 = 0x23;
    private const byte VTX_10 = 0x24;
    private const byte VTX_XY = 0x25;
    private const byte VTX_XZ = 0x26;
    private const byte VTX_YZ = 0x27;
    private const byte VTX_DIFF = 0x28;
    private const byte POLYGON_ATTR = 0x29;
    private const byte TEXIMAGE_PARAM = 0x2A;
    private const byte PLTT_BASE = 0x2B;
    private const byte DIF_AMB = 0x30;
    private const byte SPE_EMI = 0x31;
    private const byte LIGHT_VECTOR = 0x32;
    private const byte LIGHT_COLOR = 0x33;
    private const byte SHININESS = 0x34;
    private const byte BEGIN_VTXS = 0x40;
    private const byte END_VTXS = 0x41;
    private const byte SWAP_BUFFERS = 0x50;
    private const byte VIEWPORT = 0x60;

    private const int ProjectionMode = 0;
    private const int PositionMode = 1;
    private const int PositionAndVectorMode = 2;
    private const int TextureMode = 3;
    private const int UnknownMode = -1;

    public static readonly byte[] Shininess = new byte[128];

    private static readonly int[] Parameters = CreateTable(parameters: true);
    private static readonly int[] Cycles = CreateTable(parameters: false);
    private static readonly SystemClock.Event Finished = SystemClock.CreateEvent(Run, "GeometryEngine.Run", arm9Only: true);
    private static readonly Queue<Entry> FIFO = new(FIFOSize);
    private static readonly Queue<Entry> PIPE = new(PIPESize);
    private static readonly Matrix Projection = new();
    private static readonly Matrix Position = new();
    private static readonly Matrix Vector = new();
    private static readonly Matrix Texture = new();
    private static readonly Matrix ProjectionStack = new();
    private static readonly Matrix ClipCoordinatesMatrix = new();
    private static readonly Matrix[] PositionStack = CreateStack();
    private static readonly Matrix[] VectorStack = CreateStack();

    private static uint _packed;
    private static int _packedLeft;
    private static byte _parameterCommand;
    private static int _parametersLeft;
    private static bool _isExecuting;
    private static long _executingUntil;
    private static bool _isStackBusy;
    private static bool _isStackError;
    private static int _positionPointer;
    private static int _projectionPointer;
    private static int _fifoIRQ;
    private static int _mode;
    private static bool _isClipCurrent;

    /// <summary>GX 命令流录制开关(方案 A 第 1 部分)。默认关闭；关闭时录制路径零开销。</summary>
    public static volatile bool GxRecordingEnabled;

    /// <summary>当前帧已录制的 GX 命令条目。</summary>
    private static readonly List<GxEntry> _gxRecordEntries = new(8192);

    /// <summary>当前帧第一条 GX 命令执行前的状态快照；未开始录制时为 null。</summary>
    private static GxStartState? _gxRecordStartState;

    /// <summary>帧首快照对象池（GxInterpolator 最多同时保留 prev/curr/lastIncoming 3 帧）。</summary>
    private static readonly GxStartState[] GxStartStatePool = [new(), new(), new(), new(), new(), new(), new(), new()];
    private static int _gxStartStateSlot;

    public static uint? PolygonAttributes { get; private set; }

    public static uint? TextureParameters { get; private set; }

    public static uint? PaletteBase { get; private set; }

    public static ushort OneDotDepth { get; private set; } = OneDotDepthAtBoot;

    public static uint? Viewport { get; private set; }

    public static uint? SwapParameters { get; private set; }

    /// <summary>
    /// 最近一次完整 Swap 提交的 GX 命令流快照；录制关闭或该帧没有录制到命令时为 <c>null</c>。
    /// </summary>
    public static GxSceneSnapshot? RenderingGxScene { get; private set; }

    private static long Now => SystemClock.CyclesOf(Processor.ARM9);

    private static bool IsBusy => _isExecuting || PIPE.Count != 0 || FIFO.Count != 0;

    public static bool IsFIFOLessThanHalfFull => FIFO.Count < FIFOSize / 2;

    public static uint Read(uint word)
    {
        Run(Now);
        return word switch
        {
            GXSTAT => ReadGXSTAT(),
            RAM_COUNT => ReadRAMCount(),
            >= POS_RESULT and < TestResultsEnd => throw new NotSupportedException("The ARM9 read a position or vector test result, which isn't supported."),
            >= CLIPMTX_RESULT and < VECMTX_RESULT => ReadMatrix(ClipMatrix(), (int)(word - CLIPMTX_RESULT) / 4, word),
            >= VECMTX_RESULT and < VECMTX_RESULTEnd => ReadMatrix(Vector, VectorResultIndex((int)(word - VECMTX_RESULT) / 4), word),
            >= GXFIFO and < CommandPortsEnd or DISP_1DOT_DEPTH => throw new NotSupportedException($"The ARM9 read the write-only geometry register at 0x{0x04000000 + word:X8}."),
            _ => 0,
        };
    }

    public static void Write(uint word, uint value, uint mask)
    {
        if (!ARM9.IO.IsGeometryEnginePowered)
        {
            return;
        }

        Run(Now);
        switch (word)
        {
            case GXSTAT:
                WriteGXSTAT(value, mask);
                break;
            case >= GXFIFO and < CommandPortsEnd when mask != uint.MaxValue:
                throw new NotSupportedException($"The ARM9 wrote the geometry command register at 0x{0x04000000 + word:X8} with mask 0x{mask:X8}, which isn't a 32-bit write.");
            case >= GXFIFO and < CommandPorts:
                WriteGXFIFO(value);
                break;
            case >= CommandPorts and < CommandPortsEnd:
                WriteCommandPort((byte)((word - GXFIFO) / 4), value);
                break;
            case DISP_1DOT_DEPTH:
                OneDotDepth = (ushort)IORegisters.Merge(OneDotDepth, value, mask & OneDotDepthMask);
                break;
            case RAM_COUNT or (>= POS_RESULT and < TestResultsEnd) or (>= CLIPMTX_RESULT and < VECMTX_RESULTEnd):
                throw new NotSupportedException($"The ARM9 wrote the read-only geometry register at 0x{0x04000000 + word:X8}.");
        }
    }

    public static void UpdateInterrupt() => Run(Now);

    internal static void FlushTo(long now) => Run(now);

    public static void Reset()
    {
        Finished.Cancel();
        FIFO.Clear();
        PIPE.Clear();
        (_packed, _packedLeft, _parameterCommand, _parametersLeft) = (0, 0, 0, 0);
        (_isExecuting, _executingUntil, _isStackBusy, _isStackError) = (false, 0, false, false);
        (_positionPointer, _projectionPointer, _fifoIRQ, _mode, _isClipCurrent) = (0, 0, 0, UnknownMode, false);
        foreach (var matrix in (Matrix[])[Projection, Position, Vector, Texture, ProjectionStack, .. PositionStack, .. VectorStack])
        {
            matrix.Forget();
        }

        Array.Clear(Shininess);
        ResetLighting();
        (PolygonAttributes, TextureParameters, PaletteBase, OneDotDepth, Viewport, SwapParameters) = (null, null, null, OneDotDepthAtBoot, null, null);
        _gxRecordEntries.Clear();
        _gxRecordStartState = null;
        RenderingGxScene = null;
        ResetPolygons();
    }

    private static uint ReadGXSTAT()
    {
        uint value = ((uint)(_positionPointer & 31) << 8) | ((uint)_projectionPointer << 13) | ((uint)FIFO.Count << 16) | ((uint)_fifoIRQ << FIFOIRQShift);
        value |= _isStackBusy ? MatrixStackBusy : 0;
        value |= _isStackError ? MatrixStackError : 0;
        value |= FIFO.Count < FIFOSize / 2 ? FIFOLessThanHalfFull : 0;
        value |= FIFO.Count == 0 ? FIFOEmpty : 0;
        value |= IsBusy ? GeometryEngineBusy : 0;
        return value;
    }

    private static void WriteGXSTAT(uint value, uint mask)
    {
        if ((value & mask & MatrixStackError) != 0)
        {
            (_isStackError, _projectionPointer) = (false, 0);
        }

        if ((mask & (3u << FIFOIRQShift)) != 0)
        {
            int irq = (int)(IORegisters.Merge((uint)_fifoIRQ << FIFOIRQShift, value, mask) >> FIFOIRQShift);
            _fifoIRQ = irq != FIFOIRQReserved ? irq : throw new NotSupportedException("The ARM9 set the geometry FIFO IRQ to reserved mode 3.");
        }

        CheckInterrupt();
        if (_fifoIRQ != 0 && _isExecuting)
        {
            Finished.ScheduleAt(_executingUntil);
        }
    }

    private static uint ReadMatrix(Matrix matrix, int index, uint word)
    {
        if (IsBusy)
        {
            throw new NotSupportedException($"The ARM9 read 0x{0x04000000 + word:X8} while the geometry engine was busy.");
        }

        return matrix.IsKnown
            ? (uint)matrix.Values[index]
            : throw new NotSupportedException($"The ARM9 read 0x{0x04000000 + word:X8} before the game set that matrix.");
    }

    private static int VectorResultIndex(int index) => ((index / 3) * 4) + (index % 3);

    private static Matrix ClipMatrix()
    {
        if (!_isClipCurrent)
        {
            ClipCoordinatesMatrix.CopyFrom(Projection);
            ClipCoordinatesMatrix.MultiplyBy(Position.Values);
            ClipCoordinatesMatrix.IsKnown &= Position.IsKnown;
            _isClipCurrent = true;
        }

        return ClipCoordinatesMatrix;
    }

    public static void WriteGXFIFO(uint value)
    {
        if (_parametersLeft > 0)
        {
            Enqueue(_parameterCommand, value);
            _parametersLeft--;
            if (_parametersLeft == 0)
            {
                DecodePacked();
            }

            return;
        }

        if (value == 0)
        {
            Enqueue(NOP, 0);
            return;
        }

        (_packed, _packedLeft) = (value, 4);
        DecodePacked();
    }

    internal static void WriteGXFIFOBatch(ReadOnlySpan<uint> words)
    {
        if (!ARM9.IO.IsGeometryEnginePowered)
        {
            return;
        }

        Run(Now);
        for (int i = 0; i < words.Length; i++)
        {
            WriteGXFIFO(words[i]);
        }
    }

    public static uint WriteGXFIFOFromMainMemory(uint src, int wordCount)
    {
        int offset = (int)(src & MainMemory.Mask);
        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(
            MainMemory.Data.AsSpan(offset, wordCount * 4));
        WriteGXFIFOBatch(words);
        return words[wordCount - 1];
    }

    private static void DecodePacked()
    {
        while (_packedLeft > 0)
        {
            byte command = (byte)_packed;
            _packed >>= 8;
            _packedLeft--;
            if (command == NOP)
            {
                continue;
            }

            int parameters = ParametersOf(command);
            if (parameters == 0)
            {
                Enqueue(command, 0);
                continue;
            }

            (_parameterCommand, _parametersLeft) = (command, parameters);
            return;
        }
    }

    private static void WriteCommandPort(byte command, uint value)
    {
        if (_parametersLeft > 0)
        {
            throw new NotSupportedException($"The ARM9 wrote geometry command port 0x{0x04000000 + GXFIFO + (command * 4u):X8} while GXFIFO still expected parameters for command 0x{_parameterCommand:X2}.");
        }

        ParametersOf(command);
        Enqueue(command, value);
    }

    private static int ParametersOf(byte command)
    {
        int parameters = Parameters[command];
        return parameters >= 0 ? parameters : throw new NotSupportedException($"The ARM9 sent invalid geometry command 0x{command:X2}.");
    }

    private static void Enqueue(byte command, uint parameter)
    {
        while (FIFO.Count == FIFOSize)
        {
            if (!GeometryDebug.UnlockGeometryCycles)
            {
                // 原版:把 ARM9 时钟推进到几何命令执行完毕,模拟真机上的几何引擎 Stall。
                SystemClock.CyclesOf(Processor.ARM9) = Math.Max(Now, _executingUntil);
                Run(_executingUntil);
            }
            else
            {
                // 解锁:绝不推进 ARM9 时钟,但仍必须把队列排空,否则这里会死循环。
                Run(Math.Max(_executingUntil, Now));
            }
        }

        if (FIFO.Count == 0 && PIPE.Count < PIPESize)
        {
            PIPE.Enqueue(new Entry(command, parameter, BattleSprite.Drawing));
        }
        else
        {
            FIFO.Enqueue(new Entry(command, parameter, BattleSprite.Drawing));
        }

        if (!_isExecuting)
        {
            TryStart(Now);
        }
        else if (command == SWAP_BUFFERS)
        {
            Finished.ScheduleAt(_executingUntil);
        }

        CheckInterrupt();
    }

    private static Entry Dequeue()
    {
        var entry = PIPE.Dequeue();
        while (PIPE.Count < PIPERefillBelow && FIFO.Count > 0)
        {
            for (int moved = 0; moved < PIPERefill && FIFO.Count > 0; moved++)
            {
                PIPE.Enqueue(FIFO.Dequeue());
            }
        }

        if (IsFIFOLessThanHalfFull)
        {
            ARM9.IO.DMA.OnGeometryFIFOLessThanHalfFull();
        }

        return entry;
    }

    private static void Run(long now)
    {
        while (_isExecuting && _executingUntil <= now)
        {
            (_isExecuting, _isStackBusy) = (false, false);
            CompleteSwap(_executingUntil);
            TryStart(_executingUntil);
        }

        CompleteSwap(now);
        CheckInterrupt();
    }

    private static void TryStart(long at)
    {
        if (PIPE.Count == 0)
        {
            return;
        }

        byte command = PIPE.Peek().Command;
        var sprite = PIPE.Peek().Sprite;
        int entries = Math.Max(1, Parameters[command]);
        if (PIPE.Count + FIFO.Count < entries)
        {
            return;
        }

        Span<int> parameters = stackalloc int[entries];
        for (int index = 0; index < entries; index++)
        {
            parameters[index] = (int)Dequeue().Parameter;
        }

        BattleSprite.Executing = sprite;
        _executingUntil = at + Execute(command, parameters, at);
        _isExecuting = true;
        if (command == SWAP_BUFFERS || _fifoIRQ != 0 || ARM9.IO.DMA.HasGeometryFIFODMA)
        {
            Finished.ScheduleAt(_executingUntil);
        }
    }

    private static long Execute(byte command, ReadOnlySpan<int> parameters, long at)
    {
        RecordGxCommand(command, parameters);
        long cycles = Cycles[command] * SystemClock.BusCycle;
        if (command is >= MTX_POP and <= MTX_TRANS)
        {
            _isClipCurrent = false;
        }

        switch (command)
        {
            case NOP or END_VTXS:
                break;
            case COLOR:
                SetColor(parameters[0]);
                break;
            case NORMAL:
                cycles += SetNormal(parameters[0]);
                break;
            case TEXCOORD:
                SetTexCoord(parameters[0]);
                break;
            case >= VTX_16 and <= VTX_DIFF:
                SetVertex(command, parameters);
                break;
            case BEGIN_VTXS:
                BeginVertexList(parameters[0]);
                break;
            case MTX_MODE:
                _mode = parameters[0] & 3;
                break;
            case MTX_PUSH:
                Push();
                _isStackBusy = true;
                break;
            case MTX_POP:
                Pop(parameters[0]);
                _isStackBusy = true;
                break;
            case MTX_STORE:
                Store(parameters[0]);
                break;
            case MTX_RESTORE:
                Restore(parameters[0]);
                break;
            case MTX_IDENTITY:
                LoadIdentityCurrent();
                break;
            case MTX_LOAD_4x4 or MTX_LOAD_4x3:
            {
                Span<int> loaded = stackalloc int[16];
                Expand(command, parameters, loaded);
                LoadCurrentMatrix(loaded);
                break;
            }
            case MTX_MULT_4x4 or MTX_MULT_4x3 or MTX_MULT_3x3 or MTX_SCALE or MTX_TRANS:
            {
                Span<int> factor = stackalloc int[16];
                Expand(command, parameters, factor);
                MultiplyCurrentMatrix(factor, includesVector: command != MTX_SCALE);
                if (_mode == PositionAndVectorMode && command != MTX_SCALE)
                {
                    cycles += SimultaneousSetExtraCycles * SystemClock.BusCycle;
                }

                break;
            }
            case POLYGON_ATTR:
                PolygonAttributes = (uint)parameters[0];
                break;
            case TEXIMAGE_PARAM:
                TextureParameters = (uint)parameters[0];
                break;
            case PLTT_BASE:
                PaletteBase = (uint)parameters[0];
                break;
            case SWAP_BUFFERS:
                cycles += SwapBuffers((uint)parameters[0], at);
                break;            case VIEWPORT:
                Viewport = (uint)parameters[0];
                break;
            case SHININESS:
                MemoryMarshal.AsBytes(parameters).CopyTo(Shininess);
                break;
            case DIF_AMB:
                SetDiffuseAmbient(parameters[0]);
                break;
            case SPE_EMI:
                SetSpecularEmission(parameters[0]);
                break;
            case LIGHT_VECTOR:
                SetLightVector(parameters[0]);
                break;
            case LIGHT_COLOR:
                SetLightColor(parameters[0]);
                break;
            default:
                throw new NotSupportedException($"The geometry engine ran command 0x{command:X2}, which isn't supported.");
        }

        // A2:MM3_UNLOCK_GE_CYCLES=1 时几何命令几乎不耗周期(保留 1 个 ARM9 周期,保证
        // _executingUntil 严格向前推进、不会产生零时长事件)。默认关闭 → 原版逐周期一致。
        return GeometryDebug.UnlockGeometryCycles ? 1 : cycles;
    }

    /// <summary>
    /// 按开关录制当前帧的 GX 命令流：帧首状态在第一条有效命令前捕获一次，之后逐条追加
    /// 命令字节与参数(多参数命令展开为多条)。关闭开关时立刻清空残留，保证零开销。
    /// </summary>
    private static void RecordGxCommand(byte command, ReadOnlySpan<int> parameters)
    {
        if (!GxRecordingEnabled)
        {
            if (_gxRecordEntries.Count > 0)
            {
                _gxRecordEntries.Clear();
                _gxRecordStartState = null;
            }

            return;
        }

        if (command == NOP)
        {
            return;
        }

        _gxRecordStartState ??= CaptureGxStartState();
        if (parameters.Length == 0)
        {
            _gxRecordEntries.Add(new GxEntry(command, 0));
            return;
        }

        for (int index = 0; index < parameters.Length; index++)
        {
            _gxRecordEntries.Add(new GxEntry(command, unchecked((uint)parameters[index])));
        }
    }

    /// <summary>把当前全部几何引擎状态拷贝成一份帧首快照。</summary>
    private static GxStartState CaptureGxStartState()
    {
        var state = GxStartStatePool[_gxStartStateSlot];
        Projection.CopyTo(state.Projection);
        Position.CopyTo(state.Position);
        Vector.CopyTo(state.Vector);
        Texture.CopyTo(state.Texture);
        ProjectionStack.CopyTo(state.ProjectionStack);
        for (int level = 0; level < 32; level++)
        {
            PositionStack[level].CopyTo(state.PositionStack.AsSpan(level * 16, 16));
            VectorStack[level].CopyTo(state.VectorStack.AsSpan(level * 16, 16));
        }

        state.PositionPointer = _positionPointer;
        state.ProjectionPointer = _projectionPointer;
        state.Mode = _mode;
        // 与真实引擎一致的“矩阵是否被显式加载过”位:全零矩阵也可能是合法的已加载矩阵。
        state.ProjectionKnown = Projection.IsKnown;
        state.PositionKnown = Position.IsKnown;
        state.VectorKnown = Vector.IsKnown;
        state.TextureKnown = Texture.IsKnown;
        state.ProjectionStackKnown = ProjectionStack.IsKnown;
        for (int level = 0; level < 32; level++)
        {
            state.PositionStackKnown[level] = PositionStack[level].IsKnown;
            state.VectorStackKnown[level] = VectorStack[level].IsKnown;
        }

        state.BattleBgWidenScale = GeometryDebug.BattleBgWidenScale;
        state.PolygonAttributes = PolygonAttributes;
        state.TextureParameters = TextureParameters;
        state.PaletteBase = PaletteBase;
        state.OneDotDepth = OneDotDepth;
        state.Viewport = Viewport;
        state.SwapParameters = SwapParameters;
        Array.Copy(Shininess, state.Shininess, Shininess.Length);
        CapturePolygonStartState(state);
        return state;
    }

    private static void LoadIdentityCurrent()
    {
        switch (CurrentMode())
        {
            case ProjectionMode:
                Projection.LoadIdentity();
                break;
            case PositionMode:
                Position.LoadIdentity();
                break;
            case PositionAndVectorMode:
                Position.LoadIdentity();
                Vector.LoadIdentity();
                break;
            case TextureMode:
                Texture.LoadIdentity();
                break;
        }
    }

    private static void LoadCurrentMatrix(ReadOnlySpan<int> values)
    {
        switch (CurrentMode())
        {
            case ProjectionMode:
                Projection.Load(values);
                break;
            case PositionMode:
                Position.Load(values);
                break;
            case PositionAndVectorMode:
                Position.Load(values);
                Vector.Load(values);
                break;
            case TextureMode:
                Texture.Load(values);
                break;
        }
    }

    private static void MultiplyCurrentMatrix(ReadOnlySpan<int> factor, bool includesVector)
    {
        switch (CurrentMode())
        {
            case ProjectionMode:
                Projection.MultiplyBy(factor);
                break;
            case PositionMode:
                Position.MultiplyBy(factor);
                break;
            case PositionAndVectorMode:
                Position.MultiplyBy(factor);
                if (includesVector)
                {
                    Vector.MultiplyBy(factor);
                }

                break;
            case TextureMode:
                Texture.MultiplyBy(factor);
                break;
        }
    }

    private static int CurrentMode() => _mode != UnknownMode
        ? _mode
        : throw new NotSupportedException("The geometry engine ran a matrix command before MTX_MODE.");

    private static void Push()
    {
        switch (CurrentMode())
        {
            case ProjectionMode:
                _isStackError |= _projectionPointer != 0;
                ProjectionStack.CopyFrom(Projection);
                _projectionPointer ^= 1;
                break;
            case PositionMode or PositionAndVectorMode:
                _isStackError |= _positionPointer >= 31;
                PositionStack[_positionPointer & 31].CopyFrom(Position);
                VectorStack[_positionPointer & 31].CopyFrom(Vector);
                _positionPointer = (_positionPointer + 1) & 63;
                break;
            default:
                throw TextureStack();
        }
    }

    private static void Pop(int parameter)
    {
        switch (CurrentMode())
        {
            case ProjectionMode:
                _projectionPointer ^= 1;
                _isStackError |= _projectionPointer != 0;
                Projection.CopyFrom(ProjectionStack);
                break;
            case PositionMode or PositionAndVectorMode:
                int offset = (parameter << 26) >> 26;
                _positionPointer = (_positionPointer - offset) & 63;
                _isStackError |= _positionPointer >= 31;
                Position.CopyFrom(PositionStack[_positionPointer & 31]);
                Vector.CopyFrom(VectorStack[_positionPointer & 31]);
                break;
            default:
                throw TextureStack();
        }
    }

    private static void Store(int parameter)
    {
        switch (CurrentMode())
        {
            case ProjectionMode:
                ProjectionStack.CopyFrom(Projection);
                break;
            case PositionMode or PositionAndVectorMode:
                int address = parameter & 31;
                _isStackError |= address == 31;
                PositionStack[address].CopyFrom(Position);
                VectorStack[address].CopyFrom(Vector);
                break;
            default:
                throw TextureStack();
        }
    }

    private static void Restore(int parameter)
    {
        switch (CurrentMode())
        {
            case ProjectionMode:
                Projection.CopyFrom(ProjectionStack);
                break;
            case PositionMode or PositionAndVectorMode:
                int address = parameter & 31;
                _isStackError |= address == 31;
                Position.CopyFrom(PositionStack[address]);
                Vector.CopyFrom(VectorStack[address]);
                break;
            default:
                throw TextureStack();
        }
    }

    private static NotSupportedException TextureStack()
    {
        return new NotSupportedException("The geometry engine used the texture matrix stack, which isn't supported.");
    }

    private static void Expand(byte command, ReadOnlySpan<int> m, Span<int> dst)
    {
        switch (command)
        {
            case MTX_LOAD_4x4 or MTX_MULT_4x4:
                m[..16].CopyTo(dst);
                break;
            case MTX_LOAD_4x3 or MTX_MULT_4x3:
                dst[0] = m[0]; dst[1] = m[1]; dst[2] = m[2]; dst[3] = 0;
                dst[4] = m[3]; dst[5] = m[4]; dst[6] = m[5]; dst[7] = 0;
                dst[8] = m[6]; dst[9] = m[7]; dst[10] = m[8]; dst[11] = 0;
                dst[12] = m[9]; dst[13] = m[10]; dst[14] = m[11]; dst[15] = One;
                break;
            case MTX_MULT_3x3:
                dst[0] = m[0]; dst[1] = m[1]; dst[2] = m[2]; dst[3] = 0;
                dst[4] = m[3]; dst[5] = m[4]; dst[6] = m[5]; dst[7] = 0;
                dst[8] = m[6]; dst[9] = m[7]; dst[10] = m[8]; dst[11] = 0;
                dst[12] = 0; dst[13] = 0; dst[14] = 0; dst[15] = One;
                break;
            case MTX_SCALE:
                dst.Clear();
                dst[0] = m[0]; dst[5] = m[1]; dst[10] = m[2]; dst[15] = One;
                break;
            default:
                dst.Clear();
                dst[0] = One; dst[5] = One; dst[10] = One;
                dst[12] = m[0]; dst[13] = m[1]; dst[14] = m[2]; dst[15] = One;
                break;
        }
    }

    private static void CheckInterrupt()
    {
        bool isRequested = _fifoIRQ switch
        {
            FIFOIRQLessThanHalfFull => FIFO.Count < FIFOSize / 2,
            FIFOIRQEmpty => FIFO.Count == 0,
            _ => false,
        };

        if (isRequested)
        {
            ARM9.IO.Interrupts.Raise(Interrupt.GeometryCommandFIFO);
        }
    }

    private static int[] CreateTable(bool parameters)
    {
        int[] table = new int[256];
        Array.Fill(table, -1);
        foreach (var (command, parameterCount, cycles) in ((int, int, int)[])[
            (0x00, 0, 1),
            (0x10, 1, 1), (0x11, 0, 17), (0x12, 1, 36), (0x13, 1, 17), (0x14, 1, 36), (0x15, 0, 19), (0x16, 16, 34),
            (0x17, 12, 30), (0x18, 16, 35), (0x19, 12, 31), (0x1A, 9, 28), (0x1B, 3, 22), (0x1C, 3, 22),
            (0x20, 1, 1), (0x21, 1, 9), (0x22, 1, 1), (0x23, 2, 9), (0x24, 1, 8), (0x25, 1, 8), (0x26, 1, 8),
            (0x27, 1, 8), (0x28, 1, 8), (0x29, 1, 1), (0x2A, 1, 1), (0x2B, 1, 1),
            (0x30, 1, 4), (0x31, 1, 4), (0x32, 1, 6), (0x33, 1, 1), (0x34, 32, 32),
            (0x40, 1, 1), (0x41, 0, 1), (0x50, 1, 392), (0x60, 1, 1), (0x70, 3, 103), (0x71, 2, 9), (0x72, 1, 5)])
        {
            table[command] = parameters ? parameterCount : cycles;
        }

        return table;
    }

    private static Matrix[] CreateStack() => [.. Enumerable.Range(0, 32).Select(_ => new Matrix())];

    private readonly record struct Entry(byte Command, uint Parameter, BattleSprite? Sprite);

    private sealed class Matrix
    {
        public readonly int[] Values = new int[16];

        public bool IsKnown { get; set; }

        public void Forget()
        {
            Array.Clear(Values);
            IsKnown = false;
        }

        public void CopyFrom(Matrix other)
        {
            other.Values.CopyTo(Values, 0);
            IsKnown = other.IsKnown;
        }

        /// <summary>把内部的 16 个定点元素拷贝到 <paramref name="destination"/>；未设置过的矩阵保持全 0。</summary>
        public void CopyTo(Span<int> destination) => Values.AsSpan().CopyTo(destination);

        private static readonly int[] IdentityValues = [One, 0, 0, 0, 0, One, 0, 0, 0, 0, One, 0, 0, 0, 0, One];

        public void LoadIdentity() => Load(IdentityValues);

        public void Load(ReadOnlySpan<int> values)
        {
            values.CopyTo(Values);
            IsKnown = true;
        }

        public void MultiplyBy(ReadOnlySpan<int> m)
        {
            Span<int> result = stackalloc int[16];
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    long sum = 0;
                    for (int k = 0; k < 4; k++)
                    {
                        sum += (long)m[(y * 4) + k] * Values[(k * 4) + x];
                    }

                    result[(y * 4) + x] = (int)(sum >> 12);
                }
            }

            result.CopyTo(Values);
        }
    }
}
