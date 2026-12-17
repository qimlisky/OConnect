using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using OConnect.Core.Models;
using OConnect.Wpf.Hosting;

namespace OConnect.Wpf.Views;

/// <summary>
/// 通知页。数据 = Core 的 NotificationCenter（手机 POST /api/notification 推进来就进这里）。
/// 测试通知只在本地塞一条，方便先确认列表和计数。
/// </summary>
public partial class NotificationsView : UserControl, INotifyPropertyChanged
{
    private readonly AppHost _host = AppHost.Current;

    public NotificationsView()
    {
        InitializeComponent();
        DataContext = this;

        // 页面实例会在主窗口收起时被丢掉（不缓存）；丢掉前由 ShellWindow 调 DetachHost() 退订，
        // 否则 Core 的通知集合会一直攥着这个页面。切分区不调，订阅照常工作。
        Items.CollectionChanged += OnItemsChanged;

        TestCommand = new RelayCommand(AddTestNotice);
        ClearCommand = new RelayCommand(Clear);
        Loaded += (_, _) => RebuildAppFilters();
    }

    /// <summary>页面实例被丢弃前调用：退掉通知集合的订阅。</summary>
    public void DetachHost() => Items.CollectionChanged -= OnItemsChanged;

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

        var apps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in _host.SeenNoticeApps())
        {
            apps[pair.Key] = pair.Value;
        }

        foreach (var item in Items)
        {
            var key = !string.IsNullOrWhiteSpace(item.PackageName) ? item.PackageName : item.AppName;
            if (!string.IsNullOrWhiteSpace(key))
            {
                apps[key] = item.DisplayAppName;
            }
        }

        AppFilterList.Children.Clear();
        NoAppsHint.Visibility = apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var pair in apps.OrderBy(p => p.Value, StringComparer.CurrentCulture))
        {
            var key = pair.Key;
            var checkedNow = _host.Settings.Current.NoticeMutedApps.Any(
                m => string.Equals(m, key, StringComparison.OrdinalIgnoreCase));

            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = $"{pair.Value}  ·  {key}",
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var toggle = new CheckBox
            {
                Content = "静音",
                IsChecked = checkedNow,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = key,
            };
            toggle.Click += OnMuteToggle;

            Grid.SetColumn(label, 0);
            Grid.SetColumn(toggle, 1);
            row.Children.Add(label);
            row.Children.Add(toggle);
            AppFilterList.Children.Add(row);
        }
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
            Text = "这条通知来自「测试通知」按钮，说明通知页与局域网接口都正常。",
            PostedAt = DateTimeOffset.Now,
        };

        _host.Notifications.Add(item);
        _host.Log.Info("Notice", $"测试通知已加入列表（共 {Items.Count} 条）");
    }

    private void Clear()
    {
        Items.Clear();
        _host.Log.Info("Notice", "通知列表已清空");
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(HasItems));
    }
}
