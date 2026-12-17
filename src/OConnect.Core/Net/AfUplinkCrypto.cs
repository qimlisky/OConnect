using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace OConnect.Core.Net;

/// <summary>
/// AF 层 <c>payloadKind=0x04</c> 上行 DBS 帧的解密器。
///
/// <para><b>算法（2026-11-06 更正，此前记的 HMAC-CTR 是错的）</b>：</para>
/// <list type="bullet">
///   <item>手机端 <c>datatrans/service/connection/o.java:2082 p(tf.d1, byte[])</c> 只有一种实现：
///         <c>Cipher.getInstance("AES/GCM/NoPadding")</c> + <c>GCMParameterSpec(128, iv)</c> +
///         <c>doFinal(明文)</c>，**无 AAD**。输出 = 密文‖16B tag。</item>
///   <item>调用点只有两处：<c>ws/g.java:183</c>（业务包 <c>e()</c>）与 <c>:534</c>（SCP 包 <c>o()</c>）。
///         两处都在 <c>this.n != null</c> 时把帧头标志位 <c>cVar.d</c> 置 true ——
///         这就是我方看到的第 3 字节 <c>0x04</c>。</item>
///   <item>被误当成「HMAC 布局」的 <c>bf/c.java</c> 属于**配对层**（<c>o.K</c>/<c>o.T</c>，
///         调用者只有 <c>gs/*</c>、<c>ss/*</c>、<c>ns/*</c>、<c>os/*</c>），与业务帧无关。
///         这也是 11-05 那些「整帧 HMAC 验签零命中」的真正原因 —— 验的根本不是这条链。</item>
/// </list>
///
/// <para><b>帧布局</b>（我方 <c>IsEncryptedDbsUplink</c> 已实证的 11B 头）：
/// <c>[2B channel][04][7×00][1B seq][GCM 密文][16B tag]</c>。</para>
///
/// <para><b>钥匙来源</b>（<c>tf.d1</c>）：<c>ws/i0.java:158</c> 直接
/// <c>return new tf.d1(bVar.d, bVar.e)</c>，而 <c>bw.b</c> 的字段来自
/// <c>cw/d.java:37</c> / <c>dw/d.java:18</c>：</para>
/// <list type="bullet">
///   <item><c>d</c> = <c>eVarC.k().a|.b.getEncoded()</c> —— UKey2 <c>D2DConnectionContextV1</c>
///         的方向密钥（<c>s2/a.java</c> 的 <c>a</c>/<c>b</c>，client 取 <c>a</c>、server 取 <c>b</c>）；</item>
///   <item><c>e</c> = <c>eVarC.g[0:12]</c>，而 <c>s2/e.java:510</c> 里
///         <c>this.g = ServerInit.getIvSpec()</c> —— 是**对端在 ServerInit 里下发的 16B ivSpec 的前 12 字节**，
///         不是我方 ClientInit/ClientFinish 里那个 ivSpec。</item>
/// </list>
///
/// <para>[!] 因此钥匙必须由调用方注入：<c>OCONNECT_UPLINK_KEY_HEX</c>（32 或 64 个 hex 字符 = 16B/32B）
/// + <c>OCONNECT_UPLINK_IV_HEX</c>（24 个 hex 字符 = 12B）。没注入时本类完全不参与热路径，
/// 不改变任何既有投屏行为。</para>
/// </summary>
public static class AfUplinkCrypto
{
    /// <summary>AF 帧头：[2B channel][0x04][7×00][1B seq]。</summary>
    public const int HeaderLength = 11;

    /// <summary>GCM 认证标签长度（<c>GCMParameterSpec(128, iv)</c> ⇒ 16B）。</summary>
    public const int TagLength = 16;

    /// <summary>GCM nonce 长度（<c>eVarC.g[0:12]</c>）。</summary>
    public const int NonceLength = 12;

    /// <summary>一把 AF 业务会话钥匙：AES key（16B/32B）+ GCM nonce（12B）。</summary>
    public sealed class SessionKey
    {
        public SessionKey(byte[] secret, byte[] iv)
        {
            if (secret.Length is not (16 or 32))
            {
                throw new ArgumentException("key 必须是 16 或 32 字节（AES-128 / AES-256）", nameof(secret));
            }

            if (iv.Length != NonceLength)
            {
                throw new ArgumentException($"iv 必须 {NonceLength} 字节（GCM nonce）", nameof(iv));
            }

            Secret = secret;
            Iv = iv;
        }

