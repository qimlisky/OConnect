using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace OHelper.Wpf.Hosting;

/// <summary>
/// 官方投屏的 H.264 软解（Annex-B -> BGRA）。
/// 只做 Core/OdmfServer 的 VideoAccessUnit 到 WPF WriteableBitmap 的桥；
/// 和 scrcpy 没有任何关系。
/// </summary>
internal sealed unsafe class CastFfmpegDecoder : IDisposable
{
    private sealed record FrameJob(byte[] Data, uint Timestamp, bool KeyFrame);

    private static readonly object NativeLock = new();
    private static bool _nativeReady;
    private static string? _nativeError;

    /// <summary>解码队列上限（≈400ms@60fps）。只当突发缓冲用，真正的积压按媒体时间判断。</summary>
    private const int MaxQueue = 24;

    /// <summary>单帧宽高/像素上限：防止异常的 H.264 SPS 把 BGRA 缓冲撑爆。</summary>
    private const int MaxFrameSide = 8192;
    private const long MaxFramePixels = 16_000_000;

    private readonly Action<byte[], int, int> _onFrame;
    private readonly Action<CastHwFrame>? _onHwFrame;
    private readonly Action<string> _log;
    private readonly Action<string> _logWarn;
    private readonly Action<int, int>? _onPadding;
    private readonly BlockingCollection<FrameJob> _queue = new(new ConcurrentQueue<FrameJob>(), MaxQueue);
    private readonly Thread _worker;

    private AVCodecContext* _ctx;
    private AVFrame* _frame;
    private AVPacket* _packet;
    private SwsContext* _sws;
    private AVBufferRef* _hwDevice;
    private CastD3DHwRenderer? _hwRenderer;
    private AVFrame* _probeFrame;
    private AVFrame* _downloadFrame;
    private bool _hwActive;
    private bool _hwRuntimeFallback;
    private bool _probeFailLogged;
    private bool _downloadFailLogged;
    private int _hwColorKey = -1;
    private static readonly AVCodecContext_get_format GetFormatDelegate = GetFormat;
    private int _width;
    private int _height;
    private int _outWidth;
    private int _outHeight;
    private int _format = -1;
    private int _cropL;
    private int _cropR;
    private int _cropT;
    private int _cropB;
    private int _cropProbes = 90;
    private bool _cropDone;
    private int _padTop;
    private int _padBottom;
    private int _padProbeBudget = 240;

    // 横屏上下取景框 padding 的**裁剪**状态（2026-12-14 用户要求「上下的黑色区域能去除吗」）。
    // 和 _padTop/_padBottom 的区别：那两个只是报给 UIBC 换算坐标，画面照旧带黑边；
    // 这里是真的把黑边从画面里切掉。稳定性靠「连续 3 帧量到同样的厚度」保证。
    private readonly bool _cropEdges;
    private int _padCropTop;
    private int _padCropBottom;
    private int _padCandidateTop;
    private int _padCandidateBottom;
    private int _padCandidateHits;
    private int _padRecheckIn = 300;

    // 颜色：源 YUV 的色彩空间 + 量化范围。FFmpeg 的 sws_getContext 不看帧里声明的
    // colorspace / color_range，一律按 BT.601 + limited 算，手机投屏（BT.709，屏幕采集常常
    // 还是 full range）照默认值转出来必然偏色。这里按帧声明的值显式设一次。
    private readonly int? _forceSpace;
    private readonly bool? _forceFullRange;
    private readonly int _saturation;
    private int _colorKey = -1;

    // ── 性能计量（2026-12-14，用户反馈「卡顿」）──────────────────────────────
    // 丢帧、解码、转换各自的耗时都记一份，CastSessionHost 每 5 秒取走并打一行。
    // 没有这行数字，就只能靠猜是网络丢包还是我们自己的解码跟不上。
    private long _statPushed;
    private long _statDropped;
    private long _statDecoded;
    private long _statDecodeTicks;
    private long _statMaxDecodeTicks;
    private long _statConvertTicks;
    private int _statQueuePeak;
    private long _lastDropLogTicks;

    // ── 积压处理（对齐 WinUI CastFfmpegPipeline，2026-12-14「投屏解码用 winui 的方案」）──
    // 队列积压后不能「丢最新帧、继续解旧帧」：丢掉的帧是后面 P 帧的参考，
    // 一直硬解会越解越花；而且解码永远追在旧帧后面，延迟越积越大，观感就是卡顿。
    // 做法是：整段清空 → 只等下一个 IDR → 主动催一个 RTCP PLI。
    //
    // [!] 2026-12-14 晚修正判据：原来按「队列里攒到 8 帧」就清空，实测是误判。
    //   当天日志：解码均 4.5~6ms、转换 0.6ms、上屏 0.7ms（预算 16.6ms），我们根本没慢；
    //   是手机编码器按批吐帧（一次来好几帧），队列瞬间堆到 8，于是每隔几秒白清空一次 ——
    //   每清一次都要停下等 PLI 换来的 IDR（100~300ms），用户看到的就是「偶尔卡一下」。
    //   现在按**媒体时间落后多少**判断：解完一帧看它比「最新收到的帧」旧多少毫秒，
    //   落后超过 BacklogFlushMs 才算真追不上，突发再密也不会误触发。
    private const int BacklogFlushMs = 250;

    private int _statFlushed;
    private long _statSkipped;
    private volatile bool _skipToKeyFrame;
    private long _skipStartedTicks;
    private long _lastKeyFrameRequestTicks;
    private uint _newestTimestamp;

    // ── 到达间隔（区分「手机送帧不匀」和「我们慢」的唯一直接证据）──
    private long _lastArrivalTicks;
    private long _statGapSumMs;
    private long _statGapMaxMs;
    private long _statGapCount;

    // ── 落后/等待的量化（卡顿到底有多长，用户能感到的就是这几个数）──
    private int _statBehindPeak;
    private long _statWaitSumMs;
    private long _statWaitCount;
    private long _elapsedSkipMs;

    /// <summary>催手机补一个关键帧（RTCP PLI），由 <c>CastSessionHost</c> 接到 <c>OdmfServer.RequestKeyFrame</c>。</summary>
    public Func<bool>? RequestKeyFrame { get; set; }

    /// <summary>
    /// 这一帧还值不值得转成 BGRA 交上屏？
    ///
    /// <para>解码器这边的队列压力只可能来自两处：解码慢，或者上屏慢。上屏慢的时候
    /// （UI 线程被占住，上一帧还没画走），我们后面这一帧转出来也只会被下一帧盖掉 ——
    /// 但 YUV→BGRA 是每帧 4~6ms 的纯 CPU 活，白烧的这部分会把解码线程也拖慢，
    /// 于是「上屏慢」滚成「解码也慢」，最后整条线一起塌。
    /// 这里给宿主一个否决权：上一帧还没画走就只解码、不转换（参考链保持完整，画面不花）。</para>
    /// </summary>
    public Func<bool>? ShouldPublish { get; set; }

    private byte[]? _bgra;
    private volatile bool _disposed;
    private bool _nativeFailureLogged;
    private bool _frameSizeWarned;

