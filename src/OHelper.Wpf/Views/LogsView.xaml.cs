using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using OHelper.Core.Infrastructure;
using OHelper.Wpf.Hosting;
using OHelper.Wpf.Shell;

namespace OHelper.Wpf.Views;

/// <summary>
/// 日志页。数据来自 <see cref="LogService"/>，但**不**直接绑它的集合：
/// 日志可能一秒几十上百条，每条都改一次 UI 集合会把消息队列刷满（原版 LogPage 头注释里有同样的结论）。
/// 这里沿用原版的节奏：后台回调只进无锁队列，UI 线程每 200ms 批量取最多 300 条，
/// 表格用虚拟化 ListBox，最多留 1000 行。
/// </summary>
public partial class LogsView : UserControl, INotifyPropertyChanged
{
    private const int MaxRows = 1000;
    private const int FlushIntervalMs = 200;
    private const int MaxDrainPerTick = 300;

    private readonly LogService _log = AppHost.Current.Log;
    private readonly ConcurrentQueue<LogEntry> _pending = new();
    private readonly List<LogEntry> _all = new();
    private readonly DispatcherTimer _timer;
    private IDisposable? _subscription;

    private LogLevel _minimum = LogLevel.Warn;    // 与 XAML 默认选中「告警以上」保持一致；切「全部」即关掉这层过滤
    private bool _programOnly;   // 原版默认不过滤：开关关闭，显示全部级别
    private bool _ready;

    public LogsView()
    {
        InitializeComponent();
        DataContext = this;

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(FlushIntervalMs)
        };
        _timer.Tick += (_, _) => Flush();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>筛选之后真正显示的集合（虚拟化列表直接绑它）。</summary>
    public ObservableCollection<LogEntry> Rows { get; } = new();

    public string LogPathText => _log.LogFilePath is { Length: > 0 } path
        ? $"文件：{path}"
        : "仅内存（日志目录不可写）";

    public string CountText => $"{_all.Count} 条（最多保留 {MaxRows} 条）";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 开关和下拉框状态对齐：XAML 初始化时 SelectionChanged 早于 _ready，会被忽略，
        // 这里按界面当前选中项重新同步一次，避免显示「告警以上」却按 Error 过滤。
        _programOnly = OnlyProgram.IsChecked == true;
        _minimum = LevelFromSelection(LevelFilter.SelectedIndex);

        if (!_ready)
        {
            _ready = true;
            // 首次打开日志页也要把启动以来内存里的日志补进来；否则在页面打开前已有日志时
            // 列表会一直显示 0 条，直到下一条新日志产生。
            foreach (var entry in _log.Snapshot(MaxRows))
            {
                _all.Add(entry);
            }
        }
        else
        {
            // 离开日志页期间产生的行没人取（订阅已释放），回来时用快照补齐；
            // 快照里的 LogEntry 与环形队列是同一批引用，按时间戳去重即可。
            var last = _all.Count > 0 ? _all[^1].Timestamp : DateTimeOffset.MinValue;
            foreach (var entry in _log.Snapshot(MaxRows))
            {
                if (entry.Timestamp > last)
                {
                    _all.Add(entry);
                }
            }

            if (_all.Count > MaxRows)
            {
                _all.RemoveRange(0, _all.Count - MaxRows);
            }
        }

