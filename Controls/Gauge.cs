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

    // Pens and tick labels don't change from frame to frame, so they are made once instead of on
    // every redraw (the dials redraw several times a second while a model runs). Shaping the label
    // text was most of the cost of a frame.
    private static readonly IPen MajorPen = new Pen(MajorTickBrush, 2);
    private static readonly IPen MinorPen = new Pen(MinorTickBrush, 1.2);
    private static readonly IPen GhostPen = new Pen(GhostBrush, 3);
    private static readonly IPen NeedlePen = new Pen(NeedleBrush, 4);
    private static readonly IPen TrackPen = ArcPen(TrackBrush, 14);
    private static readonly IPen RedPen = ArcPen(RedBrush, 4);
    private IPen? _fillPen;
    private IBrush? _fillPenBrush;

    private (double Max, double Minor, double LabelStep, FontFamily Font)? _labelKey;
    private readonly List<FormattedText?> _labels = [];

    private static IPen ArcPen(IBrush brush, double thickness) => new Pen(brush, thickness, lineCap: PenLineCap.Flat);

    public override void Render(DrawingContext context)
    {
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var r = Radius;
        var max = Maximum > 0 ? Maximum : 1;

        double Angle(double v) => StartAngle + (EndAngle - StartAngle) * Math.Clamp(v / max, 0, 1);

        context.DrawEllipse(FaceBrush, FacePen, center, r + 44, r + 44);
        DrawArc(context, center, r, StartAngle, EndAngle, TrackPen);

        if (!double.IsNaN(RedlineFrom))
            DrawArc(context, center, r + 12, Angle(RedlineFrom), EndAngle, RedPen);

        var value = Value;
        var hasValue = !double.IsNaN(value) && value > 0;
        if (hasValue)
        {
            var fill = Fill ?? Brushes.Orange;
            if (_fillPen is null || !ReferenceEquals(_fillPenBrush, fill))
            {
                _fillPen = ArcPen(fill, 14);
                _fillPenBrush = fill;
            }
            DrawArc(context, center, r, StartAngle, Angle(value), _fillPen);
        }

        // Ticks and labels.
        var minor = MinorStep > 0 ? MinorStep : max / 10;
        var labelStep = LabelStep > 0 ? LabelStep : max / 2;
        var steps = (int)Math.Round(max / minor);
        var font = GetValue(TextElement.FontFamilyProperty);
        var key = (max, minor, labelStep, font);
        if (_labelKey != key)
        {
            _labelKey = key;
            _labels.Clear();
            var typeface = new Typeface(font, FontStyle.Normal, FontWeight.Medium);
            for (var i = 0; i <= steps; i++)
            {
                var v = i * minor;
                _labels.Add(IsLabel(v, labelStep)
                    ? new FormattedText(v.ToString("0.##", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight, typeface, 12, LabelBrush)
                    : null);
            }
        }

        for (var i = 0; i <= steps; i++)
        {
            var v = i * minor;
            var a = Angle(v);
            var text = _labels[i];
            var isLabel = text is not null;
            context.DrawLine(isLabel ? MajorPen : MinorPen, Polar(center, r - 12, a), Polar(center, r - (isLabel ? 24 : 18), a));

            if (text is not null)
            {
                var p = Polar(center, r + 28, a);
                context.DrawText(text, new Point(p.X - text.Width / 2, p.Y - text.Height / 2));
            }
        }

        if (!double.IsNaN(Ghost) && Ghost > 0)
        {
            var a = Angle(Ghost);
            context.DrawLine(GhostPen, Polar(center, r - 9, a), Polar(center, r + 9, a));
        }

        if (ShowNeedle && hasValue)
        {
            var a = Angle(value);
            context.DrawLine(NeedlePen, Polar(center, r - 20, a), Polar(center, r + 3, a));
        }
    }

    /// <summary>Point at <paramref name="radius"/> and <paramref name="degrees"/> (0 = straight up, clockwise).</summary>
    private static Point Polar(Point c, double radius, double degrees)
    {
        var rad = degrees * Math.PI / 180;
        return new Point(c.X + radius * Math.Sin(rad), c.Y - radius * Math.Cos(rad));
    }

    private static bool IsLabel(double v, double labelStep) => Math.Abs(v / labelStep - Math.Round(v / labelStep)) < 1e-6;

    private static void DrawArc(DrawingContext ctx, Point c, double radius, double from, double to, IPen pen)
    {
        if (to - from < 0.05) return;

        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(Polar(c, radius, from), false);
            g.ArcTo(Polar(c, radius, to), new Size(radius, radius), 0, to - from > 180, SweepDirection.Clockwise);
            g.EndFigure(false);
        }
        ctx.DrawGeometry(null, pen, geometry);
    }
}
