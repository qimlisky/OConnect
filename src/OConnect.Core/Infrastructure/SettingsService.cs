using System.Text.Json;
using System.Text.Json.Serialization;
using OConnect.Core.Infrastructure;
using OConnect.Core.Models;

namespace OConnect.Core.Infrastructure;

/// <summary>
/// 设置读写。JSON 落盘 + 防抖保存；读取失败一律回退到默认值（宁可丢设置也不能起不来）。
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _gate = new();
    private readonly LogService _log;
    private Timer? _debounce;

    public SettingsService(LogService log)
    {
        _log = log;
        Current = Load();
    }

    /// <summary>进程内唯一设置实例。</summary>
    public AppSettings Current { get; private set; }

    public event EventHandler? Changed;

    public AppSettings Reload()
    {
        lock (_gate)
        {
            Current = Load();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return Current;
    }

    /// <summary>立即写盘。</summary>
    public void Save()
    {
        AppSettings snapshot;
        lock (_gate)
        {
            Current.Normalize();
            snapshot = Current;
        }

        try
        {
            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            AtomicFile.WriteAllText(AppPaths.SettingsFile, json);
        }
        catch (Exception ex)
        {
            _log.Exception("Settings", ex, "保存设置失败");
        }
    }

    /// <summary>防抖保存：连续改动只落一次盘。</summary>
    public void SaveDebounced(int delayMs = 400)
    {
        lock (_gate)
        {
            _debounce?.Dispose();
            _debounce = new Timer(_ => Save(), null, delayMs, Timeout.Infinite);
        }
    }

    /// <summary>修改设置并广播（UI 与服务共用同一条路径）。</summary>
    public void Update(Action<AppSettings> mutate)
    {
        lock (_gate)
        {
            mutate(Current);
            Current.Normalize();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        SaveDebounced();
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var json = File.ReadAllText(AppPaths.SettingsFile);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    var beforeDownload = loaded.DownloadFolder;

                    // 2026-12-10 迁移：存量通知默认策略 0（汇总一条）→ 2（只进列表）。
                    // 用户要求「连接之前的通知默认不提醒」，而旧默认是弹一条汇总，等于提醒了。
                    // 只迁「还停在 0 的老配置」，手动选过 1/2 的不动；标记落盘后不再重复迁。
                    var backlogMigrated = false;
                    if (!loaded.NoticeBacklogDefaultV2)
                    {
                        loaded.NoticeBacklogDefaultV2 = true;
                        backlogMigrated = true;
                        if (loaded.StartupNoticeMode == 0)
                        {
                            loaded.StartupNoticeMode = 2;
                        }
                    }

                    loaded.Normalize();

                    var downloadChanged = !string.Equals(
                        beforeDownload, loaded.DownloadFolder, StringComparison.OrdinalIgnoreCase);

                    // 迁移结果立刻落盘，避免每次启动都重新迁移、
                    // 也让设置页和 settings.json 看到的是同一个值。
                    if (downloadChanged || backlogMigrated)
                    {
                        try
                        {
                            AtomicFile.WriteAllText(
                                AppPaths.SettingsFile,
                                JsonSerializer.Serialize(loaded, JsonOptions));

                            if (downloadChanged)
                            {
                                _log.Info("Settings",
                                    $"下载目录已迁移：{beforeDownload} → {loaded.DownloadFolder}");
                            }

                            if (backlogMigrated)
                            {
                                _log.Info("Settings",
                                    $"[NOTICE] 存量通知默认策略已迁移为 {loaded.StartupNoticeMode}"
                                    + "（0=汇总一条 / 1=逐条弹 / 2=只进列表）");
                            }
                        }
                        catch (Exception ex)
                        {
                            _log.Warn("Settings", $"设置迁移落盘失败：{ex.Message}");
                        }
                    }

                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            _log.Exception("Settings", ex, "读取设置失败，使用默认值");
        }

        var fresh = new AppSettings();
        fresh.Normalize();
        return fresh;
    }
}
