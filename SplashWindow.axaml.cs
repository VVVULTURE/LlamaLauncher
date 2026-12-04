using System;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Threading;

namespace LlamaLauncher;

/// <summary>
/// Startup splash: the llama wearing the app icon's face crouches on a launch pad and is
/// launched across the window, leaving a trail, with the program name along the bottom.
/// Raises <see cref="Finished"/> when the animation ends (or when the splash is clicked).
/// </summary>
public partial class SplashWindow : Window
{
    // Timeline, in seconds.
    private const double TitleFadeStart = 0.10;
    private const double TitleFadeTime = 0.50;
    private const double CrouchStart = 0.25;
    private const double LaunchAt = 0.60;
    private const double FlightTime = 1.25;
    private const double EndAt = 2.25;

    // Llama geometry (units of the Llama canvas in SplashWindow.axaml).
    private const double LlamaScale = 0.9;
    private const double OriginX = 170 * 0.5;           // RenderTransformOrigin 50%,60%
    private const double OriginY = 196 * 0.6;
    private const double FeetBelowOrigin = 194 - OriginY;

    // Flight path, in window pixels.
    private const double PadTop = 316;
    private const double StartX = 105;
    private const double TravelX = 560;                 // ends well past the right edge
    private const double ApexY = 150;
    private const double ApexAt = 0.55;                 // fraction of the flight

    private const int TrailCount = 28;
    private const double TrailLife = 0.45;
    private const double TrailEvery = 0.022;

    private readonly Stopwatch _clock = new();
    private readonly DispatcherTimer _timer;

    private readonly Canvas _stage;
    private readonly Canvas _llama;
    private readonly ScaleTransform _llamaScale = new(LlamaScale, LlamaScale);
    private readonly RotateTransform _llamaRotate = new(0);
    private readonly RotateTransform _nearFront = new(0);
    private readonly RotateTransform _farFront = new(0);
    private readonly RotateTransform _nearBack = new(0);
    private readonly RotateTransform _farBack = new(0);
    private readonly RotateTransform _leftEar = new(-26);
    private readonly RotateTransform _rightEar = new(26);
    private readonly TextBlock _title;
    private readonly TranslateTransform _titleShift = new(0, 10);
    private readonly Ellipse[] _puffs;

    private readonly Ellipse[] _trail = new Ellipse[TrailCount];
    private readonly double[] _trailBorn = new double[TrailCount];
    private readonly double[] _trailX = new double[TrailCount];
    private readonly double[] _trailY = new double[TrailCount];
    private int _trailNext;
    private double _lastSpawn = double.NegativeInfinity;

    private bool _finished;

    /// <summary>Raised once, when the splash is done and the main window should open.</summary>
    public event EventHandler? Finished;

    public SplashWindow()
    {
        InitializeComponent();

        _stage = Get<Canvas>("Stage");
        _llama = Get<Canvas>("Llama");
        _title = Get<TextBlock>("TitleText");
        _puffs = new[] { Get<Ellipse>("Puff1"), Get<Ellipse>("Puff2"), Get<Ellipse>("Puff3") };

        var llamaTransform = new TransformGroup();
        llamaTransform.Children.Add(_llamaScale);
        llamaTransform.Children.Add(_llamaRotate);
        _llama.RenderTransform = llamaTransform;

        Get<Rectangle>("NearFrontLeg").RenderTransform = _nearFront;
        Get<Rectangle>("FarFrontLeg").RenderTransform = _farFront;
        Get<Rectangle>("NearBackLeg").RenderTransform = _nearBack;
        Get<Rectangle>("FarBackLeg").RenderTransform = _farBack;
        Get<Ellipse>("LeftEar").RenderTransform = _leftEar;
        Get<Ellipse>("RightEar").RenderTransform = _rightEar;
        _title.RenderTransform = _titleShift;

        // Trail dots sit behind the llama.
        var trailBrush = new SolidColorBrush(Color.FromRgb(0x4F, 0xE0, 0xC8));
        var llamaIndex = _stage.Children.IndexOf(_llama);
        for (var i = 0; i < TrailCount; i++)
        {
            _trail[i] = new Ellipse { Fill = trailBrush, Opacity = 0, IsHitTestVisible = false };
            _trailBorn[i] = double.NegativeInfinity;
            _stage.Children.Insert(llamaIndex + i, _trail[i]);
        }

        Render(0);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        _timer.Tick += OnTick;

        Opened += (_, _) =>
        {
            _clock.Start();
            _timer.Start();
        };
        Closed += (_, _) => _timer.Stop();

        // Click anywhere to skip.
        PointerPressed += (_, _) => Finish();
    }

    private T Get<T>(string name) where T : Control
        => this.FindControl<T>(name) ?? throw new InvalidOperationException($"SplashWindow is missing '{name}'.");

    private void OnTick(object? sender, EventArgs e)
    {
        var t = _clock.Elapsed.TotalSeconds;
        Render(t);
        if (t >= EndAt)
            Finish();
    }

    private void Finish()
    {
        if (_finished)
            return;
        _finished = true;
        _timer.Stop();

        if (Finished is null)
            Close();
        else
            Finished.Invoke(this, EventArgs.Empty);
    }

