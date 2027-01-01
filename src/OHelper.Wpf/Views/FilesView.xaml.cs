using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using OHelper.Core.Infrastructure;
using OHelper.Core.Media;
using OHelper.Core.Models;
using OHelper.Core.Transfer;
using OHelper.Wpf.Hosting;

namespace OHelper.Wpf.Views;

/// <summary>
/// 文件页。对照 WinUI 的 FilesPage：一级菜单来自手机 <c>file.root</c>，
/// 目录浏览走 <c>file.path.list</c> / <c>file.category.query</c> / <c>album.set</c>，
/// 写操作走 <c>file.operate</c>；上传下载交给 <see cref="TransferManager"/> 的官方处理器。
/// </summary>
public partial class FilesView : UserControl, INotifyPropertyChanged
{
    private readonly AppHost _host = AppHost.Current;
    private readonly BulkObservableCollection<RemoteEntry> _entries = new();
    private readonly ObservableCollection<FileCrumb> _crumbs = new();

    /// <summary>列表的默认视图：排序（CustomSort）与过滤（Filter）都挂在它上面。</summary>
    private readonly ListCollectionView _view;

    /// <summary>当前选中的条目（多选时为全部；单条写操作取 <see cref="SelectedEntry"/>）。</summary>
    private readonly List<RemoteEntry> _selectedEntries = new();

    /// <summary>目录分页：一页 200 条；超过 5000 条不自动补完，留给「继续加载」。</summary>
    private const int PageSize = 200;

    /// <summary>补页并发度：手机侧按 sessionId 配对，多页并行不会串号（#423）。</summary>
    private const int PageBatchSize = 3;

    /// <summary>目录缓存容量（#423）。</summary>
    private const int PathCacheLimit = 8;

    private const int AutoLoadLimit = 5000;

    private readonly Dictionary<string, List<RemoteEntry>> _pathCache = new(StringComparer.Ordinal);
    private readonly List<string> _pathCacheOrder = new();

    /// <summary>用户是否亲手点过左栏菜单（点过就不再自动打开「目录」，避免 file.root 回来把人顶走）。</summary>
    private bool _userPickedMenu;

    /// <summary>手机的一级菜单（<c>file.root</c>）是否已经成功拿到过一次。</summary>
    private bool _phoneMenuLoaded;

    /// <summary>一级菜单加载是否正在跑（单飞锁，见 <see cref="LoadRootsAsync"/>）。</summary>
    private bool _rootsLoading;

    /// <summary>
    /// 左栏是否正在向手机要一级菜单（仅在手机菜单还没拿到时为 true）：
    /// 绑定左栏底部那行「正在获取手机分类…」小提示（#452）。
    /// </summary>
    public bool IsMenuLoading => _rootsLoading && !_phoneMenuLoaded;

    /// <summary>菜单代次：只有新一次一级菜单加载才会 +1；点文件夹不影响它（#444）。</summary>
    private int _menuEpoch;

    /// <summary>左栏按下的是哪一项、按下时是否已选中（见构造函数的 PreviewMouseUp）。</summary>
    private RemoteMenuEntry? _menuDownEntry;
    private bool _menuDownWasSelected;

    /// <summary>页面 Loaded 的时间点：用来量「进页面 → 左栏菜单落地」的总耗时（#447）。</summary>
    private long _pageLoadedTicks = Environment.TickCount64;

    /// <summary>用户最近一次「点目录/点菜单/双击文件夹/返回上级/刷新」的时间点，用于量点击→发请求的空转（#444）。</summary>
    private long _lastClickTicks = Environment.TickCount64;

    /// <summary>本轮请求是否由用户点击触发（决定 files-click 要不要记）。</summary>
    private bool _clickPending;

    private int _totalCount;
    private int _nextPageNo = 2;
    private int _remaining;
    private bool _loadingMore;

    private FileSortKey _sortKey = FileSortKey.Name;
    private bool _sortDesc;
    private string _filterText = string.Empty;
    private string _summaryText = string.Empty;
    private bool _showDetails;

    private DeviceInfo? _selectedDevice;
    private RemoteEntry? _selectedEntry;
    private string _currentPath = string.Empty;
    private string _rootPath = FileApiClient.PhoneStorageRoot;

    /// <summary>当前打开的是哪个分类（图片/下载/…）。为空表示在「目录」树里或在一级菜单上。</summary>
    private string? _activeCategoryName;

    /// <summary>当前分类是否就是手机回收站（决定删除走可恢复移入还是带 recycleId 的彻底删除）。</summary>
    private bool _activeIsRecycleBin;

    /// <summary>是不是在一级菜单列表上（还没进任何分类或目录）。</summary>
    private bool _atRootMenu = true;
    private string _editName = string.Empty;
    private string _statusText = "选择一台设备以浏览它的共享目录";
    private string _deviceHint = string.Empty;

    /// <summary>拖拽悬停提示（占用 DeviceHint 那一行），以及它盖住的原文，松手/离开时还原。</summary>
    private string _dropHint = string.Empty;
    private string _dropHintRestore = string.Empty;

    /// <summary>上传完成后重列的代次：多文件连着完成时只让最后一次生效。</summary>
    private int _uploadRefreshGeneration;

    /// <summary>当前被描成「拖拽落点」的那一行；离开/松手/滚动时必须清掉，否则会留在错的行上。</summary>
    private ListViewItem? _dropTargetRow;
    private bool _isBusy;
    private bool _suppressMenuOpen;
    private bool _reloadingDevices;
    private bool _reloadPending;

    /// <summary>
    /// 目录读取代数。快速连点两个文件夹时，先发的请求可能后回；
    /// 只认最后一次，丢掉过期结果，避免画面被旧目录覆盖。
    /// </summary>
    private int _loadGeneration;

    private readonly HashSet<string> _openWhenDone = new(StringComparer.Ordinal);

    public FilesView()
    {
        InitializeComponent();
        DataContext = this;

        // 列宽/类型列显隐从设置恢复（表头拖拽与右键勾选会写回）。
        var cols = _host.Settings.Current;
        _sizeWidth = LoadWidth(cols.FilesSizeColumnWidth, SizeColMin, SizeColMax, 100);
        _typeWidth = LoadWidth(cols.FilesTypeColumnWidth, TypeColMin, TypeColMax, 90);
        _timeWidth = LoadWidth(cols.FilesTimeColumnWidth, TimeColMin, TimeColMax, 120);
        _showTypeColumn = cols.FilesShowTypeColumn;

        // 排序 + 过滤挂在默认视图上：ItemsSource 绑的还是 Entries，界面不用改。
        _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_entries);
        _view.CustomSort = new EntrySortComparer(this);
        _view.Filter = FilterEntry;
        UpdateSortGlyphs();
        RebuildCrumbs();
        UpdateSummary();

        OpenSharedCommand = new RelayCommand(() => OpenFolder(_host.Settings.Current.SharedFolder, "共享目录"));
        OpenDownloadCommand = new RelayCommand(() => OpenFolder(_host.Settings.Current.DownloadFolder, "下载目录"));

        // [!] 主窗口收起时会丢掉页面实例（用户要求主窗口不缓存），
        // 这里必须能退订：否则 AppHost 会一直攥着这个页面，页面也永远收不掉。
        // 只由 ShellWindow 丢弃页面时调 DetachHost()；切分区不调，订阅要留着继续更新。
        _host.Devices.Changed += OnHostDevicesChanged;
        _host.Transfers.Tasks.CollectionChanged += OnHostTasksChanged;
        _host.Transfers.TaskCompleted += OnHostTaskCompleted;

        // 页面先打开、手机后连上（或反过来）都很常见。DataBus 的文件通道一就绪就自动拉一次，
        // 别再让用户对着「还没建立 DataBus 会话」自己点刷新（2026-12-15 现场）。
        _host.DataBus.FileChannelReady += OnFileChannelReady;
        _host.DataBus.PeerStateChanged += OnFileChannelPeerStateChanged;

