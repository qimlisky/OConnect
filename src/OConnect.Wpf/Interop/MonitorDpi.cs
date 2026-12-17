using System.Runtime.InteropServices;
using System.Windows;

namespace OConnect.Wpf.Interop;

/// <summary>
/// 按「显示器自己的」DPI 取工作区。
///
/// 为什么不用 <see cref="SystemParameters.WorkArea"/>：它只认主屏 + 系统 DPI。
/// 主屏设在 125% 时它返回的是「系统 DPI 下的像素数」，而 WPF 的 DIP 是按窗口所在
/// 显示器的 DPI 换算的，两边一错位，窗口坐标就落在半像素上 —— 边框、小字全发虚，
/// 面板也会贴不住屏幕右下角。
///
/// 统一口径：<c>GetMonitorInfo</c> 拿物理像素的工作区，<c>GetDpiForMonitor</c> 拿这台
/// 显示器的缩放，除以缩放得到 DIP。PerMonitorV2 下每个窗口按自己那台显示器算。
/// </summary>
internal static class MonitorDpi
{
    private const uint MonitorDefaultToNull = 0;
    private const uint MonitorDefaultToPrimary = 1;
    private const uint MonitorDefaultToNearest = 2;
    private const uint MdtEffectiveDpi = 0;

    public static IntPtr Primary()
    {
        // 主屏左上角一定落在主屏范围内，用 (0,0) 兜底取主屏最稳
        var monitor = MonitorFromPoint(new NativePoint { X = 0, Y = 0 }, MonitorDefaultToPrimary);
        return monitor != IntPtr.Zero ? monitor : MonitorFromPoint(new NativePoint(), MonitorDefaultToNull);
    }

    public static IntPtr FromWindow(IntPtr hwnd)
        => hwnd == IntPtr.Zero
            ? Primary()
            : MonitorFromWindow(hwnd, MonitorDefaultToNearest);

    /// <summary>这台显示器的缩放系数（125% → 1.25）。拿不到就当 100%。</summary>
    public static double ScaleOf(IntPtr monitor)
    {
        if (monitor != IntPtr.Zero
            && GetDpiForMonitor(monitor, MdtEffectiveDpi, out var dpiX, out _) == 0
            && dpiX >= 48)
        {
            return dpiX / 96.0;
        }

        return 1.0;
    }

    /// <summary>显示器的物理像素工作区（已排除任务栏）。取不到时按系统值兜底。</summary>
    public static Rect WorkAreaPx(IntPtr monitor)
    {
        if (!TryWorkAreaPx(monitor, out var px))
        {
            // 取不到就把系统值（DIP）原样当像素退回：位置会差一点，但不至于崩
            return SystemParameters.WorkArea;
        }

        return px;
    }

    /// <summary>显示器的 DIP 工作区：给 WPF 的 Left/Top/Width/Height 直接用。</summary>
    public static Rect WorkAreaDip(IntPtr monitor)
    {
        if (!TryWorkAreaPx(monitor, out var px))
        {
            return SystemParameters.WorkArea;
        }

        var scale = ScaleOf(monitor);
        return new Rect(px.X / scale, px.Y / scale, px.Width / scale, px.Height / scale);
    }

    private static bool TryWorkAreaPx(IntPtr monitor, out Rect px)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref info))
        {
            px = default;
            return false;
        }

        var r = info.Work;
        px = new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        return true;
    }

    public static Rect PrimaryWorkAreaDip() => WorkAreaDip(Primary());

    public static Rect PrimaryWorkAreaPx() => WorkAreaPx(Primary());

    /// <summary>窗口所在显示器的工作区（DIP）：投屏窗口这类可拖到副屏的窗口用它。</summary>
    public static Rect WorkAreaDipForWindow(IntPtr hwnd) => WorkAreaDip(FromWindow(hwnd));

    /// <summary>把 DIP 长度对齐到整像素：1px 边框和小字号在 125% 下半像素会糊。</summary>
    public static double SnapToPixel(double dip, double scale)
        => scale <= 0 ? dip : Math.Round(dip * scale) / scale;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public int Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, uint dpiType, out uint dpiX, out uint dpiY);
}
