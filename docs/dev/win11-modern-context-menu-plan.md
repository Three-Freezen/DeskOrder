# Win11 新式右键菜单接入计划 + Win10 影响评估

> 状态：**计划（未实施）**。本文只做方案与评估，不含新式菜单代码。
> 适用对象：DeskOrder 桌面右键菜单功能的后续迭代。
> 编写日期：2026-12-05。
> 相关已交付功能：`Services/DesktopContextMenuService.cs`（经典注册表菜单 / IPC 动作分发 / 设置开关）。

---

## 0. 结论先行（TL;DR）

1. **Win11 新式右键菜单必须走「包身份 + 原生 COM DLL」**：
   - 实现 `IExplorerCommand` 的**原生（C++/Rust）DLL**，在包清单里用
     `com:SurrogateServer` + `desktop4:windows.fileExplorerContextMenus`
     （`desktop5:ItemType Type="Directory\Background"`）声明。桌面背景属于 `Directory\Background` 上下文。
   - 应用必须具备**包身份**：完整 MSIX，或 **sparse package（external location）**。纯注册表（现在的方式）进不了新式菜单。
2. **2026-10 的 Windows 11 26H2 更新（KB5127936）已经大改右键菜单**：
   - 新菜单更快/更可定制，新增「应用扩展」子菜单与「**自定义菜单**」设置页；
   - **传统菜单不再有「显示更多选项」入口，改为「按住 Shift 再右键」**（官方原文：
     "To see more options, hold down Shift and right-click your desktop"）。
   - 影响：经典注册表菜单在 Win11 26H2+ 仍**存在但不可发现**（只有知道 Shift 的用户能找到），
     **新式菜单因此从「体验优化」升级为「Win11 主流用户可见性的必要条件」**。
3. **Win10 不存在新式菜单**，继续使用经典注册表菜单（且直接在主右键菜单里，体验更好）。详见 §6。
4. **推荐路线：先只做 Store/MSIX 版**（零证书成本、签名由商店完成），验证 Win11 22H2+/23H2/24H2/25H2/26H2 的表现；
   Inno/便携版要不要跟进 sparse package 取决于是否愿意引入受信任代码签名证书与安装器复杂度（§3.6）。
5. **工作量估算**：Store-only 路线约 **13–18 人日**（含 2–3 人日技术验证 Spike）；再加 Inno sparse 路线 **+5–8 人日**；ARM64 另 **+2–3 人日**。
6. **Win10 投入建议：维护为主**。Win10 已于 2025-10-14 结束支持（消费级 ESU 到 2026-10），
   新式菜单在 Win10 上不存在，Win10 只需保证经典菜单回归通过（§6.6 清单）。

---

## 1. 目标与范围

| 项目 | 内容 |
|---|---|
| 目标 | Win11 桌面空白处右键 → **主菜单（新式）里直接出现带 DeskOrder 图标的入口**，悬浮出二级/三级菜单（与经典菜单同构：管理分区 / 全部显示 / 全部最小化 / 全部隐藏 / 新建 ▸ 分区、快捷栏、组合分区、分区坞、时钟、日历、便签、播放器、插件组件）。 |
| 不在本期 | 文件/文件夹（`*`、`Directory`）的右键菜单；开始菜单/任务栏菜单；Win10 新式菜单（不存在）。 |
| 复用 | 动作执行**完全复用**现有 `--deskorder-menu=<action>` + IPC 队列 + 单实例转发管线，新式菜单只负责「渲染 + 触发」。 |
| 开关 | 设置里保留/扩展「桌面右键菜单」开关；建议增加「样式」三态：**自动 / 经典 / 新式**（默认自动）。 |

---

## 2. 现状（经典菜单）与本次修正

### 2.1 已交付的经典菜单

