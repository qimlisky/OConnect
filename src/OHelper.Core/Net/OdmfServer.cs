using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using OHelper.Core.Cast;
using OHelper.Core.Infrastructure;

namespace OHelper.Core.Net;

/// <summary>
/// ODMF 信令服务端（TCP 7236）—— 投屏链路的第二跳。
///
/// 链路位置（实证见 `docs/投屏-完整链路实证-2026-10-30.md` §3/§4）：
/// <code>
///   手机点「投屏」-> 手机经 DataBus 发 req_odmf_key（加密，我方读不出）
///                 -> 我方回 rsp_odmf_key（含 server_ip / port=7236 / odmf_auth_info）
///                 -> 手机 340ms 后 SYN 到 7236  <- 本类接住
///                 -> 明文 JSON 四步（OdmfAuthRequest / OdmfAuthResponse / AuthSuccess / PairSuccess）
///                 -> 之后才是 WebRTC（STUN + DTLS1.2 + SRTP）
/// </code>
///
/// **本轮把握手做完了**（2026-10-30 23:5x，依据官方 `odmf.dll` 反汇编，见
/// `docs/反编译报告-投屏准入与ODMF.md` 与本文件 §KDF 注释）：
/// <list type="number">
///   <item>发 <c>OdmfAuthRequest</c>；</item>
///   <item>收 <c>OdmfAuthResponse</c>，用 ECDH 共享密钥解它带来的 <c>encrypt_cipher</c>
///         （8 字节明文 + 16 字节 GCM tag）——**解得开就说明 KDF 对了**，里面应是我们的 8 位 odmf id；</item>
///   <item>回 <c>AuthSuccess</c>：明文是 <c>{"id","key"}</c> 的 pretty JSON（88B，**没有 timestamp 键**），
///         用同一把共享密钥 AES-256-GCM 加密，AAD = 外层 JSON 的 timestamp（13 个 ASCII 数字）；</item>
///   <item>收到手机的二进制 transport 首帧后回 <c>PairSuccess</c>。</item>
/// </list>
///
/// 帧格式（两个方向同一种，逐字节抓包+TCP 重组确认）：
/// <list type="bullet">
///   <item><c>[2B 大端长度][body]</c>，两个方向一致；</item>
///   <item>配对前 body 是 JSON；配对后是 transport 密文帧 <c>[1B 0x01][13B ASCII ts][12B nonce][密文||16B tag]</c>
///         （手机在我们发包的间隙还会发明文 <c>{"cmd":"ping"}</c>）。</item>
/// </list>
/// </summary>
public sealed class OdmfServer : IDisposable
{
    /// <summary>官方固定 7236（`rsp_odmf_key` 的 <c>port</c> 字段与手机 SYN 目标一致）。</summary>
    public const int DefaultPort = 7236;

    /// <summary>GCM 认证标签固定 16 字节（官方密文长度算术上唯一自洽，见反编译报告 §(5)）。</summary>
    private const int TagSize = 16;

    /// <summary>官方 <c>local_user_name</c> 固定值（手机侧硬编码同一串）。</summary>
    private const string UserName = "heycast_odmf";

    /// <summary>
    /// 单帧 body 的合理上界。官方实测最大 428B（<c>OdmfAuthResponse</c>），这里给 16KB 余量；
    /// 超过即判定帧头错位，直接打现场而不是继续等（见 <c>DrainFramesAsync</c> 的注释）。
    /// </summary>
    private const int MaxFrameLength = 16 * 1024;

    /// <summary>7236 同时在线的连接上限（正常一轮投屏手机只会开 2~4 条，给足余量）。</summary>
    private const int MaxOpenConnections = 32;

    /// <summary>
    /// rsp_odmf_key 发出后允许该来源连接 7236 的宽限时间；覆盖手机缓存 auth_info 约 336 秒后才拨 7236 的场景，
    /// 活跃 DataBus 会话期间还会额外放行当前对端 IP。
    /// </summary>
    private static readonly TimeSpan AuthorizedPeerTtl = TimeSpan.FromMinutes(10);

    /// <summary>未认证握手阶段的超时（正常实测手机 340ms 内连上并完成认证）。</summary>
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    private readonly LogService _log;
    private readonly int _port;

    /// <summary>
    /// offer 里要不要带 <c>m=audio</c>（默认开）。env <c>OHELPER_CAST_AUDIO=0</c> 关闭。
    ///
    /// <para>关掉的用途只有一个：怀疑「多一条 m-line 让手机协商失败」时做对照实验 ——
    /// 关掉就回到 2026-11-06 之前「只有 video + SCTP」的行为。</para>
    /// </summary>
    private static readonly bool CastAudioEnabled =
        Environment.GetEnvironmentVariable("OHELPER_CAST_AUDIO") != "0";

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    /// <summary>
    /// 有任何一条连接**走完 ODMF 四步**（收到手机 transport 帧并回了 PairSuccess）后置 true。
    /// 注意：**不是**「解开手机密文」就置 true —— 见 <see cref="HasAuthenticatedSession"/>。
    /// </summary>
    private volatile bool _anyAuthenticated;

    /// <summary>
    /// 正在向 UI 供画面的那条连接。官方对**每条** 7236 连接都会单独起一个 PeerConnection
    /// （抓包里两条连接各有一轮 SET/offer/answer），所以可能要同时存在两个媒体面。
    /// 但 H.264 解码器只能吃一路流，后出现的第二路整帧丢弃 —— 见 <see cref="ForwardVideo"/>。
    /// </summary>
    private Session? _mediaSession;

    /// <summary>
    /// 正在向音频输出供包的那条连接。<b>它不一定等于 <see cref="_mediaSession"/></b>：
    /// 实测（2026-11-21 13:51）手机把视频开在一条 ODMF 连接（本机 :44448），
    /// 音频开在**另一条**（本机 :44456），旁路那条视频 0 包、音频 800 包。
    /// 旧实现让音频也过 <see cref="_mediaSession"/> 门，结果那 800 包全被丢掉，
    /// 日志还误报“手机一个音频包都没发”。音频按「先到达的那条」占用，与画面解耦。
    /// </summary>
    private Session? _audioSession;

    /// <summary>本轮「音频门已选定」这条日志只打一次，别每包刷。</summary>
    private bool _audioSessionLogged;

    /// <summary>
    /// 是否已经收到过手机的 SDP **answer** —— 本轮协商真正打通的唯一标志。
    /// 任何一条连接上收到 answer 都算（官方两条连接都会回）。
    /// </summary>
    private volatile bool _castAnswerReceived;

    /// <summary>
    /// 本轮收到过几条手机的 <c>interaction</c>。收尾日志用它把两种失败分开：
    /// 有过 interaction = 采集源起来过，卡在 offer/answer；
    /// 一条都没有 = 采集源根本没起来，问题在手机侧。
    /// </summary>
    private int _interactionsSeen;

    /// <summary>
    /// 本轮已经起过几轮**媒体协商**（每条已配对连接各起一轮，见 <see cref="StartMediaAsync"/>）。
    ///
    /// 用途：让每一轮的 offer 带一个不同的假设。手机对同一台 PC 会同时开好几条 7236 连接，
    /// 官方在**每条**连接上都独立跑一轮 SET/offer/answer（2026-10-31 抓包两条连接都是如此），
    /// 所以多出来的连接正好当并行的实验样本：
    ///   <list type="bullet">
    ///     <item>第 1 条（计数为奇数）：**只发 video** m-line；</item>
    ///     <item>第 2 条（计数为偶数）：**加上 audio m-line**。</item>
    ///   </list>
    ///   为什么怀疑缺 audio：官方 <c>odmf.dll</c> 是原生 **libwebrtc**（二进制里能翻到
    ///   <c>PeerConnectionClient::CreateOffer</c> / <c>GetSignalingWebrtcSocket</c> /
    ///   <c>stun:stun.l.google.com:19302</c>），它的 offer 一卷 6525B，而我们只有 ~700B。
    ///   libwebrtc 的全套 offer（多 codec + rtcp-fb + extmap + 音视频双 m-line）正好是这个量级；
    ///   如果手机端校验收发的 m-line 数量，只有一条 video 就会被它判为协商失败。
    ///   带 audio 的代价几乎为零（我们 recvonly，音频包不接也不解）。
    /// </summary>
    private int _castAttempts;

    /// <summary>
    /// 当前**已 accept、还没关闭**的 7236 连接条数（不要求已配对）。
    ///
    /// <para>[!!!] 为什么需要这个更粗的计数（2026-11-06 13:28 实证）：
    /// <see cref="HasLivePairedSession"/> 只统计「走到 PairSuccess」的连接，而手机从
    /// 「收到 rsp_odmf_key」到「PairRequest」之间有一个 **几十毫秒的空窗**：
    /// 13:28:19.742 发 rsp #1 → 20.301 手机连上（两条）→ 20.615 又发了 rsp #2
    /// （此刻还没配对，<see cref="HasLivePairedSession"/> 仍是 false）→ 20.680 手机在
    /// 两条连接上回 <c>REMOTE_DISCONNECT / Source Release</c>，**距 rsp #2 正好 65ms**，
    /// 与 2026-10-31 20:19 那次「延迟补发 65ms 后 Source Release」完全同形。
    /// 之后那条被顶掉的 CastWrapper 在 ~20s 后超时释放共享采集源，把**还在正常出画面**的
    /// 另一场投屏一起掐掉（13:28:41.678 <c>Release VirtualDisplay com.oplus.cast</c>，
    /// 画面当场冻结）。用户看到的就是「投上去二十秒又没了 / 再点投不上」。
    /// </para>
    /// <para>⇒ 判「还能不能再推 rsp」必须用这个计数：只要 7236 上有任何一条没关的连接，
    /// 再推 rsp 就一定会把手机那场投屏推倒重来。</para>
    /// </summary>
    private int _openConnections;

    /// <summary>最近一次 accept 7236 连接的时刻（UTC ticks），配合 <see cref="_openConnections"/> 判「新连接」。</summary>
    private long _lastAcceptTicks;

    private readonly object _castLock = new();

    /// <summary>
    /// 当前**已配对且仍活着**的 7236 会话表。
    ///
    /// 手机一次「投屏」会开好几条连接（真机见过 2～4 条），官方对**每一条**都单独跑一轮
    /// SET/offer/answer，所以这里不再挑「哪条才是真命天子」—— 谁配对成功谁就自己起一轮。
    /// 这张表的用途因此只剩两个：① 收尾时给每一条发 <c>bye</c>；
    /// ② 给 <c>OnetChannel</c> 判断还能不能推 <c>rsp_odmf_key</c>（见 <see cref="HasLivePairedSession"/>）。
    /// </summary>
    private readonly List<Session> _pairedSessions = new();

    /// <summary>
    /// 当前已配对且**连接还在**的条数。给 <c>OnetChannel</c> 当「要不要再推一次 rsp_odmf_key」的门槛：
    /// 每推一次手机就**整场重开**（新的 7236 连接 + 释放上一场的采集源），
    /// 这条数 &gt; 0 的时候就绝对不能再推。
    /// </summary>
    private int _pairedAlive;

    /// <summary>
    /// 已配对连接的「轮次序号」：每有一条连接走到 <c>PairSuccess</c> 就 +1。
    ///
    /// 用途：给 <c>OnetChannel</c> 判断「上一轮投屏是不是已经彻底结束了」。
    ///   `rsp_odmf_key` 的补发次数上限是按**一轮**设计的，而手机的 853 DataBus 会话
    ///   **跨轮存活**（投屏结束它不断），所以那个计数必须在换轮时清零，
    ///   否则第 4 次投屏就再也拿不到 rsp（老代码正是这么静默失效的）。
    /// </summary>
    private int _pairedEpoch;

    /// <summary>见 <see cref="_pairedEpoch"/>。</summary>
    public int PairedSessionEpoch => Volatile.Read(ref _pairedEpoch);

    /// <summary>
    /// 投屏**轮次**号（只在 <see cref="EnsureCastRoundStarted"/> 判定为新一轮时才 +1）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="PairedSessionEpoch"/> 的区别：后者按「每条连接配对成功」+1，
    /// 一轮投屏会开 2～4 条 7236，所以一轮能跳 2～4。UI 要的「这是不是我刚关掉的那一轮」必须用
    /// 这个稳定的轮次号 —— 否则第二条连接一配对就把「用户已关窗」这个判断冲掉了。
    /// </remarks>
    private int _castRoundId;

    /// <summary>见 <see cref="_castRoundId"/>。</summary>
    public int CastRoundId => Volatile.Read(ref _castRoundId);

    /// <summary>本轮投屏真正开始的时刻（UTC），用于退出自检判断「新一轮是不是收尾后立刻重放」。</summary>
    private long _castRoundStartedTicksUtc;

    /// <summary>见 <see cref="_castRoundStartedTicksUtc"/>。</summary>
    public DateTime CastRoundStartedUtc =>
        new(Interlocked.Read(ref _castRoundStartedTicksUtc), DateTimeKind.Utc);

    /// <summary>
    /// 最近一次收到手机「已结束」确认的时刻（UTC）：<c>bye_ack</c> 或 <c>REMOTE_DISCONNECT</c>。
    /// 给投屏退出自检用 —— 只关 PC 这一头不算干净，手机要回确认才算。
    /// </summary>
    private long _lastPhoneExitAckTicksUtc;

    /// <summary>手机退出确认累计次数（bye_ack + REMOTE_DISCONNECT）。</summary>
    private int _phoneExitAckCount;

    /// <summary>最近一次手机退出确认的来源：<c>bye_ack</c> / <c>REMOTE_DISCONNECT</c>。</summary>
    private string _lastPhoneExitAckSource = string.Empty;

    /// <summary>最近一次 <c>REMOTE_DISCONNECT</c> 的 error 字段（手机端给出的根因）。</summary>
    private string _lastRemoteDisconnectReason = string.Empty;

    /// <summary>见 <see cref="_lastPhoneExitAckTicksUtc"/>。</summary>
    public DateTime LastPhoneExitAckUtc =>
        new(Interlocked.Read(ref _lastPhoneExitAckTicksUtc), DateTimeKind.Utc);

    /// <summary>见 <see cref="_phoneExitAckCount"/>。</summary>
    public int PhoneExitAckCount => Volatile.Read(ref _phoneExitAckCount);

    /// <summary>见 <see cref="_lastPhoneExitAckSource"/>。</summary>
    public string LastPhoneExitAckSource => Volatile.Read(ref _lastPhoneExitAckSource);

    /// <summary>见 <see cref="_lastRemoteDisconnectReason"/>。</summary>
    public string LastRemoteDisconnectReason => Volatile.Read(ref _lastRemoteDisconnectReason);

    /// <summary>记一次手机退出确认；只由 <c>bye_ack</c> / <c>REMOTE_DISCONNECT</c> 两条路径调用。</summary>
    private void NotePhoneExitAck(string source)
    {
        Interlocked.Exchange(ref _lastPhoneExitAckTicksUtc, DateTime.UtcNow.Ticks);
        Interlocked.Increment(ref _phoneExitAckCount);
        Volatile.Write(ref _lastPhoneExitAckSource, source);
    }

    /// <summary>
    /// 用户**主动停止**（关窗）的时刻（UTC）。给 <c>OnetChannel</c> 压制收尾后的
    /// <c>rsp_odmf_key</c> 补发 —— 手机掉线重连会按 ~10s 周期发 913B 小帧重试，
    /// 回了它就整场自动重开（2026-11-01 11:25~11:36 实测 10 轮）。
    /// </summary>
    private long _userStopUtcTicks;

    /// <summary>见 <see cref="_userStopUtcTicks"/>。<see cref="DateTime.MinValue"/> 表示用户从未主动停止。</summary>
    public DateTime UserStopUtc => new(Interlocked.Read(ref _userStopUtcTicks), DateTimeKind.Utc);

