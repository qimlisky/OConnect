using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace OConnect.Wpf.Interop;

/// <summary>
/// 窗口外观相关的小工具：圆角、深色标题栏（任务栏/Alt+Tab 预览也跟着变）。
///
/// 全部走 DWM 属性，失败一律静默返回 —— Windows 10 不认这几个属性，
/// 但它返回错误码而不是崩，所以没写版本判断，只吞掉返回值。
/// </summary>
internal static class WindowEffects
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;

    private enum CornerPreference
    {
        Default = 0,
        DoNotRound = 1,
        Round = 2,
        RoundSmall = 3
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>窗口句柄就绪后调一次：圆角 + 按当前主题设深色标题栏。</summary>
    public static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        var round = (int)CornerPreference.Round;
        DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));

        ApplyTheme(window);
    }

    /// <summary>切换深浅色后调一次。</summary>
    public static void ApplyTheme(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        var dark = Themes.ThemeManager.IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
    }
}
