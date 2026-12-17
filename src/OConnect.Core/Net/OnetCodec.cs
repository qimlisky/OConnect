using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace OConnect.Core.Net;

/// <summary>
/// OPPO ONet 数据通道（TCP 10152）的帧编解码。
///
/// 帧格式（用抓包实证：PC 方向 1025B -> 9 帧、手机方向 1091B -> 9 帧，均零剩余）：
///
/// <code>
/// 偏移 0      : 0x40                      帧起始魔数
/// 偏移 1      : dir/flags                 0x30/0x31 = PC，0x34/0x3C/0x3D = 手机
/// 偏移 2..3   : u16 大端 = payload 长度
/// 偏移 4..7   : u32 小端 = flags          每个方向首帧为 0x00000200（即 JSON 里的 "ver":512）
/// 偏移 8..11  : 7B 08 AD 12               固定：protobuf group#15 起点 + varint 2349
/// 偏移 12..   : payload
/// </code>
///
/// payload 是 protobuf：<c>#1 = cmd (varint)</c>、<c>#2 = data (bytes)</c>；
/// 首帧只有 <c>#2</c>（值为 <c>{#1: 变长整数, #2: "active_connection", #3: "com.heytap.accessory"}</c>）。
/// <c>cmd=6</c> 时 <c>#2</c> 是 JSON（<c>op=200~204</c>）；<c>cmd=7</c> 之后整段 payload 变成 AES-GCM 密文。
/// </summary>
public static class OnetCodec
{
    public const byte FrameMagic = 0x40;
    public const int HeaderSize = 12;
    public const uint FirstFrameFlags = 0x00000200;

    /// <summary>cmd 取值（观测到的）。</summary>
    public const int CmdDeviceInfo = 1;
    public const int CmdVersion = 5;
    public const int CmdNegotiate = 6;
    public const int CmdSetIv = 7;

    /// <summary><c>DeviceInfo.#2</c> 的取值，对应反编译 <c>zf.h0</c> 的 <c>ScpPacket.KeyType</c>。</summary>
    public const int ScpKeyTypeEmpty = 0;
    public const int ScpKeyTypeUkey2 = 1;
    public const int ScpKeyTypeOobkey = 2;
    public const int ScpKeyTypeBoth = 3;

    /// <summary>
    /// <c>ScpSyncData.#7</c>（linkType）的取值，对应反编译 <c>zf.x0.c</c>。
    /// 历史上 USB 取值曾被用作免确认兼容路径；当前是否允许见
    /// <see cref="OfficialUsbLinkTypeEnabled"/>，默认按真实链路声明。
    /// </summary>
    public const int ScpLinkTypeP2p = 0;
    public const int ScpLinkTypeWlan = 1;
    public const int ScpLinkTypeCloud = 2;
    public const int ScpLinkTypeUsb = 3;
    public const int ScpLinkTypeSpp = 4;

    /// <summary>
    /// 临时开关：是否允许官方互联把 SCP <c>linkType</c> 声明为 USB。
    /// 2026-12-17 产品口径：USB 只保留给 scrcpy/ADB 调试链路，官方 Onet/DataBus 互联不再伪装 USB。
    /// 旧 USB 协议分支、常量和逆向结论先保留；需要临时恢复时只改这里，不通过常规环境变量开放。
    /// </summary>
    public const bool OfficialUsbLinkTypeEnabled = false;

    /// <summary>
    /// 无感连接下，**已信任设备**的主动拨号是否允许临时声明 <c>linkType=USB(3)</c> 以命中手机免弹分支。
    ///
    /// <para>仅由 AppHost 在「无感模式 + 信任表 deviceId/地址同时命中」时通过
    /// <see cref="OnetChannel.ConnectPeerAsync"/> 的 <c>linkType</c> 参数按次传入；
    /// 未信任/首次连接仍声明 WLAN(1) 走手机正常确认。这是对厂商 USB 兼容分支的复用，
    /// 不是真实 USB 互联（USB/ADB 仅用于 scrcpy）。置 false 可一键关闭该动态策略。</para>
    /// </summary>
    public const bool TrustedPeerUsbLinkTypeEnabled = true;

    /// <summary>
    /// sync（<c>cmd=1</c>）里要声明的 keyType（<c>#2</c>）。
    ///
    /// <para><b>必须是 <c>UKEY2(1)</c></b>：手机 <c>sg/g0.java</c> 对 <c>keyType==2</c> 的对端
    /// 会把 SCP 状态机切到 Oobkey，等我们发 <c>OOBKEY_BUILD(5)</c>；我们发的是
    /// <c>UKEY2_INIT(3)</c>，手机立刻回
    /// <c>msgType not matched: UKEY2_INIT vs OOBKEY_BUILD</c> 并断开
    /// （2026-11-02 20:2x 真机连撞 10 轮，一次都没连上）。</para>
    ///
    /// <para>env <c>OCONNECT_SCP_KEYTYPE</c>：<c>0/1/2/3</c> 强制指定。</para>
    /// </summary>
    public static int SyncKeyType { get; set; } = ResolveInitialSyncKeyType();

