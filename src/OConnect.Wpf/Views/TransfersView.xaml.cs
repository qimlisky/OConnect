using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OConnect.Core.Infrastructure;
using OConnect.Core.Models;
using OConnect.Wpf.Hosting;

namespace OConnect.Wpf.Views;

/// <summary>传输任务页。数据 = Core 的 TransferManager.Tasks，按钮直接调它的 Pause/Resume/Retry/Cancel。</summary>
public partial class TransfersView : UserControl, INotifyPropertyChanged
{
    private readonly AppHost _host = AppHost.Current;
    private Point _dragStart;
    private TransferTask? _dragCandidate;

    public TransfersView()
    {
        InitializeComponent();
        DataContext = this;

        Items.CollectionChanged += OnItemsChanged;
        foreach (var task in Items)
        {
            task.PropertyChanged += OnTaskPropertyChanged;
        }

        ClearFinishedCommand = new RelayCommand(() =>
        {
            _host.Transfers.ClearFinished();
            NotifySummary();
        });

        OpenDownloadCommand = new RelayCommand(OpenDownload);
        PauseCommand = new RelayCommand(p => Act(p, id => _host.Transfers.Pause(id)));
        ResumeCommand = new RelayCommand(p => Act(p, id => _host.Transfers.Resume(id)));
        RetryCommand = new RelayCommand(p => Act(p, id => _host.Transfers.Retry(id)));
        // 和原版一致：未结束的走 Cancel，已完成/失败/取消的按钮写「删除」，直接 Remove。
        CancelCommand = new RelayCommand(p =>
        {
            if (p is not TransferTask task)
            {
                return;
            }

            if (task.IsFinished)
            {
                _host.Transfers.Remove(task.Id);
            }
            else
            {
                Act(p, id => _host.Transfers.Cancel(id));
            }

            NotifySummary();
        });
        RevealCommand = new RelayCommand(Reveal);
    }

    public ObservableCollection<TransferTask> Items => _host.Transfers.Tasks;

    public string DownloadFolder => _host.Settings.Current.DownloadFolder;

    public string SummaryText
    {
        get
        {
            if (Items.Count == 0)
            {
                return "还没有传输任务";
            }

            var running = Items.Count(t => t.State == TransferState.Running);
            var queued = Items.Count(t => t.State == TransferState.Queued);
            var done = Items.Count(t => t.State == TransferState.Completed);
            var failed = Items.Count(t => t.State == TransferState.Failed);
            return $"{Items.Count} 个任务 · 进行中 {running} · 排队 {queued} · 完成 {done} · 失败 {failed}";
        }
    }

    public string StatusText => SummaryText;

    public RelayCommand ClearFinishedCommand { get; }

    public RelayCommand OpenDownloadCommand { get; }

    public RelayCommand PauseCommand { get; }

    public RelayCommand ResumeCommand { get; }

    public RelayCommand RetryCommand { get; }

    public RelayCommand CancelCommand { get; }

    public RelayCommand RevealCommand { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (TransferTask task in e.OldItems)
            {
                task.PropertyChanged -= OnTaskPropertyChanged;
            }
        }

        if (e.NewItems is not null)
        {
            foreach (TransferTask task in e.NewItems)
            {
                task.PropertyChanged += OnTaskPropertyChanged;
            }
        }

        NotifySummary();
    }

    private void OnTaskPropertyChanged(object? sender, PropertyChangedEventArgs e) => NotifySummary();

    private void NotifySummary()
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(StatusText));
    }

    private void Act(object? parameter, Action<string> action)
    {
        if (parameter is not TransferTask task)
        {
            return;
        }

        try
        {
            action(task.Id);
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Transfer", ex, $"操作任务 {LogSensitive.Text(task.FileName)} 失败");
        }
    }

    /// <summary>
    /// 从传输列表把「已下载完成、本机有完整副本」的文件拖到资源管理器。
    /// 和 WinUI 的拖出一致：只拖本地已有文件，不触发新的下载；按钮上的按下不参与。
    /// </summary>
    private void OnTaskListMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragCandidate = null;

        if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is not null)
        {
            return;
        }

        var task = FindDataContext<TransferTask>(e.OriginalSource as DependencyObject);
        if (task is null
            || task.State != TransferState.Completed
            || string.IsNullOrWhiteSpace(task.LocalPath)
            || !File.Exists(task.LocalPath))
        {
            return;
        }

        _dragStart = e.GetPosition(this);
        _dragCandidate = task;
    }

    private void OnTaskListMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragCandidate is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var offset = e.GetPosition(this) - _dragStart;
        if (Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var task = _dragCandidate;
        _dragCandidate = null;
        if (string.IsNullOrWhiteSpace(task.LocalPath) || !File.Exists(task.LocalPath))
        {
            return;
        }

        try
        {
            var data = new DataObject(DataFormats.FileDrop, new[] { task.LocalPath });
            DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Transfer", ex, $"拖出文件失败：{LogSensitive.Text(task.FileName)}");
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }

    private static T? FindDataContext<T>(DependencyObject? current) where T : class
    {
        while (current is not null)
        {
            if (current is FrameworkElement { DataContext: T match })
            {
                return match;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }

    private void OpenDownload()
    {
        try
        {
            var folder = _host.Settings.Current.DownloadFolder;
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Transfer", ex, "打开下载目录失败");
        }
    }

    private void Reveal(object? parameter)
    {
        if (parameter is not TransferTask task || string.IsNullOrWhiteSpace(task.LocalPath))
        {
            return;
        }

        try
        {
            if (File.Exists(task.LocalPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{task.LocalPath}\"")
                {
                    UseShellExecute = true
                });
            }
            else
            {
                OpenDownload();
            }
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Transfer", ex, "定位文件失败");
        }
    }
}
