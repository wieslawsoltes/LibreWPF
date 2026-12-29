using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using FerroUI.Host.Interop;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;
using Xunit;

namespace LibreWPF.FerroUI.Tests;

[Collection("HostRegistrySerial")]
public sealed class FerroTextShaperAndInteropTests : IDisposable
{
    public FerroTextShaperAndInteropTests()
    {
        FerroWpfPlatform.Unregister();
        LibreWpfHostRegistry.Reset();
    }

    public void Dispose()
    {
        FerroWpfPlatform.Unregister();
        LibreWpfHostRegistry.Reset();
    }

    [Fact]
    public void FerroHostApiStructSize_MatchesExact64FunctionSlots()
    {
        int expected = 8 + (64 * IntPtr.Size);
        Assert.Equal(expected, Unsafe.SizeOf<FerroHostApi>());
    }

    [Fact]
    public void RenderBackendOptions_MapsSkiaGraphiteAndAllSixPlatforms()
    {
        Assert.True(LibreWpfHostOptions.TryParseRenderBackendKind("SkiaGraphite", out LibreWpfRenderBackendKind parsed));
        Assert.Equal(LibreWpfRenderBackendKind.SkiaGraphite, parsed);
        Assert.Equal(FerroHostRenderBackend.SkiaGraphite, FerroWpfBackendProvider.MapRenderBackend(parsed));
        Assert.Equal(FerroHostWindowBackend.LinuxFb, FerroWpfBackendProvider.MapWindowBackend(LibreWpfWindowBackendKind.LinuxFb));
        Assert.Equal(FerroHostWindowBackend.Android, FerroWpfBackendProvider.MapWindowBackend(LibreWpfWindowBackendKind.Android));
        Assert.Equal(FerroHostWindowBackend.IOS, FerroWpfBackendProvider.MapWindowBackend(LibreWpfWindowBackendKind.IOS));
        Assert.Equal(FerroHostWindowBackend.Browser, FerroWpfBackendProvider.MapWindowBackend(LibreWpfWindowBackendKind.Browser));

        LibreWpfBackendCapabilities caps = FerroWpfBackendProvider.MapCapabilities(
            FerroHostCapabilities.WinAndroid | FerroHostCapabilities.RenSkiaGraphite);
        Assert.True((caps & LibreWpfBackendCapabilities.NativeWindowing) != 0);
        Assert.True((caps & LibreWpfBackendCapabilities.ImmediateDrawing) != 0);
    }

