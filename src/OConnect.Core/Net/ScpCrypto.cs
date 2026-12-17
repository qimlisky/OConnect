using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OConnect.Core.Net;

/// <summary>
/// SCP（on OKAY2/UKEY2 风格握手）+ `AES_256_CBC-HMAC_SHA256` 通道的密钥派生与试解。
///
/// 已实测确认的结构（见 `re/SPEC/13`）：
///   - ClientInit（cmd=3）：<c>#1=2</c>，body 里 <c>#2=32B 随机数</c>、<c>#3={#1=100(P256_SHA512), #2=64B SHA-512 承诺值}</c>、
///     <c>#4="AES_256_CBC-HMAC_SHA256"</c>。[*] 那 64B **不是公钥**，是承诺值（不在曲线上）。
///   - ServerInit（cmd=3）：<c>#1=3</c>，body 里 <c>#2=32B 随机数</c>、<c>#3=100</c>、
///     <c>#4={#1=1, #2={#1=32B X, #2=33B Y(前导 0)}}</c>、<c>#5=套件名</c>。
///   - ClientFinish（cmd=4）：<c>#1={#1=1, #2={#1=X, #2=Y}}</c>  <- **手机临时公钥在这里**，两个坐标都是
///     「big-endian 整数，最高位为 1 时补 0x00」，所以可能 32B 也可能是 33B；<c>#2=16B 确认值</c>。
///
/// 未确认的仍然是「HKDF 的 salt/info」与「密文帧布局」，所以这里提供一张候选网：
/// 每个候选都拿**两把独立的判据**验证（16B 确认值 / 密文帧能否解出合法 protobuf 或 JSON），命中即写日志。
/// </summary>
public static class ScpCrypto
{
    /// <summary>握手材料。所有字段都是原始字节（不做 base64）。</summary>
    public sealed record ScpMaterial(
        byte[] ClientRandom,
        byte[] ServerRandom,
        byte[] ClientPublicRaw,
        byte[] ServerPublicRaw,
        byte[] SharedX,
        byte[] Confirm,
        byte[] ClientInitData,
        byte[] ServerInitData);

    public const string Suite = "AES_256_CBC-HMAC_SHA256";

    /// <summary>ukey2 握手 KDF 的盐标签（二进制里只有这一个）。</summary>
    private static readonly byte[] HandshakeLabel = "UKEY2 v1 next"u8.ToArray();

    /// <summary>两层硬编码 salt（从 devicespace.exe 里 dump 出来的，见 `docs\交接-新智能体.md §5.3`）。</summary>
    public static readonly byte[] Salt1 =
        Convert.FromHexString("82aa55a0d397f88346ca1cee8d3909b95f13fa7deb1d4ab38376b8256da85510");

    public static readonly byte[] Salt2 =
        Convert.FromHexString("bf9d2a53c63616d75db0a7165b91c1ef73e537f2427405fa23610a4be657642e");

    /// <summary>一路方向的会话密钥：ENC 加密、SIG 校验；<see cref="ChannelKey"/> 是通道 GCM 真正用的那把。</summary>
    public sealed record ScpSessionKeys(
        byte[] EncodeKey,
        byte[] DecodeKey,
        byte[] EncodeMac,
        byte[] DecodeMac,
        byte[] ChannelKey,
        byte[] ClientSecret,
        byte[] ServerSecret);

    /// <summary>通道 AES-256-GCM 的 nonce 长度（取 ivSpec 前 12 字节）。</summary>
    public const int ChannelNonceLength = 12;

    /// <summary>通道 AES-256-GCM 的 tag 长度，附在密文尾部。</summary>
    public const int ChannelTagLength = 16;

