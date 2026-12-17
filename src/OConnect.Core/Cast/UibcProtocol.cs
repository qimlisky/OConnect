// ─── OConnect/ OConnect.Core / UIBC 输入回传帧 ────────────────────
//
// PC（sink）-> 手机（source）的触控 / 滚轮 / 按键。手机侧的解析器是
// `com.oplus.cast` 的 k2/c.java（logcat TAG = **WindowsUibcPolicy**）；
// 三个平台 WIN / MAC / PAD（k2/c、k2/a、k2/b）用的是**同一套解析**，所以线上格式是定死的。
//
//   // k2/c.b(String busId, byte[] p)
//   int k5     = u8(p[2]);        // 可选扩展块长度（我们恒 0）
//   int type   = u8(p[k5 + 5]);   // 0 = 按键、2 = 触控、3 = 滚动
//   int bodyAt = k5 + 6;
//
// ⇒ 固定头 6 字节：`81 00 00 00 00 <type>`
//   第 0 字节必须是 0x81 —— `i2/o.j(byte[])` 用它判定「这是 UIBC」
//   （`Byte.toUnsignedInt(bArr[0]) == 129`），别的值会被当成未知命令丢掉。
//   第 1 / 3 / 4 字节解析器根本不读，填 0 即可。
//
// 触控体（k2/c.p）：
//     +0  action(4, BE)     0 = DOWN、1 = UP、2 = MOVE（就是 MotionEvent 的 action 值）
//     +4  pointerCount(1)
//     +5  每个指针 14 字节：id(4) x(4) y(4) pad(2)
//   **整包末尾 8 字节**：width(2)、height(2)、deviceId(4)；x/y 按这一对宽高等比映射到手机屏幕。
//
// 滚动体（k2/c.o）：x(4) y(4) width(2) height(2) vScroll(4) hScroll(4) deviceId(4)
// 按键体（k2/c.n）：action(1) keyCode(4) scanCode(4) deviceId(4)
//
// [!!] 末尾还要再补 8 字节占位。手机 `PeerConnectionClient` 的 binary 分支是
//   `onBinaryData(Arrays.copyOf(bArr, remaining - 8))` —— **无条件砍掉最后 8 字节**。
//   不补的话被砍掉的恰好是上面那 8 字节的 width/height/deviceId，坐标全局算错。
//
// [*] 头 5 字节 / 尾部占位长度都留了环境变量旋钮（见 <see cref="Header"/> 等），
//   万一真机上判定不对，可以改 `OCONNECT_UIBC_*` 直接试，不用重编译。
// ──────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Globalization;

namespace OConnect.Core.Cast;

/// <summary>
/// 构造手机侧 `WindowsUibcPolicy` 能吃的输入帧（见文件头：格式逐字来自 k2/c.java）。
/// </summary>
public static class UibcProtocol
{
    /// <summary>UIBC 判定字节，必须是 0x81。</summary>
    public const byte Magic = 0x81;

    /// <summary>事件类型（解析器读到的那个字节）。</summary>
    public const byte EventKey = 0;
    public const byte EventTouch = 2;
    public const byte EventScroll = 3;

    /// <summary>MotionEvent 的 action 值，直接原样放进触控体。</summary>
    public const int ActionDown = 0;
    public const int ActionUp = 1;
    public const int ActionMove = 2;

    /// <summary>
    /// 手机 `k2/c.f(int)`：不在 <c>[969, 1008]</c> 的设备号一律折算成 999。
    /// 我们不是那几个专用设备，直接给 999。
    /// </summary>
    public const int DefaultDeviceId = 999;

    /// <summary>固定头（6 字节之外还差最后那个 type 字节，构造时拼）。</summary>
    private static readonly byte[] HeaderPrefix = ReadHeaderPrefix();

    /// <summary>手机收包时会砍掉的尾部字节数；默认 8，可用 <c>OCONNECT_UIBC_TAIL_PAD</c> 覆盖。</summary>
    private static readonly int TailPadding = ReadTailPadding();