- 注册位置：`HKCU\Software\Classes\DesktopBackground\Shell\DeskOrder`（用户级，免管理员）。
- 二级/三级：空 `SubCommands` + `shell` 子键（Win7 起通用写法）。
- 点击叶子 → `DeskOrder.exe --deskorder-menu=<action>`；已运行则写 IPC 队列 + 单实例激活事件转发。
- 语言/插件变化自动重写；Inno 卸载时 `[UninstallRun]` 清理。
- **Win11 上的表现（2026-10 之后变了）**：26H2 起主右键菜单不再有「显示更多选项」，传统项改为
  **Shift + 右键**才出现；更早的 Win11（21H2–25H2）在「显示更多选项」里。
  实测（本机 Win11 26H2 build 26300）：程序化枚举桌面背景 `IContextMenu`，顶层**确实有 `DeskOrder` 项**，
  说明注册有效、只是入口被新版 UI 隐藏到 Shift 菜单里——这正是需要新式菜单的根本原因。

### 2.3 2026-10 更新（KB5127936，25H2/26H2）对右键菜单的影响 —— 请以此为准

官方 Release Preview 说明（2026-10-16，随后进入 26H2 GA）：

- 新的资源管理器右键菜单：更快、更简洁、**可定制**；
- 菜单底部新增「**自定义菜单**」，可打开设置页：开关内置命令、**选择应用扩展出现在主菜单还是子菜单、
  或隐藏应用扩展子菜单**、把剪切/复制/粘贴等改为直接显示、把属性移到底部；
- **看更多选项：按住 Shift 再右键桌面**（不再有「显示更多选项」条目）。

对本项目的含义：

| 之前假设 | 26H2 现实 | 结论 |
|---|---|---|
| Win11 用户可在「显示更多选项」里找到 DeskOrder | 26H2 没有该条目；需 Shift+右键 | 经典菜单在 26H2 上基本不可发现（新用户找不到） |
| 新式菜单是「体验优化」 | 26H2 的「应用扩展」区域是第三方命令的主入口，且用户可把它放回主菜单 | **新式菜单优先级上调：Win11 26H2+ 想被看到，基本必须做** |
| — | 25H2 也在 2026-10 更新中获得同样改动（渐进推送） | 版本判断别写死 build；用「Shift+右键」文案兜底 |

### 2.4 级联深度限制与当前实现（2026-12-05 真机实测）

- **实测结论：Windows 传统菜单的注册表静态级联只支持一级子菜单。**
  我们的一级→二级（DeskOrder → 管理/显示/最小化/隐藏/新建）正常渲染；
  但「新建」的第三级在下列两种写法下都不渲染：
  1. `<new>` + 空 `SubCommands` + `shell` 子键（Win7 起通用写法）；
  2. `<new>` + `ExtendedSubCommandsKey` 子键 + `Shell` 子键（官方「级联里再级联」写法）。
- 结论：**注册表静态级联做不到「悬停三级」**。真正的多级悬停需要 COM shell 扩展
  （进程内 `IExplorerCommand::EnumSubCommands`，经 `ExplorerCommandHandler` 注册到经典菜单）。
- 因此当前实现改为：注册表菜单保持两级，**「新建」是叶子动作 `new-menu`**——点击后由 App
  在光标处弹出应用内子菜单（原生风格/统一主题），里面再列分区、快捷栏、组合分区、分区坞、
  时钟、日历、便签、播放器、插件组件（动态），并复用同一套动作分发。
  用户可见结果：多一次点击，但功能与分组都在，且 Win10/Win11 全版本一致。
  应用内子菜单在弹出时带一层**全屏透明遮罩**：点菜单外任意位置 / 按 Esc 即关闭
  （桌面菜单唤起时应用通常不在前台，WPF ContextMenu 单独打开拿不到鼠标捕获，会「点空白关不掉」）。
- 后续若要「原生悬停三级」：与 §3 的新式菜单计划**共用同一个原生 DLL**
  （同一个 `IExplorerCommand` 实现，既可作为经典菜单的 `ExplorerCommandHandler`，
  也可打包进 MSIX 供 Win11 新式菜单使用）。

### 2.2 本次已完成的文档对齐修正（影响 Win10 与 Win11 经典菜单）

