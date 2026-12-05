; DeskOrder 安装脚本（Inno Setup 6）
; 调用方式: ISCC.exe packaging\inno\DeskOrder.iss /DAppVersion=x.y.z
; 产物: releases\DeskOrder-win-Setup.exe —— 文件名固定不带版本号，
;       配合 GitHub releases/latest/download/ 链接永远拿到最新版。
; 交互安装: 用户可选路径（默认 %LocalAppData%\Programs\DeskOrder，无需管理员），
;           目录自动创建；静默升级: /SILENT /DIR=<原路径>，装完自动重启应用。

#define MyAppName "DeskOrder"
#define MyAppPublisher "Three Freezen"
#ifndef AppVersion
#define AppVersion "0.0.0"
#endif

[Setup]
AppId={{8D6B4B39-6A21-4E7A-9C33-2D0F1A55E7B1}}
AppName={#MyAppName}
AppVersion={#AppVersion}
AppPublisher={#MyAppPublisher}
WizardStyle=modern
; 免管理员：装到用户目录（VS Code 用户版同款位置），路径在向导里可改
PrivilegesRequired=lowest
DefaultDirName={userpf}\{#MyAppName}
DirExistsWarning=no
DisableProgramGroupPage=yes
OutputDir=..\..\releases
OutputBaseFilename=DeskOrder-win-Setup
Compression=lzma2/max
SolidCompression=yes
; 升级时等待旧实例退出（我们的单实例互斥体名），再覆盖文件
CloseApplications=yes
AppMutex=DeskOrder_SingleInstance
SetupIconFile=..\..\Resources\Icons\DesktopZones.ico
UninstallDisplayIcon={app}\App\Resources\Icons\DesktopZones.ico

[Languages]
Name: "chinese"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; \
    GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; ponytail 2026-12-05: 程序本体放进 {app}\App\，根目录只留 App\ / Data\ / 卸载器 / 标记文件。
Source: "..\..\publish\*"; DestDir: "{app}\App"; \
    Flags: recursesubdirs createallsubdirs ignoreversion

[InstallDelete]
; 兜底清理「旧平铺布局」的残留（1.2.4 及以前把 publish 输出直接铺在 {app}）。
; 正常升级时旧卸载器会先跑并删掉这些文件；这里覆盖卸载器没跑 / 卸载失败 / 手动覆盖安装 /
; 半旧半新这几种情况。Check: LegacyFlatLayout 只在「安装根确实是我们自己的」时才清理
; （有 .deskorder-root 标记，或旧版 DeskOrder.exe/DeskOrder.dll）—— 避免用户把安装目录
; 选在共享文件夹时误删别人的同名文件；不匹配 {app}\Data 与 {app}\Presets。
Type: filesandordirs; Name: "{app}\App"
Type: files; Name: "{app}\DeskOrder*"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\i18n"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\Resources"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\cs"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\de"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\es"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\fr"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\it"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\ja"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\ko"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\pl"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\pt-BR"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\ru"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\tr"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\zh-Hans"; Check: LegacyFlatLayout
Type: filesandordirs; Name: "{app}\zh-Hant"; Check: LegacyFlatLayout
; 旧自包含发布平铺在根目录的运行时 / 框架 / 原生库。
; ponytail 2026-12-05 补：1.2.5 只清了 DeskOrder*，这 240+ 个文件留给应用侧清理；
; 而应用侧又因为 DeskOrder.exe 先被删掉而没触发，结果它们全部留在安装根。
Type: files; Name: "{app}\System.*.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\Microsoft.*.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\mscor*.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\mscordaccore_*.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\coreclr.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\clr*.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\host*.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\Presentation*.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\WindowsBase.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\UIAutomation*.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\ReachFramework.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\Accessibility.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\DirectWriteForwarder.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\PenImc_cor3.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\wpfgfx_cor3.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\vcruntime140_cor3.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\D3DCompiler_47_cor3.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\createdump.exe"; Check: LegacyFlatLayout
Type: files; Name: "{app}\WinRT.Runtime.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\msquic.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\netstandard.dll"; Check: LegacyFlatLayout
Type: files; Name: "{app}\preset_debug.log"; Check: LegacyFlatLayout
Type: files; Name: "{app}\preview-*.log"; Check: LegacyFlatLayout

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\App\DeskOrder.exe"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\App\DeskOrder.exe"; \
    Tasks: desktopicon

[UninstallDelete]
; 安装根标记不在 [Files] 清单里，卸载时手工清一次（数据 Data\ 仍然保留）。
Type: files; Name: "{app}\.deskorder-root"

[UninstallRun]
; ponytail 2026-12-05: 桌面右键菜单键由应用自己写/删（HKCU\Software\Classes\DesktopBackground\
; Shell\DeskOrder，用户级、无需管理员）。正常关闭开关会删，但「卸载时应用没再启动过」的
; 情况没人清，这里兜底删一次；reg delete 的键不存在时 /f 也只是返回错误码，不影响卸载。
Filename: "{sys}\reg.exe"; Parameters: "delete ""HKCU\Software\Classes\DesktopBackground\Shell\DeskOrder"" /f"; \
    Flags: runhidden; RunOnceId: "CleanDesktopContextMenu"

[Run]
; 正常安装：向导最后的“立即运行”勾选项（静默升级时跳过）
Filename: "{app}\App\DeskOrder.exe"; Description: "{cm:LaunchProgram,{#MyAppName}}"; \
    Flags: nowait postinstall skipifsilent
; 静默升级（应用内更新）完成后自动重启应用
Filename: "{app}\App\DeskOrder.exe"; Flags: nowait runasoriginaluser; Check: SilentUpgrade

[Code]
// ── ponytail 2026-08-29: 应用数据保存位置选择 ──
// 全新交互安装时,向导在目录页之后让用户二选一:
//   • 系统 AppData(推荐) — %APPDATA%\DesktopZones,更新/卸载不触碰,权限最稳;
//   • 软件安装文件夹(便携模式) — 安装目录\Data,数据随软件目录整体移动/拷贝。
// 选便携 → ssPostInstall 写 安装目录\Data\portable.flag;应用端 DataLocator 据此
// 落点并自动把 AppData 里的既有用户数据(config/Notes/Presets/lang)搬进 Data。
// 升级(交互或 /SILENT)跳过本页且不触碰 Data —— 模式一经选择跨升级保持。
// Data 目录不在 [Files] 清单内,卸载时 Inno 不会删除(用户数据保留)。
var
  DataPage: TInputOptionWizardPage;
  IsUpgradeInstall: Boolean;

// Check: 参数只能引用 [Code] 里自定义的函数，这里包一层内置的 WizardSilent。
function SilentUpgrade: Boolean;
begin
  Result := WizardSilent;
end;

// [InstallDelete] 的 Check：只在「安装根确实是 DeskOrder 自己的目录」时才清理。
//   · {app}\.deskorder-root 标记 —— 1.2.5 及以后的安装器写入（升级到更新版本时已存在）；
//   · 旧平铺布局的 DeskOrder.exe / DeskOrder.dll —— 1.2.4 及以前安装在根目录。
//
// ponytail 2026-12-05 关键修复：Check 必须「只判定一次并缓存」。InstallDelete 是**按条目
// 顺序逐条**执行 + 逐条求值 Check 的 —— 旧版写法里 `{app}\DeskOrder*` 那条先把
// DeskOrder.exe/.dll 删掉，后面 i18n / 语言目录 / 运行时文件各条的 Check 就都变成 false，
// 整批都被跳过（1.2.4→1.2.5 实测：240+ 运行时文件、15 个目录全留在安装根）。
// 第一次求值发生在任何删除之前，此处做快照即可保证所有条目口径一致。
var
  LegacyFlatDone: Boolean;
  LegacyFlatDetected: Boolean;

function LegacyFlatLayout: Boolean;
begin
  if not LegacyFlatDone then
  begin
    LegacyFlatDone := True;
    LegacyFlatDetected := FileExists(ExpandConstant('{app}\.deskorder-root'))
                       or FileExists(ExpandConstant('{app}\DeskOrder.exe'))
                       or FileExists(ExpandConstant('{app}\DeskOrder.dll'));
  end;
  Result := LegacyFlatDetected;
end;

// 同一 AppId 已安装过（升级/重装）时，先静默卸载旧版本，避免
// “电脑中已存在该软件”弹窗打断 /SILENT 的应用内升级流程。
// 用户数据不受卸载影响:标准模式在 %APPDATA%\DesktopZones,便携模式在 安装目录\Data。
function InitializeSetup(): Boolean;
var
  Uninst: String;
  Res: Integer;
begin
  Result := True;
  IsUpgradeInstall := False;
  if RegQueryStringValue(HKCU,
      'Software\Microsoft\Windows\CurrentVersion\Uninstall\{{8D6B4B39-6A21-4E7A-9C33-2D0F1A55E7B1}_is1',
      'UninstallString', Uninst) then
  begin
    IsUpgradeInstall := True;
    Uninst := RemoveQuotes(Uninst);
    Exec(Uninst, '/SILENT /NORESTART', '', SW_SHOW, ewWaitUntilTerminated, Res);
  end;
end;

procedure InitializeWizard();
begin
  DataPage := CreateInputOptionPage(wpSelectDir,
      '应用数据保存位置', '选择 DeskOrder 用户数据(设置/分区/预设/便签)的保存位置。',
      '系统 AppData 为推荐选项。切换为便携模式后,数据会自动迁移到所选文件夹。', True, False);
  DataPage.Add('系统 AppData(推荐)— %APPDATA%\DesktopZones');
  DataPage.Add('软件安装文件夹(便携模式)— 安装目录\Data,可随软件目录整体移动');
  DataPage.Values[0] := True;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  // 升级/静默安装跳过选择页 — 维持既有数据位置(便携标记不被触碰)。
  if DataPage <> nil then
    if PageID = DataPage.ID then
      Result := IsUpgradeInstall or WizardSilent;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  FlagPath: String;
begin
  if CurStep <> ssPostInstall then Exit;

  // ponytail 2026-12-05: 安装根标记。程序本体在 {app}\App\，应用启动时 AppPaths 就是靠
  // 这个标记 + unins000.exe 认出「安装根」，别删。便携 zip 里同样带一份同格式标记。
  SaveStringToFile(ExpandConstant('{app}\.deskorder-root'), 'layout=2', False);

  FlagPath := ExpandConstant('{app}\Data\portable.flag');
  // 仅全新交互安装处理模式切换;升级/静默安装永不触碰 Data(模式保持)。
  if (not IsUpgradeInstall) and (not WizardSilent) then
  begin
    if DataPage.Values[1] then
    begin
      // 便携模式:创建 Data 并写标记 — 应用首启自动迁移 AppData 既有数据。
      if not ForceDirectories(ExpandConstant('{app}\Data')) then
        MsgBox('创建便携数据文件夹失败,应用将改用系统 AppData 保存数据。',
            mbCriticalError, MB_OK);
      SaveStringToFile(FlagPath, 'portable', False);
    end
    else if FileExists(FlagPath) then
    begin
      // 全新安装选回标准模式:清掉可能残留的旧标记(如上一任便携安装的遗留)。
      DeleteFile(FlagPath);
    end;
  end;
end;
