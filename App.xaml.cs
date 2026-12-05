using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using DesktopZones.Helpers;
using DesktopZones.Models;
using DesktopZones.Services;
using DesktopZones.Views;

namespace DesktopZones;

public partial class App : System.Windows.Application
{
    // ponytail 2026-08-24: 全局托盘气泡通知入口。委托由 InitializeTrayIcon 注入（在那之前调用会静默 no-op）。
    public static Action<string, string>? Notify { get; internal set; }

    // ponytail 2026-08-28: 更新服务（设置页更新卡片 + 启动后台检查共用同一实例状态）。
    public static UpdateService? UpdateService { get; private set; }

    private TrayIconService? _trayIcon;
    private ZoneManager? _zoneManager;
    private ConfigService? _configService;
    private NotesService? _notesService;
    private WidgetService? _widgetService;
    private PanelService? _panelService;
    private ReminderService? _reminderService;
    private ManagementWindow? _managementWindow;
    private readonly LocalizationService _loc = LocalizationService.Instance;
    private static Mutex? _mutex;
    private static EventWaitHandle? _activateEvent;
    private static Thread? _activateThread;

    // ponytail 2026-12-05: 桌面右键菜单动作（--deskorder-menu=<action>）的待执行队列。
    // 首实例带命令启动时先攒在这里 —— new:plugwidget / new:zonebay 依赖插件注册表，
    // 启动早期执行只会静默失败；等 OnDeferredStartupWork（插件加载/分区坞初始化之后）再补跑。
    // ActivationListener 在后台线程补投的运行期命令，若启动收尾尚未完成也回灌到这个列表。
    private readonly List<string> _pendingShellMenuActions = new();
    private readonly object _pendingShellMenuActionsLock = new();
    /// <summary>启动收尾是否已完成（受 _pendingShellMenuActionsLock 保护）。</summary>
    private bool _deferredStartupDone;
    private const string SingleInstanceMutexName = "DeskOrder_SingleInstance";

    /// <summary>实际用的互斥体名。允许用环境变量 <c>DESKORDER_MUTEX</c> 覆盖 ——
    /// 开发和用户自己的安装版是两份 exe，默认共用同一个名字：先启动的那个占住，
    /// 后启动的立刻退出（看起来像"新版本启动没反应"）。自测时给个独立名字即可并行跑。</summary>
    static string InstanceMutexName =>
        Environment.GetEnvironmentVariable("DESKORDER_MUTEX") is { Length: > 0 } custom
            ? custom
            : SingleInstanceMutexName;
    private const string ActivateEventName = "DeskOrder_Activate";

    // Public accessors for live preview lookup (forward to services — windows
    // are now owned by NotesService / WidgetService / PanelService, not here)
    public PanelWindow? PanelWindow => _panelService?.Window;
    public ClockWidget? GetClockWindow(Guid id) => _widgetService?.GetClockWindow(id);
    public CalendarWidget? GetCalendarWindow(Guid id) => _widgetService?.GetCalendarWindow(id);
    public PanelService? PanelService => _panelService;
    public NotesService? NotesService => _notesService;
    public WidgetService? WidgetService => _widgetService;
    public ManagementWindow? ManagementWindow => _managementWindow;
    /// <summary>Exposed so panels can sync their field tree when a zone window
    /// mutates state directly (e.g. folder mapping toggled from the zone's ✕).</summary>
    public ZoneManager? ZoneManager => _zoneManager;

    // ── Global hotkey ──
    private const int WM_HOTKEY = 0x0312;
    private const int WM_SETTINGCHANGE = 0x001A;
    private const int HOTKEY_ID_BASE = 0x4000;
    private const int HOTKEY_ID_PANEL = 0x3FFF;
    // ponytail 2026-08-27: 全部显示/隐藏/最小化 全局热键 ID。
    private const int HOTKEY_ID_SHOW_ALL = 0x3FFD;
    private const int HOTKEY_ID_HIDE_ALL = 0x3FFC;
    private const int HOTKEY_ID_MIN_ALL = 0x3FFB;
    private readonly Dictionary<int, Guid> _hotkeyToNoteId = new();
    private readonly Dictionary<Guid, int> _noteIdToHotkeyId = new();
    private IntPtr _mainHwnd;

    // ponytail 2026-11-14(审计修订 views P2-15): 保存 HwndSource 引用，退出时 RemoveHook/Dispose，
    // 原来 AddHook 后从不移除 —— HwndSource 与 App 互相钉住，退出路径上还留着热键 WndProc 回调。
    private System.Windows.Interop.HwndSource? _hotkeySource;

    // ponytail 2026-11-14(审计修订 P1-7): 未处理异常弹窗限流状态。
    // 原来任何 DispatcherUnhandledException 都弹一个模态 MessageBox 并 Handled=true；
    // 如果异常源是 1s 定时器 / 60fps 渲染回调，就会变成"每秒一个模态框"的风暴（用户只能强杀）。
    // 现在：同类异常 30s 内只弹一次，30s 内最多弹 3 次，其余只写 crash log + trace。
    private readonly Dictionary<string, long> _recentUnhandledKeys = new();
    private int _unhandledDialogsInWindow;
    private long _unhandledWindowStartMs;

