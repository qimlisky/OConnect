using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OHelper.Core.Discovery;
using OHelper.Core.Infrastructure;
using OHelper.Core.Models;
using OHelper.Core.Net;

namespace OHelper.Core.Devices;

/// <summary>
/// 设备发现总控。四条通路并行，谁先发现算谁的：
///   1. mDNS（原版主通道，`_http._tcp` 等标准服务类型）
///   2. SSDP/UPnP（辅助）
///   3. OHelper 自带 UDP 广播（本重写版的点对点发现端口，PC<->PC 立即可用）
///   4. adb（USB 已连接设备，只要求手机开了 USB 调试）
///
/// 所有逻辑都在局域网内完成，**不访问任何云服务**。
/// </summary>
public sealed class DeviceDiscoveryService : IAsyncDisposable
{
    /// <summary>OHelper 广播端口（UDP）。</summary>
    public const int BeaconPort = 47821;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly string[] RelevantHints =
    {
        "oplus", "oppo", "o+", "oneplus", "realme", "devicespace", "oshare", "ocolink", "ohelper",
    };

    private readonly LogService _log;
    private readonly SettingsService _settings;
    private readonly DeviceStore _store;
    private readonly LanLinkService _lan;
    private readonly AdbService _adb;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastBeaconReply = new();

    /// <summary>同一台设备 5 分钟内只提一次 Info，避免扫网段时日志被同一台机器刷满。</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _scpLogged = new();

    /// <summary>已经在日志里提示过「AD 不是从手机来的」那些设备（每台只提示一次）。</summary>
    private readonly ConcurrentDictionary<string, byte> _foreignAdLogged = new();

    /// <summary>主动拨号的下次允许时间（按 IP）。成功一次也隔 30s，避免连接被对端拒掉后每轮狂拨。</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _nextConnectAt = new();

    /// <summary>连续未应答次数，用来做指数退避。</summary>
    private readonly ConcurrentDictionary<string, int> _connectFails = new();

    /// <summary>
    /// 被对端明确拒绝（<c>accept connection conflict</c> / <c>reject</c>）的地址：60s 内不再拨。
    /// 手机 SCP 仲裁只允许一条 accept 连接（<c>xf/t3.java</c>），已有连接时再拨必被拒。
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _rejectedUntil = new();

    /// <summary>
    /// 自动连接开关：无感连接 = true（默认）；有感连接 = false，只在设备页由用户手动点「连接」
    /// 或手动输入 IP 时才拨号。由 AppHost 按 Settings.Current.ConnectionMode 同步。
    /// </summary>
    public bool AutoConnectEnabled { get; set; } = true;

    /// <summary>
    /// 首次连接前向用户确认 / 查询信任：
    /// 参数 (address, deviceId)，返回 true 才允许拨号。已信任设备由 AppHost 直接放行不弹框；
    /// 未信任设备由电脑端弹首次连接确认（自动拨号路径已先由 TrustedPeerCheck 拦截，
    /// 这里实际覆盖用户手动选择设备/手动输入 IP 的首次连接）。未设置时按放行处理（向后兼容）。
    /// </summary>
    public Func<string, string?, Task<bool>>? OutboundDeviceApproval { get; set; }

    /// <summary>
    /// 自动拨号前的信任判断：参数 (address, deviceId)，返回 true 才允许自动连接。
    /// 未信任设备只留在设备列表里，不再自动拨号/自动弹电脑端确认框；由用户手动选择设备后
    /// 再走 <see cref="OutboundDeviceApproval"/> 的首次确认流程并写入信任。
    /// 只作用于自动拨号（manual=false），用户手动连接不受影响。
    /// </summary>
    public Func<string, string?, bool>? TrustedPeerCheck { get; set; }

    /// <summary>
    /// 按「本次拨号前是否已信任」决定本次 sync 声明的 linkType：
    /// 已信任 → USB(3) 命中手机免弹分支；未信任/首次 → WLAN(1) 走手机正常确认。
    /// 在首次确认回调**之前**取值，避免「允许并记住」刚写入的信任影响本次拨号。
    /// 有感连接（manual）不调用，始终走默认 WLAN。
    /// </summary>
    public Func<string, string?, int>? OutboundLinkTypeResolver { get; set; }

    /// <summary>同一时刻只拨一条（10152 上一条就够，多了手机侧会互相顶）。</summary>
    private int _connecting;

    /// <summary>
    /// 主动拨号的目标（10152 主通道实例）。手机**不会**因为我们广播就主动连 ——
    /// 实测 2026-11-01 08:55 启动后 8 分钟内手机一次都没连过；官方也是 PC 主动拨
    /// （core-daemon.log 的 <c>request_connect_smart</c>）。不设置时只是不自动连，其余功能不受影响。
    /// </summary>
    public OnetChannel? Onet { get; set; }

    /// <summary>ODMF 服务（7236）：拨号门槛要看它有没有存活的已配对会话（别在投屏中再拨）。</summary>
    public OdmfServer? Odmf { get; set; }

    /// <summary>DataBus 通道（46999）：853 会话跨投屏轮次存活，也是「对端已有连接」的判据。</summary>
    public OnetChannel? DataBus { get; set; }

    /// <summary>
    /// 自动拨号闸门：返回 false 表示「程序还在初始化，先别拨」。由 App 层注入
    /// （<c>AppServices</c> 用 <c>IsReady</c> 回答）。
    ///
    /// <para>[!!] 为什么要这道闸（2026-11-03 22:21 死机）：发现服务一起来就在 300~900ms 内
    /// 拨号，手机 4 秒后就把媒体面推过来，而主窗口还在做第一次布局 —— 确认框要在 UI 线程
    /// `new Window()`，两件事撞在一起 UI 线程就卡死了（视频帧停在 #2、日志停在 ping）。</para>
    ///
    /// <para>被闸住的地址**记下来**，<see cref="KickDeferredConnect"/> 在初始化完成时补拨一次，
    /// 否则要白等下一轮扫描（20~30s），用户感知就是「启动后半天连不上」。</para>
    /// </summary>
    public Func<bool>? AutoConnectGate { get; set; }

    /// <summary>被初始化闸门挡下的拨号目标（最后一个；多台设备时也只补最近这台）。</summary>
    private (string Address, int Port, string? DeviceId, string? Reason, bool Manual)? _deferredConnect;

    /// <summary><see cref="_deferredConnect"/> 在读循环线程和 UI 线程都有读写。</summary>
    private readonly object _deferredGate = new();

    /// <summary>初始化闸门是否已经打过「先压住，等就绪再拨」这条 Info（只打一次）。</summary>
    private bool _gateLogged;

    /// <summary>
    /// 已经打过「这个地址是本机，不拨」提示的地址（每台只报一次，否则每轮扫描刷一条）。
    /// 2026-11-04：本机第二张网卡（10.1.1.10 = PC-01）会被自己的广播扫出来，
    /// 之前每 20s 拨一次「自己」，12s 超时后还把失败记到手机的退避上。
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _selfSkipped = new();

    /// <summary>已经打过「非手机设备不拨号」提示的 deviceId（每台只报一次）。</summary>
    private readonly ConcurrentDictionary<string, byte> _notPhoneSkipped = new();

