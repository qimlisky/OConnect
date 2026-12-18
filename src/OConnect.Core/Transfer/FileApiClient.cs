using System.Linq;
using System.Text;
using System.Text.Json;
using OConnect.Core.Models;
using OConnect.Core.Net;
using OConnect.Core.Infrastructure;

namespace OConnect.Core.Transfer;

/// <summary>
/// 一条文件 API 调用的结果（已把官方响应摊平成 <see cref="RemoteEntry"/> 列表）。
///
/// <para>官方响应形状（官方 PC 端脚本 里 <c>#requestRemotePathList#</c> 的判据）：
/// <c>{ statusCode:0, result:{ code:200, data:{ result:[…], total:N } } }</c>。
/// <c>file.list.search</c> 的 <c>data.result</c> 是个对象（path → 文件数组），要摊平。</c></para>
/// </summary>
public sealed class FileApiResult
{
    public string Api { get; init; } = string.Empty;

    public bool Success { get; init; }

    public int StatusCode { get; init; }

    public int Code { get; init; }

    public int Total { get; init; }

    public IReadOnlyList<RemoteEntry> Entries { get; init; } = Array.Empty<RemoteEntry>();

    /// <summary>
    /// 一级菜单（只有 <c>file.root</c> 会填）：官方「图片 / 下载 / 目录 / 回收站…」那排入口，
    /// 点进去才是二级列表（参见 docs\分析-官方文件管理实现-2026-11-20.md）。
    /// </summary>
    public IReadOnlyList<RemoteMenuEntry> Menu { get; init; } = Array.Empty<RemoteMenuEntry>();

    /// <summary>整条响应的原文（诊断用，永远保留）。</summary>
    public string RawJson { get; init; } = string.Empty;

    public string? Error { get; init; }

    public static FileApiResult Failed(string api, string error, string raw = "")
        => new() { Api = api, Success = false, Error = error, RawJson = raw };
}

/// <summary>
/// 文件管理 / 文件传输的官方 JSON API 客户端 —— 走 ONET 通道 <c>0x019C</c>（TCP 46999 DataBus）。
///
/// <para>协议取证（2026-11-20，官方 抓包 官方抓包）：
/// 请求是**明文 JSON**（<c>[2B len][0x019C][0x00][JSON]</c>），响应是 AppCipher 密文
/// （<c>[0x019C][0x04][8B t][GCM 密文][16B tag]</c>，ksc+qcqs 同一套 KDF）。
/// 这些帧由 <see cref="OnetChannel"/> 收发，本类只负责「请求-响应配对」与「JSON → 条目」。</para>
///
/// <para>[!!] 必须用 <b>DataBus 实例</b>（监听 46999 的那个 <c>OnetChannel</c>），
/// 与 <c>ClipboardSyncService</c> 同一个坑：主通道(10152) 永远没有 sink。</para>
/// </summary>
public sealed class FileApiClient
{
    /// <summary>手机内置存储根（官方 file.root 的 filePath / 桶 key 都以它为基）。</summary>
    public const string PhoneStorageRoot = "/storage/emulated/0";

    private readonly LogService _log;
    private readonly OnetChannel _bus;
    private readonly object _lock = new();
    private readonly Dictionary<string, Pending> _pending = new();
    private bool _capabilitySynced;

    public FileApiClient(LogService log, OnetChannel databus)
    {
        _log = log;
        _bus = databus;
        _bus.FileApiJsonReceived += OnJsonReceived;
    }

    /// <summary>对端 12 位 hex PDID（手机 deviceId），来自 DataBus 会话。</summary>
    public string PeerDeviceId => _bus.PeerDeviceId ?? string.Empty;

    /// <summary>
    /// 所有入站 019C 明文（已解密、已解 gzip）——不管有没有配上 pending 都抛一次。
    /// 传输层要监听手机主动下发的 <c>websocket.request{method:"serverstart"}</c>（手机自报传输端口），
    /// 那种帧没有对应的请求，走不了 <see cref="RequestAsync"/> 的配对。
    /// </summary>
    public event Action<string, string>? Inbound;

    public bool HasSession => _bus.HasBusSink || _bus.HasDataBusStream;

    /// <summary>手机是否已确认 WinChannelService 会话（诊断用）。</summary>
    public bool WinChannelConfirmed => _bus.WinChannelReady;

    /// <summary>853 会话是否真建立（没建立时手机静默丢弃所有 file.*，#432）。</summary>
    public bool DataBusEstablished => _bus.DataBusSessionEstablished;

    /// <summary>
    /// 这次会话可能已经废了（file.* 超时）：清掉「已同步」标志，下次调用重新走 init。
    /// 原来超时后重试仍然 cap=0ms 直接跳过 init，等于永远修不回来（#429）。
    /// </summary>
    public void InvalidateCapability() => _capabilitySynced = false;

