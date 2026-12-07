using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

internal sealed class FrameTimer : NativeWindow, IDisposable
{
    private const int FrameMessage = 0x8001;
    private const int CompositionTimingSize = 292;
    private readonly System.Windows.Forms.Timer normal = new System.Windows.Forms.Timer();
    private readonly EventWaitHandle deadline;
    private readonly ManualResetEvent shutdown;
    private readonly Thread clock;
    private readonly object timingLock = new object();
    private int interval = 30;
    private long framePeriod, nextFrame, nextSync, postedFrame;
    private bool precise;

    internal bool Enabled { get; private set; }
    internal long FrameTime { get; private set; }
    internal event EventHandler Tick;

    internal FrameTimer()
    {
        normal.Tick += OnTick;
        IntPtr handle = CreateWaitableTimerEx(IntPtr.Zero, null, 2, 0x100002);
        if (handle == IntPtr.Zero) return;
        deadline = new EventWaitHandle(false, EventResetMode.AutoReset);
        deadline.SafeWaitHandle = new SafeWaitHandle(handle, true);
        CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
        shutdown = new ManualResetEvent(false);
        clock = new Thread(WaitForFrames) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        clock.Start();
    }

    internal int Interval
    {
        get { return interval; }
        set
        {
            if (interval == value) return;
            interval = value;
            if (Enabled) Start();
        }
    }

    internal void Start()
    {
        Stop();
        Enabled = true;
        if (deadline != null && interval == 16)
        {
            lock (timingLock)
            {
                long now = Stopwatch.GetTimestamp();
                framePeriod = Stopwatch.Frequency / 60;
                nextFrame = now + framePeriod;
                AlignToDisplay(now, now + framePeriod / 2);
                precise = Arm();
            }
        }
        if (precise) return;
        normal.Interval = interval;
        normal.Start();
    }

    internal void Stop()
    {
        Enabled = false;
        normal.Stop();
        lock (timingLock)
        {
            if (!precise) return;
            precise = false;
            if (postedFrame != 0) postedFrame = -1;
            CancelWaitableTimer(deadline.SafeWaitHandle);
        }
    }

    private void AlignToDisplay(long now, long earliest)
    {
        nextSync = now + Stopwatch.Frequency / 2;
        var timing = new CompositionTiming { Size = CompositionTimingSize };
        if (DwmGetCompositionTimingInfo(IntPtr.Zero, ref timing) != 0 || timing.VBlank <= 0
            || timing.Period < Stopwatch.Frequency / 1000 || timing.Period > Stopwatch.Frequency / 20)
            return;

        // 在一次扫描结束后绘制，让雪块赶上下一次合成。
        long offset = (timing.VBlank + timing.Period / 8 - earliest) % timing.Period;
        nextFrame = earliest + (offset < 0 ? offset + timing.Period : offset);
        long minPeriod = Stopwatch.Frequency / 125;
        framePeriod = timing.Period * Math.Max(1, (minPeriod + timing.Period - 1) / timing.Period);
    }

    private bool Arm()
    {
        long ticks = Math.Max(1, nextFrame - Stopwatch.GetTimestamp());
        long due = -Math.Max(1, ticks * 10000000 / Stopwatch.Frequency);
        return SetWaitableTimer(deadline.SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
    }

    private void WaitForFrames()
    {
        var handles = new WaitHandle[] { shutdown, deadline };
        while (WaitHandle.WaitAny(handles) == 1) OnDeadline();
    }

    private void OnDeadline()
    {
        lock (timingLock)
        {
            if (!precise) return;
            long now = Stopwatch.GetTimestamp();
            if (now >= nextFrame)
            {
                long frame = now - (now - nextFrame) % framePeriod;
                nextFrame = frame + framePeriod;
                if (now >= nextSync) AlignToDisplay(now, Math.Max(now + 1, frame + framePeriod / 2));
                // 绘制超时只跳过过期画面，保留下一个刷新时刻。
                if (postedFrame == 0 && PostMessage(Handle, FrameMessage, IntPtr.Zero, IntPtr.Zero))
                    postedFrame = frame;
            }
            Arm();
        }
    }

    private void OnTick(object sender, EventArgs args)
    {
        if (Tick != null) Tick(this, EventArgs.Empty);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg != FrameMessage) { base.WndProc(ref message); return; }
        lock (timingLock) FrameTime = precise && postedFrame > 0 ? postedFrame : 0;
        try { if (FrameTime != 0) OnTick(this, EventArgs.Empty); }
        finally
        {
            FrameTime = 0;
            lock (timingLock) postedFrame = 0;
        }
    }

    public void Dispose()
    {
        Stop();
        normal.Dispose();
        if (clock != null)
        {
            shutdown.Set();
            clock.Join();
            shutdown.Dispose();
            deadline.Dispose();
        }
        if (Handle != IntPtr.Zero) DestroyHandle();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerEx(IntPtr attributes, string name, uint flags, uint access);
    [DllImport("kernel32.dll")]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, IntPtr callback, IntPtr data, bool resume);
    [DllImport("kernel32.dll")]
    private static extern bool CancelWaitableTimer(SafeWaitHandle timer);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    // DWM 要求传入完整结构的字节数，这里只读取刷新周期和相位。
    [StructLayout(LayoutKind.Explicit, Size = CompositionTimingSize)]
    private struct CompositionTiming
    {
        [FieldOffset(0)] internal uint Size;
        [FieldOffset(12)] internal long Period;
        [FieldOffset(28)] internal long VBlank;
    }
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetCompositionTimingInfo(IntPtr window, ref CompositionTiming timing);
}
