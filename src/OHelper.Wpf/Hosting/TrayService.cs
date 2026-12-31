using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using OHelper.Wpf.Interop;
using OHelper.Wpf.Shell;

namespace OHelper.Wpf.Hosting;

public enum TrayKind
{
    /// <summary>主程序托盘：AppIcon，左键主窗口，右键完整菜单。</summary>
    Main,

    /// <summary>快捷面板托盘：PanelTray 白/黑/蓝，左键开关面板，右键只有「显示主窗口 / 退出」。</summary>
    QuickPanel,
}

/// <summary>
/// 托盘图标。照 WinUI 原版和 TwsController：自建隐藏消息窗 + Shell_NotifyIcon。
///
/// 原版有**两枚**托盘图标（同一个进程、不同 uID）：
///   uid=1 主程序 AppIcon；uid=2 快捷面板 PanelTray（白/黑/蓝）。
/// </summary>
public sealed class TrayService : IDisposable
{
    private readonly TrayKind _kind;
    private readonly uint _uid;
    private readonly string _tooltip;
    private readonly ShellWindow _shell;
    private readonly TrayMessageWindow _window;
    private IntPtr _hicon;
    private string? _iconPath;
    private bool _added;
    private bool _hideHintShown;
    private System.Threading.Timer? _balloonClearTimer;
    private bool _disposed;
    private ContextMenu? _menu;

    /// <summary>
    /// 菜单打开期间的「点外面就收起」探子。
    ///
    /// 早先用的是 WH_MOUSE_LL 全局低级鼠标钩子，问题是它跑在 UI 线程的消息循环上：
    /// 点下鼠标后 Windows 要等钩子回调返回才把点击投给窗口，UI 线程一忙（弹层渲染、
    /// 面板动画），菜单就要等到下一轮空闲才关 —— 用户看到的就是「关闭不及时」。
    /// 改成开菜单期间起一个 40ms 的 DispatcherTimer 轮询「按键刚按下 + 光标在菜单外」，
    /// 不进全局钩子链，不再拖慢系统输入，收起延迟也被 40ms 封顶。
    /// </summary>
    private DispatcherTimer? _menuWatch;
    private long _menuWatchStartedAt;
    private bool _menuWatchSawPress;

    private readonly Dictionary<string, IntPtr> _balloonIcons = new(StringComparer.Ordinal);

    /// <summary>双击快捷面板图标后，吞掉紧跟的那次 LeftClick（否则面板一开一关）。</summary>
    private bool _swallowNextLeftClick;

    private const int VkLeftButton = 0x01;
    private const int VkRightButton = 0x02;
    private const int VkMiddleButton = 0x04;

    public TrayService(ShellWindow shell, TrayKind kind = TrayKind.Main)
    {
        _shell = shell;
        _kind = kind;
        _uid = kind == TrayKind.Main ? 1u : 2u;
        _tooltip = kind == TrayKind.Main ? "OHelper" : "快捷面板";

        _window = new TrayMessageWindow(TrayNative.WM_TRAYICON, _uid);
        _window.LeftClick += () => InvokeOnUi(() =>
        {
            if (_kind == TrayKind.Main)
            {
                _shell.ShowMain();
                return;
            }

            // 双击的第二次 LBUTTONUP 紧跟在 WM_LBUTTONDBLCLK 之后：吞掉它，
            // 否则「双击快捷面板」= 开面板 + 关面板，用户看到的是面板一闪（2026-12-15）。
            if (_swallowNextLeftClick)
            {
                _swallowNextLeftClick = false;
                return;
            }

            _shell.ToggleQuickPanel();
        });

        // 双击：主程序图标仍然是「打开主窗口」；快捷面板图标**不打开主窗口**
        //（用户明确要求），只把紧随其后的那次 LeftClick 吞掉，效果等同单击。
        _window.DoubleClick += () => InvokeOnUi(() =>
        {
            if (_kind == TrayKind.Main)
            {
                _shell.ShowMain();
            }
            else
            {
                _swallowNextLeftClick = true;
            }
        });
        _window.RightClick += ShowMenu;
        _window.TaskbarCreated += Remount;
        _window.SessionChanged += code =>
        {
            if (code == TrayNative.WTS_SESSION_UNLOCK)
            {
                Remount();   // 解锁后 Explorer 会重建通知区域，旧图标会消失
            }
        };

        if (!_window.Start())
        {
            AppHost.Current.Log.Warn("Tray", $"托盘消息窗创建失败（uid={_uid}）");
            return;
        }

        RefreshIcon();
        Add();
    }

