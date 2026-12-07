using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Accessibility;

/// <summary>在露出的桌面装饰上识别轻点和拖动，保留 Explorer 的图标与框选操作。</summary>
internal sealed class DesktopPlay : IDisposable
{
    private readonly Func<Point, bool> beginDrag, canBegin;
    private readonly Action<Point> dragTo;
    private readonly Action<bool> endAction;
    private Func<Point, bool> hitTree, hitIdleBall, beginDirectRoll;
    private Action shakeTree;
    private readonly MouseProc mouseProc;
    private static readonly uint OwnProcess = (uint)Process.GetCurrentProcess().Id;
    private IntPtr hook, foreground;
    private long armedAt;
    private bool allowTrayRestore, dragging, directRoll, commit, cancel, drain;
    private Point latest, delivered;
    private Task<bool> hoverQuery;
    private Point hoverPoint;
    private IntPtr hoverSurface;
    private long hoverAt;
    private Point treeDown;
    private long treeDownAt, treeUpAt;
    private Task<bool> treeDownBackground, treeUpBackground;
    private readonly Size dragArea = System.Windows.Forms.SystemInformation.DragSize;

    internal bool Active { get; private set; }
    internal bool DirectTreeHovered { get; private set; }
    internal bool DirectBallHovered { get; private set; }

    internal DesktopPlay(Func<Point, bool> beginDrag, Action<Point> dragTo, Action<bool> endAction,
        Func<Point, bool> canBegin = null)
    {
        this.beginDrag = beginDrag;
        this.dragTo = dragTo;
        this.endAction = endAction;
        this.canBegin = canBegin;
        mouseProc = OnMouse;
    }

    internal void SetDirectActions(Func<Point, bool> hitTree, Action shakeTree,
        Func<Point, bool> hitIdleBall, Func<Point, bool> beginDirectRoll)
    {
        this.hitTree = hitTree;
        this.shakeTree = shakeTree;
        this.hitIdleBall = hitIdleBall;
        this.beginDirectRoll = beginDirectRoll;
    }

    internal bool Arm()
    {
        if (Active || drain || !InstallHook()) return false;
        ResetDirect();
        foreground = Native.GetForegroundWindow();
        allowTrayRestore = foreground == IntPtr.Zero || IsTrayOrOwnWindow(foreground);
        armedAt = Stopwatch.GetTimestamp();
        GetAsyncKeyState(0x1b);
        Active = true;
        PreviewHover();
        return true;
    }

    private bool InstallHook()
    {
        if (hook == IntPtr.Zero) hook = SetWindowsHookEx(14, mouseProc, GetModuleHandle(null), 0);
        return hook != IntPtr.Zero;
    }

