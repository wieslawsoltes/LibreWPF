using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FerroUI.Host.Interop;
using LibreWPF.FerroUI;
using LibreWPF.Hosting;
using Xunit;

namespace LibreWPF.FerroUI.Tests;

public sealed class FerroWpfAllPlatformTests
{
    [Fact]
    public void AbiV13StructSizesMatchNativeHeader()
    {
        Assert.Equal(48, Unsafe.SizeOf<FerroHostInsets>());
        Assert.Equal(32, Unsafe.SizeOf<FerroHostTextInputOptions>());
        Assert.Equal(32, Unsafe.SizeOf<FerroHostThemeInfo>());
        Assert.Equal(96, Unsafe.SizeOf<FerroHostEventRecord>());
        Assert.Equal(120, Unsafe.SizeOf<FerroHostUiQuad>());
    }

    [Fact]
    public void DispatcherPumpInjectsAndRoutesV13MobileBrowserEvents()
    {
        using var pump = new FerroWpfDispatcherPump(eventLoop: null, ownsEventLoop: false);

        float topInset = 0f;
        bool paneOpen = false;
        uint backPhase = 0u;
        ulong asyncReqId = 0UL;
        bool isDark = false;

        pump.InsetsChanged += (_, _, t, _, _, _) => topInset = t;
        pump.InputPaneChanged += (_, open, _, _, _, _) => paneOpen = open;
        pump.BackRequested += (_, phase, _, _, _, _) => backPhase = phase;
        pump.AsyncResultReceived += (reqId, _, _) => asyncReqId = reqId;
        pump.ThemeChanged += (dark, _) => isDark = dark;

        FerroHostEventRecord[] records =
        [
            new() { Kind = FerroHostEventKind.InsetsChanged, Window = 1, F32_1 = 48f, Flags = 1u },
            new() { Kind = FerroHostEventKind.InputPaneChanged, Window = 1, Flags = 1u, F32_3 = 310f },
            new() { Kind = FerroHostEventKind.BackRequested, Window = 1, Flags = 2u },
            new() { Kind = FerroHostEventKind.AsyncResult, U64_0 = 77UL, I32_0 = 0, I32_1 = 24 },
            new() { Kind = FerroHostEventKind.ThemeChanged, Flags = 1u },
        ];
        pump.InjectEvents(records);

        Assert.Equal(48f, topInset);
        Assert.True(paneOpen);
        Assert.Equal(2u, backPhase);
        Assert.Equal(77UL, asyncReqId);
        Assert.True(isDark);
    }

    [Fact]
    public void RecordingCompositionTargetSupportsSetRawHandleAndReadback()
    {
        using var target = FerroWpfCompositionTarget.CreateRecordingTarget(640, 480, 2f);
        var handles = new FerroHostRawHandles
        {
            WindowKind = FerroHostRawWindowKind.AndroidNdk,
            DisplayKind = FerroHostRawDisplayKind.Android,
            WindowPtr = 0x1234UL,
        };
        target.SetRawHandle(in handles, 1080, 2400, 3f);
        Assert.Equal(1080u, target.PixelWidth);
        Assert.Equal(2400u, target.PixelHeight);
        Assert.Equal(3f, target.ScaleFactor);

        byte[] empty = target.ReadPixelsRgba(out uint w, out uint h, out uint stride);
        Assert.Empty(empty);
        Assert.Equal(0u, w);
        Assert.Equal(0u, h);
        Assert.Equal(0u, stride);
    }

    [Fact]
    public void SyncVisualTreeWithOverlayPopupsWrapsAndUnwrapsCleanly()
    {
        using var target = FerroWpfCompositionTarget.CreateRecordingTarget(400, 800, 2f);
        var mainRoot = new SimpleBoxVisual(400, 800);
        var popupRoot = new SimpleBoxVisual(200, 120);

        uint baseRootId = target.SyncVisualTree(mainRoot);
        Assert.NotEqual(0u, baseRootId);
        Assert.Equal(1, target.VisualTreeWalker.RetainedVisualCount);

        PortableOverlayVisual[] overlays = [new PortableOverlayVisual(popupRoot, 40f, 120f, IsHitTestVisible: true)];
        uint overlayWrapperId = target.SyncVisualTree(mainRoot, overlays);
        Assert.NotEqual(baseRootId, overlayWrapperId);
        Assert.Equal(2, target.VisualTreeWalker.RetainedVisualCount);

        // Removing overlays restores direct base root
        uint restoredRootId = target.SyncVisualTree(mainRoot);
        Assert.Equal(baseRootId, restoredRootId);
        Assert.Equal(1, target.VisualTreeWalker.RetainedVisualCount);
    }

