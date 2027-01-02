# 开发约定

> 面向改代码的人：分层怎么分、设计系统怎么用、哪些约定不能破。
> 项目介绍见仓库根 [`../README.md`](../README.md)；排障见 [`排障手册.md`](排障手册.md)；
> 文件页的规矩单独在 [`文件页.md`](文件页.md)；已知限制见 [`已知限制.md`](已知限制.md)。

---

## 1. 分层

- **`src/OHelper.Core`**：连接、协议、投屏、文件、剪贴板、设备发现等逻辑层。
  改 Core 时注意对外公开的类型与默认值。
- **`src/OHelper.Wpf`**：界面、交互、主题、托盘与装配层。
  原则上**不在界面层写协议**：需要新能力先在 Core 里加方法，再在 `Hosting/` 装配给页面用。
  - 存量例外：`Hosting/CastFfmpegDecoder.cs`（FFmpeg 解码）、`Hosting/CastSessionHost.cs`、`Hosting/ClipboardSyncService.cs`（剪贴板同步，直接处理 DataBus 46999 与 `PublishClipboard`）以及 `AppHost.cs` 中的部分业务编排仍留在 Wpf 层，属于历史遗留，暂不要求整体迁移。改到这些文件时不要继续扩大其职责，新增同类逻辑仍按上面的原则放 Core。

---

## 2. 目录

```
src/OHelper.Wpf/
  App.xaml(.cs)              资源字典合并 + 启动
  app.manifest               应用清单
  icon/                      exe 与窗口图标（随输出复制）
  Shell/ShellWindow.xaml     主窗口：自绘标题栏 + 左侧导航 + 内容区
  Themes/
    Palette.Light.xaml       浅色调色板
    Palette.Dark.xaml        深色调色板（键名与浅色完全一致，运行时只换这一个字典）
    Typography.xaml          字体与文字层级
    Controls.xaml            导航项 / 标题栏按钮 / 卡片 / 按钮
    Widgets.xaml             分段选择 / 胶囊 / 开关 / 输入框 / 列表行 / 细滚动条
    ArkeIcons.xaml           界面图标（来自 Arke，AGPL-3.0，见 NOTICE）
    ArkeIconsExtra.xaml      本项目补画的图标
    ThemeManager.cs          切换调色板 + 广播主题变更
    AccentSettings.cs        强调色配置读写
  Views/                     八个分区页 + 快捷面板 + 耳机面板 + 浮窗（预览 / 拖拽 / 确认 / 投屏）
  ViewModels/                页面视图模型
  Earbuds/                   耳机设备层（协议 / 会话 / 型号表 / 配置），说明见其 README
  Hosting/                   Core 服务装配、托盘、命令与值转换（含部分存量业务逻辑，见第 1 节）
  Interop/                   DWM 圆角、深色标题栏、全屏检测等系统互操作
  Assets/                    图标与耳机产品图
src/OHelper.Core/            逻辑层（Net / Transfer / Cast / Devices / Discovery / Media …）
third_party/                 原生依赖：ffmpeg、libheif（二进制不进库）与 arke（图标来源与许可说明），见其 README
tests/Check-Conventions.ps1  静态开发约定检查
docs/                        开发约定、排障手册、文件页说明、已知限制、卸载缓存、版权与许可、更新日志
docs-private/                本地私有改动笔记（被 .gitignore 忽略，不进公开仓库）
```

---

## 3. 设计系统（约定不能破）

1. **画刷只用 `DynamicResource` 引**。切换主题时 `ThemeManager` 只替换 `Palette.*.xaml` 一个字典，
   其他字典不动 —— 控件不重建，颜色自动跟上。
