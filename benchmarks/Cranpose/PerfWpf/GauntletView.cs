using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PerfCompare;
using static PerfCompare.PerfData;

namespace PerfWpf;

public sealed class GauntletView : Grid, IPerfScreen
{
    const int Blocks = 2000;
    const double ScrollPerFrame = 3;

    private readonly Grid _content;
    private readonly Rows _rows;
    private ScrollViewer? _scroller;

    public GauntletView(int tierIndex)
    {
        var tier = GauntletTier(tierIndex);
        var look = new Look(tier.Scale);
        double s = look.S;
        Background = Look.GauntletBackground;
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(WallData.TopBarHeight, GridUnitType.Pixel) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Children.Add(Look.TopBar("Gauntlet"));

        var tiles = new WrapPanel();
        var quotes = Tickers(tier.Tickers);
        for (int index = 0; index < quotes.Length; index++)
        {
            var tile = new TickerTile(look, quotes[index], index)
            {
                Margin = new Thickness(0, 0, 4 * s, 4 * s),
            };
            tiles.Children.Add(tile);
        }
        var panel = new Border
        {
            Background = Look.Panel,
            Padding = new Thickness(6 * s, 6 * s, Math.Max(0, 2 * s), Math.Max(0, 2 * s)),
            Child = tiles,
        };

        var posts = Posts();
        var avatars = Enumerable.Range(0, AvatarCount).Select(Avatar).ToArray();
        _rows = new Rows(look, tier.Columns, tier.Depth, posts, avatars)
        {
            ItemsSource = Enumerable.Range(0, Blocks * (CardRowsPerCluster + 1)).ToArray(),
            Padding = new Thickness(0, 8 * s, 0, 0),
        };

        _content = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        _content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _content.Children.Add(panel);

        var area = new Grid { ClipToBounds = true };
        area.Children.Add(_rows);
        for (int layer = 0; layer < tier.Layers; layer++)
            area.Children.Add(new StackedLayer(layer, tier.LayerRows));
        SetRow(area, 1);
        _content.Children.Add(area);
        SetRow(_content, 1);
        Children.Add(_content);
    }

    public void OnAnimationFrame(int frame)
    {
        double width = ActualWidth > 0 ? ActualWidth : WallData.DesktopWidth;
        var dpi = VisualTreeHelper.GetDpi(this);
        double scaling = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        _content.Width = Math.Round(width * scaling * WidthFraction(frame)) / scaling;
        _scroller ??= Look.FindScrollViewer(_rows);
        _scroller?.ScrollToVerticalOffset(frame * ScrollPerFrame);
    }

    private static BitmapSource Avatar(int index)
    {
        var rgba = AvatarRgba(index);
        var bgra = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            bgra[i] = rgba[i + 2];
            bgra[i + 1] = rgba[i + 1];
            bgra[i + 2] = rgba[i];
            bgra[i + 3] = rgba[i + 3];
        }
        var bitmap = BitmapSource.Create(
            AvatarSize, AvatarSize, 96, 96, PixelFormats.Bgra32, null, bgra, AvatarSize * 4);
        bitmap.Freeze();
        return bitmap;
    }
}

/// <summary>
/// Idiomatic WPF virtualized recycling list for heterogeneous CardRow and ClusterRow items.
/// Uses standard VirtualizingStackPanel with Pixel scrolling and Recycling containers.
/// </summary>
sealed class Rows : ItemsControl
{
    private readonly Look _look;
    private readonly int _columns;
    private readonly int _depth;
    private readonly Post[] _posts;
    private readonly BitmapSource[] _avatars;

    public Rows(Look look, int columns, int depth, Post[] posts, BitmapSource[] avatars)
    {
        _look = look;
        _columns = columns;
        _depth = depth;
        _posts = posts;
        _avatars = avatars;
        VirtualizingPanel.SetIsVirtualizing(this, true);
        VirtualizingPanel.SetVirtualizationMode(this, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(this, ScrollUnit.Pixel);
        ScrollViewer.SetCanContentScroll(this, true);
        Template = Look.CreateVirtualizedScrollTemplate();
        ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
    }

    private static bool IsCluster(int row) => row % (CardRowsPerCluster + 1) == CardRowsPerCluster;

    protected override bool IsItemItsOwnContainerOverride(object item) => item is RowSlot;

    protected override DependencyObject GetContainerForItemOverride() =>
        new RowSlot(_look, _columns, _depth, _posts, _avatars);

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        if (element is RowSlot slot && item is int index)
        {
            int block = index / (CardRowsPerCluster + 1);
            if (IsCluster(index))
                slot.BindCluster(block);
            else
                slot.BindCards((block * CardRowsPerCluster + index % (CardRowsPerCluster + 1)) * _columns);
        }
    }

