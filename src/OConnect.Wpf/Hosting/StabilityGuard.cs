using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using OConnect.Core.Infrastructure;

namespace OConnect.Wpf.Hosting;

/// <summary>
/// 稳定性设施（对照 WinUI 的 HangWatchdog / NativeCrashGuard / HeapProbe）：
/// 抓未处理异常、看 UI 线程心跳、内存超线时修剪工作集。只记日志，不替用户做决定。
///
/// 这里的两条硬性原则：
/// 1. 未处理异常必须**限流**。async void 事件处理器出问题时 WPF 会把异常送回 Dispatcher，
///    如果每个异常都弹一个模态框，用户会连续点掉十几个框、界面等于卡死。
/// 2. 后台巡检必须能停。退出时留着死循环会让 OnExit 之后进程还被 Worker 拖住。
/// </summary>
public static class StabilityGuard
{
    /// <summary>同一个异常签名在这么长时间内只弹一次框，其余只记日志。</summary>
    private static readonly TimeSpan DialogThrottle = TimeSpan.FromMinutes(5);

    /// <summary>一次运行里最多弹这么多次崩溃框；超过后只记录，避免弹窗风暴。</summary>
    private const int MaxDialogsPerRun = 5;

    /// <summary>工作集超过这个量，并且 UI 空闲时才修剪，避免频繁抖动。</summary>
    private const long TrimThresholdBytes = 350L * 1024 * 1024;

    private static readonly ConcurrentDictionary<string, DateTimeOffset> LastDialogAt = new(StringComparer.Ordinal);

    private static long _heartbeat;
    private static long _maxLagMs;
    private static int _dialogCount;
    private static int _exceptionCount;
    private static volatile bool _running;
    private static LogService? _log;

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern int EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    public static void Start(LogService log)
    {
        if (_running)
        {
            return;
        }

        _log = log;
        _running = true;
        _heartbeat = Environment.TickCount64;

        Application.Current.DispatcherUnhandledException += (_, e) => HandleUiException(log, e);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            log.Exception("Crash", e.ExceptionObject as Exception, "非 UI 线程未处理异常");
            log.Flush();

            // 非 UI 线程异常在 .NET 里本来就会终止进程；这里直接硬退，
            // 避免 WER/运行时把进程留成“任务管理器里还在、0 线程”的残留。
            Environment.Exit(1);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            log.Warn("Crash", "未观察的任务异常：" + e.Exception.GetBaseException().Message);
            e.SetObserved();
        };

        var uiTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        uiTimer.Tick += (_, _) => Interlocked.Exchange(ref _heartbeat, Environment.TickCount64);
        uiTimer.Start();

