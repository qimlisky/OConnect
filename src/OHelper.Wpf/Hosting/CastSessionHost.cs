using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using OHelper.Core.Infrastructure;
using OHelper.Core.Net;
using OHelper.Wpf.Views;

namespace OHelper.Wpf.Hosting;

/// <summary>
/// 官方 ODMF 投屏的会话宿主：
/// OdmfServer.VideoAccessUnit（RTP 线程） -> CastFfmpegDecoder（后台解码）
/// -> CastWindow（UI 线程上屏）。
///
/// 这是投屏页/投屏窗口的唯一链路，和 ScrcpyService 完全分开。
/// </summary>
public sealed class CastSessionHost : IDisposable
{
    private readonly OdmfServer _odmf;
    private readonly LogService _log;
    private readonly Dispatcher _dispatcher;
    private readonly object _gate = new();
    private readonly object _audioGate = new();

    /// <summary>
    /// 帧投递只保留“最新一帧”。以前每帧都 BeginInvoke 一份完整 BGRA 拷贝：
    /// 1080p 一帧约 8 MB，UI 一忙（窗口被拖动、被最小化、系统卡顿）队列里就会
    /// 堆几分钟的帧，内存直接涨到 GB 级。现在满帧覆盖，只丢中间帧、不丢最后一帧。
    /// </summary>
    private readonly object _frameGate = new();
    private byte[]? _pendingFrame;
    private byte[]? _spareFrame;      // UI 画完交回的缓冲，下一帧直接复用，避免每帧 8MB 新分配
    private CastHwFrame? _pendingHwFrame;
    private int _pendingWidth;
    private int _pendingHeight;

    private readonly DispatcherTimer _idleTimer;

    /// <summary>性能计量：每 5 秒把「收帧 / 丢帧 / 解码 / 上屏」的实测值打一行日志。</summary>
    private readonly DispatcherTimer _perfTimer;
    private long _drawTicks;
    private long _drawMaxTicks;
    private long _drawCount;
    private long _postTicksTotal;
    private long _postCount;
    private long _lastPostTicks;

    // ── 卡住时催关键帧（对齐 WinUI DriveMediaStall）──
    private const double StallPliAfterMs = 2500;
    private const long StallPliIntervalMs = 2500;
    private const int MaxStallPli = 6;
    private long _stallRtpAt;
    private long _lastStallPliTicks;
    private int _stallPliCount;

    /// <summary>「UI 慢就别转换」最多压这么久（200ms），超过就强制出一帧。</summary>
    private const long StallPublishForceTicks = TimeSpan.TicksPerMillisecond * 200;

    /// <summary>投屏窗是否最小化（UI 线程写、解码线程读）。</summary>
    private volatile bool _minimized;

    /// <summary>本轮投屏开始（第一次建解码器）的时间；一帧都没出来时用它当「多久没画面」的基准。</summary>
    private long _castStartTicks;

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(3);

    private CastFfmpegDecoder? _decoder;
    private CastAudioPlayer? _audio;
    private CastWindow? _window;
    private volatile bool _disposed;
    private bool _closingForSession;
    private volatile bool _windowClosedByUser;
    private bool _audioFailed;
    private int _closedRound = -1;
    private long _lastFrameTicksUtc;
    private int _lastPhoneExitAckCount;
    private int _touchPadTop;
    private int _touchPadBottom;

    public CastSessionHost(OdmfServer odmf, LogService log)
    {
        _odmf = odmf;
        _log = log;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _lastPhoneExitAckCount = odmf.PhoneExitAckCount;

        _odmf.VideoAccessUnit += OnVideoAccessUnit;
        _odmf.AudioPacket += OnAudioPacket;
        _odmf.CastEnded += OnCastEnded;

        // WinUI 的 CastSessionService 靠 1s 空闲定时器识别「手机自己结束了投屏」：
        // 3s 没有新帧且 7236 媒体面已经不在 ⇒ 关窗收尾。WPF 之前只订 CastEnded，
        // 而 CastEnded 只在 PC 主动 RequestStopCastAsync 时抛，手机自己 stop 时窗口会一直挂着。
        _idleTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _idleTimer.Tick += OnIdleTick;
        _idleTimer.Start();

        _perfTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        _perfTimer.Tick += OnPerfTick;
        _perfTimer.Start();
    }

