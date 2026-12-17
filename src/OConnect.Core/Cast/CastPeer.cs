// ─── OConnect/ OConnect.Core / 投屏媒体面 ────────────────────────
//
// 为什么这里有一整个独立文件：`OdmfServer` 只负责 ODMF 信令（配对 + transport
// 隧道加解密），媒体面（WebRTC）是另一件事，混在一起会让两边都改不动。
//
// 【方向】**PC 是 offer 的一方，手机是 answer 的一方，且只收不发**（视频 recvonly）。
//    这不是猜的：官方抓包里 PairSuccess 之后
//    631ms 出现一个 6526B 的加密帧（= SDP offer），88ms 后手机回 5294B（= answer）。
//
// 【三条 m-line，缺一不可】video(H.264, recvonly) + application(SCTP) + 可选 audio。
//    `m=application` 是手机侧业务信令的载体：手机的 `interaction` / `ROTATION` /
//    `REMOTE_DISCONNECT` 在媒体建链后全走 DataChannel（`OdmfEngine.sendDataWithDataChannel`
//    -> `NearTransportBus` -> `PeerConnectionClient.odmfe`）；7236 只是建链前的回退路径。
//    没有这条 m-line，手机永远到不了 `MEDIA_CONNECTED`，也就永远不会发 interaction。
//
// 【format 为什么手写 H.264】`rtpmap` / `fmtp` 三个参数必须与手机期望的一致：
//    `packetization-mode=1`  = 允许 FU-A 分片（手机屏投过来每帧都远超 MTU，必然分片）
//    `profile-level-id=42e01f` = Constrained Baseline（手机端编码器最保守的一档）
//    `level-asymmetry-allowed=1` = 允许收发等级不对称（libwebrtc 的常规要求）
//    少了这三样，手机可能在 answer 里把 H.264 协商歪，甚至直接 reject 这条 m-line。
//
// 【为什么不处理音频】投屏先只做画面。多一条 m=audio 就多一处协商失败的可能，
//   等视频稳定了再把 `CreateOfferAsync(withAudio: true)` 打开（届时 UI 层才能接 AudioGraph）。
//
// 【为什么选 SIPSorcery】纯托管实现，ICE / DTLS / SRTP / H.264 解包都在包里，不带 native dll。
//   版本锁定 **10.0.17**：它提供 `lib/net8.0`，net10.0 向上兼容消费（没有 net10 专属资产）。
//   代价是打破了 Core「零 NuGet 依赖」的老约定 —— 2026-10-31 由用户拍板同意引入。
//
//   [!] 别照着仓库里的 example 抄：`WebRTCReceiver/Program.cs` 用的
//   `pc.OnVideoFrameReceived` 在当前版本已经不存在了。RTCPeerConnection 继承自
//   `RTPSession`，实际能用的接收事件是 `OnRtpPacketReceived`（见下方「H.264 解包」注释）。
// ──────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using SIPSorcery.Net;

namespace OConnect.Core.Cast;

/// <summary>
/// 投屏会话的对端：一条 ODMF transport 隧道上承载的 WebRTC 连接（PC 侧）。
///
/// 生命周期由 <see cref="OdmfServer"/> 驱动：
/// <code>
/// var offer = await peer.CreateOfferAsync();      // 配对成功后立刻调用
/// await peer.SetRemoteAnswerAsync(answerSdp);     // 手机回 answer 后
/// peer.AddRemoteCandidate(...);                   // 手机的 ICE 候选（可能多条）
/// </code>
/// 外部只需要把 <see cref="LocalCandidateReady"/> 发出去、把收到的 answer/candidate 喂回来。
/// </summary>
public sealed class CastPeer : IDisposable
{
    /// <summary>本端收集到一条 ICE 候选。参数：(候选串, sdpMid, sdpMLineIndex)。</summary>
    public event Action<string, string, ushort>? LocalCandidateReady;

    /// <summary>
    /// 收到一个完整的视频访问单元（**Annex-B**，已带 00 00 00 01 起始码，关键帧前已补 SPS/PPS）。
    /// 参数：(字节流, 是否关键帧, RTP 时间戳)。UI 层可以直接投给解码器 / MediaStreamSource。
    ///
    /// [!] 第三个参数是 **90 kHz 时钟的原始 RTP 时间戳**，不是毫秒：
    ///   送 <c>MediaStreamSample</c> 时要自己换算成 <c>TimeSpan</c>（见
    ///   <c>OConnect.App.Services.CastSessionService</c>）。之所以原样透传而不在这里算好，
    ///   是因为 PTS 的差值才是稳定的（绝对值每帧 Sony 都可能从随机初值开始），
    ///   后期如果要做抖动缓冲，上层也需要原始刻度。
    /// </summary>
    public event Action<byte[], bool, uint>? VideoAccessUnit;

    /// <summary>
    /// 收到一个 **Opus 音频包**（已去掉 RTP 头，就是原始 Opus 帧）。(opus 数据, RTP 时间戳)
    ///
    /// <para>[!] 这个事件只在 offer 里带了 <c>m=audio</c> 时才会有内容
    /// （见 <see cref="CreateOfferAsync"/> 的 <c>withAudio</c>）；否则手机压根不会发音频。</para>
    ///
    /// <para>参数里的 RTP 时间戳是 **48 kHz** 时钟（音频轨的时钟频率），与视频的 90 kHz 不同，
    /// 不能混用同一个换算。</para>
    /// </summary>
    public event Action<byte[], uint>? AudioPacket;

