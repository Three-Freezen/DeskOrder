using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using DesktopZones.Models;

namespace DesktopZones.Helpers;

/// <summary>
/// 日历样式的可绑定状态。**内置默认值 = 当前外观**（今日 26×26 填充块、选中 32×32 方框、
/// 备注 4px 圆点、字号 14/10/12/11），所以没装插件时渲染与改动前完全一致。
/// 通过 <c>Window.Resources</c> 里的一个实例共享给全部绑定；切换样式时只改属性，不换对象。
/// </summary>
public sealed class CalendarStyleState : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    bool Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    /// <summary>内置标记（今日填充块 / 选中方框 / 备注圆点）的总开关：
    /// 插件样式激活时一律 Collapsed（标记全部交给 overlay），切回内置恢复 Visible。
    /// 与 overlay 画的是哪种标记无关 —— 否则 noteMark=Visible 时内置红点会和 overlay 叠成双标记。</summary>
    Visibility _builtinMarkers = Visibility.Visible;
    public Visibility BuiltinMarkerVisibility
    {
        get => _builtinMarkers;
        set => Set(ref _builtinMarkers, value, nameof(BuiltinMarkerVisibility));
    }

    // ── 今日 ──
    Visibility _todayFill = Visibility.Visible;    public Visibility TodayFillVisibility { get => _todayFill; set => Set(ref _todayFill, value, nameof(TodayFillVisibility)); }

    Visibility _todayUnderline = Visibility.Collapsed;
    public Visibility TodayUnderlineVisibility { get => _todayUnderline; set => Set(ref _todayUnderline, value, nameof(TodayUnderlineVisibility)); }

    Visibility _todayRing = Visibility.Collapsed;
    public Visibility TodayRingVisibility { get => _todayRing; set => Set(ref _todayRing, value, nameof(TodayRingVisibility)); }

    double _todayW = 14, _todayH = 2, _todayR, _todayThick = 1.5, _todaySize = 22;
    public double TodayWidth { get => _todayW; set => Set(ref _todayW, value, nameof(TodayWidth)); }
    public double TodayHeight { get => _todayH; set => Set(ref _todayH, value, nameof(TodayHeight)); }
    public double TodayRadius { get => _todayR; set { if (Set(ref _todayR, value, nameof(TodayRadius))) Raise(nameof(TodayUnderlineMargin)); } }
    public double TodayThickness { get => _todayThick; set => Set(ref _todayThick, value, nameof(TodayThickness)); }
    public double TodaySize { get => _todaySize; set { if (Set(ref _todaySize, value, nameof(TodaySize))) Raise(nameof(TodayRingCorner)); } }
    public CornerRadius TodayRingCorner => new(TodaySize / 2.0);

    double _todayOffsetY = 12;
    public double TodayOffsetY { get => _todayOffsetY; set { if (Set(ref _todayOffsetY, value, nameof(TodayOffsetY))) Raise(nameof(TodayUnderlineMargin)); } }
    public Thickness TodayUnderlineMargin => new(0, TodayOffsetY, 0, 0);

    // ── 选中 ──
    Visibility _selBox = Visibility.Visible;
    public Visibility SelectionBoxVisibility { get => _selBox; set => Set(ref _selBox, value, nameof(SelectionBoxVisibility)); }

    Visibility _selCorners = Visibility.Collapsed;
    public Visibility SelectionCornersVisibility { get => _selCorners; set => Set(ref _selCorners, value, nameof(SelectionCornersVisibility)); }

    Geometry? _selGeom;
    public Geometry? SelectionCornersGeometry { get => _selGeom; set => Set(ref _selGeom, value, nameof(SelectionCornersGeometry)); }

    // ── 备注标记（三档优先级；几何在 apply 时按格尺寸算好）──
    Visibility _noteMarks = Visibility.Visible;
    public Visibility NoteMarksVisibility { get => _noteMarks; set => Set(ref _noteMarks, value, nameof(NoteMarksVisibility)); }

    Geometry? _n1, _n2, _n3;
    public Geometry? NoteGeometry1 { get => _n1; set => Set(ref _n1, value, nameof(NoteGeometry1)); }
    public Geometry? NoteGeometry2 { get => _n2; set => Set(ref _n2, value, nameof(NoteGeometry2)); }
    public Geometry? NoteGeometry3 { get => _n3; set => Set(ref _n3, value, nameof(NoteGeometry3)); }

    double _na1 = 0.45, _na2 = 0.70, _na3 = 1.0;
    public double NoteAlpha1 { get => _na1; set => Set(ref _na1, value, nameof(NoteAlpha1)); }
    public double NoteAlpha2 { get => _na2; set => Set(ref _na2, value, nameof(NoteAlpha2)); }
    public double NoteAlpha3 { get => _na3; set => Set(ref _na3, value, nameof(NoteAlpha3)); }

    // ── 字阶 ──
    double _dateSize = 12, _weekdaySize = 10, _monthSize = 14, _noteTitleSize = 11, _noteRowSize = 11;
    public double DateFontSize { get => _dateSize; set => Set(ref _dateSize, value, nameof(DateFontSize)); }
    public double WeekdayFontSize { get => _weekdaySize; set => Set(ref _weekdaySize, value, nameof(WeekdayFontSize)); }
    public double MonthFontSize { get => _monthSize; set => Set(ref _monthSize, value, nameof(MonthFontSize)); }
    public double NoteTitleFontSize { get => _noteTitleSize; set => Set(ref _noteTitleSize, value, nameof(NoteTitleFontSize)); }
    public double NoteRowFontSize { get => _noteRowSize; set => Set(ref _noteRowSize, value, nameof(NoteRowFontSize)); }

    int _monthWeight = 600;
    public int MonthWeight { get => _monthWeight; set { if (Set(ref _monthWeight, value, nameof(MonthWeight))) Raise(nameof(MonthFontWeight)); } }
    public FontWeight MonthFontWeight => (FontWeight)new FontWeightConverter()
        .ConvertFromInvariantString(MonthWeight.ToString())!;

    double _dateOutAlpha = 0.25;
    public double DateOutAlpha { get => _dateOutAlpha; set => Set(ref _dateOutAlpha, value, nameof(DateOutAlpha)); }

    double _weekdayAlpha = 1.0;
    public double WeekdayAlpha { get => _weekdayAlpha; set => Set(ref _weekdayAlpha, value, nameof(WeekdayAlpha)); }

    // 等宽族：由代码在 apply 时套到 TextBlock 上（默认 null = 继承应用字体，与现在一致）
    FontFamily? _mono = null;
    public FontFamily? MonoFontFamily => _mono;
    public bool DateMono { get; private set; }
    public bool WeekdayMono { get; private set; }
    public bool NoteMono { get; private set; }

    // ── 备注面板 / 勾选框 ──
    Thickness _notePadding = new(6);
    public Thickness NotePadding { get => _notePadding; set => Set(ref _notePadding, value, nameof(NotePadding)); }

    CornerRadius _noteCorner = new(6);
    public CornerRadius NoteCorner { get => _noteCorner; set => Set(ref _noteCorner, value, nameof(NoteCorner)); }

    double _checkSize = 14, _checkRadius = 3, _checkThick = 1;
    public double CheckBoxSize { get => _checkSize; set => Set(ref _checkSize, value, nameof(CheckBoxSize)); }
    public double CheckBoxRadius { get => _checkRadius; set { if (Set(ref _checkRadius, value, nameof(CheckBoxRadius))) Raise(nameof(CheckBoxCorner)); } }
    public CornerRadius CheckBoxCorner => new(CheckBoxRadius);
    public double CheckBoxThickness { get => _checkThick; set => Set(ref _checkThick, value, nameof(CheckBoxThickness)); }

    double _rowH = 26;
    public double NoteRowHeight { get => _rowH; set => Set(ref _rowH, value, nameof(NoteRowHeight)); }

    // ── 备注优先级竖条（04）──
    Visibility _barVisibility = Visibility.Collapsed;
    public Visibility PriorityBarVisibility { get => _barVisibility; set => Set(ref _barVisibility, value, nameof(PriorityBarVisibility)); }
    double _bar1 = 8, _bar2 = 14, _bar3 = 20;
    public double PriorityBar1 { get => _bar1; set => Set(ref _bar1, value, nameof(PriorityBar1)); }
    public double PriorityBar2 { get => _bar2; set => Set(ref _bar2, value, nameof(PriorityBar2)); }
    public double PriorityBar3 { get => _bar3; set => Set(ref _bar3, value, nameof(PriorityBar3)); }

    void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>恢复「当前外观」默认值（没装插件 / 未知 key / 停用）。</summary>
    public void ResetToBuiltin()
    {
        BuiltinMarkerVisibility = Visibility.Visible;
        TodayFillVisibility = Visibility.Visible;
        TodayUnderlineVisibility = Visibility.Collapsed;
        TodayRingVisibility = Visibility.Collapsed;
        TodayWidth = 14; TodayHeight = 2; TodayRadius = 0; TodayOffsetY = 12;
        TodayThickness = 1.5; TodaySize = 22;
        SelectionBoxVisibility = Visibility.Visible;
        SelectionCornersVisibility = Visibility.Collapsed;
        SelectionCornersGeometry = null;
        NoteMarksVisibility = Visibility.Visible;
        NoteGeometry1 = NoteGeometry2 = NoteGeometry3 = null;
        NoteAlpha1 = 0.45; NoteAlpha2 = 0.70; NoteAlpha3 = 1.0;
        DateFontSize = 12; WeekdayFontSize = 10; MonthFontSize = 14;
        NotesFontSizes(11, 11);
        MonthWeight = 600;
        DateOutAlpha = 0.25;
        WeekdayAlpha = 1.0;
        DateMono = WeekdayMono = NoteMono = false;
        NotePadding = new Thickness(6);
        NoteCorner = new CornerRadius(6);
        CheckBoxSize = 14; CheckBoxRadius = 3; CheckBoxThickness = 1;
        NoteRowHeight = 26;
        PriorityBarVisibility = Visibility.Collapsed;
        PriorityBar1 = 8; PriorityBar2 = 14; PriorityBar3 = 20;
    }

    void NotesFontSizes(double title, double row)
    {
        NoteTitleFontSize = title;
        NoteRowFontSize = row;
    }

    /// <summary>套用一份插件样式（cellW/cellH = 当前日期格宽高，用于备注标记几何）。</summary>
    public void Apply(CalendarStyleSpec spec, double cellW, double cellH)
    {
        // 插件样式激活：内置标记一律让位给 overlay（不论 overlay 画哪一类标记），避免双标记。
        BuiltinMarkerVisibility = Visibility.Collapsed;
        var t = spec.Typography ?? new CalendarStyleTypography();
        DateFontSize = t.Date?.Size ?? 12;
        WeekdayFontSize = t.Weekday?.Size ?? 10;
        MonthFontSize = t.Month?.Size ?? 14;
        MonthWeight = t.Month?.Weight ?? 600;
        DateOutAlpha = t.DateOutOfMonthAlpha;
        WeekdayAlpha = t.Weekday?.Alpha ?? 1.0;
        NotesFontSizes(t.NoteTitle?.Size ?? 11, t.NoteRow?.Size ?? 11);
        DateMono = t.Date?.Mono ?? false;
        WeekdayMono = t.Weekday?.Mono ?? false;
        NoteMono = t.NoteRow?.Mono ?? false;

        var today = spec.Today ?? new CalendarStyleToday();
        var tk = (today.Kind ?? "none").Trim().ToLowerInvariant();
        TodayFillVisibility = tk == "filled" ? Visibility.Visible : Visibility.Collapsed;
        TodayUnderlineVisibility = tk == "underline" ? Visibility.Visible : Visibility.Collapsed;
        TodayRingVisibility = tk == "ring" ? Visibility.Visible : Visibility.Collapsed;
        TodayWidth = today.Width; TodayHeight = today.Height; TodayRadius = today.Radius;
        TodayOffsetY = today.OffsetY; TodayThickness = today.Thickness; TodaySize = today.Size;

        var sel = spec.Selection ?? new CalendarStyleSelection();
        var sk = (sel.Kind ?? "none").Trim().ToLowerInvariant();
        SelectionBoxVisibility = sk == "box" ? Visibility.Visible : Visibility.Collapsed;
        SelectionCornersVisibility = sk == "corners" ? Visibility.Visible : Visibility.Collapsed;
        SelectionCornersGeometry = sk == "corners"
            ? BuildCorners(cellW, cellH, sel.Size, sel.CornerArm, sel.Thickness)
            : null;

        var mark = spec.NoteMark ?? new CalendarStyleNoteMark();
        var mk = (mark.Kind ?? "none").Trim().ToLowerInvariant();
        NoteMarksVisibility = mk == "none" ? Visibility.Collapsed : Visibility.Visible;
        var lengths = mark.Lengths is { Count: 3 } ? mark.Lengths : new List<double> { 4, 7, 10 };
        var sizes = mark.Sizes is { Count: 3 } ? mark.Sizes : new List<double> { 2.8, 3.8, 4.8 };
        var alphas = mark.Alpha is { Count: 3 } ? mark.Alpha : new List<double> { 0.45, 0.70, 1.0 };
        NoteAlpha1 = alphas[0]; NoteAlpha2 = alphas[1]; NoteAlpha3 = alphas[2];
        NoteGeometry1 = BuildNoteMark(mk, cellW, cellH, lengths[0], sizes[0], mark.Thickness, mark.Offset);
        NoteGeometry2 = BuildNoteMark(mk, cellW, cellH, lengths[1], sizes[1], mark.Thickness, mark.Offset);
        NoteGeometry3 = BuildNoteMark(mk, cellW, cellH, lengths[2], sizes[2], mark.Thickness, mark.Offset);

        var notes = spec.Notes ?? new CalendarStyleNotes();
        NoteRowHeight = notes.RowHeight;
        var cb = notes.Checkbox ?? new CalendarStyleCheckbox();
        CheckBoxSize = cb.Size; CheckBoxRadius = cb.Radius; CheckBoxThickness = cb.Thickness;
        CheckBoxCornerRadius(cb);
        var panel = (notes.Panel ?? "topRule").Trim().ToLowerInvariant();
        // 2026-11-28: panel 已 ToLowerInvariant()，这里必须用小写比较（原先用驼峰 "strokeBox"/"priorityBar"，
        // 永远匹配不上 → 04 的优先级竖条不显示、02 的内边距/圆角落到 else 分支）。
        NotePadding = panel == "strokebox" ? new Thickness(8, 6, 8, 6) : new Thickness(6, 6, 6, 4);
        NoteCorner = new CornerRadius(panel == "strokebox" ? 4 : 0);
        PriorityBarVisibility = panel == "prioritybar" ? Visibility.Visible : Visibility.Collapsed;
        var bars = notes.PriorityBars is { Count: 3 } ? notes.PriorityBars : new List<double> { 8, 14, 20 };
        PriorityBar1 = bars[0]; PriorityBar2 = bars[1]; PriorityBar3 = bars[2];
    }

    /// <summary>勾选框「环」形态：角半径 = 边长一半。</summary>
    bool _checkRing;
    public bool CheckBoxRing { get => _checkRing; private set => Set(ref _checkRing, value, nameof(CheckBoxRing)); }
    public CornerRadius CheckBoxRingCorner => new(CheckBoxSize / 2.0);

    void CheckBoxCornerRadius(CalendarStyleCheckbox cb)
    {
        var ring = string.Equals((cb.Kind ?? "square").Trim(), "ring", StringComparison.OrdinalIgnoreCase);
        CheckBoxRing = ring;
        if (ring) { CheckBoxRadius = cb.Size / 2.0; Raise(nameof(CheckBoxRingCorner)); }
    }

    /// <summary>选中「四角 L 刻」：单条 StreamGeometry，避免每格 4 个元素。</summary>
    internal static Geometry BuildCorners(double cellW, double cellH, double size, double arm, double thickness)
    {
        size = Math.Max(6, Math.Min(size, Math.Min(cellW, cellH)));
        var cx = cellW / 2.0;
        var cy = cellH / 2.0;
        var h = size / 2.0;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            foreach (var (sx, sy) in new[] { (-1, -1), (1, -1), (-1, 1), (1, 1) })
            {
                var x = cx + sx * h;
                var y = cy + sy * h;
                ctx.BeginFigure(new Point(x, y), false, false);
                ctx.LineTo(new Point(x - sx * arm, y), true, false);
                ctx.BeginFigure(new Point(x, y), false, false);
                ctx.LineTo(new Point(x, y - sy * arm), true, false);
            }
        }
        geo.Freeze();
        return geo;
    }

    /// <summary>备注标记几何（格内坐标）：tickAbove / dotBelow / dotAbove。</summary>
    internal static Geometry? BuildNoteMark(string kind, double cellW, double cellH, double length,
        double size, double thickness, double offset)
    {
        var cx = cellW / 2.0;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            if (kind == "tickabove")
            {
                var y = Math.Max(1.5, (cellH - 24) / 2.0 + 2);
                var half = Math.Max(1.0, length / 2.0);
                var th = Math.Max(0.8, thickness);
                ctx.BeginFigure(new Point(cx - half, y), true, true);
                ctx.LineTo(new Point(cx + half, y), true, false);
                ctx.LineTo(new Point(cx + half, y + th), true, false);
                ctx.LineTo(new Point(cx - half, y + th), true, false);
            }
            else if (kind is "dotbelow" or "dotabove")
            {
                var r = Math.Max(0.6, size / 2.0);
                var y = kind == "dotbelow"
                    ? Math.Min(cellH - r - 2, (cellH + 24) / 2.0 + offset / 6.0)
                    : Math.Max(r + 2, (cellH - 24) / 2.0 + 2);
                ctx.BeginFigure(new Point(cx, y - r), true, true);
                ctx.ArcTo(new Point(cx, y + r), new Size(r, r), 0, true,
                    SweepDirection.Clockwise, true, false);
                ctx.ArcTo(new Point(cx, y - r), new Size(r, r), 0, true,
                    SweepDirection.Clockwise, true, false);
            }
            else return null;
        }
        geo.Freeze();
        return geo;
    }
}

