using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OHelper.Wpf.Earbuds;
using OHelper.Wpf.Hosting;
using OHelper.Wpf.Interop;
using OHelper.Wpf.Themes;
using OHelper.Wpf.ViewModels;
using OHelper.Wpf.Views;

namespace OHelper.Wpf.Shell;

public partial class ShellWindow : Window
{
    /// <summary>真退出（托盘菜单/系统关机）时置 true，否则关闭按钮默认收进托盘。</summary>
    public bool AllowExit { get; set; }

    /// <summary>关闭按钮是否收进托盘。托盘创建失败时为 false，此时关闭就是退出。</summary>
    public bool MinimizeToTray { get; set; }

    /// <summary>收进托盘时通知宿主弹一句提示。</summary>
    public event Action? HiddenToTray;

    /// <summary>一个导航分区：图标、名字，以及占位页要显示的内容。</summary>
    private sealed record Section(string Tag, string IconKey, string Label, string Title, string Subtitle, string[] Bullets);

    private static readonly Section[] Sections =
    {
        new("home", "Ic.Phone", "设备", "设备",
            "连接手机、看电量和连接状态。这一步只搭壳，功能按后面的顺序一个个搬过来。",
            new[]
            {
                "手机信息卡：型号、系统版本、连接方式（USB / 无线）",
                "实时电量与充电状态，断开后保留最后一次读数",
                "一键重连、断开，失败时给出可读的原因",
                "连接过程日志（可折叠），排障时不用去翻文件"
            }),

        new("files", "Ic.Folder", "文件", "文件",
            "手机与电脑双向浏览文件，直接拖拽传输。",
            new[]
            {
                "双栏浏览：左边电脑、右边手机，路径可记住",
                "拖拽上传 / 下载，支持多选",
                "右键菜单：重命名、删除、复制路径",
                "大文件显示进度与速度，不卡界面"
            }),

        new("cast", "Ic.Cast", "投屏", "投屏",
            "官方 ODMF(7236) 投屏：手机端发起，PC 侧接住。",
            new[]
            {
                "手机点「投屏到电脑」拉起窗口；PC 也可点「开始投屏」主动推钥匙",
                "与左侧 scrcpy 栏目是两条独立链路，互不替代",
                "支持整屏投屏与应用投屏（画布可选 16:9 / 竖屏 / 跟随手机）",
                "窗口按视频原始分辨率显示，超出屏幕等比缩小"
            }),

        new("notifications", "Ic.Bell", "通知", "通知",
            "手机通知同步到电脑，按应用过滤。",
            new[]
            {
                "通知卡片：应用图标、标题、正文、时间",
                "按应用静音 / 只保留列表",
                "历史记录保留 24 小时，重复通知去重",
                "点击通知回到对应应用（手机侧）"
            }),

        new("transfers", "Ic.Transfer", "传输任务", "传输任务",
            "所有上传下载任务的统一列表。",
            new[]
            {
                "进行中 / 已完成两个分组",
                "单任务速度、剩余时间、平均速度",
                "失败原因可读（空间不足 / 权限 / 连接断开）",
                "批量重试与一键清理已完成"
            }),

        new("scrcpy", "Ic.Terminal", "scrcpy", "scrcpy",
            "通过命令行驱动 scrcpy：投屏、息屏、旋转、录屏。",
            new[]
            {
                "启动参数面板：码率、最大分辨率、虚拟屏宽高与 DPI",
                "应用列表改用 adb 获取，不再依赖手机侧白名单",
                "虚拟屏与镜像两种模式，参数互不干扰",
                "运行日志与退出码，出问题能直接看到命令"
            }),

        new("logs", "Ic.Page", "日志", "日志",
            "分类日志，出问题时先看这里。",
            new[]
            {
                "按类别分开：连接 / 投屏 / 剪贴板 / 通知",
                "实时跟随，可暂停滚动",
                "按级别过滤（信息 / 警告 / 错误）",
                "一键导出当前视图"
            }),

        new("settings", "Ic.Settings", "设置", "设置",
            "程序行为与外观。",
            new[]
            {
                "开机自启、最小化到托盘、单实例",
                "深色 / 浅色 / 跟随系统",
                "日志保存类别与保留天数",
                "数据位置（配置、日志、缓存）"
            })
    };

