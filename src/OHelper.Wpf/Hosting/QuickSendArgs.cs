using System.IO;

namespace OHelper.Wpf.Hosting;

/// <summary>
/// 启动参数解析：<c>--send &lt;文件或目录&gt; [更多路径...]</c>。
/// <para>紧跟 <c>--send</c> 之后、不以 <c>--</c> 开头的参数都算待发送路径；目录只展开顶层文件，不递归。</para>
/// </summary>
public static class QuickSendArgs
{
    public const string Flag = "--send";

    /// <summary>命令行里是否出现了 <c>--send</c>（即使后面没有有效路径）。</summary>
    public static bool HasFlag(string[] args)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, Flag, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>从命令行参数（不含 exe 路径）解析出待发送的绝对文件路径；目录会被展开。</summary>
    public static IReadOnlyList<string> Parse(string[] args)
    {
        return Parse(args, out _);
    }

    /// <summary>同 <see cref="Parse(string[])"/>，并返回不存在或不可读取的原始路径。</summary>
    public static IReadOnlyList<string> Parse(string[] args, out IReadOnlyList<string> invalidPaths)
    {
        var rawPaths = new List<string>();
        var collecting = false;

        foreach (var arg in args)
        {
            if (string.Equals(arg, Flag, StringComparison.OrdinalIgnoreCase))
            {
                collecting = true;
                continue;
            }

            if (!collecting)
            {
                continue;
            }

            // 遇到下一个开关（如 --tray）就停止收集路径
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                collecting = false;
                continue;
            }

            if (!string.IsNullOrWhiteSpace(arg))
            {
                rawPaths.Add(arg);
            }
        }

        return Expand(rawPaths, out invalidPaths);
    }

    /// <summary>把相对路径转成绝对路径，文件直接保留，目录展开其顶层文件，不存在的路径记入 invalidPaths。</summary>
    private static IReadOnlyList<string> Expand(IEnumerable<string> rawPaths, out IReadOnlyList<string> invalidPaths)
    {
        var result = new List<string>();
        var invalid = new List<string>();
        foreach (var raw in rawPaths)
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(raw);
            }
            catch
            {
                invalid.Add(raw);
                continue;
            }

            if (File.Exists(fullPath))
            {
                result.Add(fullPath);
                continue;
            }

            if (!Directory.Exists(fullPath))
            {
                invalid.Add(raw);
                continue;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(fullPath, "*", SearchOption.TopDirectoryOnly))
                {
                    result.Add(file);
                }
            }
            catch
            {
                // 目录不可读：跳过该目录，其余路径继续
                invalid.Add(raw);
            }
        }

        invalidPaths = invalid;
        return result;
    }
}
