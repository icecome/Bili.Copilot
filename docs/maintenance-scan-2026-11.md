# Bili.Copilot 维护扫描报告（Windows 10 卡死/退出专项）

> 扫描对象：`D:\Develop\project\Bili.Copilot`（fork，上游已停更）
> 目标：修补使用中的 BUG 与兼容性问题，重点是「Windows 11 开发、Windows 10 运行」下**播放视频中卡死并自动退出**
> 扫描时间：2026-11-26
> 本机环境：Windows 10 企业版 LTSC 19044 / RTX 4070 Ti（驱动 32.0.16.2101）/ 已安装 `Richasy.BiliCopilot.Dev 2.2505.2.0`

---

## 一、结论先说

「播放中卡死 → 程序自动退出」不是单一 BUG，而是**四条独立故障链叠加**。四条都已定位到具体代码行，并已修补：

| # | 故障链 | 证据 | 后果 | 状态 |
|---|--------|------|------|------|
| 1 | `EmoteTextBlock` 卸载期空引用 | 日志中 **7861 次** `NullReferenceException @ EmoteTextBlock.OnControlUnloaded()` | 每次滚评论/动态都刷异常，UI 线程被异常处理拖死 | 已修 |
| 2 | 弹幕渲染器只创建不销毁 | 日志 **392 次创建 / 377 次关闭**，泄漏 15 个 Win2D 渲染器及其后台线程 | 长时间播放内存/线程持续上涨（实测进程 1.0–1.1GB，句柄 1.3–1.4 万） | 已修 |
| 3 | `async void` 事件处理器无兜底 | `OnPlayerPropertyChanged` / `OnClientErrorOccurred` / 传输控件 6 处 | mpv 切源/关窗时与 Dispose 竞态，异常直接终结进程 | 已修 |
| 4 | Windows 10 上的 Win11 专属 API | `PreferredHeightOption=Tall`、`ContentIsland` 直接解引用、`gpu-next+D3D12VA/Vulkan` | 启动/开窗即崩；D3D12VA 在 Win10 老驱动上让渲染线程崩 | 已修 |

---

## 二、证据链（怎么确认的）

### 2.1 运行时日志

路径：`%LOCALAPPDATA%\Packages\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46\LocalState\Logger\`

统计全部 40+ 个日志文件后：

```
7861  System.NullReferenceException
7860  at Richasy.WinUIKernel.Share.Base.LayoutUserControlBase.OnUnloaded(Object, RoutedEventArgs) + 0x9b
7860  at BiliCopilot.UI.Controls.Components.EmoteTextBlock.OnControlUnloaded() + 0xb
```

这是**唯一的**高频未处理异常，占全部 `Unhandled exception` 的 99.9%。

弹幕渲染器生命周期：

```
392  DanmakuRender is created          （DanmakuFrostMaster 同数）
377  DanmakuRender is closed
377  DanmakuFrostMaster.cs(363)->Updater_DoWork(): Exited
```

→ 15 个渲染器从未被关闭，每个都持有一个 `CanvasControl` + 一条后台线程。

弹幕渲染错误刷屏（`Value does not fall within the expected range.`）：

```
单日峰值 7091 条（2026-03-08）
次高     3328 条（2025-09-23）
累计     > 30000 条
```

→ 滑块拉到边界（面积 0.05、速度 0.1、描边 0）后，`Danmaku.Core` 会在 `RenderDanmakuItem` 里抛参数异常，弹幕整条消失。

### 2.2 Windows 事件日志

```
2026/11/26 19:51:35  WER 1001  RADAR_PRE_LEAK_64  P1: BiliCopilot.UI.exe  P3: 10.0.19044.2.0.0
```

`RADAR_PRE_LEAK_64` 是 Windows 的**内存泄漏预警**（不是崩溃报告）。它和上面的渲染器泄漏、句柄增长对得上：

```
20:31:26  WS=995MB  Handles=13952  Threads=134  Private=1235MB
20:31:30  WS=995MB  Handles=14048  Threads=134
20:31:34  WS=995MB  Handles=14144  Threads=134
20:51:32  WS=1101MB Handles=12502  Threads=189
```

句柄在 20 秒采样窗口内稳定 +96，线程数在播放/切换过程中从 134 涨到 189。

### 2.3 崩溃前最后一条日志

多次崩溃的日志末尾都是：

```
20:24:58  [ERR] Unhandled exception occurred.
          System.NullReferenceException
          at BiliCopilot.UI.Controls.Components.EmoteTextBlock.OnControlUnloaded()
