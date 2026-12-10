param(
    [string]$GamePath = '',
    [switch]$NoAot,
    [switch]$RefreshDb,
    [switch]$SkipInstall,
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'

# 0. 自动定位 .NET 8+ SDK（优先找 PATH 中的 dotnet SDK，其次检查 ~/.dotnet/dotnet.exe，彻底摆脱对 Visual Studio 的依赖）
$dotnetExe = $null
$cmdDotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($cmdDotnet) {
    $sdks = & $cmdDotnet.Source --list-sdks 2>$null
    if ($sdks -match '^([89]|\d{2})\.') {
        $dotnetExe = $cmdDotnet.Source
    }
}
if (-not $dotnetExe) {
    $userDotnet = Join-Path $HOME '.dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $userDotnet) {
        $dotnetExe = $userDotnet
    }
}
if (-not $dotnetExe) {
    throw "未找到 .NET 8+ SDK。请运行 'winget install Microsoft.DotNet.SDK.8' 或使用官方 dotnet-install.ps1 安装 .NET 8 SDK。"
}

$dotnetDir = Split-Path -Parent $dotnetExe
$env:PATH = "$dotnetDir;$env:PATH"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

# 增量构建时间戳判定：目标缺失、传了 -Clean、或任一源文件更新时间晚于目标产物时返回 $true
function Test-NeedsRebuild([string]$OutputPath, [System.IO.FileInfo[]]$Inputs) {
    if ($Clean -or (-not (Test-Path -LiteralPath $OutputPath))) {
        return $true
    }
    $outUtc = (Get-Item -LiteralPath $OutputPath).LastWriteTimeUtc
    foreach ($f in $Inputs) {
        if ($null -ne $f -and $f.LastWriteTimeUtc -gt $outUtc) {
            return $true
        }
    }
    return $false
}

function Copy-IfChanged([string]$Src, [string]$Dst) {
    if (-not (Test-Path -LiteralPath $Src)) { return }
    if (Test-Path -LiteralPath $Dst) {
        $sInfo = Get-Item -LiteralPath $Src
        $dInfo = Get-Item -LiteralPath $Dst
        if ($sInfo.Length -eq $dInfo.Length -and $sInfo.LastWriteTimeUtc -eq $dInfo.LastWriteTimeUtc) {
            return
        }
    }
    Copy-Item -LiteralPath $Src -Destination $Dst -Force
}

# 1. 构建覆盖前先停止正在运行的热驻 Daemon 以释放文件与 SQLite 锁（直接按进程停，避免旧版 client 命令行协议差异阻塞）
Get-Process -Name 'sdv-dev-worker','sdv-dev' -ErrorAction SilentlyContinue | ForEach-Object {
    try { $_.Kill(); $_.WaitForExit(3000) } catch { }
}
Start-Sleep -Milliseconds 80

# 默认保留 obj\ 实现增量提速；仅在显式传 -Clean 时全量清理 obj\ 与 dist\
$distDir = Join-Path $PSScriptRoot 'dist'
$objDir = Join-Path $PSScriptRoot 'obj'
$bridgeStaging = Join-Path $objDir 'bridge-out'
if ($Clean) {
    Remove-Item -LiteralPath $distDir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $objDir -Recurse -Force -ErrorAction SilentlyContinue
}
New-Item -ItemType Directory -Path $distDir -Force | Out-Null
New-Item -ItemType Directory -Path $objDir -Force | Out-Null
New-Item -ItemType Directory -Path $bridgeStaging -Force | Out-Null

$propsFile = Get-Item -LiteralPath (Join-Path $PSScriptRoot 'Directory.Build.props') -ErrorAction SilentlyContinue

# 1.5 将清洗好的 Wiki Markdown 打包为 obj\WikiDocsBundle.zip 内嵌进 worker（按时间戳增量缓存）
$wikiDir = Join-Path $PSScriptRoot 'docs\custom\wiki'
$wikiZip = Join-Path $objDir 'WikiDocsBundle.zip'
if (Test-Path -LiteralPath $wikiDir) {
    $mdFiles = @(Get-ChildItem -LiteralPath $wikiDir -Filter '*.md')
    if ($mdFiles.Count -gt 0) {
        if (Test-NeedsRebuild $wikiZip $mdFiles) {
            $mdFiles | Compress-Archive -DestinationPath $wikiZip -CompressionLevel Optimal -Force
            Write-Host "[预备] 已打包 $($mdFiles.Count) 篇 Wiki 离线文档至内嵌资源包 ($([math]::Round((Get-Item -LiteralPath $wikiZip).Length / 1KB, 1)) KB)"
        } else {
            Write-Host "[预备] Wiki 离线文档包未变更，复用缓存"
        }
    }
}

