using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OHelper.Core.Cast;
using OHelper.Core.Infrastructure;
using OHelper.Core.Models;
using OHelper.Core.Devices;
using OHelper.Core.Net;
using OHelper.Wpf.Hosting;
using OHelper.Wpf.Interop;
using OHelper.Wpf.Shell;

namespace OHelper.Wpf.Views;

/// <summary>
/// 悬浮快捷面板。照着 WinUI 版的 QuickPanelWindow 做，第三格由「多屏控制」换成「耳机」。
///
/// <para>宫格里的每一格都指向本程序真实存在的页面：文件 / 投屏 / 通知 / 设置；
/// 耳机格切到内嵌的 <see cref="EarbudsPanel"/>；字幕格直接叫起 Windows 11 的实时字幕，
/// 和 WinUI 原版一致，不做「看得见点不动」的假入口。</para>
/// </summary>
public partial class QuickPanelWindow : Window
{
    private sealed class PanelAppTile
    {
        private BitmapSource? _icon;
        private bool _iconTried;

        public PanelAppTile(PhoneAppItem item)
        {
            Item = item;
        }

        public PhoneAppItem Item { get; }
        public string Name => Item.DisplayName;
        public string Package => Item.Package;

        /// <summary>图标在第一次绑定时才解，避免展开面板时一次性解 100 多张 WebP。</summary>
        public BitmapSource? Icon
        {
            get
            {
                if (!_iconTried)
                {
                    _iconTried = true;
                    try
                    {
                        _icon = WebpIconDecoder.ToBitmap(Item.Icon);
                    }
                    catch
                    {
                        _icon = null;
                    }
                }

                return _icon;
            }
        }
    }

    private const int SlideDurationMs = 300;
    private const int HideSlideDurationMs = 300;
    private const long AutoHideToggleGuardMs = 350;
    private const int AutoPopupDurationMs = 10000;

    private enum PanelPhase
    {
        Idle,
        Showing,
        Hiding,
    }

    private readonly ShellWindow _shell;
    private readonly ObservableCollection<PanelAppTile> _panelApps = new();
    private PanelPhase _phase = PanelPhase.Idle;
    private int _animToken;

    private bool _appPanelOpen;
    private bool _noticeHistoryOpen;
    private bool _appListBusy;
    private bool _castAppsLoaded;
    private string? _panelAppsAddress;
    private bool _suppressAutoHide;
    private long _lastAutoHideTick;
    private bool _placed;
    private double _savedLeft;
    private double _savedBottom;
    private bool _compactEarbudsMode;
    private bool _autoPopup;
    private DispatcherTimer? _autoCloseTimer;

    /// <summary>Show 到滑入起点之间这段过程里，禁止任何“顺手归位”，否则会在错误位置合成旧表面。</summary>
    private bool _presenting;

    // ── 弹出耗时探针（#414）：定位“不流畅”到底卡在 Show/布局/滑入哪一段，滑入结束写 health 日志 ──
    private double _perfShowMs;
    private double _perfLayoutMs;
    private double _perfPlaceMs;
    private double _perfHeight;
    private bool _perfFirstShow;

    public QuickPanelWindow(ShellWindow shell)
    {
        _shell = shell;

        InitializeComponent();
        Opacity = 0;

        AppCastList.ItemsSource = _panelApps;
        NoticeHistoryList.ItemsSource = AppHost.Current.Notifications.Items;
        AppHost.Current.Notifications.Items.CollectionChanged += OnNoticeHistoryChanged;
        UpdateNoticeHistoryState();

        MaxHeight = Interop.MonitorDpi.PrimaryWorkAreaDip().Height - 40;

        AppHost.Current.Devices.Changed += OnDeviceStoreChanged;
        Loaded += (_, _) =>
        {
            // Present() 在 Show() 返回后会统一 Refresh + 布局 + 定位；
            // 首帧前这里再跑一遍 RefreshPanelHeight/UpdateLayout 是重复全量测量（#414）。
            if (_presenting)
            {
                return;
            }

            RefreshDevice();
            RefreshDots();
            RefreshPanelHeight();

            // Present 自己会在 Show 之后算好起点再露面，这里别插一脚把窗口挪到目标位。
            PlaceBottomRight();
        };
        Closed += (_, _) =>
        {
            StopAutoCloseTimer();
            EarbudsPanelHost.HeaderDragRequested -= OnEarbudsHeaderDragRequested;
            ResetAnimationState();
            AppHost.Current.Devices.Changed -= OnDeviceStoreChanged;
            AppHost.Current.Notifications.Items.CollectionChanged -= OnNoticeHistoryChanged;
        };
        Deactivated += OnDeactivated;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseDown += (_, _) => ResetAutoCloseTimer();
        PreviewMouseWheel += (_, _) => ResetAutoCloseTimer();
        EarbudsPanelHost.HeaderDragRequested += OnEarbudsHeaderDragRequested;

        // SizeToContent=Height 默认是「顶边不动、往下长」，展开内容会把面板底边顶到屏幕外。
        // 这里统一按「底边钉住、顶边往上长」处理，和 WinUI 面板的行为一致。
        SizeChanged += OnPanelSizeChanged;

        // 拖到另一台缩放不同的显示器时，工作区按新显示器的 DPI 重算，否则底边会偏、
        // 面板被 125% 换算成半像素，边框和字都糊。
        DpiChanged += (_, _) =>
        {
            if (_phase == PanelPhase.Hiding)
            {
                return;
            }

            StopAnimationKeepCurrent();
            Opacity = 1;
            MaxHeight = Interop.MonitorDpi.PrimaryWorkAreaDip().Height - 40;
            RefreshPanelHeight();
            PlaceBottomRight();
        };
    }

