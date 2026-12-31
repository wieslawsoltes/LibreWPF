using System.Runtime.CompilerServices;
using FerroUI.Host.Interop;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;

namespace LibreWPF.FerroUI;

/// <summary>
/// Standalone FerroUI implementation of <see cref="ILibreWpfBackendProvider"/>.
/// Owns the lazily initialized native <see cref="FerroEventLoop"/>, <see cref="FerroRenderer"/>,
/// <see cref="FerroCompositor"/>, and shared <see cref="FerroWpfDispatcherPump"/> with zero
/// ProGPU and zero Silk.NET dependencies.
/// </summary>
public sealed class FerroWpfBackendProvider : ILibreWpfBackendProvider, IDisposable
{
    public const string ProviderName = "FerroUI";

    private readonly object _gate = new();
    private LibreWpfHostOptions _options = new();
    private FerroEventLoop? _sharedEventLoop;
    private FerroRenderer? _sharedRenderer;
    private FerroCompositor? _sharedCompositor;
    private FerroWpfDispatcherPump? _sharedPump;
    private FerroWpfPortableServices? _portableServices;
    private bool _initialized;
    private bool _disposed;

    public string Name => ProviderName;

    public LibreWpfBackendKind Kind => LibreWpfBackendKind.FerroUI;

    public int Priority => 100;

    public bool IsAvailable => FerroHostLibraryLoader.IsAvailable;

    public LibreWpfHostOptions Options
    {
        get
        {
            lock (_gate)
            {
                return _options.Clone();
            }
        }
    }

    public LibreWpfBackendCapabilities Capabilities
    {
        get
        {
            FerroHostCapabilities nativeCaps = FerroHostLibraryLoader.Capabilities;
            return MapCapabilities(nativeCaps);
        }
    }

    public void Initialize(LibreWpfHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);

        LibreWpfHostOptions resolved = options.WithEnvironmentOverrides();

        lock (_gate)
        {
            _options = resolved;
            _initialized = true;
        }

