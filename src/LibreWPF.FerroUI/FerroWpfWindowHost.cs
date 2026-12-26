using System.Runtime.CompilerServices;
using FerroUI.Host.Interop;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;

namespace LibreWPF.FerroUI;

/// <summary>
/// Standalone FerroUI window host bridging <see cref="FerroWindow"/> and <c>'FHE1'</c> events
/// directly into LibreWPF's windowing, input, resize, DPI, IME, and lifecycle callbacks with
/// zero Silk.NET and zero ProGPU dependencies.
/// </summary>
public sealed class FerroWpfWindowHost : ILibreWpfWindowHost
{
    // Matches LibreWPF's WpfInputEventKind / PortableWindowInputEvent.Kind values.
    private const int PortableInputKeyDown = 0;
    private const int PortableInputKeyUp = 1;
    private const int PortableInputTextInput = 2;
    private const int PortableInputMouseMove = 3;
    private const int PortableInputMouseDown = 4;
    private const int PortableInputMouseUp = 5;
    private const int PortableInputMouseWheel = 6;
    private const int PortableInputMouseLeave = 7;

    private readonly FerroWindow? _window;
    private readonly FerroWpfDispatcherPump? _pump;
    private readonly ulong _windowId;
    private readonly object? _sourceWindow;
    private readonly bool _ownsWindow;

    private FerroWpfCompositionTarget? _compositionTarget;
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
    private LibreWpfWindowState _windowState;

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
            // Headless or early window before metrics query is ready.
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

    /// <summary>
    /// Creates a synthetic (non-native) window host attached to <paramref name="pump"/> for
    /// deterministic <c>'FHE1'</c> event dispatch and lifecycle unit testing without requiring
    /// the native library.
    /// </summary>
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

    public LibreWpfWindowState WindowState => _windowState;

    public ILibreWpfCompositionTarget? CompositionTarget => _compositionTarget;

    public FerroWpfCompositionTarget? FerroCompositionTarget => _compositionTarget;

    public object? RootVisual
    {
        get => _rootVisual;
        set
        {
            _rootVisual = value;
            if (_compositionTarget is not null && !_disposed)
            {
                _compositionTarget.SyncVisualTree(value);
                RequestRedraw();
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
        if (_rootVisual is not null)
        {
            target.SyncVisualTree(_rootVisual);
        }
    }

    public void Show()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _window?.Show();
        _isVisible = true;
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

        if (_compositionTarget is not null)
        {
            uint pw = (uint)Math.Max(1, Math.Round(w * _scaleFactor));
            uint ph = (uint)Math.Max(1, Math.Round(h * _scaleFactor));
            _compositionTarget.Resize(pw, ph, (float)_scaleFactor);
        }
    }

    public void SetPosition(int x, int y)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _posX = x;
        _posY = y;
        _window?.SetPosition(x, y);
    }

    public void SetWindowState(LibreWpfWindowState state)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _windowState = state;
        _window?.SetState(MapWindowState(state));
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

        _window?.RequestRedraw();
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

    /// <summary>
    /// Processes a single <c>'FHE1'</c> <see cref="FerroHostEventRecord"/> with minimal/zero
    /// allocations, updating cached metrics, raising typed host events, and forwarding input
    /// into <see cref="PortableWpfServiceRegistry"/> when a source WPF window is attached.
    /// </summary>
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
                Resized?.Invoke(new LibreWpfResizeEvent(logicalW, logicalH, physicalW, physicalH, reason));
                break;
            }

            case FerroHostEventKind.Moved:
            {
                FerroEventReader.UnpackMoved(in record, out int x, out int y);
                _posX = x;
                _posY = y;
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
                RedrawRequested?.Invoke(new LibreWpfRedrawEvent(dx, dy, dw, dh));
                break;
            }

            case FerroHostEventKind.WindowStateChanged:
            {
                FerroEventReader.UnpackWindowStateChanged(in record, out FerroHostWindowState state, out bool occluded);
                _windowState = MapWindowState(state);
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
                ForwardPortableInput(in evt);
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
                ForwardPortableInput(in evt);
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
                ForwardPortableInput(in evt);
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
                ForwardPortableInput(in evt);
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
                ForwardPortableInput(in evt);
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
                ForwardPortableInput(in evt);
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
                ForwardPortableInput(in evt);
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
                    ForwardPortableInput(in textEvt);
                }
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

    private void ForwardPortableInput(in LibreWpfHostInputEvent evt)
    {
        if (_sourceWindow is null)
        {
            return;
        }

        if (!PortableWpfServiceRegistry.TryGetWindowActivationService(
                PortableWpfServiceKey.PresentationFramework,
                out IPortableWindowActivationServiceRegistrar activation))
        {
            return;
        }

        // Fast native pointer input service path when supported by PresentationFramework.
        if (activation is IPortableNativePointerInputService nativePointer &&
            TryBuildPortablePointerInput(in evt, out PortablePointerInput? pointerInput) &&
            pointerInput is not null &&
            nativePointer.TryProcessNativePointerInputEvent(
                _sourceWindow,
                pointerInput,
                (int)evt.Modifiers,
                out _))
        {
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
                activation.TryProcessInputEvent(_sourceWindow, portableText);
            }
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

        // Map FerroUI button codes (0=Left, 1=Right, 2=Middle, 3=Back, 4=Forward)
        // to LibreWPF WpfMouseButton (0=None, 1=Left, 2=Right, 3=Middle, 4=XButton1, 5=XButton2, 6=Other).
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

        var portableEvent = new PortableWindowInputEvent(
            kind: portableKind,
            key: evt.Key != 0 ? evt.Key.ToString() : null,
            scanCode: evt.PhysicalKey,
            character: null,
            x: evt.X,
            y: evt.Y,
            deltaX: evt.DeltaX,
            deltaY: evt.DeltaY,
            button: wpfButton,
            modifiers: (int)evt.Modifiers);

        activation.TryProcessInputEvent(_sourceWindow, portableEvent);
    }

    private static bool TryBuildPortablePointerInput(in LibreWpfHostInputEvent evt, out PortablePointerInput? input)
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
        int clickCount = kind.Value == PortablePointerEventKind.Down ? 1 : 0;
        double timestampSec = evt.TimestampMs / 1000.0;

        input = new PortablePointerInput(
            kind.Value,
            evt.X,
            evt.Y,
            timestampSec,
            button,
            clickCount,
            (PortablePointerModifiers)(int)evt.Modifiers,
            scrollX: kind.Value == PortablePointerEventKind.Scroll ? evt.DeltaX : 0.0,
            scrollY: kind.Value == PortablePointerEventKind.Scroll ? evt.DeltaY : 0.0);
        return true;
    }

    /// <summary>
    /// Remaps FerroUI's <c>KeyModifiers</c> bitmask (<c>Alt=1, Control=2, Shift=4, Meta=8</c>)
    /// to LibreWPF's <see cref="LibreWpfHostModifiers"/> (<c>Shift=1, Control=2, Alt=4, Super=8</c>).
    /// </summary>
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pump?.UnregisterWindow(_windowId, this);
        _compositionTarget?.Dispose();
        _compositionTarget = null;
        if (_ownsWindow)
        {
            _window?.Dispose();
        }
    }
}
