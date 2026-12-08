using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Windows.Forms;

internal struct DesktopAttachment
{
    internal IntPtr Parent, IconWindow;

    internal static DesktopAttachment Find()
    {
        IntPtr desktop = Native.FindWindow("Progman", null);
        if (desktop == IntPtr.Zero) return default(DesktopAttachment);
        IntPtr icons = Native.FindWindowEx(desktop, IntPtr.Zero, "SHELLDLL_DefView", null);
        bool raised = (Native.GetWindowLongPtr(desktop, -20).ToInt64() & 0x200000) != 0;
        if (raised && icons != IntPtr.Zero)
        {
            if (Native.FindWindowEx(desktop, IntPtr.Zero, "WorkerW", null) == IntPtr.Zero)
            {
                UIntPtr reply;
                Native.SendMessageTimeout(desktop, 0x052c, new IntPtr(13), new IntPtr(1), 2, 180, out reply);
            }
            return new DesktopAttachment { Parent = desktop, IconWindow = icons };
        }

        IntPtr wallpaper = IntPtr.Zero;
        Native.EnumWindows((hwnd, unused) =>
        {
            if (Native.FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero) return true;
            for (IntPtr worker = Native.FindWindowEx(IntPtr.Zero, hwnd, "WorkerW", null);
                worker != IntPtr.Zero; worker = Native.FindWindowEx(IntPtr.Zero, worker, "WorkerW", null))
            {
                if (!Native.IsWindowVisible(worker)) continue;
                wallpaper = worker;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return new DesktopAttachment { Parent = wallpaper };
    }
}

internal sealed class LayerPixels : IDisposable
{
    internal readonly IntPtr Dc, Pixels;
    internal readonly Graphics Canvas;
    private readonly IntPtr dib, previous;
    private readonly Bitmap bitmap;

    internal LayerPixels(Rectangle bounds)
    {
        try
        {
            Dc = Native.CreateCompatibleDC(IntPtr.Zero);
            if (Dc == IntPtr.Zero) throw new Win32Exception();
            var info = new Native.BitmapInfo
            {
                Size = 40, Width = bounds.Width, Height = -bounds.Height, Planes = 1, BitCount = 32
            };
            dib = Native.CreateDIBSection(Dc, ref info, 0, out Pixels, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero) throw new Win32Exception();
            previous = Native.SelectObject(Dc, dib);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1)) throw new Win32Exception();
            bitmap = new Bitmap(bounds.Width, bounds.Height, bounds.Width * 4, PixelFormat.Format32bppPArgb, Pixels);
            Canvas = Graphics.FromImage(bitmap);
            Canvas.SmoothingMode = SmoothingMode.AntiAlias;
            Canvas.TranslateTransform(-bounds.Left, -bounds.Top);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Canvas != null) Canvas.Dispose();
        if (bitmap != null) bitmap.Dispose();
        if (previous != IntPtr.Zero && previous != new IntPtr(-1)) Native.SelectObject(Dc, previous);
        if (dib != IntPtr.Zero) Native.DeleteObject(dib);
        if (Dc != IntPtr.Zero) Native.DeleteDC(Dc);
    }
}

internal sealed class DesktopSnowLayer : NativeWindow, IDisposable
{
    private const int ColorKey = 0x00ff00ff;
    private readonly DesktopAttachment desktop;
    private readonly Rectangle bounds;
    private readonly LayerPixels surface, weather;
    private readonly Stopwatch drawClock = Stopwatch.StartNew();
    private bool visible;
    private double nextWeatherFrame;
    private Rectangle previousFragments;

