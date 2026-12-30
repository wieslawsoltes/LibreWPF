using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using FerroUI.Host.Interop;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;

namespace LibreWPF.FerroUI;

/// <summary>
/// Manages native FerroUI renderer resources (bitmaps, vector paths, loaded fonts, positioned glyph runs)
/// and converts <c>ProGPU.Wpf.Interop</c> descriptors into native handles with caching and WriteableBitmap invalidation.
/// </summary>
public sealed class FerroWpfResourceCache : ILibreWpfResourceResolver, IDisposable
{
    private readonly FerroRenderer? _renderer;
    private readonly Dictionary<object, CachedBitmap> _bitmaps = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, CachedBitmap> _dynamicBitmaps = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, StampedGeometry> _geometries = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, StampedGlyphRun> _glyphRuns = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, FerroFont> _fontsByKey = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FontDataFaceKey, FerroFont> _fontsByDataFace = new();
    private readonly Dictionary<(string Uri, uint FaceIndex), FerroFont> _fontsByUri = new();
    private readonly Dictionary<FontFamilyStyleKey, FerroFont> _fontsByFamily = new();
    private readonly List<IDisposable> _pendingRetirements = new();
    private readonly List<ulong> _retiredHandlesScratch = new(32);
    private readonly List<object> _evictKeysScratch = new(256);
    private ulong _frameIndex;
    private bool _disposed;

    [ThreadStatic]
    private static List<FerroHostPathVerb>? t_verbsScratch;
    [ThreadStatic]
    private static List<float>? t_coordsScratch;

    public void OnFrameCompleted() => _frameIndex++;

    public unsafe void DrainPendingRetirements()
    {
        int count = _pendingRetirements.Count;
        if (count == 0) return;

        _retiredHandlesScratch.Clear();
        FerroHostApi* batchApi = null;
        for (int i = 0; i < count; i++)
        {
            IDisposable item = _pendingRetirements[i];
            if (item is FerroHostHandleBase nativeHandle)
            {
                ulong raw = nativeHandle.DetachForBatchRelease();
                if (raw != FerroHostConstants.HandleNull)
                {
                    if (batchApi == null)
                    {
                        batchApi = nativeHandle.Api;
                    }
                    if (nativeHandle.Api == batchApi)
                    {
                        _retiredHandlesScratch.Add(raw);
                    }
                    else
                    {
                        nativeHandle.Api->ReleaseAny(raw);
                    }
                }
            }
            else
            {
                item.Dispose();
            }
        }

        if (_retiredHandlesScratch.Count > 0 && batchApi != null)
        {
            FerroHostHandleBase.ReleaseBatch(batchApi, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_retiredHandlesScratch));
            _retiredHandlesScratch.Clear();
        }

