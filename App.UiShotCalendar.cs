#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using DesktopZones.Helpers;
using DesktopZones.Models;
using DesktopZones.Services;
using DesktopZones.Views;

namespace DesktopZones;

/// <summary>
/// 自测用：--ui-shot-calendar=&lt;目录&gt; [--cal-pack=&lt;dopkg&gt;]
/// 创建「内置 / 01 排印 / 02 仪表 / 04 节拍」四个日历窗口（300×490）各截一张，
/// 另加窄 280 与磁贴两个 01 变体；文件名为 cal-&lt;variant&gt;.png，耗时写进 manifest.txt。
/// 只在 Debug 构建存在；不改动 --ui-shot 的既有行为。
/// </summary>
public partial class App
{
    async Task RunCalendarStyleShotsAsync(string dir, string? packPath)
    {
        Directory.CreateDirectory(dir);
        var manifest = new StringBuilder();
        manifest.AppendLine($"ui-shot-calendar {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        const string packId = "three-freezen.calendarstyles";
        if (AppearancePackService.Instance.CalendarStyles.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(packPath) || !File.Exists(packPath))
            {
                manifest.AppendLine("SKIP: calendar styles pack is not installed and --cal-pack is missing");
                File.WriteAllText(Path.Combine(dir, "manifest.txt"), manifest.ToString());
                return;
            }
            var result = await PluginService.Instance.Installer!.InstallFromFileAsync(packPath);
            PluginService.Instance.RefreshRecords();
            manifest.AppendLine($"install {packId}: {(result.Success ? "OK" : "FAIL " + result.Error)}");
        }
        if (PluginService.Instance.GetRecord(packId)?.Enabled != true)
            PluginService.Instance.SetEnabled(packId, true);
        var styles = AppearancePackService.Instance.CalendarStyles;
        manifest.AppendLine($"styles={styles.Count}: " +
            string.Join(", ", styles.Select(s => s.StyleId)));

        string Key(string id) => styles.FirstOrDefault(s => s.StyleId == id)?.Key ?? "";
        var variants = new List<(string Name, string Key, double W, double H, bool Tile)>
        {
            ("builtin", "", 300, 490, false),
            ("typographic", Key("typographic"), 300, 490, false),
            ("instrument", Key("instrument"), 300, 490, false),
            ("beat", Key("beat"), 300, 490, false),
            ("typographic-narrow280", Key("typographic"), 280, 490, false),
            ("typographic-tile", Key("typographic"), 300, 490, true),
            // D5 证据：低 alpha 填充 + 液态玻璃开 → 宿主应把渲染填充 alpha 钳到 style.contrast.minFillAlpha(0.86)
            ("typographic-lowfill-glass", Key("typographic"), 300, 490, false),
        };

        foreach (var v in variants)
        {
            if (v.Name != "builtin" && string.IsNullOrEmpty(v.Key))
            {
                manifest.AppendLine($"{v.Name}: SKIP (style not registered)");
                continue;
            }
            Window? w = null;
            try
            {
                var calendar = new DesktopCalendar
                {
                    Width = v.W,
                    Height = v.H,
                    X = 200,
                    Y = 100,
                    CalendarStyle = v.Key,
                    TileMode = v.Tile,
                    IsVisible = true,
                };
                if (v.Name.Contains("lowfill"))
                {
                    // 刻意给一个远低于下限的填充（8% 黑）+ 开液态玻璃，验证 D5 钳制真的生效。
                    calendar.FillColor = "#14000000";
                    calendar.EnableLiquidGlass = true;
                }
                SeedStyleShots(calendar);
                w = new CalendarWidget(calendar, _widgetService!)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    ShowInTaskbar = false,
                    Topmost = true,
                    Left = 200,
                    Top = 100,
                    // 2026-11-28: CalendarWidget 构造不读 calendar.Width/Height（XAML 固定 300×490），
                    // 这里显式把变体尺寸套到窗口上，窄 280 才是真的 280。
                    Width = v.W,
                    Height = v.H,
                };
                w.Show();
                await Task.Delay(650);
                // 选中 11/15（≠ 今日 28），让「选中框 / 四角刻」单独可见；再显式刷新一次样式与 overlay。
                (w.DataContext as ViewModels.CalendarViewModel)?.SelectDate("2026-11-15");
                ((CalendarWidget)w).RefreshAppearance(null, false);
                await Task.Delay(150);
                w.UpdateLayout();
                // F6 计时：ApplyStyle → ApplyCalendarStyle（含 overlay 重建）连跑 3 次
                var widget = (CalendarWidget)w;
                var sw = Stopwatch.StartNew();
                widget.ApplyStyle();
                var first = sw.ElapsedMilliseconds;
                var rest = new List<long>();
                for (var i = 0; i < 3; i++)
                {
                    sw.Restart();
                    widget.ApplyStyle();
                    rest.Add(sw.ElapsedMilliseconds);
                }
                var path = Path.Combine(dir, "cal-" + v.Name + ".png");
                var saved = CaptureWindow(w, path, 40);
                var dpi = VisualTreeHelper.GetDpi(w);
                manifest.AppendLine($"{v.Name}: {(saved != null ? "OK" : "CAPTURE-FAILED")}" +
                    $"  applyStyleMs={first} repeat=[{string.Join(",", rest)}]" +
                    $"  size={v.W}x{v.H}{(v.Tile ? " tile" : "")}" +
                    $"  actual={w.ActualWidth:F0}x{w.ActualHeight:F0}" +
                    $"  fillAlpha={widget.EffectiveFillAlpha:F2}" +
                    $"  dpi={dpi.PixelsPerInchX:F0}({dpi.PixelsPerDip:F2})");
            }
            catch (Exception ex)
            {
                manifest.AppendLine($"{v.Name}: ERROR {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                try { w?.Close(); } catch { }
                await Task.Delay(120);
            }
        }
        File.WriteAllText(Path.Combine(dir, "manifest.txt"), manifest.ToString());
    }

    /// <summary>给自测日历种子备注，覆盖「备注三档 / 已完成 / 有备注标记」三种状态：
    /// 11/15 三条（Low / Normal / High，其中 Normal 已完成，选中日 → 备注列表 3 行）；
    /// 11/22 一条 High（让日期格出现备注标记）。</summary>
    static void SeedStyleShots(DesktopCalendar calendar)
    {
        calendar.Notes["2026-11-15"] = new List<CalendarNote>
        {
            new()
            {
                Date = "2026-11-15",
                Content = "低优先级：确认本周排期",
                Priority = NotePriority.Low,
            },
            new()
            {
                Date = "2026-11-15",
                Content = "中优先级：把备注面板收进日历本体",
                Priority = NotePriority.Normal,
                IsCompleted = true,
            },
            new()
            {
                Date = "2026-11-15",
                Content = "高优先级：11/30 前定三套样式",
                Priority = NotePriority.High,
            },
        };
        calendar.Notes["2026-11-22"] = new List<CalendarNote>
        {
            new()
            {
                Date = "2026-11-22",
                Content = "高优先级：复验环状勾选",
                Priority = NotePriority.High,
            },
        };
    }
}
#endif
