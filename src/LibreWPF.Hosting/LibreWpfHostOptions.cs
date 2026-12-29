using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LibreWPF.Hosting;

/// <summary>
/// Configuration options controlling backend selection, windowing, rendering,
/// compositor diagnostics, and native library overrides.
/// </summary>
public sealed class LibreWpfHostOptions
{
    public const string EnvBackend = "LIBREWPF_BACKEND";
    public const string EnvWindowBackend = "LIBREWPF_WINDOW_BACKEND";
    public const string EnvRenderBackend = "LIBREWPF_RENDER_BACKEND";
    public const string EnvHeadless = "LIBREWPF_HEADLESS";
    public const string EnvVSync = "LIBREWPF_VSYNC";
    public const string EnvDebugOverlays = "LIBREWPF_DEBUG_OVERLAYS";
    public const string EnvFerroHostLibPath = "FERROUI_HOST_LIB_PATH";

    public LibreWpfBackendKind Backend { get; set; } = LibreWpfBackendKind.Auto;

    public LibreWpfWindowBackendKind WindowBackend { get; set; } = LibreWpfWindowBackendKind.Auto;

    public LibreWpfRenderBackendKind RenderBackend { get; set; } = LibreWpfRenderBackendKind.Auto;

    public string? NativeLibraryPath { get; set; }

    public bool Headless { get; set; }

    public bool VSync { get; set; } = true;

    public bool DebugOverlays { get; set; }

    public bool DisableDirtyRects { get; set; }

    public bool DisableOcclusion { get; set; }

    public bool ForceFullRedraw { get; set; }

    public uint MaxDirtyRects { get; set; }

    public ulong MaxGpuCacheBytes { get; set; }

    public bool RegisterPortableServices { get; set; } = true;

    public bool EnableNativeModalSessions { get; set; }

    public LibreWpfHostOptions Clone() => new()
    {
        Backend = Backend,
        WindowBackend = WindowBackend,
        RenderBackend = RenderBackend,
        NativeLibraryPath = NativeLibraryPath,
        Headless = Headless,
        VSync = VSync,
        DebugOverlays = DebugOverlays,
        DisableDirtyRects = DisableDirtyRects,
        DisableOcclusion = DisableOcclusion,
        ForceFullRedraw = ForceFullRedraw,
        MaxDirtyRects = MaxDirtyRects,
        MaxGpuCacheBytes = MaxGpuCacheBytes,
        RegisterPortableServices = RegisterPortableServices,
        EnableNativeModalSessions = EnableNativeModalSessions,
    };

    /// <summary>
    /// Creates options populated from process environment variables (<c>LIBREWPF_BACKEND</c>,
    /// <c>LIBREWPF_WINDOW_BACKEND</c>, <c>LIBREWPF_RENDER_BACKEND</c>, <c>LIBREWPF_HEADLESS</c>,
    /// <c>LIBREWPF_VSYNC</c>, <c>LIBREWPF_DEBUG_OVERLAYS</c>, <c>FERROUI_HOST_LIB_PATH</c>).
    /// </summary>
    public static LibreWpfHostOptions FromEnvironment(Func<string, string?>? getEnv = null)
    {
        return new LibreWpfHostOptions().WithEnvironmentOverrides(getEnv);
    }

