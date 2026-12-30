using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace FerroUI.Host.Interop;

/// <summary>
/// Exception thrown when a FerroUI Host C ABI call returns a non-zero <see cref="FerroHostStatus"/>.
/// </summary>
public sealed class FerroHostException : Exception
{
    public FerroHostStatus Status { get; }
    public string Operation { get; }
    public string NativeError { get; }

    public FerroHostException(FerroHostStatus status, string operation, string nativeError)
        : base(string.IsNullOrEmpty(nativeError)
            ? $"FerroUI Host '{operation}' failed with status {status} ({(int)status})."
            : $"FerroUI Host '{operation}' failed with status {status} ({(int)status}): {nativeError}")
    {
        Status = status;
        Operation = operation;
        NativeError = nativeError;
    }
}

/// <summary>
/// Abstract base for native generational <c>FerroHostHandle</c> wrappers.
/// Calls <c>ferro_host_release_any</c> deterministically on <see cref="Dispose"/> and safely via
/// lock-free deferred release from the .NET GC finalizer thread if not disposed explicitly.
/// </summary>
public abstract unsafe class FerroHostHandleBase : IDisposable
{
    private long _handle;
    private readonly FerroHostApi* _api;

    protected FerroHostHandleBase(FerroHostApi* api, ulong handle)
    {
        if (api == null)
        {
            throw new ArgumentNullException(nameof(api));
        }
        if (handle == FerroHostConstants.HandleNull)
        {
            throw new ArgumentException("Native host handle must not be null (0).", nameof(handle));
        }

        _api = api;
        _handle = unchecked((long)handle);
    }

    internal FerroHostApi* Api => _api;

    /// <summary>Whether this handle has already been released.</summary>
    public bool IsDisposed => Volatile.Read(ref _handle) == 0L;

    /// <summary>Returns the live native generational handle or throws <see cref="ObjectDisposedException"/>.</summary>
    public ulong Handle
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            long raw = Volatile.Read(ref _handle);
            ObjectDisposedException.ThrowIf(raw == 0L, this);
            return unchecked((ulong)raw);
        }
    }

    public void Dispose()
    {
        ReleaseCore();
        GC.SuppressFinalize(this);
    }

    ~FerroHostHandleBase()
    {
        // Safe from any thread: `ferro_host_release_any` enqueues onto a lock-free Treiber stack
        // when called off the owning UI thread and drains automatically on the next UI-thread call.
        ReleaseCore();
    }

    private void ReleaseCore()
    {
        long raw = Interlocked.Exchange(ref _handle, 0L);
        if (raw != 0L && _api != null)
        {
            _api->ReleaseAny(unchecked((ulong)raw));
        }
    }

    internal ulong DetachForBatchRelease()
    {
        long raw = Interlocked.Exchange(ref _handle, 0L);
        if (raw != 0L)
        {
            GC.SuppressFinalize(this);
            return unchecked((ulong)raw);
        }

        return FerroHostConstants.HandleNull;
    }

    /// <summary>
    /// Releases a contiguous batch of raw native host handles in a single C-ABI transition
    /// (falling back to individual <c>release_any</c> calls on older native binaries).
    /// </summary>
    public static void ReleaseBatch(FerroHostApi* api, ReadOnlySpan<ulong> handles)
    {
        if (api == null || handles.IsEmpty)
        {
            return;
        }

        if (FerroHostLibraryLoader.HasSlot(api, 64) && api->DestroyBatch != null)
        {
            fixed (ulong* ptr = handles)
            {
                _ = api->DestroyBatch(ptr, (uint)handles.Length);
            }
            return;
        }

        for (int i = 0; i < handles.Length; i++)
        {
            if (handles[i] != FerroHostConstants.HandleNull)
            {
                api->ReleaseAny(handles[i]);
            }
        }
    }
}

/// <summary>
/// High-level wrapper around a native host OS event loop, window factory, display enumerator, and clipboard.
/// </summary>
public sealed unsafe class FerroEventLoop : FerroHostHandleBase
{
    private FerroEventLoop(FerroHostApi* api, ulong handle) : base(api, handle)
    {
    }

    public static FerroEventLoop Create(FerroHostWindowBackend backend = FerroHostWindowBackend.Auto)
    {
        FerroHostApi* api = FerroHostLibraryLoader.Api;
        ulong handle = 0;
        var status = (FerroHostStatus)api->EventLoopCreate((uint)backend, &handle);
        FerroHostLibraryLoader.ThrowIfFailed(status, api, "event_loop_create");
        return new FerroEventLoop(api, handle);
    }

