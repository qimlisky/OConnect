using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OHelper.Core.Discovery;

/// <summary>
/// OPPO 官方互联的局域网发现层（SDP）。协议为纯文本，来自实测抓包：
///
///   手机 -> 239.255.255.250:10150    QUERY   （每几秒一次，来源端口 10151）
///   PC   -> 手机 :10151              ANNOUNCE（带 CSP: 数据通道端口）
///   手机 -> PC:10150  TCP            QUERY   （组播被挡时的兜底，需在同一连接上回）
///
/// 字段：MAN / NS / DSP / CSP / DMS / PDID / AD / DT / DN / VIRTUAL_IP / NSDATA
///   DSP = 发送方的 SDP 端口，CSP = 数据通道端口，DT = 设备类型（6=Windows PC，8=Android），
///   AD  = 同账号摘要（未登录为空），VIRTUAL_IP = 虚拟网卡地址（通常为空）。
///
/// 报文类型（官方 `sdp_manager` 原样）：ANNOUNCE / GOODBYE / SENSELESS / SENSELESS-ACK /
/// REGISTER / LOG / BROADCAST / SERVICE-PUBLISH / SERVICE-QUERY / SERVICE-ACK。
/// 头部以 `\r\n\r\n` 结束，后面可跟 body（NSDATA）。
///
/// **AD 我们自己算不出来**：它是 3 字节（hex 6 字符），既不是常见哈希也不是 CRC24，
/// 且不随设备变，只能从对端广播里学到再回显 —— 见 <see cref="AccountDigestCache"/>。
/// </summary>
public sealed class ScpDiscovery : IDisposable
{
    public const int DiscoveryPort = 10150;
    public const int ResponsePort = 10151;
    public const int DataPort = 10152;

    /// <summary>手机的 senseless 接收端口（官方 <c>listen 19266 for senseless</c>，账号就绪才开）。</summary>
    public const int SenselessListenPort = 19266;

    /// <summary>senseless 组播目标端口（官方 <c>239.255.255.250:19524</c>，5s 一次）。</summary>
    public const int SenselessMulticastPort = 19524;

    private const string MulticastGroup = "239.255.255.250";
    private const string Namespace = "scp.device";

    private readonly ConcurrentDictionary<string, DateTimeOffset> _seenPeers = new();

    /// <summary>已知对端的 IP + SDP 端口（10151）。用于主动单播 ANNOUNCE。</summary>
    private readonly ConcurrentDictionary<string, IPEndPoint> _peerEndpoints = new();

    /// <summary>
    /// 已知设备地址（由设备发现灌入，见 <see cref="AddSenselessTarget"/>）。
    /// 跨网段时 <c>_peerEndpoints</c> 恒空，SENSELESS 单播只能靠这份。
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _senselessTargets = new();

    /// <summary>SENSELESS 周期日志节流（每 60s 一条）。</summary>
    private DateTime _lastSenselessLogUtc;

    /// <summary>已发过多少轮 SENSELESS 探测（用于「连发 N 轮仍无 ACK」提示）。</summary>
    private int _senselessRounds;

    /// <summary>是否收到过 SENSELESS-ACK。</summary>
    private volatile bool _senselessAckSeen;

    /// <summary>
    /// 上一次 SENSELESS 探测的 UTC 时间。无 ACK 时前 30 轮按 10s 发，
    /// 之后降为 5 分钟一次，避免手机开关没开时每 10s 刷一轮日志/网络包。
    /// </summary>
    private DateTime _lastSenselessAttemptUtc;

    /// <summary>前 30 轮仍无 ACK 就进入慢速重试。</summary>
    private const int SenselessFastRounds = 30;

    private static readonly TimeSpan SenselessSlowInterval = TimeSpan.FromMinutes(5);

    private UdpClient? _multicast;
    private UdpClient? _responder;
    private TcpListener? _tcpProbe;
    private CancellationTokenSource? _cts;
    private Task? _multicastLoop;
    private Task? _tcpLoop;
    private Task? _queryLoop;
    private Task? _announceLoop;

    /// <summary>TCP 10150 发现服务同时在处理的连接上限（防止连接洪泛占满线程/socket）。</summary>
    private const int MaxTcpProbeConcurrent = 32;

    /// <summary>同一来源 IP 同时占用的 10150 处理槽上限（正常发现/探测远低于此值）。</summary>
    private const int MaxTcpProbePerIp = 4;

    /// <summary>TCP 10150 单条连接等待首包的最长时间；超时立即关闭。</summary>
    private static readonly TimeSpan TcpProbeReadTimeout = TimeSpan.FromSeconds(3);

    private readonly object _tcpProbeGate = new();
    private readonly Dictionary<string, int> _tcpProbeActiveByIp = new(StringComparer.OrdinalIgnoreCase);
    private int _tcpProbeActive;
    private long _lastTcpProbeLimitLogTicks;

    /// <summary>
    /// 当前是否已经通过正常路径连上手机（主通道 / ODMF / DataBus 任一活动）。
    /// 已连接时不需要再发 SENSELESS 探测，也不该提示「已连发 N 轮仍无 ACK」——
    /// 无感连接的用途是“让手机主动连过来”，已经连上就没必要再催。
    /// </summary>
    public Func<bool>? IsPeerConnected { get; set; }

    /// <summary>是否周期性主动发 ANNOUNCE（默认开）。</summary>
    /// <remarks>
    /// 原来只「应答 QUERY」不发 ANNOUNCE：手机一旦不回 QUERY，我们就永远不被看见。
    /// 主动广播是低风险的（官方 PC 也在发 ANNOUNCE），能让对端更快看到我们。
    /// </remarks>
    public bool SendAnnounce { get; set; } = true;

    /// <summary>主动 ANNOUNCE 的间隔（秒）。</summary>
    public int AnnounceIntervalSeconds { get; set; } = 10;

    /// <summary>是否已经收到过任意一条 SDP 报文（用于把首次成功提成 Info）。</summary>
    private bool _gotAnyMessage;

