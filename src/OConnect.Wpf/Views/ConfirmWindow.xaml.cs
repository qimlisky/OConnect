using System.Windows;
using System.Windows.Input;

namespace OConnect.Wpf.Views;

/// <summary>
/// 通用二次确认框，替代 <c>MessageBox.Show</c>：系统 MessageBox 是 Win32 老样式
/// （蓝问号 + 方块按钮），和整个应用的圆角卡片放在一起太突兀（2026-12-14 用户反馈）。
///
/// <para>用法：<c>if (!ConfirmWindow.Ask("确认投屏", "把 X 的画面投到这台电脑？")) return;</c>
/// 必须在 UI 线程调用；Esc = 取消，Enter = 确定。</para>
/// </summary>
public partial class ConfirmWindow : Window
{
    private bool _result;
    private readonly bool _enterConfirms;

    private ConfirmWindow(
        string title, string message, string okText, string? cancelText, string glyph, Window? owner, bool safeDefault)
    {
        InitializeComponent();
        _enterConfirms = string.IsNullOrEmpty(cancelText) || !safeDefault;

        TitleText.Text = title;
        MessageText.Text = message;
        OkButton.Content = okText;
        if (string.IsNullOrEmpty(cancelText))
        {
            CancelButton.Visibility = Visibility.Collapsed;
            OkButton.Margin = new Thickness(0);
        }
        else
        {
            CancelButton.Content = cancelText;
        }

        if (!string.IsNullOrWhiteSpace(glyph))
        {
            GlyphText.Text = glyph;
        }

        // 有 owner 就居中在 owner 上（快捷面板是弹层，弹在面板上更自然），
        // 没有就退回主窗口；都没有时居中屏幕。
        var anchor = owner ?? Application.Current?.MainWindow;
        if (anchor is { IsVisible: true } && !ReferenceEquals(anchor, this))
        {
            Owner = anchor;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                if (_enterConfirms)
                {
                    _result = true;
                    Close();
                }
            }
        };

        Loaded += (_, _) =>
        {
            try
            {
                Activate();
                if (CancelButton.Visibility == Visibility.Collapsed)
                {
                    OkButton.Focus();
                }
                else if (safeDefault)
                {
                    CancelButton.Focus();
                }
                else
                {
                    OkButton.Focus();
                }
            }
            catch
            {
                // 激活失败不影响确认结果
            }
        };
    }

    /// <summary>弹出确认框并等结果。非 UI 线程调用返回 false（宁可不动，也不要静默继续）。</summary>
    /// <param name="safeDefault">危险操作传 true：默认焦点放到「取消」，回车不再直接确认，必须明确点击确定按钮。</param>
    public static bool Ask(
        string title,
        string message,
        string okText = "确定",
        string cancelText = "取消",
        string glyph = "\uE946",
        Window? owner = null,
        bool safeDefault = false)
    {
        if (Application.Current is not { } app || !app.Dispatcher.CheckAccess())
        {
            return false;
        }

        var window = new ConfirmWindow(title, message, okText, cancelText, glyph, owner, safeDefault);
        window.ShowDialog();
        return window._result;
    }

    /// <summary>单按钮提示框（只有「知道了」）：和确认框同一套圆角样式。必须在 UI 线程调用。</summary>
    public static void Info(
        string title,
        string message,
        string okText = "知道了",
        string glyph = "\uE946",
        Window? owner = null)
    {
        if (Application.Current is not { } app || !app.Dispatcher.CheckAccess())
        {
            return;
        }

        var window = new ConfirmWindow(title, message, okText, null, glyph, owner, safeDefault: false);
        window.ShowDialog();
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        _result = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}