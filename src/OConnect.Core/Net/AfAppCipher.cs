using System;
using System.Security.Cryptography;

namespace OConnect.Core.Net;

/// <summary>
/// 手机 AF 层「业务帧加密」的官方实现 —— <c>AppCipher</c>（反编译 <c>dl/a.java</c>，classes3.dex）。
///
/// <para>[!!!] 这是**唯一**被证实的上行解密算法。之前所有穷举（UKey2 派生链 / KSC / ServerInit
/// 滑窗 / 0x123EAC42 固定钥匙）都必然失败，因为真实的钥匙推导根本不是 HKDF，而是
/// 「一次 HMAC-SHA512 直接切三段」：</para>
///
/// <code>
/// mix  = qcqs(16B) ‖ BE64(t)                  // t = 帧头里的 8B 计数
/// d    = HMAC-SHA512(ksc, mix)                // 64B
/// key  = d[0..16)      // AES-128
/// iv   = d[16..28)     // GCM nonce，12B
/// aad  = d[28..48)     // GCM AAD，20B
/// pt   = AES-GCM-Decrypt(key, iv, aad, 密文 ‖ 16B tag)
/// </code>
///
/// <para>其中 <c>qcqs = qc ‖ qs</c>：<c>qc</c> 是手机 AUTH_REQUEST 里的
/// <c>authRequestParams.challengeCode</c>（8B），<c>qs</c> 是我方 AUTH_RESPONSE 里生成的
/// <c>authParams.serverChallengeCode</c>（8B）—— <b>双方都持有</b>，
/// 所以手机→PC 方向本来就不需要「账号密钥」。反编译出处：
/// <c>zk/b.java:219</c>（client 侧 <c>new dl.b(cVar.a, bArr10)</c>）、
/// <c>zk/b.java:137</c>（server 侧 <c>new dl.b(bVar3.a, bArr)</c>），
/// 以及 <c>zk/b.java:417/441</c>（<c>getClientCipher</c>/<c>getServerCipher</c> 都是
/// <c>new dl.a(new dl.d(ksc, qcqs))</c>，两侧构造完全相同）。</para>
///
/// <para>帧体布局（官方抓包与我方实测同构）：
/// <c>[2B channel][1B payloadKind=0x04][8B t][密文][16B tag]</c>，即 <see cref="HeaderLength"/>=11。</para>
///
/// <para>[!] 计数 <c>t</c> 由手机侧自增（每条加密帧 +1，跨 channel 共用一个计数）。
/// 丢帧/乱序会让「严格递增」判据误杀正常帧，所以这里**不校验单调性**，只在日志里回显 t。</para>
/// </summary>
public static class AfAppCipher
{
    /// <summary>加密帧头长度：2B channel + 1B kind + 8B 计数。</summary>
    public const int HeaderLength = 11;

    /// <summary>GCM tag 长度。</summary>
    public const int TagLength = 16;

    /// <summary>把手机 challenge 与我方 challenge 拼成官方 <c>qcqs</c>（顺序固定：qc 在前）。</summary>
    public static byte[] BuildQcQs(ReadOnlySpan<byte> clientChallenge, ReadOnlySpan<byte> serverChallenge)
    {
        var qcqs = new byte[clientChallenge.Length + serverChallenge.Length];
        clientChallenge.CopyTo(qcqs);
        serverChallenge.CopyTo(qcqs.AsSpan(clientChallenge.Length));
        return qcqs;
    }

    /// <summary>
    /// 用官方 KDF 解一条 <c>payloadKind=0x04</c> 的 AF 帧。
    /// <paramref name="frame"/> 需含 11B 帧头（与 <c>OnetChannel</c> 里 <c>payload</c> 完全一致）。
    /// </summary>
    public static bool TryDecrypt(byte[] ksc, byte[] qcqs, ReadOnlySpan<byte> frame,
                                  out byte[] plaintext, out long counter)
    {
        plaintext = Array.Empty<byte>();
        counter = 0;

        if (ksc.Length < 16 || qcqs.Length == 0) return false;
        if (frame.Length < HeaderLength + TagLength) return false;

        // t = frame[3..11) 大端 64 位（dl/a.java: c(long) 就是 8B 大端写入）
        counter = ReadBigEndian64(frame.Slice(HeaderLength - 8, 8));

        var mix = new byte[qcqs.Length + 8];
        qcqs.CopyTo(mix, 0);
        var beT = new byte[8];
        for (int i = 0; i < 8; i++) beT[i] = (byte)(counter >> (56 - i * 8));
        beT.CopyTo(mix, qcqs.Length);

        var d = HMACSHA512.HashData(ksc, mix);       // 64B

        var cipher = frame[HeaderLength..];
        var tag = cipher[^TagLength..].ToArray();
        var body = cipher[..^TagLength].ToArray();
        var plain = new byte[body.Length];

        try
        {
            using var aes = new AesGcm(d.AsSpan(0, 16).ToArray(), TagLength);
            aes.Decrypt(d.AsSpan(16, 12).ToArray(), body, tag, plain, d.AsSpan(28, 20).ToArray());
        }
        catch (CryptographicException)
        {
            return false;   // tag 校验失败 ⇒ ksc/qcqs 不对
        }

        plaintext = plain;
        return true;
    }

    /// <summary>用同一把钥匙「加密」一条帧（仅诊断/回环自测用，正式流程不会用到）。</summary>
    public static byte[] Encrypt(byte[] ksc, byte[] qcqs, ReadOnlySpan<byte> channelAndKind, long t,
                                 ReadOnlySpan<byte> plaintext)
    {
        if (ksc.Length < 16) throw new ArgumentException("ksc too short", nameof(ksc));

        var mix = new byte[qcqs.Length + 8];
        qcqs.CopyTo(mix, 0);
        var beT = new byte[8];
        for (int i = 0; i < 8; i++) beT[i] = (byte)(t >> (56 - i * 8));
        beT.CopyTo(mix, qcqs.Length);

        var d = HMACSHA512.HashData(ksc, mix);

        var body = new byte[plaintext.Length];
        var tag = new byte[TagLength];
        using (var aes = new AesGcm(d.AsSpan(0, 16).ToArray(), TagLength))
        {
            aes.Encrypt(d.AsSpan(16, 12).ToArray(), plaintext, body, tag, d.AsSpan(28, 20).ToArray());
        }

        var frame = new byte[HeaderLength + body.Length + TagLength];
        channelAndKind[..2].CopyTo(frame.AsSpan(0, 2));
        frame[2] = 0x04;
        beT.CopyTo(frame, 3);            // frame[3..11) = t
        body.CopyTo(frame, HeaderLength);
        tag.CopyTo(frame, HeaderLength + body.Length);
        return frame;
    }

    private static long ReadBigEndian64(ReadOnlySpan<byte> b)
    {
        long v = 0;
        for (int i = 0; i < 8; i++) v = (v << 8) | b[i];
        return v;
    }
}
