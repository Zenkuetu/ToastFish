<#
.SYNOPSIS
    ToastFish 安装包一键构建脚本
.DESCRIPTION
    自动完成：编译 C# 源码 → 准备打包文件 → 编译 Inno Setup 安装包
    使用方式: powershell -NoProfile -File build-installer.ps1
              powershell -NoProfile -File build-installer.ps1 -MSBuildPath "..." -ISCCPath "..."
.NOTES
    文件名: build-installer.ps1
    路径全部相对本脚本位置推导 —— 仓库克隆到任意目录都能构建。
    自动探测 MSBuild / ISCC / Python，找不到时给出明确提示。
#>

param(
    [string]$MSBuildPath = "",
    [string]$ISCCPath    = ""
)

$ErrorActionPreference = "Stop"

# ============ 路径配置（全部相对脚本位置，不写死盘符）============
$InstallerDir = $PSScriptRoot
$RepoRoot     = Split-Path $InstallerDir -Parent
$SourceDir    = Join-Path $RepoRoot "Source\ToastFish-main"
$RunDir       = Join-Path $RepoRoot "ToastFish"
$ToolsDir     = Join-Path $RepoRoot "Tools"
$StagingDir   = Join-Path $InstallerDir "staging"
$IssFile      = Join-Path $InstallerDir "toastfish.iss"
$SlnFile      = Join-Path $SourceDir "ToastFish.sln"
$CacheDir     = Join-Path $InstallerDir "cache"
# 数据库备份模式：前缀通配也覆盖其 -wal / -shm 伴生文件
$DbBackupPattern = "inami.db.before_*"
# 运行日志模式：递归清理并从 staging 排除历史诊断/AI 失败日志
$StagingLogPattern = "*.log"

# 枚举 staging 内的数据库备份文件（递归），供构建期清理与打包前复核使用
function Get-StagingDbBackupFiles {
    param([Parameter(Mandatory = $true)][string]$ResourcesDir)
    @(Get-ChildItem -LiteralPath $ResourcesDir -Recurse -Force -File -Filter $DbBackupPattern -ErrorAction Stop)
}

# 强制断言：仍有任何数据库备份文件即抛错，阻止继续打包
function Assert-NoStagingDbBackups {
    param([Parameter(Mandatory = $true)][string]$ResourcesDir)
    $leftoverDbBackups = @(Get-StagingDbBackupFiles -ResourcesDir $ResourcesDir)
    if ($leftoverDbBackups.Count -gt 0) {
        Write-Host "❌ staging 仍残留数据库备份，已阻止 ISCC 打包：" -ForegroundColor Red
        $leftoverDbBackups | ForEach-Object { Write-Host "   $($_.FullName)" -ForegroundColor Red }
        throw "staging 仍残留 $($leftoverDbBackups.Count) 个 inami.db.before_* 数据库备份（含 -wal/-shm），终止 ISCC 打包。"
    }
}

