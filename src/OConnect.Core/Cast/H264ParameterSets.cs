// ─── OConnect/ OConnect.Core / H.264 参数集处理 ──────────────────
//
// 两个问题都必须在**拿到码流的最早环节**解决，否则错误会一直拖到 UI 才炸，而且不好定位：
//
// 1) **分辨率从哪来**：信令里拿不到。官方 RTSP 那条老路是 DESCRIBE 拿 SDP 里的 SPS，
//    我们走 WebRTC，answer 里一般不写分辨率（`x264` 那些字段不足以还原）。
//    唯一权威来源是**码流里的 SPS**（NAL type 7），所以这里手写一个 SPS 解析器：
//    拿到 `pic_width_in_mbs_minus1` / `pic_height_in_map_units_minus1` / 裁剪信息。
//    有了它，投屏窗口才能在**第一帧之前**就知道该建多大（先 Show 空白再改尺寸会看到跳变，
//    这是「窗口和画面一致」最容易破功的地方，见 `docs/投屏-进程模型施工规划` §8.1）。
//
// 2) **关键帧前面有没有参数集**：Windows 的 H.264 解码器（MediaStreamSource 那条路）
//    要求 SPS/PPS **随带在内**（in-band）才开始解码。手机端编码器通常是每个 IDR 前都带，
//    但也有只在开头带一次的 —— 那种情况下中途接入就永远黑屏且无报错。
//    所以这里把见过的 SPS/PPS 缓存下来，每个关键帧前面检查并补齐。
//
// 为什么不用 FFmpeg 之类：会拖进 native dll，与
// `CastPeer.cs` 头注释里「媒体栈纯托管」的选择冲突。这里的解析量很小，**值得自己写**。
// ──────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;

namespace OConnect.Core.Cast;

/// <summary>
/// 缓存并补写 H.264 参数集（SPS = NAL 7，PPS = NAL 8）。
///
/// [!] 非线程安全：只在 <see cref="CastPeer.OnRtpPacket"/>（RTP 接收线程串行调用）里用。
/// </summary>
public sealed class H264ParameterSets
{
    private byte[]? _sps;
    private byte[]? _pps;

    /// <summary>SPS 与 PPS 都已见过（此时才能解析分辨率 / 补齐关键帧）。</summary>
    public bool IsReady => _sps is not null && _pps is not null;

    /// <summary>从一个访问单元里抽取 SPS / PPS 并缓存。可重复调用。</summary>
    public void Scan(byte[] accessUnit)
    {
        if (accessUnit is null || accessUnit.Length < 6)
        {
            return;
        }

        foreach (var (offset, length) in EnumerateNals(accessUnit))
        {
            if (length < 1)
            {
                continue;
            }

            var nalType = accessUnit[offset] & 0x1F;
            switch (nalType)
            {
                case 7:
                    _sps = Slice(accessUnit, offset, length);
                    break;
                case 8:
                    _pps = Slice(accessUnit, offset, length);
                    break;
            }
        }
    }

    /// <summary>
    /// 解析分辨率。成功返回 true —— 只在 <see cref="Scan"/> 抓到 SPS 之后才有意义。
    /// </summary>
    public bool TryGetResolution(out int width, out int height)
    {
        width = 0;
        height = 0;
        return _sps is not null && TryParseSpsResolution(_sps, out width, out height);
    }

    /// <summary>
    /// 补齐关键帧：如果 <paramref name="accessUnit"/> 里没有 SPS/PPS，就在最前面插一份缓存的。
    /// 非关键帧、或参数集还没抓到时，原样返回。
    /// </summary>
    /// <returns>补齐后的访问单元；无需补或没法补时返回入参本身。</returns>
    public byte[] EnsureInBand(byte[] accessUnit, bool isKeyFrame)
    {
        if (!isKeyFrame || !IsReady || ContainsParameterSets(accessUnit))
        {
            return accessUnit;
        }

        var result = new List<byte>((_sps!.Length + _pps!.Length + 8) + accessUnit.Length);
        AppendWithStartCode(result, _sps);
        AppendWithStartCode(result, _pps);
        result.AddRange(accessUnit);
        return result.ToArray();
    }

    // ── 以下为工具 ────────────────────────────────────────────────────────────

    private static bool ContainsParameterSets(byte[] au)
    {
        foreach (var (offset, _) in EnumerateNals(au))
        {
            var type = au[offset] & 0x1F;
            if (type == 7 || type == 8)
            {
                return true;
            }
        }

        return false;
    }

    private static void AppendWithStartCode(List<byte> sink, byte[] nal)
    {
        sink.Add(0x00);
        sink.Add(0x00);
        sink.Add(0x00);
        sink.Add(0x01);
        sink.AddRange(nal);
    }

