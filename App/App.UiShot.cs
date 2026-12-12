using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DesktopZones.Helpers;
using DesktopZones.Models;
using DesktopZones.Services;
using DesktopZones.Views;
using DesktopZones.Views.Components;

namespace DesktopZones;

// -----------------------------------------------------------------------------
// 自测用：--ui-shot=<目录>
//
// 把「非分层窗口」逐个显示、截图后关闭，然后退出。用于 Phase 3 的
// AllowsTransparency=True -> WindowChrome 改造：改造前/后各跑一次，逐窗口对比
// 圆角、DWM 阴影、内容布局有没有退化。
//
// 截图用 GetDC(NULL)+BitBlt 直接抓屏幕（含 DWM 合成的圆角与阴影，这些不在
// WPF 视觉树里，RenderTargetBitmap 抓不到）；抓窗口矩形外扩 40px 边距以包含阴影。
//
// 这是纯自测开关（和已有的 --test-dialogs / --render-dock-preview 同类），
// 不影响正常启动路径：只有带该参数时才进这里。
//
// --ui-hold=<name> --ui-hold-ms=<ms>：只把一个窗口显示出来并保持，方便外部脚本
// 在这个状态下采样内存/CPU（改造前后对比用），到时后退出。
// -----------------------------------------------------------------------------
public partial class App
{
    const int ShotMargin = 40;

    /// <summary>要截图的窗口。返回 null 表示当前环境构造不了（记录到 manifest 后跳过）。</summary>
    IEnumerable<(string Name, Func<Window?> Make)> UiShotTargets()
    {
        yield return ("management", () => new ManagementWindow(
            _zoneManager!, _configService!, _notesService, _widgetService, _panelService));
        yield return ("property", () =>
        {
            var zone = _zoneManager!.Zones.FirstOrDefault();
            return zone == null ? null : new PropertyWindow(zone, _configService!);
        });

        // 播放器属性面板（律动条形态）：用于验证「律动条样式」段新增的「律动帧率」行。
        // 字段树比窗口高，RunUiShotsAsync 会把 Name=BarsFpsRow 的行滚进可视区再截图。
        yield return ("media-property", () => new PropertyWindow(
            new DesktopMediaPlayer { Mode = MediaDisplayMode.Bars }, _configService!)
        {
            Width = 420,
            Height = 820,
        });

        // ---- 二级弹窗（简单构造的） ----
        yield return ("rename", () => new RenameDialog("测试名称"));
        yield return ("overwrite", () => new OverwriteConfirmDialog("测试预设"));
        yield return ("save-preset", () => new SavePresetDialog(
            PresetService.For(PresetKind.Zone), new Zone { Name = "测试分区" }));
        yield return ("load-preset", () => new LoadPresetDialog(
            PresetService.For(PresetKind.Zone), _widgetService));
        yield return ("color-picker", () => new ColorPickerDialog("FF8800"));
        yield return ("emoji-picker", () => new EmojiPickerDialog());
        yield return ("icon-picker", () => new IconPickerDialog());
        yield return ("media-mode", () => new MediaModePickerDialog());
        // 面板「全部显示」下新建次级分区/导入时的目标分区选择框（2026-12-12 从
        // PanelWindow.GetTargetZone 里手搓的匿名 Window 抽成正式弹窗）。
        // 第五条故意给个长名字，用来核对 TextTrimming 与行高。
        yield return ("zone-picker", () => new ZonePickerDialog(new[]
        {
            new Zone { Name = "设置" },
            new Zone { Name = "AI" },
            new Zone { Name = "工具" },
            new Zone { Name = "游戏" },
            new Zone { Name = "学习资料与课程录像归档" },
        }));
        yield return ("motion", () => new MotionSettingsDialog(
            HoverExpandAnimationKind.ScaleExpand, HoverExpandOrigin.ButtonCenter, 1.0));
        yield return ("panel-popup-motion", () => new PanelPopupMotionDialog(
            PanelPopupOrigin.TopLeft, HoverExpandAnimationKind.Fade, 1.0));
        yield return ("auto-organize", () => new AutoOrganizePickerWindow(
            new Zone { Name = "测试分区" }, AutoOrganizePickerKind.Extension));
        yield return ("shell-location", () => new ShellLocationPickerWindow());
        yield return ("image-crop", () =>
        {
            var img = Path.Combine(AppContext.BaseDirectory, "Resources", "Icons", "icon-256.png");
            if (!File.Exists(img)) return null;
            return new ImageCropPreviewWindow(img, 220, 140);
        });
    }