/// <summary>日历样式 → 窗口的落地：备注面板装饰 + overlay（行线 / 蚀刻 / 节拍条 / 月进度）。</summary>
public static class CalendarStyleVisual
{
    /// <summary>overlay 重画：结构线 + 三套状态标记，全部按日期区实际像素算。</summary>
    public static void BuildOverlay(Canvas canvas, CalendarStyleSpec? spec,
        double contentW, double gridLeft, double gridTop, double gridW, double gridH,
        double breathTop, double breathHeight, double headerTop, double headerHeight,
        int monthDays, int todayDay, bool todayInMonth, IReadOnlyList<int> notesPerDay,
        int progressDay, int progressDays,
        int todayRow, int todayCol, int selRow, int selCol, int[] notePriorityByIndex)
    {
        canvas.Children.Clear();
        if (spec == null || contentW <= 1 || gridW <= 1) return;

        var cellW = gridW / 7.0;
        var cellH = gridH / 6.0;
        var accent = Freeze(Color.FromRgb(0x4C, 0xC9, 0xF0));
        var ink = Freeze(Color.FromRgb(0xF2, 0xF7, 0xFF));

        Brush InkBrush(double alpha) => Alpha(ink, alpha);
        Brush AccentBrush(double alpha) => Alpha(accent, alpha);

        // ── 标题行横规（01）──
        var rule = spec.Header?.Rule;
        if (rule is { Thickness: > 0 })
        {
            var y = headerTop + headerHeight + 1;
            canvas.Children.Add(MakeLine(gridLeft, y, gridLeft + gridW, y,
                InkBrush(rule.Alpha), rule.Thickness));
        }

        // ── 月进度规（02）──
        var progress = spec.Header?.Progress;
        if (progress != null)
        {
            var y = breathTop + breathHeight / 2.0;
            canvas.Children.Add(MakeLine(gridLeft, y, gridLeft + gridW, y,
                InkBrush(progress.TrackAlpha), 1));
            var ratio = progressDays > 0 ? Math.Clamp((double)progressDay / progressDays, 0, 1) : 0;
            var x = gridLeft + gridW * ratio;
            canvas.Children.Add(MakeLine(gridLeft, y, x, y, AccentBrush(1), progress.Thickness));
            if (progress.EndTick is { Height: > 0 })
            {
                canvas.Children.Add(MakeLine(x, y - progress.EndTick.Height / 2,
                    x, y + progress.EndTick.Height / 2, AccentBrush(1),
                    Math.Max(0.6, progress.EndTick.Width)));
            }
            if (progress.Readout != null)
            {
                var tb = new TextBlock
                {
                    Text = string.Format(CultureInfo.InvariantCulture, "{0}/{1}",
                        progressDay, progressDays),
                    FontSize = progress.Readout.Size,
                    Foreground = InkBrush(progress.Readout.Alpha),
                    IsHitTestVisible = false,
                };
                if (progress.Readout.Mono) tb.FontFamily = MonoFamily();
                Canvas.SetLeft(tb, Math.Max(gridLeft, gridLeft + gridW - 46));
                Canvas.SetTop(tb, Math.Max(0, y - progress.Readout.Size - 3));
                canvas.Children.Add(tb);
            }
        }

        // ── 横向行线（01）──
        var rows = spec.Grid?.RowRules;
        if (rows is { Count: > 0 })
        {
            for (var i = 1; i <= rows.Count && i < 6; i++)
            {
                var y = gridTop + gridH * i / 6.0;
                canvas.Children.Add(MakeLine(gridLeft, y, gridLeft + gridW, y,
                    InkBrush(rows.Alpha), rows.Thickness));
            }
        }

        // ── 竖向蚀刻（02）──
        var etch = spec.Grid?.ColumnEtch;
        if (etch is { Count: > 0 })
        {
            for (var i = 1; i <= etch.Count && i < 7; i++)
            {
                var x = gridLeft + gridW * i / 7.0;
                canvas.Children.Add(MakeLine(x, gridTop, x, gridTop + gridH,
                    InkBrush(etch.Alpha), etch.Thickness));
            }
        }

        // ── 月内节拍条（04）──
        var beat = spec.Grid?.BeatStrip;
        if (beat is { Count: >= 25 })
        {
            var n = Math.Min(31, Math.Max(25, monthDays));
            var step = gridW / (double)n;
            var baseline = breathTop + breathHeight - 2;
            var h = beat.Heights ?? new CalendarStyleBeatHeights();
            for (var i = 0; i < n; i++)
            {
                var day = i + 1;
                if (day > monthDays) break;
                var cx = gridLeft + (i + 0.5) * step;
                var notes = notesPerDay != null && day <= notesPerDay.Count ? notesPerDay[day - 1] : 0;
                var isToday = todayInMonth && day == todayDay;
                var height = h.Normal;
                if (notes > 0) height = notes >= 3 ? h.High : notes == 2 ? h.Mid : h.Low;
                if (isToday) height = h.Today;
                var brush = isToday ? AccentBrush(1.0)
                    : notes > 0 ? AccentBrush(0.45 + 0.18 * Math.Min(notes, 3))
                    : InkBrush(0.34);
                var tick = new Rectangle
                {
                    Width = Math.Max(0.9, beat.TickWidth),
                    Height = Math.Max(1, height),
                    Fill = brush,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(tick, cx - tick.Width / 2);
                Canvas.SetTop(tick, baseline - height);
                canvas.Children.Add(tick);
                if (isToday && beat.TodaySignal != null)
                {
                    var dot = new Ellipse
                    {
                        Width = beat.TodaySignal.Size,
                        Height = beat.TodaySignal.Size,
                        Fill = Freeze(Color.FromRgb(0xFF, 0x6B, 0x6B)),
                        IsHitTestVisible = false,
                    };
                    Canvas.SetLeft(dot, cx - dot.Width / 2);
                    Canvas.SetTop(dot, baseline - height - dot.Height
                        + beat.TodaySignal.OffsetY + dot.Height / 2);
                    canvas.Children.Add(dot);
                }
            }
        }

        // ── 今日标记 ──
        var today = spec.Today ?? new CalendarStyleToday();
        var tk = (today.Kind ?? "none").Trim().ToLowerInvariant();
        var todayVisible = todayInMonth && todayRow >= 0 && todayRow < 6 && todayCol >= 0 && todayCol < 7;
        if (todayVisible)
        {
            var cx = gridLeft + (todayCol + 0.5) * cellW;
            var cy = gridTop + (todayRow + 0.5) * cellH;
            if (tk == "underline" && today.Width > 0 && today.Height > 0)
            {
                var r = new Rectangle
                {
                    Width = today.Width, Height = today.Height,
                    RadiusX = today.Radius, RadiusY = today.Radius,
                    Fill = AccentBrush(1), IsHitTestVisible = false,
                };
                Canvas.SetLeft(r, cx - today.Width / 2);
                Canvas.SetTop(r, cy + today.OffsetY / 2.0 - today.Height / 2.0);
                canvas.Children.Add(r);
            }
            else if (tk == "ring" && today.Size > 0)
            {
                var ring = new Ellipse
                {
                    Width = today.Size, Height = today.Size,
                    Stroke = AccentBrush(0.9),
                    StrokeThickness = Math.Max(0.6, today.Thickness),
                    Fill = Brushes.Transparent,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(ring, cx - today.Size / 2);
                Canvas.SetTop(ring, cy - today.Size / 2);
                canvas.Children.Add(ring);
            }
        }

        // ── 选中标记 ──
        var sel = spec.Selection ?? new CalendarStyleSelection();
        var sk = (sel.Kind ?? "none").Trim().ToLowerInvariant();
        if (selRow >= 0 && selRow < 6 && selCol >= 0 && selCol < 7 && sk != "none")
        {
            var cx = gridLeft + (selCol + 0.5) * cellW;
            var cy = gridTop + (selRow + 0.5) * cellH;
            if (sk == "box" && sel.Size > 0)
            {
                var box = new Rectangle
                {
                    Width = sel.Size, Height = sel.Size,
                    RadiusX = sel.Radius, RadiusY = sel.Radius,
                    Stroke = AccentBrush(0.85),
                    StrokeThickness = Math.Max(0.6, sel.Thickness),
                    Fill = Brushes.Transparent,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(box, cx - sel.Size / 2);
                Canvas.SetTop(box, cy - sel.Size / 2);
                canvas.Children.Add(box);
            }
            else if (sk == "corners" && sel.Size > 0)
            {
                var path = new Path
                {
                    Data = CalendarStyleState.BuildCorners(cellW, cellH, sel.Size, sel.CornerArm, sel.Thickness),
                    Stroke = AccentBrush(0.9),
                    StrokeThickness = Math.Max(0.6, sel.Thickness),
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(path, gridLeft + selCol * cellW);
                Canvas.SetTop(path, gridTop + selRow * cellH);
                canvas.Children.Add(path);
            }
        }

        // ── 备注标记（全格）──
        var mark = spec.NoteMark ?? new CalendarStyleNoteMark();
        var mk = (mark.Kind ?? "none").Trim().ToLowerInvariant();
        if (mk != "none" && notePriorityByIndex != null)
        {
            var alphas = mark.Alpha is { Count: 3 } ? mark.Alpha : new List<double> { .45, .70, 1 };
            var lengths = mark.Lengths is { Count: 3 } ? mark.Lengths : new List<double> { 4, 7, 10 };
            var sizes = mark.Sizes is { Count: 3 } ? mark.Sizes : new List<double> { 2.8, 3.8, 4.8 };
            for (var i = 0; i < notePriorityByIndex.Length && i < 42; i++)
            {
                var priority = notePriorityByIndex[i];
                if (priority <= 0) continue;
                var col = i % 7;
                var row = i / 7;
                var idx = Math.Clamp(priority - 1, 0, 2);
                var geometry = CalendarStyleState.BuildNoteMark(mk, cellW, cellH, lengths[idx], sizes[idx],
                    mark.Thickness, mark.Offset);
                if (geometry == null) continue;
                var path = new Path
                {
                    Data = geometry,
                    Fill = AccentBrush(alphas[idx]),
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(path, gridLeft + col * cellW);
                Canvas.SetTop(path, gridTop + row * cellH);
                canvas.Children.Add(path);
            }
        }
    }

    /// <summary>备注面板三态（topRule / strokeBox / priorityBar）。</summary>
    public static void ApplyNotesPanel(Border? panel, CalendarStyleSpec? spec)
    {
        if (panel == null) return;
        if (spec == null)
        {
            panel.ClearValue(Border.BackgroundProperty);
            panel.ClearValue(Border.BorderBrushProperty);
            panel.BorderThickness = new Thickness(0);
            panel.CornerRadius = new CornerRadius(6);
            panel.Padding = new Thickness(6);
            return;
        }
        var kind = (spec.Notes?.Panel ?? "topRule").Trim().ToLowerInvariant();
        panel.Background = Brushes.Transparent;
        panel.BorderBrush = new SolidColorBrush(Color.FromArgb(0x1A, 0xF2, 0xF7, 0xFF));
        if (kind == "strokebox")
        {
            panel.BorderThickness = new Thickness(1);
            panel.CornerRadius = new CornerRadius(4);
            panel.Padding = new Thickness(8, 6, 8, 6);
            panel.BorderBrush = new SolidColorBrush(Color.FromArgb(0x26, 0xF2, 0xF7, 0xFF));
        }
        else
        {
            panel.BorderThickness = new Thickness(0, 1, 0, 0);
            panel.CornerRadius = new CornerRadius(0);
            panel.Padding = new Thickness(6, 6, 6, 4);
        }
    }

    static Line MakeLine(double x1, double y1, double x2, double y2, Brush brush, double thickness)
        => new()
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Stroke = brush,
            StrokeThickness = Math.Max(0.4, thickness),
            SnapsToDevicePixels = true,
            IsHitTestVisible = false,
        };

    static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    static Brush Alpha(Brush source, double alpha)
    {
        if (source is not SolidColorBrush solid) return source;
        var brush = new SolidColorBrush(Color.FromArgb(
            (byte)Math.Clamp(alpha * 255, 0, 255), solid.Color.R, solid.Color.G, solid.Color.B));
        brush.Freeze();
        return brush;
    }

    static FontFamily? MonoFamily()
        => new("Cascadia Mono, Consolas, Microsoft YaHei UI");
}
