using System.Windows;
using OHelper.Core.Infrastructure;

namespace OHelper.Wpf.Earbuds;

/// <summary>
/// 耳机面板的宿主：把 TwsController 的设备层（设置 / 多品牌会话 / 自动识别）挂到本程序里。
///
/// <para>只做三件事：持有 <see cref="SettingsStore"/> 与 <see cref="DeviceHub"/>；
/// 会话事件投到 WPF 的 UI 线程；记住上次连接的耳机（配置文件与独立版共用
/// <c>%APPDATA%\VivoPodsCC\config.ini</c>，两边不打架）。</para>
///
/// <para>托盘 / 全局热键 / 控制中心跟随属于独立版自己的入口，快捷面板里不需要，
/// 因此这里不启动它们 —— 面板由主窗口的按钮打开。</para>
/// </summary>
public sealed class EarbudsHost
{
    private static EarbudsHost? _current;
    private static readonly object Gate = new();

    private AutoConnectManager? _auto;
    private List<DeviceInfo> _lastSnapshot = new();

    /// <summary>快捷面板 / 耳机页共用的单例（第一次访问时初始化）。</summary>
    public static EarbudsHost Current
    {
        get
        {
            lock (Gate)
            {
                return _current ??= new EarbudsHost();
            }
        }
    }

