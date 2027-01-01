using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace OHelper.Wpf.Hosting;

/// <summary>
/// 一帧 D3D11VA 硬解结果从解码线程交给 UI 线程上屏的信封。
///
/// <para>FFmpeg 的硬件帧底层纹理由解码器复用，所以这里用 <c>av_frame_clone</c> 给纹理加一份引用，
/// UI 线程渲染完再释放；解码线程可以继续解下一帧，不会被上屏拖住。</para>
/// </summary>
internal sealed unsafe class CastHwFrame : IDisposable
{
    public AVFrame* Frame;
    public CastD3DHwRenderer Renderer = null!;
    public int Width;
    public int Height;
    public int OutWidth;
    public int OutHeight;
    public int CropL;
    public int CropR;
    public int CropT;
    public int CropB;
    public int ColorSpace;
    public bool FullRange;

    public void Dispose()
    {
        var frame = Frame;
        if (frame != null)
        {
            Frame = null;
            ffmpeg.av_frame_free(&frame);
        }
    }
}

/// <summary>
/// D3D11VA 硬解画面的上屏桥：FFmpeg 解出的 D3D11 纹理 -> VideoProcessor 缩放/色彩转换
/// -> D3D11 共享纹理（与 D3D9Ex 表面共享）-> WPF <see cref="System.Windows.Media.D3DImage"/>。
///
/// <para>为什么走 D3DImage：它接受 D3D9Ex 表面，WPF 直接拿这张表面合成，不用把 1080p
/// BGRA 从 GPU 回读到 CPU 再 WritePixels。这里只负责建 D3D9Ex 表面、建视频处理器和
/// 每次把硬解纹理 Blt 到共享表面；D3DImage 的 Lock/Unlock 由 CastWindow 在 UI 线程做。</para>
///
/// <para>所有 D3D11/D3D9 调用都通过极小的 COM vtable 互操作完成，不引第三方图形库。
/// 初始化失败或运行中 D3DImage 不可用时由解码器自动回退到软解，不影响投屏可用性。</para>
/// <para>画面合成走 <see cref="System.Windows.Interop.D3DImage"/>。</para>
/// </summary>
internal sealed unsafe class CastD3DHwRenderer : IDisposable
{
    // ── COM vtable 槽位（按 Windows SDK 10.0.26100.0 头文件顺序核对）──
    private const int SlotRelease = 2;
    private const int D3D9CreateDeviceEx = 20;
    private const int D3D9GetAdapterCount = 4;
    private const int D3D9GetAdapterLuid = 21;
    private const int D3D9CreateTexture = 23;
    private const int D3D9TextureGetSurfaceLevel = 18;
    private const int DxgiDeviceGetAdapter = 7;
    private const int DxgiAdapterGetDesc = 8;
    private const int D3D11DeviceOpenSharedResource = 28;
    private const int D3D11VideoDeviceCreateVideoProcessor = 4;
    private const int D3D11VideoDeviceCreateInputView = 8;
    private const int D3D11VideoDeviceCreateOutputView = 9;
    private const int D3D11VideoDeviceCreateEnumerator = 10;
    private const int D3D11VideoEnumCheckFormat = 8;
    private const int D3D11VideoContextSetOutputTargetRect = 13;
    private const int D3D11VideoContextSetOutputColorSpace = 15;
    private const int D3D11VideoContextSetStreamFrameFormat = 27;
    private const int D3D11VideoContextSetStreamColorSpace = 28;
    private const int D3D11VideoContextSetStreamSourceRect = 30;
    private const int D3D11VideoContextBlt = 53;
    private const int D3D11DeviceContextFlush = 111;

