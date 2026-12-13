using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Threading;
using DeskOrder.PluginApi;
using DesktopZones.Helpers;
using DesktopZones.Models;
using DesktopZones.Services;
using DesktopZones.ViewModels;

namespace DesktopZones.Views.Components;

/// <summary>
/// Owns the floating property editors keyed by their target (one floating window
/// per target). Plus the bidirectional dedup between the docked panel (in the
/// right column of ManagementWindow) and the floating layer:
///   * <see cref="PopOutTarget"/> — called from "outside" (gear button on a zone
///     widget, etc.). If a floating already shows this target, focus it; if the
///     docked panel shows it, clear the docked target and open a floating at the
///     requester's position; otherwise open a fresh floating.
///   * <see cref="DockTarget"/> — called from "inside" the workspace (list row
///     click, drag floating title back to main window's right column). If a
///     floating already shows this target, close it; then set the docked panel
///     target and ensure the right column is visible.
/// Both paths converge on the rule "only one editor per target".
///
/// ponytail: positions are persisted per-target-Id in
/// <see cref="AppConfig.PropertyWindowRects"/>. When opening with no requester
/// the manager picks a 24-px cascade slot off any existing floating so two
/// new windows don't perfectly stack on top of each other. OpenOrFocus also
/// routes to <see cref="RestoreAndActivate"/> when the target already has a
/// floating — used by tab-strip clicks.
/// </summary>
public class PropertyWindowManager
{
    static PropertyWindowManager? _instance;
    public static PropertyWindowManager Instance => _instance ??= new PropertyWindowManager();

    readonly Dictionary<object, PropertyWindow> _floating = new();

    /// <summary>True when a floating editor currently owns this target.</summary>
    public bool HasFloating(object target) => _floating.ContainsKey(target);

    /// <summary>Get the floating window for a target, or null. Used by tab-strip click routing.</summary>
    public PropertyWindow? GetFloating(object target)
        => _floating.TryGetValue(target, out var w) ? w : null;

    /// <summary>
    /// 目标改名后刷新「设置界面里显示这个名字的地方」—— 停靠标签页 + 该目标的浮动编辑器
    /// (浮窗里的属性面板自己订阅 ZonesChanged/NotesChanged 会回填头部与名称输入框,
    /// 这里只负责标签页文字)。
    ///
    /// ponytail 2026-09-26: 分区/组合分区/便签可以在自己的窗口标题栏里直接改名,改完立即
    /// 落盘并抛事件 —— 标签页文字是唯一没挂在事件上的显示点,所以由改名方显式调一次。
    /// 按 TargetKey(稳定身份:Id / GroupId)匹配,而不是实例判等:组合分区的
    /// <see cref="MergedGroupTarget"/> 虽由 ConditionalWeakTable 缓存,但不同入口拿到的
    /// 包装实例不保证是同一个引用。
    /// </summary>
    public void RefreshEditorTitle(object? target)
    {
        if (target == null) return;
        var key = TargetKey(target);
        if (string.IsNullOrEmpty(key)) return;
        var title = TitleOf(target);

        foreach (var kv in _floating)
        {
            if (!ReferenceEquals(kv.Key, target))
            {
                try { if (TargetKey(kv.Key) != key) continue; }
                catch { continue; }
            }
            try { kv.Value.RefreshTabTitle(); } catch { /* 关窗动画中的残影 */ }
        }

        var main = Application.Current?.Windows.OfType<ManagementWindow>().FirstOrDefault();
        main?.DockedTabs?.UpdateTitle(key, title);
    }

