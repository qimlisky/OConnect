using OConnect.Core.Infrastructure;

namespace OConnect.Core.Models;

/// <summary>设备是怎么被发现的。对应 SPEC 06 的多条发现通路。</summary>
public enum DeviceChannel
{
    /// <summary>局域网 mDNS / SSDP 发现（原版主通道）。</summary>
    Lan = 0,

    /// <summary>OConnect 自带 UDP 广播（本重写版的点对点发现，PC<->PC/自制手机端）。</summary>
    Beacon = 1,

    /// <summary>adb 检测到的 USB 设备。</summary>
    Usb = 2,

    /// <summary>手动添加的 IP:端口。</summary>
    Manual = 3,
}

public enum DeviceState
{
    Offline = 0,
    Online = 1,
    Connecting = 2,
    Connected = 3,
}

/// <summary>
/// 一台对端设备。既作为持久化记录，也直接作为 UI 绑定对象（实现 INotifyPropertyChanged）。
/// </summary>
public sealed class DeviceInfo : ObservableObject
{
    private string _name = string.Empty;
    private string _model = string.Empty;
    private string _address = string.Empty;
    private int _port;
    private DeviceChannel _channel;
    private DeviceState _state = DeviceState.Online;
    private DateTimeOffset _lastSeen = DateTimeOffset.Now;
    private bool _isPaired;
    private string _osVersion = string.Empty;
    private DateTimeOffset? _lastConnected;
    private int _connectCount;
    private string _identityToken = string.Empty;

    /// <summary>稳定标识。优先用设备自报 id，其次 MAC，最后 address:port。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 设备码（TOFU 身份簿派生，如 <c>K7F-2Q9</c>）。只有拿到稳定自报 id（<c>scp-</c>/<c>adb-</c>）
    /// 的设备才有；只有 IP 的通路留空。它是**标识**不是认证凭据。
    /// </summary>
    public string IdentityToken
    {
        get => _identityToken;
        set
        {
            if (SetProperty(ref _identityToken, value))
            {
                OnPropertyChanged(nameof(IdentitySuffix));
            }
        }
    }

    /// <summary>绑定用后缀：有设备码时是 <c>" · K7F-2Q9"</c>，没有就是空串（连分隔点一起省掉）。</summary>
    public string IdentitySuffix => string.IsNullOrEmpty(_identityToken) ? string.Empty : " · " + _identityToken;