    sealed class RowSlot(Look look, int columns, int depth, Post[] posts, BitmapSource[] avatars) : Decorator
    {
        private CardRow? _cards;
        private ClusterRow? _cluster;

        public void BindCards(int firstCard)
        {
            _cards ??= new CardRow(look, columns, posts, avatars);
            if (!ReferenceEquals(Child, _cards)) Child = _cards;
            _cards.Bind(firstCard);
        }

        public void BindCluster(int block)
        {
            _cluster ??= new ClusterRow(look, depth);
            if (!ReferenceEquals(Child, _cluster)) Child = _cluster;
            _cluster.Bind(block);
        }
    }
}

sealed class StackedLayer : Border
{
    private static readonly Brush LayerBackground = Look.FrozenBrush(0xC01E293B);
    private static readonly Brush NestedBackground = Look.FrozenBrush(0xE6FFFFFF);

    private readonly int _layer;
    private readonly RotateTransform _tilt = new();
    private readonly TranslateTransform _shift = new();
    private readonly RotateTransform _nestedTilt = new();

    public StackedLayer(int layer, int rows)
    {
        _layer = layer;
        var look = new Look(1);
        Width = 220;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Background = LayerBackground;
        CornerRadius = new CornerRadius(12);
        Padding = new Thickness(10);
        RenderTransformOrigin = new Point(0.5, 0.5);

        var title = look.Text(13, Look.White, bold: true);
        title.Text = $"Layer {layer + 1}";

        var cells = new StackPanel { Orientation = Orientation.Vertical };
        for (int row = 0; row < rows; row++)
        {
            var line = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = row > 0 ? new Thickness(0, 3, 0, 0) : default,
            };
            for (int column = 0; column < LayerColumns; column++)
            {
                int cell = row * LayerColumns + column;
                var label = look.Text(9, Look.White);
                label.Text = $"{cell + 1}";
                label.HorizontalAlignment = HorizontalAlignment.Center;
                label.VerticalAlignment = VerticalAlignment.Center;
                var box = Look.Rounded(Look.Palette[LayerCellColor(layer, cell)], 4, new Thickness(0), label);
                box.Width = 22;
                box.Height = 22;
                if (column > 0) box.Margin = new Thickness(3, 0, 0, 0);
                line.Children.Add(box);
            }
            cells.Children.Add(line);
        }

        var heading = look.Text(11, Look.Ink, bold: true);
        heading.Text = $"Nested in layer {layer + 1}";
        var body = look.Text(11, Look.Body);
        body.Text = "Tilts against its panel";
        var nested = Look.Rounded(NestedBackground, 8, new Thickness(8), Look.VStack(2, heading, body));
        nested.RenderTransformOrigin = new Point(0.5, 0.5);
        nested.RenderTransform = _nestedTilt;

        Child = Look.VStack(8, title, cells, nested);

        var group = new TransformGroup();
        group.Children.Add(_tilt);
        group.Children.Add(_shift);
        RenderTransform = group;

        OnFrame(0);
        Clock.Follow(this, OnFrame);
    }

    private void OnFrame(int frame)
    {
        double degrees = LayerDegrees(_layer, frame);
        _tilt.Angle = degrees;
        _shift.X = LayerX(_layer, frame);
        _shift.Y = LayerY(_layer, frame);
        _nestedTilt.Angle = -degrees;
    }
}

sealed class Bar(double radius, Func<int, double> share) : FrameworkElement
{
    public Brush Fill { get; set; } = Look.Black;

    protected override void OnRender(DrawingContext context)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        context.DrawRoundedRectangle(Look.Hairline, null, new Rect(0, 0, w, h), radius, radius);
        double fillW = w * share(Clock.Frame);
        if (fillW > 0)
            context.DrawRoundedRectangle(Fill, null, new Rect(0, 0, fillW, h), radius, radius);
    }
}

sealed class TickerTile : Border
{
    private readonly Ticker _quote;
    private readonly TextBlock _price;
    private readonly TextBlock _change;
    private readonly Bar _bar;

