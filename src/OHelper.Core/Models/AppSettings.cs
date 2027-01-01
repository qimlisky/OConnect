namespace OHelper.Core.Models;

/// <summary>
/// 应用设置。持久化为 %LOCALAPPDATA%\OHelper\config\settings.json。
/// 字段对照原版 electron-store 的键（CloseWindowSwitch / PathSetting 等），但全部本地存储。
/// </summary>
public sealed class AppSettings
{
    /// <summary>本机在局域网里显示的名字（原版 default_device_name）。</summary>
    public string DeviceName { get; set; } = Environment.MachineName;

    /// <summary>本机实例标识（首次运行生成，广播/握手时用于对端去重）。</summary>
    public string InstanceId { get; set; } = string.Empty;

    /// <summary>关闭主窗口时的行为：true = 最小化到托盘，false = 退出。</summary>
    public bool MinimizeToTrayOnClose { get; set; } = true;

    /// <summary>启动时自动开始设备发现。</summary>
    public bool AutoStartDiscovery { get; set; } = true;

    /// <summary>
    /// 连接方式：<c>Senseless</c>（默认，无感连接）= 自动发现并连接，首次在电脑端确认设备并信任；
    /// <c>Manual</c>（有感连接）= 不自动拨号，只在设备页手动选择设备或输入 IP 连接。
    /// </summary>
    public string ConnectionMode { get; set; } = ConnectionModes.Senseless;

    /// <summary>开机自启（写 HKCU Run 项）。</summary>
    public bool RunAtStartup { get; set; }

    /// <summary>启动后最小化到托盘（不显示主窗口）。</summary>
    public bool StartMinimized { get; set; }

    /// <summary>局域网服务端口。0 表示由系统分配。</summary>
    public int LanPort { get; set; } = 47600;

    /// <summary>允许局域网内其它设备访问共享目录。默认关闭：监听后没有账号口令校验，只能由用户在设置里显式开启。</summary>
    public bool AllowLanAccess { get; set; } = false;

    /// <summary>共享目录（对端/手机可浏览、上传到这里）。</summary>
    public string SharedFolder { get; set; } = Infrastructure.AppPaths.SharedDirectory;

    /// <summary>接收文件的默认保存目录。</summary>
    public string DownloadFolder { get; set; } = Infrastructure.AppPaths.DownloadDirectory;

    /// <summary>是否在资源管理器右键「发送到」菜单添加「OHelper 发送到手机」（默认关闭，需用户手动开启）。</summary>
    public bool EnableSendToMenu { get; set; }

    /// <summary>历史配置字段：传输已固定串行，只保留字段兼容旧 settings.json。</summary>
    public int MaxConcurrentTransfers { get; set; } = 1;

    /// <summary>文件页「大小」列宽（像素）。名称列自适应吃剩余宽度，长名省略号截断。</summary>
    public double FilesSizeColumnWidth { get; set; } = 100;

    /// <summary>文件页「类型」列宽（像素）。</summary>
    public double FilesTypeColumnWidth { get; set; } = 90;

    /// <summary>文件页「修改时间」列宽（像素）。</summary>
    public double FilesTimeColumnWidth { get; set; } = 120;

    /// <summary>文件页是否显示「类型」列（表头右键可勾掉）。</summary>
    public bool FilesShowTypeColumn { get; set; } = true;

    /// <summary>
    /// 剪贴板同步（双向）。**默认关**：剪贴板可能包含密码、验证码等敏感文本，
    /// 未手动开启前不自动上传到手机，也不接受手机覆盖本机剪贴板。
    /// </summary>
    public bool EnableClipboardSync { get; set; }

    /// <summary>
    /// 用户是否**手动**拨过剪贴板开关。老配置文件里没有这个字段（反序列化为 false），
    /// <see cref="Normalize"/> 据此把「历史遗留的默认值」纠正成默认关闭；用户一旦手动开过就不再覆盖。
    /// </summary>
    public bool ClipboardSyncUserSet { get; set; }

    /// <summary>接收并展示手机通知（需要手机端配合）。</summary>
    public bool EnableNotificationSync { get; set; } = true;

