using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Win32;
using DesktopZones.Helpers;

namespace DesktopZones.Services;

/// <summary>
/// 桌面右键菜单接入（HKCU，无需管理员，UI 线程使用）。
///
/// 把 DeskOrder 注册到「桌面空白处右键」菜单：根项 DeskOrder 带图标，悬浮展开二级菜单
/// （管理分区 / 全部显示 / 全部最小化 / 全部隐藏 / 新建），「新建」再展开三级菜单
/// （分区 / 快捷栏 / 组合分区 / 分区坞 / 时钟 / 日历 / 便签 / 播放器 / 插件组件动态条目）。
/// 点击叶子项 → Explorer 启动 <c>DeskOrder.exe --deskorder-menu=&lt;action&gt;</c>；
/// 动作怎么转给已在运行的实例由 App 侧负责（本服务只提供 IPC 队列的读写）。
///
/// 设计要点：
///   - 全部写下 <c>HKCU\Software\Classes\DesktopBackground\Shell\DeskOrder</c>：零管理员，随用户走；
///   - 级联菜单用 Shell 静态菜单约定：父项写空 REG_SZ 的 <c>SubCommands</c>，条目挂在其
///     <c>shell</c> 子键下（根项 → shell → new → shell，最多三级）；
///   - 每次 Apply 先 DeleteSubKeyTree 再重建：幂等，插件组件减少时不会残留旧键；
///   - 语言切换 / 插件注册变化时自动重写（订阅 LanguageChanged / PluginsChanged）；
///   - 任何注册表/IO 异常只落 <see cref="DzTrace.Always"/>，绝不抛到 UI 线程。
/// </summary>
public sealed class DesktopContextMenuService
{
    /// <summary>右键菜单传给新实例的命令行参数前缀（App 侧据此识别「菜单唤起」并转发动作）。</summary>
    public const string ActionArgPrefix = "--deskorder-menu=";

    /// <summary>根键相对 HKCU 的路径；Explorer 读取桌面背景右键菜单的位置。</summary>
    const string RootKeyPath = @"Software\Classes\DesktopBackground\Shell\DeskOrder";

    /// <summary>根菜单项的显示名（品牌名，不随界面语言变化）。</summary>
    const string MenuTitle = "DeskOrder";

