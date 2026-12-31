using System.Windows;
using System.Windows.Input;

namespace OHelper.Wpf.Views;

/// <summary>
/// 电脑发起连接、等待手机端授权确认时显示的非模态弹窗。
/// 收到手机 accept / reject / 超时时自动关闭，用户也可以点「知道了」或按 Esc/Enter 关闭。
/// </summary>
public partial class PhoneConfirmWindow : Window
{
    private static readonly Dictionary<string, PhoneConfirmWindow> OpenWindows =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _address;

    private PhoneConfirmWindow(string address, string deviceName)
    {
        InitializeComponent();
        _address = address;
        MessageText.Text = $"电脑正在连接「{deviceName}」，请在手机上点击「允许」。";

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Escape or Key.Enter)
            {
                e.Handled = true;
                Close();
            }
        };

        Closed += (_, _) =>
        {
            if (OpenWindows.TryGetValue(_address, out var current) && ReferenceEquals(current, this))
            {
                OpenWindows.Remove(_address);
            }
        };

        Loaded += (_, _) =>
        {
            try
            {
                Activate();
            }
            catch
            {
                // 激活失败不影响弹窗显示
            }
        };
    }

    /// <summary>在 UI 线程显示（或激活已有的）手机确认提示弹窗；可从任意线程调用。</summary>
    public static void ShowForAddress(string address, string deviceName)
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(() => ShowForAddress(address, deviceName));
            return;
        }

        if (OpenWindows.TryGetValue(address, out var existing) && existing.IsVisible)
        {
            existing.Activate();
            return;
        }

        var window = new PhoneConfirmWindow(address, deviceName);
        OpenWindows[address] = window;
        window.Show();
        window.Activate();
    }

    /// <summary>连接已接受/拒绝/超时后关闭对应设备的弹窗；可从任意线程调用。</summary>
    public static void CloseForAddress(string address)
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(() => CloseForAddress(address));
            return;
        }

        if (OpenWindows.TryGetValue(address, out var window))
        {
            window.Close();
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