    /// <summary>
    /// Returns a copy of these options with environment variable overrides applied for
    /// properties that remain at their default/Auto values (or explicit env flags).
    /// </summary>
    public LibreWpfHostOptions WithEnvironmentOverrides(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var resolved = Clone();

        if (resolved.Backend == LibreWpfBackendKind.Auto &&
            TryParseBackendKind(getEnv(EnvBackend), out var envBackend))
        {
            resolved.Backend = envBackend;
        }

        if (resolved.WindowBackend == LibreWpfWindowBackendKind.Auto &&
            TryParseWindowBackendKind(getEnv(EnvWindowBackend), out var envWindow))
        {
            resolved.WindowBackend = envWindow;
        }

        if (resolved.RenderBackend == LibreWpfRenderBackendKind.Auto &&
            TryParseRenderBackendKind(getEnv(EnvRenderBackend), out var envRender))
        {
            resolved.RenderBackend = envRender;
        }

        if (!resolved.Headless && TryParseBool(getEnv(EnvHeadless), out bool headless) && headless)
        {
            resolved.Headless = true;
            if (resolved.WindowBackend == LibreWpfWindowBackendKind.Auto)
            {
                resolved.WindowBackend = LibreWpfWindowBackendKind.Headless;
            }
        }

        if (TryParseBool(getEnv(EnvVSync), out bool vsync))
        {
            resolved.VSync = vsync;
        }

        if (!resolved.DebugOverlays && TryParseBool(getEnv(EnvDebugOverlays), out bool debugOverlays) && debugOverlays)
        {
            resolved.DebugOverlays = true;
        }

        if (string.IsNullOrWhiteSpace(resolved.NativeLibraryPath))
        {
            string? libPath = getEnv(EnvFerroHostLibPath);
            if (!string.IsNullOrWhiteSpace(libPath))
            {
                resolved.NativeLibraryPath = libPath;
            }
        }

        if (resolved.Headless && resolved.WindowBackend == LibreWpfWindowBackendKind.Auto)
        {
            resolved.WindowBackend = LibreWpfWindowBackendKind.Headless;
        }

        return resolved;
    }

    public static bool TryParseBackendKind(string? value, out LibreWpfBackendKind kind)
    {
        kind = LibreWpfBackendKind.Auto;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "auto":
                kind = LibreWpfBackendKind.Auto;
                return true;
            case "ferroui":
            case "ferro":
                kind = LibreWpfBackendKind.FerroUI;
                return true;
            case "progpu":
            case "silknet":
            case "silk":
                kind = LibreWpfBackendKind.ProGPU;
                return true;
            default:
                return false;
        }
    }

    public static bool TryParseWindowBackendKind(string? value, out LibreWpfWindowBackendKind kind)
    {
        kind = LibreWpfWindowBackendKind.Auto;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "auto": kind = LibreWpfWindowBackendKind.Auto; return true;
            case "headless": kind = LibreWpfWindowBackendKind.Headless; return true;
            case "win32":
            case "windows": kind = LibreWpfWindowBackendKind.Win32; return true;
            case "macos":
            case "osx":
            case "cocoa":
            case "appkit": kind = LibreWpfWindowBackendKind.MacOS; return true;
            case "wayland": kind = LibreWpfWindowBackendKind.Wayland; return true;
            case "x11":
            case "xlib":
            case "xcb": kind = LibreWpfWindowBackendKind.X11; return true;
            case "vnc": kind = LibreWpfWindowBackendKind.Vnc; return true;
            case "android": kind = LibreWpfWindowBackendKind.Android; return true;
            case "ios": kind = LibreWpfWindowBackendKind.IOS; return true;
            case "browser":
            case "web":
            case "wasm": kind = LibreWpfWindowBackendKind.Browser; return true;
            case "linuxfb":
            case "fbdev": kind = LibreWpfWindowBackendKind.LinuxFb; return true;
            default: return false;
        }
    }

    public static bool TryParseRenderBackendKind(string? value, out LibreWpfRenderBackendKind kind)
    {
        kind = LibreWpfRenderBackendKind.Auto;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "auto": kind = LibreWpfRenderBackendKind.Auto; return true;
            case "skia": kind = LibreWpfRenderBackendKind.Skia; return true;
            case "skiagraphite":
            case "skia-graphite":
            case "skia_graphite":
            case "graphite": kind = LibreWpfRenderBackendKind.SkiaGraphite; return true;
            case "vellocpu":
            case "vello-cpu":
            case "vello_cpu": kind = LibreWpfRenderBackendKind.VelloCpu; return true;
            case "vellohybrid":
            case "vello-hybrid":
            case "vello_hybrid": kind = LibreWpfRenderBackendKind.VelloHybrid; return true;
            case "vellogpu":
            case "vello-gpu":
            case "vello_gpu":
            case "vello": kind = LibreWpfRenderBackendKind.VelloGpu; return true;
            case "direct2d":
            case "d2d": kind = LibreWpfRenderBackendKind.Direct2D; return true;
            case "quartz":
            case "coregraphics": kind = LibreWpfRenderBackendKind.Quartz; return true;
            case "progpu": kind = LibreWpfRenderBackendKind.ProGpu; return true;
            case "progpurust":
            case "progpu-rust":
            case "progpu_rust": kind = LibreWpfRenderBackendKind.ProGpuRust; return true;
            case "softwareheadless":
            case "software-headless":
            case "software_headless":
            case "headless":
            case "software": kind = LibreWpfRenderBackendKind.SoftwareHeadless; return true;
            default: return false;
        }
    }

    private static bool TryParseBool(string? value, out bool parsed)
    {
        parsed = false;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "1":
            case "true":
            case "yes":
            case "on":
                parsed = true;
                return true;
            case "0":
            case "false":
            case "no":
            case "off":
                parsed = false;
                return true;
            default:
                return false;
        }
    }
}

