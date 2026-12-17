using System.Runtime.InteropServices;
using OConnect.Core.Infrastructure;

namespace OConnect.Core.SystemIntegration;

/// <summary>
/// 系统音量控制（替代原版外挂的 nircmd.exe）。
/// 直接用 Core Audio COM 接口：IMMDeviceEnumerator -> IAudioEndpointVolume。
/// 任何一步失败都只是让“音量不可用”，不影响主流程。
/// </summary>
public sealed class VolumeController
{
    private const int ERender = 0;
    private const int EMultimedia = 1;
    private const int CLSCTXAll = 23;

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private readonly LogService _log;
    private IMMDeviceEnumerator? _enumerator;
    private IAudioEndpointVolume? _endpoint;
    private bool _failed;

    public VolumeController(LogService log)
    {
        _log = log;
    }

    public bool IsAvailable
    {
        get
        {
            EnsureEndpoint();
            return _endpoint is not null;
        }
    }

    /// <summary>0..1 的主音量；不可用时返回 -1。</summary>
    public double GetVolume()
    {
        EnsureEndpoint();
        if (_endpoint is null)
        {
            return -1;
        }

        try
        {
            if (_endpoint.GetMasterVolumeLevelScalar(out var scalar) != 0)
            {
                return -1;
            }

            return Math.Clamp(scalar, 0f, 1f);
        }
        catch (Exception ex)
        {
            _log.Exception("Volume", ex, "读取音量失败");
            return -1;
        }
    }

    /// <summary>设置主音量（0..100 百分比）。</summary>
    public bool SetVolume(int percent)
    {
        EnsureEndpoint();
        if (_endpoint is null)
        {
            return false;
        }

        try
        {
            var scalar = Math.Clamp(percent, 0, 100) / 100f;
            var context = Guid.Empty;
            return _endpoint.SetMasterVolumeLevelScalar(scalar, ref context) == 0;
        }
        catch (Exception ex)
        {
            _log.Exception("Volume", ex, "设置音量失败");
            return false;
        }
    }

    public bool GetMute()
    {
        EnsureEndpoint();
        if (_endpoint is null)
        {
            return false;
        }

        try
        {
            return _endpoint.GetMute(out var mute) == 0 && mute;
        }
        catch
        {
            return false;
        }
    }

    public bool SetMute(bool mute)
    {
        EnsureEndpoint();
        if (_endpoint is null)
        {
            return false;
        }

        try
        {
            var context = Guid.Empty;
            return _endpoint.SetMute(mute, ref context) == 0;
        }
        catch (Exception ex)
        {
            _log.Exception("Volume", ex, "设置静音失败");
            return false;
        }
    }

    private void EnsureEndpoint()
    {
        if (_endpoint is not null || _failed)
        {
            return;
        }

        try
        {
            var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (type is null)
            {
                _failed = true;
                return;
            }

            _enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(type);
            if (_enumerator is null)
            {
                _failed = true;
                return;
            }

            if (_enumerator.GetDefaultAudioEndpoint(ERender, EMultimedia, out var device) != 0 || device is null)
            {
                _log.Warn("Volume", "没有默认播放设备，音量控制不可用");
                _failed = true;
                return;
            }

            var iid = IidIAudioEndpointVolume;
            if (device.Activate(ref iid, CLSCTXAll, IntPtr.Zero, out var raw) != 0 || raw == IntPtr.Zero)
            {
                _failed = true;
                return;
            }

            _endpoint = (IAudioEndpointVolume)Marshal.GetObjectForIUnknown(raw);
            Marshal.Release(raw);
            _log.Info("Volume", "音量控制已就绪");
        }
        catch (Exception ex)
        {
            _failed = true;
            _log.Exception("Volume", ex, "初始化音量控制失败");
        }
    }

    // ---------------------------------------------------------------- COM 定义

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? device);

        [PreserveSig]
        int GetDevice(string id, out IMMDevice? device);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IntPtr client);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, out IntPtr instance);

        [PreserveSig]
        int OpenPropertyStore(int access, out IntPtr properties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);

        [PreserveSig]
        int GetState(out int state);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        [PreserveSig]
        int RegisterControlChangeNotify(IntPtr notify);

        [PreserveSig]
        int UnregisterControlChangeNotify(IntPtr notify);

        [PreserveSig]
        int GetChannelCount(out uint count);

        [PreserveSig]
        int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);

        [PreserveSig]
        int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);

        [PreserveSig]
        int GetMasterVolumeLevel(out float levelDb);

        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float level);

        [PreserveSig]
        int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid eventContext);

        [PreserveSig]
        int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);

        [PreserveSig]
        int GetChannelVolumeLevel(uint channel, out float levelDb);

        [PreserveSig]
        int GetChannelVolumeLevelScalar(uint channel, out float level);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);

        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);

        [PreserveSig]
        int GetVolumeStepInfo(out uint step, out uint stepCount);

        [PreserveSig]
        int VolumeStepUp(ref Guid eventContext);

        [PreserveSig]
        int VolumeStepDown(ref Guid eventContext);

        [PreserveSig]
        int QueryHardwareSupport(out uint mask);

        [PreserveSig]
        int GetVolumeRange(out float min, out float max, out float increment);
    }
}
