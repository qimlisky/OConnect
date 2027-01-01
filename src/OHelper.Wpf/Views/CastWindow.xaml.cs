using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OHelper.Core.Cast;
using OHelper.Wpf.Earbuds;
using OHelper.Wpf.Hosting;

namespace OHelper.Wpf.Views;

/// <summary>
/// 官方 ODMF 投屏的显示窗口。软解帧走 WriteableBitmap，D3D11VA 硬解帧走 D3DImage
/// 共享表面；解码在 CastFfmpegDecoder，窗口生命周期由 CastSessionHost 管。
/// </summary>
public partial class CastWindow : Window
{
    private readonly Action _onClosed;
    private WriteableBitmap? _bitmap;
    private D3DImage? _d3dImage;
    private IntPtr _hwSurface;
    private long _hwUnavailableAtMs;
    private int _videoWidth;
    private int _videoHeight;
    private bool _applyingSize;
    private bool _userResized;
    private bool _loaded;
    private double _lastClientWidth;
    private double _lastClientHeight;

    // ── UIBC（鼠标 -> 手机）─────────────────────────────────────────────────
    private bool _touchDown;
    private int _lastTouchX;
    private int _lastTouchY;
    private long _lastTouchSendTicks;
    private int _wheelAccum;
    private long _uibcSent;
    private long _uibcFailures;
    private int _touchPadTop;
    private int _touchPadBottom;
    private const int TouchMoveIntervalMs = 20;
    private const int VirtualKeyBack = 4;

