using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OHelper.Core.Cast;
using OHelper.Core.Infrastructure;

namespace OHelper.Core.Net;

/// <summary>
/// ONet 数据通道（TCP 10152）的最小实现：先只负责"接住手机"。
///
/// 现在做的事：
///   - 监听 10152，接受手机或对端的连接；
///   - 用 <see cref="OnetCodec"/> 流式切帧，把方向、长度、cmd、payload 打进日志；
///   - 丢掉连接时记录原因。
///
/// 还没做（等 HKDF 参数确认后补）：op=200~204 的握手、cmd=7 之后的 AES-GCM 收发。
/// 提前接住连接的价值：能看到手机主动发来的第一帧到底是什么，验证握手顺序。
/// </summary>
public sealed class OnetChannel : IDisposable
{
    /// <summary>SCP/ONet 的默认监听端口。</summary>
    public const int DefaultPort = 10152;

    /// <summary>反向探测端口（<c>CloudProbeConnection</c>：连上即通过，不收发应用层数据）。</summary>
    public const int ProbePort = 10153;

    private readonly LogService _log;
    private readonly PeerKscStore _kscStore;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    /// <summary>
    /// 本实例当前活着的 TCP 连接（accept 进来的 + 我们主动拨出去的）。
    ///
    /// 只为一件事存在：<see cref="DropPeerConnections"/> —— 投屏收尾时**真的把 DataBus 链路断掉**。
    /// 手机端结束「投屏中」的判据是「PC 那条 DataBus 还在不在」，不是我们发的那条
    /// <c>screen_cast_disconnect</c>（2026-11-05 20:07 / 20:10 两次对照实证，见方法注释）。
    /// </summary>
    private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();

    /// <summary>单实例并发连接上限（正常手机主通道 + DataBus + 偶发重试远低于此值，仅防局域网连接洪泛）。</summary>
    private const int MaxConcurrentClients = 64;

    /// <summary>
    /// 未认证入站连接的总槽位上限。已认证会话不占这些槽，最多 12 条未认证连接也就无法占满 64 条总连接；
    /// 到上限时回收最早一条未认证连接，保证手机的新连接永远能进来。
    /// </summary>
    private const int MaxPreAuthClients = 12;

    /// <summary>同一来源 IP 同时允许的未认证入站连接数（正常手机主通道/重连远低于此值）。</summary>
    private const int MaxPreAuthPerIp = 2;

    /// <summary>入站连接完成首轮握手（ONet 首帧或 DataBus 首包）的最长时间。</summary>
    private static readonly TimeSpan InboundHandshakeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>尚未完成首轮握手的入站连接；超时后强制关闭。</summary>
    private readonly ConcurrentDictionary<TcpClient, byte> _inboundHandshakes = new();

    /// <summary>未认证入站连接登记（只含尚未通过 SCP/AF 校验的连接；认证成功或断开即移出）。</summary>
    private sealed class PreAuthSlot
    {
        public string PeerIp = string.Empty;
        public long AcceptedTicks;
    }

    private readonly object _preAuthLock = new();
    private readonly Dictionary<TcpClient, PreAuthSlot> _preAuthClients = new();
    private readonly Dictionary<string, int> _preAuthByIp = new(StringComparer.OrdinalIgnoreCase);

    private long _lastConnectionLimitLogTicks;
    private long _lastHandshakeTimeoutLogTicks;
    private long _lastPreAuthLimitLogTicks;

    /// <summary>
    /// 每条连接自己的 SCP/ONet 握手状态。
    /// <para>以前这些字段全挂在实例上，未认证连接只要连进来就能覆盖正在正常握手的手机状态；
    /// 现在按连接隔离，未认证连接之间、未认证与已认证会话之间互不影响。</para>
    /// </summary>
    private sealed class ScpSessionState
    {
        public string PeerIp = string.Empty;
        public byte MyDirection = 0x34;
        public bool ClientMode;
        public int OutgoingLinkType = -1;
        public string? PeerDeviceId;
        public string? PeerDeviceName;
        public string? PeerModelId;
        public bool Trusted;
        public bool CountedAsTrusted;
        public int HelloReplied;
        public int PeerHelloSeen;
        public int SyncSent;
        public int ClientInitSent;
        public int ClientSecureSent;
        public int PeerWasPaired;
        public int UnknownPlainLogs;
        public byte[]? ClientFinishData;
        public int ScpResponded;
        public byte[]? ScpPrivate;
        public byte[] ScpServerPublicX = Array.Empty<byte>();
        public byte[] ScpServerPublicY = Array.Empty<byte>();
        public byte[]? ScpClientRandom;
        public byte[]? ScpClientPublic;
        public byte[]? ScpServerRandom;
        public byte[]? ScpClientInitData;
        public byte[]? ScpServerInitData;
        public ScpCrypto.ScpMaterial? ScpMaterial;
        public readonly List<(byte Direction, byte[] Payload)> ScpCipherFrames = new();
        public byte[]? ScpIvSpec;
        public byte[]? ScpChannelKey;
        public bool ScpSolved;

        public int EffectiveLinkType => OutgoingLinkType >= 0 ? OutgoingLinkType : OnetCodec.SyncLinkType;
        public byte CipherDirection => (byte)(MyDirection | 0x08);
        public byte InteractDirection => (byte)(CipherDirection | 0x01);

        /// <summary>收到本轮第一条 ONet 帧时复位握手状态；保留端点、方向、主动拨号的角色与 deviceId。</summary>
        public void ResetHandshake()
        {
            if (ScpPrivate is not null)
            {
                Array.Clear(ScpPrivate);
            }

            HelloReplied = 0;
            ScpResponded = 0;
            ScpPrivate = null;
            ScpServerPublicX = Array.Empty<byte>();
            ScpServerPublicY = Array.Empty<byte>();
            ScpClientRandom = null;
            ScpClientPublic = null;
            ScpServerRandom = null;
            ScpServerInitData = null;
            ScpMaterial = null;
            ScpIvSpec = null;
            ScpChannelKey = null;
            ScpCipherFrames.Clear();
            ScpSolved = false;

            PeerHelloSeen = 0;
            SyncSent = 0;
            ClientInitSent = 0;
            ClientSecureSent = 0;
            PeerWasPaired = 0;
            UnknownPlainLogs = 0;
            ClientFinishData = null;
            PeerDeviceName = null;
            PeerModelId = null;
        }
    }

    /// <summary>
    /// 用户显式断开过的对端（归一化 IP）。在名单里时**拒收它主动连进来**：
    /// 无感连接下手机每 ~20s 就会自己拨回来，只断 TCP 不拒收，「断开」撑不过一轮广播。
    /// 由 App 层在用户点「断开」时 <see cref="RefusePeer"/>，点「连接」时 <see cref="AllowPeer"/>。
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _refusedPeers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>拒收日志每台只报一次 Info，之后降 Debug（手机会反复重试）。</summary>
    private readonly ConcurrentDictionary<string, byte> _refuseLogged = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>拒收这个对端主动连入（用户断开后调用）。已建立的连接要另用 <see cref="DropPeerConnections"/>。</summary>
    public void RefusePeer(string address)
    {
        var ip = PeerAddress.Normalize(address);
        if (ip.Length == 0)
        {
            return;
        }

        _refusedPeers[ip] = 0;
        _refuseLogged.TryRemove(ip, out _);
        _log.Info("ONet", $"{Port}：已拒收 {ip} 的主动连入（用户断开；点「连接」恢复）");
    }

    /// <summary>恢复这个对端的连入许可（用户点「连接」时调用）。</summary>
    public void AllowPeer(string address)
    {
        var ip = PeerAddress.Normalize(address);
        if (ip.Length > 0 && _refusedPeers.TryRemove(ip, out _))
        {
            _log.Info("ONet", $"{Port}：恢复 {ip} 的连入许可");
        }
    }

    /// <summary>
    /// **开镜闸门**（2026-11-05 20:5x 定案）。由 App 层注入，返回「本轮是否允许投屏」。
    /// <c>null</c> = 不启用（旧行为：连上就发 rsp）。
    ///
    /// <para>[!!!] 为什么必须放在 <c>rsp_odmf_key</c> 的出口上：手机
    /// <c>CastSceneManager.handleReceiveData</c> 一收到 rsp 就无条件 <c>startCast</c>，
    /// 放在视频帧层的 <c>CanShowFrames</c> 永远晚一步。20:34 实证：DataBus 建立后手机发的
    /// 2305→3107B 加密上行流与「用户点投屏」毫无关系（投屏进行中照样发），我们却按帧长
    /// 判成真请求、基线落地就补发 rsp ⇒ 连接后 1.6s 自己开镜、关窗重连后再开，连开 7 轮。</para>
    /// </summary>
    public Func<string, bool>? CastPermitted { get; set; }

    /// <summary>
    /// 入站配对确认：对端（手机）主动连进来并发送 SyncSecure 时、在回发 KSC 之前调用。
    /// 未设置时按拒绝处理。这样同网段的陌生设备不能只靠完成 SCP 握手就拿到 KSC 进而通过 AF 认证。
    /// </summary>
    public Func<InboundApprovalContext, Task<bool>>? InboundDeviceApproval { get; set; }

    /// <summary>首次入站确认需要展示的对端信息；名称和型号均为对端自报，只能辅助用户核对。</summary>
    public sealed record InboundApprovalContext(
        string DeviceId,
        string Address,
        string? DeviceName,
        string? ModelId);

    /// <summary>手机**主动拨入**的一条新连接（不是我们自动拨号）。App 层据此发一次投屏许可。</summary>
    public event Action<string>? PhoneInitiatedConnect;

    /// <summary>上行里出现 <c>phone_start_mirror</c> 明文（手机端「用户点投屏」的正式通知）。</summary>
    public event Action<string>? PhoneStartMirrorSeen;

    /// <summary>
    /// 上行里出现**任意**一个投屏意图字段，参数是 <c>(字段名, peer)</c>。
    ///
    /// <para>[!] 2026-11-19 用户实测指出：只盯 <c>phone_start_mirror</c> 是不准的。
    /// 手机侧真正开启一路投屏有好几个入口（反编译 <c>ConstantsKt.java</c>，topic 为
    /// <c>Oplus_Cast</c> / <c>Oplus_MacConnect</c>）：</para>
    /// <list type="bullet">
    /// <item><c>phone_start_mirror</c>（值 <c>{"phoneStartMirror":true,"phoneCastMode":"0"}</c>，
    ///       MacSceneManager.sendPhoneStartMirrorDbs:1470）—— 手机「我要投屏了」的播报；</item>
    /// <item><c>mirage_start</c>（DATABUS_MESSAGE_KEY_START_MIRAGE_COMMAND）—— 真正的开镜命令；</item>
    /// <item><c>oplus_cast_status</c>（值 1 = OPLUS_CAST_START）—— OCast 通道的状态位；</item>
    /// <item><c>screen_record_authorize</c> —— 录屏授权（投屏前的授权流程）；</item>
    /// <item><c>req_odmf_key</c> —— 手机索要 ODMF 取流钥匙（真正的取流入口）。</item>
    /// </list>
    /// <para>所以「不支持投屏」的判定要看这一组，而不是单个 key。</para>
    /// </summary>
    public event Action<string, string>? CastIntentSeen;

    /// <summary>
    /// 手机侧投屏意图字段表（按上面 <see cref="CastIntentSeen"/> 的注释
    /// 逐个对应反编译常量）。命中即抛事件；顺序只影响日志里先报哪个名字。
    /// </summary>
    private static readonly string[] CastIntentTokens =
    {
        "mirage_start",
        "phone_start_mirror",
        "oplus_cast_status",
        "screen_record_authorize",
        "req_odmf_key",
    };

    /// <summary>在解出的文本里找投屏意图字段，返回第一个命中的名字（没有则 null）。</summary>
    private string? MatchCastIntent(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        foreach (var token in CastIntentTokens)
        {
            if (text.Contains(token, StringComparison.Ordinal))
            {
                return token;
            }
        }

        return null;
    }

    /// <summary>
    /// 解出的一条「投屏请求」的结构化视图 —— **应用级投屏靠它拿 <c>component_name</c>**。
    ///
    /// <para>官方 <c>app_process\phoneCast.exe</c> 里应用投屏与整屏**共用同一个 <c>/start_mirror</c>**，
    /// 区别只在参数：<c>component_name</c>（Android 组件 <c>package/activity</c>）+ <c>cast_mode</c>
    /// + <c>app_name</c>；而且 <c>castParamsMap</c> 以 <c>component_name</c> 为键 ⇒ 同一台设备可以
    /// 同时投多个应用、各开一个窗口。证据见 <c>docs\投屏-应用级投屏协议线索-2026-11-22.md</c>。</para>
    /// </summary>
    public sealed class CastRequestInfo
    {
        /// <summary>认出来的那个字段名（<c>component_name</c> / <c>phone_start_mirror</c> / …）。</summary>
        public string Token { get; init; } = "";

        /// <summary>应用投屏的组件名（<c>package/activity</c>）；整屏投屏为 null。</summary>
        public string? ComponentName { get; init; }

        /// <summary>投屏模式（官方 <c>cast_mode</c> / <c>phoneCastMode</c>，常是 "0"/"1" 这类小整数）。</summary>
        public string? CastMode { get; init; }

        /// <summary>应用名（窗口标题就用它）。</summary>
        public string? AppName { get; init; }

        /// <summary>DBS 消息键（<c>key</c>，如 <c>cast_ability_sync</c>）；诊断用。</summary>
        public string? Key { get; init; }

        /// <summary>DBS 消息命令（<c>msg_cmd</c>）；诊断用。</summary>
        public string? MsgCmd { get; init; }

        /// <summary>投屏画质档（<c>cast_scene_quality</c>）；诊断用。</summary>
        public string? SceneQuality { get; init; }

        /// <summary>是「应用级投屏」（带 <c>component_name</c>）而不是整屏。</summary>
        public bool IsAppCast => !string.IsNullOrEmpty(ComponentName);

        public string Describe()
        {
            var sb = new StringBuilder();
            sb.Append("token=").Append(Token);
            if (!string.IsNullOrEmpty(ComponentName)) sb.Append(" component_name=").Append(ComponentName);
            if (!string.IsNullOrEmpty(CastMode)) sb.Append(" cast_mode=").Append(CastMode);
            if (!string.IsNullOrEmpty(AppName)) sb.Append(" app_name=").Append(AppName);
            if (!string.IsNullOrEmpty(Key)) sb.Append(" key=").Append(Key);
            if (!string.IsNullOrEmpty(MsgCmd)) sb.Append(" msg_cmd=").Append(MsgCmd);
            if (!string.IsNullOrEmpty(SceneQuality)) sb.Append(" cast_scene_quality=").Append(SceneQuality);
            return sb.ToString();
        }
    }

    /// <summary>
    /// 解出一条投屏请求时抛一次（应用投屏 UI 从这里拿到 <c>component_name</c> / <c>app_name</c>）。
    ///
    /// <para><b>static</b>：和 <see cref="NotificationSink"/> 同理 —— <c>Onet</c>(10152) 与
    /// <c>DataBus</c>(46999) 是两个实例，投屏请求可能落在任一条上，实例事件会漏。</para>
    /// </summary>
    public static event Action<CastRequestInfo>? CastRequestParsed;

    /// <summary>
    /// 解出手机的「应用白名单」列表（<c>all_white_app</c>）时抛一次 —— **应用投屏的素材来源**。
    ///
    /// <para>每项 <c>Id</c> 就是发起投屏时用的 <c>componentName</c>，<c>Name</c> 是窗口标题。</para>
    ///
    /// <para><b>static</b>（<see cref="AppListSink"/>）同理：列表可能从 <c>Onet</c>(10152) 也可能从
    /// <c>DataBus</c>(46999) 上来，实例事件会漏。</para>
    /// </summary>
    public event Action<IReadOnlyList<OHelper.Core.Models.PhoneAppItem>>? RemoteAppListReceived;

    /// <summary>静态兜底口，<see cref="AppServices"/> 构造时挂一次即可（幂等）。</summary>
    public static Action<IReadOnlyList<OHelper.Core.Models.PhoneAppItem>>? AppListSink;

    /// <summary>便宜预筛：只有含这些词才值得进 JSON 解析（心跳/主题同步占绝大多数帧）。</summary>
    private static readonly string[] CastRequestHints =
    {
        "phone_start_mirror",
        "mirage_start",
        "oplus_cast_status",
        "screen_record_authorize",
        "component_name",
        "cast_mode",
        "app_name",
    };

    /// <summary>解析期收集字段用的可变袋子（recursive 里不能 ref 参数，用实例最省事）。</summary>
    private sealed class CastFields
    {
        public string? ComponentName;
        public string? CastMode;
        public string? AppName;
        public string? Key;
        public string? MsgCmd;
        public string? SceneQuality;
    }

    /// <summary>
    /// 从**解出的明文**里认出「这是一条投屏请求」，并把应用投屏的字段抠出来；不是投屏请求就返回 null。
    ///
    /// <para>[!!!] 这是「内容门」的判据本体，替代原来那条「帧长 ≥800B」的长度门 ——
    /// 后者已被 2026-11-21 全量解密证伪（8376 条上行 0 失败，明文里 <c>req_odmf_key</c> 出现
    /// **0 次**；913B 解出来是 <c>cast_ability_sync</c>，2.2~2.9KB 是
    /// <c>{"dbs_msg_type":"msg_topic_sync"}</c>）。见
    /// <c>docs\分析-AF上行全量解密与req_odmf_key证伪-2026-11-21.md</c>。</para>
    ///
    /// <para>DBS 明文常见「外层 JSON 里 value 是个再转义一层的 JSON 字符串」，所以两层都走。</para>
    /// </summary>
    private static CastRequestInfo? ParseCastRequest(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var hinted = false;
        foreach (var hint in CastRequestHints)
        {
            if (text.Contains(hint, StringComparison.Ordinal))
            {
                hinted = true;
                break;
            }
        }

        if (!hinted)
        {
            return null;
        }

        var fields = new CastFields();

        try
        {
            using var doc = JsonDocument.Parse(text);
            CollectCastFields(doc.RootElement, fields, 0);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // 截断/半包/非 JSON：退回到「按字面抠一个 component_name」，至少别把应用投屏漏掉。
            fields.ComponentName ??= ExtractRawStringValue(text, "\"component_name\"");
        }

        // 先看「是不是应用投屏」，再看「是不是整屏投屏」。
        string? token = null;
        if (!string.IsNullOrEmpty(fields.ComponentName))
        {
            token = "component_name";
        }
        else if (!string.IsNullOrEmpty(fields.CastMode))
        {
            token = "cast_mode";
        }
        else
        {
            foreach (var t in CastIntentTokens)
            {
                if (text.Contains(t, StringComparison.Ordinal))
                {
                    token = t;
                    break;
                }
            }
        }

        if (token is null)
        {
            return null;
        }

        return new CastRequestInfo
        {
            Token = token,
            ComponentName = fields.ComponentName,
            CastMode = fields.CastMode,
            AppName = fields.AppName,
            Key = fields.Key,
            MsgCmd = fields.MsgCmd,
            SceneQuality = fields.SceneQuality,
        };
    }

    private static void CollectCastFields(JsonElement element, CastFields f, int depth)
    {
        if (depth > 4)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    switch (prop.Name)
                    {
                        case "component_name":
                            f.ComponentName ??= AsScalarText(prop.Value);
                            break;
                        case "cast_mode":
                        case "phoneCastMode":
                            f.CastMode ??= AsScalarText(prop.Value);
                            break;
                        case "app_name":
                        case "application_name":
                            f.AppName ??= AsScalarText(prop.Value);
                            break;
                        case "key":
                            f.Key ??= AsScalarText(prop.Value);
                            break;
                        case "msg_cmd":
                            f.MsgCmd ??= AsScalarText(prop.Value);
                            break;
                        case "cast_scene_quality":
                            f.SceneQuality ??= AsScalarText(prop.Value);
                            break;
                    }

                    CollectCastFields(prop.Value, f, depth + 1);
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectCastFields(item, f, depth + 1);
                }

                break;

            case JsonValueKind.String:
                // value 里套的那一层 JSON。
                var inner = element.GetString();
                if (inner is { Length: > 2 } && (inner[0] == '{' || inner[0] == '['))
                {
                    try
                    {
                        using var innerDoc = JsonDocument.Parse(inner);
                        CollectCastFields(innerDoc.RootElement, f, depth + 1);
                    }
                    catch (JsonException)
                    {
                        // 内层不是合法 JSON：忽略，外层字段照用。
                    }
                }

                break;
        }
    }

    /// <summary>JSON 标量转文本：字符串取值，数字取原文（<c>cast_mode</c> 常是数字）。</summary>
    private static string? AsScalarText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null,
    };

    /// <summary>JSON 解析失败时的兜底：按字面找 <c>"key" : "value"</c> 的字符串值。</summary>
    private static string? ExtractRawStringValue(string text, string quotedKey)
    {
        var idx = text.IndexOf(quotedKey, StringComparison.Ordinal);
        if (idx < 0)
        {
            return null;
        }

        var colon = text.IndexOf(':', idx + quotedKey.Length);
        if (colon < 0)
        {
            return null;
        }

        var open = text.IndexOf('"', colon + 1);
        if (open < 0)
        {
            return null;
        }

        var close = text.IndexOf('"', open + 1);
        if (close <= open)
        {
            return null;
        }

        return text.Substring(open + 1, close - open - 1);
    }

    /// <summary>
    /// 上行里解出手机的 <c>clipboard_data</c>（**手机 → PC 剪贴板**的唯一入口），参数是纯文本内容。
    ///
    /// <para>两条来源都会抛：① 明文 DBS 帧（<c>HandleAfDataFrameAsync</c> 的可读内容）；
    /// ② <c>payloadKind=0x04</c> 密文帧被 <see cref="AfUplinkCrypto"/> 解出后。</para>
    /// </summary>
    public event Action<string>? RemoteClipboardTextReceived;

    /// <summary>
    /// 手机推来的一条通知（<c>SyncNotification_Publisher</c> / <c>HeySynergy_Notification_Add</c>）。
    /// 只做展示，不回任何动作 —— 用户在 PC 上点它也不会反向触发手机侧操作。
    /// </summary>
    public event Action<OHelper.Core.Models.NotificationItem>? RemoteNotificationReceived;

    /// <summary>
    /// 通知的**静态兜底口**：不依赖「AppServices 持有的那个 OnetChannel 实例」是不是
    /// 真正在读这条连接的实例。AppServices 在构造时挂上一次即可（幂等）。
    /// </summary>
    public static Action<OHelper.Core.Models.NotificationItem>? NotificationSink;

    /// <summary>手机撤掉了一条通知（<c>HeySynergy_Notification_Delete</c>，参数是被撤的 id）。</summary>
    public event Action<string>? RemoteNotificationRemoved;

    /// <summary>
    /// 最近一次解出手机通知的时刻。投屏判据是纯帧长（7~9KB 的通知帧和大帧请求撞在一起），
    /// 用它把「刚到的这条其实不是投屏请求」摘出去（见读循环里那条 gate 的注释）。
    /// </summary>
    private DateTime _noticeFrameUtc = DateTime.MinValue;

    /// <summary>
    /// 收到手机的**文件 API 响应**（通道 <c>0x019C</c>，参数依次为对端地址、明文 JSON）。
    ///
    /// <para>手机回的是 <c>payloadKind=0x04</c> 的 AppCipher 密文（与剪贴板上行同一套
    /// ksc+qcqs KDF），解密后再抛；解不开时这里不会触发，日志里会有 <c>[FILE-API]</c> 提示。</para>
    /// </summary>
    public event Action<string, string>? FileApiJsonReceived;

    private long _lastGateLogTicks;

    /// <summary>
    /// PC 侧「开始投屏」的待补发标志（2026-11-05 21:4x 定案，第六次方向纠正）。
    ///
    /// <para>手机端用户在手机上点投屏时，PC 侧**看不到任何信号**：上行是 AF 密文（未解密），
    /// 而手机一旦没拿到 rsp 就转入「我还停在投屏中」的 913B 等 key 循环且不再重发大帧，
    /// 用户在手机上再点也没用（三次真机死锁）。所以「用户在手机上点投屏」不能作为判据，
    /// 必须由 PC 侧给出一次显式意图；本标志由 <see cref="RequestManualCast"/> 置位，
    /// 在下一条上行帧到达时于 <c>MaybeResendOdmfKeyAsync</c> 最前面消费。</para>
    /// </summary>
    private int _manualCastPending;

    public OnetChannel(LogService log, PeerKscStore? kscStore = null, int port = DefaultPort)
    {
        _log = log;
        _kscStore = kscStore ?? new PeerKscStore();
        Port = port;
    }

    /// <summary>本实例监听的端口（主通道 10152；DataBus 通道由 <c>cmd=1 #3</c> 通告）。</summary>
    public int Port { get; }

    /// <summary>
    /// 本实例是否是 DataBus（OAFP）专用监听。手机在 DataBus 连接上**不说话**，等 PC 先发 PD OFFER；
    /// 主通道（10152）靠「已有 SCP 会话」判断，DataBus 实例没有 SCP 状态，必须用这个标志。
    /// </summary>
    public bool IsDataBusChannel { get; init; }

    /// <summary>收到一帧（后台线程回调）。</summary>
    public event EventHandler<OnetFrameEventArgs>? FrameReceived;

    /// <summary>连接建立/断开（后台线程回调）。</summary>
    public event EventHandler<string>? PeerStateChanged;

    public bool IsRunning => _listener is not null;

    /// <summary>
    /// 46999 那条 DataBus 通道的实例（由 <c>AppServices</c> 在构造后登记）。
    /// 用途：手机那条「问分辨率」的上行可能落在 10152 实例上，而 853 的 sink 只登记在它身上。
    /// </summary>
    public static volatile OnetChannel? CastBus;

    /// <summary>
    /// 853 会话是否真的建立（手机接受了 <c>app:unite.oplus.onet</c> 的 agent 注册）。
    ///
    /// <para>和 <see cref="HasBusSink"/> 的区别：sink 是「认证阶段就登记」的写流，socket 活着就为 true；
    /// 但手机只有在**接受了 op=01 注册之后**才把 853 收进会话表。19:10 现场就是这样：
    /// socket 活着、WinChannel 也确认了，可 853 注册被拒（statusCode=0x03），
    /// 于是手机按 <c>Session Details not present for 853</c> 把我们所有 DataBus 帧静默丢弃，
     /// <c>file.*</c> 一条回应都没有（#432）。文件页要判的就是这一个。</para>
    /// </summary>
    public bool DataBusSessionEstablished
    {
        get
        {
            lock (_busSinkLock)
            {
                return _busSinkAf is not null && _busSinkAf.DataBusReady;
            }
        }
    }

    /// <summary>
    /// 是否已有一条**可用**的 DataBus 投递通道（853 会话登记过 <see cref="SetBusSink"/>）。
    ///
    /// <para>文件管理要的「会话就绪」判据应该是它，而不是 <see cref="PeerDeviceId"/>：
    /// PDID 是认证阶段才填上的，某些连接形态下会晚于 sink 登记；拿 PDID 当判据会让文件页
    /// 明明能发帧却报「未连接」（2026-11-20 用户截图实证）。</para>
    /// </summary>
    public bool HasBusSink
    {
        get
        {
            lock (_busSinkLock)
            {
                if (_busSinkStream is null || _busSinkAf is null)
                {
                    return false;
                }

                // 光看字段不够：手机拔线/切网时 socket 还挂着、对端已经不在了。
                // 这里顺手验活，界面才不会拿「死连接」当「已连上」（#422）。
                if (IsSinkAlive(_busSinkStream))
                {
                    return true;
                }

                _busSinkStream = null;
                _busSinkAf = null;
                return false;
            }
        }
    }

    /// <summary>设备信息里上报的名字。</summary>
    public string LocalName { get; set; } = Environment.MachineName;

    /// <summary>取当前主机名的回调，设置后改名即时生效。</summary>
    public Func<string>? LocalNameProvider { get; set; }

    private string CurrentName => LocalNameProvider?.Invoke() is { Length: > 0 } name ? name : LocalName;

    /// <summary>设备信息里上报的机型 id（官方 PC 端报的是 B5339A）。</summary>
    public string LocalModelId { get; set; } = "B5339A";

    /// <summary>
    /// <b>我们主动拨号时</b> hello 里声明的 <c>channel</c>。
    ///
    /// <para>手机侧按 (channel, namespace, serviceName) 找已注册的 agent
    /// （<c>com.oplus.pantaconnect.sdk.internal.scpCompat.AgentAddress</c>），
    /// 三种 channel 对应三套 agent（<c>jg/d.java</c>）：
    /// <c>active_connection</c>（常规）/ <c>senseless</c>（无感，手机自己发起时才注册）/ 
    /// <c>identify_pc_pair</c>（配对识别）。</para>
    ///
    /// <para>默认必须是 <c>active_connection</c>：手机侧的 <c>accept-senseless</c> 服务只在它
    /// 自己的无感网络组件启动时才注册（<c>bh/p.java</c>），我们主动拨过去时它多半没起，
    /// 声明 senseless 会让 hello 找不到匹配 agent。这里留 <c>OHELPER_SCP_CHANNEL</c>
    /// 只是给真机留一个可现场切换的试验口，默认值不动。</para>
    /// </summary>
    public string OutgoingHelloChannel { get; set; } = ResolveOutgoingHelloChannel();

    private static string ResolveOutgoingHelloChannel()
    {
        var raw = Environment.GetEnvironmentVariable("OHELPER_SCP_CHANNEL");
        return string.IsNullOrWhiteSpace(raw) ? "active_connection" : raw.Trim();
    }

    /// <summary>
    /// <c>cmd=1</c> 设备信息 <c>#3={#1:port}</c> 里通告的 DataBus（OAFP）端口。
    /// 必须等于实际监听 DataBus 的端口（官方 16.2.20 报 46999），否则手机会连到错误端口。
    /// </summary>
    public int DataBusPort { get; set; }

    /// <summary>
    /// 「剪贴板同步」开关。影响 DataBus 基线里 <c>clipboard_state_first_time</c> 的
    /// <c>state</c> 取值、是否响应/触发 <see cref="RemoteClipboardTextReceived"/>，
    /// 以及剪贴板入站是否接收（<see cref="SendClipboardAsync"/> 由调用方自行判断）。
    /// 默认关闭；由 App 层在启动/用户拨设置开关时写入（见 <c>ClipboardSyncService.Configure</c>）。
    /// </summary>
    public bool ClipboardSyncEnabled { get; set; }

    /// <summary>「暂无可用 DataBus 会话」这条日志已打过几次（前 3 次 Info，之后降 Debug）。</summary>
    private int _clipboardNoSinkCount;

    /// <summary>对端（手机）12 位 hex PDID；来自 SyncSecure / 认证请求，没同步过时为 null。</summary>
    public string? PeerDeviceId => _peerDeviceId;

    /// <summary>
    /// 当前（最近一条）对端连接的 IPv4，如 <c>192.168.1.10</c>（原来误写成 h4，纯注释不影响编译）。
    /// 传输层连手机 OShare 端口时要用它；<c>DeviceInfo.BaseUrl</c> 里那个端口是 DataBus 的，不是传输口。
    /// </summary>
    public string? PeerIp => _peerIp;

    /// <summary>
    /// ODMF 信令服务端（TCP 7236）。设置后，<c>rsp_odmf_key</c> 会带上它的 <c>server_ip/port/公钥</c>。
    /// 公钥**必须是 7236 服务端那把私钥对应的公钥**，否则手机加密回来的 <c>encrypt_cipher</c> 我们解不开。
    /// 不设置时整条 <c>rsp_odmf_key</c> 不发（手机就不会去连 7236）。
    /// </summary>
    public OdmfServer? Odmf { get; set; }

    /// <summary>
    /// 本机 12 位 hex 设备 id（SDP 的 PDID），用于通道第一条 SyncData。
    /// 必须与 <see cref="Discovery.ScpDiscovery.LocalDeviceId"/> 一致，否则手机对不上设备。
    /// </summary>
    public string LocalDeviceId { get; set; } = "000000000000";

    /// <summary>
    /// 主动方向「已发 interact hello」的时刻。用它量 accept/reject 的延迟，判断手机走的是哪条分支：
    /// 免交互分支（<c>keyType==2</c>）在 1 秒内就回；弹窗分支要等用户点，通常 2s 以上，
    /// 超时则整整 20s（<c>sg/g0.java</c> 的 <c>m10.n2.c(20000L, …)</c>）后回 reject。
    /// </summary>
    private long _interactHelloSentUtc;

    /// <summary>
    /// 是否允许在「已配对」时发 <c>reconnect interact hello</c>。
    ///
    /// <para><b>默认关</b>（<c>OHELPER_RECONNECT_HELLO=1</c> 才开）。理由是真机实证否决了它：
    /// 2026-11-01 22:44~22:49 共 11 轮，手机收到 <c>reconnect interact hello</c> 后一律回
    /// <c>interact msg error</c>（明文收尾 <c>1a 12 "interact msg error"</c>，f1=65535）并立刻断开 TCP；
    /// 而普通 <c>interact hello</c> 同期 4 次拿到 accept。也就是说这台手机的 SCP 不吃重连文本，
    /// 发了就连不上 —— 反编译里那条分支属于更高 SCP 版本，不能照抄。</para>
    /// </summary>
    private static readonly bool ReconnectHelloEnabled =
        string.Equals(Environment.GetEnvironmentVariable("OHELPER_RECONNECT_HELLO"), "1", StringComparison.Ordinal);

    /// <summary>AF 认证完成前被丢弃的业务帧日志计数（最多打 3 条，防未认证连接刷日志）。</summary>
    private int _preAuthDropLogs;

    /// <summary>当前已认证且存活的主通道连接数（未认证连接不计入，等 SCP/AF 认证通过才递增）。</summary>
    private int _activeConnections;

    /// <summary>
    /// 最近一次「拒绝恢复投屏」打诊断日志的时刻（30s 一条，手机重试是 10s 一轮）。
    /// </summary>
    private static long _lastDeclineDisconnectTicksUtc;

    /// <summary>
    /// 上一次**成功发出** <c>screen_cast_disconnect</c> 的时刻（UTC ticks，0 = 从未发过）。
    ///
    /// <para>用途是闭环验证「收尾到底有没有让手机退出投屏」：这条报文发出去之后，
    /// 如果手机还在要 <c>req_odmf_key</c>，就说明它仍停在「等 key」（= 收尾没生效）。
    /// 2026-11-04 之前这个状态一直没人观测，于是「收尾空转」被当成「收尾已修好」。</para>
    ///
    /// <para>**static**：`Onet`(10152) 与 `DataBus`(46999) 是两个独立实例，
    /// 收尾从 `DataBus` 发、而 `req_odmf_key` 可能在任一条上到达 —— 实例字段会漏观测。</para>
    /// </summary>
    private static long _lastCastTeardownTicksUtc;

    /// <summary>见 <see cref="_lastCastTeardownTicksUtc"/>。<see cref="DateTime.MinValue"/> = 从未发过。</summary>
    public static DateTime LastCastTeardownUtc =>
        new DateTime(Interlocked.Read(ref _lastCastTeardownTicksUtc), DateTimeKind.Utc);

    /// <summary>已经就「收尾没生效」报过警的那一次收尾时间戳（同一次收尾只报一条）。</summary>
    private static long _lastTeardownReportedTicksUtc;

    /// <summary>
    /// 最近一次**用户主动发起投屏**的时刻（UTC ticks，0 = 从未发起）。
    /// 给投屏退出自检区分「手机自己重放」和「用户关完后马上又点了一次」。
    /// </summary>
    private static long _lastUserCastStartTicksUtc;

    /// <summary>见 <see cref="_lastUserCastStartTicksUtc"/>。</summary>
    public static DateTime LastUserCastStartUtc =>
        new(Interlocked.Read(ref _lastUserCastStartTicksUtc), DateTimeKind.Utc);

    /// <summary>记一次用户主动起投；只在 <see cref="SendMirrorStartAsync"/> / 应用投屏 start 分支调用。</summary>
    public static void NoteUserCastStart()
        => Interlocked.Exchange(ref _lastUserCastStartTicksUtc, DateTime.UtcNow.Ticks);

    /// <summary>
    /// 「拒绝恢复投屏」时是否补发 <c>screen_cast_disconnect</c>。**默认 false，别打开**
    /// （2026-11-03 15:57 真机定性）。
    ///
    /// <para>手机端 <c>CastSceneManager</c> 收到这条 → <c>CastSceneImpl.handleCastDisconnectEvent</c> →
    /// 若 <c>CastStatus</c> 是 <c>CAST_OPLUS + MIRROR</c>（手机正以为「上一场投屏还在」，而这
    /// 恰好也是它每 10s 重试大帧的前提）→ <c>stopMediaAudio()</c>，而它第一件事就是</para>
    /// <code>
    /// Intent intent = new Intent("android.intent.action.MAIN");
    /// intent.addCategory("android.intent.category.HOME");
    /// intent.setFlags(FLAG_ACTIVITY_NEW_TASK);
    /// context.startActivity(intent);      // ← 直接把手机切到桌面
    /// </code>
    /// <para>也就是说这条帧的官方语义是「投屏结束，手机回桌面」，不是「别投」。
    /// 我们在「用户根本没投屏」的静默连接上发它，等于主动把用户踢出正在用的 App。
    /// 想诊断手机卡「投屏中」时用 <c>OHELPER_DECLINE_CAST_DISCONNECT=1</c> 临时打开。</para>
    /// </summary>
    private static readonly bool DeclineSendsCastDisconnect =
        Environment.GetEnvironmentVariable("OHELPER_DECLINE_CAST_DISCONNECT") is "1" or "true";

    /// <summary>
    /// 是否已经有对端连在 10152 上。跨网段扫描每轮都会命中手机，
    /// 没有这道门槛就会每 20~30s 反复拨一次，把手机侧连接打成抖动。
    /// </summary>
    public bool HasActivePeer => Volatile.Read(ref _activeConnections) > 0;

    /// <summary>
    /// DataBus（46999，手机拨进来那条）多久收不到任何上行帧就判「会话僵死」并主动断开。
    ///
    /// <para>依据 2026-12-07 12:42:18–12:44:21 实测：健康时手机每 ~7s 推一轮（每轮 14 帧，
    /// 长度 438/454/462/652/6.6K…9.8K 循环），90s ≈ 13 轮，一帧都没有只可能是对端已经停了 ——
    /// 而 TCP 不会替我们报错（12-07 那次断了 20 多分钟，连接还是 ESTABLISHED）。</para>
    /// </summary>
    private const int DataBusIdleTimeoutSeconds = 90;

    /// <summary>
    /// 手机回 <c>accept connection conflict</c>（SCP 仲裁拒绝重复连接，<c>xf/t3.java</c>）时触发，
    /// 参数是 peer 地址。订阅方（discovery）应据此**压退避**，否则 5~120s 退避会一直撞墙。
    /// </summary>
    public event Action<string>? ConnectRejected;

    /// <summary>
    /// 主动拨号后 12s 没收到任何帧（interact hello 等不到 accept）时触发，参数是 peer 地址。
    /// <see cref="ConnectPeerAsync"/> 只保证 hello 发出就算 true，这个事件才是「这轮拨号实际失败」
    /// 的信号 —— 不发它，discovery 的 <c>_connectFails</c> 永远不涨，退避永远从 5s 起步（无限循环）。
    /// </summary>
    public event Action<string>? ActiveDialTimeout;

    /// <summary>主动方向 interact hello 收到 <c>accept</c>（对端认了这台 PC）时触发，参数是 peer 地址。</summary>
    public event Action<string>? InteractAccepted;

    /// <summary>
    /// 主动方向已发出 <c>interact hello</c>、开始等手机回 accept 时触发，参数是 peer 地址。
    /// 非 USB 声明（WLAN 等）下手机通常会在屏幕上弹出连接确认，PC 端据此提示用户去手机确认。
    /// </summary>
    public event Action<string>? PhoneConfirmRequested;

    /// <summary>加密 DBS 上行的计数，只用来给刷屏的上行流量做日志降噪。</summary>
    private int _dbsUplinkCount;

    /// <summary>
    /// 加密 DBS 上行「十六进制抽样」的剩余次数（<c>OHELPER_DBS_UPLINK_DUMP=0</c> 可关，默认 3 次）。
    /// 存在的理由：以前只打长度，**从没看过这帧到底长什么样** —— 如果它其实是明文 JSON
    /// （我们的 <c>payload[2]==0x04</c> 判据只是撞上了头字节），那手机→PC 的剪贴板/通知一直是
    /// 「读得到却被自己丢掉」。先 dump 再说，别再靠推测。
    /// </summary>
    private int _dbsUplinkDumpsLeft = ReadDbsUplinkDumpCount();

    /// <summary>解密成功后的明文样本只打前 5 条，避免每帧刷屏（上行每几百毫秒一条）。</summary>
    private int _dbsUplinkDecryptLogsLeft = 5;

    private static int ReadDbsUplinkDumpCount()
    {
        // Release 日志脱敏模式：不落密文抽样（避免 hex/可打印片段绕过脱敏进入正式日志）。
        if (!LogSensitive.Enabled)
        {
            return 0;
        }

        var raw = Environment.GetEnvironmentVariable("OHELPER_DBS_UPLINK_DUMP");
        return int.TryParse(raw, out var parsed) ? parsed : 3;
    }

    /// <summary>
    /// 把**每一条** <c>payloadKind=0x04</c> 上行帧完整写进这个文件（env <c>OHELPER_UPLINK_DUMP_FILE</c>，
    /// 给绝对路径；不设 = 不写）。一行一条：<c>&lt;unix_ms&gt; &lt;ch&gt; &lt;seq&gt; &lt;len&gt; &lt;hex&gt;</c>。
    ///
    /// <para>[!!!] 存在的理由（2026-11-06 14:2x 的重大更正）：之前那条
    /// 「keystream 不复用 ⇒ 已知明文攻击死路」的结论**是错的**，原因是选错了对照帧。
    /// 用同一连接内 <b>seq 相同</b>的两帧重算，XOR 结果里 **62/258 字节为零、高位率仅 3.9%**
    /// （若 keystream 不同应≈50% 且几乎无零字节）⇒ **keystream 按全局帧序号 seq 复用**：
    /// <list type="bullet">
    ///   <item>异 channel 但 seq 相同 ⇒ keystream 相同（269B seq=1 vs 大帧 seq=1，高位 3.1~3.9%）；</item>
    ///   <item>同 channel 但 seq 不同 ⇒ keystream 不同（高位 46~57%）。</item>
    /// </list>
    /// 也就是一个**全局 AES-CTR 计数器**，既没随机 nonce 也不按帧重设 —— 密码学上属于密钥流复用。</para>
    ///
    /// <para>⇒ 只要拿到「同一 seq 的一条短帧 + 它的明文」（手机 logcat 的
    /// <c>publish mac msg{...}</c> 就是明文），就能算出该 seq 的 keystream，
    /// 用它解同 seq 的长帧（<c>phone_start_mirror</c>）。所以需要**全量**样本，不只是 3 条。</para>
    /// </summary>
    private static readonly string? UplinkDumpFile =
        Environment.GetEnvironmentVariable("OHELPER_UPLINK_DUMP_FILE") is { Length: > 0 } dumpPath
            ? dumpPath
            : null;

    private static readonly object UplinkDumpLock = new();

    /// <summary>
    /// AF 上行帧取证转储（<c>data\logs\af-frames-*.log</c>）的总开关。
    ///
    /// <para>[!] 2026-12-14 起**默认关闭**，只有 <c>OHELPER_AF_DUMP=1</c> 才开。
    /// 原来默认开是因为手机→PC 剪贴板上行被 AppCipher 加密、谁也读不出来，
    /// 必须拿「当时那条连接的 qcqs/ksc」+「同一帧完整密文」成对离线试解（截断样本验不过 HMAC）。</para>
    ///
    /// <para>这件事已经做完了：用文件里自己的 <c>#KEY</c> 行 + 帧样本，按
    /// <c>HMAC-SHA512(ksc, qcqs‖BE64(t))</c> 切 key/iv/aad 就能解出明文 JSON
    /// （实测解出 <c>Oplus_HeySynergy_PcConnect_SyncNotification_Publisher</c>、
    /// <c>Oplus_MacConnect</c> 等 dbs 消息）。继续全量写只有成本：
    /// 一天 21~26MB 纯 hex，而且每帧都在收包线程上同步落盘 ——
    /// 投屏时这条流每几百毫秒一条，前 400 帧那段会把偶发顿挫顶出来。</para>
    /// </summary>
    private static readonly bool AfFrameDumpEnabled = ReadAfFrameDumpEnabled();

    private static bool ReadAfFrameDumpEnabled()
    {
        if (!LogSensitive.Enabled)
        {
            return false;   // Release：不落任何 AF 帧/密钥转储（环境变量也打不开）
        }

        var value = Environment.GetEnvironmentVariable("OHELPER_AF_DUMP");
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 取证行异步落盘：收包线程每几百毫秒就要处理一条，同步写几 KB hex 会顶出卡顿。
    /// 打开（<c>OHELPER_AF_DUMP=1</c>）时宁可牺牲一点行序 —— 每行自带 seq / t，离线照样能对齐。
    /// </summary>
    private static void AppendAfDumpLineAsync(string line)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                lock (UplinkDumpLock)
                {
                    System.IO.File.AppendAllText(AfFrameDumpPath, line);
                }
            }
            catch
            {
                // 与其它转储同策：磁盘满 / 路径不可写只当没开，业务继续。
            }
        });
    }

    /// <summary>全量落盘一帧加密上行（失败静默，绝不影响业务）。格式见 <see cref="UplinkDumpFile"/>。</summary>
    private static void DumpUplinkFrame(byte[] payload, int length)
    {
        if (UplinkDumpFile is null || !LogSensitive.Enabled || payload.Length < 11)
        {
            return;
        }

        try
        {
            var n = Math.Min(length, payload.Length);
            var line = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture)
                       + " " + Convert.ToHexString(payload.AsSpan(0, 2))
                       + " " + payload[10].ToString(System.Globalization.CultureInfo.InvariantCulture)
                       + " " + n.ToString(System.Globalization.CultureInfo.InvariantCulture)
                       + " " + Convert.ToHexString(payload.AsSpan(0, n))
                       + Environment.NewLine;

            lock (UplinkDumpLock)
            {
                System.IO.File.AppendAllText(UplinkDumpFile, line);
            }
        }
        catch
        {
            // 磁盘满 / 路径不可写：只当没开，业务继续。
        }
    }

    /// <summary>
    /// 「剪贴板取证」落盘：把 <c>payloadKind=0x04</c> 的每一帧（含 channel / t / 整帧 hex）
    /// 写进 <c>data\logs\af-frames-yyyymmdd.log</c>，同时把每次 AF 认证出来的
    /// <c>qcqs</c>/<c>ksc</c> 写成 <c>#KEY</c> 行。**默认关闭**（<c>OHELPER_AF_DUMP=1</c> 才开），
    /// 上限 <see cref="AfFrameDumpLimit"/> 帧 —— 原目的「离线用真数据把 AppCipher 解通」已达成，
    /// 为什么关见 <see cref="AfFrameDumpEnabled"/>。
    /// </summary>
    private static void DumpAfCipherFrame(string peer, byte[] payload)
    {
        if (!AfFrameDumpEnabled || payload.Length < 11)
        {
            return;
        }

        var seq = Interlocked.Increment(ref _afFrameDumps);
        if (seq > AfFrameDumpLimit)
        {
            return;
        }

        try
        {
            long t = 0;
            for (var i = 3; i < 11; i++)
            {
                t = (t << 8) | payload[i];
            }

            var line = new StringBuilder(payload.Length * 2 + 80)
                .Append(seq.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('|')
                .Append(peer).Append('|')
                .Append("ch=").Append(Convert.ToHexString(payload.AsSpan(0, 2))).Append('|')
                .Append("t=").Append(t.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('|')
                .Append("len=").Append(payload.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('|')
                .Append(Convert.ToHexString(payload))
                .AppendLine()
                .ToString();

            AppendAfDumpLineAsync(line);
        }
        catch
        {
            // 与 DumpUplinkFrame 同策：落盘失败不影响业务
        }
    }

    /// <summary>「剪贴板取证」文件路径（按天切，落在 exe 同级 <c>data\logs</c>）。</summary>
    private static string AfFrameDumpPath
        => System.IO.Path.Combine(AppPaths.LogDirectory, $"af-frames-{DateTime.Now:yyyyMMdd}.log");

    /// <summary>
    /// 把一次 AF 认证的密钥材料写进取证文件（离线试解必须知道手机当时用的 qcqs）。
    /// **默认关闭**，理由同 <see cref="AfFrameDumpEnabled"/>。
    /// </summary>
    private static void DumpAfCipherKeys(string peer, byte[] qcqs, byte[] ksc)
    {
        if (!AfFrameDumpEnabled || !LogSensitive.Enabled)
        {
            return;
        }

        try
        {
            var line = new StringBuilder(160)
                .Append("#KEY|").Append(peer).Append('|')
                .Append(DateTime.Now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)).Append('|')
                .Append("qcqs=").Append(Convert.ToHexString(qcqs)).Append('|')
                .Append("ksc=").Append(Convert.ToHexString(ksc))
                .AppendLine()
                .ToString();

            AppendAfDumpLineAsync(line);
        }
        catch
        {
        }
    }

    /// <summary>
    /// 每条抽样 dump 多少字节。**默认取整帧（上限 4096B）**，不是 96B。
    /// 理由（2026-11-05 定案）：A0 判「明文/密文」只要看前 96B 就够，已经判完了 —— 日志里
    /// 18:50/19:22 的样本可打印率 29~43%、无 JSON 结构痕迹 ⇒ 上行是密文。
    /// 但下一步「离线试解」需要**整帧**：`gs/x.java:803-830` 的 HMAC-SHA256 覆盖
    /// `nonce8 ‖ 全部密文`，拿截断的 96B 去验 HMAC **永远不可能命中**。
    /// `probe_uplink.py` 上次「全未命中」有一半是这个原因，另一半是密钥候选选错了，
    /// 见 `docs/定案-连接必投屏的根因是缺AF会话密钥-2026-11-05.md` §7。
    /// 只影响日志，不影响任何投屏/连接行为；<c>OHELPER_DBS_UPLINK_DUMP</c> 控制条数（默认 3）。
    /// </summary>
    private static readonly int DbsUplinkDumpBytes = ReadDbsUplinkDumpBytes();

    /// <summary>
    /// AF 上行业务帧的会话钥匙（AES-GCM）。**运行时可自举**：握手后把候选攒起来，
    /// 第一条 `payloadKind=0x04` 帧到达时用 GCM tag 当 oracle 试解，命中就缓存下来。
    /// 也可以由 <c>OHELPER_UPLINK_KEY_HEX</c> / <c>OHELPER_UPLINK_IV_HEX</c> 直接注入。
    /// </summary>
    /// <remarks>
    /// [!!!] 必须 <c>static</c>（2026-11-06 修）：<c>Onet</c>（10152）与 <c>DataBus</c>（46999）
    /// 是**两个独立的 OnetChannel 实例**（<c>AppServices:52/63</c>），握手材料攒在 Onet 上，
    /// 而 <c>payloadKind=0x04</c> 的上行帧到达 DataBus。做成实例字段时 DataBus 的候选永远为空，
    /// 试解条件 <c>Count &gt; 0</c> 恒假 ⇒ 那段代码从上线起**一次都没执行过**
    /// （12:45 日志里既无「命中」也无「未命中」就是证据）。
    /// 两个实例属于同一对设备的同一次会话，共享是正确的语义。
    /// </remarks>
    private static AfUplinkCrypto.SessionKey? _uplinkKey = AfUplinkCrypto.TryLoadFromEnvironment();

    /// <summary>试解用的 key 候选（UKey2 双向密钥的 32B / 前 16B / 后 16B）。跨实例共享。</summary>
    private static List<byte[]> _uplinkKeyCandidates = new();

    /// <summary>试解用的 nonce 候选（对端 ServerInit 里每个 16B 滑动窗口 + 各方 ivSpec）。跨实例共享。</summary>
    private static List<byte[]> _uplinkIvCandidates = new();

    /// <summary>自举只做一次：成功缓存钥匙，失败也不再重复烧 CPU。跨实例共享。</summary>
    private static int _uplinkCrackAttempts;

    /// <summary>
    /// 本连接 AF 认证通过时用的 <c>ksc</c>（手机在 <c>sync_secure</c> 里发来的 16B）。
    /// 它也是上行钥匙的候选之一：AF 认证层本来就用它做 HMAC（<c>AfSecurity.VerifyConfirm</c>），
    /// 与「业务包用同一把共享秘密」的假设同源。
    /// </summary>
    private static byte[]? _uplinkKsc;

    /// <summary>
    /// 最近一次 AF 认证的 <c>qcqs</c> 静态快照。
    /// 手机侧 <c>AppCipher</c> 是按 <c>(sessionId, sessionId2)</c> 缓存的（反编译 <c>zk.c</c>/<c>zk.k.b</c>），
    /// 有可能把 10152 那条连接认证出来的 cipher 复用到 46999 上传数据 —— 这时本连接自己的 qcqs 对不上，
    /// 只有这份快照能命中。两份都试，代价只是一次 HMAC-SHA512。
    /// </summary>
    private static byte[]? _uplinkQcQsShared;

    /// <summary>AppCipher 是否已成功过（成功一次即认为整条会话可解，后续帧不再重复打 Info）。</summary>
    private static bool _appCipherOk;

    /// <summary>AppCipher 失败日志配额（前几条给 Info，之后静默，避免刷屏）。</summary>
    private static int _appCipherFailLogs;

    /// <summary>
    /// 本进程内出现过的**全部** <c>qcqs</c>（每完成一次 AF 认证追加一条，上限 16 条）。
    /// 手机侧 cipher 可能按服务/会话缓存，用的是另一条连接（10152 vs 46999）认证出来的 qcqs；
    /// 逐帧把历史候选全试一遍才有机会命中，代价是每帧多几次 HMAC-SHA512（几百字节，可忽略）。
    /// </summary>
    private static readonly List<byte[]> _qcQsHistory = new();

    /// <summary>
    /// 密文帧落盘计数：开关打开时最多写 <see cref="AfFrameDumpLimit"/> 帧，够离线试解用。
    /// </summary>
    private static int _afFrameDumps;

    private const int AfFrameDumpLimit = 400;

    /// <summary>
    /// 已打印过日志的 DBS <c>key</code>（去重用）：手机每个 key 只打第一次，
    /// 这样日志里能一眼看到「手机到底往 PC 推了哪些 key」（剪贴板到底有没有推）。
    /// </summary>
    private static readonly HashSet<string> _seenDbsKeys = new(StringComparer.Ordinal);

    private static int ReadDbsUplinkDumpBytes()
    {
        var raw = Environment.GetEnvironmentVariable("OHELPER_DBS_UPLINK_DUMP_BYTES");
        return int.TryParse(raw, out var parsed) ? Math.Clamp(parsed, 16, 65535) : 4096;
    }

    /// <summary>
    /// 当前**可用**的 DataBus 投递通道（<c>AfSession</c> 已被手机收进会话表的那一对 stream/af）。
    /// 存在的理由：像 <c>screen_cast_disconnect</c> 这种「事后补刀」的信令，
    /// 触发点是 ODMF 那边异步抛过来的事件，手里没有连接上下文 —— 必须有个地方存。
    /// </summary>
    private NetworkStream? _busSinkStream;
    private AfSession? _busSinkAf;
    private readonly object _busSinkLock = new();

    /// <summary>
    /// DataBus(46999) 这条连接本身的写流（AF 认证期间就登记，不依赖 853）。
    /// <c>file.*</c> 用它，剪贴板仍用 <see cref="_busSinkStream"/>。
    /// </summary>
    private NetworkStream? _fileStream;
    private readonly object _fileStreamLock = new();

    /// <summary>文件 API（0x019C）请求的写锁：与 AF 帧共用同一条 TCP 流，写必须串行。</summary>
    private readonly object _fileApiSendLock = new();

    /// <summary>「暂无 DataBus 会话」这条日志已打过几次（前 3 次 Info，之后降 Debug）。</summary>
    private int _fileApiNoSinkCount;

    /// <summary>文件 API 密文响应解不开的次数（只在前 3 次告警）。</summary>
    private int _fileApiUndecryptable;

    /// <summary>已认证对端 IP；只由 MarkConnectionTrusted / AF 认证确认写入，未认证连接不会改这里。</summary>
    private volatile string? _peerIp;

    /// <summary>已认证对端 12 位 hex 设备 id；只由 MarkConnectionTrusted / AF 认证确认写入。</summary>
    private volatile string? _peerDeviceId;

    public void Start()
    {
        if (IsRunning)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _cts = cts;

        if (!TryBind(cts.Token, out var error, quiet: false))
        {
            _log.Error("ONet", error!);

            // [!!!] 绑定失败不是终局（2026-11-05）：
            //   官方 OPPO 互联 占着 10152/46999 时，我们连 SO_REUSEADDR 共享绑定都会拿到
            //   WSAEACCES（SocketException「以一种访问权限不允许的方式…」）—— 也就是说这一刻
            //   我们**一个连接都收不到**：主动拨号还能通，但手机的 DataBus(46999) 回连全废，
            //   投屏/文件/剪贴板一起躺平，手机端更是「搜不到这台电脑」。
            //   以前这里直接 return，用户只能重启程序。现在改为后台每 5s 重试：官方客户端一退，
            //   我们几秒内自己接回来。
            _ = Task.Run(() => RetryBindLoopAsync(cts.Token));
            return;
        }

        // 主通道额外开 10153：这是「反向探测」端口。被动方向（手机拨我们）是**我们**连手机的
        // 10153；换成我们拨号后角色反转，按对称性这次轮到手机来连我们的 10153 ——
        // 它只 accept、不收发任何数据，连不上可能整条会话就废了。开一个只接不说话的监听兜住。
        if (!IsDataBusChannel && Port == DefaultPort)
        {
            StartProbeListenerAsync(cts.Token);
        }
    }

    /// <summary>
    /// 绑定并开始 accept。成功返回 true；失败把「为什么 + 怎么办」写进 <paramref name="error"/>。
    ///
    /// <para>[!!!] 先按**独占**绑定，失败才退回共享（2026-11-04「怎么连不上了」的真凶）。
    /// 官方 OPPO 互联 桌面端的 devicespace.exe / pantaChannelService.exe 会占住
    /// 10152 与 46999。以前这里无条件开 SO_REUSEADDR，两个进程都能绑上，但之后连接由系统
    /// 分给其中一家 —— 实测手机连 DataBus(46999) 全被官方接走，我们一条都收不到 ⇒ 手机等不到
    /// DataBus，10s 后发 f1=65535 断开主通道，每 20s 重来一次。独占绑定失败反而是好事：
    /// 立刻知道端口被人占了，能直接告诉用户是谁、该关什么。</para>
    ///
    /// <para>[!!!] 点名必须走 netstat（<see cref="LocalNetGuard.DescribePortOwners"/>）：
    /// 官方守护进程权限比我们高，<c>Process.GetProcessesByName</c> 会拒绝访问 ⇒ 以前日志里
    /// 只有「已被其它进程占用」而没有进程名，等于没说。</para>
    /// </summary>
    private bool TryBind(CancellationToken ct, out string? error, bool quiet)
    {
        TcpListener? listener = null;

        try
        {
            listener = new TcpListener(IPAddress.Any, Port);

            if (!TryStartExclusive(listener))
            {
                if (!quiet)
                {
                    var owners = LocalNetGuard.DescribePortOwners(Port);
                    _log.Warn("ONet", $"TCP {Port} 已被其它进程占用 —— 占用者：{DescribeOwners(owners)}"
                                      + "（先独占绑定失败，改为共享绑定；连接仍可能被对方抢走）");
                }

                listener.Server.ExclusiveAddressUse = false;
                listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Start();
            }

            _listener = listener;
            _ = Task.Run(() => AcceptLoopAsync(listener, ct));
            _log.Info("ONet", $"ONet 通道已监听 TCP {Port}");
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            // 绑定失败时 socket 可能已经建好（只是 bind 没过），不显式关掉会一路泄漏句柄 ——
            // 重试循环每 5s 来一次，一小时就是七百多个。
            try
            {
                listener?.Stop();
            }
            catch
            {
                // 关不掉也没别的办法
            }

            // 重试（quiet）时不查占用者：netstat 要起子进程，每 5s 一次没必要。
            var owners = quiet
                ? Array.Empty<string>()
                : LocalNetGuard.DescribePortOwners(Port);

            error = $"ONet 通道监听 TCP {Port} 失败：{ex.GetType().Name}: {ex.Message}"
                    + $" → 占用者：{DescribeOwners(owners)}。"
                    + "这一刻手机既连不上也搜不到本机（主动拨号能通，但 DataBus / 回连全废）。"
                    + "退出官方 OPPO 互联 后本程序会自动恢复监听；手动清场："
                    + "Stop-Process -Name devicespace,pantaChannelService -Force（需管理员）";
            return false;
        }
    }

    /// <summary>
    /// 端口被占时的可读描述。netstat 里查不到监听者 ⇒ 大概率是系统保留区间
    /// （Hyper-V / WSL 的 excludedportrange）或权限问题，处置和「进程占用」完全不同。
    /// </summary>
    private static string DescribeOwners(IReadOnlyList<string> owners)
    {
        return owners.Count > 0
            ? string.Join("、", owners)
            : "netstat 无监听记录（端口可能被系统保留区间/Hyper-V·WSL 动态端口占住，或提权进程不可见）";
    }

    /// <summary>后台每 5s 重试绑定，直到成功或本通道被 Dispose。</summary>
    private async Task RetryBindLoopAsync(CancellationToken ct)
    {
        var attempt = 0;

        while (!ct.IsCancellationRequested && _listener is null)
        {
            try
            {
                await Task.Delay(5000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (ct.IsCancellationRequested || _listener is not null)
            {
                return;
            }

            attempt++;

            if (TryBind(ct, out _, quiet: true))
            {
                _log.Info("ONet", $"TCP {Port} 监听已恢复（第 {attempt} 次重试成功，端口占用已解除）");

                if (!IsDataBusChannel && Port == DefaultPort)
                {
                    StartProbeListenerAsync(ct);
                }

                return;
            }

            // 每分钟提醒一次，别把日志刷满
            if (attempt % 12 == 0)
            {
                _log.Warn("ONet", $"TCP {Port} 仍被占用（第 {attempt} 次重试）："
                                  + DescribeOwners(LocalNetGuard.DescribePortOwners(Port))
                                  + " —— 退出官方 OPPO 互联 后会自动恢复，不必重启本程序");
            }
        }
    }

    /// <summary>
    /// 尝试以**独占**方式绑定并开始监听；返回 false 表示端口已被别的进程占用。
    ///
    /// <para>为什么要先试独占：带 <c>SO_REUSEADDR</c> 共享绑定时，一条入站连接交给哪个监听者
    /// 由系统决定，我们既不知道被抢走多少、也收不到被抢走的那部分 —— 出问题时毫无线索。
    /// 独占绑定失败是**可诊断**的状态：能直接告诉用户「官方客户端在跑，先关掉它」。</para>
    /// </summary>
    private static bool TryStartExclusive(TcpListener listener)
    {
        try
        {
            listener.Server.ExclusiveAddressUse = true;
            listener.Start();
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse
                                            or SocketError.AccessDenied)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            // 已经 bind 过（理论上不会走到这里）：交给调用方按共享处理。
            return false;
        }
    }

    /// <summary>10153 反向探测监听：连上即算通过，不收发应用层数据（`CloudProbeConnection` 同款）。</summary>
    private void StartProbeListenerAsync(CancellationToken ct)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Any, ProbePort);
            listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Start();

            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        var probe = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                        var from = probe.Client.RemoteEndPoint?.ToString() ?? "?";
                        _log.Info("ONet", $"收到反向探测连接：{from}（10153，连上即通过，不回任何数据）");

                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                            }
                            catch
                            {
                                // 停止中，直接放掉
                            }

                            probe.Dispose();
                        }, CancellationToken.None);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _log.Debug("ONet", $"10153 接受连接异常：{ex.GetType().Name}");
                    }
                }

                listener.Stop();
            }, ct);
        }
        catch (Exception ex)
        {
            // 官方客户端在跑时会占住 10153，占不到不影响主流程（只是角色反转时手机会探测失败）
            _log.Debug("ONet", $"10153 反向探测监听未起来：{ex.GetType().Name}");
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Debug("ONet", $"接受连接异常：{ex.GetType().Name}");
                continue;
            }

            // 用户断开过的对端：立刻关掉，不进握手（否则无感连接每 20s 就把「断开」顶回去）。
            var peerIp = client.Client.RemoteEndPoint is IPEndPoint ep
                ? PeerAddress.Normalize(ep.Address.ToString())
                : string.Empty;
            if (peerIp.Length > 0 && _refusedPeers.ContainsKey(peerIp))
            {
                if (_refuseLogged.TryAdd(peerIp, 0))
                {
                    _log.Info("ONet", $"{Port}：拒收 {peerIp} 的连入（用户已断开，点「连接」恢复）");
                }
                else
                {
                    _log.Debug("ONet", $"{Port}：拒收 {peerIp} 的连入（用户已断开）");
                }

                try { client.Close(); } catch { /* 关一条刚拒收的连接失败无所谓 */ }
                continue;
            }

            // [安全] 本实例已有已认证且存活的活跃会话时，拒绝其它 IP 的新连接。
            // 否则未认证连接会覆盖 _peerIp / 会话状态，甚至通过 ResetSessionState 冲掉正常手机的握手。
            if (peerIp.Length > 0 && HasConfirmedLiveFromOtherPeer(peerIp))
            {
                if (_refuseLogged.TryAdd($"live:{peerIp}", 0))
                {
                    _log.Warn("ONet", $"{Port}：已有已认证的活跃会话，拒绝其它对端 {peerIp} 连入（防状态劫持）");
                }
                else
                {
                    _log.Debug("ONet", $"{Port}：拒绝其它对端 {peerIp} 连入（已有活跃认证会话）");
                }

                try { client.Close(); } catch { /* 关一条刚拒收的连接失败无所谓 */ }
                continue;
            }

            if (ct.IsCancellationRequested)
            {
                try { client.Close(); } catch { /* 停止中 */ }
                break;
            }

            // [安全] 未认证连接单独限流：每源 IP 最多 MaxPreAuthPerIp 条、总计最多 MaxPreAuthClients 条。
            // 到总上限时回收最早一条未认证连接（绝不回收已认证会话，也不动它的状态），
            // 所以局域网里提前连 64 条空连接既占不满槽，也挡不住手机的新连接。
            if (!TryAdmitInboundPreAuth(client, peerIp, out var evictedPreAuth))
            {
                try { client.Close(); } catch { /* 关一条刚拒收的连接失败无所谓 */ }
                continue;
            }

            if (evictedPreAuth is not null)
            {
                // 先移出表并关掉，让被回收连接的读循环尽快退出；它自己 finally 里的释放是幂等的。
                _clients.TryRemove(evictedPreAuth, out _);
                _inboundHandshakes.TryRemove(evictedPreAuth, out _);
                try { evictedPreAuth.Close(); } catch { /* 已断开 */ }
            }

            if (_clients.Count >= MaxConcurrentClients)
            {
                ReleaseInboundPreAuth(client);
                LogThrottledWarning(ref _lastConnectionLimitLogTicks,
                    $"{Port}：并发连接已达上限 {MaxConcurrentClients}，拒收新连入");
                try { client.Close(); } catch { /* 关一条刚拒收的连接失败无所谓 */ }
                continue;
            }

            _clients[client] = 0;
            StartInboundHandshakeWatchdog(client, ct);
            // 不用 ct 作为 Task.Run 的取消令牌：避免刚好在 accept 后取消时任务根本不执行，
            // 导致 _clients / _inboundHandshakes 里的条目和 socket 泄漏。
            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    /// <summary>
    /// 登记一条未认证入站连接。返回 false = 该来源 IP 的未认证连接已满，应拒收。
    /// 总槽满时通过 <paramref name="evicted"/> 交出最旧的一条未认证连接供调用方关闭。
    /// </summary>
    private bool TryAdmitInboundPreAuth(TcpClient client, string peerIp, out TcpClient? evicted)
    {
        evicted = null;
        if (peerIp.Length == 0)
        {
            return false;
        }

        lock (_preAuthLock)
        {
            _preAuthByIp.TryGetValue(peerIp, out var sameIpCount);
            if (sameIpCount >= MaxPreAuthPerIp)
            {
                LogThrottledWarning(ref _lastPreAuthLimitLogTicks,
                    $"{Port}：{peerIp} 未认证连接已达上限 {MaxPreAuthPerIp}，拒收新连入");
                return false;
            }

            if (_preAuthClients.Count >= MaxPreAuthClients)
            {
                TcpClient? oldest = null;
                long oldestTicks = long.MaxValue;
                foreach (var pair in _preAuthClients)
                {
                    if (pair.Value.AcceptedTicks < oldestTicks)
                    {
                        oldestTicks = pair.Value.AcceptedTicks;
                        oldest = pair.Key;
                    }
                }

                if (oldest is null)
                {
                    return false;
                }

                RemovePreAuthLocked(oldest);
                evicted = oldest;
                LogThrottledWarning(ref _lastPreAuthLimitLogTicks,
                    $"{Port}：未认证连接已达上限 {MaxPreAuthClients}，回收最早一条未认证连接（不影响已认证会话）");
            }

            _preAuthClients[client] = new PreAuthSlot
            {
                PeerIp = peerIp,
                AcceptedTicks = DateTime.UtcNow.Ticks,
            };
            // 回收的可能恰好是同一 IP 的旧连接，这里重新取一次计数，避免多算。
            _preAuthByIp.TryGetValue(peerIp, out var currentCount);
            _preAuthByIp[peerIp] = currentCount + 1;
            return true;
        }
    }

    private void RemovePreAuthLocked(TcpClient client)
    {
        if (!_preAuthClients.Remove(client, out var slot))
        {
            return;
        }

        if (_preAuthByIp.TryGetValue(slot.PeerIp, out var count))
        {
            if (count <= 1)
            {
                _preAuthByIp.Remove(slot.PeerIp);
            }
            else
            {
                _preAuthByIp[slot.PeerIp] = count - 1;
            }
        }
    }

    /// <summary>释放未认证槽（幂等）：认证成功、被回收或连接退出时调用。</summary>
    private void ReleaseInboundPreAuth(TcpClient client)
    {
        lock (_preAuthLock)
        {
            RemovePreAuthLocked(client);
        }
    }

    /// <summary>
    /// 把一条连接登记为「已认证活跃会话」：只有这里才会改对外的 _peerIp / _peerDeviceId、
    /// 递增 HasActivePeer 计数并通知 UI「已连接」。未认证连接不再触碰这些实例状态。
    /// </summary>
    private bool MarkConnectionTrusted(TcpClient client, ScpSessionState scp, string? deviceId, string peer, string? peerIp = null)
    {
        if (scp.CountedAsTrusted)
        {
            return true;
        }

        scp.CountedAsTrusted = true;
        scp.Trusted = true;
        ReleaseInboundPreAuth(client);

        var ip = PeerAddress.Normalize(peerIp ?? scp.PeerIp);
        if (ip.Length > 0)
        {
            _peerIp = ip;
            scp.PeerIp = ip;
        }

        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            _peerDeviceId = NormalizePeerDeviceId(deviceId);
        }

        WinChannelReady = false;
        Interlocked.Increment(ref _activeConnections);

        // 新会话开始时复位 AF 控制面诊断字典，避免上一轮/未认证阶段的残留统计带入本轮。
        lock (_afControlGate)
        {
            _afControlCounts.Clear();
            _afControlLines = 0;
        }

        try
        {
            PeerStateChanged?.Invoke(this, $"已连接 {peer}");
        }
        catch (Exception ex)
        {
            _log.Exception("ONet", ex, "PeerStateChanged（已连接）处理失败（不影响连接）");
        }

        return true;
    }

    private void StartInboundHandshakeWatchdog(TcpClient client, CancellationToken ct)
    {
        _inboundHandshakes[client] = 0;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(InboundHandshakeTimeout, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!_inboundHandshakes.TryRemove(client, out _))
            {
                return;
            }

            LogThrottledWarning(ref _lastHandshakeTimeoutLogTicks,
                $"{Port}：入站连接 {InboundHandshakeTimeout.TotalSeconds:0}s 内未完成首轮握手，强制断开");
            try
            {
                client.Close();
            }
            catch
            {
                // 已断开
            }
        }, CancellationToken.None);
    }

    private void MarkInboundHandshakeComplete(TcpClient client)
    {
        _inboundHandshakes.TryRemove(client, out _);
    }

    private void LogThrottledWarning(ref long lastTicks, string message)
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref lastTicks);
        if (now - last < TimeSpan.FromSeconds(30).Ticks
            || Interlocked.CompareExchange(ref lastTicks, now, last) != last)
        {
            return;
        }

        _log.Warn("ONet", message);
    }

    /// <summary>
    /// 设备库里的 Id 是 <c>scp-&lt;12位hex&gt;</c>，而 SCP SyncSecure / AF 认证里的 deviceId 是裸 12 位 hex。
    /// 主动拨号前必须去掉 <c>scp-</c> 前缀，否则 KSC 会按 <c>SCP-...</c> 另建一条，手机和 PC 用不同 KSC 导致 Rc 校验失败。
    /// </summary>
    private static string NormalizePeerDeviceId(string deviceId)
    {
        var value = deviceId.Trim();
        if (value.StartsWith("scp-", StringComparison.OrdinalIgnoreCase))
        {
            value = value[4..];
        }

        return value.ToUpperInvariant();
    }

    /// <summary>
    /// 主动连对端 10152 —— 官方 PC 那条 <c>request_connect_smart</c> 的等价物。
    ///
    /// 官方的「自动连接」最后一跳就是它（devicespace core-daemon.log 2026-10-30 21:31:37）：
    /// <code>
    /// [senseless_service] open_connection start, agent: AgentFound{ connect_address: "192.168.1.10:10152" }
    /// [connection_service] request_connect_smart remote_address: 192.168.1.10:10152, interact_type: Senseless
    /// [connection_service] create_connection_options start, is_server: false, scp_key_types: {Oobkey}
    /// [connection_service] … service_info: AgentClient { channel_name: "active_connection",
    ///                        namespace: "com.heytap.accessory" }
    /// </code>
    /// 即：**PC 主动拨号、自认 client**，首帧就是 hello —— channel_name / namespace 与被动方向一模一样，
    /// 只有 <c>is_server</c> 反了过来。
    ///
    /// <para><b>[!] 注意 <c>scp_key_types: {Oobkey}</c> 是官方的选择，不是我们的。</b>我们只实现了
    /// Ukey2，所以 cmd=1 的 <c>#2</c> 必须声明 <c>UKEY2(1)</c>。填 <c>2(Oobkey)</c> 不只是会被
    /// 「协商不匹配」：手机 <c>sg/g0.java</c> 见到 2 会把 SCP 状态机切到 Oobkey、等我们发
    /// <c>OOBKEY_BUILD(5)</c>，我们发的是 <c>UKEY2_INIT(3)</c>，于是回
    /// <c>msgType not matched: UKEY2_INIT vs OOBKEY_BUILD</c> 并**立刻断 TCP**
    /// （2026-11-02 20:2x 连撞 10 轮，一轮都没连上）。历史上曾用 <c>#7 linkType=USB(3)</c>
    /// 走手机自动接受分支；该兼容路径当前由
    /// <see cref="OnetCodec.OfficialUsbLinkTypeEnabled"/> 关闭，见 <see cref="OnetCodec.SyncLinkType"/>。</para>
    ///
    /// 握手顺序不需要猜，<see cref="OnetCodec.BuildHello"/> 的抓包注释写得很明确：
    /// 「谁先连谁先发，对端必须在 5 秒内回同一结构」。所以：
    ///   我们 hello（序号 = 64 位随机数）→ 对端 hello（序号 = 我们的 + 1）→ 我们 cmd=1 设备信息
    ///   → 之后与被动方向共用同一套读循环（cmd=3 SCP → AF 认证 → DataBus）。
    ///
    /// 返回 true 只代表「拨号 + 首帧发出去了」，会话是否被对端接受看后续日志。
    /// </summary>
    /// <param name="peerDeviceId">
    /// 对端 12 位 hex deviceId（SDP 的 PDID）。主动方向由我们先发 SyncSecure，
    /// 而 KSC 是按对端 deviceId 持久化的 —— 不知道它就只能拿本机 id 当键，下次对不上。
    /// </param>
    public async Task<bool> ConnectPeerAsync(string address, int port = DefaultPort, string? peerDeviceId = null, CancellationToken ct = default, int linkType = -1)
    {
        // DataBus 实例（46999）连上后要由**我们**发 PD OFFER，方向与这里完全相反，别混用。
        if (IsDataBusChannel)
        {
            _log.Warn("ONet", "这是 DataBus 专用实例，主动连接要走主通道（10152）实例，已忽略");
            return false;
        }

        if (!IPAddress.TryParse(address, out _))
        {
            _log.Warn("ONet", $"主动连接已跳过：地址不是 IP（{address}）");
            return false;
        }

        // [安全] 已有其它 IP 的已认证活跃会话时不主动再拨，避免覆盖共享的握手术状态。
        if (HasConfirmedLiveFromOtherPeer(PeerAddress.Normalize(address)))
        {
            _log.Warn("ONet", $"主动连接 {address} 已跳过：已有其它对端的已认证活跃会话");
            return false;
        }

        var target = $"{address}:{port}";
        var client = new TcpClient { NoDelay = true };

        // 调用方没给 token 时挂到实例的停止信号上，否则 Dispose 之后这条主动连接还会孤零零挂着。
        var token = ct.CanBeCanceled ? ct : _cts?.Token ?? CancellationToken.None;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            await client.ConnectAsync(address, port, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            client.Dispose();

            // 「未应答」不写「失败」：下面 DeviceDiscoveryService 的日志过滤器会把含「失败」的行提成 Warn。
            _log.Info("ONet", $"主动连接 {target} 未应答：{ex.GetType().Name}"
                              + "（对端可能没在 10152 上监听，或不在同一网段）");
            return false;
        }

        try
        {
            var stream = client.GetStream();

            // 发起方自选序号；对端要回「收到的值 + 1」。
            var sessionId = (ulong)Random.Shared.NextInt64(1, long.MaxValue);

            // [*] 方向位随角色翻：我们拨号 = 发起方 = 0x30。用 0x34 时手机一声不吭
            //（2026-11-01 09:39 三次实测：TCP 连上、发完 hello + 设备信息、5s 零字节）。
            // 握手状态按这条连接独立保存，不再写实例字段。
            var scp = new ScpSessionState
            {
                PeerIp = PeerAddress.Normalize(address),
                MyDirection = 0x30,
                ClientMode = true,
                OutgoingLinkType = linkType,
                PeerDeviceId = string.IsNullOrEmpty(peerDeviceId) ? null : NormalizePeerDeviceId(peerDeviceId),
            };

            // 只发 hello —— 官方（devicespace core-daemon 2026-10-30 21:31:37）的顺序是
            //   hello 66B → 对端 hello 66B → sync(cmd=1 设备信息) 53B → 对端 49B → 认证
            // 之前把 cmd=1 跟 hello 一起连发，对端状态机还没等到我们的 hello 应答就被塞了 sync。
            var helloPayload = OnetCodec.BuildHello(sessionId, channel: OutgoingHelloChannel);
            var helloFrame = OnetCodec.Encode(scp.MyDirection, OnetCodec.FirstFrameFlags, helloPayload);
            _log.Info("ONet", $"hello 帧 {helloFrame.Length}B（官方同形 66B，channel={OutgoingHelloChannel}）：{Hex(helloFrame)}");

            await SendFrameAsync(stream, scp.MyDirection, OnetCodec.FirstFrameFlags,
                helloPayload, token).ConfigureAwait(false);

            _log.Info("ONet", $"已向 {target} 发 hello（序号 {sessionId}，方向位 0x{scp.MyDirection:X2}=发起方）"
                              + " —— 等对端回 hello");

            // 读循环丢后台：它与被动方向共用 HandleClientAsync，所以 SCP / AF 认证 / DataBus
            // 后续流程一行都不用重写。
            _clients[client] = 0;
            _ = Task.Run(() => HandleClientAsync(client, token, helloSentByUs: true, scp), CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            client.Dispose();
            _log.Warn("ONet", $"主动连接 {target} 首帧发送未成功：{ex.GetType().Name}");
            return false;
        }
    }

    /// <param name="helloSentByUs">
    /// true = 这条连接是我们主动拨过去的（见 <see cref="ConnectPeerAsync"/>），hello 已经由我们发出，
    /// 收到对端的 hello 时**不能再回**（对端回的序号是我们的+1，再回一轮会让手机认为我们没收到）。
    /// </param>
    /// <param name="precreatedScp">主动拨号方向已经建好的连接级握手状态；入站方向为 null，在这里新建。</param>
    private async Task HandleClientAsync(TcpClient client, CancellationToken ct, bool helloSentByUs = false, ScpSessionState? precreatedScp = null)
    {
        var peer = client.Client.RemoteEndPoint?.ToString() ?? "?";
        var peerIpValue = client.Client.RemoteEndPoint is IPEndPoint endPoint
            ? PeerAddress.Normalize(endPoint.Address.ToString())
            : string.Empty;

        // [安全] accept 到 Task.Run 之间可能刚好有活跃会话完成认证，这里再检查一次，
        // 且必须在登记任何会话状态之前退出。
        if (peerIpValue.Length > 0 && HasConfirmedLiveFromOtherPeer(peerIpValue))
        {
            _log.Warn("ONet", $"{Port}：拒绝 {peerIpValue} 的连入（已有其它对端的已认证活跃会话）");
            _clients.TryRemove(client, out _);
            _inboundHandshakes.TryRemove(client, out _);
            ReleaseInboundPreAuth(client);
            try { client.Close(); } catch { /* 已关闭 */ }
            return;
        }

        var localPort = client.Client.LocalEndPoint is IPEndPoint local ? local.Port : Port;

        // 握手状态属于这一条连接：未认证连接不再覆盖实例上的 _peerIp / 方向 / clientMode 等字段。
        var scp = precreatedScp ?? new ScpSessionState
        {
            PeerIp = peerIpValue,
            MyDirection = helloSentByUs ? (byte)0x30 : (byte)0x34,
            ClientMode = helloSentByUs,
        };

        _log.Info("ONet", helloSentByUs
            ? $"已主动连上对端：{peer}（本机 {localPort}，{(IsDataBusChannel ? "DataBus" : "主通道")}）"
            : $"收到连接：{peer} -> 本机 {localPort}（{(IsDataBusChannel ? "DataBus" : "主通道")}）");

        // 主动拨号是我们自己发起的会话，沿用原来「TCP 连上就算活跃」的语义，避免自动连接重复拨号；
        // 入站连接必须等 SCP/AF 认证通过后才会进入 MarkConnectionTrusted。
        if (helloSentByUs)
        {
            MarkConnectionTrusted(client, scp, scp.PeerDeviceId, peer, peerIpValue);
        }

        var pending = new List<byte>(8192);
        var buffer = new byte[8192];

        // 注意：手机在 SCP 之后还会再连一条 **DATATRANS 数据通道**，实测走的是 DataBus 专用端口 46999
        //（不是主通道 10152），由独立实例的 IsDataBusChannel 识别，走 PD 握手而非 ONet 帧。
        // 主通道实例不要在这里清 SCP 状态，否则同一条连接后续的密文帧会解不开，
        // 所以延迟到「收到第一条真正的 ONet 帧」时再初始化本次会话。
        var sessionStarted = false;
        var rawLogged = false;

        // 本次连接的 AF 会话。**故意抬到 try 外面**：连接掉线时要在 finally 里按它注销
        // DataBus 投递通道（见 ClearBusSink），否则 screen_cast_disconnect 会对着一条死连接发。
        AfSession? thisAf = null;

        // 抬起这条连接的流，finally 里要把文件通道注销掉（不能留着死流给 file.* 写）。
        NetworkStream? thisStream = null;

        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                thisStream = stream;

                var dataChannel = false;
                var firstRead = true;

                // 每一条连接自己的 AF 认证上下文（不要把 KSC/挑战值放到字段上：
                // ONet 连接与 DATATRANS 连接是两个并发 Task）。
                var af = new AfSession();
                thisAf = af;

                while (!ct.IsCancellationRequested)
                {
                    int read;

                    if (firstRead)
                    {
                        firstRead = false;

                        // 手机的 DATATRANS 数据通道连上后**不说话**，等 PC 先发 PD OFFER；
                        // ONet 连接则会在几毫秒内发 hello。所以：DataBus 专用实例 + 300ms 静默 => 数据通道。
                        //
                        // 主动拨号（helloSentByUs）时给 2.5 秒：我们 hello 已经发出，对端要么回 hello、
                        // 要么直接进 cmd=3。2.5 秒一声不吭就当它不收这条会话，主动断开收回连接数 ——
                        // 否则 HasActivePeer 会永远为真，自动连接再也不会重试。
                        // [*] 原来是 5s：真机上「手机不回 hello」一次就白等 5s，连试两轮就 10s，
                        //   用户看到的就是「自动连接很慢」（2026-11-03 21:36:01/06 两次 5s）。
                        //   本地网络 hello 往返 <100ms，2.5s 已有 25 倍余量。
                        var probeMs = helloSentByUs ? 2500 : 300;
                        try
                        {
                            using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            probe.CancelAfter(TimeSpan.FromMilliseconds(probeMs));
                            read = await stream.ReadAsync(buffer.AsMemory(), probe.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            if (helloSentByUs)
                            {
                                _log.Warn("ONet", $"主动连接 {peer} 后 {probeMs}ms 对端一声没吭 —— "
                                                  + "断开重试（它不收我们主动发起的会话，或 hello 方向不对）");
                                break;
                            }

                            // 只认 DataBus 专用实例（46999），不再看 _scpChannelKey。
                            // 该字段是**上一条连接**残留的 SCP 通道密钥，且属于实例而非连接：
                            // 手机 A 连过并断开后，B 在 10152 上静默 300ms 就会被误判成数据通道，
                            // 被塞一个 PD OFFER，B 解析不了直接超时断开
                            //（现象：A 能连、换 B 连不上，重启/清数据后恢复）。
                            if (IsDataBusChannel)
                            {
                                dataChannel = true;
                                await SendPdOfferAsync(stream, ct).ConfigureAwait(false);
                                _log.Info("ONet", $"数据通道（{peer}，对端 {scp.PeerDeviceId ?? _peerDeviceId ?? "?"}）："
                                                  + $"已发 PD OFFER（{BuildPdOfferPayload(BuildPeerId(LocalDeviceId), CurrentName).Length}B, version=2, name={CurrentName}）");
                            }

                            read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        // 主动方向加空闲超时：对端收下连接却一句话不说时，否则这条连接会一直挂着，
                        // HasActivePeer 恒真，自动连接再也不会重试（09:39 那轮的教训）。
                        if (helloSentByUs)
                        {
                            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            idle.CancelAfter(TimeSpan.FromSeconds(12));
                            try
                            {
                                read = await stream.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            {
                                _log.Warn("ONet", $"主动连接 {peer} 已 12s 没有收到任何帧 —— 断开重试");
                                // 通知 discovery 计一次真实失败（ConnectPeerAsync 已返回 true，
                                // 否则 _connectFails 永远不涨、退避永远从 5s 起步 = 无限重试循环）。
                                //
                                // [!!!] 必须用**这条连接自己的 peer**，不能用实例字段 _peerIp：
                                //   并发拨号时 _peerIp 已被后一次拨号覆盖 —— 2026-11-04 实测
                                //   10.1.1.10(本机另一张网卡) 超时，失败却被记到 192.168.1.10
                                //   （手机）头上，手机的退避被无端推到 40s，表现就是「连不上」。
                                var timeoutIp = peerIpValue;
                                if (timeoutIp.Length == 0)
                                {
                                    timeoutIp = PeerAddress.Normalize(peer);
                                }

                                if (timeoutIp.Length > 0)
                                {
                                    ActiveDialTimeout?.Invoke(timeoutIp);
                                }

                                break;
                            }
                        }
                        else if (dataChannel)
                        {
                            // [!!!] 手机拨进来的 DataBus 连接（46999）原来**没有空闲超时**。
                            //   2026-12-07 实测：12:44:21 之后对端一帧不再发（见 af-frames 最后一帧 t=255），
                            //   可 TCP 一直是 ESTABLISHED，于是 HasActivePeer 恒为真 ——
                            //   手机→PC 剪贴板、新通知全断，程序却以为自己还连着：既不重连也不报错，
                            //   主日志里连一行「断开」都没有（用户看到的就是「剪贴板突然不同步了」）。
                            //   健康时手机每 ~7s 就来一轮（12-07 实测每轮 14 帧），
                            //   90s ≈ 13 轮一帧没有只能判僵死：主动断开，让 discovery 重拨重建会话。
                            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            idle.CancelAfter(TimeSpan.FromSeconds(DataBusIdleTimeoutSeconds));
                            try
                            {
                                read = await stream.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            {
                                _log.Warn("ONet", $"DataBus {peer} 已 {DataBusIdleTimeoutSeconds}s 没有任何上行帧"
                                                  + "（TCP 仍 ESTABLISHED，但对端已静默）—— 判定会话僵死，主动断开等重连");
                                break;
                            }
                        }
                        else
                        {
                            read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                        }
                    }

                    if (read <= 0)
                    {
                        break;
                    }

                    pending.AddRange(buffer.AsSpan(0, read).ToArray());

                    if (dataChannel)
                    {
                        MarkInboundHandshakeComplete(client);
                        await DrainAfFramesAsync(stream, peer, pending, af, ct).ConfigureAwait(false);
                        if (af.Confirmed && !scp.CountedAsTrusted)
                        {
                            MarkConnectionTrusted(client, scp, af.PeerDeviceId, peer, peerIpValue);
                        }

                        continue;
                    }

                    // 不是 ONet 帧（首字节不是 0x40）：把原始字节打出来，便于排查
                    if (!rawLogged && pending.Count > 0 && pending[0] != OnetCodec.FrameMagic)
                    {
                        rawLogged = true;
                        var preview = pending.Take(Math.Min(pending.Count, 128)).ToArray();
                        _log.Info("ONet", $"非 ONet 数据（疑似 DATATRANS PD）{preview.Length}B: {Convert.ToHexString(preview).ToLowerInvariant()}");
                    }

                    var frames = OnetCodec.Decode(pending.ToArray(), out var consumed);
                    if (consumed > 0)
                    {
                        pending.RemoveRange(0, consumed);
                    }

                    if (frames.Count > 0 && !sessionStarted)
                    {
                        // [安全] 已有认证完成的活跃会话时，其它对端不能再用 ONet 帧进入会话状态机。
                        // 现在握手状态本身按连接隔离，ResetSessionState 也只清这条连接自己的状态。同一 IP 重连放行。
                        if (HasConfirmedLiveFromOtherPeer(peerIpValue))
                        {
                            _log.Warn("ONet", $"拒绝 {peerIpValue} 在活跃认证会话存续期间重置握手状态（{peer}）");
                            break;
                        }

                        sessionStarted = true;
                        MarkInboundHandshakeComplete(client);
                        scp.ResetHandshake();

                        // 主动拨号时 hello 是我们先发的，ResetHandshake 会把 HelloReplied 清零，
                        // 这里补回来 —— 否则收到对端回的 hello 会再回一条，两端互相回个没完。
                        if (helloSentByUs)
                        {
                            Interlocked.Exchange(ref scp.HelloReplied, 1);
                        }
                    }

                    foreach (var frame in frames)
                    {
                        Report(peer, frame, scp);

                        if (stream is not null)
                        {
                            try
                            {
                                await ReplyIfNeededAsync(stream, frame, ct, scp).ConfigureAwait(false);
                                // 入站主通道在 SyncSecure 审批通过后会把 scp.Trusted 置位；
                                // 到这里才登记为已认证会话（改 _peerIp、计数、通知 UI）。
                                if (scp.Trusted && !scp.CountedAsTrusted)
                                {
                                    MarkConnectionTrusted(client, scp, scp.PeerDeviceId, peer, peerIpValue);
                                }
                            }
                            catch (Exception ex)
                            {
                                _log.Info("ONet", $"回应失败：{ex.GetType().Name}: {ex.Message}");
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (Exception ex)
        {
            // [!] 原来是 Info：用户把日志类型全关掉时（12-07 settings.json 的 LogSaveCategories=[]），
            //   连接异常与断开这两条**唯一的掉线证据**会被一起丢掉 —— 只能改成 Warn（Warn 永远落盘）。
            _log.Warn("ONet", $"连接异常：{peer} {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // 临时私钥用完即丢（不落盘、不跨连接复用）；即使这条连接从未认证也要清掉自己的材料。
            if (scp.ScpPrivate is not null)
            {
                Array.Clear(scp.ScpPrivate);
                scp.ScpPrivate = null;
            }

            if (thisAf is not null)
            {
                ClearBusSink(thisAf);
                ClearLiveAf(thisAf);
            }

            if (thisStream is not null)
            {
                ClearFileStream(thisStream);
            }

            _clients.TryRemove(client, out _);
            _inboundHandshakes.TryRemove(client, out _);
            ReleaseInboundPreAuth(client);

            if (scp.CountedAsTrusted)
            {
                scp.CountedAsTrusted = false;
                var remaining = Interlocked.Decrement(ref _activeConnections);
                if (remaining <= 0)
                {
                    remaining = 0;
                    _peerIp = null;
                    _peerDeviceId = null;
                    WinChannelReady = false;
                }

                _log.Info("ONet", $"连接已断开：{peer}");

                // 掉线是排障关键证据：Warn 不受「保存哪些类型」筛选，所以真正的掉线必须走 Warn。
                // [!] 2026-12-10 降噪：主通道 10152 在 AF/WinChannel 注册完成后约 100ms 会被手机主动断掉
                //   （手机转用 DataBus 46999 承载通知/剪贴板），两次真机会话（10:07、15:12）现象完全一致。
                //   原来一律打 Warn，日志里就像是「又掉线了」，排障时把自己带偏。
                //   现在按「设备级是否还有通道」区分：还有通道 = 正常收尾打 Info；一条不剩 = 真掉线打 Warn。
                var channelName = IsDataBusChannel ? "DataBus" : "主通道";
                if (remaining > 0)
                {
                    _log.Info("ONet", $"[LINK] 通道关闭：{peer}（本机端口 {localPort}，{channelName}）"
                                       + $"—— 设备级会话仍在（还有 {remaining} 条通道）");
                }
                else
                {
                    _log.Warn("ONet", $"[LINK] 对端断开：{peer}（本机端口 {localPort}，{channelName}）"
                                       + "—— 设备级连接已断（最后一条通道）");
                }

                try
                {
                    PeerStateChanged?.Invoke(this, $"已断开 {peer}");
                }
                catch (Exception ex)
                {
                    _log.Exception("ONet", ex, "PeerStateChanged（已断开）处理失败（不影响其它连接）");
                }
            }
            else
            {
                // 未认证连接：从未对外暴露过连接状态，关闭时也不通知 UI。
                // 若它曾推进到 AF 确认但还没来得及登记就异常退出，且当前没有别的活跃会话，清掉可能的半成品身份。
                if (Volatile.Read(ref _activeConnections) == 0)
                {
                    _peerIp = null;
                    _peerDeviceId = null;
                }

                _log.Debug("ONet", $"未认证连接已关闭：{peer}");
            }
        }
    }

    /// <summary>
    /// DATATRANS 数据通道的 PD（peer discovery）OFFER。**逐字节对照官方 107B 抓包**
    /// （官方抓包，PC->手机首帧）：
    /// <code>
    ///  0    1B  EPI_OFFER = 01
    ///  1    1B  0
    ///  2    1B  protocolVersion = 2
    ///  3   36B  ASCII peerId（OAFP_M + 30 hex）
    /// 39    1B  sapLayerModes = 0x20
    /// 40    1B  featureParamsCount = 0x0D（13 个）
    /// 41   27B  定长参数块（官方原样）
    /// 68    1B  00
    /// 69    nB  设备信息 TLV：08=设备名 / 07=厂商 / 06=型号
    ///      --    0a 06 0c 04 结尾
    /// </code>
    ///
    /// [*] 2026-10-30 实测：之前发的是 41B、featureParamsCount=0 的「最小 OFFER」，
    ///   虽然手机照样回 OFFER_ANSWER，但带不出设备名与特性位——手机端
    ///   `SynergyDeviceInfo.name` 为空、且能力字段一个都落不了库（手机日志
    ///   `PTSessionDetails: Session Details not present for 853`）。设备名正是
    ///   从这里 tag 0x08 带过去的（官方值 "lisky" 与本机主机名一致）。
    /// </summary>
    private async Task SendPdOfferAsync(NetworkStream stream, CancellationToken ct)
    {
        var payload = BuildPdOfferPayload(BuildPeerId(LocalDeviceId), CurrentName);

        var frame = new byte[2 + payload.Length];
        frame[0] = (byte)(payload.Length >> 8);
        frame[1] = (byte)payload.Length;
        payload.CopyTo(frame, 2);

        await stream.WriteAsync(frame.AsMemory(), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>构造官方同款 PD OFFER（正常情况 107B；名字长度不同时按 TLV 自适应）。</summary>
    public static byte[] BuildPdOfferPayload(string peerId, string deviceName)
    {
        // 41..67 的定长参数块，官方原样（含义未定，照抄）
        var fixedParams = Convert.FromHexString(
            "01001000000303fe04271002fffb05000a0b020d010e0000000000");

        var name = Encoding.UTF8.GetBytes(deviceName);
        var manufacturer = Encoding.ASCII.GetBytes("manufa-test");   // 官方实发值
        var product = Encoding.ASCII.GetBytes("product-test");        // 官方实发值

        var buffer = new List<byte>(128)
        {
            1,      // EPI_OFFER
            0,
            2,      // protocolVersion = 2（官方值；之前误用 10）
        };

        var peer = Encoding.ASCII.GetBytes(peerId);
        var peerFixed = new byte[36];                  // 定长 36B：官方 OAFP_M + 30 hex
        Array.Copy(peer, peerFixed, Math.Min(peer.Length, 36));
        buffer.AddRange(peerFixed);

        buffer.Add(0x20);                     // sapLayerModes
        buffer.Add(0x0D);                     // featureParamsCount = 13
        buffer.AddRange(fixedParams);
        buffer.Add(0x00);

        buffer.Add(0x08);                     // tag 0x08 = 设备名
        buffer.Add((byte)name.Length);
        buffer.AddRange(name);

        buffer.Add(0x07);                     // tag 0x07 = 厂商
        buffer.Add((byte)manufacturer.Length);
        buffer.AddRange(manufacturer);

        buffer.Add(0x06);                     // tag 0x06 = 型号
        buffer.Add((byte)product.Length);
        buffer.AddRange(product);

        buffer.AddRange(new byte[] { 0x0A, 0x06, 0x0C, 0x04 });

        return buffer.ToArray();
    }


    /// <summary>
    /// peerId 是 36 字节定长 ASCII（<c>OAFP_</c> + 1 位字母 + 30 位大写 hex），与官方 PC 的
    /// <c>OAFP_M00000000000010D82EDB26004D86FE</c> 同形；由本机 PDID 稳定派生，保证重连不变。
    /// DataBus 的会话里必须报同一个值，否则手机会把它当成另一个邻居。
    /// </summary>
    public static string BuildPeerId(string deviceId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(deviceId));
        return "OAFP_M" + Convert.ToHexString(hash.AsSpan(0, 15));
    }

    /// <summary>
    /// 数据通道的帧：<c>[u16 BE len][payload]</c>。PD 阶段 payload[0] 是消息类型（1~4）；
    /// L5 之后 payload[0] 是 AF 帧头。这里只负责把 PD / KSC 认证 / 后续 AF 帧分流。
    /// </summary>
    // ── AF（OAFP，46999）控制帧嗅探 2026-11-19 ──
    // 背景：官方抓包里 46999 这条 TCP 上除了
    //   `[2B channel][kind]` 的数据帧，还有一批 `[2B cmd]` 开头的**控制帧**：
    //   0x0008 服务注册（包名 + 32hex agentId + `system:streamtransfer;...` 分号服务名表）、
    //   0x0010 端口/能力清单、0x0004 服务连接、0x0011 认证、0x0100/0x0110/0x019c 心跳类。
    //   手机端「能不能把剪贴板推给 PC」完全取决于这条控制面上有没有
    //   `ClipBoardService` 这个 provider（ClipBoardConsumerImpl → PeerAgent channel →
    //   gRPC ClipBoardService/CopyToClip）。所以先把控制帧原样记下来，
    //   否则后面做 provider 只能靠猜。关掉：OHELPER_AF_CONTROL_LOG=0。
    private bool _afControlLog = Environment.GetEnvironmentVariable("OHELPER_AF_CONTROL_LOG") != "0";
    private readonly object _afControlGate = new();
    private readonly Dictionary<string, int> _afControlCounts = new();
    private int _afControlLines;

    /// <summary>AF 控制面诊断字典的上限：最多 64 类，防任意控制帧把内存撑大。</summary>
    private const int MaxAfControlKinds = 64;

    /// <summary>单条可打印串 / 去重 key 的最大长度，防止 64KB 明文整段进字典。</summary>
    private const int MaxAfControlRunChars = 64;
    private const int MaxAfControlKeyChars = 240;

    /// <summary>控制帧里所有可打印的长串（服务名/包名/端口表都在里面）。</summary>
    private static string PrintableRuns(ReadOnlySpan<byte> payload, int maxRuns = 6)
    {
        var runs = new List<string>(maxRuns);
        var current = new StringBuilder();
        foreach (var b in payload)
        {
            if (b >= 0x20 && b < 0x7F)
            {
                if (current.Length < MaxAfControlRunChars)
                {
                    current.Append((char)b);
                }

                continue;
            }

            if (current.Length >= 4)
            {
                runs.Add(current.ToString());
                if (runs.Count >= maxRuns)
                {
                    return string.Join(" | ", runs);
                }
            }

            current.Clear();
        }

        if (current.Length >= 4 && runs.Count < maxRuns)
        {
            runs.Add(current.ToString());
        }

        return string.Join(" | ", runs);
    }

    /// <summary>
    /// 记录 AF 控制帧。同一条（cmd + 明文串）只详细打一次，之后只累加计数 ——
    /// 心跳类帧每几十毫秒一条，不做去重会把日志淹掉。
    /// </summary>
    private void SniffAfControlFrame(string peer, byte[] payload, int length, bool authenticated)
    {
        if (!_afControlLog || payload.Length < 2)
        {
            return;
        }

        var cmd = (ushort)((payload[0] << 8) | payload[1]);
        var isControl = cmd is 0x0004 or 0x0008 or 0x0010 or 0x0011 or 0x0100
            or 0x0110 or 0x019c or 0x0200;
        if (!isControl)
        {
            return;
        }

        var runs = PrintableRuns(payload);
        // [安全] 未认证帧不能用自己的明文内容制造无限多个 key：
        // 未认证阶段只按 cmd 归类（最多 8 类），且不参与「剪贴板字样」放行分支。
        var clipboard = authenticated
                        && (runs.Contains("Clip", StringComparison.OrdinalIgnoreCase)
                            || runs.Contains("clipboard", StringComparison.OrdinalIgnoreCase));
        var key = authenticated ? $"0x{cmd:X4}|{runs}" : $"preauth|0x{cmd:X4}";
        if (key.Length > MaxAfControlKeyChars)
        {
            key = key[..MaxAfControlKeyChars];
        }

        var ordinal = 0;

        lock (_afControlGate)
        {
            if (!_afControlCounts.TryGetValue(key, out var seen)
                && _afControlCounts.Count >= MaxAfControlKinds)
            {
                key = "overflow";
                _afControlCounts.TryGetValue(key, out seen);
            }

            if (seen < int.MaxValue)
            {
                seen++;
            }

            _afControlCounts[key] = seen;
            ordinal = seen;

            if (ordinal > 3 && !clipboard)
            {
                return;
            }

            // 总量兜底：一轮会话最多 200 行，防止异常流量把日志撑爆
            if (++_afControlLines > 200)
            {
                return;
            }
        }

        var detail = LogSensitive.Enabled
            ? $"{(runs.Length > 0 ? " 明文：" + runs : " 无可打印串")} | {HexPreview(payload, 96)}"
            : string.Empty;
        _log.Info("AF", $"[AF-CTRL] cmd=0x{cmd:X4} {length}B（{peer}）第 {ordinal} 次{detail}");

        if (clipboard)
        {
            // 剪贴板相关：无论见过几次都留下来，这是「手机到底认不认我们的 provider」的唯一直接证据
            _log.Info("AF", $"[AF-CLIP] 控制帧里出现剪贴板字样 cmd=0x{cmd:X4} {length}B（{peer}）：{LogSensitive.Text(runs)}");
        }
    }

    /// <summary>
    /// AF 服务名：手机侧剪贴板 consumer 把**自己的类全名**当 serviceName 去找 provider
    /// （<c>ClipBoardServiceConsumer.getInstance(ctx)</c> → <c>findProvider()</c> →
    /// <c>configMethod("ClipBoardService/copyToClip", 1, 104, true)</c> → <c>findPeerAgents()</c>）。
    /// 所以 PC 必须把这串原样报给手机，手机才会向我们发 0x0004 建通道。
    /// </summary>
    private const string AfClipboardServiceName =
        "com.oplus.linker.synergy.wisetransfer.clipboard.icdf.consumer.ClipBoardServiceConsumer";

    /// <summary>
    /// 官方 Windows 端给剪贴板服务用的 ICDF 服务 id。证据：`C:\Program Files\Oppo Connect\daemon\pantaConnSDKDll.dll`
    /// 里的服务表字符串：`clipboardservice` → `app:clipboardservice`（版本 1.1），
    /// 同表还有 `fileservice` → `app:fileservice`、`inputservice` → `app:inputservice`、
    /// `infoservice` → `app:infoservice`、`notification_manager` → `icdf.IcdfNotificationManager`（1.0）。
    /// 手机侧反编译里搜不到这串（可能内联在 native 或另一包里），所以两条都报。
    /// </summary>
    private const string AfOfficialClipboardServiceId = "app:clipboardservice";

    // 注意：不要用「实例字段」记「已注册过服务」—— 手机重连会换一条 TCP，
    // 而服务注册是**每条连接**都要重报的（2026-11-20 14:00 真机：只报过第一次，
    // 后面 4 条重连都没报，init.capability.sync 发出去自然没有一条响应）。
    // 现在这个标记挂在 AfSession（每连接一个）上，见 DrainAfFramesAsync。

    /// <summary>
    /// 上一次给手机发 <c>process_cast_conflict</c> 的时刻（UTC）。**限频 30s**：
    /// 手机残留在「等 key」态时每 ~10s 重发 <c>req_odmf_key</c>，以前每条都回一条
    /// conflict，一轮能刷 214 条，等于不断让手机清场。
    /// </summary>
    private DateTime _lastForceStopUtc = DateTime.MinValue;

    /// <summary>
    /// 按**手机实测的** 0x0008 形状，把剪贴板服务报给手机（每轮只报一次）。
    ///
    /// <para>形状取自 2026-11-19 22:22:43 那条 72B 手机帧（同格式逐字节对齐）：</para>
    /// <code>
    /// 00 08 | 01 03 | FF FF FF FF | 01 | "&lt;服务名&gt;;"
    /// </code>
    /// <para>手机原帧是 <c>00 08 01 03 FF FF FF FF 03</c> + `system:streamtransfer;`
    /// `system:filetransfer;` `app:oshare.win.agent;`（3 个服务），我们把 count 改成 1、
    /// 只报剪贴板这一个名字 —— 不冒充 streamtransfer/filetransfer，免得手机真来建文件通道
    /// 而我们还没实现。关掉：<c>OHELPER_AF_CLIP_PROVIDER=0</c>。</para>
    /// </summary>
    private async Task AnnounceAfServicesAsync(NetworkStream stream, string peer, AfSession af, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("OHELPER_AF_CLIP_PROVIDER") == "0")
        {
            _log.Info("AF", "[AF-REG] 已关闭服务注册（OHELPER_AF_CLIP_PROVIDER=0）");
            return;
        }

        // ── 帧 1：官方 PC 端逐字那一帧（抓包 #6，95B）──
        // 00 08 | 01 02 | 00 00 00 00 | 04 | system:streamtransfer;system:filetransfer;
        //                                     app:unite.oplus.onet;app:oshare.win.agent;
        // [!!!] 必须报 system:filetransfer：官方 抓包 里 PC 一上报这四个服务，手机随后才在
        //   0x019C 上应答 file.*（同一条连接，23s 内就回了 init.capability.sync）。
        //   我们早先「只报剪贴板、不冒充 filetransfer」的做法，直接导致手机不给这条会话
        //   挂文件服务 ⇒ file.* 发出去一条响应都没有（2026-11-20 真机日志实证）。
        await SendServiceAnnounceAsync(
            stream, peer, af,
            new[]
            {
                "system:streamtransfer;",
                "system:filetransfer;",
                "app:unite.oplus.onet;",
                "app:oshare.win.agent;",
            },
            roleByte: 0x02,
            tag: "[AF-REG] 官方四服务",
            ct).ConfigureAwait(false);

        // ── 帧 2：剪贴板 ICDF 服务（沿用已验证能收到手机 clipboard_data 的那一帧形状）──
        await SendServiceAnnounceAsync(
            stream, peer, af,
            new[] { AfClipboardServiceName + ";", AfOfficialClipboardServiceId + ";" },
            roleByte: 0x03,
            tag: "[AF-REG] 剪贴板服务",
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 发一帧 <c>0x0008 kind=01</c> 服务注册：<c>00 08 | 01 &lt;role&gt; | 4B deviceId | N | "名;名;…"</c>。
    ///
    /// <para>取证（抓包 <c>easytshark_2026-11-19</c>）：
    /// PC→PH #6 = <c>00 5d 00 08 01 02 00 00 00 00 04 …</c>（role=02、deviceId 全 0、4 个服务）；
    /// PH→PC #9 = <c>00 5d 00 08 01 03 00 00 00 00 04 …</c>（role=03）。role 是角色位，PC 侧取 02。</para>
    /// </summary>
    private async Task SendServiceAnnounceAsync(
        NetworkStream stream,
        string peer,
        AfSession af,
        IReadOnlyList<string> names,
        byte roleByte,
        string tag,
        CancellationToken ct)
    {
        var body = new List<byte>();
        foreach (var n in names)
        {
            body.AddRange(Encoding.ASCII.GetBytes(n));
        }

        var payload = new byte[2 + 2 + 4 + 1 + body.Count];
        payload[0] = 0x00;
        payload[1] = 0x08;              // cmd
        payload[2] = 0x01;              // 子类型：服务名申报
        payload[3] = roleByte;          // 角色位（PC=02，手机自报=03）
        payload[4] = 0x00;              // 4B deviceId：全 0（官方 PC 原帧就是 00 00 00 00）
        payload[5] = 0x00;
        payload[6] = 0x00;
        payload[7] = 0x00;
        payload[8] = (byte)names.Count; // 服务个数
        body.CopyTo(payload, 9);

        var frame = new byte[2 + payload.Length];
        frame[0] = (byte)(payload.Length >> 8);
        frame[1] = (byte)payload.Length;
        payload.CopyTo(frame, 2);

        // 这条会话的写口是串行的（AfSession.WriteLock），注册帧不能插到别的帧中间。
        await af.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            _log.Info("AF", $"{tag} 已注册（{peer}，{frame.Length}B）：{string.Join(" | ", names)}"
                              + $" | {HexPreview(payload, 96)}");
        }
        catch (Exception ex)
        {
            _log.Warn("AF", $"{tag} 注册帧发送失败（{peer}）：{ex.Message}");
        }
        finally
        {
            af.WriteLock.Release();
        }
    }

    private async Task DrainAfFramesAsync(NetworkStream stream, string peer, List<byte> pending, AfSession af, CancellationToken ct)
    {
        // 依据见 AnnounceAfServicesAsync 的注释：手机是 consumer，找不到 provider 就永远不推剪贴板；
        // 文件 API 同理，没报 system:filetransfer 手机就不在 0x019C 上应答 file.*。
        //
        // [!] 但**不能在这里抢跑**：DrainAfFramesAsync 是在 PD 阶段就被调起来的，这时 AF 认证（L5）
        //   还没完成。2026-11-20 14:08 真机实证——我们在 PD OFFER 之后 27ms 就发了四服务帧，
        //   手机会在 0.1s 内直接 RST 整条连接（"远程主机强迫关闭了一个现有的连接"）。
        //   官方顺序是：PH 问端口表(0x0010) → PC 回 → PC 报服务(0x0008)，见
        //   MaybeAnnounceServicesAsync（由端口表应答 / 认证确认的兜底定时器触发）。

        // 只有 AF 认证完成的连接才登记为活跃写口；PD 阶段/未认证连接绝不能抢占 _liveStream。
        if (af.Confirmed)
        {
            RememberLiveAf(stream, peer, af);
        }

        while (pending.Count >= 2)
        {
            var length = (pending[0] << 8) | pending[1];
            if (length is <= 0 or > 65535)
            {
                _log.Warn("ONet", $"数据帧长度异常（{peer}）：{length}，丢弃本连接缓冲");
                pending.Clear();
                return;
            }

            if (pending.Count < 2 + length)
            {
                return;   // 还没收全
            }

            var payload = pending.GetRange(2, length).ToArray();
            pending.RemoveRange(0, 2 + length);

            // AF 控制面（服务注册/连接/能力清单）原样留痕，见 SniffAfControlFrame 的注释。
            SniffAfControlFrame(peer, payload, length, af.Confirmed);

            // [GATE] 认证完成前不解析任何业务内容，避免未认证连接伪造投屏意图 / 文件 API。
            if (af.Confirmed)
            {
                var plainText = Encoding.UTF8.GetString(payload);
                var intent = MatchCastIntent(plainText);
                if (intent is not null)
                {
                    _log.Info("ONet", $"[GATE] 明文里收到投屏字段 {intent}（{peer}，{length}B）");

                    if (intent == "phone_start_mirror")
                    {
                        PhoneStartMirrorSeen?.Invoke(peer);
                    }

                    CastIntentSeen?.Invoke(intent, peer);
                }
            }

            // —— 文件 API 通道（0x019C）——
            // 请求（PC→手机）是明文 `[019c][00][JSON]`；响应（手机→PC）是 `[019c][04][8B t][密文][16B tag]`。
            // 必须在下面 `IsEncryptedDbsUplink` 之前拦走：那条判据只看 payload[2]==0x04，
            // 会把文件响应也当成 DBS 上行，最后走进剪贴板解析、白白丢掉。
            // [安全] 认证完成前一律丢弃：以前 46999 静默 300ms 就会被当作数据通道，攻击者发一条
            //   伪造的 websocket.request/serverstart 即可触发文件推送并落盘。
            if (payload.Length >= 4 && payload[0] == 0x01 && payload[1] == 0x9C)
            {
                if (!af.Confirmed)
                {
                    if (Interlocked.Increment(ref _preAuthDropLogs) <= 3)
                    {
                        _log.Warn("ONet", $"丢弃 AF 认证完成前的文件 API 帧（{peer}，{length}B）");
                    }

                    continue;
                }

                HandleFileApiFrame(peer, payload, length, af);
                continue;
            }

            // —— 加密 DBS 上行必须先判，否则会被下面的 `case 4` 抢走 ——
            // 结构（官方抓包与我方实测同构）：`[2B channel][04][7×00][seq 1B][AES 密文]`
            //   官方 0bb4 04 00 00 00 00 00 00 00 1e …
            //   我方 04f4 04 00 00 00 00 00 00 00 15 …
            // 首字节经常正好是 0x04，于是每帧后面都会多打一条「PD PROBE_ANSWER 已收到」——
            // 那是**误判**（payload[0]==4 与 payloadKind 0x04 撞了），不是 PD 阶段在反复握手。
            if (IsEncryptedDbsUplink(payload))
            {
                // [安全] 认证完成前禁止解密/派发剪贴板、通知、投屏等业务帧；否则攻击者可在新连接上
                //   重放抓到的手机密文帧（旧代码用进程级静态 KSC/qcqs 解出并直接写剪贴板）。
                if (!af.Confirmed)
                {
                    if (Interlocked.Increment(ref _preAuthDropLogs) <= 3)
                    {
                        _log.Warn("ONet", $"丢弃 AF 认证完成前的 0x04 上行帧（{peer}，{length}B）");
                    }

                    continue;
                }

                // 这条流量每几百毫秒一条，投屏时几十秒能刷出上百行，把真正有用的 ODMF/投屏日志全淹了。
                // 所以只留首条 + 之后每 25 条一份摘要，其余降级到 Debug。
                if (++_dbsUplinkCount == 1 || _dbsUplinkCount % 25 == 0)
                {
                    _log.Info("ONet", $"加密 DBS 上行（{peer}）累计 {_dbsUplinkCount} 条，"
                                      + $"本条 {length}B channel=0x{payload[0]:X2}{payload[1]:X2} "
                                      + $"seq={payload[10]}（payloadKind=0x04，内容读不出；属正常通道流量）");
                }
                else
                {
                    _log.Debug("ONet", $"加密 DBS 上行（{peer}）{length}B seq={payload[10]}");
                }

                // 「内容读不出」这句以前是**结论**，其实是**没看**。先按次抽样 dump 一小段，
                // 判据：密文应当毫无结构（无 `{`、无 `Oplus_`、无可打印长串）；明文则一眼能认。
                if (LogSensitive.Enabled && _dbsUplinkDumpsLeft > 0 && Interlocked.Decrement(ref _dbsUplinkDumpsLeft) >= 0)
                {
                    _log.Info("ONet", $"DBS 上行抽样（{peer}）{length}B dump={Math.Min(DbsUplinkDumpBytes, length)}B："
                                      + HexPreview(payload, DbsUplinkDumpBytes));
                }

                // 全量落盘（env OHELPER_UPLINK_DUMP_FILE）：keystream 是按 seq 复用的，
                // 离线破解需要「同一 seq 的短帧密文」与「它的明文」成对出现 —— 3 条抽样远远不够。
                DumpUplinkFrame(payload, length);

                // 剪贴板取证：每帧都写 data\logs\af-frames-*.log（默认开，上限 400 帧），
                // 配合同文件的 #KEY 行（qcqs/ksc），离线就能用真数据把 AppCipher 解通。
                DumpAfCipherFrame(peer, payload);

                Breadcrumbs.Mark("frame.in", $"{length}B ch={payload[0]:X2}{payload[1]:X2} seq={payload[10]}");

                // [!!!] 官方 AppCipher（反编译 dl/a.java，classes3.dex）：手机上行 0x04 帧的**真实**加密。
                //   帧体 = [2B channel][1B 0x04][8B 计数 t][AES-GCM 密文][16B tag]
                //   d   = HMAC-SHA512(ksc, qcqs ‖ BE64(t))
                //   key = d[0:16]、iv = d[16:28]、aad = d[28:48]
                //   qcqs = qc ‖ qs（双方各自持有）⇒ **不需要账号密钥**。
                //   之前那套「UKey2 派生链 + KSC + ServerInit 滑窗」穷举注定零命中：KDF 用错了。
                //
                //   [!] qcqs 有两种候选：本连接自己的（认证时生成）+ 最近一次认证的静态快照。
                //   手机侧 cipher 是按 (sessionId, sessionId2) 共享的（zk.c），
                //   若它把 10152 的 AF 会话复用到 46999 上传数据，只有静态那份能命中 —— 两份都试，代价只是多一次 HMAC。
                // 解出来的明文（只有 AppCipher 命中时才有）—— 仅用于把「这条帧到底是什么」写进日志。
                // 依据：2026-11-21 全量解密取证（docs\分析-AF上行全量解密与req_odmf_key证伪-2026-11-21.md）。
                string? appClearText = null;

                var kscNow = af.Ksc ?? _uplinkKsc;
                if (kscNow is { Length: >= 16 })
                {
                    byte[]? hitPair = null;
                    byte[]? appPlain = null;
                    long appT = 0;

                    foreach (var pair in QcQsCandidates(af))
                    {
                        Breadcrumbs.Mark("aes.in", $"{length}B");
                        if (AfAppCipher.TryDecrypt(kscNow, pair, payload, out var plain, out var t))
                        {
                            hitPair = pair;
                            appPlain = plain;
                            appT = t;
                            break;
                        }
                    }
                    Breadcrumbs.Mark("aes.out", appPlain is null ? "miss" : $"hit {appPlain.Length}B");

                    if (appPlain is not null)
                    {
                        // 与候选池路径保持同一形态：解出的字节一律按 UTF-8 转文本再往下走
                        // （AF 业务体本身就是 JSON 文本，AfUplinkCrypto.TryDecrypt 也这么转）。
                        var appText = Encoding.UTF8.GetString(appPlain);
                        appClearText = appText;
                        if (!_appCipherOk)
                        {
                            _appCipherOk = true;
                            _log.Info("ONet", $"[CIPHER] AppCipher 命中（{peer}）：t={appT}，{length}B → {appPlain.Length}B 明文"
                                              + $"（{QcQsLabel(af, hitPair!)}）");
                        }

                        Breadcrumbs.Mark("cipher.hit", $"{length}B → {appPlain.Length}B");
                        HandleDecryptedUplink(peer, appText, length, "AppCipher");
                    }
                    else if (Interlocked.Increment(ref _appCipherFailLogs) <= 3)
                    {
                        _log.Info("ONet", $"[CIPHER] AppCipher 未命中（{peer}）{length}B seq={payload[10]} —— "
                                          + $"已试 {QcQsCandidates(af).Count} 组 qcqs，本机 ksc 与手机侧不一致时会一直这样");
                    }
                }

                // [!!!] 零点击路线的落点（2026-11-06）：把 payloadKind=0x04 的密文解成明文 DBS JSON。
                //   phone_start_mirror 是手机端「用户点了投屏」的唯一正式通知
                //   （MacSceneManager.java:1470，Oplus_MacConnect topic，值 {"phoneStartMirror":true}）。
                //   它点亮 PhoneStartMirrorSeen → AppServices.GrantCastLicense → CastPermitted 放行
                //   → rsp_odmf_key 才发出。连接建立时的队列 flush 不含这条 ⇒ 不会自动投屏。
                //
                //   [!] 2026-11-06 12:3x 实测：这台手机点投屏时发的是 622B/609B 小帧，
                //   800B / 2000B 那套长度判据全部失效 ⇒ 只能解密，别再回长度门上找办法。
                //   钥匙没有现成的，但有两组候选（UKey2 双向密钥 × ServerInit 里每个 16B 窗口），
                //   用 GCM 的 128-bit tag 当 oracle 试解，命中就缓存 —— 一次成功之后永久可用。
                if (_uplinkKey is null
                    && !_appCipherOk
                    && _uplinkKeyCandidates.Count > 0
                    && _uplinkIvCandidates.Count > 0
                    && Volatile.Read(ref _uplinkCrackAttempts) == 0)
                {
                    Interlocked.Exchange(ref _uplinkCrackAttempts, 1);

                    // ksc 排最前：手机在 sync_secure 里给的就是它，AF 认证层也用它做 HMAC，
                    // 是全链路里「双方确定共享、且我方确实持有」的唯一 16B 秘密。
                    var keyPool = new List<byte[]>(_uplinkKeyCandidates);
                    var kscForCrack = af.Ksc ?? _uplinkKsc;
                    if (kscForCrack is { Length: >= 16 })
                    {
                        keyPool.Insert(0, kscForCrack[..16]);
                    }

                    // AF 固定钥匙（SEEKER 角色的 0x123EAC42）：手机是这条连接的发起方，
                    // 若它没有同账号密钥，业务包加密只能落在这把固定钥匙上 —— 见 BuildFixedKeyCandidates。
                    // 放在 ksc 之后：ksc 是「双方确定共享」的唯一 16B，命中率理应最高。
                    keyPool.AddRange(AfUplinkCrypto.BuildFixedKeyCandidates());

                    if (AfUplinkCrypto.TryCrack(payload, keyPool, _uplinkIvCandidates,
                            out var cracked, out var crackedPlain))
                    {
                        _uplinkKey = cracked;
                        _log.Info("ONet", $"[DBS] 上行钥匙试解命中（{peer}）："
                                          + $"key={Convert.ToHexString(cracked!.Secret)} "
                                          + $"nonce={Convert.ToHexString(cracked.Iv)} "
                                          + $"候选 {keyPool.Count}×{_uplinkIvCandidates.Count}");
                        _log.Info("ONet", $"[DBS] 首条明文：{Truncate(crackedPlain.Replace("\n", " "), 200)}");
                    }
                    else
                    {
                        // 候选池只是历史兜底：AppCipher 已经失败才走到这里，命中率本来就低。
                        // 用 Debug，不再每轮握手都打 WARN；否则日志会被这条实验路径带偏。
                        _log.Debug("ONet", $"[DBS] 上行钥匙试解未命中（{peer}）："
                                           + $"{keyPool.Count} 个 key 候选 × "
                                           + $"{_uplinkIvCandidates.Count} 个 nonce 候选全失败 —— "
                                           + "AppCipher 未命中，候选池也无法补出钥匙");
                    }
                }

                var uplinkKey = _uplinkKey;
                // 两条解密路（AppCipher / 候选池）解出的明文都留一份，后面「内容门」要用。
                string? decryptedText = appClearText;
                if (uplinkKey is not null
                    && AfUplinkCrypto.TryDecrypt(payload, uplinkKey, out var uplinkPlain))
                {
                    decryptedText ??= uplinkPlain;
                    HandleDecryptedUplink(peer, uplinkPlain, length, "候选池");
                }

                // [!!!] 只有**大帧**才是真正的 `req_odmf_key`（判据见 LooksLikeOdmfKeyRequest）。
                //   这里原来是「收到任何加密上行就补发一次 rsp_odmf_key」—— 可是心跳也是加密上行、
                //   每 ~250ms 一条。后果（2026-11-01 08:52–08:53 真机三轮实证）：
                //     用户关窗 -> FinishCastAsync 拆掉 7236 -> 下一跳心跳（0.2~4s 内）
                //     -> HasLivePairedSession 已为 false -> 推 rsp -> 手机收到就**重新开始投屏**
                //     -> 新窗口自己弹出来。用户把它理解成「程序自动投屏，关也关不掉」。
                //   帧长是硬判据：官方抓包与我方抓包里 req_odmf_key 都是体 913B / 帧 915B，
                //   而同一条连接上其它上行只有 438 / 462 / 477 / 568B（见
                //   docs/投屏-下一步-重连抖动与投屏断点-2026-10-30.md §8.8）。
                // [!!!] 2026-11-20 21:40 —— 通知帧也是 6.8~9.4KB 的**大帧**，被这条纯长度判据当成了
                //   「用户点了投屏的要 key 请求」，日志里刷出一长串「手机来要 rsp_odmf_key」。
                //   用户的原话是「手机为什么一直在要 key，是不是不太对」—— 确实不对：那是 QQ 通知。
                //   刚解出通知的 500ms 内不看这条长度判据（_noticeFrameUtc 由 HandleDecryptedUplink 记）。
                // [!!!] 2026-11-21 —— **这条长度判据本身已经被证伪**，见
                //   docs\分析-AF上行全量解密与req_odmf_key证伪-2026-11-21.md：
                //   把 8376 条上行全量解开（0 失败）后发现，2.2~2.9KB 那批「大帧」解出来是
                //   {"dbs_msg_type":"msg_topic_sync"}（DBS 主题订阅/发布表），
                //   913B 那条是 {"key":"cast_ability_sync","msg_cmd":"phone_supportodmf_screenresolution"}，
                //   而明文里 `req_odmf_key` 出现 **0 次** —— 手机从来没用这个 key 跟我们说过话。
                //   2026-11-22 已把长度门换成**内容门**（ParseCastRequest）：判「解出的明文里有没有
                //   投屏字段」，913B 那条 cast_ability_sync 因此不再被回 rsp（原来它每 10s 让手机
                //   重开一整场投屏），而真请求即使一百来字节也不会漏。历史原因留档，别改回去。
                var recentlyNotice = DateTime.UtcNow - _noticeFrameUtc < TimeSpan.FromMilliseconds(500);

                // [内容门] 判据 = **解出的明文里有没有投屏字段**（ParseCastRequest），不再是帧长。
                //   长度门为什么必须走：913B 的 cast_ability_sync 每 10s 来一次，过长度门 ⇒ 每 10s
                //   回一次 rsp ⇒ 手机把整场投屏重开一遍；而用户真点投屏时 phone_start_mirror 只有
                //   一百来字节，永远达不到 800B ⇒ 真请求反而漏掉。两头都错，只能看内容。
                var castReq = ParseCastRequest(decryptedText);
                if (castReq is not null && !recentlyNotice)
                {
                    _log.Info("ONet", $"手机请求投屏（{peer}）{length}B —— 内容门命中：{castReq.Describe()}");

                    // 应用投屏的入口：带 component_name 的那条从这里往 UI 抛。
                    if (castReq.IsAppCast)
                    {
                        _log.Info("ONet", $"[CAST] 应用投屏请求：{castReq.ComponentName}"
                                          + $"（app={castReq.AppName ?? "?"}，mode={castReq.CastMode ?? "?"}）");
                    }

                    CastRequestParsed?.Invoke(castReq);

                    await MaybeResendOdmfKeyAsync(stream, af, peer, length, ct).ConfigureAwait(false);
                }
                else if (castReq is not null)
                {
                    // 认出是投屏请求，但刚解出通知（500ms 内）：通知帧里也可能带投屏字段的转义残留。
                    _log.Info("ONet", $"加密上行 {length}B —— 内容门命中，但刚解出通知（500ms 内）"
                                      + $"按通知闸门处理，不回 rsp{DescribeDecryptedContent(appClearText)}");
                }
                else
                {
                    // 过 600B 却没有投屏字段：老实现这里会把它当 req_odmf_key。
                    // 换机型后如果「手机点投屏 -> 一直不连 7236」，看这里打出的实际长度与明文，
                    // 判断是「字段名变了」还是「真没发」。
                    if (length >= 600)
                    {
                        _log.Info("ONet", $"加密上行 {length}B —— 明文里没有投屏字段，不回 rsp"
                                          + DescribeUplinkNoise(length)
                                          + DescribeDecryptedContent(appClearText));
                    }
                    else
                    {
                        _log.Debug("ONet", $"加密上行 {length}B 不是投屏请求，不回 rsp");
                    }
                }

                continue;
            }

            var type = payload[0];
            _log.Debug("ONet", $"数据帧（{peer}）type={type} len={length} hex={Convert.ToHexString(payload).ToLowerInvariant()}");

            switch (type)
            {
                case 2:
                    _log.Info("ONet", $"PD OFFER_ANSWER（{peer}）已收到 —— PD 阶段完成");
                    break;

                case 4:
                    _log.Info("ONet", $"PD PROBE_ANSWER（{peer}）已收到");
                    break;

                case AfSecurity.AuthRequestType when payload.Length == AfSecurity.AuthRequestLength:
                    await HandleAuthRequestAsync(stream, peer, payload, af, ct).ConfigureAwait(false);
                    break;

                case AfSecurity.AuthConfirmType when payload.Length == AfSecurity.AuthConfirmLength:
                    await HandleAuthConfirmAsync(stream, peer, payload, af, ct).ConfigureAwait(false);
                    break;

                default:
                    if (af.Confirmed)
                    {
                        await HandleAfDataFrameAsync(stream, peer, payload, af, ct).ConfigureAwait(false);
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// 手机（AF 客户端）发来的 KSC 认证请求（type=16）。PC 是 AF 服务端：
    /// 按 (deviceId, kscAlias) 查持久化 KSC -> 验 Rc -> 回 27B AUTH_RESPONSE（qs/ts/Rs）。
    /// 查不到 / 验不过时回 2B AUTH_KSC_ERROR（type=20），让手机立刻报错而不是干等 10 秒。
    /// </summary>
    private async Task HandleAuthRequestAsync(NetworkStream stream, string peer, byte[] payload, AfSession af, CancellationToken ct)
    {
        if (!AfSecurity.TryParseAuthRequest(payload, out var request))
        {
            _log.Warn("ONet", $"AF 认证请求解析失败（{peer}）len={payload.Length}");
            return;
        }

        if (!_kscStore.TryResolve(request.DeviceId, request.KscAlias, out var ksc, out var aliasMatched))
        {
            _log.Warn("ONet", $"AF 认证请求：KSC 库里没有 deviceId={request.DeviceId} alias={Hex(request.KscAlias)}，回 AUTH_KSC_ERROR");
            await SendAfAsync(af, stream, AfSecurity.BuildKscError(), ct).ConfigureAwait(false);
            return;
        }

        if (!aliasMatched)
        {
            _log.Warn("ONet", $"AF 认证请求：alias={Hex(request.KscAlias)} 不在库里，按 deviceId 兜底（手机复用了旧 alias）");
        }

        if (!AfSecurity.VerifyRequest(ksc, request))
        {
            _log.Warn("ONet", $"AF 认证请求 Rc 校验失败（{peer}）deviceId={request.DeviceId} alias={Hex(request.KscAlias)} —— 手机用的 KSC 和库里不一致，回 AUTH_KSC_ERROR");
            await SendAfAsync(af, stream, AfSecurity.BuildKscError(), ct).ConfigureAwait(false);
            return;
        }

        _log.Info("ONet", $"AF 认证请求通过（{peer}）deviceId={request.DeviceId} alias={Hex(request.KscAlias)} tc={request.Time} ts模式={AfSecurity.ServerTimeMode}");

        // DataBus 通道（第二条 TCP）不跑 SCP SyncSecure，PDID 只能从认证请求里拿；
        // 发布 DBS 时必须知道对端 PDID。
        af.Ksc = ksc;
        af.PeerDeviceId = request.DeviceId;
        af.PeerIp = PeerAddress.Normalize(peer);
        _uplinkKsc = ksc;      // 兼容跨实例复用的旧路径；本连接优先用 af.Ksc，且只在 af.Confirmed 后解密
        af.ClientChallenge = request.Challenge;
        af.ClientTime = request.Time;
        af.ServerChallenge = RandomNumberGenerator.GetBytes(8);
        af.ServerTime = AfSecurity.ResolveServerTime(request.Time);

        // [!!!] 官方 AppCipher 的 qcqs = qc ‖ qs（反编译 zk/b.java:219 / dl/a.java）。
        //   这条上行加密**不需要账号密钥**：qc 是手机 challenge、qs 是我方 challenge，
        //   双方都持有；之前解不开纯粹是 KDF 推导错了（不是 HKDF，是一次 HMAC-SHA512 切三段）。
        var qcqs = AfAppCipher.BuildQcQs(request.Challenge, af.ServerChallenge);
        af.UplinkQcQs = qcqs;
        _uplinkQcQsShared = qcqs;   // 静态快照：手机若把本连接的 cipher 复用到另一条 TCP 上，只有它能命中
        lock (_qcQsHistory)
        {
            if (!_qcQsHistory.Any(h => h.AsSpan().SequenceEqual(qcqs)))
            {
                _qcQsHistory.Add(qcqs);
                if (_qcQsHistory.Count > 16)
                {
                    _qcQsHistory.RemoveAt(0);   // 只留最近的，防止长跑进程把列表撑大
                }
            }
        }
        _log.Info("ONet", $"AppCipher 上下文就绪（{peer}）：qcqs={Hex(qcqs)} ksc={(ksc.Length >= 16 ? ksc.Length + "B" : "长度不足")} 历史候选={_qcQsHistory.Count}");
        DumpAfCipherKeys(peer, qcqs, ksc);

        var hmac = AfSecurity.ResponseHmac(ksc, af.ClientChallenge, af.ServerChallenge, af.ServerTime);

        var response = AfSecurity.BuildAuthResponse(af.ServerChallenge, af.ServerTime, hmac.AsSpan(0, 8));
        await SendAfAsync(af, stream, response, ct).ConfigureAwait(false);

        _log.Info("ONet", $"已回 AF AUTH_RESPONSE（{peer}）：qs={Hex(af.ServerChallenge)} ts={af.ServerTime} Rs={Hex(hmac.AsSpan(0, 8).ToArray())}");
    }

    /// <summary>
    /// 把 <c>qcqs</c> 候选顺序化：本连接 → 静态快照 → 本进程历史（最多 16 组）。
    /// 「内容相同则去重」，避免同一组做多次 HMAC。
    /// </summary>
    private List<byte[]> QcQsCandidates(AfSession? af = null)
    {
        var list = new List<byte[]>(4);
        void Add(byte[]? candidate)
        {
            if (candidate is not { Length: 16 })
            {
                return;
            }

            foreach (var existing in list)
            {
                if (existing.AsSpan().SequenceEqual(candidate))
                {
                    return;
                }
            }

            list.Add(candidate);
        }

        Add(af?.UplinkQcQs);
        Add(_uplinkQcQsShared);
        lock (_qcQsHistory)
        {
            foreach (var item in _qcQsHistory)
            {
                Add(item);
            }
        }

        return list;
    }

    /// <summary>日志用：命中是哪一份（null 表示「列出候选份数」）。</summary>
    private string QcQsLabel(AfSession? af, byte[]? pair)
        => pair is null
            ? $"候选 {QcQsCandidates(af).Count} 组"
            : ReferenceEquals(pair, af?.UplinkQcQs) ? "本连接" : "共享快照";

    /// <summary>
    /// 从解开的 DBS 明文里抽出 <c>key</c>，每个 key 只打一条 <c>[DBS-KEY]</c>。
    /// 剪贴板排查只关心「手机有没有推 <c>clipboard_data</c>」——有了 key 清单就不用逐帧翻密文。
    /// 兼容两种转义写法：<c>"key":"x"</c>（原生）与 <c>\"key\":\"x\"</c>（value 里再套一层 JSON）。
    /// </summary>
    private void NoteDbsKey(string peer, string text, int frameLength, string via)
    {
        if (text.Length < 16)
        {
            return;
        }

        var flat = text.IndexOf('\\') >= 0 ? text.Replace("\\\"", "\"") : text;
        const string needle = "\"key\":\"";
        var at = flat.IndexOf(needle, StringComparison.Ordinal);
        if (at < 0)
        {
            return;
        }

        var start = at + needle.Length;
        var end = flat.IndexOf('"', start);
        if (end <= start)
        {
            return;
        }

        var key = flat[start..end];
        if (key.Length is 0 or > 64)
        {
            return;
        }

        lock (_seenDbsKeys)
        {
            if (!_seenDbsKeys.Add(key))
            {
                return;
            }
        }

        _log.Info("DBS", $"[DBS-KEY] 手机推送 key={key}（{peer}，{frameLength}B，{via}）："
                          + Truncate(flat[start..Math.Min(flat.Length, start + 240)], 240));
    }

    /// <summary>
    /// 一条 <c>payloadKind=0x04</c> 上行帧被解开之后的统一落地：
    /// <c>phone_start_mirror</c> 门控 / <c>clipboard_data</c> 剪贴板 / 普通明文抽样日志。
    /// AppCipher（官方精确 KDF）与候选池（历史兜底）两条解密路径都走这里，避免两份判据漂移。
    /// </summary>
    /// <param name="peer">对端地址（日志用）。</param>
    /// <param name="text">解出的 UTF-8 文本（不是字节 —— 下游 <see cref="AfUplinkCrypto.IsStartMirror"/>
    /// 与 <see cref="DataBusProtocol.TryExtractClipboardText"/> 都按文本判据工作）。</param>
    /// <param name="frameLength">原始帧长（日志用）。</param>
    /// <param name="via">解密来源（AppCipher / 候选池），只进日志。</param>
    private void HandleDecryptedUplink(string peer, string text, int frameLength, string via)
    {
        Breadcrumbs.Mark("uplink.in", $"{via} {frameLength}B");
        NoteDbsKey(peer, text, frameLength, via);

        // ── 手机问「投屏分辨率」= 应用投屏真正的握手点 ──────────────────────
        //   **必须放在投屏意图判定之前**：这条 913B 的能力推送里若恰好带了意图字段，
        //   MatchCastIntent 会先 return，我们的回包就永远发不出去。

        if (text.Contains("phone_supportodmf_screenresolution", StringComparison.Ordinal))
        {
            var hint = DataBusProtocol.ParsePhoneResolutionHint(text);

            _lastAskRaw = text;

            if (hint.Width > 0 && hint.Height > 0)
            {
                _phoneHintW = hint.Width;
                _phoneHintH = hint.Height;
            }

            _log.Info("ONet", $"[CASTQ] 手机问分辨率（{peer}，{frameLength}B，{via}，读到 "
                              + $"{(hint.Width > 0 ? hint.Width + "×" + hint.Height : "无尺寸")}）："
                              + Truncate(text.Replace("\r", " ").Replace("\n", " "), 1200));

            var pending = _pendingAppCast;
            if (string.IsNullOrEmpty(pending))
            {
                _log.Info("ONet", "[CASTQ] 本次没有待办应用投屏，只记录不回包");
            }
            else
            {
                // 询问可能落在 Onet(10152) 实例上，而 853 的 sink 只在 DataBus(46999) 那个实例里。
                var replyOn = HasBusSink ? this : CastBus;
                NetworkStream? qStream = null;
                AfSession? qAf = null;
                if (replyOn is not null)
                {
                    (qStream, qAf) = replyOn.TakeBusSink();
                }

                if (qStream is null || qAf is null)
                {
                    _log.Warn("ONet", $"[CASTQ] 待办 {pending} 回不了：本实例没有 DataBus sink（{via}）");
                }
                else
                {
                    // 一条 click 只应答一次：手机每 10s 来问一次，若一直挂着 confirm_component
                    // 会变成「每 10s 重启一次投屏」。停投时 SendAppCastAsync(start:false) 会再置 null。
                    _pendingAppCast = null;

                    _ = ReplyResolutionAsync(qStream, qAf, pending, hint.Width, hint.Height);
                }
            }

            return;
        }

        // 投屏意图：**一组字段**，不只 phone_start_mirror（见 CastIntentSeen 的注释）。
        var intent = MatchCastIntent(text);
        if (intent is not null)
        {
            _log.Info("ONet", $"[GATE] 解出投屏字段 {intent}（{peer}，{frameLength}B，{via}）");

            // [!!!] 2026-11-20 22:1x —— 把「每条连接上的第一条投屏请求」原文整段打进日志。
            //
            //   为什么必须打：20:40 那份抓包里三段会话（手机发起/电脑发起/手机发起后 X 窗口）
            //   **PC 侧报文序列完全一样**（807B → 979B×2 → 1160B rsp → 571B disconnect），
            //   也就是说「连上就投屏」的决定不在我们发的报文里；而上行被 AF 加密、抓包看不见，
            //   所以只能靠我们自己的解密结果来判断「这条请求到底是用户点的，还是手机自己恢复的」。
            //   现在 MatchCastIntent 只按字段名分类，看不到完整字段（比如有没有 startMirror 之外的
            //   标记、有没有 sessionId / 是否带「恢复」语义），先把它原样落盘，下一次真机就有答案。
            var sample = text.Length > 900 ? text.Substring(0, 900) + "…" : text;
            _log.Info("ONet", $"[GATE] 投屏请求原文（{peer}，{frameLength}B，{via}）：{LogSensitive.Text(sample)}");

            if (intent == "phone_start_mirror" && AfUplinkCrypto.IsStartMirror(text))
            {
                PhoneStartMirrorSeen?.Invoke(peer);
            }

            CastIntentSeen?.Invoke(intent, peer);
            return;
        }

        // 手机侧剪贴板场景建起来之后，ClipBoardDataBusScene.initClipBoardScene →
        //   createClipboardPublisher(Config.DATABUS_CLIPBOARD_INIT) 会往 PC topic 回一条
        //   {"key":"IcdfStatus","value":"Init"}。所以这条**入向**帧是「手机场景已就绪」的铁证 ——
        //   以前我们把 IcdfStatus 当成自己发的东西，从来没在这里等过回包。
        if (text.Contains("IcdfStatus", StringComparison.Ordinal))
        {
            _log.Info("CLIP", $"[CLIP] 手机报回 IcdfStatus（{peer}，{frameLength}B，{via}）："
                              + LogSensitive.Text(Truncate(text.Replace("\r", " ").Replace("\n", " "), 160)));
        }

        if (ClipboardSyncEnabled
            && DataBusProtocol.TryExtractClipboardText(text, out var remoteCl)
            && remoteCl.Length > 0)
        {
            Breadcrumbs.Mark("clip.hit", $"{remoteCl.Length}字");
            // 手机剪贴板走这条：密文解出 → clipboard_data → 写本机剪贴板。
            _log.Info("ONet", $"[CLIP] 从密文解出手机剪贴板（{peer}，{frameLength}B，{remoteCl.Length} 字，{via}）："
                              + LogSensitive.Text(Truncate(remoteCl.Replace("\r", " ").Replace("\n", " "), 120)));
            RemoteClipboardTextReceived?.Invoke(remoteCl);
            return;
        }

        if (ClipboardSyncEnabled && text.Contains("clipboard_data", StringComparison.Ordinal))
        {
            // 帧里明确带 clipboard_data 却没解出 content —— 留一条 Warn，日志级别 Warn 也能看见。
            Breadcrumbs.Mark("clip.miss", $"{frameLength}B");
            _log.Warn("CLIP", $"[CLIP] 收到 clipboard_data 但未解出文本（{peer}，{frameLength}B，{via}）");
        }

        // ── 手机应用列表（应用投屏的素材来源）────────────────────────────────
        //   key = all_white_app（应用白名单），官方 PC 端拿它填「应用投屏」的选择面板。
        //   [!] 它和通知一样是**转义过的 JSON 字符串**，别手工剥转义（见 TryParsePhoneAppList）。
        if (text.Contains(DataBusProtocol.PhoneAppListKey, StringComparison.Ordinal))
        {
            if (DataBusProtocol.TryParsePhoneAppList(text, out var apps) && apps.Count > 0)
            {
                _log.Info("ONet", $"[APP] 收到手机应用列表 {apps.Count} 个（{peer}，{frameLength}B，{via}）");
                RemoteAppListReceived?.Invoke(apps);
                AppListSink?.Invoke(apps);
            }
            else
            {
                _log.Info("ONet", $"[APP] 有 {DataBusProtocol.PhoneAppListKey} 但没解出列表"
                                  + $"（{peer}，{frameLength}B，{via}）："
                                  + LogSensitive.Text(Truncate(text.Replace("\r", " ").Replace("\n", " "), 300)));
            }

            return;
        }

        // ── 手机通知同步（只上屏，不做任何反向动作）──
        //   topic：Oplus_HeySynergy_PcConnect_SyncNotification_Publisher
        //   形状：{"key":"HeySynergy_Notification_Add","value":"<JSON>"} / …_Delete
        //
        // [!!!] 2026-11-21 21:20 —— 别再用 `Contains("HeySynergy_Notification")` 当判据：
        //   手机上还有一条 `HeySynergy_Notification_Current_UserId`（391~454B，`{"value":"0"}`），
        //   它每 10 秒随快照推一次，命中这个宽判据后：
        //     ① 每 10s 刷一行「通知帧原文头」（内容还是 58B 二进制头那截乱码）；
        //     ② 每 10s 刷一行「通知通道流量…未解出条目」；
        //     ③ 顺手把 `_noticeFrameUtc` 刷新 —— 那条 500ms 闸门会因此一直温热，
        //        用户真点投屏时的帧更容易被当成通知挡掉。
        //   所以只有 Add / Delete 才算通知载荷，其余只按普通 DBS 处理。
        var isNoticePayload = text.Contains("HeySynergy_Notification_Add", StringComparison.Ordinal)
                              || text.Contains("HeySynergy_Notification_Delete", StringComparison.Ordinal);
        if (isNoticePayload)
        {
            _noticeFrameUtc = DateTime.UtcNow;

            // [!] 2026-12-10 日志瘦身：这里原来每帧都做两件事，实测一天分别砸出 4.43MB 和 47.2MB：
            //   ① `通知帧原文头` 把 58B 二进制头截 600 字直接写进主日志 —— 全是 `��DwH��D\J` 这种乱码，
            //      还把 ohelper-*.log 写成 binary 文件（grep/编辑器都不认）；成功解析时它也没有信息量，
            //      因为下面「手机推来通知」已经把 App/标题/正文打全了；
            //   ② 完整帧原样 append 到 notice-raw-*.log —— 手机每 10 秒整份重推快照（24 条 × 6~13KB，
            //      里面还含 smallIconByteStr 整张 PNG 的 base64），真正需要它的只有「解不出来」那几次。
            //   现在：成功解析时只保留每 5 分钟一条采样（够核对字段结构），**解析失败才立刻落全帧**。
            Breadcrumbs.Mark("notice.head", $"{frameLength}B");
        }

        if (DataBusProtocol.TryParsePhoneNotification(text, out var notice, out var removedId))
        {
            Breadcrumbs.Mark("notice.parsed", removedId is null ? "add" : "del");
            if (removedId is not null)
            {
                _log.Info("ONet", $"[NOTICE] 手机撤掉通知（{peer}，{via}）：id={removedId}");
                RemoteNotificationRemoved?.Invoke(removedId);
            }
            else if (notice is not null)
            {
                _log.Info("ONet", $"[NOTICE] 手机推来通知（{peer}，{via}）："
                                  + LogSensitive.Text($"{notice.AppName} / {notice.Title} / {Truncate(notice.Text.Replace("\n", " "), 80)}"));

                // [!!!] 2026-11-20 21:50 —— 解析成功但界面上什么都没有，说明抛事件这一环没落地。
                //   这里显式检查订阅者数量并落一行日志：有订阅者 = 后面的上屏失败（托盘/通知中心），
                //   没订阅者 = 接线问题（AppServices 拿到的可能不是这条连接所在的实例）。
                var handler = RemoteNotificationReceived;
                if (handler is null)
                {
                    _log.Warn("ONet", "[NOTICE] 没有订阅者 —— 通知不会上屏（接线问题）");
                }
                else
                {
                    try
                    {
                        handler(notice);
                    }
                    catch (Exception ex)
                    {
                        _log.Warn("ONet", $"[NOTICE] 订阅者抛异常：{ex.Message}");
                    }
                }

                // 静态兜底：不依赖实例接线，AppServices 用 NotificationSink 也能收到。
                try
                {
                    NotificationSink?.Invoke(notice);
                }
                catch (Exception ex)
                {
                    _log.Warn("ONet", $"[NOTICE] NotificationSink 抛异常：{ex.Message}");
                }
            }

            // 解析成功：只按 5 分钟一条做采样落盘（留个结构样本给以后改解析器用），不再每帧写。
            DumpNoticeRawSample(peer, via, frameLength, text);

            Breadcrumbs.Mark("notice.out");
            return;
        }
        // 解析失败才是真正需要原文的时候：打可读 JSON 头 + 落一份全帧。
        if (isNoticePayload)
        {
            _log.Warn("ONet", $"[NOTICE] 通知帧没解出条目（{peer}，{frameLength}B，{via}）："
                              + LogSensitive.Text(NoticeJsonHead(text, 400)));
            DumpNoticeRaw(peer, via, frameLength, text, "解析失败");
        }

        if (_dbsUplinkDecryptLogsLeft > 0
            && Interlocked.Decrement(ref _dbsUplinkDecryptLogsLeft) >= 0)
        {
            _log.Info("ONet", $"[DBS] 上行解密成功（{peer}，{via}）："
                              + LogSensitive.Text(Truncate(text.Replace("\n", " "), 220)));
        }

        Breadcrumbs.Mark("uplink.out");
    }

    /// <summary>通知原文落盘的单日上限。2026-12-10 实测一天 47.2MB：手机每 10 秒整份重推快照，内容几乎不变。</summary>
    private const long NoticeRawDailyLimit = 12L * 1024 * 1024;

    /// <summary>解析成功时原文采样的最小间隔（留样本够改解析器，又不会把日志写爆）。</summary>
    private static readonly TimeSpan NoticeRawSampleInterval = TimeSpan.FromMinutes(5);

    private readonly object _noticeRawGate = new();
    private long _noticeRawDay;
    private long _noticeRawBytes;
    private long _noticeRawSampleTicks;
    private bool _noticeRawLimitWarned;

    /// <summary>
    /// 从通知帧里第一个 <c>{</c> 起截一段可读头部。
    /// 帧前面是 58B 二进制头，直接按字符截会写出 <c>��DwH��</c> 这种乱码（2026-12-10 主日志 4.43MB / 5827 行全是它）。
    /// </summary>
    private static string NoticeJsonHead(string text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "<empty>";
        }

        var start = text.IndexOf('{');
        if (start < 0)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            var n = Math.Min(32, bytes.Length);
            return "<no-json> hex=" + Convert.ToHexString(bytes, 0, n) + (bytes.Length > n ? "…" : string.Empty);
        }

        var span = text.AsSpan(start);
        var len = Math.Min(max, span.Length);
        var head = span[..len].ToString().Replace("\r", " ").Replace("\n", " ");
        return head + (span.Length > len ? "…" : string.Empty);
    }

    /// <summary>
    /// 解析成功时的原文采样：每 <see cref="NoticeRawSampleInterval"/> 最多落一条。
    /// 多线程（多连接）同时进来时只有一条能通过 CAS，其余直接丢。
    /// </summary>
    private void DumpNoticeRawSample(string peer, string via, int frameLength, string text)
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _noticeRawSampleTicks);
        if (last != 0 && now - last < NoticeRawSampleInterval.Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _noticeRawSampleTicks, now, last) != last)
        {
            return;
        }

        DumpNoticeRaw(peer, via, frameLength, text, "采样");
    }

    /// <summary>
    /// 把整帧原文追加到 <c>data/logs/notice-raw-YYYYMMDD.log</c>（离线调解析器用）。
    /// 只在「解析失败」和「每 5 分钟采样」时调用；带单日上限，超了就不再写。
    /// </summary>
    private void DumpNoticeRaw(string peer, string via, int frameLength, string text, string why)
    {
        if (!LogSensitive.Enabled)
        {
            return;   // Release：通知原文（可能含聊天内容）不落盘
        }

        try
        {
            lock (_noticeRawGate)
            {
                var day = DateTime.Today.Ticks;
                if (_noticeRawDay != day)
                {
                    _noticeRawDay = day;
                    _noticeRawBytes = 0;
                    _noticeRawLimitWarned = false;
                }

                if (_noticeRawBytes >= NoticeRawDailyLimit)
                {
                    if (!_noticeRawLimitWarned)
                    {
                        _noticeRawLimitWarned = true;
                        _log.Warn("ONet", $"[NOTICE] 通知原文已写满当天上限 {NoticeRawDailyLimit / (1024 * 1024)}MB，"
                                           + "后续只写主日志（纯诊断，不影响通知功能）");
                    }

                    return;
                }

                var dir = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "logs");
                System.IO.Directory.CreateDirectory(dir);
                var file = System.IO.Path.Combine(dir, $"notice-raw-{DateTime.Now:yyyyMMdd}.log");
                var entry = $"===== {DateTime.Now:HH:mm:ss.fff} {why} peer={peer} {frameLength}B via={via} =====\r\n{text}\r\n\r\n";
                System.IO.File.AppendAllText(file, entry);
                _noticeRawBytes += entry.Length;
                Breadcrumbs.Mark("notice.raw.done", why);
            }
        }
        catch (Exception ex)
        {
            _log.Warn("ONet", $"通知原文落盘失败：{ex.Message}");
        }
    }

    /// <summary>手机的 AUTH_CONFIRM（type=18）。校验通过即 L5 完成，随后立刻发 Capex Query。</summary>
    private async Task HandleAuthConfirmAsync(NetworkStream stream, string peer, byte[] payload, AfSession af, CancellationToken ct)
    {
        if (af.Ksc is null)
        {
            _log.Warn("ONet", $"收到 AF 认证确认，但本连接没有认证上下文（{peer}）");
            return;
        }

        if (!AfSecurity.TryParseAuthConfirm(payload, out var status, out var mac))
        {
            _log.Warn("ONet", $"AF 认证确认解析失败（{peer}）len={payload.Length}");
            return;
        }

        if (status != 0)
        {
            _log.Warn("ONet", $"AF 认证确认带了错误状态（{peer}）status={status}（手机会要求 status==0）");
            return;
        }

        if (AfSecurity.VerifyConfirm(af.Ksc, mac, af.ServerChallenge, af.ClientTime))
        {
            af.Confirmed = true;
            if (string.IsNullOrEmpty(af.PeerIp))
            {
                af.PeerIp = PeerAddress.Normalize(peer);
            }

            af.PeerDeviceId ??= _peerDeviceId;
            // 已通过 AF 认证确认，才允许把对端身份写进实例状态（未认证请求只留在本连接的 AfSession 里）。
            if (!string.IsNullOrWhiteSpace(af.PeerDeviceId))
            {
                _peerDeviceId = af.PeerDeviceId;
            }

            if (!string.IsNullOrEmpty(af.PeerIp))
            {
                _peerIp = af.PeerIp;
            }

            // 认证通过后才允许这条连接成为活跃 AF 写口（RequestManualCast 立即补发用）。
            RememberLiveAf(stream, peer, af);
            _log.Info("ONet", $"AF 认证确认通过（{peer}）—— L5 完成");

            // [*] 认证之后手机进入 ACCESSORY_STATE_QUERYING，等 PC 主动发 Capex Query；
            //   10 秒收不到就 disconnect_reason=258 断开（Capex waiting for query timed out）。
            await SendCapexQueryAsync(af, stream, AfSession.DefaultSessionId, ct).ConfigureAwait(false);
            _log.Info("ONet", $"已发 Capex Query（{peer}）session={AfSession.DefaultSessionId} profile={CapexProfileId}");

            // [兜底] 有的机型不发 sid=4 端口表查询，那就等 1.2s 后自己报服务
            // （认证已过，这时再报不会被打断）。已在端口表应答里报过就直接返回。
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1200, ct).ConfigureAwait(false);
                    if (!af.ServicesAnnounced && !ct.IsCancellationRequested)
                    {
                        await MaybeAnnounceServicesAsync(stream, peer, af, ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // 连接关了就算了
                }
            }, CancellationToken.None);
            // 反编译已定：Capex 监听挂在 session=2。这里先发 2；万一手机不认（版本差异），
            // 900ms 内没收到 Capex 族帧就依次换 3、1 兜底。
            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (var sessionId in new[] { 3, 1 })
                    {
                        await Task.Delay(900, ct).ConfigureAwait(false);
                        if (af.CapexReplies > 0)
                        {
                            return;
                        }

                        await SendCapexQueryAsync(af, stream, sessionId, ct).ConfigureAwait(false);
                        _log.Info("ONet", $"Capex：session={AfSession.DefaultSessionId} 无响应，改试 session={sessionId}（{peer}）");
                    }
                }
                catch
                {
                    // 连接关了就算了
                }
            }, CancellationToken.None);
        }
        else
        {
            _log.Warn("ONet", $"AF 认证确认 Rc2 不匹配（{peer}）mac={Hex(mac)}；公式应为 HMAC(ksc, qs‖LE64(tc))[0:8]");
        }
    }

    // ---------------------------------------------------------------- Capex
    // 认证通过后手机进 ACCESSORY_STATE_QUERYING，等 PC 发 Capex Query；
    // 之后双方互发 Query/RSP，同步完成手机才 AVAILABLE 并广播"已连接"。
    // 反编译依据：docs/反编译报告-AF会话与查询.md（el/l.java 的 y()/k()/l()）。

    private const string CapexProfileId = "com.oplus.pantaconnect.globaldevice.discovery";

    /// <summary>DataBus 走的 OAFP 服务 profile（`sid=1` 的 agent 注册与 `sid=853` 的数据帧都挂在它下面）。</summary>
    private const string OnetProfileId = "app:unite.oplus.onet";

    // —— DataBus 建链 prelude（官方 PC 抓包 #1~#5，原样回放）——
    // #1: CONTROL（官方在 PD 应答后 74ms 发，先于手机的 853 数据通道；疑似 DataBus 会话授权）
    private const string PreludeControlFrame =
        "1101003335363332333334000000006adee65f8f0e4fa2370f431f";

    // #2: sid=2 的 topic 查询（4 个 profile）
    private const string PreludeTopicQueryFrame =
        "00080102000000000473797374656d3a73747265616d7472616e736665723b73797374656d3a66696c657472616e736665723b6170703a756e6974652e6f706c75732e6f6e65743b6170703a6f73686172652e77696e2e6167656e743b";

    // #3: sid=4 的端口表（8989/8990）
    private const string PreludePortTableFrame = "001002020200383938393b0000383939303b";

    // #4: sid=2 的服务描述（DataBus 服务端能力）
    // [!] WinChannelService 的 consumer agentId 必须和 RegisterWinChannelAgentAsync 用的
    //     LocalWinChannelAgentId(0x1473) 一致。原样回放抓包 #4 里的 0x57E0 会让手机最后
    //     看到的是 0x57E0（#10 实现清单先到、这帧后到把它覆盖），随后 op=01 用 0x1473
    //     就被手机以 status=1「initiator 不在服务表」拒绝。
    private const string PreludeServiceFrame =
        "0008020200000000000453747265616d5472616e73666572536572766963653b3b0002678473797374656d3a73747265616d7472616e736665723b010001000a002973797374656d3a73747265616d7472616e736665723b010000000a46696c655472616e73666572536572766963653b3b00024ae173797374656d3a66696c657472616e736665723b010001000a482373797374656d3a66696c657472616e736665723b010000000a46696c655472616e7366657252656365697665723b3b00023f726170703a756e6974652e6f706c75732e6f6e65743b010001000a18be6170703a756e6974652e6f706c75732e6f6e65743b010000000a57696e4368616e6e656c536572766963653b3b000114736170703a6f73686172652e77696e2e6167656e743b010001000a";

    // #5: sid=1 的 agent 注册**样例**（官方 PC 抓包原文）。acceptor 0x49a8 是手机在那次连接里分配的，
    //     不能照抄 —— 每次连接手机都会重新分配（实测我们那次是 0xc495）。
    //     实际发送由 BuildAgentRegisterFrame() 用手机 RSP 里解析出的 id 动态构造。
    private const string PreludeAgentFrameSample = "00040149a83f726170703a756e6974652e6f706c75732e6f6e65743b000103550068000100";

    private const byte CapexMsgQuery = 1;
    private const byte CapexMsgResponse = 2;
    private const byte CapexMsgUpdate = 3;
    private const byte CapexMsgConfirm = 4;

    /// <summary>AF 帧头：byte0=(ver&lt;&lt;5)|(frameType&lt;&lt;4)|(session&gt;&gt;6)，byte1=((session&amp;0x3F)&lt;&lt;2)|frag。</summary>
    private static byte[] BuildAfFrame(int sessionId, byte[] body)
    {
        var frame = new byte[2 + body.Length];
        frame[0] = (byte)(((sessionId >> 6) & 0x0F));      // version=0, frameType=0(DATA)
        frame[1] = (byte)(((sessionId & 0x3F) << 2));      // frag=0
        body.CopyTo(frame, 2);
        return frame;
    }

    /// <summary>发送 Capex Query：<c>[01][queryType=3][checksum 4B][recordNum][profileId;…]</c>。</summary>
    private async Task SendCapexQueryAsync(AfSession af, NetworkStream stream, int sessionId, CancellationToken ct)
    {
        var body = new List<byte>(64)
        {
            CapexMsgQuery,
            3,                                  // queryType=3（full query，带 4B checksum）
            0xFF, 0xFF, 0xFF, 0xFF,             // checksum：本机没有 LAN-SDP 缓存 -> -1
            1,                                  // recordNum
        };

        var profile = Encoding.ASCII.GetBytes(CapexProfileId);
        body.AddRange(profile);
        body.Add(0x3B);                         // ';'

        await SendAfAsync(af, stream, BuildAfFrame(sessionId, body.ToArray()), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 是否是**加密的 DBS 上行**（<c>payloadKind=0x04</c>）：<c>[2B channel][04][8B 计数 t][密文][16B tag]</c>。
    ///
    /// <para>[!!!] 2026-12-07 定案：原判据还要求 <c>payload[3..9]</c> 七字节全 0 —— 那等于假设
    /// 「计数 t 永远 &lt; 256」。手机在同一条连接里会把 t 一路推下去（11-28 实证到 <c>t=0x38a</c>），
    /// 从 <c>t=256</c> 起第 9 字节变 1 ⇒ 旧判据返回 false ⇒ 这些帧被当成明文 DBS 丢掉，
    /// **通知与手机→PC 剪贴板在「约 256 帧」处静默且永不恢复**（TCP 还 ESTABLISHED），
    /// 重连后 t 从 1 重新计数又「好了」—— 这就是本机反复出现的「重启连接就好」的真正根因。
    /// 官方 PC 没有这个问题，所以它能一直连着。</para>
    ///
    /// <para>判据改为只认 kind=0x04 + 至少容得下 11B 头 + 16B GCM tag；真假由 GCM tag 仲裁
    /// （假阳性会解密失败，只丢一帧，不会污染明文路径）。依据
    /// <c>docs\分析-通知链路-256帧断点-2026-11-28.md</c> §6，离线全量解密 8376 帧 0 失败。</para>
    /// </summary>
    private static bool IsEncryptedDbsUplink(byte[] payload)
    {
        // 11B 头（2B channel + 1B kind + 8B 计数）+ 16B GCM tag
        return payload.Length >= 27 && payload[2] == 0x04;
    }

    /// <summary>
    /// 一段字节的「十六进制 + 可打印预览」，**只用于诊断抽样**（别放进热路径）。
    /// 判据：真密文的可打印率接近随机（约 37%，碎片化）；明文 JSON 会连成
    /// <c>{"dbs_msg_topic":"Oplus_…</c> 这样的长串 —— 一眼就能分开。
    /// </summary>
    private static string HexPreview(byte[] data, int max)
    {
        var count = Math.Min(max, data.Length);

        var hex = new StringBuilder(count * 3 + 8);
        var ascii = new StringBuilder(count);
        var printable = 0;

        for (var i = 0; i < count; i++)
        {
            var b = data[i];
            if (i > 0)
            {
                hex.Append(' ');
            }

            hex.Append(b.ToString("X2"));

            if (b >= 0x20 && b < 0x7F)
            {
                printable++;
                ascii.Append((char)b);
            }
            else
            {
                ascii.Append('.');
            }
        }

        var tail = data.Length > count ? $"…(共{data.Length}B)" : string.Empty;
        var ratio = printable * 100 / Math.Max(1, count);
        // 全长 dump 时 hex 必须完整（离线试解要用），但 ASCII 预览留前 96 字符即可，
        // 否则一条 4KB 帧会把日志行撑到 8KB。
        var asciiText = ascii.ToString();
        if (asciiText.Length > 96)
        {
            asciiText = asciiText[..96] + "…";
        }

        return $"{hex}{tail} ｜可打印{ratio}%｜{asciiText}";
    }

    // ── 按帧日志的采样 ─────────────────────────────────────────────────────────
    //
    // 这两条「全十六进制 dump」的 INFO 是日志体积的绝对大头：2026-11-21 实测 48 分钟 20 MB 里，
    //   `AF 帧（…）`   4989 行 / 8.45 MB
    //   `手机 DataBus 帧（…）` 4964 行 / 8.42 MB
    // 合计 17 MB，占 72%，而且是在连接线程上按帧写盘（既费 IO 又把真正有用的行埋了）。
    // 协议取证其实只看「开头一段熟悉形状 + 大帧」：
    //   前 60 帧全量 → 之后每 200 帧一条 → 任何 ≥2000B 的帧一律全量（req_odmf_key 这类就靠它）。
    // 没被选中的帧只走 Debug（MinimumLevel 默认 Info，等于不落盘）。
    private long _afFrameLogSeq;
    private long _dbsFrameLogSeq;

    /// <summary>
    /// 已在外来会话（非 853）上解出的 0x04 密文帧数 —— 只用来决定这行打 Info 还是 Debug
    /// （手机把通知通道挪到自己的会话号之后，这条就是「通知有没有恢复」的判据）。
    /// </summary>
    private long _dbsOffSessionLog;

    /// <summary>采样窗口：前这么多帧一条不漏。</summary>
    private const int FrameLogWarmup = 60;

    /// <summary>之后每这么多帧打一条全量。</summary>
    private const int FrameLogEvery = 200;

    /// <summary>体长达到这个值的帧一律全量（协议里的「用户操作帧」都长得明显）。</summary>
    private const int FrameLogBigBytes = 2000;

    /// <summary>
    /// 处理认证之后的 AF 数据帧（2B 帧头 + body，body[0] 是 Capex msgType）。
    /// 手机发 Query 时必须回 RSP，否则同步不完成、10s 后 258 断开。
    /// </summary>
    private async Task HandleAfDataFrameAsync(NetworkStream stream, string peer, byte[] payload, AfSession af, CancellationToken ct)
    {
        if (payload.Length < 3)
        {
            _log.Info("ONet", $"AF 帧太短（{peer}）{payload.Length}B: {Convert.ToHexString(payload).ToLowerInvariant()}");
            return;
        }

        var version = (payload[0] >> 5) & 0x07;
        var frameType = (payload[0] >> 4) & 0x01;
        var sessionId = ((payload[0] & 0x0F) << 6) | ((payload[1] & 0xFC) >> 2);
        var frag = payload[1] & 0x03;
        var body = payload.AsSpan(2).ToArray();

        // 采样（见 _afFrameLogSeq 的注释）：前 60 帧全量、之后 1/200、≥2000B 的帧全量，其余 Debug。
        // [!!] 先问一句「ONet 现在要不要保存」：用户在设置里关掉 ONet 之后，连 Convert.ToHexString
        //      都不该跑 —— 那是每帧十几 KB 的同步编码，白烧 CPU 比写盘更伤投屏。
        var afSeq = Interlocked.Increment(ref _afFrameLogSeq);
        var afLogFull = afSeq <= FrameLogWarmup || afSeq % FrameLogEvery == 0 || body.Length >= FrameLogBigBytes;
        if (_log.IsEnabled("ONet"))
        {
            if (afLogFull)
            {
                _log.Info("ONet", $"AF 帧（{peer}）#{afSeq} ver={version} type={(frameType == 0 ? "DATA" : "CTRL")} session={sessionId} frag={frag} body={Convert.ToHexString(body).ToLowerInvariant()}");
            }
            else
            {
                _log.Debug("ONet", $"AF 帧（{peer}）#{afSeq} type={(frameType == 0 ? "DATA" : "CTRL")} session={sessionId} frag={frag} {body.Length}B（采样，正文省略）");
            }
        }

        if (frameType == 0 && body.Length > 0 && body[0] is >= CapexMsgQuery and <= CapexMsgConfirm)
        {
            af.CapexReplies++;   // 收到 Capex 族的帧才停掉 session 回退（session 3 的 0x0E 错误帧不算）
        }

        if (version != 0 || frameType != 0 || body.Length == 0)
        {
            return;   // 控制帧/未知版本：目前不用处理
        }

        // sid=1 是 agent 注册握手，sid=4 是端口表查询 —— 两者都必须按抓包原文应答：
        // 官方 PC 收到手机的 op=01 回 op=05、收到 op=06 回 op=02（见 HandleAgentFrameAsync 注释）。
        // 原来对这两个会话只记日志不回，手机收不到应答会持续重试，且其 293 会话记录建不起来。
        if (sessionId == 1)
        {
            await HandleAgentFrameAsync(stream, peer, body, af, ct).ConfigureAwait(false);
            return;
        }

        if (sessionId == 4)
        {
            await HandlePortTableQueryAsync(stream, peer, body, af, ct).ConfigureAwait(false);
            return;
        }

        if (sessionId != AfSession.DefaultSessionId)
        {
            // 手机反向注册后会用**它自己声明的会话号**（官方 0x0125=293）向我方推 DataBus 帧。
            // 我方目前不消费这些内容，但一定要把原文打出来：`rsp_odmf_key.odmf_auth_info`
            // 与 ODMF 的关系就靠这条通道确认（逆向结论 Q7 的未确证项）。
            // 注意手机也可能直接在 853 上回帧，所以两个条件都要认。
            if (af.PeerAgentSessions.ContainsValue(sessionId) || sessionId == DataBusProtocol.AfSessionId)
            {
                // [!!!] 2026-11-21 20:53 的教训（真机日志实证）：
                //   20:51:10 起通知是走 **AF 会话 853** 进来的，那条路径会先做 AppCipher 解密，
                //   所以 20:51~20:53 一共解出 178 条「手机推来通知」。
                //   20:53:12 手机把同一批帧（7147B/8283B/6571B/635B…，尺寸一模一样）改从**它自己声明的
                //   会话 348** 推，于是落到这条分支 —— 这里只按明文处理，那批 0x04 密文被当成文本：
                //     日志「手机 DataBus 帧（…）session=348 7059B：0400000000000001…」
                //        +「-> 可读内容：gKsx Z#g fWju vMxt…」（乱码）
                //   之后 `通知帧原文头`、`手机推来通知` 全部 0 条 —— 用户看到的就是「消息收不到了」。
                //   所以「要不要解密」不能看会话号，要看帧形：先按 AppCipher 试解，解出来就走和 853
                //   完全同一条 HandleDecryptedUplink（通知/剪贴板/投屏意图都在这条链里），
                //   解不出来再退回下面的明文解析。
                var encryptedDbs = IsEncryptedDbsUplink(payload);
                if (encryptedDbs)
                {
                    byte[]? appPlain = null;
                    var kscNow = af.Ksc ?? _uplinkKsc;
                    if (kscNow is { Length: >= 16 })
                    {
                        foreach (var pair in QcQsCandidates(af))
                        {
                            if (AfAppCipher.TryDecrypt(kscNow, pair, payload, out var plain, out _))
                            {
                                appPlain = plain;
                                break;
                            }
                        }
                    }

                    if (appPlain is not null)
                    {
                        if (Interlocked.Increment(ref _dbsOffSessionLog) <= 5)
                        {
                            _log.Info("ONet", $"[DBS] 非 853 会话上的 0x04 密文解出来了（{peer}，session={sessionId}，"
                                              + $"{payload.Length}B → {appPlain.Length}B 明文）—— 这类帧改按 DataBus 处理");
                        }
                        else
                        {
                            _log.Debug("ONet", $"[DBS] session={sessionId} 上的 0x04 密文已解出 {appPlain.Length}B");
                        }

                        var plainText = Encoding.UTF8.GetString(appPlain);
                        HandleDecryptedUplink(peer, plainText, payload.Length, "AppCipher");

                        // [!!!] 这里原来解完就 `return` —— 手机从**它自己声明的会话**推投屏请求时，
                        //   我们解得出、也认得出，却从不回 rsp；而长度门在这儿更不可能成立
                        //   （应用投屏的启动包可能比整屏还小）。改成解出后按内容门判一次。
                        var dbsCastReq = ParseCastRequest(plainText);
                        if (dbsCastReq is not null
                            && DateTime.UtcNow - _noticeFrameUtc >= TimeSpan.FromMilliseconds(500))
                        {
                            _log.Info("ONet", $"手机请求投屏（{peer}）{payload.Length}B"
                                              + $"（DataBus 会话 {sessionId}，内容门命中）：{dbsCastReq.Describe()}");
                            CastRequestParsed?.Invoke(dbsCastReq);
                            await MaybeResendOdmfKeyAsync(stream, af, peer, payload.Length, ct)
                                .ConfigureAwait(false);
                        }

                        return;
                    }
                }

                // 采样，规则同 AF 帧（见 _dbsFrameLogSeq 的注释）：这条是全仓第二大的日志源。
                // 同样先问「ONet 要不要保存」—— 关掉之后 hex 与可读预览都不再构造。
                var dbsSeq = Interlocked.Increment(ref _dbsFrameLogSeq);
                var dbsLogFull = dbsSeq <= FrameLogWarmup || dbsSeq % FrameLogEvery == 0 || body.Length >= FrameLogBigBytes;
                var onetLog = _log.IsEnabled("ONet");
                if (onetLog)
                {
                    if (dbsLogFull)
                    {
                        _log.Info("ONet", $"手机 DataBus 帧（{peer}）#{dbsSeq} session={sessionId} {body.Length}B："
                                          + $"{Convert.ToHexString(body).ToLowerInvariant()}");
                    }
                    else
                    {
                        _log.Debug("ONet", $"手机 DataBus 帧（{peer}）#{dbsSeq} session={sessionId} {body.Length}B（采样，正文省略）");
                    }
                }

                // 密文帧的可打印预览是纯乱码（20:53 之后这条刷了几百行「可读内容：gKsx Z#g…」），
                // 所以密文不再做预览；能解的上面已经解掉并 return 了，这里的密文就是解不出来的。
                // [*] 预览关掉后仍要 ExtractPrintable：剪贴板是逐字从这段文本里抠出来的，不能省。
                var text = encryptedDbs ? "" : ExtractPrintable(body);
                if (text.Length > 0)
                {
                    if (onetLog && dbsLogFull)
                    {
                        // DataBus 明文里可能含剪贴板/通知正文，必须走脱敏，不能直接写日志。
                        _log.Info("ONet", $"  -> 可读内容：{LogSensitive.Text(Truncate(text, 500))}");
                    }

                    // 手机 → PC 剪贴板：手机把剪贴板发成 DBS 的 clipboard_data（value 是再转义一层的
                    // ClipboardBean）。这里是明文帧的唯一落地点；密文帧走下面 AfUplinkCrypto 解出后的分支。
                    if (ClipboardSyncEnabled
                        && DataBusProtocol.TryExtractClipboardText(text, out var remoteCl)
                        && remoteCl.Length > 0)
                    {
                        _log.Info("ONet", $"[CLIP] 收到手机剪贴板（{peer}，{remoteCl.Length} 字）："
                                          + LogSensitive.Text(Truncate(remoteCl.Replace("\r", " ").Replace("\n", " "), 120)));
                        RemoteClipboardTextReceived?.Invoke(remoteCl);
                    }
                }

                // 手机点「投屏」会经这条通道发加密的 req_odmf_key（`04` + 7B 0 + 序号 + 密文）。
                // 密文读不出，但**帧长**是硬判据（体 913B / 帧 915B）—— 见 LooksLikeOdmfKeyRequest。
                // 这里同样必须按长度过滤：Capex / agent 帧也走这条，来一帧就推 rsp 等于
                // 每次心跳都让手机重开整场投屏。
                //
                // [!!!] 2026-11-06 14:4x 追加第二条判据（主判据，见 AfSession.UplinkLengthSeen）：
                //   **长度没学成稳态 + 孤立** ⇒ 用户在手机上动了一下。这一轮真机日志证明
                //   稳态流量是固定的几种长度（436/620/911/564，每 10s 一轮，全是回我们基线的回声），
                //   而 14:42:36~14:43:14 用户按面板「停止」时立刻冒出此前 12 分钟从未出现的
                //   457 / 558。手机点「开始投屏」的 phone_start_mirror 只有一百来字节，
                //   永远达不到 2000B —— 只认大帧等于永远等不到用户的那一下。
                NoteUplinkFrame(af, body.Length, out var lenSeen, out var lenGapMs);

                // [!!!] 「稳态长度」不算请求（2026-11-06 14:37 实证）：session 726 是 14:37:03
                //   新建的连接，**第一轮**（03.584/03.736/03.840/03.885）就已经是
                //   436 / 620 / 911 / 564 —— 911B 在连接后 256ms 就出现，早于任何用户操作。
                //   ⇒ 它和 436/620/564 一样，都是「回我们每 10s 重推基线」的回声，不是 req_odmf_key。
                //
                //   旧判据只看长度 ≥800 ⇒ 911B 每 10s 命中一次 ⇒ 12 分钟里打了 99 次
                //   `[GATE] 本轮没有投屏许可` + 99 条 `process_cast_conflict`。也就是说
                //   **我们每隔 10s 就把手机上的投屏场景拆一遍**（stopAllMirror +
                //   continue_conflict_cast），用户这时候点投屏，被自己的清场打断是必然的。
                var steady = lenSeen >= SteadyLengthMinSeen;

                // 通知帧（6.8~9.4KB）也会被长度判据误当成「要 key」，见 _noticeFrameUtc 的注释。
                var recentlyNotice2 = DateTime.UtcNow - _noticeFrameUtc < TimeSpan.FromMilliseconds(500);

                var bigRequest = !steady && !recentlyNotice2 && LooksLikeOdmfKeyRequest(body.Length);

                // eventWhy 必须先有初值：上面 bigRequest 为真时 `&&` 会短路跳过 IsUserEventFrame，
                // 局部变量就不会被赋值（CS0165）。
                var eventWhy = string.Empty;
                var userEvent = !bigRequest
                    && IsUserEventFrame(af, body.Length, lenSeen, lenGapMs, out eventWhy);

                if (steady && !LooksLikeOdmfKeyRequest(body.Length))
                {
                    // 稳态心跳：只在学成那一刻报过一行（见 NoteUplinkFrame），此后彻底安静。
                    // 这里刻意不调用 MaybeResendOdmfKeyAsync —— 那正是「每 10s 清场」的源头。
                    af.SuppressedSmallFrames++;
                }
                else if (bigRequest)
                {
                    _log.Info("ONet", $"手机请求 odmf key（{peer}）{body.Length}B（DataBus 会话 {sessionId}，"
                                      + $"非稳态长度第 {lenSeen} 次出现，回不回应由门槛决定）");
                    await MaybeResendOdmfKeyAsync(stream, af, peer, body.Length, ct).ConfigureAwait(false);
                }
                else if (userEvent)
                {
                    _log.Info("ONet", $"[INTENT] 用户在手机上操作 ⇒ 立即补发 rsp_odmf_key（{peer}，{body.Length}B）："
                                      + $"{eventWhy}。不走 10s 保活的重试节奏，也不等 ≥2000B 的大帧判据");

                    // 与 PC 侧「开始投屏」按钮同一条快速通道（跳过大小帧门/重放软拒绝/基线门），
                    // 只补发这一次；稳态心跳仍然被长度判据挡在外面 ⇒ 不会自动投屏。
                    af.UserGestureUtc = DateTime.UtcNow;
                    Interlocked.Exchange(ref _manualCastPending, 1);
                    await MaybeResendOdmfKeyAsync(stream, af, peer, body.Length, ct).ConfigureAwait(false);
                }
                else if (!steady)
                {
                    _log.Info("ONet", $"[UL] 非稳态上行帧（{peer}）{body.Length}B —— 第 {lenSeen} 次出现，"
                                      + $"距上一条 {(lenGapMs < 0 ? "∞" : (lenGapMs / 1000.0).ToString("F1") + "s")}"
                                      + "（不满足「孤立」或还没过预热期，本次不当作投屏意图）");
                }
            }
            else
            {
                _log.Debug("ONet", $"非 Capex 会话帧（{peer}）session={sessionId} body[0]=0x{body[0]:X2}");
            }

            return;
        }

        switch (body[0])
        {
            case CapexMsgQuery:
            {
                // 官方 抓包 #9 → #10：手机自报服务（`01 03 FF FF FF FF 03 …`）之后，
                // PC 回的不是「我们的服务清单」，而是**实现清单**（kind=02/queryType=02，
                // 301B：StreamTransferService / FileTransferService / FileTransferReceiver /
                // WinChannelService + agentId 对）。这帧就是 #9 的应答，逐字一致。
                // [!] 少了它，手机只知道「PC 报了 4 个服务名」，不知道由哪个 agent 承接，
                //   `file.*` 发到 0x019C 也不会被路由（2026-11-20 14:08 真机：连接/853 都通，
                //   init.capability.sync 依旧 0 响应，抓包 里这条声明就紧挨在 init 之前）。
                if (IsServiceAnnounceFromPhone(body))
                {
                    _log.Info("ONet", $"手机自报服务（{peer}）：{Encoding.ASCII.GetString(body).Replace('\0', ' ')}");

                    if (!af.ImplementationDeclared)
                    {
                        af.ImplementationDeclared = true;
                        await SendPcImplementationAsync(stream, peer, af, ct).ConfigureAwait(false);
                    }

                    break;
                }

                var profileIds = ParseCapexQuery(body);
                _log.Info("ONet", $"手机 Capex Query（{peer}）：{profileIds.Count} 个 profile -> {string.Join(", ", profileIds)}");
                await SendCapexResponseAsync(af, stream, sessionId, profileIds, ct).ConfigureAwait(false);
                _log.Info("ONet", $"已回 Capex RSP（{peer}）session={sessionId}");
                break;
            }

            case CapexMsgResponse:
            {
                _log.Info("ONet", $"手机 Capex RSP（{peer}）{body.Length}B：{Convert.ToHexString(body).ToLowerInvariant()}");

                // 手机的 RSP 逐条声明它的服务，agent 记录布局（`af/el/l.java:411-421`）：
                //   agentId 2B | profileId 到 ';' | profileVersion 2B | role 1B | connTimeOut 2B
                // role 的低 2 位才是角色：0=provider / 1=consumer（`ServiceProfile.ROLE_PROVIDER=0`）。
                // => op=01 的 acceptor 只能取「onet 且 role&3==0」那条，取第一条/写死都会被拒（Q3）。
                var agents = ParseCapexAgents(body);
                foreach (var agent in agents)
                {
                    _log.Info("ONet", $"  手机服务 {agent.AppName} -> agentId=0x{agent.AgentId:X4} "
                                      + $"profile={agent.ProfileId} role=0x{agent.Role:X2}（role&3={agent.Role & 0x03}）");
                }

                // 一行摘要留给「注册被拒」那条 Warn（Info 默认不落盘，见 AfSession.RspSummary）。
                af.RspSummary = agents.Count == 0
                    ? $"{body.Length}B 但一条记录都没解出来"
                    : string.Join(" | ", agents.Select(a =>
                        $"{a.ProfileId}@0x{a.AgentId:X4}/r{a.Role:X2}"));

                var acceptor = PickAcceptor(agents, OnetProfileId);
                var consumer = agents.FirstOrDefault(a => a.ProfileId == OnetProfileId && (a.Role & 0x03) == 1);

                // WinChannelService（app:oshare.win.agent）：官方 抓包 #790 的 op=01 就是拿这个 provider 当 acceptor。
                var winAcceptor = PickAcceptor(agents, AfSession.WinChannelProfileId);
                if (winAcceptor is not null && af.PeerWinAgentId != winAcceptor.AgentId)
                {
                    af.PeerWinAgentId = winAcceptor.AgentId;
                    _log.Info("ONet", $"手机为 {AfSession.WinChannelProfileId} 分配的 provider agentId=0x{winAcceptor.AgentId:X4}（{peer}）");
                }

                if (consumer is not null && af.PeerConsumerAgentId != consumer.AgentId)
                {
                    af.PeerConsumerAgentId = consumer.AgentId;
                }

                if (acceptor is not null && af.PeerAppAgentId != acceptor.AgentId)
                {
                    af.PeerAppAgentId = acceptor.AgentId;
                    _log.Info("ONet", $"手机为 {OnetProfileId} 分配的 provider agentId=0x{acceptor.AgentId:X4}（{peer}）"
                                      + $"（consumer=0x{(consumer?.AgentId ?? 0):X4}，op=01 的 acceptor 用它）");
                }

                break;
            }

            case CapexMsgUpdate:
                _log.Info("ONet", $"手机 Capex 增量更新（{peer}）{body.Length}B");
                break;

            case CapexMsgConfirm:
                _log.Info("ONet", $"手机 Capex Confirm（{peer}）status={body[^1]}");

                // 手机的 RSP 会分多条回来（不同 app/不同 profile），单条 RSP 里没有 onet 是正常的。
                // 只有 Capex 全部确认完、仍没拿到 onet 的 provider，才真的说明 853 注册缺 acceptor。
                if (af.PeerAppAgentId == 0)
                {
                    _log.Warn("ONet", $"Capex 已确认，但所有 RSP 里都没有 {OnetProfileId} 的 provider agent"
                                      + "（role&3==0），本次无法注册 853 会话");
                }

                if (body[^1] == 0 && !af.DataBusStarted)
                {
                    af.DataBusStarted = true;

                    // 官方 PC 在 Capex Confirm 之后立即开 DBS（抓包 frame #6 起）。
                    // [*] 必须放到后台：DataBus 发布要等手机的 `op=02`，而 op=02 是在**本读循环**里收的 ——
                    //   在这里 await 会把自己锁死（等到超时也收不到自己的应答）。
                    _ = Task.Run(() => SendDataBusAsync(stream, af, peer, ct), CancellationToken.None);
                }

                break;

            default:
                _log.Info("ONet", $"未知 AF 帧（{peer}）body[0]={body[0]}");
                break;
        }
    }

    /// <summary>
    /// <c>sid=1</c> 的 agent 注册握手（双向多步）。抓包实证（官方抓包，t=0 为手机首个 sid=4 查询）：
    /// <code>
    ///  0.087s PC->PH op=01 (0x49a8,0x3f72) "app:unite.oplus.onet;" … 0355 …
    ///  0.119s PH->PC op=02 (0x3f72,0x49a8) "app:unite.oplus.onet;" 00 00 01 0355  <- 手机确认 853
    ///  0.227s PH->PC op=01 (0x18be,0xecdd) "app:unite.oplus.onet;" … 0125 …
    ///  0.229s PC->PH op=05 (0xecdd,0x18be) "app:unite.oplus.onet;"               <- PC 应答，无尾随字段
    ///  0.258s PH->PC op=06 (0x18be,0xecdd) "app:unite.oplus.onet;" … &lt;RSA 公钥&gt;
    ///  0.260s PC->PH op=02 (0xecdd,0x18be) "app:unite.oplus.onet;" 00 00 01 0125  <- PC 确认 293
    /// </code>
    /// body 结构：<c>[op][acceptor 2B][initiator 2B][appName ';'][尾随字段]</c>；
    /// 应答时两个 agent id **互换位置**（手机侧打印的 initiator/acceptor 与字节顺序相反）。
    /// </summary>
    private async Task HandleAgentFrameAsync(NetworkStream stream, string peer, byte[] body, AfSession af, CancellationToken ct)
    {
        if (body.Length < 6)
        {
            _log.Warn("ONet", $"sid=1 帧太短（{peer}）{body.Length}B: {Convert.ToHexString(body).ToLowerInvariant()}");
            return;
        }

        var op = body[0];
        var acceptor = (body[1] << 8) | body[2];
        var initiator = (body[3] << 8) | body[4];

        var end = Array.IndexOf(body, (byte)';', 5);
        if (end < 0)
        {
            _log.Warn("ONet", $"sid=1 帧缺少 appName 结束符（{peer}）: {Convert.ToHexString(body).ToLowerInvariant()}");
            return;
        }

        var appName = Encoding.UTF8.GetString(body, 5, end - 5);
        var tail = body.AsSpan(end + 1).ToArray();

        switch (op)
        {
            // 手机反向注册它自己的 app/session（官方时序 0.227s）：我方回 op=05（要求它出示公钥），
            // 它再回 op=06，我方最后回 op=02 status=0。少任何一步，手机侧 293 会话建不起来。
            case 0x01:
            {
                // 尾随：nSessions 2B | sessionIds[n] 2B | channelIds[n] 2B | qos 2n | payloadType n（Q1）
                var sessionCount = tail.Length >= 2 ? (tail[0] << 8) | tail[1] : 0;
                var session = sessionCount > 0 && tail.Length >= 4 ? (tail[2] << 8) | tail[3] : 0;
                if (session > 0)
                {
                    af.PeerAgentSessions[appName] = session;
                }

                var acceptorKnown = acceptor is 0x3F72 or 0x18BE;   // 我方两个已实测可用的 agent（0x3F72 = unite initiator）
                _log.Info("ONet", $"手机 agent 注册（{peer}）{appName} -> session={session} "
                                  + $"(acceptor=0x{acceptor:X4} initiator=0x{initiator:X4})，回 op=05"
                                  + (acceptorKnown ? string.Empty : "；注意 acceptor 不是我方声明的 agent"));

                var reply = new List<byte>(32) { 0x05, (byte)(initiator >> 8), (byte)initiator, (byte)(acceptor >> 8), (byte)acceptor };
                reply.AddRange(Encoding.UTF8.GetBytes(appName));
                reply.Add((byte)';');
                await SendAfAsync(af, stream, BuildAfFrame(1, reply.ToArray()), ct).ConfigureAwait(false);
                break;
            }

            // 手机送上它的 APK 签名证书公钥：回 op=02 做最终确认，尾随 status + nSessions + sessionIds
            case 0x06:
            {
                var session = af.PeerAgentSessions.TryGetValue(appName, out var known) ? known : 0;
                _log.Info("ONet", $"手机 agent 公钥（{peer}）{appName} {Math.Max(0, tail.Length - 4)}B，"
                                  + $"回 op=02 确认 session={session}");

                var reply = new List<byte>(40) { 0x02, (byte)(initiator >> 8), (byte)initiator, (byte)(acceptor >> 8), (byte)acceptor };
                reply.AddRange(Encoding.UTF8.GetBytes(appName));
                reply.Add((byte)';');
                reply.AddRange(new byte[] { 0x00, 0x00, 0x01, (byte)(session >> 8), (byte)session });
                await SendAfAsync(af, stream, BuildAfFrame(1, reply.ToArray()), ct).ConfigureAwait(false);
                break;
            }

            // 手机对我方注册的答复：status(1B) + nSessions(2B) + sessionIds[]（Q4）
            // 0=接受 / 1=acceptor 不在本机表或 initiator 不在我方服务表 / 5=重复注册。
            //
            // [!] status 是 **1 字节**，所以这里只能和 0~255 的常量比。
            //   旧注释里写的「10011=无公共 channel」**不属于这一层**
            //   （10011 塞不进一个字节，它大概率是别处见到的十进制错误码）；
            //   照抄会直接触发 CS0652「与整数常量比较无意义」，而且永远为 false —— 看着像判据，其实什么也没做。
            case 0x02:
            {
                var status = tail.Length >= 1 ? tail[0] : (byte)0xFF;
                var sessionCount = tail.Length >= 3 ? (tail[1] << 8) | tail[2] : 0;
                var session = sessionCount > 0 && tail.Length >= 5 ? (tail[3] << 8) | tail[4] : 0;

                // WinChannelService（app:oshare.win.agent）的确认帧：官方 #954 之后 3 帧才发 init
                //
                // [!] 必须**先**处理、且不写下面那组共享字段：那组字段是「853 注册」的等待器
                //   （RegisterAgentAsync）在轮询的。19:20:59 现场就是被 WinChannel 的
                //   `op=02 status=1 session=103` 覆盖，853 那条日志于是写成
                //   「被拒 statusCode=0x01 session=103」，把两个会话的结论搅在一起。
                if (appName == AfSession.WinChannelProfileId)
                {
                    if (status == 0)
                    {
                        af.WinAgentReady = true;
                        WinChannelReady = true;
                        _log.Info("ONet", $"WinChannelService 会话已建立（{peer}）session=0x{session:X4}"
                                          + "：手机侧文件通道已连上，现在才允许发 init.capability.sync");
                        SetFileStream(stream);   // 触发 FileChannelReady -> FileApiClient 才发 init
                    }
                    else
                    {
                        af.WinAgentRegisterSent = false;

                        // 17:27 现场：手机重连后不到 20ms 就回了 status=0x01，紧接着
                        // file.root 全部超时；同一套代码在 17:09 是通的。手机可能还没把
                        // WinChannelService 的服务表挂好。这里最多再补发 2 次（每次隔 600ms），
                        // 不改变 acceptor/initiator，避免陷入无限重注册。
                        if (af.WinAgentRetryCount < 2)
                        {
                            af.WinAgentRetryCount++;
                            _ = RetryWinChannelAgentAsync(stream, peer, af, ct);
                        }

                        _log.Warn("ONet", $"手机拒绝 WinChannelService 会话（{peer}）statusCode=0x{status:X2}"
                                          + $" acceptor=0x{af.PeerWinAgentId:X4} initiator=0x{AfSession.LocalWinChannelAgentId:X4}"
                                          + (af.WinAgentRetryCount > 0 ? $"，已排第 {af.WinAgentRetryCount} 次重试" : string.Empty)
                                          + (string.IsNullOrEmpty(af.RspSummary) ? string.Empty : $"；RSP={af.RspSummary}"));
                    }

                    break;
                }

                // 只有「853 注册」的答复才写这组共享字段（WinChannel 的在上面已经 return/break 掉了）。
                af.AgentReplyStatus = status;
                af.AgentReplySession = session;
                af.AgentReplyGeneration = af.AgentRegisterGeneration;
                af.PeerConfirmedSession = session;

                if (status == 0 && session == DataBusProtocol.AfSessionId)
                {
                    af.DataBusReady = true;
                    if (af.DataBusReadyUtc == DateTime.MinValue)
                    {
                        af.DataBusReadyUtc = DateTime.UtcNow;   // 重放判定的时间锚点，见字段注释
                    }
                    SetBusSink(stream, af);      // 之后 screen_cast_disconnect 之类的补刀信令从这里发
                    _log.Info("ONet", $"手机已接受我方 agent 注册：session={session}（853 进会话表，DataBus 可发）");

                    // 官方 抓包：unite 会话完成后才注册 WinChannelService（#790），它确认（#954）后立刻发 init（#957）。
                    await RegisterWinChannelAgentAsync(stream, peer, af, ct).ConfigureAwait(false);
                }
                else if (status is 1 or 5)
                {
                    var reason = status == 1
                        ? "acceptor 不存在 / initiator 不在我方服务表"
                        : "重复注册（通道表里已有该 agent，常见于上一次会话没清干净）";
                    _log.Warn("ONet", $"手机**拒绝**我方 agent 注册（{peer}）session={session} statusCode=0x{status:X2}（{reason}）"
                                      + "；853 会话未建立，DataBus 帧会被手机按 `Session Details not present` 丢弃");
                }
                else if (status != 0)
                {
                    _log.Warn("ONet", $"手机**拒绝**我方 agent 注册（{peer}）session={session} statusCode=0x{status:X2}（未登记的含义）"
                                      + "；853 会话未建立，DataBus 帧会被手机按 `Session Details not present` 丢弃");
                }
                else
                {
                    _log.Warn("ONet", $"手机确认的会话不是 DataBus 会话（{peer}）session={session}");
                }

                break;
            }

            // 手机要求我方出示身份（SC AUTH req）：必须回 op=06，否则它的认证监听超时（Q4）
            case 0x05:
            {
                var spki = LocalSignaturePublicKey.Value;
                var reply = new List<byte>(spki.Length + 40)
                {
                    0x06, (byte)(initiator >> 8), (byte)initiator, (byte)(acceptor >> 8), (byte)acceptor,
                };
                reply.AddRange(Encoding.UTF8.GetBytes(appName));
                reply.Add((byte)';');
                reply.Add(0x00);                                   // certType=0（有证书）
                reply.Add(0x02);                                   // keyType：官方 PC 回 op=06 时是 0x02（pcap #848），手机自报是 0x01（#690）
                reply.Add((byte)(spki.Length >> 8));
                reply.Add((byte)spki.Length);
                reply.AddRange(spki);

                _log.Info("ONet", $"手机要求身份（{peer}）{appName}，回 op=06（SPKI {spki.Length}B）");
                await SendAfAsync(af, stream, BuildAfFrame(1, reply.ToArray()), ct).ConfigureAwait(false);
                break;
            }

            default:
                _log.Info("ONet", $"sid=1 未知 op=0x{op:X2}（{peer}）{appName} tail={Convert.ToHexString(tail).ToLowerInvariant()}");
                break;
        }
    }

    /// <summary>
    /// `op=06` 载荷里要交的「APK 签名证书公钥」= X.509 SubjectPublicKeyInfo DER。
    /// 手机侧只把它存进 `f1021b`，抓包里没发现基于它的二次校验（Q4 未确证部分），
    /// 所以这里用本机运行时生成的 RSA-2048 SPKI（官方 PC 也是 rsaEncryption SPKI，1024/2048）。
    /// </summary>
    private static readonly Lazy<byte[]> LocalSignaturePublicKey = new(() =>
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportSubjectPublicKeyInfo();
    });

    /// <summary>
    /// <c>sid=4</c> 端口表查询。手机发 <c>01 02 02 "streaming;" 00 "filetransfer;"</c>，
    /// 官方 PC 回 <c>02 02 02 00 "8989;" 00 00 "8990;"</c>（即 <see cref="PreludePortTableFrame"/>）。
    /// </summary>
    private async Task HandlePortTableQueryAsync(NetworkStream stream, string peer, byte[] body, AfSession af, CancellationToken ct)
    {
        var names = Encoding.ASCII.GetString(body).Replace('\0', ' ').Trim();
        _log.Info("ONet", $"手机 sid=4 端口表查询（{peer}）op=0x{body[0]:X2} 请求={names}");

        if (af.PortTableReplies >= 4)
        {
            _log.Warn("ONet", $"sid=4 查询已回 {af.PortTableReplies} 次，停止应答（{peer}）");
            return;
        }

        af.PortTableReplies++;
        await SendAfAsync(af, stream, Convert.FromHexString(PreludePortTableFrame), ct).ConfigureAwait(false);
        _log.Info("ONet", $"已回 sid=4 端口表（{peer}）第 {af.PortTableReplies} 次");

        // 官方 抓包 就是这个顺序：#5 手机问端口表 → #6 PC 回 → #6 PC 报四服务 → #7 手机回注册。
        // 在这里报服务，既保证 AF 认证已完成，也不会抢在 PD 阶段把连接打断。
        await MaybeAnnounceServicesAsync(stream, peer, af, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 每条连接**只报一次** 0x0008 服务，报完才把这条 TCP 挂成文件通道
    /// （<c>file.*</c> 必须在注册之后发，否则手机不理；见 <see cref="FileChannelReady"/>）。
    /// </summary>
    private async Task MaybeAnnounceServicesAsync(NetworkStream stream, string peer, AfSession af, CancellationToken ct)
    {
        if (af.ServicesAnnounced)
        {
            return;
        }

        af.ServicesAnnounced = true;
        await AnnounceAfServicesAsync(stream, peer, af, ct).ConfigureAwait(false);

        if (IsDataBusChannel)
        {
            SetFileStream(stream);
        }
    }

    /// <summary>
    /// 官方 抓包 #10（301B）的 PC 实现清单（<code>00 08 02 02 00 00 00 00 00 04</code> + 四个实现）。
    /// <para>除了 WinChannelService=0x1473 与抓包一致外，FileTransferReceiver 的 consumer 改用
    /// <see cref="AfSession.LocalConsumerAgentId"/>=0x3F72（原抓包 0x63BE 真机实测注册 853 无回应），
    /// 与 <see cref="PreludeServiceFrame"/> 保持同一套 id；两帧无论谁后到，手机服务表里都同时有
    /// 0x3F72（DataBus 853）和 0x1473（WinChannel），不会再互相覆盖。</para>
    /// </summary>
    private const string PcImplementationFrameHex =
        "012b0008020200000000000453747265616d5472616e73666572536572766963" +
        "653b3b0002678473797374656d3a73747265616d7472616e736665723b010001" +
        "000a002973797374656d3a73747265616d7472616e736665723b010000000a46" +
        "696c655472616e73666572536572766963653b3b00024ae173797374656d3a66" +
        "696c657472616e736665723b010001000a482373797374656d3a66696c657472" +
        "616e736665723b010000000a46696c655472616e736665725265636569766572" +
        "3b3b00023f726170703a756e6974652e6f706c75732e6f6e65743b010001000a" +
        "18be6170703a756e6974652e6f706c75732e6f6e65743b010000000a57696e43" +
        "68616e6e656c536572766963653b3b000114736170703a6f73686172652e7769" +
        "6e2e6167656e743b010001000a";

    /// <summary>手机自报服务那一帧（<c>01 03 FF FF FF FF N …</c>，即 抓包 #9 的形状）。</summary>
    private static bool IsServiceAnnounceFromPhone(byte[] body)
        => body.Length > 8 && body[0] == 0x01 && body[1] == 0x03 && body[2] == 0xFF && body[3] == 0xFF;

    /// <summary>发 PC 实现清单（每连接一次；见 <see cref="PcImplementationFrameHex"/>）。</summary>
    private async Task SendPcImplementationAsync(NetworkStream stream, string peer, AfSession af, CancellationToken ct)
    {
        var frame = Convert.FromHexString(PcImplementationFrameHex);

        await af.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            _log.Info("AF", $"[AF-REG] PC 实现清单已声明（{peer}，{frame.Length}B）："
                              + "StreamTransferService / FileTransferService / FileTransferReceiver / WinChannelService");
        }
        catch (Exception ex)
        {
            _log.Warn("AF", $"[AF-REG] PC 实现清单发送失败（{peer}）：{ex.Message}");
        }
        finally
        {
            af.WriteLock.Release();
        }
    }

    /// <summary>Capex RSP 里的一条 agent 声明（`af/el/l.java:411-421` 解析顺序的原样映射）。</summary>
    private sealed record CapexAgentRecord(string AppName, int AgentId, string ProfileId, byte Role);

    /// <summary>
    /// 解析 Capex RSP 的全部 agent 记录。布局（`af/el/l.e(pv.a)`）：
    /// <c>[02][queryType][checksum 4B][recordNum 2B]</c>
    /// 每条 record：<c>appName ';' appHash ';' agentCount 2B</c>
    /// 每个 agent：<c>agentId 2B profileId ';' profileVersion 2B role 1B connTimeOut 2B</c>。
    /// 解析失败的地方直接停（不猜边界），把已解出的记录返回。
    /// </summary>
    private static List<CapexAgentRecord> ParseCapexAgents(byte[] body)
    {
        // 校验和长度 = 4B（不是 3B）。真实帧（2026-11-20 13:32 / 13:41 两条 RSP 逐字）：
        //   02 03 | b5 16 18 f0 | 00 02 | "com.heytap.accessory;" …
        //   02 03 | 95 d7 96 00 | 00 02 | "com.heytap.accessory;" …
        // 即 [kind=02][queryType=03][checksum 4B][记录数 2B]。
        // 早先按 3B 校验和跳过，正好把 «记录数» 挪到校验和第 4 个字节上 ⇒ 记录数读成 0x9600/0xf000，
        // 一般直接读空（13:41 那次就报「没有 provider agent」），偶尔凑巧能解出来（13:32 那次）。
        var result = TryParseCapexAgents(body, 5);
        if (result.Count == 0)
        {
            // 兼容老形状（校验和 3B）：只在 5B 版本解不出时才用。
            result = TryParseCapexAgents(body, 4);
        }

        return result;
    }

    private static List<CapexAgentRecord> TryParseCapexAgents(byte[] body, int checksumBytes)
    {
        var result = new List<CapexAgentRecord>();
        if (body.Length < 7)
        {
            return result;
        }

        var index = 1;
        if (body[index] is 2 or 3)
        {
            index += checksumBytes;
        }

        var records = ReadU16(body, ref index);

        // 记录数是 2B，解错时会是个离谱的大数：直接判为「这份偏移不对」。
        if (records is <= 0 or > 64)
        {
            return result;
        }
        for (var r = 0; r < records && index < body.Length; r++)
        {
            var appName = ReadAfString(body, ref index);
            _ = ReadAfString(body, ref index);          // appHash（空串）
            var agentCount = ReadU16(body, ref index);

            for (var a = 0; a < agentCount && index + 2 <= body.Length; a++)
            {
                var agentId = ReadU16(body, ref index);

                // 特例（`el/l.java:326` 的 `pv.d.a()` -> 下一字节是 '='）：profileId 是 17B 定长，且**没有**
                // version/role/connTimeOut 三个字段。这类记录不带 role，用 0xFF 标记，绝不参与 acceptor 选择。
                if (index < body.Length && body[index] == 0x3D)
                {
                    index++;
                    var fixedId = Encoding.ASCII.GetString(body, index, Math.Min(17, body.Length - index));
                    index = Math.Min(index + 17, body.Length);
                    result.Add(new CapexAgentRecord(appName, agentId, fixedId, 0xFF));
                    continue;
                }

                var profileId = ReadAfString(body, ref index);
                if (index + 5 > body.Length)
                {
                    return result;
                }

                index += 2;                              // profileVersion
                var role = body[index++];                // role 本体（低 2 位 = provider/consumer）
                index += 2;                              // connTimeOut

                result.Add(new CapexAgentRecord(appName, agentId, profileId, role));
            }
        }

        return result;
    }

    /// <summary>按 Q3 取 acceptor：onet profile 且 <c>role &amp; 0x03 == 0</c>；多条时优先 <c>com.heytap.accessory</c> 那条。</summary>
    private static CapexAgentRecord? PickAcceptor(List<CapexAgentRecord> agents, string profileId)
    {
        var candidates = agents.Where(a => a.ProfileId == profileId && (a.Role & 0x03) == 0).ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        var platform = candidates.Where(a => a.AppName.Contains("heytap.accessory", StringComparison.OrdinalIgnoreCase)).ToList();
        return platform.Count > 0 ? platform[0] : candidates[0];
    }

    /// <summary>大端 u16（越界返回 0 并停住，不用异常打断整个解析）。</summary>
    private static int ReadU16(byte[] body, ref int index)
    {
        if (index + 2 > body.Length)
        {
            index = body.Length;
            return 0;
        }

        var value = (body[index] << 8) | body[index + 1];
        index += 2;
        return value;
    }

    /// <summary>读 `;` 结尾的字符串（不含分号）；没有分号时读到末尾。</summary>
    private static string ReadAfString(byte[] body, ref int index)
    {
        var start = index;
        while (index < body.Length && body[index] != 0x3B)
        {
            index++;
        }

        var value = Encoding.ASCII.GetString(body, start, index - start);
        if (index < body.Length)
        {
            index++;                                     // 跳过 ';'
        }

        return value;
    }

    /// <summary>
    /// 构造 <c>sid=1 / op=01</c> 的 agent 注册帧。官方原文（37B）：
    /// <c>01 | 49a8 | 3f72 | "app:unite.oplus.onet;" | 00 01 | 0355 | 0068 | 0001 | 00</c>
    /// —— 前一个 id 是手机分配的 acceptor，后一个是我方服务帧里声明的 initiator。
    /// </summary>
    private static byte[]? BuildAgentRegisterFrame(AfSession af, out int acceptor)
    {
        acceptor = af.PeerAppAgentId;
        if (acceptor <= 0)
        {
            return null;
        }

        var app = Encoding.ASCII.GetBytes(OnetProfileId + ";");
        var body = new List<byte>(app.Length + 12)
        {
            0x01,
            (byte)(acceptor >> 8), (byte)acceptor,
            // 我方 initiator（= 0x3f72）。注意：常量直接 (byte) 会触发 CS0221（常量截断），必须显式 & 0xFF。
            (byte)((AfSession.LocalConsumerAgentId >> 8) & 0xFF), (byte)(AfSession.LocalConsumerAgentId & 0xFF),
        };
        body.AddRange(app);
        body.AddRange(new byte[]
        {
            0x00, 0x01,                                   // 会话条数 = 1
            (byte)((DataBusProtocol.AfSessionId >> 8) & 0xFF), (byte)(DataBusProtocol.AfSessionId & 0xFF),   // 853 -> 03 55
            0x00, 0x68,                                   // channelIds[0] = 104（手机侧 onet 唯一的 channel，Q5）
            0x00, 0x01, 0x00,                             // qos.type=0 / qos.classType=1 / payloadType=0
            // [!] 38B 这套（带最后 1 字节）在 14:20 被手机接受过；14:40 改成官方 37B 时手机反而静默，
            //     所以先保持「已被接受」的形状，不要为了跟抓包等长而回退已验证的行为。
        });

        return BuildAfFrame(1, body.ToArray());
    }

    /// <summary>
    /// 官方 抓包 #790 逐字 37B：
    /// <code>
    /// 01 | 4881 | 1473 | "app:oshare.win.agent;" | 00 01 | 00 67 | 00 68 | 00 01
    /// </code>
    /// acceptor = 手机 RSP 里 <c>app:oshare.win.agent</c> 的 provider；initiator = 我方 0x1473。
    /// 手机回 op=05（#847）→ 我方回 op=06 带 SPKI（#848）→ 手机回 op=02（#954）→ **紧接着才发 init**（#957）。
    /// </summary>
    private async Task RegisterWinChannelAgentAsync(NetworkStream stream, string peer, AfSession af, CancellationToken ct)
    {
        if (af.WinAgentRegisterSent)
        {
            return;
        }

        if (af.PeerWinAgentId <= 0)
        {
            _log.Warn("ONet", $"手机 RSP 里没有 {AfSession.WinChannelProfileId} 的 provider agent，跳过 WinChannel 注册（{peer}）");
            return;
        }

        af.WinAgentRegisterSent = true;

        var app = Encoding.ASCII.GetBytes(AfSession.WinChannelProfileId + ";");
        var body = new List<byte>(app.Length + 12)
        {
            0x01,
            (byte)((af.PeerWinAgentId >> 8) & 0xFF), (byte)(af.PeerWinAgentId & 0xFF),
            (byte)((AfSession.LocalWinChannelAgentId >> 8) & 0xFF), (byte)(AfSession.LocalWinChannelAgentId & 0xFF),
        };
        body.AddRange(app);
        body.AddRange(new byte[]
        {
            0x00, 0x01,            // 会话条数 = 1
            0x00, 0x67,            // sessionId（官方 0x0067）
            0x00, 0x68,            // channelId 104
            0x00, 0x01, 0x00,      // qos.type=0 / qos.classType=1 / payloadType=0
        });

        var frame = BuildAfFrame(1, body.ToArray());
        await SendAfAsync(af, stream, frame, ct).ConfigureAwait(false);
        _log.Info("ONet", $"已发 WinChannelService agent 注册（{peer}）：acceptor=0x{af.PeerWinAgentId:X4} "
                          + $"initiator=0x{AfSession.LocalWinChannelAgentId:X4} {frame.Length}B（官方 37B）");
    }

    /// <summary>
    /// WinChannelService 被拒绝后的延迟重试。只用于「手机刚重连、服务表还没挂好」这种瞬时状态；
    /// 每次重试都重新走 <see cref="RegisterWinChannelAgentAsync"/>，但如果 acceptor 已经失效，
    /// 下一次仍会被拒 —— 上限 2 次就是为此。
    /// </summary>
    private async Task RetryWinChannelAgentAsync(NetworkStream stream, string peer, AfSession af, CancellationToken ct)
    {
        try
        {
            await Task.Delay(600, ct).ConfigureAwait(false);
            if (!af.WinAgentReady && !ct.IsCancellationRequested)
            {
                await RegisterWinChannelAgentAsync(stream, peer, af, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 连接已断，正常退出
        }
        catch (Exception ex)
        {
            _log.Warn("ONet", $"WinChannelService 重试失败（{peer}）：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// 发 <c>sid=1 / op=01</c> 注册 853 会话，并**等到手机 <c>op=02 statusCode==0</c>** 才算成功。
    /// 依据 `docs/反编译报告-投屏准入与ODMF.md` Q0/Q5：
    /// <list type="number">
    ///   <item>acceptor 只能用手机在本次 RSP 里分配的 provider agent（Q3），否则 `Acceptor ID … not present locally`；</item>
    ///   <item>手机没建会话表之前发 853 = 白丢（Q5 时间线：我们比 <c>SC req</c> 早 9ms 就发数据了）；</item>
    ///   <item>失败可按新到的 RSP 重试 —— 手机可能先回 RSP、后回 op=02，也可能顺序反了。</item>
    /// </list>
    /// </summary>
    private async Task<bool> RegisterAgentAsync(NetworkStream stream, AfSession af, string peer, CancellationToken ct)
    {
        const int attempts = 3;

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            // RSP 可能比 Capex Confirm 晚到：最多等 2.5s 拿到手机分配的 acceptor。
            var deadline = DateTime.UtcNow.AddMilliseconds(2500);
            while (af.PeerAppAgentId <= 0 && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                await Task.Delay(25, ct).ConfigureAwait(false);
            }

            var frame = BuildAgentRegisterFrame(af, out var acceptor);
            if (frame is null)
            {
                _log.Warn("ONet", $"agent 注册第 {attempt}/{attempts} 次：手机 RSP 还没给出 {OnetProfileId} 的 provider agent（{peer}）");
                continue;
            }

            af.AgentRegisterGeneration++;
            var generation = af.AgentRegisterGeneration;
            af.AgentRegisterSent = true;

            await SendAfAsync(af, stream, frame, ct).ConfigureAwait(false);
            _log.Info("ONet", $"已发 agent 注册（{peer}）第 {attempt}/{attempts} 次："
                              + $"acceptor=0x{acceptor:X4} initiator=0x{AfSession.LocalConsumerAgentId:X4} "
                              + $"session={DataBusProtocol.AfSessionId} channel=104");

            // 官方 0.185s 发 op=01、0.217s 收到 op=02 —— 给 2s 足够。
            var replyDeadline = DateTime.UtcNow.AddMilliseconds(2000);
            while (af.AgentReplyGeneration != generation && DateTime.UtcNow < replyDeadline && !ct.IsCancellationRequested)
            {
                await Task.Delay(20, ct).ConfigureAwait(false);
            }

            if (af.AgentReplyGeneration != generation)
            {
                _log.Warn("ONet", $"agent 注册第 {attempt}/{attempts} 次：2s 内没等到手机 op=02（{peer}）");
                continue;
            }

            if (af.AgentReplyStatus == 0 && af.AgentReplySession == DataBusProtocol.AfSessionId)
            {
                af.DataBusReady = true;
                if (af.DataBusReadyUtc == DateTime.MinValue)
                {
                    af.DataBusReadyUtc = DateTime.UtcNow;   // 重放判定的时间锚点，见字段注释
                }
                SetBusSink(stream, af);
                return true;
            }

            _log.Warn("ONet", $"agent 注册被拒（{peer}）statusCode=0x{af.AgentReplyStatus:X2} "
                              + $"session={af.AgentReplySession} acceptor=0x{acceptor:X4} "
                              + $"initiator=0x{AfSession.LocalConsumerAgentId:X4}："
                              + (af.AgentReplyStatus == 1
                                  ? "acceptor 不在手机本机服务表 / initiator 不在我方服务表 —— 检查 RSP 里的 agentId 与 role"
                                  : "见 Q4 的 statusCode 取值表"));

            // 取证：这一帧的原文 + 手机 RSP 解析出的一行摘要。
            //   0x03 不在官方取值表里（只有 0/1/5），要判断是「acceptor 取错」还是
            //   「手机侧根本没收这个 profile」，只能看这两样（2026-12-15）。
            _log.Warn("ONet", $"  [853-取证] 发出 {frame.Length}B：{Convert.ToHexString(frame).ToLowerInvariant()}");
            _log.Warn("ONet", $"  [853-取证] 手机 RSP：{af.RspSummary}");

            // [!!!] 2026-12-15 定案（19:20 现场翻转了 12-08 的判断）：
            //   **被拒之后不能把 acceptor 清掉重问 Capex**。
            //   19:21 现场：第 1 次 853 注册带着 RSP 给的 0xB384 被回 0x03；
            //   随后这里把 PeerAppAgentId/PeerWinAgentId 清零 + 按 2/3/1 重问 Capex，
            //   结果重问回来的 RSP 里**再也没有 onet 的 provider**，第 2/3 次直接连帧都组不出来
            //   （「手机 RSP 还没给出 app:unite.oplus.onet 的 provider agent」），
            //   这条连接就再也修不回来 —— 退避重试全打了空。
            //   而 18:18 能跑通的那次，用的正是**同一条连接里 RSP 第一次给的那个 id**。
            //   => acceptor 只在「新一轮 RSP 给出不同的 provider」时更新（见 CapexMsgResponse），
            //      被拒只退避重发 op=01。Capex 只问官方那个 session（2），
            //      19:21:00.708 主通道在 2/3/1 三连问之后被手机断掉，不再这么干。
            await Task.Delay(300, ct).ConfigureAwait(false);
        }

        af.DataBusReady = false;
        return false;
    }

    /// <summary>解析 Query 里的 profileId 列表（`;` 分隔，最后一个可能没有 `;`）。</summary>
    private static List<string> ParseCapexQuery(byte[] body)
    {
        var result = new List<string>();
        var index = 1;
        if (index >= body.Length)
        {
            return result;
        }

        var queryType = body[index++];
        if (queryType is 2 or 3)
        {
            index += 4;   // checksum
        }

        if (index < body.Length)
        {
            index++;      // recordNum
        }

        var start = index;
        for (var i = index; i < body.Length; i++)
        {
            if (body[i] == 0x3B)
            {
                if (i > start)
                {
                    result.Add(Encoding.ASCII.GetString(body, start, i - start));
                }

                start = i + 1;
            }
        }

        if (start < body.Length)
        {
            result.Add(Encoding.ASCII.GetString(body, start, body.Length - start));
        }

        return result;
    }

    /// <summary>
    /// Capex RSP：<c>[02][queryType][checksum 4B][recordNum 2B]</c> +
    /// 每个 app：<c>appName;appHash;agents(2B)</c>，
    /// 每个 agent：<c>agentId(2B) profileId; profileVersion(2B) role(1B) connTimeOut(2B)</c>。
    /// </summary>
    private async Task SendCapexResponseAsync(AfSession af, NetworkStream stream, int sessionId, IReadOnlyList<string> profileIds, CancellationToken ct)
    {
        var profiles = profileIds.Count > 0 ? profileIds.ToList() : new List<string> { CapexProfileId };

        // 手机侧第二道校验（`zt/l.java:1307-1326`）要求 op=01 的 localAgentId 出现在**我方声明的服务列表**里，
        // 所以不管手机问没问，RSP 里都要带上 onet。
        if (!profiles.Contains(OnetProfileId))
        {
            profiles.Add(OnetProfileId);
        }

        // 剪贴板服务（app:clipboardservice）必须无条件声明：手机 `ClipBoardServiceConsumer.findPeerAgents()`
        // 只认 Capex 里 role=provider 的 agent，0x0008 申报对它是无效的。
        if (!profiles.Contains(AfOfficialClipboardServiceId))
        {
            profiles.Add(AfOfficialClipboardServiceId);
        }

        // 我方服务表里的 agentId 照抄官方 PC 的 RSP（`解析脚本` 解 官方抓包 的 297B 帧）：
        //   system:streamtransfer -> 0x6784(consumer) / 0x0029(provider)
        //   system:filetransfer   -> 0x4ae1 / 0x4823
        //   app:unite.oplus.onet  -> 0x3f72 / 0x18be   <- op=01 的 localAgentId 必须取这里
        //   app:oshare.win.agent  -> 0x57e0（只有一个）
        // onet 的 provider（0x18be）必须声明：手机据此反向向我方发起 op=01（声明它自己的 293 会话），
        // 少了它手机那一侧的 DataBus 会话永远建不起来（Q0「附带发现 2」）。
        var declarations = new List<(int AgentId, string ProfileId, byte Role)>();
        foreach (var profileId in profiles)
        {
            if (!LocalAgentTable.TryGetValue(profileId, out var ids))
            {
                declarations.Add((1, profileId, 1));
                continue;
            }

            declarations.Add((ids.Consumer, profileId, 1));
            if (ids.Provider != 0)
            {
                declarations.Add((ids.Provider, profileId, 0));
            }
        }

        // 剪贴板只报 provider（role=0）：手机侧是 consumer，它 findPeerAgents 要找的就是 provider。
        // 若同时报一个 consumer，手机会以为 PC 也要拉它的剪贴板，反而多出一条无关通道。
        declarations.RemoveAll(d => d.ProfileId == AfOfficialClipboardServiceId && d.Role == 1);

        var body = new List<byte>(128)
        {
            CapexMsgResponse,
            3,                                  // queryType=3
            0xFF, 0xFF, 0xFF, 0xFF,             // checksum
            0, 1,                               // recordNum = 1 个 app（2B 大端）
        };

        WriteAfString(body, "OHelper");
        body.Add(0x3B);
        WriteAfString(body, string.Empty);      // appHash 留空
        body.Add(0x3B);
        body.Add((byte)(declarations.Count >> 8));
        body.Add((byte)(declarations.Count & 0xFF));

        foreach (var (agentId, profileId, role) in declarations)
        {
            body.Add((byte)(agentId >> 8)); body.Add((byte)agentId);
            WriteAfString(body, profileId);
            body.Add(0x3B);
            // profileVersion：默认 0x0100(256)，与官方 297B 帧一致；
            // 剪贴板按官方 pantaConnSDKDll 的服务表写 0x0101（clipboardservice/app:clipboardservice/1.1）。
            var versionMajor = profileId == AfOfficialClipboardServiceId ? (byte)1 : (byte)0;
            body.Add(versionMajor); body.Add(1);
            body.Add(role);                     // role：0=provider / 1=consumer
            body.Add(0); body.Add(10);          // connTimeOut = 10s（官方值）
        }

        await SendAfAsync(af, stream, BuildAfFrame(sessionId, body.ToArray()), ct).ConfigureAwait(false);
    }

    private static void WriteAfString(List<byte> buffer, string value)
        => buffer.AddRange(Encoding.ASCII.GetBytes(value));

    /// <summary>
    /// 我方在 Capex RSP 里声明的 agent 表（官方 PC 297B 帧的逐条还原）。
    /// <see cref="OnetProfileId"/> 的 consumer id 必须与 <see cref="AfSession.LocalConsumerAgentId"/> 一致，
    /// provider id 必须与手机反向我方注册时填的 acceptor 一致。
    /// </summary>
    private static readonly Dictionary<string, (int Consumer, int Provider)> LocalAgentTable = new(StringComparer.Ordinal)
    {
        ["system:streamtransfer"] = (0x6784, 0x0029),
        ["system:filetransfer"] = (0x4AE1, 0x4823),
        [OnetProfileId] = (AfSession.LocalConsumerAgentId, AfSession.LocalProviderAgentId),
        ["app:oshare.win.agent"] = (0x57E0, 0),
        // 剪贴板 ICDF 服务：手机侧 consumer（channelId=104，ClipBoardService/copyToClip）反向连 provider。
        // provider 必须出现在 Capex RSP 里，否则手机永远 findPeerAgents 到空表。
        [AfOfficialClipboardServiceId] = (0x5B01, 0x5B02),
    };

    /// <summary>一条数据通道上的 AF 认证状态（每条连接独立）。</summary>
    private sealed class AfSession
    {
        /// <summary>
        /// Capex 会话号 = 2：`rj/b.k()` 里 `zt.a.b(accId)` 随机分配后立刻 `f(2L,false)` 强制改成 2，
        /// 然后把 Capex 监听 `el.m` 挂到这个会话上。反编译实证，别再猜 1/3。
        /// </summary>
        public const int DefaultSessionId = 2;

        public byte[]? Ksc;

        /// <summary>本连接 AF 认证通过时对端的归一化 IP 与 deviceId（只属于本连接，避免被其它连接覆盖）。</summary>
        public string? PeerIp;
        public string? PeerDeviceId;

        /// <summary>
        /// 本连接 AF 认证生成的 AppCipher qcqs（qc ‖ qs）。
        /// 必须按连接保存在会话对象里，不能用实例字段或静态字段，避免并发连接互相覆盖。
        /// </summary>
        public byte[]? UplinkQcQs;
        public byte[] ClientChallenge = Array.Empty<byte>();
        public ulong ClientTime;
        public byte[] ServerChallenge = Array.Empty<byte>();
        public ulong ServerTime;
        public bool Confirmed;

        /// <summary>认证后收到的 AF 业务帧数量（>0 说明 session 选对了）。</summary>
        public int CapexReplies;

        /// <summary>Capex 完成后是否已开始推送 DataBus（每条连接只推一轮，之后周期重推）。</summary>
        public bool DataBusStarted;

        /// <summary>
        /// 本轮 DataBus 基线（hello / topic_sync / MacConnect ×6 / cast_ability_sync ×3）是否已发完。
        /// <c>rsp_odmf_key</c> 必须等它为真再发：手机 <c>CastDeviceUtils.mIsPcSupportOdmf</c> 默认 false，
        /// 只在收到 <c>cast_ability_sync/pc_devicetype_supportodmf</c> 时才置 true，而 <c>startCast</c>
        /// 会在收到 rsp 的瞬间把该值拷进 <c>PARAM_SINK_SUPPORT_ODMF</c> 交给引擎。顺序反了，
        /// 引擎拿到的就是 false（15:02 实测：rsp 44.882 -> startCast，能力通告 45.375 才到）。
        /// </summary>
        public volatile bool DataBusPublished;

        /// <summary>
        /// 上一次发 <c>process_cast_conflict</c> 的时刻（UTC），<see cref="DateTime.MinValue"/> = 没发过。
        ///
        /// <para>[!!] 这里是**限频**而不是「每会话一次」（2026-11-06 13:5x 修正）：手机每 10s
        /// 重试一条 <c>req_odmf_key</c>，我们每拒一次就把它重新打进「等 key」中间态；
        /// 若只允许发一次，用户在窗口内点一下投屏被拒之后，手机就再也没人救了。
        /// 限频 6s（&lt; 10s 重试周期）既保证每条重试后都能清一次，又不会抖。</para>
        /// </summary>
        public DateTime LastForceStopUtc;

        /// <summary>
        /// 手机为每个 app 声明的 AF 会话号，来自它发来的 <c>sid=1 / op=01</c> 注册。
        /// 官方抓包里：手机把 <c>app:unite.oplus.onet</c> 绑到 <c>0x0125(293)</c>。
        /// </summary>
        public readonly Dictionary<string, int> PeerAgentSessions = new(StringComparer.Ordinal);

        /// <summary>
        /// 手机对我方 agent 注册（<c>sid=1 / op=01</c>）回 <c>op=02</c> 时带回来的会话号。
        /// 等于 <see cref="DataBusProtocol.AfSessionId"/>（853）才说明 DataBus 会话在手机侧已建好。
        /// </summary>
        public int PeerConfirmedSession;

        /// <summary>已回复 sid=4 端口表查询的次数（官方对每次查询回一帧，这里限次防回环）。</summary>
        public int PortTableReplies;

        /// <summary>
        /// 手机在它的 Capex RSP 里为 <c>app:unite.oplus.onet</c> 分配的 **provider** agentId
        /// （<c>role &amp; 0x03 == 0</c>）—— 这是 `<c>op=01</c>` 里必须填的 acceptor。
        /// 该 id 由手机**每次连接重新分配**（官方 0x49a8 / 我方实测 0xc495），写死必被拒：
        /// <c>Acceptor ID … not present locally</c> -> <c>Rejecting service connection … errorCode: 1</c>。
        /// 依据：`docs/反编译报告-投屏准入与ODMF.md` Q3（`af/el/l.java:411-421` 的 role 位定义）。
        /// </summary>
        public int PeerAppAgentId;

        /// <summary>手机侧同 profile 的 consumer agentId（<c>role &amp; 0x03 == 1</c>），仅用于日志对照，**不能**当 acceptor。</summary>
        public int PeerConsumerAgentId;

        /// <summary>
        /// 我方 consumer agentId = <c>0x3f72</c>。来源不是「抓包常量」，而是我方自己发出的
        /// <see cref="PreludeServiceFrame"/> 里 <c>app:unite.oplus.onet</c> 的 consumer agent（role=1）：
        /// `...3b3b 00 02 | 3f72 "app:unite.oplus.onet;" 0100 01 000a | 18be "app:unite.oplus.onet;" 0100 00 000a`。
        /// 手机侧第二道校验要求 `op=01.localAgentId ∈ 我方服务列表`（`zt/l.java:1307-1326`），所以必须与它一致。
        /// </summary>
        /// <summary>
        /// 我方 unite 会话的 initiator agentId = <c>0x3f72</c>。
        /// <para>[!] 2026-11-20 14:40 真机实测：改成「实现清单里声明的 0x63BE」后，手机对 op=01
        /// **完全不回 op=02**（3 次重试 + 4 轮重试全部静默），853 会话因此建不起来；
        /// 改回 0x3F72 后手机每次都回 op=02 status=0（12:12 / 12:39 / 13:32 / 14:02 / 14:08 / 14:13 / 14:20 共 7 次）。
        /// 结论：手机并不要求 initiator 必须出现在对方服务表里，但**不能**用实现清单里已经登记的 id
        /// （0x63BE 是 FileTransferReceiver 的 consumer，手机那边已有绑定，重复注册被静默丢弃）。</para>
        /// </summary>
        public const int LocalConsumerAgentId = 0x3F72;

        /// <summary>
        /// 我方 provider agentId = <c>0x18be</c>（同上，官方 PC 服务帧里 role=0 那个）。
        /// 手机反向 <c>op=01</c> 的 acceptor 就是它 —— 官方抓包 `01 18be ecdd …` 逐字节印证。
        /// </summary>
        public const int LocalProviderAgentId = 0x18BE;

        /// <summary><c>app:oshare.win.agent</c>（WinChannelService）的 profile 名，官方 抓包 #664 实现清单里就有。</summary>
        public const string WinChannelProfileId = "app:oshare.win.agent";

        /// <summary>
        /// 我方 WinChannelService agentId = <c>0x1473</c>：官方 抓包 #664 实现清单里
        /// `WinChannelService;; 0001 1473 "app:oshare.win.agent;" 0100 01 000a`，
        /// 且 #790 的 op=01 initiator 逐字就是 0x1473。
        /// </summary>
        public const int LocalWinChannelAgentId = 0x1473;

        /// <summary>是否已发出 agent 注册（sid=1 / op=01）。</summary>
        public bool AgentRegisterSent;

        /// <summary>手机 RSP 里 <c>app:oshare.win.agent</c> 的 provider agentId（官方抓包 0x4881）。</summary>
        public int PeerWinAgentId;

        /// <summary>
        /// 最近几份 Capex RSP 解析出来的一行摘要（app/id/profile/role）。
        /// 853 被拒时跟着一条 Warn 打出来 —— 否则「RSP 里到底有没有 onet 的 provider、role 是多少」
        /// 只有 Info 行（LogSaveCategories 默认为空，不落盘），现场等于没有证据（2026-12-15）。
        /// </summary>
        public string RspSummary = string.Empty;

        /// <summary>是否已发 <c>app:oshare.win.agent</c>（WinChannelService）的 op=01。</summary>
        public bool WinAgentRegisterSent;

        /// <summary>WinChannelService 被手机拒绝后的重试次数（上限 2，防止死循环重注册）。</summary>
        public int WinAgentRetryCount;

        /// <summary>
        /// 手机已 <c>op=02 status=0</c> 确认 WinChannelService 会话。
        /// 官方 抓包 #954（op=02）之后 **3 帧**才发 <c>init.capability.sync</c>（#957）——
        /// 这就是「init 必须等 agent 连上」的证据。
        /// </summary>
        public bool WinAgentReady;

        /// <summary>本轮连接是否已经发过 0x0008 服务注册（**每条连接**都要重发，不能挂在实例上）。</summary>
        public bool ServicesAnnounced;

        /// <summary>本轮连接是否已经发过 PC 实现清单（抓包 #10，301B，每连接一次）。</summary>
        public bool ImplementationDeclared;

        /// <summary>
        /// <c>op=02 statusCode==0</c>：手机已把 853 收进 `AFSessionDetails`。
        /// 只有它为 true 才允许往 853 发帧；否则手机按 `Session Details not present for 853` 静默丢弃。
        /// </summary>
        public bool DataBusReady;

        /// <summary>
        /// 本轮 DataBus 会话**第一次**进手机会话表的时刻（<see cref="DateTime.MinValue"/> = 还没建好）。
        ///
        /// <para>[!!!] 它是「重放 vs 用户点投屏」唯一可靠的时间锚点（2026-11-05 真机实证）：
        /// 手机端的 cast scene 会跨轮存活，PC 一出现它就把积压的 <c>req_odmf_key</c> 一次性 flush
        /// 下来 —— 18:50:39.302 手机确认 853 ⇒ 18:50:39.356 就来了 2705B 大帧（**54ms**），
        /// 后面 5 条按 +55~59B 递增地挤在 55ms 内。用户不可能在这个时间窗里操作手机。</para>
        /// </summary>
        public DateTime DataBusReadyUtc = DateTime.MinValue;

        /// <summary>
        /// 本会话已经「自己造」过几次投屏许可（见 <c>MaybeResendOdmfKeyAsync</c> 里的手势判据）。
        ///
        /// <para>[!!!] 2026-11-07 17:1x（用户报「没有投屏都自动投屏了」）：手势判据原来只要求
        /// 「大帧 + 与上一条上行间隔 ≥2s」，而这个形状在**手机重连/恢复上一场投屏**时必然出现
        /// —— 手机把积压的 <c>req_odmf_key</c> 冲下来，前一条上行可能是几十秒前的 913B 保活。
        /// 一旦据此置 <see cref="UserGestureUtc"/>，发送出口会给 12s 真 7236 许可 ⇒ 画面自己出来。</para>
        ///
        /// <para>现在一次连接里最多自授一次：重放在清理窗口内被挡掉之后，即使再冲一批也开不出镜。</para>
        /// </summary>
        public int SelfGrantedCount;

        /// <summary>
        /// 本次应答要发 <c>port = -1</c>（软拒绝），而不是真的 7236 端口。
        ///
        /// <para>手机端 <c>CastSceneManager.handleOdmfKeyReceived</c> 里有一条专门的分支：
        /// <c>if (signalServerPort == -1 || odmfAuthInfo == null) { warning(...); return false; }</c>，
        /// 调用点据此跳过整段 <c>startCast</c>。这是官方设计的「这次不接受」，比「一个字不回」
        /// 强 —— 后者会让手机停在「等 key」的循环里等一个永远不来的应答。</para>
        /// </summary>
        public bool RejectNextOdmfKey;

        /// <summary>
        /// <see cref="RejectNextOdmfKey"/> 被置位的时刻。标志如果迟迟没发送出去（被门② 挡掉、
        /// 或手机自己收手了），超过 10s 就作废 —— 否则下一次**真**请求会被它误拒一次。
        /// </summary>
        public DateTime RejectArmedUtc = DateTime.MinValue;

        /// <summary>本轮已发过几次 <c>port = -1</c> 软拒绝（上限 8 次，只用来看整批重放挡没挡住）。</summary>
        public int ReplayRejects;

        /// <summary>软拒绝之后「手机又来要 key」那条观测是否已经打过（只报一次，防刷屏）。</summary>
        public bool ReplayFollowUpLogged;

        /// <summary>
        /// 本轮已发过多少次 <c>port = -1</c> 软拒绝（闸门拒绝 + 重放拒绝都算）。
        ///
        /// <para>它只服务于<a>静默证明</a>判据：没拒绝过就说明手机没进过「等 key」状态，
        /// 也就没有需要证明的东西 —— 此时不启用放行，宁可让 PC 按钮兜底。</para>
        /// </summary>
        public int SoftRejectCount;

        /// <summary>上一次走到 <c>rsp_odmf_key</c> 出口的时刻（无论最终发的是 -1、7236 还是被门挡掉）。</summary>
        public DateTime LastRequestUtc = DateTime.MinValue;

        /// <summary>
        /// **上一条上行请求**（<c>req_odmf_key</c>）到达的时刻，与有没有走到发送出口无关。
        ///
        /// <para>它专门给「大帧 + 孤立」判据当锚点：如果拿 <see cref="LastRequestUtc"/> 当锚点，
        /// 前一条请求被基线门/门④ 挡掉时锚点不会更新，下一条大帧就会被当成「首次」而误放行。</para>
        /// </summary>
        public DateTime LastUplinkReqUtc = DateTime.MinValue;

        /// <summary>
        /// 「判定为手机端用户点了投屏」的时刻（<see cref="DateTime.MinValue"/> = 没有）。
        ///
        /// <para>[!!!] 这是**不需要解密**就能拿到用户意图的形状判据（2026-11-06）：
        /// 手机端 <c>MacSceneManager.sendPhoneStartMirrorDbs</c> 发的 <c>phone_start_mirror</c>
        /// 在 AF 密文里读不到，但它一定伴随一条**大帧** <c>req_odmf_key</c>（2305~2816B）；
        /// 而连接建立时的队列 flush 虽然也是大帧，却是**密集**的（11-05 22:54:38 实测
        /// 38.411/38.475/38.478/38.515/38.545，相邻 30~64ms）。用户点一次投屏只有一条，
        /// 距上一条请求必然 > 2s。所以「大帧 且 孤立」只可能是用户动作。</para>
        ///
        /// <para>手机等 key 的周期保活是 907~913B，压根不是大帧 ⇒ 不会污染这条判据，
        /// 因此它不会退化成「连接后自动投屏」。</para>
        /// </summary>
        public DateTime UserGestureUtc = DateTime.MinValue;

        /// <summary>
        /// 本会话收到过的**上行帧长度直方图**（长度 → 次数）。
        ///
        /// <para>[!!!] 2026-11-06 14:4x 真机定案（这一条推翻了「≥2000B 才是用户点击」）：
        /// 稳态下手机每 10s 只发固定几种长度 —— 本机实测 <c>436 / 620 / 911 / 564</c>，
        /// 另有每 ~2 分钟一对的 <c>378 / 460</c>；它们全部是「回我们 10s 重推基线」的回声与保活，
        /// 手机侧 logcat 同一时刻只有 <c>publish phone_supportodmf_screenresolution</c> +
        /// <c>continue_conflict_cast</c> 两条，且 <c>MirrorEngineManager.stopMirror false/false/false</c>
        /// 证明当时**根本没有在投屏**。</para>
        ///
        /// <para>而**用户在手机上的每一次操作**都会带来一个稳态集合之外的**新长度**：
        /// 实测 14:42:36~14:43:14 期间（用户按面板「停止」）冒出 <c>457 / 558</c>，
        /// 在此之前 12 分钟里一次都没出现过。</para>
        ///
        /// <para>为什么必须换判据：手机点「开始投屏」发的 <c>phone_start_mirror</c>
        /// 明文只有一百来字节（<c>MacSceneManager.java:1470</c>：
        /// <c>{"get_phone_start_mirror":true,"phoneCastMode":"0"}</c>），
        /// 永远够不到 2000B —— 旧判据从根上等不到它。而「新长度 + 孤立」正好描述它的形状。</para>
        /// </summary>
        public readonly Dictionary<int, int> UplinkLengthSeen = new();

        /// <summary>上一条**任意**上行帧到达时刻，给「孤立」判据当锚点。</summary>
        public DateTime LastUplinkAnyUtc = DateTime.MinValue;

        /// <summary>最近一次被判为「用户动作帧」的时刻（观测用，不参与放行）。</summary>
        public DateTime LastUserEventUtc = DateTime.MinValue;

        /// <summary>
        /// 「手机已经停止等 key 循环」的证明时刻（<see cref="DateTime.MinValue"/> = 还没证明）。
        ///
        /// <para>[!!!] 这是「自动连接但不自动投屏」与「用户点投屏能投」能同时成立的**唯一结构性判据**
        /// （2026-11-06）：手机在拿不到应答时会进入每 10s 一条 913B 的等 key 循环（11-05 22:54
        /// 实测 GATE 日志间隔 10.01s / 10.00s）。我们一旦改发 <c>port=-1</c>，如果手机**接受了**
        /// 这个软拒绝，它就会停下来，此后 15s 内一条请求都不会有。</para>
        ///
        /// <para>反过来说：只要出现过 <c>≥ QuietProofMs</c> 的空档，就证明手机真的停了；
        /// 那一波连接期的队列 flush（密集、间隔 &lt; 100ms）早已结束，之后再来的请求
        /// **只可能**是用户在手机上点了投屏。手机若没停（仍每 10s 重试），间隔永远 &lt; 15s，
        /// 这条判据永远不满足 ⇒ 不会退化成「连接后自动投屏」。</para>
        /// </summary>
        public DateTime QuietProvenUtc = DateTime.MinValue;

        /// <summary>
        /// 「清场窗口」截止时刻：此刻之前**一个字都不回**（不发 -1、也不发 7236）。
        ///
        /// <para>[!!!] 2026-11-06 12:45 真机实证推翻了 <c>port=-1</c> 软拒绝：回 -1 之后手机
        /// 每 10s 一条 622B→609B 的请求**连续重试了 18 分钟从未停止**，用户点投屏也不产生任何新帧。
        /// 原因是 <c>CastSceneManager.handleReceiveData</c> 在判 <c>handleOdmfKeyReceived</c> **之前**
        /// 已经执行了 <c>getCastAction().activeBeforeCastActions()</c>，手机的投屏场景已被拉起；
        /// <c>port=-1</c> 只跳过了 <c>startCast()</c>，场景**不会销毁**
        /// （<c>CastSceneImpl.handleCastDisconnectEvent:612</c> 也只置标志 + 停音频，不 stopMirror）。
        /// ⇒ 手机卡在「投屏中/连接中」的中间态，用户再点投屏，UI 认为已在投屏，不再发新请求。</para>
        ///
        /// <para>所以正确做法是**完全不应答**：让手机走完 <c>CastWrapper:330</c> 的
        /// <c>screen_cast_connection_failed</c> 超时，场景随之结束、publisher 队列随之清空。
        /// 窗口结束后手机不再有「等 key」重试，此后出现的请求才真的是用户点的
        /// （连接期的队列 flush 早已在窗口内被收完，且不含新一轮指令）。</para>
        /// </summary>
        public DateTime QuietUntilUtc = DateTime.MinValue;

        /// <summary>每发一次 op=01 自增；op=02 到达时把 <see cref="AgentReplyGeneration"/> 对齐到当前代。</summary>
        public int AgentRegisterGeneration;

        /// <summary>最近一次 op=02 对应的注册代（-1 = 还没收到过）。</summary>
        public int AgentReplyGeneration = -1;

        /// <summary>最近一次 op=02 的 statusCode（0xFF = 未收到）：0 接受 / 1 拒绝 / 5 重复 / 10011 无公共 channel。</summary>
        public byte AgentReplyStatus = 0xFF;

        /// <summary>最近一次 op=02 带回来的 sessionId。</summary>
        public int AgentReplySession;

        /// <summary>DataBus 发布会话是否正在进行（防止 Confirm / 重试两条路径并发推帧）。</summary>
        public bool DataBusPublishing;

        /// <summary>
        /// DBS 帧序号（61B DBR 头里的 8 字节）。**必须放在会话上而不是发布方法的局部变量**：
        /// 心跳、重推、以及读循环里补发的 <c>rsp_odmf_key</c> 都会用同一个计数器，
        /// 各自从 0x6ADED660 起算会造成重复序号。
        /// </summary>
        public ulong DataBusSequence = 0x6ADED660;

        /// <summary>已补发 <c>rsp_odmf_key</c> 的次数（限次，防止被手机上行帧顶成死循环）。</summary>
        public int OdmfKeySends;

        /// <summary>
        /// <see cref="OdmfKeySends"/> 统计的是「哪一轮」的次数。853 DataBus 会话**跨投屏轮次存活**，
        /// 所以换轮（<c>OdmfServer.PairedSessionEpoch</c> 变了）时必须清零，否则第 4 次投屏
        /// 会静默拿不到 <c>rsp_odmf_key</c> —— 就是「第二次投屏点不动」的同一类死法。
        /// </summary>
        public int OdmfKeyEpoch;

        /// <summary>上一次补发 <c>rsp_odmf_key</c> 的时刻（做最小间隔，避免刷屏）。</summary>
        public DateTime LastOdmfKeySentUtc = DateTime.MinValue;

        /// <summary>
        /// 最近一次收到**真·投屏请求**（大帧 <c>req_odmf_key</c>，≥2000B）的时刻。
        ///
        /// 用途：门④ 的尺寸压制要区分两种 913B 小帧 ——
        ///   ① 关窗后手机掉线重连的保活重试（前面**没有**大帧）⇒ 压制，防自动重开；
        ///   ② 真请求被「DataBus 基线门」挡掉后的降级重试（前面**有**大帧）⇒ 必须放行，
        ///     否则用户关窗后再点投屏会永远拿不到 rsp（2026-11-01 15:55 真机实测：
        ///     2305B 大帧被基线门吃掉 → 913B 重试被门④压制 → 第二次投屏失败）。
        /// </summary>
        public DateTime LastRealRequestUtc = DateTime.MinValue;

        /// <summary>
        /// 本轮被门④ 压掉的**小帧**保活次数（只用于日志限流，不参与判定）。
        /// 手机在场景活着时会一直按 ~10s 重试，不把日志刷成每 10s 两条。
        /// </summary>
        public int SuppressedSmallFrames;

        /// <summary>本轮因「已有存活 7236」而被跳过的 req 次数（只用于日志限流）。</summary>
        public int SkippedLiveSession;

        /// <summary>agent 注册失败后的重试次数（退避重试，直到成功或连接断）。</summary>
        public int DataBusRetries;

        /// <summary>心跳任务是否已启动（重试成功后不重复起）。</summary>
        public bool HeartbeatStarted;

        /// <summary>
        /// 写锁：DataBus 发布在后台任务上跑（不能阻塞读循环，否则收不到 op=02 会自锁死），
        /// 同时读循环还要回 op=05/op=06 —— 两条线程写同一个 NetworkStream 必须串行。
        /// </summary>
        public readonly SemaphoreSlim WriteLock = new(1, 1);
    }

    /// <summary>
    /// Capex 完成后向手机推 DataBus（官方叫 OAFP / OAF session）：
    /// <list type="bullet">
    ///   <item>AF 会话号固定 <c>853</c>（抓包 AF 头 <c>0d 54</c>）；</item>
    ///   <item>先发拓扑 hello（msgType 3）与 topic 同步（0x2A），再发 <c>Oplus_MacConnect</c> 的 key/value（0x52）；</item>
    ///   <item>手机端 <c>MacDbsReceiver</c> 把 <c>MacClientVersion</c>/<c>pcAbility</c> 写进设备属性表，
    ///         「投屏」入口才会点亮。</item>
    ///   <item><c>MacClientVersion</c> 与 <c>pcAbility</c> 必须是两条独立消息（官方分两帧发）；
    ///         <c>pcAbility</c> 的 value 是**嵌套对象**，13 个字段缺一即抛 JSONException。</item>
    ///   <item>之后再按官方顺序三次 <c>topic_sync</c> 追加 <c>Oplus_Cast</c>，并发
    ///         <c>cast_ability_sync/pc_devicetype_supportodmf</c>（<c>pc_support_odmf=true</c>）。</item>
    /// </list>
    /// </summary>
    private async Task SendDataBusAsync(NetworkStream stream, AfSession af, string peer, CancellationToken ct)
    {
        if ((af.PeerDeviceId ?? _peerDeviceId) is not { Length: 12 } peerHex)
        {
            _log.Warn("ONet", $"DataBus：还不知道对端 PDID（{peer}），跳过本次发布");
            return;
        }

        if (af.DataBusPublishing)
        {
            _log.Debug("ONet", $"DataBus 已在发布中（{peer}），跳过本次重复调用");
            return;
        }

        af.DataBusPublishing = true;

        byte[] local;
        byte[] remote;
        try
        {
            local = DataBusProtocol.ParseDeviceId(LocalDeviceId);
            remote = DataBusProtocol.ParseDeviceId(peerHex);
        }
        catch (Exception ex)
        {
            _log.Warn("ONet", $"DataBus：PDID 解析失败（本机 {LocalDeviceId} / 对端 {peerHex}）：{ex.Message}");
            return;
        }

        // 序号记在会话上（心跳/重推/读循环补发 rsp_odmf_key 共用一个计数器）。
        async Task SendAsync(byte messageType, string json)
        {
            var body = DataBusProtocol.BuildAfBody(local, remote, af.DataBusSequence++, messageType, json);
            var frame = BuildAfFrame(DataBusProtocol.AfSessionId, body);
            await SendAfAsync(af, stream, frame, ct).ConfigureAwait(false);
        }

        try
        {
            // —— 官方 PC 建链后的 prelude（抓包 #2~#5）——
            // [*] 关键是最后一帧：sid=1 的 agent 注册把 `app:unite.oplus.onet` 绑到 session 0x355(853)；
            //   少了它，手机不会把 853 的帧派发给 DbsSdk，DataBus 消息会被静默丢弃。
            await SendAfAsync(af, stream, Convert.FromHexString(PreludeControlFrame), ct).ConfigureAwait(false);
            await SendAfAsync(af, stream, Convert.FromHexString(PreludeTopicQueryFrame), ct).ConfigureAwait(false);

            // 端口表：手机已经发过 sid=4 查询时，HandlePortTableQueryAsync 已经回过了，这里不要重发。
            if (af.PortTableReplies == 0)
            {
                await SendAfAsync(af, stream, Convert.FromHexString(PreludePortTableFrame), ct).ConfigureAwait(false);
            }

            await SendAfAsync(af, stream, Convert.FromHexString(PreludeServiceFrame), ct).ConfigureAwait(false);

            // #5: agent 注册 —— acceptor 必须是**手机在它自己的 Capex RSP 里分配**的 provider agent（Q3），
            //     并且必须等 `op=02 statusCode==0` 才能发 853 的帧（Q5：先建会话、后发数据）。
            if (!await RegisterAgentAsync(stream, af, peer, ct).ConfigureAwait(false))
            {
                _log.Warn("ONet", $"DataBus：{peer} 的 853 会话没建立，本轮**一帧都不发**"
                                  + "（发了也会被手机按 `Session Details not present for 853` 静默丢弃）");

                // 手机可能在稍后才把 provider agent 分配出来（或重发 RSP 带来新 id）：**一直重试**，
                // 每次重试会重新取 acceptor 并重新等 op=02。
                //
                // [!] 原来是「最多 4 次、每次 3s」——12-07 实证不够：13:14:50 与 13:14:53 两次都被
                //   手机以 statusCode=0x03 拒掉，之后不再尝试，这条连接从建立起**一个字节都没发过**，
                //   手机那侧连发 256 帧后窗口填满、彻底静默（剪贴板/新通知一起断，只能重启）。
                //   手机刚重连时服务表常常晚几秒才挂好，所以改成退避重试直到成功或连接断。
                af.DataBusRetries++;

                // 退避：前 3 次 3s（手机刚重连，服务表常在几秒内就绪），之后 10s、再之后 30s 封顶。
                var retryDelay = af.DataBusRetries switch
                {
                    <= 3 => TimeSpan.FromSeconds(3),
                    4 => TimeSpan.FromSeconds(10),
                    _ => TimeSpan.FromSeconds(30),
                };

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(retryDelay, ct).ConfigureAwait(false);
                        if (!af.DataBusReady && !ct.IsCancellationRequested)
                        {
                            // 前 3 次用 Warn：Info 会被「保存哪些类型」筛掉（12-07 就是这样看不到重试）。
                            if (af.DataBusRetries <= 3)
                            {
                                _log.Warn("ONet", $"DataBus：第 {af.DataBusRetries} 次重试 agent 注册（{peer}，"
                                                  + $"{retryDelay.TotalSeconds:F0}s 后）");
                            }
                            else
                            {
                                _log.Debug("ONet", $"DataBus：第 {af.DataBusRetries} 次重试 agent 注册（{peer}）");
                            }

                            await SendDataBusAsync(stream, af, peer, ct).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                        // 连接已断或已取消：放弃重试
                    }
                }, CancellationToken.None);

                return;
            }

            await SendAsync(DataBusProtocol.MsgTypeTopologyHello,
                DataBusProtocol.BuildTopologyHelloJson(LocalDeviceId.ToUpperInvariant(), CurrentName)).ConfigureAwait(false);
            await SendAsync(DataBusProtocol.MsgTypeTopicSync, DataBusProtocol.BuildTopicSyncJson()).ConfigureAwait(false);
            await Task.Delay(80, ct).ConfigureAwait(false);

            // MacClientVersion 与 pcAbility 是**两条独立消息**（官方 :35317 / :35340 分两帧发），
            // 不能合并：手机 MacDbsReceiver 按 key 逐条派发，合并后 pcAbility 不会被解析。
            var messages = new (string Topic, string Payload)[]
            {
                // [!!!] 2026-11-20 —— 官方 PC 的一条「通知通道就绪」握手（抓包原文，
                //   topic = ...SyncNotification_Subscriber，载荷 {"key":"HeySynergy_Notification_Add","value":""}）。
                //   真机实证：只把 pcAbility 的 Notice_CrossDevice 报成 "1" 时，手机只会推 Delete
                //   （21:26:52 id=0|com.android.shell|2020|miscellaneous|2000），Add 一条都不来。
                //   官方那条空值 Add 就是「PC 侧已就绪、可以开始推」的信号，必须补上。
                // [!!!] 2026-11-20 22:0x —— 官方 PC 注册的是**三条**（Add / Delete / Error），
                //   倒推自官方 Windows 端脚本 的 registerNotificationAdd/Delete/Error。
                //   我们原来只发 Add 一条；真机表现为「手机每 10s 重推整份旧快照、新消息不再来」。
                (DataBusProtocol.SyncNotificationSubscriberTopic, DataBusProtocol.BuildNotificationReadyPayload()),
                // Delete / Error 两条注册：官方同样在 init 时发出，缺了它们手机侧可能一直停在
                // 「快照重推」模式（每 10s 把当前所有通知重发一遍，新消息反而挤不进来）。
                (DataBusProtocol.SyncNotificationSubscriberTopic,
                    "{\"key\":\"HeySynergy_Notification_Delete\",\"value\":\"\"}"),
                (DataBusProtocol.SyncNotificationSubscriberTopic,
                    "{\"key\":\"HeySynergy_Notification_Error\",\"value\":\"\"}"),
                (DataBusProtocol.MacConnectTopic, DataBusProtocol.BuildMacClientVersionPayload()),
                (DataBusProtocol.MacConnectTopic, DataBusProtocol.BuildCastUnlockModePayload()),
                (DataBusProtocol.MacConnectTopic, DataBusProtocol.BuildCastUnlockVersionPayload()),
                (DataBusProtocol.MacConnectTopic, DataBusProtocol.BuildPcAbilityPayload()),
                (DataBusProtocol.MacConnectTopic, DataBusProtocol.BuildClipboardStatePayload(ClipboardSyncEnabled ? 1 : 0)),
                // 官方在「剪贴板按钮/开关」变化时还会发一次 active；手机侧两条 key 都走 insertPcClipboardInfo，
                // 但 active 的派发点更靠后（原生），多发一条能覆盖「first_time 被丢掉」的情况。
                (DataBusProtocol.MacConnectTopic, DataBusProtocol.BuildClipboardStatePayload(
                    ClipboardSyncEnabled ? 1 : 0, DataBusProtocol.ClipboardStateActiveKey)),
                // ICDF 剪贴板握手第一条：手机必须看到 "IcdfStatus":"Init" 才会 create 剪贴板场景，
                // 之后回 "Ready"，再由 publishClipboardData 把手机剪贴板推出来（手机→PC 的唯一出口）。
                (DataBusProtocol.MacConnectTopic, DataBusProtocol.BuildIcdfStatusInitPayload()),
                // 剪贴板三件套属性（手机侧只读不写，见 DataBusProtocol.BuildDevicePropertyPayload 的注释）：
                // 手机 ClipboardDataUtil 判定「这台 PC 支持剪贴板」靠的就是属性 id 121 == "1000"。
                // 缺这三条 ⇒ 设备不进剪贴板设备列表 ⇒ 永不 create 剪贴板场景 ⇒ Capex Query 里没有剪贴板 profile
                // （22:50 日志实证：手机只问 system:streamtransfer / system:filetransfer / app:oshare.win.agent）。
                (DataBusProtocol.MacConnectTopic, DataBusProtocol.BuildDevicePropertyPayload(
                    DataBusProtocol.ClipVersionProperty, DataBusProtocol.ClipboardVersion)),
                (DataBusProtocol.MacConnectTopic, DataBusProtocol.BuildDevicePropertyPayload(
                    DataBusProtocol.ClipSourceProperty, DataBusProtocol.ClipboardSource)),
                (DataBusProtocol.MacConnectTopic, DataBusProtocol.BuildDevicePropertyPayload(
                    DataBusProtocol.ClipStateProperty, ClipboardSyncEnabled ? "1" : "0")),
                (DataBusProtocol.MacConnectTopic, DataBusProtocol.BuildBatteryPayload()),
            };

            foreach (var (topic, payload) in messages)
            {
                await SendAsync(DataBusProtocol.MsgTypeTopicData,
                    DataBusProtocol.BuildTopicDataJson(topic, payload)).ConfigureAwait(false);

                // [DBS-TX] 基线消息必须留痕：pcAbility 的值类型（字符串 vs 数字）曾经整包被手机丢弃，
                //   日志里看不到发出去的内容就没法判断「到底是没发、还是发了被丢」。
                _log.Info("DBS", $"[DBS-TX] {topic}：{LogSensitive.Text(Truncate(payload, 320))}");
                await Task.Delay(30, ct).ConfigureAwait(false);
            }

            // 剪贴板状态补发：手机的 DBS 接收器/数据库落盘有延迟，first_time 只发一次容易「赶在设备入库前」被丢。
            // 3s / 12s 各补一轮（first_time + active），不影响后续时序。
            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (var delayMs in new[] { 3000, 12000 })
                    {
                        await Task.Delay(delayMs, ct).ConfigureAwait(false);
                        if (ct.IsCancellationRequested)
                        {
                            return;
                        }

                        var state = ClipboardSyncEnabled ? 1 : 0;
                        foreach (var key in new[]
                                 {
                                     DataBusProtocol.ClipboardStateFirstTimeKey,
                                     DataBusProtocol.ClipboardStateActiveKey,
                                 })
                        {
                            var payload = DataBusProtocol.BuildClipboardStatePayload(state, key);
                            await SendAsync(DataBusProtocol.MsgTypeTopicData,
                                DataBusProtocol.BuildTopicDataJson(DataBusProtocol.MacConnectTopic, payload))
                                .ConfigureAwait(false);
                            _log.Info("DBS", $"[DBS-TX] 补发 {key}");
                            await Task.Delay(60, ct).ConfigureAwait(false);
                        }
                    }
                }
                catch
                {
                    // 连接已断：忽略
                }
            }, CancellationToken.None);

            // —— Oplus_Cast：官方主题在 MacConnect 之后再声明，然后立刻发 cast_ability_sync ——
            // 抓包顺序：#21 pub 加 Cast -> #22 sub 也加 Cast -> #23~#26 cast_ability_sync。
            await SendAsync(DataBusProtocol.MsgTypeTopicSync,
                DataBusProtocol.BuildTopicSyncJson(pubCast: true)).ConfigureAwait(false);
            await Task.Delay(40, ct).ConfigureAwait(false);
            await SendAsync(DataBusProtocol.MsgTypeTopicSync,
                DataBusProtocol.BuildTopicSyncJson(pubCast: true, subCast: true)).ConfigureAwait(false);
            await Task.Delay(40, ct).ConfigureAwait(false);

            var castMessages = new string[]
            {
                // 「PC 支持 ODMF 投屏」——手机据此把投屏入口标为可用（抓包 #23）。
                // [投屏已停用 2026-11-19] pc_support_odmf 直接报 false：手机收到后
                //   CastDeviceUtils.mIsPcSupportOdmf 保持 false，投屏入口在手机上就显示为不可用，
                //   这是「与手机通信时说明不支持投屏」最直接的一条（不用等它点了再失败）。
                DataBusProtocol.BuildCastAbilitySyncPayload(
                    "pc_devicetype_supportodmf",
                    DataBusProtocol.BuildCastDeviceTypeSupportBody(CastCapability.Supported)),
                DataBusProtocol.BuildCastAbilitySyncPayload("send_image_quality", "0"),
                DataBusProtocol.BuildCastAbilitySyncPayload("send_is_front_scene", "0"),
            };

            foreach (var payload in castMessages)
            {
                await SendAsync(DataBusProtocol.MsgTypeTopicData,
                    DataBusProtocol.BuildTopicDataJson(DataBusProtocol.CastTopic, payload)).ConfigureAwait(false);
                await Task.Delay(30, ct).ConfigureAwait(false);
            }

            // 发 rsp 之前再补一条能力通告：手机对「主题订阅还没生效时到达的 DBS」会静默丢弃，
            // 而 rsp 一到就 startCast（supportOdmf 在这一刻定型）。重复通告只会让手机多回一次
            // cast_ability_sync，没有副作用；漏掉这一条则整场按 supportOdmf=false 跑。
            await SendAsync(DataBusProtocol.MsgTypeTopicData,
                DataBusProtocol.BuildTopicDataJson(DataBusProtocol.CastTopic, castMessages[0])).ConfigureAwait(false);
            await Task.Delay(30, ct).ConfigureAwait(false);

            // [*] 基线到此为止。此后才允许发 rsp_odmf_key —— 手机拿到 rsp 就会立刻 startCast，
            //   而 supportOdmf 的值是在那一刻从 CastDeviceUtils 拷进引擎参数的（见 DataBusPublished 注释）。
            af.DataBusPublished = true;

            _log.Info("ONet", $"已通过 DataBus 推送 {messages.Length} 条消息（{peer}）："
                              + $"MacClientVersion={DataBusProtocol.ClientVersion}, "
                              + $"CastAbility={DataBusProtocol.CastAbilityValue}");
            _log.Info("ONet", $"已通过 {DataBusProtocol.CastTopic} 通告 ODMF 投屏能力："
                              + $"cast_ability_sync ×{castMessages.Length}"
                              + $"（pc_support_odmf={(CastCapability.Supported ? "true" : "false")}）");

            // [!!!] 2026-11-20 21:xx 实证：**不能**在基线落地后主动发 rsp_odmf_key。
            //
            //   19:56:51.459 我们主动发 rsp → 19:56:51.577 手机就解出并发出
            //   `screen_record_authorize`（投屏场景内部的第一步）→ 19:56:51.662 拨 7236 开镜。
            //   全程手机没有任何「用户点了投屏」的动作，PC 窗口 2 秒后自己弹出来。
            //
            //   为什么官方抓包里主动发却没事：那份抓包里手机**当时没有活的投屏场景**，
            //   钥匙只是被存进 CastDeviceUtils 的缓存。而我们的真机上，手机场景长期挂在
            //   「投屏中 / 等 key」（每 10s 一条 913B，见 docs 里 876 条的实证），
            //   这时候把 key 塞给它 = 直接把那一场开起来。
            //
            //   ⇒ 钥匙只对「刚刚有用户动作」的场景发：见 AppServices 里
            //     `<c>PhoneStartMirrorSeen</c>`（解密出来的 phone_start_mirror）→ RequestManualCast。
            //     这段注释保留在这里，防止以后又「照抄官方抓包」把它加回来。

            // [!!!] 基线一落地就把手机打回空闲（2026-11-06 13:4x 实证；**取代**旧的「缓存修复帧」）。
            //
            //   为什么必须在这里、而不是等清场窗口结束：
            //   手机重连 DataBus 后会在几百毫秒内把上一场投屏的请求原样重放（13:48:50 实测
            //   2226/2281/2331B 三条），我们按「连接不投屏」拒答 —— 但手机不会因此退出，
            //   而是每 10s 一条 913B 重试等 key，一挂就是几十分钟（13:4x–13:48 期间
            //   `[GATE] 未应答` 累到 13 次）。这个中间态下用户点投屏，手机 UI 认为
            //   「已在投屏」⇒ **一个字节都不发**（13:49:13 实证），于是「点了没反应」。
            //
            //   唯一能真正销毁场景的 PC 侧命令是 process_cast_conflict →
            //   handleProcessConflict → stopAllMirror() → ICastApi.stopMirror()
            //   （SDK 层，**不经过** `stopMirror(int)` 那个 `if(!hasCast()) return` 端口门）。
            //   所以它既能救回 port=-1 的历史残留，也不会像「缓存修复帧」那样把
            //   mSignalServerPort 写成 7236 让 hasCast() 变真。
            //
            //   守住两条：正在投屏（7236 上有连接 / 有已配对会话）时绝不发 —— 会掐掉用户那场。
            // [!!!] 2026-11-20 20:07 **实证：基线落地时绝不能发 process_cast_conflict**。
            //
            //   20:07:46.934 手机一连上就发来 2305/2364/2423/2478/2534B 五条大帧（它要投屏），
            //   20:07:47.512 我们「基线落地即清场」发了 process_cast_conflict
            //   → 手机 handleProcessConflict → stopAllMirror() ⇒ **投屏场景当场销毁、界面退回桌面**，
            //   20:07:47.762 又收到我们的 rsp 去拨 7236，20:07:47.855 那条连接立刻被手机侧掐断
            //   （IOException），整轮就散了 —— 用户看到的就是「连接后回到桌面 / 投了又断」。
            //
            //   process_cast_conflict 的语义不是「清理残留」，是「投屏冲突，**全部停掉**」；
            //   手机分不清你要清的是哪一场，它只会把当前那一场连同界面一起收掉。
            //   所以这里一律不发，残留场景的清理改由「用户点了投屏」那条链路自行覆盖。

            // [!!!] 基线落地后的**补发**：真·投屏请求（大帧）在基线未发完时被「DataBus 基线门」挡掉了，
            //   手机降级为 913B 重试会撞门④的尺寸压制（用户停止后一律压制），
            //   结果就是「关窗后再点投屏永远失败」（2026-11-01 15:55 实测）。
            //   所以基线一落地就要检查：LastRealRequestUtc 在 30s 内 = 刚才有人来要过、还没答 ——
            //   立即补发 rsp，不等降级重试。这里仍走 MaybeResendOdmfKeyAsync 的后半段
            //   （限次 3 / 间隔 3s / HasLivePairedSession），只是传大帧长度绕过门④。
            if (af.LastRealRequestUtc != default
                && DateTime.UtcNow - af.LastRealRequestUtc < TimeSpan.FromSeconds(30)
                && af.LastOdmfKeySentUtc < af.LastRealRequestUtc)
            {
                _log.Info("ONet", $"基线已落地，{peer} 在基线期间来过真·投屏请求（大帧）—— 立即补发 rsp_odmf_key");
                // 这是「我们欠的那一次应答」的补发，不是新请求：按大帧长度走，
                // 避免被门④ 的「用户停止后压制小帧」误伤。
                await MaybeResendOdmfKeyAsync(stream, af, peer, OdmfKeyResponseMinBytes, ct)
                    .ConfigureAwait(false);
            }

            // —— rsp_odmf_key：**只在手机真的来要的时候回**。
            //   ① 原来这里会「无条件主动发一次」，说是「手机没点投屏时收到只是存下地址」——
            //     2026-11-01 08:52:04 实测证伪：推完 0.19s 手机就连上 7236 开始投屏，
            //     用户根本没点。也就是说「每条 DataBus 会话一起来就自动投屏」。已删除。
            //   ② 改成在读循环里按**帧长**识别真正的 req_odmf_key 再回（见 LooksLikeOdmfKeyRequest）。
            //     手机没收到应答会自己每 10s 重试一轮（§8.8.2），所以不需要主动发来兜底。
            //   [!!] 绝不能对心跳也回：rsp 每推一次手机就把整场投屏**重开一遍**
            //    （`CastSceneManager handleOdmfKeyReceived` -> 释放上一场采集源 -> 新开两条 7236），
            //    旧连接随即收到 `REMOTE_DISCONNECT / Source Release`（2026-10-31 12:31 实证）。

            // 顺手摘掉「配对超过 20s 且一条媒体面都没连上」的陈旧连接：它们留在表里会让
            // HasLivePairedSession 恒真，下次用户点投屏会被挡死（真机 22:4x「第二次点不动」）。
            // 正在投屏的那一轮必定有 Peer connected，不会被误摘（见 PruneStalePairedSessions）。
            if (Odmf.HasLivePairedSession)
            {
                var pruned = Odmf.PruneStalePairedSessions(TimeSpan.FromSeconds(20));
                if (pruned > 0)
                {
                    _log.Warn("ONet", $"清掉 {pruned} 条陈旧 7236 连接（{peer}）"
                                      + "—— 它们本来会把下一次投屏挡死");
                }
            }

            // [*] 静默 800ms 再补一轮能力通告：手机侧链路是
            //   Onet(DataBus) -> 广播 -> CastDbsReceiver.onReceive ->
            //   CastSceneManager.handleSyncData -> updatePcOdmfSupport，
            //   而 `sink_support_odmf` 是在**它自己 startCast 那一刻**快照的，
            //   所以这条通告必须比手机可能发起的任何一轮都早落地（见 AfSession.DataBusPublished）。
            await Task.Delay(800, ct).ConfigureAwait(false);

            // 手机端可能还没把 sid=1 的 agent 注册处理完，1.5s 后再补一轮。
            await Task.Delay(1500, ct).ConfigureAwait(false);
            foreach (var (topic, payload) in messages)
            {
                await SendAsync(DataBusProtocol.MsgTypeTopicData,
                    DataBusProtocol.BuildTopicDataJson(topic, payload)).ConfigureAwait(false);
            }

            // 之后每 5s 一条 data_sync 心跳（mt=81），每 10s 重推 topic_sync + 全部 key/value。
            // 手机对 DataBus 会话有 ~20s 存活判定，没心跳会直接断链（实测两轮都 ~23s 断）。
            if (af.HeartbeatStarted)
            {
                return;                       // 重试成功后不重复起心跳
            }

            af.HeartbeatStarted = true;
            _ = Task.Run(async () =>
            {
                var tick = 0;
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                        tick++;
                        await SendAsync(DataBusProtocol.MsgTypeDataSync, DataBusProtocol.BuildHeartbeatJson()).ConfigureAwait(false);

                        if (tick % 2 == 0)
                        {
                            await SendAsync(DataBusProtocol.MsgTypeTopicSync,
                                DataBusProtocol.BuildTopicSyncJson(pubCast: true, subCast: true)).ConfigureAwait(false);
                            foreach (var (topic, payload) in messages)
                            {
                                await SendAsync(DataBusProtocol.MsgTypeTopicData,
                                    DataBusProtocol.BuildTopicDataJson(topic, payload)).ConfigureAwait(false);
                            }
                            foreach (var payload in castMessages)
                            {
                                await SendAsync(DataBusProtocol.MsgTypeTopicData,
                                    DataBusProtocol.BuildTopicDataJson(DataBusProtocol.CastTopic, payload)).ConfigureAwait(false);
                            }
                        }
                    }
                    catch
                    {
                        return;
                    }
                }
            }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.Exception("ONet", ex, "DataBus 发布失败");
        }
        finally
        {
            af.DataBusPublishing = false;
        }
    }

    /// <summary>
    /// 发一条 <c>rsp_odmf_key</c>（`Oplus_Cast` 主题，AF session 853）。
    ///
    /// 这一步是「投屏点不动」的唯一断点：全仓库原先 0 处实现，手机因此拿不到
    /// <c>server_ip / port=7236 / odmf_auth_info</c>，**压根不会去连 7236**
    /// （实证：7236 裸监听 12 分钟零连接，而官方抓包里 rsp 到 SYN 只隔 340ms）。
    ///
    /// 发送门槛只有 <see cref="AfSession.DataBusReady"/>：手机没把 853 收进会话表时，
    /// 任何 853 帧都会被按 `Session Details not present for 853` 静默丢弃。
    /// </summary>
    /// <returns>是否真的发出去了。</returns>
    /// <summary>
    /// PC 侧用户点「开始投屏」。只置标志，不直接写 socket —— 补发统一走读循环，
    /// 避免与读循环里的下行发送并发写 <see cref="NetworkStream"/>。
    /// 手机在等 key 循环里每 ~10s 一条 913B，所以最长 10s 内会补发出去。
    /// </summary>
    public void RequestManualCast()
    {
        Interlocked.Exchange(ref _manualCastPending, 1);
        _log.Info("ONet", "[CAST] 已收到「开始投屏」（PC 按钮 / 手机 phone_start_mirror）");

        // [!!!] 2026-11-20 21:1x —— **立刻发**，不再等「下一条上行帧」。
        //
        //   真机实证（用户：「手机发起要 7s 才能投屏」）：
        //     21:08:32.018  [Gate] phone_start_mirror —— 用户点了投屏
        //     21:08:32.018  [CAST] 已收到 PC 侧「开始投屏」—— 下一条上行帧立即补发
        //     21:08:35.303  才真正补发（等到了手机 10s 一次的 913B 保活）
        //     21:08:37.222  窗口打开 —— 用户感知 5~7 秒
        //   而手机点完投屏后就进入「等 key」的静默态，它的保活是 10s 一个周期，
        //   所以这段等待完全是我们自己制造的。
        //
        //   写口本身是串行的（AfSession.WriteLock），从后台任务发也安全。
        // [安全] 只读已认证的活跃 AF 会话；快照必须在锁里取，避免与认证/断开并发读写。
        NetworkStream? stream;
        AfSession? af;
        string? target;
        lock (_liveLock)
        {
            stream = _liveStream;
            af = _liveAf;
            target = _livePeer;
        }

        if (stream is null || af is null || target is null || !af.Confirmed || !IsSinkAlive(stream))
        {
            _log.Warn("ONet", "[CAST] 没有已认证的活跃 AF 会话，等下次上行帧再补发");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (await SendOdmfKeyAsync(stream, af, target, CancellationToken.None).ConfigureAwait(false))
                {
                    Interlocked.Exchange(ref _manualCastPending, 0);
                }
            }
            catch (Exception ex)
            {
                _log.Warn("ONet", $"[CAST] 立即补发 rsp_odmf_key 失败：{ex.Message}（留给下次上行帧重试）");
            }
        });
    }

    /// <summary>最近一条已认证活跃 AF 会话的写口（供 <see cref="RequestManualCast"/> 立刻发帧用）。</summary>
    private readonly object _liveLock = new();
    private NetworkStream? _liveStream;
    private AfSession? _liveAf;
    private string? _livePeer;

    /// <summary>只允许 AF 认证完成的连接登记为活跃写口；未认证连接不能抢走 RequestManualCast 的写目标。</summary>
    private void RememberLiveAf(NetworkStream stream, string peer, AfSession af)
    {
        if (!af.Confirmed)
        {
            return;
        }

        lock (_liveLock)
        {
            _liveStream = stream;
            _livePeer = peer;
            _liveAf = af;
        }
    }

    /// <summary>连接断开时只清自己登记的那一份，避免误清后来者。</summary>
    private void ClearLiveAf(AfSession af)
    {
        lock (_liveLock)
        {
            if (ReferenceEquals(_liveAf, af))
            {
                _liveStream = null;
                _livePeer = null;
                _liveAf = null;
            }
        }
    }

    /// <summary>
    /// 当前是否已有一条**已认证且仍存活**的活跃会话，且它属于另一个对端 IP。
    /// 用于拒绝其它局域网主机在正常手机会话存续期间连入并重置/覆盖实例状态。
    /// 同一 IP 的重连（手机换连接）仍放行，不影响正常使用。
    /// </summary>
    private bool HasConfirmedLiveFromOtherPeer(string? peerIp)
    {
        if (string.IsNullOrEmpty(peerIp))
        {
            return false;
        }

        var incomingIp = PeerAddress.Normalize(peerIp);
        if (incomingIp.Length == 0)
        {
            return false;
        }

        // 主通道（10152）没有 AF _liveAf，但 SCP 认证通过后会登记到 _activeConnections + _peerIp；
        // 这里一起判，防止其它 IP 在 10152 已连接时连进来进入会话状态机。
        if (Volatile.Read(ref _activeConnections) > 0)
        {
            var trustedIp = _peerIp;
            if (trustedIp is { Length: > 0 } && !PeerAddress.Same(trustedIp, incomingIp))
            {
                return true;
            }
        }

        lock (_liveLock)
        {
            if (_liveStream is null || _liveAf is not { Confirmed: true })
            {
                return false;
            }

            if (!IsSinkAlive(_liveStream))
            {
                return false;
            }

            var liveIp = PeerAddress.Normalize(_livePeer);
            return liveIp.Length > 0 && !PeerAddress.Same(liveIp, incomingIp);
        }
    }

    private async Task<bool> SendOdmfKeyAsync(NetworkStream stream, AfSession af, string peer, CancellationToken ct)
    {
        // [安全] 未完成 AF 认证的连接绝不能拿到 rsp_odmf_key / odmf_auth_info。
        if (!af.Confirmed)
        {
            _log.Warn("ONet", $"[CAST] 拒绝向未认证连接发 rsp_odmf_key（{peer}）");
            return false;
        }

        // [!!!] 开镜闸门（2026-11-06 重写）：这是**唯一**发 rsp_odmf_key 的出口。
        //
        //   [!!!] 以前「没有许可就一个字都不发」，那是「连接/投屏」二值死锁的**直接成因**：
        //     手机 CastWrapper 等一个永远不来的应答 → 超时报「跨屏镜像失败」→ 转入每 10s
        //     一条 913B 的「等 key」循环且不再发大帧 ⇒ 用户此后在手机上怎么点都没反应
        //     （2026-11-05 21:36 起三轮真机实证，日志 [GATE] 本轮没有投屏许可 全吞）。
        //
        //   现在改成**发 port=-1 的软拒绝**：这是官方协议内建的语义
        //     （CastSceneManager.handleOdmfKeyReceived:1001 → return false → 跳过整段 startCast）。
        //   手机拿到「有应答的拒绝」：既不开镜，也不会超时报错、不会卡进等 key 死循环。
        //   许可一到（phone_start_mirror 明文或解密命中）立刻改发真 7236 ⇒ 能投屏。
        //
        //   ⇒ 「发不发 rsp」这个二值开关被换成了「发哪个 port」，
        //     连接不投屏 与 用户点投屏能投 不再互相排斥。
        //   OHELPER_CAST_GATE=0 时 AppServices 不注入 CastPermitted，这里恒不进闸门（旧行为）。

        // [!!!] 静默证明（2026-11-06）：把「手机有没有接受软拒绝」变成可观测、可判定的事实。
        //   时序只有在**这条出口**上才完整 —— 通往这里的两条并发路径（读循环补发、
        //   DataBus 800ms 延迟主动发）都汇到此处，别处统计会漏。
        var requestNow = DateTime.UtcNow;
        var previousRequest = af.LastRequestUtc;
        af.LastRequestUtc = requestNow;

        // [!!!] 清场窗口（2026-11-06）：新连接后的 QuietWindowMs 内**一个字都不回**。
        //   目的不是"拒绝"，而是让手机把上一轮残留的投屏场景跑完超时、彻底结束。
        //   回 -1 会让手机停在 activeBeforeCastActions 之后的中间态（场景不销毁），
        //   用户再点投屏 UI 认为已在投屏 ⇒ 永远投不上去（12:45 真机实证：18 分钟不退）。
        if (QuietWindowMs > 0)
        {
            if (af.QuietUntilUtc == DateTime.MinValue)
            {
                af.QuietUntilUtc = requestNow.AddMilliseconds(QuietWindowMs);
                _log.Info("ONet", $"[GATE] 清场窗口开始（{peer}）：接下来 {(QuietWindowMs / 1000.0):F0}s 对 req_odmf_key"
                                  + " 一律不应答（不发 7236 也不发 -1）—— 让手机上残留的投屏场景跑完超时，"
                                  + "场景结束后队列清空，之后的请求才代表用户真的点了投屏");

                // [!!!] 2026-11-07：这里原来**没有 return** —— 设置完窗口就继续往下走，
                //   等于「窗口的第一条照常应答」。注释写的是「一律不应答」，实现却漏了。
                //   手机每次重连后的第一条积压请求正好落在这个位置上，是「连接后画面自己出来」
                //   的第二个入口（第一个是手势判据自己造许可，见 MaybeResendOdmfKeyAsync）。
                return false;
            }
            else if (requestNow < af.QuietUntilUtc)
            {
                var quietLeft = (af.QuietUntilUtc - requestNow).TotalSeconds;
                var quietTicks = requestNow.Ticks;
                var lastQuietTicks = Interlocked.Read(ref _lastGateLogTicks);
                if (quietTicks - lastQuietTicks > TimeSpan.TicksPerSecond * 5
                    && Interlocked.CompareExchange(ref _lastGateLogTicks, quietTicks, lastQuietTicks) == lastQuietTicks)
                {
                    _log.Info("ONet", $"[GATE] 清场窗口内（{peer}，还剩 {quietLeft:F0}s）—— 不应答，"
                                      + "等手机自己超时结束上一轮的投屏场景");
                }

                return false;
            }
        }

        // [!!!] 2026-11-20 官方时序定案（抓包 官方抓包）：
        //   `rsp_odmf_key` 只是「把 7236 的钥匙交给手机」，**不是开镜令**。
        //   官方 PC 在手机没有任何请求时就主动发；手机收到后只把 port/authInfo 存进全局缓存
        //   （updateSignalServerPort / updateOdmfAuthInfo），真正拨 7236 是在 336s 之后、
        //   用户在手机上点了投屏才发生。⇒ 给钥匙不需要任何「意图许可」，恒允许。
        //   「什么时候开窗」交给「手机真的拨进 7236 / 真的出帧」去决定（见 CastSessionService）。
        //   下面清场窗口 / 手势窗口 / 静默证明几段判据因此全部失效（保留代码只为可追溯），
        //   真正生效的门是：已挂着 7236 连接、5s 内刚发过、DataBus 未就绪、PDID 未知。
        var licensed = true;

        // [!!!] 用户手势窗口（2026-11-06）：上游 MaybeResendOdmfKeyAsync 判定「大帧 + 孤立」
        //   之后置 UserGestureUtc，这里放行真 7236。窗口 12s 只是为了覆盖「基线未就绪时
        //   这次被挡、稍后补发」的同一次动作；过期就作废，绝不让它变成长期许可
        //   （否则后续 913B 保活全部放行 = 又回到连接后自动投屏）。
        if (!licensed && af.UserGestureUtc != DateTime.MinValue)
        {
            if (DateTime.UtcNow - af.UserGestureUtc <= TimeSpan.FromSeconds(12))
            {
                licensed = true;
                _log.Info("ONet", $"[GATE] 用户手势窗口内（{peer}）—— 放行真 port=7236"
                                  + $"（手势判定于 {(DateTime.UtcNow - af.UserGestureUtc).TotalSeconds:F1}s 前）");
            }
            else
            {
                af.UserGestureUtc = DateTime.MinValue;
            }
        }

        // [!!!] 静默证明（2026-11-06 改为「一次性」）：清场窗口结束后，若距上一条请求
        //   静默 ≥ QuietProofMs，说明手机已经停止重试（上一轮投屏场景跑完超时结束了），
        //   这一条只可能是用户刚点的。**只对这一条请求生效**，不落成长期许可 ——
        //   否则投屏结束后手机恢复保活，会再次被放行，变成「关窗又自动投屏」。
        if (QuietProofMs > 0 && !licensed
            && af.QuietUntilUtc != DateTime.MinValue
            && requestNow >= af.QuietUntilUtc
            && previousRequest != DateTime.MinValue)
        {
            if (requestNow - previousRequest >= TimeSpan.FromMilliseconds(QuietProofMs))
            {
                licensed = true;
                af.QuietProvenUtc = requestNow;
                _log.Info("ONet", $"[GATE] 静默证明成立（{peer}）—— 清场窗口后静默 "
                                  + $"{(requestNow - previousRequest).TotalSeconds:F1}s（≥{QuietProofMs}ms），"
                                  + "手机已停止重试 ⇒ 本次请求判定为用户点投屏，改发真 7236 放行"
                                  + "（只对这一条生效）");
            }
        }

        if (!licensed)
        {
            af.SoftRejectCount++;
            var nowTicks = DateTime.UtcNow.Ticks;
            var lastTicks = Interlocked.Read(ref _lastGateLogTicks);
            if (nowTicks - lastTicks > TimeSpan.TicksPerSecond * 5
                && Interlocked.CompareExchange(ref _lastGateLogTicks, nowTicks, lastTicks) == lastTicks)
            {
                _log.Info("ONet", $"[GATE] 本轮没有投屏许可（{peer}）—— 不应答（已废弃 port=-1 软拒绝）："
                                  + $"-1 会让手机停在 activeBeforeCastActions 之后的中间态、投屏场景不销毁，"
                                  + $"用户再点投屏 UI 认为已在投屏、不再发新请求（12:45 实证 18 分钟不退）。"
                                  + $"未应答 {af.SoftRejectCount} 次。"
                                  + "放行主判据＝清场窗口结束后出现 ≥"
                                  + $"{OdmfKeyResponseMinBytes}B 的孤立请求（用户点投屏）；"
                                  + "PC 侧「开始投屏」按钮随时可强制放行");
            }

            // [!!!] 拒答之后必须把手机打回空闲（2026-11-06 13:49:13 实证）：
            //   手机不会因为「没拿到 rsp」退出「投屏中」，而是每 10s 一条 913B 在等 key。
            //   这个状态下用户点投屏，手机 UI 认为「已在投屏」⇒ **一个字节都不发**
            //   （13:49:13 用户手点，PC 侧零新帧；12:32:12.680 同形）⇒「大帧 + 孤立」判据
            //   永远等不到输入，表现就是「点了没反应」。
            //   `process_cast_conflict` 是 PC 侧唯一能触发 stopAllMirror() 的命令。
            //
            //   [!!] 限频 6s（< 手机 10s 重试周期）而不是「每会话一次」：基线落地时已经清过
            //   一次（见 DataBus 推送末段），但如果用户在清场窗口内点投屏被拒，手机又会
            //   重新挂进「等 key」；只发一次的话就再没人救它了。正在投屏时绝不发。
            if (ForceStopOnReject != 0
                && !(Odmf?.HasLivePairedSession ?? false)
                && (DateTime.UtcNow - af.LastForceStopUtc).TotalSeconds >= 6)
            {
                af.LastForceStopUtc = DateTime.UtcNow;
                await SendCastForceStopAsync("本轮不投屏，清掉手机残留的「投屏中」场景").ConfigureAwait(false);
            }

            return false;
        }

        if (Odmf is null || !Odmf.IsRunning)
        {
            _log.Warn("ONet", $"未配置 7236 ODMF 服务，跳过 rsp_odmf_key（{peer}）——"
                              + "手机将拿不到投屏地址，投屏入口会一直点不动");
            return false;
        }

        if (!af.DataBusReady)
        {
            _log.Debug("ONet", $"853 会话未确认，暂不发 rsp_odmf_key（{peer}）");
            return false;
        }

        // [!!!] 唯一收口：只要 7236 上**刚连上来一条**（或还挂着已配对的），就一个字都不发。
        //    这里必须放在这个出口上，而不是各调用方：通往本方法的路上有两条并发路径
        //    —— 读循环里收到手机上行触发的补发、以及 SendDataBusAsync 里 800ms 延迟后的主动发送。
        //
        //    [!!!] 判据从「已配对」改成「刚连上来 / 已配对」（2026-11-06 13:28 实证）：
        //      19.742 rsp #1 → 20.301 手机连上两条 7236 → 20.615 rsp #2（配对还差 3ms，
        //      HasLivePairedSession 仍为 false，所以旧判据放行了）→ 20.680 手机在这两条连接上
        //      回 REMOTE_DISCONNECT / Source Release，**距 rsp #2 正好 65ms**（与 2026-10-31
        //      20:19「延迟补发 65ms 后 Source Release」同形）→ 被顶掉的那条 CastWrapper 在约
        //      20s 后超时释放共享采集源，把还在出画面的那场一起掐掉（13:28:41.678
        //      Release VirtualDisplay com.oplus.cast）。用户看到＝「投上去二十秒又黑掉」。
        if (Odmf.HasLivePairedSession || Odmf.HasRecentlyOpenedConnection)
        {
            _log.Info("ONet", $"7236 上已有连接（paired={Odmf.HasLivePairedSession} / new={Odmf.HasRecentlyOpenedConnection}），"
                              + $"跳过本次 rsp_odmf_key（{peer}）—— 再推一次手机就会释放采集源、"
                              + "把正在跑的整场投屏重开（65ms 后 Source Release）");
            return false;
        }

        // [!!!] 同一次手势只答一次：rsp 发出到手机发起 TCP 连接只有 ~80ms，
        //   这段空窗期 HasRecentlyOpenedConnection 还是 false，所以再加一道时间锁兜住。
        //   5s 远大于 80ms，又远小于「用户关窗后再点一次」的间隔，不会挡住正常重投。
        if (af.LastOdmfKeySentUtc != DateTime.MinValue
            && DateTime.UtcNow - af.LastOdmfKeySentUtc < TimeSpan.FromSeconds(5))
        {
            _log.Info("ONet", $"5s 内刚发过 rsp_odmf_key（{peer}）—— 跳过本次（一次手势只答一次）");
            return false;
        }

        if ((af.PeerDeviceId ?? _peerDeviceId) is not { Length: 12 })
        {
            _log.Warn("ONet", $"还不知道对端 PDID（{peer}），无法拼 rsp_odmf_key");
            return false;
        }

        // server_ip：报「这条 TCP 连接上一端看到的我方地址」，手机拨回来的就是它。
        // 官方报的是物理网卡 192.168.1.20（它自己还从 172.30 隧道连过一次），我们只有 LAN，取本地端点即可。
        var serverIp = stream.Socket.LocalEndPoint is IPEndPoint localEp
            ? localEp.Address.ToString()
            : (af.PeerIp ?? _peerIp ?? "0.0.0.0");

        // [!!!] 2026-11-06 13:5x **三修：重放请求谁也不发** —— 既不发 port=-1，也不发真 7236，
        //   改为发 process_cast_conflict 把手机打回空闲。这一段是「改了又改还是投不上」的源头。
        //
        //   之前这里是 2026-11-05 加的「软拒绝：port=-1」。它有两个坏处，13:2x / 13:4x
        //   两次真机日志（PC 侧 + `adb logcat`）已经把两个都坐实：
        //     ① 手机 `handleOdmfKeyReceived` 前两行**无条件**把 -1 写进进程级单例
        //        `CastDeviceUtils.mSignalServerPort`；而 `CastSceneManager.stopMirror(int)`
        //        第一句就是 `if (!hasCast()) return`（`hasCast` = 缓存端口 ≥ 0）⇒
        //        手机既认为在投屏、又拒绝执行停止，CastService 残留 40+ 分钟不销毁
        //        （实测 createTime=-42m、media_projection=null），用户再点投屏等于点一个坏开关。
        //     ② 它挂在「DataBus 就绪后 5s 内的大帧」这条判据上 ⇒ **每连一次就种一次毒素**。
        //
        //   而它想达到的效果（别 startCast）用「不发」就够了：
        //   `grep -rn "\.startCast(" com/oplus/linker/pc/cast` 只有 CastSceneManager:1074
        //   一处，就在 rsp_odmf_key 分支里 ⇒ 没有 rsp 就没有 startCast。
        //   代价是手机进入「投屏中 / 等 key」（每 10s 一条 913B），这个由下面的清场主动解除，
        //   清场走 `ICastApi.stopMirror()`（SDK 层），**不经过**那个 hasCast 端口门。
        var rejectReplay = af.RejectNextOdmfKey
            && af.RejectArmedUtc != DateTime.MinValue
            && DateTime.UtcNow - af.RejectArmedUtc < TimeSpan.FromSeconds(10);

        if (af.RejectNextOdmfKey)
        {
            af.RejectNextOdmfKey = false;
            af.RejectArmedUtc = DateTime.MinValue;

            if (!rejectReplay)
            {
                _log.Info("ONet", $"重放标志已超过 10s 没送出去（{peer}）—— 作废，本次按正常 rsp 发");
            }
        }

        if (rejectReplay)
        {
            af.ReplayRejects++;
            af.LastRealRequestUtc = default;      // 这条已处理完，别再触发「基线落地补发」
            _log.Info("ONet", $"[REPLAY] 重放请求（{peer}）：**不发 rsp** —— -1 会把手机端口缓存写坏"
                              + "（hasCast 变假 ⇒ 停止键失效、CastService 残留），且每连一次种一次。"
                              + "改发 process_cast_conflict 让它 stopAllMirror() 回空闲");

            if (ForceStopOnReject != 0
                && !(Odmf?.HasLivePairedSession ?? false)
                && (DateTime.UtcNow - af.LastForceStopUtc).TotalSeconds >= 6)
            {
                af.LastForceStopUtc = DateTime.UtcNow;
                await SendCastForceStopAsync("重放请求：不发 rsp，改为清场").ConfigureAwait(false);
            }

            return false;
        }

        var port = Odmf.Port;
        // 仅允许收到这条 rsp 的对端连接 7236；同时签发本轮全新的 auth_info（id/公钥/密钥）。
        var authInfoJson = Odmf.IssueAuthInfo(peer);
        var payload = DataBusProtocol.BuildOdmfKeyResponsePayload(serverIp, port, authInfoJson);

        try
        {
            await PushCastTopicAsync(stream, af, payload, ct).ConfigureAwait(false);

            af.OdmfKeySends++;
            af.LastOdmfKeySentUtc = DateTime.UtcNow;
            // [!!!] 清 LastRealRequestUtc：rsp 已发，真请求已被应答。
            //   不清的话，rsp 之后到达的同批大帧（19:19:31.555/31.680 实测）会把
            //   LastRealRequestUtc 推到 LastOdmfKeySentUtc 之后，门④的「降级重试放行」
            //   会误判 913B 保活为「未应答的降级重试」→ 关窗后 8s 又自动重开（19:19:44 实测）。
            af.LastRealRequestUtc = default;
            _log.Info("ONet", $"已发 rsp_odmf_key（{peer}）第 {af.OdmfKeySends} 次："
                              + $"server_ip={serverIp} port={Odmf.Port} "
                              + $"public_key={Odmf.PublicKeyBase64[..24]}…（手机收到后应在数百毫秒内连 7236）"
                              // 审计：这一条到底是「谁给的许可」。自动投屏的现场就看这三个数。
                              + $"；本轮自授 {af.SelfGrantedCount} 次"
                              + (af.DataBusReadyUtc == DateTime.MinValue
                                  ? "，DataBus 未就绪"
                                  : $"，距 DataBus 就绪 {(DateTime.UtcNow - af.DataBusReadyUtc).TotalSeconds:F1}s"));

            // [!!!] 开镜之后必须把音频输出切到 PC，否则手机 answer 的音频段是 a=inactive
            //   （15:31:23 实测）⇒ 一个音频包都不发、PC 永远没声音。见 ScheduleAudioOutputSwitch。
            ScheduleAudioOutputSwitch(peer);
            // 失败时要能逐字段对照抓包，所以只在第 1 次打全文（后续重复没信息量）
            if (af.OdmfKeySends == 1)
            {
                _log.Info("ONet", $"  odmf_auth_info 原文（{authInfoJson.Length}B）："
                                  + LogSensitive.Text(authInfoJson.Replace("\n", "\\n")));
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _log.Exception("ONet", ex, $"发 rsp_odmf_key 失败（{peer}）");
            return false;
        }
    }

    /// <summary>
    /// 往 <c>Oplus_Cast</c> 主题推一条 DBS（AF session 853，<c>mt=0x52</c>）。
    /// 外层细节（DBR 头、2B AF 长度前缀、每条连接的写锁）由这里统一收口。
    /// </summary>
    private Task PushCastTopicAsync(NetworkStream stream, AfSession af, string payload, CancellationToken ct)
        => PushTopicAsync(stream, af, DataBusProtocol.CastTopic, payload, ct);

    /// <summary>
    /// 回手机那条 <c>phone_supportodmf_screenresolution</c>：<c>resolutionRes</c> 带 <c>confirm_component</code>。
    /// 尺寸优先用手机自己报的，读不到就用 1080×1920（真机 真机手机 竖屏码流尺寸）。
    /// </summary>
    private async Task ReplyResolutionAsync(NetworkStream stream, AfSession af, string component, int hintW, int hintH)
    {
        try
        {
            var w = hintW > 0 ? hintW : 1080;
            var h = hintH > 0 ? hintH : 1920;

            var askRaw = _lastAskRaw;
            var echoed = string.IsNullOrEmpty(askRaw)
                ? null
                : DataBusProtocol.BuildResolutionReplyFromAsk(askRaw, component, w, h);

            var payload = echoed ?? DataBusProtocol.BuildResolutionReplyPayload(w, h, component);
            await PushCastTopicAsync(stream, af, payload, CancellationToken.None).ConfigureAwait(false);

            _log.Info("ONet", $"[CASTQ] 已回 resolutionRes（msg_cmd=phone_supportodmf_screenresolution，"
                              + $"{(echoed is null ? "自造五字段" : "回灌手机原文")}）："
                              + $"confirm_component={component}，{w}×{h}，载荷 {payload.Length}B：{payload}");

            // 兜底猜一手：官方日志里这条回包叫「resolutionRes」，msg_cmd 可能就叫这个。
            // 手机对不认识的 msg_cmd 只会忽略，成本一包；两种都发一次，看下一份日志哪个被接住。
            var alt = echoed is not null
                ? DataBusProtocol.BuildResolutionReplyFromAsk(_lastAskRaw!, component, w, h, msgCmd: "resolutionRes")
                : null;
            alt ??= DataBusProtocol.BuildResolutionReplyPayload(w, h, component, msgCmd: "resolutionRes");

            await PushCastTopicAsync(stream, af, alt, CancellationToken.None).ConfigureAwait(false);

            _log.Info("ONet", $"[CASTQ] 已回 resolutionRes（msg_cmd=resolutionRes，备用猜法）："
                              + $"载荷 {alt.Length}B：{alt}");
        }
        catch (Exception ex)
        {
            _log.Exception("ONet", ex, $"[CASTQ] 回 resolutionRes（{component}）失败");
        }
    }

    /// <summary>往 <c>Oplus_MacConnect</c> 主题推一条 DBS（剪贴板等 key/value 走这条）。</summary>
    private Task PushMacTopicAsync(NetworkStream stream, AfSession af, string payload, CancellationToken ct)
        => PushTopicAsync(stream, af, DataBusProtocol.MacConnectTopic, payload, ct);

    /// <summary>
    /// 真正组帧的地方。**序列号必须在锁里取**：剪贴板推送（用户复制触发，可能连发几条）
    /// 与投屏收尾的 <c>screen_cast_disconnect</c> 会并发进到这里，而
    /// <c>af.DataBusSequence++</c> 不是原子操作 —— 撞号后手机侧按 (seq) 去重会把后一条直接丢掉。
    /// </summary>
    private Task PushTopicAsync(
        NetworkStream stream, AfSession af, string topic, string payload, CancellationToken ct)
    {
        var local = DataBusProtocol.ParseDeviceId(LocalDeviceId);
        var remote = DataBusProtocol.ParseDeviceId(af.PeerDeviceId ?? _peerDeviceId ?? string.Empty);

        ulong sequence;
        lock (af)
        {
            sequence = af.DataBusSequence++;
        }

        var body = DataBusProtocol.BuildAfBody(local, remote, sequence,
            DataBusProtocol.MsgTypeTopicData,
            DataBusProtocol.BuildTopicDataJson(topic, payload));

        return SendAfAsync(af, stream, BuildAfFrame(DataBusProtocol.AfSessionId, body), ct);
    }

    /// <summary>
    /// 处理文件 API 通道（<c>0x019C</c>）的一帧：明文直接读，<c>payloadKind=0x04</c> 用 AppCipher 解。
    ///
    /// <para>帧体布局与剪贴板同一套 ONET 帧：<c>[2B channel][1B kind][8B t][AES-GCM 密文][16B tag]</c>，
    /// 所以 <see cref="AfAppCipher.TryDecrypt"/> 直接吃整段 payload（它需要含 11B 头）。</para>
    /// </summary>
    private void HandleFileApiFrame(string peer, byte[] payload, int frameLength, AfSession af)
    {
        string text;

        if (payload[2] == DataBusProtocol.FileApiPlainKind)
        {
            text = Encoding.UTF8.GetString(payload, 3, payload.Length - 3);
        }
        else if (payload[2] == 0x04)
        {
            var kscNow = af.Ksc ?? _uplinkKsc;
            if (kscNow is not { Length: >= 16 })
            {
                _log.Info("ONet", $"[FILE-API] 收到密文响应但本机还没有 ksc（{peer}，{frameLength}B）—— 跳过");
                return;
            }

            byte[]? plain = null;
            foreach (var pair in QcQsCandidates(af))
            {
                if (AfAppCipher.TryDecrypt(kscNow, pair, payload, out var p, out _))
                {
                    plain = p;
                    break;
                }
            }

            if (plain is null)
            {
                if (Interlocked.Increment(ref _fileApiUndecryptable) <= 3)
                {
                    _log.Warn("ONet", $"[FILE-API] 密文响应解不开（{peer}，{frameLength}B）—— "
                                      + $"已试 {QcQsCandidates(af).Count} 组 qcqs；"
                                      + "文件管理复用剪贴板那条 ksc/qcqs，剪贴板能解就这里也能解");
                }

                return;
            }

            // 解出来的明文可能与请求同构（[0x00][JSON]），也可能是裸 JSON：两种都认。
            _log.Info("ONet", $"[FILE-API] 解密成功 {plain.Length}B，头 {Math.Min(80, plain.Length)}B："
                              + Convert.ToHexString(plain.AsSpan(0, Math.Min(80, plain.Length))).ToLowerInvariant());
            text = DecodeFileApiPlain(plain);
            if (string.IsNullOrWhiteSpace(text))
            {
                _log.Warn("ONet", $"[FILE-API] 明文不是可识别的 JSON（{peer}，{frameLength}B）");
                return;
            }
        }
        else
        {
            _log.Info("ONet", $"[FILE-API] 未处理的 payloadKind=0x{payload[2]:X2}（{peer}，{frameLength}B）");
            return;
        }

        _log.Info("ONet", $"[FILE-API] ← {peer} {frameLength}B：{LogSensitive.Text(Truncate(text.Replace("\n", " "), 600))}");
        FileApiJsonReceived?.Invoke(peer, text);
    }

    /// <summary>
    /// 解出来的 019C 明文到底长什么样，现在只能「挨个试」：
    /// <list type="number">
    ///   <item>前面可能有一个 <c>0x00</c> 标志位；</item>
    ///   <item>可能是裸 UTF-8 JSON（抓包里看起来就是这样）；</item>
    ///   <item>可能是 UTF-16（BE/LE）的 JSON —— 2026-11-20 14:48 真机解出来的字节里
    ///         大量 <c>00 xx</c> 成对出现，UTF-8 直接解就是一堆乱码；</item>
    ///   <item>可能是 zlib/gzip/raw-deflate 压缩的 JSON。</item>
    /// </list>
    /// 这里按「能认出 '{' 或 '[' 开头」为准，认不出就返回空串，由调用方打日志。
    /// </summary>
    private static string DecodeFileApiPlain(byte[] plain)
    {
        if (plain.Length == 0)
        {
            return string.Empty;
        }

        // 1) 去掉前导 0x00（请求/响应都可能带这个标志位）
        var start = 0;
        while (start < plain.Length - 1 && plain[start] == 0x00)
        {
            start++;
        }

        var trimmed = plain.AsSpan(start).ToArray();

        // 2) 裸 UTF-8
        var utf8 = SafeUtf8(trimmed);
        if (LooksLikeJson(utf8))
        {
            return utf8;
        }

        // 3) UTF-16 BE / LE（判定依据：零字节集中在奇数位或偶数位）
        foreach (var bigEndian in new[] { true, false })
        {
            var decoded = TryUtf16(plain, bigEndian);
            if (LooksLikeJson(decoded))
            {
                return decoded;
            }
        }

        // 4) 压缩：zlib(78 xx) / gzip(1f 8b) / raw deflate
        var inflated = TryInflate(trimmed);
        if (inflated is not null)
        {
            var text = SafeUtf8(inflated);
            if (LooksLikeJson(text))
            {
                return text;
            }
        }

        return string.Empty;
    }

    private static bool LooksLikeJson(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var i = 0; i < text.Length && i < 16; i++)
        {
            var c = text[i];
            if (c is '{' or '[')
            {
                return true;
            }

            if (!char.IsWhiteSpace(c) && c is not '\0')
            {
                return false;
            }
        }

        return false;
    }

    private static string SafeUtf8(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }

    private static string TryUtf16(byte[] bytes, bool bigEndian)
    {
        // 只有「零字节占一半以上、且集中在一侧」才值得试，否则纯属浪费
        var zeros = 0;
        foreach (var b in bytes)
        {
            if (b == 0)
            {
                zeros++;
            }
        }

        if (zeros < bytes.Length / 4)
        {
            return string.Empty;
        }

        try
        {
            var enc = bigEndian ? new UnicodeEncoding(true, false, true) : new UnicodeEncoding(false, false, true);
            var s = enc.GetString(bytes);
            return s.IndexOf('\0') >= 0 ? s.Replace("\0", string.Empty) : s;
        }
        catch (DecoderFallbackException)
        {
            return string.Empty;
        }
    }

    private static byte[]? TryInflate(byte[] bytes)
    {
        if (bytes.Length < 6)
        {
            return null;
        }

        try
        {
            // zlib
            if (bytes[0] == 0x78)
            {
                using var z = new System.IO.Compression.ZLibStream(new MemoryStream(bytes), System.IO.Compression.CompressionMode.Decompress);
                using var ms = new MemoryStream();
                z.CopyTo(ms);
                return ms.ToArray();
            }

            // gzip
            if (bytes[0] == 0x1F && bytes[1] == 0x8B)
            {
                using var g = new System.IO.Compression.GZipStream(new MemoryStream(bytes), System.IO.Compression.CompressionMode.Decompress);
                using var ms = new MemoryStream();
                g.CopyTo(ms);
                return ms.ToArray();
            }

            // raw deflate（无头，靠异常判定）
            using (var d = new System.IO.Compression.DeflateStream(new MemoryStream(bytes), System.IO.Compression.CompressionMode.Decompress))
            using (var ms = new MemoryStream())
            {
                d.CopyTo(ms);
                var result = ms.ToArray();
                return result.Length > 8 ? result : null;
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 发一条文件 API 请求（通道 <c>0x019C</c>，明文 JSON）。
    ///
    /// <para>[!] 与剪贴板**不同**：<c>file.*</c> 不需要 853 会话。853 只服务
    /// <c>app:unite.oplus.onet</c> 的信令（剪贴板/投屏）。文件请求就是 0x019C 上的明文 JSON，
    /// 只要 DataBus(46999) 这条 TCP 活着、AF 认证过了就能写（见 <see cref="TakeFileSink"/>）。
    /// 2026-11-20 13:41 真机：853 因 RSP 解析 bug 没建起来，我们「本轮一帧都不发」，
    /// 于是文件页永远停在「还没建立 DataBus 会话」—— 自己把自己锁死了。</para>
    /// </summary>
    /// <param name="api">例如 <c>file.path.list</c> / <c>file.root</c> / <c>init.capability.sync</c>。</param>
    /// <param name="bodyJson">已序列化好的 body 对象文本（null = 不带 body）。</param>
    /// <param name="sessionId">调用方自己的关联 id；<c>init.capability.sync</c> 传 null。</param>
    /// <param name="includeHeader">官方 <c>init.capability.sync</c> 不带 header，其余都带。</param>
    public async Task<bool> SendFileApiAsync(
        string api,
        string? bodyJson,
        string? sessionId = null,
        bool includeHeader = true,
        CancellationToken ct = default)
    {
        var (stream, af) = TakeFileSink();
        if (stream is null)
        {
            if (++_fileApiNoSinkCount <= 3)
            {
                _log.Info("ONet", $"文件 API 未发出（{api}）：DataBus 这条连接还没建立");
            }
            else
            {
                _log.Debug("ONet", $"文件 API 未发出（{api}）：无 DataBus 连接");
            }

            return false;
        }

        try
        {
            // 只为让本方法成为真正的 async（写流是同步的，没有可等待点）。
            await Task.CompletedTask.ConfigureAwait(false);

            // [!] 按实测形状构造 抓包：init.capability.sync 只有 {"api","body"}，
            //   **没有**外层 deviceId、没有 header、没有 sessionId。
            //   2026-11-20 真机实证：多塞了外层 deviceId + sessionId 时，手机一条都不回（12s 全超时），
            //   而 抓包 里同样的帧 20ms 内就有响应 —— 所以这不是「手机不认」，是帧内容不对。
            var json = DataBusProtocol.BuildFileApiJson(
                api,
                af?.PeerDeviceId ?? _peerDeviceId,
                includeHeader ? sessionId : null,
                bodyJson,
                includeHeader,
                includeDeviceId: includeHeader);
            var frame = DataBusProtocol.FrameFileApiRequest(json);

            // 与 AF 帧共用同一条 TCP 流：写必须串行，否则两条小帧会交叉成一条坏帧。
            // 853 在时就借它那把 WriteLock（AF 帧也用它）；不在时退到本方法自己的锁。
            if (af is not null)
            {
                await af.WriteLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    lock (_fileApiSendLock)
                    {
                        stream.Write(frame, 0, frame.Length);
                        stream.Flush();
                    }
                }
                finally
                {
                    af.WriteLock.Release();
                }
            }
            else
            {
                lock (_fileApiSendLock)
                {
                    stream.Write(frame, 0, frame.Length);
                    stream.Flush();
                }
            }

            _log.Info("ONet", $"[FILE-API] → {api}（{frame.Length}B）：{LogSensitive.Text(Truncate(json, 400))}");
            return true;
        }
        catch (Exception ex)
        {
            _log.Exception("ONet", ex, $"发文件 API 失败（{api}）");
            return false;
        }
    }

    /// <summary>
    /// **把本机剪贴板推给手机**（<c>Oplus_MacConnect</c> / <c>clipboard_data</c>）。
    ///
    /// 手机侧真实链路（`opsynergy` 反编译，classes4）：
    /// <code>
    /// ONetDbsReceiver.onReceive  (topic=Oplus_MacConnect, key=clipboard_data)
    ///   → bundle: clipboard_data + clipboard_data_state="windows"
    ///   → FileShareEngineService  → SceneDispatcher.dispatch(90)      // pc → phone
    ///   → ICDFSceneManager.execute(90)
    ///   → ClipBoardDataBusScene.sendClipboardData(json, deviceSource)
    ///   → 要求 deviceSource.contains(bean.source)  ⇒ 丢掉 source 不匹配的
    ///   → ClipBoardServiceManager.processPureTextClipboardData(content)  → 写剪贴板
    /// </code>
    /// 其中 <c>deviceSource</c> 来自设备属性 <c>crossdevice_clipboard_source</c>（我们声明 <c>windows</c>），
    /// 而该属性只在 <c>crossdevice_clipboard_version == "1000"</c> 时才会被填上 ——
    /// 见 <c>DataBusProtocol.ClipboardVersion</c> 的注释（写 1200 会一路静默失败）。
    ///
    /// [!!] 上行（手机→PC）目前**做不到**：手机发的 DBS 体是 <c>payloadKind=0x04</c> 的密文
    /// （<see cref="IsEncryptedDbsUplink"/>）。密钥是 AF 的 <c>tf.d1</c>：PROVIDER 角色用
    /// **账号密钥列表**（`ss.a.AccountKeyGenerator` 逐个试解，命中首字节 0x21 才算），
    /// 只有 SEEKER 角色才用固定 key <c>0x123EAC42</c>。我们没登录同账号、手里没有 accountKey，
    /// 所以这一半只能等「账号密钥」方向，不要在 UI 上写成双向。
    /// </summary>
    /// <returns>true = 已写进 DataBus；false = 没有会话/文本过长/写失败（原因都在日志里）。</returns>
    public async Task<bool> SendClipboardAsync(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (text.Length > DataBusProtocol.MaxClipboardTextLength)
        {
            _log.Warn("ONet", $"剪贴板未同步：{text.Length} 字超过上限 "
                              + $"{DataBusProtocol.MaxClipboardTextLength}（DBS 帧是 u16 长度，超了会被截断）");
            return false;
        }

        var (stream, af) = TakeBusSink();
        if (stream is null || af is null)
        {
            // [!!!] 用错实例是这块最容易犯的错，而且症状极隐蔽：日志只写「暂无会话」，
            //   看着像「还没连手机」，实际是手机早就连好了、只是 sink 登记在**另一个对象**上。
            //   主通道(10152) 永远不会有 sink，直接点名，别让人再去猜。
            if (!IsDataBusChannel)
            {
                if (++_clipboardNoSinkCount <= 3)
                {
                    _log.Warn("ONet", $"[主通道] 剪贴板推送用错了实例（{text.Length} 字）—— "
                                      + "DataBus sink 只登记在 46999 那个实例上，主通道恒为 null；"
                                      + "调用方必须用 AppServices.DataBus");
                }

                return false;
            }

            // 没连手机时用户也会复制东西 —— 这是正常状态，不要 Warn 刷屏。
            // 但**前几次必须留 Info**：否则用户复制完什么都没发生，日志里也一个字都没有，
            // 根本判断不出是「没连接」「853 没就绪」还是「手机收到了没处理」。
            if (++_clipboardNoSinkCount <= 3)
            {
                _log.Info("ONet", $"剪贴板未同步：DataBus 本通道暂无可用会话（{text.Length} 字）"
                                  + " —— 连接建立后会自动补发一次");
            }
            else
            {
                _log.Debug("ONet", $"剪贴板未同步：DataBus 本通道暂无可用会话（{text.Length} 字）");
            }

            return false;
        }

        try
        {
            var payload = DataBusProtocol.BuildClipboardDataPayload(text);
            await PushMacTopicAsync(stream, af, payload, CancellationToken.None).ConfigureAwait(false);

            // 整条报文留一行（截断）：手机侧任何一环判失败都是静默的，只能靠它对照。
            // 判据：value 里必须同时有 "crossdeviceClipboardVersion":"1000" 和 "source":"windows"。
            var shown = payload.Length > 320 ? payload[..320] + "…" : payload;
            _log.Info("ONet", $"已发 clipboard_data（{text.Length} 字）：{LogSensitive.Text(ClipboardPreview(text))}\n    {LogSensitive.Text(shown)}");
            return true;
        }
        catch (Exception ex)
        {
            _log.Exception("ONet", ex, $"发 clipboard_data 失败（{text.Length} 字）");
            return false;
        }
    }

    /// <summary>
    /// 同步「剪贴板同步」开关状态给手机（<c>clipboard_state_active</c>）。
    /// 手机据此启停 <c>ClipBoardCollector</c>：关掉后它连监听都不注册，省电也避免我们这边
    /// 单方面收不到内容却以为链路坏了。
    /// </summary>
    public async Task<bool> SendClipboardStateAsync(bool enabled)
    {
        var (stream, af) = TakeBusSink();
        if (stream is null || af is null)
        {
            _log.Debug("ONet", $"{ChannelTag} 剪贴板开关状态未同步（enabled={enabled}）：本通道暂无可用 DataBus 会话");
            return false;
        }

        try
        {
            await PushMacTopicAsync(stream, af, DataBusProtocol.BuildClipboardStateActivePayload(enabled),
                CancellationToken.None).ConfigureAwait(false);

            _log.Info("ONet", $"已同步剪贴板开关状态给手机：enabled={enabled}");
            return true;
        }
        catch (Exception ex)
        {
            _log.Exception("ONet", ex, $"发 clipboard_state_active 失败（enabled={enabled}）");
            return false;
        }
    }

    /// <summary>日志里只留前 24 个字符（剪贴板常含密码/验证码，不落全文）。</summary>
    private static string ClipboardPreview(string text)
    {
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= 24 ? flat : flat[..24] + "…";
    }

    /// <summary>
    /// [!!!] **真的把本实例上的 TCP 连接全部断掉** —— 手机端结束「投屏中」的唯一可靠开关。
    ///
    /// <para>为什么必须断链：2026-11-05 两次对照实证（同一台 真机手机、同一份代码）。</para>
    /// <code>
    /// 20:07:55  发 screen_cast_disconnect（两条）→ 20:08:02 手机仍在发 913B req_odmf_key
    ///           日志原文：「收尾没有生效：7s 前发过 screen_cast_disconnect，手机仍在要 req_odmf_key」
    /// 20:10:11  用户关掉本程序（46999 的 TCP 随进程消失）
    ///           → 20:10:17 重启 → 20:10:48 手机自行重连 DataBus
    ///           → 此后**一条 req_odmf_key 都没有**（整场 cast scene 已被手机自己收掉）
    /// </code>
    ///
    /// <para>结论：手机端判定「投屏该结束了」看的是**PC 的 DataBus 连接还在不在**，
    /// 不是那条 <c>screen_cast_disconnect</c> 消息。消息只能让它息屏/停音频
    /// （<c>CastSceneImpl.handleCastDisconnectEvent</c> 里没有 stopMirror），
    /// 链路消失才会让 <c>CastSceneManager</c> 整个回收。</para>
    ///
    /// <para>这也解释了之前所有怪现象：我们为了维持「设备已连接」一直攥着 46999 不放，
    /// 手机的 cast scene 就永远活着，每 10s 发一次 <c>req_odmf_key</c>；
    /// PC 一重连它就把积压的那批请求 flush 下来 = 「画面自己弹出来」。</para>
    /// </summary>
    /// <param name="reason">只进日志。</param>
    /// <returns>断掉的连接数。</returns>
    public int DropPeerConnections(string reason)
    {
        var clients = _clients.Keys.ToArray();
        if (clients.Length == 0)
        {
            _log.Info("ONet", $"断链请求（{reason}）：{Port} 上没有活着的连接 —— 无需处理");
            return 0;
        }

        _log.Warn("ONet", $"断链（{reason}）：主动关闭 {Port} 上的 {clients.Length} 条连接 —— "
                          + "手机端据此结束「投屏中」，不再重放上一场投屏");

        var dropped = 0;
        foreach (var client in clients)
        {
            try
            {
                // 直接 Close 而不是等对端：我们要的是「手机看到链路没了」，
                // 一条 FIN 比任何应用层消息都快、也不会被它的协议状态机忽略。
                client.Close();
                _clients.TryRemove(client, out _);
                _inboundHandshakes.TryRemove(client, out _);
                ReleaseInboundPreAuth(client);
                dropped++;
            }
            catch (Exception ex)
            {
                _log.Debug("ONet", $"关闭连接失败：{ex.GetType().Name}");
            }
        }

        return dropped;
    }

    /// <summary>
    /// [!!] 发 <c>screen_cast_disconnect</c>：`Oplus_Cast` 主题上 **PC 主动宣告投屏结束**。
    ///
    /// 不发会怎样（用户 2026-10-31 12:5x 实测）：投屏失败后手机端永远回不了空闲 ——
    /// <c>ComputerLinkActivity</c> 常驻、<c>DeviceManagerService</c> 还被它绑着、
    /// <c>CastEngine/PcCastEngine</c> 状态不回落，<c>CastManagerService</c> 一直是「投屏中」，
    /// 于是**系统拒绝锁屏**。官方靠这条把手机放到「息屏但不锁屏」。
    ///
    /// 抓包实证：官方一次收尾发两条，间隔 9.8s，<c>screenNumber</c> 分别 1 与 0。
    /// 这里默认两连发（0.4s 间隔），把两种取值都铺到，避免只发一条时对面不认。
    ///
    /// <para>【!!!】只在**真·投屏结束**时调（关窗/失败/退出）。手机端的收尾动作是
    /// <c>CastSceneImpl.stopMediaAudio()</c>，它第一步就 <c>startActivity(ACTION_MAIN +
    /// CATEGORY_HOME)</c> —— **手机直接跳桌面**。所以绝不能拿它当「拒绝投屏 / 让手机复位」的手段：
    /// 用户正在用的 App 会被切走（2026-11-03 15:57 真机，静默连接后就撞上了）。</para>
    /// </summary>
    /// <param name="reason">只进日志，方便把手机端表现和我们的判定对齐。</param>
    /// <returns>是否至少发出去一条。</returns>
    public async Task<bool> SendCastDisconnectAsync(string reason)
    {
        var (stream, af) = TakeBusSink();
        if (stream is null || af is null)
        {
            // DataBus sink 注销有两种情形，语义完全不同：
            //   ① 对端先挂了（手机自行释放投屏、拆掉 TCP，如 2026-11-01 11:36:40 远程主机强迫关闭）——
            //      它已经退出「投屏中」，补刀没有意义，Info 即可；
            //   ② 我们收尾但手机还连着（sink 恰好不可用）—— 手机可能卡在「投屏中」拒绝锁屏，必须 Warn。
            // 判据：ODMF 有存活已配对会话 或 本通道还有活连接 ⇒ 手机还在，属情形②。
            var phoneStillThere = (Odmf?.HasLivePairedSession ?? false) || HasActivePeer;
            if (phoneStillThere)
            {
                _log.Warn("ONet", $"想发 screen_cast_disconnect（{reason}）但 DataBus 会话不可用 —— "
                                  + "手机端会留在「投屏中」，可能需要用户手动退出投屏才能锁屏"
                                  + "（排查：看上一条 DataBus 断开日志是否「远程主机强迫关闭」；"
                                  + "若是我们自己断的，检查 ClearBusSink 是否早于收尾触发）");
            }
            else
            {
                _log.Info("ONet", $"screen_cast_disconnect（{reason}）未发：对端连接均已断开 —— "
                                  + "手机多半已自行释放投屏（REMOTE_DISCONNECT/Source Release），无需补刀");
            }

            return false;
        }

        var ok = false;
        foreach (var screenNumber in new[] { 1, 0 })
        {
            try
            {
                await PushCastTopicAsync(stream, af, DataBusProtocol.BuildCastDisconnectPayload(screenNumber),
                    CancellationToken.None).ConfigureAwait(false);
                ok = true;
            }
            catch (Exception ex)
            {
                _log.Exception("ONet", ex, $"发 screen_cast_disconnect(screenNumber={screenNumber}) 失败");
                break;
            }

            await Task.Delay(400).ConfigureAwait(false);
        }

        if (ok)
        {
            Interlocked.Exchange(ref _lastCastTeardownTicksUtc, DateTime.UtcNow.Ticks);

            // 手机收到后才会解绑 DeviceManagerService、把 CastManagerService 挪出「投屏中」。
            _log.Info("ONet", $"[OFF] 已发 screen_cast_disconnect（{reason}）—— "
                              + "手机端应即刻退出投屏状态、恢复正常锁屏");
        }

        // [!!!] 收尾必补：screen_cast_disconnect **只置标志 + 停音频，不 stopMirror**
        //   （`CastSceneImpl.handleCastDisconnectEvent:612`）。手机是否真的退出投屏取决于
        //   引擎在媒体面断开时自己收尾，实测经常收不干净（13:28:53 之后通知栏仍「投屏中」）。
        //   `process_cast_conflict` 是 PC 侧唯一能触发 `stopAllMirror()` 的命令，
        //   放在这里 = 收尾的最后一步「确保场景被销毁」。
        if (ok && ForceStopOnReject != 0)
        {
            await SendCastForceStopAsync($"投屏收尾：{reason}").ConfigureAwait(false);
        }

        return ok;
    }

    /// <summary>
    /// 应用级投屏：让手机**只投某一个 App**（不是整屏）。
    ///
    /// <para>载荷见 <see cref="DataBusProtocol.BuildAppCastPayload"/>（`castType=2` + <c>componentName</c>）。
    /// 通路上我们自己推 <c>Oplus_Cast</c>（官方是走 <c>phoneCast.exe</c> 的 ODMF 控制面），
    /// 这条组合**仍待真机确认** —— 调用方务必把结果写日志。</para>
    ///
    /// <para>调用前应先 <c>GrantCastLicense</c>（否则 ODMF 侧会拒），见
    /// <c>AppServices.StartAppCast</c>。</para>
    /// </summary>
    /// <param name="componentName">应用组件名 = 应用列表项的 <c>Id</c>。</param>
    /// <param name="appName">显示名，仅日志/标题用。</param>
    /// <param name="start">true 起投 / false 停投。</param>
    public async Task<bool> SendAppCastAsync(string componentName, string appName, bool start)
    {
        if (string.IsNullOrWhiteSpace(componentName))
        {
            _log.Warn("ONet", "应用投屏：componentName 为空，不发");
            return false;
        }

        var (stream, af) = TakeBusSink();
        if (stream is null || af is null)
        {
            _log.Warn("ONet", $"应用投屏（{componentName}）未发：DataBus 会话不可用（手机未连）");
            return false;
        }

        // [!] 停投 = 回一个 confirm_component 为空的 resolutionRes；起投 = 回带包名的。
        //     （旧路上那条 `phone_start_mirror + castType=2` 已被真机证伪，见 BuildAppCastPayload 注释。）
        try
        {
            var (w, h) = LastPhoneResolutionHint;
            var canvasFrom = "手机屏幕";

            // [!!!] 2026-11-27 用户反馈「应用投屏还是 1080p 竖屏，不是 1920×1080」：
            //   起投这里原来回的是**手机自己的屏幕尺寸**（1272×2800，20:9 竖屏），
            //   手机就把那个 App 渲染进 20:9 竖屏画布 —— 竖屏 App 出来是 1080×1920（左右各 104px 黑边）。
            //   起投改成 PC 指定 1920×1080（16:9）：手机把 App 渲染进 16:9 画布，
            //   竖屏 App 就在画布里左右留边，取到的码流是真正的 1920×1080。
            if (start)
            {
                (w, h) = AppCastCanvas;
                canvasFrom = "PC 指定";
            }

            if (w <= 0 || h <= 0)
            {
                w = 1080;
                h = 1920;      // 兜底：真机手机 竖屏（真机实测码流 1080×1920 含 104px 黑边）
            }

            _pendingAppCast = start ? componentName : null;

            // 有手机询问原文就照抄它的结构（只改白名单与 confirm_component），没有就退回自造五字段。
            var askRaw = _lastAskRaw;
            var echoed = string.IsNullOrEmpty(askRaw) || !start
                ? null
                : DataBusProtocol.BuildResolutionReplyFromAsk(askRaw, componentName, w, h);

            var payload = echoed ?? DataBusProtocol.BuildResolutionReplyPayload(w, h, start ? componentName : string.Empty);
            await PushCastTopicAsync(stream, af, payload, CancellationToken.None).ConfigureAwait(false);

            _log.Info("ONet", $"[APP] 已回应用投屏（{componentName}，{appName}，"
                              + $"{(start ? $"confirm_component={componentName}" : "confirm_component=空（停投）")}，"
                              + $"{w}×{h}（{canvasFrom}），{(echoed is null ? "自造五字段" : "回灌手机原文")}），"
                              + $"载荷 {payload.Length}B：{payload}");
            // [!!!] 真正让手机开镜的是这条：官方 `startMirror → processSinkFlow` 里 PC **主动**发
            //   `rsp_odmf_key`，body 除 server_ip/port/odmf_auth_info 外还带 `component_name` / `notifyKey`
            //   （phoneCast.exe 字符串序 "cast_ability_sync/rsp_odmf_key/port/odmf_auth_info/server_ip/
            //    component_name/notifyKey/privacyProtect" + "Windows have send processSinkFlow: rsp_odmf_key"）。
            //   手机 handleOdmfKeyReceived 收到就 startCast 并连 server_ip:7236 —— 整屏投屏一直就是这么起的，
            //   只是我们从来没在这条里填过 component_name。
            if (start && Odmf is not null)
            {
                var serverIp = stream.Socket.LocalEndPoint is IPEndPoint localEp
                    ? localEp.Address.ToString()
                    : (_peerIp ?? "0.0.0.0");
                var castPeer = stream.Socket.RemoteEndPoint?.ToString() ?? _peerIp;
                var authInfoJson = Odmf.IssueAuthInfo(castPeer);

                var keyPayload = DataBusProtocol.BuildOdmfKeyResponsePayload(
                    serverIp, Odmf.Port, authInfoJson, componentName, notifyKey: string.Empty);

                await PushCastTopicAsync(stream, af, keyPayload, CancellationToken.None).ConfigureAwait(false);

                af.OdmfKeySends++;
                af.LastOdmfKeySentUtc = DateTime.UtcNow;

                _log.Info("ONet", $"[APP] 已发 rsp_odmf_key（component_name={componentName}，"
                                  + $"server_ip={serverIp} port={Odmf.Port}），载荷 {keyPayload.Length}B："
                                  + LogSensitive.Text(keyPayload));
            }

            if (start)
            {
                NoteUserCastStart();
            }

            return true;
        }
        catch (Exception ex)
        {
            _log.Exception("ONet", ex, $"发应用投屏（{componentName}）失败");
            return false;
        }
    }

    /// <summary>最近一次从手机询问里读到的屏幕尺寸（回复 resolutionRes 用）。**static**：两个实例都可能收到询问。</summary>
    private static volatile int _phoneHintW;

    private static volatile int _phoneHintH;

    private static (int Width, int Height) LastPhoneResolutionHint => (_phoneHintW, _phoneHintH);

    /// <summary>
    /// 应用投屏用的「画布」尺寸 —— 我们回给手机的 <c>resolutionRes width/height</c>，
    /// 手机就把那一个 App 渲染进这个尺寸的帧里（0/0 = 跟随手机屏幕）。
    ///
    /// <para>[!!!] 2026-11-27 用户反馈：应用投屏拿到的还是**手机自己的竖屏分辨率**（1080×1920）。
    /// 原因就是这里一直回 <c>LastPhoneResolutionHint</c>（手机屏 1272×2800，20:9 竖屏）——
    /// 竖屏 App（便签 / 我的 OPPO）投出来是 1080×1920 再被我们裁成 872×1920，永远拿不到 1920×1080。
    /// 现在由投屏页的下拉框决定（默认 1920×1080）；「跟随手机屏幕」= 老行为。</para>
    ///
    /// <para>**static**：起投可能落在 DataBus 实例上，而询问落在 Onet 实例上。</para>
    /// </summary>
    private static volatile int _appCastCanvasW;

    private static volatile int _appCastCanvasH;

    /// <summary>
    /// 设置应用投屏画布。传 <c>0,0</c> = 「跟随手机屏幕」（老行为，手机按自己的屏渲染）。
    /// 其余按像素，越界一律当 0 处理（宁可跟随手机，也不要发一个手机不认的值）。
    /// </summary>
    public static void SetAppCastCanvas(int width, int height)
    {
        var okW = width is >= 320 and <= 7680;
        var okH = height is >= 240 and <= 4320;
        _appCastCanvasW = okW && okH ? width : 0;
        _appCastCanvasH = okW && okH ? height : 0;
    }

    private static (int Width, int Height) AppCastCanvas
    {
        get
        {
            // ① UI 选的；② 环境变量（免界面快速对照）；③ 跟随手机屏幕。
            if (_appCastCanvasW > 0 && _appCastCanvasH > 0)
            {
                return (_appCastCanvasW, _appCastCanvasH);
            }

            var envW = ReadEnvInt("OHELPER_APPCAST_WIDTH", 0, 320, 7680);
            var envH = ReadEnvInt("OHELPER_APPCAST_HEIGHT", 0, 240, 4320);
            if (envW > 0 && envH > 0)
            {
                return (envW, envH);
            }

            var (phoneW, phoneH) = LastPhoneResolutionHint;
            return phoneW > 0 && phoneH > 0 ? (phoneW, phoneH) : (1920, 1080);
        }
    }

    /// <summary>
    /// 待办的应用投屏（等手机来问分辨率时填进 <c>confirm_component</c>）。
    /// **static**：点按钮在 DataBus 实例上，而手机那条询问可能落在 Onet 实例上。
    /// </summary>
    private static volatile string? _pendingAppCast;

    /// <summary>最近一条手机分辨率询问的**原文**（回包时照抄它的字段结构）。</summary>
    private static volatile string? _lastAskRaw;

    /// <summary>
    /// **一次点击投屏**：PC 直接主动发一条（不带 <c>component_name</c> 的）<c>rsp_odmf_key</c>。
    ///
    /// <para>手机端 <c>CastSceneManager.handleOdmfKeyReceived</c> 一收到 rsp 就无条件 <c>startCast</c>
    /// 并拨 <c>server_ip:7236</c> —— 整屏投屏一直是靠这句话起来的。之前我们只在手机
    /// 先发 <c>req_odmf_key</c> 后才回，等于**必须等用户在手机上点一下**；
    /// 这里反过来由 PC 起头，用户在本机点一次按钮就能上屏。</para>
    ///
    /// <para>[!] 只走 DataBus(46999) 这一条实例：853 会话的 sink 在那里，
    /// 两个实例各发一条会让手机把刚起来的采集释放掉（2026-11-22 12:31 实测）。</para>
    /// </summary>
    public async Task<bool> SendMirrorStartAsync()
    {
        var (stream, af) = TakeBusSink();
        if (stream is null || af is null)
        {
            _log.Warn("ONet", "[CAST] 一键投屏未发：DataBus 会话不可用（手机未连，或 10152/46999 被官方客户端占着）");
            return false;
        }

        if (Odmf is null)
        {
            _log.Warn("ONet", "[CAST] 一键投屏未发：ODMF(7236) 服务没有接线");
            return false;
        }

        try
        {
            var serverIp = stream.Socket.LocalEndPoint is IPEndPoint localEp
                ? localEp.Address.ToString()
                : (_peerIp ?? "0.0.0.0");

            // componentName 传 null ⇒ 不带 component_name ⇒ 整屏投屏（不是应用投屏）。
            var mirrorPeer = stream.Socket.RemoteEndPoint?.ToString() ?? _peerIp;
            var authInfoJson = Odmf.IssueAuthInfo(mirrorPeer);

            var payload = DataBusProtocol.BuildOdmfKeyResponsePayload(
                serverIp, Odmf.Port, authInfoJson);

            await PushCastTopicAsync(stream, af, payload, CancellationToken.None).ConfigureAwait(false);
            NoteUserCastStart();

            af.OdmfKeySends++;
            af.LastOdmfKeySentUtc = DateTime.UtcNow;

            _log.Info("ONet", $"[CAST] 一键投屏：已主动发 rsp_odmf_key（server_ip={serverIp} port={Odmf.Port}，"
                              + $"整屏），载荷 {payload.Length}B");
            return true;
        }
        catch (Exception ex)
        {
            _log.Exception("ONet", ex, "[CAST] 一键投屏：主动发 rsp_odmf_key 失败");
            return false;
        }
    }

    /// <summary>
    /// 给手机补一条 <c>cast_ability_sync / process_cast_conflict</c> ⇒ 手机端
    /// <c>handleProcessConflict</c> → <c>stopAllMirror()</c>，**真正销毁投屏场景**。
    /// 报文与依据见 <see cref="DataBusProtocol.BuildProcessConflictPayload"/>。
    ///
    /// <para>两个调用点：① 本轮明确不投屏却还收到 <c>req_odmf_key</c>（手机停在「投屏中 / 等 key」）；
    /// ② 投屏收尾末尾。**正在投屏（有存活配对连接）时绝不发** —— 那会掐掉用户那场。</para>
    /// </summary>
    /// <param name="reason">只进日志。</param>
    public async Task<bool> SendCastForceStopAsync(string reason, bool regardlessOfEnv = false)
    {
        if (ForceStopOnReject == 0 && !regardlessOfEnv)
        {
            return false;
        }

        // [!] 2026-11-19 实测：手机在「投屏中 / 等 key」的残留态里每 ~10s 重发一次
        //   req_odmf_key，我们每一条都回 process_cast_conflict ⇒ 一轮里发了 214 条。
        //   这等于持续告诉手机「投屏冲突、清场」，把手机自己的场景生命周期搅乱
        //   （剪贴板场景也在同一个 ICDF 场景管理器里）。改成本轮最多 30s 发一条。
        if ((DateTime.UtcNow - _lastForceStopUtc).TotalSeconds < 30)
        {
            _log.Info("ONet", $"手机仍在要投屏（{reason}），但 30s 内已发过 process_cast_conflict —— 不重复发");
            return false;
        }

        var (stream, af) = TakeBusSink();
        if (stream is null || af is null)
        {
            _log.Info("ONet", $"想让手机销毁投屏场景（{reason}），但没有可用的 DataBus 通道 —— 跳过");
            return false;
        }

        try
        {
            await PushCastTopicAsync(stream, af, DataBusProtocol.BuildProcessConflictPayload(),
                CancellationToken.None).ConfigureAwait(false);
            _lastForceStopUtc = DateTime.UtcNow;

            _log.Info("ONet", $"[RESET] 已发 process_cast_conflict（{reason}）—— 手机 "
                              + "handleProcessConflict → stopAllMirror()，把「投屏中 / 等 key」的残留场景销毁；"
                              + "此后用户点投屏才会重新发 ≥2000B 的 phone_start_mirror");
            return true;
        }
        catch (Exception ex)
        {
            _log.Exception("ONet", ex, $"发 process_cast_conflict 失败（{reason}）");
            return false;
        }
    }

    /// <summary>
    /// 让手机把声音改送到 PC（投屏时 PC 才有声音）。
    ///
    /// <para>[!] 「没声音」不是解码问题，是**我们从来没发过这条命令**（2026-11-06 15:3x 定案）。
    /// 手机 <c>CastSceneManager.handleReceiveData</c> 的 <c>case "pc_vdc_audio_event"</c> →
    /// <c>switchAudio(value)</c>，只有它会把 <c>audioOutputPath</c> 通过
    /// <c>HeyCastSdkWrapper.setParameters(type=101)</c> 真正下发给 SDK。
    /// 没有它，SDK 开镜时用的是本地缓存的默认路径，answer 里音频段回 <c>a=inactive</c>
    /// （15:31:23 实测）⇒ 手机一个音频包都不发。</para>
    ///
    /// <para>返回 false＝当前没有可用的 DataBus 通道（不在投屏/未连接），直接跳过。</para>
    /// </summary>
    public async Task<bool> SendAudioOutputToPcAsync(string reason)
    {
        if (CastAudioSwitch == 0)
        {
            return false;
        }

        var (stream, af) = TakeBusSink();
        if (stream is null || af is null)
        {
            _log.Debug("ONet", $"想让手机把声音送到 PC（{reason}），但没有可用的 DataBus 通道 —— 跳过");
            return false;
        }

        try
        {
            await PushCastTopicAsync(stream, af, DataBusProtocol.BuildAudioOutputToPcPayload(),
                CancellationToken.None).ConfigureAwait(false);

            _log.Info("ONet", $"[AUDIO] 已发 pc_vdc_audio_event / pc_audio_output（{reason}）—— "
                              + "手机 switchAudio → setParameters(audioOutputPath=0) 把声音改送 PC；"
                              + "此后 answer 的音频段应从 inactive 变成 sendonly、PC 侧才开始收 Opus 包");
            return true;
        }
        catch (Exception ex)
        {
            _log.Exception("ONet", ex, $"发 pc_vdc_audio_event 失败（{reason}）");
            return false;
        }
    }

    /// <summary>
    /// rsp_odmf_key 发出后，按时间差补两次“切音频到 PC”。
    ///
    /// <para>为什么是延迟发而不是当场发：手机要**先**收到 rsp 才会 <c>startCast</c>，
    /// SDK 起来了 <c>setParameters</c> 才有作用对象（15:31 实测 rsp → 7236 连上约 340ms，
    /// offer 在 1.3s 后才发）。所以 400ms 那次赶在我们发 offer 之前落地，
    /// SDK 建 PeerConnection 时音频就是“要发”的状态；2.5s 那次兜住“第一次被忽略”。</para>
    /// </summary>
    private void ScheduleAudioOutputSwitch(string peer)
    {
        if (CastAudioSwitch == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400).ConfigureAwait(false);
                await SendAudioOutputToPcAsync($"rsp 后 400ms（{peer}）").ConfigureAwait(false);

                await Task.Delay(2100).ConfigureAwait(false);

                // 第二次只在「一个音频包都还没收到」时才发：
                //   已经收到就说明音频通了，再 setParameters 反而可能触发一次重新协商，
                //   把正在跑的媒体面搅一遍（视频已经在正常出画面，别拿它冒险）。
                var received = Odmf?.MediaAudioPacketCount ?? 0;
                if (received > 0)
                {
                    _log.Info("ONet", $"[AUDIO] 已收到 {received} 个 Opus 包 —— 音频链路通了，"
                                      + "不再补发 pc_vdc_audio_event");
                    return;
                }

                await SendAudioOutputToPcAsync($"rsp 后 2.5s：仍未收到任何音频包，再补一次（{peer}）")
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Debug("ONet", $"补发音频输出切换失败：{ex.Message}");
            }
        });
    }

    /// <summary>
    /// 「手机想恢复上一次投屏，但我们这侧没有用户点投屏」时，**只压制不回 rsp**。
    ///
    /// <para>[!] 2026-11-03 22:1x 起**没有调用点**了：协议层不再压制 rsp（门① 已删，压制会变成
    /// 协议级死锁）。方法保留是为了留住下面这条真机结论，以及万一需要临时诊断压制行为。</para>
    ///
    /// <para>为什么**也不能**补 <c>screen_cast_disconnect</c>（2026-11-03 15:57 真机推翻 13:58 的结论）：
    /// 手机端处理这条的落点是 <c>CastSceneImpl.handleCastDisconnectEvent</c>，而它内部
    /// <c>stopMediaAudio()</c> 第一件事就是发 <c>ACTION_MAIN / CATEGORY_HOME</c> 意图
    /// —— **手机被切到桌面**。当时加它是为了「让手机退出『投屏中』、能锁屏」，但那条状态
    /// 同时也正是「手机认为自己还在投屏」，于是形成「静默连接 → 我们发拒绝 → 手机跳桌面」。
    /// 详见 <c>docs/分析-静默连接手机回桌面-2026-11-03.md</c>。</para>
    ///
    /// <para>诊断用途可用 <c>OHELPER_DECLINE_CAST_DISCONNECT=1</c> 打开旧行为（会在限频 30s 内补发）。</para>
    /// </summary>
    private async Task DeclineRestoredCastAsync(string peer, AfSession? af)
    {
        // [!!!] 默认路径：只记一条日志，**一个字节都不发**。
        //   用户在手机上正常用它，不该因为我们「想帮它复位」而被踢回桌面。
        if (!DeclineSendsCastDisconnect)
        {
            var tick = DateTime.UtcNow.Ticks;
            var prev = Interlocked.Read(ref _lastDeclineDisconnectTicksUtc);
            if (prev != 0 && tick - prev < TimeSpan.FromSeconds(30).Ticks)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _lastDeclineDisconnectTicksUtc, tick, prev) != prev)
            {
                return;
            }

            _log.Info("ONet", $"本轮不接恢复投屏（{peer}）—— 只压制不回 rsp，也不发 screen_cast_disconnect"
                              + "（手机收到它会按「投屏结束」收尾，直接切到桌面）；"
                              + "用户在手机上重新点「投屏」会连新的 10152，投屏照常");
            return;
        }

        // [!!!] 正在投屏时**绝不能**发：这条帧是从「被压制的请求」上来的，
        //   但同一长度区间里还有别的同层 payload；万一当前 7236 会话活着，一条
        //   screen_cast_disconnect 就会把用户正在看的画面掐掉。
        if (Odmf is not null && Odmf.HasLivePairedSession)
        {
            _log.Info("ONet", $"跳过「拒绝恢复投屏」（{peer}）：本机还有活着的 7236 投屏会话，不能补 disconnect");
            return;
        }

        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastDeclineDisconnectTicksUtc);
        if (last != 0 && now - last < TimeSpan.FromSeconds(30).Ticks)
        {
            return;
        }

        // 抢到时间戳的那个调用才发，避免同一批递增大帧并发进来各发一遍。
        if (Interlocked.CompareExchange(ref _lastDeclineDisconnectTicksUtc, now, last) != last)
        {
            return;
        }

        // [*] DataBus 基线（topic_sync ×N + cast_ability_sync）还没发完时**不能插队**：
        //   手机端正按顺序建订阅，中间塞一条 Oplus_Cast 的收尾帧大概率被丢。
        //   13:58 实测基线耗时 ~510ms（15.858 首个大帧 → 16.371 基线落地），这里最多等 3s。
        if (af is not null)
        {
            for (var i = 0; i < 30 && !af.DataBusPublished; i++)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }
        }

        // 等基线这段时间里用户可能真的点了一次投屏 —— 那就绝对不能再发收尾。
        if (Odmf is not null && Odmf.HasLivePairedSession)
        {
            _log.Info("ONet", $"跳过「拒绝恢复投屏」（{peer}）：等待 DataBus 基线期间本轮投屏已开始");
            return;
        }

        _log.Info("ONet", $"本轮不接恢复投屏（{peer}）—— 补发 screen_cast_disconnect，"
                          + "让手机退出「投屏中」并停止每 10s 的大帧重试"
                          + "（用户在手机上点「投屏」会连新的 10152，投屏照常）");

        try
        {
            var ok = await SendCastDisconnectAsync("手机请求恢复上一次投屏，但本轮没有用户点投屏").ConfigureAwait(false);
            if (!ok)
            {
                _log.Warn("ONet", $"拒绝恢复投屏时 screen_cast_disconnect 没发出去（{peer}）—— "
                                  + "手机可能仍停在「投屏中」（表现：不能锁屏、每 10s 重试）");
            }
        }
        catch (Exception ex)
        {
            _log.Exception("ONet", ex, $"拒绝恢复投屏时补发 screen_cast_disconnect 失败（{peer}）");
        }
    }

    /// <summary>
    /// 拿当前可用的 DataBus 投递通道（<c>af.DataBusReady</c> 且还没断的那一对 stream/af）。
    /// 由 <see cref="SetBusSink"/> 在 853 进会话表时登记，连接收尾时注销。
    /// </summary>
    private (NetworkStream? Stream, AfSession? Af) TakeBusSink()
    {
        lock (_busSinkLock)
        {
            return (_busSinkStream, _busSinkAf);
        }
    }

    /// <summary>
    /// DataBus 通道已可用（手机接受了 853 agent 注册）。
    /// 剪贴板用它做「连接后补发一次」—— 用户经常是先复制、再连手机，只靠剪贴板事件会漏。
    /// 回调在工作线程，订阅方自己 marshal。
    /// </summary>
    public event EventHandler? DataBusReady;

    /// <summary>登记可用的 DataBus 投递通道（853 会话被手机接受后调用）。</summary>
    private void SetBusSink(NetworkStream stream, AfSession af)
    {
        lock (_busSinkLock)
        {
            _busSinkStream = stream;
            _busSinkAf = af;
        }

        // [!!] 必须打出来「是哪个实例登记的」：主通道(10152) 与 DataBus(46999) 是两个
        //   独立的 OnetChannel 对象，sink 是**实例字段**。剪贴板若去主通道取，永远是 null
        //   （2026-11-03 18:04 真机就栽在这里：44.109 登记成功、49.770 报「暂无会话」）。
        _log.Info("ONet", $"{ChannelTag} 投递通道已登记（{PeerOf(stream)}，本机端口 {Port}）"
                          + " —— 剪贴板 / 投屏收尾都从这条通道发");

        // 事件在锁外抛：订阅方（剪贴板）可能反过来发帧，别把锁带进去。
        try
        {
            DataBusReady?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _log.Debug("ONet", $"DataBusReady 订阅方抛异常：{ex.Message}");
        }
    }

    /// <summary>日志里区分「主通道 10152」与「DataBus 46999」——两个实例的 tag 都是 ONet，不说清分不出。</summary>
    private string ChannelTag => IsDataBusChannel ? "[DataBus]" : "[主通道]";

    private static string PeerOf(NetworkStream stream)
    {
        try
        {
            return stream.Socket.RemoteEndPoint?.ToString() ?? "?";
        }
        catch
        {
            return "?";
        }
    }

    /// <summary>注销投递通道。**必须传自己的 af**，否则会把别人的新会话误清。</summary>
    private void ClearBusSink(AfSession af)
    {
        lock (_busSinkLock)
        {
            if (ReferenceEquals(_busSinkAf, af))
            {
                _busSinkStream = null;
                _busSinkAf = null;
            }
        }
    }

    /// <summary>登记 DataBus(46999) 连接本身的写流（连接建立 + 服务注册之后，不需要 853 成功）。</summary>
    private void SetFileStream(NetworkStream stream)
    {
        lock (_fileStreamLock)
        {
            _fileStream = stream;
        }

        _log.Info("ONet", $"{ChannelTag} 文件通道已挂上（{PeerOf(stream)}，本机端口 {Port}）"
                          + " —— file.* 直接写这条 TCP，不再等 853 会话");

        // 事件在锁外抛：订阅方（文件页）会立刻发 init.capability.sync，别把锁带进去。
        try
        {
            FileChannelReady?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _log.Debug("ONet", $"FileChannelReady 订阅方抛异常：{ex.Message}");
        }
    }

    /// <summary>DataBus 的文件通道刚就绪（文件页据此自动拉一次菜单/目录）。</summary>
    public event EventHandler? FileChannelReady;

    /// <summary>
    /// 手机是否已确认 <c>app:oshare.win.agent</c>（WinChannelService）会话。
    /// 官方 抓包 #954 之后才发 <c>init.capability.sync</c>（#957），文件 API 用它当前置条件。
    /// </summary>
    public bool WinChannelReady { get; private set; }

    /// <summary>注销文件流。同样必须传自己的流，避免清掉新连接的。</summary>
    private void ClearFileStream(NetworkStream stream)
    {
        lock (_fileStreamLock)
        {
            if (ReferenceEquals(_fileStream, stream))
            {
                _fileStream = null;
                WinChannelReady = false;
            }
        }
    }

    /// <summary>DataBus 这条连接是否还活着（文件 API 的会话判据）。</summary>
    public bool HasDataBusStream
    {
        get
        {
            lock (_fileStreamLock)
            {
                if (_fileStream is null)
                {
                    return false;
                }

                if (IsSinkAlive(_fileStream))
                {
                    return true;
                }

                _fileStream = null;
                return false;
            }
        }
    }

    /// <summary>
    /// 取文件 API 的写流：优先 853 登记的那一对，没有就用 DataBus 连接本身。
    /// </summary>
    private (NetworkStream? Stream, AfSession? Af) TakeFileSink()
    {
        var (sinkStream, sinkAf) = TakeBusSink();
        if (sinkStream is not null)
        {
            if (IsSinkAlive(sinkStream))
            {
                return (sinkStream, sinkAf);
            }

            // 手机走掉了但没收到 FIN（拔线/切网最常见）：socket 还挂着，写进去不报错也没人回，
            // 文件 API 只能白等到超时（#422）。这里先验活，死了就清掉，让调用方立刻得到
            // 「会话未就绪」，界面上也不会出现等半天才弹「等响应超时」。
            _log.Warn("ONet", $"{ChannelTag} 文件通道的对端已断开（{PeerOf(sinkStream)}），清掉登记");
            if (sinkAf is not null)
            {
                ClearBusSink(sinkAf);
            }
        }

        lock (_fileStreamLock)
        {
            if (_fileStream is null)
            {
                return (null, null);
            }

            if (IsSinkAlive(_fileStream))
            {
                return (_fileStream, null);
            }

            _log.Warn("ONet", $"{ChannelTag} DataBus 连接已断开（{PeerOf(_fileStream)}），清掉文件流");
            _fileStream = null;
            return (null, null);
        }
    }

    /// <summary>
    /// 写流是否还连着一个活对端。用 <c>Poll(0)</c> 判：可读且 0 字节 = 对端已关闭；
    /// 有待读数据时仍然算活（读线程会处理）。任何异常（流已 Dispose）都按死连接处理。
    /// </summary>
    private static bool IsSinkAlive(NetworkStream stream)
    {
        try
        {
            var socket = stream.Socket;
            if (!socket.Connected)
            {
                return false;
            }

            return !(socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// <c>req_odmf_key</c> 的**唯一可用判据**：帧体长度。
    /// </summary>
    /// <remarks>
    /// 手机的 <c>req_odmf_key</c> 走的是加密 DBS 上行（`payloadKind=0x04`），原文读不出，
    /// 但长度是稳定的：
    /// <list type="bullet">
    ///   <item>官方抓包（帧 #6793）：帧 915B ⇒ 体 **913B**；</item>
    ///   <item>我方 2026-10-30 22:48 抓包：同一形状、同样 915B；</item>
    ///   <item>同一条连接上其它上行：438 / 462 / 477 / 568B（心跳、capex、agent 注册）。</item>
    /// </list>
    /// 依据见 <c>docs/投屏-下一步-重连抖动与投屏断点-2026-10-30.md</c> §8.8。
    /// 阈值取 800B（离 913 留 113B 余量，离 568 留 232B），可用
    /// <c>OHELPER_REQ_ODMF_MIN_BYTES</c> 覆盖 —— 换机型后若长度变了，先看日志里的实际长度。
    /// </remarks>
    private const int DefaultOdmfKeyRequestMinBytes = 800;

    private static readonly int OdmfKeyRequestMinBytes = ReadOdmfKeyRequestMinBytes();

    private static int ReadOdmfKeyRequestMinBytes()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("OHELPER_REQ_ODMF_MIN_BYTES"), out var value)
            && value >= 64 && value <= 60000)
        {
            return value;
        }

        return DefaultOdmfKeyRequestMinBytes;
    }

    private static bool LooksLikeOdmfKeyRequest(int bodyLength) => bodyLength >= OdmfKeyRequestMinBytes;

    /// <summary>
    /// 给「600~800B 的上行噪声」补一句身份注解（**纯日志用，不参与任何判断**）。
    ///
    /// <para>[!!!] 2026-11-06 14:0x 实证：590~640B 那批**根本不是投屏请求**，而是手机在回我们的
    /// <c>cast_ability_sync</c>。链路（反编译 + 真机双侧对齐）：</para>
    /// <code>
    /// PC 每 10s 重推 topic_sync + 全部 key/value + cast_ability_sync ×3
    ///   -> 手机 CastSceneManager.handleSyncData()
    ///        若 TextUtils.isEmpty(castSync.getCastComponent())  ⇒ 我们发的就是空 component
    ///        -> CastMessageManager.sendCastParameters(castSync)
    ///        -> publish Oplus_Cast / cast_ability_sync / msg_cmd = "phone_supportodmf_screenresolution"
    ///            body = { app_in_white_list, phone_support_odmf, phone_screen_resolution,
    ///                     confirm_component, phone_is_fold_device, cast_scene_quality,
    ///                     notify_key, has_conflict }
    /// </code>
    ///
    /// <para>**因果方向是「我们推 → 它回」**，不是手机自己有 10s 定时器。时序实证两次独立连接：
    /// 基线完成 12:30:39.971 → 首条 622B 12:30:39.995（**+24ms**）；
    /// 13:48:51.116 → 609B 13:48:51.153（**+37ms**）。停掉重推它就不来。</para>
    ///
    /// <para>所以它和「投屏信号」长得像只是因为**同属一个协议族**（同 topic、同 key
    /// <c>cast_ability_sync</c>、同 JSON 信封），区别只在密文里的 <c>msg_cmd</c> 字段。
    /// 不用解密也能定性：靠「触发条件 + 时序 + 手机侧 <c>publish mac msg</c> 明文日志」三者对齐，
    /// 而且它永远 &lt; 800B，进不了任何投屏判据（真请求是 ≥2000B）。</para>
    /// </summary>
    private static string DescribeUplinkNoise(int length)
    {
        if (length >= 590 && length <= 640)
        {
            return "＝手机回我们 cast_ability_sync 的参数推送（msg_cmd=phone_supportodmf_screenresolution），"
                 + "**与投屏意图无关**：我们每 10s 重推基线它就回一条（实测基线落地后 24~37ms 出首条）";
        }

        return "";
    }

    /// <summary>
    /// 一段**已解出**的上行明文「到底是什么」的一句话说明，只用于日志措辞（不参与任何判定）。
    /// </summary>
    /// <remarks>
    /// 依据 2026-11-21 全量解密取证（<c>docs\分析-AF上行全量解密与req_odmf_key证伪-2026-11-21.md</c>）：
    /// 8376 条上行 0 失败，其中
    /// <list type="bullet">
    /// <item><c>msg_topic_sync</c> = DBS 主题订阅/发布表（2.2~2.9KB 那批「大帧」），与投屏无关；</item>
    /// <item><c>cast_ability_sync</c> = 手机能力/分辨率推送（913B/907B/554B 一族），与投屏意图无关；</item>
    /// <item><c>req_odmf_key</c> 在全部明文里出现 <b>0</b> 次 —— 手机从不用这个 key 跟我们说话。</item>
    /// </list>
    /// 所以长度判据命中时，必须在日志里附一句内容，否则下一次又会按帧长认错功能。
    /// </remarks>
    private static string DescribeDecryptedContent(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        if (text.Contains("msg_topic_sync", StringComparison.Ordinal))
        {
            return "（内容：msg_topic_sync = DBS 主题订阅/发布表，不是投屏请求）";
        }

        if (text.Contains("cast_ability_sync", StringComparison.Ordinal))
        {
            // 转义层数不定（msg_body 里还有 \\" ），所以直接按已知 msg_cmd 名字匹配，不去解析 JSON。
            foreach (var cmd in new[]
                     {
                         "phone_supportodmf_screenresolution", "screen_record_authorize", "accept_pc_control",
                         "pc_vdc_audio_event", "deviceInfo", "navigationbar_state", "resolution",
                         "security_cover_state",
                     })
            {
                if (text.Contains(cmd, StringComparison.Ordinal))
                {
                    return $"（内容：cast_ability_sync / msg_cmd={cmd}，是能力推送不是投屏请求）";
                }
            }

            return "（内容：cast_ability_sync，是能力推送不是投屏请求）";
        }

        if (text.Contains("HeySynergy_Notification", StringComparison.Ordinal))
        {
            return "（内容：手机通知快照）";
        }

        return "";
    }

    /// <summary>
    /// 「重放」判定窗口：DataBus 会话建立后的这段时间内到达的**大帧** <c>req_odmf_key</c>，
    /// 一律当成「手机在恢复上一场投屏」，不是用户点投屏。
    /// </summary>
    /// <remarks>
    /// <para>依据（2026-11-05 真机三次复现，18:50 那次最干净）：
    /// <c>39.302</c> 手机确认 853 → <c>39.356</c> 2705B 大帧（**54ms**）→ 39.385/39.388/39.402/39.408
    /// 四条 2823/2823/2878/2934B，全部挤在 55ms 内、长度按 +55~59B 递增 = 同一批积压消息一次性 flush。
    /// 用户不可能在 50ms 里解锁手机、点投屏。</para>
    /// <para>实测散布：54ms / 80ms / 3.2s（冷启动头几秒 CPU 抖时最晚）。默认窗口取 5s —— 用户不可能
    /// 在「PC 刚连上」的 5 秒内解锁手机、进投屏入口、点一下；窗口外的大帧一律当真请求正常回 7236
    /// （宁可漏挡一次，也不要挡死用户真正的操作）。</para>
    /// <para><c>OHELPER_REPLAY_WINDOW_MS</c> 可覆盖（200~30000）。</para>
    /// </remarks>
    private static readonly int ReplayWindowMs = ReadEnvInt("OHELPER_REPLAY_WINDOW_MS", 5000, 200, 30000);

    /// <summary>
    /// 是否启用「重放软拒绝」（**默认关**，<c>OHELPER_REPLAY_REJECT=1</c> 才开）。
    /// </summary>
    /// <remarks>
    /// <para>[!!!] 2026-11-05 20:10 **退役为默认关闭**。它是靠时间窗猜意图：
    /// 「DataBus 就绪后 5s 内的大帧一定是手机在恢复上一场投屏」。这个前提在真机上不成立 ——
    /// 用户关窗后 25 秒、手机重连 DataBus 时正好点投屏，那条大帧会被判成重放、回 <c>port=-1</c>，
    /// 表现就是「连接成功后 1 分钟投不了屏，之后又正常了」（用户 2026-11-05 20:05 实测，
    /// 日志 20:05:40 软拒绝 ×1 → 直到 20:07:39 才投上，中间 2 分钟点不动）。</para>
    ///
    /// <para>真正的解法是根因级的：投屏结束时把 DataBus 链路**真的断掉**
    /// （<see cref="DropPeerConnections"/>，见 <c>AppServices.FinishCastLinkAsync</c>）——
    /// 手机据此回收整场 cast scene，此后根本不存在「重放」，也就不需要靠时间窗去猜。</para>
    ///
    /// <para>保留开关只为回退对比：万一某个机型断链后仍重放，可以把它打开当兜底。</para>
    /// </remarks>
    private static readonly bool ReplayRejectEnabled = ReadEnvInt("OHELPER_REPLAY_REJECT", 0, 0, 1) != 0;

    /// <summary>
    /// 这条 <c>req_odmf_key</c> 是不是「手机在恢复上一场投屏」——判据只有时间：
    /// **DataBus 会话建立后的头几秒内到达的任何 req 都算重放**（大帧、小帧一样）。
    /// </summary>
    /// <remarks>
    /// 之所以不按帧长区分：手机上「恢复上一场投屏」是把积压的请求一次性 flush 下来，
    /// 大帧（2705~2934B）是首条，紧接着可能还有降级的小帧；两者都只可能来自同一个原因 ——
    /// 用户不可能在「PC 刚连上」的几秒内解锁手机、进投屏入口、点一下。
    /// 窗口外的请求一律按真请求处理（见 <see cref="ReplayWindowMs"/>）。
    /// </remarks>
    private static bool LooksLikeReplayRequest(AfSession af, int bodyLength)
    {
        if (!ReplayRejectEnabled)
        {
            return false;
        }

        // 只判**大帧**：重放的首条一定是用户点投屏那种形状（实测 2305/2364/2478/2534B，
        // 步长 +55~59B）。小帧（907~913B）是「等 key」循环里的周期保活，走门④ 直接压制，
        // 不需要软拒绝这条通道 —— 让它进这里只会多打一条误导性的 [REPLAY] 日志。
        if (bodyLength < OdmfKeyResponseMinBytes)
        {
            return false;
        }

        if (af.DataBusReadyUtc == DateTime.MinValue)
        {
            return false;      // 还没建过 DataBus：没有锚点，不猜
        }

        // 一批重放实测 5 条（2705/2823/2823/2878/2934B），留到 8 条：整批都能挡住，
        // 又有硬上限 —— 真出现「窗口内连发十几条」的异常，宁可放行一次也不要无限拒。
        if (af.ReplayRejects >= 8)
        {
            return false;
        }

        return DateTime.UtcNow - af.DataBusReadyUtc <= TimeSpan.FromMilliseconds(ReplayWindowMs);
    }

    /// <summary>
    /// 「大帧 / 小帧」的分界线。<c>&gt;=</c> 此值 = 用户点投屏的真请求（2305~2816B），
    /// <c>&lt;</c> 此值 = 手机 cast 场景活着的 10s 周期保活（907~913B）。
    /// 门④ 只放行大帧，小帧一律不回 <c>rsp_odmf_key</c>（2026-11-05 定案，见门④ 注释）。
    /// <c>OHELPER_REQ_ODMF_RSP_MIN_BYTES</c> 覆盖。
    /// </summary>
    private const int DefaultOdmfKeyResponseMinBytes = 2000;

    private static readonly int OdmfKeyResponseMinBytes = ReadEnvInt("OHELPER_REQ_ODMF_RSP_MIN_BYTES", DefaultOdmfKeyResponseMinBytes, 64, 60000);

    /// <summary>
    /// 「静默证明」阈值（毫秒）：软拒绝之后要静默多久，才认定手机**接受了** <c>port=-1</c>。
    ///
    /// <para>[!!!] 必须**严格大于**手机等 key 的重试周期。11-05 22:54 实测：手机拿不到应答时
    /// 每 <b>10.01s / 10.00s</b> 发一条 913B 保活。若阈值 ≤ 10s，手机每次重试都会满足
    /// 「间隔 ≥ 阈值」而被误判成用户点击 ⇒ 退化成「连接后自动投屏」。</para>
    ///
    /// <para>[!] **默认关闭（0）**。2026-11-06 13:28:50.605 实测它误放过一次：
    /// 手机自己那场投屏在 13:28:41.678 释放了采集源（`Release VirtualDisplay`），
    /// 于是重试静默了 30s，这条判据就把「手机崩溃后的重连重试」判成了「用户点了投屏」，
    /// 放行后手机在 50.681 新建的采集 1.3s 又被释放（`isScreenCast occur error`），
    /// 用户看到的还是黑屏。**它是「时间形状」而不是「用户意图」** —— 和历史上那些
    /// 大小帧门/时间窗补丁同一类，所以退成排查开关。真正的意图判据是下面那条
    /// 「大帧 + 孤立」（用户点投屏只发一条 ≥2KB）。</para>
    ///
    /// <para>env <c>OHELPER_QUIET_PROOF_MS</c> 覆盖；<c>&gt;0</c> 才启用。</para>
    private static readonly int QuietProofMs = ReadEnvInt("OHELPER_QUIET_PROOF_MS", 0, 0, 600000);

    /// <summary>
    /// 是否在「本轮明确不投屏」时给手机补一条 <c>process_cast_conflict</c>，让它
    /// <c>stopAllMirror()</c> 把残留的投屏场景销毁（默认 <b>1 = 开</b>）。
    ///
    /// <para>[!] 为什么必须有这一步（2026-11-06 13:49 实证）：我们拒答之后，手机并不会退出
    /// 「投屏中」，而是每 10s 发一条 913B 的 <c>req_odmf_key</c> 在等 key。这个状态下
    /// 用户再点投屏，手机 UI 认为「已在投屏」⇒ **一个字节都不发**（13:49:13 与
    /// 12:32:12.680 两次都是「用户手点、PC 侧零新帧」），于是「大帧+孤立」判据永远等不到输入。
    /// 把手机打回空闲后，点击会重新走 <c>MacDetailFragment.requestStartMirror</c> →
    /// <c>phone_start_mirror</c>（2.4~2.9KB）⇒ 判据恢复有效（13:28:19 / 13:49:46 实证）。</para>
    ///
    /// <para>env <c>OHELPER_FORCE_STOP=0</c> 关闭（只做观测，回到 11-06 12:0x 的行为）。</para>
    /// </summary>
    // [!!!] 2026-11-20 默认**不再**「拒答即清场」。官方流程里拒答不该发生（钥匙无条件给），
    //   而 process_cast_conflict 会让手机 stopAllMirror()、把用户刚点的投屏踢掉。
    //   需要复位手机残留场景时才手动置 OHELPER_FORCE_STOP=1。
    private static readonly int ForceStopOnReject = ReadEnvInt("OHELPER_FORCE_STOP", 0, 0, 1);

    /// <summary>
    /// 手机自己结束投屏后，到这个时刻之前一律不应答它再来要 key（见 MaybeResendOdmfKeyAsync 里那段）。
    /// </summary>
    private static DateTime _suppressCastAnswersUntilUtc = DateTime.MinValue;

    /// <summary>
    /// 记一次「手机端自己结束了投屏」，此后的 <paramref name="duration"/> 内不再回应答请求。
    /// 只挡来自手机的重试，不影响本机「开始投屏」按钮（那条走 ManualCastPending）。
    /// </summary>
    public void SuppressCastAnswers(TimeSpan duration)
    {
        _suppressCastAnswersUntilUtc = DateTime.UtcNow.Add(duration);
        _log.Info("ONet", $"[SUPPRESS] 手机端结束投屏 —— 接下来 {(int)duration.TotalSeconds}s 内不再应答 req_odmf_key");
    }

    /// <summary>
    /// true = 手机有请求就回 rsp（旧行为）；false（默认）= 只对用户动作应答，见 MaybeResendOdmfKeyAsync 里的说明。
    /// </summary>
    private static readonly bool AnswerAuto =
        string.Equals(Environment.GetEnvironmentVariable("OHELPER_CAST_ANSWER"), "auto", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// [x] 已废弃（2026-11-20 21:50）：曾经打算用「连接后 3s 内不回应」去遮「连上即投屏」，
    /// 但那是症状不是原因 —— 真正的原因是上一场收尾没让手机走到 onAllCastStopped。
    /// 保留这个开关只为对照实验，默认 0 = 关闭。
    /// </summary>
    private static readonly int AskGuardMs = ReadEnvInt("OHELPER_ASK_GUARD_MS", 0, 0, 60000);

    /// <summary>
    /// 是否在 rsp_odmf_key 之后补发 <c>pc_vdc_audio_event / pc_audio_output</c>（把声音切到 PC）。
    ///
    /// <para>与 <c>OdmfServer</c> 的 offer 音频开关共用同一个 env <c>OHELPER_CAST_AUDIO</c>：
    /// 两边必须**同开同关** —— 只开 offer 不开这条＝手机回 <c>a=inactive</c>（15:31:23 实测）；
    /// 只开这条不开 offer＝手机肯发但 PC 没有 m=audio 收不到。设 <c>0</c> 一起回到旧行为。</para>
    /// </summary>
    private static readonly int CastAudioSwitch = ReadEnvInt("OHELPER_CAST_AUDIO", 1, 0, 1);

    /// <summary>
    /// 「清场窗口」（毫秒）：**新连接建立后**这段时间内，一律不应答 <c>req_odmf_key</c> ——
    /// 不发真 7236，也不发 <c>port=-1</c>，一个字都不回。
    ///
    /// <para>[!!!] 为什么必须「什么都不发」（2026-11-06 12:45 真机实证）：
    /// 回 <c>port=-1</c> 之后手机每 10s 一条 622B→609B 连续重试了 <b>18 分钟没停</b>，
    /// 用户点投屏也不产生任何新帧。源码解释：<c>CastSceneManager.handleReceiveData</c>
    /// 在判 <c>handleOdmfKeyReceived()</c> **之前**就执行了
    /// <c>getCastAction().activeBeforeCastActions()</c>，投屏场景已被拉起；
    /// <c>port=-1</c> 只跳过 <c>startCast()</c>，场景不销毁
    /// （<c>CastSceneImpl.handleCastDisconnectEvent:612</c> 也只置标志 + 停音频）。
    /// ⇒ 手机卡在「投屏中」中间态，用户再点投屏，UI 认为已在投屏，不再发请求。</para>
    ///
    /// <para>只有**完全不应答**才能让手机走完 <c>CastWrapper:330</c> 的超时失败
    /// （<c>screen_cast_connection_failed</c>），场景结束时 publisher 队列一并清空。
    /// 窗口结束后手机不再有「等 key」重试，此后出现的请求才真的是用户点的。</para>
    ///
    /// <para>[!] 2026-11-06 13:5x 缩短 20s → 8s：窗口不再承担「等手机自己超时」的责任 ——
    /// 基线落地时我们已经主动发 <c>process_cast_conflict</c>（→ <c>stopAllMirror()</c>）
    /// 把它打回空闲了（见 DataBus 推送末段）。窗口现在只需覆盖「清场到达前那一波重放」：
    /// 手机重连后 1~2s 内就把上一场的请求 flush 出来（13:48:50 实测三条 2226/2281/2331B），
    /// 而 913B 重试永远够不到 ≥2000B 的大帧门槛 ⇒ 8s 足够，且用户点投屏不用白等 12s。
    /// env <c>OHELPER_QUIET_WINDOW_MS</c> 覆盖；设 <c>0</c> = 关闭（仅用于对照）。</para>
    /// </summary>
    // [!!!] 2026-11-20 官方时序下「清场窗口」不再需要：钥匙可以随时给，手机只会缓存。
    //   默认 0（关闭）；留变量只为对照实验。
    private static readonly int QuietWindowMs = ReadEnvInt("OHELPER_QUIET_WINDOW_MS", 0, 0, 600000);

    /// <summary>
    /// 「大帧 + 孤立」判据的最小间隔（毫秒）：一条 ≥2000B 的 <c>req_odmf_key</c> 距上一条请求
    /// 超过这个间隔，就认定是用户在手机上点了投屏。
    ///
    /// <para>下限卡在 2000ms 是因为连接期队列 flush 的实测极大间隔只有 64ms（22:54:38 那批），
    /// 留 30 倍余量仍不会误判；而上限不能太大，否则用户「连接后马上点」会被漏掉。
    /// env <c>OHELPER_USER_GESTURE_GAP_MS</c> 覆盖；设 <c>0</c> = 关闭该判据。</para>
    /// </summary>
    private static readonly int UserGestureGapMs = ReadEnvInt("OHELPER_USER_GESTURE_GAP_MS", 2000, 0, 600000);

    /// <summary>
    /// 「大帧 + 孤立」判据能不能**自己授予**投屏许可。默认 1，但已加四道前提（见
    /// <c>MaybeResendOdmfKeyAsync</c>）。<c>OHELPER_GESTURE_SELFLICENSE=0</c> 完全关掉：
    /// 此后手机点投屏只认 <c>phone_start_mirror</c> 解密与 PC 侧「开始投屏」按钮 ——
    /// 用于区分「自动投屏」到底是不是这条判据造成的对照实验。
    /// </summary>
    private static readonly bool GestureSelfLicenseEnabled =
        ReadEnvInt("OHELPER_GESTURE_SELFLICENSE", 1, 0, 1) != 0;

    /// <summary>
    /// 「非稳态长度帧＝用户动作」这条判据的开关。<c>0</c>（默认）= 只记日志、不据此放行。
    ///
    /// <para>[!] 为什么不默认开：稳态集合里还有每 ~2 分钟一对的 <c>378 / 460</c>，
    /// 它们在新连接的头一两分钟里只出现过 1 次，光看长度和它们「像用户动作」无法区分。
    /// 一旦默认开，用户什么都没做也可能每两分钟被推起一场投屏 —— 那正是用户最反感的
    /// 「自动投屏」。所以先让它只产生 <c>[UL] 非稳态上行帧</c> 日志：
    /// 用户在手机上点一次「开始投屏」，日志里就会出现那个此前从未出现过的长度，
    /// 拿到这个事实之后再把它写进判据，才是确定的而不是猜的。</para>
    /// </summary>
    private static readonly int UserEventLenEnabled = ReadEnvInt("OHELPER_USER_EVENT_LEN", 0, 0, 1);

    /// <summary>
    /// 同一长度出现到这么多次即视为「稳态心跳」，此后不再当用户动作。
    ///
    /// <para>本机稳态集合是 436 / 620 / 911 / 564（每 10s 各一条）+ 378 / 460（每 ~2 分钟一对），
    /// 25s 预热期内每种至少出现 2 次 ⇒ 预热结束时全部学成稳态。</para>
    /// </summary>
    private static readonly int SteadyLengthMinSeen = ReadEnvInt("OHELPER_STEADY_LEN_SEEN", 2, 1, 100);

    /// <summary>
    /// 判定「用户动作帧」要求距**上一条任意上行帧**的间隔（毫秒）。
    ///
    /// <para>稳态回声是**成簇**来的：一个 10s 周期里 4 条挤在 ~300ms 内、378/460 一对只隔 ~800ms；
    /// 而用户的一次操作只发一条，前后必然有秒级空档。env <c>OHELPER_USER_EVENT_GAP_MS</c> 覆盖。</para>
    /// </summary>
    private static readonly int UserEventGapMs = ReadEnvInt("OHELPER_USER_EVENT_GAP_MS", 1500, 0, 60000);

    /// <summary>
    /// 连接后多久才开始认「用户动作帧」（毫秒）。
    ///
    /// <para>稳态心跳的 4 条长度是**同一簇**到达的（实测 14:37:03.584 / .736 / .840 / .885，
    /// 300ms 内全到），所以第 2 簇（约 +10s）就能让每种长度都满足
    /// <see cref="SteadyLengthMinSeen"/>。取 12s = 1.2 个周期，留一点余量。
    /// env <c>OHELPER_USER_EVENT_WARMUP_MS</c> 覆盖。</summary>
    private static readonly int UserEventWarmupMs = ReadEnvInt("OHELPER_USER_EVENT_WARMUP_MS", 12000, 0, 600000);

    /// <summary>
    /// 记一条上行帧：更新长度直方图，并给出与上一条上行帧的间隔。
    /// </summary>
    /// <param name="af">会话。</param>
    /// <param name="length">帧长（字节）。</param>
    /// <param name="seen">该长度**含本次**已出现多少次。</param>
    /// <param name="gapMs">距上一条任意上行帧的毫秒数；首次为 <c>-1</c>。</param>
    private void NoteUplinkFrame(AfSession af, int length, out int seen, out double gapMs)
    {
        var now = DateTime.UtcNow;

        gapMs = af.LastUplinkAnyUtc == DateTime.MinValue
            ? -1
            : (now - af.LastUplinkAnyUtc).TotalMilliseconds;
        af.LastUplinkAnyUtc = now;

        lock (af.UplinkLengthSeen)
        {
            af.UplinkLengthSeen.TryGetValue(length, out var before);
            seen = before + 1;
            af.UplinkLengthSeen[length] = seen;

            // 第一次学成「稳态」时报一行：换机型 / 换固件后心跳长度会变，这行是唯一的观察窗。
            if (seen == SteadyLengthMinSeen)
            {
                _log.Info("ONet", $"[UL] 长度 {length}B 已学成稳态心跳（第 {seen} 次出现）—— "
                                  + "此后该长度不再当作「用户在手机上操作」");
            }
        }
    }

    /// <summary>
    /// 是不是「用户在手机上动了一下」的帧：**长度不在稳态集合里 + 孤立 + 已过预热期**。
    ///
    /// <para>[!!!] 这条判据的依据见 <see cref="AfSession.UplinkLengthSeen"/>。要点：
    /// 稳态心跳是「我们每 10s 重推基线」的回声，长度固定且成簇；用户的每一次操作
    /// （开始投屏 / 停止 / 切清晰度）都会带来一个新长度，而且只有孤立的一条。
    /// 旧判据要求 ≥2000B，而真正的「开始投屏」通知只有一百来字节 ⇒ 永远等不到。</para>
    ///
    /// <para>它**不是**长期许可：命中一次只补发一次 <c>rsp_odmf_key</c>（走 PC 按钮同一条
    /// 快速通道），后续心跳仍然被稳态集合挡住 ⇒ 不会退化成「连接后自动投屏」。</para>
    /// </summary>
    private bool IsUserEventFrame(AfSession af, int length, int seen, double gapMs, out string why)
    {
        why = string.Empty;

        if (UserEventLenEnabled == 0)
        {
            return false;
        }

        if (seen >= SteadyLengthMinSeen)
        {
            return false;                       // 已学成稳态心跳（含它自己第一次学时）
        }

        if (UserEventGapMs > 0 && gapMs >= 0 && gapMs < UserEventGapMs)
        {
            return false;                       // 成簇 = 回声，不是孤立的用户动作
        }

        if (!af.DataBusPublished || af.DataBusReadyUtc == DateTime.MinValue)
        {
            return false;                       // 基线没落地，放行也没用（手机还当 PC 不支持 ODMF）
        }

        var sinceReady = (DateTime.UtcNow - af.DataBusReadyUtc).TotalMilliseconds;
        if (sinceReady < UserEventWarmupMs)
        {
            return false;                       // 预热期内稳态长度还没学够，放过会误判成自动投屏
        }

        why = $"{length}B 第 {seen} 次出现（非稳态），距上一条上行 "
              + (gapMs < 0 ? "∞" : $"{gapMs / 1000.0:F1}s") + "（孤立）";
        af.LastUserEventUtc = DateTime.UtcNow;
        return true;
    }

    // [*] 曾经还有 RspSuppressSeconds(90)：关窗后只压制 90s 小帧。实测那等于「关窗 90 秒后投屏
    //   自己又弹出来」（手机的重试循环能持续几小时，见门④ 注释）。常量已删除。
    //   后来「用户停止之后还没应答过就压制」这个判据也删了 —— 它依赖进程内的 UserStopUtc，
    //   重启就归零，正是「重启后画面自己弹出来」的通道（2026-11-05 19:46:59 实证）。

    private static int ReadEnvInt(string name, int fallback, int min, int max)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable(name), out var value) && value >= min && value <= max)
        {
            return value;
        }

        return fallback;
    }

    /// <summary>
    /// 收到手机 <c>req_odmf_key</c> 后回 <c>rsp_odmf_key</c>。限 3 次、两次间隔 ≥3s：
    /// 手机没收到应答时会自己每 10s 重试一轮（§8.8.2），我们限次是为了别把它顶成刷屏。
    /// </summary>
    private async Task MaybeResendOdmfKeyAsync(NetworkStream stream, AfSession af, string peer, int bodyLength, CancellationToken ct)
    {
        if (Odmf is null || !Odmf.IsRunning)
        {
            return;      // 没起 7236：不要每帧都刷一条 Warn
        }

        // [!!!] PC 侧「开始投屏」= 唯一可靠的投屏意图输入（2026-11-05 21:4x 定案）。
        //   手机端用户在手机上点投屏，PC 侧看不到任何信号；手机没拿到 rsp 就转入 913B
        //   等 key 循环且不再重发大帧（三次真机死锁，见下面长注释）⇒ 在手机上再点也无解。
        //   这里直接走发送出口，**跳过**大小帧门 / 软拒绝 / 基线门 —— 那些门是为
        //   「防止连接后自动投屏」设计的，不该挡用户主动发起的这一轮。
        if (Interlocked.Exchange(ref _manualCastPending, 0) == 1)
        {
            af.RejectNextOdmfKey = false;   // 手动放行必须拿真 7236，别被 port=-1 软拒绝吃掉
            _log.Info("ONet", $"[CAST] PC 侧「开始投屏」：立即补发 rsp_odmf_key（{peer}，{bodyLength}B）"
                              + " —— 跳过大小帧门/软拒绝/基线门");

            var manualSent = await SendOdmfKeyAsync(stream, af, peer, ct).ConfigureAwait(false);
            if (!manualSent)
            {
                // 不重挂标志：7236 已有存活连接时重挂会导致下一帧又推一条 rsp，
                // 手机会释放采集源、把正在跑的整场投屏掐掉（12:31 实测）。
                _log.Warn("ONet", "[CAST] 本次补发被发送出口挡下（7236 已有存活连接 / PDID 未就绪 / 853 未确认）"
                                  + " —— 许可仍然有效，可再点一次「开始投屏」");
            }

            return;
        }

        // [x] 2026-11-20 21:50 —— 「连接后 3s 内不回应」这条时间窗护栏**已撤掉**。
        //
        //   理由（用户质询）：它挡的是症状，不是原因。手机之所以在连接后 0.27s 就灌
        //   五条 2.3KB，是因为上一场根本没被真正结束（见下方收尾补刀），
        //   修好收尾就不会再有这五条；用时间窗去遮，等于承认自己不知道原因。
        //   如果以后又看到「连上即投屏」，先查 `收尾没有生效` 那条 WARN，而不是加时间窗。


        // [!!!] 2026-11-20 22:2x —— 「只认用户动作」模式（默认开）。
        //
        //   事实：真机上手机**每次 DataBus 连上后 0.7~1.0s 内就会自己发一次投屏请求**，
        //   即使我们刚发过 process_cast_conflict 清场、重启程序也一样（20:38 那一轮实证）。
        //   三段抓包（手机发起/电脑发起/手机发起后 X 窗口）里 PC 侧报文完全一致，
        //   说明"连上就投屏"不是我们发错报文，而是我们**应答了手机自动发来的那条请求**。
        //
        //   所以默认改成：连接后**一律不应答**，只在这两种情况下给钥匙 ——
        //     ① 用户在本机点了「开始投屏」（ManualCastPending，见方法开头那段）
        //     ② 手机真的发来 phone_start_mirror（用户点了手机上的投屏）并通过了上面的判据
        //
        //   要退回"有请求就应答"的旧行为：OHELPER_CAST_ANSWER=auto。
        // [!!!] 2026-11-20 21:0x —— 手机端**自己**结束投屏之后，60 秒内不再应答。
        //
        //   真机现象（用户：「我在手机上结束的还是会自动投第二次，连接没断过」）：
        //   手机点停止 → 它把媒体面掐掉 → 我们判「投屏结束」并关窗 →
        //   手机侧的场景重试循环紧接着又来要 key → 我们一答，**第二场立刻自己开起来**。
        //   这条请求 100% 不是用户动作（他刚按了停止），所以必须挡；
        //   CastEnded 里会调 SuppressCastAnswers(60s) 把窗口挂上。
        if (DateTime.UtcNow < _suppressCastAnswersUntilUtc)
        {
            _log.Info("ONet", $"手机来要 rsp_odmf_key（{peer}，{bodyLength}B）—— "
                              + $"{(int)(_suppressCastAnswersUntilUtc - DateTime.UtcNow).TotalSeconds}s 前手机刚结束投屏，"
                              + "本窗口内不应答（避免同一场被它自己重开第二遍）");
            return;
        }
        if (!AnswerAuto)
        {
            _log.Info("ONet", $"手机来要 rsp_odmf_key（{peer}，{bodyLength}B）—— "
                              + "OHELPER_CAST_ANSWER=manual：连接后不主动应答，等用户动作（本机按钮 / phone_start_mirror）");
            return;
        }
        // [!!!] 用户手势判据（2026-11-06）：大帧 + 孤立 ⇒ 手机端用户点了投屏。
        //   这是**不解密**就能拿到用户意图的形状判据，依据是实测的两种截然不同的节奏：
        //     · 连接期队列 flush —— 密集：22:54:38.411 → .475 → .478 → .515 → .545，
        //       五条大帧相邻间隔 30~64ms，整批 140ms 内发完；
        //     · 用户点一次投屏 —— 孤立：一次操作只发一条，距上一条请求必然 > 2s。
        //   手机「等 key」的周期保活是 907~913B，不是大帧，压根不参与这条判据，
        //   所以它不会退化成「连接后自动投屏」。
        //
        //   [!] 锚点必须是 LastUplinkReqUtc（每条上行都更新），不能用 LastRequestUtc
        //   （只有走到发送出口才更新）—— 否则前一条被基线门吃掉时，下一条大帧会被当成
        //   「首次」而误放行。首次（gap < 0）也不判：那时根本没有可比的上一条。
        {
            var gapMs = af.LastUplinkReqUtc == DateTime.MinValue
                ? -1.0
                : (DateTime.UtcNow - af.LastUplinkReqUtc).TotalMilliseconds;
            af.LastUplinkReqUtc = DateTime.UtcNow;

            // [!!!] 2026-11-07 17:1x —— 用户报「没有投屏都自动投屏了」，这里是唯一能**自己造出许可**
            //   的路径，而且默认参数就是开着的（OHELPER_USER_GESTURE_GAP_MS 未设 = 2000ms）。
            //
            //   原来的判据只有两条：大帧（≥2000B）+ 与上一条上行间隔 ≥2s。可这个形状在
            //   **手机重连/恢复上一场投屏**时必然出现 —— 它把积压的 req_odmf_key 冲下来，
            //   而「上一条上行」可能是几十秒前的 913B 保活，间隔当然 ≥2s。
            //   于是：没人碰手机 → 判定「用户点了投屏」→ 置 UserGestureUtc →
            //   SendOdmfKeyAsync 给 12s 真 7236 许可 → 手机 startCast → 画面自己弹出来。
            //
            //   现在补四道前提，全满足才算手势（缺一条就只记一行、不放行）：
            //     ① 已经过了清场窗口（QuietWindowMs）：重放/flush 都挤在连接后几秒内；
            //     ② 不是重放形状（LooksLikeReplayRequest）；
            //     ③ 当前没有存活的 7236 会话（有的话这一帧只可能是「重开」，不是首次发起）；
            //     ④ 本会话还没自授过（SelfGrantedCount == 0）。
            //   OHELPER_GESTURE_SELFLICENSE=0 可以整体关掉自授（手机点投屏就只认 PC 按钮）。
            var gestureSelfLicense = GestureSelfLicenseEnabled
                && af.SelfGrantedCount == 0
                && !LooksLikeReplayRequest(af, bodyLength)
                && !(Odmf?.HasLivePairedSession ?? false)
                && af.DataBusReadyUtc != DateTime.MinValue
                && DateTime.UtcNow - af.DataBusReadyUtc > TimeSpan.FromMilliseconds(QuietWindowMs);

            if (UserGestureGapMs > 0
                && gestureSelfLicense
                && gapMs >= 0
                && gapMs >= UserGestureGapMs
                && bodyLength >= OdmfKeyResponseMinBytes)
            {
                af.UserGestureUtc = DateTime.UtcNow;
                af.SelfGrantedCount++;
                _log.Info("ONet", $"[GATE] 大帧 + 孤立 {gapMs / 1000.0:F1}s ⇒ 判定为手机端用户点了投屏"
                                  + $"（{peer}，{bodyLength}B）—— 本轮放行真 7236，不走 port=-1"
                                  + $"（本会话第 {af.SelfGrantedCount} 次自授）");
            }
            else if (UserGestureGapMs > 0
                     && bodyLength >= OdmfKeyResponseMinBytes
                     && gapMs >= UserGestureGapMs)
            {
                // 形状像手势但前提不满足：说清楚是哪一条挡的，否则下次只能靠猜。
                _log.Info("ONet", $"[GATE] 大帧 + 孤立 {gapMs / 1000.0:F1}s，但**不当作投屏意图**"
                                  + $"（{peer}，{bodyLength}B）："
                                  + (GestureSelfLicenseEnabled ? "" : "自授已关闭(OHELPER_GESTURE_SELFLICENSE=0)；")
                                  + (af.SelfGrantedCount > 0 ? $"本会话已自授 {af.SelfGrantedCount} 次；" : "")
                                  + (LooksLikeReplayRequest(af, bodyLength) ? "重放窗口内；" : "")
                                  + ((Odmf?.HasLivePairedSession ?? false) ? "7236 有存活会话；" : "")
                                  + (af.DataBusReadyUtc == DateTime.MinValue
                                      ? "DataBus 未就绪；"
                                      : $"距 DataBus 就绪 {(DateTime.UtcNow - af.DataBusReadyUtc).TotalSeconds:F1}s"
                                        + $"（需 >{QuietWindowMs / 1000.0:F0}s 清场窗口）")
                                  + "。这就是「没点投屏却自动投屏」被拦下的地方");
            }
        }

        // [观测] 收尾闭环验证（2026-11-04 加）：上一次 screen_cast_disconnect 发出去之后，
        //   手机还来要 key ⇒ 它没退出「投屏中」，那条收尾等于白发了 —— 而它正是
        //   「程序一启动画面就自己出来」的上游（手机把新连接当成「恢复上一场投屏」）。
        //   在这条观测出现之前，收尾一直是「发了就当成功」，没人知道它有没有生效。
        //   同一次收尾只报一条；10 分钟之后才来的请求更可能是用户真操作，不再算在收尾头上。
        var teardownTicks = Interlocked.Read(ref _lastCastTeardownTicksUtc);
        if (teardownTicks != 0
            && DateTime.UtcNow.Ticks - teardownTicks < TimeSpan.FromMinutes(10).Ticks)
        {
            var reported = Interlocked.Read(ref _lastTeardownReportedTicksUtc);
            if (teardownTicks > reported
                && Interlocked.CompareExchange(ref _lastTeardownReportedTicksUtc, teardownTicks, reported) == reported)
            {
                var ago = (int)(DateTime.UtcNow - new DateTime(teardownTicks, DateTimeKind.Utc)).TotalSeconds;
                _log.Warn("ONet", $"收尾没有生效：{ago}s 前发过 screen_cast_disconnect，"
                                  + $"手机仍在要 req_odmf_key（{peer}，{bodyLength}B）—— "
                                  + "它没有退出「投屏中」，下次连接会被它当成「恢复上一场投屏」自动拉起画面");

                // [!!!] 2026-11-20 21:50 —— 这里必须补刀，而且这才是「自动投屏」的真正根治点。
                //
                //   逆向结论（`CastSceneImpl`）：
                //     · `handleCastDisconnectEvent`（收到 screen_cast_disconnect，:612）只做
                //       `isCastingStatus=false` + `stopMediaAudio()` —— **不停投**；
                //     · 真正结束是 `onAllCastStopped()`（:625）：`stopMirror()` +
                //       `setPcCastState(0)` + `DeviceCardPhoneMirrorStatus=0` + `closeAllWindow()`。
                //   我们历次收尾只走到半截，手机 cast scene 一直挂着，重连就自动把「上一场」
                //   2.3~2.5KB 的请求重发出来 —— 这就是连上就自己投屏的机制。
                //
                //   补刀用 `process_cast_conflict`（手机 stopAllMirror → 场景真的销毁）。
                //   它与连接时的清场有本质区别：**此刻用户已经关掉了投屏窗口**，
                //   手机跳桌面正是「投屏结束」应有的表现；连接时发才会误伤用户刚点的投屏。
                await SendCastForceStopAsync(
                    $"收尾没生效（{ago}s 后手机仍在等 key），补发 process_cast_conflict 让场景真正结束",
                    regardlessOfEnv: true).ConfigureAwait(false);
            }
        }

        // [!!!] 这里**不做任何投屏意图判断**：req_odmf_key 一律应答（2026-11-03 22:1x 定案）。
        //
        //   三次真机闭环全部栽在同一个地方，记在这里免得再加回去：
        //     ① 11-01 门①「手机 60s 内主动连过 10152 才回 rsp」—— 当时成立（手机确实会拨入）。
        //     ② 11-03 手机不再拨入（11-01 拨入 8 次 / 11-02 零次 / 11-03 仅 1 次）：我们主动拨号
        //        成功之后它手里已有会话 ⇒ 永不回拨 ⇒ 信号恒为 0 ⇒ 全压制 ⇒ 用户点投屏没反应。
        //     ③ 21:1x「孤立大帧」判据、21:4x「弹框问用户」—— 前者压错；后者用户 25s 没看见就走
        //        超时拒绝，而拒绝后的冷却期内手机只剩 913B（22:00~22:01 两分钟零大帧），点了还是没反应。
        //
        //   根因是分层错了，不是判据不够聪明：**手机一旦没收到 rsp 就转入「我还停在投屏中」的
        //   等 key 循环（每 10s 一条 913B），而且不再重发大帧** —— 这个死锁不会自愈，
        //   用户在手机上重新点投屏也没用（21:36 压掉 5 条大帧 → 21:37~21:39 点了只有 913B）。
        //   也就是说，在「回不回 rsp」上判断错，代价不是「多弹一个框」，而是**协议级死锁**。
        //
        //   而「不要自动开窗」本来就有专门的地方管：CastSessionService.CanShowFrames
        //   （缓冲帧 + 确认框）。13:58「投屏自己开出来」的真凶不是门① 没拦住，而是
        //   trusted_devices.json 里这台设备被勾了「信任」⇒ IsTrusted() 直接 true ⇒ 跳过确认框。
        //   现在信任只在**本次运行**内有效（见 CastSessionService._allowedThisRun），重启后必问一次。
        //
        //   所以：一律应答，是否上屏交给 UI 层。下面的门②③④ 只防「重复应答」与「关窗后被重开」，
        //   不承担「识别用户意图」的职责。
        //
        //   [!] 2026-11-05 唯一的例外是紧跟其后的「重放软拒绝」：它**仍然应答**，只是把 port 换成 -1。
        //   差别正在这里 —— 上面三次死锁的成因是「手机拿不到任何答复」，而不是「拿到的答复是拒绝」。
        //   port=-1 是手机端显式写死的分支（`handleOdmfKeyReceived` → return false → 跳过 startCast），
        //   属于官方协议内的语义。而且判据很窄：窗口 = DataBus 就绪后 5s、最多挡 8 次，
        //   窗口外一律正常应答。
        //
        // [!!!] 2026-11-05 19:5x **二次修正 —— 上面「一律应答」只对大帧成立**（用户第三次反馈
        //   「手机已经结束投屏，画面又自己出来了」，日志 19:46:59 实证）：
        //     19:46:38 程序重启 → 19:46:46 手机重放大帧（软拒绝 ×3，正确）
        //     → 19:46:59 手机发 913B 小帧 → **回 port=7236** → 19:46:59.471 手机连上 7236
        //     → 19:47:0x 画面自己出来。走的就是下面门④ 的「用户停止之后还没应答过」判据，
        //     而那个判据依赖进程内的 `Odmf.UserStopUtc` —— 重启即归零，整道门静默失效。
        //
        //   为什么「压小帧」不会重演上面三次死锁：那三次压的都是**大帧**（或不分大小一律压）。
        //   手机一旦拿不到 rsp 就进入「等 key」循环，此后的消息**只剩小帧**，它不再发大帧。
        //   所以「小帧不回」不会让它更死 —— 它本来就在循环里；而「回小帧」的唯一效果
        //   就是把整场投屏重新点亮一次（用户看到的就是「自动投屏」）。
        //   反过来，压大帧才是致命的：那是用户手动点投屏的唯一信号，压掉就再也不会有第二次机会。
        //
        //   结论：**大帧必答，小帧不答**（门④）。这条分界线取代了原来「用户是否关过窗」的判据。

        // recentlyStopped：关窗后 ~2s 内 7236 还在拆（HasLivePairedSession 仍真）。
        var recentlyStopped = Odmf.UserStopUtc != default
            && DateTime.UtcNow - Odmf.UserStopUtc < TimeSpan.FromSeconds(10);

        // [!!!] 重放识别（2026-11-05；2026-11-06 13:5x 改出口）：手机在 DataBus 一通时就把积压的
        //   req_odmf_key 冲下来 ⇒ 这一次既不回真 7236、**也不回 port=-1**，而是完全不发、
        //   由清场把手机打回空闲（原因见 SendOdmfKeyAsync 里那段「三修」）。判据见 LooksLikeReplayRequest。
        //
        //   只**置标志**、不在这里发送，两条路径都要覆盖：
        //     ① 基线已发完 → 走正常流程，出口在 SendOdmfKeyAsync，它读这个标志直接 return false + 清场；
        //     ② 基线还没发完 → 下面的 !DataBusPublished 分支会 return（必须等基线），
        //        标志留在 af 上；基线落地后的补发走同一个出口，照样被挡。
        if (!af.RejectNextOdmfKey && LooksLikeReplayRequest(af, bodyLength))
        {
            af.RejectNextOdmfKey = true;
            af.RejectArmedUtc = DateTime.UtcNow;
            var sinceReady = (int)(DateTime.UtcNow - af.DataBusReadyUtc).TotalMilliseconds;
            _log.Info("ONet", $"[REPLAY] 手机请求 odmf key（{peer}）{bodyLength}B —— 距 DataBus 就绪仅 "
                              + $"{sinceReady}ms（窗口 {ReplayWindowMs}ms），判为「恢复上一场投屏」："
                              + "不发 rsp（-1 会写坏手机端口缓存），改为发清场命令让它回空闲");
        }
        else if (!af.RejectNextOdmfKey && af.ReplayRejects > 0 && !af.ReplayFollowUpLogged)
        {
            // 判据用的观测：把重放挡掉之后手机到底怎么反应。只报第一条，避免每 10s 刷屏。
            //   · 从此安静 ⇒ 手机接受了清场（stopAllMirror），重放被从源头挡住（最好的结果）；
            //   · 只来小帧 ⇒ 它退化成「等 key」循环（预期），门④ + 清场会继续压制，不会再开镜；
            //   · 又来大帧 ⇒ 清场没打掉，需要别的办法（那就别在这条路上继续加窗口）。
            af.ReplayFollowUpLogged = true;
            var since = (int)(DateTime.UtcNow - af.DataBusReadyUtc).TotalSeconds;
            _log.Warn("ONet", $"[REPLAY] 已挡掉 {af.ReplayRejects} 次重放后，手机**又来**要 key（{peer}，{bodyLength}B，"
                              + $"距 DataBus 就绪 {since}s）—— "
                              + (bodyLength >= OdmfKeyResponseMinBytes
                                  ? "**大帧**：清场没打掉它，本次按正常流程走闸门"
                                  : "小帧，退化成「等 key」循环（预期，门④ 会继续压制、不会开镜）"));
        }

        // [*] DataBus 基线还没发完：这时候回 rsp，手机立刻 startCast，
        //   但 supportOdmf 还是默认的 false（见 AfSession.DataBusPublished）。
        //   放弃本次 —— 但**大帧不能白丢**：记 LastRealRequestUtc，
        //   SendDataBusAsync 发完基线后会按它补发（否则真请求被吃、913B 重试又被门④压制，
        //   用户关窗后 90s 内再点投屏永远失败，2026-11-01 15:55 实测）。
        // [!!!] 只在**被基线门挡掉**时记账（2026-11-01 21:2x 修）：原来在函数开头无条件记，
        //   rsp 已发后到达的同批大帧（19:19:31.555/31.680）也会记，导致门④的
        //   「降级重试放行」误判 913B 保活为未应答重试 → 关窗后自动重开（19:19:44 实测）。
        if (!af.DataBusPublished)
        {
            if (bodyLength >= OdmfKeyResponseMinBytes && (!Odmf.HasLivePairedSession || recentlyStopped))
            {
                af.LastRealRequestUtc = DateTime.UtcNow;
            }

            _log.Info("ONet", $"DataBus 基线未发完，本轮不回 rsp_odmf_key（{peer}，{bodyLength}B）"
                              + (bodyLength >= OdmfKeyResponseMinBytes
                                  ? "—— 大帧（真投屏请求）已记下，基线落地后立即补发"
                                  : "—— 等 cast_ability_sync 落地再发"));
            return;
        }

        // [*] 硬门槛：只要**现在**还有活着且已配对的 7236 连接，就一个字都不许再发。
        //    每发一次 = 手机把整场投屏重开一遍（旧 session 的采集源被释放），
        //    正在跑的媒体协商会被 `REMOTE_DISCONNECT / Source Release` 掐掉（12:31 那轮实测）。
        //
        // [!] 这里**曾经还挂着 `Odmf.HasAuthenticatedSession`**，那个标志一旦置 true **永不复位**，
        //   于是第一次投屏成功之后，手机再来 `req_odmf_key` 就被**静默**吞掉 ——
        //   853 会话不随投屏结束而断，所以第二次点「投屏」走的正是本方法，
        //   结果手机永远收不到 rsp、永远不开 7236，用户看到的就是「第二次投屏必失败」（22:4x 反馈）。
        //   现在只用 `HasLivePairedSession`（它已经会摘陈旧连接），配合同步的换轮清零。
        if (Odmf.HasLivePairedSession)
        {
            // recentlyStopped 旁路记账：关窗后 7236 还在拆，用户再点投屏的大帧被门②吃掉 ——
            // 必须记账，否则它的 913B 重试会被门④压制（拆流竞态导致「关窗后立刻再投失败」）。
            if (bodyLength >= OdmfKeyResponseMinBytes && recentlyStopped)
            {
                af.LastRealRequestUtc = DateTime.UtcNow;
            }

            // 投屏进行中这条每 10s 来一次（小帧），只报首条 + 每 30 条；大帧始终报。
            af.SkippedLiveSession++;
            if (bodyLength >= OdmfKeyResponseMinBytes
                || af.SkippedLiveSession == 1
                || af.SkippedLiveSession % 30 == 0)
            {
                _log.Info("ONet", $"手机来要 rsp_odmf_key（{peer}，{bodyLength}B），但仍有存活的已配对连接 —— 跳过"
                                  + "（正常情况：当前这一轮正在投屏，重发会让手机整场重开）");
            }

            return;
        }

        // [*] 门④：小帧（<2000B）= 周期保活/重试，**一律不回 rsp**（2026-11-05 重写）。
        //
        //   手机只要「cast 场景还活着」，就按 ~10s 周期发一条 907~913B 的 req_odmf_key：
        //   投屏中在发、我们关窗后在发、**PC 重启后照样发**。它不是在等「开启新一轮」，
        //   而是在等一个 key 去重建媒体面。我们一回 rsp → 手机 startCast → 画面自己弹出来。
        //
        //   [!!!] 旧写法的前提是 `Odmf.UserStopUtc != default`（「用户主动关过窗」）。
        //   那是**进程内字段**，程序一重启就归零 ⇒ 重启后整道门静默失效：
        //     19:46:38 重启 → 19:46:59 手机 913B → 门④ 不成立 → 回 port=7236
        //     → 手机 240ms 后连上 7236 → 用户看到「我在手机上已经结束投屏了，画面又自己出来」。
        //   这个前提本身就是错的：小帧**从来不是**用户点投屏的首条消息
        //   （多轮实测首条是 2305~2816B 大帧），压不压它跟「用户有没有关过窗」无关。
        //   所以改成纯尺寸判据，不再依赖任何进程内状态。
        //
        //   唯一例外是「降级重试」：真请求大帧被基线门挡掉后手机会退化成 913B 重试
        //   （2026-11-01 15:55 实测）。判据 = 30s 内来过**尚未被应答**的大帧。
        //   软拒绝（port=-1）会清掉 LastRealRequestUtc，所以「重放大帧 + -1」不会把自己
        //   伪装成降级重试 —— 这正是 19:46:59 那次被放行的通道，现在堵死了。
        if (bodyLength < OdmfKeyResponseMinBytes)
        {
            var realSeenAgo = DateTime.UtcNow - af.LastRealRequestUtc;
            var realUnanswered = af.LastRealRequestUtc != default
                && af.LastOdmfKeySentUtc < af.LastRealRequestUtc;

            if (realUnanswered && realSeenAgo < TimeSpan.FromSeconds(30))
            {
                _log.Info("ONet", $"手机请求 odmf key（{peer}）{bodyLength}B —— 小帧但 {(int)realSeenAgo.TotalSeconds}s 前"
                                  + "来过**未应答**的真·投屏请求（大帧被基线门挡过），这是降级重试，放行");
            }
            else
            {
                af.SuppressedSmallFrames++;

                // 手机每 10s 一条：只报第 1 条和之后每 30 条（≈5 分钟），不刷屏。
                if (af.SuppressedSmallFrames == 1 || af.SuppressedSmallFrames % 30 == 0)
                {
                    var stopNote = Odmf.UserStopUtc == default
                        ? "本进程内用户没关过窗（重启后的典型情况）"
                        : $"用户在 {(int)(DateTime.UtcNow - Odmf.UserStopUtc).TotalSeconds}s 前关过窗";

                    _log.Info("ONet", $"手机请求 odmf key（{peer}）{bodyLength}B —— 小帧保活/重试，不回 rsp"
                                      + $"（本轮第 {af.SuppressedSmallFrames} 次；{stopNote}）。"
                                      + "回了手机会立刻 startCast = 画面自己弹出来；"
                                      + "用户真要点投屏，手机会发 ≥2000B 大帧，不受这道门影响");
                }

                // [!!!] 无许可时**不能**「一个字不回」就走人（2026-11-06 13:5x 改注释）：
                //   913B 是手机在「等 key」循环里的请求，静默吞掉 = 它永远等不到任何答复，
                //   而这个循环不会自愈（实测挂 40+ 分钟，期间用户点投屏手机一个字节都不发）。
                //   所以小帧也交给唯一出口，由闸门统一处理：**拒答 + 发 process_cast_conflict
                //   把手机打回空闲**（出口已不再发 port=-1，见 SendOdmfKeyAsync 那段「三修」）。
                if (CastPermitted is not null && !CastPermitted(peer))
                {
                    await SendOdmfKeyAsync(stream, af, peer, ct).ConfigureAwait(false);
                    return;
                }

                // [!!!] 2026-11-20 20:07 实证后**不再**在这里发 process_cast_conflict。
                //
                //   原先想的是「连续两条无意图的小帧就把手机从等 key 的残留态清出来」，
                //   但真机上这条命令的观感 = **手机会退出投屏、界面直接回到桌面**
                //   （20:07:47.512 发 → 手机 stopAllMirror → 20:07:47.855 7236 被掐断）。
                //   它分不清「我要清残留」和「用户正在投屏」，代价太高。
                //   ⇒ 现在对残留场景只做一件事：不回 rsp（手机干着急但不会开镜），
                //     也不再主动清场；用户点投屏那条链路（phone_start_mirror）自己会重建场景。

                return;
            }
        }

        // [*] 换轮清零：上一轮已经配对过、连接现在全没了 => 这是**新一轮**，次数重新算。
        var epoch = Odmf.PairedSessionEpoch;
        if (epoch != af.OdmfKeyEpoch)
        {
            if (af.OdmfKeyEpoch != 0 || af.OdmfKeySends > 0)
            {
                _log.Info("ONet", $"7236 已换轮（epoch {af.OdmfKeyEpoch} -> {epoch}），"
                                  + $"rsp_odmf_key 补发次数清零（原 {af.OdmfKeySends} 次）");
            }

            af.OdmfKeyEpoch = epoch;
            af.OdmfKeySends = 0;

            // 日志限流计数按轮重置：换轮说明上一轮真的收尾了，计数没有跨轮意义。
            af.SuppressedSmallFrames = 0;
            af.SkippedLiveSession = 0;
        }

        // [!!!] 大帧 = 用户真的在手机上点了投屏 ⇒ **重置本轮配额**（2026-11-03 22:1x）。
        //   手机在「等 key」循环里反复发 913B，3 次配额用完后我们就不再应答；此后即使用户点投屏
        //   发来大帧，也会被下面那句上限挡掉 —— 用户看到的就是「怎么点都投不上」。
        //   而且 PairedSessionEpoch 不会变（一直没有新会话），配额永远不恢复 ⇒ 又一个死锁。
        //   大帧是明确的用户意图，重置；小帧保持 3 次上限（防刷屏）。
        if (bodyLength >= OdmfKeyResponseMinBytes && af.OdmfKeySends >= 3)
        {
            _log.Info("ONet", $"收到大帧 req_odmf_key（{peer}，{bodyLength}B）—— 用户重新点了投屏，"
                              + $"重置本轮 rsp 配额（原 {af.OdmfKeySends} 次）");
            af.OdmfKeySends = 0;
        }

        // [!!!] 长期运行的兜底：小帧重试是 10s 一轮，3 次配额 30 秒内就用完；
        //   如果这 3 次都没能把 7236 建起来（手机侧异常、网络抖动），配额会**永远卡住**，
        //   而 PairedSessionEpoch 又不变化（一直没有新会话）⇒ 之后一个字节都不再发。
        //   所以每 60s 放行一次重试。代价是手机最多每 60s 重开一次投屏请求，
        //   远小于「永远投不上」。
        if (af.OdmfKeySends >= 3
            && af.LastOdmfKeySentUtc != DateTime.MinValue
            && DateTime.UtcNow - af.LastOdmfKeySentUtc > TimeSpan.FromSeconds(60))
        {
            _log.Info("ONet", $"rsp_odmf_key 配额用尽已超过 60s（{peer}）—— 放行一次重试，避免长期卡死");
            af.OdmfKeySends = 0;
        }

        // 上限收到 3 次：AuthSuccess 的 AAD/nonce/明文结构早已实证定案（见
        // docs/反编译报告-ODMF-AuthSuccess-2026-10-31.md），不再需要「每条连接试一个候选」
        // 那种穷举预算。多发一次就多一次「手机重开整场」的风险，能不发就不发。
        if (af.OdmfKeySends >= 3)
        {
            return;
        }

        if (af.OdmfKeySends > 0 && DateTime.UtcNow - af.LastOdmfKeySentUtc < TimeSpan.FromSeconds(3))
        {
            return;
        }

        await SendOdmfKeyAsync(stream, af, peer, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 发一帧 AF 报文：2 字节大端长度 + body（它自己的 38B 请求就是 <c>00 26</c> + body）。
    /// [*] 认证响应/错误也必须带：漏了前缀，手机会把 body 前两字节当长度，
    ///   一直等一个永远收不全的包，10 秒后超时（2026-10-27 13:54 实测踩过）。
    /// </summary>
    private static async Task SendAfAsync(NetworkStream stream, byte[] body, CancellationToken ct)
    {
        var buffer = new byte[2 + body.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(buffer, (ushort)body.Length);
        body.CopyTo(buffer, 2);

        await stream.WriteAsync(buffer, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 同 <see cref="SendAfAsync(NetworkStream, byte[], CancellationToken)"/>，但按连接加写锁。
    /// DataBus 发布改到后台任务后，读循环的应答与后台推帧会并发写同一条 TCP 流，必须串行化。
    /// </summary>
    private static async Task SendAfAsync(AfSession af, NetworkStream stream, byte[] body, CancellationToken ct)
    {
        await af.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await SendAfAsync(stream, body, ct).ConfigureAwait(false);
        }
        finally
        {
            af.WriteLock.Release();
        }
    }

    /// <summary>
    /// 对端发来 hello（只有 #2、含 "active_connection"）时，必须 5 秒内回自己的 hello，
    /// 否则对端会发 <c>cmd=0xFFFF</c>（"Timed out waiting for 5000 ms"）并断开。
    /// 回完 hello 再补 cmd=1 设备信息与 cmd=5 版本协商，流程与官方 PC 端一致。
    /// </summary>
    private async Task ReplyIfNeededAsync(NetworkStream stream, OnetCodec.Frame frame, CancellationToken ct, ScpSessionState scp)
    {
        // SCP 之后所有帧都是 AES-256-GCM 密文（密文‖16B tag）。先按通道密钥解，
        // 解开了就不再走下面的明文分支（避免随机密文偶尔被误认成 protobuf 信封）。
        if (scp.ScpChannelKey is not null && scp.ScpIvSpec is not null && frame.Payload.Length > ScpCrypto.ChannelTagLength)
        {
            if (ScpCrypto.TryDecryptChannel(scp.ScpChannelKey, scp.ScpIvSpec, frame.Payload, out var plaintext))
            {
                await HandleSecurePayloadAsync(stream, frame.Direction, plaintext, scp, ct).ConfigureAwait(false);
                return;
            }

            // SCP 收尾的 cmd=4 确认是**明文**（只有 2 字节），长度刚好落在密文判据之外；
            // 这里再兜一层：解不开但能按 protobuf 解析的，就当明文继续往下走。
            if (!OnetCodec.TryParsePayload(frame.Payload, out _, out _))
            {
                _log.Warn("ONet", $"通道解密失败 dir=0x{frame.Direction:X2} len={frame.Payload.Length}");
                return;
            }
        }

        if (OnetCodec.TryParsePayload(frame.Payload, out var cmd, out var data))
        {
            // 实测：0xFFFF 是对端的错误通知，data 里是可读的错误原因
            if (cmd == 0xFFFF)
            {
                // data 前面混着 protobuf 头（08… 10… 1a…），直接 UTF8 解码是乱码，
                // 只取其中的可打印 ASCII 段（官方错误文本都是英文）。
                var reason = ExtractPrintable(data);
                if (string.IsNullOrWhiteSpace(reason))
                {
                    reason = Encoding.UTF8.GetString(data);
                }

                _log.Warn("ONet", "对端报错：" + Truncate(reason, 300));

                // ① keyType 声明不被接受 → 立刻降级回 UKEY2。
                //    触发条件：对端把自己配成纯 UKEY2（1）而我们声明了 OOBKEY（2）。
                // ② 声明 OOBKEY(2) 时手机要起真 Oobkey 握手，等我们发 OOBKEY_BUILD(5)，
                //    我们发的是 UKEY2_INIT(3) ⇒ "msgType not matched: UKEY2_INIT vs OOBKEY_BUILD"。
                //    2026-11-02 20:2x 真机连撞 10 轮，一次都没连上，所以这条也必须降级。
                // 降级是全局一次性的，之后每轮都发 1，避免每轮都先撞一次墙再等 10s 重拨。
                var wantsDowngrade =
                    reason.Contains("key type not match", StringComparison.OrdinalIgnoreCase)
                    || (reason.Contains("msgType not matched", StringComparison.OrdinalIgnoreCase)
                        && reason.Contains("OOBKEY_BUILD", StringComparison.OrdinalIgnoreCase));

                if (wantsDowngrade && OnetCodec.SyncKeyType != OnetCodec.ScpKeyTypeUkey2)
                {
                    _log.Warn("ONet",
                        $"对端不接受 keyType={OnetCodec.SyncKeyType}（{Truncate(reason, 80)}）—— " +
                        "已全局降级为 UKEY2=1，下一轮（≤10s 内重拨）起 sync 都声明 1；" +
                        "linkType 按当前真实链路策略处理，不再依赖伪装 USB，也不要把 keyType 调回 2");
                    OnetCodec.SyncKeyType = OnetCodec.ScpKeyTypeUkey2;
                }

                return;
            }

            // 主动方向：sync 发出去之后，**只要对端有任何一条回帧**就往下走 SCP。
            // 不去死等 cmd=1 —— 手机服务端的 sync 应答不一定是 cmd=1，等错了就白等一轮。
            if (scp.ClientMode && Volatile.Read(ref scp.SyncSent) == 1 && Volatile.Read(ref scp.ClientInitSent) == 0)
            {
                await SendClientInitAsync(stream, scp, ct).ConfigureAwait(false);
            }

            // 无论谁主动，cmd=1 都可能携带对端名称/型号；先存给首次入站确认框使用。
            if (cmd == 1 && OnetCodec.TryParseDeviceIdentity(data, out var parsedName, out var parsedModel))
            {
                if (!string.IsNullOrWhiteSpace(parsedName))
                {
                    scp.PeerDeviceName = parsedName;
                }

                if (!string.IsNullOrWhiteSpace(parsedModel))
                {
                    scp.PeerModelId = parsedModel;
                }
            }

            // 对端回了自己的 sync（cmd=1 设备信息）—— 主动方向到这一步就该轮到我们发 ClientInit
            if (cmd == 1 && scp.ClientMode)
            {
                if (OnetCodec.TryParseDeviceInfoKeyType(data, out var peerKeyType))
                {
                    var name = peerKeyType switch
                    {
                        OnetCodec.ScpKeyTypeEmpty => "EMPTY",
                        OnetCodec.ScpKeyTypeUkey2 => "UKEY2",
                        OnetCodec.ScpKeyTypeOobkey => "OOBKEY",
                        OnetCodec.ScpKeyTypeBoth => "BOTH",
                        _ => "?"
                    };

                    _log.Info("ONet", $"对端 sync 声明 keyType={peerKeyType}（{name}），"
                                      + $"本端声明 keyType={OnetCodec.SyncKeyType} / linkType={scp.EffectiveLinkType}"
                                      + $"（{DescribeLinkType(scp.EffectiveLinkType)}）"
                                      + (peerKeyType == OnetCodec.ScpKeyTypeUkey2
                                          ? "；⚠ 对端是纯 UKEY2，若下轮收到 key type not match 会自动降级"
                                          : string.Empty));
                }

                await SendClientInitAsync(stream, scp, ct).ConfigureAwait(false);
                return;
            }

            // cmd=3：客户端的 ClientInit（手机拨我们时）或服务端的 ServerInit（我们拨手机时）
            if (cmd == 3)
            {
                if (scp.ClientMode)
                {
                    await HandleScpServerInitAsync(stream, data, scp, ct).ConfigureAwait(false);
                }
                else
                {
                    await RespondScpInitAsync(stream, data, scp, ct).ConfigureAwait(false);
                }

                return;
            }

            // 对方发来 ClientFinish（cmd=4），必须回一个只带类型的 cmd=4；
            // 否则对方 10 秒超时（"Timed out waiting for 10000 ms"）。
            if (cmd == 4)
            {
                if (scp.ClientMode)
                {
                    // 这是服务端对我们 ClientFinish 的确认（只带类型）：SCP 完成，接着发 SyncSecure
                    _log.Info("ONet", $"SCP 服务端确认（cmd=4，{data.Length}B）—— SCP 完成，开始 sync_secure");
                    await SendClientSyncSecureAsync(stream, scp, ct).ConfigureAwait(false);
                    return;
                }

                _log.Info("ONet", $"收到 SCP ClientFinish（{data.Length}B），回 cmd=4 确认");
                await SendFrameAsync(stream, scp.MyDirection, 0, OnetCodec.BuildPayload(4, ReadOnlySpan<byte>.Empty), ct)
                    .ConfigureAwait(false);
                HandleScpClientFinish(data, scp);
            }

            return;
        }

        var text = Encoding.UTF8.GetString(frame.Payload);

        // [!!!] hello 的 channel 有 3 种（反编译 jg/d.java → ScpHelloData.channel）：
        //   active_connection（常规 agent）/ senseless（**无感连接**）/ identify_pc_pair（PC 配对识别）。
        // 以前这里硬只认 "active_connection" —— 手机走无感连接（senseless）或配对识别时，
        // 这条 hello 会被静默丢掉：手机 5s 等不到回 hello 就断开。这就是「无感/自动连接连不上」
        // 的一个死点（channel 是 protobuf 里的明文字符串，抓包/日志都能直接看出来）。
        var helloChannel = OnetCodec.TryParseHello(frame.Payload, out var helloSeq, out var parsedChannel)
            ? parsedChannel
            : OnetCodec.DetectHelloChannel(text);
        if (helloChannel is null)
        {
            // 别刷屏：DataBus 通道上未识别的明文帧很多，只留前 3 条样本够定位即可。
            if (Interlocked.Increment(ref scp.UnknownPlainLogs) <= 3)
            {
                _log.Info("ONet", $"忽略非 hello 的明文帧（{frame.Payload.Length}B）：{LogSensitive.Text(Truncate(text, 80))}");
            }

            return;
        }

        // 手机**主动连过来**（我们没拨）—— 这才是真正的「无感连接」入口。
        // 它是唯一不需要手机弹窗的路径：手机自己发起时走 kg/r 的 open-senseless，
        // sync 里天然声明 keyType=OOBKEY(2)，我们只要回显同一 channel 就能接上。
        if (!scp.ClientMode)
        {
            if (helloChannel == "senseless")
            {
                _log.Info("ONet", $"★ 手机主动连入（channel=senseless，{scp.PeerIp ?? "?"}）—— 无感连接已成立，无需授权弹窗");
            }

            // [GATE] 手机**主动拨入** = PC 侧唯一能看到的「手机端有新动作」。
            //   PC 自己自动拨号（scp.ClientMode=true）刻意不算 —— 断链后的自动重拨正是
            //   每轮都重走一次 rsp→startCast 的元凶，不能拿它当放行信号。
            PhoneInitiatedConnect?.Invoke(scp.PeerIp ?? "?");
        }

        // 主动方向：对端回 hello（序号 = 我们的 + 1）。**不能再回 hello**，
        // 官方在这里发的是 sync（cmd=1 设备信息，53B）。
        if (scp.ClientMode)
        {
            if (Interlocked.Exchange(ref scp.PeerHelloSeen, 1) != 0)
            {
                return;
            }

            _log.Info("ONet", $"对端回了 hello（channel={helloChannel}，序号 {helloSeq}）—— 我们改发 sync（cmd=1 设备信息，角色=客户端）");

            var syncPort = DataBusPort > 0 ? DataBusPort : Port;
            var linkType = scp.EffectiveLinkType;
            var syncPayload = OnetCodec.BuildDeviceInfo(CurrentName, syncPort, LocalModelId, linkType: linkType);
            var syncFrame = OnetCodec.Encode(scp.MyDirection, 0, syncPayload);
            _log.Info("ONet", $"sync 帧 {syncFrame.Length}B（官方同形 53B，keyType={OnetCodec.SyncKeyType}"
                              + $" linkType={linkType}）：{Hex(syncFrame)}");

            await SendFrameAsync(stream, scp.MyDirection, 0, syncPayload, ct)
                .ConfigureAwait(false);
            Interlocked.Exchange(ref scp.SyncSent, 1);
            _log.Info("ONet", $"已发 sync：{CurrentName} / {LocalModelId} / DataBus 端口 {syncPort}"
                              + $" / keyType={OnetCodec.SyncKeyType}"
                              + $" / linkType={linkType}（{DescribeLinkType(linkType)}）");
            return;
        }

        if (Interlocked.CompareExchange(ref scp.HelloReplied, 1, 0) != 0)
        {
            return;
        }

        // 实测：必须回「对端的序号 + 1」，回随机数对端不认，会 5 秒超时
        var sessionId = helloSeq != 0 && helloSeq < ulong.MaxValue
            ? helloSeq + 1
            : (ulong)Random.Shared.NextInt64(1, long.MaxValue);

        // 回 hello 必须**回显对端用过的 channel**：手机按自己那条 agent
        // （accept-senseless / accept-identify_pc_pair / accept-active_connection）匹配应答，
        // 一律回 active_connection 会让无感连接那条路对不上。
        await SendFrameAsync(stream, scp.MyDirection, OnetCodec.FirstFrameFlags,
                OnetCodec.BuildHello(sessionId, channel: helloChannel), ct)
            .ConfigureAwait(false);
        _log.Info("ONet", $"已回 hello（channel={helloChannel}，序号 {sessionId}）");

        var advertisedPort = DataBusPort > 0 ? DataBusPort : Port;
        await SendFrameAsync(stream, scp.MyDirection, 0, OnetCodec.BuildDeviceInfo(CurrentName, advertisedPort, LocalModelId), ct)
            .ConfigureAwait(false);
        _log.Info("ONet", $"已回设备信息：{CurrentName} / {LocalModelId} / DataBus 端口 {advertisedPort}"
                          + $" / keyType={OnetCodec.SyncKeyType} / linkType={OnetCodec.SyncLinkType}（{DescribeLinkType(OnetCodec.SyncLinkType)}）");

        // 注意：SCP 路径下官方 PC 只回 hello + cmd=1，然后等对端的 cmd=3，
        // 不发版本协商；发了反而可能打乱对端状态机，所以这里不再主动发 cmd=5。
    }

    /// <summary>
    /// 处理通道里的明文（实测两种）：
    ///   - protobuf SyncData <c>{1=2, 2={1=deviceId, 2=16B, 3=6B}}</c> -> 换成本机 deviceId，原样回显 #2/#3；
    ///   - 纯文本 <c>"interact hello"</c> -> 回 <c>"accept"</c>。
    /// </summary>
    private async Task HandleSecurePayloadAsync(NetworkStream stream, byte direction, byte[] plaintext, ScpSessionState scp, CancellationToken ct)
    {
        var text = TryReadText(plaintext);
        _log.Info("ONet", text is null
            ? $"安全帧 dir=0x{direction:X2} 明文 {plaintext.Length}B hex={LogSensitive.Hex(plaintext)}"
            : $"安全帧 dir=0x{direction:X2} 明文 {plaintext.Length}B text=\"{LogSensitive.Text(text)}\"");

        if (OnetCodec.TryParseScpSyncSecure(plaintext, out var sync))
        {
            // 对端发来它自己的 ksc/kscAlias。[*] 不能回显对端的（手机会报 "Alias is duplicate" 并卡住配对），
            // 必须回我们自己的一对；对端会把它们存进 KSC 库，重连时用来比对（SessionKscNotMatch）。
            _log.Info("ONet", $"对端 SyncSecure：deviceId={LogSensitive.Hex(sync.DeviceId)} ksc={LogSensitive.Hex(sync.Ksc)} kscAlias={LogSensitive.Hex(sync.KscAlias)}");

            // [*] 必须持久化、且长期复用同一对。实测手机会拿**上一轮**我们发的 alias 来做 AF 认证
            //   （13:15:47 那轮用的是 13:15:31 的 alias）；每轮随机生成会让 MAC 永远对不上。
            var knownId = scp.PeerDeviceId;
            scp.PeerDeviceId = sync.DeviceId;

            // 主动方向握手开始时就已登记为活跃连接，这里拿到真实 deviceId 后补写会话身份；
            // 入站方向仍未认证，等 MarkConnectionTrusted 统一写入。
            if (scp.CountedAsTrusted && !string.IsNullOrWhiteSpace(sync.DeviceId))
            {
                _peerDeviceId = NormalizePeerDeviceId(sync.DeviceId);
            }

            if (scp.ClientMode)
            {
                // 主动方向：我们的 SyncSecure 已经先发过，这条是对端的应答，**不能再回**，
                // 否则两边互回没完。下一步按官方顺序由客户端发 "interact hello"。
                if (!string.IsNullOrEmpty(knownId) && !knownId.Equals(sync.DeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    _log.Warn("ONet", $"主动方向对端 deviceId={sync.DeviceId} 与预期 {knownId} 不同 —— KSC 可能对不上");
                }

                // [!!!] interact 文本帧必须带交互位 0x01（=0x39），否则手机当 protobuf 解析、静默丢
                //
                // 文本分两种（反编译 zf/l.java 的 doCurrentConnect）：
                //   "interact hello"           ← 首次配对/新连接
                //   "reconnect interact hello" ← 已配对设备**重连**（24B）
                // [!!] 但真机否决了后者：见 ReconnectHelloEnabled 注释 —— 手机回 interact msg error
                //   并断开。所以这里默认恒发 "interact hello"（免授权要靠手机侧无感连接链路，见 docs）。
                var isReconnect = ReconnectHelloEnabled && Volatile.Read(ref scp.PeerWasPaired) != 0;
                var interactText = isReconnect ? "reconnect interact hello" : "interact hello";
                Interlocked.Exchange(ref _interactHelloSentUtc, DateTime.UtcNow.Ticks);
                await SendSecureAsync(stream, scp.InteractDirection, Encoding.ASCII.GetBytes(interactText), scp, ct)
                    .ConfigureAwait(false);
                _log.Info("ONet", $"已发 {interactText}（dir=0x{scp.InteractDirection:X2}，"
                                  + (isReconnect ? "已配对 → 重连路径（手机不支持会回 interact msg error）" : "标准路径")
                                  + "；等对端回 accept）");

                // 非 USB 声明（默认 WLAN）下，手机收到 interact hello 后通常要弹出连接确认；
                // USB(3) 是手机免弹分支，不发提示，避免已信任自动重连时误报。
                if (scp.EffectiveLinkType != OnetCodec.ScpLinkTypeUsb
                    && scp.PeerIp is { Length: > 0 } confirmIp)
                {
                    try
                    {
                        PhoneConfirmRequested?.Invoke(confirmIp);
                    }
                    catch (Exception ex)
                    {
                        _log.Exception("ONet", ex, $"PhoneConfirmRequested（{confirmIp}）处理失败");
                    }
                }

                return;
            }

            // 入站（被动）方向：陌生设备必须先在 PC 端确认，才给 KSC；不能凭一次 SCP 握手就下发。
            if (!scp.ClientMode)
            {
                var peerAddr = scp.PeerIp ?? string.Empty;
                var approve = InboundDeviceApproval;
                var allowed = false;
                if (approve is not null)
                {
                    try
                    {
                        var context = new InboundApprovalContext(
                            sync.DeviceId,
                            peerAddr,
                            scp.PeerDeviceName,
                            scp.PeerModelId);
                        allowed = await approve(context).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _log.Warn("ONet", $"入站配对确认回调异常，按拒绝处理：{ex.GetType().Name}: {ex.Message}");
                    }
                }

                if (!allowed)
                {
                    _log.Warn("ONet", $"拒绝入站配对：未确认的设备 {LogSensitive.Hex(sync.DeviceId)} 来源={peerAddr}，不下发 KSC");
                    return;
                }
            }

            var entry = _kscStore.GetOrCreate(sync.DeviceId);
            var ksc = Convert.FromHexString(entry.Ksc);
            var kscAlias = Convert.FromHexString(entry.Alias);

            var reply = OnetCodec.BuildScpSyncSecure(LocalDeviceId, ksc, kscAlias);
            await SendSecureAsync(stream, scp.CipherDirection, reply, scp, ct).ConfigureAwait(false);
            _log.Info("ONet", $"已回 SyncSecure：本机 deviceId={LogSensitive.Hex(LocalDeviceId)} ksc={LogSensitive.Hex(ksc)} kscAlias={LogSensitive.Hex(kscAlias)}（按对端 {LogSensitive.Hex(sync.DeviceId)} 持久化）");

            // 入站方向能走到这里说明已通过 InboundDeviceApproval（或本机已信任该设备），
            // 这条连接从现在起才算已认证会话；HandleClientAsync 会在本次 Reply 结束后登记状态。
            if (!scp.ClientMode)
            {
                scp.Trusted = true;
            }

            return;
        }

        if (text is null)
        {
            // [!!!] accept connection conflict：手机 SCP 仲裁拒绝重复连接（xf/t3.java
            // 「current device has accept connection already, ignore connect request」）。
            // 帧形如 08ffff03…61636365707420636f6e6e656374696f6e20636f6e666c696374
            //（尾部 ASCII = "accept connection conflict"），二进制头 + ASCII 尾所以 TryReadText 返回 null。
            // 出现它 = 对端已有 accept 连接在，**不该再拨** —— 通知 discovery 压长退避，
            // 否则 5/10/20/40/80/120s 退避会一直撞墙（2026-11-01 11:25~11:28 实测 4 连拒）。
            var printable = ExtractPrintable(plaintext);
            if (printable.Contains("connection conflict", StringComparison.OrdinalIgnoreCase))
            {
                _log.Warn("ONet", $"对端拒绝连接（{scp.PeerIp ?? "?"}）：accept connection conflict —— 手机已有 accept 连接"
                                  + "，通知 discovery 压退避（再拨只会被拒）");
                if (scp.PeerIp is { Length: > 0 } conflictIp)
                {
                    ConnectRejected?.Invoke(conflictIp);
                }
            }
            else if (printable.Contains("interact msg error", StringComparison.OrdinalIgnoreCase))
            {
                // [!!!] 手机不认这条 interact 文本（典型：reconnect interact hello）。
                // 帧形如 08ffff03 1222 08<序号> 10da13 1a12 "interact msg error"，
                // f1=65535=错误码，二进制头 + ASCII 尾所以 TryReadText 返回 null。
                // 2026-11-01 22:44 起 11 轮全都这样，且每轮都被手机立刻断 TCP ——
                // 必须让它可见，否则只会看到「发完 hello 就断」而不知道为什么。
                _log.Warn("ONet", $"对端回 interact msg error（{scp.PeerIp ?? "?"}）—— 手机不认这条 interact 文本，"
                                  + "已断开；改用标准 \"interact hello\"（OHELPER_RECONNECT_HELLO 置 1 会复现）");
                if (scp.PeerIp is { Length: > 0 } badTextIp)
                {
                    ConnectRejected?.Invoke(badTextIp);
                }
            }

            return;
        }

        // 主动方向：对端回 accept = 手机认了这台 PC
        if (scp.ClientMode && text is "accept" or "reject")
        {
            var sentAt = Interlocked.Read(ref _interactHelloSentUtc);
            var elapsedMs = sentAt > 0
                ? (long)(DateTime.UtcNow - new DateTime(sentAt, DateTimeKind.Utc)).TotalMilliseconds
                : -1;

            if (text == "accept")
            {
                scp.Trusted = true;
                // 不再重复抛 PeerStateChanged：那条在 TCP 连上时已经抛过，_onetLive 会重复计数
                _log.Info("ONet", $"对端回 accept（发 interact hello 后 {elapsedMs}ms）"
                                  + $"—— 主动方向的 SCP / sync_secure / interact 全部完成（手机已认这台 PC）");

                // [*] 免交互的直接证据：手机 sg/g0.java 的两条快捷分支
                //   `keyType==2 && linkType!=CLOUD` 与 `linkType==USB` 都是**立即 return ACCEPT**，
                //   中间不经过任何 UI。凡出现「数秒才 accept」就说明手机仍在弹授权框
                //   （linkType/keyType 没生效，或被 env 强制回 WLAN/1）。
                if (elapsedMs >= 2000)
                {
                    _log.Warn("ONet", $"accept 延迟 {elapsedMs}ms —— 手机可能走了授权确认分支"
                                      + $"（当前声明 keyType={OnetCodec.SyncKeyType} / linkType={scp.EffectiveLinkType}"
                                      + $"（{DescribeLinkType(scp.EffectiveLinkType)}）；"
                                      + "未信任/首次连接声明 WLAN，由手机按正常流程确认；已信任的无感重连应声明 USB(3)）");
                }

                // 落「已确认配对」：这条只用于记录「手机确实认过这台 PC」。
                // [!] 它**不用来**切 reconnect 重连文本（手机不认那条，回 interact msg error），
                //   也不是免授权的凭据 —— 手机每次都用 sync 里的 keyType/linkType 重新判弹窗。
                if (scp.PeerDeviceId is { Length: > 0 } acceptedId)
                {
                    _kscStore.MarkConfirmed(acceptedId);
                    _log.Info("ONet", $"已记下配对确认：{acceptedId}（KSC 确认记录用于后续会话，不替代手机侧授权判定）");
                }

                if (scp.PeerIp is { Length: > 0 } acceptIp)
                {
                    InteractAccepted?.Invoke(acceptIp);
                }
            }
            else
            {
                _log.Warn("ONet", $"对端回 reject（发 interact hello 后 {elapsedMs}ms）—— 手机拒绝了这条主动连接。"
                                  + $"当前声明 keyType={OnetCodec.SyncKeyType} / linkType={OnetCodec.SyncLinkType}"
                                  + $"（{DescribeLinkType(OnetCodec.SyncLinkType)}）；"
                                  + (elapsedMs >= 19000
                                      ? "延迟≈20s ⇒ 弹窗超时，用户没点或手机没弹出来"
                                      : "延迟 <20s ⇒ 用户点了「拒绝」，或手机侧另有拦截"));
                if (scp.PeerIp is { Length: > 0 } rejectIp)
                {
                    ConnectRejected?.Invoke(rejectIp);
                }
            }

            return;
        }

        if (text is "interact hello" or "reconnect interact hello")
        {
            // 手机发的是**裸字节**（不套 ScpWrapData），并且只认 6 字节 ASCII "accept"/"reject"
            //（反编译实证：Arrays.equals(payload, "accept".getBytes(UTF_8))）。
            // 方向位 = scp.MyDirection|0x01（交互位）。**不要加 0x08**：实测 0x35 手机认，
            // 改成 0x3D 属于未验证的猜测（一轮真机成本高，不烧）。
            var acceptDir = (byte)(scp.MyDirection | 0x01);
            await SendSecureAsync(stream, acceptDir, Encoding.ASCII.GetBytes("accept"), scp, ct).ConfigureAwait(false);
            _log.Info("ONet", $"已回 {text} -> accept（dir=0x{acceptDir:X2}）");

            // 手机主动连过来这一趟本身就是「已配对」的实证，顺手落盘：
            // 之后我们主动拨号就能直接发 reconnect interact hello。
            if (scp.PeerDeviceId is { Length: > 0 } pairedId)
            {
                _kscStore.MarkConfirmed(pairedId);
                _log.Info("ONet", $"已记下配对确认：{pairedId}（下次拨号走 reconnect 重连文本，期望免二次授权）");
            }

            // [*] 关键一步：accept 之后手机只等 2000ms —— 它要的是 PC 反向 TCP 连它的 10153
            //   （CloudProbeConnection：连上即算通过，**不收发任何应用层数据**）。
            //   不做这一步，手机必定超时，然后回 "wlan connect failed, force do other connect" 并断开。
            if (scp.PeerIp is { Length: > 0 } ip)
            {
                _ = Task.Run(() => ProbePeerAsync(ip, ct), CancellationToken.None);
            }

            return;
        }

        _log.Info("ONet", $"未处理的通道文本：{LogSensitive.Text(Truncate(text, 200))}");
    }

    /// <summary>加密并发送一帧通道数据（body = 密文‖16B tag）。</summary>
    private async Task SendSecureAsync(NetworkStream stream, byte direction, byte[] plaintext, ScpSessionState scp, CancellationToken ct)
    {
        if (scp.ScpChannelKey is null || scp.ScpIvSpec is null)
        {
            return;
        }

        var body = ScpCrypto.EncryptChannel(scp.ScpChannelKey, scp.ScpIvSpec, plaintext);
        // 出站也要留方向位证据：interact 交互位是否带上，只看这行就能核
        var preview = Encoding.ASCII.GetString(plaintext, 0, Math.Min(plaintext.Length, 32));
        var isText = plaintext.Length > 0 && plaintext.Length <= 32 && preview.All(c => c is >= ' ' and <= '~');
        _log.Info("ONet", $"发 安全帧 dir=0x{direction:X2} 明文 {plaintext.Length}B"
                          + (isText ? $" text=\"{LogSensitive.Text(preview)}\"" : $" hex={LogSensitive.Hex(plaintext)}"));
        await SendFrameAsync(stream, direction, 0, body, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// `accept` 之后的反向探测：手机在 **10153** 上 listen，PC 主动连上即算配对通过
    /// （`CloudProbeConnection`：只 `accept()` 后完成 Deferred，**不收发任何应用层数据**）。
    /// 手机只等 2000ms，所以这里用短间隔重试几次；连上后稍等一下再断开。
    /// </summary>
    private async Task ProbePeerAsync(string ip, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 8 && !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                using var probe = new TcpClient();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(400);
                await probe.ConnectAsync(ip, 10153, timeout.Token).ConfigureAwait(false);

                _log.Info("ONet", $"反向探测成功：{ip}:10153（第 {attempt} 次）");
                await Task.Delay(300, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                if (attempt == 8)
                {
                    _log.Warn("ONet", $"反向探测 {ip}:10153 失败（{ex.GetType().Name}），手机可能没在监听");
                    return;
                }

                try
                {
                    await Task.Delay(120, ct).ConfigureAwait(false);
                }
                catch
                {
                    return;
                }
            }
        }
    }

    /// <summary>全是可打印 ASCII 时返回文本，否则 null（protobuf/二进制走不动这条）。</summary>
    private static string? TryReadText(byte[] data)    {
        if (data.Length == 0 || data.Length > 512)
        {
            return null;
        }

        foreach (var value in data)
        {
            if (value is < 0x20 or > 0x7e)
            {
                return null;
            }
        }

        return Encoding.ASCII.GetString(data);
    }

    /// <summary>
    /// 主动方向发 SCP ClientInit（`cmd=3`）。结构逐字节对照手机实发 135B
    /// （见 <see cref="OnetCodec.BuildScpClientInitData"/>），承诺值 = SHA-512(ClientFinish data)。
    /// </summary>
    private async Task SendClientInitAsync(NetworkStream stream, ScpSessionState scp, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref scp.ClientInitSent, 1, 0) != 0)
        {
            return;
        }

        var (privateKey, publicKey) = P256.GenerateKeyPair();
        scp.ScpPrivate = privateKey;

        scp.ScpServerPublicX = EncodeCoordinate(P256.ToBytes(publicKey.X));
        scp.ScpServerPublicY = EncodeCoordinate(P256.ToBytes(publicKey.Y));

        var random = new byte[32];
        RandomNumberGenerator.Fill(random);
        scp.ScpClientRandom = random;

        var ivSpec = new byte[16];
        RandomNumberGenerator.Fill(ivSpec);
        scp.ScpIvSpec = ivSpec;

        // 先造好 ClientFinish（承诺值就是对这串字节取哈希），确认了结构再发 ClientInit
        scp.ClientFinishData = OnetCodec.BuildScpClientFinishData(scp.ScpServerPublicX, scp.ScpServerPublicY, ivSpec);
        var commitment = SHA512.HashData(scp.ClientFinishData);

        var initData = OnetCodec.BuildScpClientInitData(random, commitment);
        scp.ScpClientInitData = initData;

        await SendFrameAsync(stream, scp.MyDirection, 0, OnetCodec.BuildPayload(3, initData), ct)
            .ConfigureAwait(false);

        _log.Info("ONet", $"已发 SCP ClientInit（cmd=3，{initData.Length}B）：随机数={Hex(random)} 承诺值={Hex(commitment)} 套件={OnetCodec.ScpSuite}");
        _log.Info("ONet", $"SCP 本端随机数={Hex(random)}");
        _log.Info("ONet", $"SCP 本端私钥={Hex(privateKey)}");
        _log.Info("ONet", $"SCP 本端公钥 X={Hex(scp.ScpServerPublicX)}（{scp.ScpServerPublicX.Length}B） Y={Hex(scp.ScpServerPublicY)}（{scp.ScpServerPublicY.Length}B）");
        _log.Info("ONet", $"SCP ivSpec={Hex(ivSpec)}");
    }

    /// <summary>
    /// 主动方向收到服务端的 ServerInit（`cmd=3`，data 的 <c>#1=3</c>）：
    /// 算出 ECDH → 派生通道密钥 → 发 ClientFinish（`cmd=4`）。
    /// </summary>
    private async Task HandleScpServerInitAsync(NetworkStream stream, byte[] serverInit, ScpSessionState scp, CancellationToken ct)
    {
        if (scp.ScpServerInitData is not null)
        {
            return;     // 对端重复发 ServerInit，忽略
        }

        if (scp.ScpPrivate is null || scp.ScpClientInitData is null || scp.ClientFinishData is null)
        {
            var preview = Convert.ToHexString(serverInit.AsSpan(0, Math.Min(serverInit.Length, 96))).ToLowerInvariant();
            _log.Warn("ONet", $"SCP ServerInit 来得太早（{serverInit.Length}B，前 96B={preview}）—— 本端 ClientInit 还没发出去");
            return;
        }

        if (!OnetCodec.TryParseScpServerInit(serverInit, out var serverRandom, out var pubX, out var pubY, out var suite))
        {
            var preview = Convert.ToHexString(serverInit.AsSpan(0, Math.Min(serverInit.Length, 96))).ToLowerInvariant();
            _log.Warn("ONet", $"SCP ServerInit 解析失败（{serverInit.Length}B，前 96B={preview}）");
            return;
        }

        scp.ScpServerInitData = serverInit;
        scp.ScpServerRandom = serverRandom;

        _log.Info("ONet", $"收到 SCP ServerInit（cmd=3，{serverInit.Length}B）：随机数={Hex(serverRandom)} 套件={suite}");
        _log.Info("ONet", $"SCP 对端公钥 X={Hex(pubX)} Y={Hex(pubY)}");

        var peer = new P256.Point(P256.ToInt(pubX), P256.ToInt(pubY));
        if (!P256.TryDeriveShared(scp.ScpPrivate, peer, out var sharedX))
        {
            _log.Warn("ONet", "SCP 对端公钥不在 P-256 曲线上，无法算共享密钥");
            return;
        }

        _log.Info("ONet", $"SCP 共享密钥 X={Hex(sharedX)}");

        try
        {
            // transcript 顺序与被动方向一致（client_init ‖ server_init），只是这次我们是 client
            var keys = ScpCrypto.DeriveSessionKeys(
                sharedX, scp.ScpClientInitData, serverInit, weAreServer: false);
            scp.ScpChannelKey = keys.ChannelKey;
            _log.Info("ONet", $"SCP 通道密钥 GCM={Hex(keys.ChannelKey)}（收发同钥，nonce=ivSpec[0:12]）");
            _log.Info("ONet", $"SCP 方向密钥 client={Hex(keys.ClientSecret)} server={Hex(keys.ServerSecret)}");
            PrepareUplinkCandidates(keys, serverInit, sharedX, scp.ScpClientInitData, serverInit, weAreServer: false, scp);
        }
        catch (Exception ex)
        {
            _log.Warn("ONet", $"SCP 通道密钥派生失败：{ex.GetType().Name}: {ex.Message}");
            return;
        }

        await SendFrameAsync(stream, scp.MyDirection, 0, OnetCodec.BuildPayload(4, scp.ClientFinishData), ct)
            .ConfigureAwait(false);
        _log.Info("ONet", $"已发 SCP ClientFinish（cmd=4，{scp.ClientFinishData.Length}B）：公钥 X={Hex(scp.ScpServerPublicX)} Y={Hex(scp.ScpServerPublicY)} ivSpec={Hex(scp.ScpIvSpec ?? Array.Empty<byte>())}");
    }

    /// <summary>
    /// 攒「上行钥匙试解」的候选集合。握手完成时调用一次。
    ///
    /// <para><b>key 候选</b>：UKey2 派生的每一路 32B 材料（<c>ClientSecret</c> / <c>ServerSecret</c> /
    /// <c>EncodeKey</c> / <c>DecodeKey</c> / <c>ChannelKey</c>）以及它们的前 16B / 后 16B ——
    /// 手机端 <c>tf.d1.a</c> 是 <c>eVarC.k().a.getEncoded()</c>，长度取决于 KeyGenerator
    /// 用的是 AES-128 还是 AES-256，两种都覆盖。</para>
    ///
    /// <para><b>nonce 候选</b>：<c>s2/e.java:510 this.g = ServerInit.getIvSpec()</c>，
    /// 而我方 <c>TryParseScpClientInit</c> 不解析该字段 ⇒ 把对端 ServerInit 的**每个 16B
    /// 滑动窗口**都当候选，字段只要是连续 16B 就必然落在某个窗口里；再补上各方 ivSpec。</para>
    /// </summary>
    private void PrepareUplinkCandidates(ScpCrypto.ScpSessionKeys keys, byte[]? peerServerInit,
        byte[] sharedX, byte[]? clientInitData, byte[]? serverInitData, bool weAreServer, ScpSessionState scp)
    {
        // 每次新握手都丢掉上一轮的候选钥匙；否则旧 _uplinkKey 会挡住这一轮的候选试解。
        // 环境变量显式注入的钥匙仍然优先保留。
        _uplinkKey = AfUplinkCrypto.TryLoadFromEnvironment();
        _appCipherOk = false;

        var keyCandidates = new List<byte[]>();

        void AddKey(byte[]? material, int offset, int length)
        {
            if (material is null || material.Length < offset + length || length is not (16 or 32))
            {
                return;
            }

            var slice = material[offset..(offset + length)];
            foreach (var existing in keyCandidates)
            {
                if (existing.AsSpan().SequenceEqual(slice))
                {
                    return;
                }
            }

            keyCandidates.Add(slice);
        }

        void AddSet(ScpCrypto.ScpSessionKeys set)
        {
            foreach (var material in new[]
                     {
                         set.ClientSecret, set.ServerSecret, set.EncodeKey, set.DecodeKey, set.ChannelKey,
                     })
            {
                AddKey(material, 0, material?.Length ?? 0);
                AddKey(material, 0, 16);
                AddKey(material, 16, 16);
            }
        }

        AddSet(keys);

        // 第二套：ikm 不做 SHA256。手机端 `s2/e.java:683` 的 `this.h` 是原始 ECDH X，
        //   `s2/c.a()` 就是 KeyAgreement.generateSecret()。两套都塞给 GCM oracle 判定，
        //   不靠推断（详见 ScpCrypto.DeriveSessionKeys 里 hashSharedSecret 的注释）。
        var alternativeApplied = false;
        try
        {
            var alt = ScpCrypto.DeriveSessionKeys(
                sharedX,
                clientInitData ?? Array.Empty<byte>(),
                serverInitData ?? Array.Empty<byte>(),
                weAreServer,
                hashSharedSecret: false);
            AddSet(alt);
            alternativeApplied = true;
        }
        catch (Exception ex)
        {
            _log.Warn("ONet", $"上行候选：第二套（未哈希 ikm）派生失败：{ex.GetType().Name}: {ex.Message}");
        }

        _uplinkKeyCandidates = keyCandidates;

        var ivCandidates = new List<byte[]>();
        if (peerServerInit is { Length: > 0 })
        {
            ivCandidates.AddRange(AfUplinkCrypto.BuildIvCandidates(peerServerInit, scp.ScpIvSpec));
        }
        else if (scp.ScpIvSpec is { Length: > 0 })
        {
            ivCandidates.AddRange(AfUplinkCrypto.BuildIvCandidates(scp.ScpIvSpec, scp.ScpIvSpec));
        }

        _uplinkIvCandidates = ivCandidates;
        Interlocked.Exchange(ref _uplinkCrackAttempts, 0);   // 新一轮握手 ⇒ 允许再试一次

        _log.Info("ONet", $"上行钥匙候选就绪（{scp.PeerIp ?? "?"}）：{keyCandidates.Count} 个 key × "
                          + $"{ivCandidates.Count} 个 nonce（含"
                          + (alternativeApplied ? "「哈希/未哈希」两套 ikm" : "仅哈希 ikm")
                          + "），等第一条 payloadKind=0x04 帧试解");
    }

    /// <summary>
    /// 主动方向的 sync_secure：把我们自己的 SyncSecure 加密发过去（被动方向是手机先发、我们回）。
    /// KSC 按对端 deviceId 持久化，和被动方向共用同一套 —— 换角色不该换密钥。
    /// </summary>
    private async Task SendClientSyncSecureAsync(NetworkStream stream, ScpSessionState scp, CancellationToken ct)
    {
        if (scp.ScpChannelKey is null || scp.ScpIvSpec is null)
        {
            _log.Warn("ONet", "SCP 通道密钥没就绪，跳过主动方向的 SyncSecure");
            return;
        }

        if (Interlocked.CompareExchange(ref scp.ClientSecureSent, 1, 0) != 0)
        {
            return;
        }

        var peerId = scp.PeerDeviceId;
        if (string.IsNullOrEmpty(peerId))
        {
            _log.Warn("ONet", "不知道对端 deviceId，SyncSecure 的 KSC 无法按对端持久化（先用本机 id 当键）");
            peerId = LocalDeviceId;
        }
        else
        {
            scp.PeerDeviceId = peerId;
        }

        // 「本轮之前手机已经接受过这台 PC」——决定后面发 interact hello 还是 reconnect interact hello。
        // 用 IsConfirmed 而不是「KSC 存在」：KSC 只要跑一次 SyncSecure 就会建出来，
        // 拿它当已配对会把首次连接也算进去（首次必须让手机弹一次授权，这是正常的）。
        // 必须在 GetOrCreate 之前查：它没有记录时会立刻建一条（未确认）。
        var wasPaired = _kscStore.IsConfirmed(peerId);
        Interlocked.Exchange(ref scp.PeerWasPaired, wasPaired ? 1 : 0);

        var entry = _kscStore.GetOrCreate(peerId);
        var ksc = Convert.FromHexString(entry.Ksc);
        var kscAlias = Convert.FromHexString(entry.Alias);

        var reply = OnetCodec.BuildScpSyncSecure(LocalDeviceId, ksc, kscAlias);
        await SendSecureAsync(stream, scp.CipherDirection, reply, scp, ct).ConfigureAwait(false);
        _log.Info("ONet", $"已发 SyncSecure（主动方向）：本机 deviceId={LocalDeviceId} ksc={Hex(ksc)} kscAlias={Hex(kscAlias)}（按对端 {peerId} 持久化；"
                          + (wasPaired ? "该对端此前已配对 → 本轮按重连处理" : "首次见到该对端 → 本轮按首次配对处理（手机可能弹一次授权）")
                          + "）");
    }

    /// <summary>
    /// 回应 SCP ClientInit（`cmd=3`）：解析出手机的随机数与承诺值（那 64B **不是公钥**），
    /// 生成我们自己的 P-256 临时密钥对与 32B 随机数，按抓包结构回 ServerInit。
    /// </summary>
    private async Task RespondScpInitAsync(NetworkStream stream, byte[] clientInit, ScpSessionState scp, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref scp.ScpResponded, 1, 0) != 0)
        {
            return;
        }

        scp.ScpClientInitData = clientInit;
        var suite = OnetCodec.ScpSuite;

        if (OnetCodec.TryParseScpClientInit(clientInit, out var clientRandom, out var commitment, out var parsedSuite))
        {
            scp.ScpClientRandom = clientRandom;
            suite = parsedSuite;
            _log.Info("ONet", $"SCP ClientInit：随机数={Hex(clientRandom)} 承诺值={Hex(commitment)} 套件={suite}");
        }
        else
        {
            // 主动拨号时这一条可能是**对方的 ServerInit**（它把自己当 SCP server），结构完全不同。
            // 把前 96 字节打出来，一轮真机就能定性该由谁发 ClientInit，不用再猜。
            var preview = Convert.ToHexString(clientInit.AsSpan(0, Math.Min(clientInit.Length, 96))).ToLowerInvariant();
            _log.Warn("ONet", $"SCP cmd=3 按 ClientInit 解析失败（{clientInit.Length}B，前 96B={preview}）"
                              + " —— 若这条是对方主动发起的 ServerInit，则应该由我们发 ClientInit");
            _log.Warn("ONet", "SCP cmd=3 解析失败，仍按抓包结构回 ServerInit");
        }

        var (privateKey, publicKey) = P256.GenerateKeyPair();
        scp.ScpPrivate = privateKey;

        // 坐标按 DER INTEGER 正规编码：去掉前导 0，最高位为 1 时才补 0x00。
        // 实测（2026-10-27）：无脑补 0x00 或该补不补都会出问题 ——
        //   - X 最高位为 1 却不补 -> 手机报 "Point encoding must use only non-negative integers"；
        //   - Y 最高位为 0 却补了 -> 手机重新序列化 ServerInit 后 transcript 与我们的不一致，密钥对不上。
        scp.ScpServerPublicX = EncodeCoordinate(P256.ToBytes(publicKey.X));
        scp.ScpServerPublicY = EncodeCoordinate(P256.ToBytes(publicKey.Y));

        var random = new byte[32];
        RandomNumberGenerator.Fill(random);
        scp.ScpServerRandom = random;

        scp.ScpServerInitData = OnetCodec.BuildScpServerInitData(random, scp.ScpServerPublicX, scp.ScpServerPublicY);
        var payload = OnetCodec.BuildPayload(3, scp.ScpServerInitData);
        await SendFrameAsync(stream, scp.MyDirection, 0, payload, ct).ConfigureAwait(false);

        // 诊断用：临时私钥/随机数只写本地日志，便于离线复算（一次性密钥，连接结束即作废）
        _log.Info("ONet", $"SCP 本端随机数={Hex(random)}");
        _log.Info("ONet", $"SCP 本端私钥={Hex(privateKey)}");
        _log.Info("ONet", $"SCP 本端公钥 X={Hex(scp.ScpServerPublicX)}（{scp.ScpServerPublicX.Length}B） Y={Hex(scp.ScpServerPublicY)}（{scp.ScpServerPublicY.Length}B）");
        _log.Info("ONet", $"已回 SCP ServerInit（cmd=3，套件 {suite}）");
    }

    /// <summary>
    /// 收到 ClientFinish（`cmd=4`）：手机的真实临时公钥在这里。
    /// 算出 ECDH 共享密钥后跑候选搜索（确认值判 KDF，密文帧判布局）。
    /// </summary>
    private void HandleScpClientFinish(byte[] clientFinish, ScpSessionState scp)
    {
        if (scp.ScpPrivate is null || scp.ScpClientRandom is null || scp.ScpServerRandom is null
            || scp.ScpServerInitData is null || scp.ScpClientInitData is null)
        {
            return;
        }

        if (!OnetCodec.TryParseScpClientFinish(clientFinish, out var clientPublic, out var ivSpec))
        {
            _log.Warn("ONet", "SCP ClientFinish 解析失败，无法做 ECDH");
            return;
        }

        scp.ScpClientPublic = clientPublic;
        scp.ScpIvSpec = ivSpec;
        var peer = new P256.Point(
            P256.ToInt(clientPublic.AsSpan(0, 32)),
            P256.ToInt(clientPublic.AsSpan(32, 32)));

        _log.Info("ONet", $"SCP 对端公钥 X={Hex(clientPublic.AsSpan(0, 32).ToArray())} Y={Hex(clientPublic.AsSpan(32, 32).ToArray())}");
        _log.Info("ONet", $"SCP ivSpec={Hex(ivSpec)}");

        if (!P256.TryDeriveShared(scp.ScpPrivate, peer, out var sharedX))
        {
            _log.Warn("ONet", "SCP 对端公钥不在 P-256 曲线上，无法算共享密钥");
            return;
        }

        _log.Info("ONet", $"SCP 共享密钥 X={Hex(sharedX)}");

        var material = new ScpCrypto.ScpMaterial(
            ClientRandom: scp.ScpClientRandom,
            ServerRandom: scp.ScpServerRandom,
            ClientPublicRaw: clientPublic,
            ServerPublicRaw: Concat(scp.ScpServerPublicX, scp.ScpServerPublicY),
            SharedX: sharedX,
            Confirm: ivSpec,
            ClientInitData: scp.ScpClientInitData,
            ServerInitData: scp.ScpServerInitData);

        scp.ScpMaterial = material;

        // 按已解出的链条派生通道密钥（官方实现同款），并把结果记日志
        try
        {
            var keys = ScpCrypto.DeriveSessionKeys(
                sharedX, scp.ScpClientInitData, scp.ScpServerInitData, weAreServer: true);
            scp.ScpChannelKey = keys.ChannelKey;
            _log.Info("ONet", $"SCP 通道密钥 GCM={Hex(keys.ChannelKey)}（收发同钥，nonce=ivSpec[0:12]）");
            _log.Info("ONet", $"SCP 方向密钥 client={Hex(keys.ClientSecret)} server={Hex(keys.ServerSecret)}");
            PrepareUplinkCandidates(keys, scp.ScpServerInitData, sharedX, scp.ScpClientInitData, scp.ScpServerInitData, weAreServer: true, scp);
        }
        catch (Exception ex)
        {
            _log.Warn("ONet", $"SCP 通道密钥派生失败：{ex.GetType().Name}: {ex.Message}");
        }

        // 全量材料写日志：即使这次没命中，也能离线复算
        foreach (var line in ScpCrypto.Describe(material))
        {
            _log.Info("ONet", "SCP 材料 " + line);
        }

        RunScpSearch(scp);
    }

    /// <summary>跑一遍候选搜索并把结论写日志（密文帧每来一个就重跑，直到命中）。</summary>
    private void RunScpSearch(ScpSessionState scp)
    {
        if (scp.ScpMaterial is null || scp.ScpSolved || scp.ScpCipherFrames.Count == 0 || scp.ScpCipherFrames.Count > 6)
        {
            return;
        }

        var frames = scp.ScpCipherFrames.Count > 4
            ? scp.ScpCipherFrames.GetRange(0, 4)
            : scp.ScpCipherFrames.ToList();

        List<string> report;
        try
        {
            report = ScpCrypto.Search(scp.ScpMaterial, frames);
        }
        catch (Exception ex)
        {
            _log.Warn("ONet", $"SCP 候选搜索异常：{ex.GetType().Name}: {ex.Message}");
            return;
        }

        foreach (var line in report)
        {
            _log.Info("ONet", "SCP " + line);
        }

        scp.ScpSolved = report.Any(line => line.StartsWith("***", StringComparison.Ordinal));
    }

    private static string Hex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();

    /// <summary>
    /// 32B 大端坐标 -> DER INTEGER 字节串：去掉前导 0；若最高位为 1（会被解释成负数）则补一个 0x00。
    /// 长度因此可能是 32B 或 33B，与官方 PC 的行为一致。
    /// </summary>
    private static byte[] EncodeCoordinate(byte[] raw)
    {
        var start = 0;
        while (start < raw.Length - 1 && raw[start] == 0)
        {
            start++;
        }

        var span = raw.AsSpan(start);
        if (span[0] < 0x80)
        {
            return span.ToArray();
        }

        var padded = new byte[span.Length + 1];
        span.CopyTo(padded.AsSpan(1));
        return padded;
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var result = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, result, 0, a.Length);
        Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
        return result;
    }

    private static async Task SendFrameAsync(NetworkStream stream, byte direction, uint flags, byte[] payload, CancellationToken ct)    {
        var buffer = OnetCodec.Encode(direction, flags, payload);
        await stream.WriteAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private void Report(string peer, OnetCodec.Frame frame, ScpSessionState scp)    {
        // 加密帧（SCP 之后）payload 不是合法 protobuf，按密文处理
        var hasEnvelope = OnetCodec.TryParsePayload(frame.Payload, out var cmd, out var data);

        if (!hasEnvelope)
        {
            if (scp.ScpChannelKey is null)
            {
                _log.Info("ONet", $"帧 dir=0x{frame.Direction:X2} len={frame.Payload.Length}（密文）{Convert.ToHexString(frame.Payload).ToLowerInvariant()}");

                // 还没拿到通道密钥时才需要穷举（老路径）；一旦解出就不再跑
                scp.ScpCipherFrames.Add((frame.Direction, frame.Payload));
                RunScpSearch(scp);
            }
            else
            {
                // 把密文也打出来：万一还解不开，可以离线换 transcript 形式复算
                _log.Info("ONet", $"帧 dir=0x{frame.Direction:X2} len={frame.Payload.Length}（通道密文）{Convert.ToHexString(frame.Payload).ToLowerInvariant()}");
            }

            FrameReceived?.Invoke(this, new OnetFrameEventArgs(peer, frame.Direction, 0, frame.Payload));
            return;
        }

        var text = TryUtf8(data);
        _log.Info("ONet", $"帧 dir=0x{frame.Direction:X2} len={frame.Payload.Length} cmd={cmd} data={data.Length}B");

        if (!string.IsNullOrEmpty(text))
        {
            _log.Info("ONet", "  " + LogSensitive.Text(Truncate(text, 600)));
        }
        else if (cmd is not (OnetCodec.CmdDeviceInfo or OnetCodec.CmdVersion or OnetCodec.CmdNegotiate or OnetCodec.CmdSetIv))
        {
            // 未知 cmd（例如高版本手机的 cmd=3 SCP 协商）：把原始字节打出来，便于离线解析
            _log.Info("ONet", "  hex=" + LogSensitive.Hex(data));
        }

        FrameReceived?.Invoke(this, new OnetFrameEventArgs(peer, frame.Direction, cmd, data));
    }

    private static string? TryUtf8(byte[] data)
    {
        if (data.Length < 2 || data[0] != (byte)'{' && data[0] != (byte)'[')
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(data);
        }
        catch
        {
            return null;
        }
    }

    private static string Truncate(string value, int max)
    {
        return value.Length <= max ? value : value[..max] + "…";
    }

    /// <summary>linkType 数字 → 名字（<c>zf.x0.c</c>）。</summary>
    private static string DescribeLinkType(int linkType) => linkType switch
    {
        OnetCodec.ScpLinkTypeP2p => "P2P",
        OnetCodec.ScpLinkTypeWlan => "WLAN",
        OnetCodec.ScpLinkTypeCloud => "CLOUD",
        OnetCodec.ScpLinkTypeUsb => OnetCodec.OfficialUsbLinkTypeEnabled ? "USB(历史兼容)" : "USB(官方互联已停用)",
        OnetCodec.ScpLinkTypeSpp => "SPP",
        _ => "?"
    };

    /// <summary>从二进制帧里抽出可打印片段（DBR 帧体里含明文 JSON），用于日志取证。</summary>
    private static string ExtractPrintable(byte[] body)
    {
        var builder = new StringBuilder(body.Length);
        var run = new StringBuilder();

        void Flush()
        {
            if (run.Length >= 4)
            {
                builder.Append(run).Append(' ');
            }

            run.Clear();
        }

        foreach (var b in body)
        {
            if (b is >= 0x20 and < 0x7F)
            {
                run.Append((char)b);
            }
            else
            {
                Flush();
            }
        }

        Flush();
        return builder.ToString().Trim();
    }

    public void Dispose()
    {
        var listener = _listener;
        _listener = null;

        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // 忽略
        }

        try
        {
            listener?.Stop();
        }
        catch
        {
            // 忽略
        }

        _cts?.Dispose();
        _cts = null;
    }
}

/// <summary>一帧事件参数。</summary>
public sealed class OnetFrameEventArgs : EventArgs
{
    public OnetFrameEventArgs(string peer, byte direction, int cmd, byte[] payload)
    {
        Peer = peer;
        Direction = direction;
        Cmd = cmd;
        Payload = payload;
    }

    public string Peer { get; }

    public byte Direction { get; }

    public int Cmd { get; }

    public byte[] Payload { get; }
}
