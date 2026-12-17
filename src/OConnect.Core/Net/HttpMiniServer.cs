using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace OConnect.Core.Net;

/// <summary>
/// 一次 HTTP 请求的上下文。处理器通过它读取请求信息，并写回唯一的响应。
/// 每个连接只处理一个请求；响应写完后连接会关闭。
/// </summary>
public sealed class HttpRequestContext
{
    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = "video/mp4",
        [".mkv"] = "video/x-matroska",
        [".mov"] = "video/quicktime",
        [".webm"] = "video/webm",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml",
        [".pdf"] = "application/pdf",
        [".txt"] = "text/plain; charset=utf-8",
        [".md"] = "text/markdown; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".zip"] = "application/zip",
        [".rar"] = "application/vnd.rar",
        [".7z"] = "application/x-7z-compressed",
        [".apk"] = "application/vnd.android.package-archive",
        [".mp3"] = "audio/mpeg",
        [".flac"] = "audio/flac",
        [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg",
        [".m4a"] = "audio/mp4",
        [".opus"] = "audio/opus",
        [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".csv"] = "text/csv; charset=utf-8",
        [".bin"] = "application/octet-stream",
        [".iso"] = "application/x-iso9660-image",
        [".amr"] = "audio/amr",
        [".aac"] = "audio/aac"
    };

    private readonly Stream _output;
    private readonly string _serverName;
    private readonly bool _isHeadRequest;
    private int _responseStarted;

    internal HttpRequestContext(
        Stream output,
        string serverName,
        string remoteAddress,
        string method,
        string path,
        string rawQuery,
        Dictionary<string, string> query,
        Dictionary<string, string> headers,
        long contentLength,
        Stream body,
        string? range)
    {
        _output = output;
        _serverName = serverName;
        _isHeadRequest = string.Equals(method, "HEAD", StringComparison.Ordinal);

        Method = method;
        Path = path;
        RawQuery = rawQuery;
        Query = query;
        Headers = headers;
        ContentLength = contentLength;
        Body = body;
        Range = range;
        RemoteAddress = remoteAddress;
    }

    /// <summary>请求方法，已转换为大写。</summary>
    public string Method { get; internal set; } = string.Empty;

    /// <summary>已 URL 解码的路径，不包含查询字符串。</summary>
    public string Path { get; internal set; } = string.Empty;

    /// <summary>原始查询字符串，不包含 '?'。</summary>
    public string RawQuery { get; internal set; } = string.Empty;

    /// <summary>已 URL 解码的查询参数，键大小写不敏感。同名参数以最后一个为准。</summary>
    public IReadOnlyDictionary<string, string> Query { get; }

    /// <summary>请求头，键为小写。同名普通头以最后一行为准；Content-Length 冲突会被拒绝。</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>请求体长度；-1 表示没有 Content-Length 或长度未知。</summary>
    public long ContentLength { get; internal set; }

    /// <summary>请求体流。没有请求体时为 <see cref="Stream.Null"/>；有长度时最多只能读到 ContentLength 字节。</summary>
    public Stream Body { get; internal set; } = Stream.Null;

    /// <summary>Range 请求头原文；没有该头时为 null。</summary>
    public string? Range { get; internal set; }

    /// <summary>客户端 IP 地址，无法获取时为 "unknown"。</summary>
    public string RemoteAddress { get; internal set; } = "unknown";

    /// <summary>响应头是否已经开始写出。开始后不能再写第二个响应。</summary>
    public bool ResponseStarted => Volatile.Read(ref _responseStarted) != 0;