    static readonly Lazy<DesktopContextMenuService> LazyInstance = new(
        () => new DesktopContextMenuService(), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>懒加载单例：首次访问时才建实例并订阅语言/插件事件。</summary>
    public static DesktopContextMenuService Instance => LazyInstance.Value;

    // 串行化整棵注册表树的重写：语言切换与插件变化可能几乎同时触发，重复写没有意义。
    readonly object _applyLock = new();
    readonly ConfigService _configService = new();

    // 上次成功写出的树签名（内容 + exe）。语言/插件状态没变时跳过落盘 ——
    // 事件风暴（批量装插件、连续切语言）下不会反复擦写注册表。
    string? _lastAppliedSignature;

    DesktopContextMenuService()
    {
        // 构造即订阅：菜单文字跟语言走、动态条目跟插件走。订阅失败也不能拖垮调用方。
        try { LocalizationService.Instance.LanguageChanged += OnLanguageChanged; }
        catch (Exception ex) { DzTrace.Always("[CtxMenu] subscribe LanguageChanged failed: " + ex.Message); }
        try { PluginService.Instance.PluginsChanged += OnPluginsChanged; }
        catch (Exception ex) { DzTrace.Always("[CtxMenu] subscribe PluginsChanged failed: " + ex.Message); }
    }

    void OnLanguageChanged(string lang) => RefreshIfEnabled();

    void OnPluginsChanged() => RefreshIfEnabled();

    /// <summary>
    /// true = 按当前语言 / 插件状态重写整棵注册表树（内容没变且键仍在时跳过写入）；
    /// false = 删除整棵树。异常只记日志，返回本次是否成功。
    /// </summary>
    public bool Apply(bool enabled)
    {
        lock (_applyLock)
        {
            try
            {
                if (!enabled)
                {
                    DeleteTree();
                    _lastAppliedSignature = null;
                    DzTrace.Always("[CtxMenu] disabled; registry tree removed");
                    return true;
                }

                // MSIX/Store 打包态：对 HKCU\Software 的写入会被重定向到包私有 hive，
                // Explorer 根本读不到；命令行里的 exe 也位于只读 WindowsApps（直接启动不受支持）。
                // 写进去只会骗自己 —— 直接跳过，并尽力清掉可能残留的包内虚拟化副本。
                if (DataLocator.IsPackaged)
                {
                    DeleteTree();
                    _lastAppliedSignature = null;
                    DzTrace.Always("[CtxMenu] packaged (MSIX) build: desktop context menu unsupported; skipped");
                    return false;
                }

                var exe = ResolveExePath();
                if (exe.Length == 0)
                {
                    DzTrace.Always("[CtxMenu] cannot resolve current exe path; skipped");
                    return false;
                }

                var entries = BuildEntries();
                var signature = exe + "\n" +
                    string.Join("\n", entries.Select(e => $"{e.KeyPath}|{e.Label}|{e.ActionId}"));
                // 内容没变且根键还在 → 什么都不做；键被外部删掉时仍会重建。
                if (string.Equals(signature, _lastAppliedSignature, StringComparison.Ordinal) && KeyExists())
                    return true;

                // 幂等：先整棵删掉再重建，动态条目减少时不会留下残键。
                DeleteTree();
                WriteTree(entries, exe);

                _lastAppliedSignature = signature;
                DzTrace.Always($"[CtxMenu] applied: {RootKeyPath} (entries={entries.Count}, exe={exe})");
                return true;
            }
            catch (Exception ex)
            {
                DzTrace.Always("[CtxMenu] apply failed: " + ex.Message);
                return false;
            }
        }
    }

    /// <summary>读配置后刷新：开关开着 → 重写；关着 → 确保整棵树已删除。
    ///
    /// ponytail 2026-12-05: 优先读**运行中的配置实例**（App.ZoneManager.GetConfig()）。
    /// ConfigService.Save 是「先更新内存、后台异步落盘」，这里若 New 一个 ConfigService 去
    /// Load()，语言切换恰好撞在落盘之前会读到旧开关（比如刚关掉菜单、切个语言又被写回来）。
    /// 拿不到 App（极早期/自测台）才退回磁盘读取。</summary>
    public void RefreshIfEnabled()
    {
        try
        {
            var live = (System.Windows.Application.Current as App)?.ZoneManager?.GetConfig();
            Apply(live?.DesktopContextMenuEnabled ?? _configService.Load().DesktopContextMenuEnabled);
        }
        catch (Exception ex)
        {
            DzTrace.Always("[CtxMenu] refresh failed: " + ex.Message);
        }
    }

    // ── 菜单树内容 ──

    /// <summary>树里的一项。<see cref="KeyPath"/> 用反斜杠分段（相对根键，如 <c>shell\10_manage</c>）。</summary>
    readonly record struct MenuEntry(string KeyPath, string Label, string? ActionId, bool HasSubCommands);

    /// <summary>按当前语言 + 插件状态组装父/子菜单条目（不含根项本身）。</summary>
    List<MenuEntry> BuildEntries()
    {
        var loc = LocalizationService.Instance;
        // ponytail 2026-12-05: 子键名带数字前缀 —— Explorer 按**子键名字母序**排菜单项，
        // 不前缀的话实际顺序是 hideall/manage/minimizeall/new/showall，与设计顺序不符。
        // 前缀只影响排序，显示文字仍由 MUIVerb/(默认值) 决定。
        //
        // ponytail 2026-12-05(二): 实测 Windows 传统菜单的**注册表静态级联只支持一级子菜单**
        // （二级正常、三级不渲染；空 SubCommands+shell 与 ExtendedSubCommandsKey 两种写法都试过）。
        // 所以「新建」不再做三级级联，而是做成叶子动作 new-menu：点它时由 App 在光标处弹出
        // 应用内菜单再选具体类型（原生悬停三级需要原生 shell 扩展，见 docs 计划文档）。
        var entries = new List<MenuEntry>
        {
            // 二级菜单：根项 SubCommands 空串 → 条目来自根键下的 shell 子键。
            new(@"shell\10_manage", loc["Tray.Manage"], "manage", false),
            new(@"shell\20_showall", loc["Sidebar.ShowAll"], "showall", false),
            new(@"shell\30_minimizeall", loc["Sidebar.MinimizeAll"], "minimizeall", false),
            new(@"shell\40_hideall", loc["Manage.FullHideAll"], "hideall", false),
            // 「新建」：叶子动作，点击后由 App 弹出子菜单（含插件组件动态项）。
            new(@"shell\50_new", loc["DesktopMenu.New"], "new-menu", false),
        };
        return entries;
    }

    // ── 注册表写出 ──

    /// <summary>建根项 + 逐条写子键。调用前必须已 DeleteTree（幂等重建）。</summary>
    static void WriteTree(List<MenuEntry> entries, string exe)
    {
        using var root = Registry.CurrentUser.CreateSubKey(RootKeyPath, writable: true);
        if (root == null) throw new InvalidOperationException("cannot create context menu root key");

        // ponytail 2026-12-05(官方文档对齐): 级联父项**不能设默认值** ——
        // Win32 文档明确要求级联菜单项的 (Default) 留空、显示名只写 MUIVerb
        // （见 "Creating Cascading Menus with SubCommands/ExtendedSubCommandsKey"）。
        // 之前默认值和 MUIVerb 都写，级联判定可能被默认值干扰，这里按文档改为只写 MUIVerb。
        root.SetValue("MUIVerb", MenuTitle, RegistryValueKind.String);
        // 空 REG_SZ 的 SubCommands = 二级菜单来自本键下的 shell 子键（静态级联菜单约定）。
        root.SetValue("SubCommands", "", RegistryValueKind.String);
        // 图标路径含空格，整体加引号；尾随 0 = 取 exe 的第 0 个图标。
        root.SetValue("Icon", $"\"{exe}\",0", RegistryValueKind.String);

        foreach (var entry in entries)
        {
            using var item = root.CreateSubKey(entry.KeyPath, writable: true);
            if (item == null) throw new InvalidOperationException($"cannot create subkey: {entry.KeyPath}");

            if (entry.HasSubCommands)
            {
                // 级联父项：只写 MUIVerb（默认值留空，见上）+ 空 SubCommands。
                item.SetValue("MUIVerb", entry.Label, RegistryValueKind.String);
                item.SetValue("SubCommands", "", RegistryValueKind.String);
                continue;
            }

            // 叶子项：静态动词的显示名既可以写默认值，也可以用 MUIVerb 覆盖 —— 两个都写同文字，
            // 兼容不同 Windows 版本/自定义菜单实现（Win10 传统菜单、Win11「显示更多选项」）。
            item.SetValue(null, entry.Label, RegistryValueKind.String);
            item.SetValue("MUIVerb", entry.Label, RegistryValueKind.String);
            using var command = item.CreateSubKey("command", writable: true);
            command?.SetValue(null, $"\"{exe}\" {ActionArgPrefix}{entry.ActionId}", RegistryValueKind.String);
        }
    }

    /// <summary>删除整棵树（不存在也不算失败 —— 开关反复切换 / 首启都是常态）。</summary>
    static void DeleteTree()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(RootKeyPath, throwOnMissingSubKey: false);
        }
        catch (Exception ex)
        {
            DzTrace.Always("[CtxMenu] delete tree failed: " + ex.Message);
        }
    }

    /// <summary>根键当前是否存在（内容没变时用来判断是否需要补写）。</summary>
    static bool KeyExists()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RootKeyPath);
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>当前进程 exe 完整路径；优先 Environment.ProcessPath，回退 BaseDirectory\DeskOrder.exe。</summary>
    static string ResolveExePath()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(path)) return path!;
        }
        catch (Exception ex)
        {
            DzTrace.Always("[CtxMenu] Environment.ProcessPath failed: " + ex.Message);
        }
        try
        {
            var fallback = Path.Combine(AppContext.BaseDirectory, "DeskOrder.exe");
            if (File.Exists(fallback)) return fallback;
        }
        catch
        {
            // 取路径失败就放弃写注册表；调用方按失败处理。
        }
        return "";
    }

    // ── IPC 动作队列（供已运行实例消费） ──
    // 之所以走文件队列而不是命名管道/窗口消息：菜单拉起的是一个全新进程，
    // 它只要在退出前把动作落盘，已在运行的实例收到激活信号后按序取走即可 ——
    // 不依赖两个进程的窗口句柄/消息循环细节，崩溃后残留的也只是一个小文件。

    static string IpcQueueDir => Path.Combine(DataLocator.Root, "ipc");

    /// <summary>把一个动作写入队列文件（供已运行实例消费）。返回是否写成功。</summary>
    public static bool EnqueueCommand(string action)
    {
        if (string.IsNullOrWhiteSpace(action)) return false;
        try
        {
            var dir = IpcQueueDir;
            Directory.CreateDirectory(dir);
            // 固定宽度 UTC 时间戳前缀 → 文件名排序即写入顺序；GUID 防同一毫秒内重名。
            var name = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)
                       + "_" + Guid.NewGuid().ToString("N") + ".cmd";
            var path = Path.Combine(dir, name);
            // 先写 .tmp 再原子改名：消费进程只枚举 *.cmd，不会读到写了一半的内容。
            var temp = path + ".tmp";
            File.WriteAllText(temp, action);
            File.Move(temp, path);
            return true;
        }
        catch (Exception ex)
        {
            DzTrace.Always("[CtxMenu] enqueue failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>按写入顺序取出并删除全部排队动作；异常逐条吞掉记日志。</summary>
    public static IReadOnlyList<string> DrainCommands()
    {
        var commands = new List<string>();
        try
        {
            var dir = IpcQueueDir;
            if (!Directory.Exists(dir)) return commands;

            var files = Directory.GetFiles(dir, "*.cmd");
            Array.Sort(files, StringComparer.Ordinal); // 时间戳前缀固定宽度 → 即写入顺序
            foreach (var file in files)
            {
                try
                {
                    var action = File.ReadAllText(file).Trim();
                    try { File.Delete(file); }
                    catch (Exception ex) { DzTrace.Always("[CtxMenu] ipc delete failed: " + ex.Message); }
                    if (action.Length > 0) commands.Add(action);
                }
                catch (Exception ex)
                {
                    DzTrace.Always($"[CtxMenu] ipc read failed ({Path.GetFileName(file)}): {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            DzTrace.Always("[CtxMenu] drain failed: " + ex.Message);
        }
        return commands;
    }
}