    /// <summary>
    /// 通知提示形式：false = **Windows 系统气泡**（默认，停留时长跟随系统「通知显示时间」的
    /// 5 / 15 / 30 秒三档，应用无法干预）；true = **自绘浮层**（Beta，秒数由 <see cref="NoticeToastSeconds"/> 决定）。
    ///
    /// <para>为什么默认用系统的：系统气泡由 Shell 统一管理，用户改一次系统设置对所有程序生效，
    /// 也不会挡住别的窗口；自绘浮层是我们自己在右下角画的置顶小窗，纯粹是系统时长不好用时的备选。</para>
    /// </summary>
    public bool NoticeToastOverlay { get; set; }

    /// <summary>
    /// 通知停留时长（秒），默认 5。
    ///
    /// <para>[!!] 两种模式的能力不一样，别把这条当成「系统气泡也能设任意秒数」：
    /// 系统气泡由 Shell 按 Windows 的「通知显示时间」收起，那个值**只有 5 / 15 / 30 三档**
    /// （<c>HKCU\Control Panel\Accessibility\MessageDuration</c>，单位秒）——
    /// 应用可以提前清空气泡，但**不能延长**，所以实际停留是 min(本值, 系统值)；
    /// 想比系统更久，只能走自绘浮层（它完全按本值）。</para>
    /// </summary>
    public int NoticeToastSeconds { get; set; } = 5;

    /// <summary>
    /// 自绘通知内容高度自适应（Beta，默认关闭，需用户在设置里手动开启）。
    /// 关闭时沿用固定行数上限（标题 2 行 / 正文 5 行）；开启后标题仍最多 2 行，
    /// 正文取消 5 行上限，按内容自动调整卡片高度，但最高不超过 <see cref="NoticeToastMaxHeight"/>。
    /// </summary>
    public bool NoticeToastAutoHeightBeta { get; set; }

    /// <summary>
    /// 自绘通知内容高度自适应开启时的窗口最高高度（DIP，默认 240，范围 140–600）。
    /// 常规卡片最高约 200 DIP，默认 240 只比常规高一点，避免长通知占满右半屏。
    /// </summary>
    public int NoticeToastMaxHeight { get; set; } = 240;

    /// <summary>通知是否在屏幕上弹出（关掉仍会进通知中心列表）。</summary>
    public bool ShowNotificationToast { get; set; } = true;

    /// <summary>
    /// 全屏（玩游戏 / 放 PPT / 全屏视频）时的通知行为：
    /// 0 = 不弹、不响，只进列表；1 = **以透明方式弹出**（默认，透明度见 <see cref="NoticeFullScreenBackdrop"/>）；
    /// 2 = 和平时一样。
    ///
    /// <para>判据见 <c>Interop/FullScreenDetector</c>：先问系统的 <c>SHQueryUserNotificationState</c>
    /// （Windows 自己判断要不要打扰用户的接口，全屏独占游戏、演示模式都覆盖），
    /// 再兜底看「前台窗口是否铺满显示器」（无边框全屏的游戏系统状态可能仍报可通知）。</para>
    /// </summary>
    public int NoticeFullScreenMode { get; set; } = 1;

    /// <summary>
    /// 全屏时「以透明方式弹出」用的不透明度（0.3–1.0，默认 0.6 = 大部分透明）。
    /// 只有 <see cref="NoticeFullScreenMode"/> = 1 时才用得上。
    /// </summary>
    public double NoticeFullScreenBackdrop { get; set; } = 0.6;

    /// <summary>
    /// 自绘通知浮层的背景不透明度：1 = 原来的实心卡片；0.6 左右 = 大部分透明（像安卓那种）。
    /// 只影响自绘浮层；系统气泡的不透明度归 Windows 管。
    /// </summary>
    public double NoticeToastBackdrop { get; set; } = 1.0;

    /// <summary>
    /// 通知弹出来的时候要不要响提示音（默认 true）。
    ///
    /// <para>系统通知（Windows Toast / 托盘气泡）使用 Windows 原生提示音，跟随系统声音方案和勿扰；
    /// 自绘浮层使用 <c>NoticeChime</c> 打包进程序集的 <c>Assets/notice.wav</c>，不依赖系统声音方案。
    /// 两边各自由实际通道播一次，避免双响；关闭本开关时系统通知显式静音、自绘浮层不播。</para>
    /// </summary>
    public bool NoticeSound { get; set; } = true;