    /// <summary>
    /// Pumps pending OS/window/user events into <paramref name="ringBuffer"/> in a single native call
    /// and returns a zero-allocation <see cref="FerroEventReader"/> over the written <c>'FHE1'</c> slice.
    /// </summary>
    public FerroEventReader PumpEvents(Span<byte> ringBuffer, uint timeoutMs, out int bytesWritten)
    {
        ulong h = Handle;
        uint written = 0;
        FerroHostStatus status;
        fixed (byte* ptr = ringBuffer)
        {
            status = (FerroHostStatus)Api->EventLoopPump(h, timeoutMs, ptr, (uint)ringBuffer.Length, &written);
        }

        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "event_loop_pump");
        bytesWritten = (int)written;
        return new FerroEventReader(ringBuffer[..bytesWritten]);
    }

    /// <summary>Thread-safe wakeup for a blocked <see cref="PumpEvents"/> call.</summary>
    public void Wake()
    {
        var status = (FerroHostStatus)Api->EventLoopWake(Handle);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "event_loop_wake");
    }

    /// <summary>Thread-safe posting of an application-defined event into the <c>'FHE1'</c> event ring.</summary>
    public void PostUserEvent(ulong tag, ulong payload)
    {
        var status = (FerroHostStatus)Api->EventLoopPostUserEvent(Handle, tag, payload);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "event_loop_post_user_event");
    }

    public void InjectEvents(ReadOnlySpan<FerroHostEventRecord> events)
    {
        if (events.IsEmpty || !FerroHostLibraryLoader.HasSlot(Api, 66) || Api->EventLoopInjectEvents == null)
        {
            return;
        }
        ulong h = Handle;
        fixed (FerroHostEventRecord* ptr = events)
        {
            var status = (FerroHostStatus)Api->EventLoopInjectEvents(h, ptr, (uint)events.Length);
            FerroHostLibraryLoader.ThrowIfFailed(status, Api, "event_loop_inject_events");
        }
    }

    public FerroHostThemeInfo GetTheme()
    {
        if (!FerroHostLibraryLoader.HasSlot(Api, 69) || Api->PlatformGetTheme == null)
        {
            return new FerroHostThemeInfo
            {
                StructSize = (uint)sizeof(FerroHostThemeInfo),
                Flags = FerroHostThemeFlags.TransparencyEnabled | FerroHostThemeFlags.AutoHideScrollBars,
                AccentRgba8 = FerroHostColor.FromRgba(0, 120, 215, 255),
                Accent2Rgba8 = FerroHostColor.FromRgba(0, 120, 215, 255),
                Accent3Rgba8 = FerroHostColor.FromRgba(0, 120, 215, 255),
                TextScaleFactor = 1f,
            };
        }
        FerroHostThemeInfo info = default;
        var status = (FerroHostStatus)Api->PlatformGetTheme(Handle, &info);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "platform_get_theme");
        return info;
    }

    public bool TryLaunchUri(ReadOnlySpan<char> uri)
    {
        if (uri.IsEmpty || !FerroHostLibraryLoader.HasSlot(Api, 71) || Api->PlatformLaunchUriUtf8 == null)
        {
            return false;
        }
        int byteCount = Encoding.UTF8.GetByteCount(uri);
        byte[]? rented = null;
        Span<byte> buf = byteCount <= 256 ? stackalloc byte[256] : (rented = ArrayPool<byte>.Shared.Rent(byteCount));
        try
        {
            Encoding.UTF8.GetBytes(uri, buf);
            fixed (byte* ptr = buf)
            {
                var status = (FerroHostStatus)Api->PlatformLaunchUriUtf8(Handle, ptr, (uint)byteCount);
                return status == FerroHostStatus.Ok;
            }
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public ulong TryOpenFileDialogAsync(FerroWindow? owner, in FerroHostFileDialogDesc desc)
    {
        if (!FerroHostLibraryLoader.HasSlot(Api, 73) || Api->PlatformOpenFileDialogAsync == null)
        {
            return 0;
        }
        FerroHostFileDialogDesc copy = desc;
        if (copy.StructSize == 0)
        {
            copy.StructSize = (uint)sizeof(FerroHostFileDialogDesc);
        }
        ulong reqId = 0;
        var status = (FerroHostStatus)Api->PlatformOpenFileDialogAsync(
            Handle, owner?.Handle ?? FerroHostConstants.HandleNull, &copy, &reqId);
        if (status == FerroHostStatus.Unsupported)
        {
            return 0;
        }
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "platform_open_file_dialog_async");
        return reqId;
    }

    public string ReadAsyncResultUtf8(ulong requestId)
    {
        if (!FerroHostLibraryLoader.HasSlot(Api, 74) || Api->AsyncResultRead == null)
        {
            return string.Empty;
        }
        ulong h = Handle;
        Span<byte> stackBuf = stackalloc byte[512];
        uint required = 0;
        FerroHostStatus status;
        fixed (byte* ptr = stackBuf)
        {
            status = (FerroHostStatus)Api->AsyncResultRead(h, requestId, ptr, (uint)stackBuf.Length, &required);
        }
        if (status == FerroHostStatus.Ok)
        {
            return required == 0 ? string.Empty : Encoding.UTF8.GetString(stackBuf[..(int)required]);
        }
        if (status == FerroHostStatus.BufferTooSmall && required > 0)
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent((int)required);
            try
            {
                uint actual = 0;
                fixed (byte* ptr = rented)
                {
                    status = (FerroHostStatus)Api->AsyncResultRead(h, requestId, ptr, (uint)rented.Length, &actual);
                }
                FerroHostLibraryLoader.ThrowIfFailed(status, Api, "async_result_read");
                return actual == 0 ? string.Empty : Encoding.UTF8.GetString(rented, 0, (int)actual);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "async_result_read");
        return string.Empty;
    }

    public FerroWindow CreateWindow(in FerroHostWindowDesc descriptor)
    {
        ulong loopHandle = Handle;
        ulong windowHandle = 0;
        FerroHostWindowDesc copy = descriptor;
        if (copy.StructSize == 0)
        {
            copy.StructSize = (uint)sizeof(FerroHostWindowDesc);
        }

        var status = (FerroHostStatus)Api->WindowCreate(loopHandle, &copy, &windowHandle);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "window_create");
        return new FerroWindow(Api, windowHandle);
    }

    public FerroWindow CreateWindow(
        ReadOnlySpan<char> title,
        float width,
        float height,
        FerroHostWindowFlags flags = FerroHostWindowFlags.Default,
        FerroHostWindowDecorations decorations = FerroHostWindowDecorations.Full,
        FerroHostWindowState initialState = FerroHostWindowState.Normal)
    {
        ulong loopHandle = Handle;
        FerroHostWindowDesc desc = FerroHostWindowDesc.CreateDefault(width, height);
        desc.Flags = flags;
        desc.Decorations = decorations;
        desc.InitialState = initialState;

        byte[]? rented = null;
        int byteCount = title.IsEmpty ? 0 : Encoding.UTF8.GetByteCount(title);
        Span<byte> titleBuf = byteCount <= 256
            ? stackalloc byte[256]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));
        try
        {
            if (byteCount > 0)
            {
                Encoding.UTF8.GetBytes(title, titleBuf);
            }

            ulong windowHandle = 0;
            fixed (byte* titlePtr = titleBuf)
            {
                desc.TitleUtf8 = byteCount > 0 ? titlePtr : null;
                desc.TitleLen = (uint)byteCount;
                var status = (FerroHostStatus)Api->WindowCreate(loopHandle, &desc, &windowHandle);
                FerroHostLibraryLoader.ThrowIfFailed(status, Api, "window_create");
            }

            return new FerroWindow(Api, windowHandle);
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Enumerates monitors into caller-provided <paramref name="buffer"/> and returns total monitor count.</summary>
    public int EnumerateScreens(Span<FerroHostScreenInfo> buffer)
    {
        ulong h = Handle;
        uint total = 0;
        FerroHostStatus status;
        fixed (FerroHostScreenInfo* ptr = buffer)
        {
            status = (FerroHostStatus)Api->ScreensEnumerate(h, ptr, (uint)buffer.Length, &total);
        }

        if (status != FerroHostStatus.Ok && status != FerroHostStatus.BufferTooSmall)
        {
            FerroHostLibraryLoader.ThrowIfFailed(status, Api, "screens_enumerate");
        }
        return (int)total;
    }

    public FerroHostScreenInfo[] EnumerateScreens()
    {
        int total = EnumerateScreens(Span<FerroHostScreenInfo>.Empty);
        if (total <= 0)
        {
            return Array.Empty<FerroHostScreenInfo>();
        }

        ulong h = Handle;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var screens = new FerroHostScreenInfo[total];
            uint written = 0;
            FerroHostStatus status;
            fixed (FerroHostScreenInfo* ptr = screens)
            {
                status = (FerroHostStatus)Api->ScreensEnumerate(h, ptr, (uint)screens.Length, &written);
            }

            if (status == FerroHostStatus.Ok)
            {
                if ((int)written < screens.Length)
                {
                    Array.Resize(ref screens, (int)written);
                }
                return screens;
            }

            if (status == FerroHostStatus.BufferTooSmall && written > (uint)total)
            {
                total = (int)written;
                continue;
            }

            FerroHostLibraryLoader.ThrowIfFailed(status, Api, "screens_enumerate");
        }

        throw new FerroHostException(FerroHostStatus.BufferTooSmall, "screens_enumerate", "Monitor count changed concurrently.");
    }

    public string GetClipboardText()
    {
        ulong h = Handle;
        Span<byte> stackBuf = stackalloc byte[512];
        uint required = 0;
        FerroHostStatus status;
        fixed (byte* ptr = stackBuf)
        {
            status = (FerroHostStatus)Api->ClipboardGetTextUtf8(h, ptr, (uint)stackBuf.Length, &required);
        }

        if (status == FerroHostStatus.Ok)
        {
            return required == 0 ? string.Empty : Encoding.UTF8.GetString(stackBuf[..(int)required]);
        }

        if (status == FerroHostStatus.BufferTooSmall && required > 0)
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent((int)required);
            try
            {
                uint actual = 0;
                fixed (byte* ptr = rented)
                {
                    status = (FerroHostStatus)Api->ClipboardGetTextUtf8(h, ptr, (uint)rented.Length, &actual);
                }
                FerroHostLibraryLoader.ThrowIfFailed(status, Api, "clipboard_get_text_utf8");
                return actual == 0 ? string.Empty : Encoding.UTF8.GetString(rented, 0, (int)actual);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "clipboard_get_text_utf8");
        return string.Empty;
    }

    public void SetClipboardText(ReadOnlySpan<char> text)
    {
        ulong h = Handle;
        byte[]? rented = null;
        int byteCount = text.IsEmpty ? 0 : Encoding.UTF8.GetByteCount(text);
        Span<byte> buf = byteCount <= 256
            ? stackalloc byte[256]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));
        try
        {
            if (byteCount > 0)
            {
                Encoding.UTF8.GetBytes(text, buf);
            }

            fixed (byte* ptr = buf)
            {
                var status = (FerroHostStatus)Api->ClipboardSetTextUtf8(h, byteCount > 0 ? ptr : null, (uint)byteCount);
                FerroHostLibraryLoader.ThrowIfFailed(status, Api, "clipboard_set_text_utf8");
            }
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}

