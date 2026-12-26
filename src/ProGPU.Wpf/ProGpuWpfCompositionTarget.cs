using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using ProGPU.Wpf.Interop;
using Silk.NET.WebGPU;
using Silk.NET.Windowing;
using System.Windows.Media.ProGPU.Composition;
using System.Windows.Media.ProGPU.Composition.Mil;
using MediaDrawingContext = System.Windows.Media.DrawingContext;
using ProGpuContainerVisual = global::ProGPU.Scene.ContainerVisual;
using ProGpuCompositor = global::ProGPU.Scene.Compositor;
using ProGpuDrawingVisual = global::ProGPU.Scene.DrawingVisual;
using ProGpuHitTestDeviceIndex = global::ProGPU.Vector.GpuHitTestDeviceIndex;
using ProGpuHitTestIndex = global::ProGPU.Vector.GpuHitTestIndex;
using ProGpuHitTestResult = global::ProGPU.Vector.GpuHitTestResult;
using ProGpuRenderTargetViewport = global::ProGPU.Scene.RenderTargetViewport;
using ProGpuWgpuContext = global::ProGPU.Backend.WgpuContext;

namespace System.Windows.Media.ProGPU;

public unsafe sealed class ProGpuWpfCompositionTarget : IDisposable
{
    private const int HitTestStackResultLimit = 64;

    private readonly WpfVisualTreeRenderer _visualTreeRenderer = new();
    private readonly bool _ownsContext;
    private readonly bool _ownsCompositor;
    private readonly WpfShaderEffectSamplerTextureCache _shaderEffectSamplerTextureCache;
    private readonly WpfBitmapCacheRasterPolicySource _cacheRasterPolicySource;
    internal Func<global::System.Windows.Media.ProGPU.Platform.IWpfMonitorService> CacheRasterMonitors { get; set; } =
        static () => global::System.Windows.Media.ProGPU.Platform.CrossPlatformWpfPlatformServices.Instance.Monitors;
    private IWpfImageSourceAdapter? _frameImageSourceAdapterSource;
    private WpfShaderEffectSamplerImageSourceAdapter? _frameImageSourceAdapter;
    private bool _isDisposed;

    public ProGpuWgpuContext Context { get; }

    public ProGpuCompositor Compositor { get; }

    public ProGpuContainerVisual SceneRootVisual { get; } = new();

    public ProGpuContainerVisual RetainedWpfVisualRoot { get; } = new();

    public ProGpuContainerVisual PopupRetainedWpfVisualRoot { get; } = new();

    public ProGpuDrawingVisual RootVisual { get; } = new();

    public event EventHandler? RenderInvalidated;

    public IWpfImageSourceAdapter? WpfImageSourceAdapter { get; set; }

    public WpfVisualInvalidationTracker WpfInvalidationTracker { get; } = new();

    public WpfRetainedVisualBranchMap RetainedVisualBranchMap { get; } = new();

    public WpfGpuHitTestOwnerMap GpuHitTestOwnerMap { get; } = new();

    public long SceneChangeVersion => SceneRootVisual.ChangeVersion;

    public long RetainedWpfChangeVersion => RetainedWpfVisualRoot.ChangeVersion;

    public long FlatDrawingChangeVersion => RootVisual.ChangeVersion;

    public int DirtySourceCount => WpfInvalidationTracker.DirtySourceCount;

    public object? LastDirtySource => WpfInvalidationTracker.LastDirtySource;

    public int RetainedVisualBranchSourceCount => RetainedVisualBranchMap.SourceCount;

    public int RetainedVisualBranchCount => RetainedVisualBranchMap.VisualCount;

    public ProGpuHitTestIndex? LastGpuHitTestIndex => Compositor.LastHitTestIndex;
    public ProGpuHitTestDeviceIndex? LastGpuHitTestDeviceIndex => Compositor.LastHitTestDeviceIndex;

    public int LastRetainedBranchInvalidationCount { get; private set; }

    public int LastRetainedBranchDirtySourceCount { get; private set; }

    public int LastRetainedBranchMappedSourceCount { get; private set; }

    public int LastRetainedBranchUnmappedSourceCount { get; private set; }

    public int LastRetainedBranchSharedWithCleanSourceVisualCount { get; private set; }

    public int LastRetainedBranchReplayTargetConflictCount { get; private set; }

    public bool LastRetainedBranchInvalidationUsedFallback { get; private set; }

    private readonly List<global::ProGPU.Scene.Rect> _lastDirtyBranchDamageRects = new(4);
    internal bool HasLastDirtyBranchDamageRects { get; private set; }
    internal ReadOnlySpan<global::ProGPU.Scene.Rect> LastDirtyBranchDamageRects =>
        HasLastDirtyBranchDamageRects
            ? CollectionsMarshal.AsSpan(_lastDirtyBranchDamageRects)
            : ReadOnlySpan<global::ProGPU.Scene.Rect>.Empty;

    internal WpfViewport3DTextureCache Viewport3DTextureCache { get; }

    internal void GetWpfTextureCacheMemoryDiagnostics(
        out int viewport3DTextureSetCount,
        out ulong viewport3DTextureBytes,
        out int shaderSamplerTextureCount,
        out ulong shaderSamplerTextureBytes)
    {
        Viewport3DTextureCache.GetMemoryDiagnostics(
            out viewport3DTextureSetCount,
            out viewport3DTextureBytes);
        _shaderEffectSamplerTextureCache.GetMemoryDiagnostics(
            out shaderSamplerTextureCount,
            out shaderSamplerTextureBytes);
    }

    public ProGpuWpfCompositionTarget(
        ProGpuWgpuContext context,
        ProGpuCompositor compositor,
        bool ownsContext = false,
        bool ownsCompositor = false)
    {
        Context = context ?? throw new ArgumentNullException(nameof(context));
        Compositor = compositor ?? throw new ArgumentNullException(nameof(compositor));
        _ownsContext = ownsContext;
        _ownsCompositor = ownsCompositor;
        Viewport3DTextureCache = new WpfViewport3DTextureCache(Context);
        _cacheRasterPolicySource = new WpfBitmapCacheRasterPolicySource(Context, () => CacheRasterMonitors());
        _shaderEffectSamplerTextureCache = new WpfShaderEffectSamplerTextureCache(
            Context,
            Compositor,
            Viewport3DTextureCache,
            _cacheRasterPolicySource.CaptureFrame);
        WpfInvalidationTracker.Invalidated += OnWpfSourceInvalidated;
        ResetSceneRoot();
    }

    public static ProGpuWpfCompositionTarget CreateHeadless(TextureFormat renderFormat = TextureFormat.Rgba8Unorm)
    {
        var context = new ProGpuWgpuContext();
        context.Initialize(null);

        return new ProGpuWpfCompositionTarget(
            context,
            new ProGpuCompositor(
                context,
                renderFormat,
                global::ProGPU.Scene.CompositorOptions.Default with { DeferGpuHitTestIndexToQuery = true }),
            ownsContext: true,
            ownsCompositor: true);
    }

    public static ProGpuWpfCompositionTarget CreateForWindow(IWindow window)
    {
        return CreateForWindow(window, sharedDeviceContext: null, compositorOptions: null);
    }

    internal static ProGpuWpfCompositionTarget CreateForWindow(
        IWindow window,
        ProGpuWgpuContext? sharedDeviceContext,
        global::ProGPU.Scene.CompositorOptions? compositorOptions,
        global::ProGPU.Backend.WgpuNativeBackendOptions? nativeBackendOptions = null,
        global::ProGPU.Backend.WgpuDx12CompilerOptions? dx12CompilerOptions = null)
    {
        ArgumentNullException.ThrowIfNull(window);

        var context = CreateDeviceContext(nativeBackendOptions, sharedDeviceContext, dx12CompilerOptions);
        ProGpuCompositor? compositor = null;
        try
        {
            if (sharedDeviceContext == null)
            {
                context.Initialize(window);
            }
            else
            {
                context.InitializeSharedDevice(window, sharedDeviceContext);
            }

            compositor = new ProGpuCompositor(
                context,
                context.SwapChainFormat,
                compositorOptions ??
                (global::ProGPU.Scene.CompositorOptions.Default with { DeferGpuHitTestIndexToQuery = true }));
            return new ProGpuWpfCompositionTarget(
                context, compositor, ownsContext: true, ownsCompositor: true);
        }
        catch
        {
            compositor?.Dispose();
            context.Dispose();
            throw;
        }
    }

