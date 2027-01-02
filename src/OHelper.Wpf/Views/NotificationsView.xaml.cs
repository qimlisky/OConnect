using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OHelper.Core.Models;
using OHelper.Core.Net;
using OHelper.Wpf.Hosting;
using OHelper.Wpf.ViewModels;

namespace OHelper.Wpf.Views;

/// <summary>
/// 通知页。数据 = Core 的 NotificationCenter（手机官方通道推来的通知会进这里；
/// 启动时从本机加密通知记录加载历史，清空会同时清列表和记录）。
/// 测试通知只在本地塞一条，方便先确认列表和计数，不写入记录。
/// </summary>
public partial class NotificationsView : UserControl, INotifyPropertyChanged
{
    private readonly AppHost _host = AppHost.Current;

    /// <summary>从手机获取到的应用列表：key = 包名，value = 显示名。</summary>
    private readonly Dictionary<string, string> _phoneApps = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _appsCts;
    private bool _phoneAppsLoading;
    private bool _phoneAppsFetched;

    /// <summary>当前过滤列表里显示的全部应用 key，供「全选」使用。</summary>
    private List<string> _visibleFilterKeys = new();

    public SettingsViewModel Settings { get; }

    public NotificationsView(SettingsViewModel settings)
    {
        Settings = settings;
        InitializeComponent();
        DataContext = this;

        // 页面实例会在主窗口收起时被丢掉（不缓存）；丢掉前由 ShellWindow 调 DetachHost() 退订，
        // 否则 Core 的通知集合会一直攥着这个页面。切分区不调，订阅照常工作。
        Items.CollectionChanged += OnItemsChanged;

        TestCommand = new RelayCommand(AddTestNotice);
        ClearCommand = new RelayCommand(Clear);
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        RebuildAppFilters();
        if (!_phoneAppsFetched && !_phoneAppsLoading)
        {
            await LoadPhoneAppsAsync();
        }
    }

    /// <summary>页面实例被丢弃前调用：退掉通知集合的订阅，取消还在路上的应用列表请求。</summary>
    public void DetachHost()
    {
        Items.CollectionChanged -= OnItemsChanged;
        _appsCts?.Cancel();
    }

