using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using OHelper.Core.Devices;
using OHelper.Core.Infrastructure;
using OHelper.Core.Models;
using OHelper.Core.Net;
using OHelper.Core.SystemIntegration;
using OHelper.Core.Updates;
using OHelper.Wpf.Earbuds;
using OHelper.Wpf.Hosting;
using OHelper.Wpf.Shell;
using OHelper.Wpf.Themes;
using CoreAppPaths = OHelper.Core.Infrastructure.AppPaths;

namespace OHelper.Wpf.ViewModels;

/// <summary>
/// 设置页：控件全部读写 Core 的 <see cref="SettingsService"/>（AppSettings），
/// 改动走 Update()（内部防抖落盘）。没有对应实现能力的项在界面上禁用并写明原因，
/// 不做「看着能改、其实不生效」的假开关。
/// </summary>
public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private readonly AppHost _host;
    private readonly VolumeController _volumeController;
    private readonly TrustedDeviceStore _trusted;
    private readonly UpdateService _updates;

    private UpdatePlan? _pendingUpdate;
    private bool _updateBusy;
    private string _updateStatusText = "还没有检查更新。";

    /// <summary>拖音量滑杆的去抖定时器：停手 350ms 才试听一声，不然拖动时会连环响。</summary>
    private readonly DispatcherTimer _noticeVolumePreview = new() { Interval = TimeSpan.FromMilliseconds(350) };

    /// <summary>调通知透明度时的去抖：停手 260ms 再在通知位置弹一条预览，拖动时不刷屏。</summary>
    private readonly DispatcherTimer _noticeStylePreview = new() { Interval = TimeSpan.FromMilliseconds(260) };

    private double _volumeLevel;
    private bool _muted;
    private string _diagnosticText = string.Empty;
    private string _diagnosticPorts = string.Empty;
    private string _portStatus = "还没检测。点「重新检测」看 10152 / 46999 / 7236 现在被谁占着。";
    private AccentPreset? _selectedAccent;

    public SettingsViewModel(AppHost host)
    {
        _host = host;
        _volumeController = new VolumeController(host.Log);
        _trusted = new TrustedDeviceStore(host.Log);
        _updates = new UpdateService(host.Log);

        LogCategories = new ObservableCollection<LogCategoryOption>(
        [
            new("ONet", "ONet（官方局域网通道，日志很大）", this),
            new("Lan", "Lan（本机 HTTP 服务）", this),
            new("Discovery", "Discovery（mDNS / SSDP / 广播）", this),
            new("Cast", "Cast（投屏握手与画面）", this),
            new("Scrcpy", "Scrcpy（命令行启动与输出）", this),
            new("Files", "Files（文件浏览与传输）", this),
        ]);

        foreach (var option in LogCategories)
        {
            option.RefreshFromSettings();
        }

        AccentOptions = new ObservableCollection<AccentPreset>(AccentSettings.Presets);
        _selectedAccent = AccentOptions.FirstOrDefault(
            p => string.Equals(p.Hex, AccentSettings.Current, StringComparison.OrdinalIgnoreCase));

        if (_selectedAccent is null)
        {
            _selectedAccent = new AccentPreset("自定义", AccentSettings.Current);
            AccentOptions.Add(_selectedAccent);
        }

        LoadVolume();
        RefreshDiagnostics();
        RefreshPorts();
        RefreshTrusted();

        _noticeVolumePreview.Tick += (_, _) =>
        {
            _noticeVolumePreview.Stop();
            if (S.NoticeSound && NoticeVolume > 0)
            {
                _host.PlayNoticeSound();
            }
        };

        // 调样式（背景 / 全屏透明度）停手后在通知位置弹一条预览：所见即所得（#451）。
        _noticeStylePreview.Tick += (_, _) =>
        {
            _noticeStylePreview.Stop();

            // 预览用「正在调的那条」：选了全屏透明弹就按全屏透明度，否则按普通背景。
            var backdrop = IsFullScreenBackdropEnabled
                ? NoticeFullScreenBackdropPercent / 100.0
                : Math.Clamp(S.NoticeToastBackdrop, 0.35, 1.0);

            Views.NoticeToastWindow.Preview(
                backdrop,
                autoHeightBeta: S.NoticeToastAutoHeightBeta,
                maxHeight: Math.Clamp(S.NoticeToastMaxHeight, 140, 600));
        };

        EarbudsHost.Current.AutoDetectChanged += _ => OnPropertyChanged(nameof(AutoScanEarbuds));

        OpenSharedFolderCommand = new RelayCommand(() => OpenFolder(S.SharedFolder));
        OpenDownloadFolderCommand = new RelayCommand(() => OpenFolder(S.DownloadFolder));
        OpenConfigFolderCommand = new RelayCommand(() => OpenFolder(CoreAppPaths.ConfigDirectory));
        OpenLogFolderCommand = new RelayCommand(() => OpenFolder(CoreAppPaths.LogDirectory));
        ToggleMuteCommand = new RelayCommand(() =>
        {
            _muted = !_muted;
            _volumeController.SetMute(_muted);
            OnPropertyChanged(nameof(MuteButtonText));
        });
        RestartLanCommand = new RelayCommand(async () =>
        {
            try
            {
                await _host.Lan.StopAsync();
                if (!S.AllowLanAccess)
                {
                    // 关着的时候只停不启，避免「点一下重启」把无校验的端口又拉起来。
                    _host.Log.Info("Settings", "局域网访问已关闭，仅停止服务，不再监听");
                }
                else
                {
                    _host.Lan.Start();
                    _host.Log.Info("Settings", $"局域网服务已按新端口重启：{_host.Lan.Port}");
                }
            }
            catch (Exception ex)
            {
                _host.Log.Exception("Settings", ex, "重启局域网服务失败");
            }

            RefreshDiagnostics();
        });
        RefreshDiagnosticsCommand = new RelayCommand(RefreshDiagnostics);
        RefreshPortsCommand = new RelayCommand(RefreshPorts);
        KillAllPortOwnersCommand = new RelayCommand(KillAllPortOwners);
        CopyDiagnosticsCommand = new RelayCommand(() =>
        {
            try
            {
                Clipboard.SetText(_diagnosticText + Environment.NewLine + _diagnosticPorts);
            }
            catch (Exception ex)
            {
                _host.Log.Warn("Settings", $"复制诊断信息失败：{ex.Message}");
            }
        });

        TestNoticeSoundCommand = new RelayCommand(() => _host.PlayNoticeSound());
        CheckUpdateCommand = new RelayCommand(() => _ = CheckUpdateAsync(), () => !_updateBusy);
        InstallUpdateCommand = new RelayCommand(
            () => _ = InstallUpdateAsync(),
            () => _pendingUpdate is not null && !_updateBusy);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private AppSettings S => _host.Settings.Current;

    // ── 通知 ─────────────────────────────────────────────────────────────

    public bool EnableNotificationSync
    {
        get => S.EnableNotificationSync;
        set => Save(s => s.EnableNotificationSync = value);
    }

    public bool ShowNotificationToast
    {
        get => S.ShowNotificationToast;
        set => Save(s => s.ShowNotificationToast = value);
    }

    public bool NoticeSound
    {
        get => S.NoticeSound;
        set
        {
            Save(s => s.NoticeSound = value);
            if (value)
            {
                _host.PlayNoticeSound();
            }
        }
    }

    /// <summary>
    /// 全屏（玩游戏 / 放 PPT / 全屏视频）时的通知行为：0 不弹 / 1 透明弹（默认）/ 2 和平时一样。
    /// 判据在 <c>Interop/FullScreenDetector</c>，每次弹之前现问，进游戏立刻生效。
    /// </summary>
    public int NoticeFullScreenMode
    {
        get => Math.Clamp(S.NoticeFullScreenMode, 0, 2);
        set
        {
            Save(s => s.NoticeFullScreenMode = Math.Clamp(value, 0, 2));
            OnPropertyChanged(nameof(IsFullScreenBackdropEnabled));
            OnPropertyChanged(nameof(NoticeFullScreenModeText));
            ScheduleNoticeStylePreview();
        }
    }

    /// <summary>选「透明弹」时全屏透明度滑杆才可用。</summary>
    public bool IsFullScreenBackdropEnabled => NoticeFullScreenMode == 1;

    public string NoticeFullScreenModeText => NoticeFullScreenMode switch
    {
        0 => "全屏时不弹也不响，通知只进列表。",
        1 => "全屏时以透明卡片弹出，透明度用下面这条滑杆调。",
        _ => "全屏时和平时完全一样。",
    };

    /// <summary>全屏透明弹的透明度（30%–100%，100% 就是实心）。</summary>
    public int NoticeFullScreenBackdropPercent
    {
        get => (int)Math.Round(Math.Clamp(S.NoticeFullScreenBackdrop, 0.3, 1.0) * 100);
        set
        {
            var percent = Math.Clamp(value, 30, 100);
            if (NoticeFullScreenBackdropPercent == percent)
            {
                return;
            }

            Save(s => s.NoticeFullScreenBackdrop = percent / 100.0);
            OnPropertyChanged(nameof(NoticeFullScreenBackdropText));
            ScheduleNoticeStylePreview();
        }
    }

    public string NoticeFullScreenBackdropText => $"{NoticeFullScreenBackdropPercent}%";

    /// <summary>通知浮层背景：0 = 实心、1 = 半透明、2 = 大部分透明（只影响自绘浮层）。</summary>
    public int NoticeBackdropIndex
    {
        get => S.NoticeToastBackdrop switch
        {
            <= 0.75 => 2,
            <= 0.92 => 1,
            _ => 0,
        };
        set
        {
            Save(s => s.NoticeToastBackdrop = value switch
            {
                2 => 0.6,
                1 => 0.85,
                _ => 1.0,
            });
            OnPropertyChanged(nameof(NoticeBackdropText));
            ScheduleNoticeStylePreview();
        }
    }

    public string NoticeBackdropText => NoticeBackdropIndex switch
    {
        2 => "背景大部分透明，文字保留；桌面透出来更明显。",
        1 => "背景半透明，介于实心与透明之间。",
        _ => "实心卡片（默认），和通知页的卡片一致。",
    };

    /// <summary>
    /// 自绘通知提示音的音量（0–100，默认 80），改一下立刻生效。
    ///
    /// <para>滑杆拖动时<b>不</b>每格都响 —— 拖一次会连续触发几十次 setter；这里用 350ms 去抖，
    /// 停手之后才试听一声，听感上就是「松手就听到新音量」。</para>
    ///
    /// <para>0 = 静音（但不动「提示音」开关本身）：设成 0 之后真的不播，
    /// 不会退化成系统 MessageBeep，否则「拉到 0 还有声」就是个 bug。</para>
    /// </summary>
    public int NoticeVolume
    {
        get => Math.Clamp(S.NoticeVolume, 0, 100);
        set
        {
            var volume = Math.Clamp(value, 0, 100);
            if (S.NoticeVolume == volume)
            {
                return;
            }

            _host.NoticeVolume = volume;        // 落盘 + 立刻生效（NoticeChime.Volume）

            // 不在这里对 NoticeVolume 发 PropertyChanged：值本来就是滑杆给的，
            // 拖动中回写会让 Thumb 跳一下；只刷新右侧那个百分比就够了。
            OnPropertyChanged(nameof(NoticeVolumeText));
            ScheduleNoticeVolumePreview();
        }
    }

    /// <summary>滑杆右侧那个百分比。</summary>
    public string NoticeVolumeText => Math.Clamp(S.NoticeVolume, 0, 100) switch
    {
        0 => "静音",
        var v => $"{v}%",
    };

    /// <summary>0 = 汇总一条 / 1 = 逐条弹 / 2 = 只进列表。</summary>
    public int StartupNoticeMode
    {
        get => S.StartupNoticeMode is >= 0 and <= 2 ? S.StartupNoticeMode : 2;
        set => Save(s => s.StartupNoticeMode = value is >= 0 and <= 2 ? value : 2);
    }

    public bool NoticeToastOverlay
    {
        get => S.NoticeToastOverlay;
        set
        {
            if (S.NoticeToastOverlay == value)
            {
                return;
            }

            Save(s => s.NoticeToastOverlay = value);
            OnPropertyChanged(nameof(NoticeToastOverlay));
            OnPropertyChanged(nameof(IsOverlayToastMode));
            OnPropertyChanged(nameof(IsSystemToastMode));
            OnPropertyChanged(nameof(NoticeModeText));
            OnPropertyChanged(nameof(NoticeStyleIndex));
        }
    }

    /// <summary>自绘浮层模式（设置页按它显示停留时间输入框和浮层外观）。</summary>
    public bool IsOverlayToastMode => S.NoticeToastOverlay;

    /// <summary>系统通知模式（设置页只显示系统停留时间选项，隐藏自绘浮层外观）。</summary>
    public bool IsSystemToastMode => !S.NoticeToastOverlay;

    /// <summary>弹出形式：0 = 系统通知 / 1 = 应用内浮层（自绘）。设置页用这个下标切换。</summary>
    public int NoticeStyleIndex
    {
        get => S.NoticeToastOverlay ? 1 : 0;
        set => NoticeToastOverlay = value == 1;
    }

    /// <summary>
    /// 自绘浮层的停留秒数：程序自己控制窗口，2–60 任意填；
    /// 系统通知做不到这个粒度，Windows 只认 5/15/30 三档（见 SystemToastSecondsIndex）。
    /// </summary>
    public int NoticeToastSeconds
    {
        get => Math.Clamp(S.NoticeToastSeconds, 2, 60);
        set
        {
            var seconds = Math.Clamp(value, 2, 60);
            if (S.NoticeToastSeconds == seconds)
            {
                return;
            }

            Save(s => s.NoticeToastSeconds = seconds);
            OnPropertyChanged();
            OnPropertyChanged(nameof(NoticeModeText));
        }
    }

    public string NoticeModeText => S.NoticeToastOverlay
        ? "应用内浮层由程序自己绘制，带手机应用图标；锁屏和专注助手看不到。"
        : "系统通知会走 Windows Toast，进入通知中心并跟随系统勿扰；通知通道不可用时会自动退回自绘浮层。";

    /// <summary>自绘通知内容高度自适应（Beta，默认关闭，需手动开启）。</summary>
    public bool NoticeToastAutoHeightBeta
    {
        get => S.NoticeToastAutoHeightBeta;
        set
        {
            if (S.NoticeToastAutoHeightBeta == value)
            {
                return;
            }

            Save(s => s.NoticeToastAutoHeightBeta = value);
            OnPropertyChanged();
            ScheduleNoticeStylePreview();
        }
    }

    /// <summary>自适应开启时通知窗口允许的最高高度（DIP，140–600，默认 240）。</summary>
    public int NoticeToastMaxHeight
    {
        get => Math.Clamp(S.NoticeToastMaxHeight, 140, 600);
        set
        {
            var height = Math.Clamp(value, 140, 600);
            if (Math.Clamp(S.NoticeToastMaxHeight, 140, 600) == height)
            {
                return;
            }

            Save(s => s.NoticeToastMaxHeight = height);
            OnPropertyChanged(nameof(NoticeToastMaxHeightText));
            ScheduleNoticeStylePreview();
        }
    }

    public string NoticeToastMaxHeightText => $"{NoticeToastMaxHeight} DIP";

    /// <summary>Windows 自己的通知显示时间（HKCU\Control Panel\Accessibility\MessageDuration），只认 5/15/30。</summary>
    public int SystemToastSecondsIndex
    {
        get => ReadSystemToastSeconds() switch { 5 => 0, 15 => 1, 30 => 2, _ => 1 };
        set
        {
            var seconds = value switch { 0 => 5, 1 => 15, 2 => 30, _ => 15 };
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Accessibility");
                key?.SetValue("MessageDuration", seconds, RegistryValueKind.DWord);
            }
            catch (Exception ex)
            {
                _host.Log.Warn("Settings", $"写系统通知时长失败：{ex.Message}");
            }

            OnPropertyChanged();
        }
    }

    // ── 文件与传输 ───────────────────────────────────────────────────────

    public string SharedFolder
    {
        get => S.SharedFolder;
        set => Save(s => s.SharedFolder = NormalizeFolder(value, s.SharedFolder));
    }

    public string DownloadFolder
    {
        get => S.DownloadFolder;
        set => Save(s => s.DownloadFolder = NormalizeFolder(value, s.DownloadFolder));
    }

    public bool EnableSendToMenu
    {
        get => S.EnableSendToMenu;
        set
        {
            if (S.EnableSendToMenu == value)
            {
                return;
            }

            try
            {
                SendToMenuService.Sync(value, Environment.ProcessPath, _host.Log);
                Save(s => s.EnableSendToMenu = value);
            }
            catch (Exception ex)
            {
                _host.Log.Exception("Settings", ex, "更新右键发送到菜单失败");
            }

            OnPropertyChanged(nameof(EnableSendToMenu));
        }
    }

    /// <summary>
    /// 局域网 HTTP（47600）没有身份校验，是本程序唯一「任何人都能读写」的入口。
    /// 功能目前整体停用（<see cref="OHelper.Core.Net.LanLinkService.FeatureEnabled"/> 为 false）：
    /// 这里永远返回 false，忽略任何开启请求，并确保服务已停止。
    /// </summary>
    public bool AllowLanAccess
    {
        get => false;
        set
        {
            if (S.AllowLanAccess)
            {
                Save(s => s.AllowLanAccess = false);
            }

            _ = ApplyLanAccessAsync(false);
            OnPropertyChanged(nameof(AllowLanAccess));
        }
    }

    private async Task ApplyLanAccessAsync(bool on)
    {
        try
        {
            if (on && OHelper.Core.Net.LanLinkService.FeatureEnabled)
            {
                if (!_host.Lan.IsRunning)
                {
                    _host.Lan.Start();
                }

                _host.Log.Info("Settings", $"已开启局域网访问：{_host.Lan.PrimaryUrl}");
            }
            else
            {
                await _host.Lan.StopAsync();
                _host.Log.Info("Settings", "局域网 HTTP 功能已停用/关闭：HTTP 端口不再监听");
            }
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Settings", ex, "切换局域网访问失败");
        }
    }

    public int LanPort
    {
        get => S.LanPort;
        set => Save(s => s.LanPort = value is >= 0 and <= 65535 ? value : 47600);
    }

    // ── 剪贴板 ───────────────────────────────────────────────────────────

    public bool EnableClipboardSync
    {
        get => S.EnableClipboardSync;
        set
        {
            Save(s =>
            {
                s.EnableClipboardSync = value;
                s.ClipboardSyncUserSet = true;   // 用户手动拨过，Normalize 不再纠正
            });
            _host.ClipboardSync.Configure(value);
            OnPropertyChanged();
        }
    }

    // ── 声音 ─────────────────────────────────────────────────────────────

    private void LoadVolume()
    {
        try
        {
            _volumeLevel = _volumeController.GetVolume();
            _muted = _volumeController.GetMute();
        }
        catch (Exception ex)
        {
            _host.Log.Warn("Settings", $"读取系统音量失败：{ex.Message}");
        }

        OnPropertyChanged(nameof(Volume));
        OnPropertyChanged(nameof(MuteButtonText));
        OnPropertyChanged(nameof(VolumeHint));
    }

    public double Volume
    {
        get => _volumeLevel;
        set
        {
            var level = Math.Round(Math.Clamp(value, 0, 100));
            if (Math.Abs(_volumeLevel - level) < 0.01) return;

            _volumeLevel = level;
            _volumeController.SetVolume((int)level);
            OnPropertyChanged();
        }
    }

    public string MuteButtonText => _muted ? "取消静音" : "静音";

    public string VolumeHint => _volumeController.IsAvailable
        ? "改的是本机系统音量（和 Windows 音量条是同一个），投屏的声音也走它。"
        : "本机音量接口不可用（没有音频输出设备时会出现），这一栏改不动。";

    // ── 安全与信任 ───────────────────────────────────────────────────────

    public bool RequireCastApproval
    {
        get => S.RequireCastApproval;
        set => Save(s => s.RequireCastApproval = value);
    }

    public ObservableCollection<string> TrustedDevices { get; } = new();

    public bool HasTrustedDevices => TrustedDevices.Count > 0;

    public string TrustedEmptyText => "还没有受信任的设备。无感连接只会自动连接受信任设备；第一次请在设备页手动选择手机，在电脑上确认身份并选择“允许并记住”。";

    private void RefreshTrusted()
    {
        TrustedDevices.Clear();
        foreach (var entry in _trusted.All.Where(e => e.IsTrusted).OrderByDescending(e => e.LastSeen))
        {
            TrustedDevices.Add(string.IsNullOrWhiteSpace(entry.Address)
                ? entry.Name
                : $"{entry.Name} · {entry.Address}");
        }

        OnPropertyChanged(nameof(HasTrustedDevices));
        OnPropertyChanged(nameof(TrustedEmptyText));
    }

    // ── 本机与外观 ───────────────────────────────────────────────────────

    public string DeviceName
    {
        get => S.DeviceName;
        set
        {
            var name = (value ?? string.Empty).Trim();
            if (name.Length == 0 || name == S.DeviceName) return;
            Save(s => s.DeviceName = name);
        }
    }

    /// <summary>0 = 跟随系统 / 1 = 浅色 / 2 = 深色。</summary>
    public int ThemeIndex
    {
        get => S.Theme switch { "Light" => 1, "Dark" => 2, _ => 0 };
        set
        {
            var theme = value switch { 1 => "Light", 2 => "Dark", _ => "System" };
            Save(s => s.Theme = theme);
            ThemeManager.Apply(ThemeManager.ResolveDark(theme));
        }
    }

    public ObservableCollection<AccentPreset> AccentOptions { get; }

    public AccentPreset? SelectedAccent
    {
        get => _selectedAccent;
        set
        {
            if (value is null || ReferenceEquals(value, _selectedAccent))
            {
                return;
            }

            _selectedAccent = value;
            AccentSettings.Set(value.Hex);
            OnPropertyChanged();
        }
    }

    public bool AutoStartDiscovery
    {
        get => S.AutoStartDiscovery;
        set => Save(s => s.AutoStartDiscovery = value);
    }

    /// <summary>连接方式：0 = 无感连接（默认，自动发现并列出设备，只自动连接已信任设备）/ 1 = 有感连接（手动选择或输入 IP）。</summary>
    public int ConnectionModeIndex
    {
        get => string.Equals(S.ConnectionMode, ConnectionModes.Manual, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        set
        {
            var mode = value == 1 ? ConnectionModes.Manual : ConnectionModes.Senseless;
            if (string.Equals(S.ConnectionMode, mode, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Save(s => s.ConnectionMode = mode);
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 自动扫描已连接的耳机：每 3 秒看一次 Windows 蓝牙里已连接的受支持耳机，
    /// 发现后自动接管；连接后是否弹精简耳机卡由快捷面板耳机页的齿轮菜单控制。默认开启。
    /// </summary>
    public bool AutoScanEarbuds
    {
        get => EarbudsHost.Current.AutoDetectEnabled;
        set
        {
            EarbudsHost.Current.SetAutoDetect(value);
            OnPropertyChanged();
        }
    }

    public bool RunAtStartup
    {
        get => S.RunAtStartup;
        set
        {
            Save(s => s.RunAtStartup = value);
            ApplyRunAtStartup(value);
        }
    }

    /// <summary>关闭按钮是收进托盘还是退出。改完立刻影响主窗口，不用重启。</summary>
    public bool MinimizeToTray
    {
        get => S.MinimizeToTrayOnClose;
        set
        {
            Save(s => s.MinimizeToTrayOnClose = value);
            if (Application.Current?.MainWindow is ShellWindow shell)
            {
                shell.MinimizeToTray = value;
            }
        }
    }

    /// <summary>开始运行时只挂托盘、不弹主窗口。下次启动生效。</summary>
    public bool StartMinimized
    {
        get => S.StartMinimized;
        set => Save(s => s.StartMinimized = value);
    }

    // ── 数据位置 ─────────────────────────────────────────────────────────

    public bool StoragePortable
    {
        get => CoreAppPaths.PreferredStorage == CoreAppPaths.StoragePreference.Portable;
        set
        {
            if (value) SetStorage(CoreAppPaths.StoragePreference.Portable);
        }
    }

    public bool StorageAppData
    {
        get => CoreAppPaths.PreferredStorage == CoreAppPaths.StoragePreference.AppData;
        set
        {
            if (value) SetStorage(CoreAppPaths.StoragePreference.AppData);
        }
    }

    public string ConfigPath => CoreAppPaths.ConfigDirectory;

    public string StorageHint =>
        $"当前：{CoreAppPaths.ConfigDirectory}。默认放程序目录 data\\config（便携，跟着程序走、好取证）；"
        + "切到 AppData 后下次启动生效，配置会一并迁移 —— 耳机（Earbuds）的 config.ini 也跟随这里。";

    private void SetStorage(CoreAppPaths.StoragePreference preference)
    {
        try
        {
            CoreAppPaths.SetPreferredStorage(preference);
            OHelper.Wpf.Earbuds.AppPaths.FollowStorageSwitch(
                preference == CoreAppPaths.StoragePreference.AppData);
        }
        catch (Exception ex)
        {
            _host.Log.Warn("Settings", $"切换数据位置失败：{ex.Message}");
        }

        OnPropertyChanged(nameof(StoragePortable));
        OnPropertyChanged(nameof(StorageAppData));
        OnPropertyChanged(nameof(ConfigPath));
        OnPropertyChanged(nameof(StorageHint));
    }

    // ── 日志 ─────────────────────────────────────────────────────────────

    public ObservableCollection<LogCategoryOption> LogCategories { get; }

    /// <summary>
    /// 日志级别：0 = 只记错误（默认）/ 1 = 警告和错误 / 2 = 全部 Info / 3 = 连调试都记。
    ///
    /// 存在 WPF 自己的 <c>data/config/log-level.txt</c>（见 <see cref="Hosting.LogLevelStore"/>），
    /// 不写 Core 的 settings.json —— 那份和 WinUI 共用，字段语义会打架。
    /// </summary>
    public int LogMinLevelIndex
    {
        get => Hosting.LogLevelStore.Load() switch
        {
            LogLevel.Warn => 1,
            LogLevel.Info => 2,
            LogLevel.Debug => 3,
            _ => 0,
        };
        set
        {
            var level = value switch
            {
                1 => LogLevel.Warn,
                2 => LogLevel.Info,
                3 => LogLevel.Debug,
                _ => LogLevel.Error,
            };

            Hosting.LogLevelStore.Save(level);
            _host.Log.MinimumLevel = level;

            OnPropertyChanged();
            OnPropertyChanged(nameof(LogCategorySummary));
        }
    }

    public string LogCategorySummary
    {
        get
        {
            var picked = LogCategories.Where(c => c.IsEnabled).Select(c => c.Name).ToList();
            var level = LogMinLevelIndex switch
            {
                1 => "警告和错误",
                2 => "全部（含信息）",
                3 => "全部（含调试）",
                _ => "只记错误",
            };

            return picked.Count == 0
                ? $"当前级别：{level}；模块 Info 一个都没勾，勾选后该模块的 Info 才会落盘（级别要放到「全部」）。"
                : $"当前级别：{level}；已勾 {picked.Count} 个模块（{string.Join("、", picked)}）可记 Info。";
        }
    }

    public void SelectAllLogCategories(bool selected)
    {
        foreach (var option in LogCategories)
        {
            option.Apply(selected);
        }

        _host.Settings.Update(s =>
        {
            s.LogSaveCategories = selected
                ? LogCategories.Select(c => c.Name).ToList()
                : new List<string>();
        });

        ApplyLogFilter();
        OnPropertyChanged(nameof(LogCategorySummary));
    }

    internal bool IsLogCategoryEnabled(string key) =>
        S.LogSaveCategories?.Contains(key, StringComparer.OrdinalIgnoreCase) == true;

    internal void SetLogCategory(string key, bool enabled)
    {
        _host.Settings.Update(s =>
        {
            s.LogSaveCategories ??= new List<string>();
            if (enabled)
            {
                if (!s.LogSaveCategories.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    s.LogSaveCategories.Add(key);
                }
            }
            else
            {
                s.LogSaveCategories.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            }
        });

        ApplyLogFilter();
        OnPropertyChanged(nameof(LogCategorySummary));
    }

    /// <summary>
    /// 把设置里的日志类型白名单真正交给 LogService。
    /// 之前只写进 settings.json、从来没调用过 <c>Log.Filter.Apply</c> ——
    /// 结果是「默认只保存警告和错误」这句话形同虚设，ONet 每帧十几 KB 的十六进制照写不误。
    /// </summary>
    private void ApplyLogFilter() => _host.Log.Filter.Apply(S.LogSaveCategories);

    // ── 诊断 ─────────────────────────────────────────────────────────────

    public string DiagnosticText => _diagnosticText;

    public string DiagnosticPorts => _diagnosticPorts;

    // ── 端口占用（官方 OPPO 互联 抢 10152 / 46999 / 7236）──────────────

    public ObservableCollection<PortOccupant> PortOccupants { get; } = new();

    public bool HasPortOccupants => PortOccupants.Count > 0;

    public string PortStatus
    {
        get => _portStatus;
        private set
        {
            _portStatus = value;
            OnPropertyChanged();
        }
    }

    private static int[] RequiredPorts =>
        [OnetChannel.DefaultPort, AppHost.DataBusListenPort, OdmfServer.DefaultPort];

    /// <summary>
    /// 重新探测三个端口。必须排除本程序自己的 PID：监听成功后占用者就是我们自己，
    /// 不排掉会把用户自己的进程列出来、甚至被「结束全部」杀掉。
    /// </summary>
    public void RefreshPorts()
    {
        PortOccupants.Clear();

        var lines = new List<string>();
        foreach (var port in RequiredPorts)
        {
            var owners = LocalNetGuard.DescribePortOccupants(port);
            var others = owners.Where(o => o.Pid != Environment.ProcessId).ToList();

            if (others.Count == 0)
            {
                lines.Add($"{port}：可用（" + (owners.Count > 0 ? "本程序在监听" : "没人监听") + "）");
                continue;
            }

            foreach (var owner in others)
            {
                PortOccupants.Add(owner);
            }

            lines.Add($"{port}：被 {string.Join("、", others.Select(o => o.Title))} 占用");
        }

        PortStatus = string.Join("；", lines);
        OnPropertyChanged(nameof(HasPortOccupants));
    }

    /// <summary>结束单个占用进程；结束后自动重测（本程序监听会自己重试恢复）。</summary>
    public void KillPortOwner(PortOccupant? occupant)
    {
        if (occupant is null)
        {
            return;
        }

        var ok = LocalNetGuard.KillOccupant(occupant.Pid, out var message);
        _host.Log.Info("Settings", $"结束端口占用进程：{message}");
        RefreshPorts();

        if (ok)
        {
            PortStatus = message + "；端口监听会在几秒内自动恢复，连接一次手机即可。";
        }
        else
        {
            PortStatus = message;
        }
    }

    /// <summary>一键结束所有非本程序的占用进程（官方那两个守护进程）。</summary>
    public void KillAllPortOwners()
    {
        if (PortOccupants.Count == 0)
        {
            RefreshPorts();
            if (PortOccupants.Count == 0)
            {
                PortStatus = "没有其它进程占用 10152 / 46999 / 7236。";
                return;
            }
        }

        var messages = new List<string>();
        foreach (var occupant in PortOccupants.ToList())
        {
            LocalNetGuard.KillOccupant(occupant.Pid, out var message);
            messages.Add(message);
        }

        _host.Log.Info("Settings", "一键结束端口占用：" + string.Join("；", messages));
        RefreshPorts();
        PortStatus = string.Join("；", messages);
    }

    public void RefreshDiagnostics()
    {
        _diagnosticText = string.Join(Environment.NewLine,
        [
            $"局域网服务：{(_host.Lan.IsRunning ? "运行中" : "未运行")} · 端口 {_host.Lan.Port} · {_host.Lan.PrimaryUrl}",
            $"adb：{(_host.Adb.IsAvailable ? _host.Adb.AdbPath : "未找到（只影响 scrcpy / 设备列表）")}",
            $"稳定：{StabilityGuard.Describe()}",
            $"配置：{CoreAppPaths.ConfigDirectory}",
            $"日志：{CoreAppPaths.LogDirectory}",
        ]);

        _diagnosticPorts = string.Join(Environment.NewLine,
        [
            PortState(10152),
            PortState(46999),
            PortState(7236),
        ]);

        OnPropertyChanged(nameof(DiagnosticText));
        OnPropertyChanged(nameof(DiagnosticPorts));
    }

    private static string PortState(int port)
    {
        var owners = LocalNetGuard.DescribePortOccupants(port);
        var others = owners.Where(o => o.Pid != Environment.ProcessId).ToList();
        if (others.Count > 0)
        {
            return $"{port}：被 {string.Join("、", others.Select(o => o.Title))} 占用";
        }

        if (owners.Count > 0)
        {
            return $"{port}：正常（本程序在监听）";
        }

        try
        {
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            listener.Stop();
            return $"{port}：空闲";
        }
        catch
        {
            return $"{port}：无法绑定（可能被系统保留）";
        }
    }

    // ── 关于 / 更新 ───────────────────────────────────────────────────────

    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set
        {
            _updateStatusText = value;
            OnPropertyChanged();
        }
    }

    public Visibility UpdateInstallVisibility =>
        _pendingUpdate is not null ? Visibility.Visible : Visibility.Collapsed;

    public string CheckUpdateButtonText => _updateBusy ? "检查中..." : "检查更新";

    public string InstallUpdateButtonText => _updateBusy ? "下载中..." : "下载并更新";

    public string VersionText =>
        $"OHelper {Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)}（WPF / .NET {Environment.Version.ToString(2)}）";

    public string AuthorText => "作者：qimlisky";

    public string StatusText => $"改动自动保存 · {CoreAppPaths.SettingsFile}";

    // ── 命令 ─────────────────────────────────────────────────────────────

    public RelayCommand OpenSharedFolderCommand { get; }
    public RelayCommand OpenDownloadFolderCommand { get; }
    public RelayCommand OpenConfigFolderCommand { get; }
    public RelayCommand OpenLogFolderCommand { get; }
    public RelayCommand ToggleMuteCommand { get; }
    public RelayCommand RestartLanCommand { get; }
    public RelayCommand RefreshDiagnosticsCommand { get; }
    public RelayCommand RefreshPortsCommand { get; }
    public RelayCommand KillAllPortOwnersCommand { get; }
    public RelayCommand CopyDiagnosticsCommand { get; }
    public RelayCommand CheckUpdateCommand { get; }
    public RelayCommand InstallUpdateCommand { get; }

    /// <summary>设置页「试听」按钮：按当前音量响一声，不受节流限制。</summary>
    public RelayCommand TestNoticeSoundCommand { get; }

    // ── 更新 ─────────────────────────────────────────────────────────────

    private async Task CheckUpdateAsync()
    {
        if (_updateBusy)
        {
            return;
        }

        _updateBusy = true;
        _pendingUpdate = null;
        UpdateStatusText = "正在检查更新...";
        RefreshUpdateState();

        try
        {
            var plan = await _updates.CheckAsync();
            if (plan is null)
            {
                UpdateStatusText = $"当前已是最新版本（{UpdateService.CurrentVersion}）。";
            }
            else
            {
                _pendingUpdate = plan;
                var packageText = plan.IsPatch ? "增量包" : "完整包";
                UpdateStatusText =
                    $"发现新版本 {plan.Version}，将使用{packageText}下载（{FormatUpdateSize(plan.Asset.Size)}）。";
            }
        }
        catch (Exception ex)
        {
            _host.Log.Warn("Update", $"检查更新失败：{ex.Message}");
            UpdateStatusText = "检查更新失败：" + ex.Message;
        }
        finally
        {
            _updateBusy = false;
            RefreshUpdateState();
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (_updateBusy || _pendingUpdate is null)
        {
            return;
        }

        var plan = _pendingUpdate;
        var owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
            ?? Application.Current?.MainWindow;
        var allowed = Views.ConfirmWindow.Ask(
            "更新 OHelper",
            $"下载并安装 OHelper {plan.Version}？\n\n更新期间程序会退出并自动重启，本地配置、设备和日志都不会丢失。",
            okText: "下载并更新",
            owner: owner);
        if (!allowed)
        {
            return;
        }

        _updateBusy = true;
        UpdateStatusText = "正在下载更新包...";
        RefreshUpdateState();

        try
        {
            var progress = new Progress<double>(value =>
            {
                UpdateStatusText = $"正在下载更新包... {value * 100:0}%";
            });
            var package = await _updates.DownloadAsync(plan, progress);
            UpdateStatusText = "下载完成，正在启动更新并重启程序...";
            _updates.LaunchApplyScript(package, plan);
            _host.Log.Info("Update", $"开始应用更新：{plan.CurrentVersion} → {plan.Version}（{(plan.IsPatch ? "增量包" : "完整包")}）");
            await Task.Delay(250);
            OHelper.Wpf.App.ExitCompletely();
        }
        catch (Exception ex)
        {
            _host.Log.Warn("Update", $"下载或应用更新失败：{ex.Message}");
            UpdateStatusText = "更新失败：" + ex.Message;
            _updateBusy = false;
            RefreshUpdateState();
        }
    }

    private void RefreshUpdateState()
    {
        CheckUpdateCommand.RaiseCanExecuteChanged();
        InstallUpdateCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(UpdateInstallVisibility));
        OnPropertyChanged(nameof(CheckUpdateButtonText));
        OnPropertyChanged(nameof(InstallUpdateButtonText));
    }

    private static string FormatUpdateSize(long bytes)
    {
        const double kb = 1024.0;
        const double mb = kb * 1024.0;
        const double gb = mb * 1024.0;
        if (bytes >= gb)
        {
            return $"{bytes / gb:0.0} GB";
        }

        if (bytes >= mb)
        {
            return $"{bytes / mb:0.0} MB";
        }

        if (bytes >= kb)
        {
            return $"{bytes / kb:0.0} KB";
        }

        return $"{bytes} B";
    }

    // ── 内部 ─────────────────────────────────────────────────────────────

    private void Save(Action<AppSettings> mutate)
    {
        _host.Settings.Update(mutate);
        OnPropertyChanged(string.Empty);
    }

    /// <summary>
    /// 调通知样式（背景/全屏透明度）后，在**通知真正弹出的位置**弹一条预览，
    /// 用当前设置的不透明度（#451）。停手 260ms 才弹，拖动时不会刷屏。
    /// </summary>
    private void ScheduleNoticeStylePreview()
    {
        _noticeStylePreview.Stop();
        _noticeStylePreview.Start();
    }

    /// <summary>拖音量滑杆：先攒 350ms，停手再响，免得连续响几十声。</summary>
    private void ScheduleNoticeVolumePreview()
    {
        _noticeVolumePreview.Stop();
        _noticeVolumePreview.Start();
    }

    private static string NormalizeFolder(string? value, string fallback)
    {
        var text = (value ?? string.Empty).Trim();
        return text.Length == 0 ? fallback : text;
    }

    private void OpenFolder(string? path)
    {
        try
        {
            var target = string.IsNullOrWhiteSpace(path) ? CoreAppPaths.Root : path;
            Directory.CreateDirectory(target);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _host.Log.Warn("Settings", $"打开目录失败：{ex.Message}");
        }
    }

    private int ReadSystemToastSeconds()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Accessibility");
            return key?.GetValue("MessageDuration") is int value ? value : 15;
        }
        catch
        {
            return 15;
        }
    }

    private void ApplyRunAtStartup(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (key is null) return;

            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    // --tray：开机这一轮只进托盘，不弹主窗口；App 里按命令行判断，不回写设置。
                    key.SetValue("OHelper", $"\"{exe}\" --tray");
                }
            }
            else
            {
                key.DeleteValue("OHelper", throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            _host.Log.Warn("Settings", $"写入开机自启失败：{ex.Message}");
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>日志白名单里的一个模块。</summary>
public sealed class LogCategoryOption : INotifyPropertyChanged
{
    private readonly SettingsViewModel _owner;
    private bool _enabled;

    internal LogCategoryOption(string name, string description, SettingsViewModel owner)
    {
        Name = name;
        Description = description;
        _owner = owner;
    }

    public string Name { get; }

    public string Description { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsEnabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
            _owner.SetLogCategory(Name, value);
        }
    }

    internal void RefreshFromSettings()
    {
        _enabled = _owner.IsLogCategoryEnabled(Name);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
    }

    internal void Apply(bool value)
    {
        if (_enabled == value) return;
        _enabled = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
    }
}
