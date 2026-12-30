using ProGPU.Wpf.Interop;

namespace LibreWPF.Hosting;

/// <summary>
/// Pluggable windowing, rendering, and retained-compositor backend provider contract.
/// Implemented by standalone backends (such as FerroUI) and legacy ProGPU adapters.
/// </summary>
public interface ILibreWpfBackendProvider
{
    string Name { get; }

    LibreWpfBackendKind Kind { get; }

    /// <summary>
    /// Selection priority when <see cref="LibreWpfBackendKind.Auto"/> is requested (higher wins).
    /// </summary>
    int Priority => 0;

    /// <summary>
    /// Whether this provider's underlying runtime/native binary is available in the current process.
    /// </summary>
    bool IsAvailable { get; }

    LibreWpfBackendCapabilities Capabilities { get; }

    void Initialize(LibreWpfHostOptions options);

    ILibreWpfWindowHost CreateWindowHost(
        LibreWpfWindowCreateOptions options,
        LibreWpfHostOptions? hostOptions = null);

    ILibreWpfCompositionTarget CreateCompositionTarget(ILibreWpfWindowHost windowHost);

    ILibreWpfCompositionTarget CreateOffscreenCompositionTarget(
        uint width,
        uint height,
        float scale = 1f);

    ILibreWpfDispatcherPump CreateDispatcherPump(LibreWpfHostOptions? hostOptions = null);

    IDisposable RegisterPortableServices(LibreWpfHostOptions? hostOptions = null);
}

/// <summary>
/// Event-loop / dispatcher native input pump abstraction.
/// Bridges OS/headless event loops directly to WPF's <c>Dispatcher.NativeInputPump</c>.
/// </summary>
public interface ILibreWpfDispatcherPump : IDisposable
{
    /// <summary>
    /// Pumps pending platform events once (waiting up to <paramref name="timeoutMs"/> milliseconds)
    /// and returns the number of dispatched events.
    /// </summary>
    int PumpEvents(uint timeoutMs = 0);

    /// <summary>Thread-safe wakeup for a blocked <see cref="PumpEvents"/> call.</summary>
    void Wake();

    /// <summary>Thread-safe posting of an application-defined user event into the pump queue.</summary>
    void PostUserEvent(ulong tag, ulong payload);

    event Action<ulong, ulong>? UserEventReceived;
}

/// <summary>
/// Backend-agnostic top-level or child/popup window host abstraction.
/// </summary>
public interface ILibreWpfWindowHost : IDisposable
{
    IntPtr NativeHandle { get; }

    ulong HostWindowId { get; }

    string Title { get; }

    double Width { get; }

    double Height { get; }

    double ScaleFactor { get; }

    bool IsVisible { get; }

    bool IsEnabled { get; }

    bool IsDisposed { get; }

    LibreWpfWindowState WindowState { get; }

    ILibreWpfCompositionTarget? CompositionTarget { get; }

    object? RootVisual { get; set; }

    void Show();

    void Hide();

    void Close();

    void SetTitle(string title);

    void SetClientSize(double width, double height);

    void SetPosition(int x, int y);

    void SetWindowState(LibreWpfWindowState state);

    void SetBorderStyle(LibreWpfWindowBorderStyle style);

    void SetTopmost(bool topmost);

    void SetEnabled(bool enabled);

    void SetParent(ILibreWpfWindowHost? parent);

    void SetCursor(LibreWpfCursorKind cursor);

    void SetCustomCursorRgba(
        uint width,
        uint height,
        int hotspotX,
        int hotspotY,
        ReadOnlySpan<byte> rgba);

    void SetIconRgba(uint width, uint height, ReadOnlySpan<byte> rgba);

    void SetImeRect(float x, float y, float width, float height);

    void RequestRedraw();

    LibreWpfWindowMetrics GetMetrics();

    LibreWpfRawWindowHandles GetRawHandles();

    int DoEvents(uint timeoutMs = 0);

    event Action<LibreWpfResizeEvent>? Resized;

    event Action<int, int>? Moved;

    event Action<LibreWpfScaleChangedEvent>? ScaleFactorChanged;

    event Action<bool>? FocusedChanged;

    event Action<uint>? CloseRequested;

    event Action<LibreWpfRedrawEvent>? RedrawRequested;

    event Action<LibreWpfWindowState, bool>? WindowStateChanged;

    event Action<LibreWpfHostInputEvent>? InputReceived;

    event Action<LibreWpfImeEvent>? ImeReceived;

    event Action? Destroyed;
}

/// <summary>
/// Reusable retained-scene and 2D draw-list command sink bridging WPF visual trees
/// to ANY compositor backend (FerroUI 'FHS1', ProGPU, software test recorders, etc.).
/// </summary>
public interface ILibreWpfDrawingSink : IDisposable
{
    // Retained visual tree operations
    void CreateVisual(uint visualId, LibreWpfVisualKind kind = LibreWpfVisualKind.DrawList);

