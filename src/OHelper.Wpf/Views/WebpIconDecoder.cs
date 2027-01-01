using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FFmpeg.AutoGen;

namespace OHelper.Wpf.Views;

/// <summary>
/// 手机应用图标是 WebP 裸 base64；WPF 的 WIC 在这台机器上没有 WebP 解码器，
/// 和 WinUI 一样走 FFmpeg 的 libavcodec webp 解码器，再写进 WPF WriteableBitmap。
/// </summary>
internal static unsafe class WebpIconDecoder
{
    private static readonly object NativeLock = new();
    private static bool _nativeReady;
    private static string? _nativeError;
    private static readonly Dictionary<string, BitmapSource?> Cache = new();

    /// <summary>手机应用图标只按 28~44 DIP 画，原图常是 512×512（1MB 一帧），这里统一缩到 64px。</summary>
    private const int MaxIconSide = 64;
    private const int MaxBase64Length = 4 * 1024 * 1024;
    private const int MaxWebpBytes = 3 * 1024 * 1024;
    private const int MaxDecodedSide = 2048;
    private const long MaxDecodedPixels = 4_000_000;

    public static BitmapSource? ToBitmap(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
        {
            return null;
        }

        if (base64.Length > MaxBase64Length)
        {
            _nativeError = $"图标 base64 超过上限（{base64.Length} 字符）";
            return null;
        }

        lock (Cache)
        {
            if (Cache.TryGetValue(base64, out var cached))
            {
                return cached;
            }
        }

        BitmapSource? bitmap = null;
        try
        {
            var bytes = Convert.FromBase64String(base64);
            if (bytes.Length > MaxWebpBytes)
            {
                _nativeError = $"WebP 体积超过上限（{bytes.Length} 字节）";
                return null;
            }

            var bgra = DecodeToBgra(bytes, out var width, out var height);
            if (bgra is not null && width > 1 && height > 1)
            {
                var longest = Math.Max(width, height);
                if (longest > MaxIconSide)
                {
                    var scale = (double)MaxIconSide / longest;
                    var tw = Math.Max(1, (int)Math.Round(width * scale));
                    var th = Math.Max(1, (int)Math.Round(height * scale));
                    bgra = Downscale(bgra, width, height, tw, th);
                    width = tw;
                    height = th;
                }

                var writeable = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                writeable.WritePixels(new Int32Rect(0, 0, width, height), bgra, width * 4, 0);
                writeable.Freeze();
                bitmap = writeable;
            }
        }
        catch (Exception ex)
        {
            _nativeError = $"{ex.GetType().Name}: {ex.Message}";
        }

        // 缓存以 base64 为 key，理论上每个应用一条；上限只防异常输入把缓存撑大。
        lock (Cache)
        {
            if (Cache.Count >= 128)
            {
                Cache.Clear();
            }

            Cache[base64] = bitmap;
        }

        return bitmap;
    }

    /// <summary>
    /// BGRA 双线性缩小。WPF 的 TransformedBitmap 会一直攥着原图，达不到省内存的目的，
    /// 所以在这里自己采一遍：目标只是 64px 的小图标，代价可以忽略。
    /// </summary>
    private static unsafe byte[] Downscale(byte[] source, int sourceWidth, int sourceHeight, int width, int height)
    {
        var target = new byte[width * height * 4];
        fixed (byte* src = source)
        fixed (byte* dst = target)
        {
            for (var y = 0; y < height; y++)
            {
                var sy = (y + 0.5) * sourceHeight / height - 0.5;
                if (sy < 0) sy = 0;
                var y0 = (int)sy;
                var y1 = y0 + 1 < sourceHeight ? y0 + 1 : sourceHeight - 1;
                var fy = sy - y0;

                for (var x = 0; x < width; x++)
                {
                    var sx = (x + 0.5) * sourceWidth / width - 0.5;
                    if (sx < 0) sx = 0;
                    var x0 = (int)sx;
                    var x1 = x0 + 1 < sourceWidth ? x0 + 1 : sourceWidth - 1;
                    var fx = sx - x0;

                    var i00 = (y0 * sourceWidth + x0) * 4;
                    var i10 = (y0 * sourceWidth + x1) * 4;
                    var i01 = (y1 * sourceWidth + x0) * 4;
                    var i11 = (y1 * sourceWidth + x1) * 4;

                    for (var c = 0; c < 4; c++)
                    {
                        var top = src[i00 + c] * (1 - fx) + src[i10 + c] * fx;
                        var bottom = src[i01 + c] * (1 - fx) + src[i11 + c] * fx;
                        dst[(y * width + x) * 4 + c] = (byte)(top * (1 - fy) + bottom * fy);
                    }
                }
            }
        }

        return target;
    }

