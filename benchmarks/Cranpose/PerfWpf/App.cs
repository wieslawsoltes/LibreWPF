using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PerfCompare;

namespace PerfWpf;

public static class Launch
{
    public static string Scenario { get; set; } = "gauntlet";
    public static int Tier { get; set; } = 5;
    public static int Freeze { get; set; }
    public static double RunSeconds { get; set; }
    public static string FontsFolder { get; set; } = "";
    public static string ChatFolder { get; set; } = "";
    public static BenchMetrics Metrics { get; private set; } = null!;

    public static void InitFromEnvironment()
    {
        // Allow optional positional "scenario:tier" argument in addition to PERF_SCENARIO/PERF_TIER env vars.
        string[] cmdArgs = Environment.GetCommandLineArgs();
        if (cmdArgs.Length > 1 && cmdArgs[1].Contains(':') &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PERF_SCENARIO")))
        {
            string[] parts = cmdArgs[1].Split(':', 2);
            Environment.SetEnvironmentVariable("PERF_SCENARIO", parts[0]);
            if (int.TryParse(parts[1], out _))
                Environment.SetEnvironmentVariable("PERF_TIER", parts[1]);
        }

        Scenario = (Environment.GetEnvironmentVariable("PERF_SCENARIO") ?? "gauntlet").Trim().ToLowerInvariant();
        if (Scenario is not ("gauntlet" or "wall" or "patchwork"))
            Scenario = "gauntlet";
        Tier = BenchMetrics.ReadIntEnv("PERF_TIER", 5);
        Freeze = BenchMetrics.ReadIntEnv("PERF_FREEZE", 0);
        RunSeconds = BenchMetrics.ReadDoubleEnv("PERF_RUN_SECONDS", 0);
        FontsFolder = BenchMetrics.ResolveAssetFolder("PERF_FONTS", "fonts");
        ChatFolder = BenchMetrics.ResolveAssetFolder("PERF_CHAT", "chat-assets");

        string framework =
#if LIBREWPF_BACKEND_FERROUI
            "librewpf-ferroui";
#elif LIBREWPF
            string.Equals(AppContext.GetData("LibreWPF.RequestedRendererMode") as string, "NativeMilWgpu", StringComparison.OrdinalIgnoreCase)
                ? "librewpf-native"
                : "librewpf";
#else
            "dotnet-wpf";
#endif
        Metrics = new BenchMetrics(framework, Scenario, Tier, Freeze, RunSeconds);
    }

    public static void Log(string line)
    {
        Console.WriteLine(line);
        Console.Out.Flush();
    }
}

public static class DeviceFonts
{
    private static FontFamily? _roboto;
    private static FontFamily? _mono;

    public static FontFamily Roboto => _roboto ??= LoadFamily("Roboto-Regular.ttf", "Roboto");
    public static FontFamily Mono => _mono ??= LoadFamily("DejaVuSansMono.ttf", "DejaVu Sans Mono");

    private static FontFamily LoadFamily(string sampleFile, string familyName)
    {
        string folder = Launch.FontsFolder;
        string full = Path.Combine(folder, sampleFile);
        if (File.Exists(full))
        {
            string dirUri = new Uri(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, UriKind.Absolute).AbsoluteUri;
            return new FontFamily($"{dirUri}#{familyName}");
        }

        return new FontFamily(familyName);
    }
}

/// <summary>Frame index every per-frame benchmark element follows.</summary>
public static class Clock
{
    public static int Frame { get; private set; }

    public static event Action<int>? Advanced;

    public static int Advance()
    {
        Frame += 1;
        Advanced?.Invoke(Frame);
        return Frame;
    }

