// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if LIBREWINFORMS_CANONICAL_INTEGRATION

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibreWinForms.Platform;
using ProGPU.Wpf.Interop;

using SD = System.Drawing;
using SDI = System.Drawing.Imaging;
using SWI = System.Windows.Input;

namespace System.Windows.Forms.Integration
{
    /// <summary>
    /// Lightweight WPF-dispatcher-backed <see cref="LibrePlatformServices"/> registered on demand when
    /// canonical LibreWinForms controls are hosted inside a portable LibreWPF window (for example FerroUI
    /// desktop or Browser WASM) where no standalone WinForms backend (such as LibreWinForms.ProGPU) was
    /// registered beforehand.
    /// </summary>
    internal static class WpfEmbeddedLibrePlatform
    {
        private static readonly object s_gate = new();

        public static void EnsureRegistered(Dispatcher dispatcher)
        {
            if (LibrePlatform.IsRegistered)
            {
                return;
            }

            lock (s_gate)
            {
                if (LibrePlatform.IsRegistered)
                {
                    return;
                }

                Dispatcher targetDispatcher = dispatcher ?? Dispatcher.CurrentDispatcher;
                LibrePlatformServices services = CreateServices(targetDispatcher);
                try
                {
                    LibrePlatform.Register(services);
                }
                catch (InvalidOperationException)
                {
                    services.Dispose();
                }
            }
        }

        public static void EnsureRegisteredIfPortable(Dispatcher dispatcher)
        {
            if (LibrePlatform.IsRegistered)
            {
                return;
            }

            if (!OperatingSystem.IsWindows() || PortableWpfServiceRegistry.NativeInputPump != null)
            {
                EnsureRegistered(dispatcher);
            }
        }

        private static LibrePlatformServices CreateServices(Dispatcher dispatcher)
        {
            WpfLibreDispatcher libreDispatcher = new(dispatcher);
            ManagedLibreHandleRegistry handles = new();
            WpfLibreTimerService timers = new(dispatcher);
            WpfLibreMonitorService monitors = new();
            WpfHostedLibreWindowService windows = new(dispatcher, handles);
            WpfLibrePaintService painting = new(handles, windows);
            DrawingLibreTextRendererService textRenderer = new();
            WpfLibreFontCatalog fontCatalog = new();
            WpfLibrePopupSurfaceService popups = new();
            WpfLibreClipboardService clipboard = new();

            return new LibrePlatformServices(
                libreDispatcher,
                timers,
                handles,
                windows,
                monitors,
                painting,
                UnsupportedLibreDesktopCaptureService.Instance,
                UnsupportedLibreNativeFontInteropService.Instance,
                UnsupportedLibreNativeGraphicsInteropService.Instance,
                UnsupportedLibreVisualStyleService.Instance,
                DefaultLibreSystemSettingsService.Instance,
                textRenderer,
                DefaultLibrePowerStatusService.Instance,
                new ManagedLibreMessageBoxService(
                    libreDispatcher,
                    handles,
                    windows,
                    monitors,
                    painting,
                    textRenderer),
                new ManagedLibreColorDialogService(
                    libreDispatcher,
                    handles,
                    windows,
                    monitors,
                    painting,
                    textRenderer),
                new ManagedLibreFontDialogService(
                    libreDispatcher,
                    handles,
                    windows,
                    monitors,
                    painting,
                    textRenderer,
                    fontCatalog),
                UnsupportedLibreFileDialogService.Instance,
                new DefaultLibreInputLanguageService(CultureInfo.CurrentCulture),
                UnsupportedLibreDragDropService.Instance,
                popups,
                clipboard);
        }

        internal static LibreInputModifiers GetCurrentModifiers()
        {
            ModifierKeys mods = Keyboard.Modifiers;
            LibreInputModifiers result = LibreInputModifiers.None;
            if ((mods & ModifierKeys.Shift) != 0) result |= LibreInputModifiers.Shift;
            if ((mods & ModifierKeys.Control) != 0) result |= LibreInputModifiers.Control;
            if ((mods & ModifierKeys.Alt) != 0) result |= LibreInputModifiers.Alt;
            if ((mods & ModifierKeys.Windows) != 0) result |= LibreInputModifiers.Meta;
            return result;
        }

        internal static LibrePointerButton MapMouseButton(MouseButton button) => button switch
        {
            MouseButton.Left => LibrePointerButton.Primary,
            MouseButton.Right => LibrePointerButton.Secondary,
            MouseButton.Middle => LibrePointerButton.Middle,
            MouseButton.XButton1 => LibrePointerButton.XButton1,
            MouseButton.XButton2 => LibrePointerButton.XButton2,
            _ => LibrePointerButton.None,
        };