对照官方文档复核后发现两处不一致，已在 `DesktopContextMenuService.WriteTree/BuildEntries` 修正并重新构建：

| 问题 | 原写法 | 修正后 |
|---|---|---|
| 级联父项不能有默认值 | 根项与「新建」同时写 `(默认值)` + `MUIVerb` | 级联父项**只写 `MUIVerb`**，`(默认值)` 留空（官方明确要求） |
| 三级级联（级联中再级联） | `新建` 下用空 `SubCommands` + `shell` 子键（未见于官方文档的嵌套用法） | `新建` 改用官方支持的 **`ExtendedSubCommandsKey` 子键 + 其下 `Shell`** 写法；二级仍用通用写法 |

> ⚠️ 需真机复验：这两处修正无法在本机自动化验证（当前开发 shell 是低完整性沙箱，写 HKCU 被系统拒绝）。
> **验收动作**：运行最新 `bin\Debug` → 桌面右键（Win11 需「显示更多选项」）→ 看 DeskOrder 是否出现、
> 二级是否齐全且顺序为「管理分区 / 全部显示 / 全部最小化 / 全部隐藏 / 新建」、**「新建」三级是否展开**。
> 若三级仍不展开，备选：改为二级平铺（新建分区/新建时钟/…）或把 `新建` 的子项放回二级。

---

## 3. 新式菜单技术方案

### 3.1 硬性前提（官方要求，无法绕过）

官方文档《Add a File Explorer context menu command to a packaged desktop app》要点：

1. 用**原生 DLL** 实现 `IExplorerCommand`（含 `EnumSubCommands` 提供子命令 → 即我们的多级菜单）；
2. 包清单里：`com:Extension windows.comServer` 注册 `com:SurrogateServer`（**DLL** 由 dllhost 代理加载，避免注入 Explorer）；
3. 包清单里：`desktop4:Extension windows.fileExplorerContextMenus` + `desktop5:ItemType`
   关联目标上下文与 CLSID；
4. **应用要有包身份**：完整 MSIX，或非打包应用使用 **sparse package**（`uap10:AllowExternalContent` + 外部安装目录）。
5. `desktop5:ItemType/@Type` 取值：`*`（文件）、`Directory`（选中文件夹）、**`Directory\Background`（文件夹背景，桌面背景同属该上下文）**。
6. HTML/C# 不可行：命令运行在 Shell 集成路径，官方建议 C++；且这是**进程内 COM 服务器**（由 surrogate 宿主）。

### 3.2 为什么不能沿用现在的注册表方案

- Win11 新式菜单**只呈现「包身份 + IExplorerCommand」注册的命令**；
- 纯 `HKCU\...\DesktopBackground\Shell\*` 静态动词只进传统菜单（即现状的「显示更多选项」）；
- 因此要「主菜单可见」，包身份与原生 DLL 是**必要条件**，没有纯注册表的捷径。

### 3.3 架构设计

```
Win11 新式右键菜单
   │ 点击/渲染
   ▼
DeskOrder.ShellMenu.dll（原生 COM DLL，Rust 或 C++）
   │  ├─ GetTitle/GetIcon/GetState  ← 读取快照 JSON（语言/条目/开关）
   │  ├─ EnumSubCommands            ← 二级；「新建」子命令自身再 EnumSubCommands（三级）
   │  └─ Invoke(id)                 ← 只做一件事：启动 DeskOrder.exe --deskorder-menu=<action>
   ▼
DeskOrder.exe（现有单实例 + IPC 队列）→ 现有动作分发 ExecuteShellMenuAction
                             ▲
                    桌面端 App 启动/配置/插件变化时写快照
                             │
                 %APPDATA%\DesktopZones\ctxmenu.json（名称待定）
```

设计要点：

