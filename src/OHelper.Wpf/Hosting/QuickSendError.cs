using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace OHelper.Wpf.Hosting;

/// <summary>
/// 命令行快速发送的错误输出：优先写到父进程控制台（stderr），
/// 没有控制台时（例如资源管理器「发送到」）再退回弹窗。
/// </summary>
internal static class QuickSendError
{
    private const int AttachParentProcess = -1;

    private static bool _consoleChecked;
    private static bool _consoleAttached;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    public static bool TryWriteToConsole(string message)
    {
        try
        {
            if (!_consoleChecked)
            {
                _consoleChecked = true;
                _consoleAttached = AttachConsole(AttachParentProcess);
            }

            if (!_consoleAttached)
            {
                return false;
            }

            using var stderr = Console.OpenStandardError();
            using var writer = new StreamWriter(stderr, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true,
            };
            writer.WriteLine("OHelper: " + message);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void Report(string message, bool showMessageBox)
    {
        if (TryWriteToConsole(message))
        {
            return;
        }

        if (showMessageBox)
        {
            MessageBox.Show(message, "OHelper", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
