using ProGPU.Wpf.Interop;

namespace LibreWPF.FerroUI;

/// <summary>
/// Standalone zero-dependency WPF <c>FlowDocument</c> / <c>RichTextBox</c> block, table-row,
/// measured-object, positioned-paragraph, and pagination flow engine for LibreWPF FerroUI.
/// </summary>
public sealed class FerroDocumentFlowService : IPortableMeasuredDocumentFlow
{
    public void ResolveWidths(
        ReadOnlySpan<PortableDocumentBlock> blocks,
        double width,
        Span<PortableDocumentBox> boxes)
        => ResolveWidthsWithRows(blocks, width, default, default, default, boxes);

    public void ResolveWidthsWithRows(
        ReadOnlySpan<PortableDocumentBlock> blocks,
        double width,
        ReadOnlySpan<PortableDocumentRow> rows,
        ReadOnlySpan<double> columnWidths,
        ReadOnlySpan<PortableDocumentCell> cells,
        Span<PortableDocumentBox> boxes)
    {
        if (blocks.Length != boxes.Length)
            throw new ArgumentException("Block and box span lengths must match.", nameof(boxes));
        if (!double.IsFinite(width) || width < 0.0)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (blocks.IsEmpty)
            return;

        Dictionary<uint, double>? cellWidths = null;
        if (!cells.IsEmpty && !rows.IsEmpty)
        {
            cellWidths = new Dictionary<uint, double>(cells.Length);
            for (int ci = 0; ci < cells.Length; ci++)
            {
                PortableDocumentCell cell = cells[ci];
                if (cell.RowIndex >= (uint)rows.Length) continue;
                PortableDocumentRow row = rows[(int)cell.RowIndex];
                double spanW = 0.0;
                uint colStart = row.ColumnStart + cell.ColumnStart;
                for (uint k = 0; k < cell.ColumnCount; k++)
                {
                    int colIdx = (int)(colStart + k);
                    if (colIdx >= 0 && colIdx < columnWidths.Length)
                    {
                        spanW += Math.Max(0.0, columnWidths[colIdx]);
                    }
                }
                if (cell.ColumnCount > 1)
                {
                    spanW += (cell.ColumnCount - 1) * Math.Max(0.0, row.CellSpacing);
                }
                cellWidths[cell.BlockIndex] = spanW;
            }
        }

        for (int i = 0; i < blocks.Length; i++)
        {
            ref readonly PortableDocumentBlock blk = ref blocks[i];
            double parentW;
            if (cellWidths is not null && cellWidths.TryGetValue((uint)i, out double cw))
            {
                parentW = cw;
            }
            else if (blk.ParentIndex == PortableDocumentBlock.NoParent)
            {
                parentW = width;
            }
            else
            {
                parentW = blk.ParentIndex < (uint)i ? boxes[(int)blk.ParentIndex].Width : width;
            }

            double contentW = Math.Max(0.0, parentW - blk.MarginLeft - blk.MarginRight - blk.InsetLeft - blk.InsetRight);
            boxes[i] = new PortableDocumentBox
            {
                X = 0.0,
                Y = 0.0,
                Width = contentW,
                Height = 0.0,
            };
        }
    }

    public PortableDocumentExtent Arrange(
        ReadOnlySpan<PortableDocumentBlock> blocks,
        double width,
        ReadOnlySpan<PortableDocumentLine> lines,
        Span<PortableDocumentBox> boxes,
        Span<PortableDocumentLinePosition> positions)
        => ArrangeWithContentMeasurement(blocks, width, lines, default, default, default, default, default, default, boxes, positions, out _);

    public PortableDocumentExtent ArrangeWithObjects(
        ReadOnlySpan<PortableDocumentBlock> blocks,
        double width,
        ReadOnlySpan<PortableDocumentLine> lines,
        ReadOnlySpan<PortableDocumentObject> objects,
        Span<PortableDocumentBox> boxes,
        Span<PortableDocumentLinePosition> positions)
        => ArrangeWithContentMeasurement(blocks, width, lines, objects, default, default, default, default, default, boxes, positions, out _);

