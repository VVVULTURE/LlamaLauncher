using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using LlamaLauncher.Controls;
using Xunit;
using Xunit.Abstractions;

namespace LlamaLauncher.Tests;

/// <summary>
/// Renders the speed gauge offscreen. Saves reference frames (so a change can be proved to draw the
/// same pixels) and reports time and memory allocated per frame.
/// </summary>
public class GaugeRenderBenchTests(ITestOutputHelper output)
{
    [AvaloniaFact]
    public void Gauge_RendersSamePixels_AndReportsCost()
    {
        var gauge = new Gauge { Width = 388, Height = 388, Radius = 150, Maximum = 120, MinorStep = 5, LabelStep = 20, Ghost = 40 };
        gauge.Measure(new Size(388, 388));
        gauge.Arrange(new Rect(0, 0, 388, 388));
        using var bmp = new RenderTargetBitmap(new PixelSize(388, 388));

        // Set GAUGE_FRAMES_DIR to save reference frames, e.g. before and after a change to Gauge.Render,
        // then compare the two folders file by file: identical PNGs mean identical pixels.
        var framesRoot = Environment.GetEnvironmentVariable("GAUGE_FRAMES_DIR");
        foreach (var v in new[] { 0.0, 33.3, 87.5, 120.0 })
        {
            gauge.Value = v;
            bmp.Render(gauge);
            if (framesRoot is null) continue;
            var dir = Path.Combine(framesRoot, "gauge-frames");
            Directory.CreateDirectory(dir);
            bmp.Save(Path.Combine(dir, $"v{v:0.0}.png"));
        }

        for (var i = 0; i < 50; i++) { gauge.Value = i; bmp.Render(gauge); }   // warm up
        GC.Collect();
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        const int n = 1000;
        for (var i = 0; i < n; i++) { gauge.Value = i % 120; bmp.Render(gauge); }
        sw.Stop();
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        if (framesRoot is not null) output.WriteLine($"frames saved under {framesRoot}");
        output.WriteLine($"per frame: {sw.Elapsed.TotalMilliseconds / n:0.000} ms, {bytes / n / 1024.0:0.0} KB allocated");
    }
}
