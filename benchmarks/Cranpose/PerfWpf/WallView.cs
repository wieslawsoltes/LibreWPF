using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PerfCompare;

namespace PerfWpf;

/// <summary>
/// Still wall in idiomatic WPF: tiles built once on a Canvas, under a clock line
/// whose text changes every frame, with a moving 2-pt white cursor outline moved
/// via TranslateTransform.
/// </summary>
public sealed class WallView : Grid, IPerfScreen
{
    const double WallWidth = WallData.DesktopWidth;
    const double WallHeight = WallData.DesktopHeight - WallData.TopBarHeight - WallData.ClockHeight;

    private readonly (double Width, double Height) _tier;
    private readonly int _columns;
    private readonly int _tiles;
    private readonly TextBlock _clock;
    private readonly TranslateTransform _cursorPlace = new();

    public WallView(int tierIndex)
    {
        _tier = WallData.Tier(tierIndex);
        (_columns, int rows) = WallData.Grid(_tier, WallWidth, WallHeight);
        _tiles = _columns * rows;
        Background = Look.WallBackground;
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(WallData.TopBarHeight, GridUnitType.Pixel) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(WallData.ClockHeight, GridUnitType.Pixel) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Children.Add(Look.TopBar("Still wall"));

        var look = new Look(1);
        _clock = look.Text(WallData.ClockText, Look.White);
        _clock.Margin = new Thickness(8, 0, 8, 0);
        _clock.VerticalAlignment = VerticalAlignment.Center;
        SetRow(_clock, 1);
        Children.Add(_clock);

        var wall = new Canvas { ClipToBounds = true };
        double height = _tier.Height;
        for (int index = 0; index < _tiles; index++)
        {
            var tile = new TileView(look, _tier.Width, height, height, height * 0.06);
            tile.Bind(index);
            tile.Background = Look.Palette[index % Look.Palette.Length];
            var (x, y) = WallData.Origin(index, _columns, _tier);
            Canvas.SetLeft(tile, x);
            Canvas.SetTop(tile, y);
            wall.Children.Add(tile);
        }

        wall.Children.Add(new Border
        {
            Width = _tier.Width,
            Height = height,
            CornerRadius = new CornerRadius(WallData.Corner),
            BorderBrush = Look.White,
            BorderThickness = new Thickness(WallData.CursorWidth),
            RenderTransform = _cursorPlace,
        });

        SetRow(wall, 2);
        Children.Add(wall);
        Show(0);
    }

    public void OnAnimationFrame(int frame) => Show(frame);

    private void Show(int frame)
    {
        _clock.Text = WallData.Clock(frame);
        var (x, y) = WallData.Origin(WallData.Cursor(frame, _tiles), _columns, _tier);
        _cursorPlace.X = x;
        _cursorPlace.Y = y;
    }
}
