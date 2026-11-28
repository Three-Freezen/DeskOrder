using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;

namespace DesktopZones.Models;

/// <summary>
/// 外观包里的一个「像素律动样式」（纯数据，不执行代码）。
///
/// 与 <see cref="ClockFaceSpec"/> 同一套思路：**算法在宿主、参数在包里**。
/// 包里只能从 5 种内置栅格风格里选一种再调参数，不能塞自己的绘制逻辑 ——
/// 这样渲染质量、性能与像素对齐都由宿主兜住，作者只需要对颜色和节奏负责。
///
/// 坐标系不写死：样式只声明格子大小与间隙，列数/行数由宿主按条区实际尺寸算，
/// 所以 380×190 默认尺寸和用户拉大拉小都成立。
/// </summary>
public sealed class PixelVisualizerSpec
{
    public int SchemaVersion { get; set; } = 1;

    /// <summary>栅格风格：led / block / dither / binary / vfd（见 <see cref="PixelVisualizerStyles"/>）。</summary>
    public string Style { get; set; } = "led";

    public PixelGridSpec Grid { get; set; } = new();
    public PixelPaletteSpec Palette { get; set; } = new();
    public PixelQuantSpec Quant { get; set; } = new();
    public PixelMotionSpec Motion { get; set; } = new();
    public PixelReflectSpec Reflect { get; set; } = new();

    /// <summary>block：顶面 / 侧面的两笔立体。</summary>
    public PixelBevelSpec? Bevel { get; set; }

    /// <summary>dither：行缝与顶线。</summary>
    public PixelDitherSpec? Dither { get; set; }

    /// <summary>vfd：逐段辉光。</summary>
    public PixelGlowSpec? Glow { get; set; }

    /// <summary>vfd：窗口框。</summary>
    public PixelFrameSpec? Frame { get; set; }

    /// <summary>vfd：贯穿刻度线（0..1 的比例）。</summary>
    public List<double>? Ticks { get; set; }

    /// <summary>可选的外壳像素化（分割线 / 图标 / 曲名下划线）。</summary>
    public PixelChromeSpec? Chrome { get; set; }
}

public sealed class PixelGridSpec
{
    /// <summary>单元格边长（DIP），2–24。列数由它和 gapX 反推。</summary>
    public double Cell { get; set; } = 6;

    /// <summary>纵向单元格高度；0 / 缺省 = 与 <see cref="Cell"/> 相同。给 VFD 这类横宽纵扁的样式用。</summary>
    public double CellY { get; set; }

    public double GapX { get; set; } = 2;
    public double GapY { get; set; } = 2;
}

public sealed class PixelPaletteSpec
{
    /// <summary>column = 沿 X 给每根条取色；height = 沿高度分档（抖动样式的 4 色必须用这条）。</summary>
    public string Axis { get; set; } = "column";

    /// <summary>1–6 个 #RRGGBB / #AARRGGBB。</summary>
    public List<string> Ramp { get; set; } = new();

    /// <summary>峰值保持点 / 顶端烧白的混色目标。</summary>
    public string? Peak { get; set; }

    /// <summary>未点亮格颜色；null = 不画幽灵格。</summary>
    public string? Unlit { get; set; }

    /// <summary>未点亮格的不透明度 0–0.3。</summary>
    public double UnlitOpacity { get; set; }
}

public sealed class PixelQuantSpec
{
    /// <summary>0 = 按行数自动；或 2–32 的固定档位。</summary>
    public int Steps { get; set; }

    /// <summary>电平曲线（&gt;1 压低小电平，&lt;1 抬起来），0.4–2.5。</summary>
    public double Curve { get; set; } = 1.0;

    /// <summary>低于它的列直接判 0（静音不留碎点），0–0.1。</summary>
    public double Floor { get; set; } = 0.015;
}

public sealed class PixelMotionSpec
{
    /// <summary>每帧最多上升几格（1–8）。</summary>
    public int RiseCells { get; set; } = 2;

    /// <summary>每帧最多下降几格（1–8）。</summary>
    public int FallCells { get; set; } = 1;

    /// <summary>峰值保持时长（毫秒，0–2000）；0 = 不做峰值。</summary>
    public int PeakHoldMs { get; set; }

    /// <summary>顶端时间抖动频率（Hz，0–30）；0 = 关。</summary>
    public double FlickerHz { get; set; }
}

public sealed class PixelReflectSpec
{
    /// <summary>镜像格数（0–4）。</summary>
    public int Rows { get; set; } = 3;

    /// <summary>镜像透明度（0–0.6）。</summary>
    public double Opacity { get; set; } = 0.30;
}

public sealed class PixelBevelSpec
{
    public double TopPx { get; set; } = 2;
    public double TopMix { get; set; } = 0.38;
    public double SidePx { get; set; } = 2;
    public double SideOpacity { get; set; } = 0.15;
}

public sealed class PixelDitherSpec
{
    public double RowSeam { get; set; } = 0.16;
    public double TopLine { get; set; } = 0.75;
}

