// The still wall tiers and deterministic coordinate/text generators matching
// `perf-data/src/wall.rs` bit for bit.

namespace PerfCompare;

public static class WallData
{
    static readonly (double Width, double Height)[] Tiers =
    [
        (64, 40), (54, 34), (46, 29), (40, 25), (34, 21), (30, 18), (26, 16), (22, 14), (19, 12), (16, 10),
        (14, 9), (12, 8), (10, 7), (8, 6), (7, 5), (6, 4), (5, 4), (5, 3), (4, 3), (3, 3),
    ];

    public const double DesktopWidth = 1280;
    public const double DesktopHeight = 820;
    public const double TopBarHeight = 56;
    public const double Gap = 1;
    public const double ClockHeight = 24;
    public const double ClockText = 14;
    public const double Corner = 2;
    public const double CursorWidth = 2;
    public const uint BackgroundArgb = 0xFF0F1220;
    public const uint TopBarArgb = 0xFF1E2A4A;

    public static (double Width, double Height) Tier(int tier) =>
        Tiers[Math.Clamp(tier, 1, Tiers.Length) - 1];

    public static (int Columns, int Rows) Grid((double Width, double Height) tier, double width, double height)
    {
        static int Fit(double space, double tile) => Math.Max(1, (int)Math.Floor((space - Gap) / (tile + Gap)));
        return (Fit(width, tier.Width), Fit(height, tier.Height));
    }

    public static string Label(int index) => index.ToString("D5");

    public static string Value(int index) =>
        ((unchecked((uint)index * 2654435761u) >> 22) % 1000).ToString("D3");

    public static int Cursor(int frame, int tiles) =>
        (int)((long)frame * 37 % Math.Max(tiles, 1));

    public static string Clock(int frame) => $"frame {frame:D6}";

    public static (double X, double Y) Origin(int index, int columns, (double Width, double Height) tier) =>
        (Gap + index % columns * (tier.Width + Gap), Gap + index / columns * (tier.Height + Gap));
}