    void DestroyVisual(uint visualId);

    void SetRootVisual(uint visualId);

    void ClearChildren(uint parentId);

    void AddChild(uint parentId, uint childId, int zIndex = 0);

    void RemoveChild(uint parentId, uint childId);

    void SetBounds(uint visualId, float x, float y, float width, float height);

    void SetTransform(uint visualId, float m11, float m12, float m21, float m22, float m31, float m32);

    void SetOpacity(uint visualId, float opacity);

    void SetVisible(uint visualId, bool visible);

    void SetClipRect(uint visualId, float x, float y, float width, float height, float rx = 0f, float ry = 0f);

    void ClearClipRect(uint visualId);

    void SetClipGeometry(uint visualId, ulong geometryHandle) { }

    void ClearClipGeometry(uint visualId) { }

    void SetSolidColor(uint visualId, uint rgba8);

    void SetTag(uint visualId, ulong userTag);

    void SetHitTestVisible(uint visualId, bool hitTestVisible);

    void SetBlurEffect(uint visualId, float radius);

    void SetDropShadow(uint visualId, float dx, float dy, float blur, uint rgba8);

    void SetClearColor(uint rgba8);

    // Draw-list 2D operations
    void BeginDrawList(uint visualId);

    void EndDrawList();

    void DrawClear(uint rgba8);

    void DrawRectangle(
        float x,
        float y,
        float width,
        float height,
        uint fillRgba8,
        uint strokeRgba8 = 0u,
        float strokeWidth = 0f,
        float radiusX = 0f,
        float radiusY = 0f);

    void DrawEllipse(
        float cx,
        float cy,
        float rx,
        float ry,
        uint fillRgba8,
        uint strokeRgba8 = 0u,
        float strokeWidth = 0f);

    void DrawLine(
        float x1,
        float y1,
        float x2,
        float y2,
        uint strokeRgba8,
        float strokeWidth,
        LibreWpfLineCap cap = LibreWpfLineCap.Flat);

    void DrawGeometry(
        ulong geometryHandle,
        uint fillRgba8 = 0u,
        uint strokeRgba8 = 0u,
        float strokeWidth = 0f);

    void DrawBitmap(
        ulong bitmapHandle,
        float srcX,
        float srcY,
        float srcWidth,
        float srcHeight,
        float dstX,
        float dstY,
        float dstWidth,
        float dstHeight,
        float opacity = 1f);

    void DrawText(
        float x,
        float y,
        ReadOnlySpan<char> text,
        float fontSize,
        uint rgba8,
        float maxWidth = 0f,
        ReadOnlySpan<char> fontFamily = default,
        uint weight = 400u,
        uint slant = 0u);

    void DrawGlyphRun(ulong glyphRunHandle, float x, float y, uint rgba8);

    void DrawPositionedGlyphs(
        ulong fontHandle,
        float fontSize,
        float baselineX,
        float baselineY,
        uint rgba8,
        ReadOnlySpan<ushort> glyphIds,
        ReadOnlySpan<float> advances = default,
        ReadOnlySpan<float> offsetsXy = default)
    {
    }

    void DrawPolyline(
        ReadOnlySpan<float> xyPoints,
        uint strokeRgba8,
        float strokeWidth,
        LibreWpfLineCap cap = LibreWpfLineCap.Flat,
        uint join = 0u,
        bool closed = false)
    {
    }

    void DrawLinearGradientRectangle(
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
        ReadOnlySpan<LibreWpfGradientStop> stops);

    void DrawRadialGradientRectangle(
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
        if (!stops.IsEmpty)
        {
            DrawRectangle(x, y, width, height, stops[0].Rgba8, 0u, 0f, radiusX, radiusY);
        }
    }

    void DrawLinearGradientGeometry(
        ulong geometryHandle,
        float x0,
        float y0,
        float x1,
        float y1,
        ReadOnlySpan<LibreWpfGradientStop> stops,
        uint spread = 0u)
    {
        if (!stops.IsEmpty)
        {
            DrawGeometry(geometryHandle, stops[0].Rgba8, 0u, 0f);
        }
    }

    void DrawRadialGradientGeometry(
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
        if (!stops.IsEmpty)
        {
            DrawGeometry(geometryHandle, stops[0].Rgba8, 0u, 0f);
        }
    }

    void DrawStrokeGeometryExt(
        ulong geometryHandle,
        uint strokeRgba8,
        float strokeWidth,
        LibreWpfLineCap cap,
        uint join,
        float miterLimit,
        float dashOffset,
        ReadOnlySpan<float> dashes)
        => DrawGeometry(geometryHandle, 0u, strokeRgba8, strokeWidth);