    /// <summary>
    /// 用户显式断开过的地址（归一化 IP）：自动拨号一律跳过，直到用户再点「连接」
    /// （<see cref="ResumeAutoConnect"/>）。不压住的话，SCP 广播每 ~20s 触发一次
    /// KickAutoConnect，「断开」撑不过一轮发现循环。
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _userDisconnected = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>用户断开了这台设备：压住对它的自动拨号（拒收连入由 OnetChannel.RefusePeer 负责）。</summary>
    public void SuppressAutoConnect(string address)
    {
        var ip = PeerAddress.Normalize(address);
        if (ip.Length > 0)
        {
            _userDisconnected[ip] = 0;
            _log.Info("Session", $"暂停自动连接：{ip}（用户断开/忘记；点「连接」恢复）");
        }
    }

    /// <summary>恢复对这台设备的自动拨号（用户点「连接」时调用）。</summary>
    public void ResumeAutoConnect(string address)
    {
        var ip = PeerAddress.Normalize(address);
        if (ip.Length > 0 && _userDisconnected.TryRemove(ip, out _))
        {
            _log.Info("Session", $"恢复自动连接：{ip}");
        }
    }

    /// <summary>初始化完成时补一次被闸住的拨号（幂等，没有待拨目标就什么都不做）。</summary>
    public void KickDeferredConnect()
    {
        (string Address, int Port, string? DeviceId, string? Reason, bool Manual)? deferred;

        lock (_deferredGate)
        {
            deferred = _deferredConnect;
            _deferredConnect = null;
            _gateLogged = false;
        }

        if (deferred is not { } target)
        {
            return;
        }

        _log.Debug("Discovery", $"初始化完成 —— 补发初始化期间压住的拨号 {target.Address}:{target.Port}");
        KickAutoConnect(target.Address, target.Port, target.DeviceId, target.Reason, target.Manual);
    }

    /// <summary>
    /// 设备级通道全部断开时**立刻**重拨一次（不等扫网段那 20/30s 节拍）。
    ///
    /// <para>为什么需要：手机每条 DataBus 会话最多发 256 帧（`t` 到 255 之后再无任何字节，
    /// TCP 也不给 FIN），我们在到顶时主动断开重建。若只等发现循环，剪贴板/通知要空 20–30 秒；
    /// 这里立刻补一次拨号，手机随即重新建 10152 + 46999，空窗能压到 1~2 秒。</para>
    /// </summary>
    public void ReconnectNow(string? address, string? reason = null)
    {
        DeviceInfo? device = null;
        foreach (var candidate in _store.All)
        {
            if (!candidate.IsPhone || candidate.Port <= 0 || string.IsNullOrEmpty(candidate.Address))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(address) && !PeerAddress.Same(candidate.Address, address))
            {
                continue;
            }

            device = candidate;
            break;
        }

        if (device is null)
        {
            _log.Debug("Discovery", $"立刻重拨：设备库里没有可拨的手机（{reason}）");
            return;
        }

        // 清掉一切挡路的退避：这次是「会话到顶后的正常重建」，不是失败重试。
        _connectFails.TryRemove(device.Address, out _);
        _rejectedUntil.TryRemove(device.Address, out _);
        _nextConnectAt.TryRemove(device.Address, out _);

