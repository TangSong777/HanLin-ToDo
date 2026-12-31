using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Rendering;

namespace HanLin.ToDo;

internal sealed partial class TextNoteEditor
{
    private readonly ConditionalWeakTable<VisualLine, NoteHeading> pendingHeadings = new();
    private static readonly Dictionary<(GlyphTypeface Face, double Size, ushort Id), Geometry> HeadingGlyphs = new();

    private void RenderHeadings()
    {
        if (SourceMode || headings.Count == 0 || SystemParameters.HighContrast) return;
        var view = TextArea.TextView;
        var lines = view.VisualLines;
        // AvalonEdit 6.3 builds the text layer in VisualLines order before raising
        // VisualLinesChanged. Leave native text in place if its layer layout changes.
        foreach (UIElement layer in view.Layers)
        {
            if (layer.GetType().FullName != "ICSharpCode.AvalonEdit.Rendering.TextLayer" ||
                VisualTreeHelper.GetChildrenCount(layer) != lines.Count) continue;
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (!pendingHeadings.TryGetValue(line, out var heading) ||
                    VisualTreeHelper.GetChild(layer, i) is not DrawingVisual visual) continue;
                pendingHeadings.Remove(line);
                // A pasted document can be one enormous wrapped heading. Its
                // native cached drawing avoids materializing thousands of paths.
                if (line.VisualLength > 1024) continue;
                var drawing = visual.Drawing;
                try
                {
                    if (!OutlineHeading(drawing, heading.Size)) continue;
                }
                catch (Exception ex) when (ex is FileFormatException or COMException or NotSupportedException or ArgumentException)
                {
                    // A fallback font can support text rendering but lack outlines.
                    continue;
                }
                using var context = visual.RenderOpen();
                context.DrawDrawing(drawing);
            }
            return;
        }
    }

    private static bool OutlineHeading(DrawingGroup drawing, double size)
    {
        // DrawingVisual.Drawing returns a copy. Keep the original transforms,
        // emphasis, inline objects and the editor's text layout and hit testing.
        if (drawing.IsFrozen) return false;
        bool changed = false;
        for (int i = 0; i < drawing.Children.Count; i++)
        {
            if (drawing.Children[i] is DrawingGroup group)
                changed |= OutlineHeading(group, size);
            else if (drawing.Children[i] is GlyphRunDrawing glyph && glyph.GlyphRun.FontRenderingEmSize == size)
            {
                drawing.Children[i] = DrawHeadingRun(glyph.GlyphRun, glyph.ForegroundBrush);
                changed = true;
            }
        }
        return changed;
    }

    private static Drawing DrawHeadingRun(GlyphRun run, Brush ink)
    {
        if (run.IsSideways || (run.BidiLevel & 1) != 0)
            return new GeometryDrawing(ink, null, run.BuildGeometry());

        // Display + ClearType uses GDI classic rasterization. Retain the shaped
        // positions but fill the actual size's curves with WPF path antialiasing.
        var result = new DrawingGroup();
        using var context = result.Open();
        var size = run.FontRenderingEmSize;
        double x = run.BaselineOrigin.X;
        for (int i = 0; i < run.GlyphIndices.Count; i++)
        {
            ushort id = run.GlyphIndices[i];
            var key = (run.GlyphTypeface, size, id);
            if (!HeadingGlyphs.TryGetValue(key, out var shape))
            {
                shape = run.GlyphTypeface.GetGlyphOutline(id, size, size);
                shape.Freeze();
                if (HeadingGlyphs.Count >= 512) HeadingGlyphs.Clear();
                HeadingGlyphs.Add(key, shape);
            }
            if (!shape.IsEmpty())
            {
                var offset = run.GlyphOffsets?[i] ?? default;
                context.PushTransform(new TranslateTransform(x + offset.X, run.BaselineOrigin.Y - offset.Y));
                context.DrawGeometry(ink, null, shape);
                context.Pop();
            }
            x += run.AdvanceWidths[i];
        }
        return result;
    }
}
