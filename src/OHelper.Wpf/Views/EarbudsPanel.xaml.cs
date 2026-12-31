using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OHelper.Wpf.Earbuds;
using OHelper.Wpf.Hosting;
using OHelper.Wpf.Themes;

namespace OHelper.Wpf.Views;

/// <summary>
/// 耳机面板：直接对着 TwsController 浮窗的控制逻辑改的（同一套 <see cref="DeviceHub"/>），
/// 只是版式从 396 双列浮窗收成快捷面板里的单列。
/// 事件的频率不高（一次状态变化刷新一遍控件），所以这里沿用原版「整体重绘」的写法，
/// 不为每个字段做绑定。
/// </summary>
public partial class EarbudsPanel : UserControl
{
    private readonly EarbudsHost _host = EarbudsHost.Current;
    private readonly List<EqOption> _renderedEq = new();

    private bool _suppress;
    private bool _findRinging;
    private bool _findBusy;
    private bool _subscribed;
    private bool _collapsed;
    private bool _aboutOpen;
    private int _lastCasePercent = -2;
    private DispatcherTimer? _toastTimer;
    private string _detectHint = "";

    /// <summary>耳机页顶部空白处按下时请求拖动承载窗口（快捷面板精简弹窗没有外层拖动条）。</summary>
    public event EventHandler<MouseButtonEventArgs>? HeaderDragRequested;

    public EarbudsPanel()
    {
        InitializeComponent();

        // 关于页的版本 / 作者 / 致谢都取自 AppMeta，和独立版同一份文案来源
        AboutVersionText.Text = AppMeta.VersionText;
        AboutAuthorText.Text = AppMeta.AuthorText;
        AboutCreditText.Text =
            "Redmi 协议参考 MiBudsController（FallenLeeee，MIT）；"
            + "本设备层以 GPL-3.0 并入 OHelper，版权归 qimlisky。";

        try
        {
            AboutIcon.Source = new BitmapImage(
                new Uri("pack://application:,,,/Assets/Earbuds/pods.png", UriKind.Absolute));
        }
        catch
        {
            // 图缺失不影响关于页
        }

        _host.HintChanged += OnHintChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private DeviceHub Hub => _host.Hub;

    // ------------------------------------------------------------------ //
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            _subscribed = true;
            Hub.StateChanged += Refresh;
            Hub.SessionChanged += OnSessionChanged;
            Hub.ConnectedChanged += OnConnectedChanged;
            Hub.ErrorOccurred += OnError;

            // 自动扫描/弹窗由主设置页控制（auto_scan_popup，默认关闭）。
            // 面板打开不能强行把它重新打开。
            _host.StartAutoDetect();
            if (_host.Settings.GetBool("auto_connect_last", true))
            {
                _host.TryConnectLast();
            }
        }

