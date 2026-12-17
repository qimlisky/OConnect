using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using OConnect.Core.Models;
using OConnect.Wpf.Hosting;
using OConnect.Wpf.Interop;

namespace OConnect.Wpf.Views;

/// <summary>
/// 拖文件到右下角热点时冒出来的小投放窗（移植自 winui3APP/Views/DropZoneWindow）。
/// <para>只做两件事：一，告诉用户「可以放」；二，把放下的文件交给宿主（<see cref="FilesDropped"/>）。</para>
/// <para>[!] 显示时不激活窗口（WS_EX_NOACTIVATE + ShowActivated=false）：OLE 拖拽期间抢焦点，
/// 有些拖拽源会因此把这次拖拽判成「被取消」。</para>
/// </summary>
public partial class SendDropWindow : Window
{
    /// <summary>放下的文件（绝对路径）。宿主负责入队上传。</summary>
    public event Action<IReadOnlyList<string>>? FilesDropped;

    private static SendDropWindow? _current;

    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExNoActivate = 0x08000000;

    /// <summary>
    /// 探针阶段的「隐形但可命中」底色：alpha=1。
    /// 不能给元素 Opacity=0（那样像素 alpha=0，分层窗鼠标直接穿透，OLE 收不到 DragEnter），
    /// 也不能让深色卡面以低不透明度铺在桌面上 —— 白底桌面上会看到一块灰方块，就是「弹窗显示有问题」。
    /// </summary>
    private static readonly Brush ProbeBrush =
        new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));

    private void ApplyProbeVisual()
    {
        ZoneRoot.Opacity = 1;
        ZoneRoot.Background = ProbeBrush;
        ZoneRoot.BorderBrush = Brushes.Transparent;
        Highlight.Background = Brushes.Transparent;
        IconBadge.Opacity = 0;
        TitleText.Opacity = 0;
        HintText.Opacity = 0;
    }

    private void ApplyCardVisual()
    {
        ZoneRoot.Opacity = 1;

        // [!] 不用缓存的 Brush 变量还原：DynamicResource 在构造期可能还没解析（读到 null），
        // 之前就是这样把卡片背景设成 null、松手后整张卡「透明」。SetResourceReference
        // 等价于重挂 DynamicResource，换主题也会自动重取色。
        ZoneRoot.SetResourceReference(Border.BackgroundProperty, "FlyoutBrush");
        ZoneRoot.SetResourceReference(Border.BorderBrushProperty, "CardStrokeBrush");

        Highlight.Background = Brushes.Transparent;
        IconBadge.Opacity = 1;
        TitleText.Opacity = 1;
        HintText.Opacity = 1;
    }

    private readonly AppHost _host = AppHost.Current;

    private bool _shown;
    private bool _probeOnly;
    private bool _hasRealFiles;
    private bool _tracking;
    private int _showGeneration;
    private string _pendingHint = "发送到手机 Download/Share";
    private double _anchorBottom;

    private DispatcherTimer? _dismissTimer;
    private DispatcherTimer? _progressTimer;
    private DispatcherTimer? _idleTrimTimer;
    private readonly HashSet<string> _trackedIds = new(StringComparer.Ordinal);

    /// <summary>投放窗收起后静置多久才回收：太早会打断「拖第二次」的连贯感，1 分钟足够用。</summary>
    private const int IdleTrimSeconds = 60;

    public SendDropWindow()
    {
        InitializeComponent();

        // 卡片视觉统一由 ApplyCardVisual 挂回 DynamicResource（FlyoutBrush / CardStrokeBrush），
        // 不再缓存 Brush —— 构造期 DynamicResource 可能还没解析，缓存到的就是 null。
        ApplyCardVisual();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var exStyle = GetWindowLongPtrW(hwnd, GwlExStyle).ToInt64();
            SetWindowLongPtrW(hwnd, GwlExStyle, new IntPtr(exStyle | WsExToolWindow | WsExNoActivate));
        };

        Closed += (_, _) =>
        {
            _idleTrimTimer?.Stop();
            StopProgressTimer();
            if (ReferenceEquals(_current, this))
            {
                _current = null;
            }
        };

        // 缩放变了就把探针重新钉回右下角：按旧 DPI 算的坐标在新显示器上会歪十几像素，
        // 探针和鼠标位置一错位，OLE 就收不到 DragEnter。
        DpiChanged += (_, _) =>
        {
            if (!_shown)
            {
                return;
            }

            var height = ActualHeight > 1 ? ActualHeight : Height;
            var (left, top) = Placement(height);
            Left = left;
            Top = top;
            _anchorBottom = top + height;
            BringTopmost();
        };
    }

    /// <summary>进程内唯一的那张投放窗：热点探测和托盘菜单共用同一个实例。</summary>
    public static SendDropWindow Ensure()
    {
        _current ??= new SendDropWindow();
        return _current;
    }

    /// <summary>托盘/菜单手动叫出投放窗（不再靠热点探测）。</summary>
    public static void ShowForDrop()
    {
        var window = Ensure();
        window.ShowActivated = true;
        window.Present("发送到手机 Download/Share");
        try
        {
            window.Activate();
        }
        catch
        {
            // 激活失败不影响拖放
        }
    }

    private (double Left, double Top) Placement(double heightDip)
    {
        // 按「当前显示器」的 DIP 工作区算，不用 SystemParameters.WorkArea：
        // 后者是系统 DPI 下的主屏值，125% 缩放时窗口会差十几像素、还会压到任务栏。
        var area = Interop.MonitorDpi.PrimaryWorkAreaDip();
        var scale = Interop.MonitorDpi.ScaleOf(Interop.MonitorDpi.Primary());
        var left = Interop.MonitorDpi.SnapToPixel(
            area.Right - DropZoneGeometry.WidthDip - DropZoneGeometry.RightMarginDip, scale);
        var top = Interop.MonitorDpi.SnapToPixel(
            area.Bottom - heightDip - DropZoneGeometry.BottomGapDip, scale);
        return (left, top);
    }

    /// <summary>在右下角放一个 300×96 的 OLE 探针（几乎透明）。只有真文件 DragEnter 后卡片才亮。</summary>
    public void Probe(string hint)
    {
        if (_shown && _tracking)
        {
            BringTopmost();
            return;
        }

        _dismissTimer?.Stop();
        _idleTrimTimer?.Stop();
        _pendingHint = hint;
        _probeOnly = true;
        _tracking = false;
        _hasRealFiles = false;
        _showGeneration++;

        TitleText.Text = "松手就发到手机";
        HintText.Text = hint;
        SendProgress.Visibility = Visibility.Collapsed;
        SendProgress.Value = 0;
        CancelButton.Visibility = Visibility.Collapsed;
        DropSurface.Background = Brushes.Transparent;
        ResetCardBackground();

        SizeToContent = SizeToContent.Manual;
        Width = DropZoneGeometry.WidthDip;
        Height = DropZoneGeometry.ProbeHeightDip;

        var (left, top) = Placement(Height);
        Left = left;
        Top = top;
        _anchorBottom = top + Height;

        ApplyProbeVisual();
        Opacity = 1;
        ShowNoActivate();
        _shown = true;
        BringTopmost();
        _host.Log.Info("Drop", $"投放探针已放置：{Left:F0},{Top:F0} {Width:F0}×{Height:F0}");
    }

    /// <summary>展开成真正的投放卡（手动入口或已确认是文件）。</summary>
    public void Present(string hint)
    {
        _dismissTimer?.Stop();
        _idleTrimTimer?.Stop();
        _pendingHint = hint;
        _probeOnly = false;
        _tracking = false;
        _hasRealFiles = false;
        _showGeneration++;

        TitleText.Text = "松手就发到手机";
        HintText.Text = hint;
        SendProgress.Visibility = Visibility.Collapsed;
        SendProgress.Value = 0;
        CancelButton.Visibility = Visibility.Collapsed;
        DropSurface.Background = Brushes.Transparent;
        ResetCardBackground();

        SizeToContent = SizeToContent.Manual;
        Width = DropZoneGeometry.WidthDip;
        Height = DropZoneGeometry.ProbeHeightDip;

        var (left, top) = Placement(Height);
        Left = left;
        Top = top;
        _anchorBottom = top + Height;

        ZoneRoot.Opacity = 1;
        Opacity = 1;
        ApplyCardVisual();
        ShowNoActivate();
        _shown = true;
        BringTopmost();
    }

    /// <summary>OLE 确认是文件后：只提透明度，**不改窗口尺寸**（改尺寸会把光标甩出命中区，OLE 当场 DragLeave）。</summary>
    private void Expand()
    {
        if (_shown && !_probeOnly)
        {
            return;
        }

        _probeOnly = false;
        ApplyCardVisual();
        Opacity = 1;
        TitleText.Text = "松手，文件进手机";
        HintText.Text = _pendingHint;
        BringTopmost();
        _host.Log.Info("Drop", "投放探针展开为卡片（DragEnter 确认是文件）");
    }

    /// <summary>收起（拖拽结束/鼠标松开/时间到）。正在发文件时不收。</summary>
    public void Dismiss()
    {
        if (_tracking)
        {
            return;
        }

        HideNow();
    }

    /// <summary>松手后等一小会儿再收：OLE 的 Drop 和鼠标钩子的 LButtonUp 是两套消息，收早了会挡住刚好那一 Drop。</summary>
    public void DismissSoon()
    {
        if (_tracking || !_shown)
        {
            return;
        }

        var generation = _showGeneration;
        _dismissTimer?.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _dismissTimer = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (generation == _showGeneration && !_tracking)
            {
                HideNow();
            }
        };
        timer.Start();
    }

    private void HideNow()
    {
        if (!_shown)
        {
            return;
        }

        _shown = false;
        _probeOnly = false;
        _hasRealFiles = false;
        CancelButton.Visibility = Visibility.Collapsed;
        Opacity = 1;
        Hide();

        // 收起后静置 1 分钟再回收：先把这一轮的字/进度/任务 ID 放掉，
        // 再让宿主做紧凑 GC + 修剪工作集。中途又拖一次会把这个计时器停掉。
        RestartIdleTrim();
    }

    private void RestartIdleTrim()
    {
        if (_idleTrimTimer is null)
        {
            _idleTrimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(IdleTrimSeconds) };
            _idleTrimTimer.Tick += (_, _) =>
            {
                _idleTrimTimer?.Stop();
                if (_shown || _tracking)
                {
                    return;
                }

                ReleaseTransient();
                Earbuds.MemoryTrim.Schedule(() => !_shown && !IsVisible);
                _host.Log.Debug("Drop", "投放窗静置 1 分钟，已回收临时对象");
            };
        }

        _idleTrimTimer.Stop();
        _idleTrimTimer.Start();
    }

    /// <summary>丢掉这一轮的临时对象，但保留窗口实例：下次拖文件不用重建分层窗口。</summary>
    private void ReleaseTransient()
    {
        _trackedIds.Clear();
        _dismissTimer?.Stop();
        _dismissTimer = null;
        _progressTimer?.Stop();
        _progressTimer = null;
        TitleText.Text = string.Empty;
        HintText.Text = string.Empty;
        SendProgress.Visibility = Visibility.Collapsed;
        SendProgress.Value = 0;
        CancelButton.Visibility = Visibility.Collapsed;
        DropSurface.Background = Brushes.Transparent;
    }

    private void ShowNoActivate()
    {
        if (IsVisible)
        {
            return;
        }

        Show();
    }

    private void BringTopmost()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                _ = SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
            }
        }
        catch
        {
            // 窗口还没建好：下次 Present 还会再抬
        }
    }

    // ── 拖放 ────────────────────────────────────────────────────────────────

    private static string[] GetFiles(DragEventArgs e)
    {
        try
        {
            return e.Data.GetDataPresent(DataFormats.FileDrop)
                ? e.Data.GetData(DataFormats.FileDrop) as string[] ?? []
                : [];
        }
        catch
        {
            return [];
        }
    }

    private void OnDragEnter(object sender, DragEventArgs e)
    {
        var files = GetFiles(e).Where(File.Exists).ToArray();
        _hasRealFiles = files.Length > 0;

        if (_hasRealFiles)
        {
            if (_probeOnly)
            {
                Expand();
            }

            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            if (!_probeOnly)
            {
                Dismiss();
            }
        }

        e.Handled = true;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!_hasRealFiles)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (_probeOnly)
        {
            Expand();
        }

        e.Effects = DragDropEffects.Copy;
        TitleText.Text = "松开，文件进手机";

        // 高亮只刷在叠加层：直接改 ZoneRoot.Background 会把整张卡换成半透明，
        // 用户看到的就是「卡没了、字浮在桌面」（2026-12-13 截图）。
        Highlight.Background = new SolidColorBrush(Color.FromArgb(0x1F, 0x00, 0x78, 0xD4));
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        if (_probeOnly)
        {
            return;
        }

        ResetCardBackground();
        TitleText.Text = "松手就发到手机";
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        // Drop 一开始就必须留住窗口：入队和后续进度都要在这里显示
        _dismissTimer?.Stop();
        ResetCardBackground();

        var paths = GetFiles(e).Where(File.Exists).ToList();
        if (paths.Count == 0)
        {
            _hasRealFiles = false;
            _tracking = false;
            HideNow();
            e.Handled = true;
            return;
        }

        _hasRealFiles = true;
        if (_probeOnly)
        {
            Expand();
        }

        _tracking = true;
        TitleText.Text = $"正在发送 {paths.Count} 个文件…";
        e.Handled = true;

        try
        {
            FilesDropped?.Invoke(paths);
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Drop", ex, "投放窗回调失败");
            ShowResult("发送失败");
        }
    }

    // ── 进度 / 取消 ─────────────────────────────────────────────────────────

    /// <summary>跟踪这一批传输任务；每 500ms 从这里取进度。</summary>
    public void TrackTasks(IReadOnlyCollection<string> taskIds)
    {
        _trackedIds.Clear();
        foreach (var id in taskIds)
        {
            _trackedIds.Add(id);
        }

        if (_trackedIds.Count == 0)
        {
            return;
        }

        _dismissTimer?.Stop();
        _idleTrimTimer?.Stop();
        SendProgress.Visibility = Visibility.Visible;
        SendProgress.Value = 0;
        CancelButton.Visibility = Visibility.Visible;
        _tracking = true;
        TitleText.Text = "开始发送…";
        HintText.Text = "Download/Share";
        StartProgressTimer();
        FitToContent();
    }

    private void StartProgressTimer()
    {
        _progressTimer ??= CreateProgressTimer();
        _progressTimer.Start();
    }

    private DispatcherTimer CreateProgressTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) => RefreshProgress();
        return timer;
    }

    private void StopProgressTimer() => _progressTimer?.Stop();

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        var ids = _trackedIds.ToArray();
        foreach (var id in ids)
        {
            try
            {
                _host.Transfers.Cancel(id);
            }
            catch (Exception ex)
            {
                _host.Log.Warn("Drop", $"取消传输任务失败（{id}）：{ex.Message}");
            }
        }

        _host.Log.Info("Drop", ids.Length == 0
            ? "用户取消投放传输（没有记录到任务 ID）"
            : $"用户取消投放传输，共 {ids.Length} 个任务");

        StopProgressTimer();
        _tracking = false;
        ShowResult("已取消发送");
    }

    private void RefreshProgress()
    {
        try
        {
            var mine = _host.Transfers.Tasks.Where(t => _trackedIds.Contains(t.Id)).ToList();
            if (mine.Count == 0)
            {
                StopProgressTimer();
                if (_tracking)
                {
                    ShowResult("任务已结束");
                }

                return;
            }

            var finished = mine.Count(t => t.IsFinished);
            var completed = mine.Count(t => t.State == TransferState.Completed);
            var failed = mine.Count(t => t.State is TransferState.Failed or TransferState.Canceled);
            var current = mine.FirstOrDefault(t => t.IsRunning) ?? mine.FirstOrDefault(t => !t.IsFinished);

            if (current is not null)
            {
                TitleText.Text = $"发送中 {Math.Min(finished + 1, mine.Count)}/{mine.Count}";
                HintText.Text = current.ProgressDetailText;
                SendProgress.Value = current.ProgressPercent;
            }

            if (finished == mine.Count)
            {
                StopProgressTimer();
                SendProgress.Value = 100;
                ShowResult(failed > 0
                    ? $"完成 {completed} 个，失败 {failed} 个"
                    : $"已发送 {completed} 个到手机");
            }
        }
        catch
        {
            // 进度刷新失败不影响发送本身
            StopProgressTimer();
        }
    }

    /// <summary>按当前内容重新量高度，底边保持不动（进度条出现时不会被裁掉）。</summary>
    private void FitToContent()
    {
        if (!_shown || _probeOnly)
        {
            return;
        }

        try
        {
            SizeToContent = SizeToContent.Height;
            UpdateLayout();

            var height = ActualHeight;
            if (double.IsNaN(height) || height <= 8)
            {
                height = DropZoneGeometry.ProbeHeightDip;
            }

            var area = Interop.MonitorDpi.PrimaryWorkAreaDip();
            var scale = Interop.MonitorDpi.ScaleOf(Interop.MonitorDpi.Primary());
            var top = _anchorBottom - height;
            if (top < area.Top + 8)
            {
                top = area.Top + 8;
            }

            Left = Interop.MonitorDpi.SnapToPixel(
                area.Right - DropZoneGeometry.WidthDip - DropZoneGeometry.RightMarginDip, scale);
            Top = Interop.MonitorDpi.SnapToPixel(top, scale);
            BringTopmost();
        }
        catch
        {
            // 尺寸调整失败不影响发送本身
        }
    }

    /// <summary>一句结果，1.2 秒后自动收起。</summary>
    public void ShowResult(string text)
    {
        _dismissTimer?.Stop();
        TitleText.Text = text;
        HintText.Text = "Download/Share";
        SendProgress.Visibility = Visibility.Collapsed;
        CancelButton.Visibility = Visibility.Collapsed;
        DropSurface.Background = Brushes.Transparent;
        ResetCardBackground();
        StopProgressTimer();
        _trackedIds.Clear();
        _tracking = false;
        FitToContent();

        var generation = _showGeneration;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (generation == _showGeneration)
            {
                HideNow();
            }
        };
        timer.Start();
    }

    private void ResetCardBackground() => ApplyCardVisual();

    private const int HwndTopmost = -1;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, int hWndInsertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