    /// <summary>
    /// 自绘浮层提示音的音量（0–100，默认 80；0 = 静音但保留「提示音」开关本身）。
    ///
    /// <para>只控制打包的 <c>Assets/notice.wav</c>，不调系统通知音量；但拉到 0 时也会把系统通知音频设为静音。
    /// 为什么要单独给一个：chime 是两声轻叮，夜里或戴耳机时 100% 偏响，
    /// 但用户又不想把「提示音」整个关掉。</para>
    /// </summary>
    public int NoticeVolume { get; set; } = 80;

    /// <summary>
    /// 程序启动 / 设备连接后**前 10 秒**收到的那批通知怎么处理（默认 0 汇总一条）。
    ///
    /// <para>为什么要单独设：手机是快照式推送 —— 连上那一刻它会把整个通知栏**整份**推来
    /// （日志里 19:20~19:23 就推了 140 条，内容全是那 7 条旧的）。这些都是「手机上本来就有」
    /// 的存量通知，逐条弹会一口气刷七八个窗口、响七八声。</para>
    ///
    /// <para>0 = 汇总一条（只进列表，10 秒结束时合成一条「已同步 N 条手机通知」）；
    /// 1 = 逐条弹（老行为，收到就弹）；2 = 只进列表（窗口内一声不响）。
    /// 窗口之后到达的通知一律按正常消息逐条弹。</para>
    /// </summary>
    public int StartupNoticeMode { get; set; } = 2;

    /// <summary>
    /// 「连接前的存量通知默认不提醒」迁移标记（2026-12-10）。
    ///
    /// <para>旧默认是 <b>0 = 汇总一条</b>：连上手机后手机会把通知栏整份重推一遍（实测 24 条），
    /// 程序会弹一条「已同步 24 条手机通知」——用户说的「连接之前的也通知了」就是它。
    /// 用户要求默认不提醒，新默认改成 <b>2 = 只进列表</b>（列表里照常有，就是不弹不响）。</para>
    ///
    /// <para>旧配置里如果这一项还是 0（没动过），迁移时自动改成 2；用户手动选过 1/2 的不碰。</para>
    /// </summary>
    public bool NoticeBacklogDefaultV2 { get; set; }

    /// <summary>
    /// 被用户关掉的应用（存 <b>包名优先、退化成应用名</b> 的 key，见
    /// <c>AppServices.NoticeAppKey</c>）。空集合 = 所有应用都接收。
    ///
    /// <para>语义故意做成「黑名单」而不是白名单：新装的应用默认能收到通知，
    /// 用户只把不想看的那个关掉，不会因为漏配一个 App 就整晚收不到消息。</para>
    /// </summary>
    public List<string> NoticeMutedApps { get; set; } = new();

    /// <summary>
    /// 通知应用过滤模式：<see cref="NoticeFilterModes.Blacklist"/>（默认，清单内应用不通知）
    /// 或 <see cref="NoticeFilterModes.Whitelist"/>（只通知清单内应用）。
    /// 「不通知」= 不进通知列表、不弹提示、不响提示音；与 <see cref="NoticeMutedApps"/> 的
    /// 「静音但仍进列表」是两套规则。
    /// </summary>
    public string NoticeFilterMode { get; set; } = NoticeFilterModes.Blacklist;

    /// <summary>
    /// 通知过滤应用清单（key 同样是包名优先、退化成应用名）。
    /// 黑名单模式下清单内应用不通知；白名单模式下只有清单内应用通知。
    /// </summary>
    public List<string> NoticeFilterApps { get; set; } = new();

    /// <summary>主题：System / Light / Dark。</summary>
    public string Theme { get; set; } = "System";

    /// <summary>最近一次连接的设备 Id（原版 currentConnectedId 的持久化版本）。</summary>
    public string? LastConnectedDeviceId { get; set; }

