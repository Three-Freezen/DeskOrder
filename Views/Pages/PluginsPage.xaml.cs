using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using DesktopZones.Helpers;
using DesktopZones.Models;
using DesktopZones.Services;
using DesktopZones.Views;
using DesktopZones.Views.Components;
using Microsoft.Win32;

namespace DesktopZones.Views.Pages;

/// <summary>插件市场：市场 / 已安装 / 更新，本地导入、详情、启停与卸载。</summary>
public partial class PluginsPage : UserControl
{
    static readonly LocalizationService Loc = LocalizationService.Instance;
    readonly PluginService _service = PluginService.Instance;

    PluginCatalogResult? _catalog;
    int _tab;
    PluginKind? _filter;
    bool _settingSegments;
    bool _loading;
    bool _busy;

    readonly Dictionary<string, ImageSource?> _imageCache = new();
    readonly Dictionary<string, PluginManifest?> _manifestCache = new();
    readonly HashSet<string> _installing = new();

    // ── 列表窗口化（v1.2.3）──
    // 市场/更新 tab 的卡片不再一次性全建（几百个 PluginCard 会卡住首次切页），而是首屏
    // 建一页、用户滚动接近底部时再追加一页。筛选/搜索/tab 切换/刷新都会重置成第一页。
    internal const int InitialCardPageSize = 24;
    internal const int NextCardPageSize = 16;
    /// <summary>距离底部多少像素内算「接近底部」并追加下一页。</summary>
    internal const double NextCardPageDistance = 320;
    List<PluginCatalogEntry> _cardEntries = new();
    int _renderedCardCount;

    // 安装进度条：每次安装拿一个自增 token，回调发现 token 过期/页面已卸载就不再回写 StatusBar。
    int _progressToken;

    public PluginsPage()
    {
        InitializeComponent();
        BuildTabs();
        BuildFilters();
        UpdateSearchHint();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    void OnLoaded(object sender, RoutedEventArgs e)
    {
        _service.PluginsChanged += OnPluginsChanged;
        _ = RefreshAsync(force: false);
    }

    void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _service.PluginsChanged -= OnPluginsChanged;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
    }

    /// <summary>切到某个 tab（0 市场 / 1 已安装 / 2 更新）。自测台与将来的深链用。</summary>
    public void SelectTab(int index)
    {
        _tab = Math.Clamp(index, 0, 2);
        BuildTabs();
        Render();
    }

    // 自测台只读访问器：空态按钮 / 文案的可见性（在没窗口的页面上也能算出来）。
    internal bool EmptyRetryVisibleForLab => EmptyRetryButton.Visibility == Visibility.Visible;
    internal bool EmptyImportVisibleForLab => EmptyImportButton.Visibility == Visibility.Visible;
    internal string EmptyBodyForLab => EmptyBody.Text;

    // 自测台只读访问器：「全部更新」按钮状态 / 更新 tab 计数（v1.2.3）。
    internal bool UpdateAllVisibleForLab => UpdateAllButton.Visibility == Visibility.Visible;
    internal bool UpdateAllEnabledForLab => UpdateAllButton.IsEnabled;
    internal int UpdateCountForLab => CountUpdates();

    /// <summary>自测台：直接切类型筛选（等价于点筛选芯片，会重置卡片窗口）。</summary>
    internal void SetFilterForLab(PluginKind? filter)
    {
        _filter = filter;
        foreach (var child in Filters.Children.OfType<ToggleButton>())
            child.IsChecked = Equals(child.Tag, filter) || (filter == null && child.Tag == null);
        Render();
    }

