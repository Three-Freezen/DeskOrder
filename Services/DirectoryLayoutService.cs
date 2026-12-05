using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using DesktopZones.Helpers;

namespace DesktopZones.Services;

/// <summary>
/// ponytail 2026-12-05: 安装 / 数据目录整理服务。
///
/// 背景：旧版本把自包含发布产物（246 个运行时文件）平铺在安装根，用户数据 Data\ 和诊断日志
/// 也混在同一层。新布局把程序本体收进 <c>{app}\App\</c>（见 <see cref="AppPaths"/>）。
///
/// 本服务负责「升级后自动整理」，原则：
///  1) 幂等 —— 整理结果写 <c>{DataRoot}\layout.json</c>（含 SchemaVersion），版本已是最新就直接跳过；
///  2) 只做白名单动作 —— 只处理「与 App\ 内同名」的旧平铺文件、已知语言目录、已知诊断日志名；
///     不认识的文件一律不碰；Data\ 与 Presets\ 里的用户数据永不删除；
///  3) 可回滚 —— 旧程序文件不直接删，先移进 <c>{installRoot}\_legacy-backup-&lt;时间戳&gt;\</c>，
///     并只保留一版（下次启动清掉更早的备份）；诊断日志可再生，直接删；
///  4) 不阻塞启动 —— 所有步骤 try/catch 包裹，失败只记日志；连续失败 3 次后写入
///     <c>layout.failed</c> 并停止重试，避免每次启动都干一遍；
///  5) 可测试/可排障 —— <c>--organize</c> / <c>--organize-dry-run</c> 两个开关走同一套逻辑，
///     dry-run 只列动作不落盘；<c>--data-root</c> 隔离模式整体跳过。
///
/// 触发点：<see cref="DataLocator.Initialize"/>（任何 ConfigService / 日志读取之前）——
/// 先 <see cref="RepairPortableFlagIfUnambiguous"/> 补便携标记，再 <see cref="EnsureLayout"/> 做整理。
/// </summary>
public static class DirectoryLayoutService
{
    const string LayoutFileName = "layout.json";
    const string FailedFileName = "layout.failed";
    const string ReportFileName = "organize-report.txt";
    const string BackupPrefix = "_legacy-backup-";
    const int MaxFailedAttempts = 3;

    /// <summary>旧版直接铺在安装根的诊断日志：可再生，整理时直接删（不进备份）。</summary>
    static readonly string[] StrayLogNames =
    {
        "preset_debug.log", "preview-out.log", "preview-err.log",
        "debug.log", "debug_clock.log",
    };

    /// <summary>安装根里必须保留的文件名（卸载器/标记/说明/许可证）。</summary>
    static readonly string[] ProtectedRootFileNames =
    {
        AppPaths.UninstallerName, "unins000.dat", "unins000.msg",
        AppPaths.RootMarkerName, "README.md", "README.en.md", "README.txt", "LICENSE", "NOTICE",
    };

    /// <summary>旧布局平铺的语言卫星程序集目录名。</summary>
    static readonly string[] CultureDirectoryNames =
    {
        "cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "tr", "zh-Hans", "zh-Hant",
    };

    /// <summary>自测台/本地 CLI（--organize-dry-run）用：本次进程跳过自动整理。</summary>
    public static bool SuppressAutoRun { get; set; }

    /// <summary>最近一次整理的结果（含 dry-run），供 CLI 写报告 / 将来的设置页展示。</summary>
    public static IReadOnlyList<string> LastReport => _lastReport;
    static readonly List<string> _lastReport = new();

