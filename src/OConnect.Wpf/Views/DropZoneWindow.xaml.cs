using System.IO;
using System.Windows;
using System.Windows.Input;
using OConnect.Wpf.Hosting;

namespace OConnect.Wpf.Views;

/// <summary>独立拖拽浮岛：把文件拖进来，直接加入当前手机目录的上传队列。</summary>
public partial class DropZoneWindow : Window
{
    private static DropZoneWindow? _current;
    private readonly AppHost _host = AppHost.Current;

    public DropZoneWindow()
    {
        InitializeComponent();
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 24;
        Top = area.Top + 80;

        // 兜底：Border 之外的阴影/透明边距也要能接住拖拽，不然从边角放进来会像“没反应”。
        AllowDrop = true;
        DragOver += OnDragOver;
        Drop += OnDrop;

        UpdateDeviceHint();

        // 关掉后不能留着一个已经 Close 的实例：静态字段会一直把它和它的资源拖住。
        Closed += (_, _) =>
        {
            if (ReferenceEquals(_current, this))
            {
                _current = null;
            }
        };
    }

    public static void ShowZone()
    {
        if (_current is { IsVisible: true })
        {
            _current.Activate();
            return;
        }

        _current = new DropZoneWindow();
        _current.Show();
    }

    /// <summary>
    /// 挑上传目标：能传就行，别被“已连接”这个标记卡住。
    /// 优先用 DataBus 正在会话的那台（上传走 46999 会话里的 serverstart，没会话才真传不了），
    /// 其次任何已连接设备，再其次任何手机。
    /// </summary>
    private OConnect.Core.Models.DeviceInfo? ResolveTargetDevice()
    {
        var peerIp = _host.DataBus.PeerIp;
        var all = _host.Devices.All;

        if (!string.IsNullOrEmpty(peerIp))
        {
            var byIp = all.FirstOrDefault(d => d.IsPhone && d.Address == peerIp);
            if (byIp is not null)
            {
                return byIp;
            }
        }

        return all.FirstOrDefault(d => d.IsConnected)
               ?? all.FirstOrDefault(d => d.IsPhone);
    }

    private void UpdateDeviceHint()
    {
        var device = ResolveTargetDevice();
        var online = !string.IsNullOrEmpty(_host.DataBus.PeerIp);
        SubText.Text = device is null
            ? "现在没有已连接手机；连上后再拖也行，会提示失败。"
            : online
                ? $"目标：{device.DisplayName}\n保存到手机 Download 目录"
                : $"目标：{device.DisplayName}\n手机通道没建会话（46999 未连），拖进来会失败";
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        Zone.BorderThickness = new Thickness(3);
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e) =>
        Zone.BorderThickness = new Thickness(2);

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        Zone.BorderThickness = new Thickness(2);
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
        {
            return;
        }

        var device = ResolveTargetDevice();
        if (device is null)
        {
            StatusText.Text = "没有可用设备：先连上手机";
            _host.Log.Info("Drop", $"拖拽上传放弃：没有可用设备（{files.Length} 个文件）");
            return;
        }

        var count = 0;
        var skipped = 0;
        foreach (var file in files)
        {
            if (Directory.Exists(file))
            {
                skipped++;   // 目录不做打包，明确跳过而不是静默
                continue;
            }

            if (!File.Exists(file))
            {
                skipped++;
                continue;
            }

            try
            {
                _host.Transfers.EnqueueUpload(device, file, "/storage/emulated/0/Download");
                count++;
            }
            catch (Exception ex)
            {
                skipped++;
                _host.Log.Exception("Drop", ex, $"拖拽上传入队失败：{file}");
            }
        }

        _host.Log.Info("Drop",
            $"拖拽上传：{count} 个入队，{skipped} 个跳过，目标 {device.DisplayName}（{device.Address}）");
        StatusText.Text = count == 0
            ? (skipped > 0 && files.Length > 0 ? "没有可上传的文件（目录不支持，拖文件）" : "没有可上传的文件")
            : $"已加入上传队列：{count} 个" + (skipped > 0 ? $"（跳过 {skipped}）" : string.Empty);
    }

    private void OnDragMove(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
