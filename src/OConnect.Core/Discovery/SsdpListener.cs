using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OConnect.Core.Discovery;

/// <summary>
/// 一条 SSDP 观测结果（NOTIFY 或 M-SEARCH 响应的报头快照）。
/// </summary>
public sealed class SsdpObservation
{
    /// <summary>设备描述文件地址（LOCATION 报头），NOTIFY 的 byebye 报文可能为空。</summary>
    public string Location { get; init; } = "";

    /// <summary>SERVER 报头，通常包含系统版本与 UPnP 版本。</summary>
    public string Server { get; init; } = "";

    /// <summary>ST（M-SEARCH 响应）或 NT（NOTIFY）报头，两者合并后取其一。</summary>
    public string St { get; init; } = "";

    /// <summary>USN 报头，形如 <c>uuid:xxxx::urn:schemas-upnp-org:device:MediaRenderer:1</c>。</summary>
    public string Usn { get; init; } = "";

    /// <summary>USER-AGENT 报头。</summary>
    public string UserAgent { get; init; } = "";

    /// <summary>报文来源的 IP 地址。</summary>
    public string SourceAddress { get; init; } = "";

    /// <summary>观测时间。</summary>
    public DateTimeOffset SeenAt { get; init; } = DateTimeOffset.Now;
}

/// <summary>
/// 极简 SSDP（UPnP 发现协议）监听器：只依赖 BCL。
/// 一路套接字绑定 1900 收组播 NOTIFY，另一路绑定临时端口用于发 M-SEARCH 并收单播响应。
/// 任一路失败只记录日志，不影响另一路。
/// </summary>
public sealed class SsdpListener : IDisposable
{
    private const string SsdpGroup = "239.255.255.250";
    private const int SsdpPort = 1900;

    // 同一 USN（或 Location）在 10 秒内不重复上报。
    private const int DedupSeconds = 10;

    private static readonly IPAddress MulticastAddress = IPAddress.Parse(SsdpGroup);
    private static readonly IPEndPoint MulticastEndPoint = new IPEndPoint(MulticastAddress, SsdpPort);

    private readonly object _sync = new object();

    // 绑定 1900 的组播监听套接字，每块可用网卡一个。
    private readonly List<UdpClient> _notifyClients = new List<UdpClient>();

    // 接收循环任务：只做登记，Stop 时靠取消令牌让它们自行退出。
    private readonly List<Task> _tasks = new List<Task>();

