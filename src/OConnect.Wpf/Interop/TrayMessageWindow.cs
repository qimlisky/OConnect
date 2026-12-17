using System.Runtime.InteropServices;

namespace OConnect.Wpf.Interop;

/// <summary>
/// 隐藏的 Win32 消息窗口，独立线程跑自己的消息循环。
/// 托盘回调、TaskbarCreated、解锁通知都挂这里，不依赖 WPF 主窗口。
/// </summary>
internal sealed class TrayMessageWindow : IDisposable
{
    private readonly string _className;
    private static readonly uint TaskbarCreatedMessage =
        TrayNative.RegisterWindowMessage("TaskbarCreated");

    private Thread? _thread;
    private TrayNative.WndProcDelegate? _wndProc;   // 必须字段持有，否则被 GC 回收
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly uint _trayMessage;

    public TrayMessageWindow(uint trayMessage, uint trayId)
    {
        _trayMessage = trayMessage;
        _className = $"OConnect.TrayWindow.{Environment.ProcessId}.{trayId}";
    }

    public IntPtr Handle { get; private set; }
    public uint TrayMessage => _trayMessage;

    public event Action? LeftClick;
    public event Action? DoubleClick;
    public event Action? RightClick;
    public event Action? TaskbarCreated;
    public event Action<int>? SessionChanged;

    public bool Start()
    {
        if (_thread is not null)
        {
            return Handle != IntPtr.Zero;
        }

        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "oconnect-tray-window" };
        _thread.Start();
        _ready.Wait(3000);
        return Handle != IntPtr.Zero;
    }

    private void ThreadMain()
    {
        try
        {
            _wndProc = WndProc;
            var instance = TrayNative.GetModuleHandle(null);
            var wndClass = new TrayNative.WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<TrayNative.WndClassEx>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = instance,
                lpszClassName = _className,
            };

            if (TrayNative.RegisterClassEx(ref wndClass) == 0)
            {
                return;
            }

            Handle = TrayNative.CreateWindowEx(
                0, _className, "OConnectTray", TrayNative.WS_POPUP,
                0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (Handle == IntPtr.Zero)
            {
                return;
            }

            TrayNative.WTSRegisterSessionNotification(Handle, TrayNative.NOTIFY_FOR_THIS_SESSION);
        }
        catch
        {
            return;
        }
        finally
        {
            _ready.Set();
        }

        while (true)
        {
            var result = TrayNative.GetMessage(out var msg, IntPtr.Zero, 0, 0);
            if (result == 0 || result == -1)
            {
                break;
            }

            TrayNative.TranslateMessage(ref msg);
            TrayNative.DispatchMessage(ref msg);
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == TaskbarCreatedMessage)
        {
            TaskbarCreated?.Invoke();
            return IntPtr.Zero;
        }

        switch (msg)
        {
            case TrayNative.WM_TRAYICON:
            {
                var notification = (uint)lParam & 0xFFFF;
                if (notification == TrayNative.WM_LBUTTONUP)
                {
                    LeftClick?.Invoke();
                }
                else if (notification == TrayNative.WM_LBUTTONDBLCLK)
                {
                    DoubleClick?.Invoke();
                }
                else if (notification == TrayNative.WM_RBUTTONUP ||
                         notification == TrayNative.WM_CONTEXTMENU)
                {
                    RightClick?.Invoke();
                }

                return IntPtr.Zero;
            }

            case TrayNative.WM_WTSSESSION_CHANGE:
                SessionChanged?.Invoke((int)wParam);
                return IntPtr.Zero;

            case TrayNative.WM_CLOSE:
                TrayNative.DestroyWindow(hWnd);
                return IntPtr.Zero;

            case TrayNative.WM_DESTROY:
                TrayNative.PostQuitMessage(0);
                return IntPtr.Zero;
        }

        return TrayNative.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        try
        {
            if (Handle != IntPtr.Zero)
            {
                TrayNative.WTSUnRegisterSessionNotification(Handle);
                TrayNative.PostMessage(Handle, TrayNative.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            _thread?.Join(1000);
        }
        catch
        {
            // 退出路径不抛
        }

        _thread = null;
        Handle = IntPtr.Zero;
    }
}