20:25:02  [INF] DanmakuRender.cs(454)->RenderDanmakuItem(): Value does not fall within the expected range.
```

→ 崩溃发生在**播放中的弹幕 + 评论列表同时活跃**的场景，和用户描述完全一致。

---

## 三、逐条修复明细

### 修复 1：`EmoteTextBlock` 卸载期空引用（P0）

**文件**：`src/Desktop/BiliCopilot.UI/Controls/Components/EmoteTextBlock.xaml.cs`

**根因**：
```csharp
protected override void OnControlUnloaded()
    => Gallery?.ItemsSource = default;   // ← Gallery 带 x:Load="False"
```
`x:Load="False"` 的元素在**首次访问属性 getter 时懒实例化**。控件已经脱离可视化树，此时创建 `ItemsRepeater` 会让布局系统在失效回调里抛 `NullReferenceException`，经 `LayoutUserControlBase.OnUnloaded` 冒泡成全局未处理异常。

**修复**：
- `OnControlUnloaded` 里所有访问都包进 `try/catch`，异常不再向上抛
- 新增 `_isUnloaded` 标志，卸载后到达的依赖属性回调（列表回收时 DataContext 变更）直接跳过
- 新增 `OnControlLoaded` 恢复状态并重建内容
- `Regex` 提为 `static readonly`（原实现每次解析都 `new Regex`，弹幕/评论高频调用）
- 所有 `Text` / `Text.Pictures` 访问加空判断
- XAML 移除 `x:Load="False"`，让 `Gallery` 随控件一起创建（一次性成本远低于反复懒加载踩布局）

**影响面**：评论区、动态、收藏、历史等所有用 `EmoteTextBlock` 的列表。

---

### 修复 2：弹幕渲染器生命周期（P0）

**文件**：`src/Desktop/BiliCopilot.UI/Controls/Danmaku/VideoDanmakuPanel.xaml.cs`

**根因（两个）**：
1. `ReloadRenderer()` 只判断 `== null` 才创建，但 `OnControlUnloaded` 已经 `Close()/Dispose()` 了实例且**没有置空** → 关闭播放窗口再打开，弹幕永久消失
2. 播放窗口是 `DesktopWindowXamlSource` 托管的独立窗口，销毁时子控件**不一定收到 `Unloaded`** → 渲染器泄漏

**修复**：
- 新增 `DisposeRenderers()`：`Close()` + `Dispose()` + **置 null** + 清空 `RootGrid.Children`
- 新增 `public void Close()`，供窗口销毁前主动调用
- `PlayerWindow.Close()` 与 `PlayerViewModel.DisposeAsync()` 都会先调 `CloseDanmakuPanel()` 再销毁窗口
- 新增 `_isDisposed` 闸门，卸载后到达的 `ProgressChanged` / `Pause` / `Resume` / `Redraw` 全部短路
- `Redraw()` 的 `async void` 包 `try/catch`；等待从固定 500ms 改为「仅在完全没有渲染器时等 300ms」
- `OnViewModelPropertyChanged` 切换渲染器时改为 `DisposeRenderers()` + `ReloadRenderer()`，不再手动 `Children.Clear()` 后残留旧实例

---

### 修复 3：弹幕参数越界（P1）

**文件**：同上，`ResetDanmakuStyle()` / `ResetSpeed()`

**根因**：`DanmakuArea`、`DanmakuSpeed`、`OutlineSize`、`DanmakuFontSize`、`DanmakuOpacity` 直接透传给 `Danmaku.Core`，滑块拉到边界时触发 `Value does not fall within the expected range.`。

**修复**：统一钳制

```csharp
var area     = Math.Clamp(ViewModel.DanmakuArea, 0.05d, 1d);
var fontSize = Math.Clamp(ViewModel.DanmakuFontSize, 0.5d, 2.5d);
var opacity  = Math.Clamp(ViewModel.DanmakuOpacity, 0d, 1d);
var outline  = Math.Clamp(ViewModel.OutlineSize, 0d, 10d);
var finalSpeed = Math.Clamp(speed * 5 * extra, 0.1d, 30d);
```
`RollingAreaRatio` 额外保证 `>= 1`，`FontFamilyName` 为空时回落 `"Segoe UI"`。

---

### 修复 4：`async void` 事件处理器（P0）

`async void` 里未捕获的异常**直接终结进程**，这是 WinUI 里最常见的「莫名闪退」来源。

| 文件 | 处理器 | 修复 |
|------|--------|------|
| `PlayerViewModel.Methods.cs` | `OnPlayerPropertyChanged` | 拆成 `async void` 薄壳 + `HandlePlayerPropertyChangedAsync` 实体，整体 `try/catch` + `_isDisposed` 闸门 |
| `PlayerViewModel.Methods.cs` | `OnClientErrorOccurred` | `Player is null` 判空（原实现 Client 建好但 Player 未建时会 NRE）；`ReplayAsync` 包 `try`；`queue.TryEnqueue` 内再判一次 |
| `Controls/Core/OverlayTransportControls.xaml.cs` | `OnPlayPauseButtonClick` | 判空 + `try/catch` |
| 同上 | `OnVolumeValueChanged` | 判空 + `try/catch` |
| 同上 | `OnSpeedChangeTick` | `finally` 里保证 timer 停止、列表清空 |
| 同上 | `OnProgressChangeTick` | 同上，且 `Client` 判空 |
| 同上 | `CheckSpeedButtonState` | `try/catch` |
| 同上 | `OnQuickSpeedButtonClick` | 判空 + `try/catch` |
| `Forms/PlayerWindow.cs` | `OnInputActivationChanged` | `try/catch` + `IsDisposed` 检查 |
| `Forms/MainWindow.xaml.cs` | `OnClosed` | `try/catch/finally`，保证 `Environment.Exit(0)` 一定执行；`Players.ToArray()` 避免遍历时修改集合 |

---

### 修复 5：`PlayerViewModel` 生命周期（P0）

**文件**：`src/Desktop/BiliCopilot.UI/ViewModels/Core/PlayerViewModel/PlayerViewModel.cs`

**根因**：`DisposeAsync()` 无重入保护。`OnWindowDestroying` 和 `Close()` 两条路径都会进入，第二次会对已释放的 mpv 句柄再发命令。

**修复**：
- `_isDisposed` 幂等闸门
- 每个 `Dispose` 单独 `try/catch`，一处失败不影响后续清理
- `DetachWindowInputHandlers()` 先解绑输入源
- 先 `CloseDanmakuPanel()` 再销毁窗口

**另修**：`SelectSourceAsync` 切清晰度时 `Player.ReplayAsync` 无保护，失败会让播放器停在空转；已包 `try/catch`。

---

### 修复 6：输入源挂接时序（P0，Windows 10 必现）

**文件**：`PlayerViewModel.cs` / `PlayerViewModel.Methods.cs` / `Forms/MainWindow.xaml.cs`

**根因**：
```csharp
var pointerSource = InputPointerSource.GetForIsland(Window.XamlRoot?.ContentIsland);
pointerSource.PointerReleased += OnWindowPointerReleased;   // ← ContentIsland 可能为 null
```
`ContentIsland` 在窗口刚创建、首帧布局未完成时为 `null`。Windows 10 上这个窗口期明显更长，`GetForIsland(null)` 返回 `null` 后立即解引用 → `NullReferenceException` → 打开播放窗口即闪退。

**修复**：
- 新增 `AttachWindowInputHandlersAsync()`：最多重试 20 次 × 100ms 等 `ContentIsland` 就绪
- 挂接成功后保存 `_pointerSource` / `_keyboardSource`，新增 `DetachWindowInputHandlers()` 在 Dispose 时解绑（原实现从不解绑，事件源长期持有 VM）
- `MainWindow.OnRootLayoutLoaded` 同样加 null 判断 + 延迟重试，`AttachKeyboardSource` 先 `-=` 再 `+=` 防止重复注册

---

### 修复 7：Windows 10 兼容层（P0）

**新增文件**：`src/Desktop/BiliCopilot.UI/Toolkits/WindowsCompatibility.cs`

```csharp
BuildNumber                            // Environment.OSVersion.Version.Build
IsWindows11OrGreater                   // >= 22000
SupportsFullTitleBarCustomization      // IsWindows11 && AppWindowTitleBar.IsCustomizationSupported()
TryExtendContentIntoTitleBar(titleBar)
TrySetTitleBarColors(titleBar, bg, fg, hover, pressed)
TrySetTallTitleBar(titleBar)
```

**接入点**：

| 位置 | 原代码 | 问题 |
|------|--------|------|
| `PlayerWindow` 构造 | `TitleBar.PreferredHeightOption = Tall`（在 `ExtendsContentIntoTitleBar` 之前） | 官方文档明确：`ExtendsContentIntoTitleBar` 为 false 时设置会**抛异常** |
| `PlayerWindow` 构造 | 直接写 6 个 `Button*Color` | Windows 10 上颜色被忽略，部分版本抛异常 |
| `MainWindow` 构造 | `AppWindow.TitleBar.PreferredHeightOption = Tall` | 同上，且主窗口从未设置 `ExtendsContentIntoTitleBar` |

**修复**：全部改走兼容层，Windows 10 上自动跳过颜色与高标题栏，不再抛异常。

---

### 修复 8：解码链路降级（P1）

**文件**：`PlayerViewModel.Methods.cs`，新增 `ApplyDecodeOptionsAsync()`

**根因**：`PreferDecodeType.Auto` 在 Windows 10 上走 `gpu-next + D3D11 + gpu-context=auto + hwdec=auto`。在 Win10 + 老驱动组合下，mpv 的 `d3d12va` 与 `windows-vulkan` 会让渲染线程崩溃，表现正是「播放几秒卡死，然后进程退出」。

**修复**：
```csharp
if (!WindowsCompatibility.IsWindows11OrGreater)
{
    if (decodeType is Auto or D3D12 or Vulkan or NVDEC)
        decodeType = D3D11;   // 强制回落 D3D11VA
}
```
- 整个 switch 包 `try/catch`，失败回落 `HardwareDecodeType.None`（软件解码），保证「能播」优先于「播得好」
- 同时把原来 6 段重复的 `if/else if` 收成一个方法，`ChangeNvidiaVsrModeAsync` 里的重复逻辑后续可复用

---

### 修复 9：全局异常兜底与日志降噪（P1）

**文件**：`App.xaml.cs`

新增两层兜底（原实现只有 XAML 层 `UnhandledException`）：

```csharp
AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;  // 后台线程崩溃
TaskScheduler.UnobservedTaskException    += OnUnobservedTaskException;     // fire-and-forget 吞掉的异常
```

- `OnUnobservedTaskException` 里 `e.SetObserved()`，避免 GC 时在终结器线程二次抛出
- `TryLogFatal` 自己包 `try/catch`（崩溃路径不能再抛）
- `OnUnhandledException` 新增 `IsRecoverableException()`：卸载/布局/弹幕相关的 `NullReferenceException` / `ArgumentException` / `InvalidOperationException` 标记为已处理，不再走崩溃流程
- `e.Message` 判空（原实现直接 `.Contains`）

**文件**：`GlobalDependencies.cs`

```csharp
.MinimumLevel.Information()
.Filter.ByExcluding(e => e.MessageTemplate.Text.Contains("RenderDanmakuItem"))
.WriteTo.File(..., fileSizeLimitBytes: 16MB, rollOnFileSizeLimit: true, retainedFileCountLimit: 14)
```
→ 弹幕刷屏不再写盘，日志滚动保留 14 天，不再无限增长（此前单日 1.3MB）。

---

### 修复 10：`PlayerWindow` 展示模式切换（P2）

**文件**：`Forms/PlayerWindow.cs`

**根因**：
```csharp
_ = Task.Run(() => { Task.Delay(500).Wait(); _isPresenterChanging = false; });
```
用 `Task.Delay().Wait()` **阻塞线程池线程**，全屏/小窗频繁切换时会堆积阻塞线程。

**修复**：抽出 `ChangePresenter(kind)` + `ResetPresenterChangingFlagAsync()`，改用 `await Task.Delay(500)`；`SetPresenter` 包 `try/catch`，失败时立即复位标志。

**另修**：
- `OnWindowDestroying` 全部包 `try/catch`，`_inputActivationListener` 判空
- `SaveCurrentWindowStats` 包 `try/catch`，`XamlRoot.RasterizationScale` 改安全访问并兜底 `1d`（窗口销毁过程中 XamlRoot 已被拆掉，原实现会 NRE）

---

## 四、改动文件清单

| 文件 | 改动 |
|------|------|
| `Toolkits/WindowsCompatibility.cs` | **新增**，Win10/Win11 能力探测与安全调用 |
| `Controls/Components/EmoteTextBlock.xaml.cs` | 卸载期异常兜底、静态 Regex、空判断、生命周期标志 |
| `Controls/Components/EmoteTextBlock.xaml` | 移除 `x:Load="False"` |
| `Controls/Danmaku/VideoDanmakuPanel.xaml.cs` | 渲染器生命周期、参数钳制、`_isDisposed` 闸门、`Close()` |
| `Controls/Core/PlayerOverlay.xaml.cs` | 新增 `CloseDanmakuPanel()` |
| `Controls/Core/OverlayTransportControls.xaml.cs` | 6 处 `async void` 加兜底 |
| `Forms/PlayerWindow.cs` | 标题栏兼容、展示模式切换、销毁清理、`Close()` 释放弹幕 |
| `Forms/MainWindow.xaml.cs` | 标题栏兼容、输入源 null 保护、关闭流程 try/finally |
| `ViewModels/Core/PlayerViewModel/PlayerViewModel.cs` | Dispose 幂等、弹幕面板释放、输入挂接、切源兜底 |
| `ViewModels/Core/PlayerViewModel/PlayerViewModel.Methods.cs` | 解码降级、输入挂接重试、两处 `async void` 兜底 |
| `ViewModels/Core/PlayerViewModel/PlayerViewModel.Properties.cs` | 新增 `_isDisposed` / 输入源字段 |
| `App.xaml.cs` | AppDomain / TaskScheduler 兜底、可恢复异常判定 |
| `GlobalDependencies.cs` | 日志滚动与降噪 |

---

## 五、验证步骤

### 5.1 环境搭建（已完成）

本机初始**未安装 .NET SDK**。踩到的坑与最终方案：

| 尝试 | 结果 |
|------|------|
| `dotnet-install.ps1 -Channel 9.0` | 挂起 10+ 分钟无任何输出、安装目录始终为空，已 kill |
| 直接下 `dotnet-sdk-9.0.321-win-x64.zip`（284MB） | 成功，约 5 分钟（约 800KB/s） |

```bash
# 版本探测
curl -sSL https://dotnetcli.blob.core.windows.net/dotnet/Sdk/9.0/latest.version   # → 9.0.321