    private void OnVideoAccessUnit(byte[] bytes, bool isKeyFrame, uint rtpTimestamp)
    {
        if (_disposed || bytes.Length == 0)
        {
            return;
        }

        // 用户刚关窗：同一轮投屏的残余帧全部丢掉，别把窗口又拉起来。
        // 手机重新点投屏会开新一轮（CastRoundId 变化），那时才允许再开。
        if (_windowClosedByUser)
        {
            var round = _odmf.CastRoundId;
            if (_closedRound >= 0 && round == _closedRound)
            {
                return;
            }

            _windowClosedByUser = false;
            _closedRound = -1;
        }

        CastFfmpegDecoder decoder;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            decoder = _decoder;
            if (decoder is null)
            {
                decoder = new CastFfmpegDecoder(
                    OnFrame,
                    message => _log.Info("Cast", message),
                    OnTouchPadding,
                    message => _log.Warn("Cast", message),
                    OnHwFrame)
                {
                    // 解码积压到上限时解码器会整段清空并等关键帧，这里给它一个「催手机补 IDR」的出口。
                    RequestKeyFrame = () => _odmf.RequestKeyFrame(),

                    // 上一帧还压在 UI 没画走时，让解码器只解码、别做 YUV→BGRA 转换（每帧 4~6ms 白烧）。
                    // 但最多压 200ms：再久就强制出一帧，否则 _lastFrameTicksUtc 不动，
                    // 空闲定时器会误判「卡住了 / 手机停了」。
                    ShouldPublish = () => ShouldPublishFrame(),
                };

                _decoder = decoder;

                // 「多久没画面了」的兜底基准：一个画面都还没出来时，按这一轮开始的时间算。
                _castStartTicks = DateTime.UtcNow.Ticks;
            }
        }

