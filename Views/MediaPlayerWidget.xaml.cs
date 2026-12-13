using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using DesktopZones.Helpers;
using DesktopZones.Models;
using DesktopZones.Services;
using DesktopZones.Views.Components;

namespace DesktopZones.Views;

/// <summary>
/// 桌面「播放器」组件窗口。两种形态共用同一个窗口，按
/// <see cref="DesktopMediaPlayer.Mode"/> 切换内容区：
/// 律动条（BarsPanel）/ 唱片机（VinylPanel）。
///
/// 骨架照抄 ClockWidget：桌面层驻留、四角缩放/吸附、锁定、
/// 最小化到恢复按钮、液态玻璃、背景图、右键菜单、位置防抖落盘。
/// 数据来自 <see cref="MediaSessionService"/>（系统 SMTC）。
/// </summary>
public partial class MediaPlayerWidget : Window
{
    private DesktopMediaPlayer _player;
    private readonly WidgetService _widgetService;
    private readonly MediaSessionService _media = MediaSessionService.Instance;
    private readonly LocalizationService _loc = LocalizationService.Instance;

    private HoverExpandBehavior? _hover;
    private SnapDrag? _snapDrag;
    private SnapResize? _snapResize;
    private Action<string>? _langChanged;

    // ponytail 2026-12-05: 上一次真正画到界面上的锁定状态。WidgetService.SetLocked 是
    // 先改模型再抛 LockChanged，事件到达时 _player.IsLocked 必然已等于目标值，所以
    // OnServiceLockChanged 不能拿模型当「是否已生效」的守卫（否则永远早退，🔒/🔓 图标、
    // 右键锁定文案、缩放手柄都不刷新）。改与这个字段比较，其值由 ApplyLockState 末尾登记。
    private bool _lockVisualApplied;

    private readonly DispatcherTimer _saveDebounce = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _savePending;

    // ponytail 2026-11-14(审查 P0-1): 媒体/音频服务的持有标记 —— 组件关闭时释放，
    // 让最后关闭的播放器把采样线程、WASAPI 环回、1s 轮询全部停掉。
    // Phase 1 追加：不再只在 OnClosed 释放 —— 窗口隐藏 / 暂停 / 切到唱片机形态 2s 后
    // 也释放（音频采集线程是常驻唤醒源），恢复可见且播放时再拿回来。
    private bool _audioServiceAcquired;
    private bool _mediaConsumerAcquired;
    private DispatcherTimer? _audioReleaseTimer;
    private bool _audioReleasePending;

    private bool _restoreDragging;
    private Point _restoreDown;
    private Point _pressPoint;
    private bool _pressedInsideContent;

    // ── 像素律动外壳（外观包 payload.visualizers 的可选项）──

    /// <summary>当前样式要求把控制图标换成 7×7 像素字形。</summary>
    private bool _pixelIcons;

    /// <summary>最近一次媒体播放状态（像素图标换 play / pause 时要用）。</summary>
    private bool _lastMediaPlaying;

    // ── P2：跟随指定应用 / 强调色 ──

    /// <summary>当前生效的跟随会话（AUMID，空 = 自动跟随系统会话）。</summary>
    private string _follow = "";

    /// <summary>当前生效的插件数据源键（<c>&lt;pluginId&gt;/&lt;sourceId&gt;</c>，空 = 系统媒体会话）。
    /// 与 <see cref="_follow"/> 互斥（属性面板保证），运行时按跟随优先处理。</summary>
    private string _dataSourceKey = "";

    // 跟随指定应用时，这个组件的"当前曲目"由它自己的 1s 轮询维护，
    // 不碰 MediaSessionService.Now（那个是自动兜底判定的结果，多个播放器共用一份）。
    private MediaNowPlaying _pinnedNow = MediaNowPlaying.Empty;
    private System.Windows.Media.Imaging.BitmapSource? _pinnedArt;

    /// <summary>1s 心跳：只在"跟随某个应用"时跑（自动模式完全靠服务单例的 1s 轮询 + Changed）。</summary>
    private DispatcherTimer? _tick;
    private bool _ticking;

    /// <summary>从封面提取的强调色（null = 用用户手设的颜色）。</summary>
    private Color? _accent;
    private System.Windows.Media.Imaging.BitmapSource? _accentArt;

    public MediaPlayerWidget(DesktopMediaPlayer player, WidgetService widgetService)
    {
        InitializeComponent();
        // 右键菜单图标（方案 B · 简笔）：锁定图标复用标题栏那颗按钮的字符。
        MenuIconBinder.Hook(this, () => LockBtn.Content as string);
        Deactivated += (_, _) => { if (IsVisible) NativeMethods.PinBelowProgman(this); };

        _player = player;
        _widgetService = widgetService;

        Left = player.X;
        Top = player.Y;
        Opacity = player.Opacity;

        ApplyMode();
        ApplyStyle();

        Loaded += OnLoad;
        SizeChanged += OnSizeChanged;
        LocationChanged += (_, _) => { _player.X = Left; _player.Y = Top; ScheduleSave(); };
        _saveDebounce.Tick += (_, _) =>
        {
            _saveDebounce.Stop();
            if (_savePending) { _savePending = false; _widgetService.Save(); }
        };

        _langChanged = _ => UpdateLocalizedText();
        _loc.LanguageChanged += _langChanged;
        _widgetService.MediaPlayersChanged += OnPlayersChanged;
        AppearancePackService.Instance.VisualizersChanged += OnVisualizersChanged;
        _widgetService.LockChanged += OnServiceLockChanged;

        _hover = new HoverExpandBehavior(this, RestoreButton, MainContent, null,
            () => _player.HoverExpandAnimation,
            () => _player.HoverExpandSpeed,
            () => _player.HoverExpandOrigin,
            () => _player.HoverAutoExpand)
        { IsEnabled = _player.EnableRestoreButton };
        _player.HoverExpandSettingsChanged += OnHoverExpandSettingsChanged;
        _hover.Expanded += ReapplyAcrylic;
        _hover.Collapsed += OnHoverCollapsed;
        if (_player.IsVisible) _hover.SnapToExpanded();

        _snapDrag = new SnapDrag(this);
        _snapResize = new SnapResize(this);

        // 媒体会话：懒启动（没有播放器组件时不碰 WinRT）
        _media.Changed += OnMediaChanged;
        _media.AcquireConsumer();
        _mediaConsumerAcquired = true;
        RefreshMediaState();
        ApplyFollow();


    }
    /// <summary>右键菜单图标（方案 B · 简笔）：Opened 兜底 —— 不管菜单是
    /// ContextMenuService 自动弹的还是代码里手动 IsOpen 的，这里都会补一次。
    /// 与 MenuIconBinder.Hook 是两条路，Apply 幂等，重复调用无副作用。</summary>
    void WidgetMenu_Opened(object s, RoutedEventArgs e) =>
        MenuIconBinder.Apply(s as ContextMenu, LockBtn.Content as string);

    // ── 生命周期 ──

    void OnLoad(object s, RoutedEventArgs e)
    {
        DesktopLayer.BringToFront(this);
        NativeMethods.SetToolWindow(this);
        NativeMethods.DisableDwmFrameShadow(this);
        NativeMethods.RemoveThickFrame(this);
        // 关掉 Win11 给窗口描的那圈 1px 边框（否则它压在自己画的边框外面 = 双层边框，
        // 角上还从描边弧外面绕过去）。与快捷栏 ApplyDockWindowFrame 同一个理由。
        NativeMethods.RemoveWindowBorder(this);
        ApplyAcrylic();
        ApplyBackgroundImage();
        NativeMethods.SetRoundedCorners(this, _player.CornerRadius);
        ApplyLockState();
        UpdateLocalizedText();
        if (!_player.IsVisible) ApplyHidden();
        UpdateAudioGate();
    }

