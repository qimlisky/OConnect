using OConnect.Core.Infrastructure;

namespace OConnect.Core.Models;

public enum TransferDirection
{
    Upload = 0,
    Download = 1,
}

public enum TransferState
{
    Queued = 0,
    Running = 1,
    Paused = 2,
    Completed = 3,
    Failed = 4,
    Canceled = 5,
}

/// <summary>
/// 一个传输任务。进度、速度、状态都在这里做计算属性，UI 直接绑定。
/// 对应原版 uploadDownload store + processEventType 的语义。
/// </summary>
public sealed class TransferTask : ObservableObject
{
    private long _transferred;
    private long _total;
    private TransferState _state = TransferState.Queued;
    private string _error = string.Empty;
    private double _speed;
    private DateTimeOffset? _finishedAt;

    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public string FileName { get; set; } = string.Empty;

    /// <summary>
    /// 手机侧的文件名（官方 <c>downloadRequest.files[].name</c>）：手机不给扩展名，
    /// 和落盘用的 <see cref="FileName"/> 可能不同。
    /// </summary>
    public string RemoteName { get; set; } = string.Empty;

    /// <summary>本地完整路径（上传时是源文件，下载时是目标文件）。</summary>
    public string LocalPath { get; set; } = string.Empty;

    /// <summary>对端路径。</summary>
    public string RemotePath { get; set; } = string.Empty;

    /// <summary>手机侧 <c>fileId</c>（官方 HTTPS <c>/download?taskId=&amp;fileId=</c> 需要）。</summary>
    public string RemoteFileId { get; set; } = string.Empty;

    /// <summary>是否走官方 OShare 传输链路（wss <c>/websocket</c> + HTTPS <c>/download</c>）。</summary>
    public bool UseOfficialTransfer { get; set; }

    /// <summary>
    /// 手机主动推送（<c>sendRequest</c>）落到本机时生成的任务：由 OShare 接收循环直接驱动，
    /// 不进 <see cref="OConnect.Core.Transfer.TransferManager"/> 的下载执行队列，因此不支持暂停/继续/重试，
    /// 只能取消或完成后删除。
    /// </summary>
    public bool IsPhonePush { get; set; }

    public TransferDirection Direction { get; set; }

    public string DeviceId { get; set; } = string.Empty;

    public string DeviceName { get; set; } = string.Empty;

