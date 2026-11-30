using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace LlamaLauncher.Controls;

/// <summary>
/// A round instrument-cluster dial: a 250 degree track with ticks and labels, a filled
/// sweep up to <see cref="Value"/>, an optional red zone, a "ghost" tick showing the last
/// value, and a short needle. The numeric readout is a separate TextBlock laid over it.
/// Size the control to (Radius + 44) * 2 square.
/// </summary>
public sealed class Gauge : Control
{
    private const double StartAngle = -125;
    private const double EndAngle = 125;

    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<Gauge, double>(nameof(Value), double.NaN);

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<Gauge, double>(nameof(Maximum), 100);

    public static readonly StyledProperty<double> GhostProperty =
        AvaloniaProperty.Register<Gauge, double>(nameof(Ghost), double.NaN);

    public static readonly StyledProperty<double> RedlineFromProperty =
        AvaloniaProperty.Register<Gauge, double>(nameof(RedlineFrom), double.NaN);

    public static readonly StyledProperty<double> RadiusProperty =
        AvaloniaProperty.Register<Gauge, double>(nameof(Radius), 100);

    public static readonly StyledProperty<double> MinorStepProperty =
        AvaloniaProperty.Register<Gauge, double>(nameof(MinorStep), 10);

    public static readonly StyledProperty<double> LabelStepProperty =
        AvaloniaProperty.Register<Gauge, double>(nameof(LabelStep), 50);

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<Gauge, IBrush?>(nameof(Fill), new SolidColorBrush(Color.Parse("#FFB020")));

    public static readonly StyledProperty<bool> ShowNeedleProperty =
        AvaloniaProperty.Register<Gauge, bool>(nameof(ShowNeedle), true);

    static Gauge()
    {
        AffectsRender<Gauge>(ValueProperty, MaximumProperty, GhostProperty, RedlineFromProperty, RadiusProperty,
            MinorStepProperty, LabelStepProperty, FillProperty, ShowNeedleProperty);
    }

    /// <summary>Current value. NaN (or 0) draws an empty dial.</summary>
    public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    /// <summary>A grey tick marking a previous value (the last request while idle). NaN hides it.</summary>
    public double Ghost { get => GetValue(GhostProperty); set => SetValue(GhostProperty, value); }

    /// <summary>Start of a thin red band on the outer edge. NaN hides it.</summary>
    public double RedlineFrom { get => GetValue(RedlineFromProperty); set => SetValue(RedlineFromProperty, value); }

    /// <summary>Radius of the track centre line.</summary>
    public double Radius { get => GetValue(RadiusProperty); set => SetValue(RadiusProperty, value); }

    public double MinorStep { get => GetValue(MinorStepProperty); set => SetValue(MinorStepProperty, value); }

    /// <summary>Spacing of the labelled, longer ticks.</summary>
    public double LabelStep { get => GetValue(LabelStepProperty); set => SetValue(LabelStepProperty, value); }

    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }

    public bool ShowNeedle { get => GetValue(ShowNeedleProperty); set => SetValue(ShowNeedleProperty, value); }

    private static readonly IBrush FaceBrush = new SolidColorBrush(Color.Parse("#151C2A"));
    private static readonly IPen FacePen = new Pen(new SolidColorBrush(Color.Parse("#2B3851")), 1.5);
    private static readonly IBrush TrackBrush = new SolidColorBrush(Color.Parse("#2A3750"));
    private static readonly IBrush RedBrush = new SolidColorBrush(Color.Parse("#FF4D3D"));
    private static readonly IBrush MajorTickBrush = new SolidColorBrush(Color.Parse("#C3CFE2"));
    private static readonly IBrush MinorTickBrush = new SolidColorBrush(Color.Parse("#4D5D7A"));
    private static readonly IBrush LabelBrush = new SolidColorBrush(Color.Parse("#8C9BB4"));
    private static readonly IBrush GhostBrush = new SolidColorBrush(Color.Parse("#6E7E99"));
    private static readonly IBrush NeedleBrush = Brushes.White;

    public override void Render(DrawingContext context)
    {
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var r = Radius;
        var max = Maximum > 0 ? Maximum : 1;

        double Angle(double v) => StartAngle + (EndAngle - StartAngle) * Math.Clamp(v / max, 0, 1);

        context.DrawEllipse(FaceBrush, FacePen, center, r + 44, r + 44);
        DrawArc(context, center, r, StartAngle, EndAngle, TrackBrush, 14);

        if (!double.IsNaN(RedlineFrom))
            DrawArc(context, center, r + 12, Angle(RedlineFrom), EndAngle, RedBrush, 4);

        var value = Value;
        var hasValue = !double.IsNaN(value) && value > 0;
        if (hasValue)
            DrawArc(context, center, r, StartAngle, Angle(value), Fill ?? Brushes.Orange, 14);

        // Ticks and labels.
        var minor = MinorStep > 0 ? MinorStep : max / 10;
        var labelStep = LabelStep > 0 ? LabelStep : max / 2;
        var typeface = new Typeface(GetValue(TextElement.FontFamilyProperty), FontStyle.Normal, FontWeight.Medium);
        var majorPen = new Pen(MajorTickBrush, 2);
        var minorPen = new Pen(MinorTickBrush, 1.2);

        var steps = (int)Math.Round(max / minor);
        for (var i = 0; i <= steps; i++)
        {
            var v = i * minor;
            var a = Angle(v);
            var isLabel = Math.Abs(v / labelStep - Math.Round(v / labelStep)) < 1e-6;
            context.DrawLine(isLabel ? majorPen : minorPen, Polar(center, r - 12, a), Polar(center, r - (isLabel ? 24 : 18), a));

            if (isLabel)
            {
                var text = new FormattedText(v.ToString("0.##", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, typeface, 12, LabelBrush);
                var p = Polar(center, r + 28, a);
                context.DrawText(text, new Point(p.X - text.Width / 2, p.Y - text.Height / 2));
            }
        }

        if (!double.IsNaN(Ghost) && Ghost > 0)
        {
            var a = Angle(Ghost);
            context.DrawLine(new Pen(GhostBrush, 3), Polar(center, r - 9, a), Polar(center, r + 9, a));
        }

        if (ShowNeedle && hasValue)
        {
            var a = Angle(value);
            context.DrawLine(new Pen(NeedleBrush, 4), Polar(center, r - 20, a), Polar(center, r + 3, a));
        }
    }

    /// <summary>Point at <paramref name="radius"/> and <paramref name="degrees"/> (0 = straight up, clockwise).</summary>
    private static Point Polar(Point c, double radius, double degrees)
    {
        var rad = degrees * Math.PI / 180;
        return new Point(c.X + radius * Math.Sin(rad), c.Y - radius * Math.Cos(rad));
    }

    private static void DrawArc(DrawingContext ctx, Point c, double radius, double from, double to, IBrush brush, double thickness)
    {
        if (to - from < 0.05) return;

        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(Polar(c, radius, from), false);
            g.ArcTo(Polar(c, radius, to), new Size(radius, radius), 0, to - from > 180, SweepDirection.Clockwise);
            g.EndFigure(false);
        }
        ctx.DrawGeometry(null, new Pen(brush, thickness, lineCap: PenLineCap.Flat), geometry);
    }
}