        // 滚动会回收/复用行容器：拖拽落点标记留在旧容器上就会描错行，滚一下就清掉。
        EntryList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnEntryListScrollChanged));
        EntryList.SizeChanged += (_, _) => SyncHeaderInset();

        // 左栏点「已经选中」的那一项不会有 SelectionChanged（默认就选着「目录」），
        // 点它等于什么都没发生 —— 用户会觉得「点了没反应、要等」（#444）。
        // 这里记住按下时它是不是已经选中，是就在抬起时补一次打开。
        MenuList.PreviewMouseLeftButtonDown += (_, e) =>
        {
            var hit = ItemsControl.ContainerFromElement(MenuList, e.OriginalSource as DependencyObject) as ListViewItem;
            _menuDownEntry = hit?.DataContext as RemoteMenuEntry;
            _menuDownWasSelected = _menuDownEntry is not null && ReferenceEquals(MenuList.SelectedItem, _menuDownEntry);
        };
        MenuList.PreviewMouseLeftButtonUp += (_, e) =>
        {
            var hit = ItemsControl.ContainerFromElement(MenuList, e.OriginalSource as DependencyObject) as ListViewItem;
            var entry = hit?.DataContext as RemoteMenuEntry;
            if (entry is null || !ReferenceEquals(entry, _menuDownEntry) || !_menuDownWasSelected)
            {
                return;
            }

            _menuDownEntry = null;
            _menuDownWasSelected = false;
            _userPickedMenu = true;
            _lastClickTicks = Environment.TickCount64;
        _clickPending = true;
            _ = OpenMenuAsync(entry);
        };
        Loaded += (_, _) =>
        {
            _pageLoadedTicks = Environment.TickCount64;
            Dispatcher.BeginInvoke(new Action(SyncHeaderInset), System.Windows.Threading.DispatcherPriority.Loaded);

            // 页面打开时通道可能还没就绪（`HasSession == false` 会直接返回），而
            // FileChannelReady 只在「通道刚就绪」那一刻发一次 —— 如果它就绪在页面创建之前，
            // 我们就永远收不到那次事件，手机的分类也就永远不来。
            // 这里加一条轻量补读：2s 一次，拿到菜单就停，最多 10 次（#442/#443）。
            StartMenuRetryLoop();
        };
        Unloaded += (_, _) => StopMenuRetryLoop();

        ReloadDevices();
    }

    private void OnEntryListScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 滚动条出现/消失会改变列表视口宽度，表头要同步留出右侧滚动条槽，否则列对不齐（#415）。
        if (e.ViewportWidthChange != 0)
        {
            SyncHeaderInset();
        }

        if (e.VerticalChange != 0 || e.HorizontalChange != 0)
        {
            ClearDropTarget();
        }
    }

    /// <summary>页面实例被丢弃前调用：退掉对宿主的订阅，让这个页面能被 GC。</summary>
    public void DetachHost()
    {
        _host.Devices.Changed -= OnHostDevicesChanged;
        _host.Transfers.Tasks.CollectionChanged -= OnHostTasksChanged;
        _host.Transfers.TaskCompleted -= OnHostTaskCompleted;
        _host.DataBus.FileChannelReady -= OnFileChannelReady;
        _host.DataBus.PeerStateChanged -= OnFileChannelPeerStateChanged;
        EntryList.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnEntryListScrollChanged));
        ClearDropTarget();
        StopMenuRetryLoop();
    }

    /// <summary>DataBus 文件通道就绪（服务注册完成）：页面还是空的就自动拉一级菜单。</summary>
    private void OnFileChannelReady(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(RetryIfNeverLoaded));

    /// <summary>
    /// 补读定时器：2s 一次，拿到手机菜单（<see cref="_phoneMenuLoaded"/>）就停，最多 10 次。
    /// 只在「页面已打开但菜单还没拿到」时工作，正常情况第一次 tick 就会自己停掉。
    /// </summary>
    private void StartMenuRetryLoop()
    {
        if (_menuRetryTimer is null)
        {
            _menuRetryTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(2000),
            };
            _menuRetryTimer.Tick += (_, _) =>
            {
                if (_phoneMenuLoaded || _menuRetryTicks >= 10)
                {
                    StopMenuRetryLoop();
                    return;
                }

                _menuRetryTicks++;
                RetryIfNeverLoaded();
            };
        }

        _menuRetryTicks = 0;
        _menuRetryTimer.Start();
    }

    private void StopMenuRetryLoop() => _menuRetryTimer?.Stop();

    private System.Windows.Threading.DispatcherTimer? _menuRetryTimer;
    private int _menuRetryTicks;

    private void OnFileChannelPeerStateChanged(object? sender, string message) =>
        Dispatcher.BeginInvoke(new Action(RetryIfNeverLoaded));

    private void RetryIfNeverLoaded()
    {
        // 只补「一次都没读成功」的情况：已经读出来的页面不做二次刷新，免得把用户
        // 正翻着的目录和选中态冲掉。
        //
        // [!] 判据必须是 `_phoneMenuLoaded`，不能再用 `MenuItems.Count > 0`：
        //   左栏那四项（图片/下载文件夹/目录/回收站）现在是**本地骨架**、一进页面就有，
        //   用它当判据会让「通道就绪」的补读永远被挡掉 —— 手机的分类于是永远不出现
        //   （2026-12-15 用户现场：左栏只有四项，回收站后面什么都没有）。
        if (_rootsLoading || IsBusy || _phoneMenuLoaded || Devices.Count == 0)
        {
            return;
        }

        if (!_host.FileApi.HasSession)
        {
            return;
        }

        // 补读只动左栏：右栏正在看的目录不受影响（#443/#445）。
        _ = LoadMenuOnlyAsync();
    }

    private void OnHostDevicesChanged(object? sender, EventArgs e) => ScheduleReloadDevices();

    private void OnHostTasksChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            OnPropertyChanged(nameof(Transfers));
            OnPropertyChanged(nameof(HasTransfers));
        });

    private void OnHostTaskCompleted(object? sender, TransferTask task) =>
        Dispatcher.BeginInvoke(() =>
        {
            OnDownloadCompletedOpen(task);
            _ = OnUploadCompletedRefreshAsync(task);
        });

    /// <summary>
    /// 上传完成且目标就是当前目录时，重新列一次——否则文件看不见，用户会以为没传上去
    /// （AppHost 在手机侧还会把文件从「Download/OPPO 互联」搬到当前目录，需要等一下）。
    /// 列完再看一眼：如果名字没出现，就明说可能没搬成功，别让人对着旧列表猜。
    /// </summary>
    private async Task OnUploadCompletedRefreshAsync(TransferTask task)
    {
        if (task.Direction != TransferDirection.Upload || task.State != TransferState.Completed)
        {
            return;
        }

        var remoteDir = (System.IO.Path.GetDirectoryName(task.RemotePath) ?? string.Empty).Replace('\\', '/');
        var here = (string.IsNullOrEmpty(_currentPath) ? _rootPath : _currentPath).Replace('\\', '/').TrimEnd('/');
        if (!string.Equals(remoteDir.TrimEnd('/'), here, StringComparison.Ordinal)
            || IsBusy
            || string.IsNullOrEmpty(_currentPath))
        {
            return;
        }

        try
        {
            // 一次拖/选多个文件会连着完成多次，用代次只让最后一次真的去重列，免得列表抖个不停。
            var gen = ++_uploadRefreshGeneration;

            // 手机侧「落盘 + 搬到目标目录」是两跳，给它一点时间；等不及就再晚一拍重列。
            await Task.Delay(900);
            if (IsBusy || gen != _uploadRefreshGeneration)
            {
                return;
            }

            await LoadPathAsync(_currentPath);

            var stem = System.IO.Path.GetFileNameWithoutExtension(task.FileName);
            var landed = _entries.Any(e =>
                !e.IsDirectory &&
                (string.Equals(e.Name, task.FileName, StringComparison.OrdinalIgnoreCase)
                 || System.IO.Path.GetFileNameWithoutExtension(e.Name)
                     .StartsWith(stem, StringComparison.OrdinalIgnoreCase)));

            if (!landed)
            {
                await Task.Delay(1200);
                if (!IsBusy)
                {
                    await LoadPathAsync(_currentPath);
                    landed = _entries.Any(e =>
                        string.Equals(e.Name, task.FileName, StringComparison.OrdinalIgnoreCase));
                }
            }

            if (!landed)
            {
                SetDeviceHint($"「{task.FileName}」传上去了，但这个目录里没找到——可能还在手机的「Download/OPPO 互联」，可以点刷新再看看。");
            }
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Files", ex, "上传完成后刷新目录失败");
        }
    }

    // ── 绑定 ────────────────────────────────────────────────────────────

    /// <summary>当前排序列（供比较器读取）。</summary>
    internal FileSortKey SortKey => _sortKey;

    /// <summary>是否降序（供比较器读取）。</summary>
    internal bool SortDescending => _sortDesc;

    public ObservableCollection<DeviceInfo> Devices { get; } = new();

    public ObservableCollection<RemoteMenuEntry> MenuItems { get; } = new();

    public ObservableCollection<RemoteEntry> Entries => _entries;

    /// <summary>路径面包屑；分类页只有一段（分类名），目录页按层拆开。</summary>
    public ObservableCollection<FileCrumb> Crumbs => _crumbs;

    /// <summary>当前目录的即时过滤文本（只匹配文件名，不做全盘索引）。</summary>
    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value ?? string.Empty))
            {
                ApplyFilter();
            }
        }
    }

    /// <summary>状态栏右侧：条目数 / 文件合计大小 / 已选数量。</summary>
    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    /// <summary>右侧详情面板是否展开。默认收起：进来不点「详情」就不占位置，只有本次会话记状态。</summary>
    public bool ShowDetails
    {
        get => _showDetails;
        set
        {
            if (SetProperty(ref _showDetails, value))
            {
                OnPropertyChanged(nameof(DetailToggleText));
            }
        }
    }

    /// <summary>工具带上那个按钮的字：开着就写「收起详情」，一眼知道点下去会发生什么。</summary>
    public string DetailToggleText => _showDetails ? "收起详情" : "详情";

    public bool DetailIsFolder => SelectedEntry is { IsDirectory: true } or { IsBucket: true };

    public bool DetailIsFile => SelectedEntry is { IsDirectory: false, IsBucket: false };

    public string DetailName => SelectedEntry?.Name ?? string.Empty;

    /// <summary>详情面板里的大图标：走文件类型图标（文件夹用字形，不加载图片）。</summary>
    public string DetailIconKey => SelectedEntry?.IconKey ?? string.Empty;

    public string DetailMetaLine => SelectedEntry switch
    {
        null => "选中一项查看详情",
        { IsBucket: true } bucket => $"相册 · {bucket.Count} 项",
        { IsDirectory: true } => "文件夹",
        { } entry => (string.IsNullOrEmpty(entry.FileFormat) ? "文件" : entry.FileFormat)
                     + " · " + TransferTask.FormatSize(entry.Size),
    };

    public string DetailTimeLine => SelectedEntry is { } entry ? "修改　" + entry.ModifiedText : string.Empty;

    public string DetailPathText => SelectedEntry?.RelativePath ?? string.Empty;

    public ObservableCollection<TransferTask> Transfers => _host.Transfers.Tasks;

    public bool HasTransfers => Transfers.Count > 0;

    public DeviceInfo? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (ReferenceEquals(_selectedDevice, value))
            {
                return;
            }

            // 设备发现每 20 秒刷新一次，DeviceInfo 可能换成新对象但 Id 没变。
            // 只按 Id 判断是不是同一台手机，避免同一次刷新又把目录读一遍。
            var sameDevice = string.Equals(_selectedDevice?.Id, value?.Id, StringComparison.Ordinal);
            _selectedDevice = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DeviceStateText));
            OnPropertyChanged(nameof(HasDevice));

            // ReloadDevices 清空/重填列表时 WPF 会短暂把 SelectedItem 置空，
            // 这个过渡态不能触发网络请求。
            if (!sameDevice && !_reloadingDevices)
            {
                _ = LoadRootsAsync();
            }
        }
    }

    public RemoteEntry? SelectedEntry
    {
        get => _selectedEntry;
        set
        {
            if (!SetProperty(ref _selectedEntry, value))
            {
                return;
            }

            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(CanDownload));
            OnPropertyChanged(nameof(DetailIsFolder));
            OnPropertyChanged(nameof(DetailIsFile));
            OnPropertyChanged(nameof(DetailName));
            OnPropertyChanged(nameof(DetailIconKey));
            OnPropertyChanged(nameof(DetailMetaLine));
            OnPropertyChanged(nameof(DetailTimeLine));
            OnPropertyChanged(nameof(DetailPathText));
            if (value is not null)
            {
                EditName = value.Name;
            }
        }
    }

    public string EditName
    {
        get => _editName;
        set => SetProperty(ref _editName, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(HasDevice));
                UpdateEmpty();
            }
        }
    }

    public bool HasDevice => SelectedDevice is not null && !IsBusy;

    public bool HasSelection => _selectedEntries.Count > 0;

    /// <summary>选中超过一项时，列表底部浮出批量操作条。</summary>
    public bool HasBatchSelection => _selectedEntries.Count > 1;

    /// <summary>批量条上的摘要：「已选 3 项 · 共 456 MB」。</summary>
    public string BatchText
    {
        get
        {
            long total = 0;
            foreach (var entry in _selectedEntries)
            {
                if (!entry.IsDirectory && !entry.IsBucket)
                {
                    total += entry.Size;
                }
            }

            return $"已选 {_selectedEntries.Count} 项 · 共 {TransferTask.FormatSize(total)}";
        }
    }

    public bool CanDownload => HasDevice && _selectedEntries.Any(e => !e.IsDirectory && !e.IsBucket);

    /// <summary>还有没取回的条目（超大目录不自动补完）。</summary>
    public bool HasMoreEntries => _remaining > 0;

    public bool CanLoadMore => HasMoreEntries && !_loadingMore;

    public string MoreText => _loadingMore
        ? "正在加载…"
        : $"继续加载（还有 {_remaining} 项）";

    public bool CanGoUp => !string.IsNullOrEmpty(_currentPath) &&
                           !string.Equals(_currentPath, _rootPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 顶栏「返回上级」是否显示。只有在**真有上一级**时才出现：
    /// 分类（图片/下载/…）→ 上一级是「目录」根；目录树的子目录 → 上一级是父目录；
    /// 而「手机存储」本身就是树顶，再往上是左侧一级菜单（一直看得见），所以那里干脆不显示，
    /// 免得点了一点反应都没有（2026-12-15 用户现场）。
    /// </summary>
    public bool CanReturnToRoot => !_atRootMenu &&
                                   (CanGoUp || !string.IsNullOrEmpty(_activeCategoryName));

    public string DeviceStateText
    {
        get
        {
            if (Devices.Count == 0)
            {
                return "未连接设备";
            }

            var device = SelectedDevice ?? Devices[0];
            return device.IsConnected ? $"已连接 · {device.DisplayName}" : $"上次看到 · {device.DisplayName}";
        }
    }

    public string DeviceHint => _deviceHint;

    /// <summary>
    /// 侧栏底部那行小字。原先直接给字段赋值、不发 PropertyChanged，
    /// 结果提示只在页面重建时才刷新 —— 自动重试成功后还挂着上一次的失败文案（2026-12-15 现场）。
    /// </summary>
    private void SetDeviceHint(string value)
    {
        if (string.Equals(_deviceHint, value, StringComparison.Ordinal))
        {
            return;
        }

        _deviceHint = value;
        OnPropertyChanged(nameof(DeviceHint));
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public RelayCommand OpenSharedCommand { get; }

    public RelayCommand OpenDownloadCommand { get; }

    // ── 一级菜单 ────────────────────────────────────────────────────────

    /// <summary>
    /// 左栏的本地骨架：图片 / 下载文件夹 / 目录 / 回收站。
    ///
    /// <para>这四项**不依赖手机**（原版 UI 的固定排法，「下载文件夹」「目录」本来就是我们
    /// 自己拼的路径），手机 <c>file.root</c> 下发的只是排在后面的分类。
    /// 所以一进页面就能把左栏画好，右栏等约 50ms 的 <c>file.path.list</c> 即可（#439）。</para>
    /// </summary>
    /// <param name="photo">手机下发的「图片」项（有就用它的计数，没有就用本地位）。</param>
    private void BuildBaseMenu(RemoteMenuEntry? photo = null)
    {
        MenuItems.Insert(0, photo ?? new RemoteMenuEntry { Id = 1, Index = "1", Name = "图片", Count = -1 });
        MenuItems.Insert(1, new RemoteMenuEntry
        {
            Index = "sn",
            Name = "下载文件夹",
            FilePath = FileApiClient.PhoneStorageRoot + "/Download",
            Count = -1,
        });
        MenuItems.Insert(2, new RemoteMenuEntry
        {
            Index = "sn",
            Name = "目录",
            FilePath = FileApiClient.PhoneStorageRoot,
            Count = -1,
        });
        MenuItems.Insert(3, new RemoteMenuEntry
        {
            Id = 1001,
            Index = "1001",
            Name = "回收站",
            Count = -1,
        });
    }

    /// <summary>
    /// 单飞壳：同一时刻只允许一份一级菜单加载在跑。
    /// 否则定时补读/通道事件会和他自己重叠 —— 新的一开就把上一代判过期
    /// （<c>generation != _loadGeneration</c>），结果菜单永远落不了地、列表被反复清空重画
    /// （2026-12-15 19:44 现场：1.5s 一轮 files-list → files-roots，左栏一直空白）。
    /// </summary>
    private async Task LoadRootsAsync(bool allowRetry = true, bool keepCurrentView = false)
    {
        if (_rootsLoading)
        {
            // [!] 别整段丢掉：左栏那一份可能正卡在失败重试里（等 1.5s + 8s 超时），
            //   整段丢掉就等于「右栏也一起死等」——用户看到的是空白页 + 4 秒以上没动静（#447）。
            //   右栏空着就自己先把根目录画出来，左栏那份跑完会自己补。
            HealthLog.Warn("files-roots", "单飞挡掉本次一级菜单加载（上一份还在跑）；右栏若空则单独补列表");
            if (_entries.Count == 0 && !IsBusy)
            {
                await LoadPathAsync(_rootPath.Length > 0 ? _rootPath : FileApiClient.PhoneStorageRoot);
            }

            return;
        }

        _rootsLoading = true;
        OnPropertyChanged(nameof(IsMenuLoading));
        try
        {
            await LoadRootsCoreAsync(allowRetry, keepCurrentView);
        }
        finally
        {
            _rootsLoading = false;
            OnPropertyChanged(nameof(IsMenuLoading));
        }
    }

    private async Task LoadRootsCoreAsync(bool allowRetry = true, bool keepCurrentView = false)
    {
        var generation = Interlocked.Increment(ref _loadGeneration);
        var menuEpoch = ++_menuEpoch;

        // 自动补读（keepCurrentView）时**不要**把已经画出来的左栏/右栏清掉：
        // 以前每次补读都 MenuItems.Clear() + 重建骨架，慢一次就闪一次空白（#443）。
        if (!keepCurrentView || MenuItems.Count == 0)
        {
            _suppressMenuOpen = true;
            MenuItems.Clear();
            _entries.Clear();

            // [!] 清屏必须同时把「手机菜单已拿到」也清掉：否则换了设备/重进页面时
            //   `_phoneMenuLoaded` 还是 true，补读（LoadMenuOnlyAsync）和退回一级菜单
            //   （ReturnToRootMenuAsync）都会认为「已经有了」，左栏永远停在那四项骨架（#448）。
            _phoneMenuLoaded = false;
            OnPropertyChanged(nameof(IsMenuLoading));
            ClearSelectionState();
            _currentPath = string.Empty;
            _activeCategoryName = null;
            _activeIsRecycleBin = false;
            _atRootMenu = true;
            RebuildCrumbs();
            OnPropertyChanged(nameof(CanGoUp));
            OnPropertyChanged(nameof(CanReturnToRoot));
            _totalCount = 0;
            _remaining = 0;
            NotifyMoreChanged();

            // 左栏这四项（图片 / 下载文件夹 / 目录 / 回收站）**不需要手机**：原版 UI 就是这个排法，
            // 是我们自己在本地补的，手机下发的只是排在后面的分类。
            // 所以进来先把骨架铺上，右栏的列表 50ms 就回来，不必陪着 file.root 一起等 1.5s（#439）。
            BuildBaseMenu();
            MenuList.SelectedItem = MenuItems.FirstOrDefault(m => m.Name == "目录");
            _suppressMenuOpen = false;

            // 换了设备/重进页面：补读定时器要重新起（它拿到菜单就自己停）。
            StartMenuRetryLoop();
        }

        if (SelectedDevice is null)
        {
            SetDeviceHint("先在上方选择一台手机。");
            UpdateEmpty();
            return;
        }

        IsBusy = true;
        StatusText = "正在向手机要目录…";

        try
        {
            if (!_host.FileApi.HasSession)
            {
                SetDeviceHint("和手机的文件通道（DataBus 46999）还没建立 —— 连上后会自动重试，也可以点「刷新」。");
                StatusText = "未连接手机文件服务";
                return;
            }

            var rootsWatch = Stopwatch.StartNew();
            var capability = await _host.FileApi.EnsureCapabilityAsync();
            var capMs = rootsWatch.ElapsedMilliseconds;
            if (generation != _loadGeneration)
            {
                return;
            }

            if (!capability.Success)
            {
                // 通道没确认：快速失败 + 一轮自动重试（不再死等 3s 再等 8s，#430）。
                if (allowRetry && _host.FileApi.HasSession)
                {
                    SetDeviceHint("手机文件通道正在重连，稍等自动重试…");
                    StatusText = "等待手机文件通道";
                    await Task.Delay(1200);
                    if (generation == _loadGeneration)
                    {
                        await LoadRootsCoreAsync(allowRetry: false, keepCurrentView);
                    }

                    return;
                }

                SetDeviceHint($"手机文件服务不可用：{capability.Error ?? "能力协商失败"}（可在手机上断开重连 O互联）");
                StatusText = "文件服务未就绪";
                return;
            }

            // 顺序保持 18:18 那份已知可用的写法：**先要一级菜单，再打开「目录」**。
            // #427 试过反过来（先画列表、菜单后台补），结果左栏菜单在一次点击后就被判过期、
            // B 区永远空着（#428），而且进一次页面要发两次 file.path.list。已回滚，别再翻。
            // 并发发两条：file.root 是手机现算的（实测 1.5s），「目录」首屏只要 50–200ms。
            // 以前串行做，等于把菜单那 1.5s 整个摆在用户脸上（#438）。
            var firstPath = _rootPath.Length > 0 ? _rootPath : FileApiClient.PhoneStorageRoot;
            var rootsTask = _host.FileApi.RootsAsync();
            var firstList = await _host.FileApi.ListPathAsync(firstPath, pageNo: 1, pageSize: PageSize);
            var firstListApplied = false;

            if (firstList.Success && generation == _loadGeneration)
            {
                var firstEntries = firstList.Entries.ToList();
                AddDerivedRootFolders(firstPath, firstEntries);
                RememberPath(firstPath, firstEntries);
                ReplaceEntries(firstEntries);
                _rootPath = firstPath;
                _currentPath = firstPath;
                _activeCategoryName = null;
                _activeIsRecycleBin = false;
                _atRootMenu = false;
                RebuildCrumbs();
                OnPropertyChanged(nameof(CanGoUp));
                OnPropertyChanged(nameof(CanReturnToRoot));
                ClearSelectionState();
                _totalCount = firstList.Total > 0 ? firstList.Total : firstEntries.Count;
                _remaining = Math.Max(0, _totalCount - firstEntries.Count);
                _nextPageNo = 2;
                StatusText = _remaining > 0
                    ? $"{firstEntries.Count} / {_totalCount} 项 · {firstPath}"
                    : $"{firstEntries.Count} 项 · {firstPath}";
                SetDeviceHint(firstEntries.Count == 0 ? "这个目录是空的。" : string.Empty);
                IsBusy = false;
                UpdateEmpty();
                NotifyMoreChanged();
                firstListApplied = true;

                // 列表先落地（菜单还在手机那边算），这一条用来对比「列表 vs 菜单」两段耗时。
                HealthLog.Note(
                    "files-first-paint",
                    $"{firstPath} {rootsWatch.ElapsedMilliseconds}ms（含能力协商 {capMs}ms）"
                    + $" {firstEntries.Count}/{_totalCount}");
            }

            var roots = await rootsTask;
            var rootsMs = rootsWatch.ElapsedMilliseconds;

            // 一级菜单（file.root）以前完全没计过时：进文件页「卡一下」到底卡在能力协商、
            // 还是卡在 file.root，全靠猜。这条直接给出两段耗时（#423）。
            // 用 Warn 而不是 Note：settings.json 的 LogSaveCategories 默认为空数组
            // （Info 一条都不落盘），Note 只进 health 日志，在 ohelper-*.log 里根本看不见（#426）。
            HealthLog.Warn(
                "files-roots",
                $"cap={capMs}ms roots={rootsMs - capMs}ms 成功={roots.Success}"
                + $" 距进页面={Environment.TickCount64 - _pageLoadedTicks}ms"
                + $" win={_host.FileApi.WinChannelConfirmed} bus={_host.FileApi.HasSession}");

            // [!] 这里**不能**再用 `_loadGeneration`：#444 用户现场「点进文件夹要等 2 秒」的成因之一，
            //   就是用户在这 2 秒里点进任何一个目录都会把 `_loadGeneration` 顶掉，
            //   file.root 回来时这一句直接 return —— 手机的分类整份丢掉，回到左栏还是四项。
            //   左栏菜单只服从「菜单代次」：只有又发起了一次一级菜单加载才作废旧结果。
            if (menuEpoch != _menuEpoch)
            {
                return;
            }

            if (!roots.Success)
            {
                // 以前这里什么都不记，只把错误糊到提示条上，事后无从排查（#422）。
                _host.Log.Warn(
                    "Files",
                    $"读取一级菜单失败：{roots.Error ?? "未知错误"}"
                    + $"（HasSession={_host.FileApi.HasSession}，peer={_host.FileApi.PeerDeviceId}，"
                    + $"WinChannel={_host.FileApi.WinChannelConfirmed}）");

                // 超时基本都是「手机已经走了但连接还挂着」：给一次自动重试。
                // 重试前必须清掉「已同步」，否则 cap=0ms 会跳过 init、重试注定无效（18:21 现场，#429）。
                if (allowRetry && generation == _loadGeneration
                    && (roots.Error?.Contains("超时") ?? false))
                {
                    _host.FileApi.InvalidateCapability();
                    SetDeviceHint("手机文件通道没有回应（可能已断开），正在自动重试…");
                    StatusText = "等待手机响应";
                    await Task.Delay(1500);
                    if (generation == _loadGeneration)
                    {
                        await LoadRootsCoreAsync(allowRetry: false, keepCurrentView);
                    }

                    return;
                }

                SetDeviceHint($"读取一级菜单失败：{roots.Error ?? "未知错误"}");
                StatusText = "读取失败";
                return;
            }

            // 手机的分类算好了：**就地补进左栏**，不 Clear、不改选中、不碰右栏。
            AppendPhoneMenu(roots.Menu);
            SetDeviceHint(MenuItems.Count == 0 ? "手机没有返回任何目录入口。" : string.Empty);
            if (!firstListApplied)
            {
                StatusText = MenuItems.Count == 0 ? "手机返回的菜单为空" : "选择左侧的目录开始浏览";
            }

            // 还没选中任何菜单（或选中的是本地骨架里的「目录」）才自动打开根目录；
            // 用户已经自己点了别的、或者已经进到某个子目录里翻着了，就不要再抢（#444）。
            var selected = MenuList.SelectedItem as RemoteMenuEntry;
            var browse = selected ?? MenuItems.FirstOrDefault(m => m.Name == "目录")
                         ?? MenuItems.FirstOrDefault(m => m.IsPathBrowse);
            var alreadyNavigated = !_atRootMenu
                && !string.IsNullOrEmpty(_currentPath)
                && !string.Equals(_currentPath, FileApiClient.PhoneStorageRoot, StringComparison.Ordinal);
            if (browse is not null && !alreadyNavigated)
            {
                var target = string.IsNullOrEmpty(browse.FilePath) ? FileApiClient.PhoneStorageRoot : browse.FilePath;

                // 并发那一步已经把同一个目录画上去了：只补选中，不再发一次 file.path.list。
                _rootPath = target;
                _suppressMenuOpen = true;
                MenuList.SelectedItem = browse;
                _suppressMenuOpen = false;

                var alreadyPainted = firstListApplied && string.Equals(target, firstPath, StringComparison.Ordinal);

                // 用户自己选的（selected 非空且不是骨架默认）一律不重开：他可能正翻着呢。
                if (!alreadyPainted && !_userPickedMenu)
                {
                    await OpenMenuAsync(browse);
                }
            }
            else if (!firstListApplied)
            {
                UpdateEmpty();
            }

            // 菜单 + 列表都落地了；大目录的补页放在菜单之后，避免和 file.root 抢同一个窗口。
            if (firstListApplied && _remaining > 0 && _totalCount <= AutoLoadLimit)
            {
                await LoadMorePagesAsync(firstPath, generation, int.MaxValue);
            }
        }
        catch (Exception ex)
        {
            SetDeviceHint("读取手机目录失败：" + ex.Message);
            StatusText = "读取失败";
            _host.Log.Exception("Files", ex, "读取一级菜单失败");
        }
        finally
        {
            // 旧请求的 finally 不能把新请求的忙碌态改回空闲。
            if (generation == _loadGeneration)
            {
                IsBusy = false;
                UpdateEmpty();
            }
        }
    }

    /// <summary>
    /// 把手机下发的分类**就地追加**到左栏：不 Clear、不改选中、不碰右栏。
    /// 原版 WinUI 的顺序是 图片 / 下载文件夹 / 目录 / 回收站，后面才跟手机的分类；
    /// 「全部文件」(id=2049) 是平面文件分类、不是目录入口，照原版跳过（#440）。
    /// </summary>
    private void AppendPhoneMenu(IReadOnlyList<RemoteMenuEntry> menu)
    {
        _suppressMenuOpen = true;
        try
        {
            foreach (var item in menu)
            {
                if (item.Id is 1 or 2049 || item.Name == "图片" || item.Name == "全部文件")
                {
                    continue;
                }

                // 骨架里已经有的（同名同 index）不要重复加一遍。
                if (MenuItems.Any(m => m.Name == item.Name && m.Index == item.Index))
                {
                    continue;
                }

                MenuItems.Add(item);
            }
        }
        finally
        {
            _suppressMenuOpen = false;
        }

        _phoneMenuLoaded = true;
        OnPropertyChanged(nameof(IsMenuLoading));

        // 左栏到底有哪些项、手机补了几项：一行进 health 日志，排查「后面没东西」时不用猜。
        HealthLog.Note(
            "files-menu",
            $"{MenuItems.Count} 项（手机下发 {menu.Count}）：{string.Join(" | ", MenuItems.Select(m => m.Name))}");
    }

    /// <summary>
    /// 只刷新**左栏**（file.root）：不碰右栏的列表、面包屑、当前目录、代次和状态行（#445）。
    /// 右栏刷新走 <see cref="LoadPathAsync"/>，两条路互不影响，也可以同时跑。
    /// </summary>
    private async Task LoadMenuOnlyAsync()
    {
        if (_rootsLoading || _phoneMenuLoaded || Devices.Count == 0)
        {
            return;
        }

        if (!_host.FileApi.HasSession)
        {
            return;
        }

        _rootsLoading = true;
        OnPropertyChanged(nameof(IsMenuLoading));
        try
        {
            if (MenuItems.Count == 0)
            {
                BuildBaseMenu();
            }

            var capability = await _host.FileApi.EnsureCapabilityAsync();
            if (!capability.Success)
            {
                HealthLog.Warn("files-menu", $"跳过补菜单：能力协商失败（{capability.Error ?? "未知"}）");
                return;
            }

            var roots = await _host.FileApi.RootsAsync();
            if (!roots.Success)
            {
                HealthLog.Warn("files-menu", $"file.root 没回：{roots.Error ?? "未知错误"}");
                return;
            }

            AppendPhoneMenu(roots.Menu);
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Files", ex, "补读左栏菜单失败");
        }
        finally
        {
            _rootsLoading = false;
            OnPropertyChanged(nameof(IsMenuLoading));
        }
    }

    /// <summary>
    /// 退回一级菜单（从「图片」等分类往上）：**左栏已经有手机分类就直接用**，
    /// 不再问一次 file.root —— 那 1.5–2s 的等待纯属浪费（#446）。
    /// </summary>
    private async Task ReturnToRootMenuAsync()
    {
        if (_phoneMenuLoaded && MenuItems.Count > 0)
        {
            _userPickedMenu = false;
            _suppressMenuOpen = true;
            MenuList.SelectedItem = MenuItems.FirstOrDefault(m => m.Name == "目录");
            _suppressMenuOpen = false;

            var root = _rootPath.Length > 0 ? _rootPath : FileApiClient.PhoneStorageRoot;
            await LoadPathAsync(root);
            return;
        }

        await LoadRootsAsync();
    }

    private async void OnMenuSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMenuOpen || MenuList.SelectedItem is not RemoteMenuEntry entry)
        {
            return;
        }

        // 真人点过菜单了：之后 file.root 回来（1.5s）不要再自动打开其他目录把人顶走。
        _userPickedMenu = true;
        _lastClickTicks = Environment.TickCount64;
        _clickPending = true;
        await OpenMenuAsync(entry);
    }

    private async Task OpenMenuAsync(RemoteMenuEntry entry)
    {
        try
        {
            if (entry.IsRecycleBin)
            {
                await LoadCategoryAsync(entry);
            }
            else if (entry.IsPathBrowse)
            {
                _rootPath = string.IsNullOrEmpty(entry.FilePath) ? FileApiClient.PhoneStorageRoot : entry.FilePath;
                await LoadPathAsync(_rootPath);
            }
            else
            {
                await LoadCategoryAsync(entry);
            }
        }
        catch (Exception ex)
        {
            StatusText = "打开目录失败";
            _host.Log.Exception("Files", ex, $"打开菜单 {LogSensitive.Text(entry.Name)} 失败");
        }
    }

    private async Task LoadCategoryAsync(RemoteMenuEntry menu)
    {
        var generation = Interlocked.Increment(ref _loadGeneration);

        // 分类这条走 file.category.list，不经过 LoadPathAsync；
        // 点击标记在这里消费掉，免得下一次自动重列把旧数字记成「点击到发请求」（#448）。
        _clickPending = false;

        IsBusy = true;
        StatusText = $"正在读取「{menu.Name}」…";
        try
        {
            var result = await _host.FileApi.CategoryAsync(menu.CategoryId, appName: menu.PkgName);
            if (generation != _loadGeneration)
            {
                return;
            }

            if (!result.Success)
            {
                SetDeviceHint($"读取「{menu.Name}」失败：{result.Error ?? "未知错误"}");
                StatusText = "读取失败";
                return;
            }

            ReplaceEntries(result.Entries);
            ClearSelectionState();
            _currentPath = string.Empty;
            _activeCategoryName = menu.Name;
            _activeIsRecycleBin = menu.IsRecycleBin;
            _atRootMenu = false;
            _totalCount = result.Entries.Count;
            _remaining = 0;
            NotifyMoreChanged();
            RebuildCrumbs(menu.Name);
            StatusText = $"{menu.Name} · {_entries.Count} 项";
            SetDeviceHint(_entries.Count == 0 ? "这个分类里没有文件。" : string.Empty);
            OnPropertyChanged(nameof(CanGoUp));
            OnPropertyChanged(nameof(CanReturnToRoot));
        }
        catch (Exception ex)
        {
            // 这里是上一次 async void 事件里的最后一层；漏出去就会进全局崩溃框。
            SetDeviceHint($"读取「{menu.Name}」出错：" + ex.Message);
            StatusText = "读取失败";
            _host.Log.Exception("Files", ex, $"读取分类 {menu.Name} 失败");
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsBusy = false;
                UpdateEmpty();
            }
        }
    }

    /// <summary>
    /// 读一个目录。策略是「先出结果，再补细节」：第一页（200 条）回来就先上屏，
    /// 剩下的按 pageNo 逐页追加，滚动位置与选中态不丢；超大目录（&gt; 5000）不自动补完，
    /// 底部给「继续加载」按钮 —— 手机上 file.path.list 每页都是真往返，补页太猛会堵住 DataBus。
    /// </summary>
    private async Task LoadPathAsync(string path, bool allowCache = true)
    {
        var generation = Interlocked.Increment(ref _loadGeneration);

        // 点击 → 真正发 file.path.list 之间空转了多久：超过 200ms 就是 UI 侧被什么挡住了（#444）。
        // 只在本轮确实由用户点击触发时记，自动刷新（上传后重列等）不掺进来（#448）。
        if (_clickPending)
        {
            _clickPending = false;
            HealthLog.Note("files-click", $"{path} 点击到发请求 {Environment.TickCount64 - _lastClickTicks}ms");
        }

        // 再进同一个目录（最常见的是「返回上级」）先用上次结果秒开，再静默刷新（#423）。
        var paintedFromCache = false;
        if (allowCache && _pathCache.TryGetValue(path, out var cached) && cached.Count > 0)
        {
            paintedFromCache = true;
            ReplaceEntries(new List<RemoteEntry>(cached));
            _currentPath = path;
            _activeCategoryName = null;
            _activeIsRecycleBin = false;
            _atRootMenu = false;
            _totalCount = cached.Count;
            _nextPageNo = 2;
            _remaining = 0;
            RebuildCrumbs();
            OnPropertyChanged(nameof(CanGoUp));
            OnPropertyChanged(nameof(CanReturnToRoot));
            ClearSelectionState();
            NotifyMoreChanged();
            SetDeviceHint(string.Empty);
            StatusText = $"{cached.Count} 项 · {path}";
            IsBusy = false;
            UpdateEmpty();
        }

        IsBusy = !paintedFromCache;
        StatusText = paintedFromCache ? StatusText : $"正在读取 {path} …";
        _totalCount = paintedFromCache ? _totalCount : 0;
        _nextPageNo = 2;
        _remaining = 0;
        NotifyMoreChanged();
        try
        {
            var listWatch = Stopwatch.StartNew();
            var result = await _host.FileApi.ListPathAsync(path, pageNo: 1, pageSize: PageSize);
            var rttMs = listWatch.ElapsedMilliseconds;
            if (generation != _loadGeneration)
            {
                return;
            }

            if (!result.Success)
            {
                _host.Log.Warn("Files", $"读取目录失败：{path} · {result.Error ?? "未知错误"}（{rttMs}ms）");
                SetDeviceHint($"读取目录失败：{result.Error ?? "未知错误"}");
                StatusText = "读取失败";
                return;
            }

            var entries = result.Entries.ToList();
            AddDerivedRootFolders(path, entries);
            RememberPath(path, entries);
            ReplaceEntries(entries);
            _currentPath = path;
            _activeCategoryName = null;
            _activeIsRecycleBin = false;
            _atRootMenu = false;
            RebuildCrumbs();
            SetDeviceHint(entries.Count == 0 ? "这个目录是空的。" : string.Empty);
            OnPropertyChanged(nameof(CanGoUp));
            OnPropertyChanged(nameof(CanReturnToRoot));
            ClearSelectionState();

            _totalCount = result.Total > 0 ? result.Total : entries.Count;
            _remaining = Math.Max(0, _totalCount - entries.Count);
            StatusText = _remaining > 0
                ? $"{entries.Count} / {_totalCount} 项 · {path}"
                : $"{entries.Count} 项 · {path}";

            // 首页落地就撤忙碌遮罩：补页在后台串行流式进列表，状态栏报 x/y。
            // 原来遮罩盖到全部页取完（大目录几十次往返），看起来像「点了没反应」。
            IsBusy = false;
            UpdateEmpty();

            // 首屏耗时拆分：rtt 是跟手机的一个往返，apply 是本机建模+刷新的时间。
            // 只落一行 NOTE，超 1.2s 升级成 WARN，方便直接判断慢在链路还是慢在本机（#423）。
            HealthLog.Note(
                "files-list",
                $"{path} rtt={rttMs}ms apply={listWatch.ElapsedMilliseconds - rttMs}ms "
                + $"首屏={entries.Count}/{_totalCount}");

            // 超过 300ms 就升级成 Warn：Warn 会镜像进 ohelper-*.log，
            // 而 NOTE 只进 health 日志（LogSaveCategories 默认为空，Info 不落盘）（#426）。
            if (listWatch.ElapsedMilliseconds > 300)
            {
                HealthLog.Warn(
                    "files-list-slow",
                    $"{path} 首屏 {listWatch.ElapsedMilliseconds}ms（rtt={rttMs}ms，{entries.Count}/{_totalCount} 项）");
            }

            if (_remaining > 0 && _totalCount <= AutoLoadLimit)
            {
                await LoadMorePagesAsync(path, generation, int.MaxValue);
            }
            else
            {
                NotifyMoreChanged();
            }
        }
        catch (Exception ex)
        {
            SetDeviceHint($"读取目录出错：" + ex.Message);
            StatusText = "读取失败";
            _host.Log.Exception("Files", ex, $"读取目录 {path} 失败");
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsBusy = false;
                UpdateEmpty();
            }
        }
    }

    /// <summary>
    /// 目录内容缓存：只给「返回上一级/重复进目录」用，命中就先画、再静默刷新。
    /// 最多留 8 个目录，避免长期挂着大目录的模型（#423）。
    /// </summary>
    private void RememberPath(string path, List<RemoteEntry> entries)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        _pathCacheOrder.Remove(path);
        _pathCache[path] = new List<RemoteEntry>(entries);
        _pathCacheOrder.Add(path);

        while (_pathCacheOrder.Count > PathCacheLimit)
        {
            _pathCache.Remove(_pathCacheOrder[0]);
            _pathCacheOrder.RemoveAt(0);
        }
    }

    /// <summary>按页追加，直到取完或达到 <paramref name="maxPages"/>；代数变了立刻停。
    /// 一次并发取 3 页（协议按 sessionId 配对，本来就支持多请求并发）：大目录从「一页一个往返」
    /// 变成「三页一个往返」，1500 项的目录由 8 个往返降到 3 个（#423）。
    /// </summary>
    private async Task LoadMorePagesAsync(string path, int generation, int maxPages)
    {
        _loadingMore = true;
        NotifyMoreChanged();
        var watch = Stopwatch.StartNew();
        var fetched = 0;
        try
        {
            while (_remaining > 0 && fetched < maxPages)
            {
                var batchNo = Math.Min(PageBatchSize, maxPages - fetched);
                var pageNos = new int[batchNo];
                var tasks = new Task<FileApiResult>[batchNo];
                for (var i = 0; i < batchNo; i++)
                {
                    pageNos[i] = _nextPageNo + i;
                    tasks[i] = _host.FileApi.ListPathAsync(path, pageNos[i], PageSize);
                }

                FileApiResult[] pages;
                try
                {
                    pages = await Task.WhenAll(tasks);
                }
                catch (Exception ex)
                {
                    _host.Log.Exception("Files", ex, $"补页失败：{path}（第 {pageNos[0]} 页起）");
                    break;
                }

                if (generation != _loadGeneration)
                {
                    return;
                }

                var stop = false;
                for (var i = 0; i < pages.Length; i++)
                {
                    var page = pages[i];
                    if (!page.Success || page.Entries.Count == 0)
                    {
                        // 取不到就停手，别在一条坏链路上反复往返。
                        stop = true;
                        break;
                    }

                    _nextPageNo = pageNos[i] + 1;
                    AppendEntries(page.Entries);
                    fetched++;
                    _remaining = Math.Max(0, _totalCount - _entries.Count);
                    StatusText = $"{_entries.Count} / {_totalCount} 项 · {path}";
                }

                if (stop)
                {
                    _remaining = 0;
                    break;
                }
            }
        }
        finally
        {
            _loadingMore = false;
            NotifyMoreChanged();
            // 补页结束后把完整列表记进缓存，下次回到这个目录能直接铺满整屏（#423）。
            if (generation == _loadGeneration && _entries.Count > 0)
            {
                RememberPath(path, _entries.ToList());
            }

            if (fetched > 0)
            {
                HealthLog.Note(
                    "files-list",
                    $"{path} 补页 {fetched} 页耗时 {watch.ElapsedMilliseconds}ms"
                    + $"（并发 {PageBatchSize}）→ {_entries.Count}/{_totalCount}");
            }
        }
    }

    private async void OnLoadMore(object sender, RoutedEventArgs e)
    {
        if (_remaining <= 0 || _loadingMore || string.IsNullOrEmpty(_currentPath))
        {
            return;
        }

        // 每次按钮补 5 页（1000 条），用户点多少给多少，不会一口气把手机拖死。
        await LoadMorePagesAsync(_currentPath, _loadGeneration, 5);
        UpdateEmpty();
    }

    private void AppendEntries(IReadOnlyList<RemoteEntry> source)
    {
        // 整批一次 Reset。不能套 DeferRefresh：延迟刷新期间改源集合会抛
        // 「延迟 Refresh 时无法更改 CollectionView」（>200 条目录补页必崩的根因）。
        _entries.AddRange(source);
        UpdateSummary();
        UpdateEmpty();
    }

    private void NotifyMoreChanged()
    {
        OnPropertyChanged(nameof(HasMoreEntries));
        OnPropertyChanged(nameof(MoreText));
        OnPropertyChanged(nameof(CanLoadMore));
    }

    private void ReplaceEntries(IReadOnlyList<RemoteEntry> source)
    {
        // 整批一次 Reset：原来 Clear + 逐条 Add 会让 ListCollectionView 带排序/过滤
        // 重算 N+1 次（152 条 = 153 次），切目录的卡顿主要在这。Reset 后视图自动刷一次，
        // 不需要再手动 Refresh。
        _entries.ReplaceAll(source);
        UpdateSummary();
    }

    // ── 列宽 / 类型列 ──────────────────────────────────────────────────────
    // 表头与行模板共用这一组属性：名称列星号自适应（长名省略号截断，不挤其它列），
    // 其余三列像素宽，拖表头右缘隐形抓柄调整，松手写回设置。

    private const double IconColumnWidth = 30;
    private const double NameColumnMinWidth = 140;
    private const double SizeColMin = 56;
    private const double SizeColMax = 400;
    private const double TypeColMin = 64;
    private const double TypeColMax = 300;
    private const double TimeColMin = 104;
    private const double TimeColMax = 320;

    private double _sizeWidth = 100;
    private double _typeWidth = 90;
    private double _timeWidth = 120;
    private bool _showTypeColumn = true;

    // 有效宽度：放得下就是用户设定，放不下按可用宽度等比压缩（#418）。
    // 表头与行模板都绑这三个，压缩后列边界依然重合，最后一列不会被裁掉。
    private double _effSizeWidth = 100;
    private double _effTypeWidth = 90;
    private double _effTimeWidth = 120;

    private string _resizePair = string.Empty;

    public GridLength SizeColWidth => new(_effSizeWidth);

    /// <summary>类型列隐藏时宽度归 0（单元格再 Collapsed），布局不留缝。</summary>
    public GridLength TypeColWidth => _showTypeColumn ? new GridLength(_effTypeWidth) : new GridLength(0);

    public GridLength TimeColWidth => new(_effTimeWidth);

    /// <summary>
    /// 按列表当前可用宽度算三列有效宽度：总宽超出可用空间时等比压缩，
    /// 每列不低于自己的最小值，避免名称列被挤到下限后右侧列溢出视口（#418：
    /// 用户截图里大小列 223 宽，把修改时间整列推到窗口外）。
    /// </summary>
    private void UpdateColumnFit()
    {
        var effSize = _sizeWidth;
        var effType = _showTypeColumn ? _typeWidth : 0;
        var effTime = _timeWidth;

        var avail = ListContentViewWidth();
        // 拖拽中不压缩，否则表头边界不跟手；松手后（ResizeCompleted）再统一收敛。
        if (avail > 1 && _resizePair.Length == 0)
        {
            var room = avail - IconColumnWidth - NameColumnMinWidth;
            var wanted = new List<double>(3);
            var mins = new List<double>(3);
            wanted.Add(_sizeWidth);
            mins.Add(SizeColMin);
            if (_showTypeColumn)
            {
                wanted.Add(_typeWidth);
                mins.Add(TypeColMin);
            }

            wanted.Add(_timeWidth);
            mins.Add(TimeColMin);

            var fitted = FitWidths(wanted, mins, room);
            effSize = fitted[0];
            effType = _showTypeColumn ? fitted[1] : 0;
            effTime = fitted[fitted.Count - 1];
        }

        if (Math.Abs(effSize - _effSizeWidth) < 0.5 &&
            Math.Abs(effType - _effTypeWidth) < 0.5 &&
            Math.Abs(effTime - _effTimeWidth) < 0.5)
        {
            return;
        }

        _effSizeWidth = effSize;
        _effTypeWidth = effType;
        _effTimeWidth = effTime;
        OnPropertyChanged(nameof(SizeColWidth));
        OnPropertyChanged(nameof(TypeColWidth));
        OnPropertyChanged(nameof(TimeColWidth));
    }

    /// <summary>等比压到 room：触底的列钉在最小值，剩余宽度再按比例分给没触底的列。</summary>
    private static List<double> FitWidths(List<double> wanted, List<double> mins, double room)
    {
        var eff = new List<double>(wanted);
        if (room <= 0)
        {
            return eff;
        }

        for (var pass = 0; pass < 4; pass++)
        {
            var total = 0.0;
            for (var i = 0; i < eff.Count; i++)
            {
                total += eff[i];
            }

            if (total <= room + 0.01)
            {
                break;
            }

            var pool = 0.0;
            for (var i = 0; i < eff.Count; i++)
            {
                if (eff[i] > mins[i] + 0.01)
                {
                    pool += eff[i];
                }
            }

            if (pool <= 0.01)
            {
                break;
            }

            var factor = Math.Max(0, (pool - (total - room)) / pool);
            for (var i = 0; i < eff.Count; i++)
            {
                if (eff[i] > mins[i] + 0.01)
                {
                    eff[i] = Math.Max(mins[i], eff[i] * factor);
                }
            }
        }

        return eff;
    }

    /// <summary>列表内容可用宽：扣掉竖向滚动条槽和行模板左右各 1px 边框。</summary>
    private double ListContentViewWidth()
    {
        if (EntryList is null || EntryList.ActualWidth < 1)
        {
            return 0;
        }

        _listScrollViewer ??= FindListScrollViewer(EntryList);
        var slot = _listScrollViewer is null
            ? 0
            : Math.Max(0, EntryList.ActualWidth - _listScrollViewer.ViewportWidth);
        return Math.Max(0, EntryList.ActualWidth - slot - 2);
    }

    /// <summary>拖拽中直接把有效宽度跟到用户设定，保证边界随手走。</summary>
    private void ApplyWidthsWhileDragging()
    {
        _effSizeWidth = _sizeWidth;
        _effTypeWidth = _showTypeColumn ? _typeWidth : 0;
        _effTimeWidth = _timeWidth;
        OnPropertyChanged(nameof(SizeColWidth));
        OnPropertyChanged(nameof(TypeColWidth));
        OnPropertyChanged(nameof(TimeColWidth));
    }

    /// <summary>类型列显隐：表头右键「显示类型列」勾选，持久化。</summary>
    public bool ShowTypeColumn
    {
        get => _showTypeColumn;
        set
        {
            if (_showTypeColumn == value)
            {
                return;
            }

            _showTypeColumn = value;
            OnPropertyChanged(nameof(ShowTypeColumn));
            UpdateColumnFit();
            OnPropertyChanged(nameof(TypeColWidth));
            _host.Settings.Update(s => s.FilesShowTypeColumn = value);
        }
    }

    private void OnColumnResizeStarted(object sender, DragStartedEventArgs e)
    {
        if (sender is not Thumb { Tag: string pair })
        {
            return;
        }

        _resizePair = pair;
        // 压缩状态下开拖：先把压缩后的宽度接管成用户设定，否则边界会先跳一下。
        if (Math.Abs(_effSizeWidth - _sizeWidth) > 0.5 ||
            Math.Abs(_effTimeWidth - _timeWidth) > 0.5 ||
            (_showTypeColumn && Math.Abs(_effTypeWidth - _typeWidth) > 0.5))
        {
            _sizeWidth = _effSizeWidth;
            _timeWidth = _effTimeWidth;
            if (_showTypeColumn)
            {
                _typeWidth = _effTypeWidth;
            }
        }

        // 拖拽期间把有效宽度钉成用户设定：压缩态下也保证边界 1:1 跟手。
        ApplyWidthsWhileDragging();
    }

    /// <summary>
    /// 两个像素列之间的边界：左列 +d、右列 -d。
    /// DragDelta 的 HorizontalChange 是「相对上一次移动」的增量，所以必须累加到当前宽度上；
    /// 以前当成相对拖拽起点的绝对位移用，导致每动一下就把宽度拉回起点附近（#419）。
    /// 夹的时候两边下限一起算，夹住之后不再累计，抓柄不会和光标漂开。
    /// </summary>
    private static void PairResize(ref double a, ref double b, double delta, double minA, double minB)
    {
        var d = Math.Min(delta, b - minB);
        d = Math.Max(d, minA - a);
        a += d;
        b -= d;
    }

    private void OnColumnResizeDelta(object sender, DragDeltaEventArgs e)
    {
        var d = e.HorizontalChange;
        switch (_resizePair)
        {
            case "name-size":
                // 边界右移 = 名称列（星号）多吃宽度，大小列让位；名称列不用自己存宽度。
                _sizeWidth = Math.Clamp(_sizeWidth - d, SizeColMin, SizeColMax);
                break;
            case "size-type":
                if (_showTypeColumn)
                {
                    PairResize(ref _sizeWidth, ref _typeWidth, d, SizeColMin, TypeColMin);
                }
                else
                {
                    PairResize(ref _sizeWidth, ref _timeWidth, d, SizeColMin, TimeColMin);
                }

                break;
            case "type-time":
                PairResize(ref _typeWidth, ref _timeWidth, d, TypeColMin, TimeColMin);
                break;
            default:
                return;
        }

        ApplyWidthsWhileDragging();
    }

    private void OnColumnResizeCompleted(object sender, DragCompletedEventArgs e)
    {
        _resizePair = string.Empty;
        // 存整数，避免 223.1999999999 这种浮点尾数被写进设置。
        _sizeWidth = Math.Round(Math.Clamp(_sizeWidth, SizeColMin, SizeColMax));
        _typeWidth = Math.Round(Math.Clamp(_typeWidth, TypeColMin, TypeColMax));
        _timeWidth = Math.Round(Math.Clamp(_timeWidth, TimeColMin, TimeColMax));
        UpdateColumnFit();
        _host.Settings.Update(s =>
        {
            s.FilesSizeColumnWidth = _sizeWidth;
            s.FilesTypeColumnWidth = _typeWidth;
            s.FilesTimeColumnWidth = _timeWidth;
        });
    }

    /// <summary>
    /// 读取历史列宽：旧版拖拽把增量当绝对位移，会写出 223.1999999 这种非整数宽度，
    /// 这类脏数据直接回默认值，避免每次启动都还原成怪比例（#419）。
    /// </summary>
    private static double LoadWidth(double stored, double min, double max, double fallback)
    {
        if (double.IsNaN(stored) || double.IsInfinity(stored))
        {
            return fallback;
        }

        var rounded = Math.Round(stored);
        return Math.Abs(stored - rounded) > 0.01
            ? fallback
            : Math.Clamp(rounded, min, max);
    }

    /// <summary>表头右键「重置列宽」：回到默认 100/90/120 并按窗口重新收敛。</summary>
    private void OnResetColumns(object sender, RoutedEventArgs e)
    {
        _sizeWidth = 100;
        _typeWidth = 90;
        _timeWidth = 120;
        UpdateColumnFit();
        _host.Settings.Update(s =>
        {
            s.FilesSizeColumnWidth = _sizeWidth;
            s.FilesTypeColumnWidth = _typeWidth;
            s.FilesTimeColumnWidth = _timeWidth;
        });
    }

    // ── 面包屑 / 排序 / 过滤 / 统计 ──────────────────────────────────────

    private ScrollViewer? _listScrollViewer;

    /// <summary>
    /// 表头右侧让出列表竖向滚动条的宽度，左右各补 1px 行模板 Border，
    /// 让表头五列与行内 Grid 的列边界严格重合（#415 截图里大小/类型整体错位的根因）。
    /// </summary>
    private void SyncHeaderInset()
    {
        if (HeaderGrid is null)
        {
            return;
        }

        _listScrollViewer ??= FindListScrollViewer(EntryList);
        var scrollBar = 0.0;
        if (_listScrollViewer is not null && EntryList.ActualWidth > 1)
        {
            scrollBar = Math.Max(0, EntryList.ActualWidth - _listScrollViewer.ViewportWidth);
        }

        var left = 1.0;
        var right = scrollBar + 1.0;
        var current = HeaderGrid.Margin;
        if (Math.Abs(current.Left - left) > 0.5 || Math.Abs(current.Right - right) > 0.5)
        {
            HeaderGrid.Margin = new Thickness(left, 8, right, 4);
        }

        // 视口宽度变了，像素列的有效宽度（等比压缩）也要跟着重算。
        UpdateColumnFit();
    }

    private static ScrollViewer? FindListScrollViewer(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv)
            {
                return sv;
            }

            var nested = FindListScrollViewer(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    /// <summary>事件源是否长在列宽抓柄里（Thumb 模板内的 Rectangle 也要认出来）。</summary>
    private static bool IsResizeThumbSource(DependencyObject? d)
    {
        while (d is not null)
        {
            if (d is Thumb)
            {
                return true;
            }

            d = d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }

        return false;
    }

    /// <summary>
    /// 重建面包屑。<paramref name="singleLabel"/> 非空时只出一段（分类页、相册页没有文件系统路径）。
    /// </summary>
    private void RebuildCrumbs(string? singleLabel = null)
    {
        _crumbs.Clear();

        if (!string.IsNullOrEmpty(singleLabel))
        {
            _crumbs.Add(new FileCrumb { Name = singleLabel, Path = string.Empty });
        }
        else if (string.IsNullOrEmpty(_currentPath))
        {
            _crumbs.Add(new FileCrumb { Name = "一级菜单", Path = string.Empty });
        }
        else
        {
            var root = _rootPath.TrimEnd('/');
            _crumbs.Add(new FileCrumb { Name = "手机存储", Path = _rootPath });

            var current = _currentPath.TrimEnd('/');
            if (current.Length > root.Length && current.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                var acc = root;
                foreach (var part in current[root.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    acc += "/" + part;
                    _crumbs.Add(new FileCrumb { Name = part, Path = acc });
                }
            }
        }

        for (var i = 0; i < _crumbs.Count; i++)
        {
            _crumbs[i].IsLast = i == _crumbs.Count - 1;
            _crumbs[i].HasSeparator = i > 0;
            _crumbs[i].Weight = _crumbs[i].IsLast ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private async void OnCrumbClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FileCrumb crumb } || crumb.IsLast
            || string.IsNullOrEmpty(crumb.Path))
        {
            return;
        }

        e.Handled = true;
        await LoadPathAsync(crumb.Path);
    }

    private void OnSortHeaderClick(object sender, MouseButtonEventArgs e)
    {
        // 列宽抓柄上的按下/松手（含拖完冒泡的 MouseUp）不能触发排序：沿可视/逻辑树找 Thumb。
        if (IsResizeThumbSource(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (sender is not FrameworkElement { Tag: string key }
            || !Enum.TryParse<FileSortKey>(key, out var sortKey))
        {
            return;
        }

        if (_sortKey == sortKey)
        {
            _sortDesc = !_sortDesc;
        }
        else
        {
            // 换上新的列时：名称从 A→Z 起，大小/时间从「大/新在前」起，符合资源管理器习惯。
            _sortKey = sortKey;
            _sortDesc = sortKey != FileSortKey.Name;
        }

        _view.CustomSort = new EntrySortComparer(this);
        _view.Refresh();
        UpdateSortGlyphs();
    }

    private void UpdateSortGlyphs()
    {
        SetArrow(NameArrow, _sortKey == FileSortKey.Name);
        SetArrow(SizeArrow, _sortKey == FileSortKey.Size);
        SetArrow(TimeArrow, _sortKey == FileSortKey.Time);
        return;

        void SetArrow(System.Windows.Shapes.Path arrow, bool active)
        {
            arrow.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            if (!active)
            {
                return;
            }

            // 图标是 Arke 的 arrow-up：降序就把它翻过来，不再依赖另外一颗字形。
            arrow.RenderTransformOrigin = new Point(0.5, 0.5);
            arrow.RenderTransform = _sortDesc
                ? new RotateTransform(180)
                : Transform.Identity;
        }
    }

    private void ApplyFilter()
    {
        using (_view.DeferRefresh())
        {
            _view.Filter = FilterEntry;
        }

        UpdateEmpty();
        UpdateSummary();
    }

    private bool FilterEntry(object item)
    {
        if (item is not RemoteEntry entry)
        {
            return false;
        }

        var text = _filterText.Trim();
        return text.Length == 0
               || entry.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase);
    }

    private void UpdateSummary()
    {
        long total = 0;
        var files = 0;
        foreach (var entry in _entries)
        {
            if (entry.IsDirectory || entry.IsBucket)
            {
                continue;
            }

            files++;
            total += entry.Size;
        }

        var parts = new List<string> { $"{_view.Count} 项" };
        if (_view.Count != _entries.Count)
        {
            parts.Add($"筛选中，共 {_entries.Count} 项");
        }

        parts.Add($"{files} 个文件 · {TransferTask.FormatSize(total)}");
        if (EntryList?.SelectedItems.Count > 0)
        {
            parts.Add($"已选 {EntryList.SelectedItems.Count} 项");
        }

        SummaryText = string.Join(" · ", parts);
    }

    private void OnFilterBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            FilterText = string.Empty;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            // 打完字回车把焦点交给列表，方向键就能直接挑文件。
            e.Handled = true;
            EntryList.Focus();
            if (EntryList.Items.Count > 0 && EntryList.SelectedIndex < 0)
            {
                EntryList.SelectedIndex = 0;
            }
        }
    }

    private void OnEntryContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // 没选中时不能点重命名/删除/下载 —— 原来这排菜单是「点不点得到都无所谓」的状态。
        // ContextMenu 里的控件在独立命名域，取不到字段，所以按 Tag 分类统一刷启用态。
        if (sender is not ContextMenu menu)
        {
            return;
        }

        var hasSelection = SelectedEntry is not null;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            item.IsEnabled = item.Tag switch
            {
                "up" => CanGoUp,
                "device" => HasDevice,
                "selection" => hasSelection,
                "download" => CanDownload,
                _ => item.IsEnabled,
            };
        }
    }

    private void OnCopyRemotePath(object sender, RoutedEventArgs e)
    {
        var path = SelectedEntry?.RelativePath;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            Clipboard.SetText(path);
            StatusText = "已复制路径：" + path;
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Files", ex, "复制手机路径失败");
        }
    }

    /// <summary>
    /// 兜底：个别手机对 <c>file.path.list</c> 根目录只回文件、不回文件夹。
    /// 这时从每个文件的绝对路径里抽出第一层目录名，合成可双击的目录项，
    /// 避免用户看到「目录」却仍然是一大坨平铺文件。
    /// </summary>
    private static void AddDerivedRootFolders(string path, List<RemoteEntry> entries)
    {
        if (!string.Equals(path.TrimEnd('/'), FileApiClient.PhoneStorageRoot, StringComparison.OrdinalIgnoreCase)
            || entries.Any(e => e.IsDirectory || e.IsBucket))
        {
            return;
        }

        var prefix = FileApiClient.PhoneStorageRoot.TrimEnd('/') + "/";
        var byName = new Dictionary<string, RemoteEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var full = entry.RelativePath;
            if (string.IsNullOrEmpty(full) || !full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = full[prefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash <= 0)
            {
                continue;
            }

            var name = rest[..slash];
            if (!byName.ContainsKey(name))
            {
                byName[name] = new RemoteEntry
                {
                    Name = name,
                    RelativePath = prefix + name,
                    IsDirectory = true,
                    Modified = entry.Modified,
                };
            }
        }

        if (byName.Count == 0)
        {
            return;
        }

        // 文件夹统一排在文件前面，和资源管理器一致。
        entries.InsertRange(0, byName.Values.OrderBy(e => e.Name, StringComparer.CurrentCulture));
    }

    // ── 浏览 ────────────────────────────────────────────────────────────

    private async void OnGoUp(object sender, RoutedEventArgs e) => await GoUpAsync();

    /// <summary>
    /// 顶栏「返回上级」：在「目录」树里退一层；在分类（图片/下载/…）或其根目录上退回一级菜单。
    /// 键盘 Backspace / Alt+↑ 同效。
    /// </summary>
    private async void OnGoUpLevel(object sender, RoutedEventArgs e)
    {
        _lastClickTicks = Environment.TickCount64;
        _clickPending = true;
        await GoUpLevelAsync();
    }

    private async Task GoUpLevelAsync()
    {
        if (!CanReturnToRoot)
        {
            return;
        }

        if (!CanGoUp)
        {
            // 分类是一次性查询结果，没有「上层路径」；目录树根也一样，往上就是一级菜单。
            _suppressMenuOpen = true;
            MenuList.SelectedItem = null;
            _suppressMenuOpen = false;

            // 左栏已经拿到过手机分类就复用，别再问一次 file.root（#446）。
            await ReturnToRootMenuAsync();
            return;
        }

        await GoUpAsync();
    }

    private async Task GoUpAsync()
    {
        if (!CanGoUp || string.IsNullOrEmpty(_currentPath))
        {
            return;
        }

        var index = _currentPath.TrimEnd('/').LastIndexOf('/');
        var parent = index <= 0 ? _rootPath : _currentPath[..index];
        if (parent.Length < _rootPath.Length)
        {
            parent = _rootPath;
        }

        await LoadPathAsync(parent);
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        _lastClickTicks = Environment.TickCount64;
        _clickPending = true;
        // 和原版 RefreshAsync 一样先重建设备列表：DataBus 会话可能在页面加载后才建立。
        var deviceId = SelectedDevice?.Id;
        ReloadDevices();
        if (SelectedDevice?.Id != deviceId)
        {
            // 刚换了设备，SelectedDevice setter 已经在重新读一级菜单。
            return;
        }

        if (string.IsNullOrEmpty(_currentPath))
        {
            // 右栏正看着某个分类（图片/回收站…）：刷新只刷右栏这一份，
            // 不能把人扔回一级菜单、也不能顺手重发 file.root（#445）。
            if (_activeCategoryName is not null && MenuList.SelectedItem is RemoteMenuEntry category)
            {
                await OpenMenuAsync(category);
                return;
            }

            await LoadRootsAsync();
            return;
        }

        await LoadPathAsync(_currentPath);
    }

    private void OnEntryRightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // 右键不一定会改变 ListView 的选中项；先按命中的行选中，
        // 这样右键菜单里的重命名/删除/下载都对着用户点的那个文件。
        var item = ItemsControl.ContainerFromElement(EntryList, e.OriginalSource as DependencyObject)
            as ListViewItem;
        if (item?.DataContext is RemoteEntry entry)
        {
            EntryList.SelectedItem = entry;
        }
    }

    private async void OnEntriesKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                if (!string.IsNullOrEmpty(_filterText))
                {
                    FilterText = string.Empty;
                    e.Handled = true;
                }
                return;

            case Key.F2:
                // 改名走输入条：F2 先把它叫出来，不自动执行，避免误改。
                OnRename(this, new RoutedEventArgs());
                e.Handled = true;
                return;

            case Key.A when (Keyboard.Modifiers & ModifierKeys.Control) != 0:
                EntryList.SelectAll();
                e.Handled = true;
                return;

            case Key.Delete:
                if (_selectedEntries.Count > 1)
                {
                    e.Handled = true;
                    OnBatchDelete(this, new RoutedEventArgs());
                }
                else if (SelectedEntry is not null)
                {
                    e.Handled = true;
                    OnDelete(this, new RoutedEventArgs());
                }
                return;

            case Key.Enter:
                if (SelectedEntry is { } selected)
                {
                    e.Handled = true;
                    await OpenEntryAsync(selected);
                }
                return;
        }

        var isBack = e.Key == Key.Back;
        var isAltUp = e.Key == Key.Up && (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        if (!isBack && !isAltUp)
        {
            return;
        }

        e.Handled = true;
        await GoUpLevelAsync();
    }

    private async void OnEntryDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // 只处理真正双击到某一行的动作；双击空白处不拿 SelectedItem 误开文件。
        var container = ItemsControl.ContainerFromElement(EntryList, e.OriginalSource as DependencyObject)
            as ListViewItem;
        if (container?.DataContext is not RemoteEntry entry)
        {
            return;
        }

        await OpenEntryAsync(entry);
    }

    /// <summary>双击和回车共用：目录进目录、相册桶进相册、文件下载后打开。</summary>
    private async Task OpenEntryAsync(RemoteEntry entry)
    {
        _lastClickTicks = Environment.TickCount64;
        _clickPending = true;
        try
        {
            if (entry.IsBucket)
            {
                // 相册桶：官方 album.set
                _clickPending = false;
                IsBusy = true;
                var album = await _host.FileApi.AlbumAsync(entry.BucketKey);
                if (!album.Success || album.Entries.Count == 0)
                {
                    // 和原版一致：album.set 空/失败时退回 file.path.list。
                    _host.Log.Info("Files", $"album.set 失败或为空，回退目录：{entry.RelativePath}");
                    await LoadPathAsync(entry.RelativePath);
                    return;
                }

                ReplaceEntries(album.Entries);
                ClearSelectionState();
                _currentPath = entry.RelativePath;
                _activeCategoryName = null;
                _activeIsRecycleBin = false;
                _atRootMenu = false;
                _totalCount = album.Entries.Count;
                _remaining = 0;
                NotifyMoreChanged();
                RebuildCrumbs("相册 · " + entry.Name);
                StatusText = $"{entry.Name} · {_entries.Count} 项";
                OnPropertyChanged(nameof(CanGoUp));
                OnPropertyChanged(nameof(CanReturnToRoot));
                return;
            }

            if (entry.IsDirectory)
            {
                await LoadPathAsync(entry.RelativePath);
                return;
            }

            // 双击只允许打开 20MB 以内的图片或视频；其他类型/超大文件不下载、不调用系统默认程序。
            var isImage = MediaContentGuard.IsImageExtension(entry.Name);
            var isVideo = MediaContentGuard.IsVideoExtension(entry.Name);
            if (!isImage && !isVideo)
            {
                StatusText = "只能打开 20MB 以内的图片或视频";
                return;
            }

            if (entry.Size > AppHost.MemoryPreviewMaxBytes)
            {
                StatusText = "只能打开 20MB 以内的图片或视频";
                return;
            }

            // ≤20MB 的图片读进内存直接看；内存预览失败只提示，不再自动下载。
            // 视频下载后用内嵌播放器预览；失败同样只提示，不调用系统默认程序。
            if (isImage)
            {
                if (SelectedDevice is not null && await TryMemoryPreviewAsync(entry))
                {
                    return;
                }

                StatusText = "预览失败，请下载查看";
                return;
            }

            DownloadEntry(entry, openWhenDone: true);
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Files", ex, $"打开 {LogSensitive.Text(entry.Name)} 失败");
            StatusText = "打开失败";
        }
        finally
        {
            IsBusy = false;
            UpdateEmpty();
        }
    }

    /// <summary>
    /// 换目录/换分类时把选中彻底清掉。不靠 ListView 自己刷：条目整批替换时
    /// 选中事件有时不落，详情面板就会留着上一个目录的文件名。
    /// </summary>
    private void ClearSelectionState()
    {
        // 目录换了/列表重列了：落点高亮跟着作废，不然描的是上一个目录的行。
        ClearDropTarget();

        if (EntryList is not null && EntryList.SelectedItems.Count > 0)
        {
            EntryList.SelectedItems.Clear();
        }

        _selectedEntries.Clear();
        SelectedEntry = null;
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasBatchSelection));
        OnPropertyChanged(nameof(BatchText));
        OnPropertyChanged(nameof(CanDownload));
    }

    private void OnEntrySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedEntries.Clear();
        foreach (var item in EntryList.SelectedItems)
        {
            if (item is RemoteEntry entry)
            {
                _selectedEntries.Add(entry);
            }
        }

        // 单条操作仍以「最后选中的那一项」为准（重命名/详情用它）。
        SelectedEntry = EntryList.SelectedItem as RemoteEntry;
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasBatchSelection));
        OnPropertyChanged(nameof(BatchText));
        OnPropertyChanged(nameof(CanDownload));
        UpdateSummary();
    }

    // ── 上传 / 下载 ─────────────────────────────────────────────────────

    private void OnUpload(object sender, RoutedEventArgs e)
    {
        if (SelectedDevice is null)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "选择要发送到手机的文件",
            Multiselect = true,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var remoteDir = string.IsNullOrEmpty(_currentPath) ? _rootPath : _currentPath;
        var queued = 0;
        foreach (var file in dialog.FileNames)
        {
            try
            {
                _host.Transfers.EnqueueUpload(SelectedDevice, file, remoteDir);
                queued++;
            }
            catch (Exception ex)
            {
                _host.Log.Exception("Files", ex, $"加入上传队列失败：{file}");
            }
        }

        var folderName = remoteDir.Replace('\\', '/').TrimEnd('/');
        folderName = folderName[(folderName.LastIndexOf('/') + 1)..];
        StatusText = queued == 0
            ? "没有可上传的文件"
            : $"已加入上传队列：{queued} 个 → {(folderName.Length == 0 ? "手机存储" : folderName)}";
        OnPropertyChanged(nameof(Transfers));
        OnPropertyChanged(nameof(HasTransfers));
    }

    // ── 拖拽上传 ────────────────────────────────────────────────────────

    /// <summary>没手动选设备时也能拖：退到当前已连接/已知的那台手机。</summary>
    private DeviceInfo? DropTargetDevice() =>
        SelectedDevice
        ?? _host.Devices.All.FirstOrDefault(d => d.IsConnected)
        ?? _host.Devices.All.FirstOrDefault(d => d.IsPhone);

    private void OnFileDragOver(object sender, DragEventArgs e)
    {
        var accepts = e.Data.GetDataPresent(DataFormats.FileDrop) && DropTargetDevice() is not null;
        e.Effects = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (!accepts)
        {
            ClearDropHint();
            ClearDropTarget();
            return;
        }

        // 悬停时就说清「会传到哪」——之前拖进来的落点是隐形的，用户只能事后去手机里翻。
        var (_, label) = ResolveDropDirectory(e);
        ShowDropHint($"松开即上传到「{label}」");
        UpdateDropTarget(e);
    }

    /// <summary>把当前落点那一行描出来（只认文件夹行；文件行/空白处不打标记）。</summary>
    private void UpdateDropTarget(DragEventArgs e)
    {
        var container = ContainerUnderDrop(e);
        var want = container is not null && EntryUnderDrop(e) is { IsDirectory: true };

        if (want && !ReferenceEquals(container, _dropTargetRow))
        {
            ClearDropTarget();
            _dropTargetRow = container!;
            DropMarker.SetIsDropTarget(_dropTargetRow, true);
        }
        else if (!want)
        {
            ClearDropTarget();
        }
    }

    private void ClearDropTarget()
    {
        if (_dropTargetRow is null)
        {
            return;
        }

        DropMarker.SetIsDropTarget(_dropTargetRow, false);
        _dropTargetRow = null;
    }

    private void OnFileDragLeave(object sender, DragEventArgs e)
    {
        ClearDropHint();
        ClearDropTarget();
    }

    private void ShowDropHint(string hint)
    {
        if (string.Equals(_dropHint, hint, StringComparison.Ordinal))
        {
            return;
        }

        if (_dropHint.Length == 0)
        {
            _dropHintRestore = _deviceHint;
        }

        _dropHint = hint;
        SetDeviceHint(hint);
    }

    private void ClearDropHint()
    {
        if (_dropHint.Length == 0)
        {
            return;
        }

        _dropHint = string.Empty;
        SetDeviceHint(_dropHintRestore);
        _dropHintRestore = string.Empty;
    }

    /// <summary>
    /// 这次拖放到底传到哪：
    /// ① 落在某个文件夹行上 → 传进那个文件夹（和资源管理器一致，也是官方文件页的行为）；
    /// ② 在真实目录里 → 当前目录；
    /// ③ 在分类视图（图片/下载文件夹/回收站/最近文件…）里 → 分类没有真实路径，落到手机存储根。
    /// </summary>
    private (string Directory, string Label) ResolveDropDirectory(DragEventArgs e)
    {
        if (EntryUnderDrop(e) is { IsDirectory: true } folder
            && !string.IsNullOrWhiteSpace(folder.RelativePath))
        {
            return (folder.RelativePath.Replace('\\', '/').TrimEnd('/'), folder.Name);
        }

        if (!string.IsNullOrEmpty(_currentPath))
        {
            var trimmed = _currentPath.Replace('\\', '/').TrimEnd('/');
            var name = trimmed[(trimmed.LastIndexOf('/') + 1)..];
            return (trimmed, string.IsNullOrEmpty(name) ? "手机存储" : name);
        }

        var label = string.IsNullOrEmpty(_activeCategoryName)
            ? "手机存储"
            : $"{_activeCategoryName} → 手机存储根目录";
        return (_rootPath.TrimEnd('/'), label);
    }

    /// <summary>命中测试：拖放下方是不是某一行（行上才有 <see cref="RemoteEntry"/> 上下文）。</summary>
    private RemoteEntry? EntryUnderDrop(DragEventArgs e)
        => ContainerUnderDrop(e) is { DataContext: RemoteEntry entry } ? entry : null;

    /// <summary>拖放位置对应的列表行容器（可能为 null：空白处、列头、列表外）。</summary>
    private ListViewItem? ContainerUnderDrop(DragEventArgs e)
    {
        try
        {
            var node = EntryList.InputHitTest(e.GetPosition(EntryList)) as DependencyObject;
            while (node is not null)
            {
                if (node is ListViewItem item)
                {
                    return item;
                }

                node = VisualTreeHelper.GetParent(node);
            }
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Files", ex, "拖拽命中测试失败");
        }

        return null;
    }

    private void OnFileDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        ClearDropHint();
        ClearDropTarget();

        var device = DropTargetDevice();
        if (device is null || e.Data.GetData(DataFormats.FileDrop) is not string[] files)
        {
            return;
        }

        var (remoteDir, label) = ResolveDropDirectory(e);
        var count = 0;
        var folders = 0;
        foreach (var file in files)
        {
            // 拖整个文件夹需要先在手机上递归建目录再逐个传，官方这一层也没做；说清楚比静默丢掉好。
            if (Directory.Exists(file))
            {
                folders++;
                continue;
            }

            if (!File.Exists(file))
            {
                continue;
            }

            try
            {
                _host.Transfers.EnqueueUpload(device, file, remoteDir);
                count++;
            }
            catch (Exception ex)
            {
                _host.Log.Exception("Files", ex, $"拖拽上传入队失败：{file}");
            }
        }

        _host.Log.Info("Files",
            $"拖拽上传：{count} 个入队，目标 {device.DisplayName}（{device.Address}），目录 {remoteDir}");

        StatusText = count switch
        {
            0 => "没有可上传的文件",
            _ => $"已加入上传队列：{count} 个 → {label}",
        };

        if (folders > 0)
        {
            SetDeviceHint(folders == 1
                ? "文件夹没有上传：暂不支持拖整个文件夹，请拖它里面的文件。"
                : $"{folders} 个文件夹没有上传：暂不支持拖整个文件夹，请拖里面的文件。");
        }

        OnPropertyChanged(nameof(Transfers));
        OnPropertyChanged(nameof(HasTransfers));
    }

    private void OnDownload(object sender, RoutedEventArgs e)
    {
        if (SelectedEntry is { } entry)
        {
            DownloadEntry(entry, openWhenDone: false);
        }
    }

    private void DownloadEntry(RemoteEntry entry, bool openWhenDone)
    {
        if (SelectedDevice is null || entry.IsDirectory)
        {
            return;
        }

        try
        {
            var task = _host.Transfers.EnqueueDownload(
                SelectedDevice,
                entry,
                localDirectory: null,
                official: true,
                remoteFileId: entry.FileId);

            if (openWhenDone)
            {
                _openWhenDone.Add(task.Id);
            }

            StatusText = $"已加入下载队列：{entry.Name}";
            OnPropertyChanged(nameof(Transfers));
            OnPropertyChanged(nameof(HasTransfers));
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Files", ex, $"下载 {LogSensitive.Text(entry.Name)} 失败");
            StatusText = "下载失败";
        }
    }

    /// <summary>双击能进内存预览的图片类型（含 HEIC/HEIF/AVIF，Core 自带 libheif 解码）。</summary>
    private static bool IsPreviewableImage(RemoteEntry entry)
        => MediaContentGuard.IsImageExtension(entry.Name);

    /// <summary>
    /// 内存预览：≤20MB 的图片整段读进内存开预览窗，一个字节都不落盘。
    /// 进度写状态栏；内容校验失败或网络等失败只提示“预览失败，请下载查看”，不再自动回退下载。
    /// </summary>
    private async Task<bool> TryMemoryPreviewAsync(RemoteEntry entry)
    {
        try
        {
            StatusText = $"正在读取预览：{entry.Name}…";
            var lastPct = -1;
            var bytes = await _host.DownloadPreviewBytesAsync(entry, (done, total) =>
            {
                if (total <= 0)
                {
                    return;
                }

                var pct = (int)(done * 100 / total);
                if (pct == lastPct)
                {
                    return;
                }

                lastPct = pct;
                Dispatcher.BeginInvoke(() => StatusText = $"正在读取预览：{entry.Name}… {pct}%");
            }, CancellationToken.None);

            if (!MediaContentGuard.TryValidateBytes(bytes, entry.Name, out _, out var invalidReason))
            {
                _host.Log.Warn("Files", $"已阻止预览 {LogSensitive.Text(entry.Name)}：{invalidReason}");
                StatusText = "预览失败，请下载查看";
                return true;
            }

            // 当前视图（排序/过滤后）里可内存预览的图片序列快照，供 ←→ / 两侧按钮换图。
            var seq = new List<RemoteEntry>();
            foreach (var item in _view)
            {
                if (item is RemoteEntry e && !e.IsDirectory && !e.IsBucket
                    && IsPreviewableImage(e) && e.Size <= AppHost.MemoryPreviewMaxBytes)
                {
                    seq.Add(e);
                }
            }

            var cur = seq.IndexOf(entry);
            if (cur < 0)
            {
                seq.Add(entry);
                cur = seq.Count - 1;
            }

            PreviewSource MakeSource(RemoteEntry e, int i, byte[]? data) => new()
            {
                Name = e.Name,
                Bytes = data,
                Size = e.Size,
                Index = i,
                Count = seq.Count,
                Save = () => DownloadEntry(e, openWhenDone: false),
            };

            Func<int, Task<PreviewSource?>>? neighbor = null;
            if (seq.Count > 1)
            {
                neighbor = async offset =>
                {
                    var j = cur + offset;
                    if (j < 0 || j >= seq.Count)
                    {
                        return null;
                    }

                    var target = seq[j];
                    try
                    {
                        var data = await _host.DownloadPreviewBytesAsync(target, null, CancellationToken.None);
                        if (!MediaContentGuard.TryValidateBytes(data, target.Name, out _, out var invalidReason))
                        {
                            _host.Log.Warn("Files", $"已阻止切换预览 {LogSensitive.Text(target.Name)}：{invalidReason}");
                            await Dispatcher.BeginInvoke(() => StatusText = "预览失败，请下载查看");
                            return null;
                        }

                        cur = j;
                        return MakeSource(target, j, data);
                    }
                    catch (Exception ex)
                    {
                        _host.Log.Exception("Files", ex, $"预览切换 {target.Name} 失败");
                        // 下载续体可能在线程池线程上，回 UI 线程写状态栏；await 消 CS4014 且保证写完再返回。
                        await Dispatcher.BeginInvoke(() => StatusText = "预览失败，请下载查看");
                        return null;
                    }
                };
            }

            PreviewWindow.Show(MakeSource(entry, cur, bytes), neighbor);
            StatusText = $"内存预览：{entry.Name}（未落盘）";
            return true;
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Files", ex, $"内存预览 {LogSensitive.Text(entry.Name)} 失败");
            StatusText = "预览失败，请下载查看";
            return false;
        }
    }

    private void OnDownloadCompletedOpen(TransferTask task)
    {
        if (!_openWhenDone.Remove(task.Id))
        {
            return;
        }

        if (task.State != TransferState.Completed || string.IsNullOrEmpty(task.LocalPath))
        {
            StatusText = "预览失败，请下载查看";
            return;
        }

        OpenLocalFile(task.LocalPath);
    }

    private void OnOpenTransferFile(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TransferTask task } && !string.IsNullOrWhiteSpace(task.LocalPath))
        {
            OpenLocalFile(task.LocalPath);
        }
    }

    private void OnRevealTransferFile(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TransferTask task } || string.IsNullOrWhiteSpace(task.LocalPath))
        {
            return;
        }

        try
        {
            if (File.Exists(task.LocalPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{task.LocalPath}\"")
                {
                    UseShellExecute = true,
                });
            }
            else
            {
                OpenFolder(_host.Settings.Current.DownloadFolder, "下载目录");
            }
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Files", ex, "定位下载文件失败");
        }
    }

    private void OpenLocalFile(string path)
    {
        try
        {
            // 只允许 ≤20MB 的图片/视频走内嵌预览；不再按扩展名用系统默认程序打开任意下载文件。
            if (!MediaContentGuard.ValidateLocalMedia(path, out _, out var invalidReason))
            {
                _host.Log.Warn("Files", $"拒绝打开 {LogSensitive.Text(path)}：{invalidReason}");
                StatusText = "预览失败，请下载查看";
                return;
            }

            PreviewWindow.Show(path);
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Files", ex, $"打开本地文件失败：{LogSensitive.Text(path)}");
        }
    }

    private void OnCancelTransfer(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TransferTask task })
        {
            return;
        }

        if (task.IsFinished)
        {
            _host.Transfers.Remove(task.Id);
        }
        else
        {
            _host.Transfers.Cancel(task.Id);
        }
    }

    private void OnClearFinished(object sender, RoutedEventArgs e)
    {
        _host.Transfers.ClearFinished();
        OnPropertyChanged(nameof(HasTransfers));
    }

    // ── 写操作 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 新建/重命名共用一个输入条：点按钮先把输入条叫出来，填完按「确定」（或回车）才真正下发。
    /// 输入条不在平时占位，列表上方就不会挂着一个来路不明的空框。
    /// </summary>
    private enum NameEditKind
    {
        None,
        Create,
        Rename,
    }

    private NameEditKind _nameEditKind;

    public bool ShowNameEditor => _nameEditKind != NameEditKind.None;

    public string NameEditorWatermark => _nameEditKind == NameEditKind.Create ? "新文件夹名" : "新名称";

    private void BeginNameEdit(NameEditKind kind, string seed)
    {
        _nameEditKind = kind;
        EditName = seed;
        StatusText = kind == NameEditKind.Create
            ? "填新文件夹名，回车确定（Esc 取消）"
            : "改好后回车确定（Esc 取消）";
        OnPropertyChanged(nameof(ShowNameEditor));
        OnPropertyChanged(nameof(NameEditorWatermark));

        // 输入条刚从 Collapsed 变 Visible，这一帧还拿不到焦点，放到布局之后再抢。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            RenameBox.Focus();
            RenameBox.SelectAll();
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void CancelNameEdit()
    {
        _nameEditKind = NameEditKind.None;
        OnPropertyChanged(nameof(ShowNameEditor));
    }

    private async void OnCreateFolder(object sender, RoutedEventArgs e)
    {
        if (!HasDevice)
        {
            StatusText = "先连接一台手机";
            return;
        }

        BeginNameEdit(NameEditKind.Create, string.Empty);
    }

    private void OnRename(object sender, RoutedEventArgs e)
    {
        if (SelectedEntry is not { } entry)
        {
            return;
        }

        BeginNameEdit(NameEditKind.Rename, entry.Name);
    }

    private void OnCancelNameEdit(object sender, RoutedEventArgs e) => CancelNameEdit();

    private async void OnNameEditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await CommitNameEditAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelNameEdit();
        }
    }

    private async void OnCommitNameEdit(object sender, RoutedEventArgs e) => await CommitNameEditAsync();

    private async Task CommitNameEditAsync()
    {
        if (_nameEditKind == NameEditKind.None)
        {
            return;
        }

        var kind = _nameEditKind;
        var name = EditName.Trim();
        if (string.IsNullOrEmpty(name))
        {
            StatusText = kind == NameEditKind.Create ? "先填文件夹名再确定" : "先填新名字再确定";
            return;
        }

        if (kind == NameEditKind.Rename)
        {
            if (SelectedEntry is not { } entry)
            {
                CancelNameEdit();
                return;
            }

            CancelNameEdit();
            await RunOperateAsync(() => _host.FileApi.RenameAsync(entry.RelativePath, name),
                $"重命名「{entry.Name}」→「{name}」");
            return;
        }

        var parent = string.IsNullOrEmpty(_currentPath) ? _rootPath : _currentPath;
        CancelNameEdit();
        await RunOperateAsync(() => _host.FileApi.CreateFolderAsync(parent, name), $"新建文件夹「{name}」");
    }

    /// <summary>
    /// 删除前统一校验：目标必须仍在当前列表、设备未切换、路径是手机共享存储内合法子路径；
    /// 普通视图下必须是当前目录的直接子项，回收站视图必须带 recycleId。任何一项不满足都不发删除请求。
    /// </summary>
    private bool TryValidateDeleteTarget(RemoteEntry? entry, out string safePath, out string reason)
    {
        safePath = string.Empty;
        reason = string.Empty;

        if (entry is null)
        {
            reason = "没有选中要删除的文件，已取消";
            return false;
        }

        if (!HasDevice || SelectedDevice is null)
        {
            reason = "先连接一台手机，已取消删除";
            return false;
        }

        if (!_entries.Contains(entry))
        {
            reason = "列表已刷新，目标不在当前列表里，已取消删除";
            return false;
        }

        if (entry.IsBucket)
        {
            reason = "相册桶不能直接删除，请进入相册后选择具体文件";
            return false;
        }

        if (!PhoneFileDeleteGuard.TryValidateDeletePath(entry.RelativePath, out var normalized, out reason))
        {
            return false;
        }

        if (!_activeIsRecycleBin && !string.IsNullOrEmpty(_currentPath))
        {
            var current = _currentPath.TrimEnd('/');
            var parent = PhoneFileDeleteGuard.GetParentPath(normalized);
            if (!string.Equals(parent, current, StringComparison.Ordinal))
            {
                reason = "目标不在当前目录，已取消删除";
                return false;
            }
        }

        if (_activeIsRecycleBin && string.IsNullOrWhiteSpace(entry.RecycleId))
        {
            reason = "回收站条目缺少 recycleId，已阻止彻底删除";
            return false;
        }

        safePath = normalized;
        return true;
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if (IsBusy)
        {
            StatusText = "正在处理其他操作，请稍后再试";
            return;
        }

        if (SelectedEntry is not { } entry)
        {
            return;
        }

        if (!TryValidateDeleteTarget(entry, out var safePath, out var guardReason))
        {
            StatusText = guardReason;
            return;
        }

        var deviceId = SelectedDevice?.Id;
        var isRecycle = _activeIsRecycleBin;
        var isFolder = entry.IsDirectory && !entry.IsBucket;
        var actionWord = isRecycle ? "彻底删除" : "移到回收站";
        var title = isRecycle
            ? $"彻底删除「{entry.Name}」？"
            : (isFolder ? $"删除文件夹「{entry.Name}」？" : $"删除「{entry.Name}」？");
        var message = isRecycle
            ? "该条目来自手机回收站，彻底删除后无法恢复。"
            : isFolder
                ? "该文件夹及其内部所有内容都会被移入手机回收站（可在手机回收站恢复）。"
                : "该文件会被移入手机回收站（可在手机回收站恢复）。";

        if (!ConfirmWindow.Ask(title, message, okText: actionWord, safeDefault: true))
        {
            return;
        }

        // 文件夹或回收站彻底删除：再加一道确认，防止连点/误触。
        if ((isRecycle || isFolder)
            && !ConfirmWindow.Ask(
                "再次确认删除？",
                $"请再次确认：即将{actionWord}「{entry.Name}」。{(isRecycle ? "彻底删除后无法恢复。" : "文件夹内含内容会一起移入回收站。")}",
                okText: actionWord,
                safeDefault: true))
        {
            return;
        }

        if (!string.Equals(SelectedDevice?.Id, deviceId, StringComparison.Ordinal))
        {
            StatusText = "设备已切换，已取消删除";
            return;
        }

        // 弹窗期间列表/选择可能被后台刷新，操作前再校验一次。
        if (!TryValidateDeleteTarget(entry, out safePath, out guardReason))
        {
            StatusText = guardReason;
            return;
        }

        if (IsBusy)
        {
            return;
        }

        var label = $"{actionWord}「{entry.Name}」";
        await RunOperateAsync(
            () => _host.FileApi.DeleteAsync(safePath, isRecycle ? entry.RecycleId : null),
            label);
    }

    /// <summary>
    /// 批量下载：逐条入队（队列本身是串行处理的），只挑文件，目录和相册桶跳过。
    /// </summary>
    private void OnBatchDownload(object sender, RoutedEventArgs e)
    {
        var files = _selectedEntries.Where(entry => !entry.IsDirectory && !entry.IsBucket).ToList();
        if (files.Count == 0)
        {
            StatusText = "选中的都是文件夹，没有可下载的文件";
            return;
        }

        foreach (var entry in files)
        {
            DownloadEntry(entry, openWhenDone: false);
        }

        StatusText = $"已加入下载队列：{files.Count} 个文件";
    }

    /// <summary>
    /// 批量删除：串行下发。并发轰手机时 file.operate 会互相顶掉（手机侧一次只处理一条），
    /// 所以宁可慢一点，把失败项汇总出来。
    /// </summary>
    private async void OnBatchDelete(object sender, RoutedEventArgs e)
    {
        if (IsBusy)
        {
            StatusText = "正在处理其他操作，请稍后再试";
            return;
        }

        var targets = _selectedEntries.Distinct().ToList();
        if (targets.Count == 0)
        {
            return;
        }

        foreach (var entry in targets)
        {
            if (!TryValidateDeleteTarget(entry, out _, out var reason))
            {
                StatusText = $"未删除任何项目：{reason}";
                return;
            }
        }

        var deviceId = SelectedDevice?.Id;
        var isRecycle = _activeIsRecycleBin;
        var folderCount = targets.Count(e => e.IsDirectory);
        var preview = string.Join("、", targets.Take(5).Select(e => e.Name))
                      + (targets.Count > 5 ? $" 等共 {targets.Count} 项" : string.Empty);
        var actionWord = isRecycle ? "彻底删除" : "移到回收站";
        var firstMessage = isRecycle
            ? $"所选 {targets.Count} 项来自手机回收站，彻底删除后无法恢复。\n{preview}"
            : $"所选 {targets.Count} 项（含 {folderCount} 个文件夹）将移入手机回收站，可在手机回收站恢复。\n{preview}";

        if (!ConfirmWindow.Ask(
                $"将{actionWord}选中的 {targets.Count} 项？",
                firstMessage,
                okText: actionWord,
                safeDefault: true))
        {
            return;
        }

        // 回收站彻底删除、批量较大或含文件夹：再加一道确认。
        if ((isRecycle || targets.Count >= 10 || folderCount > 0)
            && !ConfirmWindow.Ask(
                "再次确认删除？",
                $"请再次确认：即将{actionWord} {targets.Count} 项（含 {folderCount} 个文件夹）。"
                + (isRecycle ? "此操作无法恢复。" : "可在手机回收站恢复。"),
                okText: actionWord,
                safeDefault: true))
        {
            return;
        }

        if (!string.Equals(SelectedDevice?.Id, deviceId, StringComparison.Ordinal))
        {
            StatusText = "设备已切换，已取消删除";
            return;
        }

        foreach (var entry in targets)
        {
            if (!TryValidateDeleteTarget(entry, out _, out var reason))
            {
                StatusText = $"目标列表已变化，已取消整批删除：{reason}";
                return;
            }
        }

        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        var finalStatus = string.Empty;
        var ok = 0;
        var failed = new List<string>();
        try
        {
            foreach (var entry in targets)
            {
                if (!string.Equals(SelectedDevice?.Id, deviceId, StringComparison.Ordinal))
                {
                    failed.Add("设备连接已变化，剩余项目未执行");
                    break;
                }

                if (!TryValidateDeleteTarget(entry, out var safePath, out var reason))
                {
                    failed.Add($"{entry.Name}（{reason}）");
                    continue;
                }

                try
                {
                    var result = await _host.FileApi.DeleteAsync(safePath, isRecycle ? entry.RecycleId : null);
                    if (result.Success)
                    {
                        ok++;
                    }
                    else
                    {
                        failed.Add(entry.Name);
                    }
                }
                catch (Exception ex)
                {
                    failed.Add(entry.Name);
                    _host.Log.Exception("Files", ex, $"批量删除 {LogSensitive.Text(entry.Name)} 失败");
                }

                StatusText = $"正在删除… {ok + failed.Count} / {targets.Count}";
            }
        }
        finally
        {
            IsBusy = false;
            var doneText = isRecycle ? "已彻底删除" : "已移入回收站";
            finalStatus = failed.Count == 0
                ? $"{doneText} {ok} 项"
                : $"{doneText} {ok} 项，{failed.Count} 项失败：{string.Join("、", failed.Take(3))}";
            await ReloadCurrentViewAsync();
            StatusText = finalStatus;
        }
    }

    private void OnClearSelection(object sender, RoutedEventArgs e) => EntryList.UnselectAll();

    private void OnToggleDetails(object sender, RoutedEventArgs e) => ShowDetails = !ShowDetails;

    /// <summary>目录页重读当前目录；分类页/相册页重读当前菜单（没有文件系统路径可读）。</summary>
    private async Task ReloadCurrentViewAsync()
    {
        if (!string.IsNullOrEmpty(_currentPath))
        {
            await LoadPathAsync(_currentPath);
            return;
        }

        if (MenuList.SelectedItem is RemoteMenuEntry menu)
        {
            await LoadCategoryAsync(menu);
        }
    }

    private async Task RunOperateAsync(Func<Task<FileApiResult>> operation, string label)
    {
        IsBusy = true;
        var finalStatus = string.Empty;
        try
        {
            var result = await operation();
            finalStatus = result.Success ? $"{label}：完成" : $"{label}：失败（{result.Error ?? "未知错误"}）";
        }
        catch (Exception ex)
        {
            finalStatus = $"{label}：失败";
            _host.Log.Exception("Files", ex, "文件操作失败：" + LogSensitive.Text(label));
        }
        finally
        {
            IsBusy = false;
            // 目录、分类（图片/回收站…）都要重读，避免删除/重命名后还留着旧条目被再次操作。
            await ReloadCurrentViewAsync();
            StatusText = finalStatus;
        }
    }

    // ── 内部 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 设备发现一次刷新可能连发好几条 Changed；这里合并成一次，避免 UI 线程被
    /// 一串 ReloadDevices 占满，也避免重复触发目录读取。
    /// </summary>
    private void ScheduleReloadDevices()
    {
        if (_reloadPending)
        {
            return;
        }

        _reloadPending = true;
        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Background,
            new Action(() =>
            {
                _reloadPending = false;
                ReloadDevices();
            }));
    }

    private void ReloadDevices()
    {
        var keep = SelectedDevice?.Id;
        var wanted = _host.Devices.All
            .Where(d => d.IsPhone)
            .OrderByDescending(d => d.IsConnected)
            .ThenByDescending(d => d.IsOnline)
            .ToList();

        _reloadingDevices = true;
        try
        {
            Devices.Clear();
            foreach (var device in wanted)
            {
                Devices.Add(device);
            }

            // 直接写字段，不走 SelectedDevice setter：清空 Items 时 WPF 会
            // 先把 SelectedItem 绑成 null，再重新选中，走过去就是两次 LoadRootsAsync。
            _selectedDevice = wanted.FirstOrDefault(d => d.Id == keep) ?? wanted.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedDevice));
        }
        finally
        {
            _reloadingDevices = false;
        }

        // 只有真的换了手机才重新读一级菜单；同一台设备的心跳刷新不动当前目录。
        if (!string.Equals(keep, _selectedDevice?.Id, StringComparison.Ordinal))
        {
            _ = LoadRootsAsync();
        }

        OnPropertyChanged(nameof(DeviceStateText));
        OnPropertyChanged(nameof(HasDevice));
    }

    private void UpdateEmpty()
    {
        // 读目录时列表上面已经盖了一层「正在读取手机目录…」，空态再显示就和它叠字了。
        var filtering = !string.IsNullOrEmpty(_filterText) && _view.Count == 0 && _entries.Count > 0;
        EmptyState.Visibility = !IsBusy && _view.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = filtering ? "没有匹配「" + _filterText + "」的文件" : "当前没有可显示的文件";
    }

    private void OpenFolder(string folder, string label)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _host.Log.Exception("Files", ex, $"打开{label}失败");
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>文件页的排序列。</summary>
public enum FileSortKey
{
    Name,
    Size,
    Time,
}