    /// <summary>
    /// sync（<c>cmd=1</c>）里要声明的 linkType（<c>#7</c>）。
    ///
    /// <para><b>当前口径（2026-12-17）：</b>官方局域网互联默认按真实 WLAN 类型声明，
    /// 不再为了绕过手机授权而伪装成 USB；USB/ADB 只用于 scrcpy。下方手机侧判定仅保留为协议记录，
    /// 是否临时恢复 USB 由 <see cref="OfficialUsbLinkTypeEnabled"/> 控制。</para>
    ///
    /// <para>历史逆向结论：手机侧的判定顺序（<c>onInteractResult</c> 回调）：</para>
    /// <list type="number">
    ///   <item><c>keyType == 2</c> 且 linkType 不是云端 → 直接 ACCEPT（官方 PC 走这条，要求真 Oobkey）；</item>
    ///   <item>linkType 是 USB → 直接 ACCEPT（不查 keyType、不查 ksc、不查配对表）；</item>
    ///   <item>其余情况拉起 DeviceConnectDialogActivity，挂 20 秒等用户点。</item>
    /// </list>
    ///
    /// <para>历史方案曾因做不了 Oobkey（要 OPPO 云端签发的证书链）而声明 <c>USB(3)</c>
    /// 走第二条：手机无条件 <c>return ACCEPT</c>。该方案目前按产品要求关闭，代码暂不删除。</para>
    ///
    /// <para>env <c>OCONNECT_SCP_LINKTYPE</c> 仅用于诊断；当
    /// <see cref="OfficialUsbLinkTypeEnabled"/> 为 false 时，即使显式传入 <c>3</c> 也会回落到 WLAN。</para>
    /// </summary>
    public static int SyncLinkType { get; set; } = ResolveInitialSyncLinkType();

    private static int ResolveInitialSyncKeyType()
    {
        var raw = Environment.GetEnvironmentVariable("OCONNECT_SCP_KEYTYPE");
        if (int.TryParse(raw, out var forced) && forced >= 0 && forced <= 3)
        {
            return forced;
        }

        // 默认 UKEY2。曾经默认 2(OOBKEY) 想骗手机免弹窗，真机证明办不到：
        // 手机对该值会起真 Oobkey 状态机，见 SyncKeyType 注释。
        return ScpKeyTypeUkey2;
    }

    private static int ResolveInitialSyncLinkType()
    {
        var fallback = OfficialUsbLinkTypeEnabled ? ScpLinkTypeUsb : ScpLinkTypeWlan;
        var raw = Environment.GetEnvironmentVariable("OCONNECT_SCP_LINKTYPE");
        if (int.TryParse(raw, out var forced) && forced >= 0 && forced <= 4)
        {
            if (!OfficialUsbLinkTypeEnabled && forced == ScpLinkTypeUsb)
            {
                return ScpLinkTypeWlan;
            }

            return forced;
        }

        // 关闭伪装 USB 后按真实局域网 TCP 类型声明；普通连接的手机授权由官方流程决定，
        // 无感恢复应走 senseless/已有配对状态，而不是谎报 USB。
        return fallback;
    }

    /// <summary>固定的 4 字节 payload 前缀：protobuf group#15 + varint 2349。</summary>
    private static readonly byte[] EnvelopePrefix = { 0x7B, 0x08, 0xAD, 0x12 };

    /// <summary>一帧。</summary>
    public sealed record Frame(byte Direction, uint Flags, byte[] Payload);