    public static void Follow(FrameworkElement element, Action<int> onFrame)
    {
        bool subscribed = false;
        element.Loaded += (_, _) =>
        {
            if (!subscribed)
            {
                subscribed = true;
                Advanced += onFrame;
            }
        };
        element.Unloaded += (_, _) =>
        {
            if (subscribed)
            {
                subscribed = false;
                Advanced -= onFrame;
            }
        };
    }
}

public interface IPerfScreen
{
    void OnAnimationFrame(int frame);
}

public sealed class PerfApp : Application
{
    private bool _running;
#if LIBREWPF_BACKEND_FERROUI
    private bool _screenshotCaptured;
#endif
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
    private IPerfScreen? _screen;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Launch.InitFromEnvironment();

        FrameworkElement view = Launch.Scenario switch
        {
            "wall" => new WallView(Launch.Tier),
            "patchwork" => new PatchworkView(Launch.Tier),
            _ => new GauntletView(Launch.Tier),
        };
        view.Width = WallData.DesktopWidth;
        view.Height = WallData.DesktopHeight;
        _screen = (IPerfScreen)view;

        var window = new Window
        {
            Title = Launch.Scenario switch
            {
                "patchwork" => "Patchwork",
                "wall" => "Still wall",
                _ => "Gauntlet",
            },
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            Content = view,
        };

        window.Loaded += (_, _) =>
        {
            if (_running) return;
            _running = true;
            CompositionTarget.Rendering += OnRendering;
        };

        window.Closed += (_, _) =>
        {
            if (_running)
            {
                _running = false;
                CompositionTarget.Rendering -= OnRendering;
            }
        };

        MainWindow = window;
        window.Show();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_running || _screen is null) return;
        if (e is RenderingEventArgs rea && rea.RenderingTime > TimeSpan.Zero && rea.RenderingTime == _lastRenderingTime)
            return;
        if (e is RenderingEventArgs rea2)
            _lastRenderingTime = rea2.RenderingTime;

        int frame = Clock.Advance();
        _screen.OnAnimationFrame(frame);

#if LIBREWPF_BACKEND_FERROUI
        if (!_screenshotCaptured && frame >= 10)
        {
            string? shotPath = Environment.GetEnvironmentVariable("PERF_SCREENSHOT_PATH");
            if (!string.IsNullOrWhiteSpace(shotPath))
            {
                _screenshotCaptured = true;
                byte[] png = global::LibreWPF.FerroUI.FerroWpfPlatform.CurrentProvider?.TryEncodePrimaryWindowPng()
                    ?? Array.Empty<byte>();
                if (png.Length > 0)
                {
                    string? dir = Path.GetDirectoryName(shotPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllBytes(shotPath, png);
                    Launch.Log($"PERF_SCREENSHOT {shotPath} ({png.Length} bytes)");
                }
            }
        }
#endif

        if (Launch.Metrics.OnFrame(frame, Launch.Log))
        {
            _running = false;
            CompositionTarget.Rendering -= OnRendering;
            Shutdown(0);
            return;
        }

        if (Launch.Freeze > 0 && frame >= Launch.Freeze)
        {
            _running = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }
}

#if !LIBREWPF_ANDROID && !LIBREWPF_BROWSER
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
#if LIBREWPF && !LIBREWPF_BACKEND_FERROUI
        // On Windows, LibreWPF.Sdk defaults to Windows MIL unless NativeMilWgpu
        // or explicit portable activation is registered. When benchmarks explicitly
        // request ManagedPortable on Windows, activate the ProGPU portable host so
        // head-to-head measurements compare ProGPU WebGPU against official .NET WPF.
        if (OperatingSystem.IsWindows() &&
            string.Equals(
                Environment.GetEnvironmentVariable("PROGPU_WPF_RENDERER_MODE"),
                "ManagedPortable",
                StringComparison.OrdinalIgnoreCase))
        {
            System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(
                typeof(Application).Module.ModuleHandle);
            System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(
                typeof(Clipboard).Module.ModuleHandle);
            System.Windows.Media.ProGPU.WpfPortableWindowActivation
                .TryRegisterPresentationFrameworkActivation();
            System.Windows.Media.ProGPU.WpfPortableWindowActivation
                .TryRegisterPresentationCoreClipboardService();
        }
#endif
        var app = new PerfApp();
        return app.Run();
    }
}
#endif
