using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using DeskOrder.PluginApi;
using DesktopZones.Helpers;
using DesktopZones.Models;
using DesktopZones.Services;
using DesktopZones.ViewModels;
using DesktopZones.Views;

namespace DesktopZones.Views.Components;

// ponytail: only the new "鼠标悬停自动展开" row is i18n-fetched; the rest of the
// rows still use hardcoded Chinese strings (ROADMAP v1.1 will migrate them in
// bulk — adding one now diverges from the surrounding style but is what the
// user explicitly asked for).

/// <summary>
/// Host panel for instance field UI. Three vertical sections:
/// header (instance name + undock/collapse), preview, field area.
/// Target DP drives the field-area rebuild: setting Target to a Zone
/// renders the Zone field tree; null clears it.
/// ponytail: field tree is built in code (not XAML) so per-target branching
/// stays a switch instead of dozens of UserControls with the same skeleton.
/// </summary>
public partial class PropertyPanel : UserControl
{
    public static readonly DependencyProperty InstanceNameProperty = DependencyProperty.Register(
        nameof(InstanceName), typeof(string), typeof(PropertyPanel), new PropertyMetadata(""));
    public static readonly DependencyProperty TargetProperty = DependencyProperty.Register(
        nameof(Target), typeof(object), typeof(PropertyPanel),
        new PropertyMetadata(null, (d, _) => ((PropertyPanel)d).OnTargetChanged()));
    public static readonly DependencyProperty IsFloatingProperty = DependencyProperty.Register(
        nameof(IsFloating), typeof(bool), typeof(PropertyPanel),
        new PropertyMetadata(false, (d, _) => ((PropertyPanel)d).OnIsFloatingChanged()));

    public string InstanceName
    {
        get => (string)GetValue(InstanceNameProperty);
        set => SetValue(InstanceNameProperty, value);
    }
    public object? Target
    {
        get => GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    /// <summary>True when the panel lives in a floating PropertyWindow; false when
    /// docked in ManagementWindow's right column. Drives the dock/undock toggle
    /// button: docked = undock icon + UndockRequested; floating = dock icon +
    /// DockRequested. Toggled by the host (PropertyWindow sets true on show;
    /// ManagementWindow leaves default false).</summary>
    public bool IsFloating
    {
        get => (bool)GetValue(IsFloatingProperty);
        set => SetValue(IsFloatingProperty, value);
    }

    /// <summary>
    /// Optional sink for "save back to manager" calls. The page that owns
    /// the panel wires this up once; field controls call it after mutating
    /// the target. Null is fine — properties still mutate in-memory for
    /// preview, persistence just won't happen.
    /// </summary>
    public Action<object>? Persist { get; set; }

    /// <summary>Live-preview sink (wired alongside <see cref="Persist"/> by the
    /// host). Field edits route through <c>Save()</c> → this callback to repaint
    /// the live desktop window without writing to disk; disk persistence happens
    /// only on Apply via <see cref="Persist"/>.</summary>
    public Action<object>? Preview { get; set; }

    // ── 状态区操作回调（由宿主 ManagementWindow 在 WirePropertyPanelPersist 时注入）──
    // PropertyPanel 不持有任何服务，所有窗口级/破坏性操作经回调回到宿主执行：
    // 显示/隐藏（ShowZone/HideZone/ToggleClockWindow/…）、删除/解散（带确认）、
    // 加入组合分区、分离单个分区、便签/面板快捷键预设菜单。

    /// <summary>切换目标的显示/隐藏（或面板启用）。宿主按目标类型路由到对应服务。</summary>
    public Action<object>? ToggleVisibility { get; set; }
    /// <summary>删除目标（宿主负责确认对话框 + 服务删除）。</summary>
    public Action<object>? DeleteTarget { get; set; }
    /// <summary>分区目标：「加入组合分区」按钮（仅当存在其它组合时显示）。</summary>
    public Action<Zone>? AddZoneToMerge { get; set; }
    /// <summary>组合分区目标：「分离单个分区」按钮。</summary>
    public Action<Zone>? DisbandSingleFromGroup { get; set; }
    /// <summary>便签目标：打开快捷键预设菜单（placement = 触发按钮）。</summary>
    public Action<StickyNote, FrameworkElement>? ShowNoteHotkeyMenu { get; set; }
    /// <summary>面板目标：打开快捷键预设菜单。</summary>
    public Action<PanelConfig, FrameworkElement>? ShowPanelHotkeyMenu { get; set; }
    /// <summary>面板目标：返回当前快捷键显示文本（PanelHotkey 在 AppConfig 上，面板拿不到）。</summary>
    public Func<string>? GetPanelHotkeyLabel { get; set; }

    public event EventHandler? UndockRequested;
    public event EventHandler? DockRequested;
    public event EventHandler? CollapseRequested;
    /// <summary>Host wires this to its PropertyTabStrip.CloseActiveTab().</summary>
    public event EventHandler? CloseTabRequested;
    /// <summary>Floating-only: host (PropertyWindow) wires this to close the whole
    /// floating window. Raised by the same header X button when IsFloating=true.</summary>
    public event EventHandler? CloseWindowRequested;

    /// <summary>True when there's an active tab to close. Host (Mgmt/PropertyWindow)
    /// binds this to the X button's Visibility.</summary>
    public static readonly DependencyProperty IsCloseableProperty = DependencyProperty.Register(
        nameof(IsCloseable), typeof(bool), typeof(PropertyPanel),
        new PropertyMetadata(false, (d, _) => ((PropertyPanel)d).OnIsCloseableChanged()));
    public bool IsCloseable
    {
        get => (bool)GetValue(IsCloseableProperty);
        set => SetValue(IsCloseableProperty, value);
    }

    // ponytail: i18n for the one row that uses it. Read on every rebuild so a
    // user-driven language switch reflects on the next Target change without us
    // having to subscribe to LocalizationService.LangChanged.
    readonly LocalizationService _loc = LocalizationService.Instance;

    // ponytail: Target switch snapshot for the Cancel button. Captured at
    // OnTargetChanged entry (when Target changes); restored by CancelBtn_Click.
    // Type-erased object? because Zone / Clock / Calendar / Note / PanelConfig
    // don't share a base — caller switches on runtime type. PanelConfig has
    // no Clone(), so the snapshot is PanelPresetConfig (the preset round-trip).
    // Cleared to null when Target is null.
    object? _snapshot;

    /// <summary>「数据源」下拉的最近一次构建结果。自测台（DEBUG）靠它断言行存在与项数；
    /// 切到非播放器目标时在 OnTargetChanged 里清空，避免残留上一棵字段树。</summary>
    ComboBox? _mediaDataSourceCombo;

    /// <summary>自测台用：当前播放器字段树里「数据源」下拉的项数（0 = 没有这一行）。</summary>
    internal int DebugMediaDataSourceItemCount() => _mediaDataSourceCombo?.Items.Count ?? 0;

    /// <summary>自测台用：当前字段树里有没有「数据源」行。</summary>
    internal bool DebugHasMediaDataSourceRow() => _mediaDataSourceCombo != null;

    /// <summary>自测台用：下拉当前选中项的键（空串 = 系统媒体会话）。</summary>
    internal string DebugMediaDataSourceSelectedKey()
        => (_mediaDataSourceCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    /// <summary>自测台用：把「数据源」行滚进可视区，截图才能证明这一行正常渲染（不是空白/错位）。</summary>
    internal void DebugBringDataSourceRowIntoView()
    {
        if (_mediaDataSourceCombo == null) return;
        _mediaDataSourceCombo.BringIntoView();
        UpdateLayout();
        // BringIntoView 只保证下拉本身完整可见；它下面还有一行提示，再滚一点让整行入镜。
        if (FieldScroller != null)
        {
            FieldScroller.ScrollToVerticalOffset(FieldScroller.VerticalOffset + 44);
            UpdateLayout();
        }
    }

#if DEBUG
    /// <summary>自测台用：按当前 Target 走生产代码的 <see cref="BuildCurrentPayload"/>，
    /// 断言「保存预设」按钮拿到的 (Kind, 载荷) 是对的（不真的开保存对话框）。</summary>
    internal (PresetKind? kind, object? payload) DebugBuildCurrentPayload() => BuildCurrentPayload();

    /// <summary>自测台用：等价于点预设卡 —— 走生产代码的 <see cref="ApplyCardPicked"/>，
    /// 把预设写回当前 Target 并重建字段树（不真的开加载对话框）。</summary>
    internal void DebugApplyCardPicked(PresetRecord record) => ApplyCardPicked(record);

    /// <summary>自测台用：底部「加载预设 / 保存预设」按钮当前是否可点。</summary>
    internal bool DebugPresetButtonsEnabled() =>
        LoadPresetBtn?.IsEnabled == true && SavePresetBtn?.IsEnabled == true;
#endif

    /// <summary>预设卡点击实时预览时抑制 OnTargetChanged 尾部的切换动画 —
    /// 每次点预设卡只重建字段树，不重放淡入+滑动。</summary>
    bool _suppressSwitchAnimation;

    /// <summary>Cached host Window resolved once on Loaded. Dialogs read this before
    /// ShowDialog — falls back to a fresh Window.GetWindow lookup, then refuses to open
    /// if still null (avoids the InvalidOperationException that ShowDialog(owner:null)
    /// raises the moment the dialog tries to Activate).</summary>
    public Window? CachedOwner { get; private set; }

    public PropertyPanel()
    {
        InitializeComponent();
        // ponytail 2026-11-14(审计修复 P2-14): 订阅从「构造函数一次」改成 Loaded/Unloaded
        // 成对管理 —— 控件被卸载后重新挂载时能自动恢复;未加载就被丢弃的实例也不会留下
        // 单例事件强引用。退订改用 Subscribe 时缓存的服务引用,不再依赖 Application.Current
        // (应用退出阶段 Application.Current 可能已为 null,旧写法会漏退)。
        Loaded += (_, _) =>
        {
            CachedOwner = Window.GetWindow(this);
            SubscribeModelEvents();
            // ponytail 2026-11-14(媒体消费者计数): 重挂载时目标可能还是播放器,
            // 补一次 Acquire(幂等;正常首次加载时字段树构建已 Acquire 过)。
            if (Target is DesktopMediaPlayer) AcquireMediaConsumer();
            FlushPendingRebuild();
        };
        Unloaded += (_, _) =>
        {
            // ponytail 2026-11-14(媒体消费者计数): 面板卸载/关闭时释放媒体消费者,
            // 与 AcquireMediaConsumer 成对(否则 1s 轮询会在面板关掉后继续跑)。
            ReleaseMediaConsumer();
            UnsubscribeModelEvents();
            // Phase 2（DPD 泄漏）：字段树里的色板/滑块是用 DependencyPropertyDescriptor
            // AddValueChanged 订阅的 —— 描述符表是**静态的**、组件是**强键**，不显式退订就
            // 会把面板 + 宿主窗口（连同已丢弃的整棵字段树）永久 root 住，每次开关属性窗口
            // 泄漏 0.3~2MB。Unloaded = 面板离开可视树，必须在这里把订阅记账退干净。
            // 退订后若面板被重新挂载（浮动窗口 ↔ 管理窗口停靠），Loaded 里的
            // FlushPendingRebuild 会重建字段树、重新注册订阅（见下）。
            if (Target != null) _rebuildPending = true;
            ReleaseDpHooks();
        };
        // 面板在管理窗口里可能被收起(Visibility.Collapsed),主题/语言切换时先把重建
        // 挂起,等它再次可见时补一次(审计修复 P2-13)。
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) FlushPendingRebuild();
        };
    }

    bool _modelEventsSubscribed;
    bool _rebuildPending;
    // ponytail 2026-11-14: 订阅时缓存的服务引用 —— 退订不再依赖 Application.Current。
    ZoneManager? _zmRef;
    NotesService? _notesRef;
    WidgetService? _widgetsRef;
    PanelService? _panelServiceRef;

    void SubscribeModelEvents()
    {
        if (!_modelEventsSubscribed)
        {
            _modelEventsSubscribed = true;
            _loc.LanguageChanged += OnLanguageChanged;
            ThemeService.Changed += OnThemeChanged;
        }
        // ponytail: folder-mapping sync — the zone window can toggle the mapping
        // (✕ button / + menu / navigation), and the panel's checkbox + path row
        // rebuild when the manager reports a change to the current target's state.
        // 状态区同时挂在 ZonesChanged / NotesChanged / ClocksChanged / CalendarsChanged
        // 上做轻量实时刷新（只重建状态区控件，不碰字段树）。
        // 分区窗口自身的隐藏/锁定按钮只触发 ZoneVisibilityChanged / LockChanged
        // （不走 ZonesChanged），必须额外订阅才能让状态区开关实时跟随。
        if (_zmRef == null && Application.Current is App app && app.ZoneManager is ZoneManager zm)
        {
            _zmRef = zm;
            _zoneChangedHandler ??= () =>
            {
                SyncFolderMappingStateFromManager();
                RefreshStatusArea();
                // 名称实时同步:分区/组合分区可以在自己的窗口标题栏里直接改名
                // (改完立即落盘 + 抛 ZonesChanged),面板这边必须跟上。
                SyncNameFromModel();
            };
            _zoneVisibilityChangedHandler ??= (_, _) => RefreshStatusArea();
            _zoneLockChangedHandler ??= (_, _) => RefreshStatusArea();
            zm.ZonesChanged += _zoneChangedHandler;
            zm.ZoneVisibilityChanged += _zoneVisibilityChangedHandler;
            zm.LockChanged += _zoneLockChangedHandler;
        }
        if (_notesRef == null && Application.Current is App appN && appN.NotesService is NotesService notesService)
        {
            _notesRef = notesService;
            _notesChangedHandler ??= () =>
            {
                RefreshStatusArea();
                SyncNameFromModel();
            };
            // ponytail 2026-12-05: 便签标题栏锁按钮只抛 NotesService.LockChanged（不走
            // NotesChanged），状态区「锁定」开关必须单独订阅才能实时跟随。
            _noteLockChangedHandler ??= (_, _) => RefreshStatusArea();
            notesService.NotesChanged += _notesChangedHandler;
            notesService.LockChanged += _noteLockChangedHandler;
        }
        if (_widgetsRef == null && Application.Current is App appW && appW.WidgetService is WidgetService widgetService)
        {
            _widgetsRef = widgetService;
            _clocksChangedHandler ??= RefreshStatusArea;
            // ponytail 2026-12-05: 播放器标题栏「─」/热键/管理页的隐藏走 HidePlayer/ShowPlayer
            // → WidgetService.UpdateMediaPlayer → MediaPlayersChanged；漏订这条，状态区的
            //「显示」开关就不会跟着变（用户反馈的第 5 项）。
            _widgetLockChangedHandler ??= (_, _) => RefreshStatusArea();
            widgetService.ClocksChanged += _clocksChangedHandler;
            widgetService.CalendarsChanged += _clocksChangedHandler;
            widgetService.MediaPlayersChanged += _clocksChangedHandler;
            // 时钟/日历/播放器窗口标题栏锁按钮只抛 LockChanged（不走 Changed），
            // 状态区新增的「锁定」开关靠它实时刷新。
            widgetService.LockChanged += _widgetLockChangedHandler;
        }
        // 面板启用开关实时同步 — 面板经热键/托盘/自身"─"按钮开关时,PanelService
        // 发 PanelEnabledChanged,状态区的启用开关立即跟随(参考分区/便签等组件的
        // Changed 事件订阅模式)。
        if (_panelServiceRef == null && Application.Current is App appP && appP.PanelService is PanelService panelService)
        {
            _panelServiceRef = panelService;
            _panelChangedHandler ??= RefreshStatusArea;
            panelService.PanelEnabledChanged += _panelChangedHandler;
        }
    }

    void UnsubscribeModelEvents()
    {
        if (_modelEventsSubscribed)
        {
            _modelEventsSubscribed = false;
            _loc.LanguageChanged -= OnLanguageChanged;
            ThemeService.Changed -= OnThemeChanged;
        }
        if (_zmRef != null)
        {
            if (_zoneChangedHandler != null) _zmRef.ZonesChanged -= _zoneChangedHandler;
            if (_zoneVisibilityChangedHandler != null) _zmRef.ZoneVisibilityChanged -= _zoneVisibilityChangedHandler;
            if (_zoneLockChangedHandler != null) _zmRef.LockChanged -= _zoneLockChangedHandler;
            _zmRef = null;
        }
        if (_notesRef != null)
        {
            if (_notesChangedHandler != null) _notesRef.NotesChanged -= _notesChangedHandler;
            if (_noteLockChangedHandler != null) _notesRef.LockChanged -= _noteLockChangedHandler;
            _notesRef = null;
        }
        if (_widgetsRef != null)
        {
            if (_clocksChangedHandler != null)
            {
                _widgetsRef.ClocksChanged -= _clocksChangedHandler;
                _widgetsRef.CalendarsChanged -= _clocksChangedHandler;
                _widgetsRef.MediaPlayersChanged -= _clocksChangedHandler;
            }
            if (_widgetLockChangedHandler != null) _widgetsRef.LockChanged -= _widgetLockChangedHandler;
            _widgetsRef = null;
        }
        if (_panelServiceRef != null)
        {
            if (_panelChangedHandler != null) _panelServiceRef.PanelEnabledChanged -= _panelChangedHandler;
            _panelServiceRef = null;
        }
    }

    /// <summary>主题/语言切换触发的重建 —— 面板不可见/未加载时挂起,避免对隐藏控件做
    /// 整棵字段树重建;可见时由 Loaded/IsVisibleChanged 补一次。</summary>
    void OnLanguageChanged(string _)
    {
        if (DeferRebuildIfHidden()) return;
        OnTargetChanged();
    }

    /// <summary>主题切换时重建字段树，重新解析自适应文字（chip 前景色）与主题 brush。</summary>
    void OnThemeChanged(AppThemeMode _)
    {
        if (DeferRebuildIfHidden()) return;
        OnTargetChanged();
    }

    bool DeferRebuildIfHidden()
    {
        if (IsLoaded && IsVisible) return false;
        _rebuildPending = true;
        return true;
    }

    void FlushPendingRebuild()
    {
        if (!_rebuildPending) return;
        _rebuildPending = false;
        OnTargetChanged();
    }

    // ── Folder-mapping state sync (zone window ↔ style panel) ──

    Action? _zoneChangedHandler;
    Action<Guid, bool>? _zoneVisibilityChangedHandler;
    Action<string, bool>? _zoneLockChangedHandler;
    Action? _notesChangedHandler;
    Action? _clocksChangedHandler;
    Action<string, bool>? _widgetLockChangedHandler;
    Action<string, bool>? _noteLockChangedHandler;
    Action? _panelChangedHandler;
    (bool Enabled, string Path)? _lastFolderMappingState;

    // 组合分区编辑器已移除文件夹映射 section（组级映射只保留在分区窗口层），
    // 同步只关注普通分区，避免组级映射变化无谓地全量重建组合分区字段树。
    (bool Enabled, string Path)? FolderMappingStateOf(object? target) => target switch
    {
        Zone z => (z.FolderMappingEnabled, z.FolderMappingPath ?? ""),
        _ => null,
    };

    /// <summary>Called BEFORE persisting the panel's own mapping edits so the
    /// synchronous ZonesChanged round-trip sees the state as unchanged.</summary>
    void CaptureFolderMappingState() => _lastFolderMappingState = FolderMappingStateOf(Target);

    /// <summary>ZonesChanged handler: rebuild only when the current target's
    /// mapping state actually moved (avoids resetting fields mid-edit).
    /// 同时实时同步「自定义图标」行 — 分区图标数变化（增删图标）时立即更新
    /// 门控状态，不用重开面板。</summary>
    void SyncFolderMappingStateFromManager()
    {
        if (Target == null) return;

        // 磁贴模式实时门控：图标数变化 → 刷新自定义图标行的可用状态。
        if (Target is Zone z)
        {
            int count = z.Items.Count;
            if (_lastZoneItemCount.HasValue && _lastZoneItemCount.Value != count)
            {
                _lastZoneItemCount = count;
                ApplyCustomIconGating(z);
            }
            else if (!_lastZoneItemCount.HasValue)
            {
                _lastZoneItemCount = count;
            }
        }

        var current = FolderMappingStateOf(Target);
        if (current == null) return;
        if (_lastFolderMappingState == current) return;
        _lastFolderMappingState = current;
        OnTargetChanged();
    }

    // ── 名称实时同步:组件自己的窗口标题栏内联改名 → 设置界面 ──

    /// <summary>名称可在别处(分区/组合分区/便签自己的窗口标题栏)被改的目标 ——
    /// 显示名取值**只能有一处**,否则头部、标签页、列表行迟早各说各话。</summary>
    static string EditableNameOf(object t) => t switch
    {
        Zone z => z.Name,
        MergedGroupTarget g => string.IsNullOrEmpty(g.Master.MergedGroupMembership.DisplayName)
            ? g.Master.Name : g.Master.MergedGroupMembership.DisplayName,
        StickyNote n => n.Title ?? "",
        ZoneItem si when si.Type == ItemType.SubFolder => si.Name,
        _ => "",
    };

    /// <summary>字段树里的「名称输入框」+ 它属于哪个 Target(用于回填时判断是不是同一个)。</summary>
    TextBox? _nameBox;
    object? _nameBoxOwner;

    void RegisterNameField(TextBox box, object? owner)
    {
        _nameBox = box;
        _nameBoxOwner = owner;
    }

    /// <summary>
    /// 目标名在别处被改(ZonesChanged / NotesChanged)→ 面板头部 + 名称输入框一起跟上。
    ///
    /// ponytail 2026-09-26: 这段是"标题栏改名要实时同步到设置界面"的另一半。缺了它会有
    /// 两个后果:①界面停在旧名(用户以为没改成);②那个旧名字的输入框一旦失焦/回车
    /// (MakeTextRow 的 onChange)就把旧名写回模型 —— 再点「应用」就真的把改名覆盖掉。
    /// 正在输入时不打断(IsKeyboardFocusWithin),空名不覆盖回退标题(便签标题为空时
    /// 头部显示的是"便签"占位)。
    /// </summary>
    void SyncNameFromModel()
    {
        if (Target == null) return;
        var live = EditableNameOf(Target);
        if (live.Length == 0) return;
        if (InstanceName != live) InstanceName = live;
        // 「已落盘的名字」不进快照回退:标题栏改名走的是立即落盘语义,不是面板预览,
        // 点「取消」不该把它退回旧值(那会让用户看着名字又变回去、并且下次写盘时固化)。
        SyncSnapshotName();
        if (_nameBox == null || !ReferenceEquals(_nameBoxOwner, Target)) return;
        if (_nameBox.IsKeyboardFocusWithin) return;
        if (_nameBox.Text != live) _nameBox.Text = live;
    }

    /// <summary>
    /// 把快照里的名字对齐到当前模型 —— 也就是**名称字段不参与「取消」回退**:
    /// 名字现在有两种"立即生效"来源(组件窗口标题栏内联改名 = 已落盘;面板名称框 = 预览),
    /// 两者都会改模型,而快照一旦留着旧名,点「取消」就会把用户刚改的名字(甚至已落盘的那个)
    /// 抹回去并随下一次写盘固化 —— 这正是"标题栏改名不持久化"的成因。
    /// 其余字段仍按原语义可回退(便签 Title 本来就在 _noteExcluded 里,行为一致)。
    /// </summary>
    void SyncSnapshotName()
    {
        switch (Target)
        {
            case Zone z when _snapshot is Zone sz:
                sz.Name = z.Name;
                sz.MergedGroupMembership.DisplayName = z.MergedGroupMembership.DisplayName;
                break;
            case MergedGroupTarget g when _snapshot is Zone sg:
                sg.Name = g.Master.Name;
                sg.MergedGroupMembership.DisplayName = g.Master.MergedGroupMembership.DisplayName;
                break;
            case StickyNote n when _snapshot is StickyNote sn:
                sn.Title = n.Title;
                break;
        }
    }

    /// <summary>Sync the 4 footer buttons' IsEnabled to whether we have a snapshot.
    /// Null snapshot means Target is null (or unsupported type) — buttons stay disabled.
    /// Called from OnTargetChanged. Cheap; no allocation.</summary>
    void UpdateButtonBarEnabled()
    {
        var enabled = _snapshot != null;
        // 每一种目标都有对应的预设种类（分区坞 / 插件组件在 v1.2.3 补上独立的
        // PresetKind + 独立目录），所以四颗按钮统一按「有没有快照」启用。
        if (LoadPresetBtn != null) LoadPresetBtn.IsEnabled = enabled;
        if (SavePresetBtn != null) SavePresetBtn.IsEnabled = enabled;
        if (CancelBtn != null) CancelBtn.IsEnabled = enabled;
        if (ApplyBtn != null) ApplyBtn.IsEnabled = enabled;
    }

    void ApplyBtn_Click(object sender, RoutedEventArgs e)
    {
        // ponytail: preview mode — field edits only live-preview until Apply.
        // Apply commits the current preview state to disk, then closes the
        // floating style window (the docked panel stays open for editing).
        if (Target == null) return;
        if (Commit(Target) && IsFloating)
            CloseWindowRequested?.Invoke(this, EventArgs.Empty);
    }

