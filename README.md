<p align="center">
<img src="assets/StoreLogo.png" width="48px"/>
</p>

<div align="center">

# 哔哩助理（第三方修补版）

`哔哩助理` 是 [哔哩哔哩](https://www.bilibili.com) 的第三方 Windows 桌面客户端。

</div>

> [!NOTE]
> 这是**第三方个人修补版**，不是原作者官方版本。
>
> 原项目已经很久没有更新了。这个版本只是我借助 AI 工具，把自己日常使用中遇到的几个小问题修好之后重新打包出来的，供自己和有同样困扰的朋友使用。
>
> 功能、界面与原来的版本基本一致，没有新增官方特性，也不代表原作者立场。原项目地址：[Richasy/Bili.Copilot](https://github.com/Richasy/Bili.Copilot)。

## 这个版本改了什么

只做了几处和使用体验相关的修补：

- 修复了播放视频时无故闪退的问题；
- 修复了切集、切换清晰度、关闭播放窗口时可能闪退的问题；
- 修复了 Windows 10 上部分电脑播放卡住、退出的情况；
- 优化了视频加载失败、封面加载失败时的表现。

其它功能保持原样。

## 安装

### 官方原版

想用官方原版的话，去 [原项目仓库](https://github.com/Richasy/Bili.Copilot) 看看。微软商店里的版本已经不再更新了，不建议再从商店安装。

### 侧加载（本修补版）

1. 打开系统设置 → `系统` → `开发者选项`，开启 `开发人员模式`；并在页面底部 `PowerShell` 区块开启"更改执行策略"。
2. 到本仓库 [Releases](../../releases) 页面下载最新版本的安装包（`.zip`）。
3. 解压后，右键文件夹里的 `Install.ps1`，选择"使用 PowerShell 运行"，按提示完成安装。

> 首次安装会提示导入证书，请选择同意；这是侧载应用的正常步骤。

## 使用说明

### 登录

优先使用扫码登录；如果习惯其它方式，也可以在网页登录。

### 视频播放

提供两种播放方案，按需选择：

| 方案 | 优点 | 缺点 |
| ---- | ---- | ---- |
| MPV | 解码快、播放稳定 | 内存占用略高 |
| 外部播放器 | 可高度自定义 | 需自行安装配置，门槛较高 |

### AI 功能

接入了多种国内外主流 AI 服务，可以对视频/文章内容做总结（视频需有字幕）、评价，或围绕内容进行问答。

### 视频下载

内置下载工具与混流工具，在视频播放页点击下载即可，无需额外安装依赖。

> 目前内置的混流工具仅支持 x64。Windows 10 ARM64 设备无法使用内置下载器；Windows 11 可正常运行 x64 版本。

## 交流讨论

原项目的 QQ 群见下图（进群请注明正在使用哪款软件），本修补版不提供额外技术支持。

<img src="./assets/qq_group.jpg" width="240px" />

## 应用截图

![截图](assets/screenshot.png)

![截图](assets/player.png)

![截图](assets/ai.png)

## 鸣谢

感谢原作者 [Richasy](https://github.com/Richasy) 及原项目所有贡献者，以及以下开源项目：

- [Windows App SDK](https://github.com/microsoft/windowsappsdk)
- [WinUI](https://github.com/microsoft/microsoft-ui-xaml)
- [BiliBili](https://www.bilibili.com/)
- [哔哩哔哩-API 收集整理](https://github.com/SocialSisterYi/bilibili-API-collect)
- [BBDown](https://github.com/nilaoda/BBDown)
- [BewlyBewly](https://github.com/BewlyBewly/BewlyBewly)
- [寒霜弹幕使](https://github.com/cotaku/DanmakuFrostMaster)
- [cnbluefire/WinUI3.Win2D](https://github.com/cnbluefire/WinUI3.Win2D)
- [Windows Community Toolkit](https://github.com/CommunityToolkit/Windows)
- [FluentIcons](https://github.com/davidxuang/FluentIcons)
- [ComputeSharp](https://github.com/Sergio0694/ComputeSharp)
