using System.Runtime.InteropServices;
using System.Text;
using FerroUI.Host.Interop;
using LibreWPF.Hosting;

namespace LibreWPF.FerroUI;

/// <summary>
/// Unified minimal host controller for Android (<c>Activity</c>/<c>SurfaceView</c>/<c>Choreographer</c>),
/// iOS (<c>CAMetalLayer</c>/<c>CADisplayLink</c>), and Browser WASM (<c>&lt;canvas&gt;</c>/<c>requestAnimationFrame</c>).
/// Drives an existing unmodified WPF <c>Application</c> and <c>Window</c> without blocking the OS UI thread,
/// and exposes FerroUI Host C-ABI v1.3 native platform integrations (theme, launcher, insets, IME, back, haptics, file dialogs).
/// </summary>
public sealed class FerroWpfExternalHostSession : IDisposable
{
    private readonly FerroWpfBackendProvider _provider;
    private byte[] _frameBuffer = Array.Empty<byte>();
    private bool _disposed;

    private FerroWpfExternalHostSession(FerroWpfBackendProvider provider)
    {
        _provider = provider;
    }

    public static FerroWpfExternalHostSession AttachOrCreate(
        LibreWpfWindowBackendKind windowBackend = LibreWpfWindowBackendKind.Headless,
        LibreWpfRenderBackendKind renderBackend = LibreWpfRenderBackendKind.VelloCpu)
    {
        FerroWpfBackendProvider provider = FerroWpfPlatform.CurrentProvider ?? FerroWpfPlatform.Register(new LibreWpfHostOptions
        {
            Backend = LibreWpfBackendKind.FerroUI,
            WindowBackend = windowBackend,
            RenderBackend = renderBackend,
            Headless = windowBackend == LibreWpfWindowBackendKind.Headless,
            RegisterPortableServices = true,
        });

        FerroWpfPlatform.ActivatePortableServices();
        if (provider.ActivePortableServices is { } services)
        {
            services.WindowActivation.IsExternalPumped = true;
        }

        return new FerroWpfExternalHostSession(provider);
    }

    public FerroWpfBackendProvider Provider => _provider;

    public FerroWpfWindowHost? PrimaryWindow => _provider.ActivePortableServices?.WindowActivation.PrimaryHost;

    public bool LastStepPresentedFrame => _provider.ActivePortableServices?.WindowActivation.LastStepPresentedFrame ?? false;

    public FerroHostRenderBackend ActiveRenderBackend
        => _provider.TryGetOrCreateRenderer()?.Backend ?? FerroHostRenderBackend.Auto;

    public void AttachSurface(
        FerroHostRawWindowKind windowKind,
        FerroHostRawDisplayKind displayKind,
        ulong windowPtr,
        ulong displayPtr,
        uint physicalWidth,
        uint physicalHeight,
        float scaleFactor)
    {
        float s = float.IsFinite(scaleFactor) && scaleFactor is > 0f and <= 8f ? scaleFactor : 1f;
        _provider.ActivePortableServices?.DisplayMetrics.UpdateViewport(
            Math.Max(1.0, physicalWidth / (double)s),
            Math.Max(1.0, physicalHeight / (double)s),
            s);
        FerroHostRawHandles handles = new()
        {
            WindowKind = windowKind,
            DisplayKind = displayKind,
            WindowPtr = windowPtr,
            DisplayPtr = displayPtr,
        };
        _provider.ActivePortableServices?.WindowActivation.SetPendingExternalSurface(in handles, physicalWidth, physicalHeight, s);
        if (PrimaryWindow is { } win)
        {
            win.AttachExternalSurface(in handles, physicalWidth, physicalHeight, s);
        }
    }