        _log.Debug("Discovery", $"立刻重拨 {device.Address}:{device.Port}（{reason ?? "会话重建"}）");
        KickAutoConnect(device.Address, device.Port, device.Id, reason ?? "会话重建", manual: true);
    }

    private MdnsListener? _mdns;
    private SsdpListener? _ssdp;
    private ScpDiscovery? _scp;
    private UdpClient? _beaconClient;

    /// <summary>广播发送用的长生命周期 socket（不再每次广播 new 一个）。</summary>
    private UdpClient? _beaconSender;

    private CancellationTokenSource? _cts;
    private Task? _beaconLoop;
    private Task? _healthLoop;

    /// <summary>跨网段主动发现（组播在 NAT 下不通时的兜底，见 <see cref="LanSweep"/>）。</summary>
    private LanSweep? _sweep;
    private Task? _sweepLoop;

    /// <summary>从对端学到的同账号摘要（AD），落盘复用（见 <see cref="AccountDigestCache"/>）。</summary>
    private readonly AccountDigestCache _peerAccount;

    public DeviceDiscoveryService(
        LogService log,
        SettingsService settings,
        DeviceStore store,
        LanLinkService lan,
        AdbService adb)
    {
        _log = log;
        _settings = settings;
        _store = store;
        _lan = lan;
        _adb = adb;
        _peerAccount = new AccountDigestCache(log);
    }

    public bool IsRunning { get; private set; }

    /// <summary>发现了一台设备（已并入设备库）。</summary>
    public event EventHandler<DeviceInfo>? DeviceFound;

    /// <summary>发现过程中的可读状态（UI 上的一行小字）。</summary>
    public event EventHandler<string>? StatusChanged;

    /// <summary>见过的 mDNS 服务类型（诊断用）。</summary>
    public ConcurrentDictionary<string, int> SeenServiceTypes { get; } = new();

    public int BeaconCount { get; private set; }

    public int MdnsCount { get; private set; }

    public int SsdpCount { get; private set; }

    /// <summary>通过 OPPO SDP（QUERY/ANNOUNCE）发现的设备数。</summary>
    public int ScpCount { get; private set; }

    public void Start()
    {
        if (IsRunning)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        IsRunning = true;

        // 历史版本把 SSDP 主机（Windows PC 等）当设备落过盘，启动时先清一遍，
        // 免得修复后列表里还留着那台「永远等待手机发起」的幽灵设备。
        foreach (var stale in _store.All.Where(d => d.Id.StartsWith("ssdp-", StringComparison.OrdinalIgnoreCase)
                                                    && !d.IsPhone).ToList())
        {
            _store.Remove(stale.Id);
            _log.Debug("Discovery", $"清理历史 SSDP 误登记设备：{stale.Name} @ {stale.Address}");
        }

        StartMdns();
        StartSsdp();
        StartScp();
        StartBeacon(_cts.Token);

        _beaconLoop = Task.Run(() => BeaconLoopAsync(_cts.Token));
        _healthLoop = Task.Run(() => HealthLoopAsync(_cts.Token));
        _sweep = new LanSweep(message => _log.Debug("Sweep", message));
        _sweepLoop = Task.Run(() => SweepLoopAsync(_cts.Token));

        StatusChanged?.Invoke(this, "正在搜索附近设备…");
        _log.Debug("Discovery", $"已开始设备发现（mDNS / SSDP / UDP {BeaconPort} / adb）");

        _ = RefreshAsync();
    }

    public async Task StopAsync()
    {
        if (!IsRunning)
        {
            return;
        }

        IsRunning = false;

        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // 忽略
        }

        _mdns?.Dispose();
        _mdns = null;
        _ssdp?.Dispose();
        _ssdp = null;
        _scp?.Dispose();
        _scp = null;

        try
        {
            _beaconClient?.Dispose();
        }
        catch
        {
            // 忽略
        }

        _beaconClient = null;

        try
        {
            _beaconSender?.Dispose();
        }
        catch
        {
            // 忽略
        }

        _beaconSender = null;

        foreach (var task in new[] { _beaconLoop, _healthLoop, _sweepLoop })
        {
            if (task is null)
            {
                continue;
            }

            try
            {
                await task.ConfigureAwait(false);
            }
            catch
            {
                // 停止过程中的异常无需上报
            }
        }

        _cts?.Dispose();
        _cts = null;
        _beaconLoop = null;
        _healthLoop = null;
        _sweepLoop = null;
        _sweep = null;

        StatusChanged?.Invoke(this, "已停止搜索");
        _log.Debug("Discovery", "设备发现已停止");
    }

    /// <summary>手动刷新：adb 扫描 + 探测已知设备 + 立刻广播一次。</summary>
    public async Task RefreshAsync()
    {
        await ScanAdbAsync().ConfigureAwait(false);
        SendBeacon("oclink-hello");
    }

    private void StartMdns()
    {
        try
        {
            _mdns = new MdnsListener();
            _mdns.Log += (_, message) => _log.Debug("mDNS", message);
            _mdns.Observed += (_, observation) => OnMdns(observation);
            _mdns.Start();
        }
        catch (Exception ex)
        {
            _log.Exception("Discovery", ex, "mDNS 启动失败（不影响其它发现方式）");
        }
    }

    private void StartSsdp()
    {
        try
        {
            _ssdp = new SsdpListener();
            _ssdp.Log += (_, message) => _log.Debug("SSDP", message);
            _ssdp.Observed += (_, observation) => OnSsdp(observation);
            _ssdp.Start();
        }
        catch (Exception ex)
        {
            _log.Exception("Discovery", ex, "SSDP 启动失败（不影响其它发现方式）");
        }
    }

    private void StartScp()
    {
        try
        {
            _scp = new ScpDiscovery
            {
                LocalDeviceId = BuildScpDeviceId(),
                LocalName = _settings.Current.DeviceName,
                // 改名后立即生效：每次拼 ANNOUNCE/QUERY 时重新取一遍
                LocalNameProvider = () => _settings.Current.DeviceName,
                // 上次学到的同账号摘要（AD）：带上它，对端才会认成「同账号」。
                // 算不出来，只能回显对端广播里的值，见 AccountDigestCache 头注释。
                LocalAccountDigest = _peerAccount.Current ?? string.Empty,
                // 主动发 QUERY：手机在"已被其它客户端占着"时不会主动广播，
                // 发 QUERY 才能让它在组播里回 ANNOUNCE。这是只读探测，不影响手机。
                SendQuery = true,
                // 必须应答：手机「添加新设备」是在等 ANNOUNCE，不应答它永远搜不到我们。
                // 应答里带 CSP=10152，手机会连过来；OnetChannel 负责接住并记录。
                RespondToQueries = true,
                // 已通过主通道 / ODMF / DataBus 连上手机时不再发 SENSELESS、不再提示无 ACK。
                IsPeerConnected = () => (Onet?.HasActivePeer ?? false)
                                       || (Odmf?.HasLivePairedSession ?? false)
                                       || (DataBus?.HasActivePeer ?? false),
            };

            _scp.Log += (_, message) =>
            {
                // SDP 这层的日志原来全是 Debug，被 LogLevel=Info 全过滤掉了，
                // 结果是「发现不到手机」时一眼看不出卡在哪。启动/失败/学到 AD 提到 Info/Warn。
                if (message.Contains("失败", StringComparison.Ordinal))
                {
                    _log.Warn("SDP", message);
                }
                else if (message.Contains("仍无 ACK", StringComparison.Ordinal))
                {
                    // 探测一直在发但手机不回 —— 这条是「要不要去开手机开关」的判断依据，必须 Warn
                    _log.Warn("SDP", message);
                }
                else if (message.Contains("已启动", StringComparison.Ordinal)
                         || message.Contains("采用", StringComparison.Ordinal)
                         || message.Contains("首条", StringComparison.Ordinal)
                         // 换账号/换手机的关键事件：AD 变了、全局值被纠正、启动时恢复了多台设备的 AD。
                         // 这三类必须在 Info 可见 —— 否则「换账号后连不上无感」又会变成看不见的猜谜。
                         || message.Contains("换了账号", StringComparison.Ordinal)
                         || message.Contains("全局 AD", StringComparison.Ordinal)
                         || message.Contains("同账号摘要", StringComparison.Ordinal)
                         // [!!!] SENSELESS 是无感连接的唯一触发器，但它原来落在 else 里被降成 Debug，
                         //   LogLevel=Info 下一条都看不见 —— 「日志里 SENSELESS 0 次」就是这么来的，
                         //   并不代表没发。探测日志已在 ScpDiscovery 内部按 60s 节流，不会刷屏。
                         || message.Contains("SENSELESS", StringComparison.Ordinal))
                {
                    _log.Info("SDP", message);
                }
                else
                {
                    _log.Debug("SDP", message);
                }
            };
            _scp.DeviceObserved += (_, observation) => OnScp(observation);
            _scp.SenselessAcked += (_, observation) => OnSenselessAck(observation);

            // [!!!] 把落盘的**每台设备**的 AD 回填进来（不只是全局那一个）。
            //   换过账号/换过手机之后 peer_account.json 里是多条，不回填的话重启后首轮单播
            //   会退化成全局值 —— 账号不同的那台必然判 different account_digest 丢弃；
            //   跨网段又收不到它的广播，就永远学不回来。
            //   [*] 放在 `Log` 订阅之后：那条「恢复了几台设备」是换账号是否生效的第一条判据。
            _scp.SeedDigests(_peerAccount.Entries);

            _scp.Start();
        }
        catch (Exception ex)
        {
            _log.Exception("Discovery", ex, "OPPO SDP 发现启动失败（不影响其它发现方式）");
        }
    }

    /// <summary>
    /// 跨网段主动发现循环：扫候选网段 → 对命中的地址发 QUERY → 拿到 ANNOUNCE 就并入设备库。
    /// </summary>
    /// <remarks>
    /// 为什么需要它：组播 239.255.255.250 在 NAT / 不同网段下根本到不了对端
    /// （本机 10.1.1.10 与手机 192.168.1.10 就是这种）。官方靠云端下发对端 IP 规避这一点
    /// （`register_local_net_info` 上传自己 ipv4，云回 `NetRegisterPacket` 带对方 ipv4），
    /// 我们不接云，改为扫网段 + 单播 TCP 10150 探测。
    /// 候选网段 = 本机网卡 /24 ∪ traceroute 前几跳的私有网段 ∪ 上次连成功的地址。
    /// </remarks>
    private async Task SweepLoopAsync(CancellationToken ct)
    {
        // 先让组播跑一会儿：同网段场景它更快，扫网段只作兜底
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        IReadOnlyList<string> routeCidrs = Array.Empty<string>();
        var round = 0;

        while (!ct.IsCancellationRequested)
        {
            var sweep = _sweep;
            var scp = _scp;
            if (sweep is null || scp is null)
            {
                return;
            }

            try
            {
                // tracert 要起进程（几十到几百毫秒），不必每轮都跑
                if (round % 10 == 0)
                {
                    routeCidrs = await LanSweep.CollectRouteCidrsAsync().ConfigureAwait(false);
                }

                var cidrs = new List<string>();
                cidrs.AddRange(LanSweep.CollectLocalCidrs());
                cidrs.AddRange(routeCidrs);
                cidrs = cidrs.Distinct().ToList();

                var hits = await sweep.ScanAsync(cidrs, ct).ConfigureAwait(false);

                // 上次连成功的地址优先（即使这轮没扫到，也直接问一次）
                var targets = new List<IPAddress>();
                foreach (var known in sweep.LoadKnownHosts())
                {
                    if (IPAddress.TryParse(known, out var ip))
                    {
                        targets.Add(ip);
                    }
                }

                foreach (var hit in hits)
                {
                    if (!targets.Contains(hit))
                    {
                        targets.Add(hit);
                    }
                }

                var answered = 0;
                foreach (var target in targets)
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    if (await scp.ProbePeerAsync(target, ct).ConfigureAwait(false))
                    {
                        answered++;
                    }
                }

                if (answered > 0)
                {
                    _log.Debug(
                        "Discovery",
                        $"跨网段扫描：{cidrs.Count} 个网段 / {targets.Count} 个候选，{answered} 个应答");
                }
                else
                {
                    _log.Debug(
                        "Discovery",
                        $"跨网段扫描：{cidrs.Count} 个网段 / {targets.Count} 个候选，本轮无应答");
                }

                round++;
                await Task.Delay(TimeSpan.FromSeconds(answered > 0 ? 20 : 30), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Warn("Discovery", $"跨网段扫描异常：{ex.GetType().Name}: {ex.Message}");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private void OnScp(ScpDiscovery.ScpObservation observation)
    {
        if (string.IsNullOrEmpty(observation.Address))
        {
            return;
        }

        // SENSELESS 单播目标：手机地址必须从这里灌进去。
        // 跨网段（本机 10.x / 手机 192.168.x）时我们收不到手机的组播，_peerEndpoints 恒空，
        // 只靠它 SENSELESS 一条都发不出去 —— 而无感连接（手机主动连过来、免授权）全靠这个探测。
        if (observation.DeviceType == 8)
        {
            _scp?.AddSenselessTarget(observation.Address);
        }

        // 先从对端广播里学同账号摘要（AD），再登记设备。
        // 学到后 ScpDiscovery 会立刻补发一次带上该值的 ANNOUNCE —— 对端就是靠这个
        // 判断「同账号」的（不同就直接 Discard sdp/senseless different account_digest=）。
        //
        // [!] 只认**手机**（DT=8）广播的 AD。Windows 端也会带 AD，但那是它**自己的账号**值：
        //   2026-11-01 08:53 实测，来自 PDID D4E5F6A1B2C3 的 AD=D4E5F6 每 ~22s 把正确的
        //   A1B2C3 顶掉一次，于是我们的 ANNOUNCE 有一半时间带着别人的账号摘要，
        //   手机判定「不同账号」就不认我们 —— 这正是「扫得到设备、但它不主动连」的直接原因。
        if (AccountDigestCache.LooksValid(observation.AccountDigest))
        {
            if (observation.DeviceType == 8)
            {
                // 按 deviceId 记：同一台手机的 AD 变了 = 它换了账号，Learn 会立刻采纳并落盘；
                // 不同手机各占一槽，互不覆盖（换手机/多账号并存都靠这个）。
                _peerAccount.Learn(observation.DeviceId, observation.AccountDigest, observation.Address);

                // 再把「这台设备的 AD」灌进发现层的地址/设备表：
                // 换账号（同一台设备报新值）时这里会把全局值一起换掉，组播才能跟上。
                _scp?.AdoptAccountDigest(observation.AccountDigest, observation.Address, observation.DeviceId);
            }
            else if (!string.Equals(observation.AccountDigest, _scp?.LocalAccountDigest,
                         StringComparison.OrdinalIgnoreCase)
                     && _foreignAdLogged.TryAdd(observation.DeviceId, 0))
            {
                // 每台非手机设备只提示一次，否则每 20s 刷一条
                _log.Debug("Discovery", $"忽略 {observation.DeviceId} 广播的 AD={observation.AccountDigest}"
                                       + "（非手机来源；采用它会把我们自己的账号摘要顶掉）");
            }
        }

        ScpCount++;
        var device = new DeviceInfo
        {
            Id = $"scp-{observation.DeviceId}".ToLowerInvariant(),
            Name = CleanName(observation.Name),
            Address = observation.Address,
            Port = observation.DataPort,
            Channel = DeviceChannel.Lan,
            ServiceType = "scp.device",
            Manufacturer = observation.DeviceType == 8 ? "OPPO" : "Microsoft",
            OsVersion = observation.DeviceType == 8 ? "Android" : Environment.OSVersion.VersionString,
            State = DeviceState.Online,
            LastSeen = DateTimeOffset.Now,
        };

        var firstTime = !_scpLogged.TryGetValue(observation.DeviceId, out var last)
                        || DateTimeOffset.Now - last > TimeSpan.FromMinutes(5);
        _scpLogged[observation.DeviceId] = DateTimeOffset.Now;

        var line = $"OPPO 设备：{observation.Name} @ {observation.Address}"
                   + $"（DT={observation.DeviceType}，数据端口 {observation.DataPort}）";
        if (firstTime)
        {
            _log.Debug("Discovery", line);
        }
        else
        {
            _log.Debug("Discovery", line);
        }

        // 先登记再进入自动连接：电脑端首次确认框要能按地址拿到设备名、型号、设备码。
        Register(device);

        // 记住手机的地址：跨网段时组播永远收不到它，下次启动直接单播问这个 IP 最快。
        if (observation.DeviceType == 8)
        {
            _sweep?.RememberHost(observation.Address);

            // 看到手机就主动拨它的 10152 —— 手机自己不会过来（它要等被"叫"，官方也一样是 PC 拨）。
            //
            // [!] 只拨**同账号**的那台：局域网里实测有两台 DT=8（OPPO 手机=A1B2C3、
            //   小米移植包 D4E5F6A1B2C3=D4E5F6），不筛就会每 20s 去拨一台不属于我们的手机，
            //   设备库里也跟着多出一台。AD 还没学到时不筛（第一轮总得拨一次）。
            var mine = _scp?.LocalAccountDigest ?? string.Empty;

            // [*] 这台设备的 AD 已在上面（DT==8 分支）学过并记进设备表了，这里**不要再来一次**：
            //   重复调用会多补发一轮 ANNOUNCE，而且会让「换账号」的日志打两遍。

            if (!string.IsNullOrEmpty(mine) && !string.IsNullOrEmpty(observation.AccountDigest)
                && !string.Equals(observation.AccountDigest, mine, StringComparison.OrdinalIgnoreCase)
                && _foreignAdLogged.TryAdd(observation.DeviceId, 0))
            {
                _log.Debug("Discovery", $"{observation.Name} @ {observation.Address} 的 AD="
                                       + $"{observation.AccountDigest} 与全局的 {mine} 不同"
                                       + " —— 单播给它时带它自己的值，照常拨号");
            }

            // [!] SENSELESS-ACK 不在这里拨：它是**比 ANNOUNCE 更强的信号**，由
            //   OnSenselessAck 先清退避再拨。若这里也拨一次，第一次会被旧退避挡住或占住
            //   _connecting 标志，紧接着那次「清过退避的」拨号反而被挡掉，等于白清。
            if (!observation.RawMessage.StartsWith("SENSELESS-ACK", StringComparison.OrdinalIgnoreCase))
            {
                // 是否自动拨号（有感连接模式下 AutoConnectEnabled=false 会在这里被拦掉）；
                // 无感连接下未信任设备会在拨号前由电脑端弹首次确认。
                KickAutoConnect(observation.Address, observation.DataPort, observation.DeviceId);
            }
        }
    }

    /// <summary>
    /// 收到 <c>SENSELESS-ACK</c>：手机自己确认了「同账号 + 无感开关开 + 多屏开关开」，
    /// 这是整条链路里最强的「可以连」信号，必须<b>清掉退避立刻重拨</b>。
    /// </summary>
    /// <remarks>
    /// 不清退避会怎样：前几轮拨号失败（手机锁屏、刚断网、上一轮会话没拆干净…）会把
    /// <see cref="_nextConnectAt"/> 推到 5~600s 之后，之后每条 ACK 都被这道门吃掉，
    /// 表现就是「日志里 SENSELESS-ACK 一直来，却始终连不上」。
    /// </remarks>
    private void OnSenselessAck(ScpDiscovery.ScpObservation observation)
    {
        if (string.IsNullOrEmpty(observation.Address) || Onet is null)
        {
            return;
        }

        // [!!!] SENSELESS-ACK 不是手机专属（2026-11-04）：跑着官方客户端的 PC 也会回 ACK
        //   （实测 10.1.1.10 就是本机另一张网卡）。只对 DT=8（手机）清退避 + 拨号，
        //   否则会不停去拨一台 PC，把退避和「已连接」状态全搅乱。
        //   DT=0 表示广播里没带类型：保留旧行为（第一轮总得试一次），交给 SelfAddress 拦本机。
        if (observation.DeviceType != 0 && observation.DeviceType != 8)
        {
            var skipKey = string.IsNullOrEmpty(observation.DeviceId)
                ? observation.Address
                : observation.DeviceId;

            if (_notPhoneSkipped.TryAdd(skipKey, 0))
            {
                _log.Debug("Discovery", $"SENSELESS-ACK（{observation.Address}）来自 DT={observation.DeviceType}"
                                       + "（不是手机），已忽略 —— 只拨 DT=8 的设备");
            }

            return;
        }

        var address = observation.Address;
        _connectFails.TryRemove(address, out var fails);
        _rejectedUntil.TryRemove(address, out _);
        _nextConnectAt.TryRemove(address, out _);

        _log.Debug("Discovery", $"SENSELESS-ACK（{address}）—— 已清拨号退避"
                               + (fails > 0 ? $"（原失败计数 {fails}）" : string.Empty));

        // 无感连接模式下照常由 PC 主动拨号（手机端不支持主动回连），有感连接模式下会被开关拦掉。
        KickAutoConnect(address, observation.DataPort, observation.DeviceId, "SENSELESS-ACK");
    }

    /// <summary>踢一次主动连接（不阻塞发现线程）。</summary>
    private void KickAutoConnect(string address, int port, string? deviceId = null, string? reason = null, bool manual = false)
    {
        if (Onet is null)
        {
            return;
        }

        // 有感连接模式：只允许用户在设备页手动点「连接」/手动输入 IP 触发的拨号。
        if (!manual && !AutoConnectEnabled)
        {
            _log.Debug("Discovery", $"跳过自动拨号 {address}:{port} —— 当前为有感连接模式，仅接受手动连接");
            return;
        }

        // 无感连接只自动拨已信任设备：未信任设备只展示在设备列表里，
        // 由用户手动选择后走首次确认并写入信任，避免陌生设备触发自动拨号/弹窗。
        if (!manual && TrustedPeerCheck is { } trustedCheck)
        {
            bool trusted;
            try
            {
                trusted = trustedCheck(address, deviceId);
            }
            catch (Exception ex)
            {
                trusted = false;
                _log.Debug("Discovery", $"信任判断异常（{address}），按未信任处理：{ex.GetType().Name}: {ex.Message}");
            }

            if (!trusted)
            {
                _log.Debug("Discovery", $"跳过自动拨号 {address}:{port} —— 未信任设备只列出设备列表，不主动连接");
                return;
            }
        }

        // [!!!] 绝不拨本机自己（2026-11-04 定案）。
        //   局域网里每台跑着官方客户端 / 本重写版的 PC 都会 ANNOUNCE 并回 SENSELESS-ACK。
        //   本机第二张网卡（10.1.1.10 = PC-01）被自己的发现层扫到后，
        //   这里每 20s 拨一次「自己」：握手到 SyncSecure 就卡住 → 12s 超时 →
        //   UI 上「已连接 PC-01 / 已断开」来回跳（用户看到的就是「连不上」），
        //   而且这次失败还会被记到手机的退避计数上（见 AutoConnectAsync 的记账）。
        if (LocalNetGuard.IsLocalAddress(address))
        {
            if (_selfSkipped.TryAdd(PeerAddress.Normalize(address), 0))
            {
                _log.Debug("Discovery", $"跳过 {address}:{port} —— 这是本机自己的地址"
                                       + $"（{Environment.MachineName}），不能拨自己");
            }

            return;
        }

        // 用户显式断开过的设备不自动拨（含会话重建等一切自动路径），直到用户再点「连接」。
        if (_userDisconnected.ContainsKey(PeerAddress.Normalize(address)))
        {
            _log.Debug("Discovery", $"跳过 {address}:{port} —— 用户已断开，等用户点「连接」");
            return;
        }

        // 总开关：排查「手机为什么连不上」时先关掉它，免得自动重连把日志搅混。
        if (Environment.GetEnvironmentVariable("OHELPER_AUTO_CONNECT") is { Length: > 0 } flag
            && (flag == "0" || flag.Equals("false", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (port <= 0)
        {
            port = OnetChannel.DefaultPort;
        }

        // [!!!] 初始化闸门（2026-11-03 22:21 死机）：UI 还没建好就拨号 ⇒ 手机 4 秒后推媒体面
        //   ⇒ 确认框要在 UI 线程 new Window()，和主窗口首帧布局撞死在一起。
        //   这里只压住**主动拨号**：手机自己连过来、发 hello 照旧立刻应答，协议侧不受影响。
        if (AutoConnectGate is { } gate)
        {
            bool ready;
            try
            {
                ready = gate();
            }
            catch (Exception ex)
            {
                ready = true;       // 闸门自己坏了不能把连接功能一起弄坏
                _log.Debug("Discovery", $"自动拨号闸门异常（按就绪处理）：{ex.GetType().Name}: {ex.Message}");
            }

            if (!ready)
            {
                lock (_deferredGate)
                {
                    _deferredConnect = (address, port, deviceId, reason, manual);
                }

                if (!_gateLogged)
                {
                    _gateLogged = true;
                    _log.Debug("Discovery", $"发现 {address}:{port}，但程序还在初始化 —— 先不拨号，"
                                          + "UI 就绪后立刻补拨（避免建窗口与首帧布局撞在一起）");
                }

                return;
            }
        }

        _ = Task.Run(() => AutoConnectAsync(address, port, deviceId, reason, manual));
    }

    /// <summary>
    /// 主动拨 <paramref name="address"/>:<paramref name="port"/>（10152）。
    ///
    /// 节流：
    ///   ① 任何通道已有活动连接/会话 ⇒ 什么都不做（<see cref="OnetChannel.HasActivePeer"/>、
    ///      <see cref="OdmfServer.HasLivePairedSession"/>、DataBus 的 HasActivePeer ——
    ///      手机 SCP 仲裁只允许一条 accept 连接（<c>xf/t3.java</c>），已有会话时再拨
    ///      必被回 `accept connection conflict`（2026-11-01 11:25~11:28 实测 4 连拒）；
    ///   ② 被对端明确拒绝过的地址 60s 内不拨（<see cref="_rejectedUntil"/>）；
    ///   ③ 同一时刻只有一次拨号（<see cref="_connecting"/>）；
    ///   ④ 退避 —— 未应答 5/10/20/40/80/160/300s 递增，连续 6 次失败后压 10min；
    ///      成功压 30s（防止对端收下又立刻踢、来回狂拨）。
    ///
    /// 被节流挡住的写 Debug：扫描每 20~30s 一轮，每轮都 Info 会把日志刷满，而它不是信息。
    /// </summary>
    private async Task AutoConnectAsync(string address, int port, string? deviceId = null, string? reason = null, bool manual = false)
    {
        var onet = Onet;
        if (onet is null)
        {
            return;
        }

        // [!!!] 门槛必须覆盖**所有**通道：DataBus 853 会话跨投屏轮次存活，
        //   只看主通道 _activeConnections 时，收尾后主通道计数归零但手机侧
        //   accept 连接还在 ⇒ 再拨被拒 accept connection conflict。
        if (onet.HasActivePeer
            || (Odmf?.HasLivePairedSession ?? false)
            || (DataBus?.HasActivePeer ?? false))
        {
            _log.Debug("Discovery", $"已有活动连接/会话（主通道/ODMF/DataBus 之一），跳过主动拨号（{address}:{port}）");
            return;
        }

        // 任务可能是在「用户点忘记/断开」之前排进来的，真正拨号前再确认一次，
        // 避免忘记设备后仍被一个已排队的自动拨号重新连上（2026-12-31）。
        if (!manual && _userDisconnected.ContainsKey(PeerAddress.Normalize(address)))
        {
            _log.Info("Session", $"跳过自动拨号 {address}:{port} —— 用户已忘记/断开该设备，等用户点「连接」");
            return;
        }

        // 刚被对端拒过的地址不碰
        if (_rejectedUntil.TryGetValue(address, out var rejectAt) && DateTimeOffset.Now < rejectAt)
        {
            _log.Debug("Discovery", $"{address} 刚被对端拒绝（accept connection conflict/reject），{rejectAt - DateTimeOffset.Now:F0} 后再拨");
            return;
        }

        // 先看时间窗，再看并发标志：时间窗没到就别去抢那把锁，否则会把别人的拨号挡掉。
        if (_nextConnectAt.TryGetValue(address, out var nextAt) && DateTimeOffset.Now < nextAt)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _connecting, 1, 0) != 0)
        {
            return;
        }

        try
        {
            // 先按「本次拨号前」的信任状态决定 linkType，再走电脑端确认：
            // 首次「允许并记住」虽然马上写信任，但这一次仍按未信任 → WLAN 让手机正常确认；
            // 下次自动重连才切 USB(3) 命中手机免弹分支。有感连接（manual）始终用默认 WLAN。
            var linkType = -1;
            if (!manual && OutboundLinkTypeResolver is { } resolveLinkType)
            {
                try
                {
                    linkType = resolveLinkType(address, deviceId);
                }
                catch (Exception ex)
                {
                    _log.Debug("Discovery", $"解析本次 linkType 异常（{address}），回落默认：{ex.GetType().Name}");
                    linkType = -1;
                }
            }

            // 首次连接确认：
            // - 自动拨号此前已由 TrustedPeerCheck 拦住未信任设备，到这里必然已信任，回调直接放行；
            // - 手动连接（用户点设备/输入 IP）未信任时弹电脑端首次确认，允许并记住后写入信任。
            if (OutboundDeviceApproval is { } approval)
            {
                bool allowed;
                try
                {
                    allowed = await approval(address, deviceId).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.Warn("Discovery", $"电脑端首次确认异常（{address}），本次不拨号：{ex.GetType().Name}: {ex.Message}");
                    return;
                }

                if (!allowed)
                {
                    _log.Debug("Discovery", $"电脑端未允许 {address}，跳过主动拨号");
                    return;
                }
            }

            _log.Info("Session", $"开始连接 {address}:{port}"
                                   + $"（{(manual ? "手动" : "无感自动")}"
                                   + (linkType >= 0 ? $"，linkType={linkType}）" : "）")
                                   + (string.IsNullOrEmpty(reason) ? string.Empty : $"（触发：{reason}）"));
            var ok = await onet.ConnectPeerAsync(address, port, deviceId, linkType: linkType).ConfigureAwait(false);

            if (ok)
            {
                // [!] 这里只是「hello 发出去了」，不代表对端认了 —— interact hello 之后
                //   还可能 12s 等不到 accept（见 OnetChannel.ActiveDialTimeout）。
                //   所以**不清 _connectFails**：等真收到 accept 才清（HandleInteractAccepted）。
                _nextConnectAt[address] = DateTimeOffset.Now.AddSeconds(30);
                _log.Debug("Discovery", $"已向 {address}:{port} 发 hello（方向位 0x30=发起方）—— 等它回 hello");
            }
            else
            {
                NoteDialFailed(address, port, "TCP 未应答");
            }
        }
        catch (Exception ex)
        {
            _log.Debug("Discovery", $"主动拨号异常：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _connecting, 0);
        }
    }

    /// <summary>
    /// 拨号失败记账：连续未应答按 5/10/20/40/80/160/300s 递增退避，**连续 6 次后压 10min** ——
    /// 「SCP 全通但 interact hello 永无 accept」的死循环（.233/.125 实测 19min 无限重试）就是
    /// 老退避上限 120s 且失败计数从不涨导致的。10min 阈值用 <c>OHELPER_DIAL_FAIL_PAUSE_SEC</c> 调。
    /// </summary>
    private void NoteDialFailed(string address, int port, string reason)
    {
        var fails = _connectFails.AddOrUpdate(address, 1, (_, n) => n + 1);

        int delaySec;
        if (fails >= 6)
        {
            var pauseSec = 600;
            if (int.TryParse(Environment.GetEnvironmentVariable("OHELPER_DIAL_FAIL_PAUSE_SEC"), out var envPause)
                && envPause is >= 30 and <= 7200)
            {
                pauseSec = envPause;
            }

            delaySec = pauseSec;
            _log.Warn("Session", $"拨号持续失败：{address}:{port}（{reason}，第 {fails} 次）—— {delaySec}s 后再试");
        }
        else
        {
            delaySec = Math.Min(300, 5 * (1 << Math.Min(fails - 1, 6)));
            if (fails == 1)
            {
                // 普通问题第一次就留一条 Warn 方便发现；后续重试降 Debug，避免退避期间反复写日志。
                _log.Warn("Session", $"拨号失败：{address}:{port}（{reason}），{delaySec}s 后重试");
            }
            else
            {
                _log.Debug("Discovery", $"{address}:{port} 拨号失败（{reason}，第 {fails} 次），{delaySec}s 后再试");
            }
        }

        _nextConnectAt[address] = DateTimeOffset.Now.AddSeconds(delaySec);
    }

    /// <summary>OnetChannel 主动拨号 12s 无任何帧（interact hello 等不到 accept）时的回调。</summary>
    public void OnActiveDialTimeout(string address)
    {
        NoteDialFailed(address, OnetChannel.DefaultPort, "12s 无 accept");
    }

    /// <summary>OnetChannel 收到对端明确拒绝（accept connection conflict / reject）时的回调：压 60s 不拨。</summary>
    public void OnConnectRejected(string address)
    {
        _rejectedUntil[address] = DateTimeOffset.Now.AddSeconds(60);
        var fails = _connectFails.AddOrUpdate(address, 1, (_, n) => n + 1);
        _log.Warn("Session", $"{address} 被对端拒绝（第 {fails} 次）—— 60s 内不再主动拨");
    }

    /// <summary>主动方向 interact hello 收到 accept：清失败计数，恢复正常节流。</summary>
    public void OnInteractAccepted(string address)
    {
        _connectFails.TryRemove(address, out _);
        _rejectedUntil.TryRemove(address, out _);

        // [*] 这台手机真的 accept 了 ⇒ 它才是「我正在用的那台」，把全局 AD 切到它学的值。
        //   换账号/换手机后第一轮如果先学到了另一台的 AD，全局值会是别人的，组播就带错；
        //   accept 是最终事实，用它来纠正。不动的话「换账号无感」只在单播路径上成立。
        _peerAccount.MarkCurrent(null, address);
        var adopted = _peerAccount.DigestForAddress(address);
        if (!string.IsNullOrEmpty(adopted))
        {
            // 强制对齐发现层的全局值：组播兜底才会带「正在用的那台」的 AD。
            // 这里不能用 AdoptAccountDigest —— 它会按「另一台设备/另一个账号」拒绝覆盖。
            _scp?.SetGlobalDigest(adopted!);
        }

        _log.Debug("Discovery", $"{address} 已认这台 PC（accept）—— 清除拨号失败计数，全局 AD 跟随这台");
    }

    /// <summary>由 InstanceId 派生 12 位 hex 的 PDID（ONet 的设备 id 是 6 字节）。</summary>
    private string BuildScpDeviceId() => Discovery.ScpDiscovery.DeriveDeviceId(_settings.Current.InstanceId);

    private void OnMdns(MdnsObservation observation)    {
        if (string.IsNullOrEmpty(observation.Address))
        {
            return;
        }

        if (!string.IsNullOrEmpty(observation.ServiceType))
        {
            SeenServiceTypes.AddOrUpdate(observation.ServiceType, 1, (_, v) => v + 1);
        }

        var haystack = $"{observation.ServiceType} {observation.InstanceName} {observation.HostName}".ToLowerInvariant();
        if (!RelevantHints.Any(hint => haystack.Contains(hint)))
        {
            return;
        }

        MdnsCount++;
        var device = new DeviceInfo
        {
            Id = $"mdns-{observation.InstanceName}".ToLowerInvariant(),
            Name = CleanName(observation.InstanceName),
            Address = observation.Address,
            Port = observation.Port,
            Channel = DeviceChannel.Lan,
            ServiceType = observation.ServiceType,
            State = DeviceState.Online,
            LastSeen = DateTimeOffset.Now,
        };

        Register(device);
    }

    /// <summary>已经提示过「SSDP 主机不是手机」的设备 id（每台只报一次，否则每 10s 刷一条）。</summary>
    private readonly ConcurrentDictionary<string, byte> _ssdpIgnored = new();

    private void OnSsdp(SsdpObservation observation)
    {
        SsdpCount++;

        if (string.IsNullOrEmpty(observation.SourceAddress))
        {
            return;
        }

        var id = SsdpDeviceId(observation);

        // [!!!] SSDP 的 SERVER 报头是「协议栈自报家门」，**不是设备名**（2026-12-13 现场）：
        //   群里一台 Windows PC 回的是 "Microsoft-Windows/10.0 UPnP/1.0 UPnP-Device-Host/1.0"，
        //   老逻辑把它当名字登记成一台设备 —— 界面上就冒出一台没有厂商、没有端口、
        //   「等待手机发起」却永远不可能连上的"手机"。
        //   OPPO 手机走的是 SDP 组播（10150/ANNOUNCE），根本不靠 SSDP 宣告；
        //   所以 SSDP 只保留「自报是 OHelper/OPPO」的应答，其余一律不登记。
        if (!LooksLikePhoneUpnp(observation))
        {
            if (_ssdpIgnored.TryAdd(id, 0))
            {
                _log.Debug("Discovery", $"SSDP 忽略 {observation.SourceAddress}"
                                       + $"（SERVER={Shorten(observation.Server)}，不是手机）");
            }

            // 之前误登记 / 已落盘的条目顺手清掉，否则重启后它还会在列表里阴魂不散。
            UiThread.Post(() =>
            {
                if (_store.Find(id) is { } stale)
                {
                    _store.Remove(stale.Id);
                }
            });

            return;
        }

        _log.Debug("SSDP", $"发现 {observation.St} @ {observation.SourceAddress}");

        var device = new DeviceInfo
        {
            Id = id,
            Name = CleanName(observation.Server),
            Address = observation.SourceAddress,
            Channel = DeviceChannel.Lan,
            State = DeviceState.Online,
            LastSeen = DateTimeOffset.Now,
        };

        Register(device);
    }

    /// <summary>SSDP 设备 id：优先 USN，其次来源地址（与登记时用的键保持一致）。</summary>
    private static string SsdpDeviceId(SsdpObservation observation) =>
        string.IsNullOrEmpty(observation.Usn) ? $"ssdp-{observation.SourceAddress}" : observation.Usn;

    /// <summary>
    /// SSDP 应答是否可能来自手机。
    /// 依据：SERVER / USER-AGENT / USN / ST 里出现手机厂商或自家服务标识才算，
    /// Windows UPnP Device Host、NAS、打印机、电视一律不算。
    /// </summary>
    private static bool LooksLikePhoneUpnp(SsdpObservation observation)
    {
        var haystack = $"{observation.Server} {observation.UserAgent} {observation.Usn} {observation.St}";
        return haystack.Contains("ohelper", StringComparison.OrdinalIgnoreCase)
               || haystack.Contains("oplus", StringComparison.OrdinalIgnoreCase)
               || haystack.Contains("oppo", StringComparison.OrdinalIgnoreCase)
               || haystack.Contains("oneplus", StringComparison.OrdinalIgnoreCase)
               || haystack.Contains("realme", StringComparison.OrdinalIgnoreCase)
               || haystack.Contains("android", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>日志里只留 SERVER 报头前 60 个字符，避免超长 UA 把一行撑爆。</summary>
    private static string Shorten(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "(空)"
        : value.Length <= 60 ? value
        : value[..60] + "…";

    private void StartBeacon(CancellationToken ct)
    {
        try
        {
            _beaconClient = new UdpClient
            {
                EnableBroadcast = true,
            };
            _beaconClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _beaconClient.Client.Bind(new IPEndPoint(IPAddress.Any, BeaconPort));

            _ = Task.Run(() => BeaconReceiveLoopAsync(ct), ct);
            _log.Debug("Discovery", $"OHelper 广播已监听 UDP {BeaconPort}");
        }
        catch (Exception ex)
        {
            _log.Exception("Discovery", ex, $"UDP {BeaconPort} 监听失败（可能被其它进程占用）");
        }
    }

    private async Task BeaconReceiveLoopAsync(CancellationToken ct)
    {
        var client = _beaconClient;
        if (client is null)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var received = await client.ReceiveAsync(ct).ConfigureAwait(false);
                var json = Encoding.UTF8.GetString(received.Buffer);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                var type = root.TryGetProperty("t", out var t) ? t.GetString() : null;
                var remotePort = root.TryGetProperty("port", out var p) && p.TryGetInt32(out var portValue) ? portValue : 0;
                var remoteId = root.TryGetProperty("id", out var id) ? id.GetString() : null;
                var remoteName = root.TryGetProperty("name", out var n) ? n.GetString() : null;

                // 忽略自己发的广播
                if (string.Equals(remoteId, _settings.Current.InstanceId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var address = received.RemoteEndPoint.Address.MapToIPv4().ToString();

                if (type == "oclink-hello")
                {
                    BeaconCount++;
                    var device = new DeviceInfo
                    {
                        Id = string.IsNullOrEmpty(remoteId) ? $"beacon-{address}" : remoteId!,
                        Name = string.IsNullOrWhiteSpace(remoteName) ? address : remoteName!,
                        Address = address,
                        Port = remotePort,
                        Channel = DeviceChannel.Beacon,
                        State = DeviceState.Online,
                        LastSeen = DateTimeOffset.Now,
                    };

                    Register(device);

                    // 互相认识一下：回一个 hello-re，让对端也把我们列出来
                    var key = address + remotePort;
                    var now = DateTimeOffset.Now;
                    if (!_lastBeaconReply.TryGetValue(key, out var last) || now - last > TimeSpan.FromSeconds(10))
                    {
                        _lastBeaconReply[key] = now;
                        SendBeacon("oclink-hello-re");
                    }
                }
                else if (type == "oclink-hello-re" && remotePort > 0)
                {
                    var device = new DeviceInfo
                    {
                        Id = string.IsNullOrEmpty(remoteId) ? $"beacon-{address}" : remoteId!,
                        Name = string.IsNullOrWhiteSpace(remoteName) ? address : remoteName!,
                        Address = address,
                        Port = remotePort,
                        Channel = DeviceChannel.Beacon,
                        State = DeviceState.Online,
                        LastSeen = DateTimeOffset.Now,
                    };

                    Register(device);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Debug("Discovery", $"广播接收异常：{ex.GetType().Name}");
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task BeaconLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                SendBeacon("oclink-hello");

                // 空转降频：一台设备都没见过时 30 秒一次就够（5 秒一次的广播纯属耗电）。
                // 一旦有了历史设备就回到 5 秒，保证手机侧列表刷新及时。
                var idle = _store.All.Count == 0;
                await Task.Delay(TimeSpan.FromSeconds(idle ? 30 : 5), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Debug("Discovery", $"广播发送异常：{ex.GetType().Name}");
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }
        }
    }

    private void SendBeacon(string type)
    {
        try
        {
            // 复用同一个 UdpClient：以前每次广播都 new 一个（每 5 秒一次句柄创建/销毁）
            var sender = _beaconSender;
            if (sender is null)
            {
                sender = new UdpClient { EnableBroadcast = true };
                _beaconSender = sender;
            }

            var payload = JsonSerializer.Serialize(new
            {
                t = type,
                id = _settings.Current.InstanceId,
                name = _settings.Current.DeviceName,
                port = _lan.IsRunning ? _lan.Port : _settings.Current.LanPort,
                model = "Windows PC",
                os = Environment.OSVersion.VersionString,
                at = DateTimeOffset.Now,
            }, JsonOptions);

            var bytes = Encoding.UTF8.GetBytes(payload);
            var endpoint = new IPEndPoint(IPAddress.Broadcast, BeaconPort);
            sender.Send(bytes, bytes.Length, endpoint);
        }
        catch (Exception ex)
        {
            _log.Debug("Discovery", $"发送广播失败：{ex.GetType().Name}");

            try
            {
                _beaconSender?.Dispose();
            }
            catch
            {
                // 忽略
            }

            _beaconSender = null;
        }
    }

    private async Task HealthLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // 一台历史设备都没有时没有可探测的目标，降到 60 秒空转
                var interval = _store.All.Count == 0 ? 60 : 20;
                await Task.Delay(TimeSpan.FromSeconds(interval), ct).ConfigureAwait(false);
                foreach (var device in _store.All)
                {
                    if (device.Port <= 0 || string.IsNullOrEmpty(device.Address))
                    {
                        continue;
                    }

                    // [*] SDP 发现的手机**不能**走 HTTP 心跳：手机上根本没有我们的
                    //   OHelper 局域网服务（47600），拿 HTTP 去探必然失败，旧逻辑会把一台
                    //   明明在线的手机一路标成「离线」。它的在线状态由 SDP 探测刷新 LastSeen：
                    //   扫网段那一轮 ProbePeerAsync 成功一次就 Update 一次，超过 90s 没刷新才算掉线。
                    if (string.Equals(device.ServiceType, "scp.device", StringComparison.OrdinalIgnoreCase))
                    {
                        if (device.State != DeviceState.Connected
                            && DateTimeOffset.Now - device.LastSeen > TimeSpan.FromSeconds(90))
                        {
                            var stale = device;
                            UiThread.Post(() =>
                            {
                                if (stale.State != DeviceState.Connected)
                                {
                                    stale.State = DeviceState.Offline;
                                }
                            });
                        }

                        continue;
                    }

                    var info = await _lan.ProbeAsync(device.BaseUrl, ct).ConfigureAwait(false);
                    if (info is null)
                    {
                        if (device.State != DeviceState.Connected)
                        {
                            UiThread.Post(() => device.State = DeviceState.Offline);
                        }

                        continue;
                    }

                    UiThread.Post(() =>
                    {
                        device.State = device.State == DeviceState.Connected ? DeviceState.Connected : DeviceState.Online;
                        device.LastSeen = DateTimeOffset.Now;
                        if (string.IsNullOrWhiteSpace(device.Name))
                        {
                            device.Name = info.Name;
                        }
                    });
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Debug("Discovery", $"心跳异常：{ex.GetType().Name}");
            }
        }
    }

    private async Task ScanAdbAsync()
    {
        if (!_adb.IsAvailable && !_adb.Refresh())
        {
            return;
        }

        try
        {
            var devices = await _adb.ListDevicesAsync().ConfigureAwait(false);
            foreach (var adbDevice in devices.Where(d => d.IsReady))
            {
                var device = new DeviceInfo
                {
                    Id = $"adb-{adbDevice.Serial}",
                    Name = adbDevice.DisplayName,
                    Model = adbDevice.Model,
                    Address = adbDevice.Serial,
                    Channel = DeviceChannel.Usb,
                    State = DeviceState.Online,
                    ServiceType = "adb",
                    LastSeen = DateTimeOffset.Now,
                };

                Register(device);
            }
        }
        catch (Exception ex)
        {
            _log.Exception("Discovery", ex, "adb 扫描失败");
        }
    }

    private void Register(DeviceInfo device)
    {
        // 发现回调来自 mDNS/UDP/adb 的后台线程；DeviceInfo 绑定在 UI 上，
        // 因此合并与事件统一切回 UI 线程，避免跨线程改绑定对象。
        UiThread.Post(() =>
        {
            var stored = _store.Upsert(device);
            DeviceFound?.Invoke(this, stored);
        });
    }

    private static string CleanName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var name = raw.Replace(".local", string.Empty, StringComparison.OrdinalIgnoreCase);
        name = name.Replace("._http._tcp", string.Empty, StringComparison.OrdinalIgnoreCase);
        name = name.Replace("._tcp", string.Empty, StringComparison.OrdinalIgnoreCase);
        name = name.Replace("._udp", string.Empty, StringComparison.OrdinalIgnoreCase);
        return name.Trim();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}
