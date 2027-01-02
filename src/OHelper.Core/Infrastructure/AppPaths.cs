using Microsoft.Win32;

namespace OHelper.Core.Infrastructure;

/// <summary>
/// 应用使用的全部本地路径。**不向任何云服务发起请求**。
///
/// **2026-11-19 定案（用户要求）**：数据**优先落在程序目录 `data\`** ——
/// 这样日志/设备库/配对密钥都在 `bin\...\win-x64\data\` 里，跟着构建走、看得见、好取证。
/// 只有程序目录不可写（只读共享、Program Files 安装）时才回退 `%LOCALAPPDATA%\OHelper`。
///
/// 历史：10-30 曾改成「优先 %LOCALAPPDATA%」，结果是排查时日志跑到 AppData 里、
/// 每次重编译都以为"程序没写日志"。这次改回来，并把旧的 %LOCALAPPDATA% 配置**复制**回便携目录。
/// </summary>
public static class AppPaths
{
    public const string AppDisplayName = "OHelper";

    /// <summary>标记文件：内容 = <c>appdata</c> 表示改用 %LOCALAPPDATA%；其它内容/不存在 = 程序目录 data（默认）。</summary>
    private const string RootMarkerName = ".root";

    private const string AppDataKeyword = "appdata";

    private const string ConfigFolderName = "config";

    /// <summary>用户在设置里选的存储位置（默认程序目录）。</summary>
    public enum StoragePreference
    {
        /// <summary>程序目录 <c>data\config</c>（默认，便携）。</summary>
        Portable,

        /// <summary><c>%LOCALAPPDATA%\OHelper\config</c>。</summary>
        AppData,
    }

    /// <summary>数据根目录。</summary>
    public static string Root { get; } = ResolveRoot();

    /// <summary>设置里选的那一项（不等于实际生效的位置：程序目录不可写时会自动退回 AppData）。</summary>
    public static StoragePreference PreferredStorage { get; private set; } = ReadPreference();

    /// <summary>程序目录不可写而被迫用了 AppData 时为 true。</summary>
    public static bool FellBackToAppData { get; private set; }

    /// <summary>程序目录（便携根）。</summary>
    public static string PortableRootPath => PortableRoot;

    /// <summary>AppData 根（可能为 null：系统拿不到 LOCALAPPDATA 时）。</summary>
    public static string? AppDataRootPath => LocalRoot;

    /// <summary>当前是不是真的在程序目录下（UI 用来说清实际情况）。</summary>
    public static bool IsPortable => string.Equals(
        Path.GetFullPath(Root).TrimEnd('\\'),
        Path.GetFullPath(PortableRoot).TrimEnd('\\'),
        StringComparison.OrdinalIgnoreCase);

    private static string? LocalRoot
    {
        get
        {
            var baseDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(baseDirectory)
                ? null
                : Path.Combine(baseDirectory, "OHelper");
        }
    }

    private static string PortableRoot => Path.Combine(AppContext.BaseDirectory, "data");

    private static string MarkerPath => Path.Combine(PortableRoot, RootMarkerName);

    /// <summary>读标记文件：只有明确写了 <c>appdata</c>（或旧版里指向 LOCALAPPDATA 的路径）才用 AppData。</summary>
    private static StoragePreference ReadPreference()
    {
        try
        {
            if (!File.Exists(MarkerPath))
            {
                return StoragePreference.Portable;
            }

            var text = File.ReadAllText(MarkerPath).Trim();
            if (text.Length == 0)
            {
                return StoragePreference.Portable;
            }

            var localRoot = LocalRoot;
            if (text.Equals(AppDataKeyword, StringComparison.OrdinalIgnoreCase)
                || (localRoot is not null
                    && text.StartsWith(Path.GetFullPath(localRoot), StringComparison.OrdinalIgnoreCase)))
            {
                return StoragePreference.AppData;
            }

            return StoragePreference.Portable;
        }
        catch
        {
            return StoragePreference.Portable;
        }
    }

