using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace OConnect.Core.Media;

/// <summary>媒体文件的内容类别：按文件头识别，不信任扩展名。</summary>
public enum MediaContentKind
{
    Unknown,
    Image,
    Video,
    Executable,
}

/// <summary>
/// 双击打开/预览时的媒体内容校验。
/// 只允许 ≤20MB 的图片或视频打开；并通过文件头魔数确认内容与扩展名一致，
/// 阻止把 exe/lnk/脚本等可执行文件改名成 jpg/png/mp4 后诱骗打开。
/// </summary>
public static class MediaContentGuard
{
    /// <summary>双击打开媒体文件的最大体积：20MB。</summary>
    public const long MaxOpenBytes = 20L * 1024 * 1024;

    /// <summary>读取文件头做魔数判断的字节数。</summary>
    private const int HeaderBytes = 64;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp",
        ".tif", ".tiff", ".heic", ".heif", ".avif",
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".m4v",
    };

    private static readonly HashSet<string> ImageFtypBrands = new(StringComparer.OrdinalIgnoreCase)
    {
        "heic", "heix", "hevc", "hevx", "heim", "heis", "hevm", "hevs",
        "mif1", "msf1", "avif", "avis", "hif1",
    };

    private static readonly HashSet<string> VideoFtypBrands = new(StringComparer.OrdinalIgnoreCase)
    {
        "qt", "isom", "iso2", "iso3", "iso4", "iso5", "iso6",
        "mp41", "mp42", "avc1", "m4v", "msnv", "dash",
        "3gp4", "3gp5", "3g2a", "3g2b", "3gp6", "3gp7",
    };

    public static bool IsImageExtension(string? fileNameOrPath)
        => !string.IsNullOrEmpty(fileNameOrPath)
           && ImageExtensions.Contains(Path.GetExtension(fileNameOrPath));

    public static bool IsVideoExtension(string? fileNameOrPath)
        => !string.IsNullOrEmpty(fileNameOrPath)
           && VideoExtensions.Contains(Path.GetExtension(fileNameOrPath));

    public static bool IsSupportedMediaExtension(string? fileNameOrPath)
        => IsImageExtension(fileNameOrPath) || IsVideoExtension(fileNameOrPath);

    /// <summary>按内容开头的魔数判断类别；可执行文件优先判定，避免伪装。</summary>
    public static MediaContentKind Detect(byte[]? data)
    {
        if (data is null || data.Length == 0)
        {
            return MediaContentKind.Unknown;
        }

        var span = data.AsSpan();

        // 先拦截常见可执行文件/快捷方式，防止伪装成图片后再走解码器或默认程序。
        if (span.Length >= 2 && span[0] == 0x4D && span[1] == 0x5A) // MZ / PE
        {
            return MediaContentKind.Executable;
        }

        if (span.Length >= 4 && span[0] == 0x7F && span[1] == 0x45 && span[2] == 0x4C && span[3] == 0x46) // ELF
        {
            return MediaContentKind.Executable;
        }

        if (span.Length >= 4
            && ((span[0] == 0xFE && span[1] == 0xED && span[2] == 0xFA && (span[3] == 0xCE || span[3] == 0xCF))
                || (span[0] == 0xCF && span[1] == 0xFA && span[2] == 0xED && span[3] == 0xFE)
                || (span[0] == 0xCA && span[1] == 0xFE && span[2] == 0xBA && span[3] == 0xBE))) // Mach-O
        {
            return MediaContentKind.Executable;
        }

        if (span.Length >= 8
            && span[0] == 0x4C && span[1] == 0 && span[2] == 0 && span[3] == 0
            && span[4] == 0x01 && span[5] == 0x14 && span[6] == 0x02 && span[7] == 0) // Shell Link (.lnk)
        {
            return MediaContentKind.Executable;
        }

        if (span.Length >= 8
            && span[0] == 0xD0 && span[1] == 0xCF && span[2] == 0x11 && span[3] == 0xE0
            && span[4] == 0xA1 && span[5] == 0xB1 && span[6] == 0x1A && span[7] == 0xE1) // OLE 复合文档
        {
            return MediaContentKind.Executable;
        }

        if (span.Length >= 3 && span[0] == 0xFF && span[1] == 0xD8 && span[2] == 0xFF)
        {
            return MediaContentKind.Image;
        }

        if (span.Length >= 8
            && span[0] == 0x89 && span[1] == 0x50 && span[2] == 0x4E && span[3] == 0x47
            && span[4] == 0x0D && span[5] == 0x0A && span[6] == 0x1A && span[7] == 0x0A)
        {
            return MediaContentKind.Image;
        }

        if (span.Length >= 6
            && ((span[0] == 'G' && span[1] == 'I' && span[2] == 'F' && span[3] == '8' && span[4] == '7' && span[5] == 'a')
                || (span[0] == 'G' && span[1] == 'I' && span[2] == 'F' && span[3] == '8' && span[4] == '9' && span[5] == 'a')))
        {
            return MediaContentKind.Image;
        }

        if (span.Length >= 2 && span[0] == 'B' && span[1] == 'M')
        {
            return MediaContentKind.Image;
        }

        if (span.Length >= 4
            && ((span[0] == 'I' && span[1] == 'I' && span[2] == 0x2A && span[3] == 0x00)
                || (span[0] == 'M' && span[1] == 'M' && span[2] == 0x00 && span[3] == 0x2A)))
        {
            return MediaContentKind.Image;
        }

        if (span.Length >= 12
            && span[0] == 'R' && span[1] == 'I' && span[2] == 'F' && span[3] == 'F')
        {
            if (span[8] == 'W' && span[9] == 'E' && span[10] == 'B' && span[11] == 'P')
            {
                return MediaContentKind.Image;
            }

            if (span[8] == 'A' && span[9] == 'V' && span[10] == 'I' && span[11] == ' ')
            {
                return MediaContentKind.Video;
            }
        }

        if (span.Length >= 12
            && span[4] == 'f' && span[5] == 't' && span[6] == 'y' && span[7] == 'p')
        {
            var brand = Encoding.ASCII.GetString(span.Slice(8, 4)).Trim();
            if (ImageFtypBrands.Contains(brand))
            {
                return MediaContentKind.Image;
            }

            if (VideoFtypBrands.Contains(brand))
            {
                return MediaContentKind.Video;
            }
        }

        if (span.Length >= 4
            && span[0] == 0x1A && span[1] == 0x45 && span[2] == 0xDF && span[3] == 0xA3) // EBML / MKV / WebM
        {
            return MediaContentKind.Video;
        }

        return MediaContentKind.Unknown;
    }

    /// <summary>校验内存字节：仅接受有效图片/视频，且不允许可执行文件伪装。</summary>
    public static bool TryValidateBytes(byte[]? data, string? fileName, out MediaContentKind kind, out string reason)
    {
        kind = Detect(data);
        if (data is null || data.Length == 0)
        {
            reason = "文件为空";
            return false;
        }

        if (kind == MediaContentKind.Executable)
        {
            reason = "检测到伪装的可执行文件，已阻止打开";
            return false;
        }

        if (IsImageExtension(fileName))
        {
            if (kind != MediaContentKind.Image)
            {
                reason = "文件内容不是有效图片，已阻止打开";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        if (IsVideoExtension(fileName))
        {
            if (kind != MediaContentKind.Video)
            {
                reason = "文件内容不是有效视频，已阻止打开";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        reason = "只能打开 20MB 以内的图片或视频";
        return false;
    }

    /// <summary>校验本地文件：体积 ≤20MB、扩展名属于图片/视频、文件头内容与扩展名一致。</summary>
    public static bool ValidateLocalMedia(string path, out MediaContentKind kind, out string reason)
    {
        kind = MediaContentKind.Unknown;
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                reason = "文件不存在";
                return false;
            }

            var info = new FileInfo(path);
            if (info.Length <= 0)
            {
                reason = "文件为空";
                return false;
            }

            if (info.Length > MaxOpenBytes)
            {
                reason = "只能打开 20MB 以内的图片或视频";
                return false;
            }

            var header = new byte[(int)Math.Min(HeaderBytes, info.Length)];
            using (var stream = File.OpenRead(path))
            {
                var read = 0;
                while (read < header.Length)
                {
                    var n = stream.Read(header, read, header.Length - read);
                    if (n <= 0)
                    {
                        break;
                    }

                    read += n;
                }

                if (read < header.Length)
                {
                    Array.Resize(ref header, read);
                }
            }

            return TryValidateBytes(header, path, out kind, out reason);
        }
        catch (Exception ex)
        {
            kind = MediaContentKind.Unknown;
            reason = "读取文件失败：" + ex.Message;
            return false;
        }
    }
}