    // ── Crash logging ──
    // ponytail 2026-09-26: 崩溃现场落盘(配合 csproj 里的 DisableStylusAndTouchSupport)。
    // 格式刻意自包含:版本、打包/便携形态、异常链各层类型+消息+堆栈,拿到一个文件就够定位。
    private void RegisterGlobalCrashLogging()
    {
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            WriteCrashLog($"AppDomain.UnhandledException (IsTerminating={e.IsTerminating})",
                          e.ExceptionObject as Exception);

        // 第三条未观察异常的出口：fire-and-forget 的 `_ = RefreshAsync(...)` /
        // `_ = LoadCardPreviewAsync(...)` 若在 catch 之外抛出，只会成为 unobserved ——
        // 进程不崩，日志里也什么都没有。这里记一笔并 SetObserved()，避免遗留的
        // UnobservedTaskException 在 GC 终结器路径上再走一遍全局崩溃处理。
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            WriteCrashLog("TaskScheduler.UnobservedTaskException", e.Exception);
            Helpers.DzTrace.Always("[Crash] 未观察的任务异常: "
                + e.Exception.GetType().Name + ": " + e.Exception.Message);
            e.SetObserved();
        };
    }

    /// <summary>
    /// 未处理异常是否值得弹模态框（限流）。返回 false = 只写日志。
    /// ponytail 2026-11-14(审计修订 P1-7): 「同类异常 30s 一次 + 每 30s 最多 3 次」，
    /// 避免定时器/渲染回调里反复抛异常时把 UI 变成弹窗风暴。
    /// </summary>
    private bool ShouldShowUnhandledDialog(Exception ex)
    {
        const long WindowMs = 30_000;
        const int MaxDialogsPerWindow = 3;
        long now = Environment.TickCount64;

        string key = (ex.GetType().FullName ?? "?") + "|" + (ex.Message ?? "");
        if (key.Length > 200) key = key[..200];

        // 字典很小；超过 64 项时顺手清掉过期键，避免长时间运行无界增长
        if (_recentUnhandledKeys.Count > 64)
        {
            var stale = new List<string>();
            foreach (var kv in _recentUnhandledKeys)
                if (now - kv.Value > WindowMs) stale.Add(kv.Key);
            foreach (var k in stale) _recentUnhandledKeys.Remove(k);
        }

        if (_recentUnhandledKeys.TryGetValue(key, out long last) && now - last < WindowMs)
            return false;
        _recentUnhandledKeys[key] = now;

        if (now - _unhandledWindowStartMs > WindowMs)
        {
            _unhandledWindowStartMs = now;
            _unhandledDialogsInWindow = 0;
        }
        if (_unhandledDialogsInWindow >= MaxDialogsPerWindow) return false;
        _unhandledDialogsInWindow++;
        return true;
    }

    internal static void WriteCrashLog(string source, Exception? ex)
    {
        try
        {
            var dir = Services.DataLocator.LogsRoot;
            System.IO.Directory.CreateDirectory(dir);
            var path = System.IO.Path.Combine(dir,
                $"crash-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId % 10000:0000}.log");
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] DeskOrder {AppVersion.Current}");
            sb.AppendLine($"Packaged={Services.DataLocator.IsPackaged} Portable={Services.DataLocator.IsPortable} OS={Environment.OSVersion.Version}");
            sb.AppendLine($"Source: {source}");
            var depth = 0;
            for (var cur = ex; cur != null && depth < 8; cur = cur.InnerException, depth++)
            {
                sb.AppendLine($"--- [{depth}] {cur.GetType().FullName}: {cur.Message}");
                sb.AppendLine(cur.StackTrace ?? "(no stack)");
            }
            System.IO.File.WriteAllText(path, sb.ToString());
        }
        catch { }
    }

    // ── Startup trace ──
    // ponytail 2026-10-01: 启动分步打点。商店审核机(10.1.2.10 两轮)启动即崩且拿不到
    // 托管堆栈——本方法每完成一个启动里程碑就追加一行到 startup-trace.log 并立即落盘,
    // 下次再崩,日志最后一行就是死亡边界(为空 = 死在托管 Main 之前,即 CLR/宿主层)。
    internal static void StartupTrace(string step)
    {
        try
        {
            var dir = Services.DataLocator.LogsRoot;
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(dir, "startup-trace.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {step}\r\n");
        }
        catch { }
    }

    private void Application_Startup(object sender, StartupEventArgs e)
    {
        // ponytail 2026-08-29: 数据落点定位必须先于一切 DataLocator.Root 消费者
        // (Trace 监听器 / ConfigService / LocalizationService):建根目录 + 便携模式
        // 首启接管 AppData 既有数据。
        // 自测台：--data-root=<dir> 把配置/插件/日志全部指向隔离目录，不碰用户数据。
        // Phase 3：把这段搬到第一条启动打点之前——原先 01/02 两条点在覆盖数据根之前写出，
        // 落到默认落点，--data-root 的隔离目录里只能从 03 看起（启动耗时统计缺 01 基准）。
        const string dataRootPrefix = "--data-root=";
        var dataRootArg = e.Args.FirstOrDefault(a => a.StartsWith(dataRootPrefix, StringComparison.OrdinalIgnoreCase));
        if (dataRootArg != null && dataRootArg.Length > dataRootPrefix.Length)
            Services.DataLocator.OverrideRoot = dataRootArg[dataRootPrefix.Length..];

        // ponytail 2026-12-05: 目录整理 CLI（排障 / 端到端验证用）。
        //   --organize            强制整理一次（含旧平铺残留清理），写报告后退出
        //   --organize-dry-run    只列动作不落盘
        // 两者都跳过启动时的自动整理，否则自动流程会先把"待清理"的现场处理掉，预览就空了。
        var organizeDryRun = e.Args.Any(a => a.Equals("--organize-dry-run", StringComparison.OrdinalIgnoreCase));
        var organizeRun = organizeDryRun
            || e.Args.Any(a => a.Equals("--organize", StringComparison.OrdinalIgnoreCase));
        if (organizeRun) Services.DirectoryLayoutService.SuppressAutoRun = true;

        Services.DataLocator.Initialize();

        if (organizeRun)
        {
            try
            {
                Services.DirectoryLayoutService.RunCli(organizeDryRun);
            }
            catch (Exception ex)
            {
                try
                {
                    System.IO.File.WriteAllText(
                        System.IO.Path.Combine(Services.DataLocator.Root, "organize-report.txt"),
                        "整理失败: " + ex);
                }
                catch { }
            }
            // 没有创建任何窗口/托盘图标，直接退出（报告落在数据根目录）。
            Shutdown();
            return;
        }

        StartupTrace($"01 process-start ver={AppVersion.Current} packaged={Services.DataLocator.IsPackaged} portable={Services.DataLocator.IsPortable} os={Environment.OSVersion.Version} cmd={string.Join(' ', e.Args)}");

        // ponytail 2026-09-26: 全局未处理异常落盘,必须先于一切可能抛点的初始化。
        // 商店审核在 Surface 触屏机遇到"启动即崩、无错误消息"(Event 1000:
        // coreclr.dll 0xc0000409 fail-fast,没有 .NET Runtime 托管堆栈)——后台线程
        // 的未处理异常不走 DispatcherUnhandledException,在 .NET(Core) 上直接
        // fail-fast,这里是唯一能留下证据的地方。写日志自身包 try,崩溃路径绝不二次抛。
        RegisterGlobalCrashLogging();
        StartupTrace("02 crash-logging registered");

        StartupTrace("03 data-locator initialized");
        // ponytail 2026-08-30: 勾选"更新完成后自动删除安装包"时,新版首启在此消费
        // 待清理标记删掉下载文件夹里的安装包(必须先于更新检查,避免旧标记被新周期覆盖)。
        Services.UpdateService.ConsumePendingSetupCleanup();
        StartupTrace("04 pending-cleanup consumed");
#if DEBUG
        // ponytail 2026-08-26: fresh diagnostics log per run (ghost-ring regression trace).
        Helpers.DzTrace.Reset();
#endif
#if DEBUG
        // ponytail: capture all Trace.WriteLine output to a file so we can post-mortem
        // behavior without attaching a debugger. DEBUG-only：Release 原先仍挂着这个
        // AutoFlush 监听器，每条 Trace.WriteLine 都是同步落盘(旧路径 D:\BS\ 在用户
        // 机器上还不存在，行为不对称)。>32MB 时本次会话重新开始，防无限膨胀。
        try
        {
            // ponytail 2026-08-29: 落点随 DataLocator — 标准 %LOCALAPPDATA%\DeskOrder\logs,
            // 便携模式进 安装目录\Data\logs。
            var traceDir = Services.DataLocator.LogsRoot;
            System.IO.Directory.CreateDirectory(traceDir);
            var tracePath = System.IO.Path.Combine(traceDir, "debug.log");
            var fresh = System.IO.File.Exists(tracePath) && new System.IO.FileInfo(tracePath).Length > 32 * 1024 * 1024;
            var tw = new System.IO.StreamWriter(tracePath, append: !fresh) { AutoFlush = true };
            System.Diagnostics.Trace.Listeners.Add(new System.Diagnostics.TextWriterTraceListener(tw));
            System.Diagnostics.Trace.AutoFlush = true;
        }
        catch { }
#endif

        // ponytail 2026-12-05: 桌面右键菜单动作参数（外壳菜单项 command 形如
        // `"DeskOrder.exe" --deskorder-menu=new:zone`）。
        // 已有实例在跑 → 动作写 IPC 队列 + 唤醒它，本进程立刻退出（不建任何窗口）；
        // 本进程就是首实例 → 先攒着，等启动收尾（插件/分区坞就绪）再执行。
        string? shellAction = e.Args
            .FirstOrDefault(a => a.StartsWith(Services.DesktopContextMenuService.ActionArgPrefix, StringComparison.OrdinalIgnoreCase))
            ?.Substring(Services.DesktopContextMenuService.ActionArgPrefix.Length)
            .Trim();

        // Single-instance check (session-local). The mutex is only an existence
        // marker; a second launch signals the activation event so the running
        // instance surfaces its management window instead of silently dying into
        // an unreaped zombie under a handle-holding launcher.
        // 自测台（--dock-lab）允许和正式实例并存：正式实例可能正被用户开着（甚至更高完整性，
        // 那样下面会直接 UnauthorizedAccessException 退出），自测台就没法跑。给自测台一个
        // 带 PID 的独立名字，既不干扰正式实例，也不会被它的锁挡住。
        string mutexName = InstanceMutexName;
#if DEBUG
        if (ParseDockLabArg(e.Args) != null) mutexName += "-lab" + Environment.ProcessId;
#endif

        bool createdNew;
        try
        {
            _mutex = new Mutex(false, mutexName, out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            // Another (typically elevated) instance owns the lock and our lower-
            // integrity process can't open it. Treat as already running and exit.
            Shutdown();
            return;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            Shutdown();
            return;
        }

        if (!createdNew)
        {
            // ponytail 2026-12-05: 带桌面菜单命令的二次启动不再只是"开管理窗口"：
            // 先把动作写进 IPC 队列，再发激活信号，由首实例的 ActivationListener 取走执行。
            // 队列写失败/抛异常时仍然发信号 —— 首实例会退化成原来的"显示管理窗口"，
            // 至少不是"点了菜单完全没反应"，而且二次启动进程自身也不能因此崩掉。
            if (!string.IsNullOrEmpty(shellAction))
            {
                try
                {
                    if (!Services.DesktopContextMenuService.EnqueueCommand(shellAction))
                        Helpers.DzTrace.Always("[CtxMenu] 动作入队失败，退化为唤醒管理窗口: " + shellAction);
                }
                catch (Exception ex)
                {
                    Helpers.DzTrace.Always("[CtxMenu] 动作入队异常，退化为唤醒管理窗口: " + ex.Message);
                }
            }
            SignalActivation();
            Shutdown();
            return;
        }

        // ponytail 2026-12-05: 首实例自己带菜单命令启动 —— 动作依赖插件/分区坞就绪，
        // 交给 OnDeferredStartupWork 末尾执行（见 ExecuteShellMenuAction）。
        if (!string.IsNullOrEmpty(shellAction))
        {
            _pendingShellMenuActions.Add(shellAction);
            Helpers.DzTrace.Always("[CtxMenu] 首实例启动动作暂存: " + shellAction);
        }

        StartActivationListener();
        StartupTrace("05 single-instance acquired");

        // RTL 排版：语言包是 ar/he/fa/ur 时把管理窗口/属性面板/对话框整体镜像。
        // 必须在创建任何窗口之前注册，桌面层窗口（分区/坞/组件）在 App.Rtl.cs 里排除。
        InitializeRtlSupport();
        StartupTrace("05b rtl support initialized");

        // Global crash guard — show error instead of crashing silently
        DispatcherUnhandledException += (s, args) =>
        {
            System.Diagnostics.Debug.WriteLine($"[DeskOrder] Unhandled: {args.Exception}");
            WriteCrashLog("DispatcherUnhandledException", args.Exception);
            // 关闭期不弹兜底模态框：Application 已在 shutting-down，MessageBox 会把进程退出
            // 拖住（用户看到的是「点了退出却关不掉」）。关窗口引发的异常（如模态对话框返回点
            // 重建卡片撞上「应用程序正在关闭」）因此只剩一条 DzTrace，不再打扰用户。
            if (Helpers.AppLifetime.IsShuttingDown)
            {
                Helpers.DzTrace.Always(
                    "[Crash] 关闭期未处理异常（只记日志，不弹窗）: "
                    + args.Exception.GetType().Name + ": " + args.Exception.Message);
                args.Handled = true;
                return;
            }
            var ex = args.Exception;
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Outer: {ex.GetType().FullName}");
            for (int i = 0; ex != null && i < 8; i++)
            {
                sb.AppendLine($"[{i}] {ex.GetType().FullName}: {ex.Message}");
                ex = ex.InnerException;
            }
            sb.AppendLine("--- Stack ---");
            sb.AppendLine(args.Exception.StackTrace);
            var pluginCulprit = Services.PluginService.Instance.DescribeCulprit(args.Exception);
            if (pluginCulprit != null)
                sb.AppendLine($"[Plugin] {pluginCulprit} crashed");

            // ponytail 2026-11-14(审计修订 P1-7): 限流再弹窗（见字段注释）。
            // 抛异常的地方不能变成"模态框风暴"：同类 30s 一次、窗口内最多 3 次。
            bool show = ShouldShowUnhandledDialog(args.Exception);
            if (!show)
            {
                Helpers.DzTrace.Always(
                    "[Crash] 未处理异常（已限流，不再弹窗）: "
                    + args.Exception.GetType().Name + ": " + args.Exception.Message);
                args.Handled = true;
                return;
            }

            MessageBox.Show(sb.ToString(), LocalizationService.Instance["App.ErrorTitle"], MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        // Apply runtime theme: load config first so the persisted ThemeMode wins
        // over the OS default on startup. Without this the user picks Dark, restarts,
        // and the window reverts to whatever the OS happens to be set to.
        _configService = new ConfigService();
        // ponytail 2026-09-26(二期): 先把「玻璃渲染方案」全局开关落到运行时 ——
        // ConfigService.Load() 内部已把它写进每个对象的 UseWallpaperRenderer 快照,这里再
        // 决定壁纸来源是否允许做第三方检测/抓屏(关掉开关时不该有任何采样开销)。
        Helpers.WallpaperSource.Enabled = _configService.Load().UseWallpaperRenderer;
        StartupTrace("06 config loaded");
        // ponytail 2026-08-28: 预设从 exe 旁旧目录迁到 AppData（Velopack 更新会替换
        // 整个应用目录，BaseDirectory 里的预设会被冲掉；幂等，详见 PresetService）。
        PresetService.MigrateFromBaseDirectory();
        // ponytail 2026-08-28: 开机自启自愈 — lnk 被升级/清理工具等外力删掉后配置仍
        // 显示「已开启」，此前不自愈，自启动静默失效（实测复现）。启动时按配置同步
        // 一次：开 → lnk 缺失/指向旧路径就重建；关 → 清除。失败静默（Debug 可见）。
        try
        {
            var syncErr = Helpers.StartupShortcut.Sync(_configService.Load().StartWithWindows);
            if (syncErr != null)
                System.Diagnostics.Debug.WriteLine($"[StartupShortcut] 自愈失败: {syncErr}");
        }
        catch { }
        // 更新服务：--update-source=本地目录|URL 覆盖更新源（本地端到端测试 / 镜像加速）。
        UpdateService = new UpdateService(_configService);
        const string srcPrefix = "--update-source=";
        var srcArg = e.Args.FirstOrDefault(a => a.StartsWith(srcPrefix, StringComparison.OrdinalIgnoreCase));
        if (srcArg != null) UpdateService.SourceOverride = srcArg[srcPrefix.Length..];
        ThemeService.Apply(ParseThemeMode(_configService.Load().ThemeMode));
        // Phase 3（启动收尾）：系统主题/强调色的实时监听要建一个 WPF 隐藏消息窗口
        // （EnsureAccentMessageWindow，实测 ~200ms），右键菜单的调色板/全局菜单钩子也
        // 只在用户打开菜单那一刻才需要。三者都不是首帧必需，挪到 OnDeferredStartupWork
        // 里启动（排在收尾工作最前面，只比这里晚一个消息泵空闲周期）。
        _zoneManager = new ZoneManager(_configService);
        _notesService = new NotesService(_configService);
        _widgetService = new WidgetService(_configService);
        _panelService = new PanelService(_zoneManager, _configService);

        // 插件系统：--safe-mode / --no-plugins 本次不加载任何插件（排查崩溃用）。
        var pluginsSuppressed = e.Args.Any(a =>
            a.Equals("--safe-mode", StringComparison.OrdinalIgnoreCase)
            || a.Equals("--no-plugins", StringComparison.OrdinalIgnoreCase));
        // 开发者模式：--plugin-dev=<目录>，把目录下每个子目录当「已启用的代码插件」直接挂上。
        // 不写 plugins.json、不校验 SHA、不计崩溃次数，退出即消失。
        var devDir = e.Args
            .FirstOrDefault(a => a.StartsWith("--plugin-dev=", StringComparison.OrdinalIgnoreCase))
            ?["--plugin-dev=".Length..];
        if (!string.IsNullOrWhiteSpace(devDir))
        {
#if DEBUG
            Services.PluginService.Instance.DevDirectory = devDir.Trim().Trim('"');
            DzTrace.Always("[Plugin] developer mode: " + devDir);
#else
            DzTrace.Always("[Plugin] --plugin-dev is ignored in release builds");
#endif
        }
        // Phase 3（启动收尾）：代码插件（ALC 创建 / 程序集加载 / 插件 Initialize）不再
        // 占用启动关键路径，等「10 startup complete」之后由消息泵空闲时加载（见
        // OnDeferredStartupWork）。Initialize 本身仍同步做目录/记录/禁用名单/声明式包
        // 这些轻量准备：语言包插件必须在下面按语言偏好应用之前生效，设置页/托盘
        // 安全模式提示也依赖 Records 立即可读。
        var pluginInitSw = System.Diagnostics.Stopwatch.StartNew();
        Services.PluginService.Instance.Initialize(_configService, pluginsSuppressed, deferCodePlugins: true);
        pluginInitSw.Stop();
        DzTrace.Always($"[Plugin] Initialize {pluginInitSw.ElapsedMilliseconds} ms (code plugin load deferred)");
        StartupTrace("06b plugin service prepared");

        var appIcon = AppIcon;

        MainWindow = new Window
        {
            Width = 0, Height = 0,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            // ponytail 2026-10-01: 不再用 AllowsTransparency(分层窗口)。这个窗口只是
            // 热键 WndProc 的宿主,0x0 且立即隐藏,不需要透明;分层窗口在部分核显驱动
            // 上是 WPF 渲染线程致命错误的已知雷区(商店审核机 10.1.2.10 崩溃疑似)。
            Background = System.Windows.Media.Brushes.Transparent,
            Left = -100, Top = -100,
            Icon = appIcon
        };
        MainWindow.Show();
        MainWindow.Hide();
        StartupTrace("07 hidden main window created (non-layered)");

        // Hook WndProc for hotkey messages
        _mainHwnd = new WindowInteropHelper(MainWindow).Handle;
        var source = HwndSource.FromHwnd(_mainHwnd);
        source?.AddHook(HotkeyWndProc);
        _hotkeySource = source;   // ponytail 2026-11-14: 退出时要移除（见 DetachHotkeySource）

        CreateTrayIcon();
        StartupTrace("08 tray icon created");
        Services.PluginService.Instance.NotifySink =
            (title, body) => _trayIcon?.ShowBalloonTip(title, body);
        // 只有 --safe-mode 提示；--no-plugins 是「我不要插件」，不该弹安全模式告警。
        var safeModeRequested = e.Args.Any(a => a.Equals("--safe-mode", StringComparison.OrdinalIgnoreCase));
        if (safeModeRequested && Services.PluginService.Instance.Records.Count > 0)
        {
            _trayIcon?.ShowBalloonTip(_loc["Plugin.PageTitle"], _loc["Plugin.SafeMode"]);
        }

        // Listen to language changes
        _loc.LanguageChanged += _ => UpdateTrayTooltip();
        _loc.LanguageFallback += OnLanguageFallback;

        _zoneManager.Initialize();
        StartupTrace("09 zone manager initialized");

        // 分区坞：在分区/插件都就绪后对账建窗；插件未装/未启用时什么都不做。
        // Phase 3：ZoneBay 桌面坞窗口不是首帧必需，且建坞要按「已加载插件」的 zone-bar
        // 描述符找类型——插件加载延后后，这里同步建坞会因描述符缺失把已吸附分区放掉
        // （ZoneBayService.CreateWindow 的 descriptor missing 分支）。所以整体挪到
        // OnDeferredStartupWork：先加载插件 → 再初始化分区坞。
        StartupTrace("09b zone bay init deferred");

        // 自动整理：注入 ZoneManager + 启动时挂载已启用分区；之后跟随 ZonesChanged
        // 自动同步 watcher 集合（规则/监听路径/启停即时生效，删除分区自动卸载）。
        AutoOrganizeService.Instance.Initialize(_zoneManager);
        AutoOrganizeService.Instance.SyncAll(_zoneManager.Zones);
        _zoneManager.ZonesChanged += () => AutoOrganizeService.Instance.SyncAll(_zoneManager.Zones);

        // 逆向同步：原文件消失/变更时自动删除分区图标（事件驱动 FileSystemWatcher）。
        FileSyncService.Instance.Initialize(_zoneManager, _configService.Load().ReverseSyncEnabled);

        // 分区图片预览：同步运行态开关（ZoneItemViewModel 渲染时读取）。
        ShellIconService.ImagePreviewEnabled = _configService.Load().ImagePreviewEnabled;

        var config = _configService.Load();

        // 一眼定位"我改的设置去哪了 / 播放器怎么不见了"：Release 也写。
        // 用户机器上经常同时存在安装版和开发版两份 exe，数据落点（便携 Data 还是
        // %APPDATA%）不一样，配置也就不是同一份 —— 这一行直接写清楚。
        Helpers.DzTrace.Always(
            $"[Boot] ver={AppVersion.Current} portable={Services.DataLocator.IsPortable} " +
            $"il={Helpers.ProcessIntegrity.Describe} appcontainer={Helpers.ProcessIntegrity.IsAppContainer} " +
            $"config={Services.ConfigService.FilePath} zones={config.Zones.Count} " +
            $"clocks={config.Clocks.Count} calendars={config.Calendars.Count} " +
            $"players={config.MediaPlayers.Count}");
        if (Helpers.ProcessIntegrity.IsRestricted)
            Helpers.DzTrace.Always("[Boot] ⚠ " + Helpers.ProcessIntegrity.RestrictionHint);

        // Apply persisted language preference
        if (!string.IsNullOrEmpty(config.Language))
        {
            // 语言包被卸载/停用后，旧配置里的 code 会失效：回退到中文并写回配置，
            // 免得每次启动都空转一次。
            if (!_loc.TrySetLanguage(config.Language))
            {
                Helpers.DzTrace.Always($"[i18n] language '{config.Language}' is not available, falling back to zh");
                config.Language = "zh";
                try { _configService.Save(config); } catch { }
            }
        }
        Helpers.DzTrace.Always($"[i18n] language={_loc.CurrentLanguage} " +
                               $"available={string.Join(",", _loc.AvailableLanguages)}");

        // Load existing widgets
        _notesService.Load(config);
        _widgetService.Load(config);

#if DEBUG
        // 自测用：--probe-media=<输出文件> 把「音频会话兜底」探针跑几轮，结果写文件后退出。
        // 用来验证没有 SMTC 会话的播放器（网易云等）能不能被识别出来。
        var probeMediaOut = ParseArgValue(e.Args, "--probe-media=");
        if (probeMediaOut != null)
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                var sb = new StringBuilder();
                try
                {
                    for (int i = 0; i < 3; i++)
                    {
                        var trace = new List<string>();
                        var p = await Task.Run(() => Helpers.AudioNowPlayingProbe.FindPlaying(trace));
                        sb.AppendLine($"[{i}] FindPlaying => " + (p == null ? "<null>" :
                            $"pid={p.Pid} proc={p.ProcessName} app='{p.AppName}' audible={p.Audible} " +
                            $"title='{p.Title}' artist='{p.Artist}' hwnd=0x{p.Window.ToInt64():X}"));
                        foreach (var line in trace) sb.AppendLine("     · " + line);
                        if (p != null)
                        {
                            int pid = p.Pid;
                            var byPid = await Task.Run(() => Helpers.AudioNowPlayingProbe.FindByPid(pid));
                            sb.AppendLine("     FindByPid => " + (byPid == null ? "<null>" :
                                $"title='{byPid.Title}' artist='{byPid.Artist}' app='{byPid.AppName}'"));
                        }
                        await Task.Delay(600);
                    }

                    MediaSessionService.Instance.EnsureStarted();
                    await Task.Delay(2500);
                    var now = MediaSessionService.Instance.Now;
                    sb.AppendLine($"service Now => state={now.State} fallback={now.FromFallback} " +
                                  $"title='{now.Title}' artist='{now.Artist}' app='{now.SourceApp}'");
                }
                catch (Exception ex)
                {
                    sb.AppendLine("ERROR " + ex);
                }
                try { System.IO.File.WriteAllText(probeMediaOut, sb.ToString()); } catch { }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
            return;
        }

        // 自测用：--render-media-preview=<目录> 把两种形态各渲染一张 PNG 后退出。
        // 只走内存模型，不写配置、不加进 MediaPlayers 集合。
        var previewDir = ParseRenderMediaPreviewArg(e.Args);
        if (previewDir != null)
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await RenderMediaPreviewsAsync(previewDir); }
                catch (Exception ex) { try { System.IO.File.WriteAllText(previewDir + "\\render-error.txt", ex.ToString()); } catch { } }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
            return;
        }

        // 自测用：--render-dock-preview=<目录> 把快捷栏几种状态渲染成 PNG 后退出。
        var dockPreviewDir = ParseRenderDockPreviewArg(e.Args);
        if (dockPreviewDir != null)
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await RenderDockPreviewsAsync(dockPreviewDir); }
                catch (Exception ex) { try { System.IO.File.WriteAllText(dockPreviewDir + "\\dock-render-error.txt", ex.ToString()); } catch { } }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
            return;
        }
        // 自测台：--dock-lab=<目录> 在真桌面上复现快捷栏的几个问题（残影 / 悬停抽搐 /
        // 拖动卡住），抓屏幕差分 + 内部状态。详见 App.DockLab.cs。
        var dockLabDir = ParseDockLabArg(e.Args);
        if (dockLabDir != null)
        {
            var labCase = ParseDockLabCase(e.Args);
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await RunDockLabAsync(dockLabDir, labCase); }
                catch (Exception ex) { try { System.IO.File.WriteAllText(dockLabDir + "\\dock-lab-error.txt", ex.ToString()); } catch { } }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
            return;
        }
        // 自测台：--plugin-lab=<目录> 跑安装/加载/重启/禁用/卸载/离线/恶意包/崩溃。
        var pluginLabDir = ParsePluginLabArg(e.Args);
        if (pluginLabDir != null)
        {
            var pluginCase = ParsePluginLabCase(e.Args);
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await RunPluginLabAsync(pluginLabDir, pluginCase); }
                catch (Exception ex) { try { System.IO.File.WriteAllText(pluginLabDir + "\\plugin-lab-error.txt", ex.ToString()); } catch { } }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
            return;
        }

        // 自测台：--zonebay-lab=<目录> 跑安装/吸收/展开/释放/卸载。
        var zoneBayLabDir = ParseZoneBayLabArg(e.Args);
        if (zoneBayLabDir != null)
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await RunZoneBayLabAsync(zoneBayLabDir); }
                catch (Exception ex) { try { System.IO.File.WriteAllText(zoneBayLabDir + "\\zonebay-lab-error.txt", ex.ToString()); } catch { } }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
            return;
        }
