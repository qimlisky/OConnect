using System.Collections.ObjectModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OConnect.Core.Devices;
using OConnect.Core.Infrastructure;
using OConnect.Core.Models;
using OConnect.Wpf.Hosting;

namespace OConnect.Wpf.ViewModels;

/// <summary>
/// 设备页视图模型：设备列表来自 DeviceStore / DeviceDiscoveryService，
/// 本机一行来自 Settings（设备名）与 LanLinkService（端口 / 运行状态）。
///
/// <para>性能约束（2026-12-13 用户反馈"点快了会卡"）：发现过程会在几百毫秒内
/// 抛出一串 DeviceFound / Changed / StatusChanged，逐条刷新整页会让 UI 排队刷不完。
/// 所以事件只负责"打个标记"，真正的重排由 250ms 的 DispatcherTimer 合并执行一次；
/// 同时开始/停止搜索、刷新三个命令带重入保护，连点不会叠加执行。</para>
/// </summary>
public sealed class DeviceListViewModel : ObservableObject
{
    private readonly AppHost _host;
    private readonly DispatcherTimer _refreshTimer;
    private readonly RelayCommand _toggleSearchCommand;
    private readonly RelayCommand _refreshCommand;
    private bool _busy;
    private string _errorText = string.Empty;

    public DeviceListViewModel(AppHost host)
    {
        _host = host;

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _refreshTimer.Tick += (_, _) =>
        {
            _refreshTimer.Stop();
            Reload();
        };

        _host.Devices.Changed += (_, _) => RequestRefresh();
        _host.Discovery.DeviceFound += (_, _) => RequestRefresh();
        _host.Discovery.StatusChanged += (_, _) => RequestRefresh();

        ToggleSearchCommand = _toggleSearchCommand = new RelayCommand(
            async () => await ToggleSearchAsync(), () => !_busy);
        RefreshCommand = _refreshCommand = new RelayCommand(
            async () => await RefreshAsync(), () => !_busy);
        CopyAddressCommand = new RelayCommand(CopyAddress);
        ConnectCommand = new RelayCommand(Connect);
        CopyDeviceAddressCommand = new RelayCommand(CopyDeviceAddress);
        ForgetCommand = new RelayCommand(Forget);
        AddManualCommand = new RelayCommand(AddManual);

        Reload();
    }

    /// <summary>「手动添加 IP」输入框，格式 IP 或 IP:端口。</summary>
    public string ManualAddress
    {
        get => _manualAddress;
        set => SetProperty(ref _manualAddress, value);
    }

    private string _manualAddress = string.Empty;

    public ObservableCollection<DeviceInfo> Devices { get; } = new();

    // ── 本机一行 ─────────────────────────────────────────────────────────

    public string LocalName => string.IsNullOrWhiteSpace(_host.Settings.Current.DeviceName)
        ? Environment.MachineName
        : _host.Settings.Current.DeviceName;

    public string LocalAddress => $"{LocalIp()}:{_host.Lan.Port}";

    public string ServiceStateText => _host.Lan.IsRunning ? "局域网服务运行中" : "局域网服务未运行";

    // ── 搜索 ────────────────────────────────────────────────────────────

    public bool IsSearching => _host.Discovery.IsRunning;

    public string SearchButtonText => _busy ? "处理中…" : IsSearching ? "停止搜索" : "开始搜索";

    public string DiscoveryHint => IsSearching
        ? "正在搜索附近设备（mDNS / SSDP / SDP / 广播）"
        : "搜索已停止";

    // ── 列表摘要 ─────────────────────────────────────────────────────────

    public string SummaryText
    {
        get
        {
            var total = Devices.Count;
            var online = Devices.Count(d => d.IsOnline);
            return total == 0 ? "还没有发现设备" : $"{total} 台设备 · {online} 台在线";
        }
    }

    public string StatusText =>
        $"{DiscoveryHint} · {ServiceStateText} · {Devices.Count} 台设备";

