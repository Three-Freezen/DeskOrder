<#
.SYNOPSIS
  构建并启动 Debug 版 DeskOrder —— 开发期自测入口（推荐用它代替 dotnet run）。

.DESCRIPTION
  等价于：
    dotnet build DesktopZones.csproj -c Debug
    bin\Debug\net10.0-windows10.0.19041.0\DeskOrder.exe <参数...>

  额外参数会原样传给应用（自测开关完整列表见 docs/dev/build-and-test.md）。
  注意：开发版与已安装的 DeskOrder 共用单实例互斥体 —— 先退出已安装版，否则本进程
  只会唤醒它然后退出，看起来像「没反应」。

.PARAMETER NoBuild
  跳过 dotnet build，直接启动已有产物。

.PARAMETER DataRoot
  便捷参数：等价于 --data-root=<dir>，把配置/插件/日志指到隔离目录，不碰真实用户数据。

.PARAMETER AppArgs
  透传给应用的自测开关，例如 --ui-pages=out\ui-pages.csv、--safe-mode。

.EXAMPLE
  .\tools\dev\run.ps1
  .\tools\dev\run.ps1 -NoBuild
  .\tools\dev\run.ps1 --ui-pages=out\ui-pages.csv
  .\tools\dev\run.ps1 -DataRoot C:\tmp\deskorder-dev --safe-mode
#>
param(
    [switch]$NoBuild,
    [string]$DataRoot = "",
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$AppArgs
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$proj = Join-Path $root "DesktopZones.csproj"
$exe = Join-Path $root "bin\Debug\net10.0-windows10.0.19041.0\DeskOrder.exe"

if (-not $NoBuild) {
    Write-Host "==> dotnet build (Debug)" -ForegroundColor Cyan
    dotnet build $proj -c Debug
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
if (-not (Test-Path $exe)) {
    throw "找不到 $exe；先不带 -NoBuild 构建一次"
}

$finalArgs = @()
if ($DataRoot) { $finalArgs += "--data-root=$DataRoot" }
if ($AppArgs) { $finalArgs += $AppArgs }

Write-Host "==> 启动 $exe $($finalArgs -join ' ')" -ForegroundColor Cyan
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $exe
if ($finalArgs.Count -gt 0) {
    $psi.Arguments = ($finalArgs | ForEach-Object {
        if ($_ -match '\s') { '"' + $_ + '"' } else { $_ }
    }) -join ' '
}
$psi.UseShellExecute = $true
$psi.WorkingDirectory = $root
[System.Diagnostics.Process]::Start($psi) | Out-Null
