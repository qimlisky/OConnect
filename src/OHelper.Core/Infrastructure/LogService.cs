using System.Collections.ObjectModel;
using System.Text;
using System.Threading.Channels;

namespace OHelper.Core.Infrastructure;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
}

public sealed record LogEntry(DateTimeOffset Timestamp, LogLevel Level, string Category, string Message)
{
    public string TimeText => Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    public string Line =>
        $"{Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} [{Level.ToString().ToUpperInvariant(),-5}] [{Category}] {Message}";
}

/// <summary>
/// 文件 + 内存环形缓冲的日志服务。日志是排查“连不上手机”的第一手段，
/// 字段风格沿用原版（时间/级别/模块/消息）。
///
/// **写盘方式（2026-10-30 改造）**：调用方只往无锁队列里丢一行字符串，
/// 后台单线程攒批、每 500 ms flush 一次，文件句柄常开。
/// 改造前每条日志一次 <c>File.AppendAllText</c>（open -> write -> close 三次系统调用），
/// 空转就有约 5 万次文件开关/天、约 20 MB/天且永不清理；改造后是每进程 1 次 open，
/// 空转写盘降到 < 1 MB/天，并且单文件 20 MB 封顶、只留 7 天。
/// </summary>
public sealed class LogService
{
    private const int MaxMemoryEntries = 500;

    /// <summary>单条消息上限。协议抓包会打 hex，不截断的话一行能到 1800 字节。</summary>
    private const int MaxMessageChars = 2000;

    private const long MaxFileBytes = 20L * 1024 * 1024;
    private const int KeepDays = 7;
    private const int FlushIntervalMs = 500;
    private const int FlushThresholdChars = 16 * 1024;

    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private readonly LinkedList<LogEntry> _recent = new();
    private readonly ObservableCollection<LogEntry> _view = new();
    private readonly List<Action<LogEntry>> _sinks = new();

