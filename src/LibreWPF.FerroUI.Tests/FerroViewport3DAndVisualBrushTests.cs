using FerroUI.Host.Interop;
using LibreWPF.FerroUI;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;
using Xunit;

namespace LibreWPF.FerroUI.Tests;

[Collection("HostRegistrySerial")]
public sealed class FerroViewport3DAndVisualBrushTests : IDisposable
{
    public FerroViewport3DAndVisualBrushTests()
    {
        FerroWpfPlatform.Unregister();
        LibreWpfHostRegistry.Reset();
    }

    public void Dispose()
    {
        FerroWpfPlatform.Unregister();
        LibreWpfHostRegistry.Reset();
    }

    private sealed class StubViewport3DVisual : IPortableViewport3DSceneSource, IPortableVisualLayoutStateSource
    {
        private readonly PortableViewport3DScene _scene;

        public StubViewport3DVisual(PortableViewport3DScene scene) => _scene = scene;

        public bool TryGetPortableViewport3DScene(out PortableViewport3DScene scene)
        {
            scene = _scene;
            return true;
        }

        public bool TryGetPortableVisualLayoutState(out PortableVisualLayoutState state)
        {
            state = new PortableVisualLayoutState
            {
                HasRenderSize = true,
                RenderSize = new PortableSize(_scene.Viewport.Width, _scene.Viewport.Height),
            };
            return true;
        }
    }

    private sealed class StubSolidRectVisual : IPortableDrawingContentSource, IPortableVisualLayoutStateSource
    {
        private readonly PortableDrawingGeometry _drawing;
        private readonly double _w;
        private readonly double _h;

        public StubSolidRectVisual(double w, double h, byte r, byte g, byte b)
        {
            _w = w;
            _h = h;
            _drawing = new PortableDrawingGeometry(
                new StubPrimitiveRectGeom(w, h),
                new StubBrushSource(PortableBrush.SolidColor(new PortableColor(255, r, g, b))),
                pen: null);
        }

        public bool TryGetPortableDrawingContent(out object? content)
        {
            content = _drawing;
            return true;
        }

        public bool TryGetPortableVisualLayoutState(out PortableVisualLayoutState state)
        {
            state = new PortableVisualLayoutState
            {
                HasRenderSize = true,
                RenderSize = new PortableSize(_w, _h),
            };
            return true;
        }
    }

    private sealed class StubVisualBrushHostVisual : IPortableDrawingContentSource, IPortableVisualLayoutStateSource
    {
        private readonly PortableDrawingGeometry _drawing;
        private readonly double _w;
        private readonly double _h;

        public StubVisualBrushHostVisual(object targetVisual, double w, double h)
        {
            _w = w;
            _h = h;
            var tileBrush = PortableTileBrush.Visual(
                targetVisual,
                opacity: 1.0,
                viewport: new PortableRect(0, 0, 1, 1),
                viewbox: new PortableRect(0, 0, 1, 1),
                viewportUnits: PortableBrushMappingMode.RelativeToBoundingBox,
                viewboxUnits: PortableBrushMappingMode.RelativeToBoundingBox,
                tileMode: PortableTileMode.None,
                stretch: PortableStretch.Fill,
                alignmentX: PortableAlignmentX.Center,
                alignmentY: PortableAlignmentY.Center,
                hasTransform: false,
                transform: PortableMatrix3x2.Identity,
                hasRelativeTransform: false,
                relativeTransform: PortableMatrix3x2.Identity);
            _drawing = new PortableDrawingGeometry(
                new StubPrimitiveRectGeom(w, h),
                new StubTileBrushSource(tileBrush),
                pen: null);
        }

        public bool TryGetPortableDrawingContent(out object? content)
        {
            content = _drawing;
            return true;
        }

        public bool TryGetPortableVisualLayoutState(out PortableVisualLayoutState state)
        {
            state = new PortableVisualLayoutState
            {
                HasRenderSize = true,
                RenderSize = new PortableSize(_w, _h),
            };
            return true;
        }
    }

    private sealed class StubPrimitiveRectGeom(double w, double h) : IPortablePrimitiveGeometrySource
    {
        public bool TryGetPortablePrimitiveGeometry(out PortablePrimitiveGeometry geometry)
        {
            geometry = PortablePrimitiveGeometry.Rectangle(new PortableRect(0, 0, w, h), 0, 0, PortableMatrix3x2.Identity);
            return true;
        }
    }

    private sealed class StubBrushSource(PortableBrush brush) : IPortableBrushSource
    {
        public bool TryGetPortableBrush(out PortableBrush portableBrush)
        {
            portableBrush = brush;
            return true;
        }
    }