    /// <summary>
    /// 一个视频访问单元因 **RTP 丢包/乱序** 被判为残缺，整帧被丢弃（**没有进解码器**）。
    ///
    /// <para>UI 收到后必须回到「等下一个关键帧」：残缺帧一旦送进解码器，错误会沿 P 帧参考链
    /// 一直传下去，直到手机下一次打 IDR。我们的日志里手机 IDR 极稀少（采样到的
    /// `#60/#120/…/#1920` 全是 P 帧），所以「花一下」实际会持续十几秒。</para>
    ///
    /// <para>触发时本类还会顺手发一个 RTCP PLI 请求关键帧（见 <see cref="RequestKeyFrame"/>），
    /// 手机若响应，恢复时间就从「十几秒」缩短到「一个 RTT」。</para>
    /// </summary>
    public event Action? FrameDropped;

    /// <summary>
    /// 视频分辨率确定（从码流里的 SPS 解析出来）。参数：(宽, 高)。
    /// 通常在**第一个关键帧**之后触发，也就是真正的第一帧之前 —— UI 靠它在 Show 之前就知道窗口该多大。
    /// </summary>
    public event Action<uint, uint>? VideoSizeChanged;

    /// <summary>内部状态变化（ICE / PeerConnection），仅用于打日志。</summary>
    public event Action<string>? PeerLog;

    /// <summary>
    /// WebRTC DataChannel 打开（= ICE + DTLS + SCTP 三件套全通，手机那边就是
    /// <c>MEDIA_CONNECTED</c>）。手机紧接着会从这里发 <c>{"COMMAND":"interaction"}</c>。
    /// </summary>
    public event Action? DataChannelOpen;

    /// <summary>DataChannel 收到一条文本消息（手机发来的 interaction / ROTATION / REMOTE_DISCONNECT 等）。</summary>
    public event Action<string>? DataChannelMessage;

    /// <summary>
    /// 是否先把本地 ICE 候选**攒着不发**。默认为 true，由调用方在 offer 发出后调
    /// <see cref="FlushLocalCandidates"/> 一次性放出去。
    ///
    /// 为什么必须拦截：`setLocalDescription` 一跑完 SIPSorcery 就会异步吐候选，
    /// 不拦的话第一条 candidate 会**早于 offer 到达手机**（2026-10-31 11:08 真机日志里
    /// candidate 比 offer 早 74ms）。手机在拿到 offer 之前收到一条无法归属到任何
    /// m-line 的候选，轻则丢弃、重则直接把整条 transportbus 销毁 —— 这正是那条
    /// 连接在 offer 发出后 19ms 就被 RST 的最可疑解释。
    /// 官方时序也是 **pc_codec -> offer -> (answer 之后才轮到候选)**。
    /// </summary>
    public bool HoldLocalCandidates { get; private set; } = true;

    /// <summary>被 <see cref="HoldLocalCandidates"/> 拦下来的候选。</summary>
    private readonly List<(string Candidate, string Mid, ushort Index)> _pendingCandidates = new();

    /// <summary>
    /// 手机送来的远端候选**在 answer 装载之前**先攒这里。
    ///
    /// 手机是「answer 一发出就紧跟 candidate」，两条帧挨着到；只要我们的
    /// <c>setRemoteDescription</c> 稍慢一点，候选就会先落地。SIPSorcery 在没有
    /// remote description 时喂候选行为不确定（丢、或按空 m-line 表索引），
    /// 所以统一攒到 <see cref="SetRemoteAnswer"/> 成功之后再一次性灌进去。
    /// </summary>
    private readonly List<(string Candidate, string Mid, int Index)> _pendingRemoteCandidates = new();

    private readonly object _pendingLock = new();

    /// <summary>是否已经装载过手机的 answer（远端候选要等它之后才能灌）。</summary>
    private bool _remoteDescriptionSet;

    // H.264 的 Payload Type：官方用的也是动态档（≥96），这里取 102 只是约定值，
    // 真正的约束是「必须在 96..127 且与 SDP 里的 m=video 列表一致」。
    private const int H264PayloadId = 102;

    /// <summary>Opus 的 RTP 载荷类型。111 是 WebRTC 里的惯例值（48 kHz / 2ch）。</summary>
    private const int OpusPayloadId = 111;

    private const string H264Rtpmap = "H264/90000";
    private const string H264Fmtp = "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f";

    private RTCPeerConnection? _pc;

    /// <summary>
    /// H.264 解包器。**有状态**（跨 RTP 包重组 FU-A），所以必须整个会话共用一个实例，
    /// 且它的 <c>ProcessRTPPayload</c> 不是线程安全的 —— 只在
    /// <see cref="OnRtpPacket"/> 里调用，而那个回调由 RTP 接收线程串行触发。
    /// </summary>
    private readonly H264Depacketiser _depacket = new();

    /// <summary>
    /// SPS/PPS 缓存。见 <see cref="H264ParameterSets"/> 文件头「为什么关键帧前面必须有参数集」。
    /// </summary>
    private readonly H264ParameterSets _parameterSets = new();

    /// <summary>
    /// 与手机业务层对话的那条 DataChannel。见 <see cref="EnsureDataChannelAsync"/>：
    /// 必须在 <c>createOffer</c> 之前建，SDP 里才会出现 <c>m=application</c>。
    /// </summary>
    private RTCDataChannel? _dataChannel;

    /// <summary>
    /// 手机自己开的那条 DataChannel（SIPSorcery 的 <c>ondatachannel</c> 回调）。
    /// 手机的发送路径固定走它自己建的通道，所以 **收** 手机消息要挂在这条上，见
    /// <see cref="EnsureDataChannelAsync"/>。
    /// </summary>
    private RTCDataChannel? _remoteDataChannel;

