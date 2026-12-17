using System;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace OConnect.Wpf.Views;

/// <summary>手机通知浮层：右下角一张卡片，多条排队，点一下打开通知页。</summary>
public partial class NoticeToastWindow : Window
{
    /// <summary>排队上限：手机推得太猛时只保留最新的，避免队列无限涨、内存跟着涨。</summary>
    private const int MaxQueue = 12;

    private static NoticeToastWindow? _current;
    private readonly Queue<(string Title, string Body, byte[]? Icon, string? App)> _queue = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private int _seconds = 5;
    private bool _disposed;

    /// <summary>这条是不是「设置页的样式预览」：预览点一下只关掉，不跳通知页。</summary>
    private bool _isPreview;

    /// <summary>卡片背景不透明度（1 = 实心），由 Show 的 backdrop 参数决定。</summary>
    private double _backdrop = 1.0;

    /// <summary>标题、正文的行高（与 XAML 的 LineHeight 一致），行数上限按内容类型自适应。</summary>
    private const double TitleLineHeight = 19;
    private const double BodyLineHeight = 18;
    private const int TitleMaxLines = 2;
    private const int BodyMaxLines = 5;

    /// <summary>极长内容的兜底高度（DIP）。到顶就靠 TextTrimming 省略，窗口不会再长。</summary>
    private const double MaxToastHeight = 420;

    /// <summary>Beta 内容高度自适应的可调最高高度范围（DIP）。</summary>
    private const int MinBetaMaxHeight = 140;
    private const int MaxBetaMaxHeight = 600;
    private const int DefaultBetaMaxHeight = 240;

    /// <summary>
    /// 卡片里除标题/正文外的固定纵向占用（DIP）：
    /// 根 Grid 上下 Margin 8+8=16、Card 上下 Padding 11+11=22、边框 1+1=2、
    /// 顶行（按钮高 20 + 下边距 7）=27。
    /// </summary>
    private const double BetaChromeHeight = 67;

    /// <summary>Beta 内容高度自适应是否开启（设置里手动开）。</summary>
    private bool _autoHeightBeta;

    /// <summary>Beta 内容高度自适应时的窗口最高高度（DIP）。</summary>
    private int _maxHeight = DefaultBetaMaxHeight;

    public NoticeToastWindow()
    {
        InitializeComponent();

        // 高度自己算（FitToContent），不用 SizeToContent：SizeToContent 在 Hide() 之后
        // 会沿用上一条通知的高度，短内容就被挤到卡片下部、中间空一大块。
        SizeToContent = SizeToContent.Manual;

        _timer.Tick += (_, _) => Next();
        TitleText.MaxHeight = TitleMaxLines * TitleLineHeight;
        BodyText.MaxHeight = BodyMaxLines * BodyLineHeight;

        // 应用图标裁成圆形：18px 的方图直接放上去，视觉上会和「小圆图标」的设计对不上。
        IconImage.Clip = new EllipseGeometry(new Point(9, 9), 9, 9);
        MouseLeftButtonUp += (_, e) =>
        {
            // 小叉是按钮，点它只关这一条；别顺手把通知页也打开。
            if (IsInsideButton(e.OriginalSource))
            {
                return;
            }

            Hide();
            if (_isPreview)
            {
                return;
            }

            if (Application.Current.MainWindow is Shell.ShellWindow shell)
            {
                shell.ShowPage("notifications");
            }
        };

        // 显示器缩放变了（换屏 / 改缩放），右下角贴边要按新 DPI 重算，不然会压到任务栏
        DpiChanged += (_, _) =>
        {
            var area = Interop.MonitorDpi.PrimaryWorkAreaDip();
            Left = area.Right - Width - 16;
            if (IsVisible)
            {
                Top = area.Bottom - (ActualHeight > 1 ? ActualHeight : 140) - 16;
            }
        };

        // 浮层只 Hide、不 Close；这里兜住真正的关闭（系统关机、Explorer 重启等），
        // 顺手清掉图标引用和静态实例，不然下次 Show 会抢一个已经关掉的窗口。
        Closed += (_, _) =>
        {
            _disposed = true;
            _timer.Stop();
            _queue.Clear();
            IconImage.Source = null;
            if (ReferenceEquals(_current, this))
            {
                _current = null;
            }
        };
    }

