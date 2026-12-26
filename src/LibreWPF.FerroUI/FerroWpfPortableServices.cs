using System.Runtime.CompilerServices;
using FerroUI.Host.Interop;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;

namespace LibreWPF.FerroUI;

/// <summary>
/// Registers FerroUI-backed portable services (Screens/DisplayMetrics, Clipboard, Text/Font
/// measurement via <c>ferro_host_text_measure_utf8</c>, Geometry combine/hit-test via
/// <c>ferro_host_geometry_*</c>, Bitmap decode/RGBA, Window Activation, and Popup coordination)
/// into <see cref="PortableWpfServiceRegistry"/> with zero ProGPU and zero Silk.NET dependencies.
/// </summary>
public sealed class FerroWpfPortableServices : IDisposable
{
    private readonly FerroWpfBackendProvider _provider;
    private readonly List<IDisposable> _registrations = new();
    private readonly FerroDisplayMetricsSource _displayMetrics;
    private readonly FerroTextFormattingService _textFormatting;
    private readonly FerroGeometryOperationsService _geometryOperations;
    private readonly FerroPopupService _popupService;
    private readonly FerroWindowActivationBridge _windowActivation;
    private bool _clipboardHooked;
    private bool _disposed;

    internal FerroWpfPortableServices(FerroWpfBackendProvider provider)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _displayMetrics = new FerroDisplayMetricsSource(provider);
        _textFormatting = new FerroTextFormattingService(provider);
        _geometryOperations = new FerroGeometryOperationsService(provider);
        _popupService = new FerroPopupService(provider, _displayMetrics);
        _windowActivation = new FerroWindowActivationBridge(provider);
    }

    public FerroDisplayMetricsSource DisplayMetrics => _displayMetrics;

    public FerroTextFormattingService TextFormatting => _textFormatting;

    public FerroGeometryOperationsService GeometryOperations => _geometryOperations;

    public FerroPopupService PopupService => _popupService;

    public FerroWindowActivationBridge WindowActivation => _windowActivation;

    internal void RegisterAll()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 1. Display Metrics / Screens
        _registrations.Add(PortableWpfServiceRegistry.RegisterDisplayMetricsSource(_displayMetrics));

        // 2. Text Measurement / Formatting (ensure default + register override)
        PortableWpfServiceRegistry.EnsureTextFormatting(_textFormatting);
        _registrations.Add(PortableWpfServiceRegistry.RegisterTextFormatting(_textFormatting));

        // 3. Geometry Operations (ensure default + register override)
        PortableWpfServiceRegistry.EnsureGeometryOperations(_geometryOperations);
        _registrations.Add(PortableWpfServiceRegistry.RegisterGeometryOperations(_geometryOperations));

        // 4. Popup Service Coordination
        _registrations.Add(PortableWpfServiceRegistry.RegisterPopupService(_popupService));

        // 5. Clipboard (PresentationCore & WinForms + late registration listener)
        AttachClipboardRegistrars();
        if (!_clipboardHooked)
        {
            _clipboardHooked = true;
            PortableWpfServiceRegistry.ClipboardServiceRegistered += OnClipboardServiceRegistered;
        }

        // 6. Native Input Pump -> Dispatcher.NativeInputPump
        FerroWpfDispatcherPump? sharedPump = _provider.TryGetSharedDispatcherPump();
        if (sharedPump is not null)
        {
            _registrations.Add(sharedPump.BindToPortableDispatcher());
        }
        else
        {
            Action lazyPump = _provider.PumpActiveLoopOnce;
            PortableWpfServiceRegistry.NativeInputPump = lazyPump;
            _registrations.Add(new NativeInputPumpRegistration(lazyPump));
        }

        // 7. PresentationFramework Window Activation callbacks (if already registered)
        _windowActivation.TryBindPresentationFramework();
    }

    /// <summary>
    /// Re-attempts binding of late-initialized PresentationFramework / PresentationCore
    /// registrars (such as after WPF module constructors run).
    /// </summary>
    public void BindFrameworkRegistrars()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AttachClipboardRegistrars();
        _windowActivation.TryBindPresentationFramework();
    }

    private void AttachClipboardRegistrars()
    {
        if (PortableWpfServiceRegistry.TryGetClipboardService(
                PortableWpfServiceKey.PresentationCore,
                out IPortableClipboardServiceRegistrar coreClipboard))
        {
            _registrations.Add(coreClipboard.Register(GetClipboardText, SetClipboardText));
        }

        if (PortableWpfServiceRegistry.TryGetClipboardService(
                PortableWpfServiceKey.WinForms,
                out IPortableClipboardServiceRegistrar formsClipboard))
        {
            _registrations.Add(formsClipboard.Register(GetClipboardText, SetClipboardText));
        }
    }

    private void OnClipboardServiceRegistered(IPortableClipboardServiceRegistrar registrar)
    {
        if (_disposed)
        {
            return;
        }

        _registrations.Add(registrar.Register(GetClipboardText, SetClipboardText));
    }

    private string? GetClipboardText()
    {
        FerroEventLoop? loop = _provider.TryGetOrCreateEventLoop();
        if (loop is null || loop.IsDisposed)
        {
            return null;
        }

        try
        {
            return loop.GetClipboardText();
        }
        catch (FerroHostException)
        {
            return null;
        }
    }

    private void SetClipboardText(string? text)
    {
        FerroEventLoop? loop = _provider.TryGetOrCreateEventLoop();
        if (loop is null || loop.IsDisposed)
        {
            return;
        }

        try
        {
            loop.SetClipboardText(text ?? string.Empty);
        }
        catch (FerroHostException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_clipboardHooked)
        {
            _clipboardHooked = false;
            PortableWpfServiceRegistry.ClipboardServiceRegistered -= OnClipboardServiceRegistered;
        }

        for (int i = _registrations.Count - 1; i >= 0; i--)
        {
            _registrations[i].Dispose();
        }
        _registrations.Clear();
        _popupService.Clear();
        _windowActivation.Dispose();
    }

    private sealed class NativeInputPumpRegistration : IDisposable
    {
        private Action? _pump;

        public NativeInputPumpRegistration(Action pump) => _pump = pump;

        public void Dispose()
        {
            Action? p = Interlocked.Exchange(ref _pump, null);
            if (p is not null && ReferenceEquals(PortableWpfServiceRegistry.NativeInputPump, p))
            {
                PortableWpfServiceRegistry.NativeInputPump = null;
            }
        }
    }
}

