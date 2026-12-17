using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;

namespace OConnect.Core.Infrastructure;

/// <summary>
/// 「最后一次走到哪」的面包屑：内存环形缓冲 + 后台单线程落盘。
///
/// <para>[!] 2026-11-27 隔离改造：以前 <see cref="Mark"/> 在调用线程里直接
/// <c>Write + Flush</c>，而它被 <c>frame.in</c> / <c>notice.*</c> 这类网络热路径逐帧调用。
/// 手机一次通知快照能打出几百条面包屑，UI 线程偶尔写一条 <c>ui.act</c> 就要排在这些
/// 同步刷盘后面，可能把一次普通操作放大成秒级停顿。现在调用方只写内存 + 入队。</para>
///
/// <para>为什么还要保留同步落盘：只有 <see cref="MarkCritical"/> 用于崩溃/退出这种
/// 「下一毫秒进程可能就没了」的路径，它会先把队列排空再返回；普通 <see cref="Mark"/>
/// 不再碰磁盘，也就不会把 UI/网络线程拖住。</para>
/// </summary>
public static class Breadcrumbs
{
    private const long CapBytes = 4L * 1024 * 1024;

    /// <summary>内存里保留最近几条面包屑（给「界面线程卡死」取证用，见 HangWatchdog）。</summary>
    private const int RecentCap = 32;

    private static readonly object Gate = new();
    private static readonly object WriteGate = new();
    private static readonly string[] Recent = new string[RecentCap];
    private static int _recentNext;
    private static int _recentCount;
    private static FileStream? _stream;
    private static long _written;

    /// <summary>后台落盘队列。满了丢最旧的 —— 取证日志可以丢，调用线程不能卡。</summary>
    private static readonly Channel<string> Pending = Channel.CreateBounded<string>(
        new BoundedChannelOptions(8192)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });

    static Breadcrumbs()
    {
        var writer = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "breadcrumbs",
            Priority = ThreadPriority.BelowNormal,
        };
        writer.Start();
    }

    /// <summary>普通面包屑：只更新内存 + 入队，绝不在调用线程刷盘。</summary>
    public static void Mark(string tag, string? detail = null)
    {
        try
        {
            var line = Format(tag, detail);

            lock (Gate)
            {
                Recent[_recentNext] = line;
                _recentNext = (_recentNext + 1) % RecentCap;
                if (_recentCount < RecentCap)
                {
                    _recentCount++;
                }
            }

            Pending.Writer.TryWrite(line);
        }
        catch
        {
            // 取证不能反过来把进程搞坏
        }
    }

    /// <summary>
    /// 崩溃 / 进程退出专用：先入队，再把队列同步排空。
    /// 只有「下一毫秒就可能 FailFast / ExitProcess」的调用点才该用它。
    /// </summary>
    public static void MarkCritical(string tag, string? detail = null)
    {
        Mark(tag, detail);
        FlushPending();
    }

    /// <summary>把已经入队的行同步写完（退出前/临界取证用）。</summary>
    public static void FlushPending()
    {
        while (Pending.Reader.TryRead(out var line))
        {
            WriteLine(line);
        }
    }

    private static string Format(string tag, string? detail)
        => LogSensitive.Sanitize(string.IsNullOrEmpty(detail)
            ? $"{DateTime.Now:HH:mm:ss.fff} {tag}"
            : $"{DateTime.Now:HH:mm:ss.fff} {tag} {detail}");

    private static void WriterLoop()
    {
        var reader = Pending.Reader;
        try
        {
            while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (reader.TryRead(out var line))
                {
                    WriteLine(line);
                }
            }
        }
        catch
        {
            // 后台线程不能把异常抛到无人接收的地方
        }
    }

    private static void WriteLine(string line)
    {
        try
        {
            lock (WriteGate)
            {
                if (_stream is null || _written >= CapBytes)
                {
                    RollLocked();
                }

                if (_stream is null)
                {
                    return;
                }

                var bytes = Encoding.UTF8.GetBytes(line + "\r\n");
                _stream.Write(bytes, 0, bytes.Length);
                _stream.Flush();
                _written += bytes.Length;
            }
        }
        catch
        {
            // 取证不能反过来把进程搞坏
        }
    }

    /// <summary>调用方必须已持有 <see cref="WriteGate"/>。</summary>
    private static void RollLocked()
    {
        try
        {
            _stream?.Dispose();
        }
        catch
        {
            // 忽略
        }

        _stream = null;
        _written = 0;

        try
        {
            var dir = AppPaths.LogDirectory;
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "bread-crumb.txt");

            if (File.Exists(path))
            {
                var old = Path.Combine(dir, "bread-crumb.old.txt");
                File.Copy(path, old, overwrite: true);
                File.Delete(path);
            }

            _stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        }
        catch
        {
            _stream = null;
        }
    }

    /// <summary>
    /// 最近 32 条面包屑（新→旧，一行一条，带缩进）。
    /// 界面线程卡死时 <c>HangWatchdog</c> 把它整段写进 <c>hang-*.txt</c> —— 那一下就能看出
    /// 「死住之前最后在干什么」。
    /// </summary>
    public static string Snapshot()
    {
        lock (Gate)
        {
            if (_recentCount == 0)
            {
                return "  （还没有面包屑）\n";
            }

            var sb = new StringBuilder(_recentCount * 48);
            for (var i = 0; i < _recentCount; i++)
            {
                var idx = (_recentNext - 1 - i + RecentCap) % RecentCap;
                sb.Append("  ").Append(Recent[idx]).Append('\n');
            }

            return sb.ToString();
        }
    }
}