    /// <summary>DataChannel 打开事件只抛一次（本地通道与手机通道都会触发 onopen）。</summary>
    private int _dataChannelOpenNotified;

    private int _frames;

    /// <summary>累计收到的视频 RTP 包数（诊断用：区分「手机不发了」与「我们解不出帧」）。</summary>
    private long _rtpPackets;

    /// <summary>累计收到的音频 RTP 包数（诊断用：区分「手机不发音频」与「我们解不出」）。</summary>
    private long _audioPackets;

    /// <summary>上一个 RTP 包的序号。见 <see cref="OnRtpPacket"/> 里的连续性检查。</summary>
    private ushort _lastSeq;

    /// <summary>是否已经有上一个序号（第一包之前没有可比对的对象）。</summary>
    private bool _hasLastSeq;

    /// <summary>
    /// 当前正在重组的访问单元里出现过序号断层 = 这一帧残缺。
    /// marker 到达（访问单元结束）时才判定并整帧丢弃 —— 见 <see cref="OnRtpPacket"/>。
    /// </summary>
    private bool _frameBroken;

    /// <summary>当前正在重组的访问单元的 RTP 时间戳（同一帧的所有分片共用）。</summary>
    private uint _frameTimestamp;

    /// <summary>是否已经有 <see cref="_frameTimestamp"/>（第一帧之前无从比较）。</summary>
    private bool _frameHasTimestamp;

    /// <summary>因残缺被整帧丢弃的数量（诊断：&gt;0 就说明链路上真的在丢包）。</summary>
    private long _brokenFrames;

    /// <summary>手机发流的 SSRC（PLI 的 media source）。从第一个 RTP 包头学。</summary>
    private uint _mediaSsrc;

    /// <summary>PLI 限流：两次请求之间至少隔这么久。手机可能对每个 PLI 都打一个 IDR，别刷爆它。</summary>
    private const int KeyFrameRequestMinIntervalMs = 250;

    private long _lastKeyFrameRequestTicks;

    /// <summary>确实发出过 PLI 的次数（0 + 有丢包 = 反射没找到发送入口）。</summary>
    private int _keyFrameRequests;

    /// <summary>RTCP 发送失败/不可用的 Warn 只打一次。</summary>
    private bool _rtcpUnavailableLogged;

    /// <summary>缓存的 RTCP 原始发送方法。见 <see cref="ResolveSendRtcpRaw"/>。</summary>
    private System.Reflection.MethodInfo? _sendRtcpRaw;

    /// <summary>是否已经找过 <see cref="_sendRtcpRaw"/>（找过但为 null = 这个版本没有）。</summary>
    private bool _sendRtcpResolved;

    private uint _width;
    private uint _height;
    private bool _disposed;

    /// <summary>
    /// 生成待发的 offer。返回的是裸 SDP 文本，外面再按官方信封包一层
    /// <c>{"cmd":"send","msg":"{\"type\":\"offer\",\"sdp\":…}"}</c>（包装在 <see cref="OdmfServer"/> 里做）。
    ///
    /// 调用时机：**PairSuccess 之后立刻发**。<c>interaction</c> 不是 offer 的前置条件，
    /// 恰恰相反 —— 它是手机在 <c>MEDIA_CONNECTED</c>（ICE/DTLS 通了）之后，
    /// 从 **DataChannel** 发出来的（<c>b2/y.java:253</c> + <c>i2/h.java:n()</c>）。
    /// 所以这里必须先把 DataChannel 建进 offer，否则手机永远到不了 MEDIA_CONNECTED。
    /// </summary>
    public async Task<string> CreateOfferAsync(bool withAudio = false)
    {
        EnsurePeerConnection(withAudio);

        var pc = _pc!;

        // [*] 数据通道必须在 createOffer 之前建好：SIPSorcery 靠 DataChannels 非空
        //   才会在 SDP 里写出 m=application + a=sctp-port，手机也才肯接受 SCTP。
        //   顺序反过来的话 setLocalDescription 会直接报 DataChannelTransportNotSupported。
        await EnsureDataChannelAsync().ConfigureAwait(false);

        // [*] 必须用 RecvOnly：我们只要收手机推过来的画面，不往外发。
        //   写成 SendRecv 的话，libwebrtc 那侧就有可能等着 our SSRC 出流。
        var offer = pc.createOffer(null);
        await pc.setLocalDescription(offer).ConfigureAwait(false);

        var hasApp = offer.sdp.Contains("m=application", StringComparison.Ordinal);
        PeerLog?.Invoke($"已生成 offer（{offer.sdp.Length}B，{(withAudio ? "视频+音频" : "仅视频")}，"
                        + $"m=application {(hasApp ? "有" : "缺失 [!]")}）");
        return offer.sdp;
    }

