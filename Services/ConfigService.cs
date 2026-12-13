using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DesktopZones.Models;

namespace DesktopZones.Services;

public class ConfigService
{
    // ponytail 2026-08-29: 落点交给 DataLocator — 安装器可选 AppData 或安装目录 Data
    // (便携模式),属性化保证 IsPortable 首判(启动最早处 Initialize 之后)已定型。
    private static string ConfigDir => DataLocator.Root;

    private static string ConfigPath => Path.Combine(ConfigDir, "config.json");

    /// <summary>配置文件绝对路径（诊断 / 关于页展示用）。</summary>
    public static string FilePath => ConfigPath;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        // AppConfig.PropertyWindowX / Y default to double.NaN — "no saved position".
        // System.Text.Json refuses to serialize NaN/Inf by default; without this flag
        // every Save() throws ArgumentException and the catch in Save() silently
        // swallows it, so no setting (theme, liquid glass, language, start-with-windows,
        // zone layout, …) ever reaches disk. Allow named FP literals: NaN/Infinity round-trip.
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    // ponytail 2026-08-28: 进程内缓存最近一次 Load/Save 的 AppConfig。本应用是该
    // 文件的唯一写者，缓存即真相：SavePreservingPanelSettings 每次都要"全量读盘+
    // 反序列化→改→序列化→写盘"(72 个调用点，热路径 400ms~1s 防抖)，缓存砍掉其中
    // 读盘+解析的一半；SnapAlignmentService 等自建 ConfigService 实例的调用方也
    // 共享同一份。static 锁保证跨实例互斥。
    private static readonly object _lock = new();
    private static AppConfig? _cached;

    // ── ponytail 2026-11-14(审计修订 P1-6): 异步写盘 ──
    // 原来 Save() 在调用线程（几乎总是 UI 线程）上做「整份 JSON 序列化 + WriteAllText +
    // Move」，配置含全部 zones/items 时单次 2~20ms，而 70+ 个调用点里有很多是拖拽/批量导入
    // 的连续路径。现在：UI 线程只推进内存真相 + 序列化（无法避免，配置对象可能马上被改），
    // 文件 I/O 交给单写者后台循环；突发多次 Save 只写最新的一份；内容没变直接跳过。
    // 退出路径由 App.Application_Exit 调 FlushPendingWrites() 保证落盘。
    private static readonly object _writeGate = new();
    private static string? _pendingJson;
    private static string? _lastWrittenJson;
    private static bool _writerRunning;

    /// <summary>Raised when Save() fails. Subscribers can surface the error in the UI.</summary>
    public event Action<Exception>? SaveFailed;

    public AppConfig Load()
    {
        lock (_lock)
        {
            if (_cached != null) return _cached;
            var (config, cacheable) = LoadFromDiskCore();
            if (cacheable) _cached = config;
            return config;
        }
    }

    private static (AppConfig Config, bool Cacheable) LoadFromDiskCore()
    {
        AppConfig config;
        try
        {
            if (!File.Exists(ConfigPath))
                return (new AppConfig(), true);

            var json = File.ReadAllText(ConfigPath);
            config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
        }
        catch (FileNotFoundException)
        {
            return (new AppConfig(), true);
        }
        catch (JsonException ex)
        {
            // Corrupt JSON — rename the file so the next Save() can't silently
            // overwrite the user's settings with defaults, then start fresh.
            Debug.WriteLine($"[ConfigService] Load failed (corrupt JSON): {ex}");
            try
            {
                var brokenPath = $"{ConfigPath}.broken.{DateTime.Now:yyyyMMddHHmmssfff}";
                File.Move(ConfigPath, brokenPath);
            }
            catch (Exception moveEx)
            {
                Debug.WriteLine($"[ConfigService] Failed to quarantine corrupt config: {moveEx}");
            }
            return (new AppConfig(), true);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            // 瞬时 IO 故障(文件被备份/同步软件锁住等) — 返回默认值但不缓存，
            // 下次 Load 重试磁盘，避免把默认配置固化成本会话的"真相"。
            Debug.WriteLine($"[ConfigService] Load failed (transient IO): {ex}");
            return (new AppConfig(), false);
        }

        MigrateOrphanPanelFields(config);
        MigratePanelGlass(config);
        SanitizeColorFields(config);
        ApplyRendererSwitch(config);
        return (config, true);
    }