    public TickerTile(Look look, Ticker quote, int index)
    {
        _quote = quote;
        double s = look.S;
        var symbol = look.Text(10, Look.Ink, bold: true);
        symbol.Text = quote.Symbol;
        symbol.VerticalAlignment = VerticalAlignment.Center;
        _price = look.Text(10, Look.Body);
        _price.VerticalAlignment = VerticalAlignment.Center;
        _change = look.Text(10, Look.Up);
        _change.VerticalAlignment = VerticalAlignment.Center;
        _bar = new Bar(2 * s, Share)
        {
            Width = 20 * s,
            Height = 4 * s,
            Fill = Look.Palette[index % Look.Palette.Length],
            VerticalAlignment = VerticalAlignment.Center,
        };

        Background = Look.White;
        CornerRadius = new CornerRadius(6 * s);
        Padding = new Thickness(6 * s, 3 * s, 6 * s, 3 * s);
        Child = Look.HStack(4 * s, symbol, _price, _change, _bar);

        OnFrame(Clock.Frame);
        Clock.Follow(this, OnFrame);
    }

    private double Share(int frame) => Math.Clamp(
        (TickerCents(_quote, frame) - _quote.BaseCents + _quote.SwingCents) / (2.0 * _quote.SwingCents), 0, 1);

    private void OnFrame(int frame)
    {
        int cents = TickerCents(_quote, frame);
        _price.Text = CentsText(cents);
        _change.Text = ChangeText(_quote, cents);
        _change.Foreground = cents >= _quote.BaseCents ? Look.Up : Look.Down;
        _bar.InvalidateVisual();
    }
}

sealed class CardRow : Grid
{
    private readonly CardView[] _cards;
    private readonly Post[] _posts;
    private readonly BitmapSource[] _avatars;

    public CardRow(Look look, int columns, Post[] posts, BitmapSource[] avatars)
    {
        _posts = posts;
        _avatars = avatars;
        double s = look.S;
        Margin = new Thickness(8 * s, 0, 8 * s, 8 * s);
        _cards = new CardView[columns];
        for (int column = 0; column < columns; column++)
        {
            if (column > 0) ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8 * s, GridUnitType.Pixel) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _cards[column] = new CardView(look) { VerticalAlignment = VerticalAlignment.Top };
            Look.Place(this, _cards[column], column * 2);
        }
    }

    public void Bind(int first)
    {
        for (int column = 0; column < _cards.Length; column++)
        {
            int card = first + column;
            _cards[column].Bind(_posts[card % PostCount], _avatars[card % AvatarCount], card);
        }
    }
}

sealed class CardView : Grid
{
    private static readonly string[] FooterLabels = ["likes", "replies", "shares"];

    private readonly Image _avatar;
    private readonly TextBlock _title;
    private readonly Run _author;
    private readonly Run _tag;
    private readonly TextBlock _body;
    private readonly Bar _progress;
    private readonly TextBlock _percent;
    private readonly Sparkline _sparkline;
    private readonly (Border Chip, TextBlock Text)[] _chips;
    private readonly TextBlock[] _stats;
    private readonly Border _badge;
    private readonly RotateTransform _tilt = new();
    private int _card;

    public CardView(Look look)
    {
        double s = look.S;
        double avatarSize = 32 * s;
        var avatarClipGeom = new EllipseGeometry(new Point(avatarSize / 2, avatarSize / 2), avatarSize / 2, avatarSize / 2);
        avatarClipGeom.Freeze();
        _avatar = new Image
        {
            Width = avatarSize,
            Height = avatarSize,
            Stretch = Stretch.UniformToFill,
            Clip = avatarClipGeom,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8 * s, 0),
        };

        _title = look.Paragraph(13, Look.Ink, 2, bold: true);
        _author = new Run { FontWeight = FontWeights.Bold };
        _tag = new Run();
        var subtitle = look.Text(11, Look.Muted);
        subtitle.TextTrimming = TextTrimming.CharacterEllipsis;
        subtitle.TextWrapping = TextWrapping.NoWrap;
        subtitle.Inlines.Add(new Run("by "));
        subtitle.Inlines.Add(_author);
        subtitle.Inlines.Add(new Run(" · "));
        subtitle.Inlines.Add(_tag);