        public byte[] Secret { get; }
        public byte[] Iv { get; }
    }

    /// <summary>从环境变量读钥匙；没配置或格式不对就返回 null（不抛异常，不影响连接）。</summary>
    public static SessionKey? TryLoadFromEnvironment()
    {
        var keyHex = Environment.GetEnvironmentVariable("OCONNECT_UPLINK_KEY_HEX");
        var ivHex = Environment.GetEnvironmentVariable("OCONNECT_UPLINK_IV_HEX");
        if (string.IsNullOrWhiteSpace(keyHex) || string.IsNullOrWhiteSpace(ivHex))
        {
            return null;
        }

        if (!TryParseHex(keyHex, out var key) || !TryParseHex(ivHex, out var iv))
        {
            return null;
        }

        if (key.Length is not (16 or 32) || iv.Length != NonceLength)
        {
            return null;
        }

        return new SessionKey(key, iv);
    }

    /// <summary>
    /// AF 层的**固定钥匙**候选（<c>0x123EAC42</c>）。
    ///
    /// <para>依据：<c>tf.d1</c> 取钥匙时两种角色不同 —— PROVIDER 用账号密钥列表，
    /// <b>SEEKER 用固定 key <c>0x123EAC42</c></b>。手机是我们这条连接的主动发起方，
    /// 按协议它就是 SEEKER；若它手里没有同账号密钥，DBS 业务包就只能落在这把固定钥匙上。</para>
    ///
    /// <para>[!] 具体展开方式（补零 / 重复 / 大小端 / 是否过 KDF）反编译里看不到，
    /// 所以把最常见的几种全列出来；仍然用 GCM 的 128-bit tag 当 oracle，命中即缓存，
    /// 未命中只是多花几十次 GCM —— 不改变任何既有行为。</para>
    /// </summary>
    public static List<byte[]> BuildFixedKeyCandidates()
    {
        var seeds = new[]
        {
            new byte[] { 0x12, 0x3E, 0xAC, 0x42 },   // 大端字面
            new byte[] { 0x42, 0xAC, 0x3E, 0x12 },   // 小端
        };

        var result = new List<byte[]>();
        foreach (var seed in seeds)
        {
            result.Add(Expand(seed, 16, repeat: false));
            result.Add(Expand(seed, 16, repeat: true));
            result.Add(Expand(seed, 32, repeat: false));
            result.Add(Expand(seed, 32, repeat: true));
        }

        return result;

        static byte[] Expand(byte[] seed, int length, bool repeat)
        {
            var bytes = new byte[length];
            for (var i = 0; i < length; i++)
            {
                bytes[i] = repeat ? seed[i % seed.Length] : (i < seed.Length ? seed[i] : (byte)0);
            }

            return bytes;
        }
    }

    private static bool TryParseHex(string text, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        var hex = text.Trim().Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase)
                      .Replace(" ", string.Empty, StringComparison.Ordinal)
                      .Replace("-", string.Empty, StringComparison.Ordinal);
        if (hex.Length == 0 || hex.Length % 2 != 0)
        {
            return false;
        }

