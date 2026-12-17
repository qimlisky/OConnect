using System;
using System.Windows;
using System.Windows.Threading;

namespace OConnect.Wpf.Views;

/// <summary>连接确认的结果：是否允许，以及是否「记住这台设备」。</summary>
public sealed record ConnectApprovalResult(bool Allowed, bool TrustDevice);

/// <summary>
/// 首次连接确认框（移植自 winui3APP/Views/CastApprovalWindow.cs 的 Connection 形态）。
///
/// <para>WinUI 的策略（docs/投屏-授权策略-问一次与每次确认的取舍-2026-11-05.md）：
/// 收到 <c>interact accept</c> 才算连接真正建立，**这时才问一次**「允许连接吗」；
/// 允许 = 连接许可，剪贴板/通知/投屏一并向它开放，投屏不再单独弹第二个框。
/// 勾「记住」写 <c>config/trusted_devices.json</c>，以后连接和投屏都不再询问。</para>
///
/// <para>[!] 弹不出来不能变成默认放行：任何异常/超时都按「拒绝」。</para>
/// </summary>
public partial class ConnectApprovalWindow : Window
{
    private readonly TaskCompletionSource<ConnectApprovalResult> _tcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private DispatcherTimer? _timer;
    private int _secondsLeft;
    private bool _resolved;

    private ConnectApprovalWindow(
        string name,
        string address,
        int timeoutSeconds,
        string? identityLine,
        string? model)
    {
        InitializeComponent();

        var displayName = string.IsNullOrWhiteSpace(name) ? address : name.Trim();
        DeviceNameText.Text = displayName;
        AddressText.Text = $"IP 地址：{address}";

        var modelText = model?.Trim();
        if (string.IsNullOrWhiteSpace(modelText)
            || string.Equals(modelText, displayName, StringComparison.OrdinalIgnoreCase))
        {
            ModelText.Visibility = Visibility.Collapsed;
        }
        else
        {
            ModelText.Text = $"设备型号：{modelText}";
        }

        if (string.IsNullOrWhiteSpace(identityLine))
        {
            IdentityText.Visibility = Visibility.Collapsed;
        }
        else
        {
            IdentityText.Text = identityLine;
        }

        _secondsLeft = Math.Max(5, timeoutSeconds);
        UpdateCountdown();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            _secondsLeft--;
            UpdateCountdown();
            if (_secondsLeft <= 0)
            {
                Resolve(new ConnectApprovalResult(false, false));   // 超时 = 拒绝
            }
        };
        _timer.Start();

        Closed += (_, _) =>
        {
            _timer?.Stop();
            _timer = null;
            Resolve(new ConnectApprovalResult(false, false));      // 点 X 关闭 = 拒绝
        };

        Loaded += (_, _) =>
        {
            try
            {
                Activate();
            }
            catch
            {
                // 激活失败不影响确认框本身
            }
        };
    }

    private void UpdateCountdown() =>
        CountdownText.Text = $"{_secondsLeft} 秒内未选择将自动拒绝。";

    /// <summary>
    /// 在 UI 线程上弹框并等结果。调用方可以在后台线程调用。
    /// 程序还没起 UI / 排不进 UI 线程时直接返回「拒绝」。
    /// </summary>
    /// <param name="identityLine">
    /// 设备码那一行（TOFU 身份簿给的「设备码 K7F-2Q9 · 第 2 次见到」之类）。
    /// 为空表示拿不到稳定身份，只按 IP 显示——这时框里会少一行，不编话。
    /// </param>
    public static Task<ConnectApprovalResult> AskAsync(
        string name,
        string address,
        int timeoutSeconds,
        string? identityLine = null,
        string? model = null)
    {
        var app = Application.Current;
        if (app is null)
        {
            return Task.FromResult(new ConnectApprovalResult(false, false));
        }

        try
        {
            return app.Dispatcher
                .InvokeAsync(() =>
                {
                    var window = new ConnectApprovalWindow(name, address, timeoutSeconds, identityLine, model);
                    window.Show();
                    return window._tcs.Task;
                })
                .Task
                .Unwrap();
        }
        catch
        {
            return Task.FromResult(new ConnectApprovalResult(false, false));
        }
    }

    private void Resolve(ConnectApprovalResult result)
    {
        if (_resolved)
        {
            return;
        }

        _resolved = true;
        _timer?.Stop();
        _tcs.TrySetResult(result);

        try
        {
            Close();
        }
        catch
        {
            // 窗口已关时忽略
        }
    }

    private void OnDeny(object sender, RoutedEventArgs e) => Resolve(new ConnectApprovalResult(false, false));

    private void OnAllowOnce(object sender, RoutedEventArgs e) => Resolve(new ConnectApprovalResult(true, false));

    private void OnAllowRemember(object sender, RoutedEventArgs e) => Resolve(new ConnectApprovalResult(true, true));
}
