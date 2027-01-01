using System.Windows;
using System.Windows.Controls;
using OHelper.Core.Infrastructure;
using OHelper.Wpf.Shell;
using OHelper.Wpf.ViewModels;

namespace OHelper.Wpf.Views;

/// <summary>设置页：控件全部接 Core 的 SettingsService，改动自动保存。</summary>
public partial class SettingsView : UserControl
{
    private readonly SettingsViewModel _viewModel;

    public SettingsView(SettingsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;
    }

    private void OnOpenNotificationSettings(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is ShellWindow shell)
        {
            shell.NavigateToNotificationSettings();
        }
    }

    private void OnSelectAllLogs(object sender, System.Windows.RoutedEventArgs e) =>
        _viewModel.SelectAllLogCategories(true);

    private void OnSelectNoLogs(object sender, System.Windows.RoutedEventArgs e) =>
        _viewModel.SelectAllLogCategories(false);

    /// <summary>左侧快捷目录：按章节标题直接滚到对应设置卡片。</summary>
    private void OnJumpToSection(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string sectionName })
        {
            return;
        }

        FrameworkElement? target = sectionName switch
        {
            "SectionConnection" => SectionConnection,
            "SectionFiles" => SectionFiles,
            "SectionClipboard" => SectionClipboard,
            "SectionAppearance" => SectionAppearance,
            "SectionData" => SectionData,
            "SectionDiagnostics" => SectionDiagnostics,
            "SectionAbout" => SectionAbout,
            _ => null
        };
        if (target is null || PageScroll.Content is not FrameworkElement content)
        {
            return;
        }

        try
        {
            var top = target.TransformToAncestor(content).Transform(new Point(0, 0)).Y;
            PageScroll.ScrollToVerticalOffset(Math.Max(0, top - 8));
        }
        catch (InvalidOperationException)
        {
            target.BringIntoView();
        }
    }

    private void OnKillPortOwner(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: PortOccupant occupant })
        {
            return;
        }

        var allowed = ConfirmWindow.Ask(
            "结束端口占用",
            $"结束 {occupant.Detail}？\n\n只结束这一个占用 10152 / 46999 / 7236 的进程，不影响其它程序。",
            okText: "结束进程",
            owner: Window.GetWindow(this));
        if (allowed)
        {
            _viewModel.KillPortOwner(occupant);
        }
    }

    private void OnKillAllPortOwners(object sender, RoutedEventArgs e)
    {
        if (_viewModel.PortOccupants.Count == 0)
        {
            _viewModel.RefreshPorts();
        }

        if (_viewModel.PortOccupants.Count == 0)
        {
            ConfirmWindow.Info(
                "OHelper — 端口占用",
                "没有其它进程占用 10152 / 46999 / 7236。",
                owner: Window.GetWindow(this));
            return;
        }

        var names = string.Join("\n", _viewModel.PortOccupants.Select(o => "· " + o.Title));
        var allowed = ConfirmWindow.Ask(
            "结束全部端口占用",
            $"结束以下全部占用进程？\n\n{names}\n\n它们通常是官方 OPPO 互联 的守护进程。",
            okText: "全部结束",
            owner: Window.GetWindow(this));
        if (allowed)
        {
            _viewModel.KillAllPortOwners();
        }
    }
}
