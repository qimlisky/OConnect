namespace OConnect.Core.Cast;

/// <summary>
/// 投屏能力总开关（2026-11-19 加入，2026-11-20 恢复为默认开启）。
///
/// <para>默认**开启**，按官方 O+ 互连的时序工作（见 2026-11-20 抓包定案
/// <c>docs\定案-投屏改为官方时序-2026-11-20.md</c>）：
/// 连接建立 → PC 主动把 7236 的钥匙（<c>rsp_odmf_key</c>）交给手机 → 手机把它缓存起来
/// → 用户在手机上点「投屏」→ 手机拨 7236 → 这一刻才开投屏窗口。</para>
///
/// <para>临时关掉（把投屏入口重新置灰、7236 收到连接回 bye）：
/// 设环境变量 <c>OCONNECT_CAST_ENABLED=0</c> 后重启即可，不用改代码。</para>
/// </summary>
public static class CastCapability
{
    /// <summary>投屏是否可用。默认 <c>true</c> = 按官方时序提供投屏。</summary>
    public static readonly bool Supported = ResolveSupport();

    /// <summary>统一的「不支持」说明 —— 界面、日志、通知共用同一句话，避免各处口径不一。</summary>
    public const string UnsupportedNotice =
        "本版本不支持投屏（投屏入口已置灰）；屏幕镜像请使用「scrcpy」栏目。";

    /// <summary>给手机侧看的短原因（尽量短，别让协议报文变长）。</summary>
    public const string UnsupportedReason = "pc cast unsupported";

    private static bool ResolveSupport()
    {
        var value = Environment.GetEnvironmentVariable("OCONNECT_CAST_ENABLED");
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        // 只有明确写「关」才关；写 1/true/on 与默认等价。
        return value.Trim().ToLowerInvariant() is not ("0" or "false" or "off" or "no");
    }
}
