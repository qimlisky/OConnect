using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace OConnect.Wpf.Views;

/// <summary>
/// 菜单项名字 → Arke 图标几何（资源键在 Themes/ArkeIcons.xaml）。
/// 只给左栏用：列表里的文件图标仍走 <see cref="FileIconConverter"/>（官方 PNG）。
/// </summary>
public sealed class ArkeIconConverter : IValueConverter
{
    private static readonly Dictionary<string, string> ByName = new(StringComparer.Ordinal)
    {
        ["图片"] = "Ic.Image",
        ["下载文件夹"] = "Ic.Download",
        ["目录"] = "Ic.Folder",
        ["回收站"] = "Ic.Trash",
        ["最近文件"] = "Ic.Clock",
        ["压缩包"] = "Ic.Zip",
    };

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var name = value as string;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        if (!ByName.TryGetValue(name, out var key))
        {
            key = name.Contains("压缩", StringComparison.Ordinal) ? "Ic.Zip" : "Ic.Folder";
        }

        return Application.Current?.TryFindResource(key) as Geometry;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}