    private static byte[] Slice(byte[] source, int offset, int length)
    {
        var result = new byte[length];
        Buffer.BlockCopy(source, offset, result, 0, length);
        return result;
    }

    /// <summary>
    /// 按 Annex-B 起始码切出每个 NAL 的 [偏移, 长度)。
    /// 起始码可能是 3 字节（00 00 01）也可能是 4 字节（00 00 00 01）。
    /// </summary>
    internal static IEnumerable<(int Offset, int Length)> EnumerateNals(byte[] data)
    {
        var start = -1;

        for (var i = 0; i + 2 < data.Length; i++)
        {
            if (data[i] != 0x00 || data[i + 1] != 0x00 || data[i + 2] != 0x01)
            {
                continue;
            }

            // 起始码实际起点前面可能还有一个 0x00（4 字节形态），无所谓，跳过它
            if (start >= 0)
            {
                yield return (start, TrimTrailingZeros(data, start, i));
            }

            start = i + 3;
            i += 2;
        }

        if (start >= 0)
        {
            yield return (start, TrimTrailingZeros(data, start, data.Length));
        }
    }

    private static int TrimTrailingZeros(byte[] data, int start, int endExclusive)
    {
        var end = endExclusive;
        while (end > start && data[end - 1] == 0x00)
        {
            end--;
        }

        return end - start;
    }

    /// <summary>
    /// 解析 SPS -> 图像宽高（像素）。NAL 需**含** 1 字节 NAL 头。
    ///
    /// 参考 H.264 规范 7.3.2.1 seq_parameter_set_data()。VUI 之后的字段与分辨率无关，直接不读。
    /// </summary>
    public static bool TryParseSpsResolution(byte[] nal, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (nal is null || nal.Length < 4)
        {
            return false;
        }

        // RBSP：去掉防竞争字节（0x03）。NAL 头之后才可能有。
        var rbsp = UnescapeRbsp(nal, 1);
        if (rbsp.Length < 2)
        {
            return false;
        }

        try
        {
            var reader = new BitReader(rbsp);

            var profileIdc = reader.ReadBits(8);
            reader.SkipBits(8);                                 // constraint_set flags
            reader.SkipBits(8);                                 // level_idc
            reader.ReadExpGolomb();                             // seq_parameter_set_id

            var chromaFormatIdc = 1;                            // 缺省 = 4:2:0
            var separateColourPlaneFlag = 0;

            // 需要显式读 chroma_format_idc 的 profile 集合（规范附录 A）
            switch (profileIdc)
            {
                case 100:
                case 110:
                case 122:
                case 244:
                case 44:
                case 83:
                case 86:
                case 118:
                case 128:
                case 138:
                case 139:
                case 134:
                case 135:
                    chromaFormatIdc = reader.ReadExpGolomb();
                    if (chromaFormatIdc == 3)
                    {
                        separateColourPlaneFlag = reader.ReadBit();
                    }

                    reader.ReadExpGolomb();                     // bit_depth_luma_minus8
                    reader.ReadExpGolomb();                     // bit_depth_chroma_minus8
                    reader.SkipBits(1);                         // qpprime_y_zero_transform_bypass_flag

                    if (reader.ReadBit() == 1)                  // seq_scaling_matrix_present_flag
                    {
                        var count = chromaFormatIdc != 3 ? 8 : 12;
                        for (var i = 0; i < count; i++)
                        {
                            if (reader.ReadBit() == 1)
                            {
                                SkipScalingList(reader, i < 6 ? 16 : 64);
                            }
                        }
                    }
                    break;
            }

            reader.ReadExpGolomb();                             // log2_max_frame_num_minus4

            switch (reader.ReadExpGolomb())                     // pic_order_cnt_type
            {
                case 0:
                    reader.ReadExpGolomb();                     // log2_max_pic_order_cnt_lsb_minus4
                    break;
                case 1:
                    reader.SkipBits(1);                         // delta_pic_order_always_zero_flag
                    reader.ReadSignedGolomb();                  // offset_for_non_ref_pic
                    reader.ReadSignedGolomb();                  // offset_for_top_to_bottom_field
                    var cycle = reader.ReadExpGolomb();         // num_ref_frames_in_pic_order_cnt_cycle
                    for (var i = 0; i < cycle; i++)
                    {
                        reader.ReadSignedGolomb();              // offset_for_ref_frame[i]
                    }
                    break;
            }

            reader.ReadExpGolomb();                             // max_num_ref_frames
            reader.SkipBits(1);                                 // gaps_in_frame_num_value_allowed_flag

            var widthInMbs = reader.ReadExpGolomb() + 1;
            var heightInMapUnits = reader.ReadExpGolomb() + 1;
            var frameMbsOnly = reader.ReadBit();

            if (frameMbsOnly == 0)
            {
                reader.SkipBits(1);                             // mb_adaptive_frame_field_flag
            }

            reader.SkipBits(1);                                 // direct_8x8_inference_flag

            var cropLeft = 0;
            var cropRight = 0;
            var cropTop = 0;
            var cropBottom = 0;
            if (reader.ReadBit() == 1)                          // frame_cropping_flag
            {
                cropLeft = reader.ReadExpGolomb();
                cropRight = reader.ReadExpGolomb();
                cropTop = reader.ReadExpGolomb();
                cropBottom = reader.ReadExpGolomb();
            }

            if (widthInMbs <= 0 || heightInMapUnits <= 0)
            {
                return false;
            }

            // ChromaArrayType：单独色平面时为 0 => 没有色度分量 => 裁剪系数也是 0
            var chromaArrayType = separateColourPlaneFlag == 1 ? 0 : chromaFormatIdc;
            var subWidthC = chromaArrayType switch
            {
                0 => 0,
                1 or 2 => 2,
                _ => 1,     // 4:4:4
            };
            var subHeightC = chromaArrayType switch
            {
                0 => 0,
                1 => 2,
                _ => 1,     // 4:2:2 / 4:4:4
            };

            var frameHeightFactor = 2 - frameMbsOnly;

            width = (widthInMbs * 16) - (subWidthC * (cropLeft + cropRight));
            height = (frameHeightFactor * heightInMapUnits * 16)
                     - (subHeightC * frameHeightFactor * (cropTop + cropBottom));

            return width > 0 && height > 0;
        }
        catch (IndexOutOfRangeException)
        {
            // SPS 被截断 / 编码端写了我们没覆盖到的分支：宁可拿不到分辨率，也不让码流线程崩
            return false;
        }
    }

