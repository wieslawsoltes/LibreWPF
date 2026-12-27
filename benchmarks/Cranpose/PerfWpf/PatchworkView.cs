using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PerfCompare;
using static PerfCompare.PatchworkData;

namespace PerfWpf;

sealed record PatchGrid(Look Look, PatchTiles Tiles, double Width, double Height)
{
    public double TileWidth => Tiles.Width;
    public double TileHeight => Tiles.Height;

    public static Point Cell(int index, int columns, double width, double height) =>
        new(Gap + index % columns * (width + Gap), Gap + index / columns * (height + Gap));
}

public sealed class PatchworkView : Grid, IPerfScreen
{
    const double AreaWidth = WallData.DesktopWidth;
    const double AreaHeight = WallData.DesktopHeight - WallData.TopBarHeight - WallData.ClockHeight;

    private readonly TextBlock _clock;

    public PatchworkView(int tierIndex)
    {
        var tier = WallData.Tier(tierIndex);
        float patchWidth = MathF.Floor((float)(AreaWidth - ChatData.Width) / PatchColumns);
        float patchHeight = MathF.Floor((float)AreaHeight / PatchRows);
        var look = new Look(1);
        var grid = new PatchGrid(
            look, Tiles((float)tier.Width, (float)tier.Height, patchWidth, patchHeight), patchWidth, patchHeight);

        Background = Look.WallBackground;
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(WallData.TopBarHeight, GridUnitType.Pixel) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(WallData.ClockHeight, GridUnitType.Pixel) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Children.Add(Look.TopBar("Patchwork"));

        _clock = look.Text(WallData.ClockText, Look.White);
        _clock.Margin = new Thickness(8, 0, 8, 0);
        _clock.VerticalAlignment = VerticalAlignment.Center;
        _clock.Text = WallData.Clock(0);
        SetRow(_clock, 1);
        Children.Add(_clock);

        var patches = new Canvas();
        for (int index = 0; index < PatchColumns * PatchRows; index++)
        {
            var patch = Build((Patch)index, grid);
            Canvas.SetLeft(patch, index % PatchColumns * patchWidth);
            Canvas.SetTop(patch, index / PatchColumns * patchHeight);
            patches.Children.Add(patch);
        }

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ChatData.Width, GridUnitType.Pixel) });
        body.Children.Add(patches);
        var chat = new ChatView();
        SetColumn(chat, 1);
        body.Children.Add(chat);
        SetRow(body, 2);
        Children.Add(body);
    }

    public void OnAnimationFrame(int frame)
    {
        _clock.Text = WallData.Clock(frame);
    }

    private static UIElement Build(Patch patch, PatchGrid grid) => patch switch
    {
        Patch.Still => new TileCanvas(grid, index => Look.Palette[index % Look.Palette.Length]),
        Patch.Charts => new ChartsPatch(grid),
        Patch.Recolor => new RecolorPatch(grid),
        Patch.Cards => new CardsPatch(grid),
        Patch.Reorder => new ReorderPatch(grid),
        Patch.Deep => new DeepPatch(grid),
        Patch.Scroll => new ScrollPatch(grid),
        Patch.Paragraph => new ParagraphPatch(grid),
        _ => new PilePatch(grid),
    };
}

abstract class PatchBox : Canvas
{
    protected PatchBox(PatchGrid grid)
    {
        Width = grid.Width;
        Height = grid.Height;
        ClipToBounds = true;
    }

    protected void Follow(Action<int> onFrame) => Clock.Follow(this, onFrame);
}

class TileCanvas : PatchBox
{
    protected readonly TileView[] Tiles;

    public TileCanvas(PatchGrid grid, Func<int, Brush> fill) : base(grid)
    {
        Tiles = new TileView[grid.Tiles.Count];
        for (int index = 0; index < Tiles.Length; index++)
        {
            var tile = new TileView(grid.Look, grid.TileWidth, grid.TileHeight, grid.TileHeight, grid.TileHeight * 0.06);
            tile.Bind(index);
            tile.Background = fill(index);
            var at = PatchGrid.Cell(index, grid.Tiles.Columns, grid.TileWidth, grid.TileHeight);
            SetLeft(tile, at.X);
            SetTop(tile, at.Y);
            Children.Add(tile);
            Tiles[index] = tile;
        }
    }
}

sealed class ChartsPatch : PatchBox
{
    public ChartsPatch(PatchGrid grid) : base(grid) =>
        Children.Add(new Charts(grid) { Width = grid.Width, Height = grid.Height });

    sealed class Charts : FrameworkElement
    {
        private readonly (StreamGeometry Line, Pen Pen)[] _lines;

