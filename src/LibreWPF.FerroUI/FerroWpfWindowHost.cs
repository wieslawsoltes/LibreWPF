using System.Runtime.CompilerServices;
using FerroUI.Host.Interop;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;

namespace LibreWPF.FerroUI;

/// <summary>
/// Standalone FerroUI window host bridging <see cref="FerroWindow"/> and <c>'FHE1'</c> events
/// directly into LibreWPF's windowing, portable presentation source, input,
/// resize, DPI, IME, cursor, and lifecycle callbacks with zero Silk.NET and zero ProGPU dependencies.
/// </summary>
public sealed class FerroWpfWindowHost : ILibreWpfWindowHost
{
    private const int PortableInputKeyDown = 0;
    private const int PortableInputKeyUp = 1;
    private const int PortableInputTextInput = 2;
    private const int PortableInputMouseMove = 3;
    private const int PortableInputMouseDown = 4;
    private const int PortableInputMouseUp = 5;
    private const int PortableInputMouseWheel = 6;
    private const int PortableInputMouseLeave = 7;

    // Exact 1-to-1 mapping from FerroUI Key enum (0..172) to WPF System.Windows.Input.Key names.
    private static readonly string[] s_wpfKeyNames =
    [
        "None", "Cancel", "Back", "Tab", "LineFeed", "Clear", "Return", "Pause", "CapsLock",
        "HangulMode", "JunjaMode", "FinalMode", "KanjiMode", "Escape", "ImeConvert", "ImeNonConvert",
        "ImeAccept", "ImeModeChange", "Space", "PageUp", "PageDown", "End", "Home", "Left", "Up",
        "Right", "Down", "Select", "Print", "Execute", "Snapshot", "Insert", "Delete", "Help",
        "D0", "D1", "D2", "D3", "D4", "D5", "D6", "D7", "D8", "D9",
        "A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M",
        "N", "O", "P", "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z",
        "LWin", "RWin", "Apps", "Sleep",
        "NumPad0", "NumPad1", "NumPad2", "NumPad3", "NumPad4", "NumPad5", "NumPad6", "NumPad7", "NumPad8", "NumPad9",
        "Multiply", "Add", "Separator", "Subtract", "Decimal", "Divide",
        "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
        "F13", "F14", "F15", "F16", "F17", "F18", "F19", "F20", "F21", "F22", "F23", "F24",
        "NumLock", "Scroll", "LeftShift", "RightShift", "LeftCtrl", "RightCtrl", "LeftAlt", "RightAlt",
        "BrowserBack", "BrowserForward", "BrowserRefresh", "BrowserStop", "BrowserSearch", "BrowserFavorites", "BrowserHome",
        "VolumeMute", "VolumeDown", "VolumeUp", "MediaNextTrack", "MediaPreviousTrack", "MediaStop", "MediaPlayPause",
        "LaunchMail", "SelectMedia", "LaunchApplication1", "LaunchApplication2",
        "OemSemicolon", "OemPlus", "OemComma", "OemMinus", "OemPeriod", "OemQuestion", "OemTilde",
        "AbntC1", "AbntC2", "OemOpenBrackets", "OemPipe", "OemCloseBrackets", "OemQuotes", "Oem8", "OemBackslash",
        "ImeProcessed", "System", "OemAttn", "OemFinish", "DbeHiragana", "DbeSbcsChar", "DbeDbcsChar",
        "OemBackTab", "DbeNoRoman", "CrSel", "ExSel", "EraseEof", "Play", "DbeNoCodeInput", "NoName",
        "DbeEnterDialogConversionMode", "OemClear", "DeadCharProcessed",
    ];

    private readonly FerroWindow? _window;
    private readonly FerroWpfDispatcherPump? _pump;
    private readonly ulong _windowId;
    private readonly object? _sourceWindow;
    private readonly bool _ownsWindow;
    private readonly LibreWpfHitTestResult[] _hitTestScratch = new LibreWpfHitTestResult[16];

    private FerroWpfCompositionTarget? _compositionTarget;
    private IFerroPresentationSourceAdapter? _presentationSource;
    private bool _ownsPresentationSource;
    private IDisposable? _mediaContextRegistration;
    private IDisposable? _dispatcherIdleWorkRegistration;
    private object? _rootVisual;
    private string _title;
    private double _width;
    private double _height;
    private double _scaleFactor = 1.0;
    private int _posX;
    private int _posY;
    private bool _isVisible;
    private bool _isEnabled = true;
    private bool _isFocused;
    private bool _isClosing;
    private bool _disposed;
    private int _renderDirtyFlag = 1;
    private bool _hasPresentedFrame;
    private LibreWpfWindowState _windowState;

    // Multi-click tracking (500ms, 4 DIP radius)
    private ulong _lastClickMs;
    private int _lastClickButton = -1;
    private float _lastClickX;
    private float _lastClickY;
    private int _clickCount;

    // Touch-to-scroll gesture state (8 DIP slop before cancelling tap and panning)
    private bool _touchActive;
    private bool _touchScrolling;
    private ulong _activeTouchId;
    private float _touchStartX;
    private float _touchStartY;
    private float _touchLastX;
    private float _touchLastY;

    // Native IME caret tracking
    private object? _caretOwner;
    private FerroNativeCaretBridge? _caretBridge;
    private bool _hasExternalSurfaceSize;

    public FerroWpfWindowHost(
        FerroWindow window,
        FerroWpfDispatcherPump? pump,
        LibreWpfWindowCreateOptions options,
        bool ownsWindow = true)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _pump = pump;
        _windowId = window.Handle;
        _ownsWindow = ownsWindow;
        _sourceWindow = options?.SourceWindow;
        _title = options?.Title ?? string.Empty;
        _width = options?.Width ?? 800.0;
        _height = options?.Height ?? 600.0;
        _isVisible = options?.Visible ?? true;
        _windowState = options?.InitialState ?? LibreWpfWindowState.Normal;

        try
        {
            FerroHostWindowMetrics metrics = window.GetMetrics();
            if (metrics.LogicalWidth > 0) _width = metrics.LogicalWidth;
            if (metrics.LogicalHeight > 0) _height = metrics.LogicalHeight;
            if (metrics.ScaleFactor > 0) _scaleFactor = metrics.ScaleFactor;
            _posX = metrics.PosX;
            _posY = metrics.PosY;
            _windowState = MapWindowState(metrics.WindowState);
        }
        catch (FerroHostException)
        {
        }

