using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using ProGPU.Backend;
using ProGPU.Backend.Native;
using ProGPU.DirectX;
using Silk.NET.Core;
using Silk.NET.Core.Contexts;
using Silk.NET.Maths;
using Silk.NET.WebGPU;
using Silk.NET.Windowing;
using System.Windows.Media.ProGPU.Composition;
using System.Windows.Media.ProGPU.Composition.Mil;
using System.Windows.Media.ProGPU.Platform;
using ProGPU.Wpf.Interop;
using MediaDrawingContext = System.Windows.Media.DrawingContext;
using ProGpuPathGeometry = global::ProGPU.Vector.PathGeometry;
using ProGpuPrimitivePathGeometry = global::ProGPU.Vector.PrimitivePathGeometry;
using ProGpuRect = global::ProGPU.Scene.Rect;
using ProGpuRenderTargetViewport = global::ProGPU.Scene.RenderTargetViewport;
using SilkWindowBorder = Silk.NET.Windowing.WindowBorder;
using SilkWindowState = Silk.NET.Windowing.WindowState;

namespace System.Windows.Media.ProGPU;

public unsafe sealed class ProGpuWpfWindowHost : IDisposable
{
    private const string TraceRenderSurfaceEnvironmentVariable = "PROGPU_WPF_TRACE_RENDER_SURFACE";
    private const string TraceInputEnvironmentVariable = "PROGPU_WPF_TRACE_INPUT";
    private const string TraceNativeLoopEnvironmentVariable = "PROGPU_WPF_TRACE_NATIVE_LOOP";
    private const int HitTestOwnerBufferCapacity = 64;
    // A 256-square _NET_WM_ICON plus its CARDINAL header exceeds the legacy
    // X11 core request payload. Keep the portable native icon below that limit.
    private const int MaxWindowIconDimension = 128;
    private static readonly TimeSpan PortableNativeLoopActiveDelay = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan PortableNativeLoopIdleDelay = TimeSpan.FromMilliseconds(16);

    private static readonly bool s_traceRenderSurface = IsTraceEnabled(TraceRenderSurfaceEnvironmentVariable);
    private static readonly bool s_traceInput = IsTraceEnabled(TraceInputEnvironmentVariable);
    private static readonly bool s_traceNativeLoop = IsTraceEnabled(TraceNativeLoopEnvironmentVariable);
    private static readonly long s_nativeLoopTraceOrigin = Stopwatch.GetTimestamp();
    private static readonly object s_nativeActivationGate = new();
    private static readonly object s_deferredNativeWindowDisposalGate = new();
    private static readonly HashSet<ProGpuWpfWindowHost> s_deferredNativeWindowDisposals = new();
    private static WeakReference<ProGpuWpfWindowHost>? s_pendingNativeActivation;
    private static WeakReference<ProGpuWpfWindowHost>? s_requestedNativeActivation;

    private readonly ProGpuWpfWindowOptions _options;
    private readonly ProGpuWpfNativeHitTesting _nativeMilHitTests = new();
    private IWindow? _window;
    private ProGpuWpfResizeDiagnosticScope? _resizeDiagnostics;
    private int _nativeSizeAssignmentDepth;
    private ProGpuWpfCompositionTarget? _target;
    private NativeCompositor? _nativeMilCompositor;
    private WpfNativeMilCompilationSession? _nativeMilSession;
    private WpfBitmapCacheRasterPolicySource? _nativeCacheRasterPolicySource;
    private readonly object _nativeMilPerformanceGate = new();
    private ProGpuWpfDiagnostics.NativePerformanceSnapshot _nativeMilPerformance;
    private ProGpuWpfDiagnostics.NativePerformanceSnapshot _pendingNativeMilPerformance;
    private volatile bool _enableNativeMemoryDiagnostics;
    private object? _nativeMilCompiledRootVisual;
    private uint _nativeMilCompiledPixelWidth;
    private uint _nativeMilCompiledPixelHeight;
    private ulong _nativeMilGeneration;
    private ulong _nativeMilRequestSerial;
    private IProGpuTextureLease[] _nativeMilExternalImageLeases = [];
    private ProGpuDirectXDevice? _directXDevice;
    private IDisposable? _inputSubscription;
    private IDisposable? _unpublishedInputSubscription;
    private bool _isAttachingInput, _isRetiringUnpublishedInput;
    private IWpfInputService? _attachedInputService;
    private Silk.NET.Input.IInputContext? _ownedPopupInputContext;
    private IDisposable? _dragDropSubscription;
    private IWpfDragDropService? _attachedDragDropService;
    private IDisposable? _windowEventSubscription;
    private IWpfWindowEventService? _attachedWindowEventService;
    private IDisposable? _nativeDpiSubscription;
    private IWpfDispatcherService? _attachedDispatcherService;
    private IWpfPlatformServices _platformServices = CrossPlatformWpfPlatformServices.Instance;
    private IWpfRenderScheduler _wpfRenderScheduler;
    private WpfPortablePresentationSourceBridge? _portablePresentationSourceBridge;
    private readonly List<WpfPortablePopupBridge> _portablePopupBridges = new();
    private readonly List<WpfNativeMilVisualOverlay> _nativeMilPopupScratch = new();
    private ulong _nativeMilPopupVersion;
    private ulong _nativeMilCompiledPopupVersion;
    private readonly WpfPortablePopupService? _portablePopupService;
    private IDisposable? _portablePopupServiceRegistration;
    private object? _wpfRootVisual;
    private double _portablePresentationSourceDpiScaleX = double.NaN;
    private double _portablePresentationSourceDpiScaleY = double.NaN;
    private int _portablePresentationSourceClientWidth = -1;
    private int _portablePresentationSourceClientHeight = -1;
    private int _portablePresentationSourceClientOriginX;
    private int _portablePresentationSourceClientOriginY;
    private bool _hasPortablePresentationSourceClientOrigin;
    // GLFW's event poll is process-global: whichever host instance happens to call
    // window.DoEvents() dispatches pending native callbacks for every native window, not just its
    // own (e.g. a mouse-up on a modal dialog can be delivered while the *main* window's host is the
    // one pumping). A callback can synchronously Close()/Dispose() a *different* host than the one
    // currently inside window.DoEvents()/DoUpdate()/DoRender(), so the existing _isNativeLoopRunning/
    // _isRendering/etc. instance flags below don't see it and Dispose() would call Silk.NET's
    // Reset() reentrantly - which Silk.NET explicitly forbids while any window's render loop is
    // active, crashing the process. This process-wide counter closes that gap.
    private static int s_activeNativeEventDispatchDepth;
    private bool _isDisposed;
    private bool _isNativeLoopRunning;
    private bool _usesExternalNativeLoopPump;
    private bool _isLoadingCompositionTarget;
    private bool _usesSharedRenderDevice;
    private bool _hasPendingDeviceRecovery;
    private Vector4 _deviceRecoveryClearColor;
    private long _renderDeviceRecoveryCount;
    private bool _disposeNativeWindowWhenLoopExits;
    private int _nativeWindowThreadId;
    private WpfNativeWindowRetirement? _nativeWindowRetirement;
    private bool _hostDisposalServicesReleased;
    private bool _hostDisposalResourcesReleased;
    private bool _isDisposingHostServices;
    private bool _isDisposingHostResources;
    private bool _isAttemptingNativeWindowRetirement;
    private ProGpuWpfCompositionTarget? _acceptedCloseTarget;
    private bool _isRetiringAcceptedCloseTarget;
    [ThreadStatic]
    private static bool s_isDrainingNativeWindowDisposals;
    private bool _hasPresentedFrame;
    private long _presentedFrameCount;
    private int _pendingRenderRequestIsWakeOnly;
    private bool _ownsRenderScheduler;
    private bool _isRendering;
    private bool _isRenderingLiveResize;
    private bool _frameUseRetainedTarget;
    private bool _frameUseRetainedDamageRects;
    private bool _isInNativeWindowCloseCallback;
    private bool _isForwardingPlatformInput;
    private bool _isProcessingRenderSchedulerWakeup;
    private bool _isProcessingDispatcherWorkWakeup;
    private bool _forceFullWpfReplay;
    private bool _isHostVisible;
    private bool _nativeHidePending;
    private IWindow? _pendingNativeCloseWindow;
    private bool _nativeCloseReleasePending;
    private IWindow? _nativeSessionReleaseWindow;
    private int _nativeSessionReleaseCount;
    private List<(Action Complete, Action? Acknowledge)>? _nativeSessionReleaseCallbacks;
    private ExceptionDispatchInfo? _nativeSessionReleaseFailure;
    private bool _isBeginningNativeDialog;
    private bool _ownsNativeDialog;
    private Action? _beginDeferredNativeSessionRelease;
    private NativeWindowModalSession? _nativeDialogSession;
    private bool _hasNativeWindowCloseStarted;
    private bool _dpiWindowHintsConfigured;
    private bool _hasPendingNativeDpiChange;
    private double _nativeWindowContentScaleX = double.NaN;
    private double _nativeWindowContentScaleY = double.NaN;
    private ProGpuWpfWindowState _windowState;
    private string _windowTitle;
    private int _clientWidth;
    private int _clientHeight;
    private int _requestedLogicalClientWidth = -1;
    private int _requestedLogicalClientHeight = -1;
    private int _declaredLogicalClientWidth = -1;
    private int _declaredLogicalClientHeight = -1;
    private int? _windowLeft;
    private int? _windowTop;
    private bool _windowTopmost;
    private ProGpuWpfWindowBorder _windowBorder;
    private bool _canMinimize;
    private bool? _closeButtonEnabled;
    private bool _canMaximize;
    private byte[]? _windowIconPixels;
    private int _windowIconWidth;
    private int _windowIconHeight;
    private SilkWindowController? _windowController;
    private WpfWin32TaskbarPolicy? _win32TaskbarPolicy;
    private ProGpuWpfWindowHost? _nativeSourceOwner;
    internal NativeWindowHandle NativeCaretWindow =>
        !_isDisposed && !_hasNativeWindowCloseStarted && _window?.IsInitialized == true
            ? _windowController?.Handle ?? NativeWindowHandle.Empty : NativeWindowHandle.Empty;
    private object? _modalInputOwner;
    private IDisposable? _modalInputRegistration;
    private OwnedPopupInputGate? _ownedPopupInputGate;
    private bool _isRegisteringOwnedPopupInputGate;
    private NativeWindowModalHint? _nativeDialogHint;
    private bool _nativeInputAllowed = true;
    private PortableWindowRegion? _windowRegion;

    internal readonly record struct RenderSurfaceGeometry(
        uint LogicalWidth,
        uint LogicalHeight,
        uint PixelWidth,
        uint PixelHeight,
        double DpiScaleX,
        double DpiScaleY,
        double DpiScale,
        uint ViewportX = 0,
        uint ViewportY = 0,
        uint ViewportWidth = 0,
        uint ViewportHeight = 0);

    public ProGpuWpfWindowHost(ProGpuWpfWindowOptions? options = null)
    {
        _options = options ?? new ProGpuWpfWindowOptions();
        RendererMode = _options.RendererMode;
        if (RendererMode is not ProGpuWpfRendererMode.ManagedPortable and not ProGpuWpfRendererMode.NativeMilWgpu)
            throw new ArgumentException("The WPF renderer mode is unsupported.", nameof(options));
        NativeMilHitTestingEnabled = _options.EnableNativeMilHitTesting;
        if (NativeMilHitTestingEnabled && RendererMode != ProGpuWpfRendererMode.NativeMilWgpu)
            throw new ArgumentException("Native MIL hit testing requires the native MIL renderer.", nameof(options));
        if (RendererMode == ProGpuWpfRendererMode.NativeMilWgpu)
            ProGpuWpfNativeMediaServices.Initialize();
        else
        {
            WpfPortableGeometryOperations.EnsureRegistered();
            WpfPortableDocumentFlow.EnsureRegistered();
            WpfPortableTextFormatting.EnsureRegistered();
        }
        _isHostVisible = _options.IsVisible;
        _windowState = _options.WindowState;
        _windowTitle = _options.Title;
        _clientWidth = Math.Max(1, _options.Width);
        _clientHeight = Math.Max(1, _options.Height);
        _requestedLogicalClientWidth = _clientWidth;
        _requestedLogicalClientHeight = _clientHeight;
        _declaredLogicalClientWidth = _clientWidth;
        _declaredLogicalClientHeight = _clientHeight;
        _windowLeft = _options.Left;
        _windowTop = _options.Top;
        _windowTopmost = _options.Topmost;
        _windowBorder = _options.WindowBorder;
        _canMinimize = _options.CanMinimize;
        _canMaximize = _options.CanMaximize;
        _wpfRenderScheduler = CreateDefaultRenderScheduler(_platformServices, out _ownsRenderScheduler);
        AttachDispatcherService(_platformServices.Dispatcher);
        AttachRenderScheduler(_wpfRenderScheduler);
        // Host ownership, not the OS, selects portable popup services. Native
        // popup child hosts opt out so creation stays with the owning root host.
        if (_options.EnablePortablePopupService)
        {
            _portablePopupService = new WpfPortablePopupService(this);
            _portablePopupServiceRegistration = PortableWpfServiceRegistry.RegisterPopupService(_portablePopupService);
        }
    }

    public event EventHandler<ProGpuWpfFrameEventArgs>? Render;

    internal event EventHandler? RenderWakeupRequested;

    internal event EventHandler? UpdateTick;

    internal event EventHandler? NativeShowCompleted;

    public event EventHandler<WpfInputEventArgs>? InputReceived;

    public event EventHandler<WpfDragDropEventArgs>? DragDropReceived;

    public event EventHandler<WpfWindowEventArgs>? WindowEventReceived;

    public event EventHandler<ProGpuWpfWindowClosingEventArgs>? Closing;

    /// <summary>
    /// Raised on the host thread after a lost device's target has been rebuilt,
    /// before its first frame. Recreate application-owned device resources using
    /// <see cref="CompositionTarget"/>; old-device texture leases cannot be reused.
    /// </summary>
    public event EventHandler? RenderDeviceRecreated;

    public long RenderDeviceRecoveryCount => Interlocked.Read(ref _renderDeviceRecoveryCount);

    public IWindow? SilkWindow => _window;

    public ProGpuWpfCompositionTarget? CompositionTarget => _target;

    /// <summary>
    /// Gets a value indicating whether this window renders through a WebGPU device that it
    /// borrowed from another window instead of a device it created itself.
    /// </summary>
    public bool UsesSharedRenderDevice => _target != null && _usesSharedRenderDevice;

    public ProGpuDirectXDevice? DirectXDevice
    {
        get
        {
            ThrowIfDisposed();
            if (_target == null)
            {
                return null;
            }

            if (_directXDevice is { Context: var context } && ReferenceEquals(context, _target.Context))
            {
                return _directXDevice;
            }

            _directXDevice?.Dispose();
            _directXDevice = ProGpuDirectXDevice.FromContext(
                _target.Context,
                new ProGpuDirectXDeviceOptions
                {
                    Label = "ProGPU WPF DirectX Device",
                    MinimumFeatureLevel = DxFeatureLevel.Direct3D9_3
                });
            return _directXDevice;
        }
    }

    public bool IsVisible => _isHostVisible || (_window?.IsVisible ?? false);

    public NativeWindowHandle NativeWindowHandle =>
        _windowController?.Handle ?? global::ProGPU.Backend.NativeWindowHandle.Empty;

    public bool IsEnabled => _windowController?.IsEnabled ?? true;

    internal bool TryGetDesktopWindowSnapshot(out ProGpuWpfDiagnostics.DesktopWindowSnapshot snapshot)
    {
        snapshot = default;
        if (_isDisposed || _hasNativeWindowCloseStarted || !PlatformServices.Dispatcher.CheckAccess()) return false;
        var window = _window;
        var controller = _windowController;
        var bridge = PortablePresentationSourceBridge;
        object? root = WpfRootVisual;
        if (window == null || controller == null || bridge == null || root == null || !window.IsInitialized) return false;
        var handle = controller.Handle;
        nint source = bridge.Handle;
        bool visible = IsVisible;
        bool enabled = controller.IsEnabled;
        long frames = PresentedFrameCount;
        bool hasGeometry = controller.TryGetGeometrySnapshot(out var geometry);
        bool currentVisible = IsVisible;
        bool currentEnabled = controller.IsEnabled;
        var currentHandle = controller.Handle;
        if (_isDisposed || _hasNativeWindowCloseStarted || !ReferenceEquals(window, _window) ||
            !ReferenceEquals(controller, _windowController) || !ReferenceEquals(bridge, PortablePresentationSourceBridge) ||
            !ReferenceEquals(root, WpfRootVisual) || source == 0 || source != bridge.Handle ||
            !handle.IsValid || handle != currentHandle || visible != currentVisible || enabled != currentEnabled ||
            (hasGeometry && geometry.Window != handle)) return false;
        snapshot = new(root, source, handle, visible, enabled, frames, RendererMode,
            NativeMilHitTestingEnabled, hasGeometry ? geometry : null);
        return true;
    }

    internal bool TryGetDesktopWindowSnapshots(out ProGpuWpfDiagnostics.DesktopWindowSnapshot[] snapshots)
    {
        snapshots = Array.Empty<ProGpuWpfDiagnostics.DesktopWindowSnapshot>();
        if (!TryGetDesktopWindowSnapshot(out var owner) || _portablePopupBridges.Count > 32) return false;
        var popups = _portablePopupBridges.ToArray();
        var values = new List<ProGpuWpfDiagnostics.DesktopWindowSnapshot> { owner };
        foreach (var popup in popups)
        {
            if (!popup.IsVisible) continue;
            if (!popup.TryGetDesktopWindowSnapshot(out var current)) return false;
            values.Add(current);
        }
        if (!TryGetDesktopWindowSnapshot(out var currentOwner) ||
            (owner with { PresentedFrameCount = currentOwner.PresentedFrameCount }) != currentOwner) return false;
        if (popups.Length != _portablePopupBridges.Count || _isDisposed || _hasNativeWindowCloseStarted) return false;
        for (int i = 0; i < popups.Length; ++i)
            if (!ReferenceEquals(popups[i], _portablePopupBridges[i])) return false;
        snapshots = values.ToArray();
        return true;
    }

    public ProGpuWpfWindowState WindowState => _windowState;

    public string Title => _window?.Title ?? _windowTitle;

    public int Width => _clientWidth;

    public int Height => _clientHeight;

    public int? Left => _window?.Position.X ?? _windowLeft;

    public int? Top => _window?.Position.Y ?? _windowTop;

    public bool Topmost => _window?.TopMost ?? _windowTopmost;

    public ProGpuWpfWindowBorder WindowBorder => _windowBorder;

    /// <summary>Requested minimize intent, not a native chrome observation.</summary>
    public bool CanMinimize => _canMinimize;

    /// <summary>Requested maximize intent, not a native chrome observation.</summary>
    public bool CanMaximize => _canMaximize;

    public PortableWindowRegion? WindowRegion => _windowRegion;

    public object? PortablePresentationSource => _portablePresentationSourceBridge?.Source;

    public WpfPortablePresentationSourceBridge? PortablePresentationSourceBridge => _portablePresentationSourceBridge;

    internal WpfCursor? LastPortableCursor { get; private set; }

    public IWpfPlatformServices PlatformServices
    {
        get => _platformServices;
        set
        {
            ArgumentNullException.ThrowIfNull(value);

            DetachDispatcherService();
            _platformServices = value;
            AttachDispatcherService(_platformServices.Dispatcher);
            if (_ownsRenderScheduler)
            {
                ReplaceRenderScheduler(
                    CreateDefaultRenderScheduler(_platformServices, out var ownsScheduler),
                    ownsScheduler);
            }
        }
    }

    public object? WpfRootVisual
    {
        get => _wpfRootVisual;
        set
        {
            if (ReferenceEquals(_wpfRootVisual, value))
            {
                return;
            }

            _wpfRootVisual = value;
            InvalidateWpfRootVisualForPresentationSourceGeometryChange();
            RequestRenderAndWakeNativeLoop();
        }
    }

    public IWpfMilResourceResolver? WpfResourceResolver { get; set; }

    public IWpfImageSourceAdapter? WpfImageSourceAdapter { get; set; } = new WpfBitmapSourceImageAdapter();