        var headerText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        headerText.Children.Add(_title);
        headerText.Children.Add(subtitle);

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.Children.Add(_avatar);
        Look.Place(header, headerText, 1);

        _body = look.Paragraph(12, Look.Body, 4);

        _progress = new Bar(3 * s, frame => ProgressPermille(_card, frame) / 1000.0)
        {
            Height = 6 * s,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _percent = look.Text(10, Look.Muted);
        _percent.VerticalAlignment = VerticalAlignment.Center;
        _percent.Margin = new Thickness(6 * s, 0, 0, 0);
        var progressRow = new Grid();
        progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        progressRow.Children.Add(_progress);
        Look.Place(progressRow, _percent, 1);

        _sparkline = new Sparkline(1.5 * s) { Height = 36 * s };

        var chipFlow = new WrapPanel();
        _chips = new (Border, TextBlock)[3];
        for (int index = 0; index < _chips.Length; index++)
        {
            var text = look.Text(10, Look.Ink);
            var chip = Look.Rounded(null, 10 * s, new Thickness(8 * s, 3 * s, 8 * s, 3 * s), text);
            chip.Margin = new Thickness(0, 0, 4 * s, 4 * s);
            chipFlow.Children.Add(chip);
            _chips[index] = (chip, text);
        }

        var footer = Look.Columns(FooterLabels.Length, 1);
        _stats = new TextBlock[FooterLabels.Length];
        for (int index = 0; index < FooterLabels.Length; index++)
        {
            if (index > 0) Look.Place(footer, new Border { Background = Look.Hairline }, index * 2 - 1);
            _stats[index] = look.Text(12, Look.Ink, bold: true);
            _stats[index].HorizontalAlignment = HorizontalAlignment.Center;
            var label = look.Text(9, Look.Muted);
            label.Text = FooterLabels[index];
            label.HorizontalAlignment = HorizontalAlignment.Center;
            var col = new StackPanel();
            col.Children.Add(_stats[index]);
            col.Children.Add(label);
            Look.Place(footer, col, index * 2);
        }

        // Idiomatic WPF card elevation: apply the frozen DropShadowEffect to a
        // background-only sibling Border so dynamic text/sparklines inside the
        // card are NOT re-blurred on every frame (matching Avalonia BoxShadow).
        var shadowSurface = new Border
        {
            Background = Look.White,
            CornerRadius = new CornerRadius(12 * s),
            Effect = look.CardShadow,
            IsHitTestVisible = false,
        };
        Children.Add(shadowSurface);

        double pad = Math.Max(0, 10 * s - 1);
        var column = Look.VStack(6 * s, header, _body, progressRow, _sparkline, chipFlow, footer);
        Children.Add(new Border
        {
            Background = Look.White,
            BorderBrush = Look.Hairline,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12 * s),
            Padding = new Thickness(pad),
            Child = column,
        });

        var hot = look.Text(9, Look.White, bold: true);
        hot.Text = "HOT";
        _badge = Look.Rounded(Look.Palette[0], 8 * s, new Thickness(6 * s, 2 * s, 6 * s, 2 * s), hot);
        _badge.HorizontalAlignment = HorizontalAlignment.Right;
        _badge.VerticalAlignment = VerticalAlignment.Top;
        _badge.Margin = new Thickness(6 * s);
        _badge.Opacity = 0.9;
        _badge.RenderTransformOrigin = new Point(0.5, 0.5);
        _badge.RenderTransform = _tilt;
        Children.Add(_badge);

        Clock.Follow(this, OnFrame);
    }

    public void Bind(Post post, BitmapSource image, int card)
    {
        _card = card;
        _avatar.Source = image;
        _title.Text = post.Title;
        _author.Text = post.Author;
        var (firstTag, tagColor) = post.Tags[0];
        _tag.Text = firstTag;
        _tag.Foreground = Look.GradientEnd[tagColor];
        _body.Text = post.Body;
        _progress.Fill = Look.Palette[card % Look.Palette.Length];
        _sparkline.Bind(card, PaletteArgb[post.Color]);
        for (int index = 0; index < _chips.Length; index++)
        {
            var (text, color) = post.Tags[index];
            _chips[index].Chip.Background = Look.ChipBackground[color];
            _chips[index].Text.Text = text;
            _chips[index].Text.Foreground = Look.GradientEnd[color];
        }
        for (int index = 0; index < _stats.Length; index++)
            _stats[index].Text = post.Stats[index];
        _badge.Visibility = card % 5 == 0 ? Visibility.Visible : Visibility.Collapsed;
        OnFrame(Clock.Frame);
    }

    private void OnFrame(int frame)
    {
        _percent.Text = $"{ProgressPermille(_card, frame) / 10}%";
        _progress.InvalidateVisual();
        _sparkline.InvalidateVisual();
        if (_badge.Visibility == Visibility.Visible)
            _tilt.Angle = BadgeDegrees(_card, frame);
    }
}

