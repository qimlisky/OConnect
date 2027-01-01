# third_party —— 原生依赖

这里放程序运行必需、但不适合进版本库的原生库。**二进制全部在 `.gitignore` 里，只提交说明文件。**

- `ffmpeg/` — FFmpeg 8.1.4 自建 LGPL 精简共享库，投屏解码与 YUV→BGRA 转换
- `libheif/` — libheif 1.20.2 单文件，HEIC / HEIF / AVIF 预览
- `arke/` — Arke 图标来源与许可说明

## 仓库外的工具：scrcpy

投屏工具 scrcpy 不在仓库内。`OHelper.Wpf.csproj` 在 `..\..\..\tools\scrcpy\scrcpy.exe` 存在时把它复制到输出目录 `tools\scrcpy\`（相对于 `src\OHelper.Wpf` 的仓库上级目录 `tools\scrcpy`）。缺失不会导致编译失败，但依赖 scrcpy 的设备/应用投屏功能不可用；新机器需自行准备。

## 为什么二进制不进 git

| 目录 | 体积 | 原因 |
| --- | --- | --- |
| `ffmpeg/bin/x64/` | 约 4.7 MB | 每次改代码都会被 git 当成大文件副本，仓库会被撑大，clone 和 diff 都变慢 |
| `libheif/win-x64/` | 12.47 MB | 同上，而且是可直接从上游拿到的公开产物 |

它们是**可再生的外部产物**，不是我们的源码：版本由 `NOTICE.md` 里写死的上游版本决定，
不需要也不应该靠 git 历史去追溯。要换版本就改 `NOTICE.md`、替换 dll，提交的只是那行说明。

## 新克隆仓库后怎么恢复

**从自建 Release 和 NuGet 下载**

- FFmpeg：`8.1.4-1.0`（[OHelper-FFmpeg](https://github.com/qimlisky/OHelper-FFmpeg) 自建 LGPL 精简共享库）
  - 发布页：<https://github.com/qimlisky/OHelper-FFmpeg/releases/tag/v8.1.4-1.0>
  - 下载地址：<https://github.com/qimlisky/OHelper-FFmpeg/releases/download/v8.1.4-1.0/ffmpeg-8.1.4-1.0-win64-lgpl-shared.zip>
  - SHA-256：`2291964d2582a27193730da3255919acd4497e82b15697600f545a90b5768c18`
  - 解压后把 `bin/x64/avcodec-62.dll`、`bin/x64/avutil-60.dll`、`bin/x64/swscale-9.dll`、`bin/x64/swresample-6.dll`
    四个文件放到 `third_party/ffmpeg/bin/x64/`。**不要带 `avformat`/`avfilter`/`avdevice`** —— 我们用不到裸 Annex-B 之外的容器。
- libheif：NuGet 包 `LibHeif.Native.Runtime 1.20.2` 里的 `runtimes/win-x64/native/libheif.dll`，
  放到 `third_party/libheif/win-x64/`。
  - 包地址：<https://www.nuget.org/packages/LibHeif.Native.Runtime/1.20.2>
  - 直接下载：<https://api.nuget.org/v3-flatcontainer/libheif.native.runtime/1.20.2/libheif.native.runtime.1.20.2.nupkg>
  - SHA-256：`fcd59e16e4a59871d811fe73b7bc0503f17ebe8f3de28ddd2f626172cdacd989`

放好之后正常 `dotnet build` 即可，`OHelper.Wpf.csproj` 会把它们按 `Link` 指定的相对路径
（`third_party\ffmpeg\bin\x64\`、`third_party\libheif\win-x64\`）拷到输出目录。

> **路径不能改**：这些 dll 不在 exe 同级，代码是显式按相对路径加载的 ——
> FFmpeg 由 `src/OHelper.Wpf/Hosting/CastFfmpegDecoder.cs` 设置 `ffmpeg.RootPath` + `SetDllImportResolver`，
> libheif 由 `src/OHelper.Core/Media/HeifDecoder.cs` 的四条探测路径找。改成别的目录会直接
> 报 `0x8007007E`（找不到指定的模块），这和「缺 dll」看起来一模一样，别浪费时间。

## 许可与分发

| 组件 | 版本 | 许可 | 说明 |
| --- | --- | --- | --- |
| FFmpeg | `8.1.4-1.0`（FFmpeg 8.1.4，[OHelper-FFmpeg](https://github.com/qimlisky/OHelper-FFmpeg) 自建精简 LGPL 共享库） | **LGPL-2.1+**（未启用 GPL / version3 / nonfree） | 动态链接、未修改；分发时保留 `ffmpeg/NOTICE.md`，并按 LGPL 要求附带许可文本和源码获取地址 |
| libheif | 1.20.2（单文件自包含，[LibHeif.Native.Runtime](https://www.nuget.org/packages/LibHeif.Native.Runtime/1.20.2)） | **LGPL-3.0**，内嵌 libde265（LGPL-3.0）、aom（BSD-2-Clause） | 动态链接、未修改，符合 LGPL 再链接要求；分发时保留 `libheif/NOTICE.md` 即可 |

详细来源与构建配置见各自的 `NOTICE.md`：

- `ffmpeg/NOTICE.md`
- `libheif/NOTICE.md`

对外分发整个程序时的义务：

1. 保留全部 `NOTICE.md` 与许可证原文，并给出源码获取地址；
2. FFmpeg 已使用自建 LGPL 精简构建，不再引入 GPL 构建；
3. 本项目自身代码以 **AGPL-3.0** 发布（见根目录 `README.md`「版权与许可」与 `LICENSE`）；
   `src/OHelper.Wpf/Earbuds/` 中源自 TwsController 的 GPL-3.0 部分保留其许可声明，与 AGPL-3.0 兼容。
