using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace FerroUI.Host.Interop;

/// <summary>
/// Zero-allocation <see langword="ref struct"/> reader over a native <c>'FHE1'</c> event ring buffer
/// populated by <c>event_loop_pump</c>.
/// </summary>
public ref struct FerroEventReader
{
    private const int HeaderSize = 16;
    private const int RecordSize = 96;

    private readonly ReadOnlySpan<byte> _recordsBytes;
    private readonly int _eventCount;
    private readonly int _totalBytes;
    private readonly bool _isValid;
    private int _index;

    public FerroEventReader(ReadOnlySpan<byte> ringBuffer)
    {
        _index = 0;

        if (ringBuffer.Length < HeaderSize)
        {
            _recordsBytes = ReadOnlySpan<byte>.Empty;
            _eventCount = 0;
            _totalBytes = 0;
            _isValid = false;
            return;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(ringBuffer[0..4]);
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(ringBuffer[4..8]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(ringBuffer[8..12]);
        uint totalBytes = BinaryPrimitives.ReadUInt32LittleEndian(ringBuffer[12..16]);

        if (magic != FerroHostConstants.EventRingMagic
            || version != FerroHostConstants.EventRingVersion
            || totalBytes < HeaderSize
            || totalBytes > (uint)ringBuffer.Length)
        {
            _recordsBytes = ReadOnlySpan<byte>.Empty;
            _eventCount = 0;
            _totalBytes = 0;
            _isValid = false;
            return;
        }

        ulong expectedBytes = (ulong)HeaderSize + (ulong)count * RecordSize;
        if (expectedBytes > totalBytes || count > int.MaxValue)
        {
            _recordsBytes = ReadOnlySpan<byte>.Empty;
            _eventCount = 0;
            _totalBytes = 0;
            _isValid = false;
            return;
        }

        _eventCount = (int)count;
        _totalBytes = (int)totalBytes;
        _recordsBytes = ringBuffer.Slice(HeaderSize, _eventCount * RecordSize);
        _isValid = true;
    }

    /// <summary>Whether the underlying buffer carried a valid <c>'FHE1'</c> header and bounds.</summary>
    public readonly bool IsValid => _isValid;

    /// <summary>Total number of <see cref="FerroHostEventRecord"/> items in this ring snapshot.</summary>
    public readonly int EventCount => _eventCount;

    /// <summary>Number of unread events remaining in this reader.</summary>
    public readonly int RemainingCount => _eventCount - _index;

    /// <summary>Total valid byte length reported by the <c>'FHE1'</c> header.</summary>
    public readonly int TotalBytes => _totalBytes;

    /// <summary>
    /// Returns a zero-copy read-only span directly over the 96-byte <see cref="FerroHostEventRecord"/>
    /// records inside the native <c>'FHE1'</c> ring buffer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ReadOnlySpan<FerroHostEventRecord> AsSpan()
        => _isValid
            ? MemoryMarshal.Cast<byte, FerroHostEventRecord>(_recordsBytes)
            : ReadOnlySpan<FerroHostEventRecord>.Empty;

    /// <summary>Reads the next 96-byte event record without heap allocations.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadNext(out FerroHostEventRecord record)
    {
        if (!_isValid || _index >= _eventCount)
        {
            record = default;
            return false;
        }

        int byteOffset = _index * RecordSize;
        record = MemoryMarshal.Read<FerroHostEventRecord>(_recordsBytes.Slice(byteOffset, RecordSize));
        _index++;
        return true;
    }

    /// <summary>Resets the reader cursor back to the first event.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Reset() => _index = 0;

    /// <summary>Enables zero-allocation <see langword="foreach"/> iteration over the event ring.</summary>
    public readonly Enumerator GetEnumerator() => new(_recordsBytes, _eventCount, _isValid);

    public ref struct Enumerator
    {
        private readonly ReadOnlySpan<byte> _recordsBytes;
        private readonly int _eventCount;
        private readonly bool _isValid;
        private int _index;
        private FerroHostEventRecord _current;

        internal Enumerator(ReadOnlySpan<byte> recordsBytes, int eventCount, bool isValid)
        {
            _recordsBytes = recordsBytes;
            _eventCount = eventCount;
            _isValid = isValid;
            _index = 0;
            _current = default;
        }

        public readonly FerroHostEventRecord Current => _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (!_isValid || _index >= _eventCount)
            {
                return false;
            }

            _current = MemoryMarshal.Read<FerroHostEventRecord>(_recordsBytes.Slice(_index * RecordSize, RecordSize));
            _index++;
            return true;
        }
    }

    // ========================================================================
    // Zero-Allocation Typed Field Unpackers Matching include/ferroui_host.h
    // ========================================================================

    /// <summary>
    /// Returns a zero-allocation read-only view of the inline UTF-8 text payload inside
    /// <see cref="FerroHostEventKind.TextInput"/> or <see cref="FerroHostEventKind.Ime"/> records.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<byte> GetInlineUtf8(in FerroHostEventRecord record)
    {
        int len = (int)Math.Min(record.TextLen, 28u);
        ReadOnlySpan<byte> full = record.TextUtf8;
        return full[..len];
    }

    /// <summary>Decodes the inline UTF-8 payload to a managed <see cref="string"/>.</summary>
    public static string DecodeInlineString(in FerroHostEventRecord record)
    {
        ReadOnlySpan<byte> utf8 = GetInlineUtf8(in record);
        return utf8.IsEmpty ? string.Empty : Encoding.UTF8.GetString(utf8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackResized(
        in FerroHostEventRecord record,
        out float logicalWidth,
        out float logicalHeight,
        out int physicalWidth,
        out int physicalHeight,
        out uint reason)
    {
        logicalWidth = record.F32_0;
        logicalHeight = record.F32_1;
        physicalWidth = record.I32_0;
        physicalHeight = record.I32_1;
        reason = record.Flags;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackMoved(in FerroHostEventRecord record, out int x, out int y)
    {
        x = record.I32_0;
        y = record.I32_1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackScaleFactorChanged(
        in FerroHostEventRecord record,
        out double scaleFactor,
        out float newLogicalWidth,
        out float newLogicalHeight)
    {
        scaleFactor = BitConverter.UInt64BitsToDouble(record.U64_0);
        newLogicalWidth = record.F32_0;
        newLogicalHeight = record.F32_1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool UnpackFocused(in FerroHostEventRecord record) => (record.Flags & 1u) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackRedrawRect(
        in FerroHostEventRecord record,
        out float x,
        out float y,
        out float width,
        out float height)
    {
        x = record.F32_0;
        y = record.F32_1;
        width = record.F32_2;
        height = record.F32_3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackWindowStateChanged(
        in FerroHostEventRecord record,
        out FerroHostWindowState state,
        out bool occluded)
    {
        state = (FerroHostWindowState)record.Flags;
        occluded = record.I32_0 != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackKey(
        in FerroHostEventRecord record,
        out bool isPressed,
        out uint modifiers,
        out int key,
        out int physicalKey,
        out ulong deviceId)
    {
        isPressed = (record.Flags & 1u) != 0;
        modifiers = record.Flags >> 4;
        key = record.I32_0;
        physicalKey = record.I32_1;
        deviceId = record.U64_1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackPointerMoved(
        in FerroHostEventRecord record,
        out float x,
        out float y,
        out uint modifiers,
        out ulong pointerId,
        out int deviceKind)
    {
        x = record.F32_0;
        y = record.F32_1;
        modifiers = record.Flags;
        pointerId = record.U64_0;
        deviceKind = record.I32_0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackPointerButton(
        in FerroHostEventRecord record,
        out float x,
        out float y,
        out bool isPressed,
        out uint modifiers,
        out int button,
        out ulong pointerId)
    {
        x = record.F32_0;
        y = record.F32_1;
        isPressed = (record.Flags & 1u) != 0;
        modifiers = record.Flags >> 4;
        button = record.I32_0;
        pointerId = record.U64_0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackPointerWheel(
        in FerroHostEventRecord record,
        out float x,
        out float y,
        out float deltaX,
        out float deltaY,
        out uint modifiers,
        out ulong pointerId)
    {
        x = record.F32_0;
        y = record.F32_1;
        deltaX = record.F32_2;
        deltaY = record.F32_3;
        modifiers = record.Flags;
        pointerId = record.U64_0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackIme(
        in FerroHostEventRecord record,
        out FerroHostImeKind kind,
        out int cursorStart,
        out int cursorEnd)
    {
        kind = (FerroHostImeKind)record.Flags;
        cursorStart = record.I32_0;
        cursorEnd = record.I32_1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackUserEvent(in FerroHostEventRecord record, out ulong tag, out ulong payload)
    {
        tag = record.U64_0;
        payload = record.U64_1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackTouch(
        in FerroHostEventRecord record,
        out float x,
        out float y,
        out float pressure,
        out uint phase,
        out uint modifiers,
        out ulong pointerId)
    {
        x = record.F32_0;
        y = record.F32_1;
        pressure = record.F32_2;
        phase = record.Flags & 0xFu;
        modifiers = record.Flags >> 4;
        pointerId = record.U64_0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackPinchGesture(
        in FerroHostEventRecord record,
        out float x,
        out float y,
        out float deltaX,
        out float deltaY,
        out int kind,
        out uint modifiers)
    {
        x = record.F32_0;
        y = record.F32_1;
        deltaX = record.F32_2;
        deltaY = record.F32_3;
        kind = record.I32_0;
        modifiers = record.Flags;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool UnpackThemeIsDark(in FerroHostEventRecord record) => (record.Flags & 1u) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackInsetsChanged(
        in FerroHostEventRecord record,
        out float left,
        out float top,
        out float right,
        out float bottom,
        out bool edgeToEdge)
    {
        left = record.F32_0;
        top = record.F32_1;
        right = record.F32_2;
        bottom = record.F32_3;
        edgeToEdge = (record.Flags & 1u) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackInputPaneChanged(
        in FerroHostEventRecord record,
        out bool isOpen,
        out float x,
        out float y,
        out float width,
        out float height)
    {
        isOpen = (record.Flags & 1u) != 0;
        x = record.F32_0;
        y = record.F32_1;
        width = record.F32_2;
        height = record.F32_3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackBackRequested(
        in FerroHostEventRecord record,
        out uint phase,
        out float progress,
        out float x,
        out float y,
        out int edge)
    {
        phase = record.Flags;
        progress = record.F32_0;
        x = record.F32_1;
        y = record.F32_2;
        edge = record.I32_0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackAsyncResult(
        in FerroHostEventRecord record,
        out ulong requestId,
        out int statusCode,
        out int byteLength)
    {
        requestId = record.U64_0;
        statusCode = record.I32_0;
        byteLength = record.I32_1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UnpackDragDrop(
        in FerroHostEventRecord record,
        out uint kind,
        out uint effects,
        out float x,
        out float y,
        out uint modifiers)
    {
        kind = record.Flags & 0xFu;
        effects = record.Flags >> 4;
        x = record.F32_0;
        y = record.F32_1;
        modifiers = unchecked((uint)record.I32_0);
    }
}