    public bool IsVisible => _added;

    /// <summary>
    /// 收进托盘提示：只提示一次，之后永久不再提示。
    /// 状态写进 WPF 专用配置文件 data/config/tray-hint.json（Core 的 settings.json 与 WinUI 共用，不能塞 WPF 字段）。
    /// </summary>
    public void ShowHideHint()
    {
        if (_kind != TrayKind.Main || _hideHintShown)
        {
            return;
        }

        // 先置位，连续 HiddenToTray 或写配置失败时本次也不再重复。
        _hideHintShown = true;

        if (ReadTrayHintShown())
        {
            return;
        }

        // 兼容上一版留下的纯标记文件：已经提示过就只迁移，不再补弹。
        var legacyMarker = Path.Combine(
            OHelper.Core.Infrastructure.AppPaths.ConfigDirectory,
            "tray-hide-hint-once");
        if (File.Exists(legacyMarker))
        {
            if (WriteTrayHintShown())
            {
                try
                {
                    File.Delete(legacyMarker);
                }
                catch
                {
                    // 旧 marker 删不掉不影响新配置判重。
                }
            }

            return;
        }

        WriteTrayHintShown();
        ShowBalloon("OHelper 还在后台运行", "左键点托盘图标打开主窗口；右键菜单里可以退出。", 3000);
    }

    private sealed class TrayHintState
    {
        public bool TrayHideHintShown { get; set; }
    }

    private static string TrayHintFile => Path.Combine(
        OHelper.Core.Infrastructure.AppPaths.ConfigDirectory,
        "tray-hint.json");

    private static bool ReadTrayHintShown()
    {
        try
        {
            if (!File.Exists(TrayHintFile))
            {
                return false;
            }

            var state = JsonSerializer.Deserialize<TrayHintState>(File.ReadAllText(TrayHintFile));
            return state?.TrayHideHintShown == true;
        }
        catch (Exception ex)
        {
            AppHost.Current?.Log.Debug("Tray", "读 tray-hint.json 失败：" + ex.Message);
            return false;
        }
    }

