using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using OHelper.Core.Infrastructure;
using OHelper.Core.Models;

namespace OHelper.Core.Transfer;

/// <summary>
/// 传输队列：上传/下载、并发控制、暂停/续传、进度与速度统计。
/// 手机走 OPPO 官方传输处理器（<see cref="OfficialUploadHandler"/> /
/// <see cref="OfficialDownloadHandler"/>）；非官方对端保留 HTTP <c>/api/upload</c>、
/// <c>/api/download</c> 路径。
///
/// 线程约定：所有对 <see cref="TransferTask"/> 属性的写入都通过 <see cref="UiThread"/> 回到 UI 线程，
/// 因为 TransferTask 直接绑定在列表里；后台线程只持有一份本地计数。
/// </summary>
public sealed class TransferManager : IAsyncDisposable
{
    private const string PauseMarker = "__paused__";

    /// <summary>执行体收到的取消请求类型；None 表示没有显式请求（按取消处理）。</summary>
    private enum CancelRequest
    {
        None = 0,
        Pause = 1,
        Cancel = 2,
    }

    /// <summary>连续两个官方上传任务之间的间隔，等手机端释放上一轮 OShare 上传会话。</summary>
    private static readonly TimeSpan OfficialUploadQueueGap = TimeSpan.FromMilliseconds(1200);

    private readonly LogService _log;
    private readonly SettingsService _settings;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate;
    private readonly object _sync = new();
    private readonly List<TransferTask> _known = new();
    private readonly Dictionary<string, CancellationTokenSource> _cancellations = new();
    private readonly Dictionary<string, CancelRequest> _cancelRequests = new();
    private readonly Dictionary<string, Action> _externalCancels = new();

    public TransferManager(LogService log, SettingsService settings)
    {
        _log = log;
        _settings = settings;
        // 官方 OShare 文件队列按同一方向串行（asyncQueueMax=1）设计；
        // 多文件并发时手机侧会话/状态会互相顶掉，这里固定只允许一个任务运行。
        _gate = new SemaphoreSlim(1, 1);

        _http = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.Add("User-Agent", "OHelper-WinUI/1.0");
    }

    /// <summary>供 UI 绑定的集合（只在 UI 线程改动）。</summary>
    public ObservableCollection<TransferTask> Tasks { get; } = new();

    public event EventHandler<TransferTask>? TaskCompleted;

    public event EventHandler<TransferTask>? TaskFailed;

    /// <summary>
    /// 官方传输处理器：任务带 <see cref="TransferTask.UseOfficialTransfer"/> 时由它执行下载
    /// （wss <c>/websocket</c> 发 <c>downloadRequest</c> + 逐文件 HTTPS <c>/download</c>）。
    /// 原来那条 <c>/api/download</c> 是本项目自造的局域网 HTTP，真机手机上没有这个口子。
    /// </summary>
    public Func<TransferTask, CancellationToken, Task>? OfficialDownloadHandler { get; set; }

    /// <summary>
    /// PC → 手机官方上传处理器：手机（<see cref="DeviceInfo.IsPhone"/>）的上传任务由它执行
    /// （PC 起 wss 服务端 + 019C <c>serverstart</c>，手机回连后 GET <c>/download</c>）。
    /// </summary>
    public Func<TransferTask, CancellationToken, Task>? OfficialUploadHandler { get; set; }

    public int ActiveCount
    {
        get
        {
            lock (_sync)
            {
                return _known.Count(t => t.State == TransferState.Running);
            }
        }
    }