2. **颜色不写死在页面里**。要新颜色先在两个调色板里加同名键，再去引用。
3. **字号只允许主题已登记的值**：`PageTitle 20 / PageSubtitle 13 / SectionTitle 15 / CardTitle 15（继承 SectionTitle） / Body 14 / Caption 12 / ListItemText 13 / EmphasisText 16 / MetricNumber 30 / MetricUnit 13 / TinyText 11 / MonoCaption 11 / MonoValue 12`。常规文本优先使用文字样式；按钮、输入框和局部文本为避免带入整组 Margin、LineHeight，可直接写相同层级的整数 `FontSize`。禁止再增加 `11.5 / 12.5 / 13.5` 等零碎值；特殊展示文本先在 `Typography.xaml` 登记再使用。MDL2 图标、图形字形的尺寸不属于正文字号。
4. **圆角只有 6 / 8 / 10 三档**：按钮 6、导航项 8、卡片 10。圆形头像/图标底、状态点、开关、进度条、滚动条和胶囊属于几何图形，按实际尺寸设置半径，不机械套用卡片圆角。
5. **窗口圆角交给 DWM**（`DWMWA_WINDOW_CORNER_PREFERENCE`），不用 WPF 的 `WindowChrome.CornerRadius`
   —— 后者最大化时会露白角。
6. **不弹 Win32 `MessageBox`**：统一样式走自绘 `ConfirmWindow`；仅命令行无主窗口兜底场景例外。
7. 字体使用系统字体（Segoe UI Variable / Microsoft YaHei UI / Cascadia Mono），不随程序分发字体文件。
8. 不为统一规范大幅重排旧页面；新增或改到的控件必须使用上述层级与档位，不再扩大例外。

---

## 4. 构建与运行

需要 **.NET 10 SDK**。用 Visual Studio 2026 18.0+ 打开 `OHelper.Wpf.sln`（`net10.0` 需要 Visual Studio 18.0+），或使用 dotnet CLI：

```powershell
dotnet build .\OHelper.Wpf.sln -c Release
```

