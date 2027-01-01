// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
#if LIBREWINFORMS_CANONICAL_INTEGRATION
using LibreWinForms.Platform;
#endif

using SD = System.Drawing;
using SDI = System.Drawing.Imaging;
using SWF = System.Windows.Forms;
using SWI = System.Windows.Input;

namespace System.Windows.Forms.Integration
{
    public partial class WindowsFormsHost
    {
        private HwndSource _portableChildSource;
        private PortableWinFormsVisualHost _portableVisualHost;

        internal bool IsPortableChildHosted => _portableChildSource != null;

        internal static void EnsurePortableWinFormsPlatformRegistered()
        {
#if LIBREWINFORMS_CANONICAL_INTEGRATION
            WpfEmbeddedLibrePlatform.EnsureRegisteredIfPortable(Dispatcher.CurrentDispatcher);
#endif
        }

        private bool TryBuildPortableChildWindow(HandleRef hwndParent, out HandleRef portableHandle)
        {
            HwndSource parentSource = HwndSource.CriticalFromHwnd(hwndParent.Handle);
            if (parentSource == null || !parentSource.IsPortable)
            {
                portableHandle = default;
                return false;
            }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
            WpfEmbeddedLibrePlatform.EnsureRegistered(Dispatcher);
#endif

            if (!HostContainerInternal.IsHandleCreated)
            {
                HostContainerInternal.CreateControl();
            }

            DisposePortableChildWindow();

            _portableVisualHost = new PortableWinFormsVisualHost(this);
            _portableVisualHost.AttachControlTree(HostContainerInternal);

            double dipWidth = double.IsFinite(ActualWidth) && ActualWidth > 0 ? ActualWidth : 0;
            double dipHeight = double.IsFinite(ActualHeight) && ActualHeight > 0 ? ActualHeight : 0;
            int initialWidth = Math.Max(1, (int)Math.Round(dipWidth > 0 ? dipWidth : 1));
            int initialHeight = Math.Max(1, (int)Math.Round(dipHeight > 0 ? dipHeight : 1));

            _portableChildSource = new HwndSource(new HwndSourceParameters("WindowsFormsHost")
            {
                ParentWindow = hwndParent.Handle,
                WindowStyle = 0x40000000, // WS_CHILD
                Width = initialWidth,
                Height = initialHeight,
            })
            {
                RootVisual = _portableVisualHost,
            };

            if (dipWidth > 0 && dipHeight > 0)
            {
                DpiScale dpi = GetDpi();
                SD.Size controlSize = new(
                    Math.Max(1, (int)Math.Round(dipWidth * dpi.DpiScaleX)),
                    Math.Max(1, (int)Math.Round(dipHeight * dpi.DpiScaleY)));
                ArrangePortableVisualHost(new Size(dipWidth, dipHeight), controlSize);
            }

            portableHandle = new HandleRef(_portableChildSource, _portableChildSource.Handle);
            return true;
        }

        private void DisposePortableChildWindow()
        {
            PortableWinFormsVisualHost visualHost = _portableVisualHost;
            _portableVisualHost = null;
            visualHost?.Dispose();

            HwndSource childSource = _portableChildSource;
            _portableChildSource = null;
            if (childSource != null)
            {
                childSource.RootVisual = null;
                childSource.Dispose();
            }
        }

        private void MeasurePortableVisualHost(Size size)
        {
            _portableVisualHost?.Measure(size);
        }

        private void ArrangePortableVisualHost(Size finalSize, SD.Size targetControlSize)
        {
            if (_portableVisualHost == null)
            {
                return;
            }

            if (HostContainerInternal != null && targetControlSize.Width > 0 && targetControlSize.Height > 0)
            {
                if (HostContainerInternal.Size != targetControlSize)
                {
                    HostContainerInternal.Size = targetControlSize;
                }
            }

            _portableVisualHost.Arrange(new Rect(new Point(0, 0), finalSize));
            _portableVisualHost.RequestRepaint();
        }

        private void NotifyPortableChildChanged(SWF.Control oldChild, SWF.Control newChild)
        {
            _portableVisualHost?.OnChildChanged(oldChild, newChild);
        }

        private sealed class PortableWinFormsVisualHost : FrameworkElement, IDisposable
        {
            private readonly WindowsFormsHost _owner;
            private readonly HashSet<SWF.Control> _subscribedControls = new();
            private SD.Bitmap _renderBitmap;
            private WriteableBitmap _wpfBitmap;
#if LIBREWINFORMS_CANONICAL_INTEGRATION
            private ILibreVectorRecordingSession _vectorSession;
            private WpfVectorDrawSink _vectorSink;
#endif
            private int _repaintQueued;
            private bool _disposed;

