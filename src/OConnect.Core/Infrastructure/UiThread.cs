namespace OConnect.Core.Infrastructure;

/// <summary>
/// UI 线程调度开关。Core 里的集合（通知、传输任务）会被后台线程改动，
/// 而 WinUI 的 ObservableCollection 必须在 UI 线程变动，所以由 App 启动时注入一个派发器。
/// 未注入时直接在当前线程执行（便于单元测试/控制台调试）。
/// </summary>
public static class UiThread
{
    private static Action<Action>? _dispatcher;

    public static void SetDispatcher(Action<Action> dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public static void Post(Action action)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null)
        {
            action();
            return;
        }

        // [!] DispatcherQueue.TryEnqueue 失败时是返回 false，不会抛异常 —— 下面的 catch
        //     拦不到「队列已停收」，Post 不能当成「保证执行」。退出这类关键路径不要只靠它，
        //     否则回调会被静默丢掉（2026-11-27 托盘退出后进程不退就是这个坑）。
        try
        {
            dispatcher(action);
        }
        catch
        {
            // 派发失败（例如窗口已关闭）时退化为直接执行，避免后台任务卡死
            action();
        }
    }
}