        internal static LibreKey MapKey(Key key) => key switch
        {
            Key.Space => LibreKey.Space,
            Key.OemQuotes => LibreKey.Apostrophe,
            Key.OemComma => LibreKey.Comma,
            Key.OemMinus => LibreKey.Minus,
            Key.OemPeriod => LibreKey.Period,
            Key.OemQuestion => LibreKey.Slash,
            Key.D0 => LibreKey.D0,
            Key.D1 => LibreKey.D1,
            Key.D2 => LibreKey.D2,
            Key.D3 => LibreKey.D3,
            Key.D4 => LibreKey.D4,
            Key.D5 => LibreKey.D5,
            Key.D6 => LibreKey.D6,
            Key.D7 => LibreKey.D7,
            Key.D8 => LibreKey.D8,
            Key.D9 => LibreKey.D9,
            Key.OemSemicolon => LibreKey.Semicolon,
            Key.OemPlus => LibreKey.Equal,
            Key.A => LibreKey.A,
            Key.B => LibreKey.B,
            Key.C => LibreKey.C,
            Key.D => LibreKey.D,
            Key.E => LibreKey.E,
            Key.F => LibreKey.F,
            Key.G => LibreKey.G,
            Key.H => LibreKey.H,
            Key.I => LibreKey.I,
            Key.J => LibreKey.J,
            Key.K => LibreKey.K,
            Key.L => LibreKey.L,
            Key.M => LibreKey.M,
            Key.N => LibreKey.N,
            Key.O => LibreKey.O,
            Key.P => LibreKey.P,
            Key.Q => LibreKey.Q,
            Key.R => LibreKey.R,
            Key.S => LibreKey.S,
            Key.T => LibreKey.T,
            Key.U => LibreKey.U,
            Key.V => LibreKey.V,
            Key.W => LibreKey.W,
            Key.X => LibreKey.X,
            Key.Y => LibreKey.Y,
            Key.Z => LibreKey.Z,
            Key.OemOpenBrackets => LibreKey.LeftBracket,
            Key.OemPipe => LibreKey.Backslash,
            Key.OemCloseBrackets => LibreKey.RightBracket,
            Key.OemTilde => LibreKey.GraveAccent,
            Key.Escape => LibreKey.Escape,
            Key.Return => LibreKey.Enter,
            Key.Tab => LibreKey.Tab,
            Key.Back => LibreKey.Backspace,
            Key.Insert => LibreKey.Insert,
            Key.Delete => LibreKey.Delete,
            Key.Right => LibreKey.Right,
            Key.Left => LibreKey.Left,
            Key.Down => LibreKey.Down,
            Key.Up => LibreKey.Up,
            Key.PageUp => LibreKey.PageUp,
            Key.PageDown => LibreKey.PageDown,
            Key.Home => LibreKey.Home,
            Key.End => LibreKey.End,
            Key.CapsLock => LibreKey.CapsLock,
            Key.Scroll => LibreKey.ScrollLock,
            Key.NumLock => LibreKey.NumLock,
            Key.Snapshot => LibreKey.PrintScreen,
            Key.Pause => LibreKey.Pause,
            Key.F1 => LibreKey.F1,
            Key.F2 => LibreKey.F2,
            Key.F3 => LibreKey.F3,
            Key.F4 => LibreKey.F4,
            Key.F5 => LibreKey.F5,
            Key.F6 => LibreKey.F6,
            Key.F7 => LibreKey.F7,
            Key.F8 => LibreKey.F8,
            Key.F9 => LibreKey.F9,
            Key.F10 => LibreKey.F10,
            Key.F11 => LibreKey.F11,
            Key.F12 => LibreKey.F12,
            Key.F13 => LibreKey.F13,
            Key.F14 => LibreKey.F14,
            Key.F15 => LibreKey.F15,
            Key.F16 => LibreKey.F16,
            Key.F17 => LibreKey.F17,
            Key.F18 => LibreKey.F18,
            Key.F19 => LibreKey.F19,
            Key.F20 => LibreKey.F20,
            Key.F21 => LibreKey.F21,
            Key.F22 => LibreKey.F22,
            Key.F23 => LibreKey.F23,
            Key.F24 => LibreKey.F24,
            Key.NumPad0 => LibreKey.NumPad0,
            Key.NumPad1 => LibreKey.NumPad1,
            Key.NumPad2 => LibreKey.NumPad2,
            Key.NumPad3 => LibreKey.NumPad3,
            Key.NumPad4 => LibreKey.NumPad4,
            Key.NumPad5 => LibreKey.NumPad5,
            Key.NumPad6 => LibreKey.NumPad6,
            Key.NumPad7 => LibreKey.NumPad7,
            Key.NumPad8 => LibreKey.NumPad8,
            Key.NumPad9 => LibreKey.NumPad9,
            Key.Decimal => LibreKey.NumPadDecimal,
            Key.Divide => LibreKey.NumPadDivide,
            Key.Multiply => LibreKey.NumPadMultiply,
            Key.Subtract => LibreKey.NumPadSubtract,
            Key.Add => LibreKey.NumPadAdd,
            Key.LeftShift => LibreKey.LeftShift,
            Key.LeftCtrl => LibreKey.LeftControl,
            Key.LeftAlt => LibreKey.LeftAlt,
            Key.LWin => LibreKey.LeftMeta,
            Key.RightShift => LibreKey.RightShift,
            Key.RightCtrl => LibreKey.RightControl,
            Key.RightAlt => LibreKey.RightAlt,
            Key.RWin => LibreKey.RightMeta,
            Key.Apps => LibreKey.Menu,
            _ => LibreKey.Unknown,
        };

        private sealed class WpfLibreDispatcher : ILibreDispatcher, ILibreThreadDispatcherProvider
        {
            private readonly Dispatcher _dispatcher;

            public WpfLibreDispatcher(Dispatcher dispatcher)
            {
                _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            }

            public int ManagedThreadId => _dispatcher.Thread.ManagedThreadId;

            public bool CheckAccess() => _dispatcher.CheckAccess();

            public void Post(Action callback)
            {
                ArgumentNullException.ThrowIfNull(callback);
                _dispatcher.BeginInvoke(DispatcherPriority.Normal, callback);
            }

