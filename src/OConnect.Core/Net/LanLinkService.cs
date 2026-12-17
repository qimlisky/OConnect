using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using OConnect.Core.Infrastructure;
using OConnect.Core.Models;

namespace OConnect.Core.Net;

/// <summary>
/// 局域网通道：一个极小的 HTTP 服务（手机浏览器 / 另一个 OConnect 实例都能访问）+
/// 一组对端调用客户端。**完全不访问任何云服务**，只在本机网卡上监听。
///
/// 协议（与 SPEC 06 的 “自研局域网通道” 一致，均为明文 HTTP + JSON）：
///   GET  /                      内置中文网页（浏览/上传/剪贴板）
///   GET  /api/info              设备信息
///   GET  /api/files?path=       目录列表
///   GET  /api/download?path=    下载文件（支持 Range）
///   POST /api/upload?path=&name= 上传（Body 为文件原始字节）
///   GET  /api/clipboard         读取对端剪贴板
///   POST /api/clipboard         写入对端剪贴板
///   GET  /api/notifications     读取对端通知列表
///   POST /api/notification      推送一条通知
/// </summary>
public sealed class LanLinkService : IAsyncDisposable
{
    /// <summary>
    /// 局域网 HTTP 功能总开关。当前为 <c>false</c>：该端口没有账号口令校验，
    /// 暂时整体停用（不监听任何端口），设置里的开关也被禁用；改回 <c>true</c> 才恢复。
    /// 手机绑定、投屏、文件传输、剪贴板/通知同步走 Onet/DataBus/ODMF，不受影响。
    /// </summary>
    public const bool FeatureEnabled = false;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private readonly LogService _log;
    private readonly SettingsService _settings;
    private readonly NotificationCenter _notifications;
    private readonly Func<NotificationItem, bool>? _noticeFilter;
    private readonly HttpClient _http;

    private HttpMiniServer? _server;
    private string _clipboardText = string.Empty;
    private DateTimeOffset _clipboardUpdatedAt = DateTimeOffset.MinValue;

    /// <summary>
    /// <paramref name="noticeFilter"/> 是通知上屏前的闸门（按应用静音 + 「提醒过就不再提醒」），
    /// 由 App 层注入 —— 这样局域网 HTTP 这条老路径和 DataBus 那条走完全相同的规则。
    /// 返回 false = 这条通知丢弃（HTTP 仍然回 ok，避免对端重试）。
    /// </summary>
    public LanLinkService(
        LogService log,
        SettingsService settings,
        NotificationCenter notifications,
        Func<NotificationItem, bool>? noticeFilter = null)
    {
        _log = log;
        _settings = settings;
        _notifications = notifications;
        _noticeFilter = noticeFilter;

        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        _http.DefaultRequestHeaders.Add("User-Agent", "OConnect-WinUI/1.0");
    }

    /// <summary>收到对端推来的剪贴板内容（对端调用 POST /api/clipboard 时触发）。</summary>
    public event EventHandler<string>? ClipboardReceived;

    public int Port => _server?.Port ?? _settings.Current.LanPort;

    public bool IsRunning => _server?.IsRunning ?? false;

    public string CurrentClipboard => _clipboardText;

    /// <summary>本机对外可访问的地址列表（多网卡时有多条）。</summary>
    public IReadOnlyList<string> GetAccessUrls()
    {
        return _server?.GetLocalUrls() ?? Array.Empty<string>();
    }

    /// <summary>首选的对外地址（跳过 127.0.0.1），用于 UI 展示/复制给手机。</summary>
    public string PrimaryUrl
    {
        get
        {
            var urls = GetAccessUrls();
            foreach (var url in urls)
            {
                if (!url.Contains("127.0.0.1", StringComparison.Ordinal))
                {
                    return url;
                }
            }

            return urls.Count > 0 ? urls[0] : $"http://127.0.0.1:{Port}/";
        }
    }