sealed class Sparkline(double strokeWidth) : FrameworkElement
{
    private static readonly Pen DefaultPen = CreateFrozenPen(Look.Black, 1);

    private int _card;
    private uint _argb;
    private Pen _line = DefaultPen;
    private Brush _fill = Look.Transparent;

    private static Pen CreateFrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }

    public void Bind(int card, uint argb)
    {
        _card = card;
        if (_argb == argb) return;
        _argb = argb;
        var color = Look.ColorFromArgb(argb);
        _line = CreateFrozenPen(Look.FrozenBrush(argb), strokeWidth);
        var grad = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(0x40, color.R, color.G, color.B), 0),
                new GradientStop(Color.FromArgb(0x00, color.R, color.G, color.B), 1),
            ],
        };
        grad.Freeze();
        _fill = grad;
    }

    protected override void OnRender(DrawingContext context)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        int frame = Clock.Frame;
        double step = width / (SparkPoints - 1);
        var area = new StreamGeometry();
        var stroke = new StreamGeometry();
        using (var areaCtx = area.Open())
        using (var strokeCtx = stroke.Open())
        {
            areaCtx.BeginFigure(new Point(0, height), isFilled: true, isClosed: true);
            for (int index = 0; index < SparkPoints; index++)
            {
                var pt = new Point(index * step, height * (1 - SparkValue(_card, index, frame)));
                areaCtx.LineTo(pt, isStroked: false, isSmoothJoin: false);
                if (index == 0) strokeCtx.BeginFigure(pt, isFilled: false, isClosed: false);
                else strokeCtx.LineTo(pt, isStroked: true, isSmoothJoin: false);
            }
            areaCtx.LineTo(new Point(width, height), isStroked: false, isSmoothJoin: false);
        }
        area.Freeze();
        stroke.Freeze();
        context.DrawGeometry(_fill, null, area);
        context.DrawGeometry(null, _line, stroke);
    }
}

sealed class ClusterRow : Decorator
{
    private readonly Level _level;

    public ClusterRow(Look look, int depth)
    {
        Margin = new Thickness(8 * look.S, 0, 8 * look.S, 8 * look.S);
        _level = new Level(look, depth);
        Child = _level.View;
    }

    public void Bind(int cluster) => _level.Bind(cluster);

    sealed class Level
    {
        private readonly int _remaining;
        private readonly (Border Chip, TextBlock Text)[] _chips = new (Border, TextBlock)[3];
        private readonly Level? _next;

        public Border View { get; }

        public Level(Look look, int remaining)
        {
            _remaining = remaining;
            double s = look.S;
            var row = Look.Columns(_chips.Length, 2 * s);
            for (int chip = 0; chip < _chips.Length; chip++)
            {
                var text = look.Text(9, Look.White);
                text.TextWrapping = TextWrapping.Wrap;
                var border = Look.Rounded(null, 2 * s, new Thickness(0), text);
                border.VerticalAlignment = VerticalAlignment.Top;
                Look.Place(row, border, chip * 2);
                _chips[chip] = (border, text);
            }

            var stack = new StackPanel { Orientation = Orientation.Vertical };
            stack.Children.Add(row);
            if (remaining > 0)
            {
                _next = new Level(look, remaining - 1);
                _next.View.Margin = new Thickness(0, s, 0, 0);
                stack.Children.Add(_next.View);
            }
            View = Look.Rounded(Look.LevelBackground[remaining % 2], 4 * s, new Thickness(3 * s, s, s, s), stack);
        }

        public void Bind(int cluster)
        {
            for (int chip = 0; chip < _chips.Length; chip++)
            {
                _chips[chip].Text.Text = $"C{cluster}.L{_remaining}.{chip}";
                _chips[chip].Chip.Background = Look.Palette[(_remaining + chip + cluster) % Look.Palette.Length];
            }
            _next?.Bind(cluster);
        }
    }
}
