using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace LlamaLauncher.Controls;

/// <summary>A row of short LED-style segments, lit from the left. The last segments can be red.</summary>
public sealed class SegmentBar : Control
{
    public static readonly StyledProperty<int> CountProperty =
        AvaloniaProperty.Register<SegmentBar, int>(nameof(Count), 10);

    public static readonly StyledProperty<int> LitProperty =
        AvaloniaProperty.Register<SegmentBar, int>(nameof(Lit));

    public static readonly StyledProperty<int> RedZoneProperty =
        AvaloniaProperty.Register<SegmentBar, int>(nameof(RedZone));

    public static readonly StyledProperty<IBrush?> OnBrushProperty =
        AvaloniaProperty.Register<SegmentBar, IBrush?>(nameof(OnBrush), new SolidColorBrush(Color.Parse("#4FE0C8")));

    static SegmentBar()
    {
        AffectsRender<SegmentBar>(CountProperty, LitProperty, RedZoneProperty, OnBrushProperty);
    }

    public int Count { get => GetValue(CountProperty); set => SetValue(CountProperty, value); }
    public int Lit { get => GetValue(LitProperty); set => SetValue(LitProperty, value); }
    public int RedZone { get => GetValue(RedZoneProperty); set => SetValue(RedZoneProperty, value); }
    public IBrush? OnBrush { get => GetValue(OnBrushProperty); set => SetValue(OnBrushProperty, value); }

    private static readonly IBrush OffBrush = new SolidColorBrush(Color.Parse("#2A3750"));
    private static readonly IBrush RedOffBrush = new SolidColorBrush(Color.Parse("#5A2A2E"));
    private static readonly IBrush RedOnBrush = new SolidColorBrush(Color.Parse("#FF4D3D"));

    public override void Render(DrawingContext context)
    {
        var count = Math.Max(1, Count);
        const double gap = 3;
        var w = (Bounds.Width - gap * (count - 1)) / count;
        if (w <= 0) return;

        for (var i = 0; i < count; i++)
        {
            var inRed = i >= count - RedZone;
            var lit = i < Lit;
            var brush = lit ? (inRed ? RedOnBrush : OnBrush ?? OffBrush) : (inRed ? RedOffBrush : OffBrush);
            context.DrawRectangle(brush, null, new Rect(i * (w + gap), 0, w, Bounds.Height), 1, 1);
        }
    }
}

/// <summary>
/// The Garage fit bar: model weights, then KV cache, against the card's memory.
/// Anything past the card's capacity is drawn red.
/// </summary>
public sealed class FitBar : Control
{
    public static readonly StyledProperty<double> WeightsProperty =
        AvaloniaProperty.Register<FitBar, double>(nameof(Weights));

    public static readonly StyledProperty<double> CacheProperty =
        AvaloniaProperty.Register<FitBar, double>(nameof(Cache));

    public static readonly StyledProperty<double> CapacityProperty =
        AvaloniaProperty.Register<FitBar, double>(nameof(Capacity), 16);

    static FitBar()
    {
        AffectsRender<FitBar>(WeightsProperty, CacheProperty, CapacityProperty);
    }

    /// <summary>Weights plus overhead, in GB.</summary>
    public double Weights { get => GetValue(WeightsProperty); set => SetValue(WeightsProperty, value); }

    /// <summary>KV cache, in GB.</summary>
    public double Cache { get => GetValue(CacheProperty); set => SetValue(CacheProperty, value); }

    /// <summary>Card memory, in GB.</summary>
    public double Capacity { get => GetValue(CapacityProperty); set => SetValue(CapacityProperty, value); }

    private static readonly IBrush TrackBrush = new SolidColorBrush(Color.Parse("#151C2A"));
    private static readonly IBrush WeightsBrush = new SolidColorBrush(Color.Parse("#8EC2FF"));
    private static readonly IBrush CacheBrush = new SolidColorBrush(Color.Parse("#4FE0C8"));
    private static readonly IBrush OverBrush = new SolidColorBrush(Color.Parse("#FF4D3D"));

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        var h = bounds.Height;
        context.DrawRectangle(TrackBrush, null, bounds, h / 2, h / 2);

        var weights = Math.Max(0, double.IsNaN(Weights) ? 0 : Weights);
        var cache = Math.Max(0, double.IsNaN(Cache) ? 0 : Cache);
        var total = weights + cache;
        var capacity = Capacity > 0 ? Capacity : 16;
        var scale = Math.Max(capacity, total);
        if (scale <= 0) return;

        double X(double gb) => bounds.Width * gb / scale;

        using (context.PushClip(new RoundedRect(bounds, h / 2)))
        {
            context.DrawRectangle(WeightsBrush, null, new Rect(0, 0, X(weights), h));
            context.DrawRectangle(CacheBrush, null, new Rect(X(weights), 0, X(cache), h));
            if (total > capacity)
                context.DrawRectangle(OverBrush, null, new Rect(X(capacity), 0, X(total - capacity), h));
        }
    }
}

/// <summary>A small line chart of recent values, with an optional dashed "best" line and label.</summary>
public sealed class Sparkline : Control
{
    public static readonly StyledProperty<IReadOnlyList<double>?> ValuesProperty =
        AvaloniaProperty.Register<Sparkline, IReadOnlyList<double>?>(nameof(Values));

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<Sparkline, double>(nameof(Maximum), 80);

    public static readonly StyledProperty<double> BestProperty =
        AvaloniaProperty.Register<Sparkline, double>(nameof(Best), double.NaN);

    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<Sparkline, IBrush?>(nameof(Stroke), new SolidColorBrush(Color.Parse("#FFB020")));

    static Sparkline()
    {
        AffectsRender<Sparkline>(ValuesProperty, MaximumProperty, BestProperty, StrokeProperty);
    }

    /// <summary>Oldest first. Replace the list (don't mutate it) to redraw.</summary>
    public IReadOnlyList<double>? Values { get => GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }

    public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    public double Best { get => GetValue(BestProperty); set => SetValue(BestProperty, value); }

    public IBrush? Stroke { get => GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    private static readonly IBrush DimBrush = new SolidColorBrush(Color.Parse("#8C9BB4"));

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        const double top = 12; // room for the "best" label
        var max = Maximum > 0 ? Maximum : 1;
        double Y(double v) => top + (h - top - 2) * (1 - Math.Clamp(v / max, 0, 1));

        if (!double.IsNaN(Best) && Best > 0)
        {
            var label = new FormattedText("best " + Best.ToString("0.0", CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(GetValue(TextElement.FontFamilyProperty)), 9.5, DimBrush);
            var y = Y(Best);
            var dash = new Pen(DimBrush, 1, new DashStyle(new double[] { 2, 3 }, 0));
            context.DrawLine(dash, new Point(0, y), new Point(Math.Max(0, w - label.Width - 6), y));
            context.DrawText(label, new Point(w - label.Width, Math.Max(0, y - label.Height / 2)));
        }

        var values = Values;
        if (values is null || values.Count < 2) return;

        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            for (var i = 0; i < values.Count; i++)
            {
                var v = double.IsNaN(values[i]) ? 0 : values[i];
                var p = new Point(w * i / (values.Count - 1), Y(v));
                if (i == 0) g.BeginFigure(p, false);
                else g.LineTo(p);
            }
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(Stroke ?? DimBrush, 1.6, lineJoin: PenLineJoin.Round), geometry);
    }
}
