# 手机互联工具

在 Windows 上跟 OPPO / 一加 / realme 手机互传文件、同步通知与剪贴板、投屏、看耳机电量并且控制——
界面用 **WPF / .NET 10** 。  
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

### 使用方法  
从release下载，或使用加速链接下载，解压到合适位置，双击运行。  
如果显示需要安装.NET10的可前往[官方下载页](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0/runtime)，点击**运行桌面应用**下面的下载，或者[快捷下载](https://dotnet.microsoft.com/zh-cn/download/dotnet/thank-you/runtime-desktop-10.0.16-windows-x64-installer)(10.0.16,不是最新版本)

- 技术栈：.NET 10 / WPF / C#
- 目标系统：Windows 10 2004+（推荐 Windows 11）
- 当前形态：可运行的测试版，主要页面已接真实数据，少数功能仍在补（见 [`docs/已知限制.md`](docs/已知限制.md)）
- 界面：简体中文，默认浅色，窗口 960×640，左侧导航可收起

要说点吧，可能就是没那么臃肿，占运行内存小，想要什么可以向AI许愿  
这个软件可能还有很多问题，慢慢修吧  
平时随缘看github  
arm64版本还没优化，等有人提了再说吧

---

## 功能现状

| 模块 | 状态 |
| --- | --- |
| 设备发现与连接 | 局域网发现 / 刷新 / 连接 / 断开 / 复制地址 / 忘记设备 |
| 文件浏览与传输 | 官方 `file.*` 协议：一级菜单、目录、分类、相册；上传 / 下载 / 新建 / 重命名 / 删除 / 队列；预览、拖拽上传 |
| 通知中心 | 通知列表（含应用图标）、按应用静音、浮层与气泡、提示音、存量通知三档 |
| 剪贴板同步 | 双向（手机 ↔ PC），走官方 AF 通道 |
| 投屏 | 官方 ODMF(7236) + FFmpeg H.264 软解，独立投屏窗口 |
| scrcpy | 设备 / 应用列表、虚拟屏、参数、命令行、启动 / 停止（独立栏目） |
| 耳机 | 华为 / OPPO / Redmi / 演示模式：电量、降噪、EQ、查找、多设备 |
| 快捷面板 | 设备行 + 状态灯 + 投屏卡 + 应用投屏 + 3×2 宫格 + 耳机页 + 字幕 |
| 托盘 | 两枚图标：主程序（双击开主窗）+ 快捷面板（双击开关面板），右键菜单、Explorer 重启后重挂 |
| 日志 / 设置 | 级别筛选、导出 zip 诊断包；主题、托盘、开机自启、数据位置、通知策略、端口占用 |

---

## 从源码编译

需要 **.NET 10 SDK**。用 Visual Studio 2022 17.14+ 打开 `OHelper.Wpf.sln` 等待vs处理完直接编译即可  
或  
```powershell
dotnet build .\OHelper.Wpf.sln -c Debug
```

**原生依赖要先就位**（不进版本库，见 `.gitignore`）：
下载这些  
- `third_party\ffmpeg\bin\x64\*.dll`（约 132 MB）—— 投屏用，说明见 [`third_party/ffmpeg/NOTICE.md`](third_party/ffmpeg/NOTICE.md)
- `third_party\libheif\win-x64\libheif.dll`（约 12 MB）—— HEIC / HEIF / AVIF 预览用，说明见 [`third_party/libheif/NOTICE.md`](third_party/libheif/NOTICE.md)

**构建不会报错，但运行时会报「加载失败」**。恢复办法见
[`third_party/README.md`](third_party/README.md)。

Release 发布（框架依赖，目标机需装 .NET 10 运行时）：

```powershell
dotnet publish .\src\OHelper.Wpf\OHelper.Wpf.csproj -c Release -r win-x64 --self-contained false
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
src/OHelper.Core/   逻辑层（Net / Transfer / Cast / Devices / Discovery / Media …）
third_party/         FFmpeg 与 libheif 原生 dll（不进库，见其 README）
docs/                开发约定、排障手册、文件页说明、已知限制、托盘图标说明
```

## 数据与日志

默认数据都放在程序目录下的 `data\`（便携）；想放到用户目录，可在「设置 → 数据位置」切到 AppData，下次启动生效并迁移配置
（落到 `%LOCALAPPDATA%\OHelper`）。旧版耳机配置 `%APPDATA%\VivoPodsCC\config.ini`
会在首次启动时自动复制一份过来。

**排障看这里**：[`docs/排障手册.md`](docs/排障手册.md) —— 日志在哪、哪些日志会落盘、
怎么抓一份现场。最常见的坑：`LogSaveCategories` 默认是空数组，**Info 一条都不落盘**，
所以「打了日志却看不到」通常不是代码没跑。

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
| [`docs/版权与许可.md`](docs/版权与许可.md) | 各部分版权归属、第三方组件许可与分发义务 |

---

## 版权与许可

**Copyright © 2026 qimlisky.** 本项目以 **GNU Affero General Public License v3.0（AGPL-3.0）** 发布，
全文见 [`LICENSE`](LICENSE)，第三方组件与来源声明见 [`NOTICE`](NOTICE)。

- 界面图标（`src/OHelper.Wpf/Themes/ArkeIcons.xaml`）来自 [**Arke**](https://github.com/Koimsurai/Arke)（Koimsurai，AGPL-3.0-only），
  调色板与尺寸刻度参考其 `crates/ui/src/theme.rs`；
- `src/OHelper.Wpf/Earbuds/` 的设备层移植自同作者的 [**TwsController**](https://github.com/qimlisky/TwsController)（GPL-3.0），
  Redmi 协议部分参考 [**MiBudsController**](https://github.com/FallenLeeee/MiBudsController)（FallenLeeee，MIT）；
- [**libheif**](https://github.com/strukturag/libheif)（LGPL-3.0）与 [**FFmpeg**](https://ffmpeg.org) 的声明见 `third_party/` 各自目录下的 `NOTICE.md`。

各组件版权归属、许可与分发义务的详细说明见 [`docs/版权与许可.md`](docs/版权与许可.md)。

软件按「现状」提供，不附带任何明示或暗示的担保；使用风险由使用者自行承担。
本项目与 OPPO / 一加 / realme / 华为 / 荣耀 / 小米等厂商无隶属关系，相关商标归各自所有者。  
最后，感谢豆包和DeepSeek提供的算力支持
