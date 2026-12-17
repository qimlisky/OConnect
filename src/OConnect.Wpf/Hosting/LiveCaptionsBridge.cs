using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using OConnect.Core.Infrastructure;

namespace OConnect.Wpf.Hosting;

/// <summary>
/// 直接叫起 Windows 11 的「实时字幕」（原版 LiveCaptionsBridge 的 WPF 版）。
/// 实时字幕是系统本地识别，不必自研 ASR；Win10 没有，先判版本再启动。
/// </summary>
public static class LiveCaptionsBridge
{
    private const int MinBuild = 22621;
    private const string Aumid = "Microsoft.Windows.LiveCaptions_8wekyb3d8bbwe!App";

    public static bool IsSupported => Environment.OSVersion.Version.Build >= MinBuild;

    /// <summary>null = 已发起；否则是给人看的中文失败原因。</summary>
    public static string? TryOpen(LogService? log)
    {
        if (!IsSupported)
        {
            var build = Environment.OSVersion.Version.Build;
            log?.Warn("Subtitle", $"实时字幕不可用：本机 build={build}，需要 Windows 11 22H2（{MinBuild}）以上");
            return $"本机是 Windows {Environment.OSVersion.Version.Major}.{build}，没有「实时字幕」。"
                 + "实时字幕是 Windows 11 22H2（22621）起才有的功能。";
        }

        var stub = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System), "LiveCaptions.exe");

        if (File.Exists(stub))
        {
            try
            {
                Process.Start(new ProcessStartInfo(stub) { UseShellExecute = true });
                log?.Info("Subtitle", $"已启动 Win11 实时字幕（{stub}）");
                return null;
            }
            catch (Exception ex)
            {
                log?.Warn("Subtitle", $"启动 {stub} 失败：{ex.GetType().Name} {ex.Message}，改用 appx 激活");
            }
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{Aumid}")
            {
                UseShellExecute = true,
            });
            log?.Info("Subtitle", $"已按 AUMID 启动实时字幕：{Aumid}");
            return null;
        }
        catch (Exception ex)
        {
            log?.Warn("Subtitle", $"按 AUMID 启动失败：{ex.GetType().Name} {ex.Message}，改发 Win+Ctrl+L");
        }

        try
        {
            SendHotkeyLiveCaptions();
            log?.Info("Subtitle", "已发送 Win+Ctrl+L（实时字幕快捷键）");
            return null;
        }
        catch (Exception ex)
        {
            log?.Warn("Subtitle", $"发送 Win+Ctrl+L 失败：{ex.GetType().Name} {ex.Message}");
            return "没能唤起「实时字幕」。请确认系统是 Windows 11 22H2 以上，"
                 + "或在「设置 → 辅助功能 → 听觉 → 字幕」里把实时字幕打开（快捷键 Win+Ctrl+L）。";
        }
    }

    private static void SendHotkeyLiveCaptions()
    {
        const byte VkLWIN = 0x5B;
        const byte VkCONTROL = 0x11;
        const byte VkL = 0x4C;
        const uint KeyUp = 0x0002;

        keybd_event(VkLWIN, 0, 0, UIntPtr.Zero);
        keybd_event(VkCONTROL, 0, 0, UIntPtr.Zero);
        keybd_event(VkL, 0, 0, UIntPtr.Zero);
        keybd_event(VkL, 0, KeyUp, UIntPtr.Zero);
        keybd_event(VkCONTROL, 0, KeyUp, UIntPtr.Zero);
        keybd_event(VkLWIN, 0, KeyUp, UIntPtr.Zero);
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
}