    /// <summary>
    /// 建立文件管理会话（官方第一条永远是 <c>init.capability.sync</c>，
    /// body 里 <c>fileMgrVersion=2000</c>，且**不带 header/sessionId**）。
    /// </summary>
    public async Task<FileApiResult> EnsureCapabilityAsync(CancellationToken ct = default)
    {
        if (_capabilitySynced)
        {
            return new FileApiResult { Api = "init.capability.sync", Success = true };
        }

        if (!HasSession || PeerDeviceId.Length == 0)
        {
            return FileApiResult.Failed("init.capability.sync", "还没有 DataBus 会话（46999），先连一次设备");
        }

        // 失败退避已删除：init 的回执本身可有可无（官方不等），不存在“失败”状态。
        var deviceId = PeerDeviceId;

        // 官方 抓包：init.capability.sync 是在 **WinChannelService(app:oshare.win.agent) 会话被手机确认之后**
        // 才发的（#954 → 3 帧 → #957）。这里等它一下，避免又把 init 抢在前头发出去。
        //
        // [!] 18:13 现场：把这段等 3s 改成 300ms、init 不等回执之后，file.root 连续两次 8011/8013ms
        // 超时、文件页彻底空着——手机那边在 WinChannel 会话确认前收到 init，后续 file.* 就没有回应（#427）。
        // 所以这里的等待**不能省**，恢复成 3s。
        var waitUntil = DateTime.UtcNow.AddSeconds(3);
        while (!_bus.WinChannelReady && DateTime.UtcNow < waitUntil && !ct.IsCancellationRequested)
        {
            await Task.Delay(25, ct).ConfigureAwait(false);
        }

        if (!_bus.WinChannelReady)
        {
            _log.Warn("Files", "WinChannelService 会话还没建立，仍先尝试发 init.capability.sync（手机可能不回）");
        }

        var body = "{\"fileMgrVersion\":2000,\"deviceId\":\"" + deviceId + "\"}";

        // 官方时序（抓包 逐帧）：#954 手机确认 app:oshare.win.agent 会话 → #957 发 init.capability.sync →
        // **#974 立刻发下一条请求**。官方 PC 端脚本 里也是 sendMsg 之后直接继续、从不 await 回执。
        // 所以这里只等 1s 拿回执做诊断，拿不到也**不算失败**——之前等 5s 判失败，界面就报
        // 「文件管理能力同步失败」，而同一时刻 file.path.list 明明是通的。
        var result = await RequestAsync(
                "init.capability.sync", body, includeHeader: false, sessionId: null, timeoutSeconds: 1, ct: ct)
            .ConfigureAwait(false);

        _capabilitySynced = true;

        if (result.Success)
        {
            _log.Info("Files", $"文件管理能力同步完成（deviceId={deviceId}）：手机已回 init 回执");
        }
        else
        {
            // 回执可有可无：官方自己也不等。记一条 warn 就继续，调用方不再因此中断浏览。
            _log.Warn("Files", $"init.capability.sync 未收到回执（{result.Error}）—— 官方同样不等回执，继续后续 file.* 请求");
        }

        return new FileApiResult { Api = "init.capability.sync", Success = true };
    }

    /// <summary>根目录清单（官方启动时第一条树查询）。body 只有 <c>deviceId</c>。</summary>
    public Task<FileApiResult> RootsAsync(CancellationToken ct = default)
        => RequestAsync("file.root", "{\"deviceId\":\"" + PeerDeviceId + "\"}", ct: ct);

    /// <summary>
    /// 浏览某个目录（官方「路径列表」：<c>file.path.list</c>）。
    /// body 按实测形状构造（与官方 PC 端脚本一致）：<c>{pageNo,pageSize,pageName:"sn",sortOrder:0,filePath,needThumbnail:false}</c>。
    /// </summary>
    public Task<FileApiResult> ListPathAsync(
        string filePath, int pageNo = 1, int pageSize = 200, CancellationToken ct = default)
    {
        var body = "{\"pageNo\":" + pageNo
                 + ",\"pageSize\":" + pageSize
                 + ",\"pageName\":\"sn\",\"sortOrder\":0,\"filePath\":\"" + Escape(filePath ?? string.Empty)
                 + "\",\"needThumbnail\":false}";

        return RequestAsync("file.path.list", body, ct: ct);
    }

    /// <summary>
    /// 递归查一个目录（官方拖拽/搜索用 <c>file.list.search</c>，
    /// body 是 <c>{filePath:[path],folder:true,transfer:true}</c>，返回的是 path → 数组的字典）。
    /// </summary>
    public Task<FileApiResult> SearchFolderAsync(string filePath, CancellationToken ct = default)
    {
        var body = "{\"filePath\":[\"" + Escape(filePath ?? string.Empty) + "\"],\"folder\":true,\"transfer\":true}";
        return RequestAsync("file.list.search", body, ct: ct);
    }