    internal static ProGpuWgpuContext CreateDeviceContext(
        global::ProGPU.Backend.WgpuNativeBackendOptions? requested,
        ProGpuWgpuContext? deviceOwner,
        global::ProGPU.Backend.WgpuDx12CompilerOptions? compiler = null)
    {
        var inherited = requested ?? deviceOwner?.NativeBackendOptions;
        var inheritedCompiler = compiler ?? deviceOwner?.Dx12CompilerOptions;
        if (inheritedCompiler is null)
            return inherited is null
                ? new ProGpuWgpuContext()
                : new ProGpuWgpuContext { NativeBackendOptions = inherited };
        return inherited is null
            ? new ProGpuWgpuContext { Dx12CompilerOptions = inheritedCompiler }
            : new ProGpuWgpuContext
            {
                NativeBackendOptions = inherited,
                Dx12CompilerOptions = inheritedCompiler
            };
    }

    public MediaDrawingContext OpenDrawingContext(uint pixelWidth, uint pixelHeight)
    {
        ThrowIfDisposed();

        return BeginDrawingFrame(pixelWidth, pixelHeight).OpenDrawingContext();
    }

    public ProGpuWpfDrawingFrame BeginDrawingFrame(uint pixelWidth, uint pixelHeight)
    {
        return BeginDrawingFrame(pixelWidth, pixelHeight, clearRetainedWpfVisualRoot: true);
    }

    internal ProGpuWpfDrawingFrame BeginDrawingFrame(
        uint pixelWidth,
        uint pixelHeight,
        bool clearRetainedWpfVisualRoot)
    {
        return BeginDrawingFrame(
            pixelWidth,
            pixelHeight,
            clearRetainedWpfVisualRoot,
            logicalWidth: 0,
            logicalHeight: 0,
            dpiScaleX: 1.0,
            dpiScaleY: 1.0);
    }

    internal ProGpuWpfDrawingFrame BeginDrawingFrame(
        uint pixelWidth,
        uint pixelHeight,
        bool clearRetainedWpfVisualRoot,
        uint logicalWidth,
        uint logicalHeight,
        double dpiScaleX,
        double dpiScaleY)
    {
        ThrowIfDisposed();
        if (clearRetainedWpfVisualRoot)
        {
            _shaderEffectSamplerTextureCache.Clear();
        }

        return new ProGpuWpfDrawingFrame(
            SceneRootVisual,
            RetainedWpfVisualRoot,
            PopupRetainedWpfVisualRoot,
            RootVisual,
            pixelWidth,
            pixelHeight,
            Context,
            Viewport3DTextureCache,
            clearRetainedWpfVisualRoot,
            RetainedVisualBranchMap,
            logicalWidth,
            logicalHeight,
            dpiScaleX,
            dpiScaleY,
            GpuHitTestOwnerMap);
    }

    public WpfCompositionDrawingContext OpenCompositionDrawingContext(uint pixelWidth, uint pixelHeight)
    {
        ThrowIfDisposed();
        return BeginDrawingFrame(pixelWidth, pixelHeight).OpenCompositionDrawingContext();
    }

