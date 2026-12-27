using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using PerfCompare;
using static PerfCompare.PerfData;

namespace PerfWpf;

/// <summary>Shared frozen WPF brushes, fonts, and layout helpers at one tier's scale.</summary>
public sealed class Look
{
    public static readonly Brush White = Brushes.White;
    public static readonly Brush Black = Brushes.Black;
    public static readonly Brush Transparent = Brushes.Transparent;
    public static readonly Brush Ink = FrozenBrush(0xFF111827);
    public static readonly Brush Body = FrozenBrush(0xFF374151);
    public static readonly Brush Muted = FrozenBrush(0xFF6B7280);
    public static readonly Brush Hairline = FrozenBrush(0xFFE5E7EB);
    public static readonly Brush Panel = FrozenBrush(0xFFE2E8F0);
    public static readonly Brush Up = FrozenBrush(0xFF16A34A);
    public static readonly Brush Down = FrozenBrush(0xFFDC2626);
    public static readonly Brush TopBarFill = FrozenBrush(WallData.TopBarArgb);
    public static readonly Brush WallBackground = FrozenBrush(WallData.BackgroundArgb);
    public static readonly Brush GauntletBackground = FrozenBrush(0xFFEEF0F5);
    public static readonly Brush[] LevelBackground = [FrozenBrush(0xFFF1F5F9), FrozenBrush(0xFFCBD5E1)];
    public static readonly Brush[] Palette = PaletteArgb.Select(FrozenBrush).ToArray();
    public static readonly Brush[] ChipBackground = ChipBackgroundArgb.Select(FrozenBrush).ToArray();
    public static readonly Brush[] GradientEnd = GradientEndArgb.Select(FrozenBrush).ToArray();

    public double S { get; }
    public DropShadowEffect CardShadow { get; }

    public Look(double scale)
    {
        S = scale;
        var shadow = new DropShadowEffect
        {
            Color = Colors.Black,
            Direction = 270,
            ShadowDepth = scale,
            BlurRadius = 3 * scale,
            Opacity = 0x3D / 255.0,
            RenderingBias = RenderingBias.Performance,
        };
        shadow.Freeze();
        CardShadow = shadow;
    }

    public static Color ColorFromArgb(uint argb) => Color.FromArgb(
        (byte)(argb >> 24),
        (byte)(argb >> 16),
        (byte)(argb >> 8),
        (byte)argb);

    public static SolidColorBrush FrozenBrush(uint argb)
    {
        var brush = new SolidColorBrush(ColorFromArgb(argb));
        brush.Freeze();
        return brush;
    }

    public TextBlock Text(double size, Brush color, bool bold = false) => new()
    {
        FontFamily = DeviceFonts.Roboto,
        FontSize = Math.Max(0.5, size * S),
        Foreground = color,
        FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
    };

    public TextBlock Paragraph(double size, Brush color, int maxLines, bool bold = false)
    {
        double fontSize = Math.Max(0.5, size * S);
        double lineHeight = fontSize * 1.4;
        var text = new TextBlock
        {
            FontFamily = DeviceFonts.Roboto,
            FontSize = fontSize,
            Foreground = color,
            FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
            LineHeight = lineHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = Math.Ceiling(lineHeight * maxLines + 0.5),
        };
        return text;
    }

    public static Border TopBar(string title)
    {
        var text = new TextBlock
        {
            FontFamily = DeviceFonts.Roboto,
            FontSize = 20,
            Foreground = White,
            FontWeight = FontWeights.Bold,
            Text = title,
            VerticalAlignment = VerticalAlignment.Center,
        };
        return new Border
        {
            Background = TopBarFill,
            Padding = new Thickness(16, 0, 16, 0),
            Child = text,
        };
    }

    public static Border Rounded(Brush? background, double radius, Thickness padding, UIElement child) => new()
    {
        Background = background,
        CornerRadius = new CornerRadius(radius),
        Padding = padding,
        Child = child,
    };

