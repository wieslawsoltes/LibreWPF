using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using ProGPU.Wpf.Interop;

namespace LibreWPF.FerroUI;

/// <summary>
/// Zero-dependency managed TrueType/OpenType (<c>sfnt</c>/<c>ttcf</c>) font parser and paragraph
/// layout engine implementing <see cref="IPortableInlineTextFormatting"/> for standalone FerroUI
/// LibreWPF without any ProGPU or external text library dependency.
/// </summary>
internal sealed class FerroSfntTextShaper
{
    private readonly ConditionalWeakTable<PortableTextFont, ParsedSfntFace> _faceCache = new();
    private readonly Dictionary<SimpleShapingKey, FerroShapedParagraph> _simpleCache = new();
    private readonly Dictionary<SingleLineShapingKey, SingleLineCacheEntry> _singleLineCache = new();
    private readonly Dictionary<ShapedAtomsKey, ShapedAtomsEntry> _atomsCache = new();
    private readonly object _simpleCacheGate = new();

    private readonly record struct SimpleShapingKey(
        PortableTextFont? Font,
        string Text,
        int FontSizeBits,
        int MaxWidthBits,
        int LineHeightBits,
        int StyleAscentBits,
        int StyleDescentBits,
        byte Flags);

    private readonly record struct SingleLineShapingKey(
        PortableTextFont? Font,
        string Text,
        int FontSizeBits,
        int LineHeightBits,
        int StyleAscentBits,
        int StyleDescentBits,
        byte Flags);

    private readonly record struct SingleLineCacheEntry(
        FerroShapedParagraph Paragraph,
        float TotalAdvance);

    private readonly record struct ShapedAtomsKey(
        PortableTextFont? Font,
        string Text,
        int FontSizeBits,
        int StyleAscentBits,
        int StyleDescentBits,
        bool HasStyleMetrics);

    private sealed record ShapedAtomsEntry(
        ShapedAtom[] Atoms,
        PortableTextFont[] Fonts,
        PortableTextIntrinsicWidths IntrinsicWidths,
        float DefaultFaceLineHeight,
        float DefaultAscent,
        float TotalAdvance,
        bool HasNewline);

    public IPortableTextParagraph Format(in PortableTextParagraphRequest request)
        => FormatCore(in request, default, default, isInline: false);

    public IPortableInlineTextParagraph FormatInline(
        in PortableTextParagraphRequest request,
        ReadOnlySpan<PortableTextStyleMetrics> styleMetrics,
        ReadOnlySpan<PortableTextInlineObject> inlineObjects)
        => FormatCore(in request, styleMetrics, inlineObjects, isInline: true);

