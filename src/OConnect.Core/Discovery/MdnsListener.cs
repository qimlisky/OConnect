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
/// 一条 mDNS 观测结果（服务实例聚合后的快照）。
/// </summary>
public sealed class MdnsObservation
{
    /// <summary>服务类型，例如 <c>_airplay._tcp.local</c>。</summary>
    public string ServiceType { get; init; } = "";

    /// <summary>实例名（DNS-SD 的完整实例名，例如 <c>客厅电视._airplay._tcp.local</c>）。</summary>
    public string InstanceName { get; init; } = "";

    /// <summary>SRV 记录指向的主机名，例如 <c>LivingRoom.local</c>；缺失时为空串。</summary>
    public string HostName { get; init; } = "";

    /// <summary>与主机名对应的 IPv4/IPv6 地址；解析不到时为空串（但观测仍会上报）。</summary>
    public string Address { get; init; } = "";

    /// <summary>SRV 记录中的端口；缺失时为 0。</summary>
    public int Port { get; init; }

    /// <summary>TXT 记录解析出的键值对快照；缺失时为空字典。</summary>
    public IReadOnlyDictionary<string, string> Txt { get; init; } = new Dictionary<string, string>();

    /// <summary>实例的原始记录名（保留大小写与结尾点），便于排查问题。</summary>
    public string RawName { get; init; } = "";

    /// <summary>观测时间。</summary>
    public DateTimeOffset SeenAt { get; init; } = DateTimeOffset.Now;
}

/// <summary>
/// 极简 mDNS（DNS-SD）被动监听器：只依赖 BCL，不发送任何查询，也不发布服务。
/// 收到的 PTR / SRV / TXT / A / AAAA 记录会在内部按名字聚合，
/// 一旦某个实例能拼出快照，就通过 <see cref="Observed"/> 事件抛给调用方。
/// </summary>
public sealed class MdnsListener : IDisposable
{
    private const string MdnsGroup = "224.0.0.251";
    private const int MdnsPort = 5353;

    // DNS 报文解析相关的边界值：压缩指针最多跳 32 次，名字总长不超过 255 字节，防止畸形报文导致死循环。
    private const int MaxNameJumps = 32;
    private const int MaxNameLength = 255;

    // 同一个实例 + 地址在 30 秒内不重复上报。
    private const int DedupSeconds = 30;

    // 记录字典的粗略上限，超过就直接清空，避免长期运行后内存无限增长。
    private const int MaxDictionaryEntries = 4096;

    // DNS 记录类型。
    private const int TypeA = 1;
    private const int TypePtr = 12;
    private const int TypeTxt = 16;
    private const int TypeAaaa = 28;
    private const int TypeSrv = 33;

    private static readonly IPAddress MulticastAddress = IPAddress.Parse(MdnsGroup);

    private readonly object _sync = new object();
    private readonly List<UdpClient> _clients = new List<UdpClient>();
    private readonly List<Task> _loops = new List<Task>();

    // 四个按"小写名字"索引的记录表；SRV / TXT 的键是实例名，A / AAAA 的键是主机名。
    private readonly Dictionary<string, PtrRecord> _ptr = new Dictionary<string, PtrRecord>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SrvRecord> _srv = new Dictionary<string, SrvRecord>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TxtRecord> _txt = new Dictionary<string, TxtRecord>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AddressRecord> _address = new Dictionary<string, AddressRecord>(StringComparer.OrdinalIgnoreCase);

    // 小写名字 -> 原始大小写名字，用来还原 InstanceName / RawName。
    private readonly Dictionary<string, string> _rawNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    // 去重表：key = 实例名 + "|" + 地址。
    private readonly Dictionary<string, DateTimeOffset> _lastReported = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private bool _running;

    /// <summary>每当一个实例能被聚合出来时触发；在锁外触发，回调里可以安全调用 Stop。</summary>
    public event EventHandler<MdnsObservation>? Observed;

    /// <summary>运行日志（中文），用于把启动失败、解析异常等情况告知调用方。</summary>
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

