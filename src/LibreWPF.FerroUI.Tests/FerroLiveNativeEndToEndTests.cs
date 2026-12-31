using FerroUI.Host.Interop;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;
using Xunit;

namespace LibreWPF.FerroUI.Tests;

[Collection("HostRegistrySerial")]
public sealed class FerroLiveNativeEndToEndTests : IDisposable
{
    private readonly ITestOutputHelper _output;

    public FerroLiveNativeEndToEndTests(ITestOutputHelper output)
    {
        _output = output;
        FerroWpfPlatform.Unregister();
        LibreWpfHostRegistry.Reset();
    }

    public void Dispose()
    {
        FerroWpfPlatform.Unregister();
        LibreWpfHostRegistry.Reset();
    }

    [Fact]
    public void LiveNativeEndToEnd_HeadlessWindowEventRingRetainedScenePixelsHitTestAnimationAndText()
    {
        if (!FerroHostLibraryLoader.IsAvailable)
        {
            _output.WriteLine(
                $"[FerroLiveNativeEndToEndTests] Native library '{FerroHostNative.LibraryName}' not available in this environment " +
                $"(set FERROUI_HOST_LIB_PATH to run live native verification). LastLoadError: {FerroHostLibraryLoader.LastLoadError}");
            return;
        }

        _output.WriteLine(
            $"[FerroLiveNativeEndToEndTests] Running live native verification against '{FerroHostLibraryLoader.LoadedLibraryPath}' " +
            $"(Capabilities={FerroHostLibraryLoader.Capabilities}).");

        FerroWpfBackendProvider provider = FerroWpfPlatform.Register(new LibreWpfHostOptions
        {
            Backend = LibreWpfBackendKind.FerroUI,
            WindowBackend = LibreWpfWindowBackendKind.Headless,
            RenderBackend = LibreWpfRenderBackendKind.Auto,
            Headless = true,
        });

        Assert.True(provider.IsAvailable);
        Assert.True((provider.Capabilities & LibreWpfBackendCapabilities.HeadlessWindowing) != 0);

        // 1. Headless window + 'FHE1' PostUserEvent round-trip
        using ILibreWpfWindowHost window = provider.CreateWindowHost(new LibreWpfWindowCreateOptions
        {
            Title = "LibreWPF FerroUI Live Test",
            Width = 256,
            Height = 192,
            Visible = true,
        });
        Assert.NotEqual(0UL, window.HostWindowId);

        ILibreWpfDispatcherPump pump = provider.CreateDispatcherPump();
        ulong receivedTag = 0;
        ulong receivedPayload = 0;
        pump.UserEventReceived += (t, p) => { receivedTag = t; receivedPayload = p; };
        pump.PostUserEvent(0x1234_5678UL, 0xDEAD_BEEFUL);
        int pumped = pump.PumpEvents(timeoutMs: 10);
        Assert.True(pumped >= 1);
        Assert.Equal(0x1234_5678UL, receivedTag);
        Assert.Equal(0xDEAD_BEEFUL, receivedPayload);

        // 2. Offscreen retained WPF visual tree -> 'FHS1' 1-P/Invoke submit -> RGBA pixel verification
        using ILibreWpfCompositionTarget target = provider.CreateOffscreenCompositionTarget(200, 120, 1f);
        target.DrawingSink.SetClearColor(LibreWpfColor.FromRgba(16, 24, 32, 255));

        var redCard = new FerroSceneCommandRingTests.MockVisual
        {
            Bounds = new PortableRect(20, 20, 80, 60),
            DrawingContent = new FerroSceneCommandRingTests.MockGeometryDrawing(
                new FerroSceneCommandRingTests.MockPrimitiveGeometrySource(
                    PortablePrimitiveGeometry.Rectangle(new PortableRect(0, 0, 80, 60), 0, 0, PortableMatrix3x2.Identity)),
                new FerroSceneCommandRingTests.MockBrushSource(
                    PortableBrush.SolidColor(new PortableColor(255, 220, 40, 40))),
                null),
        };
        var root = new FerroSceneCommandRingTests.MockVisual
        {
            Bounds = new PortableRect(0, 0, 200, 120),
            Children = [redCard],
        };

        uint rootId = target.SyncVisualTree(root);
        Assert.NotEqual(0u, rootId);
        LibreWpfFrameStats stats = target.SubmitAndRender(0.0);
        Assert.True(stats.VisualsRendered >= 1);

        byte[] rgba = target.ReadPixelsRgba(out uint w, out uint h, out uint stride);
        Assert.Equal(200u, w);
        Assert.Equal(120u, h);
        Assert.True(stride >= 800u);
        Assert.True(rgba.Length >= (int)(stride * h));

        // Center of redCard at (60, 50) should be predominantly red (220, 40, 40, 255).
        int redOffset = (int)(50 * stride + 60 * 4);
        Assert.True(rgba[redOffset + 0] > 180, $"Expected red pixel R>180, got ({rgba[redOffset]},{rgba[redOffset + 1]},{rgba[redOffset + 2]},{rgba[redOffset + 3]}).");
        Assert.True(rgba[redOffset + 1] < 80);
        Assert.True(rgba[redOffset + 2] < 80);
        Assert.Equal(255, rgba[redOffset + 3]);

        // PNG encoding verification (8-byte PNG signature)
        byte[] png = target.EncodePng();
        Assert.True(png.Length > 32);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);

