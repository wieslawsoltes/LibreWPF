// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;
using System.Windows.Media.Composition;
using ProGPU.Wpf.Interop;

namespace System.Windows.Media;

public sealed class PortableOpacityMaskBoundsTests
{
    [Fact]
    public void PushOpacityMask_TellsAPortableRendererTheBoundsOfItsContent()
    {
        // A test process has no renderer, which brings the real provider.
        using IDisposable? registration = PortableWpfServiceRegistry.TryGetGeometryOperations(out _)
            ? null
            : PortableWpfServiceRegistry.RegisterGeometryOperations(new RectangleBounds());
        var moved = new TranslateTransform(100, 0);
        RenderData content;
        using (var context = new RenderDataDrawingContext())
        {
            context.DrawRectangle(Brushes.Red, null, new Rect(500, 500, 9, 9));
            context.PushTransform(new ScaleTransform(2, 2));
            context.PushOpacityMask(Brushes.Black);
            context.DrawRectangle(Brushes.Blue, null, new Rect(10, 20, 30, 40));
            context.PushTransform(moved);
            context.PushOpacityMask(Brushes.Black);
            context.DrawRectangle(Brushes.Blue, null, new Rect(1, 2, 3, 4));
            context.Pop();
            context.Pop();
            context.Pop();
            context.Pop();
            context.PushOpacityMask(Brushes.Black);
            context.Pop();
            context.DrawRectangle(Brushes.Red, null, new Rect(700, 700, 9, 9));
            content = context.GetRenderData();
        }

        // Neither what is drawn outside the mask nor a transform around it counts.
        Assert.Equal([new Rect(10, 2, 94, 58), new Rect(1, 2, 3, 4), new Rect(0, 0, 0, 0)], ReadMaskBounds(content));

        moved.X = 200;
        Assert.Equal(new Rect(10, 2, 194, 58), ReadMaskBounds(content)[0]);
    }

    private static List<Rect> ReadMaskBounds(IPortableRenderDataSource source)
    {
        Assert.True(source.TryGetPortableRenderDataSnapshot(out PortableRenderDataSnapshot snapshot));
        List<Rect> bounds = [];
        for (int offset = 0; offset < snapshot.RenderData.Length; offset += BitConverter.ToInt32(snapshot.RenderData, offset))
        {
            if (BitConverter.ToInt32(snapshot.RenderData, offset + 4) == (int)MILCMD.MilPushOpacityMask)
            {
                ReadOnlySpan<float> r = MemoryMarshal.Cast<byte, float>(snapshot.RenderData.AsSpan(offset + 8, 16));
                bounds.Add(new Rect(r[0], r[1], r[2], r[3]));
            }
        }

        return bounds;
    }

    private sealed class RectangleBounds : IPortableGeometryOperations
    {
        public PortableRect GetBounds(PortableGeometryOperand geometry, PortableMatrix3x2 transform, bool skipHollows)
        {
            PortablePathFigure figure = Assert.Single(geometry.Path!.Figures);
            Rect bounds = new(Move(figure.StartPoint), Move(figure.StartPoint));
            foreach (PortablePathSegment segment in figure.Segments)
            {
                bounds.Union(Move(segment.Point1));
            }

            return new PortableRect(bounds.X, bounds.Y, bounds.Width, bounds.Height);

            Point Move(PortablePoint point) =>
                ToMatrix(transform).Transform(ToMatrix(geometry.Transform).Transform(new Point(point.X, point.Y)));
        }

        public bool FillContains(PortableGeometryOperand geometry, PortablePoint point, double tolerance,
            bool relativeTolerance) => throw new NotSupportedException();

        public PortableGeometryPath Combine(PortableGeometryOperand first, PortableGeometryOperand second,
            PortableGeometryCombineMode mode, PortableMatrix3x2 transform, double tolerance, bool relativeTolerance)
            => throw new NotSupportedException();

        private static Matrix ToMatrix(PortableMatrix3x2 m) => new(m.M11, m.M12, m.M21, m.M22, m.OffsetX, m.OffsetY);
    }
}