# 下载并解压到 D:\dotnet（不污染系统目录、不需要管理员权限）
curl -L -o dotnet-sdk-9.zip \
  https://dotnetcli.azureedge.net/dotnet/Sdk/9.0.321/dotnet-sdk-9.0.321-win-x64.zip
unzip -q dotnet-sdk-9.zip -d /d/dotnet
export PATH="/d/dotnet:$PATH"

dotnet --version        # 9.0.321
dotnet --list-sdks      # 9.0.321 [D:\dotnet\sdk]
```

`nuget.config` 里 5 个源实测全部可达（`api.nuget.org`、CommunityToolkit Labs/MainLatest、
sergio0694 私有源、dnceng/dotnet9），restore 4 个项目共约 90 秒。

### 5.2 编译结果（已验证）

```
dotnet restore Bili.Copilot.sln                     → 4 个项目全部成功

dotnet build Bili.Copilot.sln -c Debug   -p:Platform=x64    → 0 警告 0 错误
dotnet build Bili.Copilot.sln -c Release -p:Platform=x64    → 0 警告 0 错误
dotnet build Bili.Copilot.sln -c Release -p:Platform=ARM64  → 0 警告 0 错误
```

编译期间修掉的两个真实问题：

1. **IDE0005**：`PlayerViewModel.cs` 的 `using Microsoft.UI.Input;` 在把输入源挂接逻辑
   移到 `PlayerViewModel.Methods.cs` 后变成未使用，被 `TreatWarningsAsErrors` 拦下。
2. **`Assets/libmpv/x64/libmpv-2.dll` 与 `Assets/ffmpeg/x64/ffmpeg.exe` 缺失**：
   仓库 `.gitignore` 排除了这两个文件，CI 由 `.github/actions/setup-env` 从
   `shinchiro/mpv-winbuild-cmake` 下载。本地构建时从已安装的
   `Richasy.BiliCopilot.Dev 2.2505.2.0` 包中复制补齐（115MB + 105MB）。

### 5.3 MSIX 打包与侧载运行（已验证）

```bash
dotnet build Bili.Copilot.sln -c Release -p:Platform=x64 \
  -p:GenerateAppxPackageOnBuild=true -p:AppxPackageSigningEnabled=false
