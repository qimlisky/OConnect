namespace OConnect.Core.Models;

/// <summary>
/// 手机应用列表里的一项（应用投屏用）。
///
/// <para>来源：官方 PC 端从手机收到的 DBS key <c>all_white_app</c>（应用白名单），
/// 前端把它 <c>JSON.parse</c> 成数组后每项取 <c>id</c> / <c>name</c>：
/// 点这一项投屏时，<c>id</c> 直接当 <c>componentName</c>（Android 组件 <c>package/activity</c>），
/// <c>name</c> 当 <c>application_name</c>（窗口标题）。见
/// <c>docs\投屏-应用投屏官方实现-2026-11-22.md</c>。</para>
/// </summary>
public sealed class PhoneAppItem
{
    /// <summary>组件名（官方字段 <c>id</c>），也就是投屏请求里的 <c>componentName</c>。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>显示名（官方字段 <c>name</c>），投屏请求里的 <c>application_name</c>。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>包名（能从组件名里拆出来就用拆出来的，拆不出就用原样）。</summary>
    public string Package { get; set; } = string.Empty;

    /// <summary>图标（官方是内联数据或 URL，形态还没确认；拿不到就留空）。</summary>
    public string? Icon { get; set; }

    /// <summary>给 UI 显示用：没有名字就退回包名/组件名。</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    public override string ToString() => $"{DisplayName}({Id})";
}