| 主题 | 方案 | 理由 |
|---|---|---|
| 动作执行 | **不**在 DLL 里实现业务，只 `CreateProcess("DeskOrder.exe --deskorder-menu=<action>")` | 100% 复用已交付、已验证的 CLI+IPC+单实例管线；DLL 崩溃/超时不影响业务 |
| 动态条目 | App 在启动/语言切换/插件变化/开关切换时写一个小快照 JSON（含语言、条目 id/文案、动作 id、启用位） | DLL 在 surrogate 里也能读到用户数据目录；无需读注册表、无需与运行实例 IPC 往返 |
| 语言 | 快照里带当前语言与已翻译文案 | 新式菜单在 Explorer 进程外渲染，`ms-resource` 无法覆盖我们的运行时 i18n |
| 图标 | 图标资源编进 DLL（或包内 .ico），`GetIcon` 返回 `DeskOrder.ShellMenu.dll,-101` | 官方示例即此形式；新菜单图标随命令 |
| 开关关闭 | 快照里 `enabled=false` → 根命令 `GetState=ECS_HIDDEN` | 不必反复注册/反注册包，避免 Explorer 缓存问题 |
| 多实例 | 每个动作仍是一次短命 `DeskOrder.exe` 启动（现有行为） | 与经典菜单一致；已实测 IPC 转发 |
| 幂等/更新 | DLL 版本随包/安装目录更新；不自行注册表 | 升级时随应用替换 DLL 即可 |

### 3.4 菜单树 ↔ IExplorerCommand 映射

| 菜单层级 | 实现 |
|---|---|
| 根项「DeskOrder」（图标） | 一个 `IExplorerCommand`：`GetTitle=DeskOrder`、`GetIcon`、`GetState`（开关关闭 → `ECS_HIDDEN`） |
| 二级（管理分区 / 全部显示 / 全部最小化 / 全部隐藏 / 新建） | 根命令的 `EnumSubCommands` 返回 5 个子命令（`IEnumExplorerCommand`） |
| 三级（分区 / 快捷栏 / 组合分区 / 分区坞 / 时钟 / 日历 / 便签 / 播放器 / 插件组件…） | 「新建」子命令**自身再实现** `EnumSubCommands` |
| 顺序 | 由 `IEnumExplorerCommand` 返回顺序决定（不再受注册表字母序影响） |
| 分隔线 | `IExplorerCommand::GetFlags` 返回 `ECF_SEPARATORBEFORE`（0x20）等 |

### 3.5 清单样例（草稿，Spike 时验证）

```xml
<Package
  xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
  xmlns:com="http://schemas.microsoft.com/appx/manifest/com/windows10"
  xmlns:desktop4="http://schemas.microsoft.com/appx/manifest/desktop/windows10/4"
  xmlns:desktop5="http://schemas.microsoft.com/appx/manifest/desktop/windows10/5"
  xmlns:uap10="http://schemas.microsoft.com/appx/manifest/uap/windows10/10"
  IgnorableNamespaces="com desktop4 desktop5 uap10">
  <Applications>
    <Application Id="DeskOrder" Executable="DeskOrder.exe" EntryPoint="Windows.FullTrustApplication">
      <Extensions>
        <com:Extension Category="windows.comServer">
          <com:ComServer>
            <com:SurrogateServer DisplayName="DeskOrder shell menu">
              <com:Class Id="{CLSID}" Path="DeskOrder.ShellMenu.dll" ThreadingModel="STA"/>
            </com:SurrogateServer>
          </com:ComServer>
        </com:Extension>
        <desktop4:Extension Category="windows.fileExplorerContextMenus">
          <desktop4:FileExplorerContextMenus>
            <desktop5:ItemType Type="Directory\Background">
              <desktop5:Verb Id="DeskOrderDesktopMenu" Clsid="{CLSID}"/>
            </desktop5:ItemType>
          </desktop4:FileExplorerContextMenus>
        </desktop4:Extension>
      </Extensions>
    </Application>
  </Applications>
</Package>
```

Constraints to verify in Spike:
- `desktop5` 命名空间与 `desktop4:FileExplorerContextMenus` 混用是否被当前 SDK `makeappx` 接受（文档示例即混用）；
- `Directory\Background` 是否覆盖**桌面背景**（Windows Terminal 的「在终端中打开」是强证据 -> 预期覆盖）；
- **26H2 的「应用扩展」区域**：打包命令默认落在主菜单还是应用扩展子菜单；用户在「自定义菜单」里切换后
  我们是否跟随（预期由系统处理，App 侧只需确保命令实现正确）；