    public PortableDocumentExtent ArrangeWithRows(
        ReadOnlySpan<PortableDocumentBlock> blocks,
        double width,
        ReadOnlySpan<PortableDocumentLine> lines,
        ReadOnlySpan<PortableDocumentObject> objects,
        ReadOnlySpan<PortableDocumentRow> rows,
        ReadOnlySpan<double> columnWidths,
        ReadOnlySpan<PortableDocumentCell> cells,
        Span<PortableDocumentBox> boxes,
        Span<PortableDocumentLinePosition> positions)
        => ArrangeWithContentMeasurement(blocks, width, lines, objects, rows, columnWidths, cells, default, default, boxes, positions, out _);

    public PortableDocumentExtent ArrangeWithPositionedParagraphs(
        ReadOnlySpan<PortableDocumentBlock> blocks,
        double width,
        ReadOnlySpan<PortableDocumentLine> lines,
        ReadOnlySpan<PortableDocumentObject> objects,
        ReadOnlySpan<PortableDocumentRow> rows,
        ReadOnlySpan<double> columnWidths,
        ReadOnlySpan<PortableDocumentCell> cells,
        ReadOnlySpan<PortableDocumentPositionedParagraph> paragraphs,
        ReadOnlySpan<PortableDocumentLinePosition> localPositions,
        Span<PortableDocumentBox> boxes,
        Span<PortableDocumentLinePosition> positions)
        => ArrangeWithContentMeasurement(blocks, width, lines, objects, rows, columnWidths, cells, paragraphs, localPositions, boxes, positions, out _);

    public PortableDocumentExtent ArrangeWithContentMeasurement(
        ReadOnlySpan<PortableDocumentBlock> blocks,
        double width,
        ReadOnlySpan<PortableDocumentLine> lines,
        ReadOnlySpan<PortableDocumentObject> objects,
        ReadOnlySpan<PortableDocumentRow> rows,
        ReadOnlySpan<double> columnWidths,
        ReadOnlySpan<PortableDocumentCell> cells,
        ReadOnlySpan<PortableDocumentPositionedParagraph> paragraphs,
        ReadOnlySpan<PortableDocumentLinePosition> localPositions,
        Span<PortableDocumentBox> boxes,
        Span<PortableDocumentLinePosition> positions,
        out double contentWidth)
    {
        if (blocks.Length != boxes.Length)
            throw new ArgumentException("Block and box span lengths must match.", nameof(boxes));
        if (lines.Length != positions.Length)
            throw new ArgumentException("Line and position span lengths must match.", nameof(positions));
        if (!double.IsFinite(width) || width < 0.0)
            throw new ArgumentOutOfRangeException(nameof(width));

        contentWidth = 0.0;
        if (blocks.IsEmpty)
        {
            return new PortableDocumentExtent(0.0, 0.0);
        }

        ResolveWidthsWithRows(blocks, width, rows, columnWidths, cells, boxes);

        Dictionary<uint, PortableDocumentObject>? objMap = null;
        if (!objects.IsEmpty)
        {
            objMap = new Dictionary<uint, PortableDocumentObject>(objects.Length);
            for (int i = 0; i < objects.Length; i++) objMap[objects[i].BlockIndex] = objects[i];
        }

        Dictionary<uint, PortableDocumentRow>? rowMap = null;
        Dictionary<uint, PortableDocumentCell>? cellMap = null;
        if (!rows.IsEmpty)
        {
            rowMap = new Dictionary<uint, PortableDocumentRow>(rows.Length);
            for (int i = 0; i < rows.Length; i++) rowMap[rows[i].BlockIndex] = rows[i];
        }
        if (!cells.IsEmpty)
        {
            cellMap = new Dictionary<uint, PortableDocumentCell>(cells.Length);
            for (int i = 0; i < cells.Length; i++) cellMap[cells[i].BlockIndex] = cells[i];
        }

        Dictionary<uint, PortableDocumentPositionedParagraph>? paraMap = null;
        if (!paragraphs.IsEmpty)
        {
            paraMap = new Dictionary<uint, PortableDocumentPositionedParagraph>(paragraphs.Length);
            for (int i = 0; i < paragraphs.Length; i++) paraMap[paragraphs[i].BlockIndex] = paragraphs[i];
        }

        double maxContentX = 0.0;
        double totalH = ArrangeSiblingRange(
            blocks,
            lines,
            objMap,
            rowMap,
            columnWidths,
            cellMap,
            paraMap,
            localPositions,
            boxes,
            positions,
            startIndex: 0,
            endIndex: blocks.Length,
            originX: 0.0,
            originY: 0.0,
            ref maxContentX);

        contentWidth = maxContentX;
        return new PortableDocumentExtent(Math.Max(width, maxContentX), totalH);
    }