        // 3. Native Rust front-to-back hit-testing mapped back to exact WPF visual
        var hits = new LibreWpfHitTestResult[8];
        int hitCount = target.HitTestPoint(60f, 50f, hits);
        Assert.True(hitCount >= 1);
        Assert.Same(redCard, hits[0].SourceVisual);

        // 4. Native scalar animation stepping
        Assert.True(((FerroWpfCompositionTarget)target).VisualTreeWalker.TryGetVisualId(redCard, out uint redCardId));
        target.StartScalarAnimation(redCardId, LibreWpfAnimationProperty.Opacity, 1.0f, 0.25f, 1.0, LibreWpfEasingKind.EaseOutCubic);
        LibreWpfFrameStats animStats = target.SubmitAndRender(0.5);
        Assert.True(animStats.ActiveAnimations >= 1);
        target.StopAnimation(redCardId);

        // 5. Native text measurement via ferro_host_text_measure_utf8
        LibreWpfTextMetrics textMetrics = provider.ActivePortableServices!.TextFormatting.MeasureText("LibreWPF on FerroUI", 16f);
        Assert.True(textMetrics.Width > 0f);
        Assert.True(textMetrics.Height > 0f);
    }

    [Fact]
    public void LiveNativeAllCompiledBackends_RenderScenePixelsHitTestAndResources()
    {
        if (!FerroHostLibraryLoader.IsAvailable)
        {
            _output.WriteLine(
                $"[FerroLiveNativeEndToEndTests] Native library '{FerroHostNative.LibraryName}' not available; skipping multi-backend matrix.");
            return;
        }

        FerroHostCapabilities caps = FerroHostLibraryLoader.Capabilities;
        var backends = new List<(LibreWpfRenderBackendKind Requested, FerroHostRenderBackend? ExpectedActive)>
        {
            (LibreWpfRenderBackendKind.Auto, null),
        };

        if ((caps & FerroHostCapabilities.RenVelloCpu) != 0)
        {
            backends.Add((LibreWpfRenderBackendKind.VelloCpu, FerroHostRenderBackend.VelloCpu));
        }
        if ((caps & FerroHostCapabilities.RenVelloHybrid) != 0)
        {
            backends.Add((LibreWpfRenderBackendKind.VelloHybrid, FerroHostRenderBackend.VelloHybrid));
        }
        if ((caps & FerroHostCapabilities.RenVelloGpu) != 0)
        {
            backends.Add((LibreWpfRenderBackendKind.VelloGpu, FerroHostRenderBackend.VelloGpu));
        }
        if ((caps & FerroHostCapabilities.RenSkia) != 0)
        {
            backends.Add((LibreWpfRenderBackendKind.Skia, FerroHostRenderBackend.Skia));
        }
        if ((caps & FerroHostCapabilities.RenSkiaGraphite) != 0)
        {
            backends.Add((LibreWpfRenderBackendKind.SkiaGraphite, FerroHostRenderBackend.SkiaGraphite));
        }
        if ((caps & FerroHostCapabilities.RenDirect2D) != 0)
        {
            backends.Add((LibreWpfRenderBackendKind.Direct2D, FerroHostRenderBackend.Direct2D));
        }
        if ((caps & FerroHostCapabilities.RenQuartz) != 0)
        {
            backends.Add((LibreWpfRenderBackendKind.Quartz, FerroHostRenderBackend.Quartz));
        }
        if ((caps & FerroHostCapabilities.RenProGpu) != 0)
        {
            backends.Add((LibreWpfRenderBackendKind.ProGpu, FerroHostRenderBackend.ProGpu));
        }
        if ((caps & FerroHostCapabilities.RenProGpuRust) != 0)
        {
            backends.Add((LibreWpfRenderBackendKind.ProGpuRust, FerroHostRenderBackend.ProGpuRust));
        }
        if ((caps & (FerroHostCapabilities.RenVelloCpu | FerroHostCapabilities.RenSkia)) != 0)
        {
            backends.Add((LibreWpfRenderBackendKind.SoftwareHeadless, FerroHostRenderBackend.SoftwareHeadless));
        }

        _output.WriteLine($"[MultiBackend] Testing {backends.Count} compiled FerroUI backends (caps={caps}):");

        foreach ((LibreWpfRenderBackendKind requested, FerroHostRenderBackend? expectedActive) in backends)
        {
            FerroWpfPlatform.Unregister();
            LibreWpfHostRegistry.Reset();

            FerroWpfBackendProvider provider = FerroWpfPlatform.Register(new LibreWpfHostOptions
            {
                Backend = LibreWpfBackendKind.FerroUI,
                WindowBackend = LibreWpfWindowBackendKind.Headless,
                RenderBackend = requested,
                Headless = true,
            });

            FerroRenderer renderer = provider.GetOrCreateRenderer();
            if (expectedActive.HasValue)
            {
                Assert.Equal(expectedActive.Value, renderer.Backend);
            }

            using ILibreWpfCompositionTarget target = provider.CreateOffscreenCompositionTarget(160, 96, 1f);
            target.DrawingSink.SetClearColor(LibreWpfColor.FromRgba(12, 18, 28, 255));

            var redCard = new FerroSceneCommandRingTests.MockVisual
            {
                Bounds = new PortableRect(0, 0, 56, 48),
                State = new PortableVisualState { HasOffset = true, Offset = new PortablePoint(12, 12) },
                DrawingContent = new FerroSceneCommandRingTests.MockGeometryDrawing(
                    new FerroSceneCommandRingTests.MockPrimitiveGeometrySource(
                        PortablePrimitiveGeometry.Rectangle(new PortableRect(0, 0, 56, 48), 0, 0, PortableMatrix3x2.Identity)),
                    new FerroSceneCommandRingTests.MockBrushSource(
                        PortableBrush.SolidColor(new PortableColor(255, 225, 30, 30))),
                    null),
            };
            var blueCard = new FerroSceneCommandRingTests.MockVisual
            {
                Bounds = new PortableRect(0, 0, 56, 48),
                State = new PortableVisualState { HasOffset = true, Offset = new PortablePoint(84, 12) },
                DrawingContent = new FerroSceneCommandRingTests.MockGeometryDrawing(
                    new FerroSceneCommandRingTests.MockPrimitiveGeometrySource(
                        PortablePrimitiveGeometry.Rectangle(new PortableRect(0, 0, 56, 48), 0, 0, PortableMatrix3x2.Identity)),
                    new FerroSceneCommandRingTests.MockBrushSource(
                        PortableBrush.SolidColor(new PortableColor(255, 30, 90, 235))),
                    null),
            };
            var root = new FerroSceneCommandRingTests.MockVisual
            {
                Bounds = new PortableRect(0, 0, 160, 96),
                Children = [redCard, blueCard],
            };

            Assert.NotEqual(0u, target.SyncVisualTree(root));
            LibreWpfFrameStats stats = target.SubmitAndRender(0.0);
            Assert.True(stats.VisualsRendered >= 2, $"Backend {requested} rendered {stats.VisualsRendered} visuals.");

            byte[] rgba = target.ReadPixelsRgba(out uint w, out uint h, out uint stride);
            Assert.Equal(160u, w);
            Assert.Equal(96u, h);

            int redOff = (int)(36 * stride + 40 * 4);
            Assert.True(
                rgba[redOff + 0] > 180 && rgba[redOff + 1] < 80 && rgba[redOff + 2] < 80 && rgba[redOff + 3] > 240,
                $"Backend {requested} (active={renderer.Backend}) red pixel mismatch: ({rgba[redOff]},{rgba[redOff + 1]},{rgba[redOff + 2]},{rgba[redOff + 3]}).");

            int blueOff = (int)(36 * stride + 112 * 4);
            Assert.True(
                rgba[blueOff + 0] < 80 && rgba[blueOff + 2] > 180 && rgba[blueOff + 3] > 240,
                $"Backend {requested} (active={renderer.Backend}) blue pixel mismatch: ({rgba[blueOff]},{rgba[blueOff + 1]},{rgba[blueOff + 2]},{rgba[blueOff + 3]}).");

            byte[] png = target.EncodePng();
            Assert.True(png.Length > 32, $"Backend {requested} PNG too small: {png.Length}");
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);

            var hits = new LibreWpfHitTestResult[4];
            int hitCount = target.HitTestPoint(40f, 36f, hits);
            Assert.True(hitCount >= 1, $"Backend {requested} hit-test returned 0 hits.");
            Assert.Same(redCard, hits[0].SourceVisual);

            LibreWpfTextMetrics tm = provider.ActivePortableServices!.TextFormatting.MeasureText("LibreWPF", 14f);
            Assert.True(tm.Width > 0f && tm.Height > 0f, $"Backend {requested} text measurement failed.");

            _output.WriteLine($"  [PASS] {requested,-18} -> active={renderer.Backend,-18} red=({rgba[redOff]},{rgba[redOff + 1]},{rgba[redOff + 2]}) blue=({rgba[blueOff]},{rgba[blueOff + 1]},{rgba[blueOff + 2]}) png={png.Length}B");
        }
    }
}