    /// <summary>建一条有序 DataChannel。标签随便取：手机侧是 <c>onDataChannel</c> 被动接收，不认标签。</summary>
    private async Task EnsureDataChannelAsync()
    {
        var pc = _pc;
        if (_dataChannel is not null || pc is null)
        {
            return;
        }

        // [!!] 手机**也会自己开一条** DataChannel：`PeerConnectionClient.createPeerConnectionInternal`
        //   里对 cast（f538odmfc=true、非 ONLY_AUDIO）无条件调 `b()` -> `createDataChannel`，
        //   answerer 同样执行。两条通道的 SCTP stream id 按 DTLS 角色分配（我们是 client=偶数，
        //   手机是 server=奇数），所以手机 `odmfe` 发出来的 interaction 落在**手机自己那条**上。
        //   只订阅本地通道的 onmessage 会永远收不到 —— 必须把 ondatachannel 也挂上。
        pc.ondatachannel += remote =>
        {
            PeerLog?.Invoke($"[DC] 手机打开了它自己的 DataChannel（label={remote.label}, id={remote.id}）"
                            + "—— interaction 会从这条进来");
            _remoteDataChannel = remote;
            AttachChannelHandlers(remote);
        };

        // ordered=true 与手机的 DataChannelParameters 一致（TransportBusHelper 里是
        // new DataChannelParameters(true, -1, -1, ...)）；协议名留空即可。
        var dc = await pc.createDataChannel("odmf", new RTCDataChannelInit
        {
            ordered = true,
        }).ConfigureAwait(false);

        AttachChannelHandlers(dc);
        _dataChannel = dc;
        PeerLog?.Invoke($"[DC] 已创建 DataChannel（label=odmf, ordered=true, negotiated=false）");
    }

    /// <summary>
    /// 给 DataChannel 挂收/发回调。本地通道和手机通道都要挂：
    /// 本地通道收的是「手机按 stream 0 发回来的」，手机通道收的是它自己（stream 1）发的。
    /// </summary>
    private void AttachChannelHandlers(RTCDataChannel dc)
    {
        dc.onopen += () =>
        {
            // 两条通道都会 onopen，只抛一次，避免 OdmfServer 重复打日志。
            if (System.Threading.Interlocked.Exchange(ref _dataChannelOpenNotified, 1) == 0)
            {
                DataChannelOpen?.Invoke();
            }

            PeerLog?.Invoke("[DC] DataChannel 已打开 —— 手机的 interaction 会走这里过来");
        };

        dc.onclose += () => PeerLog?.Invoke($"[DC] DataChannel 已关闭（id={dc.id}）");

        dc.onerror += error => PeerLog?.Invoke($"[DC] DataChannel 错误（id={dc.id}）：{error}");

        // [!] data 是原始 UTF-8 字节；手机发的是文本帧（binary=false），直接解成字符串。
        dc.onmessage += (_, protocol, data) =>
        {
            string text;
            try
            {
                text = System.Text.Encoding.UTF8.GetString(data);
            }
            catch (Exception)
            {
                return;
            }

            DataChannelMessage?.Invoke(text);
        };
    }