#endif

        // Subscribe to change events for cross-component sync
        _notesService.NotesChanged += SyncNotes;
        _notesService.NotesChanged += RefreshNoteHotkeys;

        // 网易云这类不把播放信息交给系统（SMTC）的播放器：认出了是它、正在放、但拿不到
        // 歌名/封面 → 托盘提示一次"去它自己的设置里打开系统媒体控制"。
        // 只提示一次，且只在确实认不出来的时候提示（有 SMTC 的情况下走不到这里）。
        MediaSessionService.Instance.Changed += MaybeHintMissingSmtc;

        // Register hotkeys for notes that have them enabled
        RefreshNoteHotkeys();

        // API v3：插件工具命令的全局热键。插件在 PluginService.Initialize 里已加载完
        // （命令已发布），这里先订阅「命令集合变化」（启用/禁用/重装后自动重注册），再注册一次。
        PluginToolService.Instance.CommandsChanged += RefreshPluginToolHotkeys;
        RefreshPluginToolHotkeys();

        // ponytail: 启动时恢复可见的小组件窗口（位置 + 显示状态持久化，与分区一致）。
        // 只打开模型 IsVisible=true 的组件；隐藏组件保持隐藏。
        // Phase 2：不再为了"借用管理窗口的 RestoreVisibleWidgets"而 new ManagementWindow ——
        // 启动只恢复挂件窗口（WidgetWindows），管理窗口改为首次点托盘/双击桌面时懒建。
        RestoreVisibleWidgetsAtStartup();

        // Register panel hotkey
        if (config.PanelHotkey.PanelHotkeyEnabled && _mainHwnd != IntPtr.Zero)
        {
            bool ok = NativeMethods.RegisterHotKey(_mainHwnd, HOTKEY_ID_PANEL, (uint)config.PanelHotkey.PanelHotkeyModifiers, (uint)config.PanelHotkey.PanelHotkeyKey);
            if (!ok)
            {
                // Hotkey registration failed — likely conflict with another app or system shortcut
                System.Diagnostics.Debug.WriteLine($"[DeskOrder] Failed to register panel hotkey: 0x{config.PanelHotkey.PanelHotkeyModifiers:X}+0x{config.PanelHotkey.PanelHotkeyKey:X}");
                _trayIcon?.ShowBalloonTip(_loc["Toast.HotkeyFailed.Title"], _loc.Get("Toast.HotkeyFailed.Body", config.PanelHotkey.PanelHotkeyModifiers, config.PanelHotkey.PanelHotkeyKey));
            }
        }

        // ponytail 2026-08-27: 注册全部显示/隐藏/最小化 全局热键。
        TryRegisterHotkey(HOTKEY_ID_SHOW_ALL, config.ShowAllHotkey.Modifiers, config.ShowAllHotkey.Key);
        TryRegisterHotkey(HOTKEY_ID_HIDE_ALL, config.HideAllHotkey.Modifiers, config.HideAllHotkey.Key);
        TryRegisterHotkey(HOTKEY_ID_MIN_ALL, config.MinimizeAllHotkey.Modifiers, config.MinimizeAllHotkey.Key);

        // ponytail 2026-08-27: 启动 LowLevel 双击桌面监听(若开启)。
        // 当前若有任意 zone/widget/note 处于隐藏态 → 全部显示;否则 → 全部隐藏(完全隐藏)。
        // Phase 1：钩子改为「前台是桌面/开始菜单时」按需挂载（见 AppDesktopDoubleClick）；
        // 回调里只排队，显示/隐藏全部挂件会动很多窗口，别让它在 LL 钩子回调里跑
        // （超过 LowLevelHooksTimeout 会被系统静默摘掉钩子，表现就是"连点几下失效"）。
        AppDesktopDoubleClick.Install(config.DoubleClickToggleShowHide, () =>
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (AnyWidgetHidden()) TrayShowAll(staggered: false);
                    else TrayFullHideAll();
                }
                catch { }
            }), DispatcherPriority.Normal);
        });

        // Initialize reminder service
        if (_trayIcon != null)
        {
            _reminderService = new ReminderService(_trayIcon, _widgetService!, _configService!);
            _reminderService.CheckMissedReminders();
            _reminderService.Start();
        }
        StartupTrace("10 startup complete");

        // Phase 3（启动收尾）：插件代码加载 / 分区坞建窗 / 插件挂件恢复这些非首帧必需的
        // 工作，挪到启动完成后由消息泵空闲时执行，缩短 process-start → 10 的耗时。
        // 放在 --ui-shot 之前调度：两者同为 ApplicationIdle，先入队先执行，保证自测台
        // 截图时插件已就绪（插件页/插件工具页内容完整）。
        Dispatcher.BeginInvoke(new Action(OnDeferredStartupWork), DispatcherPriority.ApplicationIdle);

        // 自测用：--ui-shot / --ui-hold / --ui-cost（只在 Debug 构建里编译：
        // 依赖的 ParseArgValue 本身也在 #if DEBUG 区域内，Release 里没有这些自测开关）。
#if DEBUG
        var uiShotDir = ParseArgValue(e.Args, "--ui-shot=");
        var uiHoldName = ParseArgValue(e.Args, "--ui-hold=");
        var uiCostName = ParseArgValue(e.Args, "--ui-cost=");
        var uiPagesOut = ParseArgValue(e.Args, "--ui-pages=");
        var uiBarsFps = ParseArgValue(e.Args, "--ui-bars-fps=");
        var uiPixelDir = ParseArgValue(e.Args, "--ui-pixel=");
        var pixelE2E = ParseArgValue(e.Args, "--pixel-e2e=");
        var uiCalShotDir = ParseArgValue(e.Args, "--ui-shot-calendar=");
        if (uiShotDir != null || uiHoldName != null || uiCostName != null || uiPagesOut != null
            || uiBarsFps != null || uiPixelDir != null || pixelE2E != null || uiCalShotDir != null)
        {
            var only = ParseArgValue(e.Args, "--ui-shot-only=");
            var holdMsText = ParseArgValue(e.Args, "--ui-hold-ms=");
            int holdMs = int.TryParse(holdMsText, out var hm) ? hm : 20000;
            var costOut = ParseArgValue(e.Args, "--ui-cost-out=")
                ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ui-cost.csv");
            var costCyclesText = ParseArgValue(e.Args, "--ui-cost-cycles=");
            int costCycles = int.TryParse(costCyclesText, out var cc) ? cc : 5;
            var pagesRoundsText = ParseArgValue(e.Args, "--ui-pages-rounds=");
            int pagesRounds = int.TryParse(pagesRoundsText, out var pr) ? pr : 5;
            // 律动条帧率自测：--ui-bars-fps=<csv> --ui-bars-out=<csv 文件>
            var barsOut = ParseArgValue(e.Args, "--ui-bars-out=")
                ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ui-bars-fps.csv");
            // 像素律动样式自测：--ui-pixel=<visualizers 目录> --ui-pixel-out=<截图目录>
            var pixelOut = ParseArgValue(e.Args, "--ui-pixel-out=")
                ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ui-pixel");
            // 端到端自测：--pixel-e2e=<.dopkg> --pixel-e2e-out=<截图目录>
            var pixelE2EOut = ParseArgValue(e.Args, "--pixel-e2e-out=")
                ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pixel-e2e");
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    if (pixelE2E != null) await RunPixelEndToEndAsync(pixelE2E, pixelE2EOut);
                    if (uiCalShotDir != null)
                        await RunCalendarStyleShotsAsync(uiCalShotDir, ParseArgValue(e.Args, "--cal-pack="));
                    if (uiBarsFps != null) await RunUiBarsFpsProbeAsync(uiBarsFps, barsOut);
                    if (uiPixelDir != null) await RunUiPixelProbeAsync(uiPixelDir, pixelOut);
                    if (uiPagesOut != null) await RunUiPagesAsync(pagesRounds, uiPagesOut);
                    if (uiCostName != null) await RunUiCostAsync(uiCostName, costCycles, costOut);
                    if (uiHoldName != null) await RunUiHoldAsync(uiHoldName, holdMs);
                    if (uiShotDir != null) await RunUiShotsAsync(uiShotDir, only);
                }
                catch (Exception ex)
                {
                    try { System.IO.File.WriteAllText(
                        System.IO.Path.Combine(uiShotDir ?? System.IO.Path.GetTempPath(),
                            "ui-shot-error.txt"), ex.ToString()); } catch { }
                }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
            return;
        }
#endif

        // 以受限（低完整性 / 沙箱）方式启动时：托盘图标、%APPDATA% 写入、CoreAudio 枚举
        // 都会失败，但表面上只是"图标不见了 / 设置在重启后丢了"。直接说清楚，别让人去猜 BUG。
        if (Helpers.ProcessIntegrity.IsRestricted)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    MessageBox.Show(_loc["Sandbox.Body"], _loc["Sandbox.Title"],
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                catch { }
            }), DispatcherPriority.ApplicationIdle);
        }

        // ponytail 2026-08-28: 后台更新检查（24h 节流，设置里可关）。延迟到空闲优先级，
        // 不占启动路径；发现新版本只发托盘气泡，不自动下载（交互定为「提示后更新」）。
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await UpdateService!.AutoCheckIfDueAsync(); } catch { }
        }), DispatcherPriority.ApplicationIdle);

        // Notes, clocks, and calendars are managed by ManagementWindow — no need to open here

        // ── Debug: --load-preset=KIND auto-opens LoadPresetDialog (useful for screenshots) ──
        var debugKind = ParseLoadPresetArg(e.Args);
        if (debugKind.HasValue)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var svc = PresetService.For(debugKind.Value);
                // Use ShowDialog so ApplyButton_Click's DialogResult=true path works
                // (otherwise setting DialogResult on a non-modal Window throws).
                new LoadPresetDialog(svc, _widgetService) { Owner = null }.ShowDialog();
            }), DispatcherPriority.Background);
            return;
        }

        // ── Debug: --test-dialogs instantiates every secondary Window so a crash in
        //    any of them surfaces through DispatcherUnhandledException. Each dialog is
        //    wrapped in its own try/catch so the first failure doesn't mask the rest —
        //    run once, report which title in the error dialog is the first to fail. ──
        if (e.Args.Any(a => a == "--test-dialogs"))
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                void TryDialog(string name, Action open)
                {
                    try { open(); }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[test-dialogs] {name} FAILED: {ex}");
                        // Wrap and re-throw on the dispatcher so the global handler
                        // (which writes the inner-exception chain to a MessageBox) sees it.
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            throw new InvalidOperationException($"--test-dialogs: {name} failed", ex);
                        }));
                    }
                }
                TryDialog("ColorPickerDialog", () => new ColorPickerDialog("FF8800").ShowDialog());
                TryDialog("EmojiPickerDialog", () => new EmojiPickerDialog().ShowDialog());
                TryDialog("IconPickerDialog",  () => new IconPickerDialog().ShowDialog());
                TryDialog("RenameDialog",      () => new RenameDialog("test").ShowDialog());
                TryDialog("SavePresetDialog",  () => new SavePresetDialog(
                    PresetService.For(PresetKind.Zone), new Zone { Name = "test" }) { Owner = null }.ShowDialog());
                TryDialog("LoadPresetDialog",  () => new LoadPresetDialog(
                    PresetService.For(PresetKind.Zone), _widgetService) { Owner = null }.ShowDialog());
                MessageBox.Show("All dialogs tested. Check the error dialog above for any failures.",
                    "--test-dialogs", MessageBoxButton.OK, MessageBoxImage.Information);
            }), DispatcherPriority.Background);
            return;
        }

        // ── Debug: --diag-menu opens a synthetic ContextMenu offscreen and logs
        //    style/template resolution for ContextMenu / MenuItem / Separator. ──
#if DEBUG
        if (e.Args.Any(a => a == "--diag-menu"))
        {
            Dispatcher.BeginInvoke(new Action(RunContextMenuDiagnostic), DispatcherPriority.ApplicationIdle);
        }

        // ── Debug: --diag-propwin 程序化打开第一个分区的属性浮窗(5 秒状态自检)──
        //    定位"快照 Opacity=1 可见但用户看不见"的最终真相:配合截图亲眼确认。
        if (e.Args.Any(a => a == "--diag-propwin"))
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    var zone = _zoneManager!.Zones.FirstOrDefault();
                    if (zone == null) { MessageBox.Show("没有分区"); return; }
                    Helpers.PropertyWindowService.OpenOrFocus(zone);
                    var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                    int n = 0;
                    t.Tick += (_, _) =>
                    {
                        n++;
                        var w = DesktopZones.Views.Components.PropertyWindowManager.Instance.GetFloating(zone);
                        if (w == null)
                        {
                            System.Diagnostics.Trace.WriteLine($"[PropWin] diag{n}: 窗口已被关闭");
                            t.Stop();
                            return;
                        }
                        var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                        System.Diagnostics.Trace.WriteLine(
                            $"[PropWin] diag{n}: '{w.Title}' vis={w.IsVisible} op={w.Opacity:F2} at ({w.Left:F0},{w.Top:F0}) hwnd=0x{hwnd.ToInt64():X}");
                        if (n >= 5) t.Stop();
                    };
                    t.Start();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.ToString());
                }
            }), DispatcherPriority.ApplicationIdle);
            return;
        }
