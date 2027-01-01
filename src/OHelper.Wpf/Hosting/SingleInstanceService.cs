using System.IO;
using System.IO.Pipes;
using System.Text;

namespace OHelper.Wpf.Hosting;

/// <summary>
/// 单实例 + 唤回：第二个进程把 "show" 写进命名管道就退出，
/// 第一个进程收到后把主窗口拉出来。
/// 管道同时承担「快速发送」转发：第二个进程写 "send" 加若干行绝对路径，
/// 第一个进程把文件直接放进上传队列，不唤出主窗口。管道名按当前用户会话隔离。
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    private const string MutexName = @"Local\OHelper.Wpf.SingleInstance";
    private const string PipeName = "OHelper.Wpf.Activate";

    private readonly Mutex _mutex;
    private CancellationTokenSource? _cts;

    public SingleInstanceService()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        IsFirst = createdNew;

        if (!createdNew)
        {
            // 上次进程异常退出时互斥体可能被“遗弃”：进程已经不在了，
            // 但 createdNew 仍是 false。若直接退出，程序在崩溃后就再也起不来。
            // WaitOne(0) 拿到即说明前者已不在；抛 AbandonedMutexException 表示
            // 接手了一个被遗弃的互斥体，两种都按首实例处理。
            try
            {
                if (_mutex.WaitOne(0))
                {
                    IsFirst = true;
                }
            }
            catch (AbandonedMutexException)
            {
                IsFirst = true;
            }
            catch
            {
                // 拿不到就按“已有实例在跑”处理
            }
        }
    }

    public bool IsFirst { get; }

    /// <summary>
    /// 第一个实例：后台等第二个实例来敲门。
    /// 消息为 "show" 时唤回主窗口；消息为 "send" 时后续每行是一个待发送文件路径，交给 <paramref name="onSend"/>。
    /// </summary>
    public void StartListening(Action onActivate, Action<IReadOnlyList<string>>? onSend = null)
    {
        if (!IsFirst)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(_cts.Token);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var message = await reader.ReadLineAsync(_cts.Token);
                    if (string.Equals(message, "show", StringComparison.OrdinalIgnoreCase))
                    {
                        onActivate();
                    }
                    else if (string.Equals(message, "send", StringComparison.OrdinalIgnoreCase) && onSend is not null)
                    {
                        var paths = new List<string>();
                        string? line;
                        while ((line = await reader.ReadLineAsync(_cts.Token)) is not null)
                        {
                            if (!string.IsNullOrWhiteSpace(line))
                            {
                                paths.Add(line);
                            }
                        }

                        if (paths.Count > 0)
                        {
                            onSend(paths);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    // 管道被占用/断开：等 500ms 再来，别把监听线程打死。
                    try
                    {
                        await Task.Delay(500, _cts.Token);
                    }
                    catch
                    {
                        return;
                    }
                }
            }
        });
    }

    /// <summary>第二个实例：通知第一个实例，然后自己退出。</summary>
    public static void NotifyFirst()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1500);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine("show");
        }
        catch
        {
            // 第一个实例还没把管道挂起来：直接退，不弹错误。
        }
    }

    /// <summary>
    /// 第二个实例：把待发送文件列表交给第一个实例（每行一个绝对路径），让它直接入队上传。
    /// 返回 false 表示 3 次重试后仍没能连上第一个实例的管道。
    /// </summary>
    public static bool NotifyFirstSend(IReadOnlyList<string> paths)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                client.Connect(1500);
                using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
                writer.WriteLine("send");
                foreach (var path in paths)
                {
                    writer.WriteLine(path);
                }

                return true;
            }
            catch
            {
                // 第一个实例可能正忙或还没把管道挂起来：稍等重试
                Thread.Sleep(300);
            }
        }

        return false;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;

        if (IsFirst)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch
            {
                // 没持有（例如遗弃后接手失败）时释放会抛，忽略即可
            }
        }

        try
        {
            _mutex.Dispose();
        }
        catch
        {
            // 退出路径不抛
        }
    }
}