    private EarbudsHost()
    {
        Settings = new SettingsStore();
        Hub = new DeviceHub(action =>
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.BeginInvoke(action);
            }
        });

        Hub.ConnectedChanged += OnConnectedChanged;
        EnsureAutoDetect();
    }

    public SettingsStore Settings { get; }

    public DeviceHub Hub { get; }

    /// <summary>自动识别当前是否开着（面板上要显示这一项）。</summary>
    public bool AutoDetectEnabled => _auto?.Enabled ?? false;

    /// <summary>连接上耳机后是否自动弹出快捷面板的精简耳机卡（在快捷面板耳机页齿轮菜单里控制，默认开）。</summary>
    public bool ConnectPopupEnabled
    {
        get => Settings.GetBool("connect_popup", true);
        set => Settings.Set("connect_popup", value);
    }

    public event Action<string>? HintChanged;
    public event Action<bool>? AutoDetectChanged;

    /// <summary>耳机连接成功后请求 UI 弹出精简耳机卡（由 connect_popup 控制）。</summary>
    public event Action<DeviceInfo>? AutoShowRequested;

    public string DetectHint { get; private set; } = "";

    /// <summary>启动后台自动扫描（默认关闭；开启后只扫已连接耳机，连接成功再弹面板）。</summary>
    public void StartAutoDetect()
    {
        EnsureAutoDetect();
        if (_auto?.Enabled == true)
        {
            _auto.Start();
        }
    }

    private void EnsureAutoDetect()
    {
        if (_auto is not null)
        {
            return;
        }

        var enabled = Settings.GetBool("auto_scan_popup", true);

        _auto = new AutoConnectManager(Hub, Settings) { AutoShow = enabled };
        _auto.Hint += hint => SetHint(hint);
        _auto.SnapshotChanged += devices => _lastSnapshot = devices;
        _auto.AutoConnected += info =>
        {
            AppLog.Runtime($"[earbuds] 自动扫描到已连接耳机：{LogSensitive.Text(info.Name)}（{LogSensitive.Text(info.Mac)}）");
            Hub.ConnectDevice(info);
            // 弹窗统一走 OnConnectedChanged：等真的连上后再弹，手动选择设备也生效。
        };

        _auto.SetEnabled(enabled);
        AutoDetectChanged?.Invoke(enabled);
    }

    public void SetAutoDetect(bool enabled)
    {
        EnsureAutoDetect();
        Settings.Set("auto_scan_popup", enabled);
        Settings.Set("auto_detect", enabled);
        _auto?.SetEnabled(enabled);

        if (enabled)
        {
            _auto?.Start();
        }
        else
        {
            _auto?.Stop();
        }

        AutoDetectChanged?.Invoke(enabled);
        AppLog.Runtime($"耳机自动扫描/弹窗：{(enabled ? "开" : "关")}");
    }

    /// <summary>接上次连接的耳机（面板第一次打开时调一次；没有记录就什么都不做）。</summary>
    /// <param name="onlyWhenConnected">
    /// true = 仅在系统已检测到这副耳机处于已连接状态时才建 RFCOMM（面板首开自动回连用，
    /// 避免耳机不在身边时空等 5s 报 WSA 10060）；false = 用户手动「重新连接」时直接尝试。
    /// </param>
    public void TryConnectLast(bool onlyWhenConnected = true)
    {
        if (Hub.Info is not null)
        {
            return;
        }

        var mac = Settings.Get("last_device_mac");
        var name = Settings.Get("last_device_name");
        var vendor = VendorNames.FromKey(Settings.Get("last_device_vendor"));

        if (mac.Length == 0 || name.Length == 0 || !DeviceCatalog.IsSupported(name))
        {
            return;
        }

        if (vendor == Vendor.Unknown)
        {
            DeviceCatalog.TryDetect(name, out vendor, out _);
        }

        if (vendor == Vendor.Unknown)
        {
            return;
        }

        if (onlyWhenConnected)
        {
            // [!!!] 不要直接对「上次记录」建 RFCOMM：上次设备不在身边/耳机已放进充电盒时，
            //   Windows 的蓝牙 connect 会空等约 5s 再抛 WSA 10060，日志里留下一条吓人的
            //   「RFCOMM 连接失败」，面板首开也被拖慢。先看系统当前是否真的已连上这副耳机；
            //   没连上就跳过自动回连（用户仍可在「选择设备」里手动发起）。
            var plainMac = new string(mac.Where(char.IsLetterOrDigit).ToArray());
            try
            {
                var connected = BluetoothEnumerator.ListConnectedEarbuds();
                if (!connected.Any(d => string.Equals(d.PlainMac, plainMac, StringComparison.OrdinalIgnoreCase)))
                {
                    AppLog.Runtime("[earbuds] 上次设备当前未处于已连接状态，跳过自动回连");
                    return;
                }
            }
            catch (Exception ex)
            {
                AppLog.Runtime($"[earbuds] 回连前查询蓝牙连接状态失败，跳过此次自动回连：{ex.Message}");
                return;
            }
        }

        AppLog.Runtime($"[earbuds] 回连上次设备：{LogSensitive.Text(name)}（{LogSensitive.Text(mac)}）");
        Hub.ConnectDevice(new DeviceInfo(name, mac, vendor));
    }

    /// <summary>「选择设备」：已配对且受支持的耳机；枚举失败时退回最近一次自动识别结果。</summary>
    public List<DeviceInfo> ListCandidateDevices()
    {
        try
        {
            var paired = BluetoothEnumerator.ListSupportedPaired();
            if (paired.Count > 0)
            {
                return paired;
            }
        }
        catch (Exception ex)
        {
            AppLog.Runtime($"枚举已配对耳机失败：{ex.Message}");
        }

        return _lastSnapshot;
    }

    public void ConnectDemo(Vendor vendor)
    {
        Hub.ConnectDemo(vendor);
    }

    public void Shutdown()
    {
        try { _auto?.Stop(); } catch { /* 忽略 */ }
        try { Hub.Disconnect(); } catch { /* 忽略 */ }
        try { Settings.Flush(); } catch { /* 忽略 */ }
    }

    private void OnConnectedChanged(bool connected)
    {
        var info = Hub.Info;
        if (!connected || info is null || info.IsDemo)
        {
            return;
        }

        Settings.Set("last_device_mac", info.Mac);
        Settings.Set("last_device_name", info.Name);
        Settings.Set("last_device_vendor", VendorNames.ToKey(info.Vendor));

        if (ConnectPopupEnabled)
        {
            AutoShowRequested?.Invoke(info);
        }
    }

    private void SetHint(string hint)
    {
        DetectHint = hint;
        HintChanged?.Invoke(hint);
    }
}