            public PortableWinFormsVisualHost(WindowsFormsHost owner)
            {
                _owner = owner;
                Focusable = true;
                FocusVisualStyle = null;
                ClipToBounds = true;
            }

            public void AttachControlTree(SWF.Control root)
            {
                if (_disposed || root == null)
                {
                    return;
                }

                SubscribeRecursive(root);
                RequestRepaint();
            }

            public void OnChildChanged(SWF.Control oldChild, SWF.Control newChild)
            {
                if (_disposed)
                {
                    return;
                }

                if (oldChild != null)
                {
                    UnsubscribeRecursive(oldChild);
                }

                if (newChild != null)
                {
                    if (!newChild.IsHandleCreated && _owner.HostContainerInternal?.IsHandleCreated == true)
                    {
                        newChild.CreateControl();
                    }

                    SubscribeRecursive(newChild);
                }

                RequestRepaint();
            }

            public void RequestRepaint()
            {
                if (_disposed)
                {
                    return;
                }

                if (Interlocked.Exchange(ref _repaintQueued, 1) != 0)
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

            protected override Size MeasureOverride(Size availableSize)
            {
                double width = double.IsInfinity(availableSize.Width) ? 0 : Math.Max(0, availableSize.Width);
                double height = double.IsInfinity(availableSize.Height) ? 0 : Math.Max(0, availableSize.Height);
                return new Size(width, height);
            }

            protected override Size ArrangeOverride(Size finalSize)
            {
                return finalSize;
            }

            protected override void OnRender(DrawingContext drawingContext)
            {
                base.OnRender(drawingContext);

                if (_disposed)
                {
                    return;
                }

                double widthDip = ActualWidth;
                double heightDip = ActualHeight;
                if (!double.IsFinite(widthDip) || !double.IsFinite(heightDip) || widthDip <= 0 || heightDip <= 0)
                {
                    return;
                }

                Brush background = _owner.Background;
                if (background != null)
                {
                    drawingContext.DrawRectangle(background, null, new Rect(0, 0, widthDip, heightDip));
                }

                SWF.Control child = _owner.Child;
                if (child == null || child.IsDisposed || !child.Visible)
                {
                    return;
                }

                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                double dpiX = double.IsFinite(dpi.DpiScaleX) && dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                double dpiY = double.IsFinite(dpi.DpiScaleY) && dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

                int pixelWidth = Math.Max(1, child.Width > 0 ? child.Width : (int)Math.Round(widthDip * dpiX));
                int pixelHeight = Math.Max(1, child.Height > 0 ? child.Height : (int)Math.Round(heightDip * dpiY));
                if (pixelWidth <= 0 || pixelHeight <= 0)
                {
                    return;
                }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
                if (TryRenderVector(drawingContext, child, widthDip, heightDip, pixelWidth, pixelHeight, dpiX, dpiY))
                {
                    return;
                }
#endif

                EnsureSurfaces(pixelWidth, pixelHeight, dpiX, dpiY);
                if (_renderBitmap == null || _wpfBitmap == null)
                {
                    return;
                }

                try
                {
                    using (SD.Graphics g = SD.Graphics.FromImage(_renderBitmap))
                    {
                        g.Clear(child.BackColor.A == 0 ? SD.SystemColors.Control : child.BackColor);
                    }

                    if (!child.IsHandleCreated)
                    {
                        child.CreateControl();
                    }

                    child.DrawToBitmap(_renderBitmap, new SD.Rectangle(0, 0, pixelWidth, pixelHeight));

                    SDI.BitmapData data = _renderBitmap.LockBits(
                        new SD.Rectangle(0, 0, pixelWidth, pixelHeight),
                        SDI.ImageLockMode.ReadOnly,
                        SDI.PixelFormat.Format32bppArgb);
                    try
                    {
                        int stride = Math.Abs(data.Stride);
                        int bufferSize = stride * pixelHeight;
                        if (data.Scan0 != IntPtr.Zero && bufferSize > 0)
                        {
                            _wpfBitmap.WritePixels(
                                new Int32Rect(0, 0, pixelWidth, pixelHeight),
                                data.Scan0,
                                bufferSize,
                                stride);
                        }
                    }
                    finally
                    {
                        _renderBitmap.UnlockBits(data);
                    }

                    drawingContext.DrawImage(_wpfBitmap, new Rect(0, 0, widthDip, heightDip));
                }
                catch
                {
                    // Avoid terminating WPF render passes on transient WinForms layout/paint states.
                }
            }

            protected override void OnMouseDown(SWI.MouseButtonEventArgs e)
            {
                base.OnMouseDown(e);
                if (_disposed)
                {
                    return;
                }

                Focus();
                CaptureMouse();
                SWF.Control child = _owner.Child;
                if (child != null && !child.IsDisposed)
                {
                    child.Focus();
                }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
                DispatchPointerEvent(
                    LibreInputEventKind.PointerDown,
                    e.GetPosition(this),
                    default,
                    WpfEmbeddedLibrePlatform.MapMouseButton(e.ChangedButton));
#endif
                RequestRepaint();
            }

            protected override void OnMouseUp(SWI.MouseButtonEventArgs e)
            {
                base.OnMouseUp(e);
                if (_disposed)
                {
                    return;
                }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
                DispatchPointerEvent(
                    LibreInputEventKind.PointerUp,
                    e.GetPosition(this),
                    default,
                    WpfEmbeddedLibrePlatform.MapMouseButton(e.ChangedButton));
#endif
                if (IsMouseCaptured
                    && e.LeftButton == MouseButtonState.Released
                    && e.RightButton == MouseButtonState.Released
                    && e.MiddleButton == MouseButtonState.Released)
                {
                    ReleaseMouseCapture();
                }

                RequestRepaint();
            }

            protected override void OnMouseMove(SWI.MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (_disposed)
                {
                    return;
                }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
                DispatchPointerEvent(
                    LibreInputEventKind.PointerMove,
                    e.GetPosition(this),
                    default,
                    LibrePointerButton.None);
#endif
                if (IsMouseCaptured)
                {
                    RequestRepaint();
                }
            }

            protected override void OnMouseLeave(SWI.MouseEventArgs e)
            {
                base.OnMouseLeave(e);
                if (_disposed)
                {
                    return;
                }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
                DispatchPointerEvent(
                    LibreInputEventKind.PointerLeave,
                    e.GetPosition(this),
                    default,
                    LibrePointerButton.None);
#endif
            }

            protected override void OnMouseWheel(SWI.MouseWheelEventArgs e)
            {
                base.OnMouseWheel(e);
                if (_disposed)
                {
                    return;
                }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
                DispatchPointerEvent(
                    LibreInputEventKind.PointerWheel,
                    e.GetPosition(this),
                    new LibrePoint(0, e.Delta),
                    LibrePointerButton.None);
#endif
                RequestRepaint();
            }

            protected override void OnKeyDown(SWI.KeyEventArgs e)
            {
                base.OnKeyDown(e);
                if (_disposed)
                {
                    return;
                }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
                Key resolved = e.Key == Key.System ? e.SystemKey : e.Key;
                DispatchControlInput(new LibreInputEvent(
                    LibreInputEventKind.KeyDown,
                    Stopwatch.GetTimestamp(),
                    WpfEmbeddedLibrePlatform.GetCurrentModifiers(),
                    WpfEmbeddedLibrePlatform.MapKey(resolved),
                    null,
                    default,
                    default,
                    LibrePointerButton.None));
#endif
                RequestRepaint();
            }

            protected override void OnKeyUp(SWI.KeyEventArgs e)
            {
                base.OnKeyUp(e);
                if (_disposed)
                {
                    return;
                }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
                Key resolved = e.Key == Key.System ? e.SystemKey : e.Key;
                DispatchControlInput(new LibreInputEvent(
                    LibreInputEventKind.KeyUp,
                    Stopwatch.GetTimestamp(),
                    WpfEmbeddedLibrePlatform.GetCurrentModifiers(),
                    WpfEmbeddedLibrePlatform.MapKey(resolved),
                    null,
                    default,
                    default,
                    LibrePointerButton.None));
#endif
                RequestRepaint();
            }

            protected override void OnTextInput(TextCompositionEventArgs e)
            {
                base.OnTextInput(e);
                if (_disposed || string.IsNullOrEmpty(e.Text))
                {
                    return;
                }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
                DispatchControlInput(new LibreInputEvent(
                    LibreInputEventKind.TextInput,
                    Stopwatch.GetTimestamp(),
                    WpfEmbeddedLibrePlatform.GetCurrentModifiers(),
                    LibreKey.Unknown,
                    e.Text,
                    default,
                    default,
                    LibrePointerButton.None));
#endif
                RequestRepaint();
            }

            protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
            {
                base.OnGotKeyboardFocus(e);
                if (_disposed)
                {
                    return;
                }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
                DispatchControlInput(new LibreInputEvent(
                    LibreInputEventKind.FocusGained,
                    Stopwatch.GetTimestamp(),
                    WpfEmbeddedLibrePlatform.GetCurrentModifiers(),
                    LibreKey.Unknown,
                    null,
                    default,
                    default,
                    LibrePointerButton.None));
#endif
                RequestRepaint();
            }

            protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
            {
                base.OnLostKeyboardFocus(e);
                if (_disposed)
                {
                    return;
                }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
                DispatchControlInput(new LibreInputEvent(
                    LibreInputEventKind.FocusLost,
                    Stopwatch.GetTimestamp(),
                    WpfEmbeddedLibrePlatform.GetCurrentModifiers(),
                    LibreKey.Unknown,
                    null,
                    default,
                    default,
                    LibrePointerButton.None));
#endif
                RequestRepaint();
            }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
            private void DispatchPointerEvent(
                LibreInputEventKind kind,
                Point dipPoint,
                LibrePoint delta,
                LibrePointerButton button)
            {
                SWF.Control container = _owner.HostContainerInternal;
                if (container == null || container.IsDisposed)
                {
                    return;
                }

                double widthDip = ActualWidth;
                double heightDip = ActualHeight;
                int targetX;
                int targetY;
                if (double.IsFinite(widthDip) && widthDip > 0 && double.IsFinite(heightDip) && heightDip > 0
                    && container.Width > 0 && container.Height > 0)
                {
                    targetX = (int)Math.Round(dipPoint.X * container.Width / widthDip);
                    targetY = (int)Math.Round(dipPoint.Y * container.Height / heightDip);
                }
                else
                {
                    DpiScale dpi = VisualTreeHelper.GetDpi(this);
                    double dpiX = double.IsFinite(dpi.DpiScaleX) && dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                    double dpiY = double.IsFinite(dpi.DpiScaleY) && dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
                    targetX = (int)Math.Round(dipPoint.X * dpiX);
                    targetY = (int)Math.Round(dipPoint.Y * dpiY);
                }

                LibreInputEvent ev = new(
                    kind,
                    Stopwatch.GetTimestamp(),
                    WpfEmbeddedLibrePlatform.GetCurrentModifiers(),
                    LibreKey.Unknown,
                    null,
                    new LibrePoint(targetX, targetY),
                    delta,
                    button);
                DispatchControlInput(in ev);
            }

            private void DispatchControlInput(in LibreInputEvent inputEvent)
            {
                SWF.Control container = _owner.HostContainerInternal;
                if (container == null || container.IsDisposed || !container.IsHandleCreated)
                {
                    return;
                }

                try
                {
                    LibrePortableInputHost.TryDispatchControlInput(container.Handle, in inputEvent);
                }
                catch
                {
                    // Avoid crashing WPF input routing on transient WinForms designer control state.
                }
            }
#endif

            private void EnsureSurfaces(int pixelWidth, int pixelHeight, double dpiX, double dpiY)
            {
                if (_renderBitmap == null || _renderBitmap.Width != pixelWidth || _renderBitmap.Height != pixelHeight)
                {
                    _renderBitmap?.Dispose();
                    _renderBitmap = new SD.Bitmap(pixelWidth, pixelHeight, SDI.PixelFormat.Format32bppArgb);
                }

                if (_wpfBitmap == null || _wpfBitmap.PixelWidth != pixelWidth || _wpfBitmap.PixelHeight != pixelHeight)
                {
                    _wpfBitmap = new WriteableBitmap(
                        pixelWidth,
                        pixelHeight,
                        96.0 * dpiX,
                        96.0 * dpiY,
                        PixelFormats.Bgra32,
                        null);
                }
            }

#if LIBREWINFORMS_CANONICAL_INTEGRATION
            private bool TryRenderVector(
                DrawingContext drawingContext,
                SWF.Control child,
                double widthDip,
                double heightDip,
                int pixelWidth,
                int pixelHeight,
                double dpiX,
                double dpiY)
            {
                if (!LibreVectorGraphicsBridge.IsSupported)
                {
                    return false;
                }

                try
                {
                    if (!child.IsHandleCreated)
                    {
                        child.CreateControl();
                    }

                    if (!child.IsHandleCreated)
                    {
                        return false;
                    }

                    float targetDpiX = (float)(96.0 * dpiX);
                    float targetDpiY = (float)(96.0 * dpiY);
                    if (_vectorSession == null)
                    {
                        _vectorSession = LibreVectorGraphicsBridge.TryCreateSession(pixelWidth, pixelHeight, targetDpiX, targetDpiY);
                        if (_vectorSession == null)
                        {
                            return false;
                        }
                    }
                    else
                    {
                        _vectorSession.Reset(pixelWidth, pixelHeight, targetDpiX, targetDpiY);
                    }

                    SD.Color backColor = child.BackColor.A == 0 ? SD.SystemColors.Control : child.BackColor;
                    _vectorSession.Graphics.Clear(backColor);

                    if (!LibrePortablePaintHost.TryPaintControl(child.Handle, _vectorSession.Graphics, new SD.Rectangle(0, 0, pixelWidth, pixelHeight)))
                    {
                        return false;
                    }

                    _vectorSink ??= new WpfVectorDrawSink();

                    double scaleX = widthDip / pixelWidth;
                    double scaleY = heightDip / pixelHeight;
                    bool pushedClip = false;
                    bool pushedScale = false;
                    try
                    {
                        RectangleGeometry clip = new(new Rect(0, 0, widthDip, heightDip));
                        clip.Freeze();
                        drawingContext.PushClip(clip);
                        pushedClip = true;

                        if (Math.Abs(scaleX - 1.0) > 1e-3 || Math.Abs(scaleY - 1.0) > 1e-3)
                        {
                            ScaleTransform scale = new(scaleX, scaleY);
                            scale.Freeze();
                            drawingContext.PushTransform(scale);
                            pushedScale = true;
                        }

                        _vectorSink.Begin(drawingContext, dpiX);
                        try
                        {
                            return _vectorSession.ReplayTo(_vectorSink);
                        }
                        finally
                        {
                            _vectorSink.End();
                        }
                    }
                    finally
                    {
                        if (pushedScale)
                        {
                            drawingContext.Pop();
                        }

                        if (pushedClip)
                        {
                            drawingContext.Pop();
                        }
                    }
                }
                catch
                {
                    return false;
                }
            }
#endif

            private void SubscribeRecursive(SWF.Control control)
            {
                if (control == null || control.IsDisposed || !_subscribedControls.Add(control))
                {
                    return;
                }

                control.Invalidated += OnControlInvalidated;
                control.ControlAdded += OnControlAdded;
                control.ControlRemoved += OnControlRemoved;
                control.TextChanged += OnControlVisualStateChanged;
                control.SizeChanged += OnControlVisualStateChanged;
                control.VisibleChanged += OnControlVisualStateChanged;
                control.Layout += OnControlLayout;

                foreach (SWF.Control child in control.Controls)
                {
                    SubscribeRecursive(child);
                }
            }

            private void UnsubscribeRecursive(SWF.Control control)
            {
                if (control == null || !_subscribedControls.Remove(control))
                {
                    return;
                }

                control.Invalidated -= OnControlInvalidated;
                control.ControlAdded -= OnControlAdded;
                control.ControlRemoved -= OnControlRemoved;
                control.TextChanged -= OnControlVisualStateChanged;
                control.SizeChanged -= OnControlVisualStateChanged;
                control.VisibleChanged -= OnControlVisualStateChanged;
                control.Layout -= OnControlLayout;

                foreach (SWF.Control child in control.Controls)
                {
                    UnsubscribeRecursive(child);
                }
            }

            private void OnControlInvalidated(object sender, SWF.InvalidateEventArgs e) => RequestRepaint();

            private void OnControlVisualStateChanged(object sender, EventArgs e) => RequestRepaint();

            private void OnControlLayout(object sender, SWF.LayoutEventArgs e) => RequestRepaint();

            private void OnControlAdded(object sender, SWF.ControlEventArgs e)
            {
                if (e.Control != null)
                {
                    SubscribeRecursive(e.Control);
                }

                RequestRepaint();
            }

            private void OnControlRemoved(object sender, SWF.ControlEventArgs e)
            {
                if (e.Control != null)
                {
                    UnsubscribeRecursive(e.Control);
                }

                RequestRepaint();
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                SWF.Control[] controls = new SWF.Control[_subscribedControls.Count];
                _subscribedControls.CopyTo(controls);
                for (int i = 0; i < controls.Length; i++)
                {
                    UnsubscribeRecursive(controls[i]);
                }

                _subscribedControls.Clear();
#if LIBREWINFORMS_CANONICAL_INTEGRATION
                _vectorSession?.Dispose();
                _vectorSession = null;
                _vectorSink = null;
#endif
                _renderBitmap?.Dispose();
                _renderBitmap = null;
                _wpfBitmap = null;
            }
        }
    }
}
