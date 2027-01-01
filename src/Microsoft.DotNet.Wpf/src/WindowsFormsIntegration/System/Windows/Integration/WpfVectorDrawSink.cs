// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if LIBREWINFORMS_CANONICAL_INTEGRATION

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LibreWinForms.Platform;
using ProGPU.Text;

namespace System.Windows.Forms.Integration
{
    /// <summary>
    /// Replays recorded portable WinForms <see cref="ILibreVectorRecordingSession"/> vector commands
    /// directly into a WPF <see cref="DrawingContext"/>, enabling zero-readback GPU-accelerated
    /// <see cref="WindowsFormsHost"/> and embedded popup rendering across all FerroUI and ProGPU
    /// targets (including Browser WASM, Android, iOS, macOS, Windows, and Linux).
    /// </summary>
    internal sealed class WpfVectorDrawSink : ILibreVectorDrawSink
    {
        private readonly Dictionary<uint, SolidColorBrush> _brushCache = new(64);
        private readonly Dictionary<object, GlyphTypeface> _glyphTypefaceCache = new(16);
        private readonly Dictionary<object, CachedTexture> _textureCache = new(32);
        private readonly Stack<bool> _scopePushedOnDc = new(16);
        private DrawingContext _dc;
        private double _pixelsPerDip = 1.0;

        private readonly struct CachedTexture
        {
            public readonly uint Generation;
            public readonly int Width;
            public readonly int Height;
            public readonly BitmapSource Source;

            public CachedTexture(uint generation, int width, int height, BitmapSource source)
            {
                Generation = generation;
                Width = width;
                Height = height;
                Source = source;
            }
        }

        public void Begin(DrawingContext drawingContext, double pixelsPerDip)
        {
            _dc = drawingContext ?? throw new ArgumentNullException(nameof(drawingContext));
            _pixelsPerDip = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0.0 ? pixelsPerDip : 1.0;
            _scopePushedOnDc.Clear();
        }

        public void End()
        {
            while (_scopePushedOnDc.Count > 0)
            {
                if (_scopePushedOnDc.Pop())
                {
                    _dc?.Pop();
                }
            }

            _dc = null;
        }

