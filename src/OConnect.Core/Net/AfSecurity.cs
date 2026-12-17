using System.Security.Cryptography;

namespace OConnect.Core.Net;

/// <summary>
/// AF 安全层（L5）——DATATRANS 数据通道上的 KSC 认证。
///
/// 链路位置：PD（`EPI_OFFER`/`OFFER_ANSWER`）通过之后，手机（AF 客户端）在数据通道上发一条
/// **裸 body** 的认证请求（没有 2 字节 AF 帧头，外层只有 `[u16 BE len]`）：
///
/// <code>
/// 手机 -> PC  16  AUTH_REQUEST   [type=16][ver=2][qc 8B][tc 8B BE][Rc 8B][deviceId 6B][kscAlias 6B]  38B
/// PC  -> 手机 17  AUTH_RESPONSE  [type=17][ver=2][status=0][qs 8B][ts 8B BE][Rs 8B]                  27B
/// 手机 -> PC  18  AUTH_CONFIRM   [type=18][ver=2][status=0][Rc2 8B]                                  11B
/// </code>
///
/// MAC（反编译 `zk/b.java` + `zk/a.java`，HmacSHA512 取前 8B）：
/// <code>
/// Rc  = HMAC-SHA512(ksc, qc ‖ LE64(tc))[0:8]
/// g   = HMAC-SHA512(ksc, qc ‖ qs ‖ LE64(ts))        // 64B
/// Rs  = g[0:8]                                      // g[8:16] 不是会话密钥（zk.a.b 只返回 8B）
/// Rc2 = HMAC-SHA512(ksc, qs ‖ LE64(tc))[0:8]        // [*] 用客户端的 tc，不是 ts
/// </code>
///
/// 角色：手机是 AF 客户端（发 16、回 18），PC 是 AF 服务端（验 16、回 17、验 18）。
/// 结论依据见 `docs/分析-协议断点-手机连接.md` §2。
/// </summary>
public static class AfSecurity
{
    public const byte AuthRequestType = 16;
    public const byte AuthResponseType = 17;
    public const byte AuthConfirmType = 18;

    /// <summary>`AUTH_KSC_ERROR`：查不到 KSC / 验 Rc 失败时回它，手机立刻报 -2104，不必等 10s。</summary>
    public const byte AuthKscErrorType = 20;

    public const byte AuthVersion = 2;

    public const int AuthRequestLength = 38;
    public const int AuthResponseLength = 27;
    public const int AuthConfirmLength = 11;

    /// <summary>认证请求（手机 -> PC）。</summary>
    public sealed record AuthRequest(
        byte Version,
        byte[] Challenge,
        ulong Time,
        byte[] Mac,
        string DeviceId,
        byte[] KscAlias);

    public static bool TryParseAuthRequest(ReadOnlySpan<byte> payload, out AuthRequest request)
    {
        request = null!;

        if (payload.Length != AuthRequestLength || payload[0] != AuthRequestType)
        {
            return false;
        }

        var challenge = payload.Slice(2, 8).ToArray();
        var time = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(payload.Slice(10, 8));
        var mac = payload.Slice(18, 8).ToArray();

        // [*] 这 6 字节是**原始 deviceId**（例如 BF FF BC D9 9B 08），不是 ASCII hex 字符串。
        //   按 ASCII 解会得到 "??????"，导致 KSC 查库永远 miss（2026-10-27 13:32 实测踩过）。
        var deviceId = Convert.ToHexString(payload.Slice(26, 6));

        var alias = payload.Slice(32, 6).ToArray();

        request = new AuthRequest(payload[1], challenge, time, mac, deviceId, alias);
        return true;
    }

    /// <summary>构造 `AUTH_KSC_ERROR`（2B）：`[20][ver]`。</summary>
    public static byte[] BuildKscError()
    {
        return new[] { AuthKscErrorType, AuthVersion };
    }