    [Fact]
    public void TouchDragBeyondSlopConvertsTapIntoScrollWheel()
    {
        using var pump = new FerroWpfDispatcherPump(eventLoop: null, ownsEventLoop: false);
        using var host = FerroWpfWindowHost.CreateSynthetic(42UL, pump);

        var received = new List<LibreWpfHostInputEventKind>();
        double totalWheelY = 0.0;
        host.InputReceived += e =>
        {
            received.Add(e.Kind);
            if (e.Kind == LibreWpfHostInputEventKind.PointerWheel)
            {
                totalWheelY += e.DeltaY;
            }
        };

        // Touch down at (100, 300), drag up 40 DIPs to (100, 260), then lift
        pump.InjectEvents(
        [
            new FerroHostEventRecord { Kind = FerroHostEventKind.Touch, Window = 42UL, Flags = 0u, F32_0 = 100f, F32_1 = 300f, U64_0 = 1UL },
            new FerroHostEventRecord { Kind = FerroHostEventKind.Touch, Window = 42UL, Flags = 1u, F32_0 = 100f, F32_1 = 260f, U64_0 = 1UL },
            new FerroHostEventRecord { Kind = FerroHostEventKind.Touch, Window = 42UL, Flags = 2u, F32_0 = 100f, F32_1 = 260f, U64_0 = 1UL },
        ]);

        Assert.Contains(LibreWpfHostInputEventKind.PointerDown, received);
        Assert.Contains(LibreWpfHostInputEventKind.PointerLeave, received);
        Assert.Contains(LibreWpfHostInputEventKind.PointerWheel, received);
        Assert.DoesNotContain(LibreWpfHostInputEventKind.PointerUp, received);
        Assert.True(totalWheelY < 0f);
    }

    [Fact]
    public void ExternalHiDpiResizeIgnoresStaleHeadlessResizedEvents()
    {
        using var pump = new FerroWpfDispatcherPump(eventLoop: null, ownsEventLoop: false);
        using var host = FerroWpfWindowHost.CreateSynthetic(77UL, pump);

        host.NotifyExternalResize(1080u, 2400u, 2.625f);
        Assert.Equal(2.625, host.ScaleFactor, precision: 3);
        Assert.InRange(host.Width, 411.0, 412.0);
        Assert.InRange(host.Height, 914.0, 915.0);

        // Simulate a stale 1x Resized event from a backing Headless window
        pump.InjectEvents(
        [
            new FerroHostEventRecord
            {
                Kind = FerroHostEventKind.Resized,
                Window = 77UL,
                F32_0 = 200f,
                F32_1 = 300f,
                I32_0 = 200,
                I32_1 = 300,
            },
        ]);

        // External HiDPI viewport dimensions must remain intact
        Assert.Equal(2.625, host.ScaleFactor, precision: 3);
        Assert.InRange(host.Width, 411.0, 412.0);
        Assert.InRange(host.Height, 914.0, 915.0);
    }

    [Fact]
    public void BootstrapDisablesFluentDwmBackdropByDefaultForOpaqueWindows11Rendering()
    {
        const string switchName = "Switch.System.Windows.Appearance.DisableFluentThemeWindowBackdrop";
        FerroWpfPlatform.Bootstrap("Headless", "VelloCpu");
        try
        {
            Assert.True(AppContext.TryGetSwitch(switchName, out bool disabled) && disabled);
        }
        finally
        {
            FerroWpfPlatform.Unregister();
        }
    }

    [Fact]
    public void WindowHostDoesNotOverrideAuthoritativeWpfHitTesting()
    {
        // Guard against regressing browser/desktop click handling by wiring coarse compositor
        // bounding-box hit-testing as PresentationSource.HitTestOverride (which lets AdornerLayer
        // intercept clicks intended for underlying WPF controls).
        System.Reflection.MethodInfo? legacyOverride = typeof(FerroWpfWindowHost).GetMethod(
            "HitTestPresentationSource",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        Assert.Null(legacyOverride);
    }

    [Fact]
    public void ExternalHostSessionSupportsPendingWebCanvasSurfaceAndPresentedFrameTracking()
    {
        using var session = FerroWpfExternalHostSession.AttachOrCreate(
            LibreWpfWindowBackendKind.Headless,
            LibreWpfRenderBackendKind.ProGpu);
        try
        {
            session.AttachSurface(
                FerroHostRawWindowKind.WebCanvas,
                FerroHostRawDisplayKind.Web,
                windowPtr: 1UL,
                displayPtr: 0UL,
                physicalWidth: 1024u,
                physicalHeight: 720u,
                scaleFactor: 2f);

            Assert.False(session.StepFrame(0.016));
            Assert.False(session.LastStepPresentedFrame);
            session.DetachSurface();
        }
        finally
        {
            FerroWpfPlatform.Unregister();
        }
    }

    private sealed class SimpleBoxVisual(double w, double h) : ProGPU.Wpf.Interop.IPortableVisualBoundsSource
    {
        public bool TryGetPortableVisualBounds(out ProGPU.Wpf.Interop.PortableVisualBounds bounds)
        {
            var r = new ProGPU.Wpf.Interop.PortableRect(0, 0, w, h);
            bounds = new ProGPU.Wpf.Interop.PortableVisualBounds
            {
                HasContentBounds = true,
                ContentBounds = r,
            };
            return true;
        }
    }
}