#endif

        // ── Debug: --spawn-widget=KIND auto-creates one widget for reference screenshots ──
        var spawnKind = ParseSpawnWidgetArg(e.Args);
        if (spawnKind != null)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var wa = System.Windows.SystemParameters.WorkArea;
                switch (spawnKind)
                {
                    case "clock":
                        var c = _widgetService?.CreateClock(wa.Left + 200, wa.Top + 100);
                        if (c != null) new ClockWidget(c, _widgetService!).Show();
                        break;
                    case "calendar":
                        var cal = _widgetService?.CreateCalendar(wa.Left + 200, wa.Top + 100);
                        if (cal != null) new CalendarWidget(cal, _widgetService!).Show();
                        break;
                    case "stickynote":
                        var note = _notesService?.CreateNote(wa.Left + 200, wa.Top + 100);
                        if (note != null) OpenNoteWindow(note);
                        break;
                    case "media":
                        var mp = _widgetService?.CreateMediaPlayer(MediaDisplayMode.Bars, wa.Left + 200, wa.Top + 100);
                        if (mp != null)
                        {
                            var mpw = new MediaPlayerWidget(mp, _widgetService!);
                            _widgetService!.MediaWindows[mp.Id] = mpw;
                            mpw.Show();
                        }
                        break;
                    case "vinyl":
                        var vp = _widgetService?.CreateMediaPlayer(MediaDisplayMode.Vinyl, wa.Left + 200, wa.Top + 100);
                        if (vp != null)
                        {
                            var vpw = new MediaPlayerWidget(vp, _widgetService!);
                            _widgetService!.MediaWindows[vp.Id] = vpw;
                            vpw.Show();
                        }
                        break;
                    case "panel":
                        _panelService?.Show(_configService!.Load());
                        break;
                }
            }), DispatcherPriority.Background);
        }

        if (!config.StartMinimized)
            ShowManagementWindow();
        else if (_trayIcon is { IsAvailable: false })
        {
            // ponytail: tray icon failed to register — never leave the user with an
            // invisible, unreachable process. Surface the management window instead.
            ShowManagementWindow();
        }
    }

    /// <summary>Signal the running instance to show its management window. Called by
    /// a second launch right before it shuts down.</summary>
    static void SignalActivation()
    {
        try
        {
            using var ev = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            ev.Set();
        }
        catch { }
    }

    void StartActivationListener()
    {
        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            _activateThread = new Thread(ActivationListener) { IsBackground = true, Name = "DeskOrder.Activation" };
            _activateThread.Start();
        }
        catch
        {
            _activateEvent?.Dispose();
            _activateEvent = null;
        }
    }

    /// <summary>Background loop: a second DeskOrder launch sets the activation event,
    /// so surface the management window on the UI thread.</summary>
    void ActivationListener()
    {
        try
        {
            while (_activateEvent != null)
            {
                if (!_activateEvent.WaitOne()) continue;
                // ponytail 2026-12-05: 单次唤醒的处理链单独 try —— IPC 目录读写 / Dispatcher
                // 派发在关闭期都可能抛，监听线程必须活到进程退出，否则桌面右键动作全部失联。
                try
                {
                    // 先取走 IPC 队列里的具体动作（一个动作一个 Dispatcher 项 —— 单个动作
                    // 抛异常不会连累同批其它动作），队列为空时才走老的"显示管理窗口"。
                    var cmds = Services.DesktopContextMenuService.DrainCommands();
                    if (cmds.Count == 0)
                    {
                        Dispatcher.BeginInvoke(new Action(ShowManagementWindow));
                        continue;
                    }
                    foreach (var c in cmds)
                    {
                        var a = c;
                        // 启动收尾（插件加载/分区坞初始化）还没跑完时，动作先回灌到启动队列，
                        // 否则 new:plugwidget / new:zonebay 会在插件注册表就绪前执行而静默失败。
                        lock (_pendingShellMenuActionsLock)
                        {
                            if (!_deferredStartupDone)
                            {
                                _pendingShellMenuActions.Add(a);
                                continue;
                            }
                        }
                        Dispatcher.BeginInvoke(new Action(() => ExecuteShellMenuAction(a)));
                    }
                }
                catch (Exception ex)
                {
                    Helpers.DzTrace.Always("[CtxMenu] activation handling failed: " + ex.Message);
                }
            }
        }
        catch
        {
            // Event disposed during shutdown — exit the listener silently.
        }
    }

    // ── Hotkey WndProc ──

    private IntPtr HotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (_hotkeyToNoteId.TryGetValue(id, out var noteId))
            {
                ToggleNoteByHotkey(noteId);
            }
            if (id == HOTKEY_ID_PANEL)
            {
                if (_managementWindow != null)
                {
                    _managementWindow.TogglePanel();
                }
                else
                {
                    // Create instance without showing — only need it for TogglePanel
                    _managementWindow = new ManagementWindow(_zoneManager!, _configService!, _notesService, _widgetService, _panelService);
                    _managementWindow.Closed += (_, _) => _managementWindow = null;
                    _managementWindow.Icon = AppIcon;
                    _managementWindow.TogglePanel();
                }
                handled = true;
                return IntPtr.Zero;
            }
            // ponytail 2026-08-27: 全部显示/隐藏/最小化 分发。
            // 与左侧边栏同名按钮保持一致：全部最小化 = 折叠(HideAll)，
            // 全部隐藏 = 完全隐藏(FullHideAll)。此前两者反了。
            if (id == HOTKEY_ID_SHOW_ALL) { TrayShowAll(); handled = true; return IntPtr.Zero; }
            if (id == HOTKEY_ID_MIN_ALL) { TrayHideAll(); handled = true; return IntPtr.Zero; }
            if (id == HOTKEY_ID_HIDE_ALL) { TrayFullHideAll(); handled = true; return IntPtr.Zero; }
            // API v3：插件工具命令的热键（0x5000 起）。命令执行失败由服务内部 catch。
            if (TryHandlePluginToolHotkey(id)) { handled = true; return IntPtr.Zero; }
            handled = true;
        }
        // ponytail: WM_SETTINGCHANGE with lParam pointing to a setting name is the
        // canonical Win32 hook for Windows Personalization changes. The 1-second
        // DispatcherTimer poll in ThemeService is a fallback for cases where this
        // broadcast doesn't reach our hidden MainWindow (some shell versions don't
        // deliver the broadcast to windows without a title bar / taskbar entry).
        // Strings observed in practice: "ImmersiveColorSet" (accent change),
        // "UserPreferences" (bulk prefs), "WindowsThemeElement" (HC toggle).
        if (msg == WM_SETTINGCHANGE && lParam != IntPtr.Zero)
        {
            var setting = System.Runtime.InteropServices.Marshal.PtrToStringAuto(lParam);
            if (setting is "ImmersiveColorSet" or "UserPreferences" or "WindowsThemeElement")
            {
                ThemeService.ApplySystemAccent();
            }
        }
        return IntPtr.Zero;
    }

    private void ToggleNoteByHotkey(Guid noteId)
    {
        if (_notesService is not { } notes) return;
        if (notes.Windows.TryGetValue(noteId, out var window))
        {
            // NotesService.Windows is typed Dictionary<Guid, StickyNoteWindow>, so every
            // branch below routes through the SAME ShowNote/HideNote code the note's own
            // title-bar "─" minimize button runs — never raw Window.Hide().
            if (window.RestoreButton.Visibility == Visibility.Visible)
            {
                // Minimized to restore button → show full note
                // ponytail 2026-08-28: 快捷键唤出走"聚焦显示器居中 + 便签自己的展开动画",
                // 与面板 hotkey 行为一致;托盘/按钮点击仍走 ShowNote 原地展开。
                window.ShowFromHotkey();
            }
            else if (window.IsVisible)
            {
                if (window.IsActive)
                {
                    // Minimize via the same code as the top-right "─" button
                    // (HideNote handles EnableRestoreButton correctly).
                    window.HideNote();
                }
                else
                {
                    window.BringToFront();
                }
            }
            else
            {
                window.ShowFromHotkey();
            }
        }
        else
        {
            var note = notes.Notes.FirstOrDefault(n => n.Id == noteId);
            if (note != null)
            {
                OpenNoteWindow(note);
                // 快捷键新建/唤出的窗口:只有勾了「固定位置打开」才落到聚焦显示器
                // 中央;默认(不勾)保持 OpenNoteWindow 按便签自身 X/Y 建窗的位置。
                if (note.OpenAtFixedPosition && notes.Windows.TryGetValue(noteId, out var w))
                    w.CenterOnFocusedScreen();
            }
        }
    }

    // ── Note window management (used by ManagementWindow) ──

    public void ToggleNoteWindow(Models.StickyNote note)
    {
        if (_notesService == null) return;
        if (_notesService.Windows.TryGetValue(note.Id, out var window))
        {
            // ponytail: 2026-08-26 — single source of truth: the RestoreButton (the
            // minimized indicator) + window visibility, routed through ShowNote/HideNote
            // — the SAME code the note's own title-bar "─" minimize button runs. The
            // previous MainContent.Visibility check misread mid-animation windows and
            // left a transparent ghost behind. (NotesService.Windows is typed
            // Dictionary<Guid, StickyNoteWindow>, so the old non-StickyNoteWindow
            // raw-Hide/Show branches were unreachable.)
            bool show = !window.IsVisible || window.RestoreButton.Visibility == Visibility.Visible;
#if DEBUG
            Helpers.DzTrace.Log($"[Toggle] ToggleNoteWindow -> {(show ? "ShowNote" : "HideNote")} (winVisible={window.IsVisible} content={window.MainContent.Visibility} btn={window.RestoreButton.Visibility})");
#endif
            if (show) window.ShowNote();
            else window.HideNote();
        }
        else
        {
            note.IsVisible = true;
            OpenNoteWindow(note);
        }
    }

    public void OpenNoteWindowFromManager(Models.StickyNote note)
    {
        if (_notesService == null) return;
        if (_notesService.Windows.ContainsKey(note.Id)) return;
        note.IsVisible = true;
        OpenNoteWindow(note);
    }

    public bool IsNoteWindowOpen(Guid noteId) => _notesService?.Windows.ContainsKey(noteId) ?? false;

    public void RefreshNoteHotkeys()
    {
        if (_notesService == null || _mainHwnd == IntPtr.Zero) return;

        // Unregister all existing hotkeys
        foreach (var id in _noteIdToHotkeyId.Values)
            NativeMethods.UnregisterHotKey(_mainHwnd, id);
        _hotkeyToNoteId.Clear();
        _noteIdToHotkeyId.Clear();

        // Register hotkeys for enabled notes
        int nextId = HOTKEY_ID_BASE;
        foreach (var note in _notesService.Notes)
        {
            if (note.HotkeyEnabled)
            {
                bool ok = NativeMethods.RegisterHotKey(_mainHwnd, nextId, (uint)note.HotkeyModifiers, (uint)note.HotkeyKey);
                if (ok)
                {
                    _hotkeyToNoteId[nextId] = note.Id;
                    _noteIdToHotkeyId[note.Id] = nextId;
                    nextId++;
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine($"[DeskOrder] Failed to register note hotkey {note.Id}: {note.HotkeyModifiers}+{note.HotkeyKey}");
                }
            }
        }
    }

    public IntPtr GetMainHwnd() => _mainHwnd;

    private static PresetKind? ParseLoadPresetArg(string[] args)
    {
        foreach (var a in args)
        {
            if (a.StartsWith("--load-preset=", StringComparison.OrdinalIgnoreCase))
            {
                var s = a.Substring("--load-preset=".Length);
                return s.ToLowerInvariant() switch
                {
                    "zone" => PresetKind.Zone,
                    "clock" => PresetKind.Clock,
                    "calendar" => PresetKind.Calendar,
                    "stickynote" => PresetKind.StickyNote,
                    "mergedgroup" => PresetKind.MergedGroup,
                    "panel" => PresetKind.Panel,
                    "dock" => PresetKind.Dock,
                    _ => null
                };
            }
        }
        return null;
    }

    private static string? ParseSpawnWidgetArg(string[] args)
    {
        foreach (var a in args)
        {
            if (a.StartsWith("--spawn-widget=", StringComparison.OrdinalIgnoreCase))
                return a.Substring("--spawn-widget=".Length).ToLowerInvariant();
        }
        return null;
    }

    /// <summary>
    /// <c>--名字=值</c> 形式的命令行参数取值，没有就返回 null。
    /// 必须放在 <c>#if DEBUG</c> 之外：<c>--ui-shot</c> / <c>--ui-hold</c> 自测开关
    /// （App.UiShot.cs）在 Release 构建里也编译，其调用点引用了本方法。之前本方法
    /// 留在 DEBUG 区内、却被新增的 --ui-shot 调用点引用，导致 Release 构建 CS0103
    /// （2026-11-21 Phase 3 启动收尾时发现，属既有构建破损）。
    /// </summary>
    private static string? ParseArgValue(string[] args, string prefix)
    {
        foreach (var a in args)
        {
            if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return a.Substring(prefix.Length);
        }
        return null;
    }