    /// <summary>
    /// 陌生设备（没在本机信任名单里）请求投屏时，先在 PC 侧弹一次确认。
    /// **默认 true**：协议层不校验设备身份，闸门只能我们自己做。
    ///
    /// <para>2026-11-05 定案：确认框是「一次性的」—— 用户点允许并勾上「记住」之后，
    /// 这台设备的连接**和**投屏都不再询问（信任名单 <c>config/trusted_devices.json</c>）。</para>
    /// </summary>
    public bool RequireCastApproval { get; set; } = true;

    /// <summary>
    /// 确认框等多久没响应就按「拒绝」处理（秒）。
    ///
    /// <para>超时必须收尾，否则手机会一直停在「投屏中」（它靠这条收尾才恢复锁屏）。</para>
    ///
    /// <para>【2026-11-03 22:1x 30 → 45】21:59 那轮实测：确认框 21:59:39 弹出，用户 25 秒内没点，
    /// 22:00:04 超时拒绝 → 手机转入每 10s 一条 913B 的「等 key」循环 → 之后再点投屏毫无反应。
    /// 投屏是「用户在手机上点的、眼睛看的是手机」，PC 上的框很容易错过几秒 —— 30 秒不够宽裕。</para>
    /// </summary>
    public int CastApprovalTimeoutSeconds { get; set; } = 45;

    /// <summary>日志级别：Debug / Info / Warn / Error。</summary>
    public string LogLevel { get; set; } = "Info";

    /// <summary>
    /// 日志只保存这些**类型**（模块标签：ONet / Cast / ODMF / Discovery …）。
    ///
    /// <para>空集合（默认）= 只保存警告和错误，Info / 调试行不落盘、也不进内存；
    /// 非空 = 白名单，集合内类型的 Info 也保存（设置页里勾哪个模块就放开哪个）。</para>
    ///
    /// <para>「全选」会写成完整清单而不是 null —— 这样以后新增的模块默认仍是「不存 Info」。
    /// 警告、错误，以及 Health / Crash 不受白名单限制，永远保存。</para>
    /// </summary>
    public List<string>? LogSaveCategories { get; set; } = new();

    /// <summary>
    /// GitHub 更新镜像 / 加速站前缀（留空 = 直连 GitHub）。
    /// 检查 update.json 和下载更新包时，会把 GitHub 原始地址拼在镜像前缀后。
    /// </summary>
    public string UpdateMirrorUrl { get; set; } = string.Empty;

    /// <summary>关闭前的主窗口尺寸，便于恢复。</summary>
    public int WindowWidth { get; set; } = 1180;

    public int WindowHeight { get; set; } = 780;

    /// <summary>
    /// 投屏窗口初始尺寸策略：<c>FitScreen</c>（默认，适应屏幕）/ <c>ActualSize</c>（原始 1:1）
    /// / <c>HalfScreen</c>（工作区一半）/ <c>Remember</c>（记住上次）。
    /// 单位都是**物理像素**（1 视频像素 = 1 物理像素），算法见 `docs/投屏-进程模型施工规划` §8.3。
    /// </summary>
    public string CastWindowSizeMode { get; set; } = "FitScreen";

    /// <summary><c>Remember</c> 档位用的客户区尺寸（物理像素）。</summary>
    public int CastWindowWidth { get; set; } = 454;

    public int CastWindowHeight { get; set; } = 1008;

    /// <summary>
    /// 应用投屏的画布宽（像素）。<c>0</c> = 跟随手机屏幕（老行为）。
    ///
    /// <para>起投时这两个值会进 <c>resolutionRes</c> 的 <c>width/height</c> —— 手机按这个尺寸
    /// 把那个 App 渲染成帧。手机认不认这个字段是 2026-11-27 才开始验证的，所以给用户留了
    /// 「跟随手机」这一档兜底：不认就退回去，画质行为和以前完全一样。</para>
    /// </summary>
    public int AppCastCanvasWidth { get; set; } = 1920;

    /// <summary>应用投屏的画布高（像素）。</summary>
    public int AppCastCanvasHeight { get; set; } = 1080;

    // ── scrcpy（2026-11-19 新增：本版本用 scrcpy 命令行替代原投屏）─────────────

