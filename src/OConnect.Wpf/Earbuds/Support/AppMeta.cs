using System.IO;
using CorePaths = OConnect.Core.Infrastructure.AppPaths;

namespace OConnect.Wpf.Earbuds;

/// <summary>
/// 应用元信息（对应 appmeta.py）。
/// 版本号 / 作者只在这里写一次，关于页、托盘提示、日志都从这里取。
/// </summary>
public static class AppMeta
{
    /// <summary>对外展示的软件名（Python 版 v3.20 起统一叫这个名字）。</summary>
    public const string AppName = "TwsController";

    /// <summary>对外展示的软件版本（关于页第一行：软件版本 V1.0.0）。使用 MAJOR.MINOR.PATCH。</summary>
    public const string AppVersion = "1.0.1";

    /// <summary>关于页第二行。</summary>
    public const string AppAuthor = "qimlisky";

    public static string VersionText => $"软件版本 V{AppVersion}";

    public static string AuthorText => $"本软件作者：{AppAuthor}";
}

/// <summary>
/// 配置 / 日志路径：**默认跟着主程序的数据根目录走**，不再往 %APPDATA%\VivoPodsCC 乱写。
///
/// <para>主程序（OConnect.Core 的 AppPaths）已经有一套「默认程序目录 data\、可在设置里切到
/// %LOCALAPPDATA%\OConnect」的机制，这里直接复用它的 <c>Root</c>：</para>
///
/// <code>
/// 便携（默认）  &lt;程序目录&gt;\data\earbuds\config.ini    日志 → &lt;程序目录&gt;\data\logs\
/// AppData 模式  %LOCALAPPDATA%\OConnect\earbuds\config.ini
/// </code>
///
/// <para>老版本把配置写在 <c>%APPDATA%\VivoPodsCC\config.ini</c>：第一次读不到新位置的配置时，
/// 把老文件复制过来一次（只读源、不删源），用户升级不丢设置。</para>
/// </summary>
public static class AppPaths
{
    /// <summary>耳机配置在老版本里的目录名（只用于一次性迁移）。</summary>
    private const string LegacyOrg = "VivoPodsCC";

    /// <summary>配置文件名（保持 ini 格式与键名，独立版也能读）。</summary>
    public const string SettingsFileName = "config.ini";

    /// <summary>耳机自己的数据子目录，挂在主程序的数据根下。</summary>
    public static string DataDir => Ensure(Path.Combine(CorePaths.Root, "earbuds"));

    /// <summary>日志目录：与主程序共用 data\logs\，不再单独开一个 log\。</summary>
    public static string LogDir => CorePaths.LogDirectory;

    public static string SettingsFile => Path.Combine(DataDir, SettingsFileName);

    public static string RuntimeLog => Path.Combine(LogDir, "earbuds-runtime.log");

    public static string CrashLog => Path.Combine(LogDir, "earbuds-crash.log");

    public static string TaskbarLog => Path.Combine(LogDir, "earbuds-taskbar.log");

    public static string ControlCenterLog => Path.Combine(LogDir, "earbuds-ccwatch.log");

    /// <summary>上次是否正常退出（现在用来判断要不要做一次修复，路径也放数据目录里）。</summary>
    public static string CleanExitFlag => Path.Combine(DataDir, "clean_exit");

    public static bool IsPortable => CorePaths.IsPortable;

    /// <summary>老版本配置位置（迁移用）。</summary>
    public static string LegacySettingsFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        LegacyOrg,
        SettingsFileName);

    /// <summary>新位置还没有配置、但老位置有时，复制一份过来（不删源）。</summary>
    public static void MigrateLegacySettingsOnce()
    {
        try
        {
            if (File.Exists(SettingsFile) || !File.Exists(LegacySettingsFile))
            {
                return;
            }

            Directory.CreateDirectory(DataDir);
            File.Copy(LegacySettingsFile, SettingsFile, overwrite: false);
        }
        catch
        {
            // 迁移失败不影响启动：这次按默认值走
        }
    }

    /// <summary>
    /// 用户在设置里切换「程序目录 / AppData」时，把耳机配置跟着搬过去（同样只复制，不删源）。
    /// 主程序的 <c>SetPreferredStorage</c> 只搬 config\*.json，耳机这一份要自己跟。
    /// </summary>
    public static void FollowStorageSwitch(bool toAppData)
    {
        try
        {
            var targetRoot = toAppData ? CorePaths.AppDataRootPath : CorePaths.PortableRootPath;
            var sourceRoot = toAppData ? CorePaths.PortableRootPath : CorePaths.AppDataRootPath;

            if (string.IsNullOrWhiteSpace(targetRoot) || string.IsNullOrWhiteSpace(sourceRoot))
            {
                return;
            }

            var source = Path.Combine(sourceRoot, "earbuds", SettingsFileName);
            var target = Path.Combine(targetRoot, "earbuds", SettingsFileName);

            if (!File.Exists(source) || File.Exists(target))
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite: false);
        }
        catch
        {
            // 复制失败只影响下次启动是否带着旧设置，不阻断切换
        }
    }

    public static void EnsureLogDir() => Ensure(LogDir);

    private static string Ensure(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch
        {
            // 建不出来就交给后续写文件时报错
        }

        return directory;
    }
}


