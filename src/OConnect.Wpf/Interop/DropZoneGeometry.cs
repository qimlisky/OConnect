namespace OConnect.Wpf.Interop;

/// <summary>
/// 投放窗和拖拽热点的共享几何（移植自 winui3APP/Interop/DropZoneGeometry.cs）。
/// 关键约束：热点矩形必须始终落在探针窗口内部，否则鼠标钩子在探针外面触发，
/// OLE 不会把 DragEnter 发给探针，表现就是“进了热点但没反应”。
/// 单位全部是 DIP；使用方按自己的 DPI 换算成像素。
/// </summary>
internal static class DropZoneGeometry
{
    /// <summary>投放窗宽度（探针与展开态共用）。</summary>
    public const int WidthDip = 300;

    /// <summary>探针/展开态高度：内容两行，96 够用。</summary>
    public const int ProbeHeightDip = 96;

    /// <summary>鼠标钩子热点宽度，必须小于 <see cref="WidthDip"/>。</summary>
    public const int HotspotWidthDip = 270;

    /// <summary>鼠标钩子热点高度，必须小于 <see cref="ProbeHeightDip"/>。</summary>
    public const int HotspotHeightDip = 80;

    /// <summary>探针距主屏工作区右边缘。</summary>
    public const int RightMarginDip = 12;

    /// <summary>探针距主屏工作区底边。</summary>
    public const int BottomGapDip = 8;

    /// <summary>热点距工作区右边缘；比探针右边距更靠内，保证热点不超出探针。</summary>
    public const int HotspotRightInsetDip = 16;

    /// <summary>热点距工作区底边；比探针底边距更靠内。</summary>
    public const int HotspotBottomInsetDip = 10;
}