    /// <summary>scrcpy 所在目录（或 scrcpy.exe 的完整路径）。空 = 自动查找。</summary>
    public string ScrcpyPath { get; set; } = string.Empty;

    /// <summary>
    /// 投屏视频长边上限（<c>--max-size</c>，只管镜像模式）。0 = 原始分辨率。
    ///
    /// <para>[!] 2026-12-11 默认从 1024 改成 0：原来手机 1272×2800 一律被压成 465×1024，
    /// 投到电脑上糊成一片。带宽不够的人自己往小里调。</para>
    /// </summary>
    public int ScrcpyMaxSize { get; set; }

    /// <summary>视频码率（Mbps，<c>--video-bit-rate</c>）。</summary>
    public int ScrcpyBitRateMbps { get; set; } = 16;

    /// <summary>保持手机唤醒（<c>--stay-awake</c>）。</summary>
    public bool ScrcpyStayAwake { get; set; } = true;

    /// <summary>启动后关掉手机屏幕（<c>--turn-screen-off</c>）。</summary>
    public bool ScrcpyTurnScreenOff { get; set; }

    /// <summary>窗口置顶（<c>--always-on-top</c>）。</summary>
    public bool ScrcpyAlwaysOnTop { get; set; }

    /// <summary>全屏（<c>--fullscreen</c>）。</summary>
    public bool ScrcpyFullscreen { get; set; }

    /// <summary>不转发手机音频（<c>--no-audio</c>）。</summary>
    public bool ScrcpyNoAudio { get; set; }

    /// <summary>只看不控（<c>--no-control</c>）。</summary>
    public bool ScrcpyReadOnly { get; set; }

    /// <summary>录屏文件路径（<c>--record</c>）。空 = 不录。</summary>
    public string ScrcpyRecordPath { get; set; } = string.Empty;

    // ── scrcpy 虚拟屏 / 音频（2026-11-26 新增）───────────────────────────────

    /// <summary>新建虚拟屏（<c>--new-display</c>，需 Android 12+）。</summary>
    public bool ScrcpyVirtualDisplay { get; set; }

    /// <summary>虚拟屏宽（px）。0 = 与高同时为 0 时用主屏尺寸。</summary>
    public int ScrcpyVirtualWidth { get; set; } = 1920;

    /// <summary>虚拟屏高（px）。</summary>
    public int ScrcpyVirtualHeight { get; set; } = 1080;

    /// <summary>虚拟屏 DPI。0 = 跟随主屏。</summary>
    public int ScrcpyVirtualDpi { get; set; }

    /// <summary>虚拟屏不画系统装饰（<c>--no-vd-system-decorations</c>）。</summary>
    public bool ScrcpyNoVdDecorations { get; set; } = true;

    /// <summary>启动后拉起的包名（<c>--start-app</c>）。空 = 不拉。</summary>
    public string ScrcpyStartApp { get; set; } = string.Empty;

    /// <summary>
    /// 启动应用前先强制停掉它（<c>--start-app=+包名</c>，2026-12-11 新增）。
    ///
    /// <para>[!] 默认关。scrcpy 5.0.1 里 <c>+</c> 表示「force-stop before starting」，
    /// 打开它等于每次投屏都把正在跑的应用杀掉重启 —— 重游戏（崩铁）被这样处理后会 SIGBUS 崩掉。</para>
    /// </summary>
    public bool ScrcpyStartAppForceRestart { get; set; }

    /// <summary>音频编码器（<c>--audio-codec</c>）：空 = 默认；aac / opus / flac / raw。</summary>
    public string ScrcpyAudioCodec { get; set; } = string.Empty;

    /// <summary>音频必需（<c>--require-audio</c>）。</summary>
    public bool ScrcpyRequireAudio { get; set; }

