// ─── OConnect/ OConnect.Core / 对端地址归一化 ─────────────────────
//
// 为什么需要它（2026-11-03 真机踩坑）：
//   双栈 socket 上拿到的 IPv4 对端会打印成 `::ffff:192.168.1.10`。设备库原来是
//   按**字符串**比地址的，于是同一台手机被建成了两条记录：
//     · `scp-a1b2c3d4e5f6` / Address = `192.168.1.10`（SDP 学的，带 PDID）
//     · `phone-::ffff:192-168-1-10` / Address = `::ffff:192.168.1.10`（7236/10152 上报的）
//   用户看到的就是「同一个 IP 两台设备」。地址比较必须归一化后再比，
//   否则 `FindByAddress` / 信任名单的 `ip:` 键 / 设备去重全都会错位。
//
// 规则：能解析成 IP 的一律映射回 IPv4 文本；不是 IP 的原样返回（adb 的 serial 就是地址）。
// ──────────────────────────────────────────────────────────────────────────────

using System.Net;
using System.Net.Sockets;

namespace OConnect.Core.Infrastructure;

/// <summary>对端地址字符串的归一化与比较（`::ffff:a.b.c.d` → `a.b.c.d`）。</summary>
public static class PeerAddress
{
    /// <summary>
    /// 把 <c>"192.168.1.10:54321"</c>、<c>"[::ffff:192.168.1.10]:5000"</c>、
    /// <c>"::ffff:192.168.1.10"</c> 统一成 <c>"192.168.1.10"</c>。
    /// 解析不出来（比如 adb 的 serial）原样返回，调用方靠字符串比较仍然安全。
    /// </summary>
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var text = raw.Trim();

        if (IPEndPoint.TryParse(text, out var endpoint))
        {
            return From(endpoint.Address);
        }

        if (IPAddress.TryParse(text.Trim('[', ']'), out var ip))
        {
            return From(ip);
        }

        return text;
    }

    /// <summary>单个 <see cref="IPAddress"/> 归一化（IPv4-mapped IPv6 映射回 IPv4）。</summary>
    public static string From(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();

    /// <summary>两个地址是否指向同一对端（各自归一化后比较，忽略大小写）。</summary>
    public static bool Same(string? left, string? right)
    {
        var a = Normalize(left);
        var b = Normalize(right);

        return a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 是不是一个 IP 字面量。设备库里 adb 的 <c>Address</c> 是 serial，
    /// 「同一个 IP 只留一台」的去重规则不能套到它头上。
    /// </summary>
    public static bool LooksLikeIp(string? value)
        => !string.IsNullOrWhiteSpace(value) && IPAddress.TryParse(value.Trim().Trim('[', ']'), out _);
}