/// <summary>
/// <see cref="IPortableDisplayMetricsSource"/> backed by <c>ferro_host_screens_enumerate</c>.
/// </summary>
public sealed class FerroDisplayMetricsSource : IPortableDisplayMetricsSource
{
    private readonly FerroWpfBackendProvider _provider;

    internal FerroDisplayMetricsSource(FerroWpfBackendProvider provider)
    {
        _provider = provider;
    }

    public PortableWpfServiceKey ServiceKey => PortableWpfServiceKey.PresentationFramework;

    public event EventHandler? DisplayMetricsChanged;

    public void NotifyChanged() => DisplayMetricsChanged?.Invoke(this, EventArgs.Empty);

    public bool TryGetDisplayMetrics(out PortableDisplayMetrics metrics)
    {
        metrics = default;
        FerroEventLoop? loop = _provider.TryGetOrCreateEventLoop();
        if (loop is null || loop.IsDisposed)
        {
            return false;
        }

        try
        {
            FerroHostScreenInfo[] screens = loop.EnumerateScreens();
            return TryComputeDisplayMetrics(screens, out metrics);
        }
        catch (FerroHostException)
        {
            return false;
        }
    }

    /// <summary>
    /// Converts raw <see cref="FerroHostScreenInfo"/> entries into logical DIP
    /// <see cref="PortableDisplayMetrics"/> (primary screen, primary work area, virtual screen union).
    /// </summary>
    public static bool TryComputeDisplayMetrics(
        ReadOnlySpan<FerroHostScreenInfo> screens,
        out PortableDisplayMetrics metrics)
    {
        metrics = default;
        if (screens.IsEmpty)
        {
            return false;
        }

        int primaryIndex = 0;
        for (int i = 0; i < screens.Length; i++)
        {
            if (screens[i].IsPrimary != 0u)
            {
                primaryIndex = i;
                break;
            }
        }

        ref readonly FerroHostScreenInfo primary = ref screens[primaryIndex];
        double primaryScale = SanitizeScale(primary.Scaling);
        PortableRect primaryScreen = new(
            primary.BoundsX / primaryScale,
            primary.BoundsY / primaryScale,
            primary.BoundsW / primaryScale,
            primary.BoundsH / primaryScale);

        if (primaryScreen.Width <= 0 || primaryScreen.Height <= 0)
        {
            return false;
        }

        PortableRect primaryWork = primary.WorkW > 0 && primary.WorkH > 0
            ? new PortableRect(
                primary.WorkX / primaryScale,
                primary.WorkY / primaryScale,
                primary.WorkW / primaryScale,
                primary.WorkH / primaryScale)
            : primaryScreen;

        double minX = primaryScreen.X;
        double minY = primaryScreen.Y;
        double maxX = primaryScreen.X + primaryScreen.Width;
        double maxY = primaryScreen.Y + primaryScreen.Height;

        for (int i = 0; i < screens.Length; i++)
        {
            ref readonly FerroHostScreenInfo s = ref screens[i];
            if (s.BoundsW <= 0 || s.BoundsH <= 0)
            {
                continue;
            }

            double scale = SanitizeScale(s.Scaling);
            double sx = s.BoundsX / scale;
            double sy = s.BoundsY / scale;
            double sw = s.BoundsW / scale;
            double sh = s.BoundsH / scale;
            minX = Math.Min(minX, sx);
            minY = Math.Min(minY, sy);
            maxX = Math.Max(maxX, sx + sw);
            maxY = Math.Max(maxY, sy + sh);
        }

        var virtualScreen = new PortableRect(minX, minY, maxX - minX, maxY - minY);
        metrics = new PortableDisplayMetrics(primaryScreen, primaryWork, virtualScreen);
        return true;
    }

