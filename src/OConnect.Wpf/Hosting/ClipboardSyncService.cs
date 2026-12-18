using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using OConnect.Core.Infrastructure;
using OConnect.Core.Net;

namespace OConnect.Wpf.Hosting;

/// <summary>
/// 剪贴板同步：PC → 手机走 DataBus(46999) 的 clipboard_data；手机 → PC 收
/// RemoteClipboardTextReceived；另外保留局域网 HTTP 的 PublishClipboard（对 PC 端）。
/// 监听用 AddClipboardFormatListener，回调里防抖，避免复制大段文字时连发。
/// </summary>
public sealed class ClipboardSyncService : IDisposable
{
    private const int WmClipboardUpdate = 0x031D;

    /// <summary>单条剪贴板文本上限：64K 字符，防止大段文本占满剪贴板/内存或被对端塞爆。</summary>
    public const int MaxClipboardTextChars = 64 * 1024;

    private readonly LogService _log;
    private readonly LanLinkService _lan;
    private readonly OnetChannel _onet;
    private readonly OnetChannel _databus;
    private readonly SettingsService _settings;

    private HwndSource? _source;
    private DispatcherTimer? _debounce;

    /// <summary>
    /// 解除“自己写的剪贴板”抑制用的单例计时器。
    /// 之前每条远端剪贴板都 new 一个，连续同步时会不断产生短命计时器。
    /// </summary>
    private DispatcherTimer? _suppressTimer;

    private string _lastLocalText = string.Empty;
    private string _lastRemoteText = string.Empty;
    private bool _suppress;
    private bool _disposed;

    public ClipboardSyncService(LogService log, LanLinkService lan, OnetChannel onet,
        OnetChannel databus, SettingsService settings)
    {
        _log = log;
        _lan = lan;
        _onet = onet;
        _databus = databus;
        _settings = settings;

        _databus.RemoteClipboardTextReceived += OnRemoteClipboard;
        _onet.RemoteClipboardTextReceived += OnRemoteClipboard;
        _databus.DataBusReady += OnDataBusReady;

        _lan.ClipboardReceived += (_, text) => ApplyRemote(text, "局域网 HTTP");
    }

    public bool Enabled => _settings.Current.EnableClipboardSync;

    public void Start()
    {
        if (_disposed)
        {
            return;
        }

        Configure(Enabled);
        EnsureMonitor();
    }

    public void Configure(bool enabled)
    {
        _databus.ClipboardSyncEnabled = enabled;
        _onet.ClipboardSyncEnabled = enabled;

        if (!enabled)
        {
            // 关闭时立刻停掉待发的本地剪贴板推送并清掉比对缓存，避免重新开启后补发旧内容。
            _debounce?.Stop();
            _lastLocalText = string.Empty;
            _lastRemoteText = string.Empty;
        }

        try
        {
            _ = _databus.SendClipboardStateAsync(enabled);
        }
        catch (Exception ex)
        {
            _log.Warn("Clipboard", "同步剪贴板开关状态失败：" + ex.Message);
        }

        _log.Info("Clipboard", enabled ? "剪贴板同步已开启" : "剪贴板同步已关闭");
    }

    private void EnsureMonitor()
    {
        if (_source is not null)
        {
            return;
        }

        try
        {
            var parameters = new HwndSourceParameters("OConnectClipboardListener")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,
            };
            parameters.ParentWindow = new IntPtr(-3);   // HWND_MESSAGE

            _source = new HwndSource(parameters);
            _source.AddHook(WndProc);

            if (!AddClipboardFormatListener(_source.Handle))
            {
                _log.Warn("Clipboard", "剪贴板监听注册失败");
            }

            _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            _debounce.Tick += async (_, _) =>
            {
                _debounce!.Stop();
                await PushLocalAsync();
            };
        }
        catch (Exception ex)
        {
            _log.Warn("Clipboard", "剪贴板监听初始化失败：" + ex.Message);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate && !_suppress && Enabled)
        {
            _debounce?.Stop();
            _debounce?.Start();
        }