    /// <param name="backdrop">
    /// 卡片背景不透明度：1 = 实心；越小越透明（0.6 左右就是「大部分透明」）。
    /// 只改卡片底色和描边，不动文字，所以透明度再低也读得清。
    /// </param>
    public static void Show(
        string title, string body, int seconds, byte[]? icon = null, string? app = null, double backdrop = 1.0,
        bool autoHeightBeta = false, int maxHeight = DefaultBetaMaxHeight)
    {
        if (_current is null || _current._disposed)
        {
            _current = new NoticeToastWindow();
        }

        _current._isPreview = false;
        _current._autoHeightBeta = autoHeightBeta;
        _current._maxHeight = Math.Clamp(maxHeight, MinBetaMaxHeight, MaxBetaMaxHeight);
        _current.ApplyBackdrop(backdrop);
        _current.Enqueue(title, body, seconds, icon, app);
    }

    /// <summary>
    /// 设置页调样式时的预览：**在通知真正弹出的位置**（右下角）弹一条样例，
    /// 用的是当前的不透明度，所以调滑杆能立刻看到最终效果（#451）。
    /// </summary>
    public static void Preview(
        double backdrop, int seconds = 4, bool autoHeightBeta = false, int maxHeight = DefaultBetaMaxHeight)
    {
        if (_current is null || _current._disposed)
        {
            _current = new NoticeToastWindow();
        }

        _current._isPreview = true;
        _current._autoHeightBeta = autoHeightBeta;
        _current._maxHeight = Math.Clamp(maxHeight, MinBetaMaxHeight, MaxBetaMaxHeight);
        _current.ApplyBackdrop(backdrop);

        // Beta 自适应高度开启时用较长样例，能直接看出卡片随内容变高、到上限后省略的效果。
        var sampleBody = autoHeightBeta
            ? "真实通知就在这个位置弹出，这是当前样式；调透明度可以马上看到变化。\n\n（Beta 高度自适应预览）这是一段较长的示例正文，用来演示通知卡片会随内容自动变高，但最高不会超过下面设置的上限；超过上限的部分会自动省略。"
            : "真实通知就在这个位置弹出，这是当前样式；调透明度可以马上看到变化。";

        _current.Enqueue(
            "通知预览",
            sampleBody,
            Math.Clamp(seconds, 2, 10),
            null,
            "OConnect");
    }

    /// <summary>
    /// 按设置里的不透明度刷卡片与底板：给同一个画刷颜色换 alpha，并把描边/阴影调淡。
    /// 半透明时如果还留着 1px 描边和重阴影，会出现「一圈看得见的框」，比实心还显眼。
    /// </summary>
    private void ApplyBackdrop(double backdrop)
    {
        var value = Math.Clamp(backdrop, 0.35, 1.0);
        _backdrop = value;

        if (TryFindResource("FlyoutBrush") is not SolidColorBrush source)
        {
            return;
        }

        var baseColor = source.Color;
        var tinted = new SolidColorBrush(Color.FromArgb(
            (byte)Math.Round(255 * value), baseColor.R, baseColor.G, baseColor.B));
        tinted.Freeze();

        Card.Background = tinted;
        var plate = Root.Children.Count > 0 ? Root.Children[0] as System.Windows.Controls.Border : null;
        if (plate is not null)
        {
            plate.Background = tinted;
        }

        var solid = value >= 0.99;
        Card.BorderThickness = solid ? new Thickness(1) : new Thickness(0);
        if (plate is not null)
        {
            plate.BorderThickness = solid ? new Thickness(1) : new Thickness(0);
            if (plate.Effect is System.Windows.Media.Effects.DropShadowEffect shadow)
            {
                shadow.Opacity = solid ? 0.28 : 0.16;
            }
        }
    }