    internal DesktopSnowLayer(DesktopAttachment desktop, Rectangle bounds)
    {
        this.desktop = desktop;
        this.bounds = bounds;
        var position = new Native.Point(bounds.Left, bounds.Top);
        if (!Native.ScreenToClient(desktop.Parent, ref position)) throw new Win32Exception();

        CreateHandle(new CreateParams
        {
            Parent = desktop.Parent, Caption = "圣诞桌面飘雪层",
            X = position.X, Y = position.Y, Width = bounds.Width, Height = bounds.Height,
            Style = 0x40000000, ExStyle = 0x080800a0
        });
        try
        {
            // Explorer 的分层子窗口以颜色键合成。
            if (!Native.SetLayeredWindowAttributes(Handle, ColorKey, 255, 3)) throw new Win32Exception();
            surface = new LayerPixels(bounds);
            weather = new LayerPixels(bounds);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal bool Matches(DesktopAttachment other)
    {
        return Handle != IntPtr.Zero && Native.IsWindow(Handle) && desktop.Parent == other.Parent
            && desktop.IconWindow == other.IconWindow;
    }

    internal bool TryDraw(Snowfall snow, ScreenLayer layer, bool highFps, out bool refreshedWeatherDuringFall)
    {
        refreshedWeatherDuringFall = false;
        if (Handle == IntPtr.Zero || !Native.IsWindowVisible(visible ? Handle : desktop.Parent)) return false;
        double now = drawClock.Elapsed.TotalSeconds;
        Rectangle fragments = snow.DesktopFragmentBounds(layer);
        bool refreshWeather = highFps || !visible || now >= nextWeatherFrame;
        Rectangle motion = previousFragments.IsEmpty ? fragments
            : fragments.IsEmpty ? previousFragments : Rectangle.Union(previousFragments, fragments);
        previousFragments = fragments;

        // 先把掉落位置交给桌面合成器，再绘制本帧的整屏天气。
        if (visible && !motion.IsEmpty)
        {
            DrawMotion(snow, layer, motion, !fragments.IsEmpty);
            Present(motion);
            Native.GdiFlush();
        }

        if (refreshWeather)
        {
            const double interval = 1.0 / 30;
            nextWeatherFrame = (highFps ? now : Math.Max(nextWeatherFrame, now - interval)) + interval;
            weather.Canvas.Clear(Color.Transparent);
            snow.DrawDesktopEffects(weather.Canvas, layer, weather);
            ApplyColorKey(new Rectangle(0, 0, bounds.Width, bounds.Height), weather.Pixels);
            if (!fragments.IsEmpty) DrawMotion(snow, layer, fragments, true);
            if (!visible)
            {
                visible = Native.SetWindowPos(Handle, desktop.IconWindow, 0, 0, 0, 0, 0x253) && Native.IsWindowVisible(Handle);
                if (!visible) return false;
            }
            Present(bounds);
        }
        refreshedWeatherDuringFall = refreshWeather && !motion.IsEmpty;
        return true;
    }

    private void DrawMotion(Snowfall snow, ScreenLayer layer, Rectangle motion, bool hasFragments)
    {
        Rectangle local = motion;
        local.Offset(-bounds.Left, -bounds.Top);
        RestoreWeather(local);
        if (hasFragments)
        {
            snow.DrawDesktopFragments(surface.Canvas, layer);
            surface.Canvas.Flush(FlushIntention.Sync);
        }
        ApplyColorKey(local, surface.Pixels);
    }

    private void Present(Rectangle area)
    {
        area.Offset(-bounds.Left, -bounds.Top);
        var repaint = new Native.Rect { Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Bottom };
        Native.InvalidateRect(Handle, ref repaint, false);
        Native.UpdateWindow(Handle);
    }

    private unsafe void RestoreWeather(Rectangle local)
    {
        int stride = bounds.Width * sizeof(int);
        int rowBytes = local.Width * sizeof(int);
        int offset = local.Top * stride + local.Left * sizeof(int);
        byte* source = (byte*)weather.Pixels.ToPointer() + offset;
        byte* target = (byte*)surface.Pixels.ToPointer() + offset;
        if (rowBytes == stride)
        {
            long size = (long)rowBytes * local.Height;
            Buffer.MemoryCopy(source, target, size, size);
            return;
        }
        for (int y = 0; y < local.Height; y++)
            Buffer.MemoryCopy(source + y * stride, target + y * stride, rowBytes, rowBytes);
    }

    private unsafe void ApplyColorKey(Rectangle local, IntPtr source)
    {
        const ulong transparentPair = ((ulong)ColorKey << 32) | ColorKey;
        int stride = bounds.Width;
        int groupedWidth = local.Width & ~3;
        int offset = local.Top * stride + local.Left;
        int* input = (int*)source.ToPointer() + offset;
        int* output = (int*)surface.Pixels.ToPointer() + offset;
        for (int y = local.Top; y < local.Bottom; y++)
        {
            int x = 0;
            for (; x < groupedWidth; x += 4)
            {
                ulong* pair = (ulong*)(input + x);
                if ((pair[0] | pair[1]) == 0)
                {
                    ulong* pixels = (ulong*)(output + x);
                    pixels[0] = transparentPair;
                    pixels[1] = transparentPair;
                    continue;
                }
                output[x] = ToColorKey(input[x]);
                output[x + 1] = ToColorKey(input[x + 1]);
                output[x + 2] = ToColorKey(input[x + 2]);
                output[x + 3] = ToColorKey(input[x + 3]);
            }
            for (; x < local.Width; x++) output[x] = ToColorKey(input[x]);
            input += stride;
            output += stride;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ToColorKey(int color)
    {
        int alpha = (int)((uint)color >> 24);
        // 阈值与屏幕坐标无关，雪花跨过相邻像素时保留同样的轮廓。
        if (alpha < 48) return ColorKey;
        if (alpha == 255) return color;
        int tint = (255 - alpha) * 72 / 255;
        return (color & 0xffffff) + tint * 0x010101;
    }

    internal void Hide()
    {
        if (!visible) return;
        Native.ShowWindow(Handle, 0);
        visible = false;
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0xf && surface != null)
        {
            Native.Rect area;
            if (Native.GetUpdateRect(Handle, out area, false))
            {
                IntPtr target = Native.GetDC(Handle);
                if (target != IntPtr.Zero)
                {
                    Native.BitBlt(target, area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top,
                        surface.Dc, area.Left, area.Top, 0x00cc0020);
                    Native.ReleaseDC(Handle, target);
                }
            }
            Native.ValidateRect(Handle, IntPtr.Zero);
            message.Result = IntPtr.Zero;
            return;
        }
        if (message.Msg == 0x84) { message.Result = new IntPtr(-1); return; }
        if (message.Msg == 0x14) { message.Result = new IntPtr(1); return; }
        base.WndProc(ref message);
    }

    public void Dispose()
    {
        DestroyHandle();
        if (surface != null) surface.Dispose();
        if (weather != null) weather.Dispose();
    }
}
