using System.Diagnostics;
using OConnect.Core.Infrastructure;

namespace OConnect.Core.Devices;

public sealed class AdbDevice
{
    public string Serial { get; set; } = string.Empty;

    public string State { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public string Product { get; set; } = string.Empty;

    public string Device { get; set; } = string.Empty;

    public bool IsReady => string.Equals(State, "device", StringComparison.OrdinalIgnoreCase);

    public string DisplayName => string.IsNullOrWhiteSpace(Model) ? (string.IsNullOrWhiteSpace(Device) ? Serial : Device) : Model;
}

/// <summary>
/// adb 封装：只是“找到 adb 并列出设备”，用于把 USB 连接纳入设备列表
/// （SPEC 06 §3.2 的 USB 通道依赖 adb；端口转发/隧道留到下一版）。
/// 找不到 adb 时整个服务静默降级，不影响局域网功能。
/// </summary>
public sealed class AdbService
{
    private readonly LogService _log;

    public AdbService(LogService log)
    {
        _log = log;
        AdbPath = LocateAdb();
    }

    public string? AdbPath { get; private set; }

    public bool IsAvailable => !string.IsNullOrEmpty(AdbPath);

    /// <summary>重新查找 adb（用户可能刚装好 platform-tools）。</summary>
    public bool Refresh()
    {
        AdbPath = LocateAdb();
        return IsAvailable;
    }

    public async Task<IReadOnlyList<AdbDevice>> ListDevicesAsync(CancellationToken ct = default)
    {
        var result = new List<AdbDevice>();
        if (!IsAvailable)
        {
            return result;
        }

        var output = await RunAsync("devices -l", ct).ConfigureAwait(false);
        if (output is null)
        {
            return result;
        }

        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) || line.StartsWith('*'))
            {
                continue;
            }

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            var device = new AdbDevice
            {
                Serial = parts[0],
                State = parts[1],
            };

            for (var i = 2; i < parts.Length; i++)
            {
                var kv = parts[i].Split(':', 2);
                if (kv.Length != 2)
                {
                    continue;
                }

                switch (kv[0])
                {
                    case "model":
                        device.Model = kv[1].Replace('_', ' ');
                        break;
                    case "product":
                        device.Product = kv[1];
                        break;
                    case "device":
                        device.Device = kv[1];
                        break;
                }
            }

            result.Add(device);
        }

        if (result.Count > 0)
        {
            _log.Debug("Adb", $"检测到 {result.Count} 台 adb 设备");
        }

        return result;
    }

    private async Task<string?> RunAsync(string arguments, CancellationToken ct)
    {
        var path = AdbPath;
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = path,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));

            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);

            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 忽略
                }

                _log.Warn("Adb", "adb 命令超时");
                return null;
            }

            var text = await stdout.ConfigureAwait(false);
            var error = await stderr.ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(error) && text.Length == 0)
            {
                _log.Debug("Adb", $"adb 输出错误：{error.Trim()}");
            }

            return text;
        }
        catch (Exception ex)
        {
            _log.Debug("Adb", $"执行 adb 失败：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    /// <summary>按常见安装位置 + PATH 查找 adb.exe。</summary>
    private static string? LocateAdb()
    {
        var candidates = new List<string>();

        var androidHome = Environment.GetEnvironmentVariable("ANDROID_HOME");
        var androidSdkRoot = Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT");
        foreach (var root in new[] { androidHome, androidSdkRoot })
        {
            if (!string.IsNullOrWhiteSpace(root))
            {
                candidates.Add(Path.Combine(root!, "platform-tools", "adb.exe"));
            }
        }

        candidates.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Android", "Sdk", "platform-tools", "adb.exe"));

        // 随包附带（用户可把 platform-tools 放到程序目录的 tools\adb 下）
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "tools", "adb", "adb.exe"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "tools", "adb.exe"));

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // 忽略非法路径
            }
        }

        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var adb = Path.Combine(dir.Trim(), "adb.exe");
                if (File.Exists(adb))
                {
                    return adb;
                }
            }
            catch
            {
                // 忽略
            }
        }

        return null;
    }
}