    /// <summary>
    /// 开始监听；幂等，重复调用不会创建第二套套接字。
    /// 每块可用的 IPv4 网卡各建一个套接字，任一网卡失败只写日志并继续。
    /// </summary>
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
            _ptr.Clear();
            _srv.Clear();
            _txt.Clear();
            _address.Clear();
            _rawNames.Clear();
            _lastReported.Clear();
            _clients.Clear();
            _loops.Clear();

            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            token = _cts.Token;
        }

        int interfaceCount = 0;

        foreach (NetworkInterface nic in CollectInterfaces())
        {
            IPAddress? localAddress = GetIpv4Address(nic);
            UdpClient? client = TryCreateClient(localAddress, out string error);

            if (client == null)
            {
                LogLine($"mDNS：网卡 {nic.Name} 启动失败（{error}），已跳过");
                continue;
            }

            AttachClient(client, token);
            interfaceCount++;
        }

        // 兜底：过滤条件太严（例如全是虚拟网卡）时，仍然尝试用系统默认接口加入组播组。
        if (interfaceCount == 0)
        {
            UdpClient? fallback = TryCreateClient(null, out string fallbackError);

            if (fallback == null)
            {
                LogLine("mDNS 启动失败：没有可用的 IPv4 多播网卡（" + fallbackError + "）");
            }
            else
            {
                AttachClient(fallback, token);
                interfaceCount = 1;
            }
        }

        if (interfaceCount == 0)
        {
            // 一个套接字都没建起来就不要假装自己在运行。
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
                // 清理阶段的异常无需上报。
            }

            cts?.Dispose();
            return;
        }

        LogLine($"mDNS 已启动，网卡 {interfaceCount} 个");
    }

    /// <summary>停止监听；可重复调用。</summary>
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

            clients.AddRange(_clients);
            _clients.Clear();
            _lastReported.Clear();

            // 接收循环随取消令牌自行退出，这里不阻塞等待，避免在 UI 线程上卡住。
            _loops.Clear();
        }

        try
        {
            cts?.Cancel();
        }
        catch (Exception ex)
        {
            LogLine("mDNS 取消监听异常：" + ex.Message);
        }

        foreach (UdpClient client in clients)
        {
            try
            {
                client.Dispose();
            }
            catch (Exception)
            {
                // 关闭套接字时的异常没有处理价值。
            }
        }

        cts?.Dispose();

        if (wasRunning)
        {
            LogLine("mDNS 已停止");
        }
    }

    /// <summary>先停止监听，再释放资源。</summary>
    public void Dispose()
    {
        Stop();
    }

    /// <summary>把新建的套接字登记到列表并启动接收循环（循环异常全部在内部吞掉）。</summary>
    private void AttachClient(UdpClient client, CancellationToken token)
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

            _clients.Add(client);
            _loops.Add(Task.Run(() => ReceiveLoopAsync(client, token)));
        }
    }

    /// <summary>单个套接字的接收循环。</summary>
    private async Task ReceiveLoopAsync(UdpClient client, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            UdpReceiveResult result;

            try
            {
                // .NET 6+ 的带取消令牌重载，Stop() 之后会立刻抛 OperationCanceledException。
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

                LogLine("mDNS 接收失败：" + ex.Message);

                try
                {
                    // 稍等一下再继续，避免对端持续报错时空转。
                    await Task.Delay(200).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 忽略延时被取消的情况。
                }

                continue;
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                LogLine("mDNS 接收异常：" + ex.Message);
                continue;
            }

            try
            {
                ProcessPacket(result.Buffer, result.RemoteEndPoint);
            }
            catch (Exception ex)
            {
                // 解析或聚合阶段的任何异常都不能打断接收循环。
                LogLine("mDNS 处理报文异常：" + ex.Message);
            }
        }
    }

    /// <summary>解析一个 UDP 报文：先登记记录，再做实例聚合，最后在锁外触发事件。</summary>
    private void ProcessPacket(byte[] data, IPEndPoint remote)
    {
        List<DnsRecord> records;

        try
        {
            records = ParseMessage(data);
        }
        catch (Exception ex)
        {
            LogLine($"mDNS 报文解析失败（来自 {remote}）：{ex.Message}");
            return;
        }

        if (records.Count == 0)
        {
            return;
        }

        List<MdnsObservation> observations;

        lock (_sync)
        {
            foreach (DnsRecord record in records)
            {
                StoreLocked(record);
            }

            observations = BuildObservationsLocked(records, DateTimeOffset.Now);
        }

        foreach (MdnsObservation observation in observations)
        {
            RaiseObserved(observation);
        }
    }

    /// <summary>把一条记录写进对应的字典（调用方必须已持有锁）。</summary>
    private void StoreLocked(DnsRecord record)
    {
        string nameKey = Normalize(record.Name);

        if (nameKey.Length > 0 && record.Name.Length > 0)
        {
            _rawNames[nameKey] = record.Name;
        }

        switch (record.Type)
        {
            case TypePtr:
                if (nameKey.Length == 0 || record.Target.Length == 0)
                {
                    return;
                }

                _ptr[nameKey] = new PtrRecord { Name = record.Name, Target = record.Target };

                // PTR 的目标才是实例名，单独记一份原始大小写。
                string targetKey = Normalize(record.Target);
                if (targetKey.Length > 0)
                {
                    _rawNames[targetKey] = record.Target;
                }

                if (_ptr.Count > MaxDictionaryEntries)
                {
                    _ptr.Clear();
                }

                break;

            case TypeSrv:
                if (nameKey.Length == 0)
                {
                    return;
                }

                _srv[nameKey] = new SrvRecord { Name = record.Name, Target = record.Target, Port = record.Port };

                if (_srv.Count > MaxDictionaryEntries)
                {
                    _srv.Clear();
                }

                break;

            case TypeTxt:
                if (nameKey.Length == 0)
                {
                    return;
                }

                _txt[nameKey] = new TxtRecord { Values = record.Txt };

                if (_txt.Count > MaxDictionaryEntries)
                {
                    _txt.Clear();
                }

                break;

            case TypeA:
            case TypeAaaa:
                if (nameKey.Length == 0 || record.Address.Length == 0)
                {
                    return;
                }

                if (record.Type == TypeAaaa && _address.ContainsKey(nameKey))
                {
                    // 优先保留 IPv4：手机在同一主机名上通常同时播 A 和 AAAA，IPv4 更实用。
                    return;
                }

                _address[nameKey] = new AddressRecord { Address = record.Address };

                if (_address.Count > MaxDictionaryEntries)
                {
                    _address.Clear();
                }

                break;

            default:
                break;
        }
    }

    /// <summary>
    /// 从本批记录里挑出"实例名"候选，逐个尝试聚合；地址缺失时也照常上报（Address 为空）。
    /// 不按服务类型过滤，只要求服务类型以 '_' 开头以减少噪声。
    /// </summary>
    private List<MdnsObservation> BuildObservationsLocked(List<DnsRecord> batch, DateTimeOffset now)
    {
        const int MaxCandidatesPerPacket = 256;

        List<MdnsObservation> result = new List<MdnsObservation>();
        Dictionary<string, string> candidates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (DnsRecord record in batch)
        {
            if (candidates.Count >= MaxCandidatesPerPacket)
            {
                break;
            }

            if (record.Type == TypePtr)
            {
                // PTR：记录名就是服务类型，目标是实例名。
                string serviceType = TrimTrailingDot(record.Name);
                string instanceKey = Normalize(record.Target);

                if (instanceKey.Length == 0 || !LooksLikeServiceType(serviceType))
                {
                    continue;
                }

                if (!candidates.ContainsKey(instanceKey))
                {
                    candidates[instanceKey] = serviceType;
                }
            }
            else
            {
                // SRV / TXT / A 等：记录名可能是实例名，也可能是主机名，由后缀判断。
                string instanceKey = Normalize(record.Name);

                if (instanceKey.Length == 0 || candidates.ContainsKey(instanceKey))
                {
                    continue;
                }

                string serviceType;

                if (!TryResolveServiceTypeLocked(instanceKey, out serviceType))
                {
                    serviceType = ExtractServiceType(record.Name);
                }

                if (!LooksLikeServiceType(serviceType))
                {
                    continue;
                }

                candidates[instanceKey] = serviceType;
            }
        }

        foreach (KeyValuePair<string, string> pair in candidates)
        {
            MdnsObservation? observation = BuildObservationLocked(pair.Value, pair.Key, now);

            if (observation != null)
            {
                result.Add(observation);
            }
        }

        return result;
    }

    /// <summary>用现有的 SRV / TXT / 地址表拼一条快照；30 秒内重复的直接返回 null。</summary>
    private MdnsObservation? BuildObservationLocked(string serviceType, string instanceKey, DateTimeOffset now)
    {
        string rawName;

        if (!_rawNames.TryGetValue(instanceKey, out string? foundRaw) || string.IsNullOrEmpty(foundRaw))
        {
            rawName = instanceKey;
        }
        else
        {
            rawName = foundRaw;
        }

        string hostName = "";
        int port = 0;

        if (_srv.TryGetValue(instanceKey, out SrvRecord? srv))
        {
            hostName = TrimTrailingDot(srv.Target);
            port = srv.Port;
        }

        string address = "";

        if (hostName.Length > 0 && _address.TryGetValue(Normalize(hostName), out AddressRecord? addressRecord))
        {
            address = addressRecord.Address;
        }

        Dictionary<string, string> txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (_txt.TryGetValue(instanceKey, out TxtRecord? txtRecord))
        {
            foreach (KeyValuePair<string, string> pair in txtRecord.Values)
            {
                txt[pair.Key] = pair.Value;
            }
        }

        // 实例名 + 地址作为一个整体去重：地址从无到有时算一条新观测。
        string dedupKey = instanceKey + "|" + address;

        if (_lastReported.TryGetValue(dedupKey, out DateTimeOffset lastSeen) &&
            (now - lastSeen).TotalSeconds < DedupSeconds)
        {
            return null;
        }

        _lastReported[dedupKey] = now;
        PruneLastReportedLocked(now);

        return new MdnsObservation
        {
            ServiceType = serviceType,
            InstanceName = TrimTrailingDot(rawName),
            HostName = hostName,
            Address = address,
            Port = port,
            Txt = txt,
            RawName = rawName,
            SeenAt = now
        };
    }

    /// <summary>从已缓存的 PTR 记录里反查实例所属的服务类型。</summary>
    private bool TryResolveServiceTypeLocked(string instanceKey, out string serviceType)
    {
        serviceType = "";

        foreach (KeyValuePair<string, PtrRecord> pair in _ptr)
        {
            if (string.Equals(Normalize(pair.Value.Target), instanceKey, StringComparison.OrdinalIgnoreCase))
            {
                serviceType = TrimTrailingDot(pair.Value.Name);
                return serviceType.Length > 0;
            }
        }

        return false;
    }

    /// <summary>去重表过大时清掉过期项。</summary>
    private void PruneLastReportedLocked(DateTimeOffset now)
    {
        if (_lastReported.Count <= 512)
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
                // 个别网卡的属性读取可能抛异常（例如驱动异常），跳过即可。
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

    /// <summary>创建并配置一个 mDNS 监听套接字；失败返回 null 并给出原因。</summary>
    private static UdpClient? TryCreateClient(IPAddress? localAddress, out string error)
    {
        error = "";
        UdpClient? client = null;

        try
        {
            client = new UdpClient(AddressFamily.InterNetwork);
            client.ExclusiveAddressUse = false;
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

            // 必须先设 ReuseAddress 再 Bind，否则同机多网卡监听 5353 会冲突。
            client.Client.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));

            if (localAddress != null)
            {
                client.JoinMulticastGroup(MulticastAddress, localAddress);
            }
            else
            {
                client.JoinMulticastGroup(MulticastAddress);
            }

            client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);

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
                    // 忽略清理异常。
                }
            }

            return null;
        }
    }

    /// <summary>解析 DNS 报文，返回所有受支持的记录（PTR / SRV / TXT / A / AAAA）。</summary>
    private static List<DnsRecord> ParseMessage(byte[] data)
    {
        List<DnsRecord> records = new List<DnsRecord>();

        if (data == null || data.Length < 12)
        {
            return records;
        }

        // 12 字节头部：ID(2) + FLAGS(2) + QDCOUNT(2) + ANCOUNT(2) + NSCOUNT(2) + ARCOUNT(2)。
        int questionCount = ReadUInt16(data, 4);
        int answerCount = ReadUInt16(data, 6);
        int authorityCount = ReadUInt16(data, 8);
        int additionalCount = ReadUInt16(data, 10);

        int offset = 12;

        for (int i = 0; i < questionCount; i++)
        {
            ReadName(data, offset, out int next);
            offset = next;

            if (offset + 4 > data.Length)
            {
                return records;
            }

            offset += 4; // QTYPE + QCLASS
        }

        int recordCount = answerCount + authorityCount + additionalCount;

        for (int i = 0; i < recordCount; i++)
        {
            if (offset < 0 || offset >= data.Length)
            {
                break;
            }

            string recordName = ReadName(data, offset, out int next);
            offset = next;

            if (offset + 10 > data.Length)
            {
                break;
            }

            int recordType = ReadUInt16(data, offset);
            offset += 2;

            offset += 2; // CLASS：含 mDNS 的 cache-flush 位，这里不需要。

            ReadUInt32(data, offset); // TTL：按要求只读出、不使用。
            offset += 4;

            int dataLength = ReadUInt16(data, offset);
            offset += 2;

            if (dataLength < 0 || offset + dataLength > data.Length)
            {
                break;
            }

            int dataEnd = offset + dataLength;
            DnsRecord record = new DnsRecord { Name = recordName, Type = recordType };

            switch (recordType)
            {
                case TypePtr:
                    record.Target = ReadName(data, offset, out int ptrNext);
                    break;

                case TypeSrv:
                    // SRV: priority(2) + weight(2) + port(2) + target(name)。
                    if (dataLength >= 7)
                    {
                        record.Port = ReadUInt16(data, offset + 4);
                        record.Target = ReadName(data, offset + 6, out int srvNext);
                    }

                    break;

                case TypeTxt:
                    ParseTxt(data, offset, dataEnd, record.Txt);
                    break;

                case TypeA:
                    if (dataLength == 4)
                    {
                        record.Address = new IPAddress(new byte[]
                        {
                            data[offset], data[offset + 1], data[offset + 2], data[offset + 3]
                        }).ToString();
                    }

                    break;

                case TypeAaaa:
                    if (dataLength == 16)
                    {
                        byte[] addressBytes = new byte[16];
                        Buffer.BlockCopy(data, offset, addressBytes, 0, 16);
                        record.Address = new IPAddress(addressBytes).ToString();
                    }

                    break;

                default:
                    // NSEC / OPT 等类型直接跳过。
                    break;
            }

            if (recordType == TypePtr || recordType == TypeSrv || recordType == TypeTxt ||
                recordType == TypeA || recordType == TypeAaaa)
            {
                records.Add(record);
            }

            offset = dataEnd;
        }

        return records;
    }

    /// <summary>解析 TXT 的若干 length-prefixed 字符串，拆成 key=value（无等号时 value 为空）。</summary>
    private static void ParseTxt(byte[] data, int start, int end, Dictionary<string, string> target)
    {
        int pos = start;

        while (pos < end)
        {
            int length = data[pos];
            pos++;

            if (length == 0)
            {
                // 空字符串，RFC 6763 允许，直接跳过。
                continue;
            }

            if (pos + length > end)
            {
                break;
            }

            string entry = Encoding.UTF8.GetString(data, pos, length);
            pos += length;

            int equals = entry.IndexOf('=');

            if (equals > 0)
            {
                string key = entry.Substring(0, equals);
                string value = entry.Substring(equals + 1);
                target[key] = value;
            }
            else if (equals < 0 && entry.Length > 0)
            {
                target[entry] = "";
            }
        }
    }

    /// <summary>
    /// 读取 DNS 名字，支持 0xC0 压缩指针；跳转次数与名字长度都受限制，防止畸形报文死循环。
    /// </summary>
    private static string ReadName(byte[] data, int offset, out int nextOffset)
    {
        StringBuilder builder = new StringBuilder(64);

        int pos = offset;
        int jumps = 0;
        bool jumped = false;
        nextOffset = offset;

        while (true)
        {
            if (pos < 0 || pos >= data.Length)
            {
                throw new FormatException("DNS 名字越界");
            }

            int length = data[pos];

            if (length == 0)
            {
                pos++;

                if (!jumped)
                {
                    nextOffset = pos;
                }

                break;
            }

            if ((length & 0xC0) == 0xC0)
            {
                if (pos + 1 >= data.Length)
                {
                    throw new FormatException("DNS 压缩指针越界");
                }

                int pointer = ((length & 0x3F) << 8) | data[pos + 1];

                if (!jumped)
                {
                    nextOffset = pos + 2;
                }

                jumped = true;
                jumps++;

                if (jumps > MaxNameJumps)
                {
                    throw new FormatException("DNS 压缩指针跳转过多");
                }

                if (pointer < 0 || pointer >= data.Length)
                {
                    throw new FormatException("DNS 压缩指针偏移非法");
                }

                pos = pointer;
                continue;
            }

            if ((length & 0xC0) != 0)
            {
                throw new FormatException("不支持的 DNS 标签类型");
            }

            pos++;

            if (pos + length > data.Length)
            {
                throw new FormatException("DNS 标签越界");
            }

            if (builder.Length > 0)
            {
                builder.Append('.');
            }

            builder.Append(Encoding.UTF8.GetString(data, pos, length));
            pos += length;

            if (builder.Length > MaxNameLength)
            {
                throw new FormatException("DNS 名字过长");
            }
        }

        return builder.ToString();
    }

    /// <summary>大端读取 16 位无符号整数。</summary>
    private static int ReadUInt16(byte[] data, int offset)
    {
        return (data[offset] << 8) | data[offset + 1];
    }

    /// <summary>大端读取 32 位无符号整数。</summary>
    private static uint ReadUInt32(byte[] data, int offset)
    {
        return ((uint)data[offset] << 24) |
               ((uint)data[offset + 1] << 16) |
               ((uint)data[offset + 2] << 8) |
               data[offset + 3];
    }

    /// <summary>统一的小写键：去掉结尾点并转小写。</summary>
    private static string Normalize(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "";
        }

        return TrimTrailingDot(name).ToLowerInvariant();
    }

    /// <summary>去掉 DNS 名字结尾的点。</summary>
    private static string TrimTrailingDot(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "";
        }

        string value = name.Trim();

        while (value.Length > 1 && value.EndsWith(".", StringComparison.Ordinal))
        {
            value = value.Substring(0, value.Length - 1);
        }

        return value;
    }

    /// <summary>服务类型是否值得上报：以 '_' 开头，且不是 DNS-SD 的服务类型枚举。</summary>
    private static bool LooksLikeServiceType(string serviceType)
    {
        if (string.IsNullOrEmpty(serviceType))
        {
            return false;
        }

        if (!serviceType.StartsWith("_", StringComparison.Ordinal))
        {
            return false;
        }

        // _services._dns-sd._udp.local 只是"服务类型枚举"，对发现具体设备没有帮助。
        if (serviceType.StartsWith("_services._dns-sd._udp", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>从实例名里截出服务类型，例如 "A._airplay._tcp.local" -> "_airplay._tcp.local"。</summary>
    private static string ExtractServiceType(string name)
    {
        string trimmed = TrimTrailingDot(name);
        int dot = trimmed.IndexOf('.');

        if (dot <= 0 || dot + 1 >= trimmed.Length)
        {
            return "";
        }

        return trimmed.Substring(dot + 1);
    }

    /// <summary>在锁外触发观察事件；订阅者抛出异常只记录日志。</summary>
    private void RaiseObserved(MdnsObservation observation)
    {
        EventHandler<MdnsObservation>? handler = Observed;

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
            LogLine("mDNS 观察事件处理异常：" + ex.Message);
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
            // 日志订阅者自身出错时不能再抛，否则会污染接收循环。
        }
    }

    /// <summary>解析出来的一条原始记录。</summary>
    private sealed class DnsRecord
    {
        public string Name = "";
        public int Type;
        public string Target = "";
        public int Port;
        public string Address = "";
        public Dictionary<string, string> Txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>缓存的 PTR 记录：记录名是服务类型，目标里是实例名。</summary>
    private sealed class PtrRecord
    {
        public string Name = "";
        public string Target = "";
    }

    /// <summary>缓存的 SRV 记录：目标主机名与端口。</summary>
    private sealed class SrvRecord
    {
        public string Name = "";
        public string Target = "";
        public int Port;
    }

    /// <summary>缓存的 TXT 记录。</summary>
    private sealed class TxtRecord
    {
        public Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>缓存的地址记录。</summary>
    private sealed class AddressRecord
    {
        public string Address = "";
    }
}
