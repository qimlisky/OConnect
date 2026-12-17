using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace OConnect.Wpf.Interop;

/// <summary>
/// 「有文件被拖到右下角热点了吗」的探子（移植自 winui3APP/Interop/DragHotspotWatcher.cs）。
///
/// <para>为什么需要它：Windows 的 OLE 拖放只会把 <c>DragEnter</c> 发给**光标下面那个窗口**。
/// 我们的小投放窗平时藏着，藏着就永远收不到事件，所以只能自己先探一步：
/// 挂 <c>WH_MOUSE_LL</c> 低级鼠标钩子，看到「左键按住 + 光标在右下角热点里挪过一段距离」，
/// 就把投放窗叫出来；等它出来之后，真正的「是不是文件」由 OLE 的 <c>DragEnter</c> 判定。</para>
///
/// <para>[!] 低级鼠标钩子是**全系统**的，跑在装它的那条线程的消息循环上，那条线程一卡，
/// 全系统鼠标输入就一起卡。所以这里单开一条线程、自己跑消息循环来装钩子；回调里只比坐标，
/// 真正的活全部丢回 UI 线程。</para>
/// </summary>
public sealed class DragHotspotWatcher
{
    private const int WhMouseLl = 14;

    private const int WmLButtonDown = 0x0201;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonUp = 0x0202;
    private const uint WmQuit = 0x0012;

    private const int HotspotWidthDip = DropZoneGeometry.HotspotWidthDip;
    private const int HotspotHeightDip = DropZoneGeometry.HotspotHeightDip;
    private const int HotspotInsetRightDip = DropZoneGeometry.HotspotRightInsetDip;
    private const int HotspotInsetBottomDip = DropZoneGeometry.HotspotBottomInsetDip;

    /// <summary>按住后至少挪这么多像素才算「在拖」，避免单击按钮时误触。</summary>
    private const int MinDragDistance = 6;

    private const int WorkAreaCacheMs = 5000;

    private IntPtr _hook = IntPtr.Zero;
    private LowLevelMouseProc? _proc;
    private Thread? _thread;
    private uint _threadId;
    private Dispatcher? _uiDispatcher;

    private bool _down;
    private int _downX;
    private int _downY;
    private IntPtr _downForeground;
    private bool _hot;

    private RectPx _cachedArea;
    private double _cachedScale = 1.0;
    private long _areaStamp;

    /// <summary>光标按住左键进入热点：可以叫投放窗了（在 UI 线程上抛）。</summary>
    public event EventHandler? DragNearHotspot;

    /// <summary>松手：该收起了（在 UI 线程上抛）。</summary>
    public event EventHandler? DragEnded;

    public void Start(Dispatcher uiDispatcher)
    {
        if (_thread is not null)
        {
            return;
        }

        _uiDispatcher = uiDispatcher;
        _thread = new Thread(HookThreadMain)
        {
            IsBackground = true,
            Name = "OConnect-DragHook",
        };

        _thread.Start();
    }