        public Charts(PatchGrid grid)
        {
            var (columns, rows) = Pairs(grid.Tiles.Columns, grid.Tiles.Rows);
            double width = PatchworkData.Double(grid.Tiles.Width);
            double height = PatchworkData.Double(grid.Tiles.Height);
            _lines = new (StreamGeometry, Pen)[columns * rows];
            for (int index = 0; index < _lines.Length; index++)
            {
                var origin = PatchGrid.Cell(index, columns, width, height);
                double step = width / (ChartPoints - 1);
                var line = new StreamGeometry();
                using (var ctx = line.Open())
                {
                    for (int point = 0; point < ChartPoints; point++)
                    {
                        var at = new Point(origin.X + point * step, origin.Y + height * (1 - ChartValue(index, point)));
                        if (point == 0) ctx.BeginFigure(at, isFilled: false, isClosed: false);
                        else ctx.LineTo(at, isStroked: true, isSmoothJoin: false);
                    }
                }
                line.Freeze();
                var pen = new Pen(Look.Palette[ChartColor(index)], ChartStroke);
                pen.Freeze();
                _lines[index] = (line, pen);
            }
        }

        protected override void OnRender(DrawingContext context)
        {
            foreach (var (line, pen) in _lines)
                context.DrawGeometry(null, pen, line);
        }
    }
}

sealed class RecolorPatch : TileCanvas
{
    private readonly int _columns;
    private readonly InTurn _turn;

    public RecolorPatch(PatchGrid grid)
        : base(grid, index => Look.Palette[RecolorColor(index, 0, grid.Tiles.InTurn)])
    {
        _columns = grid.Tiles.Columns;
        _turn = grid.Tiles.InTurn;
        Follow(Show);
    }

    private void Show(int frame)
    {
        int first = _turn.ChangedRow(frame) * _columns;
        for (int index = first; index < first + _columns; index++)
            Tiles[index].Background = Look.Palette[RecolorColor(index, frame, _turn)];
    }
}

sealed class PatchCard : StackPanel
{
    private readonly Cards _cards;
    private readonly TextBlock _title;
    private readonly Border _header;
    private readonly TileView[] _tiles;

    public TranslateTransform Shift { get; } = new();

    public PatchCard(PatchGrid grid, Cards cards)
    {
        _cards = cards;
        Orientation = Orientation.Vertical;
        Margin = new Thickness(Gap, 0, Gap, 0);
        RenderTransform = Shift;

        _title = grid.Look.Text(grid.TileHeight * 0.30, Look.White, bold: true);
        _header = new Border
        {
            Width = ReorderWidth(cards.Columns, (float)grid.TileWidth),
            Height = grid.TileHeight,
            CornerRadius = new CornerRadius(WallData.Corner),
            Padding = new Thickness(grid.TileHeight * 0.06),
            ClipToBounds = true,
            Child = _title,
        };
        Children.Add(_header);

        _tiles = new TileView[cards.Tiles];
        for (int row = 0; row < cards.Rows; row++)
        {
            var line = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, Gap, 0, 0),
            };
            for (int column = 0; column < cards.Columns; column++)
            {
                var tile = new TileView(grid.Look, grid.TileWidth, grid.TileHeight, grid.TileHeight, grid.TileHeight * 0.06);
                if (column > 0) tile.Margin = new Thickness(Gap, 0, 0, 0);
                _tiles[row * cards.Columns + column] = tile;
                line.Children.Add(tile);
            }
            Children.Add(line);
        }
    }

    public void Bind(int id)
    {
        _header.Background = Look.GradientEnd[id % Look.GradientEnd.Length];
        _title.Text = CardTitle(id);
        for (int tile = 0; tile < _tiles.Length; tile++)
        {
            int index = CardTile(id, tile, _cards.Tiles);
            _tiles[tile].Bind(index);
            _tiles[tile].Background = Look.Palette[index % Look.Palette.Length];
        }
    }
}

sealed class CardsPatch : PatchBox
{
    private readonly PatchGrid _grid;
    private readonly Cards _cards;
    private readonly PatchCard?[] _placed;
    private readonly Dictionary<int, PatchCard> _shown = [];
    private readonly Stack<PatchCard> _spare = [];
    private int _move = -1;

    public CardsPatch(PatchGrid grid) : base(grid)
    {
        _grid = grid;
        _cards = Cards.Of(grid.Tiles.Columns, grid.Tiles.Rows, (float)grid.TileHeight, (float)grid.Height);
        _placed = new PatchCard?[_cards.Places];
        Show(0);
        Follow(Show);
    }

    private void Show(int frame)
    {
        int moves = frame / CardFrames;
        if (moves != _move)
        {
            _move = moves;
            Place(moves * CardFrames);
        }
        for (int place = 0; place < _placed.Length; place++)
        {
            if (_placed[place] is { } card)
                card.Shift.Y = _cards.Place(place, frame)?.Top ?? -_cards.Height;
        }
    }

