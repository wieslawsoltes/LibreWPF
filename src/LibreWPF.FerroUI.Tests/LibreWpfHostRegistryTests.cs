using LibreWPF.Hosting;
using Xunit;

namespace LibreWPF.FerroUI.Tests;

[CollectionDefinition("HostRegistrySerial", DisableParallelization = true)]
public sealed class HostRegistrySerialCollection;

[Collection("HostRegistrySerial")]
public sealed class LibreWpfHostRegistryTests : IDisposable
{
    public LibreWpfHostRegistryTests()
    {
        LibreWpfHostRegistry.Reset();
    }

    public void Dispose()
    {
        LibreWpfHostRegistry.Reset();
    }

    [Fact]
    public void RegisterAndResolve_SelectsHighestPriorityAvailableProviderInAutoMode()
    {
        var lowProvider = new FakeBackendProvider("LowProGpu", LibreWpfBackendKind.ProGPU, priority: 10, isAvailable: true);
        var highProvider = new FakeBackendProvider("HighFerro", LibreWpfBackendKind.FerroUI, priority: 100, isAvailable: true);
        var unavailableHigher = new FakeBackendProvider("UnavailableFerro", LibreWpfBackendKind.FerroUI, priority: 200, isAvailable: false);

        using var _1 = LibreWpfHostRegistry.RegisterProvider(lowProvider);
        using var _2 = LibreWpfHostRegistry.RegisterProvider(highProvider);
        using var _3 = LibreWpfHostRegistry.RegisterProvider(unavailableHigher);

        ILibreWpfBackendProvider resolved = LibreWpfHostRegistry.Resolve(
            new LibreWpfHostOptions { Backend = LibreWpfBackendKind.Auto },
            getEnv: _ => null);

        Assert.Same(highProvider, resolved);
        Assert.Same(highProvider, LibreWpfHostRegistry.ActiveProvider);
        Assert.Equal(1, highProvider.InitializeCount);
    }

    [Fact]
    public void SelectProvider_ByKindAndByName_OverridesAutoPriority()
    {
        var ferro = new FakeBackendProvider("FerroUI", LibreWpfBackendKind.FerroUI, priority: 100, isAvailable: true);
        var progpu = new FakeBackendProvider("ProGPU", LibreWpfBackendKind.ProGPU, priority: 50, isAvailable: true);

        using var _1 = LibreWpfHostRegistry.RegisterProvider(ferro);
        using var _2 = LibreWpfHostRegistry.RegisterProvider(progpu);

        LibreWpfHostRegistry.SelectProvider(LibreWpfBackendKind.ProGPU);
        Assert.Same(progpu, LibreWpfHostRegistry.Resolve(getEnv: _ => null));

        LibreWpfHostRegistry.SelectProvider("FerroUI");
        Assert.Same(ferro, LibreWpfHostRegistry.Resolve(getEnv: _ => null));

        LibreWpfHostRegistry.ClearSelection();
        Assert.Same(ferro, LibreWpfHostRegistry.Resolve(getEnv: _ => null));
    }

    [Fact]
    public void EnvironmentVariableOverrides_ControlBackendWindowAndRenderSelection()
    {
        var ferro = new FakeBackendProvider("FerroUI", LibreWpfBackendKind.FerroUI, priority: 100, isAvailable: true);
        var progpu = new FakeBackendProvider("ProGPU", LibreWpfBackendKind.ProGPU, priority: 50, isAvailable: true);

        using var _1 = LibreWpfHostRegistry.RegisterProvider(ferro);
        using var _2 = LibreWpfHostRegistry.RegisterProvider(progpu);

        var env = new Dictionary<string, string?>
        {
            [LibreWpfHostOptions.EnvBackend] = "FerroUI",
            [LibreWpfHostOptions.EnvWindowBackend] = "Headless",
            [LibreWpfHostOptions.EnvRenderBackend] = "VelloCpu",
            [LibreWpfHostOptions.EnvHeadless] = "true",
            [LibreWpfHostOptions.EnvVSync] = "false",
            [LibreWpfHostOptions.EnvDebugOverlays] = "1",
            [LibreWpfHostOptions.EnvFerroHostLibPath] = "/custom/libferroui_host_capi.so",
        };

        ILibreWpfBackendProvider resolved = LibreWpfHostRegistry.Resolve(
            new LibreWpfHostOptions(),
            getEnv: k => env.TryGetValue(k, out string? v) ? v : null);

        Assert.Same(ferro, resolved);
        Assert.NotNull(ferro.LastOptions);
        Assert.Equal(LibreWpfBackendKind.FerroUI, ferro.LastOptions!.Backend);
        Assert.Equal(LibreWpfWindowBackendKind.Headless, ferro.LastOptions.WindowBackend);
        Assert.Equal(LibreWpfRenderBackendKind.VelloCpu, ferro.LastOptions.RenderBackend);
        Assert.True(ferro.LastOptions.Headless);
        Assert.False(ferro.LastOptions.VSync);
        Assert.True(ferro.LastOptions.DebugOverlays);
        Assert.Equal("/custom/libferroui_host_capi.so", ferro.LastOptions.NativeLibraryPath);

        // Explicit ProGPU env override picks ProGPU even when FerroUI has higher priority.
        env[LibreWpfHostOptions.EnvBackend] = "ProGPU";
        ILibreWpfBackendProvider resolvedProGpu = LibreWpfHostRegistry.Resolve(
            new LibreWpfHostOptions(),
            getEnv: k => env.TryGetValue(k, out string? v) ? v : null);
        Assert.Same(progpu, resolvedProGpu);
    }