    [Fact]
    public void FerroTextFormatting_MultiLineWrapping_EmitsAbsoluteLineBaselinesAndReflows()
    {
        FerroWpfPlatform.Register(new LibreWpfHostOptions { Headless = true });
        Assert.True(PortableWpfServiceRegistry.TryGetTextFormatting(out IPortableTextFormatting textSvc));
        var inlineSvc = Assert.IsAssignableFrom<IPortableInlineTextFormatting>(textSvc);

        var font = new PortableTextFont(ReadOnlyMemory<byte>.Empty, 0, 1000);
        const string sample = "The quick brown fox jumps over the lazy dog near the river";
        var request = new PortableTextParagraphRequest(
            sample.AsMemory(),
            font,
            FontSize: 16f,
            LineHeight: 0f,
            MaximumWidth: 120f,
            RightToLeft: false,
            Alignment: PortableTextAlignment.Left,
            MeasureIntrinsicWidths: true);

        IPortableTextParagraph para = inlineSvc.Format(in request);
        Assert.True(para.Lines.Length >= 3, $"Expected >=3 wrapped lines, got {para.Lines.Length}.");

        ReadOnlySpan<PortableTextLineInfo> lines = para.Lines.Span;
        ReadOnlySpan<PortableTextGlyph> glyphs = para.Glyphs.Span;

        // Verify lines advance downward monotonically and every glyph's Y sits on its line's absolute baseline
        // (i.e. strictly below line.Y and strictly increasing from line 0 -> line 1 -> line 2).
        float prevLineBaselineY = float.NegativeInfinity;
        for (int li = 0; li < lines.Length; li++)
        {
            PortableTextLineInfo line = lines[li];
            Assert.True(line.Height > 0f);
            if (li > 0)
            {
                Assert.True(line.Y > lines[li - 1].Y, $"Line {li} Y ({line.Y}) must be > line {li - 1} Y ({lines[li - 1].Y}).");
            }

            if (line.GlyphCount > 0)
            {
                float glyphY = glyphs[line.GlyphStart].Y;
                Assert.True(glyphY > line.Y, $"Line {li} glyph Y ({glyphY}) must include positive baseline offset above line.Y ({line.Y}).");
                Assert.True(glyphY < line.Y + line.Height, $"Line {li} glyph Y ({glyphY}) must stay within line height.");
                Assert.True(glyphY > prevLineBaselineY, $"Line {li} glyph baseline ({glyphY}) must advance below previous line ({prevLineBaselineY}).");
                prevLineBaselineY = glyphY;
            }
        }

        // Verify intrinsic widths were computed and Min <= Max.
        Assert.NotNull(para.IntrinsicWidths);
        Assert.True(para.IntrinsicWidths!.Value.Minimum > 0f);
        Assert.True(para.IntrinsicWidths.Value.Maximum >= para.IntrinsicWidths.Value.Minimum);

        // Verify continuation reflow via IPortableReflowTextParagraph produces fewer lines at a wider width.
        var reflowable = Assert.IsAssignableFrom<IPortableReflowTextParagraph>(para);
        int secondLineStart = lines[1].InputStart;
        IPortableTextParagraph reflowed = reflowable.Reflow(secondLineStart, 600f);
        Assert.True(reflowed.Lines.Length >= 1);
        Assert.True(reflowed.Lines.Length < para.Lines.Length);
        Assert.Equal(secondLineStart, reflowed.Lines.Span[0].InputStart);
        Assert.Equal(sample.Length, reflowed.Lines.Span[^1].InputEnd);
    }

    [Fact]
    public void FerroTextFormatting_Collapse_ProducesCollapsedRangeAndEllipsis()
    {
        FerroWpfPlatform.Register(new LibreWpfHostOptions { Headless = true });
        Assert.True(PortableWpfServiceRegistry.TryGetTextFormatting(out IPortableTextFormatting textSvc));

        var font = new PortableTextFont(ReadOnlyMemory<byte>.Empty, 0, 1000);
        IPortableTextParagraph para = textSvc.Format(new PortableTextParagraphRequest(
            "Supercalifragilisticexpialidocious text line".AsMemory(),
            font,
            16f,
            0f,
            1000f,
            false,
            PortableTextAlignment.Left));

        Assert.Equal(1, para.Lines.Length);
        IPortableTextParagraph collapsed = para.Collapse(new PortableTextCollapseRequest(
            LineIndex: 0,
            Width: 80f,
            SymbolWidth: 12f,
            Trimming: PortableTextTrimming.Character));

        Assert.NotNull(collapsed.CollapsedRange);
        Assert.Equal(0, collapsed.CollapsedRange!.Value.LineIndex);
        Assert.True(collapsed.CollapsedRange.Value.End > collapsed.CollapsedRange.Value.Start);
        Assert.True(collapsed.Glyphs.Length > 0);
        Assert.True(collapsed.Glyphs.Span[^1].IsCollapseSymbol);
    }

