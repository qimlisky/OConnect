using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using OHelper.Core.Cast;
using OHelper.Core.Devices;
using OHelper.Core.Discovery;
using OHelper.Core.Infrastructure;
using OHelper.Core.Media;
using OHelper.Core.Models;
using OHelper.Core.Net;
using OHelper.Core.Tools;
using OHelper.Core.Transfer;
using OHelper.Wpf.Views;

namespace OHelper.Wpf.Hosting;

/// <summary>
/// WPF 侧的装配根。和 WinUI 版的 AppServices 对齐到「手机官方通道」这一层：
/// 日志 / 设置 / 通知中心 / adb / 设备库 / 设备发现 / scrcpy / 传输管理，
/// 外加手机侧的 10152（Onet）、46999（DataBus）、7236（ODMF）三条监听与文件 API。
/// 投屏走官方 ODMF 链路（和 WinUI 一致）；scrcpy 是独立栏目，不能混用。
/// </summary>
public sealed class AppHost : IAsyncDisposable
{
    /// <summary>DataBus（OAFP）监听端口，与官方一致。</summary>
    public const int DataBusListenPort = 46999;

    public static AppHost Current { get; private set; } = null!;

    private readonly PeerKscStore _kscStore = new();

    public LogService Log { get; } = LogService.Current;

    public SettingsService Settings { get; }

    public NotificationCenter Notifications { get; } = new();

    /// <summary>没有勾「自绘浮层」时的兜底通道（托盘气泡）。由 App 启动时接上。</summary>
    public Action<string, string, byte[]?, bool>? BalloonPresenter { get; set; }

    /// <summary>快捷面板「字幕」格和托盘「字幕转录」共用：叫起 Win11 实时字幕。</summary>
    public void OpenLiveCaptions()
    {
        var reason = LiveCaptionsBridge.TryOpen(Log);
        if (reason is not null)
        {
            BalloonPresenter?.Invoke("字幕转录不可用", reason, null, false);
        }
    }

    private readonly object _seenNoticeGate = new();
    private readonly HashSet<string> _listedNoticeKeys = new(StringComparer.Ordinal);
    private Dictionary<string, DateTimeOffset>? _seenNoticeKeys;
    private System.Windows.Threading.DispatcherTimer? _seenSaveTimer;
    private Dictionary<string, string>? _seenNoticeApps;
    private DateTimeOffset _noticeWindowStart = DateTimeOffset.Now;
    private DateTimeOffset _seenPrunedAt = DateTimeOffset.MinValue;
    private CancellationTokenSource? _noticeWindowCts;
    private int _noticeBacklogCount;
    private bool _hadConnectedDevice;

    public AdbService Adb { get; }

    public DeviceStore Devices { get; }

    /// <summary>设备身份簿（TOFU）：稳定 id → 设备码 / 首次见到信息。给不出稳定身份的就是空。</summary>
    public DeviceIdentityStore Identities { get; }

    public TrustedDeviceStore Trusted { get; }

    public DeviceDiscoveryService Discovery { get; }

    public ScrcpyService Scrcpy { get; }

    public TransferManager Transfers { get; }

    /// <summary>手机信令通道（10152）：通知、剪贴板、文件 API 都走它。</summary>
    public OnetChannel Onet { get; }

    /// <summary>手机拨入的第二条通道（46999）：官方文件的真实载体。</summary>
    public OnetChannel DataBus { get; }

    /// <summary>ODMF 信令（7236）：投屏的官方第二跳；和 WinUI 一样由手机拨入。</summary>
    public OdmfServer Odmf { get; }

    /// <summary>官方投屏的画面接收/窗口宿主；和 scrcpy 完全分开。</summary>
    public CastSessionHost CastSession { get; }

    /// <summary>官方 file.* JSON API（手机文件页用）。</summary>
    public FileApiClient FileApi { get; }

    /// <summary>官方 OShare 传输客户端：PC→手机上传、手机→PC 主动推送都走它。</summary>
    public OShareTransferClient PhoneTransfer { get; }

    /// <summary>剪贴板双向同步（DataBus 46999 + 本机监听）。</summary>
    public ClipboardSyncService ClipboardSync { get; }

    private readonly object _phoneReceiveGate = new();
    private CancellationTokenSource? _phoneReceiveCts;

    private readonly object _certPromptGate = new();
    private readonly Dictionary<string, Task<bool>> _certPromptTasks = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _phoneFailureDialogGate = new();
    private DateTimeOffset _lastPhoneFailureDialogAt = DateTimeOffset.MinValue;
    private string _lastPhoneFailureDialogMessage = string.Empty;
    private bool _phoneFailureDialogVisible;

    private bool _started;

    private AppHost()
    {
        Log.AttachFile(AppPaths.LogDirectory);

        Settings = new SettingsService(Log);
        Adb = new AdbService(Log);
        Identities = new DeviceIdentityStore(Log);
        Devices = new DeviceStore(Log, Identities);
        Devices.Changed += OnDevicesChangedForNoticeWindow;
        Trusted = new TrustedDeviceStore(Log);
        Scrcpy = new ScrcpyService(Log, Settings.Current.ScrcpyPath);
        Transfers = new TransferManager(Log, Settings);

        var deviceId = ScpDiscovery.DeriveDeviceId(Settings.Current.InstanceId);

        // ODMF 必须先建好：Onet 发 rsp_odmf_key 时要带它的公钥。
        // 投屏和 WinUI 一样默认开启；OHELPER_CAST_ENABLED=0 时才停用。
        Odmf = new OdmfServer(Log) { CastEnabled = CastCapability.Supported };

        Onet = new OnetChannel(Log, _kscStore)
        {
            LocalNameProvider = () => Settings.Current.DeviceName,
            LocalDeviceId = deviceId,
            DataBusPort = DataBusListenPort,
            Odmf = Odmf,
            CastPermitted = addr => CastCapability.Supported && !IsAddressDenied(addr),
            InboundDeviceApproval = ApproveInboundDeviceAsync,
        };

        DataBus = new OnetChannel(Log, _kscStore, DataBusListenPort)
        {
            LocalNameProvider = () => Settings.Current.DeviceName,
            LocalDeviceId = deviceId,
            IsDataBusChannel = true,
            Odmf = Odmf,
            CastPermitted = addr => CastCapability.Supported && !IsAddressDenied(addr),
            InboundDeviceApproval = ApproveInboundDeviceAsync,
        };

        // 7236 只允许活跃 DataBus 对端或最近收到 rsp_odmf_key 的手机 IP 连接，避免同网段其他主机扫描/伪造。
        // rsp 结束后手机若中途重连 7236，只要 DataBus 会话还在就仍会放行，不影响正常投屏。
        Odmf.ActivePeerIpProvider = () => DataBus.HasBusSink ? DataBus.PeerIp : null;

        OnetChannel.CastBus = DataBus;
        OnetChannel.SetAppCastCanvas(
            Settings.Current.AppCastCanvasWidth,
            Settings.Current.AppCastCanvasHeight);

        // 手机点「投屏」时解出的 phone_start_mirror：补一次 rsp_odmf_key。
        // 和 WinUI AppServices 的 castGate 一致；真正开窗仍以手机拨 7236 为准。
        Action<string> onPhoneStartMirror = peer =>
        {
            Log.Info("Gate", $"[GATE] phone_start_mirror（{peer}）—— 用户点了投屏，补发 rsp_odmf_key");
            DataBus.RequestManualCast();
        };
        Onet.PhoneStartMirrorSeen += onPhoneStartMirror;
        DataBus.PhoneStartMirrorSeen += onPhoneStartMirror;

        Discovery = new DeviceDiscoveryService(Log, Settings, Devices, Adb)
        {
            Onet = Onet,
            Odmf = Odmf,
            DataBus = DataBus,
            // 连接方式：无感连接默认自动发现并列出设备，只自动连接已信任设备；
            // 有感连接只在用户手动选择/输入 IP 时拨号。
            AutoConnectEnabled = IsSenselessConnectionMode,
            // 自动拨号前只放行已信任设备；未信任设备仅在设备列表展示，不主动拨号/弹框。
            TrustedPeerCheck = IsTrustedPeerForAutoConnect,
            // 首次连接（手动选择/输入 IP 触发的未信任设备）先在电脑端确认设备身份。
            OutboundDeviceApproval = ApproveOutboundDeviceAsync,
            // 无感连接按信任状态动态选 linkType：首次/未信任 WLAN 让手机确认，已信任 USB(3) 免弹。
            OutboundLinkTypeResolver = ResolveOutboundLinkType,
        };
        Settings.Changed += (_, _) => ApplyConnectionModeSetting();

        // 手机的拨号失败要通过 discovery 的退避记账，否则会无限重拨。
        Onet.ActiveDialTimeout += Discovery.OnActiveDialTimeout;
        Onet.ConnectRejected += Discovery.OnConnectRejected;
        Onet.InteractAccepted += Discovery.OnInteractAccepted;
        Onet.PhoneConfirmRequested += OnPhoneConfirmRequested;
        // 信任必须双方确认且连接成功：拨号超时/被拒绝时清掉“待写入”的信任候选。
        Onet.ActiveDialTimeout += ClearPendingOutboundTrust;
        Onet.ConnectRejected += ClearPendingOutboundTrust;

        // 首次连接确认（WinUI 同口径）：interact accept 才算连接真建立，这时才问一次
        // 「允许连接吗」；允许 = 连接许可，剪贴板/通知/投屏一并向它开放。
        Onet.InteractAccepted += OnInteractAcceptedForTrust;
        DataBus.InteractAccepted += OnInteractAcceptedForTrust;

        // 10152 / 46999 任一通道连上/断开：设备列表的「已连接 / 最近连接」靠它。
        // WinUI 原版在 AppServices.OnPeerStateChanged 里做，WPF 之前漏了这条订阅，
        // 所以手机明明在推通知，设备卡还显示「未连接过」。
        Onet.PeerStateChanged += OnPeerStateChanged;
        DataBus.PeerStateChanged += OnPeerStateChanged;

        // 通知：10152 / 46999 两条通道都可能是载体，静态兜底再补一层。
        Onet.RemoteNotificationReceived += QueuePhoneNotification;
        DataBus.RemoteNotificationReceived += QueuePhoneNotification;
        OnetChannel.NotificationSink = QueuePhoneNotification;
        DataBus.RemoteNotificationRemoved += RemovePhoneNotification;
        Onet.RemoteNotificationRemoved += RemovePhoneNotification;

        FileApi = new FileApiClient(Log, DataBus);

        // 传输引擎的真正处理器：少了这两行，传输页就是空壳（审计 275 条发现的坑）。
        // 下载方向由文件页在选中文件时挂（它知道 RemotePath），这里先接上传与手机主动推送。
        PhoneTransfer = new OShareTransferClient(Log, FileApi);

        // 手机每次启动互联服务都可能换自签证书；但传输端点是通过已认证的 DataBus 会话告知 PC 的。
        // 只有目标 IP 是当前活跃 DataBus 对端、且当前 DataBus 对端设备确实在本机信任表里
        // （deviceId + 地址同时命中）时才自动更新指纹；否则仍走弹窗确认，防止同网段设备
        // 冒用手机 IP 或借用已信任设备身份自动替换证书。
        PhoneTransfer.CanAutoTrustCertificateChange = host =>
        {
            var address = PeerAddress.Normalize(host);
            if (string.IsNullOrEmpty(address)
                || !DataBus.HasBusSink
                || !PeerAddress.Same(DataBus.PeerIp, address))
            {
                return false;
            }

            var deviceId = ExtractPdid(DataBus.PeerDeviceId);
            if (deviceId is null || !IsTrustedPeer(deviceId, address))
            {
                Log.Info("Transfer", $"证书变化：{LogSensitive.Text(address)} 的 DataBus 对端不是已信任设备，改为弹窗确认");
                return false;
            }

            return true;
        };

        Transfers.OfficialUploadHandler = RunOfficialUploadAsync;
        Transfers.OfficialDownloadHandler = RunOfficialDownloadAsync;
        PhoneTransfer.EndpointAnnounced += StartPhoneReceive;

        ClipboardSync = new ClipboardSyncService(Log, Onet, DataBus, Settings);

        // 投屏窗口/解码：只接 ODMF 的 VideoAccessUnit，不碰 scrcpy。
        CastSession = new CastSessionHost(Odmf, Log);

        // 和 WinUI 的 AppServices.CastEnded 对齐：投屏收尾后不要立刻把设备标成断开
        // （46999/10152 还在就仍是已连接），同时压住手机 60s 内的自动重投。
        Odmf.CastEnded += OnCastEnded;

        // 投屏收尾时必须由 App 层补发 screen_cast_disconnect（Core 在 FinishCastAsync 里
        // 只负责抛事件）。少了这一句，手机端 CastManagerService 一直报「投屏中」，
        // 系统据此拒绝锁屏 —— 2026-12-14 日志现场：`没有订阅 CastSessionFailed`。
        Odmf.CastSessionFailed += OnCastSessionFailedAsync;
    }