    private FerroShapedParagraph FormatCore(
        in PortableTextParagraphRequest request,
        ReadOnlySpan<PortableTextStyleMetrics> styleMetrics,
        ReadOnlySpan<PortableTextInlineObject> inlineObjects,
        bool isInline)
    {
        ReadOnlySpan<char> text = request.Text.Span;
        float defaultEm = float.IsFinite(request.FontSize) && request.FontSize > 0f ? request.FontSize : 12f;
        float maxWidth = float.IsFinite(request.MaximumWidth) && request.MaximumWidth > 0f ? request.MaximumWidth : float.PositiveInfinity;
        sbyte bidi = request.RightToLeft ? (sbyte)1 : (sbyte)0;
        ReadOnlySpan<PortableTextStyle> styles = request.Styles.Span;
        float explicitLineHeight = float.IsFinite(request.LineHeight) && request.LineHeight > 0f
            ? request.LineHeight
            : 0f;

        // Fast path for single-style text (covers both Format and FormatInline with 0 or 1 covering style).
        bool isSingleStyle = inlineObjects.IsEmpty &&
                             request.IncrementalTab <= 0f &&
                             (styles.IsEmpty ||
                              (styles.Length == 1 &&
                               styles[0].Start == 0 &&
                               styles[0].Length == text.Length &&
                               styleMetrics.Length <= 1 &&
                               (styles[0].Font is null || ReferenceEquals(styles[0].Font, request.Font))));

        if (isSingleStyle &&
            text.Length <= 512 &&
            System.Runtime.InteropServices.MemoryMarshal.TryGetString(request.Text, out string? textStr, out int strStart, out int strLen) &&
            textStr is not null && strStart == 0 && strLen == textStr.Length)
        {
            float effEm = styles.Length == 1 && float.IsFinite(styles[0].FontSize) && styles[0].FontSize > 0f
                ? styles[0].FontSize
                : defaultEm;
            bool hasStyleMetrics = styles.Length == 1 && styleMetrics.Length == 1;
            int emBits = BitConverter.SingleToInt32Bits(effEm);
            int lhBits = BitConverter.SingleToInt32Bits(explicitLineHeight);
            int styleAscBits = hasStyleMetrics ? BitConverter.SingleToInt32Bits(styleMetrics[0].Ascent) : 0;
            int styleDescBits = hasStyleMetrics ? BitConverter.SingleToInt32Bits(styleMetrics[0].Descent) : 0;
            byte flags = (byte)((request.RightToLeft ? 1 : 0) |
                                ((int)request.Alignment << 1) |
                                ((int)request.Wrapping << 3) |
                                (request.MeasureIntrinsicWidths ? 32 : 0) |
                                (isInline ? 64 : 0) |
                                (hasStyleMetrics ? 128 : 0));

            bool checkSingleLine = request.Alignment == PortableTextAlignment.Left;
            var singleLineKey = checkSingleLine
                ? new SingleLineShapingKey(request.Font, textStr, emBits, lhBits, styleAscBits, styleDescBits, flags)
                : default;
            var simpleKey = new SimpleShapingKey(
                request.Font,
                textStr,
                emBits,
                BitConverter.SingleToInt32Bits(maxWidth),
                lhBits,
                styleAscBits,
                styleDescBits,
                flags);
            var atomsKey = new ShapedAtomsKey(
                request.Font,
                textStr,
                emBits,
                styleAscBits,
                styleDescBits,
                hasStyleMetrics);

            ShapedAtomsEntry? cachedAtoms;
            lock (_simpleCacheGate)
            {
                if (checkSingleLine &&
                    _singleLineCache.TryGetValue(singleLineKey, out SingleLineCacheEntry slEntry) &&
                    slEntry.TotalAdvance <= maxWidth)
                {
                    return slEntry.Paragraph;
                }

                if (_simpleCache.TryGetValue(simpleKey, out FerroShapedParagraph? cachedPara))
                {
                    return cachedPara;
                }

                _atomsCache.TryGetValue(atomsKey, out cachedAtoms);
            }

            if (cachedAtoms is null)
            {
                cachedAtoms = BuildSingleStyleAtoms(
                    text,
                    request.Font,
                    effEm,
                    hasStyleMetrics ? styleMetrics[0].Ascent : float.NaN,
                    hasStyleMetrics ? styleMetrics[0].Descent : float.NaN);

                lock (_simpleCacheGate)
                {
                    if (_atomsCache.Count >= 4096)
                    {
                        _atomsCache.Clear();
                    }
                    _atomsCache[atomsKey] = cachedAtoms;
                }
            }

            PortableTextIntrinsicWidths? intrinsic = request.MeasureIntrinsicWidths ? cachedAtoms.IntrinsicWidths : null;
            FerroShapedParagraph fastResult = LayoutAtoms(
                cachedAtoms.Atoms,
                startAtomIndex: 0,
                fallbackInputStart: 0,
                textLength: text.Length,
                in request,
                maxWidth,
                bidi,
                cachedAtoms.Fonts,
                cachedAtoms.DefaultFaceLineHeight,
                cachedAtoms.DefaultAscent,
                explicitLineHeight,
                intrinsic,
                isInline,
                knownHasNewline: cachedAtoms.HasNewline,
                knownTotalAdvance: cachedAtoms.TotalAdvance);

            lock (_simpleCacheGate)
            {
                if (checkSingleLine && !cachedAtoms.HasNewline && fastResult.Lines.Length == 1 && cachedAtoms.TotalAdvance <= maxWidth)
                {
                    if (_singleLineCache.Count >= 4096)
                    {
                        _singleLineCache.Clear();
                    }
                    _singleLineCache[singleLineKey] = new SingleLineCacheEntry(fastResult, cachedAtoms.TotalAdvance);
                }
                else
                {
                    if (_simpleCache.Count >= 4096)
                    {
                        _simpleCache.Clear();
                    }
                    _simpleCache[simpleKey] = fastResult;
                }
            }

            return fastResult;
        }

        var fontList = new List<PortableTextFont>(4);
        var fontIndexMap = new Dictionary<PortableTextFont, uint>(ReferenceEqualityComparer.Instance);
        var parsedFaces = new List<ParsedSfntFace?>(4);

        uint RegisterFont(PortableTextFont? f)
        {
            if (f is null) return 0u;
            if (fontIndexMap.TryGetValue(f, out uint existing)) return existing;
            uint idx = (uint)fontList.Count;
            fontIndexMap[f] = idx;
            fontList.Add(f);
            parsedFaces.Add(GetOrParseFace(f));
            return idx;
        }

        RegisterFont(request.Font);
        for (int s = 0; s < styles.Length; s++)
        {
            RegisterFont(styles[s].Font);
        }

        // Index inline objects by UTF-16 position for O(1) lookup.
        Dictionary<int, PortableTextInlineObject>? inlineByPos = null;
        if (isInline && !inlineObjects.IsEmpty)
        {
            inlineByPos = new Dictionary<int, PortableTextInlineObject>(inlineObjects.Length);
            for (int i = 0; i < inlineObjects.Length; i++)
            {
                inlineByPos[inlineObjects[i].Position] = inlineObjects[i];
            }
        }

        // Step 1: Shape each scalar / UTF-16 cluster into raw glyphs with real SFNT glyph IDs & advances.
        ParsedSfntFace? defaultFace = parsedFaces.Count > 0 ? parsedFaces[0] : null;
        float defaultAtomAscent = ComputeAscent(defaultFace, defaultEm);
        float defaultAtomDescent = ComputeDescent(defaultFace, defaultEm);
        float defaultAtomLineHeight = ComputeLineHeight(defaultFace, defaultEm, defaultAtomAscent + defaultAtomDescent);

        var rawGlyphs = new List<ShapedAtom>(Math.Max(text.Length, 1));
        int pos = 0;
        int styleCursor = 0;
        while (pos < text.Length)
        {
            int clusterStart = pos;
            int codePoint;
            if (char.IsHighSurrogate(text[pos]) && pos + 1 < text.Length && char.IsLowSurrogate(text[pos + 1]))
            {
                codePoint = char.ConvertToUtf32(text[pos], text[pos + 1]);
                pos += 2;
            }
            else
            {
                codePoint = text[pos];
                pos += 1;
            }

            // Handle CRLF as one hard line-break cluster.
            if (codePoint == '\r' && pos < text.Length && text[pos] == '\n')
            {
                pos++;
            }

            int clusterEnd = pos;
            bool isNewline = codePoint is '\r' or '\n';
            bool isTab = codePoint == '\t';

            // Resolve active style for this cluster.
            uint fontIdx = 0u;
            float emSize = defaultEm;
            int activeStyleIdx = -1;
            if (!styles.IsEmpty)
            {
                while (styleCursor < styles.Length && styles[styleCursor].Start + styles[styleCursor].Length <= clusterStart)
                {
                    styleCursor++;
                }

                if (styleCursor < styles.Length &&
                    clusterStart >= styles[styleCursor].Start &&
                    clusterStart < styles[styleCursor].Start + styles[styleCursor].Length)
                {
                    activeStyleIdx = styleCursor;
                    fontIdx = RegisterFont(styles[styleCursor].Font);
                    float sEm = styles[styleCursor].FontSize;
                    if (float.IsFinite(sEm) && sEm > 0f) emSize = sEm;
                }
            }

            ParsedSfntFace? face;
            float ascent;
            float descent;
            float atomLineHeight;
            if (activeStyleIdx < 0)
            {
                face = defaultFace;
                ascent = defaultAtomAscent;
                descent = defaultAtomDescent;
                atomLineHeight = defaultAtomLineHeight;
            }
            else
            {
                face = fontIdx < (uint)parsedFaces.Count ? parsedFaces[(int)fontIdx] : null;
                ascent = activeStyleIdx < styleMetrics.Length
                    ? styleMetrics[activeStyleIdx].Ascent
                    : ComputeAscent(face, emSize);
                descent = activeStyleIdx < styleMetrics.Length
                    ? styleMetrics[activeStyleIdx].Descent
                    : ComputeDescent(face, emSize);
                atomLineHeight = ComputeLineHeight(face, emSize, ascent + descent);
            }

            if (codePoint == 0xFFFC && inlineByPos is not null && inlineByPos.TryGetValue(clusterStart, out PortableTextInlineObject inlineObj))
            {
                rawGlyphs.Add(new ShapedAtom
                {
                    GlyphId = 0u,
                    Cluster = clusterStart,
                    ClusterEnd = clusterEnd,
                    Advance = Math.Max(0f, inlineObj.Width),
                    FontIndex = fontIdx,
                    Ascent = inlineObj.Ascent,
                    Descent = inlineObj.Descent,
                    LineHeight = Math.Max(0f, inlineObj.Ascent + inlineObj.Descent),
                    IsInlineObject = true,
                    IsWhitespace = false,
                    IsNewline = false,
                    IsTab = false,
                });
                continue;
            }

            if (isNewline)
            {
                rawGlyphs.Add(new ShapedAtom
                {
                    GlyphId = 0u,
                    Cluster = clusterStart,
                    ClusterEnd = clusterEnd,
                    Advance = 0f,
                    FontIndex = fontIdx,
                    Ascent = ascent,
                    Descent = descent,
                    LineHeight = atomLineHeight,
                    IsNewline = true,
                    IsWhitespace = true,
                });
                continue;
            }

            uint glyphId = 0u;
            float advance;
            if (isTab)
            {
                advance = request.IncrementalTab > 0f ? request.IncrementalTab : emSize * 2f;
            }
            else if (face is not null)
            {
                glyphId = face.MapCodePoint(codePoint);
                advance = face.GetAdvance(glyphId, emSize);
            }
            else
            {
                glyphId = (uint)Math.Clamp(codePoint, 0, ushort.MaxValue);
                advance = codePoint == ' ' ? emSize * 0.30f : emSize * 0.56f;
            }

            rawGlyphs.Add(new ShapedAtom
            {
                GlyphId = glyphId,
                Cluster = clusterStart,
                ClusterEnd = clusterEnd,
                Advance = advance,
                FontIndex = fontIdx,
                Ascent = ascent,
                Descent = descent,
                LineHeight = atomLineHeight,
                IsWhitespace = codePoint == ' ' || isTab,
                IsTab = isTab,
            });
        }

        // Step 2: Optional intrinsic width calculation (widest unbreakable word & full unwrapped width).
        PortableTextIntrinsicWidths? intrinsicWidths = null;
        if (request.MeasureIntrinsicWidths)
        {
            float minW = 0f;
            float maxW = 0f;
            float curLineW = 0f;
            float curWordW = 0f;
            for (int i = 0; i < rawGlyphs.Count; i++)
            {
                ShapedAtom a = rawGlyphs[i];
                if (a.IsNewline)
                {
                    if (curWordW > minW) minW = curWordW;
                    if (curLineW > maxW) maxW = curLineW;
                    curWordW = 0f;
                    curLineW = 0f;
                    continue;
                }

                curLineW += a.Advance;
                if (a.IsWhitespace)
                {
                    if (curWordW > minW) minW = curWordW;
                    curWordW = 0f;
                }
                else
                {
                    curWordW += a.Advance;
                }
            }
            if (curWordW > minW) minW = curWordW;
            if (curLineW > maxW) maxW = curLineW;
            intrinsicWidths = new PortableTextIntrinsicWidths(minW, maxW);
        }

        // Step 3: Line breaking (hard breaks + word-boundary wrapping + emergency break) & placement.
        float defaultFaceLineHeight = ComputeLineHeight(parsedFaces.Count > 0 ? parsedFaces[0] : null, defaultEm, defaultEm * 1.2f);
        float defaultAscent = ComputeAscent(parsedFaces.Count > 0 ? parsedFaces[0] : null, defaultEm);

        return LayoutAtoms(
            rawGlyphs.ToArray(),
            startAtomIndex: 0,
            fallbackInputStart: 0,
            textLength: text.Length,
            in request,
            maxWidth,
            bidi,
            fontList.ToArray(),
            defaultFaceLineHeight,
            defaultAscent,
            explicitLineHeight,
            intrinsicWidths,
            isInline);
    }

