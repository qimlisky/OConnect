using System.Text;

namespace OConnect.Core.Transfer;

/// <summary>
/// 传输落盘路径保护：手机传来的文件名一律视为不可信输入。
/// 只保留纯文件名（去掉路径分隔符和非法字符）、处理 Windows 保留设备名，
/// 并确保最终路径始终位于目标目录内，避免 <c>..\</c> 或盘符把文件写到目录外。
/// </summary>
public static class TransferPathGuard
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private const int MaxFileNameLength = 180;

    /// <summary>把远端文件名清洗成本地安全文件名。</summary>
    public static string SanitizeFileName(string? rawName)
    {
        var name = rawName ?? string.Empty;

        // 同时按 / 和 \ 取最后一段：手机（Android）文件名可能包含反斜杠。
        var slash = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\'));
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(ch < 32 || Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }

        name = sb.ToString().Trim();
        name = name.TrimEnd('.', ' ');

        // Windows 下 "." / ".."、单纯点号以及以点/空格结尾的名字可能解析成目录或别名。
        if (name.Length == 0 || name is "." or ".." || name.All(c => c == '.'))
        {
            name = "download.bin";
        }

        var stem = name.Split('.')[0].TrimEnd(' ');
        if (ReservedNames.Contains(stem))
        {
            name = "_" + name;
        }

        if (name.Length > MaxFileNameLength)
        {
            var extension = Path.GetExtension(name);
            if (extension.Length > 24)
            {
                extension = extension[..24];
            }

            var keep = Math.Max(1, MaxFileNameLength - extension.Length);
            name = name[..keep] + extension;
        }

        return name;
    }

    /// <summary>校验组合后的绝对路径必须位于指定目录内。</summary>
    public static string EnsureInsideDirectory(string directory, string fileName)
    {
        var root = Path.GetFullPath(directory);
        var rootWithSep = Path.EndsInDirectorySeparator(root)
            ? root
            : root + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, fileName));

        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("拒绝写入目标目录之外的路径");
        }

        return full;
    }

    /// <summary>生成目标目录内不重名的安全路径；已存在同名文件时自动追加 (1)、(2)。</summary>
    public static string MakeUniquePath(string directory, string? rawName)
    {
        var safeName = SanitizeFileName(rawName);
        var path = EnsureInsideDirectory(directory, safeName);
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return path;
        }

        var stem = Path.GetFileNameWithoutExtension(safeName);
        var extension = Path.GetExtension(safeName);
        for (var i = 1; i < 1000; i++)
        {
            var candidate = EnsureInsideDirectory(directory, $"{stem} ({i}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new IOException("目标目录内同名文件过多");
    }
}