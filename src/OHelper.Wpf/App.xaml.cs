using System.IO;
using System.Windows;
using System.Windows.Threading;
using OHelper.Core.Infrastructure;
using OHelper.Wpf.Hosting;
using OHelper.Wpf.Shell;
using OHelper.Wpf.Themes;

namespace OHelper.Wpf;

public partial class App : Application
{
    private static int _exitRequested;

    private AppHost? _host;
    private TrayService? _tray;
    private TrayService? _panelTray;
    private DispatcherTimer? _panelTrayTimer;
    private OHelper.Wpf.Interop.DragHotspotWatcher? _dropWatcher;
    private OHelper.Wpf.Views.SendDropWindow? _dropWindow;

    /// <summary>
    /// 开机自启写进注册表的命令行带 <c>--tray</c>：这一层只负责「本次启动不进主窗口」，
    /// 不改用户的 <c>StartMinimized</c> 设置 —— 否则开机一次就把用户手动关掉的「后台启动」又打开。
    /// 手动双击启动没有这个参数，仍按设置决定要不要显示窗口。
    /// </summary>
    private static bool LaunchedForTray()
    {
        var args = Environment.GetCommandLineArgs();
        for (var i = 1; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--tray", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 局域网 HTTP（LanLinkService）一直监听 0.0.0.0 且没有任何身份校验：
    /// 同一网段的任何设备都能浏览/下载/上传共享目录、读写剪贴板、读通知。
    /// 这里做一次性迁移把它默认关掉，之后用户在设置里自己决定。
    /// </summary>
    private static void EnsureLanHttpDefaultOff(AppHost host)
    {
        try
        {
            var configDir = OHelper.Core.Infrastructure.AppPaths.ConfigDirectory;
            Directory.CreateDirectory(configDir);

            var marker = Path.Combine(configDir, "lan-http-default-off-v1");
            if (File.Exists(marker))
            {
                return;
            }

            if (host.Settings.Current.AllowLanAccess)
            {
                host.Settings.Update(s => s.AllowLanAccess = false);
                host.Log.Info("App", "已默认关闭局域网 HTTP 访问（47600 不再监听，可在设置里重新打开）");
            }

            File.WriteAllText(marker, DateTimeOffset.Now.ToString("O"));
        }
        catch (Exception ex)
        {
            host.Log.Warn("App", "初始化“局域网访问默认关闭”失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 默认后台启动。只做一次迁移：把既有安装的 StartMinimized 打开，
    /// 之后由设置页的开关决定，不覆盖用户明确关掉的选择。
    /// </summary>
    private static void EnsureBackgroundStartDefault(AppHost host)
    {
        try
        {
            var configDir = OHelper.Core.Infrastructure.AppPaths.ConfigDirectory;
            Directory.CreateDirectory(configDir);

            var marker = Path.Combine(configDir, "start-hidden-default-v1");
            if (File.Exists(marker))
            {
                return;
            }

            if (!host.Settings.Current.StartMinimized)
            {
                host.Settings.Update(s => s.StartMinimized = true);
                host.Log.Info("App", "已把「启动时后台运行」设为默认（只挂托盘，不弹主窗口）");
            }

            File.WriteAllText(marker, DateTimeOffset.Now.ToString("O"));
        }
        catch (Exception ex)
        {
            host.Log.Warn("App", "初始化“后台启动”默认值失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 真正退出：先走 WPF 的 Shutdown（触发 OnExit 做托盘/服务/日志收尾），
    /// 再留一个硬兜底 —— 6 秒后还活着就直接 Environment.Exit。
    /// 托盘「退出」和菜单退出都走这里，避免“窗口没了、进程还在”。
    /// </summary>
    public static void ExitCompletely()
    {
        if (Interlocked.Exchange(ref _exitRequested, 1) != 0)
        {
            return;
        }

        var app = Application.Current;
        if (app is null)
        {
            Environment.Exit(0);
            return;
        }

        try
        {
            app.Shutdown();
        }
        catch
        {
            // Shutdown 自己失败也要硬退
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(6000).ConfigureAwait(false);
            Environment.Exit(0);
        });
    }

    /// <summary>单实例：同一个用户会话里只允许一个 OHelper，避免两个进程抢 10152/46999。</summary>
    private SingleInstanceService? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // --send <文件或目录>...：命令行快速发送（单实例转发 + 启动后自动入队上传）
        var hasQuickSendFlag = QuickSendArgs.HasFlag(e.Args);
        var quickSendPaths = QuickSendArgs.Parse(e.Args, out var invalidQuickSendPaths);

        if (hasQuickSendFlag && quickSendPaths.Count == 0)
        {
            var message = invalidQuickSendPaths.Count > 0
                ? "以下 --send 路径不存在或不可读取：" + string.Join("；", invalidQuickSendPaths)
                : "没有收到有效文件路径。用法：OHelper.exe --send <文件或目录>...";
            QuickSendError.Report(message, showMessageBox: true);
            Shutdown(2);
            return;
        }

        if (hasQuickSendFlag && invalidQuickSendPaths.Count > 0)
        {
            // 有一部分有效路径时继续发送，只在命令行提示被跳过的路径
            QuickSendError.TryWriteToConsole(
                "已跳过不存在或不可读取的路径：" + string.Join("；", invalidQuickSendPaths));
        }

        _singleInstance = new SingleInstanceService();
        if (!_singleInstance.IsFirst)
        {
            if (quickSendPaths.Count > 0)
            {
                // 已有实例在跑：把待发文件交给它入队上传，不唤出主窗口。
                if (!SingleInstanceService.NotifyFirstSend(quickSendPaths))
                {
                    QuickSendError.Report("OHelper 已经在运行，但快速发送请求没有送达，请稍后再试。", showMessageBox: true);
                    _singleInstance.Dispose();
                    _singleInstance = null;
                    Shutdown(1);
                    return;
                }
            }
            else
            {
                // 已有实例在跑：敲一下管道让它显示主窗口，然后自己退出。
                SingleInstanceService.NotifyFirst();
            }

            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown();
            return;
        }

        // Core 服务先装配（这一步只建对象，不起监听），再把界面拉起来。
        // 启动阶段的异常不会走 DispatcherUnhandledException，必须自己兜住，
        // 否则配置损坏/原生库缺失会表现成“双击没反应”。
        try
        {
            _host = AppHost.Initialize();
            StabilityGuard.Start(_host.Log);

            // 日志类型白名单真正生效：以前只写进 settings.json，从没 Apply 过，
            // 于是 ONet 每帧上万字符的十六进制照写，一天 8~9MB。默认空表 = 不再写 Info。
            _host.Log.Filter.Apply(_host.Settings.Current.LogSaveCategories);

            // 级别已经在 AppHost.Initialize 里落地（默认「只记错误」，见 LogLevelStore），
            // 这里再设一次是为了「用户刚在设置页改过」的场景也不被绕过。
            _host.Log.MinimumLevel = LogLevelStore.Load();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "启动失败：" + ex.Message
                + "\n\n可以先把 data\\config\\settings.json 改名后重启，排除配置损坏。",
                "OHelper",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown();
            return;
        }

        // 默认后台启动：只做一次迁移，之后尊重用户在设置里关掉的选择。
        EnsureBackgroundStartDefault(_host);

        // 默认关闭局域网 HTTP：这个端口没有任何身份校验，先关掉再谈功能。
        EnsureLanHttpDefaultOff(_host);

        // 主题先落地再建窗口：窗口的第一次渲染就用最终配色，不闪白底。
        ThemeManager.Apply(ThemeManager.ResolveDark(_host.Settings.Current.Theme));

        var shell = new ShellWindow();
        MainWindow = shell;

        // 默认后台启动：只把托盘图标挂上，主窗口不出现。
        // 托盘图标由后面的 TrayService 负责；用户点托盘/快捷面板/单实例唤回时走 ShowMain()。
        // 开机自启（命令行带 --tray）只对本次启动生效，不回写设置。
        if (!_host.Settings.Current.StartMinimized && !LaunchedForTray())
        {
            shell.Show();
        }
        else
        {
            _host.Log.Info("App", "后台启动：主窗口不显示，只挂托盘");
        }

        _singleInstance.StartListening(
            onActivate: () => Dispatcher.BeginInvoke(() =>
            {
                shell.ShowMain();
                shell.Activate();
            }),
            onSend: paths => Dispatcher.BeginInvoke(() => StartQuickSend(paths)));

        // 托盘：和原版一样挂两枚（uid=1 主程序 AppIcon，uid=2 快捷面板 PanelTray）。
        // 主托盘只负责主窗口/菜单；面板托盘左键开关面板，投屏中换蓝色图标。
        _tray = new TrayService(shell);
        _panelTray = new TrayService(shell, TrayKind.QuickPanel);
        _panelTrayTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _panelTrayTimer.Tick += (_, _) => _panelTray?.RefreshIcon();
        _panelTrayTimer.Start();

        shell.MinimizeToTray = _host.Settings.Current.MinimizeToTrayOnClose;
        shell.HiddenToTray += () => _tray?.ShowHideHint();
        // 系统通知这条路走托盘气泡：**不带**手机应用的 HICON，
        // 让 Windows 用自己的应用图标（NIIF_INFO）。之前带 NIIF_USER 自定义图标
        // 在 Win11 上会出现“调用成功但屏幕空白”，主线通知不能依赖这种不稳的通道。
        _host.BalloonPresenter = (title, body, _, nativeSound) => _tray?.ShowBalloon(title, body, 5000, null, nativeSound);

        // 真正的 Windows Toast 通道：注册成功就替代托盘气泡（Win11 也能进通知中心）；
        // 注册失败则保留上面的托盘气泡 / 自绘浮层兜底。
        WindowsToastNotice.Register(line => _host.Log.Info("Notice", line));

        // 监听类服务等首帧出来再起，避免启动卡一下。
        // 单个监听起不来（端口被占、权限不足）只影响对应功能，不能让整个程序起不来。
        try
        {
            _host.Start();
        }
        catch (Exception ex)
        {
            _host.Log.Exception("App", ex, "启动服务失败");
            MessageBox.Show(
                "连接服务没能启动：" + ex.Message
                + "\n\n程序可以继续用，但手机可能连不上。看日志 [App] / [LanLink] 的报错。",
                "OHelper",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        // 右下角拖放热点（移植 WinUI 的 DragHotspotWatcher + 投放窗）：
        // 从桌面/资源管理器按住左键拖到右下角，冒一张「松手就发到手机」的卡。
        StartDropHotspot();

        // --send 启动参数：等服务起来后自动等手机连上并入队上传。
        if (quickSendPaths.Count > 0)
        {
            _host.Log.Info("QuickSend", $"启动参数快速发送：{quickSendPaths.Count} 个文件");
            StartQuickSend(quickSendPaths);
        }
    }

    /// <summary>
    /// 挂拖放热点。探子只负责「按住左键进了右下角热点」，是不是文件由投放窗的 OLE DragEnter 判定。
    /// </summary>
    private void StartDropHotspot()
    {
        try
        {
            _dropWatcher = new OHelper.Wpf.Interop.DragHotspotWatcher();

            _dropWatcher.DragNearHotspot += (_, _) =>
            {
                // 没连手机就别冒泡：拖上去了也发不出去
                if (ResolveDropDevice() is null)
                {
                    return;
                }

                // 粗筛：只有从资源管理器/桌面拖出来的才弹，拖窗口、选文字不该叫出来
                if (!_dropWatcher!.LooksLikeFileSourceAtDown())
                {
                    return;
                }

                Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        EnsureSendDropWindow().Probe("发送到手机 Download/Share");
                    }
                    catch (Exception ex)
                    {
                        _host.Log.Exception("Drop", ex, "弹出投放窗失败");
                    }
                });
            };

            _dropWatcher.DragEnded += (_, _) =>
            {
                try
                {
                    _dropWindow?.DismissSoon();
                }
                catch
                {
                    // 收起失败无所谓，下次 Probe 还会重摆
                }
            };

            _dropWatcher.Start(Dispatcher);
            _host.Log.Info("Drop", "任务栏拖放热点已挂上（左键拖到右下角会弹投放窗）");

            // 先建实例并订阅 FilesDropped：托盘菜单叫出来的窗口也要能真正发文件
            _ = EnsureSendDropWindow();
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Drop", ex, "挂拖放热点失败（拖拽投放不可用）");
        }
    }

    private OHelper.Wpf.Views.SendDropWindow EnsureSendDropWindow()
    {
        if (_dropWindow is null)
        {
            _dropWindow = OHelper.Wpf.Views.SendDropWindow.Ensure();
            _dropWindow.FilesDropped += OnSendFilesDropped;
        }

        return _dropWindow;
    }

    /// <summary>投放展开时的目标设备：DataBus 会话那台优先（上传本来就靠 46999 会话）。</summary>
    private OHelper.Core.Models.DeviceInfo? ResolveDropDevice()
    {
        var peerIp = _host.DataBus.PeerIp;
        var all = _host.Devices.All;

        if (!string.IsNullOrEmpty(peerIp))
        {
            var byIp = all.FirstOrDefault(d => d.IsPhone && d.Address == peerIp);
            if (byIp is not null)
            {
                return byIp;
            }
        }

        return all.FirstOrDefault(d => d.IsConnected) ?? all.FirstOrDefault(d => d.IsPhone);
    }

    /// <summary>投放窗放下的文件：挨个进上传队列，目标 = 手机 Download/Share。</summary>
    private void OnSendFilesDropped(IReadOnlyList<string> paths)
    {
        var device = ResolveDropDevice();
        if (device is null)
        {
            _dropWindow?.ShowResult("手机没连上，发不了");
            return;
        }

        _host.Log.Info("Drop", $"投放目标：{LogSensitive.Text(device.DisplayName)}（{LogSensitive.Text(device.Address)}），文件 {paths.Count} 个");

        var tasks = new List<OHelper.Core.Models.TransferTask>();
        foreach (var path in paths)
        {
            try
            {
                tasks.Add(_host.Transfers.EnqueueUpload(device, path, "/storage/emulated/0/Download/Share"));
            }
            catch (Exception ex)
            {
                _host.Log.Exception("Drop", ex, $"加入上传队列失败：{path}");
            }
        }

        if (tasks.Count == 0)
        {
            _dropWindow?.ShowResult("没有可发送的文件");
            return;
        }

        _dropWindow?.TrackTasks(tasks.Select(t => t.Id).ToArray());
    }

    /// <summary>
    /// 快速发送：等一台已连接的手机出现（最多 30 秒），然后把文件放进上传队列。
    /// 来源可以是 <c>--send</c> 启动参数，也可以是已有实例经单实例管道转来的发送请求。
    /// </summary>
    private void StartQuickSend(IReadOnlyList<string> paths)
    {
        if (_host is null || paths.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            var device = await WaitForConnectedPhoneAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            try
            {
                if (device is null)
                {
                    Dispatcher.Invoke(() =>
                    {
                        const string message = "30 秒内没有已连接的手机，快速发送已取消";
                        _host?.Log.Warn("QuickSend", $"等待已连接手机超时，未发送 {paths.Count} 个文件");
                        QuickSendError.TryWriteToConsole(message);
                        _tray?.ShowBalloon("OHelper", message, 5000);
                    });
                    return;
                }

                Dispatcher.Invoke(() =>
                {
                    _host?.Log.Info("QuickSend", $"手机已连接，开始发送 {paths.Count} 个文件");

                    // 先把右下角投放窗摆出来，TrackTasks 的进度和取消按钮才看得见
                    try
                    {
                        EnsureSendDropWindow().Present("发送到手机 Download/Share");
                    }
                    catch (Exception ex)
                    {
                        _host?.Log.Exception("QuickSend", ex, "显示发送进度窗失败");
                    }

                    OnSendFilesDropped(paths);
                });
            }
            catch (Exception ex)
            {
                // 应用退出、Dispatcher 关闭时不把异常抛到线程池
                _host?.Log.Debug("QuickSend", "快速发送界面调度失败：" + ex.Message);
            }
        });
    }

    /// <summary>轮询等待一台「已连接」的手机；DataBus 会话对应的那台优先。</summary>
    private async Task<OHelper.Core.Models.DeviceInfo?> WaitForConnectedPhoneAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var device = Dispatcher.Invoke(
                    new Func<OHelper.Core.Models.DeviceInfo?>(ResolveConnectedPhone));
                if (device is not null)
                {
                    return device;
                }
            }
            catch
            {
                // 应用关闭/Dispatcher 停止时不再等待
                return null;
            }

            await Task.Delay(500).ConfigureAwait(false);
        }

        return null;
    }

    private OHelper.Core.Models.DeviceInfo? ResolveConnectedPhone()
    {
        if (_host is null)
        {
            return null;
        }

        var peerIp = _host.DataBus.PeerIp;
        var all = _host.Devices.All;

        if (!string.IsNullOrEmpty(peerIp))
        {
            var byIp = all.FirstOrDefault(d => d.IsPhone && d.IsConnected && d.Address == peerIp);
            if (byIp is not null)
            {
                return byIp;
            }
        }

        return all.FirstOrDefault(d => d.IsPhone && d.IsConnected);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _singleInstance?.Dispose();
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            _panelTrayTimer?.Stop();
            _panelTrayTimer = null;
            _panelTray?.Dispose();
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            _tray?.Dispose();
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            _host?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(4));
        }
        catch
        {
            // 退出路径不抛
        }

        // 巡检循环最后停：前面收服务时还可能产生需要记录的日志。
        try
        {
            StabilityGuard.Stop();
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            _dropWatcher?.Stop();
            _dropWatcher = null;
            _dropWindow?.Close();
            _dropWindow = null;
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            base.OnExit(e);
        }
        finally
        {
            // 兜底：OnExit 之后不再允许任何后台线程把进程留住。
            Environment.Exit(0);
        }
    }
}