    void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        // ponytail: preview mode — field edits were never persisted, so Cancel
        // only needs to restore the in-memory model from the OnTargetChanged
        // snapshot and repaint the live window back to that state. No disk
        // write here (the disk still holds the pre-edit values).
        if (Target == null || _snapshot == null) return;
        switch (Target)
        {
            case Zone z when _snapshot is Zone sz: CopyZoneFields(sz, z); break;
            case DesktopClock c when _snapshot is DesktopClock sc: CopyClockFields(sc, c); break;
            case DesktopCalendar cal when _snapshot is DesktopCalendar scal: CopyCalendarFields(scal, cal); break;
            case DesktopMediaPlayer media when _snapshot is DesktopMediaPlayer smp: CopyMediaPlayerFields(smp, media); break;
            case StickyNote n when _snapshot is StickyNote sn: CopyNoteFields(sn, n); break;
            case PanelConfig p when _snapshot is PanelPresetConfig sp: CopyPanelConfigFields(sp, p); break;
            case MergedGroupTarget g when _snapshot is Zone sz: CopyMergedGroupFields(sz, g.Master); break;
            // ponytail 2026-08-26: SubFolder 取消 — 还原到 snapshot 时的字段值。
            case ZoneItem sub when _snapshot is ZoneItem ssub && sub.Type == ItemType.SubFolder: CopySubfolderFields(ssub, sub); break;
            // 分区坞取消：整份快照拷回（含边/模式/颜色/玻璃/名称），再按快照重绘坞。
            case PluginZoneBar bar when _snapshot is PluginZoneBar sbar: bar.CopyFrom(sbar); break;
            // 插件组件取消：只回滚窗口外观/几何，不碰插件自己的 SettingsJson。
            case PluginWidget w when _snapshot is PluginWidget sw: w.CopyFrom(sw); break;
        }
        Save(Target);  // live-preview refresh back to snapshot (no disk write)
        OnTargetChanged();  // rebuild UI from restored model + refresh snapshot
    }

    void LoadPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        // ponytail: mirrors old WidgetSettingsDialog.LoadPreset_Click with two
        // independent cancel layers. The pre-picker payload snapshot restores
        // the live model + window when the inner dialog is cancelled; OK
        // re-baselines the outer snapshot so a later outer Cancel reverts to
        // the post-preset state (preserving the preset), not the pre-pick state.
        var (kind, payload) = BuildCurrentPayload();
        if (kind == null || payload == null || CachedOwner == null) return;

        var applied = PresetButtonsHelper.OpenLoad(CachedOwner, kind.Value, payload,
            onPicked: picked => ApplyPayload(picked),
            onCardPicked: record => ApplyCardPicked(record));

        if (applied == true)
        {
            OnTargetChanged();  // OK: re-capture snapshot to post-preset baseline
        }
        else
        {
            // Inner Cancel (or dialog dismissed) — revert to pre-picker state.
            RestoreFromPayload(payload);
            OnTargetChanged();
        }
    }

    /// <summary>Restore the live model + window to the state captured before the
    /// LoadPresetDialog opened (inner-cancel layer). Mirrors the historical
    /// WidgetSettingsDialog._loadDialogSnapshot restore.</summary>
    void RestoreFromPayload(object snapshot)
    {
        switch (Target)
        {
            case Zone z when snapshot is Zone sz: CopyZoneFields(sz, z); break;
            case MergedGroupTarget g when snapshot is Zone sz: CopyMergedGroupFields(sz, g.Master); break;
            case DesktopClock c when snapshot is DesktopClock sc: CopyClockFields(sc, c); break;
            case DesktopCalendar cal when snapshot is DesktopCalendar scal: CopyCalendarFields(scal, cal); break;
            case DesktopMediaPlayer media when snapshot is DesktopMediaPlayer smp: CopyMediaPlayerFields(smp, media); break;
            case StickyNote n when snapshot is StickyNote sn: CopyNoteFields(sn, n); break;
            case PanelConfig p when snapshot is PanelPresetConfig sp: CopyPanelConfigFields(sp, p); break;
            case ZoneItem sub when sub.Type == ItemType.SubFolder && snapshot is ZoneItem ssub: CopySubfolderFields(ssub, sub); break;
            // 插件组件 / 分区坞：内层对话框取消时把打开前的「外观快照」写回目标
            // （快照本身不含位置/身份/插件私有设置，回退不会碰它们）。
            case PluginWidget w when snapshot is PluginWidgetAppearance wa: wa.ApplyTo(w); break;
            case PluginZoneBar bar when snapshot is PluginZoneBarAppearance ba: ba.ApplyTo(bar); break;
        }
        if (Target != null) Save(Target);  // live-preview refresh back to pre-picker state
    }

    void SavePresetBtn_Click(object sender, RoutedEventArgs e)
    {
        var (kind, payload) = BuildCurrentPayload();
        if (kind == null || payload == null || CachedOwner == null) return;
        PresetButtonsHelper.OpenSave(CachedOwner, kind.Value, payload);
    }

    /// <summary>Snapshot the current Target into (PresetKind, payload) for the
    /// preset helper. PanelConfig round-trips through PanelPresetConfig (which has
    /// Clone()) — the helper expects a serializable snapshot.</summary>
    (PresetKind? kind, object? payload) BuildCurrentPayload() => Target switch
    {
        // 快捷栏：独立的 PresetKind.Dock（落 Presets/Docks，卡片是长条缩略图），
        // 和普通分区预设互不混用 —— 两边的外观字段根本不是一个集合。
        Zone z when z.DockMode => (PresetKind.Dock, (object?)z.Clone()),
        Zone z => (PresetKind.Zone, (object?)z.Clone()),
        MergedGroupTarget g => (PresetKind.Zone, (object?)g.Master.Clone()),
        DesktopClock c => (PresetKind.Clock, (object?)c.Clone()),
        DesktopCalendar cal => (PresetKind.Calendar, (object?)cal.Clone()),
        // 播放器：律动条 / 唱片机是两套独立预设（不同目录、不同对话框标题），按当前形态分流。
        DesktopMediaPlayer mp => (mp.Mode == MediaDisplayMode.Bars
            ? PresetKind.MediaPlayerBars
            : PresetKind.MediaPlayerVinyl, (object?)mp.Clone()),
        StickyNote n => (PresetKind.StickyNote, (object?)n.Clone()),
        PanelConfig p => (PresetKind.Panel, (object?)PanelPresetConfig.FromConfig(new AppConfig { Panel = p })),
        // ponytail 2026-08-26: SubFolder preset — PresetKind.Subfolder 走 PresetService
        // 已有的 SubfolderPreset 序列化分支 (Models/SubfolderPreset.cs)。
        ZoneItem sub when sub.Type == ItemType.SubFolder => (PresetKind.Subfolder, (object?)sub.Clone()),
        // 插件组件：组件宽高 + 外观/玻璃/材质/磁贴进预设；位置、显隐、锁定、实例身份和
        // 插件私有 SettingsJson 不进（见 Models/PluginWidgetPreset.cs）。
        PluginWidget widget => (PresetKind.PluginWidget, (object?)PluginWidgetAppearance.FromWidget(widget)),
        // 分区坞：吸附边 + 行为 + 外观/玻璃进预设；名称、显隐、折叠态、ZoneIds、显示器归属
        // 和插件私有设置不进（见 Models/PluginZoneBarPreset.cs）。
        PluginZoneBar bar => (PresetKind.PluginZoneBar, (object?)PluginZoneBarAppearance.FromBar(bar)),
        _ => (null, null),
    };

    /// <summary>Sync the dialog UI from the live model. Called after the inner
    /// LoadPresetDialog closes with OK — model is already at preset state via
    /// ApplyCardPicked; resync UI without re-capturing snapshot (resnapshot
    /// happens in OnTargetChanged at the bottom of LoadPresetBtn_Click).</summary>
    void ApplyPayload(object? picked)
    {
        // picked is unused here — payload identity was the trigger, the model
        // is already mutated by ApplyCardPicked. We just need to rebuild fields.
        // (Mirrors historical WidgetSettingsDialog.ApplyPayload.)
        OnTargetChanged();
    }

    /// <summary>Per-card click hook for the Load Preset dialog. Writes the
    /// preset's payload into the live model and refreshes the live widget —
    /// real-time preview. Mirrors the old WidgetSettingsDialog.ApplyCardPicked,
    /// minus the deleted global-appearance sync (UseGlobalAppearance removed
    /// in commit e4bd2cf).</summary>
    void ApplyCardPicked(PresetRecord record)
    {
        var app = Application.Current as App;
        switch (Target)
        {
            // 快捷栏预设：只套外观（填充/边框/玻璃/图标大小/悬停动效/倒影/磁贴/单击/
            // 名称显示），名称、图标、图标内容、位置都不动；形态本身也不在拷贝表里。
            case Zone z when z.DockMode && record is DockPreset dz:
            {
                var zoneName = z.Name;
                var zoneIcon = z.IconChar;
                CopyZoneFields(dz.Zone, z);
                z.Name = zoneName;
                z.IconChar = zoneIcon;
                app?.ZoneManager?.GetZoneWindow(z.Id)?.RefreshZone(z);
                break;
            }
            case Zone z when record is ZonePreset zp:
            {
                // 样式预设只套用外观，不覆盖目标分区的「名称 / 图标」。
                var zoneName = z.Name;
                var zoneIcon = z.IconChar;
                CopyZoneFields(zp.Zone, z);
                z.Name = zoneName;
                z.IconChar = zoneIcon;
                // ponytail: real-time preset preview — repaint the live desktop
                // zone window (no disk write; Apply commits later).
                app?.ZoneManager?.GetZoneWindow(z.Id)?.RefreshZone(z);
                break;
            }
            case MergedGroupTarget g when record is ZonePreset zp:
            {
                // 组合分区样式预设：套用组样式，但保留组合「名称/图标」（membership 本就不拷贝）
                // 以及 master 自身的名称/图标，避免解散组合后名称图标被预设覆盖。
                var masterName = g.Master.Name;
                var masterIcon = g.Master.IconChar;
                CopyZoneFields(zp.Zone, g.Master);
                g.Master.Name = masterName;
                g.Master.IconChar = masterIcon;
                // ponytail: preset zone's group style rides along; the group's
                // identity (name/icon/membership) is never overwritten.
                CloneHelper.CopyBaseProperties<MergedGroupStyle>(zp.Zone.MergedGroupStyle, g.Master.MergedGroupStyle);
                app?.ZoneManager?.GetZoneWindow(g.Master.Id)?.RefreshZone(g.Master);
                break;
            }
            case DesktopClock c when record is ClockPreset cp:
            {
                // 时钟没有名称，只保留「图标」不被预设覆盖。
                var clockIcon = c.IconChar;
                CopyClockFields(cp.Clock, c);
                c.IconChar = clockIcon;
                app?.GetClockWindow(c.Id)?.RefreshAppearance(c);
                break;
            }
            case DesktopCalendar cal when record is CalendarPreset cap:
            {
                // 日历没有名称，只保留「图标」不被预设覆盖。
                var calendarIcon = cal.IconChar;
                CopyCalendarFields(cap.Calendar, cal);
                cal.IconChar = calendarIcon;
                app?.GetCalendarWindow(cal.Id)?.RefreshAppearance(cal);
                break;
            }
            case StickyNote n when record is StickyNotePreset snp:
            {
                // 便签「标题」已由 _noteExcluded 排除，这里再保留「图标」。
                var noteIcon = n.IconChar;
                CopyNoteFields(snp.Note, n);
                n.IconChar = noteIcon;
                if (app?.NotesService?.Windows.TryGetValue(n.Id, out var nw) == true && nw is StickyNoteWindow snw)
                    snw.RefreshAppearance(n);
                break;
            }
            // ponytail: real-time preset preview — repaint the live panel window
            case PanelConfig p when record is PanelPreset pp:
                CopyPanelConfigFields(pp.Config, p);
                // ponytail: repaint the live panel window from the mutated live
                // config (no disk write; Apply commits later).
                app?.PanelService?.RefreshAppearance();
                break;
            // 插件组件预设：只套宽高 + 外观/玻璃/材质/磁贴。位置、显隐、锁定、实例身份
            // 和插件私有 SettingsJson 一个都不碰 —— 预设是外观卡，不是「克隆一个组件」。
            case PluginWidget w when record is PluginWidgetPreset wp:
                wp.Widget.ApplyTo(w);
                // 实时预览：把新外观铺到插件组件窗口（不写盘；Apply 才落盘）。
                PluginService.Instance.GetWindow(w.Id)?.RefreshAppearance();
                break;
            // 分区坞预设：只套吸附边/行为/外观。名称、显隐、折叠态、持有的分区 Id、
            // 显示器归属和插件私有设置全部保留。
            case PluginZoneBar bar when record is PluginZoneBarPreset bp:
                bp.Bar.ApplyTo(bar);
                // 实时预览：重排坞窗口（不写盘；Apply 才落盘）。
                ZoneBayService.Instance.ApplySettings(bar);
                break;
            // 播放器预设：整套外观（含该形态的尺寸）套用，但身份/位置/形态/显隐保持不动。
            case DesktopMediaPlayer mp when record is MediaPlayerPreset mpp:
            {
                var mode = mp.Mode;
                CopyMediaPlayerFields(mpp.Player, mp);
                mp.Mode = mode;
                app?.WidgetService?.GetMediaPlayerWindow(mp.Id)?.RefreshAppearance(mp);
                break;
            }
            // ponytail 2026-08-26: SubFolder preset — 镜像 preset.Subfolder 的字段到当前 ZoneItem,
            // SubItems 内容不动 (SubfolderPreset.Clone 不含 SubItems,符合 spec §4.5)。
            case ZoneItem sub when sub.Type == ItemType.SubFolder && record is SubfolderPreset sp:
            {
                // 次级分区没有图标，只保留「名称」不被预设覆盖。
                var subName = sub.Name;
                CopySubfolderFields(sp.Subfolder, sub);
                sub.Name = subName;
                // ponytail: repaint the parent zone window so the subfolder's
                // icon/fill/glass change shows on the desktop (no disk write).
                var parentZone = app?.ZoneManager?.Zones.FirstOrDefault(z => z.Items.Contains(sub));
                if (parentZone != null)
                    app?.ZoneManager?.GetZoneWindow(parentZone.Id)?.RefreshZone(parentZone);
                break;
            }
        }
        _suppressSwitchAnimation = true;
        try { OnTargetChanged(); }
        finally { _suppressSwitchAnimation = false; }  // resync UI to the new model state
    }

    void ToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        // ponytail: same button serves both directions — when docked it pops out,
        // when floating it docks back. Routing is by IsFloating so the host
        // doesn't need to swap event handlers.
        if (IsFloating) DockRequested?.Invoke(this, EventArgs.Empty);
        else UndockRequested?.Invoke(this, EventArgs.Empty);
    }

    void CollapseBtn_Click(object sender, RoutedEventArgs e) => CollapseRequested?.Invoke(this, EventArgs.Empty);

    void CloseTabBtn_Click(object sender, RoutedEventArgs e)
    {
        // ponytail 2026-08-28: 诊断 — 浮窗"开一下就没了"每次都死在这里。记录点击时光标
        // 相对 ✕ 的位置与鼠标捕获状态,分辨真实误触(光标在按钮上)与输入重放幻影
        // (光标远离按钮 → staged input 借捕获路由)。
        if (IsFloating)
        {
            try
            {
                var btn = (System.Windows.Controls.Button)sender;
                var rel = System.Windows.Input.Mouse.GetPosition(btn);
                var screenPx = btn.PointToScreen(rel);
                System.Diagnostics.Trace.WriteLine(
                    $"[PropWin] CloseTabBtn_Click: 光标在✕内({rel.X:F0},{rel.Y:F0}) 屏幕({screenPx.X:F0},{screenPx.Y:F0}) " +
                    $"IsMouseOver={btn.IsMouseOver} Captured={System.Windows.Input.Mouse.Captured?.GetType().Name ?? "null"}");
            }
            catch { }
        }
        // ponytail: one X, two meanings, same placement/style as the docked
        // panel. Docked → close the active tab; floating → close the floating
        // window itself ("点击后浮窗直接关闭").
        if (IsFloating) CloseWindowRequested?.Invoke(this, EventArgs.Empty);
        else CloseTabRequested?.Invoke(this, EventArgs.Empty);
    }

    void OnIsCloseableChanged()
    {
        if (CloseTabBtn != null)
            CloseTabBtn.Visibility = IsCloseable ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnIsFloatingChanged()
    {
        // ponytail: do NOT swap the icon here — the phased flip below swaps it
        // while the button is invisible (ScaleX=0 at the midpoint) so the
        // transition reads as "the button flipped over and is now the new one".
        if (ToggleBtn == null || ToggleIcon == null) return;
        ToggleBtn.ToolTip = IsFloating ? _loc["Common.Dock"] : _loc["Common.Undock"];
        AnimateToggleFlip();
    }

    void AnimateToggleFlip()
    {
        if (ToggleIconScale == null) return;
        // ponytail: true horizontal mirror via ScaleX. Two phases:
        //   1) collapse to ScaleX=0  (button "closes" like a clamshell)
        //   2) swap icon while invisible, then expand to target ±1
        // Phase 1 uses DecelSpline (ends slow — meets the icon swap); phase 2
        // uses AccentSpline (starts fast — opens up from the invisible seam).
        // NOTE: Motion.DecelSpline / Motion.AccentSpline are KeySpline values
        // (consumed by SplineDoubleKeyFrame), NOT IEasingFunction — casting
        // them to IEasingFunction throws InvalidCastException at runtime.
        // Only Motion.StandardSpline (a CubicEase EaseOut) is an IEasingFunction;
        // reuse it for both phases.
        var toFloating = IsFloating;
        var easing = (System.Windows.Media.Animation.IEasingFunction)FindResource("Motion.StandardSpline");
        var phase1 = new System.Windows.Media.Animation.DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(140),
            EasingFunction = easing,
        };
        phase1.Completed += (_, _) =>
        {
            if (ToggleIconScale == null) return;
            // Swap icon while invisible (ScaleX=0).
            ToggleIcon.Data = (System.Windows.Media.Geometry)FindResource(
                toFloating ? "Icon.Dock" : "Icon.Undock");
            var phase2 = new System.Windows.Media.Animation.DoubleAnimation
            {
                From = 0,
                To = toFloating ? -1.0 : 1.0,
                Duration = TimeSpan.FromMilliseconds(160),
                EasingFunction = easing,
            };
            ToggleIconScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, phase2);
        };
        ToggleIconScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, phase1);
    }

    void OnTargetChanged()
    {
        if (FieldScroller == null) return; // pre-InitializeComponent guard
        // ponytail 2026-11-14(审计修复 P2-13): 已经全量重建,之前挂起的重建请求作废。
        _rebuildPending = false;

        // ponytail 2026-11-14(媒体消费者计数): 目标不再是播放器 → 面板不再需要实时媒体
        // 信息,立刻释放消费者(1s 轮询只在确实需要时保留)。切到播放器时由
        // MakeFollowSessionRow.Rebuild() 里的 AcquireMediaConsumer() 重新获取。
        if (Target is not DesktopMediaPlayer) ReleaseMediaConsumer();

        // ponytail 2026-10 (修老 BUG): 退掉「上一棵字段树」的 DP 订阅必须在这里做,
        // 不能放在 SetFieldRoot 里 —— 所有 Build*Fields 都是「先把行建好(行里注册订阅)、
        // 最后才 SetFieldRoot(root)」, 在 SetFieldRoot 里退订阅会把同一批刚注册的订阅
        // 一起退掉。后果正是用户报的现象: 滑块能拖、右侧数字在变, 但 onChange 永不触发
        // → Preview 不跑 → 窗口外观毫无变化(实测 Preview 调用数 = 0; 手动挂同一描述符则命中 1 次)。
        ReleaseDpHooks();

        // ponytail: capture snapshot BEFORE building the field tree so Cancel
        // restores the model state the user saw when they opened the panel.
        // PanelConfig lacks a Clone(); route through PanelPresetConfig round-trip.
        _snapshot = Target switch
        {
            Zone z => z.Clone(),
            MergedGroupTarget g => g.Master.Clone(),
            DesktopClock c => c.Clone(),
            DesktopCalendar cal => cal.Clone(),
            DesktopMediaPlayer mp => mp.Clone(),
            StickyNote n => n.Clone(),
            PanelConfig p => PanelPresetConfig.FromConfig(new AppConfig { Panel = p }).Clone(),
            // 分区坞：Clone() 深拷贝 ZoneIds，取消时按快照整体还原（坞有自己的外观字段集）。
            PluginZoneBar bar => bar.Clone(),
            // 插件组件：外观字段全在 SDK 的扁平结构上，浅拷即够（没有引用型可变字段）。
            PluginWidget widget => widget.Clone(),
            // ponytail 2026-08-26: SubFolder 用 ZoneItem.Clone() (已有,深拷贝 SubItems + 所有专属字段)。
            ZoneItem sub when sub.Type == ItemType.SubFolder => sub.Clone(),
            _ => null,
        };
        UpdateButtonBarEnabled();
        // 播放器的预设卡分两套（律动条 / 唱片机，各存各的目录），由 BuildCurrentPayload
        // 按当前形态决定走哪一套；这里不再置灰。
        _mediaDataSourceCombo = null;   // 新字段树还没建，旧下拉引用作废（见 DebugMediaDataSourceItemCount）

        switch (Target)
        {
            case Zone z when z.DockMode:
                // 快捷栏：独立的一套字段树（没有宽/高、网格、标题栏、自定义图标、
                // 文件夹映射、自动整理；形态本身创建时定死，面板里不给切）。
                InstanceName = EditableNameOf(z);
                SetInstanceIcon("Icon.DockBar");
                BuildDockFields(z);
                break;
            case Zone z:
                InstanceName = EditableNameOf(z);
                SetInstanceIcon("Icon.Zones");
                BuildZoneFields(z);
                break;
            // ponytail 2026-08-25: Clock/Calendar/Note/Panel targets build their
            // own field trees per the per-component settings spec. Each builder
            // reuses MakeSection/MakeCheckRow/MakeColorRow/MakeTextRow/
            // MakeNumberSubBlock/MakeSliderRow/MakeCheckRowWithSideBtn from
            // BuildZoneFields, plus the shared dialogs (动效设置 / 液态玻璃) and
            // the BgImageBinding-based background-image row.
            // Header = icon + window name, matching the management list rows
            // and the tab strip titles (no "某某设置" labels).
            case DesktopClock c:
                InstanceName = $"{_loc["Breadcrumb.Clock"]} ({(c.Mode == ClockDisplayMode.Digital ? _loc["ClockProp.Digital"] : _loc["ClockProp.Analog"])})";
                SetInstanceIcon("Icon.Clock");
                BuildClockFields(c);
                break;
            case DesktopCalendar cal:
                InstanceName = $"{_loc["Breadcrumb.Calendar"]} {cal.DisplayYear}-{cal.DisplayMonth:D2}";
                SetInstanceIcon("Icon.Calendar");
                BuildCalendarFields(cal);
                break;
            case DesktopMediaPlayer media:
                InstanceName = $"{_loc["Manage.MediaPlayers"]} ({(media.Mode == MediaDisplayMode.Bars ? _loc["Media.ModeBars"] : _loc["Media.ModeVinyl"])})";
                SetInstanceIcon("Icon.Media");
                BuildMediaPlayerFields(media);
                break;
            case StickyNote note:
                InstanceName = string.IsNullOrEmpty(note.Title) ? _loc["StickyNotePage.FallbackTitle"] : note.Title;
                SetInstanceIcon("Icon.Sticky");
                BuildNoteFields(note);
                break;
            case PanelConfig p:
                InstanceName = _loc["PanelPage.PanelTitle"];
                SetInstanceIcon("Icon.Panel");
                BuildPanelFields(p);
                break;
            // ponytail 2026-08-26: merged-group editor (组合分区字段分类.txt).
            // Group-level style lives on the master's MergedGroupStyle +
            // MergedGroupMembership; the master's per-zone editor stays reachable
            // from the Zones page.
            case MergedGroupTarget g:
                InstanceName = EditableNameOf(g);
                SetInstanceIcon("Icon.Merged");
                BuildMergedGroupFields(g.Master);
                break;
            // ponytail 2026-08-26: Task 7 — SubFolder zone item style editor.
            // 5 groups + 15 controls mirror docs/superpowers/specs/2026-08-25-subfolder-design.md §5.
            case ZoneItem sub when sub.Type == ItemType.SubFolder:
                InstanceName = sub.Name;
                SetInstanceIcon("Icon.Folder");
                BuildSubfolderFields(sub);
                break;
            // 分区坞：宿主侧组件，没有宽/高、没有磁贴/标题栏/图标/预设；
            // 字段树只有「基本 / 行为 / 外观 / 液态玻璃」四节（见《组件插件-初步方案》§6）。
            case PluginZoneBar bar:
                InstanceName = string.IsNullOrWhiteSpace(bar.Name) ? _loc["ZoneBay.Title"] : bar.Name;
                SetInstanceIcon("Icon.ZoneBay");
                BuildZoneBayFields(bar);
                break;
            // 插件组件：插件只画内容，窗口外观（几何/填充/边框/圆角/玻璃/锁定）由宿主负责，
            // 所以这里的字段树和内置组件同一套语义，但字段集受 SDK 的 PluginWidget 限制。
            case PluginWidget widget:
                InstanceName = PluginService.Instance
                                   .FindDescriptor(widget.PluginId, widget.WidgetTypeId)?.DisplayName
                               ?? widget.PluginId;
                SetInstanceIcon("Icon.Plugin");
                BuildPluginWidgetFields(widget);
                break;
            default:
                InstanceName = "";
                SetInstanceIcon(null);
                SetFieldRoot(new TextBlock
                {
                    Margin = new Thickness(16),
                    Text = Target == null ? _loc["PropertyPanel.NoTarget"] : _loc["PropertyPanel.NotImplemented"],
                    Foreground = (Brush)FindResource("Brush.Text.Tertiary"),
                });
                break;
        }
        // Folder-mapping sync baseline: captured after the field tree is built.
        _lastFolderMappingState = FolderMappingStateOf(Target);
        // 状态区 + 磁贴门控：字段树建完后按当前状态渲染。
        BuildStatusArea(Target);
        ApplyTileGating(CurrentTileMode());
        AnimateSwitch();
    }

    /// <summary>Assign the header icon for the active target; pass null/unknown
    /// keys to collapse it (NoTarget / NotImplemented placeholders).</summary>
    void SetInstanceIcon(string? resourceKey)
    {
        if (InstanceIcon == null) return;
        if (string.IsNullOrEmpty(resourceKey) ||
            FindResource(resourceKey) is not System.Windows.Media.Geometry geometry)
        {
            InstanceIcon.Visibility = Visibility.Collapsed;
            return;
        }
        InstanceIcon.Data = geometry;
        InstanceIcon.Visibility = Visibility.Visible;
    }

    // ponytail: spec §4.3 — selection switch: Opacity 0→1 + TranslateX 12→0.
    // Runs on each Target change so clicks between rows replay the motion.
    void AnimateSwitch()
    {
        if (RootGrid == null) return;
        if (_suppressSwitchAnimation)
        {
            // 预设卡点击实时预览：跳过淡入+滑动，直接落到最终可见态。
            RootGrid.Opacity = 1;
            RootTranslate.X = 0;
            return;
        }
        RootGrid.Opacity = 0;
        RootTranslate.X = 12;
        var fade = new System.Windows.Media.Animation.DoubleAnimation
        {
            From = 0, To = 1,
            Duration = (Duration)FindResource("Motion.Normal"),
        };
        var slide = new System.Windows.Media.Animation.DoubleAnimation
        {
            From = 12, To = 0,
            Duration = (Duration)FindResource("Motion.Normal"),
        };
        RootGrid.BeginAnimation(OpacityProperty, fade);
        RootTranslate.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, slide);
    }

    // ── Field tree for Zone ──
    //
    // Sections: 开关区 / 基本 / 标题栏 / 边框与填充 / 液态玻璃 / 背景图片
    // Each control wires back via the Save() closure — mutating the Zone
    // instance and repainting the live window via Preview (preview mode).
    // Persist (disk write) is deferred to Apply/Commit; both callbacks are
    // wired by the host page. If not wired, updates stay in-memory only.

    /// <summary>重新渲染字段树以反映 TileMode / HideAppName / CustomIcon 的依赖更新。</summary>
    /// <remarks>整棵树重建 → 旧行的 DP 订阅必须先退掉，否则每重建一次就漏一批。</remarks>
    void Rebuild(Zone z)
    {
        ReleaseDpHooks();
        BuildZoneFields(z);
    }

    /// <summary>播放器字段树重渲染（换色模式等联动行）。</summary>
    void Rebuild(DesktopMediaPlayer media)
    {
        ReleaseDpHooks();
        BuildMediaPlayerFields(media);
    }

    // ── 状态区（顶部实时状态条）──
    //
    // 替代原「边框+横杠」占位。内容跟随目标真实状态实时变化：
    // 显示/锁定滑动开关（SwitchStyle）、删除分区按钮（Apply 同款填充）、
    // 状态 chips（文件夹映射 / 监听中 / 组合分区中 — 激活亮起、未激活变暗）、
    // 面板与便签的快捷键设置行。破坏性/窗口级操作经宿主回调执行。

    /// <summary>删除分区坞（属性面板状态区那个按钮）。由宿主 DeleteTarget 接线：确认后删坞、
    /// 把坞里的分区放回桌面，并关掉编辑器。分区坞没有行内按钮，这里是删除的主入口。</summary>

    /// <summary>按当前 Target 全量构建状态区。SubFolder 等无适用内容的目标折叠整个区域。</summary>
    void BuildStatusArea(object? target)
    {
        if (StatusHost == null) return; // pre-InitializeComponent guard
        StatusHost.Children.Clear();
        // 清空增量刷新引用，由各构建器重新登记。
        _statusVisibleCb = null;
        _statusLockCb = null;
        _zoneBayStatusChips = null;
        _statusChips.Clear();
        _statusHotkeyText = null;
        _statusHotkeyGetter = null;
        switch (target)
        {
            case Zone z: BuildZoneStatus(z); break;
            case MergedGroupTarget g: BuildMergedGroupStatus(g); break;
            case DesktopClock c: BuildClockStatus(c); break;
            case DesktopCalendar cal: BuildCalendarStatus(cal); break;
            case DesktopMediaPlayer media: BuildMediaPlayerStatus(media); break;
            case StickyNote n: BuildNoteStatus(n); break;
            case PanelConfig p: BuildPanelStatus(p); break;
            case PluginZoneBar bar: BuildZoneBayStatus(bar); break;
            case PluginWidget widget: BuildPluginWidgetStatus(widget); break;
            default:
                StatusArea.Visibility = Visibility.Collapsed;
                _statusBuiltFor = null;
                return;
        }
        StatusArea.Visibility = Visibility.Visible;
        _statusBuiltFor = target;
    }

    /// <summary>轻量实时刷新 — 增量更新已有开关/词条状态，不重建控件、不碰字段树。
    /// 开关值真正变化时才触发 SwitchStyle 的滑动动画；无关事件（如便签打字保存）
    /// 赋值同值不产生动画，不会闪。</summary>
    public void RefreshStatusArea()
    {
        if (Target == null) { StatusArea.Visibility = Visibility.Collapsed; return; }
        if (!ReferenceEquals(_statusBuiltFor, Target)) { BuildStatusArea(Target); return; }
        switch (Target)
        {
            case Zone z:
                if (_statusVisibleCb != null) _statusVisibleCb.IsChecked = z.IsVisible;
                if (_statusLockCb != null) _statusLockCb.IsChecked = z.IsLocked;
                break;
            case MergedGroupTarget g:
                if (_statusVisibleCb != null) _statusVisibleCb.IsChecked = g.Master.IsVisible;
                if (_statusLockCb != null) _statusLockCb.IsChecked = g.Master.IsLocked;
                break;
            case DesktopClock c:
                if (_statusVisibleCb != null) _statusVisibleCb.IsChecked = c.IsVisible;
                if (_statusLockCb != null) _statusLockCb.IsChecked = c.IsLocked;
                break;
            case DesktopCalendar cal:
                if (_statusVisibleCb != null) _statusVisibleCb.IsChecked = cal.IsVisible;
                if (_statusLockCb != null) _statusLockCb.IsChecked = cal.IsLocked;
                break;
            case DesktopMediaPlayer media:
                if (_statusVisibleCb != null) _statusVisibleCb.IsChecked = media.IsVisible;
                if (_statusLockCb != null) _statusLockCb.IsChecked = media.IsLocked;
                break;
            case StickyNote n:
                if (_statusVisibleCb != null) _statusVisibleCb.IsChecked = n.IsVisible;
                if (_statusLockCb != null) _statusLockCb.IsChecked = n.IsLocked;
                break;
            case PanelConfig p:
                if (_statusVisibleCb != null) _statusVisibleCb.IsChecked = p.PanelEnabled;
                break;
            case PluginZoneBar bar:
                // 开关跟真实可见性走；位置/展开方式词条单独重刷（不重建开关）。
                if (_statusVisibleCb != null) _statusVisibleCb.IsChecked = bar.IsVisible;
                RefreshZoneBayChips(bar);
                break;
            case PluginWidget widget:
                if (_statusVisibleCb != null) _statusVisibleCb.IsChecked = widget.IsVisible;
                if (_statusLockCb != null) _statusLockCb.IsChecked = widget.IsLocked;
                break;
        }
        foreach (var (chip, isActive) in _statusChips)
            ApplyChipState(chip, isActive());
        if (_statusHotkeyText != null && _statusHotkeyGetter != null)
            _statusHotkeyText.Text = _statusHotkeyGetter();
    }

    CheckBox? _statusVisibleCb;
    CheckBox? _statusLockCb;
    object? _statusBuiltFor;
    StackPanel? _zoneBayStatusChips;
    readonly List<(Border Chip, Func<bool> IsActive)> _statusChips = new();
    TextBlock? _statusHotkeyText;
    Func<string>? _statusHotkeyGetter;

    // ponytail 2026-11-14(媒体消费者计数): 面板第一次需要媒体信息(构建播放器属性里的
    // "跟随的应用"下拉)时 AcquireConsumer,面板 Unloaded/换离播放器目标时 Release ——
    // 与 MediaPlayerWidget 的 Acquire/Release 配对,避免属性面板打开过一次后
    // MediaSessionService 的 1s 轮询永远残留。_mediaConsumerAcquired 保证幂等,不重复计数。
    bool _mediaConsumerAcquired;

    void AcquireMediaConsumer()
    {
        if (_mediaConsumerAcquired) return;
        _mediaConsumerAcquired = true;
        try { MediaSessionService.Instance.AcquireConsumer(); } catch { }
    }

    void ReleaseMediaConsumer()
    {
        if (!_mediaConsumerAcquired) return;
        _mediaConsumerAcquired = false;
        try { MediaSessionService.Instance.ReleaseConsumer(); } catch { }
    }

    void ApplyChipState(Border chip, bool active)
    {
        chip.Opacity = active ? 1.0 : 0.75;
        chip.Background = active
            ? new SolidColorBrush(Color.FromArgb(0x40, 0x4A, 0xC0, 0x4A))
            : (Brush)FindResource("Brush.Bg.Input");
        if (chip.Child is TextBlock tb)
            tb.Foreground = active
                ? (Brush)FindResource("Brush.Text.Primary")
                : (Brush)FindResource("Brush.Text.Tertiary");
    }

    /// <summary>分区显示/隐藏 — 与窗口标题栏隐藏按钮、恢复按钮走同一条路径：
    /// ZoneManager.HideZone/ShowZone 内部会调用 ZoneWindow.HideZone/ShowZone，
    /// 从而正确播放窗口折叠/展开动画、切换恢复按钮并触发 ZonesChanged /
    /// ZoneVisibilityChanged 同步刷新状态区开关。</summary>
    void ApplyZoneVisibility(Zone z)
    {
        var zm = (Application.Current as App)?.ZoneManager;
        if (zm == null) return;
        if (z.IsVisible) zm.HideZone(z.Id); // → window.HideZone（窗口隐藏按钮同款；无恢复按钮则彻底隐藏）
        else zm.ShowZone(z);                // → window.ShowZone（恢复按钮/重新打开同款）
    }

    /// <summary>分区锁定 — 与窗口标题栏锁按钮走同一条路径：SetLocked 触发
    /// ZoneManager.LockChanged → ZoneWindow.OnServiceLockChanged → ApplyLockState
    /// 切换窗口锁按钮图标；再 NotifyChanged + SaveConfig 持久化并刷新列表/状态区。
    /// 不能只走 Save()（UpdateZone 不触发 LockChanged，窗口按钮图标不会变）。</summary>
    void ApplyZoneLock(Zone z, bool locked)
    {
        z.IsLocked = locked;
        var zm = (Application.Current as App)?.ZoneManager;
        if (zm == null) return;
        zm.SetLocked(z.Id.ToString(), locked); // LockChanged → 窗口锁按钮图标切换
        zm.NotifyChanged();                    // ZonesChanged → 列表行 / 状态区刷新
        zm.SaveConfig();                       // 持久化（窗口 LockBtn_Click 同款）
    }

    /// <summary>小组件锁定 — 与组件窗口标题栏的锁按钮走同一条路径：服务的 SetLocked
    /// 内部改模型 + 抛 LockChanged（组件窗口据此切 🔒/🔓、右键「锁定/解锁」文案与四角
    /// 缩放手柄），随后 Save() 落盘。不要在这里先写模型字段：组件窗口的
    /// OnServiceLockChanged 若按「模型已是新值」判重会误判早退，图标/手柄不刷新。</summary>
    void ApplyWidgetLock(object target, bool locked)
    {
        // 便签在 NotesService；时钟/日历/播放器在 WidgetService —— 两条服务同签名同语义。
        if (target is StickyNote n)
        {
            if (Application.Current is App appN && appN.NotesService is NotesService notesService)
            {
                notesService.SetLocked(n.Id.ToString(), locked);
                notesService.Save();
            }
            return;
        }
        string? id = target switch
        {
            DesktopClock c => c.Id.ToString(),
            DesktopCalendar cal => cal.Id.ToString(),
            DesktopMediaPlayer media => media.Id.ToString(),
            _ => null,
        };
        if (id == null) return;
        if (Application.Current is App app && app.WidgetService is WidgetService widgetService)
        {
            widgetService.SetLocked(id, locked);
            widgetService.Save();
        }
    }

    // ── 分区 ──

    void BuildZoneStatus(Zone z)
    {
        if (z.DockMode) { BuildDockStatus(z); return; }
        // 行1：显示/锁定开关
        var row1 = new DockPanel { LastChildFill = false };
        _statusVisibleCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Visible"], z.IsVisible,
            _ => ApplyZoneVisibility(z)); // 与窗口显示/隐藏按钮同路径
        _statusLockCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Locked"], z.IsLocked,
            on => ApplyZoneLock(z, on));
        StatusHost.Children.Add(row1);

        // 行2：操作按钮（加入组合分区 / 删除分区）
        var row2 = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 10, 0, 0) };
        var delete = MakeStatusDangerButton(_loc["PropertyPanel.Status.DeleteZone"]);
        delete.Click += (_, _) => DeleteTarget?.Invoke(z);
        DockPanel.SetDock(delete, Dock.Right);
        row2.Children.Add(delete);
        var zm = (Application.Current as App)?.ZoneManager;
        bool otherGroups = zm != null && zm.Zones.Any(o =>
            o.MergedGroupMembership.SubZoneIds.Count > 0 && o.Id != z.Id);
        if (otherGroups)
        {
            var add = MakeStatusOutlineButton(_loc["Manage.Zone.AddToMerge"]);
            add.Click += (_, _) => AddZoneToMerge?.Invoke(z);
            row2.Children.Add(add);
        }
        StatusHost.Children.Add(row2);

        // 行3：状态词条单独一行（底部），不再与开关挤同一行
        StatusHost.Children.Add(MakeZoneStatusChips(z, topMargin: 10));
    }

    /// <summary>快捷栏的状态区：「显示」+「锁定」开关 + 删除；没有合并、没有文件夹映射。
    /// 下面一行是形态与尺寸的只读词条（形态不可改，写出来让用户知道）。
    ///
    /// ponytail 2026-11-01: 锁定与分区同一条路径（<see cref="ApplyZoneLock"/> → ZoneManager.SetLocked
    /// → LockChanged → ZoneWindow.ApplyLockState）。快捷栏没有标题栏，锁按钮不可见，但锁定后
    /// 条体不能拖动、图标不能换位/不能接收拖入 —— 和分区"锁住就不能挪"是同一个语义。</summary>
    void BuildDockStatus(Zone z)
    {
        var row1 = new DockPanel { LastChildFill = false };
        _statusVisibleCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Visible"], z.IsVisible,
            _ => ApplyZoneVisibility(z));
        _statusLockCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Locked"], z.IsLocked,
            on => ApplyZoneLock(z, on));
        StatusHost.Children.Add(row1);

        var row2 = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 10, 0, 0) };
        var delete = MakeStatusDangerButton(_loc["DockMenu.DeleteDock"]);
        delete.Click += (_, _) => DeleteTarget?.Invoke(z);
        DockPanel.SetDock(delete, Dock.Right);
        row2.Children.Add(delete);
        StatusHost.Children.Add(row2);
    }

    FrameworkElement MakeZoneStatusChips(Zone z, double topMargin = 0)
    {
        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, topMargin, 0, 0),
        };
        // 与列表行徽章同款绿底；未激活则暗下去（灰底 + 三级文字）。
        // 登记 (chip, getter) 供增量刷新按真实状态更新亮/暗。
        var folderChip = MakeStatusChip(_loc["Manage.Status.FolderMapping"],
            z.FolderMappingEnabled || z.MergedGroupStyle.FolderMappingEnabled);
        _statusChips.Add((folderChip, () => z.FolderMappingEnabled || z.MergedGroupStyle.FolderMappingEnabled));
        sp.Children.Add(folderChip);

        var listeningChip = MakeStatusChip(_loc["PropertyPanel.Status.Listening"], z.AutoOrganizeWatching);
        _statusChips.Add((listeningChip, () => z.AutoOrganizeWatching));
        sp.Children.Add(listeningChip);

        var mergedChip = MakeStatusChip(_loc["PropertyPanel.Status.InMergedGroup"],
            z.MergedGroupMembership.GroupId.HasValue || z.MergedGroupMembership.SubZoneIds.Count > 0);
        _statusChips.Add((mergedChip, () =>
            z.MergedGroupMembership.GroupId.HasValue || z.MergedGroupMembership.SubZoneIds.Count > 0));
        sp.Children.Add(mergedChip);
        return sp;
    }

    // ── 组合分区 ──

    void BuildMergedGroupStatus(MergedGroupTarget g)
    {
        var z = g.Master;
        // 行1：显示/锁定开关（组合分区自身无需「组合分区中」状态词条）
        var row1 = new DockPanel { LastChildFill = false };
        _statusVisibleCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Visible"], z.IsVisible,
            _ => ApplyZoneVisibility(z)); // 与组合分区窗口显示/隐藏按钮同路径
        _statusLockCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Locked"], z.IsLocked,
            on => ApplyZoneLock(z, on));
        StatusHost.Children.Add(row1);

        // 行2：分离单个分区 / 解散组合分区
        var row2 = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 10, 0, 0) };
        var disband = MakeStatusDangerButton(_loc["Merge.DisbandAll"]);
        disband.Click += (_, _) => DeleteTarget?.Invoke(g);
        DockPanel.SetDock(disband, Dock.Right);
        row2.Children.Add(disband);
        if (z.MergedGroupMembership.SubZoneIds.Count > 0)
        {
            var single = MakeStatusOutlineButton(_loc["MergePage.DisbandSingle"]);
            single.Click += (_, _) => DisbandSingleFromGroup?.Invoke(z);
            row2.Children.Add(single);
        }
        StatusHost.Children.Add(row2);
    }

    // ── 时钟 / 日历 ──

    void BuildClockStatus(DesktopClock c)
    {
        var row1 = new DockPanel { LastChildFill = false };
        _statusVisibleCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Visible"], c.IsVisible,
            _ => ToggleVisibility?.Invoke(c));
        _statusLockCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Locked"], c.IsLocked,
            on => ApplyWidgetLock(c, on));
        StatusHost.Children.Add(row1);
        AddDeleteRow(_loc["ClockPage.Delete"], c);
    }

    void BuildCalendarStatus(DesktopCalendar cal)
    {
        var row1 = new DockPanel { LastChildFill = false };
        _statusVisibleCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Visible"], cal.IsVisible,
            _ => ToggleVisibility?.Invoke(cal));
        _statusLockCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Locked"], cal.IsLocked,
            on => ApplyWidgetLock(cal, on));
        StatusHost.Children.Add(row1);
        AddDeleteRow(_loc["CalendarPage.Delete"], cal);
    }

    // ── 播放器状态区 ──

    void BuildMediaPlayerStatus(DesktopMediaPlayer media)
    {
        var row1 = new DockPanel { LastChildFill = false };
        _statusVisibleCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Visible"], media.IsVisible,
            _ => ToggleVisibility?.Invoke(media));
        _statusLockCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Locked"], media.IsLocked,
            on => ApplyWidgetLock(media, on));
        StatusHost.Children.Add(row1);

        // 形态 + 实时播放状态 chips（播放中 / 已暂停 / 未检测到媒体）
        var chips = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 10, 0, 0),
        };
        chips.Children.Add(MakeStatusChip(
            media.Mode == MediaDisplayMode.Bars ? _loc["Media.ModeBars"] : _loc["Media.ModeVinyl"], true));

        var playChip = MakeStatusChip(_loc["Media.Playing"],
            MediaSessionService.Instance.Now.IsPlaying && !media.Paused);
        _statusChips.Add((playChip, () => MediaSessionService.Instance.Now.IsPlaying && !media.Paused));
        chips.Children.Add(playChip);

        var pausedChip = MakeStatusChip(_loc["Media.Paused"],
            media.Paused || (MediaSessionService.Instance.Now.HasSession && !MediaSessionService.Instance.Now.IsPlaying));
        _statusChips.Add((pausedChip, () =>
            media.Paused || (MediaSessionService.Instance.Now.HasSession && !MediaSessionService.Instance.Now.IsPlaying)));
        chips.Children.Add(pausedChip);

        var idleChip = MakeStatusChip(_loc["Media.Idle"], !MediaSessionService.Instance.Now.HasSession);
        _statusChips.Add((idleChip, () => !MediaSessionService.Instance.Now.HasSession));
        chips.Children.Add(idleChip);

        StatusHost.Children.Add(chips);
        AddDeleteRow(_loc["Media.Delete"], media);
    }

    void AddDeleteRow(string label, object target)
    {
        var row = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 10, 0, 0) };
        var delete = MakeStatusDangerButton(label);
        delete.Click += (_, _) => DeleteTarget?.Invoke(target);
        DockPanel.SetDock(delete, Dock.Right);
        row.Children.Add(delete);
        StatusHost.Children.Add(row);
    }

    // ── 便签（删除按钮下方放快捷键设置）──

    void BuildNoteStatus(StickyNote n)
    {
        var row1 = new DockPanel { LastChildFill = false };
        _statusVisibleCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Visible"], n.IsVisible,
            _ => ToggleVisibility?.Invoke(n));
        _statusLockCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Locked"], n.IsLocked,
            on => ApplyWidgetLock(n, on));
        StatusHost.Children.Add(row1);
        AddDeleteRow(_loc["StickyNotePage.Delete"], n);
        StatusHost.Children.Add(MakeHotkeyStatusRow(
            () => n.HotkeyEnabled ? ManagementWindow.GetHotkeyLabel(n.HotkeyModifiers, n.HotkeyKey) : _loc["Hotkey.None"],
            btn => ShowNoteHotkeyMenu?.Invoke(n, btn)));
    }

    // ── 面板（无删除概念：启用开关 + 快捷键设置）──

    void BuildPanelStatus(PanelConfig p)
    {
        var row1 = new DockPanel { LastChildFill = false };
        _statusVisibleCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Enabled"], p.PanelEnabled,
            _ => ToggleVisibility?.Invoke(p));
        StatusHost.Children.Add(row1);
        StatusHost.Children.Add(MakeHotkeyStatusRow(
            () => GetPanelHotkeyLabel?.Invoke() ?? _loc["Hotkey.None"],
            btn => ShowPanelHotkeyMenu?.Invoke(p, btn)));
    }

    // ── 状态区控件构建器 ──

    /// <summary>滑动开关行：固定标签 + SwitchStyle（圆角轨道+圆点，开=主题色填充）。
    /// 返回 CheckBox 供增量刷新引用。</summary>
    CheckBox AddStatusSwitch(Panel panel, string label, bool isOn, Action<bool> onToggle)
    {
        var cb = new CheckBox
        {
            IsChecked = isOn,
            Style = (Style)FindResource("SwitchStyle"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
        };
        // Click 只在用户点击时触发（程序改 IsChecked 不触发）→ 增量刷新不会回声。
        cb.Click += (_, _) => onToggle(cb.IsChecked == true);
        var stack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(cb);
        panel.Children.Add(stack);
        return cb;
    }

    /// <summary>状态 chip — 激活亮起（列表徽章同款绿底），未激活和禁用一样暗下去。</summary>
    Border MakeStatusChip(string text, bool active)
    {
        return new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = active ? 1.0 : 0.75,
            Background = active
                ? new SolidColorBrush(Color.FromArgb(0x40, 0x4A, 0xC0, 0x4A))
                : (Brush)FindResource("Brush.Bg.Input"),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = active
                    ? (Brush)FindResource("Brush.Text.Primary")
                    : (Brush)FindResource("Brush.Text.Tertiary"),
            },
        };
    }

    /// <summary>删除/解散按钮 — 固定蓝填充按钮（FillBtn：深蓝底白字，悬停内部高光）。</summary>
    Button MakeStatusDangerButton(string text)
    {
        var btn = new Button
        {
            Content = text,
            Cursor = Cursors.Hand,
            Style = (Style)FindResource("FillBtn"),
            Padding = new Thickness(12, 5, 12, 5),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        };
        return btn;
    }

    /// <summary>次要操作按钮 — 固定蓝描边按钮（OutlineBtn：亮蓝底 + 蓝边框 + 白字）。</summary>
    Button MakeStatusOutlineButton(string text)
    {
        var btn = new Button
        {
            Content = text,
            Cursor = Cursors.Hand,
            Style = (Style)FindResource("OutlineBtn"),
            Padding = new Thickness(12, 5, 12, 5),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        return btn;
    }

    /// <summary>快捷键设置行：标签 + 当前值（等宽字体）+ 右侧「设置快捷键」按钮。
    /// getLabel 用于增量刷新当前值文本。</summary>
    FrameworkElement MakeHotkeyStatusRow(Func<string> getLabel, Action<FrameworkElement> onOpen)
    {
        var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 10, 0, 0) };
        var btn = new Button
        {
            Content = _loc["StickyNotePage.SetHotkey"],
            Cursor = Cursors.Hand,
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11,
            Background = (Brush)FindResource("Brush.Bg.Input"),
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            BorderBrush = (Brush)FindResource("Brush.Border.Subtle"),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
        };
        btn.Click += (_, _) => onOpen(btn);
        DockPanel.SetDock(btn, Dock.Right);
        dock.Children.Add(btn);
        var label = new TextBlock
        {
            Text = _loc["PropertyPanel.Status.Hotkey"] + ":",
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        DockPanel.SetDock(label, Dock.Left);
        dock.Children.Add(label);
        var current = new TextBlock
        {
            Text = getLabel(),
            FontSize = 11,
            FontFamily = new FontFamily("Cascadia Code, Consolas, monospace"),
            Foreground = (Brush)FindResource("Brush.Text.Primary"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        dock.Children.Add(current);
        _statusHotkeyText = current;
        _statusHotkeyGetter = getLabel;
        return dock;
    }

    // ── 磁贴模式门控 ──
    //
    // 磁贴模式开启 = 标题栏消失 → 标题栏分类整组灰显 0.4 并不可交互。
    // 各字段构建器把标题栏 section 注册进 _tileGated；磁贴开关切换时实时应用。

    readonly List<FrameworkElement> _tileGated = new();

    bool CurrentTileMode() => Target switch
    {
        Zone z => z.TileMode,
        MergedGroupTarget g => g.Master.MergedGroupStyle.TileMode,
        DesktopClock c => c.TileMode,
        DesktopCalendar cal => cal.TileMode,
        DesktopMediaPlayer media => media.TileMode,
        StickyNote n => n.TileMode,
        _ => false,
    };

    void ApplyTileGating(bool tileMode)
    {
        foreach (var el in _tileGated)
        {
            el.IsEnabled = !tileMode;
            el.Opacity = tileMode ? 0.4 : 1.0;
            el.ToolTip = tileMode ? _loc["PropertyPanel.Status.TileDisabledHint"] : null;
        }
    }

    // ── 自定义图标实时门控 ──
    CheckBox? _customIconCb;
    int? _lastZoneItemCount;

    /// <summary>按 TileMode + 图标数更新「自定义图标」勾选行的可用状态（灰显 0.4 + Tooltip）。</summary>
    void ApplyCustomIconGating(Zone z)
    {
        if (_customIconCb == null) return;
        bool allowed = z.TileMode && z.Items.Count <= 1;
        _customIconCb.IsEnabled = allowed;
        _customIconCb.Opacity = allowed ? 1.0 : 0.4;
        _customIconCb.ToolTip = allowed
            ? _loc["ZoneProp.CustomIconHint"]
            : _loc["ZoneProp.CustomIconDisabledHint"];
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  快捷栏（Dock）字段树
    //  形态在创建时定死（DockMode），所以这里没有「宽/高、网格吸附、自动排列、
    //  自定义图标、标题栏、文件夹映射、自动整理」这些分区专属项；多出来的是
    //  图标大小、单击打开、悬停放大、倒影。
    // ═══════════════════════════════════════════════════════════════════════
    void BuildDockFields(Zone z)
    {
        _tileGated.Clear();
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };

        // 基本
        var basic = MakeSection(_loc["DockProp.Section.Basic"]);
        basic.Children.Add(MakeNameRow(_loc["ZoneProp.Name"], z.Name,
            v => { z.Name = v ?? ""; Save(z); }));
        basic.Children.Add(MakeNumberSubBlock(_loc["DockProp.CellSize"], z.GridSize,
            v => { z.GridSize = (int)Math.Clamp(v, 24, 96); Save(z); },
            asInt: true, hint: _loc["DockProp.CellSizeHint"]));
        basic.Children.Add(MakeCheckRow(_loc["DockProp.ShowName"], !z.HideAppName,
            v => { z.HideAppName = !v; Save(z); }));
        // 磁贴模式 = 全透明（与律动条同一个语义）：去掉填充/边框/背景图，只留图标。
        basic.Children.Add(MakeCheckRow(_loc["ZoneProp.TileMode"], z.TileMode,
            v => { z.TileMode = v; Save(z); }));
        basic.Children.Add(MakeCheckRow(_loc["DockProp.ClickOnce"], z.DockClickOnce,
            v => { z.DockClickOnce = v; Save(z); }));
        basic.Children.Add(MakeCornerStyleRow(z.CornerRadius > 0, rounded =>
        {
            z.CornerRadius = rounded ? (z.CornerRadius > 0 ? z.CornerRadius : 12) : 0;
            Save(z);
        }));
        // 恢复按钮（最小化到 36×36 小方块）+ 动效设置
        basic.Children.Add(MakeCheckRowWithSideBtn(_loc["ZoneProp.RestoreButton"], z.EnableRestoreButton,
            v => { z.EnableRestoreButton = v; Save(z); },
            _loc["Motion.SettingsEllipsis"], _ => OpenMotionDialog(z, () => BuildDockFields(z))));
        // 左侧开始菜单按钮（与图标区之间有一条半透明竖线）
        basic.Children.Add(MakeCheckRow(_loc["DockProp.StartButton"], z.DockStartButton,
            v => { z.DockStartButton = v; Save(z); }));
        // 最小化后悬停那颗 36×36 的恢复按钮就自动展开（快捷栏没有热键/托盘，方块是唯一入口）
        basic.Children.Add(MakeCheckRow(_loc["DockProp.HoverRestore"], z.DockHoverRestore,
            v => { z.DockHoverRestore = v; Save(z); }));
        root.Children.Add(basic);

        // 运行状态（Windows 任务栏那套：后台灰短线 / 前台蓝长线；点运行中的应用 = 切前台）
        var run = MakeSection(_loc["DockProp.Section.Run"]);
        run.Children.Add(MakeCheckRow(_loc["DockProp.RunIndicator"], z.DockRunIndicator,
            v => { z.DockRunIndicator = v; Save(z); }));
        run.Children.Add(MakeCheckRow(_loc["DockProp.RunAnim"], z.DockRunAnim,
            v => { z.DockRunAnim = v; Save(z); }));
        root.Children.Add(run);

        // 悬停动效（放大 + 相邻推让）。名称不再叫「启用放大动画」：它同时还决定
        // 悬停高光要不要亮（动效开着就不铺高光，两者叠在一起会互相打架）。
        var motion = MakeSection(_loc["DockProp.Section.Motion"]);
        var animateCb = MakeCheckRow(_loc["DockProp.Animate"], z.DockAnimate,
            v => { z.DockAnimate = v; Save(z); });
        motion.Children.Add(animateCb);
        // 放大倍数：一位小数（1.1–1.8），走小数模式，右侧显示 1.4 而不是 14。
        motion.Children.Add(MakeSliderRow(_loc["DockProp.Magnify"], 1.1, 1.8, 0.1,
            Math.Round(Math.Clamp(z.DockMagnify, 1.1, 1.8), 1),
            v => { z.DockMagnify = Math.Round(v, 1); Save(z); }, integer: false));
        motion.Children.Add(MakeSliderRow(_loc["DockProp.AnimMs"], 80, 300, 20,
            z.DockAnimMs, v => { z.DockAnimMs = (int)v; Save(z); }));
        root.Children.Add(motion);

        // 倒影
        var refl = MakeSection(_loc["DockProp.Section.Reflection"]);
        var reflCb = MakeCheckRow(_loc["DockProp.Reflection"], z.DockReflection,
            v => { z.DockReflection = v; Save(z); });
        refl.Children.Add(reflCb);
        refl.Children.Add(MakeSliderRow(_loc["DockProp.ReflectionOpacity"], 0, 100, 5,
            z.DockReflectionOpacity, v => { z.DockReflectionOpacity = v; Save(z); }));
        root.Children.Add(refl);

        // 边框与填充
        var bf = MakeSection(_loc["ZoneProp.Section.BorderFill"]);
        bf.Children.Add(MakeTextRow(_loc["ZoneProp.BorderThickness"], z.BorderThickness.ToString("0.0", CultureInfo.InvariantCulture),
            v => { if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { z.BorderThickness = d; Save(z); } }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.BorderColor"], z.BorderColor,
            v => { z.BorderColor = v; Save(z); }, () => z.BorderColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.BorderOpacity"], 0, 100, 5,
            ParsePercent(z.BorderColor, 25),
            p => { z.BorderColor = SetPercent(z.BorderColor, p, "FFFFFF"); Save(z); }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.FillColor"], z.FillColor,
            v => { z.FillColor = v; Save(z); }, () => z.FillColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.FillOpacity"], 0, 100, 5,
            ParsePercent(z.FillColor, 8),
            p => { z.FillColor = SetPercent(z.FillColor, p, "000000"); Save(z); }));
        root.Children.Add(bf);

        // 液态玻璃
        var lg = MakeSection(_loc["ZoneProp.Section.LiquidGlass"]);
        lg.Children.Add(MakeCheckRowWithSideBtn(_loc["ZoneProp.LiquidGlass"], z.EnableLiquidGlass,
            v => { z.EnableLiquidGlass = v; Save(z); },
            _loc["ZoneProp.LiquidGlassSettingsEllipsis"], _ => OpenLiquidGlassDialog(z)));
        root.Children.Add(lg);

        // 背景图片（快捷栏尺寸由内容决定，所以这里不给「按图片改窗口大小」）
        var bg = MakeSection(_loc["ZoneProp.Section.BgImage"]);
        bg.Children.Add(MakeBgImageRow("", new BgImageBinding
        {
            GetPath = () => z.BackgroundImagePath,
            SetPath = v => z.BackgroundImagePath = v ?? "",
            GetOpacity = () => z.BackgroundImageOpacity,
            SetOpacity = v => z.BackgroundImageOpacity = v,
            GetZoom = () => z.BgImageZoom,
            SetZoom = v => z.BgImageZoom = v,
            GetOffsetX = () => z.BgImageOffsetX,
            SetOffsetX = v => z.BgImageOffsetX = v,
            GetOffsetY = () => z.BgImageOffsetY,
            SetOffsetY = v => z.BgImageOffsetY = v,
            GetWidth = () => z.Width, GetHeight = () => z.Height,
            CropShape = "Rectangle",
            TitleBarHeight = 0,
            TitleBarInnerDividerHeights = Array.Empty<double>(),
            OnSave = () => Save(z),
            SetZoneSize = (w, h) => { },   // 快捷栏尺寸由内容算，忽略
        }));
        root.Children.Add(bg);

        // 主体内容（图标名字悬停才出来，但图标颜色跟着「按钮颜色/内容颜色」走）
        root.Children.Add(BuildBodyContentSection(
            () => z.TextColor, v => z.TextColor = v, () => Save(z)));

        SetFieldRoot(root);
    }

    void BuildZoneFields(Zone z)
    {
        _tileGated.Clear();
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };

        // 开关区
        var switches = MakeSection(_loc["ZoneProp.Section.Switches"]);
        // 磁贴模式开关：开启时若 HideAppName 仍为默认值 false，自动勾选；取消时默认同步关掉。
        var tileModeCb = MakeCheckRow(_loc["ZoneProp.TileMode"], z.TileMode,
            v =>
            {
                z.TileMode = v;
                if (v && !z.HideAppName) z.HideAppName = true;
                else if (!v && z.HideAppName) z.HideAppName = false;
                Rebuild(z);
                Save(z);
            });
        switches.Children.Add(MakeRowWithHint(tileModeCb, _loc["ZoneProp.TileModeDragHint"]));
        // 隐藏应用名 — 始终可用；磁贴模式下默认勾选（首次切换时自动开启）。
        var hideNameCb = MakeCheckRow(_loc["ZoneProp.HideAppName"], z.HideAppName,
            v => { z.HideAppName = v; Save(z); });
        switches.Children.Add(hideNameCb);
        // 自定义图标 — TileMode=false 或 Items.Count>1 时锁定（灰显 0.4 + 禁用）。
        // 行内右侧小字说明启用条件（Brush.Text.Tertiary 主题自适应，随字段树重建刷新）。
        var customIconCb = MakeCheckRow(_loc["ZoneProp.CustomIcon"], z.CustomIcon,
            v => { z.CustomIcon = v; Save(z); });
        switches.Children.Add(MakeRowWithHint(customIconCb, _loc["ZoneProp.CustomIconInlineHint"]));
        // 保存引用 + 记录图标数，供 ZonesChanged 实时同步门控（增删图标时联动）。
        _customIconCb = customIconCb;
        _lastZoneItemCount = z.Items.Count;
        ApplyCustomIconGating(z);
        var hoverRow = MakeCheckRowWithSideBtn(_loc["ZoneProp.RestoreButton"], z.EnableRestoreButton,
            v => { z.EnableRestoreButton = v; Save(z); },
            _loc["Motion.SettingsEllipsis"], _ => OpenMotionDialog(z, () => BuildZoneFields(z)));
        switches.Children.Add(hoverRow);
        // ponytail: hover-to-expand sub-toggle. Hidden when EnableRestoreButton
        // is off would be a bigger UX change; we just leave it always editable.
        // When EnableRestoreButton=false, EnableRestoreButton's own gate hides
        // the RestoreButton so the toggle has no observable effect — the user
        // can flip it ahead of time without anything bad happening.
        switches.Children.Add(MakeCheckRow(_loc["Motion.HoverAutoExpand"], z.HoverAutoExpand,
            v => { z.HoverAutoExpand = v; Save(z); }));
        switches.Children.Add(MakeCornerStyleRow(z.CornerRadius > 0, rounded =>
        {
            z.CornerRadius = rounded ? (z.CornerRadius > 0 ? z.CornerRadius : 8) : 0;
            Save(z);
        }));
        root.Children.Add(switches);

        // 基本
        var basic = MakeSection(_loc["ZoneProp.Section.Basic"]);
        basic.Children.Add(MakeNameRow(_loc["ZoneProp.Name"], z.Name,
            v => { z.Name = v ?? ""; Save(z); }));
        basic.Children.Add(MakeColorRow(_loc["ZoneProp.NameColor"], z.TitleTextColor,
            v => { z.TitleTextColor = v; Save(z); }));
        basic.Children.Add(MakeIconRow(_loc["ZoneProp.Icon"], z.IconChar,
            v => { z.IconChar = v; Save(z); }, Helpers.IconGlyph.Zones));
        basic.Children.Add(MakeColorRow(_loc["ZoneProp.IconColor"],
            string.IsNullOrEmpty(z.IconColor) ? "#FFFFFF" : z.IconColor,
            v => { z.IconColor = v; Save(z); }));

        var sizeGrid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        sizeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sizeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        sizeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var widthGrid = MakeNumberSubBlock(_loc["ZoneProp.Width"], z.Width, v => { z.Width = v; Save(z); });
        Grid.SetColumn(widthGrid, 0);
        sizeGrid.Children.Add(widthGrid);
        var heightGrid = MakeNumberSubBlock(_loc["ZoneProp.Height"], z.Height, v => { z.Height = v; Save(z); });
        Grid.SetColumn(heightGrid, 2);
        sizeGrid.Children.Add(heightGrid);
        var widthBox = (TextBox)widthGrid.Children[1];
        var heightBox = (TextBox)heightGrid.Children[1];
        basic.Children.Add(sizeGrid);

        var gridGrid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        gridGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        gridGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        gridGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var gridBlock = MakeNumberSubBlock(_loc["ZoneProp.GridSize"], z.GridSize,
            v => { z.GridSize = (int)v; Save(z); }, asInt: true, hint: _loc["ZoneProp.GridSizeHint"]);
        Grid.SetColumn(gridBlock, 0);
        gridGrid.Children.Add(gridBlock);
        var snapStack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 18, 0, 4) };
        snapStack.Children.Add(MakeCheckRow(_loc["ZoneProp.SnapToGrid"], z.SnapToGrid,
            v => { z.SnapToGrid = v; Save(z); }));
        snapStack.Children.Add(MakeCheckRow(_loc["ZoneProp.AutoArrange"], z.AutoArrange,
            v => { z.AutoArrange = v; Save(z); }));
        Grid.SetColumn(snapStack, 2);
        gridGrid.Children.Add(snapStack);
        basic.Children.Add(gridGrid);

        root.Children.Add(basic);

        // 标题栏
        var tb = MakeSection(_loc["ZoneProp.Section.TitleBar"]);
        bool isMergedMaster = z.MergedGroupMembership.SubZoneIds.Count > 0;
        tb.Children.Add(MakeCheckRow(_loc["ZoneProp.TitleBarFillIndependent"],
            isMergedMaster ? z.MergedGroupStyle.TitleBarFillIndependent : z.TitleBarFillIndependent,
            v =>
            {
                if (isMergedMaster)
                {
                    z.MergedGroupStyle.TitleBarFillIndependent = v;
                    z.TitleBarFillIndependent = v;
                }
                else
                {
                    z.TitleBarFillIndependent = v;
                }
                Save(z);
            }));
        tb.Children.Add(MakeColorRow(_loc["ZoneProp.TitleBarColor"], z.TitleBarFillColor,
            v => { z.TitleBarFillColor = v; Save(z); }));
        tb.Children.Add(MakeSliderRow(_loc["ZoneProp.TitleBarOpacity"], 0, 100, 5,
            z.TitleBarOpacity,
            v => { z.TitleBarOpacity = v; Save(z); }));
        tb.Children.Add(MakeColorRow(_loc["ZoneProp.ButtonColor"], z.ButtonColor,
            v => { z.ButtonColor = v; Save(z); }));
        tb.Children.Add(MakeSliderRow(_loc["ZoneProp.ButtonOpacity"], 5, 100, 5,
            z.ControlOpacity,
            v => { z.ControlOpacity = v; Save(z); }));
        root.Children.Add(tb);
        _tileGated.Add(tb); // 磁贴模式 = 无标题栏 → 整组禁用

        // 边框与填充
        var bf = MakeSection(_loc["ZoneProp.Section.BorderFill"]);
        bf.Children.Add(MakeTextRow(_loc["ZoneProp.BorderThickness"], z.BorderThickness.ToString("0.0", CultureInfo.InvariantCulture),
            v => { if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { z.BorderThickness = d; Save(z); } }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.BorderColor"], z.BorderColor,
            v => { z.BorderColor = v; Save(z); }, () => z.BorderColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.BorderOpacity"], 0, 100, 5,
            ParsePercent(z.BorderColor, 25),
            p => { z.BorderColor = SetPercent(z.BorderColor, p, "FFFFFF"); Save(z); }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.FillColor"], z.FillColor,
            v => { z.FillColor = v; Save(z); }, () => z.FillColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.FillOpacity"], 0, 100, 5,
            ParsePercent(z.FillColor, 8),
            p => { z.FillColor = SetPercent(z.FillColor, p, "000000"); Save(z); }));
        root.Children.Add(bf);

        // 液态玻璃
        var lg = MakeSection(_loc["ZoneProp.Section.LiquidGlass"]);
        var lgRow = MakeCheckRowWithSideBtn(_loc["ZoneProp.LiquidGlass"], z.EnableLiquidGlass,
            v => { z.EnableLiquidGlass = v; Save(z); },
            _loc["ZoneProp.LiquidGlassSettingsEllipsis"], _ => OpenLiquidGlassDialog(z));
        lg.Children.Add(lgRow);
        root.Children.Add(lg);

        // 背景图片
        var bg = MakeSection(_loc["ZoneProp.Section.BgImage"]);
        bg.Children.Add(MakeBgImageRow("", new BgImageBinding
        {
            GetPath = () => z.BackgroundImagePath,
            SetPath = v => z.BackgroundImagePath = v ?? "",
            GetOpacity = () => z.BackgroundImageOpacity,
            SetOpacity = v => z.BackgroundImageOpacity = v,
            GetZoom = () => z.BgImageZoom,
            SetZoom = v => z.BgImageZoom = v,
            GetOffsetX = () => z.BgImageOffsetX,
            SetOffsetX = v => z.BgImageOffsetX = v,
            GetOffsetY = () => z.BgImageOffsetY,
            SetOffsetY = v => z.BgImageOffsetY = v,
            GetWidth = () => z.Width, GetHeight = () => z.Height,
            CropShape = "Rectangle",
            // 文件夹映射头部行(26px)也算进标题栏：分界线 + 内部 24px 分界。
            TitleBarHeight = z.TileMode ? 0 : 24 + (z.FolderMappingEnabled ? 26 : 0),
            TitleBarInnerDividerHeights = !z.TileMode && z.FolderMappingEnabled ? new[] { 24.0 } : Array.Empty<double>(),
            OnSave = () => Save(z),
            SetZoneSize = (w, h) =>
            {
                z.Width = w; z.Height = h; Save(z);
                widthBox.Text = w.ToString("0.##", CultureInfo.InvariantCulture);
                heightBox.Text = h.ToString("0.##", CultureInfo.InvariantCulture);
            },
        }));
        root.Children.Add(bg);

        // 主体内容 — 替代原「主体内容颜色自适应」的固定色 + 透明度。
        root.Children.Add(BuildBodyContentSection(
            () => z.TextColor, v => z.TextColor = v, () => Save(z)));

        // 文件夹映射 — 样式设置界面的最后一项。
        var fm = MakeSection(_loc["ZoneProp.Section.FolderMapping"]);
        AddFolderMappingSection(fm,
            () => z.FolderMappingEnabled, v => z.FolderMappingEnabled = v,
            () => z.FolderMappingPath, v => z.FolderMappingPath = v ?? "",
            () => { CaptureFolderMappingState(); Save(z); });
        root.Children.Add(fm);

        // 自动整理 — 样式设置界面最后一项（MergedGroup 不支持）。
        root.Children.Add(BuildAutoOrganizeSection(z));

        SetFieldRoot(root);
        ApplyTileGating(z.TileMode);
    }

    // ── Auto-organize section（仅 Zone 类型）──

    /// <summary>自动整理 section：扩展名 / 文件名要素两行独立开关 + 监听路径 + 手动扫描。</summary>
    FrameworkElement BuildAutoOrganizeSection(Zone z)
    {
        var sec = MakeSection(_loc["ZoneProp.Section.AutoOrganize"]);

        // 外层总开关：勾选 = 启用监听，取消 = 暂停监听但保留规则，方便下次快速开启
        sec.Children.Add(MakeCheckRow(
            _loc["ZoneProp.AutoOrganize.WatchingEnabled"],
            z.AutoOrganizeWatching,
            v =>
            {
                z.AutoOrganizeWatching = v;
                AutoOrganizeService.Instance.AttachZone(z);
                Save(z);
            }));

        // 扩展名子开关：取消 = 保留扩展名列表但不参与匹配
        sec.Children.Add(MakeCheckRow(
            _loc["ZoneProp.AutoOrganize.ExtensionEnabled"],
            z.AutoOrganizeExtEnabled,
            v =>
            {
                z.AutoOrganizeExtEnabled = v;
                AutoOrganizeService.Instance.AttachZone(z);
                Save(z);
            }));

        sec.Children.Add(MakeAutoOrganizeExtChipRow(z));

        // 文件名要素子开关：取消 = 保留要素列表但不参与匹配
        sec.Children.Add(MakeCheckRow(
            _loc["ZoneProp.AutoOrganize.NameEnabled"],
            z.AutoOrganizeNameEnabled,
            v =>
            {
                z.AutoOrganizeNameEnabled = v;
                AutoOrganizeService.Instance.AttachZone(z);
                Save(z);
            }));

        sec.Children.Add(MakeNameTokenChipRow(z));
        sec.Children.Add(MakeAutoOrganizePathRow(z));
        sec.Children.Add(MakeScanExistingButton(z));

        // 底部说明：解释「启用监听」后的自动加入行为（Brush.Text.Tertiary 主题自适应小字）。
        sec.Children.Add(new TextBlock
        {
            Text = _loc["ZoneProp.AutoOrganize.WatchHint"],
            FontSize = 10,
            Foreground = (Brush)FindResource("Brush.Text.Tertiary"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        });

        return sec;
    }

    FrameworkElement MakeAutoOrganizeExtChipRow(Zone z)
    {
        var dock = new DockPanel { Margin = new Thickness(0, 4, 0, 4), LastChildFill = true };

        var add = MakeAddButton(
            _loc["ZoneProp.AutoOrganize.Picker.AddCustom"],
            () => OpenPicker(z, AutoOrganizePickerKind.Extension));
        DockPanel.SetDock(add, Dock.Right);
        dock.Children.Add(add);

        var label = new TextBlock
        {
            Text = _loc["ZoneProp.AutoOrganize.ExtensionLabel"] + ":",
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        DockPanel.SetDock(label, Dock.Left);
        dock.Children.Add(label);

        var preview = new TextBlock
        {
            Text = z.AutoOrganizeExtensions.Count == 0
                ? "—"
                : string.Join("  ", z.AutoOrganizeExtensions.Take(8).Select(e => $"[{e}]")),
            Foreground = (Brush)FindResource("Brush.Text.Primary"),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        dock.Children.Add(preview);
        return dock;
    }

    void OpenPicker(Zone z, AutoOrganizePickerKind kind)
    {
        var owner = CachedOwner ?? Window.GetWindow(this);
        var w = new AutoOrganizePickerWindow(z, kind) { Owner = owner };
        if (w.ShowDialog() == true)
        {
            // 添加了规则后自动勾选对应子开关 + 总开关
            if (kind == AutoOrganizePickerKind.Extension)
            {
                if (z.AutoOrganizeExtensions.Count > 0 && !z.AutoOrganizeExtEnabled)
                    z.AutoOrganizeExtEnabled = true;
            }
            else
            {
                if (z.AutoOrganizeNameTokens.Count > 0 && !z.AutoOrganizeNameEnabled)
                    z.AutoOrganizeNameEnabled = true;
            }
            if (z.AutoOrganizeEnabled && !z.AutoOrganizeWatching)
                z.AutoOrganizeWatching = true;
            AutoOrganizeService.Instance.AttachZone(z);
            Rebuild(z);
            Save(z);
        }
    }

    FrameworkElement MakeNameTokenChipRow(Zone z)
    {
        var dock = new DockPanel { Margin = new Thickness(0, 4, 0, 4), LastChildFill = true };

        var add = MakeAddButton(
            _loc["ZoneProp.AutoOrganize.Picker.AddToken"],
            () => OpenPicker(z, AutoOrganizePickerKind.Token));
        DockPanel.SetDock(add, Dock.Right);
        dock.Children.Add(add);

        var label = new TextBlock
        {
            Text = _loc["ZoneProp.AutoOrganize.NameLabel"] + ":",
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        DockPanel.SetDock(label, Dock.Left);
        dock.Children.Add(label);

        var preview = new TextBlock
        {
            Text = z.AutoOrganizeNameTokens.Count == 0
                ? "—"
                : string.Join("  ", z.AutoOrganizeNameTokens.Take(8).Select(t => $"[{t}]")),
            Foreground = (Brush)FindResource("Brush.Text.Primary"),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        dock.Children.Add(preview);
        return dock;
    }

    FrameworkElement MakeAutoOrganizePathRow(Zone z)
    {
        var dock = new DockPanel { Margin = new Thickness(0, 4, 0, 4), LastChildFill = true };

        var browse = MakePanelButton(
            _loc["ZoneProp.AutoOrganize.ChoosePath"],
            (_, _) => PickAutoOrganizePath(z),
            minWidth: 80);
        browse.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(browse, Dock.Right);
        dock.Children.Add(browse);

        var label = new TextBlock
        {
            Text = _loc["ZoneProp.AutoOrganize.WatchPath"] + ":",
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        DockPanel.SetDock(label, Dock.Left);
        dock.Children.Add(label);

        var pathBox = new TextBox
        {
            Text = z.AutoOrganizeWatchPath,
            FontSize = 11,
            Padding = new Thickness(4, 2, 4, 2),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = _loc["ZoneProp.AutoOrganize.WatchPathPlaceholder"],
        };
        pathBox.LostFocus += (_, _) =>
        {
            var raw = (pathBox.Text ?? "").Trim();
            if (raw == z.AutoOrganizeWatchPath) return;
            z.AutoOrganizeWatchPath = raw;
            // 手动输入路径且已有规则时，自动勾选监听开关
            if (z.AutoOrganizeEnabled && !z.AutoOrganizeWatching)
                z.AutoOrganizeWatching = true;
            AutoOrganizeService.Instance.AttachZone(z);
            Save(z);
        };
        pathBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) Keyboard.ClearFocus(); };
        dock.Children.Add(pathBox);
        return dock;
    }

    void PickAutoOrganizePath(Zone z)
    {
        var owner = CachedOwner ?? Window.GetWindow(this);
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = _loc["ZoneProp.AutoOrganize.ChoosePath"],
            Multiselect = false,
            InitialDirectory = string.IsNullOrEmpty(z.AutoOrganizeWatchPath)
                ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
                : z.AutoOrganizeWatchPath,
        };
        bool? ok;
        try { ok = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog(); }
        catch { ok = null; }
        if (ok == true && !string.IsNullOrEmpty(dlg.FolderName))
        {
            z.AutoOrganizeWatchPath = dlg.FolderName;
            // 选好路径且已有规则时，自动勾选监听开关
            if (z.AutoOrganizeEnabled && !z.AutoOrganizeWatching)
                z.AutoOrganizeWatching = true;
            AutoOrganizeService.Instance.AttachZone(z);
            Rebuild(z);
            Save(z);
        }
    }

    FrameworkElement MakeScanExistingButton(Zone z)
    {
        bool enabled = !string.IsNullOrWhiteSpace(z.AutoOrganizeWatchPath)
            && (z.AutoOrganizeExtensions.Count > 0 || z.AutoOrganizeNameTokens.Count > 0);
        var btn = MakePanelButton(_loc["ZoneProp.AutoOrganize.ScanExisting"], null, minWidth: 120);
        btn.Margin = new Thickness(0, 8, 0, 0);
        btn.HorizontalAlignment = HorizontalAlignment.Left;
        btn.IsEnabled = enabled;
        btn.Click += async (_, _) =>
        {
            btn.IsEnabled = false;
            int n = await AutoOrganizeService.Instance.ScanExistingAsync(z);
            btn.IsEnabled = true;
            var msg = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                _loc["ZoneProp.AutoOrganize.ScanDone"], n);
            if (App.Notify != null)
                App.Notify(_loc["ZoneProp.Section.AutoOrganize"], msg);
            else
                MessageBox.Show(msg, "Auto-organize", MessageBoxButton.OK, MessageBoxImage.Information);
            Rebuild(z);
        };
        return btn;
    }

    Button MakePanelButton(string content, RoutedEventHandler? onClick, double? minWidth = null)
    {
        var btn = new Button
        {
            Content = content,
            Background = (Brush)FindResource("Brush.Bg.Input"),
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            BorderBrush = (Brush)FindResource("Brush.Border.Subtle"),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            FontSize = 11,
            Padding = new Thickness(10, 4, 10, 4),
        };
        if (minWidth.HasValue) btn.MinWidth = minWidth.Value;
        if (onClick != null) btn.Click += onClick;
        return btn;
    }

    Button MakeAddButton(string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Content = "+",
            Width = 28,
            Height = 28,
            FontSize = 16,
            Padding = new Thickness(0),
            Background = (Brush)FindResource("Brush.Bg.Input"),
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            BorderBrush = (Brush)FindResource("Brush.Border.Subtle"),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            VerticalAlignment = VerticalAlignment.Center,
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    // ── Field tree for merged groups ──
    //
    // ponytail 2026-08-26: 组合分区字段分类.txt spec. Same section structure and
    // builders as the Zone editor. Group-level style reads/writes the master's
    // MergedGroupStyle + MergedGroupMembership; window-level behavior (motion,
    // liquid glass, size, grid) reads/writes the master zone itself.
    // 统一填充/保留原有填充 is the sliding-highlight Segmented pill; 保留原有填充
    // keeps the BODY fill original — the title bar (both layers), border and corners
    // stay unified from MergedGroupStyle — while 填充 / 液态玻璃 / 背景图片 all fade
    // out + disable when 保留原有填充 is selected.

    readonly List<FrameworkElement> _unifiedGated = new();
    // ponytail 2026-08-26: SubFolder 专用填充门控 — FillFollowsZone=true 时
    // FillColorOverride / FillOpacityOverride 行灰显。镜像 _unifiedGated 形状,
    // 共享同一组动效/灰显参数。
    readonly List<FrameworkElement> _fillGated = new();

    void BuildMergedGroupFields(Zone z)
    {
        var gs = z.MergedGroupStyle;
        var gm = z.MergedGroupMembership;
        void SaveGroup() => Save(Target!);

        _unifiedGated.Clear();
        _tileGated.Clear();
        CheckBox? titleBarIndependentCb = null;
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };

        // 开关区
        var switches = MakeSection(_loc["ZoneProp.Section.Switches"]);
        switches.Children.Add(MakeCheckRow(_loc["ZoneProp.TileMode"], gs.TileMode,
            v =>
            {
                gs.TileMode = v;
                z.TileMode = v;
                SaveGroup();
                ApplyTileGating(v); // 磁贴模式 = 无标题栏 → 标题栏分类实时禁用
            }));
        switches.Children.Add(MakeCheckRow(_loc["ZoneProp.RestoreButton"], z.EnableRestoreButton,
            v => { z.EnableRestoreButton = v; SaveGroup(); }));
        switches.Children.Add(MakeCheckRowWithSideBtn(_loc["Motion.HoverAutoExpand"], z.HoverAutoExpand,
            v => { z.HoverAutoExpand = v; SaveGroup(); },
            _loc["Motion.SettingsEllipsis"], _ => OpenMotionDialog(z, () => BuildMergedGroupFields(z))));
        switches.Children.Add(MakeRowWithHint(
            MakeUnifiedFillRow(gs.UseUnifiedFill, v =>
            {
                gs.UseUnifiedFill = v;
                // 保留原有填充 → 自动开启「标题栏填充单独设置」：两层标题栏的填充
                // 颜色独立于各子分区自己的主体填充，避免统一标题栏盖在保留的原填充上。
                if (!v)
                {
                    gs.TitleBarFillIndependent = true;
                    z.TitleBarFillIndependent = true;
                    if (titleBarIndependentCb != null)
                        titleBarIndependentCb.IsChecked = true; // 触发 onChange 幂等写入并 SaveGroup
                }
                SaveGroup();
                SetUnifiedGating(v, animate: true);
            }),
            _loc["MergedGroupProp.KeepOriginalFillHint"]));
        var cornerRow = MakeCornerStyleRow(gs.CornerRadius > 0, rounded =>
        {
            gs.CornerRadius = rounded ? (gs.CornerRadius > 0 ? gs.CornerRadius : 8) : 0;
            z.CornerRadius = gs.CornerRadius;
            SaveGroup();
        });
        switches.Children.Add(cornerRow);
        root.Children.Add(switches);

        // 基本
        var basic = MakeSection(_loc["ZoneProp.Section.Basic"]);
        basic.Children.Add(MakeNameRow(_loc["MergedGroupProp.Name"], gm.DisplayName,
            v => { gm.DisplayName = v ?? ""; SaveGroup(); }));
        basic.Children.Add(MakeColorRow(_loc["MergedGroupProp.NameColor"], gs.TitleTextColor,
            v => { gs.TitleTextColor = v; SaveGroup(); }));
        basic.Children.Add(MakeIconRow(_loc["MergedGroupProp.Icon"], gm.Icon,
            v => { gm.Icon = v; SaveGroup(); }, Helpers.IconGlyph.Merged));
        basic.Children.Add(MakeColorRow(_loc["MergedGroupProp.IconColor"],
            string.IsNullOrEmpty(gs.IconColor) ? "#FFFFFF" : gs.IconColor,
            v => { gs.IconColor = v; SaveGroup(); }));

        var sizeGrid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        sizeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sizeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        sizeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var widthGrid = MakeNumberSubBlock(_loc["ZoneProp.Width"], z.Width, v => { z.Width = v; SaveGroup(); });
        Grid.SetColumn(widthGrid, 0);
        sizeGrid.Children.Add(widthGrid);
        var heightGrid = MakeNumberSubBlock(_loc["ZoneProp.Height"], z.Height, v => { z.Height = v; SaveGroup(); });
        Grid.SetColumn(heightGrid, 2);
        sizeGrid.Children.Add(heightGrid);
        var widthBox = (TextBox)widthGrid.Children[1];
        var heightBox = (TextBox)heightGrid.Children[1];
        basic.Children.Add(sizeGrid);

        var gridGrid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        gridGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        gridGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        gridGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var gridBlock = MakeNumberSubBlock(_loc["ZoneProp.GridSize"], z.GridSize,
            v => { z.GridSize = (int)v; SaveGroup(); }, asInt: true, hint: _loc["ZoneProp.GridSizeHint"]);
        Grid.SetColumn(gridBlock, 0);
        gridGrid.Children.Add(gridBlock);
        var snapStack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 18, 0, 4) };
        snapStack.Children.Add(MakeCheckRow(_loc["ZoneProp.SnapToGrid"], z.SnapToGrid,
            v => { z.SnapToGrid = v; SaveGroup(); }));
        Grid.SetColumn(snapStack, 2);
        gridGrid.Children.Add(snapStack);
        basic.Children.Add(gridGrid);
        root.Children.Add(basic);

        // 标题栏 — 统一(两种模式都生效，因为保留原有填充只保留主体填充)。
        // 独立标题栏填充同样作用于两层标题栏（最上方 24px + 子分区标签栏 24px）。
        var tb = MakeSection(_loc["ZoneProp.Section.TitleBar"]);
        titleBarIndependentCb = MakeCheckRow(_loc["ZoneProp.TitleBarFillIndependent"],
            gs.TitleBarFillIndependent,
            v => { gs.TitleBarFillIndependent = v; z.TitleBarFillIndependent = v; SaveGroup(); });
        tb.Children.Add(titleBarIndependentCb);
        tb.Children.Add(MakeColorRow(_loc["ZoneProp.TitleBarColor"], gs.TitleBarFillColor,
            v => { gs.TitleBarFillColor = v; SaveGroup(); }, () => gs.TitleBarFillColor));
        tb.Children.Add(MakeSliderRow(_loc["ZoneProp.TitleBarOpacity"], 0, 100, 5,
            ParsePercent(gs.TitleBarFillColor, 6),
            p => { gs.TitleBarFillColor = SetPercent(gs.TitleBarFillColor, p, "FFFFFF"); SaveGroup(); }));
        tb.Children.Add(MakeColorRow(_loc["ZoneProp.ButtonColor"], gs.ButtonColor,
            v => { gs.ButtonColor = v; SaveGroup(); }));
        tb.Children.Add(MakeSliderRow(_loc["ZoneProp.ButtonOpacity"], 5, 100, 5,
            gs.ControlOpacity,
            v => { gs.ControlOpacity = v; SaveGroup(); }));
        root.Children.Add(tb);
        _tileGated.Add(tb); // 磁贴模式 = 无标题栏 → 整组禁用

        // 边框与填充 — 边框统一(两种模式都生效)；只有「填充」行在保留原有填充时
        // 失效(主体填充改回各子分区自己的填充)。
        var bf = MakeSection(_loc["ZoneProp.Section.BorderFill"]);
        bf.Children.Add(MakeTextRow(_loc["ZoneProp.BorderThickness"], gs.BorderThickness.ToString("0.0", CultureInfo.InvariantCulture),
            v => { if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { gs.BorderThickness = d; SaveGroup(); } }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.BorderColor"], gs.BorderColor,
            v => { gs.BorderColor = v; SaveGroup(); }, () => gs.BorderColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.BorderOpacity"], 0, 100, 5,
            ParsePercent(gs.BorderColor, 25),
            p => { gs.BorderColor = SetPercent(gs.BorderColor, p, "FFFFFF"); SaveGroup(); }));
        var fillColorRow = MakeColorRow(_loc["ZoneProp.FillColor"], gs.FillColor,
            v => { gs.FillColor = v; SaveGroup(); }, () => gs.FillColor);
        bf.Children.Add(fillColorRow);
        var fillOpacityRow = MakeSliderRow(_loc["ZoneProp.FillOpacity"], 0, 100, 5,
            ParsePercent(gs.FillColor, 8),
            p => { gs.FillColor = SetPercent(gs.FillColor, p, "000000"); SaveGroup(); });
        bf.Children.Add(fillOpacityRow);
        _unifiedGated.Add(fillColorRow);
        _unifiedGated.Add(fillOpacityRow);
        root.Children.Add(bf);

        // 液态玻璃 — window-level, edits the master's own glass (per-window effect).
        // 保留原有填充时禁用：玻璃属于统一填充表现的一部分。
        var lg = MakeSection(_loc["ZoneProp.Section.LiquidGlass"]);
        var lgRow = MakeCheckRowWithSideBtn(_loc["ZoneProp.LiquidGlass"], z.EnableLiquidGlass,
            v => { z.EnableLiquidGlass = v; SaveGroup(); },
            _loc["ZoneProp.LiquidGlassSettingsEllipsis"], _ => OpenLiquidGlassDialog(z));
        lg.Children.Add(lgRow);
        _unifiedGated.Add(lgRow);
        root.Children.Add(lg);

        // 背景图片 — group-level BgImage (统一填充专属；保留原有填充时禁用整行)。
        var bg = MakeSection(_loc["ZoneProp.Section.BgImage"]);
        var bgRow = MakeBgImageRow("", new BgImageBinding
        {
            GetPath = () => gs.BackgroundImagePath,
            SetPath = v => gs.BackgroundImagePath = v ?? "",
            GetOpacity = () => gs.BackgroundImageOpacity,
            SetOpacity = v => gs.BackgroundImageOpacity = v,
            GetZoom = () => gs.BgImageZoom,
            SetZoom = v => gs.BgImageZoom = v,
            GetOffsetX = () => gs.BgImageOffsetX,
            SetOffsetX = v => gs.BgImageOffsetX = v,
            GetOffsetY = () => gs.BgImageOffsetY,
            SetOffsetY = v => gs.BgImageOffsetY = v,
            GetWidth = () => z.Width, GetHeight = () => z.Height,
            CropShape = "Rectangle",
            // 组合分区两层标题栏(24+24) + 文件夹映射头部行(26px)：内部分界线 24/48。
            TitleBarHeight = gs.TileMode ? 0 : 48 + (gs.FolderMappingEnabled ? 26 : 0),
            TitleBarInnerDividerHeights = gs.TileMode
                ? Array.Empty<double>()
                : gs.FolderMappingEnabled ? new[] { 24.0, 48.0 } : new[] { 24.0 },
            OnSave = SaveGroup,
            SetZoneSize = (w, h) =>
            {
                z.Width = w; z.Height = h; SaveGroup();
                widthBox.Text = w.ToString("0.##", CultureInfo.InvariantCulture);
                heightBox.Text = h.ToString("0.##", CultureInfo.InvariantCulture);
            },
        });
        bg.Children.Add(bgRow);
        _unifiedGated.Add(bgRow);
        root.Children.Add(bg);

        // 主体内容 — 保留原有填充时禁用（主体填充回到各子分区自己的填充，统一内容色无意义）。
        root.Children.Add(BuildBodyContentSection(
            () => gs.TextColor, v => { gs.TextColor = v; SaveGroup(); }, SaveGroup, _unifiedGated));

        // 组合分区编辑器不再提供文件夹映射（用户 2026-08-2x：功能与选项一并移除）。
        // 组级映射仍保留在分区窗口层（MergedGroupStyle 字段不动，窗口头部行照常工作）。

        SetFieldRoot(root);
        SetUnifiedGating(gs.UseUnifiedFill, animate: false);
        ApplyTileGating(gs.TileMode);
    }

    // ── Field tree for SubFolder zone items ──
    //
    // ponytail 2026-08-26: Task 7 — SubFolder 专属字段编辑器。镜像 BuildZoneFields
    // 形状但只暴露 SubFolder 专属 14 字段 + Name,分 5 组:
    //   A 基础:Name / IconSizeAutoGrow / CornerRounded
    //   B 动效:HoverAutoExpand 开关 + 右侧"…"按钮打开二级窗口 MotionSettingsDialog
    //          (动画类型/速度在二级窗口里,同分区)
    //   C 布局:GridSize / SnapToGrid / AutoArrange
    //   D 外观:FillFollowsZone (级联门控) + FillColorOverride + FillOpacityOverride
    //          + EnableLiquidGlass + BackgroundImagePath
    //   预设:入口统一走底部按钮栏的"加载预设/保存预设"(预设卡在 LoadPresetDialog
    //         二级界面里,参考分区卡片含名称/日期信息栏)。
    // 预览走 Save(sub) → Preview?.Invoke(sub);Apply 时才 Commit → Persist 落盘,
    // host dispatcher 已有 ZoneItem 分支(_zoneManager.UpdateZone(parent))。

    void BuildSubfolderFields(ZoneItem sub)
    {
        _fillGated.Clear();
        _tileGated.Clear(); // SubFolder 无磁贴模式 — 清掉上一目标的标题栏引用
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };

        // A: 基础
        var basic = MakeSection(_loc["SubfolderProp.Section.Basic"]);
        basic.Children.Add(MakeNameRow(_loc["SubfolderProp.Name"], sub.Name,
            v => { sub.Name = v ?? ""; Save(sub); }));
        // ponytail: 图标锁死 1×1(用户取消尺寸自适应),不再暴露 IconSizeAutoGrow 开关。
        basic.Children.Add(MakeCornerStyleRow(sub.CornerRounded, rounded =>
        {
            sub.CornerRounded = rounded;
            Save(sub);
        }));
        root.Children.Add(basic);

        // B: 动效 — 参考分区的做法:动效类型/速度收敛到二级窗口 MotionSettingsDialog,
        // 行内只留"鼠标悬停自动展开"开关 + 右侧"…"按钮打开二级窗口。
        var motion = MakeSection(_loc["SubfolderProp.Section.Motion"]);
        motion.Children.Add(MakeCheckRowWithSideBtn(_loc["Motion.HoverAutoExpand"], sub.HoverAutoExpand,
            v => { sub.HoverAutoExpand = v; Save(sub); },
            _loc["Motion.SettingsEllipsis"], _ => OpenSubfolderMotionDialog(sub)));
        root.Children.Add(motion);

        // C: 布局 — 镜像 BuildZoneFields 的 GridSize + SnapToGrid/AutoArrange 二列布局。
        var layout = MakeSection(_loc["SubfolderProp.Section.Layout"]);
        var layoutGrid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var gridBlock = MakeNumberSubBlock(_loc["SubfolderProp.GridSize"], sub.GridSize,
            v => { sub.GridSize = (int)v; Save(sub); }, asInt: true, hint: _loc["ZoneProp.GridSizeHint"]);
        Grid.SetColumn(gridBlock, 0);
        layoutGrid.Children.Add(gridBlock);
        var snapStack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 18, 0, 4) };
        snapStack.Children.Add(MakeCheckRow(_loc["SubfolderProp.SnapToGrid"], sub.SnapToGrid,
            v => { sub.SnapToGrid = v; Save(sub); }));
        snapStack.Children.Add(MakeCheckRow(_loc["SubfolderProp.AutoArrange"], sub.AutoArrange,
            v => { sub.AutoArrange = v; Save(sub); }));
        Grid.SetColumn(snapStack, 2);
        layoutGrid.Children.Add(snapStack);
        layout.Children.Add(layoutGrid);
        root.Children.Add(layout);

        // D: 外观 — FillFollowsZone 控制 FillColor/FillOpacityOverride 行门控。
        var appearance = MakeSection(_loc["SubfolderProp.Section.Appearance"]);
        appearance.Children.Add(MakeCheckRow(_loc["SubfolderProp.FillFollowsZone"], sub.FillFollowsZone,
            v =>
            {
                sub.FillFollowsZone = v;
                // ponytail: 首次开启 override 时 FillOpacityOverride 还是 -1 (跟随),
                // 给个 100% 默认值,避免滑块停在 0 让 SubFolder 透明不可见。
                if (!v && sub.FillOpacityOverride < 0) sub.FillOpacityOverride = 100;
                Save(sub);
                SetFillGating(v, animate: true);
            }));
        var fillColorRow = MakeColorRow(_loc["SubfolderProp.FillColor"],
            string.IsNullOrEmpty(sub.FillColorOverride) ? "#08000000" : sub.FillColorOverride,
            v => { sub.FillColorOverride = v; Save(sub); });
        appearance.Children.Add(fillColorRow);
        _fillGated.Add(fillColorRow);
        var fillOpacityRow = MakeSliderRow(_loc["SubfolderProp.FillOpacity"], 0, 100, 5,
            sub.FillOpacityOverride < 0 ? 100 : sub.FillOpacityOverride,
            p => { sub.FillOpacityOverride = p; Save(sub); });
        appearance.Children.Add(fillOpacityRow);
        _fillGated.Add(fillOpacityRow);
        // 液态玻璃 — 与主分区同款:开关 + 右侧"…"按钮打开玻璃设置二级对话框。
        // ponytail 2026-08-26: 开启"填充跟随主分区"后本行与图片行一起禁用
        // (跟随 = 玻璃/图片完全取自主分区)。
        var glassRow = MakeCheckRowWithSideBtn(_loc["SubfolderProp.LiquidGlass"], sub.EnableLiquidGlass,
            v => { sub.EnableLiquidGlass = v; Save(sub); },
            _loc["ZoneProp.LiquidGlassSettingsEllipsis"], _ => OpenSubfolderGlassDialog(sub));
        appearance.Children.Add(glassRow);
        _fillGated.Add(glassRow);
        // ponytail: SubFolder 背景图片预览尺寸固定 128×128 (flyout 内部格大小),
        // 不像 Zone 跟随 Width/Height。TitleBarHeight=0 因为 SubFolder 没有标题栏。
        var bgRow = MakeBgImageRow("", new BgImageBinding
        {
            GetPath = () => sub.BackgroundImagePath,
            SetPath = v => sub.BackgroundImagePath = v ?? "",
            GetOpacity = () => sub.BackgroundImageOpacity < 0 ? 30 : sub.BackgroundImageOpacity,
            SetOpacity = v => sub.BackgroundImageOpacity = v,
            GetZoom = () => 1.0,
            SetZoom = _ => { },
            GetOffsetX = () => 0,
            SetOffsetX = _ => { },
            GetOffsetY = () => 0,
            SetOffsetY = _ => { },
            GetWidth = () => 128,
            GetHeight = () => 128,
            CropShape = "Rectangle",
            TitleBarHeight = 0,
            OnSave = () => Save(sub),
        });
        appearance.Children.Add(bgRow);
        _fillGated.Add(bgRow);
        // ponytail 2026-08-26: "背景图片透明度"独立行删除 — 多出来的设置(背景图
        // 不透明度回到模型默认值,不再单列一行)。
        root.Children.Add(appearance);

        // ponytail 2026-08-26: 预设入口统一走底部按钮栏的"加载预设/保存预设"
        // (所有 target 共用,已存在)。面板里不再放预设卡列表 — 预设卡挪到加载预设
        // 的二级界面(LoadPresetDialog 新增 SubfolderCardTemplate)。

        SetFieldRoot(root);
        SetFillGating(sub.FillFollowsZone, animate: false);
    }

    /// <summary>统一填充/保留原有填充 — sliding-highlight Segmented pill.
    /// onToggle fires with the new UseUnifiedFill value (true = 统一填充).</summary>
    FrameworkElement MakeUnifiedFillRow(bool unified, Action<bool> onToggle)
    {
        var seg = new Segmented
        {
            Margin = new Thickness(0, 4, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        seg.Items.Add(new SegmentItem { Text = _loc["MergedGroupProp.UnifiedFill"] });
        seg.Items.Add(new SegmentItem { Text = _loc["MergedGroupProp.KeepOriginalFill"] });
        // Subscribe AFTER setting SelectedIndex so the initial assignment
        // doesn't fire onToggle.
        seg.SelectedIndex = unified ? 0 : 1;
        seg.SelectedIndexChanged += (_, _) => onToggle(seg.SelectedIndex == 0);
        return seg;
    }

    /// <summary>圆角/尖角 — same sliding-highlight Segmented pill as the group's
    /// 统一填充/保留原有填充 row. onToggle fires with true = 圆角.</summary>
    FrameworkElement MakeCornerStyleRow(bool rounded, Action<bool> onToggle)
    {
        var seg = new Segmented
        {
            Margin = new Thickness(0, 4, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        seg.Items.Add(new SegmentItem { Text = _loc["ZoneProp.CornerRounded"] });
        seg.Items.Add(new SegmentItem { Text = _loc["ZoneProp.CornerSharp"] });
        seg.SelectedIndex = rounded ? 0 : 1;
        seg.SelectedIndexChanged += (_, _) => onToggle(seg.SelectedIndex == 0);
        return seg;
    }

    /// <summary>
    /// 行显隐动画（淡入 + 6px 上移 / 淡出后折叠）。给「切换后该出现/消失的字段行」用：
    /// 和直接 <c>Rebuild()</c> 重建整棵树相比，控件实例留下来 → 三段式单选的滑块高亮
    /// 能像「圆角/尖角」那行一样滑过去，下面的行也不会闪一下。
    /// 时长/曲线沿用设置界面通用口径（出现在 160ms、消失 120ms，cubic ease-out）。
    /// </summary>
    void SetRowShown(FrameworkElement row, bool show, bool animate)
    {
        if (row == null) return;
        bool shown = row.Visibility == Visibility.Visible;
        if (show == shown && (!show || row.Opacity > 0.99)) return;

        row.BeginAnimation(OpacityProperty, null);

        if (!animate)
        {
            row.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            row.Opacity = show ? 1 : 0;
            if (row.RenderTransform is TranslateTransform tt) tt.Y = 0;
            return;
        }

        if (show)
        {
            row.Visibility = Visibility.Visible;
            row.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase
                {
                    EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
                },
            });
            if (row.RenderTransform is not TranslateTransform slide)
            {
                slide = new TranslateTransform(0, 6);
                row.RenderTransform = slide;
            }
            slide.BeginAnimation(TranslateTransform.YProperty,
                new System.Windows.Media.Animation.DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(160))
                {
                    EasingFunction = new System.Windows.Media.Animation.CubicEase
                    {
                        EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
                    },
                });
        }
        else
        {
            var fade = new System.Windows.Media.Animation.DoubleAnimation(
                row.Opacity, 0, TimeSpan.FromMilliseconds(120))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase
                {
                    EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
                },
            };
            fade.Completed += (_, _) =>
            {
                if (row.Opacity <= 0.01) row.Visibility = Visibility.Collapsed;
            };
            row.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>Fade + disable the unified-fill-only rows (填充/液态玻璃/背景图片).
    /// 统一填充 → opacity 1, enabled; 保留原有填充 → opacity 0.4, disabled, 160ms ease-out.</summary>
    void SetUnifiedGating(bool unified, bool animate)
    {
        foreach (var el in _unifiedGated)
        {
            if (el == null) continue;
            el.IsEnabled = unified;
            double to = unified ? 1.0 : 0.4;
            if (!animate)
            {
                el.Opacity = to;
                continue;
            }
            var anim = new System.Windows.Media.Animation.DoubleAnimation(el.Opacity, to, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase
                {
                    EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
                }
            };
            el.BeginAnimation(OpacityProperty, anim);
        }
    }

    /// <summary>SubFolder 填充门控 — Follows=true 时 FillColor / FillOpacityOverride
    /// 两行灰显 + IsEnabled=false,镜像 SetUnifiedGating 的动画曲线。</summary>
    void SetFillGating(bool follows, bool animate)
    {
        foreach (var el in _fillGated)
        {
            if (el == null) continue;
            el.IsEnabled = !follows;
            double to = follows ? 0.4 : 1.0;
            if (!animate)
            {
                el.Opacity = to;
                continue;
            }
            var anim = new System.Windows.Media.Animation.DoubleAnimation(el.Opacity, to, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase
                {
                    EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
                }
            };
            el.BeginAnimation(OpacityProperty, anim);
        }
    }

    // ── 文件夹映射 (folder mapping) section builder ──
    //
    // 勾选启用 + 路径行（可手输/选择文件夹）。磁盘与文件夹走同一个选择对话框
    // （系统文件夹选择器可以直接选磁盘根目录），不再单独提供磁盘入口。

    void AddFolderMappingSection(StackPanel section,
        Func<bool> getEnabled, Action<bool> setEnabled,
        Func<string> getPath, Action<string> setPath,
        Action onChanged)
    {
        TextBox? pathBox = null;
        section.Children.Add(MakeCheckRow(_loc["ZoneProp.FolderMapping"], getEnabled(), v =>
        {
            setEnabled(v);
            onChanged();
            // 启用后若还没有映射路径，直接弹出选择对话框。
            if (v && string.IsNullOrWhiteSpace(getPath()))
                PickFolderMappingPath(setPath, onChanged,
                    () => { if (pathBox != null) pathBox.Text = getPath() ?? ""; });
        }));
        section.Children.Add(MakeFolderMappingPathRow(getPath, setPath, onChanged, out pathBox));
        section.Children.Add(new TextBlock
        {
            Text = _loc["ZoneProp.FolderMappingHint"],
            FontSize = 10,
            Foreground = (Brush)FindResource("Brush.Text.Tertiary"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        });
    }

    Grid MakeFolderMappingPathRow(Func<string> getPath, Action<string> setPath, Action onChanged,
        out TextBox pathBox)
    {
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tb = new TextBox
        {
            Text = getPath() ?? "",
            Background = (Brush)FindResource("Brush.Bg.Input"),
            Foreground = (Brush)FindResource("Brush.Text.Primary"),
            BorderBrush = (Brush)FindResource("Brush.Border.Subtle"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4, 6, 4),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        pathBox = tb;
        tb.LostFocus += (_, _) =>
        {
            string raw = (tb.Text ?? "").Trim();
            if (raw.Length == 2 && char.IsLetter(raw[0]) && raw[1] == ':') raw += "\\";
            if (Directory.Exists(raw))
            {
                if (raw != getPath()) { setPath(raw); onChanged(); }
            }
            else
            {
                tb.Text = getPath() ?? ""; // invalid — revert
            }
        };
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) Keyboard.ClearFocus(); };
        Grid.SetColumn(tb, 0);
        grid.Children.Add(tb);
        var btn = new Button
        {
            Content = _loc["ZoneProp.FolderMappingChoose"],
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(10, 4, 10, 4),
            Background = (Brush)FindResource("Brush.Bg.Input"),
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            BorderBrush = (Brush)FindResource("Brush.Border.Subtle"),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            FontSize = 11,
        };
        btn.Click += (_, _) => PickFolderMappingPath(setPath, onChanged,
            () => tb.Text = getPath() ?? "");
        Grid.SetColumn(btn, 1);
        grid.Children.Add(btn);
        return grid;
    }

    void PickFolderMappingPath(Action<string> setPath, Action onChanged, Action? afterPick = null)
    {
        var owner = CachedOwner ?? Window.GetWindow(this);
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = _loc["FolderMap.ChooseTitle"],
            Multiselect = false,
        };
        bool? ok;
        try { ok = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog(); }
        catch { ok = null; }
        if (ok == true && !string.IsNullOrEmpty(dlg.FolderName))
        {
            setPath(dlg.FolderName);
            onChanged();
            afterPick?.Invoke();
        }
    }

    /// <summary>「指针样式」下拉：内置经纬 + 已启用外观包里的面盘。
    /// 面盘 key 为空 = 内置；插件停用/卸载时下拉会显示“原面盘（插件已停用）”，
    /// 模型里的 key 保留，重新启用后自动恢复。</summary>
    /// <summary>「日历样式」下拉：内置（当前外观）+ 已启用外观包里的样式。
    /// key 为空 = 内置；插件停用/卸载时下拉显示「原样式（插件已停用）」，模型 key 保留，重新启用后自动恢复。</summary>
    FrameworkElement MakeCalendarStyleRow(DesktopCalendar c)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
        stack.Children.Add(new TextBlock
        {
            Text = _loc["CalendarProp.CalendarStyle"],
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            Margin = new Thickness(0, 0, 0, 4),
        });

        var combo = ComboBoxHelper.Create();
        combo.HorizontalAlignment = HorizontalAlignment.Stretch;
        combo.MinWidth = 140;
        bool suppress = false;

        void Rebuild()
        {
            string current = c.CalendarStyle ?? "";
            suppress = true;
            try
            {
                combo.Items.Clear();
                combo.Items.Add(new ComboBoxItem
                {
                    Content = _loc["CalendarProp.CalendarStyle.Builtin"],
                    Tag = "",
                });
                int selected = 0;
                foreach (var style in AppearancePackService.Instance.CalendarStyles)
                {
                    combo.Items.Add(new ComboBoxItem
                    {
                        Content = style.DropdownLabel,
                        Tag = style.Key,
                    });
                    if (string.Equals(style.Key, current, StringComparison.Ordinal))
                        selected = combo.Items.Count - 1;
                }
                if (selected == 0 && current.Length > 0)
                {
                    combo.Items.Add(new ComboBoxItem
                    {
                        Content = _loc["CalendarProp.CalendarStyle.Missing"],
                        Tag = current,
                    });
                    selected = combo.Items.Count - 1;
                }
                combo.SelectedIndex = selected;
            }
            finally { suppress = false; }
        }

        combo.DropDownOpened += (_, _) => Rebuild();
        combo.SelectionChanged += (_, _) =>
        {
            if (suppress || combo.SelectedItem is not ComboBoxItem item) return;
            c.CalendarStyle = item.Tag as string ?? "";
            Save(c);
        };
        Rebuild();

        stack.Children.Add(combo);
        return stack;
    }

    FrameworkElement MakeClockFaceRow(DesktopClock c)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
        stack.Children.Add(new TextBlock
        {
            Text = _loc["ClockProp.AnalogFace"],
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            Margin = new Thickness(0, 0, 0, 4),
        });

        var combo = ComboBoxHelper.Create();
        combo.HorizontalAlignment = HorizontalAlignment.Stretch;
        combo.MinWidth = 140;
        bool suppress = false;

        void Rebuild()
        {
            string current = c.AnalogFace ?? "";
            suppress = true;
            try
            {
                combo.Items.Clear();
                combo.Items.Add(new ComboBoxItem
                {
                    Content = _loc["ClockProp.AnalogFace.Builtin"],
                    Tag = "",
                });
                int selected = 0;
                foreach (var face in AppearancePackService.Instance.Faces)
                {
                    combo.Items.Add(new ComboBoxItem
                    {
                        Content = face.DropdownLabel,
                        Tag = face.Key,
                    });
                    if (string.Equals(face.Key, current, StringComparison.Ordinal))
                        selected = combo.Items.Count - 1;
                }
                if (selected == 0 && current.Length > 0)
                {
                    combo.Items.Add(new ComboBoxItem
                    {
                        Content = _loc["ClockProp.AnalogFace.Missing"],
                        Tag = current,
                    });
                    selected = combo.Items.Count - 1;
                }
                combo.SelectedIndex = selected;
            }
            finally { suppress = false; }
        }

        combo.DropDownOpened += (_, _) => Rebuild();
        combo.SelectionChanged += (_, _) =>
        {
            if (suppress || combo.SelectedItem is not ComboBoxItem item) return;
            c.AnalogFace = item.Tag as string ?? "";
            Save(c);
        };
        Rebuild();

        stack.Children.Add(combo);
        return stack;
    }

    /// <summary>行不可用：置灰 + 降透明度（像素样式下「条数 / 宽度 / 圆角」用）。</summary>
    static void SetRowEnabled(FrameworkElement? row, bool enabled)
    {
        if (row == null) return;
        row.IsEnabled = enabled;
        row.Opacity = enabled ? 1.0 : 0.45;
    }

    /// <summary>
    /// 「律动样式」下拉：内置律动条 + 已启用外观包里的像素样式（<c>payload.visualizers</c>）。
    /// 空 key = 内置；插件停用/卸载时显示「原样式（插件已停用）」，模型里的 key 保留，
    /// 重新启用后自动恢复（与时钟的「指针样式」同一套行为）。
    /// </summary>
    FrameworkElement MakeBarsVisualizerRow(DesktopMediaPlayer media, Action onChanged)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
        stack.Children.Add(new TextBlock
        {
            Text = _loc["MediaProp.BarsVisualizer"],
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            Margin = new Thickness(0, 0, 0, 4),
        });

        var combo = ComboBoxHelper.Create();
        combo.HorizontalAlignment = HorizontalAlignment.Stretch;
        combo.MinWidth = 140;
        bool suppress = false;

        void Rebuild()
        {
            string current = media.BarsVisualizer ?? "";
            suppress = true;
            try
            {
                combo.Items.Clear();
                combo.Items.Add(new ComboBoxItem
                {
                    Content = _loc["MediaProp.BarsVisualizer.Builtin"],
                    Tag = "",
                });
                int selected = 0;
                foreach (var visualizer in AppearancePackService.Instance.Visualizers)
                {
                    combo.Items.Add(new ComboBoxItem
                    {
                        Content = visualizer.DropdownLabel,
                        Tag = visualizer.Key,
                    });
                    if (string.Equals(visualizer.Key, current, StringComparison.Ordinal))
                        selected = combo.Items.Count - 1;
                }
                if (selected == 0 && current.Length > 0)
                {
                    combo.Items.Add(new ComboBoxItem
                    {
                        Content = _loc["MediaProp.BarsVisualizer.Missing"],
                        Tag = current,
                    });
                    selected = combo.Items.Count - 1;
                }
                combo.SelectedIndex = selected;
            }
            finally { suppress = false; }
        }

        combo.DropDownOpened += (_, _) => Rebuild();
        combo.SelectionChanged += (_, _) =>
        {
            if (suppress || combo.SelectedItem is not ComboBoxItem item) return;
            media.BarsVisualizer = item.Tag as string ?? "";
            Save(media);
            onChanged?.Invoke();
        };
        Rebuild();

        stack.Children.Add(combo);
        return stack;
    }

    // ── Field tree for DesktopClock ──
    //
    // ponytail 2026-08-25: rebuilt to the 时钟设置 spec (属性字段分类新.txt).
    // Sections mirror the Zone editor (same builders, same loc keys):
    // 开关区 / 基本 / 标题栏 / 边框与填充 / 液态玻璃 / 背景图片.
    void BuildClockFields(DesktopClock c)
    {
        _tileGated.Clear();
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };

        // 开关区
        var switches = MakeSection(_loc["ZoneProp.Section.Switches"]);
        switches.Children.Add(MakeCheckRow(_loc["ZoneProp.TileMode"], c.TileMode,
            v =>
            {
                c.TileMode = v;
                Save(c);
                ApplyTileGating(v);
            }));
        switches.Children.Add(MakeCheckRowWithSideBtn(_loc["ZoneProp.RestoreButton"], c.EnableRestoreButton,
            v => { c.EnableRestoreButton = v; Save(c); },
            _loc["Motion.SettingsEllipsis"], _ => OpenMotionDialog(c, () => BuildClockFields(c))));
        switches.Children.Add(MakeCheckRow(_loc["Motion.HoverAutoExpand"], c.HoverAutoExpand,
            v => { c.HoverAutoExpand = v; Save(c); }));
        switches.Children.Add(MakeCheckRow(_loc["ClockProp.Use24Hour"], c.Use24Hour,
            v => { c.Use24Hour = v; Save(c); }));
        switches.Children.Add(MakeCheckRow(_loc["ClockProp.ShowSeconds"], c.ShowSeconds,
            v => { c.ShowSeconds = v; Save(c); }));
        switches.Children.Add(MakeCornerStyleRow(c.CornerRadius > 0, rounded =>
        {
            c.CornerRadius = rounded ? (c.CornerRadius > 0 ? c.CornerRadius : 10) : 0;
            Save(c);
        }));
        root.Children.Add(switches);

        // 基本
        var basic = MakeSection(_loc["ZoneProp.Section.Basic"]);
        basic.Children.Add(MakeIconRow(_loc["ZoneProp.Icon"], c.IconChar,
            v => { c.IconChar = v; Save(c); }, Helpers.IconGlyph.Clock));
        basic.Children.Add(MakeColorRow(_loc["ZoneProp.IconColor"],
            string.IsNullOrEmpty(c.IconColor) ? "#FFFFFF" : c.IconColor,
            v => { c.IconColor = v; Save(c); }));
        var sizeGrid = MakeSizeGrid(
            c.Width, v => { c.Width = v; Save(c); },
            c.Height, v => { c.Height = v; Save(c); });
        basic.Children.Add(sizeGrid);
        basic.Children.Add(MakeClockFaceRow(c));
        var widthBox = (TextBox)((Grid)sizeGrid.Children[0]).Children[1];
        var heightBox = (TextBox)((Grid)sizeGrid.Children[1]).Children[1];
        root.Children.Add(basic);

        // 标题栏
        var tb = MakeSection(_loc["ZoneProp.Section.TitleBar"]);
        tb.Children.Add(MakeColorRow(_loc["ZoneProp.ButtonColor"], c.ButtonColor,
            v => { c.ButtonColor = v; Save(c); }));
        tb.Children.Add(MakeSliderRow(_loc["ZoneProp.ButtonOpacity"], 5, 100, 5,
            c.ControlOpacity,
            v => { c.ControlOpacity = v; Save(c); }));
        root.Children.Add(tb);
        _tileGated.Add(tb); // 磁贴模式 = 无标题栏 → 整组禁用

        // 边框与填充
        var bf = MakeSection(_loc["ZoneProp.Section.BorderFill"]);
        bf.Children.Add(MakeTextRow(_loc["ZoneProp.BorderThickness"], c.BorderThickness.ToString("0.0", CultureInfo.InvariantCulture),
            v => { if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { c.BorderThickness = d; Save(c); } }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.BorderColor"], c.BorderColor,
            v => { c.BorderColor = v; Save(c); }, () => c.BorderColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.BorderOpacity"], 0, 100, 5,
            ParsePercent(c.BorderColor, 25),
            p => { c.BorderColor = SetPercent(c.BorderColor, p, "FFFFFF"); Save(c); }));
        bf.Children.Add(MakeColorRow(_loc["ClockProp.DigitalFill"], c.DigitalFillColor,
            v => { c.DigitalFillColor = v; Save(c); }, () => c.DigitalFillColor));
        bf.Children.Add(MakeSliderRow(_loc["ClockProp.DigitalFillOpacity"], 0, 100, 5,
            ParsePercent(c.DigitalFillColor, 8),
            p => { c.DigitalFillColor = SetPercent(c.DigitalFillColor, p, "000000"); Save(c); }));
        bf.Children.Add(MakeColorRow(_loc["ClockProp.AnalogFill"], c.AnalogFillColor,
            v => { c.AnalogFillColor = v; Save(c); }, () => c.AnalogFillColor));
        bf.Children.Add(MakeSliderRow(_loc["ClockProp.AnalogFillOpacity"], 0, 100, 5,
            ParsePercent(c.AnalogFillColor, 8),
            p => { c.AnalogFillColor = SetPercent(c.AnalogFillColor, p, "000000"); Save(c); }));
        root.Children.Add(bf);

        // 液态玻璃
        var lg = MakeSection(_loc["ZoneProp.Section.LiquidGlass"]);
        lg.Children.Add(MakeCheckRowWithSideBtn(_loc["ZoneProp.LiquidGlass"], c.EnableLiquidGlass,
            v => { c.EnableLiquidGlass = v; Save(c); },
            _loc["ZoneProp.LiquidGlassSettingsEllipsis"], _ => OpenLiquidGlassDialog(c)));
        root.Children.Add(lg);

        // 背景图片 — 数字 / 钟表 two independent images
        var bg = MakeSection(_loc["ZoneProp.Section.BgImage"]);
        bg.Children.Add(MakeBgImageRow(_loc["ClockProp.DigitalBgImage"], new BgImageBinding
        {
            GetPath = () => c.DigitalBackgroundImagePath,
            SetPath = v => c.DigitalBackgroundImagePath = v ?? "",
            GetOpacity = () => c.DigitalBackgroundImageOpacity,
            SetOpacity = v => c.DigitalBackgroundImageOpacity = v,
            GetZoom = () => c.DigitalBgImageZoom,
            SetZoom = v => c.DigitalBgImageZoom = v,
            GetOffsetX = () => c.DigitalBgImageOffsetX,
            SetOffsetX = v => c.DigitalBgImageOffsetX = v,
            GetOffsetY = () => c.DigitalBgImageOffsetY,
            SetOffsetY = v => c.DigitalBgImageOffsetY = v,
            GetWidth = () => c.Width, GetHeight = () => c.Height,
            CropShape = "Rectangle",
            OnSave = () => Save(c),
            SetZoneSize = (w, h) =>
            {
                c.Width = w; c.Height = h; Save(c);
                widthBox.Text = w.ToString("0.##", CultureInfo.InvariantCulture);
                heightBox.Text = h.ToString("0.##", CultureInfo.InvariantCulture);
            },
        }));
        bg.Children.Add(MakeBgImageRow(_loc["ClockProp.AnalogBgImage"], new BgImageBinding
        {
            GetPath = () => c.BackgroundImagePath,
            SetPath = v => c.BackgroundImagePath = v ?? "",
            GetOpacity = () => c.BackgroundImageOpacity,
            SetOpacity = v => c.BackgroundImageOpacity = v,
            GetZoom = () => c.BgImageZoom,
            SetZoom = v => c.BgImageZoom = v,
            GetOffsetX = () => c.BgImageOffsetX,
            SetOffsetX = v => c.BgImageOffsetX = v,
            GetOffsetY = () => c.BgImageOffsetY,
            SetOffsetY = v => c.BgImageOffsetY = v,
            GetWidth = () => 220, GetHeight = () => 220,
            CropShape = "Circle",
            OnSave = () => Save(c),
        }));
        root.Children.Add(bg);

        // 主体内容 — 固定色 + 透明度；秒针单独设置（秒针不随主体内容颜色）。
        var bodyContent = MakeSection(_loc["ZoneProp.Section.BodyContent"]);
        bodyContent.Children.Add(MakeColorRow(_loc["ZoneProp.BodyContentColor"], c.TextColor,
            v => { c.TextColor = v; Save(c); }, () => c.TextColor));
        bodyContent.Children.Add(MakeSliderRow(_loc["ZoneProp.BodyContentOpacity"], 0, 100, 5,
            ParsePercent(c.TextColor, 100),
            p => { c.TextColor = SetPercent(c.TextColor, p, "FFFFFF"); Save(c); }));
        bodyContent.Children.Add(MakeColorRow(_loc["ZoneProp.SecondHandColor"], c.SecondHandColor,
            v => { c.SecondHandColor = v; Save(c); }, () => c.SecondHandColor));
        bodyContent.Children.Add(MakeSliderRow(_loc["ZoneProp.SecondHandOpacity"], 0, 100, 5,
            ParsePercent(c.SecondHandColor, 100),
            p => { c.SecondHandColor = SetPercent(c.SecondHandColor, p, "FF6666"); Save(c); }));
        root.Children.Add(bodyContent);

        SetFieldRoot(root);
        ApplyTileGating(c.TileMode);
    }

    // ── Field tree for DesktopCalendar ──
    //
    // ponytail 2026-08-25: rebuilt to the 日历设置 spec (属性字段分类新.txt).
    // Same section structure as the Zone editor.
    void BuildCalendarFields(DesktopCalendar cal)
    {
        _tileGated.Clear();
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };

        // 开关区
        var switches = MakeSection(_loc["ZoneProp.Section.Switches"]);
        switches.Children.Add(MakeCheckRow(_loc["ZoneProp.TileMode"], cal.TileMode,
            v =>
            {
                cal.TileMode = v;
                Save(cal);
                ApplyTileGating(v);
            }));
        switches.Children.Add(MakeCheckRowWithSideBtn(_loc["ZoneProp.RestoreButton"], cal.EnableRestoreButton,
            v => { cal.EnableRestoreButton = v; Save(cal); },
            _loc["Motion.SettingsEllipsis"], _ => OpenMotionDialog(cal, () => BuildCalendarFields(cal))));
        switches.Children.Add(MakeCheckRow(_loc["Motion.HoverAutoExpand"], cal.HoverAutoExpand,
            v => { cal.HoverAutoExpand = v; Save(cal); }));
        switches.Children.Add(MakeCheckRow(_loc["CalendarProp.StartOnMonday"], cal.StartOnMonday,
            v => { cal.StartOnMonday = v; Save(cal); }));
        switches.Children.Add(MakeCornerStyleRow(cal.CornerRadius > 0, rounded =>
        {
            cal.CornerRadius = rounded ? (cal.CornerRadius > 0 ? cal.CornerRadius : 10) : 0;
            Save(cal);
        }));
        root.Children.Add(switches);

        // 基本
        var basic = MakeSection(_loc["ZoneProp.Section.Basic"]);
        basic.Children.Add(MakeCalendarStyleRow(cal));
        basic.Children.Add(MakeIconRow(_loc["ZoneProp.Icon"], cal.IconChar,
            v => { cal.IconChar = v; Save(cal); }, Helpers.IconGlyph.Calendar));
        basic.Children.Add(MakeColorRow(_loc["ZoneProp.IconColor"],
            string.IsNullOrEmpty(cal.IconColor) ? "#FFFFFF" : cal.IconColor,
            v => { cal.IconColor = v; Save(cal); }));
        var sizeGrid = MakeSizeGrid(
            cal.Width, v => { cal.Width = v; Save(cal); },
            cal.Height, v => { cal.Height = v; Save(cal); });
        basic.Children.Add(sizeGrid);
        var widthBox = (TextBox)((Grid)sizeGrid.Children[0]).Children[1];
        var heightBox = (TextBox)((Grid)sizeGrid.Children[1]).Children[1];
        root.Children.Add(basic);

        // 标题栏
        var tb = MakeSection(_loc["ZoneProp.Section.TitleBar"]);
        tb.Children.Add(MakeColorRow(_loc["ZoneProp.ButtonColor"], cal.ButtonColor,
            v => { cal.ButtonColor = v; Save(cal); }));
        tb.Children.Add(MakeSliderRow(_loc["ZoneProp.ButtonOpacity"], 5, 100, 5,
            cal.ControlOpacity,
            v => { cal.ControlOpacity = v; Save(cal); }));
        root.Children.Add(tb);
        _tileGated.Add(tb); // 磁贴模式 = 无标题栏 → 整组禁用

        // 边框与填充
        var bf = MakeSection(_loc["ZoneProp.Section.BorderFill"]);
        bf.Children.Add(MakeTextRow(_loc["ZoneProp.BorderThickness"], cal.BorderThickness.ToString("0.0", CultureInfo.InvariantCulture),
            v => { if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { cal.BorderThickness = d; Save(cal); } }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.BorderColor"], cal.BorderColor,
            v => { cal.BorderColor = v; Save(cal); }, () => cal.BorderColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.BorderOpacity"], 0, 100, 5,
            ParsePercent(cal.BorderColor, 25),
            p => { cal.BorderColor = SetPercent(cal.BorderColor, p, "FFFFFF"); Save(cal); }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.FillColor"], cal.FillColor,
            v => { cal.FillColor = v; Save(cal); }, () => cal.FillColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.FillOpacity"], 0, 100, 5,
            ParsePercent(cal.FillColor, 8),
            p => { cal.FillColor = SetPercent(cal.FillColor, p, "000000"); Save(cal); }));
        root.Children.Add(bf);

        // 液态玻璃
        var lg = MakeSection(_loc["ZoneProp.Section.LiquidGlass"]);
        lg.Children.Add(MakeCheckRowWithSideBtn(_loc["ZoneProp.LiquidGlass"], cal.EnableLiquidGlass,
            v => { cal.EnableLiquidGlass = v; Save(cal); },
            _loc["ZoneProp.LiquidGlassSettingsEllipsis"], _ => OpenLiquidGlassDialog(cal)));
        root.Children.Add(lg);

        // 背景图片
        var bg = MakeSection(_loc["ZoneProp.Section.BgImage"]);
        bg.Children.Add(MakeBgImageRow("", new BgImageBinding
        {
            GetPath = () => cal.BackgroundImagePath,
            SetPath = v => cal.BackgroundImagePath = v ?? "",
            GetOpacity = () => cal.BackgroundImageOpacity,
            SetOpacity = v => cal.BackgroundImageOpacity = v,
            GetZoom = () => cal.BgImageZoom,
            SetZoom = v => cal.BgImageZoom = v,
            GetOffsetX = () => cal.BgImageOffsetX,
            SetOffsetX = v => cal.BgImageOffsetX = v,
            GetOffsetY = () => cal.BgImageOffsetY,
            SetOffsetY = v => cal.BgImageOffsetY = v,
            GetWidth = () => cal.Width, GetHeight = () => cal.Height,
            CropShape = "Rectangle",
            OnSave = () => Save(cal),
            SetZoneSize = (w, h) =>
            {
                cal.Width = w; cal.Height = h; Save(cal);
                widthBox.Text = w.ToString("0.##", CultureInfo.InvariantCulture);
                heightBox.Text = h.ToString("0.##", CultureInfo.InvariantCulture);
            },
        }));
        root.Children.Add(bg);

        // 主体内容 — 替代原「主体内容颜色自适应」的固定色 + 透明度。
        root.Children.Add(BuildBodyContentSection(
            () => cal.TextColor, v => cal.TextColor = v, () => Save(cal)));

        SetFieldRoot(root);
        ApplyTileGating(cal.TileMode);
    }

    // ── 播放器字段树 ──
    //
    // 结构与时钟一致：开关区 / 基本 / 边框与填充 / 液态玻璃 / 背景图片 / 主体内容，
    // 末尾按形态追加「律动条样式」（仅 Bars）或「唱片机设置」（仅 Vinyl）。
    // 磁贴模式下律动条连背景边框一起透明 → 把「边框与填充 / 液态玻璃 / 背景图片」
    // 三组注册进 _tileGated 灰显。
    void BuildMediaPlayerFields(DesktopMediaPlayer media)
    {
        _tileGated.Clear();
        bool bars = media.Mode == MediaDisplayMode.Bars;
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };

        // 开关区
        var switches = MakeSection(_loc["ZoneProp.Section.Switches"]);
        switches.Children.Add(MakeCheckRow(_loc["ZoneProp.TileMode"], media.TileMode,
            v =>
            {
                media.TileMode = v;
                Save(media);
                ApplyTileGating(v);
            }));
        switches.Children.Add(MakeCheckRowWithSideBtn(_loc["ZoneProp.RestoreButton"], media.EnableRestoreButton,
            v => { media.EnableRestoreButton = v; Save(media); },
            _loc["Motion.SettingsEllipsis"], _ => OpenMotionDialog(media, () => BuildMediaPlayerFields(media))));
        switches.Children.Add(MakeCheckRow(_loc["Motion.HoverAutoExpand"], media.HoverAutoExpand,
            v => { media.HoverAutoExpand = v; Save(media); }));
        switches.Children.Add(MakeCheckRow(_loc["Media.ClickToToggle"], media.ClickToToggle,
            v => { media.ClickToToggle = v; Save(media); }));
        switches.Children.Add(MakeCornerStyleRow(media.CornerRadius > 0, rounded =>
        {
            media.CornerRadius = rounded ? (media.CornerRadius > 0 ? media.CornerRadius : 12) : 0;
            Save(media);
        }));
        switches.Children.Add(MakeCheckRow(_loc["MediaProp.Pause"], media.Paused,
            v => { media.Paused = v; Save(media); }));
        root.Children.Add(switches);

        // 基本：图标 + 当前形态的窗口尺寸
        var basic = MakeSection(_loc["ZoneProp.Section.Basic"]);
        // 形态只读展示（创建后不可改，所以这里不是可编辑控件）
        var modeRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 2, 0, 4) };
        var modeLabel = new TextBlock
        {
            Text = _loc["Media.ModeLocked"],
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        DockPanel.SetDock(modeLabel, Dock.Left);
        modeRow.Children.Add(modeLabel);
        modeRow.Children.Add(new TextBlock
        {
            Text = media.Mode == MediaDisplayMode.Bars ? _loc["Media.ModeBars"] : _loc["Media.ModeVinyl"],
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Primary"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        basic.Children.Add(modeRow);
        basic.Children.Add(MakeIconRow(_loc["ZoneProp.Icon"], media.IconChar,
            v => { media.IconChar = v; Save(media); }, Helpers.IconGlyph.Media));
        basic.Children.Add(MakeColorRow(_loc["ZoneProp.IconColor"],
            string.IsNullOrEmpty(media.IconColor) ? "#FFFFFF" : media.IconColor,
            v => { media.IconColor = v; Save(media); }));

        double curW = bars ? media.BarsModeWidth ?? media.Width : media.VinylModeWidth ?? media.Width;
        double curH = bars ? media.BarsModeHeight ?? media.Height : media.VinylModeHeight ?? media.Height;
        var sizeGrid = MakeSizeGrid(
            curW, v =>
            {
                if (bars) media.BarsModeWidth = v; else media.VinylModeWidth = v;
                media.Width = v;
                Save(media);
            },
            curH, v =>
            {
                if (bars) media.BarsModeHeight = v; else media.VinylModeHeight = v;
                media.Height = v;
                Save(media);
            });
        basic.Children.Add(sizeGrid);
        root.Children.Add(basic);

        // 边框与填充（律动条磁贴模式下不可用）
        var bf = MakeSection(_loc["ZoneProp.Section.BorderFill"]);
        bf.Children.Add(MakeTextRow(_loc["ZoneProp.BorderThickness"],
            media.BorderThickness.ToString("0.0", CultureInfo.InvariantCulture),
            v =>
            {
                if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                { media.BorderThickness = d; Save(media); }
            }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.BorderColor"], media.BorderColor,
            v => { media.BorderColor = v; Save(media); }, () => media.BorderColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.BorderOpacity"], 0, 100, 5,
            ParsePercent(media.BorderColor, 25),
            p => { media.BorderColor = SetPercent(media.BorderColor, p, "FFFFFF"); Save(media); }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.FillColor"], media.FillColor,
            v => { media.FillColor = v; Save(media); }, () => media.FillColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.FillOpacity"], 0, 100, 5,
            ParsePercent(media.FillColor, 8),
            p => { media.FillColor = SetPercent(media.FillColor, p, "000000"); Save(media); }));
        root.Children.Add(bf);
        if (bars) _tileGated.Add(bf);

        // 液态玻璃
        var lg = MakeSection(_loc["ZoneProp.Section.LiquidGlass"]);
        lg.Children.Add(MakeCheckRowWithSideBtn(_loc["ZoneProp.LiquidGlass"], media.EnableLiquidGlass,
            v => { media.EnableLiquidGlass = v; Save(media); },
            _loc["ZoneProp.LiquidGlassSettingsEllipsis"], _ => OpenLiquidGlassDialog(media)));
        root.Children.Add(lg);
        if (bars) _tileGated.Add(lg);

        // 背景图片
        var bg = MakeSection(_loc["ZoneProp.Section.BgImage"]);
        bg.Children.Add(MakeBgImageRow(_loc["ZoneProp.Section.BgImage"], new BgImageBinding
        {
            GetPath = () => media.BackgroundImagePath,
            SetPath = v => media.BackgroundImagePath = v ?? "",
            GetOpacity = () => media.BackgroundImageOpacity,
            SetOpacity = v => media.BackgroundImageOpacity = v,
            GetZoom = () => media.BgImageZoom,
            SetZoom = v => media.BgImageZoom = v,
            GetOffsetX = () => media.BgImageOffsetX,
            SetOffsetX = v => media.BgImageOffsetX = v,
            GetOffsetY = () => media.BgImageOffsetY,
            SetOffsetY = v => media.BgImageOffsetY = v,
            GetWidth = () => media.BarsModeWidth ?? media.Width,
            GetHeight = () => media.BarsModeHeight ?? media.Height,
            CropShape = "Rectangle",
            OnSave = () => Save(media),
            SetZoneSize = (w, h) =>
            {
                media.Width = w; media.Height = h;
                if (media.Mode == MediaDisplayMode.Bars)
                { media.BarsModeWidth = w; media.BarsModeHeight = h; }
                else
                { media.VinylModeWidth = w; media.VinylModeHeight = h; }
                Save(media);
            },
        }));
        root.Children.Add(bg);
        if (bars) _tileGated.Add(bg);

        // 主体内容
        var bodyContent = MakeSection(_loc["ZoneProp.Section.BodyContent"]);
        bodyContent.Children.Add(MakeColorRow(_loc["ZoneProp.BodyContentColor"], media.TextColor,
            v => { media.TextColor = v; Save(media); }, () => media.TextColor));
        bodyContent.Children.Add(MakeSliderRow(_loc["ZoneProp.BodyContentOpacity"], 0, 100, 5,
            ParsePercent(media.TextColor, 100),
            p => { media.TextColor = SetPercent(media.TextColor, p, "FFFFFF"); Save(media); }));
        bodyContent.Children.Add(MakeColorRow(_loc["ZoneProp.ButtonColor"], media.ButtonColor,
            v => { media.ButtonColor = v; Save(media); }));
        bodyContent.Children.Add(MakeSliderRow(_loc["ZoneProp.ButtonOpacity"], 5, 100, 5,
            media.ControlOpacity,
            v => { media.ControlOpacity = v; Save(media); }));
        if (bars)
        {
            // 分割线不再跟着主体内容色走：独立颜色 + 独立透明度（只存在于律动条形态）
            bodyContent.Children.Add(MakeColorRow(_loc["MediaProp.DividerColor"], media.DividerColor,
                v => { media.DividerColor = v; Save(media); }, () => media.DividerColor));
            bodyContent.Children.Add(MakeSliderRow(_loc["MediaProp.DividerOpacity"], 0, 100, 5,
                ParsePercent(media.DividerColor, 24),
                p => { media.DividerColor = SetPercent(media.DividerColor, p, "FFFFFF"); Save(media); }));
        }
        root.Children.Add(bodyContent);

        // 播放与显示（P2）：跟随哪个应用 / 插件数据源 / 封面取色 —— 两种形态都有
        var playback = MakeSection(_loc["MediaProp.Section.Playback"]);
        playback.Children.Add(MakeFollowSessionRow(media));
        playback.Children.Add(MakeMediaDataSourceRow(media));
        playback.Children.Add(MakeCheckRow(_loc["MediaProp.AccentFromCover"], media.AccentFromCover,
            v => { media.AccentFromCover = v; Save(media); }));
        root.Children.Add(playback);

        // 形态专属
        if (bars)
        {
            var barsSection = MakeSection(_loc["MediaProp.Section.Bars"]);
            // 律动来源：真频谱（WASAPI 环回 + FFT）或旧的模拟律动 —— 与「圆角/尖角」同款三段式按钮
            barsSection.Children.Add(MakeBarsSourceRow(media.BarsSource, v =>
            {
                media.BarsSource = v;
                Save(media);
            }));

            // ── 像素律动：样式下拉 + 单元大小 / 间隙 ──
            // 选像素样式后「条数 / 宽度 / 圆角」三行置灰：列数改为由格子推出来，
            // 两套规则同时生效会互相打架（留灰比"静默忽略"好解释）。
            var countRow = MakeSliderRow(_loc["MediaProp.BarsCount"], 0, 100, 1,
                media.BarsCount, v => { media.BarsCount = (int)Math.Round(v); Save(media); });
            var widthRow = MakeSliderRow(_loc["MediaProp.BarsWidth"], 1, 12, 1,
                media.BarsBarWidth, v => { media.BarsBarWidth = v; Save(media); });
            var cornerRow = MakeCornerStyleRow(media.BarsRounded,
                rounded => { media.BarsRounded = rounded; Save(media); });
            var cellRow = MakeSliderRow(_loc["MediaProp.BarsCellSize"], 2, 16, 1,
                media.BarsCellSize > 0 ? media.BarsCellSize : 6,
                v => { media.BarsCellSize = (int)Math.Round(v); Save(media); });
            var gapRow = MakeSliderRow(_loc["MediaProp.BarsCellGap"], 0, 4, 1,
                media.BarsCellGap >= 0 ? media.BarsCellGap : 2,
                v => { media.BarsCellGap = (int)Math.Round(v); Save(media); });

            // 像素样式判定：key 有值且外观包还在（插件停用 → 当内置处理）
            bool PixelSelected()
                => !string.IsNullOrWhiteSpace(media.BarsVisualizer)
                   && AppearancePackService.Instance.FindVisualizer(media.BarsVisualizer) != null;

            Action? _syncPixelColoring = null;   // 颜色行 / 覆盖开关在建好之后才会挂上
            void SyncPixelRows(bool animate)
            {
                bool pixel = PixelSelected();
                SetRowEnabled(countRow, !pixel);
                SetRowEnabled(widthRow, !pixel);
                SetRowEnabled(cornerRow, !pixel);
                SetRowShown(cellRow, pixel, animate);
                SetRowShown(gapRow, pixel, animate);
                _syncPixelColoring?.Invoke();
            }

            barsSection.Children.Add(MakeBarsVisualizerRow(media, () => SyncPixelRows(animate: true)));
            barsSection.Children.Add(countRow);
            barsSection.Children.Add(widthRow);
            barsSection.Children.Add(cornerRow);
            barsSection.Children.Add(cellRow);
            barsSection.Children.Add(gapRow);
            SyncPixelRows(animate: false);
            // 跳动幅度 / 灵敏度：面板上统一 1–100 的细调刻度，真实倍率由模型侧映射
            // （DesktopMediaPlayer.AmplitudeFromLevel / SensitivityFromLevel）。
            barsSection.Children.Add(MakeSliderRow(_loc["MediaProp.Amplitude"], 1, 100, 1,
                media.BarsAmplitude, v => { media.BarsAmplitude = Math.Round(v); Save(media); }));
            barsSection.Children.Add(MakeSliderRow(_loc["MediaProp.Sensitivity"], 1, 100, 1,
                media.BarsSensitivity, v => { media.BarsSensitivity = Math.Round(v); Save(media); }));
            // 律动帧率：0–100 可任意调，0 = 停止逐帧刷新（条子静止贴地，省电）。
            // 旧配置没有 BarsFps（null）→ BarsFpsEffective 按默认 30 展示；用户拖动后写成具体值。
            // 行 Grid 起名 "BarsFpsRow"，供 --ui-shot 自测定位/滚动到该行截图。
            var fpsRow = MakeSliderRow(_loc["MediaProp.BarsFps"], 0, 100, 1,
                media.BarsFpsEffective,
                v => { media.BarsFps = (int)Math.Round(v); Save(media); });
            fpsRow.Name = "BarsFpsRow";
            barsSection.Children.Add(fpsRow);
            barsSection.Children.Add(MakeCheckRow(_loc["MediaProp.Reflection"], media.BarsReflection,
                v => { media.BarsReflection = v; Save(media); }));

            // 颜色模式相关的三行一次建好，切换时只做显隐动画：
            // 不重建整棵字段树 → 三段式控件的滑块能像「圆角/尖角」那行一样滑过去。
            //
            // 像素样式下颜色不再是"只管内置条"：默认跟随样式包色阶，用户动一下颜色/着色方式
            // 就自动切到「覆盖样式配色」（用面板颜色生成同档数色阶），关掉开关即回到样式包配色。
            var paletteOverrideCb = MakeCheckRow(_loc["MediaProp.BarsPaletteOverride"],
                media.BarsPaletteOverride, v =>
                {
                    media.BarsPaletteOverride = v;
                    Save(media);
                });
            FrameworkElement paletteOverrideRow = paletteOverrideCb;

            void MarkPaletteOverride()
            {
                if (!PixelSelected() || media.BarsPaletteOverride) return;
                media.BarsPaletteOverride = true;
                paletteOverrideCb.IsChecked = true;   // 用户已经改了颜色，默认就切到"覆盖"
            }

            var color1Row = MakeColorRow(_loc["MediaProp.Color"], media.BarsColor,
                v => { media.BarsColor = v; MarkPaletteOverride(); Save(media); });
            var color2Row = MakeColorRow(_loc["MediaProp.Color2"], media.BarsColor2,
                v => { media.BarsColor2 = v; MarkPaletteOverride(); Save(media); });
            var autoIntervalRow = MakeSliderRow(_loc["MediaProp.AutoInterval"], 1, 10, 1,
                media.BarsAutoIntervalSec,
                v => { media.BarsAutoIntervalSec = v; MarkPaletteOverride(); Save(media); });

            void SyncColorRows(bool animate)
            {
                SetRowShown(color1Row, media.BarsColorMode != "Auto", animate);
                SetRowShown(color2Row, media.BarsColorMode == "Gradient", animate);
                SetRowShown(autoIntervalRow, media.BarsColorMode == "Auto", animate);
            }

            var colorModeRow = MakeColorModeRow(media.BarsColorMode, v =>
            {
                media.BarsColorMode = v;
                SyncColorRows(animate: true);
                MarkPaletteOverride();
                Save(media);
            });
            barsSection.Children.Add(paletteOverrideRow);
            barsSection.Children.Add(colorModeRow);
            barsSection.Children.Add(color1Row);
            barsSection.Children.Add(color2Row);
            barsSection.Children.Add(autoIntervalRow);
            SyncColorRows(animate: false);

            // 像素样式下颜色行保持可用（不再置灰），只把「覆盖样式配色」开关显出来；
            // 条数 / 宽度 / 圆角是结构参数（由格子大小推出来），仍然置灰。
            void SyncPixelColoring(bool animate)
            {
                SetRowShown(paletteOverrideRow, PixelSelected(), animate);
            }
            _syncPixelColoring = () => SyncPixelColoring(animate: true);
            SyncPixelColoring(animate: false);

            barsSection.Children.Add(MakeCheckRow(_loc["MediaProp.ShowDivider"], media.ShowDivider,
                v => { media.ShowDivider = v; Save(media); }));
            barsSection.Children.Add(MakeCheckRow(_loc["MediaProp.ShowTrackInfo"], media.ShowTrackInfo,
                v => { media.ShowTrackInfo = v; Save(media); }));
            barsSection.Children.Add(MakeCheckRow(_loc["MediaProp.ShowControls"], media.ShowControls,
                v => { media.ShowControls = v; Save(media); }));
            root.Children.Add(barsSection);
        }
        else
        {
            var vinylSection = MakeSection(_loc["MediaProp.Section.Vinyl"]);
            vinylSection.Children.Add(MakeSliderRow(_loc["MediaProp.SpinSpeed"], 2, 20, 1,
                media.VinylSpinSeconds, v => { media.VinylSpinSeconds = v; Save(media); }));
            vinylSection.Children.Add(MakeCheckRow(_loc["MediaProp.ShowVinylTrackPanel"], media.ShowVinylTrackPanel,
                v => { media.ShowVinylTrackPanel = v; Save(media); }));
            vinylSection.Children.Add(MakeCheckRow(_loc["MediaProp.ShowControls"], media.ShowControls,
                v => { media.ShowControls = v; Save(media); }));
            // 没有 SMTC 缩略图的播放器（网易云）→ 读它自己的播放队列缓存拿封面链接并下载
            vinylSection.Children.Add(MakeCheckRow(_loc["MediaProp.FetchCover"], media.FetchCover,
                v => { media.FetchCover = v; Save(media); }));
            vinylSection.Children.Add(new TextBlock
            {
                Text = _loc["MediaProp.FetchCoverHint"],
                FontSize = 10,
                Foreground = (Brush)FindResource("Brush.Text.Tertiary"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
            });
            root.Children.Add(vinylSection);
        }

        SetFieldRoot(root);
        ApplyTileGating(media.TileMode);
    }

    /// <summary>「跟随的应用」下拉：自动 / 具体的 SMTC 会话。
    /// 列表是打开面板那一刻的快照（会话会变，实时刷新会让下拉乱跳；重开面板即刷新）。
    /// 这一行用**上下排布**（标签 → 下拉 → 提示），下拉要占满宽度 —— 会话名字可能很长，
    /// 用「左控件右提示」那种横排会被提示文字挤成一小条。</summary>
    FrameworkElement MakeFollowSessionRow(DesktopMediaPlayer media)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };

        stack.Children.Add(new TextBlock
        {
            Text = _loc["MediaProp.FollowSession"],
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            Margin = new Thickness(0, 0, 0, 4),
        });

        var combo = ComboBoxHelper.Create();
        combo.HorizontalAlignment = HorizontalAlignment.Stretch;
        combo.MinWidth = 140;

        // 面板可能是第一个碰到播放器的地方（没开过组件窗时服务还没接到 SMTC）——
        // 这里叫一下懒启动，列表里至少能尽快看到会话。
        // ponytail 2026-11-14(媒体消费者计数): 用 AcquireConsumer 替代裸 EnsureStarted,
        // 与 Unloaded / 换离播放器目标时的 ReleaseMediaConsumer 配对。
        IReadOnlyList<MediaSessionChoice> choices = Array.Empty<MediaSessionChoice>();
        bool suppress = false;   // 程序改 SelectedIndex 时不写模型

        // 每次展开下拉都重新读一遍系统会话：会话随时会变（换 app / 开始播放），
        // 只在打开面板时读一次的话，用户必须"关掉设置界面再打开"才看得到新会话。
        void Rebuild()
        {
            AcquireMediaConsumer();
            var list = MediaSessionService.Instance.ListSessions();
            string current = media.FollowSession ?? "";

            suppress = true;
            try
            {
                combo.Items.Clear();
                combo.Items.Add(_loc["MediaProp.FollowAuto"]);
                int selected = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    var c = list[i];
                    combo.Items.Add($"{c.AppLabel}{(c.IsPlaying ? " · " + _loc["MediaProp.FollowPlaying"] : "")}");
                    if (string.Equals(c.Aumid, current, StringComparison.OrdinalIgnoreCase))
                        selected = i + 1;
                }
                // 存着的那个应用当前没有会话（没开 / 没在放）→ 补一项，别让用户以为自己没设置过
                if (selected == 0 && current.Length > 0)
                {
                    combo.Items.Add($"{MediaSessionService.FriendlyAppLabel(current)} · {_loc["MediaProp.FollowMissing"]}");
                    selected = combo.Items.Count - 1;
                }
                choices = list;
                combo.SelectedIndex = selected;
            }
            finally
            {
                suppress = false;
            }
        }

        combo.DropDownOpened += (_, _) => Rebuild();
        combo.SelectionChanged += (_, _) =>
        {
            if (suppress) return;
            int idx = combo.SelectedIndex;
            if (idx <= 0)
            {
                media.FollowSession = "";
            }
            else if (idx - 1 < choices.Count)
            {
                media.FollowSession = choices[idx - 1].Aumid;
                // 互斥：跟随具体应用 = 放弃插件数据源。两个源同时生效会让「当前曲目」
                // 到底来自哪边不可预期（播放器运行时按「跟随优先」兜底，但设置本身不该打架）。
                media.DataSourceKey = "";
            }
            else
            {
                return;   // "当前没有会话"那一项：保留原设置，别替用户清掉
            }
            Save(media);
            // 预览回调之外再保底推一次：改完立刻生效，不用关掉设置界面再打开
            (Application.Current as App)?.WidgetService?
                .GetMediaPlayerWindow(media.Id)?.RefreshFollow();
        };

        Rebuild();

        stack.Children.Add(combo);
        return stack;
    }

    /// <summary>
    /// 「数据源」下拉：系统媒体会话 / 各已加载插件注册的媒体源（API v4）。
    /// 第一项 Tag=""（系统会话），插件项 Tag 为 <c>&lt;pluginId&gt;/&lt;sourceId&gt;</c>。
    /// 与「跟随的应用」互斥：选了插件源就清空跟随应用，反之亦然。
    /// 列表是打开面板那一刻的快照；插件在面板打开期间被禁用时，下拉重开即少一项，
    /// 存着的 key 找不到就回到「系统媒体会话」（下次重建面板时生效）。
    /// </summary>
    FrameworkElement MakeMediaDataSourceRow(DesktopMediaPlayer media)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };

        stack.Children.Add(new TextBlock
        {
            Text = _loc["MediaProp.DataSource"],
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            Margin = new Thickness(0, 0, 0, 4),
        });

        var combo = ComboBoxHelper.Create();
        combo.HorizontalAlignment = HorizontalAlignment.Stretch;
        combo.MinWidth = 140;
        bool suppress = false;   // 程序改 SelectedIndex 时不写模型

        void Rebuild()
        {
            var sources = PluginIntegrationService.Instance.MediaSources;
            string current = media.DataSourceKey ?? "";

            suppress = true;
            try
            {
                combo.Items.Clear();
                combo.Items.Add(new ComboBoxItem
                {
                    Content = _loc["MediaProp.DataSource.System"],
                    Tag = "",
                });
                int selected = 0;
                foreach (var entry in sources)
                {
                    var key = PluginIntegrationService.Instance.KeyOf(entry);
                    combo.Items.Add(new ComboBoxItem
                    {
                        Content = entry.DisplayName + " · " + entry.PluginDisplayName,
                        Tag = key,
                    });
                    if (string.Equals(key, current, StringComparison.Ordinal))
                        selected = combo.Items.Count - 1;
                }
                combo.SelectedIndex = selected;
            }
            finally
            {
                suppress = false;
            }
        }

        combo.DropDownOpened += (_, _) => Rebuild();
        combo.SelectionChanged += (_, _) =>
        {
            if (suppress) return;
            if (combo.SelectedItem is not ComboBoxItem item) return;
            var key = item.Tag as string ?? "";
            media.DataSourceKey = key;
            // 互斥：选了插件数据源 = 放弃「跟随的应用」；回系统会话时别动跟随设置（用户可能只是想取消插件源）。
            if (key.Length > 0) media.FollowSession = "";
            Save(media);
            // 预览回调之外再保底推一次：改完立刻切源，不用关掉设置界面再打开
            (Application.Current as App)?.WidgetService?
                .GetMediaPlayerWindow(media.Id)?.RefreshDataSource();
        };

        Rebuild();
        _mediaDataSourceCombo = combo;   // 自测台断言用（见 DebugMediaDataSourceItemCount）

        stack.Children.Add(combo);
        stack.Children.Add(new TextBlock
        {
            Text = _loc["MediaProp.DataSource.Hint"],
            FontSize = 10,
            Foreground = (Brush)FindResource("Brush.Text.Tertiary"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
        });
        return stack;
    }

    /// <summary>律动来源：真频谱 / 模拟 —— 与「圆角/尖角」同一套 Segmented（滑块高亮会滑过去）。</summary>
    FrameworkElement MakeBarsSourceRow(string value, Action<string> onChange)    {
        var seg = new Segmented
        {
            Margin = new Thickness(0, 4, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        seg.Items.Add(new SegmentItem { Text = _loc["MediaProp.SourceSpectrum"] });
        seg.Items.Add(new SegmentItem { Text = _loc["MediaProp.SourceSimulated"] });
        seg.SelectedIndex = value == "Simulated" ? 1 : 0;
        seg.SelectedIndexChanged += (_, _) =>
            onChange(seg.SelectedIndex == 1 ? "Simulated" : "Spectrum");
        return MakeRowWithHint(seg, _loc["MediaProp.Source"]);
    }

    /// <summary>三段式单选（单色 / 渐变 / 自动换色），复用 Segmented 控件。</summary>
    FrameworkElement MakeColorModeRow(string value, Action<string> onChange)
    {
        var seg = new Segmented
        {
            Margin = new Thickness(0, 4, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        seg.Items.Add(new SegmentItem { Text = _loc["MediaProp.ColorModeSingle"] });
        seg.Items.Add(new SegmentItem { Text = _loc["MediaProp.ColorModeGradient"] });
        seg.Items.Add(new SegmentItem { Text = _loc["MediaProp.ColorModeAuto"] });
        seg.SelectedIndex = value switch { "Single" => 0, "Auto" => 2, _ => 1 };
        seg.SelectedIndexChanged += (_, _) =>
            onChange(seg.SelectedIndex switch { 0 => "Single", 2 => "Auto", _ => "Gradient" });
        return MakeRowWithHint(seg, _loc["MediaProp.ColorMode"]);
    }

    // ── Field tree for StickyNote ──
    //
    // ponytail 2026-08-25: rebuilt to the 便签设置 spec (属性字段分类新.txt).
    // Same section structure as the Zone editor.
    void BuildNoteFields(StickyNote note)
    {
        _tileGated.Clear(); // 便签磁贴模式会砍掉标题栏 — 标题栏 section 注册进 _tileGated 门控
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };

        // 开关区（行为）
        var switches = MakeSection(_loc["ZoneProp.Section.Switches"]);
        switches.Children.Add(MakeCheckRow(_loc["NoteProp.Pinned"], note.PinnedTop,
            v => { note.PinnedTop = v; Save(note); }));
        switches.Children.Add(MakeCheckRow(_loc["ZoneProp.TileMode"], note.TileMode,
            v => { note.TileMode = v; Save(note); }));
        switches.Children.Add(MakeCheckRowWithSideBtn(_loc["ZoneProp.RestoreButton"], note.EnableRestoreButton,
            v => { note.EnableRestoreButton = v; Save(note); },
            _loc["Motion.SettingsEllipsis"], _ => OpenMotionDialog(note, () => BuildNoteFields(note))));
        switches.Children.Add(MakeCheckRow(_loc["Motion.HoverAutoExpand"], note.HoverAutoExpand,
            v => { note.HoverAutoExpand = v; Save(note); }));
        // ponytail 2026-08-30: 「固定位置打开」— 快捷键唤出定位开关,默认关(= 按便签
        // 自己的位置打开)。开 = 历史行为,固定落在聚焦显示器正中央。
        switches.Children.Add(MakeCheckRow(_loc["NoteProp.OpenAtFixedPosition"], note.OpenAtFixedPosition,
            v => { note.OpenAtFixedPosition = v; Save(note); }));
        switches.Children.Add(MakeCornerStyleRow(note.CornerRadius > 0, rounded =>
        {
            note.CornerRadius = rounded ? (note.CornerRadius > 0 ? note.CornerRadius : 10) : 0;
            Save(note);
        }));
        root.Children.Add(switches);

        // 基本
        var basic = MakeSection(_loc["ZoneProp.Section.Basic"]);
        basic.Children.Add(MakeNameRow(_loc["NoteProp.Name"], note.Title,
            v => { note.Title = v ?? ""; Save(note); }));
        basic.Children.Add(MakeColorRow(_loc["NoteProp.NameColor"], note.TitleTextColor,
            v => { note.TitleTextColor = v; Save(note); }));
        basic.Children.Add(MakeIconRow(_loc["ZoneProp.Icon"], note.IconChar,
            v => { note.IconChar = v; Save(note); }, Helpers.IconGlyph.Sticky));
        basic.Children.Add(MakeColorRow(_loc["ZoneProp.IconColor"],
            string.IsNullOrEmpty(note.IconColor) ? "#FFFFFF" : note.IconColor,
            v => { note.IconColor = v; Save(note); }));
        var sizeGrid = MakeSizeGrid(
            note.Width, v => { note.Width = v; Save(note); },
            note.Height, v => { note.Height = v; Save(note); });
        basic.Children.Add(sizeGrid);
        var widthBox = (TextBox)((Grid)sizeGrid.Children[0]).Children[1];
        var heightBox = (TextBox)((Grid)sizeGrid.Children[1]).Children[1];
        root.Children.Add(basic);

        // 文字(2026-11-28) — 便签正文的「文档样式」:字号 / 文字颜色 / 透明度。
        // 没被单独设置过格式的文字全部跟随这里;单独改过格式的文字保持自己的值。
        var text = MakeSection(_loc["NoteProp.Section.Text"]);
        text.Children.Add(MakeTextRow(_loc["NoteProp.FontSize"],
            note.FontSize.ToString("0.#", CultureInfo.InvariantCulture),
            v =>
            {
                if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    && d >= 6 && d <= 200)
                {
                    note.FontSize = d;
                    Save(note);
                }
            }));
        text.Children.Add(MakeColorRow(_loc["NoteProp.TextColor"], note.TextColor,
            v => { note.TextColor = v; Save(note); }, () => note.TextColor));
        text.Children.Add(MakeSliderRow(_loc["NoteProp.TextOpacity"], 0, 100, 5,
            ParsePercent(note.TextColor, 100),
            p => { note.TextColor = SetPercent(note.TextColor, p, "E0E0E0"); Save(note); }));
        root.Children.Add(text);

        // 标题栏
        var tb = MakeSection(_loc["ZoneProp.Section.TitleBar"]);
        tb.Children.Add(MakeCheckRow(_loc["ZoneProp.TitleBarFillIndependent"], note.TitleBarFillIndependent,
            v => { note.TitleBarFillIndependent = v; Save(note); }));
        tb.Children.Add(MakeColorRow(_loc["ZoneProp.TitleBarColor"], note.TitleBarFillColor,
            v => { note.TitleBarFillColor = v; Save(note); }, () => note.TitleBarFillColor));
        tb.Children.Add(MakeSliderRow(_loc["ZoneProp.TitleBarOpacity"], 0, 100, 5,
            ParsePercent(note.TitleBarFillColor, 6),
            p => { note.TitleBarFillColor = SetPercent(note.TitleBarFillColor, p, "FFFFFF"); Save(note); }));
        tb.Children.Add(MakeColorRow(_loc["ZoneProp.ButtonColor"], note.ButtonColor,
            v => { note.ButtonColor = v; Save(note); }));
        tb.Children.Add(MakeSliderRow(_loc["ZoneProp.ButtonOpacity"], 5, 100, 5,
            note.ControlOpacity,
            v => { note.ControlOpacity = v; Save(note); }));
        root.Children.Add(tb);
        _tileGated.Add(tb); // 磁贴模式 = 砍掉标题栏 → 标题栏 section 整组禁用

        // 边框与填充
        var bf = MakeSection(_loc["ZoneProp.Section.BorderFill"]);
        bf.Children.Add(MakeTextRow(_loc["ZoneProp.BorderThickness"], note.BorderThickness.ToString("0.0", CultureInfo.InvariantCulture),
            v => { if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { note.BorderThickness = d; Save(note); } }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.BorderColor"], note.BorderColor,
            v => { note.BorderColor = v; Save(note); }, () => note.BorderColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.BorderOpacity"], 0, 100, 5,
            ParsePercent(note.BorderColor, 25),
            p => { note.BorderColor = SetPercent(note.BorderColor, p, "FFFFFF"); Save(note); }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.FillColor"], note.FillColor,
            v => { note.FillColor = v; Save(note); }, () => note.FillColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.FillOpacity"], 0, 100, 5,
            ParsePercent(note.FillColor, 8),
            p => { note.FillColor = SetPercent(note.FillColor, p, "000000"); Save(note); }));
        root.Children.Add(bf);

        // 液态玻璃
        var lg = MakeSection(_loc["ZoneProp.Section.LiquidGlass"]);
        lg.Children.Add(MakeCheckRowWithSideBtn(_loc["ZoneProp.LiquidGlass"], note.EnableLiquidGlass,
            v => { note.EnableLiquidGlass = v; Save(note); },
            _loc["ZoneProp.LiquidGlassSettingsEllipsis"], _ => OpenLiquidGlassDialog(note)));
        root.Children.Add(lg);

        // 背景图片
        var bg = MakeSection(_loc["ZoneProp.Section.BgImage"]);
        bg.Children.Add(MakeBgImageRow("", new BgImageBinding
        {
            GetPath = () => note.BackgroundImagePath,
            SetPath = v => note.BackgroundImagePath = v ?? "",
            GetOpacity = () => note.BackgroundImageOpacity,
            SetOpacity = v => note.BackgroundImageOpacity = v,
            GetZoom = () => note.BgImageZoom,
            SetZoom = v => note.BgImageZoom = v,
            GetOffsetX = () => note.BgImageOffsetX,
            SetOffsetX = v => note.BgImageOffsetX = v,
            GetOffsetY = () => note.BgImageOffsetY,
            SetOffsetY = v => note.BgImageOffsetY = v,
            GetWidth = () => note.Width, GetHeight = () => note.Height,
            CropShape = "Rectangle",
            // 便签两行标题栏(28 标题行 + 28 字体工具栏)：内部 28px 分界，共 56px。
            TitleBarHeight = 56,
            TitleBarInnerDividerHeights = new[] { 28.0 },
            OnSave = () => Save(note),
            SetZoneSize = (w, h) =>
            {
                note.Width = w; note.Height = h; Save(note);
                widthBox.Text = w.ToString("0.##", CultureInfo.InvariantCulture);
                heightBox.Text = h.ToString("0.##", CultureInfo.InvariantCulture);
            },
        }));
        root.Children.Add(bg);

        SetFieldRoot(root);
    }

    // ── Field tree for PanelConfig ──
    //
    // ponytail 2026-08-25: rebuilt to the 面板设置 spec (属性字段分类新.txt).
    // Same section structure as the Zone editor.
    void BuildPanelFields(PanelConfig p)
    {
        _tileGated.Clear(); // 面板无磁贴模式 — 清掉上一目标的标题栏引用
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };

        // 开关区 — 左 = 圆角/尖角,右(中部) = 面板弹出动效设置按钮。
        var switches = MakeSection(_loc["ZoneProp.Section.Switches"]);
        var cornerRow = MakeCornerStyleRow(p.PanelCornerRadius > 0, rounded =>
        {
            p.PanelCornerRadius = rounded ? (p.PanelCornerRadius > 0 ? p.PanelCornerRadius : 10) : 0;
            Save(p);
        });
        var motionBtn = MakeSideButton(_loc["Motion.SettingsEllipsis"], _ => OpenPanelPopupMotionDialog(p));
        var switchRow = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        switchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        switchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(cornerRow, 0);
        Grid.SetColumn(motionBtn, 1);
        motionBtn.VerticalAlignment = VerticalAlignment.Center;
        switchRow.Children.Add(cornerRow);
        switchRow.Children.Add(motionBtn);
        switches.Children.Add(switchRow);
        root.Children.Add(switches);

        // 基本
        var basic = MakeSection(_loc["ZoneProp.Section.Basic"]);
        var sizeGrid = MakeSizeGrid(
            p.PanelWidth, v => { p.PanelWidth = v; Save(p); },
            p.PanelHeight, v => { p.PanelHeight = v; Save(p); });
        basic.Children.Add(sizeGrid);
        var widthBox = (TextBox)((Grid)sizeGrid.Children[0]).Children[1];
        var heightBox = (TextBox)((Grid)sizeGrid.Children[1]).Children[1];
        root.Children.Add(basic);

        // 标题栏
        var tb = MakeSection(_loc["ZoneProp.Section.TitleBar"]);
        tb.Children.Add(MakeCheckRow(_loc["ZoneProp.TitleBarFillIndependent"], p.PanelTitleBarFillIndependent,
            v => { p.PanelTitleBarFillIndependent = v; Save(p); }));
        tb.Children.Add(MakeColorRow(_loc["ZoneProp.TitleBarColor"], p.PanelTitleBarFillColor,
            v => { p.PanelTitleBarFillColor = v; Save(p); }, () => p.PanelTitleBarFillColor));
        tb.Children.Add(MakeSliderRow(_loc["ZoneProp.TitleBarOpacity"], 0, 100, 5,
            ParsePercent(p.PanelTitleBarFillColor, 6),
            pct => { p.PanelTitleBarFillColor = SetPercent(p.PanelTitleBarFillColor, pct, "FFFFFF"); Save(p); }));
        tb.Children.Add(MakeColorRow(_loc["ZoneProp.ButtonColor"], p.PanelButtonColor,
            v => { p.PanelButtonColor = v; Save(p); }));
        tb.Children.Add(MakeSliderRow(_loc["ZoneProp.ButtonOpacity"], 5, 100, 5,
            p.PanelControlOpacity,
            v => { p.PanelControlOpacity = v; Save(p); }));
        root.Children.Add(tb);

        // 边框与填充
        var bf = MakeSection(_loc["ZoneProp.Section.BorderFill"]);
        bf.Children.Add(MakeTextRow(_loc["ZoneProp.BorderThickness"], p.PanelBorderThickness.ToString("0.0", CultureInfo.InvariantCulture),
            v => { if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { p.PanelBorderThickness = d; Save(p); } }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.BorderColor"], p.PanelBorderColor,
            v => { p.PanelBorderColor = v; Save(p); }, () => p.PanelBorderColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.BorderOpacity"], 0, 100, 5,
            ParsePercent(p.PanelBorderColor, 25),
            pct => { p.PanelBorderColor = SetPercent(p.PanelBorderColor, pct, "FFFFFF"); Save(p); }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.FillColor"], p.PanelFillColor,
            v => { p.PanelFillColor = v; Save(p); }, () => p.PanelFillColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.FillOpacity"], 0, 100, 5,
            ParsePercent(p.PanelFillColor, 8),
            pct => { p.PanelFillColor = SetPercent(p.PanelFillColor, pct, "000000"); Save(p); }));
        root.Children.Add(bf);

        // 液态玻璃
        var lg = MakeSection(_loc["ZoneProp.Section.LiquidGlass"]);
        lg.Children.Add(MakeCheckRowWithSideBtn(_loc["ZoneProp.LiquidGlass"], p.PanelEnableLiquidGlass,
            v => { p.PanelEnableLiquidGlass = v; Save(p); },
            _loc["ZoneProp.LiquidGlassSettingsEllipsis"], _ => OpenPanelGlassDialog(p)));
        root.Children.Add(lg);

        // 背景图片
        var bg = MakeSection(_loc["ZoneProp.Section.BgImage"]);
        bg.Children.Add(MakeBgImageRow("", new BgImageBinding
        {
            GetPath = () => p.PanelBackgroundImagePath,
            SetPath = v => p.PanelBackgroundImagePath = v ?? "",
            GetOpacity = () => p.PanelBackgroundImageOpacity,
            SetOpacity = v => p.PanelBackgroundImageOpacity = v,
            GetZoom = () => p.PanelBgImageZoom,
            SetZoom = v => p.PanelBgImageZoom = v,
            GetOffsetX = () => p.PanelBgImageOffsetX,
            SetOffsetX = v => p.PanelBgImageOffsetX = v,
            GetOffsetY = () => p.PanelBgImageOffsetY,
            SetOffsetY = v => p.PanelBgImageOffsetY = v,
            GetWidth = () => p.PanelWidth, GetHeight = () => p.PanelHeight,
            CropShape = "Rectangle",
            TitleBarHeight = 44,
            OnSave = () => Save(p),
            SetZoneSize = (w, h) =>
            {
                p.PanelWidth = w; p.PanelHeight = h; Save(p);
                widthBox.Text = w.ToString("0.##", CultureInfo.InvariantCulture);
                heightBox.Text = h.ToString("0.##", CultureInfo.InvariantCulture);
            },
        }));
        root.Children.Add(bg);

        // 主体内容 — 替代原「主体内容颜色自适应」的固定色 + 透明度。
        root.Children.Add(BuildBodyContentSection(
            () => p.PanelTextColor, v => p.PanelTextColor = v, () => Save(p)));

        SetFieldRoot(root);
    }

    // ── 分区坞（PluginZoneBar）──
    //
    // 分区坞是宿主侧组件，不是分区：字段集只有《组件插件-初步方案》§6 的
    // 「基本 / 行为 / 外观 / 液态玻璃」四节，没有宽/高、磁贴、标题栏、图标。
    // 预设卡在 v1.2.3 接入：独立 PresetKind.PluginZoneBar + Presets/PluginZoneBars。
    // 状态区（顶部绿色词条那一行）按 2026-11-07 修复要求只留「位置」「展开方式」两项。

    void BuildZoneBayFields(PluginZoneBar bar)
    {
        _tileGated.Clear();
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };

        var basic = MakeSection(_loc["ZoneBay.Prop.Basic"]);
        basic.Children.Add(MakeNameRow(_loc["ZoneBay.Name"], bar.Name, v =>
        {
            bar.Name = (v ?? "").Trim();
            Save(bar);
        }));
        root.Children.Add(basic);

        var behavior = MakeSection(_loc["ZoneBay.Prop.Behavior"]);
        behavior.Children.Add(MakeZoneBayEdgeRow(bar));
        behavior.Children.Add(MakeZoneBayModeRow(bar));
        // 多显示器才给「贴在哪块屏」；单屏时这一行没有意义。
        if (MonitorHelper.MonitorCount() > 1)
            behavior.Children.Add(MakeZoneBayMonitorRow(bar));
        behavior.Children.Add(MakeCheckRow(_loc["ZoneBay.Prop.AutoHide"], bar.AutoHide,
            v => { bar.AutoHide = v; Save(bar); }));
        behavior.Children.Add(MakeCheckRow(_loc["ZoneBay.Prop.HoverExpand"], bar.ExpandOnHover,
            v => { bar.ExpandOnHover = v; Save(bar); }));
        behavior.Children.Add(MakeCheckRow(_loc["ZoneBay.Prop.RestoreButton"], bar.EnableRestoreButton,
            v =>
            {
                bar.EnableRestoreButton = v;
                // 关掉可恢复按钮时如果正缩着，先恢复整条坞（否则用户找不到它）。
                if (!v) bar.IsCollapsed = false;
                Save(bar);
            }));
        root.Children.Add(behavior);

        var style = MakeSection(_loc["ZoneBay.Prop.Style"]);
        style.Children.Add(MakeColorRow(_loc["ZoneBay.Prop.Fill"], bar.FillColor,
            v => { bar.FillColor = v; Save(bar); }));
        style.Children.Add(MakeSliderRow(_loc["ZoneBay.Prop.FillOpacity"], 0, 100, 5,
            bar.FillOpacity * 100, v => { bar.FillOpacity = v / 100.0; Save(bar); }));
        style.Children.Add(MakeColorRow(_loc["ZoneBay.ChipFill"], bar.ChipFillColor,
            v => { bar.ChipFillColor = v; Save(bar); }));
        style.Children.Add(MakeSliderRow(_loc["ZoneBay.Prop.Opacity"], 0, 100, 5,
            bar.ChipOpacity * 100, v => { bar.ChipOpacity = v / 100.0; Save(bar); }));
        style.Children.Add(MakeZoneBayIconFillRow(bar));
        style.Children.Add(MakeColorRow(_loc["ZoneBay.Prop.Border"], bar.BorderColor,
            v => { bar.BorderColor = v; Save(bar); }));
        style.Children.Add(MakeSliderRow(_loc["ZoneBay.Prop.BorderThickness"], 0, 4, 1,
            bar.BorderThickness, v => { bar.BorderThickness = v; Save(bar); }, integer: false));
        style.Children.Add(MakeSliderRow(_loc["ZoneBay.Prop.Corner"], 0, 24, 1,
            bar.CornerRadius, v => { bar.CornerRadius = (int)Math.Round(v); Save(bar); }));
        root.Children.Add(style);

        var glass = MakeSection(_loc["ZoneProp.Section.LiquidGlass"]);
        glass.Children.Add(MakeCheckRowWithSideBtn(_loc["ZoneProp.LiquidGlass"], bar.EnableLiquidGlass,
            v => { bar.EnableLiquidGlass = v; Save(bar); },
            _loc["ZoneProp.LiquidGlassSettingsEllipsis"], _ => OpenZoneBayGlassDialog(bar)));
        root.Children.Add(glass);

        root.Children.Add(new TextBlock
        {
            Text = _loc["ZoneBay.Prop.NoReflection"],
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Tertiary"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        });

        SetFieldRoot(root);
    }

    /// <summary>状态区：显示 / 锁定两个开关 + 删除按钮 + 所属插件词条。</summary>
    void BuildPluginWidgetStatus(PluginWidget widget)
    {
        var row1 = new DockPanel { LastChildFill = false };
        _statusVisibleCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Visible"], widget.IsVisible,
            on => ApplyPluginWidgetVisibility(widget, on));
        _statusLockCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Locked"], widget.IsLocked,
            on => ApplyPluginWidgetLock(widget, on));
        StatusHost.Children.Add(row1);

        AddDeleteRow(_loc["Plugin.DeleteWidget"], widget);

        var chips = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 10, 0, 0),
        };
        var kindLabel = PluginService.Instance.GetRecord(widget.PluginId)?.KindValue.I18nKey();
        if (kindLabel != null) chips.Children.Add(MakeStatusChip(_loc[kindLabel], true));
        chips.Children.Add(MakeStatusChip(widget.PluginId, true));
        StatusHost.Children.Add(chips);
    }

    /// <summary>显示/隐藏：与窗口右键菜单、插件管理页走同一条服务路径。</summary>
    static void ApplyPluginWidgetVisibility(PluginWidget widget, bool visible)
    {
        var service = PluginService.Instance;
        if (visible) service.ShowWidget(widget);
        else service.HideWidget(widget);
    }

    /// <summary>锁定：真锁窗口拖动与缩放手柄（服务层还会在窗口上刷新菜单文案）。</summary>
    static void ApplyPluginWidgetLock(PluginWidget widget, bool locked)
    {
        widget.IsLocked = locked;
        PluginService.Instance.GetWindow(widget.Id)?.RefreshAppearance();
        PluginService.Instance.SaveWidgets();
    }

    /// <summary>
    /// 插件组件的字段树。插件只负责内容，窗口外观全部由宿主负责，所以这里和内置组件
    /// 是同一套语义；字段集受 SDK 的 <see cref="PluginWidget"/> 限制（扁平结构）。
    /// 预设卡在 v1.2.3 接入：独立 PresetKind.PluginWidget + Presets/PluginWidgets，
    /// 载荷只含宽高 + 外观 + 玻璃/材质 + 磁贴（位置/隐藏/锁定/插件私有设置不进预设）。
    /// </summary>
    void BuildPluginWidgetFields(PluginWidget widget)
    {
        _tileGated.Clear();
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };

        var switches = MakeSection(_loc["ZoneProp.Section.Switches"]);
        // 锁定只在顶部状态区出现一次（与分区/便签一致），这里不重复。
        switches.Children.Add(MakeCheckRow(_loc["ZoneProp.TileMode"], widget.TileMode,
            v => { widget.TileMode = v; Save(widget); }));
        switches.Children.Add(MakeCheckRow(_loc["ZoneProp.RestoreButton"], widget.EnableRestoreButton,
            v => { widget.EnableRestoreButton = v; Save(widget); }));
        root.Children.Add(switches);

        var layout = MakeSection(_loc["ZoneProp.Section.Basic"]);
        layout.Children.Add(MakeSliderRow(_loc["ZoneProp.Width"], 120, 1200, 10, widget.Width,
            v => { widget.Width = Math.Round(v); Save(widget); }));
        layout.Children.Add(MakeSliderRow(_loc["ZoneProp.Height"], 80, 900, 10, widget.Height,
            v => { widget.Height = Math.Round(v); Save(widget); }));
        root.Children.Add(layout);

        var bf = MakeSection(_loc["ZoneProp.Section.BorderFill"]);
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.FillColor"], widget.FillColor,
            v => { widget.FillColor = v; Save(widget); }, () => widget.FillColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.FillOpacity"], 0, 100, 5,
            ParsePercent(widget.FillColor, 3),
            p => { widget.FillColor = SetPercent(widget.FillColor, p, "000000"); Save(widget); }));
        bf.Children.Add(MakeColorRow(_loc["ZoneProp.BorderColor"], widget.BorderColor,
            v => { widget.BorderColor = v; Save(widget); }, () => widget.BorderColor));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.BorderOpacity"], 0, 100, 5,
            ParsePercent(widget.BorderColor, 25),
            p => { widget.BorderColor = SetPercent(widget.BorderColor, p, "FFFFFF"); Save(widget); }));
        bf.Children.Add(MakeTextRow(_loc["ZoneProp.BorderThickness"],
            widget.BorderThickness.ToString("0.0", CultureInfo.InvariantCulture),
            v =>
            {
                if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                {
                    widget.BorderThickness = Math.Clamp(d, 0, 8);
                    Save(widget);
                }
            }));
        bf.Children.Add(MakeSliderRow(_loc["ZoneProp.RoundedCorners"], 0, 32, 1, widget.CornerRadius,
            v => { widget.CornerRadius = (int)Math.Round(v); Save(widget); }));
        root.Children.Add(bf);

        var opacity = MakeSection(_loc["ZoneProp.Section.Appearance"]);
        opacity.Children.Add(MakeSliderRow(_loc["PluginWidget.Prop.Opacity"], 20, 100, 5,
            Math.Clamp(widget.Opacity, 0.2, 1.0) * 100,
            v => { widget.Opacity = Math.Clamp(v / 100.0, 0.2, 1.0); Save(widget); }));
        root.Children.Add(opacity);

        var glass = MakeSection(_loc["ZoneProp.Section.LiquidGlass"]);
        glass.Children.Add(MakeCheckRowWithSideBtn(_loc["ZoneProp.LiquidGlass"], widget.EnableAcrylic,
            v => { widget.EnableAcrylic = v; Save(widget); },
            _loc["ZoneProp.LiquidGlassSettingsEllipsis"], _ => OpenPluginWidgetGlassDialog(widget)));
        root.Children.Add(glass);

        root.Children.Add(new TextBlock
        {
            Text = _loc["PluginWidget.Prop.Hint"],
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Tertiary"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        });

        SetFieldRoot(root);
    }

    /// <summary>插件组件的液态玻璃设置（与分区/分区坞同一套对话框，只是回写字段不同）。</summary>
    void OpenPluginWidgetGlassDialog(PluginWidget widget)
    {
        var owner = CachedOwner ?? Window.GetWindow(this);
        if (owner == null) return;

        int blur = widget.GlassBlurAmount;
        int tint = widget.GlassTintOpacity;
        int lum = widget.GlassTintLuminosity;
        string mode = widget.GlassColorMode;
        string material = widget.GlassMaterial;
        // 取消回滚用：预览会直接改到模型上。
        int oldBlur = blur, oldTint = tint, oldLum = lum;
        string oldMode = mode, oldMaterial = material;
        var chinese = _loc.CurrentLanguage == "zh";

        var ok = AcrylicHelper.ShowLiquidGlassDialog(owner, _loc["ZoneProp.Section.LiquidGlass"],
            ref blur, ref tint, ref lum, ref mode, ref material, chinese,
            (b, t, l, c, m) =>
            {
                widget.GlassBlurAmount = b;
                widget.GlassTintOpacity = t;
                widget.GlassTintLuminosity = l;
                widget.GlassColorMode = c;
                widget.GlassMaterial = m;
                Save(widget);
            });

        if (!ok)
        {
            widget.GlassBlurAmount = oldBlur;
            widget.GlassTintOpacity = oldTint;
            widget.GlassTintLuminosity = oldLum;
            widget.GlassColorMode = oldMode;
            widget.GlassMaterial = oldMaterial;
            Save(widget);
        }
    }

    /// <summary>状态区，与分区/挂件同一套排布：第一行「显示」滑动开关（坞没有锁定态），
    /// 第二行删除按钮，最后一行才是「位置 · 展开方式」只读词条。</summary>
    void BuildZoneBayStatus(PluginZoneBar bar)
    {
        var row1 = new DockPanel { LastChildFill = false };
        _statusVisibleCb = AddStatusSwitch(row1, _loc["PropertyPanel.Status.Visible"], bar.IsVisible,
            on => ZoneBayService.Instance.SetVisible(bar, on));
        StatusHost.Children.Add(row1);

        AddDeleteRow(_loc["ZoneBay.Menu.Delete"], bar);

        _zoneBayStatusChips = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 0),
        };
        StatusHost.Children.Add(_zoneBayStatusChips);
        RefreshZoneBayChips(bar);
    }

    /// <summary>只重刷最后那行状态词条（改吸附边/展开方式后立即跟上，不重建开关）。</summary>
    void RefreshZoneBayChips(PluginZoneBar bar)
    {
        if (_zoneBayStatusChips == null) return;
        _zoneBayStatusChips.Children.Clear();
        _zoneBayStatusChips.Children.Add(MakeStatusChip(_loc[ZoneBayEdges.I18nKey(bar.Edge)], true));
        _zoneBayStatusChips.Children.Add(MakeStatusChip(
            _loc[bar.NormalizedExpandMode == ZoneBayExpandModes.Original
                ? "ZoneBay.Prop.Mode.Original" : "ZoneBay.Prop.Mode.Strip"], true));
    }

    /// <summary>「吸附位置」四段。切边前先收起正在展开的分区，避免窗口还悬在旧边上。</summary>
    FrameworkElement MakeZoneBayEdgeRow(PluginZoneBar bar)
    {
        int selected = bar.NormalizedEdge switch
        {
            ZoneBayEdges.Top => 0,
            ZoneBayEdges.Left => 2,
            ZoneBayEdges.Right => 3,
            _ => 1,
        };
        return MakeSegmentedField(_loc["ZoneBay.Prop.Edge"], new[]
        {
            _loc["ZoneBay.Edge.Top"], _loc["ZoneBay.Edge.Bottom"],
            _loc["ZoneBay.Edge.Left"], _loc["ZoneBay.Edge.Right"],
        }, selected, index =>
        {
            bar.Edge = index switch
            {
                0 => ZoneBayEdges.Top,
                2 => ZoneBayEdges.Left,
                3 => ZoneBayEdges.Right,
                _ => ZoneBayEdges.Bottom,
            };
            ZoneBayService.Instance.CollapseAll();
            Save(bar);
            RefreshStatusArea();
        });
    }

    /// <summary>「展开方式」两段：长条展开 / 原始展开。</summary>
    FrameworkElement MakeZoneBayModeRow(PluginZoneBar bar)
    {
        int selected = bar.NormalizedExpandMode == ZoneBayExpandModes.Original ? 1 : 0;
        return MakeSegmentedField(_loc["ZoneBay.Prop.ExpandMode"], new[]
        {
            _loc["ZoneBay.Prop.Mode.Strip"], _loc["ZoneBay.Prop.Mode.Original"],
        }, selected, index =>
        {
            bar.ExpandMode = index == 1 ? ZoneBayExpandModes.Original : ZoneBayExpandModes.Strip;
            // 换展开方式对正在展开的那个不生效，直接收回，下次点击用新方式。
            ZoneBayService.Instance.CollapseAll();
            Save(bar);
            RefreshStatusArea();
        });
    }

    FrameworkElement MakeZoneBayMonitorRow(PluginZoneBar bar)
    {
        int count = Math.Max(1, MonitorHelper.MonitorCount());
        var panel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(new TextBlock
        {
            Text = _loc["ZoneBay.Prop.Monitor"],
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            Margin = new Thickness(0, 0, 0, 4),
        });
        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        for (int i = 0; i < count; i++)
            combo.Items.Add(new ComboBoxItem
            {
                Content = string.Format(_loc["ZoneBay.Prop.MonitorItem"], i + 1),
                Tag = i,
            });
        combo.SelectedIndex = bar.MonitorIndex >= 0 && bar.MonitorIndex < count ? bar.MonitorIndex : 0;
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not ComboBoxItem item || item.Tag is not int index) return;
            if (bar.MonitorIndex == index) return;
            bar.MonitorIndex = index;
            ZoneBayService.Instance.CollapseAll();
            Save(bar);
        };
        panel.Children.Add(combo);
        return panel;
    }

    /// <summary>图标填充：色板 + 「跟随分区」。空串 = 跟随原分区的图标色（宿主约定）。</summary>
    FrameworkElement MakeZoneBayIconFillRow(PluginZoneBar bar)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var label = new TextBlock
        {
            Text = _loc["ZoneBay.Prop.IconFill"],
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 7, 8, 0),
        };
        string current = bar.IconColor ?? "";
        var swatch = new ColorSwatchButton
        {
            CurrentColor = current,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 7, 0, 0),
        };
        // 拾色器给的是不带 # 的 6 位串（"FF8800"）—— 归一化成 #AARRGGBB 再进模型。
        // 这一行没有透明度滑块，alpha 按不透明走；空串仍然表示「跟随分区」。
        HookDpChange(ColorSwatchButton.CurrentColorProperty, typeof(ColorSwatchButton), swatch,
            () =>
            {
                var merged = MergeAlphaIntoPick(swatch.CurrentColor, current);
                current = merged;
                bar.IconColor = merged;
                Save(bar);
            });
        var follow = MakeSideButton(_loc["ZoneBay.Prop.FollowZone"], _ =>
        {
            bar.IconColor = "";
            swatch.CurrentColor = "";
            Save(bar);
        });
        follow.Margin = new Thickness(8, 4, 0, 0);
        follow.VerticalAlignment = VerticalAlignment.Top;

        Grid.SetColumn(label, 0);
        Grid.SetColumn(swatch, 1);
        Grid.SetColumn(follow, 2);
        follow.HorizontalAlignment = HorizontalAlignment.Left;
        grid.Children.Add(label);
        grid.Children.Add(swatch);
        grid.Children.Add(follow);
        return grid;
    }

    /// <summary>分段选择行：标签在上、`Segmented` 在下（与滑块/数字块同一套间距）。</summary>
    FrameworkElement MakeSegmentedField(string label, IReadOnlyList<string> options, int selected,
        Action<int> onChange)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            Margin = new Thickness(0, 0, 0, 4),
        });
        var seg = new Segmented { SelectedIndex = selected, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var option in options) seg.Items.Add(new SegmentItem { Text = option });
        seg.SelectedIndexChanged += (_, _) =>
        {
            if (seg.SelectedIndex >= 0) onChange(seg.SelectedIndex);
        };
        panel.Children.Add(seg);
        return panel;
    }

    /// <summary>液态玻璃设置：与分区/快捷栏同一个对话框（材质 + 模糊 + 着色 + 亮度），
    /// 预览即时生效、取消回滚。</summary>
    void OpenZoneBayGlassDialog(PluginZoneBar bar)
    {
        var owner = CachedOwner ?? Window.GetWindow(this);
        if (owner == null) return;
        int blur = bar.GlassBlurAmount;
        int tint = bar.GlassTintOpacity;
        int lum = bar.GlassTintLuminosity;
        string mode = bar.GlassColorMode;
        string material = bar.GlassMaterial;
        // 取消时回滚用（预览会直接改到模型上）。
        int oldBlur = blur, oldTint = tint, oldLum = lum;
        string oldMode = mode, oldMaterial = material;
        bool chinese = _loc.CurrentLanguage == "zh";

        var ok = AcrylicHelper.ShowLiquidGlassDialog(owner, _loc["ZoneProp.Section.LiquidGlass"],
            ref blur, ref tint, ref lum, ref mode, ref material, chinese,
            (b, t, l, c, m) =>
            {
                bar.GlassBlurAmount = b;
                bar.GlassTintOpacity = t;
                bar.GlassTintLuminosity = l;
                bar.GlassColorMode = c;
                bar.GlassMaterial = m;
                Save(bar);
            });

        if (ok)
        {
            bar.GlassBlurAmount = blur;
            bar.GlassTintOpacity = tint;
            bar.GlassTintLuminosity = lum;
            bar.GlassColorMode = mode;
            bar.GlassMaterial = material;
        }
        else
        {
            bar.GlassBlurAmount = oldBlur;
            bar.GlassTintOpacity = oldTint;
            bar.GlassTintLuminosity = oldLum;
            bar.GlassColorMode = oldMode;
            bar.GlassMaterial = oldMaterial;
        }
        Save(bar);
    }

    // ── Section + row builders ──

    StackPanel MakeSection(string title)
    {
        var section = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        section.Children.Add(new Border
        {
            Height = 1,
            Background = (Brush)FindResource("Brush.Border.Subtle"),
            Margin = new Thickness(0, 0, 0, 8),
        });
        section.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Brush.Text.Tertiary"),
            Margin = new Thickness(0, 0, 0, 8),
        });
        return section;
    }

    CheckBox MakeCheckRow(string label, bool value, Action<bool> onChange)
    {
        var cb = new CheckBox
        {
            IsChecked = value,
            Margin = new Thickness(0, 2, 0, 2),
            Foreground = (Brush)FindResource("Brush.Text.Primary"),
        };
        cb.SetValue(ContentProperty, label);
        cb.Checked += (_, _) => onChange(true);
        cb.Unchecked += (_, _) => onChange(false);
        return cb;
    }

    FrameworkElement MakeCheckRowWithSideBtn(string label, bool value,
        Action<bool> onChange, string btnText, Action<RoutedEventArgs> onBtnClick)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var cb = new CheckBox
        {
            IsChecked = value,
            Margin = new Thickness(0, 2, 8, 2),
            Foreground = (Brush)FindResource("Brush.Text.Primary"),
        };
        cb.SetValue(ContentProperty, label);
        cb.Checked += (_, _) => onChange(true);
        cb.Unchecked += (_, _) => onChange(false);
        Grid.SetColumn(cb, 0);
        grid.Children.Add(cb);
        var btn = MakeSideButton(btnText, onBtnClick);
        Grid.SetColumn(btn, 1);
        grid.Children.Add(btn);
        return grid;
    }

    /// <summary>行内右侧小字说明 — 把已有控件包成「控件 + 说明文字」的行。
    /// 文字用 Brush.Text.Tertiary（主题自适应），随字段树重建刷新。</summary>
    FrameworkElement MakeRowWithHint(FrameworkElement row, string hint)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(row, 0);
        grid.Children.Add(row);
        var hintText = new TextBlock
        {
            Text = hint,
            FontSize = 10,
            Foreground = (Brush)FindResource("Brush.Text.Tertiary"),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 220,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        Grid.SetColumn(hintText, 1);
        grid.Children.Add(hintText);
        return grid;
    }

    /// <summary>行内右侧的「…」按钮,与 MakeCheckRowWithSideBtn 同款视觉。</summary>
    Button MakeSideButton(string text, Action<RoutedEventArgs> onClick)
    {
        var btn = new Button
        {
            Content = text,
            Margin = new Thickness(0, 2, 0, 2),
            Padding = new Thickness(10, 4, 10, 4),
            Background = (Brush)FindResource("Brush.Bg.Input"),
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            BorderBrush = (Brush)FindResource("Brush.Border.Subtle"),
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand,
            FontSize = 11,
        };
        btn.Click += (_, e) => onClick(e);
        return btn;
    }

    Grid MakeSizeGrid(double width, Action<double> onWidth, double height, Action<double> onHeight)
    {
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var wBlock = MakeNumberSubBlock(_loc["ZoneProp.Width"], width, onWidth);
        Grid.SetColumn(wBlock, 0);
        grid.Children.Add(wBlock);
        var hBlock = MakeNumberSubBlock(_loc["ZoneProp.Height"], height, onHeight);
        Grid.SetColumn(hBlock, 2);
        grid.Children.Add(hBlock);
        return grid;
    }

    /// <summary>
    /// 图标行 — 左半是「预览 + 半宽输入框」，右半是「预设按钮 + 最多 2 字符提示」。
    /// 输入框只承载 emoji（用户手输，MaxLength=2）；原生图标（"@zones" 等）通过预设按钮
    /// 选中后存进模型，输入框显示为空、预览区显示矢量图形。
    /// </summary>
    Grid MakeIconRow(string label, string value, Action<string> onChange, string defaultIcon)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            Margin = new Thickness(0, 0, 0, 4),
        });

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(row, 1);
        grid.Children.Add(row);

        // 左半：预览 + 半宽输入框（原输入框砍一半）。
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        var previewBorder = new Border
        {
            Width = 28, Height = 28,
            CornerRadius = new CornerRadius(6),
            Background = (Brush)FindResource("Brush.Accent.Wash"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        var previewHost = new Grid();
        var previewText = new TextBlock
        {
            FontSize = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("Brush.Text.Primary"),
        };
        var previewPath = new System.Windows.Shapes.Path
        {
            Width = 16, Height = 16,
            Stretch = Stretch.Uniform,
            Stroke = (Brush)FindResource("Brush.Accent"),
            StrokeThickness = 1.5,
            StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        previewHost.Children.Add(previewText);
        previewHost.Children.Add(previewPath);
        previewBorder.Child = previewHost;

        var tb = new TextBox
        {
            Text = IconGlyph.IsNative(value) ? "" : value ?? "",
            MaxLength = 2,
            Background = (Brush)FindResource("Brush.Bg.Input"),
            Foreground = (Brush)FindResource("Brush.Text.Primary"),
            BorderBrush = (Brush)FindResource("Brush.Border.Subtle"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4, 6, 4),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        left.Children.Add(previewBorder);
        left.Children.Add(tb);

        // 右半：预设按钮 + 小字提示。
        var right = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        var presetBtn = MakeSideButton(_loc["ZoneProp.IconPreset"], _ =>
        {
            var owner = CachedOwner ?? Window.GetWindow(this);
            var dlg = new IconPickerDialog { Owner = owner };
            if (dlg.ShowDialog() == true && dlg.SelectedIcon != null)
            {
                var icon = dlg.SelectedIcon;
                tb.Text = IconGlyph.IsNative(icon) ? "" : icon;
                Commit(icon);
            }
        });
        right.Children.Add(presetBtn);
        right.Children.Add(new TextBlock
        {
            Text = _loc["ZoneProp.IconMaxChars"],
            FontSize = 10,
            Foreground = (Brush)FindResource("Brush.Text.Tertiary"),
            Margin = new Thickness(0, 4, 0, 0),
        });

        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        row.Children.Add(left);
        row.Children.Add(right);

        void RefreshPreview(string? icon)
            => IconGlyph.Apply(previewText, previewPath, string.IsNullOrEmpty(icon) ? defaultIcon : icon, (Brush)FindResource("Brush.Accent"), 16);

        void Commit(string icon)
        {
            onChange(icon);
            RefreshPreview(icon);
        }

        RefreshPreview(value);
        tb.LostFocus += (_, _) => Commit(tb.Text);
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(tb.Text); Keyboard.ClearFocus(); } };
        return grid;
    }

    Grid MakeTextRow(string label, string value, Action<string?> onChange, int maxLen = 0)
        => MakeTextRowCore(label, value, onChange, maxLen, out _);

    /// <summary>
    /// 「名称」行:与 <see cref="MakeTextRow"/> 同一套外观/提交语义,额外把输入框登记到
    /// <see cref="_nameBox"/>,这样组件窗口标题栏改名时这里能实时回填(见 SyncNameFromModel)。
    /// </summary>
    Grid MakeNameRow(string label, string value, Action<string?> onChange)
    {
        var grid = MakeTextRowCore(label, value, onChange, 0, out var box);
        RegisterNameField(box, Target);
        return grid;
    }

    Grid MakeTextRowCore(string label, string value, Action<string?> onChange, int maxLen, out TextBox box)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            Margin = new Thickness(0, 0, 0, 4),
        });
        var tb = new TextBox
        {
            Text = value ?? "",
            Background = (Brush)FindResource("Brush.Bg.Input"),
            Foreground = (Brush)FindResource("Brush.Text.Primary"),
            BorderBrush = (Brush)FindResource("Brush.Border.Subtle"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4, 6, 4),
            FontSize = 12,
        };
        box = tb;
        if (maxLen > 0) tb.MaxLength = maxLen;
        tb.LostFocus += (_, _) => onChange(tb.Text);
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { onChange(tb.Text); Keyboard.ClearFocus(); } };
        Grid.SetRow(tb, 1);
        grid.Children.Add(tb);
        return grid;
    }

    /// <param name="readCurrent">这一行背后模型字段的**实时**读值。成对的透明度滑块改的是
    /// 同一个字段（alpha），如果不实时读，拖完滑块再选颜色会拿建行时的旧 alpha 覆盖回去。</param>
    Grid MakeColorRow(string label, string value, Action<string> onChange, Func<string>? readCurrent = null)
    {
        // ponytail 2026-08-25: 小方框从第二行 → 与文字同行（横向）。
        // 文字 11pt ≈ 14px 高，中间 ≈ y=7；ColorSwatchButton 24x24。
        // 外 margin(0,4,0,0) → (0,0,0,0)：上移 ~4px，让小方框下边缘到下一行的距离保持不变。
        // 小方框 Margin(0,7,0,0)：上边缘对齐到文字的中间。
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 8, 0),
        });
        // ponytail 2026-12-13: 选颜色时保留透明度（见 MergeAlphaIntoPick）。alpha 优先取
        // readCurrent 的实时值 —— 拖过透明度滑块之后，建行时那份已经过期了。
        string current = value ?? "";
        var swatch = new ColorSwatchButton
        {
            CurrentColor = string.IsNullOrEmpty(current) ? "#00000000" : current,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 7, 0, 0), // 文字中间 ≈ y=7（11pt ≈ 14px 高）
        };
        // ponytail: ColorSwatchButton doesn't expose a CLR change event; subscribe via
        // DependencyPropertyDescriptor so popup swatch clicks fire our callback.
        HookDpChange(ColorSwatchButton.CurrentColorProperty, typeof(ColorSwatchButton), swatch,
            () =>
            {
                var merged = MergeAlphaIntoPick(swatch.CurrentColor, readCurrent?.Invoke() ?? current);
                if (readCurrent == null) current = merged;
                onChange(merged);
            });
        Grid.SetColumn(swatch, 1);
        grid.Children.Add(swatch);
        return grid;
    }

    /// <summary>数字输入块。hint 非空时在输入框下方追加一行小字说明
    /// （Brush.Text.Tertiary 主题自适应，随字段树重建刷新）。</summary>
    Grid MakeNumberSubBlock(string label, double value, Action<double> onChange, bool asInt = false, string? hint = null)
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            Margin = new Thickness(0, 0, 0, 4),
        });
        var tb = new TextBox
        {
            Text = asInt
                ? ((int)value).ToString(CultureInfo.InvariantCulture)
                : value.ToString("0.##", CultureInfo.InvariantCulture),
            Background = (Brush)FindResource("Brush.Bg.Input"),
            Foreground = (Brush)FindResource("Brush.Text.Primary"),
            BorderBrush = (Brush)FindResource("Brush.Border.Subtle"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4, 6, 4),
            FontSize = 12,
        };
        tb.LostFocus += (_, _) => TryParse(tb.Text);
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { TryParse(tb.Text); Keyboard.ClearFocus(); } };
        Grid.SetRow(tb, 1);
        grid.Children.Add(tb);
        if (hint != null)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var hintText = new TextBlock
            {
                Text = hint,
                FontSize = 10,
                Foreground = (Brush)FindResource("Brush.Text.Tertiary"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            };
            Grid.SetRow(hintText, 2);
            grid.Children.Add(hintText);
        }
        return grid;

        void TryParse(string s)
        {
            if (asInt) { if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) onChange(i); }
            else { if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) onChange(d); }
        }
    }

    // ── DP 变更订阅的记账(见 HookDpChange / ReleaseDpHooks) ──

    /// <summary>本棵字段树上所有"用 DependencyPropertyDescriptor 订阅的 DP 变更"。
    ///
    /// ponytail 2026-09-26(审计修订): **这是必须记账的,否则每重建一次字段树就漏一棵。**
    /// `DependencyPropertyDescriptor.FromProperty(dp, type)` 返回的描述符被 .NET 缓存在
    /// 一张**静态**表里(永不淘汰),而 `PropertyDescriptor.AddValueChanged` 把组件当作
    /// **强键**存进描述符自己的 `_valueChangedHandlers`。于是每个建过的色板 / 滑块都被
    /// 永久 root:连同闭包(目标模型 z/cal/note + `this.Save`)→ 整个 PropertyPanel →
    /// CachedOwner(浮动 PropertyWindow),以及那棵已经被丢弃的字段树(WPF 的子→父是强引用)。
    /// 一次重建 = 7 个色板 + 5 个滑块,切页签 / 切语言 / 切主题 / 切平铺模式都会重建。</summary>
    readonly List<(DependencyPropertyDescriptor Descriptor, object Component, EventHandler Handler)> _dpHooks = new();

    /// <summary>订阅 DP 变更并记账(替代裸 AddValueChanged)。</summary>
    void HookDpChange(DependencyProperty dp, Type ownerType, DependencyObject component, Action onChange)
    {
        var dpd = DependencyPropertyDescriptor.FromProperty(dp, ownerType);
        if (dpd == null) return;
        EventHandler handler = (_, _) => onChange();
        dpd.AddValueChanged(component, handler);
        _dpHooks.Add((dpd, component, handler));
    }

    /// <summary>退订上一棵字段树的记账。**必须**传回同一个委托实例,
    /// 所以 handler 存在 _dpHooks 里而不是每次 new。</summary>
    void ReleaseDpHooks()
    {
        foreach (var (descriptor, component, handler) in _dpHooks)
        {
            try { descriptor.RemoveValueChanged(component, handler); } catch { }
        }
        _dpHooks.Clear();
    }

    /// <summary>换上新的字段树。</summary>
    /// <remarks>
    /// ponytail 2026-10 (修老 BUG): 这里**绝对不能**再调 ReleaseDpHooks()。
    /// 所有 Build*Fields 都是「行先建好并注册 DP 订阅, 最后一行才 SetFieldRoot」,
    /// 在这里退订阅会把同一批订阅当场退掉 —— 于是所有滑块的 onChange 都不触发
    /// (滑块能拖、数字在变、窗口不变)。退上一棵树的责任已移交
    /// <see cref="OnTargetChanged"/> 的开头。
    /// </remarks>
    void SetFieldRoot(FrameworkElement root)
    {
        FieldScroller.Content = root;
    }

    /// <summary>Phase 2：宿主窗口隐藏/最小化（管理窗口"关闭"其实是 Hide()）时释放字段树。
    ///
    /// 字段树里每个色板/滑块都通过 <see cref="HookDpChange"/> 在静态 DPD 表里注册了强引用，
    /// 只要面板还挂着 Target，整棵树（可能上千个元素）就一直常驻。这里把树和订阅一起丢掉，
    /// 再次可见时由 <see cref="IsVisibleChanged"/> → <see cref="FlushPendingRebuild"/> →
    /// <see cref="OnTargetChanged"/> 重建（用户看不出区别，快照/取消逻辑仍按原目标工作）。
    /// 不改变 Target，所以不会丢"当前在编辑谁"。</summary>
    public void TrimFieldTree()
    {
        if (Target == null) return;
        _rebuildPending = true;
        ReleaseDpHooks();
        if (FieldScroller != null) FieldScroller.Content = null;
    }

    Grid MakeSliderRow(string label, double min, double max, double tick, double value, Action<double> onChange,
        bool integer = true)
    {
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            Margin = new Thickness(0, 0, 0, 4),
        });
        var slider = new SliderWithValue
        {
            // 顺序要紧：IsIntegerValue 必须在 Value 之前赋值 —— 赋值 Value 时会按当时的
            // 整数口径取整（1.4 会被吃掉变成 1），而对象初始化器是按书写顺序跑的。
            // integer=false 走 "0.##" 显示（放大倍数 1.4 这类一位小数参数用）。
            IsIntegerValue = integer,
            Min = min,
            Max = max,
            Tick = tick,
            Value = value,
        };
        // ponytail: SliderWithValue has no ValueChanged event; subscribe via DP descriptor.
        HookDpChange(SliderWithValue.ValueProperty, typeof(SliderWithValue), slider,
            () => onChange(slider.Value));
        Grid.SetRow(slider, 1);
        grid.Children.Add(slider);
        return grid;
    }

    /// <summary>主体内容板块：主体内容颜色（色板）+ 主体内容透明度（滑块）。透明度参考现有
    /// 透明度行（ParsePercent/SetPercent），直接操作颜色 alpha 通道。gated 非空时把两行加进去，
    /// 供组合分区「保留原有填充」灰显禁用。</summary>
    StackPanel BuildBodyContentSection(Func<string> getColor, Action<string> setColor, Action save,
        List<FrameworkElement>? gated = null)
    {
        var sec = MakeSection(_loc["ZoneProp.Section.BodyContent"]);
        var colorRow = MakeColorRow(_loc["ZoneProp.BodyContentColor"], getColor(),
            v => { setColor(v); save(); }, () => getColor());
        sec.Children.Add(colorRow);
        var opacityRow = MakeSliderRow(_loc["ZoneProp.BodyContentOpacity"], 0, 100, 5,
            ParsePercent(getColor(), 100),
            p => { setColor(SetPercent(getColor(), p, "FFFFFF")); save(); });
        sec.Children.Add(opacityRow);
        if (gated != null) { gated.Add(colorRow); gated.Add(opacityRow); }
        return sec;
    }

    /// <summary>
    /// Model-agnostic background-image field binding. Get/set delegates let one
    /// row builder serve Zone / Clock (digital + analog) / Calendar / Note /
    /// Panel without per-model overloads. Width/Height/CropShape feed the crop
    /// preview; OnSave pushes the edit back through the owning editor's Persist chain.
    /// </summary>
    sealed class BgImageBinding
    {
        public Func<string> GetPath = () => "";
        public Action<string> SetPath = _ => { };
        public Func<double> GetOpacity = () => 30;
        public Action<double> SetOpacity = _ => { };
        public Func<double> GetZoom = () => 1.0;
        public Action<double> SetZoom = _ => { };
        public Func<double> GetOffsetX = () => 0;
        public Action<double> SetOffsetX = _ => { };
        public Func<double> GetOffsetY = () => 0;
        public Action<double> SetOffsetY = _ => { };
        public Func<double> GetWidth = () => 400;
        public Func<double> GetHeight = () => 300;
        /// <summary>裁剪窗口「调整至图片大小」按钮的尺寸回写回调：(宽, 高)。
        /// 实现负责改模型 + Save 实时预览；null 表示该目标不支持自动调整，隐藏按钮。</summary>
        public Action<double, double>? SetZoneSize;
        /// <summary>Crop outline shape for ImageCropPreviewWindow: "Rectangle",
        /// "Circle" (analog clock face) or "Ellipse".</summary>
        public string CropShape = "Rectangle";
        /// <summary>真实窗口标题栏高度（DIP）。裁剪预览据此绘制标题栏/主体分界线并吸附；
        /// 0 = 无标题栏（时钟/日历）。Zone=24、便签=28、面板=44、组合分区=48；
        /// 开启文件夹映射时加上映射头部行 26px。</summary>
        public double TitleBarHeight = 0;
        /// <summary>标题栏内部的分界线高度（DIP）——组合分区最上方标题栏与子分区
        /// 标签栏之间的分界（24）；开启文件夹映射时再加映射头部行分界
        /// （普通分区 24，组合分区 48）。空 = 无内部标题栏分界。</summary>
        public double[] TitleBarInnerDividerHeights = Array.Empty<double>();
        public Action OnSave = () => { };
    }

    Grid MakeBgImageRow(string label, BgImageBinding b)
    {
        var outer = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        int row = 0;
        if (!string.IsNullOrEmpty(label))
        {
            outer.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 11,
                Foreground = (Brush)FindResource("Brush.Text.Secondary"),
                Margin = new Thickness(0, 0, 0, 4),
            });
            row = 1;
        }

        // 地址框 / 裁剪 / 选图 / 清除 — 裁剪按钮放在选图左侧，用剪刀图标
        // （无文字），地址框为星号列会自动压缩给裁剪按钮让位。
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tb = new TextBox
        {
            Text = b.GetPath() ?? "",
            IsReadOnly = true,
            Background = (Brush)FindResource("Brush.Bg.Input"),
            Foreground = (Brush)FindResource("Brush.Text.Primary"),
            BorderBrush = (Brush)FindResource("Brush.Border.Subtle"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4, 6, 4),
            FontSize = 12,
        };
        Grid.SetColumn(tb, 0);
        grid.Children.Add(tb);
        var crop = new Button
        {
            Width = 28,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = _loc["BgImage.Crop"],
        };
        var cropIcon = new System.Windows.Shapes.Path
        {
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.5,
            StrokeLineJoin = PenLineJoin.Round,
            Data = (Geometry)FindResource("Icon.Scissors"),
        };
        // Stroke follows the button Foreground so the disabled state (no image
        // selected yet) grays the scissors out via the default Button template.
        cropIcon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
            new System.Windows.Data.Binding("Foreground")
            {
                RelativeSource = new System.Windows.Data.RelativeSource(
                    System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1)
            });
        crop.Foreground = (Brush)FindResource("Brush.Text.Secondary");
        crop.Content = cropIcon;
        crop.IsEnabled = !string.IsNullOrEmpty(b.GetPath()) && System.IO.File.Exists(b.GetPath());
        crop.Click += (_, _) => OpenCropDialog(b);
        Grid.SetColumn(crop, 1);
        grid.Children.Add(crop);
        var browse = new Button
        {
            Content = _loc["BgImage.Browse"],
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(10, 4, 10, 4),
            Background = (Brush)FindResource("Brush.Bg.Input"),
            Foreground = (Brush)FindResource("Brush.Text.Secondary"),
            BorderBrush = (Brush)FindResource("Brush.Border.Subtle"),
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand,
            FontSize = 11,
        };
        browse.Click += (_, _) =>
        {
            OpenImagePicker(b, tb);
            crop.IsEnabled = !string.IsNullOrEmpty(b.GetPath()) && System.IO.File.Exists(b.GetPath());
        };
        Grid.SetColumn(browse, 2);
        grid.Children.Add(browse);
        var clear = new Button
        {
            Content = _loc["BgImage.Clear"],
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(10, 4, 10, 4),
            Background = Brushes.Transparent,
            Foreground = (Brush)FindResource("Brush.Text.Tertiary"),
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            FontSize = 11,
        };
        clear.Click += (_, _) => { b.SetPath(""); tb.Text = ""; crop.IsEnabled = false; b.OnSave(); };
        Grid.SetColumn(clear, 3);
        grid.Children.Add(clear);
        Grid.SetRow(grid, row);
        outer.Children.Add(grid);
        return outer;
    }

    // ponytail: per-type copy helpers used by Cancel / inner preset-cancel /
    // preset apply. Ported from historical WidgetSettingsDialog (commit 89c7bb5)
    // and expanded to cover the CURRENT field trees so Cancel reverts every
    // field the editor can touch. UseGlobalAppearance / Global* fields were
    // removed in commit e4bd2cf (delete global appearance). Identity fields
    // (Id) and position (X/Y) are never copied; size IS reverted because the
    // editors expose Width/Height.

    void CopyZoneFields(Zone src, Zone dst)
    {
        // Full style restore: every field the Zone editor touches. Identity /
        // position / content / membership are never copied.
        CloneHelper.CopyBaseProperties<AppearanceModel>(src, dst);
        dst.Name = src.Name;
        // 快捷栏的宽高/格子是算出来的：套预设或「取消」时不能把它们写成预设里的值，
        // 否则条体会被撑成 400×300 或格子跳到 65。形态 DockMode 本来就不在这张列表里。
        if (!dst.DockMode)
        {
            dst.Width = src.Width;
            dst.Height = src.Height;
            dst.GridSize = src.GridSize;
            dst.AutoArrange = src.AutoArrange;
            dst.SnapToGrid = src.SnapToGrid;
            dst.CustomIcon = src.CustomIcon;
        }
        else
        {
            // 快捷栏的「格子」就是图标大小 —— 属于外观，预设要带上（宽高仍由内容算）。
            dst.GridSize = Math.Clamp(src.GridSize, 24, 96);
        }
        // 磁贴模式（全透明）两边都有，走同一条。
        dst.TileMode = src.TileMode;
        dst.BorderThickness = src.BorderThickness;
        dst.CornerRadius = src.CornerRadius;
        dst.IconChar = src.IconChar;
        dst.TitleBarFillColor = src.TitleBarFillColor;
        dst.ControlOpacity = src.ControlOpacity;
        dst.BackgroundImageOpacity = src.BackgroundImageOpacity;
        dst.IconColor = src.IconColor;
        dst.TitleTextColor = src.TitleTextColor;
        dst.HideAppName = src.HideAppName;
        // 快捷栏的外观参数（放大/倒影/单击）跟着预设走 —— 它们不改几何，普通分区上也只
        // 是存着不生效（DockMode 才是形态开关，永远不进这一层）。
        dst.DockAnimate = src.DockAnimate;
        dst.DockMagnify = src.DockMagnify;
        dst.DockAnimMs = src.DockAnimMs;
        dst.DockReflection = src.DockReflection;
        dst.DockReflectionOpacity = src.DockReflectionOpacity;
        dst.DockClickOnce = src.DockClickOnce;
        dst.DockRunIndicator = src.DockRunIndicator;
        dst.DockRunAnim = src.DockRunAnim;
        dst.DockStartButton = src.DockStartButton;
        dst.ButtonColor = src.ButtonColor;
        dst.TextColor = src.TextColor;
        dst.TitleBarFillIndependent = src.TitleBarFillIndependent;
        dst.FolderMappingEnabled = src.FolderMappingEnabled;
        dst.FolderMappingPath = src.FolderMappingPath;
        CloneHelper.CopyBaseProperties<MergedGroupStyle>(src.MergedGroupStyle, dst.MergedGroupStyle);
    }

    // ponytail 2026-08-26: SubFolder 取消还原 — 镜像 spec §4.5 SubFolder 专属 14 字段 + Name。
    // SubItems (内容) 不还原 — 镜像 SubfolderPreset 不含 SubItems 的做法,避免取消意外清空内容。
    // 身份字段 (Id / X / Y / IconPath / Type / TargetPath) 不还原。
    void CopySubfolderFields(ZoneItem src, ZoneItem dst)
    {
        dst.Name = src.Name;
        dst.IconSizeAutoGrow = src.IconSizeAutoGrow;
        dst.CornerRounded = src.CornerRounded;
        dst.FillFollowsZone = src.FillFollowsZone;
        dst.FillColorOverride = src.FillColorOverride;
        dst.FillOpacityOverride = src.FillOpacityOverride;
        dst.BackgroundImagePath = src.BackgroundImagePath;
        dst.BackgroundImageOpacity = src.BackgroundImageOpacity;
        dst.EnableLiquidGlass = src.EnableLiquidGlass;
        dst.GlassBlurAmount = src.GlassBlurAmount;
        dst.GlassTintOpacity = src.GlassTintOpacity;
        dst.GlassTintLuminosity = src.GlassTintLuminosity;
        dst.GlassColorMode = src.GlassColorMode;
        dst.GlassMaterial = src.GlassMaterial;
        dst.GridSize = src.GridSize;
        dst.SnapToGrid = src.SnapToGrid;
        dst.AutoArrange = src.AutoArrange;
        dst.HoverAnimation = src.HoverAnimation;
        dst.HoverExpandSpeed = src.HoverExpandSpeed;
        dst.HoverAutoExpand = src.HoverAutoExpand;
    }

    /// <summary>Cancel-restore for the merged-group editor: everything the group
    /// editor touches — group style + membership display fields + the master's
    /// window-level behavior/size fields. Identity (GroupId / SubZoneIds /
    /// TabOrder) is never copied.</summary>
    void CopyMergedGroupFields(Zone src, Zone dst)
    {
        CloneHelper.CopyBaseProperties<AppearanceModel>(src, dst);
        dst.TileMode = src.TileMode;
        dst.ButtonColor = src.ButtonColor;
        dst.TextColor = src.TextColor;
        dst.TitleBarFillIndependent = src.TitleBarFillIndependent;
        dst.TitleBarFillColor = src.TitleBarFillColor;
        dst.TitleTextColor = src.TitleTextColor;
        dst.IconColor = src.IconColor;
        dst.ControlOpacity = src.ControlOpacity;
        dst.CornerRadius = src.CornerRadius;
        dst.Width = src.Width;
        dst.Height = src.Height;
        dst.GridSize = src.GridSize;
        dst.SnapToGrid = src.SnapToGrid;
        dst.MergedGroupMembership.DisplayName = src.MergedGroupMembership.DisplayName;
        dst.MergedGroupMembership.Icon = src.MergedGroupMembership.Icon;
        dst.FolderMappingEnabled = src.FolderMappingEnabled;
        dst.FolderMappingPath = src.FolderMappingPath;
        CloneHelper.CopyBaseProperties<MergedGroupStyle>(src.MergedGroupStyle, dst.MergedGroupStyle);
    }

    void CopyClockFields(DesktopClock src, DesktopClock dst)
    {
        // Full restore for every field the Clock editor touches. Identity /
        // position (Id/X/Y) stay untouched; size/behavior ARE reverted because
        // the editor exposes Width/Height/Use24Hour/ShowSeconds/TileMode.
        CloneHelper.CopyBaseProperties<AppearanceModel>(src, dst);
        dst.BorderThickness = src.BorderThickness;
        dst.CornerRadius = src.CornerRadius;
        dst.BackgroundImageOpacity = src.BackgroundImageOpacity;
        dst.AnalogFillColor = src.AnalogFillColor;
        dst.DigitalFillColor = src.DigitalFillColor;
        dst.DigitalBackgroundImagePath = src.DigitalBackgroundImagePath;
        dst.DigitalBgImageStretch = src.DigitalBgImageStretch;
        dst.DigitalBgImageZoom = src.DigitalBgImageZoom;
        dst.DigitalBgImageOffsetX = src.DigitalBgImageOffsetX;
        dst.DigitalBgImageOffsetY = src.DigitalBgImageOffsetY;
        dst.DigitalBackgroundImageOpacity = src.DigitalBackgroundImageOpacity;
        dst.TextColor = src.TextColor;
        dst.ButtonColor = src.ButtonColor;
        dst.SecondHandColor = src.SecondHandColor;
        dst.AnalogFace = src.AnalogFace;
        dst.TileMode = src.TileMode;
        dst.ControlOpacity = src.ControlOpacity;
        dst.Use24Hour = src.Use24Hour;
        dst.ShowSeconds = src.ShowSeconds;
        dst.Width = src.Width;
        dst.Height = src.Height;
        dst.DigitalWidth = src.DigitalWidth;
        dst.DigitalHeight = src.DigitalHeight;
        dst.AnalogWidth = src.AnalogWidth;
        dst.AnalogHeight = src.AnalogHeight;
    }

    void CopyCalendarFields(DesktopCalendar src, DesktopCalendar dst)
    {
        // Full restore for every field the Calendar editor touches. Identity /
        // position (Id/X/Y) stay untouched; size/behavior ARE reverted.
        CloneHelper.CopyBaseProperties<AppearanceModel>(src, dst);
        dst.BorderThickness = src.BorderThickness;
        dst.CornerRadius = src.CornerRadius;
        dst.BackgroundImageOpacity = src.BackgroundImageOpacity;
        dst.TextColor = src.TextColor;
        dst.ButtonColor = src.ButtonColor;
        dst.TodayColor = src.TodayColor;
        dst.FontSize = src.FontSize;
        dst.TileMode = src.TileMode;
        dst.ControlOpacity = src.ControlOpacity;
        dst.StartOnMonday = src.StartOnMonday;
        dst.CalendarStyle = src.CalendarStyle;
        dst.Width = src.Width;
        dst.Height = src.Height;
    }

    void CopyMediaPlayerFields(DesktopMediaPlayer src, DesktopMediaPlayer dst)
    {
        // 播放器「取消」回退：全部外观 + 两种形态的私有字段。
        // 身份/位置/显隐/锁定不在编辑器里，保持不动。
        CloneHelper.CopyBaseProperties<AppearanceModel>(src, dst);
        dst.Mode = src.Mode;                     // 形态不可改，这里只是保持一致
        dst.TileMode = src.TileMode;
        dst.Opacity = src.Opacity;
        dst.CornerRadius = src.CornerRadius;
        dst.BorderThickness = src.BorderThickness;
        dst.ControlOpacity = src.ControlOpacity;
        dst.TextColor = src.TextColor;
        dst.ButtonColor = src.ButtonColor;
        dst.BackgroundImageOpacity = src.BackgroundImageOpacity;
        dst.BarsCount = src.BarsCount;
        dst.BarsBarWidth = src.BarsBarWidth;
        dst.BarsRounded = src.BarsRounded;
        dst.BarsAmplitude = src.BarsAmplitude;
        dst.BarsSensitivity = src.BarsSensitivity;
        dst.BarsFps = src.BarsFps;              // 取消回退 / 预设应用：帧率也要跟着还原
        dst.BarsScaleV2 = src.BarsScaleV2;      // 档位刻度标记也要跟着回退，否则下次加载会误迁移
        dst.BarsSource = src.BarsSource;
        dst.BarsVisualizer = src.BarsVisualizer;
        dst.BarsCellSize = src.BarsCellSize;
        dst.BarsCellGap = src.BarsCellGap;
        dst.BarsReflection = src.BarsReflection;
        dst.BarsColorMode = src.BarsColorMode;
        dst.BarsColor = src.BarsColor;
        dst.BarsColor2 = src.BarsColor2;
        dst.BarsAutoIntervalSec = src.BarsAutoIntervalSec;
        dst.BarsPaletteOverride = src.BarsPaletteOverride;
        dst.ShowDivider = src.ShowDivider;
        dst.DividerColor = src.DividerColor;
        dst.ShowTrackInfo = src.ShowTrackInfo;
        dst.ShowControls = src.ShowControls;
        dst.ClickToToggle = src.ClickToToggle;
        dst.Paused = src.Paused;
        dst.ShowVinylTrackPanel = src.ShowVinylTrackPanel;
        dst.VinylSpinSeconds = src.VinylSpinSeconds;
        dst.FetchCover = src.FetchCover;
        dst.AccentFromCover = src.AccentFromCover;
        dst.FollowSession = src.FollowSession;
        dst.DataSourceKey = src.DataSourceKey;   // 预设 / 取消回滚也要把数据源选择一起带上
        dst.Width = src.Width;
        dst.Height = src.Height;
        dst.BarsModeWidth = src.BarsModeWidth;
        dst.BarsModeHeight = src.BarsModeHeight;
        dst.VinylModeWidth = src.VinylModeWidth;
        dst.VinylModeHeight = src.VinylModeHeight;
    }

    // ponytail: StickyNote has too many fields for an explicit whitelist.    // Use reflection over public mutable properties, skipping user data and
    // identity. _noteExcluded is the same whitelist used historically in
    // WidgetSettingsDialog; cleaned up to drop hotkey fields that no longer
    // exist (commit e4bd2cf removed the global appearance + cleanup pass).
    static readonly System.Collections.Generic.HashSet<string> _noteExcluded =
        new(System.StringComparer.Ordinal)
        {
            nameof(StickyNote.Id),
            nameof(StickyNote.X), nameof(StickyNote.Y),
            nameof(StickyNote.IsVisible),
            nameof(StickyNote.Title), nameof(StickyNote.Content),
            nameof(StickyNote.NoteColor),
            // 2026-11-28: FontSize 已升格为便签「文档样式」的一部分,不再排除 ——
            // 样式预设应用 / 取消回退都要带上正文字体。
            nameof(StickyNote.PinnedTop),
            nameof(StickyNote.LastSavePath),
            nameof(StickyNote.HotkeyEnabled),
            nameof(StickyNote.HotkeyModifiers),
            nameof(StickyNote.HotkeyKey),
            nameof(StickyNote.CustomHotkeys),
            nameof(StickyNote.CreatedAt), nameof(StickyNote.ModifiedAt),
        };

    static void CopyNoteFields(StickyNote src, StickyNote dst)
    {
        // POCOs expose public mutable properties — reflection assignment is
        // enough. Skips user-data fields per _noteExcluded whitelist.
        foreach (var prop in typeof(StickyNote).GetProperties())
        {
            if (!prop.CanRead || !prop.CanWrite) continue;
            if (prop.GetSetMethod(true) == null) continue;
            if (_noteExcluded.Contains(prop.Name)) continue;
            prop.SetValue(dst, prop.GetValue(src));
        }
    }

    void CopyPanelConfigFields(PanelPresetConfig src, PanelConfig dst)
    {
        // ponytail: Target is PanelConfig (extracted from AppConfig in the
        // Panel POCO refactor). src is PanelPresetConfig. Position (PanelX /
        // PanelY) is never copied — it isn't edited in the panel; size IS
        // reverted/applied because the editor exposes Width/Height. Field
        // naming differs between the two: PanelConfig uses PanelGlass* prefix
        // (e.g. PanelGlassBlurAmount); PanelPresetConfig uses bare Glass*
        // (e.g. GlassBlurAmount). Map them explicitly.
        dst.PanelWidth = src.PanelWidth;
        dst.PanelHeight = src.PanelHeight;
        dst.PanelFillColor = src.PanelFillColor;
        dst.PanelBorderColor = src.PanelBorderColor;
        dst.PanelBorderThickness = src.PanelBorderThickness;
        dst.PanelCornerRadius = src.PanelCornerRadius;
        dst.PanelTitleBarFillColor = src.PanelTitleBarFillColor;
        dst.PanelTitleBarFillIndependent = src.PanelTitleBarFillIndependent;
        dst.PanelButtonColor = src.PanelButtonColor;
        dst.PanelTextColor = src.PanelTextColor;
        dst.PanelControlOpacity = src.PanelControlOpacity;
        dst.PanelBackgroundImagePath = src.PanelBackgroundImagePath;
        dst.PanelBgImageStretch = src.PanelBgImageStretch;
        dst.PanelBackgroundImageOpacity = src.PanelBackgroundImageOpacity;
        dst.PanelBgImageZoom = src.PanelBgImageZoom;
        dst.PanelBgImageOffsetX = src.PanelBgImageOffsetX;
        dst.PanelBgImageOffsetY = src.PanelBgImageOffsetY;
        dst.PanelEnableLiquidGlass = src.EnableLiquidGlass;
        dst.PanelGlassBlurAmount = src.GlassBlurAmount;
        dst.PanelGlassTintOpacity = src.GlassTintOpacity;
        dst.PanelGlassTintLuminosity = src.GlassTintLuminosity;
        dst.PanelGlassColorMode = src.GlassColorMode;
        dst.PanelGlassMaterial = src.GlassMaterial;
        dst.PanelPopupMotion = src.PanelPopupMotion;
        dst.PanelPopupOrigin = src.PanelPopupOrigin;
        dst.PanelPopupSpeed = src.PanelPopupSpeed;
    }

    /// <summary>
    /// Preview-mode edit sink. Field rows mutate the in-memory model and call
    /// this to repaint the live desktop window WITHOUT writing to disk. Disk
    /// persistence is deferred to Apply (<see cref="Commit"/>). The method name
    /// is kept as "Save" so the ~140 field-row call sites don't churn; its
    /// contract is now the historical PushToWidget / PushToZone (live preview),
    /// not persistence.
    /// </summary>
    void Save(object target)
    {
        try { Preview?.Invoke(target); }
        catch (Exception ex)
        {
            DzTrace.Log($"[SubEdit] Preview 异常: {ex}");
            System.Diagnostics.Debug.WriteLine($"[PropertyPanel] Preview failed: {ex}");
        }
        if (target is ZoneItem sub && sub.Type == ItemType.SubFolder)
            DzTrace.Log($"[SubEdit] Save: id={sub.Id.ToString("N")[..8]} FillFollows={sub.FillFollowsZone} Corner={sub.CornerRounded} Hover={sub.HoverAutoExpand} Fill={sub.FillColorOverride} Opacity={sub.FillOpacityOverride}");
    }

    /// <summary>Commit the current preview state to disk via the host's Persist
    /// dispatcher (UpdateZone / UpdateClock / UpdateCalendar / UpdateNote /
    /// SaveConfig / UpdateZone for merged &amp; subfolder). Called by Apply only.
    /// Returns false (and keeps the window open) when persistence throws.</summary>
    bool Commit(object target)
    {
        try { Persist?.Invoke(target); return true; }
        catch (Exception ex)
        {
            // ponytail: surface to debug + show inline error dot in panel header (not a popup)
            System.Diagnostics.Debug.WriteLine($"[PropertyPanel] Persist failed: {ex}");
            ShowPersistError(true);
            return false;
        }
    }

    void ShowPersistError(bool on)
    {
        if (PersistErrorDot != null) PersistErrorDot.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── Color alpha helpers ──

    /// <summary>
    /// 颜色串拆成 (alpha, 6 位 RGB)。接受 <c>#RRGGBB</c> / <c>#AARRGGBB</c>，也接受
    /// **不带 #** 的 <c>RRGGBB</c> / <c>AARRGGBB</c> —— <see cref="ColorPickerDialog"/>
    /// 返回的就是不带 # 的 6 位串（"FF8800"），老版本会把它原样写进模型。
    /// 认不出来（空串 / "Transparent" / 历史脏数据）返回 null。
    /// </summary>
    static (int Alpha, string Rgb)? SplitHexColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var s = hex!.Trim();
        if (s.StartsWith("#", StringComparison.Ordinal)) s = s.Substring(1);
        if (s.Length != 6 && s.Length != 8) return null;
        foreach (var ch in s)
            if (!Uri.IsHexDigit(ch)) return null;
        return s.Length == 8
            ? (Convert.ToInt32(s.Substring(0, 2), 16), s.Substring(2).ToUpperInvariant())
            : (255, s.ToUpperInvariant());
    }

    /// <summary>
    /// 校验颜色串是否为合法值（见 <see cref="SplitHexColor"/>：6/8 位、带不带 # 都算）。
    /// </summary>
    /// <remarks>
    /// ponytail 2026-10 (修「标题栏透明度滑块失效」)：历史配置里存在
    /// <c>"#00nsparent"</c> 这种被写坏的串（旧版 ColorSwatchButton 把字面量
    /// <c>"Transparent"</c> 直接存进了模型，后续按 alpha 换算出这种垃圾）。
    /// 换算前必须先验真伪，否则拿到的就是字母，滑块怎么拖都拼不出合法颜色。
    /// </remarks>
    static bool IsValidColorHex(string? hex) => SplitHexColor(hex) != null;

    /// <summary>取颜色串的 alpha 百分比（0–100）；串不合法时返回 <paramref name="fallback"/>。</summary>
    static double ParsePercent(string hex, double fallback)
        => SplitHexColor(hex) is { } c ? Math.Round(c.Alpha / 255.0 * 100) : fallback;

    /// <summary>把 <paramref name="percent"/> 写进颜色串的 alpha（RGB 保留），输出统一 #AARRGGBB。
    /// 串不合法时 RGB 回落到 <paramref name="fallbackRgb"/>（顺带修好历史脏数据）。</summary>
    static string SetPercent(string hex, double percent, string fallbackRgb)
    {
        var rgb = SplitHexColor(hex)?.Rgb ?? fallbackRgb;
        var a = (int)Math.Clamp(Math.Round(percent / 100.0 * 255), 0, 255);
        return $"#{a:X2}{rgb}";
    }

    /// <summary>
    /// 拾色器 / 色板选完颜色后，把结果并成模型串：**只换色相，alpha 沿用这一行原来的值**。
    ///
    /// ponytail 2026-12-13: 这些行的透明度是存在颜色串 alpha 里的（滑块走
    /// <see cref="ParsePercent"/> / <see cref="SetPercent"/>）。但色板预设（"#FFA726"）
    /// 和拾色器（"FF8800"，连 # 都没有）给的都是不带 alpha 的 6 位串 —— 直接写进模型
    /// 就等于把透明度冲成 100%，「填充 / 边框 / 标题栏 / 文字 / …」所有带透明度滑块的
    /// 颜色行都是这个毛病（用户实测：选个填充色，填充不透明度直接跳 100%）。
    ///
    /// 例外：8 位串（<c>#AARRGGBB</c>）说明调用方明确指定了透明度（色板的「透明」预设
    /// 就是 <c>#00FFFFFF</c>），原样采用。
    /// </summary>
    static string MergeAlphaIntoPick(string? picked, string? current)
    {
        var p = (picked ?? "").Trim();
        if (p.Length == 0) return p;                          // 空串 = 跟随 / 清除，原样透传

        var parts = SplitHexColor(p);
        if (parts is not { } c) return p;                     // "Transparent" 之类字面量，别动

        var body = p.StartsWith("#", StringComparison.Ordinal) ? p.Substring(1) : p;
        int alpha = body.Length == 8
            ? c.Alpha                                          // 明确带了 alpha，尊重
            : SplitHexColor(current)?.Alpha ?? 255;            // 只给了色相 → 沿用原来的 alpha
        return $"#{alpha:X2}{c.Rgb}";
    }

    // ── Secondary window openers ──
    //
    // ponytail: each helper gets the host Window via Window.GetWindow(this) so it can
    // own the dialog (modal). Persist via Save(z) at the end so the property panel's
    // subscriber pushes the change back to ZoneManager and the live zone window
    // re-reads on ZonesChanged.

    void OpenMotionDialog(AppearanceModel m, Action rebuildFields)
    {
        var owner = CachedOwner ?? Window.GetWindow(this);
        if (owner == null) { MessageBox.Show(_loc["Dialog.NoOwnerWindow"]); return; }
        var dlg = new MotionSettingsDialog(m.HoverExpandAnimation, m.HoverExpandOrigin, m.HoverExpandSpeed)
        {
            Owner = owner
        };
        if (dlg.ShowDialog() != true) return;
        m.HoverExpandOrigin = dlg.ResultHoverExpandOrigin;
        m.HoverExpandAnimation = dlg.ResultHoverExpandAnimation;
        m.HoverExpandSpeed = dlg.ResultHoverExpandSpeed;
        Save(m);
        // ponytail: 2026-08-21 — notify live HoverExpandBehavior instances so the
        // new kind/origin/speed take effect on the next expand/collapse. Without
        // this the live behaviour kept its ctor-time origin (ButtonCenter) and
        // ButtonCorner never took effect, and Scale=0 from the previous kind
        // leaked into the new one as a 36×36 ghost frame.
        m.RaiseHoverExpandSettingsChanged();
        // Re-build fields so the checkbox reflects any change to HoverAutoExpand.
        rebuildFields();
    }

    /// <summary>SubFolder 动效二级窗口。复用分区的 MotionSettingsDialog,但 SubFolder
    /// 没有展开原点概念(原点永远是 SubFolder 图标自身,spec §5 不暴露),所以隐藏原点
    /// 选择行;只回写动画类型 + 速度。</summary>
    void OpenSubfolderMotionDialog(ZoneItem sub)
    {
        var owner = CachedOwner ?? Window.GetWindow(this);
        if (owner == null) { MessageBox.Show(_loc["PropertyPanel.NoOwnerWindow"]); return; }
        var dlg = new MotionSettingsDialog(sub.HoverAnimation, HoverExpandOrigin.ButtonCenter, sub.HoverExpandSpeed, showOrigin: false)
        {
            Owner = owner
        };
        if (dlg.ShowDialog() != true) return;
        sub.HoverAnimation = dlg.ResultHoverExpandAnimation;
        sub.HoverExpandSpeed = dlg.ResultHoverExpandSpeed;
        Save(sub);
        // ponytail: flyout 每次打开都从 live ZoneItem 读 kind/speed,无需像
        // AppearanceModel 那样广播 RaiseHoverExpandSettingsChanged。
    }

    /// <summary>面板弹出动效二级窗口。展开原点 = 桌面四角之一(焦点显示器工作区),
    /// 动画类型与其他窗口同款;回写原点 + 动画类型 + 速度。</summary>
    void OpenPanelPopupMotionDialog(PanelConfig p)
    {
        var owner = CachedOwner ?? Window.GetWindow(this);
        if (owner == null) { MessageBox.Show(_loc["PropertyPanel.NoOwnerWindow"]); return; }
        var dlg = new PanelPopupMotionDialog(p.PanelPopupOrigin, p.PanelPopupMotion, p.PanelPopupSpeed)
        {
            Owner = owner
        };
        if (dlg.ShowDialog() != true) return;
        p.PanelPopupOrigin = dlg.ResultOrigin;
        p.PanelPopupMotion = dlg.ResultAnimation;
        p.PanelPopupSpeed = dlg.ResultSpeed;
        Save(p);
        // 面板每次打开/关闭都从 live PanelConfig 读动效配置,无需额外广播。
    }

    void OpenLiquidGlassDialog(AppearanceModel m)
    {
        var owner = CachedOwner ?? Window.GetWindow(this);
        if (owner == null) { MessageBox.Show(_loc["PropertyPanel.NoOwnerWindow"]); return; }
        void ApplyAll(int b, int t, int l, string c, string mat)
        {
            m.GlassBlurAmount = b;
            m.GlassTintOpacity = t;
            m.GlassTintLuminosity = l;
            m.GlassColorMode = c;
            m.GlassMaterial = mat;
            Save(m); // = Preview(实时刷新桌面窗口,不落盘)
        }
        int blur = m.GlassBlurAmount;
        int tint = m.GlassTintOpacity;
        int lum = m.GlassTintLuminosity;
        string mode = m.GlassColorMode;
        string material = m.GlassMaterial;
        var cn = LocalizationService.Instance.CurrentLanguage == "zh";
        // ponytail 2026-09-26: 接上 onPreviewChanged —— 对话框里选材质/拖滑块立刻写回模型并
        // 预览;取消时对话框会用原值再发一次(= 自然回退)。Apply 时才落盘,与面板一致。
        if (!AcrylicHelper.ShowLiquidGlassDialog(owner, _loc["ZoneProp.Section.LiquidGlass"],
            ref blur, ref tint, ref lum, ref mode, ref material, cn, ApplyAll)) return;
        ApplyAll(blur, tint, lum, mode, material);
    }

    /// <summary>ponytail 2026-08-26: SubFolder 版液态玻璃设置 — ZoneItem 自带玻璃
    /// 四参数(与 AppearanceModel 同款),对话框复用 AcrylicHelper.ShowLiquidGlassDialog。</summary>
    void OpenSubfolderGlassDialog(ZoneItem sub)
    {
        var owner = CachedOwner ?? Window.GetWindow(this);
        if (owner == null) { MessageBox.Show(_loc["PropertyPanel.NoOwnerWindow"]); return; }
        void ApplyAll(int b, int t, int l, string c, string mat)
        {
            sub.GlassBlurAmount = b;
            sub.GlassTintOpacity = t;
            sub.GlassTintLuminosity = l;
            sub.GlassColorMode = c;
            sub.GlassMaterial = mat;
            Save(sub);
        }
        int blur = sub.GlassBlurAmount;
        int tint = sub.GlassTintOpacity;
        int lum = sub.GlassTintLuminosity;
        string mode = sub.GlassColorMode;
        string material = sub.GlassMaterial;
        var cn = LocalizationService.Instance.CurrentLanguage == "zh";
        if (!AcrylicHelper.ShowLiquidGlassDialog(owner, _loc["ZoneProp.Section.LiquidGlass"],
            ref blur, ref tint, ref lum, ref mode, ref material, cn, ApplyAll)) return;
        ApplyAll(blur, tint, lum, mode, material);
    }

    // ponytail 2026-08-25: PanelConfig is not an AppearanceModel — the panel
    // glass knobs live on the Panel POCO, so this opener mirrors the generic
    // one with Panel-prefixed fields.
    void OpenPanelGlassDialog(PanelConfig p)
    {
        var owner = CachedOwner ?? Window.GetWindow(this);
        if (owner == null) { MessageBox.Show(_loc["PropertyPanel.NoOwnerWindow"]); return; }
        void ApplyAll(int b, int t, int l, string c, string mat)
        {
            p.PanelGlassBlurAmount = b;
            p.PanelGlassTintOpacity = t;
            p.PanelGlassTintLuminosity = l;
            p.PanelGlassColorMode = c;
            p.PanelGlassMaterial = mat;
            Save(p);
        }
        int blur = p.PanelGlassBlurAmount;
        int tint = p.PanelGlassTintOpacity;
        int lum = p.PanelGlassTintLuminosity;
        string mode = p.PanelGlassColorMode;
        string material = p.PanelGlassMaterial;
        var cn = LocalizationService.Instance.CurrentLanguage == "zh";
        if (!AcrylicHelper.ShowLiquidGlassDialog(owner, _loc["ZoneProp.Section.LiquidGlass"],
            ref blur, ref tint, ref lum, ref mode, ref material, cn, ApplyAll)) return;
        ApplyAll(blur, tint, lum, mode, material);
    }

    void OpenImagePicker(BgImageBinding b, TextBox pathBox)
    {
        var owner = CachedOwner ?? Window.GetWindow(this);
        if (owner == null) { MessageBox.Show(_loc["Dialog.NoOwnerWindow"]); return; }
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = _loc["BgImage.ChooseTitle"],
            Filter = _loc["BgImage.Filter"],
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(owner) != true) return;

        // 选图只负责选图 + 实时同步；裁剪交给旁边的剪刀按钮单独触发，
        // 与重构前的 WidgetSettingsDialog / ZoneSettingsDialog 行为一致。
        b.SetPath(dlg.FileName);
        if (pathBox != null) pathBox.Text = dlg.FileName;
        b.OnSave();
    }

    void OpenCropDialog(BgImageBinding b)
    {
        var owner = CachedOwner ?? Window.GetWindow(this);
        if (owner == null) { MessageBox.Show(_loc["Dialog.NoOwnerWindow"]); return; }
        var path = b.GetPath();
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return;

        // ponytail 2026-08-26: per-widget crop specialization restored from the
        // pre-PropertyPanel settings dialogs (git 552fc24^). b.CropShape + Width/
        // Height mirror each widget's real fill area: zone = window rect, digital
        // clock = 320×140 rect, analog clock = 200×200 circle, calendar/note/panel
        // = their live size rect. ImageCropPreviewWindow owns drag/zoom/opacity.
        var crop = new ImageCropPreviewWindow(
            path,
            b.GetWidth(), b.GetHeight(),
            b.GetOffsetX(), b.GetOffsetY(),
            b.GetZoom(), b.GetOpacity(),
            b.CropShape, b.TitleBarHeight, b.TitleBarInnerDividerHeights,
            b.SetZoneSize)
        {
            Owner = owner
        };
        if (crop.ShowDialog() != true) return;

        if (crop.Result is { } r)
        {
            b.SetOffsetX(r.OffsetX);
            b.SetOffsetY(r.OffsetY);
            b.SetZoom(r.Zoom);
            b.SetOpacity(r.Opacity);
        }
        b.OnSave();
    }
}