# 1.6 将对齐星露谷 1.6 (MonoGame 3.8.0.1641) 的 mgfxc + MojoShader 打包进 worker（按时间戳增量缓存）
$mgfxcDir = Join-Path $PSScriptRoot 'tools\mgfxc-3.8.0'
$mgfxcZip = Join-Path $objDir 'MgfxcBundle.zip'
if (Test-Path -LiteralPath $mgfxcDir) {
    $mgFiles = @(Get-ChildItem -LiteralPath $mgfxcDir -File)
    if ($mgFiles.Count -gt 0) {
        if (Test-NeedsRebuild $mgfxcZip $mgFiles) {
            $mgFiles | Compress-Archive -DestinationPath $mgfxcZip -CompressionLevel Optimal -Force
            Write-Host "[预备] 已打包内置 .fx Shader 编译器资源包 ($([math]::Round((Get-Item -LiteralPath $mgfxcZip).Length / 1KB, 1)) KB)"
        } else {
            Write-Host "[预备] .fx Shader 编译器包未变更，复用缓存"
        }
    }
}

# 2. 使用官方 Pathoschild.Stardew.ModBuildConfig 增量编译 .NET 6.0 游戏桥接层 (SdvDevBridge.dll)
$bridgeDll = Join-Path $bridgeStaging 'SdvDevBridge.dll'
$bridgeInputs = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'bridge') -Recurse -File | Where-Object { $_.Extension -in '.cs', '.csproj', '.json' })
if ($propsFile) { $bridgeInputs += $propsFile }

if (Test-NeedsRebuild $bridgeDll $bridgeInputs) {
    Write-Host "[1/3] 编译 .NET 6.0 桥接模组 SdvDevBridge.dll (ModBuildConfig)..."
    $bridgeArgs = @('build', "$PSScriptRoot\bridge\SdvDevBridge.csproj", '-c', 'Release', '-o', $bridgeStaging, '--nologo', '-v', 'minimal')
    if (-not [string]::IsNullOrWhiteSpace($GamePath)) {
        $bridgeArgs += "-p:GamePath=$GamePath"
    }
    & $dotnetExe @bridgeArgs
    if ($LASTEXITCODE -ne 0) {
        throw "SdvDevBridge.csproj 构建失败 (exit=$LASTEXITCODE)"
    }
} else {
    Write-Host "[1/3] SdvDevBridge.dll 源码未变更，复用缓存"
}

# 3. 增量单文件自包含打包 sdv-dev-worker.exe（内嵌 SdvDevBridge.dll + WikiDocsBundle.zip + MgfxcBundle.zip + Roslyn + ILSpy + SQLite）
$workerPubDir = Join-Path $objDir 'pub-worker'
$workerExeObj = Join-Path $workerPubDir 'sdv-dev-worker.exe'
$workerInputs = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Recurse -File | Where-Object { $_.Extension -in '.cs', '.csproj' })
foreach ($extraPath in @($bridgeDll, $wikiZip, $mgfxcZip, (Join-Path $PSScriptRoot 'bridge\manifest.json'), (Join-Path $PSScriptRoot 'resources\smapi-github-map.tsv'))) {
    if (Test-Path -LiteralPath $extraPath) { $workerInputs += Get-Item -LiteralPath $extraPath }
}
if ($propsFile) { $workerInputs += $propsFile }

if (Test-NeedsRebuild $workerExeObj $workerInputs) {
    Write-Host "[2/3] 单文件自包含打包后端引擎 sdv-dev-worker.exe (.NET 8 Self-Contained SingleFile)..."
    & $dotnetExe publish "$PSScriptRoot\src\SdvDev.csproj" `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -o $workerPubDir `
        --nologo -v minimal
    if ($LASTEXITCODE -ne 0) {
        throw "SdvDev.csproj 单文件发布失败 (exit=$LASTEXITCODE)"
    }
} else {
    Write-Host "[2/3] sdv-dev-worker.exe 源码与内嵌资源未变更，复用缓存"
}
Copy-IfChanged $workerExeObj (Join-Path $distDir 'sdv-dev-worker.exe')