    private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        try
        {
            if (code >= 0 && HandleMouse(message.ToInt32(), data)) return new IntPtr(1);
        }
        catch (Exception) { if (Active) cancel = true; else ResetDirect(); }
        return CallNextHookEx(hook, code, message, data);
    }

    private bool HandleMouse(int id, IntPtr data)
    {
        if (drain && (id == 0x201 || id == 0x202))
        {
            drain = false;
            Unhook();
            return id == 0x202;
        }
        if (Active && dragging && id == 0x202)
        {
            latest = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4));
            commit = true;
            return true;
        }
        if (drain || cancel || commit) return false;
        if (!Active) return HandleDirectMouse(id, data);

        if (id == 0x201)
        {
            Point point = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4));
            IntPtr surface = WindowFromPoint(point);
            if (!IsDesktopSurface(surface)) cancel = true;
            else if (!dragging && !ModifiersDown() && (canBegin == null || canBegin(point))
                && ConfirmBackground(surface, point) && beginDrag(point))
            {
                dragging = true;
                latest = delivered = point;
                return true;
            }
        }
        else if (dragging && id == 0x200)
        {
            latest = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4));
        }
        else if (id == 0x204 || id == 0x207 || id == 0x20b) cancel = true;
        return false;
    }

    private bool HandleDirectMouse(int id, IntPtr data)
    {
        if (id != 0x201 && treeDownBackground == null) return false;
        Point point = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4));
        if (id == 0x201)
        {
            ResetDirect();
            if (OtherButtonsDown() || ModifiersDown()) return false;
            bool ball = hitIdleBall != null && hitIdleBall(point);
            if (!ball && (hitTree == null || !hitTree(point))) return false;
            IntPtr surface = WindowFromPoint(point);
            if (!IsDesktopSurface(surface)) return false;
            if (ball)
            {
                if (!ConfirmBackground(surface, point) || !beginDirectRoll(point)) return false;
                Active = dragging = directRoll = true;
                allowTrayRestore = false;
                foreground = Native.GetForegroundWindow();
                latest = delivered = point;
                GetAsyncKeyState(0x1b);
                return true;
            }
            treeDown = point;
            treeDownAt = Stopwatch.GetTimestamp();
            treeDownBackground = QueryBackground(surface, point);
        }
        else if (treeUpBackground == null)
        {
            if (LeftClickMoved(point) ||
                Stopwatch.GetTimestamp() - treeDownAt > Stopwatch.Frequency / 2 ||
                (id != 0x200 && id != 0x202))
                ResetDirect();
            else if (id == 0x202)
            {
                IntPtr surface = WindowFromPoint(point);
                if (!ModifiersDown() && hitTree(point) && IsDesktopSurface(surface))
                {
                    treeUpAt = Stopwatch.GetTimestamp();
                    treeUpBackground = QueryBackground(surface, point);
                }
                else ResetDirect();
            }
        }
        return false;
    }

    private bool LeftClickMoved(Point point)
    {
        return Math.Abs(point.X - treeDown.X) * 2 >= dragArea.Width ||
            Math.Abs(point.Y - treeDown.Y) * 2 >= dragArea.Height;
    }

    internal void Update(bool allowDirect = true)
    {
        if (!Active)
        {
            if (drain) return;
            if (allowDirect && hitTree != null) UpdateDirect();
            else if (hook != IntPtr.Zero) Cancel();
            return;
        }
        if (cancel || (directRoll && !allowDirect) ||
            (GetAsyncKeyState(0x1b) & 0x8001) != 0 || SwitchedToApplication())
        {
            Cancel();
            return;
        }
        if (dragging && latest != delivered) { delivered = latest; dragTo(delivered); }
        if (commit) Finish(true);
        else if (!dragging) PreviewHover();
    }

    internal void Cancel()
    {
        if (Active) Finish(false);
        else
        {
            ResetDirect();
            hoverQuery = null;
            if (!drain) Unhook();
        }
    }

    private void ResetDirect()
    {
        treeDownBackground = treeUpBackground = null;
        DirectTreeHovered = DirectBallHovered = false;
    }

    private static bool OtherButtonsDown()
    {
        return GetAsyncKeyState(0x02) < 0 || GetAsyncKeyState(0x04) < 0 ||
            GetAsyncKeyState(0x05) < 0 || GetAsyncKeyState(0x06) < 0;
    }

    private void UpdateDirect()
    {
        if (treeDownBackground != null)
        {
            long now = Stopwatch.GetTimestamp();
            Point currentPoint;
            if (ModifiersDown() || GetAsyncKeyState(0x1b) < 0 ||
                (treeUpBackground == null && GetCursorPos(out currentPoint) && LeftClickMoved(currentPoint)) ||
                (treeUpBackground == null ? now - treeDownAt > Stopwatch.Frequency / 2 :
                    now - treeUpAt > Stopwatch.Frequency / 4))
                ResetDirect();
            else if (treeUpBackground != null && treeUpBackground.IsCompleted && treeDownBackground.IsCompleted)
            {
                bool shake = IsConfirmed(treeDownBackground) && IsConfirmed(treeUpBackground)
                    && hitTree(treeDown) && IsDesktopSurface(WindowFromPoint(treeDown));
                ResetDirect();
                if (shake) shakeTree();
            }
            else return;
        }
        Point point;
        bool ball = false, tree = false;
        IntPtr surface = IntPtr.Zero;
        if (GetCursorPos(out point))
        {
            ball = hitIdleBall != null && hitIdleBall(point);
            tree = !ball && hitTree(point);
            if (ball || tree) surface = WindowFromPoint(point);
        }
        if (surface == IntPtr.Zero || !IsDesktopSurface(surface) || GetAsyncKeyState(1) < 0 ||
            OtherButtonsDown() || ModifiersDown() || !InstallHook())
        {
            DirectTreeHovered = DirectBallHovered = false;
            hoverQuery = null;
            Unhook();
            return;
        }
        if (hoverQuery != null && !hoverQuery.IsCompleted) return;
        bool samePoint = point == hoverPoint && surface == hoverSurface;
        bool confirmed = samePoint && IsConfirmed(hoverQuery);
        QueryBackground(surface, point);
        DirectBallHovered = ball && confirmed;
        DirectTreeHovered = tree && confirmed;
    }

    private static bool IsConfirmed(Task<bool> query)
    {
        return query != null && query.Status == TaskStatus.RanToCompletion && query.Result;
    }

    private void Finish(bool completed)
    {
        // 被钩子接管的按下不会设置系统异步按键状态，配对必须按实际鼠标消息判断。
        drain = dragging && !commit;
        Active = dragging = directRoll = commit = cancel = false;
        ResetDirect();
        hoverQuery = null;
        if (!drain) Unhook();
        endAction(completed);
    }

    private bool SwitchedToApplication()
    {
        IntPtr current = Native.GetForegroundWindow();
        if (current == IntPtr.Zero || current == foreground) return false;
        foreground = current;
        if (IsDesktopSurface(current) || IsTrayOrOwnWindow(current)) return false;
        bool restoring = allowTrayRestore && GetAsyncKeyState(0x12) >= 0
            && Stopwatch.GetTimestamp() - armedAt < Stopwatch.Frequency;
        allowTrayRestore = false;
        return !restoring;
    }

    private bool IsTrayOrOwnWindow(IntPtr window)
    {
        uint process;
        Native.GetWindowThreadProcessId(window, out process);
        if (process == OwnProcess) return true;
        string name = ClassOf(GetAncestor(window, 2));
        return name == "Shell_TrayWnd" || name == "Shell_SecondaryTrayWnd" || name == "NotifyIconOverflowWindow"
            || name == "TopLevelWindowForOverflowXamlIsland";
    }

    private static bool ModifiersDown()
    {
        return GetAsyncKeyState(0x10) < 0 || GetAsyncKeyState(0x11) < 0 || GetAsyncKeyState(0x12) < 0
            || GetAsyncKeyState(0x5b) < 0 || GetAsyncKeyState(0x5c) < 0;
    }

    private static string ClassOf(IntPtr window)
    {
        var name = new StringBuilder(96);
        return Native.GetClassName(window, name, name.Capacity) == 0 ? "" : name.ToString();
    }

    private static bool IsDesktopSurface(IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        IntPtr root = GetAncestor(window, 2);
        string host = ClassOf(root);
        if (host != "Progman" && host != "WorkerW") return false;
        if (window == root) return true;
        string leaf = ClassOf(window);
        if (leaf == "SysListView32" || leaf == "SHELLDLL_DefView" || leaf == "WorkerW") return true;
        uint process;
        Native.GetWindowThreadProcessId(window, out process);
        // 少数 Explorer 布局会在飘雪像素上返回本进程的桌面子窗口。
        return process == OwnProcess;
    }

    private void PreviewHover()
    {
        Point point;
        if (!GetCursorPos(out point) || (canBegin != null && !canBegin(point))) return;
        if (hoverQuery != null && !hoverQuery.IsCompleted) return;
        IntPtr surface = WindowFromPoint(point);
        if (IsDesktopSurface(surface)) QueryBackground(surface, point);
    }

    private Task<bool> QueryBackground(IntPtr surface, Point point)
    {
        long now = Stopwatch.GetTimestamp();
        if (hoverQuery != null && point == hoverPoint && surface == hoverSurface
            && now - hoverAt < Stopwatch.Frequency / 8) return hoverQuery;
        hoverAt = now;
        hoverPoint = point;
        hoverSurface = surface;
        hoverQuery = Task.Run(() => IsFreeDesktopPoint(surface, point));
        return hoverQuery;
    }

    private bool ConfirmBackground(IntPtr surface, Point point)
    {
        // 点击时优先复用刚刚对同一桌面位置的预查；超时则让原始点击照常传给系统。
        var query = QueryBackground(surface, point);
        return query.Wait(32) && query.Result;
    }

    private static bool IsFreeDesktopPoint(IntPtr surface, Point point)
    {
        IntPtr folder = Native.FindWindowEx(GetAncestor(surface, 2), IntPtr.Zero, "SHELLDLL_DefView", null);
        if (folder == IntPtr.Zero)
        {
            // 壁纸与图标位于不同 WorkerW 的 Explorer 布局。
            folder = Native.FindWindowEx(Native.FindWindow("Progman", null), IntPtr.Zero, "SHELLDLL_DefView", null);
            for (IntPtr worker = Native.FindWindowEx(IntPtr.Zero, IntPtr.Zero, "WorkerW", null);
                folder == IntPtr.Zero && worker != IntPtr.Zero;
                worker = Native.FindWindowEx(IntPtr.Zero, worker, "WorkerW", null))
                folder = Native.FindWindowEx(worker, IntPtr.Zero, "SHELLDLL_DefView", null);
        }
        IntPtr list = folder == IntPtr.Zero ? IntPtr.Zero : Native.FindWindowEx(folder, IntPtr.Zero, "SysListView32", null);
        if (list == IntPtr.Zero) return false;
        if (!Native.IsWindowVisible(list)) return true;
        return IsListBackground(list, point);
    }

    private static bool IsListBackground(IntPtr list, Point point)
    {
        IAccessible client = null;
        object hit = null;
        try
        {
            Guid iid = typeof(IAccessible).GUID;
            if (AccessibleObjectFromWindow(list, 0xfffffffc, ref iid, out client) != 0 || client == null) return false;
            hit = client.accHitTest(point.X, point.Y);
            return hit is int && (int)hit == 0;
        }
        catch (COMException) { return false; }
        catch (InvalidCastException) { return false; }
        finally
        {
            if (hit != null && !ReferenceEquals(hit, client) && Marshal.IsComObject(hit)) Marshal.ReleaseComObject(hit);
            if (client != null) Marshal.ReleaseComObject(client);
        }
    }

    private void Unhook()
    {
        if (hook == IntPtr.Zero) return;
        NativeUnhook(hook);
        hook = IntPtr.Zero;
    }

    public void Dispose()
    {
        Cancel();
        Unhook();
        drain = false;
    }

    private delegate IntPtr MouseProc(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SetWindowsHookEx(int id, MouseProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll", EntryPoint = "UnhookWindowsHookEx")] private static extern bool NativeUnhook(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("oleacc.dll")] private static extern int AccessibleObjectFromWindow(IntPtr window, uint objectId,
        ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IAccessible client);
}