- 三级嵌套是否被新式菜单 UI 支持（**最大不确定性**，见 §5）。

### 3.6 两条分发路线对比

| 维度 | A. Store / MSIX 完整包（推荐先做） | B. Inno/便携 + sparse package |
|---|---|---|
| 包身份来源 | 已有（MSIX 安装） | 额外安装一个 signed sparse MSIX（`Add-AppxPackage -ExternalLocation`） |
| 签名 | 商店自动签名（本地侧载用自签，需 Trusted People） | **必须**受信任证书（CA / Azure Trusted Signing）；自签只能开发机 |
| 系统要求 | Win11（新菜单） | sparse/external-location **Windows 10 19041+**（文档明确）；Win10 19041 以下必须跳过 |
| 安装器改动 | `make-msix.ps1` 清单加扩展 + 打包 DLL（约 0.5–1 人日） | Inno `[Run]` 注册 / `[UninstallRun]` 反注册 + 失败降级 + 证书分发（2–4 人日） |
| 应用行为影响 | 已是打包态（现状已处理） | **会引入包身份**，改变 `DataLocator.IsPackaged` 相关分支（见 §6.3） |
| 商店审核 | 需确认商店策略允许 shell 扩展（预期允许，需在认证清单里说明） | 不涉及商店 |
| 结论 | **Phase 1** | Phase 2（可选，需先拍板证书） |

### 3.7 26H2 的落点：「应用扩展」区域（推荐目标）

- 26H2 新菜单把「应用提供的命令」聚合到 **「应用扩展」子菜单**；用户可在菜单底部「**自定义菜单**」里
  选择把这些扩展放在主菜单、子菜单，或直接隐藏该子菜单；
- 因此新式命令**不一定要挤进主菜单**：按官方机制注册为 packaged `IExplorerCommand` 后，
  默认就会出现在「应用扩展」里，用户还能自己提升到主菜单——这正是 26H2 上最自然的落点；
- 经典注册表项（现行实现）**不在**这个区域里，只出现在 Shift+右键的旧菜单，
  这就是 26H2 上「菜单里找不到 DeskOrder」的原因；
- ⚠️ **P0 首要验证项**：26H2 的「应用扩展」是否**也聚合传统注册表扩展**。
  若是（即现有 DeskOrder 已出现在应用扩展里），则可能不需要原生 DLL/包身份，方案可大幅简化；
  若只聚合 packaged 命令，则按本计划执行。

---

## 4. 分阶段实施计划

> 估算基于「1 名熟悉 Win32 COM 的开发者」，单位：人日；含自测，不含等待商店审核。

### P0 — 技术验证 Spike（2–3 人日）★ 决定项目生死

| 验证项 | 通过标准 |
|---|---|
| 桌面背景是否匹配 `Directory\Background` | Win11 桌面右键主菜单/应用扩展区出现测试命令 |
| 26H2「应用扩展」默认位置与「自定义菜单」联动 | 知道默认放主菜单还是子菜单；用户切换后行为正确 |
| 三级嵌套（命令内再 `EnumSubCommands`） | 「新建」能展开三级；不支持则记录降级方案 |
| 图标（DLL 资源）与 `ECS_HIDDEN` | 图标正常；关开关后入口消失、无需重装包 |
| 本地侧载证书/TrustedPeople 流程 | 开发机可 `Add-AppxPackage` 并生效 |
| Store 认证风险 | 查 Partner Center / 商店策略，确认 shell 扩展可上架 |
| 输出 | `docs/spike-win11-shellmenu.md`：结论 + 最小工程骨架 + 失败降级路径 |

### P1 — 原生 Shell DLL（4–6 人日）

