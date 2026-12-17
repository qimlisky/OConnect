// ─── OConnect/ OConnect.Core / 跨网段主动发现 ──────────────────────
//
// 【为什么需要这个类】
//   官方的「自动连接」不是靠局域网组播，而是**云端下发对端 IP**：
//     PC  -> POST register_local_net_info {"extraInfoData":{...,"ipv4":"10.1.1.10"}}
//     云  -> NetRegisterPacket { extra_info_data:{ ipv4:"192.168.1.10", ad:"A1B2C3" } }
//     PC  -> probe_senseless → DiscProbe: Probe 192.168.1.10:10150, response(183)
//     PC  -> request_connect_smart remote_address: 192.168.1.10:10152
//   （原文见 devicespace 的 core-daemon.log，2026-10-30 21:31:37，报告 §16）
//
//   我们不接 NDSF 云（要逆信封加密 + 双证书），改为**自己把 IP 找出来**：
//   PC 和手机常常不在同一网段（NAT / VMware / 双频段），组播 239.255.255.250 直接不通，
//   但**单播出站**是通的 —— 实测 TCP 10150 一连上去，手机立刻回 ANNOUNCE（183 字节）。
//
// 【候选网段从哪来】（三级，全自动，无需人工填）
//   1. 本机所有网卡的 /24                                   —— 同网段场景
//   2. traceroute 前 3 跳里的私有 IP 的 /24                  —— 跨 NAT 时拿到上游物理网段
//      实测：1 → 10.1.1.2（宿主机）2 → 192.168.1.1（物理路由器）⇒ 补出 192.168.1.0/24
//   3. config/peer_hosts.txt 里上次连成功的 IP               —— 零空窗
//
// 【扫描成本】
//   762 个 IP / 128 并发 / 320ms 超时 ≈ 4~5 秒；命中通常 1~3 台。
//   命中后再由 ScpDiscovery.ProbePeerAsync 发 QUERY 拿 ANNOUNCE，
//   靠 `AD`（同账号摘要）与 `DT`（8=Android）把手机挑出来，Windows 机自动排除。
// ──────────────────────────────────────────────────────────────────────────────

using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using OConnect.Core.Infrastructure;

namespace OConnect.Core.Discovery;

/// <summary>把「候选网段」扫一遍，找出开放 TCP 10150 的对端地址。</summary>
public sealed class LanSweep
{
    /// <summary>从 tracert 输出里抠 IPv4（前三段，第四段任意）。中文乱码不影响 IP 文本。</summary>
    private static readonly Regex Ipv4Pattern = new(
        @"\b(\d{1,3}\.\d{1,3}\.\d{1,3})\.\d{1,3}\b",
        RegexOptions.Compiled);

    private readonly Action<string>? _log;

    public LanSweep(Action<string>? log = null) => _log = log;

    /// <summary>上次连成功过的对端地址（每行一个）。</summary>
    public static string FilePath => Path.Combine(AppPaths.ConfigDirectory, "peer_hosts.txt");

    /// <summary>探测端口，与 SDP 的发现端口一致（TCP 10150 是对端的兜底发现通道）。</summary>
    public int Port { get; set; } = ScpDiscovery.DiscoveryPort;

    /// <summary>单个地址的 connect 超时（毫秒）。太大整轮会拖长，太小会漏掉慢设备。</summary>
    public int ConnectTimeoutMs { get; set; } = 320;

    /// <summary>并发度。</summary>
    public int Concurrency { get; set; } = 128;