# 4. 增量自适应编译前端极速薄壳 sdv-dev.exe（仅在 client/ 或编译模式变更时触发耗时的 NativeAOT 链接）
$canNativeAot = $false
if (-not $NoAot) {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path -LiteralPath $vswhere) {
        $vcPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
        if (-not [string]::IsNullOrWhiteSpace($vcPath) -and (Test-Path -LiteralPath (Join-Path $vcPath 'VC\Tools\MSVC'))) {
            $canNativeAot = $true
        }
    }
    if (-not $canNativeAot -and (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
        $canNativeAot = $true
    }
}

$clientPubDir = Join-Path $objDir 'pub-client'
$clientExeObj = Join-Path $clientPubDir 'sdv-dev.exe'
$clientModeStamp = Join-Path $clientPubDir '.build-mode'
$desiredClientMode = if ($canNativeAot) { 'aot' } else { 'r2r' }
$prevClientMode = if (Test-Path -LiteralPath $clientModeStamp) { (Get-Content -LiteralPath $clientModeStamp -Raw).Trim() } else { '' }

$clientInputs = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'client') -Recurse -File | Where-Object { $_.Extension -in '.cs', '.csproj' })
if ($propsFile) { $clientInputs += $propsFile }

$builtAot = ($prevClientMode -eq 'aot')
if ($prevClientMode -ne $desiredClientMode -or (Test-NeedsRebuild $clientExeObj $clientInputs)) {
    $builtAot = $false
    if ($canNativeAot) {
        Write-Host "[3/3] 检测到 C++ 链接器，正在使用 .NET 8 NativeAOT 编译纯原生薄壳 sdv-dev.exe..."
        & $dotnetExe publish "$PSScriptRoot\client\SdvDevClient.csproj" `
            -c Release `
            -r win-x64 `
            -p:PublishAot=true `
            -o $clientPubDir `
            --nologo -v minimal
        if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $clientExeObj)) {
            $builtAot = $true
        } else {
            Write-Warning "NativeAOT 链接未通过，自动切换至零 VS 依赖的单文件 ReadyToRun 模式..."
            Remove-Item -LiteralPath $clientPubDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    if (-not $builtAot) {
        Write-Host "[3/3] 正在打包零 VS 依赖的单文件薄壳 sdv-dev.exe (.NET 8 SingleFile + ReadyToRun)..."
        & $dotnetExe publish "$PSScriptRoot\client\SdvDevClient.csproj" `
            -c Release `
            -r win-x64 `
            --self-contained true `
            -p:PublishSingleFile=true `
            -p:PublishReadyToRun=true `
            -p:EnableCompressionInSingleFile=true `
            -o $clientPubDir `
            --nologo -v minimal
        if ($LASTEXITCODE -ne 0) {
            throw "SdvDevClient.csproj 单文件发布失败 (exit=$LASTEXITCODE)"
        }
    }
    Set-Content -LiteralPath $clientModeStamp -Value $(if ($builtAot) { 'aot' } else { 'r2r' }) -NoNewline
} else {
    Write-Host "[3/3] sdv-dev.exe 客户端薄壳未变更，复用缓存 ($(if ($builtAot) { 'NativeAOT' } else { 'SingleFile ReadyToRun' }))"
}
Copy-IfChanged $clientExeObj (Join-Path $distDir 'sdv-dev.exe')

# 5. 同步满血版便携知识库 sdv-dev.db 到 dist/sdv-dev.db（凑齐绿色便携三件套，拷走即用免首次 sync！）
$shareDb = Join-Path $HOME '.local\share\sdv-dev\sdv-dev.db'
if ($RefreshDb -or (-not (Test-Path -LiteralPath $shareDb))) {
    Write-Host "[数据] 正在执行离线知识库刷新 (sync --offline)..."
    & (Join-Path $distDir 'sdv-dev-worker.exe') sync --offline --db $shareDb
}
if (Test-Path -LiteralPath $shareDb) {
    Copy-IfChanged $shareDb (Join-Path $distDir 'sdv-dev.db')
}

$clientSizeMb = [math]::Round((Get-Item (Join-Path $distDir 'sdv-dev.exe')).Length / 1MB, 2)
$workerSizeMb = [math]::Round((Get-Item (Join-Path $distDir 'sdv-dev-worker.exe')).Length / 1MB, 2)
$dbSizeMb = if (Test-Path -LiteralPath (Join-Path $distDir 'sdv-dev.db')) { [math]::Round((Get-Item (Join-Path $distDir 'sdv-dev.db')).Length / 1MB, 2) } else { 0 }

Write-Host ""
Write-Host "构建完成！绿色便携三文件产物目录 ($distDir):"
Write-Host "  - sdv-dev.exe        : $clientSizeMb MB ($(if ($builtAot) { 'NativeAOT 纯原生机器码' } else { 'SingleFile ReadyToRun' }))"
Write-Host "  - sdv-dev-worker.exe : $workerSizeMb MB (Self-Contained 单文件，已内嵌 Bridge + Wiki + Roslyn + ILSpy + SQLite)"
if ($dbSizeMb -gt 0) {
    Write-Host "  - sdv-dev.db         : $dbSizeMb MB (满血预置知识库，同级目录自动直连免首次 sync)"
}

if (-not $SkipInstall) {
    $binDir = Join-Path $HOME '.local\bin'
    New-Item -ItemType Directory -Path $binDir -Force | Out-Null

    # 清理之前因进程短暂占用改名的旧二进制残留
    Get-ChildItem -LiteralPath $binDir -Filter '*.old_locked_*' -ErrorAction SilentlyContinue | ForEach-Object {
        try { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction Stop } catch { }
    }

    function Copy-LockTolerant([string]$src, [string]$dst) {
        if (Test-Path -LiteralPath $dst) {
            $sInfo = Get-Item -LiteralPath $src
            $dInfo = Get-Item -LiteralPath $dst
            if ($sInfo.Length -eq $dInfo.Length -and $sInfo.LastWriteTimeUtc -eq $dInfo.LastWriteTimeUtc) {
                return
            }
        }
        try {
            Copy-Item -LiteralPath $src -Destination $dst -Force -ErrorAction Stop
        } catch {
            # 若另一终端正瞬时执行 sdv-dev.exe / sdv-dev-worker.exe，利用 Windows MoveFile 腾空原文件名后再写入新版
            if (Test-Path -LiteralPath $dst) {
                $retired = "$dst.old_locked_$([DateTime]::UtcNow.Ticks)"
                Move-Item -LiteralPath $dst -Destination $retired -Force -ErrorAction Stop
            }
            Copy-Item -LiteralPath $src -Destination $dst -Force -ErrorAction Stop
        }
    }

    Copy-LockTolerant "$distDir\sdv-dev.exe" (Join-Path $binDir 'sdv-dev.exe')
    Copy-LockTolerant "$distDir\sdv-dev-worker.exe" (Join-Path $binDir 'sdv-dev-worker.exe')
    if (Test-Path -LiteralPath "$distDir\sdv-dev.db") {
        Copy-LockTolerant "$distDir\sdv-dev.db" (Join-Path $binDir 'sdv-dev.db')
    }
    Remove-Item -LiteralPath (Join-Path $binDir 'sdv-dev.exe.config') -Force -ErrorAction SilentlyContinue
    $legacyLibDir = Join-Path $HOME '.local\lib\sdv-dev'
    if (Test-Path -LiteralPath $legacyLibDir) {
        Remove-Item -LiteralPath $legacyLibDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    Write-Host "已安装三文件绿色便携套件到: $binDir"

    # 构建安装完毕后再次停掉可能刚被外部调用拉起的旧守护进程，确保任何终端下一次调用直接连上新版 worker
    try { & (Join-Path $binDir 'sdv-dev.exe') daemon stop *> $null } catch { }

    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $entries = @()
    if (-not [string]::IsNullOrWhiteSpace($userPath)) {
        $entries = @($userPath -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    }
    $changedPath = $false
    foreach ($dirToEnsure in @($binDir, $distDir, $dotnetDir)) {
        $exists = $entries | Where-Object { $_.TrimEnd('\') -ieq $dirToEnsure.TrimEnd('\') }
        if (-not $exists) {
            $entries += $dirToEnsure
            $changedPath = $true
        }
    }
    if ($changedPath) {
        [Environment]::SetEnvironmentVariable('Path', ($entries -join ';'), 'User')
        Write-Host "已同步用户环境变量 Path: $binDir; $dotnetDir"
    }

    $skillSrc = Join-Path $PSScriptRoot 'skills\stardew-devtools'
    if (Test-Path -LiteralPath $skillSrc) {
        foreach ($skillRoot in @(
            (Join-Path $HOME '.gemini\config\skills'),
            (Join-Path $HOME '.agents\skills')
        )) {
            New-Item -ItemType Directory -Path $skillRoot -Force | Out-Null
            $skillDst = Join-Path $skillRoot 'stardew-devtools'
            if (Test-Path -LiteralPath $skillDst) {
                Remove-Item -LiteralPath $skillDst -Recurse -Force
            }
            Copy-Item -LiteralPath $skillSrc -Destination $skillDst -Recurse -Force
            Write-Host "已安装全局技能到: $skillDst"
        }
    }
}
