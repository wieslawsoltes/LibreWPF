using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using FerroUI.Host.Interop;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;
using Xunit;

namespace LibreWPF.FerroUI.Tests;

public sealed class FerroSceneCommandRingTests
{
    [Fact]
    public void AbiStructSizes_MatchFerroHostCHeaderBitForBit()
    {
        Assert.Equal(16, Unsafe.SizeOf<FerroHostEventRingHeader>());
        Assert.Equal(96, Unsafe.SizeOf<FerroHostEventRecord>());
        Assert.Equal(16, Unsafe.SizeOf<FerroHostSceneRingHeader>());
        Assert.Equal(40, Unsafe.SizeOf<FerroHostWindowMetrics>());
        Assert.Equal(32, Unsafe.SizeOf<FerroHostRawHandles>());
        Assert.Equal(48, Unsafe.SizeOf<FerroHostScreenInfo>());
        Assert.Equal(16, Unsafe.SizeOf<FerroHostRendererConfig>());
        Assert.Equal(16, Unsafe.SizeOf<FerroHostCompositorConfig>());
        Assert.Equal(32, Unsafe.SizeOf<FerroHostFrameStats>());
        Assert.Equal(24, Unsafe.SizeOf<FerroHostHitResult>());
        Assert.Equal(16, Unsafe.SizeOf<FerroHostRectF>());
        Assert.Equal(24, Unsafe.SizeOf<FerroHostTextMetrics>());
        Assert.Equal(8, Unsafe.SizeOf<FerroHostGradientStop>());
        Assert.Equal(8, Unsafe.SizeOf<LibreWpfGradientStop>());
        Assert.Equal(120, Unsafe.SizeOf<FerroHostUiQuad>());
        Assert.Equal(120, Unsafe.SizeOf<LibreWpfHostUiQuad>());
    }