    private static double SanitizeScale(float scaling)
        => float.IsFinite(scaling) && scaling > 0f && scaling <= 8f ? scaling : 1.0;
}

/// <summary>
/// <see cref="IPortableTextFormatting"/> backed by <c>ferro_host_text_measure_utf8</c>
/// (with deterministic fallback measurement when the native renderer is not loaded).
/// </summary>
public sealed class FerroTextFormattingService : IPortableTextFormatting
{
    private readonly FerroWpfBackendProvider _provider;

    internal FerroTextFormattingService(FerroWpfBackendProvider provider)
    {
        _provider = provider;
    }

    public LibreWpfTextMetrics MeasureText(
        ReadOnlySpan<char> text,
        float fontSize,
        ReadOnlySpan<char> family = default,
        uint weight = 400u,
        uint slant = 0u,
        float maxWidth = 0f)
    {
        float safeSize = float.IsFinite(fontSize) && fontSize > 0f ? fontSize : 12f;
        FerroRenderer? renderer = _provider.TryGetOrCreateRenderer();
        if (renderer is not null && !renderer.IsDisposed)
        {
            try
            {
                FerroHostTextMetrics m = renderer.MeasureText(text, safeSize, family, weight, slant, maxWidth);
                return new LibreWpfTextMetrics(m.Width, m.Height, m.Ascent, m.Descent, m.LineHeight, m.LineCount);
            }
            catch (FerroHostException)
            {
            }
        }

        // Deterministic offline fallback metrics when native library isn't present.
        float charAdvance = safeSize * 0.6f;
        float width = text.Length * charAdvance;
        float lineHeight = safeSize * 1.2f;
        uint lines = 1u;
        if (maxWidth > 0f && width > maxWidth)
        {
            lines = (uint)Math.Max(1, Math.Ceiling(width / maxWidth));
            width = maxWidth;
        }
        return new LibreWpfTextMetrics(
            width,
            lineHeight * lines,
            safeSize * 0.8f,
            safeSize * 0.2f,
            lineHeight,
            lines);
    }

    public IPortableTextParagraph Format(in PortableTextParagraphRequest request)
    {
        ReadOnlySpan<char> text = request.Text.Span;
        float fontSize = float.IsFinite(request.FontSize) && request.FontSize > 0f ? request.FontSize : 12f;
        float maxWidth = float.IsFinite(request.MaximumWidth) && request.MaximumWidth > 0f ? request.MaximumWidth : 0f;

        LibreWpfTextMetrics measured = MeasureText(text, fontSize, maxWidth: maxWidth);
        float lineHeight = float.IsFinite(request.LineHeight) && request.LineHeight > 0f
            ? request.LineHeight
            : (measured.LineHeight > 0f ? measured.LineHeight : fontSize * 1.2f);

        int len = text.Length;
        var glyphs = new PortableTextGlyph[len];
        float avgAdvance = len > 0 && measured.Width > 0f
            ? measured.Width / len
            : fontSize * 0.6f;

        float x = 0f;
        for (int i = 0; i < len; i++)
        {
            glyphs[i] = new PortableTextGlyph(
                GlyphId: text[i],
                Cluster: i,
                ClusterEnd: i + 1,
                X: x,
                Y: 0f,
                Advance: avgAdvance,
                BidiLevel: request.RightToLeft ? (sbyte)1 : (sbyte)0);
            x += avgAdvance;
        }

        var lines = new[]
        {
            new PortableTextLineInfo(
                GlyphStart: 0,
                GlyphCount: len,
                InputStart: 0,
                InputEnd: len,
                Width: measured.Width,
                Y: 0f,
                Height: lineHeight),
        };

        return new FerroTextParagraph(glyphs, lines);
    }

    private sealed class FerroTextParagraph : IPortableTextParagraph
    {
        private readonly PortableTextGlyph[] _glyphs;
        private readonly PortableTextLineInfo[] _lines;

        public FerroTextParagraph(PortableTextGlyph[] glyphs, PortableTextLineInfo[] lines)
        {
            _glyphs = glyphs;
            _lines = lines;
        }

        public ReadOnlyMemory<PortableTextGlyph> Glyphs => _glyphs;

        public ReadOnlyMemory<PortableTextLineInfo> Lines => _lines;

        public PortableTextHit HitTest(int lineIndex, float distance)
        {
            if ((uint)lineIndex >= (uint)_lines.Length || _glyphs.Length == 0)
            {
                return new PortableTextHit(0, false);
            }

            if (distance <= 0f)
            {
                return new PortableTextHit(0, false);
            }

            for (int i = 0; i < _glyphs.Length; i++)
            {
                PortableTextGlyph g = _glyphs[i];
                if (distance < g.X + g.Advance)
                {
                    bool trailing = distance >= g.X + g.Advance * 0.5f;
                    return new PortableTextHit(g.Cluster, trailing);
                }
            }

            return new PortableTextHit(_glyphs[^1].Cluster, true);
        }