        _ = Task.Run(() => WatchLoopAsync());
    }

    /// <summary>退出时调用：让后台巡检自己结束，不要和 OnExit 抢着跑。</summary>
    public static void Stop()
    {
        _running = false;
    }

    private static void HandleUiException(LogService log, DispatcherUnhandledExceptionEventArgs e)
    {
        // 这些异常是“点了按钮的那次操作失败”，不是进程级崩溃：记日志 + 最多提示一次。
        e.Handled = true;

        var exception = e.Exception;
        var count = Interlocked.Increment(ref _exceptionCount);
        log.Exception("Crash", exception, $"UI 线程未处理异常（第 {count} 次）");

        var signature = exception.GetType().FullName + "|" + FirstFrame(exception);
        var now = DateTimeOffset.Now;
        if (LastDialogAt.TryGetValue(signature, out var last) && now - last < DialogThrottle)
        {
            log.Debug("Crash", "同一异常在限流窗口内，跳过弹框");
            return;
        }

        LastDialogAt[signature] = now;

        if (Interlocked.Increment(ref _dialogCount) > MaxDialogsPerRun)
        {
            log.Warn("Crash", "本次运行已弹过崩溃提示，后续异常只记录日志");
            return;
        }

        try
        {
            MessageBox.Show(
                "这一步操作出错了，已经记进日志。\n\n" + exception.Message
                + "\n\n如果反复出现，先把日志发出来再继续操作。",
                "OConnect",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch
        {
            // 连弹框都失败时只能靠日志
        }
    }

    private static string FirstFrame(Exception exception)
    {
        var frame = exception.TargetSite;
        var type = frame?.DeclaringType?.FullName;
        return string.IsNullOrEmpty(type) ? "unknown" : type + "." + frame!.Name;
    }

    private static async Task WatchLoopAsync()
    {
        var lastHeapLog = DateTime.MinValue;
        var lastHangLog = DateTime.MinValue;
        var lastTrim = DateTime.MinValue;
        var hangCount = 0;

        while (_running)
        {
            try
            {
                await Task.Delay(5000).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            if (!_running)
            {
                break;
            }

            var lag = Environment.TickCount64 - Interlocked.Read(ref _heartbeat);
            if (lag > Interlocked.Read(ref _maxLagMs))
            {
                Interlocked.Exchange(ref _maxLagMs, lag);
            }

            if (lag > 8000 && DateTime.UtcNow - lastHangLog > TimeSpan.FromSeconds(30))
            {
                hangCount++;
                lastHangLog = DateTime.UtcNow;
                _log?.Warn("Hang",
                    $"UI 线程已 {lag / 1000.0:F1}s 没有心跳，可能卡住（累计 {hangCount} 次）");
            }

            if (DateTime.UtcNow - lastHeapLog > TimeSpan.FromMinutes(10))
            {
                lastHeapLog = DateTime.UtcNow;
                logHeap();
            }

            // 工作集超线：等 UI 空闲（队列里没活）再修剪，避免把正在渲染的页裁掉。
            if (DateTime.UtcNow - lastTrim > TimeSpan.FromMinutes(4))
            {
                lastTrim = DateTime.UtcNow;
                TrimIfIdle();
            }
        }
    }

    private static void logHeap()
    {
        try
        {
            var managed = GC.GetTotalMemory(false) / 1024 / 1024;
            var working = Environment.WorkingSet / 1024 / 1024;
            var gc = $"{GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}";
            _log?.Debug("Heap", $"托管堆 {managed} MB · 工作集 {working} MB · GC {gc}");
        }
        catch
        {
            // 统计失败不影响运行
        }
    }

    private static void TrimIfIdle()
    {
        if (Environment.WorkingSet < TrimThresholdBytes)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        // 只在 Dispatcher 空闲时修剪；忙的时候不做无意义的 Windows API 调用。
        try
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            var idle = false;
            var op = dispatcher.InvokeAsync(
                () => idle = true,
                DispatcherPriority.ApplicationIdle);

            // 别在 Dispatcher.Invoke 上无限等：UI 一直忙的话巡检线程也会被挂住。
            // 2 秒内没轮到空闲就放弃这一轮，下轮再说。
            if (op.Wait(TimeSpan.FromSeconds(2)) != DispatcherOperationStatus.Completed || !idle)
            {
                return;
            }

            var before = Environment.WorkingSet / 1024 / 1024;
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);

            if (EmptyWorkingSet(GetCurrentProcess()) == 0)
            {
                return;
            }

            var after = Environment.WorkingSet / 1024 / 1024;
            if (before - after >= 8)
            {
                _log?.Debug("Heap", $"空闲修剪工作集：{before} MB → {after} MB");
            }
        }
        catch
        {
            // 修剪失败（含退出时 Dispatcher 已关闭）不影响运行
        }
    }

    /// <summary>诊断页用：UI 线程观测到的最大卡顿。</summary>
    public static string Describe() =>
        $"心跳最大滞后 {Interlocked.Read(ref _maxLagMs) / 1000.0:F1}s · 未处理异常 {_exceptionCount} 次";
}