#if DEBUG
    private static string? ParseRenderMediaPreviewArg(string[] args)
        => ParseArgValue(args, "--render-media-preview=");

    private static string? ParseRenderDockPreviewArg(string[] args)
        => ParseArgValue(args, "--render-dock-preview=");

    /// <summary>
    /// 自测：把「快捷栏」三种状态（无动画 / 悬停放大 / 倒影）各渲染成 PNG。
    /// 离屏窗口 + RenderTargetBitmap，不需要真桌面交互，用来检查单行排列、放大位移、
    /// 倒影的落点是否对。<c>--render-dock-preview=&lt;dir&gt;</c>
    /// </summary>
    async Task RenderDockPreviewsAsync(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        var zones = _zoneManager ?? throw new InvalidOperationException("zone manager missing");
        var apps = new[]
        {
            @"C:\Windows\System32\notepad.exe",
            @"C:\Windows\System32\mspaint.exe",
            @"C:\Windows\System32\calc.exe",
            @"C:\Windows\explorer.exe",
            @"C:\Windows\System32\cmd.exe",
            @"C:\Windows\System32\control.exe",
        };

        Zone MakeDock(bool animate, bool reflection, double magnify = 1.4,
                      bool showName = false, bool tile = false, bool withSubfolder = false,
                      bool startButton = true, bool liveRun = false, bool glass = false,
                      string? folderPath = null)
        {
            var z = new Zone
            {
                Name = "Dock preview",
                DockMode = true,
                HideAppName = !showName,
                GridSize = 48,
                CornerRadius = 12,
                BorderThickness = 1.0,
                IsVisible = true,
                X = -6000,
                Y = -6000,
                EnableLiquidGlass = glass,
                // 与用户那条快捷栏的玻璃配置一致（材质 AcrylicThin、模糊 18、着色 30、海洋蓝），
                // 用来验证「胶囊只铺玻璃、两条透明带不参与」。
                GlassMaterial = glass ? "AcrylicThin" : "",
                GlassBlurAmount = 18,
                GlassTintOpacity = 30,
                GlassColorMode = "OceanBlue",
                FillColor = glass ? "#08000000" : "#CC101418",
                BorderColor = "#66FFFFFF",
                DockAnimate = animate,
                DockMagnify = magnify,
                DockReflection = reflection,
                DockReflectionOpacity = 74,
                DockAnimMs = 80,
                EnableRestoreButton = true,
                TileMode = tile,
                DockStartButton = startButton,
            };
            foreach (var path in apps)
            {
                if (!System.IO.File.Exists(path)) continue;
                var (target, type, iconLoc) = DesktopZones.Helpers.ShortcutResolver
                    .NormalizeItem(path, ItemType.Application);
                var item = new ZoneItem(System.IO.Path.GetFileNameWithoutExtension(path), target, type, 0, 0)
                { IconPath = iconLoc };
                DesktopZones.Services.ShellIconService.Instance.GetIcon(item.TargetPath, item.Type, item.IconPath);
                z.Items.Add(item);
            }
            if (withSubfolder)
            {
                // 次级分区在快捷栏里也是合法条目（2×2 缩略图，排在同一行里）。
                var sub = new ZoneItem("工具", "", ItemType.SubFolder, 0, 0);
                sub.SubItems.Add(new ZoneItem("记事本", @"C:\Windows\System32\notepad.exe", ItemType.Application, 0, 0));
                sub.SubItems.Add(new ZoneItem("画图", @"C:\Windows\System32\mspaint.exe", ItemType.Application, 0, 0));
                z.Items.Insert(Math.Min(2, z.Items.Count), sub);
            }
            if (liveRun)
            {
                // 换成一串「本机大概率正在跑」的 exe：真轮询要能认出前台/后台。
                z.Items.Clear();
                foreach (var path in new[]
                         {
                             @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                             @"C:\Windows\explorer.exe",
                             @"C:\Windows\System32\notepad.exe",
                             @"C:\Windows\System32\mspaint.exe",
                         })
                {
                    if (!System.IO.File.Exists(path)) continue;
                    var (t2, ty2, ic2) = DesktopZones.Helpers.ShortcutResolver
                        .NormalizeItem(path, ItemType.Application);
                    var it2 = new ZoneItem(System.IO.Path.GetFileNameWithoutExtension(path), t2, ty2, 0, 0)
                    { IconPath = ic2 };
                    DesktopZones.Services.ShellIconService.Instance.GetIcon(it2.TargetPath, it2.Type, it2.IconPath);
                    z.Items.Add(it2);
                }
            }
            if (folderPath != null)
            {
                // 文件夹快捷方式（快捷栏里的「文件夹」条目）：验证"资源管理器正开着它 → 下面亮横条"。
                var (ft, fy, fi) = DesktopZones.Helpers.ShortcutResolver
                    .NormalizeItem(folderPath, ItemType.Folder);
                var fi2 = new ZoneItem(System.IO.Path.GetFileName(folderPath), ft, fy, 0, 0) { IconPath = fi };
                DesktopZones.Services.ShellIconService.Instance.GetIcon(fi2.TargetPath, fi2.Type, fi2.IconPath);
                z.Items.Insert(Math.Min(1, z.Items.Count), fi2);
            }
            DesktopZones.Helpers.ZoneLayout.ApplyDockSize(z);
            return z;
        }

        var log = new System.Text.StringBuilder();
        bool menuLogged = false;
        async Task RenderOneAsync(Zone zone, string fileName, int hoverIndex,
                                  Action<DesktopZones.Views.ZoneWindow>? setup = null,
                                  Action<DesktopZones.Views.ZoneWindow>? after = null,
                                  bool onScreen = false)
        {
            // onScreen=true 只给"液态玻璃"那几张用：玻璃是采样**窗口所在屏幕位置的壁纸**，
            // 窗口放在 -6000 时裁到的是壁纸左上角（深色），看不出玻璃感。放在真实位置跑一秒
            // 再离屏截，采样才是真实的（窗口会闪一下，只用在生成文档图时）。
            double left = -6000, top = -6000;
            if (onScreen)
            {
                var wa = SystemParameters.WorkArea;
                left = wa.Left + Math.Max(0, (wa.Width - zone.Width) / 2);
                top = wa.Top + Math.Max(0, wa.Height - zone.Height - 60);
            }
            var win = new DesktopZones.Views.ZoneWindow(zone, zones, DesktopZones.Services.ShellIconService.Instance)
            {
                Left = left,
                Top = top,
                ShowInTaskbar = false,
            };
            win.Show();
            await Task.Delay(700);
            win.UpdateLayout();
            if (hoverIndex >= 0)
            {
                win.PreviewDockHover(hoverIndex);
                await Task.Delay(260);
                win.UpdateLayout();
            }
            if (setup != null)
            {
                setup(win);
                await Task.Delay(120);
                win.UpdateLayout();
            }
            if (after != null)
            {
                after(win);
                await Task.Delay(120);
                win.UpdateLayout();
            }
            log.AppendLine($"{fileName}: model={zone.Width:F0}x{zone.Height:F0} win={win.ActualWidth:F0}x{win.ActualHeight:F0} items={zone.Items.Count}");
            log.AppendLine("  state=" + win.DebugDockState());
            // 右键菜单只在第一张图上打印一次（验证与分区菜单对齐）
            if (!menuLogged)
            {
                menuLogged = true;
                log.AppendLine("  menu= " + win.DebugOpenZoneMenu());
            }
            int pw = Math.Max(1, (int)Math.Round(win.ActualWidth * 3));
            int ph = Math.Max(1, (int)Math.Round(win.ActualHeight * 3));
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(pw, ph, 288, 288,
                System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(win);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using (var fs = System.IO.File.Create(System.IO.Path.Combine(dir, fileName)))
                enc.Save(fs);
            log.AppendLine($"{fileName}: model={zone.Width:F0}x{zone.Height:F0} win={win.ActualWidth:F0}x{win.ActualHeight:F0} items={zone.Items.Count}");
            win.Close();
        }

        await RenderOneAsync(MakeDock(animate: false, reflection: false), "dock-a-static.png", -1);
        await RenderOneAsync(MakeDock(animate: true, reflection: false), "dock-b-hover.png", 2);
        await RenderOneAsync(MakeDock(animate: true, reflection: true, magnify: 1.4), "dock-c-reflection.png", -1);
        await RenderOneAsync(MakeDock(animate: true, reflection: true, magnify: 1.4), "dock-d-hover-reflect.png", 3);
        // 显示名称（图标缩小一号、名字挂在下方）／磁贴模式（全透明）／次级分区同行
        await RenderOneAsync(MakeDock(animate: false, reflection: false, showName: true), "dock-e-names.png", 2);
        await RenderOneAsync(MakeDock(animate: true, reflection: true, tile: true), "dock-f-tile.png", 2);
        await RenderOneAsync(MakeDock(animate: false, reflection: false, withSubfolder: true), "dock-g-subfolder.png", 2);
        // 运行状态（后台灰短线 / 前台蓝长线）+ 开始菜单按钮
        await RenderOneAsync(MakeDock(animate: true, reflection: false), "dock-h-run.png", 1,
            w => w.PreviewDockRunStates(focusedIndex: 1, backgroundIndex: 3));
        // 关掉开始按钮的对照（条体应该短一截）
        await RenderOneAsync(MakeDock(animate: false, reflection: false, startButton: false),
            "dock-i-nostart.png", -1);
        // 大倍数 + 端点格悬停（方案 A）：只放大悬停格、两侧让位，检查不重合、不被窗口裁掉、
        // 两端各多出的透明余量是否够（窗口比胶囊宽 = DockSideOverflow×2）。
        await RenderOneAsync(MakeDock(animate: true, reflection: false, magnify: 1.8), "dock-j-boost-end.png", 0);
        await RenderOneAsync(MakeDock(animate: true, reflection: true, magnify: 1.8), "dock-k-boost-mid.png", 2);
        // 倒影 + 次级分区（次级分区以前完全不出倒影）：验证方框也有镜像、且贴着方框底边。
        await RenderOneAsync(MakeDock(animate: false, reflection: true, withSubfolder: true),
            "dock-l-reflect-sub.png", -1);
        // 真·运行状态：条目指向系统里正在跑的 exe，跑一轮真轮询再截图（不是手摆的假状态）。
        await RenderOneAsync(MakeDock(animate: false, reflection: false, liveRun: true),
            "dock-m-live-run.png", -1, null, w =>
            {
                log.AppendLine("  " + w.PreviewDockLiveRun());
                log.AppendLine("  " + w.PreviewDockToggle(1));
            });
        // 液态玻璃（用户那条配置的配方）+ 倒影 + 次级分区 + 开始按钮倒影：
        // 验证玻璃只铺在胶囊里、开始按钮和 2×2 方框都出镜像。
        // ponytail 2026-11-01: 玻璃预览必须走「壁纸采样」方案 —— 第 7 轮起「DWM 方案」
        // 的胶囊玻璃是一个独立 HWND（DockGlassWindow），RenderTargetBitmap 只渲染 WPF
        // 可视树，抓不到它，预览图会变成"没有玻璃"。这两张图要的是图层那条路的样子。
        bool previewSchemeWasEnabled = DesktopZones.Helpers.WallpaperSource.Enabled;
        DesktopZones.Helpers.WallpaperSource.Enabled = true;
        try
        {
            await RenderOneAsync(MakeDock(animate: false, reflection: true, withSubfolder: true, glass: true),
                "dock-n-glass.png", -1,
                null, w => log.AppendLine("  " + w.DebugDockGlass()), onScreen: true);
        // 判定自测：点图标「切前台 / 最小化」、文件夹横条（资源管理器打开位置匹配）
        await RenderOneAsync(MakeDock(animate: false, reflection: false),
            "dock-p-diag.png", -1, null, w =>
            {
                log.AppendLine("  " + w.PreviewDockFolders());
                log.AppendLine("  " + w.PreviewDockToggle(0));
                log.AppendLine("  " + w.PreviewDockToggle(1));
            });
        // 文件夹快捷方式：资源管理器开着那个文件夹时，图标下面要亮横条（真开一个窗口再判）
        var folderForTest = System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, "..", "foldertest"));
        try { System.IO.Directory.CreateDirectory(folderForTest); } catch { }
        await RenderOneAsync(MakeDock(animate: false, reflection: false, folderPath: folderForTest),
            "dock-q-folderbar.png", -1, null, w =>
            {
                w.RefreshDockRunStatesForTest();
                log.AppendLine("  folderItem=" + folderForTest);
                log.AppendLine("  " + w.PreviewDockFolders());
                log.AppendLine("  " + w.PreviewDockToggle(1));
            });
        // 玻璃 + 悬停 1.8（玻璃不该跟着放大，胶囊宽度也不变）
            await RenderOneAsync(MakeDock(animate: true, reflection: true, magnify: 1.8, glass: true),
                "dock-o-glass-hover.png", 2,
                null, w => log.AppendLine("  " + w.DebugDockGlass()), onScreen: true);
        }
        finally { DesktopZones.Helpers.WallpaperSource.Enabled = previewSchemeWasEnabled; }

        // 悬停恢复按钮自动展开（item 7）：开关开 → 合成 MouseEnter 后应自动展开；关 → 不展开。
        try
        {
            var hz = MakeDock(animate: false, reflection: false);
            var hw = new DesktopZones.Views.ZoneWindow(hz, zones, DesktopZones.Services.ShellIconService.Instance)
            { Left = -6000, Top = -6000, ShowInTaskbar = false };
            hw.Show();
            await Task.Delay(400);
            log.AppendLine("hoverRestore(on):  " + await hw.PreviewHoverRestoreAsync());
            hz.DockHoverRestore = false;
            await Task.Delay(120);
            log.AppendLine("hoverRestore(off): " + await hw.PreviewHoverRestoreAsync());
            hw.Close();
        }
        catch (Exception ex) { log.AppendLine("hoverRestore FAILED: " + ex.Message); }

        // 高光门控自测：动效**关** → 悬停要铺高光（#18FFFFFF）；
        // 动效**开** → 不铺（上面几张 hover 变体打出来是 #00FFFFFF），避免和放大打架。
        try
        {
            var noFx = MakeDock(animate: false, reflection: false);
            var noFxWin = new DesktopZones.Views.ZoneWindow(
                noFx, zones, DesktopZones.Services.ShellIconService.Instance)
            { Left = -6000, Top = -6000, ShowInTaskbar = false };
            noFxWin.Show();
            await Task.Delay(500);
            noFxWin.UpdateLayout();
            noFxWin.PreviewDockHover(1);
            await Task.Delay(120);
            log.AppendLine("hover(animate=off): " + noFxWin.DebugDockState());
            noFxWin.Close();
        }
        catch (Exception ex)
        {
            log.AppendLine("hover(animate=off) FAILED: " + ex);
        }

        // 属性面板冒烟 + 截图（字段树/文案：悬停动效 / 显示倒影 / 磁贴模式）
        await RenderDockPanelShotAsync(dir, MakeDock(animate: true, reflection: true));

        // 预设卡截图：确认「一根长条」的缩略图观感
        try
        {
            RenderDockPresetCards(dir, () => MakeDock(animate: true, reflection: false));
            log.AppendLine("preset cards: ok");
        }
        catch (Exception ex)
        {
            log.AppendLine("preset cards FAILED: " + ex);
        }

        // 预设对话框截图：真开一次 LoadPresetDialog(PresetKind.Dock)，验证卡片选择器、
        // 标题文案、卡片版式都接上了（临时预设，截完就删）。
        try
        {
            await RenderDockPresetDialogAsync(dir, () => MakeDock(animate: true, reflection: false), log);
        }
        catch (Exception ex)
        {
            log.AppendLine("preset dialog FAILED: " + ex);
        }

        // 管理器链路冒烟：新建 → 加图标（宽高要跟着变）→ 最小化（恢复按钮）→ 显示 → 删除。
        // 用便携数据目录跑，别碰真实配置（见 _scratch 里的 Data\portable.flag）。
        try
        {
            var dock = zones.CreateDock("Dock smoke");
            await Task.Delay(400);
            log.AppendLine($"smoke/create: visible={dock.IsVisible} size={dock.Width:F0}x{dock.Height:F0} " +
                           $"win={(zones.GetZoneWindow(dock.Id) != null)} showHint={zones.IsZoneShown(dock.Id)}");
            zones.AddItem(dock.Id, @"C:\Windows\System32\notepad.exe");
            await Task.Delay(300);
            log.AppendLine($"smoke/add: size={dock.Width:F0}x{dock.Height:F0} items={dock.Items.Count} " +
                           $"x0={dock.Items[0].X:F0} y0={dock.Items[0].Y:F0}");

            // 运行状态数据源冒烟：真的枚举一次窗口，确认「有多少应用在跑 / 谁在前台」
            try
            {
                var snap = DesktopZones.Services.AppActivityService.Snapshot();
                var sample = string.Join(",", System.Linq.Enumerable.Take(snap.Keys, 6));
                var fgName = "";
                foreach (var v in snap.Values) if (v.IsForeground) fgName = v.ExeName;
                log.AppendLine($"smoke/activity: running={snap.Count} sample=[{sample}] " +
                               $"foreground={(fgName.Length > 0 ? fgName : "(none)")}");
            }
            catch (Exception ex)
            {
                log.AppendLine("smoke/activity FAILED: " + ex.Message);
            }

            // 次级分区：追加到末尾（单行），条体宽度要长一格
            double beforeW = dock.Width;            var subSmoke = zones.CreateSubfolder(dock, "smoke-sub");
            await Task.Delay(250);
            log.AppendLine($"smoke/subfolder: type={subSmoke.Type} x={subSmoke.X:F0} y={subSmoke.Y:F0} " +
                           $"w {beforeW:F0}->{dock.Width:F0} items={dock.Items.Count}");

            // 快捷栏预设：独立目录（Presets/Docks）+ 独立 Kind，存/读/取载荷一圈
            try
            {
                var presetSvc = DesktopZones.Services.PresetService.For(PresetKind.Dock);
                var saved = presetSvc.Save("smoke-dock-preset", dock.Clone());
                var back = presetSvc.LoadAll().FirstOrDefault(p => p.Name == "smoke-dock-preset");
                var payload = back == null ? null : DesktopZones.Services.PresetService.GetPayload(back)
                    as Zone;
                log.AppendLine($"smoke/preset: kind={saved.Kind} folder={presetSvc.Folder.Replace('\\', '/')} " +
                               $"loaded={(back != null)} payloadDock={payload?.DockMode} " +
                               $"grid={payload?.GridSize} tile={payload?.TileMode}");
                if (back != null) presetSvc.Delete(back.Id);
            }
            catch (Exception ex)
            {
                log.AppendLine("smoke/preset FAILED: " + ex);
            }

            // 管理界面冒烟：打开「快捷栏」页并截图（验证侧栏条目 + 列表行 + 副标题都正常）
            try
            {
                EnsureManagementWindow();
                if (_managementWindow != null)
                {
                    _managementWindow.Show();
                    _managementWindow.Activate();
                    await Task.Delay(500);
                    // 先让窗口 Loaded 里的默认导航跑完，再切到「快捷栏」页，否则会被它盖回去。
                    _managementWindow.ShowSection("docks");
                    await Task.Delay(700);
                    _managementWindow.UpdateLayout();
                    int mw = Math.Max(1, (int)Math.Round(_managementWindow.ActualWidth));
                    int mh = Math.Max(1, (int)Math.Round(_managementWindow.ActualHeight));
                    var rtb2 = new System.Windows.Media.Imaging.RenderTargetBitmap(mw, mh, 96, 96,
                        System.Windows.Media.PixelFormats.Pbgra32);
                    rtb2.Render(_managementWindow);
                    var enc2 = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc2.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb2));
                    using (var fs2 = System.IO.File.Create(System.IO.Path.Combine(dir, "dock-manager.png")))
                        enc2.Save(fs2);
                    log.AppendLine($"smoke/manager: section=docks size={mw}x{mh} ok");
                }
            }
            catch (Exception ex)
            {
                log.AppendLine("smoke/manager FAILED: " + ex);
            }

            zones.HideZone(dock.Id);
            await Task.Delay(500);
            log.AppendLine($"smoke/hide: visible={dock.IsVisible} minimized={zones.IsZoneMinimized(dock.Id)}");
            zones.ShowZone(dock);
            await Task.Delay(500);
            log.AppendLine($"smoke/show: visible={dock.IsVisible} minimized={zones.IsZoneMinimized(dock.Id)} " +
                           $"size={dock.Width:F0}x{dock.Height:F0}");
            zones.FullHideZone(dock.Id);
            await Task.Delay(200);
            log.AppendLine($"smoke/fullhide: visible={dock.IsVisible} shown={zones.IsZoneShown(dock.Id)}");
            zones.DeleteZone(dock.Id);
            log.AppendLine($"smoke/delete: zones={zones.Zones.Count(z => z.DockMode)} docks-left");
        }
        catch (Exception ex)
        {
            log.AppendLine("smoke/FAILED: " + ex);
        }

        System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "dock-preview-dims.txt"), log.ToString());
    }

    /// <summary>自测：把播放器两种形态各渲染成 PNG（离屏窗口 + RenderTargetBitmap），
    /// 用于在没有桌面交互的情况下检查布局/封面/字体是否正常。</summary>
    async Task RenderMediaPreviewsAsync(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        MediaSessionService.Instance.EnsureStarted();
        await Task.Delay(1200);   // 等 SMTC 会话 + 封面解码
        MediaSessionService.Instance.SuspendRefresh(true);   // 预览期间别让真实会话覆盖注入状态

        var cover = MakePreviewCover();
        await RenderMediaOneAsync(dir, MediaDisplayMode.Bars, 380, 190, false, "media-bars.png", cover);
        await RenderMediaOneAsync(dir, MediaDisplayMode.Bars, 380, 190, true, "media-bars-tile.png", cover);
        // 隐藏下半部分：条区高度应与上一张完全一致（下方留空）
        await RenderMediaOneAsync(dir, MediaDisplayMode.Bars, 380, 190, false, "media-bars-nopan.png", cover,
            showTrackInfo: false);
        await RenderMediaOneAsync(dir, MediaDisplayMode.Vinyl, 500, 320, false, "media-vinyl.png", cover);
        await RenderMediaOneAsync(dir, MediaDisplayMode.Vinyl, 500, 320, true, "media-vinyl-tile.png", cover);

        // 属性面板冒烟：两种形态各构建一次字段树，任何 XAML/字段绑定问题都会在这里抛出来
        try
        {
            var panel = new DesktopZones.Views.Components.PropertyPanel();
            panel.Width = 360;
            panel.Height = 900;
            foreach (var mode in new[] { MediaDisplayMode.Bars, MediaDisplayMode.Vinyl })
            {
                var probe = new DesktopMediaPlayer
                {
                    Mode = mode,
                    TileMode = mode == MediaDisplayMode.Bars,
                };
                panel.Target = probe;
                panel.Measure(new System.Windows.Size(360, 900));
                panel.Arrange(new Rect(0, 0, 360, 900));
                panel.UpdateLayout();
            }
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "panel-smoke.txt"), "panel-build-ok\n");
        }
        catch (Exception ex)
        {
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "panel-smoke.txt"),
                "panel-build-FAILED:\n" + ex + "\n");
        }
    }

    /// <summary>预览用封面：一小块渐变+光斑的"唱片封面"。</summary>
    static System.Windows.Media.Imaging.BitmapSource MakePreviewCover()
    {
        var dv = new System.Windows.Media.DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new System.Windows.Media.RadialGradientBrush(
                System.Windows.Media.Color.FromRgb(0x37, 0x7E, 0xA6),
                System.Windows.Media.Color.FromRgb(0x12, 0x1B, 0x33))
            { RadiusX = 0.9, RadiusY = 0.9 };
            bg.Freeze();
            dc.DrawRectangle(bg, null, new Rect(0, 0, 320, 320));

            var sunBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xF6, 0xD9, 0x8A));
            sunBrush.Freeze();
            dc.DrawEllipse(sunBrush, null, new System.Windows.Point(158, 112), 58, 58);

            var hillBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x1B, 0x3A, 0x4A));
            hillBrush.Freeze();
            var hill = new System.Windows.Media.StreamGeometry();
            using (var g = hill.Open())
            {
                g.BeginFigure(new System.Windows.Point(-10, 330), true, true);
                g.LineTo(new System.Windows.Point(96, 196), true, false);
                g.LineTo(new System.Windows.Point(198, 330), true, false);
            }
            hill.Freeze();
            dc.DrawGeometry(hillBrush, null, hill);

            var hill2 = new System.Windows.Media.StreamGeometry();
            using (var g = hill2.Open())
            {
                g.BeginFigure(new System.Windows.Point(120, 330), true, true);
                g.LineTo(new System.Windows.Point(228, 214), true, false);
                g.LineTo(new System.Windows.Point(330, 330), true, false);
            }
            hill2.Freeze();
            var hill2Brush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x13, 0x2B, 0x38));
            hill2Brush.Freeze();
            dc.DrawGeometry(hill2Brush, null, hill2);

            var dot = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xEC, 0xB4, 0x60));
            dot.Freeze();
            dc.DrawEllipse(dot, null, new System.Windows.Point(250, 250), 26, 26);
        }
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(320, 320, 96, 96,
            System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    async Task RenderMediaOneAsync(string dir, MediaDisplayMode mode,
        double width, double height, bool tileMode, string fileName,
        System.Windows.Media.Imaging.BitmapSource cover, bool showTrackInfo = true)
    {
        var player = new DesktopMediaPlayer
        {
            Mode = mode,
            TileMode = tileMode,
            IsVisible = true,
            X = -6000,
            Y = -6000,
            Width = width,
            Height = height,
            EnableLiquidGlass = false,
            ShowTrackInfo = showTrackInfo,
        };
        if (mode == MediaDisplayMode.Bars)
        {
            player.BarsModeWidth = width;
            player.BarsModeHeight = height;
            // 预览图要有底才看得见内容（磁贴模式本来就是全透明）
            if (!tileMode) player.FillColor = "#B3101418";
        }
        else
        {
            player.VinylModeWidth = width;
            player.VinylModeHeight = height;
            player.FillColor = "#B3101418";
        }

        var win = new MediaPlayerWidget(player, _widgetService!)
        {
            Left = -6000,
            Top = -6000,
            Width = width,
            Height = height,
            ShowInTaskbar = false,
        };
        win.Show();
        await Task.Delay(900);
        // 先把姿态/电平摆好，再注入媒体状态（注入会触发 SetPlaying(true)），
        // 最后只等一小会儿就截图 —— 躲开 1s 轮询把注入状态覆盖掉。
        try { win.Disc.PrimePreviewPose(); } catch { }
        try { win.Arm.PrimePreviewPose(); } catch { }
        try { win.Bars.PrimePreviewLevels(); } catch { }
        MediaSessionService.Instance.InjectPreview(new MediaNowPlaying
        {
            Title = "夜航星",
            Artist = "不才",
            Album = "示例专辑",
            SourceApp = "preview",
            State = MediaPlaybackState.Playing,
        }, cover);
        await Task.Delay(120);
        try { win.Disc.PrimePreviewPose(); } catch { }
        try { win.Arm.PrimePreviewPose(); } catch { }
        try { win.Bars.PrimePreviewLevels(); } catch { }
        win.UpdateLayout();
        try
        {
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "preview-dims.txt"),
                $"{fileName}: win={win.ActualWidth:F0}x{win.ActualHeight:F0} " +
                $"bars={win.Bars.ActualWidth:F0}x{win.Bars.ActualHeight:F0} " +
                $"disc={win.Disc.ActualWidth:F0}x{win.Disc.ActualHeight:F0} " +
                $"playing={MediaSessionService.Instance.Now.IsPlaying} " +
                $"hasSession={MediaSessionService.Instance.Now.HasSession} " +
                $"art={(MediaSessionService.Instance.Artwork != null)}\n");
        }
        catch { }

        int pw = Math.Max(1, (int)Math.Round(win.ActualWidth * 2));
        int ph = Math.Max(1, (int)Math.Round(win.ActualHeight * 2));
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(pw, ph, 192, 192,
            System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(win);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        using (var fs = System.IO.File.Create(System.IO.Path.Combine(dir, fileName)))
            enc.Save(fs);
        win.Close();
    }