    public void Start()
    {
        if (_server is { IsRunning: true })
        {
            return;
        }

        // 兜底：功能总开关关闭或未在设置里显式允许时绝不监听（端口无账号口令校验）。
        if (!FeatureEnabled)
        {
            _log.Info("LanLink", "局域网 HTTP 功能已停用（总开关关闭），不启动 HTTP 服务");
            return;
        }

        if (!_settings.Current.AllowLanAccess)
        {
            _log.Info("LanLink", "未开启局域网访问，不启动 HTTP 服务");
            return;
        }

        var port = _settings.Current.LanPort;
        var server = new HttpMiniServer(port, "OConnect");
        server.Log += (_, message) => _log.Debug("LanLink", message);

        RegisterRoutes(server);

        try
        {
            server.Start();
        }
        catch (Exception ex)
        {
            // 端口被占用时退化为随机端口，保证应用仍可用
            _log.Exception("LanLink", ex, $"监听端口 {port} 失败，改用随机端口");
            server = new HttpMiniServer(0, "OConnect");
            server.Log += (_, message) => _log.Debug("LanLink", message);
            RegisterRoutes(server);
            try
            {
                server.Start();
            }
            catch (Exception retry)
            {
                _log.Exception("LanLink", retry, "局域网服务启动失败");
                return;
            }
        }

        _server = server;
        _log.Info("LanLink", $"局域网服务已启动：{PrimaryUrl}（共享目录 {_settings.Current.SharedFolder}）");
    }

    public async Task StopAsync()
    {
        var server = _server;
        _server = null;
        if (server is not null)
        {
            await server.StopAsync().ConfigureAwait(false);
            await server.DisposeAsync().ConfigureAwait(false);
            _log.Info("LanLink", "局域网服务已停止");
        }
    }

    /// <summary>保存本机剪贴板内容，供对端 GET 拉取。</summary>
    public void PublishClipboard(string? text)
    {
        if (text is null || string.Equals(text, _clipboardText, StringComparison.Ordinal))
        {
            return;
        }

        _clipboardText = text;
        _clipboardUpdatedAt = DateTimeOffset.Now;
    }

    // ---------------------------------------------------------------- 服务端路由

