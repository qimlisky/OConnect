using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OConnect.Wpf.Views;

/// <summary>
/// 手机通知里的应用图标字节（PNG）→ ImageSource。
/// 手机推的 headerView.smallIconByteStr 本来就是 PNG；解码失败/为空时返回 null，
/// 页面上露出的兜底气泡图标继续显示。
///
/// 列表滚动时同一个应用图标会被反复绑定，这里按内容哈希缓存解码结果；
/// 解码同时限宽 96px（不是 48）：图标在浮层里按 34 DIP 画，125% 缩放要 42.5 个物理像素，
/// 只解 48 的话等于放大一次，图标边缘发毛。96 在 200% 缩放下也不用拉伸。
/// </summary>
public sealed class NotificationIconConverter : IValueConverter
{
    // 200 条通知 + 图标按应用共享（见 Hosting/NoticeIcons），实际唯一图标一般十几个；
    // 上限只防极端情况，128 × 96px ≈ 4.5MB，超了整表清空重解。
    private const int MaxCache = 128;
    private const int DecodeWidth = 96;

    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        Decode(value as byte[])!;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    /// <summary>给通知列表的 ImageBrush 和浮层的 Image 共用。</summary>
    public static ImageSource? Decode(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 })
        {
            return null;
        }

        string key;
        try
        {
            // 注意要写全 System.Convert：这个类自己有一个 Convert 方法（IValueConverter 要求的），
            // 直接写 Convert.ToHexString 会被解析成那个方法，编译报 CS0119。
            key = System.Convert.ToHexString(SHA1.HashData(bytes))[..16];
        }
        catch
        {
            return DecodeCore(bytes);
        }

        lock (Gate)
        {
            if (Cache.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var image = DecodeCore(bytes);

        lock (Gate)
        {
            if (Cache.Count >= MaxCache)
            {
                Cache.Clear();
            }

            Cache[key] = image;
        }

        return image;
    }

    private static ImageSource? DecodeCore(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.StreamSource = stream;
            image.DecodePixelWidth = DecodeWidth;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }
}