    public string DeviceBaseUrl { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;

    public DateTimeOffset? StartedAt { get; set; }

    public long TotalBytes
    {
        get => _total;
        set
        {
            if (SetProperty(ref _total, value))
            {
                RaiseProgress();
            }
        }
    }

    public long TransferredBytes
    {
        get => _transferred;
        set
        {
            if (SetProperty(ref _transferred, value))
            {
                RaiseProgress();
            }
        }
    }

    public TransferState State
    {
        get => _state;
        set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(StateText));
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(IsFinished));
                OnPropertyChanged(nameof(CanPause));
                OnPropertyChanged(nameof(CanResume));
                OnPropertyChanged(nameof(CanCancel));
                OnPropertyChanged(nameof(CanRetry));
                OnPropertyChanged(nameof(CanCancelOrRemove));
                OnPropertyChanged(nameof(CancelActionText));
                OnPropertyChanged(nameof(ShowProgress));
                OnPropertyChanged(nameof(ShowDoneActions));
            }
        }
    }

    public string Error
    {
        get => _error;
        set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    /// <summary>瞬时速度（字节/秒），由传输管理器周期性刷新。</summary>
    public double SpeedBytesPerSecond
    {
        get => _speed;
        set
        {
            if (SetProperty(ref _speed, value))
            {
                OnPropertyChanged(nameof(SpeedText));
                OnPropertyChanged(nameof(RemainingText));
                OnPropertyChanged(nameof(ProgressDetailText));
            }
        }
    }

    public DateTimeOffset? FinishedAt
    {
        get => _finishedAt;
        set => SetProperty(ref _finishedAt, value);
    }

    /// <summary>0..1</summary>
    public double Progress => TotalBytes <= 0 ? 0 : Math.Clamp((double)TransferredBytes / TotalBytes, 0, 1);

    public double ProgressPercent => Math.Round(Progress * 100, 1);

    public bool IsRunning => State == TransferState.Running;

    public bool IsFinished => State is TransferState.Completed or TransferState.Failed or TransferState.Canceled;

    /// <summary>底部传输条：还在排队/传输/暂停时显示进度与状态行。</summary>
    public bool ShowProgress => State is TransferState.Queued or TransferState.Running or TransferState.Paused;

    /// <summary>底部传输条：下载完成时显示「打开 / 打开位置」两个按钮。</summary>
    public bool ShowDoneActions => State == TransferState.Completed && Direction == TransferDirection.Download;

    public bool HasError => !string.IsNullOrEmpty(Error);

    public bool CanPause => !IsPhonePush && State == TransferState.Running;

    public bool CanResume => !IsPhonePush && State is TransferState.Paused or TransferState.Failed;

    public bool CanCancel => State is TransferState.Queued or TransferState.Running or TransferState.Paused;

    /// <summary>
    /// 同一个动作按钮：进行中/排队/暂停时可取消；已完成/失败/已取消时可从列表删除。
    /// 手机侧已经结束时，PC 这边不能把“取消”灰着不放，否则任务会永远卡在列表里。
    /// </summary>
    public bool CanCancelOrRemove => CanCancel || IsFinished;

    public string CancelActionText => IsFinished ? "删除" : "取消";

    public bool CanRetry => !IsPhonePush && State is TransferState.Failed or TransferState.Canceled;

    public string DirectionText => Direction == TransferDirection.Upload ? "上传到手机" : "下载到电脑";

    public string DirectionGlyph => Direction == TransferDirection.Upload ? "\uE898" : "\uE896";

    public string StateText => State switch
    {
        TransferState.Queued => "排队中",
        TransferState.Running => "传输中",
        TransferState.Paused => "已暂停",
        TransferState.Completed => "已完成",
        TransferState.Failed => "失败",
        _ => "已取消",
    };

    public string SizeText => TotalBytes > 0
        ? $"{FormatProgressSize(TransferredBytes)} / {FormatProgressSize(TotalBytes)}"
        : FormatProgressSize(TransferredBytes);

    public string SpeedText => SpeedBytesPerSecond > 0
        ? $"{FormatProgressSize((long)SpeedBytesPerSecond)}/s"
        : "--";

    public string ProgressText => $"{ProgressPercent:0.#}%";

    /// <summary>所有传输条统一显示：速度、已传/总量、百分比。</summary>
    public string ProgressDetailText => $"{SpeedText}  {SizeText}  {ProgressText}";

    /// <summary>剩余时间估算（秒 -> 人类可读）。</summary>
    public string RemainingText
    {
        get
        {
            if (State != TransferState.Running || SpeedBytesPerSecond < 1024 || TotalBytes <= 0)
            {
                return string.Empty;
            }

            var remaining = (TotalBytes - TransferredBytes) / SpeedBytesPerSecond;
            if (remaining < 60)
            {
                return $"剩余 {(int)remaining} 秒";
            }

            if (remaining < 3600)
            {
                return $"剩余 {(int)(remaining / 60)} 分钟";
            }

            return $"剩余 {(int)(remaining / 3600)} 小时";
        }
    }

    public void RaiseProgress()
    {
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(ProgressDetailText));
        OnPropertyChanged(nameof(RemainingText));
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 0)
        {
            return "--";
        }

        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.##} {units[unit]}";
    }

    /// <summary>
    /// 传输进度专用单位：**最小 KB、最大 GB**，不再出现 B/TB。
    /// 用于所有传输条的速度、已传/总量显示，保证各页面格式一致。
    /// </summary>
    public static string FormatProgressSize(long bytes)
    {
        if (bytes < 0)
        {
            return "--";
        }

        string[] units = { "KB", "MB", "GB" };
        double value = Math.Max(0, bytes) / 1024.0;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value:0.#} {units[unit]}" : $"{value:0.##} {units[unit]}";
    }
}