    public static Grid Columns(int count, double gap)
    {
        var grid = new Grid();
        for (var column = 0; column < count; column++)
        {
            if (column > 0) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(gap, GridUnitType.Pixel) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        return grid;
    }

    public static Grid Place(Grid grid, UIElement child, int column)
    {
        Grid.SetColumn(child, column);
        grid.Children.Add(child);
        return grid;
    }

    public static StackPanel VStack(double spacing, params FrameworkElement[] children)
    {
        var stack = new StackPanel { Orientation = Orientation.Vertical };
        for (int i = 0; i < children.Length; i++)
        {
            if (i > 0 && spacing > 0)
            {
                var m = children[i].Margin;
                children[i].Margin = new Thickness(m.Left, m.Top + spacing, m.Right, m.Bottom);
            }
            stack.Children.Add(children[i]);
        }
        return stack;
    }

    public static ControlTemplate CreateVirtualizedScrollTemplate()
    {
        var scrollViewer = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ScrollViewer");
        scrollViewer.SetValue(ScrollViewer.CanContentScrollProperty, true);
        scrollViewer.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        scrollViewer.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        scrollViewer.SetValue(ScrollViewer.FocusableProperty, false);
        scrollViewer.SetValue(Control.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var presenter = new FrameworkElementFactory(typeof(ItemsPresenter));
        scrollViewer.AppendChild(presenter);
        var template = new ControlTemplate(typeof(ItemsControl)) { VisualTree = scrollViewer };
        template.Seal();
        return template;
    }

    public static ScrollViewer? FindScrollViewer(ItemsControl control)
    {
        control.ApplyTemplate();
        if (control.Template?.FindName("PART_ScrollViewer", control) is ScrollViewer named)
            return named;
        if (VisualTreeHelper.GetChildrenCount(control) > 0 && VisualTreeHelper.GetChild(control, 0) is ScrollViewer child)
            return child;
        return null;
    }

    public static StackPanel HStack(double spacing, params FrameworkElement[] children)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal };
        for (int i = 0; i < children.Length; i++)
        {
            if (i > 0 && spacing > 0)
            {
                var m = children[i].Margin;
                children[i].Margin = new Thickness(m.Left + spacing, m.Top, m.Right, m.Bottom);
            }
            stack.Children.Add(children[i]);
        }
        return stack;
    }
}

/// <summary>One tile of the wall / patchwork: label over dot + value on a rounded fill.</summary>
public sealed class TileView : Border
{
    private readonly TextBlock _label;
    private readonly TextBlock _value;
    private readonly Border _spot;

    public TileView(Look look, double width, double height, double textHeight, double padding)
    {
        _label = look.Text(textHeight * 0.30, Look.White, bold: true);
        _value = look.Text(textHeight * 0.26, Look.White);
        double dot = textHeight * 0.22;
        _spot = new Border
        {
            Width = dot,
            Height = dot,
            CornerRadius = new CornerRadius(dot / 2),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, dot * 0.5, 0),
        };
        Width = width;
        Height = height;
        CornerRadius = new CornerRadius(WallData.Corner);
        Padding = new Thickness(padding);
        ClipToBounds = true;

        var bottomRow = new StackPanel { Orientation = Orientation.Horizontal };
        bottomRow.Children.Add(_spot);
        bottomRow.Children.Add(_value);

        var stack = new StackPanel { Orientation = Orientation.Vertical };
        stack.Children.Add(_label);
        stack.Children.Add(bottomRow);
        Child = stack;
    }

    public void Bind(int index)
    {
        var labelText = WallData.Label(index);
        if (_label.Text != labelText) _label.Text = labelText;
        var valueText = WallData.Value(index);
        if (_value.Text != valueText) _value.Text = valueText;
        _spot.Background = Look.ChipBackground[index / Look.Palette.Length % Look.ChipBackground.Length];
    }
}
