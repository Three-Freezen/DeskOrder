# 开发期：在桌面创建「DeskOrder (Debug)」快捷方式，双击即构建并启动 Debug 版。
# ponytail 2026-12-12：整理仓库后本脚本从根目录移到 tools\dev\，旧版按「脚本所在目录」
# 当项目根、图标路径也指向不存在的 Resources\app.ico —— 这里改成回退两级找仓库根。
param([string]$Name = "DeskOrder (Debug)")

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$runScript = Join-Path $repoRoot "tools\dev\run.ps1"
$icon = Join-Path $repoRoot "Resources\Icons\DesktopZones.ico"
$desktop = [Environment]::GetFolderPath("Desktop")
$lnkPath = Join-Path $desktop "$Name.lnk"

if (-not (Test-Path $runScript)) { throw "找不到 $runScript" }
if (-not (Test-Path $icon)) { throw "找不到图标 $icon" }

$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($lnkPath)
$shortcut.TargetPath = "powershell.exe"
$shortcut.Arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$runScript`""
$shortcut.WorkingDirectory = $repoRoot
$shortcut.IconLocation = "$icon,0"
$shortcut.Description = "DeskOrder 开发版（构建 + 启动 Debug）"
$shortcut.Save()

Write-Host "[OK] 已创建桌面快捷方式：$lnkPath" -ForegroundColor Green
Write-Host "     目标：$runScript"
Write-Host "     图标：$icon"