    public TransferTask EnqueueUpload(DeviceInfo device, string localPath, string remoteDir = "")
    {
        var info = new FileInfo(localPath);
        var task = new TransferTask
        {
            FileName = info.Name,
            LocalPath = info.FullName,
            RemotePath = string.IsNullOrEmpty(remoteDir) ? info.Name : $"{remoteDir.TrimEnd('/')}/{info.Name}",
            Direction = TransferDirection.Upload,
            UseOfficialTransfer = device.IsPhone,
            DeviceId = device.Id,
            DeviceName = device.DisplayName,
            DeviceBaseUrl = device.BaseUrl,
            TotalBytes = info.Length,
        };

        Add(task);

        // 2026-11-27 投放窗 0% 取证：把真正的目标地址写进日志，
        // 一眼能看出是不是又打到了手机的 ONet 端口（10152）。
        _log.Info("Transfer", $"上传目标 {device.BaseUrl}，入队 {task.FileName}（{info.Length} B）");
        return task;
    }

    /// <summary>
    /// 加入一个下载任务。<paramref name="official"/> = true 时走官方 OShare 链路，
    /// 且 <paramref name="remoteFileId"/> 必须现在就给（<see cref="Add"/> 会立刻起执行体，
    /// 事后再补 flag 会有竞态 —— 之前就是这样写才是“入队即失败”的原因）。
    /// </summary>
    public TransferTask EnqueueDownload(
        DeviceInfo device,
        RemoteEntry entry,
        string? localDirectory = null,
        bool official = false,
        string remoteFileId = "")
    {
        var directory = Path.GetFullPath(localDirectory ?? _settings.Current.DownloadFolder);
        Directory.CreateDirectory(directory);

        // 远端文件名不可信：去掉路径成分并处理保留名，且不覆盖已有文件。
        var safeName = TransferPathGuard.SanitizeFileName(entry.Name);
        var localPath = TransferPathGuard.MakeUniquePath(directory, safeName);

        var task = new TransferTask
        {
            FileName = safeName,
            RemoteName = string.IsNullOrEmpty(entry.RawName) ? entry.Name : entry.RawName,
            LocalPath = localPath,
            RemotePath = entry.RelativePath,
            Direction = TransferDirection.Download,
            DeviceId = device.Id,
            DeviceName = device.DisplayName,
            DeviceBaseUrl = device.BaseUrl,
            TotalBytes = entry.Size,
            UseOfficialTransfer = official,
            RemoteFileId = remoteFileId,
        };

        Add(task);
        return task;
    }

    public void Pause(string id)
    {
        var task = Find(id);
        if (task is null || task.State != TransferState.Running)
        {
            return;
        }

        lock (_sync)
        {
            if (!_cancellations.TryGetValue(id, out var cts))
            {
                return;
            }

            // 已经发出取消请求时不能再被暂停覆盖（中断先于暂停落地的竞态）
            if (_cancelRequests.TryGetValue(id, out var requested) && requested == CancelRequest.Cancel)
            {
                return;
            }

            // 标记为用户暂停：执行体据此把状态置为 Paused 而不是 Canceled
            _cancelRequests[id] = CancelRequest.Pause;
            task.Error = PauseMarker;
            cts.Cancel();
        }
    }

    public void Resume(string id)
    {
        var task = Find(id);
        if (task is null || task.IsPhonePush
            || task.State is not (TransferState.Paused or TransferState.Failed))
        {
            return;
        }

        task.Error = string.Empty;
        task.State = TransferState.Queued;
        Start(task, task.TransferredBytes);
    }

    public void Cancel(string id)
    {
        var task = Find(id);
        if (task is null)
        {
            return;
        }

        // 暂停后的任务已经走完一次取消链路，_cancellations 里没有 CTS；
        // 再点「中断」必须直接落成 Canceled，否则会停在 Paused 不动。
        if (task.State == TransferState.Paused)
        {
            task.Error = string.Empty;
            task.State = TransferState.Canceled;
            task.FinishedAt = DateTimeOffset.Now;
            return;
        }

        Action? externalCancel = null;
        lock (_sync)
        {
            if (!_externalCancels.TryGetValue(id, out externalCancel)
                && _cancellations.TryGetValue(id, out var cts))
            {
                // 暂停请求已发出但执行体还没落到 Paused 时点了中断：取消优先，
                // 把请求改为 Cancel 并清掉暂停标记，避免任务最终停在 Paused。
                _cancelRequests[id] = CancelRequest.Cancel;
                if (task.Error == PauseMarker)
                {
                    task.Error = string.Empty;
                }

                cts.Cancel();
                return;
            }
        }

        if (externalCancel is not null)
        {
            externalCancel();
            return;
        }

        // 还在排队、没有 CTS 的任务直接标记取消
        if (task.State is TransferState.Queued)
        {
            task.State = TransferState.Canceled;
            task.FinishedAt = DateTimeOffset.Now;
        }
    }

