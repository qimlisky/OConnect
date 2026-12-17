using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace OConnect.Wpf.Interop;

/// <summary>
/// 把次级窗口真正拎到最前（原版 winui3APP/Interop/WindowFront.cs 的 WPF 版）。
/// WPF 的 Activate 只保证可见，不保证置前；托盘唤出的窗口可能被主窗口盖住。
/// </summary>
internal static class WindowFront
{
    private const int SwRestore = 9;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpShowWindow = 0x0040;

    public static void BringToFront(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, SwRestore);
            }

            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
            SetForegroundWindow(hwnd);
            SetActiveWindow(hwnd);
        }
        catch
        {
            // 抢前台失败不影响窗口内容显示
        }
    }

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr hWnd);
}