    /// <summary>一次发现到的 OPPO 设备（尚未进入 DeviceStore）。</summary>
    public sealed record ScpObservation(
        string DeviceId,
        string Name,
        int DeviceType,
        string Address,
        int DataPort,
        string AccountDigest,
        string VirtualIp,
        string RawMessage);

    /// <summary>发现一台设备（后台线程回调）。</summary>
    public event EventHandler<ScpObservation>? DeviceObserved;

    /// <summary>
    /// 收到 <c>SENSELESS-ACK</c>（后台线程回调）。
    ///
    /// <para><b>为什么单独一条事件：</b>手机侧 <c>op/d.java</c> 的 SENSELESS 分支是
    /// 「先跑 7 个过滤器，**全过**才回 ACK」，其中 <c>pp/e.java</c> 会比对
    /// <c>AD == 本机账号摘要</c>（不等就 <c>The remote and local AccountDigest are different</c> 直接 return），
    /// <c>pp/n.java</c> 会比对无感开关 + 多屏开关。也就是说：</para>
    /// <code>
    /// 收到 ACK == 同账号 &amp;&amp; 两端无感开关都开 &amp;&amp; 设备名非空 &amp;&amp; 不是同一台设备
    /// </code>
    /// <para>这是整条链路里最强的「手机就在旁边、可以连」信号。发现循环每 10s 一条 ANNOUNCE
    /// 都会触发一次普通拨号尝试，但拨号受退避压制（失败 6 次压 10min）——
    /// ACK 到达时必须<b>清掉退避立刻重拨</b>，否则会出现「手机明明应答了，PC 却还在退避里干等」。</para>
    /// </summary>
    public event EventHandler<ScpObservation>? SenselessAcked;

    /// <summary>原始报文，便于排查（后台线程回调）。</summary>
    public event EventHandler<string>? Log;

    /// <summary>是否定期向 239.255.255.250:10150 发 QUERY（会让对端看到本机）。</summary>
    public bool SendQuery { get; set; }

    /// <summary>是否应答对端的 QUERY（需要 10152 数据通道就绪，否则对端会连上来失败）。</summary>
    public bool RespondToQueries { get; set; }

    /// <summary>本机设备 ID（12 位 hex，对应 ONet 的 PDID）。</summary>
    public string LocalDeviceId { get; set; } = "000000000000";