    /// <summary>
    /// 清洗历史脏颜色值（ponytail 2026-10）。
    /// </summary>
    /// <remarks>
    /// 旧版 <c>ColorSwatchButton</c> 的「透明」预设把**字面量 "Transparent"** 直接写进模型，
    /// 之后任何按 alpha 的换算（<c>SetPercent</c>）都会把它切成 "ransparent" 再拼成
    /// <c>"#4Cransparent"</c> / <c>"#00nsparent"</c> 这种垃圾串。表现为：
    /// **标题栏/填充等透明度滑块怎么拖都没反应**（用户实测）。
    ///
    /// 这里在加载时把它们统一修成 <c>#00FFFFFF</c>（全透明白，语义上等价于原来的
    /// "透明"），于是旧配置不需要手工重调也能恢复滑块功能。只改非法值，合法值不动。
    /// </remarks>
    static void SanitizeColorFields(AppConfig config)
    {
        static bool Bad(string? s) =>
            !string.IsNullOrWhiteSpace(s) &&
            !System.Text.RegularExpressions.Regex.IsMatch(s, "^#(?:[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$");

        const string TransparentHex = "#00FFFFFF";

        foreach (var z in config.Zones)
        {
            if (Bad(z.TitleBarFillColor)) z.TitleBarFillColor = TransparentHex;
            if (Bad(z.FillColor)) z.FillColor = "#08000000";
            if (Bad(z.BorderColor)) z.BorderColor = "#40FFFFFF";
            if (Bad(z.TitleTextColor)) z.TitleTextColor = "#A0FFFFFF";
            if (Bad(z.TextColor)) z.TextColor = "#E0FFFFFF";
            if (Bad(z.ButtonColor)) z.ButtonColor = "#80FFFFFF";
            if (Bad(z.IconColor)) z.IconColor = "";

            var gs = z.MergedGroupStyle;
            if (gs != null)
            {
                if (Bad(gs.TitleBarFillColor)) gs.TitleBarFillColor = TransparentHex;
                if (Bad(gs.FillColor)) gs.FillColor = "#08000000";
                if (Bad(gs.BorderColor)) gs.BorderColor = "#40FFFFFF";
                if (Bad(gs.TitleTextColor)) gs.TitleTextColor = "#A0FFFFFF";
                if (Bad(gs.TextColor)) gs.TextColor = "#E0FFFFFF";
                if (Bad(gs.ButtonColor)) gs.ButtonColor = "#80FFFFFF";
            }

            foreach (var it in z.Items)
            {
                if (it.Type != ItemType.SubFolder) continue;
                if (Bad(it.FillColorOverride)) it.FillColorOverride = "#08000000";
            }
        }

        foreach (var c in config.Clocks)
            SanitizeAppearance(c);

        foreach (var c in config.Calendars)
            SanitizeAppearance(c);

        foreach (var n in config.Notes)
        {
            if (Bad(n.TitleBarFillColor)) n.TitleBarFillColor = TransparentHex;
            if (Bad(n.TitleTextColor)) n.TitleTextColor = "#E0E0E0";
            if (Bad(n.ButtonColor)) n.ButtonColor = "#80FFFFFF";
            SanitizeAppearance(n);
        }

        var panel = config.Panel;
        if (panel != null)
        {
            if (Bad(panel.PanelTitleBarFillColor)) panel.PanelTitleBarFillColor = TransparentHex;
            if (Bad(panel.PanelFillColor)) panel.PanelFillColor = "#08000000";
            if (Bad(panel.PanelBorderColor)) panel.PanelBorderColor = "#30FFFFFF";
            if (Bad(panel.PanelTextColor)) panel.PanelTextColor = "#E8E8F0";
            if (Bad(panel.PanelButtonColor)) panel.PanelButtonColor = "#E8E8F0";
        }

        // AppearanceModel 上的公共颜色字段（分区/时钟/日历/便签都继承它）。
        static void SanitizeAppearance(AppearanceModel m)
        {
            if (Bad(m.FillColor)) m.FillColor = "#08000000";
            if (Bad(m.BorderColor)) m.BorderColor = "#40FFFFFF";
            // IconColor 的空串是合法语义（回退默认），只在"非空且非法"时清空。
            if (!string.IsNullOrEmpty(m.IconColor) && Bad(m.IconColor)) m.IconColor = "";
        }
    }

