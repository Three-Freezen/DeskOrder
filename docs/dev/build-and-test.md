# 构建与测试（开发入口速查）

> 整理仓库后，**构建入口没有变**：仓库根目录的 `DesktopZones.csproj` 就是唯一入口。
> 本文件是「在哪构建 / 怎么跑 / 怎么用自测开关」的速查表。

## 0. 仓库根在哪

```
D:\BS\项目\DESKORDER\DeskOrder\          ← 仓库根（含 DesktopZones.csproj、App.xaml、Views/…）
├─ DesktopZones.csproj                   ← 构建入口（.NET 10 / WPF）
├─ App.xaml / App.xaml.cs                 ← 应用入口
├─ App/                                   ← App 的 partial 实现（插件实验室 / 自测台 / 截图）
├─ Views/ Helpers/ Models/ Services/ ViewModels/ Resources/ i18n/
├─ packaging/inno/DeskOrder.iss           ← 安装器脚本
├─ tools/                                 ← pack.ps1 / release.ps1 / make-msix.ps1 / validate-i18n.py
│  └─ dev/                                ← 开发期脚本（run.ps1、launch.bat、ico-rebuild、winenum…）
└─ docs/dev/                              ← 方案与开发文档
```

> 注意：仓库根是 `…\DESKORDER\DeskOrder\`（外层 `…\DESKORDER\` 是工作区，含插件仓库、`_scratch` 等）。

## 1. 构建

```powershell
cd D:\BS\项目\DESKORDER\DeskOrder
dotnet build                      # Debug，产物：bin\Debug\net10.0-windows10.0.19041.0\DeskOrder.exe
dotnet build -c Release           # 普通 Release（R2R 只在 publish 时生效）
```

环境要求：.NET 10 SDK。只打包安装包时才需要 [Inno Setup 6](https://jrsoftware.org/isinfo.php)。

## 2. 运行 / 测试

| 方式 | 命令 | 说明 |
|---|---|---|
| 推荐 | `.\tools\dev\run.ps1` | 构建 + 启动，参数透传给应用（等价于下面两条命令） |
| 标准 | `dotnet run` | 在仓库根执行 |
| 直接跑产物 | `bin\Debug\net10.0-windows10.0.19041.0\DeskOrder.exe` | 已经构建过时最快 |
| 双击 | `tools\dev\launch.bat` | 走 `run.ps1`，适合放在桌面/任务栏 |

**重要**：开发版与已安装的 DeskOrder 共用单实例互斥体。**先退出已安装版**，否则开发版只会唤醒它然后退出（看起来像“点了没反应”）。想隔离用户数据再加 `--data-root=<目录>`。

```powershell
# 用隔离数据目录跑开发版（不碰 %APPDATA% / 安装目录里的真实配置）
.\tools\dev\run.ps1 -DataRoot C:\tmp\deskorder-dev
```

## 3. 自测开关（Debug 专用开关会标注）

参数直接跟在 exe / run.ps1 后面，例如：

```powershell
.\tools\dev\run.ps1 --ui-pages=out\ui-pages.csv
.\tools\dev\run.ps1 -DataRoot C:\tmp\do-dev --safe-mode
```

| 开关 | 作用 |
|---|---|
| `--data-root=<目录>` | 把配置/插件/日志全部指向隔离目录，不碰真实用户数据（自测必用） |
| `--safe-mode` / `--no-plugins` | 本次不加载任何插件（排查崩溃） |
| `--plugin-dev=<目录>` | （Debug）把目录下每个子目录当作已启用代码插件直接挂上 |
| `--ui-pages=<csv 文件>` | （Debug）遍历管理窗口各页面，采样切换耗时/内存 → CSV。**参数是文件路径，不是目录** |
| `--ui-pages-rounds=<n>` | （Debug）上面的轮数，默认 5 |
| `--ui-shot=<目录>` | （Debug）批量截图（PNG），见 `App/App.UiShot.cs` 的 `UiShotTargets` |
| `--ui-shot-only=<名字>` | （Debug）只截某个窗口 |
| `--ui-hold=<名字> --ui-hold-ms=<毫秒>` | （Debug）把某个窗口停住便于人工观察/截图 |
| `--ui-cost=<名字> --ui-cost-out=<csv>` | （Debug）单窗口开/关内存成本采样 |
| `--ui-shot-calendar=<目录>` | （Debug）日历样式截图（配 `--cal-pack=<包>`） |
| `--ui-bars-fps=<csv> --ui-bars-out=<csv>` | （Debug）律动条帧率自测 |
| `--ui-pixel=<目录> --ui-pixel-out=<目录>` | （Debug）像素律动样式截图 |
| `--pixel-e2e=<.dopkg> --pixel-e2e-out=<目录>` | （Debug）像素律动端到端自测 |
| `--probe-media=<文件>` | 音频会话兜底探针，结果写文件后退出 |
| `--dock-lab=<目录>` | （Debug）快捷栏自测台（与正式实例并存，独立互斥体） |
| `--plugin-lab=<目录>` | （Debug）插件实验室：安装/加载/禁用/卸载/坏包/崩溃等 |
| `--load-preset=<KIND>` / `--spawn-widget=<KIND>` | （Debug）自动打开预设对话框 / 生成一个挂件，方便截图 |
| `--organize` / `--organize-dry-run` | 目录整理：强制整理一次后退出 / 只预览（详见 [layout-and-repo-organization-plan.md](layout-and-repo-organization-plan.md)） |

日志：开发版数据根下 `Data\logs\`（有 `Data\portable.flag` 时）或 `%LOCALAPPDATA%\DeskOrder\logs`；`startup-trace.log` 是启动分步打点。

## 4. 打包 / 发版（不是日常开发必须）

| 目的 | 命令 |
|---|---|
| 本地出安装包 + 便携 zip | `.\tools\pack.ps1`（需要 Inno Setup 6；产物在 `releases\`） |
| 只出 MSIX | `.\tools\make-msix.ps1` |
| 校验 i18n 文案 | `python tools\validate-i18n.py` |
| 发版（推 main + 打 tag + 等 CI） | `.\tools\release.ps1 -NoNotes -NoTrim`（`-DryRun` 先看步骤） |

## 5. tools/dev 里的开发脚本

| 脚本 | 作用 |
|---|---|
| `run.ps1` | 构建 + 启动（推荐入口） |
| `launch.bat` | 双击版，内部调 `run.ps1` |
| `create-shortcut.ps1` | 在桌面建「DeskOrder (Debug)」快捷方式 |
| `ico-rebuild/` | 由 icon-*.png 重新生成多分辨率 `Resources/Icons/DesktopZones.ico` |
| `winenum.ps1` / `winenum2.ps1` | 枚举指定 PID 的窗口（排查窗口层级/可见性） |
| `test-click.ps1` / `test-probe.ps1` | 坐标点击 / 坐标处窗口探测（自动化交互辅助） |
| `fix-loc-syntax.py` | 批量修 XAML 里 `{loc:Loc A.B}` 写法（**在仓库根运行**） |

## 6. 常见问题

- **双击/运行没反应**：已安装的 DeskOrder 正在运行，单实例互斥体把开发版顶掉了。退出安装版再试。
- **`--ui-pages` 报 “can't open file for write”**：参数要传 **CSV 文件路径**（如 `out\ui-pages.csv`），不是目录；目录不存在时先 `New-Item -ItemType Directory`。
- **想清掉开发版残留数据**：开发版默认用 `bin\Debug\net10.0-windows10.0.19041.0\Data\`（若存在 `portable.flag`），删掉即可；或始终用 `--data-root` 指定临时目录。
- **打包失败**：先装 Inno Setup 6（`winget install JRSoftware.InnoSetup`）。
