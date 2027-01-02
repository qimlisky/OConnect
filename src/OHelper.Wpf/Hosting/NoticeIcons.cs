using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OHelper.Wpf.Hosting;

/// <summary>
/// 通知图标的瘦身 + 去重。
///
/// <para>手机推来的 <c>largeIconByteStr</c> 是原始 PNG，几百 KB 的图不少见；
/// 通知中心现在最多保留 3000 条（含启动加载的加密记录），每条都挂着各自的 byte[]，光是图标就能吃掉几十 MB。
/// 而我们实际只按 20~34 DIP 画（96px 解码已经够清晰）。</para>
///
/// <para>做法：按「应用」缓存一份缩到 96px 的 PNG，同一个应用的 3000 条通知共享同一个
/// byte[]；原图超过 8KB 的先解码、等比缩小再重编码，通常从几百 KB 降到几 KB。</para>
///
/// <para>线程：调用点在网络线程上也安全 —— BitmapFrame/TransformedBitmap 都是 Freezable，
/// 冻结后可以跨线程，编码器只做纯内存操作。任何一步失败都退回原字节，宁可费内存不能丢图标。</para>
/// </summary>
internal static class NoticeIcons
{
    private const int MaxApps = 256;
    private const int MaxSidePx = 96;
    private const int KeepRawBytes = 8 * 1024;

    private static readonly Dictionary<string, byte[]> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    /// <summary>同一个应用复用一份图标字节；拿不到就原样返回。</summary>
    public static byte[]? Slim(string? appKey, byte[]? bytes)
    {
        if (bytes is not { Length: > 0 })
        {
            return null;
        }

        var key = string.IsNullOrWhiteSpace(appKey) ? "#unknown" : appKey.Trim();

        lock (Gate)
        {
            if (Cache.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var slim = Shrink(bytes);

        lock (Gate)
        {
            if (Cache.Count >= MaxApps)
            {
                Cache.Clear();
            }

            Cache[key] = slim;
        }

        return slim;
    }

    private static byte[] Shrink(byte[] bytes)
    {
        // 本来就小：不折腾，直接共享这一份
        if (bytes.Length <= KeepRawBytes)
        {
            return bytes;
        }

        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            var frame = BitmapFrame.Create(
                input,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);

            var longest = Math.Max(frame.PixelWidth, frame.PixelHeight);
            BitmapSource source = frame;
            if (longest > MaxSidePx)
            {
                var scale = (double)MaxSidePx / longest;
                var resized = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
                resized.Freeze();
                source = resized;
            }

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));

            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }
        catch
        {
            // 解不了/编不了就用原图，功能优先
            return bytes;
        }
    }
}