    /// <summary>外观包的律动样式目录变了（安装 / 停用 / 卸载）→ 重新解析并套用一次。
    /// 停用后 <see cref="ResolveVisualizer"/> 返回 null，播放器自动回退内置律动条，已存的 key 不丢。</summary>
    void OnVisualizersChanged()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { ApplyStyle(); }
            catch (Exception ex) { DzTrace.Log($"[MediaPlayer] 刷新律动样式失败: {ex.GetType().Name} {ex.Message}"); }
        }));
    }

    void OnSizeChanged(object s, SizeChangedEventArgs e)
    {
        if (MainContent.Visibility != Visibility.Visible) return;
        _player.Width = Width;
        _player.Height = Height;
        SaveCurrentSizeForMode();
        NativeMethods.UpdateRoundedCorners(this, _player.CornerRadius);
        UpdateResponsiveLayout();
        // 像素样式：窗口宽度变了列数会变，只有列数真的变了才重新 Apply（避免每帧重建频谱）
        var visualizer = ResolveVisualizer();
        if (visualizer != null && Bars != null && ComputeBarsColumns(visualizer.Spec) != Bars.BarCount)
            ApplyBarsSettings();
    }

    protected override void OnClosed(EventArgs e)
    {
        _saveDebounce.Stop();
        _tick?.Stop();
        _tick = null;
        if (_savePending) { _savePending = false; _widgetService.Save(); }
        if (_langChanged != null) _loc.LanguageChanged -= _langChanged;
        _langChanged = null;
        _widgetService.MediaPlayersChanged -= OnPlayersChanged;
        AppearancePackService.Instance.VisualizersChanged -= OnVisualizersChanged;
        _widgetService.LockChanged -= OnServiceLockChanged;
        _player.HoverExpandSettingsChanged -= OnHoverExpandSettingsChanged;
        _media.Changed -= OnMediaChanged;
        _snapDrag?.Detach();
        _snapResize?.Detach();
        _hover?.Dispose();
        // ponytail 2026-11-14(审查 P0-1): 释放媒体/音频服务持有计数 —— 最后一个播放器关闭时，
        // AudioLevelMeter 16ms 线程、AudioSpectrumCapture WASAPI 环回线程、MediaSessionService
        // 1s 轮询都会停下（此前只有 App.OnExit 才停）。
        if (_mediaConsumerAcquired)
        {
            _mediaConsumerAcquired = false;
            _media.ReleaseConsumer();
        }
        // Phase 1：收起/暂停时音频采集已在 2s 计时器里释放；这里停表并兜底释放一次。
        _audioReleaseTimer?.Stop();
        _audioReleaseTimer = null;
        _audioReleasePending = false;
        ReleaseAudioServices();
        base.OnClosed(e);
    }

    // ── 模式与布局 ──

    void ApplyMode()
    {
        bool vinyl = _player.Mode == MediaDisplayMode.Vinyl;
        if (BarsPanel != null) BarsPanel.Visibility = vinyl ? Visibility.Collapsed : Visibility.Visible;
        if (VinylPanel != null) VinylPanel.Visibility = vinyl ? Visibility.Visible : Visibility.Collapsed;

        if (vinyl)
        {
            MinWidth = 260; MinHeight = 200;
            Width = Math.Max(MinWidth, _player.VinylModeWidth ?? DesktopMediaPlayer.DefaultVinylWidth);
            Height = Math.Max(MinHeight, _player.VinylModeHeight ?? DesktopMediaPlayer.DefaultVinylHeight);
        }
        else
        {
            MinWidth = 220; MinHeight = 120;
            Width = Math.Max(MinWidth, _player.BarsModeWidth ?? DesktopMediaPlayer.DefaultBarsWidth);
            Height = Math.Max(MinHeight, _player.BarsModeHeight ?? DesktopMediaPlayer.DefaultBarsHeight);
        }
        UpdateResponsiveLayout();
        UpdateAudioGate();
    }

    void UpdateResponsiveLayout()
    {
        if (BarsPanel != null && _player.Mode == MediaDisplayMode.Bars)
        {
            // 隐藏下半部分时用 Hidden 而不是 Collapsed：占位仍然保留 → 条区高度不变，
            // 下方留空（透明），不会被自动撑大。
            TrackPanel.Visibility = _player.ShowTrackInfo ? Visibility.Visible : Visibility.Hidden;
            BarsControls.Visibility = _player.ShowControls ? Visibility.Visible : Visibility.Collapsed;
            Divider.Visibility = _player.ShowDivider ? Visibility.Visible : Visibility.Collapsed;
        }
        if (VinylPanel != null && _player.Mode == MediaDisplayMode.Vinyl)
        {
            bool info = _player.ShowVinylTrackPanel;
            VinylInfo.Visibility = info ? Visibility.Visible : Visibility.Collapsed;
            VinylControls.Visibility = _player.ShowControls ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    void SaveCurrentSizeForMode()
    {
        if (_player.Mode == MediaDisplayMode.Vinyl)
        {
            _player.VinylModeWidth = Width;
            _player.VinylModeHeight = Height;
        }
        else
        {
            _player.BarsModeWidth = Width;
            _player.BarsModeHeight = Height;
        }
    }

    // ── 外观 ──

    public void RefreshAppearance(DesktopMediaPlayer? player = null)
    {
        if (player != null) _player = player;
        ApplyStyle();
        ApplyFollow();
    }

    void ApplyStyle()
    {
        int r = _player.CornerRadius;
        bool barsTile = IsBarsTileMode();

        // 可见半径压到 Windows 给窗口切的那个值（8 DIP）：否则四个角上 DWM 切出来的玻璃
        // 会从 WPF 画的描边弧外面露出一小条（见 NativeMethods.VisibleCornerRadius）。
        int rv = NativeMethods.VisibleCornerRadius(r,
            _player.EnableLiquidGlass && !AcrylicHelper.ResolveSelfDrawn() && !barsTile);
        MainContent.CornerRadius = new CornerRadius(rv);
        BorderRoot.CornerRadius = new CornerRadius(rv);
        GlassBorder.CornerRadius = new CornerRadius(rv);
        FillRect.RadiusX = FillRect.RadiusY = rv;

        // 边框
        try
        {
            BorderRoot.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_player.BorderColor)!);
        }
        catch { }
        BorderRoot.BorderThickness = new Thickness(barsTile ? 0 : _player.BorderThickness);
        BorderRoot.InvalidateVisual();

        // 填充：磁贴模式的律动条整层透明
        if (barsTile)
        {
            FillRect.Fill = Brushes.Transparent;
        }
        else
        {
            bool glassCarriesFill = _player.EnableLiquidGlass && (_hover?.IsExpanded ?? false);
            try
            {
                FillRect.Fill = glassCarriesFill
                    ? AcrylicHelper.HitTestFill
                    : new SolidColorBrush((Color)ColorConverter.ConvertFromString(_player.FillColor)!);
            }
            catch { FillRect.Fill = Brushes.Transparent; }
        }
        FillRect.InvalidateVisual();

        ApplyBackgroundImage();
        ApplyAcrylic();
        ApplyTextColors();
        ApplyBarsSettings();
        ApplyPixelChrome();
        ApplyVinylSettings();
        ApplyQuickBar();
        ApplyLockState();

        bool collapsed = RestoreButton.Visibility == Visibility.Visible || _hover is { IsExpanded: false };
        if (PresentationSource.FromVisual(this) != null && !collapsed && !barsTile)
            NativeMethods.SetRoundedCorners(this, r);
        else if (barsTile)
            NativeMethods.DisableRoundedCorners(this);

        // 强调色跟外观设置挂钩，统一在这里收口
        UpdateAccent();
    }

    bool IsBarsTileMode() => _player.TileMode && _player.Mode == MediaDisplayMode.Bars;

    void ApplyTextColors()
    {
        Brush text, buttons;
        try { text = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_player.TextColor)!); }
        catch { text = Brushes.White; }
        try { buttons = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_player.ButtonColor)!); }
        catch { buttons = Brushes.White; }

        TitleText.Foreground = text;
        ArtistText.Foreground = WithAlpha(text, 0x99);
        VinylTitle.Foreground = text;
        VinylArtist.Foreground = WithAlpha(text, 0xB0);
        VinylAlbum.Foreground = WithAlpha(text, 0x80);
        BarsHint.Foreground = WithAlpha(text, 0x70);
        VinylHint.Foreground = WithAlpha(text, 0x88);
        // 分割线有自己的颜色（默认 #3CFFFFFF）；旧配置没有这个字段时回落到文字色的低透明版本
        Divider.Fill = string.IsNullOrWhiteSpace(_player.DividerColor)
            ? WithAlpha(text, 0x3C)
            : new SolidColorBrush(ParseColor(_player.DividerColor, Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF)));

        foreach (var path in new[]
                 {
                     BarsPlayIcon, VinylPlayIcon,
                 })
        {
            if (path != null) path.Stroke = buttons;
        }
        foreach (var btn in new[] { BarsPrevBtn, BarsNextBtn, VinylPrevBtn, VinylNextBtn })
        {
            if (btn?.Content is Path p) p.Stroke = WithAlpha(buttons, 0xE6);
        }
        LockBtn.Foreground = buttons;
        HideBtn.Foreground = buttons;
        ApplyRestoreIcon(buttons);
    }

    static SolidColorBrush WithAlpha(Brush source, byte alpha)
    {
        var c = source is SolidColorBrush scb ? scb.Color : Colors.White;
        var brush = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        brush.Freeze();
        return brush;
    }

    void ApplyRestoreIcon(Brush fallback)
    {
        var color = !string.IsNullOrEmpty(_player.IconColor) ? _player.IconColor : _player.ButtonColor;
        Brush ic;
        try { ic = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)!); }
        catch { ic = fallback; }
        var icon = string.IsNullOrEmpty(_player.IconChar) ? IconGlyph.Media : _player.IconChar;
        IconGlyph.Apply(RestoreIconChar, RestoreIconPath, icon, ic, 18);
    }

    void ApplyBarsSettings()
    {
        int n = Math.Clamp(_player.BarsCount, 0, 100);

        // 像素样式：条数 = 列数。列数由「单元大小 + 间隙」和条区实际宽度推出来，
        // 这样频谱分频段数和格子数始终一致（否则真频谱会因为长度对不上而退回模拟）。
        var visualizer = ResolveVisualizer();
        Bars.Visualizer = visualizer?.Spec;
        Bars.CellSize = Math.Clamp(_player.BarsCellSize, 0, 16);
        Bars.CellGap = _player.BarsCellGap >= 0 ? Math.Clamp(_player.BarsCellGap, 0, 4) : -1;
        if (visualizer != null) n = ComputeBarsColumns(visualizer.Spec);

        Bars.BarCount = n;
        Bars.BarWidth = _player.BarsBarWidth;
        Bars.Rounded = _player.BarsRounded;
        // 像素样式：面板上「覆盖样式配色」= 用用户自己的着色方式 / 颜色顶掉包里的色阶
        Bars.PaletteOverride = _player.BarsPaletteOverride;
        // 面板上是 1–100 档位，渲染侧要的是倍率
        Bars.Amplitude = DesktopMediaPlayer.AmplitudeFromLevel(_player.BarsAmplitude);
        Bars.Sensitivity = DesktopMediaPlayer.SensitivityFromLevel(_player.BarsSensitivity);
        // 真实响度：让条子跟着音乐本身的强弱走（不再只是合成正弦）
        // ponytail 2026-11-14(审查 P0-1): 音频采样线程改为「组件持有」——首次 Apply 时 Acquire，
        // OnClosed 时 Release；旧实现只有 App 退出才停，组件关掉后线程/WASAPI 环回还永久跑。
        // Phase 1：持有条件收紧为「窗口可见 && 正在播放 && 律动条形态」——
        // 暂停 / 收起 / 切唱片机 2s 后释放（见 UpdateAudioGate），不再常驻。
        Bars.EnergyProvider = static () => AudioLevelMeter.Level;

        // 律动数据源：真频谱（默认）/ 模拟。真频谱走 WASAPI 环回 + FFT，采不到会自动退回模拟。
        Bars.Source = string.IsNullOrEmpty(_player.BarsSource) ? "Spectrum" : _player.BarsSource;
        Bars.BandProvider = static () => AudioSpectrumCapture.Bands;
        if (_audioServiceAcquired) AudioSpectrumCapture.EnsureStarted(Math.Max(1, n));  // 条数变了要重建频段
        Bars.Reflection = _player.BarsReflection;
        Bars.ColorMode = _player.BarsColorMode;
        Bars.Color1 = ParseColor(_player.BarsColor, Color.FromRgb(0x7C, 0xF5, 0xFF));
        Bars.Color2 = ParseColor(_player.BarsColor2, Color.FromRgb(0xB5, 0x8C, 0xFF));
        Bars.AutoColorIntervalSec = Math.Max(1, _player.BarsAutoIntervalSec);
        // 律动帧率上限（0–100，0 = 停止逐帧刷新）。旧配置没有该字段 → 模型侧
        // BarsFpsEffective 回落到默认 30fps，行为不变。必须在 Apply 之前铺好。
        Bars.TargetFps = _player.BarsFpsEffective;
        Bars.Apply();
        UpdateResponsiveLayout();
        UpdateAudioGate();
    }

    // ── 像素律动（外观包 payload.visualizers）──

    /// <summary>当前播放器选中的像素律动样式；没选 / 插件停用 / 包被删时返回 null（回退内置条）。</summary>
    PixelVisualizerPackEntry? ResolveVisualizer()
    {
        var key = _player.BarsVisualizer;
        if (string.IsNullOrWhiteSpace(key)) return null;
        return AppearancePackService.Instance.FindVisualizer(key);
    }

    /// <summary>
    /// 当前真正生效的条数：像素样式下是算出来的列数，内置律动条下是 <see cref="DesktopMediaPlayer.BarsCount"/>。
    /// 频谱采集的频段数必须跟它一致 —— 否则 <c>TakeSpectrumBands</c> 长度对不上会静默退回合成律动。
    /// </summary>
    int EffectiveBarCount()
    {
        var visualizer = ResolveVisualizer();
        if (visualizer != null && Bars != null && Bars.BarCount > 0) return Bars.BarCount;
        return Math.Clamp(_player.BarsCount, 0, 100);
    }

    /// <summary>条区能排下几列（DIP）。窗口尺寸变化时只在这个数变了才重新 Apply。</summary>
    int ComputeBarsColumns(PixelVisualizerSpec spec)
    {
        // 条区 = 窗口宽 − 左右 18 padding − 两侧边框（默认 1 px，用户可调粗）
        double border = Math.Max(0, _player.BorderThickness) * 2;
        double widthDip = Math.Max(40, (double.IsNaN(Width) || Width <= 0 ? _player.Width : Width) - 36 - border);
        var dpi = VisualTreeHelper.GetDpi(this);
        return PixelVisualizer.ColumnsFor(spec, widthDip, dpi.DpiScaleX,
            Math.Clamp(_player.BarsCellSize, 0, 16), _player.BarsCellGap >= 0 ? _player.BarsCellGap : -1);
    }

    /// <summary>当前样式是否要求「方块分割线」。</summary>
    bool IsPixelDivider()
    {
        var chrome = ResolveVisualizer()?.Spec.Chrome;
        return chrome != null && string.Equals(chrome.Divider, "blocks", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 曲名下划线的颜色：跟当前样式色阶走（取最亮的一档），有封面取色时优先封面主色。
    /// 不能拿 <c>BarsColor</c> —— 像素模式下配色那三行是置灰的，琥珀 / 苔绿 / 近白样式会配出一条青色线。
    /// </summary>
    Color UnderlineColor(PixelVisualizerSpec? spec)
    {
        if (Bars.PixelAccentA is Color accent) return accent;
        var fallback = ParseColor(_player.BarsColor, Color.FromRgb(0x7C, 0xF5, 0xFF));
        var ramp = spec?.Palette?.Ramp;
        if (ramp == null) return fallback;
        var best = fallback;
        double bestLum = -1;
        foreach (var text in ramp)
        {
            if (PixelVisualizerSpecValidator.ParseColor(text) is not { } color) continue;
            double lum = 0.299 * color.R + 0.587 * color.G + 0.114 * color.B;
            if (lum <= bestLum) continue;
            bestLum = lum;
            best = color;
        }
        return best;
    }

    /// <summary>重画点阵下划线的色块（颜色见 <see cref="UnderlineColor"/>）。</summary>
    void ApplyTrackUnderlineColor(PixelVisualizerSpec? spec)
    {
        if (TrackUnderline == null) return;
        TrackUnderline.Fill = CreateBlockBrush(
            WithAlpha(new SolidColorBrush(UnderlineColor(spec)), 0x8C).Color, 2, 2, 1);
    }

    /// <summary>
    /// 像素外壳：样式包可以要求「分割线打散成方块 / 控制图标换成像素字形 /
    /// 曲名下加一行点阵下划线」。全部是可选项，没开就保持现状。
    /// </summary>
    void ApplyPixelChrome()
    {
        var spec = ResolveVisualizer()?.Spec;
        var chrome = spec?.Chrome;
        bool pixelDivider = chrome != null
            && string.Equals(chrome.Divider, "blocks", StringComparison.OrdinalIgnoreCase);
        bool pixelIcons = chrome != null
            && string.Equals(chrome.Icons, "pixel", StringComparison.OrdinalIgnoreCase);
        bool underline = chrome?.TrackUnderline == true;

        // 分割线：3 px 方块 + 2 px 断口，颜色仍跟随用户设的分割线色（强调色在 UpdateAccent 里换过）
        if (pixelDivider)
        {
            var color = Divider.Fill is SolidColorBrush scb
                ? scb.Color
                : ParseColor(_player.DividerColor, Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF));
            Divider.Fill = CreateBlockBrush(color, 3, 2, 1);
        }
        else
        {
            ApplyTextColors();   // 还原成普通实线（ApplyTextColors 会按配置重建 Fill）
        }

        // 曲名下划线 + 字号降一档
        if (TrackUnderline != null)
        {
            TrackUnderline.Visibility = underline ? Visibility.Visible : Visibility.Collapsed;
            if (underline) ApplyTrackUnderlineColor(spec);
            TitleText.FontSize = underline ? 13.5 : 15;
        }

        _pixelIcons = pixelIcons;
        ApplyControlGlyphs();
    }

    /// <summary>把三个控制按钮的 Path 换成像素字形（或换回矢量描边）。</summary>
    void ApplyControlGlyphs()
    {
        var playing = _lastMediaPlaying;
        var buttons = new[]
        {
            (Path: BarsPrevBtn?.Content as Path, Kind: "prev"),
            (Path: BarsPlayIcon, Kind: playing ? "pause" : "play"),
            (Path: BarsNextBtn?.Content as Path, Kind: "next"),
        };
        foreach (var (path, kind) in buttons)
        {
            if (path == null) continue;
            if (_pixelIcons && MediaPixelGlyphs.TryGet(kind, out var bits))
            {
                path.Data = MediaPixelGlyphs.ToGeometry(bits);
                path.Fill = path.Stroke is SolidColorBrush sb ? sb : new SolidColorBrush(Colors.White);
                path.Stroke = null;
                path.StrokeThickness = 0;
                path.Stretch = Stretch.Uniform;
            }
            else
            {
                var key = kind switch
                {
                    "prev" => "Icon.MediaPrev",
                    "next" => "Icon.MediaNext",
                    "pause" => "Icon.MediaPause",
                    _ => "Icon.MediaPlay",
                };
                if (Application.Current?.TryFindResource(key) is Geometry geo) path.Data = geo;
                path.Fill = null;
                // 颜色显式从配置取：像素模式下 Fill 是白/灰，拿它当还原色会把自定义按钮色弄丢
                path.Stroke = kind is "pause" or "play"
                    ? new SolidColorBrush(Colors.White)
                    : ButtonBrush();
                path.StrokeThickness = kind is "pause" or "play" ? 1.6 : 1.4;
            }
        }
    }

    /// <summary>按钮色（= 配置里的 ButtonColor，带默认 85% 白）。像素图标还原时用它。</summary>
    SolidColorBrush ButtonBrush()
    {
        var c = ParseColor(_player.ButtonColor, Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        return new SolidColorBrush(Color.FromArgb(0xE6, c.R, c.G, c.B));
    }

    /// <summary>横向量块画刷：把一条 1 px 线打散成「方块 + 断口」（分割线 / 下划线 / 虚线段都用它）。</summary>
    static Brush CreateBlockBrush(Color color, double block, double gap, double height)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            dc.DrawRectangle(brush, null, new Rect(0, 0, block, height));
        }
        group.Freeze();
        var tile = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, block + gap, height),
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top,
        };
        tile.Freeze();
        return tile;
    }

    void ApplyVinylSettings()
    {        Disc.SpinSeconds = _player.VinylSpinSeconds;
        // 兜底封面开关是"每个组件一份"，服务是单例 → 以最后应用外观的那个组件为准
        _media.FetchExternalArtwork = _player.FetchCover;
        UpdateResponsiveLayout();
    }

    static Color ParseColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try { return (Color)ColorConverter.ConvertFromString(hex)!; }
        catch { return fallback; }
    }

    void ApplyQuickBar()
    {
        // 磁贴模式（两种形态都隐藏锁/最小化按钮）
        var vis = _player.TileMode ? Visibility.Collapsed : Visibility.Visible;
        LockBtn.Visibility = vis;
        HideBtn.Visibility = vis;
        HoverHighlight.ApplyControlOpacity(_player.ControlOpacity, new UIElement[] { LockBtn, HideBtn });
    }

    // ── 背景图 ──

    void ApplyBackgroundImage()
    {
        try
        {
            bool barsTile = IsBarsTileMode();
            if (!barsTile && !string.IsNullOrEmpty(_player.BackgroundImagePath)
                && System.IO.File.Exists(_player.BackgroundImagePath))
            {
                var bi = new System.Windows.Media.Imaging.BitmapImage();
                bi.BeginInit();
                bi.UriSource = new Uri(_player.BackgroundImagePath);
                bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bi.DecodePixelWidth = 1920;
                bi.EndInit();
                bi.Freeze();
                BgImage.Source = bi;
                BgImageBorder.Visibility = Visibility.Visible;
                BgImage.Opacity = Math.Max(0.01, _player.BackgroundImageOpacity / 100.0);
            }
            else
            {
                BgImage.Source = null;
                BgImageBorder.Visibility = Visibility.Collapsed;
                BgImage.Opacity = 0;
            }
        }
        catch { BgImage.Source = null; BgImageBorder.Visibility = Visibility.Collapsed; }
    }

    // ── 玻璃 ──

    /// <summary>自绘背板（方案①：壁纸采样 + 可变半径模糊）。与分区/时钟/日历/便签/面板
    /// 共用同一个 <see cref="WallpaperBackdropLayer"/>；由 <see cref="TryApplyWallpaperBackdrop"/> 按需建。</summary>
    WallpaperBackdropLayer? _wallpaperBackdrop;

    public void ApplyAcrylic()
    {
        bool expanded = _hover?.IsExpanded ?? false;
        if (_player.EnableLiquidGlass && expanded && !IsBarsTileMode())
        {
            // 渲染方案 = 壁纸采样 → 自绘背板（半径真正生效）；壁纸不可用/方案=DWM → 落回 DWM。
            if (!TryApplyWallpaperBackdrop(_player.FillColor))
            {
                var result = AcrylicHelper.EnableBlurComposite(this, _player.GlassBlurAmount,
                    _player.FillColor, 1.0, _player.GlassColorMode,
                    _player.GlassTintOpacity, _player.GlassTintLuminosity,
                    AcrylicHelper.ResolveAccentState(_player.GlassMaterial),
                    AcrylicHelper.ResolveUseClassicBlur(_player.GlassMaterial));
                if (!result.Success)
                    System.Diagnostics.Debug.WriteLine($"[MediaPlayer] EnableBlur failed: {result.Error}");
            }

            // 边框跟随分区：不再叠那条彩色渐变（CreateChromaticBorder 是液态玻璃的旧装饰）。
            // 玻璃开着时可见边框就是 ApplyStyle 里设的「边框颜色 / 线宽」。
            if (GlassBorder != null)
                GlassBorder.BorderThickness = new Thickness(0);
        }
        else
        {
            DisableGlass();
            if (GlassBorder != null) GlassBorder.BorderThickness = new Thickness(0);
        }
    }

    /// <summary>设置页切「渲染方案 / 重新采样」后重画玻璃。
    /// ApplyStyle 内部会调 ApplyAcrylic，而且圆角偏好也要按新方案重算
    /// （采样通道不必压到 DWM 的 8px 可见半径）。</summary>
    public void RefreshGlass() => ApplyStyle();

    /// <summary>材质 = 「自绘背板」通道时，把壁纸采样层插到填充层之下并关掉 DWM 玻璃。
    /// 返回 true = 背板已接管；壁纸不可用 / 方案是 DWM → false（调用方回退 DWM）。
    ///
    /// ponytail 2026-12-13: 播放器原来**无条件走 DWM**，全局的「壁纸采样渲染」开关对它
    /// 完全没用（模糊半径调不动、材质不着色）。这里与分区/时钟/日历/便签/面板共用同一个
    /// <see cref="WallpaperBackdropLayer"/>。</summary>
    bool TryApplyWallpaperBackdrop(string fillColorStr)
    {
        // 回退 DWM 前必须先把背板藏起来 —— 它是不透明的壁纸裁剪图，留着会盖住 DWM
        // 玻璃与着色，表现为"改颜色没反应"（见 ZoneWindow / ClockWidget 同款注释）。
        if (!AcrylicHelper.ResolveSelfDrawn())
        {
            _wallpaperBackdrop?.SetVisible(false);
            return false;
        }
        _wallpaperBackdrop ??= WallpaperBackdropLayer.TryCreate();
        if (_wallpaperBackdrop == null) return false;

        _wallpaperBackdrop.Attach(MainContent, FillRect);
        _wallpaperBackdrop.SetVisible(true);
        _wallpaperBackdrop.BindWindow(this);
        _wallpaperBackdrop.SetAppearance(this,
            AcrylicHelper.ResolveSelfDrawnRadiusPx(_player.GlassBlurAmount),
            AcrylicHelper.ResolveBackdropTint(fillColorStr, 1.0, _player.GlassColorMode,
                _player.GlassTintOpacity, _player.GlassTintLuminosity),
            AcrylicHelper.ResolveNoiseOpacity(_player.GlassMaterial));
        AcrylicHelper.DisableBlur(this);   // 自绘时不能同时挂着 DWM 模糊（会叠两次）
        return true;
    }

    /// <summary>关掉这一帧的玻璃：DWM 模糊 + 自绘背板**一起收**。两套方案必须同步关，
    /// 否则切到采样方案后，收起/隐藏只关掉 DWM，背板还亮在那儿。</summary>
    void DisableGlass()
    {
        AcrylicHelper.DisableBlur(this);
        _wallpaperBackdrop?.SetVisible(false);
    }

    void ReapplyAcrylic()
    {
        NativeMethods.SetRoundedCorners(this, _player.CornerRadius);
        ApplyAcrylic();
        UpdateAudioGate();
    }

    void OnHoverCollapsed()
    {
        DisableGlass();
        NativeMethods.DisableRoundedCorners(this);
        NativeMethods.DisableDwmFrameShadow(this);
        UpdateAudioGate();       // 收起成恢复按钮后条区不再显示 → 采集可以停
    }

    void OnHoverExpandSettingsChanged() => _hover?.SetEnabled(_player.EnableRestoreButton);

    // ── 媒体状态 ──

    void OnMediaChanged() => RefreshMediaState();

    void OnPlayersChanged()
    {
        if (!IsLoaded) return;
        var latest = _widgetService.MediaPlayers.FirstOrDefault(p => p.Id == _player.Id);
        if (latest != null) _player = latest;
        if (!_player.IsVisible && _hover != null && _hover.IsExpanded && !_hover.IsCollapsePending
            && MainContent.Visibility == Visibility.Visible)
            _hover.SnapToCollapsed();
        ApplyStyle();
        // ApplyFollow 内部会 RefreshMediaState（跟随对象/进度都可能在这次改动里换了）
        ApplyFollow();
    }

    void RefreshMediaState()
    {
        if (TitleText == null) return;
        var now = CurrentNow();
        bool pausedByUser = _player.Paused;
        bool playing = now.IsPlaying && !pausedByUser;
        bool noMedia = !now.HasSession;

        Bars.SetPlaying(now.IsPlaying, pausedByUser);
        Disc.SetPlaying(now.IsPlaying, pausedByUser);
        Arm.SetPlaying(now.IsPlaying && !pausedByUser);
        Disc.Cover = CurrentArt();

        string title = string.IsNullOrWhiteSpace(now.Title) ? "" : now.Title;
        string artist = now.ArtistText;
        string album = now.AlbumText;

        // 认不出曲目（只知道"有声音在放"）→ 不显示任何曲目内容，只保留播放状态；
        // 彻底没有媒体时才显示"未检测到正在播放的媒体"。
        bool unknownTrack = now.HasSession && title.Length == 0;
        TitleText.Text = noMedia ? _loc["Media.NoMedia"] : title;
        ArtistText.Text = noMedia || unknownTrack
            ? ""
            : string.IsNullOrEmpty(album) ? artist : $"{artist} · {album}";
        VinylTitle.Text = noMedia ? _loc["Media.NoMedia"] : title;
        VinylArtist.Text = unknownTrack ? "" : artist;
        VinylAlbum.Text = unknownTrack ? "" : album;

        // 无媒体 / 媒体暂停 / 用户勾了「暂停」：条区不画，给一行提示
        bool showHint = noMedia || pausedByUser || !now.IsPlaying;
        BarsHint.Text = noMedia ? _loc["Media.NoMediaHint"] : _loc["Media.Paused"];
        BarsHint.Visibility = showHint ? Visibility.Visible : Visibility.Collapsed;
        // 唱片机的曲目区已经会显示「未在播放」，这里只在用户勾了暂停时补一句，避免重复
        VinylHint.Text = _loc["Media.Paused"];
        VinylHint.Visibility = pausedByUser ? Visibility.Visible : Visibility.Collapsed;

        UpdatePlayIcons(now.IsPlaying);
        UpdateAccent();
        UpdateAudioGate();
    }

    // ── 音频采集的按需持有（Phase 1）──

    /// <summary>现在该不该跑音频采集：窗口真的可见 + 律动条形态 + 媒体在播（且用户没勾暂停）。
    /// 唱片机形态只需要旋转/封面，用不到 WASAPI 环回，也一并排除。</summary>
    private bool ShouldRunAudio()
    {
        if (!_player.IsVisible || !IsVisible) return false;
        if (WindowState == WindowState.Minimized) return false;
        if (_player.Mode != MediaDisplayMode.Bars) return false;
        if (MainContent.Visibility != Visibility.Visible) return false;
        // 「最小化到恢复按钮」收起状态：条区根本没显示，不需要采集
        if (_player.EnableRestoreButton && _hover is { IsExpanded: false }) return false;
        var now = CurrentNow();
        return now.IsPlaying && !_player.Paused;
    }

    /// <summary>状态变化时调用：需要就立即拿回来；不需要就 2s 后释放
    /// （暂停/恢复、切歌、拖动窗口这类瞬时状态不来回起停采集线程）。</summary>
    private void UpdateAudioGate()
    {
        if (ShouldRunAudio())
        {
            CancelAudioRelease();
            if (_audioServiceAcquired) return;
            _audioServiceAcquired = true;
            AudioLevelMeter.Acquire();
            AudioSpectrumCapture.Acquire();
            AudioSpectrumCapture.EnsureStarted(Math.Max(1, EffectiveBarCount()));
            return;
        }

        if (!_audioServiceAcquired || _audioReleasePending) return;
        _audioReleasePending = true;
        _audioReleaseTimer ??= CreateAudioReleaseTimer();
        _audioReleaseTimer.Stop();
        _audioReleaseTimer.Start();
    }

    private DispatcherTimer CreateAudioReleaseTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _audioReleasePending = false;
            if (ShouldRunAudio()) return;
            ReleaseAudioServices();
        };
        return timer;
    }

    private void CancelAudioRelease()
    {
        _audioReleasePending = false;
        _audioReleaseTimer?.Stop();
    }

    private void ReleaseAudioServices()
    {
        if (!_audioServiceAcquired) return;
        _audioServiceAcquired = false;
        AudioLevelMeter.Release();
        AudioSpectrumCapture.Release();
    }

    // ── 当前数据源（自动 / 跟随指定应用 / 插件数据源）──

    /// <summary>统一「固定源」概念：跟随某个应用或选了插件数据源时，都用心跳 + 本地快照；
    /// 两个都空 = 自动跟随系统媒体会话（服务单例的 1s 轮询 + Changed）。</summary>
    bool HasPinnedSource => _follow.Length > 0 || _dataSourceKey.Length > 0;

    /// <summary>
    /// 当前曲目的优先级：跟随的应用 &gt; 插件数据源（且该源此刻有内容）&gt; 系统媒体会话。
    /// 插件源找不到（插件被禁用/卸载）或这一轮没内容时自然回退系统源。
    /// </summary>
    MediaNowPlaying CurrentNow()
    {
        if (_follow.Length > 0) return _pinnedNow;
        if (_dataSourceKey.Length > 0 && _pinnedNow.HasSession) return _pinnedNow;
        return _media.Now;
    }

    System.Windows.Media.Imaging.BitmapSource? CurrentArt()
    {
        if (_follow.Length > 0) return _pinnedArt;
        if (_dataSourceKey.Length > 0 && _pinnedNow.HasSession) return _pinnedArt;
        return _media.Artwork;
    }

    /// <summary>
    /// 「跟随的应用」的当前值。**从 WidgetService 的集合里读**，而不是只读缓存的
    /// <see cref="_player"/> —— 属性面板预览时改的是集合里的那个实例，组件缓存的那份
    /// 引用在某些路径上（面板克隆 / 重建）可能不是同一个对象，只认缓存就会出现
    /// "要关掉设置界面重开才同步"。
    /// </summary>
    string CurrentFollowSetting()
    {
        var live = _widgetService.MediaPlayers.FirstOrDefault(p => p.Id == _player.Id);
        return (live ?? _player).FollowSession ?? "";
    }

    /// <summary>把「跟随的应用」落到运行时：变了就重建本地快照 + 起停心跳。</summary>
    void ApplyFollow()
    {
        bool changed = false;
        var wantFollow = CurrentFollowSetting();
        if (!string.Equals(wantFollow, _follow, StringComparison.OrdinalIgnoreCase))
        {
            _follow = wantFollow;
            changed = true;
        }
        var wantSource = CurrentDataSourceSetting();
        if (!string.Equals(wantSource, _dataSourceKey, StringComparison.Ordinal))
        {
            _dataSourceKey = wantSource;
            changed = true;
        }
        if (changed)
        {
            _pinnedNow = MediaNowPlaying.Empty;
            _pinnedArt = null;
            if (HasPinnedSource) _ = RefreshPinnedAsync();
        }
        EnsureTick();
        RefreshMediaState();
    }

    /// <summary>「数据源」下拉的当前值（<c>&lt;pluginId&gt;/&lt;sourceId&gt;</c>，空 = 系统媒体会话）。
    /// 与 <see cref="CurrentFollowSetting"/> 同一写法：必须读集合里的活实例。</summary>
    string CurrentDataSourceSetting()
    {
        var live = _widgetService.MediaPlayers.FirstOrDefault(p => p.Id == _player.Id);
        return (live ?? _player).DataSourceKey ?? "";
    }

    /// <summary>属性面板改完「跟随的应用」后直接叫一下：不等预览回调、也不等下一次心跳。</summary>
    public void RefreshFollow() => RefreshFromPlayerSettings();

    /// <summary>属性面板改完「数据源」后直接叫一下：立即切源，并让被互斥清掉的跟随设置一起落下。</summary>
    public void RefreshDataSource() => RefreshFromPlayerSettings();

    void RefreshFromPlayerSettings()
    {
        var live = _widgetService.MediaPlayers.FirstOrDefault(p => p.Id == _player.Id);
        if (live != null) _player = live;
        ApplyFollow();
    }

    /// <summary>只有"跟了某个应用 / 选了插件数据源"时才需要每秒心跳。</summary>
    void EnsureTick()
    {
        if (HasPinnedSource)
        {
            if (_tick != null) return;
            _tick = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(1),
            };
            _tick.Tick += OnTick;
            _tick.Start();
        }
        else
        {
            _tick?.Stop();
            _tick = null;
        }
    }

    void OnTick(object? sender, EventArgs e)
    {
        if (_ticking || !HasPinnedSource) return;
        _ = RefreshPinnedAsync();
    }

    /// <summary>固定源模式下每秒读一次数据（跟随指定会话 / 插件数据源）。</summary>
    async Task RefreshPinnedAsync()
    {
        if (!HasPinnedSource || _ticking) return;
        _ticking = true;
        try
        {
            if (_follow.Length > 0)
            {
                var snap = await _media.ReadSessionAsync(_follow);
                if (!string.Equals(_follow, CurrentFollowSetting(), StringComparison.OrdinalIgnoreCase))
                    return;                                  // 期间用户改了跟随对象 → 丢弃
                _pinnedNow = snap?.Now ?? MediaNowPlaying.Empty;
                _pinnedArt = snap?.Artwork;
            }
            else
            {
                var key = _dataSourceKey;
                var entry = PluginIntegrationService.Instance.Find(key);
                if (entry == null)
                {
                    // 插件被禁用/卸载 → 快照清空；CurrentNow 自然回退系统媒体会话，不卡住渲染。
                    _pinnedNow = MediaNowPlaying.Empty;
                    _pinnedArt = null;
                }
                else
                {
                    var snap = await PluginIntegrationService.Instance.ReadAsync(entry);
                    if (!string.Equals(key, CurrentDataSourceSetting(), StringComparison.Ordinal))
                        return;                              // 期间用户换了数据源 / 清空 → 丢弃
                    if (_follow.Length > 0) return;          // 期间用户改回跟随某个应用 → 本轮到此为止
                    _pinnedNow = snap?.Now ?? MediaNowPlaying.Empty;
                    _pinnedArt = snap?.Artwork;
                }
            }
            RefreshMediaState();
        }
        finally
        {
            _ticking = false;
        }
    }

    /// <summary>自测台用：当前真正用于渲染的曲目（自动 / 跟随 / 插件源已按优先级解析）。</summary>
    internal MediaNowPlaying DebugCurrentNow() => CurrentNow();

    // ── P2：封面主色 ──

    /// <summary>封面换了才重算主色（一首歌里 RefreshMediaState 会被调很多次）。</summary>
    void UpdateAccent()
    {
        var art = CurrentArt();
        if (_player.AccentFromCover)
        {
            if (ReferenceEquals(art, _accentArt)) return;
            _accentArt = art;
            _accent = MediaPalette.GetAccent(art);
            ApplyAccentColors();
        }
        else if (_accent != null)
        {
            _accent = null;
            _accentArt = null;
            ApplyAccentColors();
        }
    }

    /// <summary>把强调色铺到"有身份的地方"：律动条、分割线、唱片机中心标签。
    /// 没有强调色（没封面 / 封面没主色 / 用户没开）时全部回到手设颜色。</summary>
    void ApplyAccentColors()
    {
        var c1 = ParseColor(_player.BarsColor, Color.FromRgb(0x7C, 0xF5, 0xFF));
        var c2 = ParseColor(_player.BarsColor2, Color.FromRgb(0xB5, 0x8C, 0xFF));

        Color bars1 = c1, bars2 = c2;
        if (_accent is Color a && _player.BarsColorMode != "Auto")
        {
            bars1 = a;
            bars2 = _player.BarsColorMode == "Single" ? a : MediaPalette.Companion(a);
        }
        Bars.SetColors(bars1, bars2);
        // 像素样式的配色以样式包为准；只有「封面取色」真的取到色时才替换色阶两端，
        // 中间档位保留 —— 包的性格还在，跟专辑变色的能力也不丢。
        bool accentActive = _accent is Color;
        Bars.PixelAccentA = accentActive ? bars1 : null;
        Bars.PixelAccentB = accentActive ? bars2 : null;

        // 分割线：保留用户设的透明度，只换色相
        var dividerBase = string.IsNullOrWhiteSpace(_player.DividerColor)
            ? Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF)
            : ParseColor(_player.DividerColor, Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF));
        Divider.Fill = new SolidColorBrush(_accent is Color acc
            ? MediaPalette.WithAlpha(acc, dividerBase.A == 0 ? (byte)0x3C : dividerBase.A)
            : dividerBase);
        // 分割线是「方块像素」样式时，换色也要保持方块，不能被打回实线
        if (IsPixelDivider() && Divider.Fill is SolidColorBrush solid)
            Divider.Fill = CreateBlockBrush(solid.Color, 3, 2, 1);

        // 唱片机：中心标签（无封面时）与提示文字用强调色
        Disc.AccentColor = _accent ?? c1;

        // 点阵下划线也吃这份强调色（有封面取色时会换），这里跟着重画一次
        if (TrackUnderline is { Visibility: Visibility.Visible })
            ApplyTrackUnderlineColor(ResolveVisualizer()?.Spec);
    }

    void UpdatePlayIcons(bool mediaPlaying)
    {
        _lastMediaPlaying = mediaPlaying;
        var key = mediaPlaying ? "Icon.MediaPause" : "Icon.MediaPlay";
        // 唱片机图标永远走矢量（像素外壳只作用于律动条形态）
        if (Application.Current != null && Application.Current.TryFindResource(key) is Geometry vinylGeo)
        {
            if (VinylPlayIcon != null) VinylPlayIcon.Data = vinylGeo;
        }
        if (_pixelIcons)
        {
            ApplyControlGlyphs();   // 像素字形要跟着播放状态换 play / pause
            return;
        }
        if (Application.Current != null && Application.Current.TryFindResource(key) is Geometry geo)
        {
            if (BarsPlayIcon != null) BarsPlayIcon.Data = geo;
        }
    }

    void UpdateLocalizedText()
    {
        if (CtxSettings == null) return;
        CtxSettings.Header = _loc["Media.Settings"];
        CtxMinimize.Header = _loc["Media.Minimize"];
        CtxLock.Header = _loc[_player.IsLocked ? "Common.Unlock" : "Common.Lock"];
        CtxDelete.Header = _loc["Media.Delete"];
        RefreshMediaState();
    }

    // ── 控制按钮 ──

    /// <summary>跟随指定应用时，控制指令只发给那个会话；自动模式下传 null（服务自己挑）。</summary>
    string? FollowAumidOrNull() => _follow.Length > 0 ? _follow : null;

    // ponytail 2026-11-14(审计修订 perf P1-7): async void 事件处理器必须自带 try/catch ——
    // 异常若逃到 Dispatcher，会走全局未处理异常；连续任务键连点时容易变成弹框/中断。
    async void PlayPause_Click(object s, RoutedEventArgs e)
    {
        try { await _media.TogglePlayPauseAsync(FollowAumidOrNull()); }
        catch (Exception ex) { DzTrace.Log($"[MediaPlayer] 播放/暂停失败: {ex.GetType().Name} {ex.Message}"); }
    }

    async void Prev_Click(object s, RoutedEventArgs e)
    {
        try { await _media.PreviousAsync(FollowAumidOrNull()); }
        catch (Exception ex) { DzTrace.Log($"[MediaPlayer] 上一曲失败: {ex.GetType().Name} {ex.Message}"); }
    }

    async void Next_Click(object s, RoutedEventArgs e)
    {
        try { await _media.NextAsync(FollowAumidOrNull()); }
        catch (Exception ex) { DzTrace.Log($"[MediaPlayer] 下一曲失败: {ex.GetType().Name} {ex.Message}"); }
    }

    // ── 点击切换播放 / 拖动 ──

    /// <summary>单击条区或唱片 = 播放/暂停（可关）。判定放在窗口层：
    /// SnapDrag 会 CaptureMouse，子元素的 MouseLeftButtonUp 收不到事件。</summary>
    void Window_PreviewMouseLeftButtonUp(object s, MouseButtonEventArgs e)
    {
        bool inside = _pressedInsideContent;
        _pressedInsideContent = false;
        if (!inside || e.ChangedButton != MouseButton.Left) return;
        if (!_player.ClickToToggle || _player.IsLocked) return;
        var d = e.GetPosition(this) - _pressPoint;
        if (Math.Abs(d.X) > 4 || Math.Abs(d.Y) > 4) return;
        _ = _media.TogglePlayPauseAsync(FollowAumidOrNull());
    }

    void Window_PreviewMouseLeftButtonDown(object s, MouseButtonEventArgs e)
    {
        _pressPoint = e.GetPosition(this);
        _pressedInsideContent = false;
        var src = e.OriginalSource as DependencyObject;
        while (src != null && src != s)
        {
            if (src is Button) return;
            if (src is Border b && b.Tag is string tag
                && (tag == "TL" || tag == "TR" || tag == "BL" || tag == "BR")) return;
            src = VisualTreeHelper.GetParent(src);
        }
        if (RestoreButton.Visibility == Visibility.Visible) return;
        if (_player.IsLocked) return;

        _pressedInsideContent = _player.Mode == MediaDisplayMode.Bars
            ? BarsRoot.IsMouseOver
            : DiscHost.IsMouseOver;

        _snapDrag?.Start(e, () =>
        {
            DesktopLayer.BringToFront(this);
            _player.X = Left; _player.Y = Top;
        });
    }

    void ResizeGrip_Down(object s, MouseButtonEventArgs e)
    {
        if (s is not Border g || g.Tag is not string tag) return;
        if (_player.IsLocked) { e.Handled = true; return; }
        bool left = tag == "TL" || tag == "BL";
        bool top = tag == "TL" || tag == "TR";
        _snapResize?.Start(e, left, top, !left, !top, 220, 120, () =>
        {
            _player.Width = Width;
            _player.Height = Height;
            SaveCurrentSizeForMode();
            _widgetService.UpdateMediaPlayer(_player);
        });
        e.Handled = true;
    }

    void HideBtn_Click(object s, RoutedEventArgs e) => HidePlayer();
    void HideBtn_MouseDown(object s, MouseButtonEventArgs e) => e.Handled = true;

    // ponytail 2026-12-05: 右键「最小化」不能再走 WindowState.Minimized —— 这些透明
    // 无边框、无任务栏按钮的桌面窗口一旦被最小化，会缩到桌面左下角且很难恢复
    // （用户反馈的现象）。改走与标题栏隐藏完全同一条路径 HidePlayer()：由
    // EnableRestoreButton 决定是折叠成恢复按钮还是彻底隐藏。语义与分区右键
    //「最小化」的 HideZone_Click → HideZone() 一致。
    void Minimize_Click(object s, RoutedEventArgs e) => HidePlayer();

    void LockBtn_Click(object s, RoutedEventArgs e)
    {
        bool locked = !_player.IsLocked;
        _player.IsLocked = locked;
        _widgetService.SetLocked(_player.Id.ToString(), locked);
        ApplyLockState();
        _widgetService.UpdateMediaPlayer(_player);
    }

    void OnServiceLockChanged(string id, bool locked)
    {
        if (id != _player.Id.ToString()) return;
        // ponytail 2026-12-05: 不能比 _player.IsLocked —— WidgetService.SetLocked 先改模型
        // 再抛 LockChanged，此处模型必然已同步，比模型会永远早退、界面停在旧状态。
        // 与「上一次真正画上去的状态」比较，才能让属性面板（或任何外部来源）的锁定即时生效。
        if (_lockVisualApplied == locked) return;
        _player.IsLocked = locked;
        ApplyLockState();
    }

    void ApplyLockState()
    {
        if (LockBtn == null) return;
        LockBtn.Content = _player.IsLocked ? "🔒" : "🔓";
        CtxLock.Header = _loc[_player.IsLocked ? "Common.Unlock" : "Common.Lock"];
        var gripVis = _player.IsLocked ? Visibility.Collapsed : Visibility.Visible;
        foreach (var grip in FindResizeGrips(this)) grip.Visibility = gripVis;
        if (_player.IsLocked && IsVisible) NativeMethods.PinBelowProgman(this);
        // ponytail 2026-12-05: 登记「已画到界面上的状态」，供 OnServiceLockChanged 判重。
        _lockVisualApplied = _player.IsLocked;
    }

    void Settings_Click(object s, RoutedEventArgs e) => PropertyWindowService.OpenOrFocus(_player, this);

    void Delete_Click(object s, RoutedEventArgs e)
    {
        if (MessageBox.Show(_loc["Media.DeleteConfirm"], _loc["Media.DeleteTitle"],
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        _widgetService.DeleteMediaPlayer(_player.Id);
        Close();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        double delta = e.Delta > 0 ? 0.05 : -0.05;
        _player.Opacity = Math.Clamp(_player.Opacity + delta, 0.1, 1.0);
        Opacity = _player.Opacity;
        _widgetService.UpdateMediaPlayer(_player);
        e.Handled = true;
    }

    static IEnumerable<Border> FindResizeGrips(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Border b && b.Tag is string tag
                && (tag == "TL" || tag == "TR" || tag == "BL" || tag == "BR"))
                yield return b;
            foreach (var nested in FindResizeGrips(child))
                yield return nested;
        }
    }

    // ── 显示/隐藏（与时钟同款） ──

    public void ShowPlayer(bool skipResync = false, double waveDelayMs = 0)
    {
        if (!IsVisible) Show();
        ApplyMode();
        Left = _player.X;
        Top = _player.Y;
        if (_player.Mode == MediaDisplayMode.Vinyl)
        {
            Width = Math.Max(MinWidth, _player.VinylModeWidth ?? 500);
            Height = Math.Max(MinHeight, _player.VinylModeHeight ?? 320);
        }
        else
        {
            Width = Math.Max(MinWidth, _player.BarsModeWidth ?? 380);
            Height = Math.Max(MinHeight, _player.BarsModeHeight ?? 190);
        }

        if (waveDelayMs > 0)
        {
            MainContent.Visibility = Visibility.Visible;
            RestoreButton.Visibility = Visibility.Collapsed;
            _hover?.SnapToCollapsed();
            RestoreButton.Visibility = Visibility.Collapsed;
            _hover?.ShowAfterDelay(waveDelayMs);
        }
        else
        {
            bool fromButton = RestoreButton.Visibility == Visibility.Visible;
            MainContent.Visibility = Visibility.Visible;
            RestoreButton.Visibility = Visibility.Collapsed;
            if (fromButton) _hover?.ExpandAnimated(permanent: true);
            else _hover?.SnapToExpanded();
        }

        if (!skipResync) ApplyAcrylic();
        DesktopLayer.BringToFront(this);
        NativeMethods.SetRoundedCorners(this, _player.CornerRadius);
        if (!skipResync)
        {
            _player.IsVisible = true;
            _widgetService.UpdateMediaPlayer(_player);
        }
        else
        {
            _player.IsVisible = true;
        }
        RefreshMediaState();
        Activate();
    }

    public void PlayEntranceAnimation(double waveDelayMs)
    {
        if (waveDelayMs <= 0) return;
        _hover?.SnapToCollapsed();
        RestoreButton.Visibility = Visibility.Collapsed;
        _hover?.ShowAfterDelay(waveDelayMs);
    }

    public void HidePlayer(double waveDelayMs = 0)
    {
        _player.X = Left; _player.Y = Top;
        _player.Width = Width; _player.Height = Height;
        SaveCurrentSizeForMode();
        NativeMethods.DisableRoundedCorners(this);

        if (!_player.EnableRestoreButton)
        {
            if (waveDelayMs > 0)
            {
                _hover?.CollapseAfterDelay(waveDelayMs, onComplete: () =>
                {
                    DisableGlass();
                    _hover?.SnapToFullHidden();
                    MainContent.Visibility = Visibility.Collapsed;
                    MinWidth = 40; MinHeight = 40;
                    Width = 40; Height = 40;
                    Hide();
                });
            }
            else
            {
                DisableGlass();
                _hover?.SnapToFullHidden();
                MainContent.Visibility = Visibility.Collapsed;
                MinWidth = 40; MinHeight = 40;
                Width = 40; Height = 40;
                Hide();
            }
        }
        else
        {
            DisableGlass();
            DesktopLayer.BringToFront(this);
            if (waveDelayMs > 0) _hover?.CollapseAfterDelay(waveDelayMs, null);
            else _hover?.CollapseAnimated();
        }
        _player.IsVisible = false;
        _widgetService.UpdateMediaPlayer(_player);
        UpdateAudioGate();
    }

    void ApplyHidden()
    {
        DisableGlass();
        NativeMethods.DisableRoundedCorners(this);
        if (!_player.EnableRestoreButton)
        {
            _hover?.SnapToFullHidden();
            MainContent.Visibility = Visibility.Collapsed;
            MinWidth = 40; MinHeight = 40;
            Width = 40; Height = 40;
            Hide();
        }
        else
        {
            if (_player.Mode == MediaDisplayMode.Vinyl)
            {
                MinWidth = 260; MinHeight = 200;
                Width = Math.Max(MinWidth, _player.VinylModeWidth ?? 500);
                Height = Math.Max(MinHeight, _player.VinylModeHeight ?? 320);
            }
            else
            {
                MinWidth = 220; MinHeight = 120;
                Width = Math.Max(MinWidth, _player.BarsModeWidth ?? 380);
                Height = Math.Max(MinHeight, _player.BarsModeHeight ?? 190);
            }
            _hover?.SnapToCollapsed();
        }
        UpdateAudioGate();
    }

    // ── 恢复按钮 ──

    void Restore_MouseDown(object s, MouseButtonEventArgs e)
    {
        _restoreDragging = false;
        _restoreDown = e.GetPosition(this);
        RestoreButton.CaptureMouse();
        e.Handled = true;
    }

    void Restore_MouseMove(object s, MouseEventArgs e)
    {
        if (!RestoreButton.IsMouseCaptured) return;
        var d = e.GetPosition(this) - _restoreDown;
        if (Math.Abs(d.X) > 3 || Math.Abs(d.Y) > 3)
        {
            _restoreDragging = true;
            RestoreButton.ReleaseMouseCapture();
            _snapDrag?.Start(e, () =>
            {
                DesktopLayer.BringToFront(this);
                _player.X = Left; _player.Y = Top;
            });
        }
    }

    void Restore_MouseUp(object s, MouseButtonEventArgs e)
    {
        RestoreButton.ReleaseMouseCapture();
        if (_restoreDragging) return;
        _player.IsVisible = true;
        _hover?.ExpandAnimated(permanent: true);
        _widgetService.UpdateMediaPlayer(_player);
    }

    void Restore_Enter(object s, MouseEventArgs e)
        => RestoreButton.SetResourceReference(Border.BackgroundProperty, "Menu.Bg.Hover");

    void Restore_Leave(object s, MouseEventArgs e)
        => RestoreButton.SetResourceReference(Border.BackgroundProperty, "Menu.Bg.Surface");

    // ── 防抖保存 ──

    void ScheduleSave() { _savePending = true; _saveDebounce.Stop(); _saveDebounce.Start(); }
}