public sealed class PixelGlowSpec
{
    public double Px { get; set; } = 1;
    public double Opacity { get; set; } = 0.16;
}

public sealed class PixelFrameSpec
{
    public double Radius { get; set; } = 2;
    public double Opacity { get; set; } = 0.16;
}

public sealed class PixelChromeSpec
{
    /// <summary>solid / blocks（3 px 方块 + 2 px 断口）。</summary>
    public string Divider { get; set; } = "solid";

    /// <summary>native / pixel（宿主内置 7×7 像素字形）。</summary>
    public string Icons { get; set; } = "native";

    /// <summary>曲名下加一行点阵下划线，字号同时从 15 降到 13.5。</summary>
    public bool TrackUnderline { get; set; }

    public bool HasAny => string.Equals(Divider, "blocks", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(Icons, "pixel", StringComparison.OrdinalIgnoreCase)
                          || TrackUnderline;
}

/// <summary>5 种内置栅格风格的名字与默认参数。</summary>
public static class PixelVisualizerStyles
{
    public const string Led = "led";
    public const string Block = "block";
    public const string Dither = "dither";
    public const string Binary = "binary";
    public const string Vfd = "vfd";

    public static readonly string[] All = { Led, Block, Dither, Binary, Vfd };

    public static bool IsKnown(string? style) =>
        style != null && All.Contains(style.Trim().ToLowerInvariant(), StringComparer.Ordinal);
}

/// <summary>
/// <see cref="PixelVisualizerSpec"/> 的读取与严格校验。
/// 与时钟面盘一样：**一个样式不合法就让整个包拒装**，不做"跳过坏的、留下好的" ——
/// 半套外观比整包失败更难解释。
/// </summary>
public static class PixelVisualizerSpecValidator
{
    public const long MaxFileBytes = 128 * 1024;
    public const int MaxRampStops = 6;
    public const int MaxTicks = 16;

    static readonly Regex IdRe = new("^[a-z0-9][a-z0-9.-]{1,31}$", RegexOptions.Compiled);

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static bool IsValidVisualizerId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && IdRe.IsMatch(id);

