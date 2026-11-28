using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace DesktopZones.Helpers;

/// <summary>
/// 控制按钮的 7×7 像素字形（只给「外壳像素化」用）。
///
/// 与矢量图标同一套 16 网格语义：Path 的 Stretch=Uniform 会把它缩放到按钮尺寸，
/// 所以这里只关心"哪几格亮"。字形是宿主内置的固定数据（包只能开关，不能自带位图），
/// 保证 5 套样式的外壳观感一致。
/// </summary>
public static class MediaPixelGlyphs
{
    static readonly string[] Prev =
    {
        "1000000",
        "1000011",
        "1000111",
        "1011111",
        "1000111",
        "1000011",
        "1000000",
    };

    static readonly string[] Next =
    {
        "0000001",
        "1100001",
        "1110001",
        "1111101",
        "1110001",
        "1100001",
        "0000001",
    };

    static readonly string[] Play =
    {
        "1000000",
        "1100000",
        "1110000",
        "1111000",
        "1110000",
        "1100000",
        "1000000",
    };

    static readonly string[] Pause =
    {
        "0110110",
        "0110110",
        "0110110",
        "0110110",
        "0110110",
        "0110110",
        "0110110",
    };

    /// <summary>kind：prev / next / play / pause。</summary>
    public static bool TryGet(string kind, out string[] rows)
    {
        switch (kind)
        {
            case "prev": rows = Prev; return true;
            case "next": rows = Next; return true;
            case "play": rows = Play; return true;
            case "pause": rows = Pause; return true;
            default: rows = System.Array.Empty<string>(); return false;
        }
    }

    /// <summary>位图 → 一组方块矩形（Stretch=Uniform 会把它缩到 Path 的宽高）。</summary>
    public static Geometry ToGeometry(IReadOnlyList<string> rows)
    {
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            int c = 0;
            while (c < row.Length)
            {
                if (row[c] == '1')
                {
                    int start = c;
                    while (c < row.Length && row[c] == '1') c++;
                    group.Children.Add(new RectangleGeometry(new Rect(start, r, c - start, 1)));
                }
                else c++;
            }
        }
        try { group.Freeze(); } catch { }
        return group;
    }
}
