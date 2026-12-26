using System.Buffers;
using System.Runtime.CompilerServices;
using FerroUI.Host.Interop;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;

namespace LibreWPF.FerroUI;

/// <summary>
/// Manages native FerroUI renderer resources (bitmaps, vector paths, shaped glyph runs)
/// and converts <c>ProGPU.Wpf.Interop</c> descriptors into native handles with caching.
/// </summary>
public sealed class FerroWpfResourceCache : ILibreWpfResourceResolver, IDisposable
{
    private readonly FerroRenderer? _renderer;
    private readonly Dictionary<object, CachedBitmap> _bitmaps = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, FerroGeometry> _geometries = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, FerroGlyphRun> _glyphRuns = new(ReferenceEqualityComparer.Instance);
    private bool _disposed;

    public FerroWpfResourceCache(FerroRenderer? renderer)
    {
        _renderer = renderer;
    }

    public FerroRenderer? Renderer => _renderer;

    public bool TryResolveBitmap(object imageSource, out ulong bitmapHandle, out uint width, out uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bitmapHandle = 0UL;
        width = 0u;
        height = 0u;

        if (imageSource is null)
        {
            return false;
        }

        if (imageSource is FerroBitmap directBitmap && !directBitmap.IsDisposed)
        {
            bitmapHandle = directBitmap.Handle;
            directBitmap.GetSize(out width, out height);
            return true;
        }

        if (imageSource is IPortableNativeImageSource nativeImg &&
            nativeImg.TryGetPortableNativeImage(out object? raw) &&
            raw is FerroBitmap nativeFerro && !nativeFerro.IsDisposed)
        {
            bitmapHandle = nativeFerro.Handle;
            width = (uint)Math.Max(0, nativeImg.PixelWidth);
            height = (uint)Math.Max(0, nativeImg.PixelHeight);
            if (width == 0 || height == 0)
            {
                nativeFerro.GetSize(out width, out height);
            }
            return true;
        }

        if (_renderer is null || _renderer.IsDisposed)
        {
            return false;
        }

        if (_bitmaps.TryGetValue(imageSource, out CachedBitmap cached) && !cached.Bitmap.IsDisposed)
        {
            bitmapHandle = cached.Bitmap.Handle;
            width = cached.Width;
            height = cached.Height;
            return true;
        }

        if (imageSource is IPortableBitmapSourcePixelsSource pixelsSource &&
            pixelsSource.TryGetPortableBitmapSourcePixels(out PortableBitmapSourcePixels pixels) &&
            pixels.Width > 0 && pixels.Height > 0 && pixels.Pixels.Length > 0)
        {
            FerroBitmap created = UploadPortablePixels(_renderer, pixels);
            uint w = (uint)pixels.Width;
            uint h = (uint)pixels.Height;
            _bitmaps[imageSource] = new CachedBitmap(created, w, h);
            bitmapHandle = created.Handle;
            width = w;
            height = h;
            return true;
        }

        if (imageSource is byte[] encodedBytes && encodedBytes.Length > 0)
        {
            FerroBitmap decoded = _renderer.DecodeBitmap(encodedBytes);
            decoded.GetSize(out width, out height);
            _bitmaps[imageSource] = new CachedBitmap(decoded, width, height);
            bitmapHandle = decoded.Handle;
            return true;
        }

        return false;
    }

    public bool TryResolveGeometry(PortableGeometryPath geometryPath, out ulong geometryHandle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        geometryHandle = 0UL;

        if (_renderer is null || _renderer.IsDisposed || geometryPath is null)
        {
            return false;
        }

        if (_geometries.TryGetValue(geometryPath, out FerroGeometry? cached) && !cached.IsDisposed)
        {
            geometryHandle = cached.Handle;
            return true;
        }

        FerroGeometry? created = BuildNativeGeometry(_renderer, geometryPath);
        if (created is null)
        {
            return false;
        }

        _geometries[geometryPath] = created;
        geometryHandle = created.Handle;
        return true;
    }

