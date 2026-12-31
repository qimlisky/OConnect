using System.Globalization;
using System.Windows.Data;
using OHelper.Core.Infrastructure;

namespace OHelper.Wpf.Hosting;

/// <summary>日志级别 → 原版那种全大写短标签（INFO / WARN / ERROR / DEBUG）。</summary>
public sealed class LogLevelTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is LogLevel level ? level.ToString().ToUpperInvariant() : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
