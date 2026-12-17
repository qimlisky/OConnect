using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using OConnect.Core.Devices;
using OConnect.Core.Tools;
using OConnect.Wpf.Hosting;

namespace OConnect.Wpf.Views;

/// <summary>scrcpy 页：参数、设备/应用列表、启动/停止、输出全部接真实进程。</summary>
public partial class ScrcpyView : UserControl
{
    private readonly AppHost _host = AppHost.Current;
    private bool _ready;

    public ScrcpyView()
    {
        InitializeComponent();

        _host.Scrcpy.OutputReceived += OnOutput;
        _host.Scrcpy.Exited += OnExited;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private ScrcpyService Service => _host.Scrcpy;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            _ready = true;
            ApplySettingsToControls();
        }

        RefreshEnvironment();
        UpdateCommandPreview();
        _ = RefreshDevicesAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // 页面切走不杀进程：scrcpy 是独立窗口，用户可能正在用。
        UpdateRunState();
    }

    /// <summary>页面实例被丢弃前调用：退掉 scrcpy 的输出/退出订阅，页面才能被回收。</summary>
    public void DetachHost()
    {
        _host.Scrcpy.OutputReceived -= OnOutput;
        _host.Scrcpy.Exited -= OnExited;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
    }

    // ── 设置 ↔ 控件 ─────────────────────────────────────────────────────

    private void ApplySettingsToControls()
    {
        var s = _host.Settings.Current;
        ScrcpyPathBox.Text = s.ScrcpyPath ?? string.Empty;
        BitRateBox.Text = s.ScrcpyBitRateMbps.ToString();
        MaxSizeBox.Text = s.ScrcpyMaxSize.ToString();
        StayAwakeCheck.IsChecked = s.ScrcpyStayAwake;
        TurnScreenOffCheck.IsChecked = s.ScrcpyTurnScreenOff;
        AlwaysOnTopCheck.IsChecked = s.ScrcpyAlwaysOnTop;
        FullscreenCheck.IsChecked = s.ScrcpyFullscreen;
        NoAudioCheck.IsChecked = s.ScrcpyNoAudio;
        ReadOnlyCheck.IsChecked = s.ScrcpyReadOnly;
        RecordPathBox.Text = s.ScrcpyRecordPath ?? string.Empty;
        VirtualMode.IsChecked = s.ScrcpyVirtualDisplay;
        MirrorMode.IsChecked = !s.ScrcpyVirtualDisplay;
        VirtualWidthBox.Text = s.ScrcpyVirtualWidth.ToString();
        VirtualHeightBox.Text = s.ScrcpyVirtualHeight.ToString();
        VirtualDpiBox.Text = s.ScrcpyVirtualDpi.ToString();
        ForceRestartCheck.IsChecked = s.ScrcpyStartAppForceRestart;
        RequireAudioCheck.IsChecked = s.ScrcpyRequireAudio;

        AudioCodecBox.SelectedIndex = (s.ScrcpyAudioCodec ?? string.Empty).ToLowerInvariant() switch
        {
            "aac" => 1,
            "opus" => 2,
            "flac" => 3,
            _ => 0,
        };

        VirtualPanel.Visibility = VirtualMode.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private ScrcpyOptions BuildOptions()
    {
        var s = _host.Settings.Current;
        var codec = (AudioCodecBox.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;

        return new ScrcpyOptions
        {
            Serial = (DeviceBox.SelectedItem as AdbDevice)?.Serial ?? string.Empty,
            MaxSize = ParseInt(MaxSizeBox.Text, 0),
            VideoBitRateMbps = ParseInt(BitRateBox.Text, s.ScrcpyBitRateMbps),
            StayAwake = StayAwakeCheck.IsChecked == true,
            TurnScreenOff = TurnScreenOffCheck.IsChecked == true,
            AlwaysOnTop = AlwaysOnTopCheck.IsChecked == true,
            Fullscreen = FullscreenCheck.IsChecked == true,
            NoAudio = NoAudioCheck.IsChecked == true,
            ReadOnly = ReadOnlyCheck.IsChecked == true,
            RecordPath = RecordPathBox.Text.Trim(),
            WindowTitle = "OConnect scrcpy",
            VirtualDisplay = VirtualMode.IsChecked == true,
            VirtualWidth = ParseInt(VirtualWidthBox.Text, s.ScrcpyVirtualWidth),
            VirtualHeight = ParseInt(VirtualHeightBox.Text, s.ScrcpyVirtualHeight),
            VirtualDpi = ParseInt(VirtualDpiBox.Text, s.ScrcpyVirtualDpi),
            NoVdSystemDecorations = true,
            StartApp = (AppBox.SelectedItem as ScrcpyApp)?.Package ?? string.Empty,
            StartAppForceRestart = ForceRestartCheck.IsChecked == true,
            AudioCodec = codec,
            RequireAudio = RequireAudioCheck.IsChecked == true,
        };
    }

    private void PersistOptions()
    {
        var o = BuildOptions();
        _host.Settings.Update(s =>
        {
            s.ScrcpyBitRateMbps = o.VideoBitRateMbps;
            s.ScrcpyMaxSize = o.MaxSize;
            s.ScrcpyStayAwake = o.StayAwake;
            s.ScrcpyTurnScreenOff = o.TurnScreenOff;
            s.ScrcpyAlwaysOnTop = o.AlwaysOnTop;
            s.ScrcpyFullscreen = o.Fullscreen;
            s.ScrcpyNoAudio = o.NoAudio;
            s.ScrcpyReadOnly = o.ReadOnly;
            s.ScrcpyRecordPath = o.RecordPath;
            s.ScrcpyVirtualDisplay = o.VirtualDisplay;
            s.ScrcpyVirtualWidth = o.VirtualWidth;
            s.ScrcpyVirtualHeight = o.VirtualHeight;
            s.ScrcpyVirtualDpi = o.VirtualDpi;
            s.ScrcpyStartApp = o.StartApp;
            s.ScrcpyStartAppForceRestart = o.StartAppForceRestart;
            s.ScrcpyAudioCodec = o.AudioCodec;
            s.ScrcpyRequireAudio = o.RequireAudio;
        });
    }

    // ── 设备 / 应用 ─────────────────────────────────────────────────────

    private async void OnRefreshDevices(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();

    private async Task RefreshDevicesAsync()
    {
        try
        {
            RunStateText.Text = "正在列 adb 设备…";
            var devices = await Service.ListDevicesAsync();
            var keep = (DeviceBox.SelectedItem as AdbDevice)?.Serial;

            DeviceBox.ItemsSource = devices;
            DeviceBox.SelectedItem = devices.FirstOrDefault(d => d.Serial == keep) ?? devices.FirstOrDefault();

            RunStateText.Text = devices.Count == 0
                ? "adb 没看到设备：插 USB 或开无线调试"
                : $"adb 设备 {devices.Count} 台";
        }
        catch (Exception ex)
        {
            RunStateText.Text = "列 adb 设备失败：" + ex.Message;
            _host.Log.Exception("Scrcpy", ex, "列 adb 设备失败");
        }

        UpdateRunState();
    }

    private async void OnRefreshApps(object sender, RoutedEventArgs e) => await RefreshAppsAsync();

    private async Task RefreshAppsAsync()
    {
        var serial = (DeviceBox.SelectedItem as AdbDevice)?.Serial;
        if (string.IsNullOrEmpty(serial))
        {
            AppHint.Text = "先选一台设备。";
            return;
        }

        try
        {
            AppHint.Text = "正在从 adb 拉应用列表…";
            var apps = await Service.ListAppsAsync(serial);
            AppBox.ItemsSource = apps;
            AppBox.SelectedItem = apps.FirstOrDefault();
            AppHint.Text = apps.Count == 0 ? "没拉到可启动的应用。" : $"共 {apps.Count} 个可启动应用";
        }
        catch (Exception ex)
        {
            AppHint.Text = "拉应用列表失败：" + ex.Message;
            _host.Log.Exception("Scrcpy", ex, "拉应用列表失败");
        }
    }

    private async void OnLaunchApp(object sender, RoutedEventArgs e)
    {
        if (AppBox.SelectedItem is not ScrcpyApp app)
        {
            AppHint.Text = "先选一个应用。";
            return;
        }

        await RunAdbAsync($"shell monkey -p {app.Package} -c android.intent.category.LAUNCHER 1", $"打开 {app.Package}");
    }

    // ── 启动 / 停止 ─────────────────────────────────────────────────────

    private void OnStart(object sender, RoutedEventArgs e)
    {
        if (!Service.IsAvailable)
        {
            RefreshEnvironment();
            RunStateText.Text = "找不到 scrcpy。请在「运行环境」里指定 scrcpy 目录。";
            return;
        }

        var options = BuildOptions();
        if (string.IsNullOrEmpty(options.Serial))
        {
            RunStateText.Text = "先选一台 adb 设备。";
            return;
        }

        PersistOptions();
        UpdateCommandPreview();

        if (Service.Start(options, out var error))
        {
            RunStateText.Text = $"scrcpy 已启动 · PID {Service.ProcessId}";
            StatusText.Text = $"scrcpy 已启动：{options.Serial}";
        }
        else
        {
            RunStateText.Text = "启动失败：" + error;
            StatusText.Text = "scrcpy 启动失败";
        }

        UpdateRunState();
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        Service.Stop();
        RunStateText.Text = "scrcpy 已停止";
        UpdateRunState();
    }

    private void OnExited(int code) => Dispatcher.BeginInvoke(() =>
    {
        RunStateText.Text = $"scrcpy 已退出（code {code}）";
        UpdateRunState();
    });

    private void OnOutput(string line) => Dispatcher.BeginInvoke(() =>
    {
        OutputBox.AppendText(line + Environment.NewLine);
        OutputBox.ScrollToEnd();
    });

    private void UpdateRunState()
    {
        if (Service.IsRunning)
        {
            RunStateText.Text = $"scrcpy 运行中 · PID {Service.ProcessId}";
        }
    }

    // ── adb ─────────────────────────────────────────────────────────────

    private async void OnAdbCommand(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
        {
            return;
        }

        try
        {
            switch (tag)
            {
                case "landscape":
                    await RunAdbAsync("shell settings put system accelerometer_rotation 0", "强制横屏");
                    await RunAdbAsync("shell settings put system user_rotation 1", "强制横屏");
                    break;
                case "portrait":
                    await RunAdbAsync("shell settings put system accelerometer_rotation 0", "强制竖屏");
                    await RunAdbAsync("shell settings put system user_rotation 0", "强制竖屏");
                    break;
                default:
                    await RunAdbAsync(tag, "adb 指令");
                    break;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "adb 指令失败：" + ex.Message;
            _host.Log.Exception("Scrcpy", ex, "adb 指令失败");
        }
    }

    private async Task RunAdbAsync(string arguments, string label)
    {
        var serial = (DeviceBox.SelectedItem as AdbDevice)?.Serial;
        if (string.IsNullOrEmpty(serial))
        {
            StatusText.Text = "先选一台 adb 设备。";
            return;
        }

        var full = $"-s {serial} {arguments}";
        var output = await Service.RunAdbAsync(full);
        StatusText.Text = string.IsNullOrWhiteSpace(output) ? $"{label}：完成" : $"{label}：{output.Trim()}";
    }

    // ── 运行环境 / 杂项 ─────────────────────────────────────────────────

    private void OnApplyScrcpyPath(object sender, RoutedEventArgs e)
    {
        var path = ScrcpyPathBox.Text.Trim();
        _host.Settings.Update(s => s.ScrcpyPath = path);
        Service.Refresh(path);
        RefreshEnvironment();
        StatusText.Text = Service.IsAvailable ? "scrcpy 路径已应用" : "这个路径下没有找到 scrcpy.exe";
    }

    private void RefreshEnvironment()
    {
        Service.Refresh(_host.Settings.Current.ScrcpyPath);

        EnvironmentText.Text = Service.IsAvailable
            ? "scrcpy 已找到。"
            : "没找到 scrcpy.exe。把 scrcpy 解压到任意目录，然后在下面指定那个目录或 exe 完整路径。";
        if (!string.IsNullOrEmpty(Service.LastError))
        {
            EnvironmentText.Text += " " + Service.LastError;
        }

        ToolPathsText.Text =
            $"scrcpy：{Service.ScrcpyExePath ?? "—"}\n" +
            $"adb：{Service.AdbExePath ?? "—"}\n" +
            $"状态：{(Service.IsRunning ? $"运行中 PID {Service.ProcessId}" : "未运行")}";
    }

    private void UpdateCommandPreview()
    {
        if (!_ready)
        {
            return;
        }

        var args = ScrcpyService.BuildArguments(BuildOptions());
        CommandPreview.Text = $"scrcpy {args}";
    }

    private void OnCopyCommand(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(CommandPreview.Text);
            StatusText.Text = "命令已复制";
        }
        catch (Exception ex)
        {
            StatusText.Text = "复制失败：" + ex.Message;
        }
    }

    private void OnClearOutput(object sender, RoutedEventArgs e) => OutputBox.Clear();

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (VirtualPanel is not null)
        {
            VirtualPanel.Visibility = VirtualMode.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateCommandPreview();
    }

    private void OnBrowseRecord(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "选择录制文件",
            Filter = "MP4 视频|*.mp4|所有文件|*.*",
            FileName = $"scrcpy-{DateTime.Now:yyyyMMdd-HHmmss}.mp4",
        };

        if (dialog.ShowDialog() == true)
        {
            RecordPathBox.Text = dialog.FileName;
            UpdateCommandPreview();
        }
    }

    private static int ParseInt(string text, int fallback) =>
        int.TryParse(text.Trim(), out var value) ? value : fallback;
}