    /// <summary>窗口截图（屏幕像素）。窗口先抬到最上层，避免被分区分层窗口挡住。</summary>
    async Task RunUiShotsAsync(string dir, string? only = null)
    {
        Directory.CreateDirectory(dir);
        var manifest = new System.Text.StringBuilder();
        manifest.AppendLine($"ui-shot {DateTime.Now:yyyy-MM-dd HH:mm:ss}  dpiNote=screen-pixels  only={only ?? "*"}");
        var onlySet = (only ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, make) in UiShotTargets())
        {
            if (onlySet.Count > 0 && !onlySet.Contains(name)) continue;
            Window? w = null;
            try
            {
                w = make();
                if (w == null)
                {
                    manifest.AppendLine($"{name}: SKIP (null)");
                    continue;
                }
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.ShowInTaskbar = false;
                w.Left = 140;
                w.Top = 120;
                w.Topmost = true;          // 分区窗口是 Topmost，弹窗必须先到最上面才能截到
                var sw = System.Diagnostics.Stopwatch.StartNew();
                w.Show();
                w.Activate();
                await Task.Delay(700);     // 等主题资源 / 动画 / 内容生成
                w.UpdateLayout();

                // media-property：字段树比窗口高，要先把「律动帧率」行滚进可视区，
                // 截图里才能同时看到标题、滑块与默认值 30、hint。找不到行时也照常截图，
                // 并在 manifest 里标记（便于定位是布局问题还是命名问题）。
                string extra = "";
                if (name.Equals("media-property", StringComparison.OrdinalIgnoreCase))
                {
                    var row = FindElementByName(w, "BarsFpsRow");
                    extra = row == null ? " barsFpsRow=MISSING" : " barsFpsRow=found";
                    if (row != null)
                    {
                        row.BringIntoView();
                        await Task.Delay(350);
                        w.UpdateLayout();
                        // BringIntoView 只保证行本身可见；行下面还有一行 hint 小字，
                        // 再往下滚一点让它一起进画面（ScrollViewer 内还有更多字段，滚得动）。
                        if (w is PropertyWindow pw && pw.Body.FieldScroller != null)
                        {
                            pw.Body.FieldScroller.ScrollToVerticalOffset(
                                pw.Body.FieldScroller.VerticalOffset + 90);
                            extra += " scrolledHint=+90";
                        }
                        await Task.Delay(250);
                        w.UpdateLayout();
                        await Task.Delay(200);
                    }
                }

                await Task.Delay(120);
                sw.Stop();
                var path = Path.Combine(dir, name + ".png");
                var rect = CaptureWindow(w, path, ShotMargin);
                manifest.AppendLine($"{name}: {(rect == null ? "CAPTURE-FAILED" : rect)} openMs={sw.ElapsedMilliseconds}{extra}");
            }
            catch (Exception ex)
            {
                manifest.AppendLine($"{name}: ERROR {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                try { w?.Close(); } catch { }
                await Task.Delay(120);
            }
        }
        try { File.WriteAllText(Path.Combine(dir, "_manifest.txt"), manifest.ToString()); } catch { }
    }