        _detectHint = _host.DetectHint;
        ApplyCaseCaption(_host.Settings.Get("case_battery_updated_at", ""));
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            return;
        }

        _subscribed = false;
        Hub.StateChanged -= Refresh;
        Hub.SessionChanged -= OnSessionChanged;
        Hub.ConnectedChanged -= OnConnectedChanged;
        Hub.ErrorOccurred -= OnError;
    }

    private void OnConnectedChanged(bool connected) => Refresh();

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        HeaderDragRequested?.Invoke(this, e);
    }

    /// <summary>快捷面板的“连接后精简弹窗”把耳机面板压成折叠态（只留电量 + 降噪三选一）。</summary>
    public void SetCompact(bool collapsed)
    {
        if (_collapsed == collapsed)
        {
            return;
        }

        _collapsed = collapsed;
        FoldIcon.Text = _collapsed ? "\uE70D" : "\uE70E";
        Refresh();
        if (IsLoaded)
        {
            InvalidateMeasure();
            UpdateLayout();
        }
    }

    private void OnHintChanged(string hint)
    {
        _detectHint = hint;
        if (Hub.State?.Connected != true)
        {
            Refresh();
        }
    }

    private void OnError(string message)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            EmptyTitle.Text = "连接失败";
            EmptyHint.Text = message;
        }));
    }

    private void OnSessionChanged()
    {
        UpdateDeviceImage();
        Refresh();
    }

    // ------------------------------------------------------------------ //
    private void Refresh()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(Refresh));
            return;
        }

        _suppress = true;
        try
        {
            var state = Hub.State;
            var info = Hub.Info;
            var connected = state?.Connected == true;
            var waiting = info is not null && !connected;
            var features = state?.Features ?? FeatureSet.Empty;
            var status = state?.Status ?? "";

            EmptySection.Visibility = connected || _aboutOpen ? Visibility.Collapsed : Visibility.Visible;
            ContentSection.Visibility = connected && !_aboutOpen ? Visibility.Visible : Visibility.Collapsed;
            AboutSection.Visibility = _aboutOpen ? Visibility.Visible : Visibility.Collapsed;

            if (!connected)
            {
                EmptyTitle.Text = waiting
                    ? (string.IsNullOrWhiteSpace(status) ? "正在连接…" : status)
                    : "未连接到耳机";
                EmptyHint.Text = waiting
                    ? "正在建立蓝牙通道，请保持耳机在附近"
                    : string.IsNullOrWhiteSpace(_detectHint)
                        ? "打开耳机盒并保持在电脑附近；也可以在「更多」里选已配对的耳机"
                        : _detectHint;
                EmptyConnectButton.IsEnabled = !waiting;
            }

            DeviceNameText.Text = info is null
                ? "耳机"
                : DeviceCatalog.DisplayName(info.Name, info.Vendor) + (info.IsDemo ? "（演示）" : "");
            StatusText.Text = connected
                ? (string.IsNullOrWhiteSpace(status) ? "已连接" : status)
                : waiting
                    ? (string.IsNullOrWhiteSpace(status) ? "正在连接…" : status)
                    : "未连接";

            if (!connected)
            {
                // 断开时把「查找耳机」也停掉，否则下次连上会莫名其妙一直响
                if (_findRinging)
                {
                    try { Hub.Find(false); } catch { /* 忽略 */ }
                    ResetFindUi();
                }

                return;
            }

            // 电量
            var left = state!.LeftPercent;
            var right = state.RightPercent;
            var casePercent = state.CasePercent;

            LeftPercentText.Text = PercentText(left);
            RightPercentText.Text = PercentText(right);
            CasePercentText.Text = PercentText(casePercent);
            LeftBattery.Percent = left;
            RightBattery.Percent = right;
            CaseBattery.Percent = casePercent;

            var leftCharging = left >= 0 && state.LeftCharging;
            var rightCharging = right >= 0 && state.RightCharging;
            var caseCharging = casePercent >= 0 && state.CaseCharging;
            LeftBattery.IsCharging = leftCharging;
            RightBattery.IsCharging = rightCharging;
            CaseBattery.IsCharging = caseCharging;
            LeftChargingBadge.Visibility = leftCharging ? Visibility.Visible : Visibility.Collapsed;
            RightChargingBadge.Visibility = rightCharging ? Visibility.Visible : Visibility.Collapsed;
            CaseChargingBadge.Visibility = caseCharging ? Visibility.Visible : Visibility.Collapsed;

            if (casePercent >= 0 && casePercent != _lastCasePercent)
            {
                _lastCasePercent = casePercent;
                _host.Settings.Set("case_battery_updated_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
                ApplyCaseCaption(_host.Settings.Get("case_battery_updated_at", ""));
            }

            var wear = WearDescription(state);
            WearText.Text = wear;
            WearText.Visibility = string.IsNullOrEmpty(wear) ? Visibility.Collapsed : Visibility.Visible;

            // 出声模式：折叠态只留一排紧凑按钮，其余功能整块收起（对齐原版浮窗）
            var noiseVisible = features.Visible(Feature.Noise);
            DetailsSection.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
            var showCompactNoise = noiseVisible && _collapsed;
            CompactNoiseTitle.Visibility = showCompactNoise ? Visibility.Visible : Visibility.Collapsed;
            CompactNoiseBar.Visibility = showCompactNoise ? Visibility.Visible : Visibility.Collapsed;
            NoiseSection.Visibility = noiseVisible && !_collapsed ? Visibility.Visible : Visibility.Collapsed;
            NoiseAnc.IsChecked = state.NoiseMode == 0;
            NoiseOff.IsChecked = state.NoiseMode == 1;
            NoiseTrans.IsChecked = state.NoiseMode == 2;
            CompactNoiseAnc.IsChecked = state.NoiseMode == 0;
            CompactNoiseOff.IsChecked = state.NoiseMode == 1;
            CompactNoiseTrans.IsChecked = state.NoiseMode == 2;

            // 空间音频 / 低延迟
            SpatialRow.Visibility = features.Visible(Feature.Spatial) ? Visibility.Visible : Visibility.Collapsed;
            SpatialSwitch.IsChecked = state.Spatial == 1;
            SpatialBadge.Visibility = features.IsExperimental(Feature.Spatial)
                ? Visibility.Visible : Visibility.Collapsed;

            GameRow.Visibility = features.Visible(Feature.Game) ? Visibility.Visible : Visibility.Collapsed;
            GameSwitch.IsChecked = state.Game == 1;
            GameBadge.Visibility = features.IsExperimental(Feature.Game)
                ? Visibility.Visible : Visibility.Collapsed;

            // 多设备
            var multi = state.MultiPoint;
            var multiVisible = features.Visible(Feature.Dual) && multi.Count > 0;
            MultiSection.Visibility = multiVisible ? Visibility.Visible : Visibility.Collapsed;
            if (multiVisible)
            {
                MultiList.ItemsSource = multi.ToList();
            }

            // 音效
            var eqVisible = features.Has(Feature.Eq) && state.EqOptions.Count > 0;
            EqSection.Visibility = eqVisible ? Visibility.Visible : Visibility.Collapsed;
            if (eqVisible)
            {
                RebuildEq(state.EqOptions, state.EqMode);
            }

            FindButton.Visibility = features.Visible(Feature.Find) ? Visibility.Visible : Visibility.Collapsed;

            var firmware = state.Firmware;
            FirmwareText.Text = firmware.Length > 0 ? $"固件 {firmware}" : "";
            FirmwareText.Visibility = firmware.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _suppress = false;
        }
    }

    private void ResetFindUi()
    {
        _findRinging = false;
        _findBusy = false;
        FindButton.Content = "查找耳机";
        FindButton.Style = (Style)FindResource("GhostButton");
    }

    private void ApplyCaseCaption(string stamp)
    {
        if (string.IsNullOrWhiteSpace(stamp))
        {
            CaseCaption.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            var time = DateTime.Parse(stamp);
            CaseCaption.Text = time.Date == DateTime.Today
                ? $"上次更新 {time:HH:mm}"
                : $"上次更新 {time:MM-dd HH:mm}";
            CaseCaption.Visibility = Visibility.Visible;
        }
        catch
        {
            CaseCaption.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>短提示，替代原版浮窗底部的 Toast；几秒后自己消失。</summary>
    private void ShowToast(string message, int milliseconds = 2600)
    {
        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;

        _toastTimer ??= new DispatcherTimer();
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _toastTimer.Tick -= OnToastTick;
        _toastTimer.Tick += OnToastTick;
        _toastTimer.Start();
    }

    private void OnToastTick(object? sender, EventArgs e)
    {
        _toastTimer?.Stop();
        ToastBorder.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ //
    // 折叠 / 关于
    // ------------------------------------------------------------------ //
    private void OnFoldClicked(object sender, RoutedEventArgs e)
    {
        _collapsed = !_collapsed;
        FoldIcon.Text = _collapsed ? "\uE70D" : "\uE70E";
        Refresh();
        InvalidateMeasure();
        UpdateLayout();
    }

    private void OnAboutBack(object sender, RoutedEventArgs e)
    {
        _aboutOpen = false;
        Refresh();
        InvalidateMeasure();
        UpdateLayout();
    }

    // ------------------------------------------------------------------ //
    // 交互
    // ------------------------------------------------------------------ //
    private void OnNoiseAnc(object sender, RoutedEventArgs e) => ApplyNoise(0);

    private void OnNoiseOff(object sender, RoutedEventArgs e) => ApplyNoise(1);

    private void OnNoiseTrans(object sender, RoutedEventArgs e) => ApplyNoise(2);

    private void ApplyNoise(int mode)
    {
        if (_suppress)
        {
            return;
        }

        Hub.SetNoise(mode);
    }

    private void OnSpatialChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }

        Hub.SetSpatial(SpatialSwitch.IsChecked == true);
    }

    private void OnGameChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }

        Hub.SetGame(GameSwitch.IsChecked == true);
    }

    private async void OnFindClicked(object sender, RoutedEventArgs e)
    {
        if (_findBusy)
        {
            return;
        }

        _findBusy = true;
        try
        {
            if (!_findRinging)
            {
                Hub.Find(true);
                _findRinging = true;
                FindButton.Content = "停止响铃";
                FindButton.Style = (Style)FindResource("AccentButton");
                ShowToast("耳机正在响铃，点「停止响铃」结束");
            }
            else
            {
                Hub.Find(false);
                ResetFindUi();
                ShowToast("已停止响铃");
            }
        }
        catch (Exception ex)
        {
            AppLog.Runtime($"查找耳机失败：{ex.Message}");
            ResetFindUi();
        }
        finally
        {
            await Task.Delay(300);
            _findBusy = false;
        }
    }

    private void OnMultiConnectClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string mac } || mac.Length == 0)
        {
            return;
        }

        var row = Hub.State?.MultiPoint.FirstOrDefault(r =>
            string.Equals(r.Mac, mac, StringComparison.OrdinalIgnoreCase));

        Hub.SetMultiConnectStatus(mac, row?.Connected != true);
    }

    private void RebuildEq(IReadOnlyList<EqOption> options, int current)
    {
        var changed = options.Count != _renderedEq.Count
                      || options.Where((t, i) => t.Code != _renderedEq[i].Code || t.Name != _renderedEq[i].Name).Any();

        if (changed)
        {
            EqPanel.Children.Clear();

            foreach (var option in options)
            {
                var chip = new RadioButton
                {
                    Content = option.Name,
                    Tag = option.Code,
                    GroupName = "Eq",
                    Style = (Style)FindResource("Chip"),
                    Margin = new Thickness(0, 0, 6, 6)
                };
                chip.Click += (_, _) =>
                {
                    if (_suppress)
                    {
                        return;
                    }

                    if (chip.Tag is int code)
                    {
                        Hub.SetEq(code);
                    }
                };
                EqPanel.Children.Add(chip);
            }

            _renderedEq.Clear();
            _renderedEq.AddRange(options);
        }

        foreach (var child in EqPanel.Children)
        {
            if (child is RadioButton { Tag: int code } chip)
            {
                chip.IsChecked = code == current;
            }
        }
    }

    // ------------------------------------------------------------------ //
    // 连接 / 设备 / 演示
    // ------------------------------------------------------------------ //
    private void OnConnectLast(object sender, RoutedEventArgs e)
    {
        _host.TryConnectLast(onlyWhenConnected: false);

        var info = Hub.Info;
        if (info is not null)
        {
            Hub.ConnectDevice(info);
            return;
        }

        OnPickDevice(sender, e);
    }

    /// <summary>
    /// 齿轮菜单：顺序对着独立版的设置菜单来（重新连接 / 选择设备 / 链路信息 / 演示 /
    /// 自动回连 / 自动识别 / 深色 / 关于 / 断开）。开机自启、托盘、控制中心跟随这些
    /// 是主程序级能力，OHelper 里由主程序负责，这里不重复放。
    /// </summary>
    private void OnMoreClicked(object sender, RoutedEventArgs e)
    {
        var settings = _host.Settings;
        var menu = new ContextMenu();

        var reconnect = new MenuItem { Header = "重新连接当前设备" };
        reconnect.Click += (_, _) =>
        {
            var info = Hub.Info;
            if (info is not null)
            {
                Hub.ConnectDevice(info);
            }
        };
        menu.Items.Add(reconnect);

        var pick = new MenuItem { Header = "选择其他设备…" };
        FillDeviceMenu(pick.Items);
        menu.Items.Add(pick);

        var linkInfo = new MenuItem { Header = "音频链路信息…" };
        linkInfo.Click += (_, _) => ShowLinkInfo();
        menu.Items.Add(linkInfo);

        var demo = new MenuItem { Header = "演示模式" };
        foreach (var (label, vendor) in new[]
                 {
                     ("vivo TWS（演示）", Vendor.Vivo),
                     ("华为 FreeBuds Pro 5（演示）", Vendor.Huawei),
                     ("OPPO Enco X4（演示）", Vendor.Oppo),
                     ("Redmi Buds 8 Pro（演示）", Vendor.Redmi)
                 })
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => _host.ConnectDemo(vendor);
            demo.Items.Add(item);
        }

        menu.Items.Add(demo);
        menu.Items.Add(new Separator());

        var autoConnect = new MenuItem
        {
            Header = "启动时自动连接上次设备",
            IsCheckable = true,
            IsChecked = settings.GetBool("auto_connect_last", true),
            StaysOpenOnClick = true
        };
        autoConnect.Click += (_, _) => settings.Set("auto_connect_last", autoConnect.IsChecked);
        menu.Items.Add(autoConnect);

        var autoDetect = new MenuItem
        {
            Header = "自动扫描已连接的耳机",
            IsCheckable = true,
            IsChecked = _host.AutoDetectEnabled,
            StaysOpenOnClick = true
        };
        autoDetect.Click += (_, _) =>
        {
            _host.SetAutoDetect(autoDetect.IsChecked);
            ShowToast(autoDetect.IsChecked ? "已开启：发现耳机连接后自动接管" : "已关闭自动扫描");
        };
        menu.Items.Add(autoDetect);

        var connectPopup = new MenuItem
        {
            Header = "连接耳机后弹出精简面板",
            IsCheckable = true,
            IsChecked = _host.ConnectPopupEnabled,
            StaysOpenOnClick = true
        };
        connectPopup.Click += (_, _) =>
        {
            _host.ConnectPopupEnabled = connectPopup.IsChecked;
            ShowToast(connectPopup.IsChecked ? "已开启：连接耳机后弹出快捷面板" : "已关闭连接后弹窗");
        };
        menu.Items.Add(connectPopup);

        var dark = new MenuItem
        {
            Header = "深色模式",
            IsCheckable = true,
            IsChecked = ThemeManager.IsDark,
            StaysOpenOnClick = true
        };
        dark.Click += (_, _) =>
        {
            var useDark = dark.IsChecked;
            AppHost.Current.Settings.Update(s => s.Theme = useDark ? "Dark" : "Light");
            ThemeManager.Apply(useDark);
        };
        menu.Items.Add(dark);

        menu.Items.Add(new Separator());

        var about = new MenuItem { Header = "关于耳机控制…" };
        about.Click += (_, _) =>
        {
            _aboutOpen = true;
            Refresh();
            InvalidateMeasure();
            UpdateLayout();
        };
        menu.Items.Add(about);

        var disconnect = new MenuItem { Header = "断开" };
        disconnect.Click += (_, _) => Hub.Disconnect();
        menu.Items.Add(disconnect);

        menu.PlacementTarget = sender as UIElement;

        // [!] 快捷面板贴在屏幕右下角，默认弹法会从齿轮往下展开，整张菜单掉到屏幕外、
        // 面板边上只剩一条白边 + ToolTip（2026-12-13 截图）。这里改成「右对齐 + 向上展开」，
        // 菜单永远落在面板上方的屏幕可见区域里。
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Custom;
        menu.CustomPopupPlacementCallback = (popupSize, targetSize, _) =>
        {
            var x = targetSize.Width - popupSize.Width;      // 和齿轮右边缘对齐
            var y = -popupSize.Height - 6;                   // 整体翻到齿轮上方
            return [new System.Windows.Controls.Primitives.CustomPopupPlacement(
                new System.Windows.Point(x, y),
                System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal)];
        };

        menu.IsOpen = true;
    }

    private void ShowLinkInfo()
    {
        var info = Hub.Info;
        var state = Hub.State;
        if (info is null)
        {
            MessageBox.Show("当前没有连接耳机。", "音频链路信息",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var features = state?.Features;
        var lines = new List<string>
        {
            $"设备：{DeviceCatalog.DisplayName(info.Name, info.Vendor)}",
            $"MAC：{(string.IsNullOrWhiteSpace(info.Mac) ? "—" : info.Mac)}",
            $"品牌通道：{VendorNames.Label(info.Vendor)}",
            $"模式：{(info.IsDemo ? "演示数据" : "真实蓝牙")}",
            $"状态：{(string.IsNullOrWhiteSpace(state?.Status) ? "—" : state.Status)}",
            $"固件：{(string.IsNullOrWhiteSpace(state?.Firmware) ? "—" : state.Firmware)}",
            $"能力：{(features is null || features.Supported.Count == 0 ? "—" : string.Join("、", features.Supported))}"
        };

        MessageBox.Show(string.Join(Environment.NewLine, lines), "音频链路信息",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnPickDevice(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        FillDeviceMenu(menu.Items);
        menu.PlacementTarget = sender as UIElement;
        menu.IsOpen = menu.Items.Count > 0;
    }

    private void FillDeviceMenu(ItemCollection items)
    {
        var devices = _host.ListCandidateDevices();
        if (devices.Count == 0)
        {
            items.Add(new MenuItem { Header = "没有已配对的受支持耳机", IsEnabled = false });
            return;
        }

        foreach (var device in devices)
        {
            var item = new MenuItem
            {
                Header = $"{DeviceCatalog.DisplayName(device.Name, device.Vendor)}  {device.PrettyMac}"
            };
            item.Click += (_, _) => Hub.ConnectDevice(device);
            items.Add(item);
        }
    }

    // ------------------------------------------------------------------ //
    private void UpdateDeviceImage()
    {
        var info = Hub.Info;
        var file = info switch
        {
            null => "pods.png",
            { IsDemo: true } => info.Vendor switch
            {
                Vendor.Huawei => "freebuds5pro.png",
                Vendor.Oppo => "oppo_enco_x4.png",
                _ => "pods.png"
            },
            { Vendor: Vendor.Oppo } => "oppo_enco_x4.png",
            { Vendor: Vendor.Huawei } => info.Name.Contains("Clip", StringComparison.OrdinalIgnoreCase)
                ? "freeclip2.png"
                : "freebuds5pro.png",
            _ => "pods.png"
        };

        try
        {
            DeviceImage.Source = new BitmapImage(
                new Uri($"pack://application:,,,/Assets/Earbuds/{file}", UriKind.Absolute));
        }
        catch (Exception ex)
        {
            AppLog.Runtime($"耳机图加载失败（{file}）：{ex.Message}");
            DeviceImage.Source = null;
        }
    }

    private static string PercentText(int percent) => percent >= 0 ? $"{percent}%" : "—";

    private static string WearDescription(DeviceState state)
    {
        static string Side(string value) => value switch
        {
            "worn" or "in_ear" or "on" => "已佩戴",
            "removed" or "out" => "未佩戴",
            "in_case" => "在盒内",
            _ => ""
        };

        var left = Side(state.WearLeft);
        var right = Side(state.WearRight);
        if (left.Length == 0 && right.Length == 0)
        {
            return "";
        }

        return $"佩戴：左 {(left.Length == 0 ? "—" : left)} · 右 {(right.Length == 0 ? "—" : right)}";
    }
}