public sealed class LibreWpfWindowCreateOptions
{
    public string Title { get; set; } = "LibreWPF";

    public double Width { get; set; } = 1280.0;

    public double Height { get; set; } = 800.0;

    public double MinWidth { get; set; }

    public double MinHeight { get; set; }

    public double MaxWidth { get; set; }

    public double MaxHeight { get; set; }

    public int? Left { get; set; }

    public int? Top { get; set; }

    public LibreWpfWindowState InitialState { get; set; } = LibreWpfWindowState.Normal;

    public LibreWpfWindowBorderStyle BorderStyle { get; set; } = LibreWpfWindowBorderStyle.Full;

    public bool Resizable { get; set; } = true;

    public bool Minimizable { get; set; } = true;

    public bool Maximizable { get; set; } = true;

    public bool Visible { get; set; } = true;

    public bool Topmost { get; set; }

    public bool ShowInTaskbar { get; set; } = true;

    public bool ExtendClientArea { get; set; }

    public bool TransparentFramebuffer { get; set; }

    public ILibreWpfWindowHost? Parent { get; set; }

    public object? SourceWindow { get; set; }
}

public readonly record struct LibreWpfWindowMetrics(
    float LogicalWidth,
    float LogicalHeight,
    uint PhysicalWidth,
    uint PhysicalHeight,
    float ScaleFactor,
    float DesktopScaling,
    int PosX,
    int PosY,
    LibreWpfWindowState WindowState,
    uint Flags);

public readonly record struct LibreWpfRawWindowHandles(
    uint WindowKind,
    uint DisplayKind,
    ulong WindowPtr,
    ulong ExtraPtr,
    ulong DisplayPtr);

public readonly record struct LibreWpfScreenMetrics(
    int BoundsX,
    int BoundsY,
    int BoundsWidth,
    int BoundsHeight,
    int WorkAreaX,
    int WorkAreaY,
    int WorkAreaWidth,
    int WorkAreaHeight,
    float Scaling,
    bool IsPrimary,
    uint Orientation);

public readonly record struct LibreWpfFrameStats(
    uint DirtyRectCount,
    uint VisualsRendered,
    uint VisualsCulled,
    uint DrawOpsExecuted,
    ulong FrameTimeUs,
    uint ActiveAnimations,
    bool FullRedraw);

public readonly record struct LibreWpfHitTestResult(
    uint VisualId,
    ulong UserTag,
    float LocalX,
    float LocalY,
    object? SourceVisual = null);

public readonly record struct LibreWpfTextMetrics(
    float Width,
    float Height,
    float Ascent,
    float Descent,
    float LineHeight,
    uint LineCount);

[StructLayout(LayoutKind.Sequential)]
public readonly struct LibreWpfGradientStop
{
    public float Offset { get; }

    public uint Rgba8 { get; }

    public LibreWpfGradientStop(float offset, uint rgba8)
    {
        Offset = offset;
        Rgba8 = rgba8;
    }
}

[Flags]
public enum LibreWpfHostUiQuadFlags : uint
{
    None = 0,
    HasFill = 1u << 0,
    HasBorder = 1u << 1,
    HasClip = 1u << 2,
    IsRounded = 1u << 3,
}