    [Fact]
    public void SyncVisualTree_EncodesRetainedHierarchyTransformsClipsEffectsAndDrawListsIntoFhs1Ring()
    {
        using var target = FerroWpfCompositionTarget.CreateRecordingTarget(800, 600, 2f);

        // Child 1: rounded linear-gradient rectangle + stroke + blur effect + translate transform + clip
        var gradientBrush = new MockBrushSource(PortableBrush.LinearGradient(
            new PortablePoint(0, 0),
            new PortablePoint(1, 0),
            [
                new PortableGradientStop(new PortableColor(255, 255, 0, 0), 0.0),
                new PortableGradientStop(new PortableColor(255, 0, 0, 255), 1.0),
            ]));
        var strokePen = new MockPenSource(new PortablePen(
            PortableBrush.SolidColor(new PortableColor(255, 255, 255, 255)),
            2.0,
            PortablePenLineCap.Round,
            PortablePenLineCap.Round,
            PortablePenLineCap.Flat,
            PortablePenLineJoin.Miter,
            10.0,
            null,
            0.0));
        var rectGeom = new MockPrimitiveGeometrySource(
            PortablePrimitiveGeometry.Rectangle(new PortableRect(0, 0, 200, 100), 12, 12, PortableMatrix3x2.Identity));
        var ellipseGeom = new MockPrimitiveGeometrySource(
            PortablePrimitiveGeometry.Ellipse(new PortablePoint(50, 50), 25, 20, PortableMatrix3x2.Identity));
        var lineGeom = new MockPrimitiveGeometrySource(
            PortablePrimitiveGeometry.Line(new PortablePoint(0, 0), new PortablePoint(100, 100), PortableMatrix3x2.Identity));

        var drawingGroup = new MockDrawingGroup(
            opacity: 0.9,
            transform: new MockTransformSource(new PortableTranslateTransform(4, 6)),
            clip: new MockPrimitiveGeometrySource(PortablePrimitiveGeometry.Rectangle(new PortableRect(0, 0, 200, 100), 0, 0, PortableMatrix3x2.Identity)),
            children:
            [
                new MockGeometryDrawing(rectGeom, gradientBrush, strokePen),
                new MockGeometryDrawing(ellipseGeom, new MockBrushSource(PortableBrush.SolidColor(new PortableColor(255, 0, 255, 0))), null),
                new MockGeometryDrawing(lineGeom, null, strokePen),
            ]);

        var child1 = new MockVisual
        {
            Bounds = new PortableRect(10, 20, 200, 100),
            State = new PortableVisualState
            {
                HasOffset = true,
                Offset = new PortablePoint(15, 25),
                HasTransform = true,
                Transform = new MockTransformSource(new PortableScaleTransform(2.0, 2.0, 0, 0)),
                HasOpacity = true,
                Opacity = 0.75,
                HasClip = true,
                Clip = new MockPrimitiveGeometrySource(PortablePrimitiveGeometry.Rectangle(new PortableRect(0, 0, 180, 90), 8, 8, PortableMatrix3x2.Identity)),
                HasEffect = true,
                Effect = new MockEffectSource(PortableEffect.Blur(6.0)),
            },
            DrawingContent = drawingGroup,
        };

        // Child 2: direct quad batch + text + drop shadow
        var child2 = new MockDirectVisual
        {
            Bounds = new PortableRect(0, 140, 300, 60),
            State = new PortableVisualState
            {
                HasEffect = true,
                Effect = new MockEffectSource(PortableEffect.DropShadow(8.0, 4.0, 315.0, 0.5, new PortableColor(255, 0, 0, 0))),
            },
            RecordAction = (sink, _) =>
            {
                sink.DrawText(8f, 24f, "Hello FerroUI", 16f, LibreWpfColor.White, 280f, "Inter", 600u, 0u);
                Span<LibreWpfHostUiQuad> quads = stackalloc LibreWpfHostUiQuad[2];
                quads[0] = LibreWpfHostUiQuad.CreateSolidRect(0, 0, 100, 30, 0.1f, 0.2f, 0.8f, 1f);
                quads[1] = LibreWpfHostUiQuad.CreateSolidRect(110, 0, 100, 30, 0.8f, 0.2f, 0.1f, 1f);
                sink.DrawUiQuads(quads);
            },
        };

        var root = new MockVisual
        {
            Bounds = new PortableRect(0, 0, 800, 600),
            Children = [child1, child2],
        };

        uint rootId = target.SyncVisualTree(root);
        Assert.NotEqual(0u, rootId);
        Assert.Equal(3, target.VisualTreeWalker.RetainedVisualCount);
        Assert.True(target.TryResolveVisualById(rootId, out object? resolvedRoot));
        Assert.Same(root, resolvedRoot);
        Assert.True(target.VisualTreeWalker.TryGetUserTag(child1, out ulong child1Tag));
        Assert.True(target.TryResolveVisualByTag(child1Tag, out object? resolvedChild1));
        Assert.Same(child1, resolvedChild1);

        List<FerroHostSceneOp> ops = ParseRingOps(target.GetWrittenRingSpan());
        Assert.Contains(FerroHostSceneOp.VisualCreate, ops);
        Assert.Contains(FerroHostSceneOp.TargetSetRoot, ops);
        Assert.Contains(FerroHostSceneOp.VisualAddChild, ops);
        Assert.Contains(FerroHostSceneOp.VisualSetBounds, ops);
        Assert.Contains(FerroHostSceneOp.VisualSetTransform, ops);
        Assert.Contains(FerroHostSceneOp.VisualSetOpacity, ops);
        Assert.Contains(FerroHostSceneOp.VisualSetClipRect, ops);
        Assert.Contains(FerroHostSceneOp.VisualSetTag, ops);
        Assert.Contains(FerroHostSceneOp.VisualSetHitTestVisible, ops);
        Assert.Contains(FerroHostSceneOp.VisualSetBlurEffect, ops);
        Assert.Contains(FerroHostSceneOp.VisualSetDropShadow, ops);
        Assert.Contains(FerroHostSceneOp.VisualBeginDrawList, ops);
        Assert.Contains(FerroHostSceneOp.VisualEndDrawList, ops);
        Assert.Contains(FerroHostSceneOp.PushTransform, ops);
        Assert.Contains(FerroHostSceneOp.PushClipRect, ops);
        Assert.Contains(FerroHostSceneOp.PushOpacity, ops);
        Assert.Contains(FerroHostSceneOp.DrawLinearGradientRect, ops);
        Assert.Contains(FerroHostSceneOp.DrawRect, ops);
        Assert.Contains(FerroHostSceneOp.DrawEllipse, ops);
        Assert.Contains(FerroHostSceneOp.DrawLine, ops);
        Assert.Contains(FerroHostSceneOp.DrawTextUtf8, ops);
        Assert.Contains(FerroHostSceneOp.DrawUiQuads, ops);
        Assert.Contains(FerroHostSceneOp.Pop, ops);
    }