    /// <summary>构造 AUTH_RESPONSE（27B）。</summary>
    public static byte[] BuildAuthResponse(ReadOnlySpan<byte> serverChallenge, ulong serverTime, ReadOnlySpan<byte> serverMac)
    {
        var buffer = new byte[AuthResponseLength];
        buffer[0] = AuthResponseType;
        buffer[1] = AuthVersion;
        buffer[2] = 0;                       // statusCode = 0 (accept)
        serverChallenge.CopyTo(buffer.AsSpan(3, 8));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(11, 8), serverTime);
        serverMac.CopyTo(buffer.AsSpan(19, 8));
        return buffer;
    }

    public static bool TryParseAuthConfirm(ReadOnlySpan<byte> payload, out byte status, out byte[] mac)
    {
        status = 0;
        mac = Array.Empty<byte>();

        if (payload.Length != AuthConfirmLength || payload[0] != AuthConfirmType)
        {
            return false;
        }

        status = payload[2];
        mac = payload.Slice(3, 8).ToArray();
        return true;
    }

    /// <summary>`HMAC-SHA512(ksc, challenge ‖ LE64(time))`，返回完整 64B（调用方自取 0:8 / 8:16）。</summary>
    public static byte[] ChallengeHmac(byte[] ksc, ReadOnlySpan<byte> challenge, ulong time)
    {
        Span<byte> mixed = stackalloc byte[16];
        challenge.CopyTo(mixed);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(mixed[8..], time);
        return HMACSHA512.HashData(ksc, mixed);
    }

    /// <summary>`HMAC-SHA512(ksc, clientChallenge ‖ serverChallenge ‖ LE64(time))`，完整 64B。</summary>
    public static byte[] ResponseHmac(byte[] ksc, ReadOnlySpan<byte> clientChallenge, ReadOnlySpan<byte> serverChallenge, ulong time)
    {
        Span<byte> mixed = stackalloc byte[24];
        clientChallenge.CopyTo(mixed);
        serverChallenge.CopyTo(mixed[8..]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(mixed[16..], time);
        return HMACSHA512.HashData(ksc, mixed);
    }

    /// <summary>`HMAC-SHA512(ksc, serverChallenge ‖ LE64(time))`，完整 64B（用于 AUTH_CONFIRM）。</summary>
    public static byte[] ConfirmHmac(byte[] ksc, ReadOnlySpan<byte> serverChallenge, ulong time)
    {
        Span<byte> mixed = stackalloc byte[16];
        serverChallenge.CopyTo(mixed);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(mixed[8..], time);
        return HMACSHA512.HashData(ksc, mixed);
    }

    /// <summary>
    /// 服务端 `ts` 的取值。正式值以逆向结论为准；结论出来前用环境变量 <c>OCONNECT_AF_TS</c>
    /// 可以不重编译就试几种：<c>echo</c>（默认，回显 tc）/ <c>plus1</c> / <c>counter</c>（本机开机秒）
    /// / <c>ms</c>（本机开机毫秒）/ <c>zero</c>。
    /// </summary>
    public static ulong ResolveServerTime(ulong clientTime)
    {
        return ServerTimeMode switch
        {
            "zero" => 0UL,
            "counter" => (ulong)(Environment.TickCount64 / 1000),
            "ms" => (ulong)Environment.TickCount64,
            "plus1" => clientTime + 1,
            _ => clientTime,
        };
    }

    /// <summary>当前 <c>ts</c> 模式（日志用）。</summary>
    public static string ServerTimeMode =>
        Environment.GetEnvironmentVariable("OCONNECT_AF_TS")?.Trim().ToLowerInvariant() is { Length: > 0 } mode
            ? mode
            : "echo";

    /// <summary>
    /// 校验手机发来的 Rc。`ts` 语义未完全确认（见逆向任务书 Q5），这里按已还原的公式用 tc。
    /// </summary>
    public static bool VerifyRequest(byte[] ksc, AuthRequest request)
    {
        var mac = ChallengeHmac(ksc, request.Challenge, request.Time);
        return CryptographicOperations.FixedTimeEquals(mac.AsSpan(0, 8), request.Mac);
    }

    /// <summary>
    /// 校验手机的 AUTH_CONFIRM：`Rc2 = HMAC-SHA512(ksc, qs ‖ LE64(tc))[0:8]`。
    /// 已由 `re/AF安全层/confirm.md` 定案（不是 qs‖ts，也不是 qc‖tc）。
    /// </summary>
    public static bool VerifyConfirm(
        byte[] ksc,
        ReadOnlySpan<byte> confirmMac,
        ReadOnlySpan<byte> serverChallenge,
        ulong clientTime)
    {
        var expected = ConfirmHmac(ksc, serverChallenge, clientTime)[..8];
        return CryptographicOperations.FixedTimeEquals(expected, confirmMac);
    }
}