    /// <summary>用 System.Text.Json 序列化为 JSON 并写出，Content-Type 为 application/json; charset=utf-8。</summary>
    public void WriteJson(int statusCode, object? value)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(value);
        WriteBytesCore(statusCode, "application/json; charset=utf-8", payload);
    }

    /// <summary>写出 UTF-8 文本响应。</summary>
    public void WriteText(int statusCode, string text, string contentType = "text/plain; charset=utf-8")
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        if (contentType is null)
        {
            throw new ArgumentNullException(nameof(contentType));
        }

        WriteBytesCore(statusCode, contentType, HttpWire.Utf8.GetBytes(text));
    }

    /// <summary>写出 HTML 响应（text/html; charset=utf-8）。</summary>
    public void WriteHtml(int statusCode, string html)
    {
        WriteText(statusCode, html, "text/html; charset=utf-8");
    }

    /// <summary>
    /// 写出本地文件，自动处理 MIME、Last-Modified、Content-Disposition 和单区间 Range（206/416）。
    /// 文件不存在时返回 404。
    /// </summary>
    /// <remarks>
    /// 本方法**不负责路径安全校验**。调用方必须自行确认 filePath 位于允许对外暴露的目录内，
    /// 例如使用 Path.GetFullPath 后检查它是否以允许目录的前缀开头，绝不能直接把用户输入传进来。
    /// </remarks>
    /// <param name="filePath">本地文件的绝对路径或相对于当前工作目录的路径。</param>
    /// <param name="download">为 true 时添加 attachment 的 Content-Disposition。</param>
    public void WriteFile(string filePath, bool download = true)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("文件路径不能为空。", nameof(filePath));
        }

        FileStream fileStream;
        try
        {
            // 以共享方式打开，避免正在被其他进程写入时完全无法下载。
            fileStream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            WriteEmpty(404);
            return;
        }
        catch (DirectoryNotFoundException)
        {
            WriteEmpty(404);
            return;
        }

        using (fileStream)
        {
            long totalLength = fileStream.Length;
            long start = 0;
            long end = totalLength - 1;
            bool hasRange = false;

            string? range = Range;
            if (range is not null)
            {
                if (!TryParseByteRange(range, totalLength, out start, out end))
                {
                    WriteRangeNotSatisfiable(totalLength);
                    return;
                }

                hasRange = true;
            }

            long responseLength = hasRange ? end - start + 1 : totalLength;
            int statusCode = hasRange ? 206 : 200;

            string fileName = System.IO.Path.GetFileName(fileStream.Name) ?? string.Empty;
            string extension = System.IO.Path.GetExtension(fileName) ?? string.Empty;
            string mime = "application/octet-stream";
            if (MimeTypes.TryGetValue(extension, out string? knownMime) && !string.IsNullOrEmpty(knownMime))
            {
                mime = knownMime;
            }

            var extraHeaders = new List<(string Name, string Value)>
            {
                ("Accept-Ranges", "bytes"),
                ("Last-Modified", File.GetLastWriteTimeUtc(fileStream.Name).ToString("R", CultureInfo.InvariantCulture))
            };

            if (hasRange)
            {
                extraHeaders.Add((
                    "Content-Range",
                    "bytes " + start.ToString(CultureInfo.InvariantCulture) + "-" +
                    end.ToString(CultureInfo.InvariantCulture) + "/" +
                    totalLength.ToString(CultureInfo.InvariantCulture)));
            }

            if (download)
            {
                // 只使用 RFC 5987 的 filename*，避免非 ASCII 文件名的响应头编码问题。
                extraHeaders.Add((
                    "Content-Disposition",
                    "attachment; filename*=UTF-8''" + Uri.EscapeDataString(fileName)));
            }

            if (start > 0)
            {
                fileStream.Seek(start, SeekOrigin.Begin);
            }

            WriteHeaders(statusCode, mime, responseLength, extraHeaders);

            if (_isHeadRequest || responseLength == 0)
            {
                return;
            }

            CopyExactly(fileStream, responseLength);
        }
    }

    /// <summary>
    /// 写出任意可读流。contentLength 已知时写出 Content-Length 并最多复制这么多字节；
    /// 为 null 时不写 Content-Length、不使用 chunked，复制完成后由连接关闭来标记响应结束。
    /// 本方法不会释放调用方的 stream。
    /// </summary>
    public void WriteStream(int statusCode, Stream stream, string contentType, long? contentLength)
    {
        if (stream is null)
        {
            throw new ArgumentNullException(nameof(stream));
        }

        if (contentType is null)
        {
            throw new ArgumentNullException(nameof(contentType));
        }

        if (contentLength.HasValue && contentLength.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contentLength), "contentLength 不能为负数。");
        }

        WriteHeaders(statusCode, contentType, contentLength, null);

        if (_isHeadRequest)
        {
            return;
        }

        if (contentLength is long knownLength)
        {
            CopyExactly(stream, knownLength);
        }
        else
        {
            // 未知长度且不使用 chunked：依靠 Connection: close 让客户端知道响应结束。
            stream.CopyTo(_output, 81920);
        }
    }

    /// <summary>写出无响应体的状态码。204 不输出 Content-Length，其它状态写 Content-Length: 0。</summary>
    public void WriteEmpty(int statusCode)
    {
        if (statusCode == 204)
        {
            WriteHeaders(statusCode, null, null, null);
            return;
        }

        WriteHeaders(statusCode, null, 0L, null);
    }

    private void WriteBytesCore(int statusCode, string contentType, byte[] payload)
    {
        WriteHeaders(statusCode, contentType, payload.Length, null);

        if (_isHeadRequest || payload.Length == 0)
        {
            return;
        }

        _output.Write(payload, 0, payload.Length);
    }

    private void WriteHeaders(
        int statusCode,
        string? contentType,
        long? contentLength,
        IReadOnlyList<(string Name, string Value)>? extraHeaders)
    {
        if (Interlocked.Exchange(ref _responseStarted, 1) != 0)
        {
            throw new InvalidOperationException("本次请求的响应已经开始，不能重复写出。");
        }

        byte[] headerBlock = HttpWire.BuildHeaderBlock(
            _serverName,
            statusCode,
            contentType,
            contentLength,
            extraHeaders);

        _output.Write(headerBlock, 0, headerBlock.Length);
    }

    private void WriteRangeNotSatisfiable(long totalLength)
    {
        var extraHeaders = new List<(string Name, string Value)>
        {
            ("Content-Range", "bytes */" + totalLength.ToString(CultureInfo.InvariantCulture)),
            ("Accept-Ranges", "bytes")
        };

        WriteHeaders(416, "text/plain; charset=utf-8", 0L, extraHeaders);
    }

    private void CopyExactly(Stream source, long count)
    {
        if (count <= 0)
        {
            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long remaining = count;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = source.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    // 源比声明的长度短：不再补零，直接结束，客户端会因连接关闭而感知响应不完整。
                    break;
                }

                _output.Write(buffer, 0, read);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool TryParseByteRange(string rawRange, long totalLength, out long start, out long end)
    {
        start = 0;
        end = -1;

        if (totalLength <= 0)
        {
            return false;
        }

        string value = rawRange.Trim();
        const string prefix = "bytes=";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string spec = value.Substring(prefix.Length).Trim();
        if (spec.Length == 0 || spec.IndexOf(',') >= 0)
        {
            // 只支持单区间。
            return false;
        }

        int dashIndex = spec.IndexOf('-');
        if (dashIndex < 0 || spec.IndexOf('-', dashIndex + 1) >= 0)
        {
            return false;
        }

        string firstText = spec.Substring(0, dashIndex).Trim();
        string secondText = spec.Substring(dashIndex + 1).Trim();

        if (firstText.Length == 0)
        {
            // bytes=-N：最后 N 个字节。
            if (secondText.Length == 0 ||
                !long.TryParse(secondText, NumberStyles.None, CultureInfo.InvariantCulture, out long suffixLength) ||
                suffixLength <= 0)
            {
                return false;
            }

            start = suffixLength >= totalLength ? 0 : totalLength - suffixLength;
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(firstText, NumberStyles.None, CultureInfo.InvariantCulture, out start) ||
            start < 0 ||
            start >= totalLength)
        {
            return false;
        }

        if (secondText.Length == 0)
        {
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(secondText, NumberStyles.None, CultureInfo.InvariantCulture, out end) ||
            end < start)
        {
            return false;
        }

        if (end >= totalLength)
        {
            end = totalLength - 1;
        }

        return true;
    }
}

