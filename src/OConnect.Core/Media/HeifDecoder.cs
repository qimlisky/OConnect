using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace OConnect.Core.Media;

/// <summary>
/// HEIC / HEIF / AVIF 解码：直接调 libheif 的 C API，**纯内存，不写临时文件**。
///
/// <para>为什么不用系统 WIC / MediaPlayerElement：Windows 的 HEIC 支持要靠商店里的
/// 「HEIF 图像扩展」（底层还要「HEVC 视频扩展」解码 H.265）。实测本机
/// <c>Get-AppxPackage</c> 里一个都没有、System32 也没有 hevc/heif dll，
/// 所以 WIC 解 HEIC 必然失败 —— 自带 libheif 才不依赖用户去装东西。</para>
///
/// <para>实测数据（1280x854 → RGB24）：解码约 82~90 ms，
/// <c>read_from_memory_without_copy</c> 读入约 1 ms。原生库只有一个自包含的
/// <c>libheif.dll</c>（12.47 MB，HEIC 的 libde265 与 AVIF 的 aom 都静态链进去了），
/// 版本 1.20.2，LGPL-3.0，动态链接、可替换。</para>
///
/// <para>[!] 选包教训：先用的是 NuGet <c>LibHeif.Native.win-x64 1.15.1</c> 那套
/// （libheif.dll 455 KB + libde265.dll 435 KB，看着只有 890 KB），
/// 但它**动态依赖 aom.dll / libx265.dll**，只带两个 dll 会在
/// <c>NativeLibrary.Load</c> 时报 0x8007007E（"找不到指定的模块"）——
/// 真机报错原文就是「加载失败 …或它的某个依赖」。换成 <c>LibHeif.Native.Runtime 1.20.2</c>
/// 的单文件版后依赖只剩 VC 运行库（多数 Win10/11 自带），AVIF 也顺带能解了。</para>
///
/// <para>[!] ABI 坑：<c>heif_error</c> 是**按值返回的结构体**
/// （<c>{int code; const char* subcode; const char* message}</c>），
/// 用 int 接会栈错位直接 access violation —— 本次接入前踩过一次。</para>
///
/// <para>原生库位置：<c>third_party\libheif\win-x64\</c>，由 csproj 拷到输出目录
/// 的 <c>third_party\libheif\win-x64\</c>（Content 保留相对路径，所以**不在 exe 同级**，
/// 由本类的 <c>SetDllImportResolver</c> 按绝对路径找）。</para>
/// </summary>
public static class HeifDecoder
{
    private const string Library = "libheif.dll";

    // heif_colorspace_RGB / heif_chroma_interleaved_RGB / heif_channel_interleaved
    private const int ColorspaceRgb = 1;
    private const int ChromaInterleavedRgb = 10;
    private const int ChannelInterleaved = 10;

    private static readonly string[] HandledExtensions = { ".heic", ".heif", ".hif", ".avif" };

    private static readonly Lazy<bool> AvailableProbe = new(Probe);

    private static readonly Lazy<string> VersionProbe = new(ReadVersion);

    /// <summary>
    /// 原生库可能的落点（相对 exe 目录）。第一条是"跟 OConnect.exe 放一起"的理想形态；
    /// 第二条是 csproj 里 Content 项的实际输出位置（**实测就是这里**，第一次接入时按第一条找，
    /// 结果 dll 被拷到 third_party 子目录里，运行时报"找不到 libheif.dll"）。
    /// </summary>
    private static readonly string[] ProbeRelativePaths =
    {
        "libheif.dll",
        Path.Combine("third_party", "libheif", "win-x64", "libheif.dll"),
        Path.Combine("runtimes", "win-x64", "native", "libheif.dll"),
        Path.Combine("third_party", "libheif", "libheif.dll"),
    };

    private static string _probeNote = "尚未尝试加载 libheif.dll";

    /// <summary>上一次加载原生库的探测记录（找不到时直接显示给用户，省得猜）。</summary>
    public static string ProbeNote => _probeNote;

