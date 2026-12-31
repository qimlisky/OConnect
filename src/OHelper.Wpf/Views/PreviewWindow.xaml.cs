using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OHelper.Core.Media;
using OHelper.Wpf.Earbuds;
using OHelper.Wpf.Hosting;

namespace OHelper.Wpf.Views;

/// <summary>一张可预览的图：远程内存字节或本地路径二选一，附带「下载到本地」回调与序号。</summary>
public sealed class PreviewSource
{
    public string Name { get; init; } = string.Empty;

    public byte[]? Bytes { get; set; }

    public string? Path { get; init; }

    public long Size { get; init; }

    public Action? Save { get; init; }

    /// <summary>在当前目录可预览图片序列里的位置（0 起）与总数，用于「x / y」和左右切换。</summary>
    public int Index { get; init; }

    public int Count { get; init; } = 1;
}

/// <summary>
/// 图片预览：默认整张适应窗口（不裁剪），滚轮定点缩放、拖动平移、双击 100%/适应、
/// R 旋转、左右键/两侧按钮切换上一张下一张（看图软件惯例）。
/// 远程 ≤20MB 的图片走内存不落盘；关闭窗口时断开引用并回收。
///
/// <para>不裁剪的结构保证：Image 的**布局尺寸** = 像素 × 适应倍率（适应时子元素恒≤视口，
/// 居中天然成立），缩放/旋转/平移全走 RenderTransform。不再让超大布局子元素靠负偏移居中——
/// 那条路一旦对齐行为有出入就是「显示不全/被裁」。</para>
/// </summary>
public partial class PreviewWindow : Window
{
    /// <summary>
    /// 解码像素上限：16MP（Bgra32 约 64MB 封顶）。手机 12MP / 4K 不受影响；
    /// 更高像素照片在解码期按比例缩小，避免一张图吃上百 MB。WIC 在解码期限幅（不全量解再缩）；
    /// HEIC 的 libheif 只能全量解，解完在后台直接降采样成小缓冲再交给 WPF。
    /// </summary>
    private const long MaxDecodePixels = 16_000_000;

    private const double MinScale = 0.02;
    private const double MaxScale = 40;
    private const double ZoomStep = 1.25;

    private PreviewSource _source;
    private Func<int, Task<PreviewSource?>>? _neighbor;

    private readonly ScaleTransform _scale = new(1, 1);
    private readonly RotateTransform _rotate = new(0);
    private readonly TranslateTransform _translate = new(0, 0);

    private double _pixelWidth;
    private double _pixelHeight;
    private int _rotation;

    /// <summary>相对「适应窗口」的倍率：1 = 适应；绝对缩放 = fitScale × _zoom。</summary>
    private double _zoom = 1;

    private bool _panning;
    private Point _panStart;
    private double _panOriginX;
    private double _panOriginY;
    private bool _navBusy;
    private int _loadGeneration;

    private PreviewWindow(PreviewSource source, Func<int, Task<PreviewSource?>>? neighbor)
    {
        InitializeComponent();
        _source = source;
        _neighbor = neighbor;

        var group = new TransformGroup();
        group.Children.Add(_scale);
        group.Children.Add(_rotate);
        group.Children.Add(_translate);
        PreviewImage.RenderTransform = group;

        ApplySourceChrome();
        Loaded += (_, _) => _ = LoadAsync();
        ContentRendered += (_, _) => ApplyTransform();
        Closed += (_, _) =>
        {
            // 关窗强制释放：位图、下载字节、回调全断引用，媒体管线停掉清空，
            // 再做深度 GC + LOH 压缩（不能只修剪工作集把还活着的页面压到页面文件）。
            _loadGeneration++;
            if (_source is not null)
            {
                _source.Bytes = null;
            }

            PreviewImage.Source = null;
            PreviewImage.RenderTransform = null;
            _source = null!;
            _neighbor = null;
            Player.Stop();
            Player.Source = null;
            Player.Close();

            // 如果用户马上又开了另一张预览或正在投屏，先不深度 GC，避免打断正在进行的操作；
            // 这个委托不捕获窗口自身，等那个窗口关闭时自己会再次安排。
            RequestDeepReleaseIfIdle();
        };
    }