    private ShapedAtomsEntry BuildSingleStyleAtoms(
        ReadOnlySpan<char> text,
        PortableTextFont? font,
        float emSize,
        float styleAscent,
        float styleDescent)
    {
        ParsedSfntFace? face = font is not null ? GetOrParseFace(font) : null;
        PortableTextFont[] fonts = font is not null ? [font] : [];
        float defaultAscent = ComputeAscent(face, emSize);
        float defaultFaceLineHeight = ComputeLineHeight(face, emSize, emSize * 1.2f);
        float ascent = !float.IsNaN(styleAscent) ? styleAscent : defaultAscent;
        float descent = !float.IsNaN(styleDescent) ? styleDescent : ComputeDescent(face, emSize);
        float atomLineHeight = ComputeLineHeight(face, emSize, ascent + descent);

        ShapedAtom[] atoms = text.Length == 0 ? [] : new ShapedAtom[text.Length];
        int count = 0;
        int pos = 0;
        bool hasNewline = false;
        float totalAdvance = 0f;
        float minW = 0f;
        float maxW = 0f;
        float curLineW = 0f;
        float curWordW = 0f;

        while (pos < text.Length)
        {
            int clusterStart = pos;
            int codePoint;
            char ch = text[pos];
            if (char.IsHighSurrogate(ch) && pos + 1 < text.Length && char.IsLowSurrogate(text[pos + 1]))
            {
                codePoint = char.ConvertToUtf32(ch, text[pos + 1]);
                pos += 2;
            }
            else
            {
                codePoint = ch;
                pos += 1;
            }

            if (codePoint == '\r' && pos < text.Length && text[pos] == '\n')
            {
                pos++;
            }

            int clusterEnd = pos;
            bool isNewline = codePoint is '\r' or '\n';
            if (isNewline)
            {
                hasNewline = true;
                if (curWordW > minW) minW = curWordW;
                if (curLineW > maxW) maxW = curLineW;
                curWordW = 0f;
                curLineW = 0f;
                atoms[count++] = new ShapedAtom
                {
                    GlyphId = 0u,
                    Cluster = clusterStart,
                    ClusterEnd = clusterEnd,
                    Advance = 0f,
                    FontIndex = 0u,
                    Ascent = ascent,
                    Descent = descent,
                    LineHeight = atomLineHeight,
                    IsNewline = true,
                    IsWhitespace = true,
                };
                continue;
            }

            bool isTab = codePoint == '\t';
            uint glyphId = 0u;
            float advance;
            if (isTab)
            {
                advance = emSize * 2f;
            }
            else if (face is not null)
            {
                glyphId = face.MapCodePoint(codePoint);
                advance = face.GetAdvance(glyphId, emSize);
            }
            else
            {
                glyphId = (uint)Math.Clamp(codePoint, 0, ushort.MaxValue);
                advance = codePoint == ' ' ? emSize * 0.30f : emSize * 0.56f;
            }

            bool isWs = codePoint == ' ' || isTab;
            totalAdvance += advance;
            curLineW += advance;
            if (isWs)
            {
                if (curWordW > minW) minW = curWordW;
                curWordW = 0f;
            }
            else
            {
                curWordW += advance;
            }

            atoms[count++] = new ShapedAtom
            {
                GlyphId = glyphId,
                Cluster = clusterStart,
                ClusterEnd = clusterEnd,
                Advance = advance,
                FontIndex = 0u,
                Ascent = ascent,
                Descent = descent,
                LineHeight = atomLineHeight,
                IsWhitespace = isWs,
                IsTab = isTab,
            };
        }

        if (curWordW > minW) minW = curWordW;
        if (curLineW > maxW) maxW = curLineW;

        if (count != atoms.Length)
        {
            Array.Resize(ref atoms, count);
        }

        return new ShapedAtomsEntry(
            atoms,
            fonts,
            new PortableTextIntrinsicWidths(minW, maxW),
            defaultFaceLineHeight,
            defaultAscent,
            totalAdvance,
            hasNewline);
    }

