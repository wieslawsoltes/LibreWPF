using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Xml.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using PerfCompare;
using Path = System.IO.Path;

namespace PerfWpf;

sealed class ChatFeed
{
    private readonly BlockingCollection<ChatToken>? _tokens;
    private int _inlineCount;

    public ChatFeed()
    {
        if (!OperatingSystem.IsBrowser())
        {
            _tokens = new(ChatData.TokensPerFrame * 4);
            new Thread(Run) { IsBackground = true, Name = "chat-data" }.Start();
        }
    }

    private void Run()
    {
        int count = 0;
        while (true)
        {
            count += 1;
            _tokens!.Add(ChatData.TokenAfter(count));
        }
    }

    public bool TryTake(out ChatToken token)
    {
        if (_tokens is not null)
        {
            return _tokens.TryTake(out token);
        }

        _inlineCount += 1;
        token = ChatData.TokenAfter(_inlineCount);
        return true;
    }
}

static class ChatAssets
{
    public static readonly Lazy<BitmapSource[]> Gif = new(() =>
    {
        byte[] gifBytes;
        string diskPath = Path.Combine(Launch.ChatFolder, "spin.gif");
        if (File.Exists(diskPath))
        {
            gifBytes = File.ReadAllBytes(diskPath);
        }
        else
        {
            var asm = typeof(ChatAssets).Assembly;
            string? resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("spin.gif", StringComparison.OrdinalIgnoreCase));
            if (resName is null)
                throw new FileNotFoundException("spin.gif not found on disk or embedded resources.", diskPath);
            using Stream s = asm.GetManifestResourceStream(resName)!;
            gifBytes = new byte[s.Length];
            s.ReadExactly(gifBytes);
        }
        var (width, height, frames) = ChatGif.Decode(gifBytes);
        return frames.Select(rgba =>
        {
            var bgra = new byte[rgba.Length];
            for (int i = 0; i < rgba.Length; i += 4)
            {
                bgra[i] = rgba[i + 2];
                bgra[i + 1] = rgba[i + 1];
                bgra[i + 2] = rgba[i];
                bgra[i + 3] = rgba[i + 3];
            }
            var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4);
            bmp.Freeze();
            return bmp;
        }).ToArray();
    });

    public static Canvas Spinner()
    {
        XElement svg;
        string diskPath = Path.Combine(Launch.ChatFolder, "progress.svg");
        if (File.Exists(diskPath))
        {
            svg = XDocument.Load(diskPath).Root!;
        }
        else
        {
            var asm = typeof(ChatAssets).Assembly;
            string? resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("progress.svg", StringComparison.OrdinalIgnoreCase));
            using Stream s = asm.GetManifestResourceStream(resName!)!;
            svg = XDocument.Load(s).Root!;
        }
        var canvas = new Canvas
        {
            Width = double.Parse(svg.Attribute("width")!.Value, CultureInfo.InvariantCulture),
            Height = double.Parse(svg.Attribute("height")!.Value, CultureInfo.InvariantCulture),
        };
        foreach (var path in svg.Elements().Where(e => e.Name.LocalName == "path"))
        {
            var geom = Geometry.Parse(path.Attribute("d")!.Value);
            geom.Freeze();
            var stroke = new SolidColorBrush((Color)ColorConverter.ConvertFromString(path.Attribute("stroke")!.Value));
            stroke.Freeze();
            canvas.Children.Add(new System.Windows.Shapes.Path
            {
                Data = geom,
                Stroke = stroke,
                StrokeThickness = double.Parse(path.Attribute("stroke-width")!.Value, CultureInfo.InvariantCulture),
                StrokeStartLineCap = path.Attribute("stroke-linecap")?.Value == "round" ? PenLineCap.Round : PenLineCap.Flat,
                StrokeEndLineCap = path.Attribute("stroke-linecap")?.Value == "round" ? PenLineCap.Round : PenLineCap.Flat,
            });
        }
        return canvas;
    }
}

sealed class ChatState
{
    public int LastBlock { get; set; } = -1;
    public int LastShown { get; set; }
    public int Shown(int index) => index == LastBlock ? LastShown : int.MaxValue;
}

interface IChatBlock
{
    void Bind(int index, int shown);
}

