# third_party —— 原生依赖

这里放程序运行必需、但不适合进版本库的原生库。**二进制全部在 `.gitignore` 里，只提交说明文件。**

- `ffmpeg/` — FFmpeg 8.1 共享库，投屏解码与 YUV→BGRA 转换
- `libheif/` — libheif 1.20.2 单文件，HEIC / HEIF / AVIF 预览
- `arke/` — Arke 图标来源与许可说明

## 仓库外的工具：scrcpy

投屏工具 scrcpy 不在仓库内。`OHelper.Wpf.csproj` 在 `..\..\..\tools\scrcpy\scrcpy.exe` 存在时把它复制到输出目录 `tools\scrcpy\`（本机路径 `D:\Oppo-Connect\tools\scrcpy`）。缺失不会导致编译失败，但依赖 scrcpy 的设备/应用投屏功能不可用；新机器需自行准备。

## 为什么二进制不进 git

| 目录 | 体积 | 原因 |
| --- | --- | --- |
| `ffmpeg/bin/x64/` | 约 133.5 MB（其中 `avcodec-62.dll` 118 MB） | 每次改代码都会被 git 当成大文件副本，仓库会被撑到几百 MB，clone 和 diff 都变慢 |
| `libheif/win-x64/` | 12.47 MB | 同上，而且是可直接从上游拿到的公开产物 |

它们是**可再生的外部产物**，不是我们的源码：版本由 `NOTICE.md` 里写死的上游版本决定，
不需要也不应该靠 git 历史去追溯。要换版本就改 `NOTICE.md`、替换 dll，提交的只是那行说明。

## 新克隆仓库后怎么恢复

两条路，任选其一，产物完全等价。

**① 从隔壁 WinUI 仓库拷（本机最快，两边版本已经对齐）**

```powershell
robocopy ..\..\winui3APP\third_party\ffmpeg  .\third_party\ffmpeg  /E /XD bin /NFL /NDL /NJH /NJS
robocopy ..\..\winui3APP\third_party\libheif .\third_party\libheif /E /NFL /NDL /NJH /NJS
```

**② 从上游下**

- FFmpeg：`n8.1.4-54-gc9f829d653-20261230`（FFmpeg 8.1，FFmpeg-Builds `win64-gpl-shared`）
  - 发布页：<https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/tag/autobuild-2026-12-30-12-43>
  - 下载地址：<https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/autobuild-2026-12-30-12-43/ffmpeg-n8.1.4-54-gc9f829d653-win64-gpl-shared-8.1.zip>
  - SHA-256：`e67fddd7208080ca01de64b7b7f483b1ed501ba12f8642bbf77f73f1487bfec8`
  - 解压后把 `bin/avcodec-62.dll`、`bin/avutil-60.dll`、`bin/swscale-9.dll`、`bin/swresample-6.dll`
    四个文件放到 `third_party/ffmpeg/bin/x64/`。**不要带 `avformat`/`avfilter`/`avdevice`** —— 我们用不到裸 Annex-B 之外的容器。
- libheif：NuGet 包 `LibHeif.Native.Runtime 1.20.2` 里的 `runtimes/win-x64/native/libheif.dll`，
  放到 `third_party/libheif/win-x64/`。
  - 包地址：<https://www.nuget.org/packages/LibHeif.Native.Runtime/1.20.2>
  - 直接下载：<https://api.nuget.org/v3-flatcontainer/libheif.native.runtime/1.20.2/libheif.native.runtime.1.20.2.nupkg>
  - SHA-256：`fcd59e16e4a59871d811fe73b7bc0503f17ebe8f3de28ddd2f626172cdacd989`

放好之后正常 `dotnet build` 即可，`OHelper.Wpf.csproj` 会把它们按 `Link` 指定的相对路径
（`third_party\ffmpeg\bin\x64\`、`third_party\libheif\win-x64\`）拷到输出目录。

> **路径不能改**：这些 dll 不在 exe 同级，代码是显式按相对路径加载的 ——
> FFmpeg 由 `Hosting/CastFfmpegDecoder.cs` 设置 `ffmpeg.RootPath` + `SetDllImportResolver`，
> libheif 由 `OHelper.Core/Media/HeifDecoder.cs` 的四条探测路径找。改成别的目录会直接
> 报 `0x8007007E`（找不到指定的模块），这和「缺 dll」看起来一模一样，别浪费时间。

## 许可与分发

| 组件 | 版本 | 许可 | 说明 |
| --- | --- | --- | --- |
| FFmpeg | `n8.1.4-54-gc9f829d653-20261230`（FFmpeg 8.1，[FFmpeg-Builds](https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/tag/autobuild-2026-12-30-12-43) `win64-gpl-shared`） | **GPL-3.0**（该构建含 x264/x265 等 GPL 组件） | 内部自用无碍。**对外分发前**应换成同一套文件名的 `lgpl-shared` 构建：H.264 解码与 swscale 都在 LGPL 范围内，本工程不碰 GPL-only 编码器 |
| libheif | 1.20.2（单文件自包含，[LibHeif.Native.Runtime](https://www.nuget.org/packages/LibHeif.Native.Runtime/1.20.2)） | **LGPL-3.0**，内嵌 libde265（LGPL-3.0）、aom（BSD-2-Clause） | 动态链接、未修改，符合 LGPL 再链接要求；分发时保留 `libheif/NOTICE.md` 即可 |

详细来源、导入表依赖、为什么不用更小的那套包，见各自的 `NOTICE.md`：

- `ffmpeg/NOTICE.md`
- `libheif/NOTICE.md`

对外分发整个程序时的义务（GPL 部分尤其注意）：

1. 用 LGPL 构建替换 GPL 构建，或按 GPL-3.0 提供完整对应源码；
2. 保留全部 `NOTICE.md` 与许可证原文，并给出源码获取地址；
3. 本项目自身的代码是「保留所有权利」（见根目录 `README.md`「版权与许可」），
   与 `src/OHelper.Wpf/Earbuds` 那部分 GPL-3.0 代码分别处理。