    void OnPluginsChanged()
    {
        // 判断必须放在 lambda 里：投递到 Background 队列的这段时间里页面可能已经卸载
        // （ShowSection 每次 new PluginsPage，旧页面照样会收到事件），这时再画就是画给死页面。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded || AppLifetime.IsShuttingDown) return;
            BuildTabs();
            Render();
        }), DispatcherPriority.Background);
    }

    void OnLanguageChanged(string _)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded || AppLifetime.IsShuttingDown) return;
            BuildTabs();
            BuildFilters();
            Render();
        }), DispatcherPriority.Background);
    }

    // ── Segments ──

    void BuildTabs()
    {
        var updates = CountUpdates();
        _settingSegments = true;
        try
        {
            var selected = _tab;
            Tabs.Items = new ObservableCollection<SegmentItem>
            {
                new() { Text = Loc["Plugin.Tab.Market"] },
                new() { Text = Loc.Get("Plugin.Tab.Installed", _service.Records.Count) },
                new() { Text = Loc.Get("Plugin.Tab.Updates", updates) }
            };
            Tabs.SelectedIndex = selected;
        }
        finally { _settingSegments = false; }
        Tabs.SelectedIndexChanged -= Tabs_SelectedIndexChanged;
        Tabs.SelectedIndexChanged += Tabs_SelectedIndexChanged;
    }

    void BuildFilters()
    {
        Filters.Children.Clear();
        AddFilterChip(null, Loc["Plugin.Filter.All"]);
        AddFilterChip(PluginKind.Widget, Loc["Plugin.Filter.Widget"]);
        AddFilterChip(PluginKind.ZoneBar, Loc["Plugin.Filter.ZoneBar"]);
        AddFilterChip(PluginKind.Appearance, Loc["Plugin.Filter.Appearance"]);
        AddFilterChip(PluginKind.Language, Loc["Plugin.Filter.Language"]);
        AddFilterChip(PluginKind.Tool, Loc["Plugin.Filter.Tool"]);
        AddFilterChip(PluginKind.Integration, Loc["Plugin.Filter.Integration"]);
    }

    void AddFilterChip(PluginKind? kind, string text)
    {
        var chip = new ToggleButton
        {
            Content = text,
            Tag = kind,
            IsChecked = _filter == kind,
            Style = (Style)FindResource("PluginFilterChip")
        };
        chip.Click += (_, _) =>
        {
            _filter = kind;
            foreach (var child in Filters.Children.OfType<ToggleButton>())
                child.IsChecked = ReferenceEquals(child, chip);
            Render();
        };
        Filters.Children.Add(chip);
    }

    void Tabs_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_settingSegments) return;
        _tab = Math.Clamp(Tabs.SelectedIndex, 0, 2);
        Render();
    }

    // ── 数据 ──

    async System.Threading.Tasks.Task RefreshAsync(bool force)
    {
        if (_loading) return;
        _loading = true;
        ShowStatus(Loc["Plugin.Refresh"] + "…");
        try
        {
            _catalog = await _service.Catalog.LoadAsync(force);
        }
        catch (Exception ex)
        {
            _catalog = new PluginCatalogResult { Offline = true, Error = ex.Message };
        }
        finally
        {
            _loading = false;
        }
        // 拉到新 registry = 拿到新禁用名单：必须立刻执行一次，否则「已启用但开关被置灰」。
        if (_catalog is { Offline: false, FromCache: false })
            _service.ApplyBlocklist();
        // 页面自己刷新到的 registry 也回填给服务：侧栏角标/批量计划与列表共用同一份数据，
        // 不必等启动后台检查（它 6 小时内直接命中缓存、不会重新走网络）。
        _service.PublishCatalogForUpdates(_catalog);
        UpdateStatusBar();
        // tab 上的「更新 N」依赖 catalog；catalog 到货后不重建 tab 就会一直显示 0。
        BuildTabs();
        Render();
    }

    void UpdateStatusBar()
    {
        if (_catalog == null)
        {
            StatusBar.Visibility = Visibility.Collapsed;
            return;
        }
        var when = _catalog.FetchedAtUtc?.ToLocalTime().ToString("MM-dd HH:mm") ?? "—";
        if (_catalog.Offline)
        {
            ShowStatus(Loc.Get("Plugin.Offline", when));
        }
        else if (_catalog.FromCache)
        {
            // 6 小时内用缓存是正常路径，不能报「无法连接 GitHub」。
            ShowStatus(Loc.Get("Plugin.CachedAt", when));
        }
        else
        {
            StatusBar.Visibility = Visibility.Collapsed;
        }
    }

    void ShowStatus(string text)
    {
        StatusText.Text = text;
        StatusBar.Visibility = Visibility.Visible;
    }

    void Render()
    {
        // 关闭期不要再重建视觉树：Application.DoShutdown() 是「先关所有窗口、最后才
        // BeginInvokeShutdown」，所以 modal 的 ShowDialog() 会在关闭已经开始之后才返回，
        // 调用方（ShowDetail）随后继续往下执行。此时 new PluginCard() 里 InitializeComponent()
        // 会撞上 Application.LoadComponent 的「应用程序正在关闭」守卫并抛 InvalidOperationException
        // （2026-11-14 关托盘退出时弹「DeskOrder 错误」就是这条）。
        // Dispatcher.HasShutdownStarted 是「dispatcher 已开始关」，AppLifetime 是「进程已经
        // 决定退出」（更早、且覆盖不走 tray 的退出路径）；两者互补，关闭期一律不重建视觉树。
        if (Dispatcher.HasShutdownStarted || AppLifetime.IsShuttingDown) return;
        if (Window.GetWindow(this) is { IsLoaded: false }) return;

        var installed = _service.Records.Count;
        CountLabel.Text = Loc.Get("Plugin.Count", _catalog?.Entries.Count ?? 0, installed);

        var marketTab = _tab != 1;
        MarketScroll.Visibility = marketTab ? Visibility.Visible : Visibility.Collapsed;
        InstalledScroll.Visibility = marketTab ? Visibility.Collapsed : Visibility.Visible;
        // 类型筛选三个 tab 都可用（市场过滤 registry 条目，已安装按记录的能力集合过滤）。
        Filters.Visibility = Visibility.Visible;

        var updatable = CountUpdates();
        UpdateAllButton.Visibility = _tab == 2 ? Visibility.Visible : Visibility.Collapsed;
        UpdateAllButton.IsEnabled = _tab == 2 && updatable > 0 && !_busy;
        // 数量与更新 tab 计数同口径；新增联网权限的条目也算更新，批量计划里会单独标出并跳过。
        UpdateAllButton.Content = Loc.Get("Plugin.Batch.Button", updatable);

        if (marketTab) RenderCards();
        else RenderInstalled();
        UpdateEmpty();
    }

    IEnumerable<PluginCatalogEntry> FilteredEntries()
    {
        if (_catalog == null) yield break;
        var query = SearchBox.Text?.Trim() ?? "";
        var visible = new List<PluginCatalogEntry>();
        foreach (var entry in _catalog.Entries)
        {
            // 被禁用 / 下架的不进市场列表：官方的处置动作应该立刻从货架上消失。
            if (PluginBlocklist.Find(entry.Id, entry.Version) != null) continue;
            if (!MatchesFilter(entry, _filter)) continue;
            var record = _service.GetRecord(entry.Id);
            // 更新 tab 只列「真能装」的更新（与角标/批量计划同一判定）：已被禁用、或新版本
            // 要求更高宿主时不在更新 tab 里出现，避免出现点了更新却只弹一句「需要新版」的条目。
            if (_tab == 2 && (record == null || !PluginService.IsUpdatable(record, entry))) continue;
            if (query.Length > 0 && !Matches(entry, query)) continue;
            visible.Add(entry);
        }
        foreach (var entry in SortCatalogEntries(visible, _service.GetRecord))
            yield return entry;
    }

    /// <summary>
    /// 市场 / 更新 tab 的排序：有可用更新的条目最前 → 官方优先 → <c>PublishedAt</c> 降序。
    ///
    /// 「有更新」比「官方」更该被看见：用户装过的插件出新版，如果沉在几十张卡后面，
    /// 就等于没提示。更新 tab 沿用同一排序，两个 tab 的顺序保持一致。
    /// 刻意不改 <see cref="PluginCatalogService"/> 的解析排序：那是 registry 的默认顺序，
    /// 页面排序属于展示策略，放在 UI 层可以在不影响分发数据的前提下调整。
    /// </summary>
    internal static List<PluginCatalogEntry> SortCatalogEntries(
        IEnumerable<PluginCatalogEntry> entries, Func<string, PluginRecord?> findRecord)
    {
        return entries
            .Select(entry => new
            {
                Entry = entry,
                Update = findRecord(entry.Id) is { } record
                         && PluginDetailDialog.IsUpdateAvailable(record, entry)
            })
            .OrderByDescending(item => item.Update)
            .ThenByDescending(item => item.Entry.Official)
            .ThenByDescending(item => item.Entry.PublishedAt ?? DateTime.MinValue)
            // id 兜底：发布时间相同的条目顺序稳定，自测台断言与用户看到的顺序都可复现。
            .ThenBy(item => item.Entry.Id, StringComparer.Ordinal)
            .Select(item => item.Entry)
            .ToList();
    }

    /// <summary>
    /// 市场 / 更新 tab 的类型筛选：一个包多类型时命中「任一能力」即显示（主类型不决定筛选结果）。
    /// 抽成 static 纯函数，自测台直接断言筛选语义，不用把页面开起来点筛选芯片。
    /// </summary>
    internal static bool MatchesFilter(PluginCatalogEntry entry, PluginKind? filter)
        => filter == null || entry.KindValues.Contains(filter.Value);

    internal static bool Matches(PluginCatalogEntry entry, string query)
    {
        bool Has(string? value) =>
            !string.IsNullOrEmpty(value)
            && value.Contains(query, StringComparison.OrdinalIgnoreCase);
        return Has(entry.Id) || Has(entry.Name.Get("zh")) || Has(entry.Name.Get("en"))
               || Has(entry.Summary.Get("zh")) || Has(entry.Summary.Get("en"))
               || Has(entry.Description?.Get("zh")) || Has(entry.Description?.Get("en"))
               || Has(entry.Repo)
               || Has(entry.Author?.Name) || Has(entry.Author?.Github)
               || (entry.Tags?.Any(Has) ?? false);
    }

    /// <summary>
    /// 市场 / 更新 tab 的重绘入口：先取当前筛选 + 排序后的完整列表（不建控件），
    /// 再只渲染第一页。滚动到底部附近时由 <see cref="MarketScroll_ScrollChanged"/> 追加下一页。
    ///
    /// 之前这里是 foreach 全量 new PluginCard 塞进 WrapPanel：registry 几百条时切一次 tab
    /// 就要建几百个控件 + 几百个预览图下载任务，首次打开会明显卡顿。窗口化只改变「建多少」，
    /// 卡片自己的数据/预览图逻辑一行没动（<see cref="LoadCardPreviewAsync"/> 原样复用）。
    /// </summary>
    void RenderCards()
    {
        _cardEntries = FilteredEntries().ToList();
        _renderedCardCount = 0;
        CardsHost.Children.Clear();
        AppendNextCardPage();
    }

    /// <summary>
    /// 追加一页卡片；返回是否真的追加了。第一页 <see cref="InitialCardPageSize"/> 张，
    /// 之后每页 <see cref="NextCardPageSize"/> 张。
    /// </summary>
    bool AppendNextCardPage()
    {
        if (_renderedCardCount >= _cardEntries.Count) return false;
        var pageSize = _renderedCardCount == 0 ? InitialCardPageSize : NextCardPageSize;
        var end = Math.Min(_cardEntries.Count, _renderedCardCount + pageSize);
        for (var i = _renderedCardCount; i < end; i++)
        {
            var entry = _cardEntries[i];
            var record = _service.GetRecord(entry.Id);
            var update = record != null && PluginDetailDialog.IsUpdateAvailable(record, entry);
            var card = new PluginCard();
            card.SetData(entry, record, update, _installing.Contains(entry.Id));
            card.ActionRequested += OnCardAction;
            card.OpenRequested += OnCardOpen;
            CardsHost.Children.Add(card);
            _ = LoadCardPreviewAsync(card, entry);
        }
        _renderedCardCount = end;
        return true;
    }

    /// <summary>
    /// 是否该追加下一页的纯函数（自测台直接断言滚动语义）。必须真的往下滚过
    /// （<paramref name="verticalOffset"/> &gt; 0）且离底部不足 <see cref="NextCardPageDistance"/>；
    /// 内容还没铺满视口（没有滚动条）时返回 true，让大窗口也能把首屏补满。
    /// </summary>
    internal static bool ShouldLoadNextCardPage(double verticalOffset, double viewportHeight, double extentHeight)
    {
        if (extentHeight <= 0 || viewportHeight <= 0) return false;
        // 没有滚动条：说明首屏卡片没铺满视口，继续追加直到出现滚动条或列表耗尽。
        if (extentHeight <= viewportHeight + 1) return true;
        if (verticalOffset <= 0) return false;
        return verticalOffset + viewportHeight >= extentHeight - NextCardPageDistance;
    }

    void MarketScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_tab == 1) return;
        if (_renderedCardCount >= _cardEntries.Count) return;
        if (!ShouldLoadNextCardPage(e.VerticalOffset, e.ViewportHeight, e.ExtentHeight)) return;
        AppendNextCardPage();
    }

    // ── 窗口化自测访问器 ──

    /// <summary>当前已建出的卡片数（首屏/追加断言用）。</summary>
    internal int RenderedCardCountForLab => CardsHost.Children.Count;

    /// <summary>窗口化背后的完整条目数（不建控件）。</summary>
    internal int TotalCardCountForLab => _cardEntries.Count;

    /// <summary>直接喂一份 catalog（不联网），让自测台断言首屏数量与追加行为。</summary>
    internal void SetCatalogForLab(PluginCatalogResult catalog)
    {
        _catalog = catalog;
        BuildTabs();
        Render();
    }

    /// <summary>自测台：按当前语言重建 tab / 筛选文案（管理窗口缓存复用页面时可能残留旧语言）。</summary>
    internal void RebuildTextsForLab()
    {
        BuildTabs();
        BuildFilters();
        UpdateSearchHint();
        Render();
    }

    /// <summary>
    /// 自测台：从本地 registry 缓存重新解析 catalog（不联网、强制跳过 TTL 判断），
    /// 用来验证「已安装 tab / 更新 tab」在有更新数据时的真实渲染。
    /// </summary>
    internal void ReloadCatalogFromCacheForLab()
    {
        try
        {
            var path = PluginPaths.RegistryCachePath;
            if (System.IO.File.Exists(path))
            {
                _catalog = _service.Catalog.ParseRegistry(System.IO.File.ReadAllBytes(path));
                _catalog.FromCache = true;
            }
            else
            {
                _catalog = new PluginCatalogResult { Offline = true, Error = "no local registry cache" };
            }
        }
        catch (Exception ex)
        {
            _catalog = new PluginCatalogResult { Offline = true, Error = ex.Message };
        }
        BuildTabs();
        Render();
    }

    /// <summary>模拟「滚到底部」触发追加一页。</summary>
    internal void LoadMoreCardsForLab()
    {
        if (!AppendNextCardPage()) return;
        UpdateEmpty();
    }

    async System.Threading.Tasks.Task LoadCardPreviewAsync(PluginCard card, PluginCatalogEntry entry)
    {
        var url = entry.PreviewUrls is { Count: > 0 } ? entry.PreviewUrls[0] : entry.IconUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!_imageCache.TryGetValue(url, out var image))
        {
            // 命中本地缓存时 GetImageAsync 同步返回、续体不真正切线程；只有真去下载才会让出。
            var wasLoaded = card.IsLoaded;
            var path = await _service.Catalog.GetImageAsync(url);
            image = path == null ? null : LoadBitmap(path);
            _imageCache[url] = image;
            // 下载期间卡片可能已被下一次 Render 从 CardsHost 摘下（Parent 变 null），或
            // 页面已卸载（IsLoaded 由 true 变 false）。刚 Add 进来还没走布局时 IsLoaded 也是
            // false，所以只把「true → false」当作卸载信号，避免误伤刚建好的卡片。
            if (card.Parent == null || (wasLoaded && !card.IsLoaded)) return;
        }
        if (image != null && ReferenceEquals(card.Entry.Id, entry.Id)) card.SetPreview(image);
    }

    static ImageSource? LoadBitmap(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    // ── 卡片操作 ──

    void OnCardAction(PluginCard card)
    {
        if (_busy) return;
        var record = _service.GetRecord(card.Entry.Id);
        var update = record != null && PluginDetailDialog.IsUpdateAvailable(record, card.Entry);
        if (record != null && !update)
        {
            if (!record.Enabled) EnableRecord(record);
            return;
        }
        _ = InstallEntryAsync(card.Entry, card);
    }

    void OnCardOpen(PluginCard card)
        => ShowDetail(card.Entry, _service.GetRecord(card.Entry.Id));

    async System.Threading.Tasks.Task<bool> InstallEntryAsync(PluginCatalogEntry entry, PluginCard? card = null)
    {
        if (_installing.Contains(entry.Id)) return false;
        // 批量更新进行中不接受单条安装/更新，避免两个安装同时写配置、busy 状态互相覆盖。
        if (_busy) return false;
        var existing = _service.GetRecord(entry.Id);
        var isUpdate = existing != null && PluginDetailDialog.IsUpdateAvailable(existing, entry);

        // minAppVersion / apiVersion 门禁：卡片和详情弹窗已经提前置灰，这里再挡一次，
        // 防止从别的入口（lab、将来的深链）绕过；文案与卡片 ToolTip 完全同源。
        if (PluginDisplay.IncompatibilityReason(entry) is { } incompatible)
        {
            MessageBox.Show(Window.GetWindow(this), incompatible,
                Loc["Plugin.PageTitle"], MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        string name;
        if (isUpdate)
        {
            // 更新必须先看 changelog + 权限差异；新增联网权限要重新勾选。
            var dialog = new PluginUpdateDialog(entry, existing!) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() != true) return false;
            name = entry.Name.Get(Loc.CurrentLanguage);
        }
        else
        {
            var prompt = BuildPrompt(entry);
            var dialog = new PluginInstallDialog(prompt) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() != true) return false;
            name = prompt.Name;
        }

        _installing.Add(entry.Id);
        card?.SetBusy(true);
        try
        {
            // 下载进度写回顶部 StatusBar（「正在下载 <插件名> 42%」），完成后恢复/隐藏。
            var result = await _service.Installer!.InstallFromCatalogAsync(entry, CreateDownloadProgress(name));
            _service.RefreshRecords();
            if (!result.Success)
            {
                MessageBox.Show(Window.GetWindow(this), Loc.Get("Plugin.InstallFailed", result.Error ?? ""),
                    Loc["Plugin.PageTitle"], MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            var isCode = entry.KindValue.IsCode();
            var headline = isUpdate
                ? (isCode
                    ? Loc.Get("Plugin.Update.RestartDone", name, entry.Version)
                    : Loc.Get("Plugin.Update.Done", name, entry.Version))
                // 声明式包安装即生效，说「默认未启用」是错的。
                : (isCode
                    ? Loc.Get("Plugin.InstallDone", name)
                    : Loc.Get("Plugin.Installed") + " · " + name);
            MessageBox.Show(Window.GetWindow(this), headline
                    + (entry.KindValue switch
                    {
                        PluginKind.Language => "\n\n" + Loc["Plugin.Language.Choose"],
                        PluginKind.Appearance => "\n\n" + Loc["Plugin.Appearance.Hint"],
                        _ => ""
                    }),
                Loc["Plugin.PageTitle"], MessageBoxButton.OK, MessageBoxImage.Information);
            _manifestCache.Clear();
            // 代码类更新后要重启才生效；不提示的话用户会以为「更新成功了但版本没变」。
            if (isUpdate && isCode) PromptRestart();
            return true;
        }
        finally
        {
            // 结束本轮的进度回写（token 自增后残留的 Progress 回调直接丢弃），恢复状态栏文案。
            EndDownloadProgress();
            _installing.Remove(entry.Id);
            Render();
        }
    }

    // ── 安装下载进度 ──

    /// <summary>
    /// 下载进度 0..1 → 0..100（纯函数，自测台直接断言映射与越界钳制）。
    /// 安装器按字节比例 Report；Content-Length 缺失时不会回调，界面保持「正在下载…」。
    /// </summary>
    internal static int ProgressPercent(double value)
    {
        if (double.IsNaN(value) || value <= 0) return 0;
        if (value >= 1) return 100;
        return (int)Math.Round(value * 100);
    }

    /// <summary>
    /// 为一次安装创建进度接收器：写回 StatusBar。token 机制保证「上一个安装的排队回调」
    /// 不会在下一个安装（或安装完成后）覆盖状态栏；页面卸载/进程关闭后也不再回写。
    /// </summary>
    IProgress<double> CreateDownloadProgress(string pluginName)
    {
        var token = ++_progressToken;
        return new Progress<double>(value =>
        {
            if (token != _progressToken) return;
            if (AppLifetime.IsShuttingDown || !IsLoaded) return;
            ShowStatus(Loc.Get("Plugin.Progress.Downloading", pluginName, ProgressPercent(value)));
        });
    }

    /// <summary>安装结束：让后续回调失效，并把 StatusBar 恢复到「缓存/离线」常规状态。</summary>
    void EndDownloadProgress()
    {
        _progressToken++;
        // 页面已卸载/进程关闭时不再回写（StatusText 已经是死控件）。
        if (AppLifetime.IsShuttingDown || !IsLoaded) return;
        UpdateStatusBar();
    }

    internal PluginInstallPrompt BuildPrompt(PluginCatalogEntry entry)
    {
        var kind = PluginDisplay.DescribeKinds(entry.KindValues);
        var described = PluginDisplay.DescribePermissions(entry.Permissions);
        var permissions = string.IsNullOrEmpty(described) ? Loc["Plugin.Permissions.None"] : described;
        return new PluginInstallPrompt
        {
            Name = entry.Name.Get(Loc.CurrentLanguage),
            KindLine = kind,
            Author = entry.Official
                ? $"{entry.Author.Name} · {Loc["Plugin.Official"]}"
                : (string.IsNullOrWhiteSpace(entry.Author.Github)
                    ? Loc["Plugin.InstallConfirm.UnknownAuthor"]
                    : $"{entry.Author.Name} · @{entry.Author.Github}"),
            Version = entry.Version,
            Size = entry.Size > 0 ? FormatSize(entry.Size) : "",
            Sha256 = entry.Sha256 ?? "",
            Permissions = permissions,
            Contents = DescribePromptContents(entry),
            Declarative = !entry.KindValue.IsCode()
        };
    }

    /// <summary>
    /// 安装确认里的「包含内容」：
    /// 单类型保持原有文案（语言包 / 外观包 / 代码包留空），一个包多类型时列全部能力
    ///（形如「桌面组件 · 工具插件」），用户才能在确认框里看出它会装进来什么。
    /// registry 条目没有 widgets 数量，所以这里只写类型名。
    /// </summary>
    internal static string DescribePromptContents(PluginCatalogEntry entry)
    {
        if (entry.KindValues.Count > 1)
        {
            var capabilities = string.Join(" · ",
                entry.KindValues.Select(capability => Loc[capability.I18nKey()]));
            return Loc.Get("Plugin.Contents.CapabilityList", capabilities);
        }
        return entry.KindValue switch
        {
            PluginKind.Language when entry.Language != null => Loc.Get("Plugin.Contents.Language",
                entry.Language.NativeName, (int)Math.Round(entry.Language.Coverage * 100),
                entry.Language.Base),
            PluginKind.Appearance => Loc["Plugin.Appearance.Hint"],
            _ => ""
        };
    }

    static string FormatSize(long bytes)
        => bytes >= 1024 * 1024
            ? (bytes / 1024d / 1024d).ToString("0.0") + " MB"
            : (bytes / 1024d).ToString("0") + " KB";

    // ── 启用 / 禁用 ──

    void EnableRecord(PluginRecord record)
    {
        if (!_service.SetEnabled(record.Id, true))
        {
            // 禁用名单命中：服务层已经写好原因，这里只负责让用户看见。
            MessageBox.Show(Window.GetWindow(this), Loc["Plugin.Blocked.CannotEnable"],
                Loc["Plugin.PageTitle"], MessageBoxButton.OK, MessageBoxImage.Warning);
            Render();
            return;
        }
        Render();
        // 声明式包（语言包）即时生效，不需要重启。
        if (record.KindValue.IsCode()) PromptRestart();
    }

    bool Blocked(PluginRecord record) => PluginBlocklist.Find(record.Id, record.Version) != null;

    /// <summary>
    /// 已安装行是否要显示「更新」按钮：registry 里存在同 id 的新版本，且当前版本没被禁用名单拦截。
    /// registry 里没有这条（已下架 / 纯本地包）时自然不显示。抽成纯函数供页面与自测台共用。
    /// </summary>
    internal static bool ShouldOfferRowUpdate(PluginRecord record, PluginCatalogEntry? entry)
        => entry != null
           && PluginBlocklist.Find(record.Id, record.Version) == null
           && PluginDetailDialog.IsUpdateAvailable(record, entry);

    /// <summary>记录来自市场，但当前 registry 里已经没有这条 → 已下架（文件保留、不再更新）。</summary>
    bool IsDelisted(PluginRecord record)
        => string.Equals(record.Source, "market", StringComparison.OrdinalIgnoreCase)
           // 拿到过一份真 registry（不是离线、不是解析失败）才有资格判「已下架」；
           // 空市场的合法情况也能判，否则官方清空 plugins[] 做紧急处置时所有下架提示同时失效。
           && _catalog is { Offline: false, Error: null }
           && FindCatalogEntry(record.Id) == null;

    void DisableRecord(PluginRecord record)
    {
        _service.SetEnabled(record.Id, false);
        Render();
    }

    void PromptRestart()
    {
        var result = MessageBox.Show(Window.GetWindow(this),
            Loc["Plugin.RestartNeeded"] + "\n\n" + Loc["Plugin.RestartNow"] + "?",
            Loc["Plugin.RestartNow"], MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result == MessageBoxResult.Yes) RestartApp();
    }

    static void RestartApp()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            DzTrace.Always("[Plugin] restart failed: " + ex.Message);
        }
    }

    // ── 已安装列表 ──

    void RenderInstalled()
    {
        InstalledHost.Children.Clear();
        var query = SearchBox.Text?.Trim() ?? "";
        foreach (var record in _service.Records.OrderByDescending(r => r.InstalledAtUtc))
        {
            // 类型筛选与市场/更新 tab 一致：一个包多类型时命中任一能力即显示。
            if (!MatchesInstalledFilter(record, _filter)) continue;
            if (query.Length > 0
                && !MatchesInstalled(record, ReadManifest(record), FindCatalogEntry(record.Id), query))
                continue;
            InstalledHost.Children.Add(BuildInstalledRow(record));
        }
    }

    /// <summary>已安装 tab 的类型筛选：按记录的能力集合命中（纯函数，自测台直接断言）。</summary>
    internal static bool MatchesInstalledFilter(PluginRecord record, PluginKind? filter)
        => filter == null || record.KindValues.Contains(filter.Value);

    /// <summary>
    /// 已安装 tab 的搜索：id / 中英名 / 作者（name、github）/ registry 标签 / 插件类型本地化名，
    /// 任一命中即可。抽成 static 纯函数是为了让自测台能直接断言搜索命中，不用把页面开起来。
    /// </summary>
    internal static bool MatchesInstalled(
        PluginRecord record, PluginManifest? manifest, PluginCatalogEntry? entry, string query)
    {
        bool Has(string? value) => !string.IsNullOrEmpty(value)
                                   && value.Contains(query, StringComparison.OrdinalIgnoreCase);
        if (Has(record.Id)) return true;
        // manifest 读不出来（安装损坏 / 目录被手工改过）时保持旧行为：不因为搜不到就把它藏起来，
        // 用户还需要在列表里看到它并卸载。id 命中仍然走上面那条。
        if (manifest == null) return true;
        if (Has(manifest.Name.Get("zh")) || Has(manifest.Name.Get("en"))) return true;
        // 作者名与 GitHub 账号：用户经常按「谁做的」找插件。
        if (Has(manifest.Author?.Name) || Has(manifest.Author?.Github)) return true;
        // registry 标签（时钟 / 剪贴板 / 示例…）只在市场条目里有，本地包没有标签。
        if (entry?.Tags != null && entry.Tags.Any(Has)) return true;
        // 类型名（桌面组件 / 数据源…）：manifest 里的 kind 是英文标识，搜「数据源」得翻成当前语言；
        // 一个包多类型时任一能力命中即可。
        return record.KindValues.Any(kind => Has(Loc[kind.I18nKey()]));
    }

    FrameworkElement BuildInstalledRow(PluginRecord record)
    {
        var manifest = ReadManifest(record);
        var catalogEntry = FindCatalogEntry(record.Id);
        var entry = catalogEntry ?? BuildSyntheticEntry(record, manifest);
        var name = manifest?.Name.Get(Loc.CurrentLanguage) ?? record.Id;
        if (string.IsNullOrWhiteSpace(name)) name = record.Id;

        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = ThemeBrushes.BgSurfaceModern,
            BorderBrush = ThemeBrushes.BorderSubtleModern,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 8, 8)
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = BuildInstalledIcon(record);
        icon.Margin = new Thickness(0, 0, 14, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeBrushes.TextPrimaryModern,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (record.Official)
        {
            titleRow.Children.Add(new Border
            {
                Margin = new Thickness(8, 0, 0, 0),
                Height = 18,
                Padding = new Thickness(7, 0, 7, 0),
                CornerRadius = new CornerRadius(9),
                Background = ThemeBrushes.AccentWashModern,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = Loc["Plugin.Official"],
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ThemeBrushes.AccentModern,
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
        }
        info.Children.Add(titleRow);

        var kind = PluginDisplay.DescribeKinds(record.KindValues);
        var source = PluginDisplay.DescribeSource(record.Source);
        info.Children.Add(new TextBlock
        {
            Text = $"{kind} · v{record.Version} · {source} · {record.InstalledAtUtc.ToLocalTime():yyyy-MM-dd}",
            FontSize = 11,
            Margin = new Thickness(0, 4, 0, 0),
            // 已安装行右侧按钮多（启用/新建/详情/卸载），窗口窄时这一行会被硬裁掉半行字；
            // 用省略号收尾，比「桌面组件」后面直接消失更可读。
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeBrushes.TextTertiaryModern
        });

        var widgets = _service.CountWidgets(record.Id);
        var status = record.KindValues.Contains(PluginKind.Widget) && widgets > 0
            ? Loc.Plural("Plugin.WidgetCount", widgets)
            : "";
        var statusIsError = false;
        if (record.KindValue == PluginKind.Language && manifest?.Language != null)
        {
            var language = manifest.Language;
            var pack = LocalizationService.Instance.GetLanguagePack(language.Code);
            var coverage = pack?.CoveragePercent ?? (int)Math.Round(language.Coverage * 100);
            status = $"{language.NativeName} · {Loc.Get("Plugin.Language.Coverage", coverage)}";
            if (string.Equals(LocalizationService.Instance.CurrentLanguage, language.Code,
                    StringComparison.OrdinalIgnoreCase))
                status += " · " + Loc["Plugin.Language.Active"];
        }
        else if (record.KindValue == PluginKind.Appearance)
        {
            var summary = AppearancePackService.Instance.GetSummary(record.Id);
            int visualizerCount = AppearancePackService.Instance.GetVisualizerCount(record.Id);
            if (summary is { } counts)
                status = Loc.Get("Plugin.Appearance.Status", counts.Materials, counts.Presets)
                         + (counts.Faces > 0
                             ? " · " + Loc.Get("Plugin.Appearance.Status.Faces", counts.Faces)
                             : "")
                         + (visualizerCount > 0
                             ? " · " + Loc.Get("Plugin.Appearance.Status.Visualizers", visualizerCount)
                             : "");
        }
        if (!record.Enabled && widgets > 0)
        {
            status = Loc.Get("Plugin.OrphanWidgets", widgets);
            statusIsError = true;
        }
        if (PluginService.Instance.LoadErrors.TryGetValue(record.Id, out var error))
        {
            status = error;
            statusIsError = true;
        }
        // 禁用名单优先于其它状态文案：这是「官方已经动手」的状态，不能被覆盖成普通错误。
        var blocked = PluginBlocklist.Find(record.Id, record.Version);
        if (blocked != null)
        {
            status = Loc.Get("Plugin.Blocked.Banner",
                PluginBlocklist.ReasonOf(blocked, Loc.CurrentLanguage));
            statusIsError = true;
        }
        else if (IsDelisted(record))
        {
            status = Loc["Plugin.Delisted"];
        }
        if (!string.IsNullOrEmpty(status))
        {
            info.Children.Add(new TextBlock
            {
                Text = status,
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Foreground = statusIsError ? ThemeBrushes.DangerModern : ThemeBrushes.TextSecondaryModern
            });
        }
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (record.KindValue is PluginKind.Widget or PluginKind.ZoneBar or PluginKind.Tool
            or PluginKind.Language or PluginKind.Appearance or PluginKind.Integration)
        {
            var toggle = new Button
            {
                Content = record.Enabled ? Loc["Plugin.Disable"] : Loc["Plugin.Enable"],
                Height = 30,
                Width = 78,
                FontSize = 11.5,
                Cursor = Cursors.Hand,
                Style = (Style)FindResource("OutlineBtn")
            };
            toggle.Click += (_, _) =>
            {
                if (record.Enabled) DisableRecord(record);
                else EnableRecord(record);
            };
            if (Blocked(record))
            {
                // 禁用名单命中：开关置灰，只能卸载。
                toggle.IsEnabled = false;
                toggle.Opacity = 0.45;
                toggle.ToolTip = Loc["Plugin.Blocked.CannotEnable"];
            }
            actions.Children.Add(toggle);
        }

        // 有设置 schema 的插件：行上直接给一个齿轮（与详情弹窗的「插件设置」打开同一个窗口，
        // 并定位到该插件）。30×30 图标按钮，不挤占左侧信息列。
        if (PluginSettingsService.Instance.Find(record.Id) != null)
        {
            var gear = new Button
            {
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                Margin = new Thickness(8, 0, 0, 0),
                Cursor = Cursors.Hand,
                Style = (Style)FindResource("OutlineBtn"),
                ToolTip = Loc["Plugin.Settings.Title"]
            };
            gear.Content = new Path
            {
                Data = (Geometry)FindResource("Icon.Settings"),
                Width = 13,
                Height = 13,
                Stretch = Stretch.Uniform,
                Stroke = ThemeBrushes.TextSecondaryModern,
                StrokeThickness = 1.2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            gear.Click += (_, _) => OpenPluginSettings(record);
            actions.Children.Add(gear);
        }

        // widget 插件启用后，行上直接给「新建组件」入口（与「插件组件」页共用同一个菜单）；
        // 已启用但描述符还没加载（装了没重启/加载失败）时禁用并提示重启。
        // 行上已有 4 个按钮，这里只放一个「＋」图标按钮（文字入口在插件组件页与详情弹窗里），
        // 否则 84px 的文字按钮会把左侧信息列挤到换行。
        if (record.KindValues.Contains(PluginKind.Widget) && record.Enabled)
        {
            var newWidget = new Button
            {
                // 用文本「＋」而不是 Icon.Plus 几何：OutlineBtn 的 Padding=(14,6) 会把 30px 按钮的
                // 内容区压到 2px 宽，几何图形会被裁成一条横杠（属性面板的 MakeAddButton 也是文本写法）。
                Content = "+",
                FontSize = 15,
                Padding = new Thickness(0),
                Height = 30,
                Width = 30,
                Margin = new Thickness(8, 0, 0, 0),
                Cursor = Cursors.Hand,
                Style = (Style)FindResource("OutlineBtn"),
                ToolTip = Loc["PluginWidget.New"]
            };
            if (_service.GetDescriptors(record.Id).Count > 0)
            {
                newWidget.Click += (_, _) => CreateWidgetFromRow(newWidget);
            }
            else
            {
                newWidget.IsEnabled = false;
                newWidget.Opacity = 0.45;
                newWidget.ToolTip = Loc["PluginWidget.NeedsRestart"];
            }
            actions.Children.Add(newWidget);
        }

        // 「更新到 x.y.z」：registry 里有同 id 的新版本才出现，走和市场卡片相同的
        // InstallEntryAsync（更新确认 / 权限差异 / 重启提示都在里面）。
        // 被禁用名单拦截的插件只允许卸载，不给更新入口。
        if (catalogEntry != null && ShouldOfferRowUpdate(record, catalogEntry))
        {
            var updateButton = new Button
            {
                Content = Loc["Plugin.Update"],
                Height = 30,
                Width = 70,
                Margin = new Thickness(8, 0, 0, 0),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Cursor = Cursors.Hand,
                Style = (Style)FindResource("FillBtn"),
                ToolTip = Loc.Get("Plugin.UpdateAvailable", catalogEntry.Version)
            };
            var upgradeBlocked = PluginDisplay.IncompatibilityReason(catalogEntry);
            if (upgradeBlocked != null)
            {
                // 有更新但新版本要求更高宿主：入口保留（否则用户永远不知道有新版），置灰说明原因。
                updateButton.IsEnabled = false;
                updateButton.Opacity = 0.45;
                updateButton.ToolTip = upgradeBlocked;
            }
            else
            {
                updateButton.Click += async (_, _) =>
                {
                    if (_installing.Contains(record.Id) || _busy) return;
                    // 先禁用再 await：否则双击会弹第二个更新确认框。
                    updateButton.IsEnabled = false;
                    updateButton.Content = Loc["Plugin.Installing"];
                    try
                    {
                        await InstallEntryAsync(catalogEntry);
                    }
                    catch (Exception ex)
                    {
                        // async void 处理器漏出去的异常会进 DispatcherUnhandledException 弹
                        // 「DeskOrder 错误」；更新失败应该留在页面上说。
                        ShowStatus(Loc.Get("Plugin.InstallFailed", ex.Message));
                        DzTrace.Always($"[Plugin] update from the installed list failed: {ex}");
                    }
                    finally
                    {
                        Render();
                    }
                };
            }
            actions.Children.Add(updateButton);
        }

        var open = new Button
        {
            Content = Loc["Plugin.Detail"],
            Height = 30,
            Width = 70,
            Margin = new Thickness(8, 0, 0, 0),
            FontSize = 11.5,
            Cursor = Cursors.Hand,
            Style = (Style)FindResource("OutlineBtn")
        };
        open.Click += (_, _) => ShowDetail(entry, record);
        actions.Children.Add(open);

        var uninstall = new Button
        {
            Content = Loc["Plugin.Uninstall"],
            Height = 30,
            Width = 78,
            Margin = new Thickness(8, 0, 0, 0),
            FontSize = 11.5,
            Cursor = Cursors.Hand,
            Foreground = ThemeBrushes.DangerModern,
            Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0x5A, 0x5A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0x5A, 0x5A)),
            Style = (Style)FindResource("OutlineBtn")
        };
        uninstall.Click += (_, _) => UninstallRecord(record);
        actions.Children.Add(uninstall);

        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        border.Child = grid;
        return border;
    }

    /// <summary>已安装行「新建组件」：打开与「插件组件」页共用的创建菜单，建完重绘本页。</summary>
    void CreateWidgetFromRow(FrameworkElement anchor)
        => PluginWidgetCreateMenu.Open(anchor, Window.GetWindow(this), _ => Render());

    /// <summary>打开插件设置窗口并定位到该插件（已安装行齿轮的入口）。</summary>
    void OpenPluginSettings(PluginRecord record)
    {
        try
        {
            new PluginSettingsDialog(record.Id) { Owner = Window.GetWindow(this) }.ShowDialog();
        }
        catch (Exception ex)
        {
            ShowStatus(Loc.Get("Plugin.InstallFailed", ex.Message));
            DzTrace.Always($"[Plugin] cannot open the plugin settings dialog: {ex}");
        }
    }

    FrameworkElement BuildInstalledIcon(PluginRecord record)
    {
        var border = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(9),
            Background = ThemeBrushes.BgHoverModern,
            ClipToBounds = true
        };
        var manifest = ReadManifest(record);
        var iconFull = manifest != null ? PluginPaths.ResolveInside(
            PluginPaths.VersionDir(record.Id, record.Version), manifest.Icon) : null;
        if (iconFull != null && System.IO.File.Exists(iconFull))
        {
            var bitmap = LoadBitmap(iconFull);
            if (bitmap != null)
            {
                border.Child = new Image { Source = bitmap, Stretch = Stretch.Uniform };
                return border;
            }
        }
        border.Child = new Path
        {
            Data = (Geometry)FindResource("Icon.Plugin"),
            Stretch = Stretch.Uniform,
            Width = 18,
            Height = 18,
            Fill = ThemeBrushes.TextTertiaryModern
        };
        return border;
    }

    PluginManifest? ReadManifest(PluginRecord record)
    {
        var key = record.Id + "@" + record.Version;
        if (_manifestCache.TryGetValue(key, out var cached)) return cached;
        var dir = PluginPaths.VersionDir(record.Id, record.Version);
        var manifest = PluginPackages.ReadManifest(dir, out _);
        _manifestCache[key] = manifest;
        return manifest;
    }

    PluginCatalogEntry? FindCatalogEntry(string id)
        => _catalog?.Entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

    static PluginCatalogEntry BuildSyntheticEntry(PluginRecord record, PluginManifest? manifest)
        => new()
        {
            Id = record.Id,
            Kind = record.Kind,
            Kinds = record.Kinds,
            Name = manifest?.Name ?? new LocalizedText { Zh = record.Id, En = record.Id },
            Summary = manifest?.Summary ?? new LocalizedText(),
            Description = manifest?.Description,
            Author = manifest?.Author ?? new PluginAuthor(),
            Repo = manifest?.Repo ?? "",
            Version = record.Version,
            ApiVersion = manifest?.ApiVersion ?? 0,
            MinAppVersion = manifest?.MinAppVersion ?? "",
            License = manifest?.License ?? "",
            Permissions = manifest?.Permissions,
            Language = manifest?.Language
        };

    void UninstallRecord(PluginRecord record)
    {
        var manifest = ReadManifest(record);
        var name = manifest?.Name.Get(Loc.CurrentLanguage) ?? record.Id;
        var widgets = _service.CountWidgets(record.Id);
        if (MessageBox.Show(Window.GetWindow(this), Loc.Get("Plugin.UninstallConfirm", name, widgets),
                Loc["Plugin.Uninstall"], MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        // 插件数据（Plugins\data\<id>）默认保留；有数据时再问一次要不要一起删。
        var deleteData = false;
        if (System.IO.Directory.Exists(PluginPaths.PluginDataDir(record.Id)))
        {
            deleteData = MessageBox.Show(Window.GetWindow(this),
                    Loc["Plugin.UninstallDeleteDataPrompt"],
                    Loc["Plugin.Uninstall"], MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        }
        _service.Uninstall(record.Id, deleteData, out var error);
        if (error != null)
        {
            MessageBox.Show(Window.GetWindow(this), error, Loc["Plugin.Uninstall"],
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        _manifestCache.Clear();
        Render();
    }

    void ShowDetail(PluginCatalogEntry entry, PluginRecord? record)
    {
        var delisted = record != null && IsDelisted(record);
        var dialog = new PluginDetailDialog(entry, record, delisted) { Owner = Window.GetWindow(this) };
        dialog.InstallRequested += async () =>
        {
            // 这是 async void 匿名处理器：异常一旦冒出去就直接进 DispatcherUnhandledException
            // 弹「DeskOrder 错误」。安装失败要留在对话框里，不能让整页/整个进程背锅。
            try
            {
                dialog.SetBusy(true);
                var ok = await InstallEntryAsync(entry);
                dialog.SetBusy(false);
                if (ok)
                {
                    _service.RefreshRecords();
                    dialog.SetRecord(_service.GetRecord(entry.Id));
                }
            }
            catch (Exception ex)
            {
                dialog.SetBusy(false);
                ShowStatus(Loc.Get("Plugin.InstallFailed", ex.Message));
                DzTrace.Always($"[Plugin] install from the detail dialog failed: {ex}");
            }
        };
        dialog.ToggleRequested += () =>
        {
            var current = _service.GetRecord(entry.Id);
            if (current == null) return;
            if (current.Enabled) DisableRecord(current);
            else EnableRecord(current);
            dialog.SetRecord(_service.GetRecord(entry.Id));
        };
        dialog.UninstallRequested += () =>
        {
            var current = _service.GetRecord(entry.Id);
            if (current == null) return;
            dialog.Close();
            UninstallRecord(current);
        };
        dialog.NewWidgetRequested += () =>
        {
            // 菜单挂在弹窗里的「新建组件」按钮上（弹窗是模态的，用弹窗自己做 owner）。
            PluginWidgetCreateMenu.Open(dialog.NewWidgetButton, dialog, widget =>
            {
                if (widget == null) return;
                // 建完把弹窗状态区里的「N 个组件」刷新一下；市场列表在 ShowDialog 返回后统一重绘。
                dialog.SetRecord(_service.GetRecord(entry.Id));
            });
        };
        dialog.ShowDialog();
        // 应用退出时 WPF 会强制关掉这个模态窗口，ShowDialog() 立刻返回；页面已经 Unloaded，
        // 这时再 Render() 只会白跑一遍（而且在关闭期会抛「应用程序正在关闭」）。
        if (IsLoaded) Render();
    }

    // ── 本地导入 ──

    /// <summary>
    /// 从 GitHub 仓库直接安装：粘贴 owner/repo（或 Release 地址）→ 找最新 Release 的 .dopkg →
    /// 走与本地导入相同的安全校验/落盘。装完记录来源是 github，不进 registry，也不参与更新检查。
    /// </summary>
    void GitHubInstall_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new PluginGitHubInstallDialog { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();
        if (!dialog.Installed) return;
        _service.RefreshRecords();
        // 同版本覆盖时已安装列表要读到新 manifest，详情页的缓存也要失效。
        _manifestCache.Clear();
        Render();
    }

    async void ImportLocal_Click(object sender, RoutedEventArgs e)
    {
        var open = new OpenFileDialog
        {
            Filter = "DeskOrder plugin (*.dopkg)|*.dopkg|All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (open.ShowDialog(Window.GetWindow(this)) != true) return;
        await ImportPackageAsync(open.FileName);
    }

    /// <summary>
    /// 导入一个本地 .dopkg —— 文件对话框与拖拽共用这一条路径：先 preview 做完整校验，
    /// 用户确认后交给安装器落盘，失败提示与成功文案也和以前完全一致。
    /// <paramref name="interactive"/> 为 false 仅供自测台：跳过模态确认框与结果 MessageBox，
    /// 其余校验 / 安装行为不变。
    /// </summary>
    internal async System.Threading.Tasks.Task<bool> ImportPackageAsync(string path, bool interactive = true)
    {
        // 拖拽的路径是外部输入：再判一次（文件对话框已保证存在，拖拽可能指向目录 / 改过后缀）。
        if (!IsDroppablePackage(path))
        {
            if (interactive)
                MessageBox.Show(Window.GetWindow(this), Loc.Get("Plugin.ImportInvalid", path),
                    Loc["Plugin.PageTitle"], MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        var preview = _service.Installer!.PreviewPackage(path, out var error);
        if (preview == null)
        {
            if (interactive)
                MessageBox.Show(Window.GetWindow(this), Loc.Get("Plugin.ImportInvalid", error ?? ""),
                    Loc["Plugin.PageTitle"], MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        var manifest = preview.Manifest;
        var kind = manifest.KindValue;
        var describedPermissions = PluginDisplay.DescribePermissions(manifest.Permissions);
        var author = string.IsNullOrWhiteSpace(manifest.Author.Github)
            ? manifest.Author.Name
            : $"{manifest.Author.Name} · @{manifest.Author.Github}";
        // 官方签名的本地包：签名已验证过才算官方，光填 author/repo 不算。
        if (preview.Official)
            author += " · " + Loc["Plugin.Local.OfficialSigned"];
        var prompt = new PluginInstallPrompt
        {
            Name = manifest.Name.Get(Loc.CurrentLanguage),
            KindLine = Loc[kind.I18nKey()],
            Author = author,
            Version = manifest.Version,
            Size = FormatSize(preview.Size),
            Sha256 = preview.Sha256,
            Permissions = string.IsNullOrEmpty(describedPermissions)
                ? Loc["Plugin.Permissions.None"]
                : describedPermissions,
            Contents = preview.Contents,
            Declarative = !kind.IsCode()
        };
        if (interactive)
        {
            var dialog = new PluginInstallDialog(prompt) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() != true) return false;
        }

        var result = await _service.Installer.InstallFromFileAsync(path);
        _service.RefreshRecords();
        if (!result.Success)
        {
            if (interactive)
                MessageBox.Show(Window.GetWindow(this), Loc.Get("Plugin.InstallFailed", result.Error ?? ""),
                    Loc["Plugin.PageTitle"], MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (interactive)
        {
            MessageBox.Show(Window.GetWindow(this), (kind.IsCode()
                        ? Loc.Get("Plugin.InstallDone", prompt.Name)
                        : Loc["Plugin.Installed"] + " · " + prompt.Name)
                    + (kind switch
                    {
                        PluginKind.Language => "\n\n" + Loc["Plugin.Language.Choose"],
                        PluginKind.Appearance => "\n\n" + Loc["Plugin.Appearance.Hint"],
                        _ => ""
                    }),
                Loc["Plugin.PageTitle"], MessageBoxButton.OK, MessageBoxImage.Information);
        }
        // 本地导入同版本覆盖时也要让已安装列表读到新 manifest。
        _manifestCache.Clear();
        Render();
        return true;
    }

    /// <summary>
    /// 拖拽 / 导入前的纯函数校验：扩展名 <c>.dopkg</c>（大小写不敏感）、文件存在且不是目录。
    /// 抽成 static 方便自测台直接断言真值表，不用真的拖一次。
    /// </summary>
    internal static bool IsDroppablePackage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var full = path.Trim();
        if (!full.EndsWith(".dopkg", StringComparison.OrdinalIgnoreCase)) return false;
        if (System.IO.Directory.Exists(full)) return false;
        return System.IO.File.Exists(full);
    }

    // ── 拖拽导入 ──

    /// <summary>拖拽数据里挑出可导入的 .dopkg；没有合法文件时页面拒绝这次拖放。</summary>
    static List<string> DroppablePackages(IDataObject? data)
    {
        var result = new List<string>();
        if (data == null || !data.GetDataPresent(DataFormats.FileDrop)) return result;
        if (data.GetData(DataFormats.FileDrop) is not string[] paths) return result;
        foreach (var path in paths)
        {
            if (IsDroppablePackage(path)) result.Add(path.Trim());
        }
        return result;
    }

    void Page_DragOver(object sender, DragEventArgs e)
    {
        var packages = DroppablePackages(e.Data);
        // 至少一个合法 .dopkg 才给「可放下」光标；多文件也接受，Drop 时依次导入。
        var acceptable = packages.Count > 0 && !_busy;
        e.Effects = acceptable ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        DropOverlay.Visibility = acceptable ? Visibility.Visible : Visibility.Collapsed;
    }

    void Page_DragLeave(object sender, DragEventArgs e)
    {
        e.Handled = true;
        // 拖拽在子元素之间移动时也会冒泡 DragLeave：只有指针真的离开页面范围才收起提示，
        // 否则覆盖层会随着 DragOver / DragLeave 交替闪。
        var position = e.GetPosition(this);
        if (position.X < 0 || position.Y < 0
            || position.X > ActualWidth || position.Y > ActualHeight)
            DropOverlay.Visibility = Visibility.Collapsed;
    }

    async void Page_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        e.Handled = true;
        if (_busy) return;
        var packages = DroppablePackages(e.Data);
        if (packages.Count == 0) return;
        // 多个包按拖入顺序依次导入：每个包都有自己的确认框，不能并发弹出。
        try
        {
            foreach (var path in packages) await ImportPackageAsync(path);
        }
        catch (Exception ex)
        {
            ShowStatus(Loc.Get("Plugin.InstallFailed", ex.Message));
            DzTrace.Always($"[Plugin] drag-and-drop import failed: {ex}");
        }
    }

    // ── 搜索 / 刷新 / 空态 ──

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSearchHint();
        if (_tab == 1)
        {
            // 已安装 tab 之前直接 return，搜索框摆在那儿却完全没反应。
            RenderInstalled();
            UpdateEmpty();
            return;
        }
        RenderCards();
        UpdateEmpty();
    }

    void UpdateSearchHint()
        => SearchHint.Visibility = string.IsNullOrEmpty(SearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;

    void Refresh_Click(object sender, RoutedEventArgs e) => _ = RefreshAsync(force: true);

    /// <summary>空态「重试」：强制刷新（绕过 6 小时缓存 TTL），离线时也能立刻再试一次。</summary>
    void EmptyRetry_Click(object sender, RoutedEventArgs e) => _ = RefreshAsync(force: true);

    /// <summary>
    /// 更新 tab 计数 = 列表里能看到的条目数。判定复用 <see cref="PluginService.IsUpdatable"/>
    /// （侧栏角标、批量更新计划同一口径）；这里用页面自己拉到的 catalog（离线缓存也照常显示），
    /// 与「启动后台检查」的角标口径只差「离线时角标归零」这一条产品语义。
    /// </summary>
    int CountUpdates() => PluginService.CountAvailableUpdatesInEntries(
        _service.Records, _catalog?.Entries);

    void UpdateEmpty()
    {
        var empty = _tab == 1 ? InstalledHost.Children.Count == 0 : CardsHost.Children.Count == 0;
        EmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        // 操作按钮可见性：市场空/离线 → 重试 + 本地导入；已安装空 → 只导入；
        // 更新空（「没有可用更新」是正常结果）→ 只重试，导入对新版本没有意义。
        EmptyRetryButton.Visibility = _tab == 1 ? Visibility.Collapsed : Visibility.Visible;
        EmptyImportButton.Visibility = _tab == 2 ? Visibility.Collapsed : Visibility.Visible;
        if (!empty) return;

        switch (_tab)
        {
            case 1:
                EmptyTitle.Text = Loc["Plugin.Empty.Installed"];
                EmptyBody.Text = "";
                break;
            case 2:
                EmptyTitle.Text = Loc["Plugin.Empty.Updates"];
                EmptyBody.Text = "";
                break;
            default:
                if (_catalog?.Offline == true)
                {
                    var when = _catalog.FetchedAtUtc?.ToLocalTime().ToString("MM-dd HH:mm") ?? "—";
                    EmptyTitle.Text = Loc.Get("Plugin.Offline", when);
                    // 原始 message 是 .NET 的英文异常文本，翻成「超时 / DNS / 证书」这类可读原因。
                    EmptyBody.Text = Loc.Get("Plugin.Empty.Offline.Body",
                        DescribeOfflineReason(_catalog.Error));
                }
                else
                {
                    EmptyTitle.Text = Loc["Plugin.Empty.Market"];
                    EmptyBody.Text = Loc["Plugin.Empty.Market.Body"];
                }
                break;
        }
    }

    /// <summary>把拉取 registry 的异常归成几类可读原因；识别不了就报「网络请求失败」。</summary>
    static string DescribeOfflineReason(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return Loc["Plugin.Offline.Network"];
        bool Has(params string[] words)
            => words.Any(word => error.Contains(word, StringComparison.OrdinalIgnoreCase));
        if (Has("timed out", "timeout", "TaskCanceled", "超时")) return Loc["Plugin.Offline.Timeout"];
        if (Has("resolve", "No such host", "Name or service", "DNS", "名称解析"))
            return Loc["Plugin.Offline.Dns"];
        if (Has("SSL", "TLS", "certificate", "证书")) return Loc["Plugin.Offline.Tls"];
        return Loc["Plugin.Offline.Network"];
    }
}