    /// <summary>
    /// 取「可传输」的条目（官方下载/拖拽用的形态：<c>{filePath:[path],folder:false,transfer:true}</c>）。
    ///
    /// <para>为什么要单独一条：<c>file.path.list</c> 的条目**没有 <c>fileId</c>**
    /// （真机 15:53 原文：<c>{dataModified,fileFormat,fileName,filePath,fileSize,fileType,folderItem,lastModifyDate}</c>），
    /// 而官方 <c>/download?taskId=&amp;fileId=</c> 必须带 <c>fileId</c>。
    /// <c>file.category.query</c> / <c>album.set</c> 的条目是**带 fileId 的**
    /// （真机 15:19 原文：<c>{"fileId":1000006454,...}</c>），所以目录里的文件要再问一次这个 api。</para>
    /// </summary>
    public Task<FileApiResult> TransferListAsync(string filePath, CancellationToken ct = default)
        => TransferListManyAsync(new[] { filePath }, ct);

    /// <summary>
    /// 单个文件的详细信息（官方 <c>file.info.search</c>，body 是 <c>{list:[路径]}</c>）。
    ///
    /// <para>为什么需要它：<c>file.list.search{folder:false,transfer:true}</c> 对**目录浏览**里的
    /// 文件经常回空数组（真机 2026-11-28 00:13 实测：整个 BaiduNetdisk 目录的 zip/rar/pdf/exe
    /// 全部命中 <c>[]</c>，不是扩展名问题）。<c>file.info.search</c> 是按路径直接查文件信息，
    /// 官方只用它读修改时间，但返回条目和 <c>file.path.list</c> 同源，可能带 fileId。</para>
    /// </summary>
    public Task<FileApiResult> FileInfoSearchAsync(string filePath, CancellationToken ct = default)
    {
        var body = "{\"list\":[\"" + Escape(filePath) + "\"]}";
        return RequestAsync("file.info.search", body, timeoutSeconds: 4, ct: ct);
    }

    /// <summary>
    /// 一次问一批路径的 <c>fileId</c>（<c>file.list.search</c> 的 <c>filePath</c> 本来就是数组）。
    ///
    /// <para>用途：目录列表一拉回来就把整页文件的 fileId 预取好，点下载时**零往返**；
    /// 老实现是每次下载单独问一次，而这条 api 的超时是 8s —— 那才是「初始化慢」的第二刀。</para>
    /// </summary>
    public Task<FileApiResult> TransferListManyAsync(
        IReadOnlyList<string> filePaths, CancellationToken ct = default)
    {
        var sb = new StringBuilder("{\"filePath\":[");
        for (var i = 0; i < filePaths.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append('"').Append(Escape(filePaths[i] ?? string.Empty)).Append('"');
        }

        sb.Append("],\"folder\":false,\"transfer\":true}");
        return RequestAsync("file.list.search", sb.ToString(), timeoutSeconds: 4, ct: ct);
    }

    /// <summary>最近文件（<c>file.recently.list</c>，body 是 <c>{type,deviceId}</c>）。</summary>
    public Task<FileApiResult> RecentlyAsync(int type = 1, CancellationToken ct = default)
        => RequestAsync("file.recently.list", "{\"type\":" + type + ",\"deviceId\":\"" + PeerDeviceId + "\"}", ct: ct);

    /// <summary>
    /// 按分类分页（<c>file.category.query</c>，官方首页那几个「图片/视频/文档」卡片）。
    ///
    /// <para>body 按实测形状构造官方 抓包（#18199/#19795…）：<c>pageNo/pageSize/pageName/sortOrder/categoryId/
    /// filePath/needThumbnail/deviceId</c>；<b>id=512（按 App）那一档官方用 `categoryName` 传包名</b>
    /// （不是 pkgName），见 #19795 `"categoryId":512,"categoryName":"com.tencent.mm"`。</para>
    /// </summary>
    public Task<FileApiResult> CategoryAsync(
        int categoryId, int pageNo = 1, int pageSize = 2000, int sortOrder = 9,
        string appName = "", CancellationToken ct = default)
    {
        var body = "{\"pageNo\":" + pageNo
                 + ",\"pageSize\":" + pageSize
                 + ",\"pageName\":" + categoryId
                 + ",\"sortOrder\":" + sortOrder
                 + ",\"categoryId\":" + categoryId
                 + (string.IsNullOrEmpty(appName) ? string.Empty : ",\"categoryName\":\"" + Escape(appName) + "\"")
                 + ",\"filePath\":\"\",\"needThumbnail\":false,\"deviceId\":\"" + PeerDeviceId + "\"}";

        return RequestAsync("file.category.query", body, ct: ct);
    }

    /// <summary>
    /// 相册内页（官方 <c>album.set</c>）：看某个相册里的照片。
    ///
    /// <para>逐字取证（官方 PC 端脚本的 <c>#requestRemotePathList#</c>）：
    /// <c>bucketKey</c> 非空时 api 换成 <c>album.set</c>，body = <c>{pageNo,pageSize,bucketKey,needThumbnail:false}</c>；
    /// <c>bucketKey</c> 就是 <c>file.category.query</c> 桶项里的 <c>key</c>（如 <c>DCIM/Camera/</c>）。</para>
    /// </summary>
    public Task<FileApiResult> AlbumAsync(string bucketKey, int pageNo = 1, int pageSize = 2000, CancellationToken ct = default)
    {
        var body = "{\"pageNo\":" + pageNo
                 + ",\"pageSize\":" + pageSize
                 + ",\"bucketKey\":\"" + Escape(bucketKey ?? string.Empty)
                 + "\",\"needThumbnail\":false}";

        return RequestAsync("album.set", body, ct: ct);
    }


