using System;
using System.Text;
using System.Windows.Media;

namespace HanLin.ToDo;

// WpfMath 2.1 lays out colorbox but does not implement \boxed. Ask it for
// the exact subexpression rectangles, then stroke just those backgrounds.
// Neither the temporary TeX nor the layout color enters the document.
internal readonly record struct NoteTex(string Body, Color Marker, int Frames, bool SingleBox)
{
    internal static bool TryPrepare(string source, out NoteTex tex)
    {
        tex = default;
        if (source.Length is 0 or > 4096) return false;
        int depth = 0, commands = 0, frames = 0, copied = 0;
        Span<int> boxes = stackalloc int[48];
        int open = 0;
        bool single = false;
        StringBuilder? result = null;
        Color marker = default;
        string? prefix = null;
        for (int i = 0; i < source.Length; i++)
        {
            switch (source[i])
            {
                case '\\':
                    if (++commands > 192 || i + 1 == source.Length) return false;
                    if (!source.AsSpan(i).StartsWith(@"\boxed", StringComparison.Ordinal))
                    {
                        i++; // Escaped braces and doubled backslashes are literal.
                        continue;
                    }
                    int brace = i + 6;
                    while (brace < source.Length && char.IsWhiteSpace(source[brace])) brace++;
                    if (brace == source.Length || source[brace] != '{' || ++depth > boxes.Length) return false;
                    if (result == null)
                    {
                        result = new StringBuilder(source.Length + 30);
                        // HTML colors use RRGGBBAA. Use a non-opaque value absent
                        // from the input so a real \colorbox never becomes a frame.
                        byte alpha = 1;
                        while (source.Contains(alpha.ToString("X2") + "}", StringComparison.OrdinalIgnoreCase))
                            if (++alpha == 255) return false;
                        marker = Color.FromArgb(alpha, 0, 0, 0);
                        prefix = @"\colorbox[HTML]{000000" + alpha.ToString("X2") + @"}{\;";
                    }
                    result.Append(source, copied, i - copied).Append(prefix);
                    if (i == 0) single = true;
                    copied = brace + 1;
                    boxes[open++] = depth;
                    frames++;
                    i = brace;
                    break;
                case '{':
                    if (++depth > boxes.Length) return false;
                    break;
                case '}':
                    if (depth == 0) return false;
                    if (open > 0 && boxes[open - 1] == depth)
                    {
                        result!.Append(source, copied, i - copied).Append(@"\;}");
                        copied = i + 1;
                        open--;
                    }
                    if (--depth == 0 && i + 1 < source.Length) single = false;
                    break;
            }
        }
        if (depth != 0) return false;
        string body = result?.Append(source, copied, source.Length - copied).ToString() ?? source;
        tex = new(body.ReplaceLineEndings(" "), marker, frames, single);
        return true;
    }

    internal bool Finish(DrawingGroup drawing, Color ink, double size)
    {
        if (Frames == 0) return true;
        var pen = new Pen(new SolidColorBrush(ink), Math.Max(0.85, size * 0.047));
        var marker = Marker;
        int found = 0;
        void Outline(DrawingGroup group)
        {
            foreach (var child in group.Children)
            {
                if (child is DrawingGroup inner)
                    Outline(inner);
                else if (child is GeometryDrawing { Brush: SolidColorBrush brush, Geometry: RectangleGeometry box } geometry
                    && brush.Color == marker)
                {
                    var bounds = box.Rect;
                    bounds.Inflate(0, size * 0.13);
                    geometry.Brush = null;
                    geometry.Pen = pen;
                    geometry.Geometry = new RectangleGeometry(bounds);
                    found++;
                }
            }
        }
        Outline(drawing);
        return found == Frames;
    }
}
