using Concentus;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using OConnect.Core.Infrastructure;

namespace OConnect.Wpf.Hosting;

/// <summary>
/// 投屏声音：Opus 包 -> PCM -> NAudio 输出。
///
/// <para>和 WinUI 版 <c>CastAudioPlayer</c> 保持同一套思路：手机端是 48kHz 双声道 Opus，
/// 先解成 s16 PCM，再进一个受控深度的缓冲；缓冲攒到目标深度才开播，避免一开始就断音。</para>
///
/// <para>[!] 音频延迟 = 起播深度 + 输出端延迟，这部分完全是「声音比画面慢多少」。
/// 2026-12-14 用户反馈「音频滞后」：原来是 80ms 起播 + 90ms 输出 ≈ 170ms，
/// 再叠上偶尔堆积的抖动就明显慢半拍。现在收到 40ms 起播 + 20ms WASAPI（失败时退回 45ms WaveOut），
/// 并且加了「缓冲涨到 起播深度+120ms 以上就丢掉多余部分」的追帧逻辑 ——
/// 网络一抖缓冲就只涨不落，靠这个把它拉回来。</para>
///
/// <para>输出端首选 WASAPI 共享模式 + 事件驱动：WinUI 版用的是 <c>AudioGraph</c> 的
/// MinimumLatency 量子，WPF 里没有 WinRT 投影，NAudio 的 WASAPI 是最接近的一档 ——
/// 输出延迟 45ms→20ms，而且事件驱动比 winmm 的周期轮询稳，爆音/断续少。
/// 建不起来（设备不支持这种格式、被独占等）就自动退回 WaveOutEvent。</para>
///
/// <para>不用 MediaPlayer / MediaFoundation：那条路自带几百毫秒预卷，音画会明显对不上。</para>
/// </summary>
public sealed class CastAudioPlayer : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int MaxFrameSamples = SampleRate * 120 / 1000;

    /// <summary>缓冲超过「起播深度 + 这个余量」就算落后，开始丢。</summary>
    private const int CatchUpSlackMs = 120;

    /// <summary>WaveOutEvent 回退时的总输出延迟（ms）。</summary>
    private const int OutLatencyMs = 45;

    /// <summary>WASAPI 共享模式的缓冲长度（ms）——事件驱动下这就是真实输出延迟的量级。</summary>
    private const int WasapiLatencyMs = 20;

    private readonly LogService _log;
    private readonly IOpusDecoder _decoder;
    private readonly short[] _decodeBuffer = new short[MaxFrameSamples * Channels];
    private readonly BufferedWaveProvider _buffer;
    private readonly IWavePlayer _output;
    private readonly object _gate = new();
    private readonly int _startDepthMs;
    private readonly byte[] _discard = new byte[16 * 1024];

    // 一帧 Opus 解出来的 PCM 直接进 _buffer（AddSamples 会立刻拷走），
    // 所以这块缓冲可以一直复用：以前每包 new byte[]，50 包/秒 的短命分配全是 GC 压力。
    private readonly byte[] _pcm = new byte[MaxFrameSamples * Channels * sizeof(short)];

    private long _packets;
    private long _decodedBlocks;
    private long _decodeErrors;
    private long _catchUps;
    private long _lastCatchUpTicks;
    private bool _started;
    private bool _failed;
    private bool _disposed;

    public CastAudioPlayer(LogService log)
    {
        _log = log;
        _startDepthMs = ReadStartDepthMs();
        _decoder = OpusCodecFactory.CreateDecoder(SampleRate, Channels);

        _buffer = new BufferedWaveProvider(new WaveFormat(SampleRate, 16, Channels))
        {
            // 留一点余量给网络抖动；真正决定延迟的是“攒到 _startDepthMs 才开播”。
            BufferDuration = TimeSpan.FromMilliseconds(300),
            DiscardOnBufferOverflow = true,

            // 欠载时补静音而不是让 Read 返回 0：返回 0 会让输出端当成「流结束」，
            // 表现为一声爆音/一小段卡顿，而不是安静的空白。
            ReadFully = true,
        };

        _output = CreateOutput(_buffer, warn => _log.Warn("Cast", warn), out var mode);
        _log.Info("Cast", $"[AUDIO] 输出已建立：48kHz/16bit/双声道，{mode}，起播缓冲 {_startDepthMs}ms");
    }

    /// <summary>
    /// 建输出端：先试 WASAPI（共享 + 事件驱动，20ms），失败退回 WaveOutEvent（45ms）。
    ///
    /// <para>必须先 Play/Pause 试一次再定论：<see cref="WasapiOut"/> 的部分初始化是懒的，
    /// 只调 <c>Init</c> 时格式不支持不会报错，等到第一次真播才抛 —— 那时候投屏已经在走了，
    /// 就只能「没有声音」。所以这里先冒烟播一下，有问题当场退回。</para>
    /// </summary>
    private static IWavePlayer CreateOutput(BufferedWaveProvider buffer, Action<string> warn, out string mode)
    {
        WasapiOut? wasapi = null;
        try
        {
            wasapi = new WasapiOut(AudioClientShareMode.Shared, true, WasapiLatencyMs);
            wasapi.Init(buffer);
            wasapi.Play();
            wasapi.Pause();
            mode = $"WASAPI 共享/事件驱动 {WasapiLatencyMs}ms";
            return wasapi;
        }
        catch (Exception ex)
        {
            warn($"[AUDIO] WASAPI 输出建不起来（{ex.GetType().Name} {ex.Message}），退回 WaveOut {OutLatencyMs}ms");

            // 冒烟播失败的那个实例要显式释放：它可能已经拿住了一个 audio client 句柄，
            // 不 Dispose 就一直是「被占用」，下次开投屏更容易建不起来。
            try
            {
                wasapi?.Stop();
                wasapi?.Dispose();
            }
            catch
            {
                // 已经坏掉的实例，释放失败也不影响回退
            }
        }

        // DesiredLatency 是 WaveOutEvent 的总延迟（内部按缓冲数均分）。
        // 45ms / 2 个缓冲：单块 22.5ms，仍在 winmm 一个周期（≈10ms）之上，不会爆音。
        var wave = new WaveOutEvent
        {
            DesiredLatency = OutLatencyMs,
            NumberOfBuffers = 2,
        };
        wave.Init(buffer);
        mode = $"WaveOut {OutLatencyMs}ms";
        return wave;
    }

    /// <summary>收到一个 Opus 包（RTP 线程，不能阻塞）。</summary>
    public void OnOpusPacket(byte[] opus, uint rtpTimestamp)
    {
        if (_disposed || _failed || opus is null || opus.Length == 0)
        {
            return;
        }

        int frames;
        try
        {
            frames = _decoder.Decode(opus, _decodeBuffer, MaxFrameSamples, false);
        }
        catch (Exception ex)
        {
            _decodeErrors++;
            if (_decodeErrors <= 3 || _decodeErrors % 200 == 0)
            {
                _log.Warn("Cast", $"[AUDIO] Opus 解码失败（第 {_decodeErrors} 次，{opus.Length}B）：{ex.GetType().Name} {ex.Message}");
            }

            return;
        }

        _packets++;
        if (frames <= 0)
        {
            // DTX 静音包：不含样本，RTP 时间戳会前进，但不需要补静音。
            return;
        }

        var byteCount = frames * Channels * sizeof(short);
        if (byteCount > _pcm.Length)
        {
            return;     // 异常大的帧：宁可丢，也不越界
        }

        Buffer.BlockCopy(_decodeBuffer, 0, _pcm, 0, byteCount);

        try
        {
            lock (_gate)
            {
                if (_disposed || _failed)
                {
                    return;
                }

                _buffer.AddSamples(_pcm, 0, byteCount);
                _decodedBlocks++;

                if (!_started && _buffer.BufferedDuration.TotalMilliseconds >= _startDepthMs)
                {
                    _started = true;
                    _output.Play();
                    _log.Info("Cast", $"[AUDIO] 起播，缓冲 {_buffer.BufferedDuration.TotalMilliseconds:F0}ms");
                }
                else if (_started)
                {
                    CatchUpIfLate();
                }
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            _log.Error("Cast", $"[AUDIO] 音频输出失败：{ex.GetType().Name} {ex.Message} —— 画面继续，本次投屏没有声音");
        }
    }

    /// <summary>
    /// 缓冲只涨不落 = 声音在慢慢落后。超过「起播深度 + 120ms」就把多出来的样本丢掉，
    /// 让它回到目标深度（音画对齐靠的是「音频总延迟固定且尽量小」，不是靠攒）。
    ///
    /// <para>丢的是**最旧**的样本：BufferedWaveProvider.Read 就是按播放顺序取出并丢弃，
    /// 所以这里相当于「跳过一小段」，听感是一声极短的咔哒，比一直慢半拍好。</para>
    /// </summary>
    private void CatchUpIfLate()
    {
        var targetMs = _startDepthMs + CatchUpSlackMs;
        if (_buffer.BufferedDuration.TotalMilliseconds <= targetMs)
        {
            return;
        }

        // 一次抖动的余波不要连着裁好几刀，250ms 内只裁一次。
        var now = Environment.TickCount64;
        if (now - _lastCatchUpTicks < 250)
        {
            return;
        }

        _lastCatchUpTicks = now;

        var keepBytes = (int)(targetMs / 1000.0 * SampleRate * Channels * sizeof(short));
        var dropBytes = _buffer.BufferedBytes - keepBytes;
        var dropped = 0;
        while (dropBytes > 0)
        {
            var n = _buffer.Read(_discard, 0, Math.Min(_discard.Length, dropBytes));
            if (n <= 0)
            {
                break;
            }

            dropBytes -= n;
            dropped += n;
        }

        if (dropped <= 0)
        {
            return;
        }

        _catchUps++;
        if (_catchUps <= 3 || _catchUps % 50 == 0)
        {
            _log.Debug("Cast", $"[AUDIO] 追帧：缓冲超过 {targetMs}ms，丢掉 {dropped * 1000 / (SampleRate * Channels * sizeof(short))}ms（第 {_catchUps} 次）");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _output.Stop();
            }
            catch
            {
                // 设备已经没了：退出路径不抛
            }

            try
            {
                _output.Dispose();
            }
            catch
            {
                // 同上
            }

            _buffer.ClearBuffer();
        }

        _log.Info("Cast", $"[AUDIO] 输出已停止（收到 {_packets} 包，解出 {_decodedBlocks} 块，解码失败 {_decodeErrors} 次，追帧 {_catchUps} 次）");
    }

    private static int ReadStartDepthMs()
    {
        var raw = Environment.GetEnvironmentVariable("OCONNECT_CAST_AUDIO_DELAY");
        if (int.TryParse(raw, out var value))
        {
            return Math.Clamp(value, 20, 600);
        }

        return 40;
    }
}
