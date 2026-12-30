using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FerroUI.Host.Interop;
using LibreWPF.Hosting;

namespace LibreWPF.FerroUI;

/// <summary>
/// High-performance FerroUI retained composition target and <see cref="ILibreWpfDrawingSink"/>.
/// Encodes an entire WPF frame's retained scene updates and 2D draw commands into a single
/// pooled <see cref="FerroSceneWriter"/> (<c>'FHS1'</c>) command ring submitted in one P/Invoke
/// per frame to <c>ferroui-compositor</c> + <c>ferroui-render</c>.
/// </summary>
public sealed class FerroWpfCompositionTarget : ILibreWpfCompositionTarget, ILibreWpfDrawingSink
{
    private readonly FerroCompositor? _compositor;
    private readonly FerroRenderTarget? _target;
    private readonly bool _ownsTarget;
    private readonly FerroSceneWriter _writer;
    private readonly PortableVisualTreeWalker _walker;
    private readonly FerroWpfResourceCache _resources;

    private uint _pixelWidth;
    private uint _pixelHeight;
    private float _scaleFactor;
    private LibreWpfFrameStats _lastFrameStats;
    private bool _disposed;

    public FerroWpfCompositionTarget(
        FerroCompositor compositor,
        FerroRenderTarget target,
        FerroRenderer? renderer,
        uint pixelWidth,
        uint pixelHeight,
        float scaleFactor = 1f,
        bool ownsTarget = true)
    {
        _compositor = compositor ?? throw new ArgumentNullException(nameof(compositor));
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _ownsTarget = ownsTarget;
        _writer = new FerroSceneWriter();
        _walker = new PortableVisualTreeWalker();
        _resources = new FerroWpfResourceCache(renderer);
        _pixelWidth = pixelWidth;
        _pixelHeight = pixelHeight;
        _scaleFactor = scaleFactor > 0f ? scaleFactor : 1f;
    }

    private FerroWpfCompositionTarget(uint pixelWidth, uint pixelHeight, float scaleFactor)
    {
        _compositor = null;
        _target = null;
        _ownsTarget = false;
        _writer = new FerroSceneWriter();
        _walker = new PortableVisualTreeWalker();
        _resources = new FerroWpfResourceCache(renderer: null);
        _pixelWidth = pixelWidth;
        _pixelHeight = pixelHeight;
        _scaleFactor = scaleFactor > 0f ? scaleFactor : 1f;
    }

    /// <summary>
    /// Creates an offline <c>'FHS1'</c> command-ring recording target without requiring the native
    /// library. Ideal for deterministic scene-ring inspection and unit testing.
    /// </summary>
    public static FerroWpfCompositionTarget CreateRecordingTarget(
        uint width = 800,
        uint height = 600,
        float scale = 1f)
        => new(width, height, scale);

    public ILibreWpfDrawingSink DrawingSink => this;

    public FerroSceneWriter SceneWriter => _writer;

    public PortableVisualTreeWalker VisualTreeWalker => _walker;

    public FerroWpfResourceCache ResourceCache => _resources;

    public FerroRenderTarget? NativeRenderTarget => _target;

    public bool HasNativeTarget => _compositor is not null && _target is not null && !_target.IsDisposed;

    public uint PixelWidth => _pixelWidth;

    public uint PixelHeight => _pixelHeight;

    public float ScaleFactor => _scaleFactor;

    public LibreWpfFrameStats LastFrameStats => _lastFrameStats;

    /// <summary>Number of encoded <c>'FHS1'</c> commands buffered since the last submit/reset.</summary>
    public uint PendingCommandCount => _writer.CommandCount;

    /// <summary>Total encoded bytes (including the 16-byte <c>'FHS1'</c> header) currently buffered.</summary>
    public int PendingRingBytes => _writer.WrittenBytes;