- **运行目录**：`src\OHelper.Wpf\bin\Release\net10.0-windows\`（其中包含 `data\`、`tools\`、`third_party\` 等）。只编 `OHelper.Core` 只会更新 `src\OHelper.Core\bin\...`，**不会**更新运行目录；要让改动生效，必须构建或发布 `OHelper.Wpf` 项目（它会通过 `ProjectReference` 连带构建 Core），也可以直接构建整个 `OHelper.Wpf.sln` 的 Release 配置。Debug 只输出到 `bin\Debug\...`，用于临时调试，不是日常运行目录。
- 编之前先把 OHelper 完全退出，否则 DLL 被占用，复制阶段失败（`PRI210 / 0x800704c8`）。
- 启动后看日志里的 `[App] 启动 OHelper WPF vX.Y.Z.0（.NET …）`（`AppHost.cs` 启动处输出，版本号来自 `OHelper.Core` 程序集）：版本号要和本次 `Directory.Build.props` 的 `<Version>` 一致，对不上说明跑的还是旧包。
- **Windows SDK 投影程序集**：`OHelper.Wpf.csproj` 通过 `HintPath` 直接引用 NuGet 缓存中的 `Microsoft.Windows.SDK.NET.Ref 10.0.19041.87`（`Microsoft.Windows.SDK.NET.dll`、`WinRT.Runtime.dll`），不是 `PackageReference`，`dotnet restore` 不会自动拉取。新机器首次构建前要先把它解压到全局 NuGet 缓存的 `microsoft.windows.sdk.net.ref\10.0.19041.87\` 目录（需包含 `lib\net9.0\` 下的两个 dll）。可用 `dotnet nuget locals global-packages --list` 确认实际缓存目录，也可通过 MSBuild 属性 `WindowsSdkNetRefDir` 指向包含这两个 DLL 的其他目录；`release.yml` 的“准备原生依赖”步骤会自动处理默认缓存目录。缺了会先报 MSB3245 警告，随后因找不到 WinRT 类型而编译失败。
- **scrcpy**：不在仓库内。`OHelper.Wpf.csproj` 在 `..\..\..\tools\scrcpy\scrcpy.exe` 存在时把它复制到输出目录 `tools\scrcpy\`（相对 `src\OHelper.Wpf` 往上三级的仓库上级目录，即 `wpf` 仓库所在目录的上一级下的 `tools\scrcpy\scrcpy.exe`）。缺失不会导致编译失败，但依赖 scrcpy 的设备/应用投屏功能不可用；新机器需自行准备。
- `third_party\ffmpeg` 与 `third_party\libheif` 不进库，缺了不报编译错、只在运行时报加载失败
  （恢复办法见 [`../third_party/README.md`](../third_party/README.md)）。
- **对 Agent 助手**：没有用户在当前对话明确授权时，不执行任何构建命令（`dotnet build/publish/run`、`msbuild`），不启动程序、不实机测试；只做静态检查并在交接里说明“未编译、未真机验证”。项目或会话规则另有要求时以项目规则为准。

---

## 5. 耳机（Earbuds）

快捷面板里的「耳机」格来自耳机设备层，目录与协议见 `src/OHelper.Wpf/Earbuds/README.md`。
快捷面板从托盘图标或托盘菜单打开（主窗口标题栏不再放快捷面板按钮）；耳机内容在快捷面板的耳机格内展开，连接耳机后会自动弹出快捷面板的精简耳机卡，设置里的自动扫描命中耳机时也可直接展开（自动扫描默认关闭，开启后生效）。

---

## 6. 版本号与发布

版本号只写在一处：仓库根 `Directory.Build.props` 的 `<Version>`（SemVer：`MAJOR.MINOR.PATCH`）。
`OHelper.Wpf` 与 `OHelper.Core` 都继承它，程序集版本为 `X.Y.Z.0`，设置页关于里显示 `X.Y.Z`。

发布只走 `.github/workflows/release.yml`（手动触发）：Actions → Release → Run workflow，选择递增类型。工作流开头先校验触发分支必须是 `main`（非 `main` 直接失败）。流程为：按最近一个 `v*` 标签（没有则按 `Directory.Build.props`）计算新版本号 → 改写 `Directory.Build.props` → 下载 FFmpeg / libheif 原生 dll，并把 `Microsoft.Windows.SDK.NET.Ref` 解压进 NuGet 缓存 → `dotnet publish`（Release，win-x64，框架依赖）→ 在 `dist/` 生成发布物 → 提交版本号、打 `vX.Y.Z` 标签并推送 `main` → 使用 `docs/更新日志.md` 作为说明创建 GitHub Release → 清空 `docs/更新日志.md` 并提交推送到 `main`，开始累积下一版本的更新条目 → 将 `main` 自动合并回 `develop`（有冲突则工作流失败，需手动处理）。

Release 附件包括：

- `OHelper-vX.Y.Z-win-x64.zip`：完整包
- `manifest-vX.Y.Z.json`：完整包文件清单（路径、大小、SHA-256，跳过 `data/`）
- `update.json`：客户端增量更新索引（版本、完整包与可用增量包的信息）
- `patch-vX.Y.Z-from-vA.B.C-win-x64.zip`：上一版本有 manifest 时才生成的增量包，内含 `patch-manifest.json`

完整包更新时，客户端会取当前版本与目标版本的 `manifest-vX.Y.Z.json` 对比：当前版本清单里有、目标版本清单里没有的文件会交给更新脚本删除（删除前先备份，失败回滚）；任一份清单拿不到就跳过清理。只删除官方清单内的旧文件，不会碰用户自行放进程序目录的文件，也永不碰 `data/`。

编译失败时不会提交版本号、不会打标签，也不会发布 Release。

递增类型：

| 选项 | 含义 | 示例 |
| --- | --- | --- |
| `patch` | 小版本：修 bug | 1.0.0 → 1.0.1 |
| `minor` | 中版本：加功能 | 1.0.0 → 1.1.0 |
| `major` | 大版本：不兼容改动 | 1.0.0 → 2.0.0 |

发布注意：

- 修改工作流后使用 **Run workflow 重新发起一次**，不要重跑旧的失败 run。
- 发布时明确从 `main` 发起（工作流会校验，非 `main` 直接失败；git push 会把版本提交写回 `main`）；`develop` / `develop-local` 不要触发 Release。
- 下载/检查上一版本 manifest 的步骤要正确设置退出码，不能把“上一版没有 manifest，只发完整包和 `update.json`”误判为任务失败。
- **标签已推送但创建 Release 失败**：工作流没有回滚步骤，标签和版本提交已经留在远端，直接重跑会以这个新标签为基准再升一版。先修复失败原因，再为现有标签手动创建 Release 并补齐附件；或者删除该标签、回退版本提交后重新 Run workflow。
- FFmpeg 等原生依赖在工作流中固定下载地址与版本，避免上游变动导致构建不可复现。
- `docs/更新日志.md` 只写面向用户的更新条目，不要写维护说明；每次创建 Release 后工作流会自动清空它并提交到 `main`，之后提交到 `develop` 的新改动继续写进该文件，直到下一次版本更新。
- 发布完成后工作流会把 `main` 自动合并回 `develop`，保持版本号和更新日志同步；如果两边都改了同一个文件导致冲突，自动合并会失败并停住，需要手动解决冲突后推送。

---

## 7. C# 代码规范

目标：任何人（包括后续维护者和 AI 助手）改代码时按同一套标准写，减少“能跑但风格不一致”的改动。

### 7.1 基本风格与命名

- 使用项目现有配置：`TargetFramework` 为 `net10.0` / `net10.0-windows`，`Nullable` 与 `ImplicitUsings` 已开启，`LangVersion` 为 `latest`。提交前（或用户授权编译时）消除新增警告；不能编译时用静态检查说明风险。不用 `null!`、`#pragma warning disable` 去掩盖真实问题，确有必要时写清楚理由和边界。
- 命名约定：
  - 类型、方法、属性、事件、常量、`static readonly` 字段：`PascalCase`
  - 局部变量、参数：`camelCase`
  - 私有实例字段：`_camelCase`（沿用 `_log`、`_settings`、`_gate` 等现有写法）
  - 异步方法加 `Async` 后缀（事件处理器除外）
  - 接口以 `I` 开头；泛型参数以 `T` 开头