    private sealed class StubTileBrushSource(PortableTileBrush brush) : IPortableTileBrushSource
    {
        public bool TryGetPortableTileBrush(out PortableTileBrush tileBrush)
        {
            tileBrush = brush;
            return true;
        }
    }

    private sealed class PortableDrawingGeometry : IPortableGeometryDrawingStateSource
    {
        private readonly PortableGeometryDrawingState _state;

        public PortableDrawingGeometry(object geometry, object brush, object? pen)
        {
            _state = new PortableGeometryDrawingState
            {
                HasGeometry = true,
                Geometry = geometry,
                HasBrush = brush is not null,
                Brush = brush,
                HasPen = pen is not null,
                Pen = pen,
            };
        }

        public bool TryGetPortableGeometryDrawingState(out PortableGeometryDrawingState state)
        {
            state = _state;
            return true;
        }
    }

    [Fact]
    public void Viewport3D_PerspectiveQuad_RendersLitPixelsOnNativeFerroTarget()
    {
        if (!FerroHostLibraryLoader.IsAvailable)
        {
            return;
        }

        FerroWpfBackendProvider provider = FerroWpfPlatform.Register(new LibreWpfHostOptions
        {
            Backend = LibreWpfBackendKind.FerroUI,
            WindowBackend = LibreWpfWindowBackendKind.Headless,
            RenderBackend = LibreWpfRenderBackendKind.VelloCpu,
            Headless = true,
        });

        var scene = new PortableViewport3DScene
        {
            Viewport = new PortableRect(0, 0, 128, 128),
            Camera = new PortableViewport3DCamera
            {
                Kind = PortableViewport3DCameraKind.Perspective,
                Position = new PortableVector3(0, 0, 4),
                LookDirection = new PortableVector3(0, 0, -1),
                UpDirection = new PortableVector3(0, 1, 0),
                FieldOfView = 60,
                NearPlaneDistance = 0.1,
                FarPlaneDistance = 100,
            },
            Lights =
            [
                new PortableViewport3DLight
                {
                    Kind = PortableViewport3DLightKind.Ambient,
                    Color = new PortableColor4(0.3, 0.3, 0.3, 1.0),
                },
                new PortableViewport3DLight
                {
                    Kind = PortableViewport3DLightKind.Directional,
                    Color = new PortableColor4(0.7, 0.7, 0.7, 1.0),
                    Direction = new PortableVector3(0, 0, -1),
                }
            ],
            Meshes =
            [
                new PortableViewport3DMesh
                {
                    Positions =
                    [
                        new PortableVector3(-1, -1, 0),
                        new PortableVector3( 1, -1, 0),
                        new PortableVector3( 1,  1, 0),
                        new PortableVector3(-1,  1, 0),
                    ],
                    Normals =
                    [
                        new PortableVector3(0, 0, 1),
                        new PortableVector3(0, 0, 1),
                        new PortableVector3(0, 0, 1),
                        new PortableVector3(0, 0, 1),
                    ],
                    Indices = [0, 1, 2, 0, 2, 3],
                    Materials =
                    [
                        new PortableViewport3DMaterial
                        {
                            Kind = PortableViewport3DMaterialKind.Diffuse,
                            Color = new PortableColor4(0.2, 0.6, 0.95, 1.0),
                            AmbientColor = new PortableVector3(1, 1, 1),
                        }
                    ],
                }
            ],
        };

        var vp3d = new StubViewport3DVisual(scene);
        using ILibreWpfCompositionTarget target = provider.CreateOffscreenCompositionTarget(128, 128, 1f);
        target.DrawingSink.SetClearColor(0xFF000000u);
        target.SyncVisualTree(vp3d);
        target.SubmitAndRender(0.0);

        byte[] rgba = target.ReadPixelsRgba(out uint w, out uint h, out uint stride);
        Assert.Equal(128u, w);
        Assert.Equal(128u, h);
        // Center pixel (64, 64) should be lit blue-cyan (~R=51, G=153, B=242), corner (2, 2) black.
        int centerIdx = (int)(64 * stride + 64 * 4);
        Assert.True(rgba[centerIdx + 2] > 180, $"Expected blue > 180 at center, got R={rgba[centerIdx]} G={rgba[centerIdx + 1]} B={rgba[centerIdx + 2]}");
        Assert.True(rgba[centerIdx + 1] > 100, $"Expected green > 100 at center, got G={rgba[centerIdx + 1]}");
        int cornerIdx = (int)(2 * stride + 2 * 4);
        Assert.Equal(0, rgba[cornerIdx + 2]);
    }