/// <summary>
/// High-level wrapper around a native OS/headless host window handle.
/// </summary>
public sealed unsafe class FerroWindow : FerroHostHandleBase
{
    internal FerroWindow(FerroHostApi* api, ulong handle) : base(api, handle)
    {
    }

    public void Show()
        => FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowShow(Handle), Api, "window_show");

    public void Hide()
        => FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowHide(Handle), Api, "window_hide");

    public void SetTitle(ReadOnlySpan<char> title)
    {
        ulong h = Handle;
        byte[]? rented = null;
        int byteCount = title.IsEmpty ? 0 : Encoding.UTF8.GetByteCount(title);
        Span<byte> buf = byteCount <= 256
            ? stackalloc byte[256]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));
        try
        {
            if (byteCount > 0)
            {
                Encoding.UTF8.GetBytes(title, buf);
            }

            fixed (byte* ptr = buf)
            {
                var status = (FerroHostStatus)Api->WindowSetTitleUtf8(h, byteCount > 0 ? ptr : null, (uint)byteCount);
                FerroHostLibraryLoader.ThrowIfFailed(status, Api, "window_set_title_utf8");
            }
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public void SetSize(float width, float height)
        => FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowSetSize(Handle, width, height), Api, "window_set_size");

    public void SetPosition(int x, int y)
        => FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowSetPosition(Handle, x, y), Api, "window_set_position");

    public void SetState(FerroHostWindowState state)
        => FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowSetState(Handle, (uint)state), Api, "window_set_state");

    public void SetDecorations(FerroHostWindowDecorations decorations)
        => FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowSetDecorations(Handle, (uint)decorations), Api, "window_set_decorations");

    public void SetTopmost(bool topmost)
        => FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowSetTopmost(Handle, topmost ? 1u : 0u), Api, "window_set_topmost");

    public void SetEnabled(bool enabled)
        => FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowSetEnabled(Handle, enabled ? 1u : 0u), Api, "window_set_enabled");

    public void SetParent(FerroWindow? parent)
        => FerroHostLibraryLoader.ThrowIfFailed(
            (FerroHostStatus)Api->WindowSetParent(Handle, parent?.Handle ?? FerroHostConstants.HandleNull),
            Api,
            "window_set_parent");

    public void SetCursor(FerroHostStandardCursor cursor)
        => FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowSetCursor(Handle, (uint)cursor), Api, "window_set_cursor");

    public void SetCustomCursorRgba(uint width, uint height, int hotspotX, int hotspotY, ReadOnlySpan<byte> rgba)
    {
        ulong h = Handle;
        fixed (byte* ptr = rgba)
        {
            var status = (FerroHostStatus)Api->WindowSetCustomCursorRgba(
                h, width, height, hotspotX, hotspotY, ptr, (uint)rgba.Length);
            FerroHostLibraryLoader.ThrowIfFailed(status, Api, "window_set_custom_cursor_rgba");
        }
    }

    public void SetIconRgba(uint width, uint height, ReadOnlySpan<byte> rgba)
    {
        ulong h = Handle;
        fixed (byte* ptr = rgba)
        {
            var status = (FerroHostStatus)Api->WindowSetIconRgba(
                h, width, height, rgba.IsEmpty ? null : ptr, (uint)rgba.Length);
            FerroHostLibraryLoader.ThrowIfFailed(status, Api, "window_set_icon_rgba");
        }
    }

    public void SetImeRect(float x, float y, float width, float height)
        => FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowSetImeRect(Handle, x, y, width, height), Api, "window_set_ime_rect");

    public void RequestRedraw()
        => FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowRequestRedraw(Handle), Api, "window_request_redraw");

    public FerroHostWindowMetrics GetMetrics()
    {
        FerroHostWindowMetrics metrics = default;
        var status = (FerroHostStatus)Api->WindowGetMetrics(Handle, &metrics);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "window_get_metrics");
        return metrics;
    }

    public FerroHostRawHandles GetRawHandles()
    {
        FerroHostRawHandles handles = default;
        var status = (FerroHostStatus)Api->WindowGetRawHandles(Handle, &handles);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "window_get_raw_handles");
        return handles;
    }

    public void Activate()
    {
        if (!FerroHostLibraryLoader.HasExtendedSlots(Api) || Api->WindowActivate == null)
        {
            return;
        }
        FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowActivate(Handle), Api, "window_activate");
    }

    public void SetImeActive(bool active)
    {
        if (!FerroHostLibraryLoader.HasExtendedSlots(Api) || Api->WindowSetImeActive == null)
        {
            return;
        }
        FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowSetImeActive(Handle, active ? 1u : 0u), Api, "window_set_ime_active");
    }

    public void SetSizeConstraints(float minWidth, float minHeight, float maxWidth, float maxHeight)
    {
        if (!FerroHostLibraryLoader.HasExtendedSlots(Api) || Api->WindowSetSizeConstraints == null)
        {
            return;
        }
        FerroHostLibraryLoader.ThrowIfFailed(
            (FerroHostStatus)Api->WindowSetSizeConstraints(Handle, minWidth, minHeight, maxWidth, maxHeight),
            Api,
            "window_set_size_constraints");
    }

    public void SetOpacity(float opacity)
    {
        if (!FerroHostLibraryLoader.HasExtendedSlots(Api) || Api->WindowSetOpacity == null)
        {
            return;
        }
        FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowSetOpacity(Handle, opacity), Api, "window_set_opacity");
    }

    public void SetChromeFlags(FerroHostWindowFlags mask, FerroHostWindowFlags values)
    {
        if (!FerroHostLibraryLoader.HasExtendedSlots(Api) || Api->WindowSetChromeFlags == null)
        {
            return;
        }
        FerroHostLibraryLoader.ThrowIfFailed(
            (FerroHostStatus)Api->WindowSetChromeFlags(Handle, (uint)mask, (uint)values),
            Api,
            "window_set_chrome_flags");
    }

    public void SetZOrder(FerroHostZOrderMode mode)
    {
        if (!FerroHostLibraryLoader.HasExtendedSlots(Api) || Api->WindowSetZOrder == null)
        {
            return;
        }
        FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowSetZOrder(Handle, (uint)mode), Api, "window_set_z_order");
    }

    public void PointToScreen(float clientX, float clientY, out int screenX, out int screenY)
    {
        if (!FerroHostLibraryLoader.HasExtendedSlots(Api) || Api->WindowPointToScreen == null)
        {
            var metrics = GetMetrics();
            float s = metrics.ScaleFactor > 0f ? metrics.ScaleFactor : 1f;
            screenX = metrics.PosX + (int)MathF.Round(clientX * s);
            screenY = metrics.PosY + (int)MathF.Round(clientY * s);
            return;
        }
        int sx = 0, sy = 0;
        FerroHostLibraryLoader.ThrowIfFailed(
            (FerroHostStatus)Api->WindowPointToScreen(Handle, clientX, clientY, &sx, &sy),
            Api,
            "window_point_to_screen");
        screenX = sx;
        screenY = sy;
    }

    public void BeginMoveDrag()
    {
        if (!FerroHostLibraryLoader.HasExtendedSlots(Api) || Api->WindowBeginMoveDrag == null)
        {
            return;
        }
        FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowBeginMoveDrag(Handle), Api, "window_begin_move_drag");
    }

    public FerroHostInsets GetInsets()
    {
        if (!FerroHostLibraryLoader.HasSlot(Api, 67) || Api->WindowGetInsets == null)
        {
            return new FerroHostInsets { StructSize = (uint)sizeof(FerroHostInsets) };
        }
        FerroHostInsets insets = default;
        FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowGetInsets(Handle, &insets), Api, "window_get_insets");
        return insets;
    }

    public void SetTextInputOptions(in FerroHostTextInputOptions options)
    {
        if (!FerroHostLibraryLoader.HasSlot(Api, 68) || Api->WindowSetTextInputOptions == null)
        {
            return;
        }
        FerroHostTextInputOptions copy = options;
        if (copy.StructSize == 0)
        {
            copy.StructSize = (uint)sizeof(FerroHostTextInputOptions);
        }
        FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowSetTextInputOptions(Handle, &copy), Api, "window_set_text_input_options");
    }

    public void SetBackHandled(bool canGoBack)
    {
        if (!FerroHostLibraryLoader.HasSlot(Api, 70) || Api->WindowSetBackHandled == null)
        {
            return;
        }
        FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowSetBackHandled(Handle, canGoBack ? 1u : 0u), Api, "window_set_back_handled");
    }

    public void TriggerHapticFeedback(uint actionCode = 0u, uint feedbackType = 3u)
    {
        if (!FerroHostLibraryLoader.HasSlot(Api, 72) || Api->WindowHapticFeedback == null)
        {
            return;
        }
        FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->WindowHapticFeedback(Handle, actionCode, feedbackType), Api, "window_haptic_feedback");
    }
}