#endif

#if DEBUG
    void RunContextMenuDiagnostic()
    {
        try
        {
            var cmStyle = TryFindResource(typeof(System.Windows.Controls.ContextMenu)) as System.Windows.Style;
            var miStyle = TryFindResource(typeof(System.Windows.Controls.MenuItem)) as System.Windows.Style;
            var sepStyle = TryFindResource(typeof(System.Windows.Controls.Separator)) as System.Windows.Style;
            System.Diagnostics.Debug.WriteLine(
                $"[MenuDiag] resources cm={(cmStyle != null)} mi={(miStyle != null)} sep={(sepStyle != null)}");

            var w = new Window
            {
                Width = 120, Height = 60,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = System.Windows.Media.Brushes.Transparent,
                ShowInTaskbar = false,
                Left = -32000, Top = -32000,
                Topmost = true
            };
            var host = new System.Windows.Controls.Border { Width = 80, Height = 24 };
            w.Content = host;
            w.Show();

            var cm = new System.Windows.Controls.ContextMenu();
            var mi = new System.Windows.Controls.MenuItem { Header = "DiagItem" };
            var sep = new System.Windows.Controls.Separator();
            cm.Items.Add(mi);
            cm.Items.Add(sep);
            host.ContextMenu = cm;
            cm.PlacementTarget = host;
            cm.Opened += (_, _) =>
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[MenuDiag] opened cmStyle={(cm.Style != null)} cmTemplate={(cm.Template != null)} " +
                    $"miStyle={(mi.Style != null)} miTemplate={(mi.Template != null)} miH={(int)mi.ActualHeight} " +
                    $"cmBg={((cm.Background as System.Windows.Media.SolidColorBrush)?.Color.ToString() ?? "null")} " +
                    $"miBg={((mi.Background as System.Windows.Media.SolidColorBrush)?.Color.ToString() ?? "null")} " +
                    $"sepStyle={(sep.Style != null)} sepTemplate={(sep.Template != null)}");
            };
            cm.IsOpen = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { cm.IsOpen = false; } catch { }
                try { w.Close(); } catch { }
                System.Diagnostics.Debug.WriteLine("[MenuDiag] done");
            }), DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MenuDiag] ERROR {ex}");
        }
    }