    /// <summary>读文件 + 校验；文件过大 / JSON 坏 / 字段越界都返回 false 并给出原因。</summary>
    public static bool TryLoad(string path, out PixelVisualizerSpec? spec, out string? error)
    {
        spec = null;
        error = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "file does not exist";
                return false;
            }
            if (info.Length > MaxFileBytes)
            {
                error = $"file is larger than {MaxFileBytes / 1024} KB";
                return false;
            }
            var text = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<PixelVisualizerSpec>(text, JsonOptions);
            if (parsed == null)
            {
                error = "file is not a JSON object";
                return false;
            }
            var errors = Validate(parsed);
            if (errors.Count > 0)
            {
                error = string.Join("; ", errors.Take(4));
                return false;
            }
            spec = parsed;
            return true;
        }
        catch (Exception ex)
        {
            error = $"cannot read: {ex.Message}";
            return false;
        }
    }

    public static PixelVisualizerSpec? LoadOrDefault(string path)
        => TryLoad(path, out var spec, out _) ? spec : null;

    /// <summary>字段级校验；返回空列表 = 通过。</summary>
    public static List<string> Validate(PixelVisualizerSpec? spec)
    {
        var errors = new List<string>();
        if (spec == null)
        {
            errors.Add("spec is null");
            return errors;
        }
        if (spec.SchemaVersion != 1)
            errors.Add($"schemaVersion must be 1 (got {spec.SchemaVersion})");
        if (!PixelVisualizerStyles.IsKnown(spec.Style))
            errors.Add($"style must be one of led/block/dither/binary/vfd (got '{spec.Style}')");

        var grid = spec.Grid ??= new PixelGridSpec();
        if (grid.Cell is < 2 or > 24) errors.Add("grid.cell must be 2..24");
        if (grid.CellY != 0 && (grid.CellY < 1 || grid.CellY > 24)) errors.Add("grid.cellY must be 1..24");
        if (grid.GapX is < 0 or > 8) errors.Add("grid.gapX must be 0..8");
        if (grid.GapY is < 0 or > 8) errors.Add("grid.gapY must be 0..8");

        var palette = spec.Palette ??= new PixelPaletteSpec();
        if (!IsAxis(palette.Axis)) errors.Add("palette.axis must be column or height");
        palette.Ramp ??= new List<string>();
        if (palette.Ramp.Count is < 1 or > MaxRampStops)
            errors.Add($"palette.ramp must contain 1..{MaxRampStops} colors");
        foreach (var color in palette.Ramp)
            if (!IsColor(color)) errors.Add($"palette.ramp has an invalid color: '{color}'");
        if (!string.IsNullOrWhiteSpace(palette.Peak) && !IsColor(palette.Peak))
            errors.Add($"palette.peak is not a color: '{palette.Peak}'");
        if (!string.IsNullOrWhiteSpace(palette.Unlit) && !IsColor(palette.Unlit))
            errors.Add($"palette.unlit is not a color: '{palette.Unlit}'");
        if (palette.UnlitOpacity is < 0 or > 0.3) errors.Add("palette.unlitOpacity must be 0..0.3");

        var quant = spec.Quant ??= new PixelQuantSpec();
        if (quant.Steps != 0 && (quant.Steps < 2 || quant.Steps > 32)) errors.Add("quant.steps must be 0 or 2..32");
        if (quant.Curve is < 0.4 or > 2.5) errors.Add("quant.curve must be 0.4..2.5");
        if (quant.Floor is < 0 or > 0.1) errors.Add("quant.floor must be 0..0.1");

        var motion = spec.Motion ??= new PixelMotionSpec();
        if (motion.RiseCells is < 1 or > 8) errors.Add("motion.riseCells must be 1..8");
        if (motion.FallCells is < 1 or > 8) errors.Add("motion.fallCells must be 1..8");
        if (motion.PeakHoldMs is < 0 or > 2000) errors.Add("motion.peakHoldMs must be 0..2000");
        if (motion.FlickerHz is < 0 or > 30) errors.Add("motion.flickerHz must be 0..30");

        var reflect = spec.Reflect ??= new PixelReflectSpec();
        if (reflect.Rows is < 0 or > 4) errors.Add("reflect.rows must be 0..4");
        if (reflect.Opacity is < 0 or > 0.6) errors.Add("reflect.opacity must be 0..0.6");

        if (spec.Bevel is { } bevel)
        {
            if (bevel.TopPx is < 0 or > 6) errors.Add("bevel.topPx must be 0..6");
            if (bevel.TopMix is < 0 or > 1) errors.Add("bevel.topMix must be 0..1");
            if (bevel.SidePx is < 0 or > 6) errors.Add("bevel.sidePx must be 0..6");
            if (bevel.SideOpacity is < 0 or > 1) errors.Add("bevel.sideOpacity must be 0..1");
        }
        if (spec.Dither is { } dither)
        {
            if (dither.RowSeam is < 0 or > 0.5) errors.Add("dither.rowSeam must be 0..0.5");
            if (dither.TopLine is < 0 or > 1) errors.Add("dither.topLine must be 0..1");
        }
        if (spec.Glow is { } glow)
        {
            if (glow.Px is < 0 or > 3) errors.Add("glow.px must be 0..3");
            if (glow.Opacity is < 0 or > 0.4) errors.Add("glow.opacity must be 0..0.4");
        }
        if (spec.Frame is { } frame)
        {
            if (frame.Radius is < 0 or > 6) errors.Add("frame.radius must be 0..6");
            if (frame.Opacity is < 0 or > 0.5) errors.Add("frame.opacity must be 0..0.5");
        }
        if (spec.Ticks is { } ticks)
        {
            if (ticks.Count > MaxTicks) errors.Add($"ticks may contain at most {MaxTicks} entries");
            if (ticks.Any(t => t is < 0 or > 1)) errors.Add("ticks values must be 0..1");
            if (ticks.Zip(ticks.Skip(1), (a, b) => b <= a).Any(asc => asc))
                errors.Add("ticks must be strictly ascending");
        }
        if (spec.Chrome is { } chrome)
        {
            if (!IsOneOf(chrome.Divider, "solid", "blocks"))
                errors.Add("chrome.divider must be solid or blocks");
            if (!IsOneOf(chrome.Icons, "native", "pixel"))
                errors.Add("chrome.icons must be native or pixel");
        }
        if (spec.Style is { } style
            && style.Trim().ToLowerInvariant() == PixelVisualizerStyles.Dither
            && PaletteAxis(spec) != "height")
        {
            // 不是硬错误：column 轴下抖动样式也画得出来，只是会糊成一条色带 —— 提示改成错误更省事
            errors.Add("dither style requires palette.axis = height");
        }
        return errors;
    }

    public static string PaletteAxis(PixelVisualizerSpec spec)
        => (spec.Palette?.Axis ?? "column").Trim().ToLowerInvariant();

    static bool IsAxis(string? value) =>
        string.Equals(value, "column", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "height", StringComparison.OrdinalIgnoreCase);

    static bool IsOneOf(string? value, params string[] allowed) =>
        value != null && allowed.Contains(value.Trim().ToLowerInvariant(), StringComparer.Ordinal);

    /// <summary>#RRGGBB / #AARRGGBB。</summary>
    public static bool IsColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        if (text.Length != 7 && text.Length != 9) return false;
        if (text[0] != '#') return false;
        for (int i = 1; i < text.Length; i++)
            if (!Uri.IsHexDigit(text[i])) return false;
        return true;
    }

    /// <summary>解析颜色；失败返回 null。</summary>
    public static Color? ParseColor(string? value)
    {
        if (!IsColor(value)) return null;
        try { return (Color)ColorConverter.ConvertFromString(value!.Trim())!; }
        catch { return null; }
    }

    /// <summary>面板 / 详情里显示的数字格式（不依赖当前语言的千分位）。</summary>
    public static string FormatRange(double min, double max) =>
        min.ToString("0.##", CultureInfo.InvariantCulture) + "–" +
        max.ToString("0.##", CultureInfo.InvariantCulture);
}