    /// <summary>
    /// 由 InstanceId 派生 12 位 hex 的 PDID（ONet 的设备 id 是 6 字节）。
    /// SDP 的 <c>PDID</c> 和通道 SyncData 里的 deviceId 必须是同一个值，所以统一从这里取。
    /// </summary>
    public static string DeriveDeviceId(string? instanceId)
    {
        var raw = instanceId ?? string.Empty;
        var hex = new string(raw.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length >= 12)
        {
            return hex[..12];
        }

        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..12];
    }

    /// <summary>本机显示名（DN）。</summary>
    public string LocalName { get; set; } = Environment.MachineName;

    /// <summary>取当前显示名的回调。设置后每次发报文都会重新取，改名立即生效。</summary>
    public Func<string>? LocalNameProvider { get; set; }

    /// <summary>同账号摘要（AD），未登录时留空。</summary>
    /// <remarks>
    /// 我们自己算不出来（见 <see cref="AccountDigestCache"/> 头注释），
    /// 所以这里存的是**从对端广播里学到的值**，由 <see cref="AdoptAccountDigest"/> 写入。
    /// </remarks>
    public string LocalAccountDigest { get; set; } = string.Empty;

    /// <summary>已经提示过「与现值不同、不采用」的 AD，避免每轮探测刷一次日志。</summary>
    private readonly HashSet<string> _adMismatchLogged = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 每台已见过设备各自的 AD（ip → 6 位十六进制）。
    ///
    /// [!!!] 这个表是必需的，不能只留一个全局 AD。实测同一个局域网里两台 DT=8 报的 AD 不同
    ///   （OPPO 手机报 <c>A1B2C3</c>，小米刷的移植包报 <c>D4E5F6</c>），而 ANNOUNCE 里
    ///   只能带一个值 —— 用全局值单播，必然有一台判 <c>different account_digest</c> 直接丢弃。
    ///   所以**单播给谁就带谁自己的 AD**，全局值只用于组播兜底。
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _adByAddress =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 每台已见过设备各自的 AD（deviceId → 6 位十六进制）。
    ///
    /// [*] 按 deviceId 再记一份的原因：换手机（或同账号换机）时地址会变，
    ///   只按 IP 记的话 DHCP 一换就丢；按 deviceId 记才能在地址变化后继续对上。
    ///   这份也用于启动时从 <c>config/peer_account.json</c> 回填（见 <see cref="SeedDigests"/>）。
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _adByDeviceId =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>取某台设备的 AD；不知道就返回全局值。</summary>
    public string DigestFor(string? address)
        => address is not null && _adByAddress.TryGetValue(NormalizeAddress(address), out var ad)
            ? ad
            : LocalAccountDigest;

    /// <summary>按 deviceId 取 AD（地址变了也能对上）；不知道返回 <c>null</c>。</summary>
    public string? DigestForDevice(string? deviceId)
        => deviceId is { Length: > 0 } && _adByDeviceId.TryGetValue(deviceId, out var ad) ? ad : null;

    /// <summary>
    /// 启动时把落盘的条目回填进内存表：这样**重启后第一轮单播**就能带上每台设备各自的 AD，
    /// 不用等它先广播一轮（跨网段时我们根本收不到它的广播）。
    /// </summary>
    public void SeedDigests(IEnumerable<AccountDigestCache.Entry> entries)
    {
        var count = 0;
        foreach (var entry in entries)
        {
            if (!AccountDigestCache.LooksValid(entry.Digest))
            {
                continue;
            }

            var value = entry.Digest.ToUpperInvariant();
            if (entry.DeviceId is { Length: > 0 })
            {
                _adByDeviceId[entry.DeviceId] = value;
            }

            if (entry.Address is { Length: > 0 })
            {
                _adByAddress[NormalizeAddress(entry.Address)] = value;
                count++;
            }
        }

        if (count > 0 && string.IsNullOrEmpty(LocalAccountDigest))
        {
            LocalAccountDigest = _adByAddress.Values.FirstOrDefault() ?? string.Empty;
        }

        if (count > 0)
        {
            Log?.Invoke(this, $"已从本地恢复 {count} 台设备的同账号摘要 AD（重启后首轮单播即可带对值）");
        }
    }

    /// <summary>
    /// 地址规范化：设备库/日志里同一个对端时而写 <c>192.168.1.10</c>、时而写
    /// <c>::ffff:192.168.1.10</c>（双栈 socket 的映射地址），不统一就查不到 AD 表。
    /// </summary>
    private static string NormalizeAddress(string address)
        => address.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase) ? address[7..] : address;

    /// <summary>
    /// 采用对端广播里学到的 AD，并立即补发一次 ANNOUNCE。
    ///
    /// <para><b>两条规则（本版重写）：</b></para>
    /// <list type="number">
    ///   <item><b>同一台设备（address 或 deviceId 对得上）的 AD 变了 = 它换了账号</b> ⇒ 立刻采纳。
    ///     这是「换账号后还能无感」的关键：手机换账号后 AD 必变，若还把全局值冻在旧值上，
    ///     我们发出去的 ANNOUNCE/SENSELESS 会被对端 <c>pp/e.java</c> 判
    ///     <c>The remote and local AccountDigest are different.</c> 直接丢弃。</item>
    ///   <item><b>另一台设备报不同 AD = 局域网里有两个账号</b> ⇒ 全局值不动，只记进设备表，
    ///     单播给谁就带谁自己的值（<see cref="DigestFor"/>）。</item>
    /// </list>
    /// </summary>
    /// <param name="deviceId">
    /// 对端 PDID。给了它就能在 IP 变化后仍认出「还是同一台设备」，从而正确判定「换账号」。
    /// </param>
    /// <returns>全局值与原来不同才返回 <c>true</c>。</returns>
    public bool AdoptAccountDigest(string digest, string? address = null, string? deviceId = null)
    {
        if (!AccountDigestCache.LooksValid(digest))
        {
            return false;
        }

        // 统一大写再比：实测两台设备广播的是同一个值、只是大小写不同
        //（手机报 A1B2C3，另一台 Windows 报 a1b2c3），按 Ordinal 比会让它每 20s 抖一次，
        // 每次抖动都白补发一轮 ANNOUNCE，日志也被刷满。
        digest = digest.ToUpperInvariant();

        // 先按设备记账 —— 这一步不受下面的「冻结」影响，任何时候都要做。
        // 同时判「这台设备之前报的是不是另一个值」：是的话就是换账号。
        var switched = false;
        if (address is not null)
        {
            var key = NormalizeAddress(address);
            if (_adByAddress.TryGetValue(key, out var previousAtAddress)
                && !string.Equals(previousAtAddress, digest, StringComparison.OrdinalIgnoreCase))
            {
                switched = true;
            }

            _adByAddress[key] = digest;
        }

        if (deviceId is { Length: > 0 })
        {
            if (_adByDeviceId.TryGetValue(deviceId, out var previousOfDevice)
                && !string.Equals(previousOfDevice, digest, StringComparison.OrdinalIgnoreCase))
            {
                switched = true;
            }

            _adByDeviceId[deviceId] = digest;
        }

        if (string.Equals(LocalAccountDigest, digest, StringComparison.OrdinalIgnoreCase))
        {
            LocalAccountDigest = digest;      // 顺手把本地存的旧大小写对齐
            return false;
        }

        if (!string.IsNullOrEmpty(LocalAccountDigest) && !switched && !RelearnAllowed)
        {
            if (_adMismatchLogged.Add(digest))
            {
                Log?.Invoke(this,
                    $"设备 {address ?? deviceId ?? "?"} 的同账号摘要 AD={digest} 与已采用的 {LocalAccountDigest} 不同"
                    + " —— 这是**另一台设备/另一个账号**，全局值不动，单播给它时带它自己的值");
            }

            return false;
        }

        var previous = LocalAccountDigest;
        LocalAccountDigest = digest;
        Log?.Invoke(this,
            switched
                ? $"设备 {address ?? deviceId} 换了账号：AD {previous} → {digest} —— 已采纳并补发 ANNOUNCE"
                : $"采用对端的同账号摘要 AD={digest}（原值 "
                  + $"{(string.IsNullOrEmpty(previous) ? "空" : previous)}），补发一次 ANNOUNCE");

        SendAnnounceOnce();
        return true;
    }

    /// <summary>
    /// 强制把全局 AD 设为该值（不经过「换账号/别的设备」判定）。
    ///
    /// <para>只在一种场合用：某台手机**已经 accept 了我们** ⇒ cache 里它的 AD 就是当前主账号，
    /// 发现层直接对齐，组播兜底才不会带成另一台手机的值。</para>
    /// </summary>
    public void SetGlobalDigest(string? digest)
    {
        if (!AccountDigestCache.LooksValid(digest))
        {
            return;
        }

        var value = digest!.ToUpperInvariant();
        if (string.Equals(LocalAccountDigest, value, StringComparison.OrdinalIgnoreCase))
        {
            LocalAccountDigest = value;
            return;
        }

        var previous = LocalAccountDigest;
        LocalAccountDigest = value;
        Log?.Invoke(this,
            $"全局 AD 按「实际 accept 的那台设备」纠正：{(string.IsNullOrEmpty(previous) ? "空" : previous)} → {value}"
            + "，补发一次 ANNOUNCE");
        SendAnnounceOnce();
    }

    /// <summary>是否允许覆盖已采用的 AD（<c>OHELPER_AD_RELEARN=1</c>，排查用；换账号已自动跟随）。</summary>
    private static bool RelearnAllowed
        => Environment.GetEnvironmentVariable("OHELPER_AD_RELEARN") is { Length: > 0 } flag
           && (flag == "1" || flag.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>主动发一次 ANNOUNCE：组播兜底 + 对已知对端单播。</summary>
    /// <remarks>
    /// 协议里 ANNOUNCE 的正常路径是**单播到对端的 SDP 端口（10151）**，
    /// 组播那条只是为了「刚启动、还不知道对端地址」时不至于完全隐形。
    /// </remarks>
    public bool SendAnnounceOnce()
    {
        if (_responder is null)
        {
            Log?.Invoke(this, "补发 ANNOUNCE 失败：响应 socket 未就绪");
            return false;
        }

        var sent = false;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(BuildAnnounce());

            try
            {
                _responder.Send(bytes, bytes.Length,
                    new IPEndPoint(IPAddress.Parse(MulticastGroup), DiscoveryPort));
                sent = true;
            }
            catch (Exception ex)
            {
                Log?.Invoke(this, $"ANNOUNCE 组播失败：{ex.GetType().Name}");
            }

            foreach (var peer in _peerEndpoints)
            {
                try
                {
                    // [*] 单播必须带**这台对端自己的** AD：同局域网里两台设备 AD 不同时，
                    //   用全局值必然有一台判 different_account_digest 直接丢弃。
                    var target = peer.Key;
                    var ad = DigestFor(target);
                    var payload = string.Equals(ad, LocalAccountDigest, StringComparison.OrdinalIgnoreCase)
                        ? bytes
                        : Encoding.UTF8.GetBytes(BuildAnnounce(ad));

                    _responder.Send(payload, payload.Length, peer.Value);
                    sent = true;
                }
                catch
                {
                    // 单个对端发不出去不影响其他
                }
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke(this, $"补发 ANNOUNCE 失败：{ex.GetType().Name}: {ex.Message}");
        }

        return sent;
    }

    public bool IsRunning { get; private set; }

    public int ObservedCount { get; private set; }

    public void Start()
    {
        if (IsRunning)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        IsRunning = true;

        StartMulticastListener();
        StartResponder();
        StartTcpProbeListener();

        if (SendQuery)
        {
            _queryLoop = Task.Run(() => QueryLoopAsync(_cts.Token));
        }

        if (SendAnnounce)
        {
            _announceLoop = Task.Run(() => AnnounceLoopAsync(_cts.Token));
        }

        Log?.Invoke(this, $"SDP 已启动（监听 UDP {DiscoveryPort} / TCP {DiscoveryPort}，"
                          + $"主动应答 {(RespondToQueries ? "开" : "关")}，"
                          + $"QUERY {(SendQuery ? "开" : "关")}，"
                          + $"ANNOUNCE 每 {AnnounceIntervalSeconds}s）");
    }

    private void StartMulticastListener()
    {
        try
        {
            var client = new UdpClient();
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            client.ExclusiveAddressUse = false;
            client.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));

            var group = IPAddress.Parse(MulticastGroup);
            var joined = false;
            foreach (var address in LocalAddresses())
            {
                try
                {
                    client.JoinMulticastGroup(group, address);
                    joined = true;
                }
                catch
                {
                    // 某个网卡不支持组播就跳过
                }
            }

            if (!joined)
            {
                client.JoinMulticastGroup(group);
            }

            _multicast = client;
            _multicastLoop = Task.Run(() => MulticastLoopAsync(client, _cts!.Token));
        }
        catch (Exception ex)
        {
            Log?.Invoke(this, $"UDP {DiscoveryPort} 监听失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void StartResponder()
    {
        try
        {
            var client = new UdpClient();
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            client.Client.Bind(new IPEndPoint(IPAddress.Any, ResponsePort));
            _responder = client;

            // SENSELESS-ACK 回到 DSP=10151 —— 加一条接收循环处理它。
            _ = Task.Run(() => ResponderLoopAsync(client, _cts!.Token));
        }
        catch (Exception ex)
        {
            Log?.Invoke(this, $"UDP {ResponsePort} 绑定失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>responder socket 的接收循环（处理 SENSELESS-ACK 等回包）。</summary>
    private async Task ResponderLoopAsync(UdpClient client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var received = await client.ReceiveAsync(ct).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(received.Buffer);
                var address = received.RemoteEndPoint.Address.MapToIPv4().ToString();
                HandleMessage(text, address, received.RemoteEndPoint.Port, null);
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
                Log?.Invoke(this, $"UDP {ResponsePort} 接收异常：{ex.GetType().Name}");
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    private void StartTcpProbeListener()
    {
        try
        {
            var listener = new TcpListener(IPAddress.Any, DiscoveryPort);
            listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Start();
            _tcpProbe = listener;
            _tcpLoop = Task.Run(() => TcpProbeLoopAsync(listener, _cts!.Token));
        }
        catch (Exception ex)
        {
            Log?.Invoke(this, $"TCP {DiscoveryPort} 监听失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task MulticastLoopAsync(UdpClient client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var received = await client.ReceiveAsync(ct).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(received.Buffer);
                var address = received.RemoteEndPoint.Address.MapToIPv4().ToString();

                // 组播里可能混着别人的 SSDP，先按 NS 过滤
                if (!text.Contains(Namespace, StringComparison.Ordinal))
                {
                    continue;
                }

                HandleMessage(text, address, received.RemoteEndPoint.Port, null);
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
                Log?.Invoke(this, $"组播接收异常：{ex.GetType().Name}");
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task TcpProbeLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                var peerIp = client.Client.RemoteEndPoint is IPEndPoint peer
                    ? NormalizeAddress(peer.Address.MapToIPv4().ToString())
                    : "?";
                if (!TryEnterTcpProbe(peerIp, out var rejectReason))
                {
                    var now = DateTime.UtcNow.Ticks;
                    if (now - _lastTcpProbeLimitLogTicks > TimeSpan.TicksPerSecond * 10)
                    {
                        _lastTcpProbeLimitLogTicks = now;
                        Log?.Invoke(this, $"TCP {DiscoveryPort} 拒收 {peerIp}：{rejectReason}");
                    }

                    try { client.Close(); } catch { /* 刚拒收的连接 */ }
                    continue;
                }

                // 不用 ct 作为 Task.Run 的取消令牌：避免 accept 后刚好取消导致任务不执行、槽位/client 泄漏。
                _ = Task.Run(() => HandleTcpProbeAsync(client, peerIp, ct), CancellationToken.None);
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
                Log?.Invoke(this, $"TCP 接受连接异常：{ex.GetType().Name}");
                client?.Dispose();
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }

    private bool TryEnterTcpProbe(string peerIp, out string rejectReason)
    {
        lock (_tcpProbeGate)
        {
            if (_tcpProbeActive >= MaxTcpProbeConcurrent)
            {
                rejectReason = $"并发处理已达上限 {MaxTcpProbeConcurrent}";
                return false;
            }

            _tcpProbeActiveByIp.TryGetValue(peerIp, out var perIp);
            if (perIp >= MaxTcpProbePerIp)
            {
                rejectReason = $"同 IP 并发处理已达上限 {MaxTcpProbePerIp}";
                return false;
            }

            _tcpProbeActiveByIp[peerIp] = perIp + 1;
            _tcpProbeActive++;
            rejectReason = string.Empty;
            return true;
        }
    }

    private void ExitTcpProbe(string peerIp)
    {
        lock (_tcpProbeGate)
        {
            if (_tcpProbeActive > 0)
            {
                _tcpProbeActive--;
            }

            if (_tcpProbeActiveByIp.TryGetValue(peerIp, out var perIp))
            {
                if (perIp <= 1)
                {
                    _tcpProbeActiveByIp.Remove(peerIp);
                }
                else
                {
                    _tcpProbeActiveByIp[peerIp] = perIp - 1;
                }
            }
        }
    }

    private async Task HandleTcpProbeAsync(TcpClient client, string peerIp, CancellationToken ct)
    {
        try
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    client.SendTimeout = (int)TcpProbeReadTimeout.TotalMilliseconds;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TcpProbeReadTimeout);
                    using var stream = client.GetStream();
                    var buffer = new byte[4096];
                    var read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        return;
                    }

                    var text = Encoding.UTF8.GetString(buffer, 0, read);
                    var endpoint = client.Client.RemoteEndPoint as IPEndPoint;
                    var address = endpoint?.Address.MapToIPv4().ToString() ?? peerIp;
                    HandleMessage(text, address, endpoint?.Port ?? 0, stream);
                }
                catch (OperationCanceledException)
                {
                    // 3s 内没发首包 / 服务正在停止：静默关闭，不记异常日志。
                }
                catch (Exception ex)
                {
                    Log?.Invoke(this, $"TCP 探测处理异常（{peerIp}）：{ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        finally
        {
            ExitTcpProbe(peerIp);
        }
    }

    /// <summary>
    /// 主动探测一个对端地址：连它的 TCP 10150，发 QUERY，把回来的 ANNOUNCE 走正常发现流程。
    /// </summary>
    /// <remarks>
    /// 组播（239.255.255.250）在 NAT / 跨网段场景完全不通 —— 本机 10.1.1.10 与手机
    /// 192.168.1.10 就是这种。而 TCP 10150 是协议里「组播被挡时的兜底」通道：
    /// 手机在这个端口上必然应答 ANNOUNCE（实测 183 字节，与官方
    /// <c>DiscProbe: Probe 192.168.1.10:10150, response(183)</c> 完全一致）。
    ///
    /// 地址由 <see cref="LanSweep"/> 扫出来，这里只负责「问一句」。
    /// </remarks>
    /// <returns>拿到了对端 ANNOUNCE 返回 <c>true</c>。</returns>
    public async Task<bool> ProbePeerAsync(IPAddress address, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(2500));

            using var client = new TcpClient();
            await client.ConnectAsync(address, DiscoveryPort, timeout.Token).ConfigureAwait(false);

            using var stream = client.GetStream();

            // 先问：QUERY 让对端回 ANNOUNCE
            var query = Encoding.UTF8.GetBytes(BuildQuery());
            await stream.WriteAsync(query, timeout.Token).ConfigureAwait(false);
            await stream.FlushAsync(timeout.Token).ConfigureAwait(false);

            string? text = null;
            var buffer = new byte[8192];
            try
            {
                // 读超时单独算：对端不回 ANNOUNCE 时也要继续把自我介绍发出去
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readTimeout.CancelAfter(TimeSpan.FromMilliseconds(1200));
                var read = await stream.ReadAsync(buffer, readTimeout.Token).ConfigureAwait(false);
                if (read > 0)
                {
                    text = Encoding.UTF8.GetString(buffer, 0, read);
                }
            }
            catch (OperationCanceledException)
            {
                // 对端在本连接上不回 ANNOUNCE，继续走自我介绍
            }

            if (text is null)
            {
                return false;
            }

            var headers = ParseHeaders(text);
            if (headers is null)
            {
                return false;
            }

            var deviceType = int.TryParse(headers.GetValueOrDefault("DT"), out var dt) ? dt : 0;
            var peerDigest = headers.GetValueOrDefault("AD", string.Empty);

            // [!!!] 自我介绍必须**带着对端的 AD** 发出去，顺序不能反。
            //   手机收到 AD 不匹配的 ANNOUNCE 直接 Discard（官方日志：
            //   `Discard sdp/senseless different account_digest=`），既不登记也不会连回来。
            //   而扫网段时我们手里往往还没有 AD（或者被别的 Windows 广播污染过），
            //   所以先采用这一条 ANNOUNCE 里的值，再自我介绍 —— 否则「扫得到设备但不会自动连接」。
            if (deviceType == 8 && AccountDigestCache.LooksValid(peerDigest))
            {
                AdoptAccountDigest(peerDigest, address.ToString());
            }

            // 再自我介绍：让对端把我们登记进它的设备列表（反向不一定自动发生）
            try
            {
                var announce = Encoding.UTF8.GetBytes(
                    BuildAnnounce(AccountDigestCache.LooksValid(peerDigest) ? peerDigest.ToUpperInvariant() : null));
                await stream.WriteAsync(announce, timeout.Token).ConfigureAwait(false);
                await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                // 自我介绍失败不影响已经拿到的 ANNOUNCE
            }

            // 扫网段只为了找手机：DT=8 是 Android。Windows 机（DT=6）只有同账号才收，
            // 否则会把局域网里别人的电脑（实测宿主机 ASDB1）也塞进设备库。
            var sameAccount = !string.IsNullOrEmpty(LocalAccountDigest)
                              && string.Equals(peerDigest, LocalAccountDigest, StringComparison.OrdinalIgnoreCase);
            if (deviceType != 8 && !sameAccount)
            {
                return false;
            }

            // 对端的 SDP 应答端口固定 10151（ANNOUNCE 里的 DSP 也是这个），
            // 这里传 ResponsePort 是为了把对端记进 _peerEndpoints，后续单播 ANNOUNCE 用。
            HandleMessage(text, address.ToString(), ResponsePort, null);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            // 注意：不要写「失败」二字 —— DeviceDiscoveryService 会把含「失败」的日志提成 Warn，
            // 而扫网段时对端不应答是常态，不该刷警告。
            Log?.Invoke(this, $"主动探测 {address} 未应答：{ex.GetType().Name}");
            return false;
        }
    }

    private void HandleMessage(string text, string address, int sourcePort, NetworkStream? replyStream)
    {
        var headers = ParseHeaders(text);
        if (headers is null)
        {
            return;
        }

        if (!_gotAnyMessage)
        {
            _gotAnyMessage = true;
            var head = (text.Length > 24 ? text[..24] : text).Replace('\r', ' ').Replace('\n', ' ');
            Log?.Invoke(this, $"首条 SDP 报文已收到（来自 {address}）：{head}");
        }

        var isQuery = text.StartsWith("QUERY", StringComparison.OrdinalIgnoreCase);
        var isAnnounce = text.StartsWith("ANNOUNCE", StringComparison.OrdinalIgnoreCase);
        var isSenselessAck = text.StartsWith("SENSELESS-ACK", StringComparison.OrdinalIgnoreCase);

        if (!isQuery && !isAnnounce && !isSenselessAck)
        {
            return; // GOODBYE / SENSELESS(探测) 等暂不处理
        }

        var deviceId = headers.GetValueOrDefault("PDID", string.Empty);
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        if (string.Equals(deviceId, LocalDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return; // 自己的广播
        }

        // 记住对端的 SDP 端口，后续主动 ANNOUNCE 走单播（协议里的正常路径）。
        if (sourcePort > 0)
        {
            try
            {
                _peerEndpoints[address] = new IPEndPoint(IPAddress.Parse(address), sourcePort);
                if (_peerEndpoints.Count > 16)
                {
                    _peerEndpoints.Clear(); // 防止跨网段漫游时无限积累
                }
            }
            catch
            {
                // 地址解析失败就跳过
            }
        }

        var dataPort = int.TryParse(headers.GetValueOrDefault("CSP"), out var csp) ? csp : 0;

        if (isAnnounce || isSenselessAck)
        {
            ObservedCount++;
            var observation = new ScpObservation(
                DeviceId: deviceId,
                Name: headers.GetValueOrDefault("DN", string.Empty),
                DeviceType: int.TryParse(headers.GetValueOrDefault("DT"), out var dt) ? dt : 0,
                Address: address,
                DataPort: dataPort,
                AccountDigest: headers.GetValueOrDefault("AD", string.Empty),
                VirtualIp: headers.GetValueOrDefault("VIRTUAL_IP", string.Empty),
                RawMessage: text);

            _seenPeers[deviceId] = DateTimeOffset.Now;
            DeviceObserved?.Invoke(this, observation);

            if (isSenselessAck)
            {
                _senselessAckSeen = true;
                _senselessRounds = 0;
                _lastSenselessAttemptUtc = default;
                Log?.Invoke(this, $"SENSELESS-ACK 已收到（{address}）—— 手机全过 7 个过滤器（同账号 + 无感/多屏开关都开），"
                                  + "立刻重拨 10152（声明 keyType=2 时手机直接 accept，不弹授权框）");
                SenselessAcked?.Invoke(this, observation);
            }

            // 发现新手机（DT=8）时立刻发一次 SENSELESS 探测，不等周期循环 ——
            // 官方链路是 probe_senseless → 手机回 ack → 手机主动连 10152。
            // [!] 只在**首次**登记这个地址时触发（AddSenselessTarget 返回 true）；
            //   手机每 10s 发一次 ANNOUNCE，每次都发探测没必要。
            if (observation.DeviceType == 8 && !isSenselessAck && AddSenselessTarget(address))
            {
                try
                {
                    SendSenselessProbeOnce();
                }
                catch
                {
                    // 发不出去不阻塞发现流程（SendSenselessProbeOnce 内部已记日志）
                }
            }
        }

        if (isQuery && (RespondToQueries || replyStream is not null))
        {
            var response = BuildAnnounce();
            if (replyStream is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(response);
                replyStream.Write(bytes, 0, bytes.Length);
                replyStream.Flush();
            }
            else if (RespondToQueries && _responder is not null)
            {
                var target = new IPEndPoint(IPAddress.Parse(address), sourcePort > 0 ? sourcePort : ResponsePort);
                var bytes = Encoding.UTF8.GetBytes(response);
                _responder.Send(bytes, bytes.Length, target);
            }
        }
    }

    private static Dictionary<string, string>? ParseHeaders(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var lines = text.Replace("\r\n", "\n").Split('\n');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (key.Length > 0)
            {
                headers[key] = value;
            }
        }

        return headers;
    }

    private string CurrentName => LocalNameProvider?.Invoke() ?? LocalName;

    private string BuildAnnounce(string? accountDigest = null)
    {
        var builder = new StringBuilder();
        builder.Append("ANNOUNCE * HTTP/1.1\r\n");
        builder.Append("MAN: \"sdp/1\"\r\n");
        builder.Append("NS: ").Append(Namespace).Append("\r\n");
        builder.Append("DSP: ").Append(ResponsePort).Append("\r\n");
        builder.Append("CSP: ").Append(DataPort).Append("\r\n");
        builder.Append("DMS: 0\r\n");
        builder.Append("PDID: ").Append(LocalDeviceId).Append("\r\n");
        builder.Append("AD: ").Append(accountDigest ?? LocalAccountDigest).Append("\r\n");
        builder.Append("DT: 6\r\n");
        builder.Append("DN: ").Append(CurrentName).Append("\r\n");
        builder.Append("VIRTUAL_IP: \r\n");
        builder.Append("NSDATA: \r\n");
        builder.Append("\r\n");
        return builder.ToString();
    }

    private string BuildQuery()
    {
        var builder = new StringBuilder();
        builder.Append("QUERY * HTTP/1.1\r\n");
        builder.Append("MAN: \"sdp/1\"\r\n");
        builder.Append("NS: ").Append(Namespace).Append("\r\n");
        builder.Append("DSP: ").Append(ResponsePort).Append("\r\n");
        builder.Append("DMS: 0\r\n");
        builder.Append("PDID: ").Append(LocalDeviceId).Append("\r\n");
        builder.Append("AD: \r\n");
        builder.Append("DT: 6\r\n");
        builder.Append("DN: ").Append(CurrentName).Append("\r\n");
        builder.Append("VIRTUAL_IP: \r\n");
        builder.Append("\r\n");
        return builder.ToString();
    }

    /// <summary>
    /// 构造 SENSELESS 探测报文 —— 格式与 ANNOUNCE 相同（纯文本头），仅首行换成 <c>SENSELESS</c>。
    ///
    /// 手机收到后：① 解出 <c>AD</c>（account digest）与自己比对；② 同账号则回 SENSELESS-ACK
    /// 并**主动连我们的 10152**（<c>on_onet_pair_request_callback: senseless → accept_onet_pair</c>）。
    /// 这就是官方「无感连接」的触发器 —— 我们不拨手机（手机不 accept 拨号方的 interact hello），
    /// 而是让手机连过来（phone→PC 方向实测是通的）。
    /// </summary>
    private string BuildSenseless(string? accountDigest = null)
    {
        var builder = new StringBuilder();
        builder.Append("SENSELESS * HTTP/1.1\r\n");
        builder.Append("MAN: \"sdp/1\"\r\n");
        builder.Append("NS: ").Append(Namespace).Append("\r\n");
        builder.Append("DSP: ").Append(ResponsePort).Append("\r\n");
        builder.Append("CSP: ").Append(DataPort).Append("\r\n");
        builder.Append("DMS: 0\r\n");
        builder.Append("PDID: ").Append(LocalDeviceId).Append("\r\n");
        builder.Append("AD: ").Append(accountDigest ?? LocalAccountDigest).Append("\r\n");
        builder.Append("DT: 6\r\n");
        builder.Append("DN: ").Append(CurrentName).Append("\r\n");
        builder.Append("\r\n");
        return builder.ToString();
    }

    /// <summary>
    /// 发一次 SENSELESS 探测：对每个已知对端**单播到它的 UDP 19266**（senseless 接收口），
    /// 同时向组播 <c>239.255.255.250:19524</c> 兜底。
    ///
    /// 单播必须带**这台对端自己的** AD（同 ANNOUNCE 的多设备坑）。
    /// 对端收到后应主动连我方 10152 —— 不需要我们去拨。
    /// </summary>
    public bool SendSenselessProbeOnce()
    {
        if (_responder is null)
        {
            Log?.Invoke(this, "发 SENSELESS 失败：响应 socket 未就绪");
            return false;
        }

        var sent = false;
        try
        {
            // 组播兜底（同网段才到得了）。
            // 打两个端口：19524 是官方 senseless 组播口；10150 是 SDP 常规口 ——
            // 手机侧 LanAdvertiser 是在**同一个 socket** 上同时处理 ANNOUNCE 和 SENSELESS 的
            //（op/d.java：先判 "ANNOUNCE" 再判 "SENSELESS"，同一个 bArr/str），
            // 所以常规口也必须试一发。UDP 多一个包的成本可以忽略，但少试就等于赌。
            var multicastBytes = Encoding.UTF8.GetBytes(BuildSenseless());
            foreach (var port in new[] { SenselessMulticastPort, DiscoveryPort })
            {
                try
                {
                    _responder.Send(multicastBytes, multicastBytes.Length,
                        new IPEndPoint(IPAddress.Parse(MulticastGroup), port));
                    sent = true;
                }
                catch (Exception ex)
                {
                    Log?.Invoke(this, $"SENSELESS 组播 {port} 失败：{ex.GetType().Name}");
                }
            }

            // 单播到每个已知对端（跨网段也能到）。
            // 目标 = _peerEndpoints（收到过对端 SDP 报文才有）∪ _senselessTargets（发现设备时灌进来的），
            // 后者不能省：跨网段场景我们根本收不到手机的组播，只靠前者会一条都发不出去。
            var targets = new HashSet<string>(_senselessTargets.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var peer in _peerEndpoints)
            {
                targets.Add(peer.Key);
            }

            foreach (var target in targets)
            {
                if (!IPAddress.TryParse(target, out var ip))
                {
                    continue;
                }

                // 同样两个端口：19266 = 官方 senseless 接收口（账号就绪才开），10150 = SDP 常规口。
                foreach (var port in new[] { SenselessListenPort, DiscoveryPort })
                {
                    try
                    {
                        var ad = DigestFor(target);
                        var payload = Encoding.UTF8.GetBytes(BuildSenseless(ad));
                        _responder.Send(payload, payload.Length, new IPEndPoint(ip!, port));
                        sent = true;
                    }
                    catch (Exception ex)
                    {
                        Log?.Invoke(this, $"SENSELESS 单播 {target}:{port} 失败：{ex.GetType().Name}");
                    }
                }
            }

            if (sent && DateTime.UtcNow - _lastSenselessLogUtc > TimeSpan.FromSeconds(60))
            {
                // 每 10s 发一轮，但日志每 60s 只打一条：诊断期要能看见「到底发没发」，
                // 又不能刷屏（这条已提到 Info，见 DeviceDiscoveryService 的 SDP 日志过滤器）。
                _lastSenselessLogUtc = DateTime.UtcNow;
                Log?.Invoke(this, $"SENSELESS 探测已发 → {targets.Count} 个目标"
                                  + $"（单播 :{SenselessListenPort}/:{DiscoveryPort}，组播 {MulticastGroup}:{SenselessMulticastPort}/:{DiscoveryPort}）");
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke(this, $"发 SENSELESS 失败：{ex.GetType().Name}: {ex.Message}");
        }

        return sent;
    }

    /// <summary>
    /// 登记一个「已知设备地址」，SENSELESS 探测会单播给它。
    ///
    /// <para>必须从外部灌：跨网段（本机 10.x、手机 192.168.x）时手机根本收不到我们的组播，
    /// 我们也不会收到它的 ANNOUNCE，<c>_peerEndpoints</c> 永远是空 —— 只靠它会一条探测都发不出去。
    /// 设备列表（DT=8 的 observation）才是可靠的地址来源。</para>
    /// </summary>
    public bool AddSenselessTarget(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || !IPAddress.TryParse(address, out _))
        {
            return false;
        }

        if (_senselessTargets.TryAdd(address, 0))
        {
            if (_senselessTargets.Count > 32)
            {
                _senselessTargets.Clear();
                _senselessTargets[address] = 0;
            }

            // 新目标 = 新机会，重新按快速节奏试；不要沿用上一个地址的 5 分钟退避。
            _senselessRounds = 0;
            _lastSenselessAttemptUtc = default;

            return true;
        }

        return false;
    }

    private async Task QueryLoopAsync(CancellationToken ct)
    {
        var target = new IPEndPoint(IPAddress.Parse(MulticastGroup), DiscoveryPort);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_responder is not null)
                {
                    var bytes = Encoding.UTF8.GetBytes(BuildQuery());
                    _responder.Send(bytes, bytes.Length, target);
                }

                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log?.Invoke(this, $"发送 QUERY 失败：{ex.GetType().Name}");
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>周期性主动广播 ANNOUNCE（首轮立即发，不等一个间隔）。</summary>
    private async Task AnnounceLoopAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(3, AnnounceIntervalSeconds));
        while (!ct.IsCancellationRequested)
        {
            SendAnnounceOnce();

            // SENSELESS 探测：让手机主动连过来（官方无感连接的触发器）。
            // 判定用「两个来源都空才跳过」—— 跨网段时 _peerEndpoints 恒空，但设备列表里
            // 已经有手机地址（_senselessTargets），这时候必须照发。
            var alreadyConnected = false;
            try
            {
                alreadyConnected = IsPeerConnected?.Invoke() == true;
            }
            catch
            {
                // 状态查询失败不影响 ANNOUNCE；按未连接处理
            }

            if (alreadyConnected)
            {
                // 已经连上了：停止探测并清零计数，避免 6/30 轮后仍弹出「请打开无感连接」的 WARN。
                _senselessRounds = 0;
                _lastSenselessAttemptUtc = default;
            }
            else if (!_senselessAckSeen && (!_peerEndpoints.IsEmpty || !_senselessTargets.IsEmpty))
            {
                // 前 30 轮按正常间隔发；仍无 ACK 就降到 5 分钟一次。
                // 手机侧开关没开/账号不一致时，10s 一轮只会稳定刷日志，不会再变通。
                var fastInterval = TimeSpan.FromSeconds(Math.Max(3, AnnounceIntervalSeconds));
                var due = _senselessRounds < SenselessFastRounds
                    ? DateTime.UtcNow - _lastSenselessAttemptUtc >= fastInterval
                    : DateTime.UtcNow - _lastSenselessAttemptUtc >= SenselessSlowInterval;

                if (due)
                {
                    SendSenselessProbeOnce();
                    _lastSenselessAttemptUtc = DateTime.UtcNow;
                    _senselessRounds++;

                    // 只在第 6 轮和第 30 轮各提示一次：既让用户看见，又不再每 60s 刷屏。
                    if (_senselessRounds == 6)
                    {
                        Log?.Invoke(this, "SENSELESS 已连发 6 轮仍无 ACK（10s/轮）"
                                          + " —— 请确认手机上已打开「无感连接」开关（设置 → 连接与共享 → 多屏协同/跨屏互联），"
                                          + "并确认它与本机登录同一个 OPPO 账号；开关关着时手机会直接丢弃 senseless 探测");
                    }
                    else if (_senselessRounds == SenselessFastRounds)
                    {
                        Log?.Invoke(this, $"SENSELESS 已连发 {SenselessFastRounds} 轮仍无 ACK"
                                          + " —— 降为每 5 分钟重试一次；开关打开/账号一致后收到 ACK 会自动恢复");
                    }
                }
            }

            try
            {
                await Task.Delay(interval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static IEnumerable<IPAddress> LocalAddresses()
    {
        IPAddress[] addresses;
        try
        {
            addresses = Dns.GetHostAddresses(Dns.GetHostName());
        }
        catch
        {
            yield break;
        }

        foreach (var address in addresses)
        {
            if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
            {
                yield return address;
            }
        }
    }

    public void Dispose()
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

        _multicast?.Dispose();
        _multicast = null;
        _responder?.Dispose();
        _responder = null;

        try
        {
            _tcpProbe?.Stop();
        }
        catch
        {
            // 忽略
        }

        _tcpProbe = null;

        foreach (var task in new[] { _multicastLoop, _tcpLoop, _queryLoop, _announceLoop })
        {
            try
            {
                task?.Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // 停止过程中的异常无需上报
            }
        }

        _cts?.Dispose();
        _cts = null;
        _multicastLoop = null;
        _tcpLoop = null;
        _queryLoop = null;
        _announceLoop = null;
    }
}