    private void RegisterRoutes(HttpMiniServer server)
    {
        server.Map("GET", "/", ctx =>
        {
            ctx.WriteHtml(200, BuildHomePage());
            return Task.CompletedTask;
        });

        server.Map("GET", "/api/info", ctx =>
        {
            if (!Allow(ctx))
            {
                return Task.CompletedTask;
            }

            var s = _settings.Current;
            ctx.WriteJson(200, new
            {
                ok = true,
                name = s.DeviceName,
                version = _log.Version,
                model = "Windows PC",
                osVersion = Environment.OSVersion.VersionString,
                manufacturer = "Microsoft",
                deviceId = s.InstanceId,
                port = Port,
                platform = "winui3",
            });
            return Task.CompletedTask;
        });

        server.Map("GET", "/api/files", ctx =>
        {
            if (!Allow(ctx))
            {
                return Task.CompletedTask;
            }

            var relative = ctx.Query.TryGetValue("path", out var p) ? p : string.Empty;
            var full = ResolveShared(relative);
            if (full is null || !Directory.Exists(full))
            {
                ctx.WriteJson(404, new
                {
                    ok = false,
                    error = "目录不存在",
                    sharedFolder = _settings.Current.SharedFolder,
                });
                return Task.CompletedTask;
            }

            var entries = new List<RemoteEntry>();
            try
            {
                var root = Path.GetFullPath(_settings.Current.SharedFolder);
                foreach (var dir in Directory.EnumerateDirectories(full))
                {
                    var info = new DirectoryInfo(dir);
                    if (info.Attributes.HasFlag(FileAttributes.Hidden))
                    {
                        continue;
                    }

                    entries.Add(new RemoteEntry
                    {
                        Name = info.Name,
                        RelativePath = ToRelative(root, info.FullName),
                        IsDirectory = true,
                        Modified = info.LastWriteTime,
                    });
                }

                foreach (var file in Directory.EnumerateFiles(full))
                {
                    var info = new FileInfo(file);
                    if (info.Attributes.HasFlag(FileAttributes.Hidden))
                    {
                        continue;
                    }

                    entries.Add(new RemoteEntry
                    {
                        Name = info.Name,
                        RelativePath = ToRelative(root, info.FullName),
                        Size = info.Length,
                        Modified = info.LastWriteTime,
                    });
                }
            }
            catch (Exception ex)
            {
                ctx.WriteJson(500, new { ok = false, error = ex.Message });
                return Task.CompletedTask;
            }

            var ordered = entries
                .OrderByDescending(e => e.IsDirectory)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // 显式用 camelCase 输出：内置网页的 JS 直接读 e.name / e.isDirectory 这些字段，
            // 而 System.Text.Json 默认按属性名（PascalCase）序列化。
            ctx.WriteJson(200, new
            {
                ok = true,
                path = relative,
                entries = ordered.Select(e => new
                {
                    name = e.Name,
                    relativePath = e.RelativePath,
                    isDirectory = e.IsDirectory,
                    size = e.Size,
                    sizeText = e.SizeText,
                    modifiedText = e.ModifiedText,
                    modified = e.Modified,
                }).ToList(),
            });
            return Task.CompletedTask;
        });

        server.Map("GET", "/api/download", ctx =>
        {
            if (!Allow(ctx))
            {
                return Task.CompletedTask;
            }

            var relative = ctx.Query.TryGetValue("path", out var p) ? p : string.Empty;
            var full = ResolveShared(relative);
            if (full is null || !File.Exists(full))
            {
                ctx.WriteJson(404, new { ok = false, error = "文件不存在" });
                return Task.CompletedTask;
            }

            ctx.WriteFile(full, download: true);
            return Task.CompletedTask;
        });

        server.Map("POST", "/api/upload", async ctx =>
        {
            if (!Allow(ctx))
            {
                return;
            }

            var name = ctx.Query.TryGetValue("name", out var n) ? n : $"upload-{DateTime.Now:yyyyMMddHHmmss}.bin";
            var relative = ctx.Query.TryGetValue("path", out var p) ? p : string.Empty;
            var directory = ResolveShared(relative);
            if (directory is null || !Directory.Exists(directory))
            {
                ctx.WriteJson(400, new { ok = false, error = "目标目录不合法" });
                return;
            }

            var maxBytes = 2L * 1024 * 1024 * 1024;
            if (ctx.ContentLength > maxBytes)
            {
                ctx.WriteJson(413, new { ok = false, error = "文件超过单次上传上限（2 GB）" });
                return;
            }

            var target = MakeUniquePath(Path.Combine(directory, SanitizeFileName(name)));
            var tooLarge = false;
            try
            {
                await using (var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    long total = 0;
                    int read;
                    while ((read = await ctx.Body.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > maxBytes)
                        {
                            tooLarge = true;
                            break;
                        }

                        await file.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                    }
                }

                if (tooLarge)
                {
                    // 超过上限的半截文件不留痕
                    try { File.Delete(target); } catch { }
                    ctx.WriteJson(413, new { ok = false, error = "文件超过单次上传上限（2 GB）" });
                    return;
                }

                var info = new FileInfo(target);
                _log.Info("LanLink", $"接收到文件 {info.Name}（{TransferTask.FormatSize(info.Length)}）来自 {ctx.RemoteAddress}");
                ctx.WriteJson(200, new
                {
                    ok = true,
                    saved = ToRelative(Path.GetFullPath(_settings.Current.SharedFolder), target),
                    size = info.Length,
                });
            }
            catch (Exception ex)
            {
                _log.Exception("LanLink", ex, "保存上传文件失败");
                ctx.WriteJson(500, new { ok = false, error = ex.Message });
            }
        });

        server.Map("GET", "/api/clipboard", ctx =>
        {
            if (!Allow(ctx))
            {
                return Task.CompletedTask;
            }

            ctx.WriteJson(200, new
            {
                ok = true,
                text = _clipboardText,
                updatedAt = _clipboardUpdatedAt,
            });
            return Task.CompletedTask;
        });

        server.Map("POST", "/api/clipboard", async ctx =>
        {
            if (!Allow(ctx))
            {
                return;
            }

            string text;
            using (var reader = new StreamReader(ctx.Body, Encoding.UTF8, leaveOpen: true))
            {
                text = await reader.ReadToEndAsync().ConfigureAwait(false);
            }

            text = TryReadClipboardJson(text);
            _clipboardText = text;
            _clipboardUpdatedAt = DateTimeOffset.Now;
            ClipboardReceived?.Invoke(this, text);
            _log.Info("LanLink", $"收到对端剪贴板（{text.Length} 字）来自 {ctx.RemoteAddress}");
            ctx.WriteJson(200, new { ok = true });
        });

        server.Map("GET", "/api/notifications", ctx =>
        {
            if (!Allow(ctx))
            {
                return Task.CompletedTask;
            }

            ctx.WriteJson(200, new { ok = true, items = _notifications.Snapshot() });
            return Task.CompletedTask;
        });

        server.Map("POST", "/api/notification", async ctx =>
        {
            if (!Allow(ctx))
            {
                return;
            }

            string body;
            using (var reader = new StreamReader(ctx.Body, Encoding.UTF8, leaveOpen: true))
            {
                body = await reader.ReadToEndAsync().ConfigureAwait(false);
            }

            try
            {
                var item = JsonSerializer.Deserialize<NotificationItem>(body, JsonOptions);
                if (item is null)
                {
                    ctx.WriteJson(400, new { ok = false, error = "通知体为空" });
                    return;
                }

                if (!_settings.Current.EnableNotificationSync)
                {
                    ctx.WriteJson(200, new { ok = true, ignored = true });
                    return;
                }

                if (item.PostedAt == default)
                {
                    item.PostedAt = DateTimeOffset.Now;
                }

                // 和 DataBus 那条完全相同的闸门（应用静音 / 24 小时内提醒过的不再提醒）。
                if (_noticeFilter is not null && !_noticeFilter(item))
                {
                    ctx.WriteJson(200, new { ok = true, ignored = true });
                    return;
                }

                _notifications.Add(item);
                ctx.WriteJson(200, new { ok = true });
            }
            catch (JsonException ex)
            {
                ctx.WriteJson(400, new { ok = false, error = ex.Message });
            }
        });
    }