    /// <summary>读上次连成功过的地址（最多 32 条，新的在前）。</summary>
    public IReadOnlyList<string> LoadKnownHosts()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return Array.Empty<string>();
            }

            var list = new List<string>();
            foreach (var line in File.ReadAllLines(FilePath))
            {
                var text = line.Trim();
                if (text.Length == 0 || text.StartsWith('#'))
                {
                    continue;
                }

                if (IPAddress.TryParse(text, out _) && !list.Contains(text))
                {
                    list.Add(text);
                }
            }

            return list;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"读取已知地址失败：{ex.GetType().Name}");
            return Array.Empty<string>();
        }
    }

    /// <summary>记下一个连成功过的地址（去重、最多 32 条、新的在前）。</summary>
    public void RememberHost(string address)
    {
        if (!IPAddress.TryParse(address, out var parsed))
        {
            return;
        }

        var normalized = parsed.ToString();
        var list = LoadKnownHosts().ToList();
        if (list.Count > 0 && string.Equals(list[0], normalized, StringComparison.Ordinal))
        {
            return; // 已经是最新，不重复写盘
        }

        list.RemoveAll(x => string.Equals(x, normalized, StringComparison.Ordinal));
        list.Insert(0, normalized);
        if (list.Count > 32)
        {
            list.RemoveRange(32, list.Count - 32);
        }

        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDirectory);
            File.WriteAllLines(FilePath, list);
            _log?.Invoke($"记住对端地址 {normalized}（共 {list.Count} 条）");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"写入已知地址失败：{ex.GetType().Name}");
        }
    }

    /// <summary>本机所有网卡的 /24（排除回环与未启用网卡）。</summary>
    public static IReadOnlyList<string> CollectLocalCidrs()
    {
        var list = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up
                    || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork
                        || IPAddress.IsLoopback(ua.Address))
                    {
                        continue;
                    }

                    // /30 及以上的是点对点隧道（例如 SD-WAN 的 vgate0 是 /32），扫整段没有意义
                    if (ua.PrefixLength >= 30)
                    {
                        continue;
                    }

                    var b = ua.Address.GetAddressBytes();
                    var cidr = $"{b[0]}.{b[1]}.{b[2]}.0/24";
                    if (!list.Contains(cidr))
                    {
                        list.Add(cidr);
                    }
                }
            }
        }
        catch (Exception)
        {
            // 网卡枚举失败就返回已有的
        }

        return list;
    }

    /// <summary>
    /// 用 tracert 推断上游网段（跨 NAT 时唯一能自动拿到「手机所在网段」的办法）。
    /// 失败（禁 ICMP / 无外网）返回空，调用方自然降级。
    /// </summary>
    public static async Task<IReadOnlyList<string>> CollectRouteCidrsAsync(
        string probeTarget = "223.5.5.5",
        int maxHops = 3,
        int timeoutMs = 8000)
    {
        var list = new List<string>();
        try
        {
            var psi = new ProcessStartInfo("tracert", $"-d -h {maxHops} -w 700 {probeTarget}")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return list;
            }

            using var buffer = new MemoryStream();
            var copy = proc.StandardOutput.BaseStream.CopyToAsync(buffer);
            await Task.WhenAny(copy, Task.Delay(timeoutMs)).ConfigureAwait(false);

            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(true);
                }
            }
            catch
            {
                // 进程已经退出
            }

            // 用 ASCII 解码：中文会变 '?'，但 IP 是纯 ASCII，正则照样能命中
            var text = Encoding.ASCII.GetString(buffer.ToArray());
            foreach (Match m in Ipv4Pattern.Matches(text))
            {
                var head = m.Groups[1].Value;
                if (!IPAddress.TryParse(head + ".1", out var ip) || ip is null || !IsPrivate(ip))
                {
                    continue;
                }

                var cidr = head + ".0/24";
                if (!list.Contains(cidr))
                {
                    list.Add(cidr);
                }
            }
        }
        catch (Exception)
        {
            // tracert 不可用：降级
        }

        return list;
    }

    /// <summary>并发扫一遍候选网段，返回开放 <see cref="Port"/> 的地址。</summary>
    public async Task<IReadOnlyList<IPAddress>> ScanAsync(IEnumerable<string> cidrs, CancellationToken ct)
    {
        var targets = new List<IPAddress>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var cidr in cidrs)
        {
            if (!TryExpand(cidr, out var hosts))
            {
                continue;
            }

            foreach (var host in hosts)
            {
                if (seen.Add(host.ToString()))
                {
                    targets.Add(host);
                }
            }
        }

        // 本机地址不用扫（会连到自己）
        var local = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cidr in CollectLocalCidrs())
        {
            if (IPAddress.TryParse(cidr.Split('/')[0], out var baseIp))
            {
                local.Add(baseIp.ToString());
            }
        }

        foreach (var address in LocalAddresses())
        {
            local.Add(address.ToString());
        }

        targets.RemoveAll(t => local.Contains(t.ToString()));
        if (targets.Count == 0)
        {
            return Array.Empty<IPAddress>();
        }

        var hits = new List<IPAddress>();
        var gate = new object();

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Concurrency,
            CancellationToken = ct,
        };

        try
        {
            await Parallel.ForEachAsync(targets, options, async (ip, token) =>
            {
                if (await IsOpenAsync(ip, token).ConfigureAwait(false))
                {
                    lock (gate)
                    {
                        hits.Add(ip);
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 停止过程中被取消，返回已找到的
        }

        hits.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
        return hits;
    }

    private async Task<bool> IsOpenAsync(IPAddress ip, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeoutMs);
        try
        {
            await client.ConnectAsync(ip, Port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>展开成主机地址。只接受 /24 及更小的前缀，避免误配 /8 把整轮拖爆。</summary>
    private static bool TryExpand(string cidr, out List<IPAddress> hosts)
    {
        hosts = new List<IPAddress>();
        if (string.IsNullOrWhiteSpace(cidr))
        {
            return false;
        }

        var slash = cidr.IndexOf('/');
        if (slash <= 0)
        {
            return false;
        }

        if (!IPAddress.TryParse(cidr[..slash], out var baseIp)
            || baseIp.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        if (!int.TryParse(cidr[(slash + 1)..], out var prefix) || prefix < 24)
        {
            return false;
        }

        var b = baseIp.GetAddressBytes();
        for (var i = 1; i <= 254; i++)
        {
            hosts.Add(new IPAddress(new[] { b[0], b[1], b[2], (byte)i }));
        }

        return true;
    }

    private static IEnumerable<IPAddress> LocalAddresses()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up
                    || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        list.Add(ua.Address);
                    }
                }
            }
        }
        catch (Exception)
        {
            // 忽略
        }

        return list;
    }

    private static bool IsPrivate(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] == 10
               || (b[0] == 192 && b[1] == 168)
               || (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
    }
}
