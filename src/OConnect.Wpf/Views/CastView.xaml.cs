using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OConnect.Core.Cast;
using OConnect.Core.Models;
using OConnect.Core.Net;
using OConnect.Wpf.Hosting;

namespace OConnect.Wpf.Views;

/// <summary>
/// 投屏页：对着 WinUI 的 CastPage 复刻。
/// 只接官方 ODMF(7236) 链路，不再把 scrcpy 当成投屏；scrcpy 是左侧独立栏目。
/// </summary>
public partial class CastView : UserControl
{
    private sealed class CastAppTile
    {
        public CastAppTile(PhoneAppItem item)
        {
            Item = item;
            Icon = WebpIconDecoder.ToBitmap(item.Icon);
        }

        public PhoneAppItem Item { get; }
        public string Id => Item.Id;
        public string DisplayName => Item.DisplayName;
        public string Package => Item.Package;
        public BitmapSource? Icon { get; }
    }

    private readonly AppHost _host = AppHost.Current;
    private readonly DispatcherTimer _statusTimer;
    private bool _busy;
    private bool _loadingCanvas;

    /// <summary>「开始投屏」已经发出去、但手机画面还没到：状态卡显示「正在等待画面」。</summary>
    private bool _awaitingCast;
    private DateTimeOffset _awaitingSince;

    /// <summary>超过这个时间还没出画面，就当这次请求没成，把按钮恢复成可点。</summary>
    private static readonly TimeSpan AwaitingTimeout = TimeSpan.FromSeconds(25);

    public CastView()
    {
        InitializeComponent();

        _statusTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _statusTimer.Tick += (_, _) => RefreshStatus();

        Loaded += (_, _) =>
        {
            LoadCanvasSelection();
            RefreshStatus();
            _statusTimer.Start();
            _ = RefreshAppsAsync();
        };
        Unloaded += (_, _) => _statusTimer.Stop();
    }