    /// <summary>把明显越界的值拉回合法范围，避免配置文件被手工改坏后崩溃。</summary>
    public void Normalize()
    {
        if (!string.Equals(ConnectionMode, ConnectionModes.Manual, StringComparison.OrdinalIgnoreCase))
        {
            ConnectionMode = ConnectionModes.Senseless;
        }

        // 日志保存类型（2026-11-28）：null（老配置 / 手改 JSON）一律按「默认」处理 ——
        // 只保存警告和错误，Info 不落盘；要某个模块的 Info 由用户在设置页勾。
        LogSaveCategories ??= new();
        UpdateMirrorUrl = (UpdateMirrorUrl ?? string.Empty).Trim();

        // 通知黑名单 / 白名单：老配置没有这些键 → 默认黑名单空表 = 全部通知；顺手去空、去重。
        NoticeFilterMode = string.Equals(NoticeFilterMode, NoticeFilterModes.Whitelist, StringComparison.OrdinalIgnoreCase)
            ? NoticeFilterModes.Whitelist
            : NoticeFilterModes.Blacklist;
        NoticeFilterApps ??= new();
        if (NoticeFilterApps.Count > 0)
        {
            NoticeFilterApps = NoticeFilterApps
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        NoticeMutedApps ??= new();
        if (NoticeMutedApps.Count > 0)
        {
            NoticeMutedApps = NoticeMutedApps
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        MaxConcurrentTransfers = 1;

        // 通知浮层背景不透明度：手改 JSON 写成 0 / 负数 / 超 1 都拉回合法区间，
        // 否则卡片会彻底看不见（#450）。
        NoticeToastBackdrop = Math.Clamp(NoticeToastBackdrop, 0.35, 1.0);
        NoticeFullScreenBackdrop = Math.Clamp(NoticeFullScreenBackdrop, 0.3, 1.0);
        NoticeFullScreenMode = NoticeFullScreenMode is < 0 or > 2 ? 1 : NoticeFullScreenMode;

        // 存量通知策略只有 0/1/2 三档（2026-12-10 默认改成 2 = 只进列表）。
        if (StartupNoticeMode is < 0 or > 2)
        {
            StartupNoticeMode = 2;
        }

        if (LanPort is < 0 or > 65535)
        {
            LanPort = 47600;
        }

        if (WindowWidth < 900)
        {
            WindowWidth = 1180;
        }

        if (WindowHeight < 600)
        {
            WindowHeight = 780;
        }

        if (string.IsNullOrWhiteSpace(DeviceName))
        {
            DeviceName = Environment.MachineName;
        }

        if (CastWindowWidth < 64 || CastWindowHeight < 64)
        {
            CastWindowWidth = 454;
            CastWindowHeight = 1008;
        }

        // 应用投屏画布：0 = 跟随手机；否则必须成对、偶数（编码器只吃偶数边长），范围夹住。
        // 只填了一个 0 也按「跟随手机」处理，避免发出「1920×0」这种手机必然拒绝的组合。
        if (AppCastCanvasWidth <= 0)
        {
            AppCastCanvasWidth = 0;
            AppCastCanvasHeight = 0;
        }
        else if (AppCastCanvasWidth is < 320 or > 7680 || AppCastCanvasHeight is < 240 or > 4320)
        {
            AppCastCanvasWidth = 1920;
            AppCastCanvasHeight = 1080;
        }
        else
        {
            AppCastCanvasWidth -= AppCastCanvasWidth % 2;
            AppCastCanvasHeight -= AppCastCanvasHeight % 2;
        }

        // scrcpy 参数夹紧：0 是「不限制」的合法值，别让负数或离谱的码率传进命令行
        ScrcpyMaxSize = Math.Clamp(ScrcpyMaxSize, 0, 4096);
        ScrcpyBitRateMbps = Math.Clamp(ScrcpyBitRateMbps, 0, 200);

        // 虚拟屏（2026-11-26）：尺寸两头都夹住；Android 只接受偶数边长，顺手取偶
        ScrcpyVirtualWidth = Math.Clamp(ScrcpyVirtualWidth, 0, 8192);
        ScrcpyVirtualHeight = Math.Clamp(ScrcpyVirtualHeight, 0, 8192);

        if (ScrcpyVirtualWidth > 0)
        {
            ScrcpyVirtualWidth -= ScrcpyVirtualWidth % 2;
        }

        if (ScrcpyVirtualHeight > 0)
        {
            ScrcpyVirtualHeight -= ScrcpyVirtualHeight % 2;
        }

        ScrcpyVirtualDpi = Math.Clamp(ScrcpyVirtualDpi, 0, 1000);

        // 音频编码只认这几个（传别的进去 scrcpy 会拒绝启动）
        var codec = (ScrcpyAudioCodec ?? string.Empty).Trim().ToLowerInvariant();
        ScrcpyAudioCodec = codec is "aac" or "opus" or "flac" or "raw" ? codec : string.Empty;

        // 确认框超时：给 0 或负数会让「等用户确认」变成「立刻拒绝」，必须夹住
        CastApprovalTimeoutSeconds = Math.Clamp(CastApprovalTimeoutSeconds, 5, 300);

        // 通知气泡停留时长：1 秒看不清、太长又会挡屏幕，夹在 2..60
        NoticeToastSeconds = Math.Clamp(NoticeToastSeconds, 2, 60);

        // 自绘通知 Beta 自适应高度：最低保证标题（最多 2 行）+ 至少 1 行正文能放下，最高 600 避免占屏
        NoticeToastMaxHeight = Math.Clamp(NoticeToastMaxHeight, 140, 600);

        // 提示音音量：0 表示静音（仍然保留「提示音」开关），超过 100 会削波，两头都得夹
        NoticeVolume = Math.Clamp(NoticeVolume, 0, 100);

        // 剪贴板：可能包含密码/验证码等敏感文本，默认关闭；旧版本未手动设置过的配置也迁移为关闭，
        // 用户手动开启后不再覆盖。
        if (!ClipboardSyncUserSet)
        {
            EnableClipboardSync = false;
        }

        // 策略值只认四档，写错就退回默认，不要带着一个谁都不认识的串跑下去
        CastWindowSizeMode = CastWindowSizeMode switch
        {
            "FitScreen" or "ActualSize" or "HalfScreen" or "Remember" => CastWindowSizeMode,
            _ => "FitScreen",
        };

        if (string.IsNullOrWhiteSpace(InstanceId))
        {
            InstanceId = Guid.NewGuid().ToString("N");
        }

        if (string.IsNullOrWhiteSpace(SharedFolder))
        {
            SharedFolder = Infrastructure.AppPaths.SharedDirectory;
        }

        if (string.IsNullOrWhiteSpace(DownloadFolder))
        {
            DownloadFolder = Infrastructure.AppPaths.DownloadDirectory;
        }
        else if (IsLegacyDownloadFolder(DownloadFolder))
        {
            // 旧版本默认值写死 %USERPROFILE%\Downloads\OHelper。用户把“下载”改到 D 盘后，
            // 这个值仍然存在 settings.json 里；只有它等于旧默认值时才迁移，用户自定义的不动。
            DownloadFolder = Infrastructure.AppPaths.DownloadDirectory;
        }

        switch (Theme)
        {
            case "Light":
            case "Dark":
            case "System":
                break;
            default:
                Theme = "System";
                break;
        }
    }

    private static bool IsLegacyDownloadFolder(string path)
    {
        static string Clean(string value) =>
            value.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        try
        {
            return string.Equals(
                Clean(Path.GetFullPath(Environment.ExpandEnvironmentVariables(path))),
                Clean(Path.GetFullPath(Infrastructure.AppPaths.LegacyDownloadDirectory)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>通知应用过滤模式，存进 settings.json 的 <see cref="AppSettings.NoticeFilterMode"/>。</summary>
public static class NoticeFilterModes
{
    /// <summary>黑名单（默认）：清单里的应用不通知，其余正常通知。</summary>
    public const string Blacklist = "Blacklist";

    /// <summary>白名单：只通知清单里的应用，其余全部不通知。</summary>
    public const string Whitelist = "Whitelist";
}

/// <summary>连接方式常量，存进 settings.json 的 <see cref="AppSettings.ConnectionMode"/>。</summary>
public static class ConnectionModes
{
    /// <summary>无感连接（默认）：自动发现并自动连接，首次在电脑端确认设备并信任。</summary>
    public const string Senseless = "Senseless";

    /// <summary>有感连接：不自动拨号，仅在设备页手动选择设备或输入 IP 连接。</summary>
    public const string Manual = "Manual";
}