    /// <summary>把一帧编码成字节。</summary>
    public static byte[] Encode(byte direction, uint flags, ReadOnlySpan<byte> payload)
    {
        var buffer = new byte[HeaderSize + payload.Length];
        buffer[0] = FrameMagic;
        buffer[1] = direction;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(2, 2), (ushort)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), flags);
        EnvelopePrefix.CopyTo(buffer, 8);
        payload.CopyTo(buffer.AsSpan(HeaderSize));
        return buffer;
    }

    /// <summary>
    /// 从缓冲区里切出尽可能多的完整帧。<paramref name="consumed"/> 是已消费的字节数，
    /// 不足一帧的尾巴留给下次拼接（TCP 是流，不保证边界）。
    /// </summary>
    public static List<Frame> Decode(ReadOnlySpan<byte> buffer, out int consumed)
    {
        var frames = new List<Frame>();
        var offset = 0;

        while (offset + HeaderSize <= buffer.Length)
        {
            if (buffer[offset] != FrameMagic)
            {
                // 失步：丢弃到下一个魔数，避免整条流报废
                var next = buffer[(offset + 1)..].IndexOf(FrameMagic);
                if (next < 0)
                {
                    offset = buffer.Length;
                    break;
                }

                offset += next + 1;
                continue;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(offset + 2, 2));
            if (offset + HeaderSize + length > buffer.Length)
            {
                break; // 还没收全
            }

            var flags = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 4, 4));
            var payload = buffer.Slice(offset + HeaderSize, length).ToArray();
            frames.Add(new Frame(buffer[offset + 1], flags, payload));
            offset += HeaderSize + length;
        }

        consumed = offset;
        return frames;
    }

    /// <summary>构造 protobuf payload：<c>#1 = cmd</c>、<c>#2 = data</c>（data 为空时省略）。</summary>
    public static byte[] BuildPayload(int cmd, ReadOnlySpan<byte> data)
    {
        var body = new List<byte>(data.Length + 16);
        WriteVarint(body, (1 << 3) | 0);          // field 1, wire type 0
        WriteVarint(body, (ulong)cmd);

        if (!data.IsEmpty)
        {
            WriteVarint(body, (2 << 3) | 2);      // field 2, wire type 2
            WriteVarint(body, (ulong)data.Length);
            body.AddRange(data.ToArray());
        }

        return body.ToArray();
    }

    /// <summary>构造 <c>cmd=6</c> 的 JSON 报文。</summary>
    public static byte[] BuildJsonPayload(int cmd, object payload, JsonSerializerOptions? options = null)
    {
        var json = JsonSerializer.Serialize(payload, options ?? JsonOptions);
        return BuildPayload(cmd, Encoding.UTF8.GetBytes(json));
    }

    /// <summary>
    /// 构造连接建立后的 hello：只有 <c>#2</c>，内容是
    /// <c>{#1: 64位随机数, #2: channel, #3: appId}</c>。
    /// 抓包里两端都发这一帧，谁先连谁先发，对端必须在 5 秒内回同一结构，否则超时断开。
    ///
    /// <para><b>channel 不是常量</b>（反编译 <c>ScpHelloData{1 sequenceNo, 2 channel,
    /// 3 namespace, 4 serviceName}</c> + <c>jg/d.java</c>）：手机侧有 3 种
    /// <c>accept-xxx</c>/<c>open-xxx</c> agent，分别声明
    /// <c>active_connection</c>（常规）、<c>senseless</c>（<b>无感连接</b>）、
    /// <c>identify_pc_pair</c>（PC 配对识别）。回 hello 时必须<b>回显对端用过的 channel</b>，
    /// 否则手机认为应答不匹配（详见 <see cref="DetectHelloChannel"/>）。</para>
    /// </summary>
    public static byte[] BuildHello(ulong sessionId, string appId = "com.heytap.accessory",
        string channel = "active_connection")
    {
        var inner = new List<byte>(48);
        WriteVarint(inner, (1 << 3) | 0);
        WriteVarint(inner, sessionId);
        WriteString(inner, 2, channel);
        WriteString(inner, 3, appId);

        var payload = new List<byte>(inner.Count + 8);
        WriteVarint(payload, (2 << 3) | 2);
        WriteVarint(payload, (ulong)inner.Count);
        payload.AddRange(inner);
        return payload.ToArray();
    }

    /// <summary>
    /// 构造 <c>cmd=1</c> 设备信息（= 官方日志里的 <c>sync req</c>）。
    ///
    /// <para><b>[*] `#2` 是 keyType，不是「角色」。</b>反编译 <c>zf.x0</c> 的字段号：
    /// <c>DEVICENAME=1 / KEYTYPE=2 / CUSTOMDATA=3 / DEVICETYPE=4 / ACTIVETRIGGERMODE=5 /
    /// MODELID=6 / LINKTYPE=7</c>。枚举 <c>zf.h0</c>：<c>EMPTY=0 / UKEY2=1 / OOBKEY=2 / BOTH=3</c>。</para>
    ///
    /// <para>以前按「2=client、3=server」发。被动方向发 3(BOTH) 恰好能过 —— 服务端逻辑
    /// （<c>ws/r.java</c>）是「双方都不是 BOTH 且不相等才报 <c>key type not match</c>」，
    /// 所以我们回 BOTH 时手机直接采用它自己的配置；主动方向发 2(OOBKEY) 就撞上了手机配的
    /// UKEY2，于是被拒（2026-11-01 10:11 真机三次实测）。</para>
    ///
    /// <para><b>历史逆向结论：</b>`#7`（linkType）曾是免弹窗开关；以下手机端判定仅作记录。
    /// 当前 <see cref="OfficialUsbLinkTypeEnabled"/> 为 false，官方互联不再主动声明 USB。</para>
    /// <list type="number">
    ///   <item>对端声明的 keyType 是 2 且 linkType 不是云端 → ACCEPT（要求真 Oobkey，我们做不到）；</item>
    ///   <item>linkType 是 USB → ACCEPT（历史兼容路径，当前默认关闭）；</item>
    ///   <item>否则拉弹窗、最多挂 20 秒等用户点「允许」。</item>
    /// </list>
    /// <para>手机取的是**对端声明的原值**，所以这两个数字完全由我们决定。
    /// 声明 <c>keyType=2</c> 会让手机把 SCP 切到 Oobkey 状态机、
    /// 等 <c>OOBKEY_BUILD</c>，我们发 <c>UKEY2_INIT</c> 就必被拒（2026-11-02 20:2x 连撞 10 轮）。
    /// ⇒ keyType 固定 1；linkType 默认按真实 WLAN 声明，不再用 USB 伪装绕过授权。</para>
    /// </summary>
    public static byte[] BuildDeviceInfo(string name, int port, string modelId,
        int keyType = -1, int activeTriggerMode = 1, int linkType = -1)
    {
        if (keyType < 0)
        {
            keyType = SyncKeyType;
        }

        if (linkType < 0)
        {
            linkType = SyncLinkType;
        }

        var data = new List<byte>(64);
        WriteString(data, 1, name);
        WriteVarint(data, (2 << 3) | 0);
        WriteVarint(data, (ulong)keyType);

        // #3 = { #1: port }
        var portMsg = new List<byte>(8);
        WriteVarint(portMsg, (1 << 3) | 0);
        WriteVarint(portMsg, (ulong)port);
        WriteVarint(data, (3 << 3) | 2);
        WriteVarint(data, (ulong)portMsg.Count);
        data.AddRange(portMsg);

        WriteVarint(data, (4 << 3) | 0);
        WriteVarint(data, 6); // 6 = Windows PC（手机是 8）

        WriteVarint(data, (5 << 3) | 0);
        WriteVarint(data, (ulong)activeTriggerMode);

        WriteString(data, 6, modelId);

        // #7 = linkType。手机 onInteractResult 见到 USB 无条件 ACCEPT（不弹窗）。
        WriteVarint(data, (7 << 3) | 0);
        WriteVarint(data, (ulong)linkType);

        return BuildPayload(CmdDeviceInfo, data.ToArray());
    }

    /// <summary>
    /// 解析 hello 帧里的 <c>#1</c>（会话/消息序号）。
    ///
    /// 实测：抓包里 PC 发 <c>08 d9 af ec b9 …</c>，手机回 <c>08 da af ec b9 …</c>，
    /// 只差最低字节 —— 对端要回「收到的值 + 1」，回随机数会被当成无效而超时。
    /// </summary>
    public static bool TryParseHello(ReadOnlySpan<byte> payload, out ulong sessionId)
        => TryParseHello(payload, out sessionId, out _);

    /// <summary>
    /// 解析 hello 的序号 + <c>channel</c>（<c>ScpHelloData.#2</c>）。
    ///
    /// <para><b>channel 有 3 种</b>（反编译 <c>jg/d.java</c>）：<c>active_connection</c>（常规 agent）、
    /// <c>senseless</c>（<b>无感连接</b>，手机自己发起的自动连接）、<c>identify_pc_pair</c>（PC 配对识别）。
    /// 以前这里硬写 <c>"active_connection"</c>，手机走无感连接时 hello 解析直接失败 ——
    /// 上层于是当它「不是 hello」丢掉，手机等 5 秒断开，这正是「无感/自动连接连不上」的一个死点。</para>
    /// </summary>
    public static bool TryParseHello(ReadOnlySpan<byte> payload, out ulong sessionId, out string? channel)
    {
        sessionId = 0;
        channel = null;

        // 外层：field 2 (bytes) -> inner
        var index = 0;
        ReadOnlySpan<byte> inner = default;

        while (index < payload.Length)
        {
            if (!TryReadVarint(payload, ref index, out var key))
            {
                return false;
            }

            var field = (int)(key >> 3);
            var wire = (int)(key & 0x7);

            if (wire != 2)
            {
                return false;
            }

            if (!TryReadVarint(payload, ref index, out var length) || index + (int)length > payload.Length)
            {
                return false;
            }

            if (field == 2)
            {
                inner = payload.Slice(index, (int)length);
            }

            index += (int)length;
        }

        if (inner.IsEmpty)
        {
            return false;
        }

        // 内层：field 1 = varint 序号；field 2 = channel 字符串（3 种取值之一）
        var pos = 0;
        string? foundChannel = null;

        while (pos < inner.Length)
        {
            if (!TryReadVarint(inner, ref pos, out var key))
            {
                return false;
            }

            var field = (int)(key >> 3);
            var wire = (int)(key & 0x7);

            if (wire == 0)
            {
                if (!TryReadVarint(inner, ref pos, out var value))
                {
                    return false;
                }

                if (field == 1)
                {
                    sessionId = value;
                }
            }
            else if (wire == 2)
            {
                if (!TryReadVarint(inner, ref pos, out var length) || pos + (int)length > inner.Length)
                {
                    return false;
                }

                if (field == 2)
                {
                    foundChannel = Encoding.UTF8.GetString(inner.Slice(pos, (int)length));
                }

                pos += (int)length;
            }
            else
            {
                return false;
            }
        }

        // channel 必须是已知的 3 种之一（不是就说明这不是 hello 帧，别硬当 hello 回）。
        if (!IsKnownHelloChannel(foundChannel) || sessionId == 0)
        {
            return false;
        }

        channel = foundChannel;
        return true;
    }

    /// <summary>
    /// 是否是已知的 hello <c>channel</c>。
    /// 三条来源：反编译 <c>jg/d.java</c> 的三个 <c>ConnectionServiceAgent</c> ——
    /// <c>active_connection</c> / <c>senseless</c> / <c>identify_pc_pair</c>。
    /// </summary>
    public static bool IsKnownHelloChannel(string? channel) => channel is
        "active_connection" or "senseless" or "identify_pc_pair";

    /// <summary>
    /// 兜底识别：protobuf 里 channel 是明文 ASCII，字节里直接找子串即可
    /// （上面的 TryParseHello 解析失败时用）。
    /// </summary>
    public static string? DetectHelloChannel(string text)
    {
        if (text.Contains("identify_pc_pair", StringComparison.Ordinal)) return "identify_pc_pair";
        if (text.Contains("senseless", StringComparison.Ordinal)) return "senseless";
        if (text.Contains("active_connection", StringComparison.Ordinal)) return "active_connection";
        return null;
    }

    private static void WriteString(List<byte> buffer, int field, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteVarint(buffer, (ulong)((field << 3) | 2));
        WriteVarint(buffer, (ulong)bytes.Length);
        buffer.AddRange(bytes);
    }

    private static void WriteBytes(List<byte> buffer, int field, ReadOnlySpan<byte> value)
    {
        WriteVarint(buffer, (ulong)((field << 3) | 2));
        WriteVarint(buffer, (ulong)value.Length);
        buffer.AddRange(value.ToArray());
    }

    /// <summary>SCP 协商的密码套件（抓包原文）。</summary>
    public const string ScpSuite = "AES_256_CBC-HMAC_SHA256";

    /// <summary>
    /// 解析 <c>cmd=3</c> 的 ClientInit：
    /// <code>
    /// data = { #1=2, #2 = body }
    /// body = { #1=1, #2=32B 随机数, #3={ #1=100, #2=64B 承诺值 }, #4="AES_256_CBC-HMAC_SHA256" }
    /// </code>
    ///
    /// [*] **`#3.#2` 那 64B 不是公钥**（它不在 P-256 曲线上），是 UKEY2 里对握手密码套件的承诺值（SHA-512）。
    /// 之前把它当公钥去导入，才触发了 `PlatformNotSupportedException: The specified curve 'nistP256' ...
    /// are not valid for this platform` —— 真正的原因是「点不合法」，不是平台不支持曲线。
    /// 手机真正的临时公钥在 ClientFinish 里（见 <see cref="TryParseScpClientFinish"/>）。
    /// </summary>
    public static bool TryParseScpClientInit(ReadOnlySpan<byte> data, out byte[] random, out byte[] commitment, out string suite)
    {
        random = Array.Empty<byte>();
        commitment = Array.Empty<byte>();
        suite = ScpSuite;

        // data = { #1=2(或 3), #2 = body }
        if (!TryReadBytesField(data, 2, out var body))
        {
            return false;
        }

        if (!TryReadBytesField(body, 2, out var randomSpan) || randomSpan.Length != 32)
        {
            return false;
        }

        random = randomSpan.ToArray();

        if (TryReadBytesField(body, 3, out var cipherBlock) && TryReadBytesField(cipherBlock, 2, out var commitmentSpan))
        {
            commitment = commitmentSpan.ToArray();
        }

        if (TryReadBytesField(body, 4, out var suiteSpan))
        {
            suite = Encoding.UTF8.GetString(suiteSpan);
        }

        return true;
    }

    /// <summary>
    /// 解析 <c>cmd=4</c> 的 ClientFinish：
    /// <code>
    /// data  = { #1=4, #2 = body }
    /// body  = { #1 = { #1=1, #2 = { #1=X, #2=Y } }, #2 = 16B ivSpec }
    /// </code>
    /// X/Y 是「大端整数，最高位为 1 时补 0x00」的编码，可能 32B 也可能 33B；
    /// 这里统一规范化成 64B 裸 X‖Y，方便直接当公钥点。
    /// [*] body 的 <c>#2</c>（原先误称"确认值"）经实测就是通道 AES-GCM 的 <b>ivSpec</b>，nonce = 其前 12B。
    /// </summary>
    public static bool TryParseScpClientFinish(ReadOnlySpan<byte> data, out byte[] publicKeyRaw, out byte[] ivSpec)
    {
        publicKeyRaw = Array.Empty<byte>();
        ivSpec = Array.Empty<byte>();

        if (!TryReadBytesField(data, 2, out var body))
        {
            return false;
        }

        if (!TryReadBytesField(body, 1, out var keyMessage))
        {
            return false;
        }

        if (!TryReadBytesField(keyMessage, 2, out var point))
        {
            return false;
        }

        if (!TryReadBytesField(point, 1, out var x) || !TryReadBytesField(point, 2, out var y))
        {
            return false;
        }

        if (!P256.TryNormalizeCoordinate(x, out var normalizedX) || !P256.TryNormalizeCoordinate(y, out var normalizedY))
        {
            return false;
        }

        var raw = new byte[64];
        Buffer.BlockCopy(normalizedX, 0, raw, 0, 32);
        Buffer.BlockCopy(normalizedY, 0, raw, 32, 32);
        publicKeyRaw = raw;

        if (TryReadBytesField(body, 2, out var iv))
        {
            ivSpec = iv.ToArray();
        }

        return true;
    }

    /// <summary>
    /// 通道里的第一条业务报文（`ScpWrapData` msgType=2，data 是 `ScpSyncSecure`）：
    /// <code>
    ///   ScpWrapData   { msgType=1, data=2 }
    ///   ScpSyncSecure { deviceId=1, ksc=2(16B), kscAlias=3(6B) }
    /// </code>
    /// <c>ksc</c> 是**本端自己的**配对密钥、<c>kscAlias</c> 是它的别名（对端会存下来，重连时比对）。
    /// 之前误把对端的 ksc 原样回显，手机会报 `Alias is duplicate` 并卡在配对，见 2026-10-27 实测。
    /// </summary>
    public sealed record ScpSyncSecure(string DeviceId, byte[] Ksc, byte[] KscAlias);

    /// <summary>解析上面那条 SyncSecure 明文（ScpWrapData 外层 + ScpSyncSecure 内层）。</summary>
    public static bool TryParseScpSyncSecure(ReadOnlySpan<byte> plaintext, out ScpSyncSecure value)
    {
        value = null!;

        if (!TryReadVarintField(plaintext, 1, out var type) || type != 2)
        {
            return false;
        }

        if (!TryReadBytesField(plaintext, 2, out var body))
        {
            return false;
        }

        if (!TryReadBytesField(body, 1, out var id) || id.Length == 0 || id.Length > 32)
        {
            return false;
        }

        if (!TryReadBytesField(body, 2, out var ksc) || ksc.Length != 16)
        {
            return false;
        }

        if (!TryReadBytesField(body, 3, out var alias) || alias.Length != 6)
        {
            return false;
        }

        value = new ScpSyncSecure(Encoding.ASCII.GetString(id), ksc.ToArray(), alias.ToArray());
        return true;
    }

    /// <summary>构造回给手机的 SyncSecure：<c>{ msgType=2, data={ deviceId, ksc, kscAlias } }</c>。</summary>
    public static byte[] BuildScpSyncSecure(string deviceId, ReadOnlySpan<byte> ksc, ReadOnlySpan<byte> kscAlias)
    {
        var body = new List<byte>(64);
        WriteString(body, 1, deviceId);
        WriteBytes(body, 2, ksc);
        WriteBytes(body, 3, kscAlias);

        var message = new List<byte>(body.Count + 8);
        WriteVarint(message, (1 << 3) | 0);
        WriteVarint(message, 2);
        WriteBytes(message, 2, body.ToArray());
        return message.ToArray();
    }

    /// <summary>
    /// 读 <c>cmd=1</c> 里对端声明的 <c>keyType</c>（<c>DeviceInfo.#2</c>，外层 <c>#2</c> 是 DeviceInfo）。
    ///
    /// <para>只用来打日志：手机配置的是 UKEY2 还是 OOBKEY，决定我们对端会不会判
    /// <c>key type not match</c>。解析失败返回 <c>false</c>，调用方不要当错误处理。</para>
    /// </summary>
    public static bool TryParseDeviceInfoKeyType(ReadOnlySpan<byte> data, out int keyType)
    {
        keyType = -1;

        if (!TryReadBytesField(data, 2, out var info))
        {
            // 有些版本会把 DeviceInfo 直接放在顶层，兼容一下
            info = data.ToArray();
        }

        if (!TryReadVarintField(info, 2, out var kt))
        {
            return false;
        }

        keyType = (int)kt;
        return true;
    }

    /// <summary>
    /// 读 <c>cmd=1</c> 设备信息里的名称（<c>DeviceInfo.#1</c>）和型号标识（<c>#6</c>）。
    /// 解析失败或字段不存在时对应输出为空字符串；这是对端自报信息，只用于首次确认展示。
    /// </summary>
    public static bool TryParseDeviceIdentity(ReadOnlySpan<byte> data, out string name, out string modelId)
    {
        name = string.Empty;
        modelId = string.Empty;

        var info = TryReadBytesField(data, 2, out var nested) ? nested : data.ToArray();
        var hasName = TryReadBytesField(info, 1, out var nameBytes);
        var hasModel = TryReadBytesField(info, 6, out var modelBytes);

        if (!hasName && !hasModel)
        {
            return false;
        }

        if (hasName)
        {
            name = CleanDeviceText(Encoding.UTF8.GetString(nameBytes));
        }

        if (hasModel)
        {
            modelId = CleanDeviceText(Encoding.UTF8.GetString(modelBytes));
        }

        return name.Length > 0 || modelId.Length > 0;
    }

    private static string CleanDeviceText(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var cleaned = value.Trim();
        if (cleaned.Length > 80)
        {
            cleaned = cleaned[..80];
        }

        return cleaned;
    }

    /// <summary>读出某一层 protobuf 里指定编号的 length-delimited 字段（wire type 2）。</summary>
    public static bool TryReadBytesField(ReadOnlySpan<byte> message, int fieldNumber, out byte[] value)
    {
        value = Array.Empty<byte>();
        var index = 0;

        while (index < message.Length)
        {
            if (!TryReadVarint(message, ref index, out var key))
            {
                return false;
            }

            var field = (int)(key >> 3);
            var wire = (int)(key & 7);

            if (wire == 0)
            {
                if (!TryReadVarint(message, ref index, out _))
                {
                    return false;
                }

                continue;
            }

            if (wire != 2)
            {
                return false;
            }

            if (!TryReadVarint(message, ref index, out var length) || length > (ulong)(message.Length - index))
            {
                return false;
            }

            if (field == fieldNumber)
            {
                value = message.Slice(index, (int)length).ToArray();
                return true;
            }

            index += (int)length;
        }

        return false;
    }

    /// <summary>读出某一层 protobuf 里指定编号的 varint 字段。</summary>
    public static bool TryReadVarintField(ReadOnlySpan<byte> message, int fieldNumber, out ulong value)
    {
        value = 0;
        var index = 0;

        while (index < message.Length)
        {
            if (!TryReadVarint(message, ref index, out var key))
            {
                return false;
            }

            var field = (int)(key >> 3);
            var wire = (int)(key & 7);

            if (wire == 0)
            {
                if (!TryReadVarint(message, ref index, out var current))
                {
                    return false;
                }

                if (field == fieldNumber)
                {
                    value = current;
                    return true;
                }

                continue;
            }

            if (wire != 2)
            {
                return false;
            }

            if (!TryReadVarint(message, ref index, out var length) || length > (ulong)(message.Length - index))
            {
                return false;
            }

            index += (int)length;
        }

        return false;
    }

    /// <summary>
    /// 构造 <c>cmd=3</c> 的 ServerInit 的 <c>data</c> 部分（对照 `re/SPEC/13` 抓包）：
    /// <code>
    /// #1 = 3
    /// #2 = { #1=1, #2=32B 随机数, #3=100,
    ///        #4={ #1=1, #2={ #1=32B X, #2=33B Y(前导 0) } },
    ///        #5="AES_256_CBC-HMAC_SHA256" }
    /// </code>
    /// </summary>
    public static byte[] BuildScpServerInitData(ReadOnlySpan<byte> random32, ReadOnlySpan<byte> pubX, ReadOnlySpan<byte> pubY)
    {
        var point = new List<byte>(80);
        WriteBytes(point, 1, pubX);
        WriteBytes(point, 2, pubY);

        var pubMsg = new List<byte>(point.Count + 16);
        WriteVarint(pubMsg, (1 << 3) | 0);
        WriteVarint(pubMsg, 1);
        WriteBytes(pubMsg, 2, point.ToArray());

        // body = { #1=1, #2=32B 随机数, #3=100, #4={公钥消息}, #5=套件 }
        var body = new List<byte>(192);
        WriteVarint(body, (1 << 3) | 0);
        WriteVarint(body, 1);
        WriteBytes(body, 2, random32);
        WriteVarint(body, (3 << 3) | 0);
        WriteVarint(body, 100);
        WriteBytes(body, 4, pubMsg.ToArray());
        WriteString(body, 5, ScpSuite);

        // data = { #1=3, #2=body }  <- 这层不能省，抓包里客户端是 #1=2、服务端是 #1=3
        var data = new List<byte>(body.Count + 16);
        WriteVarint(data, (1 << 3) | 0);
        WriteVarint(data, 3);
        WriteBytes(data, 2, body.ToArray());
        return data.ToArray();
    }

    /// <summary>构造完整的 <c>cmd=3</c> ServerInit（带 <c>#1=cmd</c> 信封）。</summary>
    public static byte[] BuildScpServerInit(ReadOnlySpan<byte> random32, ReadOnlySpan<byte> pubX, ReadOnlySpan<byte> pubY)
    {
        return BuildPayload(3, BuildScpServerInitData(random32, pubX, pubY));
    }

    /// <summary>
    /// 构造 <c>cmd=3</c> 的 **ClientInit** <c>data</c>（我们主动拨号时由我们发；逐字节对照手机实发 135B）：
    /// <code>
    /// data = { #1=2, #2 = body }          &lt;- 客户端是 2、服务端是 3
    /// body = { #1=1, #2=32B 随机数,
    ///          #3 = { #1=100, #2=64B 承诺值 },
    ///          #4="AES_256_CBC-HMAC_SHA256" }
    /// </code>
    /// [*] 承诺值 = <c>SHA-512(ClientFinish 的 data 字节)</c>。这条已用两轮真机的
    ///   `SCP ClientInit：随机数/承诺值` + `cmd=4 hex=` 离线验过（2026-11-01），
    ///   所以承诺值**必须**对「先构造好、稍后原样发出的 ClientFinish data」取哈希。
    /// </summary>
    public static byte[] BuildScpClientInitData(ReadOnlySpan<byte> random32, ReadOnlySpan<byte> commitment64)
    {
        var cipherBlock = new List<byte>(80);
        WriteVarint(cipherBlock, (1 << 3) | 0);
        WriteVarint(cipherBlock, 100);
        WriteBytes(cipherBlock, 2, commitment64);

        var body = new List<byte>(128);
        WriteVarint(body, (1 << 3) | 0);
        WriteVarint(body, 1);
        WriteBytes(body, 2, random32);
        WriteBytes(body, 3, cipherBlock.ToArray());
        WriteString(body, 4, ScpSuite);

        var data = new List<byte>(body.Count + 8);
        WriteVarint(data, (1 << 3) | 0);
        WriteVarint(data, 2);
        WriteBytes(data, 2, body.ToArray());
        return data.ToArray();
    }

    /// <summary>
    /// 构造 <c>cmd=4</c> 的 **ClientFinish** <c>data</c>（客户端发；对照手机实发 96B）：
    /// <code>
    /// data = { #1=4, #2 = body }
    /// body = { #1 = { #1=1, #2={ #1=X, #2=Y } }, #2 = 16B ivSpec }
    /// </code>
    /// 承诺值就是对这里返回的整段字节取 SHA-512（见 <see cref="BuildScpClientInitData"/>）。
    /// </summary>
    public static byte[] BuildScpClientFinishData(ReadOnlySpan<byte> pubX, ReadOnlySpan<byte> pubY, ReadOnlySpan<byte> ivSpec16)
    {
        var point = new List<byte>(80);
        WriteBytes(point, 1, pubX);
        WriteBytes(point, 2, pubY);

        var keyMessage = new List<byte>(point.Count + 8);
        WriteVarint(keyMessage, (1 << 3) | 0);
        WriteVarint(keyMessage, 1);
        WriteBytes(keyMessage, 2, point.ToArray());

        var body = new List<byte>(128);
        WriteBytes(body, 1, keyMessage.ToArray());
        WriteBytes(body, 2, ivSpec16);

        var data = new List<byte>(body.Count + 8);
        WriteVarint(data, (1 << 3) | 0);
        WriteVarint(data, 4);
        WriteBytes(data, 2, body.ToArray());
        return data.ToArray();
    }

    /// <summary>
    /// 解析 <c>cmd=3</c> 的 **ServerInit**（我们主动拨号时对端回的那条）：
    /// <code>
    /// data = { #1=3, #2 = body }
    /// body = { #1=1, #2=32B 随机数, #3=100,
    ///          #4={ #1=1, #2={ #1=X, #2=Y } }, #5="AES_256_CBC-HMAC_SHA256" }
    /// </code>
    /// X/Y 是「大端整数，最高位为 1 时补 0x00」，统一规范化成不带前导 0 的形式。
    /// </summary>
    public static bool TryParseScpServerInit(ReadOnlySpan<byte> data, out byte[] random, out byte[] pubX, out byte[] pubY, out string suite)
    {
        random = Array.Empty<byte>();
        pubX = Array.Empty<byte>();
        pubY = Array.Empty<byte>();
        suite = ScpSuite;

        if (!TryReadBytesField(data, 2, out var body))
        {
            return false;
        }

        if (!TryReadBytesField(body, 2, out var randomSpan) || randomSpan.Length != 32)
        {
            return false;
        }

        random = randomSpan.ToArray();

        if (!TryReadBytesField(body, 4, out var pubMsg) || !TryReadBytesField(pubMsg, 2, out var point))
        {
            return false;
        }

        if (!TryReadBytesField(point, 1, out var x) || !TryReadBytesField(point, 2, out var y))
        {
            return false;
        }

        if (!P256.TryNormalizeCoordinate(x, out pubX) || !P256.TryNormalizeCoordinate(y, out pubY))
        {
            return false;
        }

        if (TryReadBytesField(body, 5, out var suiteSpan))
        {
            suite = Encoding.UTF8.GetString(suiteSpan);
        }

        return true;
    }

    /// <summary>解析 payload 的 <c>#1 cmd</c> 与 <c>#2 data</c>；失败返回 false。</summary>
    public static bool TryParsePayload(ReadOnlySpan<byte> payload, out int cmd, out byte[] data)
    {
        cmd = 0;
        data = Array.Empty<byte>();

        var index = 0;
        while (index < payload.Length)
        {
            if (!TryReadVarint(payload, ref index, out var key))
            {
                return false;
            }

            var field = (int)(key >> 3);
            var wire = (int)(key & 0x7);

            if (wire == 0)
            {
                if (!TryReadVarint(payload, ref index, out var value))
                {
                    return false;
                }

                if (field == 1)
                {
                    cmd = (int)value;
                }
            }
            else if (wire == 2)
            {
                if (!TryReadVarint(payload, ref index, out var length) || index + (int)length > payload.Length)
                {
                    return false;
                }

                if (field == 2)
                {
                    data = payload.Slice(index, (int)length).ToArray();
                }

                index += (int)length;
            }
            else
            {
                return false; // 该层只期望 varint / bytes
            }
        }

        return cmd != 0;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static void WriteVarint(List<byte> buffer, ulong value)
    {
        while (value >= 0x80)
        {
            buffer.Add((byte)(value | 0x80));
            value >>= 7;
        }

        buffer.Add((byte)value);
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
}