    /// <summary>没有其它预览/投屏在占用时，安排一次真正的深度内存回收。</summary>
    private static void RequestDeepReleaseIfIdle()
        => MemoryTrim.ScheduleDeepRelease(
            () => !MemoryTrim.HasVisibleWindow<PreviewWindow>()
                  && !MemoryTrim.HasVisibleWindow<CastWindow>(),
            delayMs: 1000);

    /// <summary>本地文件预览（下载完成后打开等场景），无左右切换。</summary>
    public static void Show(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        if (!MediaContentGuard.ValidateLocalMedia(path, out _, out _))
        {
            ConfirmWindow.Info("预览", "预览失败，请下载查看");
            return;
        }

        Show(new PreviewSource
        {
            Name = Path.GetFileName(path),
            Path = path,
            Size = new FileInfo(path).Length,
        });
    }

    /// <summary>内存/本地统一入口；neighbor(offset) 取上一张(-1)/下一张(+1)，null 表示到头。</summary>
    public static void Show(PreviewSource source, Func<int, Task<PreviewSource?>>? neighbor = null)
    {
        var window = new PreviewWindow(source, neighbor)
        {
            Owner = Application.Current.MainWindow,
            Title = source.Name,
        };
        window.Show();
    }

    /// <summary>换图时刷新标题/按钮/序号这些与位图无关的外围。</summary>
    private void ApplySourceChrome()
    {
        var s = _source;
        NameText.Text = s.Name;
        Title = s.Name;
        var remote = s.Path is null;
        LocalButtons.Visibility = remote ? Visibility.Collapsed : Visibility.Visible;
        SaveButton.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.IsEnabled = remote && s.Save is not null;
        NavText.Text = s.Count > 1 ? $"{s.Index + 1} / {s.Count}" : string.Empty;
        NavLeft.Visibility = s.Count > 1 && s.Index > 0 ? Visibility.Visible : Visibility.Collapsed;
        NavRight.Visibility = s.Count > 1 && s.Index < s.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadAsync()
    {
        var generation = ++_loadGeneration;
        var source = _source;
        var ext = Path.GetExtension(source.Name).ToLowerInvariant();
        InfoText.Text = "正在加载预览…";
        try
        {
            // 先验证内容与扩展名一致且不是伪装的可执行文件；本地文件还限制 ≤20MB。
            if (source.Path is not null)
            {
                if (!MediaContentGuard.ValidateLocalMedia(source.Path, out _, out _))
                {
                    InfoText.Text = "预览失败，请下载查看";
                    return;
                }
            }
            else if (source.Bytes is not null)
            {
                if (source.Bytes.LongLength > MediaContentGuard.MaxOpenBytes
                    || !MediaContentGuard.TryValidateBytes(source.Bytes, source.Name, out _, out _))
                {
                    source.Bytes = null;
                    InfoText.Text = "预览失败，请下载查看";
                    return;
                }
            }

            // HEIC / HEIF / AVIF 走 Core 自带 libheif：WIC 解不了这类格式。
            if (HeifDecoder.Handles(ext))
            {
                await LoadHeifAsync(source, generation);
                return;
            }

            if (ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".tif" or ".tiff")
            {
                var sourcePath = source.Path;
                var sourceBytes = source.Bytes;
                var (bitmap, capped, _) = await Task.Run(() =>
                {
                    try
                    {
                        using Stream stream = sourcePath is not null
                            ? File.OpenRead(sourcePath)
                            : new MemoryStream(sourceBytes!, writable: false);
                        var bmp = DecodeWic(stream, out var wasCapped);
                        return (bmp, wasCapped, (string?)null);
                    }
                    catch (Exception ex)
                    {
                        return (null, false, ex.Message);
                    }
                });

                // 解码完成后原始压缩字节立刻断引用，不等关窗；失败/已取消也释放。
                source.Bytes = null;
                sourceBytes = null;

                if (generation != _loadGeneration)
                {
                    // 解码期间用户已关窗：这次分配在深度回收之后才结束，补安排一次。
                    RequestDeepReleaseIfIdle();
                    return;
                }

                if (bitmap is null)
                {
                    InfoText.Text = "预览失败，请下载查看";
                    return;
                }

                PresentBitmap(bitmap, source.Size, capped, format: null);
                return;
            }

            if (source.Path is not null && MediaContentGuard.IsVideoExtension(source.Name))
            {
                PreviewImage.Source = null;
                PreviewImage.Visibility = Visibility.Collapsed;
                Player.Visibility = Visibility.Visible;
                Player.Source = new Uri(source.Path);
                Player.Play();
                InfoText.Text = "视频预览（WPF MediaElement）";
                return;
            }

            InfoText.Text = "这个类型不能内嵌预览，请下载查看。";
        }
        catch (Exception ex)
        {
            if (generation == _loadGeneration)
            {
                InfoText.Text = "预览失败，请下载查看";
                AppHost.Current?.Log.Exception("Preview", ex, "预览加载失败");
            }
            else
            {
                RequestDeepReleaseIfIdle();
            }
        }
    }

    /// <summary>
    /// WIC 解码：先读帧元数据拿宽高（不解像素），超 <see cref="MaxDecodePixels"/> 用
    /// DecodePixelWidth/Height 在解码期限幅（只设长边保比例），大图不全量进内存。
    /// </summary>
    private static BitmapSource DecodeWic(Stream stream, out bool capped)
    {
        stream.Position = 0;
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        int w = frame.PixelWidth;
        int h = frame.PixelHeight;

        capped = (long)w * h > MaxDecodePixels;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        stream.Position = 0;
        bitmap.StreamSource = stream;
        if (capped)
        {
            var k = Math.Sqrt(MaxDecodePixels / ((double)w * h));
            if (w >= h)
            {
                bitmap.DecodePixelWidth = Math.Max(1, (int)(w * k));
            }
            else
            {
                bitmap.DecodePixelHeight = Math.Max(1, (int)(h * k));
            }
        }

        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>HEIC：整文件字节 → libheif RGB24 →（超限时后台降采样）→ BitmapSource。</summary>
    private async Task LoadHeifAsync(PreviewSource source, int generation)
    {
        if (!HeifDecoder.IsAvailable)
        {
            source.Bytes = null;
            InfoText.Text = "预览失败，请下载查看";
            return;
        }

        InfoText.Text = "正在解码 HEIC…";
        var heifPath = source.Path;
        var heifBytes = source.Bytes;
        var (decoded, capped, _) = await Task.Run(() =>
        {
            var data = heifBytes ?? File.ReadAllBytes(heifPath!);
            var image = HeifDecoder.Decode(data, out var message);
            if (image is null)
            {
                return (image, false, message);
            }

            var isCapped = (long)image.Width * image.Height > MaxDecodePixels;
            if (isCapped)
            {
                var k = Math.Sqrt(MaxDecodePixels / ((double)image.Width * image.Height));
                var tw = Math.Max(1, (int)(image.Width * k));
                var th = Math.Max(1, (int)(image.Height * k));
                image = DownscaleRgb24(image, tw, th);
            }

            return (image, isCapped, message);
        });

        // 解码/降采样后原始压缩字节和全尺寸 RGB 都不再需要，立即断开引用；
        // 全尺寸位图也不创建，避免「全尺寸 BitmapSource + TransformedBitmap」双份峰值。
        source.Bytes = null;
        heifBytes = null;

        if (generation != _loadGeneration)
        {
            // 解码期间用户已关窗：这次分配在深度回收之后才结束，补安排一次。
            RequestDeepReleaseIfIdle();
            return;
        }

        if (decoded is not { } picture)
        {
            InfoText.Text = "预览失败，请下载查看";
            return;
        }

        BitmapSource bitmap = BitmapSource.Create(
            picture.Width, picture.Height, 96, 96, PixelFormats.Rgb24, null, picture.Rgb, picture.Stride);
        bitmap.Freeze();

        PresentBitmap(bitmap, source.Size, capped, $"HEIC 解码（libheif {HeifDecoder.Version}）");
    }

    /// <summary>
    /// 把 libheif 解出的 RGB24 双线性降采样到目标尺寸；只给超过 MaxDecodePixels 的 HEIC/AVIF 用，
    /// 避免先把全尺寸位图塞进 WPF 再生成一份缩放图。全程在后台线程执行。
    /// </summary>
    private static DecodedImage DownscaleRgb24(DecodedImage src, int targetWidth, int targetHeight)
    {
        var srcW = src.Width;
        var srcH = src.Height;
        var srcStride = src.Stride;
        var srcRgb = src.Rgb;
        var dstStride = targetWidth * 3;
        var dst = new byte[dstStride * targetHeight];

        var x0 = new int[targetWidth];
        var x1 = new int[targetWidth];
        var xf = new float[targetWidth];
        for (var x = 0; x < targetWidth; x++)
        {
            var sx = ((x + 0.5) * srcW / targetWidth) - 0.5;
            if (sx <= 0)
            {
                x0[x] = 0;
                x1[x] = 0;
                xf[x] = 0;
            }
            else if (sx >= srcW - 1)
            {
                x0[x] = srcW - 1;
                x1[x] = srcW - 1;
                xf[x] = 0;
            }
            else
            {
                x0[x] = (int)sx;
                x1[x] = x0[x] + 1;
                xf[x] = (float)(sx - x0[x]);
            }
        }

        for (var y = 0; y < targetHeight; y++)
        {
            var sy = ((y + 0.5) * srcH / targetHeight) - 0.5;
            int y0;
            int y1;
            float fy;
            if (sy <= 0)
            {
                y0 = 0;
                y1 = 0;
                fy = 0;
            }
            else if (sy >= srcH - 1)
            {
                y0 = srcH - 1;
                y1 = srcH - 1;
                fy = 0;
            }
            else
            {
                y0 = (int)sy;
                y1 = y0 + 1;
                fy = (float)(sy - y0);
            }

            var row0 = y0 * srcStride;
            var row1 = y1 * srcStride;
            var dstRow = y * dstStride;
            for (var x = 0; x < targetWidth; x++)
            {
                var left = x0[x] * 3;
                var right = x1[x] * 3;
                var fx = xf[x];
                var i00 = row0 + left;
                var i01 = row0 + right;
                var i10 = row1 + left;
                var i11 = row1 + right;
                var d = dstRow + x * 3;
                for (var c = 0; c < 3; c++)
                {
                    var top = srcRgb[i00 + c] * (1 - fx) + srcRgb[i01 + c] * fx;
                    var bottom = srcRgb[i10 + c] * (1 - fx) + srcRgb[i11 + c] * fx;
                    dst[d + c] = (byte)Math.Clamp((int)(top * (1 - fy) + bottom * fy + 0.5f), 0, 255);
                }
            }
        }

        return new DecodedImage(targetWidth, targetHeight, dstStride, dst);
    }

    /// <summary>位图上屏：布局尺寸 = 像素 × 适应倍率，重置为适应窗口，拼信息条。</summary>
    private void PresentBitmap(BitmapSource bitmap, long fileSize, bool capped, string? format)
    {
        _pixelWidth = bitmap.PixelWidth;
        _pixelHeight = bitmap.PixelHeight;
        _rotation = 0;
        _rotate.Angle = 0;
        PreviewImage.Source = bitmap;
        PreviewImage.Visibility = Visibility.Visible;

        var size = fileSize / 1024.0;
        var sizeText = size >= 1024 ? (size / 1024).ToString("F1") + " MB" : size.ToString("F0") + " KB";
        InfoText.Text = $"{_pixelWidth:0} × {_pixelHeight:0} · {sizeText}"
                        + (format is null ? string.Empty : " · " + format)
                        + (_source.Path is null ? " · 内存预览（未落盘）" : string.Empty)
                        + (capped ? " · 超大图已限幅解码" : string.Empty)
                        + " · 滚轮缩放 · 拖动平移 · 双击 100%/适应 · ←→ 换图";

        _zoom = 1;
        _translate.X = 0;
        _translate.Y = 0;
        ApplyTransform();
    }

    private void OnPlayerFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        InfoText.Text = "预览失败，请下载查看";
    }

    // ── 视口变换 ──────────────────────────────────────────────────────────

    private double EffectiveWidth => _rotation % 180 == 0 ? _pixelWidth : _pixelHeight;

    private double EffectiveHeight => _rotation % 180 == 0 ? _pixelHeight : _pixelWidth;

    /// <summary>适应窗口的绝对缩放：大图缩小、小图放大，永远整张可见。</summary>
    private double FitScale()
    {
        var vw = Stage.ActualWidth;
        var vh = Stage.ActualHeight;
        if (vw < 1 || vh < 1 || EffectiveWidth < 1 || EffectiveHeight < 1)
        {
            return 1;
        }

        return Math.Min(vw / EffectiveWidth, vh / EffectiveHeight);
    }

    private double CurrentScale => FitScale() * _zoom;

    /// <summary>
    /// 布局尺寸跟着适应倍率走：适应时布局盒恒≤视口（居中天然成立、结构上不可能裁），
    /// 放大靠 RenderTransform 超出视口才是「zoom 该裁的部分」。旋转只换有效宽高算适应。
    /// </summary>
    private void ApplyLayoutSize()
    {
        var fit = FitScale();
        PreviewImage.Width = Math.Max(1, _pixelWidth * fit);
        PreviewImage.Height = Math.Max(1, _pixelHeight * fit);
        _scale.CenterX = PreviewImage.Width / 2;
        _scale.CenterY = PreviewImage.Height / 2;
        _rotate.CenterX = PreviewImage.Width / 2;
        _rotate.CenterY = PreviewImage.Height / 2;
    }

    /// <summary>平移夹取：比视口大最多拖到边对边；比视口小锁回居中，图不会丢出窗外。</summary>
    private void ClampPan()
    {
        var s = CurrentScale;
        var maxX = Math.Max(0, (EffectiveWidth * s - Stage.ActualWidth) / 2);
        var maxY = Math.Max(0, (EffectiveHeight * s - Stage.ActualHeight) / 2);
        _translate.X = Math.Clamp(_translate.X, -maxX, maxX);
        _translate.Y = Math.Clamp(_translate.Y, -maxY, maxY);
    }

    private void ApplyTransform()
    {
        if (_pixelWidth < 1)
        {
            return;
        }

        ApplyLayoutSize();
        _scale.ScaleX = _zoom;
        _scale.ScaleY = _zoom;
        ClampPan();
        ZoomText.Text = $"{CurrentScale * 100:0}%";

        var s = CurrentScale;
        var canPan = EffectiveWidth * s > Stage.ActualWidth + 0.5
                     || EffectiveHeight * s > Stage.ActualHeight + 0.5;
        Stage.Cursor = canPan ? Cursors.SizeAll : null;
    }

    /// <summary>
    /// 定点缩放：anchor 为视口坐标，缩放 k 倍时光标下内容点不动：
    /// pan' = (1−k)·(anchor−视口中心) + k·pan。旋转绕中心与均匀缩放可交换，任意角度成立。
    /// </summary>
    private void ZoomAt(double factor, Point anchor)
    {
        if (_pixelWidth < 1 || Stage.ActualWidth < 1)
        {
            return;
        }

        var oldS = CurrentScale;
        var newS = Math.Clamp(oldS * factor, MinScale, MaxScale);
        if (Math.Abs(newS - oldS) < 1e-9)
        {
            return;
        }

        var k = newS / oldS;
        var cx = Stage.ActualWidth / 2;
        var cy = Stage.ActualHeight / 2;
        _translate.X = (1 - k) * (anchor.X - cx) + k * _translate.X;
        _translate.Y = (1 - k) * (anchor.Y - cy) + k * _translate.Y;
        _zoom = newS / FitScale();
        ApplyTransform();
    }

    private void ZoomAtCenter(double factor)
        => ZoomAt(factor, new Point(Stage.ActualWidth / 2, Stage.ActualHeight / 2));

    private void Fit()
    {
        _zoom = 1;
        _translate.X = 0;
        _translate.Y = 0;
        ApplyTransform();
    }

    private void ActualSize()
    {
        var fit = FitScale();
        if (_pixelWidth < 1 || fit < 1e-9)
        {
            return;
        }

        _zoom = 1 / fit;
        _translate.X = 0;
        _translate.Y = 0;
        ApplyTransform();
    }

    private void Rotate(int delta)
    {
        if (_pixelWidth < 1)
        {
            return;
        }

        var oldFit = FitScale();
        _rotation = ((_rotation + delta) % 360 + 360) % 360;
        _rotate.Angle = _rotation;
        var newFit = FitScale();
        if (newFit > 1e-9)
        {
            _zoom *= oldFit / newFit;
        }

        ApplyTransform();
    }

    // ── 左右换图 ──────────────────────────────────────────────────────────

    private async Task NavigateAsync(int offset)
    {
        if (_neighbor is null || _navBusy)
        {
            return;
        }

        _navBusy = true;
        try
        {
            var next = await _neighbor(offset);
            if (next is null || !IsLoaded)
            {
                return;
            }

            // 旧位图/视频先断引用再换源：切换不留上一张的内存。
            PreviewImage.Source = null;
            Player.Stop();
            Player.Source = null;
            Player.Visibility = Visibility.Collapsed;
            if (_source is not null)
            {
                _source.Bytes = null;
            }

            _source = next;
            ApplySourceChrome();
            _ = LoadAsync();
        }
        finally
        {
            _navBusy = false;
        }
    }

    private async void OnNavLeft(object sender, RoutedEventArgs e) => await NavigateAsync(-1);

    private async void OnNavRight(object sender, RoutedEventArgs e) => await NavigateAsync(1);

    // ── 输入 ──────────────────────────────────────────────────────────────

    private void OnStageWheel(object sender, MouseWheelEventArgs e)
    {
        if (_pixelWidth < 1)
        {
            return;
        }

        e.Handled = true;
        ZoomAt(e.Delta > 0 ? ZoomStep : 1 / ZoomStep, e.GetPosition(Stage));
    }

    private void OnStageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_pixelWidth < 1)
        {
            return;
        }

