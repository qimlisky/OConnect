namespace OHelper.Core.Infrastructure;

/// <summary>
/// 日志「保存哪些类型」的筛选（2026-11-26 新增）。
///
/// <para>为什么要有：<c>ONet</c> 的整帧十六进制是日志体积的绝对大头 —— 11-26 23:00 那份 15.6 MB
/// 日志里，`AF 帧`（2944 行）+ `手机 DataBus 帧`（2885 行）+ `可读内容`（2884 行）三类合计 8713 行、
/// 12.5 MB，占 80%，单行 7000~19000 字符；而且 hex 编码是在网络接收线程上**同步**做的。
/// 用户在设置里按类型关掉，既省磁盘又不再拖投屏解码。</para>
///
/// <para>语义：① <see cref="Apply"/> 传 <c>null</c> → 全部保存；
/// ② 传非空集合 → 只保存集合里的类型（大小写不敏感）的 Info；
/// ③ 传空集合 → 一个类型的 Info 都不保存（默认，2026-11-28 起）；
/// ④ **警告和错误永远保存** —— 免得用户为了省日志把真正要排障的证据一起关掉；
/// ⑤ 集合里的类型即使全局日志级别是「警告和错误」或「只记错误」，也会额外记录 Info（见 <see cref="LogService.Write"/>）。</para>
/// </summary>
public sealed class LogSaveFilter
{
    /// <summary>null = 全保存；非 null = 白名单。</summary>
    private volatile HashSet<string>? _enabled;

    /// <summary>当前是不是「全部保存」。</summary>
    public bool IsAll => _enabled is null;

    /// <summary>当前白名单（null = 全部），UI 回显用。</summary>
    public IReadOnlyCollection<string>? Enabled => _enabled;

    /// <summary>
    /// 这个类型是否在「按类别额外记录 Info」白名单里。
    /// 与 <see cref="Allows"/> 不同：这里不包含 Health/Trust 等内置常开类型，
    /// 供 <see cref="LogService.Write"/> 判断是否给选中的模块放行 Info 级别。
    /// </summary>
    public bool IsCategorySelected(string category)
    {
        var enabled = _enabled;
        return enabled is null || enabled.Contains(category);
    }

    /// <summary>
    /// 热路径判据：这个类型现在到底要不要保存。
    ///
    /// <para>[!!] 调用方必须在**构造字符串之前**问这一句。尤其 hex 那种：
    /// 只靠 <c>Write</c> 里丢弃的话，`Convert.ToHexString` 仍然会把十几 KB 转一遍，
    /// 「不保存」只省了写盘，CPU 一分没省 —— 那正是投屏卡顿的来源之一。</para>
    /// </summary>
    public bool IsEnabled(string category, LogLevel level = LogLevel.Info)
        => Allows(category, level);

    /// <summary>真正落到文件/内存的判据（级别 + 类型两个闸门）。</summary>
    public bool Allows(string category, LogLevel level)
    {
        if (level >= LogLevel.Warn)
        {
            return true;    // 警告和错误永远留证据（2026-11-28：Info 才是可选的）
        }

        // 程序自身健康（卡顿/慢动作/异常/崩溃）也永远留证据：用户在设置页勾哪几类日志，
        // 都不该把「程序为什么卡、为什么崩」一起勾掉（2026-11-27）。
        // 连接链路（信任判断、自动/手动拨号、连接结果、设备增删）同样常开：量很小，
        // 却是排查「为什么自动连/为什么连不上」的关键证据（2026-12-31）。
        // Discovery 不常开：AD/广播/SSDP 细节默认全部降到 Debug，避免刷屏。
        if (category is "Health" or "Crash" or "Trust" or "Session" or "Device" or "Update")
        {
            return true;
        }

        var enabled = _enabled;
        return enabled is null || enabled.Contains(category);
    }

    /// <summary>
    /// 设置白名单。<c>null</c> = 全部保存（老配置/没设置过的默认）；
    /// 非 null（包括空集合）= 只保存集合内的类型，空集合就是「一个都不保存，只留错误」。
    /// 改完立即生效；已经写下的日志不回改。
    /// </summary>
    public void Apply(IReadOnlyList<string>? categories)
    {
        if (categories is null)
        {
            _enabled = null;
            return;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in categories)
        {
            var name = category?.Trim();
            if (!string.IsNullOrEmpty(name))
            {
                set.Add(name);
            }
        }

        _enabled = set;
    }
}