    public void Resize(uint physicalWidth, uint physicalHeight, float scaleFactor)
    {
        float s = float.IsFinite(scaleFactor) && scaleFactor is > 0f and <= 8f ? scaleFactor : 1f;
        _provider.ActivePortableServices?.DisplayMetrics.UpdateViewport(
            Math.Max(1.0, physicalWidth / (double)s),
            Math.Max(1.0, physicalHeight / (double)s),
            s);
        PrimaryWindow?.NotifyExternalResize(physicalWidth, physicalHeight, s);
    }

    public void DetachSurface()
    {
        _provider.ActivePortableServices?.WindowActivation.ClearPendingExternalSurface();
        PrimaryWindow?.DetachExternalSurface();
    }

    public bool StepFrame(double? timestampSeconds = null)
    {
        if (_disposed)
        {
            return false;
        }

        return _provider.ActivePortableServices?.WindowActivation.StepFrame(timestampSeconds) ?? false;
    }

    public byte[] ReadFrameRgba(out uint width, out uint height, out uint stride)
    {
        if (PrimaryWindow is { } win)
        {
            return win.ReadPixelsRgbaInto(ref _frameBuffer, out width, out height, out stride);
        }

        width = 0;
        height = 0;
        stride = 0;
        return Array.Empty<byte>();
    }

    public FerroHostThemeInfo GetSystemTheme()
    {
        FerroEventLoop? loop = _provider.TryGetOrCreateEventLoop();
        return loop is not null && !loop.IsDisposed
            ? loop.GetTheme()
            : default;
    }

    public bool TryLaunchUri(string uri)
    {
        FerroEventLoop? loop = _provider.TryGetOrCreateEventLoop();
        return !string.IsNullOrWhiteSpace(uri) &&
               loop is not null &&
               !loop.IsDisposed &&
               loop.TryLaunchUri(uri);
    }

    public FerroHostInsets GetPrimaryWindowInsets()
        => PrimaryWindow?.GetInsets() ?? default;

    public void SetPrimaryBackHandled(bool canGoBack)
        => PrimaryWindow?.SetBackHandled(canGoBack);

    public void TriggerHapticFeedback(uint actionCode = 0u, uint feedbackType = 3u)
        => PrimaryWindow?.TriggerHapticFeedback(actionCode, feedbackType);

    public void InjectPointerMove(float x, float y, uint modifiers = 0u)
    {
        ResolvePointerTarget(x, y, out ulong winHandle, out float lx, out float ly);
        InjectSingle(new FerroHostEventRecord
        {
            Kind = FerroHostEventKind.PointerMoved,
            Window = winHandle,
            F32_0 = lx,
            F32_1 = ly,
            Flags = modifiers,
        });
    }

    public void InjectPointerButton(float x, float y, int buttonCode, bool pressed, uint modifiers = 0u)
    {
        ResolvePointerTarget(x, y, out ulong winHandle, out float lx, out float ly);
        InjectSingle(new FerroHostEventRecord
        {
            Kind = FerroHostEventKind.PointerButton,
            Window = winHandle,
            F32_0 = lx,
            F32_1 = ly,
            I32_0 = buttonCode,
            Flags = (pressed ? 1u : 0u) | ((modifiers & 0x3Fu) << 4),
        });
    }

    public void InjectTouch(float x, float y, uint phase, ulong pointerId = 1UL, uint modifiers = 0u)
    {
        ResolvePointerTarget(x, y, out ulong winHandle, out float lx, out float ly);
        InjectSingle(new FerroHostEventRecord
        {
            Kind = FerroHostEventKind.Touch,
            Window = winHandle,
            F32_0 = lx,
            F32_1 = ly,
            F32_2 = 1f,
            U64_0 = pointerId,
            Flags = (phase & 0x0Fu) | ((modifiers & 0x3Fu) << 4),
        });
    }

    public void InjectPointerWheel(float x, float y, float dx, float dy, uint modifiers = 0u)
    {
        ResolvePointerTarget(x, y, out ulong winHandle, out float lx, out float ly);
        InjectSingle(new FerroHostEventRecord
        {
            Kind = FerroHostEventKind.PointerWheel,
            Window = winHandle,
            F32_0 = lx,
            F32_1 = ly,
            F32_2 = dx,
            F32_3 = dy,
            Flags = modifiers,
        });
    }