    public void Retry(string id)
    {
        var task = Find(id);
        if (task is null || task.IsPhonePush)
        {
            return;
        }

        task.TransferredBytes = 0;
        task.Error = string.Empty;
        task.State = TransferState.Queued;
        Start(task, 0);
    }

    /// <summary>
    /// 登记一条「手机主动推送（sendRequest）」任务。实际接收由 <see cref="OShareTransferClient"/>
    /// 在 AppHost 的接收循环里完成，不走本类的执行队列；这里只负责让传输任务页能看到进度/结果。
    /// </summary>
    public TransferTask TrackPhonePush(
        string fileName,
        string deviceId,
        string deviceName,
        string deviceBaseUrl,
        string localPath,
        long totalBytes,
        Action cancel)
    {
        var task = new TransferTask
        {
            FileName = string.IsNullOrWhiteSpace(fileName) ? "手机发来的文件" : fileName,
            LocalPath = localPath ?? string.Empty,
            Direction = TransferDirection.Download,
            DeviceId = deviceId ?? string.Empty,
            DeviceName = string.IsNullOrWhiteSpace(deviceName) ? "手机" : deviceName,
            DeviceBaseUrl = deviceBaseUrl ?? string.Empty,
            TotalBytes = Math.Max(0, totalBytes),
            UseOfficialTransfer = true,
            IsPhonePush = true,
            State = TransferState.Running,
            StartedAt = DateTimeOffset.Now,
        };

        lock (_sync)
        {
            _known.Add(task);
            _externalCancels[task.Id] = cancel;
        }

        UiThread.Post(() => Tasks.Insert(0, task));
        _log.Info("Transfer", $"手机推送已记录：{LogSensitive.Text(task.FileName)}"
                            + $"（{TransferTask.FormatSize(task.TotalBytes)}）");
        return task;
    }

    public void UpdatePhonePush(TransferTask task, long transferred, long totalBytes, double speedBytesPerSecond)
    {
        UiThread.Post(() =>
        {
            if (task.State != TransferState.Running)
            {
                return;
            }

            if (totalBytes > 0)
            {
                task.TotalBytes = totalBytes;
            }

            task.TransferredBytes = Math.Max(0, transferred);
            task.SpeedBytesPerSecond = Math.Max(0, speedBytesPerSecond);
        });
    }