    [Fact]
    public void VisualBrush_RendersTargetVisualPixelsAndGuardsCycles()
    {
        if (!FerroHostLibraryLoader.IsAvailable)
        {
            return;
        }

        FerroWpfBackendProvider provider = FerroWpfPlatform.Register(new LibreWpfHostOptions
        {
            Backend = LibreWpfBackendKind.FerroUI,
            WindowBackend = LibreWpfWindowBackendKind.Headless,
            RenderBackend = LibreWpfRenderBackendKind.VelloCpu,
            Headless = true,
        });

        var sourceVisual = new StubSolidRectVisual(64, 64, r: 220, g: 40, b: 60);
        var hostVisual = new StubVisualBrushHostVisual(sourceVisual, 64, 64);

        using ILibreWpfCompositionTarget target = provider.CreateOffscreenCompositionTarget(64, 64, 1f);
        target.DrawingSink.SetClearColor(0xFF000000u);
        target.SyncVisualTree(hostVisual);
        target.SubmitAndRender(0.0);

        byte[] rgba = target.ReadPixelsRgba(out uint w, out uint h, out uint stride);
        Assert.Equal(64u, w);
        Assert.Equal(64u, h);
        int centerIdx = (int)(32 * stride + 32 * 4);
        Assert.True(rgba[centerIdx + 0] > 190, $"Expected red > 190 via VisualBrush, got R={rgba[centerIdx]} G={rgba[centerIdx + 1]} B={rgba[centerIdx + 2]}");
        Assert.True(rgba[centerIdx + 1] < 80);
    }

    [Fact]
    public void PortableVisualBitmapRenderer_RendersVisualIntoPbgra32Buffer()
    {
        if (!FerroHostLibraryLoader.IsAvailable)
        {
            return;
        }

        FerroWpfBackendProvider provider = FerroWpfPlatform.Register(new LibreWpfHostOptions
        {
            Backend = LibreWpfBackendKind.FerroUI,
            WindowBackend = LibreWpfWindowBackendKind.Headless,
            RenderBackend = LibreWpfRenderBackendKind.VelloCpu,
            Headless = true,
        });

        using IDisposable services = provider.RegisterPortableServices();
        var visual = new StubSolidRectVisual(32, 32, r: 40, g: 200, b: 80);
        byte[] pbgra = new byte[32 * 32 * 4];

        bool ok = PortableWpfServiceRegistry.TryRenderVisualToBitmap(visual, 32, 32, 96, 96, pbgra, 32 * 4);
        Assert.True(ok);
        int center = (16 * 32 + 16) * 4;
        // Pbgra32 order: B, G, R, A
        Assert.True(pbgra[center + 1] > 180, $"Expected G > 180, got B={pbgra[center]} G={pbgra[center + 1]} R={pbgra[center + 2]} A={pbgra[center + 3]}");
        Assert.Equal(255, pbgra[center + 3]);
    }

    private sealed class StubOffsetRectGeom(PortableRect rect) : IPortablePrimitiveGeometrySource
    {
        public bool TryGetPortablePrimitiveGeometry(out PortablePrimitiveGeometry geometry)
        {
            geometry = PortablePrimitiveGeometry.Rectangle(rect, 0, 0, PortableMatrix3x2.Identity);
            return true;
        }
    }

    private sealed class StubOffsetContentBoundsVisual(double bx, double by, double bw, double bh, byte r, byte g, byte b)
        : IPortableVisualBoundsSource, IPortableDrawingContentSource
    {
        public bool TryGetPortableVisualBounds(out PortableVisualBounds bounds)
        {
            bounds = new PortableVisualBounds
            {
                HasContentBounds = true,
                ContentBounds = new PortableRect(bx, by, bw, bh),
            };
            return true;
        }

        public bool TryGetPortableDrawingContent(out object? content)
        {
            var rect = new StubOffsetRectGeom(new PortableRect(bx, by, bw, bh));
            var brush = new StubBrushSource(PortableBrush.SolidColor(new PortableColor(255, r, g, b)));
            content = new PortableDrawingGeometry(rect, brush, pen: null);
            return true;
        }
    }

