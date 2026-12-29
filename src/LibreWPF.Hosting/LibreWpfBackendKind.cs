namespace LibreWPF.Hosting;

/// <summary>
/// Selects the pluggable LibreWPF windowing, rendering, and compositor backend provider.
/// </summary>
public enum LibreWpfBackendKind
{
    Auto = 0,
    FerroUI = 1,
    ProGPU = 2,
}

/// <summary>
/// Selects the native or headless OS windowing backend used by a hosting provider.
/// </summary>
public enum LibreWpfWindowBackendKind
{
    Auto = 0,
    Headless = 1,
    Win32 = 2,
    MacOS = 3,
    Wayland = 4,
    X11 = 5,
    Vnc = 6,
    Android = 7,
    IOS = 8,
    Browser = 9,
    LinuxFb = 10,
}

/// <summary>
/// Selects the 2D rendering / compositor rasterization backend.
/// </summary>
public enum LibreWpfRenderBackendKind
{
    Auto = 0,
    Skia = 1,
    VelloCpu = 2,
    VelloHybrid = 3,
    VelloGpu = 4,
    Direct2D = 5,
    Quartz = 6,
    ProGpu = 7,
    ProGpuRust = 8,
    SoftwareHeadless = 9,
    SkiaGraphite = 10,
}

/// <summary>
/// Capability bitmask advertised by a registered <see cref="ILibreWpfBackendProvider"/>.
/// </summary>
[Flags]
public enum LibreWpfBackendCapabilities : ulong
{
    None = 0,
    HeadlessWindowing = 1UL << 0,
    NativeWindowing = 1UL << 1,
    RetainedCompositor = 1UL << 2,
    ImmediateDrawing = 1UL << 3,
    NativeHitTesting = 1UL << 4,
    Animations = 1UL << 5,
    OffscreenReadback = 1UL << 6,
    TextMeasurement = 1UL << 7,
    GeometryOperations = 1UL << 8,
    BitmapDecode = 1UL << 9,
    Clipboard = 1UL << 10,
    Screens = 1UL << 11,
    Ime = 1UL << 12,
    MultiWindow = 1UL << 13,
    UiQuadBatching = 1UL << 14,
}

public enum LibreWpfWindowState
{
    Normal = 0,
    Minimized = 1,
    Maximized = 2,
    FullScreen = 3,
}

public enum LibreWpfWindowBorderStyle
{
    None = 0,
    BorderOnly = 1,
    Full = 2,
    Fixed = 3,
}

public enum LibreWpfCursorKind
{
    Arrow = 0,
    IBeam = 1,
    Wait = 2,
    Cross = 3,
    UpArrow = 4,
    SizeWestEast = 5,
    SizeNorthSouth = 6,
    SizeAll = 7,
    No = 8,
    Hand = 9,
    AppStarting = 10,
    Help = 11,
    TopSide = 12,
    BottomSide = 13,
    LeftSide = 14,
    RightSide = 15,
    TopLeftCorner = 16,
    TopRightCorner = 17,
    BottomLeftCorner = 18,
    BottomRightCorner = 19,
    DragMove = 20,
    DragCopy = 21,
    DragLink = 22,
    None = 23,
}

public enum LibreWpfVisualKind : uint
{
    Container = 0,
    DrawList = 1,
    SolidColor = 2,
    Layer = 3,
}

public enum LibreWpfLineCap : uint
{
    Flat = 0,
    Round = 1,
    Square = 2,
}

public enum LibreWpfBlendMode : uint
{
    SourceOver = 1,
    Source = 2,
    Destination = 3,
    DestinationOver = 4,
    SourceIn = 5,
    DestinationIn = 6,
    SourceOut = 7,
    DestinationOut = 8,
    SourceAtop = 9,
    DestinationAtop = 10,
    Xor = 11,
    Plus = 12,
    Screen = 13,
    Overlay = 14,
    Darken = 15,
    Lighten = 16,
    ColorDodge = 17,
    ColorBurn = 18,
    HardLight = 19,
    SoftLight = 20,
    Difference = 21,
    Exclusion = 22,
    Multiply = 23,
    Hue = 24,
    Saturation = 25,
    Color = 26,
    Luminosity = 27,
}

public enum LibreWpfAnimationProperty : uint
{
    All = 0,
    X = 1,
    Y = 2,
    Width = 3,
    Height = 4,
    Opacity = 5,
    TranslateX = 6,
    TranslateY = 7,
    ScaleX = 8,
    ScaleY = 9,
    RotationRad = 10,
}

public enum LibreWpfEasingKind : uint
{
    Linear = 0,
    EaseInQuad = 1,
    EaseOutQuad = 2,
    EaseInOutQuad = 3,
    EaseInCubic = 4,
    EaseOutCubic = 5,
    EaseInOutCubic = 6,
    EaseOutExpo = 7,
}
