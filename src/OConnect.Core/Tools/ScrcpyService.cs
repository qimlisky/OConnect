using System.Diagnostics;
using System.Globalization;
using System.Text;
using OConnect.Core.Devices;
using OConnect.Core.Infrastructure;

namespace OConnect.Core.Tools;

/// <summary>
/// 一次 scrcpy 启动的参数（对应命令行开关，见 <see cref="ScrcpyService.BuildArguments"/>）。
/// </summary>
public sealed class ScrcpyOptions
{
    /// <summary>设备序列号（<c>-s</c>）。空 = 让 adb 自己选（只连一台时正合适）。</summary>
    public string Serial { get; set; } = string.Empty;

    /// <summary>视频长边上限（<c>--max-size</c>）。0 = 不限制（手机原始分辨率）。</summary>
    public int MaxSize { get; set; }

    /// <summary>视频码率（Mbps，<c>--video-bit-rate</c>）。0 = 用 scrcpy 默认（8M）。</summary>
    public int VideoBitRateMbps { get; set; } = 16;

    /// <summary>保持手机唤醒（<c>--stay-awake</c>）：插着 USB 时不会自己息屏。</summary>
    public bool StayAwake { get; set; } = true;

    /// <summary>启动后立刻关掉手机屏幕（<c>--turn-screen-off</c>），省电且防误触。</summary>
    public bool TurnScreenOff { get; set; }

    /// <summary>窗口置顶（<c>--always-on-top</c>）。</summary>
    public bool AlwaysOnTop { get; set; }

    /// <summary>全屏显示（<c>--fullscreen</c>）。</summary>
    public bool Fullscreen { get; set; }

    /// <summary>不转发手机音频（<c>--no-audio</c>）。</summary>
    public bool NoAudio { get; set; }

    /// <summary>只看不控（<c>--no-control</c>）：PC 上的点击/按键不会传到手机。</summary>
    public bool ReadOnly { get; set; }

    /// <summary>录屏到文件（<c>--record</c>）。空 = 不录。</summary>
    public string RecordPath { get; set; } = string.Empty;

    /// <summary>投屏窗口标题（<c>--window-title</c>）。</summary>
    public string WindowTitle { get; set; } = "OConnect scrcpy";

    /// <summary>额外参数（原样拼在末尾，方便临时加实验性开关）。</summary>
    public string ExtraArgs { get; set; } = string.Empty;

    // ── 虚拟屏（2026-11-26 新增，对应 --new-display 一族）──────────────────────

    /// <summary>
    /// 新建一块虚拟屏而不是镜像主屏（<c>--new-display</c>）。
    ///
    /// <para>[!] 依赖 Android 12+ 的虚拟显示 API：低版本手机上 scrcpy 会直接启动失败，
    /// 这是设备限制不是参数错误。</para>
    /// </summary>
    public bool VirtualDisplay { get; set; }

    /// <summary>虚拟屏宽（px）。0 或与高同时为 0 = 用主屏尺寸（只发 <c>--new-display</c>）。</summary>
    public int VirtualWidth { get; set; }

    /// <summary>虚拟屏高（px）。</summary>
    public int VirtualHeight { get; set; }

    /// <summary>虚拟屏 DPI。0 = 不指定（跟随主屏）。</summary>
    public int VirtualDpi { get; set; }

    /// <summary>虚拟屏不画系统装饰（<c>--no-vd-system-decorations</c>）：去掉状态栏/导航栏，只对虚拟屏有效。</summary>
    public bool NoVdSystemDecorations { get; set; }