    [Fact]
    public void SyncVisualTree_DirtyUpdateBatching_EmitsZeroOpsWhenUnchangedAndMinimalDiffOnMutation()
    {
        using var target = FerroWpfCompositionTarget.CreateRecordingTarget(400, 300, 1f);

        var childA = new MockVisual { Bounds = new PortableRect(0, 0, 100, 100), State = new PortableVisualState { HasOpacity = true, Opacity = 1.0 } };
        var childB = new MockVisual { Bounds = new PortableRect(120, 0, 100, 100), State = new PortableVisualState { HasOpacity = true, Opacity = 1.0 } };
        var root = new MockVisual { Bounds = new PortableRect(0, 0, 400, 300), Children = [childA, childB] };

        // Frame 1: initial build
        target.SyncVisualTree(root);
        Assert.True(target.PendingCommandCount > 0);
        target.ResetRing();

        // Frame 2: completely unchanged tree -> ZERO commands emitted!
        target.SyncVisualTree(root);
        Assert.Equal(0u, target.PendingCommandCount);

        // Frame 3: mutate ONLY childB's opacity -> ONLY VisualSetOpacity emitted!
        childB.State.Opacity = 0.4;
        target.SyncVisualTree(root);
        List<FerroHostSceneOp> mutationOps = ParseRingOps(target.GetWrittenRingSpan());
        Assert.Equal([FerroHostSceneOp.VisualSetOpacity], mutationOps);
        target.ResetRing();

        // Frame 4: fire invalidation on childA -> ONLY childA draw list re-recorded!
        childA.DrawingContent = new MockGeometryDrawing(
            new MockPrimitiveGeometrySource(PortablePrimitiveGeometry.Rectangle(new PortableRect(0, 0, 50, 50), 0, 0, PortableMatrix3x2.Identity)),
            new MockBrushSource(PortableBrush.SolidColor(new PortableColor(255, 10, 20, 30))),
            null);
        childA.RaiseInvalidated();
        target.SyncVisualTree(root);
        List<FerroHostSceneOp> invOps = ParseRingOps(target.GetWrittenRingSpan());
        Assert.Equal([FerroHostSceneOp.VisualBeginDrawList, FerroHostSceneOp.DrawRect, FerroHostSceneOp.VisualEndDrawList], invOps);
        target.ResetRing();

        // Frame 5: remove childA -> emits VisualRemoveChild + VisualDestroy and prunes reverse map!
        Assert.True(target.VisualTreeWalker.TryGetVisualId(childA, out uint childAId));
        root.Children.Remove(childA);
        target.SyncVisualTree(root);
        List<FerroHostSceneOp> removeOps = ParseRingOps(target.GetWrittenRingSpan());
        Assert.Equal([FerroHostSceneOp.VisualRemoveChild, FerroHostSceneOp.VisualDestroy], removeOps);
        Assert.Equal(2, target.VisualTreeWalker.RetainedVisualCount);
        Assert.False(target.TryResolveVisualById(childAId, out _));
    }

    internal static List<FerroHostSceneOp> ParseRingOps(ReadOnlySpan<byte> ring)
    {
        Assert.True(ring.Length >= 16);
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(ring[0..4]);
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(ring[4..8]);
        uint opCount = BinaryPrimitives.ReadUInt32LittleEndian(ring[8..12]);
        uint totalBytes = BinaryPrimitives.ReadUInt32LittleEndian(ring[12..16]);

        Assert.Equal(FerroHostConstants.SceneRingMagic, magic);
        Assert.Equal(FerroHostConstants.SceneRingVersion, version);
        Assert.Equal((uint)ring.Length, totalBytes);

        var ops = new List<FerroHostSceneOp>((int)opCount);
        int cursor = 16;
        while (cursor < ring.Length)
        {
            uint word0 = BinaryPrimitives.ReadUInt32LittleEndian(ring.Slice(cursor, 4));
            var op = (FerroHostSceneOp)(byte)(word0 & 0xFFu);
            uint sizeWords = word0 >> 16;
            int cmdBytes = sizeWords > 0
                ? (int)(sizeWords * 4u)
                : (int)BinaryPrimitives.ReadUInt32LittleEndian(ring.Slice(cursor + 4, 4));
            Assert.True(cmdBytes >= 4 && (cmdBytes & 3) == 0);
            Assert.True(cursor + cmdBytes <= ring.Length);
            ops.Add(op);
            cursor += cmdBytes;
        }

        Assert.Equal((int)opCount, ops.Count);
        return ops;
    }

    // ========================================================================
    // Minimal Portable Interop Test Doubles (Zero WPF Framework / ProGPU Deps)
    // ========================================================================

