using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;

namespace LibreWPF.FerroUI;

/// <summary>
/// Internal adapter decoupling <see cref="FerroWpfWindowHost"/>, <see cref="FerroPopupService"/>,
/// and <see cref="FerroWindowActivationBridge"/> from compile-time <c>PresentationCore</c> types
/// so standalone builds and tests without WPF transport assemblies never trigger a JIT load of
/// <c>PresentationCore.dll</c>.
/// </summary>
internal interface IFerroPresentationSourceAdapter : IDisposable
{
    event EventHandler? RenderRequested;

    event EventHandler? CursorRequested;

    object RawSource { get; }

    object? RootVisual { get; set; }

    IntPtr Handle { get; }

    string? RequestedCursorName { get; }

    Func<double, double, object?>? HitTestOverride { get; set; }

    void SetDeviceScale(double dpiScaleX, double dpiScaleY);

    void SetClientSize(double width, double height);

    void SetClientOrigin(double x, double y);

    bool TryUpdateRootVisualClientSize(out double width, out double height);

    bool DispatchHwndSourceHook(int message, IntPtr wParam, IntPtr lParam, out IntPtr result, out bool handled);
}

internal static class FerroPresentationSourceFactory
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IFerroPresentationSourceAdapter? TryCreate(double scale)
    {
        double s = double.IsFinite(scale) && scale > 0.0 ? scale : 1.0;
        try
        {
            return CreateCore(s);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or FileNotFoundException or TypeLoadException)
        {
            if (Environment.GetEnvironmentVariable("FERRO_WPF_TRACE_PERF") == "1")
            {
                Console.WriteLine($"[FERRO_PERF] FerroPresentationSourceFactory.TryCreate failed: {ex.GetType().FullName}: {ex.Message}");
            }
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IFerroPresentationSourceAdapter CreateCore(double scale)
        => new FerroPortablePresentationSourceAdapter(PortablePresentationSourceHost.Create(scale, scale));
}

internal sealed class FerroPortablePresentationSourceAdapter : IFerroPresentationSourceAdapter
{
    private readonly IPortablePresentationSourceHost _source;

    public FerroPortablePresentationSourceAdapter(IPortablePresentationSourceHost source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
    }

    public event EventHandler? RenderRequested
    {
        add => _source.RenderRequested += value;
        remove => _source.RenderRequested -= value;
    }

    public event EventHandler? CursorRequested
    {
        add => _source.CursorRequested += value;
        remove => _source.CursorRequested -= value;
    }

    public object RawSource => _source;

    public object? RootVisual
    {
        get => _source.RootVisual;
        set => _source.RootVisual = value;
    }

    public IntPtr Handle => _source.Handle;

    public string? RequestedCursorName => _source.RequestedCursorName;

    public Func<double, double, object?>? HitTestOverride
    {
        get => _source.HitTestOverride;
        set => _source.HitTestOverride = value;
    }

    public void SetDeviceScale(double dpiScaleX, double dpiScaleY) => _source.SetDeviceScale(dpiScaleX, dpiScaleY);

    public void SetClientSize(double width, double height) => _source.SetClientSize(width, height);

    public void SetClientOrigin(double x, double y) => _source.SetClientOrigin(x, y);

    public bool TryUpdateRootVisualClientSize(out double width, out double height)
        => _source.TryUpdateRootVisualClientSize(out width, out height);

    public bool DispatchHwndSourceHook(int message, IntPtr wParam, IntPtr lParam, out IntPtr result, out bool handled)
        => _source.DispatchHwndSourceHook(message, wParam, lParam, out result, out handled);

    public void Dispose() => _source.Dispose();
}