- 新建 `DeskOrder.ShellMenu/`（C++ `IExplorerCommand` + `IEnumExplorerCommand` + `DllGetClassObject`）；
- 读快照 JSON（轻量解析，不在菜单渲染路径做重活；文件缺失/损坏 → `ECS_HIDDEN` 降级）；
- 文案/图标/顺序/隐藏；`Invoke` 只 `CreateProcess`；
- 单元可测的纯逻辑抽出来（条目解析、动作映射、GetState 判定）。

### P2 — 应用侧配套（2–3 人日）

- 新增 `CtxMenuSnapshotService`（写 `ctxmenu.json`）：开关、语言、插件组件动态条目、exe 路径；
- 设置页「桌面右键菜单」扩展为「样式：自动 / 经典 / 新式」+ 状态提示（新式不可用时灰显说明）；
- 门控逻辑：`OS build >= 22000` 且 `HasRealPackageIdentity` 才写新式快照/启用新式；
- 共存策略：Win11 新式生效时是否还保留经典注册表项（建议：**保留开关**，见 §7 决策点 3）。

### P3 — 打包/构建（1.5–2 人日）

- `packaging/msix/AppxManifest.template.xml` 加 COM/菜单扩展；
- `make-msix.ps1`：把 `DeskOrder.ShellMenu.dll` 拷进包、校验存在；`release.yml` 加 C++ 构建步骤；
- 版本/CLSID 常量管理；`obj`/产物清理。

### P4 —（可选）Inno sparse package（5–8 人日，含证书流程）

- 生成身份包（`ProcessorArchitecture=neutral`、`uap10:AllowExternalContent`）；
- Inno 安装时按 OS 版本门控注册、卸载反注册；
- **应用身份兼容改造**（§6.3）：区分「完整 MSIX」与「sparse 身份」，避免便携模式/数据落点/经典菜单被错误禁用；
- 失败降级：注册失败自动回退经典菜单（写日志，不打断安装）。

### P5 — 测试矩阵与发布（3–4 人日）

Win11 21H2 / 22H2 / 23H2 / 24H2 / 25H2 ×（Store MSIX / 侧载 MSIX / Inno / 便携）×（全新装 / 覆盖升级 / 卸载重装）×（中文 / 英文 / 第三方语言包）×（100% / 125% / 150% DPI × 多显示器）×（插件组件 0 / 1 / 多类型）。
发布：商店包与 GitHub 包先后灰发；回滚 = 关闭新式快照（`enabled=false`）→ 入口消失，无需回滚包。

**合计**：A 路线 13–18 人日；+B 路线 5–8 人日；+ARM64 2–3 人日。

---

## 5. 风险登记册（按严重度）

| # | 风险 | 可能性 | 影响 | 缓解 |
|---|---|---|---|---|
| 1 | **三级嵌套新式菜单不支持**（Ui 只渲染一层子菜单） | 中 | 中 | P0 先证；降级：二级平铺全部新建项（约 13 项） |
| 2 | 桌面背景不匹配 `Directory\Background` | 低（Terminal 先例） | 高（方案不成立） | P0 先证；否则只能保留经典菜单，本需求作废 |
| 3 | 商店审核不接受 shell 扩展 / `com:SurrogateServer` | 低-中 | 高（Store 路线失效） | 提前查策略；备选仅 GitHub MSIX/侧载（需证书） |
| 4 | 原生 DLL 架构不匹配 | 中 | 中 | x64 首发；ARM64 Windows 需 ARM64 DLL/包，否则新式菜单在 ARM64 不出现（经典菜单不受影响） |
| 5 | 图标/深色/高对比适配问题 | 中 | 低 | DLL 内做 .ico 多尺寸；Win11 支持 SVG 图标（P0 一并验证） |
| 6 | `GetTitle` 等热路径慢导致右键卡顿 | 低 | 中 | 快照预解析 + 内存缓存；禁止 IO 重活（官方明确要求） |
| 7 | Explorer 缓存导致安装/更新后不生效 | 中 | 低 | 提示「重启 Explorer/重新登录」；安装器可重启 Explorer（谨慎） |
| 8 | sparse 包身份副作用 | 高（若做 B 路线） | 高 | 见 §6.3；必须改造后再放开 |
| 9 | 双入口（新式 + 经典「显示更多选项」）重复 | 高（若保留经典） | 低 | 决策点 3：按 OS/样式二选一，或接受双入口 |
| 10 | 代码签名证书成本/流程（B 路线） | 确定 | 中 | 先按 $/年评估 Azure Trusted Signing；不做 B 路线则无此成本 |