    /// <summary>目录浏览的共享根校验：请求只在共享目录内生效。</summary>
    private bool Allow(HttpRequestContext ctx)
    {
        if (_settings.Current.AllowLanAccess)
        {
            return true;
        }

        var remote = ctx.RemoteAddress;
        var isLoopback = remote is "127.0.0.1" or "::1" or "localhost";
        if (!isLoopback)
        {
            ctx.WriteJson(403, new { ok = false, error = "已关闭局域网访问" });
        }

        return isLoopback;
    }

    // ---------------------------------------------------------------- 客户端 API

    /// <summary>探测某个地址是否是可用的 OConnect 对端。</summary>
    public async Task<RemoteInfo?> ProbeAsync(string baseUrl, CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync(Combine(baseUrl, "/api/info"), ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var info = JsonSerializer.Deserialize<RemoteInfo>(json, JsonOptions);
            if (info is not null)
            {
                info.Success = true;
                info.Port = info.Port > 0 ? info.Port : new Uri(baseUrl).Port;
            }

            return info;
        }
        catch (Exception ex)
        {
            _log.Debug("LanLink", $"探测 {baseUrl} 失败：{ex.GetType().Name}");
            return null;
        }
    }

    public async Task<IReadOnlyList<RemoteEntry>> GetRemoteListAsync(string baseUrl, string relativePath, CancellationToken ct = default)
    {
        var url = Combine(baseUrl, $"/api/files?path={Uri.EscapeDataString(relativePath ?? string.Empty)}");
        using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var list = new List<RemoteEntry>();
        if (doc.RootElement.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in entries.EnumerateArray())
            {
                var entry = JsonSerializer.Deserialize<RemoteEntry>(element.GetRawText(), JsonOptions);
                if (entry is not null)
                {
                    list.Add(entry);
                }
            }
        }

