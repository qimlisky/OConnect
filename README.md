# OHelper 手机互联工具

在 Windows 上跟 OPPO / 一加 / realme 手机互传文件、同步通知与剪贴板、投屏、看耳机电量并且控制——
界面用 **WPF / .NET 10** 从零搭出来。  
手机不多，OS 16.0.7亲测能用  

### 使用此软件时需要在自己信任的局域网内使用，请不要在公共网络上使用此软件（必读）   
**本项目仅供学习参考**  
所以使用任何手机都应该只连接自己信任的局域网  
此软件可能会存在不安全的问题，已经修了很多了  
使用此软件及代表你已经了解到了学习风险，并且**自己承担相应风险**  

---

> 本项目与 OPPO、一加、realme、欢太**没有任何隶属或授权关系**；OHelper 是本项目自己的名字。
> 本项目不包含任何云端功能，全部走局域网直连。  
> 如有侵权请及时联系
**本项目仅供学习参考**

---

使用方法，解压到合适位置，双击运行。  
如果显示需要安装.NET10的可前往[官方下载页](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0/runtime)，点击**运行桌面应用**下面的下载，或者[快捷下载](https://dotnet.microsoft.com/zh-cn/download/dotnet/thank-you/runtime-desktop-10.0.16-windows-x64-installer)(10.0.16不是最新版本)

- 技术栈：.NET 10 / WPF / C#
- 目标系统：Windows 10 2004+（推荐 Windows 11）
- 当前形态：可运行的测试版，主要页面已接真实数据，少数功能仍在补（见 [`docs/已知限制.md`](docs/已知限制.md)）
- 界面：简体中文，默认跟随系统浅色 / 深色主题，窗口 960×640，左侧导航可收起

要说有点吧，可能就是没那么臃肿，占运行内存小，像要什么可以向AI许愿  
这个软件可能还有很多问题，慢慢修吧  
平时随缘看github  
arm64版本还没优化，等有人提了再说吧

---

## 功能现状

| 模块 | 状态 |
| --- | --- |
| 设备发现与连接 | 局域网发现 / 刷新 / 连接 / 断开 / 复制设备地址 / 忘记设备；支持「无感连接」与「有感连接」，受信任设备可自动重连 |
| 文件浏览与传输 | 官方 `file.*` 协议：一级菜单、目录、分类、相册；上传 / 下载 / 新建 / 重命名 / 删除 / 队列；预览、拖拽上传；任务串行执行、连接建立前的可重试错误自动重试；支持 `--send` 命令行快速发送与右键「发送到手机」 |
| 通知中心 | 通知列表（含应用图标）、按应用过滤 / 静音、白名单 / 黑名单、按应用「额外记录」、通知记录加密保存本机（512 KB 分段、最多约 1 MB，重启后仍能看到之前记录）、弹出样式与停留时间、提示音、连接前存量通知；相关设置统一在「通知」页内 |
| 剪贴板同步 | 双向（手机 ↔ PC），走官方 AF 通道；默认关闭，可在设置页开启 |
| 投屏 | 官方 ODMF(7236) 整屏 / 应用投屏；FFmpeg 8.1.4 自建 LGPL 精简库，优先 D3D11VA 硬解、失败自动回退软解 |
| scrcpy | 设备 / 应用列表、按需镜像或虚拟屏、参数与命令行、启动 / 停止（独立栏目，需自行准备 scrcpy） |
| 耳机 | 华为 / OPPO / Redmi / 演示模式：电量、降噪、EQ、查找、多设备；支持自动扫描已连接的受支持耳机 |
| 快捷面板 | 从托盘图标 / 托盘菜单打开：设备行 + 状态灯 + 投屏卡 + 应用投屏 + 3×2 宫格 + 耳机页 + 字幕 |
| 托盘 | 两枚图标：主程序（显示主窗）+ 快捷面板；支持关闭最小化到托盘、启动时后台运行、Explorer 重启后重挂 |
| 日志与诊断 | 日志页支持级别筛选、只看程序、自动滚动；设置页可按类别额外记录 Info 日志；支持导出 zip 诊断包，以及端口占用检测与处理 |
| 设置 | 主题 / 强调色、开机自启、托盘行为、连接方式与受信任设备、下载目录、右键「发送到手机」、剪贴板同步、数据与日志、检查更新（完整包 / 增量包，可填更新镜像 / 加速站，新版本启动失败自动回滚） |

---

## 快速开始

需要 **.NET 10 SDK**。用 Visual Studio 2026 18.0+ 打开 `OHelper.Wpf.sln` 直接 F5 即可（`net10.0` 需要 Visual Studio 18.0+）。
首次在新机器上构建前，还要把 Windows SDK 投影程序集放进 NuGet 缓存，步骤与踩坑见 [`docs/DEVELOPMENT.md`](docs/DEVELOPMENT.md) 第 4 节。

```powershell
dotnet build .\OHelper.Wpf.sln -c Debug
```

**原生依赖要先就位**（不进版本库，见 `.gitignore`）：

- `third_party\ffmpeg\bin\x64\*.dll`（约 4.7 MB）—— 投屏用，说明见 [`third_party/ffmpeg/NOTICE.md`](third_party/ffmpeg/NOTICE.md)
- `third_party\libheif\win-x64\libheif.dll`（约 12 MB）—— HEIC / HEIF / AVIF 预览用，说明见 [`third_party/libheif/NOTICE.md`](third_party/libheif/NOTICE.md)
- 仓库外的 `tools\scrcpy\scrcpy.exe`（不在仓库内）—— scrcpy 页使用；存在时构建会复制到输出目录，缺失不影响编译，但 scrcpy 相关功能不可用，需自行准备

**原生库缺失时构建不会报错，但运行时会报「加载失败」**。恢复办法见
[`third_party/README.md`](third_party/README.md)。

Release 发布（框架依赖，目标机需装 .NET 10 运行时）：

```powershell
dotnet publish .\src\OHelper.Wpf\OHelper.Wpf.csproj -c Release -r win-x64 --self-contained false
```

命令行快速发送文件或目录（程序未运行会启动并在手机连上后入队，已运行会转发给现有实例，不额外唤起窗口）：

```powershell
.\OHelper.exe --send "D:\path\to\file.zip" "D:\path\to\folder"
```

---

## 目录

```
src/OHelper.Wpf/
  Shell/        主窗口：自绘标题栏 + 左侧导航 + 内容区
  Views/        八个分区页面 + 快捷面板 + 耳机面板 + 各种浮窗（预览 / 拖拽 / 确认）
  ViewModels/   页面视图模型
  Themes/       深浅两套调色板、字体、控件样式
  Earbuds/      耳机设备层（协议 / 会话 / 型号表 / 配置），说明见其 README
  Hosting/      Core 服务装配、命令与值转换、托盘
  Interop/      DWM 圆角、深色标题栏
  Assets/       图标与耳机产品图
src/OHelper.Core/   逻辑层（Net / Transfer / Cast / Devices / Discovery / Media / Updates …）
third_party/         FFmpeg、libheif 等原生依赖（dll 不进库，见其 README）与 Arke 图标来源说明
tests/               静态开发约定检查（Check-Conventions.ps1）
docs/                开发约定、排障手册、文件页说明、已知限制、卸载缓存、版权与许可、更新日志
```

## 数据与日志

默认数据都放在程序目录下的 `data\`（便携）；想放到用户目录，可在「设置 → 数据与日志」切到 AppData，下次启动生效并迁移配置与耳机设置
（落到 `%LOCALAPPDATA%\OHelper`）。旧版耳机配置 `%APPDATA%\VivoPodsCC\config.ini`
会在首次启动时自动复制一份过来。

日志默认记录警告和错误；可在「设置 → 数据与日志」调整全局日志级别，或按类别勾选需要额外记录 Info 日志的模块（未勾选模块仍按全局级别记录，「程序健康 / 崩溃」记录始终保留）。日志页顶部的「日志设置」按钮可直接跳到这一设置卡片。

**排障看这里**：[`docs/排障手册.md`](docs/排障手册.md) —— 日志在哪、哪些日志会落盘、
怎么抓一份现场。日志页顶部「导出诊断」会把最近的日志、配置与环境信息打包到桌面的
`OHelper-diagnostics-yyyyMMdd-HHmmss.zip`，出问题直接发这个文件即可。

---

## 常见问题

### 官方 OPPO 互联占用端口，导致连不上

官方 OPPO 互联及其后台进程（如 `devicespace.exe`、`pantaChannelService.exe`）会占用本程序需要的 `10152 / 46999 / 7236` 端口。要用本程序连接手机，需要你自行退出官方程序或解决端口占用问题（可在「设置 → 诊断与端口」查看占用情况），之后本程序会自动恢复监听。本程序不会干预或结束官方程序。

---

## 文档

| 文档 | 讲什么 |
| --- | --- |
| [`docs/DEVELOPMENT.md`](docs/DEVELOPMENT.md) | 开发约定：设计系统、五档字号、圆角、页面与 Core 的分工 |
| [`docs/排障手册.md`](docs/排障手册.md) | 日志位置、落盘规则、抓现场步骤、常见现象 |
| [`docs/文件页.md`](docs/文件页.md) | 文件页两栏结构、进入时序、改动注意点与参数 |
| [`docs/已知限制.md`](docs/已知限制.md) | 当前版本的已知限制 |
| [`docs/卸载缓存.md`](docs/卸载缓存.md) | 卸载后残留的缓存、快捷方式、注册表项与数据目录 |
| [`docs/版权与许可.md`](docs/版权与许可.md) | 各部分版权归属、第三方组件许可与分发义务 |
| [`docs/更新日志.md`](docs/更新日志.md) | 当前版本面向用户的更新内容（Release 说明来源） |

---

## 版权与许可

**Copyright © 2027 qimlisky.** 本项目以 **GNU Affero General Public License v3.0（AGPL-3.0）** 发布，
全文见 [`LICENSE`](LICENSE)，第三方组件与来源声明见 [`NOTICE`](NOTICE)。

- 界面图标（`src/OHelper.Wpf/Themes/ArkeIcons.xaml`）来自 [**Arke**](https://github.com/Koimsurai/Arke)（Koimsurai，AGPL-3.0-only），
  调色板与尺寸刻度参考其 `crates/ui/src/theme.rs`；浅 / 深色配色角色、侧栏选中态与通知卡片列表风格另参考
  [**xiaomi-interconnect**](https://github.com/YunZiA/xiaomi-interconnect)（YunZiA，AGPL-3.0）；
- `src/OHelper.Wpf/Earbuds/` 的设备层移植自同作者的 [**TwsController**](https://github.com/qimlisky/TwsController)（GPL-3.0），
  Redmi 协议部分参考 [**MiBudsController**](https://github.com/FallenLeeee/MiBudsController)（FallenLeeee，MIT）；
- [**libheif**](https://github.com/strukturag/libheif)（LGPL-3.0）与 [**FFmpeg**](https://ffmpeg.org) 8.1.4（[OHelper-FFmpeg](https://github.com/qimlisky/OHelper-FFmpeg) 自建 LGPL 精简共享库）的声明见 `third_party/` 各自目录下的 `NOTICE.md`。

各组件版权归属、许可与分发义务的详细说明见 [`docs/版权与许可.md`](docs/版权与许可.md)。

软件按「现状」提供，不附带任何明示或暗示的担保；使用风险由使用者自行承担。
本项目与 OPPO / 一加 / realme / 华为 / 荣耀 / 小米等厂商无隶属关系，相关商标归各自所有者。  
最后，感谢豆包和DeepSeek提供的算力支持
