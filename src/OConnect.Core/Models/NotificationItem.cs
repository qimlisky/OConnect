using System.Collections.ObjectModel;
using OConnect.Core.Infrastructure;

namespace OConnect.Core.Models;

/// <summary>一条手机通知（对应原版 commonnotification.json 的字段子集）。</summary>
public sealed class NotificationItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// 手机端给这条通知的稳定身份（<c>notificationKey</c> / <c>notificationId</c>）；为空表示手机没给。
    ///
    /// <para>[!] 判重必须用它，不能用「AppName|Title|Text」：同一条通知在手机上
    /// 「标题文案改了」「进度变了」都会整条重推，按内容算就是一个新通知。
    /// 2026-11-21 的日志里夸克那条就是这样弹了两次：
    /// 先「有更新！《【动态壁纸库】》」，8ms 后又「有更新！《【视频壁纸库】》」，通知 id 是同一个。</para>
    ///
    /// <para>为什么不直接用 <see cref="Id"/>：手机没给 id 时 <see cref="Id"/> 是本地随机 GUID，
    /// 每帧都不一样，拿它判重等于不判重。</para>
    /// </summary>
    public string? SourceKey { get; set; }

    /// <summary>应用名，如「微信」。</summary>
    public string AppName { get; set; } = string.Empty;

    public string PackageName { get; set; } = string.Empty;

    /// <summary>
    /// 通知页展示用的应用名：手机没给应用名、只给了包名时，不要把包名再当应用名显示。
    /// （<see cref="AppName"/> 本身可能被手机帧的包名兜底填满，见 DataBusProtocol。
    /// 这里只影响展示，日志/判重仍用原始字段。）
    /// </summary>
    public string DisplayAppName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(AppName))
            {
                return string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(PackageName)
                && string.Equals(AppName, PackageName, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            return AppName;
        }
    }

    public string Title { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// 应用图标（手机端 <c>headerView.smallIconByteStr</c> 解出的 PNG 字节，105×105 左右）。
    /// 真机帧里本来就是 base64，只是每 76 字符插了换行，解码前要清掉空白。
    /// </summary>
    public byte[]? IconBytes { get; set; }

    public bool HasIcon => IconBytes is { Length: > 0 };

    public string DeviceId { get; set; } = string.Empty;

    public DateTimeOffset PostedAt { get; set; } = DateTimeOffset.Now;

    public bool IsRead { get; set; }

    public string TimeText => PostedAt.LocalDateTime.ToString("HH:mm");

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title)
        ? (string.IsNullOrWhiteSpace(DisplayAppName) ? "通知" : DisplayAppName)
        : Title;

    public string Summary => string.IsNullOrWhiteSpace(Text) ? DisplayTitle : $"{DisplayTitle} · {Text}";
}

/// <summary>
/// 通知中心：接收手机侧推送来的通知，保留最近 N 条供 UI 展示。
/// 手机端推送走局域网 HTTP（见 LanLinkService 的 /api/notification），不经过任何云服务。
/// </summary>
public sealed class NotificationCenter
{
    private const int MaxItems = 200;

    private readonly object _gate = new();
    private readonly ObservableCollection<NotificationItem> _items = new();

    public ObservableCollection<NotificationItem> Items => _items;

    public int UnreadCount
    {
        get
        {
            lock (_gate)
            {
                return _items.Count(i => !i.IsRead);
            }
        }
    }

    public event EventHandler<NotificationItem>? Arrived;

    public void Add(NotificationItem item)
    {
        if (item.PostedAt == default)
        {
            item.PostedAt = DateTimeOffset.Now;
        }

        // 通知通常从 HTTP 线程进来，而 Items 绑定在 UI 上，必须回到 UI 线程改集合
        UiThread.Post(() =>
        {
            lock (_gate)
            {
                _items.Insert(0, item);
                while (_items.Count > MaxItems)
                {
                    _items.RemoveAt(_items.Count - 1);
                }
            }
        });

        Arrived?.Invoke(this, item);
        LogService.Current.Debug("Notify", $"收到通知：{item.AppName} / {item.DisplayTitle}");
    }

    public void Clear()
    {
        UiThread.Post(() =>
        {
            lock (_gate)
            {
                _items.Clear();
            }
        });
    }

    public IReadOnlyList<NotificationItem> Snapshot()
    {
        lock (_gate)
        {
            return _items.ToList();
        }
    }
}
