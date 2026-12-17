using System.IO;
using OConnect.Core.Infrastructure;

namespace OConnect.Wpf.Hosting;

/// <summary>
/// 「日志到底记到哪一级」的本地开关，默认 **只记错误（Error）**。
///
/// <para>2026-12-14 由 Warn 改成 Error：logs 目录的原则是「平时几乎不写，出问题才有东西看」。
/// Warn 一天仍有 160 行（ONet 拒绝/重试、SDP、投屏性能告警），对用户没有价值；
/// 需要排查时在设置页把级别调到「警告和错误」或「全部」，也可以直接往
/// <c>data/config/log-level.txt</c> 里写一行 <c>Warn</c> / <c>Info</c> / <c>Debug</c>。</para>
///
/// <para>为什么不放进 Core 的 <c>settings.json</c>：那份配置和 WinUI 版共用，
/// Core 里 <c>AppSettings.LogLevel</c> 是给 WinUI 留的字段（默认 Info），
/// WPF 这边改了会被对方覆盖/语义打架。这里单独落一个小文件
/// <c>data/config/log-level.txt</c>，一行纯文本，损坏/缺失都按 Error 处理。</para>
///
/// <para>不受这个级别影响的只有 <c>Health</c> / <c>Crash</c> 两类（程序卡死/崩溃的证据，
/// 见 Core <c>LogService.Write</c> 的 <c>alwaysKeep</c>），以及 Core 那几路显式转储。</para>
/// </summary>
internal static class LogLevelStore
{
    private static string Path => System.IO.Path.Combine(
        OConnect.Core.Infrastructure.AppPaths.ConfigDirectory, "log-level.txt");

    /// <summary>默认 Error：只有错误落盘；警告 / Info / 调试不写、也不进内存列表。</summary>
    public static LogLevel Load()
    {
        try
        {
            if (!File.Exists(Path))
            {
                return LogLevel.Error;
            }

            var text = File.ReadAllText(Path).Trim();
            return text.ToLowerInvariant() switch
            {
                "debug" => LogLevel.Debug,
                "info" => LogLevel.Info,
                "warn" or "warning" => LogLevel.Warn,
                "error" => LogLevel.Error,
                _ => LogLevel.Error,
            };
        }
        catch
        {
            return LogLevel.Error;
        }
    }

    public static void Save(LogLevel level)
    {
        try
        {
            var dir = OConnect.Core.Infrastructure.AppPaths.ConfigDirectory;
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path, level.ToString());
        }
        catch
        {
            // 开关存不下来不影响运行
        }
    }
}
