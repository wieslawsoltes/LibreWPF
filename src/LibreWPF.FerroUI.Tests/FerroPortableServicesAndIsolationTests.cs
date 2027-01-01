using System.Reflection;
using FerroUI.Host.Interop;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;
using Xunit;

namespace LibreWPF.FerroUI.Tests;

[Collection("HostRegistrySerial")]
public sealed class FerroPortableServicesAndIsolationTests : IDisposable
{
    public FerroPortableServicesAndIsolationTests()
    {
        FerroWpfPlatform.Unregister();
        LibreWpfHostRegistry.Reset();
    }

    public void Dispose()
    {
        FerroWpfPlatform.Unregister();
        LibreWpfHostRegistry.Reset();
    }

    [Fact]
    public void FerroWpfPlatformRegister_WiresAllPortableServicesWithZeroProGpuOrSilkNetAssemblies()
    {
        var clipboardRegistrar = new FakeClipboardRegistrar(PortableWpfServiceKey.PresentationCore);
        var activationRegistrar = new FakeActivationRegistrar();
        using var clipReg = PortableWpfServiceRegistry.RegisterClipboardService(clipboardRegistrar);
        using var actReg = PortableWpfServiceRegistry.RegisterWindowActivationService(activationRegistrar);

        FerroWpfBackendProvider provider = FerroWpfPlatform.Register(new LibreWpfHostOptions
        {
            WindowBackend = LibreWpfWindowBackendKind.Headless,
            RenderBackend = LibreWpfRenderBackendKind.SoftwareHeadless,
            Headless = true,
        });

        Assert.Same(provider, FerroWpfPlatform.CurrentProvider);
        Assert.Same(provider, LibreWpfHostRegistry.Resolve(initialize: false, getEnv: _ => null));
        Assert.Equal(PortableWpfMediaBackend.Portable, PortableWpfRuntime.ConfiguredMediaBackend);

        // Verify all portable service slots are populated with FerroUI implementations
        Assert.True(PortableWpfServiceRegistry.TryGetDisplayMetricsSource(
            PortableWpfServiceKey.PresentationFramework, out IPortableDisplayMetricsSource displaySource));
        Assert.IsType<FerroDisplayMetricsSource>(displaySource);

        Assert.True(PortableWpfServiceRegistry.TryGetTextFormatting(out IPortableTextFormatting textSvc));
        Assert.IsType<FerroTextFormattingService>(textSvc);

        Assert.True(PortableWpfServiceRegistry.TryGetGeometryOperations(out IPortableGeometryOperations geomSvc));
        Assert.IsType<FerroGeometryOperationsService>(geomSvc);

        Assert.True(PortableWpfServiceRegistry.TryGetPopupService(
            PortableWpfServiceKey.PresentationFramework, out IPortablePopupServiceRegistrar popupSvc));
        Assert.NotNull(popupSvc);

        Assert.NotNull(PortableWpfServiceRegistry.NativeInputPump);
        Assert.True(clipboardRegistrar.IsRegistered);
        Assert.NotNull(activationRegistrar.RegisteredCallbacks);
        Assert.NotNull(activationRegistrar.RegisteredCallbacks.AttachRoot);

        // Verify ZERO Silk.NET and ZERO ProGPU runtime assemblies are referenced or loaded!
        VerifyZeroProGpuOrSilkNetReferences(typeof(LibreWpfHostRegistry).Assembly);
        VerifyZeroProGpuOrSilkNetReferences(typeof(FerroWpfPlatform).Assembly);

        foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
        {
            string? name = loaded.GetName().Name;
            if (string.IsNullOrEmpty(name)) continue;
            Assert.False(name.StartsWith("Silk.NET", StringComparison.OrdinalIgnoreCase),
                $"Silk.NET assembly '{name}' must not be loaded by standalone FerroUI backend.");
            Assert.False(name.Equals("ProGPU.Wpf", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ProGPU.Backend", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ProGPU.Scene", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ProGPU.DirectX", StringComparison.OrdinalIgnoreCase),
                $"ProGPU assembly '{name}' must not be loaded by standalone FerroUI backend.");
        }
    }

    [Fact]
    public void DisplayMetricsComputation_HandlesHighDpiAndMultiMonitorUnion()
    {
        FerroHostScreenInfo[] screens =
        [
            new()
            {
                BoundsX = 0, BoundsY = 0, BoundsW = 3840, BoundsH = 2160,
                WorkX = 0, WorkY = 80, WorkW = 3840, WorkH = 2000,
                Scaling = 2.0f, IsPrimary = 1u,
            },
            new()
            {
                BoundsX = 1920, BoundsY = 0, BoundsW = 1920, BoundsH = 1080,
                WorkX = 1920, WorkY = 0, WorkW = 1920, WorkH = 1040,
                Scaling = 1.0f, IsPrimary = 0u,
            },
        ];

        Assert.True(FerroDisplayMetricsSource.TryComputeDisplayMetrics(screens, out PortableDisplayMetrics metrics));
        Assert.Equal(1920.0, metrics.PrimaryScreen.Width, 3);
        Assert.Equal(1080.0, metrics.PrimaryScreen.Height, 3);
        Assert.Equal(40.0, metrics.PrimaryWorkArea.Y, 3);
        Assert.Equal(1000.0, metrics.PrimaryWorkArea.Height, 3);
        Assert.Equal(3840.0, metrics.VirtualScreen.Width, 3);
        Assert.Equal(1080.0, metrics.VirtualScreen.Height, 3);
    }

    [Fact]
    public void TextFormattingAndGeometryServices_FormatHitTestAndCombineCleanly()
    {
        FerroWpfBackendProvider provider = FerroWpfPlatform.Register(new LibreWpfHostOptions { Headless = true });

        Assert.True(PortableWpfServiceRegistry.TryGetTextFormatting(out IPortableTextFormatting textSvc));
        var font = new PortableTextFont(ReadOnlyMemory<byte>.Empty, 0, 1000);
        IPortableTextParagraph para = textSvc.Format(new PortableTextParagraphRequest(
            "Hello".AsMemory(), font, 16f, 0f, 400f, false, PortableTextAlignment.Left));

        Assert.Equal(5, para.Glyphs.Length);
        Assert.Equal(1, para.Lines.Length);
        Assert.True(para.Lines.Span[0].Width > 0f);

        PortableTextHit hitStart = para.HitTest(0, 0f);
        Assert.Equal(0, hitStart.Position);
        PortableTextHit hitEnd = para.HitTest(0, 1000f);
        Assert.Equal(4, hitEnd.Position);
        Assert.True(hitEnd.Trailing);
        Assert.Equal(1, para.GetNextLogicalCaret(0, 0, previous: false));

        Span<PortableRect> sel = stackalloc PortableRect[2];
        int selCount = para.GetSelection(0, 1, 4, sel);
        Assert.Equal(1, selCount);
        Assert.True(sel[0].Width > 0);

        Assert.True(PortableWpfServiceRegistry.TryGetGeometryOperations(out IPortableGeometryOperations geomSvc));
        var pathA = new PortableGeometryPath
        {
            Figures =
            [
                new PortablePathFigure
                {
                    StartPoint = new PortablePoint(0, 0),
                    IsClosed = true,
                    Segments =
                    [
                        PortablePathSegment.Line(new PortablePoint(100, 0), false, true),
                        PortablePathSegment.Line(new PortablePoint(100, 100), false, true),
                        PortablePathSegment.Line(new PortablePoint(0, 100), false, true),
                    ],
                },
            ],
        };
        var opA = new PortableGeometryOperand { Kind = PortableGeometryOperandKind.Path, Path = pathA };
        PortableRect boundsA = geomSvc.GetBounds(opA, PortableMatrix3x2.Identity, skipHollows: false);
        Assert.Equal(100.0, boundsA.Width, 1);
        Assert.Equal(100.0, boundsA.Height, 1);
        Assert.True(geomSvc.FillContains(opA, new PortablePoint(50, 50), 0.1, false));
        Assert.False(geomSvc.FillContains(opA, new PortablePoint(200, 200), 0.1, false));

        var pathB = new PortableGeometryPath
        {
            Figures =
            [
                new PortablePathFigure
                {
                    StartPoint = new PortablePoint(50, 0),
                    IsClosed = true,
                    Segments =
                    [
                        PortablePathSegment.Line(new PortablePoint(150, 0), false, true),
                        PortablePathSegment.Line(new PortablePoint(150, 100), false, true),
                        PortablePathSegment.Line(new PortablePoint(50, 100), false, true),
                    ],
                },
            ],
        };
        var opB = new PortableGeometryOperand { Kind = PortableGeometryOperandKind.Path, Path = pathB };
        PortableGeometryPath combined = geomSvc.Combine(
            opA, opB, PortableGeometryCombineMode.Union, PortableMatrix3x2.Identity, 0.1, false);
        Assert.Equal(PortableGeometryPathKind.Path, combined.Kind);
        Assert.True(combined.Figures.Length >= 2);
        Assert.Equal(150.0, combined.Bounds.Width, 1);

        Assert.NotNull(provider);
    }

    [Fact]
    public void PopupService_ManagesFullPopupLifecycle()
    {
        FerroWpfBackendProvider provider = FerroWpfPlatform.Register(new LibreWpfHostOptions { Headless = true });
        FerroPopupService popupSvc = provider.ActivePortableServices!.PopupService;

        var req = new PortablePopupCreateRequest(null, null, IntPtr.Zero, 100, 200, true, true);
        Assert.True(popupSvc.TryCreatePopup(req, out object? source));
        Assert.NotNull(source);
        Assert.Equal(1, popupSvc.ActivePopupCount);

        Assert.True(popupSvc.TrySetPopupPosition(source!, 150, 250));
        Assert.True(popupSvc.TrySetPopupSize(source!, 320, 240));
        Assert.True(popupSvc.TryShowPopup(source!));
        Assert.True(popupSvc.TrySetPopupHitTestable(source!, false));
        Assert.True(popupSvc.TryHidePopup(source!));
        Assert.True(popupSvc.TryDestroyPopup(source!));
        Assert.Equal(0, popupSvc.ActivePopupCount);
    }

    [Fact]
    public void BitmapPixelConverter_ConvertsBgra32Rgb24AndGray8ToRgba8Accurately()
    {
        // Bgra32: B=10, G=20, R=30, A=40 -> RGBA8: R=30, G=20, B=10, A=40
        var bgra = new PortableBitmapSourcePixels(1, 1, 96, 96, 4, PortablePixelDataFormat.Bgra32, [10, 20, 30, 40]);
        byte[] dst = new byte[4];
        FerroWpfResourceCache.ConvertToRgba8(bgra, dst, 4);
        Assert.Equal([30, 20, 10, 40], dst);

        // Rgb24: R=11, G=22, B=33 -> RGBA8: R=11, G=22, B=33, A=255
        var rgb24 = new PortableBitmapSourcePixels(1, 1, 96, 96, 3, PortablePixelDataFormat.Rgb24, [11, 22, 33]);
        FerroWpfResourceCache.ConvertToRgba8(rgb24, dst, 4);
        Assert.Equal([11, 22, 33, 255], dst);

        // Gray8: 128 -> RGBA8: 128, 128, 128, 255
        var gray8 = new PortableBitmapSourcePixels(1, 1, 96, 96, 1, PortablePixelDataFormat.Gray8, [128]);
        FerroWpfResourceCache.ConvertToRgba8(gray8, dst, 4);
        Assert.Equal([128, 128, 128, 255], dst);
    }

    [Fact]
    public void SdkAndProGpuAdapterContractInvariants_RemainPreserved()
    {
        string repoRoot = FindRepoRoot();
        string adapterSource = File.ReadAllText(Path.Combine(repoRoot, "src", "ProGPU.Wpf", "ProGpuWpfBackendProvider.cs"));
        string[] forbiddenReflectionMarkers =
        [
            "using System.Reflection",
            "System.Reflection.Assembly",
            "TargetInvocationException",
            "Type.GetType",
            "GetType()",
            "BindingFlags",
            "GetProperty(",
            "GetMethod(",
            "GetField(",
            "GetConstructor(",
            "Activator.CreateInstance",
            "Assembly.Load",
        ];
        foreach (string marker in forbiddenReflectionMarkers)
        {
            Assert.DoesNotContain(marker, adapterSource, StringComparison.Ordinal);
        }

        string bootstrap = File.ReadAllText(Path.Combine(repoRoot, "packaging", "ProGPU.Wpf.Sdk", "targets", "ProGPU.Wpf.Sdk.PortableBootstrap.cs"));
        int nativeServicesIdx = bootstrap.IndexOf("ProGpuWpfNativeMediaServices.Initialize();", StringComparison.Ordinal);
        int firstRunModuleIdx = bootstrap.IndexOf("RuntimeHelpers.RunModuleConstructor(", StringComparison.Ordinal);
        Assert.True(nativeServicesIdx >= 0 && firstRunModuleIdx > nativeServicesIdx);

        int managedStart = bootstrap.IndexOf("#if !PROGPU_WPF_NATIVE_MIL", StringComparison.Ordinal);
        int managedEnd = bootstrap.IndexOf("#endif", managedStart, StringComparison.Ordinal);
        string nativeStartup = bootstrap.Remove(managedStart, managedEnd - managedStart);
        Assert.DoesNotContain("OperatingSystem.IsWindows()", nativeStartup, StringComparison.Ordinal);
        Assert.DoesNotContain("GetTypes(", bootstrap, StringComparison.Ordinal);
        Assert.DoesNotContain("GetMethod(", bootstrap, StringComparison.Ordinal);
        Assert.DoesNotContain("Activator", bootstrap, StringComparison.Ordinal);

        string sdkProps = File.ReadAllText(Path.Combine(repoRoot, "packaging", "ProGPU.Wpf.Sdk", "Sdk", "Sdk.props"));
        Assert.Contains("<ProGpuWpfPlatform Condition=\"'$(ProGpuWpfPlatform)' == ''\">SilkNet</ProGpuWpfPlatform>", sdkProps, StringComparison.Ordinal);
        Assert.Contains("<ProGpuWpfRenderingBackend Condition=\"'$(ProGpuWpfRenderingBackend)' == ''\">ProGPU</ProGpuWpfRenderingBackend>", sdkProps, StringComparison.Ordinal);
        Assert.Contains("<LibreWpfBackend Condition=\"'$(LibreWpfBackend)' == ''\"></LibreWpfBackend>", sdkProps, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Microsoft.Dotnet.Wpf.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate LibreWPF repository root.");
    }

    private static void VerifyZeroProGpuOrSilkNetReferences(Assembly asm)
    {
        foreach (AssemblyName refName in asm.GetReferencedAssemblies())
        {
            string name = refName.Name ?? string.Empty;
            Assert.False(name.StartsWith("Silk.NET", StringComparison.OrdinalIgnoreCase),
                $"Assembly '{asm.GetName().Name}' must not reference Silk.NET ('{name}').");
            Assert.False(name.Equals("ProGPU.Wpf", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ProGPU.Backend", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ProGPU.Scene", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ProGPU.DirectX", StringComparison.OrdinalIgnoreCase),
                $"Assembly '{asm.GetName().Name}' must not reference ProGPU ('{name}').");
        }
    }

    private sealed class FakeClipboardRegistrar(PortableWpfServiceKey key) : IPortableClipboardServiceRegistrar
    {
        public PortableWpfServiceKey ServiceKey { get; } = key;
        public bool IsRegistered { get; private set; }

        public IDisposable Register(Func<string?> getText, Action<string?> setText)
        {
            IsRegistered = true;
            return new ActionDisposable(() => IsRegistered = false);
        }

        public void Clear() => IsRegistered = false;
    }

    private sealed class FakeActivationRegistrar : IPortableWindowActivationServiceRegistrar
    {
        public PortableWpfServiceKey ServiceKey => PortableWpfServiceKey.PresentationFramework;
        public PortableWindowActivationCallbacks? RegisteredCallbacks { get; private set; }

        public void Register(PortableWindowActivationCallbacks callbacks) => RegisteredCallbacks = callbacks;
        public bool TryIsCurrentApplicationMainWindow(object window, out bool isMainWindow) { isMainWindow = false; return true; }
        public bool TryCloseWindow(object window, out PortableWindowCloseResult result) { result = PortableWindowCloseResult.NotInvoked; return true; }
        public bool TrySetActivationState(object window, bool isActive) => true;
        public bool TryBeginInvokeInput(object window, Action callback) { callback(); return true; }
        public bool TryProcessInputEvent(object window, PortableWindowInputEvent input) => true;
        public bool TryFlushDispatcherOperations(object window, string markerPriorityName, TimeSpan? timeout) => true;
        public bool TryProcessDragDropEvent(object window, int dragDropEventKind, string[] files, string? text, double x, double y, int allowedEffects, int acceptedEffect, out int result)
        {
            result = 0;
            return false;
        }
        public void Clear() => RegisteredCallbacks = null;
    }

    private sealed class ActionDisposable(Action action) : IDisposable
    {
        private Action? _action = action;
        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }
}