    [Fact]
    public void DisposingRegistrationToken_UnregistersOnlyThatProvider()
    {
        var ferro = new FakeBackendProvider("FerroUI", LibreWpfBackendKind.FerroUI, priority: 100, isAvailable: true);
        var progpu = new FakeBackendProvider("ProGPU", LibreWpfBackendKind.ProGPU, priority: 50, isAvailable: true);

        IDisposable ferroReg = LibreWpfHostRegistry.RegisterProvider(ferro);
        using var _ = LibreWpfHostRegistry.RegisterProvider(progpu);

        Assert.Equal(2, LibreWpfHostRegistry.GetRegisteredProviders().Count);
        ferroReg.Dispose();
        Assert.Single(LibreWpfHostRegistry.GetRegisteredProviders());
        Assert.Same(progpu, LibreWpfHostRegistry.Resolve(getEnv: _ => null));
    }

    [Fact]
    public void ConcurrentRegisterAndResolve_IsThreadSafe()
    {
        var ferro = new FakeBackendProvider("FerroUI", LibreWpfBackendKind.FerroUI, priority: 100, isAvailable: true);
        using var _ = LibreWpfHostRegistry.RegisterProvider(ferro);

        Parallel.For(0, 64, i =>
        {
            var temp = new FakeBackendProvider($"Temp_{i}", LibreWpfBackendKind.ProGPU, priority: 1, isAvailable: true);
            using var reg = LibreWpfHostRegistry.RegisterProvider(temp);
            Assert.True(LibreWpfHostRegistry.TryResolve(new LibreWpfHostOptions(), out ILibreWpfBackendProvider? p, initialize: false, getEnv: _ => null));
            Assert.NotNull(p);
        });
    }

    private sealed class FakeBackendProvider : ILibreWpfBackendProvider
    {
        public FakeBackendProvider(string name, LibreWpfBackendKind kind, int priority, bool isAvailable)
        {
            Name = name;
            Kind = kind;
            Priority = priority;
            IsAvailable = isAvailable;
        }

        public string Name { get; }
        public LibreWpfBackendKind Kind { get; }
        public int Priority { get; }
        public bool IsAvailable { get; }
        public LibreWpfBackendCapabilities Capabilities => LibreWpfBackendCapabilities.HeadlessWindowing;
        public int InitializeCount { get; private set; }
        public LibreWpfHostOptions? LastOptions { get; private set; }

        public void Initialize(LibreWpfHostOptions options)
        {
            InitializeCount++;
            LastOptions = options;
        }

        public ILibreWpfWindowHost CreateWindowHost(LibreWpfWindowCreateOptions options, LibreWpfHostOptions? hostOptions = null)
            => throw new NotSupportedException();

        public ILibreWpfCompositionTarget CreateCompositionTarget(ILibreWpfWindowHost windowHost)
            => throw new NotSupportedException();

        public ILibreWpfCompositionTarget CreateOffscreenCompositionTarget(uint width, uint height, float scale = 1f)
            => throw new NotSupportedException();

        public ILibreWpfDispatcherPump CreateDispatcherPump(LibreWpfHostOptions? hostOptions = null)
            => throw new NotSupportedException();

        public IDisposable RegisterPortableServices(LibreWpfHostOptions? hostOptions = null)
            => new EmptyDisposable();

        private sealed class EmptyDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }
}