        public float GetCaretDistance(int lineIndex, PortableTextHit hit)
        {
            if ((uint)lineIndex >= (uint)_lines.Length || _glyphs.Length == 0)
            {
                return 0f;
            }

            int idx = Math.Clamp(hit.Position, 0, _glyphs.Length - 1);
            PortableTextGlyph g = _glyphs[idx];
            return hit.Trailing ? g.X + g.Advance : g.X;
        }

        public int GetNextLogicalCaret(int lineIndex, int position, bool previous)
        {
            int max = _glyphs.Length;
            return previous
                ? Math.Max(0, position - 1)
                : Math.Min(max, position + 1);
        }

        public int GetSelection(int lineIndex, int start, int end, Span<PortableRect> rectangles)
        {
            if ((uint)lineIndex >= (uint)_lines.Length || start >= end || rectangles.IsEmpty)
            {
                return 0;
            }

            float left = GetCaretDistance(lineIndex, new PortableTextHit(start, false));
            float right = end >= _glyphs.Length
                ? _lines[lineIndex].Width
                : GetCaretDistance(lineIndex, new PortableTextHit(end, false));

            rectangles[0] = new PortableRect(left, _lines[lineIndex].Y, Math.Max(0f, right - left), _lines[lineIndex].Height);
            return 1;
        }
    }
}

/// <summary>
/// <see cref="IPortableGeometryOperations"/> backed by <c>ferro_host_geometry_*</c>
/// (<c>geometry_create_path</c>, <c>geometry_combine</c>, <c>geometry_hit_test</c>,
/// <c>geometry_get_bounds</c>).
/// </summary>
public sealed class FerroGeometryOperationsService : IPortableGeometryOperations
{
    private readonly FerroWpfBackendProvider _provider;

    internal FerroGeometryOperationsService(FerroWpfBackendProvider provider)
    {
        _provider = provider;
    }

    public PortableRect GetBounds(PortableGeometryOperand geometry, PortableMatrix3x2 worldTransform, bool skipHollows)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        FerroRenderer? renderer = _provider.TryGetOrCreateRenderer();
        if (renderer is not null && !renderer.IsDisposed)
        {
            using FerroGeometry? native = BuildOperandGeometry(renderer, geometry, worldTransform);
            if (native is not null)
            {
                FerroHostRectF b = native.GetBounds();
                return new PortableRect(b.X, b.Y, b.Width, b.Height);
            }
        }