#endif

    // ── Tray ──

    private void CreateTrayIcon()
    {
        var appIcon = CreateAppIcon();
        _trayIcon = new TrayIconService(appIcon, _loc["App.TrayTooltip"]);
        UpdateTrayEvents();
    }

    private void UpdateTrayTooltip()
    {
        _trayIcon?.UpdateTooltip(_loc["App.TrayTooltip"]);
        UpdateTrayEvents();
    }

    /// <summary>
    /// 当前语言包被卸载/停用 → 界面已回退。写回配置并把托盘气泡打出来，
    /// 避免下次启动又拿着一个不存在的 code。
    /// </summary>
    private void OnLanguageFallback(string previous, string current)
    {
        try
        {
            var cfg = _configService?.Load();
            if (cfg != null && !string.Equals(cfg.Language, current, StringComparison.OrdinalIgnoreCase))
            {
                cfg.Language = current;
                _configService!.Save(cfg);
            }
        }
        catch { }
        var name = _loc.NativeLanguageNames.TryGetValue(current, out var native) ? native : current;
        _trayIcon?.ShowBalloonTip(_loc["Plugin.PageTitle"], _loc.Get("Plugin.Language.Fallback", name));
        Helpers.DzTrace.Always($"[i18n] language pack for '{previous}' is gone; fell back to '{current}'");
    }

    private void UpdateTrayEvents()
    {
        if (_trayIcon == null) return;

        _trayIcon.LeftClick -= TrayLeftClick;
        _trayIcon.DoubleClick -= TrayDoubleClick;
        _trayIcon.ManageZones -= TrayManage;
        _trayIcon.Exit -= TrayExit;
        _trayIcon.LanguageSelected -= TrayLanguage;

        _trayIcon.LeftClick += TrayLeftClick;
        // 只挂一次：UpdateTrayEvents 在切语言 / 更新 tooltip 时也会调用，
        // 以前每次都 += 而从不 -=，通知错误会越弹越多。
        _trayIcon.NotifyError -= OnTrayError;
        _trayIcon.NotifyError += OnTrayError;
        // ponytail 2026-08-24: 给非 App 内部代码（SettingsPage 等）一个走托盘气泡的入口，
        // 避免 SettingsPage 还要反射 / 强转才能拿到 _trayIcon。失败时静默 return。
        App.Notify = (title, body) => _trayIcon?.ShowBalloonTip(title, body);
        _trayIcon.DoubleClick += TrayDoubleClick;
        _trayIcon.ManageZones += TrayManage;
        _trayIcon.Exit += TrayExit;
        _trayIcon.LanguageSelected += TrayLanguage;
    }

    /// <summary>托盘出错：写日志（Release 也写）+ 尝试弹气泡（图标没注册上时气泡也会失败）。</summary>
    void OnTrayError(string msg)
    {
        Helpers.DzTrace.Always("[Tray] " + msg);
        try { _trayIcon?.ShowBalloonTip(_loc["Toast.TrayError.Title"], msg); } catch { }
    }

    private void TrayLeftClick() { /* no-op: don't auto-restore zones */ }
    private void TrayDoubleClick() => ShowManagementWindow();
    // ponytail: 2026-08-23 — the tray's 全部显示/全部隐藏 used to act on zones ONLY,
    // so the sticky note (and any clock/calendar) stayed on the desktop after "hide
    // all" — reported as "全部隐藏时便签不隐藏". Now they cover every window type:
    // route through the management window's batch methods when it exists (those also
    // open never-opened widgets on Show All), otherwise sweep the live app windows
    // directly so the behavior holds even with StartMinimized.
    /// <summary>「拿不到播放信息」的托盘提示是否已经弹过（整个进程只弹一次）。</summary>
    bool _missingSmtcHintShown;

    /// <summary>
    /// 网易云音乐默认不把播放信息交给 Windows（SMTC），系统里就查不到歌名 / 封面 ——
    /// 不是本程序能"修"的（FluentFlyout 作者的回复也是同一句话：他们没把播放信息共享给系统），
    /// 但它自己的设置里有一个开关。认出来的时候提示一次，比让用户猜为什么只有动画没有字有用。
    /// </summary>
    void MaybeHintMissingSmtc()
    {
        if (_missingSmtcHintShown) return;
        try
        {
            var now = MediaSessionService.Instance.Now;
            if (!now.IsPlaying || !now.FromFallback) return;
            if (now.Title.Length > 0) return;                       // 有歌名就不用提示
            if (!MediaArtworkFallback.LooksLikeNetEase("", now.SourceApp)) return;
            _missingSmtcHintShown = true;
            _trayIcon?.ShowBalloonTip(_loc["Toast.SmtcHint.Title"], _loc["Toast.SmtcHint.Body"], 9000);
        }
        catch { }
    }

    private void TrayShowAll(bool staggered = true)
    {
        _zoneManager?.ShowAll(staggered);
        Services.ZoneBayService.Instance.ShowAll();
        if (_managementWindow != null)
        {
            if (staggered) _managementWindow.ShowAllWidgetsFromVm();
            else _managementWindow.ShowAllWidgetsInstant();
        }
        else
        {
            try
            {
                foreach (var w in System.Windows.Application.Current.Windows.OfType<ClockWidget>().ToList())
                    w.ShowClock();
                foreach (var w in System.Windows.Application.Current.Windows.OfType<CalendarWidget>().ToList())
                    w.ShowCalendar();
                foreach (var w in System.Windows.Application.Current.Windows.OfType<MediaPlayerWidget>().ToList())
                    w.ShowPlayer();
                foreach (var w in System.Windows.Application.Current.Windows.OfType<StickyNoteWindow>().ToList())
                    w.ShowNote();
                foreach (var w in System.Windows.Application.Current.Windows.OfType<PluginWidgetWindow>().ToList())
                    w.ShowWidget();
            }
            catch { }
        }
    }
    private void TrayHideAll()
    {
        _zoneManager?.HideAll();
        Services.ZoneBayService.Instance.HideAll();
        if (_managementWindow != null)
        {
            _managementWindow.HideAllWidgetsFromVm();
        }
        else
        {
            try
            {
                foreach (var w in System.Windows.Application.Current.Windows.OfType<ClockWidget>().ToList())
                    if (w.MainContent.Visibility == Visibility.Visible) w.HideClock();
                foreach (var w in System.Windows.Application.Current.Windows.OfType<CalendarWidget>().ToList())
                    if (w.MainContent.Visibility == Visibility.Visible) w.HideCalendar();
                foreach (var w in System.Windows.Application.Current.Windows.OfType<MediaPlayerWidget>().ToList())
                    if (w.MainContent.Visibility == Visibility.Visible) w.HidePlayer();
                foreach (var w in System.Windows.Application.Current.Windows.OfType<StickyNoteWindow>().ToList())
                    if (w.MainContent.Visibility == Visibility.Visible) w.HideNote();
            }
            catch { }
        }
    }
    // ponytail 2026-08-27: 双击桌面逻辑依据 — 用模型 IsVisible 判断。
    // 全隐藏(FullHideAll)会把窗口全部关闭，不能再靠窗口可见性判断；
    // 模型 IsVisible 与 FullHideAll/ShowAll 的持久化一致。
    bool AnyWidgetHidden()
    {
        try
        {
            if (_zoneManager != null)
            {
                foreach (var z in _zoneManager.Zones)
                {
                    // 合并分区里的子分区随主分区一起显示/隐藏，跳过，避免误判。
                    if (z.MergedGroupMembership.GroupId.HasValue
                        && z.MergedGroupMembership.SubZoneIds.Count == 0)
                        continue;
                    if (!z.IsVisible) return true;
                }
            }
            if (_widgetService != null)
            {
                foreach (var c in _widgetService.Clocks)
                    if (!c.IsVisible) return true;
                foreach (var cal in _widgetService.Calendars)
                    if (!cal.IsVisible) return true;
                foreach (var media in _widgetService.MediaPlayers)
                    if (!media.IsVisible) return true;
            }
            if (_notesService != null)
            {
                foreach (var n in _notesService.Notes)
                    if (!n.IsVisible) return true;
            }
            foreach (var pw in Services.PluginService.Instance.Widgets)
                if (!pw.IsVisible) return true;
        }
        catch { }
        return false;
    }

    // ponytail 2026-08-27: 全部隐藏 — 与左侧边栏「全部隐藏」按钮一致(FullHideAll：
    // 关闭所有组件窗口并持久化 IsVisible=false)。分区用 FullHideAll。
    private void TrayFullHideAll()
    {
        if (_managementWindow == null) EnsureManagementWindow();
        _managementWindow?.FullHideAll();
    }

    // ponytail 2026-08-27: 全局热键注册失败兜底(冲突 / hwnd 未就绪)→ 静默 + debug。
    void TryRegisterHotkey(int id, int modifiers, int vk)
    {
        if (_mainHwnd == IntPtr.Zero) return;
        // 先无条件注销：切到「无」(modifiers==0 或 vk==0) 时必须释放旧热键，
        // 否则旧的 Ctrl+Shift+X 会继续拦截。
        NativeMethods.UnregisterHotKey(_mainHwnd, id);
        if (vk == 0 || modifiers == 0) return;
        if (!NativeMethods.RegisterHotKey(_mainHwnd, id, (uint)modifiers, (uint)vk))
            System.Diagnostics.Debug.WriteLine($"[DeskOrder] Hotkey id=0x{id:X} (mods=0x{modifiers:X}, key=0x{vk:X}) register failed");
    }

    private void TrayManage() => ShowManagementWindow();
    private void TrayExit() => ShutdownApplication();

    /// <summary>托盘语言菜单：写配置 + 立即切换（含语言包新增的语言）。</summary>
    private void TrayLanguage(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return;
        try
        {
            var cfg = _configService?.Load();
            if (cfg != null && !string.Equals(cfg.Language, code, StringComparison.OrdinalIgnoreCase))
            {
                cfg.Language = code;
                _configService!.Save(cfg);
            }
        }
        catch (Exception ex)
        {
            Helpers.DzTrace.Always("[i18n] cannot persist language: " + ex.Message);
        }
        _loc.TrySetLanguage(code);
    }

    // ── Widget window management ──

    private void OpenNoteWindow(Models.StickyNote note)
    {
        if (_notesService == null) return;
        if (_notesService.Windows.ContainsKey(note.Id)) return;
        var window = new StickyNoteWindow(note, _notesService);
        window.Closed += (_, _) => _notesService.Windows.Remove(note.Id);
        _notesService.Windows[note.Id] = window;
        window.Show();
    }

    // ponytail: tray + window title both want the same image. Exposed as a public
    // static so XAML can bind via {x:Static Application.AppIcon} without a
    // xaml-side indirection. Lazily resolved on first access.
    public static System.Windows.Media.ImageSource AppIcon => _appIconImage ??= IconToImageSource(CreateAppIcon());
    private static System.Windows.Media.ImageSource? _appIconImage;

    private void ShowManagementWindow()
    {
        EnsureManagementWindow();
        _managementWindow!.Show();
        _managementWindow.Activate();
        _managementWindow.WindowState = WindowState.Normal;
    }

    /// <summary>Create the ManagementWindow (if it doesn't exist yet) WITHOUT showing it.
    /// Needed because the property editor (PropertyWindowService) routes through the
    /// ManagementWindow, and with StartMinimized=true the window is never constructed at
    /// startup — so opening a SubFolder/zone settings panel before first opening the
    /// management UI would otherwise silently no-op.
    ///
    /// Phase 2：启动不再调用本方法（启动只恢复挂件，见 <see cref="RestoreVisibleWidgetsAtStartup"/>），
    /// 只有真正需要管理界面（托盘菜单/双击桌面/属性窗口路由）时才建。</summary>
    public void EnsureManagementWindow()
    {
        if (_managementWindow != null) return;
        _managementWindow = new ManagementWindow(_zoneManager!, _configService!, _notesService, _widgetService, _panelService);
        _managementWindow.Closed += (_, _) => _managementWindow = null;
        _managementWindow.Icon = AppIcon;
    }

    /// <summary>
    /// Phase 3（启动收尾）：把插件代码加载、分区坞建窗、插件挂件恢复挪到「10 startup complete」
    /// 之后执行（ApplicationIdle）。顺序有依赖：先加载插件（ZoneBay 建坞要按插件注册的
    /// zone-bar 描述符找类型、插件挂件窗口要按插件注册的组件类型建窗）→ 再初始化分区坞 →
    /// 最后恢复插件挂件窗口。每一步单独 try/catch：收尾失败只记日志，不影响已启动完成的主程序。
    /// </summary>
    void OnDeferredStartupWork()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // 1) 系统主题/强调色实时监听 + 右键菜单调色板/全局菜单钩子。
        //    三者都不参与首帧渲染（Apply 已把当前主题落地），但监听要建隐藏消息窗口，
        //    实测占启动关键路径 ~200ms，所以排到这里；排在收尾最前面，托盘/右键菜单
        //    真正被用户打开时一定已就绪。
        try
        {
            ThemeService.StartListeningToSystem();
            // 右键菜单调色板:跟随 Windows 系统主题(与应用主题无关,管理界面不受影响)。
            MenuThemeService.Start();
            // 全局菜单钩子:托盘菜单等代码创建的 ContextMenu 也套同一套 Win11 外观 + 毛玻璃。
            AcrylicHelper.EnsureGlobalContextMenuHook();
        }
        catch (Exception ex)
        {
            WriteCrashLog("DeferredThemeHooks", ex);
            DzTrace.Always("[Theme] deferred theme/menu hooks failed: " + ex.Message);
        }

        // 2) 插件代码加载
        bool codePluginsLoaded = false;
        try
        {
            codePluginsLoaded = Services.PluginService.Instance.LoadCodePluginsDeferred();
        }
        catch (Exception ex)
        {
            WriteCrashLog("DeferredPluginLoad", ex);
            DzTrace.Always("[Plugin] deferred load failed: " + ex.Message);
        }
        // 3) 分区坞建窗（要按已加载插件的 zone-bar 描述符找类型）
        try
        {
            if (_zoneManager != null && _configService != null)
                Services.ZoneBayService.Instance.Initialize(
                    Services.PluginService.Instance, _zoneManager, _configService);
        }
        catch (Exception ex)
        {
            WriteCrashLog("DeferredZoneBayInit", ex);
            DzTrace.Always("[ZoneBay] deferred init failed: " + ex.Message);
        }
        try
        {
            // 启动恢复挂件时插件还没加载，RestoreWidgets 会被跳过（避免开出不可用占位窗）；
            // 代码插件加载完成后在这里补一次。安全模式/插件关闭时上面没跑加载，
            // 启动路径已按原行为恢复过（占位窗），不重复。
            if (codePluginsLoaded)
                Services.PluginService.Instance.RestoreWidgets();
        }
        catch (Exception ex)
        {
            DzTrace.Always("[Plugin] deferred widget restore failed: " + ex.Message);
        }
        sw.Stop();
        DzTrace.Always($"[Startup] deferred work done in {sw.ElapsedMilliseconds} ms (plugins/zonebay/widgets)");
        StartupTrace("11 deferred startup work done");

        // 4) ponytail 2026-12-05: 桌面右键菜单收尾。必须排在插件加载 / 分区坞初始化之后 ——
        //    菜单树里的分区坞与插件组件条目要读插件注册表，动作 new:plugwidget / new:zonebay
        //    也要等插件就绪才有意义。放在 "11" 打点之后：刷新注册表/动作可能弹模态框，
        //    不拖慢启动耗时统计。失败只记日志，不影响已经启动完成的主程序。
        try
        {
            Services.DesktopContextMenuService.Instance.RefreshIfEnabled();
        }
        catch (Exception ex)
        {
            DzTrace.Always("[CtxMenu] refresh on startup failed: " + ex.Message);
        }

        // 先在同一临界区里「取快照 + 清空 + 置完成标志」：ActivationListener 里排队的动作要么
        // 被收进本次快照，要么看到完成标志后直接 Dispatcher 派发，不会两头都漏。
        List<string> pendingActions;
        lock (_pendingShellMenuActionsLock)
        {
            pendingActions = new List<string>(_pendingShellMenuActions);
            _pendingShellMenuActions.Clear();
            _deferredStartupDone = true;
        }
        foreach (var a in pendingActions)
            ExecuteShellMenuAction(a);
    }

    /// <summary>
    /// 执行一条桌面右键菜单动作（动作 id 见 <see cref="Services.DesktopContextMenuService"/>）。
    ///
    /// 调用方保证在 UI 线程：首实例启动收尾本身就在 UI 线程；运行期由 ActivationListener
    /// 经 Dispatcher.BeginInvoke 派发。整个方法包一层 try/catch —— 单个动作失败只记日志，
    /// 绝不把异常抛给 Dispatcher（否则会走全局未处理异常处理，桌面菜单点一下弹个错误框）。
    /// </summary>
    void ExecuteShellMenuAction(string action)
    {
        if (string.IsNullOrWhiteSpace(action)) return;
        var a = action.Trim();
        try
        {
            // 插件组件动作带参数（new:plugwidget:<pluginId>|<typeId>），先单独拆出来。
            const string plugWidgetPrefix = "new:plugwidget:";
            if (a.StartsWith(plugWidgetPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string rest = a[plugWidgetPrefix.Length..];
                int sep = rest.IndexOf('|');
                if (sep <= 0 || sep >= rest.Length - 1)
                {
                    Helpers.DzTrace.Always("[CtxMenu] 插件组件动作参数不合法: " + a);
                    return;
                }
                string pluginId = rest[..sep];
                string typeId = rest[(sep + 1)..];
                // 插件未加载 / 已禁用 / 组件类型不在注册表里时 CreateWidget 返回 null：
                // 注册表条目可能刚被另一实例的插件变化刷新过，点旧条目就是这种结果，记一行即可。
                if (Services.PluginService.Instance.CreateWidget(pluginId, typeId) == null)
                    Helpers.DzTrace.Always($"[CtxMenu] 插件组件不可用: {pluginId} / {typeId}");
                return;
            }

            switch (a.ToLowerInvariant())
            {
                case "manage":
                    ShowManagementWindow();
                    break;
                // ponytail 2026-12-05: 与托盘/热键语义严格一致 —— showall 用 staggered:false
                //（桌面菜单是"全局操作"，逐窗慢慢弹开像卡顿）；minimizeall = 折叠(TrayHideAll)，
                // hideall = 彻底隐藏(TrayFullHideAll)。都不弹二次确认：用户点的就是这两个动作本身，
                // 再问一遍只会打断。
                case "showall":
                    TrayShowAll(staggered: false);
                    break;
                case "minimizeall":
                    TrayHideAll();
                    break;
                case "hideall":
                    TrayFullHideAll();
                    break;
                // 「新建」：Windows 传统菜单的注册表静态级联只支持一级子菜单（二级正常、三级不渲染），
                // 所以菜单里它是叶子动作 —— 点它时在光标处弹出应用内子菜单再选类型。
                case "new-menu":
                    ShowNewItemMenu();
                    break;
                // 新建类：EnsureManagementWindow 只建不显示 —— 动作自己的编辑器/窗口会把界面带出来，
                // 不必把管理主窗口硬拉到前台。
                case "new:zone":
                    EnsureManagementWindow();
                    _managementWindow!.NewZone();
                    break;
                case "new:dock":
                    EnsureManagementWindow();
                    _managementWindow!.NewDock();
                    break;
                case "new:clock":
                    EnsureManagementWindow();
                    _managementWindow!.NewClock();
                    break;
                case "new:calendar":
                    EnsureManagementWindow();
                    _managementWindow!.NewCalendar();
                    break;
                case "new:note":
                    EnsureManagementWindow();
                    _managementWindow!.NewNote();
                    break;
                // 这两个会弹模态框：先把管理窗口真正 Show 出来当 owner，否则无主模态框可能
                // 跑到其它窗口后面（用户以为没反应）或出现在任务栏上找不到。
                case "new:merged":
                    ShowManagementWindow();
                    _managementWindow!.ShowCreateMergedGroupDialog();
                    break;
                case "new:media":
                    ShowManagementWindow();
                    _managementWindow!.NewMediaPlayer();
                    break;
                case "new:zonebay":
                    // 没有可用的 zonebar 插件（或还没加载完）时返回 null：只记日志，不打扰用户。
                    if (Services.ZoneBayService.Instance.CreateBarForFirstPlugin() == null)
                        Helpers.DzTrace.Always("[CtxMenu] new:zonebay: 没有可用的分区坞插件");
                    break;
                default:
                    Helpers.DzTrace.Always("[CtxMenu] 未知动作，忽略: " + a);
                    break;
            }
        }
        catch (Exception ex)
        {
            Helpers.DzTrace.Always("[CtxMenu] action '" + action + "' failed: " + ex.Message);
        }
    }

    /// <summary>
    /// 「新建」子菜单（桌面右键 → DeskOrder → 新建）。
    ///
    /// ponytail 2026-12-05: Windows 传统菜单的注册表静态级联只支持一级子菜单（实测二级正常、
    /// 三级不渲染；空 SubCommands+shell 与 ExtendedSubCommandsKey 两种写法都试过），所以注册表里
    /// 「新建」是叶子动作 new-menu：点它时在光标处弹出这个应用内菜单，由它继续走 new:zone /
    /// new:clock… 同一套动作分发。菜单沿用 WPF 侧统一主题（MenuThemeService + 全局右键菜单钩子），
    /// 观感与托盘菜单/管理界面右键菜单一致。
    /// </summary>
    void ShowNewItemMenu()
    {
        var menu = new System.Windows.Controls.ContextMenu
        {
            // MousePoint：直接开在光标处（贴着刚从传统菜单点下去的位置）。
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
            StaysOpen = false,
        };

        // 全屏透明遮罩（点外面关菜单用），菜单关闭时一起收掉。
        System.Windows.Window? catcher = null;
        // 菜单是否已经打开：Show() 本身会触发一次 Activated（那是遮罩自己的首次激活，
        // 不能当成"用户点了外面"，否则遮罩会立刻被自己的 Activated 关掉）。
        bool menuOpened = false;

        void CloseAll()
        {
            try { menu.IsOpen = false; } catch { }
            var c = catcher;
            catcher = null;
            try { c?.Close(); } catch { }
        }

        void Add(string label, string action)
        {
            var item = new System.Windows.Controls.MenuItem { Header = label };
            // 先收起菜单/遮罩，再执行动作：new:merged/new:media 会弹模态框，
            // 全屏遮罩如果还盖在最上层会把对话框挡住（看起来像点了没反应）。
            item.Click += (_, _) =>
            {
                CloseAll();
                Dispatcher.BeginInvoke(new Action(() => ExecuteShellMenuAction(action)),
                    System.Windows.Threading.DispatcherPriority.Background);
            };
            menu.Items.Add(item);
        }

        Add(_loc["Manage.Zones"], "new:zone");
        Add(_loc["Manage.Docks"], "new:dock");
        Add(_loc["Sidebar.MergedZones"], "new:merged");
        // 分区坞：只有装了 zonebar 插件才显示（与侧栏/管理页入口的可用性判断一致）。
        try
        {
            if (Services.ZoneBayService.Instance.HasAnyZoneBayPlugin)
                Add(_loc["ZoneBay.Nav"], "new:zonebay");
        }
        catch (Exception ex)
        {
            Helpers.DzTrace.Always("[CtxMenu] zone bay probe failed: " + ex.Message);
        }
        Add(_loc["Manage.Clocks"], "new:clock");
        Add(_loc["Manage.Calendars"], "new:calendar");
        Add(_loc["Manage.Notes"], "new:note");
        Add(_loc["Manage.MediaPlayers"], "new:media");

        // 插件组件动态条目：每个「插件 · 组件类型」一项（与插件页「新建组件」菜单同源）。
        try
        {
            foreach (var (record, descriptors) in Services.PluginService.Instance.GetWidgetPlugins())
            {
                string pluginName;
                try
                {
                    pluginName = Services.PluginService.Instance.GetLoaded(record.Id)?.Manifest.Name
                        .Get(_loc.CurrentLanguage) is { Length: > 0 } n ? n : record.Id;
                }
                catch { pluginName = record.Id; }
                foreach (var descriptor in descriptors)
                {
                    var typeName = string.IsNullOrWhiteSpace(descriptor.DisplayName)
                        ? descriptor.Id
                        : descriptor.DisplayName;
                    Add($"{pluginName} · {typeName}", $"new:plugwidget:{record.Id}|{descriptor.Id}");
                }
            }
        }
        catch (Exception ex)
        {
            Helpers.DzTrace.Always("[CtxMenu] enumerate widget plugins failed: " + ex.Message);
        }

        if (menu.Items.Count == 0) return; // 防御：固定项至少 8 个，正常走不到。

        // ponytail 2026-12-05: 桌面菜单唤起时应用通常不在前台，WPF ContextMenu 拿不到鼠标捕获，
        // 表现就是「点菜单外面关不掉」。这里加一层几乎透明的全屏遮罩窗口兜底：
        //   · 点遮罩任意位置 → 关菜单（首击若只用于激活窗口，Activated 也会兜底关）；
        //   · 菜单自己点 Esc / 选中条目 → 一并关掉遮罩。
        // 遮罩 alpha=1/255，肉眼不可见但可命中；用完即关，不留后台窗口。
        catcher = new System.Windows.Window
        {
            WindowStyle = System.Windows.WindowStyle.None,
            AllowsTransparency = true,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(1, 0, 0, 0)),
            ShowInTaskbar = false,
            Topmost = true,
            ResizeMode = System.Windows.ResizeMode.NoResize,
            Left = SystemParameters.VirtualScreenLeft,
            Top = SystemParameters.VirtualScreenTop,
            Width = Math.Max(1, SystemParameters.VirtualScreenWidth),
            Height = Math.Max(1, SystemParameters.VirtualScreenHeight),
        };
        catcher.PreviewMouseDown += (_, _) => CloseAll();
        // 首击若只用于激活窗口（拿不到 MouseDown），用「菜单已打开之后的再次 Activated」兜底；
        // Show() 那一次的首次激活不算（见 menuOpened 注释）。
        catcher.Activated += (_, _) => { if (menuOpened) CloseAll(); };
        catcher.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) CloseAll();
        };
        catcher.Closed += (_, _) => { try { menu.IsOpen = false; } catch { } };
        menu.Closed += (_, _) =>
        {
            menuOpened = false;
            var c = catcher;
            catcher = null;
            try { c?.Close(); } catch { }
        };

        try
        {
            catcher.Show();
            // PlacementTarget 给遮罩（MousePoint 定位与目标无关），避免个别 WPF 版本对
            // 无目标弹出菜单告警；菜单是 Popup，会显示在 Topmost 遮罩之上。
            menu.PlacementTarget = catcher;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.IsOpen = true;
            menuOpened = true;
        }
        catch (Exception ex)
        {
            Helpers.DzTrace.Always("[CtxMenu] new-menu popup failed: " + ex.Message);
            CloseAll();
        }
    }

    /// <summary>Phase 2：启动恢复可见挂件 —— 不依赖 ManagementWindow。
    ///
    /// 便签窗口一直由 App 自己管理（NotesService.Windows）；时钟/日历/播放器交给
    /// <see cref="WidgetWindows"/>（它写 WidgetService 的进程级窗口字典），插件挂件沿用
    /// PluginService.RestoreWidgets。窗口记录都在进程级字典里，所以之后懒建的管理窗口
    /// 能直接"认领"这些已开着的窗口，不会重复建窗。</summary>
    void RestoreVisibleWidgetsAtStartup()
    {
        if (_notesService != null)
        {
            foreach (var note in new System.Collections.Generic.List<Models.StickyNote>(_notesService.Notes))
            {
                if (!note.IsVisible) continue;
                try { OpenNoteWindow(note); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[RestoreWidgets] note {note.Id} failed: {ex}"); }
            }
        }
        try { WidgetWindows.RestoreVisible(_widgetService); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[RestoreWidgets] widgets failed: {ex}"); }

        // 诊断（Phase 2）：启动恢复完成后记一行"内存画像" —— 图标缓存字节 / 窗口数 /
        // 管理窗口是否已建。用户反馈"内存高"时，这一行足以区分是图标缓存、窗口数量，
        // 还是管理界面被提前创建；正常使用无副作用（只在 ApplicationIdle 跑一次）。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                using var proc = Process.GetCurrentProcess();
                double privMb = proc.PrivateMemorySize64 / 1024.0 / 1024.0;
                DzTrace.Always(
                    $"[Perf] 启动后 private≈{privMb:0.0}MB icons={ShellIconService.Instance.CachedBytes / 1024}KB " +
                    $"windows={Application.Current.Windows.Count} mgmt={_managementWindow != null}");
            }
            catch { }
        }), DispatcherPriority.ApplicationIdle);
    }

    private static Icon CreateAppIcon()
    {
        // Load icon from embedded resource or file
        string iconPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "Icons", "DesktopZones.ico");
        if (System.IO.File.Exists(iconPath))
        {
            return new Icon(iconPath, 32, 32);
        }

        // Fallback: create a simple blue icon if file not found
        int size = 32;
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.Transparent);

        using var brush = new SolidBrush(Color.FromArgb(30, 136, 229)); // #1E88E5
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.FillRectangle(brush, 2, 2, size - 4, size - 4);

        // Simple grid pattern
        using var lineBrush = new SolidBrush(Color.FromArgb(200, 255, 255, 255));
        g.FillRectangle(lineBrush, size / 2 - 1, 4, 2, size - 8);
        g.FillRectangle(lineBrush, 4, size / 2 - 1, size - 8, 2);

        return Icon.FromHandle(bitmap.GetHicon());
    }

    private static System.Windows.Media.ImageSource IconToImageSource(Icon icon)
    {
        using var bmp = icon.ToBitmap();
        var hBitmap = bmp.GetHbitmap();
        try
        {
            return System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap, IntPtr.Zero, System.Windows.Int32Rect.Empty,
                System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        }
        finally { NativeMethods.DeleteObject(hBitmap); }
    }

    // ── Sync methods: close windows for deleted widgets ──

    void SyncNotes()
    {
        if (_notesService == null) return;
        var activeIds = new HashSet<Guid>(_notesService.Notes.Select(n => n.Id));
        foreach (var kv in _notesService.Windows.ToList())
        {
            if (!activeIds.Contains(kv.Key))
            {
                try { kv.Value.Close(); } catch { }
                _notesService.Windows.Remove(kv.Key);
            }
        }
    }

    public void RegisterPanelHotkey(int modifiers, int key)
    {
        if (_mainHwnd != IntPtr.Zero)
        {
            NativeMethods.UnregisterHotKey(_mainHwnd, HOTKEY_ID_PANEL);
            NativeMethods.RegisterHotKey(_mainHwnd, HOTKEY_ID_PANEL, (uint)modifiers, (uint)key);
        }
    }

    public void UnregisterPanelHotkey()
    {
        if (_mainHwnd != IntPtr.Zero)
            NativeMethods.UnregisterHotKey(_mainHwnd, HOTKEY_ID_PANEL);
    }

    // ponytail 2026-08-27: 设置页改键后调用 — 重注册 3 个全局热键。
    public void ReRegisterGlobalHotkeys()
    {
        // 用运行中的 live config(设置页刚改的就是它)，不要从磁盘 Load()——
        // 否则「先注册后保存」的顺序会拿到旧值，改完要重启才生效。
        var cfg = _zoneManager?.GetConfig();
        if (cfg == null) return;
        TryRegisterHotkey(HOTKEY_ID_SHOW_ALL, cfg.ShowAllHotkey.Modifiers, cfg.ShowAllHotkey.Key);
        TryRegisterHotkey(HOTKEY_ID_HIDE_ALL, cfg.HideAllHotkey.Modifiers, cfg.HideAllHotkey.Key);
        TryRegisterHotkey(HOTKEY_ID_MIN_ALL, cfg.MinimizeAllHotkey.Modifiers, cfg.MinimizeAllHotkey.Key);
        // API v3：设置页改完全局热键后插件工具的一批也要按新配置重注册。
        RefreshPluginToolHotkeys();
    }

    // ponytail 2026-08-27: 设置页改勾后调用 — 开关桌面双击监听。
    public void SetDesktopDoubleClickEnabled(bool enabled)
    {
        if (enabled) AppDesktopDoubleClick.Install(true, () =>
        {
            bool anyHidden = AnyWidgetHidden();
            Dispatcher.Invoke(() => { if (anyHidden) TrayShowAll(staggered: false); else TrayFullHideAll(); });
        });
        else AppDesktopDoubleClick.Uninstall();
    }

    private void ShutdownApplication()
    {
        // 关闭闩锁必须抢在一切 teardown 之前：本方法随后会 ShutdownAll 插件、关托盘，
        // 期间任何 PluginsChanged → PluginsPage.Render() 都该被直接跳过。
        Helpers.AppLifetime.MarkShuttingDown();
        // Unregister all hotkeys
        if (_mainHwnd != IntPtr.Zero)
        {
            foreach (var id in _noteIdToHotkeyId.Values)
                NativeMethods.UnregisterHotKey(_mainHwnd, id);
            NativeMethods.UnregisterHotKey(_mainHwnd, HOTKEY_ID_PANEL);
            NativeMethods.UnregisterHotKey(_mainHwnd, HOTKEY_ID_SHOW_ALL);
            NativeMethods.UnregisterHotKey(_mainHwnd, HOTKEY_ID_HIDE_ALL);
            NativeMethods.UnregisterHotKey(_mainHwnd, HOTKEY_ID_MIN_ALL);
        }
        // 插件工具热键：先退订再注销 —— 下面的 ShutdownAll 会触发 CommandsChanged，
        // 那时若还挂着订阅就会在退出途中把热键重新注册回来。
        PluginToolService.Instance.CommandsChanged -= RefreshPluginToolHotkeys;
        UnregisterPluginToolHotkeys();
        _reminderService?.Dispose();
        AutoOrganizeService.Instance.Dispose();
        FileSyncService.Instance.Dispose();
        MediaSessionService.Instance.Shutdown();
        AudioLevelMeter.Shutdown();
        AudioSpectrumCapture.Shutdown();
        Services.ZoneBayService.Instance.Shutdown();
        _zoneManager?.Shutdown();
        Services.PluginService.Instance.ShutdownAll();
        _trayIcon?.Dispose();
        // ponytail 2026-08-27: 拆卸桌面双击钩子,避免 DLL 注入残留。
        AppDesktopDoubleClick.Uninstall();
        DisposeSingleInstance();
        // ponytail 2026-11-14: 拆钩子 + 静态服务收口 + 等后台写盘落完，再关进程
        // （幂等，Application_Exit 里还会再来一次）
        DetachHotkeySource();
        ShutdownStaticServices();
        FlushPendingConfigWrites();
        Current.Shutdown();
    }

    private void Application_Exit(object sender, ExitEventArgs e)
    {
        // 兜住不走 ShutdownApplication 的退出路径：UpdateService 的
        // Application.Current.Shutdown()、PluginsPage.RestartApp()，以及 Windows 注销/关机
        // 触发的默认 Shutdown。Application_Exit 在 DoShutdown() 里「关完所有窗口之后、
        // Dispatcher.BeginInvokeShutdown 之前」触发，刚好赶在模态 ShowDialog() 的返回点
        // 之前，所以那两条路径不需要各自再置一次闩锁。
        Helpers.AppLifetime.MarkShuttingDown();
        if (_mainHwnd != IntPtr.Zero)
        {
            foreach (var id in _noteIdToHotkeyId.Values)
                NativeMethods.UnregisterHotKey(_mainHwnd, id);
            NativeMethods.UnregisterHotKey(_mainHwnd, HOTKEY_ID_PANEL);
            NativeMethods.UnregisterHotKey(_mainHwnd, HOTKEY_ID_SHOW_ALL);
            NativeMethods.UnregisterHotKey(_mainHwnd, HOTKEY_ID_HIDE_ALL);
            NativeMethods.UnregisterHotKey(_mainHwnd, HOTKEY_ID_MIN_ALL);
        }
        PluginToolService.Instance.CommandsChanged -= RefreshPluginToolHotkeys;
        UnregisterPluginToolHotkeys();
        DetachHotkeySource();   // ponytail 2026-11-14: 拆热键 WndProc 钩子
        _reminderService?.Dispose();
        AutoOrganizeService.Instance.Dispose();
        FileSyncService.Instance.Dispose();
        MediaSessionService.Instance.Shutdown();
        AudioLevelMeter.Shutdown();
        AudioSpectrumCapture.Shutdown();
        Services.ZoneBayService.Instance.Shutdown();
        _zoneManager?.Shutdown();
        Services.PluginService.Instance.ShutdownAll();
        _trayIcon?.Dispose();
        // ponytail 2026-08-27: 拆卸桌面双击钩子,避免 DLL 注入残留。
        AppDesktopDoubleClick.Uninstall();
        DisposeSingleInstance();
        // ponytail 2026-11-14: 静态 timer / SystemEvents 收口 + 异步写盘收口
        // （必须在所有 Shutdown 之后，保证最后一次配置修改真的落盘）
        ShutdownStaticServices();
        FlushPendingConfigWrites();
    }

    void DisposeSingleInstance()
    {
        var ev = _activateEvent;
        _activateEvent = null;
        if (ev != null)
        {
            try { ev.Set(); } catch { }
            try { ev.Dispose(); } catch { }
        }
        try { _mutex?.Dispose(); } catch { }
        _mutex = null;
    }

    /// <summary>退出时拆掉热键 WndProc 钩子（幂等）。
    /// ponytail 2026-11-14(审计修订 views P2-15): 原来 AddHook 之后从不 RemoveHook，
    /// HwndSource 与 App 互相持有到进程结束。
    /// 注意：**只 RemoveHook，不 Dispose HwndSource** —— 它是 MainWindow 自己创建的源，
    /// 提前 Dispose 会在 WPF 关闭序列里销毁窗口 HWND；交给窗口/Dispatcher 正常收尾。</summary>
    void DetachHotkeySource()
    {
        var src = _hotkeySource;
        _hotkeySource = null;
        if (src == null) return;
        try { src.RemoveHook(HotkeyWndProc); } catch { }
    }

    /// <summary>退出前把后台写盘队列清空（见 ConfigService.FlushPendingWrites）。</summary>
    void FlushPendingConfigWrites()
    {
        try
        {
            if (!Services.ConfigService.FlushPendingWrites())
                System.Diagnostics.Debug.WriteLine("[ConfigService] 退出时仍有未落盘的配置写入（超时）");
        }
        catch { }
    }

    /// <summary>静态服务收口：停静态 DispatcherTimer / 退订 SystemEvents / 释放壁纸指纹 timer。
    /// ponytail 2026-11-14(审计修订 P2): ThemeService.Shutdown / MenuThemeService.Shutdown /
    /// WallpaperSource.Shutdown 由各自 owner 提供；不调用时进程退出虽会回收，但 WPF 关闭后
    /// SystemEvents 仍可能回调进已停的 Dispatcher。</summary>
    void ShutdownStaticServices()
    {
        try { Helpers.ThemeService.Shutdown(); } catch { }
        try { Helpers.MenuThemeService.Shutdown(); } catch { }
        try { Helpers.WallpaperSource.Shutdown(); } catch { }
    }

    static AppThemeMode ParseThemeMode(string? s) => s switch
    {
        "Light" => AppThemeMode.Light,
        "Dark"  => AppThemeMode.Dark,
        _       => AppThemeMode.System,
    };
}