    // 原版页底有一条错误条，只有操作真失败时才出现
    public string ErrorText => _errorText;

    public bool HasError => !string.IsNullOrWhiteSpace(_errorText);

    // ── 命令 ────────────────────────────────────────────────────────────

    public ICommand ToggleSearchCommand { get; }

    public ICommand RefreshCommand { get; }

    public ICommand CopyAddressCommand { get; }

    public ICommand ConnectCommand { get; }

    /// <summary>行尾「⋯」菜单：复制这台设备的地址。</summary>
    public ICommand CopyDeviceAddressCommand { get; }

    /// <summary>行尾「⋯」菜单：忘记这台设备（从设备库删掉）。</summary>
    public ICommand ForgetCommand { get; }

    public ICommand AddManualCommand { get; }

    private async Task ToggleSearchAsync()
    {
        if (_busy)
        {
            return;
        }

        SetBusy(true);
        try
        {
            if (_host.Discovery.IsRunning)
            {
                await _host.Discovery.StopAsync();
                _host.Log.Info("Discovery", "用户停止搜索");
            }
            else
            {
                await Task.Run(() => _host.Discovery.Start());
                _host.Log.Info("Discovery", "用户开始搜索");
            }
        }
        catch (Exception ex)
        {
            SetError("切换搜索状态失败：" + ex.Message);
            _host.Log.Exception("Discovery", ex, "切换搜索状态失败");
        }
        finally
        {
            SetBusy(false);
            Reload();
        }
    }

    private async Task RefreshAsync()
    {
        if (_busy)
        {
            return;
        }

        SetBusy(true);
        try
        {
            if (!_host.Discovery.IsRunning)
            {
                await Task.Run(() => _host.Discovery.Start());
            }

            await _host.Discovery.RefreshAsync();
        }
        catch (Exception ex)
        {
            SetError("刷新设备失败：" + ex.Message);
            _host.Log.Exception("Discovery", ex, "刷新设备失败");
        }
        finally
        {
            SetBusy(false);
            Reload();
        }
    }

    private void CopyAddress()
    {
        try
        {
            Clipboard.SetText($"http://{LocalAddress}/");
            _host.Log.Info("Device", $"已复制本机地址 http://{LocalAddress}/");
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Device", ex, "复制地址失败");
        }
    }

    private void Connect(object? parameter)
    {
        if (parameter is not DeviceInfo device)
        {
            return;
        }

        // 已连接的设备，这颗按钮就是「断开」：真的断链（关 TCP + 暂停自动重连 + 拒收连回），
        // 不是只改列表状态 —— 以前只 MarkDisconnected，TCP 还挂着，手机照旧推通知（2026-12-15 用户现场）。
        if (device.IsConnected)
        {
            _host.DisconnectDevice(device);
            SetError(string.Empty);
            Reload();
            return;
        }

        try
        {
            SetError(string.Empty);
            _host.ResumeDevice(device.Address);
            _host.Discovery.ReconnectNow(device.Address, "用户点了连接");
            _host.Log.Info("Device", $"向 {device.EndpointText} 发起连接");
        }
        catch (Exception ex)
        {
            SetError("连接失败：" + ex.Message);
            _host.Log.Exception("Device", ex, $"连接 {device.EndpointText} 失败");
        }
    }

    private void CopyDeviceAddress(object? parameter)
    {
        if (parameter is not DeviceInfo device)
        {
            return;
        }

        try
        {
            Clipboard.SetText(device.EndpointText);
            _host.Log.Info("Device", $"已复制设备地址 {device.EndpointText}");
        }
        catch (Exception ex)
        {
            SetError("复制地址失败：" + ex.Message);
        }
    }