- 保持现有文件组织：一个文件一个主要类型；文件名与公开类型一致；命名空间与目录对应；沿用文件级命名空间写法。存量例外：`Earbuds/Support/AppMeta.cs` 同时放了 `AppMeta` 与耳机模块用的 `AppPaths` 包装，暂不拆；耳机模块下次大改时一并评估拆分。新类型仍须遵守本条。
- `var` 在右侧类型明显或能推断时使用；复杂泛型、初始化类型不明确或需要强调语义时写完整类型。不要为“少写类型”牺牲可读性，也不要机械地把所有 `var` 改回去。
- 能用只读/不可变就不要暴露可变集合；集合属性优先只读视图（`IReadOnlyList<T>` / `IReadOnlyCollection<T>`），绑定集合（`ObservableCollection<T>`）除外。
- 注释写“为什么”和约束，不写“做了什么”；公开的服务、事件、非显然接口至少写一段 XML 文档说明用途和线程约定。不要用注释掉的死代码。
- 魔法数字和有特殊含义的字符串抽成命名常量并说明来源；与外部协议/端口/超时相关常量写清协议名或实测依据。

### 7.2 异步、线程与资源

- 所有可等待操作使用 `async/await`；Core 等不依赖 UI 上下文的代码对内层 `await` 使用 `ConfigureAwait(false)`，WPF 界面层需要回到 UI 时不要加。
- 禁止在 UI 线程上调用 `.Result`、`.Wait()`、`Task.Run(...)` 后原地 `.Result`；禁止 `async void`，唯一例外是 WPF 事件处理器（关键路径应自行捕获预期异常，漏出的由 `StabilityGuard` 限流兜底）。
- **同步等待的边界**：存量后台协议线程的特例保留（如 `RedmiSession` 已改为有界等待后 `GetAwaiter().GetResult()`），不再扩大；新代码一律 `await`，不要新增 `.Result` / `.Wait()`。仅启动/退出收尾等确实无法改成异步的路径允许同步等待，但必须确认不在 UI 线程、设置短超时并写明注释原因。
- **不等待结果的异步任务**（`_ = XxxAsync()` 等未 `await` 的 Task）：方法内部必须捕获全部异常并处理（写日志，必要时给出用户可见失败提示），不能让它只落到 `UnobservedTaskException` 静默丢失；`Task.Run` 常驻循环同样要自己兜底。只有确实不需要等待结果时才用 `_ =`，能用 `await` 就不要丢弃任务。
- 异步方法只要有可取消操作就透传 `CancellationToken`；超时用 `CancellationTokenSource.CancelAfter` 或调用方链式取消，不要用裸露的 `Thread.Sleep` 阻塞线程（后台线程轮询可用带取消的等待，启动/退出同步收尾除外）。
- 后台线程不能直接修改绑定到 UI 的集合/属性；统一回 UI 线程（项目已有 `UiThread` 一类帮助类，沿用不要另造一套）。
- 共享可变状态必须加锁或限制在单线程访问；持有 `lock` 时绝不 `await`、不调用外部回调、不做长 IO。需要跨 await 互斥时用 `SemaphoreSlim` 等异步友好的锁，注意 finally 释放。
- 短期 `IDisposable` / `IAsyncDisposable` 资源用 `using` / `await using` 释放；长期存活对象由明确的所有者在关闭或销毁时调用 `Dispose` / `DisposeAsync`。`HttpResponseMessage`、流、`CancellationTokenSource`、`Process`、定时器等都要确保被释放。
- 长期存活对象的事件订阅要在关闭/销毁时退订，避免泄漏。
- 不随手起后台线程/定时器；确需常驻任务要能被取消/停止，并在退出时等待收尾。
- 对外公开的类如果只在特定线程访问，要在类注释里写清线程约定（例如“属性只在 UI 线程改动”）。