    private static double ArrangeSiblingRange(
        ReadOnlySpan<PortableDocumentBlock> blocks,
        ReadOnlySpan<PortableDocumentLine> lines,
        Dictionary<uint, PortableDocumentObject>? objMap,
        Dictionary<uint, PortableDocumentRow>? rowMap,
        ReadOnlySpan<double> columnWidths,
        Dictionary<uint, PortableDocumentCell>? cellMap,
        Dictionary<uint, PortableDocumentPositionedParagraph>? paraMap,
        ReadOnlySpan<PortableDocumentLinePosition> localPositions,
        Span<PortableDocumentBox> boxes,
        Span<PortableDocumentLinePosition> positions,
        int startIndex,
        int endIndex,
        double originX,
        double originY,
        ref double maxContentX)
    {
        double cursorY = originY;
        int idx = startIndex;
        while (idx < endIndex)
        {
            ref readonly PortableDocumentBlock blk = ref blocks[idx];
            int subtreeEnd = Math.Clamp((int)blk.SubtreeEnd, idx + 1, endIndex);

            double contentX = originX + blk.MarginLeft + blk.InsetLeft;
            double contentY = cursorY + blk.MarginTop + blk.InsetTop;
            double contentW = boxes[idx].Width;
            double contentH;

            if (rowMap is not null && rowMap.TryGetValue((uint)idx, out PortableDocumentRow row))
            {
                // Table row: place direct child cells horizontally along column tracks.
                double spacing = Math.Max(0.0, row.CellSpacing);
                double maxCellH = 0.0;
                int child = idx + 1;
                while (child < subtreeEnd)
                {
                    int childEnd = Math.Clamp((int)blocks[child].SubtreeEnd, child + 1, subtreeEnd);
                    double cellX = contentX + spacing * 0.5;
                    if (cellMap is not null && cellMap.TryGetValue((uint)child, out PortableDocumentCell cell))
                    {
                        for (uint c = 0; c < cell.ColumnStart; c++)
                        {
                            int colIdx = (int)(row.ColumnStart + c);
                            if (colIdx >= 0 && colIdx < columnWidths.Length)
                            {
                                cellX += Math.Max(0.0, columnWidths[colIdx]) + spacing;
                            }
                        }
                    }

                    double cellTotalH = ArrangeSiblingRange(
                        blocks, lines, objMap, rowMap, columnWidths, cellMap, paraMap, localPositions,
                        boxes, positions, child, childEnd, cellX, contentY, ref maxContentX);
                    maxCellH = Math.Max(maxCellH, cellTotalH);
                    child = childEnd;
                }
                contentH = maxCellH;
            }
            else if (subtreeEnd > idx + 1)
            {
                // Container block: stack children vertically inside content box.
                contentH = ArrangeSiblingRange(
                    blocks, lines, objMap, rowMap, columnWidths, cellMap, paraMap, localPositions,
                    boxes, positions, idx + 1, subtreeEnd, contentX, contentY, ref maxContentX);
            }
            else if (objMap is not null && objMap.TryGetValue((uint)idx, out PortableDocumentObject obj))
            {
                contentH = Math.Max(0.0, obj.Height);
                maxContentX = Math.Max(maxContentX, contentX + Math.Max(0.0, obj.Width) + blk.InsetRight + blk.MarginRight);
            }
            else if (paraMap is not null && paraMap.TryGetValue((uint)idx, out PortableDocumentPositionedParagraph para))
            {
                int lineStart = (int)blk.LineStart;
                int lineCount = (int)blk.LineCount;
                for (int li = 0; li < lineCount && lineStart + li < positions.Length; li++)
                {
                    int gi = lineStart + li;
                    PortableDocumentLinePosition lp = gi < localPositions.Length ? localPositions[gi] : default;
                    positions[gi] = new PortableDocumentLinePosition
                    {
                        X = contentX + lp.X,
                        Y = contentY + lp.Y,
                    };
                }
                contentH = Math.Max(0.0, para.Height);
                maxContentX = Math.Max(maxContentX, contentX + Math.Max(0.0, para.Width) + blk.InsetRight + blk.MarginRight);
            }
            else
            {
                // Standard line-bearing paragraph leaf.
                int lineStart = (int)blk.LineStart;
                int lineCount = (int)blk.LineCount;
                double lineY = contentY;
                double maxLineW = 0.0;
                for (int li = 0; li < lineCount && lineStart + li < lines.Length; li++)
                {
                    int gi = lineStart + li;
                    PortableDocumentLine line = lines[gi];
                    positions[gi] = new PortableDocumentLinePosition
                    {
                        X = contentX,
                        Y = lineY,
                    };
                    lineY += Math.Max(0.0, line.Height);
                    maxLineW = Math.Max(maxLineW, Math.Max(0.0, line.Width));
                }
                contentH = lineY - contentY;
                maxContentX = Math.Max(maxContentX, contentX + maxLineW + blk.InsetRight + blk.MarginRight);
            }

            boxes[idx] = new PortableDocumentBox
            {
                X = contentX,
                Y = contentY,
                Width = contentW,
                Height = contentH,
            };

            cursorY = contentY + contentH + blk.InsetBottom + blk.MarginBottom;
            idx = subtreeEnd;
        }

        return Math.Max(0.0, cursorY - originY);
    }