        _pendingRetirements.Clear();
    }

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

        if (_bitmaps.TryGetValue(imageSource, out CachedBitmap? cached) && cached is not null && !cached.Bitmap.IsDisposed)
        {
            if (!cached.IsDirty)
            {
                bitmapHandle = cached.Bitmap.Handle;
                width = cached.Width;
                height = cached.Height;
                return true;
            }

            _pendingRetirements.Add(cached.Bitmap);
            cached.Subscription?.Dispose();
            _bitmaps.Remove(imageSource);
        }

        if (imageSource is IPortableBitmapSourcePixelsSource pixelsSource &&
            pixelsSource.TryGetPortableBitmapSourcePixels(out PortableBitmapSourcePixels pixels) &&
            pixels.Width > 0 && pixels.Height > 0 && pixels.Pixels.Length > 0)
        {
            FerroBitmap created = UploadPortablePixels(_renderer, pixels);
            uint w = (uint)pixels.Width;
            uint h = (uint)pixels.Height;
            var entry = new CachedBitmap(created, w, h);
            if (imageSource is IPortableInvalidationSource invSrc &&
                invSrc.TrySubscribeInvalidated((_, _) => entry.IsDirty = true, out IDisposable sub))
            {
                entry.Subscription = sub;
            }
            _bitmaps[imageSource] = entry;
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

    public bool TryUploadDynamicRgba(
        object ownerKey,
        uint width,
        uint height,
        ReadOnlySpan<byte> rgba8,
        out ulong bitmapHandle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bitmapHandle = 0UL;
        if (ownerKey is null || _renderer is null || _renderer.IsDisposed || width == 0u || height == 0u)
        {
            return false;
        }

        uint stride = checked(width * 4u);
        int required = checked((int)(stride * height));
        if (rgba8.Length < required)
        {
            return false;
        }

        if (_dynamicBitmaps.TryGetValue(ownerKey, out CachedBitmap? previous) && previous is not null)
        {
            if (!previous.Bitmap.IsDisposed)
            {
                _pendingRetirements.Add(previous.Bitmap);
            }
            _dynamicBitmaps.Remove(ownerKey);
        }

        try
        {
            FerroBitmap created = _renderer.CreateBitmapRgba(width, height, stride, rgba8[..required]);
            _dynamicBitmaps[ownerKey] = new CachedBitmap(created, width, height);
            bitmapHandle = created.Handle;
            return true;
        }
        catch (FerroHostException)
        {
            return false;
        }
    }

    public bool TryRenderVisualToRgba(
        object visual,
        uint width,
        uint height,
        Span<byte> rgba8)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (visual is null || width == 0u || height == 0u || rgba8.Length < checked((int)(width * height * 4u)))
        {
            return false;
        }

        FerroWpfBackendProvider? provider = FerroWpfPlatform.CurrentProvider;
        if (provider is null || !provider.IsAvailable)
        {
            return false;
        }

        try
        {
            using ILibreWpfCompositionTarget target = provider.CreateOffscreenCompositionTarget(width, height, 1f);
            target.DrawingSink.SetClearColor(0u);
            target.SyncVisualTree(visual);
            target.SubmitAndRender(0.0);
            return target.TryReadPixelsRgba(rgba8, out uint rw, out uint rh, out _) && rw == width && rh == height;
        }
        catch (FerroHostException)
        {
            return false;
        }
    }

    public bool TryResolveGeometry(PortableGeometryPath geometryPath, out ulong geometryHandle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        geometryHandle = 0UL;

        if (_renderer is null || _renderer.IsDisposed || geometryPath is null)
        {
            return false;
        }

        if (_geometries.TryGetValue(geometryPath, out StampedGeometry cached) && !cached.Geometry.IsDisposed)
        {
            if (cached.LastFrame != _frameIndex)
            {
                _geometries[geometryPath] = new StampedGeometry(cached.Geometry, _frameIndex);
            }
            geometryHandle = cached.Geometry.Handle;
            return true;
        }

        FerroGeometry? created = BuildNativeGeometry(_renderer, geometryPath);
        if (created is null)
        {
            return false;
        }

        if (_geometries.Count >= 8192)
        {
            EvictColdGeometries();
        }

        _geometries[geometryPath] = new StampedGeometry(created, _frameIndex);
        geometryHandle = created.Handle;
        return true;
    }

    private void EvictColdGeometries()
    {
        ulong cutoff = _frameIndex > 4 ? _frameIndex - 4 : 0;
        _evictKeysScratch.Clear();
        foreach (KeyValuePair<object, StampedGeometry> kvp in _geometries)
        {
            if (kvp.Value.LastFrame < cutoff || kvp.Value.Geometry.IsDisposed)
            {
                _evictKeysScratch.Add(kvp.Key);
            }
        }

        if (_evictKeysScratch.Count == 0)
        {
            foreach (StampedGeometry g in _geometries.Values) _pendingRetirements.Add(g.Geometry);
            _geometries.Clear();
            return;
        }

        for (int i = 0; i < _evictKeysScratch.Count; i++)
        {
            if (_geometries.Remove(_evictKeysScratch[i], out StampedGeometry evicted))
            {
                _pendingRetirements.Add(evicted.Geometry);
            }
        }
        _evictKeysScratch.Clear();
    }

    private void EvictColdGlyphRuns()
    {
        ulong cutoff = _frameIndex > 4 ? _frameIndex - 4 : 0;
        _evictKeysScratch.Clear();
        foreach (KeyValuePair<object, StampedGlyphRun> kvp in _glyphRuns)
        {
            if (kvp.Value.LastFrame < cutoff || kvp.Value.GlyphRun.IsDisposed)
            {
                _evictKeysScratch.Add(kvp.Key);
            }
        }

        if (_evictKeysScratch.Count == 0)
        {
            foreach (StampedGlyphRun r in _glyphRuns.Values) _pendingRetirements.Add(r.GlyphRun);
            _glyphRuns.Clear();
            return;
        }

        for (int i = 0; i < _evictKeysScratch.Count; i++)
        {
            if (_glyphRuns.Remove(_evictKeysScratch[i], out StampedGlyphRun evicted))
            {
                _pendingRetirements.Add(evicted.GlyphRun);
            }
        }
        _evictKeysScratch.Clear();
    }

    public bool TryResolveFontForGlyphRun(PortableGlyphRun glyphRun, out ulong fontHandle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        fontHandle = 0UL;
        if (glyphRun is null || _renderer is null || _renderer.IsDisposed)
        {
            return false;
        }

        FerroFont? font = ResolveFontForGlyphRun(
            glyphRun.NativeFont,
            glyphRun.FontUri,
            glyphRun.FontFamilyNames,
            glyphRun.IsBold,
            glyphRun.IsItalic);
        if (font is null || font.IsDisposed)
        {
            return false;
        }

        fontHandle = font.Handle;
        return fontHandle != 0UL;
    }

    public bool TryResolveFontForNativeGlyphRun(PortableNativeGlyphRun glyphRun, out ulong fontHandle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        fontHandle = 0UL;
        if (glyphRun is null || _renderer is null || _renderer.IsDisposed)
        {
            return false;
        }

        FerroFont? font = ResolveFontForGlyphRun(
            glyphRun.NativeFont,
            glyphRun.FontUri,
            glyphRun.FontFamilyNames,
            glyphRun.IsBold,
            glyphRun.IsItalic);
        if (font is null || font.IsDisposed)
        {
            return false;
        }

        fontHandle = font.Handle;
        return fontHandle != 0UL;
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

        object cacheKey = glyphRun.GlyphIndices;
        if (_glyphRuns.TryGetValue(cacheKey, out StampedGlyphRun cached) && !cached.GlyphRun.IsDisposed)
        {
            if (cached.LastFrame != _frameIndex)
            {
                _glyphRuns[cacheKey] = new StampedGlyphRun(cached.GlyphRun, _frameIndex);
            }
            glyphRunHandle = cached.GlyphRun.Handle;
            return true;
        }

        if (glyphRun.GlyphIndices is null || glyphRun.GlyphIndices.Length == 0)
        {
            return false;
        }

        FerroFont? font = ResolveFontForGlyphRun(
            glyphRun.NativeFont,
            glyphRun.FontUri,
            glyphRun.FontFamilyNames,
            glyphRun.IsBold,
            glyphRun.IsItalic);
        if (font is null)
        {
            return false;
        }

        float emSize = double.IsFinite(glyphRun.FontRenderingEmSize) && glyphRun.FontRenderingEmSize > 0
            ? (float)glyphRun.FontRenderingEmSize
            : 12f;

        int count = glyphRun.GlyphIndices.Length;
        float[]? rentedAdv = null;
        float[]? rentedOff = null;
        try
        {
            Span<float> advances = count <= 128
                ? stackalloc float[count]
                : (rentedAdv = ArrayPool<float>.Shared.Rent(count)).AsSpan(0, count);
            Span<float> offStack = stackalloc float[256];
            scoped Span<float> offsets = default;

            if (glyphRun.AdvanceWidths is { Length: > 0 } advSrc)
            {
                for (int i = 0; i < count; i++)
                {
                    advances[i] = i < advSrc.Length && double.IsFinite(advSrc[i]) ? (float)advSrc[i] : 0f;
                }
            }
            else if (glyphRun.GlyphPositions is { Length: > 0 } posSrc)
            {
                for (int i = 0; i < count; i++)
                {
                    if (i + 1 < posSrc.Length)
                    {
                        advances[i] = (float)(posSrc[i + 1].X - posSrc[i].X);
                    }
                    else
                    {
                        advances[i] = 0f;
                    }
                }
            }
            else
            {
                advances.Clear();
            }

            if (glyphRun.GlyphOffsets is { Length: > 0 } offSrc)
            {
                int offLen = count * 2;
                offsets = offLen <= 256
                    ? offStack[..offLen]
                    : (rentedOff = ArrayPool<float>.Shared.Rent(offLen)).AsSpan(0, offLen);
                for (int i = 0; i < count; i++)
                {
                    if (i < offSrc.Length)
                    {
                        offsets[i * 2] = (float)offSrc[i].X;
                        offsets[i * 2 + 1] = -(float)offSrc[i].Y;
                    }
                    else
                    {
                        offsets[i * 2] = 0f;
                        offsets[i * 2 + 1] = 0f;
                    }
                }
            }

            // Pass (0, 0) as baselineOrigin here because PortableVisualTreeWalker translates via DrawGlyphRun(handle, BaselineOrigin.X, BaselineOrigin.Y).
            FerroGlyphRun created = _renderer.CreatePositionedGlyphRun(
                font,
                emSize,
                glyphRun.GlyphIndices,
                advances,
                offsets,
                originX: 0f,
                originY: 0f);

            if (_glyphRuns.Count >= 8192)
            {
                EvictColdGlyphRuns();
            }

            _glyphRuns[cacheKey] = new StampedGlyphRun(created, _frameIndex);
            glyphRunHandle = created.Handle;
            return true;
        }
        catch (FerroHostException)
        {
            return false;
        }
        finally
        {
            if (rentedAdv is not null) ArrayPool<float>.Shared.Return(rentedAdv);
            if (rentedOff is not null) ArrayPool<float>.Shared.Return(rentedOff);
        }
    }

    public bool TryResolveNativeGlyphRun(PortableNativeGlyphRun glyphRun, out ulong glyphRunHandle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        glyphRunHandle = 0UL;

        if (glyphRun is null || _renderer is null || _renderer.IsDisposed || glyphRun.GlyphIndices.Length == 0)
        {
            return false;
        }

        object cacheKey = glyphRun.GlyphIndices;
        if (_glyphRuns.TryGetValue(cacheKey, out StampedGlyphRun cached) && !cached.GlyphRun.IsDisposed)
        {
            if (cached.LastFrame != _frameIndex)
            {
                _glyphRuns[cacheKey] = new StampedGlyphRun(cached.GlyphRun, _frameIndex);
            }
            glyphRunHandle = cached.GlyphRun.Handle;
            return true;
        }

        FerroFont? font = ResolveFontForGlyphRun(
            glyphRun.NativeFont,
            glyphRun.FontUri,
            glyphRun.FontFamilyNames,
            glyphRun.IsBold,
            glyphRun.IsItalic);
        if (font is null)
        {
            return false;
        }

        float emSize = double.IsFinite(glyphRun.FontRenderingEmSize) && glyphRun.FontRenderingEmSize > 0
            ? (float)glyphRun.FontRenderingEmSize
            : 12f;

        int count = glyphRun.GlyphIndices.Length;
        float[]? rentedAdv = null;
        float[]? rentedOff = null;
        try
        {
            Span<float> advances = count <= 128
                ? stackalloc float[count]
                : (rentedAdv = ArrayPool<float>.Shared.Rent(count)).AsSpan(0, count);
            Span<float> offStack = stackalloc float[256];
            scoped Span<float> offsets = default;
            var pos = glyphRun.GlyphPositions;
            bool hasVert = false;
            float baseX = pos.Length > 0 ? pos[0].X : 0f;
            float baseY = pos.Length > 0 ? pos[0].Y : 0f;

            for (int i = 0; i < count; i++)
            {
                if (i < pos.Length && MathF.Abs(pos[i].Y - baseY) > 0.01f) hasVert = true;
                advances[i] = i + 1 < pos.Length ? pos[i + 1].X - pos[i].X : 0f;
            }

            if (hasVert)
            {
                int offLen = count * 2;
                offsets = offLen <= 256
                    ? offStack[..offLen]
                    : (rentedOff = ArrayPool<float>.Shared.Rent(offLen)).AsSpan(0, offLen);
                for (int i = 0; i < count; i++)
                {
                    offsets[i * 2] = 0f;
                    offsets[i * 2 + 1] = i < pos.Length ? pos[i].Y - baseY : 0f;
                }
            }

            FerroGlyphRun created = _renderer.CreatePositionedGlyphRun(
                font,
                emSize,
                glyphRun.GlyphIndices,
                advances,
                offsets,
                originX: baseX,
                originY: baseY);

            if (_glyphRuns.Count >= 8192)
            {
                EvictColdGlyphRuns();
            }

            _glyphRuns[cacheKey] = new StampedGlyphRun(created, _frameIndex);
            glyphRunHandle = created.Handle;
            return true;
        }
        catch (FerroHostException)
        {
            return false;
        }
        finally
        {
            if (rentedAdv is not null) ArrayPool<float>.Shared.Return(rentedAdv);
            if (rentedOff is not null) ArrayPool<float>.Shared.Return(rentedOff);
        }
    }

    private FerroFont? ResolveFontForGlyphRun(
        object? nativeFont,
        string? fontUri,
        string[]? familyNames,
        bool isBold,
        bool isItalic)
    {
        if (_renderer is null || _renderer.IsDisposed)
        {
            return null;
        }

        if (nativeFont is FerroFont directFont && !directFont.IsDisposed)
        {
            return directFont;
        }

        if (nativeFont is PortableTextFont textFont && !textFont.Data.IsEmpty)
        {
            if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(textFont.Data, out ArraySegment<byte> seg) && seg.Array is not null)
            {
                var dataKey = new FontDataFaceKey(seg.Array, textFont.FaceIndex);
                if (_fontsByDataFace.TryGetValue(dataKey, out FerroFont? cachedFace) && !cachedFace.IsDisposed)
                {
                    return cachedFace;
                }

                try
                {
                    FerroFont loaded = _renderer.LoadFontBytes(textFont.Data.Span, textFont.FaceIndex);
                    _fontsByDataFace[dataKey] = loaded;
                    return loaded;
                }
                catch (FerroHostException)
                {
                }
            }
            else
            {
                if (_fontsByKey.TryGetValue(textFont, out FerroFont? cached) && !cached.IsDisposed)
                {
                    return cached;
                }

                try
                {
                    FerroFont loaded = _renderer.LoadFontBytes(textFont.Data.Span, textFont.FaceIndex);
                    _fontsByKey[textFont] = loaded;
                    return loaded;
                }
                catch (FerroHostException)
                {
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(fontUri))
        {
            string uriPart = fontUri;
            uint faceIndex = 0u;
            int hashIdx = uriPart.IndexOf('#');
            if (hashIdx >= 0)
            {
                string frag = uriPart[(hashIdx + 1)..];
                if (uint.TryParse(frag, out uint parsedFace)) faceIndex = parsedFace;
                uriPart = uriPart[..hashIdx];
            }

            var key = (uriPart, faceIndex);
            if (_fontsByUri.TryGetValue(key, out FerroFont? cachedUri) && !cachedUri.IsDisposed)
            {
                return cachedUri;
            }

            string? localPath = null;
            if (Uri.TryCreate(uriPart, UriKind.Absolute, out Uri? parsedUri) && parsedUri.IsFile)
            {
                localPath = parsedUri.LocalPath;
            }
            else if (File.Exists(uriPart))
            {
                localPath = uriPart;
            }

            if (localPath is not null && File.Exists(localPath))
            {
                try
                {
                    byte[] bytes = File.ReadAllBytes(localPath);
                    FerroFont loaded = _renderer.LoadFontBytes(bytes, faceIndex);
                    _fontsByUri[key] = loaded;
                    return loaded;
                }
                catch
                {
                }
            }
        }

        // System font fallback by family name + weight/slant (zero-allocation struct key).
        var styleKey = new FontFamilyStyleKey(
            familyNames is { Length: > 0 } ? familyNames[0] ?? string.Empty : string.Empty,
            isBold,
            isItalic);
        if (_fontsByFamily.TryGetValue(styleKey, out FerroFont? cachedFam) && !cachedFam.IsDisposed)
        {
            return cachedFam;
        }

        if (TryFindSystemFontBytes(familyNames, isBold, isItalic, out byte[]? sysBytes, out uint sysFace) && sysBytes is not null)
        {
            try
            {
                FerroFont loaded = _renderer.LoadFontBytes(sysBytes, sysFace);
                _fontsByFamily[styleKey] = loaded;
                return loaded;
            }
            catch
            {
            }
        }

        return null;
    }

    private readonly struct FontDataFaceKey : IEquatable<FontDataFaceKey>
    {
        public readonly byte[] Data;
        public readonly uint FaceIndex;

        public FontDataFaceKey(byte[] data, uint faceIndex)
        {
            Data = data;
            FaceIndex = faceIndex;
        }

        public bool Equals(FontDataFaceKey other) => ReferenceEquals(Data, other.Data) && FaceIndex == other.FaceIndex;
        public override bool Equals(object? obj) => obj is FontDataFaceKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Data), FaceIndex);
    }

    private readonly struct FontFamilyStyleKey : IEquatable<FontFamilyStyleKey>
    {
        public readonly string Family;
        public readonly bool IsBold;
        public readonly bool IsItalic;

        public FontFamilyStyleKey(string family, bool isBold, bool isItalic)
        {
            Family = family;
            IsBold = isBold;
            IsItalic = isItalic;
        }

        public bool Equals(FontFamilyStyleKey other) =>
            IsBold == other.IsBold && IsItalic == other.IsItalic &&
            StringComparer.OrdinalIgnoreCase.Equals(Family, other.Family);
        public override bool Equals(object? obj) => obj is FontFamilyStyleKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Family), IsBold, IsItalic);
    }

    private static bool TryFindSystemFontBytes(string[]? families, bool isBold, bool isItalic, out byte[]? bytes, out uint faceIndex)
    {
        bytes = null;
        faceIndex = 0u;

        bool wantsIconFont = false;
        bool wantsMono = false;
        bool wantsSerif = false;
        if (families is not null)
        {
            for (int i = 0; i < families.Length; i++)
            {
                string? fam = families[i];
                if (string.IsNullOrWhiteSpace(fam)) continue;
                if (fam.Contains("Fluent", StringComparison.OrdinalIgnoreCase) ||
                    fam.Contains("MDL2", StringComparison.OrdinalIgnoreCase) ||
                    fam.Contains("Symbol", StringComparison.OrdinalIgnoreCase))
                {
                    wantsIconFont = true;
                    break;
                }
                if (fam.Contains("Consolas", StringComparison.OrdinalIgnoreCase) ||
                    fam.Contains("Courier", StringComparison.OrdinalIgnoreCase) ||
                    fam.Contains("Mono", StringComparison.OrdinalIgnoreCase) ||
                    fam.Contains("Menlo", StringComparison.OrdinalIgnoreCase) ||
                    fam.Contains("Cascadia", StringComparison.OrdinalIgnoreCase))
                {
                    wantsMono = true;
                }
                else if (fam.Contains("Times", StringComparison.OrdinalIgnoreCase) ||
                         fam.Contains("Georgia", StringComparison.OrdinalIgnoreCase) ||
                         fam.Contains("Cambria", StringComparison.OrdinalIgnoreCase) ||
                         fam.Contains("Serif", StringComparison.OrdinalIgnoreCase))
                {
                    wantsSerif = true;
                }
            }
        }

        if (wantsIconFont)
        {
            string[] iconCandidates =
            [
                Path.Combine(AppContext.BaseDirectory, "LibreWPF", "Fonts", "LibreWPF.FluentSymbols.ttf"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LibreWPF", "Fonts", "LibreWPF.FluentSymbols.ttf"),
                "/LibreWPF/Fonts/LibreWPF.FluentSymbols.ttf",
            ];
            for (int i = 0; i < iconCandidates.Length; i++)
            {
                string path = iconCandidates[i];
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    try
                    {
                        bytes = File.ReadAllBytes(path);
                        return true;
                    }
                    catch
                    {
                    }
                }
            }
        }

        if (OperatingSystem.IsBrowser())
        {
            string[] fontDirs =
            [
                Path.Combine(AppContext.BaseDirectory, "LibreWPF", "Fonts"),
                "/LibreWPF/Fonts",
            ];
            string preferredName = isBold ? "Roboto-Bold.ttf" : "Roboto-Regular.ttf";
            for (int d = 0; d < fontDirs.Length; d++)
            {
                string appFontsDir = fontDirs[d];
                if (!Directory.Exists(appFontsDir))
                {
                    continue;
                }

                string preferred = Path.Combine(appFontsDir, preferredName);
                if (!wantsIconFont && File.Exists(preferred))
                {
                    try
                    {
                        bytes = File.ReadAllBytes(preferred);
                        return true;
                    }
                    catch
                    {
                    }
                }

                foreach (string f in Directory.EnumerateFiles(appFontsDir, "*.ttf"))
                {
                    if (!wantsIconFont && f.EndsWith("LibreWPF.FluentSymbols.ttf", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    try
                    {
                        bytes = File.ReadAllBytes(f);
                        return true;
                    }
                    catch
                    {
                    }
                }
            }
            return false;
        }

        string[] candidates;
        if (OperatingSystem.IsMacOS())
        {
            candidates = wantsMono
                ? [
                    "/System/Library/Fonts/Menlo.ttc",
                    isBold ? "/System/Library/Fonts/Supplemental/Courier New Bold.ttf" : "/System/Library/Fonts/Supplemental/Courier New.ttf",
                    "/System/Library/Fonts/Supplemental/Arial.ttf",
                  ]
                : wantsSerif
                    ? [
                        isBold && isItalic ? "/System/Library/Fonts/Supplemental/Georgia Bold Italic.ttf" :
                        isBold ? "/System/Library/Fonts/Supplemental/Georgia Bold.ttf" :
                        isItalic ? "/System/Library/Fonts/Supplemental/Georgia Italic.ttf" :
                        "/System/Library/Fonts/Supplemental/Georgia.ttf",
                        "/System/Library/Fonts/Supplemental/Times New Roman.ttf",
                        "/System/Library/Fonts/Supplemental/Arial.ttf",
                      ]
                    : [
                        isBold && isItalic ? "/System/Library/Fonts/Supplemental/Arial Bold Italic.ttf" :
                        isBold ? "/System/Library/Fonts/Supplemental/Arial Bold.ttf" :
                        isItalic ? "/System/Library/Fonts/Supplemental/Arial Italic.ttf" :
                        "/System/Library/Fonts/Supplemental/Arial.ttf",
                        "/System/Library/Fonts/SFNS.ttf",
                        "/System/Library/Fonts/Helvetica.ttc",
                        "/Library/Fonts/Arial.ttf",
                      ];
        }
        else if (OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst())
        {
            candidates = wantsMono
                ? [
                    "/System/Library/Fonts/Core/CourierNew.ttf",
                    "/System/Library/Fonts/Core/SFUI.ttf",
                  ]
                : [
                    "/System/Library/Fonts/Core/SFUI.ttf",
                    "/System/Library/Fonts/CoreUI/SFUI.ttf",
                    "/System/Library/Fonts/Core/HelveticaNeue.ttc",
                    "/System/Library/Fonts/Core/Helvetica.ttc",
                  ];
        }
        else if (OperatingSystem.IsAndroid())
        {
            candidates = wantsMono
                ? [
                    "/system/fonts/DroidSansMono.ttf",
                    "/system/fonts/Roboto-Regular.ttf",
                  ]
                : wantsSerif
                    ? [
                        isBold ? "/system/fonts/NotoSerif-Bold.ttf" : "/system/fonts/NotoSerif-Regular.ttf",
                        "/system/fonts/Roboto-Regular.ttf",
                      ]
                    : [
                        isBold && isItalic ? "/system/fonts/Roboto-BoldItalic.ttf" :
                        isBold ? "/system/fonts/Roboto-Bold.ttf" :
                        isItalic ? "/system/fonts/Roboto-Italic.ttf" :
                        "/system/fonts/Roboto-Regular.ttf",
                        "/system/fonts/RobotoStatic-Regular.ttf",
                        "/system/fonts/NotoSans-Regular.ttf",
                        "/system/fonts/DroidSans.ttf",
                      ];
        }
        else if (OperatingSystem.IsWindows())
        {
            candidates = wantsMono
                ? [
                    isBold ? @"C:\Windows\Fonts\consolab.ttf" : @"C:\Windows\Fonts\consola.ttf",
                    @"C:\Windows\Fonts\cour.ttf",
                  ]
                : wantsSerif
                    ? [
                        isBold ? @"C:\Windows\Fonts\georgiab.ttf" : @"C:\Windows\Fonts\georgia.ttf",
                        @"C:\Windows\Fonts\times.ttf",
                      ]
                    : [
                        isBold && isItalic ? @"C:\Windows\Fonts\segoeuiz.ttf" :
                        isBold ? @"C:\Windows\Fonts\segoeuib.ttf" :
                        isItalic ? @"C:\Windows\Fonts\segoeuii.ttf" :
                        @"C:\Windows\Fonts\segoeui.ttf",
                        isBold ? @"C:\Windows\Fonts\arialbd.ttf" : @"C:\Windows\Fonts\arial.ttf",
                      ];
        }
        else
        {
            candidates = wantsMono
                ? [
                    isBold ? "/usr/share/fonts/truetype/dejavu/DejaVuSansMono-Bold.ttf" : "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf",
                    "/usr/share/fonts/truetype/liberation/LiberationMono-Regular.ttf",
                    "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
                  ]
                : wantsSerif
                    ? [
                        isBold ? "/usr/share/fonts/truetype/dejavu/DejaVuSerif-Bold.ttf" : "/usr/share/fonts/truetype/dejavu/DejaVuSerif.ttf",
                        "/usr/share/fonts/truetype/liberation/LiberationSerif-Regular.ttf",
                      ]
                    : [
                        isBold && isItalic ? "/usr/share/fonts/truetype/dejavu/DejaVuSans-BoldOblique.ttf" :
                        isBold ? "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf" :
                        isItalic ? "/usr/share/fonts/truetype/dejavu/DejaVuSans-Oblique.ttf" :
                        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
                        "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
                        "/usr/share/fonts/TTF/DejaVuSans.ttf",
                      ];
        }

        for (int i = 0; i < candidates.Length; i++)
        {
            if (File.Exists(candidates[i]))
            {
                try
                {
                    bytes = File.ReadAllBytes(candidates[i]);
                    return true;
                }
                catch
                {
                }
            }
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
    /// Converts WPF portable pixel formats into tightly packed straight RGBA8.
    /// </summary>
    public static void ConvertToRgba8(PortableBitmapSourcePixels src, Span<byte> dstRgba, int dstStride)
    {
        int w = src.Width;
        int h = src.Height;
        int srcStride = src.Stride > 0 ? src.Stride : w * 4;
        ReadOnlySpan<byte> srcBytes = src.Pixels;
        PortablePbgra32Color[] palette = src.Palette;

        for (int y = 0; y < h; y++)
        {
            int srcRow = y * srcStride;
            int dstRow = y * dstStride;

            switch (src.Format)
            {
                case PortablePixelDataFormat.Bgra32:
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

                case PortablePixelDataFormat.Pbgra32:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 4;
                        int di = dstRow + x * 4;
                        if (si + 3 >= srcBytes.Length) break;
                        byte a = srcBytes[si + 3];
                        if (a == 0)
                        {
                            dstRgba[di] = dstRgba[di + 1] = dstRgba[di + 2] = dstRgba[di + 3] = 0;
                        }
                        else if (a == 255)
                        {
                            dstRgba[di + 0] = srcBytes[si + 2];
                            dstRgba[di + 1] = srcBytes[si + 1];
                            dstRgba[di + 2] = srcBytes[si + 0];
                            dstRgba[di + 3] = 255;
                        }
                        else
                        {
                            dstRgba[di + 0] = (byte)Math.Min(255, (srcBytes[si + 2] * 255 + (a >> 1)) / a);
                            dstRgba[di + 1] = (byte)Math.Min(255, (srcBytes[si + 1] * 255 + (a >> 1)) / a);
                            dstRgba[di + 2] = (byte)Math.Min(255, (srcBytes[si + 0] * 255 + (a >> 1)) / a);
                            dstRgba[di + 3] = a;
                        }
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

                case PortablePixelDataFormat.Bgr555:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 2;
                        int di = dstRow + x * 4;
                        if (si + 1 >= srcBytes.Length) break;
                        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(srcBytes.Slice(si, 2));
                        dstRgba[di + 0] = (byte)(((v >> 10) & 0x1F) * 255 / 31);
                        dstRgba[di + 1] = (byte)(((v >> 5) & 0x1F) * 255 / 31);
                        dstRgba[di + 2] = (byte)((v & 0x1F) * 255 / 31);
                        dstRgba[di + 3] = 255;
                    }
                    break;

                case PortablePixelDataFormat.Bgr565:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 2;
                        int di = dstRow + x * 4;
                        if (si + 1 >= srcBytes.Length) break;
                        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(srcBytes.Slice(si, 2));
                        dstRgba[di + 0] = (byte)(((v >> 11) & 0x1F) * 255 / 31);
                        dstRgba[di + 1] = (byte)(((v >> 5) & 0x3F) * 255 / 63);
                        dstRgba[di + 2] = (byte)((v & 0x1F) * 255 / 31);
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

                case PortablePixelDataFormat.Gray16:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 2;
                        int di = dstRow + x * 4;
                        if (si + 1 >= srcBytes.Length) break;
                        byte g = srcBytes[si + 1];
                        dstRgba[di + 0] = g;
                        dstRgba[di + 1] = g;
                        dstRgba[di + 2] = g;
                        dstRgba[di + 3] = 255;
                    }
                    break;

                case PortablePixelDataFormat.BlackWhite:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + (x >> 3);
                        int di = dstRow + x * 4;
                        if (si >= srcBytes.Length) break;
                        byte g = ((srcBytes[si] >> (7 - (x & 7))) & 1) != 0 ? (byte)255 : (byte)0;
                        dstRgba[di + 0] = g;
                        dstRgba[di + 1] = g;
                        dstRgba[di + 2] = g;
                        dstRgba[di + 3] = 255;
                    }
                    break;

                case PortablePixelDataFormat.Gray2:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + (x >> 2);
                        int di = dstRow + x * 4;
                        if (si >= srcBytes.Length) break;
                        byte g = (byte)(((srcBytes[si] >> (6 - ((x & 3) << 1))) & 0x3) * 85);
                        dstRgba[di + 0] = g;
                        dstRgba[di + 1] = g;
                        dstRgba[di + 2] = g;
                        dstRgba[di + 3] = 255;
                    }
                    break;

                case PortablePixelDataFormat.Gray4:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + (x >> 1);
                        int di = dstRow + x * 4;
                        if (si >= srcBytes.Length) break;
                        byte g = (byte)(((srcBytes[si] >> (4 - ((x & 1) << 2))) & 0xF) * 17);
                        dstRgba[di + 0] = g;
                        dstRgba[di + 1] = g;
                        dstRgba[di + 2] = g;
                        dstRgba[di + 3] = 255;
                    }
                    break;

                case PortablePixelDataFormat.Indexed8:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x;
                        int di = dstRow + x * 4;
                        if (si >= srcBytes.Length) break;
                        WritePalettePixel(palette, srcBytes[si], dstRgba, di);
                    }
                    break;

                case PortablePixelDataFormat.Indexed4:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + (x >> 1);
                        int di = dstRow + x * 4;
                        if (si >= srcBytes.Length) break;
                        int idx = (srcBytes[si] >> (4 - ((x & 1) << 2))) & 0xF;
                        WritePalettePixel(palette, idx, dstRgba, di);
                    }
                    break;

                case PortablePixelDataFormat.Indexed2:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + (x >> 2);
                        int di = dstRow + x * 4;
                        if (si >= srcBytes.Length) break;
                        int idx = (srcBytes[si] >> (6 - ((x & 3) << 1))) & 0x3;
                        WritePalettePixel(palette, idx, dstRgba, di);
                    }
                    break;

                case PortablePixelDataFormat.Indexed1:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + (x >> 3);
                        int di = dstRow + x * 4;
                        if (si >= srcBytes.Length) break;
                        int idx = (srcBytes[si] >> (7 - (x & 7))) & 1;
                        WritePalettePixel(palette, idx, dstRgba, di);
                    }
                    break;

                case PortablePixelDataFormat.Rgba64:
                case PortablePixelDataFormat.Prgba64:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 8;
                        int di = dstRow + x * 4;
                        if (si + 7 >= srcBytes.Length) break;
                        dstRgba[di + 0] = srcBytes[si + 1];
                        dstRgba[di + 1] = srcBytes[si + 3];
                        dstRgba[di + 2] = srcBytes[si + 5];
                        dstRgba[di + 3] = srcBytes[si + 7];
                    }
                    break;

                case PortablePixelDataFormat.Rgb48:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 6;
                        int di = dstRow + x * 4;
                        if (si + 5 >= srcBytes.Length) break;
                        dstRgba[di + 0] = srcBytes[si + 1];
                        dstRgba[di + 1] = srcBytes[si + 3];
                        dstRgba[di + 2] = srcBytes[si + 5];
                        dstRgba[di + 3] = 255;
                    }
                    break;

                case PortablePixelDataFormat.Gray32Float:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 4;
                        int di = dstRow + x * 4;
                        if (si + 3 >= srcBytes.Length) break;
                        float fv = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(srcBytes.Slice(si, 4)));
                        byte g = (byte)Math.Clamp((int)MathF.Round(fv * 255f), 0, 255);
                        dstRgba[di + 0] = g;
                        dstRgba[di + 1] = g;
                        dstRgba[di + 2] = g;
                        dstRgba[di + 3] = 255;
                    }
                    break;

                case PortablePixelDataFormat.Rgba128Float:
                case PortablePixelDataFormat.Prgba128Float:
                case PortablePixelDataFormat.Rgb128Float:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 16;
                        int di = dstRow + x * 4;
                        if (si + 15 >= srcBytes.Length) break;
                        float r = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(srcBytes.Slice(si, 4)));
                        float g = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(srcBytes.Slice(si + 4, 4)));
                        float b = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(srcBytes.Slice(si + 8, 4)));
                        float a = src.Format == PortablePixelDataFormat.Rgb128Float
                            ? 1f
                            : BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(srcBytes.Slice(si + 12, 4)));
                        dstRgba[di + 0] = (byte)Math.Clamp((int)MathF.Round(r * 255f), 0, 255);
                        dstRgba[di + 1] = (byte)Math.Clamp((int)MathF.Round(g * 255f), 0, 255);
                        dstRgba[di + 2] = (byte)Math.Clamp((int)MathF.Round(b * 255f), 0, 255);
                        dstRgba[di + 3] = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
                    }
                    break;

                case PortablePixelDataFormat.Cmyk32:
                    for (int x = 0; x < w; x++)
                    {
                        int si = srcRow + x * 4;
                        int di = dstRow + x * 4;
                        if (si + 3 >= srcBytes.Length) break;
                        float c = srcBytes[si + 0] / 255f;
                        float m = srcBytes[si + 1] / 255f;
                        float yy = srcBytes[si + 2] / 255f;
                        float k = srcBytes[si + 3] / 255f;
                        dstRgba[di + 0] = (byte)Math.Clamp((int)MathF.Round((1f - c) * (1f - k) * 255f), 0, 255);
                        dstRgba[di + 1] = (byte)Math.Clamp((int)MathF.Round((1f - m) * (1f - k) * 255f), 0, 255);
                        dstRgba[di + 2] = (byte)Math.Clamp((int)MathF.Round((1f - yy) * (1f - k) * 255f), 0, 255);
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

    private static void WritePalettePixel(PortablePbgra32Color[] palette, int idx, Span<byte> dstRgba, int di)
    {
        if ((uint)idx < (uint)palette.Length)
        {
            PortablePbgra32Color c = palette[idx];
            dstRgba[di + 0] = c.R;
            dstRgba[di + 1] = c.G;
            dstRgba[di + 2] = c.B;
            dstRgba[di + 3] = c.A;
        }
        else
        {
            dstRgba[di] = dstRgba[di + 1] = dstRgba[di + 2] = 0;
            dstRgba[di + 3] = 255;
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

        List<FerroHostPathVerb> verbs = t_verbsScratch ??= new List<FerroHostPathVerb>(64);
        List<float> coords = t_coordsScratch ??= new List<float>(128);
        verbs.Clear();
        coords.Clear();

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
        DrainPendingRetirements();
        foreach (CachedBitmap entry in _bitmaps.Values)
        {
            entry.Subscription?.Dispose();
            entry.Bitmap.Dispose();
        }
        _bitmaps.Clear();

        foreach (CachedBitmap entry in _dynamicBitmaps.Values)
        {
            entry.Subscription?.Dispose();
            entry.Bitmap.Dispose();
        }
        _dynamicBitmaps.Clear();

        foreach (StampedGeometry geom in _geometries.Values)
        {
            geom.Geometry.Dispose();
        }
        _geometries.Clear();

        foreach (StampedGlyphRun run in _glyphRuns.Values)
        {
            run.GlyphRun.Dispose();
        }
        _glyphRuns.Clear();

        foreach (FerroFont font in _fontsByKey.Values)
        {
            font.Dispose();
        }
        _fontsByKey.Clear();

        foreach (FerroFont font in _fontsByUri.Values)
        {
            font.Dispose();
        }
        _fontsByUri.Clear();

        foreach (FerroFont font in _fontsByFamily.Values)
        {
            font.Dispose();
        }
        _fontsByFamily.Clear();
    }

    private readonly record struct StampedGeometry(FerroGeometry Geometry, ulong LastFrame);

    private readonly record struct StampedGlyphRun(FerroGlyphRun GlyphRun, ulong LastFrame);

    private sealed class CachedBitmap(FerroBitmap bitmap, uint width, uint height)
    {
        public FerroBitmap Bitmap { get; } = bitmap;
        public uint Width { get; } = width;
        public uint Height { get; } = height;
        public volatile bool IsDirty;
        public IDisposable? Subscription;
    }
}
