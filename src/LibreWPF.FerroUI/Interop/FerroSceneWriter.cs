using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace FerroUI.Host.Interop;

/// <summary>
/// Zero-allocation pooled binary command ring writer for the FerroUI Host <c>'FHS1'</c> protocol.
/// Encodes an entire frame's retained scene mutations and 2D draw commands into a contiguous
/// pooled <see cref="byte"/> buffer and submits it in a single native call via <see cref="Flush(FerroCompositor, FerroRenderTarget)"/>.
/// </summary>
public sealed class FerroSceneWriter : IDisposable
{
    private const int HeaderSize = 16;
    private const int DefaultInitialCapacity = 16 * 1024;
    private const int MaxCompactCommandBytes = 65535 * 4;

    private byte[] _buffer;
    private int _position;
    private uint _opCount;
    private bool _disposed;

    public FerroSceneWriter(int initialCapacity = DefaultInitialCapacity)
    {
        int cap = Math.Max(initialCapacity, HeaderSize * 4);
        _buffer = ArrayPool<byte>.Shared.Rent(cap);
        _position = HeaderSize;
        _opCount = 0;
    }

    /// <summary>Number of commands encoded since the last <see cref="Reset"/> or <see cref="Flush(FerroCompositor, FerroRenderTarget)"/>.</summary>
    public uint CommandCount => _opCount;

    /// <summary>Total encoded bytes including the 16-byte <c>'FHS1'</c> header.</summary>
    public int WrittenBytes => _position;

