using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using LibreWPF.FerroUI;
using LibreWPF.Hosting;

namespace PerfWpf;

[SupportedOSPlatform("browser")]
public static partial class BrowserEntry
{
    private static FerroWpfExternalHostSession? s_host;
    private static PerfApp? s_app;
    private static uint s_lastW;
    private static uint s_lastH;

    public static void Main()
    {
        // Stage embedded TrueType fonts into Browser MEMFS so PortableTextInterface discovers them.
        string fontDir = System.IO.Path.Combine(AppContext.BaseDirectory, "LibreWPF", "Fonts");
        System.IO.Directory.CreateDirectory(fontDir);
        foreach (string fname in new[] { "Roboto-Regular.ttf", "DejaVuSansMono.ttf" })
        {
            string dst = System.IO.Path.Combine(fontDir, fname);
            if (!System.IO.File.Exists(dst))
            {
                using var stream = typeof(BrowserEntry).Assembly.GetManifestResourceStream("fonts." + fname);
                if (stream is not null)
                {
                    using var fs = System.IO.File.Create(dst);
                    stream.CopyTo(fs);
                }
            }
        }
    }

    [JSExport]
    public static void Start(string scenario, int tier)
    {
        if (!string.IsNullOrWhiteSpace(scenario))
            Environment.SetEnvironmentVariable("PERF_SCENARIO", scenario);
        Environment.SetEnvironmentVariable("PERF_TIER", tier.ToString());

        s_host = FerroWpfExternalHostSession.AttachOrCreate(
            LibreWpfWindowBackendKind.Headless,
            LibreWpfRenderBackendKind.VelloCpu);

        s_app = new PerfApp();
        s_app.Run();
        s_host.Resize(1280u, 820u, 1.0f);
    }

    [JSExport]
    public static void Resize(int width, int height, double dpr)
        => s_host?.Resize((uint)Math.Max(1, width), (uint)Math.Max(1, height), (float)dpr);

    [JSExport]
    public static byte[] StepAndReadFrame(double timestampMs)
    {
        if (s_host is null) return [];
        s_host.StepFrame(timestampMs / 1000.0);
        return s_host.ReadFrameRgba(out s_lastW, out s_lastH, out _);
    }

    [JSExport]
    public static int GetFrameWidth() => (int)s_lastW;

    [JSExport]
    public static int GetFrameHeight() => (int)s_lastH;

    [JSExport]
    public static void OnPointerMove(double x, double y, int mods)
        => s_host?.InjectPointerMove((float)x, (float)y, (uint)mods);

    [JSExport]
    public static void OnPointerButton(double x, double y, int button, bool pressed, int mods)
        => s_host?.InjectPointerButton((float)x, (float)y, button, pressed, (uint)mods);

    [JSExport]
    public static void OnWheel(double x, double y, double dx, double dy, int mods)
        => s_host?.InjectPointerWheel((float)x, (float)y, (float)dx, (float)dy, (uint)mods);

    [JSExport]
    public static void OnKey(int keyCode, bool pressed, int mods)
        => s_host?.InjectKey(keyCode, pressed, (uint)mods);

    [JSExport]
    public static void OnText(string text)
        => s_host?.InjectText(text);
}
