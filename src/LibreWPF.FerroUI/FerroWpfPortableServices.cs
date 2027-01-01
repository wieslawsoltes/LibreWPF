using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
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
    private readonly FerroSystemThemeSource _systemTheme;
    private readonly FerroTextFormattingService _textFormatting;
    private readonly FerroDocumentFlowService _documentFlow;
    private readonly FerroGeometryOperationsService _geometryOperations;
    private readonly FerroPopupService _popupService;
    private readonly FerroWindowActivationBridge _windowActivation;
    private readonly FerroVisualBitmapRenderer _visualBitmapRenderer;
    private bool _clipboardHooked;
    private bool _fileDialogHooked;
    private bool _disposed;

    internal FerroWpfPortableServices(FerroWpfBackendProvider provider)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _displayMetrics = new FerroDisplayMetricsSource(provider);
        _systemTheme = new FerroSystemThemeSource(provider);
        _textFormatting = new FerroTextFormattingService(provider);
        _documentFlow = new FerroDocumentFlowService();
        _geometryOperations = new FerroGeometryOperationsService(provider);
        _popupService = new FerroPopupService(provider, _displayMetrics);
        _windowActivation = new FerroWindowActivationBridge(provider, _popupService);
        _visualBitmapRenderer = new FerroVisualBitmapRenderer(provider);
    }

    public FerroDisplayMetricsSource DisplayMetrics => _displayMetrics;

    public FerroSystemThemeSource SystemTheme => _systemTheme;

    public FerroTextFormattingService TextFormatting => _textFormatting;

    public FerroDocumentFlowService DocumentFlow => _documentFlow;

    public FerroGeometryOperationsService GeometryOperations => _geometryOperations;

    public FerroPopupService PopupService => _popupService;

    public FerroWindowActivationBridge WindowActivation => _windowActivation;

    internal void RegisterAll()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 1. Display Metrics / Screens + System Theme
        _registrations.Add(PortableWpfServiceRegistry.RegisterDisplayMetricsSource(_displayMetrics));
        _systemTheme.BindPump(_provider.TryGetSharedDispatcherPump());
        _registrations.Add(PortableWpfServiceRegistry.RegisterSystemThemeSource(_systemTheme));

        // 2. Text Measurement / Formatting (ensure default + register override)
        PortableWpfServiceRegistry.EnsureTextFormatting(_textFormatting);
        _registrations.Add(PortableWpfServiceRegistry.RegisterTextFormatting(_textFormatting));

        // 2b. FlowDocument / RichTextBox Block Flow Service
        PortableWpfServiceRegistry.EnsureDocumentFlow(_documentFlow);
        _registrations.Add(PortableWpfServiceRegistry.RegisterDocumentFlow(_documentFlow));

        // 3. Geometry Operations (ensure default + register override)
        PortableWpfServiceRegistry.EnsureGeometryOperations(_geometryOperations);
        _registrations.Add(PortableWpfServiceRegistry.RegisterGeometryOperations(_geometryOperations));

        // 3b. Offscreen Visual-to-Bitmap Renderer (RenderTargetBitmap)
        _registrations.Add(PortableWpfServiceRegistry.RegisterVisualBitmapRenderer(_visualBitmapRenderer));

        // 4. Popup Service Coordination
        _registrations.Add(PortableWpfServiceRegistry.RegisterPopupService(_popupService));

        // 5. Clipboard, Launcher & File Dialogs (PresentationCore/Framework & WinForms + late hooks)
        AttachClipboardRegistrars();
        AttachLauncherRegistrars();
        AttachFileDialogRegistrars();
        if (!_clipboardHooked)
        {
            _clipboardHooked = true;
            PortableWpfServiceRegistry.ClipboardServiceRegistered += OnClipboardServiceRegistered;
        }
        if (!_fileDialogHooked)
        {
            _fileDialogHooked = true;
            PortableWpfServiceRegistry.FileDialogServiceRegistered += OnFileDialogServiceRegistered;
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
        AttachLauncherRegistrars();
        AttachFileDialogRegistrars();
        _systemTheme.BindPump(_provider.TryGetSharedDispatcherPump());
        _windowActivation.TryBindPresentationFramework();
    }

    private void AttachLauncherRegistrars()
    {
        if (PortableWpfServiceRegistry.TryGetLauncherService(
                PortableWpfServiceKey.PresentationFramework,
                out IPortableLauncherServiceRegistrar fwLauncher))
        {
            _registrations.Add(fwLauncher.Register(LaunchUri));
        }

        if (PortableWpfServiceRegistry.TryGetLauncherService(
                PortableWpfServiceKey.PresentationCore,
                out IPortableLauncherServiceRegistrar coreLauncher))
        {
            _registrations.Add(coreLauncher.Register(LaunchUri));
        }
    }

    private void AttachFileDialogRegistrars()
    {
        if (PortableWpfServiceRegistry.TryGetFileDialogService(
                PortableWpfServiceKey.PresentationFramework,
                out IPortableFileDialogServiceRegistrar fwDialog))
        {
            _registrations.Add(fwDialog.RegisterResult(ShowFileDialog));
        }

        if (PortableWpfServiceRegistry.TryGetFileDialogService(
                PortableWpfServiceKey.WinForms,
                out IPortableFileDialogServiceRegistrar formsDialog))
        {
            _registrations.Add(formsDialog.RegisterResult(ShowFileDialog));
        }
    }

    private void OnFileDialogServiceRegistered(IPortableFileDialogServiceRegistrar registrar)
    {
        if (_disposed)
        {
            return;
        }

        _registrations.Add(registrar.RegisterResult(ShowFileDialog));
    }

    private bool LaunchUri(PortableLaunchRequest request)
    {
        FerroEventLoop? loop = _provider.TryGetOrCreateEventLoop();
        if (loop is null || loop.IsDisposed)
        {
            return false;
        }

        try
        {
            return loop.TryLaunchUri(request.Uri.AbsoluteUri);
        }
        catch (FerroHostException)
        {
            return false;
        }
    }

    private unsafe PortableFileDialogResult? ShowFileDialog(PortableFileDialogRequest request)
    {
        FerroEventLoop? loop = _provider.TryGetOrCreateEventLoop();
        FerroWpfDispatcherPump? pump = _provider.TryGetSharedDispatcherPump();
        if (loop is null || loop.IsDisposed || pump is null || pump.IsDisposed)
        {
            return null;
        }

        FerroHostFileDialogKind kind = request.Kind switch
        {
            "SaveFile" => FerroHostFileDialogKind.SaveFile,
            "OpenFolder" or "SelectFolder" => FerroHostFileDialogKind.PickFolder,
            _ => request.AllowMultipleSelection ? FerroHostFileDialogKind.OpenFiles : FerroHostFileDialogKind.OpenFile,
        };

        byte[]? titleBytes = string.IsNullOrEmpty(request.Title) ? null : Encoding.UTF8.GetBytes(request.Title);
        byte[]? nameBytes = string.IsNullOrEmpty(request.SuggestedItemName) ? null : Encoding.UTF8.GetBytes(request.SuggestedItemName);
        byte[]? filterBytes = string.IsNullOrEmpty(request.Filter) ? null : Encoding.UTF8.GetBytes(request.Filter);
        string initDir = !string.IsNullOrEmpty(request.InitialDirectory) ? request.InitialDirectory : request.DefaultDirectory;
        byte[]? dirBytes = string.IsNullOrEmpty(initDir) ? null : Encoding.UTF8.GetBytes(initDir);

        ulong reqId = 0;
        fixed (byte* pTitle = titleBytes)
        fixed (byte* pName = nameBytes)
        fixed (byte* pFilter = filterBytes)
        fixed (byte* pDir = dirBytes)
        {
            var desc = FerroHostFileDialogDesc.CreateDefault(kind);
            desc.TitleUtf8 = pTitle;
            desc.TitleLen = (uint)(titleBytes?.Length ?? 0);
            desc.SuggestedNameUtf8 = pName;
            desc.SuggestedNameLen = (uint)(nameBytes?.Length ?? 0);
            desc.FiltersUtf8 = pFilter;
            desc.FiltersLen = (uint)(filterBytes?.Length ?? 0);
            desc.InitialDirUtf8 = pDir;
            desc.InitialDirLen = (uint)(dirBytes?.Length ?? 0);
            try
            {
                reqId = loop.TryOpenFileDialogAsync(_windowActivation.PrimaryHost?.NativeWindow, in desc);
            }
            catch (FerroHostException)
            {
                return null;
            }
        }

        if (reqId == 0UL)
        {
            return null;
        }

        bool done = false;
        int resultStatus = -1;
        void OnAsync(ulong id, int status, int _)
        {
            if (id == reqId)
            {
                resultStatus = status;
                done = true;
            }
        }

        pump.AsyncResultReceived += OnAsync;
        try
        {
            var sw = Stopwatch.StartNew();
            while (!done && !loop.IsDisposed && !pump.IsDisposed && sw.Elapsed.TotalSeconds < 300.0)
            {
                _ = pump.PumpEvents(16u);
            }
        }
        finally
        {
            pump.AsyncResultReceived -= OnAsync;
        }

        if (!done || resultStatus != 0)
        {
            return null;
        }

        try
        {
            string payload = loop.ReadAsyncResultUtf8(reqId);
            if (string.IsNullOrEmpty(payload))
            {
                return null;
            }
            string[] paths = payload.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return paths.Length > 0 ? new PortableFileDialogResult(paths) : null;
        }
        catch (FerroHostException)
        {
            return null;
        }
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
        if (_fileDialogHooked)
        {
            _fileDialogHooked = false;
            PortableWpfServiceRegistry.FileDialogServiceRegistered -= OnFileDialogServiceRegistered;
        }
        _systemTheme.Dispose();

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

public sealed class FerroSystemThemeSource : IPortableSystemThemeSource, IDisposable
{
    private readonly FerroWpfBackendProvider _provider;
    private FerroWpfDispatcherPump? _pump;
    private PortableSystemTheme _cachedTheme = PortableSystemTheme.Unknown;
    private bool _hasCachedTheme;

    internal FerroSystemThemeSource(FerroWpfBackendProvider provider)
    {
        _provider = provider;
    }

    public PortableWpfServiceKey ServiceKey => PortableWpfServiceKey.PresentationFramework;

    public event EventHandler? SystemThemeChanged;

    internal void BindPump(FerroWpfDispatcherPump? pump)
    {
        if (ReferenceEquals(_pump, pump))
        {
            return;
        }

        if (_pump is not null)
        {
            _pump.ThemeChanged -= OnPumpThemeChanged;
        }

        _pump = pump;
        if (_pump is not null)
        {
            _pump.ThemeChanged += OnPumpThemeChanged;
        }
    }

    private void OnPumpThemeChanged(bool isDark, bool _)
    {
        _cachedTheme = isDark ? PortableSystemTheme.Dark : PortableSystemTheme.Light;
        _hasCachedTheme = true;
        SystemThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool TryGetSystemTheme(out PortableSystemTheme theme)
    {
        if (_hasCachedTheme && _cachedTheme != PortableSystemTheme.Unknown)
        {
            theme = _cachedTheme;
            return true;
        }

        FerroEventLoop? loop = _provider.TryGetOrCreateEventLoop();
        if (loop is not null && !loop.IsDisposed)
        {
            try
            {
                FerroHostThemeInfo info = loop.GetTheme();
                theme = (info.Flags & FerroHostThemeFlags.Dark) != 0
                    ? PortableSystemTheme.Dark
                    : PortableSystemTheme.Light;
                _cachedTheme = theme;
                _hasCachedTheme = true;
                return true;
            }
            catch (FerroHostException)
            {
            }
        }

        theme = PortableSystemTheme.Light;
        return false;
    }

    public void Dispose()
    {
        if (_pump is not null)
        {
            _pump.ThemeChanged -= OnPumpThemeChanged;
            _pump = null;
        }
    }
}

/// <summary>
/// <see cref="IPortableDisplayMetricsSource"/> backed by <c>ferro_host_screens_enumerate</c>.
/// </summary>
public sealed class FerroDisplayMetricsSource : IPortableDisplayMetricsSource
{
    private readonly FerroWpfBackendProvider _provider;
    private double _fallbackWidth = 1280.0;
    private double _fallbackHeight = 720.0;
    private double _fallbackScale = 1.0;
    private bool _hasExplicitViewport;

    internal FerroDisplayMetricsSource(FerroWpfBackendProvider provider)
    {
        _provider = provider;
    }

    public PortableWpfServiceKey ServiceKey => PortableWpfServiceKey.PresentationFramework;

    public event EventHandler? DisplayMetricsChanged;

    public void NotifyChanged() => DisplayMetricsChanged?.Invoke(this, EventArgs.Empty);

    public void UpdateViewport(double widthDip, double heightDip, double scale)
    {
        if (widthDip > 0) _fallbackWidth = widthDip;
        if (heightDip > 0) _fallbackHeight = heightDip;
        if (double.IsFinite(scale) && scale is > 0.0 and <= 8.0) _fallbackScale = scale;
        _hasExplicitViewport = true;
        NotifyChanged();
    }

    public bool TryGetDisplayMetrics(out PortableDisplayMetrics metrics)
    {
        metrics = default;
        if (_hasExplicitViewport && (OperatingSystem.IsBrowser() || OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()))
        {
            var rect = new PortableRect(0, 0, _fallbackWidth, _fallbackHeight);
            metrics = new PortableDisplayMetrics(rect, rect, rect);
            return true;
        }

        FerroEventLoop? loop = _provider.TryGetOrCreateEventLoop();
        if (loop is not null && !loop.IsDisposed)
        {
            try
            {
                FerroHostScreenInfo[] screens = loop.EnumerateScreens();
                if (TryComputeDisplayMetrics(screens, out metrics))
                {
                    return true;
                }
            }
            catch (FerroHostException)
            {
            }
        }

        if (OperatingSystem.IsBrowser() || OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())
        {
            double w = _fallbackWidth;
            double h = _fallbackHeight;
            var rect = new PortableRect(0, 0, w, h);
            metrics = new PortableDisplayMetrics(rect, rect, rect);
            return true;
        }

        return false;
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
/// <see cref="IPortableInlineTextFormatting"/> backed by <c>ferro_host_text_measure_utf8</c>
/// and <see cref="FerroSfntTextShaper"/> (real zero-dependency TrueType/OpenType shaping,
/// line breaking, alignment, inline objects, and ellipsis collapsing).
/// </summary>
public sealed class FerroTextFormattingService : IPortableInlineTextFormatting
{
    private readonly FerroWpfBackendProvider _provider;
    private readonly FerroSfntTextShaper _shaper = new();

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
        => _shaper.Format(in request);

    public IPortableInlineTextParagraph FormatInline(
        in PortableTextParagraphRequest request,
        ReadOnlySpan<PortableTextStyleMetrics> styleMetrics,
        ReadOnlySpan<PortableTextInlineObject> inlineObjects)
        => _shaper.FormatInline(in request, styleMetrics, inlineObjects);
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

    public PortableRect GetRenderBounds(
        PortableGeometryOperand geometry,
        in PortablePenState pen,
        PortableMatrix3x2 worldTransform,
        double tolerance,
        bool relativeTolerance,
        bool skipHollows)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        PortableRect baseBounds = GetBounds(geometry, worldTransform, skipHollows: false);
        if (baseBounds.IsEmpty)
        {
            return baseBounds;
        }

        double thickness = double.IsFinite(pen.Thickness) ? Math.Abs(pen.Thickness) : 0.0;
        if (thickness <= 0.0)
        {
            return baseBounds;
        }

        double sx = Math.Sqrt(worldTransform.M11 * worldTransform.M11 + worldTransform.M12 * worldTransform.M12);
        double sy = Math.Sqrt(worldTransform.M21 * worldTransform.M21 + worldTransform.M22 * worldTransform.M22);
        if (!double.IsFinite(sx) || sx <= 0.0) sx = 1.0;
        if (!double.IsFinite(sy) || sy <= 0.0) sy = 1.0;
        double padX = thickness * 0.5 * sx;
        double padY = thickness * 0.5 * sy;
        return new PortableRect(
            baseBounds.X - padX,
            baseBounds.Y - padY,
            baseBounds.Width + padX * 2.0,
            baseBounds.Height + padY * 2.0);
    }

    public PortableGeometryRelation CompareFill(
        PortableGeometryOperand first,
        PortableGeometryOperand second,
        double tolerance,
        bool relativeTolerance)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        // Exact O(1) fast path for axis-aligned rectangles — consistent across all FerroUI render backends
        // (including Vello backends whose CombinedGeometryImpl reports lazy bounding envelopes).
        double flatTol = double.IsFinite(tolerance) && tolerance > 1e-4 ? tolerance : 0.25;
        List<PortablePathFigure> figsA = FlattenOperandToPolygons(first, PortableMatrix3x2.Identity, flatTol);
        List<PortablePathFigure> figsB = FlattenOperandToPolygons(second, PortableMatrix3x2.Identity, flatTol);
        if (TryExtractSingleAxisAlignedRect(figsA, out PortableRect ra) &&
            TryExtractSingleAxisAlignedRect(figsB, out PortableRect rb))
        {
            if (ra.IsEmpty || rb.IsEmpty || IntersectRects(ra, rb).IsEmpty)
            {
                return PortableGeometryRelation.Disjoint;
            }

            bool aInsideB = ra.X >= rb.X && ra.Y >= rb.Y &&
                            ra.X + ra.Width <= rb.X + rb.Width &&
                            ra.Y + ra.Height <= rb.Y + rb.Height;
            if (aInsideB)
            {
                return PortableGeometryRelation.IsContained;
            }

            bool bInsideA = rb.X >= ra.X && rb.Y >= ra.Y &&
                            rb.X + rb.Width <= ra.X + ra.Width &&
                            rb.Y + rb.Height <= ra.Y + ra.Height;
            if (bInsideA)
            {
                return PortableGeometryRelation.Contains;
            }

            return PortableGeometryRelation.Overlap;
        }

        FerroRenderer? renderer = _provider.TryGetOrCreateRenderer();
        if (renderer is not null && !renderer.IsDisposed)
        {
            using FerroGeometry? a = BuildOperandGeometry(renderer, first, PortableMatrix3x2.Identity);
            using FerroGeometry? b = BuildOperandGeometry(renderer, second, PortableMatrix3x2.Identity);
            if (a is not null && b is not null)
            {
                using FerroGeometry inter = renderer.CombineGeometry(a, b, FerroHostGeometryCombineMode.Intersect);
                FerroHostRectF ib = inter.GetBounds();
                if (ib.Width <= 0f || ib.Height <= 0f)
                {
                    return PortableGeometryRelation.Disjoint;
                }

                using FerroGeometry aMinusB = renderer.CombineGeometry(a, b, FerroHostGeometryCombineMode.Exclude);
                FerroHostRectF ab = aMinusB.GetBounds();
                if (ab.Width <= 0f || ab.Height <= 0f)
                {
                    return PortableGeometryRelation.IsContained;
                }

                using FerroGeometry bMinusA = renderer.CombineGeometry(b, a, FerroHostGeometryCombineMode.Exclude);
                FerroHostRectF ba = bMinusA.GetBounds();
                if (ba.Width <= 0f || ba.Height <= 0f)
                {
                    return PortableGeometryRelation.Contains;
                }

                return PortableGeometryRelation.Overlap;
            }
        }

        PortableRect r1 = ComputeFallbackBounds(first, PortableMatrix3x2.Identity);
        PortableRect r2 = ComputeFallbackBounds(second, PortableMatrix3x2.Identity);
        if (r1.IsEmpty || r2.IsEmpty) return PortableGeometryRelation.Disjoint;
        if (r1.X + r1.Width <= r2.X || r2.X + r2.Width <= r1.X || r1.Y + r1.Height <= r2.Y || r2.Y + r2.Height <= r1.Y)
        {
            return PortableGeometryRelation.Disjoint;
        }
        return PortableGeometryRelation.Overlap;
    }

    public PortableRect GetBounds(PortableGeometryOperand geometry, PortableMatrix3x2 worldTransform, bool skipHollows)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        if (TryComputeExactLinearBounds(geometry, worldTransform, skipHollows, out PortableRect linearBounds))
        {
            return linearBounds;
        }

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

    private static bool TryComputeExactLinearBounds(
        PortableGeometryOperand geometry,
        in PortableMatrix3x2 worldTransform,
        bool skipHollows,
        out PortableRect bounds)
    {
        bounds = PortableRect.Empty;
        PortableGeometryPath? path = geometry.Path;
        if (path is null || path.Kind != PortableGeometryPathKind.Path)
        {
            return false;
        }

        PortablePathFigure[] figures = path.Figures;
        if (figures.Length == 0)
        {
            return true;
        }

        PortableMatrix3x2 tx = MultiplyMatrices(path.Transform, worldTransform);
        bool hasTx = !tx.IsIdentity;
        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        bool hasPt = false;

        for (int f = 0; f < figures.Length; f++)
        {
            PortablePathFigure fig = figures[f];
            if (skipHollows && !fig.IsFilled)
            {
                continue;
            }

            PortablePathSegment[] segs = fig.Segments;
            for (int s = 0; s < segs.Length; s++)
            {
                if (segs[s].Kind != PortablePathSegmentKind.Line)
                {
                    return false;
                }
            }

            AccumulatePoint(fig.StartPoint, in tx, hasTx, ref minX, ref minY, ref maxX, ref maxY, ref hasPt);
            for (int s = 0; s < segs.Length; s++)
            {
                AccumulatePoint(segs[s].Point1, in tx, hasTx, ref minX, ref minY, ref maxX, ref maxY, ref hasPt);
            }
        }

        bounds = hasPt ? new PortableRect(minX, minY, maxX - minX, maxY - minY) : PortableRect.Empty;
        return true;
    }

    private static void AccumulatePoint(
        PortablePoint pt,
        in PortableMatrix3x2 tx,
        bool hasTx,
        ref double minX,
        ref double minY,
        ref double maxX,
        ref double maxY,
        ref bool hasPt)
    {
        double x = hasTx ? (pt.X * tx.M11 + pt.Y * tx.M21 + tx.OffsetX) : pt.X;
        double y = hasTx ? (pt.X * tx.M12 + pt.Y * tx.M22 + tx.OffsetY) : pt.Y;
        if (!hasPt)
        {
            minX = maxX = x;
            minY = maxY = y;
            hasPt = true;
        }
        else
        {
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
    }

    private static PortableMatrix3x2 MultiplyMatrices(in PortableMatrix3x2 a, in PortableMatrix3x2 b)
    {
        if (a.IsIdentity) return b;
        if (b.IsIdentity) return a;
        return new PortableMatrix3x2(
            a.M11 * b.M11 + a.M12 * b.M21,
            a.M11 * b.M12 + a.M12 * b.M22,
            a.M21 * b.M11 + a.M22 * b.M21,
            a.M21 * b.M12 + a.M22 * b.M22,
            a.OffsetX * b.M11 + a.OffsetY * b.M21 + b.OffsetX,
            a.OffsetX * b.M12 + a.OffsetY * b.M22 + b.OffsetY);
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

        PortableRect ba = ComputeFallbackBounds(first, resultTransform);
        PortableRect bb = ComputeFallbackBounds(second, resultTransform);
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
                if (float.IsFinite(bounds.Width) && float.IsFinite(bounds.Height) && bounds.Width > 0f && bounds.Height > 0f)
                {
                    combinedBounds = new PortableRect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
                }
            }
        }

        double flatTol = double.IsFinite(tolerance) && tolerance > 1e-4 ? tolerance : 0.25;
        List<PortablePathFigure> figsA = FlattenOperandToPolygons(first, resultTransform, flatTol);
        List<PortablePathFigure> figsB = FlattenOperandToPolygons(second, resultTransform, flatTol);
        var outFigures = new List<PortablePathFigure>();
        PortableFillRule outFillRule = PortableFillRule.Nonzero;

        switch (mode)
        {
            case PortableGeometryCombineMode.Intersect:
            {
                if (!ba.IsEmpty && !bb.IsEmpty)
                {
                    if (TryExtractSingleAxisAlignedRect(figsA, out PortableRect ra) &&
                        TryExtractSingleAxisAlignedRect(figsB, out PortableRect rb))
                    {
                        PortableRect inter = IntersectRects(ra, rb);
                        if (!inter.IsEmpty)
                        {
                            outFigures.Add(MakeRectFigure(inter));
                            combinedBounds = inter;
                        }
                        else
                        {
                            combinedBounds = PortableRect.Empty;
                        }
                    }
                    else if (TryExtractSingleAxisAlignedRect(figsB, out PortableRect clipRect))
                    {
                        for (int i = 0; i < figsA.Count; i++)
                        {
                            PortablePathFigure? clipped = ClipPolygonToRect(figsA[i], clipRect);
                            if (clipped is not null) outFigures.Add(clipped);
                        }
                    }
                    else if (TryExtractSingleAxisAlignedRect(figsA, out PortableRect clipRectA))
                    {
                        for (int i = 0; i < figsB.Count; i++)
                        {
                            PortablePathFigure? clipped = ClipPolygonToRect(figsB[i], clipRectA);
                            if (clipped is not null) outFigures.Add(clipped);
                        }
                    }
                    else
                    {
                        PortableRect inter = !combinedBounds.IsEmpty ? combinedBounds : IntersectRects(ba, bb);
                        if (!inter.IsEmpty)
                        {
                            outFigures.Add(MakeRectFigure(inter));
                            combinedBounds = inter;
                        }
                    }
                }
                else
                {
                    combinedBounds = PortableRect.Empty;
                }
                break;
            }

            case PortableGeometryCombineMode.Xor:
                outFillRule = PortableFillRule.EvenOdd;
                outFigures.AddRange(figsA);
                outFigures.AddRange(figsB);
                break;

            case PortableGeometryCombineMode.Exclude:
                if (TryExtractSingleAxisAlignedRect(figsA, out PortableRect ea) &&
                    TryExtractSingleAxisAlignedRect(figsB, out PortableRect eb))
                {
                    AddRectDifferenceFigures(ea, eb, outFigures);
                }
                else
                {
                    outFillRule = PortableFillRule.EvenOdd;
                    outFigures.AddRange(figsA);
                    if (!ba.IsEmpty && !bb.IsEmpty)
                    {
                        PortableRect inter = IntersectRects(ba, bb);
                        if (!inter.IsEmpty)
                        {
                            for (int i = 0; i < figsB.Count; i++)
                            {
                                PortablePathFigure? clipped = ClipPolygonToRect(figsB[i], ba);
                                if (clipped is not null) outFigures.Add(clipped);
                            }
                        }
                    }
                }
                break;

            default: // Union
                outFillRule = PortableFillRule.Nonzero;
                outFigures.AddRange(figsA);
                outFigures.AddRange(figsB);
                break;
        }

        if (outFigures.Count == 0)
        {
            combinedBounds = PortableRect.Empty;
        }
        else if (combinedBounds.IsEmpty)
        {
            combinedBounds = ComputePolygonsBounds(outFigures);
        }

        return new PortableGeometryPath
        {
            Kind = PortableGeometryPathKind.Path,
            FillRule = outFillRule,
            Transform = PortableMatrix3x2.Identity,
            Bounds = combinedBounds,
            Figures = outFigures.ToArray(),
        };
    }

    private static List<PortablePathFigure> FlattenOperandToPolygons(
        PortableGeometryOperand operand,
        in PortableMatrix3x2 worldTransform,
        double tolerance)
    {
        var result = new List<PortablePathFigure>();
        CollectFlattenedOperand(operand, worldTransform, tolerance, result);
        return result;
    }

    private static void CollectFlattenedOperand(
        PortableGeometryOperand operand,
        in PortableMatrix3x2 worldTransform,
        double tolerance,
        List<PortablePathFigure> output)
    {
        switch (operand.Kind)
        {
            case PortableGeometryOperandKind.Path when operand.Path is not null:
                FlattenPath(operand.Path, worldTransform, tolerance, output);
                break;
            case PortableGeometryOperandKind.Group:
            case PortableGeometryOperandKind.Combined:
            {
                PortableMatrix3x2 combined = Multiply(operand.Transform, worldTransform);
                for (int i = 0; i < operand.Children.Length; i++)
                {
                    CollectFlattenedOperand(operand.Children[i], combined, tolerance, output);
                }
                break;
            }
        }
    }

    private static void FlattenPath(
        PortableGeometryPath path,
        in PortableMatrix3x2 extraTransform,
        double tolerance,
        List<PortablePathFigure> output)
    {
        PortableMatrix3x2 m = Multiply(path.Transform, extraTransform);
        if (path.Figures is null || path.Figures.Length == 0)
        {
            if (!path.Bounds.IsEmpty && path.Bounds.Width > 0 && path.Bounds.Height > 0)
            {
                PortablePoint p0 = TransformPt(m, path.Bounds.X, path.Bounds.Y);
                PortablePoint p1 = TransformPt(m, path.Bounds.X + path.Bounds.Width, path.Bounds.Y);
                PortablePoint p2 = TransformPt(m, path.Bounds.X + path.Bounds.Width, path.Bounds.Y + path.Bounds.Height);
                PortablePoint p3 = TransformPt(m, path.Bounds.X, path.Bounds.Y + path.Bounds.Height);
                output.Add(new PortablePathFigure
                {
                    StartPoint = p0,
                    IsClosed = true,
                    IsFilled = true,
                    Segments =
                    [
                        PortablePathSegment.Line(p1, isSmoothJoin: false, isStroked: true),
                        PortablePathSegment.Line(p2, isSmoothJoin: false, isStroked: true),
                        PortablePathSegment.Line(p3, isSmoothJoin: false, isStroked: true),
                    ],
                });
            }
            return;
        }

        for (int fi = 0; fi < path.Figures.Length; fi++)
        {
            PortablePathFigure fig = path.Figures[fi];
            if (!fig.IsFilled) continue;
            PortablePoint start = TransformPt(m, fig.StartPoint.X, fig.StartPoint.Y);
            PortablePoint cur = start;
            var segs = new List<PortablePathSegment>(fig.Segments.Length * 2);

            for (int si = 0; si < fig.Segments.Length; si++)
            {
                PortablePathSegment seg = fig.Segments[si];
                switch (seg.Kind)
                {
                    case PortablePathSegmentKind.Line:
                    {
                        PortablePoint p1 = TransformPt(m, seg.Point1.X, seg.Point1.Y);
                        segs.Add(PortablePathSegment.Line(p1, seg.IsSmoothJoin, seg.IsStroked));
                        cur = p1;
                        break;
                    }
                    case PortablePathSegmentKind.QuadraticBezier:
                    {
                        PortablePoint c = TransformPt(m, seg.Point1.X, seg.Point1.Y);
                        PortablePoint end = TransformPt(m, seg.Point2.X, seg.Point2.Y);
                        int steps = 8;
                        for (int k = 1; k <= steps; k++)
                        {
                            double t = k / (double)steps;
                            double u = 1.0 - t;
                            double px = u * u * cur.X + 2 * u * t * c.X + t * t * end.X;
                            double py = u * u * cur.Y + 2 * u * t * c.Y + t * t * end.Y;
                            segs.Add(PortablePathSegment.Line(new PortablePoint(px, py), seg.IsSmoothJoin, seg.IsStroked));
                        }
                        cur = end;
                        break;
                    }
                    case PortablePathSegmentKind.CubicBezier:
                    {
                        PortablePoint c1 = TransformPt(m, seg.Point1.X, seg.Point1.Y);
                        PortablePoint c2 = TransformPt(m, seg.Point2.X, seg.Point2.Y);
                        PortablePoint end = TransformPt(m, seg.Point3.X, seg.Point3.Y);
                        int steps = 8;
                        for (int k = 1; k <= steps; k++)
                        {
                            double t = k / (double)steps;
                            double u = 1.0 - t;
                            double px = u * u * u * cur.X + 3 * u * u * t * c1.X + 3 * u * t * t * c2.X + t * t * t * end.X;
                            double py = u * u * u * cur.Y + 3 * u * u * t * c1.Y + 3 * u * t * t * c2.Y + t * t * t * end.Y;
                            segs.Add(PortablePathSegment.Line(new PortablePoint(px, py), seg.IsSmoothJoin, seg.IsStroked));
                        }
                        cur = end;
                        break;
                    }
                    default:
                    {
                        PortablePoint end = TransformPt(m, seg.Point1.X, seg.Point1.Y);
                        segs.Add(PortablePathSegment.Line(end, seg.IsSmoothJoin, seg.IsStroked));
                        cur = end;
                        break;
                    }
                }
            }

            if (segs.Count > 0)
            {
                output.Add(new PortablePathFigure
                {
                    StartPoint = start,
                    IsClosed = fig.IsClosed,
                    IsFilled = true,
                    Segments = segs.ToArray(),
                });
            }
        }
    }

    private static PortablePoint TransformPt(in PortableMatrix3x2 m, double x, double y)
        => new(x * m.M11 + y * m.M21 + m.OffsetX, x * m.M12 + y * m.M22 + m.OffsetY);

    private static PortableRect IntersectRects(in PortableRect a, in PortableRect b)
    {
        if (a.IsEmpty || b.IsEmpty) return PortableRect.Empty;
        double x0 = Math.Max(a.X, b.X);
        double y0 = Math.Max(a.Y, b.Y);
        double x1 = Math.Min(a.X + a.Width, b.X + b.Width);
        double y1 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        return x1 > x0 && y1 > y0 ? new PortableRect(x0, y0, x1 - x0, y1 - y0) : PortableRect.Empty;
    }

    private static PortablePathFigure MakeRectFigure(in PortableRect r) => new()
    {
        StartPoint = new PortablePoint(r.X, r.Y),
        IsClosed = true,
        IsFilled = true,
        Segments =
        [
            PortablePathSegment.Line(new PortablePoint(r.X + r.Width, r.Y), isSmoothJoin: false, isStroked: true),
            PortablePathSegment.Line(new PortablePoint(r.X + r.Width, r.Y + r.Height), isSmoothJoin: false, isStroked: true),
            PortablePathSegment.Line(new PortablePoint(r.X, r.Y + r.Height), isSmoothJoin: false, isStroked: true),
        ],
    };

    private static void AddRectDifferenceFigures(in PortableRect a, in PortableRect b, List<PortablePathFigure> output)
    {
        PortableRect inter = IntersectRects(a, b);
        if (inter.IsEmpty)
        {
            if (!a.IsEmpty && a.Width > 0 && a.Height > 0) output.Add(MakeRectFigure(a));
            return;
        }
        double aRight = a.X + a.Width, aBot = a.Y + a.Height;
        double iRight = inter.X + inter.Width, iBot = inter.Y + inter.Height;
        // Top strip
        if (inter.Y > a.Y) output.Add(MakeRectFigure(new PortableRect(a.X, a.Y, a.Width, inter.Y - a.Y)));
        // Bottom strip
        if (iBot < aBot) output.Add(MakeRectFigure(new PortableRect(a.X, iBot, a.Width, aBot - iBot)));
        // Left middle strip
        if (inter.X > a.X) output.Add(MakeRectFigure(new PortableRect(a.X, inter.Y, inter.X - a.X, inter.Height)));
        // Right middle strip
        if (iRight < aRight) output.Add(MakeRectFigure(new PortableRect(iRight, inter.Y, aRight - iRight, inter.Height)));
    }

    private static bool TryExtractSingleAxisAlignedRect(List<PortablePathFigure> figures, out PortableRect rect)
    {
        rect = PortableRect.Empty;
        if (figures.Count != 1) return false;
        PortablePathFigure fig = figures[0];
        if (!fig.IsClosed || fig.Segments.Length is < 3 or > 4) return false;

        var pts = new List<PortablePoint>(5) { fig.StartPoint };
        for (int i = 0; i < fig.Segments.Length; i++)
        {
            if (fig.Segments[i].Kind != PortablePathSegmentKind.Line) return false;
            PortablePoint p = fig.Segments[i].Point1;
            if (i == fig.Segments.Length - 1 &&
                Math.Abs(p.X - fig.StartPoint.X) < 1e-4 &&
                Math.Abs(p.Y - fig.StartPoint.Y) < 1e-4)
            {
                break;
            }
            pts.Add(p);
        }
        if (pts.Count != 4) return false;

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < 4; i++)
        {
            minX = Math.Min(minX, pts[i].X);
            minY = Math.Min(minY, pts[i].Y);
            maxX = Math.Max(maxX, pts[i].X);
            maxY = Math.Max(maxY, pts[i].Y);
        }
        for (int i = 0; i < 4; i++)
        {
            bool xOk = Math.Abs(pts[i].X - minX) < 1e-4 || Math.Abs(pts[i].X - maxX) < 1e-4;
            bool yOk = Math.Abs(pts[i].Y - minY) < 1e-4 || Math.Abs(pts[i].Y - maxY) < 1e-4;
            if (!xOk || !yOk) return false;
        }
        if (maxX <= minX || maxY <= minY) return false;
        rect = new PortableRect(minX, minY, maxX - minX, maxY - minY);
        return true;
    }

    private static PortablePathFigure? ClipPolygonToRect(PortablePathFigure fig, in PortableRect clip)
    {
        var poly = new List<PortablePoint>(fig.Segments.Length + 1) { fig.StartPoint };
        for (int i = 0; i < fig.Segments.Length; i++)
        {
            poly.Add(fig.Segments[i].Point1);
        }
        double left = clip.X, right = clip.X + clip.Width, top = clip.Y, bottom = clip.Y + clip.Height;
        poly = ClipHalfPlane(poly, p => p.X >= left, (a, b) => IntersectVertical(a, b, left));
        poly = ClipHalfPlane(poly, p => p.X <= right, (a, b) => IntersectVertical(a, b, right));
        poly = ClipHalfPlane(poly, p => p.Y >= top, (a, b) => IntersectHorizontal(a, b, top));
        poly = ClipHalfPlane(poly, p => p.Y <= bottom, (a, b) => IntersectHorizontal(a, b, bottom));
        if (poly.Count < 3) return null;
        var segs = new PortablePathSegment[poly.Count - 1];
        for (int i = 1; i < poly.Count; i++)
        {
            segs[i - 1] = PortablePathSegment.Line(poly[i], isSmoothJoin: false, isStroked: true);
        }
        return new PortablePathFigure
        {
            StartPoint = poly[0],
            IsClosed = true,
            IsFilled = true,
            Segments = segs,
        };
    }

    private static List<PortablePoint> ClipHalfPlane(
        List<PortablePoint> input,
        Func<PortablePoint, bool> inside,
        Func<PortablePoint, PortablePoint, PortablePoint> intersect)
    {
        var output = new List<PortablePoint>(input.Count);
        if (input.Count == 0) return output;
        PortablePoint prev = input[^1];
        bool prevIn = inside(prev);
        for (int i = 0; i < input.Count; i++)
        {
            PortablePoint cur = input[i];
            bool curIn = inside(cur);
            if (curIn)
            {
                if (!prevIn) output.Add(intersect(prev, cur));
                output.Add(cur);
            }
            else if (prevIn)
            {
                output.Add(intersect(prev, cur));
            }
            prev = cur;
            prevIn = curIn;
        }
        return output;
    }

    private static PortablePoint IntersectVertical(PortablePoint a, PortablePoint b, double x)
    {
        double dx = b.X - a.X;
        double t = Math.Abs(dx) < 1e-12 ? 0.0 : (x - a.X) / dx;
        return new PortablePoint(x, a.Y + t * (b.Y - a.Y));
    }

    private static PortablePoint IntersectHorizontal(PortablePoint a, PortablePoint b, double y)
    {
        double dy = b.Y - a.Y;
        double t = Math.Abs(dy) < 1e-12 ? 0.0 : (y - a.Y) / dy;
        return new PortablePoint(a.X + t * (b.X - a.X), y);
    }

    private static PortableRect ComputePolygonsBounds(List<PortablePathFigure> figures)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (int fi = 0; fi < figures.Count; fi++)
        {
            PortablePathFigure fig = figures[fi];
            minX = Math.Min(minX, fig.StartPoint.X); minY = Math.Min(minY, fig.StartPoint.Y);
            maxX = Math.Max(maxX, fig.StartPoint.X); maxY = Math.Max(maxY, fig.StartPoint.Y);
            for (int si = 0; si < fig.Segments.Length; si++)
            {
                PortablePoint p = fig.Segments[si].Point1;
                minX = Math.Min(minX, p.X); minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X); maxY = Math.Max(maxY, p.Y);
            }
        }
        return maxX > minX && maxY > minY
            ? new PortableRect(minX, minY, maxX - minX, maxY - minY)
            : PortableRect.Empty;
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
    private int _visiblePopupCount;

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

        bool useSingleSurfaceOverlay =
            OperatingSystem.IsBrowser() || OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();

        FerroWpfWindowHost host;
        if (!useSingleSurfaceOverlay && _provider.IsAvailable)
        {
            host = _provider.CreateWindowHost(
                opts,
                FerroHostWindowFlags.Popup | FerroHostWindowFlags.NonActivating);
            try
            {
                ILibreWpfCompositionTarget createdTarget = _provider.CreateCompositionTarget(host);
                if (opts.TransparentFramebuffer && createdTarget is FerroWpfCompositionTarget ferroTarget)
                {
                    ferroTarget.SetClearColor(0x00000000u);
                }
            }
            catch (FerroHostException)
            {
            }
        }
        else
        {
            ulong id = Interlocked.Increment(ref _nextSyntheticPopupId);
            host = FerroWpfWindowHost.CreateSynthetic(id, _provider.TryGetSharedDispatcherPump(), opts);
        }

        double scale = useSingleSurfaceOverlay
            ? (_provider.ActivePortableServices?.WindowActivation.PrimaryHost?.ScaleFactor is > 0.0 and var s ? s : 1.0)
            : (host.ScaleFactor > 0.0 ? host.ScaleFactor : 1.0);
        int dipX = (int)Math.Round(request.PopupScreenDeviceX / scale);
        int dipY = (int)Math.Round(request.PopupScreenDeviceY / scale);
        if (request.PopupScreenDeviceX != 0 || request.PopupScreenDeviceY != 0)
        {
            host.SetPosition(dipX, dipY);
        }

        IFerroPresentationSourceAdapter? realSource = FerroPresentationSourceFactory.TryCreate(scale);
        if (realSource is not null)
        {
            host.AttachPresentationSource(realSource, ownsSource: true);
            realSource.SetClientOrigin(request.PopupScreenDeviceX, request.PopupScreenDeviceY);
        }

        var record = new PopupRecord(host, request, realSource, useSingleSurfaceOverlay)
        {
            OverlayOffsetX = (float)(request.PopupScreenDeviceX / scale),
            OverlayOffsetY = (float)(request.PopupScreenDeviceY / scale),
        };
        object key = realSource?.RawSource ?? record;
        lock (_gate)
        {
            _popups[key] = record;
        }

        presentationSource = key;
        return true;
    }

    public bool TrySetPopupPosition(object presentationSource, int x, int y)
    {
        if (!TryGetRecord(presentationSource, out PopupRecord? record)) return false;
        double scale = record.IsOverlay
            ? (_provider.ActivePortableServices?.WindowActivation.PrimaryHost?.ScaleFactor is > 0.0 and var s ? s : 1.0)
            : (record.Host.ScaleFactor > 0.0 ? record.Host.ScaleFactor : 1.0);
        record.OverlayOffsetX = (float)(x / scale);
        record.OverlayOffsetY = (float)(y / scale);
        record.Host.SetPosition((int)Math.Round(x / scale), (int)Math.Round(y / scale));
        record.Source?.SetClientOrigin(x, y);
        if (record.IsOverlay && record.Host.IsVisible)
        {
            _provider.ActivePortableServices?.WindowActivation.PrimaryHost?.MarkRenderDirty();
        }
        return true;
    }

    public bool TrySetPopupSize(object presentationSource, int width, int height)
    {
        if (!TryGetRecord(presentationSource, out PopupRecord? record)) return false;
        double scale = record.IsOverlay
            ? (_provider.ActivePortableServices?.WindowActivation.PrimaryHost?.ScaleFactor is > 0.0 and var s ? s : 1.0)
            : (record.Host.ScaleFactor > 0.0 ? record.Host.ScaleFactor : 1.0);
        record.Host.SetClientSize(Math.Max(1.0, width / scale), Math.Max(1.0, height / scale));
        if (record.IsOverlay && record.Host.IsVisible)
        {
            _provider.ActivePortableServices?.WindowActivation.PrimaryHost?.MarkRenderDirty();
        }
        return true;
    }

    public bool TryShowPopup(object presentationSource)
    {
        if (!TryGetRecord(presentationSource, out PopupRecord? record)) return false;
        bool wasVisible = record.Host.IsVisible;
        if (record.Source?.RootVisual is { } rv)
        {
            record.Host.RootVisual = rv;
        }
        record.Host.Show();
        if (!wasVisible && record.Host.IsVisible)
        {
            Interlocked.Increment(ref _visiblePopupCount);
        }
        if (record.IsOverlay)
        {
            _provider.ActivePortableServices?.WindowActivation.PrimaryHost?.MarkRenderDirty();
        }
        return true;
    }

    public bool TryHidePopup(object presentationSource)
    {
        if (!TryGetRecord(presentationSource, out PopupRecord? record)) return false;
        bool wasVisible = record.Host.IsVisible;
        record.Host.Hide();
        if (wasVisible && !record.Host.IsVisible)
        {
            Interlocked.Decrement(ref _visiblePopupCount);
        }
        if (record.IsOverlay)
        {
            _provider.ActivePortableServices?.WindowActivation.PrimaryHost?.MarkRenderDirty();
        }
        return true;
    }

    public bool TrySetPopupHitTestable(object presentationSource, bool hitTestable)
    {
        if (!TryGetRecord(presentationSource, out PopupRecord? record)) return false;
        record.IsHitTestable = hitTestable;
        record.Host.SetChromeFlags(
            FerroHostWindowFlags.InputTransparent,
            hitTestable ? FerroHostWindowFlags.None : FerroHostWindowFlags.InputTransparent);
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

        FerroEventLoop? loop = _provider.TryGetOrCreateEventLoop();
        if (loop is not null && !loop.IsDisposed)
        {
            try
            {
                FerroHostScreenInfo[] screens = loop.EnumerateScreens();
                if (screens.Length > 0)
                {
                    double cx = targetBounds.X + targetBounds.Width * 0.5;
                    double cy = targetBounds.Y + targetBounds.Height * 0.5;
                    int chosen = -1;
                    int primaryIdx = 0;
                    for (int i = 0; i < screens.Length; i++)
                    {
                        ref readonly FerroHostScreenInfo s = ref screens[i];
                        if (s.IsPrimary != 0u) primaryIdx = i;
                        double scale = float.IsFinite(s.Scaling) && s.Scaling > 0f && s.Scaling <= 8f ? s.Scaling : 1.0;
                        double sx = s.BoundsX / scale;
                        double sy = s.BoundsY / scale;
                        double sw = s.BoundsW / scale;
                        double sh = s.BoundsH / scale;
                        if (cx >= sx && cx < sx + sw && cy >= sy && cy < sy + sh)
                        {
                            chosen = i;
                            break;
                        }
                    }

                    ref readonly FerroHostScreenInfo picked = ref screens[chosen >= 0 ? chosen : primaryIdx];
                    double pScale = float.IsFinite(picked.Scaling) && picked.Scaling > 0f && picked.Scaling <= 8f ? picked.Scaling : 1.0;
                    var screenRect = new PortableRect(
                        picked.BoundsX / pScale,
                        picked.BoundsY / pScale,
                        picked.BoundsW / pScale,
                        picked.BoundsH / pScale);
                    var workRect = picked.WorkW > 0 && picked.WorkH > 0
                        ? new PortableRect(
                            picked.WorkX / pScale,
                            picked.WorkY / pScale,
                            picked.WorkW / pScale,
                            picked.WorkH / pScale)
                        : screenRect;
                    if (screenRect.Width > 0 && screenRect.Height > 0)
                    {
                        bounds = new PortablePopupPlacementBounds(
                            PortablePopupPlacementBoundsKind.NativeScreen,
                            screenRect,
                            workRect);
                        return true;
                    }
                }
            }
            catch (FerroHostException)
            {
            }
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

    internal bool HasAnyDirtyVisiblePopup()
    {
        if (Volatile.Read(ref _visiblePopupCount) <= 0)
        {
            return false;
        }

        lock (_gate)
        {
            foreach (PopupRecord record in _popups.Values)
            {
                if (!record.Host.IsDisposed && record.Host.IsVisible && record.Host.RenderDirty)
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal void CollectVisibleOverlays(List<PortableOverlayVisual> destination)
    {
        destination.Clear();
        if (Volatile.Read(ref _visiblePopupCount) <= 0)
        {
            return;
        }

        lock (_gate)
        {
            foreach (PopupRecord record in _popups.Values)
            {
                if (!record.IsOverlay || record.Host.IsDisposed || !record.Host.IsVisible)
                {
                    continue;
                }

                object? root = record.Source?.RootVisual ?? record.Host.RootVisual;
                if (root is not null)
                {
                    destination.Add(new PortableOverlayVisual(
                        root,
                        record.OverlayOffsetX,
                        record.OverlayOffsetY,
                        record.IsHitTestable));
                }
            }
        }
    }

    internal void RenderDirtyPopups(double timestampSec)
    {
        if (Volatile.Read(ref _visiblePopupCount) <= 0)
        {
            return;
        }

        PopupRecord[] snapshot;
        lock (_gate)
        {
            if (_popups.Count == 0) return;
            snapshot = _popups.Values.ToArray();
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            PopupRecord record = snapshot[i];
            if (record.IsOverlay)
            {
                continue;
            }
            FerroWpfWindowHost host = record.Host;
            if (host.IsDisposed || !host.IsVisible)
            {
                continue;
            }

            if (host.ConsumeRenderDirty() && host.FerroCompositionTarget is { HasNativeTarget: true } target)
            {
                object? root = record.Source?.RootVisual ?? host.RootVisual;
                if (root is not null)
                {
                    target.SyncVisualTree(root);
                }
                target.SubmitAndRender(timestampSec);
                host.MarkFramePresented();
            }
        }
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

        if (record.Host.IsVisible)
        {
            Interlocked.Decrement(ref _visiblePopupCount);
            if (record.IsOverlay)
            {
                _provider.ActivePortableServices?.WindowActivation.PrimaryHost?.MarkRenderDirty();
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
        Volatile.Write(ref _visiblePopupCount, 0);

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
        public PopupRecord(
            FerroWpfWindowHost host,
            PortablePopupCreateRequest request,
            IFerroPresentationSourceAdapter? source,
            bool isOverlay = false)
        {
            Host = host;
            Request = request;
            Source = source;
            IsOverlay = isOverlay;
            IsHitTestable = true;
        }

        public FerroWpfWindowHost Host { get; }
        public PortablePopupCreateRequest Request { get; }
        public IFerroPresentationSourceAdapter? Source { get; }
        public bool IsOverlay { get; }
        public float OverlayOffsetX { get; set; }
        public float OverlayOffsetY { get; set; }
        public bool IsHitTestable { get; set; }
    }
}

/// <summary>
/// Bridges WPF <c>Window</c> activation callbacks registered on
/// <see cref="IPortableWindowActivationServiceRegistrar"/> to <see cref="FerroWpfWindowHost"/>,
/// portable presentation source, <see cref="FerroWpfCompositionTarget"/>,
/// WPF <c>MediaContext</c> rendering, and WPF <c>Dispatcher</c> timer/operation scheduling.
/// </summary>
public sealed class FerroWindowActivationBridge : IDisposable
{
    private const int WmShowWindow = 0x0018;
    private static readonly TimeSpan BackgroundFlushTimeout = TimeSpan.FromMilliseconds(4);
    private static readonly TimeSpan IdleFlushTimeout = TimeSpan.FromMilliseconds(16);
    private static readonly bool s_tracePerf = Environment.GetEnvironmentVariable("FERRO_WPF_TRACE_PERF") == "1";

    private readonly FerroWpfBackendProvider _provider;
    private readonly FerroPopupService _popupService;
    private readonly object _gate = new();
    private readonly Dictionary<object, FerroWpfWindowHost> _hostsByWindow = new(ReferenceEqualityComparer.Instance);
    private readonly List<FerroWpfWindowHost> _orderedHosts = new();
    private readonly List<FerroWpfWindowHost> _hostScratch = new();
    private readonly List<PortableOverlayVisual> _overlayScratch = new();
    private ulong _nextSyntheticWindowId = 0x2000_0000UL;
    private int _idleWorkPending;
    private int _consecutiveNoopIdleFlushes;
    private bool _disposed;
    private bool _hasPendingExternalSurface;
    private FerroHostRawHandles _pendingExternalSurfaceHandles;
    private uint _pendingExternalSurfaceWidth;
    private uint _pendingExternalSurfaceHeight;
    private float _pendingExternalSurfaceScale = 1f;

    internal void SetPendingExternalSurface(in FerroHostRawHandles handles, uint width, uint height, float scale)
    {
        lock (_gate)
        {
            _pendingExternalSurfaceHandles = handles;
            _pendingExternalSurfaceWidth = Math.Max(1u, width);
            _pendingExternalSurfaceHeight = Math.Max(1u, height);
            _pendingExternalSurfaceScale = float.IsFinite(scale) && scale is > 0f and <= 8f ? scale : 1f;
            _hasPendingExternalSurface = handles.WindowKind != FerroHostRawWindowKind.None && handles.WindowPtr != 0UL;
        }
    }

    internal void ClearPendingExternalSurface()
    {
        lock (_gate)
        {
            _hasPendingExternalSurface = false;
            _pendingExternalSurfaceHandles = default;
        }
    }

    internal FerroWindowActivationBridge(FerroWpfBackendProvider provider, FerroPopupService popupService)
    {
        _provider = provider;
        _popupService = popupService;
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

    /// <summary>
    /// Captures a PNG screenshot of the active primary FerroUI WPF window's live compositor surface.
    /// Prefers the first visible non-disposed host so hidden helper windows (e.g. DevExpress) are skipped.
    /// </summary>
    public byte[] TryEncodePrimaryWindowPng()
    {
        FerroWpfWindowHost? host = null;
        lock (_gate)
        {
            for (int i = 0; i < _orderedHosts.Count; i++)
            {
                FerroWpfWindowHost candidate = _orderedHosts[i];
                if (!candidate.IsDisposed && candidate.IsVisible && candidate.FerroCompositionTarget is { HasNativeTarget: true })
                {
                    host = candidate;
                    break;
                }
            }
            if (host is null)
            {
                for (int i = 0; i < _orderedHosts.Count; i++)
                {
                    FerroWpfWindowHost candidate = _orderedHosts[i];
                    if (!candidate.IsDisposed && candidate.FerroCompositionTarget is { HasNativeTarget: true })
                    {
                        host = candidate;
                        break;
                    }
                }
            }
        }

        if (host?.FerroCompositionTarget is not { HasNativeTarget: true } target)
        {
            return Array.Empty<byte>();
        }

        if (host.RootVisual is { } rv)
        {
            _popupService.CollectVisibleOverlays(_overlayScratch);
            AppendSecondaryWindowOverlays(host, _overlayScratch);
            if (_overlayScratch.Count > 0)
            {
                target.SyncVisualTree(rv, CollectionsMarshal.AsSpan(_overlayScratch));
            }
            else
            {
                target.SyncVisualTree(rv);
            }
        }
        target.SubmitAndRender(0.0);
        return target.EncodePng();
    }

    public PortableWindowActivationCallbacks CreateCallbacks()
    {
        return new PortableWindowActivationCallbacks(
            activate: window => ActivateWindow(window, hidden: false),
            show: activation => ShowWindow((FerroWpfWindowHost)activation),
            hide: activation => HideWindow((FerroWpfWindowHost)activation),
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
                var host = (FerroWpfWindowHost)activation;
                int styleInt = windowStyle is IConvertible sc ? sc.ToInt32(null) : 1;
                int resizeInt = resizeMode is IConvertible rc ? rc.ToInt32(null) : 2;
                LibreWpfWindowBorderStyle border = styleInt == 0
                    ? LibreWpfWindowBorderStyle.None
                    : LibreWpfWindowBorderStyle.Full;
                host.SetBorderStyle(border);

                const FerroHostWindowFlags resizeMask =
                    FerroHostWindowFlags.Resizable | FerroHostWindowFlags.Minimizable | FerroHostWindowFlags.Maximizable;
                FerroHostWindowFlags resizeValues = resizeInt switch
                {
                    0 => FerroHostWindowFlags.None,
                    1 => FerroHostWindowFlags.Minimizable,
                    _ => resizeMask,
                };
                host.SetChromeFlags(resizeMask, resizeValues);
            },
            close: activation => ((FerroWpfWindowHost)activation).Close(),
            run: activation => RunHostLoop((FerroWpfWindowHost)activation, continueRunning: null),
            dispose: activation => DisposeActivation((FerroWpfWindowHost)activation),
            dragMove: activation => ((FerroWpfWindowHost)activation).TryBeginMoveDrag(),
            getHandle: activation => ((FerroWpfWindowHost)activation).PresentationSourceHandle,
            requestActivation: activation =>
            {
                var host = (FerroWpfWindowHost)activation;
                if (host.IsDisposed) return false;
                host.Activate();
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
            })
        {
            CreateHidden = window => ActivateWindow(window, hidden: true),
            AttachRoot = activation => AttachWindowRoot((FerroWpfWindowHost)activation),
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
            Width = 1024.0,
            Height = 720.0,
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

        FerroWpfWindowHost host;
        if (_provider.IsAvailable)
        {
            host = (FerroWpfWindowHost)_provider.CreateWindowHost(options);
            try
            {
                ILibreWpfCompositionTarget createdTarget = _provider.CreateCompositionTarget(host);
                if (createdTarget is FerroWpfCompositionTarget ferroTarget)
                {
                    if (options.TransparentFramebuffer)
                    {
                        ferroTarget.SetClearColor(0x00000000u);
                    }
                    else if (IsExternalPumped)
                    {
                        // Soft neutral light slate backdrop for single-surface browser/mobile viewports
                        // so fixed-size / SizeToContent windows don't float over harsh pure black.
                        ferroTarget.SetClearColor(0xF1F5F9FFu);
                    }
                    bool hasPending;
                    FerroHostRawHandles pendingHandles;
                    uint pendingW;
                    uint pendingH;
                    float pendingScale;
                    lock (_gate)
                    {
                        hasPending = _hasPendingExternalSurface && _orderedHosts.Count == 0;
                        pendingHandles = _pendingExternalSurfaceHandles;
                        pendingW = _pendingExternalSurfaceWidth;
                        pendingH = _pendingExternalSurfaceHeight;
                        pendingScale = _pendingExternalSurfaceScale;
                    }
                    if (hasPending)
                    {
                        host.AttachExternalSurface(in pendingHandles, pendingW, pendingH, pendingScale);
                    }
                }
            }
            catch (FerroHostException)
            {
            }
        }
        else
        {
            host = FerroWpfWindowHost.CreateSynthetic(
                Interlocked.Increment(ref _nextSyntheticWindowId),
                _provider.TryGetSharedDispatcherPump(),
                options);
        }

        double scale = host.ScaleFactor > 0.0 ? host.ScaleFactor : 1.0;
        IFerroPresentationSourceAdapter? presentationSource = FerroPresentationSourceFactory.TryCreate(scale);
        if (presentationSource is not null)
        {
            // Defer attaching presentationSource.RootVisual until ShowWindow, after
            // Window.TryCreatePortableWindow stores the returned activation object.
            host.AttachPresentationSource(presentationSource, ownsSource: true);
        }
        else if (!hidden)
        {
            host.RootVisual = window;
        }

        if (PortableWpfServiceRegistry.TryGetWindowActivationService(
                PortableWpfServiceKey.PresentationFramework,
                out IPortableWindowActivationServiceRegistrar activationService))
        {
            IDisposable? mediaReg = null;
            IDisposable? idleReg = null;
            _ = activationService.TryRegisterMediaContextRenderService(
                window,
                (_, _) => host.MarkRenderDirty(),
                out mediaReg);
            _ = activationService.TryRegisterDispatcherIdleWorkNotification(
                window,
                () =>
                {
                    if (Interlocked.Exchange(ref _idleWorkPending, 1) == 0)
                    {
                        _provider.TryGetSharedDispatcherPump()?.Wake();
                    }
                },
                out idleReg);
            host.SetLifecycleRegistrations(mediaReg, idleReg);
        }

        lock (_gate)
        {
            _hostsByWindow[window] = host;
            _orderedHosts.Add(host);
        }

        return host;
    }

    private static void AttachWindowRoot(FerroWpfWindowHost host)
    {
        if (host.IsDisposed) return;

        if (host.PresentationSource is { } src)
        {
            if (src.RootVisual is null && host.SourceWindow is not null)
            {
                src.RootVisual = host.SourceWindow;
            }
            if (host.RootVisual is null && host.SourceWindow is not null)
            {
                host.RootVisual = host.SourceWindow;
            }
            src.SetClientSize(host.Width, host.Height);
        }
    }

    private void ShowWindow(FerroWpfWindowHost host)
    {
        if (host.IsDisposed) return;

        AttachWindowRoot(host);

        host.Show();

        if (host.PresentationSource is { } shownSrc)
        {
            shownSrc.DispatchHwndSourceHook(WmShowWindow, new IntPtr(1), IntPtr.Zero, out _, out _);
        }

        if (host.SourceWindow is not null &&
            PortableWpfServiceRegistry.TryGetWindowActivationService(
                PortableWpfServiceKey.PresentationFramework,
                out IPortableWindowActivationServiceRegistrar activationService))
        {
            if (IsExternalPumped)
            {
                activationService.TrySetActivationState(host.SourceWindow, true);
            }
            TryFlushDispatcherSafe(activationService, host.SourceWindow, "Loaded", TimeSpan.FromMilliseconds(250));
            TryFlushDispatcherSafe(activationService, host.SourceWindow, "Background", TimeSpan.FromMilliseconds(100));
            TryFlushDispatcherSafe(activationService, host.SourceWindow, "ApplicationIdle", TimeSpan.FromMilliseconds(100));
            TryFlushDispatcherSafe(activationService, host.SourceWindow, "Render", TimeSpan.FromMilliseconds(250));
        }

        if (IsExternalPumped)
        {
            FerroWpfWindowHost? primary = PrimaryHost;
            if (primary is not null && !ReferenceEquals(primary, host))
            {
                primary.MarkRenderDirty();
            }
        }
        host.MarkRenderDirty();
    }

    private void HideWindow(FerroWpfWindowHost host)
    {
        if (host.IsDisposed) return;
        host.Hide();
        host.PresentationSource?.DispatchHwndSourceHook(WmShowWindow, IntPtr.Zero, IntPtr.Zero, out _, out _);
        if (IsExternalPumped)
        {
            PrimaryHost?.MarkRenderDirty();
        }
    }

    public FerroWpfWindowHost? ActiveInputHost
    {
        get
        {
            lock (_gate)
            {
                for (int i = _orderedHosts.Count - 1; i >= 0; i--)
                {
                    FerroWpfWindowHost candidate = _orderedHosts[i];
                    if (!candidate.IsDisposed && candidate.IsVisible)
                    {
                        return candidate;
                    }
                }
            }
            return PrimaryHost;
        }
    }

    internal bool TryResolvePointerTarget(
        float x,
        float y,
        out FerroWpfWindowHost? targetHost,
        out float localX,
        out float localY)
    {
        FerroWpfWindowHost? primary = PrimaryHost;
        targetHost = primary;
        localX = x;
        localY = y;
        if (primary is null || !IsExternalPumped)
        {
            return primary is not null;
        }

        lock (_gate)
        {
            for (int i = _orderedHosts.Count - 1; i >= 0; i--)
            {
                FerroWpfWindowHost h = _orderedHosts[i];
                if (h.IsDisposed || !h.IsVisible || ReferenceEquals(h, primary) || h.RootVisual is null)
                {
                    continue;
                }
                ComputeSecondaryWindowOverlayOrigin(primary, h, out float ox, out float oy);
                float hw = (float)Math.Max(1.0, h.Width);
                float hh = (float)Math.Max(1.0, h.Height);
                if (x >= ox && x <= ox + hw && y >= oy && y <= oy + hh)
                {
                    targetHost = h;
                    localX = x - ox;
                    localY = y - oy;
                    return true;
                }
            }
        }
        return true;
    }

    private void AppendSecondaryWindowOverlays(FerroWpfWindowHost primaryHost, List<PortableOverlayVisual> destination)
    {
        if (!IsExternalPumped)
        {
            return;
        }

        lock (_gate)
        {
            for (int i = 0; i < _orderedHosts.Count; i++)
            {
                FerroWpfWindowHost h = _orderedHosts[i];
                if (h.IsDisposed || !h.IsVisible || ReferenceEquals(h, primaryHost) || h.RootVisual is not { } rv)
                {
                    continue;
                }
                ComputeSecondaryWindowOverlayOrigin(primaryHost, h, out float ox, out float oy);
                destination.Add(new PortableOverlayVisual(rv, ox, oy, IsHitTestVisible: true));
            }
        }
    }

    private static void ComputeSecondaryWindowOverlayOrigin(
        FerroWpfWindowHost primary,
        FerroWpfWindowHost secondary,
        out float ox,
        out float oy)
    {
        double pw = Math.Max(1.0, primary.Width);
        double ph = Math.Max(1.0, primary.Height);
        double sw = Math.Max(1.0, secondary.Width);
        double sh = Math.Max(1.0, secondary.Height);

        if (secondary.PosX != 0 || secondary.PosY != 0)
        {
            ox = (float)Math.Clamp(secondary.PosX, 0.0, Math.Max(0.0, pw - Math.Min(sw, pw)));
            oy = (float)Math.Clamp(secondary.PosY, 0.0, Math.Max(0.0, ph - Math.Min(sh, ph)));
        }
        else
        {
            ox = (float)Math.Max(0.0, (pw - sw) * 0.5);
            oy = (float)Math.Max(0.0, (ph - sh) * 0.5);
        }
    }

    public FerroWpfWindowHost? PrimaryHost
    {
        get
        {
            lock (_gate)
            {
                for (int i = 0; i < _orderedHosts.Count; i++)
                {
                    FerroWpfWindowHost candidate = _orderedHosts[i];
                    if (!candidate.IsDisposed && candidate.IsVisible)
                    {
                        return candidate;
                    }
                }
                for (int i = 0; i < _orderedHosts.Count; i++)
                {
                    FerroWpfWindowHost candidate = _orderedHosts[i];
                    if (!candidate.IsDisposed)
                    {
                        return candidate;
                    }
                }
                return null;
            }
        }
    }

    public bool IsExternalPumped { get; set; } =
        OperatingSystem.IsBrowser() || OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();

    private readonly Stopwatch _stepClock = Stopwatch.StartNew();
    private int _stepLastIdleFlushTick = Environment.TickCount - 100;

    /// <summary>
    /// <see langword="true"/> when the most recent <see cref="StepFrame"/> rendered and presented
    /// a new frame to the primary host composition target.
    /// </summary>
    public bool LastStepPresentedFrame { get; private set; }

    /// <summary>
    /// Executes one non-blocking frame turn (OS/injected event pump, dispatcher timers &amp; render flush,
    /// retained visual-tree sync, compositor submit &amp; render, and popup rendering).
    /// Driven by Android Choreographer, iOS CADisplayLink, or Browser <c>requestAnimationFrame</c>.
    /// </summary>
    public bool StepFrame(double? timestampSeconds = null)
    {
        FerroWpfWindowHost? primaryHost = PrimaryHost;
        if (primaryHost is null || primaryHost.IsDisposed)
        {
            return false;
        }

        return StepHostOnce(primaryHost, timestampSeconds ?? _stepClock.Elapsed.TotalSeconds, allowBlockingWait: false);
    }

    private void RunHostLoop(FerroWpfWindowHost primaryHost, Func<bool>? continueRunning)
    {
        if (IsExternalPumped)
        {
            _ = StepHostOnce(primaryHost, _stepClock.Elapsed.TotalSeconds, allowBlockingWait: false);
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        while (!primaryHost.IsDisposed && (continueRunning is null || continueRunning()))
        {
            if (!StepHostOnce(primaryHost, stopwatch.Elapsed.TotalSeconds, allowBlockingWait: true))
            {
                break;
            }

            if (continueRunning is not null && !continueRunning())
            {
                break;
            }
        }
    }

    private bool StepHostOnce(FerroWpfWindowHost primaryHost, double nowSec, bool allowBlockingWait)
    {
        if (primaryHost.IsDisposed)
        {
            return false;
        }

        bool hasActivationService = PortableWpfServiceRegistry.TryGetWindowActivationService(
            PortableWpfServiceKey.PresentationFramework,
            out IPortableWindowActivationServiceRegistrar activationService);

        if (hasActivationService &&
            primaryHost.SourceWindow is not null &&
            activationService.TryIsWindowDisposed(primaryHost.SourceWindow, out bool primaryDisposed) &&
            primaryDisposed)
        {
            primaryHost.Close();
            return false;
        }

        bool anyRenderDirty = HasAnyDirtyHost() || _popupService.HasAnyDirtyVisiblePopup();
        bool idlePending = Volatile.Read(ref _idleWorkPending) != 0;
        if (anyRenderDirty)
        {
            _consecutiveNoopIdleFlushes = 0;
        }
        bool allowZeroTimeoutForIdle = idlePending && _consecutiveNoopIdleFlushes < 2;
        uint timeoutMs = (!allowBlockingWait || anyRenderDirty || allowZeroTimeoutForIdle) ? 0u : 8u;
        int pumped = primaryHost.DoEvents(timeoutMs);
        if (pumped > 0)
        {
            _consecutiveNoopIdleFlushes = 0;
        }

        if (primaryHost.IsDisposed)
        {
            return false;
        }

        long tLoop0 = s_tracePerf ? Stopwatch.GetTimestamp() : 0;
        if (hasActivationService)
        {
            CopyHostsInto(_hostScratch);
            int tickCount = Environment.TickCount;
            for (int i = 0; i < _hostScratch.Count; i++)
            {
                FerroWpfWindowHost h = _hostScratch[i];
                if (h.IsDisposed || h.SourceWindow is null) continue;
                activationService.TryPromoteDispatcherTimers(h.SourceWindow, tickCount);
            }

            if (primaryHost.SourceWindow is not null)
            {
                TryFlushDispatcherSafe(activationService, primaryHost.SourceWindow, "Input", null);
                TryFlushDispatcherSafe(activationService, primaryHost.SourceWindow, "Render", null);
                TryFlushDispatcherSafe(activationService, primaryHost.SourceWindow, "Background", BackgroundFlushTimeout);
                if (HasAnyDirtyHost() || _popupService.HasAnyDirtyVisiblePopup())
                {
                    TryFlushDispatcherSafe(activationService, primaryHost.SourceWindow, "Render", null);
                }
                int nowIdleTick = Environment.TickCount;
                int elapsedIdleMs = unchecked(nowIdleTick - _stepLastIdleFlushTick);
                bool idleFlag = Interlocked.Exchange(ref _idleWorkPending, 0) != 0;
                if (idleFlag ||
                    (!anyRenderDirty && elapsedIdleMs >= 16) ||
                    elapsedIdleMs >= 64)
                {
                    _stepLastIdleFlushTick = nowIdleTick;
                    TryFlushDispatcherSafe(activationService, primaryHost.SourceWindow, "ApplicationIdle", IdleFlushTimeout);
                    if (!HasAnyDirtyHost() && !_popupService.HasAnyDirtyVisiblePopup())
                    {
                        _consecutiveNoopIdleFlushes = Math.Min(_consecutiveNoopIdleFlushes + 1, 16);
                    }
                    else
                    {
                        _consecutiveNoopIdleFlushes = 0;
                    }
                }

                if (activationService.TryIsWindowDisposed(primaryHost.SourceWindow, out bool postFlushDisposed) &&
                    postFlushDisposed)
                {
                    primaryHost.Close();
                    return false;
                }
            }
        }
        long tLoop1 = s_tracePerf ? Stopwatch.GetTimestamp() : 0;

        if (primaryHost.IsDisposed)
        {
            return false;
        }

        bool tracePerf = s_tracePerf;
        _popupService.CollectVisibleOverlays(_overlayScratch);
        AppendSecondaryWindowOverlays(primaryHost, _overlayScratch);
        CopyHostsInto(_hostScratch);
        bool anySecondaryDirty = false;
        if (IsExternalPumped)
        {
            for (int i = 0; i < _hostScratch.Count; i++)
            {
                FerroWpfWindowHost h = _hostScratch[i];
                if (!ReferenceEquals(h, primaryHost) && !h.IsDisposed && h.IsVisible && h.ConsumeRenderDirty())
                {
                    anySecondaryDirty = true;
                }
            }
            if (anySecondaryDirty)
            {
                primaryHost.MarkRenderDirty();
            }
        }
        bool presentedPrimary = false;
        for (int i = 0; i < _hostScratch.Count; i++)
        {
            FerroWpfWindowHost h = _hostScratch[i];
            if (h.IsDisposed || !h.IsVisible)
            {
                continue;
            }
            if (IsExternalPumped && !ReferenceEquals(h, primaryHost))
            {
                continue;
            }

            if (h.ConsumeRenderDirty() && h.FerroCompositionTarget is { HasNativeTarget: true } target)
            {
                long t0 = tracePerf ? Stopwatch.GetTimestamp() : 0;
                if (h.RootVisual is { } rv)
                {
                    if (_overlayScratch.Count > 0 && ReferenceEquals(h, primaryHost))
                    {
                        target.SyncVisualTree(rv, CollectionsMarshal.AsSpan(_overlayScratch));
                    }
                    else
                    {
                        target.SyncVisualTree(rv);
                    }
                }
                uint pendingCmds = target.PendingCommandCount;
                long t1 = tracePerf ? Stopwatch.GetTimestamp() : 0;
                LibreWpfFrameStats stats = target.SubmitAndRender(nowSec);
                long t2 = tracePerf ? Stopwatch.GetTimestamp() : 0;
                if (tracePerf)
                {
                    double flushMs = (tLoop1 - tLoop0) * 1000.0 / Stopwatch.Frequency;
                    double syncMs = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
                    double renMs = (t2 - t1) * 1000.0 / Stopwatch.Frequency;
                    Console.WriteLine($"[FERRO_PERF] visuals={target.VisualTreeWalker.RetainedVisualCount} cmds={pendingCmds} flush={flushMs:F2}ms sync={syncMs:F2}ms ren={renMs:F2}ms rustUs={stats.FrameTimeUs} rendered={stats.VisualsRendered} culled={stats.VisualsCulled} dirty={stats.DirtyRectCount} full={stats.FullRedraw}");
                }
                h.MarkFramePresented();
                if (ReferenceEquals(h, primaryHost))
                {
                    presentedPrimary = true;
                }
            }
        }

        LastStepPresentedFrame = presentedPrimary;
        _popupService.RenderDirtyPopups(nowSec);
        return true;
    }

    private void CopyHostsInto(List<FerroWpfWindowHost> destination)
    {
        destination.Clear();
        lock (_gate)
        {
            for (int i = 0; i < _orderedHosts.Count; i++)
            {
                destination.Add(_orderedHosts[i]);
            }
        }
    }

    private bool HasAnyDirtyHost()
    {
        lock (_gate)
        {
            for (int i = 0; i < _orderedHosts.Count; i++)
            {
                FerroWpfWindowHost h = _orderedHosts[i];
                if (!h.IsDisposed && h.IsVisible && h.RenderDirty)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private FerroWpfWindowHost[] SnapshotHosts()
    {
        lock (_gate)
        {
            return _orderedHosts.Count == 0 ? Array.Empty<FerroWpfWindowHost>() : _orderedHosts.ToArray();
        }
    }

    private static void TryFlushDispatcherSafe(
        IPortableWindowActivationServiceRegistrar activationService,
        object window,
        string priorityName,
        TimeSpan? timeout)
    {
        try
        {
            activationService.TryFlushDispatcherOperations(window, priorityName, timeout);
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("dispatcher processing is suspended", StringComparison.OrdinalIgnoreCase))
        {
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
            _orderedHosts.Remove(host);
        }

        host.Dispose();
        if (IsExternalPumped)
        {
            PrimaryHost?.MarkRenderDirty();
        }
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
            hosts = _orderedHosts.ToArray();
            _orderedHosts.Clear();
            _hostsByWindow.Clear();
        }

        for (int i = 0; i < hosts.Length; i++)
        {
            hosts[i].Dispose();
        }
    }
}

internal sealed class FerroVisualBitmapRenderer : IPortableVisualBitmapRenderer
{
    private readonly FerroWpfBackendProvider _provider;

    public FerroVisualBitmapRenderer(FerroWpfBackendProvider provider)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
    }

    public bool TryRenderVisualToBitmap(
        object visual,
        int pixelWidth,
        int pixelHeight,
        double dpiX,
        double dpiY,
        byte[] pbgra32Buffer,
        int stride)
    {
        if (visual is null || pbgra32Buffer is null || pixelWidth <= 0 || pixelHeight <= 0 || stride < pixelWidth * 4)
        {
            return false;
        }
        if (!_provider.IsAvailable)
        {
            return false;
        }

        float scale = double.IsFinite(dpiX) && dpiX > 0 ? (float)(dpiX / 96.0) : 1f;
        try
        {
            using ILibreWpfCompositionTarget target = _provider.CreateOffscreenCompositionTarget(
                (uint)pixelWidth,
                (uint)pixelHeight,
                scale);
            target.DrawingSink.SetClearColor(0u);
            target.SyncVisualTree(visual);
            target.SubmitAndRender(0.0);

            int rgbaLen = checked(pixelWidth * pixelHeight * 4);
            byte[] rgba = System.Buffers.ArrayPool<byte>.Shared.Rent(rgbaLen);
            try
            {
                if (!target.TryReadPixelsRgba(rgba.AsSpan(0, rgbaLen), out uint rw, out uint rh, out uint rStride) ||
                    rw == 0u || rh == 0u)
                {
                    return false;
                }

                int copyW = Math.Min(pixelWidth, (int)rw);
                int copyH = Math.Min(pixelHeight, (int)rh);
                int srcStride = (int)Math.Max(rStride, rw * 4u);

                // Convert straight RGBA8 -> WPF premultiplied PBGRA32
                for (int y = 0; y < copyH; y++)
                {
                    int sr = y * srcStride;
                    int dr = y * stride;
                    for (int x = 0; x < copyW; x++)
                    {
                        int si = sr + x * 4;
                        int di = dr + x * 4;
                        byte r = rgba[si + 0];
                        byte g = rgba[si + 1];
                        byte b = rgba[si + 2];
                        byte a = rgba[si + 3];
                        if (a == 255)
                        {
                            pbgra32Buffer[di + 0] = b;
                            pbgra32Buffer[di + 1] = g;
                            pbgra32Buffer[di + 2] = r;
                            pbgra32Buffer[di + 3] = 255;
                        }
                        else if (a == 0)
                        {
                            pbgra32Buffer[di + 0] = 0;
                            pbgra32Buffer[di + 1] = 0;
                            pbgra32Buffer[di + 2] = 0;
                            pbgra32Buffer[di + 3] = 0;
                        }
                        else
                        {
                            pbgra32Buffer[di + 0] = (byte)((b * a + 127) / 255);
                            pbgra32Buffer[di + 1] = (byte)((g * a + 127) / 255);
                            pbgra32Buffer[di + 2] = (byte)((r * a + 127) / 255);
                            pbgra32Buffer[di + 3] = a;
                        }
                    }
                }

                return true;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rgba);
            }
        }
        catch (FerroHostException)
        {
            return false;
        }
    }
}