        public void DrawRect(
            float x,
            float y,
            float width,
            float height,
            float rx,
            float ry,
            uint fillRgba8,
            uint strokeRgba8,
            float strokeWidth)
        {
            if (_dc == null || width <= 0f || height <= 0f)
            {
                return;
            }

            Brush fill = GetBrush(fillRgba8);
            Pen pen = CreatePen(strokeRgba8, strokeWidth, LibreVectorLineCap.Flat, LibreVectorLineJoin.Miter, 10f, 0f, ReadOnlySpan<float>.Empty);
            if (fill == null && pen == null)
            {
                return;
            }

            Rect rect = new(x, y, width, height);
            if (rx > 0f || ry > 0f)
            {
                _dc.DrawRoundedRectangle(fill, pen, rect, rx, ry);
            }
            else
            {
                _dc.DrawRectangle(fill, pen, rect);
            }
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
            ReadOnlySpan<LibreVectorGradientStop> stops)
        {
            if (_dc == null || width <= 0f || height <= 0f || stops.IsEmpty)
            {
                return;
            }

            LinearGradientBrush brush = CreateLinearGradientBrush(x0, y0, x1, y1, stops, LibreVectorGradientSpread.Pad);
            Rect rect = new(x, y, width, height);
            if (rx > 0f || ry > 0f)
            {
                _dc.DrawRoundedRectangle(brush, null, rect, rx, ry);
            }
            else
            {
                _dc.DrawRectangle(brush, null, rect);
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
            ReadOnlySpan<LibreVectorGradientStop> stops,
            LibreVectorGradientSpread spread)
        {
            if (_dc == null || width <= 0f || height <= 0f || stops.IsEmpty)
            {
                return;
            }

            RadialGradientBrush brush = CreateRadialGradientBrush(centerX, centerY, originX, originY, radiusX, radiusY, stops, spread);
            Rect rect = new(x, y, width, height);
            if (rx > 0f || ry > 0f)
            {
                _dc.DrawRoundedRectangle(brush, null, rect, rx, ry);
            }
            else
            {
                _dc.DrawRectangle(brush, null, rect);
            }
        }

        public void DrawEllipse(
            float centerX,
            float centerY,
            float radiusX,
            float radiusY,
            uint fillRgba8,
            uint strokeRgba8,
            float strokeWidth)
        {
            if (_dc == null || radiusX <= 0f || radiusY <= 0f)
            {
                return;
            }

            Brush fill = GetBrush(fillRgba8);
            Pen pen = CreatePen(strokeRgba8, strokeWidth, LibreVectorLineCap.Flat, LibreVectorLineJoin.Miter, 10f, 0f, ReadOnlySpan<float>.Empty);
            if (fill == null && pen == null)
            {
                return;
            }

            _dc.DrawEllipse(fill, pen, new Point(centerX, centerY), radiusX, radiusY);
        }

        public void DrawLine(
            float x1,
            float y1,
            float x2,
            float y2,
            uint strokeRgba8,
            float strokeWidth,
            LibreVectorLineCap cap)
        {
            if (_dc == null)
            {
                return;
            }

            Pen pen = CreatePen(strokeRgba8, strokeWidth, cap, LibreVectorLineJoin.Miter, 10f, 0f, ReadOnlySpan<float>.Empty);
            if (pen == null)
            {
                return;
            }

            _dc.DrawLine(pen, new Point(x1, y1), new Point(x2, y2));
        }

        public void DrawPath(
            ReadOnlySpan<LibreVectorPathVerb> verbs,
            ReadOnlySpan<float> coords,
            LibreVectorFillRule fillRule,
            uint fillRgba8,
            uint strokeRgba8,
            float strokeWidth,
            LibreVectorLineCap cap,
            LibreVectorLineJoin join,
            float miterLimit,
            float dashOffset,
            ReadOnlySpan<float> dashes)
        {
            if (_dc == null || verbs.IsEmpty)
            {
                return;
            }

            Brush fill = GetBrush(fillRgba8);
            Pen pen = CreatePen(strokeRgba8, strokeWidth, cap, join, miterLimit, dashOffset, dashes);
            if (fill == null && pen == null)
            {
                return;
            }

            PathGeometry geometry = BuildPathGeometry(verbs, coords, fillRule, fill != null);
            if (geometry != null)
            {
                _dc.DrawGeometry(fill, pen, geometry);
            }
        }

        public void DrawLinearGradientPath(
            ReadOnlySpan<LibreVectorPathVerb> verbs,
            ReadOnlySpan<float> coords,
            LibreVectorFillRule fillRule,
            float x0,
            float y0,
            float x1,
            float y1,
            ReadOnlySpan<LibreVectorGradientStop> stops,
            LibreVectorGradientSpread spread)
        {
            if (_dc == null || verbs.IsEmpty || stops.IsEmpty)
            {
                return;
            }

            PathGeometry geometry = BuildPathGeometry(verbs, coords, fillRule, isFilled: true);
            if (geometry != null)
            {
                _dc.DrawGeometry(CreateLinearGradientBrush(x0, y0, x1, y1, stops, spread), null, geometry);
            }
        }

        public void DrawRadialGradientPath(
            ReadOnlySpan<LibreVectorPathVerb> verbs,
            ReadOnlySpan<float> coords,
            LibreVectorFillRule fillRule,
            float centerX,
            float centerY,
            float originX,
            float originY,
            float radiusX,
            float radiusY,
            ReadOnlySpan<LibreVectorGradientStop> stops,
            LibreVectorGradientSpread spread)
        {
            if (_dc == null || verbs.IsEmpty || stops.IsEmpty)
            {
                return;
            }

            PathGeometry geometry = BuildPathGeometry(verbs, coords, fillRule, isFilled: true);
            if (geometry != null)
            {
                _dc.DrawGeometry(CreateRadialGradientBrush(centerX, centerY, originX, originY, radiusX, radiusY, stops, spread), null, geometry);
            }
        }

        public void DrawText(
            float x,
            float baselineY,
            ReadOnlySpan<char> text,
            float fontSize,
            uint rgba8,
            float maxWidth,
            ReadOnlySpan<char> family,
            uint weight,
            uint slant)
        {
            if (_dc == null || text.IsEmpty)
            {
                return;
            }

            Brush brush = GetBrush(rgba8);
            if (brush == null)
            {
                return;
            }

            float size = float.IsFinite(fontSize) && fontSize > 0f ? fontSize : 12f;
            Typeface typeface = CreateTypeface(family, weight, slant);
            FormattedText formatted = new(
                text.ToString(),
                CultureInfo.CurrentCulture,
                System.Windows.FlowDirection.LeftToRight,
                typeface,
                size,
                brush,
                _pixelsPerDip);

            if (float.IsFinite(maxWidth) && maxWidth > 0f)
            {
                formatted.MaxTextWidth = maxWidth;
            }

            _dc.DrawText(formatted, new Point(x, baselineY - formatted.Baseline));
        }

        public void DrawPositionedGlyphRun(
            object fontCacheKey,
            ReadOnlySpan<byte> fontBytes,
            uint faceIndex,
            float fontSize,
            ReadOnlySpan<ushort> glyphIds,
            ReadOnlySpan<float> advances,
            ReadOnlySpan<float> offsetsXy,
            float baselineX,
            float baselineY,
            uint rgba8)
        {
            if (_dc == null || glyphIds.IsEmpty)
            {
                return;
            }

            Brush brush = GetBrush(rgba8);
            if (brush == null)
            {
                return;
            }

            GlyphTypeface glyphTypeface = ResolveGlyphTypeface(fontCacheKey);
            if (glyphTypeface == null)
            {
                return;
            }

            int count = glyphIds.Length;
            ushort[] indices = glyphIds.ToArray();
            double[] advanceWidths = new double[count];
            for (int i = 0; i < count; i++)
            {
                float adv = i < advances.Length ? advances[i] : 0f;
                advanceWidths[i] = float.IsFinite(adv) ? adv : 0.0;
            }

            Point[] glyphOffsets = null;
            if (offsetsXy.Length >= count * 2)
            {
                bool anyNonZero = false;
                for (int i = 0; i < count * 2; i++)
                {
                    if (offsetsXy[i] != 0f)
                    {
                        anyNonZero = true;
                        break;
                    }
                }

                if (anyNonZero)
                {
                    glyphOffsets = new Point[count];
                    for (int i = 0; i < count; i++)
                    {
                        float ox = offsetsXy[i * 2];
                        float oy = offsetsXy[i * 2 + 1];
                        // VectorGraphicsBridge offsets are Y-down; WPF GlyphRun GlyphOffsets are Y-up.
                        glyphOffsets[i] = new Point(
                            float.IsFinite(ox) ? ox : 0.0,
                            float.IsFinite(oy) ? -oy : 0.0);
                    }
                }
            }

            double emSize = float.IsFinite(fontSize) && fontSize > 0f ? fontSize : 12.0;
            GlyphRun glyphRun = new(
                glyphTypeface,
                bidiLevel: 0,
                isSideways: false,
                renderingEmSize: emSize,
                pixelsPerDip: (float)_pixelsPerDip,
                glyphIndices: indices,
                baselineOrigin: new Point(baselineX, baselineY),
                advanceWidths: advanceWidths,
                glyphOffsets: glyphOffsets,
                characters: null,
                deviceFontName: null,
                clusterMap: null,
                caretStops: null,
                language: null);

            _dc.DrawGlyphRun(brush, glyphRun);
        }

        public void DrawTexture(
            object textureCacheKey,
            uint textureGeneration,
            int width,
            int height,
            Func<byte[]> readRgbaPixels,
            float srcX,
            float srcY,
            float srcWidth,
            float srcHeight,
            float dstX,
            float dstY,
            float dstWidth,
            float dstHeight,
            float opacity)
        {
            if (_dc == null || width <= 0 || height <= 0 || dstWidth <= 0f || dstHeight <= 0f || opacity <= 0f || readRgbaPixels == null)
            {
                return;
            }

            BitmapSource source = GetOrCreateTextureSource(textureCacheKey, textureGeneration, width, height, readRgbaPixels);
            if (source == null)
            {
                return;
            }

            BitmapSource drawSource = source;
            int sx = Math.Clamp((int)Math.Floor(srcX), 0, width);
            int sy = Math.Clamp((int)Math.Floor(srcY), 0, height);
            int sw = Math.Clamp((int)Math.Ceiling(srcWidth), 0, width - sx);
            int sh = Math.Clamp((int)Math.Ceiling(srcHeight), 0, height - sy);
            if (sw <= 0 || sh <= 0)
            {
                return;
            }

            if (sx != 0 || sy != 0 || sw != width || sh != height)
            {
                CroppedBitmap cropped = new(source, new Int32Rect(sx, sy, sw, sh));
                cropped.Freeze();
                drawSource = cropped;
            }

            bool pushedOpacity = opacity < 0.999f;
            if (pushedOpacity)
            {
                _dc.PushOpacity(Math.Clamp(opacity, 0f, 1f));
            }

            try
            {
                _dc.DrawImage(drawSource, new Rect(dstX, dstY, dstWidth, dstHeight));
            }
            finally
            {
                if (pushedOpacity)
                {
                    _dc.Pop();
                }
            }
        }

        public void PushClipRect(float x, float y, float width, float height, float rx = 0f, float ry = 0f)
        {
            if (_dc == null)
            {
                _scopePushedOnDc.Push(false);
                return;
            }

            Rect rect = new(x, y, Math.Max(0f, width), Math.Max(0f, height));
            RectangleGeometry clip = (rx > 0f || ry > 0f)
                ? new RectangleGeometry(rect, rx, ry)
                : new RectangleGeometry(rect);
            clip.Freeze();
            _dc.PushClip(clip);
            _scopePushedOnDc.Push(true);
        }

        public void PushClipPath(ReadOnlySpan<LibreVectorPathVerb> verbs, ReadOnlySpan<float> coords, LibreVectorFillRule fillRule)
        {
            if (_dc == null || verbs.IsEmpty)
            {
                _scopePushedOnDc.Push(false);
                return;
            }

            PathGeometry geometry = BuildPathGeometry(verbs, coords, fillRule, isFilled: true);
            if (geometry == null)
            {
                _scopePushedOnDc.Push(false);
                return;
            }

            _dc.PushClip(geometry);
            _scopePushedOnDc.Push(true);
        }

        public void PushTransform(float m11, float m12, float m21, float m22, float m31, float m32)
        {
            if (_dc == null)
            {
                _scopePushedOnDc.Push(false);
                return;
            }

            MatrixTransform transform = new(new Matrix(m11, m12, m21, m22, m31, m32));
            transform.Freeze();
            _dc.PushTransform(transform);
            _scopePushedOnDc.Push(true);
        }

        public void PushOpacity(float opacity)
        {
            if (_dc == null)
            {
                _scopePushedOnDc.Push(false);
                return;
            }

            _dc.PushOpacity(Math.Clamp(opacity, 0f, 1f));
            _scopePushedOnDc.Push(true);
        }

        public void PushBlendMode(uint blendMode)
        {
            // WPF DrawingContext does not expose per-scope blend modes; track slot so Pop() stays balanced.
            _scopePushedOnDc.Push(false);
        }

        public void Pop(uint count = 1u)
        {
            for (uint i = 0u; i < count && _scopePushedOnDc.Count > 0; i++)
            {
                if (_scopePushedOnDc.Pop())
                {
                    _dc?.Pop();
                }
            }
        }

        private SolidColorBrush GetBrush(uint rgba8)
        {
            byte a = (byte)(rgba8 & 0xFFu);
            if (a == 0)
            {
                return null;
            }

            if (_brushCache.TryGetValue(rgba8, out SolidColorBrush cached))
            {
                return cached;
            }

            if (_brushCache.Count >= 512)
            {
                _brushCache.Clear();
            }

            byte r = (byte)((rgba8 >> 24) & 0xFFu);
            byte g = (byte)((rgba8 >> 16) & 0xFFu);
            byte b = (byte)((rgba8 >> 8) & 0xFFu);
            SolidColorBrush brush = new(Color.FromArgb(a, r, g, b));
            brush.Freeze();
            _brushCache[rgba8] = brush;
            return brush;
        }

        private Pen CreatePen(
            uint strokeRgba8,
            float strokeWidth,
            LibreVectorLineCap cap,
            LibreVectorLineJoin join,
            float miterLimit,
            float dashOffset,
            ReadOnlySpan<float> dashes)
        {
            if (strokeWidth <= 0f || !float.IsFinite(strokeWidth))
            {
                return null;
            }

            SolidColorBrush brush = GetBrush(strokeRgba8);
            if (brush == null)
            {
                return null;
            }

            Pen pen = new(brush, strokeWidth)
            {
                StartLineCap = MapCap(cap),
                EndLineCap = MapCap(cap),
                DashCap = MapCap(cap),
                LineJoin = MapJoin(join),
                MiterLimit = float.IsFinite(miterLimit) && miterLimit > 0f ? miterLimit : 10.0,
            };

            if (!dashes.IsEmpty)
            {
                DoubleCollection dashArray = new(dashes.Length);
                for (int i = 0; i < dashes.Length; i++)
                {
                    float d = dashes[i];
                    dashArray.Add(float.IsFinite(d) && d >= 0f ? d / strokeWidth : 0.0);
                }

                pen.DashStyle = new DashStyle(dashArray, float.IsFinite(dashOffset) ? dashOffset / strokeWidth : 0.0);
            }

            pen.Freeze();
            return pen;
        }

        private static Color UnpackColor(uint rgba8)
            => Color.FromArgb(
                (byte)(rgba8 & 0xFFu),
                (byte)((rgba8 >> 24) & 0xFFu),
                (byte)((rgba8 >> 16) & 0xFFu),
                (byte)((rgba8 >> 8) & 0xFFu));

        private static LinearGradientBrush CreateLinearGradientBrush(
            float x0,
            float y0,
            float x1,
            float y1,
            ReadOnlySpan<LibreVectorGradientStop> stops,
            LibreVectorGradientSpread spread)
        {
            GradientStopCollection collection = new(stops.Length);
            for (int i = 0; i < stops.Length; i++)
            {
                collection.Add(new GradientStop(UnpackColor(stops[i].Rgba8), stops[i].Offset));
            }

            LinearGradientBrush brush = new(collection, new Point(x0, y0), new Point(x1, y1))
            {
                MappingMode = BrushMappingMode.Absolute,
                SpreadMethod = MapSpread(spread),
            };
            brush.Freeze();
            return brush;
        }

        private static RadialGradientBrush CreateRadialGradientBrush(
            float centerX,
            float centerY,
            float originX,
            float originY,
            float radiusX,
            float radiusY,
            ReadOnlySpan<LibreVectorGradientStop> stops,
            LibreVectorGradientSpread spread)
        {
            GradientStopCollection collection = new(stops.Length);
            for (int i = 0; i < stops.Length; i++)
            {
                collection.Add(new GradientStop(UnpackColor(stops[i].Rgba8), stops[i].Offset));
            }

            RadialGradientBrush brush = new(collection)
            {
                MappingMode = BrushMappingMode.Absolute,
                Center = new Point(centerX, centerY),
                GradientOrigin = new Point(originX, originY),
                RadiusX = Math.Max(0.001, radiusX),
                RadiusY = Math.Max(0.001, radiusY),
                SpreadMethod = MapSpread(spread),
            };
            brush.Freeze();
            return brush;
        }

        private static PathGeometry BuildPathGeometry(
            ReadOnlySpan<LibreVectorPathVerb> verbs,
            ReadOnlySpan<float> coords,
            LibreVectorFillRule fillRule,
            bool isFilled)
        {
            PathGeometry geometry = new()
            {
                FillRule = fillRule == LibreVectorFillRule.EvenOdd ? FillRule.EvenOdd : FillRule.Nonzero,
            };

            PathFigure current = null;
            int c = 0;
            for (int i = 0; i < verbs.Length; i++)
            {
                switch (verbs[i])
                {
                    case LibreVectorPathVerb.MoveTo:
                        if (c + 2 > coords.Length)
                        {
                            break;
                        }

                        current = new PathFigure
                        {
                            StartPoint = new Point(coords[c], coords[c + 1]),
                            IsFilled = isFilled,
                            IsClosed = false,
                        };
                        geometry.Figures.Add(current);
                        c += 2;
                        break;

                    case LibreVectorPathVerb.LineTo:
                        if (c + 2 > coords.Length)
                        {
                            break;
                        }

                        if (current == null)
                        {
                            current = new PathFigure { StartPoint = new Point(coords[c], coords[c + 1]), IsFilled = isFilled };
                            geometry.Figures.Add(current);
                        }
                        else
                        {
                            current.Segments.Add(new LineSegment(new Point(coords[c], coords[c + 1]), isStroked: true));
                        }

                        c += 2;
                        break;

                    case LibreVectorPathVerb.QuadTo:
                        if (c + 4 > coords.Length)
                        {
                            break;
                        }

                        current?.Segments.Add(new QuadraticBezierSegment(
                            new Point(coords[c], coords[c + 1]),
                            new Point(coords[c + 2], coords[c + 3]),
                            isStroked: true));
                        c += 4;
                        break;

                    case LibreVectorPathVerb.CubicTo:
                        if (c + 6 > coords.Length)
                        {
                            break;
                        }

                        current?.Segments.Add(new BezierSegment(
                            new Point(coords[c], coords[c + 1]),
                            new Point(coords[c + 2], coords[c + 3]),
                            new Point(coords[c + 4], coords[c + 5]),
                            isStroked: true));
                        c += 6;
                        break;

                    case LibreVectorPathVerb.Close:
                        if (current is { } figure)
                        {
                            figure.IsClosed = true;
                        }

                        break;
                }
            }

            if (geometry.Figures.Count == 0)
            {
                return null;
            }

            geometry.Freeze();
            return geometry;
        }

        private static Typeface CreateTypeface(ReadOnlySpan<char> family, uint weight, uint slant)
        {
            FontFamily fontFamily = family.IsEmpty
                ? SystemFonts.MessageFontFamily
                : new FontFamily(family.ToString());
            FontWeight fontWeight = weight >= 600u ? FontWeights.Bold : FontWeights.Normal;
            FontStyle fontStyle = slant != 0u ? FontStyles.Italic : FontStyles.Normal;
            return new Typeface(fontFamily, fontStyle, fontWeight, FontStretches.Normal);
        }

        private GlyphTypeface ResolveGlyphTypeface(object fontCacheKey)
        {
            if (fontCacheKey != null && _glyphTypefaceCache.TryGetValue(fontCacheKey, out GlyphTypeface cached))
            {
                return cached;
            }

            string familyName = null;
            ushort weightClass = 400;
            bool isItalic = false;
            if (fontCacheKey is TtfFont ttf)
            {
                familyName = ttf.FamilyName;
                weightClass = ttf.WeightClass;
                isItalic = ttf.IsItalic;
            }

            FontWeight weight = weightClass >= 600 ? FontWeights.Bold : FontWeights.Normal;
            FontStyle style = isItalic ? FontStyles.Italic : FontStyles.Normal;

            GlyphTypeface resolved = null;
            if (!string.IsNullOrWhiteSpace(familyName))
            {
                Typeface tf = new(new FontFamily(familyName), style, weight, FontStretches.Normal);
                tf.TryGetGlyphTypeface(out resolved);
            }

            if (resolved == null)
            {
                Typeface fallback = new(SystemFonts.MessageFontFamily, style, weight, FontStretches.Normal);
                fallback.TryGetGlyphTypeface(out resolved);
            }

            if (resolved != null && fontCacheKey != null)
            {
                if (_glyphTypefaceCache.Count >= 128)
                {
                    _glyphTypefaceCache.Clear();
                }

                _glyphTypefaceCache[fontCacheKey] = resolved;
            }

            return resolved;
        }

        private BitmapSource GetOrCreateTextureSource(
            object textureCacheKey,
            uint textureGeneration,
            int width,
            int height,
            Func<byte[]> readRgbaPixels)
        {
            if (textureCacheKey != null
                && _textureCache.TryGetValue(textureCacheKey, out CachedTexture cached)
                && cached.Generation == textureGeneration
                && cached.Width == width
                && cached.Height == height)
            {
                return cached.Source;
            }

            byte[] rgba = readRgbaPixels();
            int expectedLength = checked(width * height * 4);
            if (rgba == null || rgba.Length < expectedLength)
            {
                return null;
            }

            byte[] bgra = new byte[expectedLength];
            for (int i = 0; i < expectedLength; i += 4)
            {
                bgra[i] = rgba[i + 2];
                bgra[i + 1] = rgba[i + 1];
                bgra[i + 2] = rgba[i];
                bgra[i + 3] = rgba[i + 3];
            }

            BitmapSource source = BitmapSource.Create(
                width,
                height,
                96.0,
                96.0,
                PixelFormats.Bgra32,
                null,
                bgra,
                width * 4);
            source.Freeze();

            if (textureCacheKey != null)
            {
                if (_textureCache.Count >= 256)
                {
                    _textureCache.Clear();
                }

                _textureCache[textureCacheKey] = new CachedTexture(textureGeneration, width, height, source);
            }

            return source;
        }

        private static PenLineCap MapCap(LibreVectorLineCap cap) => cap switch
        {
            LibreVectorLineCap.Round => PenLineCap.Round,
            LibreVectorLineCap.Square => PenLineCap.Square,
            _ => PenLineCap.Flat,
        };

        private static PenLineJoin MapJoin(LibreVectorLineJoin join) => join switch
        {
            LibreVectorLineJoin.Bevel => PenLineJoin.Bevel,
            LibreVectorLineJoin.Round => PenLineJoin.Round,
            _ => PenLineJoin.Miter,
        };

        private static GradientSpreadMethod MapSpread(LibreVectorGradientSpread spread) => spread switch
        {
            LibreVectorGradientSpread.Reflect => GradientSpreadMethod.Reflect,
            LibreVectorGradientSpread.Repeat => GradientSpreadMethod.Repeat,
            _ => GradientSpreadMethod.Pad,
        };
    }
}

#endif