    /// <summary>页面实例被丢弃前调用：停掉状态轮询，页面才能被回收。</summary>
    public void DetachHost()
    {
        _statusTimer.Stop();
        _awaitingCast = false;
    }

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        RefreshStatus();
    }

    private async void OnRefreshApps(object sender, RoutedEventArgs e) => await RefreshAppsAsync();

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        // 正在投屏时这个按钮就是「结束投屏」，此时不需要再问一次。
        if (_host.Odmf.IsMediaSessionAlive)
        {
            _host.CastSession.EndCastByUser();
            _awaitingCast = false;
            RefreshStatus();
            return;
        }

        if (_awaitingCast && !_host.Odmf.IsMediaSessionAlive)
        {
            // 「等待画面」期间按钮是「取消等待」：撤掉这次请求，别让手机白采集。
            _awaitingCast = false;
            _host.CastSession.EndCastByUser("取消等待投屏");
            RefreshStatus();
            return;
        }

        if (!CastCapability.Supported)
        {
            StatusText.Text = "投屏已停用";
            DetailText.Text = CastCapability.UnsupportedNotice;
            return;
        }

        var device = ConnectedDevice();
        if (device is null)
        {
            StatusText.Text = "手机未连接";
            DetailText.Text = "先让手机和电脑连上（10152 / 46999 至少一条通道就绪），再点开始投屏。";
            DeviceText.Text = "当前设备：未连接";
            return;
        }

        if (_host.Settings.Current.RequireCastApproval
            && !ConfirmWindow.Ask(
                "确认投屏",
                $"把 {device.DisplayName} 的画面投到这台电脑？",
                okText: "开始投屏"))
        {
            return;
        }

        await RunBusyAsync("正在通知手机开始投屏…", async () =>
        {
            // 和 WinUI 的 AppServices.StartCastNow 对齐：
            // 先给 DataBus(46999) 置一次手动投屏意图，再主动推 rsp_odmf_key。
            _host.CastSession.PrepareForNewCast();
            _host.DataBus.RequestManualCast();
            var ok = await _host.DataBus.SendMirrorStartAsync();

            // 发出去了就进入「等待画面」状态：状态卡和按钮跟着变，
            // 手机真正出画面后（IsMediaSessionAlive）再切「正在投屏」。
            if (ok)
            {
                _awaitingCast = true;
                _awaitingSince = DateTimeOffset.Now;
            }
            else
            {
                _awaitingCast = false;
            }

            StatusText.Text = ok ? "已通知手机开始投屏" : "投屏请求没有发出去";
            DetailText.Text = ok
                ? "钥匙已推给手机，等手机拨 7236；画面会出现在独立的投屏窗口里。"
                : "DataBus(46999) 的 853 会话不可用：手机没连，或被官方 O+ Connect 占着。"
                  + "先从托盘完全退出官方客户端，等日志出现 DataBus 就绪再点。";
            RefreshStatus();
        });
    }

    private async void OnAppClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CastAppTile tile })
        {
            return;
        }

        var app = tile.Item;
        if (!CastCapability.Supported)
        {
            AppActionText.Text = CastCapability.UnsupportedNotice;
            return;
        }

        var device = ConnectedDevice();
        if (device is null)
        {
            AppActionText.Text = "手机未连接，发不了应用投屏。";
            return;
        }

        if (_host.Settings.Current.RequireCastApproval
            && !ConfirmWindow.Ask(
                "确认投屏",
                $"把 {device.DisplayName} 上的 {app.DisplayName} 投到这台电脑？",
                okText: "开始投屏"))
        {
            return;
        }

        await RunBusyAsync($"正在发「{app.DisplayName}」的投屏请求…", async () =>
        {
            // 起投这一刻把画布尺寸推给 Core（和 WinUI 的 StartAppCastAsync 一致）。
            var (w, h) = SelectedCanvasSize();
            OnetChannel.SetAppCastCanvas(w, h);
            _host.CastSession.PrepareForNewCast();

            var ok = await _host.DataBus.SendAppCastAsync(app.Id, app.DisplayName, start: true);
            AppActionText.Text = ok
                ? $"已发出「{app.DisplayName}」的应用投屏请求（{app.Id}）。"
                : _host.DataBus.HasBusSink
                    ? $"「{app.DisplayName}」发出去失败 —— 看日志 [APP]。"
                    : "没发出去：手机的数据通道（DataBus 10152/46999）没建立，"
                      + "通常是被官方 O+ Connect 占着。先从托盘完全退出官方客户端。";
        });
    }

    private async Task RefreshAppsAsync()
    {
        var address = _host.DataBus.PeerIp
                      ?? ConnectedDevice()?.Address;
        if (string.IsNullOrWhiteSpace(address))
        {
            AppListText.Text = "手机未连接，拉不到应用列表。先让设备连上，再点「从手机重新拉取」。";
            AppActionText.Text = string.Empty;
            return;
        }

        await RunBusyAsync("正在从手机拉应用列表…", async () =>
        {
            try
            {
                var apps = await PhoneAppListClient.FetchAsync(address);
                var tiles = apps.Select(a => new CastAppTile(a)).ToList();
                AppList.ItemsSource = tiles;
                AppListText.Text = tiles.Count == 0
                    ? "没拉到可投屏的应用。"
                    : $"已拉到 {tiles.Count} 个应用。点一个应用即可发起应用投屏。";
                AppActionText.Text = tiles.Count == 0
                    ? "手机 8080 的 /data/all_white_app 返回为空。"
                    : "来源：手机 HTTP /data/all_white_app（官方 PC 端同通路）。";
            }
            catch (Exception ex)
            {
                AppList.ItemsSource = null;
                AppListText.Text = "拉取失败：手机没连上，或手机 8080 的 /data 服务不可达。";
                AppActionText.Text = $"错误：{ex.Message}";
                _host.Log.Exception("Cast", ex, "拉取手机应用列表失败");
            }
        });
    }

    private async Task RunBusyAsync(string text, Func<Task> work)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        BusyText.Text = text;
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Cast", ex, text);
            AppActionText.Text = $"操作失败：{ex.Message}";
        }
        finally
        {
            _busy = false;
            BusyOverlay.Visibility = Visibility.Collapsed;
            RefreshStatus();
        }
    }

    private void LoadCanvasSelection()
    {
        var w = _host.Settings.Current.AppCastCanvasWidth;
        var h = _host.Settings.Current.AppCastCanvasHeight;
        var tag = w <= 0 ? "auto"
            : w == 1280 && h == 720 ? "1280x720"
            : w == 1080 && h == 1920 ? "1080x1920"
            : "1920x1080";

        _loadingCanvas = true;
        try
        {
            foreach (var item in AppCastCanvasBox.Items)
            {
                if (item is ComboBoxItem cbi && (cbi.Tag as string) == tag)
                {
                    AppCastCanvasBox.SelectedItem = cbi;
                    break;
                }
            }
        }
        finally
        {
            _loadingCanvas = false;
        }
    }

    private void OnAppCastCanvasChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingCanvas)
        {
            return;
        }

        var (w, h) = SelectedCanvasSize();
        OnetChannel.SetAppCastCanvas(w, h);
        _host.Settings.Update(s =>
        {
            s.AppCastCanvasWidth = w;
            s.AppCastCanvasHeight = h;
        });
    }

    private (int Width, int Height) SelectedCanvasSize()
    {
        var tag = (AppCastCanvasBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
        return tag switch
        {
            "1280x720" => (1280, 720),
            "1080x1920" => (1080, 1920),
            "auto" => (0, 0),
            _ => (1920, 1080),
        };
    }

    private DeviceInfo? ConnectedDevice()
        => _host.Devices.All.FirstOrDefault(d => d.IsConnected);

    private void RefreshStatus()
    {
        if (InvokeOnUiIfNeeded(RefreshStatus))
        {
            return;
        }

        DeviceText.Text = ConnectedDevice() is { } device
            ? $"当前设备：{device.DisplayName}（{device.EndpointText}）"
            : "当前设备：未连接";

        if (!CastCapability.Supported)
        {
            StatusText.Text = "投屏已停用（导航项与托盘菜单均已置灰）";
            DetailText.Text = "本版本不会向手机应答任何投屏请求（连 7236 也会被立刻 bye 掉）。"
                              + "需要屏幕镜像请到「scrcpy」栏目，用命令行驱动 scrcpy。";
            LiveText.Text = "画面：未开始";
            return;
        }

        var odmf = _host.Odmf;

        // 三种状态按优先级排：真在出画面 > 已请求等画面 > 空闲。
        if (odmf.IsMediaSessionAlive)
        {
            _awaitingCast = false;
            SetState(StageKind.Live);
            StatusText.Text = "正在投屏";
            DetailText.Text = "画面在独立的投屏窗口里（已置顶）。要停就在下面点「结束投屏」，或直接关掉那个窗口。";
            LiveText.Text = $"画面：正在接收（已收 {odmf.MediaRtpPacketCount} 个视频包）";
            StartButton.Content = "结束投屏";
            StartButton.IsEnabled = true;
            return;
        }

        if (_awaitingCast && DateTimeOffset.Now - _awaitingSince < AwaitingTimeout)
        {
            SetState(StageKind.Waiting);
            StatusText.Text = "已请求手机开始投屏，正在等待画面…";
            DetailText.Text = "手机确认后会连回本机，投屏窗口随即弹出。手机上如果没反应，去「多设备互联 → 投屏」里点一下。";
            LiveText.Text = "画面：等待手机接入";
            StartButton.Content = "取消等待";
            StartButton.IsEnabled = true;
            return;
        }

        _awaitingCast = false;
        SetState(odmf.IsRunning ? StageKind.Ready : StageKind.Idle);
        StatusText.Text = odmf.IsRunning
            ? $"接收服务已就绪（本机 TCP {odmf.Port}）"
            : "接收服务未启动";
        DetailText.Text = odmf.IsRunning
            ? "在手机上发起投屏即可；本页只显示状态，画面出现在单独的投屏窗口里。"
            : $"如果端口 {odmf.Port} 被官方客户端或调试脚本占用，服务就起不来；关掉占用方后重启本程序。";
        LiveText.Text = "画面：未开始";
        StartButton.Content = "开始投屏";
        StartButton.IsEnabled = true;
    }

    private enum StageKind
    {
        Idle,
        Ready,
        Waiting,
        Live,
    }

    /// <summary>状态圆点：灰=空闲、蓝=就绪、橙=等画面、绿=正在投屏。</summary>
    private void SetState(StageKind kind)
    {
        var brushKey = kind switch
        {
            StageKind.Live => "TileDotGreenBrush",
            StageKind.Waiting => "TileDotAmberBrush",
            StageKind.Ready => "TileDotBlueBrush",
            _ => "StageDotIdleBrush",
        };

        if (TryFindResource(brushKey) is System.Windows.Media.Brush brush)
        {
            StatusDot.Fill = brush;
        }
    }

    /// <summary>事件可能在后台线程触发；WPF 控件只能在 UI 线程改。</summary>
    private bool InvokeOnUiIfNeeded(Action action)
    {
        if (Dispatcher.CheckAccess())
        {
            return false;
        }

        Dispatcher.BeginInvoke(action);
        return true;
    }
}