    /// <summary>Returns a zero-copy view of the currently buffered <c>'FHS1'</c> ring buffer.</summary>
    public ReadOnlySpan<byte> GetWrittenRingSpan()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _writer.GetWrittenSpan();
    }

    /// <summary>Copies the currently buffered <c>'FHS1'</c> ring buffer into a newly allocated array.</summary>
    public byte[] CopyWrittenRing() => GetWrittenRingSpan().ToArray();

    /// <summary>Discards any unflushed commands in the command ring without submitting them.</summary>
    public void ResetRing()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _writer.Reset();
    }

    public void Resize(uint width, uint height, float scale = 1f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _pixelWidth = width;
        _pixelHeight = height;
        _scaleFactor = scale > 0f && float.IsFinite(scale) ? scale : 1f;
        if (_target is not null && !_target.IsDisposed)
        {
            _target.Resize(Math.Max(1u, width), Math.Max(1u, height), _scaleFactor);
        }
    }

    /// <summary>
    /// Attaches, rebinds, or detaches (<see cref="FerroHostRawWindowKind.None"/>) an external
    /// mobile/browser surface handle via Host C-ABI v1.3 slot 65 while preserving the retained visual tree.
    /// </summary>
    public void SetRawHandle(in FerroHostRawHandles rawHandles, uint width, uint height, float scale = 1f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        uint w = Math.Max(1u, width);
        uint h = Math.Max(1u, height);
        float s = scale > 0f && float.IsFinite(scale) ? scale : 1f;
        _pixelWidth = w;
        _pixelHeight = h;
        _scaleFactor = s;
        if (_target is not null && !_target.IsDisposed)
        {
            _target.SetRawHandle(
                rawHandles.WindowKind == FerroHostRawWindowKind.None ? null : rawHandles,
                w,
                h,
                s);
        }
    }

    public uint SyncVisualTree(object? rootVisual)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _walker.SyncTree(rootVisual, this, _resources);
    }

    public uint SyncVisualTree(object? rootVisual, ReadOnlySpan<PortableOverlayVisual> overlays)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _walker.SyncTree(rootVisual, this, _resources, overlays);
    }

    public bool TryResolveVisualById(uint visualId, out object? sourceVisual)
        => _walker.TryResolveVisualById(visualId, out sourceVisual);

    public bool TryResolveVisualByTag(ulong userTag, out object? sourceVisual)
        => _walker.TryResolveVisualByTag(userTag, out sourceVisual);

    /// <summary>
    /// Submits all buffered <c>'FHS1'</c> scene/draw commands in a single native P/Invoke
    /// and renders the frame via <c>ferroui-compositor</c>.
    /// </summary>
    public LibreWpfFrameStats SubmitAndRender(double timestampSec)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_compositor is null || _target is null)
        {
            uint ops = _writer.CommandCount;
            _writer.CommitAndRender(timestampSec);
            _lastFrameStats = new LibreWpfFrameStats(
                DirtyRectCount: ops > 0 ? 1u : 0u,
                VisualsRendered: (uint)_walker.RetainedVisualCount,
                VisualsCulled: 0u,
                DrawOpsExecuted: ops,
                FrameTimeUs: 0UL,
                ActiveAnimations: 0u,
                FullRedraw: false);
            return _lastFrameStats;
        }

        FerroHostFrameStats nativeStats = _writer.FlushAndRender(_compositor, _target, timestampSec);
        _resources.OnFrameCompleted();
        _resources.DrainPendingRetirements();

        _lastFrameStats = new LibreWpfFrameStats(
            nativeStats.DirtyRectCount,
            nativeStats.VisualsRendered,
            nativeStats.VisualsCulled,
            nativeStats.DrawOpsExecuted,
            nativeStats.FrameTimeUs,
            nativeStats.ActiveAnimations,
            nativeStats.FullRedraw != 0u);
        return _lastFrameStats;
    }

    /// <summary>
    /// Performs native front-to-back hit-testing in logical coordinates and maps each hit's
    /// <c>UserTag</c>/<c>VisualId</c> back to the retained WPF source visual in O(1).
    /// </summary>
    public int HitTestPoint(float x, float y, Span<LibreWpfHitTestResult> results)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_target is null || _target.IsDisposed)
        {
            return 0;
        }

        int cap = results.Length;
        Span<FerroHostHitResult> nativeHits = cap <= 64
            ? stackalloc FerroHostHitResult[Math.Max(cap, 1)]
            : new FerroHostHitResult[cap];

        int count = _target.HitTestPoint(x, y, cap > 0 ? nativeHits[..cap] : Span<FerroHostHitResult>.Empty);
        int toCopy = Math.Min(count, cap);

        for (int i = 0; i < toCopy; i++)
        {
            ref readonly FerroHostHitResult hit = ref nativeHits[i];
            if (!_walker.TryResolveVisualByTag(hit.UserTag, out object? sourceVisual))
            {
                _walker.TryResolveVisualById(hit.VisualId, out sourceVisual);
            }

            results[i] = new LibreWpfHitTestResult(
                hit.VisualId,
                hit.UserTag,
                hit.LocalX,
                hit.LocalY,
                sourceVisual);
        }

        return count;
    }

    public void StartScalarAnimation(
        uint visualId,
        LibreWpfAnimationProperty property,
        float from,
        float to,
        double durationSec,
        LibreWpfEasingKind easing = LibreWpfEasingKind.Linear)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_compositor is null || _target is null)
        {
            throw new InvalidOperationException("Cannot start native animation on a recording-only composition target.");
        }

        _compositor.StartScalarAnimation(
            _target,
            visualId,
            (FerroHostAnimProperty)(uint)property,
            from,
            to,
            durationSec,
            (FerroHostEasingKind)(uint)easing);
    }

    public void StartSpringAnimation(
        uint visualId,
        LibreWpfAnimationProperty property,
        float from,
        float to,
        float initialVelocity,
        float stiffness,
        float damping,
        float mass = 1f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_compositor is null || _target is null)
        {
            throw new InvalidOperationException("Cannot start native spring animation on a recording-only composition target.");
        }

        _compositor.StartSpringAnimation(
            _target,
            visualId,
            (FerroHostAnimProperty)(uint)property,
            from,
            to,
            initialVelocity,
            stiffness,
            damping,
            mass);
    }

    public void StopAnimation(
        uint visualId,
        LibreWpfAnimationProperty property = LibreWpfAnimationProperty.All)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_compositor is null || _target is null)
        {
            return;
        }

        _compositor.StopAnimation(_target, visualId, (FerroHostAnimProperty)(uint)property);
    }

    public bool TryReadPixelsRgba(Span<byte> destination, out uint width, out uint height, out uint stride)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_target is null || _target.IsDisposed)
        {
            width = height = stride = 0u;
            return false;
        }

        return _target.TryReadPixelsRgba(destination, out width, out height, out stride);
    }

    public byte[] ReadPixelsRgba(out uint width, out uint height, out uint stride)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_target is null || _target.IsDisposed)
        {
            width = height = stride = 0u;
            return Array.Empty<byte>();
        }

        return _target.ReadPixelsRgba(out width, out height, out stride);
    }

    public bool TryEncodePng(Span<byte> destination, out int bytesWritten)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_target is null || _target.IsDisposed)
        {
            bytesWritten = 0;
            return false;
        }

        return _target.TryEncodePng(destination, out bytesWritten);
    }

    public byte[] EncodePng()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_target is null || _target.IsDisposed)
        {
            return Array.Empty<byte>();
        }

        return _target.EncodePng();
    }

    // ========================================================================
    // ILibreWpfDrawingSink -> Pooled 'FHS1' FerroSceneWriter Direct Forwarding
    // ========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CreateVisual(uint visualId, LibreWpfVisualKind kind = LibreWpfVisualKind.DrawList)
        => _writer.CreateVisual(visualId, (FerroHostVisualKind)(uint)kind);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DestroyVisual(uint visualId) => _writer.DestroyVisual(visualId);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetRootVisual(uint visualId) => _writer.SetRoot(visualId);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearChildren(uint parentId) => _writer.ClearChildren(parentId);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddChild(uint parentId, uint childId, int zIndex = 0) => _writer.AddChild(parentId, childId, zIndex);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RemoveChild(uint parentId, uint childId) => _writer.RemoveChild(parentId, childId);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetBounds(uint visualId, float x, float y, float width, float height)
        => _writer.SetBounds(visualId, x, y, width, height);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetTransform(uint visualId, float m11, float m12, float m21, float m22, float m31, float m32)
        => _writer.SetTransform(visualId, m11, m12, m21, m22, m31, m32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetOpacity(uint visualId, float opacity) => _writer.SetOpacity(visualId, opacity);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetVisible(uint visualId, bool visible) => _writer.SetVisible(visualId, visible);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetClipRect(uint visualId, float x, float y, float width, float height, float rx = 0f, float ry = 0f)
        => _writer.SetClipRect(visualId, x, y, width, height, rx, ry);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearClipRect(uint visualId) => _writer.ClearClipRect(visualId);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetClipGeometry(uint visualId, ulong geometryHandle) => _writer.SetClipGeometry(visualId, geometryHandle);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearClipGeometry(uint visualId) => _writer.ClearClipGeometry(visualId);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetSolidColor(uint visualId, uint rgba8) => _writer.SetSolidColor(visualId, rgba8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetTag(uint visualId, ulong userTag) => _writer.SetTag(visualId, userTag);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetHitTestVisible(uint visualId, bool hitTestVisible) => _writer.SetHitTestVisible(visualId, hitTestVisible);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetBlurEffect(uint visualId, float radius) => _writer.SetBlurEffect(visualId, radius);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetDropShadow(uint visualId, float dx, float dy, float blur, uint rgba8)
        => _writer.SetDropShadow(visualId, dx, dy, blur, rgba8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetClearColor(uint rgba8) => _writer.SetClearColor(rgba8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void BeginDrawList(uint visualId) => _writer.BeginDrawList(visualId);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EndDrawList() => _writer.EndDrawList();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawClear(uint rgba8) => _writer.DrawClear(rgba8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawRectangle(
        float x,
        float y,
        float width,
        float height,
        uint fillRgba8,
        uint strokeRgba8 = 0u,
        float strokeWidth = 0f,
        float radiusX = 0f,
        float radiusY = 0f)
        => _writer.DrawRect(x, y, width, height, radiusX, radiusY, fillRgba8, strokeRgba8, strokeWidth);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawEllipse(
        float cx,
        float cy,
        float rx,
        float ry,
        uint fillRgba8,
        uint strokeRgba8 = 0u,
        float strokeWidth = 0f)
        => _writer.DrawEllipse(cx, cy, rx, ry, fillRgba8, strokeRgba8, strokeWidth);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawLine(
        float x1,
        float y1,
        float x2,
        float y2,
        uint strokeRgba8,
        float strokeWidth,
        LibreWpfLineCap cap = LibreWpfLineCap.Flat)
        => _writer.DrawLine(x1, y1, x2, y2, strokeRgba8, strokeWidth, (FerroHostLineCap)(uint)cap);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawGeometry(ulong geometryHandle, uint fillRgba8 = 0u, uint strokeRgba8 = 0u, float strokeWidth = 0f)
        => _writer.DrawGeometry(geometryHandle, fillRgba8, strokeRgba8, strokeWidth);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawBitmap(
        ulong bitmapHandle,
        float srcX,
        float srcY,
        float srcWidth,
        float srcHeight,
        float dstX,
        float dstY,
        float dstWidth,
        float dstHeight,
        float opacity = 1f)
        => _writer.DrawBitmap(bitmapHandle, srcX, srcY, srcWidth, srcHeight, dstX, dstY, dstWidth, dstHeight, opacity);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawText(
        float x,
        float y,
        ReadOnlySpan<char> text,
        float fontSize,
        uint rgba8,
        float maxWidth = 0f,
        ReadOnlySpan<char> fontFamily = default,
        uint weight = 400u,
        uint slant = 0u)
        => _writer.DrawText(x, y, text, fontSize, rgba8, maxWidth, fontFamily, weight, slant);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawGlyphRun(ulong glyphRunHandle, float x, float y, uint rgba8)
        => _writer.DrawGlyphRun(glyphRunHandle, x, y, rgba8);

    public void DrawPositionedGlyphs(
        ulong fontHandle,
        float fontSize,
        float baselineX,
        float baselineY,
        uint rgba8,
        ReadOnlySpan<ushort> glyphIds,
        ReadOnlySpan<float> advances = default,
        ReadOnlySpan<float> offsetsXy = default)
        => _writer.DrawPositionedGlyphs(fontHandle, fontSize, baselineX, baselineY, rgba8, glyphIds, advances, offsetsXy);

    public void DrawPolyline(
        ReadOnlySpan<float> xyPoints,
        uint strokeRgba8,
        float strokeWidth,
        LibreWpfLineCap cap = LibreWpfLineCap.Flat,
        uint join = 0u,
        bool closed = false)
        => _writer.DrawPolyline(
            xyPoints,
            strokeRgba8,
            strokeWidth,
            (FerroHostLineCap)(uint)cap,
            (FerroHostLineJoin)join,
            closed);

    public void DrawLinearGradientRectangle(
        float x,
        float y,
        float width,
        float height,
        float radiusX,
        float radiusY,
        float x0,
        float y0,
        float x1,
        float y1,
        ReadOnlySpan<LibreWpfGradientStop> stops)
    {
        // Both structs have identical sequential layout: [float Offset, uint Rgba8] (8 bytes).
        ReadOnlySpan<FerroHostGradientStop> nativeStops =
            MemoryMarshal.Cast<LibreWpfGradientStop, FerroHostGradientStop>(stops);
        _writer.DrawLinearGradientRect(x, y, width, height, radiusX, radiusY, x0, y0, x1, y1, nativeStops);
    }

    public void DrawRadialGradientRectangle(
        float x,
        float y,
        float width,
        float height,
        float radiusX,
        float radiusY,
        float centerX,
        float centerY,
        float originX,
        float originY,
        float gradRadiusX,
        float gradRadiusY,
        ReadOnlySpan<LibreWpfGradientStop> stops,
        uint spread = 0u)
    {
        ReadOnlySpan<FerroHostGradientStop> nativeStops =
            MemoryMarshal.Cast<LibreWpfGradientStop, FerroHostGradientStop>(stops);
        _writer.DrawRadialGradientRect(
            x, y, width, height, radiusX, radiusY,
            centerX, centerY, originX, originY, gradRadiusX, gradRadiusY,
            nativeStops, (FerroHostGradientSpread)spread);
    }

    public void DrawLinearGradientGeometry(
        ulong geometryHandle,
        float x0,
        float y0,
        float x1,
        float y1,
        ReadOnlySpan<LibreWpfGradientStop> stops,
        uint spread = 0u)
    {
        ReadOnlySpan<FerroHostGradientStop> nativeStops =
            MemoryMarshal.Cast<LibreWpfGradientStop, FerroHostGradientStop>(stops);
        _writer.DrawLinearGradientGeometry(geometryHandle, x0, y0, x1, y1, nativeStops, (FerroHostGradientSpread)spread);
    }

    public void DrawRadialGradientGeometry(
        ulong geometryHandle,
        float centerX,
        float centerY,
        float originX,
        float originY,
        float gradRadiusX,
        float gradRadiusY,
        ReadOnlySpan<LibreWpfGradientStop> stops,
        uint spread = 0u)
    {
        ReadOnlySpan<FerroHostGradientStop> nativeStops =
            MemoryMarshal.Cast<LibreWpfGradientStop, FerroHostGradientStop>(stops);
        _writer.DrawRadialGradientGeometry(
            geometryHandle, centerX, centerY, originX, originY, gradRadiusX, gradRadiusY,
            nativeStops, (FerroHostGradientSpread)spread);
    }

    public void DrawStrokeGeometryExt(
        ulong geometryHandle,
        uint strokeRgba8,
        float strokeWidth,
        LibreWpfLineCap cap,
        uint join,
        float miterLimit,
        float dashOffset,
        ReadOnlySpan<float> dashes)
        => _writer.DrawStrokeGeometryExt(
            geometryHandle, strokeRgba8, strokeWidth,
            (FerroHostLineCap)(uint)cap, (FerroHostLineJoin)join, miterLimit, dashOffset, dashes);

    public void DrawRoundedRectExt(
        float x,
        float y,
        float width,
        float height,
        float topLeftRadius,
        float topRightRadius,
        float bottomRightRadius,
        float bottomLeftRadius,
        uint fillRgba8,
        uint strokeRgba8,
        float strokeWidth,
        LibreWpfLineCap cap,
        uint join,
        float miterLimit,
        float dashOffset,
        ReadOnlySpan<float> dashes)
        => _writer.DrawRoundedRectExt(
            x, y, width, height,
            topLeftRadius, topRightRadius, bottomRightRadius, bottomLeftRadius,
            fillRgba8, strokeRgba8, strokeWidth,
            (FerroHostLineCap)(uint)cap, (FerroHostLineJoin)join, miterLimit, dashOffset, dashes);

    public void DrawUiQuads(ReadOnlySpan<LibreWpfHostUiQuad> quads)
    {
        // Zero-copy cast: both structs are 120-byte sequential layouts matching UiQuad bit-for-bit.
        ReadOnlySpan<FerroHostUiQuad> nativeQuads =
            MemoryMarshal.Cast<LibreWpfHostUiQuad, FerroHostUiQuad>(quads);
        _writer.DrawUiQuads(nativeQuads);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushClipRect(float x, float y, float width, float height, float rx = 0f, float ry = 0f)
        => _writer.PushClipRect(x, y, width, height, rx, ry);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushClipGeometry(ulong geometryHandle) => _writer.PushClipGeometry(geometryHandle);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushTransform(float m11, float m12, float m21, float m22, float m31, float m32)
        => _writer.PushTransform(m11, m12, m21, m22, m31, m32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushOpacity(float opacity) => _writer.PushOpacity(opacity);

    public void PushOpacityMaskGradient(
        float boundsX,
        float boundsY,
        float boundsWidth,
        float boundsHeight,
        float x0,
        float y0,
        float x1,
        float y1,
        ReadOnlySpan<LibreWpfGradientStop> stops,
        uint spread = 0u)
    {
        ReadOnlySpan<FerroHostGradientStop> nativeStops =
            MemoryMarshal.Cast<LibreWpfGradientStop, FerroHostGradientStop>(stops);
        _writer.PushOpacityMaskGradient(
            boundsX, boundsY, boundsWidth, boundsHeight,
            x0, y0, x1, y1, nativeStops, (FerroHostGradientSpread)spread);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushOpacityMaskBitmap(
        ulong bitmapHandle,
        float boundsX,
        float boundsY,
        float boundsWidth,
        float boundsHeight,
        float opacity = 1f)
        => _writer.PushOpacityMaskBitmap(bitmapHandle, boundsX, boundsY, boundsWidth, boundsHeight, opacity);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushBlendMode(LibreWpfBlendMode blendMode)
        => _writer.PushBlendMode((FerroHostBlendMode)(uint)blendMode);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Pop(uint count = 1u) => _writer.Pop(count);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _walker.Dispose();
        _resources.Dispose();
        _writer.Dispose();
        if (_ownsTarget)
        {
            _target?.Dispose();
        }
    }
}
