# third_party / ffmpeg

FFmpeg 8.1 共享库，只带投屏解码真正用到的那几个模块。

来源：BtbN 的 FFmpeg-Builds `ffmpeg-n8.1-latest-win64-gpl-shared-8.1.zip`
（<https://github.com/BtbN/FFmpeg-Builds/releases/tag/latest>）。

## 文件

| DLL | 体积 | 用途 |
| --- | --- | --- |
| `avcodec-62.dll` | 116.19 MB | H.264 解码（`avcodec_find_decoder` / `avcodec_send_packet` / `avcodec_receive_frame`） |
| `avutil-60.dll` | 2.89 MB | 帧、包、内存、错误码等基础设施 |
| `swscale-9.dll` | 12.35 MB | YUV420P / NV12 → BGRA 的颜色与排布转换（`sws_scale`），颜色矩阵也在这里设 |
| `swresample-6.dll` | 0.71 MB | 预留：以后音频改走 FFmpeg 解码时用 |

不带 `avformat` / `avfilter` / `avdevice`：手机送来的是裸 Annex-B 访问单元，没有容器可解。

## 加载方式

dll 由 `OConnect.Wpf.csproj` 以 Content 项、`Link="third_party\ffmpeg\bin\x64\%(Filename)%(Extension)"`
拷到输出目录的 `third_party\ffmpeg\bin\x64\`（**不在 exe 同级**）。
`Hosting/CastFfmpegDecoder.cs` 用 `ffmpeg.RootPath` + `NativeLibrary.SetDllImportResolver`
按绝对路径加载 —— 改动输出路径会直接 0x8007007E。



## 许可

这份是 **GPL-3.0** 构建（BtbN 的 `gpl-shared` 里含 x264 / x265 等 GPL 组件）。

- 目前只在内部使用，没有问题。
- **对外分发前**必须处理：把同一套文件名（`avcodec-62` / `avutil-60` / `swscale-9` / `swresample-6`）
  换成 BtbN 的 `lgpl-shared` 构建 —— H.264 解码与 swscale 都在 LGPL 范围内，本工程不碰 GPL-only 的编码器；
  或者按 GPL-3.0 提供完整对应源码。
- FFmpeg 本身：<https://ffmpeg.org/legal.html>，源码 <https://ffmpeg.org/download.html>。