    private static byte[]? DecodeToBgra(byte[] webp, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (webp.Length == 0 || webp.Length > MaxWebpBytes || !EnsureNative())
        {
            if (webp.Length > MaxWebpBytes)
            {
                _nativeError = $"WebP 体积超过上限（{webp.Length} 字节）";
            }

            return null;
        }

        AVCodec* codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_WEBP);
        if (codec == null)
        {
            _nativeError = "libavcodec 里没有 webp 解码器";
            return null;
        }

        AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
        AVPacket* packet = ffmpeg.av_packet_alloc();
        AVFrame* frame = ffmpeg.av_frame_alloc();
        SwsContext* sws = null;

        try
        {
            if (ctx == null || packet == null || frame == null)
            {
                return null;
            }

            var ret = ffmpeg.avcodec_open2(ctx, codec, null);
            if (ret < 0)
            {
                return null;
            }

            ret = ffmpeg.av_new_packet(packet, webp.Length);
            if (ret < 0)
            {
                return null;
            }

            Marshal.Copy(webp, 0, new IntPtr(packet->data), webp.Length);
            packet->size = webp.Length;
            ret = ffmpeg.avcodec_send_packet(ctx, packet);
            ffmpeg.av_packet_unref(packet);
            if (ret < 0)
            {
                return null;
            }

            ret = ffmpeg.avcodec_receive_frame(ctx, frame);
            if (ret < 0)
            {
                return null;
            }

            width = frame->width;
            height = frame->height;
            if (width <= 0 || height <= 0)
            {
                return null;
            }

            if (width > MaxDecodedSide || height > MaxDecodedSide ||
                (long)width * height > MaxDecodedPixels)
            {
                _nativeError = $"WebP 尺寸超过上限：{width}×{height}";
                width = 0;
                height = 0;
                return null;
            }

            sws = ffmpeg.sws_getContext(
                width, height, (AVPixelFormat)frame->format,
                width, height, AVPixelFormat.AV_PIX_FMT_BGRA,
                2 /* SWS_BILINEAR */, null, null, null);
            if (sws == null)
            {
                return null;
            }

            // 和投屏解码一样：sws_scale 会写 SIMD padding，byte[] 末尾必须留 guard。
            var bgra = new byte[checked(width * height * 4 + 4096)];
            fixed (byte* dst = bgra)
            {
                var srcSlice = new byte*[] { frame->data[0], frame->data[1], frame->data[2], frame->data[3] };
                var srcStride = new[] { frame->linesize[0], frame->linesize[1], frame->linesize[2], frame->linesize[3] };
                var dstSlice = new byte*[] { dst, null, null, null };
                var dstStride = new[] { width * 4, 0, 0, 0 };

                var rows = ffmpeg.sws_scale(sws, srcSlice, srcStride, 0, height, dstSlice, dstStride);
                if (rows <= 0)
                {
                    width = height = 0;
                    return null;
                }
            }

            return bgra;
        }
        finally
        {
            if (sws != null)
            {
                ffmpeg.sws_freeContext(sws);
            }

            if (frame != null)
            {
                ffmpeg.av_frame_free(&frame);
            }

            if (packet != null)
            {
                ffmpeg.av_packet_free(&packet);
            }

            if (ctx != null)
            {
                ffmpeg.avcodec_free_context(&ctx);
            }
        }
    }

    private static bool EnsureNative()
    {
        lock (NativeLock)
        {
            if (_nativeReady)
            {
                return true;
            }

            foreach (var dir in CandidateDirectories())
            {
                if (!Directory.Exists(dir) || !File.Exists(Path.Combine(dir, "avcodec-62.dll")))
                {
                    continue;
                }

                try
                {
                    ffmpeg.RootPath = dir;
                    try
                    {
                        NativeLibrary.SetDllImportResolver(typeof(ffmpeg).Assembly, Resolve);
                    }
                    catch (InvalidOperationException)
                    {
                        // AutoGen 已经设过解析器。
                    }

                    if (ffmpeg.avcodec_version() == 0)
                    {
                        throw new InvalidOperationException("avcodec_version 返回 0");
                    }

                    _nativeReady = true;
                    _nativeError = null;
                    return true;
                }
                catch (Exception ex)
                {
                    _nativeError = $"{dir} → {ex.GetType().Name}: {ex.Message}";
                }
            }

            _nativeError ??= "没找到 avcodec-62.dll（third_party\\ffmpeg\\bin\\x64）";
            return false;
        }
    }

    private static IEnumerable<string> CandidateDirectories()
    {
        var baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "third_party", "ffmpeg", "bin", "x64");
        yield return Path.Combine(baseDir, "third_party", "ffmpeg", "bin");
        yield return baseDir;
    }

    private static IntPtr Resolve(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        var dir = ffmpeg.RootPath;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            dir = Path.Combine(AppContext.BaseDirectory, "third_party", "ffmpeg", "bin", "x64");
        }

        foreach (var name in new[] { libraryName, libraryName + ".dll" })
        {
            var full = Path.Combine(dir, name);
            if (File.Exists(full) && NativeLibrary.TryLoad(full, out var handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }
}