/// <summary>
/// 基于 TcpListener 的极简 HTTP/1.1 服务器。
/// 每个连接只处理一个请求，响应后关闭；不依赖 HttpListener，因此不需要 URL ACL 或管理员权限。
/// </summary>
public sealed class HttpMiniServer : IAsyncDisposable
{
    private const int MaxRequestLineBytes = 8 * 1024;
    private const int MaxHeaderLineBytes = 8 * 1024;
    private const int MaxHeaderLines = 100;
    private const int MaxHeaderTotalBytes = 64 * 1024;
    private const int HeaderReadTimeoutSeconds = 15;
    private const int DrainTimeoutSeconds = 2;
    private const int ClientSendTimeoutMilliseconds = 30_000;
    private const int ClientReceiveTimeoutMilliseconds = 30_000;

    private readonly object _stateLock = new();
    private readonly object _clientsLock = new();
    private readonly object _routesLock = new();
    private readonly Dictionary<string, Func<HttpRequestContext, Task>> _routes = new(StringComparer.Ordinal);
    private readonly HashSet<TcpClient> _clients = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _running;

    /// <summary>创建服务器。port 传 0 表示由系统分配端口，Start 后通过 <see cref="Port"/> 读取实际端口。</summary>
    public HttpMiniServer(int port, string serverName = "OConnect")
    {
        if (port < 0 || port > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "端口必须位于 0-65535 之间。");
        }

        if (string.IsNullOrWhiteSpace(serverName))
        {
            serverName = "OConnect";
        }