    private static FerroShapedParagraph LayoutAtoms(
        ShapedAtom[] rawGlyphs,
        int startAtomIndex,
        int fallbackInputStart,
        int textLength,
        in PortableTextParagraphRequest request,
        float maxWidth,
        sbyte bidi,
        PortableTextFont[] fonts,
        float defaultFaceLineHeight,
        float defaultAscent,
        float explicitLineHeight,
        PortableTextIntrinsicWidths? intrinsicWidths,
        bool isInline,
        bool knownHasNewline = true,
        float knownTotalAdvance = float.PositiveInfinity)
    {
        // Fast single-line unwrapped path: zero List<T> / ToArray() intermediate allocations.
        if (startAtomIndex == 0 &&
            !knownHasNewline &&
            knownTotalAdvance <= maxWidth &&
            request.Alignment == PortableTextAlignment.Left &&
            request.IncrementalTab <= 0f &&
            rawGlyphs.Length > 0)
        {
            float maxAsc = defaultAscent;
            float maxDesc = defaultFaceLineHeight - defaultAscent;
            float maxAtomLh = defaultFaceLineHeight;
            int lastNonWs = rawGlyphs.Length - 1;
            while (lastNonWs >= 0 && rawGlyphs[lastNonWs].IsWhitespace && !rawGlyphs[lastNonWs].IsTab)
            {
                lastNonWs--;
            }

            float visibleWidth = 0f;
            float penX = 0f;
            for (int i = 0; i < rawGlyphs.Length; i++)
            {
                ref readonly ShapedAtom a = ref rawGlyphs[i];
                if (a.Ascent > maxAsc) maxAsc = a.Ascent;
                if (a.Descent > maxDesc) maxDesc = a.Descent;
                if (a.LineHeight > maxAtomLh) maxAtomLh = a.LineHeight;
                penX += a.Advance;
                if (i <= lastNonWs) visibleWidth = penX;
            }

            float lineH = explicitLineHeight > 0f ? explicitLineHeight : MathF.Max(maxAtomLh, maxAsc + maxDesc);
            float baselineOffset = maxAsc;
            var exactGlyphs = new PortableTextGlyph[rawGlyphs.Length];
            float cursorX = 0f;
            for (int i = 0; i < rawGlyphs.Length; i++)
            {
                ref readonly ShapedAtom a = ref rawGlyphs[i];
                exactGlyphs[i] = new PortableTextGlyph(
                    GlyphId: a.GlyphId,
                    Cluster: a.Cluster,
                    ClusterEnd: a.ClusterEnd,
                    X: cursorX,
                    Y: baselineOffset,
                    Advance: a.Advance,
                    BidiLevel: bidi,
                    FontIndex: a.FontIndex,
                    IsTab: a.IsTab,
                    IsCollapseSymbol: false);
                cursorX += a.Advance;
            }

            var exactLines = new PortableTextLineInfo[]
            {
                new(
                    GlyphStart: 0,
                    GlyphCount: rawGlyphs.Length,
                    InputStart: rawGlyphs[0].Cluster,
                    InputEnd: rawGlyphs[^1].ClusterEnd,
                    Width: visibleWidth,
                    Y: 0f,
                    Height: lineH),
            };
            var exactBaselines = new float[] { baselineOffset };
            return new FerroShapedParagraph(
                exactGlyphs,
                exactLines,
                exactBaselines,
                fonts,
                intrinsicWidths,
                [],
                collapsedRange: null,
                reflowState: new ReflowState(
                    rawGlyphs,
                    textLength,
                    request,
                    bidi,
                    defaultFaceLineHeight,
                    defaultAscent,
                    explicitLineHeight,
                    isInline));
        }

        var outGlyphs = new List<PortableTextGlyph>(Math.Max(0, rawGlyphs.Length - startAtomIndex));
        var outLines = new List<PortableTextLineInfo>(4);
        var outBaselines = new List<float>(4);
        var outInlineObjects = isInline ? new List<PortableTextInlineObjectPlacement>() : null;

        float currentY = 0f;
        int atomIdx = startAtomIndex;

        if (atomIdx >= rawGlyphs.Length)
        {
            float lh = explicitLineHeight > 0f ? explicitLineHeight : defaultFaceLineHeight;
            outLines.Add(new PortableTextLineInfo(0, 0, fallbackInputStart, fallbackInputStart, 0f, 0f, lh));
            outBaselines.Add(defaultAscent);
        }
        else
        {
            bool lastWasNewline = false;
            while (atomIdx < rawGlyphs.Length)
            {
                int lineStart = atomIdx;
                int lineEnd = atomIdx;
                int lastBreakIdx = -1;
                float lineWidth = 0f;
                float widthAtBreak = 0f;
                bool hitHardBreak = false;

                while (atomIdx < rawGlyphs.Length)
                {
                    ShapedAtom atom = rawGlyphs[atomIdx];
                    if (atom.IsNewline)
                    {
                        lineEnd = atomIdx;
                        atomIdx++;
                        hitHardBreak = true;
                        lastWasNewline = true;
                        break;
                    }

                    lastWasNewline = false;
                    float adv = atom.IsTab && request.IncrementalTab > 0f
                        ? ComputeTabAdvance(lineWidth, request.IncrementalTab, request.TabOrigin)
                        : atom.Advance;

                    if (float.IsFinite(maxWidth) && lineWidth + adv > maxWidth && atomIdx > lineStart && !atom.IsWhitespace)
                    {
                        if (lastBreakIdx > lineStart)
                        {
                            lineEnd = lastBreakIdx;
                            lineWidth = widthAtBreak;
                            atomIdx = lastBreakIdx;
                            break;
                        }
                        else if (request.Wrapping == PortableTextWrapping.Emergency)
                        {
                            lineEnd = atomIdx;
                            break;
                        }
                    }

                    lineWidth += adv;
                    atomIdx++;
                    lineEnd = atomIdx;

                    if (atom.IsWhitespace)
                    {
                        lastBreakIdx = atomIdx;
                        widthAtBreak = lineWidth;
                    }
                }

                // Compute line height, baseline, and visible (trimmed-trailing-space) width for alignment.
                float maxAsc = defaultAscent;
                float maxDesc = defaultFaceLineHeight - defaultAscent;
                float maxAtomLh = defaultFaceLineHeight;
                float visibleWidth = 0f;
                int lastNonWs = lineEnd - 1;
                while (lastNonWs >= lineStart && rawGlyphs[lastNonWs].IsWhitespace && !rawGlyphs[lastNonWs].IsTab)
                {
                    lastNonWs--;
                }

                float penX = 0f;
                for (int i = lineStart; i < lineEnd; i++)
                {
                    ShapedAtom a = rawGlyphs[i];
                    if (a.Ascent > maxAsc) maxAsc = a.Ascent;
                    if (a.Descent > maxDesc) maxDesc = a.Descent;
                    if (a.LineHeight > maxAtomLh) maxAtomLh = a.LineHeight;
                    float adv = a.IsTab && request.IncrementalTab > 0f
                        ? ComputeTabAdvance(penX, request.IncrementalTab, request.TabOrigin)
                        : a.Advance;
                    penX += adv;
                    if (i <= lastNonWs)
                    {
                        visibleWidth = penX;
                    }
                }

                float lineH = explicitLineHeight > 0f
                    ? explicitLineHeight
                    : MathF.Max(maxAtomLh, maxAsc + maxDesc);
                float baselineOffset = maxAsc;

                // Horizontal alignment offset.
                float alignOffset = 0f;
                float extraSpacePerGap = 0f;
                if (float.IsFinite(maxWidth) && visibleWidth < maxWidth)
                {
                    switch (request.Alignment)
                    {
                        case PortableTextAlignment.Center:
                            alignOffset = (maxWidth - visibleWidth) * 0.5f;
                            break;
                        case PortableTextAlignment.Right:
                            alignOffset = maxWidth - visibleWidth;
                            break;
                        case PortableTextAlignment.Justify when !hitHardBreak && atomIdx < rawGlyphs.Length:
                        {
                            int gaps = 0;
                            for (int i = lineStart; i <= lastNonWs; i++)
                            {
                                if (rawGlyphs[i].IsWhitespace && !rawGlyphs[i].IsTab) gaps++;
                            }
                            if (gaps > 0)
                            {
                                extraSpacePerGap = (maxWidth - visibleWidth) / gaps;
                                visibleWidth = maxWidth;
                            }
                            break;
                        }
                    }
                }

                int glyphStart = outGlyphs.Count;
                int lineIndex = outLines.Count;
                float cursorX = alignOffset;
                for (int i = lineStart; i < lineEnd; i++)
                {
                    ShapedAtom a = rawGlyphs[i];
                    float adv = a.IsTab && request.IncrementalTab > 0f
                        ? ComputeTabAdvance(cursorX - alignOffset, request.IncrementalTab, request.TabOrigin)
                        : a.Advance;
                    if (extraSpacePerGap > 0f && a.IsWhitespace && !a.IsTab && i <= lastNonWs)
                    {
                        adv += extraSpacePerGap;
                    }

                    int glyphIdx = outGlyphs.Count;
                    outGlyphs.Add(new PortableTextGlyph(
                        GlyphId: a.GlyphId,
                        Cluster: a.Cluster,
                        ClusterEnd: a.ClusterEnd,
                        X: cursorX,
                        Y: currentY + baselineOffset,
                        Advance: adv,
                        BidiLevel: bidi,
                        FontIndex: a.FontIndex,
                        IsTab: a.IsTab,
                        IsCollapseSymbol: false)
                    {
                        IsInlineObject = a.IsInlineObject,
                    });

                    if (a.IsInlineObject && outInlineObjects is not null)
                    {
                        float objH = MathF.Max(0f, a.Ascent + a.Descent);
                        outInlineObjects.Add(new PortableTextInlineObjectPlacement(
                            InputPosition: a.Cluster,
                            GlyphIndex: glyphIdx,
                            LineIndex: lineIndex,
                            X: cursorX,
                            Y: currentY + MathF.Max(0f, baselineOffset - a.Ascent),
                            Width: adv,
                            Height: objH));
                    }

                    cursorX += adv;
                }

                int inputStart = rawGlyphs[lineStart].Cluster;
                int inputEnd = hitHardBreak
                    ? rawGlyphs[atomIdx - 1].ClusterEnd
                    : (lineEnd > lineStart ? rawGlyphs[lineEnd - 1].ClusterEnd : inputStart);

                outLines.Add(new PortableTextLineInfo(
                    GlyphStart: glyphStart,
                    GlyphCount: outGlyphs.Count - glyphStart,
                    InputStart: inputStart,
                    InputEnd: inputEnd,
                    Width: visibleWidth,
                    Y: currentY,
                    Height: lineH));
                outBaselines.Add(baselineOffset);
                currentY += lineH;
            }

            if (lastWasNewline)
            {
                float lh = explicitLineHeight > 0f ? explicitLineHeight : defaultFaceLineHeight;
                outLines.Add(new PortableTextLineInfo(outGlyphs.Count, 0, textLength, textLength, 0f, currentY, lh));
                outBaselines.Add(defaultAscent);
            }
        }

        return new FerroShapedParagraph(
            outGlyphs.ToArray(),
            outLines.ToArray(),
            outBaselines.ToArray(),
            fonts,
            intrinsicWidths,
            outInlineObjects?.ToArray() ?? [],
            collapsedRange: null,
            reflowState: new ReflowState(
                rawGlyphs,
                textLength,
                request,
                bidi,
                defaultFaceLineHeight,
                defaultAscent,
                explicitLineHeight,
                isInline));
    }

