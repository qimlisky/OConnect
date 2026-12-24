using System.IO;
using System.Text.Json;
using System.Windows.Media;

namespace OConnect.Wpf.Themes;

/// <summary>WPF 专用强调色。Core 的 settings.json 与 WinUI 共用，不往里面塞 WPF 字段。</summary>
public static class AccentSettings
{
    private const string DefaultHex = "#2E7CF6";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private sealed class State
    {
        public string AccentColor { get; set; } = DefaultHex;
    }

    public static string Current { get; private set; } = DefaultHex;

    public static IReadOnlyList<AccentPreset> Presets { get; } = new[]
    {
        new AccentPreset("蓝", "#2E7CF6"),
        new AccentPreset("橙", "#FF6A00"),
        new AccentPreset("绿", "#22A06B"),
        new AccentPreset("紫", "#8B5CF6"),
        new AccentPreset("红", "#D64545"),
        new AccentPreset("青", "#0E9AA7"),
    };

    private static string FilePath => Path.Combine(
        OConnect.Core.Infrastructure.AppPaths.ConfigDirectory,
        "accent.json");

    static AccentSettings()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var state = JsonSerializer.Deserialize<State>(File.ReadAllText(FilePath), JsonOptions);
                if (TryParse(state?.AccentColor, out var color))
                {
                    Current = ToHex(color);
                }
            }
        }
        catch
        {
            Current = DefaultHex;
        }
    }

    public static void Set(string? hex)
    {
        if (!TryParse(hex, out var color))
        {
            return;
        }

        Current = ToHex(color);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(
                FilePath,
                JsonSerializer.Serialize(new State { AccentColor = Current }, JsonOptions));
        }
        catch
        {
            // 写配置失败不影响本次运行；下次启动回退到上次成功保存的颜色。
        }

        ThemeManager.ApplyAccent(Current);
    }

    public static bool TryParse(string? text, out Color color)
    {
        color = default;
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        if (!value.StartsWith('#'))
        {
            value = "#" + value;
        }

        if (value.Length == 7)
        {
            value = "#FF" + value[1..];
        }

        try
        {
            if (ColorConverter.ConvertFromString(value) is Color parsed)
            {
                color = Color.FromArgb(255, parsed.R, parsed.G, parsed.B);
                return true;
            }
        }
        catch
        {
            // 非法颜色按未设置处理
        }

        return false;
    }

    public static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    internal static Color Mix(Color from, Color to, double amount)
    {
        double t = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(
            255,
            (byte)Math.Round(from.R + (to.R - from.R) * t),
            (byte)Math.Round(from.G + (to.G - from.G) * t),
            (byte)Math.Round(from.B + (to.B - from.B) * t));
    }
}

/// <summary>设置页的强调色选项。Brush 直接给下拉项画色点。</summary>
public sealed class AccentPreset
{
    public AccentPreset(string name, string hex)
    {
        Name = name;
        Hex = hex;
        if (AccentSettings.TryParse(hex, out var color))
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            Brush = brush;
        }
        else
        {
            Brush = Brushes.Transparent;
        }
    }

    public string Name { get; }

    public string Hex { get; }

    public Brush Brush { get; }
}
