using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using OConnect.Core.Infrastructure;

namespace OConnect.Core.Transfer;

/// <summary>PC 端要推给手机的一个文件（字段对齐官方 TransferFile）。</summary>
public sealed class OShareUploadFile
{
    public string FileId { get; init; } = string.Empty;

    public string LocalPath { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public long Size { get; init; }

    public string MimeType { get; init; } = "application/octet-stream";

    internal long SentBytes;
}

/// <summary>一次 PC → 手机的 OShare 上传任务（一个或多个文件共用 taskId）。</summary>
public sealed class OShareUploadJob
{
    public string TaskId { get; init; } = string.Empty;

    public string SenderId { get; init; } = "oconnect";

    public string SenderName { get; init; } = "OConnect";

    public string DisplayName { get; init; } = string.Empty;

    public IReadOnlyList<OShareUploadFile> Files { get; init; } = Array.Empty<OShareUploadFile>();

    public long TotalSize => Files.Sum(f => f.Size);

    /// <summary>手机端落盘后回 <c>action:*:status type=1</c> 才完成；不是「字节发完」。</summary>
    internal readonly TaskCompletionSource<bool> Completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal readonly ConcurrentDictionary<string, byte> CompletedFiles = new();

    internal void ReportFileCompleted(OShareUploadFile file)
    {
        CompletedFiles[file.FileId] = 1;
        // [!!] 这里只记「文件字节已经发完」，不能直接把任务判成功。
        // 手机端 r8.a 写完文件后，还会在 WS 上发 action:{id}:status?{"taskId":…,"type":1}；
        // 那个帧才是「手机落盘并收尾」的唯一确认。旧实现在这里 TrySetResult，
        // 客户端立刻 Dispose 服务端 → WS 在手机发 status 之前就关了，
        // 手机侧收尾/100%界面收不到，实际文件已落盘但界面停在 0%。
        // 完成改由 HandleControlText 里的 type == 1 状态帧触发。
    }

    /// <summary>
    /// 手机端 <c>v8.d</c> 的 <c>sendRequest</c> 任务体。字段按实测形状构造
    /// <c>TaskInfo.createTaskInfoJson</c>：taskId/senderId/senderName/fileName/mimeType/
    /// fileCount/totalSize/thumbnail/thumbnail_width/thumbnail_height/file[]。
    /// </summary>
    public string ToTaskInfoJson()
    {
        var fileArray = Files.Select(f => new
        {
            // 不把 PC 本机绝对路径发给手机：filePath 只给一个纯文件名，手机实际通过 /download?taskId&fileId 取文件。
            name = f.Name,
            size = f.Size,
            mimeType = f.MimeType,
            fileId = f.FileId,
            filePath = f.Name,
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            taskId = TaskId,
            senderId = SenderId,
            senderName = SenderName,
            fileName = DisplayName,
            mimeType = Files.Count == 1 ? Files[0].MimeType : "application/octet-stream",
            fileCount = Files.Count,
            totalSize = TotalSize,
            thumbnail = string.Empty,
            thumbnail_width = 0,
            thumbnail_height = 0,
            file = fileArray,
        });
    }
}

/// <summary>
/// PC 端的 OShare 传输服务端（PC → 手机方向）。
///
/// <para>反编译手机 OShare（2026-11-27）确认：</para>
/// <list type="number">
/// <item>PC 先发 019C <c>websocket.request{method:"serverstart",ip,port}</c>；</item>
/// <item>手机 <c>MacTransferManager</c> 收到后连 <c>wss://{PC}:{port}/websocket</c>
/// （Netty 客户端用 <c>InsecureTrustManagerFactory</c>，任意自签证书都收）；</item>
/// <item>PC 在 WS 上发 <c>action:{id}:sendRequest?{TaskInfo JSON}</c>；</item>
/// <item>手机 <c>y8.b</c> 逐文件 GET <c>https://{PC}:{port}/download?taskId=…&amp;fileId=…</c>，
/// 响应头 <c>nd_zip:false</c> 表示不拆 ZIP，直接落原始文件。</item>
/// </list>
///
/// <para>本类只做 PC 侧：自签 TLS、WS 服务端、<c>/download</c> 文件流。
/// 手机是否真的回连取决于手机端 OShare 是否处理 <c>serverstart</c>，日志会把连接和每个
/// GET 原文打出来，便于真机定位。</para>
/// </summary>
public sealed class OShareUploadServer : IAsyncDisposable
{
    private const string WsPath = "/websocket";