    /// <summary>构造一条触控事件（单指）。</summary>
    /// <param name="action"><see cref="ActionDown"/> / <see cref="ActionUp"/> / <see cref="ActionMove"/>。</param>
    /// <param name="x">视频像素坐标（0..width）。</param>
    /// <param name="y">视频像素坐标（0..height）。</param>
    /// <param name="width">坐标系宽度（正常传视频宽度）。</param>
    /// <param name="height">坐标系高度（正常传视频高度）。</param>
    public static byte[] BuildTouch(int action, int x, int y, int width, int height, int deviceId = DefaultDeviceId)
    {
        var frame = new List<byte>(HeaderPrefix.Length + 1 + 4 + 1 + 14 + 8 + TailPadding);

        frame.AddRange(HeaderPrefix);
        frame.Add(EventTouch);

        WriteInt32(frame, action);
        frame.Add(1);                       // pointerCount

        WriteInt32(frame, 0);               // pointer id
        WriteInt32(frame, Clamp(x, 0, Math.Max(0, width)));
        WriteInt32(frame, Clamp(y, 0, Math.Max(0, height)));
        frame.Add(0);                       // pad(2)：解析器按 14 字节步进，多出的两个字节不用
        frame.Add(0);

        // 整包末尾 8 字节：宽 / 高 / 设备号
        WriteInt16(frame, width);
        WriteInt16(frame, height);
        WriteInt32(frame, deviceId);

        AddTailPadding(frame);
        return frame.ToArray();
    }

    /// <summary>构造一条滚轮事件（vScroll &gt; 0 = 向下滚）。</summary>
    public static byte[] BuildScroll(int x, int y, int width, int height, int vScroll, int hScroll = 0,
        int deviceId = DefaultDeviceId)
    {
        var frame = new List<byte>(HeaderPrefix.Length + 1 + 24 + TailPadding);

        frame.AddRange(HeaderPrefix);
        frame.Add(EventScroll);

        WriteInt32(frame, Clamp(x, 0, Math.Max(0, width)));
        WriteInt32(frame, Clamp(y, 0, Math.Max(0, height)));
        WriteInt16(frame, width);
        WriteInt16(frame, height);
        WriteInt32(frame, vScroll);         // 解析器塞进 AXIS_VSCROLL(10)
        WriteInt32(frame, hScroll);         // 解析器塞进 AXIS_HSCROLL(9)
        WriteInt32(frame, deviceId);

        AddTailPadding(frame);
        return frame.ToArray();
    }

    /// <summary>构造一条按键事件（返回键 = KEYCODE_BACK 4）。</summary>
    public static byte[] BuildKey(int action, int keyCode, int scanCode = 0, int deviceId = DefaultDeviceId)
    {
        var frame = new List<byte>(HeaderPrefix.Length + 1 + 13 + TailPadding);

        frame.AddRange(HeaderPrefix);
        frame.Add(EventKey);

        frame.Add((byte)(action & 0xFF));
        WriteInt32(frame, keyCode);
        WriteInt32(frame, scanCode);
        WriteInt32(frame, deviceId);

        AddTailPadding(frame);
        return frame.ToArray();
    }

    // ── 内部 ─────────────────────────────────────────────────────────────────

    private static void AddTailPadding(List<byte> frame)
    {
        for (var i = 0; i < TailPadding; i++)
        {
            frame.Add(0);
        }
    }

    private static void WriteInt16(List<byte> target, int value)
    {
        var v = Clamp(value, 0, ushort.MaxValue);
        target.Add((byte)(v >> 8));
        target.Add((byte)v);
    }

    private static void WriteInt32(List<byte> target, int value)
    {
        target.Add((byte)(value >> 24));
        target.Add((byte)(value >> 16));
        target.Add((byte)(value >> 8));
        target.Add((byte)value);
    }

    private static int Clamp(int value, int min, int max)
    {
        if (value < min)
        {
            return min;
        }

        return value > max ? max : value;
    }

    /// <summary>
    /// 头前缀默认 <c>81 00 00 00 00</c>；<c>OCONNECT_UIBC_HEADER</c> 可以覆盖成任意十六进制串
    /// （解析器只看第 2 字节做偏移、第 5 字节做类型，所以长度必须正好 5）。
    /// </summary>
    private static byte[] ReadHeaderPrefix()
    {
        var fallback = new[] { Magic, (byte)0, (byte)0, (byte)0, (byte)0 };

        var raw = Environment.GetEnvironmentVariable("OCONNECT_UIBC_HEADER");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var cleaned = raw.Trim().Replace(" ", string.Empty).Replace("-", string.Empty);
        if (cleaned.Length != fallback.Length * 2)
        {
            return fallback;
        }

        var bytes = new byte[fallback.Length];
        for (var i = 0; i < bytes.Length; i++)
        {
            if (!byte.TryParse(cleaned.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture,
                    out bytes[i]))
            {
                return fallback;
            }
        }

        return bytes;
    }

    /// <summary>尾部占位字节数，默认 8（手机无条件砍掉最后 8 字节）。</summary>
    private static int ReadTailPadding()
    {
        var raw = Environment.GetEnvironmentVariable("OCONNECT_UIBC_TAIL_PAD");
        if (!string.IsNullOrWhiteSpace(raw) && int.TryParse(raw, out var value) && value is >= 0 and <= 64)
        {
            return value;
        }

        return 8;
    }
}
