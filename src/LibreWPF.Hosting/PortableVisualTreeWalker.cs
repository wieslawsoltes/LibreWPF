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
/// Zero-reflection retained visual-tree synchronizer that walks any WPF visual tree
/// exposed through <c>ProGPU.Wpf.Interop</c> (<c>IPortableVisual*</c> / <c>IPortableDrawing*</c>)
/// and emits minimal incremental updates into any <see cref="ILibreWpfDrawingSink"/>.
/// </summary>
public sealed class PortableVisualTreeWalker : IDisposable
{
    private const float FloatEpsilon = 1e-5f;

    private readonly Dictionary<object, RetainedVisualNode> _nodesByVisual = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<uint, object> _visualById = new();
    private readonly Dictionary<ulong, object> _visualByTag = new();
    private readonly List<RetainedVisualNode> _pruneScratch = new();
    private readonly List<uint> _childIdsScratch = new();

    private uint _nextVisualId = 1;
    private ulong _nextUserTag = 1;
    private uint _syncGeneration;
    private uint _currentRootId;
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
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(sink);

        _syncGeneration++;
        bool forceFull = _forceFullResync;
        _forceFullResync = false;

        if (rootVisual is null)
        {
            if (_currentRootId != 0)
            {
                sink.SetRootVisual(0u);
                _currentRootId = 0;
            }

            PruneStaleVisuals(sink);
            return 0u;
        }

        uint rootId = SyncVisualNode(rootVisual, sink, resourceResolver, forceFull);
        if (rootId != _currentRootId || forceFull)
        {
            sink.SetRootVisual(rootId);
            _currentRootId = rootId;
        }

