using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace LlamaLauncher.Services;

/// <summary>One reading from nvidia-smi. Any value can be NaN when the driver reports [N/A].</summary>
public sealed record GpuSample(
    string Name,
    double LoadPercent,
    double MemoryUsedGb,
    double MemoryTotalGb,
    double TemperatureC,
    double PowerW,
    double PowerLimitW);

/// <summary>
/// Streams GPU load, memory, temperature and power from one long-running
/// <c>nvidia-smi --query-gpu ... -lms N</c> process, so there is no per-sample process
/// start-up cost. Works on Windows and Linux with an NVIDIA driver; on other hardware
/// <see cref="Available"/> stays false and no samples arrive.
/// </summary>
public sealed class GpuMonitor : IDisposable
{
    private const string Query =
        "name,utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw,power.limit";

    private Process? _process;
    private int _gpuIndex;
    private int _intervalMs = 1000; // passed to nvidia-smi as -lms on every (re)start
    private bool _disposed;

    /// <summary>Raised for each sample, on a background thread.</summary>
    public event Action<GpuSample>? SampleReceived;

    /// <summary>Raised once when nvidia-smi can't be started or stops, on a background thread.</summary>
    public event Action<string>? Unavailable;

    public bool Available { get; private set; }

    public void Start(int gpuIndex, int intervalMs)
    {
        _gpuIndex = Math.Max(0, gpuIndex);
        _intervalMs = Math.Clamp(intervalMs, 250, 5000);
        Restart();
    }

    private void Restart()
    {
        StopProcess();
        if (_disposed) return;

        var psi = new ProcessStartInfo
        {
            FileName = "nvidia-smi",
            Arguments = string.Create(CultureInfo.InvariantCulture,
                $"--query-gpu={Query} --format=csv,noheader,nounits -i {_gpuIndex} -lms {_intervalMs}"),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        try
        {
            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null && TryParse(e.Data, out var sample))
                {
                    Available = true;
                    SampleReceived?.Invoke(sample);
                }
            };
            process.ErrorDataReceived += (_, _) => { };
            process.Exited += (_, _) =>
            {
                if (_disposed || !ReferenceEquals(process, _process)) return;
                Available = false;
                Unavailable?.Invoke("nvidia-smi stopped");
            };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            Available = false;
            Unavailable?.Invoke("nvidia-smi not found");
        }
    }

    /// <summary>Parses one CSV line such as "NVIDIA GeForce RTX 5060 Ti, 97, 14950, 16311, 61, 142.31, 180.00".</summary>
    public static bool TryParse(string line, out GpuSample sample)
    {
        sample = null!;
        var parts = line.Split(',');
        if (parts.Length < 7) return false;

        // The GPU name can't contain commas in practice, but take the last six fields to be safe.
        var n = parts.Length;
        var name = string.Join(",", parts[..(n - 6)]).Trim();

        static double Num(string s)
        {
            s = s.Trim();
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
        }

        var memUsedMb = Num(parts[n - 5]);
        var memTotalMb = Num(parts[n - 4]);
        if (double.IsNaN(memTotalMb)) return false;

        sample = new GpuSample(
            name,
            Num(parts[n - 6]),
            memUsedMb / 1024.0,
            memTotalMb / 1024.0,
            Num(parts[n - 3]),
            Num(parts[n - 2]),
            Num(parts[n - 1]));
        return true;
    }

    private void StopProcess()
    {
        var p = _process;
        _process = null;
        if (p is null) return;
        try
        {
            if (!p.HasExited)
            {
                // Whole tree, and wait briefly, so a restart never leaves a second
                // nvidia-smi streaming in the background.
                p.Kill(entireProcessTree: true);
                p.WaitForExit(2000);
            }
        }
        catch (Exception)
        {
            // Already gone.
        }
        finally
        {
            p.Dispose();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        StopProcess();
    }
}
