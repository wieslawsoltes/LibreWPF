using System;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;

namespace System.Windows.Media.ProGPU;

/// <summary>
/// Pluggable <see cref="ILibreWpfBackendProvider"/> adapter for the legacy ProGPU / Silk.NET
/// LibreWPF backend. Enables side-by-side backend selection through <see cref="LibreWpfHostRegistry"/>
/// without breaking existing <see cref="ProGpuWpfWindowHost"/> or SDK consumers.
/// </summary>
public sealed class ProGpuWpfBackendProvider : ILibreWpfBackendProvider
{
    public const string ProviderName = "ProGPU";

    private LibreWpfHostOptions _options = new();

    public string Name => ProviderName;

    public LibreWpfBackendKind Kind => LibreWpfBackendKind.ProGPU;

    public int Priority => 50;

    public bool IsAvailable => true;

    public LibreWpfBackendCapabilities Capabilities =>
        LibreWpfBackendCapabilities.NativeWindowing
        | LibreWpfBackendCapabilities.HeadlessWindowing
        | LibreWpfBackendCapabilities.RetainedCompositor
        | LibreWpfBackendCapabilities.ImmediateDrawing
        | LibreWpfBackendCapabilities.NativeHitTesting
        | LibreWpfBackendCapabilities.OffscreenReadback
        | LibreWpfBackendCapabilities.TextMeasurement
        | LibreWpfBackendCapabilities.GeometryOperations
        | LibreWpfBackendCapabilities.Clipboard
        | LibreWpfBackendCapabilities.Screens
        | LibreWpfBackendCapabilities.MultiWindow;

    public static IDisposable Register(LibreWpfHostOptions? options = null)
    {
        var provider = new ProGpuWpfBackendProvider();
        if (options is not null)
        {
            provider.Initialize(options);
        }

        return LibreWpfHostRegistry.RegisterProvider(provider);
    }

    public void Initialize(LibreWpfHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.WithEnvironmentOverrides();
    }

    public ILibreWpfWindowHost CreateWindowHost(
        LibreWpfWindowCreateOptions options,
        LibreWpfHostOptions? hostOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        throw new NotSupportedException(
            "ProGpuWpfBackendProvider delegates top-level window hosting through WpfPortableWindowActivation and ProGpuWpfWindowHost.");
    }

    public ILibreWpfCompositionTarget CreateCompositionTarget(ILibreWpfWindowHost windowHost)
    {
        ArgumentNullException.ThrowIfNull(windowHost);
        throw new NotSupportedException(
            "ProGpuWpfBackendProvider uses ProGpuWpfCompositionTarget directly via ProGpuWpfWindowHost.");
    }

    public ILibreWpfCompositionTarget CreateOffscreenCompositionTarget(
        uint width,
        uint height,
        float scale = 1f)
    {
        throw new NotSupportedException(
            "Use ProGpuWpfCompositionTarget.CreateHeadless() for direct ProGPU offscreen composition.");
    }

    public ILibreWpfDispatcherPump CreateDispatcherPump(LibreWpfHostOptions? hostOptions = null)
    {
        return new ProGpuDispatcherPumpAdapter();
    }

    public IDisposable RegisterPortableServices(LibreWpfHostOptions? hostOptions = null)
    {
        LibreWpfHostOptions effective = (hostOptions ?? _options).WithEnvironmentOverrides();
        if (effective.EnableNativeModalSessions)
        {
            WpfPortableWindowActivation.TryRegisterPresentationFrameworkActivation(
                window => new ProGpuWpfWindowHost(
                    WpfPortableWindowActivation.CreateHostOptions(
                        window,
                        new ProGpuWpfWindowOptions
                        {
                            EnableNativeModalSessions = true,
                        })));
        }
        else
        {
            WpfPortableWindowActivation.TryRegisterPresentationFrameworkActivation();
        }

        WpfPortableWindowActivation.TryRegisterPresentationCoreClipboardService();
        return NoOpDisposable.Instance;
    }

    private sealed class ProGpuDispatcherPumpAdapter : ILibreWpfDispatcherPump
    {
        public event Action<ulong, ulong>? UserEventReceived;

        public int PumpEvents(uint timeoutMs = 0)
        {
            ProGpuWpfWindowHost[] hosts = WpfPortableWindowActivation.GetActiveHosts();
            int pumped = 0;
            for (int i = 0; i < hosts.Length; i++)
            {
                try
                {
                    hosts[i].DoEvents();
                    pumped++;
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            }
            return pumped;
        }

        public void Wake()
        {
        }

        public void PostUserEvent(ulong tag, ulong payload)
        {
            UserEventReceived?.Invoke(tag, payload);
        }

        public void Dispose()
        {
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();

        public void Dispose()
        {
        }
    }
}