        // 两侧换图按钮优先：放大态下别把按钮点击抢成平移捕获。
        if (NavLeft.IsMouseOver || NavRight.IsMouseOver)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            e.Handled = true;
            var target = Math.Abs(CurrentScale - 1) < 0.01 ? FitScale() : 1;
            var current = CurrentScale;
            if (current > 1e-9)
            {
                ZoomAt(target / current, e.GetPosition(Stage));
            }

            return;
        }

        var s = CurrentScale;
        var canPan = EffectiveWidth * s > Stage.ActualWidth + 0.5
                     || EffectiveHeight * s > Stage.ActualHeight + 0.5;
        if (canPan)
        {
            _panning = true;
            _panStart = e.GetPosition(Stage);
            _panOriginX = _translate.X;
            _panOriginY = _translate.Y;
            Stage.CaptureMouse();
            e.Handled = true;
        }
    }

    private void OnStageMouseMove(object sender, MouseEventArgs e)
    {
        if (!_panning)
        {
            return;
        }

        var p = e.GetPosition(Stage);
        _translate.X = _panOriginX + (p.X - _panStart.X);
        _translate.Y = _panOriginY + (p.Y - _panStart.Y);
        ClampPan();
    }

    private void OnStageMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_panning)
        {
            _panning = false;
            Stage.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e) => ApplyTransform();

    private async void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.Left:
                e.Handled = true;
                await NavigateAsync(-1);
                return;
            case Key.Right:
                e.Handled = true;
                await NavigateAsync(1);
                return;
        }

        if (_pixelWidth < 1)
        {
            return;
        }

        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        switch (e.Key)
        {
            case Key.OemPlus or Key.Add:
                ZoomAtCenter(ZoomStep);
                e.Handled = true;
                break;
            case Key.OemMinus or Key.Subtract:
                ZoomAtCenter(1 / ZoomStep);
                e.Handled = true;
                break;
            case Key.D0 when ctrl:
                Fit();
                e.Handled = true;
                break;
            case Key.D1 when ctrl:
                ActualSize();
                e.Handled = true;
                break;
            case Key.R:
                Rotate(90);
                e.Handled = true;
                break;
            case Key.Up or Key.Down:
                var step = 80.0;
                _translate.Y += e.Key == Key.Up ? step : -step;
                ClampPan();
                e.Handled = true;
                break;
        }
    }

    private void OnFit(object sender, RoutedEventArgs e) => Fit();

    private void OnActualSize(object sender, RoutedEventArgs e) => ActualSize();

    private void OnZoomIn(object sender, RoutedEventArgs e) => ZoomAtCenter(ZoomStep);

    private void OnZoomOut(object sender, RoutedEventArgs e) => ZoomAtCenter(1 / ZoomStep);

    private void OnRotateRight(object sender, RoutedEventArgs e) => Rotate(90);

    private void OnSaveLocal(object sender, RoutedEventArgs e)
    {
        if (_source.Save is null)
        {
            return;
        }

        SaveButton.IsEnabled = false;
        _source.Save();
    }

    private void OnReveal(object sender, RoutedEventArgs e)
    {
        if (_source.Path is null)
        {
            return;
        }

        try
        {
            Process.Start("explorer.exe", $"/select,\"{_source.Path}\"");
        }
        catch (Exception ex)
        {
            InfoText.Text = "定位失败：" + ex.Message;
        }
    }
}