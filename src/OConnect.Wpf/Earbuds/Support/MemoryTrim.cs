using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace OConnect.Wpf.Earbuds;

/// <summary>
/// 空闲内存回收：浮窗隐藏到托盘后，先做一次紧凑 GC，再让系统修剪工作集。
///
/// 只在窗口不可见时执行，避免用户正在操作时触发 GC / 页面换出造成卡顿。
/// 下次打开浮窗时用到的页面会按需重新调入，代价是首次显示略慢。
/// </summary>
internal static class MemoryTrim
{
    private static int _pending;
    private static int _deepPending;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimum, IntPtr maximum);

    /// <summary>延迟回收；重复调用只保留最后一次，避免频繁 GC。</summary>
    public static void Schedule(Func<bool>? canTrim = null, int delayMs = 3000)
    {
        if (Interlocked.Exchange(ref _pending, 1) == 1) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                if (canTrim is not null && !canTrim()) return;
                TrimNow(deep: false);
            }
            catch
            {
                // 回收失败不影响主流程
            }
            finally
            {
                Volatile.Write(ref _pending, 0);
            }
        });
    }

    /// <summary>
    /// 大块内存释放后的深度回收：预览窗/投屏窗关闭、相关窗口和缓冲引用已经断开时调用。
    /// 与普通 <see cref="Schedule"/> 不同，会真正触发两轮阻塞 GC、压缩大对象堆（LOH），
    /// 并等待终结器释放 WPF/WIC 原生位图，再修剪工作集；不是在内存仍被引用时把页面
    /// 压到页面文件。若仍处在其它预览/投屏窗口或主动调用方判定不便打扰时，会跳过本次。
    /// </summary>
    public static void ScheduleDeepRelease(Func<bool>? canTrim = null, int delayMs = 1000)
    {
        if (Interlocked.Exchange(ref _deepPending, 1) == 1) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                if (canTrim is not null && !canTrim()) return;
                TrimNow(deep: true);
            }
            catch
            {
                // 回收失败不影响主流程
            }
            finally
            {
                Volatile.Write(ref _deepPending, 0);
            }
        });
    }

    /// <summary>当前是否有指定类型的可见窗口（用于避免在预览/投屏进行中触发深度回收）。</summary>
    public static bool HasVisibleWindow<T>(Window? exclude = null) where T : Window
    {
        var app = Application.Current;
        if (app is null)
        {
            return false;
        }

        // 深度回收在后台线程执行；WPF 窗口属性必须在 UI 线程读，跨线程读 IsVisible 会抛异常。
        if (!app.Dispatcher.CheckAccess())
        {
            try
            {
                return app.Dispatcher.Invoke(() => HasVisibleWindowCore<T>(exclude));
            }
            catch
            {
                // 退出/Dispatcher 已关闭时按“没有活动窗口”处理，不影响清理。
                return false;
            }
        }

        return HasVisibleWindowCore<T>(exclude);
    }

    private static bool HasVisibleWindowCore<T>(Window? exclude) where T : Window
    {
        var app = Application.Current;
        if (app is null)
        {
            return false;
        }

        foreach (Window window in app.Windows)
        {
            if (!ReferenceEquals(window, exclude) && window is T && window.IsVisible)
            {
                return true;
            }
        }

        return false;
    }

    private static void TrimNow(bool deep)
    {
        try
        {
            if (deep)
            {
                // LOH 默认不压缩；不设置 CompactOnce 的话大 byte[]/位图留下的大对象段不会还回系统。
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            else
            {
                // 两轮：第一轮回收可回收对象，第二轮处理上一轮产生的终结器对象。
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Optimized, blocking: true, compacting: true);
            }
        }
        catch
        {
            // 忽略
        }

        try
        {
            // -1 / -1：让系统把当前进程尽可能多的页面移出工作集。
            // 仅在真正释放引用并 GC 后做，避免只把还活着的页压到页面文件。
            SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
        }
        catch
        {
            // 忽略
        }
    }
}