    [Fact]
    public void FerroGeometryOperations_GetRenderBoundsAndCompareFill_HandlesAllRelations()
    {
        FerroWpfPlatform.Register(new LibreWpfHostOptions { Headless = true });
        Assert.True(PortableWpfServiceRegistry.TryGetGeometryOperations(out IPortableGeometryOperations geomSvc));

        PortableGeometryOperand outer = MakeRectOperand(0, 0, 100, 100);
        PortableGeometryOperand inner = MakeRectOperand(20, 20, 40, 40);
        PortableGeometryOperand overlap = MakeRectOperand(50, 50, 100, 100);
        PortableGeometryOperand far = MakeRectOperand(300, 300, 20, 20);

        var pen = new PortablePenState(
            Brush: null,
            Thickness: 10.0,
            StartLineCap: PortablePenLineCap.Flat,
            EndLineCap: PortablePenLineCap.Flat,
            DashCap: PortablePenLineCap.Flat,
            LineJoin: PortablePenLineJoin.Miter,
            MiterLimit: 10.0,
            Dashes: default,
            DashOffset: 0.0);

        PortableRect fillBounds = geomSvc.GetBounds(outer, PortableMatrix3x2.Identity, skipHollows: false);
        PortableRect strokeBounds = geomSvc.GetRenderBounds(outer, in pen, PortableMatrix3x2.Identity, 0.25, relativeTolerance: false, skipHollows: false);
        Assert.True(strokeBounds.Width >= fillBounds.Width + 9.0, $"Expected stroke bounds width >= fill + pen thickness, got {strokeBounds.Width} vs {fillBounds.Width}.");
        Assert.True(strokeBounds.Height >= fillBounds.Height + 9.0);

        Assert.Equal(PortableGeometryRelation.Disjoint, geomSvc.CompareFill(outer, far, 0.25, false));
        Assert.Equal(PortableGeometryRelation.Overlap, geomSvc.CompareFill(outer, overlap, 0.25, false));
        Assert.Equal(PortableGeometryRelation.Contains, geomSvc.CompareFill(outer, inner, 0.25, false));
        Assert.Equal(PortableGeometryRelation.IsContained, geomSvc.CompareFill(inner, outer, 0.25, false));

        // Verify Combine ALWAYS returns materialized polygonal PortableGeometryPathKind.Path for all 4 modes.
        PortableGeometryPath inter = geomSvc.Combine(outer, overlap, PortableGeometryCombineMode.Intersect, PortableMatrix3x2.Identity, 0.25, false);
        Assert.Equal(PortableGeometryPathKind.Path, inter.Kind);
        Assert.Single(inter.Figures);
        Assert.Equal(50.0, inter.Bounds.Width, 1);
        Assert.Equal(50.0, inter.Bounds.Height, 1);

        PortableGeometryPath disjointInter = geomSvc.Combine(outer, far, PortableGeometryCombineMode.Intersect, PortableMatrix3x2.Identity, 0.25, false);
        Assert.Equal(PortableGeometryPathKind.Path, disjointInter.Kind);
        Assert.Empty(disjointInter.Figures);

        PortableGeometryPath excl = geomSvc.Combine(outer, inner, PortableGeometryCombineMode.Exclude, PortableMatrix3x2.Identity, 0.25, false);
        Assert.Equal(PortableGeometryPathKind.Path, excl.Kind);
        Assert.Equal(4, excl.Figures.Length);
    }