    private void OnCastEnded(string address)
    {
        UiThread.Post(() =>
        {
            ClearConnectedIf(address, deviceChannelsMustBeDown: true);
            try
            {
                Onet.SuppressCastAnswers(TimeSpan.FromSeconds(60));
            }
            catch (Exception ex)
            {
                Log.Debug("Cast", "设置手机重投静默失败：" + ex.Message);
            }
        });
    }

    /// <summary>
    /// 投屏收尾时补发 <c>screen_cast_disconnect</c>（Core 的 <c>FinishCastAsync</c> 只抛事件，
    /// 报文必须由 App 层发）。发不出去也要把日志留清楚 —— 手机会停在「投屏中」。
    /// </summary>
    private async Task OnCastSessionFailedAsync(string reason)
    {
        try
        {
            var ok = await DataBus.SendCastDisconnectAsync(reason).ConfigureAwait(false);
            if (ok)
            {
                Log.Info("Cast", $"screen_cast_disconnect 已发出（{reason}）");
            }
            else
            {
                Log.Warn("Cast", $"screen_cast_disconnect 没发出去（{reason}）—— 46999 DataBus 不在");
            }
        }
        catch (Exception ex)
        {
            Log.Exception("Cast", ex, $"发 screen_cast_disconnect 失败（{reason}）");
        }
    }