    private void Forget(object? parameter)
    {
        if (parameter is not DeviceInfo device)
        {
            return;
        }

        try
        {
            if (device.IsConnected)
            {
                // 忘记 = 断开 + 移出列表：链路也要真断，否则设备没了连接还挂着。
                _host.DisconnectDevice(device);
            }

            _host.Devices.Remove(device.Id);
            _host.Log.Info("Device", $"已忘记设备 {LogSensitive.Text(device.DisplayName)}");
            Reload();
        }
        catch (Exception ex)
        {
            SetError("忘记设备失败：" + ex.Message);
            _host.Log.Exception("Device", ex, $"忘记 {LogSensitive.Text(device.DisplayName)} 失败");
        }
    }

    /// <summary>手动添加：接受 <c>IP</c> 或 <c>IP:端口</c>，加进设备库后立刻拨一次。</summary>
    private void AddManual()
    {
        var raw = ManualAddress.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            SetError("请输入 IP 或 IP:端口");
            return;
        }

        var address = raw;
        var port = _host.Settings.Current.LanPort;
        var colon = raw.LastIndexOf(':');
        if (colon > 0 && int.TryParse(raw[(colon + 1)..], out var parsedPort))
        {
            address = raw[..colon];
            port = parsedPort;
        }

        if (!IPAddress.TryParse(address, out _))
        {
            SetError("IP 地址格式不正确");
            return;
        }

        try
        {
            SetError(string.Empty);
            var device = _host.Devices.AddManual(address, port);
            ManualAddress = string.Empty;
            // 手动加回来 = 用户想连：解除之前「断开」留下的拒收/暂停。
            _host.ResumeDevice(address);
            _host.Discovery.ReconnectNow($"{address}:{port}", "手动添加的设备");
            _host.Log.Info("Device", $"手动添加 {address}:{port}（{LogSensitive.Text(device.DisplayName)}）");
            Reload();
        }
        catch (Exception ex)
        {
            SetError("手动添加失败：" + ex.Message);
            _host.Log.Exception("Device", ex, $"手动添加 {address}:{port} 失败");
        }
    }

    // ── 内部 ────────────────────────────────────────────────────────────

    private void SetError(string message)
    {
        _errorText = message;
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(HasError));
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        OnPropertyChanged(nameof(SearchButtonText));
        _toggleSearchCommand.RaiseCanExecuteChanged();
        _refreshCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// 事件合并：250ms 内的多次变化只重排一次。
    /// 事件来自发现/存储的后台线程，DispatcherTimer 不能跨线程 Start —— 先弹回 UI 线程。
    /// </summary>
    private void RequestRefresh()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            StartRefreshTimer();
            return;
        }

        dispatcher.BeginInvoke(StartRefreshTimer);
    }

    private void StartRefreshTimer()
    {
        if (!_refreshTimer.IsEnabled)
        {
            _refreshTimer.Start();
        }
    }

    private void Reload()
    {
        var wanted = _host.Devices.All
            .OrderByDescending(d => d.IsConnected)
            .ThenByDescending(d => d.IsOnline)
            .ThenBy(d => d.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        // 只补差不动整体：直接 Clear+Add 会让滚动位置和选中态每次都重置
        for (var i = Devices.Count - 1; i >= 0; i--)
        {
            if (!wanted.Any(d => d.Id == Devices[i].Id))
            {
                Devices.RemoveAt(i);
            }
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            var device = wanted[i];
            var index = -1;
            for (var j = 0; j < Devices.Count; j++)
            {
                if (Devices[j].Id == device.Id)
                {
                    index = j;
                    break;
                }
            }

            if (index < 0)
            {
                Devices.Insert(i, device);
            }
            else if (index != i)
            {
                Devices.Move(index, i);
            }
        }

        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(DiscoveryHint));
        OnPropertyChanged(nameof(IsSearching));
        OnPropertyChanged(nameof(LocalAddress));
        OnPropertyChanged(nameof(ServiceStateText));
    }

    private static string LocalIp()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(address.Address))
                    {
                        return address.Address.ToString();
                    }
                }
            }
        }
        catch
        {
            // 拿不到就用占位，别让首页崩
        }

        return "127.0.0.1";
    }
}