            public void Send(Action callback)
            {
                ArgumentNullException.ThrowIfNull(callback);
                if (_dispatcher.CheckAccess())
                {
                    callback();
                }
                else
                {
                    _dispatcher.Invoke(callback);
                }
            }

            public void PumpOnce()
            {
                if (!_dispatcher.CheckAccess() || _dispatcher.HasShutdownStarted || OperatingSystem.IsBrowser())
                {
                    return;
                }

                DispatcherFrame frame = new();
                _dispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }

            public void Run(CancellationToken cancellationToken)
            {
                if (OperatingSystem.IsBrowser())
                {
                    return;
                }

                DispatcherFrame frame = new();
                using CancellationTokenRegistration registration = cancellationToken.Register(
                    () => _dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
                Dispatcher.PushFrame(frame);
            }

            public void RunNested(Func<bool> continueCondition, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(continueCondition);
                if (OperatingSystem.IsBrowser())
                {
                    return;
                }

                DispatcherFrame frame = new();
                DispatcherTimer poll = new(DispatcherPriority.Background, _dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(16),
                };
                poll.Tick += (_, _) =>
                {
                    if (cancellationToken.IsCancellationRequested || !continueCondition())
                    {
                        poll.Stop();
                        frame.Continue = false;
                    }
                };
                poll.Start();
                try
                {
                    if (!cancellationToken.IsCancellationRequested && continueCondition())
                    {
                        Dispatcher.PushFrame(frame);
                    }
                }
                finally
                {
                    poll.Stop();
                }
            }

            public void RequestExit()
            {
            }

            public ILibreDispatcher GetForCurrentThread() => this;

            public void Release(ILibreDispatcher dispatcher)
            {
            }
        }

        private sealed class WpfLibreTimerService : ILibreTimerService
        {
            private readonly Dispatcher _dispatcher;

            public WpfLibreTimerService(Dispatcher dispatcher)
            {
                _dispatcher = dispatcher;
            }

            public IDisposable Start(TimeSpan interval, bool repeating, Action callback)
            {
                ArgumentNullException.ThrowIfNull(callback);
                TimeSpan clamped = interval < TimeSpan.FromMilliseconds(1)
                    ? TimeSpan.FromMilliseconds(1)
                    : interval;
                DispatcherTimer timer = new(DispatcherPriority.Normal, _dispatcher)
                {
                    Interval = clamped,
                };
                EventHandler tick = null;
                tick = (_, _) =>
                {
                    if (!repeating)
                    {
                        timer.Stop();
                    }

                    callback();
                };
                timer.Tick += tick;
                timer.Start();
                return new TimerRegistration(timer, tick);
            }

            private sealed class TimerRegistration : IDisposable
            {
                private DispatcherTimer _timer;
                private EventHandler _tick;

                public TimerRegistration(DispatcherTimer timer, EventHandler tick)
                {
                    _timer = timer;
                    _tick = tick;
                }

                public void Dispose()
                {
                    DispatcherTimer timer = Interlocked.Exchange(ref _timer, null);
                    if (timer != null)
                    {
                        timer.Stop();
                        if (_tick != null)
                        {
                            timer.Tick -= _tick;
                        }
                    }
                }
            }
        }

        private sealed class WpfLibreMonitorService : ILibreMonitorService
        {
            public IReadOnlyList<LibreMonitor> GetMonitors()
            {
                int width = 1920;
                int height = 1080;
                try
                {
                    double primaryW = SystemParameters.PrimaryScreenWidth;
                    double primaryH = SystemParameters.PrimaryScreenHeight;
                    if (double.IsFinite(primaryW) && primaryW >= 320 && double.IsFinite(primaryH) && primaryH >= 240)
                    {
                        width = (int)Math.Round(primaryW);
                        height = (int)Math.Round(primaryH);
                    }
                }
                catch
                {
                    // Fall back to standard logical monitor bounds.
                }

                LibreRectangle bounds = new(0, 0, width, height);
                LibreMonitor primary = new("wpf-primary", bounds, bounds, 1.0, IsPrimary: true)
                {
                    NativeCoordinateScale = 1.0,
                };
                return new[] { primary };
            }

            public LibreMonitor GetNearest(LibreRectangle bounds)
                => LibreMonitorSelection.GetNearest(GetMonitors(), bounds);
        }

        private sealed class WpfHostedLibreWindowService : ILibreWindowService
        {
            private readonly Dispatcher _dispatcher;
            private readonly ILibreHandleRegistry _handles;
            private readonly Dictionary<nint, WpfHostedLibreWindow> _windows = new();

            public WpfHostedLibreWindowService(Dispatcher dispatcher, ILibreHandleRegistry handles)
            {
                _dispatcher = dispatcher;
                _handles = handles;
            }

            public ILibreWindow Create(in LibreWindowCreateOptions options, ILibreWindowEvents events)
            {
                ArgumentNullException.ThrowIfNull(events);
                WpfHostedLibreWindow window = new(this, _dispatcher, _handles, in options, events);
                lock (_windows)
                {
                    _windows[window.Handle.Value] = window;
                }

                return window;
            }

            internal WpfHostedLibreWindow TryGet(LibreHandle handle)
            {
                lock (_windows)
                {
                    _windows.TryGetValue(handle.Value, out WpfHostedLibreWindow window);
                    return window;
                }
            }

            internal void Unregister(LibreHandle handle)
            {
                lock (_windows)
                {
                    _windows.Remove(handle.Value);
                }
            }
        }