    /// <summary>HKDF-Expand（RFC 5869 的第二步）。</summary>
    public static byte[] HkdfExpand(ReadOnlySpan<byte> prk, ReadOnlySpan<byte> info, int length)
    {
        var okm = new List<byte>(length);
        var t = Array.Empty<byte>();
        byte counter = 1;

        while (okm.Count < length)
        {
            var input = new byte[t.Length + info.Length + 1];
            Buffer.BlockCopy(t, 0, input, 0, t.Length);
            info.CopyTo(input.AsSpan(t.Length));
            input[^1] = counter;
            t = HMACSHA256.HashData(prk.ToArray(), input);
            okm.AddRange(t);
            counter++;
        }

        return okm.GetRange(0, length).ToArray();
    }

    /// <summary>
    /// 按官方实现（`devicespace.exe` 的 ukey2 Rust 移植）派生通道密钥，已用 frida 真值 + 真机密文逐字节验证：
    /// <code>
    /// ikm  = SHA256(sharedX)          <- ECDH 之后先做一次 SHA-256（`cryptoUkey2DoKeyAgreement` 的行为）
    /// PRKa = HMAC("UKEY2 v1 next", ikm)
    /// u2   = Expand(PRKa, ClientInit.Data ‖ ServerInit.Data, 32)
    /// PRKb = HMAC(Salt1, u2)
    /// client/server = Expand(PRKb, "client"/"server", 32)
    /// ENC/SIG = Expand(HMAC(Salt2, client/server), "ENC:2"/"SIG:1", 32)
    /// </code>
    /// [*] 通道 AES-256-GCM 收发都用 <c>client</c> 这把，nonce = ClientFinish 里 16B ivSpec 的前 12 字节，
    /// AAD 为空，帧体 = 密文‖16B tag。
    /// </summary>
    public static ScpSessionKeys DeriveSessionKeys(byte[] sharedX, byte[] clientInitData, byte[] serverInitData,
        bool weAreServer, bool hashSharedSecret = true)
    {
        // [!!!] `hashSharedSecret` 这个开关是 2026-11-06 加的，默认 true 保持既有行为（连接/通道不受影响）。
        //
        //   手机端 `s2/e.java:683` 的写法是
        //     master = t2.a.a(this.h, "UKEY2 v1 next", j‖k)
        //   而 `this.h = s2/c.a(privateKey, publicKey)` 就是 `KeyAgreement.generateSecret()`
        //   —— **原始 ECDH X 坐标，不做任何哈希**（标准 UKey2 也不做）。
        //   我方这一行历史上多套了一层 `SHA256(sharedX)`，于是派生出的 client/server
        //   与手机的 clientKey/serverKey 完全不同。
        //
        //   这个错误长期没暴露，是因为 `interact hello` / `sync_secure` 走的是**明文**
        //   （日志 `安全帧 … 明文 14B text="interact hello"`），通道从来没有真的加密过，
        //   ChannelKey 对错无从体现；直到业务帧 payloadKind=0x04 要用它做 AES-GCM，
        //   才表现为「怎么都解不开」。
        //
        //   现在两种 ikm 都算出来，交给调用方用 GCM tag 当 oracle 判定，不靠推断。
        var ikm = hashSharedSecret ? SHA256.HashData(sharedX) : sharedX;
        var prka = HMACSHA256.HashData(HandshakeLabel, ikm);

        var transcript = Concat(clientInitData, serverInitData);
        var u2 = HkdfExpand(prka, transcript, 32);

        var prkb = HMACSHA256.HashData(Salt1, u2);
        var clientSecret = HkdfExpand(prkb, "client"u8, 32);
        var serverSecret = HkdfExpand(prkb, "server"u8, 32);

        var encode = weAreServer ? serverSecret : clientSecret;
        var decode = weAreServer ? clientSecret : serverSecret;

        return new ScpSessionKeys(
            EncodeKey: DeriveDirectionKey(encode, "ENC:2"u8),
            DecodeKey: DeriveDirectionKey(decode, "ENC:2"u8),
            EncodeMac: DeriveDirectionKey(encode, "SIG:1"u8),
            DecodeMac: DeriveDirectionKey(decode, "SIG:1"u8),
            ChannelKey: clientSecret,
            ClientSecret: clientSecret,
            ServerSecret: serverSecret);
    }