    public WpfCompositionDrawingContext CreateCompositionDrawingContext(MediaDrawingContext drawingContext)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(drawingContext);
        return new WpfCompositionDrawingContext(
            new ProGpuCompositionCommandSink(drawingContext, Context, Viewport3DTextureCache));
    }

    public WpfVisualReplayResult ReplayVisualSubtree(
        object rootVisual,
        uint pixelWidth,
        uint pixelHeight,
        IWpfMilResourceResolver? resources = null,
        IWpfImageSourceAdapter? imageSourceAdapter = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(rootVisual);

        WpfInvalidationTracker.AttachIfChanged(rootVisual);
        ProGpuWpfDrawingFrame drawingFrame = BeginDrawingFrame(pixelWidth, pixelHeight);
        IWpfImageSourceAdapter? activeImageSourceAdapter = CreateFrameImageSourceAdapter(
            imageSourceAdapter ?? WpfImageSourceAdapter, 1f,
            CreateDrawingTargetFrame(drawingFrame));
        using IDisposable? renderDataSinkProviderRegistration = drawingFrame.TryRegisterRenderDataSinkProvider(activeImageSourceAdapter, out IDisposable? registration)
            ? registration
            : null;
        using var sink = drawingFrame.OpenCompositionCommandSink(null);
        return ReplayVisualSubtreeCore(
            rootVisual,
            sink,
            resources,
            activeImageSourceAdapter);
    }

    public WpfVisualReplayResult ReplayVisualSubtreeRetained(
        object rootVisual,
        uint pixelWidth,
        uint pixelHeight,
        IWpfMilResourceResolver? resources = null,
        IWpfImageSourceAdapter? imageSourceAdapter = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(rootVisual);

        ProGpuWpfDrawingFrame drawingFrame = BeginDrawingFrame(pixelWidth, pixelHeight);
        IWpfImageSourceAdapter? activeImageSourceAdapter = CreateFrameImageSourceAdapter(
            imageSourceAdapter ?? WpfImageSourceAdapter, 1f,
            CreateDrawingTargetFrame(drawingFrame));
        using IDisposable? renderDataSinkProviderRegistration = drawingFrame.TryRegisterRenderDataSinkProvider(activeImageSourceAdapter, out IDisposable? registration)
            ? registration
            : null;
        using var sink = new ProGpuRetainedCompositionCommandSink(
            drawingFrame,
            Context,
            Viewport3DTextureCache);
        return ReplayVisualSubtreeCore(
            rootVisual,
            sink,
            resources,
            activeImageSourceAdapter);
    }

    public WpfVisualReplayResult ReplayVisualSubtree(
        object rootVisual,
        IWpfCompositionCommandSink sink,
        IWpfMilResourceResolver? resources = null,
        IWpfImageSourceAdapter? imageSourceAdapter = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(rootVisual);
        ArgumentNullException.ThrowIfNull(sink);

        return ReplayVisualSubtreeCore(
            rootVisual,
            sink,
            resources,
            CreateFrameImageSourceAdapter(imageSourceAdapter ?? WpfImageSourceAdapter));
    }

    internal WpfVisualReplayResult ReplayVisualSubtreeUntracked(
        object rootVisual,
        IWpfCompositionCommandSink sink,
        IWpfMilResourceResolver? resources = null,
        IWpfImageSourceAdapter? imageSourceAdapter = null,
        bool includePortablePopupRoots = false)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(rootVisual);
        ArgumentNullException.ThrowIfNull(sink);

        return ReplayVisualSubtreeCore(
            rootVisual,
            sink,
            resources,
            CreateFrameImageSourceAdapter(imageSourceAdapter ?? WpfImageSourceAdapter),
            trackInvalidationRoot: false,
            includePortablePopupRoots);
    }

    internal WpfVisualReplayResult ReplayVisualSubtreeTracked(
        object rootVisual,
        IWpfCompositionCommandSink sink,
        IWpfMilResourceResolver? resources,
        IWpfImageSourceAdapter? imageSourceAdapter,
        bool includePortablePopupRoots)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(rootVisual);
        ArgumentNullException.ThrowIfNull(sink);

        return ReplayVisualSubtreeCore(
            rootVisual,
            sink,
            resources,
            CreateFrameImageSourceAdapter(imageSourceAdapter ?? WpfImageSourceAdapter),
            trackInvalidationRoot: true,
            includePortablePopupRoots);
    }

    public void Render(uint pixelWidth, uint pixelHeight, TextureView* targetView)
    {
        ThrowIfDisposed();

        if (targetView == null)
        {
            throw new ArgumentNullException(nameof(targetView));
        }

        pixelWidth = Math.Max(1, pixelWidth);
        pixelHeight = Math.Max(1, pixelHeight);
        var logicalWidth = ResolveLogicalRenderDimension(SceneRootVisual.Size.X, RootVisual.Size.X, RetainedWpfVisualRoot.Size.X, pixelWidth);
        var logicalHeight = ResolveLogicalRenderDimension(SceneRootVisual.Size.Y, RootVisual.Size.Y, RetainedWpfVisualRoot.Size.Y, pixelHeight);
        var dpiScaleX = pixelWidth / (double)logicalWidth;
        var dpiScaleY = pixelHeight / (double)logicalHeight;
        var dpiScale = (float)((dpiScaleX + dpiScaleY) / 2.0);

        Render(logicalWidth, logicalHeight, pixelWidth, pixelHeight, dpiScale, targetView);
    }

    public void Render(
        uint logicalWidth,
        uint logicalHeight,
        uint pixelWidth,
        uint pixelHeight,
        float dpiScale,
        TextureView* targetView)
    {
        Render(
            logicalWidth,
            logicalHeight,
            pixelWidth,
            pixelHeight,
            ProGpuRenderTargetViewport.Full(pixelWidth, pixelHeight),
            dpiScale,
            targetView);
    }

    public void Render(
        uint logicalWidth,
        uint logicalHeight,
        uint pixelWidth,
        uint pixelHeight,
        ProGpuRenderTargetViewport renderTargetViewport,
        float dpiScale,
        TextureView* targetView)
    {
        ThrowIfDisposed();

        if (targetView == null)
        {
            throw new ArgumentNullException(nameof(targetView));
        }

        logicalWidth = Math.Max(1, logicalWidth);
        logicalHeight = Math.Max(1, logicalHeight);
        pixelWidth = Math.Max(1, pixelWidth);
        pixelHeight = Math.Max(1, pixelHeight);
        var sourceTargetFrame = new WpfShaderEffectTargetFrame(logicalWidth, logicalHeight,
            pixelWidth, pixelHeight, renderTargetViewport);
        // Source replay can precede rendering in explicit target callers. Never
        // use secondary textures captured for a different receiving target.
        if (_frameImageSourceAdapter?.TargetFrame != sourceTargetFrame &&
            !_shaderEffectSamplerTextureCache.HasSourceTargetFrame(sourceTargetFrame))
            throw new InvalidOperationException("Source shader samplers must be replayed for the actual receiving target before rendering.");
        SceneRootVisual.Size = new Vector2(logicalWidth, logicalHeight);
        RetainedWpfVisualRoot.Size = new Vector2(logicalWidth, logicalHeight);
        PopupRetainedWpfVisualRoot.Size = new Vector2(logicalWidth, logicalHeight);
        RootVisual.Size = new Vector2(logicalWidth, logicalHeight);

        Compositor.RenderScene(
            SceneRootVisual,
            logicalWidth,
            logicalHeight,
            pixelWidth,
            pixelHeight,
            renderTargetViewport,
            dpiScale,
            targetView);
    }

    internal void RenderRetained(
        uint logicalWidth,
        uint logicalHeight,
        uint pixelWidth,
        uint pixelHeight,
        ProGpuRenderTargetViewport renderTargetViewport,
        float dpiScale,
        TextureView* targetView,
        ReadOnlySpan<global::ProGPU.Scene.Rect> damageRects,
        bool forceFullRedraw = false)
    {
        ThrowIfDisposed();

        if (targetView == null)
        {
            throw new ArgumentNullException(nameof(targetView));
        }

        logicalWidth = Math.Max(1, logicalWidth);
        logicalHeight = Math.Max(1, logicalHeight);
        pixelWidth = Math.Max(1, pixelWidth);
        pixelHeight = Math.Max(1, pixelHeight);
        var sourceTargetFrame = new WpfShaderEffectTargetFrame(logicalWidth, logicalHeight,
            pixelWidth, pixelHeight, renderTargetViewport);
        if (_frameImageSourceAdapter?.TargetFrame != sourceTargetFrame &&
            !_shaderEffectSamplerTextureCache.HasSourceTargetFrame(sourceTargetFrame))
            throw new InvalidOperationException("Source shader samplers must be replayed for the actual receiving target before rendering.");
        SceneRootVisual.Size = new Vector2(logicalWidth, logicalHeight);
        RetainedWpfVisualRoot.Size = new Vector2(logicalWidth, logicalHeight);
        PopupRetainedWpfVisualRoot.Size = new Vector2(logicalWidth, logicalHeight);
        RootVisual.Size = new Vector2(logicalWidth, logicalHeight);

        Compositor.RenderSceneRetained(
            SceneRootVisual,
            logicalWidth,
            logicalHeight,
            pixelWidth,
            pixelHeight,
            renderTargetViewport,
            dpiScale,
            targetView,
            damageRects,
            forceFullRedraw);
    }

    public bool TryHitTestPoint(Vector2 logicalPoint, out ProGpuHitTestResult result)
    {
        ThrowIfDisposed();
        return Compositor.TryHitTestPoint(logicalPoint, out result);
    }

    public bool TryHitTestOwner(Vector2 logicalPoint, out object? owner, out ProGpuHitTestResult result)
    {
        ThrowIfDisposed();
        Span<ProGpuHitTestResult> results = stackalloc ProGpuHitTestResult[1];
        if (!Compositor.TryHitTestPointAll(logicalPoint, results, out int hitCount, out var summary))
        {
            owner = null;
            result = default;
            return false;
        }

        if (TryResolveFirstHitTestOwner(results, hitCount, out owner, out result))
        {
            return true;
        }

        if (ShouldRetryHitTestOwnerResolution(
                resolvedCount: 0,
                requestedCount: 1,
                hitCount,
                summary,
                resultCapacity: 1))
        {
            int expandedCapacity = GetExpandedHitTestResultCapacity(summary, currentCapacity: 1);
            ProGpuHitTestResult[]? rentedExpandedResults = null;
            try
            {
                Span<ProGpuHitTestResult> expandedResults = RentHitTestResults(expandedCapacity, out rentedExpandedResults);
                if (Compositor.TryHitTestPointAll(logicalPoint, expandedResults, out int expandedHitCount, out var expandedSummary))
                {
                    if (TryResolveFirstHitTestOwner(expandedResults, expandedHitCount, out owner, out result))
                    {
                        return true;
                    }

                    summary = expandedSummary;
                }
            }
            finally
            {
                ReturnHitTestResults(rentedExpandedResults);
            }
        }

        owner = null;
        result = summary;
        return false;
    }

    public bool TryHitTestOwners(
        Vector2 logicalPoint,
        Span<object?> owners,
        out int ownerCount,
        out ProGpuHitTestResult summary)
    {
        ThrowIfDisposed();
        ownerCount = 0;
        summary = default;
        if (owners.IsEmpty)
        {
            return false;
        }

        int resultCapacity = GetHitTestResultCapacity(owners.Length);
        ProGpuHitTestResult[]? rentedResults = null;
        Span<ProGpuHitTestResult> results = resultCapacity <= HitTestStackResultLimit
            ? stackalloc ProGpuHitTestResult[resultCapacity]
            : RentHitTestResults(resultCapacity, out rentedResults);
        try
        {
            if (!Compositor.TryHitTestPointAll(logicalPoint, results, out int hitCount, out summary))
            {
                return false;
            }

            ownerCount = CopyHitTestOwners(results, hitCount, owners);
            if (ShouldRetryHitTestOwnerResolution(ownerCount, owners.Length, hitCount, summary, resultCapacity))
            {
                int expandedCapacity = GetExpandedHitTestResultCapacity(summary, resultCapacity);
                if (expandedCapacity > resultCapacity)
                {
                    ProGpuHitTestResult[]? rentedExpandedResults = null;
                    try
                    {
                        Span<ProGpuHitTestResult> expandedResults = RentHitTestResults(expandedCapacity, out rentedExpandedResults);
                        if (Compositor.TryHitTestPointAll(logicalPoint, expandedResults, out int expandedHitCount, out var expandedSummary))
                        {
                            ownerCount = CopyHitTestOwners(expandedResults, expandedHitCount, owners);
                            summary = expandedSummary;
                        }
                    }
                    finally
                    {
                        ReturnHitTestResults(rentedExpandedResults);
                    }
                }
            }

            return true;
        }
        finally
        {
            ReturnHitTestResults(rentedResults);
        }
    }

    public bool TryQueryHitTestBoundsOwners(
        Vector2 logicalMin,
        Vector2 logicalMax,
        Span<object?> owners,
        out int ownerCount,
        out ProGpuHitTestResult summary)
    {
        ThrowIfDisposed();
        ownerCount = 0;
        summary = default;
        if (owners.IsEmpty)
        {
            return false;
        }

        int resultCapacity = GetHitTestResultCapacity(owners.Length);
        ProGpuHitTestResult[]? rentedResults = null;
        Span<ProGpuHitTestResult> results = resultCapacity <= HitTestStackResultLimit
            ? stackalloc ProGpuHitTestResult[resultCapacity]
            : RentHitTestResults(resultCapacity, out rentedResults);
        try
        {
            if (!Compositor.TryQueryHitTestBoundsAll(logicalMin, logicalMax, results, out int hitCount, out summary))
            {
                return false;
            }

            ownerCount = CopyHitTestOwners(results, hitCount, owners);
            if (ShouldRetryHitTestOwnerResolution(ownerCount, owners.Length, hitCount, summary, resultCapacity))
            {
                int expandedCapacity = GetExpandedHitTestResultCapacity(summary, resultCapacity);
                if (expandedCapacity > resultCapacity)
                {
                    ProGpuHitTestResult[]? rentedExpandedResults = null;
                    try
                    {
                        Span<ProGpuHitTestResult> expandedResults = RentHitTestResults(expandedCapacity, out rentedExpandedResults);
                        if (Compositor.TryQueryHitTestBoundsAll(logicalMin, logicalMax, expandedResults, out int expandedHitCount, out var expandedSummary))
                        {
                            ownerCount = CopyHitTestOwners(expandedResults, expandedHitCount, owners);
                            summary = expandedSummary;
                        }
                    }
                    finally
                    {
                        ReturnHitTestResults(rentedExpandedResults);
                    }
                }
            }

            return true;
        }
        finally
        {
            ReturnHitTestResults(rentedResults);
        }
    }

    public bool TryQueryHitTestBoundsCandidates(
        Vector2 logicalMin,
        Vector2 logicalMax,
        Span<object?> candidates,
        out int candidateCount,
        out ProGpuHitTestResult summary)
    {
        ThrowIfDisposed();
        candidateCount = 0;
        summary = default;
        if (candidates.IsEmpty)
        {
            return false;
        }

        int resultCapacity = GetHitTestResultCapacity(candidates.Length);
        ProGpuHitTestResult[]? rentedResults = null;
        Span<ProGpuHitTestResult> results = resultCapacity <= HitTestStackResultLimit
            ? stackalloc ProGpuHitTestResult[resultCapacity]
            : RentHitTestResults(resultCapacity, out rentedResults);
        try
        {
            if (!Compositor.TryQueryHitTestBoundsAll(logicalMin, logicalMax, results, out int hitCount, out summary))
            {
                return false;
            }

            candidateCount = CopyGeometryHitTestCandidates(results, hitCount, candidates);
            if (ShouldRetryHitTestOwnerResolution(candidateCount, candidates.Length, hitCount, summary, resultCapacity))
            {
                int expandedCapacity = GetExpandedHitTestResultCapacity(summary, resultCapacity);
                if (expandedCapacity > resultCapacity)
                {
                    ProGpuHitTestResult[]? rentedExpandedResults = null;
                    try
                    {
                        Span<ProGpuHitTestResult> expandedResults = RentHitTestResults(expandedCapacity, out rentedExpandedResults);
                        if (Compositor.TryQueryHitTestBoundsAll(logicalMin, logicalMax, expandedResults, out int expandedHitCount, out var expandedSummary))
                        {
                            candidateCount = CopyGeometryHitTestCandidates(expandedResults, expandedHitCount, candidates);
                            summary = expandedSummary;
                        }
                    }
                    finally
                    {
                        ReturnHitTestResults(rentedExpandedResults);
                    }
                }
            }

            return true;
        }
        finally
        {
            ReturnHitTestResults(rentedResults);
        }
    }

    public bool TryQueryHitTestEllipseCandidates(
        Vector2 logicalMin,
        Vector2 logicalMax,
        Span<object?> candidates,
        out int candidateCount,
        out ProGpuHitTestResult summary)
    {
        ThrowIfDisposed();
        candidateCount = 0;
        summary = default;
        if (candidates.IsEmpty)
        {
            return false;
        }

        int resultCapacity = GetHitTestResultCapacity(candidates.Length);
        ProGpuHitTestResult[]? rentedResults = null;
        Span<ProGpuHitTestResult> results = resultCapacity <= HitTestStackResultLimit
            ? stackalloc ProGpuHitTestResult[resultCapacity]
            : RentHitTestResults(resultCapacity, out rentedResults);
        try
        {
            if (!Compositor.TryQueryHitTestEllipseAll(logicalMin, logicalMax, results, out int hitCount, out summary))
            {
                return false;
            }

            candidateCount = CopyGeometryHitTestCandidates(results, hitCount, candidates);
            if (ShouldRetryHitTestOwnerResolution(candidateCount, candidates.Length, hitCount, summary, resultCapacity))
            {
                int expandedCapacity = GetExpandedHitTestResultCapacity(summary, resultCapacity);
                if (expandedCapacity > resultCapacity)
                {
                    ProGpuHitTestResult[]? rentedExpandedResults = null;
                    try
                    {
                        Span<ProGpuHitTestResult> expandedResults = RentHitTestResults(expandedCapacity, out rentedExpandedResults);
                        if (Compositor.TryQueryHitTestEllipseAll(logicalMin, logicalMax, expandedResults, out int expandedHitCount, out var expandedSummary))
                        {
                            candidateCount = CopyGeometryHitTestCandidates(expandedResults, expandedHitCount, candidates);
                            summary = expandedSummary;
                        }
                    }
                    finally
                    {
                        ReturnHitTestResults(rentedExpandedResults);
                    }
                }
            }

            return true;
        }
        finally
        {
            ReturnHitTestResults(rentedResults);
        }
    }

    private int CopyHitTestOwners(
        ReadOnlySpan<ProGpuHitTestResult> results,
        int hitCount,
        Span<object?> owners)
    {
        int ownerCount = 0;
        int resultCount = Math.Min(hitCount, results.Length);
        for (int i = 0; i < resultCount && ownerCount < owners.Length; i++)
        {
            if (GpuHitTestOwnerMap.TryGetOwner(results[i].Id, out object? owner) &&
                owner != null)
            {
                owners[ownerCount++] = owner;
            }
        }

        return ownerCount;
    }

    private bool TryResolveFirstHitTestOwner(
        ReadOnlySpan<ProGpuHitTestResult> results,
        int hitCount,
        out object? owner,
        out ProGpuHitTestResult result)
    {
        int resultCount = Math.Min(hitCount, results.Length);
        for (int i = 0; i < resultCount; i++)
        {
            if (GpuHitTestOwnerMap.TryGetOwner(results[i].Id, out owner) &&
                owner != null)
            {
                result = results[i];
                return true;
            }
        }

        owner = null;
        result = default;
        return false;
    }

    private int CopyGeometryHitTestCandidates(
        ReadOnlySpan<ProGpuHitTestResult> results,
        int hitCount,
        Span<object?> candidates)
    {
        int candidateCount = 0;
        int resultCount = Math.Min(hitCount, results.Length);
        for (int i = 0; i < resultCount && candidateCount < candidates.Length; i++)
        {
            if (GpuHitTestOwnerMap.TryGetOwner(results[i].Id, out object? owner) &&
                owner != null)
            {
                candidates[candidateCount++] = new PortableGeometryHitTestCandidate(
                    owner,
                    results[i].IntersectionDetail);
            }
        }

        return candidateCount;
    }

    private static int GetHitTestResultCapacity(int requestedCount)
    {
        return Math.Min(Math.Max(requestedCount, 1), ProGpuHitTestDeviceIndex.MaxHitResultCount);
    }

    private static int GetExpandedHitTestResultCapacity(ProGpuHitTestResult summary, int currentCapacity)
    {
        uint boundedHitCount = Math.Min(summary.Hit, (uint)ProGpuHitTestDeviceIndex.MaxHitResultCount);
        return boundedHitCount > (uint)currentCapacity
            ? (int)boundedHitCount
            : currentCapacity;
    }

    private static bool ShouldRetryHitTestOwnerResolution(
        int resolvedCount,
        int requestedCount,
        int hitCount,
        ProGpuHitTestResult summary,
        int resultCapacity)
    {
        return resolvedCount < requestedCount &&
            summary.Hit > (uint)hitCount &&
            resultCapacity < ProGpuHitTestDeviceIndex.MaxHitResultCount;
    }

    private static Span<ProGpuHitTestResult> RentHitTestResults(
        int resultCapacity,
        out ProGpuHitTestResult[] rentedResults)
    {
        rentedResults = ArrayPool<ProGpuHitTestResult>.Shared.Rent(resultCapacity);
        return rentedResults.AsSpan(0, resultCapacity);
    }

    private static void ReturnHitTestResults(ProGpuHitTestResult[]? rentedResults)
    {
        if (rentedResults != null)
        {
            ArrayPool<ProGpuHitTestResult>.Shared.Return(rentedResults);
        }
    }

    private static uint ResolveLogicalRenderDimension(
        float sceneRootDimension,
        float flatRootDimension,
        float retainedRootDimension,
        uint pixelDimension)
    {
        if (TryUseLogicalRenderDimension(sceneRootDimension, pixelDimension, out var logicalDimension) ||
            TryUseLogicalRenderDimension(flatRootDimension, pixelDimension, out logicalDimension) ||
            TryUseLogicalRenderDimension(retainedRootDimension, pixelDimension, out logicalDimension))
        {
            return logicalDimension;
        }

        return Math.Max(1u, pixelDimension);
    }

    private static bool TryUseLogicalRenderDimension(float dimension, uint pixelDimension, out uint logicalDimension)
    {
        logicalDimension = 0;
        if (!float.IsFinite(dimension) || dimension <= 0f)
        {
            return false;
        }

        logicalDimension = Math.Max(1u, (uint)MathF.Round(dimension, MidpointRounding.AwayFromZero));
        return logicalDimension <= Math.Max(1u, pixelDimension);
    }

    public bool DetectWpfSourceChanges()
    {
        ThrowIfDisposed();
        return WpfInvalidationTracker.DetectVersionChanges();
    }

    public bool ShouldReplayVisualSubtree(object rootVisual)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(rootVisual);

        return !ReferenceEquals(WpfInvalidationTracker.Root, rootVisual) ||
               WpfInvalidationTracker.IsDirty;
    }

    internal bool TryPrepareDirtyRetainedVisualBranchReplayTargets(
        object rootVisual,
        IWpfImageSourceAdapter? imageSourceAdapter,
        out IReadOnlyList<WpfRetainedVisualBranchReplayTarget> targets)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(rootVisual);

        if (!ReferenceEquals(WpfInvalidationTracker.Root, rootVisual) ||
            !WpfInvalidationTracker.IsDirty ||
            LastRetainedBranchDirtySourceCount == 0 ||
            LastRetainedBranchInvalidationUsedFallback)
        {
            targets = Array.Empty<WpfRetainedVisualBranchReplayTarget>();
            return false;
        }

        return TryGetDirtyRetainedVisualBranchReplayTargets(imageSourceAdapter, out targets);
    }

    internal bool TryReplayDirtyRetainedVisualBranches(
        object rootVisual,
        ProGpuWpfDrawingFrame drawingFrame,
        IReadOnlyList<WpfRetainedVisualBranchReplayTarget> targets,
        IWpfMilResourceResolver? resources,
        IWpfImageSourceAdapter? imageSourceAdapter,
        out WpfVisualReplayResult result)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(rootVisual);
        ArgumentNullException.ThrowIfNull(drawingFrame);

        result = default;
        if (!ReferenceEquals(WpfInvalidationTracker.Root, rootVisual) ||
            !WpfInvalidationTracker.IsDirty ||
            LastRetainedBranchDirtySourceCount == 0 ||
            LastRetainedBranchInvalidationUsedFallback ||
            targets.Count == 0)
        {
            return false;
        }

        IWpfImageSourceAdapter? activeImageSourceAdapter = imageSourceAdapter ?? WpfImageSourceAdapter;
        var replayResult = default(WpfVisualReplayResult);
        _lastDirtyBranchDamageRects.Clear();
        HasLastDirtyBranchDamageRects = false;
        bool canComputeDamageRect = targets.Count <= 64;
        Viewport3DTextureCache.BeginFrame();

        try
        {
            for (var i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                var branchVisual = (ProGpuRetainedDrawingVisual)target.Visual;

                if (canComputeDamageRect)
                {
                    if (TryComputeConservativeGlobalBounds(branchVisual, out var beforeBounds))
                    {
                        AddDamageRect(_lastDirtyBranchDamageRects, beforeBounds);
                    }
                    else
                    {
                        canComputeDamageRect = false;
                    }
                }

                if (TryUpdateRetainedBranchTransformOnly(branchVisual, target.Source))
                {
                    if (canComputeDamageRect)
                    {
                        if (TryComputeConservativeGlobalBounds(branchVisual, out var afterTransformBounds))
                        {
                            AddDamageRect(_lastDirtyBranchDamageRects, afterTransformBounds);
                        }
                        else
                        {
                            canComputeDamageRect = false;
                        }
                    }
                    continue;
                }

                RetainedVisualBranchMap.UnregisterVisualTree(branchVisual);
                ResetRetainedDrawingVisualBranch(branchVisual, drawingFrame.LogicalWidth, drawingFrame.LogicalHeight);

                using (var sink = new ProGpuRetainedCompositionCommandSink(
                    drawingFrame,
                    branchVisual,
                    Context,
                    Viewport3DTextureCache))
                {
                    if (!_visualTreeRenderer.TryReplaySubtreeIntoCurrentRetainedVisual(
                        target.Source,
                        sink,
                        resources,
                        activeImageSourceAdapter,
                        out var branchReplayResult))
                    {
                        RetainedWpfVisualRoot.ClearChildren();
                        RetainedVisualBranchMap.Clear();
                        _lastDirtyBranchDamageRects.Clear();
                        HasLastDirtyBranchDamageRects = false;
                        return false;
                    }

                    replayResult = AddReplayResults(replayResult, branchReplayResult);
                }

                if (canComputeDamageRect)
                {
                    if (TryComputeConservativeGlobalBounds(branchVisual, out var afterBounds))
                    {
                        AddDamageRect(_lastDirtyBranchDamageRects, afterBounds);
                    }
                    else
                    {
                        canComputeDamageRect = false;
                    }
                }
            }

            WpfInvalidationTracker.ConsumeDirty();
            RootVisual.Invalidate();
            HasLastDirtyBranchDamageRects = canComputeDamageRect && _lastDirtyBranchDamageRects.Count > 0;
            result = replayResult;
            return true;
        }
        finally
        {
            Viewport3DTextureCache.EndFrame();
        }
    }

    private bool TryUpdateRetainedBranchTransformOnly(
        ProGpuRetainedDrawingVisual branchVisual,
        object source)
    {
        if (!branchVisual.CanUsePlacementOnlyDirtyUpdate ||
            branchVisual.BoundTransformSource is not { } transformSource ||
            !WpfInvalidationTracker.DirtySourceSet.Contains(transformSource) ||
            !RetainedVisualBranchMap.IsSubtreeDirtyOnlyBySource(
                branchVisual,
                WpfInvalidationTracker.DirtySourceSet,
                transformSource))
        {
            return false;
        }

        if (source is not IPortableVisualStateSource stateSource ||
            !stateSource.TryGetPortableVisualState(out var visualState) ||
            !visualState.HasTransform ||
            !ReferenceEquals(visualState.Transform, transformSource) ||
            !WpfVisualVisibility.IsVisible(visualState) ||
            (visualState.HasEffect && visualState.Effect != null) ||
            (visualState.HasOpacityMask && visualState.OpacityMask != null) ||
            (visualState.HasCacheMode && visualState.CacheMode != null) ||
            (visualState.HasClip && ReferenceEquals(visualState.Clip, transformSource)))
        {
            return false;
        }

        if (branchVisual.Context.Commands.Count != 0 &&
            source is IPortableRenderDataSource renderDataSource &&
            renderDataSource.TryGetPortableRenderDataSnapshot(out var renderDataSnapshot))
        {
            var dependents = renderDataSnapshot.DependentResources;
            for (var i = 0; i < dependents.Count; i++)
            {
                if (ReferenceEquals(dependents[i], transformSource))
                {
                    return false;
                }
            }
        }

        if (!WpfResourceResolver.TryAdaptTransformMatrix(transformSource, out Matrix4x4 newTransform))
        {
            return false;
        }

        branchVisual.Transform = newTransform;
        return true;
    }

    private static bool TryComputeConservativeGlobalBounds(
        ProGpuRetainedDrawingVisual visual,
        out global::ProGPU.Scene.Rect bounds)
    {
        bounds = default;
        if (visual.Effect != null)
        {
            return false;
        }

        // Check ancestors for effects (blur/drop-shadow can expand beyond child bounds).
        for (var ancestor = visual.Parent; ancestor != null; ancestor = ancestor.Parent)
        {
            if (ancestor.Effect != null)
            {
                return false;
            }
        }

        global::ProGPU.Scene.Rect localRect;
        if (visual.ClipBounds is { } clip &&
            float.IsFinite(clip.X) && float.IsFinite(clip.Y) &&
            float.IsFinite(clip.Width) && float.IsFinite(clip.Height) &&
            clip.Width >= 0f && clip.Height >= 0f)
        {
            localRect = clip;
        }
        else if (TryComputeRetainedSubtreeLocalBounds(visual, 0, out var subtreeLocalRect))
        {
            localRect = subtreeLocalRect;
        }
        else if (visual.Children.Count == 0 &&
            float.IsFinite(visual.Size.X) && float.IsFinite(visual.Size.Y) &&
            visual.Size.X > 0f && visual.Size.Y > 0f &&
            TryGetLocalCommandsBoundsPadding(visual.Context, visual.Size, out float localPad))
        {
            localRect = new global::ProGPU.Scene.Rect(
                -localPad,
                -localPad,
                visual.Size.X + localPad * 2f,
                visual.Size.Y + localPad * 2f);
        }
        else
        {
            return false;
        }

        Matrix4x4 globalTransform = visual.GetGlobalTransformMatrix();
        if (!float.IsFinite(globalTransform.M11) || !float.IsFinite(globalTransform.M12) ||
            !float.IsFinite(globalTransform.M21) || !float.IsFinite(globalTransform.M22) ||
            !float.IsFinite(globalTransform.M41) || !float.IsFinite(globalTransform.M42))
        {
            return false;
        }

        Vector2 p0 = Vector2.Transform(new Vector2(localRect.X, localRect.Y), globalTransform);
        Vector2 p1 = Vector2.Transform(new Vector2(localRect.X + localRect.Width, localRect.Y), globalTransform);
        Vector2 p2 = Vector2.Transform(new Vector2(localRect.X, localRect.Y + localRect.Height), globalTransform);
        Vector2 p3 = Vector2.Transform(new Vector2(localRect.X + localRect.Width, localRect.Y + localRect.Height), globalTransform);
        float minX = MathF.Min(MathF.Min(p0.X, p1.X), MathF.Min(p2.X, p3.X));
        float maxX = MathF.Max(MathF.Max(p0.X, p1.X), MathF.Max(p2.X, p3.X));
        float minY = MathF.Min(MathF.Min(p0.Y, p1.Y), MathF.Min(p2.Y, p3.Y));
        float maxY = MathF.Max(MathF.Max(p0.Y, p1.Y), MathF.Max(p2.Y, p3.Y));
        bounds = new global::ProGPU.Scene.Rect(minX, minY, MathF.Max(0f, maxX - minX), MathF.Max(0f, maxY - minY));
        return true;
    }

    private static bool TryComputeRetainedSubtreeLocalBounds(
        ProGpuRetainedDrawingVisual visual,
        int depth,
        out global::ProGPU.Scene.Rect bounds)
    {
        bounds = default;
        if (depth > 8 || visual.Effect != null || visual.OpacityMask != null)
        {
            return false;
        }

        if (depth > 0 &&
            visual.ClipBounds is { } clip &&
            float.IsFinite(clip.X) && float.IsFinite(clip.Y) &&
            float.IsFinite(clip.Width) && float.IsFinite(clip.Height) &&
            clip.Width >= 0f && clip.Height >= 0f)
        {
            bounds = clip;
            return true;
        }

        bool hasRect = false;
        float minX = float.PositiveInfinity;
        float minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity;
        float maxY = float.NegativeInfinity;

        if (visual.LocalRenderBounds is { } localBounds)
        {
            if (!float.IsFinite(localBounds.X) || !float.IsFinite(localBounds.Y) ||
                !float.IsFinite(localBounds.Width) || !float.IsFinite(localBounds.Height) ||
                localBounds.Width < 0f || localBounds.Height < 0f)
            {
                return false;
            }

            if (localBounds.Width > 0f && localBounds.Height > 0f)
            {
                minX = localBounds.X;
                minY = localBounds.Y;
                maxX = localBounds.X + localBounds.Width;
                maxY = localBounds.Y + localBounds.Height;
                hasRect = true;
            }
        }
        else if (visual.Context.Commands.Count != 0)
        {
            return false;
        }

        var children = visual.Children;
        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (!child.IsVisible || child.Opacity <= 0.0001f)
            {
                continue;
            }

            if (child is not ProGpuRetainedDrawingVisual retainedChild ||
                !TryComputeRetainedSubtreeLocalBounds(retainedChild, depth + 1, out var childBounds))
            {
                return false;
            }

            if (childBounds.Width <= 0f || childBounds.Height <= 0f)
            {
                continue;
            }

            Matrix4x4 childTransform = retainedChild.GetLocalTransform();
            if (!float.IsFinite(childTransform.M11) || !float.IsFinite(childTransform.M12) ||
                !float.IsFinite(childTransform.M21) || !float.IsFinite(childTransform.M22) ||
                !float.IsFinite(childTransform.M41) || !float.IsFinite(childTransform.M42) ||
                MathF.Abs(childTransform.M14) > 0.0001f || MathF.Abs(childTransform.M24) > 0.0001f ||
                MathF.Abs(childTransform.M44 - 1f) > 0.0001f)
            {
                return false;
            }

            Vector2 c0 = Vector2.Transform(new Vector2(childBounds.X, childBounds.Y), childTransform);
            Vector2 c1 = Vector2.Transform(new Vector2(childBounds.X + childBounds.Width, childBounds.Y), childTransform);
            Vector2 c2 = Vector2.Transform(new Vector2(childBounds.X, childBounds.Y + childBounds.Height), childTransform);
            Vector2 c3 = Vector2.Transform(new Vector2(childBounds.X + childBounds.Width, childBounds.Y + childBounds.Height), childTransform);
            float cMinX = MathF.Min(MathF.Min(c0.X, c1.X), MathF.Min(c2.X, c3.X));
            float cMaxX = MathF.Max(MathF.Max(c0.X, c1.X), MathF.Max(c2.X, c3.X));
            float cMinY = MathF.Min(MathF.Min(c0.Y, c1.Y), MathF.Min(c2.Y, c3.Y));
            float cMaxY = MathF.Max(MathF.Max(c0.Y, c1.Y), MathF.Max(c2.Y, c3.Y));

            if (!hasRect)
            {
                minX = cMinX;
                minY = cMinY;
                maxX = cMaxX;
                maxY = cMaxY;
                hasRect = true;
            }
            else
            {
                if (cMinX < minX) minX = cMinX;
                if (cMinY < minY) minY = cMinY;
                if (cMaxX > maxX) maxX = cMaxX;
                if (cMaxY > maxY) maxY = cMaxY;
            }
        }

        bounds = hasRect
            ? new global::ProGPU.Scene.Rect(minX, minY, MathF.Max(0f, maxX - minX), MathF.Max(0f, maxY - minY))
            : default;
        return true;
    }

    private static bool TryGetLocalCommandsBoundsPadding(
        global::ProGPU.Scene.DrawingContext context,
        Vector2 size,
        out float padding)
    {
        padding = 0f;
        var commands = context.Commands;
        if (commands.Count > 8)
        {
            return false;
        }

        for (var i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i];
            if (cmd.Transform != default && cmd.Transform != Matrix4x4.Identity)
            {
                return false;
            }

            if (cmd.Type == global::ProGPU.Scene.RenderCommandType.DrawRect ||
                cmd.Type == global::ProGPU.Scene.RenderCommandType.DrawRoundedRect)
            {
                float halfStroke = cmd.Pen is { Thickness: > 0f } pen ? pen.Thickness * 0.5f + 1f : 0f;
                if (cmd.Rect.X - halfStroke < -2f ||
                    cmd.Rect.Y - halfStroke < -2f ||
                    cmd.Rect.X + cmd.Rect.Width + halfStroke > size.X + 2f ||
                    cmd.Rect.Y + cmd.Rect.Height + halfStroke > size.Y + 2f)
                {
                    return false;
                }
                padding = MathF.Max(padding, halfStroke + 1f);
            }
            else if (cmd.Type == global::ProGPU.Scene.RenderCommandType.DrawPath)
            {
                if (cmd.Path == null || !cmd.Path.TryGetBounds(out Vector2 pMin, out Vector2 pMax))
                {
                    return false;
                }
                float halfStroke = cmd.Pen is { Thickness: > 0f } pen ? pen.Thickness * MathF.Max(1f, pen.MiterLimit) + 1f : 0f;
                if (pMin.X - halfStroke < -4f ||
                    pMin.Y - halfStroke < -4f ||
                    pMax.X + halfStroke > size.X + 4f ||
                    pMax.Y + halfStroke > size.Y + 4f)
                {
                    return false;
                }
                padding = MathF.Max(padding, halfStroke + 2f);
            }
            else if (cmd.Type == global::ProGPU.Scene.RenderCommandType.DrawGlyphRun ||
                     cmd.Type == global::ProGPU.Scene.RenderCommandType.DrawText ||
                     cmd.Type == global::ProGPU.Scene.RenderCommandType.DrawHintedGlyphs)
            {
                padding = MathF.Max(padding, 8f);
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private static void AddDamageRect(
        List<global::ProGPU.Scene.Rect> rects,
        global::ProGPU.Scene.Rect added)
    {
        if (added.Width <= 0f || added.Height <= 0f)
        {
            return;
        }

        for (int i = 0; i < rects.Count; i++)
        {
            var a = rects[i];
            if (a.X <= added.X + added.Width + 2f &&
                added.X <= a.X + a.Width + 2f &&
                a.Y <= added.Y + added.Height + 2f &&
                added.Y <= a.Y + a.Height + 2f)
            {
                float x1 = MathF.Min(a.X, added.X);
                float y1 = MathF.Min(a.Y, added.Y);
                float x2 = MathF.Max(a.X + a.Width, added.X + added.Width);
                float y2 = MathF.Max(a.Y + a.Height, added.Y + added.Height);
                rects[i] = new global::ProGPU.Scene.Rect(x1, y1, MathF.Max(0f, x2 - x1), MathF.Max(0f, y2 - y1));
                return;
            }
        }

        if (rects.Count < 4)
        {
            rects.Add(added);
        }
        else
        {
            // Merge into whichever bucket minimizes combined bounding-box area expansion.
            int bestIdx = 0;
            float bestDelta = float.PositiveInfinity;
            global::ProGPU.Scene.Rect bestMerged = default;
            for (int i = 0; i < rects.Count; i++)
            {
                var a = rects[i];
                float x1 = MathF.Min(a.X, added.X);
                float y1 = MathF.Min(a.Y, added.Y);
                float x2 = MathF.Max(a.X + a.Width, added.X + added.Width);
                float y2 = MathF.Max(a.Y + a.Height, added.Y + added.Height);
                float w = MathF.Max(0f, x2 - x1);
                float h = MathF.Max(0f, y2 - y1);
                float delta = (w * h) - (a.Width * a.Height);
                if (delta < bestDelta)
                {
                    bestDelta = delta;
                    bestIdx = i;
                    bestMerged = new global::ProGPU.Scene.Rect(x1, y1, w, h);
                }
            }
            rects[bestIdx] = bestMerged;
        }
    }

    public void Clear()
    {
        ThrowIfDisposed();
        RootVisual.Context.Clear();
        RetainedWpfVisualRoot.ClearChildren();
        PopupRetainedWpfVisualRoot.ClearChildren();
        RetainedVisualBranchMap.Clear();
        ResetSceneRoot();
        Viewport3DTextureCache.Clear();
        _shaderEffectSamplerTextureCache.Clear();
        SceneRootVisual.Invalidate();
        RootVisual.Invalidate();
        WpfInvalidationTracker.MarkDirty();
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        WpfInvalidationTracker.Invalidated -= OnWpfSourceInvalidated;
        WpfInvalidationTracker.Dispose();
        RenderInvalidated = null;
        WpfImageSourceAdapter = null;
        _frameImageSourceAdapter = null;
        _frameImageSourceAdapterSource = null;

        RootVisual.Context.Clear();
        RetainedWpfVisualRoot.ClearChildren();
        PopupRetainedWpfVisualRoot.ClearChildren();
        SceneRootVisual.ClearChildren();
        RetainedVisualBranchMap.Clear();
        GpuHitTestOwnerMap.Clear();

        Viewport3DTextureCache.Dispose();
        _shaderEffectSamplerTextureCache.Dispose();

        if (_ownsCompositor)
        {
            Compositor.Dispose();
        }

        if (_ownsContext)
        {
            Context.Dispose();
        }

        _isDisposed = true;
        GC.SuppressFinalize(this);
    }

    private void OnWpfSourceInvalidated(object? sender, EventArgs e)
    {
        InvalidateRetainedWpfBranchesForDirtySources();
        RootVisual.Invalidate();
        RenderInvalidated?.Invoke(this, EventArgs.Empty);
    }

    private void InvalidateRetainedWpfBranchesForDirtySources()
    {
        var result = RetainedVisualBranchMap.InvalidateVisualsForReferenceSources(
            WpfInvalidationTracker.DirtySourceSet,
            WpfInvalidationTracker.LastDirtySource);
        LastRetainedBranchInvalidationCount = result.InvalidatedVisualCount;
        LastRetainedBranchDirtySourceCount = result.DirtySourceCount;
        LastRetainedBranchMappedSourceCount = result.MappedSourceCount;
        LastRetainedBranchUnmappedSourceCount = result.UnmappedSourceCount;
        LastRetainedBranchSharedWithCleanSourceVisualCount = result.SharedWithCleanSourceVisualCount;
        LastRetainedBranchReplayTargetConflictCount = result.ReplayTargetConflictCount;
        LastRetainedBranchInvalidationUsedFallback = !result.CanTargetAllDirtySources;

        if (LastRetainedBranchInvalidationUsedFallback)
        {
            RetainedWpfVisualRoot.Invalidate();
        }
    }

    private WpfVisualReplayResult ReplayVisualSubtreeCore(
        object rootVisual,
        IWpfCompositionCommandSink sink,
        IWpfMilResourceResolver? resources,
        IWpfImageSourceAdapter? imageSourceAdapter,
        bool trackInvalidationRoot = true,
        bool includePortablePopupRoots = false)
    {
        if (trackInvalidationRoot)
        {
            WpfInvalidationTracker.AttachIfChanged(rootVisual);
        }

        Viewport3DTextureCache.BeginFrame();

        try
        {
            var result = _visualTreeRenderer.ReplaySubtree(
                rootVisual,
                sink,
                resources,
                imageSourceAdapter,
                includePortablePopupRoots);
            if (trackInvalidationRoot)
            {
                WpfInvalidationTracker.ConsumeDirty();
            }

            RootVisual.Invalidate();
            return result;
        }
        finally
        {
            Viewport3DTextureCache.EndFrame();
        }
    }

    private bool TryGetDirtyRetainedVisualBranchReplayTargets(
        IWpfImageSourceAdapter? imageSourceAdapter,
        out IReadOnlyList<WpfRetainedVisualBranchReplayTarget> targets)
    {
        targets = RetainedVisualBranchMap.GetReplayTargetsForReferenceSources(
            WpfInvalidationTracker.DirtySourceSet,
            WpfInvalidationTracker.LastDirtySource);
        if (targets.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            if (target.Visual is not ProGpuRetainedDrawingVisual branchVisual ||
                !_visualTreeRenderer.CanReplaySubtreeIntoCurrentRetainedVisual(
                    target.Source,
                    imageSourceAdapter))
            {
                targets = Array.Empty<WpfRetainedVisualBranchReplayTarget>();
                return false;
            }
        }

        return true;
    }

    private static void ResetRetainedDrawingVisualBranch(
        ProGpuRetainedDrawingVisual visual,
        uint pixelWidth,
        uint pixelHeight)
    {
        visual.Context.Clear();
        visual.ClearChildren();
        visual.Offset = Vector2.Zero;
        visual.Size = new Vector2(pixelWidth, pixelHeight);
        visual.IsVisible = true;
        visual.Opacity = 1f;
        visual.Transform = Matrix4x4.Identity;
        visual.CacheAsLayer = false;
        visual.Scale = Vector3.One;
        visual.Rotation = 0f;
        visual.CenterPoint = Vector3.Zero;
        visual.RenderTransformOrigin = new Vector2(0.5f, 0.5f);
        visual.ClipBounds = null;
        visual.OuterClipBounds = null;
        visual.Effect = null;
        visual.BoundTransformSource = null;
        visual.CanUsePlacementOnlyDirtyUpdate = false;
        visual.ClearLocalRenderBounds();
        visual.Invalidate();
    }

    internal IWpfImageSourceAdapter? CreateFrameImageSourceAdapter(IWpfImageSourceAdapter? imageSourceAdapter, float dpiScale = 1f)
    {
        ThrowIfDisposed();
        if (!float.IsFinite(dpiScale) || dpiScale <= 0) throw new ArgumentOutOfRangeException(nameof(dpiScale));
        // Tracked/untracked replay may already carry this target's immutable
        // adapter. Preserve it rather than wrapping it in an unbound DPI-1 frame.
        if (imageSourceAdapter is WpfShaderEffectSamplerImageSourceAdapter existing &&
            existing.UsesCache(_shaderEffectSamplerTextureCache)) return existing;
        return CreateFrameImageSourceAdapterCore(imageSourceAdapter, dpiScale, null);
    }

    internal IWpfImageSourceAdapter? CreateFrameImageSourceAdapter(IWpfImageSourceAdapter? imageSourceAdapter,
        float dpiScale, WpfShaderEffectTargetFrame targetFrame)
    {
        ThrowIfDisposed();
        if (!targetFrame.TryGetPixelsPerUnit(out _)) throw new ArgumentOutOfRangeException(nameof(targetFrame));
        // An explicit new target replaces this cache's old frame wrapper. The
        // old wrapper must not overwrite the new mapping in an inner callback.
        while (imageSourceAdapter is WpfShaderEffectSamplerImageSourceAdapter existing &&
            existing.UsesCache(_shaderEffectSamplerTextureCache)) imageSourceAdapter = existing.SourceAdapter;
        return CreateFrameImageSourceAdapterCore(imageSourceAdapter, dpiScale, targetFrame);
    }

    private static WpfShaderEffectTargetFrame CreateDrawingTargetFrame(ProGpuWpfDrawingFrame frame) =>
        // These overloads explicitly record in pixel coordinates. Their target
        // is not a guessed window DPI or a previous compositor frame.
        new(frame.PixelWidth, frame.PixelHeight, frame.PixelWidth, frame.PixelHeight,
            ProGpuRenderTargetViewport.Full(frame.PixelWidth, frame.PixelHeight));

    private IWpfImageSourceAdapter? CreateFrameImageSourceAdapterCore(IWpfImageSourceAdapter? imageSourceAdapter,
        float dpiScale, WpfShaderEffectTargetFrame? targetFrame)
    {
        if (!float.IsFinite(dpiScale) || dpiScale <= 0) throw new ArgumentOutOfRangeException(nameof(dpiScale));
        _cacheRasterPolicySource.BeginFrame();
        if (_shaderEffectSamplerTextureCache.HasRawCacheSamplers &&
            !_shaderEffectSamplerTextureCache.HasRawCachePolicy(_cacheRasterPolicySource.CaptureFrame()))
        {
            WpfInvalidationTracker.MarkDirty();
            LastRetainedBranchInvalidationUsedFallback = true;
        }
        if (_frameImageSourceAdapter == null ||
            !ReferenceEquals(_frameImageSourceAdapterSource, imageSourceAdapter) ||
            _frameImageSourceAdapter.DpiScale != dpiScale ||
            _frameImageSourceAdapter.TargetFrame != targetFrame)
        {
            // Target projection/viewport can change even when semantic DPI is
            // unchanged. Rebuild all affected source sampler/effect generations.
            bool hadAdapter = _frameImageSourceAdapter != null;
            _frameImageSourceAdapterSource = imageSourceAdapter;
            _frameImageSourceAdapter = targetFrame is { } actualFrame
                ? new WpfShaderEffectSamplerImageSourceAdapter(imageSourceAdapter,
                    _shaderEffectSamplerTextureCache, dpiScale, actualFrame)
                : new WpfShaderEffectSamplerImageSourceAdapter(imageSourceAdapter,
                    _shaderEffectSamplerTextureCache, dpiScale);
            if (hadAdapter)
            {
                WpfInvalidationTracker.MarkDirty();
                // MarkDirty may coalesce with an already dirty source. Its
                // narrower branch list cannot describe this frame-wide change.
                LastRetainedBranchInvalidationUsedFallback = true;
            }
        }

        return _frameImageSourceAdapter;
    }

    private static WpfVisualReplayResult AddReplayResults(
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

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
    }

    private void ResetSceneRoot()
    {
        SceneRootVisual.ClearChildren();
        SceneRootVisual.AddChild(RetainedWpfVisualRoot);
        SceneRootVisual.AddChild(RootVisual);
        SceneRootVisual.AddChild(PopupRetainedWpfVisualRoot);
    }
}