    private void Place(int begun)
    {
        var ids = new int?[_placed.Length];
        for (int place = 0; place < ids.Length; place++)
            ids[place] = _cards.Place(place, begun)?.Id;

        foreach (var (id, card) in _shown.ToArray())
        {
            if (ids.Contains(id)) continue;
            _shown.Remove(id);
            Children.Remove(card);
            _spare.Push(card);
        }

        for (int place = 0; place < ids.Length; place++)
        {
            if (ids[place] is not { } id)
            {
                _placed[place] = null;
                continue;
            }
            if (!_shown.TryGetValue(id, out var card))
            {
                card = _spare.Count > 0 ? _spare.Pop() : new PatchCard(_grid, _cards);
                card.Bind(id);
                _shown[id] = card;
                Children.Add(card);
            }
            Panel.SetZIndex(card, place);
            _placed[place] = card;
        }
    }
}

sealed class ReorderPatch : PatchBox
{
    private readonly WrapPanel _items;
    private readonly int _count;
    private int _swapped = -1;

    public ReorderPatch(PatchGrid grid) : base(grid)
    {
        _count = ReorderCount(grid.Tiles.Count);
        _items = new WrapPanel();
        for (int item = 0; item < _count; item++)
        {
            var tile = new TileView(
                grid.Look, ReorderWidth(ReorderUnits(item), (float)grid.TileWidth), grid.TileHeight, grid.TileHeight,
                grid.TileHeight * 0.06);
            tile.Bind(item);
            tile.Background = Look.Palette[item % Look.Palette.Length];
            tile.Margin = new Thickness(0, 0, Gap, Gap);
            _items.Children.Add(tile);
        }
        Children.Add(new Border
        {
            Width = grid.Width,
            Height = grid.Height,
            Padding = new Thickness(Gap, Gap, 0, 0),
            Child = _items,
        });
        Show(0);
        Follow(Show);
    }

    private void SwapAdjacent(int index)
    {
        var first = _items.Children[index];
        _items.Children.RemoveAt(index);
        _items.Children.Insert(index + 1, first);
    }

    private void Show(int frame)
    {
        if (_count < 2) return;
        int swap = ReorderSwap(frame, _count);
        if (swap == _swapped) return;
        if (_swapped >= 0) SwapAdjacent(_swapped);
        SwapAdjacent(swap);
        _swapped = swap;
    }
}

sealed class DeepPatch : PatchBox
{
    private readonly TextBlock[] _numbers;
    private readonly InTurn _turn;

    public DeepPatch(PatchGrid grid) : base(grid)
    {
        var (columns, rows) = Pairs(grid.Tiles.Columns, grid.Tiles.Rows);
        _turn = new InTurn(columns, rows);
        _numbers = new TextBlock[columns * rows];
        double width = PatchworkData.Double((float)grid.TileWidth);
        double height = PatchworkData.Double((float)grid.TileHeight);
        for (int index = 0; index < _numbers.Length; index++)
        {
            var number = grid.Look.Text(grid.TileHeight * 0.30, Look.White, bold: true);
            number.Text = Digits(DeepNumber(index, 0, _turn));
            _numbers[index] = number;
            FrameworkElement inner = number;
            for (int level = Depth - 1; level >= 0; level--)
            {
                inner = new Border
                {
                    Background = Look.Palette[DeepColor(index, level)],
                    Padding = new Thickness(grid.TileHeight * 0.06),
                    Child = inner,
                };
            }
            inner.Width = width;
            inner.Height = height;
            var at = PatchGrid.Cell(index, columns, width, height);
            SetLeft(inner, at.X);
            SetTop(inner, at.Y);
            Children.Add(inner);
        }
        Follow(Show);
    }

    private static string Digits(int number) => number.ToString("D3");

    private void Show(int frame)
    {
        int first = _turn.ChangedRow(frame) * _turn.Columns;
        for (int index = first; index < first + _turn.Columns; index++)
            _numbers[index].Text = Digits(DeepNumber(index, frame, _turn));
    }
}

sealed class ScrollPatch : PatchBox
{
    private readonly TileRows _rows;
    private ScrollViewer? _scroller;
    private readonly int _total;
    private readonly int _visible;
    private readonly double _pitch;

    public ScrollPatch(PatchGrid grid) : base(grid)
    {
        _total = ScrollRows(grid.Tiles.Columns);
        _visible = grid.Tiles.Rows;
        _pitch = grid.TileHeight + Gap;
        _rows = new TileRows(grid)
        {
            Width = grid.Width,
            Height = grid.Height,
            ItemsSource = Enumerable.Range(0, _total).ToArray(),
            Padding = new Thickness(0, Gap, 0, 0),
        };
        Children.Add(_rows);
        Follow(Show);
    }