        private sealed class WpfHostedLibreWindow : ILibreWindow
        {
            private readonly WpfHostedLibreWindowService _service;
            private readonly Dispatcher _dispatcher;
            private readonly ILibreHandleRegistry _handles;
            private readonly ILibreWindowEvents _events;
            private readonly LibreHandle _handle;
            private readonly WpfWinFormsSurfaceElement _surface;
            private Window _wpfWindow;
            private string _title;
            private LibreHandle _owner;
            private LibreRectangle _bounds;
            private LibreWindowState _state;
            private bool _visible;
            private bool _enabled = true;
            private bool _topMost;
            private LibreWindowBorder _border;
            private bool _showInTaskbar;
            private bool _canMinimize;
            private bool _canMaximize;
            private bool _canClose;
            private double _opacity;
            private bool _disposed;
            private bool _closedNotified;

            public WpfHostedLibreWindow(
                WpfHostedLibreWindowService service,
                Dispatcher dispatcher,
                ILibreHandleRegistry handles,
                in LibreWindowCreateOptions options,
                ILibreWindowEvents events)
            {
                _service = service;
                _dispatcher = dispatcher;
                _handles = handles;
                _events = events;
                _handle = handles.Allocate(this, LibreHandleKind.Window);
                _title = options.Title ?? string.Empty;
                _owner = options.Owner;
                _bounds = options.Bounds;
                _state = options.InitialState;
                _visible = options.Options.HasFlag(LibreWindowOptions.Visible);
                _topMost = options.Options.HasFlag(LibreWindowOptions.TopMost);
                _border = options.Options.HasFlag(LibreWindowOptions.Decorated)
                    ? (options.Options.HasFlag(LibreWindowOptions.Resizable) ? LibreWindowBorder.Resizable : LibreWindowBorder.Fixed)
                    : LibreWindowBorder.Hidden;
                _showInTaskbar = options.ShowInTaskbar;
                _canMinimize = options.CanMinimize;
                _canMaximize = options.CanMaximize;
                _canClose = options.CanClose;
                _opacity = Math.Clamp(options.Opacity, 0d, 1d);
                CoordinateMode = options.CoordinateMode;
                DpiScale = double.IsFinite(options.InitialDpiScale) && options.InitialDpiScale > 0d ? options.InitialDpiScale : 1d;
                FramebufferScale = DpiScale;

                _surface = new WpfWinFormsSurfaceElement(this);
            }

            public LibreHandle Handle => _handle;

            public string Title
            {
                get => _title;
                set
                {
                    _title = value ?? string.Empty;
                    _wpfWindow?.Title = _title;
                }
            }

            public LibreHandle Owner
            {
                get => _owner;
                set => _owner = value;
            }

            public LibreRectangle Bounds
            {
                get => _bounds;
                set
                {
                    _bounds = value;
                    if (_wpfWindow != null)
                    {
                        _wpfWindow.Left = value.X;
                        _wpfWindow.Top = value.Y;
                        _wpfWindow.Width = Math.Max(1, value.Width);
                        _wpfWindow.Height = Math.Max(1, value.Height);
                    }
                }
            }

            public LibreWindowState State
            {
                get => _state;
                set
                {
                    _state = value;
                    _wpfWindow?.WindowState = value switch
                    {
                        LibreWindowState.Maximized => WindowState.Maximized,
                        LibreWindowState.Minimized => WindowState.Minimized,
                        _ => WindowState.Normal,
                    };
                }
            }

            public bool Visible => _visible;

            public bool Enabled
            {
                get => _enabled;
                set
                {
                    _enabled = value;
                    _wpfWindow?.IsEnabled = value;
                }
            }

            public bool TopMost
            {
                get => _topMost;
                set
                {
                    _topMost = value;
                    _wpfWindow?.Topmost = value;
                }
            }

            public LibreWindowBorder Border
            {
                get => _border;
                set => _border = value;
            }

            public bool ShowInTaskbar
            {
                get => _showInTaskbar;
                set
                {
                    _showInTaskbar = value;
                    _wpfWindow?.ShowInTaskbar = value;
                }
            }

            public bool CanMinimize { get => _canMinimize; set => _canMinimize = value; }
            public bool CanMaximize { get => _canMaximize; set => _canMaximize = value; }
            public bool CanClose { get => _canClose; set => _canClose = value; }

            public double Opacity
            {
                get => _opacity;
                set
                {
                    _opacity = Math.Clamp(value, 0d, 1d);
                    _wpfWindow?.Opacity = _opacity;
                }
            }

            public LibreWindowCoordinateMode CoordinateMode { get; }
            public double FramebufferScale { get; }
            public double DpiScale { get; }

            public void SetZOrder(LibreWindowZOrder value)
            {
                if (value == LibreWindowZOrder.Front)
                {
                    _wpfWindow?.Activate();
                }
            }

            public void SetCursor(LibreCursorShape shape) { }
            public void SetCursorVisible(bool visible) { }
            public void SetSizeConstraints(LibreSize minimum, LibreSize maximum) { }
            public void SetIcons(IReadOnlyList<LibreWindowIcon> icons) { }

            public void Show()
            {
                if (_disposed)
                {
                    return;
                }

                _visible = true;
                EnsureWpfWindow();
                if (_wpfWindow != null && !_wpfWindow.IsVisible)
                {
                    try
                    {
                        _wpfWindow.Show();
                    }
                    catch
                    {
                        // Ignore transient secondary-window display failures on single-canvas hosts.
                    }
                }

                Invalidate();
            }

