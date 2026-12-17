using System;
using System.Runtime.InteropServices;
using System.Text;

namespace OConnect.Wpf.Interop;

/// <summary>
/// 「现在是不是全屏」（玩游戏 / 放 PPT / 全屏视频）—— 用于「全屏时不弹通知」。
///
/// <para>主判据是系统的 <c>SHQueryUserNotificationState</c>：它就是 Windows 自己用来决定
/// 「要不要打扰用户」的那个接口，全屏独占游戏、演示模式都覆盖得到。</para>
///
/// <para>兜底判据是「前台窗口铺满了它所在的显示器」：有些游戏是无边框全屏（borderless），
/// 系统状态可能仍报 ACCEPTS_NOTIFICATIONS，这时只能看窗口矩形。</para>
/// </summary>
internal static class FullScreenDetector
{
    // SHQueryUserNotificationState 的返回值（shellapi.h）
    private const int QunsNotPresent = 1;
    private const int QunsBusy = 2;                 // 有全屏程序在跑，或开了演示设置
    private const int QunsRunningD3DFullScreen = 3; // 全屏独占 D3D（游戏）
    private const int QunsPresentationMode = 4;
    private const int QunsAcceptsNotifications = 5;
    private const int QunsQuietTime = 6;

    private const uint MonitorDefaultToNearest = 2;

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder className, int maxCount);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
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
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    /// <summary>
    /// 当前是否处于「全屏 / 演示 / 忙碌」状态。
    /// 出错一律返回 <c>false</c>：宁可多弹一次通知，也不能因为探测失败把通知全吞掉。
    /// </summary>
    public static bool IsFullScreen()
    {
        try
        {
            if (SHQueryUserNotificationState(out var state) == 0)
            {
                if (state is QunsRunningD3DFullScreen or QunsBusy or QunsPresentationMode or QunsQuietTime)
                {
                    return true;
                }

                if (state is QunsNotPresent or QunsAcceptsNotifications)
                {
                    return false;
                }
            }
        }
        catch (Exception)
        {
            // 老系统 / 被拦截：走到下面的矩形兜底
        }

        return IsForegroundWindowFullScreen();
    }

    /// <summary>前台窗口是否铺满了它所在的显示器（无边框全屏就是这种形态）。</summary>
    private static bool IsForegroundWindowFullScreen()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        // 自己的窗口当然不算「用户在玩游戏」。
        _ = GetWindowThreadProcessId(hwnd, out var processId);
        if (processId == (uint)Environment.ProcessId)
        {
            return false;
        }

        // 桌面 / 任务栏 / 开始菜单这类外壳窗口不是全屏应用。
        var className = new StringBuilder(64);
        if (GetClassName(hwnd, className, className.Capacity) > 0)
        {
            var cls = className.ToString();
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "Windows.UI.Core.CoreWindow" or "ForegroundStaging")
            {
                return false;
            }
        }

        if (!GetWindowRect(hwnd, out var window))
        {
            return false;
        }

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return false;
        }

        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        // 允许 2px 误差：有些游戏窗口比屏幕大 1~2px，有的贴着任务栏自动隐藏后的边界。
        const int tolerance = 2;
        return window.Left <= info.Monitor.Left + tolerance
               && window.Top <= info.Monitor.Top + tolerance
               && window.Right >= info.Monitor.Right - tolerance
               && window.Bottom >= info.Monitor.Bottom - tolerance;
    }
}