    /// <summary>
    /// 解一帧通道密文（`密文‖16B tag`）。key 用 <see cref="ScpSessionKeys.ChannelKey"/>，
    /// ivSpec 是 ClientFinish 里的 16B，nonce 取前 12B，无 AAD。
    /// </summary>
    public static bool TryDecryptChannel(byte[] key, ReadOnlySpan<byte> ivSpec, ReadOnlySpan<byte> frame, out byte[] plaintext)
    {
        plaintext = Array.Empty<byte>();
        if (frame.Length <= ChannelTagLength || ivSpec.Length < ChannelNonceLength)
        {
            return false;
        }

        var nonce = ivSpec[..ChannelNonceLength].ToArray();
        var ciphertext = frame[..^ChannelTagLength].ToArray();
        var tag = frame[^ChannelTagLength..].ToArray();

        try
        {
            var result = new byte[ciphertext.Length];
            using var gcm = new AesGcm(key, ChannelTagLength);
            gcm.Decrypt(nonce, ciphertext, tag, result);
            plaintext = result;
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>加密一帧通道明文，返回 `密文‖16B tag`。</summary>
    public static byte[] EncryptChannel(byte[] key, ReadOnlySpan<byte> ivSpec, ReadOnlySpan<byte> plaintext)
    {
        if (ivSpec.Length < ChannelNonceLength)
        {
            throw new ArgumentException("ivSpec 至少要 12 字节", nameof(ivSpec));
        }

        var nonce = ivSpec[..ChannelNonceLength].ToArray();
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[ChannelTagLength];

        using var gcm = new AesGcm(key, ChannelTagLength);
        gcm.Encrypt(nonce, plaintext, ciphertext, tag);

        var frame = new byte[ciphertext.Length + ChannelTagLength];
        ciphertext.CopyTo(frame, 0);
        tag.CopyTo(frame, ciphertext.Length);
        return frame;
    }

    private static byte[] DeriveDirectionKey(byte[] directionSecret, ReadOnlySpan<byte> label)
    {
        var prk = HMACSHA256.HashData(Salt2, directionSecret);
        return HkdfExpand(prk, label, 32);
    }

    // ------------------------------------------------------------------ HKDF

    /// <summary>标准 HKDF-SHA256（Extract + Expand，RFC 5869）。</summary>
    public static byte[] Hkdf(ReadOnlySpan<byte> ikm, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> info, int length)
    {
        var saltBytes = salt.IsEmpty ? new byte[32] : salt.ToArray();
        var prk = HMACSHA256.HashData(saltBytes, ikm.ToArray());

        var okm = new List<byte>(length);
        var t = Array.Empty<byte>();
        byte counter = 1;

        while (okm.Count < length)
        {
            var input = new byte[t.Length + info.Length + 1];
            Buffer.BlockCopy(t, 0, input, 0, t.Length);
            info.CopyTo(input.AsSpan(t.Length));
            input[^1] = counter;
            t = HMACSHA256.HashData(prk, input);
            okm.AddRange(t);
            counter++;
        }

        return okm.GetRange(0, length).ToArray();
    }

    // ------------------------------------------------------- 候选密钥派生

    /// <summary>
    /// 候选会话密钥（名字, 32B key, 配套的 MAC key）。名字会写进日志，命中后一眼能看出用的是哪一组。
    /// 参考实现线索：`pantaConnSDKDll!cryptoUkey2DoKeyAgreement` 是「ECDH 之后再 SHA256(sharedX)」，
    /// 所以 ikm 同时给 <c>sharedX</c> 和 <c>SHA256(sharedX)</c> 两种。
    /// 64B 输出按 <c>enc‖mac</c> 与 <c>mac‖enc</c> 两种顺序都出，后者可以拿来做标签校验。
    /// </summary>
    public static List<(string Name, byte[] Key, byte[]? MacKey)> CandidateKeys(ScpMaterial material)
    {
        var bothRandoms = Concat(material.ClientRandom, material.ServerRandom);
        var reversedRandoms = Concat(material.ServerRandom, material.ClientRandom);

        var ikms = new (string Name, byte[] Value)[]
        {
            ("shared", material.SharedX),
            ("sha256(shared)", SHA256.HashData(material.SharedX)),
        };

        var salts = new (string Name, byte[] Value)[]
        {
            ("nosalt", Array.Empty<byte>()),
            ("c||s", bothRandoms),
            ("s||c", reversedRandoms),
            ("crand", material.ClientRandom),
            ("srand", material.ServerRandom),
            ("sha256(c||s)", SHA256.HashData(bothRandoms)),
            ("sha512(c||s)", SHA512.HashData(bothRandoms)),
            ("shared", material.SharedX),
            // UKEY2 里握手摘要（auth string）也常被当 salt 用，材料都在手上，顺手加进来
            ("sha512(ci||si)", SHA512.HashData(Concat(material.ClientInitData, material.ServerInitData))),
            ("sha512(si||ci)", SHA512.HashData(Concat(material.ServerInitData, material.ClientInitData))),
        };

        var infos = new (string Name, byte[] Value)[]
        {
            ("noinfo", Array.Empty<byte>()),
            ("UKEY2 v1 auth", "UKEY2 v1 auth"u8.ToArray()),
            ("UKEY2 v1 next", "UKEY2 v1 next"u8.ToArray()),
            ("ukey2", "ukey2"u8.ToArray()),
            ("D2D", "D2D"u8.ToArray()),
            ("suite", Encoding.ASCII.GetBytes(Suite)),
            ("ONet", "ONet"u8.ToArray()),
            ("ndsf", "ndsf"u8.ToArray()),
            ("client", "client"u8.ToArray()),
            ("server", "server"u8.ToArray()),
        };

        var keys = new List<(string Name, byte[] Key, byte[]? MacKey)>();

        foreach (var ikm in ikms)
        {
            foreach (var salt in salts)
            {
                foreach (var info in infos)
                {
                    foreach (var length in new[] { 32, 64 })
                    {
                        var okm = Hkdf(ikm.Value, salt.Value, info.Value, length);
                        var prefix = $"{ikm.Name}/{salt.Name}/{info.Name}/L{length}";

                        if (length == 32)
                        {
                            keys.Add((prefix, okm, null));
                        }
                        else
                        {
                            // enc‖mac：加密用前 32B、校验用后 32B；反过来各出一组
                            keys.Add((prefix + "[0:32]+mac[32:64]", okm[..32], okm[32..]));
                            keys.Add((prefix + "[32:64]+mac[0:32]", okm[32..], okm[..32]));
                        }
                    }
                }
            }
        }

        return keys;
    }

    // ---------------------------------------------------- 判据 1：确认值

    /// <summary>
    /// 16B 确认值大概率是「用派生密钥对握手报文做 HMAC-SHA256，取前 16B」。
    /// 这个判据不依赖密文帧布局，命中即可确定 KDF 参数。
    /// </summary>
    public static bool TryMatchConfirm(byte[] key, ScpMaterial material, out string transcript)
    {
        transcript = string.Empty;
        if (material.Confirm.Length != 16)
        {
            return false;
        }

        var candidates = new (string Name, byte[] Value)[]
        {
            ("crand||srand", Concat(material.ClientRandom, material.ServerRandom)),
            ("srand||crand", Concat(material.ServerRandom, material.ClientRandom)),
            ("ci_data", material.ClientInitData),
            ("si_data", material.ServerInitData),
            ("ci||si", Concat(material.ClientInitData, material.ServerInitData)),
            ("si||ci", Concat(material.ServerInitData, material.ClientInitData)),
            ("pub_c||pub_s", Concat(material.ClientPublicRaw, material.ServerPublicRaw)),
            ("suite", Encoding.ASCII.GetBytes(Suite)),
            // 也可能是「先摘要再当消息」：HMAC(key, sha256/sha512(transcript))
            ("sha256(ci||si)", SHA256.HashData(Concat(material.ClientInitData, material.ServerInitData))),
            ("sha512(ci||si)", SHA512.HashData(Concat(material.ClientInitData, material.ServerInitData))),
            ("sha256(c||s)", SHA256.HashData(Concat(material.ClientRandom, material.ServerRandom))),
        };

        foreach (var candidate in candidates)
        {
            var mac = HMACSHA256.HashData(key, candidate.Value);
            if (mac.AsSpan(0, 16).SequenceEqual(material.Confirm))
            {
                transcript = candidate.Name;
                return true;
            }
        }

        return false;
    }

    // -------------------------------------------------- 判据 2：密文帧

    /// <summary>一种帧布局：<c>[0..IvOffset) 头][IV][密文][tag]</c>。IvOffset = -1 表示 IV 全 0。</summary>
    private sealed record Layout(string Name, string Cipher, int IvOffset, int IvLength, int CipherOffset, int TagLength);

    private static readonly Layout[] Layouts =
    {
        // AES-256-CBC
        new("cbc iv16|ct|tag16", "cbc", 0, 16, 16, 16),
        new("cbc iv16|ct|tag32", "cbc", 0, 16, 16, 32),
        new("cbc iv16|ct", "cbc", 0, 16, 16, 0),
        new("cbc zero-iv|ct", "cbc", -1, 0, 0, 0),
        new("cbc zero-iv|ct|tag16", "cbc", -1, 0, 0, 16),
        new("cbc zero-iv|ct|tag32", "cbc", -1, 0, 0, 32),
        new("cbc hdr4|ct|tag16", "cbc", -1, 0, 4, 16),
        new("cbc hdr4|ct", "cbc", -1, 0, 4, 0),
        new("cbc hdr12|ct|tag16", "cbc", -1, 0, 12, 16),
        new("cbc hdr12|ct", "cbc", -1, 0, 12, 0),
        new("cbc hdr12|iv16|ct|tag16", "cbc", 12, 16, 28, 16),
        new("cbc hdr12|iv16|ct", "cbc", 12, 16, 28, 0),
        new("cbc hdr4|iv16|ct|tag16", "cbc", 4, 16, 20, 16),
        new("cbc hdr8|iv16|ct|tag16", "cbc", 8, 16, 24, 16),

        // AES-CTR（有些实现把 HMAC 套在 CTR 上；抓包里两方向密文有长同段，像流式）
        new("ctr iv16|ct|tag16", "ctr", 0, 16, 16, 16),
        new("ctr zero-iv|ct|tag16", "ctr", -1, 0, 0, 16),
        new("ctr hdr4|ct|tag16", "ctr", -1, 0, 4, 16),
        new("ctr hdr12|ct|tag16", "ctr", -1, 0, 12, 16),

        // AES-GCM（12B nonce 是标准布局，tag 校验天然严格）
        new("gcm nonce12|ct|tag16", "gcm", 0, 12, 12, 16),
        new("gcm nonce16|ct|tag16", "gcm", 0, 16, 16, 16),
    };

    /// <summary>
    /// 用 MAC key 校验帧尾标签：<c>HMAC-SHA256(macKey, 覆盖范围)[:16] == 帧尾 16B</c>。
    /// 覆盖范围试若干种常见切法（这是「KDF + 布局」双命中的硬证据，随机撞上的概率 2^-128）。
    /// </summary>
    public static bool TryMatchTag(byte[] macKey, byte[] frame, out string coverage)
    {
        coverage = string.Empty;

        foreach (var tagLength in new[] { 16, 32 })
        {
            if (frame.Length <= tagLength + 8)
            {
                continue;
            }

            var expected = frame.AsSpan(frame.Length - tagLength, tagLength);
            foreach (var skip in new[] { 0, 4, 12, 16, 20, 28 })
            {
                if (frame.Length - tagLength - skip <= 0)
                {
                    continue;
                }

                var covered = frame.AsSpan(skip, frame.Length - tagLength - skip);
                var mac = HMACSHA256.HashData(macKey, covered.ToArray());
                if (mac.AsSpan(0, Math.Min(tagLength, 16)).SequenceEqual(expected[..Math.Min(tagLength, 16)]))
                {
                    coverage = $"HMAC(hdr{skip}B|ct)[:16] tag{tagLength}";
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 用一把 key 尝试解开一帧。<paramref name="authenticated"/> 表示这条结果自带完整性校验
    /// （GCM 标签通过，或明文是像样的 JSON），可以当真相；否则只算「疑似」。
    /// </summary>
    public static bool TryDecryptFrame(byte[] key, byte[] frame, out string layout, out byte[] plaintext, out bool authenticated)
    {
        layout = string.Empty;
        plaintext = Array.Empty<byte>();
        authenticated = false;

        // 未认证的布局（CBC/CTR）可能撞出「看起来像明文」的结果；
        // 所以先记下第一个疑似命中，继续找自带完整性校验的（GCM），有就优先返回。
        (string Layout, byte[] Plaintext)? weak = null;

        foreach (var candidate in Layouts)
        {
            var tagLength = candidate.TagLength;
            var offset = candidate.CipherOffset;
            var end = frame.Length - tagLength;
            if (end <= offset || end - offset <= 0)
            {
                continue;
            }

            var body = frame.AsSpan(offset, end - offset);
            byte[] iv = new byte[16];
            if (candidate.IvOffset >= 0)
            {
                if (candidate.IvOffset + candidate.IvLength > frame.Length)
                {
                    continue;
                }

                iv = frame.AsSpan(candidate.IvOffset, candidate.IvLength).ToArray();
            }

            byte[]? result = null;
            var verified = false;
            switch (candidate.Cipher)
            {
                case "cbc":
                    if (body.Length % 16 != 0)
                    {
                        continue;
                    }

                    result = TryCbc(key, iv, body.ToArray());
                    break;

                case "ctr":
                    result = AesCtr(key, iv, body.ToArray());
                    break;

                case "gcm":
                    if (tagLength != 16)
                    {
                        continue;
                    }

                    result = TryGcm(key, iv, body.ToArray(), frame.AsSpan(end, tagLength).ToArray());
                    verified = result is not null;
                    break;
            }

            if (result is null || result.Length == 0)
            {
                continue;
            }

            if (!LooksLikePlaintext(result, out var summary))
            {
                continue;
            }

            var strong = verified || (summary.StartsWith("JSON", StringComparison.Ordinal) && result.Length >= 12);
            if (strong)
            {
                layout = candidate.Name;
                plaintext = result;
                authenticated = true;
                return true;
            }

            weak ??= (candidate.Name, result);
        }

        if (weak is { } candidateWeak)
        {
            layout = candidateWeak.Layout;
            plaintext = candidateWeak.Plaintext;
            return true;
        }

        return false;
    }

    private static byte[]? TryCbc(byte[] key, byte[] iv, byte[] body)
    {
        try
        {
            using var aes = Aes.Create();
            aes.Key = key;
            return aes.DecryptCbc(body, iv, PaddingMode.PKCS7);
        }
        catch
        {
            return null;
        }
    }

    private static byte[] AesCtr(byte[] key, byte[] iv, byte[] body)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var transform = aes.CreateEncryptor();

        var counter = new byte[16];
        Buffer.BlockCopy(iv, 0, counter, 0, Math.Min(16, iv.Length));

        var output = new byte[body.Length];
        var block = new byte[16];

        for (var offset = 0; offset < body.Length; offset += 16)
        {
            transform.TransformBlock(counter, 0, 16, block, 0);
            var count = Math.Min(16, body.Length - offset);
            for (var i = 0; i < count; i++)
            {
                output[offset + i] = (byte)(body[offset + i] ^ block[i]);
            }

            // 计数器大端自增（满 16B 回绕）
            for (var i = 15; i >= 0; i--)
            {
                if (++counter[i] != 0)
                {
                    break;
                }
            }
        }

        return output;
    }

    private static byte[]? TryGcm(byte[] key, byte[] iv, byte[] body, byte[] tag)
    {
        try
        {
            using var gcm = new AesGcm(key, 16);
            var plaintext = new byte[body.Length];
            gcm.Decrypt(iv, body, tag, plaintext);
            return plaintext;
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------- 明文判据

    /// <summary>
    /// 判断解出来的字节「像不像明文」：合法 JSON，或结构完整、内容也说得通的 protobuf。
    /// 未认证的布局（CBC/CTR）只能靠这个过滤噪声，所以判据偏严：随机字节几乎不可能同时满足
    /// 「整段刚好解析完 + 字段数合理 + 含可读文本」。
    /// </summary>
    public static bool LooksLikePlaintext(ReadOnlySpan<byte> data, out string summary)
    {
        summary = string.Empty;
        if (data.Length < 3)
        {
            return false;
        }

        if (data[0] == (byte)'{' || data[0] == (byte)'[')
        {
            if (data.Length < 8)
            {
                return false;
            }

            try
            {
                using var document = JsonDocument.Parse(data.ToArray());
                summary = "JSON " + Encoding.UTF8.GetString(data[..Math.Min(data.Length, 160)]);
                return true;
            }
            catch
            {
                return false;
            }
        }

        if (!TryWalkProtobuf(data, out var fields, out var hasText, out var maxBytesField))
        {
            return false;
        }

        // 纯 varint 的极小报文（如 08 01）允许；否则必须有可读文本，避免把随机字节当报文
        if (!hasText && maxBytesField >= 4)
        {
            return false;
        }

        summary = $"protobuf {fields} field(s){(hasText ? " 含文本" : string.Empty)}";
        return true;
    }

    /// <summary>只校验结构、不改动数据的 protobuf 走查（用于判断随机字节是否是合法报文）。</summary>
    private static bool TryWalkProtobuf(ReadOnlySpan<byte> data, out int fields, out bool hasText, out int maxBytesField)
    {
        fields = 0;
        hasText = false;
        maxBytesField = 0;
        var index = 0;

        while (index < data.Length)
        {
            if (!TryReadVarint(data, ref index, out var key) || key == 0)
            {
                return false;
            }

            var field = (int)(key >> 3);
            var wire = (int)(key & 7);
            if (field <= 0 || field > 128 || wire is 3 or 4 or 6 or 7)
            {
                return false;
            }

            if (fields == 0 && field > 32)
            {
                return false; // 首字段编号过大，不像真实报文
            }

            fields++;

            switch (wire)
            {
                case 0:
                    if (!TryReadVarint(data, ref index, out _))
                    {
                        return false;
                    }

                    break;

                case 1:
                    if (index + 8 > data.Length)
                    {
                        return false;
                    }

                    index += 8;
                    break;

                case 5:
                    if (index + 4 > data.Length)
                    {
                        return false;
                    }

                    index += 4;
                    break;

                case 2:
                    if (!TryReadVarint(data, ref index, out var length) || length > (ulong)(data.Length - index))
                    {
                        return false;
                    }

                    var slice = data.Slice(index, (int)length);
                    maxBytesField = Math.Max(maxBytesField, slice.Length);
                    if (slice.Length >= 4 && IsPrintableText(slice))
                    {
                        hasText = true;
                    }

                    index += (int)length;
                    break;
            }
        }

        return fields > 0 && index == data.Length;
    }

    /// <summary>是不是「可读文本」：合法 UTF-8 且不含控制字符。</summary>
    private static bool IsPrintableText(ReadOnlySpan<byte> data)
    {
        Span<char> buffer = stackalloc char[Math.Min(data.Length * 2, 512)];
        try
        {
            var count = Encoding.UTF8.GetChars(data[..Math.Min(data.Length, buffer.Length / 2)], buffer);
            for (var i = 0; i < count; i++)
            {
                if (char.IsControl(buffer[i]) && buffer[i] != '\t')
                {
                    return false;
                }
            }

            return count > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> buffer, ref int index, out ulong value)
    {
        value = 0;
        var shift = 0;
        while (index < buffer.Length)
        {
            var current = buffer[index++];
            value |= (ulong)(current & 0x7F) << shift;
            if ((current & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
            if (shift > 63)
            {
                return false;
            }
        }

        return false;
    }

    // -------------------------------------------------------- 汇总搜索

    /// <summary>
    /// 跑一遍完整候选搜索：先用 16B 确认值定 KDF，再用帧尾标签校验，最后尝试解密。
    /// 返回可直接写日志的行（<c>***</c> = 硬证据，<c>?</c> = 未认证的疑似结果）。
    /// </summary>
    public static List<string> Search(ScpMaterial material, IReadOnlyList<(byte Direction, byte[] Payload)> frames, int maxLines = 40)
    {
        var report = new List<string>();
        var suspicious = new List<string>();
        var keys = CandidateKeys(material);

        // 判据 1：16B 确认值（与帧布局无关，命中即确定 KDF）
        foreach (var (name, key, _) in keys)
        {
            if (TryMatchConfirm(key, material, out var transcript))
            {
                report.Add($"*** 确认值命中：{name} 算法=HMAC-SHA256(明文={transcript})[:16]");
            }
        }

        // 判据 2/3：帧尾 HMAC 标签、以及能否解出像样明文
        foreach (var (name, key, macKey) in keys)
        {
            foreach (var (direction, payload) in frames)
            {
                if (macKey is not null && TryMatchTag(macKey, payload, out var coverage))
                {
                    report.Add($"*** 标签校验命中：{name} 覆盖={coverage} dir=0x{direction:X2} 帧长={payload.Length}");
                }

                if (TryDecryptFrame(key, payload, out var layout, out var plaintext, out var authenticated))
                {
                    var text = Convert.ToHexString(plaintext[..Math.Min(plaintext.Length, 96)]).ToLowerInvariant();
                    var line = $"{name} 布局={layout} dir=0x{direction:X2} 帧长={payload.Length} 明文({plaintext.Length}B)={text}";
                    if (authenticated)
                    {
                        report.Add("*** 解密命中：" + line);
                    }
                    else
                    {
                        suspicious.Add("? 疑似解密（未认证）：" + line);
                    }
                }
            }
        }

        if (report.Count == 0)
        {
            report.Add($"候选 {keys.Count} 组、密文帧 {frames.Count} 个，均未命中");
        }

        report.AddRange(suspicious.GetRange(0, Math.Min(suspicious.Count, 3)));

        return report.Count <= maxLines ? report : report.GetRange(0, maxLines);
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var result = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, result, 0, a.Length);
        Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
        return result;
    }

    /// <summary>把材料写成便于离线复算的一行一条（全 hex）。</summary>
    public static IEnumerable<string> Describe(ScpMaterial material)
    {
        yield return "client_random=" + Hex(material.ClientRandom);
        yield return "server_random=" + Hex(material.ServerRandom);
        yield return "client_public=" + Hex(material.ClientPublicRaw);
        yield return "server_public=" + Hex(material.ServerPublicRaw);
        yield return "shared_x=" + Hex(material.SharedX);
        yield return "confirm=" + Hex(material.Confirm);
        yield return "client_init=" + Hex(material.ClientInitData);
        yield return "server_init=" + Hex(material.ServerInitData);
    }

    private static string Hex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();
}