    private void Show(int frame)
    {
        _scroller ??= Look.FindScrollViewer(_rows);
        _scroller?.ScrollToVerticalOffset(ScrollFirst(frame, _total, _visible) * _pitch);
    }

    sealed class TileRows : ItemsControl
    {
        private readonly PatchGrid _grid;

        public TileRows(PatchGrid grid)
        {
            _grid = grid;
            VirtualizingPanel.SetIsVirtualizing(this, true);
            VirtualizingPanel.SetVirtualizationMode(this, VirtualizationMode.Recycling);
            VirtualizingPanel.SetScrollUnit(this, ScrollUnit.Pixel);
            ScrollViewer.SetCanContentScroll(this, true);
            Template = Look.CreateVirtualizedScrollTemplate();
            ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        }

        protected override bool IsItemItsOwnContainerOverride(object item) => item is TileRow;

        protected override DependencyObject GetContainerForItemOverride() => new TileRow(_grid);

        protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
        {
            base.PrepareContainerForItemOverride(element, item);
            if (element is TileRow row && item is int index)
                row.Bind(index);
        }
    }

    sealed class TileRow : StackPanel
    {
        private readonly TileView[] _tiles;

        public TileRow(PatchGrid grid)
        {
            Orientation = Orientation.Horizontal;
            Margin = new Thickness(Gap, 0, 0, Gap);
            _tiles = new TileView[grid.Tiles.Columns];
            for (int column = 0; column < _tiles.Length; column++)
            {
                var tile = new TileView(grid.Look, grid.TileWidth, grid.TileHeight, grid.TileHeight, grid.TileHeight * 0.06);
                if (column > 0) tile.Margin = new Thickness(Gap, 0, 0, 0);
                _tiles[column] = tile;
                Children.Add(tile);
            }
        }

        public void Bind(int row)
        {
            for (int column = 0; column < _tiles.Length; column++)
            {
                int index = row * _tiles.Length + column;
                _tiles[column].Bind(index);
                _tiles[column].Background = Look.Palette[index % Look.Palette.Length];
            }
        }
    }
}

sealed class ParagraphPatch : PatchBox
{
    private readonly TextBlock _text;
    private readonly char[] _characters;
    private readonly int _words;
    private int _changed;

    public ParagraphPatch(PatchGrid grid) : base(grid)
    {
        _words = ParagraphWords(grid.Tiles.Count);
        string first = Paragraph(0, _words);
        _characters = first.ToCharArray();
        _changed = ParagraphChanged(0, _words);
        _text = grid.Look.Text(grid.TileHeight * 0.30, Look.White);
        _text.LineHeight = _text.FontSize * 1.4;
        _text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        _text.Text = first;
        _text.Width = grid.Width - 2 * Gap;
        _text.TextWrapping = TextWrapping.Wrap;
        SetLeft(_text, Gap);
        SetTop(_text, Gap);
        Children.Add(_text);
        Follow(Show);
    }

    private void Show(int frame)
    {
        Write(_changed, _changed);
        _changed = ParagraphChanged(frame, _words);
        Write(_changed, frame % 100_000);
        _text.Text = new string(_characters);
    }

    private void Write(int word, int number) =>
        number.TryFormat(_characters.AsSpan(word * 6, 5), out _, "D5");
}

sealed class PilePatch : PatchBox
{
    private static readonly Brush[] Translucent = PerfData.PaletteArgb
        .Select(argb => (Brush)Look.FrozenBrush((argb & 0xFFFFFF) | ((uint)PileAlpha << 24)))
        .ToArray();
    private static readonly Brush Opaque = Look.FrozenBrush(PileOpaqueArgb);

    private readonly TileView[] _tiles;
    private int _opaque;

    public PilePatch(PatchGrid grid) : base(grid)
    {
        var (columns, rows) = PileGrid(grid.Tiles.Columns, grid.Tiles.Rows);
        _tiles = new TileView[columns * rows];
        for (int index = 0; index < _tiles.Length; index++)
        {
            var tile = new TileView(
                grid.Look, PatchworkData.Double((float)grid.TileWidth), PatchworkData.Double((float)grid.TileHeight), grid.TileHeight, 0);
            tile.Bind(index);
            tile.Background = Translucent[index % Translucent.Length];
            var at = PatchGrid.Cell(index, columns, grid.TileWidth, grid.TileHeight);
            SetLeft(tile, at.X);
            SetTop(tile, at.Y);
            Children.Add(tile);
            _tiles[index] = tile;
        }
        _opaque = PileOpaque(0, _tiles.Length);
        _tiles[_opaque].Background = Opaque;
        Follow(Show);
    }

    private void Show(int frame)
    {
        _tiles[_opaque].Background = Translucent[_opaque % Translucent.Length];
        _opaque = PileOpaque(frame, _tiles.Length);
        _tiles[_opaque].Background = Opaque;
    }
}
