using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using DesktopZones.Helpers;

namespace DesktopZones.Models;

/// <summary>
/// 外观包里的一个「日历样式」（纯数据，不执行代码）。
/// 宿主只认识下面这些字段：结构层（行线 / 蚀刻 / 节拍条 / 月进度）、状态标记
/// （今日 / 选中 / 备注）、字阶、备注面板形态。颜色一律 <c>auto</c>（跟随现有
/// TextColor / TodayColor / Accent），不开放自定义色。
/// </summary>
public sealed class CalendarStyleSpec
{
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public LocalizedText Name { get; set; } = new();
    public string? Note { get; set; }

    public CalendarStyleTypography Typography { get; set; } = new();
    public CalendarStyleHeader Header { get; set; } = new();
    public CalendarStyleGrid Grid { get; set; } = new();
    public CalendarStyleToday Today { get; set; } = new();
    public CalendarStyleSelection Selection { get; set; } = new();
    public CalendarStyleNoteMark NoteMark { get; set; } = new();
    public CalendarStyleNotes Notes { get; set; } = new();

    /// <summary>保留字段：v1 只接受 <c>auto</c>（跟随现有颜色设置）。</summary>
    public Dictionary<string, string>? Tokens { get; set; }

    /// <summary>可读性下限：宿主在样式激活 + 液态玻璃开启时把渲染填充 alpha 钳到至少 minFillAlpha。</summary>
    public CalendarStyleContrast Contrast { get; set; } = new();
}

public sealed class CalendarStyleContrast
{
    /// <summary>0.5–1；默认 0.86（约 0xDB），低于此值时浅色壁纸上的 Ink 对比不足。</summary>
    public double MinFillAlpha { get; set; } = 0.86;
}

public sealed class CalendarStyleFont
{
    public double Size { get; set; } = 12;
    /// <summary>300 / 400 / 500 / 600 / 700。</summary>
    public int Weight { get; set; } = 400;
    public bool Mono { get; set; }
    /// <summary>0–1，乘现有字色。</summary>
    public double Alpha { get; set; } = 1;
}

public sealed class CalendarStyleTypography
{
    public CalendarStyleFont Month { get; set; } = new() { Size = 14, Weight = 600 };
    public CalendarStyleFont Weekday { get; set; } = new() { Size = 10, Alpha = 1 };
    public CalendarStyleFont Date { get; set; } = new() { Size = 12, Alpha = 1 };
    public double DateOutOfMonthAlpha { get; set; } = 0.25;
    public CalendarStyleFont NoteTitle { get; set; } = new() { Size = 11 };
    public CalendarStyleFont NoteRow { get; set; } = new() { Size = 11 };
}

public sealed class CalendarStyleRule
{
    public double Thickness { get; set; } = 1;
    public double Alpha { get; set; } = 0.1;
}

public sealed class CalendarStyleProgressEndTick
{
    public double Width { get; set; } = 1;
    public double Height { get; set; } = 6;
}

public sealed class CalendarStyleProgressReadout
{
    public double Size { get; set; } = 9;
    public bool Mono { get; set; } = true;
    public double Alpha { get; set; } = 0.45;
}

public sealed class CalendarStyleProgress
{
    public double Thickness { get; set; } = 1.5;
    public double TrackAlpha { get; set; } = 0.1;
    public CalendarStyleProgressEndTick EndTick { get; set; } = new();
    public CalendarStyleProgressReadout Readout { get; set; } = new();
}

public sealed class CalendarStyleHeader
{
    public CalendarStyleRule? Rule { get; set; } = new();
    public CalendarStyleProgress? Progress { get; set; }
}

public sealed class CalendarStyleRowRules
{
    public int Count { get; set; } = 5;
    public double Thickness { get; set; } = 1;
    public double Alpha { get; set; } = 0.1;
}

public sealed class CalendarStyleColumnEtch
{
    public int Count { get; set; } = 6;
    public double Thickness { get; set; } = 0.5;
    public double Alpha { get; set; } = 0.12;
}

public sealed class CalendarStyleBeatHeights
{
    public double Normal { get; set; } = 5;
    public double Low { get; set; } = 10;
    public double Mid { get; set; } = 12;
    public double High { get; set; } = 14;
    public double Today { get; set; } = 14;
}

public sealed class CalendarStyleBeatSignal
{
    public double Size { get; set; } = 3;
    public double OffsetY { get; set; } = -6;
}

public sealed class CalendarStyleBeatStrip
{
    public int Count { get; set; } = 30;
    public double BaselineAlpha { get; set; } = 0.07;
    public double TickWidth { get; set; } = 1.5;
    public CalendarStyleBeatHeights Heights { get; set; } = new();
    public CalendarStyleBeatSignal? TodaySignal { get; set; } = new();
}