    /// <summary>
    /// 标记「用户主动关了投屏窗口」：记时刻 + 把当前轮次写进 <see cref="_castRoundId"/> 的对照值。
    /// 由 <c>CastSessionService.OnWindowClosed</c>（用户关窗）和「拒绝陌生设备」两条路径调用
    /// （不是失败收尾 —— 失败后手机重连是合理的）。
    /// </summary>
    public void MarkUserStop()
    {
        Interlocked.Exchange(ref _userStopUtcTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>
    /// 当前仍活着（Stream 未摘）的 7236 配对会话条数。收尾自检用它给出「还剩几条没关」。
    /// </summary>
    public int LivePairedSessionCount
    {
        get
        {
            lock (_castLock)
            {
                var count = 0;
                foreach (var s in _pairedSessions)
                {
                    if (s.Stream is not null)
                    {
                        count++;
                    }
                }

                return count;
            }
        }
    }

    /// <summary>
    /// 是否还有活着且已配对的 7236 连接。
    ///
    /// [!] **不能只看 <see cref="_pairedAlive"/> 计数器**：计数器依赖
    ///   <see cref="ForgetSession"/> 一定被调到，而「收尾时从别的线程 Dispose 流」和读循环退出之间
    ///   没有强先后 —— 一旦某条路径漏减，这个值就永远 &gt; 0，于是在 <c>OnetChannel</c> 那道门槛上
    ///   **永久拒发 rsp_odmf_key**，表现就是「第一次投屏能成，之后再也不行」（用户 2026-10-31 22:4x 反馈）。
    ///   改成以 <see cref="Session.Stream"/> 是否已摘掉为准：<c>HandleClientAsync</c> 的 finally
    ///   第一件事就是 <c>Stream = null</c>，这里的判定不会漏。
    /// </summary>
    public bool HasLivePairedSession
    {
        get
        {
            lock (_castLock)
            {
                foreach (var s in _pairedSessions)
                {
                    if (s.Stream is not null)
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }

    /// <summary>
    /// 7236 上最近 <b>20s 内</b>才 accept、且还没关闭的连接存在吗（含「已连上但还没配对」的
    /// 那几十毫秒）。见 <see cref="_openConnections"/>：这是 <c>OnetChannel</c> 判「还能不能再推
    /// rsp_odmf_key」的正确判据 —— 比 <see cref="HasLivePairedSession"/> 早一个握手阶段。
    ///
    /// <para>为什么带 20s 窗口而不是「只要还开着就挡」：手机侧异常/网络半死时会留下一条
    /// 永不关闭的 7236 socket，纯计数会让「以后再也投不上」。真正的投屏一定有配对连接
    /// （<see cref="HasLivePairedSession"/> 覆盖），所以陈旧未配对连接 20s 后不再挡。</para>
    /// </summary>
    public bool HasRecentlyOpenedConnection
    {
        get
        {
            if (Volatile.Read(ref _openConnections) <= 0)
            {
                return false;
            }

            var last = Interlocked.Read(ref _lastAcceptTicks);
            return DateTime.UtcNow.Ticks - last < TimeSpan.FromSeconds(20).Ticks;
        }
    }

    /// <summary>
    /// 把「**配对之后一直没有媒体面、且已经挂了超过 <paramref name="grace"/>**」的旧连接强制摘掉，
    /// 返回摘掉的条数。
    ///
    /// 只在一个地方调用：<c>OnetChannel</c> 准备推 <c>rsp_odmf_key</c> 却被
    /// <see cref="HasLivePairedSession"/> 拦住的时候。语义上这是安全的 ——
    /// 真正在投屏的那一轮一定有某条连接 <see cref="CastPeer.IsConnected"/> 为真（画面在走），
    /// 所以不会被误摘；能被摘掉的只剩「上一轮留下的、手机那头早已放弃的连接」，
    /// 它们唯一的作用就是把第二次投屏挡死。
    /// </summary>
    public int PruneStalePairedSessions(TimeSpan grace)
    {
        var now = DateTime.UtcNow;
        var stale = new List<Session>(2);

        lock (_castLock)
        {
            foreach (var s in _pairedSessions)
            {
                if (s.Stream is null)
                {
                    continue;      // 已经在收尾了，等 ForgetSession 自己摘
                }

                if (s.Media is { IsConnected: true })
                {
                    continue;      // 这条还在给画面，绝对不能碰
                }

                if (s.PairedUtc == default || now - s.PairedUtc < grace)
                {
                    continue;      // 太新：可能正是本轮刚连上、还没到 answer 的那条
                }

                stale.Add(s);
            }
        }

        // 释放放在锁外：流一断，读循环退出 -> finally -> ForgetSession 会再抢 _castLock。
        foreach (var s in stale)
        {
            try
            {
                _log.Warn("ODMF", $"摘掉陈旧连接 {s.Peer}（配对后 {(int)(now - s.PairedUtc).TotalSeconds}s 没有媒体面）"
                                  + " —— 它会把下一次投屏挡在 rsp_odmf_key 门口");
                s.Stream?.Dispose();
            }
            catch
            {
                // 关一条半死的 socket 失败没有补救动作
            }
        }

        return stale.Count;
    }

    /// <summary>
    /// [!!] 整轮投屏**宣告失败**时触发（参数是失败原因，只进日志）。
    ///
    /// 订阅方（App 层接到 <c>OnetChannel.SendCastDisconnectAsync</c>）必须补一条
    /// <c>screen_cast_disconnect</c>：手机端 <c>CastManagerService</c> 只有收到它才会从
    /// 「投屏中」挪走，否则 **系统一直拒绝锁屏**（2026-10-31 12:5x 用户实测：
    /// <c>ComputerLinkActivity</c> 常驻、<c>DeviceManagerService</c> 还被绑着、
    /// <c>CastEngine/PcCastEngine</c> 不回落空闲）。
    /// </summary>
    public event Func<string, Task>? CastSessionFailed;

    /// <summary>
    /// 一轮投屏的**第一条**连接配对完成（<c>PairSuccess</c> 刚发出去），参数是对端 **IP**（不含端口）。
    ///
    /// 用途：主界面设备列表要能显示「谁连上来了」。手机是主动连 7236 的一方，
    /// 它可能压根没进过我们的发现列表（跨网段时 SDP 广播到不了），
    /// 所以这条事件是「连接中的设备」唯一可靠的来源。
    /// 每轮只触发一次（同一台手机会开 2~4 条 7236 连接，逐条触发会把连接次数刷成 4）。
    /// </summary>
    public event Action<string>? PeerPaired;

    /// <summary>
    /// 一轮投屏收尾（bye + <c>screen_cast_disconnect</c> 已发），参数是对端 IP。
    /// 订阅方要据此把设备从「已连接」降级成「连接过」，否则它会永远挂在列表第一行显示已连接。
    /// </summary>
    public event Action<string>? CastEnded;

    /// <summary>
    /// 投屏功能是否开放（2026-11-19 用户要求：投屏入口置灰、但代码保留）。
    ///
    /// <para><c>false</c> ⇒ 手机一旦连上 7236 就立刻回 <c>bye</c> 并断开，并在日志里
    /// 明确写「本版本不支持投屏」。这是**和手机通信时的确定性回答**：
    /// 手机拿不到 <c>rsp_odmf_key</c>（永不发 7236 地址），就算它凭旧状态连上来也会被立刻拒绝。
    /// 由 <c>AppServices</c> 按 <c>CastCapability</c> 注入，默认 true 保持兼容。</para>
    /// </summary>
    public bool CastEnabled { get; set; } = true;

    /// <summary>
    /// 一轮投屏从「首轮协商发出」到「认定失败」的总预算。
    /// 手机会给同一台 PC 开好几条 7236 连接，每次交接一轮要几十毫秒到几秒，太短会误杀。
    /// </summary>
    /// <remarks>
    /// 默认 120s：官方整轮协商（PairSuccess -> answer）只要 ~0.72s，但手机冷启动采集
    /// （MediaProjection 授权、VirtualDisplay、编码器）可能久得多，而且我们没有真机侧数据。
    /// 预算太短会在 interaction 到来之前就收尾（还给手机发 <c>screen_cast_disconnect</c>），
    /// 等于自己把投屏掐死；宁可等。
    /// </remarks>
    private readonly TimeSpan _castBudget = TimeSpan.FromSeconds(
        ReadIntEnv("OHELPER_CAST_BUDGET_SEC", 120, 5, 600));

    /// <summary>
    /// <c>PairSuccess</c> 与第一条 <c>SET_PARAMETER</c> 之间的静默（毫秒）。**默认 0 = 照官方立即发。**
    ///
    /// 官方抓包（解析脚本里声明 <c>if_tsresol=9</c> 纳秒 ⇒ 打印值单位是 ms）
    /// 两条连接分别是 **0.652ms / 0.658ms**：配对一完成就把 SET 甩出去，没有静默期。
    /// 我们之前按 1~2ms 发是对的。可用 <c>OHELPER_CAST_SET_DELAY_MS</c> 调整（仅用于试验）。
    /// </summary>
    private readonly int _setDelayMs = ReadIntEnv("OHELPER_CAST_SET_DELAY_MS", 0, 0, 5000);

    /// <summary>
    /// 两条 <c>SET_PARAMETER</c> 之间的间隔。官方两条相隔 **0.066/0.071ms**（背靠背，两个组件各一条）。
    ///
    /// [!] 这里必须是 <c>readonly</c> 字段而不是 <c>const 0</c>：写成 const 时
    ///   `if (SetParameterGapMs > 0)` 在编译期就能定性为 false，整段 await 变成
    ///   「无法访问的代码」（CS0162 警告），而它本该是一个可调试验旋钮。
    /// </summary>
    private readonly int _setGapMs = ReadIntEnv("OHELPER_CAST_SET_GAP_MS", 0, 0, 5000);


    /// <summary>
    /// 已配对连接**全部断开**之后的宽限期：给手机自己重连的机会（比如它换个 source 再试），
    /// 过了就认定本轮结束。比总预算短得多，但不能再短到 6s：2027-01-02 真机日志里手机在
    /// 旧连接断开约 9s 后才重新拨 7236，PC 正好在 6s 后发出 <c>screen_cast_disconnect</c>，
    /// 把重连中的新投屏又踢掉了。默认放宽到 15s，可用 <c>OHELPER_CAST_GONE_GRACE_SEC</c> 调整。
    /// </summary>
    private readonly TimeSpan _goneGrace = TimeSpan.FromSeconds(
        ReadIntEnv("OHELPER_CAST_GONE_GRACE_SEC", 15, 1, 120));

    /// <summary>本轮投屏的起始时刻（<c>DateTime.MinValue</c> = 当前没有进行中的投屏）。</summary>
    private DateTime _castStartUtc = DateTime.MinValue;

    /// <summary>最后一条已配对连接断开的时刻。</summary>
    private DateTime _castLostUtc = DateTime.MinValue;

    /// <summary>是否已经跑过一次失败收尾（避免同一个原因反复发 <c>screen_cast_disconnect</c>）。</summary>
    private volatile bool _castFinished;

    /// <summary>
    /// <c>pc_codec.codec</c> 的线上取值；**空串表示不发这一帧**（H.264 的默认行为）。
    ///
    /// 官方 <c>NearTransportBus::ConnectSignalingServer</c>（0x1802FD7D0）只在 codec 枚举
    /// ∈ {VP8(0), VP9(1), H265(2)} 时调 <c>SendPCCodec</c>；H264 系列（3=H264_HIGH 与默认分支
    /// H264_BASELINE）**不发**。2026-10-31 的官方抓包（7236
    /// 上两个会话）也印证：PC->手机只有 SET_PARAMETER(163/155) + offer(6526) + candidate(299)，
    /// 根本没有 pc_codec 这一帧。
    /// 我们之前默认发 <c>"h264"</c> —— 既不是合法枚举值，又多出一帧手机没预期的消息，两处都是风险。
    /// 取值优先级：构造参数 &gt; 环境变量 <c>OHELPER_PC_CODEC</c>；归一化见 <see cref="NormalizePcCodec"/>。
    /// </summary>
    private readonly string _pcCodec;

    /// <summary>
    /// [*] 诊断开关：改用**明文 JSON** 发 pc_codec / offer / candidate（默认密文那套）。
    ///
    /// 为什么需要它：到 2026-10-31 11:08 这一轮为止，PC->手机方向的 transport 加密
    /// **从来没有被验证过**（手机对我们发出的 pc_codec / candidate / offer 三帧全部零回应）。
    /// 而同一条连接上的明文帧是确证能通的 —— 手机的 `{"cmd":"ping"}` 与我们的
    /// `{"cmd":"pong"}` 一直活到最后。所以到底是我们发出去的密文手机解不开，
    /// 还是它解开了却嫌内容不对，必须用一个**有回显的探针**来二分。
    ///
    /// 探针语义（判据非常干净）：
    ///   - 明文版 offer 若换来 `answer` => **PC->手机方向的加密有问题**（nonce/AAD/key 之一不对），
    ///     问题不在 SDP；下一步去修 transport 层加密。
    ///   - 明文版 offer 仍然零回应 => transport 层没嫌疑，问题在 **SDP 内容 / codec 取值**。
    ///
    /// 环境变量 <c>OHELPER_CAST_PLAIN_PROBE</c>：<c>1/true/on</c> 才开，**默认关**（与官方一致）。
    /// 注意它只管 pc_codec / offer / candidate；SET_PARAMETER 永远走密文（见 SendSetParameterAsync）。
    /// </summary>
    private readonly bool _plainProbe;

    /// <summary>
    /// [*] <c>SET_PARAMETER</c> 里给手机的「期望媒体参数」：宽 / 高 / 帧率。
    ///
    /// 来源与必要性（2026-10-31 11:5x 从官方 <c>odmf.dll</c> 反编译定案）：
    /// <c>SinkManager::StartClient</c> 成功后立刻调用
    /// <c>SinkManager::SendExpectedMediaParams</c>，把这三个值连同两个旋转开关发给手机，
    /// **这一步排在 pc_codec 和 SDP offer 之前**。手机是投屏源（Source），它需要 sink 先告诉它
    /// 期望的采集规格才会去开 <c>VirtualDisplay</c> + 编码器；没收到就直接掐掉会话
    /// —— 实测回的正是 <c>{"COMMAND":"REMOTE_DISCONNECT","error":"Source Release"}</c>。
    ///
    /// 另外 <c>SinkManager::ParseReceivedData</c> 里还有一个入口：收到手机的
    /// <c>{"COMMAND":"interaction"}</c> 时也要回一次同样的 <c>SET_PARAMETER</c>。
    /// 两个入口共用同一段逻辑，见 <see cref="SendSetParameterAsync"/>。
    ///
    /// 默认值取 1920×1080@60（投屏场景最通用的交集）；真机上若发现画质/比例不对，
    /// 用 <c>OHELPER_CAST_WIDTH / _HEIGHT / _FPS</c> 覆盖即可，不用重新编译。
    /// </summary>
    private readonly int _castWidth;

    private readonly int _castHeight;

    private readonly int _castFps;

    /// <summary>
    /// 每一轮 <c>rsp_odmf_key</c> 签发独立 AuthContext（新的 P-256 密钥、8 位 id、timestamp、AuthSuccess key）。
    /// 7236 握手会按最近签发顺序逐个尝试匹配，解决进程级固定密钥/ID 被截获后跨轮复用的问题。
    /// 旧上下文在宽限时间内保留，兼容同一轮手机并发 2–4 条连接以及手机缓存 336s 后再拨 7236。
    /// </summary>
    private const int MaxAuthContexts = 8;

    private static readonly TimeSpan AuthContextGrace = TimeSpan.FromMinutes(10);

    private readonly object _authContextLock = new();

    /// <summary>按签发顺序保存（末尾最新）。</summary>
    private readonly List<AuthContext> _authContexts = new();

    /// <summary>收到 rsp_odmf_key 的对端 IP → 最近一次授权时间（UTC Ticks）。</summary>
    private readonly ConcurrentDictionary<string, long> _authorizedPeerIps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>返回当前活跃 DataBus 对端 IP 的回调（无活跃会话时返回 null）。</summary>
    public Func<string?>? ActivePeerIpProvider { get; set; }

    private long _lastRejectedLogTicks;

    /// <summary>
    /// <c>PairSuccess.remote_transportbus_id</c> 的**基数**：官方是 16 位十进制。
    ///
    /// [*] 每条连接的值都不一样：抓包里两条连接是连号的（`…210` / `…211`），
    ///   而 `<c>OdmfRemoteSocket::SetSocketPaired</c>`（0x180433FF0）确实是从
    ///   **连接自己**的 vtable 取值写的。我们之前所有连接共用一个 id，
    ///   手机有可能据此把后一条当成「同一 transportbus 的重复连接」直接丢掉。
    /// </summary>
    private readonly ulong _transportBusIdBase;

    /// <summary>已分配过的连接序号，用于给每条连接生成连号的 <c>remote_transportbus_id</c>。</summary>
    private long _transportBusSeq;

    public OdmfServer(LogService log, int port = DefaultPort, string? pcCodec = null)
    {
        _log = log;
        _port = port;

        // 16 位十进制，与官方 `remote_transportbus_id`（"2717933638326210"）宽度一致
        var busBytes = new byte[8];
        RandomNumberGenerator.Fill(busBytes);
        _transportBusIdBase = BitConverter.ToUInt64(busBytes, 0) % 9_000_000_000_000_000UL + 1_000_000_000_000_000UL;

        // pc_codec 的 codec 值：H.264 归一化成空串 = 不发（见字段注释）。
        _pcCodec = NormalizePcCodec(
            !string.IsNullOrWhiteSpace(pcCodec)
                ? pcCodec
                : Environment.GetEnvironmentVariable("OHELPER_PC_CODEC") ?? string.Empty);

        // 明文探针：默认**关**（= 与官方一致，全部走 transport 密文）。
        // 上一阶段默认开是为了二分「密文解不开」还是「内容不对」，结论已拿到；
        // 现在要的是与官方逐字段同形，所以改回密文。需要复现旧诊断时设 OHELPER_CAST_PLAIN_PROBE=1。
        var probeEnv = (Environment.GetEnvironmentVariable("OHELPER_CAST_PLAIN_PROBE") ?? string.Empty).Trim();
        _plainProbe = probeEnv is "1" or "true" or "on";

        // SET_PARAMETER 的期望媒体参数。见字段注释：这是手机肯不肯开采集的前置条件。
        _castWidth = ReadIntEnv("OHELPER_CAST_WIDTH", 1920, 320, 7680);
        _castHeight = ReadIntEnv("OHELPER_CAST_HEIGHT", 1080, 320, 7680);
        _castFps = ReadIntEnv("OHELPER_CAST_FPS", 60, 1, 240);

        _log.Info("ODMF", $"投屏媒体面参数：pc_codec={(_pcCodec.Length == 0 ? "(不发)" : $"\"{_pcCodec}\"")}、"
                          + $"SET_PARAMETER={_castWidth}x{_castHeight}@{_castFps}、"
                          + $"配对后静默={_setDelayMs}ms、SET 间隔={_setGapMs}ms、"
                          + $"明文探针={(_plainProbe ? "开" : "关")}"
                          + "（可用 OHELPER_PC_CODEC / OHELPER_CAST_WIDTH|HEIGHT|FPS / "
                          + "OHELPER_CAST_SET_DELAY_MS / OHELPER_CAST_PLAIN_PROBE 覆盖）");
    }

    /// <summary>
    /// 把 <c>OHELPER_PC_CODEC</c> 的输入归一化成线上值。H.264 一律归一化成空串（= 不发）：
    /// 官方对 H264_HIGH / H264_BASELINE 都不发 <c>pc_codec</c>，只对 VP8 / VP9 / H265 发。
    /// 认不出来的值原样保留，方便真机一轮里试别的候选。
    /// </summary>
    private static string NormalizePcCodec(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "" or "h264" or "h264_baseline" or "h264_high" or "avc" or "avc1" => string.Empty,
        "vp8" => "VP8",
        "vp9" => "VP9",
        "h265" or "hevc" => "H265",
        _ => raw.Trim(),
    };

    /// <summary>给一条新连接分配 <c>remote_transportbus_id</c>（基数 + 连号，见字段注释）。</summary>
    private string NextTransportBusId()
    {
        var seq = (ulong)(Interlocked.Increment(ref _transportBusSeq) - 1);
        return (_transportBusIdBase + seq).ToString();
    }

    /// <summary>读一个可选的整数环境变量，缺失或非法（含越界）时用默认值。</summary>
    private static int ReadIntEnv(string name, int fallback, int min, int max)
    {
        var raw = (Environment.GetEnvironmentVariable(name) ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return fallback;
        }

        return int.TryParse(raw, out var v) && v >= min && v <= max ? v : fallback;
    }

    public bool IsRunning => _listener is not null;

    /// <summary>
    /// 是否已经有一条 7236 连接**走完 ODMF 四步**（PairSuccess 已发出）。
    ///
    /// 用途：`OnetChannel` 每收到一次手机 DBS 上行就会补发 `rsp_odmf_key`（限 5 次）。
    /// 一旦 7236 握手真的通了，补发就该停 —— 否则手机每收到一次 rsp 都会**再新开两条 7236 连接**，
    /// 上一批还没走完就被新 connection 淹没，日志也没法看。
    ///
    /// [*] 判定点**故意放在 PairSuccess**、而不是「解开手机密文」：解开密文只说明
    /// 手机->PC 方向对，`AuthSuccess` 手机是否接受还没结论。若一解开就置 true，补发立刻停，
    /// 我们自己的重试机会也没了。放在 PairSuccess 才能保证「手机真的接受了」。
    ///
    /// [!] 这个标志**sticky，永不复位**，所以**绝对不能再拿它当「还要不要发 rsp_odmf_key」的门槛**：
    ///   853 DataBus 会话跨投屏轮次存活，拿它当门槛等于「第一次投屏之后就再也发不出去」——
    ///   那正是「第二次投屏点不动」的真凶（22:4x 已改掉，见 <c>OnetChannel.MaybeResendOdmfKeyAsync</c>）。
    ///   现在它只用于日志/诊断。
    /// </summary>
    public bool HasAuthenticatedSession => _anyAuthenticated;

    /// <summary>
    /// 媒体面收到的每一个视频访问单元（**Annex-B**，已带 00 00 00 01 起始码，
    /// 关键帧前已由 <see cref="Cast.H264ParameterSets"/> 补好 SPS/PPS）。
    /// 参数：(字节流, 是否关键帧, RTP 时间戳 90 kHz)。信令层不认识编码细节，原样透传给上层。
    /// </summary>
    public event Action<byte[], bool, uint>? VideoAccessUnit;

    /// <summary>
    /// 媒体面收到的每一个 **Opus 音频包**（已去 RTP 头）。(opus 数据, RTP 时间戳 48 kHz)
    ///
    /// <para>只有 offer 里带了 <c>m=audio</c>（默认带，见 <see cref="CastAudioEnabled"/>）才会有内容。
    /// 时间戳是音频轨自己的 48 kHz 时钟，与视频的 90 kHz 不同，换算时不要混用。</para>
    /// </summary>
    public event Action<byte[], uint>? AudioPacket;

    /// <summary>
    /// 当前供画面的那一路**丢了一个访问单元**（RTP 丢包/乱序 ⇒ 残缺整帧被丢），
    /// 并且已经替你要了一个关键帧（RTCP PLI）。
    ///
    /// <para>UI 必须据此回到「等关键帧」状态：否则后续 P 帧会继续基于错的参考画面解码，
    /// 表现是「花屏一直不消失」（手机 IDR 极稀少，见 <see cref="Cast.CastPeer.FrameDropped"/>）。</para>
    /// </summary>
    public event Action? VideoFrameDropped;

    /// <summary>
    /// 视频分辨率确定（来自码流里的 SPS）。手机转屏产生新 SPS（宽高互换）时会再触发一次，
    /// UI 层靠它在 Show 窗口**之前**就知道窗口该多大。
    /// </summary>
    public event Action<uint, uint>? VideoSizeChanged;

    public int Port => _port;

    /// <summary>
    /// 当前给 UI 供画面的那条连接的媒体面是否还活着（PeerConnection = connected）。
    ///
    /// 用途：**别再拿「3 秒没新帧」当会话结束**。真机 2026-10-31 22:49 实测：
    /// 手机推完 1 个 IDR + 2 个 P 帧之后**完全静默**，而 7236、Peer、DataChannel 全活着 ——
    /// 手机画面静止时编码器就是不产帧。这时关窗等于「投屏一闪就退出」。
    /// </summary>
    public bool IsMediaSessionAlive
    {
        get
        {
            var session = Volatile.Read(ref _mediaSession);
            return session?.Media is { IsConnected: true };
        }
    }

    /// <summary>当前媒体面累计收到的 RTP 包数（诊断：判断是手机不发了还是我们解不出来）。</summary>
    public long MediaRtpPacketCount => Volatile.Read(ref _mediaSession)?.Media?.RtpPacketCount ?? 0;

    /// <summary>
    /// 【Phase-1 取证 · 2026-11-21】逐会话的音频/视频包计数。
    ///
    /// <para>[!] 为什么必须逐会话：手机一次投屏会开**两条** 7236 连接，各自跑一轮
    /// offer/answer；而 <see cref="MediaAudioPacketCount"/> 只读「正在供画面的那一路」
    /// （<c>_mediaSession</c>）。如果手机把音频开在**没有画面**的那条连接上，
    /// 聚合计数会永远 0 ——「手机没发」和「发到了另一条」在日志上完全同形，
    /// 这正是「没声音」一直定不了案的原因。带上 Peer + 是否画面路，就能一刀分开。</para>
    /// </summary>
    public string DescribeMediaCounters()
    {
        List<Session> sessions;
        lock (_pairedSessions)
        {
            sessions = _pairedSessions.ToList();
        }

        if (sessions.Count == 0)
        {
            return "（没有 7236 会话）";
        }

        var owner = Volatile.Read(ref _mediaSession);
        var text = new System.Text.StringBuilder();
        foreach (var s in sessions)
        {
            var media = s.Media;
            text.Append(s.Peer)
                .Append(ReferenceEquals(s, owner) ? "[画面]" : "[旁路]")
                .Append(" 视频=").Append(media?.RtpPacketCount ?? 0)
                .Append(" 音频=").Append(media?.AudioPacketCount ?? 0)
                .Append("；");
        }

        return text.ToString();
    }

    /// <summary>
    /// 当前媒体面累计收到的**音频** RTP 包数。长期为 0 说明手机没往 m=audio 上发
    /// （它没开音频采集 / answer 把 audio 拒了），而不是我们解不出来 —— 这条是排查「没声音」的第一判据。
    /// </summary>
    public long MediaAudioPacketCount => Volatile.Read(ref _audioSession)?.Media?.AudioPacketCount ?? 0;

    /// <summary>
    /// 当前给 UI 供画面那条 7236 连接的**对端 IPv4**（还没有媒体面时 <c>null</c>）。
    ///
    /// <para>用途：判定「这台设备我信不信」。7236 这一层只知道 IP，deviceId 要从设备库
    /// （SDP/SCP 学到的那台，按地址对号）里补 —— 见 <c>CastSessionService.TryResolvePeer</c>。</para>
    /// </summary>
    public string? MediaPeerAddress
    {
        get
        {
            var session = Volatile.Read(ref _mediaSession);
            return session is null ? null : ExtractPeerIp(session.Peer);
        }
    }

    /// <summary>
    /// 催手机尽快出一个关键帧（RTCP PLI）。返回 false = 媒体面还没起来。
    ///
    /// <para>给显示层追帧用：手机 IDR 极稀少，队列里没有可跳的关键帧时，
    /// 光等是等不来的 —— 主动催一次，才能把积压的延迟压下去。</para>
    /// </summary>
    public bool RequestKeyFrame()
    {
        var session = Volatile.Read(ref _mediaSession);
        if (session?.Media is null)
        {
            return false;
        }

        session.Media.RequestKeyFrameNow();
        return true;
    }

    /// <summary>
    /// 把一帧 UIBC（触控/滚轮/按键）发给手机。返回 false = 媒体面还没起来或 DataChannel 没开。
    /// 帧格式见 <see cref="Cast.UibcProtocol"/>。
    /// </summary>
    public bool SendUibc(byte[] frame)
    {
        if (frame is null || frame.Length == 0)
        {
            return false;
        }

        var session = Volatile.Read(ref _mediaSession);
        return session?.Media?.SendDataChannel(frame) ?? false;
    }

    /// <summary>
    /// 最近一次签发给手机的 P-256 公钥（SPKI base64）；无上下文时返回空串。
    /// 仅用于日志/诊断，发送 <c>rsp_odmf_key</c> 必须通过 <see cref="IssueAuthInfo"/> 获取同一份快照。
    /// </summary>
    public string PublicKeyBase64
    {
        get
        {
            lock (_authContextLock)
            {
                return _authContexts.Count > 0 ? _authContexts[^1].PublicKeyBase64 : string.Empty;
            }
        }
    }

    private static string ExportPublicKey(ECDiffieHellman key)
    {
        var p = key.ExportParameters(false);
        var der = new byte[SpkiPrefix.Length + 65];
        SpkiPrefix.CopyTo(der, 0);
        der[SpkiPrefix.Length] = 0x04;                                  // 未压缩点
        p.Q.X!.CopyTo(der, SpkiPrefix.Length + 1);
        p.Q.Y!.CopyTo(der, SpkiPrefix.Length + 33);
        return Convert.ToBase64String(der);
    }

    /// <summary>P-256 SPKI 的固定 DER 头：<c>30 59 30 13 06 07 2A8648CE3D0201 06 08 2A8648CE3D030107 03 42 00</c>。</summary>
    private static readonly byte[] SpkiPrefix =
    {
        0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x02, 0x01,
        0x06, 0x08, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07,
        0x03, 0x42, 0x00,
    };

    /// <summary>
    /// 为一次 <c>rsp_odmf_key</c> 签发独立的 <c>odmf_auth_info</c> 并登记对端 IP 授权。
    /// 每次调用都会生成新的 P-256 密钥、id、timestamp 和 AuthSuccess key；返回的多行 JSON
    /// 与旧版逐字节同形（3 空格缩进、冒号两侧空格、末尾换行）。
    /// </summary>
    public string IssueAuthInfo(string? peer)
    {
        AuthorizePeer(peer);
        var ctx = new AuthContext();
        List<AuthContext> toDispose = new();
        int remaining;
        lock (_authContextLock)
        {
            _authContexts.Add(ctx);
            var now = DateTime.UtcNow.Ticks;
            var graceTicks = AuthContextGrace.Ticks;
            for (var i = _authContexts.Count - 2; i >= 0; i--)
            {
                if (now - _authContexts[i].IssuedUtcTicks > graceTicks)
                {
                    toDispose.Add(_authContexts[i]);
                    _authContexts.RemoveAt(i);
                }
            }

            while (_authContexts.Count > MaxAuthContexts)
            {
                toDispose.Add(_authContexts[0]);
                _authContexts.RemoveAt(0);
            }

            remaining = _authContexts.Count;
        }

        foreach (var old in toDispose)
        {
            old.Dispose();
        }

        _log.Info("ODMF", $"已签发新一轮 odmf_auth_info（id/公钥/密钥均轮换，保留上下文 {remaining} 个）");
        return ctx.ToJson();
    }

    private List<AuthContext> SnapshotAuthContexts()
    {
        var now = DateTime.UtcNow.Ticks;
        var graceTicks = AuthContextGrace.Ticks;
        lock (_authContextLock)
        {
            var list = new List<AuthContext>(_authContexts.Count);
            for (var i = _authContexts.Count - 1; i >= 0; i--)
            {
                // 最新一份始终保持可用（兼容长时间投屏中途重连）；旧上下文只在宽限窗口内参与匹配。
                if (i == _authContexts.Count - 1 || now - _authContexts[i].IssuedUtcTicks <= graceTicks)
                {
                    list.Add(_authContexts[i]);
                }
            }

            return list;
        }
    }

    /// <summary>
    /// 登记一个允许连接 7236 的手机 IP：只有收到过 rsp_odmf_key 的对端才应拨 7236。
    /// 兼容两次 rsp 之间的时间差，但过期后仍需重新授权或处于活跃 DataBus 会话。
    /// </summary>
    public void AuthorizePeer(string? peer)
    {
        var ip = Infrastructure.PeerAddress.Normalize(peer);
        if (!Infrastructure.PeerAddress.LooksLikeIp(ip))
        {
            return;
        }

        _authorizedPeerIps[ip] = DateTime.UtcNow.Ticks;
        _log.Info("ODMF", $"已登记 7236 允许来源：{LogSensitive.Text(ip)}（rsp_odmf_key 对端）");
    }

    private bool IsPeerAuthorized(string? remoteIp)
    {
        var ip = Infrastructure.PeerAddress.Normalize(remoteIp);
        if (!Infrastructure.PeerAddress.LooksLikeIp(ip))
        {
            return false;
        }

        var now = DateTime.UtcNow.Ticks;
        if (_authorizedPeerIps.TryGetValue(ip, out var issuedTicks)
            && now - issuedTicks <= AuthorizedPeerTtl.Ticks)
        {
            return true;
        }

        try
        {
            var activePeer = ActivePeerIpProvider?.Invoke();
            if (Infrastructure.PeerAddress.Same(activePeer, ip))
            {
                return true;
            }
        }
        catch
        {
            // 查询活跃会话失败时按未授权处理
        }

        return false;
    }

    private void LogRejectedClient(string reason, string peer)
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastRejectedLogTicks);
        if (now - last < TimeSpan.FromSeconds(30).Ticks
            || Interlocked.CompareExchange(ref _lastRejectedLogTicks, now, last) != last)
        {
            return;
        }

        _log.Warn("ODMF", $"拒绝 7236 连接（{reason}）：{LogSensitive.Text(peer)}");
    }

    public void Start()
    {
        if (_listener is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Any, _port);
        listener.Start();
        _listener = listener;

        _log.Info("ODMF", $"ODMF 信令服务已监听 0.0.0.0:{_port}（auth_info 每轮 rsp_odmf_key 独立签发：id/公钥/密钥均不落日志；"
                          + $"bus={_transportBusIdBase}（每条连接连号 +1））");
        _log.Info("ODMF", $"投屏失败预算 {_castBudget.TotalSeconds:0}s、全断宽限 {_goneGrace.TotalSeconds:0}s"
                          + "（超时仍没换来 answer 就宣告失败并通知手机退出投屏；"
                          + "可用 OHELPER_CAST_BUDGET_SEC / OHELPER_CAST_GONE_GRACE_SEC 调整）");

        _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
        _ = Task.Run(() => CastWatchdogAsync(_cts.Token));
    }

    /// <summary>
    /// [*] 投屏失败看门狗：每 2 秒问一句「这轮还有戏吗」，没戏就收尾。
    ///
    /// 为什么非有不可：之前失败现场是**静默的** —— 手机掐掉连接后我们就只剩 ping/pong，
    /// 手机那边却一直卡在「投屏中」（<c>CastManagerService</c> 不回落），<c>用户根本没法锁屏</c>。
    /// 官方的做法是失败/关窗时补一条 <c>screen_cast_disconnect</c>，所以「收尾」这一环必须有人负责。
    /// 单靠连接断开事件不够：手机侧还在等 PC 表态，得由我们主动通知它收摊。
    /// </summary>
    private async Task CastWatchdogAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // 失败原因要能直接区分「WebRTC 根本没连上」和「连上了但没有画面」，
                // 这两种情况的下一步排查完全不同（见 docs/投屏-媒体面失败定位-2026-10-31.md）。
                // interaction 只在 MEDIA_CONNECTED 之后从 DataChannel 来，所以它 >0
                // 就等于「ICE/DTLS/SCTP 全通了」，再没画面就只剩 RTP/解码这一段。
                var reason = Volatile.Read(ref _interactionsSeen) > 0
                    ? "协商超时（WebRTC 已连通、手机也发过 interaction，但没有视频帧 —— 查 SET_PARAMETER / 采集源）"
                    : "协商超时（手机从没发过 interaction —— WebRTC 没连上，查 answer / ICE / DTLS）";
                CheckCastFinished(reason);
            }
            catch (Exception ex)
            {
                _log.Exception("ODMF", ex, "投屏看门狗检查失败（不影响主流程）");
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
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
                return;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                _log.Warn("ODMF", $"accept 失败：{ex.GetType().Name}: {ex.Message}");
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    /// <summary>
    /// 一轮 rsp_odmf_key 对应的认证材料。每个实例持有自己的 P-256 私钥和 8 位 id / 5 位 timestamp /
    /// AuthSuccess key，旧的上下文在宽限期内仍可用于匹配手机后续连接。
    /// </summary>
    private sealed class AuthContext : IDisposable
    {
        private readonly object _keyLock = new();
        private ECDiffieHellman? _key;

        public string IdDigits { get; }

        public string IdBase64 { get; }

        public string PublicKeyBase64 { get; }

        public string Timestamp { get; }

        /// <summary><c>AuthSuccess</c> 明文里的 <c>key</c>：base64(32 原始字节) = 44 字符。</summary>
        public string SuccessKey { get; }

        public long IssuedUtcTicks { get; }

        public AuthContext()
        {
            var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            _key = key;

            var rnd = new byte[4];
            RandomNumberGenerator.Fill(rnd);
            var id = (BitConverter.ToUInt32(rnd, 0) % 90_000_000u) + 10_000_000u;   // 8 位
            IdDigits = id.ToString(CultureInfo.InvariantCulture);
            IdBase64 = Convert.ToBase64String(Encoding.ASCII.GetBytes(IdDigits));

            Timestamp = RandomNumberGenerator.GetInt32(10_000, 100_000).ToString(CultureInfo.InvariantCulture); // 5 位

            // OdmfKey = 32 原始字节 -> base64 => 44 字符（官方 GetOdmfKey 读对象 +32 的 32B 后 base64）。
            // [!] 不是 hex！hex 只有 32 字符，长度一样但手机 base64 解不出 32B => 校验失败直接断连。
            var odmfKey = new byte[32];
            RandomNumberGenerator.Fill(odmfKey);
            SuccessKey = Convert.ToBase64String(odmfKey);

            PublicKeyBase64 = ExportPublicKey(key);
            IssuedUtcTicks = DateTime.UtcNow.Ticks;
        }

        public bool TryDeriveRaw(ECDiffieHellmanPublicKey phonePublicKey, out byte[] raw)
        {
            raw = Array.Empty<byte>();
            lock (_keyLock)
            {
                if (_key is null)
                {
                    return false;
                }

                try
                {
                    raw = _key.DeriveRawSecretAgreement(phonePublicKey);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        public string ToJson()
        {
            return "{\n"
                 + "   \"auth_version\" : 1,\n"
                 + "   \"id\" : \"" + IdBase64 + "\",\n"
                 + "   \"public_key\" : \"" + PublicKeyBase64 + "\",\n"
                 + "   \"timestamp\" : \"" + Timestamp + "\"\n"
                 + "}\n";
        }

        public void Dispose()
        {
            lock (_keyLock)
            {
                _key?.Dispose();
                _key = null;
            }
        }
    }

    /// <summary>一条 7236 连接的会话状态（共享密钥在 AuthResponse 之后才有）。</summary>
    private sealed class Session
    {
        public required string Peer { get; init; }

        /// <summary>该连接认证所匹配到的那一轮 rsp 认证上下文（AuthSuccess 必须使用同一份）。</summary>
        public AuthContext? AuthInfoContext { get; set; }

        /// <summary>这条连接在 <c>PairSuccess</c> 里通告的 <c>remote_transportbus_id</c>（每条连接一个）。</summary>
        public required string TransportBusId { get; init; }

        /// <summary>ECDH 共享密钥候选里**通过 GCM tag 校验**的那把，以及配套 AAD。</summary>
        public byte[]? Key { get; set; }

        public byte[]? Aad { get; set; }

        public string KeyName { get; set; } = string.Empty;

        /// <summary>手机公钥的 DER（做 AAD 候选、日志比对用）。</summary>
        public byte[]? PhoneKeyDer { get; set; }

        /// <summary>手机 <c>auth_info.timestamp</c> 原文（13 位毫秒）。已证它是**手机->PC**方向的 AAD。</summary>
        public string PhoneTimestamp { get; set; } = string.Empty;

        /// <summary>手机公钥 base64 原文（AAD 候选之一）。</summary>
        public string PhoneKeyBase64 { get; set; } = string.Empty;

        /// <summary>手机 <c>local_transportbus_id</c>（AAD 候选之一，每条连接都不同）。</summary>
        public string PhoneBusId { get; set; } = string.Empty;

        /// <summary>手机 <c>local_user_name</c>（抓包里恒为 <c>heycast_odmf</c>）。</summary>
        public string PhoneUserName { get; set; } = string.Empty;

        /// <summary>已完成身份校验（拿到 AuthSuccess 之后才允许 transport 帧）。</summary>
        public bool Authenticated { get; set; }

        /// <summary>
        /// <c>AuthSuccess</c> 发出去的时刻（UTC）。**这是当前唯一的失败判据来源**：
        /// 若连接随后被手机关掉、且从未收到 transport 帧，说明它没接受这份 AuthSuccess
        /// （明文结构 / AAD / nonce 任一不对），而不是网络问题。
        /// </summary>
        public DateTime? AuthSuccessSentUtc { get; set; }

        /// <summary>已发 PairSuccess。</summary>
        public bool Paired { get; set; }

        /// <summary>
        /// <c>PairSuccess</c> 发出的时刻（UTC）。用于「配对后多久还没收到 interaction」的诊断 ——
        /// 采集源要多久才起来只有真机能回答，日志里必须能看到这个等待时长。
        /// </summary>
        public DateTime PairedUtc { get; set; }

        /// <summary>
        /// 这条连接**自己的** WebRTC 媒体面（<c>PairRequest</c> 之后由 <see cref="StartMediaAsync"/> 创建）。
        /// 官方对每条 7236 连接都单独跑一轮 SET/offer/answer，所以这个字段是 per-session 而不是全局的。
        /// </summary>
        public CastPeer? Media { get; set; }

        /// <summary>这条连接是否已经发出过 SDP offer（一生一次；重复触发靠它去重）。</summary>
        public bool OfferSent { get; set; }

        /// <summary>开始生成 SDP offer 的时刻，失败时可以算出 offer 生成/发送耗时。</summary>
        public DateTime OfferStartedUtc { get; set; }

        /// <summary>offer 成功写进 7236 的时刻；失败时用于区分“发出去多久手机才关”。</summary>
        public DateTime OfferSentUtc { get; set; }

        /// <summary>收到手机 answer 的时刻。</summary>
        public DateTime AnswerReceivedUtc { get; set; }

        /// <summary>offer 信封字节数，失败摘要用。</summary>
        public int OfferBytes { get; set; }

        /// <summary>offer 的媒体行摘要（m-line / 方向），失败摘要不用翻完整 SDP。</summary>
        public string OfferSummary { get; set; } = string.Empty;

        /// <summary>这条连接在 PairSuccess 后发过几条 SET_PARAMETER。</summary>
        public int SetParametersSent { get; set; }

        /// <summary>这条连接已经发出去多少条本地 ICE 候选。</summary>
        public int LocalCandidatesSent { get; set; }

        /// <summary>
        /// 手机在 <c>interaction</c> 里自报的采集面宽高与帧率（7236 上那条带这三个字段，
        /// DC 上 `i2/h.n()` 发的那条只有 COMMAND）。0 = 手机没报，回落到配置值。
        ///
        /// 为什么要回声它自报的值：libheycastcore 会对宽高做校验，对不上就打
        /// <c>remote width and high is wrong, use default</c> 自己退回默认值 ——
        /// 我们硬塞 1920x1080 等于让它多走一次回退，不如直接按它报的来。
        /// </summary>
        public int InteractionWidth { get; set; }

        public int InteractionHeight { get; set; }

        public int InteractionFps { get; set; }

        /// <summary>这条连接上是否收到过手机的 SDP answer。</summary>
        public bool AnswerReceived { get; set; }

        /// <summary>
        /// 这条连接对应的 socket 流。媒体面要在这条连接上发 offer/candidate，
        /// 所以得持有它（<c>HandleClientAsync</c> 的局部变量出了作用域就拿不到了）。
        /// 连接收尾时置 null，避免拿着已释放的流写。
        /// </summary>
        public NetworkStream? Stream { get; set; }

        /// <summary>
        /// <c>AuthSuccess</c> 明文里发给手机的那把 **OdmfKey**（32 原始字节）。
        ///
        /// [*] 2026-10-31 09:10 实证定案：**配对之后的 transport 加密用的就是这把**，
        /// 不是 AuthSuccess 自己用的 ECDH 共享密钥。证据是真机日志里的两帧
        /// （`595CCB67…8370` 是共享密钥、`tCRpHtWb…KpQ=` 是 OdmfKey）：
        /// 用 OdmfKey + nonce=帧内 12B + AAD=帧内 13B 时间戳，**两帧都解出
        /// `{"cmd":"PairRequest"}`**；用共享密钥怎么试都解不开。
        /// 这也解释了官方为什么要把一把随机 32B 塞进加密明文里 —— 那就是会话密钥。
        /// </summary>
        public byte[]? OdmfKey { get; set; }

        /// <summary>最近一次收到手机 ping 的时刻（UTC），用于判断会话是否还活着。</summary>
        public DateTime LastPingUtc { get; set; }

        /// <summary>未认证握手阶段的总超时；完成 AuthSuccess 后取消。</summary>
        public CancellationTokenSource? HandshakeDeadline { get; set; }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        var peer = client.Client.RemoteEndPoint?.ToString() ?? "?";
        var local = client.Client.LocalEndPoint?.ToString() ?? "?";
        var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? string.Empty;

        // 只接受当前活跃 DataBus 对端，或最近收到过 rsp_odmf_key 的手机 IP。
        // 这样普通局域网主机即使知道 7236 端口也拿不到 OdmfAuthRequest，更无法伪造 AuthSuccess。
        if (!IsPeerAuthorized(remoteIp))
        {
            LogRejectedClient("来源未授权", peer);
            client.Dispose();
            return;
        }

        if (Volatile.Read(ref _openConnections) >= MaxOpenConnections)
        {
            LogRejectedClient("并发连接过多", peer);
            client.Dispose();
            return;
        }

        _log.Info("ODMF", $"*** 手机连上 7236：{peer} -> 本机 {local} —— rsp_odmf_key 生效了 ***");

        var session = new Session { Peer = peer, TransportBusId = NextTransportBusId() };
        _log.Info("ODMF", $"本连接 transportbus id = {session.TransportBusId}（PairSuccess 里通告给手机）");

        // 连接级计数（不要求配对）：从 accept 到 finally 全程为真，见 HasRecentlyOpenedConnection。
        Interlocked.Increment(ref _openConnections);
        Interlocked.Exchange(ref _lastAcceptTicks, DateTime.UtcNow.Ticks);

        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handshakeCts.CancelAfter(HandshakeTimeout);
        session.HandshakeDeadline = handshakeCts;
        var sessionCt = handshakeCts.Token;

        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                // 媒体面所有权交接要在别的连接上发 pc_codec + offer，所以 Session 得记住流。
                session.Stream = stream;

                // [投屏已停用] 本版本不支持投屏（2026-11-19）：手机若还连着 7236（多半是
                //   上一轮投屏的残留，或它凭旧状态自己找上来），这里**立刻明确拒绝** ——
                //   回一条 bye 后断开，日志里写清原因。绝不能再往下走协商，
                //   否则手机会以为这台 PC 还能投屏，一直停在「投屏中」并拒绝锁屏。
                if (!CastEnabled)
                {
                    _log.Warn("ODMF", $"手机连上 7236 请求投屏（{peer}），但本版本不支持投屏 —— "
                                      + "回 bye 后断开（投屏入口已置灰，请改用 scrcpy）");

                    try
                    {
                        await SendAsync(stream, BuildAuthRequestJson(), sessionCt).ConfigureAwait(false);
                        await SendByeAsync(stream, session, sessionCt).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // 对端可能已经断了：拒绝失败也不影响结果（这条会话本来就要丢掉）
                        _log.Debug("ODMF", $"拒绝投屏时发送 bye 失败（{peer}）：{ex.GetType().Name} {ex.Message}");
                    }

                    return;
                }

                // 官方时序：**PC 先说话**（不是等手机发）。
                await SendAsync(stream, BuildAuthRequestJson(), sessionCt).ConfigureAwait(false);

                var pending = new List<byte>(4096);
                var buffer = new byte[8192];
                var totalRead = 0;

                while (!sessionCt.IsCancellationRequested)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(), sessionCt).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    totalRead += read;
                    pending.AddRange(buffer.AsSpan(0, read).ToArray());

                    if (!await DrainFramesAsync(stream, session, pending, sessionCt).ConfigureAwait(false))
                    {
                        return;
                    }
                }

                // [*] 判据优先：AuthSuccess 发过、却没走到 PairSuccess => 手机拒绝了这份 AuthSuccess。
                //   这条必须放在最前面，否则会被「共收 xxxB」这种中性日志盖掉，看不出是失败。
                if (session.AuthSuccessSentUtc is { } sentUtc && !session.Paired)
                {
                    var elapsed = (int)(DateTime.UtcNow - sentUtc).TotalMilliseconds;
                    _log.Warn("ODMF", $"[X] 手机拒绝了 AuthSuccess（{peer}）：发出后 {elapsed}ms 连接被关，"
                                      + "全程没收到 transport 帧。=> 明文结构 / AAD / nonce 三者有一处不对，"
                                      + "请对照上一行「AuthSuccess 明文 xxxB（官方 88B）」逐字节核。");
                }
                else if (session.OfferSent && !session.AnswerReceived)
                {
                    // 走到这里 = 这条连接走到了 PairSuccess、SET、offer，却没换来 answer 就被关掉。
                    // 这是本轮的核心失败现场，必须单独成句：**不要和「正常关闭」混在一起**。
                    // 同时把 offer 后存活时长、SDP 摘要、候选数一起塞进这条 Warn ——
                    // 默认日志级别是 Warn，只有把这些留在这里，下次失败才不用重开 Info 等复现。
                    var offerAge = session.OfferSentUtc == default
                        ? "offer 尚未完成发送"
                        : $"offer 后 {(int)(DateTime.UtcNow - session.OfferSentUtc).TotalMilliseconds}ms 关闭";
                    var pairAge = session.PairedUtc == default
                        ? "?"
                        : $"{(int)(DateTime.UtcNow - session.PairedUtc).TotalMilliseconds}ms";
                    _log.Warn("ODMF", $"[X] 媒体面协商未成（{peer}）：offer 已发出但没有 answer，连接就被手机关了"
                                      + $"（共收 {totalRead}B，paired={session.Paired}，配对后 {pairAge}，SET×{session.SetParametersSent}，"
                                      + $"本地候选 {session.LocalCandidatesSent}，{offerAge}，offer {session.OfferBytes}B："
                                      + $"{(session.OfferSummary.Length > 0 ? session.OfferSummary : "无摘要")}）。=> 三大嫌疑按序排查："
                                      + "① offer 信封 / 内层字段（必须是 {\"cmd\":\"send\",\"msg\":\"{\\\"type\\\":\\\"offer\\\","
                                      + "\\\"sdp\\\":…}\"}，见 BuildSignalJson）；"
                                      + "② SDP 内容缺手机必需的字段（尤其 m=application，手机的业务信令全走它）；"
                                      + "③ ICE / DTLS 不通（看 CAST 日志里的 ICE 状态）。");
                }
                else if (totalRead == 0)
                {
                    // 手机一个字都没回就断开 = 它不接受我们发的东西（auth_info / msg 纪元 / 帧格式）。
                    // 官方对照：收到 82B OdmfAuthRequest 后 200ms 发 1B 前导、再 100ms 发 427B body。
                    _log.Warn("ODMF", $"7236 连接关闭（{peer}，authenticated={session.Authenticated}）："
                                      + "手机未返回任何字节就断开 —— 说明它不接受我们发的 OdmfAuthRequest"
                                      + "（优先怀疑 msg 纪元 / 帧尾换行 / rsp_odmf_key 里的 auth_info.id）");
                }
                else if (pending.Count > 0)
                {
                    // 收了一大堆却一帧都没解析出来，说明帧头对不上 —— 必须把现场留下来
                    _log.Warn("ODMF", $"7236 连接关闭（{peer}，authenticated={session.Authenticated}，"
                                      + $"共收 {totalRead}B，但残留 {pending.Count}B 没能解析成帧）："
                                      + Head(pending.ToArray(), 96));
                }
                else
                {
                    _log.Info("ODMF", $"7236 连接关闭（{peer}，authenticated={session.Authenticated}，共收 {totalRead}B）");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.Exception("ODMF", ex, $"7236 会话异常（{peer}）");
        }
        finally
        {
            // 先把流摘掉：后台的兜底定时器可能正拿着这条 Session 准备写，别让它写已释放的 socket。
            session.Stream = null;
            session.HandshakeDeadline = null;

            // 这条连接自己的媒体面（UDP socket + DTLS）随连接一起释放；
            // 如果它正是给 UI 供画面的那条，把 _mediaSession 让出来，另一条连接下次有帧就能接手。
            DisposeMedia(session);

            ForgetSession(session);

            // 与上面的 Increment 一一对应（放在最后，确保 HasRecentlyOpenedConnection 覆盖到收尾全过程）。
            Interlocked.Decrement(ref _openConnections);
        }
    }

    /// <summary>
    /// 按 <c>[2B 大端长度][body]</c> 拆手机方向的消息 —— **两个方向同一种帧格式**。
    ///
    /// 曾经在这里踩过一个坑（2026-10-30 23:57 / 2026-10-31 00:07 两轮全失败的直接原因）：
    /// 官方抓包里手机先发 **1 个字节的独立 TCP 段**（`01`），紧接着发 427B body，
    /// 看上去像「`0x01` 标记 + 长度 + body」。其实那是 **2 字节长度的高字节**：
    /// 手机回包长度 426 = `0x01AA`，低字节 `0xAA` 落在下一个 TCP 段的第一字节，
    /// 于是两段拼起来正好是长度前缀。按「标记 + 长度」解析会把 `AA 7B` 当成长度 43643，
    /// 于是一直等一个永远不来的帧，手机那边等到超时直接关连接（日志只有 `共收 425B`、没有任何解析行）。
    ///
    /// 交叉验证（官方抓包 帧 6972/6973/6983+7009/7014/7015）：
    /// <code>
    /// PC   -> 手机  00 52 + 82B   OdmfAuthRequest     (0x0052 = 82)
    /// 手机 -> PC    01 AA + 426B  OdmfAuthResponse    (0x01AA = 426)
    /// PC   -> 手机  01 1A + 282B  AuthSuccess         (0x011A = 282)
    /// 手机 -> PC    01 AC + 428B  OdmfAuthResponse    (0x01AC = 428)
    /// </code>
    /// 返回 false 表示流已不可用。
    /// </summary>
    private async Task<bool> DrainFramesAsync(NetworkStream stream, Session session, List<byte> pending, CancellationToken ct)
    {
        while (true)
        {
            // [*] 配对之后**分帧没有变**：双向仍然是 `[2B 大端长度][body]`，变的只是 body 的内容 ——
            //   要么是加密帧 `[1B 0x01][13B ASCII 毫秒][12B nonce][密文||16B tag]`，
            //   要么是明文小 JSON（`{"cmd":"ping"}`，14B）。
            //
            //   旧版（2026-10-31 01:25）在这里整段短路成「只留证不解析」，后果是**把手机的 ping 全丢了**：
            //   手机 3s 一次 ping、约 30s 收不到 pong 就断连，而日志里却写「等手机的 transport 帧」，
            //   看起来像卡在握手，实际是自己不应答心跳。别再短路。
            //
            //   解密/分派在 HandlePhoneFrameAsync -> HandleTransportFrameAsync，
            //   密钥与 nonce 语义见 Session.OdmfKey / SendEncryptedAsync 的注释。

            if (pending.Count < 2)
            {
                return true;    // 长度前缀还没收全
            }

            var length = (pending[0] << 8) | pending[1];

            // 官方帧长都在几十到几百字节；上界给足 16KB。超出说明帧头已经错位，
            // 与其无限等下去，不如把现场打出来（这是上面那个坑唯一能被发现的地方）。
            if (length == 0 || length > MaxFrameLength)
            {
                var raw = pending.ToArray();
                _log.Warn("ODMF", $"7236 帧头异常（{session.Peer}）：首两字节 "
                                  + $"0x{raw[0]:X2}{raw[1]:X2} -> 长度 {length}，"
                                  + $"已收 {raw.Length}B：{Head(raw, 96)}");
                pending.Clear();
                return true;
            }

            if (pending.Count < 2 + length)
            {
                return true;    // body 还没收全
            }

            var body = pending.GetRange(2, length).ToArray();
            pending.RemoveRange(0, 2 + length);

            await HandlePhoneFrameAsync(stream, session, body, ct).ConfigureAwait(false);
        }
    }

    private async Task HandlePhoneFrameAsync(NetworkStream stream, Session session, byte[] body, CancellationToken ct)
    {
        if (body.Length == 0)
        {
            return;
        }

        // ① 明文 JSON（握手四条 + 心跳）。注意 ping 是**紧凑 JSON**（14B），pong 是 pretty（22B），
        //    官方两个方向不一样，别拿同一个模板套。
        if (body[0] == (byte)'{')
        {
            var text = Encoding.UTF8.GetString(body);
            _log.Info("ODMF", $"手机 -> PC（{session.Peer}）JSON {body.Length}B：{LogSensitive.Text(text)}");

            if (text.Contains("\"ping\"", StringComparison.Ordinal))
            {
                session.LastPingUtc = DateTime.UtcNow;
                await SendPongAsync(stream, ct).ConfigureAwait(false);
            }
            else if (text.Contains("\"pong\"", StringComparison.Ordinal))
            {
                // 手机对我们 pong 的回应（也可能只是它自己的心跳回包）。
                _log.Info("ODMF", $"手机 -> PC pong（{session.Peer}）");
            }
            else if (text.Contains("\"bye\"", StringComparison.Ordinal))
            {
                _log.Info("ODMF", "手机发来 bye —— 对端主动结束 ODMF 会话");
            }
            else if (text.Contains("\"COMMAND\"", StringComparison.Ordinal))
            {
                // 防御性分支：官方的 COMMAND 帧走密文，真走明文时也别把 interaction 丢掉。
                await HandleCustomBroadcastAsync(stream, session, text, ct).ConfigureAwait(false);
            }

            if (TryParseAuthResponse(body, out var auth))
            {
                await HandleAuthResponseAsync(stream, session, auth, ct).ConfigureAwait(false);
            }

            return;
        }

        // ② 加密帧（0x01 开头）：配对前后的**所有业务消息**都走这里
        if (body[0] == 0x01)
        {
            await HandleTransportFrameAsync(stream, session, body, ct).ConfigureAwait(false);
            return;
        }

        _log.Warn("ODMF", $"无法识别的帧（{session.Peer}）{body.Length}B 首字节 0x{body[0]:X2}：{Head(body, 96)}");
    }

    /// <summary>
    /// 解一帧配对后的加密消息（`[1B 0x01][13B ASCII 毫秒][12B nonce][密文||16B tag]`）。
    ///
    /// **参数已全部实证定案（2026-10-31 09:10，用真机日志里的两帧离线穷举命中）**：
    /// <code>
    /// key   = OdmfKey（AuthSuccess 明文里那把 `key`，base64->32 原始字节）
    /// nonce = 帧内 ts 之后的 12 字节原文
    /// AAD   = 帧内那 13 个 ASCII 数字（毫秒）的原始字节
    /// </code>
    /// 两帧（`1793408585655` / `1793408585722`）都解出 <c>{"cmd":"PairRequest"}</c>，
    /// 用 ECDH 共享密钥怎么试都解不开 => 配对后换钥，别再拿 sharedKey 试。
    ///
    /// 解不开时的处理：**不猜、不硬发 PairSuccess**，只把现场（ts / nonce / 密文头）打出来。
    /// 旧版「收到任意二进制帧就回 PairSuccess」会让日志出现假的成功。
    /// </summary>
    private async Task HandleTransportFrameAsync(
        NetworkStream stream,
        Session session,
        byte[] body,
        CancellationToken ct)
    {
        const int TsLen = 13;
        const int NonceLen = 12;
        const int Prefix = 1 + TsLen + NonceLen;

        if (body.Length <= Prefix + TagSize)
        {
            _log.Warn("ODMF", $"加密帧过短（{body.Length}B）：{Head(body, 64)}");
            return;
        }

        var tsBytes = body.AsSpan(1, TsLen).ToArray();
        var tsText = Encoding.ASCII.GetString(tsBytes);
        if (!tsText.All(char.IsAsciiDigit))
        {
            _log.Warn("ODMF", $"加密帧时间戳位不是 13 位数字（\"{tsText}\"）：{Head(body, 64)}");
            return;
        }

        var nonce = body.AsSpan(1 + TsLen, NonceLen).ToArray();
        var cipher = body.AsSpan(Prefix).ToArray();
        var key = session.OdmfKey;

        if (key is null)
        {
            _log.Warn("ODMF", "加密帧解不了：session.OdmfKey 为空（AuthSuccess 还没发或明文里的 key 没落库）");
            return;
        }

        if (!TryDecryptGcm(key, nonce, cipher, tsBytes, out var plain))
        {
            _log.Warn("ODMF", $"[X] 加密帧解不开（{body.Length}B，ts={tsText}，nonce={Convert.ToHexString(nonce)}）"
                              + $"—— key=OdmfKey / nonce=帧内12B / AAD=ts13 这套是对过的，解不开说明手机换了钥或换了 nonce 位置");
            return;
        }

        var text = Encoding.UTF8.GetString(plain);
        var printable = ToPrintable(plain);

        // cmd 用轻量取值，不引 JSON 解析器（项目零依赖）
        // [*] 判别规则：`cmd` 为 send 或缺失时用内层/顶层 `type`，否则用 `cmd`。
        //   - 控制消息：`{"cmd":"ping"}` / `{"cmd":"PairRequest"}` / `{"cmd":"customBroadcast",...}`
        //   - 业务消息：`{"cmd":"send","msg":"<内层 JSON 文本>"}`（手机 odmfs/odmfa.java），
        //     内层是 `{"type":"answer","sdp":…}` / `{"type":"candidate","id":…,"label":…}`
        //     / `{"type":"offer",...}` / `{"type":"remove_candidate","candidates":[…]}`。
        //   不先把 msg 拆出来，内层的 type/sdp/candidate 全藏在字符串里，一条都认不出来
        //   （真机 logcat 里就是 `JSONException: No value for msg`）。
        var cmd = ExtractStringField(text, "cmd");
        if (cmd == "send")
        {
            var inner = UnescapeJsonString(ExtractRawJsonValue(text, "msg"));
            if (inner.Length > 0)
            {
                text = inner;
            }
        }

        var type = ExtractStringField(text, "type");
        var op = cmd.Length == 0 || cmd == "send" ? type : cmd;

        // [*] 手机发来的 customBroadcast 有两种外形：套壳（`cmd=customBroadcast` + `data`）
        //   和**裸对象**（`{"COMMAND":"interaction","width":…}`）。抓包里 interaction 的
        //   明文 104-42=62B，正好是裸对象 —— 它既没有 cmd 也没有 type，
        //   按 cmd 分发会落进 default 当成未知帧，于是永远不会回 SET、也不会发 offer。
        if (op.Length == 0 && text.Contains("\"COMMAND\"", StringComparison.Ordinal))
        {
            op = "customBroadcast";
        }

        if (!session.Paired && !session.Authenticated)
        {
            // 理论上走不到（Authenticated 在 AuthSuccess 前就置位），留个日志锚点
            _log.Warn("ODMF", "在未认证的连接上收到加密帧（异常时序）");
        }

        // [!!] 单帧异常绝不能带崩连接。2026-10-31 22:23 真机：候选帧解析越界抛
        //   IndexOutOfRangeException，冒到 HandleClientAsync 的 catch 里 →
        //   日志「7236 会话异常」→ 连接、Peer、DataChannel 全被拆掉，
        //   此时 offer/answer 已经完全成功（媒体面就差 ICE）。业务帧处理一律就地兜住，
        //   只丢这一帧。
        try
        {
            switch (op)
            {
                case "PairRequest":
                    _log.Info("ODMF", $"[OK] 解出手机加密帧 {plain.Length}B -> cmd=PairRequest"
                                      + "（AuthSuccess 被接受，且 transport 加密已对齐）");
                    _anyAuthenticated = true;
                    await SendPairSuccessAsync(stream, session, ct).ConfigureAwait(false);

                    // [*] 官方时序（2026-10-31 抓包逐毫秒核对）：PairSuccess -> SET ×2
                    //   -> 手机发 interaction -> 我们回 SET -> offer。
                    //   [!!] 但 offer **不等** interaction：手机只在 MEDIA_CONNECTED 时才发
                    //   interaction（`b2/y.java:248`），而 MEDIA_CONNECTED 的前提就是我们这条
                    //   offer/answer 已经通了 —— 等它就是死锁（14:26 那轮手机全程只回 ping）。
                    await BeginCastRoundAsync(stream, session, ct).ConfigureAwait(false);
                    break;

                case "ping":
                    session.LastPingUtc = DateTime.UtcNow;
                    await SendPongAsync(stream, ct).ConfigureAwait(false);
                    break;

                case "bye_ack":
                    NotePhoneExitAck("bye_ack");
                    _log.Info("ODMF", $"[BYE] 手机回 bye_ack（{session.Peer}）—— 对端确认会话结束");
                    break;

                case "bye":
                    _log.Info("ODMF", "手机加密帧 cmd=bye —— 对端主动结束会话");
                    break;

                case "answer":
                case "offer":
                case "pranswer":
                    // 手机方向的 SDP。我们只发 offer，所以正常只会拿到 answer。
                    await HandleRemoteSdpAsync(text, plain.Length, op, session, ct).ConfigureAwait(false);
                    break;

                case "candidate":
                    await HandleRemoteCandidateAsync(text, session, ct).ConfigureAwait(false);
                    break;

                case "customBroadcast":
                    await HandleCustomBroadcastAsync(stream, session, text, ct).ConfigureAwait(false);
                    break;

                default:
                    _log.Info("ODMF", $"手机加密帧 {plain.Length}B -> op={(op.Length > 0 ? op : "(空)")}"
                                      + $"（cmd={cmd}, type={type}）：{printable}");
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            throw;                                  // 收尾取消要往上走，不能吞
        }
        catch (Exception ex)
        {
            _log.Exception("ODMF", ex, $"处理业务帧失败（op={(op.Length > 0 ? op : "(空)")}，"
                                       + $"{plain.Length}B）—— 已丢弃该帧，连接保持");
        }
    }

    /// <summary>
    /// 回 <c>pong</c>。
    /// 官方 PC 方向的 pong body 是 **22B 的 pretty JSON + 末尾 LF**（`docs/evidence/odmf-7236-55854-ascii.txt`
    /// 第 164 行），与手机方向的紧凑 `{"cmd":"ping"}`（14B）**不对称**，这里照抄 22B 形态。
    /// </summary>
    private Task SendPongAsync(NetworkStream stream, CancellationToken ct)
        => SendAsync(stream, "{\n   \"cmd\" : \"pong\"\n}", ct);

    // ─────────────────────────────────────────────────────────────────────
    // 身份校验 + AuthSuccess
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 校验手机身份并回 AuthSuccess。
    ///
    /// **算法定案（2026-10-31 00:13 真机日志离线穷举，6/6 样本一致命中）**：
    /// <code>
    /// key   = ECDH 原始 X（32B，P-256，不做任何哈希）      <- 官方 odmf.dll: EVP_PKEY_derive -> 对象 +0x48
    /// nonce = base64(auth_info.iv)（12B）
    /// AAD   = auth_info.timestamp 的 ASCII 字节（13 位毫秒）  <- 前几轮「4×4 候选全败」的真因
    /// 密文   = 明文(8B) || tag(16B)，明文 = 我方向手机通告的 odmf id
    /// </code>
    /// 证据：`F764B11C…9B33` + `kZXH0NlREBZbfHfa` + `"1793376808457"` -> 解得 `51252083`，
    /// 6 条连接的 6 组 (iv, ts, 密文) 全部解出同一个 id。
    ///
    /// 仍保留少量兜底候选（KDF × AAD），因为 tag 校验是确定性的：解得开才算对，
    /// 全解不开就一条都不发（宁可不继续，也不瞎猜）。
    /// </summary>
    private async Task HandleAuthResponseAsync(
        NetworkStream stream,
        Session session,
        AuthResponse auth,
        CancellationToken ct)
    {
        var phonePublicKeyB64 = auth.PublicKey;
        var phoneTimestamp = auth.Timestamp;

        if (!TryImportPhoneKey(phonePublicKeyB64, out var phoneKey) || phoneKey is null)
        {
            _log.Warn("ODMF", $"手机公钥解析失败：{LogSensitive.Base64(phonePublicKeyB64)}");
            return;
        }

        using (phoneKey)
        {
            var contexts = SnapshotAuthContexts();
            if (contexts.Count == 0)
            {
                _log.Warn("ODMF", $"[X] 拒绝 AuthResponse：本进程还没签发过 odmf_auth_info（没有任何可匹配的上下文）");
                return;
            }

            var phoneDer = Convert.FromBase64String(phonePublicKeyB64);
            session.PhoneKeyDer = phoneDer;
            session.PhoneTimestamp = phoneTimestamp;
            session.PhoneKeyBase64 = phonePublicKeyB64;
            session.PhoneBusId = auth.BusId;
            session.PhoneUserName = auth.UserName;

            // [*] 定案的那把 AAD：手机 auth_info.timestamp 原文
            var phoneTsBytes = Encoding.ASCII.GetBytes(phoneTimestamp);

            _log.Info("ODMF", $"  手机 auth_info.timestamp = \"{phoneTimestamp}\""
                              + "（手机->PC 方向的 AAD，已定案）；"
                              + $"手机 auth_info.iv(base64->原文) = \"{TryDecodeIvText(auth.Iv)}\"");

            byte[] cipher, iv;
            try
            {
                cipher = Convert.FromBase64String(auth.Cipher);
                iv = Convert.FromBase64String(auth.Iv);
            }
            catch (FormatException)
            {
                _log.Warn("ODMF", $"encrypt_cipher / iv 不是合法 base64：{LogSensitive.Base64(auth.Cipher)} / {LogSensitive.Base64(auth.Iv)}");
                return;
            }

            _log.Info("ODMF", $"手机 encrypt_cipher {cipher.Length}B（明文应为 {cipher.Length - TagSize}B）、"
                              + $"iv {iv.Length}B");

            if (cipher.Length <= TagSize)
            {
                _log.Warn("ODMF", $"encrypt_cipher 太短（{cipher.Length}B），不像 GCM 密文");
                return;
            }

            AuthContext? matchedContext = null;
            byte[]? matchedKey = null;
            byte[]? matchedAad = null;
            var matchedKeyName = string.Empty;
            var idMismatch = false;
            var phonePublicKey = phoneKey.PublicKey;

            // 按最近签发顺序逐一尝试：同一轮手机可能并发 2–4 条连接，旧一轮的上下文在宽限期内也保留。
            foreach (var authContext in contexts)
            {
                if (!authContext.TryDeriveRaw(phonePublicKey, out var raw))
                {
                    continue;
                }

                var idBytes = Encoding.ASCII.GetBytes(authContext.IdDigits);

                // ① 定案路径：rawECDH + base64(iv) + AAD=手机 ts
                if (phoneTsBytes.Length > 0
                    && TryDecryptGcm(raw, iv, cipher, phoneTsBytes, out var plainFast))
                {
                    if (CryptographicOperations.FixedTimeEquals(plainFast, idBytes))
                    {
                        matchedContext = authContext;
                        matchedKey = raw;
                        matchedAad = phoneTsBytes;
                        matchedKeyName = "key=rawECDH, aad=phone.auth_info.timestamp";
                        break;
                    }

                    idMismatch = true;
                    continue;
                }

                // ② 兜底候选：KDF × AAD 全试一遍，解出的明文仍必须等于对应上下文的 id。
                if (TryDecryptWithCandidates(
                        raw, idBytes, phoneDer, phoneTsBytes, cipher, iv,
                        out var candidatePlain, out var candidateKey, out var candidateAad, out var candidateName))
                {
                    if (CryptographicOperations.FixedTimeEquals(candidatePlain, idBytes))
                    {
                        matchedContext = authContext;
                        matchedKey = candidateKey;
                        matchedAad = candidateAad;
                        matchedKeyName = candidateName;
                        break;
                    }

                    idMismatch = true;
                }
            }

            if (matchedContext is null || matchedKey is null || matchedAad is null)
            {
                if (idMismatch)
                {
                    _log.Warn("ODMF", "[X] 拒绝 AuthResponse：回传的 id 与任一已签发上下文都不一致，"
                                      + "不会再下发 AuthSuccess。");
                }
                else
                {
                    _log.Warn("ODMF", $"[X] 拒绝 AuthResponse：{contexts.Count} 个已签发上下文都解不开"
                                      + "（手机可能用了已被淘汰的旧 rsp_odmf_key，或密钥/iv/密文异常）—— "
                                      + "握手停在这里，不会发 AuthSuccess。");
                }

                session.Key = null;
                session.Aad = null;
                session.AuthInfoContext = null;
                session.Authenticated = false;
                return;
            }

            session.Key = matchedKey;
            session.Aad = matchedAad;
            session.KeyName = matchedKeyName;
            session.AuthInfoContext = matchedContext;

            _log.Info("ODMF", $"[OK] 身份校验成功：KDF={session.KeyName}，id 校验一致（明文已隐藏）");

            session.Authenticated = true;
            session.HandshakeDeadline?.CancelAfter(Timeout.Infinite);
            await SendAuthSuccessAsync(stream, session, ct).ConfigureAwait(false);
        }
    }

    /// <summary>单次 AES-GCM 解密尝试（key 16/24/32B 均可）；tag 不对返回 false（不抛）。</summary>
    private static bool TryDecryptGcm(byte[] key, byte[] nonce, byte[] cipher, byte[] aad, out byte[] plain)
    {
        plain = Array.Empty<byte>();
        if (cipher.Length <= TagSize || nonce.Length != 12
            || key.Length is not (16 or 24 or 32))
        {
            return false;
        }

        var cipherText = cipher.AsSpan(0, cipher.Length - TagSize).ToArray();
        var tag = cipher.AsSpan(cipher.Length - TagSize).ToArray();
        var buf = new byte[cipherText.Length];

        try
        {
            using var gcm = new AesGcm(key, TagSize);
            gcm.Decrypt(nonce, cipherText, tag, buf, aad);
            plain = buf;
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            // nonce / key 长度不合法，视为这组候选不对
            return false;
        }
    }

    /// <summary>
    /// 兜底：把候选 KDF × 候选 AAD 全试一遍，用 GCM tag 判定哪一组是对的。
    /// 定案的是「rawECDH + AAD=手机 ts」，这里只是防固件差异，不作为主路径。
    /// </summary>
    private static bool TryDecryptWithCandidates(
        byte[] raw, byte[] idBytes, byte[] phoneDer, byte[] phoneTsBytes,
        byte[] cipher, byte[] iv,
        out byte[] plain, out byte[] sessionKey, out byte[] sessionAad, out string keyName)
    {
        plain = Array.Empty<byte>();
        sessionKey = Array.Empty<byte>();
        sessionAad = Array.Empty<byte>();
        keyName = string.Empty;

        var cipherText = cipher.AsSpan(0, cipher.Length - TagSize).ToArray();
        var tag = cipher.AsSpan(cipher.Length - TagSize).ToArray();

        var keys = new List<(string Name, byte[] Key)>
        {
            ("rawECDH", raw),
            ("SHA256(rawECDH)", SHA256.HashData(raw)),
            ("HKDF-SHA256(rawECDH,salt=∅,info=∅)", Hkdf(raw, Array.Empty<byte>(), Array.Empty<byte>())),
            ("HKDF-SHA256(rawECDH,salt=∅,info=id)", Hkdf(raw, Array.Empty<byte>(), idBytes)),
        };

        var aads = new List<(string Name, byte[] Value)>
        {
            ("phoneTS", phoneTsBytes),
            ("∅", Array.Empty<byte>()),
            ("id", idBytes),
            ("phonePK", phoneDer),
            ("heycast_odmf", Encoding.ASCII.GetBytes(UserName)),
        };

        foreach (var (kdfName, key) in keys)
        {
            foreach (var (aadName, aad) in aads)
            {
                var buf = new byte[cipherText.Length];
                try
                {
                    using var gcm = new AesGcm(key, TagSize);
                    // 空数组 = 无 AAD，与传 null 等价；显式传数组避免可空性告警
                    gcm.Decrypt(iv, cipherText, tag, buf, aad);

                    sessionKey = key;
                    sessionAad = aad;
                    keyName = $"key={kdfName}, aad={aadName}";
                    plain = buf;
                    return true;
                }
                catch (CryptographicException)
                {
                    // tag 不匹配 = 这组候选不对，继续试
                }
                catch (ArgumentException)
                {
                    // nonce / key 长度不合法（例如 iv 不是 8–128 字节），同样视为这组候选不对
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 回 <c>AuthSuccess</c>。**参数已全部由官方 <c>odmf.dll</c> 静态反编译定案**
    /// （见 <c>docs/反编译报告-ODMF-AuthSuccess-2026-10-31.md</c>）：
    ///
    /// <list type="bullet">
    /// <item>AES-256 key = <b>SharedKey</b>（ECDH 原始 32B，<c>GetSharedKey</c>），<b>不是</b>明文里那把 key；</item>
    /// <item>nonce = 12 个 ASCII 数字；</item>
    /// <item>AAD = 外层 JSON <c>timestamp</c> 那 13 个 ASCII 数字的原始字节；</item>
    /// <item>明文 = <b>88B</b>，jsoncpp pretty（3 空格、<c>"k" : v</c>、键排序、末尾 LF），<b>只有 id / key 两个键</b>。</item>
    /// </list>
    ///
    /// [!] 历史教训：00:30 那版把「88B = 紧凑 JSON 86B + CRLF 2B」当结论，长度**凑巧**也是 88，
    /// 但字段集（多塞了 <c>timestamp</c>）、<c>id</c> 编码（原始数字 vs base64）、
    /// <c>key</c> 编码（hex 32 字符 vs base64 44 字符）三处全错 => 手机一律 40ms 断连。
    /// <b>长度对 ≠ 字节对</b>，别再靠长度反推结构。
    /// </summary>
    private async Task SendAuthSuccessAsync(NetworkStream stream, Session session, CancellationToken ct)
    {
        var key = session.Key;
        var authContext = session.AuthInfoContext;
        if (key is null || authContext is null)
        {
            return;
        }

        // 明文里那把 `key` 不只是「给手机看的凭据」：配对之后的 transport 层
        // （`01 + ts13 + nonce12 + 密文`）用的就是它。这里提前落到 session，
        // 后面解手机帧 / 发我方帧都从 session.OdmfKey 取（见 Session.OdmfKey 注释）。
        session.OdmfKey = Convert.FromBase64String(authContext.SuccessKey);

        // iv：**12 个 ASCII 数字**，JSON 里再 base64 一层 => 16 字符；
        // nonce 就是这 12 个数字字符本身（手机侧 base64decode(iv) 得到的就是它，双方用同一个）。
        //
        // 形态按抓包定：`MTc0MDk0ODgyNDU1` -> `174094882455`，而 rsp_odmf_key 里
        // `"id" : "MTc0MDk0ODg="` -> `17409488` => **iv 前 8 位就是 odmf id**，后 4 位随机。
        // [!] 反编译报告 §2.5 说「iv 与 id 不相同」是笔误：它把 id 记成了 `17409408`（少一位）。
        //
        // 为什么不干脆发 12 位纯随机（反汇编看起来是 `sub_1802ED660(&v98, 12)`）：
        // nonce 只要双方一致就能解密，内容本身不参与校验，所以两种都能通；
        // 但若手机侧真的校验了「前 8 位 = 通告的 id」，纯随机必挂、这个形态必过
        // => 取「id + 4 位随机」，它是两种假设的交集，严格更安全。
        var iv = authContext.IdDigits + RandomDigits(4);
        var ivBytes = Encoding.ASCII.GetBytes(iv);

        // timestamp：要 **13 位数字**。官方 `sub_1802ED660(&v96, 13)` 是纯随机数字串 ——
        // 铁证：抓包 ts = `1711527614232`（2024-03-27），而同一帧里 `OdmfAuthRequest.msg`
        // 换算出来是 2026-10-30 19:57 UTC，同一个进程不会既 2024 又 2026 => ts 不是真实时间。
        // 手机对 ts 不做时钟窗口校验（官方自己都发 2024 年），这里用真实毫秒即可，
        // 唯一硬要求是 13 位；用真实时间还能顺带让日志可读。
        var ts = NowMs13();

        // [*] 明文 = 88B，jsoncpp StyledWriter 形态（3 空格缩进、`"k" : v`、键按字典序），末尾一个 LF。
        //   官方内层**只有 id / key 两个键，没有 timestamp**。
        //   逐字节验算：`{\n`(2) + `   "id" : "<12>",\n`(26) + `   "key" : "<44>"\n`(58) + `}`(1) + `\n`(1) = 88
        //   —— 与抓包 `encrypt_cipher` 140 个 base64 字符 = 104B、减 16B GCM tag 完全一致。
        var plain = "{\n"
                    + "   \"id\" : \"" + authContext.IdBase64 + "\",\n"
                    + "   \"key\" : \"" + authContext.SuccessKey + "\"\n"
                    + "}\n";
        var plainBytes = Encoding.UTF8.GetBytes(plain);
        _log.Info("ODMF", $"AuthSuccess 明文 {plainBytes.Length}B（官方 88B）："
                          + LogSensitive.Text(plain.Replace("\n", "\\n")));

        // [*] AAD（PC->手机）= 外层 JSON 的 `timestamp` 那 13 个 ASCII 数字的**原始字节**。
        //   依据：`odmf.dll` 里 `AuthUtil::EncryptAes256Gcm(out, plain, key, iv, aad)` 的第 5 实参，
        //   直通 BoringSSL `EVP_AEAD_CTX_seal(..., ad, ad_len)`；该实参与写进 JSON 的 ts 是同一个 std::string。
        //   旧版的「12 候选探针表」已删除 —— 前几轮失败的真因是明文结构错，与 AAD 无关。
        var aad = Encoding.ASCII.GetBytes(ts);

        var cipherText = new byte[plainBytes.Length];
        var tag = new byte[TagSize];
        try
        {
            using var gcm = new AesGcm(key, TagSize);
            gcm.Encrypt(ivBytes, plainBytes, cipherText, tag, aad);
        }
        catch (Exception ex)
        {
            _log.Exception("ODMF", ex, "AuthSuccess 加密失败");
            return;
        }

        var cipherAll = new byte[cipherText.Length + TagSize];
        cipherText.CopyTo(cipherAll, 0);
        tag.CopyTo(cipherAll, cipherText.Length);

        // 外层 JSON：字段与抓包一致（Gson 会把 key 按字母序输出，顺序无所谓）
        var json = "{\n"
                   + "   \"auth_version\" : 1,\n"
                   + "   \"cmd\" : \"AuthSuccess\",\n"
                   + "   \"encrypt_cipher\" : \"" + Convert.ToBase64String(cipherAll) + "\",\n"
                   + "   \"iv\" : \"" + Convert.ToBase64String(ivBytes) + "\",\n"
                   + "   \"timestamp\" : \"" + ts + "\"\n"
                   + "}";

        await SendAsync(stream, json, ct).ConfigureAwait(false);
        session.AuthSuccessSentUtc = DateTime.UtcNow;

        // 两个长度都对着抓包硬校验：明文 88B / 密文 104B / 密文 base64 140 字符。
        // 任一项不符就说明明文模板被改坏了，先在日志里喊出来，别等手机 40ms 断连才回头找。
        var lenMark = plainBytes.Length == 88 && cipherAll.Length == 104 ? "[OK]" : "[!] 与官方不符";
        _log.Info("ODMF", $"已回 AuthSuccess {lenMark}（明文 {plainBytes.Length}B/官方 88B，"
                          + $"密文 {cipherAll.Length}B/官方 104B；iv={LogSensitive.Text(iv)}，ts={ts}，AAD=AuthSuccess.timestamp(13B)）"
                          + " —— 等手机的 transport 帧");
    }

    /// <summary>
    /// 回 <c>PairSuccess</c>。字段逐字照抓包（含 <c>x264=1</c>、<c>high_performance=1</c>，
    /// 说明视频编码是 H.264、走高性能通道）。
    /// </summary>
    private async Task SendPairSuccessAsync(NetworkStream stream, Session session, CancellationToken ct)
    {
        // 这一条若是本轮第一条配对成功的连接，就把上一轮的判定状态清零（见 EnsureCastRoundStarted）。
        var newRound = EnsureCastRoundStarted();

        var json = "{\n"
                   + "   \"cmd\" : \"PairSuccess\",\n"
                   + "   \"high_performance\" : \"1\",\n"
                   + "   \"platform\" : \"windows\",\n"
                   + "   \"remote_transportbus_id\" : \"" + session.TransportBusId + "\",\n"
                   + "   \"remote_user_id\" : \"1234\",\n"
                   + "   \"remote_user_name\" : \"win_client\",\n"
                   + "   \"sdk_version\" : \"\",\n"
                   + "   \"x264\" : \"1\"\n"
                   + "}";

        await SendAsync(stream, json, ct).ConfigureAwait(false);
        session.Paired = true;
        session.PairedUtc = DateTime.UtcNow;

        // 挂进「已配对且活着」的表：① 收尾时逐个发 bye；② 让 OnetChannel 知道别再推
        // rsp_odmf_key 了（每推一次手机就把整场投屏重开一遍 —— 见 HasLivePairedSession）。
        RememberSession(session);

        _log.Info("ODMF", $"已回 PairSuccess —— 配对完成（存活已配对连接 {Volatile.Read(ref _pairedAlive)} 条，"
                          + $"本连接 bus={session.TransportBusId}，phone_bus_id={session.PhoneBusId}）。"
                          + "下一步：SET_PARAMETER ×2 -> offer（含 m=application）-> 等 answer -> DC 上 interaction");

        // 「手机连上来了」：只在本轮第一条连接上报一次，UI 拿去填设备列表的「已连接」。
        // 放在 PairSuccess **之后**：这一刻手机是真的接受了我们（见 HasLivePairedSession 的注释）。
        if (newRound)
        {
            NotifyPeerPaired(session.Peer);
        }
    }

    /// <summary>把 <c>ip:port</c> 拆成纯 IP，再通知订阅方。异常一律吞掉，不能让 UI 的问题带崩信令。</summary>
    private void NotifyPeerPaired(string peer)
    {
        var handler = PeerPaired;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(ExtractPeerIp(peer));
        }
        catch (Exception ex)
        {
            _log.Exception("ODMF", ex, "PeerPaired 处理失败（不影响投屏）");
        }
    }

    private void NotifyCastEnded(string peer)
    {
        var handler = CastEnded;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(ExtractPeerIp(peer));
        }
        catch (Exception ex)
        {
            _log.Exception("ODMF", ex, "CastEnded 处理失败（不影响收尾）");
        }
    }

    /// <summary><c>"192.168.1.10:54321"</c> -> <c>"192.168.1.10"</c>。解析不了就原样返回。</summary>
    private static string ExtractPeerIp(string peer)
    {
        if (IPEndPoint.TryParse(peer, out var endpoint))
        {
            // [!!] 双栈 socket 上拿到的 IPv4 对端会打印成 ::ffff:192.168.x.x，
            //   设备库按纯 IPv4 建索引 —— 不归一化就永远匹配不上（PeerPaired 的
            //   「已连接设备」和信任名单的 deviceId 都会退化成 ip: 键）。
            return endpoint.Address.IsIPv4MappedToIPv6
                ? endpoint.Address.MapToIPv4().ToString()
                : endpoint.Address.ToString();
        }

        var colon = peer.LastIndexOf(':');
        return colon > 0 ? peer[..colon] : peer;
    }

    // ─────────────────────────────────────────────────────────────────────
    // 投屏媒体面：SET_PARAMETER ×2 -> offer（含 m=application）-> answer -> DC 上 interaction -> SET
    //
    // [*] 官方的表面时序（解析脚本，两条连接一致，单位 ms）：
    //     PairRequest ->(102) PairSuccess ->(0.65) SET 布尔/整数（两条相隔 0.07）
    //       ->(15.5) 手机 interaction ->(611) PC SET 整数 ->(4.1) offer ->(83~88) 手机 answer
    //       ->(106~112) 手机 candidate
    //
    // [!] 但那条 interaction 不是 7236 上的帧，而是手机在 WebRTC 连接进入
    //   MEDIA_CONNECTED 之后从 **DataChannel** 发出来的（`b2/y.java:253` ->
    //   `i2/h.java:n()` -> `i2/o.java:p()` -> `OdmfEngine.sendDataWithDataChannel`）。
    //   抓包里之所以看起来在 offer 之前，是因为官方的 offer 走的是**另一条 7236 连接**
    //   （每条已配对连接各跑一轮，时间轴交错）。所以顺序只能是：
    //     offer(含 m=application) -> answer -> ICE/DTLS -> DC open -> interaction -> SET 走 DC。
    //   等 interaction 才发 offer 会死锁，这正是 10-31 各轮「手机零回应」的原因。
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 配对完成后的第一拍：发两条 <c>SET_PARAMETER</c>（<see cref="_setDelayMs"/> 默认 0，
    /// 官方 0.65ms），然后**立刻起一轮媒体协商**。
    ///
    /// [!] 这里不再等手机的 <c>interaction</c>。21:01 那轮的真机 logcat 把因果关系钉死了：
    ///   手机只在 <c>ConnectionState.MEDIA_CONNECTED</c> 时才调 <c>RemoteDataHandler.n()</c>
    ///   发 interaction（<c>b2/y.java:253</c>），而 MEDIA_CONNECTED 的前提就是我们的
    ///   offer/answer + ICE/DTLS 已经通了 —— 等 interaction 才发 offer 是死锁。
    ///   官方抓包里 offer 之所以比 PairSuccess 晚 631ms，是在备媒体面，不是在等手机。
    ///
    /// 那两条裸 SET 仍按官方外形发（163B / 155B）：手机这次版本的 Java 分发器会因为
    /// 「没有 cmd」把它们丢掉（logcat: <c>cmd is empty</c>），但代价为零，
    /// 而且真正的 SET 在 DataChannel 打开后由 interaction 触发、走 DC 再发一次。
    /// </summary>
    private async Task BeginCastRoundAsync(NetworkStream stream, Session session, CancellationToken ct)
    {
        if (_setDelayMs > 0)
        {
            await Task.Delay(_setDelayMs, ct).ConfigureAwait(false);
        }

        if (session.Stream is null || !session.Paired)
        {
            return;    // 发 SET 之前连接已经断了
        }

        await SendSetParameterAsync(stream, session, ct).ConfigureAwait(false);

        // 官方的两条 SET 相隔 0.066/0.071ms（两个组件各发一条，同一拍），这里默认也背靠背。
        // [!] 但**只发布尔版**，两条内容完全一致。官方抓包里那两条 163B / 155B 长度不同
        //   （`false`→`0` 两处正好差 8B），而手机 `i2/h.c()` 用
        //   `JSONObject.getBoolean("rotatesWithContent")`：传 0 会抛 JSONException，
        //   被那个「包住整个方法」的 catch 吞掉 —— 官方那条 155B 在手机上本来就没生效。
        //   发两条同样的布尔版是冗余保险（手机那边 `CastDisplayManager.t()` 有
        //   `f9110q` 重入保护，重复 SET 只会打一句 "repeated createDisplay, abandon it"）。
        if (_setGapMs > 0)
        {
            await Task.Delay(_setGapMs, ct).ConfigureAwait(false);
        }
        await SendSetParameterAsync(stream, session, ct).ConfigureAwait(false);

        // [*] offer 不在这里同步发：CreateOffer + ICE 收集会阻塞 7236 的心跳读循环。
        StartMediaInBackground(session, "PairSuccess");
    }


    /// <summary>在后台起一轮媒体协商 —— 别把 CreateOffer/ICE 收集压在连接的心跳读循环上。</summary>
    private void StartMediaInBackground(Session session, string trigger)
    {
        var ct = _cts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            try
            {
                await StartMediaAsync(session, ct, trigger).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                _log.Exception("ODMF", ex, $"在 {session.Peer} 上发起媒体协商失败");
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// 在这条连接上铺开媒体面：<c>pc_codec</c> -> <c>CreateOffer（含 DataChannel）</c>
    /// -> 发 offer -> 放行 ICE 候选。
    ///
    /// 每条已配对连接各有一条，互不共享（官方对每条 7236 连接都独立跑一轮，
    /// 抓包里两条连接各有自己的 offer/answer）。触发点是 <c>PairSuccess</c>，
    /// 只发一次（<see cref="Session.OfferSent"/> 去重）。
    /// </summary>
    private async Task StartMediaAsync(Session session, CancellationToken ct, string trigger)
    {
        CastPeer peer;
        int attempt;
        NetworkStream stream;

        lock (_castLock)
        {
            if (session.OfferSent || session.Stream is null)
            {
                if (session.OfferSent)
                {
                    _log.Info("ODMF", $"跳过重复的 offer（{session.Peer}，触发={trigger}）：这条连接已经发过");
                }

                return;
            }

            session.OfferSent = true;
            session.OfferStartedUtc = DateTime.UtcNow;
            stream = session.Stream;
            attempt = ++_castAttempts;

            // 失败判定用的计时从本轮第一条 offer 起跑；新一轮要把它清零（见 EnsureCastRoundStarted）。
            if (_castStartUtc == DateTime.MinValue)
            {
                _castStartUtc = DateTime.UtcNow;
            }

            peer = new CastPeer();
            session.Media = peer;
        }

        // [!] 一律**只发 video**。曾经用「奇数轮纯视频 / 偶数轮加 audio」当对照实验，
        //   2026-10-31 22:22 真机给出了答案：带 audio 的那条，手机回的 answer 里
        //   `m=video` 是 **`a=inactive`**（audio 反而 sendonly），纯视频那条才是
        //   `m=video a=sendonly`。也就是说加 audio 会让手机把视频 m-line 关掉，
        //   而手机一次投屏本来就开 2 条连接 —— 现在两条都按纯视频发，出画面的机会翻倍。
        // [!!!] 音频（2026-11-06）：以前这里是 `const bool withAudio = false` ——
        //   投屏从来没有 m=audio，手机就算被告知「audioPath=0（PC 出声）」也无处可发，
        //   用户感受就是「画面有、没声音」。现在默认开，env OHELPER_CAST_AUDIO=0 可关。
        var withAudio = CastAudioEnabled;
        _log.Info("ODMF", $"> 开始第 {attempt} 轮媒体协商（{session.Peer}，触发={trigger}，"
                          + (withAudio ? "video + audio(opus)" : "video only") + "）");

        peer.PeerLog += msg => _log.Info("CAST", $"[{session.Peer}] {msg}");

        // [*] 这条通道一开，手机那边就是 MEDIA_CONNECTED —— 它会立刻发 interaction 过来。
        //   注意这是 WebRTC 内部的线程回调，不能在里面做阻塞动作。
        //   也不能在这里抢发 SET_PARAMETER：手机是在 MEDIA_CONNECTED 之后才
        //   registerDataListener 的，早到的帧会落进它内部处理器而不是业务层（i2/o）。
        peer.DataChannelOpen += () =>
            _log.Info("ODMF", $"[DC] DataChannel open（{session.Peer}）—— "
                              + "手机已进入 MEDIA_CONNECTED，等它发 interaction");

        peer.DataChannelMessage += text => HandleDataChannelMessage(session, text);

        // 只有第一条真正出画面的流能进解码器 —— 见 ForwardVideo。
        peer.VideoAccessUnit += (bytes, keyFrame, rtpTimestamp)
            => ForwardVideo(session, bytes, keyFrame, rtpTimestamp);

        // 丢帧通知同样只认「正在供画面的那一路」：第二路的丢包不该让第一路停在那儿等关键帧。
        peer.FrameDropped += () =>
        {
            if (!ReferenceEquals(Volatile.Read(ref _mediaSession), session))
            {
                return;
            }

            VideoFrameDropped?.Invoke();
        };

        // 音频与画面**解耦**：手机可以把 audio 开在另一条 ODMF 连接上（实测 :44448 画面、
        // :44456 音频），所以不能再用 _mediaSession 当音频门。谁先送来音频包谁占用，
        // 之后同一轮里另一条连接的音频一律丢弃（防重复出声），直到 DisposeMedia 放行。
        peer.AudioPacket += (opus, rtpTimestamp) =>
        {
            var owner = Interlocked.CompareExchange(ref _audioSession, session, null) ?? session;
            if (!ReferenceEquals(owner, session))
            {
                // 另一条连接已经在供音频了：静默丢弃，不再刷日志。
                return;
            }

            if (!_audioSessionLogged)
            {
                _audioSessionLogged = true;
                _log.Info("ODMF", $"[AUDIO] 音频门已选定 {session.Peer}（画面在 "
                                  + $"{Volatile.Read(ref _mediaSession)?.Peer ?? "无"}）"
                                  + "—— 音频与画面可以走不同连接，已按先到先得绑定");
            }

            AudioPacket?.Invoke(opus, rtpTimestamp);
        };

        peer.VideoSizeChanged += (w, h) =>
        {
            var current = Volatile.Read(ref _mediaSession);
            if (current is null || ReferenceEquals(current, session))
            {
                VideoSizeChanged?.Invoke(w, h);
            }
        };

        peer.LocalCandidateReady += async (candidate, mid, index) =>
        {
            try
            {
                var s = session.Stream;
                if (s is null)
                {
                    return;
                }

                await SendIceCandidateAsync(s, session, candidate, mid, index, ct).ConfigureAwait(false);
                session.LocalCandidatesSent++;
            }
            catch (Exception ex)
            {
                _log.Exception("ODMF", ex, "ICE 候选发送失败");
            }
        };

        // 官方 H.264 不发 pc_codec（见 SendPcCodecAsync），这里保留调用只为支持
        // OHELPER_PC_CODEC 的试验取值。
        await SendPcCodecAsync(stream, session, ct).ConfigureAwait(false);

        string sdp;
        try
        {
            sdp = await peer.CreateOfferAsync(withAudio: withAudio).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // offer 生成失败不应该咬死已经通了的信令通道 —— 心跳还要继续跑。
            _log.Exception("CAST", ex, "生成 offer 失败 —— 媒体面停在这里，ODMF 会话本身没坏");
            return;
        }

        // [*] 完整 SDP 必须进日志：DTLS 的 setup/fingerprint、rtcp-mux、方向、rtpmap
        //   全在头 220B 之后，截断就看不到自己到底发了什么。
        LogFullSdp($"[OUT] 本机 offer（{session.Peer}）", sdp);

        // 一行摘要：音频 m-line 到底带没带、方向是什么。
        // 「没声音」排查的第一刀就是这里 —— offer 里没有 m=audio 时，后面所有解码/播放
        // 都无从谈起，而以前只能去 6KB 的完整 SDP 里肉眼翻。
        var offerAudio = DescribeAudioDirection(sdp);
        _log.Info("ODMF", $"[AUDIO] 本机 offer 的 m=audio："
                          + (offerAudio.Length == 0
                              ? "没有 m=audio（手机无处可发，必然没声音）"
                              : $"方向 {offerAudio}（recvonly = 我们只收，符合预期）"));

        // 官方 `SendDescription` 走的是 SignalingUtils 的信封：{"cmd":"send","msg":"<内层 JSON>"}。
        // JSON 用紧凑形式：SDP 本身有 6KB+，pretty 化只会浪费帧长（2B 长度前缀最多 65535）。
        var offerJson = BuildSignalJson("offer", "\"sdp\" : " + JsonEscape(sdp));
        session.OfferBytes = Encoding.UTF8.GetByteCount(offerJson);
        session.OfferSummary = DescribeSdpSummary(sdp);
        var liveStream = session.Stream;
        if (liveStream is null)
        {
            _log.Warn("ODMF", $"offer 生成期间连接已断开（{session.Peer}），放弃发送");
            return;
        }

        await SendSignalAsync(liveStream, session, offerJson, ct).ConfigureAwait(false);
        session.OfferSentUtc = DateTime.UtcNow;
        _log.Info("ODMF", $"[OUT] 已发 SDP offer（信封 {offerJson.Length}B / SDP {sdp.Length}B，{session.Peer}"
                          + (_plainProbe ? "，明文探针" : string.Empty) + "）—— 等手机的 answer / ICE 候选");

        // [*] offer 已经出门，这时候才允许本地候选流向手机。
        //   见 CastPeer.HoldLocalCandidates：候选早于 offer 会被手机当成无法归属的垃圾帧。
        peer.FlushLocalCandidates();
    }

    /// <summary>
    /// 手机上 DataChannel 发来的业务消息。手机只在 <c>MEDIA_CONNECTED</c> 之后才会
    /// <c>registerDataListener</c> 并开始用这条通道，所以这里的每一条都意味着
    /// 「WebRTC 连通了」—— 这是整条链路上最硬的健康信号。
    /// </summary>
    private void HandleDataChannelMessage(Session session, string text)
    {
        _log.Info("ODMF", $"[DC] 手机 DataChannel -> PC（{session.Peer}）：{LogSensitive.Text(text)}");
        _ = Task.Run(async () =>
        {
            try
            {
                await HandleCustomBroadcastAsync(session.Stream, session, text, _cts?.Token ?? CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _log.Exception("ODMF", ex, "处理 DataChannel 消息失败");
            }
        });
    }

    /// <summary>
    /// 视频访问单元的唯一出口：只放行 <see cref="_mediaSession"/>（第一条真正出画面的连接）。
    ///
    /// 官方对每条 7236 连接都跑媒体协商，两条都可能真出流；但本地只有一个 H.264 解码器，
    /// 两路交错喂进去只会花屏。所以认第一路，其余整帧丢弃；第一路断开后
    /// <see cref="DisposeMedia"/> 会把 <see cref="_mediaSession"/> 让出来，另一路下次有帧就接手。
    /// </summary>
    private void ForwardVideo(Session session, byte[] bytes, bool keyFrame, uint rtpTimestamp)
    {
        if (!ReferenceEquals(Volatile.Read(ref _mediaSession), session))
        {
            lock (_castLock)
            {
                _mediaSession ??= session;
            }

            if (!ReferenceEquals(Volatile.Read(ref _mediaSession), session))
            {
                return;
            }
        }

        VideoAccessUnit?.Invoke(bytes, keyFrame, rtpTimestamp);
    }

    /// <summary>释放并遗忘一条连接的媒体面；如果它正给 UI 供画面，把出口让出来。</summary>
    private void DisposeMedia(Session session)
    {
        var peer = session.Media;
        session.Media = null;

        if (peer is not null)
        {
            try
            {
                peer.Dispose();
            }
            catch
            {
                // 释放失败不影响连接收尾
            }
        }

        lock (_castLock)
        {
            if (ReferenceEquals(_mediaSession, session))
            {
                _mediaSession = null;
            }

            if (ReferenceEquals(_audioSession, session))
            {
                _audioSession = null;
                _audioSessionLogged = false;
            }
        }
    }

    /// <summary>
    /// 新一轮投屏的第一条连接配对成功时，把上一轮的判定状态清零。
    /// 判据：配对表里**一条活着的连接都没有**（手机重新点了投屏 = 上一轮已收摊）。
    /// </summary>
    /// <returns>是否开启了新一轮（true = 上一轮已收尾或还没有任何连接配对成功）。</returns>
    private bool EnsureCastRoundStarted()
    {
        lock (_castLock)
        {
            // 上一轮已经收尾（_castFinished）时，即使旧连接还没从表里摘干净，也算新一轮。
            if (!_castFinished && _pairedSessions.Count > 0 && _castStartUtc != DateTime.MinValue)
            {
                return false;
            }

            // 先递增轮次号，让上一轮可能还挂在 await 里的 FinishCastAsync 立刻失效，
            // 避免它稍后醒来把新一轮的 _castStartUtc / 已连接事件清掉。
            var newRoundId = Interlocked.Increment(ref _castRoundId);
            _castStartUtc = DateTime.UtcNow;
            Interlocked.Exchange(ref _castRoundStartedTicksUtc, _castStartUtc.Ticks);
            _castLostUtc = DateTime.MinValue;
            _castFinished = false;
            _castAnswerReceived = false;
            _castAttempts = 0;
            _interactionsSeen = 0;
            _mediaSession = null;
            _audioSession = null;
            _audioSessionLogged = false;

            // 轮次号：UI 用它判断「这些帧是不是我刚关掉的那一轮的」。
            // 用户关窗后同一轮的帧会继续来（手机的编码器不会因为我们关窗就停），
            // 没有这个号就只能靠「无帧 3s」之类的猜测，结果就是关掉的窗口 46ms 后又自己弹出来。
            _log.Info("ODMF", $"新一轮投屏开始：协商状态已清零（answer/计数/媒体出口），轮次 #{newRoundId}");
            return true;
        }
    }

    /// <summary>
    /// 取 SDP 里 <c>m=audio</c> 那一段的方向属性，返回 <c>sendonly</c> / <c>recvonly</c> /
    /// <c>sendrecv</c> / <c>inactive</c>；没有 audio 段则返回空串。
    ///
    /// <para>为什么值得单独写一个：手机 <c>a=inactive</c> 与「我们解码失败」在日志上完全同形
    /// （都是「没声音」），但病因与修法完全相反 —— 前者要补 <c>pc_vdc_audio_event</c>，
    /// 后者才是解码/播放的问题（2026-11-06 15:3x 就栽在这个歧义上）。</para>
    /// </summary>
    private static string DescribeAudioDirection(string sdp) => DescribeMediaDirection(sdp, "m=audio");

    /// <summary>
    /// 给失败摘要用的一行 SDP 概览：三类 m-line 是否在、音视频方向、候选定义数。
    /// 完整 SDP 仍只在 Info 日志里展开；这条摘要进 Warn，默认级别也能落盘。
    /// </summary>
    private static string DescribeSdpSummary(string sdp)
    {
        var video = 0;
        var audio = 0;
        var application = 0;
        var candidates = 0;
        foreach (var rawLine in sdp.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("m=video", StringComparison.Ordinal))
            {
                video++;
            }
            else if (line.StartsWith("m=audio", StringComparison.Ordinal))
            {
                audio++;
            }
            else if (line.StartsWith("m=application", StringComparison.Ordinal))
            {
                application++;
            }
            else if (line.StartsWith("a=candidate:", StringComparison.Ordinal))
            {
                candidates++;
            }
        }

        var videoDir = DescribeMediaDirection(sdp, "m=video");
        var audioDir = DescribeMediaDirection(sdp, "m=audio");
        return $"m-line video×{video}/audio×{audio}/application×{application}"
               + $"，video={(videoDir.Length > 0 ? videoDir : "无")}"
               + $"，audio={(audioDir.Length > 0 ? audioDir : "无")}"
               + $"，SDP 内候选×{candidates}";
    }

    /// <summary>
    /// 取某一段（<c>m=audio</c> / <c>m=video</c>）的方向。**必须分段**：手机一份 SDP 里有
    /// 三个 m-line，每个都带自己的 <c>a=sendonly/inactive</c>，全局取第一条会张冠李戴。
    /// </summary>
    private static string DescribeMediaDirection(string sdp, string mediaPrefix)
    {
        var inTarget = false;
        foreach (var rawLine in sdp.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                if (inTarget)
                {
                    break;                  // 目标段结束（到了下一个 m-line）
                }

                inTarget = line.StartsWith(mediaPrefix, StringComparison.Ordinal);
                continue;
            }

            if (!inTarget)
            {
                continue;
            }

            if (line is "a=sendonly" or "a=recvonly" or "a=sendrecv" or "a=inactive")
            {
                return line[2..];
            }
        }

        return string.Empty;
    }

    /// <summary>把一份 SDP 分行完整打进日志（接收与发送两处共用）。</summary>
    private void LogFullSdp(string caption, string sdp)
    {
        _log.Info("ODMF", $"{caption}（{sdp.Length}B）：");
        foreach (var rawLine in sdp.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            _log.Info("ODMF", "    " + (line.Length > 160 ? line[..160] + "…" : line));
        }
    }

    /// <summary>
    /// 发一条 <c>{"cmd":"send",...}</c> 业务消息。走的通道由 <see cref="_plainProbe"/> 决定：
    /// 明文 JSON（与 pong 同一套，已确证手机会收）还是 transport 密文帧。
    /// </summary>
    private Task SendSignalAsync(NetworkStream stream, Session session, string json, CancellationToken ct)
        => _plainProbe
            ? SendAsync(stream, json, ct)
            : SendEncryptedAsync(stream, session, json, ct);

    /// <summary>把会话挂进「已配对表」，收尾时逐个发 bye。</summary>
    private void RememberSession(Session session)
    {
        lock (_castLock)
        {
            if (_pairedSessions.Contains(session))
            {
                return;
            }

            _pairedSessions.Add(session);
            Interlocked.Increment(ref _pairedAlive);
            Interlocked.Increment(ref _pairedEpoch);
        }
    }

    /// <summary>连接收尾时摘掉。<see cref="HandleClientAsync"/> 的 finally 里调用。</summary>
    private void ForgetSession(Session session)
    {
        lock (_castLock)
        {
            if (_pairedSessions.Remove(session))
            {
                Interlocked.Decrement(ref _pairedAlive);

                // 记下「最后一条已配对连接掉线」的时刻：看门狗用它走更短的宽限期，
                // 别让用户在一条连接都没有的情况下还干等 25 秒才等到手机能重新锁屏。
                _castLostUtc = DateTime.UtcNow;
            }
        }

        CheckCastFinished("承载投屏的连接都已断开");
    }

    /// <summary>
    /// 判断这一轮投屏是不是已经没救了，是的话就收尾（幂等：一轮只收一次）。
    ///
    /// 「有救」的定义：**还没收到任何一条连接的 answer，且还没超预算**。
    /// 每条已配对连接在 PairRequest 之后都会自己起一轮协商（官方对每条连接都这么做），
    /// 所以这里不再挑「还没试过的候选」—— 那种挑法在第二条连接上会永远返回「还有救」，
    /// 导致看门狗形同虚设。
    /// </summary>
    /// <param name="reason">写进日志的原因。</param>
    private void CheckCastFinished(string reason)
    {
        int roundId;
        long acceptTicksAtSchedule;
        lock (_castLock)
        {
            if (_castFinished || _castAnswerReceived)
            {
                return;      // 已经收过尾，或者根本通了（别打扰正在跑的会话）
            }

            if (_castStartUtc == DateTime.MinValue)
            {
                return;      // 还没开始过一轮，不存在「失败」这回事
            }

            // 连接全掉光了：只再给 _goneGrace 那么点时间（手机可能自己重连），其余情况走总预算。
            var noneLeft = Volatile.Read(ref _pairedAlive) == 0;
            if (noneLeft && HasRecentlyOpenedConnection)
            {
                return;      // 有刚 accept 还没配对的新连接正在握手，别在这时收尾
            }

            var since = noneLeft && _castLostUtc > _castStartUtc ? _castLostUtc : _castStartUtc;
            var budget = noneLeft ? _goneGrace : _castBudget;

            if (DateTime.UtcNow - since < budget)
            {
                return;
            }

            roundId = _castRoundId;
            acceptTicksAtSchedule = Interlocked.Read(ref _lastAcceptTicks);
            _castFinished = true;
        }

        _ = Task.Run(() => FinishCastAsync(
            reason,
            notifyPhone: true,
            roundId: roundId,
            cancelableByNewConnection: true,
            acceptTicksAtSchedule: acceptTicksAtSchedule));
    }

    /// <summary>这个收尾任务对应的轮次是否还是当前轮（新 PairSuccess 会递增轮次号让它失效）。</summary>
    private bool IsFinishStillCurrent(int roundId)
    {
        if (roundId <= 0)
        {
            return true;
        }

        lock (_castLock)
        {
            return _castFinished && _castRoundId == roundId;
        }
    }

    /// <summary>
    /// 看门狗准备收尾时再看一眼有没有新连接：手机可能在宽限期刚结束时重新拨 7236。
    /// 只比较“收尾任务入队之后”是否又 accept 了新连接；已经存在的旧连接（例如
    /// 本轮超时的半死会话）不阻止收尾。新连接随后配对成功会递增轮次号，更早被上面的
    /// <see cref="IsFinishStillCurrent"/> 拦下。
    /// </summary>
    private bool AbortFinishIfNewActivity(int roundId, long acceptTicksAtSchedule)
    {
        lock (_castLock)
        {
            if (!_castFinished || _castRoundId != roundId)
            {
                return true;     // 新轮次已经开始，旧收尾直接退出
            }

            var latestAcceptTicks = Interlocked.Read(ref _lastAcceptTicks);
            if (latestAcceptTicks != acceptTicksAtSchedule && Volatile.Read(ref _openConnections) > 0)
            {
                _castFinished = false;
                _castLostUtc = DateTime.UtcNow;
                _log.Info("ODMF", $"取消旧轮次 #{roundId} 的收尾：检测到新的 7236 连接，"
                                  + "不发送 screen_cast_disconnect，继续等待新协商");
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// [!!] 失败收尾：把「投屏结束」这件事**明确告诉手机**，别让它留在「投屏中」。
    ///
    /// 之前没这一步的后果（用户 2026-10-31 12:5x 实测）：手机 <c>ComputerLinkActivity</c> 常驻、
    /// <c>DeviceManagerService</c> 还被它绑着、<c>CastEngine/PcCastEngine</c> 不回落空闲，
    /// <c>CastManagerService</c> 一直报「投屏中」，**系统据此拒绝锁屏** —— 用户连手机都锁不了。
    ///
    /// 收尾三件事：
    /// <list type="number">
    ///   <item>给每条活着的 7236 连接发 <c>{"cmd":"send","msg":"{\"type\":\"bye\"}"}</c>
    ///     （官方 <c>OdmfSignalingClient.odmfd.odmfh()</c> 反编译实证：
    ///     造 <c>{"type":"bye"}</c> 再经 SignalingUtils 套 <c>cmd=send/msg</c> 发出去；</item>
    ///   <item>释放 PeerConnection（UDP 端口 + DTLS 上下文）；</item>
    ///   <item>抛 <see cref="CastSessionFailed"/>，让 App 层补发 <c>screen_cast_disconnect</c>。</item>
    /// </list>
    /// </summary>
    private async Task FinishCastAsync(
        string reason,
        bool notifyPhone = true,
        int roundId = 0,
        bool cancelableByNewConnection = false,
        long acceptTicksAtSchedule = 0)
    {
        if (!IsFinishStillCurrent(roundId))
        {
            _log.Info("ODMF", $"跳过旧轮次 #{roundId} 的收尾（{reason}）：当前轮次已变化");
            return;
        }

        if (cancelableByNewConnection && AbortFinishIfNewActivity(roundId, acceptTicksAtSchedule))
        {
            return;
        }

        List<Session> alive;
        lock (_castLock)
        {
            alive = _pairedSessions.ToList();
        }

        _log.Warn("ODMF", $"[STOP] 投屏收尾开始（{reason}）—— 轮次 #{roundId}，"
                          + $"attempts={_castAttempts}，answer={_castAnswerReceived}，"
                          + $"interaction={Volatile.Read(ref _interactionsSeen)}，活跃配对={alive.Count}；顺序："
                          + (notifyPhone
                              ? "① screen_cast_disconnect ② bye ③ 拆媒体面 ④ 拆 7236"
                              : "① 跳过 disconnect（退出/断开连接不踢手机回桌面）② bye ③ 拆媒体面 ④ 拆 7236"));
        Breadcrumbs.Mark("odmf.stop.begin", reason);

        // ── ① 先宣告「投屏结束」（走 DataBus 46999，与 7236 无关）──
        // [!] **只有「投屏结束」这个动作才发它**（2026-11-19 用户定案）：
        //    手机端 `handleCastDisconnectEvent → stopMediaAudio()` 的第一句是
        //    `startActivity(ACTION_MAIN/CATEGORY_HOME)` —— 也就是「跳桌面」。
        //    官方在「程序断开连接/退出」时并**不会**让手机回桌面（用户实测确认），
        //    所以退出路径一律传 notifyPhone:false，只做 bye + 拆 7236 + 断链。
        // [!!!] 这一步必须排在拆媒体面**之前**（2026-11-04 定案的根治点）。
        //
        //   手机端 `CastSceneImpl.handleCastDisconnectEvent` 的第一个动作是
        //   `getCastState(Config.CAST_PORT_MIRROR)`；只有状态仍是 `CAST_OPLUS + MIRROR`
        //   才会往下执行 `stopMediaAudio()` 和 `isCastingStatus = false`。
        //
        //   旧顺序是 `bye` → `DisposeMedia` → 这才发 disconnect：媒体面一拆，手机侧的
        //   cast state 已经回落，报文进了处理函数也走不进那个 if ⇒ 手机收不到「投屏结束」，
        //   停在「等 key」，每 10s 一条 913B；PC 一重连就被它当成「恢复上一场投屏」，
        //   于是「什么都没点画面自己出来」。11-03 22:44 那次连「手机跳桌面」都没出现，
        //   就是这个原因（15:57 那次跳了，因为当时媒体面还活着）。
        if (cancelableByNewConnection && AbortFinishIfNewActivity(roundId, acceptTicksAtSchedule))
        {
            return;
        }

        var handler = notifyPhone && IsFinishStillCurrent(roundId) ? CastSessionFailed : null;
        if (notifyPhone && handler is null && !IsFinishStillCurrent(roundId))
        {
            _log.Info("ODMF", $"跳过旧轮次 #{roundId} 的 screen_cast_disconnect：当前轮次已变化");
        }
        if (handler is not null)
        {
            try
            {
                // 给它一个上限：报文本身两连发约 800ms，3s 还没完就说明 DataBus 写卡住了。
                // 不能因为它无上限阻塞，把后面拆媒体面 / 拆 7236 一起拖死。
                var send = handler(reason);
                if (await Task.WhenAny(send, Task.Delay(3000)).ConfigureAwait(false) != send)
                {
                    _log.Warn("ODMF", "发 screen_cast_disconnect 超过 3000ms 未完成 —— "
                                      + "继续往下收尾，不再等它（手机可能收不到这条）");
                }
            }
            catch (Exception ex)
            {
                _log.Exception("ODMF", ex, "CastSessionFailed 处理失败（不影响后续收尾）");
            }
        }
        else if (notifyPhone && IsFinishStillCurrent(roundId))
        {
            _log.Warn("ODMF", "没有订阅 CastSessionFailed —— 手机收不到 screen_cast_disconnect，"
                              + "会一直停在「投屏中」而无法锁屏（App 层接线缺失）");
        }
        else if (!notifyPhone)
        {
            // 退出/断开连接路径：故意不发 —— 发了手机会 `startActivity(HOME)` 跳桌面。
            _log.Info("ODMF", $"本轮收尾**不发** screen_cast_disconnect（{reason}）："
                              + "断开连接/退出不把手机踢回桌面，改由 ② bye + ④ 拆 7236 + 断链完成");
        }

        // ── ② bye：ODMF 会话级「我走了」（7236 信令）──
        Breadcrumbs.Mark("odmf.stop.1", notifyPhone ? "disconnect" : "skip");
        foreach (var s in alive)
        {
            var stream = s.Stream;
            if (stream is null)
            {
                continue;
            }

            try
            {
                await SendByeAsync(stream, s, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Exception("ODMF", ex, $"给 {s.Peer} 发 bye 失败（不影响收尾继续）");
            }
        }

        // ── ③ 每条连接各自持有自己的媒体面（UDP socket + DTLS），逐个释放 ──
        Breadcrumbs.Mark("odmf.stop.2", $"bye×{alive.Count}");
        foreach (var s in alive)
        {
            DisposeMedia(s);
        }

        // ── ④ 状态复位 + 「这台手机断开了」事件 ──
        // 只有收尾仍是当前轮次时才清状态/通知 UI；如果等待期间新轮次已经 PairSuccess，
        // 旧收尾绝不能把新一轮的 _castStartUtc、已连接状态一起抹掉。
        if (IsFinishStillCurrent(roundId))
        {
            lock (_castLock)
            {
                _castAnswerReceived = false;
                _castStartUtc = DateTime.MinValue;
            }

            // UI 设备列表要把它从「已连接」降级成「连接过（上次连接 x 前）」。
            // 必须在任何早退之前发 —— 没有订阅 CastSessionFailed 也不能漏掉这一步。
            NotifyCastEnded(alive.Count > 0 ? alive[0].Peer : string.Empty);
            Breadcrumbs.Mark("odmf.stop.3", $"media×{alive.Count}");
        }
        else
        {
            _log.Info("ODMF", $"旧轮次 #{roundId} 收尾已过期：跳过状态复位和 CastEnded 通知");
        }

        // [*] 最后一步：把自己这边的 7236 连接也拆掉。
        //   留着它们会让 HasLivePairedSession 一直为真，于是下一次用户在手机上点「投屏」时
        //   OnetChannel 会**拒绝再推 rsp_odmf_key**（就是怕「推一次 = 手机把整场重开一遍」
        //   那个坑），手机拿不到新地址 => 第二轮投屏又点不动。
        //   等 1.5s 是为了让 disconnect 先稳稳落地再断 TCP，别让 pong/goaway 抢在它前面。
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1500),
                _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        // [!!!] 2026-11-20 22:0x 抓包实证：官方关窗时是 **RST**，不是 FIN。
        //
        //   官方抓包（就是「自己 X 掉投屏窗口」那一份）：
        //     +620.3s  PC 发 screen_cast_disconnect
        //              {"key":"cast_ability_sync","value":"{\"client_id\":-1,
        //               \"msg_body\":\"{\"deviceType\":\"Win\",\"screenNumber\":0}\",
        //               \"msg_cmd\":\"screen_cast_disconnect\",\"msg_type\":0,\"msg_value\":0}"}
        //     +639.0s  7236->43302  **RST**（复位）
        //     +639.8s  7236->43292  **RST**（复位）
        //   两条媒体连接都是 PC 侧直接 RST 掉的，没有 FIN 挥手。
        //
        //   为什么 RST 重要：手机侧 `CastSceneImpl.onAllCastStopped()`（真正结束、stopMirror、
        //   setPcCastState(0)、DeviceCardPhoneMirrorStatus=0）是被**媒体面被复位**逼出来的；
        //   优雅 FIN/bye 在它看来只是「对端暂时走了」，场景继续挂着每 10s 要 key，
        //   下一次连接就把「上一场」自动重开 —— 这就是「连上就投屏」的完整链条。
        //
        //   ⇒ 关 socket 前把 LingerState 设成 (true, 0)：Close 时直接发 RST。
        foreach (var s in alive)
        {
            try
            {
                if (s.Stream?.Socket is { } sock)
                {
                    sock.LingerState = new System.Net.Sockets.LingerOption(true, 0);
                }
            }
            catch
            {
                // 内核不支持 linger 不影响后续 Dispose
            }

            try
            {
                s.Stream?.Dispose();
            }
            catch
            {
                // 拆连接池时的一次性异常没有信息量
            }
        }

        _log.Info("ODMF", "[DONE] 收尾完成：7236 连接已释放，下一轮投屏可以重新发起");
        Breadcrumbs.Mark("odmf.stop.done", $"streams×{alive.Count}");
    }

    /// <summary>
    /// 上层（UI）主动结束投屏：用户点了关闭按钮、或者长时间没帧判定会话已收摊。
    /// 走的收尾动作与失败时完全一样（<see cref="FinishCastAsync"/>）——
    /// 官方在 <c>CastWindow::onCloseClicked</c> 里也是同一条 <c>notifyCastDisconnect</c>。
    /// </summary>
    public Task RequestStopCastAsync(string reason, bool notifyPhone = true)
    {
        int roundId;
        lock (_castLock)
        {
            roundId = _castRoundId;
            _castFinished = true;      // 幂等：后面看门狗不会再来一遍
            _castAnswerReceived = false;
            _castStartUtc = DateTime.MinValue;
        }

        return FinishCastAsync(reason, notifyPhone, roundId, cancelableByNewConnection: false);
    }

    /// <summary>
    /// PC -> 手机的 <c>bye</c>：**由我们主动**宣告这条 ODMF 会话结束。
    ///
    /// 官方 <c>odmf.dll</c> 的 <c>OdmfSignalingClient::SendBye</c>（0x1804440E0，IDA 反编译实证）
    /// 就是往 <c>{"cmd":"send"}</c> 信封上挂 <c>"type":"bye"</c>，和 pc_codec / offer 同一套封装。
    /// 和不发的差别：它让手机**有序**地拆掉 cast session，而不是等 TCP 超时才发现人走了。
    /// </summary>
    private Task SendByeAsync(NetworkStream stream, Session session, CancellationToken ct)
    {
        _log.Info("ODMF", $"[BYE] PC -> 手机 bye（{session.Peer}）—— 主动宣告会话结束");
        return SendSignalAsync(stream, session, BuildSignalJson("bye", string.Empty), ct);
    }

    /// <summary>
    /// 发 <c>{"cmd":"send","type":"pc_codec","codec":"..."}</c>（与官方
    /// <c>OdmfSignalingClient::SendPCCodec</c>（0x180441DC0）逐字段一致）。
    ///
    /// **H.264 不发**：<c>NearTransportBus::ConnectSignalingServer</c>（0x1802FD7D0）里
    /// <c>SendPCCodec</c> 只挂在 codec==2(H265) 与 codec&lt;=1(VP8/VP9) 两个分支上，
    /// H264_HIGH(3) 和默认分支 H264_BASELINE 都走不到；
    /// 官方抓包里 PC->手机也确实只有 SET_PARAMETER / offer / candidate 三类业务帧。
    /// 之前默认发的 <c>"h264"</c> 既非合法枚举值，又是一帧手机没预期的消息。
    /// </summary>
    private Task SendPcCodecAsync(NetworkStream stream, Session session, CancellationToken ct)
    {
        if (_pcCodec.Length == 0)
        {
            _log.Info("ODMF", ">> 跳过 pc_codec（H.264：官方对 H264_HIGH / H264_BASELINE 都不发这一帧）");
            return Task.CompletedTask;
        }

        return SendSignalAsync(
            stream,
            session,
            BuildSignalJson("pc_codec", "\"codec\" : \"" + _pcCodec + "\""),
            ct);
    }

    /// <summary>
    /// 处理手机发来的业务消息（<c>{"COMMAND":...}</c>）。
    ///
    /// 正常都从 **DataChannel** 来（见 <see cref="HandleDataChannelMessage"/>）；
    /// 7236 明文/密文分支也留了入口，防御性处理。
    ///
    /// 官方 PC 的 <c>SinkManager::ParseReceivedData</c> 认 4 个 COMMAND：
    /// <c>interaction</c> / <c>ROTATION</c> / <c>REMOTE_DISCONNECT</c> / <c>RECONFIG_ACK</c>。
    /// 其中两个与我们有直接关系：
    /// <list type="bullet">
    ///   <item><c>interaction</c>：手机在问「你要什么规格」，**必须回 SET_PARAMETER**
    ///     （官方代码：<c>if (COMMAND=="interaction") SendExpectedMediaParams(client_id, 0)</c>）。
    ///     不回它就一直停在「手机不推流」的状态。</item>
    ///   <item><c>REMOTE_DISCONNECT</c>：手机宣告放弃并把连接掐掉，<c>error</c> 字段是原因。
    ///     单独识别是为了让根因直接出现在日志里 —— 2026-10-31 11:53 那轮就是这个
    ///     <c>"error":"Source Release"</c>，当时被当成普通未知帧扫过去了，白烧了一轮。</item>
    /// </list>
    /// </summary>
    private async Task HandleCustomBroadcastAsync(
        NetworkStream? stream,
        Session session,
        string text,
        CancellationToken ct)
    {
        var payload = ExtractCustomBroadcastPayload(text);
        if (payload.Length == 0)
        {
            // 裸对象（`{"COMMAND":"interaction",...}`）没有 data 层，本身就是负载。
            payload = text;
        }

        var command = UnescapeJsonString(ExtractRawJsonValue(payload, "COMMAND"));

        switch (command)
        {
            case "interaction":
                // [*] 手机在 MEDIA_CONNECTED 之后主动发来的（b2/y.java:248-253 -> i2/h.n()），
                //   代表它的采集侧已经就绪，只等我们告诉它采多大。
                Interlocked.Increment(ref _interactionsSeen);

                // 7236 上那条 interaction 自带 width/height/fps（官方 104B 帧就是这么来的），
                // 顺手记到 session 上，回 SET 时原样回声。DC 上那条只有 COMMAND，就保持 0 走配置值。
                var iw = ParseIntField(payload, "width");
                var ih = ParseIntField(payload, "height");
                var iffps = ParseIntField(payload, "fps");
                if (iw > 0 && ih > 0)
                {
                    session.InteractionWidth = iw;
                    session.InteractionHeight = ih;
                }

                if (iffps > 0)
                {
                    session.InteractionFps = iffps;
                }

                var waited = session.PairedUtc == DateTime.MinValue
                    ? "?"
                    : $"{(DateTime.UtcNow - session.PairedUtc).TotalSeconds:0.0}s";
                _log.Info("ODMF", $"[OK] 手机 COMMAND=interaction（{session.Peer}，配对后 {waited}）"
                                  + $"—— 自报规格 {(iw > 0 ? $"{iw}x{ih}@{iffps}" : "(未带，沿用配置)")}，回 SET_PARAMETER");

                // [!!] 回包**两条通道都发**。两边的证据各自成立、互不排斥：
                //   - 7236：官方抓包里 interaction(+424.5ms) -> SET(+1035.7ms，155B)
                //     -> offer(+1039.8ms) 全在这条连接上，是唯一被逐帧证实过的外形；
                //   - DataChannel：手机 `odmfq/odmfb.java:783` 在 `onDataChannel` 里对
                //     **对端创建的通道** registerObserver，它读的正是我们本地那条（stream 0）；
                //     `isInternalDataMessage` 只拦 BYE，所以 SET 会走 onRemoteData -> `i2/o.k`
                //     -> `i2/h.c()`（"Receive sink consult params"）。
                //   SET_PARAMETER 是幂等的（只把期望规格写进 sink 状态），手机
                //   `CastDisplayManager.t()` 还有 f9110q 重入保护，重复下发没有副作用；
                //   而只发一条赌错的代价是一整轮真机 —— 所以两条都发。
                //   详见 docs/分析-手机侧投屏链路-2026-10-31.md §5.2。
                var setJson = BuildSetParameterJson(session);
                var ew = session.InteractionWidth > 0 ? session.InteractionWidth : _castWidth;
                var eh = session.InteractionHeight > 0 ? session.InteractionHeight : _castHeight;
                var ef = session.InteractionFps > 0 ? session.InteractionFps : _castFps;

                var sentOn = new StringBuilder();
                if (stream is not null)
                {
                    await SendEncryptedAsync(stream, session, setJson, ct).ConfigureAwait(false);
                    sentOn.Append("7236");
                }

                // [*] 能收到 interaction 就说明 DC 一定是 open 的（手机只在 MEDIA_CONNECTED 之后发），
                //   所以这条几乎总会在。发不出去也不影响 7236 那一条。
                if (session.Media?.SendDataChannel(setJson) == true)
                {
                    sentOn.Append(sentOn.Length > 0 ? " + DataChannel" : "DataChannel");
                }

                if (sentOn.Length == 0)
                {
                    _log.Warn("ODMF", "SET_PARAMETER 一条都发不出去：7236 流已断且 DataChannel 不可用");
                }
                else
                {
                    _log.Info("ODMF", $"> 已回 SET_PARAMETER（{sentOn}，{setJson.Length}B，{ew}x{eh}@{ef}）");
                }

                break;

            case "SET_PARAMETER":
                // 手机回的「协商结果」（i2/h.java 的 c() 反方向）。目前只记日志。
                _log.Info("ODMF", $"[IN] 手机 SET_PARAMETER（协商结果）：{LogSensitive.Text(payload)}");
                break;

            case "REMOTE_DISCONNECT":
                var reason = UnescapeJsonString(ExtractRawJsonValue(payload, "error"));
                NotePhoneExitAck("REMOTE_DISCONNECT");
                Volatile.Write(ref _lastRemoteDisconnectReason, reason);
                _log.Warn("ODMF", $"[NO] 手机主动断开（REMOTE_DISCONNECT）：{(reason.Length > 0 ? reason : "(无 error 字段)")}"
                                  + $"（{session.Peer}）—— 这是手机端给出的根因，比我们猜准。");
                break;

            case "ROTATION":
                var rotation = ExtractRawJsonValue(payload, "rotation");
                _log.Info("ODMF", $"[IN] 手机 COMMAND=ROTATION（rotation={rotation}）—— 当前不做旋转适配，忽略");
                break;

            case "RECONFIG":
                _log.Info("ODMF", $"[IN] 手机 COMMAND=RECONFIG：{LogSensitive.Text(payload)}");
                break;

            case "RECONFIG_ACK":
                _log.Info("ODMF", "[IN] 手机 COMMAND=RECONFIG_ACK");
                break;

            default:
                _log.Info("ODMF", $"[IN] 手机 COMMAND={(command.Length > 0 ? command : "(空)")}"
                                  + $"：{(payload.Length > 200 ? payload[..200] + "…" : payload)}");
                break;
        }
    }

    /// <summary>
    /// [!!] 发 <c>{"COMMAND":"SET_PARAMETER", ...}</c> —— **这是手机肯不肯推流的前置条件**。
    ///
    /// 依据（本机 IDA 对着官方 <c>odmf.dll</c> 反编译 + 官方抓包帧长双重印证）：
    /// <list type="bullet">
    ///   <item><c>SinkManager::SendExpectedMediaParams</c>（0x1800087D0）构造的就是一个**裸对象**：
    ///     <c>{"COMMAND":"SET_PARAMETER","width":W,"height":H,"fps":F,
    ///         "rotatesWithContent":bool,"foldRotatesWithContent":bool}</c>，
    ///     然后直接交给引擎的发送路径（<c>a3=0</c> 走 vtable+40，<c>a3=1</c> 走
    ///     <c>OdmfEngine::SendViaSignaling</c>）。**两条路都不加 <c>customBroadcast</c> 外壳。**</item>
    ///   <item>帧长是硬证据：121B = 上面的布尔版（帧 163B）。官方的另一条 113B（帧 155B）
    ///     是「同字段、布尔写成 <c>0</c>」的旧写法，<c>false</c>→<c>0</c> 两处正好差 8B；
    ///     但手机 <c>i2/h.c()</c> 用 <c>getBoolean()</c> 读它，传 <c>0</c> 直接抛
    ///     <c>JSONException</c> 并被整条吞掉 ⇒ **那条等于没发，我们不必模仿**。</item>
    ///   <item><c>sub_180445EA0</c> 那个「<c>data</c> 直嵌 / <c>data.msg</c> 放字符串」的外壳是**入方向**的
    ///     分发器（<c>OdmfRemoteSocket::HandleCmd</c> 按顶层 <c>cmd</c> 分完再套壳给内部订阅者），
    ///     不是发 SET_PARAMETER 用的。之前把它当成出方向封装是错的。</item>
    ///   <item>时序：<c>SinkManager::StartClient</c> 成功后立刻发（两条背靠背，内容一致），
    ///     位置在 offer 之前；收到手机的 <c>interaction</c> 时再发一次
    ///     （官方抓包里 interaction 之后重发的正是这个形状）。</item>
    /// </list>
    ///
    /// 缺失/格式不对的症状：手机回 <c>{"COMMAND":"REMOTE_DISCONNECT","error":"Source Release"}</c>
    /// 并掐断连接（采集源起不来 -> 释放）。
    /// </summary>
    private Task SendSetParameterAsync(
        NetworkStream stream,
        Session session,
        CancellationToken ct)
    {
        var json = BuildSetParameterJson(session);
        session.SetParametersSent++;

        var ew = session.InteractionWidth > 0 ? session.InteractionWidth : _castWidth;
        var eh = session.InteractionHeight > 0 ? session.InteractionHeight : _castHeight;
        var ef = session.InteractionFps > 0 ? session.InteractionFps : _castFps;
        _log.Info("ODMF", $"> 发 SET_PARAMETER（{json.Length}B，期望手机按 {ew}x{eh}@{ef} 采集）");

        // [*] 固定走 transport 密文，**不受明文探针影响**：这一帧没有顶层 `cmd`，
        // 明文通道在手机侧是 `OdmfRemoteSocket::HandleCmd`（0x180430FE0）按 cmd 分发的，
        // 裸对象压根进不了 SinkManager。官方抓包里它同样是 ENC（163/155）。
        return SendEncryptedAsync(stream, session, json, ct);
    }

    /// <summary>SET_PARAMETER 的裸对象本体（DataChannel 与 7236 两条路共用同一份字节）。</summary>
    private string BuildSetParameterJson(Session? session = null)
    {
        var w = session is not null && session.InteractionWidth > 0 ? session.InteractionWidth : _castWidth;
        var h = session is not null && session.InteractionHeight > 0 ? session.InteractionHeight : _castHeight;
        var f = session is not null && session.InteractionFps > 0 ? session.InteractionFps : _castFps;

        // [!!] 两个开关**必须是 JSON 布尔**。手机 `i2/h.c()`：
        //   bVar.i(jSONObject.getBoolean("foldRotatesWithContent"));
        //   bVar.m(jSONObject.getBoolean("rotatesWithContent"));
        // org.json 的 getBoolean 只认 true/false（和字符串 "true"/"false"），
        // 传数字 0 会抛 JSONException，被 `catch (JSONException)` 整条吞掉 ——
        // 也就是说「整数版 SET」在手机侧等于没发过，采集永远不会启动。
        return "{\"COMMAND\":\"SET_PARAMETER\""
               + $",\"width\":{w}"
               + $",\"height\":{h}"
               + $",\"fps\":{f}"
               + ",\"rotatesWithContent\":false"
               + ",\"foldRotatesWithContent\":false"
               + "}";
    }

    /// <summary>手机回的 SDP（正常是 answer）。</summary>
    private Task HandleRemoteSdpAsync(
        string text,
        int bytes,
        string kind,
        Session session,
        CancellationToken ct)
    {
        var sdp = UnescapeJsonString(ExtractRawJsonValue(text, "sdp"));

        var kindText = kind == "answer" ? "[OK] 已收到手机 answer" : "[DOC] 手机 SDP";
        LogFullSdp($"{kindText}（type={kind}，JSON {bytes}B）", sdp);

        if (sdp.Length == 0)
        {
            _log.Warn("ODMF", "SDP 消息里没有 sdp 字段（或字段为空），忽略");
            return Task.CompletedTask;
        }

        // [!!!] 音频方向必须单独打一行：它就是「PC 有没有声音」的唯一判据（2026-11-06 15:3x）。
        //   我们 offer 的音频段是 a=recvonly，手机能回的只有 sendonly（它愿意发）或
        //   inactive（它不发）。15:31:23 那次就是 inactive ⇒ 手机根本没打算发，
        //   再查解码/播放器都是白费。手机只有收到 pc_vdc_audio_event / pc_audio_output
        //   才会把 audioOutputPath 切成 0（PC）并开始发流，见 OnetChannel.SendAudioOutputToPcAsync。
        var audioDir = DescribeMediaDirection(sdp, "m=audio");
        var videoDir = DescribeMediaDirection(sdp, "m=video");
        if (audioDir.Length > 0)
        {
            var verdict = audioDir switch
            {
                "sendonly" or "sendrecv" => "手机愿意发音频，PC 侧应该有 Opus 包进来",
                "inactive" => "手机**不发**音频 ⇒ 不是解码问题：要么 pc_vdc_audio_event/pc_audio_output 没送到，"
                              + "要么送到了但 SDK 没理（看手机 logcat 有没有 switchAudio 与 notify ui pc_audio_output）",
                _ => "手机只收不发（recvonly），同样不会有声音",
            };

            // [!] 必须带连接地址：手机一次投屏开两条 7236，两个 answer 的 SDP dump 还会交错打印，
            //   不带 Peer 的话「哪条连接 audio=sendonly」根本分不出来（2026-11-21 就是这么卡住的）。
            _log.Info("ODMF", $"[AUDIO] {session.Peer} 的 m=audio 方向 = {audioDir}，m=video 方向 = {videoDir} —— {verdict}");
        }
        else if (CastAudioEnabled)
        {
            _log.Warn("ODMF", "[AUDIO] 手机 SDP 里**没有 m=audio** —— 我们 offer 带了音频但它整段拒绝了"
                              + "（m-line 被删掉），PC 不会有声音");
        }

        if (kind == "answer")
        {
            // [*] 拿到 answer 才说明**协商真的走通了**；同时让看门狗停止失败判定。
            session.AnswerReceived = true;
            session.AnswerReceivedUtc = DateTime.UtcNow;
            _castAnswerReceived = true;
            _log.Info("ODMF", $"[OK] {session.Peer} 上收到手机 answer —— 这条连接的媒体面打通了");
        }

        session.Media?.SetRemoteAnswer(sdp);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 手机回的 ICE 候选。**官方字段名是 <c>id</c> / <c>label</c>**（不是 sdpMid / sdpMLineIndex），
    /// 因为 <c>SendCandidate</c> 就是这么拼的（<c>odmf.dll</c> 0x180444B70）；
    /// 手机大概率会照同一套回，但为了稳妥两种写法都收。
    /// </summary>
    private Task HandleRemoteCandidateAsync(string text, Session session, CancellationToken ct)
    {
        var candidate = ExtractStringField(text, "candidate");
        if (candidate.Length == 0)
        {
            candidate = ExtractStringField(text, "sdpCandidate");
        }

        var mid = ExtractStringField(text, "sdpMid");
        if (mid.Length == 0)
        {
            mid = ExtractStringField(text, "id");
        }

        var midIndexText = ExtractStringField(text, "sdpMLineIndex");
        if (midIndexText.Length == 0)
        {
            midIndexText = ExtractStringField(text, "label");
        }
        if (midIndexText.Length == 0)
        {
            // 官方是把 m-line 序号当作**数字**写的（`"label" : 0`），不带引号，
            // ExtractStringField 取不到（它只认引号），所以这里另配一把数字版的。
            midIndexText = ExtractNumberField(text, "sdpMLineIndex");
        }
        if (midIndexText.Length == 0)
        {
            midIndexText = ExtractNumberField(text, "label");
        }

        _ = int.TryParse(midIndexText, out var index);

        _log.Info("ODMF", $"[CAND] 手机 ICE candidate（mid={mid}, index={index}）：{candidate}");

        if (candidate.Length == 0)
        {
            _log.Warn("ODMF", $"候选消息里没有 candidate 字段，忽略。原始帧：{LogSensitive.Text(text)}");
            return Task.CompletedTask;
        }

        // [!!] 交给 SIPSorcery 之前必须自己验形状。它内部按空格切 ICE 候选
        //   （`foundation component transport priority ip port typ type …`），
        //   段数不够就抛 IndexOutOfRangeException —— 那个异常会一路冒到 7236 连接循环，
        //   把整条连接连同 Peer / DataChannel 拆掉（2026-10-31 22:23 真机就是这么死的）。
        if (!candidate.Contains(" typ ", StringComparison.Ordinal))
        {
            _log.Warn("ODMF", $"候选串形状不对（缺 ` typ `），丢弃免得解析器下标越界：{candidate}"
                              + $"（原始帧：{text}）");
            return Task.CompletedTask;
        }

        session.Media?.AddRemoteCandidate(candidate, mid, index);
        return Task.CompletedTask;
    }

    /// <summary>把本地 ICE 候选发给手机，格式与官方 <c>SendCandidate</c> 一致。</summary>
    private Task SendIceCandidateAsync(
        NetworkStream stream,
        Session session,
        string candidate,
        string mid,
        ushort mLineIndex,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return Task.CompletedTask;
        }

        // [*] mid 绝不能是空串：真机上出现过 `"id" : ""`，手机拿到一条没有归属的候选，
        //   最坏情况就是把整条 transportbus 拆掉（官方 odmf.dll 里就有
        //   `OnIceCandidate rejected - destroying, bus_id:` 这条日志，说明它真会这么干）。
        //   CastPeer 那边已经保证非空，这里再兜一层，防止将来改动时又把空串发出去。
        if (string.IsNullOrEmpty(mid))
        {
            mid = mLineIndex.ToString();
        }

        var members = "\"id\" : " + JsonEscape(mid)
                      + ", \"label\" : " + mLineIndex
                      + ", \"candidate\" : " + JsonEscape(candidate);

        return SendSignalAsync(stream, session, BuildSignalJson("candidate", members), ct);
    }

    /// <summary>
    /// 拼一条走 transport 的**业务信封**：<c>{"cmd":"send","msg":"&lt;内层 JSON 字符串&gt;"}</c>。
    ///
    /// [*] 内层必须是**字符串**（需要转义），不是对象。手机侧的信令工具就是这么封的：
/// 它把 <c>cmd</c> 填成 <c>"send"</c>、<c>msg</c> 填成**原样的内层 JSON 文本**，
/// 再整体序列化发出去。
    /// 接收端的 <c>cmd=="send"</c> 分支第一步就是取 <c>msg</c> 这个字符串，再按内层
    /// <c>type</c> 分发（offer / answer / candidate / remove_candidate）。
    ///
    /// 之前的扁平写法 <c>{"cmd":"send","type":"offer",...}</c> 会让手机抛
    /// <c>JSONException: No value for msg</c> 并把整帧丢掉（2026-10-31 21:01 真机 logcat 实证）。
    /// </summary>
    private static string BuildSignalJson(string type, string extraMembers)
    {
        var inner = extraMembers.Length > 0
            ? "{\"type\":\"" + type + "\"," + extraMembers + "}"
            : "{\"type\":\"" + type + "\"}";

        return "{\"cmd\":\"send\",\"msg\":" + JsonEscape(inner) + "}";
    }

    /// <summary>把字符串转成带引号的 JSON 值，并转义控制符（SDP 里有 \r\n）。</summary>
    private static string JsonEscape(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20)
                    {
                        sb.Append("\\u").Append(((int)ch).ToString("x4"));
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// 还原 JSON 字符串里的转义（<c>\r</c>/<c>\n</c>/<c>\"</c>/<c>\\</c>/<c>\uXXXX</c>）。
    /// 上面那位为什么重要：SDP 是多行文本，JSON 里 \r\n 是转义形式，不还原就全糊成一行。
    /// </summary>
    private static string UnescapeJsonString(string value)
    {
        if (value.IndexOf('\\') < 0)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\' || i + 1 >= value.Length)
            {
                sb.Append(value[i]);
                continue;
            }

            i++;
            switch (value[i])
            {
                case 'r': sb.Append('\r'); break;
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'u':
                    if (i + 4 < value.Length && int.TryParse(value.AsSpan(i + 1, 4),
                                                             System.Globalization.NumberStyles.HexNumber,
                                                             null, out var code))
                    {
                        sb.Append((char)code);
                        i += 4;
                    }
                    break;
                default: sb.Append(value[i]); break;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// 剥出 <c>customBroadcast</c> 里的业务负载，返回**可再解析的 JSON 文本**。
    ///
    /// 为什么要单独一个函数：官方 <c>sub_180445EA0</c> 发出去的时候有两种形状 ——
    /// <list type="bullet">
    ///   <item><c>{"cmd":"customBroadcast","data":{"COMMAND":"..."}}</c>：payload 本身就是对象，直嵌；</item>
    ///   <item><c>{"cmd":"customBroadcast","data":{"msg":"{\"COMMAND\":\"...\"}"}}</c>：
    ///     payload 被字符串化过，塞在 <c>data.msg</c> 里（手机发给我们的实测就是这种）。</item>
    /// </list>
    /// 第二种里 <c>COMMAND</c> 外面裹着 <c>\"</c>，直接用
    /// <see cref="ExtractRawJsonValue"/> 字面搜 <c>"COMMAND"</c> 会匹配不到 —— 必须先解这一层。
    /// </summary>
    private static string ExtractCustomBroadcastPayload(string json)
    {
        // 定位 data 的值起点（与 ExtractRawJsonValue 同一套「先找 key 再找冒号」的做法，
        // 但这里不假定值是字符串 —— object 的分支要另行处理）。
        var marker = "\"data\"";
        var index = json.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return string.Empty;
        }

        var colon = json.IndexOf(':', index + marker.Length);
        if (colon < 0)
        {
            return string.Empty;
        }

        var i = colon + 1;
        while (i < json.Length && char.IsWhiteSpace(json[i]))
        {
            i++;
        }

        if (i >= json.Length)
        {
            return string.Empty;
        }

        if (json[i] == '"')
        {
            // data 是字符串：取出 raw 片段并反转义，得到内层那份 JSON。
            var end = i + 1;
            while (end < json.Length)
            {
                if (json[end] == '\\' && end + 1 < json.Length)
                {
                    end += 2;
                    continue;
                }

                if (json[end] == '"')
                {
                    break;
                }

                end++;
            }

            return UnescapeJsonString(json.Substring(i + 1, Math.Min(end, json.Length) - i - 1));
        }

        if (json[i] == '{')
        {
            // data 是对象：按引号感知做花括号配对，把整个子对象原样取出来。
            var depth = 0;
            var inString = false;
            for (var j = i; j < json.Length; j++)
            {
                var c = json[j];
                if (inString)
                {
                    if (c == '\\')
                    {
                        j++;
                    }
                    else if (c == '"')
                    {
                        inString = false;
                    }

                    continue;
                }

                if (c == '"')
                {
                    inString = true;
                }
                else if (c == '{')
                {
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        // [*] 还有第三层：data 是对象、但里面只有一个 msg 字符串
                        //   （手机实发：`data:{"msg":"{\"COMMAND\":\"REMOTE_DISCONNECT\",...}"}`）。
                        //   只按对象取会拿到 `{"msg":"..."}`，ExtractRawJsonValue(payload,"COMMAND")
                        //   自然什么都搜不到 => 日志打出来是「COMMAND=(空)」，真因被埋掉一层。
                        var obj = json.Substring(i, j - i + 1);
                        var msg = ExtractRawJsonValue(obj, "msg");
                        return msg.Length > 0 ? UnescapeJsonString(msg) : obj;
                    }
                }
            }
        }

        return string.Empty;
    }

    /// <summary>`[1B 0x01][13B ASCII 毫秒][12B nonce][密文||16B tag]`，
    /// 外层再套 `[2B 大端长度]`（与握手帧同一层分帧）。
    ///
    /// 参数与解密侧严格对称（见 <see cref="HandleTransportFrameAsync"/>）：
    /// key = <see cref="Session.OdmfKey"/>、nonce = 帧内 12B、AAD = 帧内那 13 个 ASCII 数字。
    ///
    /// [!] nonce 每条消息都要新取：官方抓包里 PC 方向一直是 `1711527614232` / `174094882455`，
    /// 那是**写死的测试值**（ts 换算出来是 2024-03-27），GCM 下重复 nonce 会直接毁掉密钥流，
    /// 我们这边每次都取新的随机 12 位数字。
    /// </summary>
    private async Task SendEncryptedAsync(NetworkStream stream, Session session, string json, CancellationToken ct)
    {
        var key = session.OdmfKey;
        if (key is null || !session.Paired)
        {
            _log.Warn("ODMF", $"跳过加密发送（key={(key is null ? "无" : "有")}，paired={session.Paired}）：{json}");
            return;
        }

        var plain = Encoding.UTF8.GetBytes(json);
        var tsText = NowMs13();
        var tsBytes = Encoding.ASCII.GetBytes(tsText);
        var nonce = Encoding.ASCII.GetBytes(RandomDigits(12));

        var cipherText = new byte[plain.Length];
        var tag = new byte[TagSize];
        using (var gcm = new AesGcm(key, TagSize))
        {
            gcm.Encrypt(nonce, plain, cipherText, tag, tsBytes);
        }

        var body = new byte[1 + 13 + 12 + cipherText.Length + TagSize];
        body[0] = 0x01;
        tsBytes.CopyTo(body, 1);
        nonce.CopyTo(body, 14);
        cipherText.CopyTo(body, 26);
        tag.CopyTo(body, 26 + cipherText.Length);

        // SDP offer 有 6KB+，整包进日志会把老半天的心跳都冲掉；只留个头。
        var preview = json.Length > 220 ? json[..220] + "…(共 " + json.Length + "B)" : json;
        _log.Info("ODMF", $"PC -> 手机（加密）明文 {plain.Length}B / 帧 {body.Length}B："
                          + LogSensitive.Text(preview.Replace("\n", " ")));
        await SendRawAsync(stream, body, ct).ConfigureAwait(false);
    }

    /// <summary>按 `[2B 大端长度][body]` 发裸字节。加密帧走这里 —— 不能被 <see cref="SendAsync"/> 加换行。</summary>
    private static async Task SendRawAsync(NetworkStream stream, byte[] body, CancellationToken ct)
    {
        var frame = new byte[2 + body.Length];
        frame[0] = (byte)((body.Length >> 8) & 0xFF);
        frame[1] = (byte)(body.Length & 0xFF);
        body.CopyTo(frame, 2);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    // ─────────────────────────────────────────────────────────────────────
    // 工具
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>HKDF-SHA256（RFC 5869），只用 BCL 手搓：项目不引 NuGet。</summary>
    private static byte[] Hkdf(byte[] ikm, byte[] salt, byte[] info, int length = 32)
    {
        var prk = HMACSHA256.HashData(salt.Length == 0 ? new byte[32] : salt, ikm);

        var output = new byte[length];
        var t = Array.Empty<byte>();
        var written = 0;
        byte counter = 1;

        while (written < length)
        {
            var input = new byte[t.Length + info.Length + 1];
            t.CopyTo(input, 0);
            info.CopyTo(input, t.Length);
            input[^1] = counter;

            t = HMACSHA256.HashData(prk, input);

            var take = Math.Min(t.Length, length - written);
            Array.Copy(t, 0, output, written, take);
            written += take;
            counter++;
        }

        return output;
    }

    /// <summary>
    /// 13 位毫秒时间戳字符串。官方 `AuthSuccess.timestamp` 是 13 位随机数字（不是真实时间），
    /// 但手机不校验时钟，**13 位是唯一硬要求**，用真实毫秒还能让日志可读。
    /// </summary>
    private static string NowMs13() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();

    /// <summary>n 个 ASCII 数字（官方 iv 的形态：12 个数字字符，`rand()%10` 循环 n 次）。</summary>
    private static string RandomDigits(int n)
    {
        var sb = new StringBuilder(n);
        for (var i = 0; i < n; i++)
        {
            sb.Append((char)('0' + RandomNumberGenerator.GetInt32(10)));
        }

        return sb.ToString();
    }

    private static string Head(byte[] data, int max)
    {
        var n = Math.Min(max, data.Length);
        return Convert.ToHexString(data.AsSpan(0, n)) + (data.Length > max ? "…" : string.Empty);
    }

    /// <summary>
    /// <c>OdmfAuthRequest.msg</c> 的纪元偏移：**1900-01-01 -> 1970-01-01 = 2 208 988 800 秒**。
    ///
    /// 实测确证（官方抓包）：抓包时刻 `1793363833.031`（Unix 秒），
    /// 官方 `msg` = `4002352633031`，而 `1793363833.031 + 2208988800 = 4002352633.031` -> ×1000 逐毫秒吻合。
    /// 反汇编 `RequestAuth`（0x18045A928）也能对上：它把 time_point 拆成 `[高32位秒][低32位 2^-32 秒]`，
    /// `msg = 高32*1000 + round(低32 / (2^32/1000))`。
    ///
    /// **这不是 Unix 毫秒**。之前按 Unix 毫秒发（如 `1793375836785`），手机读出来是 1977 年，
    /// 校验不过就一个字都不回、直接关连接 —— 这正是 2026-10-30 23:57 那一轮全失败的根因。
    /// </summary>
    private const long OdmfEpochOffsetMs = 2_208_988_800_000L;

    private static string BuildAuthRequestJson()
    {
        // 官方原文（缩进 3 空格、冒号两侧带空格、末尾换行 -> 合计 82 字节，与抓包逐字节一致）。
        var msg = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + OdmfEpochOffsetMs;
        return "{\n"
             + "   \"auth_version\" : 1,\n"
             + "   \"cmd\" : \"OdmfAuthRequest\",\n"
             + "   \"msg\" : " + msg + "\n"
             + "}\n";
    }

    /// <summary>
    /// PC -> 手机：<c>[2B 大端长度][JSON]</c>。
    /// **JSON 一律以 <c>\n</c> 结尾**（官方每条报文都带，AuthRequest 82B / AuthSuccess 282B 的长度都算进了这个换行）。
    /// </summary>
    private async Task SendAsync(NetworkStream stream, string json, CancellationToken ct)
    {
        if (!json.EndsWith('\n'))
        {
            json += "\n";
        }

        var payload = Encoding.UTF8.GetBytes(json);
        var frame = new byte[2 + payload.Length];
        frame[0] = (byte)((payload.Length >> 8) & 0xFF);
        frame[1] = (byte)(payload.Length & 0xFF);
        payload.CopyTo(frame, 2);

        var oneLine = json.Replace("\r", string.Empty).Replace("\n", " ");
        // 明文 offer 走这条路时会带整份 SDP（几百到几 KB）—— 它已经由 LogFullSdp 分行打过，
        // 这里只留个概要，别把几千字符糊进一行。
        if (oneLine.Length > 300)
        {
            oneLine = oneLine[..300] + "…(共 " + json.Length + "B)";
        }

        _log.Info("ODMF", $"PC -> 手机（明文）{payload.Length}B：{LogSensitive.Text(oneLine)}");
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 手机 <c>OdmfAuthResponse</c> 里我们需要的那几个字段。
    /// 注意 <c>public_key</c> / <c>encrypt_cipher</c> / <c>iv</c> / <c>timestamp</c> 都在
    /// **再转义一层** 的 <c>auth_info</c> 字符串里，不在外层。
    /// </summary>
    private sealed record AuthResponse(
        string PublicKey,
        string Cipher,
        string Iv,
        string Timestamp,
        string BusId,
        string UserName);

    private static bool TryParseAuthResponse(byte[] body, out AuthResponse auth)
    {
        auth = new AuthResponse(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);

        string text;
        try
        {
            text = Encoding.UTF8.GetString(body);
        }
        catch
        {
            return false;
        }

        if (!text.Contains("OdmfAuthResponse", StringComparison.Ordinal))
        {
            return false;
        }

        // 不引 JSON 库（本项目只依赖 BCL、不引包）：按已知字段名取值即可。
        // [*] 关键：public_key / encrypt_cipher / iv 不在外层，而是被塞进 **再转义一层** 的 auth_info 字符串里：
        //   {"cmd":"OdmfAuthResponse",…,"auth_info":"{\"timestamp\":…,\"public_key\":…}"}
        //   所以必须先取出 auth_info 并反转义，再从里面取（直接在外层搜 "public_key" 是搜不到的）。
        var authInfo = ExtractStringField(text, "auth_info");
        var scope = authInfo.Length > 0 ? authInfo : text;

        // [!!] AAD 就是它（2026-10-31 00:13 真机离线穷举定案）：
        //   手机 auth_info 里的 13 位毫秒字符串，**原样 ASCII 当 AES-256-GCM 的 AAD**。
        //   少了它 / 用错它，tag 一定失败 —— 这就是前几轮「KDF 全试也解不开」的真因。
        auth = new AuthResponse(
            PublicKey: ExtractStringField(scope, "public_key"),
            Cipher: ExtractStringField(scope, "encrypt_cipher"),
            Iv: ExtractStringField(scope, "iv"),
            Timestamp: ExtractStringField(scope, "timestamp"),
            // 这两个只做 PC->手机方向的 AAD 候选（本地传输总线 id / 用户名），解析不到不影响主流程
            BusId: ExtractStringField(text, "local_transportbus_id"),
            UserName: ExtractStringField(text, "local_user_name"));

        return auth.PublicKey.Length > 0;
    }

    /// <summary>
    /// 找 <c>"name"</c> 这个**键**，返回它后面那个冒号的下标；找不到返回 -1。
    ///
    /// [!!] 绝不能用 <c>IndexOf("\"name\"")</c> 直接当键用。2026-10-31 22:23 真机就是这么崩的：
    ///   手机的候选帧是 <c>{"type":"candidate","label":0,"id":"0","candidate":"candidate:…"}</c>，
    ///   字节序列 <c>"candidate"</c> **先出现在值** <c>"type":"candidate"</c> 上，
    ///   于是取到的「候选串」其实是下一个键名 <c>id</c> ⇒ 交给 SIPSorcery 的
    ///   <c>candidate:id</c> 只有两段，解析时下标越界（<c>IndexOutOfRangeException</c>），
    ///   异常一路冒到 7236 连接循环，**整条连接连同 Peer / DataChannel 一起被拆掉**。
    ///
    /// 判别：键的收尾引号后面（跳过空白）紧跟 <c>:</c>；值后面跟的是 <c>,</c> / <c>}</c> / 结束。
    /// 另外跳过被转义的 <c>\"name\"</c>（外层 <c>msg</c> 信封里的字符串），判据是前一个非空白字符为 <c>\</c>。
    /// </summary>
    private static int FindKeyColon(string json, string name)
    {
        var marker = "\"" + name + "\"";
        var from = 0;

        while (from < json.Length)
        {
            var index = json.IndexOf(marker, from, StringComparison.Ordinal);
            if (index < 0)
            {
                return -1;
            }

            from = index + marker.Length;

            // 跳过空白后必须是冒号，否则这只是一处「长得像键」的值
            var i = from;
            while (i < json.Length && json[i] <= ' ')
            {
                i++;
            }

            if (i >= json.Length || json[i] != ':')
            {
                continue;
            }

            // 前面紧跟反斜杠说明这个引号本身是转义出来的（在外层字符串里），不算键
            var p = index - 1;
            while (p >= 0 && json[p] <= ' ')
            {
                p--;
            }

            if (p >= 0 && json[p] == '\\')
            {
                continue;
            }

            return i;
        }

        return -1;
    }

    /// <summary>
    /// 取不带引号的数字字段（<c>"label":0</c> 这种）。官方 candidate 消息里 m-line 序号就是这么写的。
    /// 返回的是原始文本，调用方自己 TryParse。
    /// </summary>
    private static string ExtractNumberField(string json, string name)
    {
        var colon = FindKeyColon(json, name);
        if (colon < 0)
        {
            return string.Empty;
        }

        var i = colon + 1;
        while (i < json.Length && json[i] <= ' ')
        {
            i++;
        }

        if (i < json.Length && json[i] == '-')
        {
            i++;
        }

        var start = i;
        while (i < json.Length && char.IsAsciiDigit(json[i]))
        {
            i++;
        }

        return i > start ? json[start..i] : string.Empty;
    }

    /// <summary>
    /// 取 JSON 里的整数字段（<c>"width":1272</c> 这种裸数字）。取不到或非数字返回 0。
    ///
    /// 只在 <c>interaction</c> 上用：7236 上那条自带手机采集面的宽高帧率，
    /// 我们回 <c>SET_PARAMETER</c> 时原样回声（见 <see cref="Session.InteractionWidth"/> 的说明）。
    /// 手机把数字写成字符串（<c>"width":"1272"</c>）也吃 —— <see cref="ExtractNumberField"/>
    /// 取不到裸数字时退一步走 <see cref="ExtractStringField"/>（防御性，`JSONObject.put(String,int)`
    /// 写出来的必然是裸数字）。
    /// </summary>
    private static int ParseIntField(string json, string name)
    {
        var raw = ExtractNumberField(json, name);
        if (raw.Length == 0)
        {
            raw = ExtractStringField(json, name);
        }

        return int.TryParse(raw, out var value) ? value : 0;
    }

    /// <summary>
    /// 取 JSON 字符串字段的 **原始片段（保留转义）**，随后交给 <see cref="UnescapeJsonString"/> 还原。
    ///
    /// [!] 不能用现成的 <see cref="ExtractStringField"/>：它遍历时遇到 <c>\x</c> 会直接吞掉反斜杠
    ///    （见它的 <c>sb.Append(json[++i] …)</c>），SDP 里的 <c>\r\n</c> 会被吃成 <c>rn</c>，
    ///    整份 answer 就成了一坨没有换行的长行 —— 解析器会告诉你「Invalid SDP line」，
    ///   但看不出真正原因。多文本换行的内容（SDP 就是）必须走这个版本。
    /// </summary>
    private static string ExtractRawJsonValue(string json, string name)
    {
        var colon = FindKeyColon(json, name);
        if (colon < 0)
        {
            return string.Empty;
        }

        var start = json.IndexOf('"', colon + 1);
        if (start < 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = start + 1; i < json.Length; i++)
        {
            var c = json[i];
            if (c == '\\' && i + 1 < json.Length)
            {
                sb.Append(c).Append(json[i + 1]);      // 原样带上 `\x`
                i++;
                continue;
            }

            if (c == '"')
            {
                break;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    /// <summary>从 JSON 文本里取 <c>"name":"value"</c> 的 value（处理 <c>\/</c> 与 <c>\"</c> 转义）。</summary>
    private static string ExtractStringField(string json, string name)
    {
        var colon = FindKeyColon(json, name);
        if (colon < 0)
        {
            return string.Empty;
        }

        var start = json.IndexOf('"', colon + 1);
        if (start < 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = start + 1; i < json.Length; i++)
        {
            var c = json[i];
            if (c == '\\' && i + 1 < json.Length)
            {
                sb.Append(json[++i] == '/' ? '/' : json[i]);   // 只可能遇到 / 或 " 的转义
                continue;
            }

            if (c == '"')
            {
                break;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    /// <summary>
    /// 把手机的 SPKI base64 还原成可参与 ECDH 的公钥。
    /// 不调 <c>ImportSubjectPublicKeyInfo</c>：SPKI 尾部就是 <c>04||X(32)||Y(32)</c>，
    /// 从后往前取 65 字节即可，顺带兼容 <c>MFkw…</c> 之外的长度变体。
    /// </summary>
    private static bool TryImportPhoneKey(string base64, out ECDiffieHellman? key)
    {
        key = null;
        try
        {
            var der = Convert.FromBase64String(base64);
            if (der.Length < 65)
            {
                return false;
            }

            var offset = der.Length - 65;
            if (der[offset] != 0x04)
            {
                return false;
            }

            var x = new byte[32];
            var y = new byte[32];
            Array.Copy(der, offset + 1, x, 0, 32);
            Array.Copy(der, offset + 33, y, 0, 32);

            var parameters = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = x, Y = y },
            };

            key = ECDiffieHellman.Create(parameters);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ToPrintable(byte[] data)
    {
        var sb = new StringBuilder(data.Length);
        foreach (var b in data)
        {
            sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
        }

        return sb.ToString();
    }

    /// <summary>
    /// 把手机 <c>auth_info.iv</c>（base64）解回原文，**只用于日志比对**。
    /// 官方的 iv 是 12 个 ASCII 数字（抓包 `MTc0MDk0ODgyNDU1` -> `174094882455`），
    /// 解出非数字就退化成 hex 打印，解不出 base64 就原样返回 —— 任何情况都不抛。
    /// </summary>
    private static string TryDecodeIvText(string ivBase64)
    {
        try
        {
            var bytes = Convert.FromBase64String(ivBase64);
            var text = Encoding.ASCII.GetString(bytes);
            return text.Length > 0 && text.All(char.IsAsciiDigit) ? text : Convert.ToHexString(bytes);
        }
        catch (FormatException)
        {
            return ivBase64;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts?.Cancel();

        try
        {
            _listener?.Stop();
        }
        catch
        {
            // 忽略
        }

        _listener = null;
        _cts?.Dispose();
        _cts = null;
        List<AuthContext> contexts;
        lock (_authContextLock)
        {
            contexts = _authContexts.ToList();
            _authContexts.Clear();
        }

        foreach (var context in contexts)
        {
            context.Dispose();
        }

        // 媒体面持有 UDP socket 与 DTLS，不释放的话退出会拖到超时才落干净。
        List<Session> sessions;
        lock (_castLock)
        {
            sessions = _pairedSessions.ToList();
        }

        foreach (var s in sessions)
        {
            DisposeMedia(s);
        }
    }
}