public sealed class ChatView : Grid
{
    private readonly ChatFeed _feed = new();
    private readonly ChatState _state = new();
    private readonly ObservableCollection<int> _blocks = [];
    private readonly Blocks _list;
    private ScrollViewer? _scroller;
    private readonly TextBlock _status;
    private readonly LinearGradientBrush _shimmer;
    private readonly RotateTransform _turn = new();

    public ChatView()
    {
        Width = ChatData.Width;
        Background = Look.FrozenBrush(ChatData.BackgroundArgb);
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(ChatData.StatusHeight, GridUnitType.Pixel) });

        _list = new Blocks(_state)
        {
            ItemsSource = _blocks,
            Padding = new Thickness(8, 8, 8, 0),
            Template = Look.CreateVirtualizedScrollTemplate(),
        };
        _list.Loaded += (_, _) =>
        {
            _scroller ??= Look.FindScrollViewer(_list);
            if (_scroller != null)
            {
                _scroller.ScrollChanged += (_, e) =>
                {
                    if (e.ExtentHeightChange != 0) _scroller.ScrollToEnd();
                };
            }
        };
        Children.Add(_list);

        var spinner = new Viewbox
        {
            Width = ChatData.SpinnerSize,
            Height = ChatData.SpinnerSize,
            Child = ChatAssets.Spinner(),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _turn,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _shimmer = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            SpreadMethod = GradientSpreadMethod.Repeat,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(ChatData.ShimmerSpan, 0),
            GradientStops =
            [
                new GradientStop(Look.ColorFromArgb(ChatData.ShimmerDimArgb), 0),
                new GradientStop(Look.ColorFromArgb(ChatData.ShimmerBrightArgb), 0.5),
                new GradientStop(Look.ColorFromArgb(ChatData.ShimmerDimArgb), 1),
            ],
        };
        _status = new Look(1).Text(ChatData.Text, _shimmer);
        _status.LineHeight = ChatData.Text * 1.4;
        _status.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        _status.VerticalAlignment = VerticalAlignment.Center;

        var line = Look.HStack(6, spinner, _status);
        line.Margin = new Thickness(8, 0, 8, 0);
        line.VerticalAlignment = VerticalAlignment.Center;
        var bar = new Border { Background = Look.FrozenBrush(ChatData.PanelArgb), Child = line };
        SetRow(bar, 1);
        Children.Add(bar);

        Clock.Follow(this, Show);
    }

    private void Show(int frame)
    {
        _turn.Angle = frame * ChatData.SpinDegrees;
        double start = frame * ChatData.ShimmerStep % ChatData.ShimmerSpan;
        _shimmer.StartPoint = new Point(start, 0);
        _shimmer.EndPoint = new Point(start + ChatData.ShimmerSpan, 0);

        ChatToken? last = null;
        for (int taken = 0; taken < ChatData.TokensPerFrame && _feed.TryTake(out var token); taken++)
            last = token;
        if (last is not { } arrived) return;

        int before = _state.LastBlock;
        _state.LastBlock = arrived.Block;
        _state.LastShown = arrived.Shown;
        _status.Text = ChatData.Status(arrived);

        if (before >= 0 && before != arrived.Block &&
            _list.ItemContainerGenerator.ContainerFromIndex(before) is IChatBlock whole)
        {
            whole.Bind(before, int.MaxValue);
        }
        while (_blocks.Count <= arrived.Block) _blocks.Add(_blocks.Count);
        if (_list.ItemContainerGenerator.ContainerFromIndex(arrived.Block) is IChatBlock grown)
            grown.Bind(arrived.Block, arrived.Shown);
    }

    sealed class Blocks : ItemsControl
    {
        private readonly ChatState _state;

        public Blocks(ChatState state)
        {
            _state = state;
            VirtualizingPanel.SetIsVirtualizing(this, true);
            VirtualizingPanel.SetVirtualizationMode(this, VirtualizationMode.Recycling);
            VirtualizingPanel.SetScrollUnit(this, ScrollUnit.Pixel);
            ScrollViewer.SetCanContentScroll(this, true);
            ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        }

        protected override bool IsItemItsOwnContainerOverride(object item) => item is BlockSlot;

        protected override DependencyObject GetContainerForItemOverride() => new BlockSlot();

        protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
        {
            base.PrepareContainerForItemOverride(element, item);
            if (element is BlockSlot slot && item is int index)
                slot.Bind(index, _state.Shown(index));
        }
    }

    sealed class BlockSlot : Decorator, IChatBlock
    {
        private readonly FrameworkElement?[] _byPlace = new FrameworkElement?[ChatData.Turn.Length];

        public void Bind(int index, int shown)
        {
            int place = index % ChatData.Turn.Length;
            var control = _byPlace[place];
            if (control is null)
            {
                control = CreateBlock(ChatData.Turn[place]);
                _byPlace[place] = control;
            }
            if (!ReferenceEquals(Child, control)) Child = control;
            ((IChatBlock)control).Bind(index, shown);
        }

        private static FrameworkElement CreateBlock(ChatBlock block) => block.Kind switch
        {
            ChatKind.User => new UserBlock(block.Text),
            ChatKind.Heading => new TypedBlock(block.Text, heading: true),
            ChatKind.Paragraph => new TypedBlock(block.Text, heading: false),
            ChatKind.Code => new CodeBlock(block.Text),
            ChatKind.Table => new TableBlock(block.Rows!),
            ChatKind.Gif => new GifBlock(),
            _ => new ButtonsBlock(block.Labels!),
        };
    }
}