/// <summary>面包屑的一段。每次换目录整条重建，不复用对象。</summary>
public sealed class FileCrumb
{
    public string Name { get; set; } = string.Empty;

    /// <summary>点这一段要跳到的目录；分类页/相册页没有路径，留空。</summary>
    public string Path { get; set; } = string.Empty;

    public bool IsLast { get; set; }

    public bool HasSeparator { get; set; }

    public FontWeight Weight { get; set; } = FontWeights.Normal;
}

/// <summary>
/// 列表排序：目录（含相册桶）恒在最前，再按当前列比较；同值回落到名称，保证顺序稳定。
/// 比较器读宿主的当前列，所以点表头时换一个实例再 Refresh 即可。
/// </summary>
internal sealed class EntrySortComparer : IComparer
{
    private readonly FilesView _owner;

    public EntrySortComparer(FilesView owner) => _owner = owner;

    public int Compare(object? x, object? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is not RemoteEntry a)
        {
            return -1;
        }

        if (y is not RemoteEntry b)
        {
            return 1;
        }

        var aFolder = a.IsDirectory || a.IsBucket;
        var bFolder = b.IsDirectory || b.IsBucket;
        if (aFolder != bFolder)
        {
            return aFolder ? -1 : 1;
        }

        var cmp = _owner.SortKey switch
        {
            FileSortKey.Size => SortSize(a).CompareTo(SortSize(b)),
            FileSortKey.Time => a.Modified.CompareTo(b.Modified),
            _ => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase),
        };

        if (cmp == 0)
        {
            cmp = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        }

        return _owner.SortDescending ? -cmp : cmp;

        // 相册桶没有字节数，用条目数当「大小」，排序不塌。
        static long SortSize(RemoteEntry entry) => entry.IsBucket ? entry.Count : entry.Size;
    }
}