    private static bool WriteTrayHintShown()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TrayHintFile)!);
            File.WriteAllText(
                TrayHintFile,
                JsonSerializer.Serialize(new TrayHintState { TrayHideHintShown = true }));
            return true;
        }
        catch (Exception ex)
        {
            AppHost.Current?.Log.Debug("Tray", "写 tray-hint.json 失败：" + ex.Message);
            return false;
        }
    }

    public void ShowBalloon(string title, string text, int milliseconds = 3000, byte[]? iconBytes = null, bool nativeSound = false)
    {
        if (!_added)
        {
            return;
        }

        var data = BuildData();
        data.uFlags = TrayNative.NIF_INFO;

        var balloonIcon = iconBytes is { Length: > 0 } ? GetBalloonIcon(iconBytes) : IntPtr.Zero;
        var soundFlag = nativeSound ? 0u : TrayNative.NIIF_NOSOUND;
        if (balloonIcon != IntPtr.Zero)
        {
            data.dwInfoFlags = TrayNative.NIIF_USER | soundFlag;
            data.hBalloonIcon = balloonIcon;
        }
        else
        {
            data.dwInfoFlags = TrayNative.NIIF_INFO | soundFlag;
        }

        data.szInfoTitle = Trim(title, 63);
        data.szInfo = Trim(text, 255);
        data.uTimeoutOrVersion = (uint)Math.Clamp(milliseconds, 1000, 30000);
        TrayNative.Shell_NotifyIcon(TrayNative.NIM_MODIFY, ref data);

        // Windows 的系统气泡不认 uTimeout（Win11 还会画成 Toast，时长由系统决定）。
        // 到点把 szInfo/szInfoTitle 清空再 NIM_MODIFY 一次，才能让这条提示按自己的 3 秒收掉。
        ScheduleBalloonClear(milliseconds);
    }

    private void ScheduleBalloonClear(int milliseconds)
    {
        _balloonClearTimer?.Dispose();
        _balloonClearTimer = null;

        if (milliseconds <= 0)
        {
            return;
        }

        _balloonClearTimer = new System.Threading.Timer(
            _ => ClearBalloon(),
            null,
            TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, 1000, 30000)),
            Timeout.InfiniteTimeSpan);
    }

    private void ClearBalloon()
    {
        if (_disposed || !_added)
        {
            return;
        }

        try
        {
            var data = BuildData();
            data.uFlags = TrayNative.NIF_INFO;
            data.dwInfoFlags = TrayNative.NIIF_INFO;
            data.szInfo = string.Empty;
            data.szInfoTitle = string.Empty;
            TrayNative.Shell_NotifyIcon(TrayNative.NIM_MODIFY, ref data);
        }
        catch (Exception ex)
        {
            AppHost.Current.Log.Debug("Tray", "清空气泡失败：" + ex.Message);
        }
    }

    /// <summary>
    /// PNG 字节 → 32×32 HICON。气泡想显示手机应用图标必须 NIIF_USER + hBalloonIcon，
    /// 否则 Shell 只会画系统那个蓝色「i」；这里按内容哈希缓存，退出时统一销毁。
    /// </summary>
    private IntPtr GetBalloonIcon(byte[] png)
    {
        var key = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(png))[..32];

        lock (_balloonIcons)
        {
            if (_balloonIcons.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        IntPtr handle = IntPtr.Zero;
        try
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "data", "phone-icons");
            Directory.CreateDirectory(dir);

            var icoPath = Path.Combine(dir, key + ".ico");
            if (!File.Exists(icoPath))
            {
                File.WriteAllBytes(icoPath, WrapPngAsIco(png));
            }

            handle = TrayNative.LoadImage(
                IntPtr.Zero, icoPath, TrayNative.IMAGE_ICON, 32, 32, TrayNative.LR_LOADFROMFILE);
        }
        catch (Exception ex)
        {
            AppHost.Current?.Log.Warn("Tray", $"气泡图标构造失败：{ex.Message}");
            handle = IntPtr.Zero;
        }

        lock (_balloonIcons)
        {
            if (_balloonIcons.Count > 128)
            {
                foreach (var old in _balloonIcons.Values)
                {
                    if (old != IntPtr.Zero)
                    {
                        TrayNative.DestroyIcon(old);
                    }
                }

                _balloonIcons.Clear();
            }

            _balloonIcons[key] = handle;
        }

        return handle;
    }

    /// <summary>把 PNG 帧包成单图 ICO（ICONDIR + 一项 + 原样 PNG 数据）。</summary>
    private static byte[] WrapPngAsIco(byte[] png)
    {
        var width = png.Length >= 24 ? (int)ReadBigEndian(png, 16) : 0;
        var height = png.Length >= 24 ? (int)ReadBigEndian(png, 20) : 0;

        var ico = new byte[6 + 16 + png.Length];

        ico[0] = 0; ico[1] = 0;
        ico[2] = 1; ico[3] = 0;
        ico[4] = 1; ico[5] = 0;

        ico[6] = (byte)(width >= 256 ? 0 : width);
        ico[7] = (byte)(height >= 256 ? 0 : height);
        ico[8] = 0;
        ico[9] = 0;
        ico[10] = 1; ico[11] = 0;
        ico[12] = 32; ico[13] = 0;
        ico[14] = (byte)(png.Length & 0xFF);
        ico[15] = (byte)((png.Length >> 8) & 0xFF);
        ico[16] = (byte)((png.Length >> 16) & 0xFF);
        ico[17] = (byte)((png.Length >> 24) & 0xFF);
        ico[18] = 22; ico[19] = 0; ico[20] = 0; ico[21] = 0;

        Buffer.BlockCopy(png, 0, ico, 22, png.Length);
        return ico;
    }

    private static uint ReadBigEndian(byte[] buffer, int offset)
        => ((uint)buffer[offset] << 24) | ((uint)buffer[offset + 1] << 16)
           | ((uint)buffer[offset + 2] << 8) | buffer[offset + 3];

    // ── 添加 / 删除 / 重挂 ─────────────────────────────────────────────

    private bool Add()
    {
        if (_window.Handle == IntPtr.Zero)
        {
            return false;
        }

        if (_hicon == IntPtr.Zero)
        {
            RefreshIcon();
        }

        var data = BuildData();
        data.uFlags = TrayNative.NIF_MESSAGE | TrayNative.NIF_ICON | TrayNative.NIF_TIP;
        _added = TrayNative.Shell_NotifyIcon(TrayNative.NIM_ADD, ref data);
        if (!_added)
        {
            var error = Marshal.GetLastWin32Error();
            var hint = error == 5
                ? " —— ERROR_ACCESS_DENIED：进程完整性低于 explorer，通常是 exe 目录带 Low 标签，" +
                  "执行 icacls <目录> /setintegritylevel \"(OI)(CI)Medium\" /T 后重启"
                : string.Empty;
            AppHost.Current.Log.Warn("Tray", $"托盘图标添加失败 uid={_uid} code={error}{hint}");
            return false;
        }

        AppHost.Current.Log.Info("Tray", $"托盘图标已添加 uid={_uid}（{_iconPath}）");

        // 只有快捷面板这枚要移到任务栏可见区；主程序那枚保持系统默认（留在隐藏区）。
        if (_kind == TrayKind.QuickPanel)
        {
            SchedulePromotePanel();
        }

        return true;
    }

    private void Remove()
    {
        if (!_added)
        {
            return;
        }

        var data = BuildData();
        TrayNative.Shell_NotifyIcon(TrayNative.NIM_DELETE, ref data);
        _added = false;
    }

    private void Remount()
    {
        Remove();
        RefreshIcon(force: true);
        Add();
    }

    /// <summary>
    /// 只把「快捷面板」这枚图标挪到任务栏可见区（等价于用户在「其他系统托盘图标」里打开开关）。
    /// Explorer 是在图标注册之后才建 NotifyIconSettings 项，所以延迟重试几次。
    /// 主程序那枚不调用这里，保持隐藏区。
    /// </summary>
    private void SchedulePromotePanel()
    {
        _ = Task.Run(async () =>
        {
            foreach (var delay in new[] { 1200, 5000, 12000 })
            {
                await Task.Delay(delay).ConfigureAwait(false);
                try
                {
                    if (SetNotifyIconPromoted(_tooltip, promoted: true))
                    {
                        AppHost.Current.Log.Info("Tray", "快捷面板托盘图标已移到任务栏可见区");
                        return;
                    }
                }
                catch (Exception ex)
                {
                    AppHost.Current.Log.Warn("Tray", "快捷面板常显设置失败：" + ex.Message);
                    return;
                }
            }

            AppHost.Current.Log.Warn("Tray",
                "没有找到「快捷面板」的 NotifyIconSettings 项，可在任务栏设置里手动打开");
        });
    }

    /// <summary>
    /// 设置某个托盘图标的可见性：
    /// IsPromoted=1 → 任务栏可见区；IsPromoted=0 → 「隐藏的图标」溢出区。
    /// 只匹配当前 exe 且 InitialTooltip 完全相同的项，绝不碰别的程序。
    /// </summary>
    private static bool SetNotifyIconPromoted(string tooltip, bool promoted)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            return false;
        }

        exe = Path.GetFullPath(exe);
        using var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
        if (root is null)
        {
            return false;
        }

        var want = promoted ? 1 : 0;
        var matched = false;
        foreach (var name in root.GetSubKeyNames())
        {
            try
            {
                using var key = root.OpenSubKey(name, writable: true);
                if (key?.GetValue("ExecutablePath") is not string path)
                {
                    continue;
                }

                if (key.GetValue("InitialTooltip") is not string tip ||
                    !string.Equals(tip, tooltip, StringComparison.Ordinal))
                {
                    continue;
                }

                path = path.Trim().Trim('"');
                if (path.Length == 0 ||
                    !string.Equals(Path.GetFullPath(path), exe, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                matched = true;
                if ((key.GetValue("IsPromoted") as int? ?? 0) != want)
                {
                    key.SetValue("IsPromoted", want, RegistryValueKind.DWord);
                }
            }
            catch
            {
                // 单个项不可写就跳过
            }
        }

        return matched;
    }

    // ── 右键菜单 ───────────────────────────────────────────────────────

    private void ShowMenu()
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                StopMenuDismissWatch();
                _menu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);

                var menu = new ContextMenu
                {
                    Placement = PlacementMode.MousePoint,
                    UseLayoutRounding = true,
                    SnapsToDevicePixels = true,
                };

                // 托盘菜单在 125%/150% 缩放下发糊，先把文字渲染模式固定成 Display。
                TextOptions.SetTextFormattingMode(menu, TextFormattingMode.Display);
                TextOptions.SetTextRenderingMode(menu, TextRenderingMode.ClearType);

                // WPF 的 ContextMenu 在没有 PlacementTarget、从托盘弹出时，
                // 点桌面/别的程序不一定失活收起；开菜单期间起一个轮询探子补上。
                menu.Opened += (_, _) => StartMenuDismissWatch();
                menu.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_menu, menu))
                    {
                        StopMenuDismissWatch();
                    }
                };

                if (_kind == TrayKind.QuickPanel)
                {
                    // 快捷面板这枚只保留两个入口。左键已经负责开关面板，
                    // 菜单再塞 10 项只会在缩放屏上又长又糊。
                    menu.Items.Add(Item("显示主窗口", _shell.ShowMain, "\uE80F"));
                    menu.Items.Add(new Separator());
                    menu.Items.Add(Item("退出", _shell.ExitApplication, "\uE7E8", danger: true));
                }
                else
                {
                    // 主程序托盘保留完整入口，作为所有页面的兜底导航。
                    menu.Items.Add(Item("快捷面板", _shell.ToggleQuickPanel, "\uE8A0"));
                    menu.Items.Add(Item("字幕转录", AppHost.Current.OpenLiveCaptions, "\uE8D6"));
                    menu.Items.Add(new Separator());
                    menu.Items.Add(Item("文件互传", () => _shell.ShowPage("files"), "\uE8B7"));
                    menu.Items.Add(Item("拖拽发送", _shell.ShowDropZone, "\uE724"));
                    menu.Items.Add(Item("传输任务", () => _shell.ShowPage("transfers"), "\uE896"));
                    menu.Items.Add(Item("投屏", () => _shell.ShowPage("cast"), "\uE7F4"));
                    menu.Items.Add(Item("scrcpy", () => _shell.ShowPage("scrcpy"), "\uE7F4"));
                    menu.Items.Add(Item("通知", () => _shell.ShowPage("notifications"), "\uE8BD"));
                    menu.Items.Add(Item("显示主窗口", _shell.ShowMain, "\uE80F"));
                    menu.Items.Add(new Separator());
                    menu.Items.Add(Item("退出", _shell.ExitApplication, "\uE7E8", danger: true));
                }

                // 菜单变长后必须按当前工作区限高；125%/150% 缩放下
                // 10 项菜单很容易顶到屏幕底，模板里的 ScrollViewer 负责滚动。
                // 用显示器自己的 DIP 工作区，别用 SystemParameters.WorkArea（只认系统 DPI）
                var workArea = Interop.MonitorDpi.PrimaryWorkAreaDip();
                menu.MaxHeight = Math.Max(180, workArea.Height - 40);
                menu.MaxWidth = Math.Max(220, workArea.Width - 40);

                _menu = menu;
                menu.IsOpen = true;
            }
            catch (Exception ex)
            {
                AppHost.Current.Log.Warn("Tray", "托盘菜单失败：" + ex.Message);
            }
        }));
    }

    /// <summary>开菜单时起探子。40ms 轮询，比全局鼠标钩子及时，也不会拖慢系统输入。</summary>
    private void StartMenuDismissWatch()
    {
        StopMenuDismissWatch();

        _menuWatchStartedAt = Environment.TickCount64;
        _menuWatchSawPress = false;

        var timer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        _menuWatch = timer;
        timer.Tick += (_, _) => OnMenuDismissTick();
        timer.Start();
    }

    private void StopMenuDismissWatch()
    {
        var timer = _menuWatch;
        _menuWatch = null;
        if (timer is not null)
        {
            timer.Stop();
        }
    }

    private void OnMenuDismissTick()
    {
        var menu = _menu;
        if (menu is not { IsOpen: true })
        {
            StopMenuDismissWatch();
            return;
        }

        // 开菜单那一下本身是「在托盘图标上按下」，别让它把自己的菜单关了
        if (Environment.TickCount64 - _menuWatchStartedAt < 150)
        {
            return;
        }

        var down = IsKeyDown(VkLeftButton) || IsKeyDown(VkRightButton) || IsKeyDown(VkMiddleButton);
        if (!down)
        {
            _menuWatchSawPress = false;
            return;
        }

        if (_menuWatchSawPress)
        {
            return;
        }

        _menuWatchSawPress = true;

        if (!IsCursorInsideMenu(menu))
        {
            menu.SetCurrentValue(ContextMenu.IsOpenProperty, false);
        }
    }

    /// <summary>只认「这一下刚按下」，一直按着不放不重复判，避免拖动时菜单在鼠标下方抽走。</summary>
    private static bool IsKeyDown(int vk)
        => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static bool IsCursorInsideMenu(ContextMenu menu)
    {
        try
        {
            if (!GetCursorPos(out var cursor))
            {
                return menu.IsMouseOver;
            }

            // PointToScreen 给的是物理像素，和 GetCursorPos 同一套坐标，不用再算 DPI
            var topLeft = menu.PointToScreen(new Point(0, 0));
            var bottomRight = menu.PointToScreen(new Point(menu.ActualWidth, menu.ActualHeight));

            return cursor.X >= topLeft.X && cursor.X <= bottomRight.X
                && cursor.Y >= topLeft.Y && cursor.Y <= bottomRight.Y;
        }
        catch
        {
            // 菜单还没有 PresentationSource：退回 WPF 自己的命中判断
            return menu.IsMouseOver;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vk);

    private static MenuItem Item(string header, Action action, string? glyph = null, bool danger = false)
    {
        var item = new MenuItem
        {
            Header = header,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
        };

        if (!string.IsNullOrEmpty(glyph))
        {
            // Win11 菜单项左边一格线性图标；没有图标的旧菜单项不占位。
            var icon = new TextBlock
            {
                Text = glyph,
                FontFamily = Application.Current?.TryFindResource("IconFontFamily") as FontFamily
                             ?? new FontFamily("Segoe MDL2 Assets"),
                FontSize = 15,
                Width = 16,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            TextOptions.SetTextFormattingMode(icon, TextFormattingMode.Display);
            icon.SetResourceReference(TextBlock.ForegroundProperty,
                danger ? "DangerBrush" : "TextSecondaryBrush");
            item.Icon = icon;
        }

        if (danger)
        {
            item.SetResourceReference(MenuItem.ForegroundProperty, "DangerBrush");
        }

        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>
    /// 托盘回调跑在独立消息线程上；WinUI 原版的消息窗在 UI 线程，可以直接调。
    /// WPF 这里必须切回 Dispatcher，否则 ShowMain/ToggleQuickPanel 会跨线程抛异常。
    /// </summary>
    private static void InvokeOnUi(Action action)
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        if (app.Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            app.Dispatcher.BeginInvoke(new Action(action));
        }
    }

    // ── 图标与数据 ─────────────────────────────────────────────────────

    private TrayNative.NotifyIconData BuildData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<TrayNative.NotifyIconData>(),
        hWnd = _window.Handle,
        uID = _uid,
        uFlags = TrayNative.NIF_MESSAGE | TrayNative.NIF_ICON | TrayNative.NIF_TIP,
        uCallbackMessage = _window.TrayMessage,
        hIcon = _hicon,
        szTip = _tooltip,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
        guidItem = Guid.Empty,
        hBalloonIcon = IntPtr.Zero,
    };

    /// <summary>
    /// 主托盘固定 AppIcon；面板托盘按任务栏亮暗和投屏状态选：
    /// 投屏中蓝 Sharing，浅色任务栏黑 Dark，深色任务栏白 Light，缺图退回彩色 PanelTray。
    /// </summary>
    private string? ResolveIconPath()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "icon");

        if (_kind == TrayKind.Main)
        {
            var appIcon = Path.Combine(dir, "AppIcon.ico");
            return File.Exists(appIcon) ? appIcon : null;
        }

        string name;
        if (AppHost.Current.Odmf.IsMediaSessionAlive || AppHost.Current.Scrcpy.IsRunning)
        {
            name = "PanelTray_Sharing.ico";
        }
        else
        {
            name = IsLightTaskbar() ? "PanelTray_Dark.ico" : "PanelTray_Light.ico";
        }

        var path = Path.Combine(dir, name);
        if (File.Exists(path))
        {
            return path;
        }

        path = Path.Combine(dir, "PanelTray.ico");
        if (File.Exists(path))
        {
            return path;
        }

        path = Path.Combine(dir, "AppIcon.ico");
        return File.Exists(path) ? path : null;
    }

    private static bool IsLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            // SystemUsesLightTheme 管任务栏；AppsUseLightTheme 管窗口，别混用。
            return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>图标文件变了（主题切换 / 投屏开始结束）就换图标；没变时几乎零开销。</summary>
    public void RefreshIcon(bool force = false)
    {
        if (_disposed)
        {
            return;
        }

        var path = ResolveIconPath();
        if (path is null)
        {
            AppHost.Current.Log.Warn("Tray", "找不到图标文件（icon\\PanelTray*.ico / AppIcon.ico）");
            return;
        }

        if (!force && _hicon != IntPtr.Zero &&
            string.Equals(path, _iconPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var size = TrayNative.GetSystemMetrics(TrayNative.SM_CXSMICON);
        if (size <= 0)
        {
            size = 16;
        }

        var icon = TrayNative.LoadImage(IntPtr.Zero, path, TrayNative.IMAGE_ICON,
            size, size, TrayNative.LR_LOADFROMFILE);
        if (icon == IntPtr.Zero)
        {
            AppHost.Current.Log.Warn("Tray",
                $"托盘图标加载失败（{path}）code={Marshal.GetLastWin32Error()}");
            return;
        }

        var previous = _hicon;
        _hicon = icon;
        _iconPath = path;

        if (_added)
        {
            var data = BuildData();
            TrayNative.Shell_NotifyIcon(TrayNative.NIM_MODIFY, ref data);
        }

        if (previous != IntPtr.Zero)
        {
            TrayNative.DestroyIcon(previous);
        }
    }

    private static string Trim(string text, int max) =>
        string.IsNullOrEmpty(text) || text.Length <= max ? text : text[..max];

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _balloonClearTimer?.Dispose();
            _balloonClearTimer = null;
            StopMenuDismissWatch();
            _menu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
        }
        catch
        {
            // 退出路径不抛
        }

        Remove();
        if (_hicon != IntPtr.Zero)
        {
            TrayNative.DestroyIcon(_hicon);
            _hicon = IntPtr.Zero;
        }

        lock (_balloonIcons)
        {
            foreach (var icon in _balloonIcons.Values)
            {
                if (icon != IntPtr.Zero)
                {
                    TrayNative.DestroyIcon(icon);
                }
            }

            _balloonIcons.Clear();
        }

        _window.Dispose();
    }
}