        return ComputeFallbackBounds(geometry, worldTransform);
    }

    public bool FillContains(PortableGeometryOperand geometry, PortablePoint point, double tolerance, bool relativeTolerance)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        FerroRenderer? renderer = _provider.TryGetOrCreateRenderer();
        if (renderer is not null && !renderer.IsDisposed)
        {
            using FerroGeometry? native = BuildOperandGeometry(renderer, geometry, PortableMatrix3x2.Identity);
            if (native is not null)
            {
                return native.HitTest((float)point.X, (float)point.Y, strokeWidth: 0f);
            }
        }

        PortableRect bounds = ComputeFallbackBounds(geometry, PortableMatrix3x2.Identity);
        return !bounds.IsEmpty &&
               point.X >= bounds.X && point.X <= bounds.X + bounds.Width &&
               point.Y >= bounds.Y && point.Y <= bounds.Y + bounds.Height;
    }

    public bool StrokeContains(
        PortableGeometryOperand geometry,
        in PortablePenState pen,
        PortablePoint point,
        double tolerance,
        bool relativeTolerance)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        float strokeWidth = (float)Math.Max(0.5, double.IsFinite(pen.Thickness) ? pen.Thickness : 1.0);
        FerroRenderer? renderer = _provider.TryGetOrCreateRenderer();
        if (renderer is not null && !renderer.IsDisposed)
        {
            using FerroGeometry? native = BuildOperandGeometry(renderer, geometry, PortableMatrix3x2.Identity);
            if (native is not null)
            {
                return native.HitTest((float)point.X, (float)point.Y, strokeWidth);
            }
        }

        return false;
    }

    public PortableGeometryPath Combine(
        PortableGeometryOperand first,
        PortableGeometryOperand second,
        PortableGeometryCombineMode mode,
        PortableMatrix3x2 resultTransform,
        double tolerance,
        bool relativeTolerance)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        PortableRect combinedBounds = PortableRect.Empty;
        FerroRenderer? renderer = _provider.TryGetOrCreateRenderer();
        if (renderer is not null && !renderer.IsDisposed)
        {
            using FerroGeometry? a = BuildOperandGeometry(renderer, first, resultTransform);
            using FerroGeometry? b = BuildOperandGeometry(renderer, second, resultTransform);
            if (a is not null && b is not null)
            {
                FerroHostGeometryCombineMode nativeMode = mode switch
                {
                    PortableGeometryCombineMode.Intersect => FerroHostGeometryCombineMode.Intersect,
                    PortableGeometryCombineMode.Xor => FerroHostGeometryCombineMode.Xor,
                    PortableGeometryCombineMode.Exclude => FerroHostGeometryCombineMode.Exclude,
                    _ => FerroHostGeometryCombineMode.Union,
                };
                using FerroGeometry combined = renderer.CombineGeometry(a, b, nativeMode);
                FerroHostRectF bounds = combined.GetBounds();
                combinedBounds = new PortableRect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
            }
        }

        if (combinedBounds.IsEmpty)
        {
            PortableRect ba = ComputeFallbackBounds(first, resultTransform);
            PortableRect bb = ComputeFallbackBounds(second, resultTransform);
            if (!ba.IsEmpty && !bb.IsEmpty)
            {
                double x = Math.Min(ba.X, bb.X);
                double y = Math.Min(ba.Y, bb.Y);
                double r = Math.Max(ba.X + ba.Width, bb.X + bb.Width);
                double bot = Math.Max(ba.Y + ba.Height, bb.Y + bb.Height);
                combinedBounds = new PortableRect(x, y, r - x, bot - y);
            }
            else
            {
                combinedBounds = !ba.IsEmpty ? ba : bb;
            }
        }

        return new PortableGeometryPath
        {
            Kind = PortableGeometryPathKind.Combined,
            FillRule = first.FillRule,
            Transform = resultTransform,
            Bounds = combinedBounds,
            PathA = first.Path,
            PathB = second.Path,
            CombineOperation = (int)mode,
        };
    }

    private static FerroGeometry? BuildOperandGeometry(
        FerroRenderer renderer,
        PortableGeometryOperand operand,
        in PortableMatrix3x2 worldTransform)
    {
        switch (operand.Kind)
        {
            case PortableGeometryOperandKind.Path when operand.Path is not null:
                return FerroWpfResourceCache.BuildNativeGeometry(
                    renderer,
                    operand.Path,
                    worldTransform,
                    applyExtraTransform: !worldTransform.IsIdentity);

            case PortableGeometryOperandKind.Combined when operand.Children.Length >= 2:
            {
                PortableMatrix3x2 combinedTransform = Multiply(operand.Transform, worldTransform);
                using FerroGeometry? a = BuildOperandGeometry(renderer, operand.Children[0], combinedTransform);
                using FerroGeometry? b = BuildOperandGeometry(renderer, operand.Children[1], combinedTransform);
                if (a is null || b is null)
                {
                    return null;
                }

                FerroHostGeometryCombineMode mode = operand.CombineMode switch
                {
                    PortableGeometryCombineMode.Intersect => FerroHostGeometryCombineMode.Intersect,
                    PortableGeometryCombineMode.Xor => FerroHostGeometryCombineMode.Xor,
                    PortableGeometryCombineMode.Exclude => FerroHostGeometryCombineMode.Exclude,
                    _ => FerroHostGeometryCombineMode.Union,
                };
                return renderer.CombineGeometry(a, b, mode);
            }

            case PortableGeometryOperandKind.Group when operand.Children.Length > 0:
            {
                PortableMatrix3x2 groupTransform = Multiply(operand.Transform, worldTransform);
                FerroGeometry? acc = null;
                for (int i = 0; i < operand.Children.Length; i++)
                {
                    FerroGeometry? child = BuildOperandGeometry(renderer, operand.Children[i], groupTransform);
                    if (child is null)
                    {
                        continue;
                    }

                    if (acc is null)
                    {
                        acc = child;
                    }
                    else
                    {
                        FerroGeometry merged = renderer.CombineGeometry(acc, child, FerroHostGeometryCombineMode.Union);
                        acc.Dispose();
                        child.Dispose();
                        acc = merged;
                    }
                }
                return acc;
            }

            default:
                return null;
        }
    }

    private static PortableRect ComputeFallbackBounds(PortableGeometryOperand operand, in PortableMatrix3x2 worldTransform)
    {
        if (operand.Path is not null)
        {
            PortableRect b = operand.Path.Bounds;
            if (!b.IsEmpty)
            {
                return b;
            }

            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            bool any = false;
            foreach (PortablePathFigure fig in operand.Path.Figures)
            {
                IncludePoint(fig.StartPoint, worldTransform, ref minX, ref minY, ref maxX, ref maxY, ref any);
                foreach (PortablePathSegment seg in fig.Segments)
                {
                    IncludePoint(seg.Point1, worldTransform, ref minX, ref minY, ref maxX, ref maxY, ref any);
                    if (seg.Kind is PortablePathSegmentKind.QuadraticBezier or PortablePathSegmentKind.CubicBezier)
                    {
                        IncludePoint(seg.Point2, worldTransform, ref minX, ref minY, ref maxX, ref maxY, ref any);
                    }
                    if (seg.Kind == PortablePathSegmentKind.CubicBezier)
                    {
                        IncludePoint(seg.Point3, worldTransform, ref minX, ref minY, ref maxX, ref maxY, ref any);
                    }
                }
            }

            return any ? new PortableRect(minX, minY, maxX - minX, maxY - minY) : PortableRect.Empty;
        }

        return PortableRect.Empty;
    }

    private static void IncludePoint(
        PortablePoint pt,
        in PortableMatrix3x2 m,
        ref double minX,
        ref double minY,
        ref double maxX,
        ref double maxY,
        ref bool any)
    {
        double x = pt.X * m.M11 + pt.Y * m.M21 + m.OffsetX;
        double y = pt.X * m.M12 + pt.Y * m.M22 + m.OffsetY;
        minX = Math.Min(minX, x);
        minY = Math.Min(minY, y);
        maxX = Math.Max(maxX, x);
        maxY = Math.Max(maxY, y);
        any = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static PortableMatrix3x2 Multiply(in PortableMatrix3x2 a, in PortableMatrix3x2 b) => new(
        a.M11 * b.M11 + a.M12 * b.M21,
        a.M11 * b.M12 + a.M12 * b.M22,
        a.M21 * b.M11 + a.M22 * b.M21,
        a.M21 * b.M12 + a.M22 * b.M22,
        a.OffsetX * b.M11 + a.OffsetY * b.M21 + b.OffsetX,
        a.OffsetX * b.M12 + a.OffsetY * b.M22 + b.OffsetY);
}

