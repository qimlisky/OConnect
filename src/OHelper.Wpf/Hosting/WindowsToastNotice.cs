using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;
using OHelper.Core.Infrastructure;

namespace OHelper.Wpf.Hosting;

/// <summary>
/// 真正的 Windows 通知（ToastNotification / Windows 通知中心）。
///
/// <para>为什么不用托盘气泡：<c>Shell_NotifyIcon</c> 的 NIF_INFO 在 Win11 上经常
/// 「调用成功但屏幕不显示」，之前程序只能强退回自绘浮层；真正的 Toast 走
/// Windows 通知中心，锁屏和勿扰规则也由系统统一管。</para>
///
/// <para>非打包桌面程序要有带 AppUserModelID 的开始菜单快捷方式，Windows 才认
/// <c>ToastNotificationManager.CreateToastNotifier(aumid)</c>。注册时自动创建
/// <c>%APPDATA%\Microsoft\Windows\Start Menu\Programs\OHelper.lnk</c>；
/// 注册或发送失败由调用方退回原通道，通知不能因此丢失。</para>
/// </summary>
internal static class WindowsToastNotice
{
    private const string Aumid = "Qimlisky.OHelper";
    private const string AppName = "OHelper";

    private static bool _registered;
    private static bool _broken;
    private static Action<string>? _log;

    private static readonly BlockingCollection<Action> Queue = new();
    private static readonly object WorkerGate = new();
    private static Thread? _worker;

    public static bool IsAvailable => _registered && !_broken;

    public static bool Register(Action<string> log)
    {
        if (_registered)
        {
            return true;
        }

        if (_broken)
        {
            return false;
        }

        _log = log;
        try
        {
            // 让任务栏/通知中心把本进程归到同一个应用下。
            _ = SetCurrentProcessExplicitAppUserModelID(Aumid);
            EnsureStartMenuShortcut();
            _registered = true;
            log("Windows Toast 通知通道已在 Windows 通知中心注册");
            return true;
        }
        catch (Exception ex)
        {
            _broken = true;
            log($"Windows Toast 通道注册失败：{ex.GetType().Name} {ex.Message} —— 继续使用原通知通道");
            return false;
        }
    }

    /// <summary>
    /// 入队一条 Toast。返回 false 表示通道当前不可用（调用方应立刻退回其他通道）；
    /// 入队后后台发送失败则通过 <paramref name="onFailed"/> 通知调用方兜底。
    /// </summary>
    public static bool Show(string title, string body, byte[]? iconBytes, bool sound, Action? onFailed = null)
    {
        if (!IsAvailable)
        {
            return false;
        }

        try
        {
            EnsureWorker();
            Queue.Add(() =>
            {
                var failed = false;
                try
                {
                    ShowCore(title, body, iconBytes, sound);
                }
                catch (Exception ex)
                {
                    failed = true;
                    _log?.Invoke($"Windows Toast 发送失败：{ex.GetType().Name} {ex.Message}");
                }

                if (failed)
                {
                    try
                    {
                        onFailed?.Invoke();
                    }
                    catch
                    {
                        // 兜底回调自己失败也不能拖垮发送线程
                    }
                }
            });
            return true;
        }
        catch (Exception ex)
        {
            _broken = true;
            _log?.Invoke($"Windows Toast 入队失败：{ex.GetType().Name} {ex.Message}");
            return false;
        }
    }

    private static void ShowCore(string title, string body, byte[]? iconBytes, bool sound)
    {
        var xml = BuildToastXml(title, body, iconBytes, sound);
        var doc = new XmlDocument();
        doc.LoadXml(xml);
        var toast = new ToastNotification(doc);
        ToastNotificationManager.CreateToastNotifier(Aumid).Show(toast);
    }

    private static void EnsureWorker()
    {
        lock (WorkerGate)
        {
            if (_worker is not null)
            {
                return;
            }

            var worker = new Thread(() =>
            {
                foreach (var work in Queue.GetConsumingEnumerable())
                {
                    work();
                }
            })
            {
                IsBackground = true,
                Name = "windows-toast",
            };

            // WinRT 通知对象在 STA 线程上最稳；后台线程也避免 Shell 卡住时冻住界面。
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            _worker = worker;
        }
    }