    /// <summary>
    /// 启动后把指定包名拉起来（<c>--start-app</c>）。虚拟屏模式下 scrcpy 自己会把应用开到新屏里，
    /// 不需要前缀。
    ///
    /// <para>[!] 2026-12-11 修正：以前这里以为「虚拟屏必须带 <c>+</c> 才能开进新屏」，一直自动加 <c>+</c>。
    /// scrcpy 5.0.1 的 <c>--help</c> 原文是「Add a '+' prefix to <b>force-stop before starting</b> the app」——
    /// <c>+</c> 跟开在哪块屏无关，它的意思是**先把应用杀掉再启动**。结果我们每次投屏都把正在跑的
    /// 崩铁强杀重启，13:44 那次它在虚拟屏里 SIGBUS 崩掉、画面冻在最后一帧。</para>
    /// </summary>
    public string StartApp { get; set; } = string.Empty;

    /// <summary>
    /// 启动应用前先强制停掉它（<c>--start-app=+包名</c>，2026-12-11 新增，默认关）。
    /// 只有确实需要「重开一个干净进程」时才勾。
    /// </summary>
    public bool StartAppForceRestart { get; set; }

    // ── 音频编码（2026-11-26 新增）────────────────────────────────────────────

    /// <summary>音频编码器（<c>--audio-codec</c>）：空 = 用 scrcpy 默认；可选 aac / opus / flac / raw。</summary>
    public string AudioCodec { get; set; } = string.Empty;

    /// <summary>音频必需（<c>--require-audio</c>）：抓不到音频就直接启动失败，而不是静音继续。</summary>
    public bool RequireAudio { get; set; }
}

/// <summary>
/// 手机上一个「能点开的应用」（2026-12-11 新增）：<c>Package</c> 是包名，
/// <c>Activity</c> 是 adb 报出来的入口（<c>pm list packages</c> 回落时为空）。
/// 名字不在这一层处理 —— adb 读不到中文名。
/// </summary>
public sealed record ScrcpyApp(string Package, string Activity);

/// <summary>
/// scrcpy 的**命令行驱动**（2026-11-19 新增）。
///
/// <para>本版本不再提供 ODMF 投屏，屏幕镜像改走 scrcpy：这里负责
/// ① 定位 <c>scrcpy.exe</c> / <c>adb.exe</c>（用户可在设置里指定目录，也支持随包附带）；
/// ② 列 adb 设备；③ 拼命令行并启动/停止 scrcpy 进程；④ 透传 scrcpy 的输出。</para>
///
/// <para>[!] 刻意**不**自己实现投屏协议：scrcpy 的窗口、解码、控制都是它自己的进程，
/// 我们只做「发命令行 + 显示输出 + 收退出码」。这样出问题时有完整命令行可以复现。</para>
/// </summary>
public sealed class ScrcpyService
{
    private readonly LogService _log;

    private string? _configuredPath;
    private Process? _process;

    public ScrcpyService(LogService log, string? configuredPath)
    {
        _log = log;
        _configuredPath = configuredPath;
        Refresh();
    }

    /// <summary>scrcpy 每秒输出一行（stdout + stderr 都算）。回调在**后台线程**，UI 侧必须自己切线程。</summary>
    public event Action<string>? OutputReceived;

    /// <summary>scrcpy 进程退出（参数是退出码）。回调在**后台线程**。</summary>
    public event Action<int>? Exited;

    public string? ScrcpyExePath { get; private set; }

    public string? ScrcpyDirectory => ScrcpyExePath is null ? null : Path.GetDirectoryName(ScrcpyExePath);

    public string? AdbExePath { get; private set; }

    /// <summary>是否找到了 scrcpy.exe（找不到时界面要能明确提示，而不是点了没反应）。</summary>
    public bool IsAvailable => !string.IsNullOrEmpty(ScrcpyExePath);

    /// <summary>上一次定位/启动失败的原因（给界面显示）。</summary>
    public string? LastError { get; private set; }

    /// <summary>scrcpy 进程是否还在跑。</summary>
    public bool IsRunning => _process is { HasExited: false };

