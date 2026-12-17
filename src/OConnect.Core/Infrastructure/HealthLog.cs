using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace OConnect.Core.Infrastructure;

/// <summary>
/// 「程序自己出问题」的统一账本：卡顿、慢动作、异常、崩溃、退出原因。
///
/// <para>和普通运行日志的区别：这里**每条都同步落盘 + flush**（一天一个文件
/// <c>data\logs\health-YYYYMMDD.log</c>），因为崩溃/卡死恰恰发生在「日志还在 500ms 缓冲里」的时候。
/// 事件本身很少（用户点一下、卡一次、崩一次各一行），同步写的代价可以忽略。</para>
///
/// <para>同时镜像一条到 <see cref="LogService"/>（分类 <c>Health</c>），日志页勾「只看程序」就能看见。
/// 注意 <see cref="LogService.Exception"/> 已经自动调用本类（<c>mirror: false</c> 防重复），
/// 别在 catch 里既写 LogService 又写这里。</para>
/// </summary>
public static class HealthLog
{
    /// <summary>单文件上限，超了滚成 <c>.old</c>。程序问题日志一天几十 KB，8MB 是很宽松的上限。</summary>
    private const long CapBytes = 8L * 1024 * 1024;

    private static readonly object Gate = new();
    private static FileStream? _stream;
    private static string? _path;
    private static int _broken;
    private static string _lastLine = string.Empty;

    // 去抖状态（见 Write）
    private static string _lastKey = string.Empty;
    private static long _lastTicks;
    private static int _dupCount;

    /// <summary>普通事实（启动、就绪、正常退出）。</summary>
    public static void Note(string kind, string text) => Write("NOTE", kind, text, mirror: false);

    /// <summary>值得看一眼但不致命（慢动作、重试、降级）。</summary>
    public static void Warn(string kind, string text) => Write("WARN", kind, text, mirror: true);

    /// <summary>出错（异常、失败），带上下文。</summary>
    public static void Error(string kind, string text) => Write("ERROR", kind, text, mirror: true);

    /// <summary>
    /// 把异常连同位置一起记下来（<paramref name="where"/> 写人话，比如「应用投屏起投」）。
    /// <paramref name="mirror"/> 默认 true；<see cref="LogService.Exception"/> 传 false，避免同一条异常写两遍。
    /// </summary>
    public static void Exception(Exception ex, string where, bool mirror = true)
    {
        var text = $"{where}：{ex.GetType().Name} {ex.Message}";
        var frame = FirstFrame(ex);
        if (frame is not null)
        {
            text += $" @ {frame}";
        }

        Write("ERROR", "exception", text, mirror);
    }

    /// <summary>一次 UI 动作耗时超阈值（这就是「哪里卡了」的答案）。</summary>
    public static void Slow(string what, double ms)
    {
        if (ms < 1000)
        {
            Write("WARN", "slow", $"{what} 用了 {ms:0}ms", mirror: true);
        }
        else
        {
            Write("ERROR", "slow", $"{what} 用了 {ms:0}ms（超过 1 秒）", mirror: true);
        }
    }

    /// <summary>界面线程被按住（由 <c>HangWatchdog</c> 调用）。</summary>
    public static void Hang(long ms) =>
        Write("ERROR", "hang", $"界面线程 {ms}ms 没有响应（≥5000ms 判定卡死）", mirror: true);

    /// <summary>最近一条程序问题（给界面/托盘提示用，可空）。</summary>
    public static string LastLine
    {
        get { lock (Gate) { return _lastLine; } }
    }

    private static void Write(string level, string kind, string text, bool mirror)
    {
        // Release 构建脱敏（异常消息里可能带本机路径/地址）；Debug 原样保留。
        text = LogSensitive.Sanitize(text);

        var key = level + "|" + kind + "|" + (text.Length > 48 ? text[..48] : text);
        string line;
        var suppressed = 0;

        lock (Gate)
        {
            // 去抖：同一条问题 3 秒内重复（典型：解码线程每帧都抛同一个异常）只记一次，
            // 下次真正写入时把「另外压了多少条」带上 —— 账本是给人看的，不是计数器。
            var now = Environment.TickCount64;
            if (now - _lastTicks < 3000 && key == _lastKey)
            {
                _dupCount++;
                return;
            }

            suppressed = _dupCount;
            _dupCount = 0;
            _lastKey = key;
            _lastTicks = now;

            line = $"{DateTime.Now:HH:mm:ss.fff} {level,-5} {kind,-12} {text}";
            if (suppressed > 0)
            {
                line += $"（同类另有 {suppressed} 条未展开）";
            }

            _lastLine = line;

            try
            {
                var stream = EnsureStream();
                if (stream is not null)
                {
                    var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                }
            }
            catch
            {
                // 账本自己不能把程序搞坏
            }
        }

        if (!mirror)
        {
            return;
        }

        try
        {
            if (level == "ERROR")
            {
                LogService.Current.Error("Health", $"[{kind}] {text}");
            }
            else
            {
                LogService.Current.Warn("Health", $"[{kind}] {text}");
            }
        }
        catch
        {
            // 同上
        }
    }

    private static FileStream? EnsureStream()
    {
        if (Volatile.Read(ref _broken) != 0)
        {
            return null;
        }

        var dir = AppPaths.LogDirectory;
        var path = Path.Combine(dir, $"health-{DateTime.Now:yyyyMMdd}.log");

        if (_stream is not null && _path == path)
        {
            return _stream;
        }

        try
        {
            _stream?.Dispose();
            _stream = null;
            Directory.CreateDirectory(dir);

            if (File.Exists(path) && new FileInfo(path).Length > CapBytes)
            {
                var old = Path.ChangeExtension(path, ".old.log");
                File.Delete(old);   // 不存在就静默返回
                File.Move(path, old);
            }

            _path = path;
            _stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            return _stream;
        }
        catch
        {
            Interlocked.Exchange(ref _broken, 1);
            return null;
        }
    }

    private static string? FirstFrame(Exception ex)
    {
        try
        {
            var trace = new StackTrace(ex, fNeedFileInfo: false);
            for (var i = 0; i < trace.FrameCount; i++)
            {
                var m = trace.GetFrame(i)?.GetMethod();
                if (m is null)
                {
                    continue;
                }

                var type = m.DeclaringType?.Name;
                return type is null ? m.Name : $"{type}.{m.Name}";
            }
        }
        catch
        {
        }

        return null;
    }
}