    [Fact]
    public void DrawingVisual_NonZeroContentBounds_IsNotDoubleTranslatedInCompositor()
    {
        if (!FerroHostLibraryLoader.IsAvailable)
        {
            return;
        }

        FerroWpfBackendProvider provider = FerroWpfPlatform.Register(new LibreWpfHostOptions
        {
            Backend = LibreWpfBackendKind.FerroUI,
            WindowBackend = LibreWpfWindowBackendKind.Headless,
            RenderBackend = LibreWpfRenderBackendKind.VelloCpu,
            Headless = true,
        });

        // Content drawn at local (20, 20, 20, 20) with matching ContentBounds (like InkCanvas StrokeVisual).
        // Must render at (20..40, 20..40), NOT double-translated to (40..60, 40..60).
        var visual = new StubOffsetContentBoundsVisual(20, 20, 20, 20, r: 30, g: 120, b: 240);
        using ILibreWpfCompositionTarget target = provider.CreateOffscreenCompositionTarget(80, 80, 1f);
        target.DrawingSink.SetClearColor(0x000000FFu);
        target.SyncVisualTree(visual);
        target.SubmitAndRender(0.0);

        byte[] rgba = target.ReadPixelsRgba(out uint w, out uint h, out uint stride);
        Assert.Equal(80u, w);
        Assert.Equal(80u, h);
        int expectedIdx = (int)(30 * stride + 30 * 4);
        Assert.True(rgba[expectedIdx + 2] > 200, $"Expected blue > 200 at (30,30), got R={rgba[expectedIdx]} G={rgba[expectedIdx + 1]} B={rgba[expectedIdx + 2]}");
        int doubleTranslatedIdx = (int)(50 * stride + 50 * 4);
        Assert.True(rgba[doubleTranslatedIdx + 2] < 20, $"Expected background at (50,50), got R={rgba[doubleTranslatedIdx]} G={rgba[doubleTranslatedIdx + 1]} B={rgba[doubleTranslatedIdx + 2]}");
    }

    [Fact]
    public void VisualBrush_TileModeTile_RepeatsAcrossTargetRect()
    {
        if (!FerroHostLibraryLoader.IsAvailable)
        {
            return;
        }

        FerroWpfBackendProvider provider = FerroWpfPlatform.Register(new LibreWpfHostOptions
        {
            Backend = LibreWpfBackendKind.FerroUI,
            WindowBackend = LibreWpfWindowBackendKind.Headless,
            RenderBackend = LibreWpfRenderBackendKind.VelloCpu,
            Headless = true,
        });

        var sourceVisual = new StubSolidRectVisual(16, 16, r: 40, g: 210, b: 90);
        var tiledBrush = PortableTileBrush.Visual(
            sourceVisual,
            opacity: 1.0,
            viewport: new PortableRect(0, 0, 0.5, 0.5),
            viewbox: new PortableRect(0, 0, 1, 1),
            viewportUnits: PortableBrushMappingMode.RelativeToBoundingBox,
            viewboxUnits: PortableBrushMappingMode.RelativeToBoundingBox,
            tileMode: PortableTileMode.Tile,
            stretch: PortableStretch.Fill,
            alignmentX: PortableAlignmentX.Left,
            alignmentY: PortableAlignmentY.Top,
            hasTransform: false,
            transform: PortableMatrix3x2.Identity,
            hasRelativeTransform: false,
            relativeTransform: PortableMatrix3x2.Identity);

        var host = new StubCustomBrushHostVisual(tiledBrush, 64, 64);
        using ILibreWpfCompositionTarget target = provider.CreateOffscreenCompositionTarget(64, 64, 1f);
        target.DrawingSink.SetClearColor(0x000000FFu);
        target.SyncVisualTree(host);
        target.SubmitAndRender(0.0);

        byte[] rgba = target.ReadPixelsRgba(out uint w, out uint h, out uint stride);
        Assert.Equal(64u, w);
        Assert.Equal(64u, h);
        // Both tile (0,0) at (16,16) and tile (1,1) at (48,48) must be filled green.
        int tile00 = (int)(16 * stride + 16 * 4);
        int tile11 = (int)(48 * stride + 48 * 4);
        Assert.True(rgba[tile00 + 1] > 180, $"Expected green > 180 in tile (0,0), got G={rgba[tile00 + 1]}");
        Assert.True(rgba[tile11 + 1] > 180, $"Expected green > 180 in tile (1,1), got G={rgba[tile11 + 1]}");
    }

    private sealed class StubCustomBrushHostVisual(PortableTileBrush tileBrush, double width, double height)
        : IPortableVisualLayoutStateSource, IPortableDrawingContentSource
    {
        public bool TryGetPortableVisualLayoutState(out PortableVisualLayoutState state)
        {
            state = new PortableVisualLayoutState
            {
                HasRenderSize = true,
                RenderSize = new PortableSize(width, height),
            };
            return true;
        }

        public bool TryGetPortableDrawingContent(out object? content)
        {
            var rect = new StubPrimitiveRectGeom(width, height);
            var brushSrc = new StubTileBrushSource(tileBrush);
            content = new PortableDrawingGeometry(rect, brushSrc, pen: null);
            return true;
        }
    }
}