    public CastFfmpegDecoder(Action<byte[], int, int> onFrame, Action<string> log,
        Action<int, int>? onPadding = null, Action<string>? logWarn = null,
        Action<CastHwFrame>? onHwFrame = null)
    {
        _onFrame = onFrame;
        _onHwFrame = onHwFrame;
        _log = log;
        _logWarn = logWarn ?? log;
        _onPadding = onPadding;
        _cropEdges = ReadCropEdges();
        _forceSpace = ReadForceSpace();
        _forceFullRange = ReadForceFullRange();
        _saturation = ReadSaturation();
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "CastFfmpegDecoder",
        };
        _worker.Start();
    }

    public void Push(byte[] data, uint timestamp, bool keyFrame)
    {
        if (_disposed || data.Length == 0)
        {
            return;
        }

        if (!EnsureNative())
        {
            if (!_nativeFailureLogged)
            {
                _nativeFailureLogged = true;
                _log($"[CAST] FFmpeg 初始化失败：{_nativeError}");
            }

            return;
        }

        // 到达间隔：手机按批吐帧时，间隔会呈现「一堆 1~3ms + 偶尔一大跳」。
        // 平均接近 16.7ms 说明它是匀速的 60fps；峰值大说明中间有停顿（网络或编码端）。
        // 这是回答「是传过来慢还是我们解码慢」最直接的一格数据。
        var arrival = Environment.TickCount64;
        var lastArrival = Interlocked.Read(ref _lastArrivalTicks);
        if (lastArrival != 0)
        {
            var gap = arrival - lastArrival;
            if (gap >= 0 && gap < 1000)
            {
                Interlocked.Add(ref _statGapSumMs, gap);
                Interlocked.Increment(ref _statGapCount);

                var prevGapMax = Interlocked.Read(ref _statGapMaxMs);
                if (gap > prevGapMax)
                {
                    Interlocked.Exchange(ref _statGapMaxMs, gap);
                }
            }
        }

        Interlocked.Exchange(ref _lastArrivalTicks, arrival);

        // 给「落后多少」的判断提供基准：最新收到的帧时间戳。
        Volatile.Write(ref _newestTimestamp, timestamp);

        try
        {
            // 不用 Add：队列满会阻塞调用方（这里是 RTP 线程，一卡就是整场投屏停住）。
            // 队列上限 24（≈400ms）是给手机突发留的缓冲；真正的积压由解码线程按
            // 「媒体时间落后多少」判断后整段清空（见 FlushBacklog），不在这里凭帧数丢。
            if (_queue.TryAdd(new FrameJob(data, timestamp, keyFrame)))
            {
                Interlocked.Increment(ref _statPushed);

                var depth = _queue.Count;
                if (depth > Volatile.Read(ref _statQueuePeak))
                {
                    Volatile.Write(ref _statQueuePeak, depth);
                }
            }
            else
            {
                // 真塞满了（>400ms 积压）：丢这一帧，并让解码线程尽快走一次重新对齐。
                Interlocked.Increment(ref _statDropped);
            }
        }
        catch (InvalidOperationException)
        {
            // 已经在 Dispose。
        }
    }

    /// <summary>
    /// 落后太多时整段清空、只等下一个 IDR，并催手机补一个关键帧。
    /// 由解码线程调用（它才知道自己落后多少），不会阻塞 RTP 线程。
    /// </summary>
    private void FlushBacklog(int behindMs)
    {
        var flushed = 0;
        while (_queue.TryTake(out _))
        {
            flushed++;
        }

        // 清空之后必须「只等关键帧」：刚丢掉的这几帧是后面 P 帧的参考，硬解只会花屏。
        _skipToKeyFrame = true;
        Interlocked.Add(ref _statFlushed, flushed);
        Interlocked.Increment(ref _statDropped);
        RequestKeyFrameThrottled();

        var now = Environment.TickCount64;
        if (now - _lastDropLogTicks >= 2000)
        {
            _lastDropLogTicks = now;
            _logWarn($"[CAST] 解码落后 {behindMs}ms —— 清空 {flushed} 帧、只等关键帧（本窗口累计清 "
                     + $"{Volatile.Read(ref _statFlushed)} 帧）");
        }
    }

    private void WorkerLoop()
    {
        try
        {
            foreach (var job in _queue.GetConsumingEnumerable())
            {
                if (_disposed)
                {
                    break;
                }

                // 清空积压后只解关键帧：中间那些 P 帧缺参考，硬解出来是花的。
                if (_skipToKeyFrame)
                {
                    if (!job.KeyFrame)
                    {
                        Interlocked.Increment(ref _statSkipped);

                        // 兜底：手机要是压根不理 PLI（或者 isKeyFrame 判断出问题），
                        // 一直等就是永久黑屏 —— 等满 3s 就强行恢复，宁可花一下也别停死。
                        if (_skipStartedTicks == 0)
                        {
                            _skipStartedTicks = Environment.TickCount64;
                        }
                        else if (Environment.TickCount64 - _skipStartedTicks > 3000)
                        {
                            _skipToKeyFrame = false;
                            _skipStartedTicks = 0;
                            _logWarn("[CAST] 3s 没等到关键帧，强行恢复解码（画面可能花到下一个 IDR）");
                        }

                        continue;
                    }

                    _skipToKeyFrame = false;
                    if (_skipStartedTicks != 0)
                    {
                        // 这段就是用户能直接感觉到的「卡一下」有多长：清空 → 催 PLI → 等 IDR。
                        _elapsedSkipMs = Environment.TickCount64 - _skipStartedTicks;
                        _statWaitSumMs += _elapsedSkipMs;
                        _statWaitCount++;
                        _logWarn($"[CAST] 等了 {_elapsedSkipMs}ms 才收到关键帧，画面恢复");
                        _skipStartedTicks = 0;
                    }

                    _log("[CAST] 已收到关键帧，恢复正常解码");
                }

                try
                {
                    Decode(job);
                }
                catch (Exception ex)
                {
                    _log($"[CAST] H.264 解码失败：{ex.GetType().Name}: {ex.Message}");
                }

                // 「我们落后最新收到的帧多少毫秒」—— 用媒体时间算，和手机发帧的节奏无关。
                // 突发来 5 帧只会让它短暂到 80ms 上下，只有真的追不上才会超过 BacklogFlushMs。
                // 用有符号差值：媒体时间戳回退（重排/重启）时算 0，不当成巨量落后。
                var newest = Volatile.Read(ref _newestTimestamp);
                var deltaTicks = (int)(newest - job.Timestamp);
                var behindMs = deltaTicks > 0 ? deltaTicks / 90 : 0;

                if (behindMs > Volatile.Read(ref _statBehindPeak))
                {
                    Volatile.Write(ref _statBehindPeak, behindMs);
                }

                if (behindMs >= BacklogFlushMs && !_skipToKeyFrame)
                {
                    FlushBacklog(behindMs);
                }
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _log($"[CAST] 解码线程退出：{ex.Message}");
        }
    }

    private void Decode(FrameJob job)
    {
        EnsureDecoder();

        // 整包耗时（解码 + 转换 + 上屏回调）都算进这一窗口的统计里。
        var startedTicks = Stopwatch.GetTimestamp();

        try
        {
            DecodePacket(job);
        }
        catch (Exception ex) when (_hwActive && !_disposed)
        {
            // 少数显卡/驱动能打开 D3D11VA，但实际解码时才报错；如果不尽快切回软解，
            // WorkerLoop 会一直丢帧，用户只能看到黑屏。
            _logWarn($"[CAST] D3D11VA 硬解解码失败（{ex.GetType().Name}: {ex.Message}），切换到软解并等待关键帧");
            SwitchToSoftwareAfterHardwareError();
            Interlocked.Increment(ref _statDropped);
            _skipToKeyFrame = true;
            RequestKeyFrameThrottled();
        }

        RecordDecodeStats(startedTicks);
    }

    private void DecodePacket(FrameJob job)
    {
        var ret = ffmpeg.av_new_packet(_packet, job.Data.Length);
        if (ret < 0)
        {
            throw new InvalidOperationException($"av_new_packet={ret}");
        }

        Marshal.Copy(job.Data, 0, new IntPtr(_packet->data), job.Data.Length);
        _packet->pts = job.Timestamp;
        _packet->dts = job.Timestamp;
        _packet->flags = job.KeyFrame ? ffmpeg.AV_PKT_FLAG_KEY : 0;

        ret = ffmpeg.avcodec_send_packet(_ctx, _packet);

        // [!] 送不进去（EAGAIN）不能当成「收到」就 unref 丢包：帧级并行会让解码器内部压 1~3 帧，
        // 内部满了就 EAGAIN，这一包一旦丢掉，后面所有 P 帧都缺参考，画面花到下一个 IDR 才恢复。
        // 正确做法是先把内部压着的帧收出来腾地方，再重试发送。
        var retries = 0;
        while (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) && retries++ < 8)
        {
            if (!ReceiveFrames())
            {
                break;      // 一帧都收不出来，再试也是死循环
            }

            ret = ffmpeg.avcodec_send_packet(_ctx, _packet);
        }

        ffmpeg.av_packet_unref(_packet);

        if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN))
        {
            // 实在塞不进去：这一包只能丢，但参考链已经断了 —— 立刻转成「只等关键帧」，
            // 否则后面那串 P 帧会解成花屏，用户看到的就是「画面糊一下」。
            Interlocked.Increment(ref _statDropped);
            _skipToKeyFrame = true;
            RequestKeyFrameThrottled();
        }
        else if (ret < 0)
        {
            throw new InvalidOperationException($"avcodec_send_packet={ret}");
        }

        ReceiveFrames();
    }

    /// <summary>
    /// 把解码器里已经解好的帧全部收出来（转 BGRA 交上屏），返回「是否收到过帧」。
    /// 送包遇到 EAGAIN 时也靠它腾地方。
    /// </summary>
    private bool ReceiveFrames()
    {
        var gotAny = false;
        while (true)
        {
            var ret = ffmpeg.avcodec_receive_frame(_ctx, _frame);
            if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF)
            {
                return gotAny;
            }

            if (ret < 0)
            {
                throw new InvalidOperationException($"avcodec_receive_frame={ret}");
            }

            gotAny = true;
            try
            {
                if (!IsReasonableFrameSize(_frame->width, _frame->height))
                {
                    if (!_frameSizeWarned)
                    {
                        _frameSizeWarned = true;
                        _logWarn($"[CAST] 视频帧尺寸超出上限（{_frame->width}×{_frame->height}），异常帧直接丢弃");
                    }

                    continue;
                }

                // 上一帧还压在 UI 没画走：只解码不转换，省掉这一帧 4~6ms 的 sws 开销。
                // 参考链照样往前走，只是这一张不必转成 BGRA 交出去。
                if (ShouldPublish is { } should && !should())
                {
                    Interlocked.Increment(ref _statSkipped);
                }
                else if (_hwActive && _frame->format == (int)AVPixelFormat.AV_PIX_FMT_D3D11)
                {
                    ConvertHw(_frame);
                }
                else
                {
                    Convert(_frame);
                }
            }
            finally
            {
                ffmpeg.av_frame_unref(_frame);
            }
        }
    }

    /// <summary>催关键帧（PLI），1 秒最多一次，丢到线程池发 —— 调用方可能是 RTP 线程。</summary>
    private void RequestKeyFrameThrottled()
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastKeyFrameRequestTicks) < 1000)
        {
            return;
        }

        Interlocked.Exchange(ref _lastKeyFrameRequestTicks, now);

        var request = RequestKeyFrame;
        if (request is null)
        {
            return;
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                request();
            }
            catch
            {
                // PLI 发不出去不影响本地解码，下一轮还会再催
            }
        });
    }

    /// <summary>把这一包的耗时记进计量窗口（解码均值/峰值、解出的帧数）。</summary>
    private void RecordDecodeStats(long startedTicks)
    {
        var ticks = Stopwatch.GetTimestamp() - startedTicks;
        Interlocked.Add(ref _statDecodeTicks, ticks);
        Interlocked.Increment(ref _statDecoded);

        var prevMax = Interlocked.Read(ref _statMaxDecodeTicks);
        while (ticks > prevMax)
        {
            var seen = Interlocked.CompareExchange(ref _statMaxDecodeTicks, ticks, prevMax);
            if (seen == prevMax)
            {
                break;
            }

            prevMax = seen;
        }
    }

    /// <summary>
    /// 取走这一窗口的统计并清零。<c>CastSessionHost</c> 每 5 秒调一次打一行，
    /// 用来区分「手机送帧不够 / 我们丢帧 / 解码太慢 / 上屏太慢」。
    /// </summary>
    public (long Pushed, long Dropped, long Decoded, double AvgDecodeMs, double MaxDecodeMs,
        double AvgConvertMs, int QueuePeak, long Flushed, long Skipped,
        double AvgGapMs, long MaxGapMs, int BehindPeakMs, double AvgWaitMs, long WaitCount) TakeStats()
    {
        var pushed = Interlocked.Exchange(ref _statPushed, 0);
        var dropped = Interlocked.Exchange(ref _statDropped, 0);
        var decoded = Interlocked.Exchange(ref _statDecoded, 0);
        var decodeTicks = Interlocked.Exchange(ref _statDecodeTicks, 0);
        var maxTicks = Interlocked.Exchange(ref _statMaxDecodeTicks, 0);
        var convertTicks = Interlocked.Exchange(ref _statConvertTicks, 0);
        var peak = Interlocked.Exchange(ref _statQueuePeak, 0);
        var flushed = Interlocked.Exchange(ref _statFlushed, 0);
        var skipped = Interlocked.Exchange(ref _statSkipped, 0);
        var gapSum = Interlocked.Exchange(ref _statGapSumMs, 0);
        var gapCount = Interlocked.Exchange(ref _statGapCount, 0);
        var gapMax = Interlocked.Exchange(ref _statGapMaxMs, 0);
        var behindPeak = Volatile.Read(ref _statBehindPeak);
        Volatile.Write(ref _statBehindPeak, 0);
        var waitSum = Interlocked.Exchange(ref _statWaitSumMs, 0);
        var waitCount = Interlocked.Exchange(ref _statWaitCount, 0);

        var n = Math.Max(1, decoded);
        return (pushed, dropped, decoded,
            TicksToMs(decodeTicks) / n,
            TicksToMs(maxTicks),
            TicksToMs(convertTicks) / n,
            peak, flushed, skipped,
            gapCount > 0 ? (double)gapSum / gapCount : 0,
            gapMax,
            behindPeak,
            waitCount > 0 ? (double)waitSum / waitCount : 0,
            waitCount);
    }

    private static double TicksToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private void ResetGeometryIfNeeded(int width, int height)
    {
        // 分辨率/方向变了，裁剪和 sws 都要重来。
        if (width == _width && height == _height)
        {
            return;
        }

        _width = width;
        _height = height;
        _cropL = 0;
        _cropR = 0;
        _cropT = 0;
        _cropB = 0;
        _cropDone = false;
        _cropProbes = 90;
        _padTop = 0;
        _padBottom = 0;
        _padProbeBudget = 240;
        _padCropTop = 0;
        _padCropBottom = 0;
        _padCandidateTop = 0;
        _padCandidateBottom = 0;
        _padCandidateHits = 0;
        _padRecheckIn = 300;
        _format = -1;
        _outWidth = 0;
        _outHeight = 0;
        _hwColorKey = -1;
        if (_sws != null)
        {
            ffmpeg.sws_freeContext(_sws);
            _sws = null;
        }
    }

    /// <summary>
    /// 手机竖屏编码会在左右补纯黑 padding（这台 OPPO 实测 104px）；
    /// 只对竖屏做这项裁剪，横屏的上下黑边另走 UpdateTouchPadding。
    /// 开头几帧可能整屏全黑，此时左右各 1/3 的“黑边”会被面积校验否掉，继续逐帧探测。
    /// 硬解路径拿不到 CPU Y 平面时允许传 null，只推进探测次数，不读取像素。
    /// </summary>
    private void DetectCropIfNeeded(AVFrame* frame, int width, int height)
    {
        if (_cropDone || _cropProbes <= 0)
        {
            if (_cropProbes <= 0)
            {
                _cropDone = true;
            }

            return;
        }

        _cropProbes--;
        if (frame == null)
        {
            if (_cropProbes <= 0)
            {
                _cropDone = true;
            }

            return;
        }

        var (left, right, top, bottom) = DetectPadding(frame, width, height);
        if (left > 0 || right > 0 || top > 0 || bottom > 0)
        {
            _cropL = left;
            _cropR = right;
            _cropT = top;
            _cropB = bottom;
            _cropDone = true;
            _log($"[CAST] 检测到手机编码 padding：左{left}/右{right}/上{top}/下{bottom}，"
                 + $"输出 {width - left - right}×{height - top - bottom}");
        }
        else if (_cropProbes <= 0)
        {
            _cropDone = true;
        }
    }

    private void Convert(AVFrame* frame)
    {
        var width = frame->width;
        var height = frame->height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        ResetGeometryIfNeeded(width, height);
        DetectCropIfNeeded(frame, width, height);

        // 手机横屏帧上下常带一条纯黑取景框 padding（20:9 屏塞进 16:9 画布时补的）。
        // 2026-12-14 起这条黑带会被裁掉（见 UpdateTouchPadding / ApplyPadCrop），
        // 所以这里用的是**裁剪后**的尺寸；裁掉之后 UIBC 的 padding 归零。
        var outWidth = width - _cropL - _cropR;
        var outHeight = height - _cropT - _cropB;
        if (outWidth <= 1 || outHeight <= 1)
        {
            return;
        }

        EmitSoftware(frame, width, height, outWidth, outHeight);
        UpdateTouchPadding(frame, width, height);
    }

    /// <summary>
    /// D3D11VA 硬解帧：几何/裁剪探测需要 CPU Y 平面时偶尔用 av_hwframe_transfer_data
    /// 取一份软件帧；真正上屏走 GPU 视频处理器，不做整帧回读。
    /// 硬解链路不可用时自动下载成软件帧走原来的 sws_scale 路径。
    /// </summary>
    private void ConvertHw(AVFrame* frame)
    {
        var width = frame->width;
        var height = frame->height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        ResetGeometryIfNeeded(width, height);

        var cropProbeNeeded = !_cropDone && _cropProbes > 0;

        // 先推进上下 padding 的探测节奏：需要读像素时才下载一份软件帧。
        var padProbeNeeded = ShouldProbeTouchPadding(width, height);
        AVFrame* probe = null;
        if ((cropProbeNeeded || padProbeNeeded) &&
            TryDownloadHwFrame(frame, ref _probeFrame, out var downloadedProbe))
        {
            probe = downloadedProbe;
        }

        if (cropProbeNeeded)
        {
            DetectCropIfNeeded(probe, width, height);
        }

        var outWidth = width - _cropL - _cropR;
        var outHeight = height - _cropT - _cropB;
        if (outWidth <= 1 || outHeight <= 1)
        {
            return;
        }

        var renderer = _hwRenderer;
        if (renderer is null || renderer.IsBroken)
        {
            // 运行中 D3DImage/共享表面失效：本帧及后续帧自动退回 CPU 软解上屏。
            if (TryDownloadHwFrame(frame, ref _downloadFrame, out var downloaded))
            {
                PreserveColorMetadata(frame, downloaded);
                EmitSoftware(downloaded, width, height, outWidth, outHeight);
            }

            if (padProbeNeeded && probe != null)
            {
                UpdateTouchPaddingPixels(probe, width, height);
            }

            return;
        }

        if (_onHwFrame is null)
        {
            return;
        }

        var space = _forceSpace ?? SpaceFromFrame(frame);
        var full = _forceFullRange ?? frame->color_range == AVColorRange.AVCOL_RANGE_JPEG;
        LogHwColorOnce(frame, space, full);

        var clone = ffmpeg.av_frame_clone(frame);
        if (clone != null)
        {
            var hwFrame = new CastHwFrame
            {
                Frame = clone,
                Renderer = renderer,
                Width = width,
                Height = height,
                OutWidth = outWidth,
                OutHeight = outHeight,
                CropL = _cropL,
                CropR = _cropR,
                CropT = _cropT,
                CropB = _cropB,
                ColorSpace = space,
                FullRange = full,
            };

            var started = Stopwatch.GetTimestamp();
            _onHwFrame(hwFrame);
            Interlocked.Add(ref _statConvertTicks, Stopwatch.GetTimestamp() - started);
        }

        if (padProbeNeeded && probe != null)
        {
            UpdateTouchPaddingPixels(probe, width, height);
        }
    }

    private void EmitSoftware(AVFrame* frame, int width, int height, int outWidth, int outHeight)
    {
        if (!IsReasonableFrameSize(width, height) || !IsReasonableFrameSize(outWidth, outHeight))
        {
            return;
        }

        if (_sws == null || _outWidth != outWidth || _outHeight != outHeight || frame->format != _format)
        {
            if (_sws != null)
            {
                ffmpeg.sws_freeContext(_sws);
                _sws = null;
            }

            // 新 context 的 colorspace 是默认值，得重新设一遍。
            _colorKey = -1;

            // 源尺寸用裁剪后的真内容：srcSlice 已把指针挪到左上角。
            _sws = ffmpeg.sws_getContext(
                outWidth, outHeight, (AVPixelFormat)frame->format,
                outWidth, outHeight, AVPixelFormat.AV_PIX_FMT_BGRA,
                1, null, null, null);
            if (_sws == null)
            {
                throw new InvalidOperationException(
                    $"sws_getContext 失败（{outWidth}×{outHeight}，format={frame->format}）");
            }

            _outWidth = outWidth;
            _outHeight = outHeight;
            _format = frame->format;

            // 关键：sws_scale 会写到“逻辑长度”之后（SIMD padding）。这里必须留 guard，
            // 否则每帧都越过 byte[] 末尾，堆被踩坏后表现为随机 coreclr 闪退。
            _bgra = new byte[checked(outWidth * outHeight * 4 + 4096)];
        }

        // YUV -> RGB 的色彩空间 / 量化范围对齐（放在 sws 建好之后、sws_scale 之前）。
        ConfigureColorSpace(frame);

        var bgra = _bgra;
        if (bgra is null)
        {
            return;
        }

        fixed (byte* dst = bgra)
        {
            var srcSlice = new byte*[] { frame->data[0], frame->data[1], frame->data[2], frame->data[3] };
            var srcStride = new[] { frame->linesize[0], frame->linesize[1], frame->linesize[2], frame->linesize[3] };

            if (_cropL > 0 || _cropT > 0)
            {
                srcSlice[0] += _cropT * srcStride[0] + _cropL;
                switch (frame->format)
                {
                    case 0:
                    case 12:
                        srcSlice[1] += (_cropT / 2) * srcStride[1] + (_cropL / 2);
                        srcSlice[2] += (_cropT / 2) * srcStride[2] + (_cropL / 2);
                        break;
                    case 23:
                    case 24:
                        srcSlice[1] += (_cropT / 2) * srcStride[1] + _cropL;
                        break;
                }
            }

            var dstSlice = new byte*[] { dst, null, null, null };
            var dstStride = new[] { outWidth * 4, 0, 0, 0 };

            var convertStart = Stopwatch.GetTimestamp();
            var rows = ffmpeg.sws_scale(_sws, srcSlice, srcStride, 0, outHeight, dstSlice, dstStride);
            Interlocked.Add(ref _statConvertTicks, Stopwatch.GetTimestamp() - convertStart);
            if (rows <= 0)
            {
                return;
            }
        }

        _onFrame(bgra, outWidth, outHeight);
    }

    private bool TryDownloadHwFrame(AVFrame* src, ref AVFrame* target, out AVFrame* frame)
    {
        frame = null;
        if (target == null)
        {
            target = ffmpeg.av_frame_alloc();
        }

        if (target == null)
        {
            return false;
        }

        ffmpeg.av_frame_unref(target);
        var ret = ffmpeg.av_hwframe_transfer_data(target, src, 0);
        if (ret < 0)
        {
            var isProbe = target == _probeFrame;
            if (isProbe ? !_probeFailLogged : !_downloadFailLogged)
            {
                if (isProbe)
                {
                    _probeFailLogged = true;
                }
                else
                {
                    _downloadFailLogged = true;
                }

                _logWarn($"[CAST] D3D11VA 帧回读 CPU 失败（{ret}），本帧跳过探测/回退");
            }

            return false;
        }

        frame = target;
        return true;
    }

    private static void PreserveColorMetadata(AVFrame* src, AVFrame* dst)
    {
        dst->colorspace = src->colorspace;
        dst->color_range = src->color_range;
    }

    private void LogHwColorOnce(AVFrame* frame, int space, bool full)
    {
        var key = (space << 8) | (full ? 1 : 0);
        if (key == _hwColorKey)
        {
            return;
        }

        _hwColorKey = key;
        var text = $"[CAST] 硬解颜色：{SpaceName(space)} / {(full ? "full" : "limited")} range"
                   + $"（帧声明 colorspace={(int)frame->colorspace} range={(int)frame->color_range}）";
        if ((int)frame->colorspace == (int)AVColorSpace.AVCOL_SPC_UNSPECIFIED)
        {
            _logWarn(text + "——手机没声明色彩空间，按分辨率猜的");
        }
        else
        {
            _log(text);
        }
    }

    private static AVPixelFormat GetFormat(AVCodecContext* ctx, AVPixelFormat* fmt)
    {
        for (var i = 0; i < 64; i++)
        {
            var format = fmt[i];
            if (format == AVPixelFormat.AV_PIX_FMT_NONE)
            {
                break;
            }

            if (format == AVPixelFormat.AV_PIX_FMT_D3D11)
            {
                return format;
            }
        }

        return fmt[0];
    }

    private static bool IsReasonableFrameSize(int width, int height)
    {
        return width > 0 && height > 0 &&
               width <= MaxFrameSide && height <= MaxFrameSide &&
               (long)width * height <= MaxFramePixels;
    }

    /// <summary>
    /// 横屏帧上下各一条对称黑边就是手机把 20:9 屏塞进 16:9 画布时补的取景框 padding。
    ///
    /// <para>2026-12-14 前只测量：报给 UIBC 让触控坐标减掉它，画面照旧带黑边
    /// （用户当时的原话是「上下的黑色区域能去除吗」）。现在连续 3 帧量到同一个厚度
    /// 就真的裁掉（<see cref="ApplyPadCrop"/>），窗口随后按裁剪后的比例重排，黑带消失。</para>
    ///
    /// <para>片源自己的单边黑边、字幕条不满足「上下对称 + 各自不超过 1/6」的条件，
    /// 直接当 0；手机切应用导致形状变了会重新走一遍稳定性判定。
    /// 想要旧行为可以在环境变量里写 <c>OHELPER_CAST_CROP_EDGES=0</c>。</para>
    /// </summary>
    private void UpdateTouchPadding(AVFrame* frame, int width, int height)
    {
        if (frame->format is not (0 or 12 or 23 or 24))
        {
            SetTouchPadding(0, 0);
            return;
        }

        if (!ShouldProbeTouchPadding(width, height))
        {
            return;
        }

        UpdateTouchPaddingPixels(frame, width, height);
    }

    /// <summary>
    /// 推进横屏上下取景框的探测节奏，返回这一帧是否需要真的读 CPU Y 平面。
    /// 硬解路径在下载探测帧之前调用它，软件路径在 <see cref="UpdateTouchPadding"/> 里调用。
    /// </summary>
    private bool ShouldProbeTouchPadding(int width, int height)
    {
        if (height > width)
        {
            // 竖屏的 padding 在左右，已经由 _cropL/_cropR 裁掉；上下没有手机 padding。
            SetTouchPadding(0, 0);
            return false;
        }

        // 探测节奏（2026-12-14 第二版）。原来的写法是「量到一次就 _padDone = true，
        // 之后 300 帧不再量」—— 那是「只量不裁」时代留下的，改成「连续 3 帧同一厚度才裁」以后
        // 就成了死锁：第 1 帧量到、_padDone 置真，第 2/3 帧直接被这里挡掉，候选永远攒不到 3，
        // 裁剪永远不触发（用户看到的「上下黑边还在」就是这个）。
        //
        // 现在的规则：
        //   · 还没裁着 → 投屏开头逐帧量（_padProbeBudget 次），预算用完降频到 60 帧一次；
        //   · 已经裁着 → 300 帧复测一次，手机换应用导致黑带厚度变了能跟上。
        if (PadCropped)
        {
            if (--_padRecheckIn > 0)
            {
                return false;
            }

            // [!] 这里不能再马上把 _padRecheckIn 重置成 300：
            // 复测到「厚度和现在不一样」时要连续 3 帧量到同一个新厚度才敢改裁剪，
            // 立刻重置成 300 就退化成「300 帧才量一次、候选永远攒不到 3」——
            // 用户换应用（黑带变厚/变薄）之后画面就再也跟不上了。
            // 先逐帧复测，等下面「和现在差不多」那条确认稳定了再放回 300。
            _padRecheckIn = 1;
            return true;
        }

        if (_padProbeBudget > 0)
        {
            _padProbeBudget--;
            return true;
        }

        if (--_padRecheckIn > 0)
        {
            return false;
        }

        _padRecheckIn = 60;
        return true;
    }

    private void UpdateTouchPaddingPixels(AVFrame* frame, int width, int height)
    {
        if (frame->format is not (0 or 12 or 23 or 24))
        {
            SetTouchPadding(0, 0);
            return;
        }

        var stride = frame->linesize[0];
        var y = (byte*)frame->data[0];
        if (stride <= 0 || y == null)
        {
            return;
        }

        const int dark = 22;
        var maxY = height / 6;
        var top = 0;
        var bottom = 0;
        while (top < maxY && IsDarkRow(y, stride, top, width, dark))
        {
            top++;
        }

        while (bottom < maxY && IsDarkRow(y, stride, height - 1 - bottom, width, dark))
        {
            bottom++;
        }

        // 全黑帧不算：整屏还在启动/切换时上下会一起顶到上限。
        if (top >= maxY && bottom >= maxY)
        {
            return;
        }

        // 要求基本对称，且确实有厚度；否则是片源画幅（4:3 老片、2.39:1 电影），不是手机 padding。
        if (Math.Abs(top - bottom) > 2 || top + bottom < 4)
        {
            // 形状和之前不一样了：候选作废。已经裁着的先不动，等新形状连续几次成立再改，
            // 免得一瞬间的黑屏／转场把画面裁歪。
            _padCandidateHits = 0;
            if (!PadCropped)
            {
                SetTouchPadding(0, 0);
            }
            else
            {
                // 已经裁着而这一帧形状不像手机 padding（多半是换成电影/画幅不同的内容）：
                // 维持现在的裁剪，把复测周期放回 300 帧，别每帧都白算。
                _padRecheckIn = 300;
            }

            return;
        }

        if (top == _padCandidateTop && bottom == _padCandidateBottom)
        {
            _padCandidateHits++;
        }
        else
        {
            _padCandidateTop = top;
            _padCandidateBottom = bottom;
            _padCandidateHits = 1;
        }

        // 已经在裁，而且新量的和现在用的差不多：维持原状，复测周期放回 300 帧。
        if (PadCropped
            && Math.Abs((top & ~1) - _padCropTop) <= 4
            && Math.Abs((bottom & ~1) - _padCropBottom) <= 4)
        {
            _padRecheckIn = 300;
            SetTouchPadding(0, 0);
            return;
        }

        if (_padCandidateHits < 3)
        {
            // 还没连续 3 帧量到同一个厚度：先不动画面，下一帧继续量（不能等 60/300 帧）。
            _padRecheckIn = 1;
            return;
        }

        if (!_cropEdges)
        {
            // OHELPER_CAST_CROP_EDGES=0：退回旧行为，只把厚度报给 UIBC，画面照旧带黑边。
            SetTouchPadding(top & ~1, bottom & ~1);
            return;
        }

        ApplyPadCrop(top, bottom);
    }

    /// <summary>横屏上下取景框已经作为裁剪生效。</summary>
    private bool PadCropped => _padCropTop > 0 || _padCropBottom > 0;

    /// <summary>
    /// 把横屏上下那条取景框黑带真的从画面里切掉：改 _cropT/_cropB 并让下一帧重建 sws，
    /// 窗口会按裁剪后的尺寸重新锁比例，黑带就不会再出现（用户 2026-12-14 的要求）。
    /// 裁掉之后触控坐标直接对应内容，UIBC 的 padding 要清 0。
    /// </summary>
    private void ApplyPadCrop(int top, int bottom)
    {
        _padCropTop = top & ~1;
        _padCropBottom = bottom & ~1;
        _cropT = _padCropTop;
        _cropB = _padCropBottom;
        _padRecheckIn = 300;    // 裁好之后回到低频复测

        // 本帧已经按旧几何发出去了，这里把输出尺寸清零，下一帧自然重建 sws 和 BGRA 缓冲。
        _outWidth = 0;
        _outHeight = 0;
        SetTouchPadding(0, 0);

        _log($"[CAST] 手机横屏上下取景框 上{_padCropTop}/下{_padCropBottom} 已裁掉，"
             + $"输出 {_width}×{_height - _cropT - _cropB}");
    }

    private static int ReadThreadCount()
    {
        var raw = Environment.GetEnvironmentVariable("OHELPER_CAST_DECODE_THREADS");
        if (int.TryParse(raw, out var value) && value > 0)
        {
            return Math.Clamp(value, 1, 16);
        }

        // 与 WinUI 一致：帧线程模式下 2~4 个线程就够（帧线程本身按帧切分，
        // 线程再多只是让解码器压更多帧、延迟更高，吞吐并不会涨）。
        // 机器核心多、想再压榨可以 OHELPER_CAST_DECODE_THREADS 显式给。
        return Math.Clamp(Environment.ProcessorCount, 2, 4);
    }

    /// <summary>
    /// 是否启「帧线程 + 切片线程」。默认开；<c>OHELPER_CAST_FRAMETHREADS=0</c> 退回纯切片线程
    /// （真机上出现花屏/卡帧时用来二分，和 WinUI 的 <c>cast-flags.txt: framethreads=0</c> 对应）。
    /// </summary>
    private static bool ReadFrameThreads()
    {
        var raw = Environment.GetEnvironmentVariable("OHELPER_CAST_FRAMETHREADS");
        return !(int.TryParse(raw, out var value) && value == 0);
    }

    private static bool ReadCropEdges()
    {
        var raw = Environment.GetEnvironmentVariable("OHELPER_CAST_CROP_EDGES");
        return !(int.TryParse(raw, out var value) && value == 0);
    }

    /// <summary>
    /// YUV → RGB 的色彩空间 / 量化范围对齐。
    ///
    /// <para>为什么必须显式设：<c>sws_getContext</c> **不读** <c>AVFrame</c> 里声明的
    /// <c>colorspace</c> / <c>color_range</c>，一律按 BT.601 + limited range 换算。
    /// 手机投屏是 1080p 的 BT.709，屏幕采集还常常是 full range ——
    /// 按默认值转出来就是「颜色不对」：红绿偏移、整体发灰或发白（用户 2026-12-14 反馈）。</para>
    ///
    /// <para>帧里没声明（很多手机编码器不写 VUI）就按分辨率猜：≥720 行用 BT.709，
    /// 这是通行做法。想看/覆盖实际取值：<c>OHELPER_CAST_COLOR_SPACE=601|709|2020</c>、
    /// <c>OHELPER_CAST_COLOR_RANGE=full|limited</c>，不设就是按帧声明自动判断。</para>
    /// </summary>
    private void ConfigureColorSpace(AVFrame* frame)
    {
        if (_sws == null)
        {
            return;
        }

        var space = _forceSpace ?? SpaceFromFrame(frame);
        var full = _forceFullRange ?? frame->color_range == AVColorRange.AVCOL_RANGE_JPEG;

        var key = (space << 8) | (full ? 1 : 0);
        if (key == _colorKey)
        {
            return;
        }

        var srcTable = ffmpeg.sws_getCoefficients(space);
        var dstTable = ffmpeg.sws_getCoefficients(ffmpeg.SWS_CS_ITU709);
        if (srcTable == null || dstTable == null)
        {
            return;
        }

        // AutoGen 把这个参数声明成 int[4] 的内联结构（int_array4），只能逐项拷。
        // 它的索引器只收 uint，而指针下标只收 int，所以两边各转一次。
        var inv = new int_array4();
        var tab = new int_array4();
        for (var i = 0; i < 4; i++)
        {
            inv[(uint)i] = srcTable[i];
            tab[(uint)i] = dstTable[i];
        }

        // brightness=0；contrast=1.0、saturation 默认 1.0（都是 16.16 定点，1.0 = 1<<16）。
        // 系数表这两个参数在 AutoGen 里是 `in`（不是 `ref`），传 `in` 才是原意。
        var ret = ffmpeg.sws_setColorspaceDetails(
            _sws, in inv, full ? 1 : 0, in tab, 1, 0, 1 << 16, _saturation);

        // 回读确认真的生效。FFmpeg 7+ 的 swscale 重写过一遍，个别后端会把这个老接口
        // 当空操作（返回 <0，或者设了但回读还是默认的 limited→full）——那种情况说明
        // 这条路走不通，得改用 sws_scale_frame 让 swscale 直接读帧上的 color_range/colorspace。
        int* invBack = null;
        int* tabBack = null;
        var srcRangeBack = -1;
        var dstRangeBack = -1;
        var brightnessBack = 0;
        var contrastBack = 0;
        var saturationBack = 0;
        ffmpeg.sws_getColorspaceDetails(_sws, &invBack, &srcRangeBack, &tabBack, &dstRangeBack,
            &brightnessBack, &contrastBack, &saturationBack);

        var wantSrcRange = full ? 1 : 0;

        // 只看 range 不够：手机流是 limited 时 srcRange 本来就要 0，就算整条设置被忽略
        // 回读也对得上。得比系数表 —— 709 和 601 的 Cr 系数差得很明显（1.793 vs 1.596）。
        var tableMatches = invBack != null;
        if (invBack != null)
        {
            for (var i = 0; i < 4; i++)
            {
                if (invBack[i] != srcTable[i])
                {
                    tableMatches = false;
                    break;
                }
            }
        }

        var applied = ret >= 0 && srcRangeBack == wantSrcRange && dstRangeBack == 1 && tableMatches;
        _colorKey = key;

        if (applied)
        {
            var text = $"[CAST] 颜色：{SpaceName(space)} / {(full ? "full" : "limited")} range"
                       + $"（帧声明 colorspace={(int)frame->colorspace} range={(int)frame->color_range}）"
                       + (_saturation != 1 << 16 ? $"，饱和度 x{_saturation / 65536.0:F2}" : string.Empty);

            // 手机没写 VUI 时我们是在猜，这条值得让默认日志级别（Warning）也看见。
            if ((int)frame->colorspace == (int)AVColorSpace.AVCOL_SPC_UNSPECIFIED)
            {
                _logWarn(text + "——手机没声明色彩空间，按分辨率猜的");
            }
            else
            {
                _log(text);
            }
        }
        else
        {
            _logWarn($"[CAST] 颜色设置没生效：sws_setColorspaceDetails={ret}，回读 srcRange={srcRangeBack} "
                     + $"dstRange={dstRangeBack} 系数匹配={tableMatches}（期望 {wantSrcRange}/1）"
                     + " —— 这个 FFmpeg 后端不吃老接口");
        }
    }

    private static int SpaceFromFrame(AVFrame* frame)
    {
        switch (frame->colorspace)
        {
            case AVColorSpace.AVCOL_SPC_BT709:
                return ffmpeg.SWS_CS_ITU709;
            case AVColorSpace.AVCOL_SPC_BT2020_NCL:
            case AVColorSpace.AVCOL_SPC_BT2020_CL:
                return ffmpeg.SWS_CS_BT2020;
            case AVColorSpace.AVCOL_SPC_BT470BG:
            case AVColorSpace.AVCOL_SPC_SMPTE170M:
                return ffmpeg.SWS_CS_ITU601;
            default:
                return frame->height >= 720 ? ffmpeg.SWS_CS_ITU709 : ffmpeg.SWS_CS_ITU601;
        }
    }

    private static string SpaceName(int space) => space switch
    {
        ffmpeg.SWS_CS_ITU709 => "BT.709",
        ffmpeg.SWS_CS_BT2020 => "BT.2020",
        _ => "BT.601",
    };

    private static int? ReadForceSpace()
    {
        var raw = Environment.GetEnvironmentVariable("OHELPER_CAST_COLOR_SPACE")?.Trim().ToLowerInvariant();
        return raw switch
        {
            "601" or "bt601" => ffmpeg.SWS_CS_ITU601,
            "709" or "bt709" => ffmpeg.SWS_CS_ITU709,
            "2020" or "bt2020" => ffmpeg.SWS_CS_BT2020,
            _ => null,
        };
    }

    private static bool? ReadForceFullRange()
    {
        var raw = Environment.GetEnvironmentVariable("OHELPER_CAST_COLOR_RANGE")?.Trim().ToLowerInvariant();
        return raw switch
        {
            "full" or "jpeg" or "pc" => true,
            "limited" or "mpeg" or "tv" => false,
            _ => null,
        };
    }

    /// <summary>
    /// 饱和度（16.16 定点）。手机屏常开「色彩增强 / 鲜艳」，投到 PC 上是标准 sRGB，
    /// 看着会偏淡；<c>OHELPER_CAST_SATURATION=1.1</c> 之类可以找回来（0.5~2.0，默认 1.0）。
    /// </summary>
    private static int ReadSaturation()
    {
        var raw = Environment.GetEnvironmentVariable("OHELPER_CAST_SATURATION");
        if (double.TryParse(raw, out var value) && value > 0.05)
        {
            return (int)(Math.Clamp(value, 0.5, 2.0) * (1 << 16));
        }

        return 1 << 16;
    }

    private void SetTouchPadding(int top, int bottom)
    {
        if (top == _padTop && bottom == _padBottom)
        {
            return;
        }

        _padTop = top;
        _padBottom = bottom;
        _onPadding?.Invoke(top, bottom);
    }

    private static bool IsDarkRow(byte* y, int stride, int row, int width, int dark)
    {
        if (row < 0)
        {
            return false;
        }

        var step = Math.Max(1, width / 64);
        var total = 0;
        var darkCount = 0;
        var baseIndex = row * stride;
        for (var col = 0; col < width; col += step)
        {
            total++;
            if (y[baseIndex + col] <= dark)
            {
                darkCount++;
            }
        }

        return total > 0 && darkCount * 10 >= total * 9;
    }

    /// <summary>
    /// 检测手机编码时补的 padding。严格照 WinUI 的默认 <c>cropedges=2</c>：
    /// **只裁竖屏帧左右、且要求左右基本对称；横屏一律不裁。**
    ///
    /// 横屏 1920×1080 里的黑边多半是片源画幅（4:3 老片、2.39:1 电影、播放器界面），
    /// 不是手机补的 padding。之前用“找亮画面框”的方式猜横屏黑边，暗场景会被误判成
    /// 黑边，把真正的画面裁掉一圈，用户看到的就是“裁剪多了”。
    /// </summary>
    private static (int Left, int Right, int Top, int Bottom) DetectPadding(
        AVFrame* frame, int width, int height)
    {
        if (frame->format is not (0 or 12 or 23 or 24))
        {
            return (0, 0, 0, 0);
        }

        // 横屏：片源画幅，不裁。窗口比例交给 CastWindow 的 Uniform 处理。
        if (height <= width)
        {
            return (0, 0, 0, 0);
        }

        var stride = frame->linesize[0];
        var y = (byte*)frame->data[0];
        if (stride <= 0 || y == null)
        {
            return (0, 0, 0, 0);
        }

        const int dark = 22;
        var maxX = width / 3;
        var left = 0;
        var right = 0;
        while (left < maxX && IsDarkColumn(y, stride, left, height, dark))
        {
            left++;
        }

        while (right < maxX && IsDarkColumn(y, stride, width - 1 - right, height, dark))
        {
            right++;
        }

        // 手机补的 padding 左右同宽；片源自己的单边黑边不能当 padding 裁。
        if (Math.Abs(left - right) > 2)
        {
            return (0, 0, 0, 0);
        }

        left &= ~1;
        right &= ~1;
        if ((width - left - right) * (long)height < width * (long)height / 2)
        {
            return (0, 0, 0, 0);
        }

        return (left, right, 0, 0);
    }

    private static bool IsDarkColumn(byte* y, int stride, int x, int height, int dark)
        => IsDarkColumnRange(y, stride, x, 0, height, dark);

    private static bool IsDarkColumnRange(byte* y, int stride, int x, int startRow, int endRow, int dark)
    {
        if (x < 0 || startRow < 0 || endRow <= startRow)
        {
            return false;
        }

        var step = Math.Max(1, (endRow - startRow) / 64);
        var total = 0;
        var darkCount = 0;
        for (var row = startRow; row < endRow; row += step)
        {
            total++;
            if (y[row * stride + x] <= dark)
            {
                darkCount++;
            }
        }

        return total > 0 && darkCount * 10 >= total * 9;
    }

    private void EnsureDecoder()
    {
        if (_ctx != null)
        {
            return;
        }

        try
        {
            var codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_H264);
            if (codec == null)
            {
                throw new InvalidOperationException("FFmpeg 没有 H.264 解码器");
            }

            _ctx = AllocCodecContext(codec);

            // 先尝试 D3D11VA 硬解；任何一步失败都只记一行警告，继续按原来的纯软解打开解码器。
            TryEnableHardware();

            var ret = ffmpeg.avcodec_open2(_ctx, codec, null);
            if (ret < 0 && _hwActive)
            {
                // 少数显卡/驱动会在打开阶段拒绝 D3D11VA 硬解：换一个干净的上下文重新按软解打开。
                _logWarn($"[CAST] D3D11VA 硬解打开失败（{ret}），回退软解重试");
                ReleaseDecoderCore();
                ReleaseHardwareAfterInitFailure();
                _ctx = AllocCodecContext(codec);
                ret = ffmpeg.avcodec_open2(_ctx, codec, null);
            }

            if (ret < 0)
            {
                throw new InvalidOperationException($"avcodec_open2={ret}");
            }

            _frame = ffmpeg.av_frame_alloc();
            _packet = ffmpeg.av_packet_alloc();
            if (_frame == null || _packet == null)
            {
                throw new InvalidOperationException("av_frame_alloc/av_packet_alloc 返回空");
            }
        }
        catch
        {
            ReleaseDecoderCore();
            if (_hwActive)
            {
                ReleaseHardwareAfterInitFailure();
            }

            throw;
        }
    }

    /// <summary>释放解码器本体；已交给 UI 的 D3D 渲染器和设备引用不在这里动。</summary>
    private void ReleaseDecoderCore()
    {
        if (_sws != null)
        {
            ffmpeg.sws_freeContext(_sws);
            _sws = null;
        }

        if (_probeFrame != null)
        {
            var probe = _probeFrame;
            _probeFrame = null;
            ffmpeg.av_frame_free(&probe);
        }

        if (_downloadFrame != null)
        {
            var download = _downloadFrame;
            _downloadFrame = null;
            ffmpeg.av_frame_free(&download);
        }

        if (_frame != null)
        {
            var frame = _frame;
            _frame = null;
            ffmpeg.av_frame_free(&frame);
        }

        if (_packet != null)
        {
            var packet = _packet;
            _packet = null;
            ffmpeg.av_packet_free(&packet);
        }

        if (_ctx != null)
        {
            var ctx = _ctx;
            _ctx = null;
            ffmpeg.avcodec_free_context(&ctx);
        }

        _bgra = null;
        _outWidth = 0;
        _outHeight = 0;
        _format = -1;
        _colorKey = -1;
        _hwColorKey = -1;
    }

    private void ReleaseHardwareAfterInitFailure()
    {
        _hwRenderer?.Dispose();
        _hwRenderer = null;
        if (_hwDevice != null)
        {
            var hwDevice = _hwDevice;
            _hwDevice = null;
            ffmpeg.av_buffer_unref(&hwDevice);
        }

        _hwActive = false;
    }

    private void SwitchToSoftwareAfterHardwareError()
    {
        // 解码线程不能立刻 Dispose 渲染器/设备：UI 线程可能还拿着上一帧的 CastHwFrame 在用。
        // 标记损坏后保留到 Dispose()（等解码线程退出）再释放。
        _hwRuntimeFallback = true;
        _hwActive = false;
        _hwRenderer?.MarkBroken("D3D11VA 硬解解码失败，已切换软解");
        ReleaseDecoderCore();
    }

    private AVCodecContext* AllocCodecContext(AVCodec* codec)
    {
        var ctx = ffmpeg.avcodec_alloc_context3(codec);
        if (ctx == null)
        {
            throw new InvalidOperationException("avcodec_alloc_context3 返回空");
        }

        ctx->pkt_timebase = new AVRational { num = 1, den = 90000 };
        ctx->thread_count = ReadThreadCount();

        // 和 WinUI 的 CastFfmpegPipeline 保持一致（2026-11-27 那份真机实测结论）：
        //   这台 OPPO 编出来的 H.264 是**单切片**码流，纯切片线程(slice)永远只有 1 个核在解，
        //   1080p60 一帧就要 ~8ms，正好吃掉 16.6ms 预算的一半，一有波动就掉帧。
        //   所以必须「帧线程 + 切片线程」(3)：libavcodec 按码流自己挑能用的那种。
        //   代价是解码器内部压 1~2 帧（≈16~32ms 延迟），相对于整条链路的端到端延迟可以忽略。
        ctx->thread_type = ReadFrameThreads()
            ? 3                                                    // FF_THREAD_FRAME | FF_THREAD_SLICE
            : ffmpeg.FF_THREAD_SLICE;
        ctx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        return ctx;
    }

    private void TryEnableHardware()
    {
        if (_onHwFrame is null || _hwRuntimeFallback)
        {
            return;
        }

        if (string.Equals(Environment.GetEnvironmentVariable("OHELPER_CAST_HW")?.Trim(), "0",
                StringComparison.Ordinal))
        {
            _log("[CAST] 已通过 OHELPER_CAST_HW=0 关闭硬解，使用软解");
            return;
        }

        // 视频处理器不支持自定义饱和度；用户显式调过饱和度时优先保持原来的颜色行为。
        if (_saturation != 1 << 16)
        {
            _log("[CAST] 设置了 OHELPER_CAST_SATURATION，D3D11VA 硬解无法应用饱和度，改用软解");
            return;
        }

        AVBufferRef* hw = null;
        CastD3DHwRenderer? renderer = null;
        try
        {
            var ret = ffmpeg.av_hwdevice_ctx_create(
                &hw, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, null, 0);
            if (ret < 0 || hw == null)
            {
                _logWarn($"[CAST] D3D11VA 设备创建失败（{ret}），使用软解");
                return;
            }

            var hwDevice = (AVHWDeviceContext*)hw->data;
            if (hwDevice == null || hwDevice->hwctx == null)
            {
                _logWarn("[CAST] D3D11VA 设备上下文为空，使用软解");
                return;
            }

            var d3d = (AVD3D11VADeviceContext*)hwDevice->hwctx;
            renderer = new CastD3DHwRenderer(
                (IntPtr)(void*)d3d->device,
                (IntPtr)(void*)d3d->device_context,
                (IntPtr)(void*)d3d->video_device,
                (IntPtr)(void*)d3d->video_context,
                d3d->@lock.Pointer,
                d3d->unlock.Pointer,
                (IntPtr)d3d->lock_ctx,
                _log,
                _logWarn);
            if (!renderer.Initialize())
            {
                renderer.Dispose();
                renderer = null;
                return;
            }

            _ctx->hw_device_ctx = ffmpeg.av_buffer_ref(hw);
            if (_ctx->hw_device_ctx == null)
            {
                _logWarn("[CAST] 绑定 D3D11VA 设备失败（av_buffer_ref 返回空），使用软解");
                renderer.Dispose();
                renderer = null;
                return;
            }

            _ctx->get_format = (AVCodecContext_get_format_func)GetFormatDelegate;

            // 硬解由 GPU 完成，1 个解码线程足够，也避免帧线程和硬件表面池互相等待。
            _ctx->thread_count = 1;
            _hwDevice = hw;
            hw = null;      // 所有权转给 _hwDevice，由 Dispose 释放
            _hwRenderer = renderer;
            _hwActive = true;
            _log("[CAST] 投屏解码：D3D11VA 硬解 + D3DImage（失败自动回退软解）");
        }
        catch (Exception ex)
        {
            _logWarn($"[CAST] 启用 D3D11VA 硬解异常（{ex.GetType().Name}: {ex.Message}），使用软解");
            renderer?.Dispose();
            _hwRenderer = null;
            _hwActive = false;
            if (_ctx != null && _ctx->hw_device_ctx != null)
            {
                var ctxHw = _ctx->hw_device_ctx;
                ffmpeg.av_buffer_unref(&ctxHw);
                _ctx->hw_device_ctx = null;
            }

            if (_hwDevice != null)
            {
                var deviceRef = _hwDevice;
                ffmpeg.av_buffer_unref(&deviceRef);
                _hwDevice = null;
            }
        }
        finally
        {
            if (hw != null)
            {
                ffmpeg.av_buffer_unref(&hw);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _queue.CompleteAdding();

        // 等解码线程退出；它可能正卡在 sws_scale / avcodec_receive_frame 里。
        _worker.Join(1500);
        if (_worker.IsAlive)
        {
            // 宁可漏掉这一块原生内存，也不能边用边 free（WinUI 版踩过这个闪退）。
            _log("[CAST] 解码线程未在 1.5s 内退出，跳过释放原生内存");
            return;
        }

        try
        {
            if (_sws != null)
            {
                ffmpeg.sws_freeContext(_sws);
                _sws = null;
            }

            if (_probeFrame != null)
            {
                var probe = _probeFrame;
                ffmpeg.av_frame_free(&probe);
                _probeFrame = null;
            }

            if (_downloadFrame != null)
            {
                var download = _downloadFrame;
                ffmpeg.av_frame_free(&download);
                _downloadFrame = null;
            }

            // 先放掉 D3D9/D3D11 共享表面和视频处理器，再断开 FFmpeg 的 D3D11 设备。
            _hwRenderer?.Dispose();
            _hwRenderer = null;

            if (_frame != null)
            {
                var frame = _frame;
                ffmpeg.av_frame_free(&frame);
                _frame = null;
            }

            if (_packet != null)
            {
                var packet = _packet;
                ffmpeg.av_packet_free(&packet);
                _packet = null;
            }

            if (_ctx != null)
            {
                var ctx = _ctx;
                ffmpeg.avcodec_free_context(&ctx);
                _ctx = null;
            }

            if (_hwDevice != null)
            {
                var hwDevice = _hwDevice;
                ffmpeg.av_buffer_unref(&hwDevice);
                _hwDevice = null;
            }

            // 一帧 BGRA 缓冲（1080p ≈ 8MB、2K ≈ 20MB）跟着解码器一起放掉，
            // 避免投屏停止后这份 LOH 还挂着等下一次投屏。
            _bgra = null;
        }
        catch (Exception ex)
        {
            _log($"[CAST] 释放解码器失败：{ex.Message}");
        }
    }

    private static bool EnsureNative()
    {
        lock (NativeLock)
        {
            if (_nativeReady)
            {
                return true;
            }

            foreach (var dir in CandidateDirectories())
            {
                if (!Directory.Exists(dir) || !File.Exists(Path.Combine(dir, "avcodec-62.dll")))
                {
                    continue;
                }

                try
                {
                    ffmpeg.RootPath = dir;
                    try
                    {
                        NativeLibrary.SetDllImportResolver(typeof(ffmpeg).Assembly, Resolve);
                    }
                    catch (InvalidOperationException)
                    {
                        // AutoGen 已经设过解析器。
                    }

                    if (ffmpeg.avcodec_version() == 0)
                    {
                        throw new InvalidOperationException("avcodec_version 返回 0");
                    }

                    _nativeReady = true;
                    _nativeError = null;
                    return true;
                }
                catch (Exception ex)
                {
                    _nativeError = $"{dir} → {ex.GetType().Name}: {ex.Message}";
                }
            }

            _nativeError ??= "没找到 avcodec-62.dll（third_party\\ffmpeg\\bin\\x64）";
            return false;
        }
    }

    private static IEnumerable<string> CandidateDirectories()
    {
        var baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "third_party", "ffmpeg", "bin", "x64");
        yield return Path.Combine(baseDir, "third_party", "ffmpeg", "bin");
        yield return baseDir;
    }

    private static IntPtr Resolve(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        var dir = ffmpeg.RootPath;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            dir = Path.Combine(AppContext.BaseDirectory, "third_party", "ffmpeg", "bin", "x64");
        }

        foreach (var name in new[] { libraryName, libraryName + ".dll" })
        {
            var full = Path.Combine(dir, name);
            if (File.Exists(full) && NativeLibrary.TryLoad(full, out var handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }
}