    private static float ComputeTabAdvance(float currentX, float tabSize, float tabOrigin)
    {
        float rel = currentX - tabOrigin;
        float nextStop = (MathF.Floor(rel / tabSize) + 1f) * tabSize;
        float adv = (tabOrigin + nextStop) - currentX;
        return adv > 0.001f ? adv : tabSize;
    }

    private static float ComputeAscent(ParsedSfntFace? face, float emSize)
        => face is { UnitsPerEm: > 0, Ascender: > 0 }
            ? emSize * face.Ascender / face.UnitsPerEm
            : emSize * 0.8f;

    private static float ComputeDescent(ParsedSfntFace? face, float emSize)
        => face is { UnitsPerEm: > 0 }
            ? emSize * Math.Abs(face.Descender) / face.UnitsPerEm
            : emSize * 0.2f;

    private static float ComputeLineHeight(ParsedSfntFace? face, float emSize, float fallback)
    {
        if (face is { UnitsPerEm: > 0 })
        {
            float natural = emSize * (face.Ascender - face.Descender + Math.Max(0, (int)face.LineGap)) / face.UnitsPerEm;
            if (natural > emSize * 0.5f) return natural;
        }
        return MathF.Max(fallback, emSize * 1.15f);
    }

    private ParsedSfntFace? GetOrParseFace(PortableTextFont font)
    {
        if (font.Data.IsEmpty) return null;
        return _faceCache.GetValue(font, static f => ParsedSfntFace.Parse(f.Data.Span, f.FaceIndex, f.UnitsPerEm));
    }

    private struct ShapedAtom
    {
        public uint GlyphId;
        public int Cluster;
        public int ClusterEnd;
        public float Advance;
        public uint FontIndex;
        public float Ascent;
        public float Descent;
        public float LineHeight;
        public bool IsWhitespace;
        public bool IsNewline;
        public bool IsTab;
        public bool IsInlineObject;
    }

