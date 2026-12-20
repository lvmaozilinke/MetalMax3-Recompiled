namespace NTRModern;

internal sealed class Timers
{
    private const ushort CountUp = 1 << 2;
    private const ushort IRQEnable = 1 << 6;
    private const ushort Start = 1 << 7;

    private readonly Processor _processor;
    private readonly Interrupts _interrupts;
    private readonly Timer[] _all;

    public Timers(Processor processor, Interrupts interrupts)
    {
        _processor = processor;
        _interrupts = interrupts;
        _all = [new(this, 0), new(this, 1), new(this, 2), new(this, 3)];
    }

    public ushort ReadCounter(int timer) => _all[timer].Counter;

    public ushort ReadControl(int timer) => _all[timer].Control;

    public ushort ReadReload(int timer) => _all[timer].Reload;

    public void WriteReload(int timer, ushort value) => _all[timer].Reload = value;

    public void WriteControl(int timer, ushort value) => _all[timer].WriteControl(value);

    public void Reset()
    {
        foreach (var timer in _all)
        {
            timer.Reset();
        }
    }

    /// <summary>
    /// 读档后按恢复出来的计数器/控制字重排溢出事件:否则正在跑的定时器没有事件,
    /// 依赖定时器中断的逻辑(地图切换、战斗结算、声音驱动)会一直等下去。
    /// </summary>
    internal void RescheduleAfterLoad()
    {
        foreach (var timer in _all)
        {
            timer.RescheduleAfterLoad();
        }
    }

    private long Now => SystemClock.CyclesOf(_processor);

    private sealed class Timer
    {
        private readonly Timers _timers;
        private readonly int _index;
        private readonly SystemClock.Event _overflow;

        private ushort _counter;
        private long _zeroAt;

        public Timer(Timers timers, int index)
        {
            _timers = timers;
            _index = index;
            _overflow = SystemClock.CreateEvent(Overflow, "Timer.Overflow", arm9Only: timers._processor == Processor.ARM9);
        }

        public ushort Reload { get; set; }

        public ushort Control { get; private set; }

        public ushort Counter => IsClocked ? (ushort)((_timers.Now - _zeroAt) / CyclesPerTick) : _counter;

        private bool IsRunning => (Control & Start) != 0;

        private bool IsClocked => IsRunning && (Control & CountUp) == 0;

        /// <summary>
        /// 4 个分频档位各自“每个计数 tick 的模拟周期数”,已按 <c>SystemClock.BudgetScale</c> 放大。
        /// <para>
        /// 放大预算后,模拟时钟每真实秒推进 <c>scale</c> 倍的周期。硬件定时器如果仍按原版每 tick 2/128/512/2048 周期
        /// 计数,同一段“定时器时间”只花 1/<c>scale</c> 真实秒——挂在定时器中断上的逻辑（包含 ARM7 声音驱动的
        /// 音序步进）节奏就会快 <c>scale</c> 倍。把每 tick 的周期成本同步乘 <c>scale</c>,定时器计的就始终是
        /// <b>真实时间</b>:读 <see cref="Counter"/> 得到的毫秒数、以及所有由它换算出来的时长都与原版一致。
        /// </para>
        /// <para>
        /// 这是冷路径:只在 I/O 读计数、写控制、溢出重载时使用,不在逐指令热路径上。
        /// </para>
        /// </summary>
        private static readonly long[] ScaledTickCycles =
        [
            SystemClock.ScaleCycles(SystemClock.BusCycle << 0),
            SystemClock.ScaleCycles(SystemClock.BusCycle << 6),
            SystemClock.ScaleCycles(SystemClock.BusCycle << 8),
            SystemClock.ScaleCycles(SystemClock.BusCycle << 10),
        ];

        private long CyclesPerTick => ScaledTickCycles[Control & 3];

        /// <summary>读档后按当前计数器重排下一次溢出;保证定时器继续走动。</summary>
        public void RescheduleAfterLoad()
        {
            ushort counter = Counter;
            _counter = counter;
            long now = _timers.Now;
            _zeroAt = now - ((long)counter * CyclesPerTick);
            if (IsClocked)
            {
                long dueAt = _zeroAt + (0x10000L * CyclesPerTick);
                _overflow.ScheduleAt(Math.Max(dueAt, now + CyclesPerTick));
            }
        }

        public void WriteControl(ushort value)
        {
            ushort newControl = (ushort)(value & (_index == 0 ? 0x00C3 : 0x00C7));
            bool starts = !IsRunning && (newControl & Start) != 0;

            _counter = starts ? Reload : Counter;
            Control = newControl;

            if (IsClocked)
            {
                RunFrom(_counter, _timers.Now);
            }
            else
            {
                _overflow.Cancel();
            }
        }

        public void Reset()
        {
            (Reload, Control, _counter) = (0, 0, 0);
            _overflow.Cancel();
        }

        private void RunFrom(ushort counter, long startedAt)
        {
            _zeroAt = startedAt - (counter * CyclesPerTick);
            _overflow.ScheduleAt(_zeroAt + (0x10000 * CyclesPerTick));
        }

        private void Overflow(long overflowedAt)
        {
            if (IsClocked)
            {
                RunFrom(Reload, overflowedAt);
            }
            else
            {
                _counter = Reload;
            }

            if ((Control & IRQEnable) != 0)
            {
                _timers._interrupts.Raise((Interrupt)((uint)Interrupt.Timer0 << _index));
            }

            if (_index < 3)
            {
                _timers._all[_index + 1].CountOverflowBelow(overflowedAt);
            }
        }

        private void CountOverflowBelow(long overflowedAt)
        {
            if (IsRunning && (Control & CountUp) != 0 && ++_counter == 0)
            {
                Overflow(overflowedAt);
            }
        }
    }
}
