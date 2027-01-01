# Earbuds —— 耳机控制层

从 `TwsController` 仓库的 `wpf` 目录（TwsController / 原 PodsController.Wpf）搬进来的设备层，
现在由快捷面板的「耳机」格使用。**没有**独立的托盘、热键、控制中心跟随入口 ——
那些属于独立版自己的壳，合并后只保留「面板里能操作的东西」。

配置和日志**跟着主程序的数据根目录走**，默认都在程序目录下，不往 AppData 乱写：

- 默认（便携）：配置 `<程序目录>\data\earbuds\config.ini`，日志 `<程序目录>\data\logs\earbuds-*.log`
- 设置里切到 AppData 后：`%LOCALAPPDATA%\OHelper\earbuds\config.ini`（下次启动生效，配置一并迁移）
- 老版本 `%APPDATA%\VivoPodsCC\config.ini` 在首次启动时复制一次过来，键名不变

## 目录

| 目录 | 放什么 | 一眼要能看出 |
| --- | --- | --- |
| `EarbudsHost.cs` | 面板唯一入口：设置 + 控制器 + 自动识别 + 上次设备回连 | 想接新 UI 只碰这里 |
| `Models/` | 品牌、设备、状态快照、能力矩阵、EQ 选项、多设备行 | 纯数据，无 IO |
| `Devices/` | `EarbudSession` 基类、`DemoSession`、`DeviceHub`，以及按品牌的会话与型号表 | 谁在跟耳机说话 |
| `Protocols/` | 华为 SPP、OPPO 私有、Redmi RCSP 三套帧协议 | 字节怎么拼 |
| `Support/` | 日志、元信息、配置、自动识别、蓝牙枚举、型号识别、空闲回收 | 通用小工具 |
| `Interop/` | P/Invoke、RFCOMM 套接字 | 系统调用 |
| `UI/Controls/` | `BatteryIcon`（15 格量化电池图标） | 自绘控件 |

整套代码在同一个命名空间 `OHelper.Wpf.Earbuds`（`UI.Controls` 单独一节给 XAML 引用），
目录按职责分，不按原来的 Core/Devices 大杂烩分。

## 已接进快捷面板的功能

电量（左 / 右 / 盒 + 充电闪电）、佩戴状态、出声模式三档、3D 全景声、低延迟游戏、
音效 EQ、查找耳机、多设备连接、固件版本、切设备 / 演示模式 / 断开。

未接：vivo 真机（C# 侧没有会话实现，只能演示模式）；Redmi 的 EQ / 查找耳机
（协议侧本来就没接）。面板上这些项按能力矩阵自动隐藏，不会摆一个点不动的控件。

## 许可

Redmi / 小米耳机协议（RCSP 帧、SAFER+ 鉴权、`fd2d` RFCOMM、Config 0x1D/0x2F）
移植自 **FallenLeeee / MiBudsController**，MIT License。来源与移植范围见仓库根 `NOTICE`，
上游许可原文见 <https://github.com/FallenLeeee/MiBudsController>。




