using System.IO;
using OHelper.Core.Infrastructure;

namespace OHelper.Wpf.Hosting;

/// <summary>
/// 「日志到底记到哪一级」的本地开关，默认 **警告和错误（Warn）**。
///
/// <para>logs 目录的原则是平时少写、出问题有东西看；Warn 会记录警告与错误，但不记 Info/Debug。
/// 需要排查时在设置页把级别调到「全部（含信息）」或「全部（含调试）」，也可以直接往
/// <c>data/config/log-level.txt</c> 里写一行 <c>Warn</c> / <c>Info</c> / <c>Debug</c>。</para>
///
/// <para>为什么不放进 Core 的 <c>settings.json</c>：那份配置和 WinUI 版共用，
/// Core 里 <c>AppSettings.LogLevel</c> 是给 WinUI 留的字段（默认 Info），
/// WPF 这边改了会被对方覆盖/语义打架。这里单独落一个小文件
/// <c>data/config/log-level.txt</c>，一行纯文本，损坏/缺失都按 Warn 处理。</para>
///
/// <para>不受这个级别影响的只有 <c>Health</c> / <c>Crash</c> 两类（程序卡死/崩溃的证据，
/// 见 Core <c>LogService.Write</c> 的 <c>alwaysKeep</c>），以及设置页里按类别勾选额外
/// 记录 Info 的模块。</para>
/// </summary>
internal static class LogLevelStore
{
    private static string Path => System.IO.Path.Combine(
        OHelper.Core.Infrastructure.AppPaths.ConfigDirectory, "log-level.txt");

    /// <summary>默认 Warn：记录警告和错误；Info / 调试不写、也不进内存列表。</summary>
    public static LogLevel Load()
    {
        try
        {
            if (!File.Exists(Path))
            {
                return LogLevel.Warn;
            }

            var text = File.ReadAllText(Path).Trim();
            return text.ToLowerInvariant() switch
            {
                "debug" => LogLevel.Debug,
                "info" => LogLevel.Info,
                "warn" or "warning" => LogLevel.Warn,
                "error" => LogLevel.Error,
                _ => LogLevel.Warn,
            };
        }
        catch
        {
            return LogLevel.Warn;
        }
    }

    public static void Save(LogLevel level)
    {
        try
        {
            AtomicFile.WriteAllText(Path, level.ToString());
        }
        catch
        {
            // 开关存不下来不影响运行
        }
    }
}
