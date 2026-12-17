using System.Windows;
using System.Windows.Media;

namespace GameLobby;

/// <summary>Local artwork shared by the roster, messages and network diagram.</summary>
public sealed class Avatar : FrameworkElement
{
    public static readonly DependencyProperty NameKeyProperty = DependencyProperty.Register(
        nameof(NameKey), typeof(string), typeof(Avatar),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    public string NameKey { get => (string)GetValue(NameKeyProperty); set => SetValue(NameKeyProperty, value); }

    private static readonly Drawing[] Faces = [CreateFace(Fox), CreateFace(Panda), CreateFace(Bunny)];

    protected override void OnRender(DrawingContext context)
    {
        // Avoid the per-process randomization of string.GetHashCode. Decorations are
        // intentionally not unique and are never used to identify a device.
        uint key = 0;
        foreach (char ch in NameKey ?? "") key = unchecked(key * 127) ^ ch;
        double size = Math.Min(RenderSize.Width, RenderSize.Height);
        context.PushTransform(new TranslateTransform((RenderSize.Width - size) / 2, (RenderSize.Height - size) / 2));
        context.PushTransform(new ScaleTransform(size / 64, size / 64));
        context.DrawDrawing(Faces[key % Faces.Length]);
        context.Pop();
        context.Pop();
    }

    private static Drawing CreateFace(Action<DrawingContext> draw)
    {
        var face = new DrawingGroup { ClipGeometry = new EllipseGeometry(new Point(32, 32), 32, 32) };
        using (var dc = face.Open()) draw(dc);
        face.Freeze();
        return face;
    }

    private static Color ColorOf(string value) => (Color)ColorConverter.ConvertFromString(value);
    private static Brush Paint(string value) => new SolidColorBrush(ColorOf(value));
    private static Brush Highlight(string light, string medium, string shade, double y) =>
        new RadialGradientBrush
        {
            Center = new Point(.45, y), GradientOrigin = new Point(.45, y), RadiusX = .86, RadiusY = .86,
            GradientStops = { new(ColorOf(light), 0), new(ColorOf(medium), .63), new(ColorOf(shade), 1) }
        };

    private static void Background(DrawingContext dc, string light, string shade) =>
        dc.DrawRectangle(new LinearGradientBrush(ColorOf(light), ColorOf(shade), new Point(), new Point(.2, 1)),
            null, new Rect(0, 0, 64, 64));

    private static void Fill(DrawingContext dc, Brush brush, string data) => dc.DrawGeometry(brush, null, Geometry.Parse(data));

    private static void Stroke(DrawingContext dc, string color, double thickness, string data) =>
        dc.DrawGeometry(null, new Pen(Paint(color), thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
            Geometry.Parse(data));

    private static void Expression(DrawingContext dc)
    {
        foreach (int side in new[] { -1, 1 })
        {
            dc.DrawEllipse(Paint("#242335"), null, new Point(32 + side * 9, 35), 2.55, 3.6);
            dc.DrawEllipse(Brushes.White, null, new Point(31.4 + side * 9, 33.8), .94, .94);
            dc.DrawEllipse(Paint("#88FF8181"), null, new Point(32 + side * 15.1, 40.6), 4.2, 2.3);
        }
        Fill(dc, Paint("#312339"), "M28.6 39.6 C28.6 37.5 35.4 37.5 35.4 39.6 Q32 44.4 28.6 39.6");
        Stroke(dc, "#462C31", 1.5, "M32 41 v1.8 q-2.7 3.7 -5.1 .6 M32 42.8 q2.7 3.7 5.1 .6");
    }

    private static void Fox(DrawingContext dc)
    {
        Background(dc, "#B4DCFF", "#5D94FA");
        var fur = Highlight("#FFDB8C", "#FF9D43", "#D55A15", .1);
        Fill(dc, Paint("#DF7025"), "M15 59 Q17 45 32 45 T49 59 Q32 69 15 59");
        Fill(dc, Paint("#FFF4DF"), "M22 52 Q32 47 42 52 L38 63 H26 Z");
        Fill(dc, fur, "M11 30 Q6 5 14 9 Q22 12 27 20 H37 Q44 10 51 9 Q57 7 53 30");
        Fill(dc, Paint("#9C4928"), "M14 27 Q10 8 22 21 M50 27 Q54 8 42 21");
        Fill(dc, fur, "M9 36 Q12 16 32 16 T55 36 C60 57 5 57 9 36");
        Fill(dc, Paint("#FFF3DE"), "M9 35 Q20 33 26 38 C28 34 36 34 38 38 Q46 33 55 35 C59 59 4 59 9 35");
        Stroke(dc, "#FFF0D3", 3, "M20 28 L24 27 M40 27 L44 28");
        Expression(dc);
        Fill(dc, Paint("#FA4B43"), "M24 55 l8 4 8 -4 v8 l-8 -3 -8 3 Z");
    }

    private static Brush Snow() => Highlight("#FFFFFF", "#FAF7F2", "#D3CADD", .3);

    private static void Panda(DrawingContext dc)
    {
        Background(dc, "#9CE7DD", "#3CAAA8");
        var coal = Highlight("#414968", "#292F50", "#171C36", .1);
        Fill(dc, coal, "M14 58 Q18 44 32 44 T50 58 Q32 70 14 58");
        dc.DrawEllipse(coal, null, new Point(16, 20), 9, 9);
        dc.DrawEllipse(coal, null, new Point(48, 20), 9, 9);
        Fill(dc, Snow(), "M8 36 C9 22 18 15 32 15 S55 22 56 36 C57 59 7 59 8 36");
        foreach (int side in new[] { -1, 1 })
        {
            int x = 32 + side * 11;
            dc.PushTransform(new RotateTransform(-32 * side, x, 34));
            dc.DrawEllipse(coal, null, new Point(x, 34), 6.1, 8);
            dc.Pop();
        }
        Expression(dc);
        Fill(dc, Paint("#3C9C4B"), "M32 16 Q23 15 23 7 Q31 8 32 16 Q33 5 44 4 Q42 15 32 16");
        Stroke(dc, "#9FDF67", 1.6, "M32 16 Q35 8 43 5");
    }

    private static void Bunny(DrawingContext dc)
    {
        Background(dc, "#EADFFF", "#A08AE8");
        Fill(dc, Paint("#F99DA2"), "M17 59 Q18 46 32 46 T47 59 Q32 69 17 59");
        foreach (int side in new[] { -1, 1 })
        {
            int x = 32 + side * 10;
            dc.PushTransform(new RotateTransform(14 * side, x, 19));
            dc.DrawEllipse(Snow(), null, new Point(x, 19), 7, 15);
            dc.DrawEllipse(Paint("#FDA7B3"), null, new Point(x, 19), 3.7, 11);
            dc.Pop();
        }
        Fill(dc, Snow(), "M11 39 Q11 20 32 20 T53 39 C54 60 10 60 11 39");
        Expression(dc);
        Fill(dc, Paint("#F48490"), "M28 39 q4 -3 8 0 l-4 3 Z");
    }
}
