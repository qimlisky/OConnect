# 开发约定

> 面向改代码的人：分层怎么分、设计系统怎么用、哪些约定不能破。
> 项目介绍见仓库根 [`../README.md`](../README.md)；排障见 [`排障手册.md`](排障手册.md)；
> 文件页的规矩单独在 [`文件页.md`](文件页.md)；已知限制见 [`已知限制.md`](已知限制.md)。

---

## 1. 分层

- **`src/OConnect.Core`**：连接、协议、投屏、文件、剪贴板、设备发现等逻辑层。
  改 Core 时注意对外公开的类型与默认值。
- **`src/OConnect.Wpf`**：只做界面与交互（页面、浮窗、托盘、主题、样式）。
  原则上**不在界面层写协议**：需要新能力先在 Core 里加方法，再在 `Hosting/` 装配给页面用。

---

## 2. 目录

```
src/OConnect.Wpf/
  App.xaml(.cs)              资源字典合并 + 启动
  Shell/ShellWindow.xaml     主窗口：自绘标题栏 + 左侧导航 + 内容区
  Themes/
    Palette.Light.xaml       浅色调色板
    Palette.Dark.xaml        深色调色板（键名与浅色完全一致，运行时只换这一个字典）
    Typography.xaml          字体与文字层级
    Controls.xaml            导航项 / 标题栏按钮 / 卡片 / 按钮
    Widgets.xaml             分段选择 / 胶囊 / 开关 / 输入框 / 列表行 / 细滚动条
    ArkeIcons.xaml           界面图标（来自 Arke，AGPL-3.0，见 NOTICE）
    ArkeIconsExtra.xaml      本项目补画的图标
    ThemeManager.cs          切换调色板 + 广播主题变更
  Views/                     八个分区页 + 快捷面板 + 耳机面板 + 浮窗（预览 / 拖拽 / 确认 / 投屏）
  ViewModels/                页面视图模型
  Earbuds/                   耳机设备层（协议 / 会话 / 型号表 / 配置），说明见其 README
  Hosting/                   Core 服务装配、托盘、命令与值转换
  Interop/                   DWM 圆角、深色标题栏、全屏检测等系统互操作
  Assets/                    图标与耳机产品图
src/OConnect.Core/           逻辑层（Net / Transfer / Cast / Devices / Discovery / Media …）
third_party/                 FFmpeg 与 libheif 原生 dll（不进库，见其 README）
docs/                        开发约定、排障手册、文件页说明、已知限制
```

---

## 3. 设计系统（约定不能破）

1. **画刷只用 `DynamicResource` 引**。切换主题时 `ThemeManager` 只替换 `Palette.*.xaml` 一个字典，
   其他字典不动 —— 控件不重建，颜色自动跟上。
2. **颜色不写死在页面里**。要新颜色先在两个调色板里加同名键，再去引用。
3. **字号只走文字层级样式**：`PageTitle 20 / SectionTitle 15 / Body 14 / ListItemText 13 / Caption 12`，
   页面里不出现临时 `FontSize`；确有需要的特殊样式先在 `Typography.xaml` 登记。
4. **圆角只有 6 / 8 / 10 三档**：按钮 6、导航项 8、卡片 10。
5. **窗口圆角交给 DWM**（`DWMWA_WINDOW_CORNER_PREFERENCE`），不用 WPF 的 `WindowChrome.CornerRadius`
   —— 后者最大化时会露白角。
6. **不弹 Win32 `MessageBox`**：统一样式走自绘 `ConfirmWindow`。
7. 字体使用系统字体（Segoe UI Variable / Microsoft YaHei UI / Cascadia Mono），不随程序分发字体文件。

---

## 4. 构建与运行

需要 **.NET 10 SDK**。用 Visual Studio 2022 17.14+ 打开 `OConnect.Wpf.sln` 直接 F5，或：

```powershell
dotnet build .\OConnect.Wpf.sln -c Debug
```

踩过的坑：

- 只编 `OConnect.Core` **不会**更新运行目录；要让改动生效必须编 `OConnect.Wpf.sln`（Release x64）。
- 编之前先把 OConnect 完全退出，否则 DLL 被占用，复制阶段失败（`PRI210 / 0x800704c8`）。
- 启动后看日志里的 `[App] Core DLL：… | 时间 | 版本`：时间不是本次构建时间，说明跑的还是旧 DLL。
- `third_party\ffmpeg` 与 `third_party\libheif` 不进库，缺了不报编译错、只在运行时报加载失败
  （恢复办法见 [`../third_party/README.md`](../third_party/README.md)）。

---

## 5. 耳机（Earbuds）

快捷面板里的「耳机」格来自耳机设备层，目录与协议见 `src/OConnect.Wpf/Earbuds/README.md`。
面板由主窗口标题栏按钮或快捷面板打开。

---

## 6. 版本号与发布

版本号只写在一处：仓库根 `Directory.Build.props` 的 `<Version>`（SemVer：`MAJOR.MINOR.PATCH`）。
`OConnect.Wpf` 与 `OConnect.Core` 都继承它，程序集版本为 `X.Y.Z.0`，设置页关于里显示 `X.Y.Z`。

**GitHub Actions**（`.github/workflows/release.yml`，仅此一个，手动触发）：

| 工作流 | 触发 | 做什么 |
| --- | --- | --- |
| `release.yml` | 手动（Actions → Release → Run workflow，选递增类型） | 按上次 `v*` 标签（没有则按 `Directory.Build.props`）计算新版本号 → 改写 `Directory.Build.props` → 下载 FFmpeg / libheif 原生 dll → `dotnet publish`（Release，win-x64）编译打包 → 打 `vX.Y.Z` 标签并推送 → 创建 GitHub Release 附 `OConnect-vX.Y.Z-win-x64.zip` |

编译失败时不会提交版本号、不会打标签，也不会发布 Release。

递增类型：

| 选项 | 含义 | 示例 |
| --- | --- | --- |
| `patch` | 小版本：修 bug | 1.0.0 → 1.0.1 |
| `minor` | 中版本：加功能 | 1.0.0 → 1.1.0 |
| `major` | 大版本：不兼容改动 | 1.0.0 → 2.0.0 |