    /// <summary>Pop-out flow — caller is a window outside the workspace (zone
    /// gear button, panel settings button, etc.). Honours the "no duplicate
    /// editor per target" rule by reusing an existing floating or by detaching
    /// the docked panel's same target before opening a new floating.
    /// <paramref name="anchorAtCursor"/>: gear 弹出用 — 窗口贴着 cursorScreen 右下
    /// 16px 开(无视历史 rect)。历史 rect 常恰好罩住 ⚙ 本身,窗口压着光标弹出时
    //  staged 残留 down 会命中 ✕,用户下一次点击(再点一次 ⚙)把窗口关掉,
    /// 表现为"设置界面永远打不开"。</summary>
    public void PopOutTarget(object target, ConfigService configService, ManagementWindow main, Window? requester = null, Point? cursorScreen = null, Size? initialSize = null, bool anchorAtCursor = false)
    {
        if (target == null) return;

        DzTrace.Log($"[PropWin] PopOutTarget: target={TargetKey(target)} floatingCount={_floating.Count} anchorAtCursor={anchorAtCursor} cursorScreen={cursorScreen?.ToString() ?? "null"}");

        // 1. Already floating — just activate.
        if (_floating.TryGetValue(target, out var existing))
        {
            DzTrace.Log($"[PropWin] PopOutTarget: 已有浮动窗口 IsVisible={existing.IsVisible} State={existing.WindowState} → {(existing.IsVisible ? "RestoreAndActivate" : "丢弃重开")}");
            if (existing.IsVisible)
            {
                RestoreAndActivate(existing);
                return;
            }
            // ponytail 2026-08-26: 关闭动画中/不可见的残影窗口 — 激活它用户也看不到
            // (正淡出),直接丢弃走全新打开。Closed 回调按实例判等,旧窗口的 Closed
            // 不会误删新窗口的条目。
            _floating.Remove(target);
        }

        // 2. Docked shows the same target — clear it so we don't end up with two
        //    editors for the same target.
        if (main.DockedPanel != null && ReferenceEquals(main.DockedPanel.Target, target))
            main.DockedPanel.Target = null;

        // ponytail: also remove the tab from the docked strip so it doesn't
        // linger as a stale entry when the floating window is open.
        var key = TargetKey(target);
        if (!string.IsNullOrEmpty(key) && main.DockedTabs != null)
            main.DockedTabs.CloseTab(key);

        // 3. 先定尺寸再定位置 —— 贴边开窗必须先知道窗口多大,才知道"光标右下方放不放得下"
        //    (ResolvePopPosition 的锚点翻转与 OpenFloating 的整窗钳位都依赖它)。
        var size = ResolveWindowSize(configService, initialSize);
        var pos = ResolvePopPosition(target, requester, main, configService, size, cursorScreen, anchorAtCursor);
        DzTrace.Log($"[SubFlyout] PopOutTarget: pos=({pos.x:F0},{pos.y:F0}) size={size.Width:F0}x{size.Height:F0} → OpenFloating");
        OpenFloating(target, configService, main, pos, size);
    }

    /// <summary>Dock flow — caller is a workspace row click or a floating-title
    /// drag-back. If a floating already shows this target, close it; then set
    /// the docked tab strip's active tab to this target and ensure the right
    /// column is visible. The strip → panel.Target sync lives in ManagementWindow.</summary>
    public void DockTarget(object target, ManagementWindow main)
    {
        if (target == null) return;

        // Close any floating for this target (dock back).
        if (_floating.TryGetValue(target, out var existing))
        {
            try { existing.Close(); } catch { }
        }

        if (main.DockedTabs == null) return;
        main.EnsurePropertyPanelVisible();
        // Open as preview tab; PinTab is called later when the user edits the target.
        main.DockedTabs.OpenOrFocus(TargetKey(target), TitleOf(target), IconOf(target));
    }

    /// <summary>Backward-compat alias — used by callers that don't care about the
    /// direction. Defaults to pop-out.</summary>
    public void OpenOrFocus(object target, ConfigService configService, ManagementWindow main, Window? requester = null)
        => PopOutTarget(target, configService, main, requester);

    public void CloseWindow(object target)
    {
        if (target != null && _floating.TryGetValue(target, out var w))
        {
            try { w.Close(); } catch { }
        }
    }

    /// <summary>Close every floating editor whose target IS <paramref name="target"/>
    /// or represents the same entity (same stable <see cref="TargetKey"/>) — the
    /// delete funnels call this right after removing a zone/component so a stale
    /// editor can't keep the deleted instance alive (further edits on it
    /// re-create ghost components and throw). Reference equality alone is not
    /// enough: a docked/floating editor may hold a different wrapper instance
    /// for the same entity (e.g. <see cref="MergedGroupTarget"/>).</summary>
    public void CloseAllFor(object target)
    {
        if (target == null) return;
        var key = TargetKey(target);
        var matches = new List<object>();
        foreach (var kv in _floating)
        {
            if (ReferenceEquals(kv.Key, target)) { matches.Add(kv.Key); continue; }
            if (string.IsNullOrEmpty(key)) continue;
            try
            {
                if (TargetKey(kv.Key) == key) matches.Add(kv.Key);
            }
            catch { /* key derivation failed — not a match */ }
        }
        foreach (var m in matches)
        {
            if (!_floating.TryGetValue(m, out var w)) continue;
            try { w.Close(); } catch { /* close animation already running */ }
        }
    }