    internal class MockVisual :
        IPortableVisualStateSource,
        IPortableVisualChildrenSource,
        IPortableVisualBoundsSource,
        IPortableDrawingContentSource,
        IPortableInvalidationSource
    {
        private EventHandler? _invalidated;

        public PortableRect Bounds { get; set; } = PortableRect.Empty;
        public PortableVisualState State { get; set; } = new();
        public List<object> Children { get; set; } = new();
        public object? DrawingContent { get; set; }

        public void RaiseInvalidated() => _invalidated?.Invoke(this, EventArgs.Empty);

        public bool TryGetPortableVisualState(out PortableVisualState state)
        {
            state = State;
            return true;
        }

        public bool TryGetPortableVisualChildCount(out int count)
        {
            count = Children.Count;
            return true;
        }

        public bool TryGetPortableVisualChild(int index, out object? child)
        {
            child = Children[index];
            return true;
        }

        public bool TryGetPortableVisualBounds(out PortableVisualBounds bounds)
        {
            bounds = new PortableVisualBounds
            {
                HasContentBounds = !Bounds.IsEmpty,
                ContentBounds = Bounds,
            };
            return true;
        }

        public bool TryGetPortableDrawingContent(out object? content)
        {
            content = DrawingContent;
            return content is not null;
        }

        public bool TrySubscribeInvalidated(EventHandler handler, out IDisposable subscription)
        {
            _invalidated += handler;
            subscription = new PortableInvalidationSubscription(() => _invalidated -= handler);
            return true;
        }
    }

    internal sealed class MockDirectVisual : MockVisual, ILibreWpfDirectDrawingContent
    {
        public Action<ILibreWpfDrawingSink, ILibreWpfResourceResolver?>? RecordAction { get; set; }

        public void RecordDrawCommands(ILibreWpfDrawingSink sink, ILibreWpfResourceResolver? resourceResolver)
            => RecordAction?.Invoke(sink, resourceResolver);
    }

    internal sealed class MockDrawingGroup : IPortableDrawingGroupStateSource, IPortableDrawingGroupChildrenSource
    {
        private readonly PortableDrawingGroupState _state;

        public MockDrawingGroup(double opacity, object? transform, object? clip, object[] children)
        {
            _state = new PortableDrawingGroupState
            {
                HasOpacity = true,
                Opacity = opacity,
                HasTransform = transform is not null,
                Transform = transform,
                HasClipGeometry = clip is not null,
                ClipGeometry = clip,
                Children = children,
            };
        }

        public bool TryGetPortableDrawingGroupState(out PortableDrawingGroupState state)
        {
            state = _state;
            return true;
        }

        public bool TryGetPortableDrawingGroupChildCount(out int count)
        {
            count = _state.Children.Length;
            return true;
        }

        public bool TryGetPortableDrawingGroupChild(int index, out object child)
        {
            child = _state.Children[index];
            return true;
        }
    }

    internal sealed class MockGeometryDrawing(object geometry, object? brush, object? pen) : IPortableGeometryDrawingStateSource
    {
        public bool TryGetPortableGeometryDrawingState(out PortableGeometryDrawingState state)
        {
            state = new PortableGeometryDrawingState
            {
                HasGeometry = true,
                Geometry = geometry,
                HasBrush = brush is not null,
                Brush = brush,
                HasPen = pen is not null,
                Pen = pen,
            };
            return true;
        }
    }

    internal sealed class MockBrushSource(PortableBrush brush) : IPortableBrushSource
    {
        public bool TryGetPortableBrush(out PortableBrush b)
        {
            b = brush;
            return true;
        }
    }

    internal sealed class MockPenSource(PortablePen pen) : IPortablePenSource
    {
        public bool TryGetPortablePen(out PortablePen p)
        {
            p = pen;
            return true;
        }
    }

    internal sealed class MockPrimitiveGeometrySource(PortablePrimitiveGeometry geom) : IPortablePrimitiveGeometrySource
    {
        public bool TryGetPortablePrimitiveGeometry(out PortablePrimitiveGeometry g)
        {
            g = geom;
            return true;
        }
    }

    internal sealed class MockTransformSource(PortableTransform transform) : IPortableTransformSource
    {
        public bool TryGetPortableTransform(out PortableTransform t)
        {
            t = transform;
            return true;
        }
    }

    internal sealed class MockEffectSource(PortableEffect effect) : IPortableEffectSource
    {
        public bool TryGetPortableEffect(out PortableEffect e)
        {
            e = effect;
            return true;
        }
    }
}
