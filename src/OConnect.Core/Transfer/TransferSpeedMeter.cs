using System.Diagnostics;

namespace OConnect.Core.Transfer;

/// <summary>
/// 官方 OShare 上传的速率采样器。
///
/// <para>[!] 2026-11-27 用户截图：投放卡显示「发送中 1/1」，速度位却是 <c>--</c>。
/// 旧 HTTP 上传在 <c>TransferManager</c> 里自己算速度；手机走官方 OShare 上传后，
/// 进度回调只更新了已传字节/总量，<see cref="Models.TransferTask.SpeedBytesPerSecond"/>
/// 一直是 0，<c>SpeedText</c> 就只能显示 <c>--</c>。这里按两次进度快照的差值算瞬时速度。</para>
/// </summary>
public sealed class TransferSpeedMeter
{
    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private TimeSpan _lastSampleAt = TimeSpan.Zero;
    private long _lastBytes;
    private double _lastSpeed;

    /// <summary>
    /// 传入本次累计已传字节，返回最近一个采样窗口的字节/秒。
    /// <para>调用方：官方 OShare 上传的 500ms 轮询回调（同一线程串行调用）。</para>
    /// </summary>
    public double Sample(long totalBytes)
    {
        var now = _watch.Elapsed;
        var seconds = (now - _lastSampleAt).TotalSeconds;

        // 首个回调可能只过了几十毫秒，先记基线，避免把启动抖动放大成假速度
        if (seconds < 0.2)
        {
            _lastSampleAt = now;
            _lastBytes = totalBytes;
            return _lastSpeed;
        }

        var delta = totalBytes - _lastBytes;
        if (delta >= 0)
        {
            _lastSpeed = delta / seconds;
        }

        _lastSampleAt = now;
        _lastBytes = totalBytes;
        return _lastSpeed;
    }
}