### 7.3 错误处理与日志

- 只捕获预期内的异常类型，或 `Exception` 做边界兜底（启动、退出、日志、事件回调、后台任务等必须兜底的路径）并记录上下文；不要捕获后静默吞掉。取消（`OperationCanceledException`）通常不算错误，只做清理即可。
- 日志使用现有 `LogService`（Debug / Info / Warn / Error），消息带模块分类和可定位信息（设备名、文件名、目标地址、阶段），不刷屏：高频循环、逐帧处理不要打 `Info`，必要时 `Debug`。
- 不把异常堆栈直接展示给用户；界面提示写“发生了什么 + 用户能做什么”，详细异常写日志。
- 预期内的回退（例如目录不可写换备用目录、配置缺失用默认值）要记录原因，不能静默假装正常。
- 重试只做有界重试，并打印每次重试原因；不要写无限重试或“失败后立刻死循环重试”。
- 退出/关闭路径可捕获清理阶段的预期内非致命异常，保证主流程退出，但应记录日志，且不能覆盖主流程异常；启动路径若异常必须落到日志和用户可见提示，不能“点了没反应”。

### 7.4 文件、路径与配置

- 内部路径统一通过 `OHelper.Core.Infrastructure.AppPaths` 解析；耳机模块使用 `OHelper.Wpf.Earbuds.AppPaths`（定义在 `Earbuds/Support/AppMeta.cs`，只包一层 Core 的 `AppPaths`）。耳机模块是从独立应用 TwsController/VivoPodsCC 移植过来的，保留了独立配置文件名和旧路径迁移逻辑，因此暂时算存量例外，不要在其他地方再造第三套。**重新审视时机**：耳机模块下次大改或独立配置格式升级时，评估把它的路径/日志统一到 Core 的 `AppPaths`，或者明确拆成准独立模块并写清自己的路径边界。用户设置的下载目录允许任意合法路径，但读取和写入前先规范化（`Path.GetFullPath`）并处理目录不存在。
- 远程文件名、剪贴板内容、命令行参数、更新清单等外来输入不可信：去掉路径分隔符/盘符/`..`，过滤 Windows 保留名（CON、PRN、AUX、NUL、COM1…），拒绝越出目标根目录的路径。
- 默认不覆盖用户文件，生成唯一文件名（例如追加序号）；配置、缓存、迁移和自更新等程序自己管理的文件允许原子替换；自更新只在程序安装目录内替换文件，绝不碰 `data`。
- 配置、索引等小文件写盘走现有 `AtomicFile` 或“同目录临时文件 + 替换”，避免写到一半损坏；写失败要保留旧文件。
- 文本文件用显式编码（UTF-8），不依赖系统默认 ANSI 编码；协议要求的 ASCII / 二进制数据按协议字节序处理，不经过字符串。
- 任务取消或失败后清理自己创建的临时文件；不要删除用户下载目录里的其他文件。