// ponytail 2026-08-27: 桌面双击切换 全部显示/隐藏 — 装配 / 拆解 LowLevel 鼠标钩子。
static class AppDesktopDoubleClick
{
    // 双击阈值 — 沿用 Windows 默认 500ms / 10px (GetSystemMetrics SM_CXDOUBLECLK/SM_CYDOUBLECLK)。
    const int DoubleClickMs = 500;
    const int DoubleClickPx = 10;

    static IntPtr _hook;
    static DesktopHook.LowLevelMouseProc? _proc;
    static DateTime _lastDownUtc = DateTime.MinValue;
    static NativeMethods.POINT _lastDownPoint;
    static Action? _onDesktopDoubleClick;

    // Phase 1：钩子只在「前台是桌面/开始菜单/任务栏」时挂着。
    // WH_MOUSE_LL 会把**每一次**鼠标移动都投递到 UI 线程空转一遍；桌面美化软件常驻一个
    // 这样的钩子，日常用鼠标就是持续唤醒。改成用 SetWinEventHook(EVENT_SYSTEM_FOREGROUND)
    // 监听前台变化，按需装/卸（事件驱动、零轮询）。
    static IntPtr _winEvent;
    static DesktopHook.WinEventProc? _winEventProc;   // 必须保活，否则委托被 GC → 事件静默断掉
    static bool _enabled;                             // 前台监听是否在工作（Uninstall 后排队事件忽略）
    static bool _doubleClickOn;                       // 「双击桌面切换显示/隐藏」功能是否开启

    public static void Install(bool enabled, Action onDesktopDoubleClick)
    {
        Uninstall();
        _onDesktopDoubleClick = onDesktopDoubleClick;
        _doubleClickOn = enabled;
        // 前台监听本身与「双击功能是否开启」无关：快捷栏开始按钮的兜底钩子也要靠它门控
        // （见 DockStartButtonHook.SetShellForeground）。所以这里无论如何都装监听。
        _enabled = true;
        _winEventProc = OnForegroundChanged;
        try
        {
            _winEvent = DesktopHook.SetWinEventHook(DesktopHook.EVENT_SYSTEM_FOREGROUND,
                DesktopHook.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _winEventProc, 0, 0,
                DesktopHook.WINEVENT_OUTOFCONTEXT);
        }
        catch { _winEvent = IntPtr.Zero; }

        if (_winEvent == IntPtr.Zero)
        {
            // 拿不到前台事件就退回旧行为（钩子常驻）——功能不能因为优化静默消失。
            System.Diagnostics.Debug.WriteLine("[DeskOrder] SetWinEventHook failed, keep resident mouse hook");
            if (_doubleClickOn) EnsureMouseHook();
            DockStartButtonHook.SetShellForeground(true);
            return;
        }
        SyncMouseHook();   // 启动时前台可能已经是桌面，先同步一次
    }

    public static void Uninstall()
    {
        _enabled = false;
        _doubleClickOn = false;
        var we = _winEvent;
        _winEvent = IntPtr.Zero;
        if (we != IntPtr.Zero)
        {
            try { DesktopHook.UnhookWinEvent(we); } catch { }
        }
        _winEventProc = null;
        ReleaseMouseHook();
        DockStartButtonHook.SetShellForeground(false);
        _onDesktopDoubleClick = null;
    }

    // ── Phase 1：前台变化 → 按需装/卸 WH_MOUSE_LL ──

    static void OnForegroundChanged(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild,
        uint threadId, uint time)
    {
        try { if (_enabled && idObject == 0) SyncMouseHook(); } catch { }
    }

    /// <summary>永远按「当前前台」决策（而不是跟着事件序列），事件排队/错位也能自愈。</summary>
    static void SyncMouseHook()
    {
        if (!_enabled) return;
        bool shell = IsShellForeground();
        // 双击桌面功能没开就不装自己的钩子；但快捷栏开始按钮的兜底钩子仍要按前台门控。
        if (shell && _doubleClickOn) EnsureMouseHook();
        else ReleaseMouseHook();
        DockStartButtonHook.SetShellForeground(shell);
    }

    static bool IsShellForeground()
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        _clsBuf.Clear();
        if (DesktopHook.GetClassName(fg, _clsBuf, _clsBuf.Capacity) <= 0) return false;
        switch (_clsBuf.ToString())
        {
            // 桌面（Progman/WorkerW）与任务栏（含副屏）
            case "Progman":
            case "WorkerW":
            case "SHELLDLL_DefView":
            case "SysListView32":
            case "Shell_TrayWnd":
            case "Shell_SecondaryTrayWnd":
                return true;
            // 开始菜单 / 搜索宿主：类名是 UWP 的 CoreWindow，必须再按进程名确认，
            // 否则任何 UWP 应用在前台都会被误判成「开始菜单」。
            case "Windows.UI.Core.CoreWindow":
            case "Windows.UI.Input.InputSite.WindowClass":
                return AppActivityService.IsStartMenuOpen();
            default:
                return false;
        }
    }
    static readonly StringBuilder _clsBuf = new(64);

    static void EnsureMouseHook()
    {
        if (_hook != IntPtr.Zero) return;   // _hook 本身就是状态，天然幂等
        _proc = HookProc;
        try
        {
            // ponytail: LL hook hMod=IntPtr.Zero 表示用调用线程所在模块(本进程 EXE/DLL),
            // 适用于 .NET 托管进程,无需 GetModuleHandle。
            _hook = DesktopHook.SetWindowsHookEx(DesktopHook.WH_MOUSE_LL, _proc, IntPtr.Zero, 0);
        }
        catch { _hook = IntPtr.Zero; }
        if (_hook == IntPtr.Zero)
        {
            _proc = null;
            System.Diagnostics.Debug.WriteLine("[DeskOrder] Desktop double-click hook install failed");
            return;
        }
        _lastDownUtc = DateTime.MinValue;
        // 补记「装钩子之前没看见的那一下」：WinEvent 到达时左键通常还按着，
        // 说明这次前台切换就是由点击桌面造成的。不补记的话，从别的应用切到桌面后
        // 第一记双击会只选中桌面、不触发显示/隐藏切换。
        if ((DesktopHook.GetAsyncKeyState(DesktopHook.VK_LBUTTON) & 0x8000) != 0
            && NativeMethods.GetCursorPos(out var pt))
        {
            _lastDownUtc = DateTime.UtcNow;
            _lastDownPoint = pt;
        }
    }

    static void ReleaseMouseHook()
    {
        var h = _hook;
        _hook = IntPtr.Zero;
        _proc = null;
        _lastDownUtc = DateTime.MinValue;
        if (h == IntPtr.Zero) return;
        try { DesktopHook.UnhookWindowsHookEx(h); } catch { }
    }

    static IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && wParam == (IntPtr)DesktopHook.WM_LBUTTONDOWN)
        {
            var info = System.Runtime.InteropServices.Marshal.PtrToStructure<DesktopHook.MSLLHOOKSTRUCT>(lParam);
            // 仅「空白桌面」有效：按桌面自身窗口句柄判定（资源管理器里也有同名
            // SHELLDLL_DefView，按类名会误判），并用 LVM_HITTEST 排除桌面图标。
            IntPtr hwndAtPoint = DesktopHook.WindowFromPoint(info.pt);
            if (DesktopHook.IsDesktopBackground(hwndAtPoint, info.pt))
            {
                var now = DateTime.UtcNow;
                bool isDouble = (now - _lastDownUtc).TotalMilliseconds <= DoubleClickMs
                    && Math.Abs(info.pt.x - _lastDownPoint.x) <= DoubleClickPx
                    && Math.Abs(info.pt.y - _lastDownPoint.y) <= DoubleClickPx;
                _lastDownUtc = now;
                _lastDownPoint = info.pt;
                if (isDouble)
                {
                    _onDesktopDoubleClick?.Invoke();
                    _lastDownUtc = DateTime.MinValue; // 防连击
                }
            }
            else
            {
                _lastDownUtc = DateTime.MinValue;
            }
        }
        return DesktopHook.CallNextHookEx(_hook, nCode, wParam, lParam);
    }
}