    /// <summary>Resets the write cursor to the start of the buffer without releasing pooled memory.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _position = HeaderSize;
        _opCount = 0;
    }

    /// <summary>
    /// Stamps the 16-byte <c>'FHS1'</c> header and returns a read-only view of the complete encoded ring buffer.
    /// The returned span remains valid until the next write, <see cref="Reset"/>, or <see cref="Dispose"/>.
    /// </summary>
    public ReadOnlySpan<byte> GetWrittenSpan()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        StampHeader();
        return _buffer.AsSpan(0, _position);
    }

    /// <summary>
    /// Submits all encoded commands to <paramref name="target"/> in a single native call, then resets the writer.
    /// </summary>
    public unsafe void Flush(FerroCompositor compositor, FerroRenderTarget target)
    {
        ArgumentNullException.ThrowIfNull(compositor);
        ArgumentNullException.ThrowIfNull(target);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_opCount == 0)
        {
            return;
        }

        FerroHostApi* api = compositor.Api;
        FerroHostStatus status = Flush(api, compositor.Handle, target.Handle);
        FerroHostLibraryLoader.ThrowIfFailed(status, api, "compositor_submit_ring");
    }

    /// <summary>
    /// Low-level zero-overhead submission directly through a <see cref="FerroHostApi"/> pointer, then resets the writer.
    /// </summary>
    public unsafe FerroHostStatus Flush(FerroHostApi* api, ulong compositorHandle, ulong targetHandle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (api == null)
        {
            return FerroHostStatus.InvalidArg;
        }

        if (_opCount == 0)
        {
            return FerroHostStatus.Ok;
        }

        StampHeader();
        int totalBytes = _position;
        FerroHostStatus status;
        fixed (byte* ptr = _buffer)
        {
            status = (FerroHostStatus)api->CompositorSubmitRing(
                compositorHandle,
                targetHandle,
                ptr,
                (uint)totalBytes);
        }

        if (status == FerroHostStatus.Ok)
        {
            _position = HeaderSize;
            _opCount = 0;
        }
        return status;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        byte[] buf = _buffer;
        _buffer = Array.Empty<byte>();
        if (buf.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    // ========================================================================
    // Retained Compositor Scene Ops (0x01..0x13)
    // ========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CreateVisual(uint visualId, FerroHostVisualKind kind = FerroHostVisualKind.DrawList)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualCreate, 8);
        WriteU32(p, visualId);
        WriteU32(p + 4, (uint)kind);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DestroyVisual(uint visualId)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualDestroy, 4);
        WriteU32(p, visualId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetRoot(uint visualId)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.TargetSetRoot, 4);
        WriteU32(p, visualId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearChildren(uint parentId)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualClearChildren, 4);
        WriteU32(p, parentId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddChild(uint parentId, uint childId, int zIndex = 0)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualAddChild, 12);
        WriteU32(p, parentId);
        WriteU32(p + 4, childId);
        WriteI32(p + 8, zIndex);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RemoveChild(uint parentId, uint childId)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualRemoveChild, 8);
        WriteU32(p, parentId);
        WriteU32(p + 4, childId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetBounds(uint visualId, float x, float y, float width, float height)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualSetBounds, 20);
        WriteU32(p, visualId);
        WriteF32(p + 4, x);
        WriteF32(p + 8, y);
        WriteF32(p + 12, width);
        WriteF32(p + 16, height);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetTransform(uint visualId, float m11, float m12, float m21, float m22, float m31, float m32)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualSetTransform, 28);
        WriteU32(p, visualId);
        WriteF32(p + 4, m11);
        WriteF32(p + 8, m12);
        WriteF32(p + 12, m21);
        WriteF32(p + 16, m22);
        WriteF32(p + 20, m31);
        WriteF32(p + 24, m32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetOpacity(uint visualId, float opacity)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualSetOpacity, 8);
        WriteU32(p, visualId);
        WriteF32(p + 4, opacity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetVisible(uint visualId, bool visible)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualSetVisible, 8);
        WriteU32(p, visualId);
        WriteU32(p + 4, visible ? 1u : 0u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetClipRect(uint visualId, float x, float y, float width, float height, float rx = 0f, float ry = 0f)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualSetClipRect, 32);
        WriteU32(p, visualId);
        WriteU32(p + 4, 1u);
        WriteF32(p + 8, x);
        WriteF32(p + 12, y);
        WriteF32(p + 16, width);
        WriteF32(p + 20, height);
        WriteF32(p + 24, rx);
        WriteF32(p + 28, ry);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearClipRect(uint visualId)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualSetClipRect, 32);
        WriteU32(p, visualId);
        WriteU32(p + 4, 0u);
        WriteF32(p + 8, 0f);
        WriteF32(p + 12, 0f);
        WriteF32(p + 16, 0f);
        WriteF32(p + 20, 0f);
        WriteF32(p + 24, 0f);
        WriteF32(p + 28, 0f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetSolidColor(uint visualId, uint rgba8)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualSetSolidColor, 8);
        WriteU32(p, visualId);
        WriteU32(p + 4, rgba8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void BeginDrawList(uint visualId)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualBeginDrawList, 4);
        WriteU32(p, visualId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EndDrawList()
    {
        _ = BeginFixedCommand(FerroHostSceneOp.VisualEndDrawList, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetTag(uint visualId, ulong userTag)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualSetTag, 12);
        WriteU32(p, visualId);
        WriteU64(p + 4, userTag);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetHitTestVisible(uint visualId, bool hitTestVisible)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualSetHitTestVisible, 8);
        WriteU32(p, visualId);
        WriteU32(p + 4, hitTestVisible ? 1u : 0u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetBlurEffect(uint visualId, float radius)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualSetBlurEffect, 8);
        WriteU32(p, visualId);
        WriteF32(p + 4, radius);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetDropShadow(uint visualId, float dx, float dy, float blur, uint rgba8)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualSetDropShadow, 20);
        WriteU32(p, visualId);
        WriteF32(p + 4, dx);
        WriteF32(p + 8, dy);
        WriteF32(p + 12, blur);
        WriteU32(p + 16, rgba8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetClearColor(uint rgba8)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.TargetSetClearColor, 4);
        WriteU32(p, rgba8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetClipGeometry(uint visualId, ulong geometryHandle)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.VisualSetClipGeometry, 12);
        WriteU32(p, visualId);
        WriteU64(p + 4, geometryHandle);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetClipGeometry(uint visualId, FerroGeometry? geometry)
        => SetClipGeometry(visualId, geometry?.Handle ?? FerroHostConstants.HandleNull);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearClipGeometry(uint visualId)
        => SetClipGeometry(visualId, FerroHostConstants.HandleNull);

    // ========================================================================
    // Immediate / Draw-List 2D Ops (0x30..0x45)
    // ========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawClear(uint rgba8)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.DrawClear, 4);
        WriteU32(p, rgba8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawRect(
        float x,
        float y,
        float width,
        float height,
        float rx = 0f,
        float ry = 0f,
        uint fillRgba8 = 0u,
        uint strokeRgba8 = 0u,
        float strokeWidth = 0f)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.DrawRect, 36);
        WriteF32(p, x);
        WriteF32(p + 4, y);
        WriteF32(p + 8, width);
        WriteF32(p + 12, height);
        WriteF32(p + 16, rx);
        WriteF32(p + 20, ry);
        WriteU32(p + 24, fillRgba8);
        WriteU32(p + 28, strokeRgba8);
        WriteF32(p + 32, strokeWidth);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawEllipse(
        float cx,
        float cy,
        float rx,
        float ry,
        uint fillRgba8 = 0u,
        uint strokeRgba8 = 0u,
        float strokeWidth = 0f)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.DrawEllipse, 28);
        WriteF32(p, cx);
        WriteF32(p + 4, cy);
        WriteF32(p + 8, rx);
        WriteF32(p + 12, ry);
        WriteU32(p + 16, fillRgba8);
        WriteU32(p + 20, strokeRgba8);
        WriteF32(p + 24, strokeWidth);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawLine(
        float x1,
        float y1,
        float x2,
        float y2,
        uint strokeRgba8,
        float strokeWidth,
        FerroHostLineCap cap = FerroHostLineCap.Flat)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.DrawLine, 28);
        WriteF32(p, x1);
        WriteF32(p + 4, y1);
        WriteF32(p + 8, x2);
        WriteF32(p + 12, y2);
        WriteU32(p + 16, strokeRgba8);
        WriteF32(p + 20, strokeWidth);
        WriteU32(p + 24, (uint)cap);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawGeometry(ulong geometryHandle, uint fillRgba8 = 0u, uint strokeRgba8 = 0u, float strokeWidth = 0f)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.DrawGeometry, 20);
        WriteU64(p, geometryHandle);
        WriteU32(p + 8, fillRgba8);
        WriteU32(p + 12, strokeRgba8);
        WriteF32(p + 16, strokeWidth);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawGeometry(FerroGeometry geometry, uint fillRgba8 = 0u, uint strokeRgba8 = 0u, float strokeWidth = 0f)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        DrawGeometry(geometry.Handle, fillRgba8, strokeRgba8, strokeWidth);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawBitmap(
        ulong bitmapHandle,
        float srcX,
        float srcY,
        float srcWidth,
        float srcHeight,
        float dstX,
        float dstY,
        float dstWidth,
        float dstHeight,
        float opacity = 1f)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.DrawBitmap, 44);
        WriteU64(p, bitmapHandle);
        WriteF32(p + 8, srcX);
        WriteF32(p + 12, srcY);
        WriteF32(p + 16, srcWidth);
        WriteF32(p + 20, srcHeight);
        WriteF32(p + 24, dstX);
        WriteF32(p + 28, dstY);
        WriteF32(p + 32, dstWidth);
        WriteF32(p + 36, dstHeight);
        WriteF32(p + 40, opacity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawBitmap(
        FerroBitmap bitmap,
        float srcX,
        float srcY,
        float srcWidth,
        float srcHeight,
        float dstX,
        float dstY,
        float dstWidth,
        float dstHeight,
        float opacity = 1f)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        DrawBitmap(bitmap.Handle, srcX, srcY, srcWidth, srcHeight, dstX, dstY, dstWidth, dstHeight, opacity);
    }

    /// <summary>
    /// Encodes UTF-16 <paramref name="text"/> and optional <paramref name="family"/> directly as UTF-8
    /// into the command ring with zero heap allocations.
    /// </summary>
    public void DrawText(
        float x,
        float y,
        ReadOnlySpan<char> text,
        float fontSize,
        uint rgba8,
        float maxWidth = 0f,
        ReadOnlySpan<char> family = default,
        uint weight = 400u,
        uint slant = 0u)
    {
        int familyBytes = family.IsEmpty ? 0 : Encoding.UTF8.GetByteCount(family);
        int textBytes = text.IsEmpty ? 0 : Encoding.UTF8.GetByteCount(text);
        int payloadLen = checked(36 + familyBytes + textBytes);
        int p = BeginVariableCommand(FerroHostSceneOp.DrawTextUtf8, payloadLen, out int padBytes);

        WriteF32(p, x);
        WriteF32(p + 4, y);
        WriteF32(p + 8, maxWidth);
        WriteF32(p + 12, fontSize);
        WriteU32(p + 16, rgba8);
        WriteU32(p + 20, weight);
        WriteU32(p + 24, slant);
        WriteU32(p + 28, (uint)familyBytes);
        WriteU32(p + 32, (uint)textBytes);

        int cursor = p + 36;
        if (familyBytes > 0)
        {
            Encoding.UTF8.GetBytes(family, _buffer.AsSpan(cursor, familyBytes));
            cursor += familyBytes;
        }
        if (textBytes > 0)
        {
            Encoding.UTF8.GetBytes(text, _buffer.AsSpan(cursor, textBytes));
            cursor += textBytes;
        }
        if (padBytes > 0)
        {
            _buffer.AsSpan(cursor, padBytes).Clear();
        }
    }

    /// <summary>
    /// Copies pre-encoded UTF-8 <paramref name="textUtf8"/> and optional <paramref name="familyUtf8"/>
    /// directly into the command ring with zero allocations.
    /// </summary>
    public void DrawTextUtf8(
        float x,
        float y,
        ReadOnlySpan<byte> textUtf8,
        float fontSize,
        uint rgba8,
        float maxWidth = 0f,
        ReadOnlySpan<byte> familyUtf8 = default,
        uint weight = 400u,
        uint slant = 0u)
    {
        int payloadLen = checked(36 + familyUtf8.Length + textUtf8.Length);
        int p = BeginVariableCommand(FerroHostSceneOp.DrawTextUtf8, payloadLen, out int padBytes);

        WriteF32(p, x);
        WriteF32(p + 4, y);
        WriteF32(p + 8, maxWidth);
        WriteF32(p + 12, fontSize);
        WriteU32(p + 16, rgba8);
        WriteU32(p + 20, weight);
        WriteU32(p + 24, slant);
        WriteU32(p + 28, (uint)familyUtf8.Length);
        WriteU32(p + 32, (uint)textUtf8.Length);

        int cursor = p + 36;
        if (!familyUtf8.IsEmpty)
        {
            familyUtf8.CopyTo(_buffer.AsSpan(cursor, familyUtf8.Length));
            cursor += familyUtf8.Length;
        }
        if (!textUtf8.IsEmpty)
        {
            textUtf8.CopyTo(_buffer.AsSpan(cursor, textUtf8.Length));
            cursor += textUtf8.Length;
        }
        if (padBytes > 0)
        {
            _buffer.AsSpan(cursor, padBytes).Clear();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawGlyphRun(ulong glyphRunHandle, float x, float y, uint rgba8)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.DrawGlyphRun, 20);
        WriteU64(p, glyphRunHandle);
        WriteF32(p + 8, x);
        WriteF32(p + 12, y);
        WriteU32(p + 16, rgba8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DrawGlyphRun(FerroGlyphRun glyphRun, float x, float y, uint rgba8)
    {
        ArgumentNullException.ThrowIfNull(glyphRun);
        DrawGlyphRun(glyphRun.Handle, x, y, rgba8);
    }

    public void DrawLinearGradientRect(
        float x,
        float y,
        float width,
        float height,
        float rx,
        float ry,
        float x0,
        float y0,
        float x1,
        float y1,
        ReadOnlySpan<FerroHostGradientStop> stops)
    {
        int payloadLen = checked(44 + stops.Length * 8);
        int p = BeginVariableCommand(FerroHostSceneOp.DrawLinearGradientRect, payloadLen, out _);

        WriteF32(p, x);
        WriteF32(p + 4, y);
        WriteF32(p + 8, width);
        WriteF32(p + 12, height);
        WriteF32(p + 16, rx);
        WriteF32(p + 20, ry);
        WriteF32(p + 24, x0);
        WriteF32(p + 28, y0);
        WriteF32(p + 32, x1);
        WriteF32(p + 36, y1);
        WriteU32(p + 40, (uint)stops.Length);

        int cursor = p + 44;
        for (int i = 0; i < stops.Length; i++)
        {
            WriteF32(cursor, stops[i].Offset);
            WriteU32(cursor + 4, stops[i].Rgba8);
            cursor += 8;
        }
    }

    /// <summary>
    /// Zero-copy fast path submitting a contiguous batch of 120-byte <see cref="FerroHostUiQuad"/> primitives.
    /// Automatically uses extended 32-bit length encoding when batch size exceeds 256 KiB.
    /// </summary>
    public void DrawUiQuads(ReadOnlySpan<FerroHostUiQuad> quads)
    {
        if (quads.IsEmpty)
        {
            return;
        }

        int rawBytes = checked(quads.Length * Unsafe.SizeOf<FerroHostUiQuad>());
        int payloadLen = checked(4 + rawBytes);
        int p = BeginVariableCommand(FerroHostSceneOp.DrawUiQuads, payloadLen, out _);
        WriteU32(p, (uint)quads.Length);

        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(quads).CopyTo(_buffer.AsSpan(p + 4, rawBytes));
        }
        else
        {
            int cursor = p + 4;
            for (int i = 0; i < quads.Length; i++)
            {
                ref readonly FerroHostUiQuad q = ref quads[i];
                WriteF32(cursor + 0, q.BoundsX);
                WriteF32(cursor + 4, q.BoundsY);
                WriteF32(cursor + 8, q.BoundsWidth);
                WriteF32(cursor + 12, q.BoundsHeight);
                WriteF32(cursor + 16, q.RadiusTopLeft);
                WriteF32(cursor + 20, q.RadiusTopRight);
                WriteF32(cursor + 24, q.RadiusBottomRight);
                WriteF32(cursor + 28, q.RadiusBottomLeft);
                WriteF32(cursor + 32, q.FillR);
                WriteF32(cursor + 36, q.FillG);
                WriteF32(cursor + 40, q.FillB);
                WriteF32(cursor + 44, q.FillA);
                WriteF32(cursor + 48, q.BorderR);
                WriteF32(cursor + 52, q.BorderG);
                WriteF32(cursor + 56, q.BorderB);
                WriteF32(cursor + 60, q.BorderA);
                WriteF32(cursor + 64, q.ClipX);
                WriteF32(cursor + 68, q.ClipY);
                WriteF32(cursor + 72, q.ClipWidth);
                WriteF32(cursor + 76, q.ClipHeight);
                WriteF32(cursor + 80, q.M11);
                WriteF32(cursor + 84, q.M12);
                WriteF32(cursor + 88, q.M21);
                WriteF32(cursor + 92, q.M22);
                WriteF32(cursor + 96, q.M31);
                WriteF32(cursor + 100, q.M32);
                WriteF32(cursor + 104, q.BorderWidth);
                WriteF32(cursor + 108, q.Opacity);
                WriteU32(cursor + 112, q.DrawOrder);
                WriteU32(cursor + 116, (uint)q.Flags);
                cursor += 120;
            }
        }
    }

    public void DrawRadialGradientRect(
        float x,
        float y,
        float width,
        float height,
        float rx,
        float ry,
        float centerX,
        float centerY,
        float originX,
        float originY,
        float radiusX,
        float radiusY,
        ReadOnlySpan<FerroHostGradientStop> stops,
        FerroHostGradientSpread spread = FerroHostGradientSpread.Pad)
    {
        int payloadLen = checked(56 + stops.Length * 8);
        int p = BeginVariableCommand(FerroHostSceneOp.DrawRadialGradientRect, payloadLen, out _);

        WriteF32(p, x);
        WriteF32(p + 4, y);
        WriteF32(p + 8, width);
        WriteF32(p + 12, height);
        WriteF32(p + 16, rx);
        WriteF32(p + 20, ry);
        WriteF32(p + 24, centerX);
        WriteF32(p + 28, centerY);
        WriteF32(p + 32, originX);
        WriteF32(p + 36, originY);
        WriteF32(p + 40, radiusX);
        WriteF32(p + 44, radiusY);
        WriteU32(p + 48, (uint)spread);
        WriteU32(p + 52, (uint)stops.Length);

        int cursor = p + 56;
        for (int i = 0; i < stops.Length; i++)
        {
            WriteF32(cursor, stops[i].Offset);
            WriteU32(cursor + 4, stops[i].Rgba8);
            cursor += 8;
        }
    }

    public void DrawLinearGradientGeometry(
        ulong geometryHandle,
        float x0,
        float y0,
        float x1,
        float y1,
        ReadOnlySpan<FerroHostGradientStop> stops,
        FerroHostGradientSpread spread = FerroHostGradientSpread.Pad)
    {
        int payloadLen = checked(44 + stops.Length * 8);
        int p = BeginVariableCommand(FerroHostSceneOp.DrawGradientGeometry, payloadLen, out _);

        WriteU64(p, geometryHandle);
        WriteU32(p + 8, 0u); // linear
        WriteU32(p + 12, (uint)spread);
        WriteF32(p + 16, x0);
        WriteF32(p + 20, y0);
        WriteF32(p + 24, x1);
        WriteF32(p + 28, y1);
        WriteF32(p + 32, 0f);
        WriteF32(p + 36, 0f);
        WriteU32(p + 40, (uint)stops.Length);

        int cursor = p + 44;
        for (int i = 0; i < stops.Length; i++)
        {
            WriteF32(cursor, stops[i].Offset);
            WriteU32(cursor + 4, stops[i].Rgba8);
            cursor += 8;
        }
    }

    public void DrawRadialGradientGeometry(
        ulong geometryHandle,
        float centerX,
        float centerY,
        float originX,
        float originY,
        float radiusX,
        float radiusY,
        ReadOnlySpan<FerroHostGradientStop> stops,
        FerroHostGradientSpread spread = FerroHostGradientSpread.Pad)
    {
        int payloadLen = checked(44 + stops.Length * 8);
        int p = BeginVariableCommand(FerroHostSceneOp.DrawGradientGeometry, payloadLen, out _);

        WriteU64(p, geometryHandle);
        WriteU32(p + 8, 1u); // radial
        WriteU32(p + 12, (uint)spread);
        WriteF32(p + 16, centerX);
        WriteF32(p + 20, centerY);
        WriteF32(p + 24, originX);
        WriteF32(p + 28, originY);
        WriteF32(p + 32, radiusX);
        WriteF32(p + 36, radiusY);
        WriteU32(p + 40, (uint)stops.Length);

        int cursor = p + 44;
        for (int i = 0; i < stops.Length; i++)
        {
            WriteF32(cursor, stops[i].Offset);
            WriteU32(cursor + 4, stops[i].Rgba8);
            cursor += 8;
        }
    }

    public void DrawStrokeGeometryExt(
        ulong geometryHandle,
        uint strokeRgba8,
        float strokeWidth,
        FerroHostLineCap cap = FerroHostLineCap.Flat,
        FerroHostLineJoin join = FerroHostLineJoin.Miter,
        float miterLimit = 10f,
        float dashOffset = 0f,
        ReadOnlySpan<float> dashes = default)
    {
        int payloadLen = checked(36 + dashes.Length * 4);
        int p = BeginVariableCommand(FerroHostSceneOp.DrawStrokeGeometryExt, payloadLen, out _);

        WriteU64(p, geometryHandle);
        WriteU32(p + 8, strokeRgba8);
        WriteF32(p + 12, strokeWidth);
        WriteU32(p + 16, (uint)cap);
        WriteU32(p + 20, (uint)join);
        WriteF32(p + 24, miterLimit);
        WriteF32(p + 28, dashOffset);
        WriteU32(p + 32, (uint)dashes.Length);

        int cursor = p + 36;
        for (int i = 0; i < dashes.Length; i++)
        {
            WriteF32(cursor, dashes[i]);
            cursor += 4;
        }
    }

    public void DrawRoundedRectExt(
        float x,
        float y,
        float width,
        float height,
        float topLeftRadius,
        float topRightRadius,
        float bottomRightRadius,
        float bottomLeftRadius,
        uint fillRgba8 = 0u,
        uint strokeRgba8 = 0u,
        float strokeWidth = 0f,
        FerroHostLineCap cap = FerroHostLineCap.Flat,
        FerroHostLineJoin join = FerroHostLineJoin.Miter,
        float miterLimit = 10f,
        float dashOffset = 0f,
        ReadOnlySpan<float> dashes = default)
    {
        int payloadLen = checked(64 + dashes.Length * 4);
        int p = BeginVariableCommand(FerroHostSceneOp.DrawRoundedRectExt, payloadLen, out _);

        WriteF32(p, x);
        WriteF32(p + 4, y);
        WriteF32(p + 8, width);
        WriteF32(p + 12, height);
        WriteF32(p + 16, topLeftRadius);
        WriteF32(p + 20, topRightRadius);
        WriteF32(p + 24, bottomRightRadius);
        WriteF32(p + 28, bottomLeftRadius);
        WriteU32(p + 32, fillRgba8);
        WriteU32(p + 36, strokeRgba8);
        WriteF32(p + 40, strokeWidth);
        WriteU32(p + 44, (uint)cap);
        WriteU32(p + 48, (uint)join);
        WriteF32(p + 52, miterLimit);
        WriteF32(p + 56, dashOffset);
        WriteU32(p + 60, (uint)dashes.Length);

        int cursor = p + 64;
        for (int i = 0; i < dashes.Length; i++)
        {
            WriteF32(cursor, dashes[i]);
            cursor += 4;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushClipRect(float x, float y, float width, float height, float rx = 0f, float ry = 0f)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.PushClipRect, 24);
        WriteF32(p, x);
        WriteF32(p + 4, y);
        WriteF32(p + 8, width);
        WriteF32(p + 12, height);
        WriteF32(p + 16, rx);
        WriteF32(p + 20, ry);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushClipGeometry(ulong geometryHandle)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.PushClipGeometry, 8);
        WriteU64(p, geometryHandle);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushClipGeometry(FerroGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        PushClipGeometry(geometry.Handle);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushTransform(float m11, float m12, float m21, float m22, float m31, float m32)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.PushTransform, 24);
        WriteF32(p, m11);
        WriteF32(p + 4, m12);
        WriteF32(p + 8, m21);
        WriteF32(p + 12, m22);
        WriteF32(p + 16, m31);
        WriteF32(p + 20, m32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushOpacity(float opacity)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.PushOpacity, 4);
        WriteF32(p, opacity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushBlendMode(FerroHostBlendMode blendMode)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.PushBlendMode, 4);
        WriteU32(p, (uint)blendMode);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Pop(uint count = 1u)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.Pop, 4);
        WriteU32(p, count);
    }

    public void PushOpacityMaskGradient(
        float boundsX,
        float boundsY,
        float boundsWidth,
        float boundsHeight,
        float x0,
        float y0,
        float x1,
        float y1,
        ReadOnlySpan<FerroHostGradientStop> stops,
        FerroHostGradientSpread spread = FerroHostGradientSpread.Pad)
    {
        int payloadLen = checked(40 + stops.Length * 8);
        int p = BeginVariableCommand(FerroHostSceneOp.PushOpacityMaskGradient, payloadLen, out _);

        WriteF32(p, boundsX);
        WriteF32(p + 4, boundsY);
        WriteF32(p + 8, boundsWidth);
        WriteF32(p + 12, boundsHeight);
        WriteF32(p + 16, x0);
        WriteF32(p + 20, y0);
        WriteF32(p + 24, x1);
        WriteF32(p + 28, y1);
        WriteU32(p + 32, (uint)spread);
        WriteU32(p + 36, (uint)stops.Length);

        int cursor = p + 40;
        for (int i = 0; i < stops.Length; i++)
        {
            WriteF32(cursor, stops[i].Offset);
            WriteU32(cursor + 4, stops[i].Rgba8);
            cursor += 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushOpacityMaskBitmap(
        ulong bitmapHandle,
        float boundsX,
        float boundsY,
        float boundsWidth,
        float boundsHeight,
        float opacity = 1f)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.PushOpacityMaskBitmap, 28);
        WriteU64(p, bitmapHandle);
        WriteF32(p + 8, boundsX);
        WriteF32(p + 12, boundsY);
        WriteF32(p + 16, boundsWidth);
        WriteF32(p + 20, boundsHeight);
        WriteF32(p + 24, opacity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushOpacityMaskBitmap(
        FerroBitmap bitmap,
        float boundsX,
        float boundsY,
        float boundsWidth,
        float boundsHeight,
        float opacity = 1f)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        PushOpacityMaskBitmap(bitmap.Handle, boundsX, boundsY, boundsWidth, boundsHeight, opacity);
    }

    // ========================================================================
    // Frame Commit Op (0x70)
    // ========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CommitAndRender(double timestampSec)
    {
        int p = BeginFixedCommand(FerroHostSceneOp.CommitAndRender, 8);
        WriteF64(p, timestampSec);
    }

    // ========================================================================
    // Internal Ring Framing & Little-Endian Writers
    // ========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int BeginFixedCommand(FerroHostSceneOp op, int payloadBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int totalBytes = 4 + payloadBytes;
        EnsureCapacity(totalBytes);
        int start = _position;
        uint sizeWords = (uint)(totalBytes >> 2);
        WriteU32(start, (uint)op | (sizeWords << 16));
        _position = start + totalBytes;
        _opCount++;
        return start + 4;
    }

    private int BeginVariableCommand(FerroHostSceneOp op, int payloadBytes, out int padBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int paddedPayload = (payloadBytes + 3) & ~3;
        padBytes = paddedPayload - payloadBytes;

        int compactTotal = checked(4 + paddedPayload);
        if (compactTotal <= MaxCompactCommandBytes)
        {
            EnsureCapacity(compactTotal);
            int start = _position;
            uint sizeWords = (uint)(compactTotal >> 2);
            WriteU32(start, (uint)op | (sizeWords << 16));
            _position = start + compactTotal;
            _opCount++;
            return start + 4;
        }

        int extTotal = checked(8 + paddedPayload);
        EnsureCapacity(extTotal);
        int extStart = _position;
        WriteU32(extStart, (uint)op); // size_words = 0 -> extended 32-bit length follows
        WriteU32(extStart + 4, (uint)extTotal);
        _position = extStart + extTotal;
        _opCount++;
        return extStart + 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void StampHeader()
    {
        WriteU32(0, FerroHostConstants.SceneRingMagic);
        WriteU32(4, FerroHostConstants.SceneRingVersion);
        WriteU32(8, _opCount);
        WriteU32(12, (uint)_position);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureCapacity(int additionalBytes)
    {
        int required = checked(_position + additionalBytes);
        if (required > _buffer.Length)
        {
            Grow(required);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int required)
    {
        long newSize = _buffer.Length;
        while (newSize < required)
        {
            newSize *= 2;
        }

        int capped = (int)Math.Min(newSize, Array.MaxLength);
        if (capped < required)
        {
            throw new OutOfMemoryException($"Requested scene ring size {required} exceeds Array.MaxLength.");
        }

        byte[] next = ArrayPool<byte>.Shared.Rent(capped);
        Buffer.BlockCopy(_buffer, 0, next, 0, _position);
        byte[] old = _buffer;
        _buffer = next;
        ArrayPool<byte>.Shared.Return(old);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteU32(int offset, uint value)
        => BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(offset, 4), value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteI32(int offset, int value)
        => BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(offset, 4), value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteU64(int offset, ulong value)
        => BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(offset, 8), value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteF32(int offset, float value)
        => BinaryPrimitives.WriteSingleLittleEndian(_buffer.AsSpan(offset, 4), value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteF64(int offset, double value)
        => BinaryPrimitives.WriteDoubleLittleEndian(_buffer.AsSpan(offset, 8), value);
}
