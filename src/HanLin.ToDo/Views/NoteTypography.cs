using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace HanLin.ToDo;

internal readonly record struct NoteSpacing(int LineGap, int ParagraphGap);

internal sealed record NoteHeading(Typeface Typeface, double Size, double Height)
{
    public double Baseline => Typeface.FontFamily.Baseline * Size;

    public void Apply(TextBlock text)
    {
        text.FontSize = Size;
        text.FontFamily = Typeface.FontFamily;
        text.FontWeight = Typeface.Weight;
        text.BaselineOffset = Baseline;
    }
}

// Preferences store 96-DPI logical sizes. Resolve each type size once, before WPF measures the glyphs.
internal readonly record struct NoteTypography(int Size, int Scale, double Dpi)
{
    public static double Points(double dips) => dips * 72 / 96;

    public double Body => At(Points(Size));
    public double Caption => At(Points(Size) + 3);
    public double Secondary => At(Points(Size) - 0.75);
    public double Detail => At(Math.Max(9, Points(Size) - 2.25));
    public double Summary => At(Math.Max(8.25, Points(Size) - 3));

    public static FontFamily ReadingFont(int size, int lineGap)
    {
        var face = Ui.Resolve(NoteFonts.SimSun);
        double extra = (double)lineGap / size;
        var family = WithMetrics(face, face.LineSpacing + extra, face.Baseline + extra / 2);
        family.FamilyMaps.Insert(0, new FontFamilyMap
        {
            Unicode = "0020-007E,00A0-024F,1E00-1EFF",
            Target = "Times New Roman"
        });
        return family;
    }

    public NoteHeading Heading(string level)
    {
        // HanLin-Base document sizes use the window scale independently of body preferences.
        var (size, height) = level switch
        {
            "h1" => (28, 38),
            "h2" => (25, 35),
            "h3" => (22, 32),
            "h4" => (20, 30),
            "h5" => (18, 28),
            "h6" => (16, 26),
            _ => throw new ArgumentOutOfRangeException(nameof(level))
        };
        double em = At(Points(size));
        double line = At(Points(height));
        var face = Ui.Resolve(NoteFonts.SourceHanSans);
        // Round the two font metrics before splitting the leading, as in a CSS
        // line box. Leave the odd pixel below the baseline at each device DPI.
        double pixels = Math.Round(em * Dpi);
        double ascent = Math.Round(face.Baseline * pixels);
        double descent = Math.Round((face.LineSpacing - face.Baseline) * pixels);
        double baseline = Math.Floor((Math.Round(line * Dpi) + ascent - descent) / 2);
        var family = WithMetrics(face, line / em, baseline / pixels);
        return new(new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), em, line);
    }

    private static FontFamily WithMetrics(FontFamily face, double spacing, double baseline)
    {
        var family = new FontFamily { LineSpacing = spacing, Baseline = baseline };
        family.FamilyMaps.Add(new FontFamilyMap { Target = face.Source });
        return family;
    }

    public double At(double points)
    {
        double pixels = points * 96 / 72 * Scale / 100 * Dpi;
        return Math.Round(pixels, MidpointRounding.AwayFromZero) / Dpi;
    }
}