sealed class UserBlock : Border, IChatBlock
{
    public UserBlock(string text)
    {
        var line = new Look(1).Text(ChatData.Text, Look.White);
        line.Text = text;
        line.LineHeight = ChatData.Text * 1.4;
        line.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        line.TextWrapping = TextWrapping.Wrap;
        Background = Look.FrozenBrush(ChatData.UserArgb);
        CornerRadius = new CornerRadius(10);
        Padding = new Thickness(10, 6, 10, 6);
        HorizontalAlignment = HorizontalAlignment.Right;
        Margin = new Thickness(0, 0, 0, 8);
        Child = line;
    }

    public void Bind(int index, int shown) { }
}

sealed class TypedBlock : TextBlock, IChatBlock
{
    private readonly string _text;
    private int _turn = -1;
    private int _chars = -1;

    public TypedBlock(string text, bool heading)
    {
        _text = text;
        FontFamily = DeviceFonts.Roboto;
        FontSize = heading ? ChatData.HeadingText : ChatData.Text;
        FontWeight = heading ? FontWeights.Bold : FontWeights.Normal;
        LineHeight = FontSize * 1.4;
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        Foreground = Look.White;
        TextWrapping = TextWrapping.Wrap;
        Margin = new Thickness(0, 0, 0, 8);
    }

    public void Bind(int index, int shown)
    {
        int now = ChatData.ShownChars(_text, shown);
        int turn = ChatData.TurnOf(index);
        if (_turn == turn && _chars == now) return;
        _turn = turn;
        _chars = now;
        Text = $"{ChatData.TurnLabel(turn)} {_text.AsSpan(0, now)}";
    }
}

sealed class CodeBlock : Border, IChatBlock
{
    private static readonly Brush CommentBrush = Look.FrozenBrush(ChatData.CodeArgb(CodeKind.Comment));
    private static readonly Brush KeywordBrush = Look.FrozenBrush(ChatData.CodeArgb(CodeKind.Keyword));
    private static readonly Brush TextBrush = Look.FrozenBrush(ChatData.CodeArgb(CodeKind.Text));
    private static readonly Brush NumberBrush = Look.FrozenBrush(ChatData.CodeArgb(CodeKind.Number));

    private readonly string _code;
    private readonly Run _head = new() { Foreground = CommentBrush };
    private readonly List<(Run Run, string Text, int Start)> _runs = [];
    private int _turn = -1;
    private int _chars;

    public CodeBlock(string code)
    {
        _code = code;
        var body = new TextBlock
        {
            FontFamily = DeviceFonts.Mono,
            FontSize = ChatData.CodeText,
            LineHeight = ChatData.CodeText * 1.4,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Foreground = Look.White,
            TextWrapping = TextWrapping.Wrap,
        };
        body.Inlines.Add(_head);
        int at = 0;
        foreach (var span in ChatData.CodeSpans(code))
        {
            Add(body, code[at..span.Start], Look.White, at);
            Add(body, code[span.Start..span.End], Tint(span.Kind), span.Start);
            at = span.End;
        }
        Add(body, code[at..], Look.White, at);
        Background = Look.FrozenBrush(ChatData.PanelArgb);
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(8);
        Margin = new Thickness(0, 0, 0, 8);
        Child = body;
    }

