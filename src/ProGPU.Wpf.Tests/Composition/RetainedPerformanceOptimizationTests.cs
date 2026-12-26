using System;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.ProGPU;
using System.Windows.Media.ProGPU.Composition;
using System.Windows.Media.ProGPU.Composition.Mil;
using ProGPU.Wpf.Interop;
using Xunit;

namespace ProGPU.Wpf.Tests.Composition;

public sealed class RetainedPerformanceOptimizationTests
{
    private sealed class CountingInvalidationLeaf : IPortableInvalidationSource
    {
        private EventHandler? _invalidated;
        public int SubscribeCount { get; private set; }
        public int DisposeCount { get; private set; }

        public bool TrySubscribeInvalidated(EventHandler handler, out IDisposable subscription)
        {
            SubscribeCount++;
            _invalidated += handler;
            subscription = new Subscription(this, handler);
            return true;
        }

        public void RaiseInvalidated() => _invalidated?.Invoke(this, EventArgs.Empty);

        private sealed class Subscription(CountingInvalidationLeaf owner, EventHandler handler) : IDisposable
        {
            private bool _disposed;
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                owner.DisposeCount++;
                owner._invalidated -= handler;
            }
        }
    }

    private sealed class ScalarStateVisual : IPortableVisualStateSource
    {
        public PortableVisualState State { get; } = new()
        {
            HasOffset = true,
            Offset = new PortablePoint(0, 0),
            HasTransform = true,
            HasOpacity = true,
            Opacity = 1.0
        };

        public bool TryGetPortableVisualState(out PortableVisualState state)
        {
            state = State;
            return true;
        }
    }

    [Fact]
    public void RetainedDrawingVisualImplementsOwnedAndIncrementalRenderCommandCache()
    {
        var visual = new ProGpuRetainedDrawingVisual();
        Assert.IsAssignableFrom<global::ProGPU.Scene.IOwnedRenderCommandCache>(visual);
        Assert.IsAssignableFrom<global::ProGPU.Scene.IIncrementalRenderCommandCache>(visual);
        Assert.False(visual.HasRenderCommands);
        Assert.Equal(0, visual.RenderCommandCount);

        visual.Context.DrawRectangle(
            new global::ProGPU.Vector.SolidColorBrush(new Vector4(1, 0, 0, 1)),
            null,
            new global::ProGPU.Scene.Rect(0, 0, 10, 10));
        Assert.True(visual.HasRenderCommands);
        Assert.Equal(1, visual.RenderCommandCount);
        Assert.Same(visual.Context, visual.GetOrUpdateRenderCommandCache());
    }

    [Fact]
    public void TrackerDoesNotResubscribeGraphOnLeafInvalidationOrScalarOffsetChange()
    {
        var leaf = new CountingInvalidationLeaf();
        var root = new ScalarStateVisual();
        root.State.Transform = leaf;

        using var tracker = new WpfVisualInvalidationTracker();
        tracker.Attach(root);
        Assert.True(tracker.ConsumeDirty());
        Assert.Equal(1, leaf.SubscribeCount);
        Assert.Equal(0, leaf.DisposeCount);

        // Mutating a leaf dependency must NOT tear down and rebuild subscriptions.
        leaf.RaiseInvalidated();
        Assert.True(tracker.IsDirty);
        Assert.True(tracker.ConsumeDirty());
        Assert.Equal(1, leaf.SubscribeCount);
        Assert.Equal(0, leaf.DisposeCount);

        // Mutating a scalar visual-state property (Offset/Opacity) must NOT tear down subscriptions.
        root.State.Offset = new PortablePoint(42, 18);
        root.State.Opacity = 0.5;
        Assert.True(tracker.DetectVersionChanges());
        Assert.True(tracker.ConsumeDirty());
        Assert.Equal(1, leaf.SubscribeCount);
        Assert.Equal(0, leaf.DisposeCount);
        Assert.False(tracker.DetectVersionChanges());

        // Swapping to a new reference MUST unsubscribe the old leaf and subscribe the new one.
        var leaf2 = new CountingInvalidationLeaf();
        root.State.Transform = leaf2;
        Assert.True(tracker.DetectVersionChanges());
        Assert.True(tracker.ConsumeDirty());
        Assert.Equal(1, leaf.DisposeCount);
        Assert.Equal(1, leaf2.SubscribeCount);
        Assert.Equal(0, leaf2.DisposeCount);
    }

    private sealed class MutableTranslateTransform(double x, double y)
        : IPortableTransformMatrixSource, IPortableInvalidationSource
    {
        private EventHandler? _invalidated;

        public double X { get; set; } = x;
        public double Y { get; set; } = y;

        public bool TryGetPortableTransformMatrix(out PortableMatrix3x2 matrix)
        {
            matrix = new PortableMatrix3x2(1, 0, 0, 1, X, Y);
            return true;
        }

        public bool TrySubscribeInvalidated(EventHandler handler, out IDisposable subscription)
        {
            _invalidated += handler;
            subscription = new Subscription(this, handler);
            return true;
        }

        public void SetOffset(double x, double y)
        {
            X = x;
            Y = y;
            _invalidated?.Invoke(this, EventArgs.Empty);
        }

        private sealed class Subscription(MutableTranslateTransform owner, EventHandler handler) : IDisposable
        {
            private bool _disposed;
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                owner._invalidated -= handler;
            }
        }
    }

    [Fact]
    public void RetainedBranchTransformOnlyUpdatePreservesChildrenAndSubtreeContentVersion()
    {
        using var target = ProGpuWpfCompositionTarget.CreateHeadless();
        var transform = new MutableTranslateTransform(10, 20);
        var visual = new ScalarStateVisual();
        visual.State.Transform = transform;

        var drawingFrame = target.BeginDrawingFrame(200, 200, clearRetainedWpfVisualRoot: true, 200, 200, 1.0, 1.0);
        using (var sink = new ProGpuRetainedCompositionCommandSink(drawingFrame, target.Context, target.Viewport3DTextureCache))
        {
            target.ReplayVisualSubtreeTracked(visual, sink, resources: null, imageSourceAdapter: null, includePortablePopupRoots: false);
        }

        Assert.True(target.RetainedVisualBranchMap.TryGetVisuals(visual, out var visuals));
        var branchVisual = Assert.IsType<ProGpuRetainedDrawingVisual>(Assert.Single(visuals));
        // Attach a synthetic child to verify it is NOT torn down on transform-only update.
        var sentinelChild = new ProGpuRetainedDrawingVisual();
        branchVisual.AddChild(sentinelChild);
        long subtreeVersionBefore = branchVisual.SubtreeContentVersion;

        transform.SetOffset(75, 40);
        Assert.True(target.WpfInvalidationTracker.IsDirty);
        Assert.Equal(subtreeVersionBefore, branchVisual.SubtreeContentVersion);

        Assert.True(target.TryPrepareDirtyRetainedVisualBranchReplayTargets(visual, null, out var targets));
        var frame2 = target.BeginDrawingFrame(200, 200, clearRetainedWpfVisualRoot: false, 200, 200, 1.0, 1.0);
        Assert.True(target.TryReplayDirtyRetainedVisualBranches(visual, frame2, targets, null, null, out _));

        // Transform updated in place, child preserved, SubtreeContentVersion untouched!
        Assert.Equal(Matrix4x4.CreateTranslation(75, 40, 0), branchVisual.Transform);
        Assert.Single(branchVisual.Children, sentinelChild);
        Assert.Equal(subtreeVersionBefore, branchVisual.SubtreeContentVersion);
    }

    [Fact]
    public void RetainedDrawingVisualComputesConservativeLocalRenderBoundsAndTargetDefersHitTest()
    {
        using var target = ProGpuWpfCompositionTarget.CreateHeadless();
        Assert.True(target.Compositor.Options.EnableGpuHitTesting);
        Assert.True(target.Compositor.Options.DeferGpuHitTestIndexToQuery);

        var emptyVisual = new ProGpuRetainedDrawingVisual();
        emptyVisual.UpdateLocalRenderBounds();
        Assert.True(emptyVisual.LocalRenderBounds.HasValue);
        Assert.Equal(0f, emptyVisual.LocalRenderBounds.Value.Width);
        Assert.Equal(0f, emptyVisual.LocalRenderBounds.Value.Height);

        var rectVisual = new ProGpuRetainedDrawingVisual { Size = new Vector2(80, 40) };
        rectVisual.Context.DrawRectangle(
            new global::ProGPU.Vector.SolidColorBrush(new Vector4(0, 1, 0, 1)),
            null,
            new global::ProGPU.Scene.Rect(4, 6, 50, 20));
        rectVisual.UpdateLocalRenderBounds();
        Assert.True(rectVisual.LocalRenderBounds.HasValue);
        var bounds = rectVisual.LocalRenderBounds.Value;
        Assert.True(bounds.X <= 4f && bounds.Y <= 6f);
        Assert.True(bounds.X + bounds.Width >= 54f && bounds.Y + bounds.Height >= 26f);
    }
}