    /// <summary>ponytail 2026-09-26(二期): 把「设置 → 外观」的全局渲染方案开关写进每个对象,
    /// 渲染侧只读对象自己的 <c>UseWallpaperRenderer</c> 快照。
    ///
    /// 同时决定 <see cref="Helpers.WallpaperSource.Enabled"/> 与磁贴独立采样开关
    /// (<see cref="Helpers.WallpaperSource.TileGlassEnabled"/>) —— 两个都关时才不做壁纸检测/
    /// 抓屏(这是"关掉后不该有额外开销"的唯一保证点)。
    ///
    /// 注意(<see cref="Helpers.AcrylicHelper.ShowLiquidGlassDialog"/> 的材质是另一回事):
    /// 材质为空串 = 自定义,在渲染侧本来就回退 DWM,所以这里只写开关值,不动材质。
    ///
    /// ponytail 2026-09-26(二期修订): 下面写的逐对象 <c>UseWallpaperRenderer</c> **渲染侧已不再读**。
    /// 原设计让每个窗口读自己的快照,结果开关打开后**新建**的分区/便签拿到构造默认值 false,
    /// 永远走 DWM。现在渲染统一读全局开关(<see cref="Helpers.WallpaperSource.Enabled"/>),
    /// 逐对象字段只为老配置兼容与将来可能的"按对象覆盖"保留 —— 别再拿它做判据。</summary>
    public static void ApplyRendererSwitch(AppConfig config)
    {
        // 先设磁贴独立开关，再设主方案：两者都关时才真正停监视/清缓存；
        // 顺序反过来的话，切换主方案会把磁贴独立采样还在用的缓存一起清掉。
        Helpers.WallpaperSource.TileGlassEnabled = config.UseTileGlassSampling;
        Helpers.WallpaperSource.Enabled = config.UseWallpaperRenderer;
        foreach (var z in config.Zones)
        {
            z.UseWallpaperRenderer = config.UseWallpaperRenderer;
            foreach (var it in z.Items)
                if (it.Type == ItemType.SubFolder) it.UseWallpaperRenderer = config.UseWallpaperRenderer;
        }
        foreach (var n in config.Notes) n.UseWallpaperRenderer = config.UseWallpaperRenderer;
        foreach (var c in config.Clocks) c.UseWallpaperRenderer = config.UseWallpaperRenderer;
        foreach (var c in config.Calendars) c.UseWallpaperRenderer = config.UseWallpaperRenderer;
        // 播放器（律动条 / 唱片机）也补上快照 —— 渲染侧虽然统一读全局开关，
        // 但这批字段的名义是「与全局一致」，漏掉会让老配置看上去自相矛盾。
        foreach (var m in config.MediaPlayers) m.UseWallpaperRenderer = config.UseWallpaperRenderer;
        config.Panel.PanelUseWallpaperRenderer = config.UseWallpaperRenderer;
    }

