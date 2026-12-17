using System.Windows;

namespace OConnect.Wpf.Views;

/// <summary>
/// 「这一行是当前的拖拽落点」标记。
///
/// <para>为什么用附加属性而不是 <c>Tag</c>：列表行的 <c>Tag</c> 在别处已有用途（菜单项按 Tag 判启用），
/// 再借它当第二种含义容易打架；附加属性名字自带语义，行模板里直接 <c>Trigger Property=</c> 就能描边。</para>
///
/// <para>为什么不在 <c>RemoteEntry</c> 上加属性：那是 Core 的模型，不该知道 WPF 的拖拽状态；
/// 而且虚拟化回收容器时模型上的标记会留在错误的行上。</para>
/// </summary>
public static class DropMarker
{
    public static readonly DependencyProperty IsDropTargetProperty = DependencyProperty.RegisterAttached(
        "IsDropTarget",
        typeof(bool),
        typeof(DropMarker),
        new PropertyMetadata(false));

    public static bool GetIsDropTarget(DependencyObject obj) => (bool)obj.GetValue(IsDropTargetProperty);

    public static void SetIsDropTarget(DependencyObject obj, bool value) => obj.SetValue(IsDropTargetProperty, value);
}