/// <summary>
/// High-level wrapper around a native multi-backend renderer (Vello, Skia, Direct2D, Quartz, ProGPU, ProGPU.Rust).
/// </summary>
public sealed unsafe class FerroRenderer : FerroHostHandleBase
{
    private FerroRenderer(FerroHostApi* api, ulong handle) : base(api, handle)
    {
    }

    public static FerroRenderer Create(
        FerroHostRenderBackend backend = FerroHostRenderBackend.Auto,
        FerroHostRendererConfig? config = null)
    {
        FerroHostApi* api = FerroHostLibraryLoader.Api;
        ulong handle = 0;
        FerroHostStatus status;
        if (config.HasValue)
        {
            FerroHostRendererConfig cfg = config.Value;
            if (cfg.StructSize == 0)
            {
                cfg.StructSize = (uint)sizeof(FerroHostRendererConfig);
            }
            status = (FerroHostStatus)api->RendererCreate((uint)backend, &cfg, &handle);
        }
        else
        {
            status = (FerroHostStatus)api->RendererCreate((uint)backend, null, &handle);
        }

        FerroHostLibraryLoader.ThrowIfFailed(status, api, "renderer_create");
        return new FerroRenderer(api, handle);
    }

    public FerroHostRenderBackend Backend
    {
        get
        {
            uint backend = 0;
            var status = (FerroHostStatus)Api->RendererGetBackend(Handle, &backend);
            FerroHostLibraryLoader.ThrowIfFailed(status, Api, "renderer_get_backend");
            return (FerroHostRenderBackend)backend;
        }
    }