    // ── 写操作：file.operate（官方渲染层 6 种 operateType，逐字取证见 docs 分析文档 §4）──
    /// <summary>重命名：<c>operateType:1</c>，source 给完整路径，target 给新显示名（不带路径）。</summary>
    public Task<FileApiResult> RenameAsync(string fullPath, string newDisplayName, CancellationToken ct = default)
    {
        var body = "{\"operateType\":1,\"sourceFileInfo\":[{\"data\":\"" + Escape(fullPath)
                 + "\"}],\"targetFileInfo\":{\"displayName\":\"" + Escape(newDisplayName)
                 + "\"},\"needThumbnail\":false}";

        return RequestAsync("file.operate", body, ct: ct);
    }

    /// <summary>新建文件夹：<c>operateType:2</c>，source 给父目录，target 给文件夹名。</summary>
    public Task<FileApiResult> CreateFolderAsync(string parentPath, string folderName, CancellationToken ct = default)
    {
        var body = "{\"operateType\":2,\"sourceFileInfo\":[{\"data\":\"" + Escape(parentPath)
                 + "\"}],\"targetFileInfo\":{\"displayName\":\"" + Escape(folderName)
                 + "\"},\"needThumbnail\":false}";

        return RequestAsync("file.operate", body, ct: ct);
    }

    /// <summary>
    /// 删除：<c>operateType:5</c>。<paramref name="recycleId"/> 有值时按回收站来源删（<c>option:3</c>），
    /// 否则普通删除（<c>option:2</c>）。
    /// </summary>
    public Task<FileApiResult> DeleteAsync(string fullPath, string? recycleId = null, CancellationToken ct = default)
    {
        // 发送任何删除请求前先在 Core 再校验一次路径（UI 也会校验，这里是第二道闸门）。
        if (!PhoneFileDeleteGuard.TryValidateDeletePath(fullPath, out var safePath, out var pathError))
        {
            throw new ArgumentException(pathError, nameof(fullPath));
        }

        if (!string.IsNullOrEmpty(recycleId))
        {
            if (recycleId.Length > 256 || recycleId.Any(char.IsControl))
            {
                throw new ArgumentException("回收站 recycleId 非法，已阻止删除", nameof(recycleId));
            }
        }

        var source = string.IsNullOrEmpty(recycleId)
            ? "[{\"data\":\"" + Escape(safePath) + "\"}]"
            : "[{\"data\":\"" + Escape(safePath) + "\",\"recycleId\":\"" + Escape(recycleId!) + "\"}]";
        var option = string.IsNullOrEmpty(recycleId) ? 2 : 3;

        var body = "{\"operateType\":5,\"sourceFileInfo\":" + source
                 + ",\"option\":" + option + ",\"needThumbnail\":false}";

        return RequestAsync("file.operate", body, ct: ct);
    }

    /// <summary>回收站恢复：<c>operateType:6</c>，只给 <c>recycleId</c>。</summary>
    public Task<FileApiResult> RestoreAsync(string recycleId, CancellationToken ct = default)
    {
        var body = "{\"operateType\":6,\"sourceFileInfo\":[{\"recycleId\":\"" + Escape(recycleId)
                 + "\"}],\"needThumbnail\":false}";

        return RequestAsync("file.operate", body, ct: ct);
    }

    /// <summary>移动：<c>operateType:4</c>，source 带 displayName，target 给目标目录，<c>conflictPolicy:1</c>。</summary>
    public Task<FileApiResult> MoveAsync(
        string fullPath, string displayName, string targetDir, CancellationToken ct = default)
    {
        var body = "{\"operateType\":4,\"sourceFileInfo\":[{\"data\":\"" + Escape(fullPath)
                 + "\",\"displayName\":\"" + Escape(displayName)
                 + "\"}],\"targetFileInfo\":{\"data\":\"" + Escape(targetDir)
                 + "\"},\"conflictPolicy\":1,\"needThumbnail\":false}";

        return RequestAsync("file.operate", body, ct: ct);
    }

    /// <summary>复制：<c>operateType:3</c>，target 给目标目录，<c>conflictPolicy:3</c>。</summary>
    public Task<FileApiResult> CopyAsync(string fullPath, string targetDir, CancellationToken ct = default)
    {
        var body = "{\"operateType\":3,\"sourceFileInfo\":[{\"data\":\"" + Escape(fullPath)
                 + "\"}],\"targetFileInfo\":{\"data\":\"" + Escape(targetDir)
                 + "\"},\"conflictPolicy\":3,\"needThumbnail\":false}";

        return RequestAsync("file.operate", body, ct: ct);
    }

