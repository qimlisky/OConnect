using System.Globalization;
using System.Windows.Data;

namespace OHelper.Wpf.Views;

/// <summary>
/// 把页面实际高度减去固定预留值，用来限制顶部配置区的最大高度。
/// 通知设置/应用过滤展开后在该区域内滚动，避免把下方通知列表整个挤出窗口。
/// </summary>
public sealed class ViewportMaxHeightConverter : IValueConverter
{
    public double ReservedHeight { get; set; } = 280;

    public double Minimum { get; set; } = 220;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is double height && !double.IsNaN(height) && height > 0)
        {
            return Math.Max(Minimum, height - ReservedHeight);
        }

        return 360d;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
