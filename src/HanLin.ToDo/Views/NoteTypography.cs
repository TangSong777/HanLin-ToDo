using System;

namespace HanLin.ToDo;

// Preferences store 96-DPI logical sizes. Resolve each type size once, before WPF measures the glyphs.
internal readonly record struct NoteTypography(int Size, int Scale, double Dpi)
{
    public static double Points(double dips) => dips * 72 / 96;

    public double Body => At(Points(Size));
    public double Caption => At(Points(Size) + 3);
    public double Secondary => At(Points(Size) - 0.75);
    public double Detail => At(Math.Max(9, Points(Size) - 2.25));
    public double Summary => At(Math.Max(8.25, Points(Size) - 3));

    public double Heading(string level) => At(Points(Size) + (level switch
    {
        "h1" => 9,
        "h2" => 6.75,
        "h3" => 4.5,
        "h4" => 3,
        "h5" => 1.5,
        _ => 0
    }));

    public double At(double points)
    {
        double pixels = points * 96 / 72 * Scale / 100 * Dpi;
        return Math.Round(pixels, MidpointRounding.AwayFromZero) / Dpi;
    }
}