    private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private const int D3DDEVTYPE_HAL = 1;
    private const int D3DFMT_A8R8G8B8 = 21;
    private const int D3DFMT_X8R8G8B8 = 22;
    private const int D3DPOOL_DEFAULT = 0;
    private const uint D3DUSAGE_RENDERTARGET = 1;
    private const uint D3DCREATE_FPU_PRESERVE = 0x02;
    private const uint D3DCREATE_MULTITHREADED = 0x04;
    private const uint D3DCREATE_HARDWARE_VERTEXPROCESSING = 0x40;
    private const uint D3D_SDK_VERSION = 32;
    private const int D3DSWAPEFFECT_DISCARD = 1;

    private const uint DXGI_FORMAT_NV12 = 103;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint VideoProcessorFormatInput = 1;
    private const uint VideoProcessorFormatOutput = 2;

    private const int D3D11_VPIV_DIMENSION_TEXTURE2D = 1;
    private const int D3D11_VPOV_DIMENSION_TEXTURE2D = 1;
    private const int D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE = 0;
    private const int D3D11_VIDEO_USAGE_PLAYBACK_NORMAL = 0;

    private readonly IntPtr _d3d11Device;
    private readonly IntPtr _d3d11DeviceContext;
    private readonly IntPtr _videoDevice;
    private readonly IntPtr _videoContext;
    private readonly IntPtr _lockPtr;
    private readonly IntPtr _unlockPtr;
    private readonly IntPtr _lockCtx;
    private readonly Action<string> _log;
    private readonly Action<string> _logWarn;

    private IntPtr _d3d9;
    private IntPtr _d3d9Device;
    private IntPtr _d3d9Texture;
    private IntPtr _d3d9Surface;
    private IntPtr _sharedTexture11;
    private IntPtr _enumerator;
    private IntPtr _processor;
    private IntPtr _outputView;

    private int _surfaceWidth;
    private int _surfaceHeight;
    private int _inputWidth;
    private int _inputHeight;
    private int _outputWidth;
    private int _outputHeight;
    private int _lastColorKey = -1;
    private volatile bool _disposed;
    private volatile bool _broken;
    private string _brokenReason = string.Empty;

    public CastD3DHwRenderer(IntPtr d3d11Device, IntPtr d3d11DeviceContext, IntPtr videoDevice,
        IntPtr videoContext, IntPtr lockPtr, IntPtr unlockPtr, IntPtr lockCtx,
        Action<string> log, Action<string> logWarn)
    {
        _d3d11Device = d3d11Device;
        _d3d11DeviceContext = d3d11DeviceContext;
        _videoDevice = videoDevice;
        _videoContext = videoContext;
        _lockPtr = lockPtr;
        _unlockPtr = unlockPtr;
        _lockCtx = lockCtx;
        _log = log;
        _logWarn = logWarn;
    }

    // FFmpeg 的 AVD3D11VADeviceContext 自带的 lock/unlock 回调：解码线程、av_hwframe_transfer_data
    // 和我们 UI 线程的视频处理器/共享纹理调用都用同一把递归锁，避免 D3D11 立即上下文被并发访问。
    private void LockDevice()
    {
        if (_lockPtr != IntPtr.Zero)
        {
            ((delegate* unmanaged[Cdecl]<IntPtr, void>)_lockPtr)(_lockCtx);
        }
    }

    private void UnlockDevice()
    {
        if (_unlockPtr != IntPtr.Zero)
        {
            ((delegate* unmanaged[Cdecl]<IntPtr, void>)_unlockPtr)(_lockCtx);
        }
    }

    /// <summary>当前 D3D9Ex 共享表面；为 0 表示还没建出来。UI 线程用它设置 D3DImage.BackBuffer。</summary>
    public IntPtr Surface => _d3d9Surface;

    public bool IsBroken => _broken;

    public string BrokenReason => _brokenReason;