    public IWpfRenderScheduler WpfRenderScheduler
    {
        get => _wpfRenderScheduler;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            ReplaceRenderScheduler(value, ownsScheduler: false);
        }
    }

    public WpfVisualReplayResult LastVisualReplayResult { get; private set; }

    public WpfCompositionDrawingContextResult LastSourceDrawingResult { get; private set; }

    public WpfNativeMilSessionUpdate LastNativeMilSessionUpdate { get; private set; }

    public WpfNativeMilSessionFrame? LastNativeMilSessionFrame { get; private set; }

    // Published only after presentation succeeds. A newly compiled batch may
    // reuse integer handles while replacing every corresponding source object.
    internal NativeGpuHitTestOwnerSnapshot<object> NativeMilHitTestOwners { get; private set; }

    public NativeSceneUpdateMetrics LastNativeMilSceneUpdateMetrics { get; private set; }

    public NativeSceneFrameMetrics LastNativeMilFrameMetrics { get; private set; }

    /// <summary>
    /// Opts into one native resource inventory per successfully presented frame.
    /// Capture runs on the render owner thread and publishes with that frame's
    /// timings. Disabled by default; reads never query live handles themselves.
    /// </summary>
    public bool EnableNativeMemoryDiagnostics
    {
        get => _enableNativeMemoryDiagnostics;
        set => _enableNativeMemoryDiagnostics = value;
    }

    internal bool TryGetNativePerformanceSnapshot(
        out ProGpuWpfDiagnostics.NativePerformanceSnapshot snapshot)
    {
        lock (_nativeMilPerformanceGate)
        {
            snapshot = _nativeMilPerformance;
            return !_isDisposed && RendererMode == ProGpuWpfRendererMode.NativeMilWgpu &&
                snapshot.PresentedFrameCount != 0;
        }
    }

    internal bool TryPollNativePresentationCheckpoint(
        out ProGpuWpfDiagnostics.NativePresentationCheckpoint checkpoint)
    {
        checkpoint = default;
        if (_isDisposed || _hasNativeWindowCloseStarted || _isRendering ||
            _hasPendingDeviceRecovery || !PlatformServices.Dispatcher.CheckAccess() ||
            !TryGetNativePerformanceSnapshot(out var frame) ||
            frame.PresentedFrameCount != PresentedFrameCount ||
            frame.DeviceRecoveryCount != RenderDeviceRecoveryCount ||
            frame.SceneUpdate.SceneId != LastNativeMilSceneUpdateMetrics.SceneId ||
            frame.SceneUpdate.Generation != LastNativeMilSceneUpdateMetrics.Generation ||
            _nativeMilCompositor is not { } compositor)
            return false;

        // SurfacePresent submits presentation; it does not establish completed
        // GPU work. Poll the exact live engine without blocking the owner loop.
        var submission = compositor.GetLastSubmissionToken();
        if (!submission.IsValid || !compositor.IsSubmissionComplete(submission) ||
            _isDisposed || _hasNativeWindowCloseStarted || _hasPendingDeviceRecovery ||
            !ReferenceEquals(compositor, _nativeMilCompositor) ||
            frame.PresentedFrameCount != PresentedFrameCount ||
            frame.DeviceRecoveryCount != RenderDeviceRecoveryCount)
            return false;

        checkpoint = new ProGpuWpfDiagnostics.NativePresentationCheckpoint(frame, submission);
        return true;
    }

    internal bool TryPollNativeMemoryCheckpoint(
        out ProGpuWpfDiagnostics.NativeMemoryCheckpoint checkpoint)
    {
        checkpoint = default;
        if (_isRendering || _hasPendingDeviceRecovery ||
            !TryGetNativePerformanceSnapshot(out var frame) || frame.GpuMemory is null ||
            _nativeMilCompositor is not { } compositor)
            return false;

        // The native timeline enforces owner-thread/device identity. Only actual
        // completion may retire retained resources; inventory itself is read-only.
        var submission = compositor.GetLastSubmissionToken();
        if (!submission.IsValid || !compositor.IsSubmissionComplete(submission))
            return false;
        return ProGpuWpfDiagnostics.TryCreateNativeMemoryCheckpoint(
            frame, compositor.GetGpuMemorySnapshot(), RenderDeviceRecoveryCount, out checkpoint);
    }

    internal bool TryGetRenderActivitySnapshot(out ProGpuWpfRenderActivitySnapshot snapshot)
    {
        snapshot = default;
        if (_isDisposed || _hasNativeWindowCloseStarted || !PlatformServices.Dispatcher.CheckAccess())
            return false;

        snapshot = new(
            _isRendering,
            // A consumed request is no longer pending even while its frame is
            // being assembled. Keep IsRendering independent of this field.
            WpfRenderScheduler.HasPendingRenderRequest && Volatile.Read(ref _pendingRenderRequestIsWakeOnly) == 0,
            _hasPendingDeviceRecovery,
            _hasPendingNativeDpiChange,
            PresentedFrameCount,
            RenderDeviceRecoveryCount);
        return true;
    }

    internal void RecordNativePerformanceSnapshot(
        ProGpuWpfDiagnostics.NativePerformanceSnapshot snapshot)
    {
        lock (_nativeMilPerformanceGate)
        {
            _nativeMilPerformance = snapshot with
            {
                PresentedFrameCount = PresentedFrameCount,
                DeviceRecoveryCount = RenderDeviceRecoveryCount
            };
        }
    }

    public bool IsWpfRootVisualDirty => _target?.WpfInvalidationTracker.IsDirty ?? false;

    public bool EnableFrameCoalescing { get; set; } = true;

    public bool HasPresentedFrame => Volatile.Read(ref _hasPresentedFrame);

    public long PresentedFrameCount => Interlocked.Read(ref _presentedFrameCount);

    public ProGpuWpfFrameState LastPresentedFrameState { get; private set; }

    internal RenderSurfaceGeometry LastResolvedRenderSurfaceGeometry { get; private set; }

    internal double CurrentDpiScaleX => ResolveCurrentPortableDpiScale(
        LastResolvedRenderSurfaceGeometry.DpiScaleX,
        _portablePresentationSourceDpiScaleX);

    internal double CurrentDpiScaleY => ResolveCurrentPortableDpiScale(
        LastResolvedRenderSurfaceGeometry.DpiScaleY,
        _portablePresentationSourceDpiScaleY);

    /// <summary>
    /// Returns the live native non-client frame in desktop logical units.
    /// Null means the native window or its frame measurement is unavailable;
    /// a valid zero frame is retained for borderless windows.
    /// </summary>
    public PortableWindowFrameInsets? GetLogicalNativeFrameInsets()
    {
        if (_window?.IsInitialized != true ||
            _windowController == null ||
            _windowController.Handle == NativeWindowHandle.Empty)
        {
            return null;
        }

        NativeWindowFrameInsets native = _windowController.FrameInsets;
        // Win32 reports physical frame pixels. GLFW's Cocoa/X11 frame sizes
        // are already desktop-window coordinates, not framebuffer pixels.
        WpfDeviceScale scale = OperatingSystem.IsWindows()
            ? ResolveCurrentWindowContentScale()
            : new WpfDeviceScale(1, 1);
        var logical = new PortableWindowFrameInsets(
            native.Left / scale.X,
            native.Top / scale.Y,
            native.Right / scale.X,
            native.Bottom / scale.Y);
        return logical.IsValid ? logical : null;
    }

    public long SkippedFrameCount { get; private set; }

    public long RetainedWpfReplaySkipCount { get; private set; }

    public long RetainedWpfBranchReplayCount { get; private set; }

    internal bool ForceFullWpfReplayForNextFrame => _forceFullWpfReplay;

    internal long RenderSchedulerWakeupCount { get; private set; }

    internal long DispatcherWakeupCount { get; private set; }

    internal long NativeLoopWakeupCount { get; private set; }

    internal long NativeLoopOwnerActivationCount { get; private set; }

    internal long NativeLoopOwnerIterationCount { get; private set; }

    internal long NativeLoopOwnerDoEventsCallCount { get; private set; }

    internal long NativeRenderPumpCount { get; private set; }

    internal long SkippedNativeRenderPumpCount { get; private set; }

    internal bool HasGpuHitTestCache => !_isDisposed &&
        (RendererMode == ProGpuWpfRendererMode.NativeMilWgpu
            ? NativeMilHitTestingEnabled && NativeMilHitTestOwners.IsValid && NativeMilHitTestOwners.GetIndexInfo().HasIndex
            : _target?.LastGpuHitTestIndex != null);

    internal bool NativeMilHitTestingEnabled { get; }

    internal NativeGpuHitTestResult LastNativeMilHitTestSummary => _nativeMilHitTests.LastSummary;

    internal ProGpuWpfRendererMode RendererMode { get; }

    internal ulong NativeMilPopupVersion => _nativeMilPopupVersion;

    internal void InvalidateNativeMilPopups()
    {
        unchecked { _nativeMilPopupVersion++; }
    }

    internal void CaptureNativeMilPopupOverlays(List<WpfNativeMilVisualOverlay> destination)
    {
        destination.Clear();
        for (int i = 0; i < _portablePopupBridges.Count; i++)
            if (_portablePopupBridges[i].TryGetNativeMilOverlay(out var overlay))
                destination.Add(overlay);
    }

    internal bool HasVisibleNativePortablePopup
    {
        get
        {
            for (int i = 0; i < _portablePopupBridges.Count; i++)
            {
                if (_portablePopupBridges[i].IsVisibleNativeWindow)
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal void GetPortablePopupDiagnostics(
        out int openCount,
        out int visibleCount,
        out int nativeWindowCount,
        out int presentedNativeWindowCount,
        out int nativeWindowGpuHitTestCount,
        out int nativeWindowGpuHitTestOwnerCount)
    {
        openCount = _portablePopupBridges.Count;
        visibleCount = 0;
        nativeWindowCount = 0;
        presentedNativeWindowCount = 0;
        nativeWindowGpuHitTestCount = 0;
        nativeWindowGpuHitTestOwnerCount = 0;

        for (int i = 0; i < _portablePopupBridges.Count; i++)
        {
            var popup = _portablePopupBridges[i];
            if (!popup.IsVisible)
            {
                continue;
            }

            visibleCount++;
            if (!popup.IsVisibleNativeWindow)
            {
                continue;
            }

            nativeWindowCount++;
            if (popup.HasPresentedNativeFrame)
            {
                presentedNativeWindowCount++;
            }

            if (popup.HasNativeGpuHitTestCache)
            {
                nativeWindowGpuHitTestCount++;
            }

            nativeWindowGpuHitTestOwnerCount += popup.NativeGpuHitTestOwnerCount;
        }
    }

    internal bool TryHitTestNativePortablePopupOwners(
        double screenDeviceX,
        double screenDeviceY,
        Span<object?> owners,
        out int ownerCount)
    {
        ownerCount = 0;
        for (int i = _portablePopupBridges.Count - 1; i >= 0; i--)
        {
            if (_portablePopupBridges[i].TryHitTestNativeOwners(
                    screenDeviceX,
                    screenDeviceY,
                    owners,
                    out ownerCount))
            {
                return true;
            }
        }

        return false;
    }

    internal bool TryQueryNativePortablePopupHitTestBoundsOwners(
        double screenDeviceMinX,
        double screenDeviceMinY,
        double screenDeviceMaxX,
        double screenDeviceMaxY,
        Span<object?> owners,
        out int ownerCount)
    {
        ownerCount = 0;
        for (int i = _portablePopupBridges.Count - 1; i >= 0; i--)
        {
            if (_portablePopupBridges[i].TryQueryNativeHitTestBoundsOwners(
                    screenDeviceMinX,
                    screenDeviceMinY,
                    screenDeviceMaxX,
                    screenDeviceMaxY,
                    owners,
                    out ownerCount))
            {
                return true;
            }
        }

        return false;
    }

    internal bool TryQueryNativePortablePopupOwners(
        Span<object?> owners,
        out int ownerCount)
    {
        ownerCount = 0;
        for (int i = _portablePopupBridges.Count - 1; i >= 0; i--)
        {
            if (_portablePopupBridges[i].TryQueryAllNativeHitTestOwners(owners, out ownerCount) &&
                ownerCount > 0)
            {
                return true;
            }
        }

        return false;
    }

    internal bool TryRaiseTopmostNativePortablePopupInputForDiagnostics(WpfInputEventArgs input)
    {
        ArgumentNullException.ThrowIfNull(input);
        for (int i = _portablePopupBridges.Count - 1; i >= 0; i--)
        {
            if (_portablePopupBridges[i].TryRaiseNativeInputForDiagnostics(input))
            {
                return true;
            }
        }

        return false;
    }

    internal bool TryRaiseTopmostNativePortablePopupLocalInputForDiagnostics(WpfInputEventArgs input)
    {
        ArgumentNullException.ThrowIfNull(input);
        for (int i = _portablePopupBridges.Count - 1; i >= 0; i--)
        {
            if (_portablePopupBridges[i].TryRaiseNativeLocalInputForDiagnostics(input))
            {
                return true;
            }
        }

        return false;
    }

    public Action<MediaDrawingContext, ProGpuWpfFrameEventArgs>? Draw { get; set; }

    public Action<WpfCompositionDrawingContext, ProGpuWpfFrameEventArgs>? WpfDraw { get; set; }

    internal Func<ProGpuWpfDrawingFrame, IWpfImageSourceAdapter?, IDisposable?> RenderDataSinkProviderRegistrationFactory { get; set; } = RegisterDefaultRenderDataSinkProvider;

    internal Func<IWindow, Action, bool> NativeWindowSessionRelease { get; set; } = TryReleaseNativeWindowSession;
    internal Func<IWindow, bool> NativeWindowSessionRetains { get; set; } = IsNativeWindowRetainedByModalSession;
    internal Func<IWindow, bool>? NativeWindowSessionBeginOverride { get; set; }

    public void Run()
    {
        Run(_options.ShowActivated);
    }

    internal void Run(bool showActivated)
    {
        RunCore(showActivated, showWindow: true);
    }

    internal void RunHidden()
    {
        RunCore(showActivated: false, showWindow: false);
    }

    internal void RunExisting()
    {
        RunCore(showActivated: false, showWindow: false, preserveWindowVisibility: true);
    }

    internal void RunDialog(Func<bool> continueRunning)
    {
        ArgumentNullException.ThrowIfNull(continueRunning);
        if (_nativeDialogHint is { IsReleased: false })
            throw new InvalidOperationException("This native window already owns a dialog hint.");
        // ShowPortableDialog already showed the source. Do not show it again if
        // a synchronous activation/layout callback hid it before pumping starts.
        try { RunCore(showActivated: false, showWindow: false, continueRunning); }
        finally { ReleaseNativeDialogHint(); }
    }

    private void RunCore(bool showActivated, bool showWindow, Func<bool>? continueRunning = null,
        bool preserveWindowVisibility = false)
    {
        ThrowIfDisposed();
        VerifyNativeVisibilityRelease();
        // Nonactivating native windows must be created hidden. Otherwise the
        // Cocoa/GLFW window can take focus before the platform show policy runs.
        if (continueRunning == null && !preserveWindowVisibility)
        {
            _isHostVisible = showWindow && showActivated;
        }
        TraceNativeLoop("run initialization entering: " + CreateNativeLoopTraceState());
        EnsureWindow();
        TraceNativeLoop("native window ensured: " + CreateNativeLoopTraceState());
        if (!_window!.IsInitialized)
        {
            TraceNativeLoop("native window initialize entering: " + CreateNativeLoopTraceState());
            _window.Initialize();
            TraceNativeLoop("native window initialize leaving: " + CreateNativeLoopTraceState());
        }

        if (showWindow)
        {
            _isHostVisible = true;
            ShowNativeWindow(showActivated);
        }
        if (continueRunning != null && _isHostVisible && continueRunning())
            BeginNativeDialogSession();
        if (continueRunning != null && _isHostVisible &&
            _windowController?.Handle.Kind == NativeWindowKind.X11 &&
            !_windowController.TryBeginModalHint(out _nativeDialogHint))
            throw new PlatformNotSupportedException("The X11 window manager did not accept modal-hint submission.");
        _isNativeLoopRunning = true;
        TraceNativeLoop("run entering: " + CreateNativeLoopTraceState());
        Exception? runFailure = null;
        try
        {
            RunPortableNativeLoop(continueRunning);
        }
        catch (Exception ex)
        {
            runFailure = ex;
            TraceNativeLoop("run failed: " + ex);
            throw;
        }
        finally
        {
            _isNativeLoopRunning = false;
            try
            {
                if (continueRunning != null) ReleaseNativeDialogHint();
                DisposeDeferredNativeWindowIfNeeded();
            }
            catch (Exception) when (runFailure != null)
            {
                // A failed retirement retains its queue entry for a later drain.
            }
            TraceNativeLoop("run leaving: " + CreateNativeLoopTraceState());
        }
    }

    private void RunPortableNativeLoop(Func<bool>? continueRunning = null)
    {
        if (!ShouldKeepPortableNativeRunLoopAlive())
        {
            TraceNativeLoop("owner loop skipped: " + CreateNativeLoopTraceState());
            return;
        }

        NativeLoopOwnerActivationCount++;
        TraceNativeLoop("owner loop entering: " + CreateNativeLoopTraceState());
        while (ShouldKeepPortableNativeRunLoopAlive())
        {
            if (continueRunning != null && !continueRunning())
            {
                break;
            }
            var hadPendingRender = WpfRenderScheduler.HasPendingRenderRequest;
            NativeLoopOwnerDoEventsCallCount++;
            try
            {
                ApplyPendingNativeActivation(consume: false);
                DoEvents();
                ApplyPendingNativeActivation(consume: true);
            }
            catch (ObjectDisposedException ex) when (!ShouldKeepPortableNativeRunLoopAlive())
            {
                TraceNativeLoop("owner loop close/dispose exit after ObjectDisposedException: " + ex.ObjectName);
                return;
            }
            catch (ObjectDisposedException ex)
            {
                TraceNativeLoop("owner loop unexpected ObjectDisposedException: " + ex);
                throw;
            }
            catch (InvalidOperationException ex) when (!ShouldKeepPortableNativeRunLoopAlive())
            {
                TraceNativeLoop("owner loop close/dispose exit after InvalidOperationException: " + ex.Message);
                return;
            }
            catch (Exception ex)
            {
                TraceNativeLoop("owner loop unexpected exception: " + ex);
                throw;
            }

            NativeLoopOwnerIterationCount++;
            if (!ShouldKeepPortableNativeRunLoopAlive())
            {
                TraceNativeLoop("owner loop stopping after DoEvents: " + CreateNativeLoopTraceState());
                return;
            }

            if (continueRunning != null && !continueRunning())
            {
                break;
            }

            Thread.Sleep(hadPendingRender || WpfRenderScheduler.HasPendingRenderRequest
                ? PortableNativeLoopActiveDelay
                : PortableNativeLoopIdleDelay);
        }

        TraceNativeLoop("owner loop leaving: " + CreateNativeLoopTraceState());
    }

    private bool ShouldKeepPortableNativeRunLoopAlive()
    {
        var window = _window;
        return !_isDisposed &&
            !_hasNativeWindowCloseStarted &&
            window != null;
    }

    public void Initialize()
    {
        ThrowIfDisposed();
        ShowCore(requestRenderWhenInitialized: false);
    }

    internal void InitializeHidden()
    {
        ThrowIfDisposed();
        VerifyNativeVisibilityRelease();
        _isHostVisible = false;
        EnsureWindow();
        _window!.IsVisible = false;
        if (!_window.IsInitialized)
        {
            _window.Initialize();
        }
    }

    internal Func<ProGpuWpfWindowHost?, bool>? NativeOwnerSetterOverride { get; set; }
    internal Func<bool, bool>? NativeInputAllowedSetterOverride { get; set; }

    internal void BindModalInputOwner(object owner)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(owner);
        if (_modalInputOwner != null)
        {
            if (!ReferenceEquals(owner, _modalInputOwner))
                throw new InvalidOperationException("A native input surface cannot change its source owner identity.");
            return;
        }
        _modalInputOwner = owner;
        try
        {
            if (_ownedPopupInputGate != null)
                RegisterOwnedPopupInputGate();
            // Ordinary Cocoa changes buttons only; Linux lacks full suppression.
            // An owned popup is admitted separately by its actual factory result.
            else if (OperatingSystem.IsWindows() || NativeInputAllowedSetterOverride != null)
                _modalInputRegistration = PortableModalInputScope.RegisterWindow(owner, SetNativeInputAllowed);
        }
        catch { _modalInputOwner = null; throw; }
    }

    internal void InheritModalInputOwner(ProGpuWpfWindowHost owner)
    {
        // Native popup services are registered by the real owning source host.
        // Standalone hosts without source Window activation keep no registration.
        if (owner._modalInputOwner is { } identity) BindModalInputOwner(identity);
    }

    private void SetNativeInputAllowed(bool allowed)
    {
        if (_ownedPopupInputGate is { } gate)
        {
            ApplyOwnedPopupInputGate(gate, allowed);
            return;
        }
        _nativeInputAllowed = allowed;
        if (_isDisposed || _hasNativeWindowCloseStarted) return;
        if (NativeInputAllowedSetterOverride is { } setter)
        {
            if (!setter(allowed)) throw new PlatformNotSupportedException("Native input admission was rejected.");
            return;
        }
        // Cache admission for a not-yet-created native window. OnLoad applies it
        // before the window is shown, including newly created inactive owners.
        if (_window?.IsInitialized == true && _windowController?.SetInputAllowed(allowed) != true)
            throw new PlatformNotSupportedException("Native input admission was rejected.");
    }

    // Only the successful owned-provider factory calls this seam. A Cocoa handle,
    // popup option or input-context shape does not establish native input blocking.
    internal void BindOwnedPopupInputGate(IWindow window, Func<bool, bool> apply)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(apply);
        if (!_options.IsPopupSurface || !ReferenceEquals(window, _window) ||
            _hasNativeWindowCloseStarted || _nativeWindowThreadId != Environment.CurrentManagedThreadId ||
            _ownedPopupInputGate != null)
            throw new InvalidOperationException("Owned popup input requires its original live factory window.");
        _ownedPopupInputGate = new(window, apply);
        RegisterOwnedPopupInputGate();
    }

    private void RegisterOwnedPopupInputGate()
    {
        if (_modalInputRegistration != null || _modalInputOwner is not { } owner ||
            _ownedPopupInputGate is not { } gate || _isRegisteringOwnedPopupInputGate)
            return;
        _isRegisteringOwnedPopupInputGate = true;
        IDisposable? candidate = null;
        Exception? failure = null;
        try
        {
            candidate = PortableModalInputScope.RegisterWindow(owner,
                allowed => ApplyOwnedPopupInputGate(gate, allowed));
            // Initial publication can synchronously cancel input and dispose the
            // host. Never publish a registration after source teardown completed.
            ValidateOwnedPopupInputGate(gate);
            if (!ReferenceEquals(owner, _modalInputOwner))
                throw new InvalidOperationException("The owned popup source input owner changed during registration.");
            _modalInputRegistration = candidate;
            candidate = null;
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            try
            {
                try { candidate?.Dispose(); }
                catch (Exception) when (failure != null)
                {
                    // RegisterWindow disposal unlinks before calling the gate.
                    // A stale-provider cleanup must not replace admission failure.
                }
            }
            finally { _isRegisteringOwnedPopupInputGate = false; }
        }
    }

    private void ApplyOwnedPopupInputGate(OwnedPopupInputGate gate, bool allowed)
    {
        // Registration release must not re-enable a retiring native view. Its
        // provider/input cancellation and existing retirement drain still own it.
        if (_isDisposed || _hasNativeWindowCloseStarted) return;
        ValidateOwnedPopupInputGate(gate);
        _nativeInputAllowed = allowed;
        bool initialized = gate.Window.IsInitialized;
        ValidateOwnedPopupInputGate(gate);
        if (initialized && !gate.Apply(allowed))
            throw new PlatformNotSupportedException("Owned popup native input admission was rejected.");
        ValidateOwnedPopupInputGate(gate);
    }

    private void ValidateOwnedPopupInputGate(OwnedPopupInputGate gate)
    {
        if (_isDisposed || _hasNativeWindowCloseStarted ||
            _nativeWindowThreadId != Environment.CurrentManagedThreadId ||
            !ReferenceEquals(gate, _ownedPopupInputGate) || !ReferenceEquals(gate.Window, _window))
            throw new InvalidOperationException("The owned popup input generation is no longer live.");
        bool closing = gate.Window.IsClosing;
        if (closing || _isDisposed || _hasNativeWindowCloseStarted ||
            !ReferenceEquals(gate.Window, _window))
            throw new InvalidOperationException("The owned popup input window retired during admission.");
    }

    private sealed record OwnedPopupInputGate(IWindow Window, Func<bool, bool> Apply);

    private void ValidateOwnedPopupShow()
    {
        if (_ownedPopupInputGate is not { } gate) return;
        ValidateOwnedPopupInputGate(gate);
        if (!_isHostVisible)
            throw new InvalidOperationException("The owned popup was hidden during native input admission.");
        var service = _attachedInputService;
        var subscription = _inputSubscription;
        if (service == null || subscription == null || _ownedPopupInputContext == null)
            throw new PlatformNotSupportedException("Owned popup display requires its attached native input subscription.");
        var context = RequireOwnedPopupInputContext(gate, service);
        if (!ReferenceEquals(context, _ownedPopupInputContext) ||
            !ReferenceEquals(service, _attachedInputService) || !ReferenceEquals(subscription, _inputSubscription))
            throw new InvalidOperationException("The owned popup input subscription changed before display.");
    }

    private Silk.NET.Input.IInputContext RequireOwnedPopupInputContext(OwnedPopupInputGate gate, IWpfInputService service)
    {
        ValidateOwnedPopupInputGate(gate);
        if (service is not ISilkNetWpfInputContextProvider provider ||
            !provider.TryGetInputContext(gate.Window, out var context))
            throw new PlatformNotSupportedException("The source input service does not expose its owned popup context.");
        // The source provider lookup may reenter lifetime work. A typed pointer
        // interface alone, or an equal native handle, is not provider proof.
        ValidateOwnedPopupInputGate(gate);
        bool supported = context is INativePointerInputContext &&
            NativePopupWindow.SupportsModalInput(gate.Window, context);
        ValidateOwnedPopupInputGate(gate);
        if (!supported)
            throw new PlatformNotSupportedException("The owned popup has no live session-owned native input contract.");
        return context;
    }

    // Closing handlers may synchronously open an owned confirmation before
    // deciding to cancel. Once that callback ends, accepted close stays retired.
    private bool CanAcceptNativeOwnedWindow => !_isDisposed &&
        (!_hasNativeWindowCloseStarted || _isInNativeWindowCloseCallback);

    internal bool TrySetNativeOwner(ProGpuWpfWindowHost? owner)
    {
        ThrowIfDisposed();
        if (ReferenceEquals(owner, this) || _hasNativeWindowCloseStarted ||
            owner != null && !owner.CanAcceptNativeOwnedWindow)
            return false;
        if (NativeOwnerSetterOverride is { } setter) return setter(owner);
        // An owner must already possess a native identity. Never create/show an
        // unrelated source merely to satisfy an ownership request.
        if (owner != null && owner._window?.IsInitialized != true) return false;
        if (_window?.IsInitialized != true) InitializeHidden();
        if (owner != null && !owner.CanAcceptNativeOwnedWindow) return false;
        if (_windowController?.TrySetOwner(owner?._windowController) != true) return false;
        if (owner != null && !owner.CanAcceptNativeOwnedWindow) return false;
        try
        {
            // The controller retains the explicit source owner; the WPF policy
            // supplies its private hidden owner only for an unowned false state.
            _win32TaskbarPolicy?.Apply(_options.Win32ShowInTaskbar ?? true);
        }
        catch (Exception failure)
        {
            try
            {
                if (!_windowController.TrySetOwner(_nativeSourceOwner?._windowController))
                    throw new InvalidOperationException("The original source owner could not be restored.");
                _win32TaskbarPolicy?.Apply(_options.Win32ShowInTaskbar ?? true);
            }
            catch (Exception rollback)
            {
                throw new AggregateException("Source owner publication and rollback failed.", failure, rollback);
            }
            throw;
        }
        _nativeSourceOwner = owner;
        return true;
    }

    internal void SetWin32TaskbarVisibility(bool visible)
    {
        ThrowIfDisposed();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("This source taskbar contract requires Win32.");
        if (_win32TaskbarPolicy is { } policy)
        {
            // Initialization callbacks can reenter before IWindow publishes
            // IsInitialized. The retained policy still owns mutation admission.
            policy.Apply(visible);
        }
        else if (_window?.IsInitialized == true)
        {
            if (_windowController?.Handle.Kind != NativeWindowKind.Win32)
                throw new PlatformNotSupportedException("The source host has no actual Win32 window.");
            _win32TaskbarPolicy = new WpfWin32TaskbarPolicy(new Win32WpfTaskbarOperations(_windowController.Handle));
            _win32TaskbarPolicy.Apply(visible);
        }
        _options.Win32ShowInTaskbar = visible;
    }

    internal Func<IWindow, bool, bool>? X11TaskbarVisibilitySetterOverride { get; set; }
    private long _x11TaskbarRevision;

    internal bool SetX11TaskbarVisibility(bool visible)
    {
        ThrowIfDisposed();
        if (_window != null && _nativeWindowThreadId != Environment.CurrentManagedThreadId) return false;
        // Retain explicit source intent even before native creation or while hidden.
        _x11TaskbarRevision++;
        _options.X11ShowInTaskbar = visible;
        return TryApplyX11TaskbarVisibility();
    }

    private bool TryApplyX11TaskbarVisibility()
    {
        IWindow? window = _window;
        SilkWindowController? controller = _windowController;
        long revision = _x11TaskbarRevision;
        if (_options.X11ShowInTaskbar is not bool visible || window == null ||
            _nativeWindowThreadId != Environment.CurrentManagedThreadId ||
            !IsCurrent() || !window.IsVisible || !IsCurrent()) return false;
        var apply = X11TaskbarVisibilitySetterOverride;
        if (apply != null)
            return apply(window, visible) && IsCurrent() && ReferenceEquals(apply, X11TaskbarVisibilitySetterOverride);
        if (controller?.Handle.Kind != NativeWindowKind.X11 || !IsCurrent()) return false;
        // EWMH requests are advisory. A successful send is not an observed state.
        return controller.SetShowInTaskbar(visible) && IsCurrent() &&
            _options.X11ShowInTaskbar == visible;

        bool IsCurrent() => !_isDisposed && !_hasNativeWindowCloseStarted && _isHostVisible &&
            ReferenceEquals(window, _window) && ReferenceEquals(controller, _windowController) &&
            revision == _x11TaskbarRevision;
    }

    private void ReleaseNativeWindowDependencies()
    {
        _win32TaskbarPolicy?.ReleaseAfterNativeWindow();
        _win32TaskbarPolicy = null;
    }

    public void Show()
    {
        ThrowIfDisposed();
        ShowCore(requestRenderWhenInitialized: true);
    }

    internal bool TryActivate()
    {
        ThrowIfDisposed();
        EnsureWindow();
        bool activated = PlatformServices.WindowDecorations.TryActivate(_window!);
        if (activated)
        {
            QueuePendingNativeActivation(this);
            RequestRenderAndWakeNativeLoop();
        }

        TraceNativeLoop("native activation requested: accepted=" + activated + ", " + CreateNativeLoopTraceState());
        return activated;
    }

    internal bool TrySetEnabled(bool enabled)
    {
        ThrowIfDisposed();
        EnsureWindow();
        _windowController!.SetEnabled(enabled);
        return true;
    }

    private static void QueuePendingNativeActivation(ProGpuWpfWindowHost host)
    {
        lock (s_nativeActivationGate)
        {
            var request = new WeakReference<ProGpuWpfWindowHost>(host);
            s_pendingNativeActivation = request;
            s_requestedNativeActivation = request;
        }
    }

    internal bool HasRequestedNativeActivationForAnotherHost()
    {
        lock (s_nativeActivationGate)
        {
            return s_requestedNativeActivation != null &&
                s_requestedNativeActivation.TryGetTarget(out ProGpuWpfWindowHost? requestedHost) &&
                !ReferenceEquals(requestedHost, this) &&
                !requestedHost._isDisposed &&
                !requestedHost._hasNativeWindowCloseStarted;
        }
    }

    private static void ApplyPendingNativeActivation(bool consume)
    {
        WeakReference<ProGpuWpfWindowHost>? pending;
        lock (s_nativeActivationGate)
        {
            pending = s_pendingNativeActivation;
            if (consume)
            {
                s_pendingNativeActivation = null;
            }
        }

        if (pending == null ||
            !pending.TryGetTarget(out ProGpuWpfWindowHost? host) ||
            host._isDisposed ||
            host._hasNativeWindowCloseStarted ||
            !host._isHostVisible ||
            host._window == null)
        {
            if (consume && pending != null)
            {
                ClearRequestedNativeActivation(pending);
            }

            return;
        }

        bool activated = host.PlatformServices.WindowDecorations.TryActivate(host._window);
        if (activated &&
            !host._isDisposed &&
            !host._hasNativeWindowCloseStarted)
        {
            // The shared GLFW poll can still contain the owner's delayed first-show
            // activation. Drain the requested window's native focus event before the
            // WPF dispatcher resumes and observes IsActive.
            Exception? activationFailure = null;
            try
            {
                if (!NativeWindowModalSession.TryPumpEvents()) host._window.DoEvents();
            }
            catch (Exception error)
            {
                activationFailure = error;
                throw;
            }
            finally
            {
                ProcessDeferredNativeWindowDisposalsPreservingFailure(activationFailure);
            }
        }

        host.TraceNativeLoop(
            "deferred native activation requested: accepted=" + activated + ", " +
            host.CreateNativeLoopTraceState());
        if (consume)
        {
            ClearRequestedNativeActivation(pending);
        }
    }

    private static void ClearRequestedNativeActivation(
        WeakReference<ProGpuWpfWindowHost> request)
    {
        lock (s_nativeActivationGate)
        {
            if (ReferenceEquals(s_requestedNativeActivation, request))
            {
                s_requestedNativeActivation = null;
            }
        }
    }

    private static void ClearNativeActivationForHost(ProGpuWpfWindowHost host)
    {
        lock (s_nativeActivationGate)
        {
            if (s_pendingNativeActivation != null &&
                s_pendingNativeActivation.TryGetTarget(out ProGpuWpfWindowHost? pendingHost) &&
                ReferenceEquals(pendingHost, host))
            {
                s_pendingNativeActivation = null;
            }

            if (s_requestedNativeActivation != null &&
                s_requestedNativeActivation.TryGetTarget(out ProGpuWpfWindowHost? requestedHost) &&
                ReferenceEquals(requestedHost, host))
            {
                s_requestedNativeActivation = null;
            }
        }
    }

    internal void ShowWithoutActivation(Func<Action, bool>? showWithOwner = null)
    {
        ThrowIfDisposed();
        VerifyNativeVisibilityRelease();
        // Keep WindowOptions.IsVisible false through native creation, then let
        // the platform service update Silk's visibility state with focus-on-show disabled.
        _isHostVisible = false;
        EnsureWindow();
        if (!_window!.IsInitialized)
        {
            _window.Initialize();
        }

        _isHostVisible = true;
        // Cocoa owner attachment itself orders the popup in. Publish modal
        // input admission before entering that checked native Show boundary.
        if (_modalInputRegistration != null) SetNativeInputAllowed(_nativeInputAllowed);
        ValidateOwnedPopupShow();
        if (showWithOwner != null)
        {
            if (!showWithOwner(() => ShowNativeWindow(showActivated: false)))
                throw new PlatformNotSupportedException("The selected native popup owner could not be shown.");
        }
        else
        {
            ShowNativeWindow(showActivated: false);
        }

        RequestRenderAndWakeNativeLoop();
    }

    private void ShowNativeWindow(bool showActivated)
    {
        VerifyNativeVisibilityRelease();
        // Recheck admission on every show, including retries after failed load
        // or native callbacks. Cached desired state alone is not native success.
        if (_modalInputRegistration != null) SetNativeInputAllowed(_nativeInputAllowed);
        ValidateOwnedPopupShow();
        VerifyNativeVisibilityRelease();
        IWindow window = _window!;
        if ((showActivated && _nativeInputAllowed) ||
            !PlatformServices.WindowDecorations.TryShowWithoutActivation(window))
        {
            window.IsVisible = true;
        }

        // X11 decorations can become measurable only after mapping. Notify the
        // source before the first render, retaining the exact shown window even
        // when native show/visibility callbacks close or replace it.
        if (!_isDisposed && !_hasNativeWindowCloseStarted && _isHostVisible &&
            ReferenceEquals(window, _window) && window.IsVisible &&
            !_isDisposed && !_hasNativeWindowCloseStarted && _isHostVisible &&
            ReferenceEquals(window, _window))
        {
            TryApplyX11TaskbarVisibility();
            if (!_isDisposed && !_hasNativeWindowCloseStarted && _isHostVisible &&
                ReferenceEquals(window, _window))
                NativeShowCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    internal void DeferShowUntilRun()
    {
        ThrowIfDisposed();
        VerifyNativeVisibilityRelease();
        _isHostVisible = true;
        if (_window != null)
        {
            _window.IsVisible = false;
        }
    }

    public void Hide()
    {
        ThrowIfDisposed();

        _isHostVisible = false;
        HideNativeWindowAfterModalRelease();

        RequestRenderAndWakeNativeLoop();
    }

    private void HideNativeWindowAfterModalRelease()
    {
        ReleaseNativeDialogHint();
        _nativeSessionReleaseFailure?.Throw();
        if (_nativeHidePending) return;
        IWindow? window = _window;
        if (window == null) return;
        _nativeHidePending = true;
        bool waiting = false;
        Exception? hideFailure = null;
        try
        {
            waiting = RequestNativeWindowSessionRelease(window, () => CompleteDeferredNativeHide(window),
                () => _nativeHidePending = false);
            if (waiting) return;
            if (!IsNativeHideCurrent(window)) return;

            // Close may already have hidden the provider before raising Closing.
            // Its closing view rejects even a redundant IsVisible=false setter.
            bool visible = window.IsVisible;
            if (!IsNativeHideCurrent(window) || !visible) return;
            if (NativeWindowSessionRetains(window) || _nativeSessionReleaseCallbacks != null)
            {
                // Either getter may enter a new lease/request whose native query
                // disappears before its completion arrives. Reconcile outstanding
                // proof as well as retention; ready callbacks use a detached list.
                _nativeHidePending = false;
                HideNativeWindowAfterModalRelease();
                waiting = _nativeHidePending;
                return;
            }
            if (IsNativeHideCurrent(window)) window.IsVisible = false;
        }
        catch (Exception failure)
        {
            hideFailure = failure;
            throw;
        }
        finally
        {
            if (!waiting) _nativeHidePending = false;
            if (_isDisposed && !_nativeHidePending)
            {
                try { DisposeDeferredNativeWindowIfNeeded(); }
                catch (Exception) when (hideFailure != null) { }
            }
        }
    }

    private bool IsNativeHideCurrent(IWindow window)
    {
        _nativeSessionReleaseFailure?.Throw();
        return !_isDisposed && !_isHostVisible && !_hasNativeWindowCloseStarted &&
            ReferenceEquals(window, _window);
    }

    private void CompleteDeferredNativeHide(IWindow window)
    {
        _nativeHidePending = false;
        // Show or disposal can supersede Hide while a nested native poll unwinds.
        // Recheck for any newly entered lease before touching native visibility.
        if (IsNativeHideCurrent(window)) HideNativeWindowAfterModalRelease();
        else if (_isDisposed) DisposeDeferredNativeWindowIfNeeded();
    }

    internal void ReleaseNativeDialog(Action completed)
    {
        ArgumentNullException.ThrowIfNull(completed);
        _nativeSessionReleaseFailure?.Throw();
        ReleaseNativeDialogHint();
        // Cleanup can arrive after source Close disposed its activation. The
        // native window may still be retained by the active native event poll.
        if (_window is { } window) CompleteNativeDialogRelease(window, completed);
        else completed();
    }

    private void CompleteNativeDialogRelease(IWindow window, Action completed)
    {
        if (!RequestNativeWindowSessionRelease(window, () => CompleteNativeDialogRelease(window, completed)))
        {
            _ownsNativeDialog = false;
            _nativeDialogSession = null;
            completed();
        }
    }

    internal void BeginNativeDialogSession()
    {
        if (!_options.EnableNativeModalSessions) return;
        ThrowIfDisposed();
        VerifyNativeVisibilityRelease();
        if (_nativeWindowThreadId != Environment.CurrentManagedThreadId ||
            _isBeginningNativeDialog || _ownsNativeDialog || _options.IsPopupSurface ||
            _modalInputOwner == null || _window is not { } window)
            throw new InvalidOperationException("Native dialogs require their live source-owned top-level host.");
        bool initialized = window.IsInitialized;
        bool visible = window.IsVisible;
        if (!initialized || !visible || !_isHostVisible || _isDisposed ||
            _hasNativeWindowCloseStarted || !ReferenceEquals(window, _window))
            throw new InvalidOperationException("A native dialog must remain visible on its original provider.");

        // AppKit Begin can synchronously raise activation/source callbacks. Own
        // the host before entering it; Close/Hide queue their normal exact-window
        // release proof instead of attempting native End during Begin.
        _isBeginningNativeDialog = true;
        Exception? beginFailure = null;
        try
        {
            bool accepted;
            if (NativeWindowSessionBeginOverride is { } begin) accepted = begin(window);
            else
            {
                try
                {
                    accepted = window.Native?.Cocoa is { } cocoa && cocoa != 0 &&
                        NativeWindowModalSession.TryBegin(
                            new(NativeWindowKind.Cocoa, cocoa, 0, "NSWindow"), out _nativeDialogSession);
                }
                catch (Exception failure)
                {
                    // A native admission exception can be failed identity
                    // cleanup after Begin. An absent session query is not proof.
                    _nativeSessionReleaseFailure ??= ExceptionDispatchInfo.Capture(failure);
                    throw;
                }
            }
            if (!accepted)
                throw new PlatformNotSupportedException("The dialog provider rejected its native modal session.");
            _ownsNativeDialog = true;
        }
        catch (Exception failure) { beginFailure = failure; throw; }
        finally
        {
            _isBeginningNativeDialog = false;
            Action? pending = _beginDeferredNativeSessionRelease;
            _beginDeferredNativeSessionRelease = null;
            try { pending?.Invoke(); }
            catch (Exception) when (beginFailure != null)
            {
                // The shared coordinator retains uncertain release and pending
                // owners. Keep the original admission failure authoritative.
            }
        }
    }

    private void ReleaseNativeDialogHint()
    {
        // EWMH submission is synchronous; source gate/focus publication follows
        // it, without claiming that the WM has acknowledged native suppression.
        _nativeDialogHint?.Dispose();
        _nativeDialogHint = null;
    }

    public void SetWindowState(ProGpuWpfWindowState windowState)
    {
        ThrowIfDisposed();

        _windowState = windowState;
        if (_window != null)
        {
            _window.WindowState = ToSilkWindowState(windowState);
        }

        RequestRenderAndWakeNativeLoop();
    }

    public void SetTitle(string title)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(title);

        _windowTitle = title;
        if (_window != null)
        {
            _window.Title = _windowTitle;
        }

        RequestRenderAndWakeNativeLoop();
    }

    public void SetIcon(object? iconSource)
    {
        ThrowIfDisposed();

        if (iconSource == null)
        {
            _windowIconPixels = null;
            _windowIconWidth = 0;
            _windowIconHeight = 0;
            ApplyWindowIcon();
            return;
        }

        if (!WpfBitmapSourceImageAdapter.TryCopyPixelsAsRgba32(
                iconSource,
                MaxWindowIconDimension,
                out var pixels,
                out var width,
                out var height))
        {
            return;
        }

        _windowIconPixels = pixels;
        _windowIconWidth = width;
        _windowIconHeight = height;
        ApplyWindowIcon();
    }

    private void ApplyWindowIcon()
    {
        if (_window?.IsInitialized != true)
        {
            return;
        }

        if (_windowIconPixels != null && _windowIconWidth > 0 && _windowIconHeight > 0)
        {
            _window.SetWindowIcon([
                new RawImage(_windowIconWidth, _windowIconHeight, _windowIconPixels)
            ]);
        }
        else
        {
            _window.SetWindowIcon([]);
        }
        _win32TaskbarPolicy?.SynchronizeIcons();
    }

    public void SetClientSize(int width, int height)
    {
        ThrowIfDisposed();
        SetClientSizeCore(width, height, updatePortablePresentationSource: true);
    }

    public void SetPosition(int left, int top)
    {
        ThrowIfDisposed();

        _windowLeft = left;
        _windowTop = top;
        if (_window != null)
        {
            _window.Position = new Vector2D<int>(left, top);
        }

        UpdatePortablePresentationSourceClientOrigin(left, top);

        RequestRenderAndWakeNativeLoop();
    }

    public void SetTopmost(bool topmost)
    {
        ThrowIfDisposed();

        _windowTopmost = topmost;
        if (_window != null)
        {
            _window.TopMost = topmost;
        }

        RequestRenderAndWakeNativeLoop();
    }

    public void SetWindowBorder(ProGpuWpfWindowBorder windowBorder)
        => SetWindowBorder(windowBorder, _canMinimize, _canMaximize);

    public bool SetCloseButtonEnabled(bool enabled)
    {
        ThrowIfDisposed();
        _closeButtonEnabled = enabled;
        bool applied = _windowController?.SetCloseButtonEnabled(enabled) == true;
        RequestRenderAndWakeNativeLoop();
        return applied;
    }

    public void SetWindowBorder(ProGpuWpfWindowBorder windowBorder, bool canMinimize, bool canMaximize)
    {
        ThrowIfDisposed();

        _windowBorder = windowBorder;
        _canMinimize = canMinimize;
        _canMaximize = canMaximize;
        if (_window != null)
        {
            _window.WindowBorder = ToSilkWindowBorder(windowBorder);
        }

        ApplyWindowBorderToController();

        RequestRenderAndWakeNativeLoop();
    }

    public void SetWindowRegion(PortableWindowRegion region)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(region);

        _windowRegion = region.IsEmpty ? null : region;
        _forceFullWpfReplay = true;
        ApplyWindowRegionToCompositionTarget();
        RequestRenderAndWakeNativeLoop();
    }

    private void ApplyWindowRegionToCompositionTarget()
    {
        if (_target == null)
        {
            return;
        }

        _target.SceneRootVisual.GeometryClip = TryCreateWindowRegionClip(_windowRegion, out var clip)
            ? clip
            : null;
    }

    internal static bool TryCreateWindowRegionClip(
        PortableWindowRegion? region,
        out ProGpuPathGeometry? clip)
    {
        clip = null;
        if (region == null || region.IsEmpty || !TryToSceneRect(region.Bounds, out var bounds))
        {
            return false;
        }

        clip = ProGpuPrimitivePathGeometry.CreateRectangle(
            bounds.X,
            bounds.Y,
            bounds.Width,
            bounds.Height);

        var excludedRects = region.ExcludedRects;
        for (int i = 0; i < excludedRects.Count; i++)
        {
            if (!TryToSceneRect(excludedRects[i], out var excluded) ||
                !TryIntersect(bounds, excluded, out var clippedExcluded))
            {
                continue;
            }

            clip = new ProGpuPathGeometry
            {
                IsCombined = true,
                PathA = clip,
                PathB = ProGpuPrimitivePathGeometry.CreateRectangle(
                    clippedExcluded.X,
                    clippedExcluded.Y,
                    clippedExcluded.Width,
                    clippedExcluded.Height),
                Op = 0
            };
        }

        return true;
    }

    private static bool TryToSceneRect(PortableRect rect, out ProGpuRect sceneRect)
    {
        if (rect.IsEmpty ||
            !double.IsFinite(rect.X) ||
            !double.IsFinite(rect.Y) ||
            !double.IsFinite(rect.Width) ||
            !double.IsFinite(rect.Height) ||
            rect.Width <= 0 ||
            rect.Height <= 0)
        {
            sceneRect = default;
            return false;
        }

        sceneRect = new ProGpuRect(
            (float)rect.X,
            (float)rect.Y,
            (float)rect.Width,
            (float)rect.Height);
        return float.IsFinite(sceneRect.X) &&
               float.IsFinite(sceneRect.Y) &&
               float.IsFinite(sceneRect.Width) &&
               float.IsFinite(sceneRect.Height) &&
               sceneRect.Width > 0 &&
               sceneRect.Height > 0;
    }

    private static bool TryIntersect(ProGpuRect left, ProGpuRect right, out ProGpuRect intersection)
    {
        float x1 = Math.Max(left.X, right.X);
        float y1 = Math.Max(left.Y, right.Y);
        float x2 = Math.Min(left.Right, right.Right);
        float y2 = Math.Min(left.Bottom, right.Bottom);
        if (x2 <= x1 || y2 <= y1)
        {
            intersection = default;
            return false;
        }

        intersection = new ProGpuRect(x1, y1, x2 - x1, y2 - y1);
        return true;
    }

    internal void SetInitialClientSize(int width, int height)
    {
        ThrowIfDisposed();
        SetClientSizeCore(width, height, updatePortablePresentationSource: false);
    }

    private void SetClientSizeCore(int width, int height, bool updatePortablePresentationSource)
    {
        TraceResizeCheckpoint(ProGpuWpfResizeStage.ClientSizeEntered, width, height);
        _clientWidth = Math.Max(1, width);
        _clientHeight = Math.Max(1, height);
        _requestedLogicalClientWidth = _clientWidth;
        _requestedLogicalClientHeight = _clientHeight;
        _declaredLogicalClientWidth = _clientWidth;
        _declaredLogicalClientHeight = _clientHeight;
        if (_window != null)
        {
            var window = _window;
            TraceResizeCheckpoint(ProGpuWpfResizeStage.NativeSizeResolving, _clientWidth, _clientHeight);
            var nativeSize = ResolveNativeWindowSizeForLogicalClientSize(
                new Vector2D<int>(_clientWidth, _clientHeight),
                ResolveCurrentWindowContentScale(),
                UsesMonitorScaledWindowCoordinates());
            TraceResizeCheckpoint(ProGpuWpfResizeStage.NativeSizeAssigning, nativeSize.X, nativeSize.Y);
            // Win32 can dispatch framebuffer callbacks before this assignment
            // returns. Publish their geometry, but leave presentation to the
            // owner loop after the native setter has unwound.
            _nativeSizeAssignmentDepth++;
            try
            {
                window.Size = nativeSize;
            }
            finally
            {
                _nativeSizeAssignmentDepth--;
            }
            TraceResizeCheckpoint(ProGpuWpfResizeStage.NativeSizeAssigned, nativeSize.X, nativeSize.Y);
        }

        if (updatePortablePresentationSource)
        {
            UpdatePortablePresentationSourceClientSize((uint)_clientWidth, (uint)_clientHeight);
        }

        RequestRenderAndWakeNativeLoop();
        TraceResizeCheckpoint(ProGpuWpfResizeStage.ClientSizeReturned, width, height);
    }

    internal ProGpuWpfResizeDiagnosticScope ObserveNativeResize(Action<ProGpuWpfResizeCheckpoint> observe)
    {
        ThrowIfDisposed();
        if (_hasNativeWindowCloseStarted || !PlatformServices.Dispatcher.CheckAccess())
            throw new InvalidOperationException("Resize diagnostics require the live host owner thread.");
        if (_resizeDiagnostics is not null)
            throw new InvalidOperationException("Resize diagnostics are already registered on this host.");
        ProGpuWpfResizeDiagnosticScope? scope = null;
        scope = new(observe, () =>
        {
            if (ReferenceEquals(_resizeDiagnostics, scope)) _resizeDiagnostics = null;
        }, _window, _target, _portablePresentationSourceBridge);
        return _resizeDiagnostics = scope;
    }

    private void TraceResizeCheckpoint(ProGpuWpfResizeStage stage, long width, long height)
    {
        // Normal resize performs no diagnostic allocation, callback, clock or
        // native/dispatcher query. The opt-in scope reads cached state only.
        var scope = _resizeDiagnostics;
        if (scope is null || !scope.CanRecord) return;
        try
        {
            bool ownerThread = PlatformServices.Dispatcher.CheckAccess();
            bool hasActivity = TryGetRenderActivitySnapshot(out var activity);
            scope.Record(new(stage, Environment.CurrentManagedThreadId, scope.RegistrationThreadId,
                ownerThread, hasActivity, activity, width, height, _clientWidth, _clientHeight,
                _portablePresentationSourceClientWidth, _portablePresentationSourceClientHeight,
                _requestedLogicalClientWidth, _requestedLogicalClientHeight,
                _window is not null, _target is not null, _portablePresentationSourceBridge is not null,
                ReferenceEquals(scope.Window, _window), ReferenceEquals(scope.Target, _target),
                ReferenceEquals(scope.Source, _portablePresentationSourceBridge), _isDisposed,
                _hasNativeWindowCloseStarted, _isRenderingLiveResize, _isProcessingDispatcherWorkWakeup,
                Volatile.Read(ref s_activeNativeEventDispatchDepth)));
        }
        catch (Exception error) { scope.Fail(error); }
    }

    public void DoEvents()
    {
        ThrowIfDisposed();
        EnsureWindow();
        IWindow window = _window!;
        if (!window.IsInitialized)
        {
            window.Initialize();
        }

        if (!ShouldKeepPortableNativeRunLoopAlive())
        {
            DisposeDeferredNativeWindowIfNeeded();
            return;
        }

        if (!EnsureCompositionTargetLoaded() || !ShouldKeepPortableNativeRunLoopAlive())
        {
            DisposeDeferredNativeWindowIfNeeded();
            return;
        }

        bool pumpRenderBeforeEvents = ShouldPumpNativeRenderBeforeEvents(
            _usesExternalNativeLoopPump,
            HasPresentedFrame,
            ShouldPumpNativeRender());
        if (pumpRenderBeforeEvents)
        {
            // Externally pumped popup windows need their retained hit-test state
            // current before native input is dispatched. Owner-driven windows
            // also present their first pending frame before an event-driven wait:
            // a wake posted before GLFW enters WaitEvents can otherwise be lost.
            // After cold start, owner-driven windows resume input-first polling.
            if (_usesExternalNativeLoopPump)
            {
                ProcessDispatcherQueueCore();
                if (!ShouldKeepPortableNativeRunLoopAlive())
                {
                    DisposeDeferredNativeWindowIfNeeded();
                    return;
                }
            }

            // The owner loop must not drain WPF's self-rescheduling dispatcher
            // before its first presentation. The bounded dispatcher turn after
            // native polling will process that work without starving DoRender.
            NativeRenderPumpCount++;
            TraceNativeLoop(s_traceNativeLoop, $"pre-event render entering: {CreateNativeLoopTraceState()}");
            Exception? renderFailure = null;
            Interlocked.Increment(ref s_activeNativeEventDispatchDepth);
            try
            {
                window.DoRender();
            }
            catch (Exception error)
            {
                renderFailure = error;
                throw;
            }
            finally
            {
                if (Interlocked.Decrement(ref s_activeNativeEventDispatchDepth) == 0)
                {
                    ProcessDeferredNativeWindowDisposalsPreservingFailure(renderFailure);
                }
            }
            if (!ReferenceEquals(_window, window) || !ShouldKeepPortableNativeRunLoopAlive())
            {
                DisposeDeferredNativeWindowIfNeeded();
                return;
            }
            TraceNativeLoop(s_traceNativeLoop, $"pre-event render leaving: {CreateNativeLoopTraceState()}");
        }

        bool restoreEventDriven = window.IsEventDriven;
        bool useNonBlockingNativePoll = ShouldUseNonBlockingNativeEventPoll(
            _isNativeLoopRunning,
            _usesExternalNativeLoopPump,
            restoreEventDriven);
        if (useNonBlockingNativePoll)
        {
            // RunPortableNativeLoop already applies bounded active/idle sleeps.
            // Poll here so dispatcher/render work posted immediately before an
            // event wait cannot lose its GLFW empty-event wakeup indefinitely.
            window.IsEventDriven = false;
        }

        Exception? dispatchFailure = null;
        Interlocked.Increment(ref s_activeNativeEventDispatchDepth);
        try
        {
            try
            {
                TraceNativeLoop(s_traceNativeLoop,
                    $"native event poll entering: nonBlocking={useNonBlockingNativePoll}, {CreateNativeLoopTraceState()}");
                PumpWindowEvents(window, _options.IsPopupSurface && _usesExternalNativeLoopPump,
                    NativeWindowModalSession.TryPumpEvents);
                TraceNativeLoop(s_traceNativeLoop, $"native event poll leaving: {CreateNativeLoopTraceState()}");
            }
            finally
            {
                if (useNonBlockingNativePoll)
                {
                    window.IsEventDriven = restoreEventDriven;
                }
            }

            if (!ShouldKeepPortableNativeRunLoopAlive())
            {
                DisposeDeferredNativeWindowIfNeeded();
                return;
            }

            ProcessDispatcherQueueCore();
            if (!ShouldKeepPortableNativeRunLoopAlive())
            {
                DisposeDeferredNativeWindowIfNeeded();
                return;
            }

            window.DoUpdate();
            EnsureCompositionTargetLoaded();
            if (ShouldPumpNativeRender())
            {
                NativeRenderPumpCount++;
                window.DoRender();
            }
            else
            {
                SkippedNativeRenderPumpCount++;
            }
        }
        catch (Exception error)
        {
            dispatchFailure = error;
            throw;
        }
        finally
        {
            if (Interlocked.Decrement(ref s_activeNativeEventDispatchDepth) == 0)
            {
                ProcessDeferredNativeWindowDisposalsPreservingFailure(dispatchFailure);
            }
        }

        DisposeDeferredNativeWindowIfNeeded();
        if (_isDisposed)
        {
            return;
        }

        ProcessDispatcherQueueCore();
    }

    internal static void PumpWindowEvents(IWindow window, bool externallyPumpedPopup, Func<bool> pumpModalEvents)
    {
        // The owner has already polled AppKit before its popup UpdateTick.
        // Owned popup DoEvents drains only its own geometry/input queue. Never
        // start a second global modal poll from that source callback.
        if (externallyPumpedPopup || !pumpModalEvents()) window.DoEvents();
    }

    public void Close()
    {
        if (_window == null)
        {
            return;
        }

        RequestNativeWindowClose(_window);
    }

    public bool SetCursor(WpfCursor cursor)
    {
        ThrowIfDisposed();

        return SetCursorCore(cursor);
    }

    internal bool ApplyPortableCursor(WpfCursor cursor)
    {
        ThrowIfDisposed();

        LastPortableCursor = cursor;
        return SetCursorCore(cursor);
    }

    private bool SetCursorCore(WpfCursor cursor)
    {
        if (_window == null)
        {
            return false;
        }

        if (_attachedInputService is ISilkNetWpfInputContextProvider inputContextProvider &&
            inputContextProvider.TryGetInputContext(_window, out var inputContext))
        {
            return PlatformServices.Cursors.SetCursor(inputContext, cursor);
        }

        return PlatformServices.Cursors.SetCursor(_window, cursor);
    }

    public bool TryBeginDragMove()
    {
        ThrowIfDisposed();

        return _window != null && PlatformServices.WindowDecorations.TryBeginDragMove(_window);
    }

    public bool TryShowSystemMenu(double desktopX, double desktopY)
    {
        ThrowIfDisposed();
        return _window != null && PlatformServices.WindowDecorations.TryShowSystemMenu(_window, desktopX, desktopY);
    }

    public bool ProcessDispatcherQueue()
    {
        ThrowIfDisposed();
        return ProcessDispatcherQueueCore();
    }

    public bool TryCreatePortablePresentationSource(
        object? rootVisual = null,
        double dpiScaleX = 1.0,
        double dpiScaleY = 1.0)
    {
        ThrowIfDisposed();

        if (!WpfPortablePresentationSourceBridge.TryCreate(
                this,
                dpiScaleX,
                dpiScaleY,
                out WpfPortablePresentationSourceBridge? bridge))
        {
            return false;
        }

        AttachPortablePresentationSourceBridge(bridge!, dpiScaleX, dpiScaleY);
        if (rootVisual != null)
        {
            bridge!.RootVisual = rootVisual;
        }

        return true;
    }

    public bool TryBindPortablePresentationSource(object presentationSource)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(presentationSource);

        if (!WpfPortablePresentationSourceBridge.TryBind(
                this,
                presentationSource,
                out WpfPortablePresentationSourceBridge? bridge))
        {
            return false;
        }

        AttachPortablePresentationSourceBridge(bridge!, double.NaN, double.NaN);
        return true;
    }

    public void Dispose()
    {
        if (_window != null && _nativeWindowThreadId != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Native window disposal belongs to its creating thread.");

        if (_isDisposed)
        {
            if (_isDisposingHostServices || _isDisposingHostResources) return;
            if (_window != null) DisposeDeferredNativeWindowIfNeeded();
            else DisposeHostResources();
            return;
        }

        _isDisposed = true;
        ClearNativeActivationForHost(this);

        IWindow? window = _window;
        if (window != null)
        {
            // Publish retirement ownership before any source/provider callback.
            _nativeWindowRetirement = new WpfNativeWindowRetirement(window,
                _nativeWindowThreadId, DisposeHostResources,
                releaseNativeDependencies: ReleaseNativeWindowDependencies);
            _disposeNativeWindowWhenLoopExits = true;
            QueueDeferredNativeWindowDisposal(this);
        }

        // Source input/owner leases retire immediately. GPU resources wait until
        // active render/native callbacks unwind; native destruction follows them.
        DisposeHostServices();
        if (window == null)
            DisposeHostResources();
        else
        {
            if (MustDeferNativeWindowRetirement(window)) RequestNativeWindowClose(window);
            DisposeDeferredNativeWindowIfNeeded();
        }
    }

    private void DisposeHostServices()
    {
        if (_hostDisposalServicesReleased) return;
        _isDisposingHostServices = true;
        try
        {
            ReleaseNativeDialogHint();
            _portablePresentationSourceBridge?.ReleaseNativeCaret();
            _modalInputRegistration?.Dispose();
            _modalInputRegistration = null;
            _modalInputOwner = null;
            DetachInputService();
            DetachDragDropService();
            DetachWindowEventService();
            DetachDispatcherService();
            DisposePortablePopupService();
            DisposePortablePresentationSourceBridge();
            _hostDisposalServicesReleased = true;
        }
        finally { _isDisposingHostServices = false; }
    }

    private void DisposeHostResources()
    {
        if (_hostDisposalResourcesReleased) return;
        _isDisposingHostResources = true;
        try
        {
            DisposeHostServices();
            DisposeTarget();
            _windowController?.Dispose();
            _windowController = null;
            _nativeSourceOwner = null;
            DetachRenderScheduler(_wpfRenderScheduler);
            DisposeOwnedRenderScheduler();
            _hostDisposalResourcesReleased = true;
        }
        finally { _isDisposingHostResources = false; }
    }

    private bool MustDeferNativeWindowRetirement(IWindow window) =>
        _isNativeLoopRunning || _isRendering || _isProcessingDispatcherWorkWakeup ||
        _isInNativeWindowCloseCallback || _isDisposingHostServices || _isDisposingHostResources ||
        _isRetiringAcceptedCloseTarget || _isBeginningNativeDialog ||
        _pendingNativeCloseWindow != null || _nativeHidePending || _nativeSessionReleaseCount != 0 ||
        Volatile.Read(ref s_activeNativeEventDispatchDepth) > 0 ||
        IsNativeWindowRetainedByModalSession(window);

    private void DisposeDeferredNativeWindowIfNeeded()
    {
        _nativeSessionReleaseFailure?.Throw();
        DisposeAcceptedCloseTargetIfNeeded();
        if (!_disposeNativeWindowWhenLoopExits || _isNativeLoopRunning)
        {
            return;
        }

        IWindow? window = _window;
        if (window != null && _nativeWindowThreadId != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Native window disposal belongs to its creating thread.");
        if (_isAttemptingNativeWindowRetirement) return;
        if (window != null && MustDeferNativeWindowRetirement(window))
        {
            // A callback can close a host while AppKit still owns its native
            // session. Keep the deferred host queued until its lease has ended.
            QueueDeferredNativeWindowDisposal(this);
            return;
        }

        if (window == null)
        {
            return;
        }

        _isAttemptingNativeWindowRetirement = true;
        try
        {
            WpfNativeWindowRetirement retirement = _nativeWindowRetirement ??
                throw new InvalidOperationException("The native window has no retirement owner.");
            if (!ReferenceEquals(window, retirement.Window))
                throw new InvalidOperationException("The native window changed during retirement.");
            window.Load -= OnLoad;
            window.Update -= OnUpdate;
            window.Render -= OnRender;
            window.Resize -= OnResize;
            window.FramebufferResize -= OnFramebufferResize;
            window.Closing -= OnClosing;
            DetachNativeDpiService();
            if (!retirement.TryComplete())
            {
                QueueDeferredNativeWindowDisposal(this);
                return;
            }

            _window = null;
            _ownedPopupInputGate = null;
            _nativeWindowRetirement = null;
            _disposeNativeWindowWhenLoopExits = false;
            lock (s_deferredNativeWindowDisposalGate)
                s_deferredNativeWindowDisposals.Remove(this);
        }
        finally { _isAttemptingNativeWindowRetirement = false; }
    }

    private static bool IsNativeWindowRetainedByModalSession(IWindow window) =>
        NativeWindowModalSession.IsActive && window.IsInitialized &&
        window.Native?.Cocoa is { } cocoa && cocoa != 0 &&
        NativeWindowModalSession.RetainsWindow(new(NativeWindowKind.Cocoa, cocoa, 0, "NSWindow"));

    private static void QueueDeferredNativeWindowDisposal(ProGpuWpfWindowHost host)
    {
        lock (s_deferredNativeWindowDisposalGate)
        {
            s_deferredNativeWindowDisposals.Add(host);
        }
    }

    private static void ProcessDeferredNativeWindowDisposals()
    {
        if (Volatile.Read(ref s_activeNativeEventDispatchDepth) > 0 || s_isDrainingNativeWindowDisposals)
        {
            return;
        }

        ProGpuWpfWindowHost[] pending;
        lock (s_deferredNativeWindowDisposalGate)
        {
            if (s_deferredNativeWindowDisposals.Count == 0)
            {
                return;
            }

            pending = [.. s_deferredNativeWindowDisposals];
        }

        s_isDrainingNativeWindowDisposals = true;
        ExceptionDispatchInfo? failure = null;
        try
        {
            foreach (ProGpuWpfWindowHost host in pending)
            {
                // The list is process-wide, native ownership is not. Other
                // creating threads keep their entries for their own boundary.
                if (host._nativeWindowThreadId != Environment.CurrentManagedThreadId) continue;
                try { host.DisposeDeferredNativeWindowIfNeeded(); }
                catch (Exception error)
                {
                    failure ??= ExceptionDispatchInfo.Capture(error);
                }
            }
        }
        finally { s_isDrainingNativeWindowDisposals = false; }
        failure?.Throw();
    }

    private static void ProcessDeferredNativeWindowDisposalsPreservingFailure(Exception? primaryFailure)
    {
        try { ProcessDeferredNativeWindowDisposals(); }
        catch (Exception) when (primaryFailure != null)
        {
            // Failed retirements remain queued. Preserve the callback's original
            // exception without invoking its potentially custom Data dictionary.
        }
    }

    private void RequestNativeWindowClose(IWindow window)
    {
        if (_nativeWindowThreadId != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Native window close belongs to its creating thread.");
        if (!ReferenceEquals(window, _window))
            throw new InvalidOperationException("A close request cannot target a replacement native window.");
        _nativeSessionReleaseFailure?.Throw();
        bool closeAlreadyStarted = _hasNativeWindowCloseStarted;
        _hasNativeWindowCloseStarted = true;
        TraceNativeLoop((closeAlreadyStarted ? "close request already pending: " : "close requested: ") + CreateNativeLoopTraceState());
        if (closeAlreadyStarted && _pendingNativeCloseWindow == null)
        {
            return;
        }

        // Owned Cocoa Close hides before raising Closing. Retaining only the
        // later Dispose is too late: native sessions must release before Close.
        _pendingNativeCloseWindow = window;
        CompleteNativeCloseAfterSessionRelease(releasedSession: false);
    }

    private void CompleteNativeCloseAfterSessionRelease(bool releasedSession)
    {
        _nativeSessionReleaseFailure?.Throw();
        IWindow? window = _pendingNativeCloseWindow;
        if (window == null || _nativeCloseReleasePending) return;
        if (_nativeWindowThreadId != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Native window close belongs to its creating thread.");
        if (!ReferenceEquals(window, _window))
            throw new InvalidOperationException("A pending close cannot target a replacement native window.");

        // Publish before calling: release may complete synchronously. A later
        // callback rechecks native leases, including a newly entered session.
        _nativeCloseReleasePending = true;
        try
        {
            if (RequestNativeWindowSessionRelease(window, CompleteDeferredNativeClose,
                () => _nativeCloseReleasePending = false)) return;
        }
        catch
        {
            _nativeCloseReleasePending = false;
            throw;
        }
        _nativeCloseReleasePending = false;
        _pendingNativeCloseWindow = null;
        if (releasedSession && _isDisposed)
        {
            // Dispose supersedes the deferred source Close. The source loop
            // already exits on _isDisposed; do not raise a second Closing or
            // Hide just to stop it. The queued owner survives active dispatch.
            DisposeDeferredNativeWindowIfNeeded();
            return;
        }

        window.Close();
        TryRequestNativeLoopWakeup(window.ContinueEvents);
    }

    private void CompleteDeferredNativeClose()
    {
        _nativeCloseReleasePending = false;
        CompleteNativeCloseAfterSessionRelease(releasedSession: true);
    }

    private bool RequestNativeWindowSessionRelease(IWindow window, Action completed, Action? acknowledged = null)
    {
        _nativeSessionReleaseFailure?.Throw();
        if (_nativeWindowThreadId != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Native session release belongs to its creating thread.");
        if (!ReferenceEquals(window, _window) ||
            _nativeSessionReleaseWindow != null && !ReferenceEquals(window, _nativeSessionReleaseWindow))
            throw new InvalidOperationException("Native session release cannot target a replacement window.");

        _nativeSessionReleaseWindow = window;
        _nativeSessionReleaseCount++;
        if (_nativeSessionReleaseCallbacks is { } pending)
        {
            // An earlier deferred request still owns release proof. In
            // particular, an absent native query cannot bypass its callback.
            pending.Add((completed, acknowledged));
            return true;
        }

        var callbacks = new List<(Action Complete, Action? Acknowledge)> { (completed, acknowledged) };
        _nativeSessionReleaseCallbacks = callbacks;
        bool delivered = false;
        void Released()
        {
            delivered = true;
            _nativeSessionReleaseCallbacks = null;
            ExceptionDispatchInfo? callbackFailure = null;
            for (int i = 0; i < callbacks.Count; i++)
            {
                _nativeSessionReleaseCount--;
                try
                {
                    _nativeSessionReleaseFailure?.Throw();
                    if (_nativeWindowThreadId != Environment.CurrentManagedThreadId)
                        throw new InvalidOperationException("Native session completion changed its window or thread.");
                    // Delivery consumes this action's wait even when its exact
                    // window was replaced. A restored original owner may retry;
                    // acknowledgement never admits an action on the replacement.
                    callbacks[i].Acknowledge?.Invoke();
                    if (!ReferenceEquals(window, _window))
                        throw new InvalidOperationException("Native session completion changed its window or thread.");
                    callbacks[i].Complete();
                }
                catch (Exception failure) { callbackFailure ??= ExceptionDispatchInfo.Capture(failure); }
                finally { if (_nativeSessionReleaseCount == 0) _nativeSessionReleaseWindow = null; }
            }
            if (_isDisposed && _nativeSessionReleaseCount == 0 && callbackFailure == null)
            {
                try { DisposeDeferredNativeWindowIfNeeded(); }
                catch (Exception failure) { callbackFailure ??= ExceptionDispatchInfo.Capture(failure); }
            }
            callbackFailure?.Throw();
        }
        bool StartRelease(bool deferred)
        {
            try
            {
                if (NativeWindowSessionRelease(window, Released)) return true;
                if (callbacks.Count != 1 || deferred)
                {
                    // A native identity getter can reenter and queue another action
                    // even when the final native query has no session to release.
                    Released();
                    return true;
                }
                _nativeSessionReleaseCallbacks = null;
                if (--_nativeSessionReleaseCount == 0) _nativeSessionReleaseWindow = null;
                return false;
            }
            catch (Exception failure)
            {
                // Identity Dispose can remove the shared query and still fail without
                // delivering completion. All host operations retain that uncertainty.
                // Delivered callback errors are source errors, not release failures.
                if (!delivered) _nativeSessionReleaseFailure ??= ExceptionDispatchInfo.Capture(failure);
                throw;
            }
        }
        if (_isBeginningNativeDialog)
        {
            _beginDeferredNativeSessionRelease = () => StartRelease(deferred: true);
            return true;
        }
        return StartRelease(deferred: false);
    }

    private static bool TryReleaseNativeWindowSession(IWindow window, Action completed) =>
        NativeWindowModalSession.IsActive && window.IsInitialized &&
        window.Native?.Cocoa is { } cocoa && cocoa != 0 &&
        NativeWindowModalSession.TryReleaseWindow(
            new(NativeWindowKind.Cocoa, cocoa, 0, "NSWindow"), completed);

    private void VerifyNativeVisibilityRelease()
    {
        _nativeSessionReleaseFailure?.Throw();
        if (_nativeSessionReleaseCallbacks != null && _nativeSessionReleaseWindow is { } window &&
            !NativeWindowSessionRetains(window))
            throw new InvalidOperationException("Native visibility awaits the outstanding session release completion.");
        _nativeSessionReleaseFailure?.Throw();
    }

    private void EnsureWindow()
    {
        if (_window != null)
        {
            return;
        }

        SilkNetGlfwPlatformSelector.ConfigureBeforeFirstGlfwUse();
        var windowOptions = WindowOptions.Default;
        // GLFW's X11 backend always selects the default (usually opaque)
        // visual for GLFW_NO_API windows. Requesting a client API makes GLFW
        // choose an XRender/GLX framebuffer configuration with an alpha
        // channel when TransparentFramebuffer is enabled. WebGPU still owns
        // presentation; the unused client context is never swapped.
        windowOptions.API =
            SilkNetGlfwPlatformSelector.RequiresClientApiForTransparentFramebuffer(
                _options.TransparentFramebuffer)
                ? GraphicsAPI.Default
                : GraphicsAPI.None;
        windowOptions.ShouldSwapAutomatically = false;
        // Silk can otherwise rebind the unused alpha-visual GL context before
        // every Render callback, undoing OnLoad's initial detach. WebGPU owns
        // context binding and presentation in both renderer modes.
        windowOptions.IsContextControlDisabled = true;
        windowOptions.Size = new Vector2D<int>(_clientWidth, _clientHeight);
        windowOptions.Title = _windowTitle;
        windowOptions.VSync = _options.VSync;
        windowOptions.IsEventDriven = _options.IsEventDriven;
        windowOptions.IsVisible = _isHostVisible && _modalInputRegistration == null;
        windowOptions.WindowState = ToSilkWindowState(_windowState);
        windowOptions.TopMost = _windowTopmost;
        windowOptions.WindowBorder = ToSilkWindowBorder(_windowBorder);
        windowOptions.TransparentFramebuffer = _options.TransparentFramebuffer;
        if (_windowLeft.HasValue && _windowTop.HasValue)
        {
            windowOptions.Position = new Vector2D<int>(_windowLeft.Value, _windowTop.Value);
        }

        IPortableWindowActivationServiceRegistrar? sourceService = null;
        if (_options.IsPopupSurface && PortablePresentationSource != null)
            PortableWpfServiceRegistry.TryGetWindowActivationService(
                PortableWpfServiceKey.PresentationFramework, out sourceService);
        var popupOwner = _options.SharedRenderDeviceOwner;
        bool createdOwnedCocoa = false;
        _nativeWindowThreadId = Environment.CurrentManagedThreadId;
        _window = WpfPopupWindowFactory.Create(_options.IsPopupSurface,
            PortablePresentationSource != null,
            popupOwner?.NativeWindowHandle ?? global::ProGPU.Backend.NativeWindowHandle.Empty,
            sourceService,
            () => Window.Create(windowOptions),
            () =>
            {
                createdOwnedCocoa = true;
                return NativePopupWindow.CreateOwnedCocoaWindow(
                    popupOwner?._window ?? throw new InvalidOperationException("The popup owner has no native window."),
                    windowOptions);
            });
        _dpiWindowHintsConfigured = !createdOwnedCocoa && SilkNetGlfwDpiService.TryConfigureDpiWindowHints();
        _windowController = new SilkWindowController(_window);
        _windowController.SetIsPopup(_options.IsPopupSurface);
        ApplyWindowBorderToController();
        _hasNativeWindowCloseStarted = false;
        _window.Load += OnLoad;
        _window.Update += OnUpdate;
        _window.Render += OnRender;
        _window.Resize += OnResize;
        _window.FramebufferResize += OnFramebufferResize;
        _window.Closing += OnClosing;
        if (createdOwnedCocoa)
            BindOwnedPopupInputGate(_window, _windowController.SetInputAllowed);
    }

    private void OnLoad()
    {
        AttachNativeDpiService();
        _windowController?.Attach();
        if (OperatingSystem.IsWindows() && _options.Win32ShowInTaskbar is bool taskbarVisible)
        {
            if (_windowController?.Handle.Kind != NativeWindowKind.Win32)
                throw new PlatformNotSupportedException("The source host has no actual Win32 window.");
            // Retain ownership before any fallible native setup; host retirement
            // releases a created hidden owner only after native child destruction.
            _win32TaskbarPolicy ??= new WpfWin32TaskbarPolicy(new Win32WpfTaskbarOperations(_windowController.Handle));
            _win32TaskbarPolicy.Apply(taskbarVisible);
        }
        if (OperatingSystem.IsMacOS() && _options.TransparentFramebuffer &&
            _windowController?.SetBackdrop(NativeWindowBackdrop.Transparent) != true)
        {
            throw new InvalidOperationException(
                "The native window did not accept a transparent backdrop.");
        }
        if (_modalInputRegistration != null)
            SetNativeInputAllowed(_nativeInputAllowed);
        ApplyWindowIcon();
        ReleaseUnusedClientGraphicsContext();
        EnsureCompositionTargetLoaded();
    }

    private void ReleaseUnusedClientGraphicsContext()
    {
        if (!SilkNetGlfwPlatformSelector.RequiresClientApiForTransparentFramebuffer(
                _options.TransparentFramebuffer))
        {
            return;
        }

        // Transparent-framebuffer windows ask GLFW for a client API so its X11 backend picks a
        // visual with an alpha channel, and GLFW makes that context current on this thread.
        // WebGPU owns presentation and never uses it, but wgpu's GLES backend releases the
        // thread's current context while creating a surface - eglMakeCurrent(display, NULL,
        // NULL, NULL) - and Mesa answers EGL_BAD_ACCESS when that context is GLFW's rather than
        // wgpu's, aborting the process from native code.
        try
        {
            _window?.GLContext?.Clear();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "The unused client graphics context could not be released before WebGPU surface creation.",
                exception);
        }
    }

    private bool EnsureCompositionTargetLoaded()
    {
        if (_isDisposed || _hasNativeWindowCloseStarted || _acceptedCloseTarget != null)
        {
            return false;
        }

        if (_isLoadingCompositionTarget)
        {
            TraceNativeLoop("composition target load deferred during reentrant initialization");
            return false;
        }

        if (_target != null)
        {
            if (!_target.Context.IsDeviceLost)
            {
                return true;
            }
            // Never release an acquired target or native scene during its frame.
            // A notification only schedules work; this boundary owns rebuilding.
            if (_isRendering)
            {
                return false;
            }
            _deviceRecoveryClearColor = _target.Compositor.ClearColor;
            _hasPendingDeviceRecovery = true;
            DisposeTarget();
            _forceFullWpfReplay = true;
        }

        if (_window == null)
        {
            return false;
        }

        if (!CanCreateNativeRenderSurface(_window))
        {
            return false;
        }

        _isLoadingCompositionTarget = true;
        try
        {
            IWindow window = _window;
            WgpuContext? sharedDeviceContext = null;
            if (_options.SharedRenderDeviceOwner is { } owner)
            {
                if (!owner.EnsureCompositionTargetLoaded() ||
                    owner._target is not { } ownerTarget ||
                    ownerTarget.Context.IsDeviceLost)
                {
                    RequestPresentationRetryAndWakeNativeLoop();
                    return false;
                }
                sharedDeviceContext = ownerTarget.Context;
            }
            ProGpuWpfCompositionTarget target = CreateCompositionTargetForWindow(
                window, sharedDeviceContext);
            target.CacheRasterMonitors = () => PlatformServices.Monitors;
            NativeCompositor? nativeMilCompositor = null;
            WpfNativeMilCompilationSession? nativeMilSession = null;
            WpfBitmapCacheRasterPolicySource? nativeCacheRasterPolicySource = null;
            try
            {
                if (_options.TransparentFramebuffer)
                {
                    target.Compositor.ClearColor = System.Numerics.Vector4.Zero;
                }
                if (_hasPendingDeviceRecovery)
                {
                    target.Compositor.ClearColor = _deviceRecoveryClearColor;
                }
                if (RendererMode == ProGpuWpfRendererMode.NativeMilWgpu)
                {
                    nativeMilCompositor = new NativeCompositor(
                        target.Context,
                        target.Context.SwapChainFormat);
                    NativeCompositor ownedCompositor = nativeMilCompositor;
                    nativeCacheRasterPolicySource = new WpfBitmapCacheRasterPolicySource(
                        target.Context, () => PlatformServices.Monitors, () =>
                        {
                            var limits = ownedCompositor.GetCacheRasterLimits();
                            return (limits.MaximumTextureWidth, limits.MaximumTextureHeight);
                        });
                    nativeMilSession = new WpfNativeMilCompilationSession(
                        NativeMilBackend.WgpuNative,
                        new WpfNativeMilSceneCompiler(nativeCacheRasterPolicySource.CaptureFrame));
                }
            }
            catch
            {
                nativeMilSession?.Dispose();
                nativeMilCompositor?.Dispose();
                target.Dispose();
                throw;
            }

            if (_isDisposed || _hasNativeWindowCloseStarted || !ReferenceEquals(window, _window))
            {
                nativeMilSession?.Dispose();
                nativeMilCompositor?.Dispose();
                target.Dispose();
                return false;
            }

            _target = target;
            _nativeMilCompositor = nativeMilCompositor;
            _nativeMilSession = nativeMilSession;
            _nativeCacheRasterPolicySource = nativeCacheRasterPolicySource;
            target.RenderInvalidated += OnCompositionTargetRenderInvalidated;
            WgpuContext.OnWebGpuDeviceLost += OnRenderDeviceLost;
            target.Context.VSync = _options.VSync;
            ApplyWindowRegionToCompositionTarget();
            if (!CanFinishCompositionTargetLoad(target, window))
            {
                DisposeTarget();
                return false;
            }

            AttachInputService();
            if (!CanFinishCompositionTargetLoad(target, window))
            {
                DisposeTarget();
                return false;
            }

            AttachDragDropService();
            AttachWindowEventService();
            if (!CanFinishCompositionTargetLoad(target, window))
            {
                DisposeTarget();
                return false;
            }

            SynchronizePortablePresentationSourceGeometry();
            if (Left is int nativeLogicalLeft && Top is int nativeLogicalTop)
            {
                UpdatePortablePresentationSourceClientOrigin(nativeLogicalLeft, nativeLogicalTop);
            }
            if (_hasPendingDeviceRecovery)
            {
                Interlocked.Increment(ref _renderDeviceRecoveryCount);
                RenderDeviceRecreated?.Invoke(this, EventArgs.Empty);
                if (!CanFinishCompositionTargetLoad(target, window))
                {
                    DisposeTarget();
                    return false;
                }
                _hasPendingDeviceRecovery = false;
            }
            RequestRenderAndWakeNativeLoop();
            return true;
        }
        catch (WgpuDeviceLostException) when (
            _target?.Context.IsDeviceLost == true ||
            _options.SharedRenderDeviceOwner?._target?.Context.IsDeviceLost == true)
        {
            DisposeTarget();
            RequestPresentationRetryAndWakeNativeLoop();
            return false;
        }
        catch
        {
            DisposeTarget();
            throw;
        }
        finally
        {
            _isLoadingCompositionTarget = false;
        }
    }

    private ProGpuWpfCompositionTarget CreateCompositionTargetForWindow(
        IWindow window, WgpuContext? explicitDeviceOwner)
    {
        // Popup hosts resolve their current owner immediately before target creation, including
        // after device recovery. Only independent top-level hosts use the process device.
        bool usesProcessRenderDevice =
            _options.SharedRenderDeviceOwner == null &&
            ProGpuWpfRenderDeviceSharing.IsEnabled;
        WgpuContext? deviceOwner = usesProcessRenderDevice
            ? ProGpuWpfRenderDeviceSharing.TryGetDeviceOwnerContext()
            : explicitDeviceOwner;

        ProGpuWpfCompositionTarget? target = null;
        while (deviceOwner != null)
        {
            try
            {
                target = ProGpuWpfCompositionTarget.CreateForWindow(
                    window,
                    deviceOwner,
                    _options.CompositorOptions,
                    _options.NativeBackendOptions,
                    _options.Dx12CompilerOptions);
            }
            catch (InvalidOperationException) when (
                usesProcessRenderDevice && (deviceOwner.IsDisposed || deviceOwner.IsDeviceLost))
            {
                // Selection raced a retiring device. Try another existing owner before creating
                // a new device; unrelated surface/initialization errors remain authoritative.
                ProGpuWpfRenderDeviceSharing.RetireDeviceOwnerContext(deviceOwner);
                deviceOwner = ProGpuWpfRenderDeviceSharing.TryGetDeviceOwnerContext();
            }

            if (target != null)
                break;
        }

        _usesSharedRenderDevice = target != null;
        target ??= ProGpuWpfCompositionTarget.CreateForWindow(
            window,
            sharedDeviceContext: null,
            _options.CompositorOptions,
            _options.NativeBackendOptions,
            _options.Dx12CompilerOptions);
        if (usesProcessRenderDevice)
        {
            ProGpuWpfRenderDeviceSharing.RegisterDeviceOwnerContext(target.Context);
        }

        return target;
    }

    private bool CanFinishCompositionTargetLoad(ProGpuWpfCompositionTarget target, IWindow window)
    {
        return !_isDisposed &&
            !_hasNativeWindowCloseStarted &&
            !target.Context.IsDeviceLost &&
            ReferenceEquals(window, _window) &&
            ReferenceEquals(target, _target);
    }

    private static bool CanCreateNativeRenderSurface(IWindow window)
    {
        if (window is not IView view || view.Handle == IntPtr.Zero)
        {
            return false;
        }

        return window is INativeWindowSource { Native: not null };
    }

    private void OnResize(Vector2D<int> size)
    {
        TraceResizeCheckpoint(ProGpuWpfResizeStage.NativeResizeEntered, size.X, size.Y);
        if (_window == null)
        {
            UpdateClientSizeFromNativeResize(size);
        }
        else
        {
            var framebufferSize = _window.FramebufferSize;
            WpfDeviceScale contentScale = ResolveCurrentWindowContentScale();
            UpdateClientSizeFromNativeResize(
                size,
                framebufferSize,
                contentScale,
                UsesMonitorScaledWindowCoordinates());
        }

        if (_target == null || _window == null)
        {
            RequestRenderAndWakeNativeLoop();
            TraceResizeCheckpoint(ProGpuWpfResizeStage.NativeResizeReturned, size.X, size.Y);
            return;
        }

        var geometry = ResolveCurrentRenderSurfaceGeometry();
        SynchronizePortablePresentationSourceGeometry(geometry);
        // Configuration belongs to OnRender, before surface acquisition. A
        // native resize callback may be nested inside a setter or presentation;
        // it must not reconfigure an acquired surface or configure twice for
        // the framebuffer/client-size notifications of one native resize.
        _target.SceneRootVisual.Invalidate();
        _target.RootVisual.Invalidate();
        RequestRenderAndWakeNativeLoop();
        TraceResizeCheckpoint(ProGpuWpfResizeStage.NativeResizeReturned, size.X, size.Y);
    }

    private void OnFramebufferResize(Vector2D<int> size)
    {
        TraceResizeCheckpoint(ProGpuWpfResizeStage.FramebufferResizeEntered, size.X, size.Y);
        if (size.X <= 0 || size.Y <= 0 || _window == null || _isDisposed || _isRenderingLiveResize)
        {
            TraceResizeCheckpoint(ProGpuWpfResizeStage.FramebufferResizeSkipped, size.X, size.Y);
            return;
        }

        _isRenderingLiveResize = true;
        try
        {
            // Always retain current source geometry. Only native interactive
            // tracking needs an inline frame while the owner event loop cannot
            // advance; programmatic changes use its next render opportunity.
            OnResize(_window.Size);
            if (RendererMode == ProGpuWpfRendererMode.NativeMilWgpu && _wpfRootVisual == null)
            {
                // First Show can deliver a Win32 framebuffer callback while the
                // presentation source is still attaching its root. OnResize has
                // retained the new geometry and queued a frame; the bridge will
                // publish the typed root before that frame is rendered.
                TraceResizeCheckpoint(ProGpuWpfResizeStage.FramebufferSourceUnavailable, size.X, size.Y);
                return;
            }
            if (!ProGpuWpfResizePolicy.ShouldRenderInline(
                    _isRendering,
                    _nativeSizeAssignmentDepth != 0,
                    OperatingSystem.IsWindows(),
                    _windowController?.IsInteractiveMoveResize == true))
            {
                TraceResizeCheckpoint(ProGpuWpfResizeStage.FramebufferRenderDeferred, size.X, size.Y);
                return;
            }
            TraceResizeCheckpoint(ProGpuWpfResizeStage.FramebufferRenderEntering, size.X, size.Y);
            OnRender(0d);
            TraceResizeCheckpoint(ProGpuWpfResizeStage.FramebufferRenderReturned, size.X, size.Y);
        }
        finally
        {
            _isRenderingLiveResize = false;
        }
        TraceResizeCheckpoint(ProGpuWpfResizeStage.FramebufferResizeReturned, size.X, size.Y);
    }

    private void AttachNativeDpiService()
    {
        DetachNativeDpiService();
        if (_window == null || _isDisposed)
        {
            return;
        }

        if (SilkNetGlfwDpiService.TryGetWindowContentScale(_window, out WpfDeviceScale scale))
        {
            CacheNativeWindowContentScale(scale);
        }

        _nativeDpiSubscription = SilkNetGlfwDpiService.TrySubscribeToWindowContentScale(
            _window,
            OnNativeWindowContentScaleChanged);
    }

    private void DetachNativeDpiService()
    {
        _nativeDpiSubscription?.Dispose();
        _nativeDpiSubscription = null;
        _hasPendingNativeDpiChange = false;
        _nativeWindowContentScaleX = double.NaN;
        _nativeWindowContentScaleY = double.NaN;
    }

    private void OnNativeWindowContentScaleChanged(WpfDeviceScale scale)
    {
        if (_isDisposed)
        {
            return;
        }

        CacheNativeWindowContentScale(scale);
        _hasPendingNativeDpiChange = true;
        RequestRenderAndWakeNativeLoop();
    }

    private void CacheNativeWindowContentScale(WpfDeviceScale scale)
    {
        _nativeWindowContentScaleX = scale.X;
        _nativeWindowContentScaleY = scale.Y;
    }

    private void ProcessPendingNativeDpiChange()
    {
        if (!_hasPendingNativeDpiChange || _window == null || _isDisposed)
        {
            return;
        }

        _hasPendingNativeDpiChange = false;
        OnResize(_window.Size);
    }

    private void OnUpdate(double deltaSeconds)
    {
        if (_isDisposed)
        {
            DisposeDeferredNativeWindowIfNeeded();
            return;
        }

        ProcessPendingNativeDpiChange();
        TryProcessDispatcherWorkWakeup();
        UpdateTick?.Invoke(this, EventArgs.Empty);
        DisposeDeferredNativeWindowIfNeeded();
    }

    private void OnRender(double deltaSeconds)
    {
        if (_isRendering)
        {
            return;
        }

        if (!EnsureCompositionTargetLoaded())
        {
            return;
        }

        ProGpuWpfCompositionTarget frameTarget = _target!;
        IWindow? frameWindow = _window;
        Exception? renderFailure = null;
        _isRendering = true;
        try
        {
            TraceNativeLoop(s_traceNativeLoop, $"render callback entering: {CreateNativeLoopTraceState()}");
            if (!CanContinueRenderFrame(frameTarget, frameWindow))
            {
                return;
            }

            if (_target == null || _window == null || _target.Context.Surface == null)
            {
                ProcessDispatcherQueueCore();
                return;
            }

            // Consume the request that entered this render callback before WPF
            // processes its dispatcher queue. MediaContext can schedule the next
            // animation tick while that queue is being drained; consuming at the
            // end would incorrectly discard that future request.
            bool currentRequestRequiresPresentation = ConsumeScheduledRenderRequest();

            var geometry = ResolveCurrentRenderSurfaceGeometry();
            SynchronizePortablePresentationSourceGeometry(geometry);
            if (!CanContinueRenderFrame(frameTarget, frameWindow)) return;
            bool skipNativeMilColdStartDispatcher =
                RendererMode == ProGpuWpfRendererMode.NativeMilWgpu &&
                !HasPresentedFrame;
            if (!skipNativeMilColdStartDispatcher)
            {
                ProcessDispatcherQueueCore();
            }
            else
            {
                // The typed retained root is already complete enough for its
                // initial native MIL snapshot. Process self-rescheduling WPF
                // callbacks after that first frame is visible.
                TraceNativeLoop(s_traceNativeLoop,
                    $"native MIL cold-start dispatcher deferred: {CreateNativeLoopTraceState()}");
            }
            TraceNativeLoop(s_traceNativeLoop, $"render dispatcher drained: {CreateNativeLoopTraceState()}");

            if (!CanContinueRenderFrame(frameTarget, frameWindow) || _target!.Context.Surface == null)
            {
                return;
            }

            geometry = ResolveCurrentRenderSurfaceGeometry();
            SynchronizePortablePresentationSourceGeometry(geometry);
            if (!CanContinueRenderFrame(frameTarget, frameWindow)) return;
            var pixelWidth = geometry.PixelWidth;
            var pixelHeight = geometry.PixelHeight;
            var logicalWidth = geometry.LogicalWidth;
            var logicalHeight = geometry.LogicalHeight;
            var dpiScaleX = geometry.DpiScaleX;
            var dpiScaleY = geometry.DpiScaleY;
            var dpiScale = geometry.DpiScale;
            var viewportX = geometry.ViewportX;
            var viewportY = geometry.ViewportY;
            var viewportWidth = ResolveGeometryViewportDimension(geometry.ViewportWidth, pixelWidth);
            var viewportHeight = ResolveGeometryViewportDimension(geometry.ViewportHeight, pixelHeight);
            _target.DetectWpfSourceChanges();
            if (!CanContinueRenderFrame(frameTarget, frameWindow)) return;
            var frameState = CaptureFrameState(
                _target,
                logicalWidth,
                logicalHeight,
                pixelWidth,
                pixelHeight,
                dpiScale);

            if (!ShouldRenderFrame(frameState, currentRequestRequiresPresentation))
            {
                SkippedFrameCount++;
                return;
            }

            if (_target.Context.IsDeviceLost)
            {
                RequestPresentationRetryAndWakeNativeLoop();
                return;
            }
            TraceResizeCheckpoint(ProGpuWpfResizeStage.SwapChainConfigureEntering, pixelWidth, pixelHeight);
            TraceNativeLoop(s_traceNativeLoop, $"swapchain configure entering: pixels={pixelWidth}x{pixelHeight}, {CreateNativeLoopTraceState()}");
            // A busy native queue must not keep this event thread inside a
            // synchronous surface drain. Preserve the presentation request until
            // actual completion permits configuration and texture acquisition.
            if (!_target.Context.TryReconfigureIfNeeded(pixelWidth, pixelHeight, waitForNativeCompletion: false))
            {
                TraceNativeLoop(s_traceNativeLoop, $"swapchain configure pending: {CreateNativeLoopTraceState()}");
                TraceResizeCheckpoint(ProGpuWpfResizeStage.SwapChainConfigureRejected, pixelWidth, pixelHeight);
                RequestPresentationRetryAndWakeNativeLoop();
                return;
            }
            TraceResizeCheckpoint(ProGpuWpfResizeStage.SwapChainConfigureReturned, pixelWidth, pixelHeight);
            TraceNativeLoop(s_traceNativeLoop, $"swapchain configure returned: {CreateNativeLoopTraceState()}");

            if (RendererMode == ProGpuWpfRendererMode.NativeMilWgpu)
            {
                TraceNativeLoop(s_traceNativeLoop, $"native MIL render entering: {CreateNativeLoopTraceState()}");
                if (RenderNativeMilFrame(
                        pixelWidth,
                        pixelHeight,
                        viewportX,
                        viewportY,
                        viewportWidth,
                        viewportHeight,
                        dpiScaleX,
                        dpiScaleY))
                {
                    RecordPresentedFrame(CaptureFrameState(
                        _target,
                        logicalWidth,
                        logicalHeight,
                        pixelWidth,
                        pixelHeight,
                        dpiScale));
                    RecordNativePerformanceSnapshot(_pendingNativeMilPerformance);
                    TraceRenderSurfaceGeometryIfRequested(geometry);
                }
                TraceNativeLoop(s_traceNativeLoop, $"native MIL render leaving: {CreateNativeLoopTraceState()}");
                return;
            }

            object? wpfRootVisual = _wpfRootVisual;
            var shaderTargetFrame = new WpfShaderEffectTargetFrame(logicalWidth, logicalHeight,
                pixelWidth, pixelHeight, new ProGpuRenderTargetViewport(
                    viewportX, viewportY, viewportWidth, viewportHeight));
            var activeWpfImageSourceAdapter = _target.CreateFrameImageSourceAdapter(
                WpfImageSourceAdapter, (float)dpiScale, shaderTargetFrame);
            var forceFullWpfReplay = _forceFullWpfReplay;
            var shouldReplayWpfRootVisual = wpfRootVisual != null &&
                (forceFullWpfReplay || _target.ShouldReplayVisualSubtree(wpfRootVisual));
            IReadOnlyList<WpfRetainedVisualBranchReplayTarget> dirtyBranchReplayTargets = Array.Empty<WpfRetainedVisualBranchReplayTarget>();
            var canReplayDirtyWpfBranches = wpfRootVisual != null &&
                shouldReplayWpfRootVisual &&
                !_options.IncludePortablePopupRootsInWpfReplay &&
                !forceFullWpfReplay &&
                _target.TryPrepareDirtyRetainedVisualBranchReplayTargets(
                    wpfRootVisual,
                    activeWpfImageSourceAdapter,
                    out dirtyBranchReplayTargets);
            if (!CanContinueRenderFrame(frameTarget, frameWindow)) return;
            var clearRetainedWpfVisualRoot = wpfRootVisual == null ||
                (shouldReplayWpfRootVisual && !canReplayDirtyWpfBranches);
            var drawingFrame = _target.BeginDrawingFrame(
                viewportWidth,
                viewportHeight,
                clearRetainedWpfVisualRoot,
                logicalWidth,
                logicalHeight,
                dpiScaleX,
                dpiScaleY);

            bool replayedDirtyBranchesOnly = false;
            using (IDisposable? renderDataSinkProviderRegistration = RegisterRenderDataSinkProvider(drawingFrame, activeWpfImageSourceAdapter))
            {
                if (!CanContinueRenderFrame(frameTarget, frameWindow)) return;
                var args = new ProGpuWpfFrameEventArgs(
                    drawingContext: null,
                    pixelWidth,
                    pixelHeight,
                    deltaSeconds,
                    dpiScale,
                    drawingFrame);

                if (wpfRootVisual != null)
                {
                    if (shouldReplayWpfRootVisual)
                    {
                        if (canReplayDirtyWpfBranches &&
                            _target.TryReplayDirtyRetainedVisualBranches(
                                wpfRootVisual,
                                drawingFrame,
                                dirtyBranchReplayTargets,
                                WpfResourceResolver,
                                activeWpfImageSourceAdapter,
                                out var branchReplayResult))
                        {
                            LastVisualReplayResult = branchReplayResult;
                            RetainedWpfBranchReplayCount++;
                            replayedDirtyBranchesOnly = true;
                        }
                        else
                        {
                            using var sink = new ProGpuRetainedCompositionCommandSink(
                                drawingFrame,
                                _target.Context,
                                _target.Viewport3DTextureCache);
                            LastVisualReplayResult = _target.ReplayVisualSubtreeTracked(
                                wpfRootVisual,
                                sink,
                                WpfResourceResolver,
                                activeWpfImageSourceAdapter,
                                _options.IncludePortablePopupRootsInWpfReplay);
                        }
                    }
                    else
                    {
                        RetainedWpfReplaySkipCount++;
                    }

                    _forceFullWpfReplay = false;
                }
                else
                {
                    _target.WpfInvalidationTracker.Detach();
                    LastVisualReplayResult = default;
                    _forceFullWpfReplay = false;
                }

                if (!CanContinueRenderFrame(frameTarget, frameWindow)) return;

                if (WpfDraw != null)
                {
                    using var sourceDrawingContext = drawingFrame.OpenCompositionDrawingContext(activeWpfImageSourceAdapter);
                    InvokeSourceDraw(sourceDrawingContext, args);
                }
                else
                {
                    LastSourceDrawingResult = default;
                }

                if (!CanContinueRenderFrame(frameTarget, frameWindow)) return;

                if (_portablePopupBridges.Count > 0)
                {
                    LastVisualReplayResult = AddWpfVisualReplayResults(
                        LastVisualReplayResult,
                        ReplayPortablePopups(
                            _target,
                            drawingFrame,
                            activeWpfImageSourceAdapter));
                }

                if (!CanContinueRenderFrame(frameTarget, frameWindow)) return;

                if (Draw != null)
                {
                    using var drawingContext = drawingFrame.OpenDrawingContext();
                    var drawArgs = new ProGpuWpfFrameEventArgs(
                        drawingContext,
                        pixelWidth,
                        pixelHeight,
                        deltaSeconds,
                        dpiScale,
                        drawingFrame);
                    Draw.Invoke(drawingContext, drawArgs);
                    if (!CanContinueRenderFrame(frameTarget, frameWindow)) return;
                    Render?.Invoke(this, drawArgs);
                }
                else
                {
                    Render?.Invoke(this, args);
                }
            }

            bool allowRetainedDamage = Draw == null && WpfDraw == null && Render == null && _portablePopupBridges.Count == 0;
            _frameUseRetainedTarget = allowRetainedDamage;
            _frameUseRetainedDamageRects = allowRetainedDamage && replayedDirtyBranchesOnly;
            if (!CanContinueRenderFrame(frameTarget, frameWindow)) return;
            if (Present(
                    logicalWidth,
                    logicalHeight,
                    pixelWidth,
                    pixelHeight,
                    viewportX,
                    viewportY,
                    viewportWidth,
                    viewportHeight,
                    dpiScale))
            {
                RecordPresentedFrame(CaptureFrameState(
                    _target,
                    logicalWidth,
                    logicalHeight,
                    pixelWidth,
                    pixelHeight,
                    dpiScale));
                TraceRenderSurfaceGeometryIfRequested(geometry);
            }
        }
        catch (WgpuDeviceLostException) when (_target?.Context.IsDeviceLost == true)
        {
            RequestPresentationRetryAndWakeNativeLoop();
        }
        catch (NativeRendererException error) when (
            error.Status == NativeRendererStatus.DeviceLost &&
            RendererMode == ProGpuWpfRendererMode.NativeMilWgpu && _target != null)
        {
            _target.Context.ReportDeviceLost(DeviceLostReason.Unknown, error.Message);
            RequestPresentationRetryAndWakeNativeLoop();
        }
        catch (Exception error)
        {
            renderFailure = error;
            throw;
        }
        finally
        {
            _isRendering = false;
            try { DisposeAcceptedCloseTargetIfNeeded(); }
            catch (Exception) when (renderFailure != null)
            {
                // Preserve the frame failure; the exact failed target stays
                // owned by the creating-thread retry queue.
            }
            TraceNativeLoop(s_traceNativeLoop, $"render callback leaving: {CreateNativeLoopTraceState()}");
        }
    }

    private bool CanContinueRenderFrame(ProGpuWpfCompositionTarget target, IWindow? window) =>
        !_isDisposed && !_hasNativeWindowCloseStarted &&
        ReferenceEquals(_target, target) && ReferenceEquals(_window, window) &&
        !ReferenceEquals(_acceptedCloseTarget, target);

    private bool Present(
        uint logicalWidth,
        uint logicalHeight,
        uint pixelWidth,
        uint pixelHeight,
        uint viewportX,
        uint viewportY,
        uint viewportWidth,
        uint viewportHeight,
        double dpiScale)
    {
        if (_target == null)
        {
            return false;
        }

        var surfaceTexture = new SurfaceTexture();
        _target.Context.Wgpu.SurfaceGetCurrentTexture(_target.Context.Surface, &surfaceTexture);

        if (surfaceTexture.Status != SurfaceGetCurrentTextureStatus.Success)
        {
            if (surfaceTexture.Texture != null)
            {
                _target.Context.Wgpu.TextureRelease(surfaceTexture.Texture);
            }
            HandleSurfaceAcquisitionFailure(_target.Context, surfaceTexture.Status);
            return false;
        }

        if (surfaceTexture.Texture == null)
        {
            throw new InvalidOperationException(
                "WebGPU reported successful surface acquisition without a texture.");
        }

        var viewDescriptor = new TextureViewDescriptor
        {
            Format = _target.Context.SwapChainFormat,
            Dimension = TextureViewDimension.Dimension2D,
            BaseMipLevel = 0,
            MipLevelCount = 1,
            BaseArrayLayer = 0,
            ArrayLayerCount = 1,
            Aspect = TextureAspect.All
        };

        var targetView = _target.Context.Wgpu.TextureCreateView(surfaceTexture.Texture, &viewDescriptor);
        try
        {
            if (targetView == null)
            {
                RequestPresentationRetryAndWakeNativeLoop();
                return false;
            }
            var viewport = new ProGpuRenderTargetViewport(
                viewportX,
                viewportY,
                ResolveGeometryViewportDimension(viewportWidth, pixelWidth),
                ResolveGeometryViewportDimension(viewportHeight, pixelHeight));
            if (_frameUseRetainedTarget)
            {
                ReadOnlySpan<global::ProGPU.Scene.Rect> damageRects = _frameUseRetainedDamageRects
                    ? _target.LastDirtyBranchDamageRects
                    : ReadOnlySpan<global::ProGPU.Scene.Rect>.Empty;
                _target.RenderRetained(
                    logicalWidth,
                    logicalHeight,
                    pixelWidth,
                    pixelHeight,
                    viewport,
                    (float)dpiScale,
                    targetView,
                    damageRects,
                    forceFullRedraw: damageRects.IsEmpty);
            }
            else
            {
                _target.Render(
                    logicalWidth,
                    logicalHeight,
                    pixelWidth,
                    pixelHeight,
                    viewport,
                    (float)dpiScale,
                    targetView);
            }
            _target.Context.Wgpu.SurfacePresent(_target.Context.Surface);
            return true;
        }
        finally
        {
            if (targetView != null)
            {
                _target.Context.Wgpu.TextureViewRelease(targetView);
            }
            if (surfaceTexture.Texture != null)
            {
                _target.Context.Wgpu.TextureRelease(surfaceTexture.Texture);
            }
        }
    }

    private bool RenderNativeMilFrame(
        uint pixelWidth,
        uint pixelHeight,
        uint viewportX,
        uint viewportY,
        uint viewportWidth,
        uint viewportHeight,
        double dpiScaleX,
        double dpiScaleY)
    {
        long frameStarted = Stopwatch.GetTimestamp();
        if (_target == null || _nativeMilCompositor == null ||
            _nativeMilSession == null)
        {
            throw new InvalidOperationException(
                "The native MIL renderer was selected but its typed compositor session is unavailable.");
        }
        ProGpuWpfCompositionTarget frameTarget = _target;
        IWindow? frameWindow = _window;
        object rootVisual = _wpfRootVisual ?? throw new InvalidOperationException(
            "The native MIL renderer requires a typed WPF root visual.");
        ValidateNativeMilManagedCallbacks();
        NativeScenePresentation presentation = ResolveNativeMilPresentation(
            viewportX,
            viewportY,
            viewportWidth,
            viewportHeight,
            pixelWidth,
            pixelHeight,
            dpiScaleX,
            dpiScaleY);

        _target.WpfInvalidationTracker.AttachIfChanged(rootVisual);
        if (!CanContinueRenderFrame(frameTarget, frameWindow)) return false;
        WpfBitmapCacheRasterPolicySource rasterPolicySource = _nativeCacheRasterPolicySource ??
            throw new InvalidOperationException("The native MIL source raster-policy owner is unavailable.");
        rasterPolicySource.BeginFrame();
        bool rasterPolicyChanged = _nativeMilSession.HasCacheRasterSamplers &&
            !_nativeMilSession.HasCacheRasterPolicy(rasterPolicySource.CaptureFrame());
        if (!CanContinueRenderFrame(frameTarget, frameWindow)) return false;
        bool update = rasterPolicyChanged || !_nativeMilSession.IsInitialized ||
            !ReferenceEquals(_nativeMilCompiledRootVisual, rootVisual) ||
            _nativeMilCompiledPixelWidth != pixelWidth ||
            _nativeMilCompiledPixelHeight != pixelHeight ||
            _nativeMilCompiledPopupVersion != _nativeMilPopupVersion ||
            _target.WpfInvalidationTracker.IsDirty ||
            _forceFullWpfReplay;
        double sourceUpdateMs = 0;
        if (update)
        {
            long updateStarted = Stopwatch.GetTimestamp();
            TraceNativeLoop("native MIL session update entering: " + CreateNativeLoopTraceState());
            Vector4 clear = _target.Compositor.ClearColor;
            _nativeMilPopupScratch.Clear();
            try
            {
                ulong popupVersion = _nativeMilPopupVersion;
                CaptureNativeMilPopupOverlays(_nativeMilPopupScratch);
                if (!CanContinueRenderFrame(frameTarget, frameWindow)) return false;
                LastNativeMilSessionUpdate = _nativeMilSession.Update(
                    rootVisual, pixelWidth, pixelHeight,
                    new NativeMilColor(clear.X, clear.Y, clear.Z, clear.W),
                    CollectionsMarshal.AsSpan(_nativeMilPopupScratch), _windowRegion);
                _nativeMilCompiledPopupVersion = popupVersion;
            }
            finally
            {
                // The compiler snapshots canonical resources synchronously. Do not
                // keep closed popup visual roots alive in frame scratch storage.
                _nativeMilPopupScratch.Clear();
            }
            if (!CanContinueRenderFrame(frameTarget, frameWindow)) return false;
            _nativeMilCompiledRootVisual = rootVisual;
            _nativeMilCompiledPixelWidth = pixelWidth;
            _nativeMilCompiledPixelHeight = pixelHeight;
            _target.WpfInvalidationTracker.ConsumeDirty();
            _forceFullWpfReplay = false;
            TraceNativeLoop("native MIL session update leaving: " + CreateNativeLoopTraceState());
            sourceUpdateMs = Stopwatch.GetElapsedTime(updateStarted).TotalMilliseconds;
        }

        ulong generation = NextNativeMilIdentity(ref _nativeMilGeneration);
        ulong requestSerial = NextNativeMilIdentity(
            ref _nativeMilRequestSerial);
        TraceNativeLoop("native MIL compile entering: " + CreateNativeLoopTraceState());
        long compileStarted = Stopwatch.GetTimestamp();
        WpfNativeMilSessionFrame frame = _nativeMilSession.CompileFrame(
            1,
            generation,
            GetMonotonicTimeNanoseconds(),
            requestSerial,
            dpiScaleX,
            dpiScaleY,
            NativeMilHitTestingEnabled ? NativeMilSceneBuildRequestFlags.HitTestIndex : NativeMilSceneBuildRequestFlags.None);
        double compileMs = Stopwatch.GetElapsedTime(compileStarted).TotalMilliseconds;
        LastNativeMilSessionFrame = frame;
        TraceNativeLoop("native MIL compile leaving: " + CreateNativeLoopTraceState());
        long installStarted = Stopwatch.GetTimestamp();
        BindNativeMilExternalImages(frame);
        if (!CanContinueRenderFrame(frameTarget, frameWindow)) return false;
        // Do not expose owners for a previous scene if install/presentation fails.
        NativeMilHitTestOwners = default;
        LastNativeMilSceneUpdateMetrics = _nativeMilCompositor.UpdateScene(
            frame.Scene.Stream);
        double installMs = Stopwatch.GetElapsedTime(installStarted).TotalMilliseconds;
        TraceNativeLoop("native MIL scene installed: " + CreateNativeLoopTraceState());

        bool presented = PresentNativeMil(
            _nativeMilCompositor,
            pixelWidth,
            pixelHeight,
            presentation,
            frame.Request.SceneId,
            frame.Request.Generation,
            _target.Compositor.ClearColor,
            out var presentationTimings);
        if (presented)
        {
            NativeMilHitTestOwners = _nativeMilCompositor.BindGpuHitTestOwners(
                frame.VisualOwners, frame.Request.SceneId, frame.Request.Generation);
            RequestNativeMilContinuationAndWakeNativeLoop(
                frame.Request,
                frame.Scene.BuildResult);
            NativeGpuMemorySnapshot? memory = null;
            double memoryMs = 0;
            if (EnableNativeMemoryDiagnostics)
            {
                long memoryStarted = Stopwatch.GetTimestamp();
                memory = _nativeMilCompositor.GetGpuMemorySnapshot();
                memoryMs = Stopwatch.GetElapsedTime(memoryStarted).TotalMilliseconds;
            }
            _pendingNativeMilPerformance = new(
                0,
                Stopwatch.GetElapsedTime(frameStarted).TotalMilliseconds,
                sourceUpdateMs,
                compileMs,
                installMs,
                presentationTimings.AcquireMs,
                presentationTimings.SubmissionMs,
                presentationTimings.PresentMs,
                update,
                LastNativeMilSceneUpdateMetrics,
                LastNativeMilFrameMetrics)
            {
                GpuMemory = memory,
                MemoryInventoryCpuTimeMs = memoryMs
            };
        }
        return presented;
    }

    private void BindNativeMilExternalImages(WpfNativeMilSessionFrame frame)
    {
        NativeCompositor compositor = _nativeMilCompositor ??
            throw new InvalidOperationException(
                "The native MIL compositor is unavailable.");
        WgpuContext context = _target?.Context ??
            throw new InvalidOperationException(
                "The native MIL target context is unavailable.");
        IReadOnlyList<WpfNativeMilMediaPlayerSource> mediaSources =
            frame.MediaPlayerSources;
        IReadOnlyList<WpfNativeMilBitmapExternalImageSource> bitmapSources =
            frame.BitmapExternalImageSources;
        IReadOnlyList<WpfNativeMilD3DImageSource> d3dImageSources =
            frame.D3DImageSources;
        int sourceCount = checked(
            mediaSources.Count + bitmapSources.Count +
            d3dImageSources.Count);
        var leases = new IProGpuTextureLease[sourceCount];
        var bindings = new NativeSceneExternalImageBinding[sourceCount];
        try
        {
            uint previousHandle = 0;
            int mediaIndex = 0;
            int bitmapIndex = 0;
            int d3dImageIndex = 0;
            for (int index = 0; index < sourceCount; ++index)
            {
                uint mediaHandle = mediaIndex < mediaSources.Count
                    ? mediaSources[mediaIndex].Handle
                    : uint.MaxValue;
                uint bitmapHandle = bitmapIndex < bitmapSources.Count
                    ? bitmapSources[bitmapIndex].Handle
                    : uint.MaxValue;
                uint d3dImageHandle = d3dImageIndex < d3dImageSources.Count
                    ? d3dImageSources[d3dImageIndex].Handle
                    : uint.MaxValue;
                uint handle;
                IProGpuTextureLeaseSource textureSource;
                if (bitmapHandle <= mediaHandle &&
                    bitmapHandle <= d3dImageHandle)
                {
                    WpfNativeMilBitmapExternalImageSource bitmap =
                        bitmapSources[bitmapIndex++];
                    handle = bitmap.Handle;
                    textureSource = bitmap.TextureSource;
                }
                else if (mediaHandle <= d3dImageHandle)
                {
                    WpfNativeMilMediaPlayerSource media =
                        mediaSources[mediaIndex++];
                    handle = media.Handle;
                    textureSource = media.TextureSource;
                }
                else
                {
                    WpfNativeMilD3DImageSource d3dImage =
                        d3dImageSources[d3dImageIndex++];
                    handle = d3dImage.Handle;
                    textureSource = d3dImage.TextureSource;
                }
                if (handle <= previousHandle)
                {
                    throw new InvalidOperationException(
                        "Native MIL external-image handles must be globally strictly increasing.");
                }
                previousHandle = handle;
                bool acquired = textureSource is
                    IProGpuContextTextureLeaseSource contextSource
                        ? contextSource.TryAcquireGpuTextureLease(
                            context,
                            out IProGpuTextureLease lease)
                        : textureSource.TryAcquireGpuTextureLease(
                            out lease);
                if (!acquired || lease is null)
                {
                    throw new InvalidOperationException(
                        $"Native MIL external-image handle {handle} has no current GPU texture lease.");
                }
                leases[index] = lease;
                bindings[index] = new NativeSceneExternalImageBinding(
                    checked((ulong)index + 1U),
                    frame.Request.Generation,
                    lease.Texture);
            }
            compositor.BindSceneExternalImages(bindings);
        }
        catch
        {
            DisposeNativeMilExternalImageLeases(leases);
            throw;
        }

        IProGpuTextureLease[] previous = _nativeMilExternalImageLeases;
        _nativeMilExternalImageLeases = leases;
        DisposeNativeMilExternalImageLeases(previous);
    }

    private static void DisposeNativeMilExternalImageLeases(
        IProGpuTextureLease[] leases)
    {
        foreach (IProGpuTextureLease? lease in leases)
        {
            lease?.Dispose();
        }
    }

    private bool PresentNativeMil(
        NativeCompositor compositor,
        uint pixelWidth,
        uint pixelHeight,
        NativeScenePresentation presentation,
        ulong sceneId,
        ulong generation,
        Vector4 clearColor,
        out (double AcquireMs, double SubmissionMs, double PresentMs) timings)
    {
        timings = default;
        if (_target == null)
        {
            return false;
        }

        var surfaceTexture = new SurfaceTexture();
        TraceNativeLoop("native MIL acquire entering: " + CreateNativeLoopTraceState());
        long acquireStarted = Stopwatch.GetTimestamp();
        _target.Context.Wgpu.SurfaceGetCurrentTexture(
            _target.Context.Surface,
            &surfaceTexture);
        double acquireMs = Stopwatch.GetElapsedTime(acquireStarted).TotalMilliseconds;
        TraceNativeLoop(
            $"native MIL acquire leaving: status={surfaceTexture.Status}, " +
            CreateNativeLoopTraceState());
        if (surfaceTexture.Status != SurfaceGetCurrentTextureStatus.Success)
        {
            if (surfaceTexture.Texture != null)
            {
                _target.Context.Wgpu.TextureRelease(surfaceTexture.Texture);
            }
            HandleSurfaceAcquisitionFailure(_target.Context, surfaceTexture.Status);
            return false;
        }

        if (surfaceTexture.Texture == null)
        {
            throw new InvalidOperationException(
                "WebGPU reported successful surface acquisition without a texture.");
        }

        var viewDescriptor = new TextureViewDescriptor
        {
            Format = _target.Context.SwapChainFormat,
            Dimension = TextureViewDimension.Dimension2D,
            BaseMipLevel = 0,
            MipLevelCount = 1,
            BaseArrayLayer = 0,
            ArrayLayerCount = 1,
            Aspect = TextureAspect.All
        };
        var targetView = _target.Context.Wgpu.TextureCreateView(
            surfaceTexture.Texture,
            &viewDescriptor);
        if (targetView == null)
        {
            _target.Context.Wgpu.TextureRelease(surfaceTexture.Texture);
            RequestPresentationRetryAndWakeNativeLoop();
            return false;
        }
        try
        {
            TraceNativeLoop("native MIL submission entering: " + CreateNativeLoopTraceState());
            long submissionStarted = Stopwatch.GetTimestamp();
            var nativeTarget = new NativeSceneExternalTarget(
                (nuint)targetView,
                pixelWidth,
                pixelHeight);
            LastNativeMilFrameMetrics = s_traceNativeLoop
                ? compositor.RenderSceneWithCpuStages(
                    nativeTarget, presentation, sceneId, generation, clearColor)
                : compositor.RenderScene(
                    nativeTarget, presentation, sceneId, generation, clearColor);
            double submissionMs = Stopwatch.GetElapsedTime(submissionStarted).TotalMilliseconds;
            TraceNativeLoop("native MIL submission leaving: " + CreateNativeLoopTraceState());
            long presentStarted = Stopwatch.GetTimestamp();
            _target.Context.Wgpu.SurfacePresent(_target.Context.Surface);
            timings = (acquireMs, submissionMs,
                Stopwatch.GetElapsedTime(presentStarted).TotalMilliseconds);
            TraceNativeLoop("native MIL present complete: " + CreateNativeLoopTraceState());
            if (s_traceNativeLoop)
            {
                NativeSceneFrameMetrics cpuStages = LastNativeMilFrameMetrics;
                string stageTimings = FormattableString.Invariant(
                    $"preflightMs={cpuStages.CpuPreflightNanoseconds / 1_000_000.0:0.###}, resourceMs={cpuStages.CpuResourceNanoseconds / 1_000_000.0:0.###}, encodeMs={cpuStages.CpuEncodeNanoseconds / 1_000_000.0:0.###}, flushMs={cpuStages.CpuFlushNanoseconds / 1_000_000.0:0.###}, finalizeMs={cpuStages.CpuFinalizeNanoseconds / 1_000_000.0:0.###}, totalMs={cpuStages.CpuTotalNanoseconds / 1_000_000.0:0.###}");
                string stageIdentity = FormattableString.Invariant(
                    $"scene={sceneId}, generation={generation}, commands={cpuStages.CommandCount}, draws={cpuStages.DrawCallCount}, submissions={cpuStages.SubmissionCount}, payloadHash={cpuStages.PayloadHash:x16}");
                TraceNativeLoop("native MIL CPU stages: " + stageIdentity + ", " + stageTimings);
            }
            return true;
        }
        finally
        {
            _target.Context.Wgpu.TextureViewRelease(targetView);
            _target.Context.Wgpu.TextureRelease(surfaceTexture.Texture);
        }
    }

    private void ValidateNativeMilManagedCallbacks()
    {
        if (Draw != null || WpfDraw != null || Render != null)
        {
            throw new NotSupportedException(
                "Native MIL mode does not mix managed drawing callbacks into the native semantic scene.");
        }
    }

    internal static NativeScenePresentation ResolveNativeMilPresentation(
        uint viewportX,
        uint viewportY,
        uint viewportWidth,
        uint viewportHeight,
        uint pixelWidth,
        uint pixelHeight,
        double dpiScaleX,
        double dpiScaleY)
    {
        float nativeDpiScaleX = (float)dpiScaleX;
        float nativeDpiScaleY = (float)dpiScaleY;
        if (pixelWidth == 0 || pixelHeight == 0 ||
            viewportWidth == 0 || viewportHeight == 0 ||
            viewportX >= pixelWidth || viewportY >= pixelHeight ||
            viewportWidth > pixelWidth - viewportX ||
            viewportHeight > pixelHeight - viewportY)
        {
            throw new ArgumentOutOfRangeException(
                nameof(viewportWidth),
                $"Native MIL presentation requires a nonempty in-bounds physical viewport " +
                $"(viewport={viewportWidth}x{viewportHeight}@{viewportX},{viewportY}, " +
                $"pixels={pixelWidth}x{pixelHeight}).");
        }
        if (!float.IsFinite(nativeDpiScaleX) || nativeDpiScaleX <= 0 ||
            !float.IsFinite(nativeDpiScaleY) || nativeDpiScaleY <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dpiScaleX),
                $"Native MIL presentation requires finite positive device axes " +
                $"(x={dpiScaleX:R}, y={dpiScaleY:R}).");
        }

        return new NativeScenePresentation(
            viewportX,
            viewportY,
            viewportWidth,
            viewportHeight,
            nativeDpiScaleX,
            nativeDpiScaleY);
    }

    private static ulong GetMonotonicTimeNanoseconds()
    {
        long timestamp = Stopwatch.GetTimestamp();
        return timestamp <= 0
            ? 1
            : (ulong)((UInt128)(ulong)timestamp * 1_000_000_000UL /
                (ulong)Stopwatch.Frequency);
    }

    private static ulong NextNativeMilIdentity(ref ulong value)
    {
        unchecked
        {
            ++value;
            if (value == 0)
            {
                ++value;
            }
            return value;
        }
    }

    private static void TraceRenderSurfaceGeometryIfRequested(RenderSurfaceGeometry geometry)
    {
        if (!s_traceRenderSurface)
        {
            return;
        }

        Console.WriteLine(
            "ProGPU WPF render surface: " +
            $"logical {geometry.LogicalWidth}x{geometry.LogicalHeight}, " +
            $"pixels {geometry.PixelWidth}x{geometry.PixelHeight}, " +
            $"viewport {ResolveGeometryViewportDimension(geometry.ViewportWidth, geometry.PixelWidth)}x{ResolveGeometryViewportDimension(geometry.ViewportHeight, geometry.PixelHeight)}@{geometry.ViewportX},{geometry.ViewportY}, " +
            $"dpi {geometry.DpiScale:0.###}");
    }

    private void TraceNativeLoop(string message)
    {
        if (!s_traceNativeLoop)
        {
            return;
        }

        Console.WriteLine("ProGPU WPF native loop: " + message +
            FormattableString.Invariant($", elapsedMs={Stopwatch.GetElapsedTime(s_nativeLoopTraceOrigin).TotalMilliseconds:0.000}"));
    }

    private void TraceNativeLoop(bool enabled,
        [InterpolatedStringHandlerArgument(nameof(enabled))] ref NativeLoopTraceMessage message)
    {
        if (enabled) TraceNativeLoop(message.GetFormattedText());
    }

    internal void TraceNativeActivation(string message)
    {
        TraceNativeLoop(s_traceNativeLoop, $"window={Title}, {message}");
    }

    private string CreateNativeLoopTraceState()
    {
        return $"host={GetHashCode():x}, disposed={_isDisposed}, closeStarted={_hasNativeWindowCloseStarted}, " +
            $"hostVisible={_isHostVisible}, hasWindow={_window != null}, " +
            $"ownerActivations={NativeLoopOwnerActivationCount}, ownerDoEvents={NativeLoopOwnerDoEventsCallCount}, " +
            $"ownerIterations={NativeLoopOwnerIterationCount}";
    }

    private WpfVisualReplayResult ReplayPortablePopups(
        ProGpuWpfCompositionTarget target,
        ProGpuWpfDrawingFrame drawingFrame,
        IWpfImageSourceAdapter? activeWpfImageSourceAdapter)
    {
        var result = default(WpfVisualReplayResult);
        for (int i = 0; i < _portablePopupBridges.Count; i++)
        {
            result = AddWpfVisualReplayResults(
                result,
                _portablePopupBridges[i].Replay(
                    target,
                    drawingFrame,
                    WpfResourceResolver,
                    activeWpfImageSourceAdapter));
        }

        return result;
    }

    private static WpfVisualReplayResult AddWpfVisualReplayResults(
        WpfVisualReplayResult left,
        WpfVisualReplayResult right)
    {
        return new WpfVisualReplayResult(
            left.VisualCount + right.VisualCount,
            left.ContentCount + right.ContentCount,
            left.ChildEdgeCount + right.ChildEdgeCount,
            left.UnsupportedContentCount + right.UnsupportedContentCount,
            left.UnsupportedVisualStateCount + right.UnsupportedVisualStateCount,
            new WpfMilDecodeResult(
                left.RenderData.RecordCount + right.RenderData.RecordCount,
                left.RenderData.AppliedCount + right.RenderData.AppliedCount,
                left.RenderData.SkippedCount + right.RenderData.SkippedCount,
                left.RenderData.UnsupportedCount + right.RenderData.UnsupportedCount));
    }

    internal static RenderSurfaceGeometry ResolveRenderSurfaceGeometry(
        int clientWidth,
        int clientHeight,
        Vector2D<int> framebufferSize,
        double monitorDpiScale)
    {
        return ResolveRenderSurfaceGeometry(
            clientWidth,
            clientHeight,
            framebufferSize,
            new WpfDeviceScale(monitorDpiScale, monitorDpiScale));
    }

    private static RenderSurfaceGeometry ResolveRenderSurfaceGeometry(
        int clientWidth,
        int clientHeight,
        Vector2D<int> framebufferSize,
        WpfDeviceScale contentScale)
    {
        var logicalWidth = (uint)Math.Max(1, clientWidth);
        var logicalHeight = (uint)Math.Max(1, clientHeight);
        var fallbackScaleX = NormalizeMonitorDpiScale(contentScale.X);
        var fallbackScaleY = NormalizeMonitorDpiScale(contentScale.Y);
        var pixelWidth = framebufferSize.X > 0
            ? (uint)framebufferSize.X
            : (uint)Math.Max(1, (int)Math.Ceiling(logicalWidth * fallbackScaleX));
        var pixelHeight = framebufferSize.Y > 0
            ? (uint)framebufferSize.Y
            : (uint)Math.Max(1, (int)Math.Ceiling(logicalHeight * fallbackScaleY));

        var dpiScaleX = pixelWidth / (double)logicalWidth;
        var dpiScaleY = pixelHeight / (double)logicalHeight;
        // Windows can publish a framebuffer one pixel short during a resize
        // while its content scale remains uniformly 2x. Keep the physical
        // extent, but do not manufacture anisotropic source/DPI transforms
        // from that integer rounding. Larger differences retain both ratios.
        if (Math.Abs(fallbackScaleX - fallbackScaleY) <= 0.000001 &&
            Math.Abs(pixelWidth - logicalWidth * fallbackScaleX) <= 1.0 &&
            Math.Abs(pixelHeight - logicalHeight * fallbackScaleY) <= 1.0 &&
            Math.Abs(dpiScaleX - fallbackScaleX) <= 0.02 &&
            Math.Abs(dpiScaleY - fallbackScaleY) <= 0.02)
        {
            dpiScaleX = fallbackScaleX;
            dpiScaleY = fallbackScaleY;
        }

        return new RenderSurfaceGeometry(
            logicalWidth,
            logicalHeight,
            pixelWidth,
            pixelHeight,
            dpiScaleX,
            dpiScaleY,
            (dpiScaleX + dpiScaleY) / 2.0,
            ViewportWidth: pixelWidth,
            ViewportHeight: pixelHeight);
    }

    private RenderSurfaceGeometry ResolveCurrentRenderSurfaceGeometry()
    {
        RenderSurfaceGeometry geometry;
        var cachedLogicalClientWidth = GetCachedLogicalClientWidth();
        var cachedLogicalClientHeight = GetCachedLogicalClientHeight();
        if (_window == null)
        {
            geometry = ResolveRenderSurfaceGeometry(
                cachedLogicalClientWidth,
                cachedLogicalClientHeight,
                new Vector2D<int>(cachedLogicalClientWidth, cachedLogicalClientHeight),
                1.0);
            LastResolvedRenderSurfaceGeometry = geometry;
            return geometry;
        }

        var clientSize = _window.Size;
        var framebufferSize = _window.FramebufferSize;
        WpfDeviceScale contentScale = ResolveCurrentWindowContentScale();
        var logicalSize = ResolveLogicalClientSize(
            clientSize,
            framebufferSize,
            cachedLogicalClientWidth,
            cachedLogicalClientHeight,
            contentScale,
            UsesMonitorScaledWindowCoordinates());
        geometry = ResolveRenderSurfaceGeometry(
            logicalSize.X,
            logicalSize.Y,
            framebufferSize,
            contentScale);
        LastResolvedRenderSurfaceGeometry = geometry;
        return geometry;
    }

    internal RenderSurfaceGeometry ResolveCurrentRenderSurfaceGeometryForDiagnostics()
    {
        return ResolveCurrentRenderSurfaceGeometry();
    }

    private static uint ResolveGeometryViewportDimension(uint viewportDimension, uint fallbackPixelDimension)
    {
        return viewportDimension > 0u
            ? viewportDimension
            : Math.Max(1u, fallbackPixelDimension);
    }

    internal bool SynchronizePortablePresentationSourceDpiScale(RenderSurfaceGeometry geometry)
    {
        LastResolvedRenderSurfaceGeometry = geometry;
        return UpdatePortablePresentationSourceDpiScale(geometry.DpiScaleX, geometry.DpiScaleY);
    }

    private bool SynchronizePortablePresentationSourceDpiScale()
    {
        var geometry = ResolveCurrentRenderSurfaceGeometry();
        return SynchronizePortablePresentationSourceDpiScale(geometry);
    }

    internal bool SynchronizePortablePresentationSourceGeometry(RenderSurfaceGeometry geometry)
    {
        LastResolvedRenderSurfaceGeometry = geometry;
        var contentScale = ResolveCurrentWindowContentScale();
        var desktop = PortableDesktopTransform.FromWindowCoordinates(0, 0,
            contentScale.X, contentScale.Y, UsesMonitorScaledWindowCoordinates());
        bool desktopScaleChanged = UpdatePortablePresentationSourceDesktopScale(
            desktop.ScaleX, desktop.ScaleY, synchronizePopups: false);
        bool dpiScaleChanged = UpdatePortablePresentationSourceDpiScale(geometry.DpiScaleX, geometry.DpiScaleY);
        if (desktopScaleChanged)
            RefreshPortablePopupDesktopGeometry();
        bool clientSizeChanged = UpdatePortablePresentationSourceClientSize(geometry.LogicalWidth, geometry.LogicalHeight);
        return clientSizeChanged || dpiScaleChanged || desktopScaleChanged;
    }

    internal bool UpdatePortablePresentationSourceDesktopScale(
        double scaleX, double scaleY, bool synchronizePopups = true)
    {
        if (_portablePresentationSourceBridge is not { } bridge) return false;
        var previous = bridge.DesktopTransform;
        var next = new PortableDesktopTransform(
            _hasPortablePresentationSourceClientOrigin ? _portablePresentationSourceClientOriginX : previous.OriginX,
            _hasPortablePresentationSourceClientOrigin ? _portablePresentationSourceClientOriginY : previous.OriginY,
            scaleX, scaleY);
        if (previous == next) return false;
        bridge.SetDesktopTransform(next);
        if (synchronizePopups) RefreshPortablePopupDesktopGeometry();
        InvalidateWpfRootVisualForPresentationSourceGeometryChange();
        return true;
    }

    private void RefreshPortablePopupDesktopGeometry()
    {
        // Creation order is parent before child, including legacy handle owners.
        for (int i = 0; i < _portablePopupBridges.Count; i++)
        {
            var popup = _portablePopupBridges[i];
            if (popup.RefreshOwnerDesktopGeometry())
                UpdatePortablePopupOwnerOrigins(popup.Source, popup.X, popup.Y);
        }
    }

    private bool SynchronizePortablePresentationSourceGeometry()
    {
        var geometry = ResolveCurrentRenderSurfaceGeometry();
        return SynchronizePortablePresentationSourceGeometry(geometry);
    }

    internal bool UpdateClientSizeFromNativeResize(Vector2D<int> size)
    {
        return UpdateClientSizeFromNativeResize(size, size, 1.0);
    }

    internal bool UpdateClientSizeFromNativeResize(
        Vector2D<int> size,
        Vector2D<int> framebufferSize,
        double monitorDpiScale)
    {
        return UpdateClientSizeFromNativeResize(
            size,
            framebufferSize,
            new WpfDeviceScale(monitorDpiScale, monitorDpiScale),
            windowSizeIsScaledByContentScale: false);
    }

    private bool UpdateClientSizeFromNativeResize(
        Vector2D<int> size,
        Vector2D<int> framebufferSize,
        WpfDeviceScale contentScale,
        bool windowSizeIsScaledByContentScale)
    {
        var logicalSize = ResolveLogicalClientSize(
            size,
            framebufferSize,
            GetCachedLogicalClientWidth(),
            GetCachedLogicalClientHeight(),
            contentScale,
            windowSizeIsScaledByContentScale);
        var clientWidth = logicalSize.X;
        var clientHeight = logicalSize.Y;
        if (_clientWidth == clientWidth && _clientHeight == clientHeight)
        {
            return false;
        }

        _clientWidth = clientWidth;
        _clientHeight = clientHeight;
        return true;
    }

    private int GetCachedLogicalClientWidth()
    {
        return ResolveCachedLogicalClientDimension(
            _portablePresentationSourceClientWidth,
            _requestedLogicalClientWidth,
            _declaredLogicalClientWidth,
            _clientWidth);
    }

    private int GetCachedLogicalClientHeight()
    {
        return ResolveCachedLogicalClientDimension(
            _portablePresentationSourceClientHeight,
            _requestedLogicalClientHeight,
            _declaredLogicalClientHeight,
            _clientHeight);
    }

    internal static int ResolveCachedLogicalClientDimension(
        int portablePresentationSourceDimension,
        int requestedLogicalDimension,
        int currentClientDimension)
    {
        return portablePresentationSourceDimension > 0
            ? portablePresentationSourceDimension
            : requestedLogicalDimension > 0
                ? requestedLogicalDimension
                : currentClientDimension;
    }

    private static int ResolveCachedLogicalClientDimension(
        int portablePresentationSourceDimension,
        int requestedLogicalDimension,
        int declaredLogicalDimension,
        int currentClientDimension)
    {
        return portablePresentationSourceDimension > 0
            ? portablePresentationSourceDimension
            : requestedLogicalDimension > 0
                ? requestedLogicalDimension
                : declaredLogicalDimension > 0
                    ? declaredLogicalDimension
                    : currentClientDimension;
    }

    internal static Vector2D<int> ResolveLogicalClientSize(
        Vector2D<int> nativeSize,
        Vector2D<int> framebufferSize,
        int cachedWidth,
        int cachedHeight,
        double monitorDpiScale)
    {
        return ResolveLogicalClientSize(
            nativeSize,
            framebufferSize,
            cachedWidth,
            cachedHeight,
            new WpfDeviceScale(monitorDpiScale, monitorDpiScale),
            windowSizeIsScaledByContentScale: false);
    }

    internal static Vector2D<int> ResolveLogicalClientSize(
        Vector2D<int> nativeSize,
        Vector2D<int> framebufferSize,
        int cachedWidth,
        int cachedHeight,
        WpfDeviceScale contentScale,
        bool windowSizeIsScaledByContentScale)
    {
        return new Vector2D<int>(
            ResolveLogicalClientDimension(
                nativeSize.X,
                framebufferSize.X,
                cachedWidth,
                contentScale.X,
                windowSizeIsScaledByContentScale),
            ResolveLogicalClientDimension(
                nativeSize.Y,
                framebufferSize.Y,
                cachedHeight,
                contentScale.Y,
                windowSizeIsScaledByContentScale));
    }

    internal static Vector2D<int> ResolveNativeWindowSizeForLogicalClientSize(
        Vector2D<int> logicalSize,
        WpfDeviceScale contentScale,
        bool windowSizeIsScaledByContentScale)
    {
        if (!windowSizeIsScaledByContentScale)
        {
            return logicalSize;
        }

        return new Vector2D<int>(
            ScaleLogicalClientDimension(logicalSize.X, contentScale.X),
            ScaleLogicalClientDimension(logicalSize.Y, contentScale.Y));
    }

    private static int ScaleLogicalClientDimension(int logicalDimension, double contentScale)
    {
        double scaledDimension = Math.Max(1, logicalDimension) * NormalizeMonitorDpiScale(contentScale);
        return (int)Math.Clamp(
            Math.Round(scaledDimension, MidpointRounding.AwayFromZero),
            1.0,
            int.MaxValue);
    }

    private static int ResolveLogicalClientDimension(
        int nativeDimension,
        int framebufferDimension,
        int cachedDimension,
        double contentScale,
        bool windowSizeIsScaledByContentScale)
    {
        // Silk.NET normally exposes logical window coordinates independently
        // from framebuffer pixels. GLFW_SCALE_TO_MONITOR is different on X11
        // and Win32: GLFW enlarges the native content area because those
        // platforms map window coordinates to pixels 1:1. Only divide by the
        // authoritative GLFW content scale when that hint is active on one of
        // those backends; ordinary Wayland/macOS and unscaled WSLg sizes remain
        // logical and must not be inferred from a coincidental size ratio.
        if (nativeDimension > 0)
        {
            if (windowSizeIsScaledByContentScale)
            {
                return Math.Max(
                    1,
                    (int)Math.Round(
                        nativeDimension / NormalizeMonitorDpiScale(contentScale),
                        MidpointRounding.AwayFromZero));
            }

            return nativeDimension;
        }

        if (framebufferDimension > 0)
        {
            double dpiScale = NormalizeMonitorDpiScale(contentScale);
            return Math.Max(
                1,
                (int)Math.Round(
                    framebufferDimension / dpiScale,
                    MidpointRounding.AwayFromZero));
        }

        return Math.Max(1, cachedDimension);
    }

    private WpfDeviceScale ResolveCurrentWindowContentScale()
    {
        if (SilkNetGlfwDpiService.TryGetWindowContentScale(_window, out WpfDeviceScale nativeScale))
        {
            CacheNativeWindowContentScale(nativeScale);
            return nativeScale;
        }

        if (SilkNetGlfwDpiService.TryNormalizeContentScale(
                _nativeWindowContentScaleX,
                _nativeWindowContentScaleY,
                out WpfDeviceScale cachedScale))
        {
            return cachedScale;
        }

        double fallbackScale = DisplayScaleResolver.ResolveWindowDisplayScale(
            _window,
            ResolveCurrentMonitorDpiScaleFromPlatformServices());
        return new WpfDeviceScale(fallbackScale, fallbackScale);
    }

    private bool UsesMonitorScaledWindowCoordinates()
    {
        return SilkNetGlfwDpiService.UsesMonitorScaledWindowCoordinates(
            _dpiWindowHintsConfigured,
            _window?.Native?.X11 is not null,
            _window?.Native?.Win32 is not null);
    }

    private double ResolveCurrentMonitorDpiScaleFromPlatformServices()
    {
        try
        {
            var monitors = PlatformServices.Monitors.GetMonitors();
            if (monitors.Count == 0)
            {
                return 1.0;
            }

            foreach (var monitor in monitors)
            {
                if (monitor.IsPrimary)
                {
                    return NormalizeMonitorDpiScale(monitor.DpiScale);
                }
            }

            return NormalizeMonitorDpiScale(monitors[0].DpiScale);
        }
        catch
        {
            return 1.0;
        }
    }

    internal static double ResolveMonitorDpiScaleWithPlatformFallback(
        double monitorDpiScale,
        Func<double?> platformDpiScaleProvider)
    {
        return DisplayScaleResolver.ResolveDisplayScaleWithPlatformFallback(
            monitorDpiScale,
            platformDpiScaleProvider);
    }

    private static double NormalizeMonitorDpiScale(double dpiScale)
    {
        return DisplayScaleResolver.NormalizeDisplayScale(dpiScale);
    }

    private static double ResolveCurrentPortableDpiScale(double geometryDpiScale, double cachedDpiScale)
    {
        if (double.IsFinite(geometryDpiScale) && geometryDpiScale > 0.0)
        {
            return NormalizeMonitorDpiScale(geometryDpiScale);
        }

        if (double.IsFinite(cachedDpiScale) && cachedDpiScale > 0.0)
        {
            return NormalizeMonitorDpiScale(cachedDpiScale);
        }

        return 1.0;
    }

    private void OnClosing()
    {
        _isInNativeWindowCloseCallback = true;
        try
        {
            _hasNativeWindowCloseStarted = true;
            TraceNativeLoop("closing event entering: " + CreateNativeLoopTraceState());
            var args = new ProGpuWpfWindowClosingEventArgs();
            Closing?.Invoke(this, args);
            if (args.Cancel)
            {
                if (_window != null)
                {
                    _window.IsClosing = false;
                }

                _hasNativeWindowCloseStarted = false;
                _isHostVisible = true;
                TraceNativeLoop("closing event canceled: " + CreateNativeLoopTraceState());
                RequestRenderAndWakeNativeLoop();
                return;
            }

            _isHostVisible = false;
            // A source Closing handler may have published deferred host
            // retirement. Its renderer still belongs to that queued owner until
            // this native callback unwinds.
            if (!_isDisposed) AcceptCloseTargetRetirement();
            TraceNativeLoop("closing event accepted: " + CreateNativeLoopTraceState());
        }
        finally
        {
            _isInNativeWindowCloseCallback = false;
        }
    }

    private void OnCompositionTargetRenderInvalidated(object? sender, EventArgs e)
    {
        RequestRenderWakeOnlyAndWakeNativeLoop();
    }

    private void AcceptCloseTargetRetirement()
    {
        ProGpuWpfCompositionTarget? target = _target;
        if (target == null) return;
        if (_acceptedCloseTarget != null && !ReferenceEquals(_acceptedCloseTarget, target))
            throw new InvalidOperationException("A previous closed frame still owns its target.");

        // The accepted target, not mutable show/close flags, owns retirement.
        // A nested Show or canceled later Close cannot revive this old frame.
        _acceptedCloseTarget = target;
        QueueDeferredNativeWindowDisposal(this);
        DisposeAcceptedCloseTargetIfNeeded();
    }

    private void DisposeAcceptedCloseTargetIfNeeded()
    {
        if (_acceptedCloseTarget == null || _isRendering || _isRetiringAcceptedCloseTarget || _isDisposed)
            return;
        if (_window != null && _nativeWindowThreadId != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Renderer retirement belongs to the window's creating thread.");
        if (!ReferenceEquals(_acceptedCloseTarget, _target))
            throw new InvalidOperationException("The accepted-close target cannot retire a replacement target.");

        _isRetiringAcceptedCloseTarget = true;
        try
        {
            DisposeTarget();
            if (!_disposeNativeWindowWhenLoopExits)
            {
                lock (s_deferredNativeWindowDisposalGate)
                    s_deferredNativeWindowDisposals.Remove(this);
            }
        }
        finally { _isRetiringAcceptedCloseTarget = false; }
    }

    internal bool ShouldRenderFrame(ProGpuWpfFrameState frameState)
    {
        return ShouldRenderFrame(frameState, currentRequestRequiresPresentation: false);
    }

    private bool ShouldRenderFrame(
        ProGpuWpfFrameState frameState,
        bool currentRequestRequiresPresentation)
    {
        if (!EnableFrameCoalescing)
        {
            return true;
        }

        if (HasExplicitFrameCallbacks)
        {
            return true;
        }

        if (currentRequestRequiresPresentation ||
            (WpfRenderScheduler.HasPendingRenderRequest &&
             Volatile.Read(ref _pendingRenderRequestIsWakeOnly) == 0))
        {
            return true;
        }

        return !HasPresentedFrame || LastPresentedFrameState != frameState;
    }

    internal bool ShouldPumpNativeRender()
    {
        if (_isDisposed ||
            _hasNativeWindowCloseStarted ||
            !_isHostVisible ||
            _windowState == ProGpuWpfWindowState.Minimized ||
            _window is { WindowState: SilkWindowState.Minimized })
        {
            return false;
        }

        return !EnableFrameCoalescing ||
            HasExplicitFrameCallbacks ||
            !HasPresentedFrame ||
            WpfRenderScheduler.HasPendingRenderRequest;
    }

    internal void RecordPresentedFrame(ProGpuWpfFrameState frameState)
    {
        LastPresentedFrameState = frameState;
        Interlocked.Increment(ref _presentedFrameCount);
        Volatile.Write(ref _hasPresentedFrame, true);
    }

    private bool HasExplicitFrameCallbacks => Draw != null || WpfDraw != null || Render != null;

    private static ProGpuWpfFrameState CaptureFrameState(
        ProGpuWpfCompositionTarget target,
        uint logicalWidth,
        uint logicalHeight,
        uint pixelWidth,
        uint pixelHeight,
        double dpiScale)
    {
        return new ProGpuWpfFrameState(
            pixelWidth,
            pixelHeight,
            target.SceneChangeVersion,
            target.RetainedWpfChangeVersion,
            target.FlatDrawingChangeVersion,
            target.LastRetainedBranchInvalidationCount,
            target.LastRetainedBranchDirtySourceCount,
            target.LastRetainedBranchMappedSourceCount,
            target.LastRetainedBranchUnmappedSourceCount,
            target.LastRetainedBranchSharedWithCleanSourceVisualCount,
            target.LastRetainedBranchReplayTargetConflictCount,
            target.LastRetainedBranchInvalidationUsedFallback,
            logicalWidth: logicalWidth,
            logicalHeight: logicalHeight,
            dpiScale: dpiScale);
    }

    internal IDisposable? RegisterRenderDataSinkProvider(ProGpuWpfDrawingFrame drawingFrame)
    {
        return RegisterRenderDataSinkProvider(drawingFrame, WpfImageSourceAdapter);
    }

    internal IDisposable? RegisterRenderDataSinkProvider(
        ProGpuWpfDrawingFrame drawingFrame,
        IWpfImageSourceAdapter? imageSourceAdapter)
    {
        ArgumentNullException.ThrowIfNull(drawingFrame);

        return RenderDataSinkProviderRegistrationFactory(drawingFrame, imageSourceAdapter);
    }

    internal void InvokeSourceDraw(
        WpfCompositionDrawingContext sourceDrawingContext,
        ProGpuWpfFrameEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(sourceDrawingContext);
        ArgumentNullException.ThrowIfNull(args);

        if (WpfDraw == null)
        {
            LastSourceDrawingResult = default;
            return;
        }

        try
        {
            WpfDraw(sourceDrawingContext, args);
        }
        finally
        {
            sourceDrawingContext.Close();
            LastSourceDrawingResult = sourceDrawingContext.Result;
        }
    }

    internal bool TryHitTestOwner(double x, double y, out object? owner)
    {
        owner = null;
        if (!double.IsFinite(x) ||
            !double.IsFinite(y) ||
            x < float.MinValue ||
            x > float.MaxValue ||
            y < float.MinValue ||
            y > float.MaxValue)
        {
            return false;
        }

        ProGpuWpfCompositionTarget? target = GetGpuHitTestTargetAfterRefresh();
        if (target == null)
        {
            return false;
        }

        if (RendererMode == ProGpuWpfRendererMode.NativeMilWgpu)
        {
            Span<object?> ownerSlot = MemoryMarshal.CreateSpan(ref owner, 1);
            return QueryNativeMilInput(NativeGpuHitTestQuery.PointQuery(new((float)x, (float)y)),
                ownerSlot, false, out int count) && count != 0;
        }
        return target.TryHitTestOwner(
            new System.Numerics.Vector2((float)x, (float)y),
            out owner,
            out _);
    }

    internal bool TryHitTestOwners(double x, double y, out object?[] owners)
    {
        owners = Array.Empty<object?>();
        object?[] ownerBuffer = ArrayPool<object?>.Shared.Rent(HitTestOwnerBufferCapacity);
        try
        {
            if (!TryHitTestOwners(x, y, ownerBuffer, out int ownerCount))
            {
                return false;
            }

            if (ownerCount == 0)
            {
                return true;
            }

            owners = CopyHitTestResults(ownerBuffer.AsSpan(0, ownerCount));
            return true;
        }
        finally
        {
            ArrayPool<object?>.Shared.Return(ownerBuffer, clearArray: true);
        }
    }

    internal bool TryHitTestOwners(double x, double y, Span<object?> owners, out int ownerCount)
    {
        ownerCount = 0;
        if (!double.IsFinite(x) ||
            !double.IsFinite(y) ||
            x < float.MinValue ||
            x > float.MaxValue ||
            y < float.MinValue ||
            y > float.MaxValue)
        {
            return false;
        }

        ProGpuWpfCompositionTarget? target = GetGpuHitTestTargetAfterRefresh();
        if (target == null)
        {
            return false;
        }

        if (RendererMode == ProGpuWpfRendererMode.NativeMilWgpu)
            return QueryNativeMilInput(NativeGpuHitTestQuery.PointQuery(new((float)x, (float)y)),
                owners, false, out ownerCount);
        return target.TryHitTestOwners(
            new System.Numerics.Vector2((float)x, (float)y),
            owners,
            out ownerCount,
            out _);
    }

    private bool QueryNativeMilInput(NativeGpuHitTestQuery query, Span<object?> destination,
        bool geometryCandidates, out int count)
    {
        if (!NativeMilHitTestingEnabled)
            throw new NotSupportedException(
                "Native MIL host input requires explicit EnableNativeMilHitTesting admission; a managed index is not a native fallback.");
        return _nativeMilHitTests.Query(NativeMilHitTestOwners, query, destination, geometryCandidates, out count);
    }

    private ProGpuWpfCompositionTarget? GetGpuHitTestTargetAfterRefresh()
    {
        ProGpuWpfCompositionTarget? target = _target;
        if (_isDisposed || target == null)
        {
            return null;
        }

        if (!_isRendering &&
            !_isForwardingPlatformInput &&
            (target.DetectWpfSourceChanges() ||
                target.WpfInvalidationTracker.IsDirty ||
                WpfRenderScheduler.HasPendingRenderRequest))
        {
            TryProcessRenderSchedulerWakeup();
        }

        target = _target;
        return _isDisposed ? null : target;
    }

    internal bool TryQueryHitTestBoundsOwners(double minX, double minY, double maxX, double maxY, out object?[] owners)
    {
        owners = Array.Empty<object?>();
        object?[] ownerBuffer = ArrayPool<object?>.Shared.Rent(HitTestOwnerBufferCapacity);
        try
        {
            if (!TryQueryHitTestBoundsOwners(minX, minY, maxX, maxY, ownerBuffer, out int ownerCount))
            {
                return false;
            }

            if (ownerCount == 0)
            {
                return true;
            }

            owners = CopyHitTestResults(ownerBuffer.AsSpan(0, ownerCount));
            return true;
        }
        finally
        {
            ArrayPool<object?>.Shared.Return(ownerBuffer, clearArray: true);
        }
    }

    internal bool TryQueryHitTestBoundsOwners(double minX, double minY, double maxX, double maxY, Span<object?> owners, out int ownerCount)
    {
        ownerCount = 0;
        if (!double.IsFinite(minX) ||
            !double.IsFinite(minY) ||
            !double.IsFinite(maxX) ||
            !double.IsFinite(maxY) ||
            minX < float.MinValue ||
            minX > float.MaxValue ||
            minY < float.MinValue ||
            minY > float.MaxValue ||
            maxX < float.MinValue ||
            maxX > float.MaxValue ||
            maxY < float.MinValue ||
            maxY > float.MaxValue)
        {
            return false;
        }

        ProGpuWpfCompositionTarget? target = GetGpuHitTestTargetAfterRefresh();
        if (target == null)
        {
            return false;
        }

        if (RendererMode == ProGpuWpfRendererMode.NativeMilWgpu)
            return QueryNativeMilInput(NativeGpuHitTestQuery.BoundsQuery(
                new((float)minX, (float)minY), new((float)maxX, (float)maxY), 0),
                owners, false, out ownerCount);
        return target.TryQueryHitTestBoundsOwners(
            new System.Numerics.Vector2((float)minX, (float)minY),
            new System.Numerics.Vector2((float)maxX, (float)maxY),
            owners,
            out ownerCount,
            out _);
    }

    internal bool TryGetGpuHitTestCacheSnapshot(out ProGpuWpfDiagnostics.GpuHitTestCacheSnapshot snapshot)
    {
        snapshot = default;
        // Native diagnostics describe the scene currently installed in the
        // compositor. Refreshing a secondary host here can replace the index
        // just uploaded by the input query with a new, not-yet-queried scene.
        ProGpuWpfCompositionTarget? target = RendererMode == ProGpuWpfRendererMode.NativeMilWgpu
            ? (_isDisposed ? null : _target)
            : GetGpuHitTestTargetAfterRefresh();
        if (target == null)
        {
            return false;
        }

        if (RendererMode == ProGpuWpfRendererMode.NativeMilWgpu)
        {
            NativeGpuHitTestIndexInfo native = NativeMilHitTestOwners.IsValid
                ? NativeMilHitTestOwners.GetIndexInfo() : default;
            snapshot = new ProGpuWpfDiagnostics.GpuHitTestCacheSnapshot(
                native.HasIndex, native.IsUploaded, checked((int)native.PrimitiveCount),
                checked((int)native.NodeCount), checked((int)native.PrimitiveIndexCount),
                checked((int)native.PathSegmentCount), NativeMilHitTestOwners.OwnerCount);
            return true;
        }
        var index = target.LastGpuHitTestIndex;
        snapshot = new ProGpuWpfDiagnostics.GpuHitTestCacheSnapshot(
            index is not null,
            target.LastGpuHitTestDeviceIndex is not null,
            index?.Primitives.Count ?? 0,
            index?.Nodes.Count ?? 0,
            index?.PrimitiveIndices.Count ?? 0,
            index?.PathSegments.Count ?? 0,
            target.GpuHitTestOwnerMap.Count);
        return true;
    }

    private static object?[] CopyHitTestResults(ReadOnlySpan<object?> results)
    {
        if (results.IsEmpty)
        {
            return Array.Empty<object?>();
        }

        var copy = new object?[results.Length];
        results.CopyTo(copy);
        return copy;
    }

    internal bool TryQueryHitTestBoundsCandidates(double minX, double minY, double maxX, double maxY, out object?[] candidates)
    {
        candidates = Array.Empty<object?>();
        object?[] candidateBuffer = ArrayPool<object?>.Shared.Rent(HitTestOwnerBufferCapacity);
        try
        {
            if (!TryQueryHitTestBoundsCandidates(minX, minY, maxX, maxY, candidateBuffer, out int candidateCount))
            {
                return false;
            }

            if (candidateCount == 0)
            {
                return true;
            }

            candidates = CopyHitTestResults(candidateBuffer.AsSpan(0, candidateCount));
            return true;
        }
        finally
        {
            ArrayPool<object?>.Shared.Return(candidateBuffer, clearArray: true);
        }
    }

    internal bool TryQueryHitTestBoundsCandidates(double minX, double minY, double maxX, double maxY, Span<object?> candidates, out int candidateCount)
    {
        candidateCount = 0;
        if (!double.IsFinite(minX) ||
            !double.IsFinite(minY) ||
            !double.IsFinite(maxX) ||
            !double.IsFinite(maxY) ||
            minX < float.MinValue ||
            minX > float.MaxValue ||
            minY < float.MinValue ||
            minY > float.MaxValue ||
            maxX < float.MinValue ||
            maxX > float.MaxValue ||
            maxY < float.MinValue ||
            maxY > float.MaxValue)
        {
            return false;
        }

        ProGpuWpfCompositionTarget? target = GetGpuHitTestTargetAfterRefresh();
        if (target == null)
        {
            return false;
        }

        if (RendererMode == ProGpuWpfRendererMode.NativeMilWgpu)
            return QueryNativeMilInput(NativeGpuHitTestQuery.BoundsQuery(
                new((float)minX, (float)minY), new((float)maxX, (float)maxY), 0),
                candidates, true, out candidateCount);
        return target.TryQueryHitTestBoundsCandidates(
            new System.Numerics.Vector2((float)minX, (float)minY),
            new System.Numerics.Vector2((float)maxX, (float)maxY),
            candidates,
            out candidateCount,
            out _);
    }

    internal bool TryQueryHitTestEllipseCandidates(double minX, double minY, double maxX, double maxY, out object?[] candidates)
    {
        candidates = Array.Empty<object?>();
        object?[] candidateBuffer = ArrayPool<object?>.Shared.Rent(HitTestOwnerBufferCapacity);
        try
        {
            if (!TryQueryHitTestEllipseCandidates(minX, minY, maxX, maxY, candidateBuffer, out int candidateCount))
            {
                return false;
            }

            if (candidateCount == 0)
            {
                return true;
            }

            candidates = CopyHitTestResults(candidateBuffer.AsSpan(0, candidateCount));
            return true;
        }
        finally
        {
            ArrayPool<object?>.Shared.Return(candidateBuffer, clearArray: true);
        }
    }

    internal bool TryQueryHitTestEllipseCandidates(double minX, double minY, double maxX, double maxY, Span<object?> candidates, out int candidateCount)
    {
        candidateCount = 0;
        if (!double.IsFinite(minX) ||
            !double.IsFinite(minY) ||
            !double.IsFinite(maxX) ||
            !double.IsFinite(maxY) ||
            minX < float.MinValue ||
            minX > float.MaxValue ||
            minY < float.MinValue ||
            minY > float.MaxValue ||
            maxX < float.MinValue ||
            maxX > float.MaxValue ||
            maxY < float.MinValue ||
            maxY > float.MaxValue)
        {
            return false;
        }

        ProGpuWpfCompositionTarget? target = GetGpuHitTestTargetAfterRefresh();
        if (target == null)
        {
            return false;
        }

        if (RendererMode == ProGpuWpfRendererMode.NativeMilWgpu)
            return QueryNativeMilInput(NativeGpuHitTestQuery.EllipseQuery(
                new((float)minX, (float)minY), new((float)maxX, (float)maxY), 0),
                candidates, true, out candidateCount);
        return target.TryQueryHitTestEllipseCandidates(
            new System.Numerics.Vector2((float)minX, (float)minY),
            new System.Numerics.Vector2((float)maxX, (float)maxY),
            candidates,
            out candidateCount,
            out _);
    }

    private void AttachInputService()
    {
        if (_isAttachingInput)
            throw new InvalidOperationException("Source input attachment cannot reenter.");
        _isAttachingInput = true;
        try { AttachInputServiceCore(); }
        finally { _isAttachingInput = false; }
    }

    private void AttachInputServiceCore()
    {
        if (_window == null || _isDisposed || _hasNativeWindowCloseStarted)
        {
            return;
        }

        IWindow window = _window;
        TraceNativeLoop(
            $"input attach entering: host={GetHashCode():x}, handle={window.Handle}, " +
            $"hadSubscription={_inputSubscription != null}");
        DetachInputService();

        var input = PlatformServices.Input;
        try
        {
            input.InputReceived += OnPlatformInputReceived;
            IDisposable inputSubscription = input is SilkNetWpfInputService silkInput && _windowController is { } controller
                ? silkInput.Attach(window, controller)
                : input.Attach(window);
            _unpublishedInputSubscription = inputSubscription;
            Silk.NET.Input.IInputContext? ownedContext;
            try
            {
                ownedContext = _ownedPopupInputGate is { } gate
                    ? RequireOwnedPopupInputContext(gate, input)
                    : null;
            }
            catch (Exception failure)
            {
                // This subscription has not been published to host retirement.
                // Preserve the capability failure if context cleanup also fails.
                try { RetireUnpublishedInputSubscription(); }
                catch (Exception cleanup)
                {
                    try { failure.Data["OwnedPopupInputRetirement"] = cleanup; }
                    catch { }
                }
                throw;
            }
            if (_isDisposed ||
                _hasNativeWindowCloseStarted ||
                !ReferenceEquals(window, _window))
            {
                RetireUnpublishedInputSubscription();
                input.InputReceived -= OnPlatformInputReceived;
                TraceNativeLoop($"input attach canceled after host close: host={GetHashCode():x}, handle={window.Handle}");
                return;
            }

            if (!ReferenceEquals(_unpublishedInputSubscription, inputSubscription))
                throw new InvalidOperationException("The source input attachment retired before publication.");
            _inputSubscription = inputSubscription;
            _attachedInputService = input;
            _ownedPopupInputContext = ownedContext;
            _unpublishedInputSubscription = null;
            TraceNativeLoop($"input attached: host={GetHashCode():x}, handle={window.Handle}");
        }
        catch (PlatformNotSupportedException) when (!_options.IsPopupSurface)
        {
            input.InputReceived -= OnPlatformInputReceived;
            _inputSubscription = null;
            _attachedInputService = null;
        }
        catch
        {
            input.InputReceived -= OnPlatformInputReceived;
            throw;
        }
    }

    private void DetachInputService()
    {
        // Invalidate before even the source decoration callback can reenter Show.
        _ownedPopupInputContext = null;
        IWindow? window = _window;
        if (window != null)
        {
            PlatformServices.WindowDecorations.EndDragMove(window);
        }

        bool hadSubscription = _inputSubscription != null;
        if (hadSubscription)
        {
            TraceNativeLoop(
                $"input detach entering: host={GetHashCode():x}, handle={window?.Handle ?? IntPtr.Zero}");
        }

        // Reentrant cancellation cannot reuse a proof whose source subscription
        // is already being detached, even while native retirement is deferred.
        RetireUnpublishedInputSubscription();
        _inputSubscription?.Dispose();
        _inputSubscription = null;

        if (_attachedInputService != null)
        {
            _attachedInputService.InputReceived -= OnPlatformInputReceived;
            _attachedInputService = null;
        }

        if (hadSubscription && window != null)
        {
            TraceNativeLoop($"input detached: host={GetHashCode():x}, handle={window.Handle}");
        }
    }

    private void RetireUnpublishedInputSubscription()
    {
        if (_unpublishedInputSubscription is not { } subscription) return;
        if (_isRetiringUnpublishedInput)
            throw new InvalidOperationException("Unpublished source input retirement cannot reenter.");
        _isRetiringUnpublishedInput = true;
        try
        {
            subscription.Dispose();
            // Only successful source-context disposal ends this retry owner.
            if (ReferenceEquals(_unpublishedInputSubscription, subscription))
                _unpublishedInputSubscription = null;
        }
        finally { _isRetiringUnpublishedInput = false; }
    }

    private void OnPlatformInputReceived(object? sender, WpfInputEventArgs e)
    {
        if (_isDisposed ||
            _isInNativeWindowCloseCallback ||
            !IsPlatformEventForCurrentWindow(sender))
        {
            return;
        }

        TraceInputEvent("native", e);
        if (_window != null)
        {
            PlatformServices.WindowDecorations.TrackDragMoveInput(_window, e);
        }

        var input = NormalizeInputEventForCurrentRenderSurface(e, sender != null);
        TraceInputEvent("wpf", input);
        _isForwardingPlatformInput = true;
        try
        {
            InputReceived?.Invoke(this, input);
            if (!ReferenceEquals(input, e))
            {
                e.Handled = input.Handled;
            }
        }
        finally
        {
            _isForwardingPlatformInput = false;
        }

        if (_window != null)
        {
            if (input.Kind == WpfInputEventKind.MouseMove)
            {
                PlatformServices.WindowDecorations.TryContinueDragMove(_window, e);
            }
            else if (input.Kind == WpfInputEventKind.MouseCancel ||
                (input.Kind == WpfInputEventKind.MouseUp && input.Button == WpfMouseButton.Left))
            {
                PlatformServices.WindowDecorations.EndDragMove(_window);
            }
        }

        RequestRenderAndWakeNativeLoop();
    }

    internal bool TryProcessPortablePopupInput(WpfInputEventArgs input)
    {
        ArgumentNullException.ThrowIfNull(input);

        for (int i = _portablePopupBridges.Count - 1; i >= 0; i--)
        {
            if (_portablePopupBridges[i].TryProcessInput(input))
            {
                return true;
            }
        }

        return false;
    }

    internal void RaiseInputForDiagnostics(WpfInputEventArgs input)
    {
        ArgumentNullException.ThrowIfNull(input);
        OnPlatformInputReceived(null, input);
    }

    private static void TraceInputEvent(string stage, WpfInputEventArgs input)
    {
        if (!s_traceInput)
        {
            return;
        }

        string character = input.Character.HasValue
            ? input.Character.Value.ToString()
            : string.Empty;
        Console.WriteLine(
            "ProGPU WPF input " +
            $"{stage}: {input.Kind}, " +
            $"key '{input.Key ?? string.Empty}', " +
            $"scan {input.ScanCode}, " +
            $"char '{character}', " +
            $"x {input.X:0.###}, y {input.Y:0.###}, " +
            $"delta {input.DeltaX:0.###},{input.DeltaY:0.###}, " +
            $"button {input.Button}, modifiers {input.Modifiers}, handled {input.Handled}");
    }

    private static bool IsTraceEnabled(string environmentVariable)
    {
        return Environment.GetEnvironmentVariable(environmentVariable) == "1";
    }

    private WpfInputEventArgs NormalizeInputEventForCurrentRenderSurface(
        WpfInputEventArgs input,
        bool isNativePlatformEvent)
    {
        if (!IsPointerInput(input.Kind) || _window == null)
        {
            return input;
        }

        if (isNativePlatformEvent || input.NativePointer != null)
        {
            var contentScale = ResolveCurrentWindowContentScale();
            var desktop = PortableDesktopTransform.FromWindowCoordinates(0, 0,
                contentScale.X, contentScale.Y, UsesMonitorScaledWindowCoordinates());
            return NormalizeNativeDesktopInput(input, desktop,
                input.NativePointer == null && _options.NativePointerCoordinatesAreOwnerRelative);
        }

        var geometry = ResolveCurrentRenderSurfaceGeometry();
        return NormalizeInputEventForRenderSurfaceGeometry(
            input,
            geometry,
            NativeInputCoordinatesArePhysical(
                isNativePlatformEvent,
                UsesMonitorScaledWindowCoordinates(),
                _window.Size,
                geometry,
                input),
            _options.NativePointerCoordinatesAreOwnerRelative);
    }

    internal static WpfInputEventArgs NormalizeNativeDesktopInput(
        WpfInputEventArgs input, PortableDesktopTransform desktop, bool preserveOwnerCoordinates = false)
    {
        if (preserveOwnerCoordinates || !IsPointerInput(input.Kind) ||
            (desktop.ScaleX == 1 && desktop.ScaleY == 1)) return input;
        // Native pointer positions are client-local desktop units, not framebuffer pixels.
        var point = desktop.DesktopVectorToClient(new PortablePoint(input.X, input.Y));
        var scroll = input.NativePointer?.ScrollUnit == PortablePointerScrollUnit.Points
            ? desktop.DesktopVectorToClient(new PortablePoint(input.DeltaX, input.DeltaY))
            : new PortablePoint(input.DeltaX, input.DeltaY);
        return input.WithPointerCoordinates(point.X, point.Y, scroll.X, scroll.Y);
    }

    internal static bool NativeInputCoordinatesArePhysical(
        bool isNativePlatformEvent,
        bool usesMonitorScaledWindowCoordinates,
        Vector2D<int> nativeSize,
        RenderSurfaceGeometry geometry,
        WpfInputEventArgs input)
    {
        return (isNativePlatformEvent &&
                usesMonitorScaledWindowCoordinates &&
                geometry.DpiScale > 1.0 + double.Epsilon &&
                IsPointerInput(input.Kind)) ||
            NativeInputCoordinatesLookPhysical(nativeSize, geometry, input);
    }

    internal static WpfInputEventArgs NormalizeInputEventForRenderSurfaceGeometry(
        WpfInputEventArgs input,
        RenderSurfaceGeometry geometry,
        bool inputCoordinatesArePhysical,
        bool preserveNativePointerCoordinates = false)
    {
        if (preserveNativePointerCoordinates ||
            !inputCoordinatesArePhysical ||
            !IsPointerInput(input.Kind))
        {
            return input;
        }

        var viewportWidth = ResolveGeometryViewportDimension(geometry.ViewportWidth, geometry.PixelWidth);
        var viewportHeight = ResolveGeometryViewportDimension(geometry.ViewportHeight, geometry.PixelHeight);
        var scaleX = viewportWidth / (double)Math.Max(1u, geometry.LogicalWidth);
        var scaleY = viewportHeight / (double)Math.Max(1u, geometry.LogicalHeight);
        bool pointScroll = input.NativePointer?.ScrollUnit == PortablePointerScrollUnit.Points;
        return input.WithPointerCoordinates(
            NormalizeInputCoordinate(input.X, geometry.ViewportX, scaleX),
            NormalizeInputCoordinate(input.Y, geometry.ViewportY, scaleY),
            pointScroll ? input.DeltaX / scaleX : input.DeltaX,
            pointScroll ? input.DeltaY / scaleY : input.DeltaY);
    }

    internal static bool NativeInputCoordinatesLookPhysical(
        Vector2D<int> nativeSize,
        RenderSurfaceGeometry geometry,
        WpfInputEventArgs input)
    {
        if (!IsPointerInput(input.Kind))
        {
            return false;
        }

        return PointerInputCoordinateExceedsLogicalClient(input, geometry);
    }

    internal static bool NativeWindowSizeLooksPhysical(
        Vector2D<int> nativeSize,
        RenderSurfaceGeometry geometry)
    {
        if (geometry.DpiScale <= 1.0 + double.Epsilon)
        {
            return false;
        }

        var viewportWidth = ResolveGeometryViewportDimension(geometry.ViewportWidth, geometry.PixelWidth);
        var viewportHeight = ResolveGeometryViewportDimension(geometry.ViewportHeight, geometry.PixelHeight);
        var nativeWidth = Math.Abs(nativeSize.X);
        var nativeHeight = Math.Abs(nativeSize.Y);
        if (nativeWidth <= 0 || nativeHeight <= 0)
        {
            return false;
        }

        return NativeDimensionLooksPhysical(nativeWidth, geometry.LogicalWidth, geometry.PixelWidth, viewportWidth) &&
            NativeDimensionLooksPhysical(nativeHeight, geometry.LogicalHeight, geometry.PixelHeight, viewportHeight);
    }

    private static bool NativeDimensionLooksPhysical(
        int nativeDimension,
        uint logicalDimension,
        uint pixelDimension,
        uint viewportDimension)
    {
        if (logicalDimension == 0u ||
            NativeDimensionMatches(nativeDimension, logicalDimension))
        {
            return false;
        }

        return NativeDimensionMatches(nativeDimension, pixelDimension) ||
            NativeDimensionMatches(nativeDimension, viewportDimension);
    }

    private static bool NativeDimensionMatches(int nativeDimension, uint targetDimension)
    {
        return targetDimension > 0u &&
            Math.Abs(nativeDimension - (int)targetDimension) <= 1;
    }

    internal static bool PointerInputCoordinateExceedsLogicalClient(
        WpfInputEventArgs input,
        RenderSurfaceGeometry geometry)
    {
        if (!IsPointerInput(input.Kind))
        {
            return false;
        }

        return PointerCoordinateExceedsLogicalClient(input.X, geometry.LogicalWidth) ||
            PointerCoordinateExceedsLogicalClient(input.Y, geometry.LogicalHeight);
    }

    private static bool PointerCoordinateExceedsLogicalClient(double coordinate, uint logicalDimension)
    {
        if (!double.IsFinite(coordinate) || coordinate < 0.0 || logicalDimension == 0u)
        {
            return false;
        }

        return coordinate > logicalDimension + 1.0;
    }

    private static bool IsPointerInput(WpfInputEventKind kind)
    {
        return kind is WpfInputEventKind.MouseMove or
            WpfInputEventKind.MouseDown or
            WpfInputEventKind.MouseUp or
            WpfInputEventKind.MouseWheel or WpfInputEventKind.MouseLeave or WpfInputEventKind.MouseCancel;
    }

    private static double NormalizeInputCoordinate(double coordinate, uint viewportOffset, double scale)
    {
        if (!double.IsFinite(coordinate) || !double.IsFinite(scale) || scale <= 0.0)
        {
            return 0.0;
        }

        return (coordinate - viewportOffset) / scale;
    }

    private void AttachDragDropService()
    {
        if (_window == null)
        {
            return;
        }

        DetachDragDropService();

        var dragDrop = PlatformServices.DragDrop;
        try
        {
            dragDrop.DragDropReceived += OnPlatformDragDropReceived;
            _dragDropSubscription = dragDrop.Attach(_window);
            _attachedDragDropService = dragDrop;
        }
        catch (PlatformNotSupportedException)
        {
            dragDrop.DragDropReceived -= OnPlatformDragDropReceived;
            _dragDropSubscription = null;
            _attachedDragDropService = null;
        }
    }

    private void DetachDragDropService()
    {
        _dragDropSubscription?.Dispose();
        _dragDropSubscription = null;

        if (_attachedDragDropService != null)
        {
            _attachedDragDropService.DragDropReceived -= OnPlatformDragDropReceived;
            _attachedDragDropService = null;
        }
    }

    private void OnPlatformDragDropReceived(object? sender, WpfDragDropEventArgs e)
    {
        if (!IsPlatformEventForCurrentWindow(sender))
        {
            return;
        }

        DragDropReceived?.Invoke(this, e);
        RequestRenderAndWakeNativeLoop();
    }

    private void AttachWindowEventService()
    {
        if (_window == null)
        {
            return;
        }

        DetachWindowEventService();

        var windowEvents = PlatformServices.WindowEvents;
        try
        {
            windowEvents.WindowEventReceived += OnPlatformWindowEventReceived;
            _windowEventSubscription = windowEvents.Attach(_window);
            _attachedWindowEventService = windowEvents;
        }
        catch (PlatformNotSupportedException)
        {
            windowEvents.WindowEventReceived -= OnPlatformWindowEventReceived;
            _windowEventSubscription = null;
            _attachedWindowEventService = null;
        }
    }

    private void DetachWindowEventService()
    {
        _windowEventSubscription?.Dispose();
        _windowEventSubscription = null;

        if (_attachedWindowEventService != null)
        {
            _attachedWindowEventService.WindowEventReceived -= OnPlatformWindowEventReceived;
            _attachedWindowEventService = null;
        }
    }

    private void OnPlatformWindowEventReceived(object? sender, WpfWindowEventArgs e)
    {
        if (!IsPlatformEventForCurrentWindow(sender))
        {
            return;
        }

        WindowEventReceived?.Invoke(this, e);
        RequestRenderAndWakeNativeLoop();
    }

    private bool IsPlatformEventForCurrentWindow(object? sender)
    {
        return sender is not IView || ReferenceEquals(sender, _window);
    }

    private bool ProcessDispatcherQueueCore()
    {
        try
        {
            return PlatformServices.Dispatcher.ProcessPending();
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
    }

    private void AttachDispatcherService(IWpfDispatcherService dispatcher)
    {
        DetachDispatcherService();
        dispatcher.WorkAvailable += OnDispatcherWorkAvailable;
        _attachedDispatcherService = dispatcher;
    }

    private void DetachDispatcherService()
    {
        if (_attachedDispatcherService != null)
        {
            _attachedDispatcherService.WorkAvailable -= OnDispatcherWorkAvailable;
            _attachedDispatcherService = null;
        }
    }

    private void OnDispatcherWorkAvailable(object? sender, EventArgs e)
    {
        DispatcherWakeupCount++;
        if (!TryProcessDispatcherWorkWakeup())
        {
            TryRequestNativeLoopWakeup();
        }
    }

    internal bool TryProcessDispatcherWorkWakeup()
    {
        if (_isRendering || _isProcessingDispatcherWorkWakeup)
        {
            return false;
        }

        try
        {
            if (!PlatformServices.Dispatcher.CheckAccess())
            {
                return false;
            }
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }

        _isProcessingDispatcherWorkWakeup = true;
        try
        {
            return ProcessDispatcherQueueCore();
        }
        finally
        {
            _isProcessingDispatcherWorkWakeup = false;
        }
    }

    private void DisposeTarget()
    {
        WgpuContext.OnWebGpuDeviceLost -= OnRenderDeviceLost;
        DetachInputService();
        DetachDragDropService();
        DetachWindowEventService();

        _nativeMilSession?.Dispose();
        _nativeMilSession = null;
        _nativeCacheRasterPolicySource = null;
        lock (_nativeMilPerformanceGate)
        {
            _nativeMilPerformance = default;
            _pendingNativeMilPerformance = default;
        }
        _nativeMilCompositor?.Dispose();
        _nativeMilCompositor = null;
        _nativeMilHitTests.ResetAfterCompositorDisposal();
        DisposeNativeMilExternalImageLeases(_nativeMilExternalImageLeases);
        _nativeMilExternalImageLeases = [];
        _nativeMilCompiledRootVisual = null;
        _nativeMilCompiledPixelWidth = 0;
        _nativeMilCompiledPixelHeight = 0;
        _nativeMilGeneration = 0;
        _nativeMilRequestSerial = 0;
        LastNativeMilSessionUpdate = default;
        LastNativeMilSessionFrame = null;
        NativeMilHitTestOwners = default;
        LastNativeMilSceneUpdateMetrics = default;
        LastNativeMilFrameMetrics = default;

        if (_target == null)
        {
            return;
        }

        ProGpuWpfCompositionTarget target = _target;
        _directXDevice?.Dispose();
        _directXDevice = null;
        target.RenderInvalidated -= OnCompositionTargetRenderInvalidated;
        ProGpuWpfRenderDeviceSharing.RetireDeviceOwnerContext(target.Context);
        target.Dispose();
        WpfRenderScheduler.Reset();
        Volatile.Write(ref _pendingRenderRequestIsWakeOnly, 0);
        LastPresentedFrameState = default;
        Interlocked.Exchange(ref _presentedFrameCount, 0);
        Volatile.Write(ref _hasPresentedFrame, false);
        SkippedFrameCount = 0;
        RetainedWpfReplaySkipCount = 0;
        RetainedWpfBranchReplayCount = 0;
        _target = null;
        _usesSharedRenderDevice = false;
        if (ReferenceEquals(_acceptedCloseTarget, target)) _acceptedCloseTarget = null;
    }

    private void ReplaceRenderScheduler(IWpfRenderScheduler scheduler, bool ownsScheduler)
    {
        if (ReferenceEquals(_wpfRenderScheduler, scheduler))
        {
            _ownsRenderScheduler = ownsScheduler;
            return;
        }

        DetachRenderScheduler(_wpfRenderScheduler);
        DisposeOwnedRenderScheduler();
        _wpfRenderScheduler = scheduler;
        _ownsRenderScheduler = ownsScheduler;
        AttachRenderScheduler(_wpfRenderScheduler);
    }

    private void AttachRenderScheduler(IWpfRenderScheduler scheduler)
    {
        scheduler.RenderRequested += OnRenderSchedulerRenderRequested;
    }

    private void DetachRenderScheduler(IWpfRenderScheduler scheduler)
    {
        scheduler.RenderRequested -= OnRenderSchedulerRenderRequested;
    }

    private void OnRenderSchedulerRenderRequested(object? sender, EventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        RenderSchedulerWakeupCount++;
        RenderWakeupRequested?.Invoke(this, EventArgs.Empty);
        if (!TryProcessRenderSchedulerWakeup())
        {
            TryRequestNativeLoopWakeup();
        }
    }

    internal bool TryRequestNativeLoopWakeup()
    {
        var window = _window;
        return window != null && TryRequestNativeLoopWakeup(window.ContinueEvents);
    }

    internal void RequestRenderAndWakeNativeLoop()
    {
        if (_isDisposed)
        {
            return;
        }

        try
        {
            // Any explicit host or visual invalidation upgrades a coalesced
            // MediaContext wakeup into a presentation request.
            Volatile.Write(ref _pendingRenderRequestIsWakeOnly, 0);
            WpfRenderScheduler.RequestRender();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        TryRequestNativeLoopWakeup();
    }

    private void RequestRenderWakeOnlyAndWakeNativeLoop()
    {
        if (_isDisposed)
        {
            return;
        }

        try
        {
            // Composition-target invalidation already advances the scene state
            // captured by ShouldRenderFrame. Schedule the host pump, but do not
            // turn an invalidation produced while assembling the current frame
            // into an unconditional extra presentation.
            if (!WpfRenderScheduler.HasPendingRenderRequest)
            {
                Volatile.Write(ref _pendingRenderRequestIsWakeOnly, 1);
            }

            WpfRenderScheduler.RequestRender();
        }
        catch (ObjectDisposedException)
        {
            Volatile.Write(ref _pendingRenderRequestIsWakeOnly, 0);
            return;
        }

        TryRequestNativeLoopWakeup();
    }

    internal void RequestMediaContextRenderAndWakeNativeLoop(
        object? invalidatedSource,
        TimeSpan delay)
    {
        if (_isDisposed)
        {
            return;
        }

        if (invalidatedSource != null)
        {
            InvalidateWpfSourceForPortableRender(invalidatedSource);
            RequestRenderAndWakeNativeLoop();
            return;
        }

        try
        {
            // A source-less MediaContext request only wakes WPF so animation and
            // CompositionTarget.Rendering callbacks can run. It does not imply
            // that those callbacks changed the retained scene.
            if (!WpfRenderScheduler.HasPendingRenderRequest)
            {
                Volatile.Write(ref _pendingRenderRequestIsWakeOnly, 1);
            }

            if (WpfRenderScheduler is IWpfDelayedRenderScheduler delayedScheduler)
            {
                delayedScheduler.RequestRender(delay);
            }
            else
            {
                WpfRenderScheduler.RequestRender();
            }
        }
        catch (ObjectDisposedException)
        {
            Volatile.Write(ref _pendingRenderRequestIsWakeOnly, 0);
            return;
        }

        TryRequestNativeLoopWakeup();
    }

    internal void HandleSurfaceAcquisitionFailure(
        WgpuContext context,
        SurfaceGetCurrentTextureStatus status)
    {
        // Device loss also schedules a host turn, but never another acquisition
        // on that device: EnsureCompositionTargetLoaded rebuilds it first.
        _ = context.HandleSurfaceAcquisitionFailure(status);
        RequestPresentationRetryAndWakeNativeLoop();
    }

    private void OnRenderDeviceLost(DeviceLostReason reason, string message)
    {
        // Notifications may arrive on a backend thread. Do not dispose, allocate
        // GPU resources or traverse WPF state here. Ignore other device domains.
        if (_target?.Context.IsDeviceLost == true)
        {
            RequestPresentationRetryAndWakeNativeLoop();
        }
    }

    internal bool RequestPresentationRetryAndWakeNativeLoop()
    {
        if (_isDisposed || _hasNativeWindowCloseStarted)
        {
            return false;
        }

        try
        {
            // A failed acquisition consumed the current request, not the work
            // that still needs presenting. Upgrade wake-only ticks even when
            // the scene itself is unchanged. Retry through the host scheduler,
            // never recursively acquire or block the render/event thread.
            Volatile.Write(ref _pendingRenderRequestIsWakeOnly, 0);
            if (WpfRenderScheduler is IWpfDelayedRenderScheduler delayedScheduler)
            {
                delayedScheduler.RequestRender(TimeSpan.FromMilliseconds(16));
            }
            else
            {
                WpfRenderScheduler.RequestRender();
            }
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        TryRequestNativeLoopWakeup();
        return true;
    }

    internal bool RequestNativeMilContinuationAndWakeNativeLoop(
        NativeMilSceneBuildRequest request,
        NativeMilSceneBuildResult result)
    {
        if (_isDisposed ||
            !NativeMilSceneBuildTiming.TryGetContinuationDelay(
                request, result, out TimeSpan delay))
        {
            return false;
        }

        try
        {
            // Native MIL phase advancement changes the compiled scene even
            // when WPF retained state is unchanged. It must therefore upgrade
            // any coalesced wake-only request into a presentation request.
            Volatile.Write(ref _pendingRenderRequestIsWakeOnly, 0);
            if (WpfRenderScheduler is IWpfDelayedRenderScheduler delayedScheduler)
            {
                delayedScheduler.RequestRender(delay);
            }
            else
            {
                WpfRenderScheduler.RequestRender();
            }
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        TryRequestNativeLoopWakeup();
        return true;
    }

    internal bool ConsumeScheduledRenderRequest()
    {
        bool wakeOnly = Interlocked.Exchange(ref _pendingRenderRequestIsWakeOnly, 0) != 0;
        bool hadPendingRequest = WpfRenderScheduler.ConsumeRenderRequest();
        return hadPendingRequest && !wakeOnly;
    }

    internal void InvalidateWpfSourceForPortableRender(object? source)
    {
        if (_target == null)
        {
            return;
        }

        object? dirtySource = source ?? _wpfRootVisual;
        if (dirtySource != null)
        {
            _target.WpfInvalidationTracker.MarkDirty(dirtySource);
            return;
        }

        _target.WpfInvalidationTracker.MarkDirty();
    }

    internal bool TryRequestNativeLoopWakeup(Action continueEvents)
    {
        ArgumentNullException.ThrowIfNull(continueEvents);

        try
        {
            continueEvents();
            NativeLoopWakeupCount++;
            return true;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    internal bool TryProcessRenderSchedulerWakeup()
    {
        // Resize invalidation may synchronously notify the scheduler even for
        // an externally driven host. Do not bypass the framebuffer policy via
        // that wakeup while a native size setter/callback is still on the stack.
        if (_nativeSizeAssignmentDepth != 0 || _isRenderingLiveResize)
        {
            return false;
        }

        var window = _window;
        if (!ShouldProcessRenderSchedulerWakeupInline(
                _isDisposed,
                window != null,
                _isRendering,
                _isProcessingRenderSchedulerWakeup,
                _isNativeLoopRunning,
                _usesExternalNativeLoopPump))
        {
            return false;
        }

        try
        {
            if (!PlatformServices.Dispatcher.CheckAccess())
            {
                return false;
            }
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }

        _isProcessingRenderSchedulerWakeup = true;
        Exception? renderFailure = null;
        try
        {
            try
            {
                window!.DoRender();
            }
            catch (Exception ex) when (IsRecoverableDispatcherRenderException(ex))
            {
                RequestRenderAndWakeNativeLoop();
                return false;
            }

            return true;
        }
        catch (Exception error)
        {
            renderFailure = error;
            throw;
        }
        finally
        {
            _isProcessingRenderSchedulerWakeup = false;
            try { DisposeDeferredNativeWindowIfNeeded(); }
            catch (Exception) when (renderFailure != null)
            {
                // Do not replace the original render failure with cleanup.
            }
        }
    }

    internal static bool ShouldProcessRenderSchedulerWakeupInline(
        bool isDisposed,
        bool hasWindow,
        bool isRendering,
        bool isProcessingRenderSchedulerWakeup,
        bool isNativeLoopRunning,
        bool usesExternalNativeLoopPump)
    {
        // A running owner loop, and an externally pumped popup loop, each guarantee
        // their own render opportunity. Rendering inline from a Dispatcher/MediaContext
        // callback can recursively enter SurfacePresent and indefinitely starve the WPF
        // dispatcher during native pointer drags. Let the applicable loop render after
        // dispatcher/input processing returns instead.
        return !isDisposed
            && hasWindow
            && !isRendering
            && !isProcessingRenderSchedulerWakeup
            && !isNativeLoopRunning
            && !usesExternalNativeLoopPump;
    }

    internal void UseExternalNativeLoopPump()
    {
        _usesExternalNativeLoopPump = true;
    }

    internal static bool ShouldPumpNativeRenderBeforeEvents(
        bool usesExternalNativeLoopPump,
        bool hasPresentedFrame,
        bool shouldPumpNativeRender) =>
        !hasPresentedFrame ||
        (usesExternalNativeLoopPump && shouldPumpNativeRender);

    internal static bool ShouldUseNonBlockingNativeEventPoll(
        bool isNativeLoopRunning,
        bool usesExternalNativeLoopPump,
        bool isEventDriven) =>
        isNativeLoopRunning &&
        !usesExternalNativeLoopPump &&
        isEventDriven;

    private static bool IsRecoverableDispatcherRenderException(Exception exception)
    {
        var baseException = exception.GetBaseException();
        return baseException is InvalidOperationException invalidOperation &&
            invalidOperation.Message.IndexOf(
                "dispatcher processing is suspended",
                StringComparison.OrdinalIgnoreCase) >= 0;
    }

    internal bool UpdatePortablePresentationSourceDpiScale(double dpiScaleX, double dpiScaleY)
    {
        if (_portablePresentationSourceBridge == null)
        {
            return false;
        }

        if (!double.IsFinite(dpiScaleX) || dpiScaleX <= 0.0 ||
            !double.IsFinite(dpiScaleY) || dpiScaleY <= 0.0)
        {
            return false;
        }

        if (double.IsFinite(_portablePresentationSourceDpiScaleX) &&
            double.IsFinite(_portablePresentationSourceDpiScaleY) &&
            Math.Abs(_portablePresentationSourceDpiScaleX - dpiScaleX) < double.Epsilon &&
            Math.Abs(_portablePresentationSourceDpiScaleY - dpiScaleY) < double.Epsilon)
        {
            return false;
        }

        if (!_portablePresentationSourceBridge.TrySetDeviceScale(dpiScaleX, dpiScaleY))
        {
            return false;
        }

        _portablePresentationSourceDpiScaleX = dpiScaleX;
        _portablePresentationSourceDpiScaleY = dpiScaleY;
        if (Left is int nativeLogicalLeft && Top is int nativeLogicalTop)
        {
            UpdatePortablePresentationSourceClientOrigin(
                nativeLogicalLeft, nativeLogicalTop, new WpfDeviceScale(dpiScaleX, dpiScaleY));
        }
        // Unpositioned owners and legacy handle-only requests cannot participate
        // in the source-identity traversal above. Already updated popups are
        // no-ops here. Creation order keeps nested owners before their children.
        for (int i = 0; i < _portablePopupBridges.Count; i++)
        {
            _portablePopupBridges[i].TrySetDeviceScale(dpiScaleX, dpiScaleY);
        }

        InvalidateWpfRootVisualForPresentationSourceGeometryChange();
        return true;
    }

    internal bool UpdatePortablePresentationSourceClientSize(uint logicalWidth, uint logicalHeight)
    {
        if (_portablePresentationSourceBridge == null)
        {
            return false;
        }

        var clientWidth = (int)Math.Min((uint)int.MaxValue, Math.Max(1u, logicalWidth));
        var clientHeight = (int)Math.Min((uint)int.MaxValue, Math.Max(1u, logicalHeight));
        if (_portablePresentationSourceClientWidth == clientWidth &&
            _portablePresentationSourceClientHeight == clientHeight)
        {
            return false;
        }

        TraceResizeCheckpoint(ProGpuWpfResizeStage.SourceLayoutEntering, clientWidth, clientHeight);
        if (!_portablePresentationSourceBridge.TrySetClientSize(clientWidth, clientHeight))
        {
            TraceResizeCheckpoint(ProGpuWpfResizeStage.SourceLayoutRejected, clientWidth, clientHeight);
            return false;
        }
        TraceResizeCheckpoint(ProGpuWpfResizeStage.SourceLayoutReturned, clientWidth, clientHeight);

        _portablePresentationSourceClientWidth = clientWidth;
        _portablePresentationSourceClientHeight = clientHeight;
        InvalidateWpfRootVisualForPresentationSourceGeometryChange();
        return true;
    }

    internal bool UpdatePortablePresentationSourceClientOrigin(int x, int y)
        => UpdatePortablePresentationSourceClientOrigin(x, y, popupDeviceScale: null);

    private bool UpdatePortablePresentationSourceClientOrigin(int x, int y, WpfDeviceScale? popupDeviceScale)
    {
        WpfPortablePresentationSourceBridge? bridge = _portablePresentationSourceBridge;
        if (bridge == null)
        {
            return false;
        }

        bool originChanged = !_hasPortablePresentationSourceClientOrigin ||
            _portablePresentationSourceClientOriginX != x ||
            _portablePresentationSourceClientOriginY != y;
        if (originChanged && !bridge.TrySetClientOrigin(x, y))
        {
            return false;
        }

        int deviceX = ToDeviceScreenCoordinate(x, _portablePresentationSourceDpiScaleX);
        int deviceY = ToDeviceScreenCoordinate(y, _portablePresentationSourceDpiScaleY);
        UpdatePortablePopupOwnerOrigins(bridge.Source, deviceX, deviceY, popupDeviceScale);

        _portablePresentationSourceClientOriginX = x;
        _portablePresentationSourceClientOriginY = y;
        _hasPortablePresentationSourceClientOrigin = true;
        if (originChanged)
        {
            RequestRenderAndWakeNativeLoop();
        }

        return originChanged;
    }

    internal static int ToDeviceScreenCoordinate(int nativeLogicalCoordinate, double deviceScale)
    {
        double normalizedScale = double.IsFinite(deviceScale) && deviceScale > 0.0
            ? deviceScale
            : 1.0;
        double value = nativeLogicalCoordinate * normalizedScale;
        if (value <= int.MinValue)
        {
            return int.MinValue;
        }

        if (value >= int.MaxValue)
        {
            return int.MaxValue;
        }

        return (int)Math.Round(value, MidpointRounding.AwayFromZero);
    }

    private void InvalidateWpfRootVisualForPresentationSourceGeometryChange()
    {
        _forceFullWpfReplay = true;

        if (_target == null)
        {
            return;
        }

        _target.SceneRootVisual.Invalidate();
        _target.RetainedWpfVisualRoot.Invalidate();
        _target.RootVisual.Invalidate();

        if (_wpfRootVisual != null)
        {
            _target.WpfInvalidationTracker.MarkDirty(_wpfRootVisual);
        }
    }

    private void AttachPortablePresentationSourceBridge(
        WpfPortablePresentationSourceBridge bridge,
        double dpiScaleX,
        double dpiScaleY)
    {
        DisposePortablePresentationSourceBridge();
        _portablePresentationSourceBridge = bridge;
        _portablePresentationSourceDpiScaleX = dpiScaleX;
        _portablePresentationSourceDpiScaleY = dpiScaleY;
        _portablePresentationSourceClientWidth = -1;
        _portablePresentationSourceClientHeight = -1;
        _hasPortablePresentationSourceClientOrigin = false;
        bridge.SyncHostRootVisual();

        int? clientOriginX = Left;
        int? clientOriginY = Top;
        if (clientOriginX.HasValue && clientOriginY.HasValue)
        {
            UpdatePortablePresentationSourceClientOrigin(
                clientOriginX.Value,
                clientOriginY.Value);
        }
    }

    private void DisposePortablePresentationSourceBridge()
    {
        _portablePresentationSourceBridge?.Dispose();
        _portablePresentationSourceBridge = null;
        _portablePresentationSourceDpiScaleX = double.NaN;
        _portablePresentationSourceDpiScaleY = double.NaN;
        _portablePresentationSourceClientWidth = -1;
        _portablePresentationSourceClientHeight = -1;
        _hasPortablePresentationSourceClientOrigin = false;
    }

    internal bool TryCreatePortablePopup(
        PortablePopupCreateRequest request,
        out object? presentationSource)
    {
        presentationSource = null;
        if (_isDisposed ||
            request == null ||
            !OwnsPortablePopupOwner(request.OwnerPresentationSource, request.OwnerHandle))
        {
            return false;
        }

        WpfPortablePopupBridge? ownerPopup = null;
        if (request.OwnerPresentationSource != null)
        {
            TryFindPortablePopup(request.OwnerPresentationSource, out ownerPopup);
        }

        if (!WpfPortablePopupBridge.TryCreate(this, request, ownerPopup, out var bridge))
        {
            return false;
        }

        _portablePopupBridges.Add(bridge!);
        presentationSource = bridge!.Source;
        RequestRenderAndWakeNativeLoop();
        return true;
    }

    internal bool TrySetPortablePopupPosition(object presentationSource, int x, int y)
    {
        if (!TryFindPortablePopup(presentationSource, out var popup))
        {
            return false;
        }

        popup.TrySetPosition(x, y);
        UpdatePortablePopupOwnerOrigins(presentationSource, x, y);
        return true;
    }

    internal bool TryGetPortablePopupPlacementBounds(object presentationSource, PortableRect targetBounds,
        out PortablePopupPlacementBounds bounds)
    {
        bounds = default;
        return !_isDisposed && TryFindPortablePopup(presentationSource, out var popup) &&
            popup.TryGetPlacementBounds(targetBounds, out bounds);
    }

    private void UpdatePortablePopupOwnerOrigins(
        object ownerPresentationSource,
        int ownerClientScreenDeviceX,
        int ownerClientScreenDeviceY,
        WpfDeviceScale? deviceScale = null)
    {
        for (int i = 0; i < _portablePopupBridges.Count; i++)
        {
            WpfPortablePopupBridge popup = _portablePopupBridges[i];
            if (!popup.TrySetOwnerClientGeometry(
                    ownerPresentationSource,
                    ownerClientScreenDeviceX,
                    ownerClientScreenDeviceY,
                    deviceScale))
            {
                continue;
            }

            UpdatePortablePopupOwnerOrigins(popup.Source, popup.X, popup.Y, deviceScale);
        }
    }

    internal bool TrySetPortablePopupSize(object presentationSource, int width, int height)
    {
        if (!TryFindPortablePopup(presentationSource, out var popup))
        {
            return false;
        }

        popup.TrySetSize(width, height);
        return true;
    }

    internal bool TryShowPortablePopup(object presentationSource)
    {
        if (!TryFindPortablePopup(presentationSource, out var popup))
        {
            return false;
        }

        popup.TryShow();
        return true;
    }

    internal bool TryHidePortablePopup(object presentationSource)
    {
        if (!TryFindPortablePopup(presentationSource, out var popup))
        {
            return false;
        }

        popup.TryHide();
        return true;
    }

    internal bool TrySetPortablePopupHitTestable(object presentationSource, bool hitTestable)
    {
        if (!TryFindPortablePopup(presentationSource, out var popup))
        {
            return false;
        }

        popup.TrySetHitTestable(hitTestable);
        return true;
    }

    internal bool TryDestroyPortablePopup(object presentationSource)
    {
        if (!TryFindPortablePopup(presentationSource, out var popup))
        {
            return false;
        }

        _portablePopupBridges.Remove(popup);
        popup.Dispose();
        InvalidateNativeMilPopups();
        RequestRenderAndWakeNativeLoop();
        return true;
    }

    internal void ClearPortablePopups()
    {
        if (_portablePopupBridges.Count == 0)
        {
            return;
        }

        DisposePortablePopupBridges();
        RequestRenderAndWakeNativeLoop();
    }

    private bool OwnsPortablePopupOwner(object? ownerPresentationSource, IntPtr ownerHandle)
    {
        // An explicit source is authoritative. Handle-only lookup is a legacy
        // contract and must not let another registered window claim this owner.
        var rootBridge = _portablePresentationSourceBridge;
        if (rootBridge != null &&
            (ReferenceEquals(ownerPresentationSource, rootBridge.Source) ||
             (ownerPresentationSource == null && ownerHandle != IntPtr.Zero && ownerHandle == rootBridge.Handle)))
        {
            return true;
        }

        for (int i = 0; i < _portablePopupBridges.Count; i++)
        {
            var popup = _portablePopupBridges[i];
            if (ReferenceEquals(ownerPresentationSource, popup.Source) ||
                (ownerPresentationSource == null && ownerHandle != IntPtr.Zero && ownerHandle == popup.Handle))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryFindPortablePopup(object presentationSource, out WpfPortablePopupBridge popup)
    {
        if (presentationSource != null)
        {
            for (int i = _portablePopupBridges.Count - 1; i >= 0; i--)
            {
                popup = _portablePopupBridges[i];
                if (ReferenceEquals(presentationSource, popup.Source))
                {
                    return true;
                }
            }
        }

        popup = null!;
        return false;
    }

    private void DisposePortablePopupService()
    {
        _portablePopupServiceRegistration?.Dispose();
        _portablePopupServiceRegistration = null;
        DisposePortablePopupBridges();
    }

    private void DisposePortablePopupBridges()
    {
        for (int i = _portablePopupBridges.Count - 1; i >= 0; i--)
        {
            _portablePopupBridges[i].Dispose();
        }

        _portablePopupBridges.Clear();
        _nativeMilPopupScratch.Clear();
        InvalidateNativeMilPopups();
    }

    private void DisposeOwnedRenderScheduler()
    {
        if (_ownsRenderScheduler && _wpfRenderScheduler is IDisposable disposable)
        {
            disposable.Dispose();
        }

        _ownsRenderScheduler = false;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
    }

    private void ShowCore(bool requestRenderWhenInitialized)
    {
        VerifyNativeVisibilityRelease();
        _isHostVisible = true;
        EnsureWindow();

        if (!_window!.IsInitialized)
        {
            _window.Initialize();
        }
        else if (requestRenderWhenInitialized)
        {
            RequestRenderAndWakeNativeLoop();
        }
        ShowNativeWindow(showActivated: true);
    }

    private static IDisposable? RegisterDefaultRenderDataSinkProvider(
        ProGpuWpfDrawingFrame drawingFrame,
        IWpfImageSourceAdapter? imageSourceAdapter)
    {
        return drawingFrame.TryRegisterRenderDataSinkProvider(imageSourceAdapter, out IDisposable? registration)
            ? registration
            : null;
    }

    private static IWpfRenderScheduler CreateDefaultRenderScheduler(
        IWpfPlatformServices platformServices,
        out bool ownsScheduler)
    {
        try
        {
            ownsScheduler = true;
            return new DispatcherWpfRenderScheduler(
                platformServices.Dispatcher,
                platformServices.Timers);
        }
        catch (PlatformNotSupportedException)
        {
            ownsScheduler = false;
            return new CoalescingWpfRenderScheduler();
        }
    }

    private static SilkWindowState ToSilkWindowState(ProGpuWpfWindowState windowState)
    {
        return windowState switch
        {
            ProGpuWpfWindowState.Minimized => SilkWindowState.Minimized,
            ProGpuWpfWindowState.Maximized => SilkWindowState.Maximized,
            _ => SilkWindowState.Normal
        };
    }

    private static SilkWindowBorder ToSilkWindowBorder(ProGpuWpfWindowBorder windowBorder)
    {
        return windowBorder switch
        {
            ProGpuWpfWindowBorder.Fixed => SilkWindowBorder.Fixed,
            ProGpuWpfWindowBorder.Hidden => SilkWindowBorder.Hidden,
            ProGpuWpfWindowBorder.HiddenResizable => SilkWindowBorder.Hidden,
            _ => SilkWindowBorder.Resizable
        };
    }

    private void ApplyWindowBorderToController()
    {
        if (_windowController == null)
        {
            return;
        }

        bool hidden = _windowBorder is
            ProGpuWpfWindowBorder.Hidden or
            ProGpuWpfWindowBorder.HiddenResizable;
        bool resizable = _windowBorder is
            ProGpuWpfWindowBorder.Resizable or
            ProGpuWpfWindowBorder.HiddenResizable;
        _windowController.SetDecorations(
            hidden ? NativeWindowDecorations.None : NativeWindowDecorations.Full);
        _windowController.SetCanResize(resizable);
        _windowController.SetCanMinimize(_canMinimize);
        _windowController.SetCanMaximize(_canMaximize);
        if (_closeButtonEnabled is { } closeEnabled)
            _windowController.SetCloseButtonEnabled(closeEnabled);
    }
}