    private void Enqueue(string title, string body, int seconds, byte[]? icon, string? app)
    {
        if (_disposed)
        {
            return;
        }

        _seconds = Math.Clamp(seconds, 2, 60);

        // 手机在短时间内连推几十条时，保留最新的一批：旧的最多再打扰一次就丢掉。
        while (_queue.Count >= MaxQueue)
        {
            _queue.Dequeue();
        }

        _queue.Enqueue((title, body, icon, app));
        if (!IsVisible)
        {
            ShowNext();
        }
    }

    private void ShowNext()
    {
        if (_disposed)
        {
            return;
        }

        if (_queue.Count == 0)
        {
            IconImage.Source = null;
            Hide();
            return;
        }

        var (title, body, icon, app) = _queue.Dequeue();
        ApplyContent(title, body, app);
        SetIcon(icon);

        // 主题可能在两次通知之间换过（FlyoutBrush 变了），这里按记住的不透明度重刷一次。
        ApplyBackdrop(_backdrop);

        // 先把高度按这一条内容钉死，再定位。窗口高度的来源只有一个：内容量出来的高度。
        FitToContent();

        // 按显示器自己的 DIP 工作区：125%/150% 下 SystemParameters.WorkArea 会把卡片
        // 顶出右边或压到任务栏上，边距也跟着糊
        var area = Interop.MonitorDpi.PrimaryWorkAreaDip();
        var scale = Interop.MonitorDpi.ScaleOf(Interop.MonitorDpi.Primary());
        Left = Interop.MonitorDpi.SnapToPixel(area.Right - Width - 16, scale);

        if (!IsVisible)
        {
            Show();
        }

        // 显示后再核一次：字体度量在窗口真正上屏前可能还没落定，
        // 高度差一点点就用实际高度重新贴底，避免卡片底边离开任务栏或在下面留缝。
        UpdateLayout();
        FitToContent();
        UpdateLayout();

        var actual = ActualHeight > 0 ? ActualHeight : Height;
        Top = Interop.MonitorDpi.SnapToPixel(area.Bottom - actual - 16, scale);

        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        _timer.Stop();
        _timer.Interval = TimeSpan.FromSeconds(_seconds);
        _timer.Start();
    }

    /// <summary>
    /// 内容自适应排布：手机通知的正文格式很杂（带缩进、空行、零宽字符、NBSP、\r\n 混用），
    /// 直接塞进 TextBlock 会出现一大段空白或怪异缩进。这里统一清一遍：
    /// 逐行去首尾空白、连续空行最多留一行、去掉控制/零宽字符；标题和正文完全相同时只留标题。
    /// </summary>
    private void ApplyContent(string title, string body, string? app)
    {
        var headline = Normalize(title);
        var detail = Normalize(body);
        if (detail.Length > 0 && string.Equals(headline, detail, StringComparison.Ordinal))
        {
            detail = string.Empty;
        }

        AppText.Text = string.IsNullOrWhiteSpace(app) ? "手机通知" : app!;

        TitleText.Text = headline;
        TitleText.Visibility = headline.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        BodyText.Text = detail;
        BodyText.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        BodyText.Margin = headline.Length > 0 && detail.Length > 0 ? new Thickness(0, 3, 0, 0) : new Thickness(0);
    }