    /// <summary>待落盘的行。满了丢最旧的 —— 日志丢掉可以接受，把业务线程卡住不行。</summary>
    private readonly Channel<string> _pending = Channel.CreateBounded<string>(new BoundedChannelOptions(8192)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });

    private string? _logDirectory;
    private string? _logFile;
    private StreamWriter? _writer;
    private long _written;

    private bool _consoleEcho;
    private bool _shutdown;
    private bool _closed;

    public LogService()
    {
        // 按天分文件，避免单文件无限增长
        Version = typeof(LogService).Assembly.GetName().Version?.ToString() ?? "1.0.0.0";
        _ = Task.Run(FlushLoopAsync);
    }

    public static LogService Current { get; } = new();

    public string Version { get; }

    /// <summary>UI 可直接绑定（仅在 UI 线程可见时使用）。</summary>
    public ObservableCollection<LogEntry> Recent => _view;

    public LogLevel MinimumLevel { get; set; } = LogLevel.Info;

    /// <summary>按类型筛选「保存哪些日志」（设置页可勾选，改完即时生效）。</summary>
    public LogSaveFilter Filter { get; } = new();

    /// <summary>
    /// 热路径先问一句：这个类型现在要不要保存？不要就别构造字符串（hex 尤其）。
    /// 见 <see cref="LogSaveFilter.IsEnabled"/>。
    /// </summary>
    public bool IsEnabled(string category, LogLevel level = LogLevel.Info) => Filter.IsEnabled(category, level);

    public string? LogFilePath => _logFile;

    /// <summary>把日志同时打到控制台（调试时用）。</summary>
    public bool ConsoleEcho
    {
        get => _consoleEcho;
        set => _consoleEcho = value;
    }

    /// <summary>
    /// 挂接日志文件。目录不可写（企业策略、沙箱、只读磁盘……）时依次退到 %TEMP%，
    /// 都失败就只留内存日志——日志写不成绝不能把启动搞挂。
    /// </summary>
    public void AttachFile(string? directory = null)
    {
        foreach (var dir in LogDirectoryCandidates(directory))
        {
            try
            {
                Directory.CreateDirectory(dir);
                _logDirectory = dir;
                _logFile = Path.Combine(dir, $"ohelper-{DateTime.Now:yyyyMMdd}.log");
                CleanupOldFiles(dir);
                CleanupDataFiles(dir);
                return;
            }
            catch (Exception)
            {
                // 换下一个候选目录
            }
        }
    }

    private static IEnumerable<string> LogDirectoryCandidates(string? directory)
    {
        yield return string.IsNullOrWhiteSpace(directory) ? AppPaths.LogDirectory : directory;

        var temp = Path.GetTempPath();
        if (!string.IsNullOrWhiteSpace(temp))
        {
            yield return Path.Combine(temp, "OHelper", "logs");
        }
    }

    /// <summary>启动时删掉超过保留期的日志（以前完全没有清理机制）。</summary>
    private static void CleanupOldFiles(string directory)
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-KeepDays);
            foreach (var file in Directory.EnumerateFiles(directory, "ohelper-*.log*"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // 单个文件删不掉不影响其它
                }
            }
        }
        catch
        {
            // 目录枚举失败忽略
        }
    }

    /// <summary>
    /// 日志目录里允许占用的上限（含 <c>audump-*.h264</c>、<c>af-frames-*.log</c>、
    /// <c>notice-raw-*.log</c> 这些调试转储）。超了就按「最久没写」的顺序删到线以下。
    /// </summary>
    private const long MaxDirectoryBytes = 200L * 1024 * 1024;

    /// <summary>
    /// 启动时给整个 data\logs 目录做一次容量治理（存储瘦身 2026-11-21）。
    ///
    /// <para>为什么不能只清 <c>ohelper-*.log</c>：真机实测这个目录 701.8 MB / 73 个文件，
    /// 其中最大的是 <c>audump-163601.h264</c>（113.5 MB，码流转储）、
    /// <c>af-frames-20261121.log</c>（69.5 MB，逐帧日志）、<c>notice-raw-*.log</c>（33.1 MB）——
    /// 全是排查时才打开的调试转储，从来没被清过。它们和程序一起躺在输出目录里，
    /// 一次完整构建 + 几天使用就是几个 GB。</para>
    ///
    /// <para>规则：① 超过 <see cref="KeepDays"/> 天的一律删；② 仍然超过
    /// <see cref="MaxDirectoryBytes"/> 的，从最旧的开始删，直到回到线下。
    /// 只碰我们自己产的文件名（ohelper-/audump-/af-frames-/notice-raw-/*.h264/*.idx），
    /// 用户的其它文件（配置、图标、shared）一个都不动。</para>
    /// </summary>
    private void CleanupDataFiles(string directory)
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-KeepDays);
            var keepers = new List<FileInfo>();
            var deletedBytes = 0L;
            var deletedCount = 0;

            foreach (var file in Directory.EnumerateFiles(directory, "*"))
            {
                try
                {
                    var info = new FileInfo(file);
                    var name = info.Name.ToLowerInvariant();

                    if (!IsOurDataFile(name))
                    {
                        continue;
                    }

                    // 当前正在写的那个日志文件绝不能删
                    if (_logFile is not null
                        && string.Equals(info.FullName, _logFile, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (info.LastWriteTime < cutoff)
                    {
                        var size = info.Length;
                        info.Delete();
                        deletedBytes += size;
                        deletedCount++;
                        continue;
                    }

                    keepers.Add(info);
                }
                catch
                {
                    // 单个文件删不掉/读不到不影响其它
                }
            }

            // 还超预算：按最后写入时间从旧到新删
            var total = 0L;
            foreach (var info in keepers)
            {
                total += info.Length;
            }

            if (total > MaxDirectoryBytes)
            {
                keepers.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                foreach (var info in keepers)
                {
                    if (total <= MaxDirectoryBytes)
                    {
                        break;
                    }

                    try
                    {
                        var size = info.Length;
                        info.Delete();
                        total -= size;
                        deletedBytes += size;
                        deletedCount++;
                    }
                    catch
                    {
                        // 删不掉就留着，下次启动再试
                    }
                }
            }

            if (deletedCount > 0)
            {
                Write(LogLevel.Info, "Log",
                    $"[LOG] 清理调试转储 {deletedCount} 个，回收 {deletedBytes / 1024 / 1024} MB"
                    + $"（目录上限 {MaxDirectoryBytes / 1024 / 1024} MB，保留 {KeepDays} 天）");
            }
        }
        catch
        {
            // 目录治理失败绝不能影响启动
        }
    }

    /// <summary>是不是我们自己在 data\logs 里产的文件（白名单，避免误删用户的东西）。</summary>
    private static bool IsOurDataFile(string lowerName)
    {
        return lowerName.StartsWith("ohelper-", StringComparison.Ordinal)
               || lowerName.StartsWith("audump-", StringComparison.Ordinal)
               || lowerName.StartsWith("af-frames-", StringComparison.Ordinal)
               || lowerName.StartsWith("notice-raw-", StringComparison.Ordinal)
               || lowerName.EndsWith(".h264", StringComparison.Ordinal)
               || lowerName.EndsWith(".idx", StringComparison.Ordinal);
    }

    public IDisposable Subscribe(Action<LogEntry> sink)
    {
        lock (_gate)
        {
            _sinks.Add(sink);
        }

        return new Unsubscriber(this, sink);
    }

    public void Debug(string category, string message) => Write(LogLevel.Debug, category, message);

    public void Info(string category, string message) => Write(LogLevel.Info, category, message);

    public void Warn(string category, string message) => Write(LogLevel.Warn, category, message);

    public void Error(string category, string message) => Write(LogLevel.Error, category, message);

    public void Exception(string category, Exception ex, string? context = null)
    {
        var prefix = string.IsNullOrWhiteSpace(context) ? string.Empty : context + ": ";
        Write(LogLevel.Error, category, $"{prefix}{ex.GetType().Name}: {ex.Message}");

        // 所有异常自动进「程序账本」（health-*.log）：卡死/崩溃多半伴随异常，
        // 而普通日志是 500ms 批量的，死在缓冲里的那几条就再也看不到了。
        // mirror: false —— 上面 Write 已经进过 UI/主日志，不再重复一条 Health。
        HealthLog.Exception(ex, context ?? category, mirror: false);
    }

    public void Write(LogLevel level, string category, string message)
    {
        // 类型白名单（设置页勾选）：没勾的类型直接丢，连内存环形缓冲都不进 ——
        // 不然「不写盘」但每帧都进一次 UI 列表，照样白烧 CPU。
        //
        // 例外：Health / Crash 是「程序自己为什么卡/为什么崩」的证据，级别阈值和白名单都不拦
        //（2026-11-27）。否则用户把级别调到「告警以上」或勾掉类型，就再也看不到卡顿/异常记录了。
        if (_shutdown)
        {
            return;
        }

        var alwaysKeep = category is "Health" or "Crash";

        // 按类别勾选的是 Info 日志：即使全局级别是「警告和错误」或「只记错误」，
        // 被选中的模块仍然记录 Info；未选中的模块继续按全局级别过滤。
        var selectedInfo = !alwaysKeep
                           && level == LogLevel.Info
                           && Filter.IsCategorySelected(category);
        if (!alwaysKeep && level < MinimumLevel && !selectedInfo)
        {
            return;
        }

        // 写盘白名单只管**文件**。内存环形缓冲必须留全量，否则用户没勾任何类型时
        // 「日志」页永远是 0 条，出了现场连自己看都看不到（2026-12-15 实测）。
        var saveToFile = alwaysKeep || Filter.Allows(category, level);

        // Release 构建统一脱敏：IP、长 hex（密钥/设备码/摘要）、本机路径一律不落日志；
        // Debug 构建 Enabled=true 时原样保留（开关见 LogSensitive，只能在代码里改）。
        message = LogSensitive.Sanitize(message);

        if (message.Length > MaxMessageChars)
        {
            var original = message.Length;
            message = message[..MaxMessageChars] + $"…（已截断，原始 {original} 字符）";
        }

        var entry = new LogEntry(DateTimeOffset.Now, level, category, message);
        Action<LogEntry>[] sinks;

        lock (_gate)
        {
            _recent.AddLast(entry);
            while (_recent.Count > MaxMemoryEntries)
            {
                _recent.RemoveFirst();
            }

            sinks = _sinks.ToArray();
        }

        if (_consoleEcho)
        {
            Console.WriteLine(entry.Line);
        }

        // 非阻塞：入队即返回，真正写盘由后台线程攒批完成
        if (saveToFile)
        {
            _pending.Writer.TryWrite(entry.Line);
        }

        foreach (var sink in sinks)
        {
            try
            {
                sink(entry);
            }
            catch
            {
                // 订阅方异常不能影响日志本身
            }
        }
    }

    /// <summary>取出最近 N 条的副本（UI 刷新用）。</summary>
    public IReadOnlyList<LogEntry> Snapshot(int count = MaxMemoryEntries)
    {
        lock (_gate)
        {
            return _recent.Reverse().Take(count).Reverse().ToList();
        }
    }

    /// <summary>导出为可粘贴的文本（用于“复制诊断信息”）。</summary>
    public string Export(int count = 200)
    {
        var lines = Snapshot(count).Select(e => e.Line);
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>立刻把队列里剩下的行落盘（退出前调用）。</summary>
    public void Flush()
    {
        var buffer = new StringBuilder();
        while (_pending.Reader.TryRead(out var line))
        {
            buffer.Append(line).Append('\n');
        }

        WriteBuffer(buffer);
    }

    /// <summary>退出前的收尾：flush + 关闭句柄。</summary>
    public void Shutdown()
    {
        // 先停掉新日志（Write 见到 _shutdown 就丢），再把队列里剩下的写完，最后关句柄
        _shutdown = true;
        _pending.Writer.TryComplete();
        Flush();

        lock (_writeGate)
        {
            CloseWriter();
            _closed = true;
        }
    }

    private async Task FlushLoopAsync()
    {
        var buffer = new StringBuilder(FlushThresholdChars);
        var reader = _pending.Reader;

        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out var line))
                {
                    buffer.Append(line).Append('\n');
                    if (buffer.Length >= FlushThresholdChars)
                    {
                        break;
                    }
                }

                WriteBuffer(buffer);

                // 还有积压就立刻继续，不要白等 500 ms
                if (reader.Count > 0)
                {
                    continue;
                }

                await Task.Delay(FlushIntervalMs).ConfigureAwait(false);
            }
        }
        catch
        {
            // 后台线程不能把异常抛到无人接收的地方
        }

        WriteBuffer(buffer);
    }

    private void WriteBuffer(StringBuilder buffer)
    {
        if (buffer.Length == 0)
        {
            return;
        }

        string text;
        lock (_writeGate)
        {
            text = buffer.ToString();
            buffer.Clear();

            try
            {
                var writer = EnsureWriter();
                if (writer is null)
                {
                    return;
                }

                writer.Write(text);
                writer.Flush();
                _written += Encoding.UTF8.GetByteCount(text);

                if (_written >= MaxFileBytes)
                {
                    Roll();
                }
            }
            catch
            {
                // 忽略磁盘错误：日志写不成不能影响业务
                CloseWriter();
            }
        }
    }

    private StreamWriter? EnsureWriter()
    {
        if (_closed || string.IsNullOrEmpty(_logDirectory))
        {
            return null;
        }

        var expected = Path.Combine(_logDirectory, $"ohelper-{DateTime.Now:yyyyMMdd}.log");
        if (!string.Equals(expected, _logFile, StringComparison.OrdinalIgnoreCase))
        {
            // 跨天：换文件
            CloseWriter();
            _logFile = expected;
        }

        if (_writer is not null)
        {
            return _writer;
        }

        if (string.IsNullOrEmpty(_logFile))
        {
            return null;
        }

        Directory.CreateDirectory(_logDirectory);

        var stream = new FileStream(_logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _written = stream.Length;
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false };
        return _writer;
    }

    /// <summary>单文件超过 20 MB 就滚动为 <c>.1</c>（旧的 .1 直接覆盖）。</summary>
    private void Roll()
    {
        var current = _logFile;
        CloseWriter();

        if (string.IsNullOrEmpty(current))
        {
            return;
        }

        try
        {
            var rolled = current + ".1";
            if (File.Exists(rolled))
            {
                File.Delete(rolled);
            }

            if (File.Exists(current))
            {
                File.Move(current, rolled);
            }
        }
        catch
        {
            // 滚动失败下次再试
        }

        _written = 0;
    }

    private void CloseWriter()
    {
        try
        {
            _writer?.Flush();
            _writer?.Dispose();
        }
        catch
        {
            // 忽略
        }

        _writer = null;
    }

    private sealed class Unsubscriber : IDisposable
    {
        private readonly LogService _owner;
        private Action<LogEntry>? _sink;

        public Unsubscriber(LogService owner, Action<LogEntry> sink)
        {
            _owner = owner;
            _sink = sink;
        }

        public void Dispose()
        {
            var sink = Interlocked.Exchange(ref _sink, null);
            if (sink is null)
            {
                return;
            }

            lock (_owner._gate)
            {
                _owner._sinks.Remove(sink);
            }
        }
    }
}