    public void InjectKey(int ferroKey, bool pressed, uint modifiers = 0u)
        => InjectSingle(new FerroHostEventRecord
        {
            Kind = FerroHostEventKind.Key,
            Window = ResolveActiveWindowHandle(),
            I32_0 = ferroKey,
            I32_1 = ferroKey,
            Flags = (pressed ? 1u : 0u) | ((modifiers & 0x3Fu) << 4),
        });

    public void InjectText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        ulong winHandle = ResolveActiveWindowHandle();
        Span<byte> chunk = stackalloc byte[28];
        Span<byte> runeBytes = stackalloc byte[4];
        int chunkLen = 0;

        foreach (Rune rune in text.EnumerateRunes())
        {
            int n = rune.EncodeToUtf8(runeBytes);
            if (chunkLen + n > chunk.Length && chunkLen > 0)
            {
                EmitTextChunk(winHandle, chunk[..chunkLen]);
                chunkLen = 0;
            }
            runeBytes[..n].CopyTo(chunk[chunkLen..]);
            chunkLen += n;
        }

        if (chunkLen > 0)
        {
            EmitTextChunk(winHandle, chunk[..chunkLen]);
        }
    }

    private void EmitTextChunk(ulong winHandle, ReadOnlySpan<byte> utf8)
    {
        FerroHostEventRecord rec = new()
        {
            Kind = FerroHostEventKind.TextInput,
            Window = winHandle,
            TextLen = (uint)utf8.Length,
        };
        for (int i = 0; i < utf8.Length; i++)
        {
            rec.TextUtf8[i] = utf8[i];
        }

        InjectSingle(rec);
    }

    public void InjectInsets(float left, float top, float right, float bottom, bool edgeToEdge = true)
        => InjectSingle(new FerroHostEventRecord
        {
            Kind = FerroHostEventKind.InsetsChanged,
            Window = PrimaryWindow?.NativeWindow?.Handle ?? 0UL,
            F32_0 = left,
            F32_1 = top,
            F32_2 = right,
            F32_3 = bottom,
            Flags = edgeToEdge ? 1u : 0u,
        });

    public void InjectBackRequested(uint phase = 1u, float progress = 1f)
        => InjectSingle(new FerroHostEventRecord
        {
            Kind = FerroHostEventKind.BackRequested,
            Window = PrimaryWindow?.NativeWindow?.Handle ?? 0UL,
            Flags = phase,
            F32_0 = progress,
        });

    private void ResolvePointerTarget(float x, float y, out ulong winHandle, out float localX, out float localY)
    {
        if (_provider.ActivePortableServices?.WindowActivation.TryResolvePointerTarget(x, y, out FerroWpfWindowHost? host, out localX, out localY) == true &&
            host is not null)
        {
            winHandle = host.NativeWindow?.Handle ?? host.HostWindowId;
            return;
        }

        localX = x;
        localY = y;
        winHandle = PrimaryWindow?.NativeWindow?.Handle ?? PrimaryWindow?.HostWindowId ?? 0UL;
    }

    private ulong ResolveActiveWindowHandle()
    {
        FerroWpfWindowHost? active = _provider.ActivePortableServices?.WindowActivation.ActiveInputHost ?? PrimaryWindow;
        return active?.NativeWindow?.Handle ?? active?.HostWindowId ?? 0UL;
    }

    private void InjectSingle(FerroHostEventRecord record)
    {
        FerroWpfDispatcherPump? pump = _provider.TryGetSharedDispatcherPump();
        if (pump is not null && !pump.IsDisposed)
        {
            pump.InjectEvents(MemoryMarshal.CreateReadOnlySpan(ref record, 1));
        }
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