    /// <summary>--ui-pages=&lt;csv&gt; --ui-pages-rounds=N：打开管理窗口，按固定顺序切页面 N 轮，
    /// 记录每页耗时（含同步布局）与轮次总耗时/内存 —— 用于验证页面缓存（Phase 4 P0）。</summary>
    async Task RunUiPagesAsync(int rounds, string outFile)
    {
        EnsureManagementWindow();
        var w = _managementWindow;
        if (w == null) return;
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = 100; w.Top = 100;
        w.Show();
        w.Activate();
        await Task.Delay(1200);
        var sections = new[]
        {
            "zones", "docks", "merged", "panel", "calendar", "clock", "media",
            "sticky", "plugins", "settings", "zones", "settings"
        };
        // 预热一轮：让插件列表 / 缩略图等一次性初始化完成，之后的差异才是缓存效果
        foreach (var s in sections) { try { w.ShowSection(s); w.UpdateLayout(); } catch { } }
        await Task.Delay(300);
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        proc.Refresh();
        double mem0 = proc.PrivateMemorySize64;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("round,section,ms");
        var total = System.Diagnostics.Stopwatch.StartNew();
        for (int r = 1; r <= rounds; r++)
        {
            foreach (var s in sections)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try { w.ShowSection(s); w.UpdateLayout(); } catch { }
                sw.Stop();
                sb.AppendLine($"{r},{s},{sw.Elapsed.TotalMilliseconds:0.0}");
            }
        }
        total.Stop();
        proc.Refresh();
        double mem1 = proc.PrivateMemorySize64;
        sb.AppendLine($"TOTAL,{rounds},{total.Elapsed.TotalMilliseconds:0.0}");
        sb.AppendLine($"MEM0_MB,{mem0 / 1048576.0:0.0}");
        sb.AppendLine($"MEM1_MB,{mem1 / 1048576.0:0.0}");
        try { File.WriteAllText(outFile, sb.ToString()); } catch { }
        try { w.Close(); } catch { }
    }

    async Task RunUiHoldAsync(string name, int holdMs)
    {
        var target = UiShotTargets().FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        Window? w = null;
        try
        {
            w = target.Make();
            if (w == null) return;
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.ShowInTaskbar = false;
            w.Left = 140;
            w.Top = 120;
            w.Show();
            w.Activate();
            await Task.Delay(Math.Max(1000, holdMs));
        }
        catch (Exception ex)
        {
            try { DzTrace.Always("[ui-hold] " + ex); } catch { }
        }
        finally { try { w?.Close(); } catch { } }
    }

    /// <summary>--ui-cost=&lt;name&gt; --ui-cost-out=&lt;csv&gt;：同一进程内「开窗/关窗」反复采样私有内存，
    /// 用 (开窗 - 关窗) 的差值当这个窗口的实际内存成本 —— 避开跨进程/环境噪声。
    /// 同时记录构造+Show 的耗时与 idle CPU（两次采样之间的进程 CPU 增量）。</summary>
    async Task RunUiCostAsync(string name, int cycles, string outFile)
    {
        var target = UiShotTargets().FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("cycle,windowMB,openMs,cpuMs");
        for (int i = 1; i <= cycles; i++)
        {
            Window? w = null;
            try
            {
                FullGc();
                await Task.Delay(300);
                proc.Refresh();
                double before = proc.PrivateMemorySize64;

                w = target.Make();
                if (w == null) { sb.AppendLine($"{i},null,0,0"); continue; }
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.ShowInTaskbar = false;
                w.Left = 140;
                w.Top = 120;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                w.Show();
                w.Activate();
                await Task.Delay(700);
                w.UpdateLayout();
                await Task.Delay(200);
                sw.Stop();

                FullGc();
                await Task.Delay(300);
                proc.Refresh();
                double open = proc.PrivateMemorySize64;
                double cpu0 = proc.TotalProcessorTime.TotalMilliseconds;
                await Task.Delay(1500);   // idle 采样
                proc.Refresh();
                double cpuMs = proc.TotalProcessorTime.TotalMilliseconds - cpu0;

                sb.AppendLine($"{i},{Math.Round((open - before) / 1048576.0, 1)},{sw.ElapsedMilliseconds},{Math.Round(cpuMs)}");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"{i},error:{ex.GetType().Name},0,0");
            }
            finally
            {
                try { w?.Close(); } catch { }
                await Task.Delay(400);
                try { FullGc(); } catch { }
            }
        }
        try { File.WriteAllText(outFile, sb.ToString()); } catch { }
    }

    /// <summary>按 <see cref="FrameworkElement.Name"/> 在视觉树里递归找元素
    /// （--ui-shot 定位/滚动到字段行用；代码里 new 出来的行没有 NameScope，FindName 找不到）。</summary>
    static FrameworkElement? FindElementByName(DependencyObject root, string name)
    {
        if (root is FrameworkElement fe && fe.Name == name) return fe;
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var found = FindElementByName(System.Windows.Media.VisualTreeHelper.GetChild(root, i), name);
            if (found != null) return found;
        }
        return null;
    }