    /// <summary>
    /// 从 DataChannel 发一条 UTF-8 文本。返回 false = 通道还没开（或已关），调用方需要自己决定重试。
    /// **发**固定走本地通道（手机把观察者挂在收到的那条 = 我们这条）；**收**两条都挂
    /// （见 <see cref="AttachChannelHandlers"/>）。走 7236 的裸对象会被手机的 Java 分发器丢掉。
    /// </summary>
    public bool SendDataChannel(string text)
    {
        // 发只走**本地**通道（stream 0）：手机把观察者挂在它收到的 webrtc 通道（我们这条）上。
        // 手机自己那条（stream 1）只用于它发、我们收 —— 往那边写它没有观察者，等于白写。
        var dc = _dataChannel;
        if (dc is null || dc.readyState != RTCDataChannelState.open)
        {
            var remote = _remoteDataChannel;
            PeerLog?.Invoke($"[DC] 发送失败：本地通道{(dc is null ? "未创建" : $"状态 {dc.readyState}")}，"
                            + $"手机通道 {(remote is null ? "未建立" : remote.readyState.ToString())}");
            return false;
        }

        try
        {
            dc.send(text);
            return true;
        }
        catch (Exception ex)
        {
            PeerLog?.Invoke($"[DC] 发送异常：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 从 DataChannel 发一条**二进制**（UIBC 输入帧走这条：手机收到后进
    /// <c>OdmfDataListener.onBinaryData</c>，再交给 <c>WindowsUibcPolicy</c>）。
    ///
    /// 与文本帧共用同一条 SCTP 通道，通道本身支持 PPID 区分，手机侧
    /// <c>DataChannel.Buffer.binary</c> 会判出来。
    /// </summary>
    public bool SendDataChannel(byte[] data)
    {
        var dc = _dataChannel;
        if (dc is null || dc.readyState != RTCDataChannelState.open)
        {
            return false;
        }

        try
        {
            dc.send(data);
            return true;
        }
        catch (Exception ex)
        {
            PeerLog?.Invoke($"[DC] 二进制发送异常：{ex.Message}");
            return false;
        }
    }

    /// <summary>累计收到的 RTP 包数（只统计视频）。用来区分「手机不发了」和「我们解不出帧」。</summary>
    public long RtpPacketCount => System.Threading.Interlocked.Read(ref _rtpPackets);

    /// <summary>
    /// 累计收到的**音频** RTP 包数。为 0 说明手机根本没往这条 m=audio 上发
    /// （多半是它没开音频采集，或者 answer 里把 audio 拒了），而不是我们解不出来。
    /// </summary>
    public long AudioPacketCount => System.Threading.Interlocked.Read(ref _audioPackets);

    /// <summary>PeerConnection 是否处于 connected（媒体面活着）。</summary>
    public bool IsConnected => _pc?.connectionState == RTCPeerConnectionState.connected;

    /// <summary>
    /// 把 <see cref="HoldLocalCandidates"/> 攒下的候选全部放出去，之后产生的候选直通。
    /// 调用点：offer 发出去之后。
    /// </summary>
    public void FlushLocalCandidates()
    {
        List<(string Candidate, string Mid, ushort Index)> snapshot;
        lock (_pendingLock)
        {
            snapshot = new List<(string, string, ushort)>(_pendingCandidates);
            _pendingCandidates.Clear();
            HoldLocalCandidates = false;
        }

        PeerLog?.Invoke($"放行本地 ICE 候选：{snapshot.Count} 条（offer 已发出）");
        foreach (var item in snapshot)
        {
            LocalCandidateReady?.Invoke(item.Candidate, item.Mid, item.Index);
        }
    }

    /// <summary>手机的 answer 回来后调用。</summary>
    public void SetRemoteAnswer(string sdp)
    {
        var pc = _pc;
        if (pc is null)
        {
            PeerLog?.Invoke("[!] 收到 answer 但还没有 offer（时序异常），已忽略");
            return;
        }

        var result = pc.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.answer,
            sdp = sdp,
        });

        PeerLog?.Invoke($"已装载手机 answer（{sdp.Length}B），setRemoteDescription -> {result}");

        // answer 落地后把之前攒下的远端候选灌进去（手机紧跟 answer 就发候选，常见顺序）
        List<(string Candidate, string Mid, int Index)> pending;
        lock (_pendingLock)
        {
            _remoteDescriptionSet = true;
            pending = new List<(string, string, int)>(_pendingRemoteCandidates);
            _pendingRemoteCandidates.Clear();
        }

        if (pending.Count > 0)
        {
            PeerLog?.Invoke($"补灌远端候选 {pending.Count} 条（answer 之前就先到了）");
            foreach (var item in pending)
            {
                AddRemoteCandidateCore(item.Candidate, item.Mid, item.Index);
            }
        }
    }

    /// <summary>
    /// 喂一条手机的 ICE 候选。
    ///
    /// [!] 官方在 offer 之前就可能有候选产生，这里允许「先到先挂」：answer 还没装载时
    ///   先攒进 <see cref="_pendingRemoteCandidates"/>，等 <see cref="SetRemoteAnswer"/>
    ///   之后统一灌（SIPSorcery 在没有 remote description 时喂候选行为不确定）。
    /// </summary>
    /// <param name="candidate">候选串，允许不带 <c>candidate:</c> 前缀（这里会补）。</param>
    public void AddRemoteCandidate(string candidate, string? sdpMid, int sdpMLineIndex)
    {
        if (_pc is null || string.IsNullOrWhiteSpace(candidate))
        {
            return;
        }

        var mid = string.IsNullOrEmpty(sdpMid) ? string.Empty : sdpMid;

        lock (_pendingLock)
        {
            if (!_remoteDescriptionSet)
            {
                _pendingRemoteCandidates.Add((candidate, mid, sdpMLineIndex));
                PeerLog?.Invoke($"远端候选先到（answer 还没装载），暂存第 {_pendingRemoteCandidates.Count} 条");
                return;
            }
        }

        AddRemoteCandidateCore(candidate, mid, sdpMLineIndex);
    }

    private void AddRemoteCandidateCore(string candidate, string sdpMid, int sdpMLineIndex)
    {
        var pc = _pc;
        if (pc is null)
        {
            return;
        }

        var text = candidate.Trim();
        if (!text.StartsWith("candidate:", StringComparison.Ordinal))
        {
            text = "candidate:" + text;
        }

        // [!!] 段数不足的候选串会让 SIPSorcery 内部按空格切分时下标越界，
        //   而那个异常会冒到上层把整条 7236 连接拆掉。这一层再兜一次（调用方也有校验）。
        if (!text.Contains(" typ ", StringComparison.Ordinal))
        {
            PeerLog?.Invoke($"[!] 丢弃形状不对的远端候选（缺 typ）：{text}");
            return;
        }

        try
        {
            pc.addIceCandidate(new RTCIceCandidateInit
            {
                candidate = text,
                sdpMid = string.IsNullOrEmpty(sdpMid) ? null : sdpMid,
                // 库里是 ushort；外面传 int 是为了容错（JSON 里可能是负数 / 越界值）
                sdpMLineIndex = (ushort)Math.Clamp(sdpMLineIndex, 0, ushort.MaxValue),
            });
        }
        catch (Exception ex)
        {
            // 单条候选喂不进去不该影响整场投屏
            PeerLog?.Invoke($"[!] addIceCandidate 失败（已忽略）：{ex.Message}");
        }
    }

    public void Close()
    {
        try
        {
            _pc?.Close("cast session ended");
        }
        catch
        {
            // 关连接失败不影响主流程
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Close();
        try
        {
            _pc?.Dispose();
        }
        catch
        {
            // 同上
        }
    }

    private void EnsurePeerConnection(bool withAudio)
    {
        if (_pc is not null)
        {
            return;
        }

        // 不配 iceServers => 只收集本机 host 候选。投屏本来就是局域网对口局域网，
        // 拉 STUN 反而会多出几百毫秒的往返，还会把公网 srflx 候选也塞进 SDP（手机不一定能连）。
        var pc = new RTCPeerConnection();

        // 视频：唯一的一条 m=video，H.264 单编码
        var h264 = new SDPAudioVideoMediaFormat(SDPMediaTypesEnum.video, H264PayloadId, H264Rtpmap, H264Fmtp);
        var win = new MediaStreamTrack(
            SDPMediaTypesEnum.video,
            false,
            new List<SDPAudioVideoMediaFormat> { h264 },
            MediaStreamStatusEnum.RecvOnly);
        pc.addTrack(win);

        if (withAudio)
        {
            // Opus 48k 双声道（WebRTC 音频的必选编码）。手机侧把声音往 PC 送的唯一通路
            // 就是这条 m=audio —— 没有它，手机会按 `audioPath=0`（PC 出声）去协商，
            // 却发现对端没有音频 m-line，结果什么都不发（用户感受＝「没声音」）。
            //
            // a=fmtp 带上 useinbandfec=1/stereo=1：手机端 libwebrtc 会照它决定是否带
            // 带内 FEC，局域网偶尔丢一个包时听感差别很明显。
            var opus = new SDPAudioVideoMediaFormat(
                SDPMediaTypesEnum.audio,
                OpusPayloadId,
                "opus/48000/2",
                "useinbandfec=1;stereo=1;minptime=10");
            pc.addTrack(new MediaStreamTrack(
                SDPMediaTypesEnum.audio,
                false,
                new List<SDPAudioVideoMediaFormat> { opus },
                MediaStreamStatusEnum.RecvOnly));
        }

        pc.onicecandidate += candidate =>
        {
            if (candidate is null)
            {
                return;
            }

            // ToString()/candidate 都是不含 "candidate:" 前缀的属性行本体，发出去时由信令层包装。
            // [*] sdpMid 不能留空（"id":"" 会让手机找不到对应的 m-line）—— 真机日志里实测过：
            //   SIPSorcery 在某些候选上不带 sdpMid，此时退回到 m-line 序号的字符串形式。
            var mid = string.IsNullOrEmpty(candidate.sdpMid)
                ? candidate.sdpMLineIndex.ToString()
                : candidate.sdpMid;
            var idx = candidate.sdpMLineIndex;
            var text = candidate.candidate ?? string.Empty;

            // 攒也不是白攒：判断和入队必须**在同一个 lock 里**完成。
            // 如果先在锁外读一次 HoldLocalCandidates、再进锁入队，Flush 刚好卡在两者之间时
            // 这条候选会被塞进已经清空且再没人认领的队列里，从此丢掉。
            var held = false;
            lock (_pendingLock)
            {
                if (HoldLocalCandidates)
                {
                    _pendingCandidates.Add((text, mid, idx));
                    held = true;
                }
            }

            if (!held)
            {
                LocalCandidateReady?.Invoke(text, mid, idx);
            }
        };

        pc.oniceconnectionstatechange += state => PeerLog?.Invoke($"ICE 状态 -> {state}");
        pc.onconnectionstatechange += state => PeerLog?.Invoke($"Peer 状态 -> {state}");
        pc.onicecandidateerror += (candidate, error) =>
            PeerLog?.Invoke($"ICE 候选错误：{error} / {candidate}");

        // H.264 解包：见 <see cref="OnRtpPacket"/>。
        pc.OnRtpPacketReceived += OnRtpPacket;

        _pc = pc;
    }

    /// <summary>
    /// RTP 包 -> 视频访问单元。
    ///
    /// [!] 字段名是从 10.0.17 的 DLL 元数据核对出来的：**序号叫 <c>SequenceNumber</c>
    ///   不是 <c>SeqNum</c>**（老版本 / 网上很多例子写 SeqNum，照抄会编译不过）。
    ///
    /// <see cref="H264Depacketiser"/> 负责三种 H.264 RTP 载荷：
    ///   单 NAL（type 1..23）、STAP-A（24）、FU-A（28，跨包重组），
    ///   输出时已经拼好 Annex-B 起始码，所以 UI 可以直接丢给解码器。
    ///   返回值 <c>null</c> = 这一帧还没收全（普通现象，不是错误）。
    /// </summary>
    private void OnRtpPacket(System.Net.IPEndPoint remote, SDPMediaTypesEnum media, RTPPacket packet)
    {
        if (_disposed)
        {
            return;
        }

        // 音频：Opus 的 RTP 载荷就是**一整个 Opus 包**（没有分片、没有 FU-A 那种重组），
        // 所以这里不需要 depacketiser，直接原样丢给上层解码即可。
        // 时间戳是 48 kHz 时钟，与视频的 90 kHz 不同，别混用。
        if (media == SDPMediaTypesEnum.audio)
        {
            var audioPayload = packet.Payload;
            if (audioPayload is { Length: > 0 })
            {
                var n = System.Threading.Interlocked.Increment(ref _audioPackets);

                // 【Phase-1 取证】前几包 + 每 500 包打一次：包长/PT/SSRC 能直接证明「手机发了」
                // 且「发到的是这一条连接」，不用再去抓包。
                if (n <= 3 || n % 500 == 0)
                {
                    PeerLog?.Invoke($"[AUDIO] 音频包 #{n} PT={packet.Header.PayloadType} "
                                    + $"SSRC={packet.Header.SyncSource} {audioPayload.Length}B "
                                    + $"ts={packet.Header.Timestamp}");
                }

                AudioPacket?.Invoke(audioPayload, packet.Header.Timestamp);
            }

            return;
        }

        if (media != SDPMediaTypesEnum.video)
        {
            return;
        }

        System.Threading.Interlocked.Increment(ref _rtpPackets);

        try
        {
            // [!!!] 序号连续性检查（2026-11-05 新增，治「有概率花屏」）。
            //
            //   SIPSorcery 的 H264Depacketiser **只看 marker bit** 判「这一帧收全了」：
            //   FU-A 中间丢一个分片，它照样会把残缺的 AU 吐出来交给解码器。
            //   1080p 的关键帧 40~100 KB = 30~80 个 RTP 包，局域网上偶尔丢一个完全正常
            //   ⇒ 表现就是「偶发花屏」，而且错误会沿 P 帧参考链一直传到下一个 IDR。
            //
            //   规则：序号不是「上一个 +1」就算断层。乱序到达的旧包同样会让分片顺序错乱、
            //   拼出的 AU 一样是坏的，所以宁可多丢一帧，也不要把坏帧送进解码器。
            var seq = packet.Header.SequenceNumber;

            if (_mediaSsrc == 0)
            {
                // PLI 的 media source 必须是手机发流的 SSRC，否则手机不认。
                _mediaSsrc = packet.Header.SyncSource;
            }

            if (_hasLastSeq && seq != (ushort)(_lastSeq + 1))
            {
                _frameBroken = true;
            }

            _lastSeq = seq;
            _hasLastSeq = true;

            // [!!!] 帧边界兜底：如果上一帧的 **marker 包**自己丢了，depacketiser 就不会给出
            //   「帧结束」信号，`_frameBroken` 会一直挂着，把后面所有帧都吃掉（画面永久黑）。
            //   RTP 时间戳变化 = 新帧开始，此时把上一帧的残缺标记就地结算掉。
            if (_frameHasTimestamp
                && packet.Header.Timestamp != _frameTimestamp
                && _frameBroken)
            {
                DropBrokenFrame();
            }

            _frameTimestamp = packet.Header.Timestamp;
            _frameHasTimestamp = true;

            using var ms = _depacket.ProcessRTPPayload(
                packet.Payload,
                packet.Header.SequenceNumber,
                packet.Header.Timestamp,
                packet.Header.MarkerBit,
                out var isKeyFrame);

            if (ms is null || ms.Length == 0)
            {
                return;    // 分片没到齐，等下一包
            }

            // [!!!] 残缺帧整帧丢弃 —— 绝不进解码器。
            //   ① 让 UI 回到「等关键帧」，否则后面的 P 帧会接着糟蹋画面；
            //   ② 主动要一个 IDR，别等手机自然打（实测它极少打）。
            if (_frameBroken)
            {
                DropBrokenFrame();
                return;
            }

            _frames++;

            try
            {
                // [*] 先抽参数集再补：顺序反了的话，第一个关键帧就漏 #SPS/PPS。
                _parameterSets.Scan(ms.ToArray());
                AnnounceVideoSizeIfNeeded();

                var au = _parameterSets.EnsureInBand(ms.ToArray(), isKeyFrame);
                VideoAccessUnit?.Invoke(au, isKeyFrame, packet.Header.Timestamp);
            }
            catch (Exception)
            {
                // 单个访问单元处理失败不要影响后续帧
            }

            // [*] 前 3 帧全打，之后每 60 帧打一条：真机上「首帧 OK 然后静默」到底是
            //   手机不发了还是我们解不出来，只能靠这个间隔判断（见 OdmfServer 的空闲日志）。
            if (_frames <= 3 || _frames % 60 == 0)
            {
                PeerLog?.Invoke($"[FRAME] 视频帧 #{_frames} {(isKeyFrame ? "关键帧" : "P帧")} {ms.Length}B"
                                + $"（RTP 累计 {_rtpPackets} 包）");
            }
        }
        catch (Exception)
        {
            // 单包解包失败（码流损坏 / 序错）不能把整个 RTP 接收线程带崩
        }
    }

    /// <summary>
    /// 结算一个残缺帧：清标记、记账、通知 UI 回到「等关键帧」、请求 IDR。
    ///
    /// 调用点有两个（见 <see cref="OnRtpPacket"/>）：marker 到达时正常结算，
    /// 以及「上一帧的 marker 自己丢了」时由时间戳变化兜底结算。
    /// </summary>
    private void DropBrokenFrame()
    {
        _frameBroken = false;

        var broken = System.Threading.Interlocked.Increment(ref _brokenFrames);

        if (broken <= 5 || broken % 30 == 0)
        {
            PeerLog?.Invoke($"[LOSS] 第 {broken} 帧残缺（RTP 序号断层），整帧丢弃并请求关键帧"
                            + $"（RTP 累计 {_rtpPackets} 包）");
        }

        FrameDropped?.Invoke();
        RequestKeyFrame();
    }

    /// <summary>
    /// 请求手机立刻打一个 IDR（RTCP PLI，RFC 4585 §6.3.1）。
    ///
    /// <para>为什么需要它：日志里手机的关键帧只出现在 `#1`（采样到的 `#60…#1920` 全是 P 帧），
    /// 所以「丢了包就等自然 IDR」等于等十几秒。PLI 是 WebRTC 的标准手段，收到它的编码器
    /// 会立刻产出一个关键帧。</para>
    ///
    /// <para>[!] 为什么用反射发：SIPSorcery 不同小版本里 RTCP 发送入口的签名不一样
    /// （`SendRtcpRaw(byte[])` / 带 `IPEndPoint` 的重载 / 也可能只是 internal），
    /// 直接写死会在**编译期**就炸。这里按名字找 `SendRtcpRaw(byte[])`，找不到就 Warn 一次 ——
    /// 「发不出去只是恢复慢，绝不拖累收流」，这个取舍比「编译不过白烧一轮」划算得多。</para>
    /// </summary>
    /// <summary>
    /// 对外请求一个关键帧（RTCP PLI）。给显示层用：追帧时若队列里没有可跳的 IDR，
    /// 就靠它催手机尽快出一个，否则只能一直等（手机 IDR 很稀少）。
    /// 内部有节流（<see cref="KeyFrameRequestMinIntervalMs"/>），重复调用不会刷爆手机。
    /// </summary>
    public void RequestKeyFrameNow() => RequestKeyFrame();

    private void RequestKeyFrame()
    {
        if (_pc is null || _disposed || _mediaSsrc == 0)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - _lastKeyFrameRequestTicks < KeyFrameRequestMinIntervalMs)
        {
            return;    // 一次丢包可能连着坏好几帧，别让手机被 PLI 刷爆
        }

        _lastKeyFrameRequestTicks = now;

        if (!TrySendRtcpRaw(BuildPictureLossIndication(_mediaSsrc)))
        {
            return;
        }

        _keyFrameRequests++;

        if (_keyFrameRequests <= 5 || _keyFrameRequests % 20 == 0)
        {
            PeerLog?.Invoke($"[PLI] 已请求关键帧（第 {_keyFrameRequests} 次，mediaSsrc=0x{_mediaSsrc:X8}）");
        }
    }

    /// <summary>
    /// 手写一个 12 字节的 RTCP PLI（PSFB，FMT=1）。
    /// <code>
    ///  0                   1                   2                   3
    ///  0 1 2 3 4 5 6 7 8 9 0 1 2 3 4 5 6 7 8 9 0 1 2 3 4 5 6 7 8 9 0 1
    /// +-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
    /// |V=2|P|  FMT=1  |   PT=206      |          length=2             |
    /// +-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
    /// |                     SSRC of packet sender                     |
    /// +-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
    /// |            SSRC of media source（手机发流的 SSRC）            |
    /// +-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
    /// </code>
    ///
    /// 自己写而不用 <c>RTCPFeedback</c> 类：那个类的 PLI 构造要 <c>PSFBFeedbackTypesEnum</c>，
    /// 多引一个类型就多一处版本差异风险，而这里只有 12 个字节。
    /// </summary>
    private static byte[] BuildPictureLossIndication(uint mediaSsrc)
    {
        var packet = new byte[12];
        packet[0] = 0x81;      // V=2, P=0, FMT=1 (PLI)
        packet[1] = 206;       // PT=206 (PSFB)
        packet[2] = 0x00;      // length = 2（32-bit 字数 - 1）
        packet[3] = 0x02;

        // SSRC of packet sender：我们没有给手机发视频，填 0（手机只看 media source）。
        packet[4] = 0;
        packet[5] = 0;
        packet[6] = 0;
        packet[7] = 0;

        packet[8] = (byte)(mediaSsrc >> 24);
        packet[9] = (byte)(mediaSsrc >> 16);
        packet[10] = (byte)(mediaSsrc >> 8);
        packet[11] = (byte)mediaSsrc;

        return packet;
    }

    /// <summary>把 RTCP 原始包塞给 SIPSorcery；入口签名见 <see cref="RequestKeyFrame"/> 的说明。</summary>
    private bool TrySendRtcpRaw(byte[] packet)
    {
        if (_pc is null)
        {
            return false;
        }

        if (!_sendRtcpResolved)
        {
            _sendRtcpResolved = true;
            _sendRtcpRaw = ResolveSendRtcpRaw(_pc.GetType());
        }

        if (_sendRtcpRaw is null)
        {
            if (!_rtcpUnavailableLogged)
            {
                _rtcpUnavailableLogged = true;
                PeerLog?.Invoke("[PLI] 这个 SIPSorcery 版本没有可用的 SendRtcpRaw(byte[]) —— "
                                + "关键帧请求发不出去，丢包后只能等手机自己打 IDR");
            }

            return false;
        }

        try
        {
            _sendRtcpRaw.Invoke(_pc, new object[] { packet });
            return true;
        }
        catch (Exception ex)
        {
            if (!_rtcpUnavailableLogged)
            {
                _rtcpUnavailableLogged = true;
                PeerLog?.Invoke($"[PLI] 发送 RTCP 失败：{ex.GetBaseException().Message}");
            }

            // 只失败一次就放弃这条路（后面继续发也只是刷日志）。
            _sendRtcpRaw = null;
            return false;
        }
    }

    /// <summary>在 <see cref="RTCPeerConnection"/> 的继承链上找 <c>SendRtcpRaw(byte[])</c>。</summary>
    private static System.Reflection.MethodInfo? ResolveSendRtcpRaw(Type type)
    {
        const System.Reflection.BindingFlags Flags =
            System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance;

        foreach (var method in type.GetMethods(Flags))
        {
            if (!string.Equals(method.Name, "SendRtcpRaw", StringComparison.Ordinal))
            {
                continue;
            }

            var ps = method.GetParameters();

            if (ps.Length == 1 && ps[0].ParameterType == typeof(byte[]))
            {
                return method;
            }
        }

        return null;
    }

    /// <summary>
    /// 分辨率只在拿到 SPS 之后才可能有，且**每 Resolution 只报一次**。
    /// 手机转屏会产生新的 SPS（宽高互换），那时必须再报一次 —— UI 据此重新套用窗口策略。
    /// </summary>
    private void AnnounceVideoSizeIfNeeded()
    {
        if (!_parameterSets.TryGetResolution(out var width, out var height))
        {
            return;
        }

        if (_width == (uint)width && _height == (uint)height)
        {
            return;
        }

        _width = (uint)width;
        _height = (uint)height;

        PeerLog?.Invoke($"[SIZE] 视频分辨率 {width}×{height}（来自 SPS）");
        VideoSizeChanged?.Invoke(_width, _height);
    }
}