    // 去重表：key = "usn:xxx" 或 "loc:xxx"。
    private readonly Dictionary<string, DateTimeOffset> _lastReported = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);

    private UdpClient? _searchClient;
    private CancellationTokenSource? _cts;
    private bool _running;

    /// <summary>每收到一条新的 SSDP 报文（去重后）触发一次；在锁外触发。</summary>
    public event EventHandler<SsdpObservation>? Observed;

    /// <summary>运行日志（中文）。</summary>
    public event EventHandler<string>? Log;

    /// <summary>是否正在监听。</summary>
    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _running;
            }
        }
    }

    /// <summary>开始监听；幂等。成功后可用 <see cref="SendSearch"/> 主动催一次发现。</summary>
    public void Start()
    {
        CancellationToken token;

        lock (_sync)
        {
            if (_running)
            {
                return;
            }

            _running = true;
            _notifyClients.Clear();
            _tasks.Clear();
            _lastReported.Clear();

            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            token = _cts.Token;
        }

        int interfaceCount = 0;

        foreach (NetworkInterface nic in CollectInterfaces())
        {
            IPAddress? localAddress = GetIpv4Address(nic);
            UdpClient? client = TryCreateNotifyClient(localAddress, out string error);

            if (client == null)
            {
                LogLine($"SSDP：网卡 {nic.Name} 监听失败（{error}），已跳过");
                continue;
            }

            Attach(client, token, true);
            interfaceCount++;
        }

        // 兜底：没有网卡通过过滤条件时，仍然用系统默认接口尝试加入组播组。
        if (interfaceCount == 0)
        {
            UdpClient? fallback = TryCreateNotifyClient(null, out string fallbackError);

            if (fallback == null)
            {
                LogLine("SSDP 组播监听启动失败：没有可用的 IPv4 多播网卡（" + fallbackError + "）");
            }
            else
            {
                Attach(fallback, token, true);
                interfaceCount = 1;
            }
        }

        // 发送 M-SEARCH 并从同一套接字收单播响应；即使组播监听失败也值得一试。
        UdpClient? search = TryCreateSearchClient(out string searchError);

        if (search == null)
        {
            LogLine("SSDP 单播响应通道启动失败：" + searchError);
        }
        else
        {
            Attach(search, token, false);
        }

        if (interfaceCount == 0 && search == null)
        {
            CancellationTokenSource? cts;

            lock (_sync)
            {
                _running = false;
                cts = _cts;
                _cts = null;
            }

            try
            {
                cts?.Cancel();
            }
            catch (Exception)
            {
                // 清理阶段忽略。
            }

            cts?.Dispose();
            return;
        }

        LogLine($"SSDP 已启动，监听网卡 {interfaceCount} 个");
    }

    /// <summary>停止监听并关闭两路套接字；可重复调用。</summary>
    public void Stop()
    {
        CancellationTokenSource? cts;
        List<UdpClient> clients = new List<UdpClient>();
        bool wasRunning;

        lock (_sync)
        {
            wasRunning = _running;
            _running = false;

            cts = _cts;
            _cts = null;

            clients.AddRange(_notifyClients);
            _notifyClients.Clear();

            if (_searchClient != null)
            {
                clients.Add(_searchClient);
                _searchClient = null;
            }

            _tasks.Clear();
            _lastReported.Clear();
        }

        try
        {
            cts?.Cancel();
        }
        catch (Exception ex)
        {
            LogLine("SSDP 取消监听异常：" + ex.Message);
        }

        foreach (UdpClient client in clients)
        {
            try
            {
                client.Dispose();
            }
            catch (Exception)
            {
                // 关闭套接字异常无处理价值。
            }
        }

        cts?.Dispose();

        if (wasRunning)
        {
            LogLine("SSDP 已停止");
        }
    }

    /// <summary>主动发一次 M-SEARCH（MX=2）以加速发现；未启动时只写日志、不抛异常。</summary>
    /// <param name="searchTarget">搜索目标，默认 <c>ssdp:all</c>，也可以传 <c>urn:schemas-upnp-org:device:MediaRenderer:1</c>。</param>
    public void SendSearch(string searchTarget = "ssdp:all")
    {
        UdpClient? client;

        lock (_sync)
        {
            client = _searchClient;
        }

        if (client == null)
        {
            LogLine("SSDP 未启动，忽略 M-SEARCH");
            return;
        }

        string target = string.IsNullOrWhiteSpace(searchTarget) ? "ssdp:all" : searchTarget.Trim();

        // UPnP 要求 MAN 为 "ssdp:discover"（带引号），MX 指定设备随机延迟的上限（秒）。
        string message =
            "M-SEARCH * HTTP/1.1\r\n" +
            "HOST: " + SsdpGroup + ":" + SsdpPort + "\r\n" +
            "MAN: \"ssdp:discover\"\r\n" +
            "MX: 2\r\n" +
            "ST: " + target + "\r\n" +
            "USER-AGENT: OConnect/1.0 UPnP/1.1\r\n" +
            "\r\n";

        byte[] payload = Encoding.ASCII.GetBytes(message);

        try
        {
            client.Send(payload, payload.Length, MulticastEndPoint);
            LogLine("SSDP 已发送 M-SEARCH：" + target);
        }
        catch (ObjectDisposedException)
        {
            LogLine("SSDP 发送 M-SEARCH 失败：套接字已关闭");
        }
        catch (Exception ex)
        {
            LogLine("SSDP 发送 M-SEARCH 失败：" + ex.Message);
        }
    }

    /// <summary>先停止监听，再释放资源。</summary>
    public void Dispose()
    {
        Stop();
    }

    /// <summary>登记套接字并启动接收循环；notify 区分"1900 组播监听"与"搜索/单播响应"。</summary>
    private void Attach(UdpClient client, CancellationToken token, bool notify)
    {
        lock (_sync)
        {
            if (!_running)
            {
                // 启动过程中被 Stop 打断，丢弃这个套接字。
                try
                {
                    client.Dispose();
                }
                catch (Exception)
                {
                    // 忽略。
                }

                return;
            }

            if (notify)
            {
                _notifyClients.Add(client);
            }
            else
            {
                _searchClient = client;
            }

            _tasks.Add(Task.Run(() => ReceiveLoopAsync(client, token)));
        }
    }

    /// <summary>单个套接字的接收循环，收到报文交给解析器。</summary>
    private async Task ReceiveLoopAsync(UdpClient client, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            UdpReceiveResult result;

            try
            {
                result = await client.ReceiveAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                LogLine("SSDP 接收失败：" + ex.Message);

                try
                {
                    await Task.Delay(200).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 忽略。
                }

                continue;
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                LogLine("SSDP 接收异常：" + ex.Message);
                continue;
            }

            try
            {
                ProcessDatagram(result.Buffer, result.RemoteEndPoint);
            }
            catch (Exception ex)
            {
                LogLine("SSDP 处理报文异常：" + ex.Message);
            }
        }
    }

    /// <summary>解析一个 UDP 报文，去重后在锁外触发事件。</summary>
    private void ProcessDatagram(byte[] data, IPEndPoint remote)
    {
        if (data == null || data.Length == 0)
        {
            return;
        }

        string text;

        try
        {
            text = Encoding.UTF8.GetString(data);
        }
        catch (Exception ex)
        {
            LogLine("SSDP 报文解码失败：" + ex.Message);
            return;
        }

        SsdpObservation? observation = ParseMessage(text, remote);

        if (observation == null)
        {
            return;
        }

        string dedupKey = BuildDedupKey(observation);

        if (dedupKey.Length == 0)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.Now;

        lock (_sync)
        {
            if (_lastReported.TryGetValue(dedupKey, out DateTimeOffset lastSeen) &&
                (now - lastSeen).TotalSeconds < DedupSeconds)
            {
                return;
            }

            _lastReported[dedupKey] = now;
            PruneLastReportedLocked(now);
        }

        RaiseObserved(observation);
    }

    /// <summary>解析 HTTP 风格的报头；不是 HTTP 报文、或既无 LOCATION 又无 USN 的报文返回 null。</summary>
    private static SsdpObservation? ParseMessage(string text, IPEndPoint remote)
    {
        string[] lines = text.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.None);

        if (lines.Length == 0)
        {
            return null;
        }

        // 首行形如 "NOTIFY * HTTP/1.1" 或 "HTTP/1.1 200 OK"。
        string firstLine = lines[0].Trim();

        if (firstLine.Length == 0)
        {
            return null;
        }

        if (firstLine.IndexOf("HTTP/1.", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return null;
        }

        string location = "";
        string server = "";
        string st = "";
        string nt = "";
        string usn = "";
        string userAgent = "";

        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i].Trim();

            if (line.Length == 0)
            {
                continue;
            }

            int colon = line.IndexOf(':');

            if (colon <= 0)
            {
                continue;
            }

            string key = line.Substring(0, colon).Trim();
            string value = line.Substring(colon + 1).Trim();

            // 报头键大小写不敏感。
            switch (key.ToUpperInvariant())
            {
                case "LOCATION":
                    location = value;
                    break;

                case "SERVER":
                    server = value;
                    break;

                case "ST":
                    st = value;
                    break;

                case "NT":
                    nt = value;
                    break;

                case "USN":
                    usn = value;
                    break;

                case "USER-AGENT":
                    userAgent = value;
                    break;

                default:
                    // NTS、CACHE-CONTROL、MX、MAN 等当前用不到，忽略。
                    break;
            }
        }

        // NOTIFY 用 NT 表示目标，M-SEARCH 响应用 ST，这里合并成一个字段。
        if (st.Length == 0)
        {
            st = nt;
        }

        // 没有 LOCATION 也没有 USN 的多半是别人发出的 M-SEARCH，没有观测价值。
        if (location.Length == 0 && usn.Length == 0)
        {
            return null;
        }

        return new SsdpObservation
        {
            Location = location,
            Server = server,
            St = st,
            Usn = usn,
            UserAgent = userAgent,
            SourceAddress = remote.Address.ToString()
        };
    }

    /// <summary>去重键：优先 USN，其次 Location。</summary>
    private static string BuildDedupKey(SsdpObservation observation)
    {
        if (!string.IsNullOrEmpty(observation.Usn))
        {
            return "usn:" + observation.Usn.ToLowerInvariant();
        }

        if (!string.IsNullOrEmpty(observation.Location))
        {
            return "loc:" + observation.Location.ToLowerInvariant();
        }

        return "";
    }

    /// <summary>去重表过大时清掉过期项。</summary>
    private void PruneLastReportedLocked(DateTimeOffset now)
    {
        if (_lastReported.Count <= 256)
        {
            return;
        }

        List<string> expired = new List<string>();

        foreach (KeyValuePair<string, DateTimeOffset> pair in _lastReported)
        {
            if ((now - pair.Value).TotalSeconds >= DedupSeconds)
            {
                expired.Add(pair.Key);
            }
        }

        foreach (string key in expired)
        {
            _lastReported.Remove(key);
        }
    }

    /// <summary>列出候选网卡：状态 Up、支持多播、不是回环、且至少有一个 IPv4 地址。</summary>
    private static List<NetworkInterface> CollectInterfaces()
    {
        List<NetworkInterface> result = new List<NetworkInterface>();

        NetworkInterface[] all;

        try
        {
            all = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (Exception)
        {
            return result;
        }

        foreach (NetworkInterface nic in all)
        {
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                if (!nic.SupportsMulticast)
                {
                    continue;
                }

                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                if (GetIpv4Address(nic) == null)
                {
                    continue;
                }

                result.Add(nic);
            }
            catch (Exception)
            {
                // 个别网卡属性读取异常时跳过。
            }
        }

        return result;
    }

    /// <summary>取网卡的第一个 IPv4 单播地址，用作 JoinMulticastGroup 的本地接口地址。</summary>
    private static IPAddress? GetIpv4Address(NetworkInterface nic)
    {
        try
        {
            foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    return unicast.Address;
                }
            }
        }
        catch (Exception)
        {
            // 忽略：上层会把 null 当作"该网卡不可用"。
        }

        return null;
    }

    /// <summary>创建绑定 1900 的组播监听套接字；失败返回 null 并给出原因。</summary>
    private static UdpClient? TryCreateNotifyClient(IPAddress? localAddress, out string error)
    {
        error = "";
        UdpClient? client = null;

        try
        {
            client = new UdpClient(AddressFamily.InterNetwork);
            client.ExclusiveAddressUse = false;

            // 必须先设 ReuseAddress 再 Bind：同机多网卡（或其它 SSDP 程序）共用 1900 时才不会冲突。
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            client.Client.Bind(new IPEndPoint(IPAddress.Any, SsdpPort));

            if (localAddress != null)
            {
                client.JoinMulticastGroup(MulticastAddress, localAddress);
            }
            else
            {
                client.JoinMulticastGroup(MulticastAddress);
            }

            return client;
        }
        catch (Exception ex)
        {
            error = ex.Message;

            if (client != null)
            {
                try
                {
                    client.Dispose();
                }
                catch (Exception)
                {
                    // 忽略。
                }
            }

            return null;
        }
    }

    /// <summary>创建发送 M-SEARCH 并收单播响应的套接字（绑定临时端口），失败返回 null。</summary>
    private static UdpClient? TryCreateSearchClient(out string error)
    {
        error = "";
        UdpClient? client = null;

        try
        {
            client = new UdpClient(AddressFamily.InterNetwork);
            client.ExclusiveAddressUse = false;
            client.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

            // 组播 TTL=2：只在本地链路/相邻一跳内传播，符合 SSDP 的语义。
            client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);

            return client;
        }
        catch (Exception ex)
        {
            error = ex.Message;

            if (client != null)
            {
                try
                {
                    client.Dispose();
                }
                catch (Exception)
                {
                    // 忽略。
                }
            }

            return null;
        }
    }

    /// <summary>在锁外触发观察事件；订阅者异常只写日志。</summary>
    private void RaiseObserved(SsdpObservation observation)
    {
        EventHandler<SsdpObservation>? handler = Observed;

        if (handler == null)
        {
            return;
        }

        try
        {
            handler(this, observation);
        }
        catch (Exception ex)
        {
            LogLine("SSDP 观察事件处理异常：" + ex.Message);
        }
    }

    /// <summary>在锁外触发日志事件。</summary>
    private void LogLine(string message)
    {
        EventHandler<string>? handler = Log;

        if (handler == null)
        {
            return;
        }

        try
        {
            handler(this, message);
        }
        catch (Exception)
        {
            // 日志订阅者出错时不能再抛，避免污染接收循环。
        }
    }
}
