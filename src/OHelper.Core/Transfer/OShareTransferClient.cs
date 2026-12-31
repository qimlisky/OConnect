using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using OHelper.Core.Infrastructure;
using OHelper.Core.Models;

namespace OHelper.Core.Transfer;

/// <summary>手机侧 OShare 传输服务的地址（WebSocket 与 HTTPS <c>/download</c> 共用同一个端口）。</summary>
public sealed class OShareEndpoint
{
    public string Host { get; init; } = string.Empty;

    public int Port { get; init; }

    public string Display => Host + ":" + Port;
}

/// <summary>一个待下载项，字段名对齐官方 <c>TransferFile</c>。</summary>
public sealed class OShareTransferItem
{
    public string FileId { get; init; } = string.Empty;

    /// <summary>
    /// 官方 <c>TransferFile.url</c>。拖拽下载时官方客户端把手机路径放在这里，
    /// <c>fileId</c> 反而只是本地生成的随机值；手机端优先用 url 解析真实文件。
    /// 目录浏览拿不到 fileId 时（例如 .exe 不在 MediaStore 索引里），走这条路径。
    /// </summary>
    public string RemoteUrl { get; init; } = string.Empty;

    public string FilePath { get; init; } = string.Empty;

    /// <summary>发给手机的 <c>name</c> 字段（手机自己报的名字，可能不带扩展名）。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// 落盘用的文件名（带扩展名，取自手机上的 <c>filePath</c>）。留空就用 <see cref="Name"/>。
    /// 2026-11-20 实测：手机 <c>name</c> 是 <c>IMG20261114192533</c>、<c>filePath</c> 是 <c>…heic</c>，
    /// 早先按 name 落盘得到的是没有后缀的文件，双击打不开。
    /// </summary>
    public string LocalName { get; init; } = string.Empty;

    public long Size { get; init; }

    public bool IsFolder { get; init; }

    public string MimeType { get; init; } = string.Empty;
}

/// <summary>
/// 手机主动发起的 <c>action:0:sendRequest</c>（手机→PC 方向）。
/// 反编译 <c>c8.e.V/W</c>：手机起 <c>y8.c</c> 服务端，PC 连上后手机发这个任务体；
/// PC 只需 ack，不再向手机发 <c>downloadRequest</c>。
/// </summary>
public sealed class PhoneSendOffer
{
    public string TaskId { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public long TotalBytes { get; init; }

    public IReadOnlyList<OShareTransferItem> Items { get; init; } = Array.Empty<OShareTransferItem>();

    /// <summary>
    /// 手机是否把真正的 TaskInfo 包成了 big-message（协议 v3+）。
    /// 正常情况下我们协商到 v2 不会出现；留着用于识别并拒绝 0 文件假成功。
    /// </summary>
    public bool IsMessageSend { get; init; }

    public string MessageId { get; init; } = string.Empty;
}

/// <summary>手机推送接收结果：<see cref="Offer"/> 为空表示这次 serverstart 只是公告，没有实际发送任务。</summary>
public sealed class PhoneSendResult
{
    public PhoneSendOffer? Offer { get; init; }

    public IReadOnlyList<string> SavedPaths { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 官方 OShare 传输客户端（手机 → PC 下载）。
///
/// <para>全部逐字来自反编译的 <c>OShareTransferSDK.dll</c>（产物
/// <c>Z:\Oppo-Connect\.tmp\OShareTransferSDK.decompiled.cs</code>）：</para>
/// <list type="number">
/// <item>控制面：连 <c>wss://{phoneIp}:{port}/websocket</c>（TLS 证书是 <c>dotnetty.com.pfx</c>，
/// 官方回调恒 <c>true</c>，所以我们也不校验）。</item>
/// <item>帧格式**不是 JSON**，是纯文本：<c>{taskType}:{id}:{taskName}[?{taskExtraJson}]</c>
/// （<c>WebSocketMessage.getWebSocketMeaasge()</c>）。下载请求 = <c>action:2:downloadRequest?{…}</c>。</item>
/// <item>请求体 = <c>DownloadRequest{files[],senderId,senderName,taskId}</c>，
/// 每个 file 是 <c>TransferFile{fileId,url,filePath,createTime,name,size,mimeType,macFilePath,opFilePath,uptStamp,targetPath,isfolder}</c>。</item>
/// <item>数据面：对每个文件 <c>GET https://{ipv4}:{port}/download?taskId={taskId}&fileId={fileId}</c>
/// （<c>FileTransfer.downloadAllFile</c> 里 port 取的就是**这条 WebSocket 连接的对端端口**）。</item>
/// </list>
///
/// <para>端口来源：官方 抓包（2026-11-20 16:11）里 PC 先发 019C
/// <c>{"api":"websocket.request","body":{"method":"clientstart"}}</c>，0.6s 后 PC 就连上了手机的
/// 随机高位端口（整包 ASCII 里搜不到该端口 → 只能在加密回执/加密 AF 帧里）。
/// 所以这里既解析 <c>clientstart</c> 回执，也监听手机主动下发的
/// <c>websocket.request{method:"serverstart"}</c>（手机自报端口），两条路都留着。</para>
/// </summary>
public sealed class OShareTransferClient
{
    private const string WsPath = "/websocket";

    private readonly LogService _log;
    private readonly FileApiClient _files;
    private OShareEndpoint? _announced;

    /// <summary>握手单飞：多个任务同时入队时只发一次 <c>websocket.request</c>。</summary>
    private readonly SemaphoreSlim _negotiateGate = new(1, 1);

    /// <summary>同一 WS 上的 ack / status 写帧串行化，避免把两帧字节交错。</summary>
    private readonly SemaphoreSlim _wsWriteLock = new(1, 1);

    public OShareTransferClient(LogService log, FileApiClient files)
    {
        _log = log;
        _files = files;
        _files.Inbound += OnInbound;
    }

    /// <summary>手机主动告诉我们端口时触发。</summary>
    public event Action<OShareEndpoint>? EndpointAnnounced;

    /// <summary>
    /// 手机每次启动互联服务可能换一张自签证书。若当前对端就是已认证的 DataBus 会话对端（IP 一致），
    /// 这里返回 true 时自动更新该地址的证书指纹，不再每次启动都弹确认框；其他来源仍走弹窗确认。
    /// </summary>
    public Func<string, bool>? CanAutoTrustCertificateChange { get; set; }

    /// <summary>最近一次得知的端口（手机自报优先）。</summary>
    public OShareEndpoint? LastEndpoint => _announced;

    /// <summary>缓存里的端口连不上时调用，让下一次重新握手。</summary>
    public void InvalidateEndpoint()
    {
        if (_announced is not null)
        {
            _log.Info("Transfer", $"缓存的传输端口 {_announced.Display} 连不上，作废重握手");
            _announced = null;
        }
    }

    /// <summary>
    /// 拿端口（下载前调）：**有缓存就直接返回，不再发 019C**；没有才握手，且并发调用只发一次。
    /// 这是「下载初始化太慢」的第一刀：以前每次点下载都先花一次握手往返。
    /// </summary>
    public async Task<OShareEndpoint?> EnsureEndpointAsync(string phoneIp, CancellationToken ct = default)
    {
        var peerIp = PeerAddress.Normalize(phoneIp);
        if (!PeerAddress.LooksLikeIp(peerIp))
        {
            _log.Warn("Transfer", $"无法确定手机 IP（{LogSensitive.Text(phoneIp)}），不复用/不建立传输端点");
            return null;
        }

        if (_announced is { } cached)
        {
            if (PeerAddress.Same(cached.Host, peerIp))
            {
                return cached;
            }

            _log.Warn("Transfer",
                $"缓存传输端点 {cached.Display} 不属于当前手机 {LogSensitive.Text(peerIp)}，作废并重新握手");
            _announced = null;
        }

        await _negotiateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_announced is { } cachedAfterLock)
            {
                if (PeerAddress.Same(cachedAfterLock.Host, peerIp))
                {
                    return cachedAfterLock;
                }

                _announced = null;
            }

            return await NegotiateEndpointAsync(peerIp, ct).ConfigureAwait(false);
        }
        finally
        {
            _negotiateGate.Release();
        }
    }

