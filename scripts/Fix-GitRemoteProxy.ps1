<#
.SYNOPSIS
    修复被镜像代理污染仓库的 remote 地址，并安装全局 insteadOf 规则。

.DESCRIPTION
    通过镜像代理（hk.gh-proxy.org / ghproxy.net / ghfast.top 等）克隆仓库时，
    git 会把代理地址原样写进 remote.origin.url，导致：
      - git push 要求向代理域名登录
      - VSCode 的同步按钮无法工作
      - AI 助手后续的推送流程全部失败

    本脚本做两件事：
      1. 在全局配置中写入 url.<真实地址>.insteadOf <代理前缀>，
         使任何以代理前缀开头的地址在 git 实际访问时被解析回真实地址。
      2. 扫描本机所有 git 仓库，把 remote 中残留的代理前缀直接改写掉。

.PARAMETER RepoRoot
    要扫描的仓库根目录，默认为脚本所在目录的上一级。

.PARAMETER DryRun
    只报告将要做的修改，不实际写入。

.EXAMPLE
    pwsh ./scripts/Fix-GitRemoteProxy.ps1 -DryRun
    pwsh ./scripts/Fix-GitRemoteProxy.ps1
#>

[CmdletBinding()]
param(
    [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot),
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

# 常见的 GitHub 镜像代理前缀。收到新镜像名后在此追加即可。
$proxyPrefixes = @(
    'https://hk.gh-proxy.org/https://github.com/',
    'https://ghproxy.net/https://github.com/',
    'https://ghfast.top/https://github.com/',
    'https://gh-proxy.icecome.com/https://github.com/',
    'https://ghproxy.com/https://github.com/',
    'https://gh.api.99988866.xyz/https://github.com/'
)

$realPrefix = 'https://github.com/'

function Invoke-Git {
    param([string[]]$Arguments, [string]$WorkDir)
    $out = & git @Arguments 2>&1
    return @{ ExitCode = $LASTEXITCODE; Output = $out }
}

Write-Host '=== 1. 写入全局 insteadOf 规则 ===' -ForegroundColor Cyan

foreach ($p in $proxyPrefixes) {
    if ($DryRun) {
        Write-Host "  [DryRun] git config --global --add url.$realPrefix.insteadOf $p"
        continue
    }
    # --add 对同一 key 累积，先查重避免重复追加
    $existing = & git config --global --get-all "url.$realPrefix.insteadOf" 2>$null
    if ($existing -contains $p) {
        Write-Host "  已存在: $p" -ForegroundColor DarkGray
        continue
    }
    & git config --global --add "url.$realPrefix.insteadOf" $p
    Write-Host "  已添加: $p" -ForegroundColor Green
}

Write-Host ''
Write-Host '=== 2. 修正仓库 remote 地址 ===' -ForegroundColor Cyan

if (-not (Test-Path $RepoRoot)) {
    Write-Host "  路径不存在: $RepoRoot" -ForegroundColor Yellow
    return
}

# 只扫描一层子目录，避免误入 node_modules 等大目录
$candidates = @($RepoRoot) + @(Get-ChildItem -Path $RepoRoot -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -notin @('node_modules', 'bin', 'obj', '.git', 'FinalPackages', 'src') } |
    ForEach-Object { $_.FullName })

$fixed = 0
foreach ($dir in $candidates) {
    $gitDir = Join-Path $dir '.git'
    if (-not (Test-Path $gitDir)) {
        continue
    }

    $r = Invoke-Git -Arguments @('remote') -WorkDir $dir
    if ($r.ExitCode -ne 0) {
        continue
    }

    foreach ($remoteName in @($r.Output | Where-Object { $_ -and $_.Trim() })) {
        $remoteName = "$remoteName".Trim()
        $u = Invoke-Git -Arguments @('remote', 'get-url', $remoteName) -WorkDir $dir
        if ($u.ExitCode -ne 0) {
            continue
        }

        $url = "$($u.Output)".Trim()
        $matched = $proxyPrefixes | Where-Object { $url.StartsWith($_) } | Select-Object -First 1
        if (-not $matched) {
            continue
        }

        $clean = $url.Replace($matched, $realPrefix)
        if ($DryRun) {
            Write-Host "  [DryRun] $dir"
            Write-Host "           $remoteName : $url"
            Write-Host "                     -> $clean"
            continue
        }

        & git -C $dir remote set-url $remoteName $clean
        if ($LASTEXITCODE -eq 0) {
            Write-Host "  已修正: $dir ($remoteName)" -ForegroundColor Green
            Write-Host "           -> $clean" -ForegroundColor DarkGray
            # 同步更新 origin 的 fetch refspec 不受影响，无需处理
            $fixed++
        }
        else {
            Write-Host "  修正失败: $dir ($remoteName)" -ForegroundColor Red
        }
    }
}

Write-Host ''
if ($fixed -eq 0 -and -not $DryRun) {
    Write-Host '没有发现需要修正的 remote 地址。' -ForegroundColor DarkGray
}
else {
    Write-Host "共修正 $fixed 个 remote。" -ForegroundColor Cyan
}

Write-Host ''
Write-Host '=== 3. 校验 ===' -ForegroundColor Cyan
$rules = & git config --global --get-all "url.$realPrefix.insteadOf" 2>$null
Write-Host "  当前 insteadOf 规则数: $(@($rules).Count)"
if ($RepoRoot -and (Test-Path (Join-Path $RepoRoot '.git'))) {
    $resolved = & git -C $RepoRoot remote get-url origin 2>$null
    Write-Host "  本仓库 origin : $resolved"
}