        var result = new byte[hex.Length / 2];
        for (var i = 0; i < result.Length; i++)
        {
            if (!byte.TryParse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out result[i]))
            {
                return false;
            }
        }

        bytes = result;
        return true;
    }

    /// <summary>
    /// 解一帧 <c>payloadKind=0x04</c> 上行。认证失败（钥匙不对）返回 false，静默不刷日志。
    /// </summary>
    /// <param name="payload">完整 AF 帧体，含 11B 头。</param>
    /// <param name="key">会话钥匙。</param>
    /// <param name="plaintext">解出的 UTF-8 文本（通常是 DBS 的 JSON）。</param>
    public static bool TryDecrypt(ReadOnlySpan<byte> payload, SessionKey key, out string plaintext)
    {
        plaintext = string.Empty;
        if (payload.Length <= HeaderLength + TagLength || payload[2] != 0x04)
        {
            return false;
        }

        var sealedBytes = payload[HeaderLength..];
        var cipher = sealedBytes[..^TagLength];
        var tag = sealedBytes[^TagLength..];

        var plain = new byte[cipher.Length];
        try
        {
            using var gcm = new AesGcm(key.Secret, TagLength);
            gcm.Decrypt(key.Iv, cipher, tag, plain);
        }
        catch (CryptographicException)
        {
            return false;      // 钥匙不对：GCM tag 校验失败，正常路径
        }
        catch (ArgumentException)
        {
            return false;      // key/iv 长度不合法（构造时已挡，双保险）
        }

        plaintext = Encoding.UTF8.GetString(plain);
        return true;
    }

    /// <summary>解出的 JSON 里是不是「用户在手机上点了投屏」。</summary>
    public static bool IsStartMirror(string text)
        => text.Contains("phone_start_mirror", StringComparison.Ordinal)
           || text.Contains("phoneStartMirror", StringComparison.Ordinal);

    /// <summary>
    /// 从一段协议字节里生成 GCM nonce 候选：每个可能的 16B 字段的**前 12 字节**。
    ///
    /// <para>存在的理由：`s2/e.java:510 this.g = ServerInit.getIvSpec()` 说明手机用的 nonce
    /// 是它自己 ServerInit 里那个 16B ivSpec 的前 12B。我方 `TryParseScpClientInit` 目前
    /// 不解析这个字段，与其去猜 protobuf 字段号，不如把 ServerInit 原始字节的每个 16B
    /// 滑动窗口都当候选 —— 字段一旦是连续 16B，必然落在某个窗口里。</para>
    /// </summary>
    public static List<byte[]> BuildIvCandidates(ReadOnlySpan<byte> protocolBytes, params byte[]?[] extra)
    {
        var result = new List<byte[]>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(ReadOnlySpan<byte> candidate)
        {
            if (candidate.Length < NonceLength)
            {
                return;
            }

            var nonce = candidate[..NonceLength].ToArray();
            if (seen.Add(Convert.ToHexString(nonce)))
            {
                result.Add(nonce);
            }
        }

        for (var offset = 0; offset + NonceLength <= protocolBytes.Length; offset++)
        {
            Add(protocolBytes.Slice(offset, NonceLength));
        }

        // 也试 16B 窗口（GCM 允许非 12B nonce；手机若直接传 16B iv，这里要覆盖到）。
        foreach (var iv in extra)
        {
            if (iv is { Length: > 0 })
            {
                Add(iv);
            }
        }

        return result;
    }

    /// <summary>
    /// 用候选集合暴力试解一帧，命中即返回可复用的钥匙。
    ///
    /// <para>为什么用「试解」而不是直接算：钥匙 = UKey2 方向密钥、nonce = 对端 ServerInit 的
    /// ivSpec 前 12B，但<b>我方派生实现与手机端在 salt / transcript 上是否逐字节一致，没有证据</b>
    /// （`s2/b.a` 固定 salt 末字节是 0x42，历史笔记记成 0x10）。GCM 自带 128-bit tag，
    /// 一次尝试就等于一次确定性的真伪判定 —— 与其推断，不如让 700 次 GCM 直接给答案。</para>
    /// </summary>
    public static bool TryCrack(ReadOnlySpan<byte> payload, IReadOnlyList<byte[]> keyCandidates,
        IReadOnlyList<byte[]> ivCandidates, out SessionKey? key, out string plaintext)
    {
        key = null;
        plaintext = string.Empty;

        if (payload.Length <= HeaderLength + TagLength || payload[2] != 0x04)
        {
            return false;
        }

        var sealedBytes = payload[HeaderLength..];
        var cipher = sealedBytes[..^TagLength];
        var tag = sealedBytes[^TagLength..];
        var plain = new byte[cipher.Length];

        foreach (var rawKey in keyCandidates)
        {
            foreach (var iv in ivCandidates)
            {
                try
                {
                    using var gcm = new AesGcm(rawKey, TagLength);
                    gcm.Decrypt(iv, cipher, tag, plain);
                }
                catch (CryptographicException)
                {
                    continue;
                }
                catch (ArgumentException)
                {
                    continue;
                }

                key = new SessionKey(rawKey.ToArray(), iv.ToArray());
                plaintext = Encoding.UTF8.GetString(plain);
                return true;
            }
        }

        return false;
    }
}