    public bool TryResolveGlyphRun(PortableGlyphRun glyphRun, out ulong glyphRunHandle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        glyphRunHandle = 0UL;

        if (glyphRun is null)
        {
            return false;
        }

        if (glyphRun.NativeFont is FerroGlyphRun existingRun && !existingRun.IsDisposed)
        {
            glyphRunHandle = existingRun.Handle;
            return true;
        }

        if (_renderer is null || _renderer.IsDisposed)
        {
            return false;
        }

        if (_glyphRuns.TryGetValue(glyphRun, out FerroGlyphRun? cached) && !cached.IsDisposed)
        {
            glyphRunHandle = cached.Handle;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Uploads a <see cref="PortableBitmapSourcePixels"/> snapshot to a native RGBA8 <see cref="FerroBitmap"/>.
    /// </summary>
    public static FerroBitmap UploadPortablePixels(FerroRenderer renderer, PortableBitmapSourcePixels pixels)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(pixels);

        uint width = (uint)Math.Max(1, pixels.Width);
        uint height = (uint)Math.Max(1, pixels.Height);
        uint dstStride = checked(width * 4u);
        int byteCount = checked((int)(dstStride * height));

        byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            Span<byte> dst = rented.AsSpan(0, byteCount);
            ConvertToRgba8(pixels, dst, (int)dstStride);
            return renderer.CreateBitmapRgba(width, height, dstStride, dst);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Converts WPF portable pixel formats (<c>Bgra32</c>, <c>Pbgra32</c>, <c>Bgr32</c>,
    /// <c>Rgb24</c>, <c>Bgr24</c>, <c>Gray8</c>) into tightly packed RGBA8.
    /// </summary>
    public static void ConvertToRgba8(PortableBitmapSourcePixels src, Span<byte> dstRgba, int dstStride)
    {
        int w = src.Width;
        int h = src.Height;
        int srcStride = src.Stride > 0 ? src.Stride : w * 4;
        ReadOnlySpan<byte> srcBytes = src.Pixels;

        for (int y = 0; y < h; y++)
        {
            int srcRow = y * srcStride;
            int dstRow = y * dstStride;

            switch (src.Format)
            {
                case PortablePixelDataFormat.Bgra32:
                case PortablePixelDataFormat.Pbgra32:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 4;
                        int di = dstRow + x * 4;
                        if (si + 3 >= srcBytes.Length) break;
                        dstRgba[di + 0] = srcBytes[si + 2]; // R
                        dstRgba[di + 1] = srcBytes[si + 1]; // G
                        dstRgba[di + 2] = srcBytes[si + 0]; // B
                        dstRgba[di + 3] = srcBytes[si + 3]; // A
                    }
                    break;

                case PortablePixelDataFormat.Bgr32:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 4;
                        int di = dstRow + x * 4;
                        if (si + 2 >= srcBytes.Length) break;
                        dstRgba[di + 0] = srcBytes[si + 2];
                        dstRgba[di + 1] = srcBytes[si + 1];
                        dstRgba[di + 2] = srcBytes[si + 0];
                        dstRgba[di + 3] = 255;
                    }
                    break;

                case PortablePixelDataFormat.Rgb24:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 3;
                        int di = dstRow + x * 4;
                        if (si + 2 >= srcBytes.Length) break;
                        dstRgba[di + 0] = srcBytes[si + 0];
                        dstRgba[di + 1] = srcBytes[si + 1];
                        dstRgba[di + 2] = srcBytes[si + 2];
                        dstRgba[di + 3] = 255;
                    }
                    break;

                case PortablePixelDataFormat.Bgr24:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 3;
                        int di = dstRow + x * 4;
                        if (si + 2 >= srcBytes.Length) break;
                        dstRgba[di + 0] = srcBytes[si + 2];
                        dstRgba[di + 1] = srcBytes[si + 1];
                        dstRgba[di + 2] = srcBytes[si + 0];
                        dstRgba[di + 3] = 255;
                    }
                    break;

                case PortablePixelDataFormat.Gray8:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x;
                        int di = dstRow + x * 4;
                        if (si >= srcBytes.Length) break;
                        byte g = srcBytes[si];
                        dstRgba[di + 0] = g;
                        dstRgba[di + 1] = g;
                        dstRgba[di + 2] = g;
                        dstRgba[di + 3] = 255;
                    }
                    break;

                default:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 4;
                        int di = dstRow + x * 4;
                        if (si + 3 >= srcBytes.Length) break;
                        dstRgba[di + 0] = srcBytes[si + 2];
                        dstRgba[di + 1] = srcBytes[si + 1];
                        dstRgba[di + 2] = srcBytes[si + 0];
                        dstRgba[di + 3] = srcBytes[si + 3];
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Translates a <see cref="PortableGeometryPath"/> (including nested boolean combinations)
    /// into a native <see cref="FerroGeometry"/> handle.
    /// </summary>
    public static FerroGeometry? BuildNativeGeometry(
        FerroRenderer renderer,
        PortableGeometryPath path,
        in PortableMatrix3x2 extraTransform = default,
        bool applyExtraTransform = false)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(path);

        if (path.Kind == PortableGeometryPathKind.Combined && path.PathA is not null && path.PathB is not null)
        {
            PortableMatrix3x2 combinedTransform = applyExtraTransform
                ? Multiply(path.Transform, extraTransform)
                : path.Transform;
            bool useTransform = !combinedTransform.IsIdentity;

            using FerroGeometry? a = BuildNativeGeometry(renderer, path.PathA, combinedTransform, useTransform);
            using FerroGeometry? b = BuildNativeGeometry(renderer, path.PathB, combinedTransform, useTransform);
            if (a is null || b is null)
            {
                return null;
            }

            FerroHostGeometryCombineMode mode = path.CombineOperation switch
            {
                1 => FerroHostGeometryCombineMode.Intersect,
                2 => FerroHostGeometryCombineMode.Xor,
                3 => FerroHostGeometryCombineMode.Exclude,
                _ => FerroHostGeometryCombineMode.Union,
            };

            return renderer.CombineGeometry(a, b, mode);
        }

        PortableMatrix3x2 transform = applyExtraTransform
            ? Multiply(path.Transform, extraTransform)
            : path.Transform;
        bool hasTransform = !transform.IsIdentity;

        var verbs = new List<FerroHostPathVerb>(path.Figures.Length * 4);
        var coords = new List<float>(path.Figures.Length * 8);

        for (int f = 0; f < path.Figures.Length; f++)
        {
            PortablePathFigure fig = path.Figures[f];
            verbs.Add(FerroHostPathVerb.MoveTo);
            AppendPoint(coords, fig.StartPoint, transform, hasTransform);

            for (int s = 0; s < fig.Segments.Length; s++)
            {
                PortablePathSegment seg = fig.Segments[s];
                switch (seg.Kind)
                {
                    case PortablePathSegmentKind.Line:
                        verbs.Add(FerroHostPathVerb.LineTo);
                        AppendPoint(coords, seg.Point1, transform, hasTransform);
                        break;

                    case PortablePathSegmentKind.QuadraticBezier:
                        verbs.Add(FerroHostPathVerb.QuadTo);
                        AppendPoint(coords, seg.Point1, transform, hasTransform);
                        AppendPoint(coords, seg.Point2, transform, hasTransform);
                        break;

                    case PortablePathSegmentKind.CubicBezier:
                        verbs.Add(FerroHostPathVerb.CubicTo);
                        AppendPoint(coords, seg.Point1, transform, hasTransform);
                        AppendPoint(coords, seg.Point2, transform, hasTransform);
                        AppendPoint(coords, seg.Point3, transform, hasTransform);
                        break;

                    case PortablePathSegmentKind.Arc:
                        verbs.Add(FerroHostPathVerb.ArcTo);
                        AppendPoint(coords, seg.Point1, transform, hasTransform);
                        coords.Add((float)seg.Size.Width);
                        coords.Add((float)seg.Size.Height);
                        coords.Add((float)seg.RotationAngle);
                        coords.Add(seg.IsLargeArc ? 1f : 0f);
                        coords.Add(seg.SweepDirection == PortableSweepDirection.Clockwise ? 1f : 0f);
                        break;
                }
            }

            if (fig.IsClosed)
            {
                verbs.Add(FerroHostPathVerb.Close);
            }
        }

        if (verbs.Count == 0)
        {
            return null;
        }

        FerroHostFillRule fillRule = path.FillRule == PortableFillRule.EvenOdd
            ? FerroHostFillRule.EvenOdd
            : FerroHostFillRule.NonZero;

        return renderer.CreatePathGeometry(
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(verbs),
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(coords),
            fillRule);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendPoint(
        List<float> coords,
        PortablePoint pt,
        in PortableMatrix3x2 transform,
        bool hasTransform)
    {
        if (hasTransform)
        {
            double x = pt.X * transform.M11 + pt.Y * transform.M21 + transform.OffsetX;
            double y = pt.X * transform.M12 + pt.Y * transform.M22 + transform.OffsetY;
            coords.Add((float)x);
            coords.Add((float)y);
        }
        else
        {
            coords.Add((float)pt.X);
            coords.Add((float)pt.Y);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static PortableMatrix3x2 Multiply(in PortableMatrix3x2 a, in PortableMatrix3x2 b) => new(
        a.M11 * b.M11 + a.M12 * b.M21,
        a.M11 * b.M12 + a.M12 * b.M22,
        a.M21 * b.M11 + a.M22 * b.M21,
        a.M21 * b.M12 + a.M22 * b.M22,
        a.OffsetX * b.M11 + a.OffsetY * b.M21 + b.OffsetX,
        a.OffsetX * b.M12 + a.OffsetY * b.M22 + b.OffsetY);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (CachedBitmap entry in _bitmaps.Values)
        {
            entry.Bitmap.Dispose();
        }
        _bitmaps.Clear();

        foreach (FerroGeometry geom in _geometries.Values)
        {
            geom.Dispose();
        }
        _geometries.Clear();

        foreach (FerroGlyphRun run in _glyphRuns.Values)
        {
            run.Dispose();
        }
        _glyphRuns.Clear();
    }

    private readonly record struct CachedBitmap(FerroBitmap Bitmap, uint Width, uint Height);
}