    private static void SkipScalingList(BitReader reader, int sizeOfScalingList)
    {
        var lastScale = 8;
        var nextScale = 8;

        for (var j = 0; j < sizeOfScalingList; j++)
        {
            if (nextScale != 0)
            {
                var deltaScale = reader.ReadSignedGolomb();
                nextScale = (lastScale + deltaScale + 256) % 256;
            }

            lastScale = nextScale == 0 ? lastScale : nextScale;
        }
    }

    /// <summary>去掉 NAL  payload 里的防竞争字节（00 00 03 => 00 00）。</summary>
    private static byte[] UnescapeRbsp(byte[] nal, int skipHeader)
    {
        var buffer = new byte[nal.Length - skipHeader];
        var length = 0;
        var zeros = 0;

        for (var i = skipHeader; i < nal.Length; i++)
        {
            var b = nal[i];

            if (zeros >= 2 && b == 0x03)
            {
                zeros = 0;
                continue;   // 丢掉这个 0x03
            }

            buffer[length++] = b;
            zeros = b == 0x00 ? zeros + 1 : 0;
        }

        var result = new byte[length];
        Buffer.BlockCopy(buffer, 0, result, 0, length);
        return result;
    }

    /// <summary>H.264 指数哥伦布码读取器（毫秒并没有多少语法体要看，够用即可）。</summary>
    private struct BitReader
    {
        private readonly byte[] _data;
        private int _bitPos;

        public BitReader(byte[] data)
        {
            _data = data;
            _bitPos = 0;
        }

        public int ReadBit() => ReadBits(1);

        public int ReadBits(int count)
        {
            var value = 0;
            for (var i = 0; i < count; i++)
            {
                var index = _bitPos >> 3;
                if (index >= _data.Length)
                {
                    throw new IndexOutOfRangeException("SPS 位流读越界");
                }

                var bit = (_data[index] >> (7 - (_bitPos & 7))) & 1;
                value = (value << 1) | bit;
                _bitPos++;
            }

            return value;
        }

        public void SkipBits(int count) => _bitPos += count;

        /// <summary>ue(v)：前导零个数 = leadingZeroBits，实际值 = 2^lz - 1 + 后续 lz 位。</summary>
        public int ReadExpGolomb()
        {
            var leadingZeros = 0;
            while (ReadBit() == 0)
            {
                leadingZeros++;

                if (leadingZeros > 31)
                {
                    throw new IndexOutOfRangeException("exp-golomb 前导零异常");
                }
            }

            return leadingZeros == 0 ? 0 : ((1 << leadingZeros) - 1) + ReadBits(leadingZeros);
        }

        /// <summary>se(v)：按 ue 解出 k，再按 k 的奇偶映射成有符号值。</summary>
        public int ReadSignedGolomb()
        {
            var k = ReadExpGolomb();
            return (k & 1) == 1 ? (k + 1) / 2 : -(k / 2);
        }
    }
}