    void DrawRoundedRectExt(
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
        => DrawRectangle(x, y, width, height, fillRgba8, strokeRgba8, strokeWidth, topLeftRadius, topLeftRadius);

    void DrawUiQuads(ReadOnlySpan<LibreWpfHostUiQuad> quads);

    // State stack operations
    void PushClipRect(float x, float y, float width, float height, float rx = 0f, float ry = 0f);

    void PushClipGeometry(ulong geometryHandle);

    void PushTransform(float m11, float m12, float m21, float m22, float m31, float m32);

    void PushOpacity(float opacity);

    void PushOpacityMaskGradient(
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
        => PushOpacity(1f);

    void PushOpacityMaskBitmap(
        ulong bitmapHandle,
        float boundsX,
        float boundsY,
        float boundsWidth,
        float boundsHeight,
        float opacity = 1f)
        => PushOpacity(opacity);

    void PushBlendMode(LibreWpfBlendMode blendMode);

    void Pop(uint count = 1u);
}

/// <summary>
/// Optional resource resolver plugged into <see cref="PortableVisualTreeWalker"/> so backends
/// can upload bitmaps, vector paths, and shaped glyph runs into native handles.
/// </summary>
public interface ILibreWpfResourceResolver
{
    bool TryResolveBitmap(object imageSource, out ulong bitmapHandle, out uint width, out uint height);

    bool TryResolveGeometry(PortableGeometryPath geometryPath, out ulong geometryHandle);

    bool TryResolveGlyphRun(PortableGlyphRun glyphRun, out ulong glyphRunHandle);

    bool TryResolveNativeGlyphRun(PortableNativeGlyphRun glyphRun, out ulong glyphRunHandle)
    {
        glyphRunHandle = 0UL;
        return false;
    }

    bool TryResolveFontForGlyphRun(PortableGlyphRun glyphRun, out ulong fontHandle)
    {
        fontHandle = 0UL;
        return false;
    }

    bool TryResolveFontForNativeGlyphRun(PortableNativeGlyphRun glyphRun, out ulong fontHandle)
    {
        fontHandle = 0UL;
        return false;
    }

    /// <summary>
    /// Uploads or replaces a dynamic straight-RGBA8 bitmap owned by <paramref name="ownerKey"/>
    /// (such as a rasterized <c>Viewport3D</c> or live <c>MediaElement</c> frame), retiring any
    /// previous native bitmap for the same owner after frame completion.
    /// </summary>
    bool TryUploadDynamicRgba(
        object ownerKey,
        uint width,
        uint height,
        ReadOnlySpan<byte> rgba8,
        out ulong bitmapHandle)
    {
        bitmapHandle = 0UL;
        return false;
    }

    /// <summary>
    /// Renders a WPF <c>Visual</c> subtree offscreen into a straight-RGBA8 pixel buffer
    /// (used for <c>VisualBrush</c> 3D material textures and <c>RenderTargetBitmap</c>).
    /// </summary>
    bool TryRenderVisualToRgba(
        object visual,
        uint width,
        uint height,
        Span<byte> rgba8)
    {
        return false;
    }
}

/// <summary>
/// Backend-agnostic composition target owning a retained visual tree, command sink,
/// frame commit/render lifecycle, hit-testing, animations, and pixel readback.
/// </summary>
public interface ILibreWpfCompositionTarget : IDisposable
{
    ILibreWpfDrawingSink DrawingSink { get; }

    uint PixelWidth { get; }

    uint PixelHeight { get; }

    float ScaleFactor { get; }

    LibreWpfFrameStats LastFrameStats { get; }

    void Resize(uint width, uint height, float scale = 1f);

    /// <summary>
    /// Synchronizes a WPF visual tree (via <c>ProGPU.Wpf.Interop</c> portable interfaces)
    /// into this target's retained scene and returns the root visual ID (0 if null).
    /// </summary>
    uint SyncVisualTree(object? rootVisual);

    bool TryResolveVisualById(uint visualId, out object? sourceVisual);

    bool TryResolveVisualByTag(ulong userTag, out object? sourceVisual);

    LibreWpfFrameStats SubmitAndRender(double timestampSec);

    int HitTestPoint(float x, float y, Span<LibreWpfHitTestResult> results);

    void StartScalarAnimation(
        uint visualId,
        LibreWpfAnimationProperty property,
        float from,
        float to,
        double durationSec,
        LibreWpfEasingKind easing = LibreWpfEasingKind.Linear);

    void StartSpringAnimation(
        uint visualId,
        LibreWpfAnimationProperty property,
        float from,
        float to,
        float initialVelocity,
        float stiffness,
        float damping,
        float mass = 1f);

    void StopAnimation(
        uint visualId,
        LibreWpfAnimationProperty property = LibreWpfAnimationProperty.All);

    bool TryReadPixelsRgba(Span<byte> destination, out uint width, out uint height, out uint stride);

    byte[] ReadPixelsRgba(out uint width, out uint height, out uint stride);

    bool TryEncodePng(Span<byte> destination, out int bytesWritten);

    byte[] EncodePng();
}