        PruneStaleVisuals(sink);
        return rootId;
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
        _currentRootId = 0;
    }

    private uint SyncVisualNode(
        object visual,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        bool forceFull)
    {
        bool isSolidFastPath = visual is ILibreWpfVisualMetadataSource meta && meta.TryGetSolidColor(out uint solidRgba);
        bool hasContentSource = visual is IPortableDrawingContentSource or ILibreWpfDirectDrawingContent;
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

        node.LastSeenGeneration = _syncGeneration;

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

        // 1. Bounds (IPortableVisualLayoutStateSource / IPortableVisualBoundsSource)
        ResolveBounds(visual, out float bx, out float by, out float bw, out float bh);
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

        // 2. Visual state (offset, transform, opacity, visibility, clip, effects)
        PortableVisualState? state = null;
        if (visual is IPortableVisualStateSource stateSource &&
            stateSource.TryGetPortableVisualState(out PortableVisualState resolvedState))
        {
            state = resolvedState;
        }

        SyncVisualTransform(node, state, sink, isNew || forceFull);
        SyncVisualOpacityAndVisibility(node, state, sink, isNew || forceFull);
        SyncVisualClip(node, state, sink, isNew || forceFull);
        SyncVisualEffects(node, state, sink, isNew || forceFull);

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
            bool isDirectContent = visual is ILibreWpfDirectDrawingContent;

            bool contentChanged = isNew || forceFull || node.ContentDirty ||
                                  (hasPortableContent && !ReferenceEquals(node.LastContentObject, currentContent));

            if (contentChanged)
            {
                node.ContentDirty = false;
                node.LastContentObject = currentContent;

                sink.BeginDrawList(node.VisualId);
                if (isDirectContent)
                {
                    ((ILibreWpfDirectDrawingContent)visual).RecordDrawCommands(sink, resourceResolver);
                }
                if (hasPortableContent && currentContent is not null)
                {
                    RecordPortableDrawing(currentContent, sink, resourceResolver, depth: 0);
                }
                sink.EndDrawList();
            }
        }

        // 4. Children (IPortableVisualChildrenSource)
        SyncVisualChildren(visual, node, sink, resourceResolver, isNew || forceFull);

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
        ILibreWpfDrawingSink sink,
        bool force)
    {
        bool hasClip = false;
        float cx = 0f, cy = 0f, cw = 0f, ch = 0f, rx = 0f, ry = 0f;

        if (state is not null && state.HasClip && state.Clip is not null &&
            TryExtractClipRect(state.Clip, out cx, out cy, out cw, out ch, out rx, out ry))
        {
            hasClip = true;
        }
        else if (state is not null && state.HasScrollableAreaClip &&
                 !state.ScrollableAreaClip.IsEmpty &&
                 state.ScrollableAreaClip.Width >= 0 && state.ScrollableAreaClip.Height >= 0)
        {
            hasClip = true;
            cx = SanitizeFloat(state.ScrollableAreaClip.X, 0f);
            cy = SanitizeFloat(state.ScrollableAreaClip.Y, 0f);
            cw = SanitizeFloat(state.ScrollableAreaClip.Width, 0f);
            ch = SanitizeFloat(state.ScrollableAreaClip.Height, 0f);
        }

        if (hasClip)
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
    }

    private void SyncVisualEffects(
        RetainedVisualNode node,
        PortableVisualState? state,
        ILibreWpfDrawingSink sink,
        bool force)
    {
        float blurRadius = 0f;
        bool hasShadow = false;
        float shadowDx = 0f, shadowDy = 0f, shadowBlur = 0f;
        uint shadowRgba = 0u;

        object? effectObj = state is not null && state.HasEffect ? state.Effect :
                            state is not null && state.HasBitmapEffect ? state.BitmapEffect : null;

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

    private void SyncVisualChildren(
        object visual,
        RetainedVisualNode node,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver,
        bool force)
    {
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

        // Capture child IDs in a local list (recursion may touch other nodes).
        var newChildIds = new List<uint>(count);
        var newZIndices = new List<int>(count);

        for (int i = 0; i < count; i++)
        {
            if (!childrenSource.TryGetPortableVisualChild(i, out object? child) || child is null)
            {
                continue;
            }

            uint childId = SyncVisualNode(child, sink, resourceResolver, force);
            int zIndex = child is ILibreWpfVisualMetadataSource meta ? meta.ZIndex : 0;
            newChildIds.Add(childId);
            newZIndices.Add(zIndex);
        }

        bool identical = !force && node.ChildIds.Count == newChildIds.Count;
        if (identical)
        {
            for (int i = 0; i < newChildIds.Count; i++)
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

        // Incremental optimization: if only removals occurred, remove specific children;
        // if only additions occurred at the end, add only the new children;
        // otherwise clear & re-add to preserve exact z-order.
        if (!force && IsPrefix(node.ChildIds, node.ChildZIndices, newChildIds, newZIndices))
        {
            for (int i = node.ChildIds.Count; i < newChildIds.Count; i++)
            {
                sink.AddChild(node.VisualId, newChildIds[i], newZIndices[i]);
                node.ChildIds.Add(newChildIds[i]);
                node.ChildZIndices.Add(newZIndices[i]);
            }
            return;
        }

        if (node.ChildIds.Count > 0)
        {
            // Check if newChildIds is a strict subsequence (only removals, same order/z)
            if (!force && TryEmitRemovalsOnly(node, newChildIds, newZIndices, sink))
            {
                return;
            }

            sink.ClearChildren(node.VisualId);
        }

        node.ChildIds.Clear();
        node.ChildZIndices.Clear();
        for (int i = 0; i < newChildIds.Count; i++)
        {
            sink.AddChild(node.VisualId, newChildIds[i], newZIndices[i]);
            node.ChildIds.Add(newChildIds[i]);
            node.ChildZIndices.Add(newZIndices[i]);
        }
    }

    private static bool IsPrefix(List<uint> oldIds, List<int> oldZ, List<uint> newIds, List<int> newZ)
    {
        if (oldIds.Count > newIds.Count)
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
        List<uint> newIds,
        List<int> newZ,
        ILibreWpfDrawingSink sink)
    {
        if (newIds.Count >= node.ChildIds.Count)
        {
            return false;
        }

        int newIdx = 0;
        for (int oldIdx = 0; oldIdx < node.ChildIds.Count && newIdx < newIds.Count; oldIdx++)
        {
            if (node.ChildIds[oldIdx] == newIds[newIdx] && node.ChildZIndices[oldIdx] == newZ[newIdx])
            {
                newIdx++;
            }
        }

        if (newIdx != newIds.Count)
        {
            return false;
        }

        int keepIdx = 0;
        for (int oldIdx = 0; oldIdx < node.ChildIds.Count; oldIdx++)
        {
            if (keepIdx < newIds.Count &&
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
        node.ChildIds.AddRange(newIds);
        node.ChildZIndices.AddRange(newZ);
        return true;
    }

    private void PruneStaleVisuals(ILibreWpfDrawingSink sink)
    {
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

    private static void RecordPortableDrawing(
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
            PortableBrush? fillBrush = null;
            if (geomState.HasBrush && geomState.Brush is IPortableBrushSource brushSrc &&
                brushSrc.TryGetPortableBrush(out PortableBrush resolvedBrush))
            {
                fillBrush = resolvedBrush;
            }

            uint strokeRgba = 0u;
            float strokeWidth = 0f;
            LibreWpfLineCap strokeCap = LibreWpfLineCap.Flat;
            if (geomState.HasPen && geomState.Pen is not null)
            {
                ResolvePen(geomState.Pen, out strokeRgba, out strokeWidth, out strokeCap);
            }

            RecordGeometry(geomState.Geometry, fillBrush, strokeRgba, strokeWidth, strokeCap, sink, resourceResolver);
            return;
        }

        if (drawing is IPortableImageDrawingStateSource imageDrawingSource &&
            imageDrawingSource.TryGetPortableImageDrawingState(out PortableImageDrawingState imageState) &&
            imageState.HasImageSource && imageState.ImageSource is not null &&
            imageState.HasRect && !imageState.Rect.IsEmpty &&
            resourceResolver is not null &&
            resourceResolver.TryResolveBitmap(imageState.ImageSource, out ulong bitmapHandle, out uint bw, out uint bh))
        {
            sink.DrawBitmap(
                bitmapHandle,
                0f, 0f, bw, bh,
                SanitizeFloat(imageState.Rect.X, 0f),
                SanitizeFloat(imageState.Rect.Y, 0f),
                SanitizeFloat(imageState.Rect.Width, 0f),
                SanitizeFloat(imageState.Rect.Height, 0f),
                1f);
            return;
        }

        if (drawing is IPortableGlyphRunDrawingStateSource glyphDrawingSource &&
            glyphDrawingSource.TryGetPortableGlyphRunDrawingState(out PortableGlyphRunDrawingState glyphState) &&
            glyphState.HasGlyphRun && glyphState.GlyphRun is IPortableGlyphRunSource glyphRunSource &&
            glyphRunSource.TryGetPortableGlyphRun(out PortableGlyphRun glyphRun) &&
            resourceResolver is not null &&
            resourceResolver.TryResolveGlyphRun(glyphRun, out ulong glyphHandle))
        {
            uint fgRgba = LibreWpfColor.Black;
            if (glyphState.HasForegroundBrush && glyphState.ForegroundBrush is IPortableBrushSource fgSrc &&
                fgSrc.TryGetPortableBrush(out PortableBrush fgBrush))
            {
                fgRgba = ExtractSolidColorOrFallback(fgBrush);
            }

            sink.DrawGlyphRun(
                glyphHandle,
                SanitizeFloat(glyphRun.BaselineOrigin.X, 0f),
                SanitizeFloat(glyphRun.BaselineOrigin.Y, 0f),
                fgRgba);
        }
    }

    private static void RecordGeometry(
        object geometry,
        PortableBrush? fillBrush,
        uint strokeRgba,
        float strokeWidth,
        LibreWpfLineCap strokeCap,
        ILibreWpfDrawingSink sink,
        ILibreWpfResourceResolver? resourceResolver)
    {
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
                {
                    float x = SanitizeFloat(prim.Rect.X, 0f);
                    float y = SanitizeFloat(prim.Rect.Y, 0f);
                    float w = SanitizeFloat(prim.Rect.Width, 0f);
                    float h = SanitizeFloat(prim.Rect.Height, 0f);
                    float rx = SanitizeFloat(prim.RadiusX, 0f);
                    float ry = SanitizeFloat(prim.RadiusY, 0f);

                    if (fillBrush is not null && fillBrush.Kind == PortableBrushKind.LinearGradient &&
                        fillBrush.GradientStops.Length > 0)
                    {
                        EmitLinearGradientRect(x, y, w, h, rx, ry, fillBrush, sink);
                        if (strokeRgba != 0u && strokeWidth > 0f)
                        {
                            sink.DrawRectangle(x, y, w, h, 0u, strokeRgba, strokeWidth, rx, ry);
                        }
                    }
                    else
                    {
                        uint fillRgba = fillBrush is null ? 0u : ExtractSolidColorOrFallback(fillBrush);
                        sink.DrawRectangle(x, y, w, h, fillRgba, strokeRgba, strokeWidth, rx, ry);
                    }
                    break;
                }
                case PortablePrimitiveGeometryKind.Ellipse:
                {
                    uint fillRgba = fillBrush is null ? 0u : ExtractSolidColorOrFallback(fillBrush);
                    sink.DrawEllipse(
                        SanitizeFloat(prim.Point1.X, 0f),
                        SanitizeFloat(prim.Point1.Y, 0f),
                        SanitizeFloat(prim.RadiusX, 0f),
                        SanitizeFloat(prim.RadiusY, 0f),
                        fillRgba,
                        strokeRgba,
                        strokeWidth);
                    break;
                }
                case PortablePrimitiveGeometryKind.Line:
                {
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
            }

            if (pushedTransform)
            {
                sink.Pop(1u);
            }
            return;
        }

        if (resourceResolver is not null &&
            geometry is IPortableGeometryPathSource pathSource &&
            pathSource.TryGetPortableGeometryPath(out PortableGeometryPath path) &&
            resourceResolver.TryResolveGeometry(path, out ulong geomHandle))
        {
            uint fillRgba = fillBrush is null ? 0u : ExtractSolidColorOrFallback(fillBrush);
            sink.DrawGeometry(geomHandle, fillRgba, strokeRgba, strokeWidth);
        }
    }

    private static void EmitLinearGradientRect(
        float x,
        float y,
        float w,
        float h,
        float rx,
        float ry,
        PortableBrush brush,
        ILibreWpfDrawingSink sink)
    {
        float x0, y0, x1, y1;
        if (brush.MappingMode == PortableBrushMappingMode.RelativeToBoundingBox)
        {
            x0 = x + SanitizeFloat(brush.StartPoint.X, 0f) * w;
            y0 = y + SanitizeFloat(brush.StartPoint.Y, 0f) * h;
            x1 = x + SanitizeFloat(brush.EndPoint.X, 1f) * w;
            y1 = y + SanitizeFloat(brush.EndPoint.Y, 1f) * h;
        }
        else
        {
            x0 = SanitizeFloat(brush.StartPoint.X, 0f);
            y0 = SanitizeFloat(brush.StartPoint.Y, 0f);
            x1 = SanitizeFloat(brush.EndPoint.X, w);
            y1 = SanitizeFloat(brush.EndPoint.Y, h);
        }

        int stopCount = brush.GradientStops.Length;
        Span<LibreWpfGradientStop> stops = stopCount <= 16
            ? stackalloc LibreWpfGradientStop[stopCount]
            : new LibreWpfGradientStop[stopCount];

        for (int i = 0; i < stopCount; i++)
        {
            PortableGradientStop s = brush.GradientStops[i];
            stops[i] = new LibreWpfGradientStop(
                Math.Clamp(SanitizeFloat(s.Offset, 0f), 0f, 1f),
                LibreWpfColor.FromPortableColor(s.Color, brush.Opacity));
        }

        sink.DrawLinearGradientRectangle(x, y, w, h, rx, ry, x0, y0, x1, y1, stops);
    }

    private static void ResolveBounds(object visual, out float x, out float y, out float w, out float h)
    {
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

        if (visual is IPortableVisualLayoutStateSource layoutSource &&
            layoutSource.TryGetPortableVisualLayoutState(out PortableVisualLayoutState ls) &&
            ls.HasRenderSize)
        {
            x = 0f;
            y = 0f;
            w = SanitizeFloat(ls.RenderSize.Width, 0f);
            h = SanitizeFloat(ls.RenderSize.Height, 0f);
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
            prim.Kind == PortablePrimitiveGeometryKind.Rectangle &&
            !prim.Rect.IsEmpty)
        {
            x = SanitizeFloat(prim.Rect.X + prim.Transform.OffsetX, 0f);
            y = SanitizeFloat(prim.Rect.Y + prim.Transform.OffsetY, 0f);
            w = SanitizeFloat(prim.Rect.Width, 0f);
            h = SanitizeFloat(prim.Rect.Height, 0f);
            rx = SanitizeFloat(prim.RadiusX, 0f);
            ry = SanitizeFloat(prim.RadiusY, 0f);
            return true;
        }

        if (clipObj is IPortableDrawingBoundsSource boundsSrc &&
            boundsSrc.TryGetPortableDrawingBounds(out PortableRect rect) &&
            !rect.IsEmpty)
        {
            x = SanitizeFloat(rect.X, 0f);
            y = SanitizeFloat(rect.Y, 0f);
            w = SanitizeFloat(rect.Width, 0f);
            h = SanitizeFloat(rect.Height, 0f);
            return true;
        }

        return false;
    }

    private static void ResolvePen(object penObj, out uint rgba8, out float width, out LibreWpfLineCap cap)
    {
        rgba8 = 0u;
        width = 0f;
        cap = LibreWpfLineCap.Flat;

        if (penObj is IPortablePenSource penSource && penSource.TryGetPortablePen(out PortablePen pen))
        {
            rgba8 = ExtractSolidColorOrFallback(pen.Brush);
            width = SanitizeFloat(pen.Thickness, 0f);
            cap = MapLineCap(pen.StartLineCap);
            return;
        }

        if (penObj is IPortablePenStateSource penStateSource &&
            penStateSource.TryGetPortablePenState(out PortablePenState state))
        {
            if (state.Brush is IPortableBrushSource brushSrc && brushSrc.TryGetPortableBrush(out PortableBrush brush))
            {
                rgba8 = ExtractSolidColorOrFallback(brush);
            }
            width = SanitizeFloat(state.Thickness, 0f);
            cap = MapLineCap(state.StartLineCap);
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

        public float BlurRadius;
        public bool HasDropShadow;
        public float ShadowDx, ShadowDy, ShadowBlur;
        public uint ShadowRgba;

        public bool HasSolidColor;
        public uint SolidColor;

        public bool ContentDirty;
        public object? LastContentObject;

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
            HasSolidColor = false;
            HasDropShadow = false;
            BlurRadius = 0f;
            Opacity = 1f;
            Visible = true;
            M11 = 1f; M12 = 0f; M21 = 0f; M22 = 1f; M31 = 0f; M32 = 0f;
            ChildIds.Clear();
            ChildZIndices.Clear();
            ContentDirty = true;
            LastContentObject = null;
        }

        public void DisposeSubscription()
        {
            IDisposable? sub = Interlocked.Exchange(ref Subscription, null);
            sub?.Dispose();
        }
    }
}