    public FerroCompositor CreateCompositor(FerroHostCompositorConfig? config = null)
    {
        ulong rendererHandle = Handle;
        ulong compositorHandle = 0;
        FerroHostStatus status;
        if (config.HasValue)
        {
            FerroHostCompositorConfig cfg = config.Value;
            if (cfg.StructSize == 0)
            {
                cfg.StructSize = (uint)sizeof(FerroHostCompositorConfig);
            }
            status = (FerroHostStatus)Api->CompositorCreate(rendererHandle, &cfg, &compositorHandle);
        }
        else
        {
            status = (FerroHostStatus)Api->CompositorCreate(rendererHandle, null, &compositorHandle);
        }

        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "compositor_create");
        return new FerroCompositor(Api, compositorHandle);
    }

    public FerroBitmap CreateBitmapRgba(uint width, uint height, uint stride, ReadOnlySpan<byte> rgba)
    {
        ulong rendererHandle = Handle;
        ulong bitmapHandle = 0;
        fixed (byte* ptr = rgba)
        {
            var status = (FerroHostStatus)Api->BitmapCreateRgba(
                rendererHandle, width, height, stride, ptr, (uint)rgba.Length, &bitmapHandle);
            FerroHostLibraryLoader.ThrowIfFailed(status, Api, "bitmap_create_rgba");
        }
        return new FerroBitmap(Api, bitmapHandle);
    }

    public FerroBitmap DecodeBitmap(ReadOnlySpan<byte> encodedBytes)
    {
        ulong rendererHandle = Handle;
        ulong bitmapHandle = 0;
        fixed (byte* ptr = encodedBytes)
        {
            var status = (FerroHostStatus)Api->BitmapDecode(
                rendererHandle, ptr, (uint)encodedBytes.Length, &bitmapHandle);
            FerroHostLibraryLoader.ThrowIfFailed(status, Api, "bitmap_decode");
        }
        return new FerroBitmap(Api, bitmapHandle);
    }

    public FerroGeometry CreatePathGeometry(
        ReadOnlySpan<FerroHostPathVerb> verbs,
        ReadOnlySpan<float> coords,
        FerroHostFillRule fillRule = FerroHostFillRule.NonZero)
    {
        ulong rendererHandle = Handle;
        ulong geomHandle = 0;
        fixed (FerroHostPathVerb* verbPtr = verbs)
        fixed (float* coordPtr = coords)
        {
            var status = (FerroHostStatus)Api->GeometryCreatePath(
                rendererHandle,
                (byte*)verbPtr,
                (uint)verbs.Length,
                coordPtr,
                (uint)coords.Length,
                (uint)fillRule,
                &geomHandle);
            FerroHostLibraryLoader.ThrowIfFailed(status, Api, "geometry_create_path");
        }
        return new FerroGeometry(Api, geomHandle);
    }

    public FerroGeometry CombineGeometry(
        FerroGeometry a,
        FerroGeometry b,
        FerroHostGeometryCombineMode mode)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        ulong geomHandle = 0;
        var status = (FerroHostStatus)Api->GeometryCombine(
            Handle, a.Handle, b.Handle, (uint)mode, &geomHandle);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "geometry_combine");
        return new FerroGeometry(Api, geomHandle);
    }

    public FerroHostTextMetrics MeasureText(
        ReadOnlySpan<char> text,
        float fontSize,
        ReadOnlySpan<char> family = default,
        uint weight = 400u,
        uint slant = 0u,
        float maxWidth = 0f)
    {
        ulong rendererHandle = Handle;
        int famLen = family.IsEmpty ? 0 : Encoding.UTF8.GetByteCount(family);
        int txtLen = text.IsEmpty ? 0 : Encoding.UTF8.GetByteCount(text);
        int totalLen = famLen + txtLen;

        byte[]? rented = null;
        Span<byte> buf = totalLen <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(totalLen));
        try
        {
            if (famLen > 0)
            {
                Encoding.UTF8.GetBytes(family, buf[..famLen]);
            }
            if (txtLen > 0)
            {
                Encoding.UTF8.GetBytes(text, buf.Slice(famLen, txtLen));
            }

            FerroHostTextMetrics metrics = default;
            fixed (byte* basePtr = buf)
            {
                byte* famPtr = famLen > 0 ? basePtr : null;
                byte* txtPtr = txtLen > 0 ? basePtr + famLen : null;
                var status = (FerroHostStatus)Api->TextMeasureUtf8(
                    rendererHandle,
                    famPtr,
                    (uint)famLen,
                    fontSize,
                    weight,
                    slant,
                    txtPtr,
                    (uint)txtLen,
                    maxWidth,
                    &metrics);
                FerroHostLibraryLoader.ThrowIfFailed(status, Api, "text_measure_utf8");
            }

            return metrics;
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public FerroGlyphRun CreateGlyphRun(
        ReadOnlySpan<char> text,
        float fontSize,
        ReadOnlySpan<char> family = default,
        uint weight = 400u,
        uint slant = 0u)
    {
        ulong rendererHandle = Handle;
        int famLen = family.IsEmpty ? 0 : Encoding.UTF8.GetByteCount(family);
        int txtLen = text.IsEmpty ? 0 : Encoding.UTF8.GetByteCount(text);
        int totalLen = famLen + txtLen;

        byte[]? rented = null;
        Span<byte> buf = totalLen <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(totalLen));
        try
        {
            if (famLen > 0)
            {
                Encoding.UTF8.GetBytes(family, buf[..famLen]);
            }
            if (txtLen > 0)
            {
                Encoding.UTF8.GetBytes(text, buf.Slice(famLen, txtLen));
            }

            ulong glyphRunHandle = 0;
            fixed (byte* basePtr = buf)
            {
                byte* famPtr = famLen > 0 ? basePtr : null;
                byte* txtPtr = txtLen > 0 ? basePtr + famLen : null;
                var status = (FerroHostStatus)Api->GlyphRunCreateUtf8(
                    rendererHandle,
                    famPtr,
                    (uint)famLen,
                    fontSize,
                    weight,
                    slant,
                    txtPtr,
                    (uint)txtLen,
                    &glyphRunHandle);
                FerroHostLibraryLoader.ThrowIfFailed(status, Api, "glyph_run_create_utf8");
            }

            return new FerroGlyphRun(Api, glyphRunHandle);
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Loads raw TrueType/OpenType font bytes into a retained <see cref="FerroFont"/> handle.</summary>
    public FerroFont LoadFontBytes(ReadOnlySpan<byte> fontBytes, uint faceIndex = 0u)
    {
        if (!FerroHostLibraryLoader.HasSlot(Api, 60) || Api->FontLoadBytes == null)
        {
            throw new FerroHostException(FerroHostStatus.Unsupported, "font_load_bytes", "Loaded ferroui_host_capi predates font_load_bytes.");
        }

        ulong rendererHandle = Handle;
        ulong fontHandle = 0;
        fixed (byte* ptr = fontBytes)
        {
            var status = (FerroHostStatus)Api->FontLoadBytes(
                rendererHandle, fontBytes.IsEmpty ? null : ptr, (uint)fontBytes.Length, faceIndex, &fontHandle);
            FerroHostLibraryLoader.ThrowIfFailed(status, Api, "font_load_bytes");
        }
        return new FerroFont(Api, fontHandle);
    }

    /// <summary>
    /// Creates a positioned <see cref="FerroGlyphRun"/> from explicit glyph IDs, advances, and optional (dx, dy) offsets.
    /// </summary>
    public FerroGlyphRun CreatePositionedGlyphRun(
        FerroFont font,
        float fontSize,
        ReadOnlySpan<ushort> glyphIds,
        ReadOnlySpan<float> advances = default,
        ReadOnlySpan<float> offsetsXy = default,
        float originX = 0f,
        float originY = 0f)
    {
        ArgumentNullException.ThrowIfNull(font);
        if (!FerroHostLibraryLoader.HasSlot(Api, 61) || Api->GlyphRunCreatePositioned == null)
        {
            throw new FerroHostException(FerroHostStatus.Unsupported, "glyph_run_create_positioned", "Loaded ferroui_host_capi predates glyph_run_create_positioned.");
        }

        ulong rendererHandle = Handle;
        ulong fontHandle = font.Handle;
        ulong runHandle = 0;
        fixed (ushort* gidPtr = glyphIds)
        fixed (float* advPtr = advances)
        fixed (float* offPtr = offsetsXy)
        {
            var status = (FerroHostStatus)Api->GlyphRunCreatePositioned(
                rendererHandle,
                fontHandle,
                fontSize,
                glyphIds.IsEmpty ? null : gidPtr,
                advances.IsEmpty ? null : advPtr,
                offsetsXy.IsEmpty ? null : offPtr,
                (uint)glyphIds.Length,
                originX,
                originY,
                &runHandle);
            FerroHostLibraryLoader.ThrowIfFailed(status, Api, "glyph_run_create_positioned");
        }
        return new FerroGlyphRun(Api, runHandle);
    }
}

/// <summary>
/// High-level wrapper around the native retained visual-tree compositor.
/// </summary>
public sealed unsafe class FerroCompositor : FerroHostHandleBase
{
    internal FerroCompositor(FerroHostApi* api, ulong handle) : base(api, handle)
    {
    }

    public FerroRenderTarget CreateWindowTarget(FerroWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        ulong targetHandle = 0;
        var status = (FerroHostStatus)Api->TargetCreateForWindow(Handle, window.Handle, &targetHandle);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "target_create_for_window");
        return new FerroRenderTarget(Api, targetHandle);
    }

    public FerroRenderTarget CreateOffscreenTarget(uint width, uint height, float scale = 1f)
    {
        ulong targetHandle = 0;
        var status = (FerroHostStatus)Api->TargetCreateOffscreen(Handle, width, height, scale, &targetHandle);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "target_create_offscreen");
        return new FerroRenderTarget(Api, targetHandle);
    }

    /// <summary>
    /// Creates a GPU-accelerated render target attached to an external OS/mobile/web raw surface handle
    /// (e.g., Android <c>ANativeWindow*</c>, iOS <c>UIView*</c>/<c>CAMetalLayer*</c>, or HTML canvas).
    /// </summary>
    public FerroRenderTarget CreateRawHandleTarget(in FerroHostRawHandles rawHandles, uint width, uint height, float scale = 1f)
    {
        if (!FerroHostLibraryLoader.HasSlot(Api, 63) || Api->TargetCreateForRawHandle == null)
        {
            throw new FerroHostException(
                FerroHostStatus.Unsupported,
                "target_create_for_raw_handle",
                "Loaded ferroui_host_capi predates target_create_for_raw_handle.");
        }

        FerroHostRawHandles copy = rawHandles;
        ulong targetHandle = 0;
        var status = (FerroHostStatus)Api->TargetCreateForRawHandle(Handle, &copy, width, height, scale, &targetHandle);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "target_create_for_raw_handle");
        return new FerroRenderTarget(Api, targetHandle);
    }

    public void SubmitRing(FerroRenderTarget target, ReadOnlySpan<byte> ringBytes)
    {
        ArgumentNullException.ThrowIfNull(target);
        ulong compHandle = Handle;
        ulong targetHandle = target.Handle;
        fixed (byte* ptr = ringBytes)
        {
            var status = (FerroHostStatus)Api->CompositorSubmitRing(
                compHandle, targetHandle, ptr, (uint)ringBytes.Length);
            FerroHostLibraryLoader.ThrowIfFailed(status, Api, "compositor_submit_ring");
        }
    }

    public FerroHostFrameStats RenderFrame(FerroRenderTarget target, double timestampSec)
    {
        ArgumentNullException.ThrowIfNull(target);
        FerroHostFrameStats stats = default;
        var status = (FerroHostStatus)Api->CompositorRenderFrame(Handle, target.Handle, timestampSec, &stats);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "compositor_render_frame");
        return stats;
    }

    /// <summary>
    /// Submits an <c>'FHS1'</c> scene command ring and renders the frame in a single C-ABI call
    /// when slot 62 is available, falling back seamlessly to <see cref="SubmitRing"/> + <see cref="RenderFrame"/>.
    /// </summary>
    public FerroHostFrameStats SubmitAndRenderRing(FerroRenderTarget target, ReadOnlySpan<byte> ringBytes, double timestampSec)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (FerroHostLibraryLoader.HasSlot(Api, 62) && Api->CompositorSubmitAndRenderRing != null)
        {
            ulong compHandle = Handle;
            ulong targetHandle = target.Handle;
            FerroHostFrameStats stats = default;
            fixed (byte* ptr = ringBytes)
            {
                var status = (FerroHostStatus)Api->CompositorSubmitAndRenderRing(
                    compHandle,
                    targetHandle,
                    ringBytes.IsEmpty ? null : ptr,
                    (uint)ringBytes.Length,
                    timestampSec,
                    &stats);
                FerroHostLibraryLoader.ThrowIfFailed(status, Api, "compositor_submit_and_render_ring");
            }
            return stats;
        }

        if (!ringBytes.IsEmpty)
        {
            SubmitRing(target, ringBytes);
        }
        return RenderFrame(target, timestampSec);
    }

    public void StartScalarAnimation(
        FerroRenderTarget target,
        uint visualId,
        FerroHostAnimProperty property,
        float from,
        float to,
        double durationSec,
        FerroHostEasingKind easing = FerroHostEasingKind.Linear)
    {
        ArgumentNullException.ThrowIfNull(target);
        var status = (FerroHostStatus)Api->AnimationStartScalar(
            Handle, target.Handle, visualId, (uint)property, from, to, durationSec, (uint)easing);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "animation_start_scalar");
    }

    public void StartSpringAnimation(
        FerroRenderTarget target,
        uint visualId,
        FerroHostAnimProperty property,
        float from,
        float to,
        float initialVelocity,
        float stiffness,
        float damping,
        float mass = 1f)
    {
        ArgumentNullException.ThrowIfNull(target);
        var status = (FerroHostStatus)Api->AnimationStartSpring(
            Handle, target.Handle, visualId, (uint)property, from, to, initialVelocity, stiffness, damping, mass);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "animation_start_spring");
    }

    public void StopAnimation(
        FerroRenderTarget target,
        uint visualId,
        FerroHostAnimProperty property = FerroHostAnimProperty.All)
    {
        ArgumentNullException.ThrowIfNull(target);
        var status = (FerroHostStatus)Api->AnimationStop(Handle, target.Handle, visualId, (uint)property);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "animation_stop");
    }
}