    private void OnItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(HasItems));
        RebuildAppFilters();
    }

    private void RebuildAppFilters()
    {
        if (AppFilterList is null)
        {
            return;
        }

        var settings = _host.Settings.Current;
        var whitelist = string.Equals(settings.NoticeFilterMode, NoticeFilterModes.Whitelist,
            StringComparison.OrdinalIgnoreCase);

        var apps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // 手机应用列表优先：通知页要能选所有装在手机上的应用，而不只是发过通知的。
        foreach (var pair in _phoneApps)
        {
            apps[pair.Key] = pair.Value;
        }

        foreach (var pair in _host.SeenNoticeApps())
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
            {
                continue;
            }

            if (!apps.TryGetValue(pair.Key, out var existing)
                || string.IsNullOrWhiteSpace(existing)
                || string.Equals(existing, pair.Key, StringComparison.OrdinalIgnoreCase))
            {
                apps[pair.Key] = pair.Value;
            }
        }

        foreach (var item in Items)
        {
            var key = !string.IsNullOrWhiteSpace(item.PackageName) ? item.PackageName.Trim() : item.AppName.Trim();
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            var display = string.IsNullOrWhiteSpace(item.DisplayAppName) ? key : item.DisplayAppName;
            if (!apps.TryGetValue(key, out var existing)
                || string.IsNullOrWhiteSpace(existing)
                || string.Equals(existing, key, StringComparison.OrdinalIgnoreCase))
            {
                apps[key] = display;
            }
        }

        // 已经写进黑/白名单、静音表或额外记录表的 key，即使本机还没「见过」也要显示出来，方便取消。
        foreach (var key in settings.NoticeFilterApps
                     .Concat(settings.NoticeMutedApps)
                     .Concat(settings.NoticeRecordApps))
        {
            if (string.IsNullOrWhiteSpace(key) || apps.ContainsKey(key))
            {
                continue;
            }

            var resolved = NoticeApps.Resolve(string.Empty, key);
            apps[key] = string.IsNullOrWhiteSpace(resolved) ? key : resolved;
        }

        _visibleFilterKeys = apps.Keys.ToList();
        UpdateFilterEntryState(apps.Count);

        BlacklistRadio.IsChecked = !whitelist;
        WhitelistRadio.IsChecked = whitelist;
        FilterModeHint.Text = whitelist
            ? "白名单模式：只有勾选「允许通知」的应用会进入通知列表并提醒，其余应用全部不通知；名单为空时所有应用都不通知。勾了「额外记录」的应用即使不在白名单，也只会写入通知记录并显示在列表，不弹窗、不响铃。"
            : "黑名单模式：勾选「不通知」的应用不会进入通知列表、不弹通知、也不响通知；名单为空时所有应用都正常通知。勾了「额外记录」的应用即使被「不通知」挡住，也会写入通知记录并显示在列表，但不弹窗、不响铃。";

        AppFilterList.Children.Clear();
        NoAppsHint.Visibility = apps.Count == 0 && !_phoneAppsLoading
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 常见聊天软件固定置顶，其余按显示名排序；这样微信 / QQ 不用在长列表里翻。
        foreach (var pair in apps
                     .OrderBy(p => NoticeApps.ChatRank(p.Key))
                     .ThenBy(p => p.Value, StringComparer.CurrentCulture))
        {
            var key = pair.Key;
            var inFilter = settings.NoticeFilterApps.Any(
                m => string.Equals(m, key, StringComparison.OrdinalIgnoreCase));
            var mutedNow = settings.NoticeMutedApps.Any(
                m => string.Equals(m, key, StringComparison.OrdinalIgnoreCase));
            var recordNow = settings.NoticeRecordApps.Any(
                m => string.Equals(m, key, StringComparison.OrdinalIgnoreCase));

            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = string.Equals(pair.Value, key, StringComparison.OrdinalIgnoreCase)
                    ? key
                    : $"{pair.Value}  ·  {key}",
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var filterToggle = new CheckBox
            {
                Content = whitelist ? "允许通知" : "不通知",
                IsChecked = inFilter,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = key,
                Margin = new Thickness(12, 0, 12, 0),
            };
            filterToggle.Click += OnNoticeFilterToggle;

            var muteToggle = new CheckBox
            {
                Content = "静音（仅进列表）",
                IsChecked = mutedNow,
                IsEnabled = whitelist ? inFilter : !inFilter,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = key,
            };
            muteToggle.Click += OnMuteToggle;

            var recordToggle = new CheckBox
            {
                Content = "额外记录",
                IsChecked = recordNow,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = key,
                Margin = new Thickness(12, 0, 0, 0),
                ToolTip = "即使这个应用被设为不通知/不在白名单，也把通知内容写进通知记录并显示在列表（只记录，不弹窗不响铃）",
            };
            recordToggle.Click += OnRecordToggle;

            Grid.SetColumn(label, 0);
            Grid.SetColumn(filterToggle, 1);
            Grid.SetColumn(muteToggle, 2);
            Grid.SetColumn(recordToggle, 3);
            row.Children.Add(label);
            row.Children.Add(filterToggle);
            row.Children.Add(muteToggle);
            row.Children.Add(recordToggle);
            AppFilterList.Children.Add(row);
        }
    }

    private void UpdateFilterEntryState(int appCount)
    {
        if (AppFilterEntrySummary is null || AppFilterEntrySubtitle is null)
        {
            return;
        }

        var settings = _host.Settings.Current;
        var whitelist = string.Equals(settings.NoticeFilterMode, NoticeFilterModes.Whitelist,
            StringComparison.OrdinalIgnoreCase);
        var selected = settings.NoticeFilterApps?.Count ?? 0;
        AppFilterEntrySummary.Text = $"{(whitelist ? "白名单" : "黑名单")} · 已选 {selected} 个";
        AppFilterEntrySubtitle.Text = _phoneApps.Count > 0
            ? $"已获取手机 {_phoneApps.Count} 个应用 · 常见聊天软件置顶"
            : appCount > 0
                ? $"当前显示 {appCount} 个应用 · 常见聊天软件置顶"
                : "按应用过滤通知 · 常见聊天软件置顶";
    }

    private void OnOpenNoticeSettings(object sender, RoutedEventArgs e) => ShowSettingsPanel();

    private void OnCloseNoticeSettings(object sender, RoutedEventArgs e) => ShowList();

    /// <summary>返回通知列表主视图；侧栏重新点「通知」时也回到这里。</summary>
    public void ShowList()
    {
        NoticeSettingsPage.Visibility = Visibility.Collapsed;
        NotificationMainView.Visibility = Visibility.Visible;
    }

    /// <summary>打开独立的通知设置子页；从设置页跳过来时也直接落到这里。</summary>
    public void ShowSettingsPanel()
    {
        NotificationMainView.Visibility = Visibility.Collapsed;
        NoticeSettingsPage.Visibility = Visibility.Visible;
        NoticeSettingsPage.ScrollToTop();
    }

    private void OnToggleAppFilterPanel(object sender, RoutedEventArgs e)
    {
        var open = AppFilterPanel.Visibility != Visibility.Visible;
        AppFilterPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        AppFilterChevron.Text = open ? "\uE70D" : "\uE76C";

        if (open)
        {
            if (!_phoneAppsFetched && !_phoneAppsLoading)
            {
                _ = LoadPhoneAppsAsync();
            }

            AppFilterPanel.BringIntoView();
        }
        else
        {
            AppFilterEntry.BringIntoView();
        }
    }

    /// <summary>
    /// 应用列表滚到顶/底后继续滚动时，把滚轮交给外层顶部配置区，
    /// 这样在列表上也能往上滑回入口并收起面板。
    /// </summary>
    private void OnAppFilterListPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer inner || TopConfigScroll is null)
        {
            return;
        }

        var atTop = inner.VerticalOffset <= 0.5;
        var atBottom = inner.ScrollableHeight <= 0
                       || inner.VerticalOffset >= inner.ScrollableHeight - 0.5;

        if ((e.Delta > 0 && atTop) || (e.Delta < 0 && atBottom))
        {
            TopConfigScroll.ScrollToVerticalOffset(TopConfigScroll.VerticalOffset - e.Delta * 0.4);
            e.Handled = true;
        }
    }

    private async void OnRefreshPhoneApps(object sender, RoutedEventArgs e) => await LoadPhoneAppsAsync();

    /// <summary>
    /// 从手机获取应用列表：合并手机 HTTP <c>/data/all_white_app</c>（有中文名）和 adb
    /// 可启动应用列表（更全，只有包名，名字用内置表补）。adb 不能只在中途兜底，
    /// 否则 HTTP 白名单不全时会漏掉手机上的其他应用。
    /// </summary>
    private async Task LoadPhoneAppsAsync()
    {
        if (_phoneAppsLoading)
        {
            return;
        }

        var address = _host.DataBus.PeerIp
                      ?? _host.Devices.All.FirstOrDefault(d => d.IsConnected)?.Address;
        if (string.IsNullOrWhiteSpace(address))
        {
            AppListStatusText.Text = "手机未连接：先显示已见过的应用；连上手机后点「刷新应用列表」获取完整列表。";
            return;
        }

        _phoneAppsLoading = true;
        RefreshAppsButton.IsEnabled = false;
        AppListStatusText.Text = "正在从手机获取应用列表…";
        NoAppsHint.Visibility = Visibility.Collapsed;

        _appsCts?.Cancel();
        _appsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _appsCts = cts;
        var ct = cts.Token;

        try
        {
            List<PhoneAppItem>? httpApps = null;
            List<PhoneAppItem>? adbApps = null;
            Exception? firstError = null;

            try
            {
                httpApps = await PhoneAppListClient.FetchAsync(address, ct: ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                firstError = ex;
                _host.Log.Warn("Notice", "从手机 HTTP 获取应用列表失败：" + ex.Message);
            }

            if (!string.IsNullOrEmpty(_host.Scrcpy.AdbExePath))
            {
                try
                {
                    var devices = await _host.Scrcpy.ListDevicesAsync(ct);
                    var serial = devices.FirstOrDefault(d => d.IsReady)?.Serial
                                 ?? devices.FirstOrDefault()?.Serial;
                    if (!string.IsNullOrWhiteSpace(serial))
                    {
                        var installed = await _host.Scrcpy.ListAppsAsync(serial, ct);
                        if (installed.Count > 0)
                        {
                            adbApps = installed.Select(a => new PhoneAppItem
                            {
                                Id = a.Package,
                                Package = a.Package,
                                Name = NoticeApps.Resolve(string.Empty, a.Package) ?? string.Empty,
                            }).ToList();
                            _host.Log.Info("Notice", $"adb 读到 {adbApps.Count} 个可启动应用");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _host.Log.Warn("Notice", "adb 获取应用列表失败：" + ex.Message);
                }
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (httpApps is null && adbApps is null)
            {
                AppListStatusText.Text = firstError is null
                    ? "没获取到手机应用列表；先显示已见过的应用，可点「刷新应用列表」重试。"
                    : $"获取手机应用列表失败：{firstError.Message}。先显示已见过的应用，可点「刷新应用列表」重试。";
                RebuildAppFilters();
                return;
            }

            var existing = new Dictionary<string, string>(_phoneApps, StringComparer.OrdinalIgnoreCase);
            _phoneApps.Clear();
            AddPhoneApps(httpApps, existing);
            AddPhoneApps(adbApps, existing);

            _phoneAppsFetched = _phoneApps.Count > 0;
            AppListStatusText.Text = _phoneApps.Count == 0
                ? "手机返回的应用列表为空；先显示已见过的应用。"
                : $"已获取手机 {_phoneApps.Count} 个应用，常见聊天软件已置顶；点「刷新应用列表」可重新获取。";
            RebuildAppFilters();
        }
        catch (OperationCanceledException)
        {
            // 页面被丢掉或发起了新请求，结果直接作废。
        }
        finally
        {
            if (ReferenceEquals(_appsCts, cts))
            {
                _appsCts = null;
                cts.Dispose();
            }

            _phoneAppsLoading = false;
            RefreshAppsButton.IsEnabled = true;
            if (AppFilterList.Children.Count == 0)
            {
                NoAppsHint.Visibility = Visibility.Visible;
            }
        }
    }

    private void AddPhoneApps(
        IReadOnlyList<PhoneAppItem>? items, IReadOnlyDictionary<string, string> previous)
    {
        if (items is null)
        {
            return;
        }

        foreach (var item in items)
        {
            var package = NormalizePackage(item.Package);
            if (package.Length == 0)
            {
                package = NormalizePackage(item.Id);
            }

            if (package.Length == 0)
            {
                continue;
            }

            var name = ResolvePhoneAppName(item, package, previous);
            if (!_phoneApps.ContainsKey(package)
                || name.Length > 0 && !string.Equals(name, package, StringComparison.OrdinalIgnoreCase))
            {
                _phoneApps[package] = name;
            }
        }
    }

    private static string NormalizePackage(string? value)
    {
        var package = value?.Trim() ?? string.Empty;
        var slash = package.IndexOf('/');
        return slash > 0 ? package[..slash] : package;
    }

    private static string ResolvePhoneAppName(
        PhoneAppItem item, string package, IReadOnlyDictionary<string, string> previous)
    {
        var resolved = NoticeApps.Resolve(item.Name, package);
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            return resolved.Trim();
        }

        var raw = item.Name?.Trim() ?? string.Empty;
        if (raw.Length > 0 && !NoticeApps.LooksLikePackage(raw))
        {
            return raw;
        }

        if (previous.TryGetValue(package, out var oldName)
            && !string.IsNullOrWhiteSpace(oldName)
            && !string.Equals(oldName, package, StringComparison.OrdinalIgnoreCase))
        {
            return oldName;
        }

        return package;
    }

    private void OnNoticeFilterModeChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string mode } || string.IsNullOrWhiteSpace(mode))
        {
            return;
        }

        if (string.Equals(_host.Settings.Current.NoticeFilterMode, mode, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _host.Settings.Update(s => s.NoticeFilterMode = mode);
        var whitelist = string.Equals(mode, NoticeFilterModes.Whitelist, StringComparison.OrdinalIgnoreCase);
        _host.Log.Info("Notice", $"通知应用过滤模式切换为：{(whitelist ? "白名单" : "黑名单")}");
        RebuildAppFilters();
    }

    private void OnNoticeFilterToggle(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string key } box)
        {
            return;
        }

        var inListNow = _host.Settings.Current.NoticeFilterApps.Any(
            m => string.Equals(m, key, StringComparison.OrdinalIgnoreCase));
        var wantInList = box.IsChecked == true;
        if (inListNow != wantInList)
        {
            var listed = _host.ToggleNoticeFilterApp(key);
            var whitelist = string.Equals(_host.Settings.Current.NoticeFilterMode, NoticeFilterModes.Whitelist,
                StringComparison.OrdinalIgnoreCase);
            _host.Log.Info("Notice", $"{(listed ? "加入" : "移出")}通知{(whitelist ? "白名单" : "黑名单")}：{key}");
        }

        RebuildAppFilters();
    }

    private void OnSelectAllNoticeFilter(object sender, RoutedEventArgs e)
    {
        if (_visibleFilterKeys.Count == 0)
        {
            return;
        }

        var added = 0;
        _host.Settings.Update(s =>
        {
            s.NoticeFilterApps ??= new();
            foreach (var key in _visibleFilterKeys)
            {
                if (s.NoticeFilterApps.Any(m => string.Equals(m, key, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                s.NoticeFilterApps.Add(key);
                added++;
            }
        });

        if (added > 0)
        {
            var whitelist = string.Equals(_host.Settings.Current.NoticeFilterMode, NoticeFilterModes.Whitelist,
                StringComparison.OrdinalIgnoreCase);
            _host.Log.Info("Notice", $"全选通知{(whitelist ? "白名单" : "黑名单")}：新增 {added} 个应用");
        }

        RebuildAppFilters();
    }

    private void OnClearAllNoticeFilter(object sender, RoutedEventArgs e)
    {
        var removed = _host.Settings.Current.NoticeFilterApps?.Count ?? 0;
        if (removed > 0)
        {
            _host.Settings.Update(s => s.NoticeFilterApps.Clear());
            var whitelist = string.Equals(_host.Settings.Current.NoticeFilterMode, NoticeFilterModes.Whitelist,
                StringComparison.OrdinalIgnoreCase);
            _host.Log.Info("Notice", $"全不选通知{(whitelist ? "白名单" : "黑名单")}：清空 {removed} 个应用");
        }

        RebuildAppFilters();
    }

    private void OnMuteToggle(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string key } box)
        {
            return;
        }

        var mutedNow = _host.Settings.Current.NoticeMutedApps.Any(
            m => string.Equals(m, key, StringComparison.OrdinalIgnoreCase));
        var wantMuted = box.IsChecked == true;
        if (mutedNow == wantMuted)
        {
            return;
        }

        var result = _host.ToggleNoticeMute(key);
        _host.Log.Info("Notice", $"{(result ? "静音" : "恢复")}应用通知：{key}");
    }

    private void OnRecordToggle(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string key } box)
        {
            return;
        }

        var recordNow = _host.Settings.Current.NoticeRecordApps.Any(
            m => string.Equals(m, key, StringComparison.OrdinalIgnoreCase));
        var wantRecord = box.IsChecked == true;
        if (recordNow == wantRecord)
        {
            return;
        }

        var result = _host.ToggleNoticeRecordApp(key);
        _host.Log.Info("Notice", $"{(result ? "加入" : "移出")}额外记录应用：{key}");
    }

    public ObservableCollection<NotificationItem> Items => _host.Notifications.Items;

    public string CountText => Items.Count == 0 ? "还没有收到通知" : $"共 {Items.Count} 条通知";

    public bool HasItems => Items.Count > 0;

    public RelayCommand TestCommand { get; }

    public RelayCommand ClearCommand { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void AddTestNotice()
    {
        var item = new NotificationItem
        {
            AppName = "微信",
            PackageName = "com.tencent.mm",
            Title = "测试通知",
            Text = "这条通知来自「测试通知」按钮，只用于预览列表效果，不会写入通知记录。",
            PostedAt = DateTimeOffset.Now,
        };

        _host.Notifications.Add(item, persist: false);
        _host.Log.Info("Notice", $"测试通知已加入列表（共 {Items.Count} 条）");
    }

    private void Clear()
    {
        _host.Notifications.Clear();
        _host.Log.Info("Notice", "通知列表与通知记录已清空");
    }
}
