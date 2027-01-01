# third_party / libheif（win-x64）

自带 HEIC / HEIF / AVIF 解码器，供预览窗口使用（`Views/PreviewWindow.xaml.cs` → Core `HeifDecoder`）。

## 为什么带这个

Windows 的 HEIC 支持依赖商店里的 **HEIF 图像扩展**（底层还要 **HEVC 视频扩展** 解 H.265）。
本机实测 `Get-AppxPackage` 里两者都不存在、`System32` 也没有 hevc/heif dll，所以 WIC / `BitmapImage`
必然解不了 HEIC —— 用户的手机照片（OPPO 默认存 HEIC）会落到「这个类型不能内嵌预览」。
这里随包带一份原生解码器，用户不需要装任何商店扩展。

## 文件

| 文件 | 体积 | 说明 |
| --- | --- | --- |
| `libheif.dll` | 12.47 MB | **自包含**单文件，libheif 1.20.2：HEIC 用的 libde265、AVIF 用的 aom 都静态链进去了 |

版本：libheif 1.20.2

来源：NuGet 包 `LibHeif.Native.Runtime 1.20.2`（`runtimes\win-x64\native`）：

- 包地址：<https://www.nuget.org/packages/LibHeif.Native.Runtime/1.20.2>
- 直接下载：<https://api.nuget.org/v3-flatcontainer/libheif.native.runtime/1.20.2/libheif.native.runtime.1.20.2.nupkg>
- SHA-256：`fcd59e16e4a59871d811fe73b7bc0503f17ebe8f3de28ddd2f626172cdacd989`
- 上游项目：<https://github.com/strukturag/libheif>

依赖只剩系统组件（解析导入表确认）：`KERNEL32.dll` + `MSVCP140.dll` / `VCRUNTIME140.dll` /
`VCRUNTIME140_1.dll` / UCRT，即 **VC++ 2015-2022 运行库**，Win10/11 一般随系统或随其它软件已装；
目标机没有就装一次 `VC_redist.x64.exe`，或把这三个 dll 放成 app-local。

## 加载方式

dll 由 csproj 以 Content 项拷到输出目录的 `third_party\libheif\win-x64\`（**不在 exe 同级**），
`OHelper.Core/Media/HeifDecoder.cs` 用 `NativeLibrary.SetDllImportResolver` 按四条固定相对路径探测
（第一条 `libheif.dll`、第二条 `third_party\libheif\win-x64\libheif.dll`）。探测失败时预览窗口会
把 `ProbeNote` 显示在信息栏，不弹框也不崩。

## 为什么不进 git

12.47 MB 的上游二进制，可从 NuGet 原样取得。恢复办法见 `third_party/README.md`。

## [!] 为什么不用 890 KB 那套

早期用的是 `LibHeif.Native.win-x64 1.15.1`：`libheif.dll` 455 KB + `libde265.dll` 435 KB，
看着只有 890 KB，但它**动态链接 `aom.dll`（9.8 MB）和 `libx265.dll`（5 MB）**，
只带两个 dll 时 `NativeLibrary.Load` 直接报 **0x8007007E（找不到指定的模块）**。
换成自包含单文件后依赖问题消失，还顺带能解 AVIF，代价是 12.47 MB。

## 许可

- libheif：**LGPL-3.0** — <https://github.com/strukturag/libheif>
- 内嵌 libde265（HEVC 解码）：**LGPL-3.0** — <https://github.com/strukturag/libde265>
- 内嵌 aom（AV1/AVIF）：**BSD-2-Clause** — <https://aomedia.googlesource.com/aom>

libheif 以**动态链接**方式使用且未修改，符合 LGPL 的再链接要求；
分发时保留本说明与对应许可证即可，并建议一并给出上面的源码获取地址。