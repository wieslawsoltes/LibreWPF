using System.Buffers;
using FerroUI.Host.Interop;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;

namespace LibreWPF.FerroUI;

/// <summary>
/// Zero-allocation <c>'FHE1'</c> event-ring dispatcher pump bridging <see cref="FerroEventLoop"/>
/// directly to WPF's <see cref="PortableWpfServiceRegistry.NativeInputPump"/> with thread-safe
/// <see cref="Wake"/> and <see cref="PostUserEvent"/> support (zero polling sleep).
/// </summary>
public sealed class FerroWpfDispatcherPump : ILibreWpfDispatcherPump
{
    private const int DefaultRingBufferCapacity = 64 * 1024;
    private const int MaxRingBufferCapacity = 4 * 1024 * 1024;

    private readonly FerroEventLoop? _eventLoop;
    private readonly bool _ownsEventLoop;
    private readonly object _windowsGate = new();
    private readonly Dictionary<ulong, FerroWpfWindowHost> _windowsByHandle = new();
    private byte[] _ringBuffer;
    private int _isPumping;
    private bool _disposed;

    public FerroWpfDispatcherPump(FerroEventLoop? eventLoop, bool ownsEventLoop = false, int ringBufferCapacity = DefaultRingBufferCapacity)
    {
        _eventLoop = eventLoop;
        _ownsEventLoop = ownsEventLoop;
        int cap = Math.Max(ringBufferCapacity, 16 + 96 * 4);
        _ringBuffer = ArrayPool<byte>.Shared.Rent(cap);
    }

    public FerroEventLoop? EventLoop => _eventLoop;

    public bool IsDisposed => _disposed;

    public event Action<ulong, ulong>? UserEventReceived;

    public event Action? Resumed;

    public event Action? Exiting;

    public event Action<ulong, float, float, float, float, bool>? InsetsChanged;

    public event Action<ulong, bool, float, float, float, float>? InputPaneChanged;

    public event Action<ulong, uint, float, float, float, int>? BackRequested;

    public event Action<ulong, int, int>? AsyncResultReceived;

    public event Action<ulong, uint, uint, float, float, uint, string?>? DragDropReceived;

    public event Action<bool, bool>? ThemeChanged;

    internal void RegisterWindow(ulong windowHandle, FerroWpfWindowHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        lock (_windowsGate)
        {
            _windowsByHandle[windowHandle] = host;
        }
    }

    internal void UnregisterWindow(ulong windowHandle, FerroWpfWindowHost host)
    {
        lock (_windowsGate)
        {
            if (_windowsByHandle.TryGetValue(windowHandle, out FerroWpfWindowHost? existing) &&
                ReferenceEquals(existing, host))
            {
                _windowsByHandle.Remove(windowHandle);
            }
        }
    }