    void OpenFloating(object target, ConfigService configService, ManagementWindow main, (double x, double y) pos, Size size)
    {
        var w = new PropertyWindow(target, configService);
        // ponytail 2026-08-26: Owner 只能挂到"已显示过"的窗口上 — WPF 对从未 Show 的
        // 窗口 set_Owner 抛 InvalidOperationException("无法将 Owner 属性设置为之前未显示的
        // Window"),EnsureManagementWindow 创建的管理窗口可能从未显示。IsVisible 为 true 时
        // 才挂 Owner,并再包一层 try/catch 兜底:任何异常都不阻断设置面板打开(浮动窗口
        // 本身 Topmost,无 Owner 也能正常显示)。
        // ponytail 2026-08-28: 最小化的窗口 IsVisible 仍为 true,但 Win32 会连带隐藏
        // minimized Owner 的所有 owned 窗口 — 浮窗 Show 完即被系统藏起,用户视角 =
        // "设置界面根本不出现"(实测 ownerState=Minimized 时 100% 复现)。挂 Owner 前必须
        // 排除最小化状态;无 Owner 的浮窗自身 Topmost + Activate,显示不受影响。
        if (main.IsVisible && main.WindowState != WindowState.Minimized)
        {
            try { w.Owner = main; }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[PropWin] Set Owner failed (non-fatal): {ex.Message}");
            }
        }
        // ponytail 2026-12-13: 整窗塞进工作区 —— 先按工作区压尺寸(同时临时降 MinWidth/MinHeight,
        // 否则 WPF 会把高度 coerce 回 480,钳位算出来的位置又偏了),再按真实尺寸夹左上角。
        // 老写法只夹左上角、且夹在设置尺寸之前,还只保证 120×48 的一角可见 —— 于是 y=cursor+16
        // 的贴光标弹窗在屏幕下半部会把整条底边(含"应用/取消"和最后几行字段)推出屏外,
        // 用户看到的就是"样式设置窗口显示不全、内容被卡掉"。
        var wa = MonitorHelper.WorkAreaDipContaining(
            new Point(pos.x + size.Width / 2, pos.y + size.Height / 2));
        size = FitWindowSize(w, size, wa);
        var fit = FitWindowPoint(pos.x, pos.y, size, wa);
        w.Width = size.Width;
        w.Height = size.Height;
        w.Left = fit.x;
        w.Top = fit.y;
        // Show 之后再兜一次底:布局完成后的 ActualWidth/ActualHeight 才是真值(MinHeight 收紧、
        // 跨屏 DPI 换算都可能和上面算的不同)。只在越界时动,正常情况是空操作。
        w.Loaded += (_, _) => EnsureFullyOnScreen(w);
        w.LocationChanged += (_, _) => SchedulePersist(target, w, configService);
        w.SizeChanged += (_, _) => SchedulePersist(target, w, configService);
        w.Closed += (_, _) =>
        {
            FlushPendingPersist();
            // 按实例判等:只清理自己的条目,避免旧窗口(残影)的 Closed 误删新窗口。
            if (_floating.TryGetValue(target, out var cur) && ReferenceEquals(cur, w))
                _floating.Remove(target);
        };
        // ponytail: flip the panel into "floating mode" — swap toggle icon to
        // dock-back, fire the spin animation. Subscribe DockRequested so the
        // same button that pops out can also dock back. DockTarget closes this
        // window (via _floating.Remove on Closed) and sets the docked target.
        w.Body.IsFloating = true;
        // ponytail 2026-08-25: floating editors previously had no Persist —
        // edits vanished on close. Wire the central dispatcher so every field
        // change flows to the owning service (ZoneManager / WidgetService /
        // NotesService / panel live config).
        main.WirePropertyPanelPersist(w.Body);
        w.Body.DockRequested += (_, _) => DockTarget(target, main);
        // ponytail: drag-out dock-back. When the user drags the title bar
        // toward the main window's right column, dock instead of repositioning.
        w.DockBackRequested += (_, args) =>
        {
            if (TryHandleDockBack(target, main, args.CursorScreen))
                args.Handled = true;
        };
        _floating[target] = w;
        DzTrace.Log($"[SubFlyout] OpenFloating: 即将 Show() — Left={w.Left:F0} Top={w.Top:F0} {w.Width:F0}x{w.Height:F0} Topmost={w.Topmost} State={w.WindowState} owner={w.Owner?.Title ?? "无"} ownerState={(w.Owner as ManagementWindow)?.WindowState.ToString() ?? "n/a"}");
        w.Show();
        // ponytail 2026-08-26: Show 后显式 Activate — 无 Owner 的浮动窗口也要抢到
        // 前台焦点,避免被分区窗口(桌面挂件)压住看不见。
        w.Activate();
        DzTrace.Log($"[SubFlyout] OpenFloating: Show 完成 — IsVisible={w.IsVisible} Left={w.Left:F0} Top={w.Top:F0} Opacity={w.Opacity}");
        // ponytail 2026-08-28: 诊断 — Show 后 500ms 间隔拍 4 次快照,定位
        // "Show 完成 IsVisible=True 但用户看不见"(淡入未跑 / 被自动关闭 / Owner 最小化连带隐藏)。
        var snapWin = w;
        var snapTitle = PropertyWindowManager.TitleOf(target);
        var snap = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        int ticks = 0;
        // ponytail 2026-11-14(审计修复 P2-12): 诊断 timer 必须随窗口关闭而停 ——
        // 否则窗口 2s 内被关掉时它还会继续 tick(并在已关窗上访属性),同时把窗口多留 2s。
        EventHandler? snapClosedHandler = null;
        snapClosedHandler = (_, _) =>
        {
            snap.Stop();
            snap.Tick -= TickSnap;
            snapWin.Closed -= snapClosedHandler;
        };
        void TickSnap(object? s, EventArgs e)
        {
            ticks++;
            DzTrace.Log(
                $"[PropWin] 快照{ticks}: '{snapTitle}' IsVisible={snapWin.IsVisible} Opacity={snapWin.Opacity:F2} Visibility={snapWin.Visibility} State={snapWin.WindowState} at ({snapWin.Left:F0},{snapWin.Top:F0}) {snapWin.ActualWidth:F0}x{snapWin.ActualHeight:F0}");
            if (ticks >= 4)
            {
                snap.Stop();
                snap.Tick -= TickSnap;
                if (snapClosedHandler != null) snapWin.Closed -= snapClosedHandler;
            }
        }
        snap.Tick += TickSnap;
        snapWin.Closed += snapClosedHandler;
        snap.Start();
    }

    /// <summary>本次浮窗的初始尺寸:拖出分页带显式尺寸,其余走持久化的全局尺寸(缺省 360×600)。
    /// 尺寸必须在定位之前定下来 —— "开在光标右下方会不会出屏"取决于窗口多大。</summary>
    static Size ResolveWindowSize(ConfigService configService, Size? initialSize)
    {
        if (initialSize.HasValue && initialSize.Value.Width > 0 && initialSize.Value.Height > 0)
            return initialSize.Value;
        try
        {
            var config = configService.Load();
            return new Size(
                config.PropertyWindowWidth > 0 ? config.PropertyWindowWidth : 360,
                config.PropertyWindowHeight > 0 ? config.PropertyWindowHeight : 600);
        }
        catch { return new Size(360, 600); }
    }

    /// <summary>把窗口尺寸压进工作区(四周各留 8px),并顺手把 MinWidth/MinHeight 一起降到
    /// 放得下的值 —— 否则 WPF 会把 Height coerce 回 MinHeight(480),按小尺寸算出来的位置
    /// 就又偏了。工作区比窗口大时原样返回(常规屏下不会改动任何尺寸)。</summary>
    static Size FitWindowSize(Window w, Size size, Rect wa)
    {
        double maxW = Math.Max(200, wa.Width - 16);
        double maxH = Math.Max(200, wa.Height - 16);
        if (w.MinWidth > maxW) w.MinWidth = maxW;
        if (w.MinHeight > maxH) w.MinHeight = maxH;
        return new Size(
            Math.Min(Math.Max(size.Width, w.MinWidth), maxW),
            Math.Min(Math.Max(size.Height, w.MinHeight), maxH));
    }

    /// <summary>把「左上角 + 尺寸」整窗塞进工作区(四周 8px 边距)。
    /// 用 8px 而不是 0 是为了让窗口边框/DWM 圆角不贴屏幕边(贴边时圆角会被屏幕切掉)。</summary>
    static (double x, double y) FitWindowPoint(double x, double y, Size size, Rect wa)
    {
        const double pad = 8;
        double minX = wa.Left + pad, maxX = Math.Max(minX, wa.Right - pad - size.Width);
        double minY = wa.Top + pad, maxY = Math.Max(minY, wa.Bottom - pad - size.Height);
        return (Math.Clamp(x, minX, maxX), Math.Clamp(y, minY, maxY));
    }

    /// <summary>把已经显示出来的浮窗整窗拉回它所在显示器的工作区(只在越界时才动)。
    /// 用途:① Show 之后的兜底(MinHeight 收紧 / 跨屏 DPI 换算可能让实际尺寸和请求值不同);
    /// ② 用户再点标签页激活时把"半截在屏外"的窗口救回来(RestoreAndActivate);
    /// ③ 换缩放/换分辨率后工作区变小。
    /// ponytail 2026-12-13: 这是「样式设置窗口显示不全 / 内容被卡掉」的收口点 ——
    /// 位置和尺寸都按"窗口真实大小 + 所在显示器工作区"重新夹一次。只写
    /// Left/Top/Width/Height,不碰窗口样式、视觉树、渲染路径,所以不增加任何常驻内存。</summary>
    static void EnsureFullyOnScreen(Window w)
    {
        if (w.WindowState == WindowState.Maximized) return;   // 最大化交给系统
        double width = w.ActualWidth > 0 ? w.ActualWidth : w.Width;
        double height = w.ActualHeight > 0 ? w.ActualHeight : w.Height;
        if (!(width > 0) || !(height > 0)) return;
        var wa = MonitorHelper.WorkAreaDipContaining(new Point(w.Left + width / 2, w.Top + height / 2));
        if (height > wa.Height - 16)
        {
            double maxH = Math.Max(200, wa.Height - 16);
            if (w.MinHeight > maxH) w.MinHeight = maxH;
            w.Height = height = maxH;
        }
        if (width > wa.Width - 16)
        {
            double maxW = Math.Max(200, wa.Width - 16);
            if (w.MinWidth > maxW) w.MinWidth = maxW;
            w.Width = width = maxW;
        }
        var (x, y) = FitWindowPoint(w.Left, w.Top, new Size(width, height), wa);
        if (Math.Abs(x - w.Left) > 0.5) w.Left = x;
        if (Math.Abs(y - w.Top) > 0.5) w.Top = y;
    }

    void PersistRect(object target, PropertyWindow w, ConfigService configService)
    {
        try
        {
            var config = configService.Load();
            var key = TargetKey(target);
            if (string.IsNullOrEmpty(key)) return;
            config.PropertyWindowRects[key] = new RectLite
            {
                X = w.Left,
                Y = w.Top,
                Width = w.Width,
                Height = w.Height,
            };
            // ponytail: also keep the legacy global fields in sync for any
            // older reader still using them as a fallback.
            config.PropertyWindowX = w.Left;
            config.PropertyWindowY = w.Top;
            config.PropertyWindowWidth = w.Width;
            config.PropertyWindowHeight = w.Height;
            configService.Save(config);
        }
        catch { }
    }

    // ── Debounced rect persistence ──
    // ponytail 2026-08-26: LocationChanged / SizeChanged fire once per frame
    // while the floating window is dragged or resized. Persisting on every one
    // of them did a JSON Load+Save at 60Hz during drags — a major source of the
    // "拖动一卡一卡" stutter. Now the write happens once, 400ms after movement
    // settles (or immediately when the window closes).

    readonly Dictionary<object, (PropertyWindow w, ConfigService svc)> _pendingPersist = new();
    DispatcherTimer? _persistDebounce;

    void SchedulePersist(object target, PropertyWindow w, ConfigService configService)
    {
        _pendingPersist[target] = (w, configService);
        if (_persistDebounce == null)
        {
            _persistDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _persistDebounce.Tick += (_, _) => FlushPendingPersist();
        }
        _persistDebounce.Stop();
        _persistDebounce.Start();
    }

    void FlushPendingPersist()
    {
        _persistDebounce?.Stop();
        if (_pendingPersist.Count == 0) return;
        var snapshot = new List<KeyValuePair<object, (PropertyWindow w, ConfigService svc)>>(_pendingPersist);
        _pendingPersist.Clear();
        foreach (var kv in snapshot)
            PersistRect(kv.Key, kv.Value.w, kv.Value.svc);
    }

    public static void RestoreAndActivate(PropertyWindow w)
    {
        if (w.WindowState == WindowState.Minimized)
            w.WindowState = WindowState.Normal;
        // 大半截在屏外(换缩放/换分辨率/历史 rect)才回位 —— 老写法只在"完全看不见"时才救,
        // 底边被切掉一大块的窗口照样激活了也看不全(ponytail 2026-12-13)。用户自己把窗口
        // 拖成跨屏停靠(一半在左屏一半在右屏)是故意的,过半可见就不去动它。
        if (IsMostlyOffScreen(w)) EnsureFullyOnScreen(w);
        w.Activate();
    }

    /// <summary>窗口是否已有过半(按面积)落到"中心所在显示器"的工作区之外。</summary>
    static bool IsMostlyOffScreen(Window w)
    {
        double width = w.ActualWidth > 0 ? w.ActualWidth : w.Width;
        double height = w.ActualHeight > 0 ? w.ActualHeight : w.Height;
        if (!(width > 0) || !(height > 0)) return false;
        var wa = MonitorHelper.WorkAreaDipContaining(new Point(w.Left + width / 2, w.Top + height / 2));
        var rect = new Rect(w.Left, w.Top, width, height);
        var visible = Rect.Intersect(rect, wa);
        if (visible.IsEmpty) return true;
        return visible.Width * visible.Height < rect.Width * rect.Height * 0.5;
    }

    /// <summary>Check whether the cursor is over the main window's right
    /// column (where the docked tab strip + panel live) and, if so, dock the
    /// target. Returns true if the host should close the floating window.</summary>
    bool TryHandleDockBack(object target, ManagementWindow main, Point cursorScreen)
    {
        if (main == null || !main.IsVisible) return false;
        if (main.WindowState != WindowState.Normal && main.WindowState != WindowState.Maximized) return false;
        // Convert cursor to main window client coords.
        try
        {
            var pt = main.PointFromScreen(cursorScreen);
            var bounds = new Rect(0, 0, main.ActualWidth, main.ActualHeight);
            if (!bounds.Contains(pt)) return false;
            // Right column is the last 360 px (RightCol Width = 360 when visible).
            // Allow docking when the cursor lands in the rightmost 200 px so
            // the gesture is forgiving — user doesn't need pixel precision.
            if (pt.X < main.ActualWidth - 200) return false;
            // Dock it.
            DockTarget(target, main);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Resolve the pop-out position: target's per-Id rect first, then
    /// the requester offset, then a 24-px cascade off the most recently opened
    /// floating (avoid stacking), then a sensible offset from the main
    /// management window, then the work-area corner.
    /// <paramref name="anchorAtCursor"/>: 跳过历史 rect,贴 cursorScreen 右下开
    /// (gear 弹出专用 — 避免 ✕ 落在光标下被下一次点击误关)。
    /// <paramref name="size"/>: 本次窗口尺寸 —— 只有知道窗口多大,才能判断"贴光标右下方
    /// 放不放得下";放不下就翻到光标上方/左侧,而不是被硬推出屏外。
    /// <remarks>这里给出的是"候选位置",真正的整窗钳位在 <see cref="OpenFloating"/> 里做
    /// (CascadeIfColliding 之后仍可能出界,只有最后那次钳位是权威的)。</remarks></summary>
    static (double x, double y) ResolvePopPosition(object target, Window? requester, ManagementWindow main, ConfigService configService, Size size, Point? cursorScreen = null, bool anchorAtCursor = false)
    {
        // 0. Gear 弹出 — 窗口贴着点击点右下 16px 开,光标保持在窗口外。
        //    ponytail 2026-12-13: 右下放不下就翻到左边/上边。老写法固定 +16,
        //    ⚙ 在屏幕下半部时 600 高的窗口整条底边都在屏外(正文最后几行 + 应用/取消),
        //    用户看到的就是"显示不全、内容被卡掉"。翻转后"光标在窗口外"的原始语义不变。
        if (anchorAtCursor && cursorScreen.HasValue)
        {
            var c = cursorScreen.Value;
            var anchorWa = MonitorHelper.WorkAreaDipContaining(c);
            const double gap = 16, pad = 8;
            double ax = c.X + gap;
            if (ax + size.Width > anchorWa.Right - pad) ax = c.X - gap - size.Width;
            double ay = c.Y + gap;
            if (ay + size.Height > anchorWa.Bottom - pad) ay = c.Y - gap - size.Height;
            return CascadeIfColliding(ax, ay, main);
        }

        // 1. Per-Id persisted rect.
        try
        {
            var config = configService.Load();
            var key = TargetKey(target);
            if (!string.IsNullOrEmpty(key) && config.PropertyWindowRects.TryGetValue(key, out var rect) && rect.IsValid)
                return CascadeIfColliding(rect.X, rect.Y, main);
        }
        catch { }

        // ponytail: drag-out from a tab — center the new floating PropertyWindow
        // on the cursor's drop position. Without this the fall-through lands at
        // step 3 (main-window right edge) which the user reads as "a stray small
        // floating window at the right edge of the screen".
        if (cursorScreen.HasValue)
            return CascadeIfColliding(cursorScreen.Value.X - 180, cursorScreen.Value.Y - 16, main);

        // 2. Requester offset (button that triggered the pop-out).
        if (requester != null && requester.IsVisible && !double.IsNaN(requester.Left) && !double.IsNaN(requester.Top))
            return CascadeIfColliding(requester.Left + 24, requester.Top + 24, main);

        // 3. Main window right-edge offset.
        if (main.IsVisible && !double.IsNaN(main.Left))
            return CascadeIfColliding(main.Left + main.ActualWidth + 12, main.Top + 80, main);

        // 4. Work-area corner.
        var wa = SystemParameters.WorkArea;
        return (wa.Left + wa.Width - 380, wa.Top + 80);
    }

    /// <summary>If the candidate position collides with any currently-open
    /// floating, push it down-right by 24-px until clear. Keeps multiple
    /// windows legible when they pile up.</summary>
    static (double x, double y) CascadeIfColliding(double x, double y, ManagementWindow main)
    {
        const double step = 24;
        for (int i = 0; i < 16; i++)
        {
            bool collides = false;
            foreach (var kv in Instance._floating)
            {
                var w = kv.Value;
                if (!w.IsVisible) continue;
                // ponytail: 24-px hit-zone on each side so a window barely
                // off-screen counts as overlapping for cascade purposes.
                if (Math.Abs(w.Left - x) < step && Math.Abs(w.Top - y) < step)
                {
                    collides = true;
                    break;
                }
            }
            if (!collides) return (x, y);
            x += step;
            y += step;
        }
        return (x, y);
    }

    /// <summary>Stable string key for a target so positions survive across
    /// runs. Falls back to type+identity hashcode for types without a stable Id
    /// property — still better than losing all state on each save.
    /// ponytail 2026-08-25: PanelConfig is a singleton with NO Id property; the
    /// hashcode fallback produced a non-Guid key that ResolveTargetFromKey's
    /// Guid.TryParse rejected, so the docked panel resolved to null and showed
    /// nothing. Use the fixed literal "panel" so the key round-trips through
    /// every parse site.</summary>
    public static string TargetKey(object target)
    {
        if (target == null) return "";
        if (target is PanelConfig)
            return nameof(PanelConfig) + ":panel";
        // ponytail 2026-08-26: merged-group target keys by the stable GroupId
        // (survives master promotion on detach), not the master zone's Id.
        if (target is MergedGroupTarget g)
            return nameof(MergedGroupTarget) + ":" + g.GroupId;
        // Models expose `Id` — try reflection so we don't need a hard dep.
        var prop = target.GetType().GetProperty("Id");
        if (prop?.GetValue(target) is { } idVal && idVal != null)
            return target.GetType().Name + ":" + idVal;
        return target.GetType().Name + ":" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(target);
    }

    // ponytail 2026-08-25: window names mirror the management list rows and
    // the property-panel header (icon + name, Zone-style — no "某某设置"
    // labels). Notes keep their per-instance title when set.
    public static string TitleOf(object target)
    {
        var loc = LocalizationService.Instance;
        if (target is StickyNote n && !string.IsNullOrEmpty(n.Title)) return n.Title;
        return target switch
        {
            Zone z => z.Name,
            MergedGroupTarget g => string.IsNullOrEmpty(g.Master.MergedGroupMembership.DisplayName)
                ? g.Master.Name : g.Master.MergedGroupMembership.DisplayName,
            DesktopClock c => c.Mode == ClockDisplayMode.Digital
                ? $"{loc["Breadcrumb.Clock"]} ({loc["ClockProp.Digital"]})"
                : $"{loc["Breadcrumb.Clock"]} ({loc["ClockProp.Analog"]})",
            DesktopCalendar cal => $"{loc["Breadcrumb.Calendar"]} {cal.DisplayYear}-{cal.DisplayMonth:D2}",
            DesktopMediaPlayer mp => mp.Mode == MediaDisplayMode.Bars
                ? $"{loc["Manage.MediaPlayers"]} ({loc["Media.ModeBars"]})"
                : $"{loc["Manage.MediaPlayers"]} ({loc["Media.ModeVinyl"]})",
            StickyNote => loc["StickyNotePage.FallbackTitle"],
            PanelConfig => loc["PanelPage.PanelTitle"],
            // 分区坞：标题就是坞名；没名字时回落到「分区坞」。
            PluginZoneBar bay => string.IsNullOrWhiteSpace(bay.Name) ? loc["ZoneBay.Title"] : bay.Name,
            // 插件组件：标题取插件声明的组件名（describe 可能已卸载 → 回落插件 id）。
            PluginWidget w => PluginService.Instance.FindDescriptor(w.PluginId, w.WidgetTypeId)?.DisplayName
                              ?? w.PluginId,
            // ponytail 2026-08-26: SubFolder 编辑面板的标题直接取 ZoneItem.Name
            // (用户消息:右键重命名即可),不要回落到 "ZoneItem"。
            ZoneItem si => si.Name,
            _ => target.GetType().Name,
        };
    }

    public static string IconOf(object target) => target switch
    {
        // 快捷栏与普通分区用不同图标（编辑器标签页/标题栏一眼区分形态）
        Zone { DockMode: true } => "Icon.DockBar",
        Zone => "Icon.Zones",
        MergedGroupTarget => "Icon.Merged",
        DesktopClock => "Icon.Clock",
        DesktopCalendar => "Icon.Calendar",
        DesktopMediaPlayer => "Icon.Media",
        StickyNote => "Icon.Sticky",
        // ponytail 2026-08-24: Panel singleton gets its own tab icon instead
        // of the generic Settings gear so the docked/undocked panel tab is
        // visually distinct from the four property editors.
        PanelConfig => "Icon.Panel",
        // 分区坞用自己的图标（与侧栏条目、管理页行同一枚）。
        PluginZoneBar => "Icon.ZoneBay",
        // 插件组件用插件市场同一枚插头图标。
        PluginWidget => "Icon.Plugin",
        // ponytail 2026-08-26: SubFolder 沿用 Icon.Folder 视觉一致性。
        ZoneItem si when si.Type == ItemType.SubFolder => "Icon.Folder",
        _ => "Icon.Settings",
    };

    /// <summary>Move a tab from one strip to another. After move, if the source
    /// strip is in a floating PropertyWindow with no tabs left, close that window
    /// (with its existing close animation).</summary>
    public void TransferTab(PropertyTabStrip fromStrip, PropertyTabStrip toStrip, string key)
    {
        if (fromStrip == null || toStrip == null || string.IsNullOrEmpty(key)) return;

        // ponytail: capture title/icon from the source tab BEFORE removing it,
        // so we can re-create it on the target strip with the same look.
        PropertyTab? sourceTab = null;
        for (int i = 0; i < fromStrip.Tabs.Count; i++)
            if (fromStrip.Tabs[i].Key == key) { sourceTab = fromStrip.Tabs[i]; break; }

        fromStrip.CloseTab(key);

        if (sourceTab != null)
            toStrip.OpenOrFocus(key, sourceTab.Title, sourceTab.IconKey);
        else
            toStrip.OpenOrFocus(key, key, "Icon.Settings");

        CheckEmptyFloatingAndClose(fromStrip);
    }

    /// <summary>If the given strip belongs to a visible floating PropertyWindow
    /// whose tab list is now empty, close that window (existing close animation).</summary>
    public void CheckEmptyFloatingAndClose(PropertyTabStrip strip)
    {
        if (strip == null) return;
        if (strip.Tabs.Count > 0) return;
        if (Window.GetWindow(strip) is PropertyWindow pw && pw.IsVisible)
        {
            try { pw.Close(); } catch { /* close animation already running */ }
        }
    }
}