        if (!string.IsNullOrWhiteSpace(resolved.NativeLibraryPath))
        {
            _ = FerroHostLibraryLoader.TryLoad(resolved.NativeLibraryPath, out _);
        }
    }

    public ILibreWpfWindowHost CreateWindowHost(
        LibreWpfWindowCreateOptions options,
        LibreWpfHostOptions? hostOptions = null)
        => CreateWindowHost(options, FerroHostWindowFlags.None, hostOptions);

    internal FerroWpfWindowHost CreateWindowHost(
        LibreWpfWindowCreateOptions options,
        FerroHostWindowFlags extraFlags,
        LibreWpfHostOptions? hostOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (hostOptions is not null || !_initialized)
        {
            Initialize(hostOptions ?? _options);
        }

        FerroEventLoop loop = GetOrCreateEventLoop();
        FerroWpfDispatcherPump pump = GetOrCreateSharedDispatcherPump();

        FerroHostWindowFlags flags = extraFlags;
        if (options.Resizable) flags |= FerroHostWindowFlags.Resizable;
        if (options.Minimizable) flags |= FerroHostWindowFlags.Minimizable;
        if (options.Maximizable) flags |= FerroHostWindowFlags.Maximizable;
        if (options.Visible) flags |= FerroHostWindowFlags.Visible;
        if (options.Topmost) flags |= FerroHostWindowFlags.Topmost;
        if (options.ShowInTaskbar) flags |= FerroHostWindowFlags.ShowInTaskbar;
        if (options.ExtendClientArea) flags |= FerroHostWindowFlags.ExtendClientArea;
        if (options.TransparentFramebuffer) flags |= FerroHostWindowFlags.Transparent;
        if (options.Left.HasValue || options.Top.HasValue) flags |= FerroHostWindowFlags.HasPosition;

        FerroHostWindowDecorations decorations = options.BorderStyle switch
        {
            LibreWpfWindowBorderStyle.None => FerroHostWindowDecorations.None,
            LibreWpfWindowBorderStyle.BorderOnly => FerroHostWindowDecorations.BorderOnly,
            _ => FerroHostWindowDecorations.Full,
        };

        FerroWindow nativeWindow = loop.CreateWindow(
            options.Title ?? string.Empty,
            (float)Math.Max(1.0, options.Width),
            (float)Math.Max(1.0, options.Height),
            flags,
            decorations,
            FerroWpfWindowHost.MapWindowState(options.InitialState));

        if (options.Left.HasValue && options.Top.HasValue)
        {
            nativeWindow.SetPosition(options.Left.Value, options.Top.Value);
        }

        var host = new FerroWpfWindowHost(nativeWindow, pump, options, ownsWindow: true);
        if (options.Parent is not null)
        {
            host.SetParent(options.Parent);
        }

        return host;
    }

    public ILibreWpfCompositionTarget CreateCompositionTarget(ILibreWpfWindowHost windowHost)
    {
        ArgumentNullException.ThrowIfNull(windowHost);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (windowHost is not FerroWpfWindowHost ferroHost || ferroHost.NativeWindow is null)
        {
            throw new ArgumentException("Window host must be a native-backed FerroWpfWindowHost.", nameof(windowHost));
        }

        FerroRenderer renderer = GetOrCreateRenderer();
        FerroCompositor compositor = GetOrCreateCompositor();
        FerroRenderTarget renderTarget = compositor.CreateWindowTarget(ferroHost.NativeWindow);
        LibreWpfWindowMetrics metrics = ferroHost.GetMetrics();

        uint pw = Math.Max(1u, metrics.PhysicalWidth);
        uint ph = Math.Max(1u, metrics.PhysicalHeight);
        float scale = metrics.ScaleFactor > 0f ? metrics.ScaleFactor : 1f;

        var compositionTarget = new FerroWpfCompositionTarget(
            compositor,
            renderTarget,
            renderer,
            pw,
            ph,
            scale,
            ownsTarget: true);
        ferroHost.AttachCompositionTarget(compositionTarget);
        return compositionTarget;
    }

    public ILibreWpfCompositionTarget CreateOffscreenCompositionTarget(
        uint width,
        uint height,
        float scale = 1f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        FerroRenderer renderer = GetOrCreateRenderer();
        FerroCompositor compositor = GetOrCreateCompositor();
        float safeScale = float.IsFinite(scale) && scale > 0f ? scale : 1f;
        FerroRenderTarget renderTarget = compositor.CreateOffscreenTarget(
            Math.Max(1u, width),
            Math.Max(1u, height),
            safeScale);

        return new FerroWpfCompositionTarget(
            compositor,
            renderTarget,
            renderer,
            Math.Max(1u, width),
            Math.Max(1u, height),
            safeScale,
            ownsTarget: true);
    }

    public ILibreWpfDispatcherPump CreateDispatcherPump(LibreWpfHostOptions? hostOptions = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (hostOptions is not null || !_initialized)
        {
            Initialize(hostOptions ?? _options);
        }

        if (!IsAvailable)
        {
            return new FerroWpfDispatcherPump(eventLoop: null, ownsEventLoop: false);
        }

        return GetOrCreateSharedDispatcherPump();
    }

    public IDisposable RegisterPortableServices(LibreWpfHostOptions? hostOptions = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (hostOptions is not null || !_initialized)
        {
            Initialize(hostOptions ?? _options);
        }

        var services = new FerroWpfPortableServices(this);
        services.RegisterAll();
        lock (_gate)
        {
            _portableServices = services;
        }
        return services;
    }

    public FerroWpfPortableServices? ActivePortableServices
    {
        get
        {
            lock (_gate)
            {
                return _portableServices;
            }
        }
    }

    /// <summary>
    /// Encodes the active primary window's live FerroUI compositor target as a PNG byte array
    /// for screenshot verification and automated visual acceptance tests.
    /// </summary>
    public byte[] TryEncodePrimaryWindowPng()
    {
        FerroWpfPortableServices? services = ActivePortableServices;
        return services?.WindowActivation.TryEncodePrimaryWindowPng() ?? Array.Empty<byte>();
    }

    internal FerroEventLoop? TryGetOrCreateEventLoop()
    {
        if (!IsAvailable || _disposed)
        {
            return null;
        }

        try
        {
            return GetOrCreateEventLoop();
        }
        catch (FerroHostException)
        {
            return null;
        }
    }

    internal FerroRenderer? TryGetOrCreateRenderer()
    {
        if (!IsAvailable || _disposed)
        {
            return null;
        }

        try
        {
            return GetOrCreateRenderer();
        }
        catch (FerroHostException)
        {
            return null;
        }
    }

    internal FerroWpfDispatcherPump? TryGetSharedDispatcherPump()
    {
        lock (_gate)
        {
            return _sharedPump;
        }
    }

    internal void PumpActiveLoopOnce()
    {
        FerroWpfDispatcherPump? pump;
        lock (_gate)
        {
            pump = _sharedPump;
        }

        if (pump is not null && !pump.IsDisposed)
        {
            _ = pump.PumpEvents(0);
        }
    }

    public FerroEventLoop GetOrCreateEventLoop()
    {
        lock (_gate)
        {
            if (_sharedEventLoop is not null && !_sharedEventLoop.IsDisposed)
            {
                return _sharedEventLoop;
            }

            FerroHostWindowBackend winBackend = MapWindowBackend(_options.WindowBackend, _options.Headless);
            _sharedEventLoop = FerroEventLoop.Create(winBackend);
            return _sharedEventLoop;
        }
    }

    public FerroRenderer GetOrCreateRenderer()
    {
        lock (_gate)
        {
            if (_sharedRenderer is not null && !_sharedRenderer.IsDisposed)
            {
                return _sharedRenderer;
            }

            // Ensure the OS EventLoop initializes first so ambient IPlatformGraphics
            // (MetalPlatformGraphics, Win32Platform, FerroX11Platform) is published in
            // FerroLocator before GPU renderers (Quartz, ProGpu, ProGpuRust, Skia,
            // SkiaGraphite, VelloGpu, VelloHybrid, Direct2D) create their contexts.
            if (_sharedEventLoop is null || _sharedEventLoop.IsDisposed)
            {
                try
                {
                    _ = GetOrCreateEventLoop();
                }
                catch (FerroHostException)
                {
                    // Allow pure offscreen/headless renderers to proceed even if native windowing is unavailable.
                }
            }

            FerroHostRenderBackend renBackend = MapRenderBackend(_options.RenderBackend);
            FerroHostRendererConfig cfg = FerroHostRendererConfig.CreateDefault(_options.MaxGpuCacheBytes);
            _sharedRenderer = FerroRenderer.Create(renBackend, cfg);
            return _sharedRenderer;
        }
    }

    public FerroCompositor GetOrCreateCompositor()
    {
        lock (_gate)
        {
            if (_sharedCompositor is not null && !_sharedCompositor.IsDisposed)
            {
                return _sharedCompositor;
            }

            FerroRenderer renderer = GetOrCreateRenderer();
            FerroHostCompositorFlags compFlags = FerroHostCompositorFlags.None;
            if (_options.DisableDirtyRects) compFlags |= FerroHostCompositorFlags.DisableDirtyRects;
            if (_options.DisableOcclusion) compFlags |= FerroHostCompositorFlags.DisableOcclusion;
            if (_options.ForceFullRedraw) compFlags |= FerroHostCompositorFlags.ForceFullRedraw;

            FerroHostCompositorConfig cfg = FerroHostCompositorConfig.CreateDefault(compFlags, _options.MaxDirtyRects);
            _sharedCompositor = renderer.CreateCompositor(cfg);
            return _sharedCompositor;
        }
    }

    private FerroWpfDispatcherPump GetOrCreateSharedDispatcherPump()
    {
        lock (_gate)
        {
            if (_sharedPump is not null && !_sharedPump.IsDisposed)
            {
                return _sharedPump;
            }

            FerroEventLoop loop = GetOrCreateEventLoop();
            _sharedPump = new FerroWpfDispatcherPump(loop, ownsEventLoop: false);
            return _sharedPump;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FerroHostWindowBackend MapWindowBackend(LibreWpfWindowBackendKind kind, bool headless = false)
    {
        if (headless && kind == LibreWpfWindowBackendKind.Auto)
        {
            return FerroHostWindowBackend.Headless;
        }

        return kind switch
        {
            LibreWpfWindowBackendKind.Headless => FerroHostWindowBackend.Headless,
            LibreWpfWindowBackendKind.Win32 => FerroHostWindowBackend.Win32,
            LibreWpfWindowBackendKind.MacOS => FerroHostWindowBackend.MacOS,
            LibreWpfWindowBackendKind.Wayland => FerroHostWindowBackend.Wayland,
            LibreWpfWindowBackendKind.X11 => FerroHostWindowBackend.X11,
            LibreWpfWindowBackendKind.Vnc => FerroHostWindowBackend.Vnc,
            LibreWpfWindowBackendKind.LinuxFb => FerroHostWindowBackend.LinuxFb,
            LibreWpfWindowBackendKind.IOS => FerroHostWindowBackend.IOS,
            LibreWpfWindowBackendKind.Android => FerroHostWindowBackend.Android,
            LibreWpfWindowBackendKind.Browser => FerroHostWindowBackend.Browser,
            _ => FerroHostWindowBackend.Auto,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FerroHostRenderBackend MapRenderBackend(LibreWpfRenderBackendKind kind) => kind switch
    {
        LibreWpfRenderBackendKind.VelloCpu => FerroHostRenderBackend.VelloCpu,
        LibreWpfRenderBackendKind.VelloHybrid => FerroHostRenderBackend.VelloHybrid,
        LibreWpfRenderBackendKind.VelloGpu => FerroHostRenderBackend.VelloGpu,
        LibreWpfRenderBackendKind.Skia => FerroHostRenderBackend.Skia,
        LibreWpfRenderBackendKind.Direct2D => FerroHostRenderBackend.Direct2D,
        LibreWpfRenderBackendKind.Quartz => FerroHostRenderBackend.Quartz,
        LibreWpfRenderBackendKind.ProGpu => FerroHostRenderBackend.ProGpu,
        LibreWpfRenderBackendKind.ProGpuRust => FerroHostRenderBackend.ProGpuRust,
        LibreWpfRenderBackendKind.SoftwareHeadless => FerroHostRenderBackend.SoftwareHeadless,
        LibreWpfRenderBackendKind.SkiaGraphite => FerroHostRenderBackend.SkiaGraphite,
        _ => FerroHostRenderBackend.Auto,
    };

    public static LibreWpfBackendCapabilities MapCapabilities(FerroHostCapabilities nativeCaps)
    {
        LibreWpfBackendCapabilities caps = LibreWpfBackendCapabilities.None;

        if ((nativeCaps & FerroHostCapabilities.WinHeadless) != 0)
            caps |= LibreWpfBackendCapabilities.HeadlessWindowing;
        if ((nativeCaps & (FerroHostCapabilities.WinX11 | FerroHostCapabilities.WinWayland |
                           FerroHostCapabilities.WinWin32 | FerroHostCapabilities.WinMacOS |
                           FerroHostCapabilities.WinVnc | FerroHostCapabilities.WinLinuxFb |
                           FerroHostCapabilities.WinIOS | FerroHostCapabilities.WinAndroid |
                           FerroHostCapabilities.WinBrowser)) != 0)
            caps |= LibreWpfBackendCapabilities.NativeWindowing;
        if ((nativeCaps & FerroHostCapabilities.CompositorRetained) != 0)
        {
            caps |= LibreWpfBackendCapabilities.RetainedCompositor
                  | LibreWpfBackendCapabilities.NativeHitTesting
                  | LibreWpfBackendCapabilities.Animations
                  | LibreWpfBackendCapabilities.UiQuadBatching;
        }
        if ((nativeCaps & (FerroHostCapabilities.RenVelloCpu | FerroHostCapabilities.RenVelloHybrid |
                           FerroHostCapabilities.RenVelloGpu | FerroHostCapabilities.RenSkia |
                           FerroHostCapabilities.RenSkiaGraphite | FerroHostCapabilities.RenDirect2D |
                           FerroHostCapabilities.RenQuartz | FerroHostCapabilities.RenProGpu |
                           FerroHostCapabilities.RenProGpuRust)) != 0)
        {
            caps |= LibreWpfBackendCapabilities.ImmediateDrawing
                  | LibreWpfBackendCapabilities.OffscreenReadback
                  | LibreWpfBackendCapabilities.GeometryOperations
                  | LibreWpfBackendCapabilities.BitmapDecode;
        }
        if ((nativeCaps & FerroHostCapabilities.TextHarfBuzz) != 0)
            caps |= LibreWpfBackendCapabilities.TextMeasurement;

        if (nativeCaps != FerroHostCapabilities.None)
        {
            caps |= LibreWpfBackendCapabilities.Clipboard
                  | LibreWpfBackendCapabilities.Screens
                  | LibreWpfBackendCapabilities.Ime
                  | LibreWpfBackendCapabilities.MultiWindow;
        }

        return caps;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_gate)
        {
            _portableServices?.Dispose();
            _portableServices = null;
            _sharedPump?.Dispose();
            _sharedPump = null;
            _sharedCompositor?.Dispose();
            _sharedCompositor = null;
            _sharedRenderer?.Dispose();
            _sharedRenderer = null;
            _sharedEventLoop?.Dispose();
            _sharedEventLoop = null;
        }
    }
}

/// <summary>
/// Public registration and SDK bootstrap entry point for the standalone FerroUI LibreWPF backend.
/// </summary>
public static class FerroWpfPlatform
{
    private static readonly object s_gate = new();
    private static FerroWpfBackendProvider? s_provider;
    private static IDisposable? s_providerRegistration;
    private static IDisposable? s_servicesRegistration;

    /// <summary>Gets the currently registered <see cref="FerroWpfBackendProvider"/>, if any.</summary>
    public static FerroWpfBackendProvider? CurrentProvider
    {
        get
        {
            lock (s_gate)
            {
                return s_provider;
            }
        }
    }

    /// <summary>
    /// Registers the standalone FerroUI backend provider in <see cref="LibreWpfHostRegistry"/>,
    /// selects the portable WPF media backend, and wires FerroUI-backed portable services into
    /// <see cref="PortableWpfServiceRegistry"/>.
    /// </summary>
    public static FerroWpfBackendProvider Register(LibreWpfHostOptions? options = null)
    {
        LibreWpfHostOptions effective = (options ?? new LibreWpfHostOptions()).WithEnvironmentOverrides();
        if (effective.Backend == LibreWpfBackendKind.Auto)
        {
            effective.Backend = LibreWpfBackendKind.FerroUI;
        }

        // Select portable media transport before constructing WPF objects (idempotent).
        if (!PortableWpfRuntime.IsMediaBackendFrozen ||
            PortableWpfRuntime.ConfiguredMediaBackend == PortableWpfMediaBackend.Portable)
        {
            PortableWpfRuntime.SelectMediaBackend(PortableWpfMediaBackend.Portable);
        }

        FerroWpfBackendProvider provider;
        lock (s_gate)
        {
            if (s_provider is null)
            {
                s_provider = new FerroWpfBackendProvider();
            }

            provider = s_provider;
            provider.Initialize(effective);

            s_providerRegistration?.Dispose();
            s_providerRegistration = LibreWpfHostRegistry.RegisterProvider(provider);
            LibreWpfHostRegistry.SelectProvider(LibreWpfBackendKind.FerroUI);

            if (effective.RegisterPortableServices)
            {
                s_servicesRegistration?.Dispose();
                s_servicesRegistration = provider.RegisterPortableServices(effective);
            }
        }

        return provider;
    }

    /// <summary>
    /// SDK module-initializer bootstrap entry point invoked before WPF module constructors run.
    /// </summary>
    public static void Bootstrap(string? windowBackend = null, string? renderBackend = null)
    {
        // FerroUI renders into its own compositor target rather than a Win32 DWM Mica surface.
        // Without disabling Fluent's transparent backdrop trigger on Windows 11, Fluent Light
        // windows leave Window.Background transparent and composite over black.
        if (!AppContext.TryGetSwitch("Switch.System.Windows.Appearance.DisableFluentThemeWindowBackdrop", out _))
        {
            AppContext.SetSwitch("Switch.System.Windows.Appearance.DisableFluentThemeWindowBackdrop", true);
        }

        var options = new LibreWpfHostOptions
        {
            Backend = LibreWpfBackendKind.FerroUI,
        };

        if (LibreWpfHostOptions.TryParseWindowBackendKind(windowBackend, out LibreWpfWindowBackendKind parsedWin))
        {
            options.WindowBackend = parsedWin;
            if (parsedWin == LibreWpfWindowBackendKind.Headless)
            {
                options.Headless = true;
            }
        }

        if (LibreWpfHostOptions.TryParseRenderBackendKind(renderBackend, out LibreWpfRenderBackendKind parsedRen))
        {
            options.RenderBackend = parsedRen;
        }

        _ = Register(options);
    }

    /// <summary>
    /// Re-binds PresentationFramework and PresentationCore portable service registrars
    /// immediately after WPF module constructors execute during SDK bootstrap.
    /// </summary>
    public static void ActivatePortableServices()
    {
        FerroWpfBackendProvider? provider = CurrentProvider;
        provider?.ActivePortableServices?.BindFrameworkRegistrars();
    }

    /// <summary>
    /// Unregisters and disposes the active FerroUI platform provider (for shutdown or test isolation).
    /// </summary>
    public static void Unregister()
    {
        lock (s_gate)
        {
            s_servicesRegistration?.Dispose();
            s_servicesRegistration = null;
            s_providerRegistration?.Dispose();
            s_providerRegistration = null;
            s_provider?.Dispose();
            s_provider = null;
        }
    }
}