    private void OnPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 滑入动画期间只管竖向位移，别让尺寸回调改 Top 和目标打架；
        // Show→滑入起点这段也不能归位，否则旧表面会在目标位置合成出来。
        if (!_placed || !IsVisible || _presenting || _phase != PanelPhase.Idle)
        {
            return;
        }

        if (e.HeightChanged || e.WidthChanged)
        {
            AnchorBottomEdge();
        }
    }

    /// <summary>把窗口底边钉在 <see cref="_savedBottom"/>，高度由内容决定，顶边跟着上下走。</summary>
    private void AnchorBottomEdge()
    {
        var area = Interop.MonitorDpi.PrimaryWorkAreaDip();
        var height = ActualHeight > 1 ? ActualHeight : Height;
        var top = _savedBottom - height;

        var minTop = area.Top + 8;
        if (top < minTop)
        {
            top = minTop;
        }

        var current = Top;
        if (Math.Abs(current - top) < 0.5)
        {
            return;
        }

        Top = MonitorDpi.SnapToPixel(top, VisualTreeHelper.GetDpi(this).DpiScaleX);
    }

    /// <summary>收起动画进行中。托盘点击要在动画期间判断“同一次失焦自动收起”，避免又弹回来。</summary>
    public bool IsHiding => _phase == PanelPhase.Hiding;

    /// <summary>
    /// 和 TwsController 的浮窗一致：300ms QuarticEaseOut 从屏幕下方滑入 + 淡入，
    /// 收起时反向滑出 + 淡出再 Hide。
    /// </summary>
    public void Present(bool animate = true)
    {
        _lastAutoHideTick = 0;

        if (IsVisible && _phase == PanelPhase.Showing)
        {
            Activate();
            WindowFront.BringToFront(this);
            return;
        }

        if (IsVisible && _phase == PanelPhase.Idle && Opacity >= 0.999)
        {
            Activate();
            WindowFront.BringToFront(this);
            return;
        }

        var wasHiding = IsVisible && _phase == PanelPhase.Hiding;
        var resumeTop = Top;
        var resumeOpacity = Opacity;

        // 关键：窗口 Hide 后 DWM 会留着上一次那张“可见”的表面，
        // Show 的那一帧会先把旧表面原样合成出来。先保持透明度 0、在屏幕外完成布局，
        // 再落到滑入起点开始动画；收起时也一样滑出屏幕并淡出后才 Hide。
        _presenting = true;
        var perf = Stopwatch.StartNew();
        _perfFirstShow = !IsVisible;
        _perfShowMs = _perfLayoutMs = _perfPlaceMs = 0;
        _perfHeight = 0;
        try
        {
            if (!IsVisible)
            {
                Opacity = 0;
                Show();
                _perfShowMs = perf.Elapsed.TotalMilliseconds;
            }
            else
            {
                StopAnimationKeepCurrent();
            }

            RefreshDevice();
            RefreshDots();
            RefreshPanelHeight();
            UpdateLayout();
            _perfLayoutMs = perf.Elapsed.TotalMilliseconds;

            ComputePlacement(out var left, out var targetTop);
            Left = left;
            _perfPlaceMs = perf.Elapsed.TotalMilliseconds;

            var height = ActualHeight > 1 ? ActualHeight : Height;
            _perfHeight = height;
            if (animate)
            {
                var area = Interop.MonitorDpi.PrimaryWorkAreaDip();
                var startTop = wasHiding
                    ? Math.Max(resumeTop, targetTop)
                    : Math.Max(targetTop, area.Bottom);
                var startOpacity = wasHiding ? Math.Clamp(resumeOpacity, 0, 1) : 0;
                StartShowAnimation(targetTop, startTop, startOpacity);
            }
            else
            {
                StopAnimationKeepCurrent();
                Top = targetTop;
                Opacity = 1;
                _phase = PanelPhase.Idle;
                Activate();
                WindowFront.BringToFront(this);
                WritePresentPerf("instant", 0);
            }
        }
        finally
        {
            _presenting = false;
        }
    }

    public void HidePanel(bool autoHide = false)
    {
        if (!IsVisible || _phase == PanelPhase.Hiding)
        {
            return;
        }

        if (autoHide)
        {
            _lastAutoHideTick = Environment.TickCount64;
        }
        else
        {
            _lastAutoHideTick = 0;
        }

        StopAnimationKeepCurrent();
        var fromTop = Top;
        var fromOpacity = Opacity;
        var area = Interop.MonitorDpi.PrimaryWorkAreaDip();
        var targetTop = area.Bottom + 12;
        var token = ++_animToken;
        _phase = PanelPhase.Hiding;

        var duration = TimeSpan.FromMilliseconds(HideSlideDurationMs);
        var topAnimation = new DoubleAnimation(fromTop, targetTop, duration)
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        };
        var fadeAnimation = new DoubleAnimation(fromOpacity, 0, duration)
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        };
        topAnimation.Completed += (_, _) => CompleteHide(token);
        BeginAnimation(TopProperty, topAnimation);
        BeginAnimation(OpacityProperty, fadeAnimation);
    }

    private void StartShowAnimation(double targetTop, double startTop, double startOpacity)
    {
        StopAnimationKeepCurrent();
        var token = ++_animToken;
        _phase = PanelPhase.Showing;

        Top = startTop;
        Opacity = startOpacity;

        var duration = TimeSpan.FromMilliseconds(SlideDurationMs);
        var topAnimation = new DoubleAnimation(startTop, targetTop, duration)
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        };
        var fadeAnimation = new DoubleAnimation(startOpacity, 1, duration)
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        };
        topAnimation.Completed += (_, _) =>
        {
            if (token != _animToken)
            {
                return;
            }

            // 先把终点写回基础值，再撤掉 HoldEnd 动画；否则之后直接改 Top 会被动画持有。
            Top = targetTop;
            Opacity = 1;
            BeginAnimation(TopProperty, null);
            BeginAnimation(OpacityProperty, null);
            _phase = PanelPhase.Idle;
            WritePresentPerf("show", SlideDurationMs);
        };

        BeginAnimation(TopProperty, topAnimation);
        BeginAnimation(OpacityProperty, fadeAnimation);
        Activate();
        WindowFront.BringToFront(this);
    }

    private void CompleteHide(int token)
    {
        if (token != _animToken)
        {
            return;
        }

        var area = Interop.MonitorDpi.PrimaryWorkAreaDip();
        // 先挪到工作区下方再 Hide，DWM 留下的旧表面不会落在屏幕里。
        Top = area.Bottom + 40;
        Opacity = 0;
        BeginAnimation(TopProperty, null);
        BeginAnimation(OpacityProperty, null);
        _phase = PanelPhase.Idle;
        Hide();

        StopAutoCloseTimer();
        _autoPopup = false;
        if (_compactEarbudsMode)
        {
            _compactEarbudsMode = false;
            ApplyCompactEarbudsMode(false);
        }

        // 面板收起后不马上回收：下次展开最贵的是应用列表（HTTP 拉取 + 100 多张 WebP 解码）
        // 和通知行，这些对象都留在 _panelApps / 静态图标缓存里继续用。
        // 只有面板收起、主窗口也收进托盘、并且静置 10 分钟后，才做一次紧凑 GC + 修剪工作集；
        // 中途再点开面板会自然取消这次回收（canTrim 返回 false）。
        Earbuds.MemoryTrim.Schedule(
            () => !IsVisible && !(Application.Current?.MainWindow?.IsVisible ?? false),
            delayMs: 600000);

        EarbudsPage.Visibility = Visibility.Collapsed;
        QuickTileGrid.Visibility = Visibility.Visible;
        AppCastCard.Visibility = Visibility.Visible;
        HomePage.Visibility = Visibility.Visible;

        // 下次弹出先回到紧凑态：应用列表和通知列表都不跟着一起展开。
        _appPanelOpen = false;
        AppCastPanel.Visibility = Visibility.Collapsed;
        AppCastChevron.Text = "\uE76C";
        SetNoticeHistoryOpen(false);
    }

    /// <summary>立即撤掉正在跑的滑入/滑出动画，但保留当前 Top 与 Opacity 作为新的基础值。</summary>
    private void StopAnimationKeepCurrent()
    {
        var top = Top;
        var opacity = Opacity;
        _animToken++;
        _phase = PanelPhase.Idle;
        Top = top;
        Opacity = opacity;
        BeginAnimation(TopProperty, null);
        BeginAnimation(OpacityProperty, null);
    }

    /// <summary>窗口关闭/销毁时只清理动画状态，不再改位置。</summary>
    private void ResetAnimationState()
    {
        _animToken++;
        _phase = PanelPhase.Idle;
        BeginAnimation(TopProperty, null);
        BeginAnimation(OpacityProperty, null);
    }

    /// <summary>托盘点击和「失活自动收起」在同一物理点击里发生时，吞掉随后那次 Toggle。</summary>
    public bool ConsumeAutoHideGuard()
    {
        if (_lastAutoHideTick == 0)
        {
            return false;
        }

        var recent = Environment.TickCount64 - _lastAutoHideTick <= AutoHideToggleGuardMs;
        _lastAutoHideTick = 0;
        return recent;
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (_suppressAutoHide || !IsVisible)
        {
            return;
        }

        HidePanel(autoHide: true);
    }

    /// <summary>
    /// 弹出分段耗时落 health 日志（#414）：show=建/显示 HWND，layout=同步测量，
    /// place=算坐标，slide=滑入动画时长。用户复现几次后直接读日志定位，不凭感觉调动画。
    /// </summary>
    private void WritePresentPerf(string slideReason, double slideMs)
    {
        try
        {
            var slow = _perfShowMs > 120 || _perfLayoutMs > 120;
            var text =
                $"{(_perfFirstShow ? "首次" : "再次")} h={_perfHeight:0} " +
                $"show={_perfShowMs:0}ms layout={_perfLayoutMs:0}ms place={_perfPlaceMs:0}ms " +
                $"slide={slideReason} {slideMs:0}ms";
            if (slow)
            {
                HealthLog.Warn("panel-slow", text);
            }
            else
            {
                HealthLog.Note("panel", text);
            }
        }
        catch
        {
            // 探针不能影响面板
        }
    }

    // ------------------------------------------------------------------ //
    private void OnDeviceStoreChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(() =>
    {
        RefreshDevice();
        RefreshDots();
    }));

    private void RefreshDevice()
    {
        var store = AppHost.Current.Devices;
        var device = store.All.FirstOrDefault(d => d.IsConnected)
                     ?? store.All.FirstOrDefault(d => d.IsPhone)
                     ?? store.All.FirstOrDefault();

        if (device is null)
        {
            DeviceNameText.Text = "未连接设备";
            DeviceSubText.Text = "等待手机连接";
            DeviceGlyph.Foreground = (Brush)FindResource("TextSecondaryBrush");
            return;
        }

        DeviceNameText.Text = device.DisplayName;
        DeviceSubText.Text = device.IsConnected
            ? "已连接 · " + device.EndpointText
            : (string.IsNullOrWhiteSpace(device.StateText) ? "等待手机连接" : device.StateText);
        DeviceGlyph.Foreground = device.IsConnected
            ? (Brush)FindResource("AccentBrush")
            : (Brush)FindResource("TextSecondaryBrush");
    }

    /// <summary>
    /// 四个状态灯：只有「真的开着」才点亮。
    /// 连接看设备库，投屏看媒体会话，剪贴板 / 通知看设置开关。
    /// </summary>
    private void RefreshDots()
    {
        var settings = AppHost.Current.Settings.Current;
        var castRunning = AppHost.Current.Odmf.IsMediaSessionAlive;

        SetDot(DotLink, AppHost.Current.Devices.All.Any(d => d.IsConnected));
        SetDot(DotCast, castRunning);
        SetDot(DotClip, settings.EnableClipboardSync);
        SetDot(DotNotice, settings.EnableNotificationSync);

        // 宫格里的剪贴板：开 = 圆底强调色填充 + 白色图标 +「开」；关 = 白底灰边 +「关」。
        var clipOn = settings.EnableClipboardSync;
        ClipTileText.Text = clipOn ? "剪贴板 开" : "剪贴板 关";
        ClipTileText.Foreground = clipOn
            ? (Brush)FindResource("AccentBrush")
            : (Brush)FindResource("TextSecondaryBrush");
        ClipTileIcon.Foreground = clipOn
            ? (Brush)FindResource("TextOnAccentBrush")
            : (Brush)FindResource("TextSecondaryBrush");
        ClipTileCircle.Background = clipOn
            ? (Brush)FindResource("AccentBrush")
            : (Brush)FindResource("CardBrush");
        ClipTileCircle.BorderBrush = clipOn
            ? (Brush)FindResource("AccentBrush")
            : (Brush)FindResource("CardStrokeBrush");
    }

    private void SetDot(System.Windows.Controls.Border dot, bool on)
    {
        dot.Background = on
            ? (Brush)FindResource("AccentBrush")
            : (Brush)FindResource("TextTertiaryBrush");
    }

    // ------------------------------------------------------------------ //
    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            if (IsVisible && !IsHiding)
            {
                StopAnimationKeepCurrent();
                Opacity = 1;
            }
            DragMove();
            RememberPosition();
        }
        catch (InvalidOperationException)
        {
            // 拖动过程中窗口状态被改，忽略
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        ResetAutoCloseTimer();
        if (e.Key != Key.Escape)
        {
            return;
        }

        _autoPopup = false;
        HidePanel();
        e.Handled = true;
    }

    // ------------------------------------------------------------------ //
    // 宫格
    // ------------------------------------------------------------------ //
    private void OnFilesClicked(object sender, RoutedEventArgs e)
    {
        if (RequirePhone("浏览手机文件"))
        {
            GoToMain("files");
        }
    }

    /// <summary>大卡「应用投屏」：点一次展开，再点收起；第一次展开时从手机拉应用。</summary>
    private async void OnAppCastHeroClicked(object sender, RoutedEventArgs e)
    {
        if (!RequirePhone("使用应用投屏"))
        {
            return;
        }

        var phone = CurrentPhone();
        if (phone is not null &&
            !string.Equals(_panelAppsAddress, phone.Address, StringComparison.OrdinalIgnoreCase))
        {
            _panelApps.Clear();
            _castAppsLoaded = false;
            _panelAppsAddress = null;
        }

        if (_appPanelOpen)
        {
            SetAppPanelOpen(false);
            return;
        }

        SetAppPanelOpen(true);
        if (_panelApps.Count == 0 && !_castAppsLoaded)
        {
            await LoadPanelAppsAsync();
        }
    }

    private void SetAppPanelOpen(bool open)
    {
        _appPanelOpen = open;
        AppCastPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        AppCastChevron.Text = open ? "\uE70D" : "\uE76C";

        if (open && _panelApps.Count > 0)
        {
            UpdateAppListStatus();
        }

        FitWindowToContent();
    }

    private void UpdateAppListStatus()
    {
        AppCastStatus.Text = _panelApps.Count == 0
            ? "还没拉到应用列表。点「刷新」从手机拉一次；手机要连着，而且 8080 数据服务要通。"
            : $"共 {_panelApps.Count} 个应用。点一个应用，只投它的画面。";
    }

    /// <summary>从手机 /data/all_white_app 拉一次应用；失败只改卡片里的说明，不收起面板。</summary>
    private async Task LoadPanelAppsAsync()
    {
        if (_appListBusy)
        {
            return;
        }

        var device = CurrentPhone();
        if (device is null)
        {
            AppCastStatus.Text = "没有已连接手机，先从主窗口连一台。";
            return;
        }

        _appListBusy = true;
        AppCastRefresh.IsEnabled = false;
        AppCastList.IsEnabled = false;
        AppCastStatus.Text = "正在从手机拉取应用列表…";
        FitWindowToContent();

        try
        {
            var apps = await PhoneAppListClient.FetchAsync(device.Address);
            _panelApps.Clear();
            _panelAppsAddress = device.Address;
            foreach (var app in apps)
            {
                try
                {
                    _panelApps.Add(new PanelAppTile(app));
                }
                catch
                {
                    // 单个应用图标解不出来不影响列表文字
                }
            }

            _castAppsLoaded = apps.Count > 0;
            UpdateAppListStatus();
        }
        catch (Exception ex)
        {
            AppCastStatus.Text = "拉取失败。看日志 [APP]；也可以点「刷新」重试。";
            AppHost.Current.Log.Exception("Panel", ex, "快捷面板拉应用列表失败");
        }
        finally
        {
            _appListBusy = false;
            AppCastRefresh.IsEnabled = true;
            AppCastList.IsEnabled = true;
            FitWindowToContent();
        }
    }

    private async void OnRefreshAppsClicked(object sender, RoutedEventArgs e)
    {
        if (!RequirePhone("应用投屏"))
        {
            return;
        }

        _castAppsLoaded = false;
        await LoadPanelAppsAsync();
    }

    /// <summary>点应用一行 = 应用投屏（castType=2 + componentName）。</summary>
    private async void OnAppCastSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AppCastList.SelectedItem is not PanelAppTile tile)
        {
            return;
        }

        AppCastList.SelectedItem = null;
        if (_appListBusy)
        {
            return;
        }

        await StartAppCastAsync(tile);
    }

    private async Task StartAppCastAsync(PanelAppTile tile)
    {
        if (!RequirePhone("应用投屏"))
        {
            return;
        }

        var host = AppHost.Current;
        var device = CurrentPhone();
        if (device is null)
        {
            AppCastStatus.Text = "手机未连接，发不了应用投屏。";
            return;
        }

        if (host.Settings.Current.RequireCastApproval)
        {
            bool allowed;
            _suppressAutoHide = true;
            try
            {
                allowed = ConfirmWindow.Ask(
                    "确认投屏",
                    $"把 {device.DisplayName} 上的 {tile.Name} 投到这台电脑？",
                    okText: "开始投屏",
                    owner: this);
            }
            finally
            {
                _suppressAutoHide = false;
            }

            if (!allowed)
            {
                Activate();
                return;
            }

            Activate();
        }

        _appListBusy = true;
        AppCastRefresh.IsEnabled = false;
        AppCastList.IsEnabled = false;
        AppCastStatus.Text = $"正在发起「{tile.Name}」的应用投屏…";
        FitWindowToContent();

        try
        {
            OnetChannel.SetAppCastCanvas(
                host.Settings.Current.AppCastCanvasWidth,
                host.Settings.Current.AppCastCanvasHeight);
            host.CastSession.PrepareForNewCast();
            var ok = await host.DataBus.SendAppCastAsync(tile.Item.Id, tile.Name, start: true);
            if (ok)
            {
                UpdateAppListStatus();
                HidePanel();
                RefreshDots();
                return;
            }

            AppCastStatus.Text = host.DataBus.HasBusSink
                ? $"「{tile.Name}」没发出去 —— 看日志 [APP]。"
                : "没发出去：数据通道（10152/46999）没建立，先退出官方 OPPO 互联 客户端再试。";
        }
        catch (Exception ex)
        {
            AppCastStatus.Text = "发起失败，看日志 [APP] 那几行。";
            host.Log.Exception("Panel", ex, $"快捷面板发起应用投屏失败：{tile.Name}");
        }
        finally
        {
            _appListBusy = false;
            AppCastRefresh.IsEnabled = true;
            AppCastList.IsEnabled = true;
            FitWindowToContent();
        }
    }

    /// <summary>宫格「投屏」：不走应用选择，直接整屏投；和应用投屏大卡分开。</summary>
    private async void OnDirectCastClicked(object sender, RoutedEventArgs e)
    {
        if (!CastCapability.Supported)
        {
            AppHost.Current.BalloonPresenter?.Invoke(
                "投屏", "当前版本投屏入口已关闭，请检查 OHELPER_CAST_ENABLED 设置。", null, false);
            return;
        }

        if (!RequirePhone("投屏"))
        {
            return;
        }

        var host = AppHost.Current;
        var device = CurrentPhone();
        if (device is not null && host.Settings.Current.RequireCastApproval)
        {
            bool allowed;
            _suppressAutoHide = true;
            try
            {
                allowed = ConfirmWindow.Ask(
                    "确认投屏",
                    $"把 {device.DisplayName} 的画面投到这台电脑？",
                    okText: "开始投屏",
                    owner: this);
            }
            finally
            {
                _suppressAutoHide = false;
            }

            if (!allowed)
            {
                Activate();
                return;
            }
        }

        HidePanel();
        try
        {
            host.CastSession.PrepareForNewCast();
            host.DataBus.RequestManualCast();
            var ok = await host.DataBus.SendMirrorStartAsync();
            if (!ok)
            {
                host.BalloonPresenter?.Invoke(
                    "投屏未发出",
                    "DataBus(46999) 不可用：手机没连，或被官方 OPPO 互联 占着。",
                    null, false);
            }
        }
        catch (Exception ex)
        {
            host.Log.Exception("Panel", ex, "快捷面板直接投屏失败");
            host.BalloonPresenter?.Invoke("投屏失败", ex.Message, null, false);
        }
    }

    private void OnNotificationsClicked(object sender, RoutedEventArgs e)
        => SetNoticeHistoryOpen(!_noticeHistoryOpen);

    private void SetNoticeHistoryOpen(bool open)
    {
        _noticeHistoryOpen = open;
        NoticeHistoryPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        UpdateNoticeHistoryState();
        FitWindowToContent();
    }

    private void UpdateNoticeHistoryState()
    {
        var count = AppHost.Current.Notifications.Items.Count;
        NoticeHistoryList.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoticeHistoryEmpty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnNoticeHistoryChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdateNoticeHistoryState();
            if (_noticeHistoryOpen)
            {
                FitWindowToContent();
            }
        }));
    }

    private void OnOpenAllNoticesClicked(object sender, RoutedEventArgs e) => GoToMain("notifications");

    /// <summary>宫格剪贴板：像 WinUI 一样直接在面板里开关，不跳设置页。</summary>
    private void OnClipboardClicked(object sender, RoutedEventArgs e)
    {
        if (!RequirePhone("切换剪贴板同步"))
        {
            return;
        }

        var host = AppHost.Current;
        var on = !host.Settings.Current.EnableClipboardSync;
        try
        {
            host.Settings.Update(s =>
            {
                s.EnableClipboardSync = on;
                s.ClipboardSyncUserSet = true;
            });
            host.ClipboardSync.Configure(on);
        }
        catch (Exception ex)
        {
            host.Log.Exception("Panel", ex, "面板里切剪贴板开关失败");
        }

        RefreshDots();
    }

    /// <summary>没连手机时不把用户送到只会报错的页面；托盘气泡给一句原因。</summary>
    private bool RequirePhone(string action)
    {
        if (CurrentPhone() is not null)
        {
            return true;
        }

        AppHost.Current.BalloonPresenter?.Invoke(
            "手机未连接",
            $"请先在设备页连接手机，再{action}。",
            null, false);
        return false;
    }

    private DeviceInfo? CurrentPhone()
    {
        return AppHost.Current.Devices.All.FirstOrDefault(d => d.IsConnected);
    }

    private void OnSubtitleClicked(object sender, RoutedEventArgs e)
    {
        HidePanel();
        AppHost.Current.OpenLiveCaptions();
    }

    private void OnSettingsClicked(object sender, RoutedEventArgs e) => GoToMain("settings");

    private void GoToMain(string tag)
    {
        HidePanel();
        _shell.NavigateTo(tag);
    }

    // ------------------------------------------------------------------ //
    // 耳机页
    // ------------------------------------------------------------------ //
    private void OnEarbudsClicked(object sender, RoutedEventArgs e) => ShowEarbudsPage();

    public void PresentEarbudsCompact()
    {
        _autoPopup = true;
        _compactEarbudsMode = true;
        ApplyCompactEarbudsMode(true);
        StopAutoCloseTimer();
        Present();
        StartAutoCloseTimer();
    }

    /// <summary>
    /// 连接耳机后弹出的精简卡：只留 EarbudsPanel 的折叠态（顶部耳机信息 + 电量三卡 + 降噪三选一），
    /// 隐藏快捷面板自己的设备头/状态卡/宫格/返回行；仍然复用同一个快捷面板窗口和滑入动画。
    /// </summary>
    private void ApplyCompactEarbudsMode(bool compact)
    {
        if (compact)
        {
            DragHandle.Visibility = Visibility.Collapsed;
            StatusCard.Visibility = Visibility.Collapsed;
            AppCastCard.Visibility = Visibility.Collapsed;
            NoticeHistoryPanel.Visibility = Visibility.Collapsed;
            FooterHint.Visibility = Visibility.Collapsed;
            EarbudsBackRow.Visibility = Visibility.Collapsed;
            QuickActionsHost.Margin = new Thickness(0);
            HomePage.Visibility = Visibility.Visible;
            QuickTileGrid.Visibility = Visibility.Collapsed;
            EarbudsPage.Visibility = Visibility.Visible;
            EarbudsPanelHost.SetCompact(true);
            return;
        }

        DragHandle.Visibility = Visibility.Visible;
        StatusCard.Visibility = Visibility.Visible;
        AppCastCard.Visibility = Visibility.Visible;
        NoticeHistoryPanel.Visibility = Visibility.Collapsed;
        FooterHint.Visibility = Visibility.Visible;
        EarbudsBackRow.Visibility = Visibility.Visible;
        QuickActionsHost.Margin = new Thickness(0, 10, 0, 0);
        QuickTileGrid.Visibility = Visibility.Visible;
        EarbudsPage.Visibility = Visibility.Collapsed;
        EarbudsPanelHost.SetCompact(false);
    }

    private void StartAutoCloseTimer()
    {
        _autoCloseTimer ??= new DispatcherTimer();
        _autoCloseTimer.Stop();
        _autoCloseTimer.Interval = TimeSpan.FromMilliseconds(AutoPopupDurationMs);
        _autoCloseTimer.Tick -= OnAutoCloseTick;
        _autoCloseTimer.Tick += OnAutoCloseTick;
        _autoCloseTimer.Start();
    }

    private void ResetAutoCloseTimer()
    {
        if (_autoPopup && IsVisible && _autoCloseTimer is { IsEnabled: true })
        {
            _autoCloseTimer.Stop();
            _autoCloseTimer.Start();
        }
    }

    private void StopAutoCloseTimer() => _autoCloseTimer?.Stop();

    private void OnAutoCloseTick(object? sender, EventArgs e)
    {
        _autoCloseTimer?.Stop();
        if (!_autoPopup || !IsVisible)
        {
            return;
        }

        _autoPopup = false;
        HidePanel();
    }

    private void OnEarbudsHeaderDragRequested(object? sender, MouseButtonEventArgs e)
    {
        if (IsVisible)
        {
            OnHeaderMouseDown(sender, e);
        }
    }

    /// <summary>外部（设置里的自动扫描命中耳机）直接展开宫格里的耳机内容。</summary>
    public void ShowEarbudsPage()
    {
        // 耳机在宫格原位展开：收掉应用投屏卡和通知区，设备头/状态卡保持不动。
        if (_compactEarbudsMode)
        {
            _compactEarbudsMode = false;
            _autoPopup = false;
            StopAutoCloseTimer();
            ApplyCompactEarbudsMode(false);
        }
        SetAppPanelOpen(false);
        SetNoticeHistoryOpen(false);

        HomePage.Visibility = Visibility.Visible;
        AppCastCard.Visibility = Visibility.Collapsed;
        QuickTileGrid.Visibility = Visibility.Collapsed;
        EarbudsPage.Visibility = Visibility.Visible;
        FitWindowToContent();
    }

    private void OnEarbudsBack(object sender, RoutedEventArgs e) => ShowHome();

    private void ShowHome()
    {
        EarbudsPage.Visibility = Visibility.Collapsed;
        QuickTileGrid.Visibility = Visibility.Visible;
        AppCastCard.Visibility = Visibility.Visible;
        HomePage.Visibility = Visibility.Visible;
        FitWindowToContent();
    }

    /// <summary>两页内容高度差很大，SizeToContent 切页后不会自己重量，强制走一遍布局。</summary>
    private void RefreshPanelHeight()
    {
        InvalidateMeasure();
        UpdateLayout();
    }

    /// <summary>展开应用/通知后，窗口跟着内容长高，并保持底边贴住原来的位置。</summary>
    private void FitWindowToContent()
    {
        if (!IsVisible || _phase == PanelPhase.Hiding)
        {
            return;
        }

        // 展开/收起内容时如果还在滑入，先把动画落到新高度对应的位置，避免两个 Top 目标互相打架。
        if (_phase == PanelPhase.Showing)
        {
            StopAnimationKeepCurrent();
            Opacity = 1;
        }
        RefreshPanelHeight();
        PlaceBottomRight();

        // SizeToContent 的新高度有时要到下一轮布局才定下来，再钉一次底边兜住。
        Dispatcher.BeginInvoke(
            new Action(AnchorBottomEdge),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>第一次贴右下角；拖过就沿用上次的左/底边，和 WinUI 的 RememberPosition 一致。</summary>
    private void PlaceBottomRight()
    {
        ComputePlacement(out var left, out var top);
        Left = left;
        Top = top;
    }

    /// <summary>
    /// 只算坐标不动窗口。Present 要在“屏幕外布局完成后”才知道真实高度，
    /// 所以先算好、等要露面的那一刻再一起设，避免中间出现目标位置的帧。
    /// </summary>
    private void ComputePlacement(out double left, out double top)
    {
        var area = Interop.MonitorDpi.PrimaryWorkAreaDip();
        var width = ActualWidth > 1 ? ActualWidth : Width;
        var height = ActualHeight > 1 ? ActualHeight : 500;

        if (!_placed)
        {
            _savedLeft = area.Right - width - 12;
            _savedBottom = area.Bottom - 12;
        }

        left = Math.Clamp(_savedLeft, area.Left + 8, Math.Max(area.Left + 8, area.Right - width - 8));
        top = _savedBottom - height;
        var minTop = area.Top + 8;
        if (top < minTop)
        {
            top = minTop;
        }

        // 坐标对齐到整设备像素：125% 下工作区边距不是整数 DIP，不对齐的话
        // 面板左边和底边会压在半个像素上，圆角/1px 边框/小字全都发虚。
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        left = MonitorDpi.SnapToPixel(left, scale);
        top = MonitorDpi.SnapToPixel(top, scale);

        _savedLeft = left;
        _savedBottom = top + height;
        _placed = true;
    }

    private void RememberPosition()
    {
        _savedLeft = Left;
        _savedBottom = Top + ActualHeight;
        _placed = true;
    }
}

