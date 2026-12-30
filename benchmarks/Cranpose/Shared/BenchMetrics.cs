using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace PerfCompare;

/// <summary>
/// Tracks Cranpose launch environment variables and optional built-in timed measurement
/// (`PERF_RUN_SECONDS`) while preserving 100% compatibility with Cranpose `desktop.py`
/// (`PERF first_frame` and `PERF frozen frame=K`).
/// </summary>
public sealed class BenchMetrics
{
    private readonly long _processStartTimestamp = Stopwatch.GetTimestamp();
    private readonly List<double> _frameIntervalsMs = new(2048);
    private readonly Process? _process = OperatingSystem.IsBrowser() ? null : Process.GetCurrentProcess();
    private long _measureStartTimestamp;
    private long _lastFrameTimestamp;
    private TimeSpan _measureStartCpu;
    private long _measureStartAlloc;
    private bool _firstFrameLogged;
    private double _firstFrameSeconds;
    private int _measuredFrames;
    private bool _completed;

    public BenchMetrics(string framework, string scenario, int tier, int freeze, double runSeconds)
    {
        Framework = framework;
        Scenario = scenario;
        Tier = tier;
        Freeze = freeze;
        RunSeconds = runSeconds;
    }

    public string Framework { get; }
    public string Scenario { get; }
    public int Tier { get; }
    public int Freeze { get; }
    public double RunSeconds { get; }

    public static int ReadIntEnv(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    public static double ReadDoubleEnv(string name, double fallback) =>
        double.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    public static string ResolveAssetFolder(string envVar, string fallbackSubdir)
    {
        var env = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
            return Path.GetFullPath(env);

        var besideExe = Path.Combine(AppContext.BaseDirectory, fallbackSubdir);
        if (Directory.Exists(besideExe))
            return Path.GetFullPath(besideExe);

        return Path.GetFullPath(fallbackSubdir);
    }

    /// <summary>
    /// Records one rendered frame. Returns true if the timed benchmark has reached
    /// `PERF_RUN_SECONDS` and the application should emit summary and exit cleanly.
    /// </summary>
    public bool OnFrame(int frame, Action<string>? log = null)
    {
        if (_completed) return true;
        log ??= Console.WriteLine;
        var now = Stopwatch.GetTimestamp();

        if (!_firstFrameLogged)
        {
            _firstFrameLogged = true;
            _firstFrameSeconds = Stopwatch.GetElapsedTime(_processStartTimestamp, now).TotalSeconds;
            _measureStartTimestamp = now;
            _lastFrameTimestamp = now;
            if (_process is not null)
            {
                try
                {
                    _process.Refresh();
                    _measureStartCpu = _process.TotalProcessorTime;
                }
                catch
                {
                    _measureStartCpu = TimeSpan.Zero;
                }
            }
            _measureStartAlloc = GC.GetTotalAllocatedBytes(precise: false);
            log("PERF first_frame");
            return false;
        }

        double dtMs = Stopwatch.GetElapsedTime(_lastFrameTimestamp, now).TotalMilliseconds;
        _lastFrameTimestamp = now;
        _frameIntervalsMs.Add(dtMs);
        _measuredFrames++;

        if (Freeze > 0 && frame >= Freeze)
        {
            log($"PERF frozen frame={frame}");
            return false;
        }

        if (RunSeconds > 0)
        {
            double elapsedS = Stopwatch.GetElapsedTime(_measureStartTimestamp, now).TotalSeconds;
            if (elapsedS >= RunSeconds)
            {
                _completed = true;
                EmitSummary(elapsedS, log);
                return true;
            }
        }

        return false;
    }

    private void EmitSummary(double elapsedS, Action<string> log)
    {
        double cpuMs = 0;
        double ramMb = 0;
        if (_process is not null)
        {
            try
            {
                _process.Refresh();
                cpuMs = (_process.TotalProcessorTime - _measureStartCpu).TotalMilliseconds;
                ramMb = _process.WorkingSet64 / (1024.0 * 1024.0);
            }
            catch
            {
                cpuMs = 0;
                ramMb = 0;
            }
        }
        long allocBytes = Math.Max(0, GC.GetTotalAllocatedBytes(precise: false) - _measureStartAlloc);
        double gcHeapMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        double fps = _measuredFrames / Math.Max(elapsedS, 1e-6);
        double cpuPerFrameMs = _measuredFrames > 0 ? cpuMs / _measuredFrames : 0;
        double allocKbPerFrame = _measuredFrames > 0 ? allocBytes / (1024.0 * _measuredFrames) : 0;

        _frameIntervalsMs.Sort();
        double p50 = Percentile(_frameIntervalsMs, 0.50);
        double p95 = Percentile(_frameIntervalsMs, 0.95);
        double p99 = Percentile(_frameIntervalsMs, 0.99);

        string os = RuntimeInformation.OSDescription.Replace("\"", "'");
        string arch = RuntimeInformation.ProcessArchitecture.ToString();
        string json = string.Create(CultureInfo.InvariantCulture,
            $"{{\"framework\":\"{Framework}\",\"scenario\":\"{Scenario}\",\"tier\":{Tier}," +
            $"\"frames\":{_measuredFrames},\"elapsed_s\":{elapsedS:F3},\"fps\":{fps:F2}," +
            $"\"first_frame_s\":{_firstFrameSeconds:F3},\"cpu_ms_per_frame\":{cpuPerFrameMs:F2}," +
            $"\"p50_ms\":{p50:F2},\"p95_ms\":{p95:F2},\"p99_ms\":{p99:F2}," +
            $"\"ram_mb\":{ramMb:F1},\"gc_heap_mb\":{gcHeapMb:F1},\"alloc_kb_per_frame\":{allocKbPerFrame:F1}," +
            $"\"arch\":\"{arch}\",\"os\":\"{os}\"}}");
        log("PERF_RESULT " + json);
    }

    private static double Percentile(List<double> sorted, double q)
    {
        if (sorted.Count == 0) return 0;
        int idx = Math.Clamp((int)Math.Ceiling(q * sorted.Count) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }
}