    /// <summary>服务端并发连接上限（WS + 下载 + 偶发重试远低于此值，仅防局域网连接洪泛）。</summary>
    private const int MaxConcurrentConnections = 16;

    /// <summary>单连接完成 TLS + HTTP 请求头的握手超时。</summary>
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    private int _activeConnections;
    private long _lastConnectionLimitLogTicks;

    private readonly LogService _log;
    private readonly TcpListener _listener;
    private readonly Task _acceptLoop;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource<bool> _wsConnected =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _wsWriteLock = new(1, 1);
    private readonly object _downloadStreamsSync = new();
    private readonly HashSet<SslStream> _downloadStreams = new();
    private readonly ConcurrentDictionary<string, string> _bigMessages = new();

    private volatile OShareUploadJob? _job;
    private volatile SslStream? _wsStream;
    private volatile bool _phoneAcceptedSendRequest;
    private volatile bool _phoneStartedDownload;
    private volatile bool _stopping;
    private int _port;

    /// <summary>本次上传任务的目标手机 IP；非空时只接受该来源的连接。</summary>
    private IPAddress? _expectedRemoteIp;

    /// <summary>判断入站连接是否来自目标手机（处理 IPv4 映射的 IPv6 地址写法差异）。</summary>
    private static bool IsExpectedPhone(TcpClient client, IPAddress expected)
    {
        if (client.Client.RemoteEndPoint is not IPEndPoint ep)
        {
            return false;
        }

        var actual = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
        return actual.Equals(expected);
    }

