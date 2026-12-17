# Arke 界面图标（第三方资源）

`src/OConnect.Wpf/Themes/ArkeIcons.xaml` 里的几何路径，来自 **Arke** 的界面图标：

- 项目：https://github.com/Koimsurai/Arke
- 作者：Koimsurai
- 许可：**GNU Affero General Public License v3.0 only**（见 Arke 仓库 `LICENSE` / `NOTICE`）
- 取用范围：`crates/ui/assets/icons/` 下的 16×16 描边图标（folder、folder-plus、image、kf-download、
  trash、clock、zip、refresh、plus、rename、preview、search、chevron-right、arrow-left、arrow-up、
  sort、more、close、phone、tray、external、info）
- 处理方式：原样取出 SVG 的 `path` / `rect` / `circle` / `line`，转成 WPF 的 geometry 迷你语言，
  **图形未做任何修改**；颜色不写死，统一由 `Path.Stroke` 取主题色。描边宽度仍按 Arke 的 1.3（16 网格）。

## 对许可的影响

这些图标是 AGPL-3.0 作品。把它们并入本仓库后，按 AGPL-3.0 第 13 条与 GPL-3.0 的组合规则，
**对外分发的整体必须按 AGPL-3.0 授权**（不能是 Apache/MIT，也不能只写“All rights reserved”）。
仓库内的 `Earbuds/`（源自 TwsController，GPL-3.0）与该许可兼容。

如果以后要换回宽松许可，只能把这份图标换成自绘或 MIT/ISC 图标集（例如 Lucide），
`ArkeIcons.xaml` 是唯一需要替换的文件，代码侧不用动。

## 怎么用

```xml
<Path Data="{StaticResource Ic.Folder}"
      StrokeThickness="1.3"
      StrokeStartLineCap="Round" StrokeEndLineCap="Round" StrokeLineJoin="Round"
      Stretch="None" Width="16" Height="16"
      Stroke="{DynamicResource TextSecondaryBrush}" />
```

`FilesView.xaml` 里把这一组属性收成了 `ArkeIcon` 样式，直接 `Style="{StaticResource ArkeIcon}"`
再指定 `Data` 和 `Stroke` 即可。放大使用时（预览面板的 56px 文件夹图标）要把 `StrokeThickness`
按比例调小，否则描边会跟着放大。