/// <summary>
/// <see cref="IPortablePopupServiceRegistrar"/> backed by FerroUI borderless child windows.
/// </summary>
public sealed class FerroPopupService : IPortablePopupServiceRegistrar
{
    private readonly FerroWpfBackendProvider _provider;
    private readonly FerroDisplayMetricsSource _displayMetrics;
    private readonly object _gate = new();
    private readonly Dictionary<object, PopupRecord> _popups = new(ReferenceEqualityComparer.Instance);
    private ulong _nextSyntheticPopupId = 0x1000_0000UL;

    internal FerroPopupService(FerroWpfBackendProvider provider, FerroDisplayMetricsSource displayMetrics)
    {
        _provider = provider;
        _displayMetrics = displayMetrics;
    }

    public PortableWpfServiceKey ServiceKey => PortableWpfServiceKey.PresentationFramework;

    public int ActivePopupCount
    {
        get
        {
            lock (_gate)
            {
                return _popups.Count;
            }
        }
    }

    public bool TryCreatePopup(PortablePopupCreateRequest request, out object? presentationSource)
    {
        ArgumentNullException.ThrowIfNull(request);

        var opts = new LibreWpfWindowCreateOptions
        {
            Title = "LibreWPF Popup",
            Width = 100,
            Height = 100,
            Left = request.PopupScreenDeviceX,
            Top = request.PopupScreenDeviceY,
            BorderStyle = LibreWpfWindowBorderStyle.None,
            Resizable = false,
            Minimizable = false,
            Maximizable = false,
            ShowInTaskbar = false,
            Topmost = true,
            Visible = false,
            TransparentFramebuffer = request.IsTransparent,
        };

        FerroWpfWindowHost host;
        if (_provider.IsAvailable)
        {
            host = (FerroWpfWindowHost)_provider.CreateWindowHost(opts);
        }
        else
        {
            ulong id = Interlocked.Increment(ref _nextSyntheticPopupId);
            host = FerroWpfWindowHost.CreateSynthetic(id, _provider.TryGetSharedDispatcherPump(), opts);
        }

        var record = new PopupRecord(host, request);
        lock (_gate)
        {
            _popups[record] = record;
        }

        presentationSource = record;
        return true;
    }

    public bool TrySetPopupPosition(object presentationSource, int x, int y)
    {
        if (!TryGetRecord(presentationSource, out PopupRecord? record)) return false;
        record.Host.SetPosition(x, y);
        return true;
    }

    public bool TrySetPopupSize(object presentationSource, int width, int height)
    {
        if (!TryGetRecord(presentationSource, out PopupRecord? record)) return false;
        record.Host.SetClientSize(Math.Max(1, width), Math.Max(1, height));
        return true;
    }

    public bool TryShowPopup(object presentationSource)
    {
        if (!TryGetRecord(presentationSource, out PopupRecord? record)) return false;
        record.Host.Show();
        return true;
    }

    public bool TryHidePopup(object presentationSource)
    {
        if (!TryGetRecord(presentationSource, out PopupRecord? record)) return false;
        record.Host.Hide();
        return true;
    }

    public bool TrySetPopupHitTestable(object presentationSource, bool hitTestable)
    {
        if (!TryGetRecord(presentationSource, out PopupRecord? record)) return false;
        record.IsHitTestable = hitTestable;
        return true;
    }