#if DEBUG
    /// <summary>
    /// 自测：--ui-bars-fps=&lt;csv&gt; --ui-bars-out=&lt;文件&gt;
    ///
    /// 进程内建一个普通窗口（窗口内容就是 <see cref="SpectrumBars"/>），按 csv 里的帧率
    /// 逐个设置 TargetFps + Apply（与属性面板 → ApplyBarsSettings 同一条路径），每档采样
    /// 2 秒，记录 PaintedFrames 增量 / 实测 fps / 进程 CPU 时间增量；最后再做一次
    /// live 变更（60fps 1s → 10fps 1s），验证「拖滑块实时生效」那条路径。
    /// 结果写 <paramref name="outFile"/>（CSV）。
    /// </summary>
    async Task RunUiBarsFpsProbeAsync(string fpsCsv, string outFile)
    {
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"# ui-bars-fps {DateTime.Now:yyyy-MM-dd HH:mm:ss} " +
                      $"screen={SystemParameters.PrimaryScreenWidth:0}x{SystemParameters.PrimaryScreenHeight:0}");
        sb.AppendLine("step,targetFps,paintedFrames,seconds,actualFps,cpuMs");

        var values = new List<int>();
        foreach (var part in fpsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (int.TryParse(part, out int v)) values.Add(v);
        if (values.Count == 0) values.AddRange(new[] { 0, 5, 24, 30, 60, 100 });

        Window? w = null;
        SpectrumBars? bars = null;
        try
        {
            bars = new SpectrumBars
            {
                BarCount = 32,
                BarWidth = 4,
                Source = "Simulated",     // 模拟律动：HasAudioSignal 恒 true，不会触发静音降帧
                TargetFps = values[0],
                ColorMode = "Gradient",
            };
            w = new Window
            {
                Title = "bars-fps-probe",
                Width = 640,
                Height = 240,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 120,
                Top = 120,
                ShowInTaskbar = false,
                Topmost = true,
                Background = System.Windows.Media.Brushes.Black,
                Content = bars,
            };
            w.Show();
            w.Activate();
            await Task.Delay(800);        // 等窗口加载 / 首帧
            w.UpdateLayout();
            bars.SetPlaying(true, false); // 开始播放；出帧速率由 TargetFps 决定

            // 单档采样：改 TargetFps + Apply → 200ms 让上一档尾部过去 → 采样 ms 毫秒。
            async Task<string> SampleAsync(int target, int ms, string tag)
            {
                bars!.TargetFps = target;
                bars.Apply();
                await Task.Delay(200);
                long f0 = bars.PaintedFrames;
                proc.Refresh();
                double cpu0 = proc.TotalProcessorTime.TotalMilliseconds;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await Task.Delay(ms);
                sw.Stop();
                long frames = bars.PaintedFrames - f0;
                proc.Refresh();
                double cpuMs = proc.TotalProcessorTime.TotalMilliseconds - cpu0;
                double actual = frames / sw.Elapsed.TotalSeconds;
                return $"{tag},{target},{frames},{sw.Elapsed.TotalSeconds:0.000},{actual:0.0},{cpuMs:0}";
            }

            foreach (int fps in values)
                sb.AppendLine(await SampleAsync(fps, 2000, fps.ToString()));

            // live 变更验证：不重建窗口，只改 TargetFps + Apply（滑块实时生效走的就是这条路径）。
            sb.AppendLine(await SampleAsync(60, 1000, "live-60"));
            sb.AppendLine(await SampleAsync(10, 1000, "live-10"));
        }
        catch (Exception ex)
        {
            sb.AppendLine($"ERROR,{ex.GetType().Name},{ex.Message.Replace(',', ';').Replace('\n', ' ').Replace('\r', ' ')}");
        }
        finally
        {
            try { w?.Close(); } catch { }
            try { File.WriteAllText(outFile, sb.ToString()); } catch { }
        }
    }
    /// <summary>
    /// 自测：--ui-pixel=&lt;样式 JSON 目录&gt; --ui-pixel-out=&lt;截图目录&gt;
    ///
    /// 逐个读 <c>visualizers/*.json</c>，用真实的 <see cref="SpectrumBars"/> +
    /// <see cref="PixelVisualizer"/> 画一条 344×113 的条区（播放 / 暂停 / 无媒体三态），
    /// 再用真实的 <see cref="MediaPlayerWidget"/> 出一张整窗图（验证外壳像素化）。
    /// 走的是组件里同一条渲染路径，这里能出图 = 播放器里也能出图。
    /// </summary>
    async Task RunUiPixelProbeAsync(string specDir, string outDir)
    {
        Directory.CreateDirectory(outDir);
        if (!Directory.Exists(specDir))
        {
            File.WriteAllText(Path.Combine(outDir, "ui-pixel-error.txt"),
                $"spec directory not found: {specDir}");
            return;
        }
        var log = new System.Text.StringBuilder();
        log.AppendLine($"# ui-pixel {DateTime.Now:yyyy-MM-dd HH:mm:ss} dpi=" +
                       $"{System.Windows.Media.VisualTreeHelper.GetDpi(new System.Windows.Controls.Border()).DpiScaleX:0.##}");
        // 自测不装包：把目录里的 JSON 直接注册成一个"假插件"的样式（绕过安装流程）。
        const string pluginId = "three-freezen.pixel-rhythm";
        AppearancePackService.Instance.DebugRegisterVisualizers(pluginId, "像素律动", specDir);

        foreach (var file in Directory.GetFiles(specDir, "*.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!PixelVisualizerSpecValidator.TryLoad(file, out var spec, out var error) || spec == null)
            {
                log.AppendLine($"{name}: INVALID — {error}");
                continue;
            }
            log.AppendLine($"{name}: ok style={spec.Style}");
            try
            {
                await RenderPixelShotAsync(spec, name, outDir);
                await RenderPixelWidgetAsync(spec,
                    AppearancePackService.VisualizerKey(pluginId, name), name, outDir);
            }
            catch (Exception ex)
            {
                log.AppendLine($"{name}: RENDER FAILED — {ex.GetType().Name} {ex.Message}");
            }
        }

        // 外壳像素化专项：点阵样式 + chrome 全开，再出一张整窗图
        var ledPath = Path.Combine(specDir, "led-matrix.json");
        if (PixelVisualizerSpecValidator.TryLoad(ledPath, out var led, out _) && led != null)
        {
            var opts = new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            };
            var chromeSpec = System.Text.Json.JsonSerializer
                .Deserialize<PixelVisualizerSpec>(
                    System.Text.Json.JsonSerializer.Serialize(led, opts), opts);
            if (chromeSpec != null)
            {
                chromeSpec.Chrome = new PixelChromeSpec
                {
                    Divider = "blocks",
                    Icons = "pixel",
                    TrackUnderline = true,
                };
                var chromeDir = Path.Combine(outDir, "_chrome");
                Directory.CreateDirectory(chromeDir);
                File.WriteAllText(Path.Combine(chromeDir, "chrome-on.json"),
                    System.Text.Json.JsonSerializer.Serialize(chromeSpec, new System.Text.Json.JsonSerializerOptions
                    {
                        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                        WriteIndented = true,
                    }));
                const string chromePlugin = "three-freezen.pixel-rhythm-chrome";
                AppearancePackService.Instance.DebugRegisterVisualizers(chromePlugin, "像素律动", chromeDir);
                await RenderPixelWidgetAsync(chromeSpec,
                    AppearancePackService.VisualizerKey(chromePlugin, "chrome-on"), "chrome-on", outDir);
            }
        }
        File.WriteAllText(Path.Combine(outDir, "ui-pixel-log.txt"), log.ToString());
    }

    /// <summary>条区级截图：播放 / 暂停 / 无媒体三态。</summary>
    async Task RenderPixelShotAsync(PixelVisualizerSpec spec, string name, string outDir)
    {
        Window? w = null;
        SpectrumBars? bars = null;
        try
        {
            double dpi = System.Windows.Media.VisualTreeHelper
                .GetDpi(new System.Windows.Controls.Border()).DpiScaleX;
            int cell = spec.Grid is { Cell: > 0 and <= 16 } ? (int)Math.Round(spec.Grid.Cell) : 0;
            int gap = (int)Math.Round(spec.Grid?.GapX ?? 2);
            bars = new SpectrumBars
            {
                Source = "Simulated",          // 模拟律动：不依赖 WASAPI，截图稳定
                TargetFps = 30,
                ColorMode = "Gradient",
                Visualizer = spec,
                CellSize = cell,
                CellGap = gap,
            };
            bars.BarCount = PixelVisualizer.ColumnsFor(spec, 344, dpi, cell, gap);
            bars.Apply();

            // 与真实组件同一套几何：窗口 380×190 − 上下 12 padding = 166，
            // 再拆成「条区 113 + 分割线行 8 + 曲目区 45」→ 条区正好 344 × 113
            var sheet = new System.Windows.Controls.Grid();
            sheet.RowDefinitions.Add(new System.Windows.Controls.RowDefinition
            { Height = new GridLength(1, GridUnitType.Star) });
            sheet.RowDefinitions.Add(new System.Windows.Controls.RowDefinition
            { Height = new GridLength(8) });
            sheet.RowDefinitions.Add(new System.Windows.Controls.RowDefinition
            { Height = new GridLength(45) });
            sheet.Children.Add(bars);
            System.Windows.Controls.Grid.SetRow(bars, 0);
            var host = new System.Windows.Controls.Border
            {
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0x0A, 0x12, 0x19)),
                Padding = new Thickness(18, 12, 18, 12),
                Child = sheet,
            };
            w = new Window
            {
                Title = "pixel-" + name,
                Width = 380,
                Height = 190,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 80,
                Top = 80,
                ShowInTaskbar = false,
                Topmost = true,
                Background = System.Windows.Media.Brushes.Black,
                Content = host,
            };
            w.Show();
            w.Activate();
            await Task.Delay(500);
            w.UpdateLayout();

            bars.SetPlaying(true, false);      // 播放中
            await Task.Delay(900);             // 让阶梯从 0 爬到稳态
            CaptureWindow(w, Path.Combine(outDir, name + "-playing.png"), 0);

            bars.SetPlaying(true, true);       // 暂停（冻结、压暗）
            await Task.Delay(220);
            CaptureWindow(w, Path.Combine(outDir, name + "-paused.png"), 0);

            bars.SetPlaying(false, false);     // 无媒体（只剩幽灵格）
            await Task.Delay(220);
            CaptureWindow(w, Path.Combine(outDir, name + "-empty.png"), 0);
        }
        finally
        {
            try { w?.Close(); } catch { }
            await Task.Delay(120);
        }
    }

    /// <summary>
    /// 整窗截图：真实 <see cref="MediaPlayerWidget"/>（含分割线 / 控制图标 / 曲名），
    /// 验证外壳像素化与组件里「选中样式 → 列数 → 频谱分段」那条链路。
    /// 离屏窗口 + RenderTargetBitmap，2× 出图。
    /// </summary>
    async Task RenderPixelWidgetAsync(PixelVisualizerSpec spec, string key, string name, string outDir,
        bool paletteOverride = false, string colorMode = "Gradient",
        string color1 = "#7CF5FF", string color2 = "#B58CFF")
    {
        var player = new DesktopMediaPlayer
        {
            Mode = MediaDisplayMode.Bars,
            Width = 380,
            Height = 190,
            BarsModeWidth = 380,
            BarsModeHeight = 190,
            BarsVisualizer = key,
            BarsCellSize = spec.Grid is { Cell: > 0 and <= 16 } ? (int)Math.Round(spec.Grid.Cell) : 0,
            BarsCellGap = spec.Grid == null ? -1 : (int)Math.Round(spec.Grid.GapX),
            // 配色覆盖自测：像素样式默认跟随样式包，这里显式打开覆盖来证明面板颜色真的生效
            BarsPaletteOverride = paletteOverride,
            BarsColorMode = colorMode,
            BarsColor = color1,
            BarsColor2 = color2,
            FillColor = "#B3101418",          // 预览要有底，否则透明窗口在 PNG 里是空的
            EnableLiquidGlass = false,
            ShowControls = true,
            ShowTrackInfo = true,
            ShowDivider = true,
        };
        var win = new MediaPlayerWidget(player, _widgetService!)
        {
            Left = -8000,
            Top = -8000,
            Width = 380,
            Height = 190,
            ShowInTaskbar = false,
        };
        try
        {
            win.Show();
            await Task.Delay(900);
            // 截图状态：先停 1s 轮询（否则注入的曲目会被真实会话覆盖），注入后再截
            MediaSessionService.Instance.SuspendRefresh(true);
            MediaSessionService.Instance.InjectPreview(new MediaNowPlaying
            {
                Title = "雨夜信号",
                Artist = "Neon Skyline",
                Album = "Midnight FM",
                SourceApp = "preview",
                State = MediaPlaybackState.Playing,
            }, null);
            await Task.Delay(160);
            // 像素样式的点亮格是按帧「逐格上升」的：原地补几帧预览电平，让它爬满
            for (int i = 0; i < 12; i++)
            {
                try { win.Bars.PrimePreviewLevels(); } catch { }
                await Task.Delay(34);
            }
            win.UpdateLayout();
            int pw = Math.Max(1, (int)Math.Round(win.ActualWidth * 2));
            int ph = Math.Max(1, (int)Math.Round(win.ActualHeight * 2));
            var rtb = new RenderTargetBitmap(pw, ph, 192, 192, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(win);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(Path.Combine(outDir, name + "-widget.png"));
            enc.Save(fs);
        }
        finally
        {
            try { MediaSessionService.Instance.SuspendRefresh(false); } catch { }
            try { win.Close(); } catch { }
            await Task.Delay(150);
        }
    }
    /// <summary>
    /// 自测：--pixel-e2e=&lt;.dopkg 路径&gt; --pixel-e2e-out=&lt;目录&gt;
    ///
    /// 走**真实安装**（PluginInstaller）把像素律动外观包装进本机插件目录，然后截：
    /// 市场列表、插件详情、播放器属性面板、以及用「装出来的样式 key」渲染的播放器实例。
    /// 与 <c>--ui-pixel</c> 的区别：那条是绕过安装直接注入样式，这条证明安装 → 注册 → 选用整条链路。
    /// </summary>
    async Task RunPixelEndToEndAsync(string packPath, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var log = new System.Text.StringBuilder();
        log.AppendLine($"# pixel-e2e {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        var service = PluginService.Instance;
        try
        {
            var result = await service.Installer!.InstallFromFileAsync(packPath);
            log.AppendLine($"install: success={result.Success} error={result.Error} " +
                           $"id={result.Record?.Id} version={result.Record?.Version} dir={result.InstallDir}");
            if (!result.Success) { File.WriteAllText(Path.Combine(outDir, "pixel-e2e-log.txt"), log.ToString()); return; }
            service.RefreshRecords();
            await Task.Delay(500);

            var visualizers = AppearancePackService.Instance.Visualizers;
            log.AppendLine($"visualizers registered = {visualizers.Count}");
            foreach (var v in visualizers)
                log.AppendLine($"  {v.Key} | {v.DisplayName} | style={v.Spec.Style} | {v.DropdownLabel}");

            // ── 01 市场列表（真窗口 + 屏幕抓取）──
            EnsureManagementWindow();
            var management = _managementWindow;
            if (management != null)
            {
                management.WindowStartupLocation = WindowStartupLocation.Manual;
                management.Left = 60;
                management.Top = 40;
                management.Show();
                management.ShowSection("plugins");
                await Task.Delay(1400);
                management.UpdateLayout();
                // 市场 tab 连不上 GitHub 时只会显示缓存错误态；切到「已安装」才是这次要证的
                var pluginsPage = FindVisualChildren<DesktopZones.Views.Pages.PluginsPage>(management)
                    .FirstOrDefault();
                pluginsPage?.SelectTab(1);
                await Task.Delay(900);
                management.UpdateLayout();
                // 用 RenderTargetBitmap 抓窗口而不是截屏：截屏会被其它窗口挡住 / 叠进别人的画面
                CaptureTarget(management, Path.Combine(outDir, "01-market.png"), 1.0);
                log.AppendLine("01-market.png captured (已安装 tab)");
            }

            // ── 02 插件详情（离屏 + RenderTargetBitmap）──
            var record = result.Record == null ? null : service.GetRecord(result.Record.Id);
            if (record != null && result.Manifest != null)
            {
                var entry = new PluginCatalogEntry
                {
                    Id = record.Id,
                    Kind = record.Kind,
                    Kinds = record.Kinds,
                    Name = result.Manifest.Name,
                    Summary = result.Manifest.Summary,
                    Description = result.Manifest.Description,
                };
                var dialog = new PluginDetailDialog(entry, record)
                {
                    Left = -8000,
                    Top = -8000,
                    ShowInTaskbar = false,
                };
                dialog.Show();
                await Task.Delay(700);
                dialog.UpdateLayout();
                CaptureTarget(dialog, Path.Combine(outDir, "02-detail.png"), 1.5);
                log.AppendLine("02-detail.png captured");
                dialog.Close();
            }

            // ── 03 播放器属性面板（离屏 + RenderTargetBitmap）──
            var player = new DesktopMediaPlayer
            {
                Mode = MediaDisplayMode.Bars,
                Width = 380,
                Height = 190,
                BarsVisualizer = visualizers.FirstOrDefault()?.Key ?? "",
            };
            var panel = new PropertyWindow(player, _configService!)
            {
                Left = -8000,
                Top = -8000,
                ShowInTaskbar = false,
            };
            panel.Show();
            await Task.Delay(900);
            panel.UpdateLayout();
            // 面板比窗口高：把「律动样式」那行滚进可视区再截（否则截到的全是开关区）
            var builtin = LocalizationService.Instance["MediaProp.BarsVisualizer.Builtin"];
            foreach (var combo in FindVisualChildren<System.Windows.Controls.ComboBox>(panel))
            {
                var texts = combo.Items.OfType<System.Windows.Controls.ComboBoxItem>()
                    .Select(item => item.Content?.ToString() ?? "").ToList();
                if (!texts.Contains(builtin)) continue;
                combo.BringIntoView();
                await Task.Delay(350);
                panel.UpdateLayout();
                log.AppendLine($"律动样式下拉（{texts.Count} 项）：{string.Join(" / ", texts)}");
                break;
            }
            CaptureTarget(panel, Path.Combine(outDir, "03-property.png"), 1.5);
            log.AppendLine("03-property.png captured");

            // 颜色行 / 「覆盖样式配色」那一段也截一张（证明像素样式下颜色不再置灰）
            var overrideLabel = LocalizationService.Instance["MediaProp.BarsPaletteOverride"];
            var colorLabel = LocalizationService.Instance["MediaProp.Color"];
            var colorAnchor = FindVisualChildren<System.Windows.Controls.TextBlock>(panel)
                .FirstOrDefault(tb => (tb.Text as string) == colorLabel);
            if (colorAnchor != null) colorAnchor.BringIntoView();
            else
            {
                var cb = FindVisualChildren<System.Windows.Controls.CheckBox>(panel)
                    .FirstOrDefault(c => (c.Content as string) == overrideLabel);
                cb?.BringIntoView();
            }
            await Task.Delay(350);
            panel.UpdateLayout();
            // 面板比窗口高：BringIntoView 只把锚点贴到可视区底部，再往下滚一点让
            // 「着色方式 / 律动条颜色 / 渐变颜色」整段都进画面
            var scroller = FindVisualChildren<System.Windows.Controls.ScrollViewer>(panel)
                .FirstOrDefault(sv => sv.IsVisible && sv.ScrollableHeight > 0);
            if (scroller != null)
            {
                scroller.ScrollToVerticalOffset(scroller.VerticalOffset + 96);
                await Task.Delay(200);
                panel.UpdateLayout();
            }
            CaptureTarget(panel, Path.Combine(outDir, "03b-property-colors.png"), 1.5);
            log.AppendLine("03b-property-colors.png captured");

            // 「跟随的应用 / 封面取色」那一段（用户要求把那两段说明小字也删掉）
            var accentLabel = LocalizationService.Instance["MediaProp.AccentFromCover"];
            var accentCb = FindVisualChildren<System.Windows.Controls.CheckBox>(panel)
                .FirstOrDefault(c => (c.Content as string) == accentLabel);
            accentCb?.BringIntoView();
            await Task.Delay(350);
            panel.UpdateLayout();
            CaptureTarget(panel, Path.Combine(outDir, "03c-property-playback.png"), 1.5);
            log.AppendLine("03c-property-playback.png captured");

            // 滚轮自测：律动样式下拉收起时，滚轮不应改选中项，而应该把面板滚起来
            var styleCombo = FindVisualChildren<System.Windows.Controls.ComboBox>(panel)
                .FirstOrDefault(c => c.Items.OfType<System.Windows.Controls.ComboBoxItem>()
                    .Any(item => (item.Content?.ToString() ?? "") == builtin));
            if (styleCombo != null && System.Windows.Input.Mouse.PrimaryDevice != null)
            {
                int before = styleCombo.SelectedIndex;
                double svBefore = scroller?.VerticalOffset ?? 0;
                styleCombo.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(
                    System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    Source = styleCombo,
                });
                await Task.Delay(200);
                panel.UpdateLayout();
                log.AppendLine($"滚轮自测：选中项 {before} -> {styleCombo.SelectedIndex}；" +
                               $"面板滚动 {(scroller?.VerticalOffset ?? 0):0}（原 {svBefore:0}）");
            }
            panel.Close();

            // ── 04 用装出来的样式渲染播放器实例 ──
            int index = 0;
            foreach (var visualizer in visualizers)
            {
                await RenderPixelWidgetAsync(visualizer.Spec, visualizer.Key,
                    $"04-player-{++index:00}-{visualizer.VisualizerId}", outDir);
            }
            // ── 05 像素配色覆盖：同一条 LED，单色 / 渐变两版（证明面板颜色对像素样式生效）──
            var led = visualizers.FirstOrDefault(v => v.VisualizerId == "led-matrix")
                      ?? visualizers.FirstOrDefault();
            if (led?.Spec != null)
            {
                await RenderPixelWidgetAsync(led.Spec, led.Key, "05-colors-01-led-single", outDir,
                    paletteOverride: true, colorMode: "Single",
                    color1: "#FF8A1F", color2: "#FF8A1F");
                await RenderPixelWidgetAsync(led.Spec, led.Key, "05-colors-02-led-gradient", outDir,
                    paletteOverride: true, colorMode: "Gradient",
                    color1: "#FFC24A", color2: "#FF3D9A");
                log.AppendLine("color override shots: 2");
            }
            log.AppendLine($"player shots: {visualizers.Count}");
        }
        catch (Exception ex)
        {
            log.AppendLine($"FAILED {ex.GetType().Name}: {ex.Message}");
            log.AppendLine(ex.ToString());
        }
        finally
        {
            try { File.WriteAllText(Path.Combine(outDir, "pixel-e2e-log.txt"), log.ToString()); } catch { }
        }
    }

    /// <summary>把一个窗口整体渲染成 PNG（离屏窗口用；scale 是放大倍数）。</summary>
    static void CaptureTarget(Window w, string path, double scale)
    {
        int pw = Math.Max(1, (int)Math.Round(w.ActualWidth * scale));
        int ph = Math.Max(1, (int)Math.Round(w.ActualHeight * scale));
        var rtb = new RenderTargetBitmap(pw, ph, 96 * scale, 96 * scale,
            System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(w);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    static IEnumerable<T> FindVisualChildren<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var nested in FindVisualChildren<T>(child)) yield return nested;
        }
    }