    public int? ProcessId
    {
        get
        {
            var process = _process;
            if (process is null)
            {
                return null;
            }

            try
            {
                return process.HasExited ? null : process.Id;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 重新查找 scrcpy / adb。<paramref name="configuredPath"/> 可传用户选的目录（或 exe 路径），
    /// 传 null 表示沿用上次的值。
    /// </summary>
    public bool Refresh(string? configuredPath = null)
    {
        if (configuredPath is not null)
        {
            _configuredPath = configuredPath;
        }

        ScrcpyExePath = LocateScrcpy(_configuredPath, out var error);
        AdbExePath = LocateAdb(ScrcpyDirectory);
        LastError = ScrcpyExePath is null ? error : null;

        if (ScrcpyExePath is null)
        {
            _log.Warn("Scrcpy", $"未找到 scrcpy.exe：{LastError}");
            return false;
        }

        _log.Debug("Scrcpy", $"scrcpy = {ScrcpyExePath}，adb = {AdbExePath ?? "（未找到，投屏仍可用）"}");
        return true;
    }

    // ── adb ──────────────────────────────────────────────────────────────────

    /// <summary>列设备（<c>adb devices -l</c>）。找不到 adb 或执行失败时返回空表。</summary>
    public async Task<IReadOnlyList<AdbDevice>> ListDevicesAsync(CancellationToken ct = default)
    {
        var result = new List<AdbDevice>();

        var output = await RunAdbAsync("devices -l", ct).ConfigureAwait(false);
        if (output is null)
        {
            return result;
        }

        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0
                || line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith('*'))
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
            _log.Debug("Scrcpy", $"adb 检测到 {result.Count} 台设备");
        }

        return result;
    }

    /// <summary>
    /// 用 adb 读手机上「能从桌面点开的应用」（2026-12-11 新增）。
    ///
    /// <para>[!] 为什么不再用手机侧 <c>/data/all_white_app</c>：那条通路得 ONet 连着才有，
    /// 而且只给白名单里那几个；这里问的是手机自己的 Launcher，USB 调试一开就能列全。</para>
    ///
    /// <para>命令是 <c>cmd package query-activities --brief -a MAIN -c LAUNCHER</c>，
    /// 输出里每行 <c>包名/Activity</c>；老系统没有 <c>cmd</c> 时回落到
    /// <c>pm list packages -3</c>（只有第三方包名，没有入口信息）。</para>
    ///
    /// <para>[!] adb 拿不到应用的中文名（<c>dumpsys</c> 里只有 labelRes，没有字符串），
    /// 名字由上层用手机侧列表 + 内置常用表补，这里只管包名和入口。</para>
    /// </summary>
    public async Task<IReadOnlyList<ScrcpyApp>> ListAppsAsync(string? serial, CancellationToken ct = default)
    {
        var apps = new List<ScrcpyApp>();
        if (string.IsNullOrEmpty(AdbExePath))
        {
            LastError = "找不到 adb.exe —— 请把 scrcpy 目录指向含 adb.exe 的文件夹";
            return apps;
        }

        var serialArg = string.IsNullOrWhiteSpace(serial) ? string.Empty : "-s " + serial.Trim() + " ";

        var output = await RunAdbAsync(
            serialArg + "shell cmd package query-activities --brief -a android.intent.action.MAIN -c android.intent.category.LAUNCHER",
            ct).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(output))
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                var slash = line.IndexOf('/');
                if (slash <= 0 || line.Contains(' ') || line.Contains('=') || line.Contains(':'))
                {
                    continue;
                }

                var package = line[..slash];
                if (!package.Contains('.') || !seen.Add(package))
                {
                    continue;
                }

                apps.Add(new ScrcpyApp(package, line[(slash + 1)..]));
            }
        }

        // 老系统 / 部分 ROM 上没有 cmd package query-activities：退回第三方包名列表
        if (apps.Count == 0)
        {
            output = await RunAdbAsync(serialArg + "shell pm list packages -3", ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(output))
            {
                foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var line = raw.Trim();
                    if (!line.StartsWith("package:", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var package = line["package:".Length..].Trim();
                    if (package.Contains('.'))
                    {
                        apps.Add(new ScrcpyApp(package, string.Empty));
                    }
                }
            }
        }

        if (apps.Count > 0)
        {
            _log.Info("Scrcpy", $"adb 读到 {apps.Count} 个可启动应用");
        }
        else if (string.IsNullOrEmpty(LastError))
        {
            LastError = "adb 没返回应用列表：手机可能没授权 USB 调试，或系统太老不支持";
        }

        return apps;
    }

    /// <summary>执行一条 adb 命令（用于息屏/旋转/返回主页这类常用功能），返回 stdout。</summary>
    public async Task<string?> RunAdbAsync(string arguments, CancellationToken ct = default)
    {
        var adb = AdbExePath;
        if (string.IsNullOrEmpty(adb))
        {
            LastError = "找不到 adb.exe —— 请把 scrcpy 目录指向含 adb.exe 的文件夹";
            return null;
        }

        return await RunToolAsync(adb, arguments, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
    }

    // ── scrcpy 进程 ──────────────────────────────────────────────────────────

    /// <summary>把参数拼成命令行（Windows 上 scrcpy 用空格分隔的 argv，路径要加引号）。</summary>
    public static string BuildArguments(ScrcpyOptions options)
    {
        var sb = new StringBuilder();

        void Add(string value)
        {
            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(value);
        }

        if (!string.IsNullOrWhiteSpace(options.Serial))
        {
            Add("-s");
            Add(Quote(options.Serial.Trim()));
        }

        // 虚拟屏（2026-11-26）：--new-display / --new-display=1920x1080 / --new-display=1920x1080/420
        if (options.VirtualDisplay)
        {
            if (options.VirtualWidth > 0 && options.VirtualHeight > 0)
            {
                var spec = "--new-display="
                    + options.VirtualWidth.ToString(CultureInfo.InvariantCulture)
                    + "x"
                    + options.VirtualHeight.ToString(CultureInfo.InvariantCulture);

                if (options.VirtualDpi > 0)
                {
                    spec += "/" + options.VirtualDpi.ToString(CultureInfo.InvariantCulture);
                }

                Add(spec);
            }
            else
            {
                // 不指定尺寸 = 用主屏尺寸与密度
                Add("--new-display");
            }

            // [!] 这个开关只在指定了 --new-display 时才合法，scrcpy 否则会直接报参数错误
            if (options.NoVdSystemDecorations)
            {
                Add("--no-vd-system-decorations");
            }
        }

        // 拉起点名应用。虚拟屏模式下 scrcpy 会把应用直接开到新屏里，**不需要**加 '+'。
        // [!] '+' 的真实含义是「先 force-stop 再启动」（scrcpy 5.0.1 --help 原文），
        // 以前默认加它，等于每次投屏都强杀正在跑的游戏 —— 2026-12-11 崩铁就是这样被杀重启后 SIGBUS 崩掉的。
        if (!string.IsNullOrWhiteSpace(options.StartApp))
        {
            var package = options.StartApp.Trim();
            if (options.StartAppForceRestart && !package.StartsWith("+", StringComparison.Ordinal))
            {
                package = "+" + package;
            }

            Add("--start-app=" + Quote(package));
        }

        // 虚拟屏模式下不再限制长边（2026-12-11）：--new-display=1920x1080 再叠一个 --max-size=1024，
        // scrcpy 会把虚拟屏整块压到 1024×576 —— 用户设的 1920 宽就白设了（12-11 日志实测）。
        // 虚拟屏尺寸本身就是目标分辨率，长边上限只对镜像主屏有意义。
        if (!options.VirtualDisplay && options.MaxSize > 0)
        {
            Add("--max-size=" + options.MaxSize.ToString(CultureInfo.InvariantCulture));
        }

        if (options.VideoBitRateMbps > 0)
        {
            Add("--video-bit-rate=" + options.VideoBitRateMbps.ToString(CultureInfo.InvariantCulture) + "M");
        }

        if (options.NoAudio)
        {
            Add("--no-audio");
        }
        else
        {
            // 音频编码 + 音频必需（2026-11-26）：--no-audio 时这两条没有意义，别一起发
            if (!string.IsNullOrWhiteSpace(options.AudioCodec))
            {
                Add("--audio-codec=" + options.AudioCodec.Trim());
            }

            if (options.RequireAudio)
            {
                Add("--require-audio");
            }
        }

        if (options.StayAwake)
        {
            Add("--stay-awake");
        }

        if (options.TurnScreenOff)
        {
            Add("--turn-screen-off");
        }

        if (options.AlwaysOnTop)
        {
            Add("--always-on-top");
        }

        if (options.Fullscreen)
        {
            Add("--fullscreen");
        }

        if (options.ReadOnly)
        {
            Add("--no-control");
        }

        if (!string.IsNullOrWhiteSpace(options.RecordPath))
        {
            Add("--record=" + Quote(options.RecordPath.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(options.WindowTitle))
        {
            Add("--window-title=" + Quote(options.WindowTitle.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(options.ExtraArgs))
        {
            Add(options.ExtraArgs.Trim());
        }

        return sb.ToString();
    }

    /// <summary>启动 scrcpy。返回 false 时 <paramref name="error"/> 里是给用户看的原因。</summary>
    public bool Start(ScrcpyOptions options, out string error)
    {
        error = string.Empty;

        if (!IsAvailable)
        {
            error = LastError ?? "未找到 scrcpy.exe —— 请到「设置」或本页上方指定 scrcpy 目录";
            return false;
        }

        if (IsRunning)
        {
            error = "scrcpy 已经在运行，请先停止再启动";
            return false;
        }

        var arguments = BuildArguments(options);

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ScrcpyExePath!,
                Arguments = arguments,
                // scrcpy 要从**自己所在目录**找 scrcpy-server 和一堆 dll，工作目录必须对。
                WorkingDirectory = ScrcpyDirectory ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            var process = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true,
            };

            process.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    Emit(e.Data);
                }
            };

            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    Emit(e.Data);
                }
            };

            process.Exited += (_, _) =>
            {
                var exitCode = -1;
                try
                {
                    exitCode = process.ExitCode;
                }
                catch
                {
                    // 进程对象可能已被释放，拿不到退出码就按 -1 记
                }

                Interlocked.CompareExchange(ref _process, null, process);
                _log.Info("Scrcpy", $"scrcpy 已退出（exit={exitCode}）");
                Emit($"[scrcpy 已退出，exit={exitCode}]");

                try
                {
                    Exited?.Invoke(exitCode);
                }
                catch
                {
                    // 订阅方异常不影响进程回收
                }
            };

            if (!process.Start())
            {
                error = "scrcpy 进程没有启动起来";
                return false;
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            _process = process;

            _log.Info("Scrcpy", $"启动 scrcpy：\"{ScrcpyExePath}\" {arguments}");
            Emit($"$ scrcpy.exe {arguments}");
            return true;
        }
        catch (Exception ex)
        {
            error = $"启动 scrcpy 失败：{ex.GetType().Name} {ex.Message}";
            _log.Exception("Scrcpy", ex, "启动 scrcpy 失败");
            return false;
        }
    }

    /// <summary>停止 scrcpy（连同它拉起的子进程一起结束）。</summary>
    public void Stop()
    {
        var process = Interlocked.Exchange(ref _process, null);
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                _log.Info("Scrcpy", $"停止 scrcpy（pid={process.Id}）");
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
        }
        catch (Exception ex)
        {
            _log.Debug("Scrcpy", $"停止 scrcpy 失败：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            try
            {
                process.Dispose();
            }
            catch
            {
                // 释放失败不影响后续启动
            }
        }
    }

    // ── 内部 ─────────────────────────────────────────────────────────────────

    private void Emit(string line)
    {
        _log.Debug("Scrcpy", line.Replace("\r", string.Empty));

        try
        {
            OutputReceived?.Invoke(line);
        }
        catch
        {
            // 订阅方异常不能掐断输出泵
        }
    }

    private async Task<string?> RunToolAsync(string exe, string arguments, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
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

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(linked.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(linked.Token);

            try
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 已退出就不用杀了
                }

                LastError = $"{Path.GetFileName(exe)} {arguments} 超时（{timeout.TotalSeconds:0}s）";
                _log.Warn("Scrcpy", LastError);
                return null;
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(stderr) && stdout.Length == 0)
            {
                _log.Debug("Scrcpy", $"{Path.GetFileName(exe)} 错误输出：{stderr.Trim()}");
            }

            return stdout;
        }
        catch (Exception ex)
        {
            LastError = $"{Path.GetFileName(exe)} {arguments} 执行失败：{ex.GetType().Name} {ex.Message}";
            _log.Debug("Scrcpy", LastError);
            return null;
        }
    }

    private static string Quote(string value)
    {
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }

    /// <summary>
    /// 找 scrcpy.exe。顺序：用户指定（目录或 exe）→ SCRCPY_PATH / SCRCPY_HOME →
    /// 程序目录 tools\scrcpy → 当前工作目录 tools\scrcpy → 数据目录 tools\scrcpy → PATH。
    /// </summary>
    private static string? LocateScrcpy(string? configuredPath, out string? error)
    {
        error = null;

        var explicitExe = NormalizeConfigured(configuredPath);
        if (explicitExe is not null)
        {
            if (File.Exists(explicitExe))
            {
                return explicitExe;
            }

            // 用户填的目录里没有 scrcpy.exe —— 直接告诉他（比悄悄回落到别处更可信）
            error = $"指定的位置没有 scrcpy.exe：{configuredPath}";
        }

        var candidates = new List<string>();

        foreach (var dir in CandidateDirs())
        {
            candidates.Add(Path.Combine(dir, "scrcpy.exe"));
        }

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
                // 非法路径直接跳过
            }
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var exe = Path.Combine(dir.Trim(), "scrcpy.exe");
                if (File.Exists(exe))
                {
                    return exe;
                }
            }
            catch
            {
                // 忽略
            }
        }

        error ??= "未找到 scrcpy.exe。请把 scrcpy 解压到程序目录的 tools\\scrcpy，"
                + "或在本页把「scrcpy 目录」指向解压后的文件夹。";
        return null;
    }

    private static IEnumerable<string> CandidateDirs()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "tools", "scrcpy");
        yield return Path.Combine(AppContext.BaseDirectory, "tools");
        yield return Path.Combine(Environment.CurrentDirectory, "tools", "scrcpy");
        yield return Path.Combine(Environment.CurrentDirectory, "tools");
        yield return Path.Combine(AppPaths.Root, "tools", "scrcpy");

        foreach (var env in new[]
                 {
                     Environment.GetEnvironmentVariable("SCRCPY_PATH"),
                     Environment.GetEnvironmentVariable("SCRCPY_HOME"),
                 })
        {
            var value = NormalizeConfigured(env);
            if (value is null)
            {
                continue;
            }

            yield return Path.GetDirectoryName(value) ?? value;
        }
    }

    /// <summary>用户填的路径可能是目录、也可能是 scrcpy.exe 本身；统一成 exe 候选。</summary>
    private static string? NormalizeConfigured(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().Trim('"');
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return Path.Combine(trimmed, "scrcpy.exe");
    }

    /// <summary>找 adb.exe：优先 scrcpy 目录自带的那一份，其次程序目录，最后 PATH。</summary>
    private static string? LocateAdb(string? scrcpyDirectory)
    {
        var candidates = new List<string>();

        if (!string.IsNullOrWhiteSpace(scrcpyDirectory))
        {
            candidates.Add(Path.Combine(scrcpyDirectory!, "adb.exe"));
        }

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "tools", "adb", "adb.exe"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "tools", "adb.exe"));
        candidates.Add(Path.Combine(AppPaths.Root, "tools", "adb.exe"));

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

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var exe = Path.Combine(dir.Trim(), "adb.exe");
                if (File.Exists(exe))
                {
                    return exe;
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