            public void Hide()
            {
                _visible = false;
                if (_wpfWindow != null && _wpfWindow.IsVisible)
                {
                    _wpfWindow.Hide();
                }
            }

            public void Activate()
            {
                _wpfWindow?.Activate();
            }

            public void Invalidate()
            {
                if (!_disposed)
                {
                    _surface.RequestRepaint();
                }
            }

            public void PresentPendingPaint()
            {
                if (!_disposed && _visible)
                {
                    _surface.InvalidateVisual();
                }
            }

            public void Close()
            {
                if (_disposed)
                {
                    return;
                }

                if (!_events.Closing())
                {
                    return;
                }

                _visible = false;
                Window window = _wpfWindow;
                _wpfWindow = null;
                if (window != null)
                {
                    try
                    {
                        window.Close();
                    }
                    catch
                    {
                    }
                }

                if (!_closedNotified)
                {
                    _closedNotified = true;
                    _events.Closed();
                }
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _visible = false;
                _service.Unregister(_handle);
                _handles.Release(_handle);
                _surface.Dispose();
                Window window = _wpfWindow;
                _wpfWindow = null;
                if (window != null)
                {
                    try
                    {
                        window.Close();
                    }
                    catch
                    {
                    }
                }
            }

            internal void DispatchPaint(SD.Graphics graphics, int width, int height)
            {
                if (_disposed)
                {
                    return;
                }

                LibreRectangle rect = new(0, 0, width, height);
                _events.PaintRequested(new SimplePaintFrame(graphics, rect, rect));
            }

            internal void DispatchInput(in LibreInputEvent inputEvent)
            {
                if (!_disposed)
                {
                    _events.Input(in inputEvent);
                }
            }

            private void EnsureWpfWindow()
            {
                if (_wpfWindow != null || OperatingSystem.IsBrowser())
                {
                    return;
                }

                _wpfWindow = new Window
                {
                    Title = _title,
                    Left = _bounds.X,
                    Top = _bounds.Y,
                    Width = Math.Max(1, _bounds.Width),
                    Height = Math.Max(1, _bounds.Height),
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    WindowStyle = _border == LibreWindowBorder.Hidden ? WindowStyle.None : WindowStyle.SingleBorderWindow,
                    ResizeMode = _border == LibreWindowBorder.Resizable ? ResizeMode.CanResize : ResizeMode.NoResize,
                    ShowInTaskbar = _showInTaskbar,
                    Topmost = _topMost,
                    IsEnabled = _enabled,
                    Content = _surface,
                };

                _wpfWindow.SizeChanged += (_, e) =>
                {
                    if (!_disposed)
                    {
                        _bounds = new LibreRectangle(
                            _bounds.X,
                            _bounds.Y,
                            Math.Max(1, (int)Math.Round(e.NewSize.Width)),
                            Math.Max(1, (int)Math.Round(e.NewSize.Height)));
                        _events.BoundsChanged(_bounds);
                    }
                };
                _wpfWindow.Closing += (_, e) =>
                {
                    if (!_disposed && !_events.Closing())
                    {
                        e.Cancel = true;
                    }
                };
                _wpfWindow.Closed += (_, _) =>
                {
                    _wpfWindow = null;
                    if (!_disposed && !_closedNotified)
                    {
                        _closedNotified = true;
                        _events.Closed();
                    }
                };
            }

            private sealed class SimplePaintFrame : ILibrePaintFrame
            {
                public SimplePaintFrame(SD.Graphics graphics, LibreRectangle surfaceBounds, LibreRectangle dirtyRectangle)
                {
                    Graphics = graphics;
                    SurfaceBounds = surfaceBounds;
                    DirtyRectangle = dirtyRectangle;
                }

                public SD.Graphics Graphics { get; }
                public LibreRectangle SurfaceBounds { get; }
                public LibreRectangle DirtyRectangle { get; }
            }

            private sealed class WpfWinFormsSurfaceElement : FrameworkElement, IDisposable
            {
                private readonly WpfHostedLibreWindow _owner;
                private SD.Bitmap _bitmap;
                private WriteableBitmap _wpfBitmap;
                private ILibreVectorRecordingSession _vectorSession;
                private WpfVectorDrawSink _vectorSink;
                private int _repaintQueued;
                private bool _disposed;

                public WpfWinFormsSurfaceElement(WpfHostedLibreWindow owner)
                {
                    _owner = owner;
                    Focusable = true;
                    ClipToBounds = true;
                }

                public void RequestRepaint()
                {
                    if (_disposed || Interlocked.Exchange(ref _repaintQueued, 1) != 0)
                    {
                        return;
                    }

                    Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
                    {
                        Interlocked.Exchange(ref _repaintQueued, 0);
                        if (!_disposed)
                        {
                            InvalidateVisual();
                        }
                    }));
                }