public sealed class CalendarStyleGrid
{
    public CalendarStyleRowRules? RowRules { get; set; }
    public CalendarStyleColumnEtch? ColumnEtch { get; set; }
    public CalendarStyleBeatStrip? BeatStrip { get; set; }
}

/// <summary>today.kind：underline（短线）/ ring（环）/ none。</summary>
public sealed class CalendarStyleToday
{
    public string Kind { get; set; } = "none";
    public double Width { get; set; } = 14;
    public double Height { get; set; } = 2;
    public double Radius { get; set; }
    public double OffsetY { get; set; } = 12;
    public double Thickness { get; set; } = 1.5;
    public double Size { get; set; } = 22;
    public double Alpha { get; set; }
}

/// <summary>selection.kind：box（方框）/ corners（四角刻）/ none。</summary>
public sealed class CalendarStyleSelection
{
    public string Kind { get; set; } = "none";
    public double Size { get; set; } = 28;
    public double Radius { get; set; } = 2;
    public double Thickness { get; set; } = 1;
    public double CornerArm { get; set; } = 5.2;
}

/// <summary>noteMark.kind：tickAbove / dotBelow / dotAbove / none。</summary>
public sealed class CalendarStyleNoteMark
{
    public string Kind { get; set; } = "none";
    public double Thickness { get; set; } = 1.4;
    public List<double> Lengths { get; set; } = new() { 4, 7, 10 };
    public List<double> Sizes { get; set; } = new() { 2.8, 3.8, 4.8 };
    public double Offset { get; set; } = 14;
    public List<double> Alpha { get; set; } = new() { 0.45, 0.70, 1.0 };
}

public sealed class CalendarStyleCheckbox
{
    public string Kind { get; set; } = "square";
    public double Size { get; set; } = 11;
    public double Radius { get; set; } = 2;
    public double Thickness { get; set; } = 1;
}

public sealed class CalendarStyleNotes
{
    /// <summary>topRule / strokeBox / priorityBar。</summary>
    public string Panel { get; set; } = "topRule";
    public double RowHeight { get; set; } = 26;
    public CalendarStyleCheckbox Checkbox { get; set; } = new();
    public List<double> PriorityBars { get; set; } = new() { 8, 14, 20 };
}

/// <summary>日历样式 JSON 的加载与严格校验（安装时与 UI 预览共用）。</summary>
public static class CalendarStyleSpecValidator
{
    public const long MaxFileBytes = 64 * 1024;
    public const int MaxItems = 3;

    static readonly Regex StyleIdRe = new("^[a-z0-9][a-z0-9.-]{1,31}$", RegexOptions.Compiled);

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    static readonly HashSet<string> TodayKinds = new(StringComparer.OrdinalIgnoreCase)
        { "underline", "ring", "none" };
    static readonly HashSet<string> SelectionKinds = new(StringComparer.OrdinalIgnoreCase)
        { "box", "corners", "none" };
    static readonly HashSet<string> NoteKinds = new(StringComparer.OrdinalIgnoreCase)
        { "tickabove", "dotbelow", "dotabove", "none" };
    static readonly HashSet<string> PanelKinds = new(StringComparer.OrdinalIgnoreCase)
        { "toprule", "strokebox", "prioritybar" };
    static readonly HashSet<string> CheckboxKinds = new(StringComparer.OrdinalIgnoreCase)
        { "square", "ring" };

    /// <summary>纯数据护栏：不出现脚本 / XAML / SVG / URL 字符串。</summary>
    static readonly string[] ForbiddenMarkers =
        { "<script", "javascript:", "http://", "https://", "&lt;script", "<svg", "<xaml" };

    public static bool TryLoad(string path, out CalendarStyleSpec? spec, out string? error)
    {
        spec = null;
        error = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { error = "style file is missing"; return false; }
            if (info.Length > MaxFileBytes)
            {
                error = $"style file is larger than {MaxFileBytes / 1024} KB";
                return false;
            }
            var text = File.ReadAllText(path);
            if (ContainsForbidden(text)) { error = "style JSON contains executable or markup content"; return false; }
            spec = JsonSerializer.Deserialize<CalendarStyleSpec>(text, JsonOptions);
            if (spec == null) { error = "style JSON is empty"; return false; }
            var errors = Validate(spec);
            if (errors.Count > 0)
            {
                error = string.Join("; ", errors.Take(6));
                spec = null;
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            spec = null;
            return false;
        }
    }

    static bool ContainsForbidden(string text)
    {
        var lower = text.ToLowerInvariant();
        return ForbiddenMarkers.Any(lower.Contains);
    }