    private readonly List<(RadioButton Item, FrameworkElement Icon, TextBlock Label, string Name)> _navEntries = new();
    private readonly List<TextBlock> _navGroupLabels = new();

    // 页面实例只在「主窗口打开期间」缓存：收起进托盘时会全部丢掉（用户要求主窗口不缓存），
    // 下次打开按 _currentTag 重建。切分区不再重复创建。
    private string _currentTag = "home";
    private DeviceView? _deviceView;
    private FilesView? _filesView;
    private TransfersView? _transfersView;
    private CastView? _castView;
    private ScrcpyView? _scrcpyView;
    private NotificationsView? _notificationsView;
    private LogsView? _logsView;
    private SettingsView? _settingsView;
    private SettingsViewModel? _settingsViewModel;
    private bool _navCollapsed;
    private QuickPanelWindow? _quickPanel;

    public ShellWindow()
    {
        InitializeComponent();

        // 窗口/任务栏按钮/标题栏都用原版 AppIcon，不再走系统默认空白图标或自绘占位方块。
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "icon", "AppIcon.ico");
            if (File.Exists(iconPath))
            {
                // .ico 里有多档尺寸：取最大一帧给窗口/任务栏，
                // 标题栏 20px 也就有足够像素可缩，不会糊成一团。
                var decoder = BitmapDecoder.Create(
                    new Uri(iconPath, UriKind.Absolute),
                    BitmapCreateOptions.None,
                    BitmapCacheOption.OnLoad);
                var frame = decoder.Frames
                    .OrderByDescending(f => f.PixelWidth)
                    .FirstOrDefault();

                if (frame is not null)
                {
                    Icon = frame;
                    TitleBarIcon.Source = frame;
                }
            }
            else
            {
                // 图标文件缺失时先藏起来，别在标题栏留一块空白。
                TitleBarIcon.Visibility = Visibility.Collapsed;
            }
        }
        catch
        {
            // 图标读不到不影响启动
            TitleBarIcon.Visibility = Visibility.Collapsed;
        }

        BuildNav();

        SourceInitialized += (_, _) =>
        {
            WindowEffects.Apply(this);
            ThemeButton.Content = ThemeManager.IsDark ? "\uE706" : "\uE708";
        };

        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;

        EarbudsHost.Current.AutoShowRequested += OnEarbudsAutoShowRequested;
        Closed += (_, _) => EarbudsHost.Current.AutoShowRequested -= OnEarbudsAutoShowRequested;
        EarbudsHost.Current.StartAutoDetect();

        // 关闭按钮：默认收进托盘而不是退出（与 WinUI 版 close_action=tray 一致）
        Closing += OnClosing;

        // 注销/关机不能被「收进托盘」拦住
        if (Application.Current is { } app)
        {
            app.SessionEnding += (_, _) => AllowExit = true;
        }

        // 设置项写在 XAML 里（固定在底部），这里补登进收起逻辑
        _navEntries.Add((SettingsNav, SettingsIcon, SettingsLabel, "设置"));

        if (_navEntries.Count > 0) _navEntries[0].Item.IsChecked = true;


    }

    // ------------------------------------------------------------------ //
    // 导航
    // ------------------------------------------------------------------ //

    /// <summary>外部入口（快捷面板的宫格）跳到指定分区；窗口最小化/收进托盘时先还原。</summary>
    public void NavigateTo(string tag)
    {
        ShowMain();

        foreach (var (item, _, _, _) in _navEntries)
        {
            if (item.Tag is string value && value == tag)
            {
                item.IsChecked = true;
                break;
            }
        }
    }

    /// <summary>从其它页面跳到通知页，并直接展开通知设置卡片。</summary>
    public void NavigateToNotificationSettings()
    {
        NavigateTo("notifications");
        _notificationsView?.ShowSettingsPanel();
    }

    /// <summary>从日志页跳到设置页，并直接定位到「数据与日志」卡片。</summary>
    public void NavigateToDataLogSettings()
    {
        NavigateTo("settings");
        _settingsView?.JumpToSection("SectionData");
    }

    /// <summary>托盘/面板的统一入口：先让主窗口回到前台，再切分页。</summary>
    public void ShowMain()
    {
        if (!IsVisible)
        {
            Show();
        }

        // 收进托盘时页面被丢掉了（ReleasePageCache），这里按收起前的分区重建。
        if (ContentHost.Content is null)
        {
            ContentHost.Content = CreatePage(_currentTag);
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        WindowFront.BringToFront(this);
    }

    /// <summary>托盘菜单：显示主窗口并切到指定分区。</summary>
    public void ShowPage(string tag)
    {
        ShowMain();
        NavigateTo(tag);
    }

    /// <summary>托盘菜单「退出」：绕过收进托盘的分支，真的关掉程序。</summary>
    public void ExitApplication()
    {
        AllowExit = true;
        OHelper.Wpf.App.ExitCompletely();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (AllowExit || !MinimizeToTray)
        {
            return;
        }

        e.Cancel = true;
        Hide();
        HiddenToTray?.Invoke();

        // 主窗口不需要热缓存（用户 2026-12-13 明确「及时回收」）：
        // 先丢掉所有页面实例（视觉树/字体/列表行），0.2 秒后做紧凑 GC + 修剪工作集。
        // 快捷面板是另一套策略：那边保留 10 分钟热缓存，不要混用。
        ReleasePageCache();
        MemoryTrim.Schedule(() => !IsVisible, delayMs: 200);
    }
    private void BuildNav()
    {
        var itemStyle = (Style)FindResource("NavItem");
        var toolsHeaderAdded = false;

        AddNavGroupLabel("常用", new Thickness(18, 8, 8, 4));

        foreach (var section in Sections)
        {
            if (section.Tag == "settings") continue;   // 设置固定在底部，XAML 里已经写了

            if (!toolsHeaderAdded && section.Tag == "transfers")
            {
                AddNavGroupLabel("工具", new Thickness(18, 14, 8, 4));
                toolsHeaderAdded = true;
            }

            var content = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new System.Windows.Shapes.Path
            {
                Data = (Geometry)FindResource(section.IconKey),
                Width = 16,
                Height = 16,
                // 16×16 网格里画的，按原尺寸放，别拉伸：拉伸会把 1.3 的描边连图形一起放大，
                // 铃铛这种窄图标会比文件夹粗一圈。
                Stretch = Stretch.None,
                StrokeThickness = 1.3,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            content.Children.Add(icon);
            var label = new TextBlock
            {
                Text = section.Label,
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center
            };
            content.Children.Add(label);

            var button = new RadioButton
            {
                Style = itemStyle,
                GroupName = "Nav",
                Tag = section.Tag,
                Content = content
            };
            // 线条颜色跟着导航项的 Foreground 走（选中态由 NavItem 模板切换），
            // Shape.Stroke 不参与属性继承，所以这里显式绑定到最近一层 RadioButton。
            icon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new Binding(nameof(Control.Foreground))
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(RadioButton), 1)
            });
            button.Checked += OnNavChecked;

            _navEntries.Add((button, icon, label, section.Label));
            NavPanel.Children.Add(button);
        }
    }

    private void AddNavGroupLabel(string text, Thickness margin)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = margin,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        _navGroupLabels.Add(label);
        NavPanel.Children.Add(label);
    }

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag }) return;

        if (Sections.FirstOrDefault(s => s.Tag == tag) is null) return;

        _currentTag = tag;
        ContentHost.Content = CreatePage(tag);

        // 点侧栏「通知」总是先看通知列表；进入设置子页由设置入口单独触发。
        if (tag == "notifications")
        {
            _notificationsView?.ShowList();
        }
    }

    /// <summary>
    /// 设置页和通知页共用同一个设置视图模型：通知设置迁到通知页后，两边读写同一组属性；
    /// 同时避免每次重建页面都新建一份带宿主事件订阅的视图模型。
    /// </summary>
    private SettingsViewModel SharedSettingsViewModel =>
        _settingsViewModel ??= new SettingsViewModel(AppHost.Current);

    /// <summary>按分区造页面；八个分区都已经是真页面，PlaceholderView 只给以后新增的分区兜底。</summary>
    private UIElement CreatePage(string tag)
    {
        var section = Sections.FirstOrDefault(s => s.Tag == tag) ?? Sections[0];
        return tag switch
        {
            "home" => _deviceView ??= new DeviceView(),
            "files" => _filesView ??= new FilesView(),
            "transfers" => _transfersView ??= new TransfersView(),
            "cast" => _castView ??= new CastView(),
            "scrcpy" => _scrcpyView ??= new ScrcpyView(),
            "notifications" => _notificationsView ??= new NotificationsView(SharedSettingsViewModel),
            "logs" => _logsView ??= new LogsView(),
            "settings" => _settingsView ??= new SettingsView(SharedSettingsViewModel),
            _ => new PlaceholderView(section.Title, section.Subtitle, section.Bullets)
        };
    }

    /// <summary>
    /// 主窗口收起进托盘时丢掉所有页面实例：WPF 视觉树、字体排版缓存、列表行都会跟着回收。
    /// 页面里对 AppHost 的订阅在各自的 Unloaded 里退订（FilesView / NotificationsView 已补），
    /// 下次 ShowMain 按 _currentTag 重建（重建代价几十毫秒，用户明确不要这层缓存）。
    /// </summary>
    private void ReleasePageCache()
    {
        // 先退订再断引用：页面里挂着的宿主事件/定时器会让页面一直活下去。
        _filesView?.DetachHost();
        _notificationsView?.DetachHost();
        _scrcpyView?.DetachHost();
        _castView?.DetachHost();
        _logsView?.DetachHost();

        ContentHost.Content = null;
        _deviceView = null;
        _filesView = null;
        _transfersView = null;
        _castView = null;
        _scrcpyView = null;
        _notificationsView = null;
        _logsView = null;
        _settingsView = null;
    }

    // ------------------------------------------------------------------ //
    // 导航收起 / 展开（收起后只留图标，52px）
    // ------------------------------------------------------------------ //
    private void OnNavToggleClick(object sender, RoutedEventArgs e) => SetNavCollapsed(!_navCollapsed);

    private void SetNavCollapsed(bool collapsed)
    {
        _navCollapsed = collapsed;

        NavColumn.Width = new GridLength(collapsed ? 52 : 174);
        NavToggleButton.ToolTip = collapsed ? "展开导航" : "收起导航";

        foreach (var (item, icon, label, name) in _navEntries)
        {
            icon.Margin = collapsed ? new Thickness(0) : new Thickness(0, 0, 10, 0);
            label.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;

            item.Padding = collapsed ? new Thickness(0) : new Thickness(10, 0, 8, 0);
            item.HorizontalContentAlignment = collapsed ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            item.ToolTip = collapsed ? name : null;
        }

        foreach (var groupLabel in _navGroupLabels)
        {
            groupLabel.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    // ------------------------------------------------------------------ //
    // 标题栏
    // ------------------------------------------------------------------ //
    /// <summary>最大化时 WindowRoot 的内缩量（和 <see cref="OnWindowStateChanged"/> 里保持一致）。</summary>
    private const double MaximizedContentInset = 7;

    /// <summary>最大化状态下按下标题栏后，鼠标移动超过这个距离才算「拖」，避免单击就还原窗口。</summary>
    private const double TitleDragThreshold = 4;

    private Point _titleDragDownPoint;
    private bool _titleDragArmed;

    private void OnTitleBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (e.ButtonState != MouseButtonState.Pressed) return;

        if (WindowState == WindowState.Maximized)
        {
            // 最大化时 DragMove() 是空操作 —— Windows 不允许直接拖一个最大化窗口，
            // 系统的做法是「拖一下先还原，再跟着鼠标走」。这里只记下按下点，
            // 等 MouseMove 里确认真的拖出去了才还原（否则单击标题栏就会把窗口还原掉）。
            _titleDragDownPoint = e.GetPosition(this);
            _titleDragArmed = true;
            return;
        }

        try { DragMove(); }
        catch (InvalidOperationException) { /* 拖动中窗口状态被改，忽略 */ }
    }

    private void OnTitleBarMouseMove(object sender, MouseEventArgs e)
    {
        if (!_titleDragArmed) return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _titleDragArmed = false;
            return;
        }

        var now = e.GetPosition(this);
        if (Math.Abs(now.X - _titleDragDownPoint.X) < TitleDragThreshold &&
            Math.Abs(now.Y - _titleDragDownPoint.Y) < TitleDragThreshold)
        {
            return;
        }

        _titleDragArmed = false;
        RestoreFromMaximizedAndDrag(now);
    }

    private void OnTitleBarMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _titleDragArmed = false;

    /// <summary>
    /// 最大化状态下拖动标题栏：还原成原来的尺寸，并把窗口挪到「光标还压在标题栏同一位置」，
    /// 然后交给 <see cref="Window.DragMove"/> 继续跟手 —— 和系统窗口从上沿往下拖的手感一致。
    /// </summary>
    private void RestoreFromMaximizedAndDrag(Point pointInWindow)
    {
        if (WindowState != WindowState.Maximized) return;

        // 最大化时 RestoreBounds 仍然是「还原后的位置和尺寸」，这正是用户想要的原始大小。
        var restored = RestoreBounds;
        if (restored.Width < 1 || restored.Height < 1) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var screen = PointToScreen(pointInWindow);
        var screenX = screen.X / dpi.DpiScaleX;
        var screenY = screen.Y / dpi.DpiScaleY;

        // 横向保持光标在标题栏里的相对位置（窗口变窄了也不会一下跳到最左边）。
        var ratioX = ActualWidth > 1 ? Math.Clamp(pointInWindow.X / ActualWidth, 0.05, 0.95) : 0.5;

        // 纵向按「离标题栏顶多远」对齐：最大化时内容整体内缩 7px，还原后没有这层内缩。
        var offsetY = Math.Max(0, pointInWindow.Y - MaximizedContentInset);

        WindowState = WindowState.Normal;
        Width = restored.Width;
        Height = restored.Height;
        Left = screenX - ratioX * restored.Width;
        Top = screenY - offsetY;

        // 位置/尺寸刚改，Win32 那边同步生效；用 Send 优先级把 DragMove 排在这次布局之后，
        // 否则它拿到的还是最大化时的矩形，拖起来会「跳一下」甚至拖不动。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { DragMove(); }
            catch (InvalidOperationException) { }
        }), System.Windows.Threading.DispatcherPriority.Send);
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnWindowStateChanged(object sender, EventArgs e)
    {
        var maximized = WindowState == WindowState.Maximized;

        // 状态一变，之前「按下待拖」的记录就作废，避免下一次拖动拿旧坐标去还原。
        _titleDragArmed = false;

        // 最小化后同样立刻回收，避免「挂着最小化、内存一直不变」。
        if (WindowState == WindowState.Minimized && !IsVisible)
        {
            MemoryTrim.Schedule(() => WindowState == WindowState.Minimized, delayMs: 200);
        }

        // 最大化时 WindowChrome 会把窗口撑到屏幕外一个 resize 边框，内容要补回来，
        // 否则贴边的文字和按钮会被切掉几个像素。
        WindowRoot.Margin = maximized ? new Thickness(7) : new Thickness(0);
        WindowRoot.BorderThickness = maximized ? new Thickness(0) : new Thickness(1);

        MaxButton.Content = maximized ? "\uE923" : "\uE922";
        MaxButton.ToolTip = maximized ? "向下还原" : "最大化";
    }

    // ------------------------------------------------------------------ //
    // 主题
    // ------------------------------------------------------------------ //
    private void OnThemeClick(object sender, RoutedEventArgs e) => ThemeManager.Toggle();

    /// <summary>
    /// 快捷面板：开一个不占任务栏的悬浮面板；托盘左键开着就收，没开就弹。
    /// 面板收起时只 Hide 不 Close，下次从同一位置滑出；只有真正关闭窗口才丢实例。
    /// </summary>
    public void ToggleQuickPanel()
    {
        if (_quickPanel is { IsLoaded: true } panel)
        {
            if (panel.IsVisible && !panel.IsHiding)
            {
                panel.HidePanel();
                return;
            }

            // 托盘那一下会先让面板失焦并自动收起，随后 Toggle 才到；
            // 收起动画期间 IsVisible 仍为 true，先用 guard 吞掉这一次，避免“关了又弹回来”。
            if (panel.ConsumeAutoHideGuard())
            {
                return;
            }

            panel.Present();
            return;
        }

        ShowQuickPanel();
    }

    /// <summary>托盘「拖拽发送」：独立浮岛。</summary>
    public void ShowDropZone() => OHelper.Wpf.Views.SendDropWindow.ShowForDrop();

    /// <summary>托盘左键和标题栏按钮共用：已开着就拉到前台，没开就新建。</summary>
    public void ShowQuickPanel()
    {
        if (_quickPanel is { IsLoaded: true } panel)
        {
            if (!panel.IsVisible)
            {
                panel.Present();
            }
            else
            {
                panel.Activate();
                WindowFront.BringToFront(panel);
            }

            return;
        }

        _quickPanel = new QuickPanelWindow(this);
        _quickPanel.Closed += (_, _) => _quickPanel = null;
        _quickPanel.Present();
    }

    private void OnEarbudsAutoShowRequested(DeviceInfo _)
    {
        Dispatcher.BeginInvoke(new Action(ShowQuickPanelCompactEarbuds));
    }

    /// <summary>连接上耳机后弹出快捷面板的精简耳机卡（和 TwsController 浮窗一致，由快捷面板同一窗口控制）。</summary>
    public void ShowQuickPanelCompactEarbuds()
    {
        if (_quickPanel is { IsLoaded: true } panel)
        {
            // 用户已经在用快捷面板就别抢页面；收起动画中则直接重新滑出来。
            if (panel.IsVisible && !panel.IsHiding)
            {
                return;
            }

            panel.PresentEarbudsCompact();
            return;
        }

        _quickPanel = new QuickPanelWindow(this);
        _quickPanel.Closed += (_, _) => _quickPanel = null;
        _quickPanel.PresentEarbudsCompact();
    }

    /// <summary>直接展开快捷面板的完整耳机页（手动入口 / 兼容旧调用）。</summary>
    public void ShowQuickPanelEarbuds()
    {
        if (_quickPanel is { IsLoaded: true } panel)
        {
            panel.ShowEarbudsPage();
            if (!panel.IsVisible || panel.IsHiding)
            {
                panel.Present();
            }
            else
            {
                panel.Activate();
                WindowFront.BringToFront(panel);
            }

            return;
        }

        _quickPanel = new QuickPanelWindow(this);
        _quickPanel.Closed += (_, _) => _quickPanel = null;
        _quickPanel.ShowEarbudsPage();
        _quickPanel.Present();
    }

    private void OnThemeChanged()
    {
        WindowEffects.ApplyTheme(this);
        ThemeButton.Content = ThemeManager.IsDark ? "\uE706" : "\uE708";
    }
}