                protected override void OnRender(DrawingContext drawingContext)
                {
                    base.OnRender(drawingContext);
                    if (_disposed)
                    {
                        return;
                    }

                    int width = Math.Max(1, (int)Math.Round(ActualWidth > 0 ? ActualWidth : _owner._bounds.Width));
                    int height = Math.Max(1, (int)Math.Round(ActualHeight > 0 ? ActualHeight : _owner._bounds.Height));

                    if (LibreVectorGraphicsBridge.IsSupported)
                    {
                        try
                        {
                            if (_vectorSession == null)
                            {
                                _vectorSession = LibreVectorGraphicsBridge.TryCreateSession(width, height, 96f, 96f);
                            }
                            else
                            {
                                _vectorSession.Reset(width, height, 96f, 96f);
                            }

                            if (_vectorSession != null)
                            {
                                _vectorSession.Graphics.Clear(SD.SystemColors.Control);
                                _owner.DispatchPaint(_vectorSession.Graphics, width, height);
                                _vectorSink ??= new WpfVectorDrawSink();
                                _vectorSink.Begin(drawingContext, 1.0);
                                try
                                {
                                    if (_vectorSession.ReplayTo(_vectorSink))
                                    {
                                        return;
                                    }
                                }
                                finally
                                {
                                    _vectorSink.End();
                                }
                            }
                        }
                        catch
                        {
                            // Fall through to legacy bitmap readback path on desktop if needed.
                        }
                    }

                    if (_bitmap == null || _bitmap.Width != width || _bitmap.Height != height)
                    {
                        _bitmap?.Dispose();
                        _bitmap = new SD.Bitmap(width, height, SDI.PixelFormat.Format32bppArgb);
                        _wpfBitmap = new WriteableBitmap(width, height, 96.0, 96.0, PixelFormats.Bgra32, null);
                    }

                    using (SD.Graphics graphics = SD.Graphics.FromImage(_bitmap))
                    {
                        graphics.Clear(SD.SystemColors.Control);
                        _owner.DispatchPaint(graphics, width, height);
                    }

                    SDI.BitmapData data = _bitmap.LockBits(
                        new SD.Rectangle(0, 0, width, height),
                        SDI.ImageLockMode.ReadOnly,
                        SDI.PixelFormat.Format32bppArgb);
                    try
                    {
                        int stride = Math.Abs(data.Stride);
                        if (data.Scan0 != IntPtr.Zero && stride * height > 0)
                        {
                            _wpfBitmap.WritePixels(new Int32Rect(0, 0, width, height), data.Scan0, stride * height, stride);
                        }
                    }
                    finally
                    {
                        _bitmap.UnlockBits(data);
                    }

                    drawingContext.DrawImage(_wpfBitmap, new Rect(0, 0, ActualWidth > 0 ? ActualWidth : width, ActualHeight > 0 ? ActualHeight : height));
                }

                protected override void OnMouseDown(SWI.MouseButtonEventArgs e)
                {
                    base.OnMouseDown(e);
                    Focus();
                    Point p = e.GetPosition(this);
                    LibreInputEvent ev = new(
                        LibreInputEventKind.PointerDown,
                        Stopwatch.GetTimestamp(),
                        GetCurrentModifiers(),
                        LibreKey.Unknown,
                        null,
                        new LibrePoint((int)Math.Round(p.X), (int)Math.Round(p.Y)),
                        default,
                        MapMouseButton(e.ChangedButton));
                    _owner.DispatchInput(in ev);
                    RequestRepaint();
                }

                protected override void OnMouseUp(SWI.MouseButtonEventArgs e)
                {
                    base.OnMouseUp(e);
                    Point p = e.GetPosition(this);
                    LibreInputEvent ev = new(
                        LibreInputEventKind.PointerUp,
                        Stopwatch.GetTimestamp(),
                        GetCurrentModifiers(),
                        LibreKey.Unknown,
                        null,
                        new LibrePoint((int)Math.Round(p.X), (int)Math.Round(p.Y)),
                        default,
                        MapMouseButton(e.ChangedButton));
                    _owner.DispatchInput(in ev);
                    RequestRepaint();
                }

                protected override void OnMouseMove(SWI.MouseEventArgs e)
                {
                    base.OnMouseMove(e);
                    Point p = e.GetPosition(this);
                    LibreInputEvent ev = new(
                        LibreInputEventKind.PointerMove,
                        Stopwatch.GetTimestamp(),
                        GetCurrentModifiers(),
                        LibreKey.Unknown,
                        null,
                        new LibrePoint((int)Math.Round(p.X), (int)Math.Round(p.Y)),
                        default,
                        LibrePointerButton.None);
                    _owner.DispatchInput(in ev);
                }

                protected override void OnMouseWheel(SWI.MouseWheelEventArgs e)
                {
                    base.OnMouseWheel(e);
                    Point p = e.GetPosition(this);
                    LibreInputEvent ev = new(
                        LibreInputEventKind.PointerWheel,
                        Stopwatch.GetTimestamp(),
                        GetCurrentModifiers(),
                        LibreKey.Unknown,
                        null,
                        new LibrePoint((int)Math.Round(p.X), (int)Math.Round(p.Y)),
                        new LibrePoint(0, e.Delta),
                        LibrePointerButton.None);
                    _owner.DispatchInput(in ev);
                    RequestRepaint();
                }

                protected override void OnKeyDown(SWI.KeyEventArgs e)
                {
                    base.OnKeyDown(e);
                    Key resolved = e.Key == Key.System ? e.SystemKey : e.Key;
                    LibreInputEvent ev = new(
                        LibreInputEventKind.KeyDown,
                        Stopwatch.GetTimestamp(),
                        GetCurrentModifiers(),
                        MapKey(resolved),
                        null,
                        default,
                        default,
                        LibrePointerButton.None);
                    _owner.DispatchInput(in ev);
                    RequestRepaint();
                }