/// <summary>
/// High-level wrapper around a native window or offscreen render target carrying a retained visual tree.
/// </summary>
public sealed unsafe class FerroRenderTarget : FerroHostHandleBase
{
    internal FerroRenderTarget(FerroHostApi* api, ulong handle) : base(api, handle)
    {
    }

    public void Resize(uint width, uint height, float scale = 1f)
        => FerroHostLibraryLoader.ThrowIfFailed((FerroHostStatus)Api->TargetResize(Handle, width, height, scale), Api, "target_resize");

    public void SetRawHandle(FerroHostRawHandles? rawHandles, uint width, uint height, float scale = 1f)
    {
        if (!FerroHostLibraryLoader.HasSlot(Api, 65) || Api->TargetSetRawHandle == null)
        {
            return;
        }
        if (rawHandles.HasValue)
        {
            FerroHostRawHandles copy = rawHandles.Value;
            FerroHostLibraryLoader.ThrowIfFailed(
                (FerroHostStatus)Api->TargetSetRawHandle(Handle, &copy, width, height, scale),
                Api,
                "target_set_raw_handle");
        }
        else
        {
            FerroHostLibraryLoader.ThrowIfFailed(
                (FerroHostStatus)Api->TargetSetRawHandle(Handle, null, width, height, scale),
                Api,
                "target_set_raw_handle");
        }
    }