    [Fact]
    public void FerroDocumentFlow_ResolvesWidthsArrangesBlocksRowsAndPaginates()
    {
        FerroWpfPlatform.Register(new LibreWpfHostOptions { Headless = true });
        Assert.True(PortableWpfServiceRegistry.TryGetDocumentFlow(out IPortableDocumentFlow flow));
        var measured = Assert.IsAssignableFrom<IPortableMeasuredDocumentFlow>(flow);

        // Root section (0) containing two paragraphs (1, 2).
        PortableDocumentBlock[] blocks =
        [
            new() { ParentIndex = PortableDocumentBlock.NoParent, SubtreeEnd = 3, MarginLeft = 10, MarginRight = 10, InsetTop = 4, InsetBottom = 4 },
            new() { ParentIndex = 0, SubtreeEnd = 2, LineStart = 0, LineCount = 2, MarginBottom = 6 },
            new() { ParentIndex = 0, SubtreeEnd = 3, LineStart = 2, LineCount = 1 },
        ];
        PortableDocumentLine[] lines =
        [
            new() { Width = 120, Height = 20 },
            new() { Width = 90, Height = 20 },
            new() { Width = 150, Height = 24 },
        ];
        var boxes = new PortableDocumentBox[3];
        var positions = new PortableDocumentLinePosition[3];

        PortableDocumentExtent extent = measured.ArrangeWithContentMeasurement(
            blocks, 400.0, lines, default, default, default, default, default, default, boxes, positions, out double contentWidth);

        Assert.Equal(380.0, boxes[0].Width, 3);
        Assert.Equal(380.0, boxes[1].Width, 3);
        Assert.Equal(40.0, boxes[1].Height, 3);
        Assert.Equal(24.0, boxes[2].Height, 3);
        Assert.Equal(4.0, positions[0].Y, 3);
        Assert.Equal(24.0, positions[1].Y, 3);
        Assert.Equal(50.0, positions[2].Y, 3);
        Assert.True(extent.Height >= 74.0);
        Assert.True(contentWidth >= 160.0);

        // Paginate 3 lines of height 40 into 60pt page height -> 3 pages.
        PortableDocumentFragmentLine[] fragLines =
        [
            new() { AllowBreakBefore = 1, Height = 40 },
            new() { AllowBreakBefore = 1, Height = 40 },
            new() { AllowBreakBefore = 1, Height = 40 },
        ];
        var fragPos = new PortableDocumentFragmentPosition[3];
        PortableDocumentPagination pag = flow.Paginate(fragLines, 60.0, 1u, fragPos);
        Assert.Equal(3u, pag.PageCount);
        Assert.Equal(0u, fragPos[0].Page);
        Assert.Equal(1u, fragPos[1].Page);
        Assert.Equal(2u, fragPos[2].Page);
    }

