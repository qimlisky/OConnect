using System.Collections.ObjectModel;
using OHelper.Core.Infrastructure;

namespace OHelper.Core.Models;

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
/// 通知的判重 key：应用 key（包名优先、退化成应用名）和内容 key
/// （<c>应用|SourceKey 或 content|标题|正文</c>）。
/// 通知列表判重、通知记录判重和追加记录都用同一套，避免两边算法漂移。
/// </summary>
public static class NotificationKeys
{
    public static string AppKey(NotificationItem item) =>
        !string.IsNullOrWhiteSpace(item.PackageName)
            ? item.PackageName.Trim()
            : item.AppName.Trim();

    /// <summary>
    /// 同一条通知的稳定 key：手机 notificationKey（没有就用内容） + 应用 + 标题 + 正文。
    /// 手机没给 SourceKey 时不能拿本地随机 Id（10152/46999 各解析一次会得到不同 Id）。
    /// </summary>
    public static string ContentKey(NotificationItem item)
    {
        var appKey = AppKey(item);
        var identity = string.IsNullOrWhiteSpace(item.SourceKey) ? "content" : item.SourceKey!;
        return $"{appKey}|{identity}|{item.Title}|{item.Text}";
    }
}

/// <summary>
/// 通知中心：接收手机侧推送来的通知，保留最近 N 条供 UI 展示。
/// 手机端推送走官方数据通道，不经过任何云服务。
///
/// <para>列表同时是「通知 + 通知记录」的统一视图：启动时由宿主调用 <see cref="LoadHistory"/>
/// 把 <c>data\notifications\</c> 里的加密记录加载进来；新通知进列表时，
/// <see cref="Add"/> 默认会把文本内容写进通知记录（测试通知传 <c>persist: false</c> 不落盘）。</para>
/// </summary>
public sealed class NotificationCenter
{
    /// <summary>内存列表上限（也是启动加载记录的上限）。1 MB 记录文本大致不会超过这个量级。</summary>
    public const int MaxItems = 3000;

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

    public void Add(NotificationItem item, bool persist = true)
    {
        if (item.PostedAt == default)
        {
            item.PostedAt = DateTimeOffset.Now;
        }

        // 通知通常从网络线程进来，而 Items 绑定在 UI 上，必须回到 UI 线程改集合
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

            if (persist)
            {
                NotificationRecordStore.Append(item, NotificationKeys.ContentKey(item));
            }
        });

        Arrived?.Invoke(this, item);
        LogService.Current.Debug("Notify", $"收到通知：{item.AppName} / {item.DisplayTitle}");
    }

    /// <summary>
    /// 启动时加载通知记录（最新在前）。**必须在 UI 线程、且 UI 绑定列表之前调用**：
    /// 直接改底层集合，不逐条触发 UI 刷新。返回加载进来的条数。
    /// </summary>
    public int LoadHistory()
    {
        List<(NotificationItem Item, string Key)> records;
        try
        {
            records = NotificationRecordStore.Load();
        }
        catch (Exception ex)
        {
            LogService.Current.Warn("Notify", "读取通知记录失败：" + ex.Message);
            return 0;
        }

        if (records.Count == 0)
        {
            return 0;
        }

        var loaded = 0;
        lock (_gate)
        {
            // records 是旧 → 新；列表要最新在前，从尾部往回加到上限
            for (var i = records.Count - 1; i >= 0 && loaded < MaxItems; i--)
            {
                _items.Add(records[i].Item);
                loaded++;
            }
        }

        return loaded;
    }

    public void Clear()
    {
        UiThread.Post(() =>
        {
            lock (_gate)
            {
                _items.Clear();
            }

            // 「清空」同时删通知记录，否则重启后记录又会被加载回来
            NotificationRecordStore.Clear();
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