    private static Brush Tint(CodeKind kind) => kind switch
    {
        CodeKind.Keyword => KeywordBrush,
        CodeKind.Text => TextBrush,
        CodeKind.Number => NumberBrush,
        _ => CommentBrush,
    };

    private void Add(TextBlock body, string text, Brush color, int start)
    {
        if (text.Length == 0) return;
        var run = new Run { Foreground = color };
        body.Inlines.Add(run);
        _runs.Add((run, text, start));
    }

    public void Bind(int index, int shown)
    {
        int turn = ChatData.TurnOf(index);
        if (_turn != turn)
        {
            _turn = turn;
            _head.Text = $"// {ChatData.TurnLabel(turn)}\n";
        }
        int now = ChatData.ShownChars(_code, shown);
        int low = Math.Min(_chars, now);
        int high = Math.Max(_chars, now);
        foreach (var (run, text, start) in _runs)
        {
            if (start + text.Length <= low || start >= high) continue;
            int visible = Math.Clamp(now - start, 0, text.Length);
            run.Text = visible == text.Length ? text : text[..visible];
        }
        _chars = now;
    }
}

sealed class TableBlock : StackPanel, IChatBlock
{
    private readonly Border[] _rows;

    public TableBlock(string[][] cells)
    {
        Orientation = Orientation.Vertical;
        Margin = new Thickness(0, 0, 0, 8);
        var look = new Look(1);
        var panel = Look.FrozenBrush(ChatData.PanelArgb);
        _rows = cells.Select((row, index) =>
        {
            var line = new Grid();
            for (int c = 0; c < 4; c++)
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int column = 0; column < row.Length; column++)
            {
                var cell = look.Text(ChatData.CodeText, Look.White, bold: index == 0);
                cell.Text = row[column];
                cell.LineHeight = ChatData.CodeText * 1.4;
                cell.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
                Grid.SetColumn(cell, column);
                line.Children.Add(cell);
            }
            return new Border
            {
                Background = index == 0 || index % 2 == 1 ? panel : null,
                Padding = new Thickness(6, 3, 6, 3),
                Child = line,
            };
        }).ToArray();
    }

    public void Bind(int index, int shown)
    {
        int count = Math.Min(shown, _rows.Length);
        while (Children.Count > count) Children.RemoveAt(Children.Count - 1);
        while (Children.Count < count) Children.Add(_rows[Children.Count]);
    }
}

sealed class GifBlock : Image, IChatBlock
{
    private readonly BitmapSource[] _frames = ChatAssets.Gif.Value;
    private int _current = -1;

    public GifBlock()
    {
        Width = ChatData.GifSize;
        Height = ChatData.GifSize;
        HorizontalAlignment = HorizontalAlignment.Left;
        Margin = new Thickness(0, 0, 0, 8);
        Clock.Follow(this, Show);
    }

    public void Bind(int index, int shown) => Show(Clock.Frame);

    private void Show(int frame)
    {
        int next = ChatData.GifFrame(frame, _frames.Length);
        if (next == _current) return;
        _current = next;
        Source = _frames[next];
    }
}

sealed class ButtonsBlock : StackPanel, IChatBlock
{
    private static readonly Brush ButtonFill = Look.FrozenBrush(ChatData.UserArgb);

    public ButtonsBlock(string[] labels)
    {
        Orientation = Orientation.Horizontal;
        Margin = new Thickness(0, 0, 0, 8);
        for (int i = 0; i < labels.Length; i++)
        {
            Children.Add(new Button
            {
                Content = labels[i],
                Background = ButtonFill,
                Foreground = Look.White,
                FontFamily = DeviceFonts.Roboto,
                FontSize = ChatData.Text,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(10, 6, 10, 6),
                BorderThickness = new Thickness(0),
                Margin = i > 0 ? new Thickness(8, 0, 0, 0) : default,
            });
        }
    }

    public void Bind(int index, int shown) { }
}