    public void Stop()
    {
        var threadId = _threadId;
        if (threadId != 0)
        {
            _ = PostThreadMessageW(threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }

        _thread?.Join(300);
        _thread = null;
        _threadId = 0;
    }

    private void HookThreadMain()
    {
        _threadId = GetCurrentThreadId();
        _proc = OnLowLevelMouse;

        try
        {
            _hook = SetWindowsHookExW(WhMouseLl, _proc, IntPtr.Zero, 0);
        }
        catch
        {
            _hook = IntPtr.Zero;
        }

        if (_hook == IntPtr.Zero)
        {
            return;
        }

        try
        {
            while (GetMessageW(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                _ = TranslateMessage(ref message);
                _ = DispatchMessageW(ref message);
            }
        }
        finally
        {
            try
            {
                if (_hook != IntPtr.Zero)
                {
                    _ = UnhookWindowsHookEx(_hook);
                }
            }
            catch
            {
                // 线程要退了，摘钩失败只能放着
            }

            _hook = IntPtr.Zero;
        }
    }

    private IntPtr OnLowLevelMouse(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            // 钩子回调必须微秒级：这里只读一个结构、比几个整数，绝不碰 UI、绝不打日志
            if (nCode >= 0)
            {
                var message = (int)wParam;
                if (message == WmLButtonDown)
                {
                    var point = Marshal.PtrToStructure<MsllHookStruct>(lParam).Point;
                    _down = true;
                    _downX = point.X;
                    _downY = point.Y;
                    _downForeground = GetForegroundWindow();
                }
                else if (message == WmLButtonUp)
                {
                    if (_hot)
                    {
                        _hot = false;
                        RaiseOnUi(DragEnded);
                    }

                    _down = false;
                }
                else if (message == WmMouseMove && _down)
                {
                    var point = Marshal.PtrToStructure<MsllHookStruct>(lParam).Point;
                    var moved = Math.Abs(point.X - _downX) + Math.Abs(point.Y - _downY);
                    var inHot = IsInHotspot(point.X, point.Y) || IsInHotspot(_downX, _downY);
                    if (moved >= MinDragDistance && !_hot && inHot)
                    {
                        _hot = true;
                        RaiseOnUi(DragNearHotspot);
                    }
                }
            }
        }
        catch
        {
            // 钩子里出错就安静地啥也不做，绝不能抛出去
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private void RaiseOnUi(EventHandler? handler)
    {
        if (handler is null)
        {
            return;
        }

        var dispatcher = _uiDispatcher;
        if (dispatcher is null)
        {
            return;
        }

        try
        {
            dispatcher.BeginInvoke(() =>
            {
                try
                {
                    handler(this, EventArgs.Empty);
                }
                catch
                {
                    // 事件处理器异常不该打断 UI 队列
                }
            });
        }
        catch
        {
            // UI 线程已退出：忽略
        }
    }

    private bool IsInHotspot(int x, int y)
    {
        var now = Environment.TickCount64;
        if (_cachedArea.IsEmpty || now - _areaStamp > WorkAreaCacheMs)
        {
            _cachedArea = PrimaryWorkArea();
            // 热点尺寸必须按「这台显示器的缩放」放大，不能按系统 DPI：
            // 主屏 125% 时系统 DPI 可能还是 100%，热点只有 0.8 倍大小，鼠标怎么都不进圈。
            _cachedScale = MonitorDpi.ScaleOf(MonitorDpi.Primary());
            _areaStamp = now;
        }

        var area = _cachedArea;
        if (area.IsEmpty)
        {
            return false;
        }

        var scale = _cachedScale;
        if (scale <= 0)
        {
            scale = 1.0;
        }

        var hotspotWidth = (int)Math.Round(HotspotWidthDip * scale);
        var hotspotHeight = (int)Math.Round(HotspotHeightDip * scale);
        var insetRight = (int)Math.Round(HotspotInsetRightDip * scale);
        var insetBottom = (int)Math.Round(HotspotInsetBottomDip * scale);

        return x >= area.Right - insetRight - hotspotWidth
            && x <= area.Right - insetRight
            && y >= area.Bottom - insetBottom - hotspotHeight
            && y <= area.Bottom - insetBottom;
    }

    /// <summary>
    /// 粗筛「这次拖拽是不是从资源管理器/桌面开始的」：不是就别弹窗。
    /// 钩子只能看到「按住左键在动」，分不出在拖文件、拖窗口还是选文字。
    /// </summary>
    public static bool LooksLikeFileSource() => LooksLikeFileSource(GetForegroundWindow());

    /// <summary>
    /// 用「按下左键那一刻鼠标底下的窗口」判断拖拽源；前台窗口只作兜底。
    /// 先点了别的窗口再从桌面拖时，只看前台会把桌面拖拽误判成「不是文件来源」。
    /// </summary>
    public bool LooksLikeFileSourceAtDown()
    {
        var hwnd = WindowFromPoint(new NativePoint { X = _downX, Y = _downY });
        if (hwnd != IntPtr.Zero && LooksLikeFileSource(hwnd))
        {
            return true;
        }

        return _downForeground != IntPtr.Zero && LooksLikeFileSource(_downForeground);
    }

    private static bool LooksLikeFileSource(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            var root = GetAncestor(hwnd, GaRoot);
            if (root != IntPtr.Zero)
            {
                hwnd = root;
            }

            var cls = GetClassNameOf(hwnd);
            if (cls is "CabinetWClass" or "ExploreWClass" or "Progman" or "WorkerW"
                or "Shell_TrayWnd" or "SysListView32")
            {
                return true;
            }

            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0)
            {
                return false;
            }

            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            return string.Equals(process.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string GetClassNameOf(IntPtr hwnd)
    {
        var buffer = new char[128];
        var length = GetClassNameW(hwnd, buffer, buffer.Length);
        return length <= 0 ? string.Empty : new string(buffer, 0, length);
    }

    private readonly struct RectPx
    {
        public RectPx(int left, int top, int right, int bottom)
        {
            Left = left;
            Top = top;
            Right = right;
            Bottom = bottom;
        }

        public int Left { get; }
        public int Top { get; }
        public int Right { get; }
        public int Bottom { get; }
        public bool IsEmpty => Right <= Left || Bottom <= Top;
    }

    private static RectPx PrimaryWorkArea()
    {
        try
        {
            // 用显示器信息里的物理像素工作区（SystemParametersInfo 只给系统 DPI 的近似值，
            // 125% / 150% 下会和真实任务栏边界差几十像素）
            var rect = MonitorDpi.PrimaryWorkAreaPx();
            return new RectPx(
                (int)Math.Round(rect.Left),
                (int)Math.Round(rect.Top),
                (int)Math.Round(rect.Right),
                (int)Math.Round(rect.Bottom));
        }
        catch
        {
            return default;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsllHookStruct
    {
        public NativePoint Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public NativePoint Point;
        public uint Private;
    }

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    private const uint GaRoot = 2;

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessageW(ref Msg lpMsg);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
}