    private static string BuildToastXml(string title, string body, byte[]? iconBytes, bool sound)
    {
        var xml = new StringBuilder();
        xml.Append("<toast><visual><binding template=\"ToastGeneric\">");
        xml.Append("<text>").Append(Escape(string.IsNullOrWhiteSpace(title) ? AppName : title)).Append("</text>");
        if (!string.IsNullOrWhiteSpace(body))
        {
            xml.Append("<text>").Append(Escape(body)).Append("</text>");
        }

        var iconPath = WriteIconFile(iconBytes);
        if (iconPath.Length > 0)
        {
            xml.Append("<image placement=\"appLogoOverride\" hint-crop=\"circle\" src=\"")
               .Append(Escape(new Uri(iconPath).AbsoluteUri))
               .Append("\"/>");
        }

        xml.Append("</binding></visual>");
        // 系统通知的声音交给 Windows 原生通知音，跟随系统声音方案/勿扰；
        // 关闭提示音或音量为 0 时显式静音，避免再由 AppHost 播放自带 chime 造成双响。
        if (sound)
        {
            xml.Append("<audio src=\"ms-winsoundevent:Notification.Default\" loop=\"false\"/>");
        }
        else
        {
            xml.Append("<audio silent=\"true\"/>");
        }
        xml.Append("</toast>");
        return xml.ToString();
    }

    private static string WriteIconFile(byte[]? iconBytes)
    {
        if (iconBytes is not { Length: > 0 })
        {
            return "";
        }

        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OHelper",
                "notice-icons");
            Directory.CreateDirectory(dir);

            var hash = Convert.ToHexString(SHA256.HashData(iconBytes), 0, 8);
            var path = Path.Combine(dir, $"toast-{hash}.png");
            if (!File.Exists(path))
            {
                AtomicFile.WriteAllBytes(path, iconBytes);
            }

            return path;
        }
        catch
        {
            return "";
        }
    }

    private static string Escape(string text) => SecurityElement.Escape(text) ?? string.Empty;

    private static void EnsureStartMenuShortcut()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            throw new InvalidOperationException("取不到当前 OHelper.exe 路径");
        }

        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        Directory.CreateDirectory(programs);
        var shortcutPath = Path.Combine(programs, "OHelper.lnk");

        object comObject = new ShellLink();
        try
        {
            var link = (IShellLinkW)comObject;
            link.SetPath(exe);
            link.SetWorkingDirectory(Path.GetDirectoryName(exe) ?? string.Empty);
            link.SetDescription("OHelper 手机通知");
            link.SetIconLocation(exe, 0);

            var store = (IPropertyStore)comObject;
            var key = new PropertyKey(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5); // PKEY_AppUserModel_ID
            var pv = Marshal.AllocCoTaskMem(24);
            try
            {
                for (var i = 0; i < 24; i++)
                {
                    Marshal.WriteByte(pv, i, 0);
                }

                Marshal.WriteInt16(pv, 0, 31); // VT_LPWSTR
                Marshal.WriteIntPtr(pv, 8, Marshal.StringToCoTaskMemUni(Aumid));
                store.SetValue(ref key, pv);
                store.Commit();
            }
            finally
            {
                _ = PropVariantClear(pv);
                Marshal.FreeCoTaskMem(pv);
            }

            ((IPersistFile)comObject).Save(shortcutPath, true);
        }
        finally
        {
            Marshal.FinalReleaseComObject(comObject);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(IntPtr pvar);

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;

        public PropertyKey(Guid formatId, uint propertyId)
        {
            FormatId = formatId;
            PropertyId = propertyId;
        }
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath,
            IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath,
            int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig]
        int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName,
            [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        void GetCount(out uint cProps);
        void GetAt(uint iProp, out PropertyKey pkey);
        void GetValue(ref PropertyKey key, IntPtr pv);
        void SetValue(ref PropertyKey key, IntPtr pv);
        void Commit();
    }
}