    private void Render(double t)
    {
        RenderTitle(t);
        RenderLlama(t);
        RenderPuffs(t);
        RenderTrail(t);
    }

    private void RenderTitle(double t)
    {
        var p = EaseOut(Clamp01((t - TitleFadeStart) / TitleFadeTime));
        _title.Opacity = p;
        _titleShift.Y = 10 * (1 - p);
    }

    private void RenderLlama(double t)
    {
        double cx = StartX, cy, sx = 1, sy = 1, angle = 0;
        double front = 0, back = 0, ear = 0;

        if (t < LaunchAt)
        {
            if (t < CrouchStart)
            {
                // Waiting on the pad: a little breathing bob.
                sy = 1 + 0.015 * Math.Sin(t * 14);
            }
            else
            {
                // Crouch, lean back, wind up.
                var p = Clamp01((t - CrouchStart) / (LaunchAt - CrouchStart));
                var e = p * p;
                sy = 1 - 0.22 * e;
                sx = 1 + 0.10 * e;
                angle = -6 * e;
                front = -12 * e;
                back = 12 * e;
                ear = 8 * e;
            }

            // Keep the hooves planted on the pad while squashing.
            cy = PadTop - FeetBelowOrigin * LlamaScale * sy;
        }
        else
        {
            // Ballistic arc: straight-line speed across, parabola up to the apex and down.
            var u = (t - LaunchAt) / FlightTime;
            var startY = PadTop - FeetBelowOrigin * LlamaScale;
            var k = (startY - ApexY) / (ApexAt * ApexAt);

            cx = StartX + TravelX * u;
            cy = ApexY + k * (u - ApexAt) * (u - ApexAt);

            // Point along the path (softened), stretched right after launch.
            var slope = 2 * k * (u - ApexAt) / TravelX;
            angle = 0.75 * Math.Atan(slope) * 180 / Math.PI;
            var stretch = Math.Max(0, 1 - u / 0.25);
            sx = 1 + 0.18 * stretch;
            sy = 1 - 0.12 * stretch;

            // Superman pose: front legs reach forward, back legs trail, ears flap.
            var tuck = EaseOut(Clamp01(u / 0.15));
            var flutter = Math.Sin(t * 30);
            front = -55 * tuck + 5 * flutter;
            back = 55 * tuck - 5 * flutter;
            ear = 10 * Math.Sin(t * 28);

            SpawnTrail(t, cx, cy, angle);
        }

        _llamaScale.ScaleX = LlamaScale * sx;
        _llamaScale.ScaleY = LlamaScale * sy;
        _llamaRotate.Angle = angle;
        Canvas.SetLeft(_llama, cx - OriginX);
        Canvas.SetTop(_llama, cy - OriginY);

        _nearFront.Angle = front;
        _farFront.Angle = front * 0.8;
        _nearBack.Angle = back;
        _farBack.Angle = back * 0.8;
        _leftEar.Angle = -26 + ear;
        _rightEar.Angle = 26 - ear;
    }

    private void RenderPuffs(double t)
    {
        double[] centerX = { 100, 132, 72 };
        double[] centerY = { 314, 318, 318 };
        double[] reach = { 1.0, 0.8, 0.7 };

        var p = (t - LaunchAt) / 0.55;
        for (var i = 0; i < _puffs.Length; i++)
        {
            var puff = _puffs[i];
            if (p < 0 || p > 1)
            {
                puff.Opacity = 0;
                continue;
            }

            var r = 6 + 34 * reach[i] * EaseOut(p);
            puff.Width = r * 2;
            puff.Height = r * 2;
            Canvas.SetLeft(puff, centerX[i] - r);
            Canvas.SetTop(puff, centerY[i] - r);
            puff.Opacity = 0.5 * (1 - p);
        }
    }

    private void SpawnTrail(double t, double cx, double cy, double angleDegrees)
    {
        if (t - _lastSpawn < TrailEvery)
            return;
        _lastSpawn = t;

        // Drop the dot behind the llama's rump, following its tilt.
        var a = angleDegrees * Math.PI / 180;
        var i = _trailNext;
        _trailNext = (_trailNext + 1) % TrailCount;
        _trailBorn[i] = t;
        _trailX[i] = cx - 62 * Math.Cos(a);
        _trailY[i] = cy - 62 * Math.Sin(a) + 6;
    }

    private void RenderTrail(double t)
    {
        for (var i = 0; i < TrailCount; i++)
        {
            var dot = _trail[i];
            var age = (t - _trailBorn[i]) / TrailLife;
            if (age < 0 || age > 1)
            {
                dot.Opacity = 0;
                continue;
            }

            var size = 2 + 12 * (1 - age);
            dot.Width = size;
            dot.Height = size;
            Canvas.SetLeft(dot, _trailX[i] - size / 2);
            Canvas.SetTop(dot, _trailY[i] - size / 2);
            dot.Opacity = 0.75 * (1 - age);
        }
    }

    private static double Clamp01(double v) => v < 0 ? 0 : v > 1 ? 1 : v;

    private static double EaseOut(double p) => 1 - (1 - p) * (1 - p);
}
