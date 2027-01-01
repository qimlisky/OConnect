# third_party / ffmpeg

FFmpeg 8.1.4 共享库，由 [OHelper-FFmpeg](https://github.com/qimlisky/OHelper-FFmpeg) 自建的最小 LGPL 精简构建，只带投屏解码真正用到的那几个模块。

版本：FFmpeg `8.1.4`（自建包版本 `8.1.4-1.0`）

来源：OHelper-FFmpeg Release `v8.1.4-1.0`，
资产 `ffmpeg-8.1.4-1.0-win64-lgpl-shared.zip`：

- 发布页：<https://github.com/qimlisky/OHelper-FFmpeg/releases/tag/v8.1.4-1.0>
- 下载地址：<https://github.com/qimlisky/OHelper-FFmpeg/releases/download/v8.1.4-1.0/ffmpeg-8.1.4-1.0-win64-lgpl-shared.zip>
- SHA-256：`2291964d2582a27193730da3255919acd4497e82b15697600f545a90b5768c18`
- 上游 FFmpeg 8.1.4 源码包：<https://ffmpeg.org/releases/ffmpeg-8.1.4.tar.xz>
- 上游源码包 SHA-256：`8155bdaf6640bfcec206d543a152832d1737a225eb64edf7d9e4f912f0f04bac`
- 构建脚本与配置：OHelper-FFmpeg 仓库 `.github/workflows/release.yml` 和 `ffmpeg/` 源码目录

本地这份与 `.github/workflows/release.yml` 发布时下载的 FFmpeg 版本保持一致。

## 文件

| DLL | 体积 | 用途 |
| --- | --- | --- |
| `avcodec-62.dll` | 2.20 MB | H.264 解码（`avcodec_find_decoder` / `avcodec_send_packet` / `avcodec_receive_frame`）、D3D11VA 硬解、WebP/VP8 图标解码 |
| `avutil-60.dll` | 1.10 MB | 帧、包、内存、错误码等基础设施 |
| `swscale-9.dll` | 1.12 MB | YUV420P / NV12 → BGRA 的颜色与排布转换（`sws_scale`），颜色矩阵也在这里设 |
| `swresample-6.dll` | 0.22 MB | 预留：以后音频改走 FFmpeg 解码时用 |

不带 `avformat` / `avfilter` / `avdevice`：手机送来的是裸 Annex-B 访问单元，没有容器可解。

## 加载方式

dll 由 `OHelper.Wpf.csproj` 以 Content 项、`Link="third_party\ffmpeg\bin\x64\%(Filename)%(Extension)"`
拷到输出目录的 `third_party\ffmpeg\bin\x64\`（**不在 exe 同级**）。
`Hosting/CastFfmpegDecoder.cs` 用 `ffmpeg.RootPath` + `NativeLibrary.SetDllImportResolver`
按绝对路径加载 —— 改动输出路径会直接 0x8007007E。

## 许可

这份是 **LGPL v2.1+** 精简构建（未启用 `--enable-gpl`、`--enable-version3`、`--enable-nonfree`）。

动态链接使用、未修改 FFmpeg 源代码；声明与许可证见压缩包内的 `LICENSE.md`、`COPYING.LGPLv2.1`、`COPYING.LGPLv3`、`NOTICE.md`、`BUILD-INFO.txt`，以及上游 FFmpeg 项目：

- FFmpeg 项目主页：<https://ffmpeg.org>
- 许可说明：<https://ffmpeg.org/legal.html>
- FFmpeg 源码：<https://ffmpeg.org/download.html>
- 本仓库自建源码与构建配置：<https://github.com/qimlisky/OHelper-FFmpeg>
