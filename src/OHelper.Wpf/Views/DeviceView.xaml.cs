using System.Windows;
using System.Windows.Controls;
using OHelper.Core.Models;
using OHelper.Wpf.Hosting;
using OHelper.Wpf.ViewModels;

namespace OHelper.Wpf.Views;

/// <summary>设备页。结构照 HomePage.xaml，数据接 Core 的 DeviceStore / 设备发现。</summary>
public partial class DeviceView : UserControl
{
    public DeviceView()
    {
        InitializeComponent();
        DataContext = new DeviceListViewModel(AppHost.Current);
    }

    private DeviceListViewModel ViewModel => (DeviceListViewModel)DataContext;

    /// <summary>行尾「⋯」：左键也能打开自己的 ContextMenu。</summary>
    private void OnMoreDeviceClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.ContextMenu is null)
        {
            return;
        }

        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.IsOpen = true;
    }

    private void OnCopyDeviceAddressMenu(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DeviceInfo device })
        {
            ViewModel.CopyDeviceAddressCommand.Execute(device);
        }
    }

    private void OnForgetDeviceMenu(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DeviceInfo device })
        {
            var allowed = ConfirmWindow.Ask(
                "忘记设备",
                $"忘记「{device.DisplayName}」？\n\n它会从设备列表里删除，同时移除本机信任记录和配对密钥，下次需要重新连接并确认。",
                okText: "忘记");

            if (allowed)
            {
                ViewModel.ForgetCommand.Execute(device);
            }
        }
    }
}

