# 安装目录与仓库整理方案（初稿）

> 状态：待拍板，未实施。2026-12-05
> 目标：① 实装目录从「256 项平铺」整理成「程序 / 数据 / 卸载器」三块；② 仓库（GitHub 发布源）按职责归类；
> ③ 存量用户走应用内更新升级后，旧目录由程序**自动完成整理**。
> 本机实测基准：安装版 1.2.4（Inno，自包含发布）、便携模式数据在安装目录。

---

## 0. TL;DR

- 实装目录乱的根因**不是「没归类」**，是两件事叠加：
  1. 自包含（self-contained）发布把 **246 个 .NET 运行时文件平铺在 `{app}`**，这是 .NET 宿主硬约束，**在文件管理器里拖进子目录是行不通的**（§2.1）；
  2. 用户数据（便携模式的 `Data\`）和诊断日志（`preset_debug.log`）也写在安装目录里，和程序文件混在同一层。
- 因此「整理」要动的是**发布/安装布局**，不是简单挪文件：
  - 程序本体 → `{app}\App\`（Inno 脚本改约 20 行，App 代码改 3 处路径假设）；
  - 数据仍放 `{app}\Data\`（仅便携模式）；标准模式数据在 AppData，不在安装目录；
  - 卸载器 `unins000.*` 只能留在根（Inno 固定）；
  - 最终根目录 3~4 项：`App\`、`Data\`、`unins000.exe/.dat`。
- 自动整理 = **安装器（更新时清旧文件）+ 首启目录整理服务（兜底 + 数据侧）** 两层：
  - 现有更新链本来就是「先静默卸载旧版 → 再装新版」，旧版 246 个平铺文件会被旧卸载器自动带走，**这本身就是一次"自动整理"**；
  - 真正要新写的只有：`AppPaths`（安装根判定）+ `DirectoryLayoutService`（幂等清理/迁移/报告，覆盖 MSIX、便携 zip、卸载器没跑等边角）+ 设置页入口。
- 单文件发布（single-file）本机实测可把程序目录压成 1 个 exe（**220 MB**）+ `i18n\`/`Resources\` 两个资源目录，但首次启动要解压原生库、杀软对大 exe 更敏感 → 作为 Phase 3 可选项，不影响本次方案。
- 一次性成本：安装布局约 1 人日、目录整理服务约 2 人日、仓库轻量整理 0.5~1 人日。**（P0 与布局 A + 整理服务已在开发环境落地，见 §9；安装器未真机执行。）**
- **命门是 3 处路径假设**（`unins000.exe` 在 exe 旁、`/DIR=` 传 exe 目录、`Data\portable.flag` 在 exe 旁）：搬进 `App\` 后全部失效，必须同步改成「安装根」概念，否则应用内更新会静默失效（§3.2）。

---

## 1. 现状盘点（2026-12-05 实测）

### 1.1 实装目录 `D:\DeskOrder`（安装版 1.2.4，自包含发布，便携模式）

| 位置 | 数量 | 体积 |
|---|---:|---:|
| `{app}` 根目录文件 | **256 个** | ~173.8 MB |
| ├ .NET 运行时 / 框架 DLL、原生库 | 246 | 162.5 MB |
| ├ 应用本体（`DeskOrder.*` + `DeskOrder.PluginApi.*`） | 7 | 6.3 MB |
| ├ 卸载器 `unins000.exe` / `.dat` | 2 | 5.0 MB |
| └ 诊断残留 `preset_debug.log` | 1 | 2.2 KB |
| 语言卫星程序集目录（`cs`/`de`/…/`zh-Hant`） | 13 目录 / 156 文件 | 8.3 MB |
| `Data\`（便携模式用户数据 + 缓存 + 插件 + 日志） | 47 | 4.7 MB |
| `Resources\`（托盘图标等） | 8 | 0.03 MB |
| `i18n\`（内置中英文案） | 2 | 0.12 MB |
| **合计** | **469 文件** | **~187 MB** |

用户打开安装目录看到的第一屏就是 256 个文件，其中 246 个是 `System.*.dll` / `mscordaccore_*.dll` / `PresentationFramework.dll` 这类运行时文件；用户数据 `Data\` 也在同一层，还有一个调试用的 `preset_debug.log`。**程序、运行时、用户数据、日志、卸载器全混在一层。**

成因（都在仓库里可对应到代码/脚本）：

| 现象 | 来源 |
|---|---|
| 运行时文件平铺 | `tools/pack.ps1` / `.github/workflows/release.yml`：`dotnet publish -r win-x64 --self-contained -o publish`，`packaging/inno/DeskOrder.iss` `[Files] Source: "..\publish\*"; DestDir: "{app}"` 原样平铺 |
| 数据在安装目录 | `services/DataLocator.cs`：安装器向导选「便携模式」后写 `{app}\Data\portable.flag`，用户数据根 = `{app}\Data` |
| 诊断日志写 exe 旁 | `Views/LoadPresetDialog.xaml.cs:190,192`：`File.AppendAllText(BaseDirectory\preset_debug.log, …)` |
| 语言目录 | .NET 卫星程序集，按「主程序集同目录的 culture 子目录」探测，不能挪 |

### 1.2 用户数据落点：三处并存，命名不统一

| 位置 | 内容 | 说明 |
|---|---|---|
| `D:\DeskOrder\Data`（便携模式，本机在用） | `config.json` / `Notes` / `Presets` / `Plugins` / `cache` / `logs` / `portable.flag` | 47 文件 4.7 MB；更新时不随安装器删除 |
| `%APPDATA%\DesktopZones`（旧标准模式残留） | `config.json` / `Notes` / `Presets` / `Plugins`（含 catalog 图片） | 应用叫 DeskOrder，目录名还是 `DesktopZones` |
| `%LOCALAPPDATA%\DeskOrder\logs`（标准模式日志） | `debug.log` / `startup-trace.log` / `dz_trace.log` | 配置在 Roaming、日志在 Local，两处不一致 |

问题：① 同一 App 三套落点，排障时要问「你是标准模式还是便携模式」；② Roaming 里放插件缓存/图片不合适（漫游配置会膨胀）；③ 便携目录里的 `Data` 和程序文件同层，用户分不清哪个能删。

### 1.3 仓库 `DeskOrder`（GitHub 发布源）

> 本节是整理前的快照。P0 轻量整理已于 2026-12-05 落地（结构见 §4.2），下面描述的是整理前的问题。

tracked 文件 396 个 / 14.4 MB（不含本地构建产物），体量不大；问题在**结构**：

| 问题 | 实测 |
|---|---|
| 根目录 19 个 `App.*.cs` 平铺（含 `App.xaml.cs` 主文件，其余 18 个是 partial） | 13,735 行 / 726 KB（`App.xaml.cs` 147 KB、`App.PluginLab.cs` 132 KB） |
| 根目录混入开发脚本与诊断日志 | `create-shortcut.ps1`、`launch.bat`、`debug.log`(141 KB，已 gitignore)、`preview-*.log`(0 B) |
| `tools/` 发布链与一次性排查脚本混放 | 发布：`pack.ps1`/`release.ps1`/`make-msix.ps1`/`DeskOrder.iss`/`ChineseSimplified.isl`/`validate-i18n.py`；排查：`winenum*.ps1`/`test-*.ps1`/`fix-loc-syntax.py` |
| `docs/` 产品文档与开发计划/商店素材混放 | 产品：商店文案、隐私政策、截图（`docs/images` 8.4 MB，`hero.png` 单张 5.2 MB）；开发：`win11-modern-context-menu-plan.md`；商店素材：`docs/商店页面/` 8.4 MB（大部分与 `docs/images` 重复） |
| `Resources/` 一名双义 | XAML 主题/控件模板（`Resources/*.xaml`、`Resources/Controls`）+ 图标素材 + 图标生成工具 `Resources/Icons/RebuildMultiResIco`（本地 `bin/obj` 21 个文件） |
| `Presets/` 6 个空目录 | 构建未引用，疑似历史遗留（内置预设走数据目录，不走仓库） |
| 本地构建产物混在工作区 | `bin`+`obj` ~78 MB、`publish` 141 MB、`releases` 279 MB（均已被 `.gitignore` 覆盖，但看着乱） |
| **当前工作区未提交** | **20 个已改 + 未跟踪文件，且 `main` 领先 origin 9 个提交** → 结构搬迁必须等这批改动提交后再做，否则冲突 |

### 1.4 外层工作区 `D:\BS\项目\DESKORDER`（不属于 GitHub 发布物）

| 项 | 体积 | 说明 |
|---|---:|---|
| `_scratch` | 1,989 MB / 14,938 文件 | 临时实验、构建/审计产物 |
| `_wt`（11 个 git worktree） | 750 MB / 7,909 文件 | 11 月特性的 worktree，多数分支已完成 |
| `性能优化` | 360 MB | 性能取证数据 |
| `UI重构` | 22 MB | 设计稿/预览 |
| `_audit` | 20 MB | 审计报告（含另一个 bundle-repo 副本） |
| 素材/方案目录 | ~5 MB | `材质样张`/`液态玻璃`/`DO图标`/`媒体播放器*`/`插件市场`/`_poc`/`_probe2`/`_dsh-acl-report` |
| 根目录残留 | 132 KB + 407 KB | `config.json`（一次运行残留）、`debug.log`；另有两份方案 `.md`/`.txt` |
| 4 个 git 仓库平级 | — | `DeskOrder`、`DeskOrder-Plugin-ClockFaces`、`DeskOrder-Plugin-Japanese`、`plugin-community` |

这些不进 GitHub，但和仓库混在同一层，容易误提交/误删。

---

## 2. 约束：为什么不能「把 dll 拖进子目录」

### 2.1 自包含 .NET 的硬约束

- apphost 启动时按 `<app>.runtimeconfig.json` / `<app>.deps.json`，在 **exe 所在目录**解析运行时与依赖；`coreclr.dll`、`hostfxr.dll`、`PresentationFramework.dll`、`wpfgfx_cor3.dll`、`D3DCompiler_47_cor3.dll` 等必须与 exe 同层。
- 卫星程序集（`cs`/`de`/…）按「主程序集同目录下的 culture 子目录」探测，同理不能挪。
- 自己改 `deps.json` / 探测路径属于黑科技，升级一次必炸。**要让程序目录变小，只有换发布方式，没有「挪文件」这条路。**

### 2.2 程序文件布局的 4 个选项

| 方案 | 目录长相（安装根） | 优点 | 代价 | 建议 |
|---|---|---|---|---|
| **A. 程序进 `{app}\App\`**（保持自包含） | `App\`（246 个文件在里层）、`Data\`、`unins000.*` | 改动最小（.iss ~20 行 + 3 处路径假设）；用户视角根目录 3 项；发布/更新链路不变 | `App\` 里仍是 246 个文件（用户一般不会进去） | ✅ **本次推荐** |
| **B. 自包含 single-file** | `DeskOrder.exe`(220 MB 实测)、`i18n\`、`Resources\`、`Data\`、`unins000.*` | 根目录最干净；跑起来还是 1 个进程 | exe 220 MB（比现在 187 MB 整目录还大）；首次启动解压原生库到 `%TEMP%`；杀软/SmartScreen 对大单文件更敏感；需实测冷启动 | Phase 3 候选；迁移逻辑与 A 通用 |
| **C. 依赖 .NET 10 Desktop Runtime** | `{app}` 里 ~15 个文件 / ~30 MB | 目录最小、安装体积最小 | 破坏「不依赖系统 .NET」卖点；安装器要捆绑/引导装运行时（下载 +55 MB）；商店版要改依赖声明 | 与商店/体积策略一起单独评估 |
| **D. 版本化目录 + 启动器** | `app-1.2.5\` + 指针/回滚 | 更新原子化、可回滚 | 要自研更新器替换 Inno 覆盖安装、签名/杀软/回滚都要做 | 暂不做（5~8 人日） |

> 本机实测（本次）：`dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true` →
> 输出根目录只有 `DeskOrder.exe`（219.67 MB）+ `i18n\` + `Resources\` 三项；多文件发布基线为 244 文件 / 132.9 MB（旧版，未含 1.2.4 增量）。

### 2.3 目标布局

```
D:\DeskOrder\                    ← 安装根（安装器 /DIR 指向这里）
├─ App\                          ← 程序本体（当前 publish 全量；单文件模式下只剩 DeskOrder.exe + 资源）
│  ├─ DeskOrder.exe
│  ├─ DeskOrder.dll / deps.json / runtimeconfig.json / DeskOrder.PluginApi.dll
│  ├─ <246 个运行时文件，保持原样>
│  └─ i18n\  Resources\
├─ Data\                         ← 仅便携模式；标准模式没有此目录
│  ├─ config.json
│  ├─ Notes\  Presets\  Plugins\  lang\  cache\  logs\  ipc\
│  └─ portable.flag
├─ unins000.exe / unins000.dat   ← 卸载器（Inno 固定，无法移动）
├─ .deskorder-root               ← 安装根标记（AppPaths 判定用；便携 zip 也带）
└─ README.txt                    ← 首次安装说明（可选）
```

标准模式数据仍在 AppData，不进安装目录；数据根统一/改名见 Phase 3（本轮不动，避免迁移风险和布局迁移叠加）。

---

## 3. 自动整理：怎么实现

### 3.1 结论：两层机制（安装器 + 首启整理服务）+ 一个手动入口

| 层 | 触发时机 | 负责 | 覆盖渠道 |
|---|---|---|---|
| ① 安装器（Inno） | 应用内更新启动 Setup 时 | 静默卸载旧版 → 新布局落位；`[InstallDelete]` 兜底清旧平铺文件/历史目录 | Setup 渠道（绝大多数用户） |
| ② 首启「目录整理服务」 | 新版本第一次启动、**读 config 之前** | 便携标记确认/修复、旧残留兜底清理、诊断杂物清理、旧预设迁移、写整理报告 | 全渠道：Setup / MSIX / 便携 zip / 开发目录 |
| ③ 设置页入口 + CLI | 用户手动 / 排障 | 再次整理（幂等）、`--dry-run` 预览、查看报告 | 全渠道 |

关键原则：**自动整理必须建立在「新版本认识旧版本长什么样」之上**——旧平铺文件就是 1.2.4 及以前的 publish 清单，可以精确列举；绝不能写成「删除所有不认识的」。
旧版数据/文件一律**先搬后删、可回滚**，用户数据永不删除。

### 3.2 先修 3 个路径假设（否则搬进 `App\` 会打断更新链）

| # | 位置 | 现状 | 后果 | 改法 |
|---|---|---|---|---|
| 1 | `Services/UpdateService.cs:109` `IsInstalledBuild` | `File.Exists(BaseDirectory\unins000.exe)` | 搬进 `App\` 后永远 false → **应用内更新被判定为「开发目录运行」直接禁用** | 判断 `AppPaths.InstallRoot\unins000.exe` |
| 2 | `Services/UpdateService.cs:523` `ApplyAndRestart` | `/DIR="{BaseDirectory}"` | 新版会把安装目录指到 `{app}\App`，升级后路径漂移 | `/DIR="{AppPaths.InstallRoot}"` |
| 3 | `Services/DataLocator.cs:25,107` | `BaseDirectory\Data\portable.flag` / `BaseDirectory\Data` | 便携用户数据「消失」（应用改读 AppData）→ 用户看到默认配置 | 改用 `AppPaths.InstallRoot\Data`；MSIX/开发目录回退 BaseDirectory |

新增 `Helpers/AppPaths.cs`（**已实现**，判定结果进程内缓存）：

```csharp
// 判定顺序（都失败回退 BaseDirectory，行为与历史一致）：
// 1) 从 BaseDirectory 向上最多查 2 层：目录里有 .deskorder-root 标记（安装器/便携 zip 写入），
//    或 unins000.exe（旧平铺布局 exe 目录就是根；新布局根目录有卸载器）→ 该目录为安装根；
// 2) 都找不到 → BaseDirectory（开发目录 bin\Debug、旧结构便携 zip、MSIX 包目录）。
// 注：没有用注册表 InstallLocation —— Inno 卸载键在极端情况下可能残留，而标记/卸载器是
//     文件系统事实，更不容易误判；两者都缺失时按历史行为回退即可。
```

其余 4 处跟随修改（**均已实现**）：`PresetService` 旧预设路径（改从 `InstallRoot` 找）、
`LoadPresetDialog` 诊断日志（改写到 `LogsRoot`，不再写在 exe 旁）、
`DeskOrder.iss` 的 `[Icons]` / `[Run]` / `UninstallDisplayIcon` 指向 `{app}\App\...`、
`pack.ps1` + `release.yml` 的便携 zip 结构（`DeskOrder\App\...` + 安装根标记）。

### 3.3 安装器改造（`packaging/inno/DeskOrder.iss`，约 20 行）

1. `[Files]`：`Source: "..\publish\*"; DestDir: "{app}\App"`（其余 flags 不变）。
2. `[Icons]` / `[Run]` / `UninstallDisplayIcon`：`{app}\DeskOrder.exe` → `{app}\App\DeskOrder.exe`；图标 → `{app}\App\Resources\Icons\DesktopZones.ico`。
3. 新增 `[InstallDelete]`（写文件前执行，兜底「旧卸载器没跑/跑失败/手动覆盖安装」）：
   - `Type: filesandordirs; Name: "{app}\App"`（先清后装，避免半新半旧）；
   - `Type: files; Name: "{app}\DeskOrder*"`（旧平铺应用文件；**不含** `unins000`）；
   - `Type: filesandordirs; Name: "{app}\i18n"` / `{app}\Resources` / `{app}\cs` … `{app}\zh-Hant`（旧平铺语言目录）；
   - `Type: files; Name: "{app}\preset_debug.log"`、`{app}\preview-*.log`。
   - **不用** `{app}\*.dll` 这类通配：用户可能把安装目录选在共享文件夹，通配会误删别人的文件。旧平铺运行时 DLL 的兜底清理交给应用侧（§3.4 步骤 3：以「安装根存在旧 `DeskOrder.exe`」为证据 + 「与 `App\` 内同名」为准绳逐文件处理）。
   - **绝不匹配** `{app}\Data`（便携用户数据）和 `{app}\Presets`（极旧版本的预设数据，交给应用侧迁移）。
4. `ssPostInstall` 写安装根标记：`SaveStringToFile('{app}\.deskorder-root', 'layout=2', False)`；`[InstallDelete]` 的后缀项带 `Check: LegacyFlatRoot`（只在 `{app}` 仍存在旧 `DeskOrder.exe`/`DeskOrder.dll` 时才清理，避免误删共享目录里别人的文件）。`InitializeSetup` 已先静默卸载旧版（现有逻辑），正常情况下旧文件由旧卸载器删除，`[InstallDelete]` 只是第二道保险。
5. 便携 zip（`pack.ps1` / `release.yml`）：打包成 `DeskOrder\App\...` + `DeskOrder\.deskorder-root`；不塞 `portable.flag`，数据默认仍走 AppData（与 §7 决策一致，想要便携的用户自己放一个空 `Data\portable.flag`）。

### 3.4 首启「目录整理服务」（`Services/DirectoryLayoutService.cs`，**已实现**）

- 触发：`DataLocator.Initialize()` 内、任何 `ConfigService` / 日志读取之前。顺序：
  1) `RepairPortableFlagIfUnambiguous()`（Root 首次求值前）；
  2) 建根 + 便携首启迁移（原有逻辑）；
  3) `EnsureLayout()`（幂等，自动）。
- 幂等凭据：`{DataRoot}\layout.json`

```json
{ "SchemaVersion": 2, "InstallLayout": "app-subdir" | "flat",
  "MigratedAtUtc": "...", "Status": "ok", "Report": ["…整理报告…"] }
```

  不用 config 字段做凭据：config 可能损坏、可能被降级版本重写；标记文件本身就是「已整理」的证据。
- 步骤（每步独立 try/catch、只认白名单名字）：
  1. **便携标记修复**（Root 求值前）：无 flag、非打包、非 `--data-root`、`安装根\Data\config.json` 存在、
     且 `%APPDATA%\DesktopZones\config.json` 不存在（= 用户没在用标准模式）→ 补写 `portable.flag`。
     三个条件缺一不可，宁可不动也不擅自切数据落点。
  2. **旧平铺程序文件清理**：仅当「当前从 `App\` 运行」且「安装根还留着旧 `DeskOrder.exe`」（= 确认旧布局已升级）
     → 与 `App\` 内同名的文件/目录（旧运行时、`DeskOrder.*`、`i18n\`、`Resources\`、语言目录）移进
     `_legacy-backup-<yyyyMMdd-HHmmss>\`；不直接删、只保留最新一版（下次启动清更早的）；
     命中已知诊断日志名的文件直接删（可再生）；`Data\`、`Presets\`、卸载器、标记、未知名字的文件一律不碰。
  3. **诊断杂物**：安装根 / 程序目录里的 `preset_debug.log`、`preview-*.log`、`debug*.log` 删除
     （数据根 `logs\` 下的日志是正常日志，不碰；开发目录跳过）。
  4. **旧预设迁移**：`安装根\Presets\*.json`（极旧版本）→ `{DataRoot}\Presets\`（不覆盖已有）。
  5. **安装根标记兜底**：安装器安装版 + 新布局 + 标记缺失/过期 → 补写 `.deskorder-root`。
  6. 写 `layout.json`（含报告）+ `DzTrace` 一行。
- 失败策略：单步失败不阻塞启动，写 `layout.failed` 记录次数；连续 3 次失败后不再自动重试（CLI 强制可重试）。
- 安全红线：白名单名字；备份不直接删；`Data` 内用户文件永不删除；`--data-root` 隔离模式整体跳过。
- 可观测 / 可测试：`DeskOrder.exe --organize`（强制整理一次后退出，报告写 `{DataRoot}\organize-report.txt`）、
  `--organize-dry-run`（只列动作不落盘）。两者都跳过启动时的自动整理，避免预览被自动流程抢先清理。
- 已知未做（后续）：设置页「安装与数据」卡片（目前只有 CLI / 报告文件 / `layout.json`）。
### 3.5 应用内更新 → 自动整理时序

```
1.2.4 发现 1.2.5 → 下载 Setup 到「下载」文件夹 → 用户点「重启并更新」
2. 1.2.4 以 /SILENT /DIR=D:\DeskOrder 启动 Setup（旧版 BaseDirectory 就是安装根，参数正确）
3. Setup 静默卸载 1.2.4（旧卸载器带走 246 个平铺文件，保留 Data）
   → 安装 1.2.5 到 {app}\App\（[InstallDelete] 兜底）→ 写 .deskorder-root
4. [Run] 启动 {app}\App\DeskOrder.exe
5. 首启 DataLocator.Initialize → DirectoryLayoutService：
   确认/补 portable.flag → 清残留 → 写 layout.json →（无异常）进入正常 UI
6. 之后每次更新：新版用 AppPaths.InstallRoot 传 /DIR=，链路稳定
```

- **MSIX / 商店渠道**：包目录只读，不经过 ① 的程序文件部分；② 只做数据侧整理（AppData）。
- **便携 zip 用户**：无安装器，更新是「解压覆盖」。新包结构为 `DeskOrder\App\` + `DeskOrder\.deskorder-root`（数据默认仍在 AppData；想要便携就在 `DeskOrder\Data\` 放一个空的 `portable.flag`）。旧结构 zip 覆盖升级时，AppPaths 会回退成「exe 目录 = 安装根」，程序文件在运行中不动，数据侧整理照常。

### 3.6 边界情况

| 场景 | 处理 |
|---|---|
| 旧卸载器没跑（注册表丢失/手动覆盖安装） | `[InstallDelete]` 兜底 + 应用侧旧清单清理 |
| 安装到 Program Files（管理员安装，应用无写权限） | 只写报告 + 设置页提示「需要管理员整理」，不弹错误 |
| 用户手动把数据放在别处（`--data-root` 或手工移动） | 不移动任何数据，只告警 |
| 任务栏 pin 指向旧 `{app}\DeskOrder.exe` | 安装器会更新开始菜单/桌面图标；**任务栏 pin 可能失效**，重新固定即可（写进 release notes） |
| 回滚到旧版 | GitHub 保留上一版 Setup；数据不迁移/不删除，旧版照常读自己的路径 |

---

## 4. 仓库整理（GitHub 部分）

### 4.1 两个幅度，建议先轻量

| 方案 | 内容 | 成本 | 说明 |
|---|---|---|---|
| **轻量（推荐先做）** | `App/` 收纳 18 个 `App.*.cs` partial；`tools/` 拆发布/开发；`docs/` 拆产品/开发；图标生成工具进 `tools/dev/`；删 `Presets/` 空目录与诊断日志；README 补「项目结构」 | **0.5~1 人日** | 纯文件移动 + 编译验证；git 历史连续 |
| 彻底（可选） | 再套 `src/DeskOrder`、`src/DeskOrder.PluginApi`，同步改 CI / `.iss` / `pack.ps1` / `make-msix.ps1` 路径 | +0.5~1 人日 | 标准布局，但一次大 diff + 发布链要重新验证；建议等当前特性批次提交后单独做 |

> 前置条件：**当前有 20 个未提交改动 + 一批未跟踪文件、`main` 领先 origin 9 个提交**。结构搬迁（尤其 `src/`）必须等这批改动提交/推送后再动，否则冲突面很大。

### 4.2 轻量整理后的结构

```
DeskOrder/
├─ App/                         ← 18 个 App.*.cs partial（App.xaml / App.xaml.cs 留在根：
│                                   WPF 的 ApplicationDefinition 约定，免得动构建配置）
├─ Views/  Helpers/  Models/  Services/  ViewModels/  Resources/  i18n/
├─ packaging/
│  ├─ inno/   DeskOrder.iss  ChineseSimplified.isl
│  └─ msix/   AppxManifest.template.xml  Assets/
├─ tools/
│  ├─ pack.ps1  release.ps1  make-msix.ps1  validate-i18n.py
│  └─ dev/  winenum*.ps1  test-*.ps1  fix-loc-syntax.py  create-shortcut.ps1  launch.bat  ico-rebuild/
├─ docs/
│  ├─ ms-store-listing*.md  privacy-policy.md  images/
│  ├─ 商店页面/（或 store/）
│  └─ dev/  方案/计划类 md（win11-modern-context-menu-plan.md 等）
├─ website/
├─ README.md  README.en.md  LICENSE  NOTICE  .gitignore  Directory.Build.props  DesktopZones.csproj
```

同步项：`.iss` 挪进 `packaging/inno/` 后，`pack.ps1`、`release.yml`、`release.ps1` 里 3 处路径；
`Resources/Icons/RebuildMultiResIco` 挪走后，csproj 里对应的 `<Compile Remove>` 路径要跟着改（否则图标工具会被编进主程序）。
`docs/images` 与 `docs/商店页面` 约 8 MB 重复图片可去重（商店 CSV 引用 `../images/` 即可）。

### 4.3 本机工作区整理（不进 GitHub，但影响维护）

1. 主仓库本地产物：`bin/obj/publish/releases` 已被忽略；建议 `publish/`、`releases/` 改输出到仓库外 `_out/`（pack/release 脚本各 2 行），工作区立刻少 420 MB 噪音。
2. 11 个 worktree（`_wt`，750 MB）：逐个确认分支已合并/已放弃 → `git worktree remove` + 删分支；保留仍在用的。
3. `_scratch`(1.99 GB)、`性能优化`(360 MB)、`_audit`(20 MB)、`_poc`/`_probe2`、`UI重构`、素材目录 → 移到 `D:\BS\项目\DESKORDER-local\`（或直接删），外层只留 4 个 git 仓库 + 归档。
4. 根目录残留 `config.json`(132 KB)/`debug.log`(407 KB) 删除；两份方案 `.md`/`.txt` 归档到 `docs/dev/` 或 `DESKORDER-local\docs-archive\`。

---

## 5. 分期与工作量

| 阶段 | 内容 | 预估 | 风险 |
|---|---|---|---|
| **P0 仓库轻量整理** | §4.2 结构 + README 目录说明 + 删遗留 ✅ 已完成（2026-12-05） | 0.5~1 人日 | 低（纯移动 + 编译验证） |
| **P1 安装布局** | `AppPaths` + 3 处路径修正 + `.iss` 改造 + pack/CI 适配 ✅ 已完成（开发环境；安装器未真机执行，见 §9） | ~1 人日 | **中**（更新链是命门） |
| **P2 目录整理服务** | `DirectoryLayoutService` + `layout.json` + 报告 + CLI + 测试矩阵 ✅ 已完成（设置页卡片未做） | ~2 人日 | 中（存量用户数据安全） |
| **P3（可选）** | 数据根统一/改名；single-file 发布时间实测；zip 结构 | 1~2 人日 | 中 |
| **P4（可选）** | 版本化目录 + 原子更新/回滚 | 5~8 人日 | 高 |

**发布顺序建议（本次按「只改开发环境」落地，未发版；发版时仍建议两步走，别让存量用户第一次更新就同时叠布局和迁移）：**

1. **1.2.5**：P2 的「数据侧整理」+ `AppPaths` 抽象（此时仍是旧布局，`InstallRoot == BaseDirectory`，行为不变）+ 停掉 `preset_debug.log`。让存量用户先跑一轮整理、生成 `layout.json`、验证幂等；
2. **1.2.6**：P1 布局切换（`App\` + `[InstallDelete]` + zip 结构）。此时 1.2.5 已经会用 `AppPaths` 传 `/DIR=`，升级不会指错。
3. P0 仓库整理可插在任意版本前，独立发布（不影响产物）。

---

## 6. 风险清单

| 风险 | 影响 | 缓解 |
|---|---|---|
| 3 处路径假设漏改 | 应用内更新失效 / 便携数据"消失" | §3.2 逐项改 + 自动化测试（`--data-root` 隔离 + 安装器静默装/升/卸脚本验证） |
| 旧卸载器未执行 | 根目录残留旧文件 | `[InstallDelete]` 兜底 + 应用侧白名单清理（先备份再删） |
| 整理逻辑误删用户数据 | 最严重 | 只处理白名单；移动=复制+校验+删；Data 内用户文件零删除；`--dry-run` 可预览 |
| 安装目录在 Program Files/无写权限 | 整理失败 | 只报告，不阻塞；设置页提示管理员整理 |
| 任务栏 pin 失效 | 用户体验 | release notes 说明 + 安装器更新开始菜单/桌面图标 |
| 大版本同时改布局+数据位置 | 出问题难回滚 | 拆两个版本（§5） |
| 单文件发布冷启动/杀软问题（若采用 B） | 首次启动慢/误报 | 先实测（冷启动耗时、安装包体积、Defender 扫描），再决定 |

---

## 7. 已拍板（2026-12-05）

1. **程序布局**：**A（`{app}\App\` 子目录）** —— 已按此实现。
2. **数据根**：本轮不动（只整理目录内部）。`%APPDATA%\DesktopZones` → `%LOCALAPPDATA%\DeskOrder` 留到 P3。
3. **仓库整理**：**轻量** —— 已完成（P0，见 §4.2）。
4. **旧文件清理**：**移入 `_legacy-backup-<时间>\` 保留一版** —— 已实现（自动只留最新一版）。
5. **便携 zip**：只改目录结构，不改变数据默认落点（仍 AppData）；要真正便携由用户放 `Data\portable.flag`。

---

## 8. 本机可立即执行的部分

- **仓库 P0**：✅ 已完成并提交（`0e98ac6`）。
- **实装目录**：**不能手工拖拽**——挪 `DeskOrder.exe` 会让 unins/更新链/快捷方式全部失效。等新版本发布后走一次应用内更新（或新 Setup 覆盖安装）完成迁移；迁移后目录见 §2.3。
- **外层工作区**：可随时执行（worktree 清理、`_scratch`/`性能优化` 外移、根目录残留删除），不影响仓库和实装。

### 关键代码/脚本索引（整理后）

| 文件 | 作用 |
|---|---|
| `Helpers/AppPaths.cs` | 安装根判定（标记文件 / unins000.exe / 回退 exe 目录） |
| `Services/DataLocator.cs` | 数据根、便携模式判定（改经 `AppPaths.InstallRoot`） |
| `Services/DirectoryLayoutService.cs` | 目录整理：便携标记修复、旧平铺清理（保留一版备份）、诊断日志清理、旧预设迁移、`layout.json` |
| `Services/UpdateService.cs` | 应用内更新（`IsInstalledBuild` / `/DIR=` 改经安装根） |
| `App.xaml.cs` | 启动早期挂接整理服务；`--organize` / `--organize-dry-run` CLI |
| `packaging/inno/DeskOrder.iss` | `[Files] DestDir={app}\App`、`[InstallDelete]`、`[Icons]/[Run]`、`.deskorder-root` |
| `tools/pack.ps1`、`.github/workflows/release.yml` | 便携 zip = `DeskOrder\App\` + 标记；Setup 编译 |

---

## 9. 实施记录（2026-12-05，开发环境）

**已落地（本地提交，未推送、未发版）：**

| 提交 | 内容 |
|---|---|
| `75825d3` | 桌面右键菜单、挂件锁定/最小化、插件日历样式（此前工作区改动） |
| `b046d8d` | 两份方案文档 |
| `0e98ac6` | 仓库轻量整理（App/、tools/dev、packaging/inno、docs/store、docs/dev、README 结构） |
| 安装布局 A 那次提交 | `AppPaths` + 3 处路径修正 + 目录整理服务 + 便携 zip 结构 + 安装器改造 + README 安装目录说明 |

**开发环境验证（全部在 `_scratch` 假安装根 / 隔离数据目录里做，没碰真实安装 D:\DeskOrder）：**

1. 构建：`dotnet build` Debug 0 警告 0 错误；`pack.ps1` 全链路成功（publish → portable zip 70.1 MB → Inno Setup 编译成功，Setup 50.6 MB）。
2. 假安装根（`DeskOrder\App\` + 旧版平铺 14 个文件/目录 + 诊断日志 + 用户自己的 `my-notes.txt` + 便携 `Data\`）：
   - `--organize-dry-run`：只列动作，**零改动**（入口数、旧文件、备份目录、marker 全部不变）；
   - `--organize`：0.4~1.1 秒完成；旧平铺文件/目录移入 `_legacy-backup-<时间>\`、诊断日志删除、补写 `.deskorder-root`、写 `layout.json`（`InstallLayout=app-subdir`）；**`my-notes.txt` 与 `Data\` 原样保留**；
   - 再跑一次：无新备份、无改动（幂等）；旧备份自动收敛到只剩最新一版。
3. 便携 zip：解压后结构为 `DeskOrder\App\` + `.deskorder-root`；在解压目录放 `Data\portable.flag` 后 `--organize` 正确识别安装根/数据根（退出码 0）。
4. 开发目录正常启动（`--ui-pages`）：9.1 秒完成、退出码 0；开发数据目录写出 `layout.json`（`InstallLayout=flat`），未误判为安装版。
5. `--data-root` 隔离模式：报告明确跳过安装目录步骤，不碰真实目录。

**已知限制 / 未做：**

- 安装器**未在本机真机执行**（会在 HKCU 注册卸载项、静默卸载真实的 D:\DeskOrder 安装，并改写桌面右键菜单注册表，风险过高）。发布前必须在一台干净 Win10/Win11 虚拟机或备用机做一遍「旧版 → 新版」覆盖安装演练（含便携/标准两种数据模式、旧卸载器被跳过的情况）。
- 设置页「安装与数据」卡片（整理状态 / 手动整理按钮）未做，目前只有 CLI + 报告文件。
- MSIX 渠道未改动（包目录只读，数据侧整理照常运行）。
- 数据根统一/改名（P3）、single-file 发布（P3）、版本化目录（P4）未做。