    /// <summary>
    /// Reads tightly packed RGBA8 pixels into <paramref name="destination"/> with zero allocations.
    /// Returns <see langword="false"/> if <paramref name="destination"/> is too small (with <paramref name="width"/>,
    /// <paramref name="height"/>, and <paramref name="stride"/> still populated).
    /// </summary>
    public bool TryReadPixelsRgba(Span<byte> destination, out uint width, out uint height, out uint stride)
    {
        ulong h = Handle;
        uint w = 0, ht = 0, st = 0;
        FerroHostStatus status;
        fixed (byte* ptr = destination)
        {
            status = (FerroHostStatus)Api->TargetReadPixelsRgba(
                h, destination.IsEmpty ? null : ptr, (uint)destination.Length, &w, &ht, &st);
        }

        width = w;
        height = ht;
        stride = st;

        if (status == FerroHostStatus.Ok)
        {
            return true;
        }
        if (status == FerroHostStatus.BufferTooSmall)
        {
            return false;
        }

        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "target_read_pixels_rgba");
        return false;
    }

    public byte[] ReadPixelsRgba(out uint width, out uint height, out uint stride)
    {
        _ = TryReadPixelsRgba(Span<byte>.Empty, out width, out height, out stride);
        int needed = checked((int)(stride * height));
        if (needed == 0)
        {
            return Array.Empty<byte>();
        }

        byte[] pixels = new byte[needed];
        if (!TryReadPixelsRgba(pixels, out width, out height, out stride))
        {
            // Target resized concurrently between query and read; retry once with updated dimensions.
            pixels = new byte[checked((int)(stride * height))];
            if (!TryReadPixelsRgba(pixels, out width, out height, out stride))
            {
                throw new FerroHostException(FerroHostStatus.BufferTooSmall, "target_read_pixels_rgba", "Destination buffer too small.");
            }
        }
        return pixels;
    }

    /// <summary>
    /// Encodes the render target surface as PNG directly into <paramref name="destination"/> without allocations.
    /// Returns <see langword="false"/> if <paramref name="destination"/> is too small, setting <paramref name="bytesWritten"/>
    /// to the required byte count.
    /// </summary>
    public bool TryEncodePng(Span<byte> destination, out int bytesWritten)
    {
        ulong h = Handle;
        uint len = 0;
        FerroHostStatus status;
        fixed (byte* ptr = destination)
        {
            status = (FerroHostStatus)Api->TargetEncodePng(
                h, destination.IsEmpty ? null : ptr, (uint)destination.Length, &len);
        }

        bytesWritten = (int)len;
        if (status == FerroHostStatus.Ok)
        {
            return true;
        }
        if (status == FerroHostStatus.BufferTooSmall)
        {
            return false;
        }

        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "target_encode_png");
        return false;
    }

    public byte[] EncodePng()
    {
        _ = TryEncodePng(Span<byte>.Empty, out int required);
        if (required <= 0)
        {
            return Array.Empty<byte>();
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            byte[] png = new byte[required];
            if (TryEncodePng(png, out int actual))
            {
                if (actual < png.Length)
                {
                    Array.Resize(ref png, actual);
                }
                return png;
            }
            if (actual <= required)
            {
                break;
            }
            required = actual;
        }
        throw new FerroHostException(FerroHostStatus.BufferTooSmall, "target_encode_png", "PNG buffer too small.");
    }

    /// <summary>
    /// Performs native front-to-back hit-testing in logical coordinates, writing matches into <paramref name="buffer"/>
    /// with zero heap allocations and returning the total number of matching visuals.
    /// </summary>
    public int HitTestPoint(float x, float y, Span<FerroHostHitResult> buffer)
    {
        ulong h = Handle;
        uint count = 0;
        FerroHostStatus status;
        fixed (FerroHostHitResult* ptr = buffer)
        {
            status = (FerroHostStatus)Api->TargetHitTestPoint(
                h, x, y, buffer.IsEmpty ? null : ptr, (uint)buffer.Length, &count);
        }

        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "target_hit_test_point");
        return (int)count;
    }
}