    /// <summary>
    /// 设置里切换存储位置。**下次启动生效**；切换时会把现有 <c>config\</c> 下的全部文件
    /// 和 <c>earbuds\config.ini</c> 复制到新位置（不覆盖、不删源）。
    /// </summary>
    public static void SetPreferredStorage(StoragePreference preference)
    {
        PreferredStorage = preference;

        try
        {
            AtomicFile.WriteAllText(
                MarkerPath,
                preference == StoragePreference.AppData ? AppDataKeyword : "portable");
        }
        catch
        {
            // 标记写不成：这次运行照旧，下次启动再试
        }

        // 顺手把现有配置带过去，免得用户切完发现设置全丢
        if (preference == StoragePreference.AppData)
        {
            var localRoot = LocalRoot;
            if (localRoot is not null)
            {
                CopyConfig(Root, localRoot);   // 程序目录 data → %LOCALAPPDATA%\OHelper
            }
        }
        else
        {
            CopyConfig(Root, PortableRoot);
        }
    }

    private static string ResolveRoot()
    {
        // 1) 显式覆盖（便携版 / 调试用）：OHELPER_DATA=<绝对路径>
        var overrideRoot = Environment.GetEnvironmentVariable("OHELPER_DATA");
        if (!string.IsNullOrWhiteSpace(overrideRoot) && Directory.Exists(overrideRoot))
        {
            return overrideRoot;
        }

        var preference = ReadPreference();

        // 2) 用户显式选了 AppData：就用它；不可写再往下走
        if (preference == StoragePreference.AppData)
        {
            var localRoot = LocalRoot;
            if (localRoot is not null && TryPrepare(localRoot, writeProbe: true))
            {
                CopyConfig(PortableRoot, localRoot);
                return localRoot;
            }
        }

        // 3) **默认：程序目录 data\**（2026-11-19 用户要求，2026-11-26 仍然保持默认）
        if (TryPrepare(PortableRoot, writeProbe: true))
        {
            CopyConfig(LocalRoot, PortableRoot);
            return PortableRoot;
        }

        // 4) 程序目录不可写（只读共享 / Program Files）：退回 %LOCALAPPDATA%
        var fallback = LocalRoot;
        if (fallback is not null && TryPrepare(fallback, writeProbe: true))
        {
            FellBackToAppData = true;
            return fallback;
        }

        return PortableRoot;
    }

    /// <summary>
    /// 把 <paramref name="sourceRoot"/> 下的 <c>config\</c> 全部普通文件（跳过原子写的 <c>*.tmp</c>）
    /// 和 <c>earbuds\config.ini</c> **复制**到 <paramref name="targetRoot"/>，目标已存在则跳过。
    /// 不迁日志，也不删源文件 —— 万一回退回去还能用。
    /// </summary>
    private static void CopyConfig(string? sourceRoot, string targetRoot)
    {
        if (sourceRoot is null
            || string.Equals(
                Path.GetFullPath(targetRoot).TrimEnd('\\'),
                Path.GetFullPath(sourceRoot).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var sourceConfig = Path.Combine(sourceRoot, ConfigFolderName);
            if (!Directory.Exists(sourceConfig))
            {
                return;
            }

            var targetConfig = Path.Combine(targetRoot, ConfigFolderName);
            Directory.CreateDirectory(targetConfig);

            // 复制全部普通文件（不只是 *.json）：log-level.txt、迁移标记等也要带过去。
            foreach (var file in Directory.EnumerateFiles(sourceConfig))
            {
                if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;   // 原子写残留的临时文件
                }

                var destination = Path.Combine(targetConfig, Path.GetFileName(file));
                if (File.Exists(destination))
                {
                    continue;   // 目标里已有（可能更新）→ 不覆盖
                }

                File.Copy(file, destination, overwrite: false);
            }
        }
        catch
        {
            // 迁移失败不阻断启动：大不了这次用默认设置
        }

        CopyEarbudsConfig(sourceRoot, targetRoot);
    }

