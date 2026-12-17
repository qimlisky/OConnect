# third_party —— 原生依赖

这里放程序运行必需、但不适合进版本库的原生库。**二进制全部在 `.gitignore` 里，只提交说明文件。**

- `ffmpeg/` — FFmpeg 8.1 共享库，投屏解码与 YUV→BGRA 转换
- `libheif/` — libheif 1.20.2 单文件，HEIC / HEIF / AVIF 预览

## 为什么二进制不进 git

| 目录 | 体积 | 原因 |
| --- | --- | --- |
| `ffmpeg/bin/x64/` | 132.1 MB（其中 `avcodec-62.dll` 116 MB） | 每次改代码都会被 git 当成大文件副本，仓库会被撑到几百 MB，clone 和 diff 都变慢 |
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

- FFmpeg：BtbN 的 `ffmpeg-n8.1-latest-win64-gpl-shared-8.1.zip`
  （<https://github.com/BtbN/FFmpeg-Builds/releases/tag/latest>），
  解压后把 `bin/avcodec-62.dll`、`bin/avutil-60.dll`、`bin/swscale-9.dll`、`bin/swresample-6.dll`
  四个文件放到 `third_party/ffmpeg/bin/x64/`。**不要带 `avformat`/`avfilter`/`avdevice`** —— 我们用不到裸 Annex-B 之外的容器。
- libheif：NuGet 包 `LibHeif.Native.Runtime 1.20.2` 里的 `runtimes/win-x64/native/libheif.dll`，
  放到 `third_party/libheif/win-x64/`。

放好之后正常 `dotnet build` 即可，`OConnect.Wpf.csproj` 会把它们按 `Link` 指定的相对路径
（`third_party\ffmpeg\bin\x64\`、`third_party\libheif\win-x64\`）拷到输出目录。

> **路径不能改**：这些 dll 不在 exe 同级，代码是显式按相对路径加载的 ——
> FFmpeg 由 `Hosting/CastFfmpegDecoder.cs` 设置 `ffmpeg.RootPath` + `SetDllImportResolver`，
> libheif 由 `OConnect.Core/Media/HeifDecoder.cs` 的四条探测路径找。改成别的目录会直接
> 报 `0x8007007E`（找不到指定的模块），这和「缺 dll」看起来一模一样，别浪费时间。

## 许可与分发

| 组件 | 版本 | 许可 | 说明 |
| --- | --- | --- | --- |
| FFmpeg | 8.1（BtbN `win64-gpl-shared`） | **GPL-3.0**（该构建含 x264/x265 等 GPL 组件） | 内部自用无碍。**对外分发前**应换成同一套文件名的 `lgpl-shared` 构建：H.264 解码与 swscale 都在 LGPL 范围内，本工程不碰 GPL-only 编码器 |
| libheif | 1.20.2（单文件自包含） | **LGPL-3.0**，内嵌 libde265（LGPL-3.0）、aom（BSD-2-Clause） | 动态链接、未修改，符合 LGPL 再链接要求；分发时保留 `libheif/NOTICE.md` 即可 |

详细来源、导入表依赖、为什么不用更小的那套包，见各自的 `NOTICE.md`：

- `ffmpeg/NOTICE.md`
- `libheif/NOTICE.md`

对外分发整个程序时的义务（GPL 部分尤其注意）：

1. 用 LGPL 构建替换 GPL 构建，或按 GPL-3.0 提供完整对应源码；
2. 保留全部 `NOTICE.md` 与许可证原文，并给出源码获取地址；
3. 本项目自身的代码是「保留所有权利」（见根目录 `README.md`「版权与许可」），
   与 `src/OConnect.Wpf/Earbuds` 那部分 GPL-3.0 代码分别处理。