        try
        {
            decoder.Push(bytes, rtpTimestamp, isKeyFrame);
        }
        catch (Exception ex)
        {
            // 原生解码器初始化/入队失败时不能让 RTP 线程把进程带崩。
            _log.Exception("Cast", ex, "投屏视频包入队失败");
        }
    }

    /// <summary>PC 侧重新发起投屏前清掉「用户刚关窗」的抑制，允许新窗口再打开。</summary>
    public void PrepareForNewCast()
    {
        _windowClosedByUser = false;
        _closedRound = -1;
        Interlocked.Exchange(ref _lastFrameTicksUtc, 0);
        _lastPhoneExitAckCount = _odmf.PhoneExitAckCount;
        _touchPadTop = 0;
        _touchPadBottom = 0;
        StopAudio("准备新一轮投屏");
    }

    /// <summary>
    /// 从界面结束这一轮投屏（投屏页的「结束投屏」按钮）。等价于用户关掉投屏窗口：
    /// 走 <see cref="OnWindowClosed"/> 同一条收尾路径，通知手机 screen_cast_disconnect。
    /// 没有窗口时（手机在采集但还没出画面）直接补一次本地停止请求。
    /// </summary>
    public void EndCastByUser(string reason = "投屏页结束投屏")
    {
        if (_disposed)
        {
            return;
        }

        var window = _window;
        if (window is not null)
        {
            try
            {
                window.Close();
                _log.Info("Cast", reason + "：已关闭投屏窗口");
            }
            catch (Exception ex)
            {
                _log.Debug("Cast", "关闭投屏窗口失败：" + ex.Message);
            }

            return;
        }

        Interlocked.Exchange(ref _lastFrameTicksUtc, 0);
        _odmf.MarkUserStop();
        try
        {
            _ = _odmf.RequestStopCastAsync(reason, notifyPhone: true);
            _log.Info("Cast", reason + "：已向手机发出停止请求");
        }
        catch (Exception ex)
        {
            _log.Debug("Cast", "停止请求发送失败：" + ex.Message);
        }
    }

    /// <summary>手机送来的 Opus 音频包（RTP 线程）。没有投屏窗口时不建输出端——
    /// 关窗后还继续响就是“投屏关了声音还在”。窗口在、第一包到达时建播放器。
    /// </summary>
    private void OnAudioPacket(byte[] opus, uint rtpTimestamp)
    {
        if (_disposed || _windowClosedByUser || _window is null || opus is null || opus.Length == 0)
        {
            return;
        }

        CastAudioPlayer? audio;
        lock (_audioGate)
        {
            if (_disposed || _audioFailed)
            {
                return;
            }

            if (_audio is null)
            {
                try
                {
                    _audio = new CastAudioPlayer(_log);
                }
                catch (Exception ex)
                {
                    _audioFailed = true;
                    _log.Error("Cast", $"[AUDIO] 音频输出建不起来：{ex.GetType().Name} {ex.Message} —— 本次投屏没有声音");
                    return;
                }
            }

            audio = _audio;
        }

        try
        {
            audio.OnOpusPacket(opus, rtpTimestamp);
        }
        catch (Exception ex)
        {
            _log.Warn("Cast", "[AUDIO] 音频包处理失败：" + ex.Message);
        }
    }

    private void StopAudio(string reason)
    {
        CastAudioPlayer? audio;
        lock (_audioGate)
        {
            audio = _audio;
            _audio = null;
            _audioFailed = false;
        }

        if (audio is null)
        {
            return;
        }

        try
        {
            audio.Dispose();
            _log.Info("Cast", $"[AUDIO] 停止音频输出：{reason}");
        }
        catch (Exception ex)
        {
            _log.Warn("Cast", $"[AUDIO] 停止音频输出失败：{ex.Message}");
        }
    }

    /// <summary>解码线程报来的手机横屏上下取景框厚度，只影响 UIBC 坐标，不影响画面裁剪。</summary>
    private void OnTouchPadding(int top, int bottom)
    {
        _touchPadTop = top;
        _touchPadBottom = bottom;

        var window = _window;
        if (window is null)
        {
            return;
        }

        _dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_disposed && ReferenceEquals(_window, window))
            {
                window.SetTouchPadding(top, bottom);
            }
        }));
    }

    /// <summary>解码线程回调：复制一份再排到 UI，避免解码缓冲下一帧时把上屏数据改掉。</summary>
    private void OnFrame(byte[] bgra, int width, int height)
    {
        if (_disposed || _windowClosedByUser)
        {
            return;
        }

        var frameBytes = width * height * 4;
        if (frameBytes <= 0 || bgra.Length < frameBytes)
        {
            return;
        }

        // 心跳照旧记（空闲定时器靠它判断「手机还在送帧」），但最小化时不拷贝不上屏。
        Interlocked.Exchange(ref _lastFrameTicksUtc, DateTime.UtcNow.Ticks);
        if (_minimized)
        {
            return;
        }

        // 解码缓冲尾部的 guard 不带上屏。
        // 复用同一块 BGRA 缓冲：60fps 下一帧 8MB，每秒 480MB 的 LOH 分配光靠回收会把工作集顶起来。
        // 采样和发布放在同一把锁里：UI 线程取帧也在锁内，不会出现「正在上屏的缓冲被下一帧覆盖」。
        var post = false;
        lock (_frameGate)
        {
            if (_disposed)
            {
                return;
            }

            // 还没画走的那帧（马上会被覆盖）或 UI 刚画完交回的缓冲都能复用。
            var reuse = _pendingFrame ?? _spareFrame;
            _spareFrame = null;
            var target = reuse is not null && reuse.Length == frameBytes ? reuse : new byte[frameBytes];

            Buffer.BlockCopy(bgra, 0, target, 0, frameBytes);

            // 软解帧覆盖掉排队中的硬解帧（通常发生在硬解运行中失效、刚回退到软解时）。
            var hadPending = _pendingFrame is not null || _pendingHwFrame is not null;
            if (_pendingHwFrame is not null)
            {
                _pendingHwFrame.Dispose();
                _pendingHwFrame = null;
            }

            // 队列里还没有待画的帧才投递；已经有一帧在排队就直接覆盖它，
            // UI 线程永远只面对“最新一帧”，不会积压。
            post = !hadPending;
            _pendingFrame = target;
            _pendingWidth = width;
            _pendingHeight = height;
        }

        if (post)
        {
            Volatile.Write(ref _lastPostTicks, Stopwatch.GetTimestamp());
            _dispatcher.BeginInvoke(new Action(PumpFrame));
        }
    }

    /// <summary>
    /// 解码线程回调：D3D11VA 硬解帧交给 UI 线程用 D3DImage 上屏。
    /// 和软解一样只保留最新一帧，排队的旧硬解帧直接释放掉纹理引用。
    /// </summary>
    private void OnHwFrame(CastHwFrame hwFrame)
    {
        if (_disposed || _windowClosedByUser)
        {
            hwFrame.Dispose();
            return;
        }

        Interlocked.Exchange(ref _lastFrameTicksUtc, DateTime.UtcNow.Ticks);
        if (_minimized)
        {
            hwFrame.Dispose();
            return;
        }

        var post = false;
        lock (_frameGate)
        {
            if (_disposed || _windowClosedByUser)
            {
                hwFrame.Dispose();
                return;
            }

            var hadPending = _pendingFrame is not null || _pendingHwFrame is not null;
            _pendingFrame = null;
            _pendingHwFrame?.Dispose();
            _pendingHwFrame = hwFrame;
            post = !hadPending;
        }

        if (post)
        {
            Volatile.Write(ref _lastPostTicks, Stopwatch.GetTimestamp());
            _dispatcher.BeginInvoke(new Action(PumpFrame));
        }
    }

    /// <summary>
    /// 解码线程问「这一帧要不要真的转成 BGRA 交上屏」。返回 false = 只解码、不转换。
    ///
    /// <para>判据是「UI 那边还有没有没画走的帧」：有就说明 UI 慢了，这一帧转出来也会被下一帧盖掉，
    /// 白烧 4~6ms，还反过来把解码线程拖慢。但压着不能太久 —— 超过 200ms 强制出一帧，
    /// 保证 <c>_lastFrameTicksUtc</c> 还在往前走（否则空闲定时器会把「UI 慢」误判成「手机停了」）。</para>
    /// </summary>
    private bool ShouldPublishFrame()
    {
        if (_disposed || _windowClosedByUser)
        {
            return false;
        }

        if (Volatile.Read(ref _pendingFrame) is null && Volatile.Read(ref _pendingHwFrame) is null)
        {
            return true;    // UI 已经把上一帧画走了，正常出帧
        }

        var last = Interlocked.Read(ref _lastFrameTicksUtc);
        return last == 0 || (DateTime.UtcNow.Ticks - last) > StallPublishForceTicks;
    }

    /// <summary>UI 线程：取走最新一帧上屏；画完时若又来了新帧，补一次投递。</summary>
    private void PumpFrame()
    {
        var stamp = Stopwatch.GetTimestamp();

        // 投递延迟 = 解码线程 BeginInvoke 到 UI 真正开始画之间的时间。它大说明 UI 线程被别的东西占住了。
        var posted = Volatile.Read(ref _lastPostTicks);
        if (posted > 0)
        {
            Interlocked.Add(ref _postTicksTotal, stamp - posted);
            Interlocked.Increment(ref _postCount);
        }

        byte[]? frame;
        CastHwFrame? hwFrame;
        int width;
        int height;
        lock (_frameGate)
        {
            frame = _pendingFrame;
            _pendingFrame = null;
            hwFrame = _pendingHwFrame;
            _pendingHwFrame = null;
            width = _pendingWidth;
            height = _pendingHeight;
        }

        if ((frame is null && hwFrame is null) || _disposed || _windowClosedByUser)
        {
            hwFrame?.Dispose();
            return;
        }

        try
        {
            if (hwFrame is not null)
            {
                var window = EnsureWindow(hwFrame.OutWidth, hwFrame.OutHeight);
                if (window is null || window.WindowState == WindowState.Minimized || !window.IsLoaded)
                {
                    // 刚 Show() 的窗口 Loaded 事件还没走完时先丢这一帧，等下一次回调再上硬解画面。
                    hwFrame.Dispose();
                }
                else
                {
                    window.SetHwFrame(hwFrame);
                }

                frame = null;
            }
            else if (frame is not null)
            {
                var window = EnsureWindow(width, height);

                // 最小化时看不见，8MB 的 WritePixels 纯白烧：这一帧直接丢掉（缓冲照旧还回池里），
                // 恢复窗口后画最新一帧即可。
                if (window is null || window.WindowState != WindowState.Minimized)
                {
                    window?.SetFrame(frame, width, height);
                }
            }
        }
        catch (Exception ex)
        {
            hwFrame?.Dispose();
            _log.Exception("Cast", ex, hwFrame is null ? "投屏帧上屏失败" : "硬解投屏帧上屏失败");
        }

        // 上屏耗时（WritePixels 的 8MB 拷贝 / D3DImage 提交 + 触发重绘）也要进计量：
        // 它超过 16.6ms 就说明 UI 线程自己就是瓶颈，而不是网络或解码。
        var drawTicks = Stopwatch.GetTimestamp() - stamp;
        Interlocked.Add(ref _drawTicks, drawTicks);
        Interlocked.Increment(ref _drawCount);
        var prevMax = Interlocked.Read(ref _drawMaxTicks);
        if (drawTicks > prevMax)
        {
            Interlocked.Exchange(ref _drawMaxTicks, drawTicks);
        }

        var repost = false;
        lock (_frameGate)
        {
            // 把这帧缓冲还回池里，下一帧直接覆盖，不再新分配。
            // 但窗口已关/投屏会话已收尾时不要再塞回 _spareFrame：否则收尾路径刚清空，
            // 这里又留一份 8~20MB 的 BGRA 缓冲在宿主里，直到下次投屏或退出才释放。
            if (frame is not null && !_disposed && !_windowClosedByUser && _window is not null && _spareFrame is null)
            {
                _spareFrame = frame;
            }

            repost = (_pendingFrame is not null || _pendingHwFrame is not null) && !_disposed && !_windowClosedByUser;
        }

        if (repost)
        {
            _dispatcher.BeginInvoke(new Action(PumpFrame));
        }
    }

    /// <summary>
    /// 每 5 秒一行性能日志。有卡顿就先看这行：
    /// 「丢」不为 0 → 我们处理不过来（解码或上屏），不是网络；「解码峰」&gt;16.6ms → 解不动；
    /// 「上屏峰」&gt;16.6ms → UI 线程被占；「投递延迟」大 → UI 排队；都对得上而人还是觉得卡，
    /// 那就是手机没送够帧（「收」明显低于 60×5=300）。
    /// </summary>
    private void OnPerfTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var decoder = _decoder;
        if (decoder is null)
        {
            return;
        }

        var stats = decoder.TakeStats();
        var draws = Interlocked.Exchange(ref _drawCount, 0);
        var drawTicks = Interlocked.Exchange(ref _drawTicks, 0);
        var drawMaxTicks = Interlocked.Exchange(ref _drawMaxTicks, 0);
        var posts = Interlocked.Exchange(ref _postCount, 0);
        var postTicks = Interlocked.Exchange(ref _postTicksTotal, 0);

        if (stats.Pushed == 0 && stats.Dropped == 0 && draws == 0)
        {
            return;     // 这一窗口没在投屏，别刷日志
        }

        var drawAvgMs = draws > 0 ? TicksToMs(drawTicks) / draws : 0;
        var drawMaxMs = TicksToMs(drawMaxTicks);
        var postAvgMs = posts > 0 ? TicksToMs(postTicks) / posts : 0;

        var text = $"[CAST] 性能/5s：收 {stats.Pushed} 丢 {stats.Dropped} 解 {stats.Decoded}"
                   + $"｜清空 {stats.Flushed} 跳过 {stats.Skipped}"
                   + $"｜解码 均 {stats.AvgDecodeMs:F1} 峰 {stats.MaxDecodeMs:F1}ms"
                   + $"｜转换 {stats.AvgConvertMs:F1}ms"
                   + $"｜上屏 均 {drawAvgMs:F1} 峰 {drawMaxMs:F1}ms（{draws} 次）"
                   + $"｜投递延迟 {postAvgMs:F1}ms｜队列峰 {stats.QueuePeak}"
                   + $"｜帧间隔 均 {stats.AvgGapMs:F0} 峰 {stats.MaxGapMs}ms"
                   + $"｜落后峰 {stats.BehindPeakMs}ms"
                   + (stats.WaitCount > 0 ? $"｜等IDR 均 {stats.AvgWaitMs:F0}ms×{stats.WaitCount}" : string.Empty);

        if (stats.Dropped > 0 || stats.MaxDecodeMs > 16.6 || drawMaxMs > 16.6 || stats.WaitCount > 0)
        {
            _log.Warn("Cast", text);
        }
        else
        {
            _log.Info("Cast", text);
        }
    }

    private static double TicksToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>
    /// 卡住了就主动催关键帧（RTCP PLI），逻辑对着 WinUI 的 <c>DriveMediaStall</c>：
    ///
    /// <para>手机发的是单关键帧 + 长串 P 帧，**丢一个包就把参考链打断**，后面所有 P 帧都解不出来。
    /// 手机自己不产自然 IDR（实测几千帧里只有开头几个），所以光等可能停好几秒甚至永久停住 ——
    /// 这正是「突然卡一下」「投屏卡着不动」最常见的成因。这里只要发现「2.5s 没解出帧、
    /// 但手机还在发视频包」，就催一次；2.5s 最多一次、最多 6 次，画面恢复就清零。</para>
    ///
    /// <para>反过来，手机画面静止/暂停时它本来就不产帧，这时候催 IDR 既救不回来，
    /// 又白让手机醒一次编码器 —— 所以必须用「RTP 包数还在涨」把它排除掉。</para>
    /// </summary>
    private void MaybeRequestStallKeyFrame(long lastFrameTicksUtc)
    {
        if (_disposed || _windowClosedByUser)
        {
            return;     // 用户已经关窗，别再让手机白醒编码器
        }

        // 没有解码器 = 根本不在投屏：不算卡住，更不能催（否则空闲定时器会一直往手机上打 PLI）。
        if (_decoder is null)
        {
            return;
        }

        // 一帧都还没出来时，用「本轮投屏开始的时间」当基准 —— 这样宽限是「开始后 2.5s」，
        // 而不是「永远算作超时」（之前写成常量 3000 会让它从第一秒就开始催，还白白耗掉 6 次配额）。
        var baseline = lastFrameTicksUtc != 0 ? lastFrameTicksUtc : _castStartTicks;
        if (baseline == 0)
        {
            return;
        }

        var idleMs = (DateTime.UtcNow.Ticks - baseline) / TimeSpan.TicksPerMillisecond;

        var packets = _odmf.MediaRtpPacketCount;
        if (idleMs < StallPliAfterMs)
        {
            _stallRtpAt = packets;
            _stallPliCount = 0;
            return;
        }

        // 手机没在发包 = 画面静止/熄屏/已停推，不是我们卡住，不催。
        if (packets <= _stallRtpAt || _stallPliCount >= MaxStallPli)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - _lastStallPliTicks < StallPliIntervalMs)
        {
            return;
        }

        _lastStallPliTicks = now;
        _stallPliCount++;

        var sent = _odmf.RequestKeyFrame();
        _log.Warn("Cast", $"[STALL] {idleMs / 1000.0:0.0}s 没有解出画面，但手机视频包还在来（+{packets - _stallRtpAt}）"
                         + $" —— 第 {_stallPliCount} 次催关键帧（PLI）" + (sent ? string.Empty : "：媒体面没起来，没发出去"));
    }

    private void OnIdleTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var ticks = Interlocked.Read(ref _lastFrameTicksUtc);

        // [!] 先判「是不是卡住了、要不要催关键帧」，必须放在下面所有 return 之前。
        // 真正卡住的时候 idle 早就超过 IdleTimeout、媒体面又还活着，正好走的是最后那条
        // `IsMediaSessionAlive → return`；以前把它写在 `idle < IdleTimeout` 分支里，
        // 恰好把这个功能最该生效的场景排除掉了。
        MaybeRequestStallKeyFrame(ticks);

        if (ticks == 0)
        {
            // 还没有画面也要看手机的结束确认：投屏刚开始就结束也要收尾。
            if (_odmf.PhoneExitAckCount != _lastPhoneExitAckCount)
            {
                _lastPhoneExitAckCount = _odmf.PhoneExitAckCount;
                if (!_windowClosedByUser)
                {
                    CloseForPhoneStop();
                }
            }

            return;
        }

        // 手机发来 REMOTE_DISCONNECT / bye_ack 是最直接的结束信号，不必等 3s 空闲。
        if (_odmf.PhoneExitAckCount != _lastPhoneExitAckCount)
        {
            _lastPhoneExitAckCount = _odmf.PhoneExitAckCount;
            if (!_windowClosedByUser)
            {
                CloseForPhoneStop();
                return;
            }
        }

        var idle = DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc);
        if (idle < IdleTimeout)
        {
            return;
        }

        // 和 WinUI 的 OnIdleTick 一样：没新帧不等于手机结束，媒体面还活着就保持窗口。
        if (_odmf.IsMediaSessionAlive)
        {
            return;
        }

        CloseForPhoneStop();
    }

    /// <summary>
    /// 手机自己结束投屏（REMOTE_DISCONNECT / 7236 断开）时，Core 不会抛 CastEnded；
    /// 这里按媒体面状态补上收尾：关窗、停解码器、清掉本轮，不让窗口一直停在最后一帧。
    /// </summary>
    private void CloseForPhoneStop()
    {
        if (_disposed)
        {
            return;
        }

        _lastPhoneExitAckCount = _odmf.PhoneExitAckCount;

        Interlocked.Exchange(ref _lastFrameTicksUtc, 0);

        // 和用户关窗一样挂住本轮：手机上残留的重放帧不能把窗口又拉起来。
        // 新一轮手机投屏会递增 CastRoundId，OnVideoAccessUnit 会清掉这个闩。
        _windowClosedByUser = true;
        _closedRound = _odmf.CastRoundId;

        StopAudio("手机端结束投屏");

        lock (_frameGate)
        {
            // 丢掉排队中的整帧，别在收尾阶段还留一份 8 MB 的缓冲。
            _pendingFrame = null;
            _pendingHwFrame?.Dispose();
            _pendingHwFrame = null;
            _spareFrame = null;
        }

        lock (_gate)
        {
            _decoder?.Dispose();
            _decoder = null;
        }

        if (_window is not null)
        {
            var window = _window;
            _window = null;
            _closingForSession = true;
            try
            {
                window.Close();
            }
            catch
            {
                _closingForSession = false;
            }
        }

        _log.Info("Cast", "手机端已结束投屏（媒体面断开且 3s 无新帧），关闭投屏窗口");

        // 手机已经自己停了，不再发 screen_cast_disconnect 把它踢回桌面；
        // 只做本地 bye/拆会话，Core 会抛 CastEnded 让 AppHost 挂 60s 静默。
        try
        {
            _ = _odmf.RequestStopCastAsync("手机已结束投屏", notifyPhone: false);
        }
        catch (Exception ex)
        {
            _log.Debug("Cast", "手机结束投屏后的本地收尾失败：" + ex.Message);
        }
    }

    private CastWindow? EnsureWindow(int width, int height)
    {
        if (_windowClosedByUser)
        {
            return null;
        }

        if (_window is not null)
        {
            return _window;
        }

        if (width <= 1 || height <= 1)
        {
            return null;
        }

        try
        {
            _window = new CastWindow(width, height, OnWindowClosed);
            _window.SetTouchPadding(_touchPadTop, _touchPadBottom);

            // 最小化状态只在 UI 线程读（Window 是 DependencyObject，跨线程读会抛），
            // 这里缓存成一个 bool 给解码线程看，省掉「最小化还在拷 8MB」。
            // [!] 闭包里必须有自己那份引用：关窗时 _window 会被置 null，
            // 用字段读就会在 StateChanged 里 NRE。
            var castWindow = _window;
            castWindow.StateChanged += (_, _) => _minimized = castWindow.WindowState == WindowState.Minimized;
            _minimized = false;
            _window.Show();
            _window.Activate();
            _log.Info("Cast", $"投屏窗口已打开（{width}×{height}）");
            return _window;
        }
        catch (Exception ex)
        {
            _log.Exception("Cast", ex, "打开投屏窗口失败");
            _window = null;
            return null;
        }
    }

    private void OnWindowClosed()
    {
        if (_disposed)
        {
            return;
        }

        if (_closingForSession)
        {
            _closingForSession = false;
            return;
        }

        _windowClosedByUser = true;
        _closedRound = _odmf.CastRoundId;
        _minimized = false;
        Interlocked.Exchange(ref _lastFrameTicksUtc, 0);
        _odmf.MarkUserStop();

        StopAudio("用户关闭投屏窗口");

        lock (_frameGate)
        {
            _pendingFrame = null;
            _pendingHwFrame?.Dispose();
            _pendingHwFrame = null;
            _spareFrame = null;
        }

        lock (_gate)
        {
            _window = null;
            _decoder?.Dispose();
            _decoder = null;
        }

        // 用户关窗 = 结束这一轮；和 WinUI 的行为一致。
        _ = _odmf.RequestStopCastAsync("投屏窗口关闭", notifyPhone: true);
        _log.Info("Cast", $"投屏窗口已关闭，已通知手机结束本轮（round={_closedRound}）");
    }

    private void OnCastEnded(string reason)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed)
            {
                return;
            }

            // 用户关窗触发的收尾（RequestStopCastAsync -> CastEnded）不能把
            // “用户已停止”状态清掉，否则手机残余帧又会把窗口拉起来。
            var keepUserClosed = _windowClosedByUser;
            Interlocked.Exchange(ref _lastFrameTicksUtc, 0);
            _lastPhoneExitAckCount = _odmf.PhoneExitAckCount;

            StopAudio("投屏会话结束");

            lock (_gate)
            {
                _decoder?.Dispose();
                _decoder = null;
            }

            // 会话结束/手机停止时也要清掉排队帧和备用帧；以前只有用户关窗/手机断线路径清，
            // CastEnded 路径会留下 _pendingFrame/_spareFrame 两份整帧 BGRA（2K 约 40MB）。
            lock (_frameGate)
            {
                _pendingFrame = null;
                _pendingHwFrame?.Dispose();
                _pendingHwFrame = null;
                _spareFrame = null;
            }

            if (_window is not null)
            {
                var window = _window;
                _window = null;
                _closingForSession = true;
                try
                {
                    window.Close();
                }
                catch
                {
                    _closingForSession = false;
                    // 关窗路径不抛
                }
            }

            _log.Info("Cast", $"投屏会话结束：{reason}"
                              + (keepUserClosed ? $"（用户已关窗，保持 round={_closedRound} 静默）" : string.Empty));
            if (!keepUserClosed)
            {
                _windowClosedByUser = false;
                _closedRound = -1;
            }
        }));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _idleTimer.Stop();
        _idleTimer.Tick -= OnIdleTick;
        _perfTimer.Stop();
        _perfTimer.Tick -= OnPerfTick;
        _odmf.VideoAccessUnit -= OnVideoAccessUnit;
        _odmf.AudioPacket -= OnAudioPacket;
        _odmf.CastEnded -= OnCastEnded;

        StopAudio("程序退出");

        // 程序退出时如果还在投屏，必须主动给手机发 disconnect/bye，
        // 否则手机侧会停在“投屏中”，下一次连接还可能把上一场重放回来。
        var hadCast = _window is not null || _odmf.IsMediaSessionAlive;
        if (hadCast)
        {
            _odmf.MarkUserStop();
            try
            {
                // 程序退出和“关投屏窗”不是一回事：官方退出路径只发 bye + 拆媒体面，
                // 不发 screen_cast_disconnect，否则手机会被 startActivity(HOME) 踢回桌面。
                _odmf.RequestStopCastAsync("程序退出", notifyPhone: false)
                    .Wait(TimeSpan.FromMilliseconds(900));
            }
            catch
            {
                // 退出路径不抛
            }
        }

        lock (_frameGate)
        {
            _pendingFrame = null;
            _pendingHwFrame?.Dispose();
            _pendingHwFrame = null;
            _spareFrame = null;
        }

        lock (_gate)
        {
            _decoder?.Dispose();
            _decoder = null;
        }

        if (_window is not null)
        {
            var window = _window;
            _window = null;
            try
            {
                if (_dispatcher.CheckAccess())
                {
                    window.Close();
                }
                else
                {
                    _dispatcher.BeginInvoke(new Action(window.Close));
                }
            }
            catch
            {
                // 退出路径不抛
            }
        }
    }
}