/// <summary>
/// 120-byte GPU-aligned quad primitive matching FerroUI's <c>UiQuad</c> layout bit-for-bit
/// for zero-copy batched quad submission across any backend.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct LibreWpfHostUiQuad
{
    public float BoundsX;
    public float BoundsY;
    public float BoundsWidth;
    public float BoundsHeight;

    public float RadiusTopLeft;
    public float RadiusTopRight;
    public float RadiusBottomRight;
    public float RadiusBottomLeft;

    public float FillR;
    public float FillG;
    public float FillB;
    public float FillA;

    public float BorderR;
    public float BorderG;
    public float BorderB;
    public float BorderA;

    public float ClipX;
    public float ClipY;
    public float ClipWidth;
    public float ClipHeight;

    public float M11;
    public float M12;
    public float M21;
    public float M22;
    public float M31;
    public float M32;

    public float BorderWidth;
    public float Opacity;
    public uint DrawOrder;
    public LibreWpfHostUiQuadFlags Flags;

    public static LibreWpfHostUiQuad CreateSolidRect(
        float x,
        float y,
        float width,
        float height,
        float r,
        float g,
        float b,
        float a = 1f,
        float opacity = 1f) => new()
    {
        BoundsX = x,
        BoundsY = y,
        BoundsWidth = width,
        BoundsHeight = height,
        FillR = r,
        FillG = g,
        FillB = b,
        FillA = a,
        M11 = 1f,
        M22 = 1f,
        Opacity = opacity,
        Flags = LibreWpfHostUiQuadFlags.HasFill,
    };
}

public enum LibreWpfHostInputEventKind
{
    KeyDown = 0,
    KeyUp = 1,
    TextInput = 2,
    PointerMove = 3,
    PointerDown = 4,
    PointerUp = 5,
    PointerWheel = 6,
    PointerEnter = 7,
    PointerLeave = 8,
}

[Flags]
public enum LibreWpfHostModifiers
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4,
    Super = 8,
}

public readonly record struct LibreWpfHostInputEvent(
    LibreWpfHostInputEventKind Kind,
    ulong TimestampMs,
    double X,
    double Y,
    double DeltaX,
    double DeltaY,
    int Button,
    int Key,
    int PhysicalKey,
    LibreWpfHostModifiers Modifiers,
    ulong PointerOrDeviceId,
    int DeviceKind,
    string? Text);

public enum LibreWpfImeEventKind
{
    Enabled = 0,
    Preedit = 1,
    Commit = 2,
    Disabled = 3,
}

public readonly record struct LibreWpfImeEvent(
    LibreWpfImeEventKind Kind,
    string Text,
    int CursorStart,
    int CursorEnd);

public readonly record struct LibreWpfResizeEvent(
    float LogicalWidth,
    float LogicalHeight,
    int PhysicalWidth,
    int PhysicalHeight,
    uint Reason);

public readonly record struct LibreWpfScaleChangedEvent(
    double ScaleFactor,
    float NewLogicalWidth,
    float NewLogicalHeight);

public readonly record struct LibreWpfRedrawEvent(
    float DirtyX,
    float DirtyY,
    float DirtyWidth,
    float DirtyHeight);

/// <summary>
/// Packed <c>0xRRGGBBAA</c> color helper matching FerroUI Host C ABI color conventions.
/// </summary>
public static class LibreWpfColor
{
    public const uint Transparent = 0x00000000u;
    public const uint Black = 0x000000FFu;
    public const uint White = 0xFFFFFFFFu;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint FromRgba(byte r, byte g, byte b, byte a = 255)
        => ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint FromPortableColor(ProGPU.Wpf.Interop.PortableColor color, double opacity = 1.0)
    {
        double clampedOpacity = double.IsFinite(opacity) ? Math.Clamp(opacity, 0.0, 1.0) : 1.0;
        byte alpha = (byte)Math.Clamp(Math.Round(color.A * clampedOpacity), 0, 255);
        return FromRgba(color.R, color.G, color.B, alpha);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Unpack(uint rgba8, out byte r, out byte g, out byte b, out byte a)
    {
        r = (byte)((rgba8 >> 24) & 0xFFu);
        g = (byte)((rgba8 >> 16) & 0xFFu);
        b = (byte)((rgba8 >> 8) & 0xFFu);
        a = (byte)(rgba8 & 0xFFu);
    }
}