---

## 6. Win10 影响评估

### 6.1 经典菜单在 Win10：可用性结论

- **可用**：`HKCU\Software\Classes\DesktopBackground\Shell\*` 与级联菜单机制在 Win7 起存在，
  Win10 全版本（应用最低支持 1809）均支持；且 Win10 **没有**新式菜单，入口直接出现在主右键菜单里，**体验反而比 Win11 更好**。
- 无需管理员权限；卸载由 Inno `[UninstallRun]` 清理；语言/插件变化自动重写。
- **但需真机回归**（本次修正了两处文档对齐写法，见 §2.2）：
  1. DeskOrder 入口出现、图标正确；
  2. 二级 5 项齐全且顺序正确（数字前缀已保证字母序不再打乱）；
  3. 「新建」三级展开、动态插件条目正确；
  4. 切换语言后文案跟随；开关关闭后立即消失；
  5. 便携模式（`Data\portable.flag`）下菜单指向便携 exe，移动目录后下次启动自动重写；
  6. 卸载后注册表键被清理（Inno 环境）。

### 6.2 新式菜单在 Win10：不存在

- Win10（含 22H2）没有 Win11 的新式右键菜单 UI，因此**新式菜单方案对 Win10 无收益**；
- `desktop4/desktop5:FileExplorerContextMenus` 扩展即便在 Win10 包清单里被接受，也不会产生新式入口
  （文档措辞是「appears in the Windows 11 context menu」）；**结论：Win10 统一走经典菜单，新式路径按 OS 版本门控，不要在 Win10 注册。**

### 6.3 若给 Inno/便携版注册 sparse package：对 Win10 的副作用（必读）

sparse package 会给进程**真实包身份**，而当前代码用 `DataLocator.IsPackaged`（`GetCurrentPackageFullName`）判断打包态，后果：