    static HeifDecoder()
    {
        // DllImport("libheif.dll") 默认只看 exe 同级，实测 dll 其实在子目录里，
        // 所以在**第一次 P/Invoke 之前**挂一个解析器，按 ProbeRelativePaths 逐个试。
        // 同一个程序集只允许挂一个解析器，重复设置会抛 InvalidOperationException —— 这里吞掉。
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(HeifDecoder).Assembly, ResolveLibrary);
        }
        catch (InvalidOperationException)
        {
            // 已经有解析器了（说明别处设过），沿用即可
        }
    }

    private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, Library, StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        var tried = new List<string>(ProbeRelativePaths.Length);
        foreach (var relative in ProbeRelativePaths)
        {
            var candidate = Path.Combine(AppContext.BaseDirectory, relative);
            tried.Add(candidate);

            if (!File.Exists(candidate))
            {
                continue;
            }

            try
            {
                // 早期那版 libheif（455 KB）动态依赖 libde265/aom/x265，按绝对路径加载前
                // 先把同目录的 libde265.dll 载入就能少一个"依赖找不到"。现在用的是自包含单文件，
                // 这一步没有副作用（文件不存在就跳过），留给将来换回多 dll 版本的可能。
                var dependency = Path.Combine(Path.GetDirectoryName(candidate) ?? AppContext.BaseDirectory, "libde265.dll");
                if (File.Exists(dependency))
                {
                    NativeLibrary.Load(dependency);
                }

                _probeNote = "已加载 " + candidate;
                return NativeLibrary.Load(candidate);
            }
            catch (Exception ex)
            {
                // 0x8007007E = 依赖缺失（缺 VC 运行库或 aom/x265 之类），直接把原文抛给界面
                _probeNote = $"加载失败 {candidate}：{ex.Message}";
                return IntPtr.Zero;
            }
        }

        _probeNote = "找不到 libheif.dll，试过：" + string.Join("；", tried);
        return IntPtr.Zero;
    }

    /// <summary>这个文件名是否属于本解码器负责的格式。</summary>
    public static bool Handles(string? fileNameOrExtension)
    {
        if (string.IsNullOrEmpty(fileNameOrExtension))
        {
            return false;
        }

        var ext = fileNameOrExtension;
        var dot = ext.LastIndexOf('.');
        if (dot >= 0)
        {
            ext = ext[dot..];
        }

        foreach (var candidate in HandledExtensions)
        {
            if (string.Equals(candidate, ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>原生库是否可用（缺 dll / 架构不对时为 false，调用方应降级而不是崩）。</summary>
    public static bool IsAvailable => AvailableProbe.Value;

    public static string Version => VersionProbe.Value;

    /// <summary>
    /// 把 HEIC 字节解成 RGB24。失败返回 null，并给出原因（用于界面提示 / 日志）。
    /// </summary>
    public static DecodedImage? Decode(byte[] data, out string error)
    {
        error = string.Empty;

        if (data is null || data.Length == 0)
        {
            error = "文件是空的";
            return null;
        }

        if (!IsAvailable)
        {
            error = "找不到 libheif.dll（" + ProbeNote + "）";
            return null;
        }

        IntPtr context = IntPtr.Zero;
        IntPtr handle = IntPtr.Zero;
        IntPtr image = IntPtr.Zero;
        GCHandle pinned = default;

        try
        {
            context = heif_context_alloc();
            if (context == IntPtr.Zero)
            {
                error = "heif_context_alloc 返回空";
                return null;
            }

            // 不拷贝：直接把托管数组钉住交给 libheif，省一次整文件复制
            pinned = GCHandle.Alloc(data, GCHandleType.Pinned);
            var err = heif_context_read_from_memory_without_copy(
                context, pinned.AddrOfPinnedObject(), (nuint)data.Length, IntPtr.Zero);
            if (err.Code != 0)
            {
                error = Describe(err, "读取容器失败");
                return null;
            }

            err = heif_context_get_primary_image_handle(context, out handle);
            if (err.Code != 0 || handle == IntPtr.Zero)
            {
                error = Describe(err, "取主图句柄失败");
                return null;
            }

            err = heif_decode_image(handle, out image, ColorspaceRgb, ChromaInterleavedRgb, IntPtr.Zero);
            if (err.Code != 0 || image == IntPtr.Zero)
            {
                error = Describe(err, "解码失败");
                return null;
            }

            var width = heif_image_get_width(image, ChannelInterleaved);
            var height = heif_image_get_height(image, ChannelInterleaved);
            if (width <= 0 || height <= 0)
            {
                error = $"解码出来的尺寸不合法：{width}x{height}";
                return null;
            }

            var plane = heif_image_get_plane_readonly(image, ChannelInterleaved, out var stride);
            if (plane == IntPtr.Zero || stride <= 0)
            {
                error = "拿不到像素平面";
                return null;
            }

            // 只取每行前 Width*3 字节：stride 是 libheif 对齐后的宽度，尾部填充不需要
            var rowBytes = width * 3;
            var rgb = new byte[rowBytes * height];
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(IntPtr.Add(plane, y * stride), rgb, y * rowBytes, rowBytes);
            }

            return new DecodedImage(width, height, rowBytes, rgb);
        }
        catch (DllNotFoundException)
        {
            error = "找不到 libheif.dll";
            return null;
        }
        catch (EntryPointNotFoundException ex)
        {
            error = $"libheif.dll 版本不对（缺导出）：{ex.Message}";
            return null;
        }
        catch (Exception ex)
        {
            error = $"解码异常：{ex.Message}";
            return null;
        }
        finally
        {
            if (image != IntPtr.Zero)
            {
                heif_image_release(image);
            }

            if (handle != IntPtr.Zero)
            {
                heif_image_handle_release(handle);
            }

            if (context != IntPtr.Zero)
            {
                heif_context_free(context);
            }

            if (pinned.IsAllocated)
            {
                pinned.Free();
            }
        }
    }

    private static string Describe(HeifError err, string prefix)
    {
        var message = err.Message == IntPtr.Zero ? string.Empty : Marshal.PtrToStringAnsi(err.Message) ?? string.Empty;
        var subcode = err.Subcode == IntPtr.Zero ? string.Empty : Marshal.PtrToStringAnsi(err.Subcode) ?? string.Empty;
        return $"{prefix}（code={err.Code} {subcode} {message}）".Trim();
    }

    private static bool Probe()
    {
        try
        {
            return heif_get_version() != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    private static string ReadVersion()
    {
        try
        {
            var p = heif_get_version();
            return p == IntPtr.Zero ? string.Empty : Marshal.PtrToStringAnsi(p) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HeifError
    {
        public int Code;
        public IntPtr Subcode;
        public IntPtr Message;
    }

    [DllImport(Library)]
    private static extern IntPtr heif_get_version();

    [DllImport(Library)]
    private static extern IntPtr heif_context_alloc();

    [DllImport(Library)]
    private static extern void heif_context_free(IntPtr context);

    [DllImport(Library)]
    private static extern HeifError heif_context_read_from_memory_without_copy(
        IntPtr context, IntPtr data, nuint size, IntPtr readingOptions);

    [DllImport(Library)]
    private static extern HeifError heif_context_get_primary_image_handle(IntPtr context, out IntPtr handle);

    [DllImport(Library)]
    private static extern int heif_image_handle_get_width(IntPtr handle);

    [DllImport(Library)]
    private static extern int heif_image_handle_get_height(IntPtr handle);

    [DllImport(Library)]
    private static extern void heif_image_handle_release(IntPtr handle);

    [DllImport(Library)]
    private static extern HeifError heif_decode_image(
        IntPtr handle, out IntPtr image, int colorspace, int chroma, IntPtr decodingOptions);

    [DllImport(Library)]
    private static extern int heif_image_get_width(IntPtr image, int channel);

    [DllImport(Library)]
    private static extern int heif_image_get_height(IntPtr image, int channel);

    [DllImport(Library)]
    private static extern IntPtr heif_image_get_plane_readonly(IntPtr image, int channel, out int stride);

    [DllImport(Library)]
    private static extern void heif_image_release(IntPtr image);
}