    public bool TryGetPopupPlacementBounds(
        object presentationSource,
        PortableRect targetBounds,
        out PortablePopupPlacementBounds bounds)
    {
        bounds = default;
        if (!TryGetRecord(presentationSource, out _))
        {
            return false;
        }

        if (_displayMetrics.TryGetDisplayMetrics(out PortableDisplayMetrics display))
        {
            bounds = new PortablePopupPlacementBounds(
                PortablePopupPlacementBoundsKind.NativeScreen,
                display.PrimaryScreen,
                display.PrimaryWorkArea);
            return true;
        }

        return false;
    }

    public bool TryDestroyPopup(object presentationSource)
    {
        PopupRecord? record;
        lock (_gate)
        {
            if (!_popups.Remove(presentationSource, out record))
            {
                return false;
            }
        }

        record.Host.Dispose();
        return true;
    }

    public void Clear()
    {
        PopupRecord[] records;
        lock (_gate)
        {
            records = _popups.Values.ToArray();
            _popups.Clear();
        }

        for (int i = 0; i < records.Length; i++)
        {
            records[i].Host.Dispose();
        }
    }

    private bool TryGetRecord(object presentationSource, out PopupRecord record)
    {
        lock (_gate)
        {
            return _popups.TryGetValue(presentationSource, out record!);
        }
    }

    private sealed class PopupRecord
    {
        public PopupRecord(FerroWpfWindowHost host, PortablePopupCreateRequest request)
        {
            Host = host;
            Request = request;
            IsHitTestable = true;
        }

        public FerroWpfWindowHost Host { get; }
        public PortablePopupCreateRequest Request { get; }
        public bool IsHitTestable { get; set; }
    }
}

/// <summary>
/// Bridges WPF <c>Window</c> activation callbacks registered on
/// <see cref="IPortableWindowActivationServiceRegistrar"/> to <see cref="FerroWpfWindowHost"/>.
/// </summary>
public sealed class FerroWindowActivationBridge : IDisposable
{
    private readonly FerroWpfBackendProvider _provider;
    private readonly object _gate = new();
    private readonly Dictionary<object, FerroWpfWindowHost> _hostsByWindow = new(ReferenceEqualityComparer.Instance);
    private ulong _nextSyntheticWindowId = 0x2000_0000UL;
    private bool _disposed;

    internal FerroWindowActivationBridge(FerroWpfBackendProvider provider)
    {
        _provider = provider;
    }

    public bool TryBindPresentationFramework()
    {
        if (_disposed)
        {
            return false;
        }

        if (!PortableWpfServiceRegistry.TryGetWindowActivationService(
                PortableWpfServiceKey.PresentationFramework,
                out IPortableWindowActivationServiceRegistrar service))
        {
            return false;
        }

        service.Register(CreateCallbacks());
        return true;
    }

    public PortableWindowActivationCallbacks CreateCallbacks()
    {
        return new PortableWindowActivationCallbacks(
            activate: window => ActivateWindow(window, hidden: false),
            show: activation => ((FerroWpfWindowHost)activation).Show(),
            hide: activation => ((FerroWpfWindowHost)activation).Hide(),
            setWindowState: (activation, stateObj) =>
            {
                int stateInt = stateObj is IConvertible c ? c.ToInt32(null) : 0;
                LibreWpfWindowState mapped = stateInt switch
                {
                    1 => LibreWpfWindowState.Minimized,
                    2 => LibreWpfWindowState.Maximized,
                    _ => LibreWpfWindowState.Normal,
                };
                ((FerroWpfWindowHost)activation).SetWindowState(mapped);
            },
            setTitle: (activation, title) => ((FerroWpfWindowHost)activation).SetTitle(title),
            setClientSize: (activation, w, h) => ((FerroWpfWindowHost)activation).SetClientSize(w, h),
            setPosition: (activation, left, top) => ((FerroWpfWindowHost)activation).SetPosition((int)Math.Round(left), (int)Math.Round(top)),
            setTopmost: (activation, topmost) => ((FerroWpfWindowHost)activation).SetTopmost(topmost),
            setWindowBorder: (activation, resizeMode, windowStyle) =>
            {
                int styleInt = windowStyle is IConvertible sc ? sc.ToInt32(null) : 1;
                LibreWpfWindowBorderStyle border = styleInt == 0
                    ? LibreWpfWindowBorderStyle.None
                    : LibreWpfWindowBorderStyle.Full;
                ((FerroWpfWindowHost)activation).SetBorderStyle(border);
            },
            close: activation => ((FerroWpfWindowHost)activation).Close(),
            run: activation => RunHostLoop((FerroWpfWindowHost)activation, continueRunning: null),
            dispose: activation => DisposeActivation((FerroWpfWindowHost)activation),
            getHandle: activation => ((FerroWpfWindowHost)activation).NativeHandle,
            requestActivation: activation =>
            {
                var host = (FerroWpfWindowHost)activation;
                if (host.IsDisposed) return false;
                host.Show();
                return true;
            },
            setIcon: (activation, iconObj) =>
            {
                var host = (FerroWpfWindowHost)activation;
                if (iconObj is IPortableBitmapSourcePixelsSource pixelsSrc &&
                    pixelsSrc.TryGetPortableBitmapSourcePixels(out PortableBitmapSourcePixels pixels) &&
                    pixels.Width > 0 && pixels.Height > 0)
                {
                    int stride = pixels.Width * 4;
                    byte[] rgba = new byte[stride * pixels.Height];
                    FerroWpfResourceCache.ConvertToRgba8(pixels, rgba, stride);
                    host.SetIconRgba((uint)pixels.Width, (uint)pixels.Height, rgba);
                }
                else if (iconObj is null)
                {
                    host.SetIconRgba(0, 0, ReadOnlySpan<byte>.Empty);
                }
            })
        {
            CreateHidden = window => ActivateWindow(window, hidden: true),
            RunDialog = (activation, continueRunning) => RunHostLoop((FerroWpfWindowHost)activation, continueRunning),
            ReleaseDialog = (activation, completed) =>
            {
                completed?.Invoke();
            },
            SetOwner = (activation, ownerWindow) =>
            {
                var childHost = (FerroWpfWindowHost)activation;
                if (ownerWindow is null)
                {
                    childHost.SetParent(null);
                    return;
                }

                lock (_gate)
                {
                    if (_hostsByWindow.TryGetValue(ownerWindow, out FerroWpfWindowHost? ownerHost))
                    {
                        childHost.SetParent(ownerHost);
                    }
                }
            },
        };
    }

