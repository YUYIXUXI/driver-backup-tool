# 驱动备份工具 - 编译脚本
# 使用 .NET Framework 自带的 csc.exe 编译为单文件 exe（无需安装 .NET SDK）

param(
    [string]$Output = "",
    [switch]$NoIcon,
    [switch]$Debug
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$cscCandidates = @(
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe',
    'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
)

$csc = $null
foreach ($candidate in $cscCandidates) {
    if (Test-Path -LiteralPath $candidate) { $csc = $candidate; break }
}
if (-not $csc) { throw '找不到 csc.exe（需要 .NET Framework 4.x）' }

if (-not $Output) {
    $leaf = (Get-Item -LiteralPath $root).Name
    $Output = Join-Path $root ($leaf + '.exe')
}

$icon = Join-Path $root 'icon.ico'
$manifest = Join-Path $root 'app.manifest'
$source = Join-Path $root 'DriverBackup.cs'

if (-not (Test-Path -LiteralPath $source)) { throw "找不到源码：$source" }

# 需要图标时先生成（icon.ico 已存在且不强制重建则直接使用）
if (-not $NoIcon) {
    if (-not (Test-Path -LiteralPath $icon)) {
        $genSource = Join-Path $root 'tools\IconGen.cs'
        $genExe = Join-Path $root 'tools\bin\IconGen.exe'
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $genExe) | Out-Null
        & $csc /nologo /target:exe /codepage:65001 /out:$genExe $genSource /r:System.Drawing.dll
        if ($LASTEXITCODE -ne 0) { throw '图标生成器编译失败' }
        & $genExe $icon
        if ($LASTEXITCODE -ne 0) { throw '图标生成失败' }
    }
}

$compilerArgs = @(
    '/nologo',
    '/target:winexe',
    '/platform:anycpu',
    '/optimize+',
    '/codepage:65001',
    ('/win32manifest:' + $manifest),
    ('/out:' + $Output)
)

if (-not $NoIcon -and (Test-Path -LiteralPath $icon)) {
    $compilerArgs += ('/win32icon:' + $icon)
}
if ($Debug) { $compilerArgs += '/debug:portable' } else { $compilerArgs += '/debug-' }

$compilerArgs += $source

Write-Host "编译：$csc" -ForegroundColor Cyan
Write-Host ($compilerArgs -join ' ') -ForegroundColor DarkGray

& $csc @compilerArgs
if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }

$file = Get-Item -LiteralPath $Output
Write-Host ''
Write-Host ("编译成功：{0}（{1:N1} KB）" -f $file.FullName, ($file.Length / 1KB)) -ForegroundColor Green