    public static List<string> Validate(CalendarStyleSpec? spec)
    {
        var errors = new List<string>();
        if (spec == null) { errors.Add("style JSON is empty"); return errors; }
        if (spec.SchemaVersion != 1) errors.Add("schemaVersion must be 1");
        if (!IsValidStyleId(spec.Id)) errors.Add($"id is invalid: '{spec.Id}'");
        if (spec.Name == null || !spec.Name.HasAny) errors.Add("name.zh/en is required");

        var typo = spec.Typography ?? new CalendarStyleTypography();
        ValidateFont(typo.Month, "typography.month", errors, 6, 24);
        ValidateFont(typo.Weekday, "typography.weekday", errors, 6, 24);
        ValidateFont(typo.Date, "typography.date", errors, 6, 24);
        ValidateFont(typo.NoteTitle, "typography.noteTitle", errors, 6, 24);
        ValidateFont(typo.NoteRow, "typography.noteRow", errors, 6, 24);
        if (!InRange(typo.DateOutOfMonthAlpha, 0, 1)) errors.Add("typography.dateOutOfMonthAlpha must be 0..1");

        var header = spec.Header ?? new CalendarStyleHeader();
        if (header.Rule != null)
        {
            if (!InRange(header.Rule.Thickness, 0.1, 6)) errors.Add("header.rule.thickness must be 0.1..6");
            if (!InRange(header.Rule.Alpha, 0, 1)) errors.Add("header.rule.alpha must be 0..1");
        }
        if (header.Progress != null)
        {
            var p = header.Progress;
            if (!InRange(p.Thickness, 0.2, 6)) errors.Add("header.progress.thickness must be 0.2..6");
            if (!InRange(p.TrackAlpha, 0, 1)) errors.Add("header.progress.trackAlpha must be 0..1");
            if (p.EndTick != null)
            {
                if (!InRange(p.EndTick.Width, 0, 12)) errors.Add("header.progress.endTick.width must be 0..12");
                if (!InRange(p.EndTick.Height, 0, 24)) errors.Add("header.progress.endTick.height must be 0..24");
            }
            if (p.Readout != null)
            {
                if (!InRange(p.Readout.Size, 6, 24)) errors.Add("header.progress.readout.size must be 6..24");
                if (!InRange(p.Readout.Alpha, 0, 1)) errors.Add("header.progress.readout.alpha must be 0..1");
            }
        }

        var grid = spec.Grid ?? new CalendarStyleGrid();
        if (grid.RowRules != null)
        {
            if (grid.RowRules.Count is < 0 or > 6) errors.Add("grid.rowRules.count must be 0..6");
            if (!InRange(grid.RowRules.Thickness, 0.1, 6)) errors.Add("grid.rowRules.thickness must be 0.1..6");
            if (!InRange(grid.RowRules.Alpha, 0, 1)) errors.Add("grid.rowRules.alpha must be 0..1");
        }
        if (grid.ColumnEtch != null)
        {
            if (grid.ColumnEtch.Count is < 0 or > 7) errors.Add("grid.columnEtch.count must be 0..7");
            if (!InRange(grid.ColumnEtch.Thickness, 0.1, 6)) errors.Add("grid.columnEtch.thickness must be 0.1..6");
            if (!InRange(grid.ColumnEtch.Alpha, 0, 1)) errors.Add("grid.columnEtch.alpha must be 0..1");
        }
        if (grid.BeatStrip != null)
        {
            var b = grid.BeatStrip;
            if (b.Count is < 25 or > 31) errors.Add("grid.beatStrip.count must be 25..31");
            if (!InRange(b.TickWidth, 0.2, 8)) errors.Add("grid.beatStrip.tickWidth must be 0.2..8");
            if (!InRange(b.BaselineAlpha, 0, 1)) errors.Add("grid.beatStrip.baselineAlpha must be 0..1");
            var h = b.Heights ?? new CalendarStyleBeatHeights();
            foreach (var (name, v) in new[]
                     {
                         ("normal", h.Normal), ("low", h.Low), ("mid", h.Mid),
                         ("high", h.High), ("today", h.Today)
                     })
                if (!InRange(v, 0, 24)) errors.Add($"grid.beatStrip.heights.{name} must be 0..24");
            if (b.TodaySignal != null)
            {
                if (!InRange(b.TodaySignal.Size, 0, 12)) errors.Add("grid.beatStrip.todaySignal.size must be 0..12");
                if (!InRange(b.TodaySignal.OffsetY, -24, 24)) errors.Add("grid.beatStrip.todaySignal.offsetY must be -24..24");
            }
        }

        var today = spec.Today ?? new CalendarStyleToday();
        if (!TodayKinds.Contains((today.Kind ?? "").Trim())) errors.Add("today.kind must be underline/ring/none");
        if (!InRange(today.Width, 0, 64)) errors.Add("today.width must be 0..64");
        if (!InRange(today.Height, 0, 64)) errors.Add("today.height must be 0..64");
        if (!InRange(today.Radius, 0, 32)) errors.Add("today.radius must be 0..32");
        if (!InRange(today.OffsetY, -32, 32)) errors.Add("today.offsetY must be -32..32");
        if (!InRange(today.Thickness, 0, 8)) errors.Add("today.thickness must be 0..8");
        if (!InRange(today.Size, 0, 40)) errors.Add("today.size must be 0..40");
        if (!InRange(today.Alpha, 0, 1)) errors.Add("today.alpha must be 0..1");

        var sel = spec.Selection ?? new CalendarStyleSelection();
        if (!SelectionKinds.Contains((sel.Kind ?? "").Trim())) errors.Add("selection.kind must be box/corners/none");
        if (!InRange(sel.Size, 0, 64)) errors.Add("selection.size must be 0..64");
        if (!InRange(sel.Radius, 0, 32)) errors.Add("selection.radius must be 0..32");
        if (!InRange(sel.Thickness, 0, 8)) errors.Add("selection.thickness must be 0..8");
        if (!InRange(sel.CornerArm, 0, 24)) errors.Add("selection.cornerArm must be 0..24");

        var mark = spec.NoteMark ?? new CalendarStyleNoteMark();
        if (!NoteKinds.Contains((mark.Kind ?? "").Trim()))
            errors.Add("noteMark.kind must be tickAbove/dotBelow/dotAbove/none");
        if (!IsTriple(mark.Lengths, 0, 40)) errors.Add("noteMark.lengths must have exactly 3 values (0..40)");
        if (!IsTriple(mark.Sizes, 0, 24)) errors.Add("noteMark.sizes must have exactly 3 values (0..24)");
        if (!IsTriple(mark.Alpha, 0, 1)) errors.Add("noteMark.alpha must have exactly 3 values (0..1)");
        if (!InRange(mark.Thickness, 0, 8)) errors.Add("noteMark.thickness must be 0..8");
        if (!InRange(mark.Offset, 0, 40)) errors.Add("noteMark.offset must be 0..40");

        var notes = spec.Notes ?? new CalendarStyleNotes();
        if (!PanelKinds.Contains((notes.Panel ?? "").Trim()))
            errors.Add("notes.panel must be topRule/strokeBox/priorityBar");
        if (!InRange(notes.RowHeight, 18, 40)) errors.Add("notes.rowHeight must be 18..40");
        if (!IsTriple(notes.PriorityBars, 0, 40))
            errors.Add("notes.priorityBars must have exactly 3 values (0..40)");
        var cb = notes.Checkbox ?? new CalendarStyleCheckbox();
        if (!CheckboxKinds.Contains((cb.Kind ?? "").Trim())) errors.Add("notes.checkbox.kind must be square/ring");
        if (!InRange(cb.Size, 6, 24)) errors.Add("notes.checkbox.size must be 6..24");
        if (!InRange(cb.Radius, 0, 12)) errors.Add("notes.checkbox.radius must be 0..12");
        if (!InRange(cb.Thickness, 0, 4)) errors.Add("notes.checkbox.thickness must be 0..4");

        if (spec.Contrast == null) errors.Add("contrast is required");
        else if (!InRange(spec.Contrast.MinFillAlpha, 0.5, 1))
            errors.Add("contrast.minFillAlpha must be 0.5..1");

        if (spec.Tokens != null)        {
            if (spec.Tokens.Count > 12) errors.Add("tokens may contain at most 12 entries");
            foreach (var pair in spec.Tokens)
                if (!string.Equals(pair.Value, "auto", StringComparison.OrdinalIgnoreCase))
                    errors.Add($"tokens.{pair.Key}: only 'auto' is supported in v1");
        }
        return errors;
    }

    static void ValidateFont(CalendarStyleFont? font, string path, List<string> errors,
        double min, double max)
    {
        if (font == null) { errors.Add($"{path} is required"); return; }
        if (!InRange(font.Size, min, max)) errors.Add($"{path}.size must be {min}..{max}");
        if (font.Weight is not (300 or 400 or 500 or 600 or 700))
            errors.Add($"{path}.weight must be 300/400/500/600/700");
        if (!InRange(font.Alpha, 0, 1)) errors.Add($"{path}.alpha must be 0..1");
    }

    static bool IsTriple(List<double>? values, double min, double max)
        => values is { Count: 3 } && values.All(v => InRange(v, min, max));

    static bool InRange(double value, double min, double max)
        => !double.IsNaN(value) && !double.IsInfinity(value) && value >= min && value <= max;

    public static bool IsValidStyleId(string? id)
        => !string.IsNullOrWhiteSpace(id) && StyleIdRe.IsMatch(id);
}