    /// <summary>
    /// Installs this pump into <see cref="PortableWpfServiceRegistry.NativeInputPump"/> so WPF's
    /// <c>Dispatcher.NativeInputPump</c> drains <c>'FHE1'</c> events during nested frames
    /// (<c>Window.ShowDialog</c>, drag-and-drop, modal menus) without busy polling.
    /// </summary>
    public IDisposable BindToPortableDispatcher()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Action pumpDelegate = PumpOnceNonBlocking;
        PortableWpfServiceRegistry.NativeInputPump = pumpDelegate;
        return new DispatcherBinding(pumpDelegate);
    }

    /// <summary>
    /// Pumps pending OS/window/user events from <see cref="FerroEventLoop"/> into a pooled
    /// <c>'FHE1'</c> buffer and dispatches them to registered windows with zero per-event allocations.
    /// </summary>
    public int PumpEvents(uint timeoutMs = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_eventLoop is null || _eventLoop.IsDisposed)
        {
            return 0;
        }

        if (Interlocked.CompareExchange(ref _isPumping, 1, 0) != 0)
        {
            return 0;
        }

        try
        {
            int bytesWritten;
            while (true)
            {
                try
                {
                    _ = _eventLoop.PumpEvents(_ringBuffer, timeoutMs, out bytesWritten);
                    break;
                }
                catch (FerroHostException ex) when (ex.Status == FerroHostStatus.BufferTooSmall && _ringBuffer.Length < MaxRingBufferCapacity)
                {
                    int nextCap = Math.Min(_ringBuffer.Length * 2, MaxRingBufferCapacity);
                    byte[] next = ArrayPool<byte>.Shared.Rent(nextCap);
                    ArrayPool<byte>.Shared.Return(_ringBuffer);
                    _ringBuffer = next;
                    timeoutMs = 0; // retry immediately without additional wait
                }
            }

            if (bytesWritten <= 0)
            {
                return 0;
            }

            return ProcessEventRing(_ringBuffer.AsSpan(0, bytesWritten));
        }
        finally
        {
            Volatile.Write(ref _isPumping, 0);
        }
    }

    /// <summary>
    /// Decodes a raw <c>'FHE1'</c> event ring snapshot using <see cref="FerroEventReader"/>
    /// and routes every record to its target <see cref="FerroWpfWindowHost"/> or pump callback.
    /// </summary>
    public int ProcessEventRing(ReadOnlySpan<byte> ringBuffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var reader = new FerroEventReader(ringBuffer);
        if (!reader.IsValid || reader.EventCount == 0)
        {
            return 0;
        }

        int dispatched = 0;
        while (reader.TryReadNext(out FerroHostEventRecord record))
        {
            dispatched++;
            DispatchRecord(in record);
        }

        return dispatched;
    }

    public void Wake()
    {
        if (_disposed || _eventLoop is null || _eventLoop.IsDisposed)
        {
            return;
        }

        _eventLoop.Wake();
    }

    public void PostUserEvent(ulong tag, ulong payload)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_eventLoop is null || _eventLoop.IsDisposed)
        {
            UserEventReceived?.Invoke(tag, payload);
            return;
        }

        _eventLoop.PostUserEvent(tag, payload);
    }

    public void InjectEvents(ReadOnlySpan<FerroHostEventRecord> records)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (records.IsEmpty)
        {
            return;
        }

        if (_eventLoop is not null && !_eventLoop.IsDisposed)
        {
            _eventLoop.InjectEvents(records);
            return;
        }

        for (int i = 0; i < records.Length; i++)
        {
            DispatchRecord(in records[i]);
        }
    }

    private void PumpOnceNonBlocking()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _ = PumpEvents(0);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (FerroHostException)
        {
        }
    }

    private void DispatchRecord(in FerroHostEventRecord record)
    {
        switch (record.Kind)
        {
            case FerroHostEventKind.UserEvent:
                FerroEventReader.UnpackUserEvent(in record, out ulong tag, out ulong payload);
                UserEventReceived?.Invoke(tag, payload);
                if (record.Window != FerroHostConstants.HandleNull && TryGetWindow(record.Window, out FerroWpfWindowHost? userWin))
                {
                    userWin.DispatchEventRecord(in record);
                }
                return;

            case FerroHostEventKind.Resumed:
                Resumed?.Invoke();
                return;

            case FerroHostEventKind.Exiting:
                Exiting?.Invoke();
                return;

            case FerroHostEventKind.InsetsChanged:
                FerroEventReader.UnpackInsetsChanged(in record, out float il, out float it, out float ir, out float ib, out bool iedge);
                InsetsChanged?.Invoke(record.Window, il, it, ir, ib, iedge);
                return;

            case FerroHostEventKind.InputPaneChanged:
                FerroEventReader.UnpackInputPaneChanged(in record, out bool open, out float px, out float py, out float pw, out float ph);
                InputPaneChanged?.Invoke(record.Window, open, px, py, pw, ph);
                return;

            case FerroHostEventKind.BackRequested:
                FerroEventReader.UnpackBackRequested(in record, out uint bPhase, out float bProg, out float bx, out float by, out int bEdge);
                BackRequested?.Invoke(record.Window, bPhase, bProg, bx, by, bEdge);
                return;

            case FerroHostEventKind.AsyncResult:
                FerroEventReader.UnpackAsyncResult(in record, out ulong reqId, out int status, out int byteLen);
                AsyncResultReceived?.Invoke(reqId, status, byteLen);
                return;

            case FerroHostEventKind.DragDrop:
                FerroEventReader.UnpackDragDrop(in record, out uint ddKind, out uint ddEff, out float ddx, out float ddy, out uint ddMods);
                string? ddText = record.TextLen > 0u ? FerroEventReader.DecodeInlineString(in record) : null;
                DragDropReceived?.Invoke(record.Window, ddKind, ddEff, ddx, ddy, ddMods, ddText);
                return;

            case FerroHostEventKind.ThemeChanged:
                bool isDark = FerroEventReader.UnpackThemeIsDark(in record);
                bool isHc = (record.Flags & 2u) != 0u;
                ThemeChanged?.Invoke(isDark, isHc);
                return;

            case FerroHostEventKind.None:
                return;

            default:
                if (record.Window != FerroHostConstants.HandleNull && TryGetWindow(record.Window, out FerroWpfWindowHost? target))
                {
                    target.DispatchEventRecord(in record);
                }
                return;
        }
    }

    private bool TryGetWindow(ulong handle, out FerroWpfWindowHost host)
    {
        lock (_windowsGate)
        {
            return _windowsByHandle.TryGetValue(handle, out host!);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_windowsGate)
        {
            _windowsByHandle.Clear();
        }

        byte[] buf = _ringBuffer;
        _ringBuffer = Array.Empty<byte>();
        if (buf.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }

        if (_ownsEventLoop)
        {
            _eventLoop?.Dispose();
        }
    }

    private sealed class DispatcherBinding : IDisposable
    {
        private Action? _delegate;

        public DispatcherBinding(Action pumpDelegate)
        {
            _delegate = pumpDelegate;
        }

        public void Dispose()
        {
            Action? d = Interlocked.Exchange(ref _delegate, null);
            if (d is not null && ReferenceEquals(PortableWpfServiceRegistry.NativeInputPump, d))
            {
                PortableWpfServiceRegistry.NativeInputPump = null;
            }
        }
    }
}