    public void CompletePhonePush(TransferTask task, IReadOnlyList<string> savedPaths, long totalBytes)
    {
        lock (_sync)
        {
            _externalCancels.Remove(task.Id);
        }

        var actualTotal = totalBytes;
        if (actualTotal <= 0)
        {
            foreach (var path in savedPaths)
            {
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists)
                    {
                        actualTotal += info.Length;
                    }
                }
                catch
                {
                    // 统计失败不影响任务完成
                }
            }
        }

        UiThread.Post(() =>
        {
            if (savedPaths.Count == 1 && !string.IsNullOrWhiteSpace(savedPaths[0]))
            {
                task.LocalPath = savedPaths[0];
                var actualName = Path.GetFileName(savedPaths[0]);
                if (!string.IsNullOrWhiteSpace(actualName))
                {
                    task.FileName = actualName;
                }
            }

            if (actualTotal > 0)
            {
                task.TotalBytes = actualTotal;
            }

            task.TransferredBytes = Math.Max(task.TotalBytes, task.TransferredBytes);
            task.SpeedBytesPerSecond = 0;
            task.State = TransferState.Completed;
            task.FinishedAt = DateTimeOffset.Now;
        });
        _log.Info("Transfer", $"手机推送任务完成：{LogSensitive.Text(task.FileName)}"
                            + $"（{savedPaths.Count} 个文件，{TransferTask.FormatSize(actualTotal)}）");
        TaskCompleted?.Invoke(this, task);
    }

    public void FailPhonePush(TransferTask task, Exception error, bool canceled)
    {
        lock (_sync)
        {
            _externalCancels.Remove(task.Id);
        }

        UiThread.Post(() =>
        {
            task.SpeedBytesPerSecond = 0;
            task.FinishedAt = DateTimeOffset.Now;
            if (canceled)
            {
                task.Error = string.Empty;
                task.State = TransferState.Canceled;
            }
            else
            {
                task.Error = Describe(error);
                task.State = TransferState.Failed;
            }
        });

        if (canceled)
        {
            _log.Info("Transfer", $"手机推送任务已取消：{LogSensitive.Text(task.FileName)}");
        }
        else
        {
            _log.Exception("Transfer", error, $"手机推送任务失败：{LogSensitive.Text(task.FileName)}");
            TaskFailed?.Invoke(this, task);
        }
    }

    public void Remove(string id)
    {
        TransferTask? task;
        lock (_sync)
        {
            task = _known.FirstOrDefault(t => t.Id == id);
        }

        if (task is null)
        {
            return;
        }

        if (task.State == TransferState.Running)
        {
            Cancel(id);
        }

        lock (_sync)
        {
            _known.Remove(task);
        }

        UiThread.Post(() => Tasks.Remove(task));
    }

    public void ClearFinished()
    {
        List<TransferTask> finished;
        lock (_sync)
        {
            finished = _known.Where(t => t.IsFinished).ToList();
            foreach (var task in finished)
            {
                _known.Remove(task);
            }
        }

        UiThread.Post(() =>
        {
            foreach (var task in finished)
            {
                Tasks.Remove(task);
            }
        });
    }

    private void Add(TransferTask task)
    {
        lock (_sync)
        {
            _known.Add(task);
        }

        UiThread.Post(() => Tasks.Insert(0, task));
        _log.Info("Transfer", $"已入队 {task.DirectionText}：{LogSensitive.Text(task.FileName)}（{TransferTask.FormatSize(task.TotalBytes)}）");
        Start(task, 0);
    }

    private TransferTask? Find(string id)
    {
        lock (_sync)
        {
            return _known.FirstOrDefault(t => t.Id == id);
        }
    }

    private void Start(TransferTask task, long resumeOffset)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _gate.WaitAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            var cts = new CancellationTokenSource();
            lock (_sync)
            {
                _cancellations[task.Id] = cts;
                _cancelRequests.Remove(task.Id);
            }

            try
            {
                if (task.State is TransferState.Canceled)
                {
                    return;
                }

                await ExecuteAsync(task, cts.Token, resumeOffset).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                CancelRequest requested;
                lock (_sync)
                {
                    _cancelRequests.TryGetValue(task.Id, out requested);
                }

                if (requested == CancelRequest.Pause)
                {
                    SetTaskState(task, TransferState.Paused, clearError: true);
                    _log.Info("Transfer", $"已暂停：{task.FileName}");
                }
                else
                {
                    SetTaskState(task, TransferState.Canceled, clearError: true);
                    _log.Info("Transfer", $"已取消：{task.FileName}");
                }
            }
            catch (Exception ex)
            {
                var message = Describe(ex);
                UiThread.Post(() =>
                {
                    task.Error = message;
                    task.State = TransferState.Failed;
                    task.FinishedAt = DateTimeOffset.Now;
                    task.SpeedBytesPerSecond = 0;
                });

                _log.Exception("Transfer", ex, $"传输失败：{LogSensitive.Text(task.FileName)}");
                TaskFailed?.Invoke(this, task);
            }
            finally
            {
                lock (_sync)
                {
                    _cancellations.Remove(task.Id);
                    _cancelRequests.Remove(task.Id);
                }

                // 官方 OShare 上传每个任务都会起停一个本地服务端；连续任务之间留出间隔，
                // 让手机侧先释放上一轮上传会话，再发下一个 serverstart，避免第二个文件等待回连超时。
                if (task.UseOfficialTransfer && task.Direction == TransferDirection.Upload)
                {
                    try
                    {
                        await Task.Delay(OfficialUploadQueueGap).ConfigureAwait(false);
                    }
                    catch
                    {
                        // 忽略
                    }
                }

                try
                {
                    _gate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // 忽略
                }
            }
        });
    }

    private async Task ExecuteAsync(TransferTask task, CancellationToken ct, long resumeOffset)
    {
        UiThread.Post(() =>
        {
            task.State = TransferState.Running;
            task.StartedAt ??= DateTimeOffset.Now;
            task.FinishedAt = null;
            task.Error = string.Empty;
        });

        if (task.Direction == TransferDirection.Upload)
        {
            await UploadAsync(task, ct).ConfigureAwait(false);
        }
        else
        {
            await DownloadAsync(task, ct, resumeOffset).ConfigureAwait(false);
        }

        var finalSize = task.TotalBytes;
        var finalTransferred = task.TransferredBytes;

        UiThread.Post(() =>
        {
            task.SpeedBytesPerSecond = 0;
            if (finalSize > 0)
            {
                task.TransferredBytes = finalSize;
            }
            else if (finalTransferred > 0)
            {
                task.TotalBytes = finalTransferred;
            }

            task.State = TransferState.Completed;
            task.FinishedAt = DateTimeOffset.Now;
        });

        _log.Info("Transfer", $"完成：{LogSensitive.Text(task.FileName)}（{TransferTask.FormatSize(Math.Max(finalTransferred, finalSize))}）");
        TaskCompleted?.Invoke(this, task);
    }

    private async Task UploadAsync(TransferTask task, CancellationToken ct)
    {
        if (task.UseOfficialTransfer)
        {
            var handler = OfficialUploadHandler
                          ?? throw new InvalidOperationException("官方上传处理器未接线（FilesViewModel 构造函数里设置）");
            await handler(task, ct).ConfigureAwait(false);
            return;
        }

        var fileInfo = new FileInfo(task.LocalPath);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException("本地文件不存在", task.LocalPath);
        }

        var total = fileInfo.Length;
        UiThread.Post(() =>
        {
            task.TotalBytes = total;
            task.TransferredBytes = 0;
        });

        var remoteDirectory = Path.GetDirectoryName(task.RemotePath)?.Replace('\\', '/') ?? string.Empty;
        var url = $"{task.DeviceBaseUrl.TrimEnd('/')}/api/upload" +
                  $"?name={Uri.EscapeDataString(task.FileName)}&path={Uri.EscapeDataString(remoteDirectory)}";

        await using var fileStream = new FileStream(
            fileInfo.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);

        var stopwatch = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;
        long lastBytes = 0;
        var lastPublished = 0L;

        using var progressStream = new ProgressStream(fileStream, bytes =>
        {
            if (stopwatch.Elapsed - lastReport < TimeSpan.FromMilliseconds(500))
            {
                return;
            }

            var elapsed = (stopwatch.Elapsed - lastReport).TotalSeconds;
            var speed = elapsed > 0 ? (bytes - lastBytes) / elapsed : 0;
            lastBytes = bytes;
            lastReport = stopwatch.Elapsed;

            if (bytes != lastPublished)
            {
                lastPublished = bytes;
                UiThread.Post(() =>
                {
                    task.TransferredBytes = bytes;
                    task.SpeedBytesPerSecond = speed;
                });
            }
        });

        using var content = new StreamContent(progressStream, 81920);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"对端拒绝上传（HTTP {(int)response.StatusCode}）：{Trim(body)}");
        }
    }

    private async Task DownloadAsync(TransferTask task, CancellationToken ct, long resumeOffset)
    {
        if (task.UseOfficialTransfer)
        {
            var handler = OfficialDownloadHandler
                          ?? throw new InvalidOperationException("官方传输处理器未接线（FilesViewModel 构造函数里设置）");
            await handler(task, ct).ConfigureAwait(false);
            return;
        }

        var targetPath = task.LocalPath;
        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var offset = resumeOffset < 0 ? 0 : resumeOffset;
        if (task.TotalBytes > 0 && offset > task.TotalBytes)
        {
            offset = 0;
        }

        var url = $"{task.DeviceBaseUrl.TrimEnd('/')}/api/download?path={Uri.EscapeDataString(task.RemotePath)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
        }

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"对端拒绝下载（HTTP {(int)response.StatusCode}）");
        }

        if (response.StatusCode == System.Net.HttpStatusCode.OK)
        {
            // 对端不支持断点续传：从头开始
            offset = 0;
        }

        var contentLength = response.Content.Headers.ContentLength;
        var knownTotal = contentLength is > 0 ? offset + contentLength.Value : task.TotalBytes;

        UiThread.Post(() =>
        {
            task.TotalBytes = knownTotal;
            task.TransferredBytes = offset;
        });

        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var destination = new FileStream(
            targetPath,
            offset > 0 ? FileMode.OpenOrCreate : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            81920,
            useAsync: true);

        if (offset > 0)
        {
            destination.Seek(offset, SeekOrigin.Begin);
        }

        var buffer = new byte[81920];
        var stopwatch = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;
        long lastBytes = offset;
        var transferred = offset;
        var lastPublished = offset;

        while (true)
        {
            var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            transferred += read;

            if (stopwatch.Elapsed - lastReport < TimeSpan.FromMilliseconds(500))
            {
                continue;
            }

            var elapsed = (stopwatch.Elapsed - lastReport).TotalSeconds;
            var speed = elapsed > 0 ? (transferred - lastBytes) / elapsed : 0;
            lastBytes = transferred;
            lastReport = stopwatch.Elapsed;

            var snapshot = transferred;
            if (snapshot != lastPublished)
            {
                lastPublished = snapshot;
                UiThread.Post(() =>
                {
                    task.TransferredBytes = snapshot;
                    task.SpeedBytesPerSecond = speed;
                });
            }
        }

        await destination.FlushAsync(ct).ConfigureAwait(false);

        var finalSnapshot = transferred;
        UiThread.Post(() =>
        {
            task.TransferredBytes = finalSnapshot;
            if (task.TotalBytes <= 0)
            {
                task.TotalBytes = finalSnapshot;
            }
        });
    }

    private static void SetTaskState(TransferTask task, TransferState state, bool clearError = false)
    {
        UiThread.Post(() =>
        {
            task.State = state;
            if (clearError)
            {
                task.Error = string.Empty;
            }

            task.SpeedBytesPerSecond = 0;
            if (state == TransferState.Canceled)
            {
                task.FinishedAt = DateTimeOffset.Now;
            }
            else if (state == TransferState.Paused)
            {
                task.FinishedAt = null;
            }
        });
    }

    private static string Describe(Exception ex)
    {
        return ex switch
        {
            HttpRequestException => $"无法连接对端：{ex.Message}",
            TaskCanceledException => "连接超时",
            FileNotFoundException notFound => notFound.Message,
            UnauthorizedAccessException => $"没有写入权限：{ex.Message}",
            _ => $"{ex.GetType().Name}: {ex.Message}",
        };
    }

    private static string Trim(string text, int max = 160)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= max ? text : text[..max] + "…";
    }

    public async ValueTask DisposeAsync()
    {
        List<CancellationTokenSource> all;
        lock (_sync)
        {
            all = _cancellations.Values.ToList();
        }

        foreach (var cts in all)
        {
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch
            {
                // 忽略
            }
        }

        _http.Dispose();
        _gate.Dispose();
        await Task.CompletedTask;
    }
}