    private FerroWpfWindowHost ActivateWindow(object window, bool hidden)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (_gate)
        {
            if (_hostsByWindow.TryGetValue(window, out FerroWpfWindowHost? existing) && !existing.IsDisposed)
            {
                return existing;
            }
        }

        var options = new LibreWpfWindowCreateOptions
        {
            SourceWindow = window,
            Visible = !hidden,
        };

        if (window is IPortableWindowStateSource stateSource &&
            stateSource.TryGetPortableWindowState(out PortableWindowState ws))
        {
            if (ws.HasTitle && ws.Title is not null) options.Title = ws.Title;
            if (ws.HasWidth && double.IsFinite(ws.Width) && ws.Width > 0) options.Width = ws.Width;
            if (ws.HasHeight && double.IsFinite(ws.Height) && ws.Height > 0) options.Height = ws.Height;
            if (ws.HasLeft && double.IsFinite(ws.Left)) options.Left = (int)Math.Round(ws.Left);
            if (ws.HasTop && double.IsFinite(ws.Top)) options.Top = (int)Math.Round(ws.Top);
            if (ws.HasTopmost) options.Topmost = ws.Topmost;
            if (ws.HasShowInTaskbar) options.ShowInTaskbar = ws.ShowInTaskbar;
            if (ws.HasAllowsTransparency) options.TransparentFramebuffer = ws.AllowsTransparency;
            if (ws.HasWindowStyle && ws.WindowStyle == 0) options.BorderStyle = LibreWpfWindowBorderStyle.None;
            if (ws.HasResizeMode && ws.ResizeMode == 0) options.Resizable = false;
            if (ws.HasWindowState)
            {
                options.InitialState = ws.WindowState switch
                {
                    1 => LibreWpfWindowState.Minimized,
                    2 => LibreWpfWindowState.Maximized,
                    _ => LibreWpfWindowState.Normal,
                };
            }
        }

        FerroWpfWindowHost host = _provider.IsAvailable
            ? (FerroWpfWindowHost)_provider.CreateWindowHost(options)
            : FerroWpfWindowHost.CreateSynthetic(
                Interlocked.Increment(ref _nextSyntheticWindowId),
                _provider.TryGetSharedDispatcherPump(),
                options);

        lock (_gate)
        {
            _hostsByWindow[window] = host;
        }

        return host;
    }

    private static void RunHostLoop(FerroWpfWindowHost host, Func<bool>? continueRunning)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!host.IsDisposed && (continueRunning is null || continueRunning()))
        {
            _ = host.DoEvents(timeoutMs: 16);
            if (host.IsDisposed || (continueRunning is not null && !continueRunning()))
            {
                break;
            }

            if (host.FerroCompositionTarget is { HasNativeTarget: true } target)
            {
                if (host.RootVisual is not null)
                {
                    target.SyncVisualTree(host.RootVisual);
                }
                target.SubmitAndRender(stopwatch.Elapsed.TotalSeconds);
            }
        }
    }

    private void DisposeActivation(FerroWpfWindowHost host)
    {
        lock (_gate)
        {
            if (host.SourceWindow is not null &&
                _hostsByWindow.TryGetValue(host.SourceWindow, out FerroWpfWindowHost? tracked) &&
                ReferenceEquals(tracked, host))
            {
                _hostsByWindow.Remove(host.SourceWindow);
            }
        }

        host.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        FerroWpfWindowHost[] hosts;
        lock (_gate)
        {
            hosts = _hostsByWindow.Values.ToArray();
            _hostsByWindow.Clear();
        }

        for (int i = 0; i < hosts.Length; i++)
        {
            hosts[i].Dispose();
        }
    }
}