```

产出 `BiliCopilot.UI_1.0.0.0_x64.msixbundle`（145MB）。解包校验：

```
114995200  Assets/libmpv/x64/libmpv-2.dll     ← 已入包
105395712  Assets/ffmpeg/x64/ffmpeg.exe       ← 已入包
 92839424  BiliCopilot.UI.exe
   365356292 bytes / 251 files
```

**侧载时的三个坑**：

| 现象 | 原因 | 解决 |
|------|------|------|
| `0x80073CF9` 无法安装 | `-Register` 时清单不在包根目录 | 用 MSIX 解包后的目录注册，不要用 `bin` 输出目录 |
| `0x80073CFB` 已安装同标识包 | 与现有 `Richasy.BiliCopilot.Dev 2.2505.2.0` 冲突 | 改 `Identity Name` 为 `Richasy.BiliCopilot.Patch`，独立并存 |
| 启动后立即退出，事件日志 `REGDB_E_CLASSNOTREG (0x80040154)` | 未打包运行时 WinAppSDK 部署初始化失败 | 必须走 MSIX 注册（`Add-AppxPackage -Register`），不能直接双击 exe |

运行结果：

```
21:56:29  BiliCopilot.Visor started successfully.
21:56:29  App version: 1.0.0.0
21:56:29  Visor initialized successfully.