    /// <summary>耳机配置不在 <c>config\</c> 下，单独跟着数据根迁移（目标已有则不覆盖）。</summary>
    private static void CopyEarbudsConfig(string sourceRoot, string targetRoot)
    {
        try
        {
            var source = Path.Combine(sourceRoot, "earbuds", "config.ini");
            if (!File.Exists(source))
            {
                return;
            }

            var destination = Path.Combine(targetRoot, "earbuds", "config.ini");
            if (File.Exists(destination))
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: false);
        }
        catch
        {
            // 迁移失败不阻断启动
        }
    }

    private static bool TryPrepare(string directory, bool writeProbe)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(directory);

            if (writeProbe)
            {
                var probe = Path.Combine(directory, ".write-probe");
                File.WriteAllText(probe, string.Empty);
                File.Delete(probe);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>配置、设备库、日志所在目录</summary>
    public static string ConfigDirectory { get; } = EnsureDirectory(Path.Combine(Root, ConfigFolderName));

    public static string LogDirectory { get; } = EnsureDirectory(Path.Combine(Root, "logs"));

    /// <summary>通知记录目录（加密分段文件 + DPAPI 保护的密钥；不随存储位置迁移，和日志一样）。</summary>
    public static string NotificationDirectory { get; } = EnsureDirectory(Path.Combine(Root, "notifications"));

    /// <summary>更新包、更新脚本、临时解压和回滚备份目录（位于 data\updates，更新时保留）。</summary>
    public static string UpdateDirectory { get; } = EnsureDirectory(Path.Combine(Root, "updates"));

    /// <summary>Windows 当前实际使用的 Downloads 目录（用户可能在资源管理器里改过盘符/路径）。</summary>
    public static string UserDownloadsDirectory { get; } = ResolveUserDownloadsDirectory();

    /// <summary>默认接收目录：跟着用户实际 Downloads 走，不再写死 %USERPROFILE%\Downloads。</summary>
    public static string DownloadDirectory { get; } = EnsureDirectory(
        Path.Combine(UserDownloadsDirectory, "OHelper"));

    /// <summary>旧默认值，仅用于把已落盘的老设置迁移到新默认值。</summary>
    public static string LegacyDownloadDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "OHelper");

    public static string SettingsFile => Path.Combine(ConfigDirectory, "settings.json");

    public static string DevicesFile => Path.Combine(ConfigDirectory, "devices.json");

    public static string NotificationFile => Path.Combine(ConfigDirectory, "notifications.json");

    public static string ClipboardFile => Path.Combine(ConfigDirectory, "clipboard.json");

    /// <summary>当前进程所在目录（用于查找随包附带的 adb 等工具）</summary>
    public static string ProcessDirectory { get; } = AppContext.BaseDirectory;

    private const string DownloadsKnownFolderId = "{374DE290-123F-4565-9164-39C4925E467B}";

    /// <summary>
    /// 读 <c>HKCU\...\Explorer\User Shell Folders</c> 里的 Downloads 已知文件夹。
    /// 用户在资源管理器里把“下载”改到 D 盘时，只有这里会变；直接拼 %USERPROFILE%\Downloads 会写错。
    /// </summary>
    private static string ResolveUserDownloadsDirectory()
    {
        try
        {
            using var userShell = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            var raw = userShell?.GetValue(DownloadsKnownFolderId) as string;
            if (string.IsNullOrWhiteSpace(raw))
            {
                using var shell = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders");
                raw = shell?.GetValue(DownloadsKnownFolderId) as string;
            }

            if (!string.IsNullOrWhiteSpace(raw))
            {
                var expanded = Environment.ExpandEnvironmentVariables(raw);
                if (Path.IsPathRooted(expanded))
                {
                    return expanded;
                }
            }
        }
        catch
        {
            // 注册表读不到就退回老路径，不能因为设置目录问题影响启动。
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    private static string EnsureDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
        }
        catch
        {
            // 目录创建失败不应导致应用无法启动；后续写文件时再报错。
        }

        return path;
    }
}
