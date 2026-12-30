using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using ProGPU.Wpf.Interop;

namespace LibreWPF.Hosting;

/// <summary>
/// Optional high-speed drawing content hook allowing custom or framework visuals to
/// emit draw commands (including text and <see cref="LibreWpfHostUiQuad"/> batches)
/// directly into any <see cref="ILibreWpfDrawingSink"/> with zero intermediate allocations.
/// </summary>
public interface ILibreWpfDirectDrawingContent
{
    void RecordDrawCommands(ILibreWpfDrawingSink sink, ILibreWpfResourceResolver? resourceResolver);
}

/// <summary>
/// Optional metadata hook allowing visuals to declare hit-test visibility, explicit z-index,
/// or solid-color visual fast-path without requiring draw-list recording.
/// </summary>
public interface ILibreWpfVisualMetadataSource
{
    bool IsHitTestVisible => true;

    int ZIndex => 0;

    bool TryGetSolidColor(out uint rgba8)
    {
        rgba8 = 0u;
        return false;
    }
}

/// <summary>
/// Describes a single-surface overlay visual (such as a WPF Popup, ComboBox dropdown,
/// ContextMenu, or ToolTip on mobile/browser platforms) composited above the primary root visual.
/// </summary>
public readonly record struct PortableOverlayVisual(
    object RootVisual,
    float OffsetX,
    float OffsetY,
    bool IsHitTestVisible = true);

/// <summary>
/// Zero-reflection retained visual-tree synchronizer that walks any WPF visual tree
/// exposed through <c>ProGPU.Wpf.Interop</c> (<c>IPortableVisual*</c>, <c>IPortableRenderDataSource</c>,
/// <c>IPortableDrawing*</c>) and emits minimal incremental updates into any <see cref="ILibreWpfDrawingSink"/>.
/// </summary>
public sealed class PortableVisualTreeWalker : IDisposable
{
    private const float FloatEpsilon = 1e-5f;

    // WPF MIL command IDs matching PresentationCore RenderData records (0x3e..0x56).
    private const int MilCmdDrawLine = 0x3e;
    private const int MilCmdDrawLineAnimate = 0x3f;
    private const int MilCmdDrawRectangle = 0x40;
    private const int MilCmdDrawRectangleAnimate = 0x41;
    private const int MilCmdDrawRoundedRectangle = 0x42;
    private const int MilCmdDrawRoundedRectangleAnimate = 0x43;
    private const int MilCmdDrawEllipse = 0x44;
    private const int MilCmdDrawEllipseAnimate = 0x45;
    private const int MilCmdDrawGeometry = 0x46;
    private const int MilCmdDrawImage = 0x47;
    private const int MilCmdDrawImageAnimate = 0x48;
    private const int MilCmdDrawGlyphRun = 0x49;
    private const int MilCmdDrawDrawing = 0x4a;
    private const int MilCmdDrawVideo = 0x4b;
    private const int MilCmdDrawVideoAnimate = 0x4c;
    private const int MilCmdPushClip = 0x4d;
    private const int MilCmdPushOpacityMask = 0x4e;
    private const int MilCmdPushOpacity = 0x4f;
    private const int MilCmdPushOpacityAnimate = 0x50;
    private const int MilCmdPushTransform = 0x51;
    private const int MilCmdPushGuidelineSet = 0x52;
    private const int MilCmdPushGuidelineY1 = 0x53;
    private const int MilCmdPushGuidelineY2 = 0x54;
    private const int MilCmdPushEffect = 0x55;
    private const int MilCmdPop = 0x56;

    private readonly Dictionary<object, RetainedVisualNode> _nodesByVisual = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<uint, object> _visualById = new();
    private readonly Dictionary<ulong, object> _visualByTag = new();
    private readonly List<RetainedVisualNode> _pruneScratch = new();
    private readonly List<RetainedVisualNode> _skippedCleanNodes = new();
    private readonly Stack<uint> _scopePopStack = new(16);
    private readonly HashSet<object> _visualBrushCycleGuard = new(ReferenceEqualityComparer.Instance);
    private PortableViewport3DRasterizer? _viewport3DRasterizer;
    private bool _recordedVisualBrush;

    private uint _nextVisualId = 1;
    private ulong _nextUserTag = 1;
    private uint _syncGeneration;
    private int _visitedNodeCount;
    private uint _currentRootId;
    private uint _overlayHostRootId;
    private bool _overlayHostActive;
    private bool _forceFullResync;
    private bool _disposed;

    public int RetainedVisualCount => _nodesByVisual.Count;

    public uint CurrentRootVisualId => _currentRootId;

    public bool TryGetVisualId(object sourceVisual, out uint visualId)
    {
        ArgumentNullException.ThrowIfNull(sourceVisual);
        if (_nodesByVisual.TryGetValue(sourceVisual, out RetainedVisualNode? node))
        {
            visualId = node.VisualId;
            return true;
        }

        visualId = 0;
        return false;
    }

    public bool TryGetUserTag(object sourceVisual, out ulong userTag)
    {
        ArgumentNullException.ThrowIfNull(sourceVisual);
        if (_nodesByVisual.TryGetValue(sourceVisual, out RetainedVisualNode? node))
        {
            userTag = node.UserTag;
            return true;
        }

        userTag = 0;
        return false;
    }

    public bool TryResolveVisualById(uint visualId, out object? sourceVisual)
        => _visualById.TryGetValue(visualId, out sourceVisual);

    public bool TryResolveVisualByTag(ulong userTag, out object? sourceVisual)
        => _visualByTag.TryGetValue(userTag, out sourceVisual);

    public void MarkDirty(object sourceVisual)
    {
        ArgumentNullException.ThrowIfNull(sourceVisual);
        if (_nodesByVisual.TryGetValue(sourceVisual, out RetainedVisualNode? node))
        {
            node.ContentDirty = true;
        }
    }

    public void ForceFullResync() => _forceFullResync = true;

    /// <summary>
    /// Synchronizes <paramref name="rootVisual"/> into <paramref name="sink"/> using incremental
    /// retained dirty tracking, and returns the native visual ID of the root (or <c>0</c> if null).
    /// </summary>
    public uint SyncTree(
        object? rootVisual,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver = null)
        => SyncTree(rootVisual, sink, resourceResolver, ReadOnlySpan<PortableOverlayVisual>.Empty);

    /// <summary>
    /// Synchronizes <paramref name="rootVisual"/> and any single-surface <paramref name="overlays"/>
    /// (such as mobile/browser popups) into <paramref name="sink"/>.
    /// </summary>
    public uint SyncTree(
        object? rootVisual,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        ReadOnlySpan<PortableOverlayVisual> overlays)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(sink);

        _syncGeneration++;
        _visitedNodeCount = 0;
        _skippedCleanNodes.Clear();
        bool forceFull = _forceFullResync;
        _forceFullResync = false;

        if (rootVisual is null)
        {
            if (_currentRootId != 0)
            {
                sink.SetRootVisual(0u);
                _currentRootId = 0;
            }
            _overlayHostActive = false;

            PruneStaleVisuals(sink);
            return 0u;
        }

        uint rootId = SyncVisualNode(rootVisual, sink, resourceResolver, forceFull, out _, out _);
        if (overlays.IsEmpty)
        {
            if (_overlayHostActive)
            {
                sink.ClearChildren(_overlayHostRootId);
                _overlayHostActive = false;
            }
            if (rootId != _currentRootId || forceFull)
            {
                sink.SetRootVisual(rootId);
                _currentRootId = rootId;
            }
        }
        else
        {
            if (_overlayHostRootId == 0u)
            {
                _overlayHostRootId = _nextVisualId++;
                sink.CreateVisual(_overlayHostRootId, LibreWpfVisualKind.Container);
                sink.SetVisible(_overlayHostRootId, true);
                sink.SetOpacity(_overlayHostRootId, 1f);
            }

            sink.ClearChildren(_overlayHostRootId);
            sink.AddChild(_overlayHostRootId, rootId, 0);

            for (int i = 0; i < overlays.Length; i++)
            {
                ref readonly PortableOverlayVisual ov = ref overlays[i];
                if (ov.RootVisual is null)
                {
                    continue;
                }

                uint ovId = SyncVisualNode(ov.RootVisual, sink, resourceResolver, forceFull, out _, out _);
                if (ovId != 0u)
                {
                    float ox = float.IsFinite(ov.OffsetX) ? ov.OffsetX : 0f;
                    float oy = float.IsFinite(ov.OffsetY) ? ov.OffsetY : 0f;
                    sink.SetTransform(ovId, 1f, 0f, 0f, 1f, ox, oy);
                    sink.SetHitTestVisible(ovId, ov.IsHitTestVisible);
                    sink.AddChild(_overlayHostRootId, ovId, 100_000 + i);
                }
            }

            _overlayHostActive = true;
            if (_currentRootId != _overlayHostRootId || forceFull)
            {
                sink.SetRootVisual(_overlayHostRootId);
                _currentRootId = _overlayHostRootId;
            }
        }