        Port = port;
        ServerName = HttpWire.SanitizeHeaderValue(serverName.Trim());
    }

    /// <summary>实际监听端口。port 为 0 时，Start 之前该值为 0。</summary>
    public int Port { get; private set; }

    /// <summary>服务器是否正在运行。</summary>
    public bool IsRunning => Volatile.Read(ref _running) != 0;

    /// <summary>响应头中的 Server 值。</summary>
    public string ServerName { get; }

    /// <summary>未匹配到路由时调用的兜底处理器；为 null 时返回 404。</summary>
    public Func<HttpRequestContext, Task>? Fallback { get; set; }

    /// <summary>服务器日志事件。订阅方抛出的异常会被忽略，不影响服务器。</summary>
    public event EventHandler<string>? Log;

    /// <summary>
    /// 注册路由。method 为 "*" 表示任意方法；path 为精确匹配（不区分大小写，不含查询字符串）。
    /// 传入的 path 应当已经 URL 解码；同一路由重复注册时后注册的覆盖先注册的。
    /// </summary>
    public void Map(string method, string path, Func<HttpRequestContext, Task> handler)
    {
        if (string.IsNullOrWhiteSpace(method))
        {
            throw new ArgumentException("HTTP 方法不能为空。", nameof(method));
        }

        if (string.IsNullOrEmpty(path))
        {
            throw new ArgumentException("路由路径不能为空。", nameof(path));
        }

        if (handler is null)
        {
            throw new ArgumentNullException(nameof(handler));
        }

        string normalizedMethod = method.Trim().ToUpperInvariant();
        if (normalizedMethod != "*" && !HttpWire.IsHttpToken(normalizedMethod))
        {
            throw new ArgumentException("HTTP 方法包含非法字符。", nameof(method));
        }

        string key = MakeRouteKey(normalizedMethod, path);
        lock (_routesLock)
        {
            _routes[key] = handler;
        }
    }

    /// <summary>
    /// 绑定 0.0.0.0:Port 并启动后台接收循环。端口被占用或没有权限时抛出
    /// 带中文说明和端口号的 <see cref="InvalidOperationException"/>。
    /// </summary>
    public void Start()
    {
        int requestedPort = Port;

        lock (_stateLock)
        {
            if (_listener is not null)
            {
                throw new InvalidOperationException("HTTP 服务器已经在运行。");
            }

            TcpListener? listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Any, requestedPort);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            catch (Exception ex)
            {
                if (listener is not null)
                {
                    try
                    {
                        listener.Stop();
                    }
                    catch
                    {
                        // 启动失败后的清理异常不再向外传播。
                    }
                }

                throw new InvalidOperationException(
                    $"无法在端口 {requestedPort} 上启动 HTTP 服务器（绑定 0.0.0.0:{requestedPort} 失败）。" +
                    "端口可能已被占用，或当前用户没有监听该端口的权限。",
                    ex);
            }

            TcpListener activeListener = listener!;
            var cts = new CancellationTokenSource();
            _listener = activeListener;
            _cts = cts;
            Volatile.Write(ref _running, 1);
            _acceptLoop = Task.Run(() => AcceptLoopAsync(activeListener, cts.Token));
        }

        RaiseLog($"HTTP 服务器已启动，监听 0.0.0.0:{Port}（实际端口 {Port}）。");
    }

    /// <summary>
    /// 返回所有本机 IPv4 地址对应的 http://ip:port/ 列表，包含 127.0.0.1。
    /// 建议在 Start 之后调用，这样 port=0 时也能得到实际端口。
    /// </summary>
    /// <summary>
    /// 本机可用于对外访问的地址列表。顺序很关键：UI 和"复制地址"都取第一条，
    /// 所以要按"手机最可能连得上"排序——真实 Wi-Fi/有线网卡优先，
    /// VPN/虚拟网卡（WireSock、VMware、Hyper-V、TAP）排到最后。
    /// </summary>
    public IReadOnlyList<string> GetLocalUrls()
    {
        var urls = new List<string>();
        var seenHosts = new HashSet<string>(StringComparer.Ordinal);

        void AddAddress(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork || address.Equals(IPAddress.Any))
            {
                return;
            }

            string host = address.ToString();
            if (seenHosts.Add(host))
            {
                urls.Add($"http://{host}:{Port}/");
            }
        }

        AddAddress(IPAddress.Loopback);

        try
        {
            foreach (var address in RankedLocalAddresses())
            {
                AddAddress(address);
            }
        }
        catch (Exception ex)
        {
            RaiseLog("枚举本机 IPv4 地址失败：" + ex.Message);
        }

        return urls;
    }

    /// <summary>按"对外可达性"给本机 IPv4 地址打分后排序（分越低越优先）。</summary>
    private static IEnumerable<IPAddress> RankedLocalAddresses()
    {
        var ranked = new List<(int Score, IPAddress Address)>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            var properties = nic.GetIPProperties();
            var hasGateway = properties.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));

            var score = nic.NetworkInterfaceType switch
            {
                NetworkInterfaceType.Wireless80211 => 0,
                NetworkInterfaceType.Ethernet => 1,
                _ => 3,
            };

            if (!hasGateway)
            {
                score += 5; // 没有默认网关的网卡（虚拟机宿主网、仅本地链路）排后面
            }

            var descriptor = $"{nic.Name} {nic.Description}".ToLowerInvariant();
            if (descriptor.Contains("vpn") || descriptor.Contains("wiresock") ||
                descriptor.Contains("virtual") || descriptor.Contains("vmware") ||
                descriptor.Contains("hyper-v") || descriptor.Contains("tap") ||
                descriptor.Contains("wintun") || descriptor.Contains("loopback"))
            {
                score += 100; // 虚拟/VPN 网卡基本不会是手机能访问到的那个
            }

            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                if (IPAddress.IsLoopback(unicast.Address) ||
                    unicast.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                {
                    continue;
                }

                ranked.Add((score, unicast.Address));
            }
        }

        if (ranked.Count == 0)
        {
            // 拿不到网卡信息时退回 DNS 解析
            foreach (var address in Dns.GetHostAddresses(Dns.GetHostName()))
            {
                if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                {
                    ranked.Add((50, address));
                }
            }
        }

        return ranked.OrderBy(x => x.Score).Select(x => x.Address);
    }

    /// <summary>停止监听并关闭所有活动连接。重复调用是安全的。</summary>
    public async Task StopAsync()
    {
        TcpListener listener;
        CancellationTokenSource? cts;
        Task? acceptLoop;
        TcpClient[] clients;
        int stoppedPort;

        lock (_stateLock)
        {
            if (_listener is null)
            {
                return;
            }

            listener = _listener!;
            cts = _cts;
            acceptLoop = _acceptLoop;
            stoppedPort = Port;

            _listener = null;
            _cts = null;
            _acceptLoop = null;
            Volatile.Write(ref _running, 0);

            lock (_clientsLock)
            {
                clients = new TcpClient[_clients.Count];
                _clients.CopyTo(clients);
                _clients.Clear();
            }
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 另一个停止流程已经释放，忽略。
        }

        try
        {
            listener.Stop();
        }
        catch (Exception ex)
        {
            RaiseLog("停止 TCP 监听时发生异常：" + ex.Message);
        }

        foreach (TcpClient client in clients)
        {
            try
            {
                client.Dispose();
            }
            catch
            {
                // 关闭单个客户端失败不影响其它客户端。
            }
        }

        if (acceptLoop is not null)
        {
            try
            {
                await acceptLoop.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RaiseLog("等待接收循环退出时发生异常：" + ex.Message);
            }
        }

        cts?.Dispose();
        RaiseLog($"HTTP 服务器已停止（端口 {stoppedPort}）。");
    }

    /// <summary>释放服务器。等价于等待 <see cref="StopAsync"/> 完成。</summary>
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private static string MakeRouteKey(string method, string path)
    {
        return method + " " + path.ToLowerInvariant();
    }

    private Func<HttpRequestContext, Task>? ResolveHandler(string method, string path)
    {
        string pathKey = path.ToLowerInvariant();
        lock (_routesLock)
        {
            if (_routes.TryGetValue(method + " " + pathKey, out Func<HttpRequestContext, Task>? handler))
            {
                return handler;
            }

            if (_routes.TryGetValue("* " + pathKey, out handler))
            {
                return handler;
            }
        }

        return null;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException ex)
            {
                RaiseLog("接受 TCP 连接失败：" + ex.Message);
                continue;
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                RaiseLog("接受 TCP 连接时发生异常，接收循环退出：" + ex.Message);
                break;
            }

            bool registered = false;
            lock (_clientsLock)
            {
                if (Volatile.Read(ref _running) != 0)
                {
                    _clients.Add(client);
                    registered = true;
                }
            }

            if (!registered)
            {
                try
                {
                    client.Dispose();
                }
                catch
                {
                    // 服务器正在停止，忽略关闭异常。
                }

                break;
            }

            // 每个连接独立运行，异常在 HandleClientAsync 内部消化，不阻塞接收循环。
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        string remoteAddress = "unknown";

        try
        {
            using (client)
            {
                remoteAddress = GetRemoteAddress(client);
                client.NoDelay = true;
                client.SendTimeout = ClientSendTimeoutMilliseconds;
                client.ReceiveTimeout = ClientReceiveTimeoutMilliseconds;

                using NetworkStream stream = client.GetStream();
                var reader = new ConnectionReader(stream);
                HttpRequestContext? context = null;
                bool requestParsed = false;

                try
                {
                    HttpRequestContext parsedContext = null!;
                    using (var headerTimeout = new CancellationTokenSource(
                               TimeSpan.FromSeconds(HeaderReadTimeoutSeconds)))
                    {
                        string? requestLine = await reader
                            .ReadLineAsync(MaxRequestLineBytes, headerTimeout.Token)
                            .ConfigureAwait(false);

                        if (string.IsNullOrEmpty(requestLine))
                        {
                            // 客户端连上后直接关闭，属于正常探测，不写响应。
                            return;
                        }

                        parsedContext = await ReadRequestAsync(
                                reader,
                                stream,
                                remoteAddress,
                                requestLine,
                                headerTimeout.Token)
                            .ConfigureAwait(false);
                    }

                    context = parsedContext;
                    requestParsed = true;
                    await DispatchRequestAsync(parsedContext).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!requestParsed)
                {
                    RaiseLog($"{remoteAddress} 读取请求超时。");
                    TryWriteErrorResponse(stream, null, 408, "Request Timeout");
                }
                catch (HttpProtocolException ex)
                {
                    RaiseLog($"{remoteAddress} 请求不合法（{ex.StatusCode}）：{ex.Message}");
                    TryWriteErrorResponse(stream, context, ex.StatusCode, ex.Message);
                }
                catch (Exception ex)
                {
                    RaiseLog($"{remoteAddress} 处理请求时发生异常：{ex}");
                    TryWriteErrorResponse(stream, context, 500, "Internal Server Error");
                }
                finally
                {
                    if (context is not null)
                    {
                        if (context.Body is LimitedReadStream limitedBody)
                        {
                            await DrainRequestBodyAsync(limitedBody).ConfigureAwait(false);
                        }

                        try
                        {
                            context.Body.Dispose();
                        }
                        catch
                        {
                            // 请求体流的释放失败不影响连接关闭。
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            RaiseLog($"{remoteAddress} 连接处理异常：{ex.Message}");
        }
        finally
        {
            lock (_clientsLock)
            {
                _clients.Remove(client);
            }
        }
    }

    private async Task DispatchRequestAsync(HttpRequestContext context)
    {
        // OPTIONS 统一直接回 204，便于局域网页面跨域预检。
        if (string.Equals(context.Method, "OPTIONS", StringComparison.Ordinal))
        {
            context.WriteEmpty(204);
            return;
        }

        Func<HttpRequestContext, Task>? handler = ResolveHandler(context.Method, context.Path);
        if (handler is not null)
        {
            await handler(context).ConfigureAwait(false);
            return;
        }

        if (Fallback is { } fallback)
        {
            await fallback(context).ConfigureAwait(false);
            return;
        }

        context.WriteEmpty(404);
    }

    private async Task<HttpRequestContext> ReadRequestAsync(
        ConnectionReader reader,
        Stream output,
        string remoteAddress,
        string requestLine,
        CancellationToken cancellationToken)
    {
        string[] parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3)
        {
            throw new HttpProtocolException(400, "请求行格式不正确。");
        }

        string method = parts[0].ToUpperInvariant();
        if (!HttpWire.IsHttpToken(method) || method.Length > 32)
        {
            throw new HttpProtocolException(400, "HTTP 方法不合法。");
        }

        string version = parts[2];
        if (!string.Equals(version, "HTTP/1.1", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(version, "HTTP/1.0", StringComparison.OrdinalIgnoreCase))
        {
            throw new HttpProtocolException(505, "仅支持 HTTP/1.0 和 HTTP/1.1。");
        }

        string target = StripAbsoluteUri(parts[1]);
        if (target.Length == 0)
        {
            throw new HttpProtocolException(400, "请求目标不能为空。");
        }

        int queryIndex = target.IndexOf('?');
        string rawPath = queryIndex >= 0 ? target.Substring(0, queryIndex) : target;
        string rawQuery = queryIndex >= 0 ? target.Substring(queryIndex + 1) : string.Empty;
        if (rawPath.Length == 0)
        {
            rawPath = "/";
        }

        string path = UrlDecode(rawPath, plusAsSpace: false);
        Dictionary<string, string> query = ParseQuery(rawQuery);

        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        int headerLines = 0;
        int headerBytes = 0;

        while (true)
        {
            string? line = await reader.ReadLineAsync(MaxHeaderLineBytes, cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                throw new HttpProtocolException(400, "请求头不完整，连接已关闭。");
            }

            if (line.Length == 0)
            {
                break;
            }

            headerLines++;
            if (headerLines > MaxHeaderLines)
            {
                throw new HttpProtocolException(431, "请求头字段过多。");
            }

            headerBytes += line.Length + 2;
            if (headerBytes > MaxHeaderTotalBytes)
            {
                throw new HttpProtocolException(431, "请求头总长度过大。");
            }

            if (line[0] == ' ' || line[0] == '\t')
            {
                // 不支持 obs-fold 续行，避免解析歧义。
                throw new HttpProtocolException(400, "不支持折行的请求头。");
            }

            int colonIndex = line.IndexOf(':');
            if (colonIndex <= 0)
            {
                throw new HttpProtocolException(400, "请求头缺少名称或冒号。");
            }

            string name = line.Substring(0, colonIndex).Trim();
            string value = line.Substring(colonIndex + 1).Trim(' ', '\t');
            if (!HttpWire.IsHttpToken(name))
            {
                throw new HttpProtocolException(400, "请求头名称不合法。");
            }

            string lowerName = name.ToLowerInvariant();

            if (lowerName == "content-length" &&
                headers.TryGetValue(lowerName, out string? existingLength) &&
                !string.Equals(existingLength, value, StringComparison.Ordinal))
            {
                throw new HttpProtocolException(400, "Content-Length 头冲突。");
            }

            // 普通同名头以最后一行为准；Content-Length 已在上方拒绝冲突值。
            headers[lowerName] = value;
        }

        long contentLength = -1;
        if (headers.TryGetValue("content-length", out string? contentLengthText))
        {
            if (!long.TryParse(
                    contentLengthText,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out contentLength) ||
                contentLength < 0)
            {
                throw new HttpProtocolException(400, "Content-Length 不是合法的非负整数。");
            }
        }

        if (headers.TryGetValue("transfer-encoding", out string? transferEncoding) &&
            !string.IsNullOrWhiteSpace(transferEncoding) &&
            !string.Equals(transferEncoding.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
        {
            // 明确选择：不支持 chunked 请求体，返回 411 要求调用方改用 Content-Length。
            throw new HttpProtocolException(411, "本服务器不支持 Transfer-Encoding: chunked，请使用 Content-Length。");
        }

        headers.TryGetValue("range", out string? rangeHeader);

        Stream body = contentLength > 0
            ? new LimitedReadStream(reader, contentLength)
            : Stream.Null;

        return new HttpRequestContext(
            output,
            ServerName,
            remoteAddress,
            method,
            path,
            rawQuery,
            query,
            headers,
            contentLength,
            body,
            rangeHeader);
    }

    private static string StripAbsoluteUri(string target)
    {
        if (!target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return target;
        }

        int schemeIndex = target.IndexOf("://", StringComparison.Ordinal);
        int authorityStart = schemeIndex + 3;
        int slashIndex = target.IndexOf('/', authorityStart);
        int questionIndex = target.IndexOf('?', authorityStart);

        if (slashIndex < 0)
        {
            return questionIndex >= 0 ? "/" + target.Substring(questionIndex) : "/";
        }

        if (questionIndex >= 0 && questionIndex < slashIndex)
        {
            return "/" + target.Substring(questionIndex);
        }

        return target.Substring(slashIndex);
    }

    private static Dictionary<string, string> ParseQuery(string rawQuery)
    {
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (rawQuery.Length == 0)
        {
            return query;
        }

        foreach (string pair in rawQuery.Split('&'))
        {
            if (pair.Length == 0)
            {
                continue;
            }

            int equalsIndex = pair.IndexOf('=');
            string rawKey = equalsIndex >= 0 ? pair.Substring(0, equalsIndex) : pair;
            string rawValue = equalsIndex >= 0 ? pair.Substring(equalsIndex + 1) : string.Empty;

            string key = UrlDecode(rawKey, plusAsSpace: true);
            if (key.Length == 0)
            {
                continue;
            }

            // 同名参数以最后一个为准。
            query[key] = UrlDecode(rawValue, plusAsSpace: true);
        }

        return query;
    }

    private static string UrlDecode(string value, bool plusAsSpace)
    {
        if (plusAsSpace)
        {
            value = value.Replace('+', ' ');
        }

        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            throw new HttpProtocolException(400, "URL 编码不合法。");
        }
    }

    private void TryWriteErrorResponse(Stream output, HttpRequestContext? context, int statusCode, string message)
    {
        if (context is not null && context.ResponseStarted)
        {
            return;
        }

        try
        {
            if (context is null)
            {
                HttpWire.WriteError(output, ServerName, statusCode, message);
            }
            else
            {
                context.WriteText(statusCode, message);
            }
        }
        catch (Exception ex)
        {
            RaiseLog("写出错误响应失败：" + ex.Message);
        }
    }

    private static async Task DrainRequestBodyAsync(LimitedReadStream body)
    {
        if (body.Remaining <= 0)
        {
            return;
        }

        // 请求体可能很大或客户端很慢；这里只做短暂尽力丢弃，剩余部分随 Connection: close 关闭丢弃。
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(DrainTimeoutSeconds));
        try
        {
            await body.DrainAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // 丢弃请求体失败无需影响已经写出的响应，连接即将关闭。
        }
    }

    private static string GetRemoteAddress(TcpClient client)
    {
        try
        {
            return client.Client.RemoteEndPoint is IPEndPoint endpoint
                ? endpoint.Address.ToString()
                : "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    private void RaiseLog(string message)
    {
        try
        {
            Log?.Invoke(this, message);
        }
        catch
        {
            // 日志订阅方异常不能影响服务器。
        }
    }

    /// <summary>带缓冲的请求读取器；保证行读取不会越过请求头边界。</summary>
    private sealed class ConnectionReader
    {
        private readonly NetworkStream _stream;
        private readonly byte[] _buffer = new byte[8192];
        private int _position;
        private int _length;

        public ConnectionReader(NetworkStream stream)
        {
            _stream = stream;
        }

        public int Read(Span<byte> destination)
        {
            if (destination.Length == 0)
            {
                return 0;
            }

            if (_position < _length)
            {
                int count = Math.Min(_length - _position, destination.Length);
                _buffer.AsSpan(_position, count).CopyTo(destination);
                _position += count;
                return count;
            }

            return _stream.Read(destination);
        }

        public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken)
        {
            if (destination.Length == 0)
            {
                return 0;
            }

            if (_position < _length)
            {
                int count = Math.Min(_length - _position, destination.Length);
                _buffer.AsMemory(_position, count).CopyTo(destination);
                _position += count;
                return count;
            }

            return await _stream.ReadAsync(destination, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<string?> ReadLineAsync(int maxBytes, CancellationToken cancellationToken)
        {
            byte[] lineBuffer = new byte[Math.Min(256, maxBytes)];
            int count = 0;

            while (true)
            {
                int value = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
                if (value < 0)
                {
                    if (count == 0)
                    {
                        return null;
                    }

                    throw new HttpProtocolException(400, "连接在请求头结束前关闭。");
                }

                if (value == '\n')
                {
                    if (count > 0 && lineBuffer[count - 1] == '\r')
                    {
                        count--;
                    }

                    return HttpWire.Utf8.GetString(lineBuffer, 0, count);
                }

                if (count >= maxBytes)
                {
                    throw new HttpProtocolException(431, "请求行或请求头单行过长。");
                }

                if (count == lineBuffer.Length)
                {
                    Array.Resize(ref lineBuffer, Math.Min(maxBytes, lineBuffer.Length * 2));
                }

                lineBuffer[count] = (byte)value;
                count++;
            }
        }

        private async ValueTask<int> ReadByteAsync(CancellationToken cancellationToken)
        {
            if (_position >= _length)
            {
                _length = await _stream
                    .ReadAsync(_buffer.AsMemory(0, _buffer.Length), cancellationToken)
                    .ConfigureAwait(false);
                _position = 0;

                if (_length == 0)
                {
                    return -1;
                }
            }

            return _buffer[_position++];
        }
    }

    /// <summary>限制读取长度的只读请求体流，不会读到下一个请求的数据。</summary>
    private sealed class LimitedReadStream : Stream
    {
        private readonly ConnectionReader _reader;
        private long _remaining;

        public LimitedReadStream(ConnectionReader reader, long length)
        {
            _reader = reader;
            _remaining = length;
        }

        public long Remaining => _remaining;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException("网络请求体不支持 Length。");

        public override long Position
        {
            get => throw new NotSupportedException("网络请求体不支持 Position。");
            set => throw new NotSupportedException("网络请求体不支持 Position。");
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            if (_remaining <= 0 || buffer.Length == 0)
            {
                return 0;
            }

            int max = (int)Math.Min(buffer.Length, _remaining);
            int read = _reader.Read(buffer.Slice(0, max));
            if (read > 0)
            {
                _remaining -= read;
            }

            return read;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0 || buffer.Length == 0)
            {
                return ValueTask.FromResult(0);
            }

            int max = (int)Math.Min(buffer.Length, _remaining);
            return ReadCoreAsync(buffer.Slice(0, max), cancellationToken);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public async Task DrainAsync(CancellationToken cancellationToken)
        {
            if (_remaining <= 0)
            {
                return;
            }

            byte[] buffer = new byte[8192];
            while (_remaining > 0)
            {
                int max = (int)Math.Min(buffer.Length, _remaining);
                int read = await _reader
                    .ReadAsync(buffer.AsMemory(0, max), cancellationToken)
                    .ConfigureAwait(false);

                if (read <= 0)
                {
                    return;
                }

                _remaining -= read;
            }
        }

        private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            int read = await _reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0)
            {
                _remaining -= read;
            }

            return read;
        }
    }
}

/// <summary>HTTP 协议解析错误，携带应返回给客户端的状态码。</summary>
internal sealed class HttpProtocolException : Exception
{
    public HttpProtocolException(int statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

/// <summary>HTTP 响应头与小型协议的公共工具。</summary>
internal static class HttpWire
{
    public static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static string SanitizeHeaderValue(string value)
    {
        return value.Replace('\r', ' ').Replace('\n', ' ');
    }

    public static bool IsHttpToken(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        const string separators = "()<>@,;:\\\"/[]?={} \t";
        foreach (char c in value)
        {
            if (c <= 32 || c >= 127)
            {
                return false;
            }

            if (separators.IndexOf(c) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    public static byte[] BuildHeaderBlock(
        string serverName,
        int statusCode,
        string? contentType,
        long? contentLength,
        IReadOnlyList<(string Name, string Value)>? extraHeaders)
    {
        var builder = new StringBuilder(256);
        builder.Append("HTTP/1.1 ")
            .Append(statusCode.ToString(CultureInfo.InvariantCulture))
            .Append(' ')
            .Append(ReasonPhrase(statusCode))
            .Append("\r\n");

        AppendHeader(builder, "Server", serverName);
        AppendHeader(builder, "Access-Control-Allow-Origin", "*");
        AppendHeader(builder, "Access-Control-Allow-Headers", "*");
        AppendHeader(builder, "Access-Control-Allow-Methods", "GET,POST,PUT,DELETE,OPTIONS");
        AppendHeader(builder, "Connection", "close");

        if (!string.IsNullOrEmpty(contentType))
        {
            AppendHeader(builder, "Content-Type", contentType);
        }

        if (contentLength.HasValue)
        {
            builder.Append("Content-Length: ")
                .Append(contentLength.Value.ToString(CultureInfo.InvariantCulture))
                .Append("\r\n");
        }

        if (extraHeaders is not null)
        {
            foreach (var header in extraHeaders)
            {
                if (string.IsNullOrWhiteSpace(header.Name))
                {
                    continue;
                }

                AppendHeader(builder, header.Name, header.Value);
            }
        }

        builder.Append("\r\n");
        return Utf8.GetBytes(builder.ToString());
    }

    public static void WriteError(Stream output, string serverName, int statusCode, string message)
    {
        byte[] body = Utf8.GetBytes(message);
        byte[] header = BuildHeaderBlock(
            serverName,
            statusCode,
            "text/plain; charset=utf-8",
            body.Length,
            null);

        output.Write(header, 0, header.Length);
        output.Write(body, 0, body.Length);
    }

    public static string ReasonPhrase(int statusCode)
    {
        return statusCode switch
        {
            200 => "OK",
            201 => "Created",
            202 => "Accepted",
            204 => "No Content",
            206 => "Partial Content",
            301 => "Moved Permanently",
            302 => "Found",
            304 => "Not Modified",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            408 => "Request Timeout",
            409 => "Conflict",
            411 => "Length Required",
            412 => "Precondition Failed",
            413 => "Payload Too Large",
            414 => "URI Too Long",
            415 => "Unsupported Media Type",
            416 => "Range Not Satisfiable",
            429 => "Too Many Requests",
            431 => "Request Header Fields Too Large",
            500 => "Internal Server Error",
            501 => "Not Implemented",
            503 => "Service Unavailable",
            505 => "HTTP Version Not Supported",
            _ => "Unknown"
        };
    }

    private static void AppendHeader(StringBuilder builder, string name, string value)
    {
        builder.Append(name)
            .Append(": ")
            .Append(SanitizeHeaderValue(value))
            .Append("\r\n");
    }
}