    // ── 端口协商 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 走官方握手拿手机的传输端口：发 019C <c>websocket.request{method:"clientstart"}</c>，
    /// 从回执里抠 <c>port</c>；抠不到就看手机有没有主动报过（<see cref="_announced"/>）。
    /// </summary>
    public async Task<OShareEndpoint?> NegotiateEndpointAsync(
        string phoneIp, CancellationToken ct = default)
    {
        var peerIp = PeerAddress.Normalize(phoneIp);
        if (!PeerAddress.LooksLikeIp(peerIp))
        {
            _log.Warn("Transfer", $"无法确定手机 IP（{LogSensitive.Text(phoneIp)}），跳过传输端口握手");
            return null;
        }

        var sid = RandomNumberGenerator.GetInt32(100000000, int.MaxValue).ToString();
        _log.Info("Transfer", $"官方传输握手：websocket.request/clientstart（sessionId={sid}，phone={peerIp}）");

        FileApiResult result;
        try
        {
            result = await _files
                .RequestAsync("websocket.request", "{\"method\":\"clientstart\"}", sessionId: sid,
                    timeoutSeconds: 3, ct: ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Exception("Transfer", ex, "websocket.request 握手异常");
            return MatchesPeer(_announced, peerIp) ? _announced : null;
        }

        _log.Info("Transfer",
            $"websocket.request 回执：success={result.Success} error={result.Error ?? "-"} raw={LogSensitive.Text(Truncate(result.RawJson, 1500))}");

        var ep = TryParseEndpoint(result.RawJson, peerIp);
        if (ep is not null)
        {
            _announced = ep;
            _log.Info("Transfer", $"握手回执里拿到手机传输端口：{ep.Display}");
            return ep;
        }

        if (_announced is not null)
        {
            if (MatchesPeer(_announced, peerIp))
            {
                _log.Info("Transfer", $"握手回执没带端口，改用手机自报的端口：{_announced.Display}");
                return _announced;
            }

            _log.Warn("Transfer",
                $"手机之前自报的端点 {_announced.Display} 不属于当前手机 {LogSensitive.Text(peerIp)}，丢弃");
            _announced = null;
        }

        _log.Warn("Transfer",
            "握手回执里没有端口字段 —— 需要手机主动下发 websocket.request{method:\"serverstart\"}（已监听），或看下面的原文找线索");
        return null;
    }

    private static bool MatchesPeer(OShareEndpoint? endpoint, string peerIp)
        => endpoint is not null && PeerAddress.Same(endpoint.Host, peerIp);

    private void OnInbound(string peer, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var api = GetString(root, "api") ?? string.Empty;

            if (!api.StartsWith("websocket.request", StringComparison.Ordinal))
            {
                // 只在「入站帧里也出现 serverstart/端口」时记一笔，避免日志噪声。
                if (!json.Contains("serverstart", StringComparison.Ordinal)
                    && !json.Contains("clientstart", StringComparison.Ordinal))
                {
                    return;
                }
            }

            _log.Info("Transfer", $"手机下发 websocket.request（{peer}）：{LogSensitive.Text(Truncate(json, 1500))}");

            var body = root.TryGetProperty("body", out var b) ? b : default;
            var method = body.ValueKind == JsonValueKind.Object ? GetString(body, "method") ?? string.Empty : string.Empty;

            if (method.Length > 0 && method != "downloadFile")
            {
                var ep = TryParseEndpoint(json, peer);
                if (ep is not null)
                {
                    _announced = ep;
                    _log.Info("Transfer", $"手机自报传输端口（{method}）：{ep.Display}");
                    EndpointAnnounced?.Invoke(ep);
                }
            }
        }
        catch
        {
            // 非 JSON / 结构不同：忽略
        }
    }

    /// <summary>
    /// 递归找端口：主机一律收敛到 DataBus 对端手机 IP，忽略手机 JSON 里自报的其它 host，
    /// 避免被引导去连接回环/局域网任意地址（SSRF/内网探测）。
    /// </summary>
    private OShareEndpoint? TryParseEndpoint(string json, string fallbackHost)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        var peerIp = PeerAddress.Normalize(fallbackHost);
        if (!PeerAddress.LooksLikeIp(peerIp))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var found = new List<(string? host, int port)>();
            Walk(doc.RootElement, found);
            foreach (var (host, port) in found)
            {
                if (port is > 1 and < 65536)
                {
                    if (!string.IsNullOrWhiteSpace(host) && !PeerAddress.Same(host, peerIp))
                    {
                        _log.Warn("Transfer",
                            $"忽略手机下发的非对端主机 {LogSensitive.Text(host)}，改用 DataBus 对端 IP {LogSensitive.Text(peerIp)}");
                    }

                    return new OShareEndpoint
                    {
                        Host = peerIp,
                        Port = port,
                    };
                }
            }
        }
        catch
        {
            // 不是合法 JSON
        }