# 枚举 staging 内的 Python 缓存（递归），供构建期清理与打包前复核使用。
# 先规范化并验证目标位于实际 staging\Resources 内；越界路径和重解析点一律拒绝。
function Resolve-StagingOwnedPath {
    param(
        [Parameter(Mandatory = $true)][string]$ResourcesDir,
        [Parameter(Mandatory = $true)][string]$Path
    )
    $root = [IO.Path]::GetFullPath($ResourcesDir).TrimEnd('\')
    $expectedRoot = [IO.Path]::GetFullPath((Join-Path $StagingDir 'Resources')).TrimEnd('\')
    if (-not [string]::Equals($root, $expectedRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw "拒绝处理：$root 不是本次构建的 staging\Resources"
    }
    $full = [IO.Path]::GetFullPath($Path)
    if (-not $full.StartsWith(($root + '\'), [StringComparison]::OrdinalIgnoreCase)) {
        throw "拒绝处理 staging 边界之外的路径：$full（仅允许 $root 之下）"
    }
    return $full
}

function Get-StagingPythonCacheItems {
    param([Parameter(Mandatory = $true)][string]$ResourcesDir)
    $root = [IO.Path]::GetFullPath($ResourcesDir).TrimEnd('\')
    $expectedRoot = [IO.Path]::GetFullPath((Join-Path $StagingDir 'Resources')).TrimEnd('\')
    if (-not [string]::Equals($root, $expectedRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw "拒绝检查：$root 不是本次构建的 staging\Resources"
    }
    if (-not (Test-Path -LiteralPath $root -PathType Container)) {
        throw "staging Resources 不存在，无法检查 Python 缓存：$root"
    }
    $rootItem = Get-Item -LiteralPath $root -Force -ErrorAction Stop
    if (($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "拒绝检查 staging 内的重解析点：$root"
    }
    $found = @(Get-ChildItem -LiteralPath $root -Recurse -Force -ErrorAction Stop | Where-Object {
        ($_.PSIsContainer -and ($_.Name -eq '__pycache__')) -or ((-not $_.PSIsContainer) -and ($_.Extension -eq '.pyc'))
    })
    foreach ($item in $found) {
        $owned = Resolve-StagingOwnedPath -ResourcesDir $root -Path $item.FullName
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "拒绝处理 staging 内的重解析点：$owned"
        }
    }
    return $found
}

# 只清理已验证属于 staging\Resources 的 __pycache__ 目录与 *.pyc，绝不触碰真实 Resources。
function Remove-StagingPythonCaches {
    param([Parameter(Mandatory = $true)][string]$ResourcesDir)
    $items = @(Get-StagingPythonCacheItems -ResourcesDir $ResourcesDir)
    $removed = 0
    foreach ($item in @($items | Sort-Object { $_.FullName.Length } -Descending)) {
        $owned = Resolve-StagingOwnedPath -ResourcesDir $ResourcesDir -Path $item.FullName
        if (-not (Test-Path -LiteralPath $owned)) { continue }
        if ($item.PSIsContainer) {
            Remove-Item -LiteralPath $owned -Recurse -Force -ErrorAction Stop
        } else {
            Remove-Item -LiteralPath $owned -Force -ErrorAction Stop
        }
        $removed++
    }
    Write-Host "  → staging Python 缓存已清理：$removed 项（仅 staging\Resources 内）" -ForegroundColor DarkGray
}

# 强制断言（ISCC 前）：staging 不得残留任何 __pycache__ 或 *.pyc
function Assert-NoStagingPythonCaches {
    param([Parameter(Mandatory = $true)][string]$ResourcesDir)
    $leftoverCaches = @(Get-StagingPythonCacheItems -ResourcesDir $ResourcesDir)
    if ($leftoverCaches.Count -gt 0) {
        Write-Host "❌ staging 仍残留 Python 字节码缓存，已阻止 ISCC 打包：" -ForegroundColor Red
        $leftoverCaches | ForEach-Object { Write-Host "   $($_.FullName)" -ForegroundColor Red }
        throw "staging 仍残留 $($leftoverCaches.Count) 个 __pycache__/*.pyc 项，终止 ISCC 打包。"
    }
}

# 枚举 staging 内的运行日志（递归），供构建期清理与打包前复核使用
function Get-StagingLogFiles {
    param([Parameter(Mandatory = $true)][string]$ResourcesDir)
    @(Get-ChildItem -LiteralPath $ResourcesDir -Recurse -Force -File -Filter $StagingLogPattern -ErrorAction Stop)
}

# 强制断言：仍有任何运行日志即抛错，阻止继续打包
function Assert-NoStagingLogs {
    param([Parameter(Mandatory = $true)][string]$ResourcesDir)
    $leftoverLogs = @(Get-StagingLogFiles -ResourcesDir $ResourcesDir)
    if ($leftoverLogs.Count -gt 0) {
        Write-Host "❌ staging 仍残留运行日志，已阻止 ISCC 打包：" -ForegroundColor Red
        $leftoverLogs | ForEach-Object { Write-Host "   $($_.FullName)" -ForegroundColor Red }
        throw "staging 仍残留 $($leftoverLogs.Count) 个 *.log 运行日志，终止 ISCC 打包。"
    }
}

# ---- 前置检查 ----
foreach ($p in @($SourceDir, $RunDir, $ToolsDir, $IssFile, $SlnFile)) {
    if (-not (Test-Path $p)) {
        Write-Host "❌ 缺少必需路径：$p" -ForegroundColor Red
        Write-Host "   请确认本脚本位于仓库的 Installer\ 目录下（当前：$InstallerDir）" -ForegroundColor Yellow
        exit 1
    }
}

# ---- MSBuild 自动探测 ----
function Resolve-MSBuild {
    param([string]$Explicit)
    if ($Explicit) {
        if (Test-Path $Explicit) { return $Explicit }
        Write-Host "❌ -MSBuildPath 指定的路径不存在：$Explicit" -ForegroundColor Red; exit 1
    }
    $c = Get-Command msbuild.exe -ErrorAction SilentlyContinue
    if ($c) { return $c.Source }
    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $found = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" 2>$null | Select-Object -First 1
        if ($found -and (Test-Path $found)) { return $found }
    }
    $cands = Get-ChildItem "${env:ProgramFiles(x86)}\Microsoft Visual Studio\*\*\MSBuild\*\Bin\MSBuild.exe" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName
    if ($cands) { return ($cands | Select-Object -Last 1) }
    Write-Host "❌ 找不到 MSBuild.exe。请安装 Visual Studio 生成工具（含 .NET 桌面生成工具），或用 -MSBuildPath 指定。" -ForegroundColor Red
    exit 1
}

# ---- ISCC (Inno Setup) 自动探测 ----
function Resolve-ISCC {
    param([string]$Explicit)
    if ($Explicit) {
        if (Test-Path $Explicit) { return $Explicit }
        Write-Host "❌ -ISCCPath 指定的路径不存在：$Explicit" -ForegroundColor Red; exit 1
    }
    $c = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($c) { return $c.Source }
    $cands = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe")
    ) | Where-Object { $_ }
    foreach ($p in $cands) { if (Test-Path $p) { return $p } }
    foreach ($rk in @("HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1", "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1")) {
        $loc = (Get-ItemProperty $rk -ErrorAction SilentlyContinue).InstallLocation
        if ($loc -and (Test-Path (Join-Path $loc "ISCC.exe"))) { return (Join-Path $loc "ISCC.exe") }
    }
    Write-Host "❌ 找不到 ISCC.exe。请安装 Inno Setup 6（https://jrsoftware.org/isdl.php），或用 -ISCCPath 指定。" -ForegroundColor Red
    exit 1
}

$MSBuild = Resolve-MSBuild -Explicit $MSBuildPath
$ISCC    = Resolve-ISCC    -Explicit $ISCCPath

# ---- Python（仅构建期用于清洗发行数据库）----
$Python = (Get-Command python.exe -ErrorAction SilentlyContinue).Source
if (-not $Python) { $Python = (Get-Command py.exe -ErrorAction SilentlyContinue).Source }
if (-not $Python) {
    Write-Host "❌ 找不到 Python。构建期需要它清洗数据库（Tools\reset_database_for_distribution.py）。" -ForegroundColor Red
    exit 1
}

Write-Host "  仓库根目录: $RepoRoot" -ForegroundColor DarkGray
Write-Host "  MSBuild:    $MSBuild" -ForegroundColor DarkGray
Write-Host "  ISCC:       $ISCC" -ForegroundColor DarkGray

# ============ 版本号：从 toastfish.iss 读取（唯一来源），推导安装包文件名 ============
$IssVersionLine = Select-String -Path $IssFile -Pattern '^#define MyAppVersion "([^"]+)"' -Encoding UTF8 | Select-Object -First 1
if (-not $IssVersionLine) {
    Write-Host "❌ 无法从 toastfish.iss 解析 MyAppVersion" -ForegroundColor Red
    exit 1
}
$AppVersion = $IssVersionLine.Matches[0].Groups[1].Value
$SetupName  = "ToastFish-v$AppVersion-Setup.exe"
Write-Host "  版本: v$AppVersion    安装包: $SetupName" -ForegroundColor Cyan

# ============ 步骤 1: 编译 C# 项目 ============
Write-Host "========================================" -ForegroundColor Cyan
Write-Host "  步骤 1/5: 编译 C# 项目" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan

$buildResult = & $MSBuild $SlnFile -t:Build -p:Configuration=Release -p:Platform="Any CPU" -v:minimal 2>&1
if ($LASTEXITCODE -ne 0) {
    Write-Host "❌ 编译失败！" -ForegroundColor Red
    Write-Host $buildResult
    exit 1
}
Write-Host "✅ 编译成功" -ForegroundColor Green

# ============ 步骤 2: 准备打包文件 ============
Write-Host ""
Write-Host "========================================" -ForegroundColor Cyan
Write-Host "  步骤 2/5: 准备打包文件" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan

# 2a. 清空 staging
Write-Host "  → 清理 staging 目录..."
if (Test-Path $StagingDir) {
    Remove-Item -Recurse -Force "$StagingDir\*"
} else {
    New-Item -ItemType Directory -Path $StagingDir | Out-Null
}

# 2b. 从编译输出复制主程序
$BuildOutput = "$SourceDir\bin\Release"
Write-Host "  → 从编译输出复制主程序..."
Copy-Item "$BuildOutput\ToastFish.exe"        $StagingDir
Copy-Item "$BuildOutput\ToastFish.exe.config" $StagingDir
Copy-Item "$BuildOutput\ToastFish.exe.manifest" $StagingDir
# .pdb 可选（调试用，不打入安装包可省略）
if (Test-Path "$BuildOutput\ToastFish.pdb") {
    Copy-Item "$BuildOutput\ToastFish.pdb" $StagingDir
}

# 2c. 从运行目录复制 DLL 依赖（第三方库不变，直接用运行目录的快照）
Write-Host "  → 复制 DLL 依赖..."
Copy-Item "$RunDir\*.dll" $StagingDir

# 2d. 复制 SQLite 原生互操作
Write-Host "  → 复制 SQLite 互操作 DLL..."
Copy-Item -Recurse "$RunDir\x64" $StagingDir
Copy-Item -Recurse "$RunDir\x86" $StagingDir

# 2e. 复制 Resources（排除运行时垃圾）
Write-Host "  → 复制 Resources（清理运行时垃圾）..."
Copy-Item -Recurse "$RunDir\Resources" $StagingDir

# 复制仪表盘生成器到 Resources（2026-07-22）
Write-Host "  → 复制仪表盘生成器..."
Copy-Item (Join-Path $ToolsDir "generate_dashboard.py")    "$StagingDir\Resources\"
Copy-Item (Join-Path $ToolsDir "dashboard.template.html")  "$StagingDir\Resources\"
Copy-Item (Join-Path $ToolsDir "essay_api.py")             "$StagingDir\Resources\"

# 2e-2. 内置 Python 运行时（issue #2：全新电脑没有 Python，仪表盘生成脚本无法执行）
Write-Host "  → 准备内置 Python 运行时..."
$PyCache = "$InstallerDir\cache\python"
$PyZip   = "$InstallerDir\cache\python-3.11.9-embed-amd64.zip"
$PyUrl   = "https://www.python.org/ftp/python/3.11.9/python-3.11.9-embed-amd64.zip"
if (-not (Test-Path "$PyCache\python.exe")) {
    if (-not (Test-Path $PyZip)) {
        Write-Host "    → 首次构建：下载 $PyUrl"
        New-Item -ItemType Directory -Path "$InstallerDir\cache" -Force | Out-Null
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        try {
            Invoke-WebRequest -Uri $PyUrl -OutFile $PyZip -UseBasicParsing
        } catch {
            Write-Host "❌ 下载 Python 运行时失败：$($_.Exception.Message)" -ForegroundColor Red
            Write-Host "  请手动下载 $PyUrl 并保存为：$PyZip" -ForegroundColor Yellow
            exit 1
        }
    }
    Expand-Archive -Path $PyZip -DestinationPath $PyCache -Force
}
# 精简：仪表盘只需本地 SQLite + HTTP，去掉 TLS 相关组件（约 -6MB）
@("libcrypto-3.dll", "libssl-3.dll", "_ssl.pyd", "_hashlib.pyd") | ForEach-Object {
    Remove-Item "$PyCache\$_" -Force -ErrorAction SilentlyContinue
}
# 覆盖可能已随 Resources 复制进来的旧副本，保证 staging 用缓存版本
Remove-Item "$StagingDir\Resources\python" -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item -Recurse $PyCache "$StagingDir\Resources\python"
Write-Host "    内置运行时已就绪（$([math]::Round((Get-ChildItem "$StagingDir\Resources\python" -Recurse -File | Measure-Object Length -Sum).Sum/1MB,1)) MB）" -ForegroundColor White

# 清理数据库运行时残留 + 用户隐私文件（ai_config.txt 含 API Key，绝不能进安装包）
$resDir = "$StagingDir\Resources"
@("*.db-shm", "*.db-wal", "*.db.bak", "*.db.*_fix_bak", "*.db.sentence_fix_bak", "*.db.phonetic_bak*", ".sm2_fixed", "ai_config.txt", "ai_diag.log", "dashboard.html") | ForEach-Object {
    Remove-Item "$resDir\$_" -Force -ErrorAction SilentlyContinue
}

# 递归清理从真实 Resources 复制进 staging 的数据库备份（inami.db.before_*，含其 -wal / -shm）
Get-StagingDbBackupFiles -ResourcesDir $resDir | ForEach-Object {
    Remove-Item -LiteralPath $_.FullName -Force -ErrorAction Stop
}

# 递归清理运行时历史日志（*.log，如 ai_failed_content.log / ai_diag.log）；只作用于 staging 副本
Get-StagingLogFiles -ResourcesDir $resDir | ForEach-Object {
    Remove-Item -LiteralPath $_.FullName -Force -ErrorAction Stop
}

# 清理不必要的文件（减小安装包体积）
Remove-Item "$StagingDir\Microsoft.Toolkit.Uwp.Notifications.dll" -Force -ErrorAction SilentlyContinue

# 2f. 清洗数据库：重置所有学习数据，保留词汇内容
Write-Host "  → 清洗数据库（重置学习数据，保留词汇）..."
$ResetScript = Join-Path $ToolsDir "reset_database_for_distribution.py"
$StagingDb = "$StagingDir\Resources\inami.db"
$null = & $Python $ResetScript $StagingDb 2>&1
if ($LASTEXITCODE -ne 0) {
    Write-Host "❌ 数据库清洗失败！" -ForegroundColor Red
    exit 1
}
Write-Host "    数据库已清洗: 全部学习记录已重置" -ForegroundColor White

# 清洗只触及 staging 副本；最后清理随 Resources 复制进来的 Python 缓存（真实目录保持原样）
Remove-StagingPythonCaches -ResourcesDir $resDir
Assert-NoStagingPythonCaches -ResourcesDir $resDir

Write-Host "✅ 打包文件准备完成" -ForegroundColor Green

# ============ 步骤 3: 编译安装包 ============
Write-Host ""
Write-Host "========================================" -ForegroundColor Cyan
Write-Host "  步骤 3/5: 编译 Inno Setup 安装包" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan

# 强制断言（ISCC 打包前）：staging 不得残留任何 inami.db.before_* 备份（含 -wal / -shm）
Assert-NoStagingDbBackups -ResourcesDir $resDir
Write-Host "  → 已验证 staging\Resources 无数据库备份残留" -ForegroundColor DarkGray

# 强制断言（ISCC 打包前）：staging 不得残留任何 *.log 运行日志
Assert-NoStagingLogs -ResourcesDir $resDir
Write-Host "  → 已验证 staging\Resources 无 *.log 运行日志残留" -ForegroundColor DarkGray

# 强制断言（ISCC 打包前）：staging 不得残留任何 __pycache__ 或 *.pyc
Assert-NoStagingPythonCaches -ResourcesDir $resDir
Write-Host "  → 已验证 staging\Resources 无 __pycache__/*.pyc 残留" -ForegroundColor DarkGray

Write-Host "  → 运行 ISCC..."
$issResult = & $ISCC $IssFile 2>&1
if ($LASTEXITCODE -ne 0) {
    Write-Host "❌ 安装包编译失败！" -ForegroundColor Red
    Write-Host $issResult
    exit 1
}

# 过滤掉压缩进度行，只显示摘要
$issResult -split "`n" | ForEach-Object {
    $line = $_.Trim()
    if ($line -match "Successful compile|Warning:|Error") {
        Write-Host "  $line"
    }
}

# ============ 步骤 4: 验证产物 ============
Write-Host ""
Write-Host "========================================" -ForegroundColor Cyan
Write-Host "  步骤 4/5: 验证产物" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan

$setupExe = "$InstallerDir\$SetupName"
if (Test-Path $setupExe) {
    $size = (Get-Item $setupExe).Length
    $sizeMB = [math]::Round($size / 1MB, 1)
    Write-Host "✅ 安装包生成成功！" -ForegroundColor Green
    Write-Host "   文件: $setupExe" -ForegroundColor White
    Write-Host "   大小: $sizeMB MB" -ForegroundColor White
}

# ============ 完成 ============
Write-Host ""
Write-Host "========================================" -ForegroundColor Green
Write-Host "  构建完成！安装包位于:" -ForegroundColor Green
Write-Host "  $setupExe" -ForegroundColor Yellow
Write-Host "========================================" -ForegroundColor Green

# 可选：询问是否立即测试安装
Write-Host ""
Write-Host "提示：运行 '$setupExe' 即可测试安装" -ForegroundColor Gray
Write-Host "静默安装: '$setupExe /VERYSILENT /SUPPRESSMSGBOXES'" -ForegroundColor Gray
