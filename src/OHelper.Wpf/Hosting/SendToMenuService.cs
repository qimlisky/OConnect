using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using OHelper.Core.Infrastructure;

namespace OHelper.Wpf.Hosting;

/// <summary>
/// 在 Windows 右键「发送到」菜单里维护 OHelper 的快捷方式。
/// 快捷方式指向当前 OHelper.exe 并带 --send 参数；资源管理器多选文件调用时会把所选路径一起追加到参数后面。
/// 只操作当前用户 %APPDATA%\Microsoft\Windows\SendTo 下的一个固定快捷方式，不需要管理员权限。
/// </summary>
public static class SendToMenuService
{
    /// <summary>快捷方式文件名；菜单里显示为去掉 .lnk 的名字。</summary>
    public const string ShortcutFileName = "OHelper 发送到手机.lnk";

    /// <summary>发送到目录下的快捷方式完整路径。</summary>
    public static string ShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Microsoft",
        "Windows",
        "SendTo",
        ShortcutFileName);

    /// <summary>按设置创建/更新或删除右键「发送到」快捷方式。</summary>
    public static void Sync(bool enabled, string? exePath, LogService? log = null)
    {
        if (enabled)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                throw new FileNotFoundException("找不到 OHelper 可执行文件", exePath ?? string.Empty);
            }

            CreateOrUpdate(Path.GetFullPath(exePath));
            log?.Info("Shell", $"已启用右键发送到手机：{ShortcutPath}");
        }
        else
        {
            if (File.Exists(ShortcutPath))
            {
                File.Delete(ShortcutPath);
                log?.Info("Shell", $"已移除右键发送到手机：{ShortcutPath}");
            }
        }
    }

    private static void CreateOrUpdate(string exePath)
    {
        var directory = Path.GetDirectoryName(ShortcutPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var shellType = Type.GetTypeFromProgID("WScript.Shell")
                        ?? throw new InvalidOperationException("系统没有注册 WScript.Shell，无法创建快捷方式");
        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = Activator.CreateInstance(shellType)
                     ?? throw new InvalidOperationException("无法创建 WScript.Shell");
            shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                binder: null,
                target: shell,
                args: new object[] { ShortcutPath });
            if (shortcut is null)
            {
                throw new InvalidOperationException("创建快捷方式对象失败");
            }

            var shortcutType = shortcut.GetType();
            SetProperty(shortcutType, shortcut, "TargetPath", exePath);
            SetProperty(shortcutType, shortcut, "Arguments", "--send");
            SetProperty(shortcutType, shortcut, "WorkingDirectory", Path.GetDirectoryName(exePath) ?? string.Empty);
            SetProperty(shortcutType, shortcut, "Description", "使用 OHelper 发送到手机");
            SetProperty(shortcutType, shortcut, "IconLocation", exePath + ",0");
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, Array.Empty<object>());
        }
        finally
        {
            if (shortcut is not null && Marshal.IsComObject(shortcut))
            {
                Marshal.FinalReleaseComObject(shortcut);
            }

            if (shell is not null && Marshal.IsComObject(shell))
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }
    }

    private static void SetProperty(Type type, object target, string name, object value)
    {
        type.InvokeMember(name, BindingFlags.SetProperty, null, target, new[] { value });
    }
}