        PruneStaleVisuals(sink);
        _skippedCleanNodes.Clear();
        return _currentRootId;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (RetainedVisualNode node in _nodesByVisual.Values)
        {
            node.DisposeSubscription();
        }
        _nodesByVisual.Clear();
        _visualById.Clear();
        _visualByTag.Clear();
        _skippedCleanNodes.Clear();
        _currentRootId = 0;
    }

    private uint SyncVisualNode(
        object visual,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        bool forceFull,
        out int subtreeNodeCount,
        out bool subtreeHasDynamicState)
    {
        // Fast O(1) clean-subtree skip: when this visual and its entire descendant subtree
        // have no dynamic/animated state and their monotonic Visual subtree version is unchanged,
        // skip all state reads, draw-list checks, and child recursion.
        if (!forceFull &&
            _nodesByVisual.TryGetValue(visual, out RetainedVisualNode? existingNode) &&
            !existingNode.ContentDirty &&
            !existingNode.SubtreeHasDynamicState &&
            existingNode.LastSyncedSubtreeVersion != 0UL &&
            visual is IPortableVisualSubtreeVersionSource fastVerSrc &&
            fastVerSrc.PortableVisualSubtreeVersion == existingNode.LastSyncedSubtreeVersion)
        {
            if (existingNode.LastSeenGeneration != _syncGeneration)
            {
                existingNode.LastSeenGeneration = _syncGeneration;
                _visitedNodeCount += existingNode.SubtreeNodeCount;
                _skippedCleanNodes.Add(existingNode);
            }
            subtreeNodeCount = existingNode.SubtreeNodeCount;
            subtreeHasDynamicState = false;
            return existingNode.VisualId;
        }

        bool isSolidFastPath = visual is ILibreWpfVisualMetadataSource meta && meta.TryGetSolidColor(out _);
        bool isViewport3D = visual is IPortableViewport3DSceneSource;
        bool hasContentSource = visual is IPortableDrawingContentSource or IPortableRenderDataSource or ILibreWpfDirectDrawingContent or IPortableViewport3DSceneSource;
        LibreWpfVisualKind desiredKind = isSolidFastPath
            ? LibreWpfVisualKind.SolidColor
            : hasContentSource
                ? LibreWpfVisualKind.DrawList
                : LibreWpfVisualKind.Container;

        bool isNew = false;
        if (!_nodesByVisual.TryGetValue(visual, out RetainedVisualNode? node))
        {
            uint id = _nextVisualId++;
            ulong tag = _nextUserTag++;
            node = new RetainedVisualNode(visual, id, tag, desiredKind);
            _nodesByVisual.Add(visual, node);
            _visualById[id] = visual;
            _visualByTag[tag] = visual;
            isNew = true;

            if (visual is IPortableInvalidationSource invalidationSource &&
                invalidationSource.TrySubscribeInvalidated(node.OnSourceInvalidated, out IDisposable subscription))
            {
                node.Subscription = subscription;
            }
        }
        else if (node.Kind != desiredKind)
        {
            sink.DestroyVisual(node.VisualId);
            node.ResetForKind(desiredKind);
            isNew = true;
        }

        ulong currentSubtreeVersion = visual is IPortableVisualSubtreeVersionSource verSrc
            ? verSrc.PortableVisualSubtreeVersion
            : 0UL;
        bool localDynamic = currentSubtreeVersion == 0UL || isSolidFastPath || isViewport3D || visual is ILibreWpfDirectDrawingContent;

        if (node.LastSeenGeneration != _syncGeneration)
        {
            node.LastSeenGeneration = _syncGeneration;
            _visitedNodeCount++;
        }

        if (isNew || forceFull)
        {
            if (isNew)
            {
                sink.CreateVisual(node.VisualId, node.Kind);
            }
            sink.SetTag(node.VisualId, node.UserTag);
        }

        bool hitTestVisible = visual is not ILibreWpfVisualMetadataSource metaHit || metaHit.IsHitTestVisible;
        if (isNew || forceFull || node.HitTestVisible != hitTestVisible)
        {
            node.HitTestVisible = hitTestVisible;
            sink.SetHitTestVisible(node.VisualId, hitTestVisible);
        }

        // 1 & 2. Zero-allocation fast state snapshot (bounds + transform + opacity + visibility + clip + effects)
        object? visualOpacityMask = null;
        if (visual is IPortableVisualFastStateSource fastStateSrc &&
            fastStateSrc.TryGetPortableVisualFastState(out PortableVisualFastState fastState))
        {
            ResolveCompositorBoundsFast(visual, in fastState, out float bx, out float by, out float bw, out float bh);
            if (isNew || forceFull || !node.HasEmittedBounds ||
                !ApproxEqual(node.BoundsX, bx) || !ApproxEqual(node.BoundsY, by) ||
                !ApproxEqual(node.BoundsWidth, bw) || !ApproxEqual(node.BoundsHeight, bh))
            {
                node.HasEmittedBounds = true;
                node.BoundsX = bx;
                node.BoundsY = by;
                node.BoundsWidth = bw;
                node.BoundsHeight = bh;
                sink.SetBounds(node.VisualId, bx, by, bw, bh);
            }

            SyncVisualTransformFast(node, in fastState, sink, isNew || forceFull);
            SyncVisualOpacityAndVisibilityFast(node, in fastState, sink, isNew || forceFull);
            SyncVisualClipFast(node, in fastState, sink, resourceResolver, isNew || forceFull);
            SyncVisualEffectsFast(node, fastState.Effect ?? fastState.BitmapEffect, sink, isNew || forceFull);
            visualOpacityMask = fastState.OpacityMask;
        }
        else
        {
            localDynamic = true;
            PortableVisualLayoutState? layoutState = null;
            if (visual is IPortableVisualLayoutStateSource layoutStateSrc &&
                layoutStateSrc.TryGetPortableVisualLayoutState(out PortableVisualLayoutState resolvedLayout))
            {
                layoutState = resolvedLayout;
            }

            ResolveCompositorBounds(visual, layoutState, out float bx, out float by, out float bw, out float bh);
            if (isNew || forceFull || !node.HasEmittedBounds ||
                !ApproxEqual(node.BoundsX, bx) || !ApproxEqual(node.BoundsY, by) ||
                !ApproxEqual(node.BoundsWidth, bw) || !ApproxEqual(node.BoundsHeight, bh))
            {
                node.HasEmittedBounds = true;
                node.BoundsX = bx;
                node.BoundsY = by;
                node.BoundsWidth = bw;
                node.BoundsHeight = bh;
                sink.SetBounds(node.VisualId, bx, by, bw, bh);
            }

            PortableVisualState? state = null;
            if (visual is IPortableVisualStateSource stateSource &&
                stateSource.TryGetPortableVisualState(out PortableVisualState resolvedState))
            {
                state = resolvedState;
            }

            SyncVisualTransform(node, state, sink, isNew || forceFull);
            SyncVisualOpacityAndVisibility(node, state, sink, isNew || forceFull);
            SyncVisualClip(node, state, layoutState, sink, resourceResolver, isNew || forceFull);
            object? effectObj = state is not null && state.HasEffect ? state.Effect :
                                state is not null && state.HasBitmapEffect ? state.BitmapEffect : null;
            SyncVisualEffectsFast(node, effectObj, sink, isNew || forceFull);
            visualOpacityMask = state is not null && state.HasOpacityMask ? state.OpacityMask : null;
        }

        // 3. Solid color fast path OR DrawList content
        if (node.Kind == LibreWpfVisualKind.SolidColor &&
            visual is ILibreWpfVisualMetadataSource solidMeta &&
            solidMeta.TryGetSolidColor(out uint currentSolid))
        {
            if (isNew || forceFull || !node.HasSolidColor || node.SolidColor != currentSolid)
            {
                node.HasSolidColor = true;
                node.SolidColor = currentSolid;
                sink.SetSolidColor(node.VisualId, currentSolid);
            }
        }
        else if (node.Kind == LibreWpfVisualKind.DrawList)
        {
            object? currentContent = null;
            bool hasPortableContent = visual is IPortableDrawingContentSource contentSource &&
                                      contentSource.TryGetPortableDrawingContent(out currentContent);
            if (!hasPortableContent && visual is IPortableRenderDataSource)
            {
                currentContent = visual;
                hasPortableContent = true;
            }

            PortableRenderDataSnapshot? currentSnapshot = null;
            bool hasRenderDataSnapshot = currentContent is IPortableRenderDataSource rdSrc &&
                                         rdSrc.TryGetPortableRenderDataSnapshot(out currentSnapshot);

            bool isDirectContent = visual is ILibreWpfDirectDrawingContent;
            bool hasAnyDrawable = isViewport3D || isDirectContent || (hasRenderDataSnapshot && currentSnapshot is not null) || (hasPortableContent && currentContent is not null);
            bool opacityMaskChanged = !ReferenceEquals(node.LastOpacityMaskObject, visualOpacityMask);

            bool contentChanged = isNew || forceFull || isViewport3D || node.ContentDirty || node.HasAnimatedContent || opacityMaskChanged ||
                                  (hasPortableContent && !ReferenceEquals(node.LastContentObject, currentContent)) ||
                                  (hasRenderDataSnapshot && !ReferenceEquals(node.LastRenderDataSnapshot, currentSnapshot)) ||
                                  (!hasRenderDataSnapshot && node.LastRenderDataSnapshot is not null);

            if (contentChanged)
            {
                bool hadPreviousDrawable = node.HasRecordedDrawable;
                node.ContentDirty = false;
                node.HasAnimatedContent = false;
                node.LastOpacityMaskObject = visualOpacityMask;
                node.LastContentObject = currentContent;
                node.LastRenderDataSnapshot = currentSnapshot;
                node.HasRecordedDrawable = hasAnyDrawable;

                if (hasAnyDrawable || hadPreviousDrawable)
                {
                    _recordedVisualBrush = false;
                    sink.BeginDrawList(node.VisualId);
                    uint visualMaskPushed = 0u;
                    if (visualOpacityMask is not null && node.BoundsWidth > 0f && node.BoundsHeight > 0f)
                    {
                        visualMaskPushed = PushOpacityMaskBrush(
                            visualOpacityMask,
                            node.BoundsX,
                            node.BoundsY,
                            node.BoundsWidth,
                            node.BoundsHeight,
                            sink,
                            resourceResolver);
                    }
                    if (isViewport3D && visual is IPortableViewport3DSceneSource vp3dSource)
                    {
                        EmitViewport3DVisual(visual, vp3dSource, sink, resourceResolver);
                        node.HasAnimatedContent = true;
                    }
                    if (isDirectContent)
                    {
                        ((ILibreWpfDirectDrawingContent)visual).RecordDrawCommands(sink, resourceResolver);
                    }
                    if (hasRenderDataSnapshot && currentSnapshot is not null)
                    {
                        if (RecordPortableRenderData(currentSnapshot, sink, resourceResolver, depth: 0))
                        {
                            node.HasAnimatedContent = true;
                        }
                    }
                    else if (hasPortableContent && currentContent is not null)
                    {
                        RecordPortableDrawing(currentContent, sink, resourceResolver, depth: 0);
                    }
                    if (_recordedVisualBrush)
                    {
                        node.HasAnimatedContent = true;
                    }
                    if (visualMaskPushed > 0u)
                    {
                        sink.Pop(visualMaskPushed);
                    }
                    sink.EndDrawList();
                }
            }
        }

        // 4. Children (IPortableVisualChildrenSource)
        SyncVisualChildren(visual, node, sink, resourceResolver, isNew || forceFull, out int childrenNodeCount, out bool childrenDynamic);

        if (node.HasAnimatedContent)
        {
            localDynamic = true;
        }

        subtreeNodeCount = 1 + childrenNodeCount;
        subtreeHasDynamicState = localDynamic || childrenDynamic;
        node.SubtreeNodeCount = subtreeNodeCount;
        node.SubtreeHasDynamicState = subtreeHasDynamicState;
        node.LastSyncedSubtreeVersion = currentSubtreeVersion;

        return node.VisualId;
    }

    private void SyncVisualTransform(
        RetainedVisualNode node,
        PortableVisualState? state,
        ILibreWpfDrawingSink sink,
        bool force)
    {
        PortableMatrix3x2 matrix = PortableMatrix3x2.Identity;

        if (state is not null && state.HasTransform && state.Transform is not null)
        {
            matrix = EvaluateTransformObject(state.Transform);
        }

        if (state is not null && state.HasOffset &&
            (state.Offset.X != 0.0 || state.Offset.Y != 0.0))
        {
            matrix = new PortableMatrix3x2(
                matrix.M11,
                matrix.M12,
                matrix.M21,
                matrix.M22,
                matrix.OffsetX + state.Offset.X,
                matrix.OffsetY + state.Offset.Y);
        }

        float m11 = SanitizeFloat(matrix.M11, 1f);
        float m12 = SanitizeFloat(matrix.M12, 0f);
        float m21 = SanitizeFloat(matrix.M21, 0f);
        float m22 = SanitizeFloat(matrix.M22, 1f);
        float m31 = SanitizeFloat(matrix.OffsetX, 0f);
        float m32 = SanitizeFloat(matrix.OffsetY, 0f);

        bool isIdentity = ApproxEqual(m11, 1f) && ApproxEqual(m12, 0f) &&
                          ApproxEqual(m21, 0f) && ApproxEqual(m22, 1f) &&
                          ApproxEqual(m31, 0f) && ApproxEqual(m32, 0f);

        bool changed = !ApproxEqual(node.M11, m11) || !ApproxEqual(node.M12, m12) ||
                       !ApproxEqual(node.M21, m21) || !ApproxEqual(node.M22, m22) ||
                       !ApproxEqual(node.M31, m31) || !ApproxEqual(node.M32, m32);

        if (changed || (force && !isIdentity))
        {
            node.M11 = m11;
            node.M12 = m12;
            node.M21 = m21;
            node.M22 = m22;
            node.M31 = m31;
            node.M32 = m32;
            sink.SetTransform(node.VisualId, m11, m12, m21, m22, m31, m32);
        }
    }

    private void SyncVisualOpacityAndVisibility(
        RetainedVisualNode node,
        PortableVisualState? state,
        ILibreWpfDrawingSink sink,
        bool force)
    {
        float opacity = state is not null && state.HasOpacity
            ? Math.Clamp(SanitizeFloat(state.Opacity, 1f), 0f, 1f)
            : 1f;

        if (!ApproxEqual(node.Opacity, opacity) || (force && !ApproxEqual(opacity, 1f)))
        {
            node.Opacity = opacity;
            sink.SetOpacity(node.VisualId, opacity);
        }

        bool visible = state is null || !state.HasVisibility || state.Visibility == PortableVisualVisibility.Visible;
        if (node.Visible != visible || (force && !visible))
        {
            node.Visible = visible;
            sink.SetVisible(node.VisualId, visible);
        }
    }

    private void SyncVisualClip(
        RetainedVisualNode node,
        PortableVisualState? state,
        PortableVisualLayoutState? layoutState,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        bool force)
    {
        bool hasRectClip = false;
        float cx = 0f, cy = 0f, cw = 0f, ch = 0f, rx = 0f, ry = 0f;
        ulong geomClipHandle = 0UL;

        if (state is not null && state.HasClip && state.Clip is not null)
        {
            ApplyClipObject(state.Clip, resourceResolver, ref hasRectClip, ref cx, ref cy, ref cw, ref ch, ref rx, ref ry, ref geomClipHandle);
        }

        if (state is not null && state.HasScrollableAreaClip &&
            !state.ScrollableAreaClip.IsEmpty &&
            state.ScrollableAreaClip.Width >= 0 && state.ScrollableAreaClip.Height >= 0)
        {
            IntersectRectClip(
                ref hasRectClip, ref cx, ref cy, ref cw, ref ch, ref rx, ref ry,
                SanitizeFloat(state.ScrollableAreaClip.X, 0f),
                SanitizeFloat(state.ScrollableAreaClip.Y, 0f),
                SanitizeFloat(state.ScrollableAreaClip.Width, 0f),
                SanitizeFloat(state.ScrollableAreaClip.Height, 0f),
                0f, 0f);
        }

        if (layoutState is not null)
        {
            if (layoutState.HasLayoutClip && layoutState.LayoutClip is not null)
            {
                ApplyClipObject(layoutState.LayoutClip, resourceResolver, ref hasRectClip, ref cx, ref cy, ref cw, ref ch, ref rx, ref ry, ref geomClipHandle);
            }
            else if (layoutState.HasClipToBounds && layoutState.ClipToBounds && layoutState.HasRenderSize)
            {
                IntersectRectClip(
                    ref hasRectClip, ref cx, ref cy, ref cw, ref ch, ref rx, ref ry,
                    0f,
                    0f,
                    SanitizeFloat(layoutState.RenderSize.Width, 0f),
                    SanitizeFloat(layoutState.RenderSize.Height, 0f),
                    0f, 0f);
            }
        }

        if (hasRectClip)
        {
            if (force || !node.HasClip ||
                !ApproxEqual(node.ClipX, cx) || !ApproxEqual(node.ClipY, cy) ||
                !ApproxEqual(node.ClipW, cw) || !ApproxEqual(node.ClipH, ch) ||
                !ApproxEqual(node.ClipRx, rx) || !ApproxEqual(node.ClipRy, ry))
            {
                node.HasClip = true;
                node.ClipX = cx;
                node.ClipY = cy;
                node.ClipW = cw;
                node.ClipH = ch;
                node.ClipRx = rx;
                node.ClipRy = ry;
                sink.SetClipRect(node.VisualId, cx, cy, cw, ch, rx, ry);
            }
        }
        else if (node.HasClip)
        {
            node.HasClip = false;
            sink.ClearClipRect(node.VisualId);
        }

        if (geomClipHandle != 0UL)
        {
            if (force || node.ClipGeometryHandle != geomClipHandle)
            {
                node.ClipGeometryHandle = geomClipHandle;
                sink.SetClipGeometry(node.VisualId, geomClipHandle);
            }
        }
        else if (node.ClipGeometryHandle != 0UL)
        {
            node.ClipGeometryHandle = 0UL;
            sink.ClearClipGeometry(node.VisualId);
        }
    }

    private void SyncVisualEffectsFast(
        RetainedVisualNode node,
        object? effectObj,
        ILibreWpfDrawingSink sink,
        bool force)
    {
        if (!force && ReferenceEquals(node.LastEffectObject, effectObj) && effectObj is null)
        {
            return;
        }

        node.LastEffectObject = effectObj;
        float blurRadius = 0f;
        bool hasShadow = false;
        float shadowDx = 0f, shadowDy = 0f, shadowBlur = 0f;
        uint shadowRgba = 0u;

        if (effectObj is IPortableEffectSource effectSource &&
            effectSource.TryGetPortableEffect(out PortableEffect effect))
        {
            if (effect.Kind == PortableEffectKind.Blur && effect.Radius > 0.0)
            {
                blurRadius = SanitizeFloat(effect.Radius, 0f);
            }
            else if (effect.Kind == PortableEffectKind.DropShadow)
            {
                hasShadow = true;
                double radians = effect.Direction * (Math.PI / 180.0);
                shadowDx = SanitizeFloat(Math.Cos(radians) * effect.ShadowDepth, 0f);
                shadowDy = SanitizeFloat(-Math.Sin(radians) * effect.ShadowDepth, 0f);
                shadowBlur = SanitizeFloat(effect.BlurRadius, 0f);
                shadowRgba = LibreWpfColor.FromPortableColor(effect.Color, effect.Opacity);
            }
        }

        if (!ApproxEqual(node.BlurRadius, blurRadius) || (force && blurRadius > 0f))
        {
            node.BlurRadius = blurRadius;
            sink.SetBlurEffect(node.VisualId, blurRadius);
        }

        if (hasShadow)
        {
            if (force || !node.HasDropShadow ||
                !ApproxEqual(node.ShadowDx, shadowDx) ||
                !ApproxEqual(node.ShadowDy, shadowDy) ||
                !ApproxEqual(node.ShadowBlur, shadowBlur) ||
                node.ShadowRgba != shadowRgba)
            {
                node.HasDropShadow = true;
                node.ShadowDx = shadowDx;
                node.ShadowDy = shadowDy;
                node.ShadowBlur = shadowBlur;
                node.ShadowRgba = shadowRgba;
                sink.SetDropShadow(node.VisualId, shadowDx, shadowDy, shadowBlur, shadowRgba);
            }
        }
        else if (node.HasDropShadow)
        {
            node.HasDropShadow = false;
            node.ShadowDx = 0f;
            node.ShadowDy = 0f;
            node.ShadowBlur = 0f;
            node.ShadowRgba = 0u;
            sink.SetDropShadow(node.VisualId, 0f, 0f, 0f, 0u);
        }
    }

    private void SyncVisualTransformFast(
        RetainedVisualNode node,
        in PortableVisualFastState state,
        ILibreWpfDrawingSink sink,
        bool force)
    {
        PortableMatrix3x2 matrix = state.Transform is not null
            ? EvaluateTransformObject(state.Transform)
            : PortableMatrix3x2.Identity;

        if (state.Offset.X != 0.0 || state.Offset.Y != 0.0)
        {
            matrix = new PortableMatrix3x2(
                matrix.M11,
                matrix.M12,
                matrix.M21,
                matrix.M22,
                matrix.OffsetX + state.Offset.X,
                matrix.OffsetY + state.Offset.Y);
        }

        float m11 = SanitizeFloat(matrix.M11, 1f);
        float m12 = SanitizeFloat(matrix.M12, 0f);
        float m21 = SanitizeFloat(matrix.M21, 0f);
        float m22 = SanitizeFloat(matrix.M22, 1f);
        float m31 = SanitizeFloat(matrix.OffsetX, 0f);
        float m32 = SanitizeFloat(matrix.OffsetY, 0f);

        bool isIdentity = ApproxEqual(m11, 1f) && ApproxEqual(m12, 0f) &&
                          ApproxEqual(m21, 0f) && ApproxEqual(m22, 1f) &&
                          ApproxEqual(m31, 0f) && ApproxEqual(m32, 0f);

        bool changed = !ApproxEqual(node.M11, m11) || !ApproxEqual(node.M12, m12) ||
                       !ApproxEqual(node.M21, m21) || !ApproxEqual(node.M22, m22) ||
                       !ApproxEqual(node.M31, m31) || !ApproxEqual(node.M32, m32);

        if (changed || (force && !isIdentity))
        {
            node.M11 = m11;
            node.M12 = m12;
            node.M21 = m21;
            node.M22 = m22;
            node.M31 = m31;
            node.M32 = m32;
            sink.SetTransform(node.VisualId, m11, m12, m21, m22, m31, m32);
        }
    }

    private void SyncVisualOpacityAndVisibilityFast(
        RetainedVisualNode node,
        in PortableVisualFastState state,
        ILibreWpfDrawingSink sink,
        bool force)
    {
        float opacity = Math.Clamp(SanitizeFloat(state.Opacity, 1f), 0f, 1f);
        if (!ApproxEqual(node.Opacity, opacity) || (force && !ApproxEqual(opacity, 1f)))
        {
            node.Opacity = opacity;
            sink.SetOpacity(node.VisualId, opacity);
        }

        bool visible = state.Visibility == PortableVisualVisibility.Visible;
        if (node.Visible != visible || (force && !visible))
        {
            node.Visible = visible;
            sink.SetVisible(node.VisualId, visible);
        }
    }

    private void SyncVisualClipFast(
        RetainedVisualNode node,
        in PortableVisualFastState state,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        bool force)
    {
        bool hasRectClip = false;
        float cx = 0f, cy = 0f, cw = 0f, ch = 0f, rx = 0f, ry = 0f;
        ulong geomClipHandle = 0UL;

        if (state.Clip is not null)
        {
            ApplyClipObject(state.Clip, resourceResolver, ref hasRectClip, ref cx, ref cy, ref cw, ref ch, ref rx, ref ry, ref geomClipHandle);
        }

        if (state.HasScrollableAreaClip &&
            !state.ScrollableAreaClip.IsEmpty &&
            state.ScrollableAreaClip.Width >= 0 && state.ScrollableAreaClip.Height >= 0)
        {
            IntersectRectClip(
                ref hasRectClip, ref cx, ref cy, ref cw, ref ch, ref rx, ref ry,
                SanitizeFloat(state.ScrollableAreaClip.X, 0f),
                SanitizeFloat(state.ScrollableAreaClip.Y, 0f),
                SanitizeFloat(state.ScrollableAreaClip.Width, 0f),
                SanitizeFloat(state.ScrollableAreaClip.Height, 0f),
                0f, 0f);
        }

        if (state.HasLayoutClipRect && !state.LayoutClipRect.IsEmpty)
        {
            IntersectRectClip(
                ref hasRectClip, ref cx, ref cy, ref cw, ref ch, ref rx, ref ry,
                SanitizeFloat(state.LayoutClipRect.X, 0f),
                SanitizeFloat(state.LayoutClipRect.Y, 0f),
                SanitizeFloat(state.LayoutClipRect.Width, 0f),
                SanitizeFloat(state.LayoutClipRect.Height, 0f),
                0f, 0f);
        }
        else if (state.LayoutClip is not null)
        {
            ApplyClipObject(state.LayoutClip, resourceResolver, ref hasRectClip, ref cx, ref cy, ref cw, ref ch, ref rx, ref ry, ref geomClipHandle);
        }
        else if (state.ClipToBounds && state.HasRenderSize)
        {
            IntersectRectClip(
                ref hasRectClip, ref cx, ref cy, ref cw, ref ch, ref rx, ref ry,
                0f,
                0f,
                SanitizeFloat(state.RenderSize.Width, 0f),
                SanitizeFloat(state.RenderSize.Height, 0f),
                0f, 0f);
        }

        if (hasRectClip)
        {
            if (force || !node.HasClip ||
                !ApproxEqual(node.ClipX, cx) || !ApproxEqual(node.ClipY, cy) ||
                !ApproxEqual(node.ClipW, cw) || !ApproxEqual(node.ClipH, ch) ||
                !ApproxEqual(node.ClipRx, rx) || !ApproxEqual(node.ClipRy, ry))
            {
                node.HasClip = true;
                node.ClipX = cx;
                node.ClipY = cy;
                node.ClipW = cw;
                node.ClipH = ch;
                node.ClipRx = rx;
                node.ClipRy = ry;
                sink.SetClipRect(node.VisualId, cx, cy, cw, ch, rx, ry);
            }
        }
        else if (node.HasClip)
        {
            node.HasClip = false;
            sink.ClearClipRect(node.VisualId);
        }

        if (geomClipHandle != 0UL)
        {
            if (force || node.ClipGeometryHandle != geomClipHandle)
            {
                node.ClipGeometryHandle = geomClipHandle;
                sink.SetClipGeometry(node.VisualId, geomClipHandle);
            }
        }
        else if (node.ClipGeometryHandle != 0UL)
        {
            node.ClipGeometryHandle = 0UL;
            sink.ClearClipGeometry(node.VisualId);
        }
    }

    private void SyncVisualChildren(
        object visual,
        RetainedVisualNode node,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        bool force,
        out int totalChildNodes,
        out bool anyChildDynamic)
    {
        totalChildNodes = 0;
        anyChildDynamic = false;
        if (visual is not IPortableVisualChildrenSource childrenSource ||
            !childrenSource.TryGetPortableVisualChildCount(out int count) ||
            count <= 0)
        {
            if (node.ChildIds.Count > 0)
            {
                sink.ClearChildren(node.VisualId);
                node.ChildIds.Clear();
                node.ChildZIndices.Clear();
            }
            return;
        }

        uint[]? rentedIds = null;
        int[]? rentedZ = null;
        Span<uint> newChildIdsBuf = count <= 16 ? stackalloc uint[16] : (rentedIds = ArrayPool<uint>.Shared.Rent(count));
        Span<int> newZIndicesBuf = count <= 16 ? stackalloc int[16] : (rentedZ = ArrayPool<int>.Shared.Rent(count));
        int newCount = 0;

        try
        {
            for (int i = 0; i < count; i++)
            {
                if (!childrenSource.TryGetPortableVisualChild(i, out object? child) || child is null)
                {
                    continue;
                }

                uint childId = SyncVisualNode(child, sink, resourceResolver, force, out int childNodeCount, out bool childDynamic);
                totalChildNodes += childNodeCount;
                if (childDynamic) anyChildDynamic = true;
                int zIndex = child is ILibreWpfVisualMetadataSource meta ? meta.ZIndex : 0;
                newChildIdsBuf[newCount] = childId;
                newZIndicesBuf[newCount] = zIndex;
                newCount++;
            }

            ReadOnlySpan<uint> newChildIds = newChildIdsBuf[..newCount];
            ReadOnlySpan<int> newZIndices = newZIndicesBuf[..newCount];

            bool identical = !force && node.ChildIds.Count == newCount;
            if (identical)
            {
                for (int i = 0; i < newCount; i++)
                {
                    if (node.ChildIds[i] != newChildIds[i] || node.ChildZIndices[i] != newZIndices[i])
                    {
                        identical = false;
                        break;
                    }
                }
            }

            if (identical)
            {
                return;
            }

            if (!force && IsPrefix(node.ChildIds, node.ChildZIndices, newChildIds, newZIndices))
            {
                for (int i = node.ChildIds.Count; i < newCount; i++)
                {
                    sink.AddChild(node.VisualId, newChildIds[i], newZIndices[i]);
                    node.ChildIds.Add(newChildIds[i]);
                    node.ChildZIndices.Add(newZIndices[i]);
                }
                return;
            }

            if (node.ChildIds.Count > 0)
            {
                if (!force && TryEmitRemovalsOnly(node, newChildIds, newZIndices, sink))
                {
                    return;
                }

                sink.ClearChildren(node.VisualId);
            }

            node.ChildIds.Clear();
            node.ChildZIndices.Clear();
            for (int i = 0; i < newCount; i++)
            {
                sink.AddChild(node.VisualId, newChildIds[i], newZIndices[i]);
                node.ChildIds.Add(newChildIds[i]);
                node.ChildZIndices.Add(newZIndices[i]);
            }
        }
        finally
        {
            if (rentedIds is not null) ArrayPool<uint>.Shared.Return(rentedIds);
            if (rentedZ is not null) ArrayPool<int>.Shared.Return(rentedZ);
        }
    }

    private static void IntersectRectClip(
        ref bool hasRectClip, ref float cx, ref float cy, ref float cw, ref float ch, ref float rx, ref float ry,
        float x, float y, float w, float h, float crx, float cry)
    {
        if (!hasRectClip)
        {
            hasRectClip = true;
            cx = x;
            cy = y;
            cw = Math.Max(0f, w);
            ch = Math.Max(0f, h);
            rx = crx;
            ry = cry;
            return;
        }

        float left = MathF.Max(cx, x);
        float top = MathF.Max(cy, y);
        float right = MathF.Min(cx + cw, x + Math.Max(0f, w));
        float bottom = MathF.Min(cy + ch, y + Math.Max(0f, h));
        cx = left;
        cy = top;
        cw = MathF.Max(0f, right - left);
        ch = MathF.Max(0f, bottom - top);
        rx = MathF.Max(rx, crx);
        ry = MathF.Max(ry, cry);
    }

    private static void ApplyClipObject(
        object clipObj,
        ILibreWpfResourceResolver? resourceResolver,
        ref bool hasRectClip, ref float cx, ref float cy, ref float cw, ref float ch, ref float rx, ref float ry,
        ref ulong geomClipHandle)
    {
        if (TryExtractClipRect(clipObj, out float x, out float y, out float w, out float h, out float crx, out float cry))
        {
            IntersectRectClip(ref hasRectClip, ref cx, ref cy, ref cw, ref ch, ref rx, ref ry, x, y, w, h, crx, cry);
        }
        else if (resourceResolver is not null &&
                 clipObj is IPortableGeometryPathSource pathSrc &&
                 pathSrc.TryGetPortableGeometryPath(out PortableGeometryPath path) &&
                 resourceResolver.TryResolveGeometry(path, out ulong handle))
        {
            geomClipHandle = handle;
        }
    }

    private static bool IsPrefix(List<uint> oldIds, List<int> oldZ, ReadOnlySpan<uint> newIds, ReadOnlySpan<int> newZ)
    {
        if (oldIds.Count > newIds.Length)
        {
            return false;
        }

        for (int i = 0; i < oldIds.Count; i++)
        {
            if (oldIds[i] != newIds[i] || oldZ[i] != newZ[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryEmitRemovalsOnly(
        RetainedVisualNode node,
        ReadOnlySpan<uint> newIds,
        ReadOnlySpan<int> newZ,
        ILibreWpfDrawingSink sink)
    {
        if (newIds.Length >= node.ChildIds.Count)
        {
            return false;
        }

        int newIdx = 0;
        for (int oldIdx = 0; oldIdx < node.ChildIds.Count && newIdx < newIds.Length; oldIdx++)
        {
            if (node.ChildIds[oldIdx] == newIds[newIdx] && node.ChildZIndices[oldIdx] == newZ[newIdx])
            {
                newIdx++;
            }
        }

        if (newIdx != newIds.Length)
        {
            return false;
        }

        int keepIdx = 0;
        for (int oldIdx = 0; oldIdx < node.ChildIds.Count; oldIdx++)
        {
            if (keepIdx < newIds.Length &&
                node.ChildIds[oldIdx] == newIds[keepIdx] &&
                node.ChildZIndices[oldIdx] == newZ[keepIdx])
            {
                keepIdx++;
            }
            else
            {
                sink.RemoveChild(node.VisualId, node.ChildIds[oldIdx]);
            }
        }

        node.ChildIds.Clear();
        node.ChildZIndices.Clear();
        for (int i = 0; i < newIds.Length; i++)
        {
            node.ChildIds.Add(newIds[i]);
            node.ChildZIndices.Add(newZ[i]);
        }
        return true;
    }

    private void MarkSkippedSubtreeSeen(RetainedVisualNode node)
    {
        for (int i = 0; i < node.ChildIds.Count; i++)
        {
            if (_visualById.TryGetValue(node.ChildIds[i], out object? childObj) &&
                _nodesByVisual.TryGetValue(childObj, out RetainedVisualNode? childNode) &&
                childNode.LastSeenGeneration != _syncGeneration)
            {
                childNode.LastSeenGeneration = _syncGeneration;
                MarkSkippedSubtreeSeen(childNode);
            }
        }
    }

    private void PruneStaleVisuals(ILibreWpfDrawingSink sink)
    {
        if (_visitedNodeCount == _nodesByVisual.Count)
        {
            return;
        }

        for (int i = 0; i < _skippedCleanNodes.Count; i++)
        {
            MarkSkippedSubtreeSeen(_skippedCleanNodes[i]);
        }

        _pruneScratch.Clear();
        foreach (RetainedVisualNode node in _nodesByVisual.Values)
        {
            if (node.LastSeenGeneration != _syncGeneration)
            {
                _pruneScratch.Add(node);
            }
        }

        for (int i = 0; i < _pruneScratch.Count; i++)
        {
            RetainedVisualNode stale = _pruneScratch[i];
            stale.DisposeSubscription();
            _nodesByVisual.Remove(stale.Visual);
            _visualById.Remove(stale.VisualId);
            _visualByTag.Remove(stale.UserTag);
            sink.DestroyVisual(stale.VisualId);
        }

        _pruneScratch.Clear();
    }

    /// <summary>
    /// Decodes WPF MIL <see cref="PortableRenderDataSnapshot"/> records (0x3e..0x56) emitted by
    /// <c>PresentationCore.RenderData</c> directly into <paramref name="sink"/>.
    /// Returns <see langword="true"/> if any animated command was encountered.
    /// </summary>
    private bool RecordPortableRenderData(
        PortableRenderDataSnapshot snapshot,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        int depth)
    {
        if (depth > 64)
        {
            return false;
        }

        ReadOnlySpan<byte> source = snapshot.RenderData;
        IReadOnlyList<object?> resources = snapshot.DependentResources;
        if (source.Length < 8)
        {
            return false;
        }

        bool hasAnimated = false;
        int scopeStackBase = _scopePopStack.Count;
        uint openNativeScopes = 0u;

        try
        {
            int offset = 0;
            while (offset + 8 <= source.Length)
            {
                int recordSize = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset, 4));
                int command = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset + 4, 4));
                if (recordSize < 8 || (recordSize & 7) != 0 || recordSize > source.Length - offset)
                {
                    break;
                }

                ReadOnlySpan<byte> payload = source.Slice(offset + 8, recordSize - 8);
                switch (command)
                {
                    case MilCmdDrawLine:
                    case MilCmdDrawLineAnimate:
                    {
                        if (payload.Length < 36) break;
                        double x0 = ReadDouble(payload, 0);
                        double y0 = ReadDouble(payload, 8);
                        double x1 = ReadDouble(payload, 16);
                        double y1 = ReadDouble(payload, 24);
                        uint penToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(32, 4));
                        if (command == MilCmdDrawLineAnimate && payload.Length >= 44)
                        {
                            hasAnimated = true;
                            TryReadAnimatedPoint(resources, BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(36, 4)), ref x0, ref y0);
                            TryReadAnimatedPoint(resources, BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(40, 4)), ref x1, ref y1);
                        }

                        object? penObj = ResolveResource(resources, penToken);
                        if (penObj is not null)
                        {
                            ResolvePenFull(penObj, out uint strokeRgba, out float strokeWidth, out LibreWpfLineCap cap, out _, out _, out _, out _);
                            if (strokeRgba != 0u && strokeWidth > 0f)
                            {
                                sink.DrawLine(
                                    SanitizeFloat(x0, 0f), SanitizeFloat(y0, 0f),
                                    SanitizeFloat(x1, 0f), SanitizeFloat(y1, 0f),
                                    strokeRgba, strokeWidth, cap);
                            }
                        }
                        break;
                    }

                    case MilCmdDrawRectangle:
                    case MilCmdDrawRectangleAnimate:
                    {
                        if (payload.Length < 40) break;
                        double rx = ReadDouble(payload, 0);
                        double ry = ReadDouble(payload, 8);
                        double rw = ReadDouble(payload, 16);
                        double rh = ReadDouble(payload, 24);
                        uint brushToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(32, 4));
                        uint penToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(36, 4));
                        if (command == MilCmdDrawRectangleAnimate && payload.Length >= 44)
                        {
                            hasAnimated = true;
                            TryReadAnimatedRect(resources, BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(40, 4)), ref rx, ref ry, ref rw, ref rh);
                        }

                        EmitRectWithResources(
                            SanitizeFloat(rx, 0f), SanitizeFloat(ry, 0f),
                            SanitizeFloat(rw, 0f), SanitizeFloat(rh, 0f),
                            0f, 0f,
                            ResolveResource(resources, brushToken),
                            ResolveResource(resources, penToken),
                            sink, resourceResolver, depth);
                        break;
                    }

                    case MilCmdDrawRoundedRectangle:
                    case MilCmdDrawRoundedRectangleAnimate:
                    {
                        if (payload.Length < 56) break;
                        double rx = ReadDouble(payload, 0);
                        double ry = ReadDouble(payload, 8);
                        double rw = ReadDouble(payload, 16);
                        double rh = ReadDouble(payload, 24);
                        double radX = ReadDouble(payload, 32);
                        double radY = ReadDouble(payload, 40);
                        uint brushToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(48, 4));
                        uint penToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(52, 4));
                        if (command == MilCmdDrawRoundedRectangleAnimate && payload.Length >= 68)
                        {
                            hasAnimated = true;
                            TryReadAnimatedRect(resources, BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(56, 4)), ref rx, ref ry, ref rw, ref rh);
                            TryReadAnimatedDouble(resources, BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(60, 4)), ref radX);
                            TryReadAnimatedDouble(resources, BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(64, 4)), ref radY);
                        }

                        EmitRectWithResources(
                            SanitizeFloat(rx, 0f), SanitizeFloat(ry, 0f),
                            SanitizeFloat(rw, 0f), SanitizeFloat(rh, 0f),
                            Math.Max(0f, SanitizeFloat(radX, 0f)),
                            Math.Max(0f, SanitizeFloat(radY, 0f)),
                            ResolveResource(resources, brushToken),
                            ResolveResource(resources, penToken),
                            sink, resourceResolver, depth);
                        break;
                    }

                    case MilCmdDrawEllipse:
                    case MilCmdDrawEllipseAnimate:
                    {
                        if (payload.Length < 40) break;
                        double cx = ReadDouble(payload, 0);
                        double cy = ReadDouble(payload, 8);
                        double erx = ReadDouble(payload, 16);
                        double ery = ReadDouble(payload, 24);
                        uint brushToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(32, 4));
                        uint penToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(36, 4));
                        if (command == MilCmdDrawEllipseAnimate && payload.Length >= 52)
                        {
                            hasAnimated = true;
                            TryReadAnimatedPoint(resources, BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(40, 4)), ref cx, ref cy);
                            TryReadAnimatedDouble(resources, BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(44, 4)), ref erx);
                            TryReadAnimatedDouble(resources, BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(48, 4)), ref ery);
                        }

                        object? brushObj = ResolveResource(resources, brushToken);
                        object? penObj = ResolveResource(resources, penToken);
                        float fcx = SanitizeFloat(cx, 0f);
                        float fcy = SanitizeFloat(cy, 0f);
                        float frx = Math.Max(0f, SanitizeFloat(erx, 0f));
                        float fry = Math.Max(0f, SanitizeFloat(ery, 0f));
                        uint strokeRgba = 0u;
                        float strokeWidth = 0f;
                        if (penObj is not null)
                        {
                            ResolvePenFull(penObj, out strokeRgba, out strokeWidth, out _, out _, out _, out _, out _);
                        }

                        bool handledComplexFill = false;
                        if (brushObj is not null && frx > 0f && fry > 0f &&
                            brushObj is not IPortableSolidColorBrushSource)
                        {
                            float ex = fcx - frx;
                            float ey = fcy - fry;
                            float ew = frx * 2f;
                            float eh = fry * 2f;
                            if (brushObj is IPortableTileBrushSource ellipseTileSrc &&
                                ellipseTileSrc.TryGetPortableTileBrush(out PortableTileBrush ellipseTile))
                            {
                                sink.PushClipRect(ex, ey, ew, eh, frx, fry);
                                EmitTileBrushInRect(ellipseTile, ex, ey, ew, eh, sink, resourceResolver, depth);
                                sink.Pop(1u);
                                handledComplexFill = true;
                            }
                            else
                            {
                                PortableBrush? ellipseBrush = TryResolvePortableBrush(brushObj);
                                if (ellipseBrush is not null && ellipseBrush.Kind == PortableBrushKind.LinearGradient && ellipseBrush.GradientStops.Length > 0)
                                {
                                    EmitLinearGradientRect(ex, ey, ew, eh, frx, fry, ellipseBrush, sink);
                                    handledComplexFill = true;
                                }
                                else if (ellipseBrush is not null && ellipseBrush.Kind == PortableBrushKind.RadialGradient && ellipseBrush.GradientStops.Length > 0)
                                {
                                    EmitRadialGradientRect(ex, ey, ew, eh, frx, fry, ellipseBrush, sink);
                                    handledComplexFill = true;
                                }
                            }
                        }

                        if (handledComplexFill)
                        {
                            if (strokeRgba != 0u && strokeWidth > 0f)
                            {
                                sink.DrawEllipse(fcx, fcy, frx, fry, 0u, strokeRgba, strokeWidth);
                            }
                        }
                        else
                        {
                            uint fillRgba = ExtractBrushSolidColor(brushObj);
                            if (fillRgba != 0u || (strokeRgba != 0u && strokeWidth > 0f))
                            {
                                sink.DrawEllipse(fcx, fcy, frx, fry, fillRgba, strokeRgba, strokeWidth);
                            }
                        }
                        break;
                    }

                    case MilCmdDrawGeometry:
                    {
                        if (payload.Length < 12) break;
                        uint brushToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                        uint penToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
                        uint geomToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));
                        object? geomObj = ResolveResource(resources, geomToken);
                        if (geomObj is not null)
                        {
                            object? brushObj = ResolveResource(resources, brushToken);
                            object? penObj = ResolveResource(resources, penToken);
                            RecordGeometryWithPen(geomObj, brushObj, penObj, sink, resourceResolver, depth);
                        }
                        break;
                    }

                    case MilCmdDrawImage:
                    case MilCmdDrawImageAnimate:
                    {
                        if (payload.Length < 36) break;
                        double x = ReadDouble(payload, 0);
                        double y = ReadDouble(payload, 8);
                        double w = ReadDouble(payload, 16);
                        double h = ReadDouble(payload, 24);
                        uint imgToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(32, 4));
                        if (command == MilCmdDrawImageAnimate && payload.Length >= 40)
                        {
                            hasAnimated = true;
                            TryReadAnimatedRect(resources, BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(36, 4)), ref x, ref y, ref w, ref h);
                        }

                        object? imgObj = ResolveResource(resources, imgToken);
                        if (imgObj is not null && w > 0 && h > 0)
                        {
                            EmitImageSource(
                                imgObj,
                                SanitizeFloat(x, 0f), SanitizeFloat(y, 0f),
                                SanitizeFloat(w, 0f), SanitizeFloat(h, 0f),
                                1f, sink, resourceResolver, depth);
                        }
                        break;
                    }

                    case MilCmdDrawGlyphRun:
                    {
                        if (payload.Length < 8) break;
                        uint brushToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                        uint runToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
                        object? runObj = ResolveResource(resources, runToken);
                        if (runObj is not null && resourceResolver is not null)
                        {
                            object? brushObj = ResolveResource(resources, brushToken);
                            uint fgRgba = ExtractBrushSolidColor(brushObj);
                            if (fgRgba == 0u && brushObj is not null && brushObj is not IPortableSolidColorBrushSource)
                            {
                                fgRgba = LibreWpfColor.Black;
                            }
                            if (fgRgba != 0u)
                            {
                                EmitGlyphRunObject(runObj, fgRgba, sink, resourceResolver);
                            }
                        }
                        break;
                    }

                    case MilCmdDrawDrawing:
                    {
                        if (payload.Length < 4) break;
                        uint drawToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                        object? drawObj = ResolveResource(resources, drawToken);
                        if (drawObj is not null)
                        {
                            RecordPortableDrawing(drawObj, sink, resourceResolver, depth + 1);
                        }
                        break;
                    }

                    case MilCmdPushClip:
                    {
                        uint pushed = 0u;
                        if (payload.Length >= 4)
                        {
                            uint clipToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                            object? clipObj = ResolveResource(resources, clipToken);
                            if (clipObj is not null)
                            {
                                if (TryExtractClipRect(clipObj, out float cx, out float cy, out float cw, out float ch, out float rx, out float ry))
                                {
                                    sink.PushClipRect(cx, cy, cw, ch, rx, ry);
                                    pushed = 1u;
                                }
                                else if (resourceResolver is not null &&
                                         clipObj is IPortableGeometryPathSource pathSrc &&
                                         pathSrc.TryGetPortableGeometryPath(out PortableGeometryPath path) &&
                                         resourceResolver.TryResolveGeometry(path, out ulong handle))
                                {
                                    sink.PushClipGeometry(handle);
                                    pushed = 1u;
                                }
                            }
                        }
                        _scopePopStack.Push(pushed);
                        openNativeScopes += pushed;
                        break;
                    }

                    case MilCmdPushOpacityMask:
                    {
                        uint pushed = 0u;
                        if (payload.Length >= 20)
                        {
                            float bx = ReadSingle(payload, 0);
                            float by = ReadSingle(payload, 4);
                            float bw = ReadSingle(payload, 8);
                            float bh = ReadSingle(payload, 12);
                            uint maskToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(16, 4));
                            object? maskObj = ResolveResource(resources, maskToken);
                            pushed = PushOpacityMaskBrush(maskObj, bx, by, bw, bh, sink, resourceResolver);
                        }
                        _scopePopStack.Push(pushed);
                        openNativeScopes += pushed;
                        break;
                    }

                    case MilCmdPushOpacity:
                    case MilCmdPushOpacityAnimate:
                    {
                        double op = payload.Length >= 8 ? ReadDouble(payload, 0) : 1.0;
                        if (command == MilCmdPushOpacityAnimate && payload.Length >= 12)
                        {
                            hasAnimated = true;
                            TryReadAnimatedDouble(resources, BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4)), ref op);
                        }

                        float fop = Math.Clamp(SanitizeFloat(op, 1f), 0f, 1f);
                        sink.PushOpacity(fop);
                        _scopePopStack.Push(1u);
                        openNativeScopes++;
                        break;
                    }

                    case MilCmdPushTransform:
                    {
                        uint pushed = 0u;
                        if (payload.Length >= 4)
                        {
                            uint txToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                            object? txObj = ResolveResource(resources, txToken);
                            if (txObj is not null)
                            {
                                PortableMatrix3x2 m = EvaluateTransformObject(txObj);
                                if (!m.IsIdentity)
                                {
                                    sink.PushTransform(
                                        SanitizeFloat(m.M11, 1f), SanitizeFloat(m.M12, 0f),
                                        SanitizeFloat(m.M21, 0f), SanitizeFloat(m.M22, 1f),
                                        SanitizeFloat(m.OffsetX, 0f), SanitizeFloat(m.OffsetY, 0f));
                                    pushed = 1u;
                                }
                            }
                        }
                        _scopePopStack.Push(pushed);
                        openNativeScopes += pushed;
                        break;
                    }

                    case MilCmdPushGuidelineSet:
                    case MilCmdPushGuidelineY1:
                    case MilCmdPushGuidelineY2:
                    case MilCmdPushEffect:
                        _scopePopStack.Push(0u);
                        break;

                    case MilCmdPop:
                        if (_scopePopStack.Count > scopeStackBase)
                        {
                            uint n = _scopePopStack.Pop();
                            if (n > 0u)
                            {
                                sink.Pop(n);
                                openNativeScopes = openNativeScopes >= n ? openNativeScopes - n : 0u;
                            }
                        }
                        break;

                    case MilCmdDrawVideo:
                    case MilCmdDrawVideoAnimate:
                    {
                        if (payload.Length < 36) break;
                        double vx = ReadDouble(payload, 0);
                        double vy = ReadDouble(payload, 8);
                        double vw = ReadDouble(payload, 16);
                        double vh = ReadDouble(payload, 24);
                        uint playerToken = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(32, 4));
                        if (command == MilCmdDrawVideoAnimate && payload.Length >= 40)
                        {
                            hasAnimated = true;
                            TryReadAnimatedRect(resources, BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(36, 4)), ref vx, ref vy, ref vw, ref vh);
                        }

                        object? playerObj = ResolveResource(resources, playerToken);
                        if (playerObj is IPortableMediaPlayerSource mediaSource &&
                            resourceResolver is not null &&
                            vw > 0 && vh > 0)
                        {
                            hasAnimated = true;
                            if (mediaSource.TryGetPortableMediaPlayerFrame(out PortableMediaPlayerFrame frame) &&
                                frame.NativeImage is not null &&
                                frame.PixelWidth > 0 && frame.PixelHeight > 0)
                            {
                                if (frame.NativeImage is byte[] rgbaBytes &&
                                    rgbaBytes.Length >= frame.PixelWidth * frame.PixelHeight * 4 &&
                                    resourceResolver.TryUploadDynamicRgba(playerObj, (uint)frame.PixelWidth, (uint)frame.PixelHeight, rgbaBytes, out ulong dynHandle))
                                {
                                    sink.DrawBitmap(
                                        dynHandle,
                                        0f, 0f, frame.PixelWidth, frame.PixelHeight,
                                        SanitizeFloat(vx, 0f), SanitizeFloat(vy, 0f),
                                        SanitizeFloat(vw, 0f), SanitizeFloat(vh, 0f),
                                        1f);
                                }
                                else if (resourceResolver.TryResolveBitmap(frame.NativeImage, out ulong imgHandle, out uint ibw, out uint ibh) &&
                                         ibw > 0u && ibh > 0u)
                                {
                                    sink.DrawBitmap(
                                        imgHandle,
                                        0f, 0f, ibw, ibh,
                                        SanitizeFloat(vx, 0f), SanitizeFloat(vy, 0f),
                                        SanitizeFloat(vw, 0f), SanitizeFloat(vh, 0f),
                                        1f);
                                }
                            }
                        }
                        break;
                    }
                }

                offset += recordSize;
            }
        }
        finally
        {
            while (_scopePopStack.Count > scopeStackBase)
            {
                _scopePopStack.Pop();
            }
            if (openNativeScopes > 0u)
            {
                sink.Pop(openNativeScopes);
            }
        }

        return hasAnimated;
    }

    private void RecordPortableDrawing(
        object drawing,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        int depth)
    {
        if (depth > 64)
        {
            return;
        }

        if (drawing is ILibreWpfDirectDrawingContent direct)
        {
            direct.RecordDrawCommands(sink, resourceResolver);
            return;
        }

        if (drawing is IPortableRenderDataSource rdSrc &&
            rdSrc.TryGetPortableRenderDataSnapshot(out PortableRenderDataSnapshot snapshot))
        {
            _ = RecordPortableRenderData(snapshot, sink, resourceResolver, depth + 1);
            return;
        }

        if (drawing is IPortableDrawingGroupStateSource groupStateSource &&
            groupStateSource.TryGetPortableDrawingGroupState(out PortableDrawingGroupState groupState))
        {
            uint pushed = 0;
            if (groupState.HasTransform && groupState.Transform is not null)
            {
                PortableMatrix3x2 m = EvaluateTransformObject(groupState.Transform);
                if (!m.IsIdentity)
                {
                    sink.PushTransform(
                        SanitizeFloat(m.M11, 1f), SanitizeFloat(m.M12, 0f),
                        SanitizeFloat(m.M21, 0f), SanitizeFloat(m.M22, 1f),
                        SanitizeFloat(m.OffsetX, 0f), SanitizeFloat(m.OffsetY, 0f));
                    pushed++;
                }
            }

            if (groupState.HasClipGeometry && groupState.ClipGeometry is not null)
            {
                if (TryExtractClipRect(groupState.ClipGeometry, out float cx, out float cy, out float cw, out float ch, out float rx, out float ry))
                {
                    sink.PushClipRect(cx, cy, cw, ch, rx, ry);
                    pushed++;
                }
                else if (resourceResolver is not null &&
                         groupState.ClipGeometry is IPortableGeometryPathSource clipPathSrc &&
                         clipPathSrc.TryGetPortableGeometryPath(out PortableGeometryPath clipPath) &&
                         resourceResolver.TryResolveGeometry(clipPath, out ulong clipGeomHandle))
                {
                    sink.PushClipGeometry(clipGeomHandle);
                    pushed++;
                }
            }

            if (groupState.HasOpacity)
            {
                float op = Math.Clamp(SanitizeFloat(groupState.Opacity, 1f), 0f, 1f);
                if (op < 1f)
                {
                    sink.PushOpacity(op);
                    pushed++;
                }
            }

            if (groupState.HasOpacityMask && groupState.OpacityMask is not null)
            {
                PortableRect gb = drawing is IPortableDrawingBoundsSource gbSrc &&
                                  gbSrc.TryGetPortableDrawingBounds(out PortableRect resolvedGb) &&
                                  !resolvedGb.IsEmpty
                    ? resolvedGb
                    : new PortableRect(0, 0, 1, 1);
                pushed += PushOpacityMaskBrush(
                    groupState.OpacityMask,
                    SanitizeFloat(gb.X, 0f),
                    SanitizeFloat(gb.Y, 0f),
                    SanitizeFloat(gb.Width, 1f),
                    SanitizeFloat(gb.Height, 1f),
                    sink,
                    resourceResolver);
            }

            if (drawing is IPortableDrawingGroupChildrenSource groupChildrenSource &&
                groupChildrenSource.TryGetPortableDrawingGroupChildCount(out int childCount) &&
                childCount > 0)
            {
                for (int i = 0; i < childCount; i++)
                {
                    if (groupChildrenSource.TryGetPortableDrawingGroupChild(i, out object child) && child is not null)
                    {
                        RecordPortableDrawing(child, sink, resourceResolver, depth + 1);
                    }
                }
            }
            else if (groupState.Children.Length > 0)
            {
                for (int i = 0; i < groupState.Children.Length; i++)
                {
                    object? child = groupState.Children[i];
                    if (child is not null)
                    {
                        RecordPortableDrawing(child, sink, resourceResolver, depth + 1);
                    }
                }
            }

            if (pushed > 0)
            {
                sink.Pop(pushed);
            }
            return;
        }

        if (drawing is IPortableGeometryDrawingStateSource geomDrawingSource &&
            geomDrawingSource.TryGetPortableGeometryDrawingState(out PortableGeometryDrawingState geomState) &&
            geomState.HasGeometry && geomState.Geometry is not null)
        {
            object? brushObj = geomState.HasBrush ? geomState.Brush : null;
            object? penObj = geomState.HasPen ? geomState.Pen : null;
            RecordGeometryWithPen(geomState.Geometry, brushObj, penObj, sink, resourceResolver, depth);
            return;
        }

        if (drawing is IPortableImageDrawingStateSource imageDrawingSource &&
            imageDrawingSource.TryGetPortableImageDrawingState(out PortableImageDrawingState imageState) &&
            imageState.HasImageSource && imageState.ImageSource is not null &&
            imageState.HasRect && !imageState.Rect.IsEmpty)
        {
            EmitImageSource(
                imageState.ImageSource,
                SanitizeFloat(imageState.Rect.X, 0f),
                SanitizeFloat(imageState.Rect.Y, 0f),
                SanitizeFloat(imageState.Rect.Width, 0f),
                SanitizeFloat(imageState.Rect.Height, 0f),
                1f, sink, resourceResolver, depth);
            return;
        }

        if (drawing is IPortableGlyphRunDrawingStateSource glyphDrawingSource &&
            glyphDrawingSource.TryGetPortableGlyphRunDrawingState(out PortableGlyphRunDrawingState glyphState) &&
            glyphState.HasGlyphRun && glyphState.GlyphRun is not null &&
            resourceResolver is not null)
        {
            uint fgRgba = LibreWpfColor.Black;
            if (glyphState.HasForegroundBrush && glyphState.ForegroundBrush is not null)
            {
                fgRgba = ExtractBrushSolidColor(glyphState.ForegroundBrush);
            }
            EmitGlyphRunObject(glyphState.GlyphRun, fgRgba, sink, resourceResolver);
        }
    }

    private void EmitRectWithResources(
        float x,
        float y,
        float w,
        float h,
        float rx,
        float ry,
        object? brushObj,
        object? penObj,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        int depth)
    {
        if (w <= 0f || h <= 0f)
        {
            return;
        }

        uint strokeRgba = 0u;
        float strokeWidth = 0f;
        LibreWpfLineCap cap = LibreWpfLineCap.Flat;
        uint join = 0u;
        float miter = 10f;
        float dashOffset = 0f;
        ReadOnlyMemory<double> dashes = default;
        if (penObj is not null)
        {
            ResolvePenFull(penObj, out strokeRgba, out strokeWidth, out cap, out join, out miter, out dashOffset, out dashes);
        }

        // Fast zero-allocation path for SolidColorBrush (95%+ of WPF rectangles).
        uint fillRgba;
        if (brushObj is null)
        {
            fillRgba = 0u;
        }
        else if (brushObj is IPortableSolidColorBrushSource solidSrc &&
                 solidSrc.TryGetPortableSolidColor(out PortableColor solidColor, out double solidOpacity))
        {
            fillRgba = LibreWpfColor.FromPortableColor(solidColor, solidOpacity);
        }
        else if (brushObj is IPortableTileBrushSource tileSrc && tileSrc.TryGetPortableTileBrush(out PortableTileBrush tileBrush))
        {
            sink.PushClipRect(x, y, w, h, rx, ry);
            EmitTileBrushInRect(tileBrush, x, y, w, h, sink, resourceResolver, depth);
            sink.Pop(1u);

            if (strokeRgba != 0u && strokeWidth > 0f)
            {
                EmitRectStrokeOnly(x, y, w, h, rx, ry, strokeRgba, strokeWidth, cap, join, miter, dashOffset, dashes, sink);
            }
            return;
        }
        else
        {
            PortableBrush? fillBrush = TryResolvePortableBrush(brushObj);
            if (fillBrush is not null && fillBrush.Kind == PortableBrushKind.LinearGradient && fillBrush.GradientStops.Length > 0)
            {
                EmitLinearGradientRect(x, y, w, h, rx, ry, fillBrush, sink);
                if (strokeRgba != 0u && strokeWidth > 0f)
                {
                    EmitRectStrokeOnly(x, y, w, h, rx, ry, strokeRgba, strokeWidth, cap, join, miter, dashOffset, dashes, sink);
                }
                return;
            }

            if (fillBrush is not null && fillBrush.Kind == PortableBrushKind.RadialGradient && fillBrush.GradientStops.Length > 0)
            {
                EmitRadialGradientRect(x, y, w, h, rx, ry, fillBrush, sink);
                if (strokeRgba != 0u && strokeWidth > 0f)
                {
                    EmitRectStrokeOnly(x, y, w, h, rx, ry, strokeRgba, strokeWidth, cap, join, miter, dashOffset, dashes, sink);
                }
                return;
            }

            fillRgba = fillBrush is null ? 0u : ExtractSolidColorOrFallback(fillBrush);
        }

        if (fillRgba == 0u && (strokeRgba == 0u || strokeWidth <= 0f))
        {
            return;
        }

        bool hasExtStroke = strokeRgba != 0u && strokeWidth > 0f &&
                            (!dashes.IsEmpty || (join != 0u && rx <= 0f && ry <= 0f));
        if (hasExtStroke)
        {
            float[]? rented = null;
            Span<float> dashBuf = dashes.Length <= 16
                ? stackalloc float[dashes.Length]
                : (rented = ArrayPool<float>.Shared.Rent(dashes.Length)).AsSpan(0, dashes.Length);
            try
            {
                ReadOnlySpan<double> dSpan = dashes.Span;
                for (int i = 0; i < dSpan.Length; i++)
                {
                    dashBuf[i] = (float)dSpan[i];
                }

                float r = MathF.Max(rx, ry);
                sink.DrawRoundedRectExt(x, y, w, h, r, r, r, r, fillRgba, strokeRgba, strokeWidth, cap, join, miter, dashOffset, dashBuf);
            }
            finally
            {
                if (rented is not null) ArrayPool<float>.Shared.Return(rented);
            }
        }
        else
        {
            sink.DrawRectangle(x, y, w, h, fillRgba, strokeRgba, strokeWidth, rx, ry);
        }
    }

    private static void EmitRectStrokeOnly(
        float x, float y, float w, float h, float rx, float ry,
        uint strokeRgba, float strokeWidth,
        LibreWpfLineCap cap, uint join, float miter, float dashOffset, ReadOnlyMemory<double> dashes,
        ILibreWpfDrawingSink sink)
    {
        if (!dashes.IsEmpty || (join != 0u && rx <= 0f && ry <= 0f))
        {
            float[]? rented = null;
            Span<float> dashBuf = dashes.Length <= 16
                ? stackalloc float[dashes.Length]
                : (rented = ArrayPool<float>.Shared.Rent(dashes.Length)).AsSpan(0, dashes.Length);
            try
            {
                ReadOnlySpan<double> dSpan = dashes.Span;
                for (int i = 0; i < dSpan.Length; i++) dashBuf[i] = (float)dSpan[i];
                float r = MathF.Max(rx, ry);
                sink.DrawRoundedRectExt(x, y, w, h, r, r, r, r, 0u, strokeRgba, strokeWidth, cap, join, miter, dashOffset, dashBuf);
            }
            finally
            {
                if (rented is not null) ArrayPool<float>.Shared.Return(rented);
            }
        }
        else
        {
            sink.DrawRectangle(x, y, w, h, 0u, strokeRgba, strokeWidth, rx, ry);
        }
    }

    private void RecordGeometryWithPen(
        object geometry,
        object? brushObj,
        object? penObj,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        int depth)
    {
        uint strokeRgba = 0u;
        float strokeWidth = 0f;
        LibreWpfLineCap strokeCap = LibreWpfLineCap.Flat;
        uint strokeJoin = 0u;
        float miterLimit = 10f;
        float dashOffset = 0f;
        ReadOnlyMemory<double> dashes = default;
        if (penObj is not null)
        {
            ResolvePenFull(penObj, out strokeRgba, out strokeWidth, out strokeCap, out strokeJoin, out miterLimit, out dashOffset, out dashes);
        }

        if (geometry is IPortablePrimitiveGeometrySource primSource &&
            primSource.TryGetPortablePrimitiveGeometry(out PortablePrimitiveGeometry prim))
        {
            bool pushedTransform = false;
            if (!prim.Transform.IsIdentity)
            {
                sink.PushTransform(
                    SanitizeFloat(prim.Transform.M11, 1f), SanitizeFloat(prim.Transform.M12, 0f),
                    SanitizeFloat(prim.Transform.M21, 0f), SanitizeFloat(prim.Transform.M22, 1f),
                    SanitizeFloat(prim.Transform.OffsetX, 0f), SanitizeFloat(prim.Transform.OffsetY, 0f));
                pushedTransform = true;
            }

            switch (prim.Kind)
            {
                case PortablePrimitiveGeometryKind.Rectangle:
                    EmitRectWithResources(
                        SanitizeFloat(prim.Rect.X, 0f),
                        SanitizeFloat(prim.Rect.Y, 0f),
                        SanitizeFloat(prim.Rect.Width, 0f),
                        SanitizeFloat(prim.Rect.Height, 0f),
                        SanitizeFloat(prim.RadiusX, 0f),
                        SanitizeFloat(prim.RadiusY, 0f),
                        brushObj,
                        penObj,
                        sink,
                        resourceResolver,
                        depth);
                    break;

                case PortablePrimitiveGeometryKind.Ellipse:
                {
                    uint fillRgba = ExtractBrushSolidColor(brushObj);
                    if (fillRgba != 0u || (strokeRgba != 0u && strokeWidth > 0f))
                    {
                        sink.DrawEllipse(
                            SanitizeFloat(prim.Point1.X, 0f),
                            SanitizeFloat(prim.Point1.Y, 0f),
                            SanitizeFloat(prim.RadiusX, 0f),
                            SanitizeFloat(prim.RadiusY, 0f),
                            fillRgba,
                            strokeRgba,
                            strokeWidth);
                    }
                    break;
                }

                case PortablePrimitiveGeometryKind.Line:
                    if (strokeRgba != 0u && strokeWidth > 0f)
                    {
                        sink.DrawLine(
                            SanitizeFloat(prim.Point1.X, 0f),
                            SanitizeFloat(prim.Point1.Y, 0f),
                            SanitizeFloat(prim.Point2.X, 0f),
                            SanitizeFloat(prim.Point2.Y, 0f),
                            strokeRgba,
                            strokeWidth,
                            strokeCap);
                    }
                    break;
            }

            if (pushedTransform)
            {
                sink.Pop(1u);
            }
            return;
        }

        if (geometry is IPortableGeometryPathSource pathSource &&
            pathSource.TryGetPortableGeometryPath(out PortableGeometryPath path))
        {
            // Zero-handle inline OP_DRAW_POLYLINE fast path for single-figure stroked polylines (sparklines/charts).
            if (brushObj is null &&
                strokeRgba != 0u && strokeWidth > 0f &&
                dashes.IsEmpty &&
                TryEmitInlinePolyline(path, strokeRgba, strokeWidth, strokeCap, strokeJoin, miterLimit, sink))
            {
                return;
            }

            if (resourceResolver is null || !resourceResolver.TryResolveGeometry(path, out ulong geomHandle))
            {
                return;
            }

            PortableRect bounds = path.Bounds;
            bool drewGradient = false;
            uint fillRgba = 0u;
            if (brushObj is IPortableSolidColorBrushSource solidSrc &&
                solidSrc.TryGetPortableSolidColor(out PortableColor solidColor, out double solidOpacity))
            {
                fillRgba = LibreWpfColor.FromPortableColor(solidColor, solidOpacity);
            }
            else if (brushObj is IPortableTileBrushSource geomTileSrc &&
                     geomTileSrc.TryGetPortableTileBrush(out PortableTileBrush geomTileBrush))
            {
                float bx = bounds.IsEmpty ? 0f : SanitizeFloat(bounds.X, 0f);
                float by = bounds.IsEmpty ? 0f : SanitizeFloat(bounds.Y, 0f);
                float bw = bounds.IsEmpty ? 0f : SanitizeFloat(bounds.Width, 0f);
                float bh = bounds.IsEmpty ? 0f : SanitizeFloat(bounds.Height, 0f);
                if (bw > 0f && bh > 0f)
                {
                    sink.PushClipGeometry(geomHandle);
                    EmitTileBrushInRect(geomTileBrush, bx, by, bw, bh, sink, resourceResolver, depth);
                    sink.Pop(1u);
                    drewGradient = true;
                }
            }
            else if (brushObj is not null)
            {
                PortableBrush? fillBrush = TryResolvePortableBrush(brushObj);
                if (fillBrush is not null && fillBrush.Kind == PortableBrushKind.LinearGradient && fillBrush.GradientStops.Length > 0)
                {
                    EmitLinearGradientGeometry(geomHandle, bounds, fillBrush, sink);
                    drewGradient = true;
                }
                else if (fillBrush is not null && fillBrush.Kind == PortableBrushKind.RadialGradient && fillBrush.GradientStops.Length > 0)
                {
                    EmitRadialGradientGeometry(geomHandle, bounds, fillBrush, sink);
                    drewGradient = true;
                }
                else if (fillBrush is not null)
                {
                    fillRgba = ExtractSolidColorOrFallback(fillBrush);
                }
            }

            if (drewGradient) fillRgba = 0u;
            bool hasExtStroke = strokeRgba != 0u && strokeWidth > 0f &&
                                (!dashes.IsEmpty || strokeCap != LibreWpfLineCap.Flat || strokeJoin != 0u);
            if (hasExtStroke)
            {
                if (fillRgba != 0u)
                {
                    sink.DrawGeometry(geomHandle, fillRgba, 0u, 0f);
                }

                float[]? rented = null;
                Span<float> dashBuf = dashes.Length <= 16
                    ? stackalloc float[dashes.Length]
                    : (rented = ArrayPool<float>.Shared.Rent(dashes.Length)).AsSpan(0, dashes.Length);
                try
                {
                    ReadOnlySpan<double> dSpan = dashes.Span;
                    for (int i = 0; i < dSpan.Length; i++) dashBuf[i] = (float)dSpan[i];
                    sink.DrawStrokeGeometryExt(geomHandle, strokeRgba, strokeWidth, strokeCap, strokeJoin, miterLimit, dashOffset, dashBuf);
                }
                finally
                {
                    if (rented is not null) ArrayPool<float>.Shared.Return(rented);
                }
            }
            else if (fillRgba != 0u || (strokeRgba != 0u && strokeWidth > 0f))
            {
                sink.DrawGeometry(geomHandle, fillRgba, strokeRgba, strokeWidth);
            }
        }
    }

    private static bool TryEmitInlinePolyline(
        PortableGeometryPath path,
        uint strokeRgba,
        float strokeWidth,
        LibreWpfLineCap cap,
        uint join,
        float miterLimit,
        ILibreWpfDrawingSink sink)
    {
        if (path.Kind != PortableGeometryPathKind.Path || path.Figures.Length != 1)
        {
            return false;
        }

        PortablePathFigure fig = path.Figures[0];
        PortablePathSegment[] segs = fig.Segments;
        if (segs.Length < 1)
        {
            return false;
        }

        for (int i = 0; i < segs.Length; i++)
        {
            if (segs[i].Kind != PortablePathSegmentKind.Line || !segs[i].IsStroked)
            {
                return false;
            }
        }

        int pointCount = segs.Length + 1;
        int floatCount = pointCount * 2;
        float[]? rented = null;
        Span<float> xy = floatCount <= 256
            ? stackalloc float[floatCount]
            : (rented = ArrayPool<float>.Shared.Rent(floatCount)).AsSpan(0, floatCount);
        try
        {
            PortableMatrix3x2 tx = path.Transform;
            bool hasTx = !tx.IsIdentity;
            WriteTransformedPoint(xy, 0, fig.StartPoint, in tx, hasTx);
            for (int i = 0; i < segs.Length; i++)
            {
                WriteTransformedPoint(xy, (i + 1) * 2, segs[i].Point1, in tx, hasTx);
            }

            sink.DrawPolyline(xy, strokeRgba, strokeWidth, cap, join, fig.IsClosed);
            return true;
        }
        finally
        {
            if (rented is not null) ArrayPool<float>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteTransformedPoint(
        Span<float> xy,
        int index,
        PortablePoint pt,
        in PortableMatrix3x2 tx,
        bool hasTx)
    {
        if (hasTx)
        {
            xy[index] = SanitizeFloat(pt.X * tx.M11 + pt.Y * tx.M21 + tx.OffsetX, 0f);
            xy[index + 1] = SanitizeFloat(pt.X * tx.M12 + pt.Y * tx.M22 + tx.OffsetY, 0f);
        }
        else
        {
            xy[index] = SanitizeFloat(pt.X, 0f);
            xy[index + 1] = SanitizeFloat(pt.Y, 0f);
        }
    }

    private void EmitTileBrushInRect(
        PortableTileBrush tileBrush,
        float x,
        float y,
        float w,
        float h,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        int depth)
    {
        if (w <= 0f || h <= 0f || tileBrush.Content is null)
        {
            return;
        }

        float opacity = Math.Clamp(SanitizeFloat(tileBrush.Opacity, 1f), 0f, 1f);
        if (opacity <= 0f)
        {
            return;
        }

        uint pushed = 0u;
        if (tileBrush.HasTransform && !tileBrush.Transform.IsIdentity)
        {
            PortableMatrix3x2 tm = tileBrush.Transform;
            sink.PushTransform(
                SanitizeFloat(tm.M11, 1f), SanitizeFloat(tm.M12, 0f),
                SanitizeFloat(tm.M21, 0f), SanitizeFloat(tm.M22, 1f),
                SanitizeFloat(tm.OffsetX, 0f), SanitizeFloat(tm.OffsetY, 0f));
            pushed++;
        }

        if (tileBrush.HasRelativeTransform && !tileBrush.RelativeTransform.IsIdentity)
        {
            PortableMatrix3x2 rm = ComposeRelativeToBoundsMatrix(tileBrush.RelativeTransform, x, y, w, h);
            if (!rm.IsIdentity)
            {
                sink.PushTransform(
                    SanitizeFloat(rm.M11, 1f), SanitizeFloat(rm.M12, 0f),
                    SanitizeFloat(rm.M21, 0f), SanitizeFloat(rm.M22, 1f),
                    SanitizeFloat(rm.OffsetX, 0f), SanitizeFloat(rm.OffsetY, 0f));
                pushed++;
            }
        }

        float vpX = x;
        float vpY = y;
        float vpW = w;
        float vpH = h;
        if (!tileBrush.Viewport.IsEmpty && tileBrush.Viewport.Width > 0 && tileBrush.Viewport.Height > 0)
        {
            if (tileBrush.ViewportUnits == PortableBrushMappingMode.RelativeToBoundingBox)
            {
                vpX = x + SanitizeFloat(tileBrush.Viewport.X, 0f) * w;
                vpY = y + SanitizeFloat(tileBrush.Viewport.Y, 0f) * h;
                vpW = SanitizeFloat(tileBrush.Viewport.Width, 1f) * w;
                vpH = SanitizeFloat(tileBrush.Viewport.Height, 1f) * h;
            }
            else
            {
                vpX = SanitizeFloat(tileBrush.Viewport.X, x);
                vpY = SanitizeFloat(tileBrush.Viewport.Y, y);
                vpW = SanitizeFloat(tileBrush.Viewport.Width, w);
                vpH = SanitizeFloat(tileBrush.Viewport.Height, h);
            }
        }

        if (vpW > 0f && vpH > 0f)
        {
            if (tileBrush.TileMode == PortableTileMode.None)
            {
                EmitSingleTileBrush(tileBrush, vpX, vpY, vpW, vpH, opacity, sink, resourceResolver, depth);
            }
            else
            {
                int minCol = (int)Math.Floor((x - vpX) / vpW);
                int maxCol = (int)Math.Ceiling((x + w - vpX) / vpW) - 1;
                int minRow = (int)Math.Floor((y - vpY) / vpH);
                int maxRow = (int)Math.Ceiling((y + h - vpY) / vpH) - 1;
                long totalTiles = (long)Math.Max(0, maxCol - minCol + 1) * Math.Max(0, maxRow - minRow + 1);
                int maxAllowedTiles = tileBrush.Kind == PortableTileBrushKind.Visual ? 512 : 12000;

                sink.PushClipRect(x, y, w, h);
                if (totalTiles > 0 && totalTiles <= maxAllowedTiles)
                {
                    for (int row = minRow; row <= maxRow; row++)
                    {
                        float ty = vpY + row * vpH;
                        bool flipY = (tileBrush.TileMode == PortableTileMode.FlipY || tileBrush.TileMode == PortableTileMode.FlipXY) &&
                                     ((row & 1) != 0);
                        for (int col = minCol; col <= maxCol; col++)
                        {
                            float tx = vpX + col * vpW;
                            bool flipX = (tileBrush.TileMode == PortableTileMode.FlipX || tileBrush.TileMode == PortableTileMode.FlipXY) &&
                                         ((col & 1) != 0);
                            if (flipX || flipY)
                            {
                                float sx = flipX ? -1f : 1f;
                                float sy = flipY ? -1f : 1f;
                                float ox = flipX ? (2f * tx + vpW) : 0f;
                                float oy = flipY ? (2f * ty + vpH) : 0f;
                                sink.PushTransform(sx, 0f, 0f, sy, ox, oy);
                                EmitSingleTileBrush(tileBrush, tx, ty, vpW, vpH, opacity, sink, resourceResolver, depth);
                                sink.Pop(1u);
                            }
                            else
                            {
                                EmitSingleTileBrush(tileBrush, tx, ty, vpW, vpH, opacity, sink, resourceResolver, depth);
                            }
                        }
                    }
                }
                else
                {
                    EmitSingleTileBrush(tileBrush, vpX, vpY, vpW, vpH, opacity, sink, resourceResolver, depth);
                }
                sink.Pop(1u);
            }
        }

        if (pushed > 0u)
        {
            sink.Pop(pushed);
        }
    }

    private void EmitSingleTileBrush(
        PortableTileBrush tileBrush,
        float vpX,
        float vpY,
        float vpW,
        float vpH,
        float opacity,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        int depth)
    {
        object? content = tileBrush.Content;
        if (content is null)
        {
            return;
        }

        if (tileBrush.Kind == PortableTileBrushKind.Image)
        {
            if (content is IPortableDrawingImageSource drawingImageSrc &&
                drawingImageSrc.TryGetPortableDrawingImage(out object? innerDrawing) &&
                innerDrawing is not null)
            {
                EmitDrawingWithStretch(innerDrawing, vpX, vpY, vpW, vpH, opacity, tileBrush.Stretch, tileBrush.AlignmentX, tileBrush.AlignmentY, sink, resourceResolver, depth);
            }
            else if (resourceResolver is not null &&
                     resourceResolver.TryResolveBitmap(content, out ulong bitmapHandle, out uint bw, out uint bh) &&
                     bw > 0u && bh > 0u)
            {
                float srcX = 0f, srcY = 0f, srcW = bw, srcH = bh;
                if (!tileBrush.Viewbox.IsEmpty && tileBrush.Viewbox.Width > 0 && tileBrush.Viewbox.Height > 0)
                {
                    if (tileBrush.ViewboxUnits == PortableBrushMappingMode.RelativeToBoundingBox)
                    {
                        srcX = SanitizeFloat(tileBrush.Viewbox.X, 0f) * bw;
                        srcY = SanitizeFloat(tileBrush.Viewbox.Y, 0f) * bh;
                        srcW = SanitizeFloat(tileBrush.Viewbox.Width, 1f) * bw;
                        srcH = SanitizeFloat(tileBrush.Viewbox.Height, 1f) * bh;
                    }
                    else
                    {
                        srcX = SanitizeFloat(tileBrush.Viewbox.X, 0f);
                        srcY = SanitizeFloat(tileBrush.Viewbox.Y, 0f);
                        srcW = SanitizeFloat(tileBrush.Viewbox.Width, bw);
                        srcH = SanitizeFloat(tileBrush.Viewbox.Height, bh);
                    }
                    srcX = Math.Clamp(srcX, 0f, bw);
                    srcY = Math.Clamp(srcY, 0f, bh);
                    srcW = Math.Clamp(srcW, 0.001f, Math.Max(0.001f, bw - srcX));
                    srcH = Math.Clamp(srcH, 0.001f, Math.Max(0.001f, bh - srcY));
                }

                ComputeStretchedRect(
                    srcW, srcH, vpX, vpY, vpW, vpH,
                    tileBrush.Stretch, tileBrush.AlignmentX, tileBrush.AlignmentY,
                    out float dstX, out float dstY, out float dstW, out float dstH);
                sink.DrawBitmap(bitmapHandle, srcX, srcY, srcW, srcH, dstX, dstY, dstW, dstH, opacity);
            }
        }
        else if (tileBrush.Kind == PortableTileBrushKind.Drawing)
        {
            EmitDrawingWithStretch(content, vpX, vpY, vpW, vpH, opacity, tileBrush.Stretch, tileBrush.AlignmentX, tileBrush.AlignmentY, sink, resourceResolver, depth);
        }
        else if (tileBrush.Kind == PortableTileBrushKind.Visual)
        {
            _recordedVisualBrush = true;
            EmitVisualBrushTile(tileBrush, vpX, vpY, vpW, vpH, opacity, sink, resourceResolver, depth);
        }
    }

    private void EmitViewport3DVisual(
        object visual,
        IPortableViewport3DSceneSource sceneSource,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver)
    {
        if (resourceResolver is null || !sceneSource.TryGetPortableViewport3DScene(out PortableViewport3DScene scene))
        {
            return;
        }

        PortableRect vp = scene.Viewport;
        if (vp.IsEmpty || !double.IsFinite(vp.Width) || !double.IsFinite(vp.Height) || vp.Width <= 0.5 || vp.Height <= 0.5)
        {
            return;
        }

        // Cap rasterized resolution smoothly so complex 3D scenes stay interactive at 60 FPS even on WASM.
        int pw = Math.Clamp((int)Math.Ceiling(vp.Width), 1, 960);
        int ph = Math.Clamp((int)Math.Ceiling(vp.Height), 1, 960);
        if (vp.Width > 960.0 || vp.Height > 960.0)
        {
            double s = Math.Min(960.0 / vp.Width, 960.0 / vp.Height);
            pw = Math.Max(1, (int)Math.Round(vp.Width * s));
            ph = Math.Max(1, (int)Math.Round(vp.Height * s));
        }

        _viewport3DRasterizer ??= new PortableViewport3DRasterizer();
        ReadOnlySpan<byte> rgba = _viewport3DRasterizer.Render(scene, pw, ph, resourceResolver);
        if (rgba.Length >= pw * ph * 4 &&
            resourceResolver.TryUploadDynamicRgba(visual, (uint)pw, (uint)ph, rgba, out ulong bitmapHandle))
        {
            sink.DrawBitmap(
                bitmapHandle,
                0f, 0f, pw, ph,
                SanitizeFloat(vp.X, 0f), SanitizeFloat(vp.Y, 0f),
                SanitizeFloat(vp.Width, 0f), SanitizeFloat(vp.Height, 0f),
                1f);
        }
    }

    private void EmitVisualBrushTile(
        PortableTileBrush tileBrush,
        float vpX,
        float vpY,
        float vpW,
        float vpH,
        float opacity,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        int depth)
    {
        object? targetVisual = tileBrush.Content;
        if (targetVisual is null || depth > 24 || vpW <= 0f || vpH <= 0f)
        {
            return;
        }

        if (!_visualBrushCycleGuard.Add(targetVisual))
        {
            return;
        }

        try
        {
            float bx = 0f, by = 0f, bw = 0f, bh = 0f;
            if (targetVisual is IPortableVisualFastStateSource fs && fs.TryGetPortableVisualFastState(out PortableVisualFastState fastState))
            {
                ResolveBoundsFast(targetVisual, in fastState, out bx, out by, out bw, out bh);
            }
            else
            {
                PortableVisualLayoutState? ls = null;
                if (targetVisual is IPortableVisualLayoutStateSource lss && lss.TryGetPortableVisualLayoutState(out PortableVisualLayoutState rls))
                {
                    ls = rls;
                }
                ResolveBounds(targetVisual, ls, out bx, out by, out bw, out bh);
            }

            if (bw <= 1e-3f || bh <= 1e-3f)
            {
                bw = vpW;
                bh = vpH;
                bx = 0f;
                by = 0f;
            }

            float srcX = bx, srcY = by, srcW = bw, srcH = bh;
            if (!tileBrush.Viewbox.IsEmpty && tileBrush.Viewbox.Width > 0 && tileBrush.Viewbox.Height > 0)
            {
                if (tileBrush.ViewboxUnits == PortableBrushMappingMode.RelativeToBoundingBox)
                {
                    srcX = bx + SanitizeFloat(tileBrush.Viewbox.X, 0f) * bw;
                    srcY = by + SanitizeFloat(tileBrush.Viewbox.Y, 0f) * bh;
                    srcW = SanitizeFloat(tileBrush.Viewbox.Width, 1f) * bw;
                    srcH = SanitizeFloat(tileBrush.Viewbox.Height, 1f) * bh;
                }
                else
                {
                    srcX = SanitizeFloat(tileBrush.Viewbox.X, bx);
                    srcY = SanitizeFloat(tileBrush.Viewbox.Y, by);
                    srcW = SanitizeFloat(tileBrush.Viewbox.Width, bw);
                    srcH = SanitizeFloat(tileBrush.Viewbox.Height, bh);
                }
            }

            if (srcW <= 1e-4f || srcH <= 1e-4f)
            {
                return;
            }

            ComputeStretchedRect(
                srcW, srcH, vpX, vpY, vpW, vpH,
                tileBrush.Stretch, tileBrush.AlignmentX, tileBrush.AlignmentY,
                out float dstX, out float dstY, out float dstW, out float dstH);

            float sx = dstW / srcW;
            float sy = dstH / srcH;
            float tx = dstX - srcX * sx;
            float ty = dstY - srcY * sy;

            uint pushed = 0u;
            sink.PushClipRect(vpX, vpY, vpW, vpH);
            pushed++;

            sink.PushTransform(sx, 0f, 0f, sy, tx, ty);
            pushed++;

            if (opacity < 1f)
            {
                sink.PushOpacity(opacity);
                pushed++;
            }

            EmitVisualSubtreeInline(targetVisual, sink, resourceResolver, depth + 1, isRoot: true);

            sink.Pop(pushed);
        }
        finally
        {
            _visualBrushCycleGuard.Remove(targetVisual);
        }
    }

    private void EmitVisualSubtreeInline(
        object visual,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        int depth,
        bool isRoot)
    {
        if (depth > 48 || visual is null)
        {
            return;
        }

        uint pushed = 0u;
        if (visual is IPortableVisualFastStateSource fs && fs.TryGetPortableVisualFastState(out PortableVisualFastState fastState))
        {
            if (fastState.Visibility != PortableVisualVisibility.Visible)
            {
                return;
            }

            if (!isRoot)
            {
                PortableMatrix3x2 m = fastState.Transform is not null
                    ? EvaluateTransformObject(fastState.Transform)
                    : PortableMatrix3x2.Identity;
                if (fastState.Offset.X != 0.0 || fastState.Offset.Y != 0.0)
                {
                    m = new PortableMatrix3x2(m.M11, m.M12, m.M21, m.M22, m.OffsetX + fastState.Offset.X, m.OffsetY + fastState.Offset.Y);
                }
                if (!m.IsIdentity)
                {
                    sink.PushTransform(
                        SanitizeFloat(m.M11, 1f), SanitizeFloat(m.M12, 0f),
                        SanitizeFloat(m.M21, 0f), SanitizeFloat(m.M22, 1f),
                        SanitizeFloat(m.OffsetX, 0f), SanitizeFloat(m.OffsetY, 0f));
                    pushed++;
                }
            }

            float op = Math.Clamp(SanitizeFloat(fastState.Opacity, 1f), 0f, 1f);
            if (op <= 0f)
            {
                if (pushed > 0u) sink.Pop(pushed);
                return;
            }
            if (op < 1f)
            {
                sink.PushOpacity(op);
                pushed++;
            }

            if (fastState.Clip is not null && TryExtractClipRect(fastState.Clip, out float cx, out float cy, out float cw, out float ch, out float crx, out float cry))
            {
                sink.PushClipRect(cx, cy, cw, ch, crx, cry);
                pushed++;
            }
            else if (fastState.HasLayoutClipRect && !fastState.LayoutClipRect.IsEmpty)
            {
                sink.PushClipRect(
                    SanitizeFloat(fastState.LayoutClipRect.X, 0f),
                    SanitizeFloat(fastState.LayoutClipRect.Y, 0f),
                    SanitizeFloat(fastState.LayoutClipRect.Width, 0f),
                    SanitizeFloat(fastState.LayoutClipRect.Height, 0f));
                pushed++;
            }
            else if (fastState.ClipToBounds && fastState.HasRenderSize)
            {
                sink.PushClipRect(0f, 0f, SanitizeFloat(fastState.RenderSize.Width, 0f), SanitizeFloat(fastState.RenderSize.Height, 0f));
                pushed++;
            }
        }
        else if (visual is IPortableVisualStateSource ss && ss.TryGetPortableVisualState(out PortableVisualState state))
        {
            if (state.HasVisibility && state.Visibility != PortableVisualVisibility.Visible)
            {
                return;
            }

            if (!isRoot)
            {
                PortableMatrix3x2 m = state.HasTransform && state.Transform is not null
                    ? EvaluateTransformObject(state.Transform)
                    : PortableMatrix3x2.Identity;
                if (state.HasOffset && (state.Offset.X != 0.0 || state.Offset.Y != 0.0))
                {
                    m = new PortableMatrix3x2(m.M11, m.M12, m.M21, m.M22, m.OffsetX + state.Offset.X, m.OffsetY + state.Offset.Y);
                }
                if (!m.IsIdentity)
                {
                    sink.PushTransform(
                        SanitizeFloat(m.M11, 1f), SanitizeFloat(m.M12, 0f),
                        SanitizeFloat(m.M21, 0f), SanitizeFloat(m.M22, 1f),
                        SanitizeFloat(m.OffsetX, 0f), SanitizeFloat(m.OffsetY, 0f));
                    pushed++;
                }
            }

            if (state.HasOpacity)
            {
                float op = Math.Clamp(SanitizeFloat(state.Opacity, 1f), 0f, 1f);
                if (op <= 0f)
                {
                    if (pushed > 0u) sink.Pop(pushed);
                    return;
                }
                if (op < 1f)
                {
                    sink.PushOpacity(op);
                    pushed++;
                }
            }
        }

        if (visual is IPortableViewport3DSceneSource vp3dSource)
        {
            EmitViewport3DVisual(visual, vp3dSource, sink, resourceResolver);
        }
        if (visual is ILibreWpfDirectDrawingContent direct)
        {
            direct.RecordDrawCommands(sink, resourceResolver);
        }

        object? contentObj = null;
        bool hasContent = visual is IPortableDrawingContentSource contentSrc &&
                          contentSrc.TryGetPortableDrawingContent(out contentObj);
        if (!hasContent && visual is IPortableRenderDataSource)
        {
            contentObj = visual;
            hasContent = true;
        }
        if (contentObj is IPortableRenderDataSource rdSrc &&
            rdSrc.TryGetPortableRenderDataSnapshot(out PortableRenderDataSnapshot snap) &&
            snap is not null)
        {
            _ = RecordPortableRenderData(snap, sink, resourceResolver, depth + 1);
        }
        else if (hasContent && contentObj is not null)
        {
            RecordPortableDrawing(contentObj, sink, resourceResolver, depth + 1);
        }

        if (visual is IPortableVisualChildrenSource childrenSrc &&
            childrenSrc.TryGetPortableVisualChildCount(out int count) &&
            count > 0)
        {
            for (int i = 0; i < count; i++)
            {
                if (childrenSrc.TryGetPortableVisualChild(i, out object? child) && child is not null)
                {
                    EmitVisualSubtreeInline(child, sink, resourceResolver, depth + 1, isRoot: false);
                }
            }
        }

        if (pushed > 0u)
        {
            sink.Pop(pushed);
        }
    }

    private void EmitDrawingWithStretch(
        object innerDrawing,
        float vpX,
        float vpY,
        float vpW,
        float vpH,
        float opacity,
        PortableStretch stretch,
        PortableAlignmentX alignX,
        PortableAlignmentY alignY,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        int depth)
    {
        if (vpW <= 0f || vpH <= 0f) return;
        uint pushed = 0u;
        if (innerDrawing is IPortableDrawingBoundsSource boundsSrc &&
            boundsSrc.TryGetPortableDrawingBounds(out PortableRect srcBounds) &&
            !srcBounds.IsEmpty && srcBounds.Width > 1e-4 && srcBounds.Height > 1e-4)
        {
            ComputeStretchedRect(
                (float)srcBounds.Width, (float)srcBounds.Height,
                vpX, vpY, vpW, vpH, stretch, alignX, alignY,
                out float dstX, out float dstY, out float dstW, out float dstH);
            float sx = dstW / (float)srcBounds.Width;
            float sy = dstH / (float)srcBounds.Height;
            float tx = dstX - (float)srcBounds.X * sx;
            float ty = dstY - (float)srcBounds.Y * sy;
            sink.PushTransform(sx, 0f, 0f, sy, tx, ty);
            pushed++;
        }
        else if (vpX != 0f || vpY != 0f)
        {
            sink.PushTransform(1f, 0f, 0f, 1f, vpX, vpY);
            pushed++;
        }

        if (opacity < 1f)
        {
            sink.PushOpacity(opacity);
            pushed++;
        }

        RecordPortableDrawing(innerDrawing, sink, resourceResolver, depth + 1);

        if (pushed > 0u)
        {
            sink.Pop(pushed);
        }
    }

    private static void ComputeStretchedRect(
        float srcW,
        float srcH,
        float vpX,
        float vpY,
        float vpW,
        float vpH,
        PortableStretch stretch,
        PortableAlignmentX alignX,
        PortableAlignmentY alignY,
        out float dstX,
        out float dstY,
        out float dstW,
        out float dstH)
    {
        if (srcW <= 0f || srcH <= 0f || stretch == PortableStretch.Fill)
        {
            dstX = vpX;
            dstY = vpY;
            dstW = vpW;
            dstH = vpH;
            return;
        }

        float scaleX;
        float scaleY;
        switch (stretch)
        {
            case PortableStretch.None:
                scaleX = 1f;
                scaleY = 1f;
                break;
            case PortableStretch.Uniform:
                scaleX = scaleY = MathF.Min(vpW / srcW, vpH / srcH);
                break;
            case PortableStretch.UniformToFill:
                scaleX = scaleY = MathF.Max(vpW / srcW, vpH / srcH);
                break;
            default:
                scaleX = vpW / srcW;
                scaleY = vpH / srcH;
                break;
        }

        dstW = srcW * scaleX;
        dstH = srcH * scaleY;
        dstX = alignX switch
        {
            PortableAlignmentX.Left => vpX,
            PortableAlignmentX.Right => vpX + (vpW - dstW),
            _ => vpX + (vpW - dstW) * 0.5f,
        };
        dstY = alignY switch
        {
            PortableAlignmentY.Top => vpY,
            PortableAlignmentY.Bottom => vpY + (vpH - dstH),
            _ => vpY + (vpH - dstH) * 0.5f,
        };
    }

    private static PortableMatrix3x2 ComposeRelativeToBoundsMatrix(in PortableMatrix3x2 rel, float x, float y, float w, float h)
    {
        if (w <= 0f || h <= 0f) return PortableMatrix3x2.Identity;
        var toUnit = new PortableMatrix3x2(1.0 / w, 0.0, 0.0, 1.0 / h, -x / w, -y / h);
        var fromUnit = new PortableMatrix3x2(w, 0.0, 0.0, h, x, y);
        return Multiply(Multiply(toUnit, rel), fromUnit);
    }

    private void EmitImageSource(
        object imageSource,
        float dstX,
        float dstY,
        float dstW,
        float dstH,
        float opacity,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        int depth)
    {
        if (imageSource is IPortableDrawingImageSource drawingImageSrc &&
            drawingImageSrc.TryGetPortableDrawingImage(out object? innerDrawing) &&
            innerDrawing is not null)
        {
            EmitDrawingScaledToRect(innerDrawing, dstX, dstY, dstW, dstH, opacity, sink, resourceResolver, depth);
            return;
        }

        if (resourceResolver is not null &&
            resourceResolver.TryResolveBitmap(imageSource, out ulong bitmapHandle, out uint bw, out uint bh) &&
            bw > 0u && bh > 0u)
        {
            sink.DrawBitmap(bitmapHandle, 0f, 0f, bw, bh, dstX, dstY, dstW, dstH, opacity);
        }
    }

    private void EmitDrawingScaledToRect(
        object innerDrawing,
        float dstX,
        float dstY,
        float dstW,
        float dstH,
        float opacity,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        int depth)
    {
        if (dstW <= 0f || dstH <= 0f) return;
        uint pushed = 0u;
        if (innerDrawing is IPortableDrawingBoundsSource boundsSrc &&
            boundsSrc.TryGetPortableDrawingBounds(out PortableRect srcBounds) &&
            !srcBounds.IsEmpty && srcBounds.Width > 1e-4 && srcBounds.Height > 1e-4)
        {
            float sx = dstW / (float)srcBounds.Width;
            float sy = dstH / (float)srcBounds.Height;
            float tx = dstX - (float)srcBounds.X * sx;
            float ty = dstY - (float)srcBounds.Y * sy;
            sink.PushTransform(sx, 0f, 0f, sy, tx, ty);
            pushed++;
        }
        else if (dstX != 0f || dstY != 0f)
        {
            sink.PushTransform(1f, 0f, 0f, 1f, dstX, dstY);
            pushed++;
        }

        if (opacity < 1f)
        {
            sink.PushOpacity(opacity);
            pushed++;
        }

        RecordPortableDrawing(innerDrawing, sink, resourceResolver, depth + 1);

        if (pushed > 0u)
        {
            sink.Pop(pushed);
        }
    }

    private static void EmitGlyphRunObject(
        object glyphRunObj,
        uint fgRgba,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver resourceResolver)
    {
        if (glyphRunObj is PortableNativeGlyphRun directNativeRun)
        {
            if (TryEmitInlineNativeGlyphRun(in directNativeRun, fgRgba, sink, resourceResolver))
            {
                return;
            }
            if (resourceResolver.TryResolveNativeGlyphRun(directNativeRun, out ulong directNativeHandle))
            {
                EmitNativeGlyphRunHandle(in directNativeRun, directNativeHandle, fgRgba, sink);
            }
            return;
        }

        if (glyphRunObj is PortableGlyphRun directRun)
        {
            if (TryEmitInlinePortableGlyphRun(directRun, fgRgba, sink, resourceResolver))
            {
                return;
            }
            if (resourceResolver.TryResolveGlyphRun(directRun, out ulong directHandle))
            {
                EmitPortableGlyphRunHandle(directRun, directHandle, fgRgba, sink);
            }
            return;
        }

        if (glyphRunObj is IPortableNativeGlyphRunSource nativeRunSource &&
            nativeRunSource.TryGetPortableNativeGlyphRun(out PortableNativeGlyphRun nativeRun))
        {
            if (TryEmitInlineNativeGlyphRun(in nativeRun, fgRgba, sink, resourceResolver))
            {
                return;
            }
            if (resourceResolver.TryResolveNativeGlyphRun(nativeRun, out ulong nativeHandle))
            {
                EmitNativeGlyphRunHandle(in nativeRun, nativeHandle, fgRgba, sink);
            }
            return;
        }

        if (glyphRunObj is IPortableGlyphRunSource glyphRunSource &&
            glyphRunSource.TryGetPortableGlyphRun(out PortableGlyphRun glyphRun))
        {
            if (TryEmitInlinePortableGlyphRun(glyphRun, fgRgba, sink, resourceResolver))
            {
                return;
            }
            if (resourceResolver.TryResolveGlyphRun(glyphRun, out ulong glyphHandle))
            {
                EmitPortableGlyphRunHandle(glyphRun, glyphHandle, fgRgba, sink);
            }
        }
    }

    private static bool TryEmitInlinePortableGlyphRun(
        PortableGlyphRun glyphRun,
        uint fgRgba,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver resourceResolver)
    {
        if (glyphRun.GlyphIndices is not { Length: > 0 } indices ||
            !resourceResolver.TryResolveFontForGlyphRun(glyphRun, out ulong fontHandle) ||
            fontHandle == 0UL)
        {
            return false;
        }

        int count = indices.Length;
        float emSize = double.IsFinite(glyphRun.FontRenderingEmSize) && glyphRun.FontRenderingEmSize > 0
            ? (float)glyphRun.FontRenderingEmSize
            : 12f;

        float[]? rentedAdv = null;
        float[]? rentedOff = null;
        Span<float> advances = count <= 128 ? stackalloc float[count] : (rentedAdv = ArrayPool<float>.Shared.Rent(count)).AsSpan(0, count);
        Span<float> offStack = stackalloc float[256];
        scoped Span<float> offsets = default;
        try
        {
            if (glyphRun.AdvanceWidths is { Length: > 0 } advSrc)
            {
                for (int i = 0; i < count; i++)
                {
                    advances[i] = i < advSrc.Length && double.IsFinite(advSrc[i]) ? (float)advSrc[i] : 0f;
                }
            }
            else if (glyphRun.GlyphPositions is { Length: > 0 } posSrc)
            {
                for (int i = 0; i < count; i++)
                {
                    advances[i] = i + 1 < posSrc.Length ? (float)(posSrc[i + 1].X - posSrc[i].X) : 0f;
                }
            }
            else
            {
                advances.Clear();
            }

            if (glyphRun.GlyphOffsets is { Length: > 0 } offSrc)
            {
                int offLen = count * 2;
                offsets = offLen <= 256
                    ? offStack[..offLen]
                    : (rentedOff = ArrayPool<float>.Shared.Rent(offLen)).AsSpan(0, offLen);
                for (int i = 0; i < count; i++)
                {
                    if (i < offSrc.Length)
                    {
                        offsets[i * 2] = (float)offSrc[i].X;
                        offsets[i * 2 + 1] = -(float)offSrc[i].Y;
                    }
                    else
                    {
                        offsets[i * 2] = 0f;
                        offsets[i * 2 + 1] = 0f;
                    }
                }
            }

            bool pushedTx = false;
            if (glyphRun.HasTransform && !glyphRun.Transform.IsIdentity)
            {
                sink.PushTransform(
                    SanitizeFloat(glyphRun.Transform.M11, 1f), SanitizeFloat(glyphRun.Transform.M12, 0f),
                    SanitizeFloat(glyphRun.Transform.M21, 0f), SanitizeFloat(glyphRun.Transform.M22, 1f),
                    SanitizeFloat(glyphRun.Transform.OffsetX, 0f), SanitizeFloat(glyphRun.Transform.OffsetY, 0f));
                pushedTx = true;
            }

            sink.DrawPositionedGlyphs(
                fontHandle,
                emSize,
                SanitizeFloat(glyphRun.BaselineOrigin.X, 0f),
                SanitizeFloat(glyphRun.BaselineOrigin.Y, 0f),
                fgRgba,
                indices,
                advances,
                offsets);

            if (pushedTx) sink.Pop(1u);
            return true;
        }
        finally
        {
            if (rentedAdv is not null) ArrayPool<float>.Shared.Return(rentedAdv);
            if (rentedOff is not null) ArrayPool<float>.Shared.Return(rentedOff);
        }
    }

    private static bool TryEmitInlineNativeGlyphRun(
        in PortableNativeGlyphRun nativeRun,
        uint fgRgba,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver resourceResolver)
    {
        if (nativeRun.GlyphIndices.Length == 0 ||
            !resourceResolver.TryResolveFontForNativeGlyphRun(nativeRun, out ulong fontHandle) ||
            fontHandle == 0UL)
        {
            return false;
        }

        int count = nativeRun.GlyphIndices.Length;
        float emSize = double.IsFinite(nativeRun.FontRenderingEmSize) && nativeRun.FontRenderingEmSize > 0
            ? (float)nativeRun.FontRenderingEmSize
            : 12f;

        float[]? rentedAdv = null;
        float[]? rentedOff = null;
        Span<float> advances = count <= 128 ? stackalloc float[count] : (rentedAdv = ArrayPool<float>.Shared.Rent(count)).AsSpan(0, count);
        Span<float> offStack = stackalloc float[256];
        scoped Span<float> offsets = default;
        try
        {
            var pos = nativeRun.GlyphPositions;
            bool hasVert = false;
            float baseX = pos.Length > 0 ? pos[0].X : 0f;
            float baseY = pos.Length > 0 ? pos[0].Y : 0f;
            for (int i = 0; i < count; i++)
            {
                if (i < pos.Length && MathF.Abs(pos[i].Y - baseY) > 0.01f) hasVert = true;
                advances[i] = i + 1 < pos.Length ? pos[i + 1].X - pos[i].X : 0f;
            }

            if (hasVert)
            {
                int offLen = count * 2;
                offsets = offLen <= 256
                    ? offStack[..offLen]
                    : (rentedOff = ArrayPool<float>.Shared.Rent(offLen)).AsSpan(0, offLen);
                for (int i = 0; i < count; i++)
                {
                    offsets[i * 2] = 0f;
                    offsets[i * 2 + 1] = i < pos.Length ? pos[i].Y - baseY : 0f;
                }
            }

            bool pushedTx = false;
            if (nativeRun.HasTransform && !nativeRun.Transform.IsIdentity)
            {
                var m = nativeRun.Transform;
                sink.PushTransform(m.M11, m.M12, m.M21, m.M22, m.M41, m.M42);
                pushedTx = true;
            }

            sink.DrawPositionedGlyphs(
                fontHandle,
                emSize,
                nativeRun.BaselineOrigin.X + baseX,
                nativeRun.BaselineOrigin.Y + baseY,
                fgRgba,
                nativeRun.GlyphIndices,
                advances,
                offsets);

            if (pushedTx) sink.Pop(1u);
            return true;
        }
        finally
        {
            if (rentedAdv is not null) ArrayPool<float>.Shared.Return(rentedAdv);
            if (rentedOff is not null) ArrayPool<float>.Shared.Return(rentedOff);
        }
    }

    private static void EmitPortableGlyphRunHandle(
        PortableGlyphRun glyphRun,
        ulong glyphHandle,
        uint fgRgba,
        ILibreWpfDrawingSink sink)
    {
        bool pushedTx = false;
        if (glyphRun.HasTransform && !glyphRun.Transform.IsIdentity)
        {
            sink.PushTransform(
                SanitizeFloat(glyphRun.Transform.M11, 1f), SanitizeFloat(glyphRun.Transform.M12, 0f),
                SanitizeFloat(glyphRun.Transform.M21, 0f), SanitizeFloat(glyphRun.Transform.M22, 1f),
                SanitizeFloat(glyphRun.Transform.OffsetX, 0f), SanitizeFloat(glyphRun.Transform.OffsetY, 0f));
            pushedTx = true;
        }

        sink.DrawGlyphRun(
            glyphHandle,
            SanitizeFloat(glyphRun.BaselineOrigin.X, 0f),
            SanitizeFloat(glyphRun.BaselineOrigin.Y, 0f),
            fgRgba);

        if (pushedTx) sink.Pop(1u);
    }

    private static void EmitNativeGlyphRunHandle(
        in PortableNativeGlyphRun nativeRun,
        ulong nativeHandle,
        uint fgRgba,
        ILibreWpfDrawingSink sink)
    {
        bool pushedTx = false;
        if (nativeRun.HasTransform && !nativeRun.Transform.IsIdentity)
        {
            var m = nativeRun.Transform;
            sink.PushTransform(m.M11, m.M12, m.M21, m.M22, m.M41, m.M42);
            pushedTx = true;
        }

        sink.DrawGlyphRun(nativeHandle, nativeRun.BaselineOrigin.X, nativeRun.BaselineOrigin.Y, fgRgba);

        if (pushedTx) sink.Pop(1u);
    }

    private static uint PushOpacityMaskBrush(
        object? maskObj,
        float bx,
        float by,
        float bw,
        float bh,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver)
    {
        if (maskObj is null) return 0u;
        if (maskObj is IPortableTileBrushSource tileSrc &&
            tileSrc.TryGetPortableTileBrush(out PortableTileBrush tileBrush) &&
            tileBrush.Kind == PortableTileBrushKind.Image &&
            tileBrush.Content is not null &&
            resourceResolver is not null &&
            resourceResolver.TryResolveBitmap(tileBrush.Content, out ulong bmpHandle, out _, out _))
        {
            sink.PushOpacityMaskBitmap(bmpHandle, bx, by, bw, bh, Math.Clamp(SanitizeFloat(tileBrush.Opacity, 1f), 0f, 1f));
            return 1u;
        }

        PortableBrush? brush = TryResolvePortableBrush(maskObj);
        if (brush is null) return 0u;

        if (brush.Kind == PortableBrushKind.SolidColor)
        {
            float alpha = (brush.Color.A / 255f) * Math.Clamp(SanitizeFloat(brush.Opacity, 1f), 0f, 1f);
            sink.PushOpacity(alpha);
            return 1u;
        }

        if (brush.Kind == PortableBrushKind.LinearGradient && brush.GradientStops.Length > 0)
        {
            ComputeLinearEndpoints(bx, by, bw, bh, brush, out float x0, out float y0, out float x1, out float y1);
            int stopCount = brush.GradientStops.Length;
            Span<LibreWpfGradientStop> stops = stopCount <= 16
                ? stackalloc LibreWpfGradientStop[stopCount]
                : new LibreWpfGradientStop[stopCount];
            PopulateStops(brush, stops);
            sink.PushOpacityMaskGradient(bx, by, bw, bh, x0, y0, x1, y1, stops, (uint)brush.SpreadMethod);
            return 1u;
        }

        sink.PushOpacity(Math.Clamp(SanitizeFloat(brush.Opacity, 1f), 0f, 1f));
        return 1u;
    }

    private static void EmitLinearGradientRect(
        float x, float y, float w, float h, float rx, float ry,
        PortableBrush brush, ILibreWpfDrawingSink sink)
    {
        ComputeLinearEndpoints(x, y, w, h, brush, out float x0, out float y0, out float x1, out float y1);
        int stopCount = brush.GradientStops.Length;
        Span<LibreWpfGradientStop> stops = stopCount <= 16
            ? stackalloc LibreWpfGradientStop[stopCount]
            : new LibreWpfGradientStop[stopCount];
        PopulateStops(brush, stops);
        sink.DrawLinearGradientRectangle(x, y, w, h, rx, ry, x0, y0, x1, y1, stops);
    }

    private static void EmitRadialGradientRect(
        float x, float y, float w, float h, float rx, float ry,
        PortableBrush brush, ILibreWpfDrawingSink sink)
    {
        ComputeRadialParams(x, y, w, h, brush, out float cx, out float cy, out float ox, out float oy, out float grx, out float gry);
        int stopCount = brush.GradientStops.Length;
        Span<LibreWpfGradientStop> stops = stopCount <= 16
            ? stackalloc LibreWpfGradientStop[stopCount]
            : new LibreWpfGradientStop[stopCount];
        PopulateStops(brush, stops);
        sink.DrawRadialGradientRectangle(x, y, w, h, rx, ry, cx, cy, ox, oy, grx, gry, stops, (uint)brush.SpreadMethod);
    }

    private static void EmitLinearGradientGeometry(
        ulong geomHandle, PortableRect bounds, PortableBrush brush, ILibreWpfDrawingSink sink)
    {
        float bx = bounds.IsEmpty ? 0f : SanitizeFloat(bounds.X, 0f);
        float by = bounds.IsEmpty ? 0f : SanitizeFloat(bounds.Y, 0f);
        float bw = bounds.IsEmpty ? 1f : SanitizeFloat(bounds.Width, 1f);
        float bh = bounds.IsEmpty ? 1f : SanitizeFloat(bounds.Height, 1f);
        ComputeLinearEndpoints(bx, by, bw, bh, brush, out float x0, out float y0, out float x1, out float y1);
        int stopCount = brush.GradientStops.Length;
        Span<LibreWpfGradientStop> stops = stopCount <= 16
            ? stackalloc LibreWpfGradientStop[stopCount]
            : new LibreWpfGradientStop[stopCount];
        PopulateStops(brush, stops);
        sink.DrawLinearGradientGeometry(geomHandle, x0, y0, x1, y1, stops, (uint)brush.SpreadMethod);
    }

    private static void EmitRadialGradientGeometry(
        ulong geomHandle, PortableRect bounds, PortableBrush brush, ILibreWpfDrawingSink sink)
    {
        float bx = bounds.IsEmpty ? 0f : SanitizeFloat(bounds.X, 0f);
        float by = bounds.IsEmpty ? 0f : SanitizeFloat(bounds.Y, 0f);
        float bw = bounds.IsEmpty ? 1f : SanitizeFloat(bounds.Width, 1f);
        float bh = bounds.IsEmpty ? 1f : SanitizeFloat(bounds.Height, 1f);
        ComputeRadialParams(bx, by, bw, bh, brush, out float cx, out float cy, out float ox, out float oy, out float grx, out float gry);
        int stopCount = brush.GradientStops.Length;
        Span<LibreWpfGradientStop> stops = stopCount <= 16
            ? stackalloc LibreWpfGradientStop[stopCount]
            : new LibreWpfGradientStop[stopCount];
        PopulateStops(brush, stops);
        sink.DrawRadialGradientGeometry(geomHandle, cx, cy, ox, oy, grx, gry, stops, (uint)brush.SpreadMethod);
    }

    private static void ComputeLinearEndpoints(
        float x, float y, float w, float h, PortableBrush brush,
        out float x0, out float y0, out float x1, out float y1)
    {
        double sx;
        double sy;
        double ex;
        double ey;
        if (brush.MappingMode == PortableBrushMappingMode.RelativeToBoundingBox)
        {
            sx = double.IsFinite(brush.StartPoint.X) ? brush.StartPoint.X : 0.0;
            sy = double.IsFinite(brush.StartPoint.Y) ? brush.StartPoint.Y : 0.0;
            ex = double.IsFinite(brush.EndPoint.X) ? brush.EndPoint.X : 1.0;
            ey = double.IsFinite(brush.EndPoint.Y) ? brush.EndPoint.Y : 1.0;

            if (brush.HasRelativeTransform && !brush.RelativeTransform.IsIdentity)
            {
                TransformPoint(brush.RelativeTransform, ref sx, ref sy);
                TransformPoint(brush.RelativeTransform, ref ex, ref ey);
            }

            sx = x + sx * w;
            sy = y + sy * h;
            ex = x + ex * w;
            ey = y + ey * h;
        }
        else
        {
            sx = double.IsFinite(brush.StartPoint.X) ? brush.StartPoint.X : 0.0;
            sy = double.IsFinite(brush.StartPoint.Y) ? brush.StartPoint.Y : 0.0;
            ex = double.IsFinite(brush.EndPoint.X) ? brush.EndPoint.X : w;
            ey = double.IsFinite(brush.EndPoint.Y) ? brush.EndPoint.Y : h;

            if (brush.HasRelativeTransform && !brush.RelativeTransform.IsIdentity)
            {
                PortableMatrix3x2 relAbs = ComposeRelativeToBoundsMatrix(brush.RelativeTransform, x, y, w, h);
                TransformPoint(relAbs, ref sx, ref sy);
                TransformPoint(relAbs, ref ex, ref ey);
            }
        }

        if (brush.HasTransform && !brush.Transform.IsIdentity)
        {
            TransformPoint(brush.Transform, ref sx, ref sy);
            TransformPoint(brush.Transform, ref ex, ref ey);
        }

        x0 = SanitizeFloat(sx, x);
        y0 = SanitizeFloat(sy, y);
        x1 = SanitizeFloat(ex, x + w);
        y1 = SanitizeFloat(ey, y + h);
    }

    private static void ComputeRadialParams(
        float x, float y, float w, float h, PortableBrush brush,
        out float cx, out float cy, out float ox, out float oy, out float grx, out float gry)
    {
        double dcx;
        double dcy;
        double dox;
        double doy;
        double drx;
        double dry;
        if (brush.MappingMode == PortableBrushMappingMode.RelativeToBoundingBox)
        {
            dcx = double.IsFinite(brush.Center.X) ? brush.Center.X : 0.5;
            dcy = double.IsFinite(brush.Center.Y) ? brush.Center.Y : 0.5;
            dox = double.IsFinite(brush.GradientOrigin.X) ? brush.GradientOrigin.X : 0.5;
            doy = double.IsFinite(brush.GradientOrigin.Y) ? brush.GradientOrigin.Y : 0.5;
            drx = double.IsFinite(brush.RadiusX) ? brush.RadiusX : 0.5;
            dry = double.IsFinite(brush.RadiusY) ? brush.RadiusY : 0.5;

            if (brush.HasRelativeTransform && !brush.RelativeTransform.IsIdentity)
            {
                PortableMatrix3x2 rm = brush.RelativeTransform;
                TransformPoint(rm, ref dcx, ref dcy);
                TransformPoint(rm, ref dox, ref doy);
                drx *= Math.Sqrt(rm.M11 * rm.M11 + rm.M12 * rm.M12);
                dry *= Math.Sqrt(rm.M21 * rm.M21 + rm.M22 * rm.M22);
            }

            dcx = x + dcx * w;
            dcy = y + dcy * h;
            dox = x + dox * w;
            doy = y + doy * h;
            drx *= w;
            dry *= h;
        }
        else
        {
            dcx = double.IsFinite(brush.Center.X) ? brush.Center.X : x + w * 0.5;
            dcy = double.IsFinite(brush.Center.Y) ? brush.Center.Y : y + h * 0.5;
            dox = double.IsFinite(brush.GradientOrigin.X) ? brush.GradientOrigin.X : dcx;
            doy = double.IsFinite(brush.GradientOrigin.Y) ? brush.GradientOrigin.Y : dcy;
            drx = double.IsFinite(brush.RadiusX) ? brush.RadiusX : w * 0.5;
            dry = double.IsFinite(brush.RadiusY) ? brush.RadiusY : h * 0.5;

            if (brush.HasRelativeTransform && !brush.RelativeTransform.IsIdentity)
            {
                PortableMatrix3x2 relAbs = ComposeRelativeToBoundsMatrix(brush.RelativeTransform, x, y, w, h);
                TransformPoint(relAbs, ref dcx, ref dcy);
                TransformPoint(relAbs, ref dox, ref doy);
                drx *= Math.Sqrt(relAbs.M11 * relAbs.M11 + relAbs.M12 * relAbs.M12);
                dry *= Math.Sqrt(relAbs.M21 * relAbs.M21 + relAbs.M22 * relAbs.M22);
            }
        }

        if (brush.HasTransform && !brush.Transform.IsIdentity)
        {
            PortableMatrix3x2 tm = brush.Transform;
            TransformPoint(tm, ref dcx, ref dcy);
            TransformPoint(tm, ref dox, ref doy);
            drx *= Math.Sqrt(tm.M11 * tm.M11 + tm.M12 * tm.M12);
            dry *= Math.Sqrt(tm.M21 * tm.M21 + tm.M22 * tm.M22);
        }

        cx = SanitizeFloat(dcx, x + w * 0.5f);
        cy = SanitizeFloat(dcy, y + h * 0.5f);
        ox = SanitizeFloat(dox, cx);
        oy = SanitizeFloat(doy, cy);
        grx = Math.Max(0.001f, SanitizeFloat(Math.Abs(drx), w * 0.5f));
        gry = Math.Max(0.001f, SanitizeFloat(Math.Abs(dry), h * 0.5f));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransformPoint(in PortableMatrix3x2 m, ref double px, ref double py)
    {
        double nx = px * m.M11 + py * m.M21 + m.OffsetX;
        double ny = px * m.M12 + py * m.M22 + m.OffsetY;
        px = nx;
        py = ny;
    }

    private static void PopulateStops(PortableBrush brush, Span<LibreWpfGradientStop> dst)
    {
        for (int i = 0; i < dst.Length; i++)
        {
            PortableGradientStop s = brush.GradientStops[i];
            dst[i] = new LibreWpfGradientStop(
                Math.Clamp(SanitizeFloat(s.Offset, 0f), 0f, 1f),
                LibreWpfColor.FromPortableColor(s.Color, brush.Opacity));
        }

        // Stable insertion sort to guarantee non-decreasing stop offsets for Vello/Skia/D2D.
        for (int i = 1; i < dst.Length; i++)
        {
            LibreWpfGradientStop key = dst[i];
            int j = i - 1;
            while (j >= 0 && dst[j].Offset > key.Offset)
            {
                dst[j + 1] = dst[j];
                j--;
            }
            dst[j + 1] = key;
        }
    }

    private static object? ResolveResource(IReadOnlyList<object?> resources, uint token)
    {
        if (token == 0u || token > (uint)resources.Count) return null;
        return resources[(int)token - 1];
    }

    private static void TryReadAnimatedDouble(IReadOnlyList<object?> resources, uint token, ref double value)
    {
        if (ResolveResource(resources, token) is IPortableDoubleAnimationValueSource src &&
            src.TryGetPortableDoubleAnimationValue(out double v) && double.IsFinite(v))
        {
            value = v;
        }
    }

    private static void TryReadAnimatedPoint(IReadOnlyList<object?> resources, uint token, ref double x, ref double y)
    {
        if (ResolveResource(resources, token) is IPortablePointAnimationValueSource src &&
            src.TryGetPortablePointAnimationValue(out PortablePoint p))
        {
            x = p.X;
            y = p.Y;
        }
    }

    private static void TryReadAnimatedRect(IReadOnlyList<object?> resources, uint token, ref double x, ref double y, ref double w, ref double h)
    {
        if (ResolveResource(resources, token) is IPortableRectAnimationValueSource src &&
            src.TryGetPortableRectAnimationValue(out PortableRect r) && !r.IsEmpty)
        {
            x = r.X;
            y = r.Y;
            w = r.Width;
            h = r.Height;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double ReadDouble(ReadOnlySpan<byte> payload, int offset)
        => BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(offset, 8)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ReadSingle(ReadOnlySpan<byte> payload, int offset)
        => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4)));

    private static PortableBrush? TryResolvePortableBrush(object? brushObj)
    {
        if (brushObj is IPortableBrushSource src && src.TryGetPortableBrush(out PortableBrush brush))
        {
            return brush;
        }
        return null;
    }

    private static uint ExtractBrushSolidColor(object? brushObj)
    {
        if (brushObj is null) return 0u;
        if (brushObj is IPortableSolidColorBrushSource solidSrc &&
            solidSrc.TryGetPortableSolidColor(out PortableColor c, out double op))
        {
            return LibreWpfColor.FromPortableColor(c, op);
        }

        PortableBrush? brush = TryResolvePortableBrush(brushObj);
        return brush is null ? 0u : ExtractSolidColorOrFallback(brush);
    }

    /// <summary>
    /// Computes the FerroUI compositor bounds for a retained WPF visual.
    /// FerroUI's <c>OP_VISUAL_SET_BOUNDS</c> translates the visual's local origin by <c>(x, y)</c>,
    /// whereas WPF's <c>VisualOffset</c> is already emitted via <c>SetTransform</c> and WPF's
    /// <c>ContentBounds</c>/<c>DescendantBounds</c> are in local visual coordinates (not a translation).
    /// Keep origin at <c>(0, 0)</c> so <c>DrawingVisual</c>, <c>StrokeVisual</c>, and <c>Viewport3DVisual</c>
    /// are never double-translated, while extending <c>(w, h)</c> to cover the full positive local extent.
    /// </summary>
    private static void ResolveCompositorBoundsFast(
        object visual,
        in PortableVisualFastState fastState,
        out float x,
        out float y,
        out float w,
        out float h)
    {
        if (visual is IPortableViewport3DSceneSource vpSrc &&
            vpSrc.TryGetPortableViewport3DScene(out PortableViewport3DScene vpScene) &&
            !vpScene.Viewport.IsEmpty)
        {
            x = 0f;
            y = 0f;
            w = Math.Max(0f, SanitizeFloat(vpScene.Viewport.X + vpScene.Viewport.Width, 0f));
            h = Math.Max(0f, SanitizeFloat(vpScene.Viewport.Y + vpScene.Viewport.Height, 0f));
            return;
        }

        ResolveBoundsFast(visual, in fastState, out float bx, out float by, out float bw, out float bh);
        x = 0f;
        y = 0f;
        w = Math.Max(0f, Math.Max(bw, bx + bw));
        h = Math.Max(0f, Math.Max(bh, by + bh));
    }

    private static void ResolveCompositorBounds(
        object visual,
        PortableVisualLayoutState? layoutState,
        out float x,
        out float y,
        out float w,
        out float h)
    {
        if (visual is IPortableViewport3DSceneSource vpSrc &&
            vpSrc.TryGetPortableViewport3DScene(out PortableViewport3DScene vpScene) &&
            !vpScene.Viewport.IsEmpty)
        {
            x = 0f;
            y = 0f;
            w = Math.Max(0f, SanitizeFloat(vpScene.Viewport.X + vpScene.Viewport.Width, 0f));
            h = Math.Max(0f, SanitizeFloat(vpScene.Viewport.Y + vpScene.Viewport.Height, 0f));
            return;
        }

        ResolveBounds(visual, layoutState, out float bx, out float by, out float bw, out float bh);
        x = 0f;
        y = 0f;
        w = Math.Max(0f, Math.Max(bw, bx + bw));
        h = Math.Max(0f, Math.Max(bh, by + bh));
    }

    private static void ResolveBoundsFast(
        object visual,
        in PortableVisualFastState fastState,
        out float x,
        out float y,
        out float w,
        out float h)
    {
        if (fastState.HasRenderSize &&
            fastState.RenderSize.Width > 0.0 && fastState.RenderSize.Height > 0.0)
        {
            x = 0f;
            y = 0f;
            w = SanitizeFloat(fastState.RenderSize.Width, 0f);
            h = SanitizeFloat(fastState.RenderSize.Height, 0f);
            return;
        }

        if (visual is IPortableVisualBoundsSource boundsSource &&
            boundsSource.TryGetPortableVisualBounds(out PortableVisualBounds vb))
        {
            if (vb.HasContentBounds && !vb.ContentBounds.IsEmpty)
            {
                x = SanitizeFloat(vb.ContentBounds.X, 0f);
                y = SanitizeFloat(vb.ContentBounds.Y, 0f);
                w = SanitizeFloat(vb.ContentBounds.Width, 0f);
                h = SanitizeFloat(vb.ContentBounds.Height, 0f);
                return;
            }
            if (vb.HasDescendantBounds && !vb.DescendantBounds.IsEmpty)
            {
                x = SanitizeFloat(vb.DescendantBounds.X, 0f);
                y = SanitizeFloat(vb.DescendantBounds.Y, 0f);
                w = SanitizeFloat(vb.DescendantBounds.Width, 0f);
                h = SanitizeFloat(vb.DescendantBounds.Height, 0f);
                return;
            }
        }

        if (fastState.HasRenderSize)
        {
            x = 0f;
            y = 0f;
            w = SanitizeFloat(fastState.RenderSize.Width, 0f);
            h = SanitizeFloat(fastState.RenderSize.Height, 0f);
            return;
        }

        x = y = w = h = 0f;
    }

    private static void ResolveBounds(
        object visual,
        PortableVisualLayoutState? layoutState,
        out float x,
        out float y,
        out float w,
        out float h)
    {
        // Fast O(1) path for laid-out UIElements: avoids WPF's O(N^2) VisualDescendantBounds walk.
        if (layoutState is not null && layoutState.HasRenderSize &&
            layoutState.RenderSize.Width > 0.0 && layoutState.RenderSize.Height > 0.0)
        {
            x = 0f;
            y = 0f;
            w = SanitizeFloat(layoutState.RenderSize.Width, 0f);
            h = SanitizeFloat(layoutState.RenderSize.Height, 0f);
            return;
        }

        if (visual is IPortableVisualBoundsSource boundsSource &&
            boundsSource.TryGetPortableVisualBounds(out PortableVisualBounds vb))
        {
            if (vb.HasContentBounds && !vb.ContentBounds.IsEmpty)
            {
                x = SanitizeFloat(vb.ContentBounds.X, 0f);
                y = SanitizeFloat(vb.ContentBounds.Y, 0f);
                w = SanitizeFloat(vb.ContentBounds.Width, 0f);
                h = SanitizeFloat(vb.ContentBounds.Height, 0f);
                return;
            }
            if (vb.HasDescendantBounds && !vb.DescendantBounds.IsEmpty)
            {
                x = SanitizeFloat(vb.DescendantBounds.X, 0f);
                y = SanitizeFloat(vb.DescendantBounds.Y, 0f);
                w = SanitizeFloat(vb.DescendantBounds.Width, 0f);
                h = SanitizeFloat(vb.DescendantBounds.Height, 0f);
                return;
            }
        }

        if (layoutState is not null && layoutState.HasRenderSize)
        {
            x = 0f;
            y = 0f;
            w = SanitizeFloat(layoutState.RenderSize.Width, 0f);
            h = SanitizeFloat(layoutState.RenderSize.Height, 0f);
            return;
        }

        x = y = w = h = 0f;
    }

    private static bool TryExtractClipRect(
        object clipObj,
        out float x,
        out float y,
        out float w,
        out float h,
        out float rx,
        out float ry)
    {
        x = y = w = h = rx = ry = 0f;
        if (clipObj is IPortablePrimitiveGeometrySource primSource &&
            primSource.TryGetPortablePrimitiveGeometry(out PortablePrimitiveGeometry prim) &&
            Math.Abs(prim.Transform.M12) < 1e-6 && Math.Abs(prim.Transform.M21) < 1e-6 &&
            Math.Abs(prim.Transform.M11 - 1.0) < 1e-6 && Math.Abs(prim.Transform.M22 - 1.0) < 1e-6)
        {
            if (prim.Kind == PortablePrimitiveGeometryKind.Rectangle && !prim.Rect.IsEmpty)
            {
                x = SanitizeFloat(prim.Rect.X + prim.Transform.OffsetX, 0f);
                y = SanitizeFloat(prim.Rect.Y + prim.Transform.OffsetY, 0f);
                w = SanitizeFloat(prim.Rect.Width, 0f);
                h = SanitizeFloat(prim.Rect.Height, 0f);
                rx = SanitizeFloat(prim.RadiusX, 0f);
                ry = SanitizeFloat(prim.RadiusY, 0f);
                return true;
            }

            if (prim.Kind == PortablePrimitiveGeometryKind.Ellipse && prim.RadiusX > 0.0 && prim.RadiusY > 0.0)
            {
                float erx = SanitizeFloat(prim.RadiusX, 0f);
                float ery = SanitizeFloat(prim.RadiusY, 0f);
                x = SanitizeFloat(prim.Point1.X + prim.Transform.OffsetX, 0f) - erx;
                y = SanitizeFloat(prim.Point1.Y + prim.Transform.OffsetY, 0f) - ery;
                w = erx * 2f;
                h = ery * 2f;
                rx = erx;
                ry = ery;
                return true;
            }
        }

        return false;
    }

    private static void ResolvePenFull(
        object penObj,
        out uint rgba8,
        out float width,
        out LibreWpfLineCap cap,
        out uint join,
        out float miterLimit,
        out float dashOffset,
        out ReadOnlyMemory<double> dashes)
    {
        rgba8 = 0u;
        width = 0f;
        cap = LibreWpfLineCap.Flat;
        join = 0u;
        miterLimit = 10f;
        dashOffset = 0f;
        dashes = default;

        // Prefer zero-allocation value-type PortablePenState over heap-allocated PortablePen!
        if (penObj is IPortablePenStateSource penStateSource &&
            penStateSource.TryGetPortablePenState(out PortablePenState state))
        {
            rgba8 = ExtractBrushSolidColor(state.Brush);
            width = SanitizeFloat(state.Thickness, 0f);
            cap = MapLineCap(state.StartLineCap);
            join = (uint)state.LineJoin;
            miterLimit = SanitizeFloat(state.MiterLimit, 10f);
            dashOffset = SanitizeFloat(state.DashOffset, 0f);
            dashes = state.Dashes;
            return;
        }

        if (penObj is IPortablePenSource penSource && penSource.TryGetPortablePen(out PortablePen pen))
        {
            rgba8 = ExtractSolidColorOrFallback(pen.Brush);
            width = SanitizeFloat(pen.Thickness, 0f);
            cap = MapLineCap(pen.StartLineCap);
            join = (uint)pen.LineJoin;
            miterLimit = SanitizeFloat(pen.MiterLimit, 10f);
            dashOffset = SanitizeFloat(pen.DashOffset, 0f);
            dashes = pen.DashArray;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static LibreWpfLineCap MapLineCap(PortablePenLineCap cap) => cap switch
    {
        PortablePenLineCap.Round => LibreWpfLineCap.Round,
        PortablePenLineCap.Square => LibreWpfLineCap.Square,
        _ => LibreWpfLineCap.Flat,
    };

    private static uint ExtractSolidColorOrFallback(PortableBrush brush)
    {
        if (brush.Kind == PortableBrushKind.SolidColor)
        {
            return LibreWpfColor.FromPortableColor(brush.Color, brush.Opacity);
        }

        if (brush.GradientStops.Length > 0)
        {
            return LibreWpfColor.FromPortableColor(brush.GradientStops[0].Color, brush.Opacity);
        }

        return 0u;
    }

    public static PortableMatrix3x2 EvaluateTransformObject(object transformObj, int depth = 0)
    {
        if (depth > 32)
        {
            return PortableMatrix3x2.Identity;
        }

        if (transformObj is IPortableTransformMatrixSource matrixSrc &&
            matrixSrc.TryGetPortableTransformMatrix(out PortableMatrix3x2 directMatrix))
        {
            return directMatrix;
        }

        if (transformObj is IPortableTransformSource transformSrc &&
            transformSrc.TryGetPortableTransform(out PortableTransform transform))
        {
            return EvaluatePortableTransform(transform, depth);
        }

        return PortableMatrix3x2.Identity;
    }

    private static PortableMatrix3x2 EvaluatePortableTransform(PortableTransform transform, int depth)
    {
        switch (transform)
        {
            case PortableMatrixTransform m:
                return m.Matrix;
            case PortableTranslateTransform t:
                return new PortableMatrix3x2(1.0, 0.0, 0.0, 1.0, t.X, t.Y);
            case PortableScaleTransform s:
                return new PortableMatrix3x2(
                    s.ScaleX, 0.0, 0.0, s.ScaleY,
                    s.CenterX - s.ScaleX * s.CenterX,
                    s.CenterY - s.ScaleY * s.CenterY);
            case PortableRotateTransform r:
            {
                double rad = r.Angle * (Math.PI / 180.0);
                double cos = Math.Cos(rad);
                double sin = Math.Sin(rad);
                double tx = r.CenterX * (1.0 - cos) + r.CenterY * sin;
                double ty = r.CenterY * (1.0 - cos) - r.CenterX * sin;
                return new PortableMatrix3x2(cos, sin, -sin, cos, tx, ty);
            }
            case PortableSkewTransform sk:
            {
                double tanX = Math.Tan(sk.AngleX * (Math.PI / 180.0));
                double tanY = Math.Tan(sk.AngleY * (Math.PI / 180.0));
                double tx = -sk.CenterY * tanX;
                double ty = -sk.CenterX * tanY;
                return new PortableMatrix3x2(1.0, tanY, tanX, 1.0, tx, ty);
            }
            case PortableTransformGroup group:
            {
                PortableMatrix3x2 acc = PortableMatrix3x2.Identity;
                for (int i = 0; i < group.Children.Count; i++)
                {
                    PortableMatrix3x2 child = EvaluateTransformObject(group.Children[i], depth + 1);
                    acc = Multiply(acc, child);
                }
                return acc;
            }
            default:
                return PortableMatrix3x2.Identity;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static PortableMatrix3x2 Multiply(in PortableMatrix3x2 a, in PortableMatrix3x2 b) => new(
        a.M11 * b.M11 + a.M12 * b.M21,
        a.M11 * b.M12 + a.M12 * b.M22,
        a.M21 * b.M11 + a.M22 * b.M21,
        a.M21 * b.M12 + a.M22 * b.M22,
        a.OffsetX * b.M11 + a.OffsetY * b.M21 + b.OffsetX,
        a.OffsetX * b.M12 + a.OffsetY * b.M22 + b.OffsetY);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SanitizeFloat(double value, float fallback)
        => double.IsFinite(value) ? (float)value : fallback;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ApproxEqual(float a, float b) => MathF.Abs(a - b) <= FloatEpsilon;

    private sealed class RetainedVisualNode
    {
        public RetainedVisualNode(object visual, uint visualId, ulong userTag, LibreWpfVisualKind kind)
        {
            Visual = visual;
            VisualId = visualId;
            UserTag = userTag;
            Kind = kind;
            Opacity = 1f;
            Visible = true;
            HitTestVisible = true;
            M11 = 1f;
            M22 = 1f;
            ContentDirty = true;
        }

        public object Visual { get; }
        public uint VisualId { get; }
        public ulong UserTag { get; }
        public LibreWpfVisualKind Kind { get; private set; }
        public uint LastSeenGeneration { get; set; }

        public bool HasEmittedBounds;
        public float BoundsX, BoundsY, BoundsWidth, BoundsHeight;
        public float M11, M12, M21, M22, M31, M32;
        public float Opacity;
        public bool Visible;
        public bool HitTestVisible;

        public bool HasClip;
        public float ClipX, ClipY, ClipW, ClipH, ClipRx, ClipRy;
        public ulong ClipGeometryHandle;

        public object? LastEffectObject;
        public object? LastOpacityMaskObject;
        public float BlurRadius;
        public bool HasDropShadow;
        public float ShadowDx, ShadowDy, ShadowBlur;
        public uint ShadowRgba;

        public bool HasSolidColor;
        public uint SolidColor;

        public bool ContentDirty;
        public bool HasAnimatedContent;
        public bool HasRecordedDrawable;
        public ulong LastSyncedSubtreeVersion;
        public int SubtreeNodeCount = 1;
        public bool SubtreeHasDynamicState = true;
        public object? LastContentObject;
        public PortableRenderDataSnapshot? LastRenderDataSnapshot;

        public readonly List<uint> ChildIds = new();
        public readonly List<int> ChildZIndices = new();
        public IDisposable? Subscription;

        public void OnSourceInvalidated(object? sender, EventArgs e)
        {
            ContentDirty = true;
        }

        public void ResetForKind(LibreWpfVisualKind newKind)
        {
            Kind = newKind;
            HasEmittedBounds = false;
            HasClip = false;
            ClipGeometryHandle = 0UL;
            HasSolidColor = false;
            LastEffectObject = null;
            LastOpacityMaskObject = null;
            HasDropShadow = false;
            BlurRadius = 0f;
            Opacity = 1f;
            Visible = true;
            M11 = 1f; M12 = 0f; M21 = 0f; M22 = 1f; M31 = 0f; M32 = 0f;
            ChildIds.Clear();
            ChildZIndices.Clear();
            ContentDirty = true;
            HasAnimatedContent = false;
            HasRecordedDrawable = false;
            LastSyncedSubtreeVersion = 0UL;
            SubtreeNodeCount = 1;
            SubtreeHasDynamicState = true;
            LastContentObject = null;
            LastRenderDataSnapshot = null;
        }

        public void DisposeSubscription()
        {
            IDisposable? sub = Interlocked.Exchange(ref Subscription, null);
            sub?.Dispose();
        }
    }
}
