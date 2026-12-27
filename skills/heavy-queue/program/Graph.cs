// One curve of the Load panel, 0 to 100 percent over the chosen time. Drawn by hand: no chart library, a few kilobytes.
using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

/// The last hour cut into equal pieces: each the average of its samples, NaN where nobody wrote any.
public class Curve
{
    public const int Pieces = 200;
    public float[] Cpu, Memory, Gpu;
    public int Step;        // seconds in a piece
    public long Last;       // the last piece's number since 1970, in steps

    public static Curve Of(Sample[] hour, long now, int seconds)
    {
        int step = Math.Max(1, seconds / Pieces), n = seconds / step;
        var c = new Curve { Step = step, Last = now / step, Cpu = new float[n], Memory = new float[n], Gpu = new float[n] };
        var count = new int[n];
        foreach (Sample s in hour)
        {
            long at = n - 1 - (c.Last - s.Second / step);
            if (s.Second == 0 || at < 0 || at >= n) continue;
            c.Cpu[at] += s.Cpu; c.Memory[at] += s.Memory; c.Gpu[at] += s.Gpu; count[at]++;
        }
        for (int i = 0; i < n; i++) { c.Cpu[i] /= count[i]; c.Memory[i] /= count[i]; c.Gpu[i] /= count[i]; }   // 0 / 0 is NaN, as wanted
        return c;
    }

    public DateTime Time(int piece) { return History.Time((Last - (Cpu.Length - 1 - piece)) * Step); }
}

public class Graph : FrameworkElement
{
    static readonly Brush ink = Frozen(0xFF, 0x8E, 0x96, 0xA6), cross = Frozen(0xFF, 0xC9, 0xCE, 0xDA), ground = Frozen(0xFF, 0x14, 0x16, 0x1B);
    static readonly Pen grid = Frozen(new Pen(Frozen(0xFF, 0x26, 0x2A, 0x33), 1)), foot = Frozen(new Pen(Frozen(0xFF, 0x44, 0x4B, 0x5A), 1)), hair = Frozen(new Pen(cross, 1)), ring = Frozen(new Pen(ground, 2));
    public const double Gutter = 38;   // for the scale's numbers

    float[] values = new float[0];
    int step = 1, hover = -1;

    static Brush Frozen(byte a, byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromArgb(a, r, g, b)); x.Freeze(); return x; }
    static Pen Frozen(Pen p) { p.Freeze(); return p; }

    public void Show(float[] values, int step, int hover) { this.values = values; this.step = step; this.hover = hover; InvalidateVisual(); }

    double X(int i) { return Gutter + (values.Length < 2 ? 0 : (ActualWidth - Gutter - 4) * i / (values.Length - 1)); }
    double Y(double percent) { return 5 + (ActualHeight - 10) * (1 - percent / 100); }

    /// The piece under this place of the mouse, -1 beside the plot.
    public int At(double x) { return values.Length < 2 || x < Gutter - 4 ? -1 : Math.Max(0, Math.Min(values.Length - 1, (int)Math.Round((x - Gutter) / (ActualWidth - Gutter - 4) * (values.Length - 1)))); }

    protected override void OnRender(DrawingContext d)
    {
        double w = ActualWidth, h = ActualHeight;
        Paint();
        d.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));   // so that the mouse is seen everywhere
        foreach (int p in new[] { 100, 50, 0 })
        {
            double y = Math.Round(Y(p)) + 0.5;
            d.DrawLine(p == 0 ? foot : grid, new Point(Gutter, y), new Point(w - 4, y));
            var t = new FormattedText(p == 100 ? "100 %" : p.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, ink, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            d.DrawText(t, new Point(Gutter - 6 - t.Width, y - t.Height / 2));
        }
        // A sample that is missing here and there is no gap; three seconds without one are.
        int bridge = Math.Max(1, 3 / step), last = -1, from = -1;
        for (int i = 0; i <= values.Length; i++)
        {
            bool there = i < values.Length && !float.IsNaN(values[i]) && values[i] >= 0;
            if (there && last >= 0 && i - last > bridge || i == values.Length) { if (from >= 0) Piece(d, from, last); from = -1; }
            if (!there) continue;
            if (from < 0) from = i;
            last = i;
        }
        if (hover < 0 || hover >= values.Length) return;
        double x = Math.Round(X(hover)) + 0.5;
        d.DrawLine(hair, new Point(x, Y(100)), new Point(x, Y(0)));
        if (values[hover] >= 0) d.DrawEllipse(line, ring, new Point(X(hover), Y(values[hover])), 5, 5);
    }

    // Green to red by height: the percent a place of the plot stands for, not the curve, decides its colour.
    static readonly double[] marks = { 0, 40, 65, 85, 95, 100 };
    static readonly Color[] colours = { Color.FromRgb(0x0A, 0xAC, 0x23), Color.FromRgb(0x0A, 0xAC, 0x23), Color.FromRgb(0xFB, 0xB3, 0x15), Color.FromRgb(0xF1, 0x8A, 0x59), Color.FromRgb(0xDC, 0x3C, 0x3D), Color.FromRgb(0xDC, 0x3C, 0x3D) };

    Brush line, wash;
    Pen stroke;
    double painted;   // the height the brushes were made for

    void Paint()
    {
        if (painted == ActualHeight) return;
        painted = ActualHeight;
        line = Scale(0xFF); wash = Scale(0x38);
        stroke = Frozen(new Pen(line, 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
    }

    Brush Scale(byte alpha)
    {
        var b = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, Y(0)), EndPoint = new Point(0, Y(100)) };
        for (int i = 0; i < marks.Length; i++) b.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, colours[i].R, colours[i].G, colours[i].B), marks[i] / 100));
        b.Freeze();
        return b;
    }

    void Piece(DrawingContext d, int from, int to)
    {
        var known = Enumerable.Range(from, to - from + 1).Where(i => values[i] >= 0).Select(i => new Point(X(i), Y(values[i]))).ToList();   // NaN >= 0 is false
        if (known.Count == 1) { d.DrawEllipse(line, null, known[0], 1.5, 1.5); return; }
        StreamGeometry area = new StreamGeometry(), curve = new StreamGeometry();
        using (var g = area.Open())
        {
            g.BeginFigure(new Point(known[0].X, Y(0)), true, true);
            g.PolyLineTo(known, false, false);
            g.LineTo(new Point(known[known.Count - 1].X, Y(0)), false, false);
        }
        using (var g = curve.Open()) { g.BeginFigure(known[0], false, false); g.PolyLineTo(known.Skip(1).ToList(), true, true); }
        area.Freeze(); curve.Freeze();
        d.DrawGeometry(wash, null, area);
        d.DrawGeometry(null, stroke, curve);
    }
}