    private OShareUploadServer(LogService log, TcpListener listener)
    {
        _log = log;
        _listener = listener;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_lifetime.Token));
    }

    public int Port => _port;

    public static async Task<OShareUploadServer> StartAsync(
        LogService log,
        string? expectedPhoneIp = null,
        CancellationToken ct = default,
        string? bindAddress = null)
    {
        // 优先只绑定本机与手机互通的那块网卡地址；拿不到/解析失败才退回 Any（兼容旧调用）。
        var bindIp = IPAddress.Any;
        if (!string.IsNullOrWhiteSpace(bindAddress)
            && IPAddress.TryParse(bindAddress.Trim(), out var parsedBind)
            && parsedBind.AddressFamily == AddressFamily.InterNetwork)
        {
            bindIp = parsedBind;
        }

        var listener = new TcpListener(bindIp, 0);
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Start();
        var server = new OShareUploadServer(log, listener);
        server._port = ((IPEndPoint)listener.LocalEndpoint).Port;
        if (!string.IsNullOrWhiteSpace(expectedPhoneIp))
        {
            if (IPAddress.TryParse(expectedPhoneIp.Trim(), out var parsed))
            {
                server._expectedRemoteIp = parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed;
            }
            else
            {
                // 配置了来源限制却解析不出 IP：按拒绝全部处理，不能悄悄退化成不校验。
                log.Warn("Transfer", $"OShare 上传服务端无法解析目标手机 IP“{expectedPhoneIp}”，拒绝所有入站连接");
                server._expectedRemoteIp = IPAddress.None;
            }
        }

        log.Info("Transfer", $"OShare 上传服务端已启动：{listener.LocalEndpoint}（TLS 自签，等手机回连）");
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        return server;
    }

    public void Register(OShareUploadJob job)
    {
        _job = job;
        _bigMessages.Clear();
        _phoneAcceptedSendRequest = false;
        _phoneStartedDownload = false;
    }

    /// <summary>
    /// PC 用户点 X / 中断时调用：先把手机关心到的取消状态帧发过去，再掐断所有
    /// 正在传输的 <c>/download</c> 连接。
    ///
    /// <para>[!!] 反编译依据：手机 <c>y8.b.b0</c> 处理 PC 发来的
    /// <c>action:*:status</c>，<c>type=3</c> 会走 <c>d0()</c> 把接收卡置为 CANCEL；
    /// 如果只关 WS / 只 Dispose 监听器，手机收不到 status，界面会一直停在旧进度。</para>
    /// </summary>
    public async Task NotifyCancelAsync(string reason = "user interrupt")
    {
        _stopping = true;
        await SendStatusAsync(type: 3, reason: reason).ConfigureAwait(false);
        // 给手机 WS 线程一点时间先把 CANCEL 落到接收卡，再断 HTTP，避免它先看到
        // 「下载连接异常」而误判成普通失败。
        await Task.Delay(150).ConfigureAwait(false);
        CloseDownloadStreams();
    }

    /// <summary>PC 侧传输失败时通知手机，避免手机停在旧进度等一个不会来的完成帧。</summary>
    public async Task NotifyFailureAsync(string reason)
    {
        _stopping = true;
        await SendStatusAsync(type: 2, reason: reason).ConfigureAwait(false);
        await Task.Delay(150).ConfigureAwait(false);
        CloseDownloadStreams();
    }

    private async Task SendStatusAsync(int type, string? reason = null)
    {
        var job = _job;
        var ws = _wsStream;
        if (job is null)
        {
            return;
        }

        if (ws is null)
        {
            _log.Warn("Transfer", $"手机 WS 已断开，无法发送上传状态 type={type}（taskId={job.TaskId}）");
            return;
        }

        var json = JsonSerializer.Serialize(new
        {
            taskId = job.TaskId,
            type,
            reason = reason ?? string.Empty,
        });
        var frame = $"action:0:status?{json}";
        try
        {
            // 手机可能卡在 TLS 读循环里；给状态帧一个短超时，不能拖住 PC 的取消收尾
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendWsTextAsync(ws, frame, timeout.Token).ConfigureAwait(false);
            _log.Info("Transfer", $"已向手机发送上传状态：type={type} taskId={job.TaskId} reason={LogSensitive.Text(reason ?? string.Empty)}");
        }
        catch (Exception ex)
        {
            _log.Warn("Transfer", $"向手机发送上传状态失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>把当前所有正在下的 HTTPS 连接一起断掉，防止 PC 已取消、手机还在收剩余字节。</summary>
    private void CloseDownloadStreams()
    {
        SslStream[] streams;
        lock (_downloadStreamsSync)
        {
            streams = _downloadStreams.ToArray();
            _downloadStreams.Clear();
        }

        foreach (var stream in streams)
        {
            try
            {
                stream.Dispose();
            }
            catch
            {
                // 对端可能已经在关闭；这里只负责掐断
            }
        }

        if (streams.Length > 0)
        {
            _log.Info("Transfer", $"已掐断 {streams.Length} 条进行中的下载连接");
        }
    }

    private void AddDownloadStream(SslStream stream)
    {
        lock (_downloadStreamsSync)
        {
            _downloadStreams.Add(stream);
        }
    }

    private void RemoveDownloadStream(SslStream stream)
    {
        lock (_downloadStreamsSync)
        {
            _downloadStreams.Remove(stream);
        }
    }

    private Task SendWsTextAsync(Stream stream, string text, CancellationToken ct)
        => SendWsFrameAsync(stream, 0x1, Encoding.UTF8.GetBytes(text), ct);

    private async Task SendWsFrameAsync(Stream stream, int opcode, byte[] payload, CancellationToken ct)
    {
        await _wsWriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteFrameAsync(stream, opcode, payload, ct).ConfigureAwait(false);
        }
        finally
        {
            _wsWriteLock.Release();
        }
    }

    /// <summary>等手机连上 WSS。手机不处理 serverstart 时这里会明确超时。</summary>
    public async Task WaitForWebSocketAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await _wsConnected.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException(
                $"等待手机回连 wss://PC:{_port}/websocket 超时（{timeout.TotalSeconds:F0}s）：" +
                "手机端没有处理 websocket.request serverstart，或 OShare 传输服务未在前台");
        }
    }

    public async Task WaitForCompletionAsync(TimeSpan timeout, CancellationToken ct)
    {
        var job = _job ?? throw new InvalidOperationException("上传任务未注册");
        try
        {
            await job.Completion.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException(
                $"手机没有在 {timeout.TotalSeconds:F0}s 内确认上传完成（taskId={job.TaskId}，" +
                $"已发 {job.Files.Sum(f => f.SentBytes)}/{job.TotalSize} 字节，" +
                $"文件已写完 {job.CompletedFiles.Count}/{job.Files.Count}）");
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.Warn("Transfer", $"OShare 上传服务端 accept 失败：{ex.Message}");
                continue;
            }

            if (Interlocked.Increment(ref _activeConnections) > MaxConcurrentConnections)
            {
                Interlocked.Decrement(ref _activeConnections);
                var now = DateTime.UtcNow.Ticks;
                var last = Interlocked.Read(ref _lastConnectionLimitLogTicks);
                if (now - last >= TimeSpan.FromSeconds(30).Ticks
                    && Interlocked.CompareExchange(ref _lastConnectionLimitLogTicks, now, last) == last)
                {
                    _log.Warn("Transfer", $"OShare 上传服务端并发连接已达上限 {MaxConcurrentConnections}，拒收新连入");
                }

                try { client.Dispose(); } catch { /* 已断开 */ }
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
            _log.Info("Transfer", $"OShare 上传服务端收到 TCP：{remote}");
            if (_expectedRemoteIp is { } expected && !IsExpectedPhone(client, expected))
            {
                // 上传任务只等目标手机回连；其它来源（包括同网段的其它设备）直接掐断，不进 TLS。
                _log.Warn("Transfer", $"OShare 上传服务端拒绝非目标手机来源：{remote}（期望 {expected}）");
                client.Dispose();
                return;
            }

            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                    HttpRequest request;
                    using (var hs = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        hs.CancelAfter(HandshakeTimeout);
                        await ssl.AuthenticateAsServerAsync(
                                new SslServerAuthenticationOptions
                                {
                                    ServerCertificate = Certificate.Value,
                                    ClientCertificateRequired = false,
                                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                                },
                                hs.Token)
                            .ConfigureAwait(false);

                        request = await ReadHttpRequestAsync(ssl, hs.Token).ConfigureAwait(false);
                    }

                    // TLS + HTTP 请求头已经完成，后续 WS / 下载是长连接，不再受握手超时约束。
                    var requestPath = request.Path;
                    _log.Info("Transfer", $"OShare 上传服务端 HTTP：{request.Method} {requestPath}");

                    if (request.IsWebSocket && request.Path.Equals(WsPath, StringComparison.OrdinalIgnoreCase))
                    {
                        await HandleWebSocketAsync(ssl, request, ct).ConfigureAwait(false);
                    }
                    else if (request.Path.Equals("/bigmessage", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
                        {
                            await WriteHttpStatusAsync(ssl, 405, "Method Not Allowed", ct).ConfigureAwait(false);
                            return;
                        }

                        await HandleBigMessageAsync(ssl, request, ct).ConfigureAwait(false);
                    }
                    else if (request.Path.Equals("/download", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
                        {
                            await WriteHttpStatusAsync(ssl, 405, "Method Not Allowed", ct).ConfigureAwait(false);
                            return;
                        }

                        AddDownloadStream(ssl);
                        try
                        {
                            await HandleDownloadAsync(ssl, request, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            RemoveDownloadStream(ssl);
                        }
                    }
                    else
                    {
                        await WriteHttpStatusAsync(ssl, 404, "Not Found", ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _log.Warn("Transfer", $"OShare 上传连接 {remote} 在 {HandshakeTimeout.TotalSeconds:0}s 内未完成 TLS/HTTP 握手，已断开");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 正常收摊
            }
            catch (Exception ex)
            {
                _log.Warn("Transfer", $"OShare 上传连接 {remote} 断开：{ex.GetType().Name}: {ex.Message}");
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeConnections);
        }
    }

    // ── WebSocket ────────────────────────────────────────────────────────────

    private async Task HandleWebSocketAsync(SslStream ssl, HttpRequest request, CancellationToken ct)
    {
        var key = request.Headers.TryGetValue("sec-websocket-key", out var k) ? k : string.Empty;
        if (string.IsNullOrEmpty(key))
        {
            await WriteHttpStatusAsync(ssl, 400, "Bad Request", ct).ConfigureAwait(false);
            return;
        }

        var accept = Convert.ToBase64String(
            SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var response =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n" +
            "\r\n";
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(response), ct).ConfigureAwait(false);
        await ssl.FlushAsync(ct).ConfigureAwait(false);

        _log.Info("Transfer", "OShare 上传服务端 WS 握手成功（手机已连上）");
        _wsStream = ssl;
        _wsConnected.TrySetResult(true);
        try
        {
            var job = _job;
            if (job is not null)
            {
                _phoneAcceptedSendRequest = false;
                _phoneStartedDownload = false;
                var frame = "action:0:sendRequest?" + job.ToTaskInfoJson();
                await SendWsTextAsync(ssl, frame, ct).ConfigureAwait(false);
                _log.Info("Transfer",
                    $"已向手机发 sendRequest：taskId={job.TaskId} 文件={job.Files.Count} 总字节={job.TotalSize}");

                // 手机 c8.e.x() 可能被上一轮服务端握手粘在 4：这时它只认
                // {taskId,isMessageSend:"true",messageId} 包装，直传 TaskInfo 会被静默丢掉。
                // 先发直传；3 秒内既没 ack 也没 /download，就补发 big-message 包装。
                _ = SendBigMessageFallbackAsync(job, ssl, ct);
            }
            else
            {
                _log.Warn("Transfer", "WS 已连上，但上传任务还没注册，手机不会收到 sendRequest");
            }

            while (!ct.IsCancellationRequested)
            {
                var frame = await ReadFrameAsync(ssl, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    _log.Info("Transfer", "OShare 上传 WS 被手机关闭");
                    return;
                }

                switch (frame.Opcode)
                {
                    case 0x8:
                        _log.Info("Transfer", "OShare 上传 WS 收到 close");
                        return;
                    case 0x9:
                        await SendWsFrameAsync(ssl, 0xA, frame.Payload, ct).ConfigureAwait(false);
                        break;
                    case 0x1:
                        var text = Encoding.UTF8.GetString(frame.Payload);
                        _log.Info("Transfer", $"OShare 上传 WS 收到：{LogSensitive.Text(Shorten(text))}");
                        HandleControlText(text);
                        break;
                    default:
                        break;
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_wsStream, ssl))
            {
                _wsStream = null;
            }
        }
    }

    /// <summary>
    /// 手机若还停在协议 v4（c8.e.x() 读到旧的 4），直传 TaskInfo 会被 y8.b 静默忽略。
    /// 这里在直传 3 秒无 ack、无 /download 时补发官方 big-message 包装；
    /// 手机随后 GET /bigmessage 取回真正的 TaskInfo，再走 /download。
    /// </summary>
    private async Task SendBigMessageFallbackAsync(
        OShareUploadJob job, SslStream ssl, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_phoneAcceptedSendRequest || _phoneStartedDownload || _stopping)
        {
            return;
        }

        if (!ReferenceEquals(_wsStream, ssl))
        {
            return;
        }

        var messageId = Guid.NewGuid().ToString("N")[..16];
        _bigMessages[messageId] = job.ToTaskInfoJson();
        var wrapper = JsonSerializer.Serialize(new
        {
            taskId = job.TaskId,
            isMessageSend = "true",
            messageId,
        });

        try
        {
            await SendWsTextAsync(ssl, $"action:0:sendRequest?{wrapper}", ct).ConfigureAwait(false);
            _log.Info("Transfer",
                $"手机 3 秒未确认直传，已补发 big-message 包装：taskId={job.TaskId} messageId={messageId}");
        }
        catch (Exception ex)
        {
            _log.Warn("Transfer", $"补发 big-message 包装失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task HandleBigMessageAsync(SslStream ssl, HttpRequest request, CancellationToken ct)
    {
        var query = ParseQuery(request.Query);
        var taskId = query.TryGetValue("taskId", out var t) ? t : string.Empty;
        var messageId = query.TryGetValue("messageId", out var m) ? m : string.Empty;
        var job = _job;
        if (job is null || taskId != job.TaskId)
        {
            _log.Warn("Transfer", $"big-message 拒绝：taskId={LogSensitive.Text(taskId)} 不是当前任务");
            await WriteHttpStatusAsync(ssl, 404, "taskId mismatch", ct).ConfigureAwait(false);
            return;
        }

        var json = messageId.Length > 0 && _bigMessages.TryGetValue(messageId, out var stored)
            ? stored
            : null;

        if (json is null)
        {
            _log.Warn("Transfer", $"big-message 请求未命中：taskId={LogSensitive.Text(taskId)} messageId={LogSensitive.Text(messageId)}");
            await WriteHttpTextAsync(ssl, 200, "OK", "get message failed", "text/plain", ct)
                .ConfigureAwait(false);
            return;
        }

        _log.Info("Transfer", $"big-message 已返回：messageId={LogSensitive.Text(messageId)} bytes={json.Length}");
        await WriteHttpTextAsync(ssl, 200, "OK", json, "application/json", ct).ConfigureAwait(false);
    }

    private void HandleControlText(string text)
    {
        var job = _job;
        if (job is null)
        {
            return;
        }

        // 手机接受任务后会回 ack:0:sendRequest?{"taskId":...}；状态帧 action:id:status?{...}
        var question = text.IndexOf('?');
        var head = question >= 0 ? text[..question] : text;
        var parts = head.Split(':');
        if (parts.Length < 3)
        {
            return;
        }

        var taskType = parts[0];
        var name = parts[2];
        if (taskType.Equals("ack", StringComparison.OrdinalIgnoreCase)
            && name.Equals("sendRequest", StringComparison.OrdinalIgnoreCase))
        {
            _phoneAcceptedSendRequest = true;
            _log.Info("Transfer", $"手机已接受上传请求（taskId={job.TaskId}），等待逐文件 GET /download");
            return;
        }

        if (!taskType.Equals("action", StringComparison.OrdinalIgnoreCase)
            || !name.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            using var json = question >= 0 ? JsonDocument.Parse(text[(question + 1)..]) : null;
            if (json is null)
            {
                return;
            }

            var root = json.RootElement;
            var taskId = root.TryGetProperty("taskId", out var tid) ? tid.GetString() : null;
            var type = root.TryGetProperty("type", out var ty) && ty.TryGetInt32(out var n) ? n : 0;
            var reason = root.TryGetProperty("reason", out var re) ? re.GetString() : string.Empty;
            _log.Info("Transfer", $"手机上传状态：taskId={LogSensitive.Text(taskId)} type={type} reason={LogSensitive.Text(reason)}");

            if (type == 1 && taskId == job.TaskId)
            {
                job.Completion.TrySetResult(true);
            }
            else if (type == 2 && taskId == job.TaskId)
            {
                job.Completion.TrySetException(new InvalidOperationException(
                    $"手机报告上传失败（reason={reason}）"));
            }
            else if (type == 3 && taskId == job.TaskId)
            {
                // 手机主动取消/拒绝：用 OperationCanceledException，让 PC 的
                // TransferManager 落成 Canceled，而不是一条普通 Failed。
                job.Completion.TrySetException(new OperationCanceledException(
                    $"手机拒绝/取消上传（reason={reason}）"));
            }
        }
        catch (JsonException)
        {
            // 手机状态帧不是合法 JSON 时只留原文日志
        }
    }

    // ── HTTPS /download ──────────────────────────────────────────────────────

    private async Task HandleDownloadAsync(SslStream ssl, HttpRequest request, CancellationToken ct)
    {
        if (_stopping)
        {
            await WriteHttpStatusAsync(ssl, 410, "transfer canceled", ct).ConfigureAwait(false);
            return;
        }

        var job = _job;
        if (job is null)
        {
            await WriteHttpStatusAsync(ssl, 404, "No upload job", ct).ConfigureAwait(false);
            return;
        }

        var query = ParseQuery(request.Query);
        var taskId = query.TryGetValue("taskId", out var t) ? t : string.Empty;
        var fileId = query.TryGetValue("fileId", out var f) ? f : string.Empty;
        if (taskId != job.TaskId)
        {
            _log.Warn("Transfer", $"上传下载拒绝：taskId={LogSensitive.Text(taskId)} 不是当前任务");
            await WriteHttpStatusAsync(ssl, 404, "taskId mismatch", ct).ConfigureAwait(false);
            return;
        }

        var file = job.Files.FirstOrDefault(x => x.FileId == fileId);
        if (file is null)
        {
            _log.Warn("Transfer", $"上传下载拒绝：未知 fileId={LogSensitive.Text(fileId)}");
            await WriteHttpStatusAsync(ssl, 404, "fileId not found", ct).ConfigureAwait(false);
            return;
        }

        _phoneStartedDownload = true;

        var info = new FileInfo(file.LocalPath);
        if (!info.Exists)
        {
            _log.Warn("Transfer", $"上传源文件消失：{LogSensitive.Text(file.LocalPath)}");
            await WriteHttpStatusAsync(ssl, 404, "source missing", ct).ConfigureAwait(false);
            return;
        }

        var start = 0L;
        var range = request.Headers.TryGetValue("range", out var r) ? r : string.Empty;
        if (range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = range["bytes=".Length..].Split('-')[0];
            if (long.TryParse(spec, out var parsed) && parsed >= 0 && parsed < info.Length)
            {
                start = parsed;
            }
        }

        var length = info.Length - start;
        var partial = start > 0;
        var header =
            $"HTTP/1.1 {(partial ? "206 Partial Content" : "200 OK")}\r\n" +
            $"Content-Type: {file.MimeType}\r\n" +
            $"Content-Length: {length}\r\n" +
            "nd_zip: false\r\n" +
            "Accept-Ranges: bytes\r\n" +
            (partial ? $"Content-Range: bytes {start}-{info.Length - 1}/{info.Length}\r\n" : string.Empty) +
            "Connection: close\r\n" +
            "\r\n";
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        await ssl.FlushAsync(ct).ConfigureAwait(false);

        _log.Info("Transfer",
            $"手机开始拉取：{LogSensitive.Text(file.Name)}（{length} 字节，offset={start}）");

        await using var stream = new FileStream(
            file.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        if (start > 0)
        {
            stream.Seek(start, SeekOrigin.Begin);
        }

        var buffer = new byte[81920];
        var sent = 0L;
        while (sent < length)
        {
            var want = (int)Math.Min(buffer.Length, length - sent);
            var read = await stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                throw new IOException("源文件读取提前结束");
            }

            await ssl.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            sent += read;
            file.SentBytes += read;
        }

        await ssl.FlushAsync(ct).ConfigureAwait(false);
        _log.Info("Transfer", $"手机拉取完成：{LogSensitive.Text(file.Name)}（本次 {sent} 字节）");

        if (file.SentBytes >= file.Size || length >= file.Size)
        {
            job.ReportFileCompleted(file);
        }
    }

    // ── HTTP 小工具 ──────────────────────────────────────────────────────────

    private sealed class HttpRequest
    {
        public string Method { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public string Query { get; init; } = string.Empty;
        public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        public bool IsWebSocket =>
            Headers.TryGetValue("upgrade", out var u) && u.Contains("websocket", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<HttpRequest> ReadHttpRequestAsync(Stream stream, CancellationToken ct)
    {
        var builder = new StringBuilder();
        var one = new byte[1];
        while (builder.Length <= 64 * 1024)
        {
            var read = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                throw new IOException("HTTP 请求头读取时连接关闭");
            }

            builder.Append((char)one[0]);
            if (builder.Length >= 4
                && builder[builder.Length - 4] == '\r'
                && builder[builder.Length - 3] == '\n'
                && builder[builder.Length - 2] == '\r'
                && builder[builder.Length - 1] == '\n')
            {
                break;
            }
        }

        var lines = builder.ToString().Split("\r\n");
        var first = lines[0].Split(' ');
        var method = first.Length > 0 ? first[0] : string.Empty;
        var target = first.Length > 1 ? first[1] : "/";
        var path = target;
        var query = string.Empty;
        var q = target.IndexOf('?');
        if (q >= 0)
        {
            path = target[..q];
            query = target[(q + 1)..];
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        return new HttpRequest { Method = method, Path = path, Query = query, Headers = headers };
    }

    private static async Task WriteHttpStatusAsync(
        Stream stream, int code, string reason, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(reason);
        var header =
            $"HTTP/1.1 {code} {reason}\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n" +
            "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteHttpTextAsync(
        Stream stream, int code, string reason, string bodyText, string contentType, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(bodyText);
        var header =
            $"HTTP/1.1 {code} {reason}\r\n" +
            $"Content-Type: {contentType}; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n" +
            "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq < 0)
            {
                result[Uri.UnescapeDataString(pair)] = string.Empty;
            }
            else
            {
                result[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        return result;
    }

    private sealed class WsFrame
    {
        public int Opcode { get; init; }
        public byte[] Payload { get; init; } = Array.Empty<byte>();
    }

    private static async Task<WsFrame?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = await ReadExactAsync(stream, 2, ct).ConfigureAwait(false);
        if (header is null)
        {
            return null;
        }

        var opcode = header[0] & 0x0F;
        var masked = (header[1] & 0x80) != 0;
        var length = (long)(header[1] & 0x7F);
        if (length == 126)
        {
            var ext = await ReadExactAsync(stream, 2, ct).ConfigureAwait(false)
                      ?? throw new IOException("WS 长度读取失败");
            length = (ext[0] << 8) | ext[1];
        }
        else if (length == 127)
        {
            var ext = await ReadExactAsync(stream, 8, ct).ConfigureAwait(false)
                      ?? throw new IOException("WS 长度读取失败");
            length = 0;
            foreach (var b in ext)
            {
                length = (length << 8) | b;
            }
        }

        if (length > 16 * 1024 * 1024)
        {
            throw new IOException($"WS 帧过大：{length}");
        }

        var mask = masked
            ? await ReadExactAsync(stream, 4, ct).ConfigureAwait(false)
              ?? throw new IOException("WS mask 读取失败")
            : Array.Empty<byte>();
        var payload = length == 0
            ? Array.Empty<byte>()
            : await ReadExactAsync(stream, (int)length, ct).ConfigureAwait(false)
              ?? throw new IOException("WS payload 读取失败");

        if (masked)
        {
            for (var i = 0; i < payload.Length; i++)
            {
                payload[i] ^= mask[i % 4];
            }
        }

        return new WsFrame { Opcode = opcode, Payload = payload };
    }

    private static async Task<byte[]?> ReadExactAsync(Stream stream, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                return offset == 0 ? null : throw new IOException("WS 读取提前结束");
            }

            offset += read;
        }

        return buffer;
    }

    private static Task WriteTextFrameAsync(Stream stream, string text, CancellationToken ct)
        => WriteFrameAsync(stream, 0x1, Encoding.UTF8.GetBytes(text), ct);

    private static async Task WriteFrameAsync(
        Stream stream, int opcode, byte[] payload, CancellationToken ct)
    {
        var header = new List<byte> { (byte)(0x80 | opcode) };
        if (payload.Length < 126)
        {
            header.Add((byte)payload.Length);
        }
        else if (payload.Length <= ushort.MaxValue)
        {
            header.Add(126);
            header.Add((byte)(payload.Length >> 8));
            header.Add((byte)(payload.Length & 0xFF));
        }
        else
        {
            header.Add(127);
            for (var shift = 56; shift >= 0; shift -= 8)
            {
                header.Add((byte)((long)payload.Length >> shift));
            }
        }

        await stream.WriteAsync(header.ToArray(), ct).ConfigureAwait(false);
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string Shorten(string text)
        => text.Length <= 300 ? text : text[..300] + "…";

    private static readonly Lazy<X509Certificate2> Certificate = new(CreateServerCertificate);

    private static X509Certificate2 CreateServerCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=OConnect", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(5));
        return X509CertificateLoader.LoadPkcs12(
            certificate.Export(X509ContentType.Pfx),
            password: null,
            keyStorageFlags: X509KeyStorageFlags.Exportable,
            loaderLimits: null);
    }

    public async ValueTask DisposeAsync()
    {
        // 先断正在跑的文件连接：只关监听器 / 只取消 accept 不会结束已经建立的 /download。
        _stopping = true;
        _bigMessages.Clear();
        CloseDownloadStreams();
        var ws = _wsStream;
        _wsStream = null;
        if (ws is not null)
        {
            try
            {
                ws.Dispose();
            }
            catch
            {
                // 忽略
            }
        }

        _lifetime.Cancel();
        try
        {
            _listener.Stop();
        }
        catch
        {
            // 忽略
        }

        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch
        {
            // 忽略
        }

        _lifetime.Dispose();
        _log.Info("Transfer", $"OShare 上传服务端已关闭（port={_port}）");
    }
}