    /// <summary>
    /// Compact parsed TrueType/OpenType face holding <c>head</c>/<c>hhea</c>/<c>hmtx</c>/<c>cmap</c>
    /// (Format 4 + Format 12) for fast O(log N) glyph ID and exact advance lookups.
    /// </summary>
    internal sealed class ParsedSfntFace
    {
        private readonly ushort[] _advanceWidths;
        private readonly ushort _lastAdvance;
        private readonly CmapFormat4? _cmap4;
        private readonly CmapFormat12? _cmap12;
        private readonly uint[] _asciiGlyphIds;
        private readonly float _invUnitsPerEm;

        public ushort UnitsPerEm { get; }
        public short Ascender { get; }
        public short Descender { get; }
        public short LineGap { get; }

        private ParsedSfntFace(
            ushort unitsPerEm,
            short ascender,
            short descender,
            short lineGap,
            ushort[] advanceWidths,
            ushort lastAdvance,
            CmapFormat4? cmap4,
            CmapFormat12? cmap12)
        {
            UnitsPerEm = unitsPerEm > 0 ? unitsPerEm : (ushort)1000;
            _invUnitsPerEm = 1.0f / UnitsPerEm;
            Ascender = ascender;
            Descender = descender;
            LineGap = lineGap;
            _advanceWidths = advanceWidths;
            _lastAdvance = lastAdvance;
            _cmap4 = cmap4;
            _cmap12 = cmap12;
            _asciiGlyphIds = new uint[128];
            for (int c = 0; c < 128; c++)
            {
                uint gid = 0u;
                if (cmap12 is not null) gid = cmap12.Lookup(c);
                if (gid == 0u && cmap4 is not null) gid = cmap4.Lookup((ushort)c);
                _asciiGlyphIds[c] = gid;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint MapCodePoint(int codePoint)
        {
            if ((uint)codePoint < 128u)
            {
                return _asciiGlyphIds[codePoint];
            }
            if (_cmap12 is not null)
            {
                uint gid = _cmap12.Lookup(codePoint);
                if (gid != 0u) return gid;
            }
            if (_cmap4 is not null && codePoint <= 0xFFFF)
            {
                return _cmap4.Lookup((ushort)codePoint);
            }
            return 0u;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float GetAdvance(uint glyphId, float emSize)
        {
            ushort advUnits = glyphId < (uint)_advanceWidths.Length
                ? _advanceWidths[glyphId]
                : _lastAdvance;
            return emSize * advUnits * _invUnitsPerEm;
        }

        public static ParsedSfntFace Parse(ReadOnlySpan<byte> data, uint faceIndex, ushort hintUpm)
        {
            int sfntOffset = 0;
            if (data.Length >= 12 &&
                data[0] == (byte)'t' && data[1] == (byte)'t' && data[2] == (byte)'c' && data[3] == (byte)'f')
            {
                uint numFonts = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
                uint idx = faceIndex < numFonts ? faceIndex : 0u;
                int offsetPos = 12 + (int)idx * 4;
                if (offsetPos + 4 <= data.Length)
                {
                    sfntOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offsetPos, 4));
                }
            }

            ushort upm = hintUpm > 0 ? hintUpm : (ushort)1000;
            short asc = (short)(upm * 4 / 5);
            short desc = (short)-(upm / 5);
            short gap = 0;
            int numHMetrics = 0;
            int headOff = -1, hheaOff = -1, hmtxOff = -1, hmtxLen = 0, cmapOff = -1, cmapLen = 0;

            if (sfntOffset >= 0 && sfntOffset + 12 <= data.Length)
            {
                ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(sfntOffset + 4, 2));
                int dirStart = sfntOffset + 12;
                for (int i = 0; i < numTables; i++)
                {
                    int entry = dirStart + i * 16;
                    if (entry + 16 > data.Length) break;
                    uint tag = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entry, 4));
                    int off = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entry + 8, 4));
                    int len = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entry + 12, 4));
                    if (off < 0 || len < 0 || off + len > data.Length) continue;

                    switch (tag)
                    {
                        case 0x68656164: headOff = off; break; // 'head'
                        case 0x68686561: hheaOff = off; break; // 'hhea'
                        case 0x686D7478: hmtxOff = off; hmtxLen = len; break; // 'hmtx'
                        case 0x636D6170: cmapOff = off; cmapLen = len; break; // 'cmap'
                    }
                }
            }

            if (headOff >= 0 && headOff + 20 <= data.Length)
            {
                ushort parsedUpm = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(headOff + 18, 2));
                if (parsedUpm > 0) upm = parsedUpm;
            }

            if (hheaOff >= 0 && hheaOff + 36 <= data.Length)
            {
                asc = BinaryPrimitives.ReadInt16BigEndian(data.Slice(hheaOff + 4, 2));
                desc = BinaryPrimitives.ReadInt16BigEndian(data.Slice(hheaOff + 6, 2));
                gap = BinaryPrimitives.ReadInt16BigEndian(data.Slice(hheaOff + 8, 2));
                numHMetrics = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(hheaOff + 34, 2));
            }

            ushort[] advances = [];
            ushort lastAdv = (ushort)(upm * 55 / 100);
            if (hmtxOff >= 0 && numHMetrics > 0)
            {
                int safeCount = Math.Min(numHMetrics, hmtxLen / 4);
                advances = new ushort[safeCount];
                for (int i = 0; i < safeCount; i++)
                {
                    advances[i] = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(hmtxOff + i * 4, 2));
                }
                if (safeCount > 0) lastAdv = advances[^1];
            }

            CmapFormat4? cmap4 = null;
            CmapFormat12? cmap12 = null;
            if (cmapOff >= 0 && cmapLen >= 4)
            {
                ushort numSubtables = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(cmapOff + 2, 2));
                int best4Off = -1, best12Off = -1;
                for (int i = 0; i < numSubtables; i++)
                {
                    int rec = cmapOff + 4 + i * 8;
                    if (rec + 8 > cmapOff + cmapLen) break;
                    ushort platformId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(rec, 2));
                    ushort encodingId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(rec + 2, 2));
                    int subOff = cmapOff + (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(rec + 4, 4));
                    if (subOff < cmapOff || subOff + 4 > data.Length) continue;
                    ushort format = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(subOff, 2));
                    bool isUnicode = platformId == 0 || (platformId == 3 && encodingId is 1 or 10);
                    if (format == 12 && (isUnicode || best12Off < 0))
                    {
                        best12Off = subOff;
                    }
                    else if (format == 4 && (isUnicode || best4Off < 0))
                    {
                        best4Off = subOff;
                    }
                }

                if (best12Off >= 0) cmap12 = CmapFormat12.Parse(data[best12Off..]);
                if (best4Off >= 0) cmap4 = CmapFormat4.Parse(data[best4Off..]);
            }

            return new ParsedSfntFace(upm, asc, desc, gap, advances, lastAdv, cmap4, cmap12);
        }

        private sealed class CmapFormat4(
            ushort[] endCodes,
            ushort[] startCodes,
            short[] idDeltas,
            ushort[] idRangeOffsets,
            ushort[] glyphIdArray)
        {
            public uint Lookup(ushort code)
            {
                int lo = 0, hi = endCodes.Length - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (code > endCodes[mid]) lo = mid + 1;
                    else if (code < startCodes[mid]) hi = mid - 1;
                    else
                    {
                        ushort rangeOff = idRangeOffsets[mid];
                        if (rangeOff == 0)
                        {
                            return (ushort)(code + idDeltas[mid]);
                        }

                        int wordsFromRangeEntry = (rangeOff >> 1) + (code - startCodes[mid]);
                        int glyphIdx = wordsFromRangeEntry - (idRangeOffsets.Length - mid);
                        if ((uint)glyphIdx < (uint)glyphIdArray.Length)
                        {
                            ushort g = glyphIdArray[glyphIdx];
                            return g == 0 ? 0u : (ushort)(g + idDeltas[mid]);
                        }
                        return 0u;
                    }
                }
                return 0u;
            }

            public static CmapFormat4? Parse(ReadOnlySpan<byte> sub)
            {
                if (sub.Length < 14) return null;
                int length = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
                if (length < 14 || length > sub.Length) length = sub.Length;
                int segCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6, 2)) >> 1;
                if (segCount <= 0) return null;

                int endOff = 14;
                int startOff = endOff + segCount * 2 + 2;
                int deltaOff = startOff + segCount * 2;
                int rangeOff = deltaOff + segCount * 2;
                int glyphArrOff = rangeOff + segCount * 2;
                if (glyphArrOff > length) return null;

                var endCodes = new ushort[segCount];
                var startCodes = new ushort[segCount];
                var idDeltas = new short[segCount];
                var idRangeOffsets = new ushort[segCount];
                for (int i = 0; i < segCount; i++)
                {
                    endCodes[i] = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(endOff + i * 2, 2));
                    startCodes[i] = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(startOff + i * 2, 2));
                    idDeltas[i] = BinaryPrimitives.ReadInt16BigEndian(sub.Slice(deltaOff + i * 2, 2));
                    idRangeOffsets[i] = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(rangeOff + i * 2, 2));
                }

                int glyphWords = Math.Max(0, (length - glyphArrOff) >> 1);
                var glyphIds = new ushort[glyphWords];
                for (int i = 0; i < glyphWords; i++)
                {
                    glyphIds[i] = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(glyphArrOff + i * 2, 2));
                }

                return new CmapFormat4(endCodes, startCodes, idDeltas, idRangeOffsets, glyphIds);
            }
        }

        private sealed class CmapFormat12(uint[] starts, uint[] ends, uint[] startGlyphs)
        {
            public uint Lookup(int code)
            {
                uint c = (uint)code;
                int lo = 0, hi = starts.Length - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (c < starts[mid]) hi = mid - 1;
                    else if (c > ends[mid]) lo = mid + 1;
                    else return startGlyphs[mid] + (c - starts[mid]);
                }
                return 0u;
            }

            public static CmapFormat12? Parse(ReadOnlySpan<byte> sub)
            {
                if (sub.Length < 16) return null;
                uint numGroups = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(12, 4));
                int safeGroups = (int)Math.Min(numGroups, (uint)((sub.Length - 16) / 12));
                if (safeGroups <= 0) return null;

                var starts = new uint[safeGroups];
                var ends = new uint[safeGroups];
                var startGlyphs = new uint[safeGroups];
                for (int i = 0; i < safeGroups; i++)
                {
                    int off = 16 + i * 12;
                    starts[i] = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(off, 4));
                    ends[i] = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(off + 4, 4));
                    startGlyphs[i] = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(off + 8, 4));
                }

                return new CmapFormat12(starts, ends, startGlyphs);
            }
        }
    }

    private sealed class ReflowState(
        ShapedAtom[] rawAtoms,
        int textLength,
        PortableTextParagraphRequest request,
        sbyte bidi,
        float defaultFaceLineHeight,
        float defaultAscent,
        float explicitLineHeight,
        bool isInline)
    {
        public ShapedAtom[] RawAtoms { get; } = rawAtoms;
        public int TextLength { get; } = textLength;
        public PortableTextParagraphRequest Request { get; } = request;
        public sbyte Bidi { get; } = bidi;
        public float DefaultFaceLineHeight { get; } = defaultFaceLineHeight;
        public float DefaultAscent { get; } = defaultAscent;
        public float ExplicitLineHeight { get; } = explicitLineHeight;
        public bool IsInline { get; } = isInline;
    }

    private sealed class FerroShapedParagraph(
        PortableTextGlyph[] glyphs,
        PortableTextLineInfo[] lines,
        float[] baselines,
        PortableTextFont[] fonts,
        PortableTextIntrinsicWidths? intrinsicWidths,
        PortableTextInlineObjectPlacement[] inlineObjects,
        PortableTextCollapsedRange? collapsedRange,
        ReflowState? reflowState) : IPortableInlineTextParagraph, IPortableReflowTextParagraph
    {
        public IPortableTextParagraph Reflow(int inputStart, float maximumWidth)
        {
            if (reflowState is null)
            {
                throw new InvalidOperationException("Reflow state is unavailable.");
            }

            float reflowMaxW = float.IsFinite(maximumWidth) && maximumWidth > 0f
                ? maximumWidth
                : float.PositiveInfinity;
            ShapedAtom[] atoms = reflowState.RawAtoms;
            int startIdx = atoms.Length;
            for (int i = 0; i < atoms.Length; i++)
            {
                if (atoms[i].Cluster >= inputStart)
                {
                    startIdx = i;
                    break;
                }
            }

            PortableTextParagraphRequest req = reflowState.Request;
            return LayoutAtoms(
                atoms,
                startIdx,
                inputStart,
                reflowState.TextLength,
                in req,
                reflowMaxW,
                reflowState.Bidi,
                fonts,
                reflowState.DefaultFaceLineHeight,
                reflowState.DefaultAscent,
                reflowState.ExplicitLineHeight,
                intrinsicWidths,
                reflowState.IsInline);
        }
        public PortableTextCollapsedRange? CollapsedRange => collapsedRange;

        public PortableTextIntrinsicWidths? IntrinsicWidths => intrinsicWidths;

        public object? NativeFont => fonts.Length > 0 ? fonts[0] : null;

        public object? GetNativeFont(uint fontIndex)
            => fontIndex < (uint)fonts.Length
                ? fonts[fontIndex]
                : throw new ArgumentOutOfRangeException(nameof(fontIndex));

        public ReadOnlyMemory<PortableTextGlyph> Glyphs => glyphs;

        public ReadOnlyMemory<PortableTextLineInfo> Lines => lines;

        public ReadOnlyMemory<PortableTextInlineObjectPlacement> InlineObjects => inlineObjects;

        public float GetBaselineOffset(int lineIndex)
            => (uint)lineIndex < (uint)baselines.Length ? baselines[lineIndex] : 0f;

        public IPortableTextParagraph Collapse(in PortableTextCollapseRequest request)
        {
            if ((uint)request.LineIndex >= (uint)lines.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }

            PortableTextLineInfo line = lines[request.LineIndex];
            float available = MathF.Max(0f, request.Width - request.SymbolWidth);
            int keepCount = 0;
            float accW = 0f;
            for (int i = 0; i < line.GlyphCount; i++)
            {
                PortableTextGlyph g = glyphs[line.GlyphStart + i];
                if (accW + g.Advance > available)
                {
                    break;
                }
                accW += g.Advance;
                keepCount++;
            }

            if (request.Trimming == PortableTextTrimming.Word && keepCount > 0 && keepCount < line.GlyphCount)
            {
                int wordCut = keepCount;
                while (wordCut > 0 && glyphs[line.GlyphStart + wordCut - 1].GlyphId != 0)
                {
                    // Walk back to a whitespace cluster boundary if one exists.
                    if (glyphs[line.GlyphStart + wordCut - 1].IsTab)
                    {
                        break;
                    }
                    wordCut--;
                }
                if (wordCut > 0)
                {
                    keepCount = wordCut;
                    accW = glyphs[line.GlyphStart + keepCount - 1].X + glyphs[line.GlyphStart + keepCount - 1].Advance;
                }
            }

            int collapsedStart = keepCount < line.GlyphCount
                ? glyphs[line.GlyphStart + keepCount].Cluster
                : line.InputEnd;
            int collapsedEnd = line.InputEnd;

            var newGlyphs = new List<PortableTextGlyph>(glyphs.Length);
            var newLines = (PortableTextLineInfo[])lines.Clone();
            int symbolIdx = -1;

            for (int li = 0; li < lines.Length; li++)
            {
                PortableTextLineInfo srcLine = lines[li];
                int newStart = newGlyphs.Count;
                if (li == request.LineIndex)
                {
                    for (int i = 0; i < keepCount; i++)
                    {
                        newGlyphs.Add(glyphs[srcLine.GlyphStart + i]);
                    }
                    symbolIdx = newGlyphs.Count;
                    newGlyphs.Add(new PortableTextGlyph(
                        GlyphId: 0u,
                        Cluster: collapsedStart,
                        ClusterEnd: collapsedEnd,
                        X: accW,
                        Y: srcLine.Y + baselines[li],
                        Advance: request.SymbolWidth,
                        BidiLevel: 0,
                        FontIndex: 0u,
                        IsTab: false,
                        IsCollapseSymbol: true));
                    newLines[li] = srcLine with
                    {
                        GlyphStart = newStart,
                        GlyphCount = keepCount + 1,
                        Width = accW + request.SymbolWidth,
                    };
                }
                else
                {
                    for (int i = 0; i < srcLine.GlyphCount; i++)
                    {
                        newGlyphs.Add(glyphs[srcLine.GlyphStart + i]);
                    }
                    newLines[li] = srcLine with { GlyphStart = newStart };
                }
            }

            return new FerroShapedParagraph(
                newGlyphs.ToArray(),
                newLines,
                baselines,
                fonts,
                intrinsicWidths,
                inlineObjects,
                new PortableTextCollapsedRange(request.LineIndex, collapsedStart, collapsedEnd, symbolIdx),
                reflowState);
        }

        public PortableTextHit HitTest(int lineIndex, float distance)
        {
            if ((uint)lineIndex >= (uint)lines.Length)
            {
                return new PortableTextHit(0, false);
            }

            PortableTextLineInfo line = lines[lineIndex];
            if (line.GlyphCount == 0)
            {
                return new PortableTextHit(line.InputStart, false);
            }

            if (distance <= glyphs[line.GlyphStart].X)
            {
                return new PortableTextHit(glyphs[line.GlyphStart].Cluster, false);
            }

            for (int i = 0; i < line.GlyphCount; i++)
            {
                PortableTextGlyph g = glyphs[line.GlyphStart + i];
                if (distance < g.X + g.Advance)
                {
                    bool trailing = distance >= g.X + g.Advance * 0.5f;
                    return new PortableTextHit(g.Cluster, trailing);
                }
            }

            PortableTextGlyph last = glyphs[line.GlyphStart + line.GlyphCount - 1];
            return new PortableTextHit(last.Cluster, true);
        }

        public float GetCaretDistance(int lineIndex, PortableTextHit hit)
        {
            if ((uint)lineIndex >= (uint)lines.Length)
            {
                return 0f;
            }

            PortableTextLineInfo line = lines[lineIndex];
            if (line.GlyphCount == 0)
            {
                return 0f;
            }

            for (int i = 0; i < line.GlyphCount; i++)
            {
                PortableTextGlyph g = glyphs[line.GlyphStart + i];
                if (hit.Position >= g.Cluster && hit.Position < g.ClusterEnd)
                {
                    return hit.Trailing ? g.X + g.Advance : g.X;
                }
                if (g.Cluster > hit.Position)
                {
                    return g.X;
                }
            }

            PortableTextGlyph last = glyphs[line.GlyphStart + line.GlyphCount - 1];
            return last.X + last.Advance;
        }

        public int GetNextLogicalCaret(int lineIndex, int position, bool previous)
        {
            if ((uint)lineIndex >= (uint)lines.Length)
            {
                return position;
            }

            PortableTextLineInfo line = lines[lineIndex];
            if (previous)
            {
                int prevPos = line.InputStart;
                for (int i = 0; i < line.GlyphCount; i++)
                {
                    PortableTextGlyph g = glyphs[line.GlyphStart + i];
                    if (g.Cluster < position) prevPos = g.Cluster;
                    else break;
                }
                return prevPos;
            }
            else
            {
                for (int i = 0; i < line.GlyphCount; i++)
                {
                    PortableTextGlyph g = glyphs[line.GlyphStart + i];
                    if (g.Cluster >= position) return g.ClusterEnd;
                }
                return line.InputEnd;
            }
        }

        public int GetSelection(int lineIndex, int start, int end, Span<PortableRect> rectangles)
        {
            if ((uint)lineIndex >= (uint)lines.Length || start >= end || rectangles.IsEmpty)
            {
                return 0;
            }

            PortableTextLineInfo line = lines[lineIndex];
            int clampedStart = Math.Max(start, line.InputStart);
            int clampedEnd = Math.Min(end, line.InputEnd);
            if (clampedStart >= clampedEnd)
            {
                return 0;
            }

            float left = GetCaretDistance(lineIndex, new PortableTextHit(clampedStart, false));
            float right = GetCaretDistance(lineIndex, new PortableTextHit(clampedEnd, false));
            if (right < left) (left, right) = (right, left);
            rectangles[0] = new PortableRect(left, line.Y, Math.Max(0f, right - left), line.Height);
            return 1;
        }
    }
}