    // ── One-time migration: AppConfig-level liquid glass → Panel POCO ──
    // Legacy configs stored the panel's liquid-glass knobs on AppConfig
    // (EnableLiquidGlass / GlassBlurAmount / GlassTintOpacity /
    // GlassTintLuminosity / GlassColorMode). They now live on PanelConfig so
    // the 面板设置 property editor can drive them per-instance like every
    // other component. Copy the legacy values once (PanelGlassMigrated flag
    // prevents re-copying over user edits on later loads).
    private static void MigratePanelGlass(AppConfig config)
    {
        if (config.Panel.PanelGlassMigrated) return;
        config.Panel.PanelEnableLiquidGlass = config.EnableLiquidGlass;
        config.Panel.PanelGlassBlurAmount = config.GlassBlurAmount;
        config.Panel.PanelGlassTintOpacity = config.GlassTintOpacity;
        config.Panel.PanelGlassTintLuminosity = config.GlassTintLuminosity;
        config.Panel.PanelGlassColorMode = config.GlassColorMode;
        // ponytail 2026-09-26: 材质是后加的字段;老配置的 AppConfig 层没有它,
        // PanelConfig 默认空串 = 自定义 = 历史亚克力背板。
        config.Panel.PanelGlassMaterial = config.GlassMaterial;
        config.Panel.PanelGlassMigrated = true;
    }

    // ── One-time migration of legacy flat Panel*/PanelHotkey* fields ──
    // Old config files store these at the top level (e.g. "PanelX": 100).
    // After AppConfig refactor (Panel moved to a nested POCO) System.Text.Json
    // drops them into ExtensionData. Lift them back into Panel/PanelHotkey
    // once, then clear ExtensionData so subsequent saves don't rewrite stale keys.
    private static void MigrateOrphanPanelFields(AppConfig config)
    {
        if (config.ExtensionData == null || config.ExtensionData.Count == 0) return;
        var d = config.ExtensionData;
        var p = config.Panel;
        var h = config.PanelHotkey;
        bool any = false;

        void Move<T>(string key, Action<T> setter)
        {
            if (!d.TryGetValue(key, out var el)) return;
            try { setter(JsonSerializer.Deserialize<T>(el.GetRawText())!); any = true; }
            catch { /* malformed value — ignore */ }
            d.Remove(key);
        }

        Move<double>("PanelX", v => p.PanelX = v);
        Move<double>("PanelY", v => p.PanelY = v);
        Move<double>("PanelWidth", v => p.PanelWidth = v);
        Move<double>("PanelHeight", v => p.PanelHeight = v);
        Move<bool>("PanelEnabled", v => p.PanelEnabled = v);
        Move<string>("PanelTitleBarFillColor", v => p.PanelTitleBarFillColor = v);
        Move<string>("PanelFillColor", v => p.PanelFillColor = v);
        Move<string>("PanelBorderColor", v => p.PanelBorderColor = v);
        Move<double>("PanelControlOpacity", v => p.PanelControlOpacity = v);
        Move<string>("PanelBackgroundImagePath", v => p.PanelBackgroundImagePath = v);
        Move<string>("PanelBgImageStretch", v => p.PanelBgImageStretch = v);
        Move<double>("PanelBackgroundImageOpacity", v => p.PanelBackgroundImageOpacity = v);
        Move<double>("PanelBgImageZoom", v => p.PanelBgImageZoom = v);
        Move<double>("PanelBgImageOffsetX", v => p.PanelBgImageOffsetX = v);
        Move<double>("PanelBgImageOffsetY", v => p.PanelBgImageOffsetY = v);
        Move<double>("PanelHoverExpandSpeed", v => p.PanelHoverExpandSpeed = v);

        Move<bool>("PanelHotkeyEnabled", v => h.PanelHotkeyEnabled = v);
        Move<int>("PanelHotkeyModifiers", v => h.PanelHotkeyModifiers = v);
        Move<int>("PanelHotkeyKey", v => h.PanelHotkeyKey = v);

        // Drop legacy "Theme" so it doesn't get re-serialized (ThemeMode is live).
        d.Remove("Theme");

        if (any) config.ExtensionData = d.Count > 0 ? d : null;
    }