                protected override void OnKeyUp(SWI.KeyEventArgs e)
                {
                    base.OnKeyUp(e);
                    Key resolved = e.Key == Key.System ? e.SystemKey : e.Key;
                    LibreInputEvent ev = new(
                        LibreInputEventKind.KeyUp,
                        Stopwatch.GetTimestamp(),
                        GetCurrentModifiers(),
                        MapKey(resolved),
                        null,
                        default,
                        default,
                        LibrePointerButton.None);
                    _owner.DispatchInput(in ev);
                    RequestRepaint();
                }

                protected override void OnTextInput(TextCompositionEventArgs e)
                {
                    base.OnTextInput(e);
                    if (!string.IsNullOrEmpty(e.Text))
                    {
                        LibreInputEvent ev = new(
                            LibreInputEventKind.TextInput,
                            Stopwatch.GetTimestamp(),
                            GetCurrentModifiers(),
                            LibreKey.Unknown,
                            e.Text,
                            default,
                            default,
                            LibrePointerButton.None);
                        _owner.DispatchInput(in ev);
                        RequestRepaint();
                    }
                }

                public void Dispose()
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    _vectorSession?.Dispose();
                    _vectorSession = null;
                    _vectorSink = null;
                    _bitmap?.Dispose();
                    _bitmap = null;
                    _wpfBitmap = null;
                }
            }
        }

        private sealed class WpfLibrePaintService : ILibrePaintService
        {
            private readonly ILibreHandleRegistry _handles;
            private readonly WpfHostedLibreWindowService _windows;
            private readonly SD.Bitmap _scratchBitmap = new(1, 1, SDI.PixelFormat.Format32bppArgb);

            public WpfLibrePaintService(ILibreHandleRegistry handles, WpfHostedLibreWindowService windows)
            {
                _handles = handles;
                _windows = windows;
            }

            public SD.Graphics CreateGraphics(LibreHandle target, LibrePoint origin, LibreRectangle clipRectangle)
            {
                int width = Math.Max(1, clipRectangle.Width > 0 ? clipRectangle.Width : 1);
                int height = Math.Max(1, clipRectangle.Height > 0 ? clipRectangle.Height : 1);
                SD.Bitmap surface = (width == 1 && height == 1)
                    ? _scratchBitmap
                    : new SD.Bitmap(Math.Min(width, 4096), Math.Min(height, 4096), SDI.PixelFormat.Format32bppArgb);
                SD.Graphics graphics = SD.Graphics.FromImage(surface);
                if (origin.X != 0 || origin.Y != 0)
                {
                    graphics.TranslateTransform(-origin.X, -origin.Y);
                }

                return graphics;
            }

            public void Invalidate(LibreHandle target, LibreRectangle dirtyRectangle)
                => _windows.TryGet(target)?.Invalidate();

            public void InvalidateAll(LibreHandle target)
                => _windows.TryGet(target)?.Invalidate();

            public void Present(LibreHandle target)
                => _windows.TryGet(target)?.PresentPendingPaint();
        }

        private sealed class DrawingLibreTextRendererService : ILibreTextRendererService
        {
            private readonly object _measureLock = new();
            private readonly SD.Bitmap _measureBitmap = new(1, 1, SDI.PixelFormat.Format32bppArgb);

            public void DrawText(
                SD.Graphics graphics,
                string text,
                SD.Font font,
                SD.Rectangle bounds,
                SD.Color foreColor,
                SD.Color backColor,
                LibreTextFormat format)
            {
                ArgumentNullException.ThrowIfNull(graphics);
                if (string.IsNullOrEmpty(text))
                {
                    return;
                }

                if (backColor.A > 0 && backColor != SD.Color.Transparent)
                {
                    using SD.SolidBrush backBrush = new(backColor);
                    graphics.FillRectangle(backBrush, bounds);
                }

                using SD.SolidBrush foreBrush = new(foreColor);
                using SD.StringFormat stringFormat = CreateStringFormat(format);
                SD.Font resolvedFont = font ?? SD.SystemFonts.DefaultFont;
                graphics.DrawString(text, resolvedFont, foreBrush, bounds, stringFormat);
            }

            public SD.Size MeasureText(
                SD.Graphics graphics,
                string text,
                SD.Font font,
                SD.Size proposedSize,
                LibreTextFormat format)
            {
                if (string.IsNullOrEmpty(text))
                {
                    return SD.Size.Empty;
                }

                SD.Font resolvedFont = font ?? SD.SystemFonts.DefaultFont;
                using SD.StringFormat stringFormat = CreateStringFormat(format);
                SD.SizeF layoutArea = proposedSize.Width > 0 && proposedSize.Height > 0
                    ? new SD.SizeF(proposedSize.Width, proposedSize.Height)
                    : new SD.SizeF(int.MaxValue, int.MaxValue);

                SD.SizeF measured;
                if (graphics != null)
                {
                    measured = graphics.MeasureString(text, resolvedFont, layoutArea, stringFormat);
                }
                else
                {
                    lock (_measureLock)
                    {
                        using SD.Graphics scratch = SD.Graphics.FromImage(_measureBitmap);
                        measured = scratch.MeasureString(text, resolvedFont, layoutArea, stringFormat);
                    }
                }

                return new SD.Size(
                    Math.Max(0, (int)Math.Ceiling(measured.Width)),
                    Math.Max(0, (int)Math.Ceiling(measured.Height)));
            }

            private static SD.StringFormat CreateStringFormat(LibreTextFormat format)
            {
                SD.StringFormat sf = new(SD.StringFormat.GenericTypographic);
                if ((format & LibreTextFormat.HorizontalCenter) != 0)
                    sf.Alignment = SD.StringAlignment.Center;
                else if ((format & LibreTextFormat.Right) != 0)
                    sf.Alignment = SD.StringAlignment.Far;
                else
                    sf.Alignment = SD.StringAlignment.Near;

                if ((format & LibreTextFormat.VerticalCenter) != 0)
                    sf.LineAlignment = SD.StringAlignment.Center;
                else if ((format & LibreTextFormat.Bottom) != 0)
                    sf.LineAlignment = SD.StringAlignment.Far;
                else
                    sf.LineAlignment = SD.StringAlignment.Near;

                if ((format & LibreTextFormat.NoClipping) != 0)
                    sf.FormatFlags |= SD.StringFormatFlags.NoClip;
                if ((format & LibreTextFormat.SingleLine) != 0 || (format & LibreTextFormat.WordBreak) == 0)
                    sf.FormatFlags |= SD.StringFormatFlags.NoWrap;
                if ((format & LibreTextFormat.RightToLeft) != 0)
                    sf.FormatFlags |= SD.StringFormatFlags.DirectionRightToLeft;

                if ((format & LibreTextFormat.EndEllipsis) != 0)
                    sf.Trimming = SD.StringTrimming.EllipsisCharacter;
                else if ((format & LibreTextFormat.PathEllipsis) != 0)
                    sf.Trimming = SD.StringTrimming.EllipsisPath;
                else if ((format & LibreTextFormat.WordEllipsis) != 0)
                    sf.Trimming = SD.StringTrimming.EllipsisWord;

                if ((format & LibreTextFormat.NoPrefix) != 0)
                    sf.HotkeyPrefix = SD.Text.HotkeyPrefix.None;
                else if ((format & LibreTextFormat.HidePrefix) != 0)
                    sf.HotkeyPrefix = SD.Text.HotkeyPrefix.Hide;
                else
                    sf.HotkeyPrefix = SD.Text.HotkeyPrefix.Show;

                return sf;
            }
        }

        private sealed class WpfLibreFontCatalog : ILibreFontCatalog
        {
            public IReadOnlyList<LibreFontFamilyInfo> GetFamilies()
            {
                List<LibreFontFamilyInfo> result = new();
                try
                {
                    foreach (SD.FontFamily family in SD.FontFamily.Families)
                    {
                        result.Add(new LibreFontFamilyInfo(
                            family.Name,
                            family.IsStyleAvailable(SD.FontStyle.Regular),
                            family.IsStyleAvailable(SD.FontStyle.Bold),
                            family.IsStyleAvailable(SD.FontStyle.Italic),
                            family.IsStyleAvailable(SD.FontStyle.Bold | SD.FontStyle.Italic),
                            IsFixedPitch: false,
                            IsVector: false,
                            IsVertical: false,
                            IsSymbol: false));
                    }
                }
                catch
                {
                }

                if (result.Count == 0)
                {
                    result.Add(new LibreFontFamilyInfo("Sans Serif", true, true, true, true, false, false, false, false));
                }

                return result;
            }
        }

        private sealed class WpfLibrePopupSurfaceService : ILibrePopupSurfaceService
        {
            public SD.Graphics CreateGraphics(in LibrePopupSurfaceRequest request)
            {
                int width = Math.Max(1, Math.Min(request.ScreenBounds.Width, 2048));
                int height = Math.Max(1, Math.Min(request.ScreenBounds.Height, 2048));
                SD.Bitmap bitmap = new(width, height, SDI.PixelFormat.Format32bppArgb);
                return SD.Graphics.FromImage(bitmap);
            }

            public void Hide(LibreHandle owner, LibrePopupId popup)
            {
            }
        }

        private sealed class WpfLibreClipboardService : ILibreClipboardService
        {
            private string _localFallbackText;

            public bool IsSupported => true;

            public void Clear()
            {
                _localFallbackText = null;
                try
                {
                    System.Windows.Clipboard.Clear();
                }
                catch
                {
                }
            }

            public ILibreDataTransfer GetData()
            {
                string text = _localFallbackText;
                try
                {
                    if (System.Windows.Clipboard.ContainsText())
                    {
                        text = System.Windows.Clipboard.GetText();
                    }
                }
                catch
                {
                }

                return text != null ? new TextDataTransfer(text) : null;
            }

            public void SetData(ILibreDataTransfer data, bool persist, int retryTimes, int retryDelay)
            {
                ArgumentNullException.ThrowIfNull(data);
                string text = data.GetData("UnicodeText", autoConvert: true) as string
                    ?? data.GetData("Text", autoConvert: true) as string
                    ?? data.GetData("System.String", autoConvert: true) as string;
                _localFallbackText = text;
                if (text != null)
                {
                    try
                    {
                        System.Windows.Clipboard.SetText(text);
                    }
                    catch
                    {
                    }
                }
            }

            private sealed class TextDataTransfer : ILibreDataTransfer
            {
                private static readonly string[] s_formats = new[] { "UnicodeText", "Text", "System.String" };
                private readonly string _text;

                public TextDataTransfer(string text)
                {
                    _text = text;
                }

                public IReadOnlyList<string> Formats => s_formats;

                public bool Contains(string format, bool autoConvert)
                    => string.Equals(format, "UnicodeText", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(format, "Text", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(format, "System.String", StringComparison.OrdinalIgnoreCase);

                public object GetData(string format, bool autoConvert)
                    => Contains(format, autoConvert) ? _text : null;
            }
        }
    }
}

#endif