        return list;
    }

    public async Task<bool> PushClipboardAsync(string baseUrl, string text, CancellationToken ct = default)
    {
        try
        {
            var content = new StringContent(JsonSerializer.Serialize(new { text }), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(Combine(baseUrl, "/api/clipboard"), content, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _log.Debug("LanLink", $"推送剪贴板失败：{ex.GetType().Name}");
            return false;
        }
    }

    public async Task<bool> PushNotificationAsync(string baseUrl, NotificationItem item, CancellationToken ct = default)
    {
        try
        {
            var content = new StringContent(JsonSerializer.Serialize(item, JsonOptions), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(Combine(baseUrl, "/api/notification"), content, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _log.Debug("LanLink", $"推送通知失败：{ex.GetType().Name}");
            return false;
        }
    }

    // ---------------------------------------------------------------- 工具

    private static string Combine(string baseUrl, string path)
    {
        return baseUrl.TrimEnd('/') + path;
    }

    private static string TryReadClipboardJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.TrimStart();
        if (!trimmed.StartsWith('{'))
        {
            return raw;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            {
                return text.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // 不是 JSON 就原样当文本
        }

        return raw;
    }

    private string? ResolveShared(string? relative)
    {
        try
        {
            var root = Path.GetFullPath(_settings.Current.SharedFolder);
            if (string.IsNullOrWhiteSpace(relative))
            {
                return root;
            }

            var cleaned = relative.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            var combined = Path.GetFullPath(Path.Combine(root, cleaned));

            // 必须按"目录边界"比较：只 StartsWith(root) 的话，
            // root = D:\shared 时 D:\sharedX\secret 也能通过前缀检查。
            var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;

            if (!string.Equals(combined, root, StringComparison.OrdinalIgnoreCase) &&
                !combined.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return combined;
        }
        catch
        {
            return null;
        }
    }

    private static string ToRelative(string root, string full)
    {
        var relative = Path.GetRelativePath(root, full);
        return relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            builder.Append(invalid.Contains(ch) ? '_' : ch);
        }

        var result = builder.ToString().Trim();
        return string.IsNullOrEmpty(result) ? "upload.bin" : result;
    }

    private static string MakeUniquePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        var dir = Path.GetDirectoryName(path) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 1; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(dir, $"{name}-{Guid.NewGuid():N}{ext}");
    }

    private string BuildHomePage()
    {
        var name = WebUtility.HtmlEncode(_settings.Current.DeviceName);
        return $$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>OConnect · {{name}}</title>
<style>
  :root { color-scheme: light dark; }
  * { box-sizing: border-box; }
  body { margin:0; font-family: "Segoe UI", "Microsoft YaHei", system-ui, sans-serif; background:#f6f7fb; color:#1b1c1f; }
  header { padding:18px 20px; background:linear-gradient(135deg,#2f6bff,#8a4dff); color:#fff; }
  header h1 { margin:0; font-size:19px; font-weight:600; }
  header p { margin:6px 0 0; opacity:.85; font-size:13px; }
  main { padding:16px; max-width:900px; margin:0 auto; }
  .card { background:#fff; border-radius:12px; padding:14px 16px; margin-bottom:14px; box-shadow:0 1px 3px rgba(0,0,0,.08); }
  .card h2 { margin:0 0 10px; font-size:15px; }
  .drop { border:2px dashed #b9c2d6; border-radius:10px; padding:26px; text-align:center; color:#6a7280; }
  .drop.hot { border-color:#2f6bff; background:#eef3ff; color:#2f6bff; }
  ul { list-style:none; margin:0; padding:0; }
  li { display:flex; align-items:center; gap:10px; padding:9px 4px; border-bottom:1px solid #eef0f5; font-size:14px; }
  li:last-child { border-bottom:none; }
  li a { color:#2f6bff; text-decoration:none; }
  .muted { color:#8b93a4; font-size:12px; margin-left:auto; }
  input[type=text] { width:100%; padding:9px 10px; border:1px solid #d5dae5; border-radius:8px; font-size:14px; }
  button { padding:8px 14px; border:none; border-radius:8px; background:#2f6bff; color:#fff; font-size:13px; cursor:pointer; }
  button.ghost { background:#eef1f7; color:#333; }
  .row { display:flex; gap:8px; margin-top:10px; }
  .path { color:#8b93a4; font-size:12px; margin-bottom:8px; }
</style>
</head>
<body>
<header>
  <h1>OConnect · {{name}}</h1>
  <p>局域网直连 · 不经过任何云端服务</p>
</header>
<main>
  <div class="card">
    <h2>上传到电脑</h2>
    <div id="drop" class="drop">把文件拖到这里，或点击选择文件</div>
    <input id="file" type="file" multiple style="display:none" />
    <div id="progress" class="path"></div>
  </div>
  <div class="card">
    <h2>共享目录</h2>
    <div id="path" class="path">/</div>
    <ul id="list"><li>加载中…</li></ul>
  </div>
  <div class="card">
    <h2>剪贴板同步</h2>
    <input id="clip" type="text" placeholder="在这里输入要发到电脑的文字" />
    <div class="row">
      <button onclick="sendClip()">发送到电脑</button>
      <button class="ghost" onclick="pullClip()">读取电脑剪贴板</button>
    </div>
    <div id="clipmsg" class="path"></div>
  </div>
</main>
<script>
let currentPath = "";
async function loadList(path) {
  currentPath = path || "";
  const res = await fetch("/api/files?path=" + encodeURIComponent(currentPath));
  const data = await res.json();
  const list = document.getElementById("list");
  document.getElementById("path").textContent = "/" + currentPath;
  list.innerHTML = "";
  if (!data.ok) { list.innerHTML = "<li>无法读取目录</li>"; return; }
  if (currentPath) {
    const up = document.createElement("li");
    up.innerHTML = '<a href="#">^ 返回上一级</a>';
    up.querySelector("a").onclick = (e) => { e.preventDefault(); loadList(currentPath.split("/").slice(0,-1).join("/")); };
    list.appendChild(up);
  }
  data.entries.forEach(e => {
    const li = document.createElement("li");
    if (e.isDirectory) {
      const a = document.createElement("a");
      a.textContent = "[DIR] " + e.name;
      a.href = "#";
      a.onclick = (ev) => { ev.preventDefault(); loadList(e.relativePath); };
      li.appendChild(a);
    } else {
      const a = document.createElement("a");
      a.textContent = "[DOC] " + e.name;
      a.href = "/api/download?path=" + encodeURIComponent(e.relativePath);
      li.appendChild(a);
      const s = document.createElement("span");
      s.className = "muted";
      s.textContent = e.sizeText || "";
      li.appendChild(s);
    }
    list.appendChild(li);
  });
  if (data.entries.length === 0 && !currentPath) {
    list.innerHTML = "<li>共享目录是空的，上传一个文件试试</li>";
  }
}
const drop = document.getElementById("drop");
const fileInput = document.getElementById("file");
drop.onclick = () => fileInput.click();
drop.ondragover = (e) => { e.preventDefault(); drop.classList.add("hot"); };
drop.ondragleave = () => drop.classList.remove("hot");
drop.ondrop = (e) => { e.preventDefault(); drop.classList.remove("hot"); uploadFiles(e.dataTransfer.files); };
fileInput.onchange = () => uploadFiles(fileInput.files);
async function uploadFiles(files) {
  for (const f of files) {
    document.getElementById("progress").textContent = "正在上传 " + f.name + " …";
    try {
      const res = await fetch("/api/upload?name=" + encodeURIComponent(f.name) + "&path=" + encodeURIComponent(currentPath), { method: "POST", body: f });
      const data = await res.json();
      document.getElementById("progress").textContent = data.ok ? ("已上传：" + data.saved) : ("失败：" + data.error);
    } catch (err) {
      document.getElementById("progress").textContent = "失败：" + err;
    }
  }
  loadList(currentPath);
}
async function sendClip() {
  const text = document.getElementById("clip").value;
  await fetch("/api/clipboard", { method: "POST", body: JSON.stringify({ text }), headers: { "Content-Type": "application/json" } });
  document.getElementById("clipmsg").textContent = "已发送到电脑剪贴板";
}
async function pullClip() {
  const res = await fetch("/api/clipboard");
  const data = await res.json();
  document.getElementById("clip").value = data.text || "";
  document.getElementById("clipmsg").textContent = "已读取电脑剪贴板";
}
loadList("");
</script>
</body>
</html>
""";
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _http.Dispose();
    }
}