    /// <summary>
    /// 任意 operateType 的逃生口（先看原文再决定怎么解析）。
    /// 删除（operateType=5）不允许走这里，必须走 <see cref="DeleteAsync"/> 通过
    /// <see cref="PhoneFileDeleteGuard"/> 的路径安全校验。
    /// </summary>
    public async Task<FileApiResult> OperateAsync(string rawBodyJson, CancellationToken ct = default)
    {
        if (ContainsDeleteOperateType(rawBodyJson))
        {
            _log.Warn("Transfer", "已阻止通过 OperateAsync 发送 operateType=5 删除请求，必须使用 DeleteAsync");
            return FileApiResult.Failed("file.operate", "删除操作必须走 DeleteAsync 以通过手机文件删除保护");
        }

        return await RequestAsync("file.operate", rawBodyJson, ct: ct).ConfigureAwait(false);
    }

    private static bool ContainsDeleteOperateType(string? rawBodyJson)
    {
        if (string.IsNullOrWhiteSpace(rawBodyJson))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBodyJson);
            return ContainsDeleteOperateType(doc.RootElement);
        }
        catch (JsonException)
        {
            // 非 JSON 时保持原有行为，由手机侧判定；这里只拦能明确识别为删除的请求。
            return false;
        }
    }

    private static bool ContainsDeleteOperateType(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                foreach (var prop in element.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "operateType", StringComparison.Ordinal))
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Number
                            && prop.Value.TryGetInt32(out var number)
                            && number == 5)
                        {
                            return true;
                        }

                        if (prop.Value.ValueKind == JsonValueKind.String
                            && string.Equals(prop.Value.GetString()?.Trim(), "5", StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    if (ContainsDeleteOperateType(prop.Value))
                    {
                        return true;
                    }
                }

                return false;
            }

            case JsonValueKind.Array:
            {
                foreach (var item in element.EnumerateArray())
                {
                    if (ContainsDeleteOperateType(item))
                    {
                        return true;
                    }
                }

                return false;
            }

            default:
                return false;
        }
    }

    /// <summary>
    /// 发一条「只通知、不等回执」的文件 API。
    ///
    /// <para>官方临时消息（<c>websocket.request serverstart</c>）本来就没有响应帧；
    /// 走 <see cref="RequestAsync"/> 会白等一个超时并落一条 warn。这里只把帧塞进 DataBus。</para>
    /// </summary>
    public Task<bool> SendNotificationAsync(
        string api, string? bodyJson, CancellationToken ct = default)
    {
        var sid = Guid.NewGuid().ToString();
        return _bus.SendFileApiAsync(api, bodyJson, sid, includeHeader: true, ct: ct);
    }

    /// <summary>发一条任意 API（新 API 先走这里看原文，再决定怎么解析）。</summary>
    public async Task<FileApiResult> RequestAsync(
        string api,
        string? bodyJson,
        bool includeHeader = true,
        string? sessionId = null,
        double timeoutSeconds = 8,
        CancellationToken ct = default)
    {
        var sid = sessionId ?? Guid.NewGuid().ToString();
        var pending = new Pending(api);
        var waitEnabled = sessionId is null;   // init.capability.sync 不回 sessionId 时也能配对上

        // 853 没建立、WinChannel（103）也没建立时才快速失败：手机会按 `Session Details not present`
// 静默丢弃，白等 8 秒（19:10 现场每条 file.* 都是 0 帧回应）。
//
// [!] 但不能只看 853：`定案-文件API会话不依赖853` 已定案 —— file.* 走的是
//   `app:oshare.win.agent`（WinChannel）那条会话，只要它建立了就照发。
//   只看 853 会把自己锁死（2026-11-20 犯过一次）。
if (!_bus.DataBusSessionEstablished && !_bus.WinChannelReady)
{
    return FileApiResult.Failed(api, "文件通道服务表还没挂好（853/103 都没建立），正在重连");
}

        // 超时取证：记录这段时间手机入站 JSON 的帧数与前 3 条，用来分清
        // 「手机一帧没回」和「回了但没配上」（#431）。
        var seen = new List<string>();
        Action<string, string> probe = (_, json) =>
        {
            lock (seen)
            {
                if (seen.Count < 3)
                {
                    seen.Add(Shorten(json));
                }
            }
        };
        Inbound += probe;

        lock (_lock)
        {
            _pending[sid] = pending;
        }

        try
        {
            if (!await _bus.SendFileApiAsync(api, bodyJson, sid, includeHeader, ct).ConfigureAwait(false))
            {
                return FileApiResult.Failed(api, "DataBus 会话未就绪（手机还没连到 46999）");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            string? json;
            try
            {
                json = await WaitAsync(pending, sid, waitEnabled, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                int seenCount;
                string seenText;
                lock (seen)
                {
                    seenCount = seen.Count;
                    seenText = string.Join(" ⟂ ", seen);
                }

                _log.Warn("Files", $"{api} 等响应超时（{PeerDeviceId}）—— 手机可能不认这条 api，或 853 会话未就绪");
                HealthLog.Warn(
                    "files-timeout",
                    $"{api} sid={sid[..8]} {timeoutSeconds:0}s 超时；期间手机入站 JSON {seenCount} 帧"
                    + (seenCount > 0 ? $"：{seenText}" : "（一帧都没来）"));
                return FileApiResult.Failed(api, "等响应超时");
            }

            if (string.IsNullOrEmpty(json))
            {
                return FileApiResult.Failed(api, "响应为空");
            }

            return Parse(api, json);
        }
        finally
        {
            Inbound -= probe;
            lock (_lock)
            {
                _pending.Remove(sid);
            }
        }
    }

    // ── 响应配对 ─────────────────────────────────────────────────────────────

    private sealed class Pending
    {
        public Pending(string api)
        {
            Api = api;
            Tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public string Api { get; }

        public TaskCompletionSource<string?> Tcs { get; }
    }

    private Task<string?> WaitAsync(Pending pending, string sid, bool waitEnabled, CancellationToken ct)
    {
        if (!waitEnabled)
        {
            // init.capability.sync：官方不带 sessionId，靠 api 名配对（见 OnJsonReceived 的兜底扫描）。
        }

        _ = sid;
        return pending.Tcs.Task.WaitAsync(ct);
    }

    private void OnJsonReceived(string peer, string json)
    {
        // 先广播给监听者（传输层要用手机自报端口那类“无请求”的帧）
        try
        {
            Inbound?.Invoke(peer, json);
        }
        catch
        {
            // 监听者自己的异常不能影响请求-响应配对
        }

        string? api = null;
        string? sid = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                api = Str(root, "api");
                sid = Str(root, "sessionId");
            }
        }
        catch
        {
            // 不是合法 JSON：也交给「单条 pending」的兜底，让调用方按原文报错。
        }

        Pending? match = null;
        lock (_lock)
        {
            if (sid is not null && _pending.TryGetValue(sid, out var bySid))
            {
                match = bySid;
                _pending.Remove(sid);
            }
            else if (api is not null)
            {
                var sameApi = _pending.Where(kv => kv.Value.Api == api).ToList();
                if (sameApi.Count == 1)
                {
                    match = sameApi[0].Value;
                    _pending.Remove(sameApi[0].Key);
                }
            }
            else if (_pending.Count == 1 && api != "init.capability.sync")
            {
                var only = _pending.First();
                match = only.Value;
                _pending.Remove(only.Key);
            }
        }

        if (match is null)
        {
            // 这一轮排查「手机在哪条帧里报传输端口」全靠它，所以从 Debug 提到 Info
            // （LogService 的 MinimumLevel 是 Info，Debug 根本不会落盘）。
            _log.Info("Files", $"收到未配对的文件 API 帧（{peer}）：{Shorten(json)}");
            return;
        }

        match.Tcs.TrySetResult(json);
    }

    // ── 解析 ────────────────────────────────────────────────────────────────

    private static FileApiResult Parse(string api, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var statusCode = Int(root, "statusCode") ?? 0;
            var resultEl = root.TryGetProperty("result", out var r) ? r : default;
            var code = resultEl.ValueKind == JsonValueKind.Object ? Int(resultEl, "code") ?? 0 : 0;

            JsonElement data = default;
            if (resultEl.ValueKind == JsonValueKind.Object && resultEl.TryGetProperty("data", out var d))
            {
                data = d;
            }

            var entries = new List<RemoteEntry>();
            var menu = new List<RemoteMenuEntry>();
            var total = 0;

            var dataObj = data;
            if (dataObj.ValueKind == JsonValueKind.String)
            {
                // data 有时是「字符串化的 JSON」（官方 file.list.search 就这形状）。
                try
                {
                    using var inner = JsonDocument.Parse(dataObj.GetString() ?? "{}");
                    dataObj = inner.RootElement.Clone();
                }
                catch
                {
                    dataObj = default;
                }
            }

            if (dataObj.ValueKind == JsonValueKind.Object)
            {
                total = Int(dataObj, "total") ?? 0;

                if (dataObj.TryGetProperty("result", out var list))
                {
                    Collect(list, entries);
                }
                else
                {
                    // file.list.search：{"/sdcard/DCIM":[{…},{…}], "/sdcard/Documents":[…]}
                    foreach (var prop in dataObj.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            Collect(prop.Value, entries);
                        }
                        else if (prop.Value.ValueKind == JsonValueKind.Object)
                        {
                            try
                            {
                                AddEntry(prop.Value, entries);
                            }
                            catch
                            {
                                // 跳过这一条
                            }
                        }
                    }
                }
            }
            else if (dataObj.ValueKind == JsonValueKind.Array)
            {
                Collect(dataObj, entries);
            }
            else if (resultEl.ValueKind == JsonValueKind.Object && resultEl.TryGetProperty("result", out var flat))
            {
                Collect(flat, entries);
            }

            var ok = statusCode == 0 && (code == 200 || code == 0);

            // file.root：官方把 data（或 data.result）的数组直接当成「一级菜单」
            if (api == "file.root")
            {
                if (dataObj.ValueKind == JsonValueKind.Array)
                {
                    CollectMenu(dataObj, menu);
                }
                else if (dataObj.ValueKind == JsonValueKind.Object && dataObj.TryGetProperty("result", out var mr))
                {
                    CollectMenu(mr, menu);
                }
            }

            return new FileApiResult
            {
                Api = api,
                Success = ok,
                StatusCode = statusCode,
                Code = code,
                Total = total > 0 ? total : entries.Count,
                Entries = entries,
                Menu = menu,
                RawJson = json,
                Error = ok ? null : $"statusCode={statusCode}, code={code}",
            };
        }
        catch (JsonException ex)
        {
            return FileApiResult.Failed(api, "响应不是合法 JSON：" + ex.Message, json);
        }
        catch (Exception ex)
        {
            // 以前这里一律报「不是合法 JSON」，把时间戳越界之类的解析 bug 掩盖成了协议问题。
            return FileApiResult.Failed(api, "解析响应时出错：" + ex.GetType().Name + "：" + ex.Message, json);
        }
    }

    private static void Collect(JsonElement element, List<RemoteEntry> into)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    // 单条坏数据（时间戳越界 / 字段类型怪）不能把整份列表拖下水：
                    // 之前 dataModified 抛异常 ⇒ 整个 file.category.query 判定失败、0 条。
                    try
                    {
                        AddEntry(item, into);
                    }
                    catch
                    {
                        // 跳过这一条
                    }
                }

                break;

            case JsonValueKind.Object:
                try
                {
                    AddEntry(element, into);
                }
                catch
                {
                    // 跳过这一条
                }

                break;

            case JsonValueKind.String:
                // 双重编码的数组
                try
                {
                    using var inner = JsonDocument.Parse(element.GetString() ?? "[]");
                    Collect(inner.RootElement, into);
                }
                catch
                {
                    // 忽略
                }

                break;
        }
    }

    /// <summary>把 <c>file.root</c> 的条目映射成一级菜单项（字段取证见 docs 分析文档 §2）。</summary>
    private static void CollectMenu(JsonElement element, List<RemoteMenuEntry> into)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var inner = JsonDocument.Parse(element.GetString() ?? "[]");
                CollectMenu(inner.RootElement, into);
            }
            catch
            {
                // 忽略
            }

            return;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var index = Str(item, "index") ?? Str(item, "pageName");

            // 真机 file.root 的字段是 {id,name,pkgName,count}，没有 index/pageName
            // （14:52 实测原文见 docs 分析文档 §4.2），此时 index 用 id 顶上。
            if (string.IsNullOrEmpty(index))
            {
                var idText = Str(item, "id");
                index = string.IsNullOrEmpty(idText) ? null : idText;
            }

            if (string.IsNullOrEmpty(index))
            {
                continue;
            }

            var name = Str(item, "name") ?? Str(item, "fileName") ?? Str(item, "title")
                       ?? Str(item, "displayName") ?? string.Empty;

            var indexText = index!;

            into.Add(new RemoteMenuEntry
            {
                Id = Int(item, "id") ?? 0,
                Index = indexText,
                Name = name.Length > 0 ? name : indexText,
                FilePath = Str(item, "filePath") ?? string.Empty,
                BucketKey = Str(item, "bucketKey") ?? string.Empty,
                PkgName = Str(item, "pkgName") ?? string.Empty,
                Count = Int(item, "count") ?? 0,
            });
        }
    }

    /// <summary>
    /// 把官方的一条文件项映射成 <see cref="RemoteEntry"/>。
    ///
    /// <para>字段名取舍来自 官方 PC 端脚本 的实际用法：路径取 <c>filePath</c> 再退 <c>path</c>；
    /// 目录判据是 <c>fileType=="files"</c> / <c>folderItem&gt;0</c> / <c>isDirectory|isfolder|isFolder</c>；
    /// 时间取 <c>lastModifyDate</c> 再退 <c>dataModified</c>（毫秒或字符串都见过）。</para>
    /// </summary>
    private static void AddEntry(JsonElement item, List<RemoteEntry> into)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        // file.category.query 的第一页给的是「相册桶」：{bucketName,count,coverPath,key,bucketId,type}
        // （14:52 实测原文见 docs 分析文档 §4.2）。key 是相对路径，如 "DCIM/Camera/"。
        if (item.TryGetProperty("bucketName", out var bucketNameEl)
            && bucketNameEl.ValueKind == JsonValueKind.String)
        {
            var bucketName = bucketNameEl.GetString() ?? string.Empty;
            if (bucketName.Length == 0)
            {
                return;
            }

            var key = Str(item, "key") ?? string.Empty;
            var bucketPath = key.StartsWith("/", StringComparison.Ordinal)
                ? key
                : PhoneStorageRoot + "/" + key;

            into.Add(new RemoteEntry
            {
                Name = bucketName,
                RelativePath = bucketPath,
                IsDirectory = true,
                IsBucket = true,
                Count = Int(item, "count") ?? 0,
                CoverPath = Str(item, "coverPath") ?? string.Empty,
                BucketKey = key,
                Modified = When(item, "dataModified") ?? default,
            });

            return;
        }

        var path = Str(item, "filePath") ?? Str(item, "path") ?? string.Empty;
        var name = Str(item, "name") ?? Str(item, "fileName") ?? Str(item, "displayName") ?? string.Empty;

        if (name.Length == 0 && path.Length > 0)
        {
            var slash = path.TrimEnd('/').LastIndexOf('/');
            name = slash >= 0 ? path[(slash + 1)..] : path;
        }

        if (name.Length == 0)
        {
            return;
        }

        var isDir = false;
        var fileType = Str(item, "fileType");
        if (fileType is not null && fileType.Equals("files", StringComparison.OrdinalIgnoreCase))
        {
            isDir = true;
        }

        var folderItem = Int(item, "folderItem") ?? 0;
        if (folderItem > 0)
        {
            isDir = true;
        }

        foreach (var key in new[] { "isDirectory", "isfolder", "isFolder", "dir" })
        {
            if (item.TryGetProperty(key, out var flag) && Truthy(flag))
            {
                isDir = true;
            }
        }

        var size = Long(item, "fileSize") ?? Long(item, "size") ?? 0;
        var modified = When(item, "lastModifyDate") ?? When(item, "dataModified") ?? default;

        // 手机 file.path.list / album.set 的 name 字段经常**不带扩展名**（真机原文：
        // name=IMG20261114192533、filePath=…/IMG20261114192533.heic）。落盘时只按 name 存，
        // 得到的就是个没有后缀的文件 —— 双击打不开、也认不出类型。
        // 所以：扩展名缺失时从 filePath 末尾补全（目录不补）。
        var fileName = name;
        if (!isDir && System.IO.Path.GetExtension(fileName).Length == 0 && path.Length > 0)
        {
            var slash = path.TrimEnd('/').LastIndexOf('/');
            var fromPath = slash >= 0 ? path[(slash + 1)..] : path;
            if (System.IO.Path.GetExtension(fromPath).Length > 0)
            {
                fileName = fromPath;
            }
        }

        into.Add(new RemoteEntry
        {
            Name = fileName,
            RawName = name,
            RelativePath = path,
            IsDirectory = isDir,
            FileFormat = Str(item, "fileFormat") ?? string.Empty,
            IsBucket = false,
            Size = size,
            Modified = modified,
            FileId = Str(item, "fileId") ?? (isDir ? string.Empty : Str(item, "id") ?? string.Empty),
            RecycleId = Str(item, "recycleId") ?? string.Empty,
        });
    }

    private static bool Truthy(JsonElement e)
    {
        return e.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => e.TryGetInt64(out var n) && n != 0,
            JsonValueKind.String => e.GetString() is { Length: > 0 } s
                                    && (s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase)),
            _ => false,
        };
    }

    private static string? Str(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var v))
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

    private static int? Int(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var v))
        {
            return null;
        }

        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
        {
            return n;
        }

        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s))
        {
            return s;
        }

        return null;
    }

    private static long? Long(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var v))
        {
            return null;
        }

        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
        {
            return n;
        }

        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s))
        {
            return s;
        }

        return null;
    }

    private static DateTimeOffset? When(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var v))
        {
            return null;
        }

        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var ms) && ms > 0)
        {
            return FromEpoch(ms);
        }

        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString();
            if (long.TryParse(s, out var n) && n > 0)
            {
                return FromEpoch(n);
            }

            if (DateTimeOffset.TryParse(s, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    /// <summary>
    /// 时间戳按数量级猜单位并**绝不抛异常**：手机这边见过毫秒（1.79e12）、秒（1.79e9），
    /// 也见过把毫秒塞在 <c>lastModifyDate</c> 字符串/微秒里的。
    /// 旧实现直接 <c>FromUnixTimeSeconds(1.79e11)</c> 会抛
    /// 「Valid values are between -62135596800 and 253402300799」，
    /// 异常一路冒泡把**整份响应**判成「响应不是合法 JSON」——图片分类因此永远 0 条。
    /// </summary>
    private static DateTimeOffset? FromEpoch(long n)
    {
        try
        {
            // 毫秒（1970~9999 年）
            if (n >= 1_000_000_000_000 && n <= 253_402_300_799_999)
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(n);
            }

            // 秒
            if (n <= 253_402_300_799)
            {
                return DateTimeOffset.FromUnixTimeSeconds(n);
            }

            // 微秒 → 毫秒
            if (n >= 1_000_000_000_000_000 && n <= 253_402_300_799_999_000)
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(n / 1000);
            }

            // 纳秒 → 毫秒
            if (n >= 1_000_000_000_000_000_000)
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(n / 1_000_000);
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string Escape(string s)
        => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string Shorten(string s) => s.Length <= 200 ? s : s[..200] + "…";
}
