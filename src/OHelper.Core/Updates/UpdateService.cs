using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OHelper.Core.Infrastructure;

namespace OHelper.Core.Updates;

/// <summary>
/// 读取 GitHub Release 的 <c>update.json</c>，选择增量包或完整包，校验 SHA-256，
/// 然后启动 PowerShell 更新脚本：主程序退出后由脚本备份、替换文件并保留回滚备份，
/// 新版本启动就绪确认成功后才清理备份；复制失败或新版本启动失败时自动还原备份。
/// </summary>
public sealed class UpdateService
{
    public const string DefaultIndexUrl =
        "https://github.com/qimlisky/OHelper/releases/latest/download/update.json";

    public const string PendingUpdateFileName = "pending-update.json";

    private const string DownloadBase = "https://github.com/qimlisky/OHelper/releases/download";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly LogService _log;
    private readonly HttpClient _http;
    private readonly string _indexUrl;

    public UpdateService(LogService log, string? indexUrl = null, HttpClient? http = null)
    {
        _log = log;
        _indexUrl = string.IsNullOrWhiteSpace(indexUrl) ? DefaultIndexUrl : indexUrl;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("OHelper-Updater/1.0");
        }
    }

    /// <summary>
    /// 更新镜像 / 加速站前缀（留空直连 GitHub）。可填 <c>https://xxxjiasu.example/</c> 这类前缀，
    /// 也可在地址中用 <c>{url}</c> 占位符指定原始 GitHub 地址的位置。
    /// </summary>
    public string? MirrorUrl { get; set; }

    /// <summary>当前 Core 程序集版本（与 Directory.Build.props 的 Version 同步）。</summary>
    public static string CurrentVersion
    {
        get
        {
            var version = typeof(UpdateService).Assembly.GetName().Version;
            return version is null
                ? "0.0.0"
                : $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";
        }
    }

    /// <summary>
    /// 检查最新 Release。没有新版本返回 null；有新版本时优先返回当前版本对应的增量包，
    /// 没有对应增量包则回退完整包。
    /// </summary>
    public async Task<UpdatePlan?> CheckAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        var mirror = MirrorUrl;
        var indexUrl = ResolveUrl(_indexUrl, mirror);
        if (!string.IsNullOrWhiteSpace(mirror))
        {
            _log.Info("Update", "检查更新：使用自定义镜像站");
        }

        using var response = await _http.GetAsync(indexUrl, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        var index = JsonSerializer.Deserialize<UpdateIndex>(json, JsonOptions)
            ?? throw new InvalidDataException("update.json 内容为空");

        if (!TryParseVersion(index.Version, out var latest))
        {
            throw new InvalidDataException($"update.json 版本号无效：{index.Version}");
        }

        var currentText = CurrentVersion;
        TryParseVersion(currentText, out var current);
        _log.Info("Update", $"检查更新：当前 {currentText}，最新 {index.Version}");

        if (latest <= current)
        {
            return null;
        }

        UpdateAssetInfo? selected = null;
        var isPatch = false;
        if (index.Patches is not null)
        {
            foreach (var pair in index.Patches)
            {
                if (string.Equals(pair.Key, currentText, StringComparison.OrdinalIgnoreCase)
                    && IsValidAsset(pair.Value))
                {
                    selected = pair.Value;
                    isPatch = true;
                    break;
                }
            }
        }

        if (selected is null)
        {
            selected = index.Full;
            isPatch = false;
        }

        if (selected is null || !IsValidAsset(selected))
        {
            throw new InvalidDataException("update.json 缺少可用的更新包信息");
        }

        var tag = string.IsNullOrWhiteSpace(index.Tag) ? "v" + index.Version : index.Tag!.Trim();
        var fileName = Path.GetFileName(selected.File);
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or "..")
        {
            throw new InvalidDataException($"更新包文件名无效：{selected.File}");
        }

        var url = ResolveUrl(
            $"{DownloadBase}/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(fileName)}",
            mirror);
        _log.Info("Update", $"发现新版本 {index.Version}，使用{(isPatch ? "增量包" : "完整包")}：{fileName}");
        return new UpdatePlan(currentText, index.Version, selected, isPatch, url);
    }

    /// <summary>下载更新包并完成整包校验；增量包还会校验包内每个文件。</summary>
    public async Task<string> DownloadAsync(
        UpdatePlan plan,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(AppPaths.UpdateDirectory);
        var fileName = Path.GetFileName(plan.Asset.File);
        if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new InvalidDataException("更新包文件名无效");
        }

        var destination = Path.Combine(AppPaths.UpdateDirectory, fileName);
        var temp = destination + ".part";

        try
        {
            _log.Info("Update", $"开始下载更新包：{fileName}（{plan.Asset.Size} 字节）");
            using var response = await _http.GetAsync(
                plan.DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? plan.Asset.Size;
            var lastPercent = -1;
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(
                temp,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true))
            {
                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (progress is not null && total > 0)
                    {
                        var percent = (int)Math.Clamp(received * 100.0 / total, 0, 100);
                        if (percent != lastPercent)
                        {
                            lastPercent = percent;
                            progress.Report(percent / 100.0);
                        }
                    }
                }
            }

            var actualSize = new FileInfo(temp).Length;
            if (plan.Asset.Size > 0 && actualSize != plan.Asset.Size)
            {
                throw new InvalidDataException($"更新包大小不匹配：期望 {plan.Asset.Size}，实际 {actualSize}");
            }

            var actualHash = await ComputeSha256Async(temp, ct).ConfigureAwait(false);
            if (!string.Equals(actualHash, plan.Asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("更新包 SHA-256 校验失败");
            }

            if (plan.IsPatch)
            {
                ValidatePatchPackage(temp, plan);
            }
            else
            {
                ValidateFullPackage(temp);
                await PrepareFullCleanupAsync(plan, ct).ConfigureAwait(false);
            }

            File.Move(temp, destination, overwrite: true);
            progress?.Report(1.0);
            _log.Info("Update", $"更新包校验通过：{fileName}（{actualSize} 字节）");
            return destination;
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch
            {
                // 清理临时文件失败不覆盖原始异常
            }

            throw;
        }
    }

    /// <summary>
    /// 启动独立的 PowerShell 更新脚本。脚本会等当前进程退出后再替换文件；
    /// 调用方启动脚本后应立即退出主程序。
    /// </summary>
    public void LaunchApplyScript(string packagePath, UpdatePlan plan)
    {
        Directory.CreateDirectory(AppPaths.UpdateDirectory);
        var scriptPath = Path.Combine(AppPaths.UpdateDirectory, "apply-update.ps1");
        File.WriteAllText(scriptPath, ApplyScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        // 完整包模式没有包内删除清单：把「旧版本清单有、新版本清单没有」的文件写给安装脚本清理
        var deleteListPath = Path.Combine(AppPaths.UpdateDirectory, "full-delete.json");
        File.WriteAllText(
            deleteListPath,
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["delete"] = plan.IsPatch ? new List<string>() : plan.FullDeletePaths,
            }),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            exe = Path.Combine(AppContext.BaseDirectory, "OHelper.exe");
        }

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppPaths.UpdateDirectory,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("-ParentPid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        psi.ArgumentList.Add("-AppDir");
        psi.ArgumentList.Add(AppContext.BaseDirectory);
        psi.ArgumentList.Add("-WorkDir");
        psi.ArgumentList.Add(AppPaths.UpdateDirectory);
        psi.ArgumentList.Add("-Package");
        psi.ArgumentList.Add(packagePath);
        psi.ArgumentList.Add("-Mode");
        psi.ArgumentList.Add(plan.IsPatch ? "patch" : "full");
        psi.ArgumentList.Add("-RestartExe");
        psi.ArgumentList.Add(exe);
        psi.ArgumentList.Add("-DeleteList");
        psi.ArgumentList.Add(deleteListPath);
        psi.ArgumentList.Add("-TargetVersion");
        psi.ArgumentList.Add(plan.Version);

        var process = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动更新脚本");
        _log.Info("Update", $"已启动更新脚本（PID={process.Id}），等待主程序退出后替换文件");
    }

    /// <summary>
    /// 启动时检查上次更新是否留下待确认标记：
    /// 第一次启动只记录尝试次数，由主窗口/托盘就绪后调用 <see cref="ConfirmStartupHealthy"/> 清理；
    /// 如果标记仍在且已经尝试过启动一次，说明新版本启动失败，启动恢复脚本还原备份并退出当前进程。
    /// 返回 true 表示正在回滚，调用方应立即退出，由恢复脚本重启旧版本。
    /// </summary>
    public static bool TryHandlePendingUpdateOnStartup()
    {
        var markerPath = PendingUpdateMarkerPath;
        if (!File.Exists(markerPath))
        {
            return false;
        }

        var marker = TryReadPendingMarker(markerPath);
        if (marker is null)
        {
            TryDeleteFile(markerPath);
            return false;
        }

        if (!TryGetSafeBackupDirectory(marker.BackupDirectory, out _))
        {
            WriteUpdateTrace("pending marker backup missing or unsafe; dropping marker");
            TryDeleteFile(markerPath);
            return false;
        }

        if (marker.Attempts >= 1)
        {
            var appDir = AppContext.BaseDirectory;
            var exe = Environment.ProcessPath ?? Path.Combine(appDir, "OHelper.exe");
            if (TryLaunchRecoveryScript(markerPath, appDir, exe))
            {
                return true;
            }

            WriteUpdateTrace("recover launch failed; continue startup with pending marker");
            return false;
        }

        marker.Attempts = 1;
        try
        {
            AtomicFile.WriteAllText(markerPath, JsonSerializer.Serialize(marker, JsonOptions));
        }
        catch (Exception ex)
        {
            WriteUpdateTrace("pending marker update failed: " + ex.Message);
        }

        return false;
    }

    /// <summary>
    /// 新版本到了主窗口/托盘就绪阶段：删除 pending-update 标记并清理回滚备份。
    /// 先删标记（通知仍在等待的更新脚本可以正常收尾），再删备份。
    /// </summary>
    public static void ConfirmStartupHealthy(LogService log)
    {
        var markerPath = PendingUpdateMarkerPath;
        if (!File.Exists(markerPath))
        {
            return;
        }

        var marker = TryReadPendingMarker(markerPath);
        try
        {
            File.Delete(markerPath);
        }
        catch (Exception ex)
        {
            log.Warn("Update", "新版本已启动，但清理待确认更新标记失败：" + ex.Message);
            return;
        }

        TryDeleteFile(markerPath + ".tmp");
        log.Info("Update", $"新版本启动就绪（{CurrentVersion}），已确认更新成功");
        TryDeleteBackupDirectory(marker?.BackupDirectory, log);
    }

    private static string PendingUpdateMarkerPath =>
        Path.Combine(AppPaths.UpdateDirectory, PendingUpdateFileName);

    private static PendingUpdateMarker? TryReadPendingMarker(string path)
    {
        try
        {
            var json = File.ReadAllText(path);
            var marker = JsonSerializer.Deserialize<PendingUpdateMarker>(json, JsonOptions);
            if (marker is null || string.IsNullOrWhiteSpace(marker.BackupDirectory))
            {
                WriteUpdateTrace("pending marker invalid: backupDirectory missing");
                return null;
            }

            return marker;
        }
        catch (Exception ex)
        {
            WriteUpdateTrace("pending marker read failed: " + ex.Message);
            return null;
        }
    }

    private static bool TryLaunchRecoveryScript(string markerPath, string appDir, string exe)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.UpdateDirectory);
            var scriptPath = Path.Combine(AppPaths.UpdateDirectory, "recover-update.ps1");
            File.WriteAllText(scriptPath, RecoverScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppPaths.UpdateDirectory,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("-ParentPid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            psi.ArgumentList.Add("-AppDir");
            psi.ArgumentList.Add(appDir);
            psi.ArgumentList.Add("-WorkDir");
            psi.ArgumentList.Add(AppPaths.UpdateDirectory);
            psi.ArgumentList.Add("-MarkerPath");
            psi.ArgumentList.Add(markerPath);
            psi.ArgumentList.Add("-RestartExe");
            psi.ArgumentList.Add(exe);
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            WriteUpdateTrace("recover script start failed: " + ex.Message);
            return false;
        }
    }

    private static bool TryGetSafeBackupDirectory(string? backupDirectory, out string backupFull)
    {
        backupFull = string.Empty;
        if (string.IsNullOrWhiteSpace(backupDirectory))
        {
            return false;
        }

        try
        {
            var updateRoot = Path.GetFullPath(AppPaths.UpdateDirectory).TrimEnd(Path.DirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(backupDirectory);
            if (!full.StartsWith(updateRoot, StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(full))
            {
                return false;
            }

            backupFull = full;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteBackupDirectory(string? backupDirectory, LogService? log)
    {
        if (!TryGetSafeBackupDirectory(backupDirectory, out var backupFull))
        {
            return;
        }

        try
        {
            Directory.Delete(backupFull, recursive: true);
        }
        catch (Exception ex)
        {
            log?.Warn("Update", "清理更新回滚备份失败：" + ex.Message);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理辅助文件失败不影响启动
        }
    }

    private static void WriteUpdateTrace(string message)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.UpdateDirectory);
            File.AppendAllText(
                Path.Combine(AppPaths.UpdateDirectory, "apply.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} app: {message}{Environment.NewLine}",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch
        {
            // 只做尽力记录
        }
    }

    private sealed class PendingUpdateMarker
    {
        public string TargetVersion { get; set; } = string.Empty;

        public string CreatedAt { get; set; } = string.Empty;

        public string BackupDirectory { get; set; } = string.Empty;

        public string AppDirectory { get; set; } = string.Empty;

        public List<string> Created { get; set; } = new();

        public List<string> BackedUp { get; set; } = new();

        public int Attempts { get; set; }
    }

    /// <summary>
    /// 把 GitHub 原始地址改写成镜像地址：未配置镜像时原样返回；
    /// 没写协议的域名按 https 处理；支持 <c>{url}</c> 占位符，否则按前缀拼接。
    /// </summary>
    private static string ResolveUrl(string originalUrl, string? mirrorUrl)
    {
        var mirror = (mirrorUrl ?? string.Empty).Trim();
        if (mirror.Length == 0)
        {
            return originalUrl;
        }

        if (!mirror.Contains("://", StringComparison.Ordinal))
        {
            mirror = "https://" + mirror;
        }

        var resolved = mirror.Contains("{url}", StringComparison.OrdinalIgnoreCase)
            ? mirror.Replace("{url}", originalUrl, StringComparison.OrdinalIgnoreCase)
            : mirror.TrimEnd('/') + "/" + originalUrl;

        if (!Uri.TryCreate(resolved, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidDataException("更新镜像站地址无效，请填写 http:// 或 https:// 开头的地址");
        }

        return resolved;
    }

    private static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var clean = text.Trim().TrimStart('v', 'V');
        var cut = clean.IndexOfAny(new[] { '-', '+' });
        if (cut >= 0)
        {
            clean = clean[..cut];
        }

        if (!Version.TryParse(clean, out var parsed))
        {
            return false;
        }

        version = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0));
        return true;
    }

    private static bool IsValidAsset(UpdateAssetInfo? asset) =>
        asset is not null
        && !string.IsNullOrWhiteSpace(asset.File)
        && !string.IsNullOrWhiteSpace(asset.Sha256);

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// 完整包更新前，用当前版本与目标版本的官方文件清单求差，得到需要清理的旧文件。
    /// 任一份清单拿不到就跳过清理（保守，不影响升级本身）；不会碰用户自行放进程序目录的文件。
    /// </summary>
    private async Task PrepareFullCleanupAsync(UpdatePlan plan, CancellationToken ct)
    {
        plan.FullDeletePaths.Clear();
        try
        {
            var oldManifest = await TryDownloadManifestAsync(plan.CurrentVersion, ct).ConfigureAwait(false);
            if (oldManifest is null)
            {
                _log.Warn("Update", "缺少当前版本的文件清单，完整包更新将跳过旧文件清理");
                return;
            }

            var newManifest = await TryDownloadManifestAsync(plan.Version, ct).ConfigureAwait(false);
            if (newManifest is null)
            {
                _log.Warn("Update", "缺少目标版本的文件清单，完整包更新将跳过旧文件清理");
                return;
            }

            var keep = new HashSet<string>(
                (newManifest.Files ?? new List<PatchFileInfo>())
                    .Select(f => NormalizeEntryName(f.Path))
                    .Where(p => p.Length > 0),
                StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in oldManifest.Files ?? new List<PatchFileInfo>())
            {
                var rel = NormalizeEntryName(file.Path);
                if (rel.Length == 0 || !IsSafeRelativePath(rel) || keep.Contains(rel) || !seen.Add(rel))
                {
                    continue;
                }

                plan.FullDeletePaths.Add(rel);
            }

            if (plan.FullDeletePaths.Count > 0)
            {
                _log.Info("Update", $"完整包更新将清理 {plan.FullDeletePaths.Count} 个旧文件");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warn("Update", "计算旧文件清理清单失败，完整包更新将跳过清理：" + ex.Message);
            plan.FullDeletePaths.Clear();
        }
    }

    /// <summary>下载并解析指定版本 Release 里的 <c>manifest-vX.Y.Z.json</c>；失败返回 null（仅告警，不阻断升级）。</summary>
    private async Task<ReleaseManifest?> TryDownloadManifestAsync(string version, CancellationToken ct)
    {
        var tag = "v" + version;
        var url = ResolveUrl(
            $"{DownloadBase}/{Uri.EscapeDataString(tag)}/manifest-v{Uri.EscapeDataString(version)}.json",
            MirrorUrl);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await _http.GetAsync(url, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _log.Warn("Update", $"文件清单不可用：{version}（HTTP {(int)response.StatusCode}）");
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<ReleaseManifest>(json, JsonOptions);
            if (manifest is null
                || string.IsNullOrWhiteSpace(manifest.Version)
                || !string.Equals(manifest.Version.Trim(), version, StringComparison.OrdinalIgnoreCase))
            {
                _log.Warn("Update", $"文件清单版本不匹配：{version}");
                return null;
            }

            return manifest;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log.Warn("Update", $"读取文件清单超时：{version}");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warn("Update", $"读取文件清单失败：{version}（{ex.Message}）");
            return null;
        }
    }

    private static void ValidatePatchPackage(string zipPath, UpdatePlan plan)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var name = NormalizeEntryName(entry.FullName);
            if (name.EndsWith('/'))
            {
                continue;
            }

            if (!IsSafeRelativePath(name))
            {
                throw new InvalidDataException($"增量包包含不安全路径：{name}");
            }

            entries[name] = entry;
        }

        if (!entries.TryGetValue("patch-manifest.json", out var manifestEntry))
        {
            throw new InvalidDataException("增量包缺少 patch-manifest.json");
        }

        PatchManifest manifest;
        using (var stream = manifestEntry.Open())
        {
            manifest = JsonSerializer.Deserialize<PatchManifest>(stream, JsonOptions)
                ?? throw new InvalidDataException("patch-manifest.json 内容为空");
        }

        if (!string.Equals(manifest.Version, plan.Version, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"增量包版本不匹配：期望 {plan.Version}，实际 {manifest.Version}");
        }

        if (!string.IsNullOrWhiteSpace(manifest.FromVersion)
            && !string.Equals(manifest.FromVersion, plan.CurrentVersion, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"增量包来源版本不匹配：期望 {plan.CurrentVersion}，实际 {manifest.FromVersion}");
        }

        foreach (var file in manifest.Files ?? new List<PatchFileInfo>())
        {
            var rel = NormalizeEntryName(file.Path);
            if (!IsSafeRelativePath(rel))
            {
                throw new InvalidDataException($"增量包清单包含不安全路径：{rel}");
            }

            if (!entries.TryGetValue(rel, out var entry))
            {
                throw new InvalidDataException($"增量包缺少文件：{rel}");
            }

            if (entry.Length != file.Size)
            {
                throw new InvalidDataException($"增量包文件大小不匹配：{rel}");
            }

            using var stream = entry.Open();
            using var sha = SHA256.Create();
            var hash = Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
            if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"增量包文件校验失败：{rel}");
            }
        }

        foreach (var path in manifest.Delete ?? new List<string>())
        {
            var rel = NormalizeEntryName(path);
            if (!IsSafeRelativePath(rel))
            {
                throw new InvalidDataException($"增量包删除清单包含不安全路径：{rel}");
            }
        }
    }

    private static void ValidateFullPackage(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var hasExe = false;
        foreach (var entry in archive.Entries)
        {
            var name = NormalizeEntryName(entry.FullName);
            if (name.EndsWith('/'))
            {
                continue;
            }

            if (!IsSafeRelativePath(name))
            {
                throw new InvalidDataException($"完整包包含不安全路径：{name}");
            }

            if (name.Equals("OHelper.exe", StringComparison.OrdinalIgnoreCase)
                || name.Equals("OHelper/OHelper.exe", StringComparison.OrdinalIgnoreCase))
            {
                hasExe = true;
            }
        }

        if (!hasExe)
        {
            throw new InvalidDataException("完整包中找不到 OHelper.exe");
        }
    }

    private static string NormalizeEntryName(string? name) =>
        (name ?? string.Empty).Replace('\\', '/');

    private static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || Path.IsPathRooted(path))
        {
            return false;
        }

        if (path.Contains(':'))
        {
            return false;
        }

        var segments = path.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
            {
                return false;
            }
        }

        return !segments[0].Equals("data", StringComparison.OrdinalIgnoreCase);
    }

    private const string ApplyScript = """
    param(
        [int]$ParentPid,
        [string]$AppDir,
        [string]$WorkDir,
        [string]$Package,
        [string]$Mode,
        [string]$RestartExe,
        [string]$DeleteList = '',
        [string]$TargetVersion = ''
    )

    $ErrorActionPreference = 'Stop'

    function Write-UpdateLog([string]$message) {
        try {
            New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
            Add-Content -LiteralPath (Join-Path $WorkDir 'apply.log') -Value ("{0} {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $message) -Encoding UTF8
        } catch { }
    }

    function Test-SafeRelativePath([string]$path) {
        if ([string]::IsNullOrWhiteSpace($path)) { return $false }
        if ($path.StartsWith('/') -or [IO.Path]::IsPathRooted($path)) { return $false }
        if ($path.Contains(':')) { return $false }
        $segments = $path.Replace('\', '/').Split('/')
        foreach ($seg in $segments) {
            if ($seg -eq '' -or $seg -eq '.' -or $seg -eq '..') { return $false }
        }
        $first = $segments[0]
        if ($first.Equals('data', [StringComparison]::OrdinalIgnoreCase)) { return $false }
        return $true
    }

    function Resolve-TargetPath([string]$root, [string]$relative) {
        $normalized = $relative.Replace('/', '\')
        $full = [IO.Path]::GetFullPath((Join-Path $root $normalized))
        $rootFull = [IO.Path]::GetFullPath($root).TrimEnd('\') + '\'
        if (-not $full.StartsWith($rootFull, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Unsafe path: $relative"
        }
        return $full
    }

    function Write-PendingMarker([string]$markerPath, [string]$targetVersion, [string]$backupDir, [string]$appDir, $createdList, $backedUpList, [int]$attempts) {
        $marker = [ordered]@{
            targetVersion = $targetVersion
            createdAt = (Get-Date).ToString('o')
            backupDirectory = $backupDir
            appDirectory = $appDir
            created = @($createdList)
            backedUp = @($backedUpList)
            attempts = $attempts
        }
        $temp = $markerPath + '.tmp'
        $marker | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $temp -Encoding UTF8
        Move-Item -LiteralPath $temp -Destination $markerPath -Force
    }

    function Restore-Backup([string]$appDir, [string]$backupDir, $createdList, $backedUpList) {
        foreach ($rel in @($createdList)) {
            if (-not (Test-SafeRelativePath ([string]$rel))) { continue }
            for ($attempt = 0; $attempt -lt 3; $attempt++) {
                try {
                    $dest = Resolve-TargetPath $appDir ([string]$rel)
                    if (Test-Path -LiteralPath $dest -PathType Leaf) {
                        Remove-Item -LiteralPath $dest -Force -ErrorAction Stop
                    }
                    break
                } catch {
                    if ($attempt -eq 2) { Write-UpdateLog ("restore remove failed: " + $rel + " " + $_.Exception.Message) }
                    else { Start-Sleep -Milliseconds 300 }
                }
            }
        }
        foreach ($rel in @($backedUpList)) {
            if (-not (Test-SafeRelativePath ([string]$rel))) { continue }
            for ($attempt = 0; $attempt -lt 3; $attempt++) {
                try {
                    $src = Resolve-TargetPath $backupDir ([string]$rel)
                    $dest = Resolve-TargetPath $appDir ([string]$rel)
                    if (Test-Path -LiteralPath $src -PathType Leaf) {
                        $destDir = Split-Path -Parent $dest
                        if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory -Force -Path $destDir | Out-Null }
                        Copy-Item -LiteralPath $src -Destination $dest -Force -ErrorAction Stop
                    }
                    break
                } catch {
                    if ($attempt -eq 2) { Write-UpdateLog ("restore copy failed: " + $rel + " " + $_.Exception.Message) }
                    else { Start-Sleep -Milliseconds 300 }
                }
            }
        }
    }

    $appDirFull = [IO.Path]::GetFullPath($AppDir).TrimEnd('\')
    $workDirFull = [IO.Path]::GetFullPath($WorkDir).TrimEnd('\')
    $staging = Join-Path $workDirFull ("staging-" + [Guid]::NewGuid().ToString('N'))
    $backup = Join-Path $workDirFull ("backup-" + [Guid]::NewGuid().ToString('N'))
    $pendingMarker = Join-Path $workDirFull 'pending-update.json'
    $created = New-Object System.Collections.Generic.List[string]
    $backedUp = New-Object System.Collections.Generic.List[string]
    $restartProc = $null

    try {
        Write-UpdateLog ("start mode=$Mode package=$Package")
        try {
            Wait-Process -Id $ParentPid -Timeout 45 -ErrorAction SilentlyContinue
        } catch { }
        Start-Sleep -Milliseconds 500
        if (Get-Process -Id $ParentPid -ErrorAction SilentlyContinue) {
            Stop-Process -Id $ParentPid -Force -ErrorAction SilentlyContinue
            Start-Sleep -Milliseconds 500
        }

        if (-not (Test-Path -LiteralPath $Package)) { throw "Package not found: $Package" }
        New-Item -ItemType Directory -Force -Path $staging | Out-Null
        Expand-Archive -LiteralPath $Package -DestinationPath $staging -Force

        $srcRoot = $staging
        $targets = New-Object System.Collections.Generic.List[object]
        $deletePaths = New-Object System.Collections.Generic.List[string]

        if ($Mode -eq 'patch') {
            $manifestPath = Join-Path $staging 'patch-manifest.json'
            if (-not (Test-Path -LiteralPath $manifestPath)) { throw 'patch-manifest.json not found' }
            $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($f in @($manifest.files)) {
                $rel = [string]$f.path
                if (-not (Test-SafeRelativePath $rel)) { throw "Unsafe path in patch manifest: $rel" }
                $src = Resolve-TargetPath $staging ($rel.Replace('/', '\'))
                if (-not (Test-Path -LiteralPath $src -PathType Leaf)) { throw "Missing file in patch: $rel" }
                $info = Get-Item -LiteralPath $src
                if ($info.Length -ne [long]$f.size) { throw "Size mismatch: $rel" }
                $actual = (Get-FileHash -LiteralPath $src -Algorithm SHA256).Hash.ToLowerInvariant()
                if ($actual -ne ([string]$f.sha256).ToLowerInvariant()) { throw "SHA256 mismatch: $rel" }
                $targets.Add([pscustomobject]@{ Relative = $rel; Source = $src })
            }
            foreach ($d in @($manifest.delete)) {
                $rel = [string]$d
                if (-not (Test-SafeRelativePath $rel)) { throw "Unsafe delete path: $rel" }
                $deletePaths.Add($rel)
            }
        } else {
            if (Test-Path -LiteralPath (Join-Path $staging 'OHelper.exe') -PathType Leaf) {
                $srcRoot = $staging
            } elseif (Test-Path -LiteralPath (Join-Path $staging 'OHelper\OHelper.exe') -PathType Leaf) {
                $srcRoot = Join-Path $staging 'OHelper'
            } else {
                throw 'Full package does not contain OHelper.exe'
            }
            $srcRootFull = [IO.Path]::GetFullPath($srcRoot).TrimEnd('\')
            foreach ($file in Get-ChildItem -LiteralPath $srcRoot -Recurse -File) {
                $rel = $file.FullName.Substring($srcRootFull.Length).TrimStart('\').Replace('\', '/')
                if (-not (Test-SafeRelativePath $rel)) { throw "Unsafe path in package: $rel" }
                $targets.Add([pscustomobject]@{ Relative = $rel; Source = $file.FullName })
            }
        }

        if ($Mode -ne 'patch' -and -not [string]::IsNullOrWhiteSpace($DeleteList) -and (Test-Path -LiteralPath $DeleteList -PathType Leaf)) {
            $deleteManifest = Get-Content -LiteralPath $DeleteList -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($d in @($deleteManifest.delete)) {
                $rel = [string]$d
                if ([string]::IsNullOrWhiteSpace($rel)) { continue }
                if (-not (Test-SafeRelativePath $rel)) { throw "Unsafe delete path: $rel" }
                $deletePaths.Add($rel)
            }
        }

        $targetSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($item in $targets) {
            [void]$targetSet.Add(([string]$item.Relative).Replace('\', '/'))
        }

        New-Item -ItemType Directory -Force -Path $backup | Out-Null

        # 先完整备份所有会被覆盖或删除的文件，再写 pending 标记，最后才真正改动程序目录。
        foreach ($item in $targets) {
            $dest = Resolve-TargetPath $appDirFull ($item.Relative.Replace('/', '\'))
            if (Test-Path -LiteralPath $dest -PathType Leaf) {
                $backupDest = Resolve-TargetPath $backup ($item.Relative.Replace('/', '\'))
                $backupDir = Split-Path -Parent $backupDest
                if (-not (Test-Path -LiteralPath $backupDir)) { New-Item -ItemType Directory -Force -Path $backupDir | Out-Null }
                Copy-Item -LiteralPath $dest -Destination $backupDest -Force
                $backedUp.Add($item.Relative)
            } else {
                $created.Add($item.Relative)
            }
        }

        foreach ($rel in $deletePaths) {
            $normalized = $rel.Replace('\', '/')
            if ($targetSet.Contains($normalized)) {
                Write-UpdateLog ("skip delete (in package): " + $rel)
                continue
            }
            $dest = Resolve-TargetPath $appDirFull ($normalized.Replace('/', '\'))
            if (Test-Path -LiteralPath $dest -PathType Leaf) {
                $backupDest = Resolve-TargetPath $backup ($normalized.Replace('/', '\'))
                $backupDir = Split-Path -Parent $backupDest
                if (-not (Test-Path -LiteralPath $backupDir)) { New-Item -ItemType Directory -Force -Path $backupDir | Out-Null }
                Copy-Item -LiteralPath $dest -Destination $backupDest -Force
                if (-not $backedUp.Contains($rel)) { $backedUp.Add($rel) }
            }
        }

        Write-PendingMarker $pendingMarker $TargetVersion $backup $appDirFull $created $backedUp 0
        Write-UpdateLog "pending marker written; applying files"

        foreach ($item in $targets) {
            $dest = Resolve-TargetPath $appDirFull ($item.Relative.Replace('/', '\'))
            $destDir = Split-Path -Parent $dest
            if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory -Force -Path $destDir | Out-Null }
            Copy-Item -LiteralPath $item.Source -Destination $dest -Force
        }

        foreach ($rel in $deletePaths) {
            $normalized = $rel.Replace('\', '/')
            if ($targetSet.Contains($normalized)) { continue }
            $dest = Resolve-TargetPath $appDirFull ($normalized.Replace('/', '\'))
            if (Test-Path -LiteralPath $dest -PathType Leaf) {
                Remove-Item -LiteralPath $dest -Force
            }
        }

        Write-UpdateLog "files applied; waiting for startup health check"
        try { Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue } catch { }

        if (-not (Test-Path -LiteralPath $RestartExe)) { throw "Restart executable not found: $RestartExe" }
        $restartProc = Start-Process -FilePath $RestartExe -WorkingDirectory $appDirFull -PassThru
        if ($null -eq $restartProc) { throw 'Failed to start updated app' }

        $deadline = (Get-Date).AddSeconds(30)
        $healthy = $false
        while ((Get-Date) -lt $deadline) {
            if (-not (Test-Path -LiteralPath $pendingMarker)) {
                $healthy = $true
                break
            }
            try {
                if ($restartProc.HasExited) { break }
            } catch {
                if (-not (Get-Process -Id $restartProc.Id -ErrorAction SilentlyContinue)) { break }
            }
            Start-Sleep -Milliseconds 500
        }

        if (-not $healthy) {
            $state = 'timeout'
            try {
                if ($restartProc.HasExited) { $state = "exited(code=$($restartProc.ExitCode))" }
            } catch { }
            throw "Startup health check failed: $state"
        }

        Write-UpdateLog "startup health check passed"
        try { Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue } catch { }
        try { Remove-Item -LiteralPath $Package -Force -ErrorAction SilentlyContinue } catch { }
    } catch {
        $err = $_.Exception.Message
        Write-UpdateLog ("failed: " + $err)
        try {
            if ($null -ne $restartProc) {
                Stop-Process -Id $restartProc.Id -Force -ErrorAction SilentlyContinue
                Start-Sleep -Milliseconds 500
            }
        } catch { }
        Restore-Backup $appDirFull $backup $created $backedUp
        try { Remove-Item -LiteralPath $pendingMarker -Force -ErrorAction SilentlyContinue } catch { }
        try { Remove-Item -LiteralPath ($pendingMarker + '.tmp') -Force -ErrorAction SilentlyContinue } catch { }
        try { Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue } catch { }
        try { Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue } catch { }
    }

    try {
        if (Test-Path -LiteralPath $RestartExe) {
            Start-Process -FilePath $RestartExe -WorkingDirectory $appDirFull
        }
    } catch { Write-UpdateLog ("restart failed: " + $_.Exception.Message) }
    """;

    private const string RecoverScript = """
    param(
        [int]$ParentPid,
        [string]$AppDir,
        [string]$WorkDir,
        [string]$MarkerPath,
        [string]$RestartExe
    )

    $ErrorActionPreference = 'Stop'

    function Write-UpdateLog([string]$message) {
        try {
            New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
            Add-Content -LiteralPath (Join-Path $WorkDir 'apply.log') -Value ("{0} {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $message) -Encoding UTF8
        } catch { }
    }

    function Test-SafeRelativePath([string]$path) {
        if ([string]::IsNullOrWhiteSpace($path)) { return $false }
        if ($path.StartsWith('/') -or [IO.Path]::IsPathRooted($path)) { return $false }
        if ($path.Contains(':')) { return $false }
        $segments = $path.Replace('\', '/').Split('/')
        foreach ($seg in $segments) {
            if ($seg -eq '' -or $seg -eq '.' -or $seg -eq '..') { return $false }
        }
        $first = $segments[0]
        if ($first.Equals('data', [StringComparison]::OrdinalIgnoreCase)) { return $false }
        return $true
    }

    function Resolve-TargetPath([string]$root, [string]$relative) {
        $normalized = $relative.Replace('/', '\')
        $full = [IO.Path]::GetFullPath((Join-Path $root $normalized))
        $rootFull = [IO.Path]::GetFullPath($root).TrimEnd('\') + '\'
        if (-not $full.StartsWith($rootFull, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Unsafe path: $relative"
        }
        return $full
    }

    $appDirFull = [IO.Path]::GetFullPath($AppDir).TrimEnd('\')
    $workDirFull = [IO.Path]::GetFullPath($WorkDir).TrimEnd('\')
    $shouldRestart = $false

    try {
        Wait-Process -Id $ParentPid -Timeout 45 -ErrorAction SilentlyContinue
    } catch { }
    Start-Sleep -Milliseconds 500

    try {
        Write-UpdateLog ("recover start marker=" + $MarkerPath)
        if (-not (Test-Path -LiteralPath $MarkerPath -PathType Leaf)) {
            Write-UpdateLog "recover skipped: marker not found"
            $shouldRestart = $true
        } else {
            $marker = Get-Content -LiteralPath $MarkerPath -Raw -Encoding UTF8 | ConvertFrom-Json
            $backupDir = [string]$marker.backupDirectory
            if ([string]::IsNullOrWhiteSpace($backupDir)) { throw 'backupDirectory missing in marker' }
            $backupFull = [IO.Path]::GetFullPath($backupDir).TrimEnd('\')
            $workRootFull = $workDirFull + '\'
            if (-not ($backupFull + '\').StartsWith($workRootFull, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Unsafe backup path: $backupDir"
            }
            if (-not (Test-Path -LiteralPath $backupFull -PathType Container)) {
                throw "Backup not found: $backupFull"
            }

            foreach ($rel in @($marker.created)) {
                $r = [string]$rel
                if (-not (Test-SafeRelativePath $r)) { continue }
                for ($attempt = 0; $attempt -lt 3; $attempt++) {
                    try {
                        $dest = Resolve-TargetPath $appDirFull ($r.Replace('/', '\'))
                        if (Test-Path -LiteralPath $dest -PathType Leaf) {
                            Remove-Item -LiteralPath $dest -Force -ErrorAction Stop
                        }
                        break
                    } catch {
                        if ($attempt -eq 2) { Write-UpdateLog ("recover remove failed: " + $r + " " + $_.Exception.Message) }
                        else { Start-Sleep -Milliseconds 300 }
                    }
                }
            }

            foreach ($rel in @($marker.backedUp)) {
                $r = [string]$rel
                if (-not (Test-SafeRelativePath $r)) { continue }
                for ($attempt = 0; $attempt -lt 3; $attempt++) {
                    try {
                        $src = Resolve-TargetPath $backupFull ($r.Replace('/', '\'))
                        $dest = Resolve-TargetPath $appDirFull ($r.Replace('/', '\'))
                        if (Test-Path -LiteralPath $src -PathType Leaf) {
                            $destDir = Split-Path -Parent $dest
                            if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory -Force -Path $destDir | Out-Null }
                            Copy-Item -LiteralPath $src -Destination $dest -Force -ErrorAction Stop
                        }
                        break
                    } catch {
                        if ($attempt -eq 2) { Write-UpdateLog ("recover copy failed: " + $r + " " + $_.Exception.Message) }
                        else { Start-Sleep -Milliseconds 300 }
                    }
                }
            }

            try { Remove-Item -LiteralPath $MarkerPath -Force -ErrorAction SilentlyContinue } catch { }
            try { Remove-Item -LiteralPath ($MarkerPath + '.tmp') -Force -ErrorAction SilentlyContinue } catch { }
            try { Remove-Item -LiteralPath $backupFull -Recurse -Force -ErrorAction SilentlyContinue } catch { }
            Write-UpdateLog "recover success"
            $shouldRestart = $true
        }
    } catch {
        Write-UpdateLog ("recover failed: " + $_.Exception.Message)
    }

    if ($shouldRestart) {
        try {
            if (Test-Path -LiteralPath $RestartExe) {
                Start-Process -FilePath $RestartExe -WorkingDirectory $appDirFull
            }
        } catch { Write-UpdateLog ("recover restart failed: " + $_.Exception.Message) }
    }
    """;
}
