// ─── OConnect/ OConnect.Core / 本机地址与端口占用守卫 ──────────────
//
// 为什么需要它（2026-11-04 真机踩坑，现象是「怎么连不上了」）：
//   1. 发现层收 SENSELESS-ACK 就直接拨号，**没看 DeviceType**。本机另一张网卡
//      （10.1.1.10 = PC-01 自己）上的官方守护进程也会回 ACK，
//      于是我们每 20s 拨一次「自己」，握手到 SyncSecure 后卡住 12s 超时，
//      再把失败记到手机的退避上 —— UI 上「已连接 PC-01 / 已断开」来回跳，
//      手机反而连不上。
//   2. 官方 O+ Connect 桌面端的 devicespace.exe / pantaChannelService.exe 会占住
//      10152 与 46999。我们的监听带了 SO_REUSEADDR，能绑成功但连接会被系统分给两家 ⇒
//      手机连 DataBus(46999) 被官方接走，我们一条都收不到，手机等不到 DataBus
//      就在 10s 后发 f1=65535 断开主通道，每 20s 重来一次。
//      这种「半共享」状态自己不会报错，必须显式告诉用户「官方客户端正在跑」。
// ──────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace OConnect.Core.Infrastructure;

/// <summary>占用某个端口的进程（给「设置 → 连接端口」面板用）。</summary>
public sealed record PortOccupant(int Port, int Pid, string Name, string? Path)
{
    /// <summary>形如 <c>devicespace.exe（PID 2392）</c>。</summary>
    public string Title => $"{Name}（PID {Pid}）";

    public string Detail => string.IsNullOrEmpty(Path) ? Title : $"{Title} · {Path}";

    public string PortText => Port.ToString();
}

/// <summary>本机 IPv4 地址表与「官方客户端是否在跑」的探测。</summary>
public static class LocalNetGuard
{
    /// <summary>本机全部 IPv4（含 127.0.0.1 / 0.0.0.0）。只算一次，网卡变化不影响连接判定。</summary>
    private static readonly Lazy<HashSet<string>> LocalV4 = new(CollectLocalV4, isThreadSafe: true);

    /// <summary>会抢占 10152 / 46999 / 7236 的官方进程名（`Program Files\Oppo Connect\daemon\` 下那堆）。</summary>
    private static readonly string[] OfficialProcessNames =
    {
        "devicespace",
        "pantaChannelService",
        "oplus_remote_service",
    };