### 7.5 安全与隐私

- 日志、错误弹窗、诊断导出不得包含密码、令牌、私钥、会话密钥、完整手机号/邮箱；路径和文件名必要时可保留，认证材料必须脱敏。
- 调试转储、协议帧日志默认关闭，只能显式开启；新增调试开关要写进文档并说明开启方式。
- 不关闭 TLS 校验、不跳过证书固定、不把密钥写进明文配置；使用 DPAPI 等现有保护方式存敏感会话材料。
- 启动外部进程用 `ProcessStartInfo` 明确参数（优先 `ArgumentList`），不要把用户输入拼进一段 shell 命令；不执行来自网络/手机端的任意脚本或命令。打开目录/文件时用 `UseShellExecute=true` 打开 `explorer.exe` 并单独传参，不要拼未转义的 `Arguments` 字符串。
- 对外监听/解析网络数据要限制长度、校验边界，处理超时；不要把任意收到的路径当本地路径写盘。

### 7.6 命令行模式

- 解析参数要支持引号、中文路径、相对路径（转绝对路径）、文件与目录；目录按功能约定展开（如 `--send` 只展开一层，不递归）。
- 错误优先写入进程自身的标准错误流（`stderr`，可由父进程读取或重定向）并返回非零退出码；没有控制台（例如资源管理器右键）时才退回图形提示。约定：成功 `0`，运行失败 `1`，参数/输入无效 `2`。
- 部分输入有效、部分无效时要明确列出被跳过的路径，不能静默忽略。

---

## 8. WPF / 界面约定

- `OHelper.Wpf` 只负责界面、交互和装配；协议、连接、队列、解析等逻辑放 `OHelper.Core`，通过 `Hosting/` 注入页面。不在 View 的 code-behind 里写网络协议。第 1 节列出的 `Hosting` 存量例外暂不迁移，但不要继续往里加。
- 颜色/画刷、字号、圆角继续遵守第 3 节设计系统；常规文本优先使用文字样式，局部整数 `FontSize` 只能使用已登记值，不要新增零碎字号、写死颜色或临时圆角。
- 沿用现有 MVVM 结构：ViewModel 用项目已有 `ObservableObject` / 属性变更通知，不在 ViewModel 里直接引用具体控件；确实需要操作控件时通过命令/事件交给 View。
- 长耗时操作（连接、列目录、上传下载、更新）不阻塞 UI，显示进行中/失败状态；回调/事件回到 UI 线程再改绑定集合。
- 常规界面提示统一用自绘 `ConfirmWindow`，不要新增 Win32 `MessageBox`；仅命令行无主窗口场景可使用系统提示作为兜底。错误/警告提示用不同图标区分：错误 `\uE783`、警告 `\uE7BA`（通过 `glyph` 参数传入）。
- 界面文案使用中文、简短直接；按钮文案写动作（如“删除”“发送”），开关写状态；普通用户页面避免异常类型/协议术语，诊断/排障页面可显示必要的端口和错误原因。
- 新增设置项放在对应分区的合理位置，默认值保守；绑定属性在 ViewModel 中负责保存并处理失败回滚。
- 功能开关默认保守，一般默认关闭；用户明确要求的默认行为、已有行为迁移和本地配置开关除外。开启失败要回滚开关和已执行的部分操作，并记录日志。
- 改动界面时保持键盘可操作、焦点顺序和现有控件间距风格；不要随意改已有页面的整体布局和其他无关文案。

---

## 9. 传输、队列与通知