#endif

    static void FullGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    // ---- 屏幕抓取 ---------------------------------------------------------------

    static string? CaptureWindow(Window w, string path, int margin)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return null;
        if (!ShotGetWindowRect(hwnd, out var r)) return null;

        int x = r.Left - margin, y = r.Top - margin;
        int cw = (r.Right - r.Left) + margin * 2;
        int ch = (r.Bottom - r.Top) + margin * 2;
        if (cw <= 0 || ch <= 0) return null;

        // 限制在虚拟桌面内（多屏时虚拟桌面原点可能是负数）
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77);
        int vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
        int sx = Math.Max(x, vx), sy = Math.Max(y, vy);
        int ex = Math.Min(x + cw, vx + vw), ey = Math.Min(y + ch, vy + vh);
        if (ex - sx <= 0 || ey - sy <= 0) return null;
        cw = ex - sx; ch = ey - sy;

        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBmp = CreateCompatibleBitmap(screenDc, cw, ch);
        IntPtr old = SelectObject(memDc, hBmp);
        try
        {
            if (!BitBlt(memDc, 0, 0, cw, ch, screenDc, sx, sy, SRCCOPY)) return null;
            var bs = Imaging.CreateBitmapSourceFromHBitmap(hBmp, IntPtr.Zero,
                Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bs));
            using var fs = File.Create(path);
            enc.Save(fs);
            return $"({sx},{sy}) {cw}x{ch}";
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(hBmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    const int SRCCOPY = 0x00CC0020;

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll", EntryPoint = "GetWindowRect")] static extern bool ShotGetWindowRect(IntPtr hWnd, out ShotRect lpRect);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int nIndex);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr hdc, int x, int y, int w, int h,
        IntPtr hdcSrc, int x1, int y1, int rop);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);

    [StructLayout(LayoutKind.Sequential)]
    struct ShotRect { public int Left, Top, Right, Bottom; }
}