        _pump?.RegisterWindow(_windowId, this);
    }

    private FerroWpfWindowHost(
        ulong syntheticWindowId,
        FerroWpfDispatcherPump? pump,
        LibreWpfWindowCreateOptions options)
    {
        _window = null;
        _pump = pump;
        _windowId = syntheticWindowId;
        _ownsWindow = false;
        _sourceWindow = options?.SourceWindow;
        _title = options?.Title ?? string.Empty;
        _width = options?.Width ?? 800.0;
        _height = options?.Height ?? 600.0;
        _posX = options?.Left ?? 0;
        _posY = options?.Top ?? 0;
        _isVisible = options?.Visible ?? true;
        _windowState = options?.InitialState ?? LibreWpfWindowState.Normal;

        _pump?.RegisterWindow(_windowId, this);
    }

    public static FerroWpfWindowHost CreateSynthetic(
        ulong windowId,
        FerroWpfDispatcherPump? pump = null,
        LibreWpfWindowCreateOptions? options = null)
    {
        if (windowId == FerroHostConstants.HandleNull)
        {
            throw new ArgumentException("Synthetic window ID must be non-zero.", nameof(windowId));
        }

        return new FerroWpfWindowHost(windowId, pump, options ?? new LibreWpfWindowCreateOptions());
    }

    public FerroWindow? NativeWindow => _window;

    public object? SourceWindow => _sourceWindow;

    internal IFerroPresentationSourceAdapter? PresentationSource => _presentationSource;

    public IntPtr NativeHandle
    {
        get
        {
            if (_window is not null && !_window.IsDisposed)
            {
                try
                {
                    FerroHostRawHandles raw = _window.GetRawHandles();
                    if (raw.WindowPtr != 0UL)
                    {
                        return unchecked((IntPtr)(long)raw.WindowPtr);
                    }
                }
                catch (FerroHostException)
                {
                }
            }

            return unchecked((IntPtr)(long)_windowId);
        }
    }

    public IntPtr PresentationSourceHandle => _presentationSource?.Handle is { } h && h != IntPtr.Zero ? h : NativeHandle;

    public ulong HostWindowId => _windowId;

    public string Title => _title;

    public double Width => _width;

    public double Height => _height;

    public double ScaleFactor => _scaleFactor;

    public int PosX => _posX;

    public int PosY => _posY;

    public bool IsVisible => _isVisible;

    public bool IsEnabled => _isEnabled;

    public bool IsFocused => _isFocused;

    public bool IsDisposed => _disposed;

    public bool RenderDirty => Volatile.Read(ref _renderDirtyFlag) != 0;

    public bool HasPresentedFrame => _hasPresentedFrame;

    public LibreWpfWindowState WindowState => _windowState;

    public ILibreWpfCompositionTarget? CompositionTarget => _compositionTarget;

    public FerroWpfCompositionTarget? FerroCompositionTarget => _compositionTarget;

    public object? RootVisual
    {
        get => _rootVisual ?? _presentationSource?.RootVisual;
        set
        {
            _rootVisual = value;
            if (_compositionTarget is not null && !_disposed)
            {
                _compositionTarget.SyncVisualTree(value);
                MarkRenderDirty();
            }
        }
    }

    public event Action<LibreWpfResizeEvent>? Resized;
    public event Action<int, int>? Moved;
    public event Action<LibreWpfScaleChangedEvent>? ScaleFactorChanged;
    public event Action<bool>? FocusedChanged;
    public event Action<uint>? CloseRequested;
    public event Action<LibreWpfRedrawEvent>? RedrawRequested;
    public event Action<LibreWpfWindowState, bool>? WindowStateChanged;
    public event Action<LibreWpfHostInputEvent>? InputReceived;
    public event Action<LibreWpfImeEvent>? ImeReceived;
    public event Action<ulong, ulong>? WindowUserEventReceived;
    public event Action? Destroyed;

    internal void AttachCompositionTarget(FerroWpfCompositionTarget target)
    {
        _compositionTarget = target;
        if (RootVisual is { } rv)
        {
            target.SyncVisualTree(rv);
            MarkRenderDirty();
        }
    }

    internal void AttachPresentationSource(IFerroPresentationSourceAdapter source, bool ownsSource)
    {
        DetachPresentationSource();
        _presentationSource = source;
        _ownsPresentationSource = ownsSource;
        source.RenderRequested += OnPresentationSourceRenderRequested;
        source.CursorRequested += OnPresentationSourceCursorRequested;
        source.SetDeviceScale(_scaleFactor, _scaleFactor);
        source.SetClientSize(_width, _height);
        source.SetClientOrigin(_posX * _scaleFactor, _posY * _scaleFactor);
        source.HitTestOverride = HitTestPresentationSource;
        if (source.RawSource is IPortableNativeCaretHost caretHost)
        {
            _caretBridge ??= new FerroNativeCaretBridge(this);
            caretHost.NativeCaretService = _caretBridge;
        }
    }

    internal void SetLifecycleRegistrations(IDisposable? mediaContextReg, IDisposable? idleWorkReg)
    {
        _mediaContextRegistration?.Dispose();
        _mediaContextRegistration = mediaContextReg;
        _dispatcherIdleWorkRegistration?.Dispose();
        _dispatcherIdleWorkRegistration = idleWorkReg;
    }

    public void MarkRenderDirty()
    {
        if (Interlocked.Exchange(ref _renderDirtyFlag, 1) == 0)
        {
            _pump?.Wake();
        }
    }

    internal bool ConsumeRenderDirty()
    {
        return Interlocked.Exchange(ref _renderDirtyFlag, 0) != 0;
    }

    internal void MarkFramePresented()
    {
        _hasPresentedFrame = true;
    }

    private void OnPresentationSourceRenderRequested(object? sender, EventArgs e)
    {
        MarkRenderDirty();
    }

    private void OnPresentationSourceCursorRequested(object? sender, EventArgs e)
    {
        if (_disposed || _presentationSource is null) return;
        string? name = _presentationSource.RequestedCursorName;
        if (string.IsNullOrEmpty(name)) return;
        SetCursor(MapWpfCursorName(name));
    }

    private object? HitTestPresentationSource(double x, double y)
    {
        if (_disposed || _compositionTarget is null || !_compositionTarget.HasNativeTarget)
        {
            return null;
        }

        int count = _compositionTarget.HitTestPoint((float)x, (float)y, _hitTestScratch);
        int limit = Math.Min(count, _hitTestScratch.Length);
        for (int i = 0; i < limit; i++)
        {
            if (_hitTestScratch[i].SourceVisual is { } visual)
            {
                return visual;
            }
        }
        return null;
    }

    public void Show()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _window?.Show();
        _isVisible = true;
        MarkRenderDirty();
    }

    public void Hide()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _window?.Hide();
        _isVisible = false;
    }

    public void Close()
    {
        if (_disposed || _isClosing)
        {
            return;
        }

        _isClosing = true;
        CloseRequested?.Invoke(0u);
        Dispose();
    }

    public void Activate()
    {
        if (_disposed || _window is null || _window.IsDisposed) return;
        try
        {
            _window.Activate();
        }
        catch (FerroHostException)
        {
            _window.Show();
        }
    }

    public bool TryBeginMoveDrag()
    {
        if (_disposed || _window is null || _window.IsDisposed) return false;
        try
        {
            _window.BeginMoveDrag();
            return true;
        }
        catch (FerroHostException)
        {
            return false;
        }
    }

    public void SetChromeFlags(FerroHostWindowFlags mask, FerroHostWindowFlags values)
    {
        if (_disposed || _window is null || _window.IsDisposed) return;
        try
        {
            _window.SetChromeFlags(mask, values);
        }
        catch (FerroHostException)
        {
        }
    }

    public void SetOpacity(float opacity)
    {
        if (_disposed || _window is null || _window.IsDisposed) return;
        try
        {
            _window.SetOpacity(Math.Clamp(opacity, 0f, 1f));
        }
        catch (FerroHostException)
        {
        }
    }

    public void SetTitle(string title)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _title = title ?? string.Empty;
        _window?.SetTitle(_title);
    }

    public void SetClientSize(double width, double height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        float w = (float)Math.Max(1.0, double.IsFinite(width) ? width : _width);
        float h = (float)Math.Max(1.0, double.IsFinite(height) ? height : _height);
        _width = w;
        _height = h;
        _window?.SetSize(w, h);
        _presentationSource?.SetClientSize(w, h);

        if (_compositionTarget is not null)
        {
            uint pw = (uint)Math.Max(1, Math.Round(w * _scaleFactor));
            uint ph = (uint)Math.Max(1, Math.Round(h * _scaleFactor));
            _compositionTarget.Resize(pw, ph, (float)_scaleFactor);
        }
        MarkRenderDirty();
    }

    public void SetPosition(int x, int y)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _posX = x;
        _posY = y;
        _window?.SetPosition(x, y);
        _presentationSource?.SetClientOrigin(x * _scaleFactor, y * _scaleFactor);
    }

    public void SetWindowState(LibreWpfWindowState state)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _windowState = state;
        _window?.SetState(MapWindowState(state));
        MarkRenderDirty();
    }

    public void SetBorderStyle(LibreWpfWindowBorderStyle style)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        FerroHostWindowDecorations dec = style switch
        {
            LibreWpfWindowBorderStyle.None => FerroHostWindowDecorations.None,
            LibreWpfWindowBorderStyle.BorderOnly => FerroHostWindowDecorations.BorderOnly,
            _ => FerroHostWindowDecorations.Full,
        };
        _window?.SetDecorations(dec);
    }

    public void SetTopmost(bool topmost)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _window?.SetTopmost(topmost);
    }

    public void SetEnabled(bool enabled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _isEnabled = enabled;
        _window?.SetEnabled(enabled);
    }

    public void SetParent(ILibreWpfWindowHost? parent)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_window is null)
        {
            return;
        }

        if (parent is FerroWpfWindowHost ferroParent && ferroParent._window is not null)
        {
            _window.SetParent(ferroParent._window);
        }
        else if (parent is null)
        {
            _window.SetParent(null);
        }
    }

    public void SetCursor(LibreWpfCursorKind cursor)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _window?.SetCursor((FerroHostStandardCursor)(uint)cursor);
    }

    public void SetCustomCursorRgba(
        uint width,
        uint height,
        int hotspotX,
        int hotspotY,
        ReadOnlySpan<byte> rgba)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _window?.SetCustomCursorRgba(width, height, hotspotX, hotspotY, rgba);
    }

    public void SetIconRgba(uint width, uint height, ReadOnlySpan<byte> rgba)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (width == 0u || height == 0u || rgba.IsEmpty)
        {
            return;
        }
        _window?.SetIconRgba(width, height, rgba);
    }

    public void SetImeRect(float x, float y, float width, float height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _window?.SetImeRect(x, y, width, height);
    }

    public void RequestRedraw()
    {
        if (_disposed)
        {
            return;
        }

        MarkRenderDirty();
    }

    public LibreWpfWindowMetrics GetMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_window is not null && !_window.IsDisposed)
        {
            FerroHostWindowMetrics m = _window.GetMetrics();
            return new LibreWpfWindowMetrics(
                m.LogicalWidth,
                m.LogicalHeight,
                m.PhysicalWidth,
                m.PhysicalHeight,
                m.ScaleFactor,
                m.DesktopScaling,
                m.PosX,
                m.PosY,
                MapWindowState(m.WindowState),
                m.Flags);
        }

        return new LibreWpfWindowMetrics(
            (float)_width,
            (float)_height,
            (uint)Math.Max(1, Math.Round(_width * _scaleFactor)),
            (uint)Math.Max(1, Math.Round(_height * _scaleFactor)),
            (float)_scaleFactor,
            (float)_scaleFactor,
            _posX,
            _posY,
            _windowState,
            0u);
    }

    public LibreWpfRawWindowHandles GetRawHandles()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_window is not null && !_window.IsDisposed)
        {
            FerroHostRawHandles h = _window.GetRawHandles();
            return new LibreWpfRawWindowHandles(
                (uint)h.WindowKind,
                (uint)h.DisplayKind,
                h.WindowPtr,
                h.ExtraPtr,
                h.DisplayPtr);
        }

        return default;
    }

    public int DoEvents(uint timeoutMs = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _pump?.PumpEvents(timeoutMs) ?? 0;
    }

    public void DispatchEventRecord(in FerroHostEventRecord record)
    {
        if (_disposed)
        {
            return;
        }

        switch (record.Kind)
        {
            case FerroHostEventKind.Resized:
            {
                if (_hasExternalSurfaceSize)
                {
                    break;
                }
                FerroEventReader.UnpackResized(
                    in record,
                    out float logicalW,
                    out float logicalH,
                    out int physicalW,
                    out int physicalH,
                    out uint reason);
                _width = logicalW;
                _height = logicalH;
                if (_compositionTarget is not null && physicalW > 0 && physicalH > 0)
                {
                    _compositionTarget.Resize((uint)physicalW, (uint)physicalH, (float)_scaleFactor);
                }
                _presentationSource?.SetClientSize(logicalW, logicalH);
                MarkRenderDirty();
                Resized?.Invoke(new LibreWpfResizeEvent(logicalW, logicalH, physicalW, physicalH, reason));
                break;
            }

            case FerroHostEventKind.Moved:
            {
                FerroEventReader.UnpackMoved(in record, out int x, out int y);
                _posX = x;
                _posY = y;
                _presentationSource?.SetClientOrigin(x * _scaleFactor, y * _scaleFactor);
                if (_sourceWindow is IPortableWindowLocationSink locSink)
                {
                    locSink.OnPortableWindowLocationChanged(x, y);
                }
                Moved?.Invoke(x, y);
                break;
            }

            case FerroHostEventKind.ScaleFactorChanged:
            {
                FerroEventReader.UnpackScaleFactorChanged(
                    in record,
                    out double scale,
                    out float newW,
                    out float newH);
                if (double.IsFinite(scale) && scale > 0.0)
                {
                    _scaleFactor = scale;
                }
                if (newW > 0f) _width = newW;
                if (newH > 0f) _height = newH;
                if (_compositionTarget is not null)
                {
                    uint pw = (uint)Math.Max(1, Math.Round(_width * _scaleFactor));
                    uint ph = (uint)Math.Max(1, Math.Round(_height * _scaleFactor));
                    _compositionTarget.Resize(pw, ph, (float)_scaleFactor);
                }
                _presentationSource?.SetDeviceScale(_scaleFactor, _scaleFactor);
                _presentationSource?.SetClientSize(_width, _height);
                MarkRenderDirty();
                ScaleFactorChanged?.Invoke(new LibreWpfScaleChangedEvent(_scaleFactor, newW, newH));
                break;
            }

            case FerroHostEventKind.Focused:
            {
                bool focused = FerroEventReader.UnpackFocused(in record);
                _isFocused = focused;
                if (_sourceWindow is not null &&
                    PortableWpfServiceRegistry.TryGetWindowActivationService(
                        PortableWpfServiceKey.PresentationFramework,
                        out IPortableWindowActivationServiceRegistrar activation))
                {
                    activation.TrySetActivationState(_sourceWindow, focused);
                }
                FocusedChanged?.Invoke(focused);
                break;
            }

            case FerroHostEventKind.CloseRequested:
            {
                uint closeReason = record.Flags;
                CloseRequested?.Invoke(closeReason);
                if (_sourceWindow is not null &&
                    PortableWpfServiceRegistry.TryGetWindowActivationService(
                        PortableWpfServiceKey.PresentationFramework,
                        out IPortableWindowActivationServiceRegistrar activation))
                {
                    activation.TryCloseWindow(_sourceWindow, out _);
                }
                break;
            }

            case FerroHostEventKind.RedrawRequested:
            {
                FerroEventReader.UnpackRedrawRect(in record, out float dx, out float dy, out float dw, out float dh);
                if (!_hasPresentedFrame || (dw > 0f && dh > 0f))
                {
                    MarkRenderDirty();
                }
                RedrawRequested?.Invoke(new LibreWpfRedrawEvent(dx, dy, dw, dh));
                break;
            }

            case FerroHostEventKind.WindowStateChanged:
            {
                FerroEventReader.UnpackWindowStateChanged(in record, out FerroHostWindowState state, out bool occluded);
                _windowState = MapWindowState(state);
                MarkRenderDirty();
                WindowStateChanged?.Invoke(_windowState, occluded);
                break;
            }

            case FerroHostEventKind.Key:
            {
                FerroEventReader.UnpackKey(
                    in record,
                    out bool isPressed,
                    out uint ferroMods,
                    out int key,
                    out int physicalKey,
                    out ulong deviceId);
                LibreWpfHostModifiers mods = RemapFerroModifiers(ferroMods);
                if ((OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()) &&
                    (mods & LibreWpfHostModifiers.Super) != 0 &&
                    (mods & LibreWpfHostModifiers.Control) == 0 &&
                    IsStandardAppleCommandShortcutKey(key))
                {
                    mods = (mods & ~LibreWpfHostModifiers.Super) | LibreWpfHostModifiers.Control;
                }
                var evt = new LibreWpfHostInputEvent(
                    isPressed ? LibreWpfHostInputEventKind.KeyDown : LibreWpfHostInputEventKind.KeyUp,
                    record.TimestampMs,
                    0, 0, 0, 0,
                    Button: -1,
                    Key: key,
                    PhysicalKey: physicalKey,
                    Modifiers: mods,
                    PointerOrDeviceId: deviceId,
                    DeviceKind: 0,
                    Text: null);
                InputReceived?.Invoke(evt);
                ForwardPortableInput(in evt, clickCount: 0);
                break;
            }

            case FerroHostEventKind.TextInput:
            {
                string text = FerroEventReader.DecodeInlineString(in record);
                var evt = new LibreWpfHostInputEvent(
                    LibreWpfHostInputEventKind.TextInput,
                    record.TimestampMs,
                    0, 0, 0, 0,
                    Button: -1,
                    Key: 0,
                    PhysicalKey: 0,
                    Modifiers: LibreWpfHostModifiers.None,
                    PointerOrDeviceId: 0UL,
                    DeviceKind: 0,
                    Text: text);
                InputReceived?.Invoke(evt);
                ForwardPortableInput(in evt, clickCount: 0);
                break;
            }

            case FerroHostEventKind.PointerMoved:
            {
                FerroEventReader.UnpackPointerMoved(
                    in record,
                    out float x,
                    out float y,
                    out uint ferroMods,
                    out ulong pointerId,
                    out int deviceKind);
                LibreWpfHostModifiers mods = RemapFerroModifiers(ferroMods);
                var evt = new LibreWpfHostInputEvent(
                    LibreWpfHostInputEventKind.PointerMove,
                    record.TimestampMs,
                    x, y, 0, 0,
                    Button: -1,
                    Key: 0,
                    PhysicalKey: 0,
                    Modifiers: mods,
                    PointerOrDeviceId: pointerId,
                    DeviceKind: deviceKind,
                    Text: null);
                InputReceived?.Invoke(evt);
                ForwardPortableInput(in evt, clickCount: 0);
                break;
            }

            case FerroHostEventKind.PointerButton:
            {
                FerroEventReader.UnpackPointerButton(
                    in record,
                    out float x,
                    out float y,
                    out bool isPressed,
                    out uint ferroMods,
                    out int button,
                    out ulong pointerId);
                LibreWpfHostModifiers mods = RemapFerroModifiers(ferroMods);
                int clickCount = 0;
                if (isPressed)
                {
                    ulong now = record.TimestampMs > 0 ? record.TimestampMs : (ulong)Environment.TickCount64;
                    bool isMulti = button == _lastClickButton
                        && now >= _lastClickMs
                        && (now - _lastClickMs) <= 500UL
                        && MathF.Abs(x - _lastClickX) <= 4f
                        && MathF.Abs(y - _lastClickY) <= 4f;
                    _clickCount = isMulti ? Math.Min(_clickCount + 1, 3) : 1;
                    _lastClickMs = now;
                    _lastClickButton = button;
                    _lastClickX = x;
                    _lastClickY = y;
                    clickCount = _clickCount;
                }

                var evt = new LibreWpfHostInputEvent(
                    isPressed ? LibreWpfHostInputEventKind.PointerDown : LibreWpfHostInputEventKind.PointerUp,
                    record.TimestampMs,
                    x, y, 0, 0,
                    Button: button,
                    Key: 0,
                    PhysicalKey: 0,
                    Modifiers: mods,
                    PointerOrDeviceId: pointerId,
                    DeviceKind: 0,
                    Text: null);
                InputReceived?.Invoke(evt);
                ForwardPortableInput(in evt, clickCount);
                break;
            }

            case FerroHostEventKind.PointerWheel:
            {
                FerroEventReader.UnpackPointerWheel(
                    in record,
                    out float x,
                    out float y,
                    out float deltaX,
                    out float deltaY,
                    out uint ferroMods,
                    out ulong pointerId);
                LibreWpfHostModifiers mods = RemapFerroModifiers(ferroMods);
                var evt = new LibreWpfHostInputEvent(
                    LibreWpfHostInputEventKind.PointerWheel,
                    record.TimestampMs,
                    x, y, deltaX, deltaY,
                    Button: -1,
                    Key: 0,
                    PhysicalKey: 0,
                    Modifiers: mods,
                    PointerOrDeviceId: pointerId,
                    DeviceKind: 0,
                    Text: null);
                InputReceived?.Invoke(evt);
                ForwardPortableInput(in evt, clickCount: 0);
                break;
            }

            case FerroHostEventKind.PointerEntered:
            {
                FerroEventReader.UnpackPointerMoved(
                    in record,
                    out float x,
                    out float y,
                    out uint ferroMods,
                    out ulong pointerId,
                    out int deviceKind);
                LibreWpfHostModifiers mods = RemapFerroModifiers(ferroMods);
                var evt = new LibreWpfHostInputEvent(
                    LibreWpfHostInputEventKind.PointerEnter,
                    record.TimestampMs,
                    x, y, 0, 0,
                    Button: -1,
                    Key: 0,
                    PhysicalKey: 0,
                    Modifiers: mods,
                    PointerOrDeviceId: pointerId,
                    DeviceKind: deviceKind,
                    Text: null);
                InputReceived?.Invoke(evt);
                ForwardPortableInput(in evt, clickCount: 0);
                break;
            }

            case FerroHostEventKind.PointerLeft:
            {
                FerroEventReader.UnpackPointerMoved(
                    in record,
                    out float x,
                    out float y,
                    out uint ferroMods,
                    out ulong pointerId,
                    out int deviceKind);
                LibreWpfHostModifiers mods = RemapFerroModifiers(ferroMods);
                var evt = new LibreWpfHostInputEvent(
                    LibreWpfHostInputEventKind.PointerLeave,
                    record.TimestampMs,
                    x, y, 0, 0,
                    Button: -1,
                    Key: 0,
                    PhysicalKey: 0,
                    Modifiers: mods,
                    PointerOrDeviceId: pointerId,
                    DeviceKind: deviceKind,
                    Text: null);
                InputReceived?.Invoke(evt);
                ForwardPortableInput(in evt, clickCount: 0);
                break;
            }

            case FerroHostEventKind.Ime:
            {
                FerroEventReader.UnpackIme(in record, out FerroHostImeKind imeKind, out int cursorStart, out int cursorEnd);
                string text = FerroEventReader.DecodeInlineString(in record);
                var imeEvent = new LibreWpfImeEvent((LibreWpfImeEventKind)(uint)imeKind, text, cursorStart, cursorEnd);
                ImeReceived?.Invoke(imeEvent);
                if (imeKind == FerroHostImeKind.Commit && !string.IsNullOrEmpty(text))
                {
                    var textEvt = new LibreWpfHostInputEvent(
                        LibreWpfHostInputEventKind.TextInput,
                        record.TimestampMs,
                        0, 0, 0, 0,
                        Button: -1,
                        Key: 0,
                        PhysicalKey: 0,
                        Modifiers: LibreWpfHostModifiers.None,
                        PointerOrDeviceId: 0UL,
                        DeviceKind: 0,
                        Text: text);
                    ForwardPortableInput(in textEvt, clickCount: 0);
                }
                else if (imeKind == FerroHostImeKind.Preedit)
                {
                    MarkRenderDirty();
                }
                break;
            }

            case FerroHostEventKind.PointerCancel:
            {
                _touchActive = false;
                _touchScrolling = false;
                var evt = new LibreWpfHostInputEvent(
                    LibreWpfHostInputEventKind.PointerLeave,
                    record.TimestampMs,
                    record.F32_0, record.F32_1, 0, 0,
                    Button: -1,
                    Key: 0,
                    PhysicalKey: 0,
                    Modifiers: LibreWpfHostModifiers.None,
                    PointerOrDeviceId: record.U64_0,
                    DeviceKind: 2,
                    Text: null);
                InputReceived?.Invoke(evt);
                ForwardPortableInput(in evt, clickCount: 0);
                break;
            }

            case FerroHostEventKind.Touch:
            {
                FerroEventReader.UnpackTouch(
                    in record,
                    out float x,
                    out float y,
                    out _,
                    out uint phase,
                    out uint ferroMods,
                    out ulong pointerId);
                LibreWpfHostModifiers mods = RemapFerroModifiers(ferroMods);
                const float touchScrollSlop = 8f;

                if (phase == 0u)
                {
                    _touchActive = true;
                    _touchScrolling = false;
                    _activeTouchId = pointerId;
                    _touchStartX = _touchLastX = x;
                    _touchStartY = _touchLastY = y;
                    var downEvt = new LibreWpfHostInputEvent(
                        LibreWpfHostInputEventKind.PointerDown,
                        record.TimestampMs,
                        x, y, 0, 0,
                        Button: 0, Key: 0, PhysicalKey: 0,
                        Modifiers: mods, PointerOrDeviceId: pointerId, DeviceKind: 2, Text: null);
                    InputReceived?.Invoke(downEvt);
                    ForwardPortableInput(in downEvt, clickCount: 1);
                }
                else if (phase == 1u && _touchActive && pointerId == _activeTouchId)
                {
                    float dx = x - _touchLastX;
                    float dy = y - _touchLastY;
                    _touchLastX = x;
                    _touchLastY = y;
                    if (!_touchScrolling && (MathF.Abs(x - _touchStartX) > touchScrollSlop || MathF.Abs(y - _touchStartY) > touchScrollSlop))
                    {
                        _touchScrolling = true;
                        var cancelEvt = new LibreWpfHostInputEvent(
                            LibreWpfHostInputEventKind.PointerLeave,
                            record.TimestampMs,
                            x, y, 0, 0,
                            Button: -1, Key: 0, PhysicalKey: 0,
                            Modifiers: mods, PointerOrDeviceId: pointerId, DeviceKind: 2, Text: null);
                        ForwardPortableInput(in cancelEvt, clickCount: 0);
                    }

                    if (_touchScrolling)
                    {
                        var scrollEvt = new LibreWpfHostInputEvent(
                            LibreWpfHostInputEventKind.PointerWheel,
                            record.TimestampMs,
                            x, y, dx / 20f, dy / 20f,
                            Button: -1, Key: 0, PhysicalKey: 0,
                            Modifiers: mods, PointerOrDeviceId: pointerId, DeviceKind: 2, Text: null);
                        InputReceived?.Invoke(scrollEvt);
                        ForwardPortableInput(in scrollEvt, clickCount: 0);
                    }
                    else
                    {
                        var moveEvt = new LibreWpfHostInputEvent(
                            LibreWpfHostInputEventKind.PointerMove,
                            record.TimestampMs,
                            x, y, 0, 0,
                            Button: -1, Key: 0, PhysicalKey: 0,
                            Modifiers: mods, PointerOrDeviceId: pointerId, DeviceKind: 2, Text: null);
                        InputReceived?.Invoke(moveEvt);
                        ForwardPortableInput(in moveEvt, clickCount: 0);
                    }
                }
                else
                {
                    bool wasScrolling = _touchScrolling;
                    _touchActive = false;
                    _touchScrolling = false;
                    if (!wasScrolling && phase == 2u)
                    {
                        var upEvt = new LibreWpfHostInputEvent(
                            LibreWpfHostInputEventKind.PointerUp,
                            record.TimestampMs,
                            x, y, 0, 0,
                            Button: 0, Key: 0, PhysicalKey: 0,
                            Modifiers: mods, PointerOrDeviceId: pointerId, DeviceKind: 2, Text: null);
                        InputReceived?.Invoke(upEvt);
                        ForwardPortableInput(in upEvt, clickCount: 0);
                    }
                    else
                    {
                        var leaveEvt = new LibreWpfHostInputEvent(
                            LibreWpfHostInputEventKind.PointerLeave,
                            record.TimestampMs,
                            x, y, 0, 0,
                            Button: -1, Key: 0, PhysicalKey: 0,
                            Modifiers: mods, PointerOrDeviceId: pointerId, DeviceKind: 2, Text: null);
                        InputReceived?.Invoke(leaveEvt);
                        ForwardPortableInput(in leaveEvt, clickCount: 0);
                    }
                }
                break;
            }

            case FerroHostEventKind.PinchGesture:
            {
                FerroEventReader.UnpackPinchGesture(
                    in record,
                    out float x,
                    out float y,
                    out float deltaX,
                    out float deltaY,
                    out _,
                    out uint ferroMods);
                float wheelDelta = deltaY != 0f ? deltaY : deltaX;
                var evt = new LibreWpfHostInputEvent(
                    LibreWpfHostInputEventKind.PointerWheel,
                    record.TimestampMs,
                    x, y, 0, wheelDelta,
                    Button: -1,
                    Key: 0,
                    PhysicalKey: 0,
                    Modifiers: RemapFerroModifiers(ferroMods) | LibreWpfHostModifiers.Control,
                    PointerOrDeviceId: 0UL,
                    DeviceKind: 2,
                    Text: null);
                InputReceived?.Invoke(evt);
                ForwardPortableInput(in evt, clickCount: 0);
                break;
            }

            case FerroHostEventKind.Suspended:
            {
                bool suspended = (record.Flags & 1u) != 0u;
                if (!suspended)
                {
                    MarkRenderDirty();
                }
                break;
            }

            case FerroHostEventKind.MemoryWarning:
            {
                _compositionTarget?.ResourceCache.DrainPendingRetirements();
                break;
            }

            case FerroHostEventKind.ThemeChanged:
            {
                MarkRenderDirty();
                break;
            }

            case FerroHostEventKind.UserEvent:
            {
                FerroEventReader.UnpackUserEvent(in record, out ulong tag, out ulong payload);
                WindowUserEventReceived?.Invoke(tag, payload);
                break;
            }

            case FerroHostEventKind.Destroyed:
            {
                Destroyed?.Invoke();
                break;
            }
        }
    }

    private void ForwardPortableInput(in LibreWpfHostInputEvent evt, int clickCount)
    {
        if (_sourceWindow is null && _presentationSource is null)
        {
            return;
        }

        if (!PortableWpfServiceRegistry.TryGetWindowActivationService(
                PortableWpfServiceKey.PresentationFramework,
                out IPortableWindowActivationServiceRegistrar activation))
        {
            return;
        }

        if (_sourceWindow is not null &&
            activation is IPortableNativePointerInputService nativePointer &&
            TryBuildPortablePointerInput(in evt, clickCount, out PortablePointerInput? pointerInput) &&
            pointerInput is not null &&
            nativePointer.TryProcessNativePointerInputEvent(
                _sourceWindow,
                pointerInput,
                (int)evt.Modifiers,
                out bool handled))
        {
            if (evt.Kind != LibreWpfHostInputEventKind.PointerMove || handled)
            {
                MarkRenderDirty();
            }
            return;
        }

        if (evt.Kind == LibreWpfHostInputEventKind.TextInput && !string.IsNullOrEmpty(evt.Text))
        {
            foreach (char ch in evt.Text)
            {
                var portableText = new PortableWindowInputEvent(
                    kind: PortableInputTextInput,
                    character: ch,
                    modifiers: (int)evt.Modifiers);
                DispatchToWindowOrSource(activation, portableText);
            }
            MarkRenderDirty();
            return;
        }

        int portableKind = evt.Kind switch
        {
            LibreWpfHostInputEventKind.KeyDown => PortableInputKeyDown,
            LibreWpfHostInputEventKind.KeyUp => PortableInputKeyUp,
            LibreWpfHostInputEventKind.TextInput => PortableInputTextInput,
            LibreWpfHostInputEventKind.PointerMove or LibreWpfHostInputEventKind.PointerEnter => PortableInputMouseMove,
            LibreWpfHostInputEventKind.PointerDown => PortableInputMouseDown,
            LibreWpfHostInputEventKind.PointerUp => PortableInputMouseUp,
            LibreWpfHostInputEventKind.PointerWheel => PortableInputMouseWheel,
            LibreWpfHostInputEventKind.PointerLeave => PortableInputMouseLeave,
            _ => -1,
        };

        if (portableKind < 0)
        {
            return;
        }

        int wpfButton = evt.Button switch
        {
            < 0 => 0,
            0 => 1,
            1 => 2,
            2 => 3,
            3 => 4,
            4 => 5,
            _ => 6,
        };

        string? keyName = evt.Key != 0 ? MapFerroKeyToWpfName(evt.Key) : null;
        var portableEvent = new PortableWindowInputEvent(
            kind: portableKind,
            key: keyName,
            scanCode: evt.PhysicalKey,
            character: null,
            x: evt.X,
            y: evt.Y,
            deltaX: evt.DeltaX,
            deltaY: evt.DeltaY,
            button: wpfButton,
            modifiers: (int)evt.Modifiers);

        DispatchToWindowOrSource(activation, portableEvent);
        if (evt.Kind != LibreWpfHostInputEventKind.PointerMove || portableEvent.Handled)
        {
            MarkRenderDirty();
        }
    }

    private static bool IsStandardAppleCommandShortcutKey(int ferroKey) => ferroKey switch
    {
        2 or 18 or 21 or 22 or 23 or 24 or 25 or 26 or 32 => true, // Back, Space, End, Home, Arrows, Delete
        44 or 46 or 49 or 57 or 58 or 59 or 62 or 65 or 66 or 67 or 68 or 69 => true, // A,C,F,N,O,P,S,V,W,X,Y,Z
        _ => false,
    };

    private void DispatchToWindowOrSource(
        IPortableWindowActivationServiceRegistrar activation,
        PortableWindowInputEvent portableEvent)
    {
        if (_sourceWindow is not null)
        {
            activation.TryProcessInputEvent(_sourceWindow, portableEvent);
        }
        else if (_presentationSource is not null)
        {
            activation.TryProcessPresentationSourceInputEvent(_presentationSource.RawSource, portableEvent);
        }
    }

    public static string MapFerroKeyToWpfName(int ferroKey)
    {
        if ((uint)ferroKey < (uint)s_wpfKeyNames.Length)
        {
            return s_wpfKeyNames[ferroKey];
        }
        return ferroKey.ToString();
    }

    private static LibreWpfCursorKind MapWpfCursorName(string cursorName) => cursorName switch
    {
        "Hand" => LibreWpfCursorKind.Hand,
        "IBeam" => LibreWpfCursorKind.IBeam,
        "Cross" => LibreWpfCursorKind.Cross,
        "Wait" => LibreWpfCursorKind.Wait,
        "AppStarting" => LibreWpfCursorKind.AppStarting,
        "No" => LibreWpfCursorKind.No,
        "Help" => LibreWpfCursorKind.Help,
        "SizeAll" => LibreWpfCursorKind.SizeAll,
        "SizeWE" => LibreWpfCursorKind.SizeWestEast,
        "SizeNS" => LibreWpfCursorKind.SizeNorthSouth,
        "SizeNESW" => LibreWpfCursorKind.TopRightCorner,
        "SizeNWSE" => LibreWpfCursorKind.TopLeftCorner,
        "UpArrow" => LibreWpfCursorKind.UpArrow,
        "None" => LibreWpfCursorKind.None,
        _ => LibreWpfCursorKind.Arrow,
    };

    private static bool TryBuildPortablePointerInput(in LibreWpfHostInputEvent evt, int clickCount, out PortablePointerInput? input)
    {
        PortablePointerEventKind? kind = evt.Kind switch
        {
            LibreWpfHostInputEventKind.PointerMove => PortablePointerEventKind.Move,
            LibreWpfHostInputEventKind.PointerDown => PortablePointerEventKind.Down,
            LibreWpfHostInputEventKind.PointerUp => PortablePointerEventKind.Up,
            LibreWpfHostInputEventKind.PointerEnter => PortablePointerEventKind.Enter,
            LibreWpfHostInputEventKind.PointerLeave => PortablePointerEventKind.Leave,
            LibreWpfHostInputEventKind.PointerWheel => PortablePointerEventKind.Scroll,
            _ => null,
        };

        if (!kind.HasValue)
        {
            input = null;
            return false;
        }

        bool isButtonEvent = kind.Value is PortablePointerEventKind.Down or PortablePointerEventKind.Up;
        int button = isButtonEvent ? Math.Clamp(evt.Button, 0, 63) : -1;
        int effectiveClicks = kind.Value == PortablePointerEventKind.Down ? Math.Max(1, clickCount) : 0;
        double timestampSec = evt.TimestampMs / 1000.0;

        input = new PortablePointerInput(
            kind.Value,
            evt.X,
            evt.Y,
            timestampSec,
            button,
            effectiveClicks,
            (PortablePointerModifiers)(int)evt.Modifiers,
            scrollX: kind.Value == PortablePointerEventKind.Scroll ? evt.DeltaX : 0.0,
            scrollY: kind.Value == PortablePointerEventKind.Scroll ? evt.DeltaY : 0.0);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LibreWpfHostModifiers RemapFerroModifiers(uint ferroModifiers)
    {
        LibreWpfHostModifiers result = LibreWpfHostModifiers.None;
        if ((ferroModifiers & 1u) != 0u) result |= LibreWpfHostModifiers.Alt;
        if ((ferroModifiers & 2u) != 0u) result |= LibreWpfHostModifiers.Control;
        if ((ferroModifiers & 4u) != 0u) result |= LibreWpfHostModifiers.Shift;
        if ((ferroModifiers & 8u) != 0u) result |= LibreWpfHostModifiers.Super;
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static LibreWpfWindowState MapWindowState(FerroHostWindowState state) => state switch
    {
        FerroHostWindowState.Minimized => LibreWpfWindowState.Minimized,
        FerroHostWindowState.Maximized => LibreWpfWindowState.Maximized,
        FerroHostWindowState.FullScreen => LibreWpfWindowState.FullScreen,
        _ => LibreWpfWindowState.Normal,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static FerroHostWindowState MapWindowState(LibreWpfWindowState state) => state switch
    {
        LibreWpfWindowState.Minimized => FerroHostWindowState.Minimized,
        LibreWpfWindowState.Maximized => FerroHostWindowState.Maximized,
        LibreWpfWindowState.FullScreen => FerroHostWindowState.FullScreen,
        _ => FerroHostWindowState.Normal,
    };

    public void AttachExternalSurface(
        in FerroHostRawHandles rawHandles,
        uint physicalWidth,
        uint physicalHeight,
        float scaleFactor)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        uint w = Math.Max(1u, physicalWidth);
        uint h = Math.Max(1u, physicalHeight);
        float s = float.IsFinite(scaleFactor) && scaleFactor is > 0f and <= 8f ? scaleFactor : 1f;
        _compositionTarget?.SetRawHandle(in rawHandles, w, h, s);
        NotifyExternalResize(w, h, s);
    }

    public void DetachExternalSurface()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        FerroHostRawHandles empty = default;
        _compositionTarget?.SetRawHandle(in empty, 1u, 1u, (float)_scaleFactor);
    }

    public void NotifyExternalResize(uint physicalWidth, uint physicalHeight, float scaleFactor)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        uint pw = Math.Max(1u, physicalWidth);
        uint ph = Math.Max(1u, physicalHeight);
        float s = float.IsFinite(scaleFactor) && scaleFactor is > 0f and <= 8f ? scaleFactor : 1f;
        _hasExternalSurfaceSize = true;
        _scaleFactor = s;
        _width = Math.Max(1.0, pw / (double)s);
        _height = Math.Max(1.0, ph / (double)s);
        _compositionTarget?.Resize(pw, ph, s);
        _presentationSource?.SetDeviceScale(s, s);
        _presentationSource?.SetClientSize(_width, _height);
        MarkRenderDirty();
        Resized?.Invoke(new LibreWpfResizeEvent((float)_width, (float)_height, (int)pw, (int)ph, 0u));
    }

    public byte[] ReadPixelsRgba(out uint width, out uint height, out uint stride)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_compositionTarget is not null)
        {
            return _compositionTarget.ReadPixelsRgba(out width, out height, out stride);
        }

        width = 0;
        height = 0;
        stride = 0;
        return Array.Empty<byte>();
    }

    internal byte[] ReadPixelsRgbaInto(ref byte[] scratchBuffer, out uint width, out uint height, out uint stride)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_compositionTarget is null)
        {
            width = height = stride = 0u;
            return Array.Empty<byte>();
        }

        if (scratchBuffer.Length > 0 &&
            _compositionTarget.TryReadPixelsRgba(scratchBuffer, out width, out height, out stride))
        {
            return scratchBuffer;
        }

        byte[] fresh = _compositionTarget.ReadPixelsRgba(out width, out height, out stride);
        if (fresh.Length > 0)
        {
            scratchBuffer = fresh;
        }
        return scratchBuffer;
    }

    private bool UpdateNativeCaret(object owner, in PortableRect bounds)
    {
        if (_disposed || _window is null || _window.IsDisposed) return false;
        _caretOwner = owner;
        try
        {
            _window.SetImeActive(true);
            float cx = (float)Math.Max(0.0, bounds.X);
            float cy = (float)Math.Max(0.0, bounds.Y);
            float cw = (float)Math.Max(1.0, bounds.Width);
            float ch = (float)Math.Max(1.0, bounds.Height);
            _window.SetImeRect(cx, cy, cw, ch);
            var opts = FerroHostTextInputOptions.CreateDefault();
            opts.CaretX = cx;
            opts.CaretY = cy;
            opts.CaretW = cw;
            opts.CaretH = ch;
            _window.SetTextInputOptions(in opts);
            return true;
        }
        catch (FerroHostException)
        {
            return false;
        }
    }

    private void ReleaseNativeCaret(object owner)
    {
        if (!ReferenceEquals(_caretOwner, owner)) return;
        _caretOwner = null;
        if (_disposed || _window is null || _window.IsDisposed) return;
        try
        {
            _window.SetImeActive(false);
        }
        catch (FerroHostException)
        {
        }
    }

    private sealed class FerroNativeCaretBridge : IPortableNativeCaretService
    {
        private readonly FerroWpfWindowHost _host;
        public FerroNativeCaretBridge(FerroWpfWindowHost host) => _host = host;
        public bool TryUpdate(object owner, in PortableRect clientBounds) => _host.UpdateNativeCaret(owner, in clientBounds);
        public void Release(object owner) => _host.ReleaseNativeCaret(owner);
    }

    public FerroHostInsets GetInsets()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _window is not null && !_window.IsDisposed
            ? _window.GetInsets()
            : default;
    }

    public void SetTextInputOptions(in FerroHostTextInputOptions options)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_window is not null && !_window.IsDisposed)
        {
            _window.SetTextInputOptions(in options);
        }
    }

    public void SetBackHandled(bool canGoBack)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_window is not null && !_window.IsDisposed)
        {
            _window.SetBackHandled(canGoBack);
        }
    }

    public void TriggerHapticFeedback(uint actionCode = 0u, uint feedbackType = 3u)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_window is not null && !_window.IsDisposed)
        {
            _window.TriggerHapticFeedback(actionCode, feedbackType);
        }
    }

    private void DetachPresentationSource()
    {
        IFerroPresentationSourceAdapter? src = Interlocked.Exchange(ref _presentationSource, null);
        if (src is not null)
        {
            if (src.RawSource is IPortableNativeCaretHost caretHost && ReferenceEquals(caretHost.NativeCaretService, _caretBridge))
            {
                caretHost.NativeCaretService = null;
            }
            src.RenderRequested -= OnPresentationSourceRenderRequested;
            src.CursorRequested -= OnPresentationSourceCursorRequested;
            src.HitTestOverride = null;
            if (_ownsPresentationSource)
            {
                src.Dispose();
            }
        }
        _ownsPresentationSource = false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _mediaContextRegistration?.Dispose();
        _mediaContextRegistration = null;
        _dispatcherIdleWorkRegistration?.Dispose();
        _dispatcherIdleWorkRegistration = null;
        DetachPresentationSource();
        _pump?.UnregisterWindow(_windowId, this);
        _compositionTarget?.Dispose();
        _compositionTarget = null;
        if (_ownsWindow)
        {
            _window?.Dispose();
        }
    }
}