    public CastWindow(int videoWidth, int videoHeight, Action onClosed)
    {
        _onClosed = onClosed;
        _videoWidth = videoWidth;
        _videoHeight = videoHeight;
        InitializeComponent();

        Loaded += OnLoaded;
        RootGrid.SizeChanged += OnClientSizeChanged;
        FitToWorkArea(videoWidth, videoHeight);
        Closed += (_, _) =>
        {
            // 投屏是一整屏 BGRA 位图（1080p ≈ 8MB，2K ≈ 20MB）；窗口关掉后别让它跟着
            // 窗口对象一起留在托管堆里等 GC，先断引用再回调宿主（宿主会同步释放
            // 解码器/音频/帧缓冲，见 CastSessionHost.OnWindowClosed/CloseForPhoneStop）。
            FrameImage.Source = null;
            HwImage.Source = null;
            _bitmap = null;
            _d3dImage = null;
            _hwSurface = IntPtr.Zero;
            _hwUnavailableAtMs = 0;
            _onClosed();

            // 宿主收尾完成后再做真正的深度回收（强制 GC + LOH 压缩），而不是只修剪工作集。
            // 如果另一路投屏或图片预览仍可见，先跳过，避免在用户操作中卡一下；
            // 这个委托不捕获投屏窗口自身，窗口对象可正常被回收。
            MemoryTrim.ScheduleDeepRelease(
                () => !MemoryTrim.HasVisibleWindow<CastWindow>()
                      && !MemoryTrim.HasVisibleWindow<PreviewWindow>(),
                delayMs: 1000);
        };

        // 视频区就是 RootGrid：黑边由 Image 的 Uniform 产生，坐标换算在 TryMapToVideo。
        RootGrid.MouseLeftButtonDown += OnVideoMouseLeftButtonDown;
        RootGrid.MouseMove += OnVideoMouseMove;
        RootGrid.MouseLeftButtonUp += OnVideoMouseLeftButtonUp;
        RootGrid.MouseRightButtonDown += OnVideoMouseRightButtonDown;
        RootGrid.MouseWheel += OnVideoMouseWheel;
        RootGrid.LostMouseCapture += OnVideoLostMouseCapture;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };
    }

    public void SetFrame(byte[] bgra, int width, int height)
    {
        if (width <= 1 || height <= 1)
        {
            return;
        }

        var stride = (long)width * 4;
        var requiredBytes = stride * height;
        if (stride > int.MaxValue || requiredBytes > int.MaxValue || bgra.Length < requiredBytes)
        {
            return;
        }

        SetVideoSize(width, height);

        // 软解帧恢复（硬解运行中失效后的自动回退）：收起 D3DImage，回到 WriteableBitmap。
        if (_d3dImage is not null || HwImage.Visibility != Visibility.Collapsed)
        {
            HwImage.Visibility = Visibility.Collapsed;
            HwImage.Source = null;
            _d3dImage = null;
            _hwSurface = IntPtr.Zero;
        }

        if (FrameImage.Visibility != Visibility.Visible)
        {
            FrameImage.Visibility = Visibility.Visible;
        }

        if (_bitmap is null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
        {
            _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            FrameImage.Source = _bitmap;
        }

        _bitmap.WritePixels(new Int32Rect(0, 0, width, height), bgra, width * 4, 0);

        // 「正在等待手机画面…」这句在拿到第一帧后就撤掉，之后画面不动也不提示：
        // 手机停在桌面、看视频暂停、看小说不翻页，编码端本来就不会再送帧，
        // 那是正常状态（用户 2026-12-14 明确说过「这个画面不需要提示」）。
        if (HintText.Visibility != Visibility.Collapsed)
        {
            HintText.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// D3D11VA 硬解帧上屏：把解码器给出的 GPU 帧交给视频处理器缩放/转 BGRA 到共享 D3D9Ex
    /// 表面，再通过 <see cref="D3DImage"/> 交给 WPF 合成。任何一步失败都会把渲染器标坏，
    /// 解码器下一帧自动回退到 <see cref="SetFrame"/> 的软解路径。
    /// </summary>
    internal void SetHwFrame(CastHwFrame hwFrame)
    {
        try
        {
            var renderer = hwFrame.Renderer;
            if (!renderer.TryPrepare(hwFrame))
            {
                if (string.IsNullOrEmpty(renderer.BrokenReason))
                {
                    renderer.MarkBroken("准备共享输出表面失败");
                }

                return;
            }

            var surface = renderer.Surface;
            if (surface == IntPtr.Zero)
            {
                renderer.MarkBroken("共享输出表面为空");
                return;
            }

            SetVideoSize(hwFrame.OutWidth, hwFrame.OutHeight);

            var d3d = _d3dImage;
            if (d3d is null)
            {
                d3d = new D3DImage();
                _d3dImage = d3d;
                HwImage.Source = d3d;
            }

            if (!d3d.IsFrontBufferAvailable)
            {
                // 窗口刚显示/切显示器时前台缓冲可能短暂还没就绪，别第一帧就判死；
                // 连续 1.5 秒都不可用（典型是远程桌面/纯软件渲染）才回退软解。
                var now = Environment.TickCount64;
                if (_hwUnavailableAtMs == 0)
                {
                    _hwUnavailableAtMs = now;
                }
                else if (now - _hwUnavailableAtMs > 1500)
                {
                    renderer.MarkBroken("D3DImage 前台缓冲不可用（可能处于远程桌面/软件渲染）");
                }

                return;
            }

            _hwUnavailableAtMs = 0;

            d3d.Lock();
            try
            {
                if (_hwSurface != surface)
                {
                    d3d.SetBackBuffer(D3DResourceType.IDirect3DSurface9, surface);
                    _hwSurface = surface;
                }

                if (!renderer.TryBlt(hwFrame))
                {
                    if (string.IsNullOrEmpty(renderer.BrokenReason))
                    {
                        renderer.MarkBroken("视频处理器 Blt 失败");
                    }

                    return;
                }

                d3d.AddDirtyRect(new Int32Rect(0, 0, hwFrame.OutWidth, hwFrame.OutHeight));
            }
            finally
            {
                d3d.Unlock();
            }

            if (FrameImage.Visibility != Visibility.Collapsed)
            {
                FrameImage.Visibility = Visibility.Collapsed;
            }

            if (HwImage.Visibility != Visibility.Visible)
            {
                HwImage.Visibility = Visibility.Visible;
            }

            if (HintText.Visibility != Visibility.Collapsed)
            {
                HintText.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            hwFrame.Renderer.MarkBroken($"D3DImage 上屏异常：{ex.GetType().Name} {ex.Message}");
            AppHost.Current?.Log.Warn("Cast",
                $"[CAST] 硬解上屏异常，回退软解：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            hwFrame.Dispose();
        }
    }

    /// <summary>
    /// 手机转屏 / 切换分辨率后调用。窗口必须跟着新画面比例重排：
    /// 先按“用户拉过窗口就保留长边”，否则按工作区 90% 重新开。
    /// </summary>
    public void SetVideoSize(int width, int height)
    {
        if (width <= 1 || height <= 1)
        {
            return;
        }

        var changed = width != _videoWidth || height != _videoHeight;
        _videoWidth = width;
        _videoHeight = height;
        if (changed)
        {
            // 新分辨率/新朝向的 padding 由解码器重新量；旧值先清掉，避免拿旧厚度算触控。
            _touchPadTop = 0;
            _touchPadBottom = 0;
        }

        if (!changed || !IsLoaded)
        {
            return;
        }

        if (WindowState == WindowState.Maximized)
        {
            // 最大化窗口下 Width/Height 会被系统忽略，先还原再按新比例排。
            WindowState = WindowState.Normal;
        }

        if (_userResized)
        {
            RelockAfterRotation();
        }
        else
        {
            FitToWorkArea(width, height);
        }
    }

    /// <summary>
    /// 解码器量到的手机横屏上下取景框厚度，用于 UIBC 坐标换算。
    /// 2026-12-14 起解码器会直接把这条黑带裁掉，裁掉之后这里收到的是 (0,0)。
    /// </summary>
    public void SetTouchPadding(int top, int bottom)
    {
        var max = Math.Max(0, _videoHeight / 3);
        _touchPadTop = Math.Clamp(top, 0, max);
        _touchPadBottom = Math.Clamp(bottom, 0, max);

        if (_touchPadTop + _touchPadBottom >= _videoHeight)
        {
            _touchPadTop = 0;
            _touchPadBottom = 0;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        FitToWorkArea(_videoWidth, _videoHeight);
        CaptureClientSize();

        // Topmost 只用来到「抢一次前台」：XAML 里是 True，上屏 + 激活之后立刻清掉。
        // 一直置顶会把别的窗口压在下面，用户连切走都切不了（2026-12-14 反馈）。
        // 延到 ApplicationIdle：等 Show()+Activate() 那一轮消息走完再降，避免刚显示就被盖住。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                Topmost = false;
            }
            catch
            {
                // 窗口正在关闭时忽略
            }
        }), DispatcherPriority.ApplicationIdle);

        // 构造时窗口还没布局，Width/Height 包含非客户区，客户区比例会差 1~2px；
        // 这里按真实客户区再校正一次，避免边框造成一圈细黑边。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            EnsureClientAspect();
            CaptureClientSize();
        }), DispatcherPriority.Loaded);
    }

    private void OnClientSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_loaded || _applyingSize || _videoWidth <= 1 || _videoHeight <= 1)
        {
            return;
        }

        if (WindowState != WindowState.Normal)
        {
            // 最大化/全屏由用户决定，不强行锁比例；退出最大化后下一次尺寸变化会重新锁。
            _userResized = true;
            CaptureClientSize();
            return;
        }

        var width = RootGrid.ActualWidth;
        var height = RootGrid.ActualHeight;
        if (width < 64 || height < 64)
        {
            return;
        }

        var dw = Math.Abs(width - _lastClientWidth);
        var dh = Math.Abs(height - _lastClientHeight);
        if (dw > 1 || dh > 1)
        {
            _userResized = true;
        }

        var aspect = (double)_videoWidth / _videoHeight;
        var expectedWidth = height * aspect;
        if (Math.Abs(expectedWidth - width) > 1.5)
        {
            // 谁变化大就以谁为准：拖宽就改高，拖高就改宽。这样画面始终铺满，
            // 不会出现“窗口是 16:9、画面是 9:16”的一整圈黑边。
            _applyingSize = true;
            try
            {
                if (dw >= dh)
                {
                    Height = Math.Max(240, width / aspect);
                }
                else
                {
                    Width = Math.Max(320, height * aspect);
                }
            }
            catch
            {
                // 窗口正在关闭时不再改尺寸
            }
            finally
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _applyingSize = false;
                    CaptureClientSize();
                }), DispatcherPriority.Loaded);
            }
        }
        else
        {
            CaptureClientSize();
        }
    }

    /// <summary>本窗口所在显示器的工作区（DIP）。投屏窗可拖到副屏，不能只按主屏算。</summary>
    private Rect MonitorWorkArea =>
        Interop.MonitorDpi.WorkAreaDip(
            Interop.MonitorDpi.FromWindow(new System.Windows.Interop.WindowInteropHelper(this).Handle));

    private void FitToWorkArea(int videoWidth, int videoHeight)
    {
        if (videoWidth <= 1 || videoHeight <= 1)
        {
            return;
        }

        var area = Interop.MonitorDpi.WorkAreaDip(Interop.MonitorDpi.FromWindow(new System.Windows.Interop.WindowInteropHelper(this).Handle));
        var maxW = Math.Max(320, area.Width * 0.9);
        var maxH = Math.Max(240, area.Height * 0.9);
        var scale = Math.Min(1.0, Math.Min(maxW / videoWidth, maxH / videoHeight));
        ApplyWindowSize(videoWidth * scale, videoHeight * scale);    }

    /// <summary>转屏时保留原窗口长边，短边按新比例推出来。</summary>
    private void RelockAfterRotation()
    {
        var area = MonitorWorkArea;
        var maxW = Math.Max(320, area.Width * 0.9);
        var maxH = Math.Max(240, area.Height * 0.9);
        var currentW = RootGrid.ActualWidth > 1 ? RootGrid.ActualWidth : Width;
        var currentH = RootGrid.ActualHeight > 1 ? RootGrid.ActualHeight : Height;
        var longSide = Math.Max(currentW, currentH);
        if (longSide < 64)
        {
            longSide = Math.Min(maxW, maxH);
        }

        var aspect = (double)_videoWidth / _videoHeight;
        var width = aspect >= 1 ? longSide : longSide * aspect;
        var height = aspect >= 1 ? longSide / aspect : longSide;
        var scale = Math.Min(1.0, Math.Min(maxW / width, maxH / height));
        ApplyWindowSize(width * scale, height * scale);
    }

    private void ApplyWindowSize(double width, double height)
    {
        width = Math.Max(320, width);
        height = Math.Max(240, height);
        var area = MonitorWorkArea;

        // 窗口尺寸/位置对齐整设备像素：125% 下视频画面落在半像素上会被 DWM 再拉伸一次，
        // 本来就重的缩放雪上加霜（投屏的字幕/文字全糊）
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        width = Interop.MonitorDpi.SnapToPixel(width, dpi);
        height = Interop.MonitorDpi.SnapToPixel(height, dpi);

        _applyingSize = true;
        try
        {
            Width = width;
            Height = height;
            Left = Interop.MonitorDpi.SnapToPixel(area.Left + (area.Width - width) / 2, dpi);
            Top = Interop.MonitorDpi.SnapToPixel(area.Top + (area.Height - height) / 2, dpi);
        }
        finally
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _applyingSize = false;
                EnsureClientAspect();
                CaptureClientSize();
            }), DispatcherPriority.Loaded);
        }
    }

    private void EnsureClientAspect()
    {
        if (!_loaded || _applyingSize || _videoWidth <= 1 || _videoHeight <= 1)
        {
            return;
        }

        var width = RootGrid.ActualWidth;
        var height = RootGrid.ActualHeight;
        if (width < 64 || height < 64)
        {
            return;
        }

        var aspect = (double)_videoWidth / _videoHeight;
        var expectedWidth = height * aspect;
        if (Math.Abs(expectedWidth - width) <= 1.5)
        {
            return;
        }

        _applyingSize = true;
        try
        {
            Width = Math.Max(320, Width + (expectedWidth - width));
        }
        catch
        {
            // 窗口正在关闭时不改尺寸
        }
        finally
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _applyingSize = false;
                CaptureClientSize();
            }), DispatcherPriority.Loaded);
        }
    }

    private void CaptureClientSize()
    {
        if (!_loaded)
        {
            return;
        }

        _lastClientWidth = RootGrid.ActualWidth;
        _lastClientHeight = RootGrid.ActualHeight;
    }

    // ── UIBC：鼠标 -> 手机 ───────────────────────────────────────────────────

    private void OnVideoMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!TryMapToVideo(e.GetPosition(RootGrid), out var x, out var y))
        {
            return;     // 点在 Uniform 黑边上：不当作触摸
        }

        _touchDown = true;
        _lastTouchX = x;
        _lastTouchY = y;
        _lastTouchSendTicks = 0;

        // 捕获鼠标：滑出窗口后仍能收到 Move / Up，否则手机端会一直停在“按着”。
        RootGrid.CaptureMouse();

        SendTouch(UibcProtocol.ActionDown, x, y);
        e.Handled = true;
    }

    private void OnVideoMouseMove(object sender, MouseEventArgs e)
    {
        if (!_touchDown)
        {
            return;
        }

        if (!TryMapToVideo(e.GetPosition(RootGrid), out var x, out var y))
        {
            return;     // 拖到黑边上：保持最后一次有效坐标，抬起时补 Up
        }

        // 鼠标能到 1000Hz，手机注入端扛不住；20ms 一帧（≈50Hz）足够跟手。
        var now = Environment.TickCount64;
        if (now - _lastTouchSendTicks < TouchMoveIntervalMs)
        {
            return;
        }

        if (Math.Abs(x - _lastTouchX) < 1 && Math.Abs(y - _lastTouchY) < 1)
        {
            return;
        }

        _lastTouchX = x;
        _lastTouchY = y;
        SendTouch(UibcProtocol.ActionMove, x, y);
        e.Handled = true;
    }

    private void OnVideoMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_touchDown)
        {
            return;
        }

        _touchDown = false;

        if (!TryMapToVideo(e.GetPosition(RootGrid), out var x, out var y))
        {
            x = _lastTouchX;
            y = _lastTouchY;
        }

        SendTouch(UibcProtocol.ActionUp, x, y);
        if (RootGrid.IsMouseCaptured)
        {
            RootGrid.ReleaseMouseCapture();
        }

        e.Handled = true;
    }

    /// <summary>捕获被系统抢走（Alt+Tab、窗口切换）时补一个 Up，避免手机端一直按着。</summary>
    private void OnVideoLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_touchDown)
        {
            return;
        }

        _touchDown = false;
        SendTouch(UibcProtocol.ActionUp, _lastTouchX, _lastTouchY);
    }

    /// <summary>右键 = 手机返回键（和 WinUI 版一致，落在画面黑边上也算）。</summary>
    private void OnVideoMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        SendUibc(UibcProtocol.BuildKey(UibcProtocol.ActionDown, VirtualKeyBack), "返回键按下");
        SendUibc(UibcProtocol.BuildKey(UibcProtocol.ActionUp, VirtualKeyBack), "返回键抬起");
        e.Handled = true;
    }

    private void OnVideoMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || !TryMapToVideo(e.GetPosition(RootGrid), out var x, out var y))
        {
            _wheelAccum = 0;
            return;
        }

        if (_videoWidth <= 0 || _videoHeight <= 0)
        {
            return;
        }

        var (spaceWidth, spaceHeight) = TouchSpace();
        var ix = Math.Clamp(x, 0, Math.Max(0, spaceWidth));
        var iy = Math.Clamp(y, 0, Math.Max(0, spaceHeight));

        _wheelAccum += e.Delta;

        // Windows 一格 = 120；未满一格先攒着，满一格才发，滚轮不会碎成一堆小事件。
        var steps = _wheelAccum / 120;
        if (steps == 0)
        {
            e.Handled = true;
            return;
        }

        _wheelAccum -= steps * 120;
        var scroll = steps * 120;

        SendUibc(
            UibcProtocol.BuildScroll(ix, iy, spaceWidth, spaceHeight, vScroll: scroll),
            $"滚轮 {scroll}");
        e.Handled = true;
    }

    private void SendTouch(int action, int x, int y)
    {
        if (_videoWidth <= 1 || _videoHeight <= 1)
        {
            return;
        }

        _lastTouchSendTicks = Environment.TickCount64;
        var (spaceWidth, spaceHeight) = TouchSpace();
        SendUibc(
            UibcProtocol.BuildTouch(action, x, y, spaceWidth, spaceHeight),
            action switch
            {
                UibcProtocol.ActionDown => "按下",
                UibcProtocol.ActionUp => "抬起",
                _ => "移动",
            });
    }

    private void SendUibc(byte[] frame, string what)
    {
        try
        {
            var host = AppHost.Current;
            if (host is null)
            {
                return;
            }

            if (host.Odmf.SendUibc(frame))
            {
                _uibcSent++;
                if (_uibcSent <= 12 || _uibcSent % 50 == 0)
                {
                    host.Log.Info("Cast", $"[UIBC] #{_uibcSent} {what}（{frame.Length}B）");
                }

                return;
            }

            _uibcFailures++;
            if (_uibcFailures <= 3)
            {
                host.Log.Warn("Cast", $"UIBC {what} 发送失败（第 {_uibcFailures} 次）—— DataChannel 还没开");
            }
        }
        catch (Exception ex)
        {
            AppHost.Current?.Log.Warn("Cast", $"UIBC {what} 发送异常：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// 窗口坐标 -> 视频像素坐标。Image 是 Uniform，窗口比例和视频比例不一致时四周有黑边；
    /// 必须按等比缩放反算，否则点在黑边上会变成屏幕外坐标，手机端会把它钳到边缘。
    /// </summary>
    private bool TryMapToVideo(Point position, out int x, out int y)
    {
        x = 0;
        y = 0;

        if (_videoWidth <= 1 || _videoHeight <= 1)
        {
            return false;
        }

        var clientWidth = RootGrid.ActualWidth;
        var clientHeight = RootGrid.ActualHeight;
        if (clientWidth <= 0 || clientHeight <= 0)
        {
            return false;
        }

        var scale = Math.Min(clientWidth / _videoWidth, clientHeight / _videoHeight);
        if (scale <= 0)
        {
            return false;
        }

        var displayWidth = _videoWidth * scale;
        var displayHeight = _videoHeight * scale;
        var offsetX = (clientWidth - displayWidth) / 2;
        var offsetY = (clientHeight - displayHeight) / 2;

        var vx = (position.X - offsetX) / scale;
        var vy = (position.Y - offsetY) / scale;

        if (vx < 0 || vy < 0 || vx > _videoWidth || vy > _videoHeight)
        {
            return false;
        }

        // 手机横屏时上下两条取景框 padding 不属于可触摸区域；扣掉它才是手机屏坐标。
        var contentHeight = (double)_videoHeight - _touchPadTop - _touchPadBottom;
        if (contentHeight < 1)
        {
            contentHeight = _videoHeight;
        }
        else if (vy < _touchPadTop || vy > (double)_videoHeight - _touchPadBottom)
        {
            return false;
        }

        x = Math.Clamp((int)Math.Round(vx), 0, _videoWidth);
        y = Math.Clamp((int)Math.Round(vy - _touchPadTop), 0, (int)contentHeight);
        return true;
    }

    /// <summary>UIBC 坐标系：画面宽度 × 去掉手机横屏上下 padding 之后的内容高度。</summary>
    private (int Width, int Height) TouchSpace()
    {
        var width = _videoWidth;
        var height = _videoHeight - _touchPadTop - _touchPadBottom;
        if (height <= 1)
        {
            height = _videoHeight;
        }

        return (width, height);
    }
}