| 现有分支 | 副作用 |
|---|---|
| `IsPortable => !IsPackaged && portable.flag` | **便携模式失效**：数据目录从安装目录 `Data\` 切回 `%APPDATA%\DesktopZones`（用户数据「看起来丢了」） |
| `DesktopContextMenuService.Apply()` 打包态直接跳过 | **经典菜单在 Win10 直接消失**（因为 WindowsApps 包态禁止写真实 HKCU 的假设） |
| `UpdateService.IsRunningPackaged/IsStorePackage` | 更新渠道判断可能误判（非 Store 包身份需单独识别） |
| 数据虚拟化 | sparse 包声明 `unvirtualizedResources` 后写文件/注册表走真实路径，但**是否 100% 等同非打包进程**需 Spike 验证 |

**因此 B 路线必须先做应用侧改造**（新增 `HasPackageIdentity` / `IsFullMsixPackage` / `IsSparseIdentity` 三态，
`IsPortable`、经典菜单写入、更新渠道分别按三态判断），并提供「身份注册失败 → 回退经典菜单」降级。
**在改造完成前，禁止在 Win10（或任何系统）给 Inno 版注册 sparse package。**

### 6.4 现状缺口：Store/MSIX 版在 Win10 没有桌面菜单

当前 `DesktopContextMenuService` 对打包态主动跳过经典菜单（注册表会被包虚拟化，Explorer 读不到）。
所以：
- **Win11 商店版**：本期计划解决（新式菜单）；
- **Win10 商店版**：既没有新式菜单 UI，又因虚拟化无法写经典菜单 → **维持无桌面菜单**；
  如需覆盖，只能评估 `desktop6:RegistryWriteVirtualization disabled`（商店版 `-ForStore` 目前刻意移除
  `unvirtualizedResources`，且需商店审批），不建议为此开特例。文档中如实说明即可。

### 6.5 Win10 生命周期与投入建议

- Win10 常规支持已于 **2025-10-14** 结束；消费级 ESU 最晚到 **2026-10**。当前是 2026-12，Win10 已属维护期。
- 建议：**Win10 只做经典菜单回归 + 必要兼容修复**，不再为 Win10 增加新 UI；
- Win10 的 `SubCommands`/`MUIVerb` 行为稳定，回归成本低；所有新式菜单代码不进入 Win10 执行路径。

### 6.6 Win10 专项测试矩阵（经典菜单）

| 维度 | 取值 |
|---|---|
| 版本 | Win10 1809 / 21H2 / 22H2（有条件的 1909/2004） |
| 安装形态 | Inno 安装 / 便携 /（商店版：预期无菜单，确认不报错） |
| DPI | 100% / 125% / 150%，多显示器不同缩放 |
| 语言 | 中文 / English / 安装第三方语言包 |
| 插件 | 无插件 / 有插件组件（动态三级条目）/ 插件启用停用（菜单自动重写） |
| 边界 | 开关关闭、重启器、Explorer 重启、卸载、覆盖升级、便携目录移动 |
| 预期 | 经典菜单所有项可见可用；点击动作正确；无新增报错日志 |

---

## 7. 需要拍板的决策点

1. **做不做新式菜单？**（若 P0 证实「桌面背景不支持」，则本需求不成立，只保留经典菜单。）
2. **首期范围**：只做 Store/MSIX，还是同时做 Inno sparse（需受信任证书）？
3. **Win11 共存策略**：新式生效时是否还保留经典入口（会重复出现在「显示更多选项」）？
   建议：设置里提供 `自动 / 经典 / 新式`，自动 = Win11 22H2+ 且具备真实包身份时用新式，其余经典。
4. **三级还是平铺**：取决于 P0；若三级不支持，接受「新建」平铺到二级吗？
5. **ARM64**：本版本是否覆盖（需要 ARM64 DLL/包）？不覆盖则文档标注「ARM64 走经典菜单」。
6. **证书预算**（若做 B 路线）：Azure Trusted Signing / CA 代码签名证书的年费与续期流程。

---

## 8. 参考文档

- 打包应用接入 File Explorer 右键命令（含 `Directory\Background`、`IExplorerCommand`、`com:SurrogateServer`、sparse package）：
  <https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/integrate-packaged-app-with-file-explorer>
- 打包扩展总览（`windows.fileExplorerContextMenus`）：<https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/desktop-to-uwp-extensions>
- `desktop5:ItemType` / `desktop4:FileExplorerContextMenus` schema：
  <https://learn.microsoft.com/en-us/uwp/schemas/appxpackage/uapmanifestschema/element-desktop5-itemtype>
- 用外部位置授予包身份（sparse package，`AllowExternalContent` 需 10.0.19041+）：
  <https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/grant-identity-to-nonpackaged-apps>
- 经典级联菜单（`SubCommands` / `ExtendedSubCommandsKey` / 级联父项默认值必须留空）：
  <https://learn.microsoft.com/en-us/windows/win32/shell/context-menu-handlers>
  <https://learn.microsoft.com/en-us/windows/win32/shell/how-to-create-cascading-menus-with-the-extendedsubcommandskey-registry-entry>
- Windows 11 26H2 / 25H2 右键菜单大改（KB5127936，2026-10-16；"hold down Shift and right-click your desktop"、
  「应用扩展」子菜单与「自定义菜单」）：
  <https://learn.microsoft.com/en-us/windows-insider/release-notes/release-preview-24h2-25h2/build-26200-9807-26300-9807>
- Windows 11 版本与 build 对照（26H2 = build 26300）：
  <https://learn.microsoft.com/en-us/windows/release-health/windows11-release-information>
- `IExplorerCommand` / `IEnumExplorerCommand`：
  <https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-iexplorercommand>
  <https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-ienumexplorercommand>