    // ------------------------------------------------------------------ //
    // 传输：手机 → PC（下载）
    // ------------------------------------------------------------------ //
    private async Task RunOfficialDownloadAsync(TransferTask task, CancellationToken ct)
    {
        var phoneIp = DataBus.PeerIp;
        if (string.IsNullOrEmpty(phoneIp) &&
            Uri.TryCreate(task.DeviceBaseUrl, UriKind.Absolute, out var deviceUri))
        {
            phoneIp = deviceUri.Host;
        }

        if (string.IsNullOrEmpty(phoneIp))
        {
            throw new InvalidOperationException("还没有 DataBus 会话的 IP（46999 没连上），无法下载");
        }

        // 目录浏览的条目经常没有 fileId：官方拖拽链路允许「随机 fileId + url=手机路径」，
        // 这里同样退到路径直传，不因为缺 fileId 把任务判死。
        var fileId = task.RemoteFileId;
        var usePathFallback = string.IsNullOrEmpty(fileId);
        if (usePathFallback)
        {
            fileId = Guid.NewGuid().ToString("N");
            Log.Warn("Transfer", $"fileId 缺失，改走路径直传：{LogSensitive.Text(task.RemotePath)}");
        }

        var item = new OShareTransferItem
        {
            FileId = fileId,
            RemoteUrl = usePathFallback ? task.RemotePath : string.Empty,
            FilePath = task.RemotePath,
            Name = string.IsNullOrEmpty(task.RemoteName) ? task.FileName : task.RemoteName,
            LocalName = TransferPathGuard.SanitizeFileName(task.FileName),
            Size = task.TotalBytes,
            IsFolder = false,
        };

        var taskId = RandomNumberGenerator.GetInt32(100000000, int.MaxValue).ToString();
        var saveDirectory = Path.GetFullPath(Path.GetDirectoryName(task.LocalPath) ?? Settings.Current.DownloadFolder);
        // 二次兜底：确认最终落点仍在该目录内。
        _ = TransferPathGuard.EnsureInsideDirectory(saveDirectory, item.LocalName);

        Directory.CreateDirectory(saveDirectory);

        var meter = new TransferSpeedMeter();
        var progress = new Action<long, long>((transferred, total) =>
        {
            var speed = meter.Sample(transferred);
            UiThread.Post(() =>
            {
                if (total > 0)
                {
                    task.TotalBytes = total;
                }

                task.TransferredBytes = transferred;
                task.SpeedBytesPerSecond = speed;
            });
        });

        async Task<IReadOnlyList<string>> DownloadAttemptAsync()
        {
            // 端口：先吃缓存（页面加载时预热过），缓存失效时重新握手再试一次。
            var endpoint = PhoneTransfer.LastEndpoint;
            if (endpoint is not null && !PeerAddress.Same(endpoint.Host, phoneIp))
            {
                Log.Warn("Transfer",
                    $"缓存传输端点 {endpoint.Display} 不属于当前手机 {LogSensitive.Text(phoneIp)}，作废重握手");
                PhoneTransfer.InvalidateEndpoint();
                endpoint = null;
            }

            var usedCachedEndpoint = endpoint is not null;
            if (endpoint is null)
            {
                endpoint = await PhoneTransfer.EnsureEndpointAsync(phoneIp, ct).ConfigureAwait(false);
            }

            if (endpoint is null)
            {
                throw new InvalidOperationException("没拿到手机传输端口（手机没有回 serverstart）");
            }

            Log.Info("Transfer", $"开始官方下载：{LogSensitive.Text(task.FileName)}（fileId={fileId}，端口={endpoint.Display}）");

            try
            {
                return await PhoneTransfer
                    .DownloadAsync(endpoint, taskId, new[] { item }, saveDirectory, progress, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException
                                       && ex is not OShareCertificateChangedException
                                       && usedCachedEndpoint)
            {
                // 手机每次会话端口都会变，缓存端口过期时不要直接判任务失败。
                Log.Warn("Transfer", $"缓存端口下载失败（{ex.Message}），重新握手后重试一次");
                PhoneTransfer.InvalidateEndpoint();

                var fresh = await PhoneTransfer.EnsureEndpointAsync(phoneIp, ct).ConfigureAwait(false);
                if (fresh is null || fresh.Display == endpoint.Display)
                {
                    throw;
                }

                return await PhoneTransfer
                    .DownloadAsync(fresh, taskId, new[] { item }, saveDirectory, progress, ct)
                    .ConfigureAwait(false);
            }
        }

        var savedPaths = await RunWithPhoneCertificateTrustAsync(DownloadAttemptAsync, ct).ConfigureAwait(false);

        // 手机返回的是 ZIP 壳，拆壳后内层文件名可能更完整；落点变了要同步给任务，
        // 否则「打开 / 定位」会去找一个不存在的旧路径。
        if (savedPaths.Count == 1
            && !string.Equals(savedPaths[0], task.LocalPath, StringComparison.OrdinalIgnoreCase)
            && File.Exists(savedPaths[0]))
        {
            var actual = savedPaths[0];
            UiThread.Post(() =>
            {
                task.LocalPath = actual;
                task.FileName = Path.GetFileName(actual);
            });
            Log.Info("Transfer", $"拆壳后落点改为：{actual}");
        }

        Log.Info("Transfer", $"官方下载完成：{LogSensitive.Text(task.LocalPath)}");
    }

    /// <summary>内存预览/双击打开上限：≤20MB 的图片或视频。</summary>
    public const long MemoryPreviewMaxBytes = MediaContentGuard.MaxOpenBytes;

    /// <summary>
    /// 双击图片的内存预览下载：协议装配和 <see cref="RunOfficialDownloadAsync"/> 完全同一套
    /// （DataBus IP → 缓存端口/重新握手 → fileId 缺失退路径直传），只是终点换成
    /// <see cref="OShareTransferClient.DownloadToMemoryAsync"/>，不建目录、不写临时文件。
    /// 超过 <see cref="MemoryPreviewMaxBytes"/> 由 Core 抛确定性异常，调用方回退落盘下载。
    /// </summary>
    public async Task<byte[]> DownloadPreviewBytesAsync(
        RemoteEntry entry, Action<long, long>? progress, CancellationToken ct)
    {
        var phoneIp = DataBus.PeerIp;
        if (string.IsNullOrEmpty(phoneIp))
        {
            throw new InvalidOperationException("还没有 DataBus 会话的 IP（46999 没连上），无法预览");
        }

        var fileId = entry.FileId;
        var usePathFallback = string.IsNullOrEmpty(fileId);
        if (usePathFallback)
        {
            fileId = Guid.NewGuid().ToString("N");
        }

        var item = new OShareTransferItem
        {
            FileId = fileId,
            RemoteUrl = usePathFallback ? entry.RelativePath : string.Empty,
            FilePath = entry.RelativePath,
            Name = string.IsNullOrEmpty(entry.RawName) ? entry.Name : entry.RawName,
            LocalName = entry.Name,
            Size = entry.Size,
            IsFolder = false,
        };

        var taskId = RandomNumberGenerator.GetInt32(100000000, int.MaxValue).ToString();
        async Task<byte[]> DownloadAttemptAsync()
        {
            var endpoint = PhoneTransfer.LastEndpoint;
            if (endpoint is not null && !PeerAddress.Same(endpoint.Host, phoneIp))
            {
                Log.Warn("Transfer",
                    $"缓存传输端点 {endpoint.Display} 不属于当前手机 {LogSensitive.Text(phoneIp)}，作废重握手");
                PhoneTransfer.InvalidateEndpoint();
                endpoint = null;
            }

            var usedCachedEndpoint = endpoint is not null;
            if (endpoint is null)
            {
                endpoint = await PhoneTransfer.EnsureEndpointAsync(phoneIp, ct).ConfigureAwait(false);
            }

            if (endpoint is null)
            {
                throw new InvalidOperationException("没拿到手机传输端口（手机没有回 serverstart）");
            }

            Log.Info("Transfer", $"内存预览：{LogSensitive.Text(entry.Name)}（{entry.Size / 1024.0 / 1024.0:0.#} MB，端口={endpoint.Display}）");

            try
            {
                return await PhoneTransfer
                    .DownloadToMemoryAsync(endpoint, taskId, item, MemoryPreviewMaxBytes, progress, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException
                                       && ex is not OShareCertificateChangedException
                                       && usedCachedEndpoint)
            {
                // 和落盘下载同一口径：缓存端口过期不算失败，重新握手再试一次。
                Log.Warn("Transfer", $"缓存端口预览失败（{ex.Message}），重新握手后重试一次");
                PhoneTransfer.InvalidateEndpoint();

                var fresh = await PhoneTransfer.EnsureEndpointAsync(phoneIp, ct).ConfigureAwait(false);
                if (fresh is null || fresh.Display == endpoint.Display)
                {
                    throw;
                }

                return await PhoneTransfer
                    .DownloadToMemoryAsync(fresh, taskId, item, MemoryPreviewMaxBytes, progress, ct)
                    .ConfigureAwait(false);
            }
        }

        return await RunWithPhoneCertificateTrustAsync(DownloadAttemptAsync, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ //
    // 传输：PC → 手机
    // ------------------------------------------------------------------ //
    private async Task RunOfficialUploadAsync(TransferTask task, CancellationToken ct)
    {
        var phoneIp = DataBus.PeerIp;
        if (string.IsNullOrEmpty(phoneIp) &&
            Uri.TryCreate(task.DeviceBaseUrl, UriKind.Absolute, out var deviceUri))
        {
            phoneIp = deviceUri.Host;
        }

        if (string.IsNullOrEmpty(phoneIp))
        {
            throw new InvalidOperationException("还没有 DataBus 会话的 IP（46999 没连上），无法上传");
        }

        Log.Info("Transfer", $"开始官方上传：{LogSensitive.Text(task.FileName)}（手机 {phoneIp}）");

        var meter = new TransferSpeedMeter();
        var progress = new Action<long, long>((transferred, total) =>
        {
            var speed = meter.Sample(transferred);
            UiThread.Post(() =>
            {
                if (total > 0)
                {
                    task.TotalBytes = total;
                }

                task.TransferredBytes = transferred;
                task.SpeedBytesPerSecond = speed;
            });
        });

        // 连续上传多个文件时，手机端 OShare 接收会话释放可能慢半拍：
        // 第一个成功后马上发第二个 serverstart，手机偶尔不处理导致 20s 超时。
        // 这里对「还没开始传字节」的连接超时做自动重试，给手机留出收尾时间。
        const int maxOfficialUploadAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await PhoneTransfer.UploadAsync(phoneIp, task, progress, ct).ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (attempt < maxOfficialUploadAttempts
                                       && !ct.IsCancellationRequested
                                       && IsRetryableOfficialUploadError(ex, task))
            {
                var delayMs = attempt * 1500;
                Log.Warn("Transfer",
                    $"官方上传第 {attempt} 次未连上手机（{ex.Message}），{delayMs}ms 后重试 "
                    + $"（{LogSensitive.Text(task.FileName)}）");
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warn("Transfer",
                    $"官方上传第 {attempt} 次失败（{ex.Message}），停止重试：{LogSensitive.Text(task.FileName)}");
                throw;
            }
        }

        Log.Info("Transfer", $"官方上传完成：{LogSensitive.Text(task.FileName)}");

        await RelocateUploadedFileAsync(task, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 只重试「手机还没回连上传服务端」这类尚未开始传数据的失败；
    /// 已传了字节、手机明确拒绝/取消、或本地文件问题都不重试。
    /// </summary>
    private static bool IsRetryableOfficialUploadError(Exception ex, TransferTask task)
    {
        if (ex is OperationCanceledException || task.TransferredBytes > 0)
        {
            return false;
        }

        if (ex is TimeoutException)
        {
            return true;
        }

        return ex is InvalidOperationException
               && (ex.Message.Contains("等待手机回连", StringComparison.Ordinal)
                   || ex.Message.Contains("serverstart 发不出去", StringComparison.Ordinal));
    }

    /// <summary>
    /// 手机接收上传文件的固定落点。实测 2026-12-15：不管 PC 想放哪，手机一律收进
    /// <c>Download/OPPO 互联</c>（官方 WS 上传的 TaskInfo 里根本没有目标目录字段）。
    /// </summary>
    private const string PhoneUploadLandingDir = "/storage/emulated/0/Download/OPPO 互联";

    /// <summary>
    /// 把刚上传的文件从手机默认接收目录搬到用户真正想放的地方（文件页当前目录）。
    /// 走 <c>file.operate operateType=4</c>（移动），不搬的话「拖到哪个文件夹」就是假的。
    ///
    /// <para>几个真机上一定会遇到的细节：</para>
    /// <list type="number">
    /// <item>手机落盘是异步的，刚 <c>Completed</c> 时文件可能还列不出来 —— 先轮询默认目录，确认文件真的在。</item>
    /// <item>默认目录里已经有同名文件时，手机会给自己改名（<c>名字 (1).扩展名</c>），
    /// 所以不能死按原文件名找，要按「主干 + 扩展名 + 最近修改」认领。</item>
    /// <item>目标目录已有同名文件时**不覆盖**：先给新文件起个 <c>名字 (n).扩展名</c> 的独名再搬，
    /// 两边都留着；改名也失败就原地不动并记 Warn。</item>
    /// </list>
    /// </summary>
    private async Task RelocateUploadedFileAsync(TransferTask task, CancellationToken ct)
    {
        var targetDir = (Path.GetDirectoryName(task.RemotePath) ?? string.Empty).Replace('\\', '/').TrimEnd('/');
        if (targetDir.Length == 0
            || string.Equals(targetDir, PhoneUploadLandingDir, StringComparison.Ordinal))
        {
            return;
        }

        if (!FileApi.HasSession)
        {
            Log.Warn("Transfer",
                $"文件已收进手机默认目录（{PhoneUploadLandingDir}），但 DataBus 没会话，搬不到 {LogSensitive.Text(targetDir)}/");
            return;
        }

        var landed = await WaitForLandedFileAsync(task.FileName, ct).ConfigureAwait(false);
        if (landed is null)
        {
            Log.Warn("Transfer",
                $"上传完成，但在 {PhoneUploadLandingDir} 里没找到「{LogSensitive.Text(task.FileName)}」，没有搬移");
            return;
        }

        var source = $"{PhoneUploadLandingDir}/{landed.Name}";
        var moveName = landed.Name;

        // 目标目录重名 → 先给新文件取一个不冲突的名字，绝不静默覆盖用户已有文件。
        var existing = await ListNamesAsync(targetDir, ct).ConfigureAwait(false);
        if (existing.Contains(moveName, StringComparer.OrdinalIgnoreCase))
        {
            var unique = MakeUniqueName(moveName, existing);
            try
            {
                var renamed = await FileApi.RenameAsync(source, unique, ct).ConfigureAwait(false);
                if (!renamed.Success)
                {
                    Log.Warn("Transfer",
                        $"目标已有「{LogSensitive.Text(moveName)}」，改名 {LogSensitive.Text(unique)} 也没成功（code={renamed.Code}），文件留在 {LogSensitive.Text(source)}");
                    return;
                }

                Log.Info("Transfer", $"目标已有同名文件，新文件改名为：{LogSensitive.Text(unique)}");
                source = $"{PhoneUploadLandingDir}/{unique}";
                moveName = unique;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Exception("Transfer", ex, $"重名改名失败，文件留在 {LogSensitive.Text(source)}");
                return;
            }
        }

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                var result = await FileApi.MoveAsync(source, moveName, targetDir, ct).ConfigureAwait(false);
                if (result.Success)
                {
                    Log.Info("Transfer", $"已搬到目标目录：{LogSensitive.Text($"{source} → {targetDir}/{moveName}")}");
                    return;
                }

                // 1100 / 2048 是官方文档里点名的特殊分支（目标无效 / 重名），单独记清楚。
                Log.Warn("Transfer",
                    $"搬移第 {attempt} 次未成功（status={result.StatusCode} code={result.Code}）：{LogSensitive.Text($"{source} → {targetDir}/")}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Exception("Transfer", ex, $"搬移失败（第 {attempt} 次）：{LogSensitive.Text($"{source} → {targetDir}/")}");
            }

            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        Log.Warn("Transfer", $"上传完成但没能搬走，文件留在 {LogSensitive.Text(source)}");
    }

    /// <summary>轮询手机默认接收目录，直到看到这次上传的文件（最多约 4 秒）。</summary>
    private async Task<RemoteEntry?> WaitForLandedFileAsync(string fileName, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            try
            {
                var listing = await FileApi.ListPathAsync(PhoneUploadLandingDir, 1, 200, ct).ConfigureAwait(false);
                if (listing.Success)
                {
                    var hit = PickLandedFile(listing.Entries, fileName);
                    if (hit is not null)
                    {
                        return hit;
                    }
                }
                else
                {
                    Log.Warn("Transfer",
                        $"列不了 {PhoneUploadLandingDir}（status={listing.StatusCode} code={listing.Code}）");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Exception("Transfer", ex, $"列默认接收目录失败（第 {attempt} 次）");
            }

            await Task.Delay(700, ct).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// 在默认接收目录的列表里认领刚刚那个文件：先按同名精确匹配，
    /// 否则按「主干相同 / 主干+（n）」且扩展名相同、最近 5 分钟内修改的最新的一个
    /// （手机遇到重名会自己加「 (1)」）。
    /// </summary>
    private static RemoteEntry? PickLandedFile(IReadOnlyList<RemoteEntry> entries, string fileName)
    {
        var exact = entries.FirstOrDefault(e =>
            !e.IsDirectory && string.Equals(e.Name, fileName, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var freshAfter = DateTimeOffset.Now.AddMinutes(-5);

        return entries
            .Where(e => !e.IsDirectory)
            .Where(e => string.Equals(Path.GetExtension(e.Name), ext, StringComparison.OrdinalIgnoreCase))
            .Where(e =>
            {
                var landedStem = Path.GetFileNameWithoutExtension(e.Name);
                if (string.Equals(landedStem, stem, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // 手机自己加的序号：stem + " (1)" / " (2)" …
                if (!landedStem.StartsWith(stem + " (", StringComparison.OrdinalIgnoreCase)
                    || !landedStem.EndsWith(")", StringComparison.Ordinal))
                {
                    return false;
                }

                return true;
            })
            .Where(e => e.Modified == default || e.Modified >= freshAfter)
            .OrderByDescending(e => e.Modified)
            .FirstOrDefault();
    }

    /// <summary>列一个目录里的名字（用于判断重名）。失败就当空集合，走原来的路。</summary>
    private async Task<IReadOnlyList<string>> ListNamesAsync(string dir, CancellationToken ct)
    {
        try
        {
            var listing = await FileApi.ListPathAsync(dir, 1, 1000, ct).ConfigureAwait(false);
            if (!listing.Success)
            {
                Log.Warn("Transfer", $"列目标目录失败（status={listing.StatusCode}），跳过重名检查：{dir}");
                return Array.Empty<string>();
            }

            return listing.Entries.Where(e => !e.IsDirectory).Select(e => e.Name).ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Exception("Transfer", ex, $"列目标目录出错：{dir}");
            return Array.Empty<string>();
        }
    }

    /// <summary>生成不冲突的名字：<c>a.txt</c> → <c>a (1).txt</c>，一直加到不重复。</summary>
    private static string MakeUniqueName(string fileName, IReadOnlyList<string> existing)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 1; i <= 999; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!existing.Contains(candidate, StringComparer.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return $"{stem} ({DateTimeOffset.Now:HHmmss}){ext}";
    }

    // ------------------------------------------------------------------ //
    // 传输：手机 → PC（手机发 serverstart，PC 主动连回去拉）
    // ------------------------------------------------------------------ //
    private void StartPhoneReceive(OShareEndpoint endpoint)
    {
        CancellationTokenSource cts;
        lock (_phoneReceiveGate)
        {
            if (_phoneReceiveCts is not null)
            {
                Log.Info("Transfer", $"手机推送：已有接收会话，忽略重复 serverstart {endpoint.Display}");
                return;
            }

            cts = new CancellationTokenSource();
            _phoneReceiveCts = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await RunPhoneReceiveAsync(endpoint, cts).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                Log.Info("Transfer", "手机推送接收已取消");
            }
            catch (OShareCertificateChangedException ex)
            {
                // 用户刚在弹窗里拒绝了新证书（或弹窗失败），已明确告知，不再重复弹错误框。
                Log.Warn("Transfer", $"手机推送连接证书未通过：{ex.Message}");
            }
            catch (Exception ex)
            {
                Log.Exception("Transfer", ex, $"手机推送接收失败（{endpoint.Display}）");
                ShowPhoneTransferFailureDialog(ex);
            }
            finally
            {
                lock (_phoneReceiveGate)
                {
                    if (ReferenceEquals(_phoneReceiveCts, cts))
                    {
                        _phoneReceiveCts = null;
                    }
                }

                cts.Dispose();
            }
        });
    }

    private async Task RunPhoneReceiveAsync(OShareEndpoint endpoint, CancellationTokenSource cts)
    {
        var directory = Settings.Current.DownloadFolder;
        Directory.CreateDirectory(directory);
        TransferTask? task = null;
        var meter = new TransferSpeedMeter();

        try
        {
            var result = await RunWithPhoneCertificateTrustAsync(
                () => PhoneTransfer.ReceivePhoneSendAsync(
                    endpoint,
                    directory,
                    TimeSpan.FromSeconds(25),
                    offer =>
                    {
                        if (task is null)
                        {
                            var device = Devices.FindByAddress(endpoint.Host);
                            task = Transfers.TrackPhonePush(
                                DescribePhonePushOffer(offer),
                                device?.Id ?? string.Empty,
                                device?.DisplayName ?? "手机",
                                device?.BaseUrl ?? endpoint.Host,
                                directory,
                                offer.TotalBytes,
                                () =>
                                {
                                    try
                                    {
                                        cts.Cancel();
                                    }
                                    catch (ObjectDisposedException)
                                    {
                                        // 接收会话已经收尾
                                    }
                                });
                        }

                        Log.Info("Transfer",
                            $"手机发来 {LogSensitive.Text(offer.DisplayName)}（{offer.Items.Count} 个文件），保存到 {LogSensitive.Text(directory)}");
                        NotifyTransfer("手机发来的文件",
                            $"正在接收 {offer.DisplayName}（{offer.Items.Count} 个文件）");
                    },
                    (transferred, total) =>
                    {
                        if (task is not null)
                        {
                            Transfers.UpdatePhonePush(task, transferred, total, meter.Sample(transferred));
                        }
                    },
                    cts.Token),
                cts.Token).ConfigureAwait(false);

            if (result.Offer is null)
            {
                Log.Info("Transfer", $"手机推送：{endpoint.Display} 只是端口公告，没有 sendRequest");
                return;
            }

            if (result.SavedPaths.Count == 0)
            {
                if (task is not null)
                {
                    Transfers.FailPhonePush(task, new InvalidOperationException("手机推送没有落盘文件"), canceled: false);
                }

                Log.Warn("Transfer", "手机推送没有落盘文件，本次不提示已接收");
                return;
            }

            if (task is not null)
            {
                Transfers.CompletePhonePush(task, result.SavedPaths, result.Offer.TotalBytes);
            }

            var count = result.SavedPaths.Count;
            var folder = count == 1
                ? Path.GetDirectoryName(result.SavedPaths[0]) ?? directory
                : directory;
            NotifyTransfer("手机文件已接收",
                count == 1
                    ? $"{Path.GetFileName(result.SavedPaths[0])} 已保存到 {folder}"
                    : $"{count} 个文件已保存到 {folder}");
            Log.Info("Transfer", $"手机推送完成：{count} 个文件 → {LogSensitive.Text(folder)}");
        }
        catch (OperationCanceledException ex)
        {
            if (task is not null)
            {
                Transfers.FailPhonePush(task, ex, canceled: cts.IsCancellationRequested);
            }

            throw;
        }
        catch (Exception ex)
        {
            if (task is not null)
            {
                Transfers.FailPhonePush(task, ex, canceled: false);
            }

            throw;
        }
    }

    private static string DescribePhonePushOffer(PhoneSendOffer offer)
    {
        if (offer.Items.Count == 1)
        {
            var item = offer.Items[0];
            if (!string.IsNullOrWhiteSpace(item.LocalName))
            {
                return item.LocalName;
            }

            if (!string.IsNullOrWhiteSpace(item.Name))
            {
                return item.Name;
            }
        }

        if (!string.IsNullOrWhiteSpace(offer.DisplayName))
        {
            return offer.Items.Count > 1
                ? $"{offer.DisplayName}（{offer.Items.Count} 个文件）"
                : offer.DisplayName;
        }

        return offer.Items.Count > 1 ? $"手机发来的 {offer.Items.Count} 个文件" : "手机发来的文件";
    }

    /// <summary>
    /// 证书变化时不能直接判死，也不能静默信任：弹窗让用户确认后更新固定指纹，再重试原操作一次。
    /// 最多重试两次，防止用户确认后证书又立刻变化导致死循环。
    /// </summary>
    private async Task<T> RunWithPhoneCertificateTrustAsync<T>(
        Func<Task<T>> action, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (OShareCertificateChangedException ex) when (attempt < 2)
            {
                Log.Warn("Transfer", $"手机传输证书已变化（{ex.Host}），等待用户弹窗确认后重试");
                if (!await EnsurePhoneCertificateTrustedAsync(ex, ct).ConfigureAwait(false))
                {
                    throw;
                }
            }
        }
    }

    private async Task<bool> EnsurePhoneCertificateTrustedAsync(
        OShareCertificateChangedException ex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (OShareCertificateTrust.WasRejected(ex.Host, ex.ActualFingerprint))
        {
            return false;
        }

        var key = ex.Host + "|" + ex.ActualFingerprint;
        Task<bool> task;
        lock (_certPromptGate)
        {
            if (!_certPromptTasks.TryGetValue(key, out var existing))
            {
                existing = PromptTrustPhoneCertificateOnUiAsync(ex);
                _certPromptTasks[key] = existing;
                _ = existing.ContinueWith(_ =>
                {
                    lock (_certPromptGate)
                    {
                        if (_certPromptTasks.TryGetValue(key, out var current)
                            && ReferenceEquals(current, existing))
                        {
                            _certPromptTasks.Remove(key);
                        }
                    }
                }, TaskScheduler.Default);
            }

            task = existing;
        }

        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    private Task<bool> PromptTrustPhoneCertificateOnUiAsync(OShareCertificateChangedException ex)
    {
        var app = Application.Current;
        if (app?.Dispatcher is null)
        {
            return Task.FromResult(false);
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Show()
        {
            try
            {
                var trusted = ConfirmWindow.Ask(
                    "手机传输证书已变化",
                    $"手机 {ex.Host} 的传输端口证书和上次记录不一致。\n\n" +
                    $"上次指纹：{ShortFingerprint(ex.ExpectedFingerprint)}\n" +
                    $"本次指纹：{ShortFingerprint(ex.ActualFingerprint)}\n\n" +
                    "如果这是你的手机（例如系统更新或重装互联服务后证书变化），点「信任新证书」继续；" +
                    "如果不是，请点「取消」，防止连接到陌生设备。",
                    okText: "信任新证书",
                    cancelText: "取消",
                    glyph: "\uE7BA",
                    owner: app.MainWindow,
                    safeDefault: true);
                if (trusted)
                {
                    OShareCertificateTrust.Trust(ex.Host, ex.ActualFingerprint);
                    Log.Info("Transfer", $"用户已信任手机新传输证书：{ex.Host} 新指纹={ex.ActualFingerprint}");
                }
                else
                {
                    OShareCertificateTrust.Reject(ex.Host, ex.ActualFingerprint);
                    Log.Warn("Transfer", $"用户拒绝信任手机新传输证书：{ex.Host} 新指纹={ex.ActualFingerprint}");
                }

                tcs.TrySetResult(trusted);
            }
            catch (Exception error)
            {
                Log.Exception("Transfer", error, "显示手机传输证书确认弹窗失败");
                tcs.TrySetResult(false);
            }
        }

        try
        {
            app.Dispatcher.BeginInvoke(new Action(Show));
        }
        catch (Exception error)
        {
            Log.Exception("Transfer", error, "派发手机传输证书确认弹窗失败");
            tcs.TrySetResult(false);
        }

        return tcs.Task;
    }

    private static string ShortFingerprint(string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return "（无）";
        }

        return fingerprint.Length <= 24 ? fingerprint : fingerprint[..24] + "…";
    }

    /// <summary>
    /// 手机连接/接收失败走应用内弹窗（不再是 Windows 托盘通知），同类错误 60 秒内只弹一次。
    /// </summary>
    private void ShowPhoneTransferFailureDialog(Exception ex)
    {
        var app = Application.Current;
        if (app?.Dispatcher is null)
        {
            Log.Warn("Transfer", $"手机连接失败（{ex.Message}），当前没有可用 UI 线程，未弹窗");
            return;
        }

        var body = ex.Message + "\n\n请确认手机端「OPPO 互联 / 互传」已开启，且手机与电脑在同一 Wi-Fi 下。";
        var now = DateTimeOffset.Now;
        lock (_phoneFailureDialogGate)
        {
            if (_phoneFailureDialogVisible)
            {
                return;
            }

            if (string.Equals(_lastPhoneFailureDialogMessage, body, StringComparison.Ordinal)
                && now - _lastPhoneFailureDialogAt < TimeSpan.FromSeconds(60))
            {
                Log.Info("Transfer", "手机连接失败弹窗 60 秒内已提示过同类错误，本次不重复弹出");
                return;
            }

            _phoneFailureDialogVisible = true;
            _lastPhoneFailureDialogAt = now;
            _lastPhoneFailureDialogMessage = body;
        }

        void Show()
        {
            try
            {
                ConfirmWindow.Info("手机连接失败", body, "知道了", "\uE7BA", app.MainWindow);
            }
            catch (Exception error)
            {
                Log.Exception("Transfer", error, "显示手机连接失败弹窗异常");
            }
            finally
            {
                lock (_phoneFailureDialogGate)
                {
                    _phoneFailureDialogVisible = false;
                }
            }
        }

        try
        {
            app.Dispatcher.BeginInvoke(new Action(Show));
        }
        catch (Exception error)
        {
            lock (_phoneFailureDialogGate)
            {
                _phoneFailureDialogVisible = false;
            }

            Log.Exception("Transfer", error, "派发手机连接失败弹窗异常");
        }
    }

    /// <summary>传输结果提示走托盘气泡（和手机通知区分开，不占通知列表）。</summary>
    private void NotifyTransfer(string title, string body)
    {
        try
        {
            BalloonPresenter?.Invoke(title, body, null, false);
        }
        catch
        {
            // 提示失败不影响传输本身
        }
    }

    // ------------------------------------------------------------------ //
    // 首次连接确认（连接许可 = 投屏许可，问一次）
    // ------------------------------------------------------------------ //

    private readonly HashSet<string> _connectApprovalsInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _connectApprovalGate = new();
    private readonly Dictionary<string, Task<bool>> _inboundApprovalTasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _inboundApprovalAddresses = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>true = 无感连接（默认，自动发现并列出设备，只自动连接已信任设备）；false = 有感连接（仅手动选择设备/输入 IP）。</summary>
    private bool IsSenselessConnectionMode =>
        !string.Equals(Settings.Current.ConnectionMode, ConnectionModes.Manual, StringComparison.OrdinalIgnoreCase);

    private void ApplyConnectionModeSetting()
    {
        var auto = IsSenselessConnectionMode;
        if (Discovery.AutoConnectEnabled == auto)
        {
            return;
        }

        Discovery.AutoConnectEnabled = auto;
        Log.Info("Device", auto
            ? "连接方式：无感连接（只自动连接已信任设备）"
            : "连接方式：有感连接（仅手动连接）");
    }

    /// <summary>
    /// 信任表判断：以 deviceId（PDID）为主身份；只有拿不到 PDID、退化成 <c>ip:地址</c> 键时
    /// 才按地址匹配。地址是随连接更新的属性，不再作为 PDID 信任的硬门槛，避免同网段 DHCP 换地址后
    /// 已信任手机被自动连接闸门拦住。
    /// </summary>
    private bool IsTrustedPeer(string? deviceId, string address)
    {
        if (string.IsNullOrWhiteSpace(deviceId) && string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        var key = TrustedDeviceStore.BuildKey(deviceId, address);
        if (key is null)
        {
            return false;
        }

        var known = Trusted.Get(key);
        return known?.IsTrusted == true;
    }

    /// <summary>
    /// 自动拨号信任判断（发现层调用）：未信任设备只留在列表，不自动连接。
    /// 与 <see cref="ResolveOutboundLinkType"/> 共用同一套 deviceId 归一化 + 地址匹配口径。
    /// </summary>
    private bool IsTrustedPeerForAutoConnect(string rawAddress, string? reportedDeviceId)
    {
        var address = PeerAddress.Normalize(rawAddress);
        var device = Devices.FindByAddress(address);
        var deviceId = ExtractPdid(reportedDeviceId) ?? ExtractPdid(device?.Id);
        return IsTrustedPeer(deviceId, address);
    }

    /// <summary>
    /// 无感主动拨号的 linkType 策略：
    /// 仅「无感模式 + 信任表 deviceId/地址同时命中」时返回 USB(3)，复用手机 linkType==USB 直接 ACCEPT
    /// 的兼容分支以免手机弹框；未信任/首次连接返回 WLAN(1)，让手机按正常流程确认。
    /// 调用发生在首次确认之前，所以「允许并记住」的第一次拨号仍是 WLAN。
    /// </summary>
    private int ResolveOutboundLinkType(string rawAddress, string? reportedDeviceId)
        => IsTrustedPeerForAutoConnect(rawAddress, reportedDeviceId)
            ? OnetCodec.ScpLinkTypeUsb
            : OnetCodec.ScpLinkTypeWlan;

    /// <summary>
    /// 无感连接：PC 主动拨号前的电脑端确认 / 信任判断。
    /// 已信任且地址一致 → 直接放行不弹框；未信任 → 弹首次连接确认（IP/型号/设备码）；
    /// 拒绝过的地址 → 直接拒绝不再弹。有感连接（manual）不会进到这里。
    /// </summary>
    private Task<bool> ApproveOutboundDeviceAsync(string rawAddress, string? reportedDeviceId)
    {
        var address = PeerAddress.Normalize(rawAddress);
        var device = Devices.FindByAddress(address);
        var deviceId = ExtractPdid(reportedDeviceId) ?? ExtractPdid(device?.Id);
        if (deviceId is null)
        {
            Log.Debug("Trust", $"自动连接 {address} 拿不到稳定设备 id，暂不自动确认/拨号");
            return Task.FromResult(false);
        }

        var key = TrustedDeviceStore.BuildKey(deviceId, address);
        if (key is null)
        {
            return Task.FromResult(false);
        }

        if (IsTrustedPeer(deviceId, address))
        {
            Log.Debug("Trust", $"无感直连：{address} 已信任，直接拨号");
            return Task.FromResult(true);
        }

        if (IsAddressDenied(address))
        {
            return Task.FromResult(false);
        }

        return ApproveOutboundDeviceCoreAsync(key, deviceId, address, device);
    }

    private async Task<bool> ApproveOutboundDeviceCoreAsync(
        string key,
        string deviceId,
        string address,
        DeviceInfo? device)
    {
        try
        {
            var name = FirstNonBlank(device?.DisplayName, address)!;
            var model = device?.Model;
            var protocolId = device?.Id ?? $"scp-{deviceId}";
            var identity = Identities.Observe(protocolId, model, name, address);

            Log.Debug("Trust", $"等待电脑确认：{name} @ {address}");

            var result = await Views.ConnectApprovalWindow.AskAsync(
                name,
                address,
                Settings.Current.CastApprovalTimeoutSeconds,
                identity?.Summary,
                model).ConfigureAwait(false);

            if (!result.Allowed)
            {
                _deniedAddresses.Add(address);
                ClearPendingOutboundTrust(address);
                Log.Warn("Trust", $"用户拒绝了连接 {name} @ {address} —— 不拨号");
                return false;
            }

            _deniedAddresses.Remove(address);
            if (result.TrustDevice)
            {
                // 电脑端已选“允许并记住”，但此时手机还没接受，连接也没成功：
                // 先记为待确认信任候选，等收到手机 interact accept（连接成功）后再写入信任表。
                // 手机拒绝/超时/拨号失败都会清掉候选，避免“电脑单方面信任”。
                lock (_connectApprovalGate)
                {
                    _pendingOutboundTrust[address] = new PendingOutboundTrust(
                        key, deviceId, name, address, identity?.Token, DateTimeOffset.Now);
                }

                Trusted.NoteSeen(key, deviceId, name, address, identity?.Token);
                Log.Info("Trust", $"已允许（记住）：{name} @ {address} —— 等手机接受");
            }
            else
            {
                ClearPendingOutboundTrust(address);
                Trusted.NoteSeen(key, deviceId, name, address, identity?.Token);
                Log.Info("Trust", $"已允许（仅本次）：{name} @ {address}");
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Exception("Trust", ex, $"无感连接电脑端确认失败（{address}）");
            return false;
        }
    }

    /// <summary>
    /// 入站配对确认（由 OnetChannel 在回发 KSC 前调用）。
    /// 已信任的手机直接放行；陌生设备弹一次确认框，拒绝过的地址不再重复弹。
    /// </summary>
    private async Task<bool> ApproveInboundDeviceAsync(OnetChannel.InboundApprovalContext context)
    {
        var deviceId = context.DeviceId;
        // 双栈 socket 上报的地址可能是 ::ffff:a.b.c.d，归一化成 IPv4 再比、再写盘。
        var address = PeerAddress.Normalize(context.Address);
        var key = TrustedDeviceStore.BuildKey(deviceId, address);
        if (key is null)
        {
            Log.Warn("Trust", $"入站配对：拿不到信任键（deviceId 为空，来源 {address}），按拒绝处理");
            return false;
        }

        // 信任记录必须同时匹配 deviceId 和设备地址才直接放行：deviceId 在握手阶段是自称的，
        // 只核对 deviceId 的话，知道已信任手机 deviceId 的设备换个地址就能绕过确认框。
        var known = Trusted.Get(key);
        if (known?.IsTrusted == true
            && PeerAddress.Same(known.Address, address))
        {
            return true;
        }

        if (IsAddressDenied(address))
        {
            return false;
        }

        Task<bool> task;
        lock (_connectApprovalGate)
        {
            if (_inboundApprovalTasks.TryGetValue(key, out var running))
            {
                task = running;
            }
            else
            {
                // 同一地址已有别的设备在等确认：多半是刷不同 deviceId 弹窗，直接拒绝。
                if (_inboundApprovalAddresses.TryGetValue(address, out var pendingKey)
                    && !string.Equals(pendingKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                task = ApproveInboundDeviceCoreAsync(key, deviceId, address, context.DeviceName, context.ModelId);
                _inboundApprovalTasks[key] = task;
                _inboundApprovalAddresses[address] = key;
            }
        }

        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            lock (_connectApprovalGate)
            {
                if (_inboundApprovalTasks.TryGetValue(key, out var current) && ReferenceEquals(current, task))
                {
                    _inboundApprovalTasks.Remove(key);
                    if (_inboundApprovalAddresses.TryGetValue(address, out var pendingKey)
                        && string.Equals(pendingKey, key, StringComparison.OrdinalIgnoreCase))
                    {
                        _inboundApprovalAddresses.Remove(address);
                    }
                }
            }
        }
    }

    private async Task<bool> ApproveInboundDeviceCoreAsync(
        string key,
        string deviceId,
        string address,
        string? reportedName,
        string? reportedModel)
    {
        try
        {
            var device = Devices.FindByAddress(address);
            var name = FirstNonBlank(reportedName, device?.DisplayName, address)!;
            var model = FirstNonBlank(reportedModel, device?.Model);
            // 设备库里还没有这台机器的记录时，用入站 SyncSecure 自报的 PDID 当协议 id，
            // 这样确认框里的设备码对同一台手机是稳定的，方便用户核对。
            var protocolId = device?.Id ?? $"scp-{deviceId}";
            var identity = Identities.Observe(protocolId, model, name, address);
            var identityLine = identity?.Summary;

            Log.Debug("Trust", $"等待电脑确认（入站配对）：{name} @ {address}");

            var result = await Views.ConnectApprovalWindow.AskAsync(
                name,
                address,
                Settings.Current.CastApprovalTimeoutSeconds,
                identityLine,
                model).ConfigureAwait(false);

            if (!result.Allowed)
            {
                _deniedAddresses.Add(address);
                Log.Warn("Trust", $"用户拒绝了 {name} @ {address} 的入站配对 —— 不下发 KSC");
                return false;
            }

            _deniedAddresses.Remove(address);
            if (result.TrustDevice)
            {
                Trusted.Trust(key, deviceId, name, address, identity?.Token);
            }
            else
            {
                Trusted.NoteSeen(key, deviceId, name, address, identity?.Token);
            }

            Log.Info("Trust", $"已允许配对：{name} @ {address}"
                              + (result.TrustDevice ? "（记住）" : "（仅本次）"));
            return true;
        }
        catch (Exception ex)
        {
            Log.Exception("Trust", ex, $"入站配对确认失败（{address}）");
            return false;
        }
    }

    /// <summary>用户当场拒绝过的地址：投屏直接回绝，不再重复弹框（和 WinUI NoteDeviceDenied 同义）。</summary>
    private readonly HashSet<string> _deniedAddresses = new(StringComparer.OrdinalIgnoreCase);

    private bool IsAddressDenied(string? address)
        => !string.IsNullOrEmpty(address) && _deniedAddresses.Contains(address);

    /// <summary>
    /// 电脑端已选“允许并记住”、但手机端还没接受（interact accept）的信任候选。
    /// 只有连接成功（收到手机端 accept）才真正写入信任表。
    /// </summary>
    private sealed record PendingOutboundTrust(
        string Key,
        string DeviceId,
        string Name,
        string Address,
        string? IdentityToken,
        DateTimeOffset At);

    private readonly Dictionary<string, PendingOutboundTrust> _pendingOutboundTrust =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>同一地址的「请手机确认」提示冷却，避免自动重拨时反复弹通知。</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _phoneConfirmNoticeAt =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// PC 已向手机发出 interact hello、进入等手机 accept 阶段：非 USB 声明下手机通常会弹出确认，
    /// 在电脑上弹一条提示告知用户去手机上点允许。
    /// </summary>
    private void OnPhoneConfirmRequested(string rawAddress)
    {
        var address = PeerAddress.Normalize(rawAddress);
        if (address.Length == 0)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        if (_phoneConfirmNoticeAt.TryGetValue(address, out var last)
            && now - last < TimeSpan.FromSeconds(30))
        {
            return;
        }

        _phoneConfirmNoticeAt[address] = now;
        var name = FirstNonBlank(Devices.FindByAddress(address)?.DisplayName, address)!;
        Log.Info("Session", $"等待手机确认：{name} @ {address}");
        PhoneConfirmWindow.ShowForAddress(address, name);
    }

    private void ClearPendingOutboundTrust(string rawAddress)
    {
        if (string.IsNullOrWhiteSpace(rawAddress))
        {
            return;
        }

        var address = PeerAddress.Normalize(rawAddress);
        PhoneConfirmWindow.CloseForAddress(address);
        lock (_connectApprovalGate)
        {
            _pendingOutboundTrust.Remove(address);
        }
    }

    private static string? FirstNonBlank(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private void OnInteractAcceptedForTrust(string rawAddress)
    {
        if (string.IsNullOrWhiteSpace(rawAddress))
        {
            return;
        }

        var address = PeerAddress.Normalize(rawAddress);
        PhoneConfirmWindow.CloseForAddress(address);
        PendingOutboundTrust? pending = null;
        lock (_connectApprovalGate)
        {
            if (_pendingOutboundTrust.TryGetValue(address, out var candidate))
            {
                _pendingOutboundTrust.Remove(address);
                // 超过 5 分钟的候选视为过期（例如中途程序卡顿/重连换了流程），不补写信任。
                if (DateTimeOffset.Now - candidate.At <= TimeSpan.FromMinutes(5))
                {
                    pending = candidate;
                    // 与 ForgetDevice 共用同一把锁：别在「忘记设备」清掉信任之后又把旧候选写回来。
                    Trusted.Trust(pending.Key, pending.DeviceId, pending.Name, pending.Address, pending.IdentityToken);
                }
            }
        }

        if (pending is null)
        {
            // 事件在 socket 读循环里抛，这里只记日志。
            // 没有待写入信任项时（例如“只这一次”/有感手动连接），手机 accept 不会升级成长期信任。
            Log.Debug("Trust", $"手机端已接受连接 @ {address}（无待写入的信任项）");
            return;
        }

        // 双方都确认且连接真正成功：电脑端此前选了“允许并记住”，手机端也回了 accept。
        Log.Info("Trust", $"手机已接受并写入信任：{pending.Name} @ {pending.Address}");
    }

    private async Task AskConnectApprovalAsync(string address)
    {
        try
        {
            var device = Devices.FindByAddress(address);
            var deviceId = ExtractPdid(device?.Id);
            var key = TrustedDeviceStore.BuildKey(deviceId, address);
            if (key is null)
            {
                Log.Warn("Trust", $"连接确认：{address} 拿不到信任键（设备 id 不是 scp-<hex>），不询问");
                return;
            }

            if (Trusted.IsTrusted(key))
            {
                _deniedAddresses.Remove(address);
                Log.Debug("Trust", $"连接：{address}（key={key}）以前允许过，直接放行");
                return;
            }

            lock (_connectApprovalGate)
            {
                if (!_connectApprovalsInFlight.Add(key))
                {
                    return;     // 上一轮询问还没结束
                }
            }

            try
            {
                var name = string.IsNullOrWhiteSpace(device?.DisplayName) ? address : device!.DisplayName;

                // TOFU：这台设备是不是第一次出现、设备码是多少。设备码由稳定 id 派生，IP 变了也不变，
                // 用户以后看到同一个码就知道是同一台；只有 IP 的设备没有码，框里就少这一行。
                var identity = Identities.Observe(device?.Id, device?.Model, name, address);
                var identityLine = identity?.Summary;

                Log.Debug("Trust", $"等待电脑确认（入站连接）：{name} @ {address}");

                var result = await Views.ConnectApprovalWindow.AskAsync(
                    name,
                    address,
                    Settings.Current.CastApprovalTimeoutSeconds,
                    identityLine).ConfigureAwait(false);

                if (!result.Allowed)
                {
                    _deniedAddresses.Add(address);
                    Log.Warn("Trust", $"用户拒绝了 {name} @ {address} 的连接 —— 不写信任名单，投屏也会被回绝");
                    return;
                }

                _deniedAddresses.Remove(address);

                if (result.TrustDevice)
                {
                    Trusted.Trust(key, deviceId, name, address, identity?.Token);
                }
                else
                {
                    Trusted.NoteSeen(key, deviceId, name, address, identity?.Token);
                }

                Log.Info("Trust", $"已允许连接：{name} @ {address}"
                                   + (result.TrustDevice ? "（记住）" : "（仅本次）"));
            }
            finally
            {
                lock (_connectApprovalGate)
                {
                    _connectApprovalsInFlight.Remove(key);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Exception("Trust", ex, $"连接确认失败（{address}）");
        }
    }

    /// <summary>设备库 Id（<c>scp-&lt;hex&gt;</c>）→ 纯 PDID；取不到返回 null（信任键退化成 ip:地址）。</summary>
    private static string? ExtractPdid(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return null;
        }

        var id = deviceId.StartsWith("scp-", StringComparison.OrdinalIgnoreCase) ? deviceId[4..] : deviceId;
        return id.Length is >= 8 and <= 32 && id.All(Uri.IsHexDigit) ? id.ToUpperInvariant() : null;
    }

    private void QueuePhoneNotification(NotificationItem item)
    {
        if (item is null)
        {
            return;
        }

        // 手机帧里的 AppName 经常就是包名（com.tencent.mm）：先翻成中文名，
        // 翻不出来写「手机通知」——通知上不摆包名（用户 2026-12-14 的明确要求）。
        NoticeApps.Normalize(item);

        if (!Settings.Current.EnableNotificationSync)
        {
            Log.Debug("Notice", $"已关闭「接收手机通知」，丢弃：{LogSensitive.Text(item.AppName)} / {LogSensitive.Text(item.DisplayTitle)}");
            return;
        }

        // 先记住见过的应用（即使后面被屏蔽/静音也记），通知页的应用过滤列表才能列全。
        var appKey = NoticeAppKey(item);
        RememberNoticeApp(appKey, item.DisplayAppName);

        // 黑名单 / 白名单：被过滤的应用默认完全不通知（不进列表、不弹窗、不响铃）；
        // 但如果在通知页给它勾了「额外记录」，只写进通知记录并显示在列表，仍然不提醒。
        var filtered = IsNoticeFilteredByApp(item);
        if (filtered && !IsNoticeExtraRecordApp(item, appKey))
        {
            var modeName = string.Equals(Settings.Current.NoticeFilterMode, NoticeFilterModes.Whitelist,
                StringComparison.OrdinalIgnoreCase) ? "白名单" : "黑名单";
            Log.Info("Notice", $"[FILTER] 按{modeName}丢弃：{LogSensitive.Text(item.AppName)}"
                               + $"（{LogSensitive.Text(appKey)}） / {LogSensitive.Text(item.DisplayTitle)}");
            return;
        }

        // [!] 10152、46999 两条通道和 OnetChannel.NotificationSink 会各投递一次同一条通知；
        //     列表只保留本轮第一条，避免手机每 10 秒整份重推的快照堆出重复项。
        //     静音只影响弹窗/声音，不影响列表（和设置页说明一致）。
        // 图标先瘦身：按应用共享一份 96px PNG，列表 3000 条不再各挂几百 KB 的原图。
        item.IconBytes = NoticeIcons.Slim(appKey, item.IconBytes);

        var listKey = NoticeKey(item);
        lock (_seenNoticeGate)
        {
            // 手机每 10 秒整份重推，这个集合只用来吃掉同一批里的重复项；
            // 启动加载通知记录时也会把历史 key 填进来，避免重推把历史再记一遍。
            // 不设上限会一直涨，超过上限直接清空重来（最坏情况只是同一条再进列表一次）。
            if (_listedNoticeKeys.Count > NotificationCenter.MaxItems + 2000)
            {
                _listedNoticeKeys.Clear();
            }

            if (!_listedNoticeKeys.Add(listKey))
            {
                Log.Debug("Notice", $"[NOTICE] 已在列表，跳过：{LogSensitive.Text(item.AppName)} / {LogSensitive.Text(item.DisplayTitle)}");
                return;
            }
        }

        Notifications.Add(item);
        Log.Info("Notice", filtered
            ? $"[RECORD] 额外记录（不提醒）：{LogSensitive.Text(item.AppName)} / {LogSensitive.Text(item.DisplayTitle)}"
            : $"[NOTICE] 进列表：{LogSensitive.Text(item.AppName)} / {LogSensitive.Text(item.DisplayTitle)}"
              + (item.HasIcon ? "（带图标）" : "（无图标）"));

        if (filtered)
        {
            return;
        }

        if (!Settings.Current.ShowNotificationToast)
        {
            return;
        }

        if (IsNoticeMuted(appKey))
        {
            Log.Info("Notice", $"按设置跳过 {LogSensitive.Text(item.AppName)}（{LogSensitive.Text(appKey)}）的通知：{LogSensitive.Text(item.DisplayTitle)}");
            return;
        }

        // 弹窗单独走 24 小时判重：列表可以保留手机当前通知栏，旧快照不再重复打扰。
        if (!AcceptNotice(item))
        {
            return;
        }

        try
        {
            // 启动/刚连上手机的前 10 秒，手机推的是连接前的存量通知：
            // 默认只进列表，不弹不响（和 WinUI 2026-12-10 之后的默认一致）。
            if (DateTimeOffset.Now - _noticeWindowStart < TimeSpan.FromSeconds(10))
            {
                var mode = Settings.Current.StartupNoticeMode;
                if (mode == 2)
                {
                    Log.Info("Notice", $"[存量] 只进列表不提醒：{LogSensitive.Text(item.AppName)} / {LogSensitive.Text(item.DisplayTitle)}");
                    return;
                }

                if (mode == 0)
                {
                    Interlocked.Increment(ref _noticeBacklogCount);
                    Log.Info("Notice", $"[存量] 进列表，窗口结束后汇总：{LogSensitive.Text(item.AppName)} / {LogSensitive.Text(item.DisplayTitle)}");
                    return;
                }
            }

            PopupNotice(item);
        }
        catch (Exception ex)
        {
            Log.Exception("Notice", ex, "通知上屏失败");
        }
    }

    /// <summary>
    /// 10152 / 46999 任一通道的连接状态变化。和 WinUI 的
    /// <c>AppServices.OnPeerStateChanged</c> 对齐：
    /// 连上就把设备标成已连接；断开必须等两条设备级通道都空、投屏也停了，才降级。
    /// </summary>
    private void OnPeerStateChanged(object? sender, string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }

        var space = message.IndexOf(' ');
        var peer = space > 0 ? message[(space + 1)..] : string.Empty;
        var address = PeerAddressOf(peer);

        if (message.StartsWith("已连接", StringComparison.Ordinal))
        {
            OnPeerPaired(address);
            return;
        }

        // 一条通道断了不代表设备断了：10152 和 46999 共用同一个设备级连接。
        if (Onet.HasActivePeer || DataBus.HasActivePeer || Odmf.IsMediaSessionAlive)
        {
            Log.Debug("Session", $"一条通道断开（{address}），设备级连接仍在");
            return;
        }

        UiThread.Post(() => ClearConnectedIf(address));
    }

    /// <summary>连上的设备：优先按 IP 认领 SDP 里已有的那台，没有就补一条 phone-IP 记录。</summary>
    private void OnPeerPaired(string address)
    {
        if (string.IsNullOrEmpty(address))
        {
            return;
        }

        UiThread.Post(() =>
        {
            try
            {
                var device = Devices.FindByAddress(address);
                if (device is null)
                {
                    device = Devices.Upsert(new DeviceInfo
                    {
                        Id = $"phone-{address.Replace('.', '-')}",
                        Name = string.Empty,
                        Address = address,
                        Port = 10152,
                        Channel = DeviceChannel.Lan,
                        ServiceType = "scp.device",
                        Manufacturer = "OPPO",
                        OsVersion = "Android",
                        State = DeviceState.Online,
                        LastSeen = DateTimeOffset.Now,
                    });
                }

                // PDID 是主身份，地址是属性：同一台已信任手机连上后把信任表里的旧地址刷成新地址。
                var pdid = ExtractPdid(Onet.PeerDeviceId)
                           ?? ExtractPdid(DataBus.PeerDeviceId)
                           ?? ExtractPdid(device.Id);
                if (pdid is not null)
                {
                    Trusted.UpdateAddress(pdid, address);
                }

                var previous = Devices.All.FirstOrDefault(d => d.IsConnected);
                if (previous is not null && !ReferenceEquals(previous, device))
                {
                    Devices.MarkDisconnected(previous.Id);
                }

                // 同一条连接会被 10152/46999 各报一次，已经是 Connected 就不重复累计次数/写日志。
                if (device.State != DeviceState.Connected)
                {
                    Devices.MarkConnected(device.Id);
                    Log.Info("Session", $"已连接 {LogSensitive.Text(device.DisplayName)}（{device.EndpointText}）");
                }
            }
            catch (Exception ex)
            {
                Log.Exception("Session", ex, $"登记已连接的设备失败（{address}）");
            }
        });
    }

    /// <summary>只在「当前连着的正是这台」时降级，避免多台设备的收尾互相顶掉。</summary>
    private void ClearConnectedIf(string address, bool deviceChannelsMustBeDown = false)
    {
        if (deviceChannelsMustBeDown && (Onet.HasActivePeer || DataBus.HasActivePeer))
        {
            // 投屏结束 ≠ 设备断开：剪贴板/文件中转还挂在 10152/46999 上。
            return;
        }

        var current = Devices.All.FirstOrDefault(d => d.IsConnected);
        if (current is null)
        {
            return;
        }

        if (!string.IsNullOrEmpty(address) && !PeerAddress.Same(current.Address, address))
        {
            return;
        }

        Devices.MarkDisconnected(current.Id);
        Log.Info("Session", $"已断开连接（{LogSensitive.Text(current.DisplayName)}）");
    }

    /// <summary>
    /// 用户点「断开」：**真的断链**，不是只把列表状态改回在线（2026-12-15 用户现场：
    /// 断开后 TCP 还 ESTABLISHED，手机照旧推通知/剪贴板）。做四件事：
    /// ① 压住自动拨号 + 拒收它主动连回（无感连接每 ~20s 就会自己拨回来，不拒收等于没断）；
    /// ② 投屏活着先走正常收尾（bye + screen_cast_disconnect，要趁 DataBus 还在时发）；
    /// ③ 关掉 10152 / 46999 的全部连接；④ 列表降级。恢复靠用户再点「连接」（<see cref="ResumeDevice"/>）。
    /// </summary>
    public void DisconnectDevice(DeviceInfo device)
    {
        var address = PeerAddress.Normalize(device.Address);
        if (address.Length == 0)
        {
            Devices.MarkDisconnected(device.Id);
            return;
        }

        Discovery.SuppressAutoConnect(address);
        Onet.RefusePeer(address);
        DataBus.RefusePeer(address);
        Devices.MarkDisconnected(device.Id);

        _ = Task.Run(async () =>
        {
            try
            {
                if (Odmf.HasLivePairedSession)
                {
                    await Odmf.RequestStopCastAsync("用户断开设备").ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.Exception("Session", ex, "断开前收尾投屏失败（继续断链）");
            }

            var dropped = Onet.DropPeerConnections("用户断开设备")
                        + DataBus.DropPeerConnections("用户断开设备");
            Log.Info("Session", $"已断开 {LogSensitive.Text(device.DisplayName)}：关闭 {dropped} 条连接，"
                                + "自动重连已暂停、连入已拒收 —— 点「连接」才会恢复");
        });
    }

    /// <summary>用户点「连接」前调用：解除「断开」时设下的自动拨号暂停与连入拒收。</summary>
    public void ResumeDevice(string address)
    {
        Discovery.ResumeAutoConnect(address);
        Onet.AllowPeer(address);
        DataBus.AllowPeer(address);
        // 用户明确点了「连接」/手动输入 IP：清掉此前拒绝留下的拦截，允许重新确认和投屏。
        var ip = PeerAddress.Normalize(address);
        _deniedAddresses.Remove(ip);
        _deniedAddresses.Remove(address);
    }

    /// <summary>
    /// 用户点「忘记这台设备」：除了从设备列表删除，还要清掉本机信任记录、待确认信任和
    /// SCP 配对密钥；否则下次启动重新发现该手机时，自动连接仍会按旧信任直接拨号。
    /// </summary>
    public void ForgetDevice(DeviceInfo device)
    {
        var address = PeerAddress.Normalize(device.Address);
        var pdid = ExtractPdid(device.Id);
        if (pdid is null && address.Length > 0 && PeerAddress.Same(Onet.PeerIp, address))
        {
            pdid = ExtractPdid(Onet.PeerDeviceId);
        }

        if (pdid is null && address.Length > 0 && PeerAddress.Same(DataBus.PeerIp, address))
        {
            pdid = ExtractPdid(DataBus.PeerDeviceId);
        }

        // 先压住自动拨号和连入，再断开/删信任：防止一个已排队的自动拨号或手机回连
        // 在“忘记”之后把设备重新连上（用户点「连接」时 ResumeDevice 会恢复）。
        if (address.Length > 0)
        {
            Discovery.SuppressAutoConnect(address);
            Onet.RefusePeer(address);
            DataBus.RefusePeer(address);
        }

        if (device.IsConnected)
        {
            DisconnectDevice(device);
        }

        // 与 OnInteractAcceptedForTrust 共用锁：清掉待确认信任和信任条目必须原子完成，
        // 否则手机 accept 可以在 Clear 之后、Remove 之前把旧候选写回信任表（2026-12-31）。
        lock (_connectApprovalGate)
        {
            if (pdid is not null)
            {
                Trusted.Remove(pdid);
                _kscStore.Remove(pdid);
            }

            if (address.Length > 0)
            {
                Trusted.Remove(TrustedDeviceStore.BuildKey(null, address));
                ClearPendingOutboundTrust(address);
                _deniedAddresses.Remove(address);
                _phoneConfirmNoticeAt.TryRemove(address, out _);
            }
        }

        Devices.Remove(device.Id);
        Log.Info("Device", $"已忘记设备 {LogSensitive.Text(device.DisplayName)} @ {address}"
                          + (pdid is null ? string.Empty : $"（已移除信任记录与配对密钥 {pdid}）"));
    }

    /// <summary>
    /// 程序退出前的主动断链（<see cref="DisposeAsync"/> 第一件事，2026-12-15 用户要求）。
    ///
    /// <para>顺序不能乱：① 先压住自动拨号 + 拒收连入（否则手机在我们收尾的几百毫秒里
    /// 又拨回来，断了个寂寞）；② 投屏活着先走 <c>bye</c>（<c>notifyPhone:false</c> ——
    /// 退出**不能**把手机踢回桌面）；③ 关掉 10152 / 46999 全部连接（正常 FIN，不是进程带走）；
    /// ④ 给 FIN 留 250ms 再往下 Dispose。</para>
    /// </summary>
    private void DisconnectBeforeExit()
    {
        var peers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in Devices.All)
        {
            var address = PeerAddress.Normalize(device.Address);
            if (address.Length > 0)
            {
                peers.Add(address);
            }
        }

        foreach (var address in peers)
        {
            Discovery.SuppressAutoConnect(address);
            Onet.RefusePeer(address);
            DataBus.RefusePeer(address);
        }

        foreach (var device in Devices.All)
        {
            if (device.IsConnected)
            {
                Devices.MarkDisconnected(device.Id);
            }
        }

        try
        {
            if (Odmf.HasLivePairedSession)
            {
                // 退出路径：不动手机界面，只发 bye 有序拆会话。
                Odmf.RequestStopCastAsync("程序退出", notifyPhone: false)
                    .Wait(TimeSpan.FromMilliseconds(1200));
            }
        }
        catch (Exception ex)
        {
            Log.Exception("Session", ex, "退出前收尾投屏失败（继续断链）");
        }

        var dropped = Onet.DropPeerConnections("程序退出")
                    + DataBus.DropPeerConnections("程序退出");
        Log.Info("Session", $"退出前已断开连接：关闭 {dropped} 条链路（{(peers.Count == 0 ? "无历史设备" : LogSensitive.Text(string.Join(", ", peers)))}）");

        try
        {
            // 让 FIN 真正发出去再 Dispose：以前进程被 Environment.Exit 带走，
            // 手机侧看到的可能是半开连接，会话表要等它自己超时才释放。
            Thread.Sleep(250);
        }
        catch (Exception ex)
        {
            Log.Debug("Session", $"退出等待 FIN 失败：{ex.GetType().Name}");
        }
    }

    private static string PeerAddressOf(string peer)
    {
        if (string.IsNullOrEmpty(peer))
        {
            return string.Empty;
        }

        var normalized = PeerAddress.Normalize(peer);
        if (!string.Equals(normalized, peer, StringComparison.OrdinalIgnoreCase))
        {
            return normalized;
        }

        var colon = peer.LastIndexOf(':');
        return colon > 0 ? peer[..colon] : peer;
    }

    private void OnDevicesChangedForNoticeWindow(object? sender, EventArgs e)
    {
        var connected = Devices.All.Any(d => d.IsConnected);
        if (connected && !_hadConnectedDevice)
        {
            BeginNoticeWindow();
        }

        _hadConnectedDevice = connected;
    }

    private void BeginNoticeWindow()
    {
        _noticeWindowStart = DateTimeOffset.Now;
        Interlocked.Exchange(ref _noticeBacklogCount, 0);

        var previous = _noticeWindowCts;
        _noticeWindowCts = null;
        try
        {
            previous?.Cancel();
            previous?.Dispose();
        }
        catch
        {
            // 上一轮已经结束
        }

        var cts = new CancellationTokenSource();
        _noticeWindowCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var count = Interlocked.Exchange(ref _noticeBacklogCount, 0);
            if (count <= 0 || cts.IsCancellationRequested)
            {
                return;
            }

            UiThread.Post(() =>
            {
                try
                {
                    // 汇总条也遵守「自绘 / 系统通知」的选择，不能一条走浮层、一条走系统。
                    ShowNotice(
                        "已同步手机通知",
                        $"{count} 条连接前的通知已放进通知列表，没有逐条打扰。",
                        null,
                        "手机通知");
                }
                catch (Exception ex)
                {
                    Log.Exception("Notice", ex, "同步汇总提示显示失败");
                }
            });
        });
    }

    private static string NoticeAppKey(NotificationItem item) => NotificationKeys.AppKey(item);

    /// <summary>同一条通知的稳定 key：手机 notificationKey（没有就用内容） + 应用 + 标题 + 正文。</summary>
    private static string NoticeKey(NotificationItem item) => NotificationKeys.ContentKey(item);

    /// <summary>该应用是否在「额外记录」清单里（按包名、应用名或组合 key 匹配）。</summary>
    private bool IsNoticeExtraRecordApp(NotificationItem item, string appKey)
    {
        var list = Settings.Current.NoticeRecordApps;
        if (list is null || list.Count == 0)
        {
            return false;
        }

        var packageName = item.PackageName?.Trim() ?? string.Empty;
        var appName = item.AppName?.Trim() ?? string.Empty;
        return list.Any(k =>
            !string.IsNullOrWhiteSpace(k)
            && (string.Equals(k, appKey, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(packageName)
                    && string.Equals(k, packageName, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(appName)
                    && string.Equals(k, appName, StringComparison.OrdinalIgnoreCase))));
    }

    private bool IsNoticeMuted(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        return Settings.Current.NoticeMutedApps.Any(
            m => string.Equals(m, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 黑名单 / 白名单过滤：返回 true = 这条通知完全不通知。
    /// 同时按包名、应用名和组合 key 匹配，避免手机上给了包名而清单里存的是应用名时漏拦。
    /// </summary>
    private bool IsNoticeFilteredByApp(NotificationItem item)
    {
        var settings = Settings.Current;
        var list = settings.NoticeFilterApps;
        if (list is null || list.Count == 0)
        {
            // 黑名单空 = 全部通知；白名单空 = 全部不通知。
            return string.Equals(settings.NoticeFilterMode, NoticeFilterModes.Whitelist,
                StringComparison.OrdinalIgnoreCase);
        }

        var appKey = NoticeAppKey(item);
        var packageName = item.PackageName?.Trim() ?? string.Empty;
        var appName = item.AppName?.Trim() ?? string.Empty;
        var listed = list.Any(k =>
            string.Equals(k, appKey, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(packageName)
                && string.Equals(k, packageName, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(appName)
                && string.Equals(k, appName, StringComparison.OrdinalIgnoreCase)));

        var whitelist = string.Equals(settings.NoticeFilterMode, NoticeFilterModes.Whitelist,
            StringComparison.OrdinalIgnoreCase);
        return whitelist ? !listed : listed;
    }

    /// <summary>
    /// 通知准入：按应用记录 + 24 小时判重。返回 false 表示这条是手机快照重推的旧通知，
    /// 不再进列表，也不弹。静音判断由调用方单独做，保证「静音仍进列表」。
    /// </summary>
    private bool AcceptNotice(NotificationItem item)
    {
        EnsureSeenLoaded();
        var key = NoticeKey(item);
        var now = DateTimeOffset.Now;

        lock (_seenNoticeGate)
        {
            // 判重表只在变大或隔了 6 小时才清理，避免每来一条通知都整表扫一遍（也少一次 ToList 分配）。
            if (_seenNoticeKeys!.Count > 1500 || now - _seenPrunedAt > TimeSpan.FromHours(6))
            {
                PruneSeenKeys(now);
                _seenPrunedAt = now;
            }

            if (_seenNoticeKeys.ContainsKey(key))
            {
                Log.Debug("Notice", $"[NOTICE] 快照重推，跳过：{LogSensitive.Text(item.AppName)} / {LogSensitive.Text(item.DisplayTitle)}");
                return false;
            }

            _seenNoticeKeys[key] = now;
        }

        SaveSeen();
        return true;
    }

    /// <summary>
    /// 清理判重表（调用方必须已持有 <see cref="_seenNoticeGate"/>）。
    /// 24 小时内的保留；万一手机一小时内推了几千条不同通知，再压到最近 6 小时 + 数量上限，
    /// 防止这张表在几天长跑里悄悄长到几十 MB。
    /// </summary>
    private void PruneSeenKeys(DateTimeOffset now)
    {
        var stale = new List<string>(Math.Min(_seenNoticeKeys!.Count, 64));
        foreach (var pair in _seenNoticeKeys)
        {
            if (now - pair.Value > TimeSpan.FromHours(24))
            {
                stale.Add(pair.Key);
            }
        }

        foreach (var key in stale)
        {
            _seenNoticeKeys.Remove(key);
        }

        if (_seenNoticeKeys.Count <= 4000)
        {
            return;
        }

        stale.Clear();
        foreach (var pair in _seenNoticeKeys)
        {
            if (now - pair.Value > TimeSpan.FromHours(6))
            {
                stale.Add(pair.Key);
            }
        }

        foreach (var key in stale)
        {
            _seenNoticeKeys.Remove(key);
        }
    }

    /// <summary>
    /// 算出这条通知该用多少背景不透明度；返回 false 表示「这次不弹」。
    ///
    /// <para>全屏（玩游戏）时有三种选择：0 不弹、1 透明弹、2 和平时一样（#450/#451）。
    /// 判据每次现问，进游戏那一刻就生效。</para>
    /// </summary>
    private bool TryGetNoticeBackdrop(out double backdrop)
    {
        backdrop = Settings.Current.NoticeToastBackdrop;

        if (!Interop.FullScreenDetector.IsFullScreen())
        {
            return true;
        }

        switch (Settings.Current.NoticeFullScreenMode)
        {
            case 0:
                return false;
            case 1:
                backdrop = Settings.Current.NoticeFullScreenBackdrop;
                return true;
            default:
                return true;
        }
    }

    private void PopupNotice(NotificationItem item)
    {
        var title = item.DisplayTitle;
        var body = item.Text;

        UiThread.Post(() =>
        {
            try
            {
                ShowNotice(title, body, item.IconBytes, item.DisplayAppName);
            }
            catch (Exception ex)
            {
                Log.Exception("Notice", ex, "通知浮层显示失败");
            }
        });
    }

    /// <summary>
    /// 通知的两条路，由设置里的「弹出形式」决定：
    /// 0 应用内浮层（自绘）—— WPF 自己画右下角卡片，能带手机应用图标、时长可控，但锁屏/勿扰看不到；
    /// 1 系统通知 —— 走 Windows 的通知通道（托盘气泡），能进通知中心、跟随系统勿扰；
    /// 没有托盘时系统那一路没有载体，退回自绘浮层，保证不会“设置开了却什么都不弹”。
    /// </summary>
    private void ShowNotice(string title, string body, byte[]? icon, string appName)
    {
        // 系统通知优先走真 Windows Toast（进入通知中心，锁屏/勿扰/全屏判定都跟随系统）。
        // 只有 Toast 通道没注册成功时，才退回旧通道：
        // - Win10 用托盘气泡；
        // - Win11 气泡不可见（#318），直接退回自绘浮层，至少屏幕上有东西。
        var isWin11 = Environment.OSVersion.Version.Build >= 22000;
        var useSystemNotice = !Settings.Current.NoticeToastOverlay;
        var soundEnabled = Settings.Current.NoticeSound && Settings.Current.NoticeVolume > 0;

        if (useSystemNotice)
        {
            if (WindowsToastNotice.IsAvailable
                && WindowsToastNotice.Show(title, body, icon, soundEnabled, () =>
                {
                    // Toast 在后台发送失败：投回 UI 线程用自绘浮层兜底，不能静默丢掉。
                    UiThread.Post(() =>
                    {
                        try
                        {
                            ShowOverlayNotice(title, body, icon, appName);
                            Log.Warn("Notice", $"[NOTICE] Toast 发送失败，已退回自绘浮层：{LogSensitive.Text(title)}");
                        }
                        catch (Exception ex)
                        {
                            Log.Exception("Notice", ex, "Toast 失败后自绘浮层显示失败");
                        }
                    });
                }))
            {
                Log.Info("Notice", $"[NOTICE] 系统 Toast：{LogSensitive.Text(appName)} / {LogSensitive.Text(title)}");
                return;
            }

            if (!isWin11 && BalloonPresenter is not null)
            {
                // Win10 托盘气泡本身也是系统通知：实参 soundEnabled 决定用 Windows 原生提示音还是静音。
                BalloonPresenter!(title, body, null, soundEnabled);
                Log.Info("Notice", $"[NOTICE] 系统托盘气泡：{LogSensitive.Text(appName)} / {LogSensitive.Text(title)}");
                return;
            }

            Log.Warn("Notice", "Windows Toast 通道不可用，已自动退回自绘浮层");
        }

        ShowOverlayNotice(title, body, icon, appName);
    }

    /// <summary>
    /// 自绘浮层的完整显示流程（全屏策略、外观、自带 chime 都只在这里处理）。
    /// 系统 Toast 不经过这里，避免自绘设置影响原生通知的显示/声音。
    /// </summary>
    private void ShowOverlayNotice(string title, string body, byte[]? icon, string appName)
    {
        if (!TryGetNoticeBackdrop(out var backdrop))
        {
            Log.Info("Notice", $"[全屏] 不弹提示：{LogSensitive.Text(appName)} / {LogSensitive.Text(title)}");
            return;
        }

        OHelper.Wpf.Views.NoticeToastWindow.Show(
            title, body, Settings.Current.NoticeToastSeconds, icon, appName, backdrop,
            Settings.Current.NoticeToastAutoHeightBeta,
            Settings.Current.NoticeToastMaxHeight);
        PlayNoticeChime();
        Log.Info("Notice", $"[NOTICE] 自绘浮层：{LogSensitive.Text(appName)} / {LogSensitive.Text(title)}（背景 {backdrop:0.##}）");
    }

    /// <summary>
    /// 自绘浮层没有系统提示音，只在这条路补播自带 chime；
    /// 系统 Toast / 托盘气泡的提示音由 Windows 原生通知音负责，不能再走这里，否则会双响。
    /// </summary>
    private void PlayNoticeChime()
    {
        if (Settings.Current.NoticeSound)
        {
            NoticeChime.Play();
        }
    }

    private void RememberNoticeApp(string key, string displayName)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        EnsureSeenLoaded();
        lock (_seenNoticeGate)
        {
            if (_seenNoticeApps!.TryGetValue(key, out var existing) && existing == displayName)
            {
                return;
            }

            _seenNoticeApps[key] = string.IsNullOrWhiteSpace(displayName) ? key : displayName;
        }

        SaveSeen();
    }

    private void EnsureSeenLoaded()
    {
        lock (_seenNoticeGate)
        {
            if (_seenNoticeKeys is not null)
            {
                return;
            }

            _seenNoticeKeys = new Dictionary<string, DateTimeOffset>();
            _seenNoticeApps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                var seenFile = Path.Combine(AppPaths.ConfigDirectory, "notice-seen.json");
                if (File.Exists(seenFile))
                {
                    _seenNoticeKeys = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(
                        File.ReadAllText(seenFile)) ?? _seenNoticeKeys;
                }

                var appsFile = Path.Combine(AppPaths.ConfigDirectory, "notice-apps.json");
                if (File.Exists(appsFile))
                {
                    _seenNoticeApps = JsonSerializer.Deserialize<Dictionary<string, string>>(
                        File.ReadAllText(appsFile))
                        ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Notice", "读通知判重记录失败：" + ex.Message);
            }
        }
    }

    /// <summary>
    /// 通知判重记录「攒一下再写」。
    ///
    /// 原来每进来一条通知就把 `notice-seen.json` / `notice-apps.json` 整个重写一遍；
    /// 手机那边是每 10 秒把通知栏整份重推一次，连着几十条时就是一串小而频繁的写盘
    /// （任务管理器里看到的那点「持续写入」有一部分就是这里）。
    /// 现在改成「最后一次改动后 3 秒合并写一次」，退出时再兜一次。
    /// </summary>
    private void SaveSeen()
    {
        var app = Application.Current;
        if (app is null || !app.Dispatcher.CheckAccess())
        {
            // 退出/后台路径：立刻写，别把改动弄丢
            FlushSeen();
            return;
        }

        if (_seenSaveTimer is null)
        {
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                FlushSeen();
            };
            _seenSaveTimer = timer;
        }

        // 重启计时：连续来通知时只在最后一波之后写一次
        _seenSaveTimer.Stop();
        _seenSaveTimer.Start();
    }

    private void FlushSeen()
    {
        lock (_seenNoticeGate)
        {
            try
            {
                if (_seenNoticeKeys is null || _seenNoticeApps is null)
                {
                    return;
                }

                AtomicFile.WriteAllText(
                    Path.Combine(AppPaths.ConfigDirectory, "notice-seen.json"),
                    JsonSerializer.Serialize(_seenNoticeKeys));
                AtomicFile.WriteAllText(
                    Path.Combine(AppPaths.ConfigDirectory, "notice-apps.json"),
                    JsonSerializer.Serialize(_seenNoticeApps));
            }
            catch (Exception ex)
            {
                Log.Warn("Notice", "写通知判重记录失败：" + ex.Message);
            }
        }
    }

    /// <summary>通知页用：见过的应用（key, 显示名）。</summary>
    public IReadOnlyDictionary<string, string> SeenNoticeApps()
    {
        EnsureSeenLoaded();
        return _seenNoticeApps!;
    }

    /// <summary>通知页用：切换某应用是否加入黑/白名单。返回 true = 现在在清单内。</summary>
    public bool ToggleNoticeFilterApp(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        key = key.Trim();
        var listed = false;
        Settings.Update(s =>
        {
            s.NoticeFilterApps ??= new();
            var hit = s.NoticeFilterApps.FirstOrDefault(
                m => string.Equals(m, key, StringComparison.OrdinalIgnoreCase));
            if (hit is null)
            {
                s.NoticeFilterApps.Add(key);
                listed = true;
            }
            else
            {
                s.NoticeFilterApps.Remove(hit);
            }
        });

        return listed;
    }

    /// <summary>
    /// 通知页用：切换某应用是否「额外记录」。
    /// 勾上后即使它被黑白名单挡住不提醒，通知内容也会写进通知记录并显示在列表。返回 true = 现在在清单内。
    /// </summary>
    public bool ToggleNoticeRecordApp(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        key = key.Trim();
        var listed = false;
        Settings.Update(s =>
        {
            s.NoticeRecordApps ??= new();
            var hit = s.NoticeRecordApps.FirstOrDefault(
                m => string.Equals(m, key, StringComparison.OrdinalIgnoreCase));
            if (hit is null)
            {
                s.NoticeRecordApps.Add(key);
                listed = true;
            }
            else
            {
                s.NoticeRecordApps.Remove(hit);
            }
        });

        return listed;
    }

    /// <summary>通知页用：切换某应用是否静音。</summary>
    public bool ToggleNoticeMute(string key)
    {
        var muted = false;
        Settings.Update(s =>
        {
            var hit = s.NoticeMutedApps.FirstOrDefault(
                m => string.Equals(m, key, StringComparison.OrdinalIgnoreCase));
            if (hit is null)
            {
                s.NoticeMutedApps.Add(key);
                muted = true;
            }
            else
            {
                s.NoticeMutedApps.Remove(hit);
            }
        });

        return muted;
    }

    /// <summary>设置页打开通知声音时试听一声（走自带 chime，不依赖系统声音方案）。</summary>
    public void PlayNoticeSound() => NoticeChime.Preview();

    /// <summary>
    /// 提示音音量 0–100。改它就地生效（<see cref="NoticeChime.Volume"/> 是播放时读的静态字段），
    /// 持久化由调用方写进 settings.json；启动时由 <see cref="Start"/> 从设置里灌一次。
    /// </summary>
    public int NoticeVolume
    {
        get => Math.Clamp(Settings.Current.NoticeVolume, 0, 100);
        set
        {
            var volume = Math.Clamp(value, 0, 100);
            if (Settings.Current.NoticeVolume == volume)
            {
                return;
            }

            Settings.Current.NoticeVolume = volume;
            Settings.SaveDebounced();       // 拖滑杆会连打几十个值，400ms 合并一次落盘
            NoticeChime.Volume = volume;
        }
    }

    private void RemovePhoneNotification(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        UiThread.Post(() =>
        {
            var hit = Notifications.Items.FirstOrDefault(i => i.Id == id);
            if (hit is not null)
            {
                Notifications.Items.Remove(hit);
            }
        });
    }

    public static AppHost Initialize()
    {
        // [!] 日志级别必须在这里落定，不能等窗口那边。AppHost 的字段初始化会立刻写
        //   DeviceStore / Trust / Scrcpy / ODMF / Discovery 的启动行，设晚了这些 Info 就先进盘了
        //   （2026-12-14 实测启动阶段漏进 36 条 INFO）。
        LogService.Current.MinimumLevel = LogLevelStore.Load();

        // Core 里的集合会在后台线程被改；必须把改动弹回 WPF 的 UI 线程，
        // 否则 ItemsControl 会抛「集合已修改」。UiThread 是 Core 预留的注入点。
        UiThread.SetDispatcher(action =>
        {
            var app = Application.Current;
            if (app is null)
            {
                action();
                return;
            }

            app.Dispatcher.BeginInvoke(action);
        });

        var host = new AppHost();
        Current = host;

        // 启动时加载本机通知记录（加密分段文件），重启后通知页仍能看到之前记录的。
        // 必须在窗口创建前做：此时列表还没被界面订阅，一次性填充不会触发大量 UI 刷新。
        try
        {
            var loaded = host.Notifications.LoadHistory();
            if (loaded > 0)
            {
                lock (host._seenNoticeGate)
                {
                    foreach (var item in host.Notifications.Snapshot())
                    {
                        host._listedNoticeKeys.Add(NoticeKey(item));
                    }
                }

                host.Log.Info("Notice", $"已加载通知记录 {loaded} 条");
            }
        }
        catch (Exception ex)
        {
            host.Log.Warn("Notice", "加载通知记录失败：" + ex.Message);
        }

        return host;
    }

    /// <summary>窗口显示之后再调：起服务不挡首帧。</summary>
    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        Log.Info("App", $"启动 OHelper WPF v{Log.Version}（.NET {Environment.Version}）");

        // 按设置同步右键「发送到」快捷方式：程序换目录/升级后修正目标，设置关闭时清掉残留。
        try
        {
            SendToMenuService.Sync(Settings.Current.EnableSendToMenu, Environment.ProcessPath, Log);
        }
        catch (Exception ex)
        {
            Log.Exception("Shell", ex, "同步右键发送到菜单失败");
        }

        // 提示音音量：播放时读的是 NoticeChime.Volume 这个静态字段，
        // 进程启动时从 settings.json 灌一次，之后由设置页的滑杆实时改。
        NoticeChime.Volume = NoticeVolume;

        // 手机侧三条监听：10152 信令、46999 DataBus、7236 ODMF。
        // 端口被官方 OPPO 互联 占住时 Core 会每 5s 自己重试绑定，这里只记录一次结果。
        try
        {
            Onet.Start();
            DataBus.Start();
            Odmf.Start();
            Log.Info("Onet", $"手机通道监听已启动 · Onet {Onet.Port} · DataBus {DataBus.Port} · ODMF {Odmf.Port}");
        }
        catch (Exception ex)
        {
            Log.Exception("Onet", ex, "启动手机通道失败");
        }

        try
        {
            Adb.Refresh();
            Log.Info("Adb", Adb.IsAvailable ? $"已找到 adb：{Adb.AdbPath}" : "未找到 adb");
        }
        catch (Exception ex)
        {
            Log.Exception("Adb", ex, "检测 adb 失败");
        }

        try
        {
            ClipboardSync.Start();
        }
        catch (Exception ex)
        {
            Log.Exception("Clipboard", ex, "启动剪贴板同步失败");
        }

        BeginNoticeWindow();

        if (Settings.Current.AutoStartDiscovery)
        {
            try
            {
                Discovery.Start();
                Log.Debug("Discovery", "开始搜索附近设备");
            }
            catch (Exception ex)
            {
                Log.Exception("Discovery", ex, "启动设备发现失败");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        // 退出前**先断开连接**（2026-12-15 用户要求）。
        //
        // 以前退出是直接 Dispose 各服务 + Environment.Exit：46999 / 10152 上的 socket 被进程
        // 一起带走，手机侧看到的可能是半开连接（没有 FIN），于是它那条 853（unite）/
        // 103（WinChannel）会话和 agent 表还挂着，下次启动再注册就被回 statusCode=0x03 ——
        // 这正好是这一天「读不出文件」的现场。先主动断链让手机立刻释放会话表，
        // 下次启动就是干净的。
        try
        {
            DisconnectBeforeExit();
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            await Discovery.StopAsync();
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            lock (_phoneReceiveGate)
            {
                _phoneReceiveCts?.Cancel();
            }
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            // scrcpy 是外部子进程，不主动 Stop 会留在后台；传输任务是后台 Task，
            // 不取消的话退出时还会继续拿 HTTP 句柄。
            Scrcpy.Stop();
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            Transfers.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            CastSession.Dispose();
            Onet.Dispose();
            DataBus.Dispose();
            Odmf.Dispose();
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            ClipboardSync.Dispose();
        }
        catch
        {
            // 退出路径不抛
        }

        try
        {
            _noticeWindowCts?.Cancel();
            _noticeWindowCts?.Dispose();
        }
        catch
        {
            // 退出路径不抛
        }

        // 退出前把攒着的通知判重记录补写掉，否则最后一次改动会丢
        try
        {
            _seenSaveTimer?.Stop();
            FlushSeen();
        }
        catch
        {
            // 退出路径不抛
        }

        // 通知记录是合并写，退出前把队列里最后 1 秒内的记录补写掉
        try
        {
            NotificationRecordStore.Flush();
        }
        catch
        {
            // 退出路径不抛
        }

        Log.Flush();
        Log.Shutdown();
    }
}
