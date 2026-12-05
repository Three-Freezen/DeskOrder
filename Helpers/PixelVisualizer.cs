using System;
using System.Collections.Generic;
using System.Windows.Media;
using DesktopZones.Models;

namespace DesktopZones.Helpers;

/// <summary>
/// 像素律动渲染器：把 <see cref="PixelVisualizerSpec"/> 画进 <c>SpectrumBars</c> 的
/// Pbgra32 像素缓冲。
///
/// 三条约定：
/// 1. **只写整数矩形**。像素风不需要 SDF / 抗锯齿；单元格边界落在设备像素上，
///    比现在的圆角条少一轮每像素距离运算，反而更便宜。
/// 2. **算法在宿主、参数在包里**。包里只能选 5 种风格之一再调参数，避免插件带代码。
/// 3. **网格由列数反推**。列数 = 频谱条数（<c>BarsCount</c>），单元格边长按条区实际
///    设备像素宽度除出来 —— 窗口拉大拉小、100%/125%/150% DPI 下都不会出现半像素缝。
/// </summary>
public static class PixelVisualizer
{
    public const int MaxColumns = 160;
    public const int MinColumns = 2;

    // ── 网格 ──

    /// <summary>一帧的栅格尺寸（单位：设备像素）。</summary>
    public readonly struct Grid
    {
        public int Cols { get; init; }
        public int Rows { get; init; }
        public int CellW { get; init; }
        public int CellH { get; init; }
        public int GapX { get; init; }
        public int GapY { get; init; }
        public int OffsetX { get; init; }
        public int OffsetY { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public int Baseline { get; init; }
    }

    /// <summary>
    /// DIP 的「单元 + 间隙」→ 整数设备像素。先定整数节拍 <c>pitch = round((cell + gap) × dpi)</c>，
    /// 再让间隙吃掉取整差：这样 125% 下「6 + 2 DIP」得到 8 + 2 = 10 px，而不是 8 + 3 = 11。
    /// 两边（<see cref="ColumnsFor"/> 定列数、<see cref="ComputeGrid"/> 实际画）必须走同一个函数，
    /// 否则会按不同的 gap 各算一遍：列数按 10 px 排、渲染按 11 px 画，右边几列就被裁掉。
    /// </summary>
    static void QuantizeCellGap(double cellDip, double gapDip, double dpi,
        out int cellPx, out int gapPx)
    {
        if (dpi <= 0) dpi = 1;
        if (cellDip <= 0) cellDip = 1;
        if (gapDip < 0) gapDip = 0;
        int pitch = Math.Max(1, (int)Math.Round((cellDip + gapDip) * dpi));
        cellPx = Math.Clamp((int)Math.Round(cellDip * dpi), 1, pitch);
        gapPx = Math.Max(0, pitch - cellPx);
    }

    /// <summary>
    /// 条区宽度（DIP）能排下几列。属性面板 / 组件在布局前用它定 <c>BarsCount</c>，
    /// 渲染时再由列数反推单元格边长；两边用同一个公式，所以永远对得上。
    /// </summary>
    public static int ColumnsFor(PixelVisualizerSpec spec, double widthDip, double dpiX,
        int cellSizeOverride = 0, int cellGapOverride = -1, int maxColumns = 100)
    {
        if (widthDip <= 4) return MinColumns;
        var grid = spec.Grid ?? new PixelGridSpec();
        double cellDip = cellSizeOverride > 0 ? cellSizeOverride : grid.Cell;
        if (cellDip <= 0) cellDip = 6;
        double gapDip = cellGapOverride >= 0 ? cellGapOverride : grid.GapX;
        if (gapDip < 0) gapDip = 0;
        QuantizeCellGap(cellDip, gapDip, dpiX, out int cellPx, out int gapPx);
        double widthPx = widthDip * (dpiX <= 0 ? 1 : dpiX);
        int cols = (int)Math.Floor((widthPx + gapPx) / (double)(cellPx + gapPx));
        return Math.Clamp(cols, MinColumns, Math.Min(maxColumns, MaxColumns));
    }

    /// <summary>列数 + 条区像素尺寸 → 一帧的栅格布局。倒影打开时条区只占上面 80%。</summary>
    public static Grid ComputeGrid(PixelVisualizerSpec spec, int cols, int widthPx, int heightPx,
        double dpiX, double dpiY, bool reflection, int cellOverride = 0, int gapOverride = -1)
    {
        var g = spec.Grid ?? new PixelGridSpec();
        dpiX = dpiX <= 0 ? 1 : dpiX;
        dpiY = dpiY <= 0 ? 1 : dpiY;
        cols = Math.Clamp(cols, MinColumns, MaxColumns);

        double gapDip = gapOverride >= 0 ? gapOverride : g.GapX;
        int gapX;
        int cellW;
        int cellH;
        int gapY;
        if (cellOverride > 0)
        {
            // 用户把「单元大小」拖到某个值：宽度就是它，高度按样式里的比例跟着缩
            QuantizeCellGap(cellOverride, gapDip, dpiX, out cellW, out gapX);
            double scale = g.Cell > 0 ? cellOverride / g.Cell : 1.0;
            if (g.CellY > 0) QuantizeCellGap(g.CellY * scale, g.GapY, dpiY, out cellH, out gapY);
            else
            {
                cellH = cellW;
                gapY = Math.Max(0, (int)Math.Round((cellOverride + g.GapY) * dpiY) - cellH);
            }
        }
        else
        {
            // 跟随样式：gap 走同一个「整数节拍」换算，cellW 再按可用宽 / 列数除出来，
            // 宁可两端各多 1 设备像素余量，也不留半像素
            QuantizeCellGap(g.Cell, gapDip, dpiX, out _, out gapX);
            cellW = (int)Math.Floor((widthPx - (cols - 1) * gapX) / (double)cols);
            cellW = Math.Clamp(cellW, 1, 96);
            if (g.CellY > 0) QuantizeCellGap(g.CellY, g.GapY, dpiY, out cellH, out gapY);
            else
            {
                cellH = cellW;
                gapY = Math.Max(0, (int)Math.Round((g.Cell + g.GapY) * dpiY) - cellH);
            }
        }
        gapX = Math.Clamp(gapX, 0, 24);
        gapY = Math.Clamp(gapY, 0, 24);

        int gridW = cols * cellW + (cols - 1) * gapX;
        int barH = reflection ? (int)Math.Round(heightPx * 0.80) : heightPx;
        int rows = Math.Max(1, (barH + gapY) / Math.Max(1, cellH + gapY));
        int gridH = rows * cellH + (rows - 1) * gapY;

        return new Grid
        {
            Cols = cols,
            Rows = rows,
            CellW = cellW,
            CellH = cellH,
            GapX = gapX,
            GapY = gapY,
            OffsetX = Math.Max(0, (widthPx - gridW) / 2),
            OffsetY = Math.Max(0, barH - gridH),
            Width = gridW,
            Height = gridH,
            Baseline = Math.Max(0, barH - 1),
        };
    }

    // ── 逐帧状态（上升/下落按格、峰值保持）──

    /// <summary>每列的当前点亮格数与峰值保持格数。由 <c>SpectrumBars</c> 持有。</summary>
    public sealed class State
    {
        public float[] Lit = Array.Empty<float>();
        public float[] Peak = Array.Empty<float>();
        public double[] HoldUntil = Array.Empty<double>();

        public void Ensure(int n)
        {
            if (n <= 0)
            {
                Lit = Array.Empty<float>();
                Peak = Array.Empty<float>();
                HoldUntil = Array.Empty<double>();
                return;
            }
            if (Lit.Length == n) return;
            Lit = new float[n];
            Peak = new float[n];
            HoldUntil = new double[n];
        }

        public void Clear()
        {
            Array.Clear(Lit);
            Array.Clear(Peak);
            Array.Clear(HoldUntil);
        }

        // 调色板缓存：ramp / accent 没变就不重建，避免每帧 ParseColor + 分配数组
        Color[]? _cachedRamp;
        PixelPaletteSpec? _cachedPalette;
        Color? _cachedA, _cachedB;

        /// <summary>取调色板（带缓存）。同一样式连播时每帧只做一次引用比较。</summary>
        public Color[] GetRamp(PixelPaletteSpec palette, Color[] fallback, Color? accentA, Color? accentB)
        {
            if (_cachedRamp != null && ReferenceEquals(_cachedPalette, palette)
                && _cachedA == accentA && _cachedB == accentB)
                return _cachedRamp;
            _cachedRamp = BuildRamp(palette, fallback, accentA, accentB);
            _cachedPalette = palette;
            _cachedA = accentA;
            _cachedB = accentB;
            return _cachedRamp;
        }

        public void InvalidateRamp() => _cachedRamp = null;
    }

    /// <summary>
    /// 推进一帧：电平 → 目标格数 → 按 <c>rise/fall</c> 逐格移动 → 更新峰值保持。
    /// 只动「格」，不插值，像素的台阶感就来自这里。
    /// </summary>
    public static void Step(State state, float[] levels, int rows, PixelVisualizerSpec spec, double now)
    {
        int n = levels.Length;
        state.Ensure(n);
        if (n == 0 || rows <= 0) return;

        var quant = spec.Quant ?? new PixelQuantSpec();
        var motion = spec.Motion ?? new PixelMotionSpec();
        int rise = Math.Clamp(motion.RiseCells, 1, 8);
        int fall = Math.Clamp(motion.FallCells, 1, 8);
        double hold = Math.Max(0, motion.PeakHoldMs) / 1000.0;
        double curve = quant.Curve <= 0 ? 1 : quant.Curve;
        int steps = Math.Clamp(quant.Steps, 0, 32);

        for (int i = 0; i < n; i++)
        {
            float v = levels[i];
            if (v < quant.Floor) v = 0f;
            else v = Math.Clamp((float)Math.Pow(v, curve), 0f, 1f);

            float target;
            if (v <= 0f) target = 0f;
            else if (steps >= 2)
            {
                double snapped = Math.Round(v * steps) / steps;   // 固定档位：只走 1/steps 的台阶
                target = Math.Max(1f, (float)Math.Round(snapped * rows));
            }
            else
            {
                target = Math.Max(1f, (float)Math.Round(v * rows));
            }
            if (target > rows) target = rows;

            float lit = state.Lit[i];
            if (target > lit) lit = Math.Min(target, lit + rise);
            else if (target < lit) lit = Math.Max(target, lit - fall);
            state.Lit[i] = lit;

            if (lit >= state.Peak[i])
            {
                state.Peak[i] = lit;
                state.HoldUntil[i] = now + hold;
            }
            else if (now >= state.HoldUntil[i])
            {
                state.Peak[i] = Math.Max(lit, state.Peak[i] - fall);
            }
        }
    }

    // ── 渲染 ──

    /// <summary>
    /// 画一帧。<paramref name="colors"/> 是 <c>SpectrumBars</c> 已经解析好的每列颜色
    /// （单色 / 渐变 / 自动换色 / 封面取色都在那边算），只有 <c>axis = height</c> 的样式
    /// 改用包里的色阶。
    /// </summary>
    public static void Render(int[] pixels, int pw, int ph, float[] levels, Color[] colors,
        PixelVisualizerSpec spec, State state, Grid grid, float dim, bool reflection, bool playing,
        Color? accentA = null, Color? accentB = null, double now = 0, Color[]? rampOverride = null)
    {
        if (pixels.Length == 0 || pw <= 0 || ph <= 0) return;
        if (dim <= 0.01f) return;

        // 防御式补齐：样式来自包，但渲染不能因为某个子对象缺失就崩（校验器已经拦过，
        // 这里只是让 Render 自己也能独立成立，例如自测直接构造 spec）。
        spec.Grid ??= new PixelGridSpec();
        spec.Palette ??= new PixelPaletteSpec();
        spec.Quant ??= new PixelQuantSpec();
        spec.Motion ??= new PixelMotionSpec();
        spec.Reflect ??= new PixelReflectSpec();

        var palette = spec.Palette;
        // rampOverride = 面板「覆盖样式配色」：用户自己的色阶，直接顶掉包里的 ramp
        var ramp = rampOverride is { Length: > 0 }
            ? rampOverride
            : state.GetRamp(palette, colors, accentA, accentB);
        bool heightAxis = PixelVisualizerSpecValidator.PaletteAxis(spec) == "height";
        var unlit = PixelVisualizerSpecValidator.ParseColor(palette.Unlit);
        var peakColor = PixelVisualizerSpecValidator.ParseColor(palette.Peak) ?? Colors.White;

        switch ((spec.Style ?? "led").Trim().ToLowerInvariant())
        {
            case PixelVisualizerStyles.Block:
                DrawBlock(pixels, pw, ph, levels, ramp, spec, state, grid, dim);
                break;
            case PixelVisualizerStyles.Dither:
                DrawDither(pixels, pw, ph, levels, spec, ramp, grid, dim, state);
                break;
            case PixelVisualizerStyles.Binary:
                DrawBinary(pixels, pw, ph, levels, ramp, spec, state, grid, dim, now);
                break;
            case PixelVisualizerStyles.Vfd:
                DrawVfd(pixels, pw, ph, levels, ramp, spec, state, grid, dim, palette);
                break;
            default:
                DrawLed(pixels, pw, ph, levels, spec, state, grid, dim, unlit, peakColor, heightAxis, ramp);
                break;
        }

        if (reflection && grid.Rows > 2) DrawReflection(pixels, pw, ph, spec, state, grid, dim, ramp);
        _ = playing;
    }

    /// <summary>
    /// 包内色阶 → 颜色数组。两端可以被「封面取色」覆盖（<paramref name=accentA/>/B），
    /// 中间的档位保留 —— 这样样式包的性格还在，跟着专辑变色的能力也不丢。
    /// </summary>
    static Color[] BuildRamp(PixelPaletteSpec palette, Color[] fallback,
        Color? accentA = null, Color? accentB = null)
    {
        var list = new List<Color>();
        foreach (var text in palette.Ramp ?? new List<string>())
        {
            var color = PixelVisualizerSpecValidator.ParseColor(text);
            if (color.HasValue) list.Add(color.Value);
        }
        if (list.Count == 0)
        {
            if (fallback.Length > 0) list.Add(fallback[0]);
            else list.Add(Color.FromRgb(0x7C, 0xF5, 0xFF));
        }
        if (accentA.HasValue) list[0] = accentA.Value;
        if (accentB.HasValue && list.Count > 1) list[^1] = accentB.Value;
        return list.ToArray();
    }

    static Color RampAt(Color[] ramp, double t)
    {
        if (ramp.Length == 1) return ramp[0];
        t = Math.Clamp(t, 0, 1) * (ramp.Length - 1);
        int i = Math.Min(ramp.Length - 2, (int)t);
        return Mix(ramp[i], ramp[i + 1], (float)(t - i));
    }

    // ── led ──

    static void DrawLed(int[] px, int pw, int ph, float[] levels,
        PixelVisualizerSpec spec, State state, Grid g, float dim,
        Color? unlit, Color peakColor, bool heightAxis, Color[] ramp)
    {
        int rows = g.Rows;
        byte unlitAlpha = (byte)Math.Clamp(unlit.HasValue ? spec.Palette!.UnlitOpacity * 255 : 0, 0, 255);
        bool drawPeak = (spec.Motion?.PeakHoldMs ?? 0) > 0;
        // 幽灵格颜色整帧不变，循环外算一次
        Color? ghostCell = unlit.HasValue && unlitAlpha > 0
            ? WithDim(MulAlpha(unlit.Value, unlitAlpha), dim)
            : null;
        for (int c = 0; c < g.Cols; c++)
        {
            int n = (int)Math.Round(state.Lit[Math.Min(c, state.Lit.Length - 1)]);
            int peak = (int)Math.Round(state.Peak[Math.Min(c, state.Peak.Length - 1)]);
            int x = g.OffsetX + c * (g.CellW + g.GapX);
            var color = heightAxis ? RampAt(ramp, 1.0) : RampAt(ramp, c / Math.Max(1.0, g.Cols - 1.0));
            // 幽灵格：一格一格画。整列连成一块会看成一根半透明竖条，就没有「点阵屏」的颗粒感了
            if (ghostCell is Color ghost)
            {
                for (int r = n; r < rows; r++)
                {
                    int gy = g.OffsetY + (rows - 1 - r) * (g.CellH + g.GapY);
                    Fill(px, pw, ph, x, gy, g.CellW, g.CellH, ghost);
                }
            }
            for (int r = 0; r < n; r++)
            {
                int y = g.OffsetY + (rows - 1 - r) * (g.CellH + g.GapY);
                var cell = r == n - 1 && n >= 3 ? Mix(color, peakColor, 0.30f) : color;
                Fill(px, pw, ph, x, y, g.CellW, g.CellH, WithDim(cell, dim));
            }
            // 峰值保持：在顶格上方画「一格」，颜色用这根条自己的色相暗一档。
            // 用近白的 peak 色会像一排悬空的灰色方块，跟条子脱节；只有「峰值真的比当前高」
            // 时才画，也不会变成第二条轮廓线
            if (drawPeak && peak > n && peak < rows)
            {
                int py = g.OffsetY + (rows - 1 - peak) * (g.CellH + g.GapY);
                Fill(px, pw, ph, x, py, g.CellW, g.CellH, WithDim(MulAlpha(color, 0x61), dim));
            }
        }
        _ = levels;
    }

    // ── block ──

    static void DrawBlock(int[] px, int pw, int ph, float[] levels, Color[] ramp,
        PixelVisualizerSpec spec, State state, Grid g, float dim)
    {
        var bevel = spec.Bevel ?? new PixelBevelSpec();
        int topPx = Math.Max(0, (int)Math.Round(bevel.TopPx));
        int sidePx = Math.Max(0, (int)Math.Round(bevel.SidePx));
        double dpiScale = g.CellW / Math.Max(1.0, spec.Grid?.Cell ?? g.CellW);
        topPx = Math.Max(1, (int)Math.Round(topPx * dpiScale));
        sidePx = Math.Max(1, (int)Math.Round(sidePx * dpiScale));

        for (int c = 0; c < g.Cols; c++)
        {
            int n = (int)Math.Round(state.Lit[Math.Min(c, state.Lit.Length - 1)]);
            if (n <= 0) continue;
            int x = g.OffsetX + c * (g.CellW + g.GapX);
            var color = RampAt(ramp, c / Math.Max(1.0, g.Cols - 1.0));
            int step = g.CellH + g.GapY;
            int h = n * step - g.GapY;
            int y = g.OffsetY + (g.Rows - n) * step;
            Fill(px, pw, ph, x, y, g.CellW, h, WithDim(color, dim));
            // 顶面提亮 + 右侧压暗：两笔造出「积木」的厚度
            Fill(px, pw, ph, x, y, g.CellW, Math.Min(topPx, Math.Max(1, h / 3)),
                WithDim(Mix(color, Colors.White, (float)bevel.TopMix), dim));
            Fill(px, pw, ph, x + g.CellW - sidePx, y, Math.Min(sidePx, g.CellW - 1), h,
                WithDim(MulAlpha(Colors.Black, (byte)(bevel.SideOpacity * 255)), dim));
        }
        // 地脚虚线：一格宽的短线，摆在地面上
        int baseY = Math.Min(ph - 1, g.OffsetY + g.Height);
        var foot = WithDim(MulAlpha(RampAt(ramp, 1.0), 0x38), dim);
        for (int c = 0; c < g.Cols; c += 2)
        {
            int x = g.OffsetX + c * (g.CellW + g.GapX);
            Fill(px, pw, ph, x, baseY, Math.Max(1, g.CellW), 1, foot);
        }
        _ = levels;
    }

    // ── dither ──

    static void DrawDither(int[] px, int pw, int ph, float[] levels,
        PixelVisualizerSpec spec, Color[] ramp, Grid g, float dim, State state)
    {
        var dither = spec.Dither ?? new PixelDitherSpec();
        int bands = ramp.Length;
        int sub = Math.Max(1, g.CellW / 2);              // 每根条拆成左右两半做半格抖动
        int seam = (int)Math.Clamp(dither.RowSeam * 255, 0, 255);
        var topLine = WithDim(MulAlpha(Mix(ramp[ramp.Length - 1], Colors.White, 0.42f),
            (byte)Math.Clamp(dither.TopLine * 255, 0, 255)), dim);
        var seamColor = WithDim(MulAlpha(Colors.Black, (byte)seam), dim);

        for (int c = 0; c < g.Cols; c++)
        {
            // 高度走 Step 出来的格数（上升/下落、峰值都跟其它样式一致），只有柱顶半格看原始电平
            int n = (int)Math.Round(state.Lit[Math.Min(c, state.Lit.Length - 1)]);
            if (n <= 0) continue;
            double level = levels[Math.Min(c, levels.Length - 1)];
            int x = g.OffsetX + c * (g.CellW + g.GapX);
            for (int r = 0; r < n; r++)
            {
                int y = g.OffsetY + (g.Rows - 1 - r) * (g.CellH + g.GapY);
                double f = (r + 0.5) / g.Rows;
                var color = ramp[Math.Min(bands - 1, (int)(f * bands))];
                Fill(px, pw, ph, x, y, g.CellW, g.CellH, WithDim(color, dim));
                if (seam > 0)   // 行缝：每格一条 1px 暗线，叠在格子上（不是挖洞）
                    Fill(px, pw, ph, x, y, g.CellW, 1, seamColor);
            }
            // 柱顶半格：4×4 有序抖动，左右两半各判一次
            double frac = level * g.Rows - n;
            if (n < g.Rows && frac > 0.02)
            {
                int y = g.OffsetY + (g.Rows - 1 - n) * (g.CellH + g.GapY);
                var color = ramp[Math.Min(bands - 1, (int)((n + 0.5) / g.Rows * bands))];
                for (int s = 0; s < 2; s++)
                {
                    int threshold = Bayer4((n * 2 + s) % 4, (c * 2 + s) % 4);
                    if (frac * 16 <= threshold) continue;
                    Fill(px, pw, ph, x + s * sub, y, Math.Min(sub, g.CellW - s * sub), g.CellH,
                        WithDim(MulAlpha(color, 0x9E), dim));
                }
            }
            int topY = g.OffsetY + (g.Rows - n) * (g.CellH + g.GapY);
            Fill(px, pw, ph, x, topY, g.CellW, 1, topLine);
        }
    }

    static readonly int[,] Bayer =
    {
        { 0, 8, 2, 10 },
        { 12, 4, 14, 6 },
        { 3, 11, 1, 9 },
        { 15, 7, 13, 5 },
    };

    static int Bayer4(int x, int y) => Bayer[((y % 4) + 4) % 4, ((x % 4) + 4) % 4];

    // ── binary ──

    static void DrawBinary(int[] px, int pw, int ph, float[] levels, Color[] ramp,
        PixelVisualizerSpec spec, State state, Grid g, float dim, double now)
    {
        var ink = RampAt(ramp, 0.0);
        double flickerHz = spec.Motion?.FlickerHz ?? 0;
        // 顶端半格的时间抖动：按 Hz 在「亮 / 灭」之间交替（30fps + 10Hz ≈ 每 3 帧翻一次）
        bool blinkOn = flickerHz > 0 && (now * flickerHz - Math.Floor(now * flickerHz)) < 0.5;
        for (int c = 0; c < g.Cols; c++)
        {
            int n = (int)Math.Round(state.Lit[Math.Min(c, state.Lit.Length - 1)]);
            int x = g.OffsetX + c * (g.CellW + g.GapX);
            for (int r = 0; r < n; r++)
            {
                int y = g.OffsetY + (g.Rows - 1 - r) * (g.CellH + g.GapY);
                Fill(px, pw, ph, x, y, g.CellW, g.CellH, WithDim(ink, dim));
            }
            // 顶端半格：时间抖动（静态截图里是断续亮点，这是刻意的）
            float level = levels[Math.Min(c, levels.Length - 1)];
            double frac = level * g.Rows - n;
            if (blinkOn && n < g.Rows && frac > 0.5)
            {
                int y = g.OffsetY + (g.Rows - 1 - n) * (g.CellH + g.GapY);
                Fill(px, pw, ph, x, y, g.CellW, g.CellH, WithDim(MulAlpha(ink, 0x5A), dim));
            }
        }
        int baseY = Math.Min(ph - 1, g.OffsetY + g.Height);
        var foot = WithDim(MulAlpha(ink, 0x33), dim);
        for (int c = 0; c < g.Cols; c += 2)
            Fill(px, pw, ph, g.OffsetX + c * (g.CellW + g.GapX), baseY, Math.Max(1, g.CellW), 1, foot);
    }

    // ── vfd ──

    static void DrawVfd(int[] px, int pw, int ph, float[] levels, Color[] ramp,
        PixelVisualizerSpec spec, State state, Grid g, float dim, PixelPaletteSpec palette)
    {
        var glow = spec.Glow ?? new PixelGlowSpec();
        var frame = spec.Frame ?? new PixelFrameSpec();
        int glowPx = Math.Max(0, (int)Math.Round(glow.Px));
        byte glowAlpha = (byte)Math.Clamp(glow.Opacity * 255, 0, 255);
        var peak = PixelVisualizerSpecValidator.ParseColor(palette.Peak) ?? Colors.White;
        // 未点亮格 / 刻度色：在循环外解析一次，别每列每帧都 ConvertFromString
        var unlit = PixelVisualizerSpecValidator.ParseColor(palette.Unlit);
        byte unlitAlpha = (byte)Math.Clamp(palette.UnlitOpacity * 255, 0, 255);
        var tickColor = WithDim(MulAlpha(ramp[Math.Min(ramp.Length - 1, 2)], 0x28), dim);
        Color? ghostCell = unlit.HasValue && unlitAlpha > 0
            ? WithDim(MulAlpha(unlit.Value, unlitAlpha), dim)
            : null;

        // 刻度线（画在格子后面）
        foreach (var tick in spec.Ticks ?? new List<double>())
        {
            int y = g.OffsetY + (int)Math.Round((1 - tick) * g.Height);
            for (int x = g.OffsetX; x < g.OffsetX + g.Width; x += 6)
                Fill(px, pw, ph, x, y, 2, 1, tickColor);
        }

        for (int c = 0; c < g.Cols; c++)
        {
            int n = (int)Math.Round(state.Lit[Math.Min(c, state.Lit.Length - 1)]);
            int x = g.OffsetX + c * (g.CellW + g.GapX);
            var color = RampAt(ramp, c / Math.Max(1.0, g.Cols - 1.0));
            // 幽灵格逐格画：整列连成一块的话，亮格之间的缝被填住，看着就是一根竖条
            if (ghostCell is Color ghost)
            {
                for (int r = n; r < g.Rows; r++)
                {
                    int gy = g.OffsetY + (g.Rows - 1 - r) * (g.CellH + g.GapY);
                    Fill(px, pw, ph, x, gy, g.CellW, g.CellH, ghost);
                }
            }
            for (int r = 0; r < n; r++)
            {
                int y = g.OffsetY + (g.Rows - 1 - r) * (g.CellH + g.GapY);
                var cell = r >= n - 2 && n >= 3 ? Mix(color, peak, 0.30f) : color;
                if (glowPx > 0 && glowAlpha > 0)
                    Fill(px, pw, ph, x - glowPx, y - glowPx, g.CellW + glowPx * 2,
                        g.CellH + glowPx * 2, WithDim(MulAlpha(cell, glowAlpha), dim));
                Fill(px, pw, ph, x, y, g.CellW, g.CellH, WithDim(cell, dim));
            }
        }
        // 窗口框（圆角由半径控制；半径 0 = 方角）
        if (frame.Opacity > 0.001)
        {
            var border = WithDim(MulAlpha(ramp[Math.Min(ramp.Length - 1, 1)],
                (byte)Math.Clamp(frame.Opacity * 255, 0, 255)), dim);
            DrawFrame(px, pw, ph,
                Math.Max(0, g.OffsetX - 2), Math.Max(0, g.OffsetY - 2),
                Math.Min(pw - Math.Max(0, g.OffsetX - 2), g.Width + 4),
                Math.Min(ph - Math.Max(0, g.OffsetY - 2), g.Height + 4),
                (int)Math.Round(frame.Radius), border);
        }
    }

    /// <summary>1 px 圆角/方角框（只画四边与四个角缺口）。</summary>
    static void DrawFrame(int[] px, int pw, int ph, int x, int y, int w, int h, int radius, Color color)
    {
        if (w <= 2 || h <= 2) return;
        radius = Math.Clamp(radius, 0, Math.Min(6, Math.Min(w, h) / 3));
        int r = radius;
        Fill(px, pw, ph, x + r, y, w - r * 2, 1, color);
        Fill(px, pw, ph, x + r, y + h - 1, w - r * 2, 1, color);
        Fill(px, pw, ph, x, y + r, 1, h - r * 2, color);
        Fill(px, pw, ph, x + w - 1, y + r, 1, h - r * 2, color);
        for (int i = 0; i < r; i++)
        {
            // 45° 的角：每行缩进 1 px（粗粒度但仍是整像素）
            Fill(px, pw, ph, x + r - i - 1, y + i, 1, 1, color);
            Fill(px, pw, ph, x + w - r + i, y + i, 1, 1, color);
            Fill(px, pw, ph, x + r - i - 1, y + h - 1 - i, 1, 1, color);
            Fill(px, pw, ph, x + w - r + i, y + h - 1 - i, 1, 1, color);
        }
    }

    // ── 倒影 ──

    static void DrawReflection(int[] px, int pw, int ph,
        PixelVisualizerSpec spec, State state, Grid g, float dim, Color[] ramp)
    {
        int rows = Math.Clamp(spec.Reflect?.Rows ?? 0, 0, 4);
        if (rows <= 0) return;
        byte alpha = (byte)Math.Clamp((spec.Reflect?.Opacity ?? 0.3) * 255, 0, 255);
        int step = g.CellH + g.GapY;
        for (int c = 0; c < g.Cols; c++)
        {
            int n = (int)Math.Round(state.Lit[Math.Min(c, state.Lit.Length - 1)]);
            if (n <= 0) continue;
            int x = g.OffsetX + c * (g.CellW + g.GapX);
            var color = MulAlpha(RampAt(ramp, c / Math.Max(1.0, g.Cols - 1.0)), alpha);
            for (int r = 0; r < Math.Min(n, rows); r++)
            {
                int y = g.Baseline + g.GapY + 2 + r * step;
                if (y >= ph) break;
                Fill(px, pw, ph, x, y, g.CellW, g.CellH, WithDim(color, dim));
            }
        }
    }

    // ── 像素写入 ──

    static void Fill(int[] px, int pw, int ph, int x, int y, int w, int h, Color color)
    {
        if (w <= 0 || h <= 0 || color.A == 0) return;
        int x0 = Math.Max(0, x);
        int y0 = Math.Max(0, y);
        int x1 = Math.Min(pw, x + w);
        int y1 = Math.Min(ph, y + h);
        if (x1 <= x0 || y1 <= y0) return;

        // Pbgra32 是预乘 alpha。不透明色直接写（绝大多数格子走这条）；
        // 半透明色（行缝 / 立体暗面 / 辉光 / 抖动半格）做 source-over 混合 ——
        // 直接覆盖会把这些笔触变成"挖洞"，露出卡片背景。
        if (color.A == 255)
        {
            uint packed = (0xFFu << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
            int value = unchecked((int)packed);
            for (int yy = y0; yy < y1; yy++)
            {
                int row = yy * pw;
                for (int xx = x0; xx < x1; xx++) px[row + xx] = value;
            }
            return;
        }

        int sa = color.A;
        int inv = 255 - sa;
        int sr = color.R * sa / 255;
        int sg = color.G * sa / 255;
        int sb = color.B * sa / 255;
        for (int yy = y0; yy < y1; yy++)
        {
            int row = yy * pw;
            for (int xx = x0; xx < x1; xx++)
            {
                int dst = px[row + xx];
                int da = (dst >> 24) & 0xFF;
                int dr = (dst >> 16) & 0xFF;
                int dg = (dst >> 8) & 0xFF;
                int db = dst & 0xFF;
                int outA = sa + da * inv / 255;
                int outR = sr + dr * inv / 255;
                int outG = sg + dg * inv / 255;
                int outB = sb + db * inv / 255;
                px[row + xx] = unchecked((int)(((uint)outA << 24) | ((uint)outR << 16)
                                               | ((uint)outG << 8) | (uint)outB));
            }
        }
    }

    static Color WithDim(Color color, float dim)
    {
        if (dim >= 0.999f || color.A == 0) return color;
        return Color.FromArgb((byte)Math.Clamp(color.A * dim, 0, 255), color.R, color.G, color.B);
    }

    static Color MulAlpha(Color color, byte alpha)
        => Color.FromArgb((byte)(color.A * alpha / 255), color.R, color.G, color.B);

    static Color Mix(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            (byte)(a.A + (b.A - a.A) * t),
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));
    }
}