- 文件传输固定串行，同一时间只跑一个任务，不要恢复并发：官方文件队列本身就是同一方向串行（`asyncQueueMax: 1`），实测并发发送两个文件时手机会话/状态互相冲突，第二条上传会回连超时；任务之间还要留约 1200ms 让手机释放上一轮 OShare 上传会话。队列按顺序执行，单个任务失败不能带崩后续任务，后面的任务要继续跑。
- 自动重试只用于“尚未开始传字节”的连接未建立、回连超时等可恢复错误；已开始传字节、用户取消、手机拒绝、本地文件错误不自动重试。
- 每个传输任务要有独立状态和错误信息；失败后释放锁/会话资源，再启动下一个任务；队列操作要考虑重复点击、删除运行中任务、退出取消等边界。
- 原生 Windows Toast 与自绘通知是两条通道；排查或修改通知前先确认当前走哪条路，不要混改。
- 系统通知、系统音量、托盘、开机自启等系统级行为要谨慎：默认值克制，不擅自修改用户全局设置；无法自动恢复的改动必须同步记录到 [`卸载缓存.md`](卸载缓存.md)。

---

## 10. 第三方组件与依赖

- 项目依赖保持精简。Core 目前只引用 3 个 NuGet 包：`SIPSorcery 10.0.17`（WebRTC 投屏媒体面）、`Concentus 2.2.2`（Opus 解码）、`System.Security.Cryptography.ProtectedData 10.0.16`（DPAPI 会话密钥加密）。默认不新增依赖；确需新增 NuGet 包时，先确认必要性、许可证、是否带 native dll、是否影响离线构建和发布体积，确认后在 `third_party/README.md` 和相应 `NOTICE` 记录。
- 第三方库升级必须同步记录：名称、版本/commit、来源 URL、许可证、SHA-256（有可校验文件时）、用途。
- 相关文件保持同步：`third_party/README.md`、对应 `NOTICE`、`docs/版权与许可.md`；若对用户可见，再同步 `docs/更新日志.md`。
- 优先使用仓库已有的 `third_party/` 版本；本地 FFmpeg DLL 必须与 GitHub Actions 下载的版本一致。
- 不要把二进制大文件提交进仓库，但工作流中的固定版本、下载地址、校验值要保持可重复构建。
- 注明来源是 NuGet 还是 GitHub Release，不要把 NuGet 包误写为 GitHub 下载。

---

## 11. 文档与卸载残留

- 面向用户/贡献者的长期说明放 `docs/`，不要只留在聊天记录里；私有改动笔记放 `docs-private/`（被 `.gitignore` 忽略，不进公开仓库）。
- 任何新增的 `data` 目录之外的持久化写入（文件、快捷方式、缓存目录、注册表项等）必须同步更新 [`卸载缓存.md`](卸载缓存.md)，写清楚位置、何时产生、卸载时如何清理。
- 系统设置类改动若无法在卸载时自动恢复，要在 `卸载缓存.md` 中标出并说明手动恢复方式。
- 行为/界面/配置变更若影响用户，按需更新 `docs/更新日志.md`；只有相关文档内容发生变化的页面才更新对应说明（如 `文件页.md`、`排障手册.md`、`已知限制.md`）。
- `docs/更新日志.md` 只写面向用户的更新条目，不要写维护说明。

---

## 12. 改动自查

- 改完检查 `git diff` / `git status`，确认没有误改无关文件、没有残留临时文件、没有把无关文件加入暂存。
- 未编译、未真机验证的改动必须如实说明，不要写成“已修好”或“已验证”。
- 交接说明写清楚改了哪些文件、改了什么、需要重点验证什么。
- 改动涉及新文件/新设置/新外部写入时，对照本文件第 7～11 节逐项检查是否漏了文档或许可记录。
- **可重复静态检查**：仓库根目录执行 `pwsh -File .\tests\Check-Conventions.ps1`。脚本不编译、不启动程序，按当前实现检查疑似非事件 `async void`（按方法名启发式判断）、常规界面 `MessageBox`、同步 `.Result` / `.Wait()` / `GetAwaiter().GetResult()`、小数字号、部分写死画刷、指定非标准控件圆角（5 / 7 / 9 / 11 / 12 / 14）和双主题键名；同步等待的存量基线以“文件 + 原语句”形式列在脚本里，只拦新增。自动检查只覆盖脚本明确实现的文本规则，存在命名判断和规则覆盖边界，不替代人工审查，也不等于编译、单元测试或真机验证；新增可自动判断的约定时同步补进脚本，并同步更新这里的检查范围。  

  
最后，如果你发现本仓库的代码并没有完全按照规范编写时，代表我用的AI水平不够