        return IntPtr.Zero;
    }

    private async Task PushLocalAsync(bool force = false)
    {
        if (_disposed || !Enabled)
        {
            return;
        }

        try
        {
            if (!Clipboard.ContainsText())
            {
                return;
            }

            var text = Clipboard.GetText();
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            if (text.Length > MaxClipboardTextChars)
            {
                _log.Warn("Clipboard", $"本机剪贴板文本过长（{text.Length} 字，上限 {MaxClipboardTextChars}），已跳过本次同步");
                return;
            }

            if (!force && string.Equals(text, _lastLocalText, StringComparison.Ordinal))
            {
                return;
            }

            _lastLocalText = text;

            if (string.Equals(text, _lastRemoteText, StringComparison.Ordinal))
            {
                return;
            }

            if (force)
            {
                _log.Info("Clipboard", $"连接就绪，补发当前剪贴板（{text.Length} 字）");
            }

            var sent = false;
            try
            {
                sent = await _databus.SendClipboardAsync(text);
            }
            catch (Exception ex)
            {
                _log.Exception("Clipboard", ex, "通过 DataBus 推送剪贴板失败");
            }

            try
            {
                _lan.PublishClipboard(text);
            }
            catch (Exception ex)
            {
                _log.Warn("Clipboard", "写局域网剪贴板缓存失败：" + ex.Message);
            }

            var device = AppHost.Current.Devices.All.FirstOrDefault(d => d.IsConnected);
            if (device is { SupportsLanHttp: true })
            {
                try
                {
                    sent |= await _lan.PushClipboardAsync(device.BaseUrl, text);
                }
                catch (Exception ex)
                {
                    _log.Warn("Clipboard", "HTTP 推送剪贴板失败：" + ex.Message);
                }
            }

            if (!sent)
            {
                _log.Debug("Clipboard", "剪贴板暂未送出（DataBus 会话未就绪）");
            }
        }
        catch (Exception ex)
        {
            _log.Exception("Clipboard", ex, "读取本机剪贴板失败");
        }
    }

    private void OnDataBusReady(object? sender, EventArgs e) =>
        UiThread.Post(() => _ = PushLocalAsync(force: true));

    private void OnRemoteClipboard(string text) => ApplyRemote(text, "DataBus clipboard_data");

    private void ApplyRemote(string text, string source)
    {
        if (_disposed || !Enabled || string.IsNullOrEmpty(text))
        {
            return;
        }

        if (text.Length > MaxClipboardTextChars)
        {
            _log.Warn("Clipboard", $"对端剪贴板文本过长（{text.Length} 字，上限 {MaxClipboardTextChars}，来源={source}），已丢弃");
            return;
        }

        UiThread.Post(() =>
        {
            // 从收到事件到 UI 线程真正执行之间用户可能已关闭开关，执行前再检查一次。
            if (_disposed || !Enabled)
            {
                return;
            }

            try
            {
                _suppress = true;
                _lastRemoteText = text;
                Clipboard.SetText(text);
                _log.Info("Clipboard", $"已把对端剪贴板写入本机（{text.Length} 字，来源={source}）");
            }
            catch (Exception ex)
            {
                _log.Exception("Clipboard", ex, $"写本机剪贴板失败（{source}）");
            }
            finally
            {
                // 等剪贴板更新消息过去再解除抑制，否则会被当成自己的复制推回去。
                // 复用同一个计时器：连续同步只重置间隔，不反复创建对象。
                var timer = _suppressTimer;
                if (timer is null)
                {
                    timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                    timer.Tick += (_, _) =>
                    {
                        timer.Stop();
                        _suppress = false;
                    };
                    _suppressTimer = timer;
                }

                timer.Stop();
                timer.Start();
            }
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _databus.RemoteClipboardTextReceived -= OnRemoteClipboard;
        _onet.RemoteClipboardTextReceived -= OnRemoteClipboard;
        _databus.DataBusReady -= OnDataBusReady;

        try
        {
            _debounce?.Stop();
            _debounce = null;
            _suppressTimer?.Stop();
            _suppressTimer = null;
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            if (_source is not null)
            {
                RemoveClipboardFormatListener(_source.Handle);
                _source.RemoveHook(WndProc);
                _source.Dispose();
                _source = null;
            }
        }
        catch
        {
            // 退出路径不抛
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