    /// <summary>
    /// 把窗口高度钉成「这一条内容实际需要的高度」。
    ///
    /// <para>为什么不用 <c>SizeToContent</c>：它会在窗口 Hide() 之后再 Show() 时沿用上一次
    /// 的高度（长正文撑到 6 行的高度留着），短内容就贴在卡片下部，上面空出 60 多 DIP
    /// —— 2026-12-14 现场截图就是这个。改成自己 Measure 一次，窗口高度只由内容决定。</para>
    /// </summary>
    private void FitToContent()
    {
        var margin = Root.Margin;
        var available = Width - margin.Left - margin.Right;
        if (available < 160)
        {
            available = 160;
        }

        // 标题上限始终保留 2 行；正文在常规模式下仍是 5 行，Beta 模式下按剩余高度自动放宽。
        TitleText.MaxHeight = TitleMaxLines * TitleLineHeight;

        double cap;
        if (_autoHeightBeta)
        {
            cap = Math.Clamp(_maxHeight, MinBetaMaxHeight, MaxBetaMaxHeight);

            // Card 内文本可用宽度：减去边框左右 2 与 Padding 左右 28。
            var textWidth = Math.Max(80, available - 30);
            double titleHeight = 0;
            if (TitleText.Visibility == Visibility.Visible)
            {
                TitleText.Measure(new Size(textWidth, double.PositiveInfinity));
                titleHeight = Math.Min(TitleText.DesiredSize.Height, TitleMaxLines * TitleLineHeight);
            }

            var gap = titleHeight > 0 && BodyText.Visibility == Visibility.Visible ? 3 : 0;
            var bodyBudget = cap - BetaChromeHeight - titleHeight - gap;
            BodyText.MaxHeight = Math.Max(BodyLineHeight, bodyBudget);
        }
        else
        {
            cap = MaxToastHeight;
            BodyText.MaxHeight = BodyMaxLines * BodyLineHeight;
        }

        Card.Measure(new Size(available, double.PositiveInfinity));
        var target = Math.Ceiling(Card.DesiredSize.Height) + margin.Top + margin.Bottom;

        // 兜底：极短/极长都不让窗口变成一条缝或占满右半屏；Beta 模式上限由设置控制
        target = Math.Clamp(target, 64, cap);
        if (Math.Abs(Height - target) > 0.5)
        {
            Height = target;
        }
    }

    private static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            var text = new StringBuilder(line.Length);
            foreach (var ch in line)
            {
                switch (ch)
                {
                    case '\t':
                        text.Append(' ');
                        break;
                    case '\u00A0':
                        text.Append(' ');
                        break;
                    case '\u200B':
                    case '\u200C':
                    case '\u200D':
                    case '\uFEFF':
                        break;
                    default:
                        if (!char.IsControl(ch))
                        {
                            text.Append(ch);
                        }

                        break;
                }
            }

            var cleaned = text.ToString().Trim();
            if (cleaned.Length == 0)
            {
                // 连续空行只留一行；开头/结尾的空行直接丢。
                if (kept.Count > 0 && kept[^1].Length > 0)
                {
                    kept.Add(string.Empty);
                }

                continue;
            }

            kept.Add(cleaned);
        }

        while (kept.Count > 0 && kept[^1].Length == 0)
        {
            kept.RemoveAt(kept.Count - 1);
        }

        return string.Join("\n", kept);
    }

    /// <summary>点击源是不是落在某个按钮里（小叉、以后可能加的操作钮）。</summary>
    private static bool IsInsideButton(object? source)
    {
        var node = source as DependencyObject;
        while (node is not null)
        {
            if (node is System.Windows.Controls.Primitives.ButtonBase)
            {
                return true;
            }

            node = node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(node)
                : System.Windows.LogicalTreeHelper.GetParent(node);
        }

        return false;
    }

    /// <summary>右上角那个小叉：只掐掉当前这条，队列里还有就接上下一条，没有就淡出。</summary>
    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Next();
    }

    private void SetIcon(byte[]? icon)    {
        var source = NotificationIconConverter.Decode(icon);
        IconImage.Source = source;
        IconImage.Visibility = source is null ? Visibility.Collapsed : Visibility.Visible;
        IconFallback.Visibility = source is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Next()
    {
        _timer.Stop();
        if (_queue.Count > 0)
        {
            ShowNext();
            return;
        }

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140));
        fade.Completed += (_, _) =>
        {
            Hide();
            // 隐藏后不保留这一条的图标，下一次 ShowNext 会重新设。
            IconImage.Source = null;
        };
        BeginAnimation(OpacityProperty, fade);
    }
}