    // ─────────────────────────────────────────────────────────────────────
    //  Phase 0：Root 求值之前的便携标记确认
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 便携模式判定依赖 <c>{installRoot}\Data\portable.flag</c>。程序目录从「平铺在安装根」
    /// 变成「安装根\App\」的过渡版本里，标记可能因为卸载器没跑而被误判成标准模式
    /// （应用会改读 %APPDATA%，用户看起来就是配置「消失」）。这里只在**没有歧义**时补写：
    ///   · 安装根\Data 里有 config.json（确实是便携数据）；
    ///   · 标准模式落点 %APPDATA%\DesktopZones 里没有 config.json（用户没有在用标准模式）；
    ///   · 当前确实没有 flag、非打包、非 --data-root 隔离。
    /// 三个条件缺一不可 —— 宁可交给用户手动处理，也不擅自切换数据落点。
    /// </summary>
    public static void RepairPortableFlagIfUnambiguous()
    {
        if (OverrideActive() || DataLocator.IsPackaged) return;

        var portableDataRoot = Path.Combine(AppPaths.InstallRoot, "Data");
        var flagPath = DataLocator.PortableFlagPath;
        try
        {
            if (File.Exists(flagPath)) return;
            if (!File.Exists(Path.Combine(portableDataRoot, "config.json"))) return;

            var standardConfig = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DesktopZones", "config.json");
            if (File.Exists(standardConfig)) return;

            Directory.CreateDirectory(portableDataRoot);
            File.WriteAllText(flagPath, "portable");
            DzTrace.Always("[Layout] 便携标记缺失但安装根 Data 有用户数据，已补写 portable.flag");
        }
        catch (Exception ex)
        {
            DzTrace.Always("[Layout] 便携标记修复失败（忽略）: " + ex.Message);
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    //  入口：启动时自动整理 / CLI 强制整理
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>启动时自动调用（幂等）：布局版本已是最新、或连续失败过多时直接返回。
    /// --data-root 隔离模式（自测台）整体跳过：整理会碰安装目录/数据根，自测台不碰真实目录。
    /// 注意：布局版本已是最新时仍会做一次「残留补扫」—— 1.2.5 曾经因为安装器先删掉
    /// 证据文件而漏清一整个安装根的运行时文件，用户不该等到再下一个版本才被收拾干净。</summary>
    public static void EnsureLayout()
    {
        if (SuppressAutoRun || OverrideActive()) return;
        try
        {
            var marker = TryReadMarker();
            CleanupOldBackups();
            if (marker != null && marker.SchemaVersion >= AppPaths.LayoutSchemaVersion)
            {
                if (HasLegacyFlatResidue()) Run(dryRun: false);
                return;
            }
            if (ReadFailedAttempts() >= MaxFailedAttempts) return;
            Run(dryRun: false);
        }
        catch (Exception ex)
        {
            DzTrace.Always("[Layout] 自动整理异常（忽略）: " + ex.Message);
        }
    }

    /// <summary>CLI 强制整理：<c>--organize</c> / <c>--organize-dry-run</c>。
    /// 返回报告文本（同时写进数据根目录的 organize-report*.txt）。</summary>
    public static string RunCli(bool dryRun)
    {
        // 便携标记修复在 DataLocator.Initialize 里已按自动流程做过；CLI 里再按需补一次，
        // 这样 --organize 在旧安装目录上也能一次跑完。
        try { RepairPortableFlagIfUnambiguous(); } catch { }
        var report = Run(dryRun: dryRun);
        var text = string.Join(Environment.NewLine, report);
        try
        {
            var name = dryRun ? "organize-report-dryrun.txt" : ReportFileName;
            var dir = DataLocator.Root;
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, name),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] installRoot={AppPaths.InstallRoot}" +
                Environment.NewLine + text);
        }
        catch { }
        return text;
    }


    // ─────────────────────────────────────────────────────────────────────
    //  主流程
    // ─────────────────────────────────────────────────────────────────────

    static List<string> Run(bool dryRun)
    {
        var report = new List<string>();
        _lastReport.Clear();

        void Add(string line)
        {
            report.Add(line);
            _lastReport.Add(line);
            DzTrace.Always("[Layout] " + line);
        }

        var root = DataLocator.Root;
        try { Directory.CreateDirectory(root); } catch { }
        var markerPath = Path.Combine(root, LayoutFileName);

        Add($"整理开始（schema<={AppPaths.LayoutSchemaVersion}, dryRun={dryRun}）：");
        Add($"  安装根 = {AppPaths.InstallRoot}");
        Add($"  程序目录 = {AppPaths.BaseDirectory}");
        Add($"  数据根 = {root}（便携={DataLocator.IsPortable}, 打包={DataLocator.IsPackaged}）");

        // 备份只留最新一版（自动路径在 EnsureLayout 里已先跑过一次，重复调用无害）。
        // dry-run 不落盘：只把「将会被清掉的旧备份」列出来。
        if (dryRun) ListStaleBackups(Add);
        else
        {
            try { CleanupOldBackups(); }
            catch { /* 备份清理失败不影响整理 */ }
        }

        var errors = new List<string>();
        if (!OverrideActive())
        {
            try { CleanupLegacyFlatInstall(dryRun, Add); }
            catch (Exception ex) { errors.Add("程序文件清理: " + ex.Message); }
            try { CleanupStrayDiagnostics(dryRun, Add); }
            catch (Exception ex) { errors.Add("诊断日志清理: " + ex.Message); }
            try { MigrateLegacyPresets(dryRun, Add); }
            catch (Exception ex) { errors.Add("旧预设迁移: " + ex.Message); }
        }
        else
        {
            Add("  --data-root 隔离模式：跳过安装目录相关步骤。");
        }

        // 安装根标记兜底：安装器正常会写；旧版升级 / 手工迁移后缺失时补一份，
        // AppPaths 后续靠「标记 or unins000.exe」找安装根都稳。
        try
        {
            if (dryRun)
            {
                if (NeedsRootMarker())
                    Add($"  [dry] 补写安装根标记: {AppPaths.RootMarkerPath}");
            }
            else
            {
                EnsureRootMarker(Add);
            }
        }
        catch (Exception ex) { errors.Add("写安装根标记: " + ex.Message); }

        if (errors.Count > 0)
        {
            foreach (var e in errors) Add("  [失败] " + e);
            if (dryRun)
            {
                Add("dry-run 结束（不写标记）。");
                return report;
            }
            RecordFailure(errors);
            Add($"整理有 {errors.Count} 项失败，已记录；下次启动重试（最多 {MaxFailedAttempts} 次）。");
            return report;
        }

        if (dryRun)
        {
            DedupeReport(report);
            Add("dry-run 结束（不写标记、不移动文件）。");
            return report;
        }

        // 新建的备份此时才存在，再清一次，保证最终只留最新一版。
        try { CleanupOldBackups(); } catch { }

        try
        {
            var marker = new LayoutMarker
            {
                SchemaVersion = AppPaths.LayoutSchemaVersion,
                InstallLayout = AppPaths.IsAppSubdirLayout ? "app-subdir" : "flat",
                MigratedAtUtc = DateTime.UtcNow,
                Status = "ok",
                Report = report.Take(60).ToList(),
            };
            File.WriteAllText(markerPath, JsonSerializer.Serialize(marker, MarkerJsonOptions));
            try { File.Delete(Path.Combine(root, FailedFileName)); } catch { }
            Add($"完成：layout.json 已写入（schema={marker.SchemaVersion}）。");
        }
        catch (Exception ex)
        {
            errors.Add("写 layout.json: " + ex.Message);
            RecordFailure(errors);
            Add("  [失败] " + errors[^1]);
        }
        return report;
    }

    // ─────────────────────────────────────────────────────────────────────
    //  步骤 1：旧平铺程序文件（安装根 → 备份目录）
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 清理 1.2.4 及以前的「旧平铺布局」残留：安装根下与 App\ 内同名的文件/目录。
    ///
    /// ponytail 2026-12-05 修复：原实现要求「安装根还存在旧 DeskOrder.exe」才动手，但
    /// 1.2.5 的安装器 [InstallDelete] 会先把 DeskOrder.* 删掉（证据没了）、246 个运行时
    /// 文件又不在安装器清理范围内 → 一个安装根的旧文件永久残留，还写进了 layout.json(ok)。
    /// 现在判据改为：「从 App\ 子目录运行」+「安装根确实是我们自己的（unins000.exe 或
    /// .deskorder-root 标记）」→ 扫描安装根，只搬与 App\ 同名、或已知旧运行时版本化文件名
    /// （mscordaccore_*.dll）的文件；其余规则不变：
    ///   · 与 App\ 内同名的目录（旧 i18n\ / Resources\ / 语言目录）→ 整目录移进备份
    ///   · 已知诊断日志 → 直接删（可再生）
    ///   · Data\ / Presets\ / 备份目录 / 卸载器 / 标记 / 说明文件 → 一律不碰
    ///   · 名字对不上的未知文件 → 不碰（可能是用户自己的东西）
    /// </summary>
    static void CleanupLegacyFlatInstall(bool dryRun, Action<string> add)
    {
        if (DataLocator.IsPackaged) return;
        if (!AppPaths.IsAppSubdirLayout) return;                        // 程序目录就是安装根：运行中的文件不能动
        if (!AppPaths.IsInstalledBuild && !File.Exists(AppPaths.RootMarkerPath)) return;  // 安装根不是我们装的
        var installRoot = AppPaths.InstallRoot;
        var programDir = AppPaths.BaseDirectory;

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backupDir = Path.Combine(installRoot, BackupPrefix + stamp);
        var moved = 0;
        var deleted = 0;

        void EnsureBackup()
        {
            if (dryRun) return;
            Directory.CreateDirectory(backupDir);
        }

        // 文件
        foreach (var file in Directory.GetFiles(installRoot))
        {
            var name = Path.GetFileName(file);
            if (IsProtectedRootFile(name)) continue;
            if (File.Exists(Path.Combine(programDir, name)) || IsKnownStaleRuntimeFile(name))
            {
                EnsureBackup();
                if (dryRun)
                {
                    add($"  [dry] 旧程序文件 → 备份: {name}");
                }
                else
                {
                    var dest = Path.Combine(backupDir, name);
                    try
                    {
                        File.Move(file, dest, overwrite: false);
                        add($"  旧程序文件 → 备份: {name}");
                    }
                    catch (Exception ex)
                    {
                        add($"  [跳过] {name}: {ex.Message}");
                    }
                }
                moved++;
            }
            else if (IsStrayLog(name))
            {
                if (dryRun)
                {
                    add($"  [dry] 删除诊断日志: {name}");
                }
                else
                {
                    try
                    {
                        File.Delete(file);
                        add($"  删除诊断日志: {name}");
                    }
                    catch (Exception ex)
                    {
                        add($"  [跳过] {name}: {ex.Message}");
                    }
                }
                deleted++;
            }
        }

        // 目录（i18n / Resources / 语言卫星目录）
        foreach (var dir in Directory.GetDirectories(installRoot))
        {
            var name = Path.GetFileName(dir);
            if (name.Equals("App", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Data", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Presets", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(BackupPrefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!Directory.Exists(Path.Combine(programDir, name))) continue;

            if (dryRun)
            {
                add($"  [dry] 旧程序目录 → 备份: {name}\\");
            }
            else
            {
                try
                {
                    EnsureBackup();
                    Directory.Move(dir, Path.Combine(backupDir, name));
                    add($"  旧程序目录 → 备份: {name}\\");
                }
                catch (Exception ex)
                {
                    add($"  [跳过] {name}\\: {ex.Message}");
                    continue;
                }
            }
            moved++;
        }

        if (moved == 0 && deleted == 0)
            add("  安装根没有旧平铺残留（或已清理过）。");
        else if (!dryRun)
            add($"  旧平铺整理完成：移动 {moved} 项到 {Path.GetFileName(backupDir)}\\，删除诊断日志 {deleted} 个（备份保留一版）。");
    }

    static bool IsProtectedRootFile(string name)
    {
        foreach (var p in ProtectedRootFileNames)
            if (name.Equals(p, StringComparison.OrdinalIgnoreCase)) return true;
        return name.StartsWith("unins000", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsStrayLog(string name)
    {
        foreach (var p in StrayLogNames)
            if (name.Equals(p, StringComparison.OrdinalIgnoreCase)) return true;
        return name.StartsWith("preview-", StringComparison.OrdinalIgnoreCase)
               && name.EndsWith(".log", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 旧版运行时里「文件名带版本号、新版只保留一份」的残留文件 —— 靠「与 App\ 同名」判断
    /// 会漏掉它们。目前已知只有 CoreCLR 调试器 DAC（mscordaccore_amd64_amd64_10.0.xxxx.dll）；
    /// 只认这一种精确前缀，避免把用户自己的文件当成残留。
    /// </summary>
    static bool IsKnownStaleRuntimeFile(string name) =>
        name.StartsWith("mscordaccore_", StringComparison.OrdinalIgnoreCase)
        && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 快速判断安装根是否还有旧平铺残留（布局版本已最新时的补扫入口，正常情况 O(250) 次存在性检查）。
    /// 判据与 <see cref="CleanupLegacyFlatInstall"/> 完全一致，避免「检测说有、清理却没动」。
    /// </summary>
    static bool HasLegacyFlatResidue()
    {
        if (DataLocator.IsPackaged || !AppPaths.IsAppSubdirLayout) return false;
        if (!AppPaths.IsInstalledBuild && !File.Exists(AppPaths.RootMarkerPath)) return false;
        try
        {
            var installRoot = AppPaths.InstallRoot;
            var programDir = AppPaths.BaseDirectory;
            foreach (var file in Directory.GetFiles(installRoot))
            {
                var name = Path.GetFileName(file);
                if (IsProtectedRootFile(name)) continue;
                if (File.Exists(Path.Combine(programDir, name)) || IsKnownStaleRuntimeFile(name))
                    return true;
            }
            foreach (var dir in Directory.GetDirectories(installRoot))
            {
                var name = Path.GetFileName(dir);
                if (name.Equals("App", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Data", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Presets", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith(BackupPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (Directory.Exists(Path.Combine(programDir, name))) return true;
            }
        }
        catch
        {
            // 目录不可读等异常：当作没有残留，下次启动再试。
        }
        return false;
    }

    // ─────────────────────────────────────────────────────────────────────
    //  步骤 2：安装根 / 程序目录里不该有的诊断日志
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>删除安装根与程序目录里的已知诊断日志（数据根 logs\ 下的日志是正常的，不碰）。
    /// 开发目录（程序目录 == 安装根且没有卸载器）跳过，避免动到开发环境的临时日志。</summary>
    static void CleanupStrayDiagnostics(bool dryRun, Action<string> add)
    {
        if (DataLocator.IsPackaged) return;
        var dirs = new List<string>();
        if (AppPaths.IsAppSubdirLayout || AppPaths.IsInstalledBuild)
        {
            dirs.Add(AppPaths.InstallRoot);
            dirs.Add(AppPaths.BaseDirectory);
        }
        else
        {
            return; // 开发目录 / 旧结构便携 zip：不动
        }
        foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var name in StrayLogNames)
            {
                var path = Path.Combine(dir, name);
                if (!File.Exists(path)) continue;
                if (dir.Equals(DataLocator.LogsRoot, StringComparison.OrdinalIgnoreCase)) continue;
                if (dryRun)
                {
                    add($"  [dry] 删除诊断日志: {path}");
                    continue;
                }
                try
                {
                    File.Delete(path);
                    add($"  删除诊断日志: {path}");
                }
                catch (Exception ex)
                {
                    add($"  [跳过] {path}: {ex.Message}");
                }
            }
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    //  步骤 3：旧预设（安装根 Presets\ → 数据根 Presets\）
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>把极旧版本留在安装根的 Presets\*.json 迁进数据根（不覆盖已有文件）。</summary>
    static void MigrateLegacyPresets(bool dryRun, Action<string> add)
    {
        var legacyRoot = Path.Combine(AppPaths.InstallRoot, "Presets");
        if (!Directory.Exists(legacyRoot)) return;
        if (legacyRoot.Equals(Path.Combine(DataLocator.Root, "Presets"), StringComparison.OrdinalIgnoreCase))
            return;

        var moved = 0;
        foreach (var file in Directory.GetFiles(legacyRoot, "*.json", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(legacyRoot, file);
            var dest = Path.Combine(DataLocator.Root, "Presets", rel);
            if (File.Exists(dest)) continue;
            if (dryRun)
            {
                add($"  [dry] 旧预设 → 数据根: {rel}");
                moved++;
                continue;
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, overwrite: false);
                File.Delete(file);
                moved++;
            }
            catch (Exception ex)
            {
                add($"  [跳过] 预设 {rel}: {ex.Message}");
            }
        }
        if (moved > 0)
            add(dryRun
                ? $"  [dry] 将迁移 {moved} 个旧预设到数据根 Presets\\"
                : $"  已迁移 {moved} 个旧预设到数据根 Presets\\");

        if (dryRun) return;
        // 源目录空了就删掉（子目录由深到浅）。
        try
        {
            if (Directory.GetFiles(legacyRoot, "*", SearchOption.AllDirectories).Length == 0
                && Directory.GetDirectories(legacyRoot, "*", SearchOption.AllDirectories).Length == 0)
                Directory.Delete(legacyRoot, recursive: true);
        }
        catch { /* 残留目录无害，下次再试 */ }
    }

    // ─────────────────────────────────────────────────────────────────────
    //  安装根标记
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>是否需要补写安装根标记：安装器安装版、新（App）布局、标记缺失或内容过期。</summary>
    static bool NeedsRootMarker()
    {
        if (!AppPaths.IsInstalledBuild || !AppPaths.IsAppSubdirLayout) return false;
        try
        {
            var marker = AppPaths.RootMarkerPath;
            if (!File.Exists(marker)) return true;
            var text = File.ReadAllText(marker).Trim();
            return !text.Contains("layout=" + AppPaths.LayoutSchemaVersion, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    static void EnsureRootMarker(Action<string> add)
    {
        if (!NeedsRootMarker()) return;
        File.WriteAllText(AppPaths.RootMarkerPath, "layout=" + AppPaths.LayoutSchemaVersion);
        add($"  补写安装根标记: {Path.GetFileName(AppPaths.RootMarkerPath)}");
    }

    // ─────────────────────────────────────────────────────────────────────
    //  备份保留策略：只留最新一版
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>列出「下次整理会被清掉」的旧备份（dry-run 用，不删）。</summary>
    static void ListStaleBackups(Action<string> add)
    {
        if (DataLocator.IsPackaged || !AppPaths.IsAppSubdirLayout) return;
        try
        {
            var backups = Directory.GetDirectories(AppPaths.InstallRoot)
                .Where(d => Path.GetFileName(d).StartsWith(BackupPrefix, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var stale in backups.Skip(1))
                add($"  [dry] 清理旧备份: {Path.GetFileName(stale)}");
        }
        catch { }
    }

    static void CleanupOldBackups()
    {
        if (DataLocator.IsPackaged || !AppPaths.IsAppSubdirLayout) return;
        try
        {
            var installRoot = AppPaths.InstallRoot;
            if (!Directory.Exists(installRoot)) return;
            var backups = Directory.GetDirectories(installRoot)
                .Where(d => Path.GetFileName(d).StartsWith(BackupPrefix, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var stale in backups.Skip(1))
            {
                try
                {
                    Directory.Delete(stale, recursive: true);
                    DzTrace.Always("[Layout] 清理旧备份: " + Path.GetFileName(stale));
                }
                catch { /* 被占用就下次再清 */ }
            }
        }
        catch { }
    }

    // ─────────────────────────────────────────────────────────────────────
    //  标记 / 失败计数
    // ─────────────────────────────────────────────────────────────────────

    static bool OverrideActive() => DataLocator.OverrideRoot != null;

    /// <summary>dry-run 时同一条日志可能被「旧平铺清理」和「诊断日志清理」各列一次，去重后再输出。</summary>
    static void DedupeReport(List<string> report)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = report.Where(seen.Add).ToList();
        report.Clear();
        report.AddRange(kept);
    }

    static readonly JsonSerializerOptions MarkerJsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // 报告里有中文路径，保持可读而不是 \uXXXX。
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    sealed class LayoutMarker
    {
        public int SchemaVersion { get; set; }
        public string InstallLayout { get; set; } = "flat";
        public DateTime MigratedAtUtc { get; set; }
        public string Status { get; set; } = "ok";
        public List<string> Report { get; set; } = new();
    }

    sealed class FailedMarker
    {
        public int Attempts { get; set; }
        public DateTime LastAttemptUtc { get; set; }
        public List<string> Errors { get; set; } = new();
    }

    static LayoutMarker? TryReadMarker()
    {
        try
        {
            var path = Path.Combine(DataLocator.Root, LayoutFileName);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<LayoutMarker>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    static int ReadFailedAttempts()
    {
        try
        {
            var path = Path.Combine(DataLocator.Root, FailedFileName);
            if (!File.Exists(path)) return 0;
            return JsonSerializer.Deserialize<FailedMarker>(File.ReadAllText(path))?.Attempts ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    static void RecordFailure(List<string> errors)
    {
        try
        {
            var root = DataLocator.Root;
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, FailedFileName);
            var attempts = ReadFailedAttempts() + 1;
            File.WriteAllText(path, JsonSerializer.Serialize(new FailedMarker
            {
                Attempts = attempts,
                LastAttemptUtc = DateTime.UtcNow,
                Errors = errors,
            }, MarkerJsonOptions));
        }
        catch { }
    }
}