    /// <summary>展示名（用户可重命名）。</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value))
            {
                OnPropertyChanged(nameof(DisplayName));
            }
        }
    }

    public string Model
    {
        get => _model;
        set => SetProperty(ref _model, value);
    }

    public string Manufacturer { get; set; } = string.Empty;

    /// <summary>IPv4 地址。</summary>
    public string Address
    {
        get => _address;
        set
        {
            if (SetProperty(ref _address, value))
            {
                OnPropertyChanged(nameof(DisplayName));
                OnPropertyChanged(nameof(EndpointText));
            }
        }
    }

    public int Port
    {
        get => _port;
        set
        {
            if (SetProperty(ref _port, value))
            {
                OnPropertyChanged(nameof(EndpointText));
                // CanConnect / NeedPhoneAction 依赖 SupportsLanHttp / CanDialOnet，而它们看 Port
                OnPropertyChanged(nameof(CanConnect));
                OnPropertyChanged(nameof(NeedPhoneAction));
            }
        }
    }

    public DeviceChannel Channel
    {
        get => _channel;
        set
        {
            if (SetProperty(ref _channel, value))
            {
                OnPropertyChanged(nameof(ChannelText));
            }
        }
    }

    public DeviceState State
    {
        get => _state;
        set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(StateText));
                OnPropertyChanged(nameof(IsConnected));
                OnPropertyChanged(nameof(IsOnline));
                OnPropertyChanged(nameof(ConnectionSummary));
                OnPropertyChanged(nameof(CanConnect));
                OnPropertyChanged(nameof(NeedPhoneAction));
            }
        }
    }

    public DateTimeOffset LastSeen
    {
        get => _lastSeen;
        set
        {
            if (SetProperty(ref _lastSeen, value))
            {
                OnPropertyChanged(nameof(LastSeenText));
            }
        }
    }

    public bool IsPaired
    {
        get => _isPaired;
        set
        {
            if (SetProperty(ref _isPaired, value))
            {
                OnPropertyChanged(nameof(PairedText));
            }
        }
    }

    public string MacAddress { get; set; } = string.Empty;

    /// <summary>
    /// 最近一次**真的连上**的时刻（从没连过 = null）。
    /// 和 <see cref="LastSeen"/>（被发现）是两件事：设备可以一直在线但从没连过。
    /// 「连接过的设备」就是这一项不为 null 的设备，主界面里固定排在第一行。
    /// </summary>
    public DateTimeOffset? LastConnected
    {
        get => _lastConnected;
        set
        {
            if (SetProperty(ref _lastConnected, value))
            {
                OnPropertyChanged(nameof(HasConnected));
                OnPropertyChanged(nameof(LastConnectedText));
                OnPropertyChanged(nameof(ConnectionSummary));
            }
        }
    }

    /// <summary>累计连上过几次（≥1 即「连接过的设备」）。</summary>
    public int ConnectCount
    {
        get => _connectCount;
        set
        {
            if (SetProperty(ref _connectCount, value))
            {
                OnPropertyChanged(nameof(ConnectionSummary));
            }
        }
    }

    /// <summary>是否连接过（历史记录）。注意 ≠ 当前已连接，当前是否连上看 <see cref="IsConnected"/>。</summary>
    public bool HasConnected => _lastConnected is not null;

    /// <summary>「上次连接 3 小时前」这种可读文案；没连过返回空串。</summary>
    public string LastConnectedText => _lastConnected is { } time ? Relative(time) : string.Empty;

    /// <summary>
    /// 我的设备列表里那一行状态文案：已连接 / 连接中 / 上次连接 x 前 · 共 n 次。
    /// </summary>
    public string ConnectionSummary => State switch
    {
        DeviceState.Connected => "已连接",
        DeviceState.Connecting => "正在连接…",
        _ => _lastConnected is { } time
            ? $"上次连接 {Relative(time)}" + (_connectCount > 1 ? $" · 共 {_connectCount} 次" : string.Empty)
            : "未连接过",
    };

    public string OsVersion
    {
        get => _osVersion;
        set => SetProperty(ref _osVersion, value);
    }

    /// <summary>mDNS 服务类型（诊断用，例如 _http._tcp）。</summary>
    public string ServiceType { get; set; } = string.Empty;

    /// <summary>是否为手机（按厂商/型号粗略判断，用于 UI 图标）。</summary>
    public bool IsPhone =>
        Manufacturer.Contains("OPPO", StringComparison.OrdinalIgnoreCase) ||
        Manufacturer.Contains("OnePlus", StringComparison.OrdinalIgnoreCase) ||
        Manufacturer.Contains("realme", StringComparison.OrdinalIgnoreCase) ||
        Manufacturer.Contains("Xiaomi", StringComparison.OrdinalIgnoreCase) ||
        Manufacturer.Contains("Redmi", StringComparison.OrdinalIgnoreCase) ||
        Manufacturer.Contains("HUAWEI", StringComparison.OrdinalIgnoreCase) ||
        Manufacturer.Contains("vivo", StringComparison.OrdinalIgnoreCase) ||
        OsVersion.Contains("Android", StringComparison.OrdinalIgnoreCase) ||
        Model.Contains("Phone", StringComparison.OrdinalIgnoreCase);

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Address : Name;

    public string EndpointText => Port > 0 ? $"{Address}:{Port}" : Address;

    public bool IsConnected => State == DeviceState.Connected;

    /// <summary>
    /// 是否为可由 PC 主动拨号的 ONet/SCP 手机设备（10152 是 ONet 控制口，不是 LAN HTTP）。
    /// </summary>
    public bool CanDialOnet =>
        Port > 0
        && (Port == 10152
            || string.Equals(ServiceType, "scp.device", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 这一行该不该显示「连接」按钮：能由我们拨过去（LAN HTTP 或 ONet/SCP 10152）**且**当前没连上。
    /// <para>手机 10152 不是 LAN HTTP（<see cref="SupportsLanHttp"/> 为 false），但 PC 可以主动拨
    /// ONet 10152；以前这里只看 SupportsLanHttp，手机卡片被误判成「等待手机发起」且没有连接按钮。</para>
    /// </summary>
    public bool CanConnect => (SupportsLanHttp || CanDialOnet) && !IsConnected;

    /// <summary>
    /// 这一行该不该显示「等手机发起」：确实不能由 PC 主动拨过去、且还没连上。
    /// ONet/SCP 手机已归入 <see cref="CanConnect"/>，不再显示这句。
    /// </summary>
    public bool NeedPhoneAction => !CanConnect && !IsConnected;

    public bool IsOnline => State is DeviceState.Online or DeviceState.Connected;

    public string StateText => State switch
    {
        DeviceState.Connected => "已连接",
        DeviceState.Connecting => "连接中",
        DeviceState.Online => "在线",
        _ => "离线",
    };

    public string ChannelText => Channel switch
    {
        DeviceChannel.Lan => "局域网",
        DeviceChannel.Beacon => "O+ 广播",
        DeviceChannel.Usb => "USB",
        _ => "手动",
    };

    public string PairedText => IsPaired ? "已配对" : "未配对";

    public string LastSeenText
    {
        get
        {
            var span = DateTimeOffset.Now - LastSeen;
            if (span.TotalSeconds < 60)
            {
                return "刚刚";
            }

            if (span.TotalMinutes < 60)
            {
                return $"{(int)span.TotalMinutes} 分钟前";
            }

            if (span.TotalHours < 24)
            {
                return $"{(int)span.TotalHours} 小时前";
            }

            return LastSeen.LocalDateTime.ToString("MM-dd HH:mm");
        }
    }

    /// <summary>由地址/端口确定 endpoint 的唯一键。</summary>
    public string EndpointKey => $"{Address}:{Port}";

    public string BaseUrl => $"http://{Address}:{Port}/";

    /// <summary>
    /// 能不能用本项目的局域网 HTTP 协议访问它。
    /// <para>[!] 2026-11-27 实证：手机 10152 是 ONet 控制口，不是 HTTP。
    /// <c>http://手机:10152/api/files</c> 实测 5 秒超时，8080 返回 404；
    /// 手机文件浏览/下载只能走 OPPO 官方 <c>file.*</c>（DataBus 46999），
    /// 不能把手机当成 LAN HTTP 对端。这个属性同时决定文件页走 LAN 还是 OPPO 模式，
    /// 所以手机必须为 false。</para>
    /// <para>上传能力单独看 <see cref="SupportsDirectUpload"/>，不要再用这个属性拦上传。</para>
    /// </summary>
    public bool SupportsLanHttp =>
        Port > 0
        && !IsPhone
        && !string.Equals(ServiceType, "scp.device", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 能不能用本项目的 <c>POST /api/upload</c> 直接发文件。
    /// 只对 LAN HTTP 对端（PC / 自建服务）成立；手机 10152（ONet 控制口）和
    /// 手机 8080（OShare 控制面）都没有这个端点，TCP 能连上但永远等不到 HTTP 响应，
    /// 任务会停在 0%。这里只拦上传，不影响手机走官方 <c>file.*</c> 浏览/下载。
    /// </summary>
    public bool SupportsDirectUpload =>
        SupportsLanHttp
        && !IsPhone
        && Port != 10152
        && Port != 8080;

    /// <summary>「刚刚 / 12 分钟前 / 3 小时前 / 10-31 21:20」。</summary>
    private static string Relative(DateTimeOffset when)
    {
        var span = DateTimeOffset.Now - when;
        if (span.TotalSeconds < 60)
        {
            return "刚刚";
        }

        if (span.TotalMinutes < 60)
        {
            return $"{(int)span.TotalMinutes} 分钟前";
        }

        if (span.TotalHours < 24)
        {
            return $"{(int)span.TotalHours} 小时前";
        }

        return when.LocalDateTime.ToString("MM-dd HH:mm");
    }

    public DeviceInfo Clone()
    {
        return new DeviceInfo
        {
            Id = Id,
            Name = Name,
            Model = Model,
            Manufacturer = Manufacturer,
            Address = Address,
            Port = Port,
            Channel = Channel,
            State = State,
            LastSeen = LastSeen,
            IsPaired = IsPaired,
            LastConnected = LastConnected,
            ConnectCount = ConnectCount,
            MacAddress = MacAddress,
            OsVersion = OsVersion,
            ServiceType = ServiceType,
        };
    }
}