    /// <summary>
    /// 建 D3D9Ex 设备。真正的表面和视频处理器推迟到第一帧拿到尺寸后再建。
    /// 失败只返回 false，由解码器继续走软解。
    /// </summary>
    public bool Initialize()
    {
        if (_d3d11Device == IntPtr.Zero || _d3d11DeviceContext == IntPtr.Zero ||
            _videoDevice == IntPtr.Zero || _videoContext == IntPtr.Zero)
        {
            return FailInit("D3D11VA 设备上下文不完整");
        }

        if (_lockPtr == IntPtr.Zero || _unlockPtr == IntPtr.Zero)
        {
            return FailInit("D3D11VA 设备缺少 FFmpeg 同步回调");
        }

        var hr = Direct3DCreate9Ex(D3D_SDK_VERSION, out _d3d9);
        if (hr < 0 || _d3d9 == IntPtr.Zero)
        {
            return FailInit($"Direct3DCreate9Ex 失败：0x{hr:X8}");
        }

        LockDevice();
        uint adapter;
        try
        {
            adapter = FindD3D11AdapterIndex();
        }
        finally
        {
            UnlockDevice();
        }
        var pp = new D3DPresentParameters
        {
            BackBufferWidth = 1,
            BackBufferHeight = 1,
            BackBufferFormat = D3DFMT_X8R8G8B8,
            BackBufferCount = 1,
            MultiSampleType = 0,
            MultiSampleQuality = 0,
            SwapEffect = D3DSWAPEFFECT_DISCARD,
            hDeviceWindow = GetDesktopWindow(),
            Windowed = 1,
            EnableAutoDepthStencil = 0,
            AutoDepthStencilFormat = 0,
            Flags = 0,
            FullScreen_RefreshRateInHz = 0,
            PresentationInterval = 0,
        };

        IntPtr device9 = IntPtr.Zero;
        var flags = D3DCREATE_HARDWARE_VERTEXPROCESSING | D3DCREATE_MULTITHREADED | D3DCREATE_FPU_PRESERVE;
        var vtbl = Vtbl(_d3d9);
        hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, int, IntPtr, uint, D3DPresentParameters*, IntPtr, IntPtr*, int>)vtbl[D3D9CreateDeviceEx])(
            _d3d9, adapter, D3DDEVTYPE_HAL, GetDesktopWindow(), flags, &pp, IntPtr.Zero, &device9);
        if (hr < 0 || device9 == IntPtr.Zero)
        {
            return FailInit($"D3D9Ex CreateDeviceEx 失败：0x{hr:X8}（adapter={adapter}）");
        }

        _d3d9Device = device9;
        _log("[CAST] D3DImage 共享表面上屏已初始化（D3D9Ex）");
        return true;
    }

    private bool FailInit(string reason)
    {
        _logWarn("[CAST] D3D11VA 硬解初始化失败，回退软解：" + reason);
        return false;
    }

    public void MarkBroken(string reason)
    {
        if (_broken)
        {
            return;
        }

        _broken = true;
        _brokenReason = reason;
        _logWarn("[CAST] D3D11VA 硬解上屏不可用，本轮流式回退软解：" + reason);
    }

    /// <summary>
    /// UI 线程调用：确保输出共享表面和视频处理器与当前帧尺寸匹配。
    /// 返回 false 表示硬解链路不可用（调用方应让解码器回退软解）。
    /// </summary>
    public bool TryPrepare(CastHwFrame hw)
    {
        if (_disposed || _broken || _d3d9Device == IntPtr.Zero || hw.Frame == null)
        {
            return false;
        }

        if (hw.Width <= 0 || hw.Height <= 0 || hw.OutWidth <= 1 || hw.OutHeight <= 1)
        {
            return false;
        }

        LockDevice();
        try
        {
            if (_disposed || _broken)
            {
                return false;
            }

            if (!EnsurePipeline(hw.Width, hw.Height, hw.OutWidth, hw.OutHeight))
            {
                return false;
            }

            if (!EnsureOutput(hw.OutWidth, hw.OutHeight, out var reason))
            {
                MarkBroken(reason);
                return false;
            }

            return true;
        }
        finally
        {
            UnlockDevice();
        }
    }

    /// <summary>
    /// UI 线程调用（在 D3DImage.Lock 内）：把这一帧硬解纹理 Blt 到共享输出表面。
    /// </summary>
    public bool TryBlt(CastHwFrame hw)
    {
        if (_disposed || _broken || _processor == IntPtr.Zero || _outputView == IntPtr.Zero || hw.Frame == null)
        {
            return false;
        }

        LockDevice();
        try
        {
            return TryBltLocked(hw);
        }
        finally
        {
            UnlockDevice();
        }
    }

    private bool TryBltLocked(CastHwFrame hw)
    {
        if (_disposed || _broken || _processor == IntPtr.Zero || _outputView == IntPtr.Zero || hw.Frame == null)
        {
            return false;
        }

        var frame = hw.Frame;
        if (frame->format != (int)AVPixelFormat.AV_PIX_FMT_D3D11)
        {
            MarkBroken($"帧格式不是 D3D11（format={frame->format}）");
            return false;
        }

        var texture = (IntPtr)frame->data[0];
        var arrayIndex = (int)(nint)frame->data[1];
        if (texture == IntPtr.Zero)
        {
            return false;
        }

        var desc = new VideoProcessorInputViewDesc
        {
            FourCC = 0,
            ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D,
            MipSlice = 0,
            ArraySlice = (uint)arrayIndex,
        };

        IntPtr inputView = IntPtr.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, VideoProcessorInputViewDesc*, IntPtr*, int>)Vtbl(_videoDevice)[D3D11VideoDeviceCreateInputView])(
            _videoDevice, texture, _enumerator, &desc, &inputView);
        if (hr < 0 || inputView == IntPtr.Zero)
        {
            MarkBroken($"CreateVideoProcessorInputView 失败：0x{hr:X8}");
            return false;
        }

        try
        {
            // 只把裁剪后的真内容送进去；缩放和色彩空间转换都交给 GPU 视频处理器。
            var srcRect = new Rect
            {
                Left = hw.CropL,
                Top = hw.CropT,
                Right = hw.Width - hw.CropR,
                Bottom = hw.Height - hw.CropB,
            };
            var vctx = Vtbl(_videoContext);
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, Rect*, void>)vctx[D3D11VideoContextSetStreamSourceRect])(
                _videoContext, _processor, 0, 1, &srcRect);

            var colorKey = (hw.ColorSpace << 8) | (hw.FullRange ? 1 : 0);
            if (colorKey != _lastColorKey)
            {
                _lastColorKey = colorKey;

                // D3D11_VIDEO_PROCESSOR_COLOR_SPACE 位域（LSB 起）：
                // Usage(1) | RGB_Range(1) | YCbCr_Matrix(1) | YCbCr_xvYCC(1) | Nominal_Range(2)。
                // YCbCr_Matrix：0=BT.601，1=BT.709；Nominal_Range：1=16-235，2=0-255。
                var matrix = (hw.ColorSpace == ffmpeg.SWS_CS_ITU709 ||
                              hw.ColorSpace == ffmpeg.SWS_CS_BT2020)
                    ? 1u
                    : 0u;
                var range = hw.FullRange ? 2u : 1u;
                var inputColor = matrix << 2 | range << 4;
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint*, void>)vctx[D3D11VideoContextSetStreamColorSpace])(
                    _videoContext, _processor, 0, &inputColor);
            }

            var stream = new VideoProcessorStream
            {
                Enable = 1,
                OutputIndex = 0,
                InputFrameOrField = 0,
                PastFrames = 0,
                FutureFrames = 0,
                ppPastSurfaces = IntPtr.Zero,
                pInputSurface = inputView,
                ppFutureSurfaces = IntPtr.Zero,
                ppPastSurfacesRight = IntPtr.Zero,
                pInputSurfaceRight = IntPtr.Zero,
                ppFutureSurfacesRight = IntPtr.Zero,
            };

            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, uint, uint, VideoProcessorStream*, int>)vctx[D3D11VideoContextBlt])(
                _videoContext, _processor, _outputView, 0, 1, &stream);
            if (hr < 0)
            {
                MarkBroken($"VideoProcessorBlt 失败：0x{hr:X8}");
                return false;
            }

            // 把 D3D11 的渲染命令提交到 GPU，WPF 的 D3D9 合成端才会看到共享表面的新内容。
            ((delegate* unmanaged[Stdcall]<IntPtr, void>)Vtbl(_d3d11DeviceContext)[D3D11DeviceContextFlush])(
                _d3d11DeviceContext);
            return true;
        }
        finally
        {
            Release(inputView);
        }
    }

    private bool EnsurePipeline(int inputWidth, int inputHeight, int outputWidth, int outputHeight)
    {
        if (_processor != IntPtr.Zero && _enumerator != IntPtr.Zero &&
            _inputWidth == inputWidth && _inputHeight == inputHeight &&
            _outputWidth == outputWidth && _outputHeight == outputHeight)
        {
            return true;
        }

        // 枚举器是视频处理器和输入/输出视图的共同依赖：输入尺寸或输出尺寸变了要整套重建。
        ReleaseOutputResources();
        Release(ref _outputView);
        Release(ref _processor);
        Release(ref _enumerator);

        var desc = new VideoProcessorContentDesc
        {
            InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
            InputFrameRate = new DxgiRational { Numerator = 60, Denominator = 1 },
            InputWidth = (uint)inputWidth,
            InputHeight = (uint)inputHeight,
            OutputFrameRate = new DxgiRational { Numerator = 60, Denominator = 1 },
            OutputWidth = (uint)outputWidth,
            OutputHeight = (uint)outputHeight,
            Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL,
        };

        var vdev = Vtbl(_videoDevice);
        IntPtr enumerator = IntPtr.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, VideoProcessorContentDesc*, IntPtr*, int>)vdev[D3D11VideoDeviceCreateEnumerator])(
            _videoDevice, &desc, &enumerator);
        if (hr < 0 || enumerator == IntPtr.Zero)
        {
            MarkBroken($"CreateVideoProcessorEnumerator 失败：0x{hr:X8}");
            return false;
        }

        _enumerator = enumerator;

        // 明确检查 NV12 输入和 BGRA 输出，免得在不支持的显卡上走到一半才失败。
        var enumVtbl = Vtbl(_enumerator);
        uint inputFlags = 0;
        hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint*, int>)enumVtbl[D3D11VideoEnumCheckFormat])(
            _enumerator, DXGI_FORMAT_NV12, &inputFlags);
        if (hr < 0 || (inputFlags & VideoProcessorFormatInput) == 0)
        {
            MarkBroken("显卡视频处理器不支持 NV12 输入");
            return false;
        }

        uint outputFlags = 0;
        hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint*, int>)enumVtbl[D3D11VideoEnumCheckFormat])(
            _enumerator, DXGI_FORMAT_B8G8R8A8_UNORM, &outputFlags);
        if (hr < 0 || (outputFlags & VideoProcessorFormatOutput) == 0)
        {
            MarkBroken("显卡视频处理器不支持 BGRA 输出");
            return false;
        }

        IntPtr processor = IntPtr.Zero;
        hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, IntPtr*, int>)vdev[D3D11VideoDeviceCreateVideoProcessor])(
            _videoDevice, _enumerator, 0, &processor);
        if (hr < 0 || processor == IntPtr.Zero)
        {
            MarkBroken($"CreateVideoProcessor 失败：0x{hr:X8}");
            return false;
        }

        _processor = processor;

        var outRect = new Rect { Left = 0, Top = 0, Right = outputWidth, Bottom = outputHeight };
        var outColor = 0u; // RGB full range（RGB_Range=0）
        var vctx = Vtbl(_videoContext);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, Rect*, void>)vctx[D3D11VideoContextSetOutputTargetRect])(
            _videoContext, _processor, 1, &outRect);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint*, void>)vctx[D3D11VideoContextSetOutputColorSpace])(
            _videoContext, _processor, &outColor);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, void>)vctx[D3D11VideoContextSetStreamFrameFormat])(
            _videoContext, _processor, 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);

        _inputWidth = inputWidth;
        _inputHeight = inputHeight;
        _outputWidth = outputWidth;
        _outputHeight = outputHeight;
        _lastColorKey = -1;
        return true;
    }

    private bool EnsureOutput(int width, int height, out string reason)
    {
        reason = string.Empty;
        if (_outputView != IntPtr.Zero && _d3d9Surface != IntPtr.Zero &&
            _surfaceWidth == width && _surfaceHeight == height)
        {
            return true;
        }

        ReleaseOutputResources();

        // D3D9Ex 纹理必须用 pSharedHandle 创建，D3D11 才能用这个句柄 OpenSharedResource。
        IntPtr sharedHandle = IntPtr.Zero;
        IntPtr d3d9Texture = IntPtr.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, int, int, IntPtr*, IntPtr*, int>)Vtbl(_d3d9Device)[D3D9CreateTexture])(
            _d3d9Device, (uint)width, (uint)height, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT,
            &d3d9Texture, &sharedHandle);
        if (hr < 0 || d3d9Texture == IntPtr.Zero || sharedHandle == IntPtr.Zero)
        {
            reason = $"D3D9Ex 共享纹理创建失败：0x{hr:X8}";
            return false;
        }

        _d3d9Texture = d3d9Texture;

        IntPtr d3d9Surface = IntPtr.Zero;
        hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Vtbl(_d3d9Texture)[D3D9TextureGetSurfaceLevel])(
            _d3d9Texture, 0, &d3d9Surface);
        if (hr < 0 || d3d9Surface == IntPtr.Zero)
        {
            reason = $"D3D9Ex GetSurfaceLevel 失败：0x{hr:X8}";
            return false;
        }

        _d3d9Surface = d3d9Surface;

        var textureIid = IID_ID3D11Texture2D;
        IntPtr sharedTexture11 = IntPtr.Zero;
        hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)Vtbl(_d3d11Device)[D3D11DeviceOpenSharedResource])(
            _d3d11Device, sharedHandle, &textureIid, &sharedTexture11);
        if (hr < 0 || sharedTexture11 == IntPtr.Zero)
        {
            reason = $"D3D11 OpenSharedResource 失败：0x{hr:X8}";
            return false;
        }

        _sharedTexture11 = sharedTexture11;

        var outDesc = new VideoProcessorOutputViewDesc
        {
            ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D,
            MipSlice = 0,
        };
        IntPtr outputView = IntPtr.Zero;
        hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, VideoProcessorOutputViewDesc*, IntPtr*, int>)Vtbl(_videoDevice)[D3D11VideoDeviceCreateOutputView])(
            _videoDevice, _sharedTexture11, _enumerator, &outDesc, &outputView);
        if (hr < 0 || outputView == IntPtr.Zero)
        {
            reason = $"CreateVideoProcessorOutputView 失败：0x{hr:X8}";
            return false;
        }

        _outputView = outputView;

        _surfaceWidth = width;
        _surfaceHeight = height;
        return true;
    }

    private void ReleaseOutputResources()
    {
        Release(ref _outputView);
        Release(ref _sharedTexture11);
        Release(ref _d3d9Surface);
        Release(ref _d3d9Texture);
        _surfaceWidth = 0;
        _surfaceHeight = 0;
    }

    /// <summary>从 D3D11 设备反查它的 DXGI 适配器 LUID，再从 D3D9Ex 里挑同一个适配器。</summary>
    private uint FindD3D11AdapterIndex()
    {
        var index = 0u;
        var dxgiDevice = IntPtr.Zero;
        var adapter = IntPtr.Zero;
        try
        {
            var iid = IID_IDXGIDevice;
            var hr = QueryInterface(_d3d11Device, ref iid, out dxgiDevice);
            if (hr < 0 || dxgiDevice == IntPtr.Zero)
            {
                return 0;
            }

            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtbl(dxgiDevice)[DxgiDeviceGetAdapter])(
                dxgiDevice, &adapter);
            if (hr < 0 || adapter == IntPtr.Zero)
            {
                return 0;
            }

            DxgiAdapterDesc desc = default;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, DxgiAdapterDesc*, int>)Vtbl(adapter)[DxgiAdapterGetDesc])(
                adapter, &desc);
            if (hr < 0)
            {
                return 0;
            }

            var count = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Vtbl(_d3d9)[D3D9GetAdapterCount])(_d3d9);
            for (var i = 0u; i < count; i++)
            {
                Luid luid = default;
                ((delegate* unmanaged[Stdcall]<IntPtr, uint, Luid*, void>)Vtbl(_d3d9)[D3D9GetAdapterLuid])(_d3d9, i, &luid);
                if (luid.LowPart == desc.AdapterLuid.LowPart && luid.HighPart == desc.AdapterLuid.HighPart)
                {
                    index = i;
                    break;
                }
            }
        }
        catch
        {
            index = 0;
        }
        finally
        {
            Release(adapter);
            Release(dxgiDevice);
        }

        return index;
    }

    private static void** Vtbl(IntPtr obj) => *(void***)obj;

    private static int QueryInterface(IntPtr obj, ref Guid iid, out IntPtr result)
    {
        var g = iid;
        IntPtr ppv = IntPtr.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Vtbl(obj)[0])(obj, &g, &ppv);
        result = ppv;
        return hr;
    }

    private static void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero)
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Vtbl(obj)[SlotRelease])(obj);
        }
    }

    private static void Release(ref IntPtr obj)
    {
        if (obj != IntPtr.Zero)
        {
            var p = obj;
            obj = IntPtr.Zero;
            Release(p);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        LockDevice();
        try
        {
            ReleaseOutputResources();
            Release(ref _processor);
            Release(ref _enumerator);
            Release(ref _d3d9Device);
            Release(ref _d3d9);
        }
        finally
        {
            UnlockDevice();
        }
    }

    [DllImport("d3d9.dll")]
    private static extern int Direct3DCreate9Ex(uint sdkVersion, out IntPtr direct3D);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DxgiAdapterDesc
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public Luid AdapterLuid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiRational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DPresentParameters
    {
        public uint BackBufferWidth;
        public uint BackBufferHeight;
        public int BackBufferFormat;
        public uint BackBufferCount;
        public int MultiSampleType;
        public uint MultiSampleQuality;
        public int SwapEffect;
        public IntPtr hDeviceWindow;
        public int Windowed;
        public int EnableAutoDepthStencil;
        public int AutoDepthStencilFormat;
        public uint Flags;
        public uint FullScreen_RefreshRateInHz;
        public uint PresentationInterval;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorContentDesc
    {
        public int InputFrameFormat;
        public DxgiRational InputFrameRate;
        public uint InputWidth;
        public uint InputHeight;
        public DxgiRational OutputFrameRate;
        public uint OutputWidth;
        public uint OutputHeight;
        public int Usage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorInputViewDesc
    {
        public uint FourCC;
        public int ViewDimension;
        public uint MipSlice;
        public uint ArraySlice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorOutputViewDesc
    {
        public int ViewDimension;
        public uint MipSlice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorStream
    {
        public int Enable;
        public uint OutputIndex;
        public uint InputFrameOrField;
        public uint PastFrames;
        public uint FutureFrames;
        public IntPtr ppPastSurfaces;
        public IntPtr pInputSurface;
        public IntPtr ppFutureSurfaces;
        public IntPtr ppPastSurfacesRight;
        public IntPtr pInputSurfaceRight;
        public IntPtr ppFutureSurfacesRight;
    }
}
