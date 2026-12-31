# third_party / ffmpeg

FFmpeg 8.1 共享库，只带投屏解码真正用到的那几个模块。

版本：FFmpeg `n8.1.4-54-gc9f829d653-20261230`（FFmpeg 8.1，FFmpeg-Builds `win64-gpl-shared`）

来源：FFmpeg-Builds 的固定标签 `autobuild-2026-12-30-12-43`，
资产 `ffmpeg-n8.1.4-54-gc9f829d653-win64-gpl-shared-8.1.zip`：

- 发布页：<https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/tag/autobuild-2026-12-30-12-43>
- 下载地址：<https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/autobuild-2026-12-30-12-43/ffmpeg-n8.1.4-54-gc9f829d653-win64-gpl-shared-8.1.zip>
- SHA-256：`e67fddd7208080ca01de64b7b7f483b1ed501ba12f8642bbf77f73f1487bfec8`

本地这份与 `.github/workflows/release.yml` 发布时下载的 FFmpeg 版本保持一致。

## 文件

| DLL | 体积 | 用途 |
| --- | --- | --- |
| `avcodec-62.dll` | 117.98 MB | H.264 解码（`avcodec_find_decoder` / `avcodec_send_packet` / `avcodec_receive_frame`） |
| `avutil-60.dll` | 2.89 MB | 帧、包、内存、错误码等基础设施 |
| `swscale-9.dll` | 11.95 MB | YUV420P / NV12 → BGRA 的颜色与排布转换（`sws_scale`），颜色矩阵也在这里设 |
| `swresample-6.dll` | 0.71 MB | 预留：以后音频改走 FFmpeg 解码时用 |

不带 `avformat` / `avfilter` / `avdevice`：手机送来的是裸 Annex-B 访问单元，没有容器可解。

## 加载方式

dll 由 `OHelper.Wpf.csproj` 以 Content 项、`Link="third_party\ffmpeg\bin\x64\%(Filename)%(Extension)"`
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