using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using NAudio.Wave;

namespace OConnect.Wpf.Hosting;

/// <summary>
/// 手机通知的提示音。
///
/// <para>[!] 原来用的是 <c>MessageBeep(0x40)</c>（系统「星号」声音）。它读的是 Windows
/// 声音方案里的 <c>SystemAsterisk</c> 别名，很多机器上这一项是「(无)」，或者整套方案被
/// 精简/静音，于是「通知弹出来了但没声音」——用户视角就是提示音根本没做（2026-12-14 反馈
/// 「自绘通知要确保有音频」）。</para>
///
/// <para>现在自带一段 <c>Assets/notice.wav</c>（0.62 秒两声轻叮，44.1kHz/16bit/单声道，
/// 峰值 -7.5dBFS，不刺耳），编译进程序集，用 NAudio 播 —— 不用 <c>SoundPlayer</c> 是因为
/// 它**没有任何音量控制**，而这版要给用户一个 0–100 的音量滑杆。
/// 播放链路：内存里的 wav → <see cref="WaveFileReader"/> → <see cref="VolumeWaveProvider16"/>
/// （按采样乘系数，16bit 不会像 float 那样在低端设备上出问题）→ <see cref="WaveOutEvent"/>。</para>
///
/// <para>只有 dll / 设备彻底不可用时才退回 <c>MessageBeep</c>；静音（音量 0）是「什么都不播」，
/// 不是退回系统提示音 —— 用户把滑杆拉到 0 就是不想听。</para>
/// </summary>
internal static class NoticeChime
{
    /// <summary>连推十几条通知时不要变成机关枪：两次提示音至少隔这么久。</summary>
    private const int MinGapMs = 600;

    private static readonly object Gate = new();
    private static byte[]? _wav;
    private static bool _resourceFailed;
    private static long _lastPlayTicks = long.MinValue / 2;

    /// <summary>音量 0–100，由设置页直接改（<c>AppHost.NoticeVolume</c> 负责持久化）。0 = 静音。</summary>
    public static int Volume { get; set; } = 80;

    /// <summary>响一声。任意线程可调；失败静默（通知本身不能因为没声音就不弹）。</summary>
    public static void Play()
    {
        lock (Gate)
        {
            var now = Environment.TickCount64;
            if (now - _lastPlayTicks < MinGapMs)
            {
                return;
            }

            _lastPlayTicks = now;
            PlayCore();
        }
    }

    /// <summary>界面里试听（设置页勾选「提示音」、拖音量滑杆时调），不受节流限制。</summary>
    public static void Preview()
    {
        lock (Gate)
        {
            _lastPlayTicks = Environment.TickCount64;
            PlayCore();
        }
    }

    /// <summary>必须在 <see cref="Gate"/> 内调用。</summary>
    private static void PlayCore()
    {
        var volume = Math.Clamp(Volume, 0, 100);
        if (volume == 0)
        {
            return;                     // 静音：不播，也不退化成系统提示音
        }

        var wav = EnsureWav();
        if (wav is null)
        {
            FallbackBeep();
            return;
        }

        try
        {
            var reader = new WaveFileReader(new MemoryStream(wav, writable: false));
            var withVolume = new VolumeWaveProvider16(reader) { Volume = volume / 100f };
            var output = new WaveOutEvent { DesiredLatency = 120 };

            // PlaybackStopped 可能在别的线程回调，所以在回调里把两个对象都放掉；
            // 不 Dispose reader 会一直占着那块 wav 内存（每次提示音一份）。
            // VolumeWaveProvider16 只是 IWaveProvider 包装、没有 IDisposable，不用管它。
            output.PlaybackStopped += (_, _) =>
            {
                try { output.Dispose(); } catch { }
                try { reader.Dispose(); } catch { }
            };

            output.Init(withVolume);
            output.Play();
        }
        catch (Exception)
        {
            // 声卡被独占 / 驱动异常：这一次没声音，不影响下一次
            FallbackBeep();
        }
    }

    private static byte[]? EnsureWav()
    {
        if (_wav is not null || _resourceFailed)
        {
            return _wav;
        }

        try
        {
            var info = Application.GetResourceStream(new Uri("Assets/notice.wav", UriKind.Relative));
            if (info?.Stream is null)
            {
                _resourceFailed = true;
                return null;
            }

            using var stream = info.Stream;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            _wav = buffer.ToArray();    // 只读一次，之后每次提示音都从内存解
            return _wav;
        }
        catch (Exception)
        {
            _resourceFailed = true;
            return null;
        }
    }

    private static void FallbackBeep()
    {
        try
        {
            MessageBeep(0x00000040);
        }
        catch (Exception)
        {
            // 连兜底都失败也没办法了：通知照弹。
        }
    }

    [DllImport("user32.dll", EntryPoint = "MessageBeep")]
    private static extern bool MessageBeep(uint type);
}