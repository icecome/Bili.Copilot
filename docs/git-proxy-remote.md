# Git 镜像代理导致的 remote 污染问题

## 问题现象

通过镜像代理克隆仓库后，会出现以下连锁症状：

- `git push` 弹窗要求登录代理域名，输入 GitHub 账号后依然失败
- VSCode 侧栏的「同步更改」按钮灰掉或报错
- AI 助手尝试推送时报 `fatal: could not read Username for 'https://hk.gh-proxy.org'`

根因是 git 把代理地址原样写进了 `remote.origin.url`：

```
remote.origin.url=https://hk.gh-proxy.org/https://github.com/owner/repo.git
```

代理域名只是镜像站，没有你的 GitHub 凭据，自然无法推送。

## 解决思路

用 `url.<真实地址>.insteadOf` 让 git 在**实际访问时**把代理前缀解析回真实地址。

关键点是 git 的这个重写是双向生效的：

| 场景 | `git config --get remote.origin.url` | git 实际访问的地址 |
| --- | --- | --- |
| 新仓库 `git remote add` 代理地址 | `https://github.com/...`（写入时即纠正） | `https://github.com/...` |
| 已有仓库 remote 仍是代理地址 | `https://代理前缀/https://github.com/...`（保留原样） | `https://github.com/...` |

第二行意味着：**即使 remote 配置里有代理地址残留，推拉也会走真实地址**，不会触发代理域名登录。VSCode 读取的是 `git remote get-url` 和 `git remote -v`，两者都会显示纠正后的真实地址，因此同步按钮正常工作。

## 一次性修复

执行仓库自带的脚本：

```powershell
pwsh ./scripts/Fix-GitRemoteProxy.ps1 -DryRun   # 先看会改什么
pwsh ./scripts/Fix-GitRemoteProxy.ps1           # 实际执行
```

脚本会做两件事：

1. 把常见镜像前缀写入全局 `insteadOf` 规则
2. 扫描仓库，把 remote 里残留的代理前缀改写掉

## 手动配置

不使用脚本时，直接执行：

```powershell
git config --global url."https://github.com/".insteadOf "https://hk.gh-proxy.org/https://github.com/"
git config --global --add url."https://github.com/".insteadOf "https://ghproxy.net/https://github.com/"
git config --global --add url."https://github.com/".insteadOf "https://ghfast.top/https://github.com/"
git config --global --add url."https://github.com/".insteadOf "https://gh-proxy.icecome.com/https://github.com/"
```

注意第一条用 `--add` 之外的写法，后续都用 `--add`，否则会覆盖而非累积。

修正已污染仓库的 remote：

```powershell
git remote set-url origin https://github.com/owner/repo.git
```

## 为什么不需要 post-checkout 钩子

`insteadOf` 在 git 解析 URL 时生效，覆盖 clone、fetch、push 全部操作，不依赖任何钩子。钩子只在本仓库执行且可被 `--no-verify` 跳过，作为兜底不可靠。

## 清理 credential 残留

以代理域名克隆时会留下这类配置，它们只会在代理域名下触发无意义的登录弹窗：

```
credential.https://hk.gh-proxy.org.provider=generic
```

清理方式：

```powershell
git config --global --unset-all "credential.https://hk.gh-proxy.org.provider"
```

## 需要走代理时的正确做法

`insteadOf` 不影响代理使用。需要走代理访问 GitHub 时，用环境变量或单次命令临时指定，不要修改 remote：

```powershell
# 临时走本地代理端口
git -c http.proxy=http://127.0.0.1:7890 clone https://github.com/owner/repo.git

# 或者对 github.com 单独设置
git config --global http.https://github.com/.proxy http://127.0.0.1:7890
```

避免的做法：把 proxy 写进 `git config --global http.proxy`，这会让所有 git 操作（包括内网 GitLab）都走代理。

## 给 AI 助手的约束

克隆仓库时，优先使用真实地址 `https://github.com/owner/repo.git`。仅当直连失败时才使用镜像，且使用后必须执行：

```powershell
git remote set-url origin https://github.com/owner/repo.git
```

即使忘记执行，`insteadOf` 规则也能让推送落到真实地址，但这只是兜底，不能替代显式修正。

## 排查清单

远程地址是否正确，看 `git remote -v`：

```
origin  https://github.com/owner/repo.git (fetch)    ← 正确
origin  https://hk.gh-proxy.org/https://github.com/owner/repo.git (fetch)  ← 污染
```

推送报身份错误时依次检查：

```powershell
git config --get-all "url.https://github.com/.insteadOf"   # 重写规则是否存在
git remote get-url origin                                   # VSCode 读到的地址
git config --global --get credential.helper                 # 凭据助手
```

Windows 上 `credential.helper` 通常是 `manager`，凭据存在凭据管理器，可以用 `cmdkey /list` 查看 `git:https://github.com` 条目是否存在。