/// <summary>High-level wrapper around a native immutable bitmap handle.</summary>
public sealed unsafe class FerroBitmap : FerroHostHandleBase
{
    internal FerroBitmap(FerroHostApi* api, ulong handle) : base(api, handle)
    {
    }

    public void GetSize(out uint width, out uint height)
    {
        uint w = 0, h = 0;
        var status = (FerroHostStatus)Api->BitmapGetSize(Handle, &w, &h);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "bitmap_get_size");
        width = w;
        height = h;
    }
}

/// <summary>High-level wrapper around a native vector path/combined geometry handle.</summary>
public sealed unsafe class FerroGeometry : FerroHostHandleBase
{
    internal FerroGeometry(FerroHostApi* api, ulong handle) : base(api, handle)
    {
    }

    public bool HitTest(float x, float y, float strokeWidth = 0f)
    {
        uint hit = 0;
        var status = (FerroHostStatus)Api->GeometryHitTest(Handle, x, y, strokeWidth, &hit);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "geometry_hit_test");
        return hit != 0;
    }

    public FerroHostRectF GetBounds()
    {
        FerroHostRectF bounds = default;
        var status = (FerroHostStatus)Api->GeometryGetBounds(Handle, &bounds);
        FerroHostLibraryLoader.ThrowIfFailed(status, Api, "geometry_get_bounds");
        return bounds;
    }
}

/// <summary>High-level wrapper around a native loaded font typeface handle.</summary>
public sealed unsafe class FerroFont : FerroHostHandleBase
{
    internal FerroFont(FerroHostApi* api, ulong handle) : base(api, handle)
    {
    }
}

/// <summary>High-level wrapper around a native shaped glyph-run handle.</summary>
public sealed unsafe class FerroGlyphRun : FerroHostHandleBase
{
    internal FerroGlyphRun(FerroHostApi* api, ulong handle) : base(api, handle)
    {
    }
}