        RebuildRows();
        _subscription ??= _log.Subscribe(entry => _pending.Enqueue(entry));
        _timer.Start();
        OnPropertyChanged(nameof(LogPathText));
        ScrollToEnd();
    }

    private static LogLevel LevelFromSelection(int selectedIndex) => selectedIndex switch
    {
        0 => LogLevel.Debug,
        2 => LogLevel.Warn,
        3 => LogLevel.Error,
        _ => LogLevel.Info,
    };

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        _subscription?.Dispose();
        _subscription = null;
    }

    /// <summary>
    /// 主窗口收起、页面实例被丢弃前调用：停表、退订、清掉这一页攒下的日志行，
    /// 不然 500 条 LogEntry 和整棵虚拟化列表会跟着页面一起挂在内存里。
    /// </summary>
    public void DetachHost()
    {
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        OnUnloaded(this, new RoutedEventArgs());
        _all.Clear();
        Rows.Clear();
        while (_pending.TryDequeue(out _))
        {
        }
    }

    private void Flush()
    {
        var added = 0;
        var changed = false;

        while (added < MaxDrainPerTick && _pending.TryDequeue(out var entry))
        {
            added++;
            _all.Add(entry);

            if (Matches(entry))
            {
                Rows.Add(entry);
                changed = true;
            }
        }

        if (_all.Count > MaxRows)
        {
            var overflow = _all.Count - MaxRows;
            var dropped = _all.Take(overflow).ToList();
            _all.RemoveRange(0, overflow);

            foreach (var entry in dropped)
            {
                Rows.Remove(entry);
            }

            changed = true;
        }

        if (added == 0 && !changed)
        {
            return;
        }

        OnPropertyChanged(nameof(CountText));

        if (changed && AutoScroll.IsChecked == true)
        {
            ScrollToEnd();
        }
    }

    private void RebuildRows()
    {
        Rows.Clear();
        foreach (var entry in _all.Where(Matches))
        {
            Rows.Add(entry);
        }

        OnPropertyChanged(nameof(CountText));
    }

    private bool Matches(LogEntry entry)
    {
        if (entry.Level < _minimum)
        {
            return false;
        }

        if (_programOnly)
        {
            return string.Equals(entry.Category, "Health", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(entry.Category, "Crash", StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private void ScrollToEnd()
    {
        if (Rows.Count == 0)
        {
            return;
        }

        // 只滚到可视区最后一行；每 200ms 一次，比逐条 ScrollIntoView 便宜得多
        LogList.ScrollIntoView(Rows[^1]);
    }

    private void OnLevelFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        _minimum = LevelFromSelection(LevelFilter.SelectedIndex);

        RebuildRows();
        if (AutoScroll.IsChecked == true)
        {
            ScrollToEnd();
        }
    }

    private void OnOnlyProgramChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        _programOnly = OnlyProgram.IsChecked == true;
        RebuildRows();
        ScrollToEnd();
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = string.Join(Environment.NewLine, Rows.Select(entry => entry.Line));
            Clipboard.SetText(text);
            _log.Info("Logs", $"已复制 {Rows.Count} 行日志");
        }
        catch (Exception ex)
        {
            _log.Exception("Logs", ex, "复制日志失败");
        }
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        _all.Clear();
        Rows.Clear();
        OnPropertyChanged(nameof(CountText));
    }

    private void OnOpenFile(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_log.LogFilePath is { Length: > 0 } path && File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo(AppPaths.LogDirectory) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            _log.Exception("Logs", ex, "打开日志文件失败");
        }
    }

    private void OnOpenLogSettings(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is ShellWindow shell)
        {
            shell.NavigateToDataLogSettings();
        }
    }

    private void OnExport(object sender, RoutedEventArgs e)
    {
        try
        {
            var target = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                $"OHelper-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip");

            using (var zip = ZipFile.Open(target, ZipArchiveMode.Create))
            {
                var logEntry = zip.CreateEntry("logs/ohelper.log", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(logEntry.Open()))
                {
                    foreach (var entry in _all)
                    {
                        writer.WriteLine(entry.Line);
                    }
                }

                void AddFile(string path, string name)
                {
                    if (File.Exists(path))
                    {
                        zip.CreateEntryFromFile(path, name, CompressionLevel.Optimal);
                    }
                }

                AddFile(AppPaths.SettingsFile, "config/settings.json");
                AddFile(AppPaths.DevicesFile, "config/devices.json");
                AddFile(AppPaths.NotificationFile, "config/notifications.json");
                AddFile(Path.Combine(AppPaths.ConfigDirectory, "notice-apps.json"), "config/notice-apps.json");

                var envEntry = zip.CreateEntry("environment.txt", CompressionLevel.Optimal);
                using var envWriter = new StreamWriter(envEntry.Open());
                envWriter.WriteLine($"OHelper {_log.Version}");
                envWriter.WriteLine($"Runtime {Environment.Version}");
                envWriter.WriteLine($"OS {Environment.OSVersion}");
                envWriter.WriteLine($"64-bit {Environment.Is64BitProcess}");
                envWriter.WriteLine($"Portable {AppPaths.IsPortable}");
                envWriter.WriteLine($"Data root {AppPaths.Root}");
                envWriter.WriteLine($"Exported {DateTimeOffset.Now:O}");
            }

            _log.Info("Logs", $"诊断包已导出：{target}");
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Exception("Logs", ex, "导出诊断失败");
        }
    }
}