        return null;
    }

    private static readonly string[] PortKeys =
    {
        "port", "serverPort", "serverport", "wssPort", "wsPort", "websocketPort",
        "transferPort", "httpPort", "httpsPort", "listenPort",
    };

    private static readonly string[] HostKeys =
    {
        "host", "ip", "serverIp", "serverip", "address", "serverAddress", "serveraddress", "ipv4",
    };

    private static void Walk(JsonElement element, List<(string?, int)> into)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                string? host = null;
                int? port = null;
                var props = element.EnumerateObject().ToList();
                foreach (var prop in props)
                {
                    var name = prop.Name;
                    var lower = name.ToLowerInvariant();

                    if (prop.Value.ValueKind == JsonValueKind.Number && port is null
                        && PortKeys.Any(k => lower == k.ToLowerInvariant()))
                    {
                        if (prop.Value.TryGetInt32(out var n))
                        {
                            port = n;
                        }
                        continue;
                    }

                    if (prop.Value.ValueKind == JsonValueKind.String && host is null
                        && HostKeys.Any(k => lower == k.ToLowerInvariant()))
                    {
                        var s = prop.Value.GetString() ?? string.Empty;
                        if (s.Contains('.') && !s.Contains('/'))
                        {
                            host = s;
                        }
                        continue;
                    }

                    Walk(prop.Value, into);
                }

                if (port is not null)
                {
                    into.Add((host, port.Value));
                }

                break;
            }

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item, into);
                }

                break;
        }
    }

    // ── 下载 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 官方下载链路：WS 发 <c>downloadRequest</c> → 逐个文件 HTTPS <c>/download</c>。
    /// 返回**实际落盘的文件路径**（手机对单文件也返回 ZIP 壳，拆壳后名字可能变）。
    /// </summary>
    public async Task<IReadOnlyList<string>> DownloadAsync(
        OShareEndpoint endpoint,
        string taskId,
        IReadOnlyList<OShareTransferItem> items,
        string saveDirectory,
        Action<long, long>? progress,
        CancellationToken ct)
    {
        saveDirectory = Path.GetFullPath(saveDirectory);
        Directory.CreateDirectory(saveDirectory);

        var requestJson = BuildDownloadRequestJson(items, taskId);
        _log.Info("Transfer", $"下载请求 taskId={taskId} 文件={items.Count} 端口={endpoint.Display} body={LogSensitive.Text(Truncate(requestJson, 1200))}");

        TcpClient tcp;
        SslStream ssl;
        try
        {
            (tcp, ssl) = await ConnectTlsAsync(endpoint.Host, endpoint.Port, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw WrapTlsConnectFailure(endpoint, "官方 wss /websocket", ex);
        }

        var ackCts = new CancellationTokenSource();
        using var peerCts = new CancellationTokenSource();
        var peerError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct, peerCts.Token);
        Task? ackTask = null;
        try
        {
            await WsHandshakeAsync(ssl, endpoint, ct).ConfigureAwait(false);
            _log.Info("Transfer", $"WebSocket 已建立：{WsPath} @ {endpoint.Display}");

            await SendTextAsync(ssl, $"action:2:downloadRequest?{requestJson}", ct).ConfigureAwait(false);
            _log.Info("Transfer", "已发送 action:2:downloadRequest");

            // 控制面一直读到会话关闭，不能收到 ack 就停：手机随后发的
            // cancel/fail status 必须有人接，否则 PC 会继续下载。
            ackTask = ReadControlLoopAsync(ssl, taskId, ackCts.Token, (type, reason) =>
            {
                if (type == 2)
                {
                    peerError.TrySetResult(new InvalidOperationException(
                        $"手机报告下载失败（reason={reason}）"));
                    peerCts.Cancel();
                }
                else if (type == 3)
                {
                    peerError.TrySetResult(new OperationCanceledException(
                        $"手机取消下载（reason={reason}）"));
                    peerCts.Cancel();
                }
            });

            long totalSize = 0;
            foreach (var item in items)
            {
                totalSize += Math.Max(item.Size, 0);
            }

            var written = 0L;
            var saved = new List<string>(items.Count);
            foreach (var item in items)
            {
                downloadCts.Token.ThrowIfCancellationRequested();
                if (item.IsFolder)
                {
                    _log.Warn("Transfer", $"跳过文件夹（暂不支持 folder-stream）：{LogSensitive.Text(item.FilePath)}");
                    continue;
                }

                // 落盘用带扩展名的名字（手机 name 字段可能没后缀，见 OShareTransferItem.LocalName）。
                // 远端文件名不可信：统一走路径保护并自动避免覆盖同名本地文件。
                var target = TransferPathGuard.MakeUniquePath(saveDirectory, FileNameOf(item));
                var url = BuildDownloadUrl(endpoint, taskId, item);
                _log.Info("Transfer", $"HTTPS GET {LogSensitive.Text(url)}");

                var bytes = await HttpDownloadWithRetryAsync(url, target, item,
                    b => progress?.Invoke(written + b, totalSize), downloadCts.Token).ConfigureAwait(false);
                written += bytes;

                // 手机对**单文件也套一层 ZIP**（实测：1000118B 的壳里是 999834B 的 jpg，
                // 尾部还带 {"fileId":"…"} 注释）。不拆壳的话，拿到手就是"打不开/像加密"的文件。
                var finalPath = await UnwrapIfZipAsync(target, downloadCts.Token).ConfigureAwait(false);
                saved.Add(finalPath);

                var finalSize = new FileInfo(finalPath).Exists ? new FileInfo(finalPath).Length : 0;
                _log.Info("Transfer", $"已保存：{LogSensitive.Text(finalPath)}（{finalSize} B，传输体 {bytes} B）");

                if (item.Size > 0 && finalSize > 0 && finalSize < item.Size)
                {
                    _log.Warn("Transfer", $"解包后 {finalSize} B 小于列表里的 {item.Size} B，可能被截断：{LogSensitive.Text(item.Name)}");
                }

                // 反编译：手机 y8.c.f 的 type=101 分支会按 fileId 标记单个文件完成。
                await TrySendPeerStatusAsync(ssl, taskId, 101, string.Empty, item.FileId)
                    .ConfigureAwait(false);
            }

            // 手机可能在这期间发来取消/失败；最后一轮要再检查一次，不能当成功返回。
            downloadCts.Token.ThrowIfCancellationRequested();
            // 反编译：手机 y8.c.f 的 type=1 分支会走发送端成功收尾；
            // 单文件用 101，整体完成再用 1 明确告诉手机，不只靠 HTTP EOF。
            await TrySendPeerStatusAsync(ssl, taskId, 1, string.Empty).ConfigureAwait(false);
            return saved;
        }
        catch (OperationCanceledException)
        {
            // PC 本地点 X：告诉手机停止发送；若是手机先取消/失败，则不要反向再发一遍。
            if (ct.IsCancellationRequested)
            {
                await TrySendPeerStatusAsync(ssl, taskId, 3, "user interrupt").ConfigureAwait(false);
                throw;
            }

            if (peerCts.IsCancellationRequested)
            {
                Exception peer = peerError.Task.IsCompleted
                    ? await peerError.Task.ConfigureAwait(false)
                    : new OperationCanceledException("手机已取消下载");
                throw peer;
            }

            throw;
        }
        catch (Exception ex)
        {
            await TrySendPeerStatusAsync(ssl, taskId, 2, ex.Message).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await CloseSessionAsync(ssl, tcp, ackCts, ackTask).ConfigureAwait(false);
        }
    }

    // ── 手机主动推送（sendRequest）────────────────────────────────────────────

    /// <summary>
    /// 手机 → PC 方向：连上手机自报的 wss 端口，先 ack <c>versionNegotiation</c>，
    /// 再等手机发 <c>action:0:sendRequest?{TaskInfo}</c>，然后逐文件 GET <c>/download</c>。
    ///
    /// <para>[!] 不能复用 <see cref="DownloadAsync"/>：那条是 PC 主动发
    /// <c>downloadRequest</c>（PC 从手机拉文件）。手机主动发文件时，手机自己是 sender，
    /// 由它先发 <c>sendRequest</c>；PC 若再发 <c>downloadRequest</c> 会变成第二个任务。</para>
    /// </summary>
    public async Task<PhoneSendResult> ReceivePhoneSendAsync(
        OShareEndpoint endpoint,
        string saveDirectory,
        TimeSpan offerTimeout,
        Action<PhoneSendOffer>? onOffer,
        Action<long, long>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(saveDirectory);

        TcpClient tcp;
        SslStream ssl;
        try
        {
            (tcp, ssl) = await ConnectTlsAsync(endpoint.Host, endpoint.Port, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw WrapTlsConnectFailure(endpoint, "手机推送 wss /websocket", ex);
        }

        var ackCts = new CancellationTokenSource();
        using var peerCts = new CancellationTokenSource();
        var peerError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct, peerCts.Token);
        var offerTcs = new TaskCompletionSource<PhoneSendOffer>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? ackTask = null;
        var taskId = string.Empty;

        try
        {
            await WsHandshakeAsync(ssl, endpoint, ct).ConfigureAwait(false);
            _log.Info("Transfer", $"手机推送 WebSocket 已建立：{WsPath} @ {endpoint.Display}");

            // 手机连上后先发 versionNegotiation；读到 sendRequest 才是真的有文件要推。
            ackTask = ReadControlLoopAsync(
                ssl,
                null,
                ackCts.Token,
                (type, reason) =>
                {
                    if (type == 2)
                    {
                        peerError.TrySetResult(new InvalidOperationException(
                            $"手机报告发送失败（reason={reason}）"));
                        peerCts.Cancel();
                    }
                    else if (type == 3)
                    {
                        peerError.TrySetResult(new OperationCanceledException(
                            $"手机取消发送（reason={reason}）"));
                        peerCts.Cancel();
                    }
                },
                offer => offerTcs.TrySetResult(offer),
                protocolCap: 4);

            PhoneSendOffer offer;
            try
            {
                offer = await offerTcs.Task.WaitAsync(offerTimeout, downloadCts.Token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _log.Info("Transfer", $"手机推送：{offerTimeout.TotalSeconds:0} 秒内没有 sendRequest，关闭本次连接");
                return new PhoneSendResult();
            }

            taskId = offer.TaskId;

            // 兼容手机仍处在协议 v4 的 big-message 模式：sendRequest 只有 messageId，
            // 真正 TaskInfo 要 GET /bigmessage 才拿得到。协商到 v2 后正常不会再走这里，
            // 但手机 c8.e.x() 可能被上一轮服务端握手留下的 4 粘住，必须兜住。
            if (offer.Items.Count == 0 && offer.IsMessageSend && !string.IsNullOrEmpty(offer.MessageId))
            {
                var real = await FetchBigMessageOfferAsync(endpoint, offer, downloadCts.Token).ConfigureAwait(false);
                if (real is not null)
                {
                    offer = real;
                    taskId = offer.TaskId;
                }
            }

            _log.Info("Transfer",
                $"手机推送任务：taskId={taskId} 名称={LogSensitive.Text(offer.DisplayName)} 文件={offer.Items.Count} 总大小={offer.TotalBytes}");

            // 0 个文件绝不能当成功：旧代码会空转循环后回 type=1，手机显示已发送、
            // PC 却什么都没落盘，还弹「正在接收（0 个文件）」。协议 v3+ 的 big-message
            // 包装也会走到这里（没有 file 数组）。这种情况回 type=2，明确告诉手机没接。
            if (offer.Items.Count == 0)
            {
                var detail = offer.IsMessageSend
                    ? $"手机发来 big-message 包装（messageId={offer.MessageId}），当前只支持直传文件"
                    : "sendRequest 里没有 file 数组";
                _log.Warn("Transfer",
                    $"手机推送没有可接收文件：taskId={taskId}，{detail}；回 type=2，不落盘");
                await TrySendPeerStatusAsync(ssl, taskId, 2, "no file in sendRequest")
                    .ConfigureAwait(false);
                return new PhoneSendResult { Offer = offer };
            }

            onOffer?.Invoke(offer);

            var totalSize = offer.TotalBytes;
            if (totalSize <= 0)
            {
                foreach (var item in offer.Items)
                {
                    totalSize += Math.Max(item.Size, 0);
                }
            }

            var written = 0L;
            var saved = new List<string>(offer.Items.Count);
            foreach (var item in offer.Items)
            {
                downloadCts.Token.ThrowIfCancellationRequested();
                if (item.IsFolder)
                {
                    _log.Warn("Transfer", $"跳过文件夹（手机推送暂不支持 folder-stream）：{LogSensitive.Text(item.FilePath)}");
                    continue;
                }

                var target = TransferPathGuard.MakeUniquePath(saveDirectory, FileNameOf(item));
                var url = BuildDownloadUrl(endpoint, taskId, item);
                _log.Info("Transfer", $"手机推送 HTTPS GET {LogSensitive.Text(url)}");

                var bytes = await HttpDownloadWithRetryAsync(
                        url,
                        target,
                        item,
                        b => progress?.Invoke(written + b, totalSize),
                        downloadCts.Token)
                    .ConfigureAwait(false);
                written += bytes;

                var finalPath = await UnwrapIfZipAsync(target, downloadCts.Token).ConfigureAwait(false);
                saved.Add(finalPath);

                var finalSize = new FileInfo(finalPath).Exists ? new FileInfo(finalPath).Length : 0;
                _log.Info("Transfer", $"手机推送已保存：{LogSensitive.Text(finalPath)}（{finalSize} B，传输体 {bytes} B）");

                await TrySendPeerStatusAsync(ssl, taskId, 101, string.Empty, item.FileId)
                    .ConfigureAwait(false);
            }

            downloadCts.Token.ThrowIfCancellationRequested();
            await TrySendPeerStatusAsync(ssl, taskId, 1, string.Empty).ConfigureAwait(false);
            _log.Info("Transfer", $"手机推送完成：taskId={taskId}，落盘 {saved.Count} 个文件");
            return new PhoneSendResult { Offer = offer, SavedPaths = saved };
        }
        catch (OperationCanceledException)
        {
            if (peerCts.IsCancellationRequested)
            {
                Exception peer = peerError.Task.IsCompleted
                    ? await peerError.Task.ConfigureAwait(false)
                    : new OperationCanceledException("手机已取消发送");
                throw peer;
            }

            // PC 侧取消（退出/关闭接收）：告诉手机停止发送。
            if (!string.IsNullOrEmpty(taskId))
            {
                await TrySendPeerStatusAsync(ssl, taskId, 3, "user interrupt").ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(taskId))
            {
                await TrySendPeerStatusAsync(ssl, taskId, 2, ex.Message).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            await CloseSessionAsync(ssl, tcp, ackCts, ackTask).ConfigureAwait(false);
        }
    }

    // ── 内存下载（预览专用）─────────────────────────────────────────────────────

    /// <summary>
    /// 只读进内存的下载（双击图片预览用）：**一个字节都不落盘**。
    ///
    /// <para>与落盘下载只有两点不同，协议部分完全一样：</para>
    /// <list type="bullet">
    /// <item>先看列表里报的大小，超过 <paramref name="maxBytes"/> 直接拒绝；手机不支持 Range，
    ///       所以万一列表没给大小，就边读边数、越界立刻掐断；</item>
    /// <item>手机对单文件也套 ZIP 壳，壳在**内存里**拆，不产生临时文件。</item>
    /// </list>
    /// </summary>
    public async Task<byte[]> DownloadToMemoryAsync(
        OShareEndpoint endpoint,
        string taskId,
        OShareTransferItem item,
        long maxBytes,
        Action<long, long>? progress,
        CancellationToken ct)
    {
        if (maxBytes > 0 && item.Size > maxBytes)
        {
            throw new MemoryLimitException(
                $"文件 {item.Size / 1024.0 / 1024.0:0.#} MB 超过内存预览上限 {maxBytes / 1024 / 1024} MB");
        }

        var items = new[] { item };
        var requestJson = BuildDownloadRequestJson(items, taskId);
        _log.Info("Transfer", $"内存预览下载 taskId={taskId} 端口={endpoint.Display} body={LogSensitive.Text(Truncate(requestJson, 1200))}");

        TcpClient tcp;
        SslStream ssl;
        try
        {
            (tcp, ssl) = await ConnectTlsAsync(endpoint.Host, endpoint.Port, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw WrapTlsConnectFailure(endpoint, "官方 wss /websocket", ex);
        }

        var ackCts = new CancellationTokenSource();
        Task? ackTask = null;
        try
        {
            await WsHandshakeAsync(ssl, endpoint, ct).ConfigureAwait(false);
            await SendTextAsync(ssl, $"action:2:downloadRequest?{requestJson}", ct).ConfigureAwait(false);

            // 同落盘下载：手机不回 ack:downloadRequest，控制面后台长驻读 status
            ackTask = ReadControlLoopAsync(ssl, taskId, ackCts.Token, null);

            var url = BuildDownloadUrl(endpoint, taskId, item);
            _log.Info("Transfer", $"[Preview] HTTPS GET {LogSensitive.Text(url)}");

            var body = await HttpDownloadToMemoryWithRetryAsync(url, item, maxBytes, progress, ct).ConfigureAwait(false);
            var unwrapped = UnwrapZipBytes(body, maxBytes);
            _log.Info("Transfer", $"[Preview] 内存下载完成：传输体 {body.Length} B → 实际 {unwrapped.Length} B");
            return unwrapped;
        }
        finally
        {
            await CloseSessionAsync(ssl, tcp, ackCts, ackTask).ConfigureAwait(false);
        }
    }

    private static string BuildDownloadUrl(OShareEndpoint endpoint, string taskId, OShareTransferItem item)
        => $"https://{endpoint.Host}:{endpoint.Port}/download?taskId={Uri.EscapeDataString(taskId)}"
           + $"&fileId={Uri.EscapeDataString(item.FileId)}";

    private static string BuildBigMessageUrl(OShareEndpoint endpoint, string taskId, string messageId)
        => $"https://{endpoint.Host}:{endpoint.Port}/bigmessage?taskId={Uri.EscapeDataString(taskId)}"
           + $"&messageId={Uri.EscapeDataString(messageId)}";

    /// <summary>
    /// 下载方向上 PC → 手机的状态帧。手机 <c>y8.c.f</c> 处理 type=2 失败、
    /// type=3 取消、type=101 单文件成功。
    /// </summary>
    private async Task TrySendPeerStatusAsync(
        SslStream ssl, string taskId, int type, string reason, string? fileId = null)
    {
        var json = JsonSerializer.Serialize(new
        {
            taskId,
            type,
            reason,
            fileId = fileId ?? string.Empty,
        });
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendTextAsync(ssl, $"action:0:status?{json}", timeout.Token).ConfigureAwait(false);
            _log.Info("Transfer",
                $"已向手机发送下载状态：type={type} taskId={taskId} reason={LogSensitive.Text(reason)}");
        }
        catch (Exception ex)
        {
            _log.Warn("Transfer", $"向手机发送下载状态失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>收摊：停后台 ack 读循环、发 WS 关闭帧、关 socket。落盘与内存两条路共用。</summary>
    private async Task CloseSessionAsync(
        SslStream ssl, TcpClient tcp, CancellationTokenSource ackCts, Task? ackTask)
    {
        try
        {
            ackCts.Cancel();
            if (ackTask is not null)
            {
                // 后台读循环被取消时可能抛出（连接即将关闭），这里吞掉，别污染下载结果。
                await ackTask.ConfigureAwait(false);
            }
        }
        catch
        {
            // 忽略
        }

        try
        {
            await SendFrameLockedAsync(ssl, 0x8, Array.Empty<byte>(), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 关闭帧发不出去无所谓
        }

        ackCts.Dispose();
        ssl.Dispose();
        tcp.Dispose();
    }

    /// <summary>内存版 GET：失败重试 3 次（同落盘版）；超限属于「确定性失败」，不重试。</summary>
    private async Task<byte[]> HttpDownloadToMemoryWithRetryAsync(
        string url, OShareTransferItem item, long maxBytes, Action<long, long>? progress, CancellationToken ct)
    {
        Exception? last = null;
        var host = new Uri(url).Host;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return await HttpDownloadToMemoryAsync(url, item, maxBytes, progress, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (MemoryLimitException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (HasAuthenticationFailure(ex)
                    && OShareCertPins.TryGetLastMismatch(host, out var expected, out var actual))
                {
                    throw new OShareCertificateChangedException(host, expected, actual, ex);
                }

                last = ex;
                _log.Warn("Transfer", $"[Preview] 内存下载第 {attempt + 1} 次失败：{ex.Message}（250ms 后重试）");
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }

        throw last ?? new InvalidOperationException("内存下载失败");
    }

    private async Task<byte[]> HttpDownloadToMemoryAsync(
        string url, OShareTransferItem item, long maxBytes, Action<long, long>? progress, CancellationToken ct)
    {
        using var response = await DownloadHttpFor(url).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        _log.Info("Transfer", $"[Preview] HTTP {(int)response.StatusCode}，Content-Length={response.Content.Headers.ContentLength}");

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"手机拒绝下载（HTTP {(int)response.StatusCode}）");
        }

        if (maxBytes > 0 && response.Content.Headers.ContentLength is { } declared && declared > maxBytes + 4096)
        {
            throw new MemoryLimitException(
                $"文件 {declared / 1024.0 / 1024.0:0.#} MB 超过内存预览上限 {maxBytes / 1024 / 1024} MB");
        }

        var expected = item.Size > 0 ? item.Size : response.Content.Headers.ContentLength ?? 0;
        var maxAllowed = maxBytes > 0
            ? (int)Math.Min(maxBytes, Array.MaxLength)
            : Array.MaxLength;
        var initial = expected > 0
            ? (int)Math.Min(expected, maxAllowed)
            : 0;
        if (initial < 64 * 1024)
        {
            initial = Math.Min(64 * 1024, maxAllowed);
        }

        if (initial <= 0)
        {
            throw new InvalidOperationException("内存预览上限过小");
        }

        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        // 单个 byte[] 直接读入：不再用 MemoryStream + ToArray() 同时留两份整文件。
        // item.Size / Content-Length 通常就是精确大小，大小吻合时最后直接返回同一块缓冲，零拷贝。
        var data = new byte[initial];
        var total = 0L;
        while (true)
        {
            if (total == data.Length)
            {
                if (maxBytes > 0 && total >= maxBytes)
                {
                    throw new MemoryLimitException($"读到的字节已超过内存预览上限 {maxBytes / 1024 / 1024} MB，已中止读取");
                }

                var grown = data.Length < 1024 * 1024
                    ? (long)data.Length * 2
                    : data.Length + Math.Min(data.Length / 2, 16L * 1024 * 1024);
                var next = (int)Math.Min(Math.Max(grown, total + 1), maxAllowed);
                if (next <= data.Length)
                {
                    throw new MemoryLimitException($"读到的字节已超过内存预览上限 {maxBytes / 1024 / 1024} MB，已中止读取");
                }

                Array.Resize(ref data, next);
            }

            var read = await source.ReadAsync(data.AsMemory((int)total, data.Length - (int)total), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (maxBytes > 0 && total > maxBytes)
            {
                throw new MemoryLimitException($"读到的字节已超过内存预览上限 {maxBytes / 1024 / 1024} MB，已中止读取");
            }

            progress?.Invoke(total, expected > 0 ? expected : total);
        }

        if (total == data.Length)
        {
            return data;
        }

        if (total == 0)
        {
            return Array.Empty<byte>();
        }

        var exact = new byte[total];
        Buffer.BlockCopy(data, 0, exact, 0, (int)total);
        return exact;
    }

    /// <summary>内存里的 ZIP 壳：开头是 <c>PK\x03\x04</c> 就当壳拆（取第一个文件），否则原样返回。</summary>
    private byte[] UnwrapZipBytes(byte[] data, long maxBytes)
    {
        if (data.Length < 4 || data[0] != 0x50 || data[1] != 0x4B || data[2] != 0x03 || data[3] != 0x04)
        {
            return data;
        }

        try
        {
            using var archive = new ZipArchive(new MemoryStream(data, false), ZipArchiveMode.Read);
            var entry = archive.Entries.FirstOrDefault(e => !string.IsNullOrEmpty(e.Name));
            if (entry is null)
            {
                return data;
            }

            // 压缩壳可能比解压后小很多：先按声明大小拦截，避免解压炸弹把内存打爆。
            if (maxBytes > 0 && entry.Length > maxBytes)
            {
                _log.Warn("Transfer", $"[Preview] ZIP 内文件过大已拒绝解压：{entry.Length} B > {maxBytes} B");
                return data;
            }

            if (entry.Length > int.MaxValue)
            {
                return data;
            }

            // 按声明大小一次分配，直接读满；不再 CopyTo(MemoryStream) + ToArray() 双份拷贝。
            var result = new byte[(int)entry.Length];
            using var entryStream = entry.Open();
            var offset = 0;
            while (offset < result.Length)
            {
                var read = entryStream.Read(result, offset, result.Length - offset);
                if (read <= 0)
                {
                    break;
                }

                offset += read;
            }

            if (offset != result.Length)
            {
                Array.Resize(ref result, offset);
            }

            _log.Info("Transfer", $"[Preview] 已拆内存 ZIP 壳：{LogSensitive.Text(entry.Name)}（{offset} B）");
            return result;
        }
        catch
        {
            // 拆壳失败就当没壳，交给解码去报错（不留临时文件）
            return data;
        }
    }

    /// <summary>超过内存预览上限（确定性失败，不重试）。</summary>
    private sealed class MemoryLimitException : Exception
    {
        public MemoryLimitException(string message)
            : base(message)
        {
        }
    }

    private static string FileNameOf(OShareTransferItem item)
        => string.IsNullOrEmpty(item.LocalName) ? item.Name : item.LocalName;

    /// <summary>
    /// 协议 v3+ 的大消息：sendRequest 只给 messageId，TaskInfo 在这里取回。
    /// 手机 <c>o8.a.a()</c> 把原 TaskInfo JSON 存在 messageId 下，<c>/bigmessage</c>
    /// 的 status 4 分支原样返回该字符串（见 <c>p8.a</c>）。
    /// </summary>
    private async Task<PhoneSendOffer?> FetchBigMessageOfferAsync(
        OShareEndpoint endpoint, PhoneSendOffer wrapper, CancellationToken ct)
    {
        var url = BuildBigMessageUrl(endpoint, wrapper.TaskId, wrapper.MessageId);
        _log.Info("Transfer", $"手机推送是 big-message，取真实 TaskInfo：GET {LogSensitive.Text(url)}");
        try
        {
            using var response = await DownloadHttpFor(url).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _log.Warn("Transfer",
                    $"big-message 取回失败：HTTP {(int)response.StatusCode}，body={LogSensitive.Text(Truncate(body, 400))}");
                return null;
            }

            if (string.IsNullOrWhiteSpace(body) || body == "get message failed")
            {
                _log.Warn("Transfer", $"big-message 没有内容：messageId={wrapper.MessageId}");
                return null;
            }

            var offer = ParsePhoneSendOffer(body);
            if (offer is null)
            {
                _log.Warn("Transfer", $"big-message 返回的不是 TaskInfo：{LogSensitive.Text(Truncate(body, 400))}");
            }
            else
            {
                _log.Info("Transfer",
                    $"big-message 已取回：taskId={offer.TaskId} 文件={offer.Items.Count} 总大小={offer.TotalBytes}");
            }

            return offer;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (HasAuthenticationFailure(ex)
                && OShareCertPins.TryGetLastMismatch(endpoint.Host, out var expected, out var actual))
            {
                throw new OShareCertificateChangedException(endpoint.Host, expected, actual, ex);
            }

            _log.Warn("Transfer",
                $"big-message 取回异常：{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 解析手机 <c>sendRequest</c> 的 TaskInfo。字段对齐 <c>v8.d</c>：
    /// taskId/senderId/senderName/fileName/mimeType/fileCount/totalSize/file[]，
    /// file[] 每项是 name/size/mimeType/fileId/filePath。
    /// </summary>
    private static PhoneSendOffer? ParsePhoneSendOffer(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var taskId = root.TryGetProperty("taskId", out var taskEl)
            ? taskEl.GetString() ?? string.Empty
            : string.Empty;
        if (string.IsNullOrEmpty(taskId))
        {
            return null;
        }

        var displayName = root.TryGetProperty("fileName", out var nameEl)
            ? nameEl.GetString() ?? string.Empty
            : string.Empty;
        var totalBytes = root.TryGetProperty("totalSize", out var totalEl) && totalEl.TryGetInt64(out var total)
            ? total
            : 0L;
        var isMessageSend = root.TryGetProperty("isMessageSend", out var imsEl)
            && (imsEl.ValueKind == JsonValueKind.True
                || (imsEl.ValueKind == JsonValueKind.String
                    && bool.TryParse(imsEl.GetString(), out var ims) && ims));
        var messageId = root.TryGetProperty("messageId", out var midEl)
            ? midEl.GetString() ?? string.Empty
            : string.Empty;

        JsonElement filesEl;
        if (!root.TryGetProperty("file", out filesEl) && !root.TryGetProperty("files", out filesEl))
        {
            filesEl = default;
        }
        var items = new List<OShareTransferItem>();
        if (filesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var file in filesEl.EnumerateArray())
            {
                if (file.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var fileId = file.TryGetProperty("fileId", out var idEl)
                    ? idEl.GetString() ?? string.Empty
                    : string.Empty;
                if (string.IsNullOrEmpty(fileId))
                {
                    continue;
                }

                var name = file.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                var filePath = file.TryGetProperty("filePath", out var pEl) ? pEl.GetString() ?? string.Empty : string.Empty;
                var size = file.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var s) ? s : 0L;
                var mime = file.TryGetProperty("mimeType", out var mEl) ? mEl.GetString() ?? string.Empty : string.Empty;
                items.Add(new OShareTransferItem
                {
                    FileId = fileId,
                    FilePath = filePath,
                    Name = name,
                    LocalName = Path.GetFileName(filePath),
                    Size = size,
                    MimeType = mime,
                });
            }
        }

        return new PhoneSendOffer
        {
            TaskId = taskId,
            DisplayName = string.IsNullOrEmpty(displayName) ? "手机发来的文件" : displayName,
            TotalBytes = totalBytes,
            Items = items,
            IsMessageSend = isMessageSend,
            MessageId = messageId,
        };
    }

    /// <summary>手机推送可能连续两次同名文件；不覆盖用户已有文件，自动加 (1)、(2)。</summary>
    private static string MakeUniquePath(string path)
    {
        var directory = Path.GetDirectoryName(path) ?? ".";
        return TransferPathGuard.MakeUniquePath(directory, Path.GetFileName(path));
    }

    /// <summary>
    /// 拆掉手机返回的 ZIP 壳（**实测每次都是 ZIP**，哪怕只传一个文件）。
    ///
    /// <para>2026-11-20 用户实测：下载下来的"图片"打不开，看着像加密。实际 1000118 B 的文件以
    /// <c>PK\x03\x04</c> 开头，里面是 999834 B 的完整 JPEG，尾部还挂着
    /// <c>{"fileId":"1000110935"}</c> 注释 —— 官方客户端同样要拆这层。</para>
    ///
    /// <para>规则：单文件 → 解出字节覆盖到原路径（文件名保持不变，UI 的 LocalPath 继续有效）；
    /// 内层名字带更完整的扩展名时，改用它（同时把返回值交给上层同步）。多文件 → 全部解到同目录。</para>
    /// </summary>
    private const int MaxZipEntries = 2048;

    private const long MaxZipUncompressedBytes = 4L * 1024 * 1024 * 1024;

    private async Task<string> UnwrapIfZipAsync(string path, CancellationToken ct)
    {
        if (!IsZipFile(path))
        {
            return path;
        }

        var directory = Path.GetDirectoryName(path) ?? ".";
        var targetName = Path.GetFileName(path);
        var finalPath = path;
        var temp = path + ".part";
        var created = new List<string>();

        try
        {
            int count;
            string innerName;
            long totalCopied = 0;

            // Windows 上「还开着的文件删不掉」：ZIP 必须先关掉，再删壳。
            using (var archive = ZipFile.OpenRead(path))
            {
                var files = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
                count = files.Count;
                if (count == 0)
                {
                    _log.Warn("Transfer", $"ZIP 壳里没有文件，原样保留：{LogSensitive.Text(path)}");
                    return path;
                }

                if (count > MaxZipEntries)
                {
                    _log.Warn("Transfer", $"ZIP 壳条目过多（{count} > {MaxZipEntries}），拒绝解包：{LogSensitive.Text(path)}");
                    return path;
                }

                long declaredTotal = 0;
                foreach (var checkEntry in files)
                {
                    if (checkEntry.Length > MaxZipUncompressedBytes - declaredTotal)
                    {
                        _log.Warn("Transfer", $"ZIP 解压后体积超过上限（{MaxZipUncompressedBytes / (1024 * 1024)} MB），拒绝解包：{LogSensitive.Text(path)}");
                        return path;
                    }

                    declaredTotal += Math.Max(0, checkEntry.Length);
                }

                if (count == 1)
                {
                    var entry = files[0];
                    innerName = TransferPathGuard.SanitizeFileName(entry.Name);

                    // 壳外层是手机 name（常无扩展名），内层才是真名字：内层扩展名不同就换成内层名
                    finalPath = Path.GetExtension(innerName).Length > 0
                        && !string.Equals(Path.GetExtension(innerName), Path.GetExtension(targetName),
                            StringComparison.OrdinalIgnoreCase)
                            ? TransferPathGuard.MakeUniquePath(directory, innerName)
                            : path;

                    await using var source = entry.Open();
                    await using var dest = File.Create(temp);
                    totalCopied += await CopyWithLimitAsync(
                        source, dest, MaxZipUncompressedBytes - totalCopied, ct).ConfigureAwait(false);
                }
                else
                {
                    // 多文件（目录传输的半成品形态）：全部解到同目录，且不覆盖已有文件
                    foreach (var entry in files)
                    {
                        var outPath = TransferPathGuard.MakeUniquePath(directory, entry.Name);
                        created.Add(outPath);
                        await using var source = entry.Open();
                        await using var dest = File.Create(outPath);
                        totalCopied += await CopyWithLimitAsync(
                            source, dest, MaxZipUncompressedBytes - totalCopied, ct).ConfigureAwait(false);
                        _log.Info("Transfer", $"已拆 ZIP 壳（多文件）：{LogSensitive.Text(outPath)}");
                    }

                    innerName = $"{count} 个文件";
                }
            }

            if (count == 1)
            {
                File.Delete(path);
                File.Move(temp, finalPath, overwrite: true);
                _log.Info("Transfer", $"已拆 ZIP 壳：{LogSensitive.Text(innerName)} → {LogSensitive.Text(Path.GetFileName(finalPath))}");
                return finalPath;
            }

            File.Delete(path);
            return directory;
        }
        catch (Exception ex)
        {
            _log.Warn("Transfer", $"拆 ZIP 壳失败（保留原文件）：{LogSensitive.Text(path)} —— {ex.Message}");
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch
                {
                    // 忽略
                }
            }

            foreach (var partial in created)
            {
                try
                {
                    if (File.Exists(partial))
                    {
                        File.Delete(partial);
                    }
                }
                catch
                {
                    // 忽略清理失败
                }
            }

            return path;
        }
    }

    private static async Task<long> CopyWithLimitAsync(
        Stream source, Stream dest, long limit, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return total;
            }

            total += read;
            if (total > limit)
            {
                throw new InvalidOperationException("ZIP 解压后体积超过上限");
            }

            await dest.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    private static bool IsZipFile(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length < 4)
            {
                return false;
            }

            using var stream = File.OpenRead(path);
            var head = new byte[4];
            var read = stream.Read(head, 0, 4);
            return read == 4 && head[0] == 0x50 && head[1] == 0x4B && head[2] == 0x03 && head[3] == 0x04;
        }
        catch
        {
            return false;
        }
    }

    private string BuildDownloadRequestJson(IReadOnlyList<OShareTransferItem> items, string taskId)
    {
        var sb = new StringBuilder();
        sb.Append("{\"files\":[");
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append("{\"fileId\":\"").Append(Escape(item.FileId)).Append('"');
            sb.Append(",\"url\":\"").Append(Escape(item.RemoteUrl)).Append('"');
            sb.Append(",\"filePath\":\"").Append(Escape(item.FilePath)).Append('"');
            sb.Append(",\"createTime\":0");
            sb.Append(",\"name\":\"").Append(Escape(item.Name)).Append('"');
            sb.Append(",\"size\":").Append(item.Size);
            sb.Append(",\"mimeType\":\"").Append(Escape(item.MimeType)).Append('"');
            sb.Append(",\"macFilePath\":\"\"");
            sb.Append(",\"opFilePath\":\"\"");
            sb.Append(",\"uptStamp\":0");
            sb.Append(",\"targetPath\":\"\"");
            sb.Append(",\"isfolder\":").Append(item.IsFolder ? "true" : "false");
            sb.Append('}');
        }

        sb.Append("],\"senderId\":\"").Append(Escape(SenderId)).Append('"');
        sb.Append(",\"senderName\":\"").Append(Escape(SenderName)).Append('"');
        sb.Append(",\"taskId\":\"").Append(Escape(taskId)).Append("\"}");
        return sb.ToString();
    }

    private string SenderId => "ohelper";

    private string SenderName => "OHelper";

    /// <summary>
    /// 长驻控制面读循环：ack 手机的 downloadRequest，并把手机发来的
    /// <c>action:*:status</c> 交给下载主流程。
    ///
    /// <para>[!!] 旧实现收到 ack 就 return；手机随后点取消/失败时发的 status 帧
    /// 再也没有人读，PC 只能等 HTTP 自己断，表现为“手机已经取消，电脑还在下”。</para>
    /// </summary>
    private async Task ReadControlLoopAsync(
        SslStream ssl,
        string? taskId,
        CancellationToken ct,
        Action<int, string>? onPeerStatus,
        Action<PhoneSendOffer>? onOffer = null,
        int protocolCap = 2)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var text = await ReadTextFrameAsync(ssl, ct).ConfigureAwait(false);
                if (text is null)
                {
                    _log.Warn("Transfer", "手机下载会话 WS 被对端关闭");
                    return;
                }

                _log.Info("Transfer", $"WS ← {LogSensitive.Text(Truncate(text, 800))}");

                var parts = text.Split(':', 3);
                if (parts.Length < 3)
                {
                    continue;
                }

                var taskType = parts[0];
                var messageId = parts[1];
                var rest = parts[2];
                var name = rest;
                var extraIndex = rest.IndexOf('?');
                if (extraIndex >= 0)
                {
                    name = rest[..extraIndex];
                }

                if (taskType == "ack" && name.Equals("downloadRequest", StringComparison.Ordinal))
                {
                    _log.Info("Transfer", $"手机已接受下载请求（ack:{messageId}:downloadRequest），开始拉取字节");
                    continue;
                }

                if (taskType != "action")
                {
                    continue;
                }

                // [!!] versionNegotiation 的 ack 必须带 JSON 体。
                // 手机 c8.a.f() 解析握手回包时要求 eVar.c() 非空，再取 protocolVersion/version；
                // 早先只发 "ack:0:versionNegotiation"，手机 parseVersion 返回 -1，握手永远完不成，
                // 后续 sendRequest 一直卡在连接队列里 —— 表现就是手机 0%、PC 等 25 秒收不到任务。
                //
                // [!!] 协商版本必须按“谁在发任务”分开，不能全局钉死一个值：
                // - 手机主动发文件（ReceivePhoneSendAsync，手机 y8.c 是 sender）：
                //   回 4。真机日志：回 2 时手机只发 versionNegotiation，25 秒都没有
                //   sendRequest（手机分享面板 0%、最后 user interrupt）；#206 实测回 4 后
                //   sendRequest 会出队，只是被包成 {taskId,isMessageSend,messageId}，
                //   本接收端已有 /bigmessage 取回真实 TaskInfo 的分支，能正常落盘。
                // - PC 主动拉文件（DownloadAsync，手机只是提供 /download）：
                //   保持 cap=2，避免把手机 c8.e.x() 的全局 future 顶到 4。
                // - PC→手机上传（OShareUploadServer）不走这里；若手机已被上一轮接收握手粘在 4，
                //   服务端 3 秒无 ack 会自动补发 big-message 包装，两个分支都兜住。
                if (name.Equals("versionNegotiation", StringComparison.Ordinal))
                {
                    var protocolVersion = protocolCap;
                    if (extraIndex >= 0)
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(rest[(extraIndex + 1)..]);
                            if (doc.RootElement.TryGetProperty("protocolVersion", out var pv)
                                && pv.TryGetInt32(out var offered)
                                && offered > 0)
                            {
                                protocolVersion = Math.Min(protocolCap, offered);
                            }
                        }
                        catch (JsonException)
                        {
                            // 保持 protocolCap
                        }
                    }

                    var versionJson = $"{{\"version\":2,\"protocolVersion\":{protocolVersion}}}";
                    await SendTextAsync(ssl, $"ack:{messageId}:versionNegotiation?{versionJson}", ct)
                        .ConfigureAwait(false);
                    continue;
                }

                if (name.Equals("sendRequest", StringComparison.Ordinal) && extraIndex >= 0)
                {
                    PhoneSendOffer? offer = null;
                    try
                    {
                        offer = ParsePhoneSendOffer(rest[(extraIndex + 1)..]);
                        if (offer is not null)
                        {
                            _log.Info("Transfer",
                                $"手机推送请求：taskId={offer.TaskId} 名称={LogSensitive.Text(offer.DisplayName)} 文件={offer.Items.Count}");
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Warn("Transfer", $"手机 sendRequest 解析失败：{ex.GetType().Name}: {ex.Message}");
                    }

                    // 官方接收端 y8.b.a0() 回的是带 taskId 的 ack，这里对齐。
                    var ackJson = offer is null
                        ? "{}"
                        : $"{{\"taskId\":\"{offer.TaskId.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"}}";
                    await SendTextAsync(ssl, $"ack:{messageId}:sendRequest?{ackJson}", ct)
                        .ConfigureAwait(false);

                    if (offer is not null)
                    {
                        onOffer?.Invoke(offer);
                    }

                    continue;
                }

                // 官方对 status 等其余 action 也会 ack 回去（HttpServerHandler / ClientHandler 同款）
                await SendTextAsync(ssl, $"ack:{messageId}:{name}", ct).ConfigureAwait(false);

                if (!name.Equals("status", StringComparison.Ordinal) || extraIndex < 0)
                {
                    continue;
                }

                try
                {
                    using var json = JsonDocument.Parse(rest[(extraIndex + 1)..]);
                    var root = json.RootElement;
                    var peerTaskId = root.TryGetProperty("taskId", out var tid)
                        ? tid.GetString()
                        : null;
                    var type = root.TryGetProperty("type", out var ty) && ty.TryGetInt32(out var n)
                        ? n
                        : 0;
                    var reason = root.TryGetProperty("reason", out var re) ? re.GetString() : string.Empty;
                    if (taskId is null || peerTaskId == taskId)
                    {
                        _log.Info("Transfer",
                            $"手机下载状态：taskId={peerTaskId} type={type} reason={LogSensitive.Text(reason)}");
                        onPeerStatus?.Invoke(type, reason ?? string.Empty);
                    }
                }
                catch (JsonException)
                {
                    // 非 JSON 状态帧只留原文日志
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 正常收摊
        }
        catch (Exception ex)
        {
            _log.Warn("Transfer", $"下载控制面读循环结束：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 不复等 ack 之后有一个竞态：手机可能还没把 taskId/fileId 登记好就吃到 GET（403/404/409）。
    /// 这里最多试 3 次、间隔 250ms —— 正常一次过，异常时不用重新点下载。
    /// </summary>
    private async Task<long> HttpDownloadWithRetryAsync(
        string url, string targetPath, OShareTransferItem item, Action<long> onProgress, CancellationToken ct)
    {
        Exception? last = null;
        var host = new Uri(url).Host;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return await HttpDownloadAsync(url, targetPath, item, onProgress, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (HasAuthenticationFailure(ex)
                    && OShareCertPins.TryGetLastMismatch(host, out var expected, out var actual))
                {
                    throw new OShareCertificateChangedException(host, expected, actual, ex);
                }

                last = ex;
                _log.Warn("Transfer", $"HTTP 下载第 {attempt + 1} 次失败：{ex.Message}（250ms 后重试）");
                try
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
            }
        }

        throw last ?? new InvalidOperationException("下载失败");
    }

    private async Task<long> HttpDownloadAsync(
        string url, string targetPath, OShareTransferItem item, Action<long> onProgress, CancellationToken ct)
    {
        using var response = await DownloadHttpFor(url).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        _log.Info("Transfer", $"HTTP {(int)response.StatusCode} {response.StatusCode}，Content-Length={response.Content.Headers.ContentLength}");

        if (!response.IsSuccessStatusCode)
        {
            var body = string.Empty;
            try
            {
                body = Truncate(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), 400);
            }
            catch
            {
                // 忽略
            }

            throw new InvalidOperationException($"手机拒绝下载（HTTP {(int)response.StatusCode}）{body}");
        }

        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var destination = new FileStream(
            targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        var total = 0L;
        while (true)
        {
            var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            total += read;
            onProgress(total);
        }

        await destination.FlushAsync(ct).ConfigureAwait(false);

        // 注意：这里拿到的是**传输体**大小（手机套了 ZIP 壳，通常比 item.Size 大几十~几百字节），
        // 真正的大小校验放在拆壳之后（UnwrapIfZipAsync 之后按内层文件比）。
        return total;
    }

    /// <summary>按对端地址缓存 HttpClient（连接池/TLS 会话复用），每个 host 绑定各自的证书指纹校验。</summary>
    private readonly ConcurrentDictionary<string, HttpClient> _downloadHttpClients = new(StringComparer.OrdinalIgnoreCase);

    private HttpClient DownloadHttpFor(string url)
    {
        var host = new Uri(url).Host;
        return _downloadHttpClients.GetOrAdd(host, h =>
        {
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = (_, cert, _, _) => ValidatePeerCertificate(h, cert, log: null),
                },
            };

            return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        });
    }

    /// <summary>
    /// 手机证书指纹校验（TOFU）。首次见到某个 IP 时记录 SHA-256，之后必须一致；
    /// 不一致时：已信任且经由 DataBus 认证的手机允许自动更新指纹；否则返回 false 让上层弹窗确认。
    /// </summary>
    internal bool ValidatePeerCertificate(string host, X509Certificate? cert, LogService? log)
    {
        var result = OShareCertPins.Check(host, cert, out var actual, out var expected);
        switch (result)
        {
            case OShareCertPins.CheckResult.Match:
                return true;
            case OShareCertPins.CheckResult.FirstSeen:
                log?.Info("Transfer", $"首次记录手机传输证书指纹：{host} sha256={actual}");
                return true;
            case OShareCertPins.CheckResult.Mismatch:
                var autoTrust = false;
                try
                {
                    autoTrust = CanAutoTrustCertificateChange?.Invoke(host) == true;
                }
                catch
                {
                    // 回调查询失败按未信任处理
                }

                if (autoTrust)
                {
                    OShareCertPins.Trust(host, actual);
                    log?.Info("Transfer",
                        $"已信任手机换了传输证书，自动更新指纹：{host} 旧={expected} 新={actual}");
                    return true;
                }

                if (!OShareCertPins.WasRejected(host, actual))
                {
                    log?.Warn("Transfer",
                        $"手机传输证书指纹不匹配，拒绝连接：{host} 期望={expected} 实际={actual}。" +
                        "等待用户弹窗确认是否信任新证书。");
                }

                return false;
            default:
                log?.Warn("Transfer", $"手机传输连接未提供证书：{host}");
                return false;
        }
    }

    /// <summary>
    /// 把 TLS 连接失败包装成可读异常；如果就是证书指纹变化，则抛出专用异常让上层弹窗确认，
    /// 用户确认信任后再重试连接（避免直接判死，也避免静默信任陌生证书）。
    /// </summary>
    private static Exception WrapTlsConnectFailure(OShareEndpoint endpoint, string channel, Exception ex)
    {
        if (HasAuthenticationFailure(ex)
            && OShareCertPins.TryGetLastMismatch(endpoint.Host, out var expected, out var actual))
        {
            return new OShareCertificateChangedException(endpoint.Host, expected, actual, ex);
        }

        return new InvalidOperationException(
            $"连不上手机传输端口 {endpoint.Display}（{channel}）：{ex.Message}", ex);
    }

    private static bool HasAuthenticationFailure(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is AuthenticationException)
            {
                return true;
            }
        }

        return false;
    }

    // ── TLS / WebSocket 手工实现（官方用 DotNetty，这里用裸 SslStream，避免证书回调限制）──

    private async Task<(TcpClient, SslStream)> ConnectTlsAsync(
        string host, int port, CancellationToken ct)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, ct).ConfigureAwait(false);

        var ssl = new SslStream(
            tcp.GetStream(),
            false,
            (_, cert, _, _) => ValidatePeerCertificate(host, cert, _log));
        await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                },
                ct)
            .ConfigureAwait(false);

        return (tcp, ssl);
    }

    private static async Task WsHandshakeAsync(SslStream ssl, OShareEndpoint endpoint, CancellationToken ct)
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var request =
            $"GET {WsPath} HTTP/1.1\r\n" +
            $"Host: {endpoint.Host}:{endpoint.Port}\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Key: {key}\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            "\r\n";

        await ssl.WriteAsync(Encoding.ASCII.GetBytes(request), ct).ConfigureAwait(false);

        var response = await ReadHttpHeadersAsync(ssl, ct).ConfigureAwait(false);
        var firstLine = response.Split('\n')[0].Trim();
        if (!firstLine.Contains("101", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("WS 握手上游拒绝：" + firstLine);
        }
    }

    private static async Task<string> ReadHttpHeadersAsync(Stream stream, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new byte[1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                throw new IOException("WS 握手期间连接被关闭");
            }

            sb.Append(Encoding.ASCII.GetString(buffer, 0, read));
            if (sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                return sb.ToString();
            }

            if (sb.Length > 16 * 1024)
            {
                throw new IOException("WS 握手响应过大");
            }
        }
    }

    private async Task SendTextAsync(SslStream ssl, string text, CancellationToken ct)
    {
        _log.Info("Transfer", $"WS → {LogSensitive.Text(Truncate(text, 800))}");
        await SendFrameLockedAsync(ssl, 0x1, Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
    }

    private async Task SendFrameLockedAsync(
        SslStream ssl, int opcode, byte[] payload, CancellationToken ct)
    {
        await _wsWriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await SendFrameAsync(ssl, opcode, payload, ct).ConfigureAwait(false);
        }
        finally
        {
            _wsWriteLock.Release();
        }
    }

    private static async Task SendFrameAsync(SslStream ssl, int opcode, byte[] payload, CancellationToken ct)
    {
        var header = new List<byte> { (byte)(0x80 | opcode) };
        if (payload.Length < 126)
        {
            header.Add((byte)(0x80 | payload.Length));
        }
        else if (payload.Length < 65536)
        {
            header.Add(0x80 | 126);
            header.Add((byte)((payload.Length >> 8) & 0xFF));
            header.Add((byte)(payload.Length & 0xFF));
        }
        else
        {
            header.Add(0x80 | 127);
            header.Add(0);
            header.Add(0);
            header.Add(0);
            header.Add(0);
            header.Add((byte)((payload.Length >> 24) & 0xFF));
            header.Add((byte)((payload.Length >> 16) & 0xFF));
            header.Add((byte)((payload.Length >> 8) & 0xFF));
            header.Add((byte)(payload.Length & 0xFF));
        }

        var mask = RandomNumberGenerator.GetBytes(4);
        header.AddRange(mask);

        var masked = new byte[payload.Length];
        for (var i = 0; i < payload.Length; i++)
        {
            masked[i] = (byte)(payload[i] ^ mask[i & 3]);
        }

        var frame = new byte[header.Count + masked.Length];
        header.CopyTo(frame);
        Array.Copy(masked, 0, frame, header.Count, masked.Length);

        await ssl.WriteAsync(frame, ct).ConfigureAwait(false);
        await ssl.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<string?> ReadTextFrameAsync(SslStream ssl, CancellationToken ct)
    {
        while (true)
        {
            var head = new byte[2];
            await ReadExactAsync(ssl, head, ct).ConfigureAwait(false);

            var opcode = head[0] & 0x0F;
            var masked = (head[1] & 0x80) != 0;
            var length = (long)(head[1] & 0x7F);

            if (length == 126)
            {
                var ext = new byte[2];
                await ReadExactAsync(ssl, ext, ct).ConfigureAwait(false);
                length = (ext[0] << 8) | ext[1];
            }
            else if (length == 127)
            {
                var ext = new byte[8];
                await ReadExactAsync(ssl, ext, ct).ConfigureAwait(false);
                length = 0;
                for (var i = 0; i < 8; i++)
                {
                    length = (length << 8) | ext[i];
                }
            }

            if (length > 8L * 1024 * 1024)
            {
                throw new IOException($"WS 帧过大：{length}");
            }

            byte[]? maskKey = null;
            if (masked)
            {
                maskKey = new byte[4];
                await ReadExactAsync(ssl, maskKey, ct).ConfigureAwait(false);
            }

            var payload = new byte[(int)length];
            if (payload.Length > 0)
            {
                await ReadExactAsync(ssl, payload, ct).ConfigureAwait(false);
            }

            if (maskKey is not null)
            {
                for (var i = 0; i < payload.Length; i++)
                {
                    payload[i] = (byte)(payload[i] ^ maskKey[i & 3]);
                }
            }

            switch (opcode)
            {
                case 0x1:
                    return Encoding.UTF8.GetString(payload);
                case 0x8:
                    return null;
                case 0x9:
                    await SendFrameAsync(ssl, 0xA, payload, ct).ConfigureAwait(false);
                    break;
                default:
                    // 0x0 连续帧 / 0xA pong / 0x2 binary：忽略
                    break;
            }
        }
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                throw new IOException("WS 连接被对端关闭");
            }

            read += n;
        }
    }

    // ── PC → 手机上传（官方 OShare 反向：PC 起服务端，手机来拉）──────────────

    /// <summary>
    /// PC → 手机：启动本机 OShare 服务端，发 019C <c>websocket.request{method:"serverstart"}</c>，
    /// 手机回连后发 <c>sendRequest</c>，手机逐个 GET <c>/download</c>。
    ///
    /// <para>反编译取证：手机 <c>MacTransferManager.E</c> 处理 <c>serverstart</c>（连 PC），
    /// <c>y8.b.a0</c> 处理 <c>sendRequest</c>，<c>r8.a</c> 用
    /// <c>https://host:port/download?taskId=&amp;fileId=</c> 拉原始文件（<c>nd_zip:false</c>）。</para>
    /// </summary>
    public async Task UploadAsync(
        string phoneIp,
        TransferTask task,
        Action<long, long> onProgress,
        CancellationToken ct = default)
    {
        var fileInfo = new FileInfo(task.LocalPath);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException("上传源文件不存在", task.LocalPath);
        }

        var taskId = RandomNumberGenerator.GetInt32(100000000, int.MaxValue).ToString();
        var file = new OShareUploadFile
        {
            // 不用固定 "1"：fileId 是 /download 的访问凭据之一，改成随机数字串，手机原样回传即可。
            FileId = RandomNumberGenerator.GetInt32(100000000, int.MaxValue).ToString(),
            LocalPath = fileInfo.FullName,
            Name = task.FileName,
            Size = fileInfo.Length,
            MimeType = GuessMimeType(task.FileName),
        };
        var job = new OShareUploadJob
        {
            TaskId = taskId,
            DisplayName = task.FileName,
            Files = new[] { file },
        };

        var localIp = FindLocalIPv4(phoneIp);
        if (string.IsNullOrEmpty(localIp))
        {
            throw new InvalidOperationException("找不到本机局域网 IPv4，手机无法回连 PC 上传服务端");
        }

        await using var server = await OShareUploadServer.StartAsync(_log, phoneIp, ct, localIp).ConfigureAwait(false);
        server.Register(job);

        // 手机端只读 port；ip 字段保留给诊断/其他实现。serverstart 是“通知”，没有回执。
        var announce = JsonSerializer.Serialize(new
        {
            method = "serverstart",
            ip = localIp,
            port = server.Port,
        });
        var sent = await _files.SendNotificationAsync("websocket.request", announce, ct).ConfigureAwait(false);
        if (!sent)
        {
            throw new InvalidOperationException("DataBus 会话未就绪：websocket.request serverstart 发不出去");
        }

        _log.Info("Transfer",
            $"已发 serverstart：ip={localIp} port={server.Port}（等手机回连 wss://{localIp}:{server.Port}/websocket）");

        await server.WaitForWebSocketAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);

        var completion = job.Completion.Task;
        var deadline = DateTime.UtcNow.AddMinutes(2);
        long lastReported = -1;
        try
        {
            while (!completion.IsCompleted && DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var transferred = job.Files.Sum(f => f.SentBytes);
                if (transferred != lastReported)
                {
                    lastReported = transferred;
                    onProgress(transferred, job.TotalSize);
                }

                await Task.WhenAny(completion, Task.Delay(500, ct)).ConfigureAwait(false);
            }

            onProgress(job.Files.Sum(f => f.SentBytes), job.TotalSize);
            if (!completion.IsCompleted)
            {
                throw new InvalidOperationException(
                    $"手机没有在 2 分钟内确认上传完成（taskId={taskId}，" +
                    $"已发 {job.Files.Sum(f => f.SentBytes)}/{job.TotalSize} 字节）。" +
                    "若是文件已到手机但界面停在 0%，重点看 WS 是否收到 action:*:status");
            }

            await completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // PC 点 X / 中断。必须先把 type=3 状态帧发给手机，再让 await using 收摊；
            // 否则手机只会看到连接消失，永远停在 57%。
            if (!job.Completion.Task.IsCompleted)
            {
                await server.NotifyCancelAsync("user interrupt").ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception ex)
        {
            // PC 侧自身的失败（源文件消失、TLS/写入异常等）也要让手机退出等待。
            // 手机主动报的 type=2/3 已经让 Completion 进入 Faulted，不再反向发一遍。
            if (!job.Completion.Task.IsCompleted)
            {
                await server.NotifyFailureAsync(ex.Message).ConfigureAwait(false);
            }

            throw;
        }

        _log.Info("Transfer",
            $"手机已确认上传完成：{LogSensitive.Text(task.FileName)}（taskId={taskId}，files={job.CompletedFiles.Count}/{job.Files.Count}）");
    }

    private static string GuessMimeType(string fileName)
    {
        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".txt" or ".md" or ".log" => "text/plain",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".mp4" => "video/mp4",
            ".mp3" => "audio/mpeg",
            ".pdf" => "application/pdf",
            ".zip" => "application/zip",
            ".apk" => "application/vnd.android.package-archive",
            _ => "application/octet-stream",
        };
    }

    /// <summary>挑和手机同网段的本机 IPv4；没有同网段就挑第一个私有地址。</summary>
    private static string FindLocalIPv4(string phoneIp)
    {
        IPAddress? phone = IPAddress.TryParse(phoneIp, out var parsed) ? parsed : null;
        var candidates = new List<(string Address, int Score)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                var ip = unicast.Address;
                var bytes = ip.GetAddressBytes();
                var phoneBytes = phone?.GetAddressBytes();
                var score = 0;
                if (phoneBytes is not null
                    && bytes[0] == phoneBytes[0] && bytes[1] == phoneBytes[1] && bytes[2] == phoneBytes[2])
                {
                    score = 2;
                }
                else if (bytes[0] == 192 && bytes[1] == 168)
                {
                    score = 1;
                }

                if (score > 0)
                {
                    candidates.Add((ip.ToString(), score));
                }
            }
        }

        return candidates.OrderByDescending(c => c.Score).Select(c => c.Address).FirstOrDefault()
               ?? string.Empty;
    }

    // ── 小工具 ──────────────────────────────────────────────────────────────

    private static string? GetString(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var v))
        {
            return null;
        }

        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.ToString(),
            _ => null,
        };
    }

    private static string Escape(string? s)
        => (s ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string Sanitize(string name) => TransferPathGuard.SanitizeFileName(name);

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";
}
