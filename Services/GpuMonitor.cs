using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace LlamaLauncher.Services;

/// <summary>One reading for one GPU from nvidia-smi. Any value can be NaN when the driver reports [N/A].</summary>
/// <param name="Index">nvidia-smi GPU number (PCI bus order, 0 is the first card).</param>
public sealed record GpuSample(
    int Index,
    string Name,
    double LoadPercent,
    double MemoryUsedGb,
    double MemoryTotalGb,
    double TemperatureC,
    double PowerW,
    double PowerLimitW);

/// <summary>
/// Streams load, memory, temperature and power for every GPU from one long-running
/// <c>nvidia-smi --query-gpu ... -lms N</c> process (one line per GPU per interval), so there is no per-sample process
/// start-up cost. Works on Windows and Linux with an NVIDIA driver; on other hardware
/// <see cref="Available"/> stays false and no samples arrive.
/// </summary>
public sealed class GpuMonitor : IDisposable
{
    private const string Query =
        "index,name,utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw,power.limit";

    /// <summary>How long to wait before trying nvidia-smi again after it failed or stopped.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private Process? _process;
    private Timer? _retry;
    private int _intervalMs = 1000; // passed to nvidia-smi as -lms on every (re)start
    private volatile bool _disposed;

    /// <summary>Raised for each sample (one per GPU per interval), on a background thread.</summary>
    public event Action<GpuSample>? SampleReceived;

    /// <summary>
    /// Raised when nvidia-smi can't be started or stops, on a background thread. The monitor
    /// keeps retrying every 30 s (a driver hiccup, or a driver installed after launch), and
    /// <see cref="SampleReceived"/> resumes when it works again.
    /// </summary>
    public event Action<string>? Unavailable;

    public bool Available { get; private set; }

    public void Start(int intervalMs)
    {
        _intervalMs = Math.Clamp(intervalMs, 250, 5000);
        Restart();
    }

    private void Restart()
    {
        lock (_gate)
        {
            RestartLocked();
        }
    }

    private void RestartLocked()
    {
        CancelRetry();
        StopProcess();
        if (_disposed) return;

        var psi = new ProcessStartInfo
        {
            FileName = "nvidia-smi",
            Arguments = string.Create(CultureInfo.InvariantCulture,
                $"--query-gpu={Query} --format=csv,noheader,nounits -lms {_intervalMs}"),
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
                // Lines still buffered from a process that was replaced are ignored.
                if (!ReferenceEquals(process, _process)) return;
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
                ScheduleRetry();
            };
            // Set before Start: an nvidia-smi that fails at once (no driver) can exit, and raise
            // Exited, before Start returns; that exit must still be reported and retried.
            _process = process;
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            if (_process is { } failed)
            {
                _process = null;
                failed.Dispose();
            }
            Available = false;
            Unavailable?.Invoke("nvidia-smi not found");
            ScheduleRetry();
        }
    }

    private void ScheduleRetry()
    {
        lock (_gate)
        {
            if (_disposed) return;
            CancelRetry();
            _retry = new Timer(_ => Restart(), null, RetryDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void CancelRetry()
    {
        _retry?.Dispose();
        _retry = null;
    }

    /// <summary>Parses one CSV line such as "0, NVIDIA GeForce RTX 5060 Ti, 97, 14950, 16311, 61, 142.31, 180.00".</summary>
    public static bool TryParse(string line, out GpuSample sample)
    {
        sample = null!;
        var parts = line.Split(',');
        if (parts.Length < 8) return false;
        if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) || index < 0)
            return false;

        // The GPU name can't contain commas in practice, but take the last six fields to be safe.
        var n = parts.Length;
        var name = string.Join(",", parts[1..(n - 6)]).Trim();

        static double Num(string s)
        {
            s = s.Trim();
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
        }

        var memUsedMb = Num(parts[n - 5]);
        var memTotalMb = Num(parts[n - 4]);
        if (double.IsNaN(memTotalMb)) return false;

        sample = new GpuSample(
            index,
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
        lock (_gate)
        {
            _disposed = true;
            CancelRetry();
            StopProcess();
        }
    }
}