    public void Save(AppConfig config)
    {
        string json;
        lock (_lock)
        {
            // 先推进内存真相再落盘：写盘失败时内存态仍一致，错误经 SaveFailed 通知 UI。
            _cached = config;
            try
            {
                // 序列化留在调用线程：Save 之后调用方可能立刻继续改 config，
                // 丢到后台会有「序列化时对象正被改」的撕裂风险。
                json = JsonSerializer.Serialize(config, JsonOptions);
            }
            catch (Exception ex)
            {
                ReportSaveFailure(ex);
                return;
            }
        }
        EnqueueWrite(json);
    }

    // ── 后台单写者 ──

    void EnqueueWrite(string json)
    {
        bool start = false;
        lock (_writeGate)
        {
            // 内容与「已写 / 正待写」完全一致 → 没必要再碰磁盘（大量 Save 只是重复落盘）
            if (string.Equals(json, _lastWrittenJson, StringComparison.Ordinal)
                || string.Equals(json, _pendingJson, StringComparison.Ordinal))
                return;
            _pendingJson = json;
            if (!_writerRunning)
            {
                _writerRunning = true;
                start = true;
            }
        }
        if (start) _ = System.Threading.Tasks.Task.Run(WriteLoop);
    }

    void WriteLoop()
    {
        while (true)
        {
            string? json;
            lock (_writeGate)
            {
                json = _pendingJson;
                _pendingJson = null;
                if (json == null)
                {
                    _writerRunning = false;
                    return;
                }
            }

            try
            {
                Directory.CreateDirectory(ConfigDir);
                // temp + Move(overwrite) 原子替换：崩溃/断电不会留下半截 JSON
                // (旧实现直接 WriteAllText，只能靠 Load 侧 quarantine 兜底)。
                var tmpPath = ConfigPath + ".tmp";
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, ConfigPath, overwrite: true);
                lock (_writeGate) _lastWrittenJson = json;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ConfigService] Save failed: {ex}");
                Helpers.DzTrace.Always($"[Config] 保存失败: {ex.GetType().Name} {ex.Message}");
                // 原子写失败常见于：临时文件被同步盘 / 杀软抢先占用、目标目录权限异常。
                // 这时再试一次直接覆盖 —— 宁可少一层原子性，也别让整次保存被静默吞掉。
                bool recovered = false;
                try
                {
                    File.WriteAllText(ConfigPath, json);
                    Helpers.DzTrace.Always("[Config] 原子写失败，改用直接覆盖成功");
                    recovered = true;
                }
                catch (Exception ex2)
                {
                    Helpers.DzTrace.Always($"[Config] 直接覆盖也失败: {ex2.GetType().Name} {ex2.Message}");
                }
                lock (_writeGate)
                {
                    // 失败（或直写成功）都允许下一次相同内容再写一次，避免"永久判为已写"
                    _lastWrittenJson = recovered ? json : null;
                }
                ReportSaveFailure(ex);
            }
        }
    }

    /// <summary>把写盘失败通知出去。可能在后台线程触发 → 有 Dispatcher 就切回 UI 线程，
    /// 且**不在任何锁内**回调订阅方（旧实现是在 <see cref="_lock"/> 里 Invoke 的）。</summary>
    void ReportSaveFailure(Exception ex)
    {
        void Fire()
        {
            try { SaveFailed?.Invoke(ex); } catch { /* 订阅方异常不能反噬保存链路 */ }
        }
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher is { } d && !d.CheckAccess())
        {
            try { d.BeginInvoke(new Action(Fire)); return; } catch { }
        }
        Fire();
    }

    /// <summary>等待后台写盘队列清空（退出 / 测试用）。超时返回 false。
    /// ponytail 2026-11-14: 异步化后必须给退出路径一个"确保落盘"的收口，否则最后一次修改
    /// 可能还在队列里就被进程结束。</summary>
    public static bool FlushPendingWrites(int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            lock (_writeGate)
            {
                if (!_writerRunning && _pendingJson == null) return true;
            }
            if (sw.ElapsedMilliseconds > timeoutMs) return false;
            System.Threading.Thread.Sleep(10);
        }
    }
}
