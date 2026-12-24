using System.Windows;
using System.Windows.Media;

namespace OConnect.Wpf.Themes;

/// <summary>
/// 深浅色切换。做法：合并字典里始终只有一个 Palette.*.xaml，
/// 切换时把它整块换掉，其他字典（Typography / Controls）不动 ——
/// 它们内部全是 DynamicResource，换完自动重取色，不需要重建控件。
/// </summary>
public static class ThemeManager
{
    private const string Marker = "Palette.";

    // 用 pack URI 而不是相对路径：运行时 new ResourceDictionary{Source=...} 对着相对路径
    // 解析时基准是「当前程序集」，但写成 pack://application 明确无歧义，换 AssemblyName 也不会断。
    private static readonly Uri DarkUri = new("pack://application:,,,/Themes/Palette.Dark.xaml");
    private static readonly Uri LightUri = new("pack://application:,,,/Themes/Palette.Light.xaml");

    public static bool IsDark { get; private set; } = false;

    /// <summary>主题变化后触发；窗口用它去同步 DWM 的深色标题栏。</summary>
    public static event Action? ThemeChanged;

    public static void Apply(bool dark)
    {
        var md = Application.Current?.Resources.MergedDictionaries;
        if (md is null) return;

        var palette = new ResourceDictionary { Source = dark ? DarkUri : LightUri };
        var existing = md.FirstOrDefault(d =>
            d.Source is not null && d.Source.OriginalString.Contains(Marker, StringComparison.Ordinal));

        if (existing is not null)
        {
            md[md.IndexOf(existing)] = palette;
        }
        else
        {
            md.Insert(0, palette);
        }

        IsDark = dark;
        ApplyAccent(AccentSettings.Current);
        ThemeChanged?.Invoke();
    }

    /// <summary>把强调色及其 hover/pressed/soft 变体写进应用资源，覆盖调色板里的默认蓝色。</summary>
    public static void ApplyAccent(string? hex)
    {
        if (Application.Current is null || !AccentSettings.TryParse(hex, out var accent))
        {
            return;
        }

        var hover = AccentSettings.Mix(accent, Colors.White, 0.14);
        var pressed = AccentSettings.Mix(accent, Colors.Black, 0.14);
        var soft = Color.FromArgb(0x1F, accent.R, accent.G, accent.B);
        var softHover = Color.FromArgb(0x33, accent.R, accent.G, accent.B);

        SetBrush("AccentBrush", accent);
        SetBrush("AccentHoverBrush", hover);
        SetBrush("AccentPressedBrush", pressed);
        SetBrush("AccentSoftBrush", soft);
        SetBrush("AccentSoftHoverBrush", softHover);
    }

    private static void SetBrush(string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Application.Current!.Resources[key] = brush;
    }

    public static void Toggle() => Apply(!IsDark);

    /// <summary>把配置里的 System / Light / Dark 解析成实际深浅；System 读 Windows 的应用主题。</summary>
    public static bool ResolveDark(string? theme) => theme switch
    {
        "Dark" => true,
        "Light" => false,
        _ => IsSystemDark(),
    };

    private static bool IsSystemDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch
        {
            return false;
        }
    }
}