    private static HashSet<string> CollectLocalV4()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "0.0.0.0",       // 通配地址：拨它等于拨本机
            "127.0.0.1",
        };

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        set.Add(unicast.Address.ToString());
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // 网卡枚举失败不是致命问题：至少还有 127.0.0.1 兜底。
        }

        return set;
    }

    /// <summary>
    /// 这个地址是不是**本机自己**（含 <c>::ffff:a.b.c.d</c> 形式）。
    ///
    /// <para>发现层靠它拦掉「拨自己」：局域网里每台跑着官方/本重写版的 PC 都会 ANNOUNCE 并回
    /// SENSELESS-ACK，不拦就会把自己的第二张网卡当成一台手机去拨。</para>
    /// </summary>
    public static bool IsLocalAddress(string? address)
    {
        var ip = PeerAddress.Normalize(address);
        if (ip.Length == 0)
        {
            return false;
        }

        return LocalV4.Value.Contains(ip);
    }

    /// <summary>
    /// 列出正在运行的官方客户端进程（形如 <c>devicespace(PID 2232)</c>）；没在跑就返回空。
    ///
    /// <para>它占着 10152 / 46999 时，我们的连接会跟它抢 —— 手机表现为「连上 10 秒就断、
    /// 从不建立 DataBus」。日志里必须点出进程名，否则用户只会看到莫名其妙的超时。</para>
    /// </summary>
    public static IReadOnlyList<string> DescribeOfficialClients()
    {
        var found = new List<string>();

        foreach (var name in OfficialProcessNames)
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    try
                    {
                        found.Add($"{process.ProcessName}(PID {process.Id})");
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }
            }
            catch (InvalidOperationException)
            {
                // 进程刚好退出：忽略。
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // 权限不足（64 位守护进程对 32 位进程会这样）：当作看不到。
            }
        }

        return found;
    }

    /// <summary>
    /// 查**谁在监听**某个 TCP 端口，形如 <c>devicespace.exe(PID 2392, C:\Program Files\Oppo Connect\daemon\devicespace.exe)</c>。
    ///
    /// <para>[!!!] 为什么不能继续用 <see cref="DescribeOfficialClients"/> 点名（2026-11-05 实证）：
    /// 官方守护进程以更高权限运行，普通权限进程调 <c>Process.GetProcessesByName</c> 会抛
    /// <see cref="System.ComponentModel.Win32Exception"/>（拒绝访问），被上面那个 catch 吞掉 ⇒
    /// 返回空列表 ⇒ 日志里只剩「TCP 10152 已被其它进程占用」却没说是谁，用户根本不知道该关什么。
    /// 而 <c>netstat -ano</c> 由系统返回 PID，**不需要任何进程权限**，拿到 PID 再去查进程名。</para>
    ///
    /// <para>另一个作用：区分「被进程占着」和「被系统保留」（Hyper-V / WSL 的 excludedportrange）。
    /// 后者 netstat 里没有任何 LISTENING 记录，但 bind 照样报 WSAEACCES —— 两者的处置完全不同。</para>
    /// </summary>
    public static IReadOnlyList<string> DescribePortOwners(int port)
    {
        var owners = new List<string>();

        foreach (var pid in FindListeningPids(port))
        {
            owners.Add(DescribeProcess(pid));
        }

        return owners;
    }

    /// <summary>
    /// 列出监听某端口的进程（带 PID / 进程名 / 可执行路径）。给「连接端口」面板直接用。
    /// </summary>
    public static IReadOnlyList<PortOccupant> DescribePortOccupants(int port)
    {
        var list = new List<PortOccupant>();

        foreach (var pid in FindListeningPids(port))
        {
            var (name, path) = DescribeProcessParts(pid);
            list.Add(new PortOccupant(port, pid, name, path));
        }

        return list;
    }

    /// <summary>
    /// 结束一个占用端口的进程（用于「官方 O+ Connect 占着 10152 / 46999」的现场处置）。
    ///
    /// <para>失败原因必须回给用户：官方守护进程权限更高时，普通权限结束会报
    /// 「拒绝访问」—— 那需要以管理员身份运行本程序，不能假装成功。</para>
    /// </summary>
    public static bool KillOccupant(int pid, out string message)
    {
        if (pid <= 0)
        {
            message = "无效的 PID";
            return false;
        }

        if (pid == Environment.ProcessId)
        {
            message = "这是本程序自己的进程，不能结束";
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(2000);
            message = $"已结束 {process.ProcessName}（PID {pid}）";
            return true;
        }
        catch (ArgumentException)
        {
            message = $"PID {pid} 已经不在了";
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            message = $"结束 PID {pid} 失败：{ex.Message}（权限不足时请以管理员身份运行本程序）";
            return false;
        }
        catch (InvalidOperationException ex)
        {
            message = $"结束 PID {pid} 失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>端口是不是「有人监听」。用来区分「进程占用」与「系统保留区间」。</summary>
    public static bool IsPortListening(int port)
    {
        foreach (var _ in FindListeningPids(port))
        {
            return true;
        }

        return false;
    }

    private static IEnumerable<int> FindListeningPids(int port)
    {
        Process? netstat = null;

        try
        {
            netstat = Process.Start(new ProcessStartInfo("netstat", "-ano -p tcp")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });

            if (netstat is null)
            {
                yield break;
            }

            var text = netstat.StandardOutput.ReadToEnd();
            netstat.WaitForExit(3000);

            foreach (var line in text.Split('\n'))
            {
                // 形如：TCP    0.0.0.0:10152    0.0.0.0:0    LISTENING    2392
                var cols = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length < 5)
                {
                    continue;
                }

                if (!cols[0].Equals("TCP", StringComparison.OrdinalIgnoreCase)
                    || !cols[3].Equals("LISTENING", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var colon = cols[1].LastIndexOf(':');
                if (colon < 0
                    || !int.TryParse(cols[1].AsSpan(colon + 1), out var localPort)
                    || localPort != port)
                {
                    continue;
                }

                if (int.TryParse(cols[4], out var pid))
                {
                    yield return pid;
                }
            }
        }
        finally
        {
            netstat?.Dispose();
        }
    }

    private static string DescribeProcess(int pid)
    {
        var (name, path) = DescribeProcessParts(pid);
        return string.IsNullOrEmpty(path) ? $"{name}(PID {pid})" : $"{name}(PID {pid}, {path})";
    }

    private static (string Name, string? Path) DescribeProcessParts(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var name = process.ProcessName;
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                name += ".exe";
            }

            try
            {
                var path = process.MainModule?.FileName;
                return (name, string.IsNullOrEmpty(path) ? null : path);
            }
            catch
            {
                // 提权进程读不到 MainModule：有名字就够了。
                return (name, null);
            }
        }
        catch
        {
            return ($"PID {pid}", null);
        }
    }
}