    public PortableDocumentPagination Paginate(
        ReadOnlySpan<PortableDocumentFragmentLine> lines,
        double contentHeight,
        uint columns,
        Span<PortableDocumentFragmentPosition> positions)
    {
        if (lines.Length != positions.Length)
            throw new ArgumentException("Line and position span lengths must match.", nameof(positions));
        if (!double.IsFinite(contentHeight) || contentHeight <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(contentHeight));
        if (columns == 0u)
            throw new ArgumentOutOfRangeException(nameof(columns));
        if (lines.IsEmpty)
            return new PortableDocumentPagination(0u, 0u);

        uint page = 0u;
        uint col = 0u;
        double y = 0.0;
        bool atFragmentStart = true;

        void AdvanceFragment()
        {
            col++;
            if (col >= columns)
            {
                col = 0u;
                page++;
            }
            y = 0.0;
            atFragmentStart = true;
        }

        for (int i = 0; i < lines.Length; i++)
        {
            PortableDocumentFragmentLine line = lines[i];
            if (!atFragmentStart)
            {
                if (line.ForcePageBefore != 0u)
                {
                    page++;
                    col = 0u;
                    y = 0.0;
                    atFragmentStart = true;
                }
                else if (line.ForceColumnBefore != 0u)
                {
                    AdvanceFragment();
                }
                else
                {
                    double needed = Math.Max(0.0, line.SpaceBefore) + Math.Max(0.0, line.Height);
                    if (y + needed > contentHeight + 1e-6 && line.AllowBreakBefore != 0u)
                    {
                        AdvanceFragment();
                    }
                }
            }

            double padBefore = atFragmentStart ? Math.Max(0.0, line.LeadingSpace) : Math.Max(0.0, line.SpaceBefore);
            y += padBefore;
            positions[i] = new PortableDocumentFragmentPosition
            {
                Page = page,
                Column = col,
                Y = y,
            };
            y += Math.Max(0.0, line.Height);
            atFragmentStart = false;
        }

        uint totalPages = page + 1u;
        uint totalFrags = page * columns + col + 1u;
        return new PortableDocumentPagination(totalFrags, totalPages);
    }
}