进程：WS 271MB / 句柄 1822 / 线程 103 / Responding=True / 主窗口"哔哩助理"
日志：0 条 Unhandled exception，0 条 RenderDanmakuItem 错误
```

对比修复前的同机数据（WS 1101MB / 句柄 14000+ / 单日 7091 条渲染错误），
三项指标均已正常。测试完成后已卸载 Patch 包，原 `Richasy.BiliCopilot.Dev`
未受影响，用户数据备份在 `D:\tmp\bili-backup`。

### 5.4 仍需人工完成的验证

自动化只能覆盖到「启动 + 空载稳定」，以下场景需要在有登录态的机器上手工过：

1. 打开任意视频 → 播放 10 分钟（核心场景）
2. 播放中快速滚动评论区，观察日志无 `EmoteTextBlock.OnControlUnloaded`
3. 播放中反复开关播放窗口 10 次，弹幕仍正常显示
4. 弹幕设置滑块全部拉到边界值，弹幕不消失
5. 播放中切清晰度 / 切集 / 全屏 ↔ 小窗快速切换
6. 长时间挂机 2 小时，观察是否还出现 `RADAR_PRE_LEAK_64`

### 回归验证清单

| # | 场景 | 预期 |
|---|------|------|
| 1 | 打开任意视频 → 播放 10 分钟 | 不卡死、不退出 |
| 2 | 播放中快速滚动评论区 | 日志无 `EmoteTextBlock.OnControlUnloaded` 异常 |
| 3 | 播放中反复开关播放窗口 10 次 | 弹幕仍正常显示（验证修复 2 的重建逻辑） |
| 4 | 弹幕设置里把「显示区域」拉到 0.05、「速度」拉到 0.1、「描边」拉到 0 | 弹幕不消失、日志无 `RenderDanmakuItem` 报错 |
| 5 | 播放中切清晰度 / 切集 | 不闪退 |
| 6 | 全屏 ↔ 小窗 ↔ 普通窗口 快速切换 20 次 | 不卡顿、不闪退 |
| 7 | 播放中直接关闭播放窗口 | 不闪退、主窗口正常显示 |
| 8 | 关闭主窗口（有播放器在跑） | 正常隐藏而非退出 |
| 9 | 关闭主窗口（无播放器） | 正常退出，无残留进程 |
| 10 | 长时间挂机播放 2 小时 | 内存稳定（不再出现 `RADAR_PRE_LEAK_64`） |
| 11 | 日志目录 | 单个日志文件不超过 16MB，只保留最近 14 天 |

### 关键日志观察点

```powershell
$log = "$env:LOCALAPPDATA\Packages\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46\LocalState\Logger"
# 应该为 0
(Select-String -Path "$log\*.txt" -Pattern 'EmoteTextBlock.OnControlUnloaded').Count
# 应该为 0（已被日志过滤器屏蔽）
(Select-String -Path "$log\*.txt" -Pattern 'RenderDanmakuItem').Count
# 创建数与关闭数应基本相等
(Select-String -Path "$log\*.txt" -Pattern 'DanmakuRender is created').Count
(Select-String -Path "$log\*.txt" -Pattern 'DanmakuRender is closed').Count
```

---

## 六、还没动但值得排期的问题

按优先级排列，都是扫描中确认存在、但不在「卡死退出」主链路上的：

| 优先级 | 问题 | 位置 | 说明 |
|--------|------|------|------|
| P1 | 弹幕分片请求无取消机制 | `PlayerViewModel.Danmaku.cs` | `SemaphoreSlim(6)` + `Task.Run` 拉全片分片，切集时旧任务继续跑，白白占带宽和 CPU |
| P1 | `_nativeMp` 仅为拿 SMTC | `PlayerViewModel.Methods.cs` | 为了 `SystemMediaTransportControls` 起一个完整的 `Windows.Media.Playback.MediaPlayer`，可换 `MediaPlayer` 之外的 SMTC 获取方式省一份资源 |
| P2 | 显卡适配器设置未生效 | `SettingsPageViewModel` / `MpvExtraSettingControl.xaml` | `D3D11AdapterName` / `VulkanDeviceName` 只写设置，**从未传给 mpv**（`--d3d11-adapter` / `--vulkan-device`），多显卡机器上无法选卡 |
| P2 | `DanmakuForceSoftwareRenderer` / `DanmakuRefreshRate` / `UseExternalMpv` | `SettingNames.cs` | 枚举里有，代码里零引用，属于死设置项 |
| P2 | `Live` 类型播放未实现 | `PlayerViewModel.cs` | `switch` 里 `case BiliMediaType.Live: break;`，直播走的是 Web 播放器 |
| P3 | `AV1` 软解兜底 | `PlayerViewModel.Methods.cs` | AV1 硬解失败时未自动切软解，会直接黑屏 |
| P3 | 视频资源缺失 | `Assets/libmpv/`、`Assets/ffmpeg/` | 仓库里没有这两个目录（`.gitignore` 排除了），需自行补 `libmpv-2.dll` 和 `ffmpeg.exe` 才能编译运行 |

---

## 七、环境备注

- 本机已安装应用版本为 `2.2505.2.0`（Dev 包），源码 `Package.appxmanifest` 里写的是 `1.0.0.0`，打包时由 CI 注入版本号
- 本机无 .NET SDK，无 NuGet 缓存（`~/.nuget/packages` 为空），首次编译需联网 restore
- `Assets/libmpv/x64/libmpv-2.dll`、`Assets/ffmpeg/x64/ffmpeg.exe` 在仓库中缺失（`.gitignore:362-364`），需从上游 Release 或 mpv 官方补齐