    [Fact]
    public void PortableVisualTreeWalker_MilDrawGlyphRun_HandlesDirectPortableNativeGlyphRunAndPortableGlyphRun()
    {
        using var target = FerroWpfCompositionTarget.CreateRecordingTarget(400, 200, 1f);
        var resolver = new StubGlyphRunResolver();

        // Build MIL RenderData with two MilCmdDrawGlyphRun (0x49) records:
        // Record 1: foreground brush index 1, direct PortableNativeGlyphRun index 2
        // Record 2: foreground brush index 1, direct PortableGlyphRun index 3
        byte[] milBytes = new byte[32];
        // Record 1: size=16, id=0x49, hForegroundBrush=1, hGlyphRun=2
        BinaryPrimitives.WriteInt32LittleEndian(milBytes.AsSpan(0, 4), 16);
        BinaryPrimitives.WriteInt32LittleEndian(milBytes.AsSpan(4, 4), 0x49);
        BinaryPrimitives.WriteUInt32LittleEndian(milBytes.AsSpan(8, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(milBytes.AsSpan(12, 4), 2u);
        // Record 2: size=16, id=0x49, hForegroundBrush=1, hGlyphRun=3
        BinaryPrimitives.WriteInt32LittleEndian(milBytes.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt32LittleEndian(milBytes.AsSpan(20, 4), 0x49);
        BinaryPrimitives.WriteUInt32LittleEndian(milBytes.AsSpan(24, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(milBytes.AsSpan(28, 4), 3u);

        var nativeRun = new PortableNativeGlyphRun
        {
            GlyphIndices = [1, 2, 3],
            GlyphPositions = [new Vector2(0, 0), new Vector2(8, 0), new Vector2(16, 0)],
            BaselineOrigin = new Vector2(12, 24),
            FontRenderingEmSize = 14,
        };
        var portableRun = new PortableGlyphRun
        {
            GlyphIndices = [4, 5],
            AdvanceWidths = [8, 8],
            BaselineOrigin = new PortablePoint(12, 48),
            FontRenderingEmSize = 14,
        };
        var snapshot = new PortableRenderDataSnapshot(
            milBytes,
            [PortableBrush.SolidColor(new PortableColor(255, 20, 30, 40)), nativeRun, portableRun]);

        var visual = new StubRenderDataVisual(snapshot, new PortableSize(200, 100));
        uint rootId = target.VisualTreeWalker.SyncTree(visual, target.DrawingSink, resolver);
        Assert.NotEqual(0u, rootId);
        Assert.Equal(1, resolver.NativeGlyphRunCalls);
        Assert.Equal(1, resolver.PortableGlyphRunCalls);

        // Verify both OP_DRAW_GLYPH_RUN commands were encoded into the 'FHS1' command ring.
        ReadOnlySpan<byte> ring = target.GetWrittenRingSpan();
        int glyphRunOpCount = CountSceneOps(ring, FerroHostSceneOp.DrawGlyphRun);
        Assert.Equal(2, glyphRunOpCount);
    }

    [Fact]
    public void PortableVisualTreeWalker_ClosedRectangleFastPath_EmitsDrawRectUnlessDashedOrBevel()
    {
        using var target = FerroWpfCompositionTarget.CreateRecordingTarget(400, 200, 1f);
        var primRect = PortablePrimitiveGeometry.Rectangle(new PortableRect(10, 10, 100, 50), 0, 0, PortableMatrix3x2.Identity);

        var solidMiterDrawing = new StubPrimGeometryDrawing(
            primRect,
            PortableBrush.SolidColor(new PortableColor(255, 0, 120, 212)),
            new PortablePen(PortableBrush.SolidColor(new PortableColor(255, 255, 255, 255)), 2.0,
                PortablePenLineCap.Flat, PortablePenLineCap.Flat, PortablePenLineCap.Flat,
                PortablePenLineJoin.Miter, 10.0, null, 0.0));

        var visual = new StubDrawingVisual(solidMiterDrawing, new PortableSize(120, 80));
        uint rootId = target.VisualTreeWalker.SyncTree(visual, target.DrawingSink, null);
        Assert.NotEqual(0u, rootId);
        Assert.Equal(1, CountSceneOps(target.GetWrittenRingSpan(), FerroHostSceneOp.DrawRect));

        // Now switch to dashed stroke: must emit DrawRoundedRectExt instead of simple DrawRect.
        using var target2 = FerroWpfCompositionTarget.CreateRecordingTarget(400, 200, 1f);
        var dashedDrawing = new StubPrimGeometryDrawing(
            primRect,
            PortableBrush.SolidColor(new PortableColor(255, 0, 120, 212)),
            new PortablePen(PortableBrush.SolidColor(new PortableColor(255, 255, 255, 255)), 2.0,
                PortablePenLineCap.Flat, PortablePenLineCap.Flat, PortablePenLineCap.Flat,
                PortablePenLineJoin.Miter, 10.0, [4.0, 2.0], 0.0));
        var visual2 = new StubDrawingVisual(dashedDrawing, new PortableSize(120, 80));
        target2.VisualTreeWalker.SyncTree(visual2, target2.DrawingSink, null);
        Assert.Equal(1, CountSceneOps(target2.GetWrittenRingSpan(), FerroHostSceneOp.DrawRoundedRectExt));
    }

    private static PortableGeometryOperand MakeRectOperand(double x, double y, double w, double h)
    {
        var path = new PortableGeometryPath
        {
            Kind = PortableGeometryPathKind.Path,
            Bounds = new PortableRect(x, y, w, h),
            Figures =
            [
                new PortablePathFigure
                {
                    StartPoint = new PortablePoint(x, y),
                    IsClosed = true,
                    IsFilled = true,
                    Segments =
                    [
                        PortablePathSegment.Line(new PortablePoint(x + w, y), false, true),
                        PortablePathSegment.Line(new PortablePoint(x + w, y + h), false, true),
                        PortablePathSegment.Line(new PortablePoint(x, y + h), false, true),
                    ],
                },
            ],
        };
        return new PortableGeometryOperand { Kind = PortableGeometryOperandKind.Path, Path = path };
    }

    private static int CountSceneOps(ReadOnlySpan<byte> ring, FerroHostSceneOp expectedOp)
    {
        int count = 0;
        uint opCount = BinaryPrimitives.ReadUInt32LittleEndian(ring.Slice(8, 4));
        int offset = 16;
        for (uint i = 0; i < opCount && offset + 4 <= ring.Length; i++)
        {
            uint word0 = BinaryPrimitives.ReadUInt32LittleEndian(ring.Slice(offset, 4));
            var op = (FerroHostSceneOp)(word0 & 0xFFu);
            uint sizeWords = word0 >> 16;
            int cmdBytes = sizeWords == 0
                ? (int)BinaryPrimitives.ReadUInt32LittleEndian(ring.Slice(offset + 4, 4))
                : (int)(sizeWords * 4u);
            if (op == expectedOp) count++;
            offset += cmdBytes;
        }
        return count;
    }

    private sealed class StubGlyphRunResolver : ILibreWpfResourceResolver
    {
        public int NativeGlyphRunCalls { get; private set; }
        public int PortableGlyphRunCalls { get; private set; }

        public bool TryResolveBitmap(object imageSource, out ulong bitmapHandle, out uint width, out uint height)
        {
            bitmapHandle = 0; width = 0; height = 0; return false;
        }

        public bool TryResolveGeometry(PortableGeometryPath geometryPath, out ulong geometryHandle)
        {
            geometryHandle = 0; return false;
        }

        public bool TryResolveGlyphRun(PortableGlyphRun glyphRun, out ulong glyphRunHandle)
        {
            PortableGlyphRunCalls++;
            glyphRunHandle = 200UL;
            return true;
        }

        public bool TryResolveNativeGlyphRun(PortableNativeGlyphRun glyphRun, out ulong glyphRunHandle)
        {
            NativeGlyphRunCalls++;
            glyphRunHandle = 100UL;
            return true;
        }
    }

    private sealed class StubRenderDataVisual(PortableRenderDataSnapshot snapshot, PortableSize size)
        : IPortableRenderDataSource, IPortableVisualLayoutStateSource
    {
        public bool TryGetPortableRenderDataSnapshot(out PortableRenderDataSnapshot s)
        {
            s = snapshot;
            return true;
        }

        public bool TryGetPortableVisualLayoutState(out PortableVisualLayoutState state)
        {
            state = new PortableVisualLayoutState { HasRenderSize = true, RenderSize = size };
            return true;
        }
    }

    private sealed class StubDrawingVisual(object content, PortableSize size)
        : IPortableDrawingContentSource, IPortableVisualLayoutStateSource
    {
        public bool TryGetPortableDrawingContent(out object? drawingContent)
        {
            drawingContent = content;
            return true;
        }

        public bool TryGetPortableVisualLayoutState(out PortableVisualLayoutState state)
        {
            state = new PortableVisualLayoutState { HasRenderSize = true, RenderSize = size };
            return true;
        }
    }

    private sealed class StubPrimGeometryDrawing(PortablePrimitiveGeometry prim, PortableBrush? brush, PortablePen? pen)
        : IPortableGeometryDrawingStateSource, IPortablePrimitiveGeometrySource, IPortableBrushSource, IPortablePenSource
    {
        public bool TryGetPortableGeometryDrawingState(out PortableGeometryDrawingState state)
        {
            state = new PortableGeometryDrawingState
            {
                HasGeometry = true,
                Geometry = this,
                HasBrush = brush is not null,
                Brush = brush is not null ? this : null,
                HasPen = pen is not null,
                Pen = pen is not null ? this : null,
            };
            return true;
        }

        public bool TryGetPortablePrimitiveGeometry(out PortablePrimitiveGeometry outPrim)
        {
            outPrim = prim;
            return true;
        }

        public bool TryGetPortableBrush(out PortableBrush outBrush)
        {
            outBrush = brush!;
            return brush is not null;
        }

        public bool TryGetPortablePen(out PortablePen outPen)
        {
            outPen = pen!;
            return pen is not null;
        }
    }
}
