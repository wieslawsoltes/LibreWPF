using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace FerroUI.Host.Interop;

/// <summary>
/// ABI version, ring buffer magic numbers, and null handle constants matching <c>ferroui_host.h</c>.
/// </summary>
public static class FerroHostConstants
{
    public const uint AbiVersion = 1u;
    public const ulong HandleNull = 0UL;

    /// <summary>'FHE1' little-endian event ring magic.</summary>
    public const uint EventRingMagic = 0x31454846u;
    public const uint EventRingVersion = 1u;

    /// <summary>'FHS1' little-endian scene command ring magic.</summary>
    public const uint SceneRingMagic = 0x31534846u;
    public const uint SceneRingVersion = 1u;
}

/// <summary>
/// Packed <c>0xRRGGBBAA</c> color helpers matching <c>FERRO_HOST_RGBA(r, g, b, a)</c>.
/// A value of <c>0</c> denotes transparent / no fill / no stroke.
/// </summary>
public static class FerroHostColor
{
    public const uint Transparent = 0x00000000u;
    public const uint Black = 0x000000FFu;
    public const uint White = 0xFFFFFFFFu;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint FromRgba(byte r, byte g, byte b, byte a = 255)
        => ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Unpack(uint rgba8, out byte r, out byte g, out byte b, out byte a)
    {
        r = (byte)((rgba8 >> 24) & 0xFFu);
        g = (byte)((rgba8 >> 16) & 0xFFu);
        b = (byte)((rgba8 >> 8) & 0xFFu);
        a = (byte)(rgba8 & 0xFFu);
    }
}

/// <summary>
/// Status codes returned by FerroUI Host C ABI entry points (<c>0</c> = OK, negative = error).
/// </summary>
public enum FerroHostStatus : int
{
    Ok = 0,
    InvalidHandle = -1,
    InvalidArg = -2,
    Unsupported = -3,
    BufferTooSmall = -4,
    BackendError = -5,
    PanicCaught = -6,
    AbiMismatch = -7,
}

/// <summary>
/// Compiled capability flags returned by <c>ferro_host_capabilities()</c>.
/// </summary>
[Flags]
public enum FerroHostCapabilities : ulong
{
    None = 0,
    WinHeadless = 1UL << 0,
    WinX11 = 1UL << 1,
    WinWayland = 1UL << 2,
    WinWin32 = 1UL << 3,
    WinMacOS = 1UL << 4,
    WinVnc = 1UL << 5,
    RenVelloCpu = 1UL << 8,
    RenVelloHybrid = 1UL << 9,
    RenVelloGpu = 1UL << 10,
    RenSkia = 1UL << 11,
    RenDirect2D = 1UL << 12,
    RenQuartz = 1UL << 13,
    RenProGpu = 1UL << 14,
    RenProGpuRust = 1UL << 15,
    TextHarfBuzz = 1UL << 16,
    CompositorRetained = 1UL << 17,
    WinLinuxFb = 1UL << 18,
    WinIOS = 1UL << 19,
    WinAndroid = 1UL << 20,
    WinBrowser = 1UL << 21,
    RenSkiaGraphite = 1UL << 22,
    MobileNative = 1UL << 23,
    AsyncDialogs = 1UL << 24,
    DragDrop = 1UL << 25,
    RawSurfaceRebind = 1UL << 26,
}

public enum FerroHostWindowBackend : uint
{
    Auto = 0,
    Headless = 1,
    Win32 = 2,
    MacOS = 3,
    Wayland = 4,
    X11 = 5,
    Vnc = 6,
    LinuxFb = 7,
    IOS = 8,
    Android = 9,
    Browser = 10,
}

public enum FerroHostRenderBackend : uint
{
    Auto = 0,
    VelloCpu = 1,
    VelloHybrid = 2,
    VelloGpu = 3,
    Skia = 4,
    Direct2D = 5,
    Quartz = 6,
    ProGpu = 7,
    ProGpuRust = 8,
    SoftwareHeadless = 9,
    SkiaGraphite = 10,
}

public enum FerroHostWindowState : uint
{
    Normal = 0,
    Minimized = 1,
    Maximized = 2,
    FullScreen = 3,
}

public enum FerroHostWindowDecorations : uint
{
    None = 0,
    BorderOnly = 1,
    Full = 2,
}

[Flags]
public enum FerroHostWindowFlags : uint
{
    None = 0,
    Resizable = 1u << 0,
    Minimizable = 1u << 1,
    Maximizable = 1u << 2,
    Visible = 1u << 3,
    Topmost = 1u << 4,
    ShowInTaskbar = 1u << 5,
    ExtendClientArea = 1u << 6,
    HasPosition = 1u << 7,
    Transparent = 1u << 8,
    Popup = 1u << 9,
    InputTransparent = 1u << 10,
    NonActivating = 1u << 11,
    Default = Resizable | Minimizable | Maximizable | Visible | ShowInTaskbar,
}

public enum FerroHostZOrderMode : uint
{
    FrontActivate = 0,
    FrontNoActivate = 1,
    Back = 2,
}

public enum FerroHostLineJoin : uint
{
    Miter = 0,
    Bevel = 1,
    Round = 2,
}

public enum FerroHostGradientSpread : uint
{
    Pad = 0,
    Reflect = 1,
    Repeat = 2,
}

public enum FerroHostStandardCursor : uint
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

public enum FerroHostRawWindowKind : uint
{
    None = 0,
    Win32 = 1,
    AppKit = 2,
    UiKit = 3,
    Wayland = 4,
    Xlib = 5,
    Xcb = 6,
    AndroidNdk = 7,
    WebCanvas = 8,
    DrmGbm = 9,
    MetalLayer = 10,
    WebSelector = 11,
}

public enum FerroHostRawDisplayKind : uint
{
    None = 0,
    Windows = 1,
    AppKit = 2,
    UiKit = 3,
    Wayland = 4,
    Xlib = 5,
    Xcb = 6,
    Android = 7,
    Web = 8,
    Drm = 9,
}

public enum FerroHostEventKind : uint
{
    None = 0,
    Resized = 1,
    Moved = 2,
    ScaleFactorChanged = 3,
    Focused = 4,
    CloseRequested = 5,
    RedrawRequested = 6,
    WindowStateChanged = 7,
    Key = 8,
    TextInput = 9,
    PointerMoved = 10,
    PointerButton = 11,
    PointerWheel = 12,
    PointerEntered = 13,
    PointerLeft = 14,
    Ime = 15,
    UserEvent = 16,
    Destroyed = 17,
    Resumed = 18,
    Exiting = 19,
    PointerCancel = 20,
    Touch = 21,
    PinchGesture = 22,
    Suspended = 23,
    MemoryWarning = 24,
    ThemeChanged = 25,
    InsetsChanged = 26,
    InputPaneChanged = 27,
    BackRequested = 28,
    AsyncResult = 29,
    DragDrop = 30,
}

public enum FerroHostImeKind : uint
{
    Enabled = 0,
    Preedit = 1,
    Commit = 2,
    Disabled = 3,
}

public enum FerroHostVisualKind : uint
{
    Container = 0,
    DrawList = 1,
    SolidColor = 2,
    Layer = 3,
}

public enum FerroHostSceneOp : byte
{
    // Retained compositor scene ops (0x01..0x2F)
    VisualCreate = 0x01,
    VisualDestroy = 0x02,
    TargetSetRoot = 0x03,
    VisualClearChildren = 0x04,
    VisualAddChild = 0x05,
    VisualRemoveChild = 0x06,
    VisualSetBounds = 0x07,
    VisualSetTransform = 0x08,
    VisualSetOpacity = 0x09,
    VisualSetVisible = 0x0A,
    VisualSetClipRect = 0x0B,
    VisualSetSolidColor = 0x0C,
    VisualBeginDrawList = 0x0D,
    VisualEndDrawList = 0x0E,
    VisualSetTag = 0x0F,
    VisualSetHitTestVisible = 0x10,
    VisualSetBlurEffect = 0x11,
    VisualSetDropShadow = 0x12,
    TargetSetClearColor = 0x13,
    VisualSetClipGeometry = 0x14,

    // Immediate / draw-list 2D ops (0x30..0x5F)
    DrawClear = 0x30,
    DrawRect = 0x31,
    DrawEllipse = 0x32,
    DrawLine = 0x33,
    DrawGeometry = 0x34,
    DrawBitmap = 0x35,
    DrawTextUtf8 = 0x36,
    DrawGlyphRun = 0x37,
    DrawLinearGradientRect = 0x38,
    DrawUiQuads = 0x39,
    DrawRadialGradientRect = 0x3A,
    DrawGradientGeometry = 0x3B,
    DrawStrokeGeometryExt = 0x3C,
    DrawRoundedRectExt = 0x3D,
    DrawPositionedGlyphs = 0x5B,
    DrawPolyline = 0x5C,

    PushClipRect = 0x40,
    PushClipGeometry = 0x41,
    PushTransform = 0x42,
    PushOpacity = 0x43,
    PushBlendMode = 0x44,
    Pop = 0x45,
    PushOpacityMaskGradient = 0x46,
    PushOpacityMaskBitmap = 0x47,

    // Frame commit op (0x70)
    CommitAndRender = 0x70,
}

public enum FerroHostPathVerb : byte
{
    MoveTo = 0,
    LineTo = 1,
    QuadTo = 2,
    CubicTo = 3,
    ArcTo = 4,
    Close = 5,
}

public enum FerroHostFillRule : uint
{
    EvenOdd = 0,
    NonZero = 1,
}

public enum FerroHostGeometryCombineMode : uint
{
    Union = 0,
    Intersect = 1,
    Xor = 2,
    Exclude = 3,
}

[Flags]
public enum FerroHostCompositorFlags : uint
{
    None = 0,
    DisableDirtyRects = 1u << 0,
    DisableOcclusion = 1u << 1,
    ForceFullRedraw = 1u << 2,
}

public enum FerroHostAnimProperty : uint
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

public enum FerroHostEasingKind : uint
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

public enum FerroHostLineCap : uint
{
    Flat = 0,
    Round = 1,
    Square = 2,
}

public enum FerroHostBlendMode : uint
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

[Flags]
public enum FerroHostUiQuadFlags : uint
{
    None = 0,
    HasFill = 1u << 0,
    HasBorder = 1u << 1,
    HasClip = 1u << 2,
    IsRounded = 1u << 3,
}

// ============================================================================
// POD Interop Structs (Bit-for-Bit Layout Parity with include/ferroui_host.h)
// ============================================================================

/// <summary>16-byte header at offset 0 of an 'FHE1' event ring buffer.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FerroHostEventRingHeader
{
    public uint Magic;
    public uint Version;
    public uint EventCount;
    public uint TotalBytes;
}

/// <summary>28-byte inline UTF-8 payload embedded inside <see cref="FerroHostEventRecord"/>.</summary>
[InlineArray(28)]
public struct FerroHostInlineUtf828
{
    private byte _element0;
}

/// <summary>96-byte, 8-byte aligned POD event record inside an 'FHE1' event ring.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FerroHostEventRecord
{
    public FerroHostEventKind Kind;
    public uint Flags;
    public ulong Window;
    public ulong TimestampMs;
    public ulong U64_0;
    public ulong U64_1;
    public float F32_0;
    public float F32_1;
    public float F32_2;
    public float F32_3;
    public int I32_0;
    public int I32_1;
    public uint TextLen;
    public FerroHostInlineUtf828 TextUtf8;
}

/// <summary>16-byte header at offset 0 of an 'FHS1' scene command ring buffer.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FerroHostSceneRingHeader
{
    public uint Magic;
    public uint Version;
    public uint OpCount;
    public uint TotalBytes;
}

/// <summary>Window creation descriptor passed to <c>window_create</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FerroHostWindowDesc
{
    public uint StructSize;
    public FerroHostWindowFlags Flags;
    public byte* TitleUtf8;
    public uint TitleLen;
    public FerroHostWindowDecorations Decorations;
    public float Width;
    public float Height;
    public float MinWidth;
    public float MinHeight;
    public float MaxWidth;
    public float MaxHeight;
    public int X;
    public int Y;
    public FerroHostWindowState InitialState;
    public uint Reserved;

    public static FerroHostWindowDesc CreateDefault(float width = 800f, float height = 600f) => new()
    {
        StructSize = (uint)sizeof(FerroHostWindowDesc),
        Flags = FerroHostWindowFlags.Default,
        TitleUtf8 = null,
        TitleLen = 0,
        Decorations = FerroHostWindowDecorations.Full,
        Width = width,
        Height = height,
        MinWidth = 0f,
        MinHeight = 0f,
        MaxWidth = 0f,
        MaxHeight = 0f,
        X = 0,
        Y = 0,
        InitialState = FerroHostWindowState.Normal,
        Reserved = 0,
    };
}

/// <summary>40-byte window metrics snapshot returned by <c>window_get_metrics</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FerroHostWindowMetrics
{
    public float LogicalWidth;
    public float LogicalHeight;
    public uint PhysicalWidth;
    public uint PhysicalHeight;
    public float ScaleFactor;
    public float DesktopScaling;
    public int PosX;
    public int PosY;
    public FerroHostWindowState WindowState;
    public uint Flags;
}

/// <summary>32-byte platform native window/display handles for GPU surface interop.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FerroHostRawHandles
{
    public FerroHostRawWindowKind WindowKind;
    public FerroHostRawDisplayKind DisplayKind;
    public ulong WindowPtr;
    public ulong ExtraPtr;
    public ulong DisplayPtr;
}

/// <summary>48-byte display monitor geometry returned by <c>screens_enumerate</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FerroHostScreenInfo
{
    public int BoundsX;
    public int BoundsY;
    public int BoundsW;
    public int BoundsH;
    public int WorkX;
    public int WorkY;
    public int WorkW;
    public int WorkH;
    public float Scaling;
    public uint IsPrimary;
    public uint Orientation;
    public uint Pad;
}

/// <summary>16-byte renderer configuration passed to <c>renderer_create</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FerroHostRendererConfig
{
    public uint StructSize;
    public uint Flags;
    public ulong MaxGpuCacheBytes;

    public static FerroHostRendererConfig CreateDefault(ulong maxGpuCacheBytes = 0) => new()
    {
        StructSize = (uint)sizeof(FerroHostRendererConfig),
        Flags = 0,
        MaxGpuCacheBytes = maxGpuCacheBytes,
    };
}

/// <summary>16-byte retained compositor configuration passed to <c>compositor_create</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FerroHostCompositorConfig
{
    public uint StructSize;
    public FerroHostCompositorFlags Flags;
    public uint MaxDirtyRects;
    public uint Reserved;

    public static FerroHostCompositorConfig CreateDefault(
        FerroHostCompositorFlags flags = FerroHostCompositorFlags.None,
        uint maxDirtyRects = 0) => new()
    {
        StructSize = (uint)sizeof(FerroHostCompositorConfig),
        Flags = flags,
        MaxDirtyRects = maxDirtyRects,
        Reserved = 0,
    };
}

/// <summary>32-byte per-frame telemetry returned by <c>compositor_render_frame</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FerroHostFrameStats
{
    public uint DirtyRectCount;
    public uint VisualsRendered;
    public uint VisualsCulled;
    public uint DrawOpsExecuted;
    public ulong FrameTimeUs;
    public uint ActiveAnimations;
    public uint FullRedraw;
}

/// <summary>24-byte hit-test record returned by <c>target_hit_test_point</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FerroHostHitResult
{
    public uint VisualId;
    public uint Pad;
    public ulong UserTag;
    public float LocalX;
    public float LocalY;
}

/// <summary>16-byte floating-point rectangle returned by <c>geometry_get_bounds</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FerroHostRectF
{
    public float X;
    public float Y;
    public float Width;
    public float Height;
}

/// <summary>24-byte text layout metrics returned by <c>text_measure_utf8</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FerroHostTextMetrics
{
    public float Width;
    public float Height;
    public float Ascent;
    public float Descent;
    public float LineHeight;
    public uint LineCount;
}

[Flags]
public enum FerroHostInsetsFlags : uint
{
    None = 0,
    EdgeToEdge = 1u << 0,
    SystemBarVisible = 1u << 1,
    InputPaneOpen = 1u << 2,
}

[StructLayout(LayoutKind.Sequential)]
public struct FerroHostInsets
{
    public uint StructSize;
    public FerroHostInsetsFlags Flags;
    public float SafeLeft;
    public float SafeTop;
    public float SafeRight;
    public float SafeBottom;
    public float ImeX;
    public float ImeY;
    public float ImeWidth;
    public float ImeHeight;
    public uint SystemBarRgba8;
    public uint Reserved;
}

[Flags]
public enum FerroHostTextInputFlags : uint
{
    None = 0,
    Multiline = 1u << 0,
    Lowercase = 1u << 1,
    Uppercase = 1u << 2,
    AutoCapitalization = 1u << 3,
    Sensitive = 1u << 4,
    HasSuggestions = 1u << 5,
    ShowSuggestions = 1u << 6,
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct FerroHostTextInputOptions
{
    public uint StructSize;
    public uint ContentType;
    public uint ReturnKeyType;
    public FerroHostTextInputFlags Flags;
    public float CaretX;
    public float CaretY;
    public float CaretW;
    public float CaretH;

    public static FerroHostTextInputOptions CreateDefault() => new()
    {
        StructSize = (uint)sizeof(FerroHostTextInputOptions),
    };
}

[Flags]
public enum FerroHostThemeFlags : uint
{
    None = 0,
    Dark = 1u << 0,
    HighContrast = 1u << 1,
    ReducedMotion = 1u << 2,
    TransparencyEnabled = 1u << 3,
    BoldText = 1u << 4,
    AutoHideScrollBars = 1u << 5,
    EnergySaver = 1u << 6,
}

[StructLayout(LayoutKind.Sequential)]
public struct FerroHostThemeInfo
{
    public uint StructSize;
    public FerroHostThemeFlags Flags;
    public uint AccentRgba8;
    public uint Accent2Rgba8;
    public uint Accent3Rgba8;
    public float TextScaleFactor;
    public uint ContrastLevel;
    public uint Reserved;
}

public enum FerroHostFileDialogKind : uint
{
    OpenFile = 0,
    OpenFiles = 1,
    SaveFile = 2,
    PickFolder = 3,
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct FerroHostFileDialogDesc
{
    public uint StructSize;
    public FerroHostFileDialogKind Kind;
    public uint Flags;
    public uint TitleLen;
    public byte* TitleUtf8;
    public byte* SuggestedNameUtf8;
    public uint SuggestedNameLen;
    public uint FiltersLen;
    public byte* FiltersUtf8;
    public byte* InitialDirUtf8;
    public uint InitialDirLen;
    public uint Reserved;

    public static FerroHostFileDialogDesc CreateDefault(FerroHostFileDialogKind kind = FerroHostFileDialogKind.OpenFile) => new()
    {
        StructSize = (uint)sizeof(FerroHostFileDialogDesc),
        Kind = kind,
    };
}

/// <summary>8-byte linear gradient stop encoded in <see cref="FerroHostSceneOp.DrawLinearGradientRect"/>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FerroHostGradientStop
{
    public float Offset;
    public uint Rgba8;

    public FerroHostGradientStop(float offset, uint rgba8)
    {
        Offset = offset;
        Rgba8 = rgba8;
    }
}

/// <summary>
/// 120-byte GPU-aligned quad primitive matching <c>ferroui_rendering_contracts::UiQuad</c> bit-for-bit
/// for zero-copy <see cref="FerroHostSceneOp.DrawUiQuads"/> submission.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FerroHostUiQuad
{
    public float BoundsX;
    public float BoundsY;
    public float BoundsWidth;
    public float BoundsHeight;

    public float RadiusTopLeft;
    public float RadiusTopRight;
    public float RadiusBottomRight;
    public float RadiusBottomLeft;

    public float FillR;
    public float FillG;
    public float FillB;
    public float FillA;

    public float BorderR;
    public float BorderG;
    public float BorderB;
    public float BorderA;

    public float ClipX;
    public float ClipY;
    public float ClipWidth;
    public float ClipHeight;

    public float M11;
    public float M12;
    public float M21;
    public float M22;
    public float M31;
    public float M32;

    public float BorderWidth;
    public float Opacity;
    public uint DrawOrder;
    public FerroHostUiQuadFlags Flags;

    public static FerroHostUiQuad CreateSolidRect(
        float x,
        float y,
        float width,
        float height,
        float r,
        float g,
        float b,
        float a = 1f,
        float opacity = 1f) => new()
    {
        BoundsX = x,
        BoundsY = y,
        BoundsWidth = width,
        BoundsHeight = height,
        FillR = r,
        FillG = g,
        FillB = b,
        FillA = a,
        M11 = 1f,
        M22 = 1f,
        Opacity = opacity,
        Flags = FerroHostUiQuadFlags.HasFill,
    };
}

/// <summary>
/// Versioned C ABI function-pointer table returned by <c>ferro_host_get_api(1)</c>.
/// Field ordering and signatures MUST match <c>include/ferroui_host.h</c> exactly.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FerroHostApi
{
    public uint AbiVersion;
    public uint StructSize;

    // 1..3: Capabilities, Handle Lifetime & Diagnostics
    public delegate* unmanaged[Cdecl]<ulong> Capabilities;
    public delegate* unmanaged[Cdecl]<ulong, void> ReleaseAny;
    public delegate* unmanaged[Cdecl]<byte*, uint, uint> LastErrorUtf8;

    // 4..7: Event Loop & 'FHE1' Event Ring
    public delegate* unmanaged[Cdecl]<uint, ulong*, int> EventLoopCreate;
    public delegate* unmanaged[Cdecl]<ulong, uint, byte*, uint, uint*, int> EventLoopPump;
    public delegate* unmanaged[Cdecl]<ulong, int> EventLoopWake;
    public delegate* unmanaged[Cdecl]<ulong, ulong, ulong, int> EventLoopPostUserEvent;

    // 8..28: Windows, Raw Handles, Screens & Clipboard
    public delegate* unmanaged[Cdecl]<ulong, FerroHostWindowDesc*, ulong*, int> WindowCreate;
    public delegate* unmanaged[Cdecl]<ulong, int> WindowShow;
    public delegate* unmanaged[Cdecl]<ulong, int> WindowHide;
    public delegate* unmanaged[Cdecl]<ulong, byte*, uint, int> WindowSetTitleUtf8;
    public delegate* unmanaged[Cdecl]<ulong, float, float, int> WindowSetSize;
    public delegate* unmanaged[Cdecl]<ulong, int, int, int> WindowSetPosition;
    public delegate* unmanaged[Cdecl]<ulong, uint, int> WindowSetState;
    public delegate* unmanaged[Cdecl]<ulong, uint, int> WindowSetDecorations;
    public delegate* unmanaged[Cdecl]<ulong, uint, int> WindowSetTopmost;
    public delegate* unmanaged[Cdecl]<ulong, uint, int> WindowSetEnabled;
    public delegate* unmanaged[Cdecl]<ulong, ulong, int> WindowSetParent;
    public delegate* unmanaged[Cdecl]<ulong, uint, int> WindowSetCursor;
    public delegate* unmanaged[Cdecl]<ulong, uint, uint, int, int, byte*, uint, int> WindowSetCustomCursorRgba;
    public delegate* unmanaged[Cdecl]<ulong, uint, uint, byte*, uint, int> WindowSetIconRgba;
    public delegate* unmanaged[Cdecl]<ulong, float, float, float, float, int> WindowSetImeRect;
    public delegate* unmanaged[Cdecl]<ulong, int> WindowRequestRedraw;
    public delegate* unmanaged[Cdecl]<ulong, FerroHostWindowMetrics*, int> WindowGetMetrics;
    public delegate* unmanaged[Cdecl]<ulong, FerroHostRawHandles*, int> WindowGetRawHandles;
    public delegate* unmanaged[Cdecl]<ulong, FerroHostScreenInfo*, uint, uint*, int> ScreensEnumerate;
    public delegate* unmanaged[Cdecl]<ulong, byte*, uint, uint*, int> ClipboardGetTextUtf8;
    public delegate* unmanaged[Cdecl]<ulong, byte*, uint, int> ClipboardSetTextUtf8;

    // 29..39: Renderer, Retained Compositor, Targets & 'FHS1' Ring
    public delegate* unmanaged[Cdecl]<uint, FerroHostRendererConfig*, ulong*, int> RendererCreate;
    public delegate* unmanaged[Cdecl]<ulong, uint*, int> RendererGetBackend;
    public delegate* unmanaged[Cdecl]<ulong, FerroHostCompositorConfig*, ulong*, int> CompositorCreate;
    public delegate* unmanaged[Cdecl]<ulong, ulong, ulong*, int> TargetCreateForWindow;
    public delegate* unmanaged[Cdecl]<ulong, uint, uint, float, ulong*, int> TargetCreateOffscreen;
    public delegate* unmanaged[Cdecl]<ulong, uint, uint, float, int> TargetResize;
    public delegate* unmanaged[Cdecl]<ulong, ulong, byte*, uint, int> CompositorSubmitRing;
    public delegate* unmanaged[Cdecl]<ulong, ulong, double, FerroHostFrameStats*, int> CompositorRenderFrame;
    public delegate* unmanaged[Cdecl]<ulong, byte*, uint, uint*, uint*, uint*, int> TargetReadPixelsRgba;
    public delegate* unmanaged[Cdecl]<ulong, byte*, uint, uint*, int> TargetEncodePng;
    public delegate* unmanaged[Cdecl]<ulong, float, float, FerroHostHitResult*, uint, uint*, int> TargetHitTestPoint;

    // 40..48: Bitmaps, Geometries, Text Measurement & Glyph Runs
    public delegate* unmanaged[Cdecl]<ulong, uint, uint, uint, byte*, uint, ulong*, int> BitmapCreateRgba;
    public delegate* unmanaged[Cdecl]<ulong, byte*, uint, ulong*, int> BitmapDecode;
    public delegate* unmanaged[Cdecl]<ulong, uint*, uint*, int> BitmapGetSize;
    public delegate* unmanaged[Cdecl]<ulong, byte*, uint, float*, uint, uint, ulong*, int> GeometryCreatePath;
    public delegate* unmanaged[Cdecl]<ulong, ulong, ulong, uint, ulong*, int> GeometryCombine;
    public delegate* unmanaged[Cdecl]<ulong, float, float, float, uint*, int> GeometryHitTest;
    public delegate* unmanaged[Cdecl]<ulong, FerroHostRectF*, int> GeometryGetBounds;
    public delegate* unmanaged[Cdecl]<ulong, byte*, uint, float, uint, uint, byte*, uint, float, FerroHostTextMetrics*, int> TextMeasureUtf8;
    public delegate* unmanaged[Cdecl]<ulong, byte*, uint, float, uint, uint, byte*, uint, ulong*, int> GlyphRunCreateUtf8;

    // 49..51: Declarative Visual Animations
    public delegate* unmanaged[Cdecl]<ulong, ulong, uint, uint, float, float, double, uint, int> AnimationStartScalar;
    public delegate* unmanaged[Cdecl]<ulong, ulong, uint, uint, float, float, float, float, float, float, int> AnimationStartSpring;
    public delegate* unmanaged[Cdecl]<ulong, ulong, uint, uint, int> AnimationStop;

    // 52..61: Additive Windowing, Chrome, Font & Positioned GlyphRun Extensions
    // (Appended after original 51 slots; callers verify `StructSize` before dereferencing.)
    public delegate* unmanaged[Cdecl]<ulong, int> WindowActivate;
    public delegate* unmanaged[Cdecl]<ulong, uint, int> WindowSetImeActive;
    public delegate* unmanaged[Cdecl]<ulong, float, float, float, float, int> WindowSetSizeConstraints;
    public delegate* unmanaged[Cdecl]<ulong, float, int> WindowSetOpacity;
    public delegate* unmanaged[Cdecl]<ulong, uint, uint, int> WindowSetChromeFlags;
    public delegate* unmanaged[Cdecl]<ulong, uint, int> WindowSetZOrder;
    public delegate* unmanaged[Cdecl]<ulong, float, float, int*, int*, int> WindowPointToScreen;
    public delegate* unmanaged[Cdecl]<ulong, int> WindowBeginMoveDrag;
    public delegate* unmanaged[Cdecl]<ulong, byte*, uint, uint, ulong*, int> FontLoadBytes;
    public delegate* unmanaged[Cdecl]<ulong, ulong, float, ushort*, float*, float*, uint, float, float, ulong*, int> GlyphRunCreatePositioned;

    // 62..64: Additive Fused Submit+Render, External Raw Surface & Batch Destroy
    public delegate* unmanaged[Cdecl]<ulong, ulong, byte*, uint, double, FerroHostFrameStats*, int> CompositorSubmitAndRenderRing;
    public delegate* unmanaged[Cdecl]<ulong, FerroHostRawHandles*, uint, uint, float, ulong*, int> TargetCreateForRawHandle;
    public delegate* unmanaged[Cdecl]<ulong*, uint, int> DestroyBatch;

    // 65..74: Additive Mobile, Browser & Native Platform Integration Extensions (v1.3)
    public delegate* unmanaged[Cdecl]<ulong, FerroHostRawHandles*, uint, uint, float, int> TargetSetRawHandle;
    public delegate* unmanaged[Cdecl]<ulong, FerroHostEventRecord*, uint, int> EventLoopInjectEvents;
    public delegate* unmanaged[Cdecl]<ulong, FerroHostInsets*, int> WindowGetInsets;
    public delegate* unmanaged[Cdecl]<ulong, FerroHostTextInputOptions*, int> WindowSetTextInputOptions;
    public delegate* unmanaged[Cdecl]<ulong, FerroHostThemeInfo*, int> PlatformGetTheme;
    public delegate* unmanaged[Cdecl]<ulong, uint, int> WindowSetBackHandled;
    public delegate* unmanaged[Cdecl]<ulong, byte*, uint, int> PlatformLaunchUriUtf8;
    public delegate* unmanaged[Cdecl]<ulong, uint, uint, int> WindowHapticFeedback;
    public delegate* unmanaged[Cdecl]<ulong, ulong, FerroHostFileDialogDesc*, ulong*, int> PlatformOpenFileDialogAsync;
    public delegate* unmanaged[Cdecl]<ulong, ulong, byte*, uint, uint*, int> AsyncResultRead;
}

/// <summary>
/// Direct source-generated <see cref="LibraryImportAttribute"/> bootstrap P/Invokes for <c>ferroui_host_capi</c>.
/// Hot-path calls dispatch directly through the cached <see cref="FerroHostApi"/> function-pointer table.
/// </summary>
public static unsafe partial class FerroHostNative
{
    public const string LibraryName = "ferroui_host_capi";

    static FerroHostNative()
    {
        FerroHostLibraryLoader.EnsureDllImportResolverRegistered();
    }

    // Use DllImport with CallingConvention.Cdecl (under DisableRuntimeMarshalling=true)
    // rather than UnmanagedCallConvAttribute with CallConvs=[typeof(CallConvCdecl)]:
    // .NET 10 mono-aot-cross hits an sgen-alloc.c:409 assertion when decoding Type[]
    // custom attribute arguments on UnmanagedCallConvAttribute during browser-wasm AOT.
#pragma warning disable SYSLIB1054
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_get_api")]
    public static extern FerroHostApi* GetApi(uint abiVersion);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_capabilities")]
    public static extern ulong Capabilities();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_release_any")]
    public static extern void ReleaseAny(ulong handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_last_error_utf8")]
    public static extern uint LastErrorUtf8(byte* outBuf, uint capacity);
#pragma warning restore SYSLIB1054

    /// <summary>
    /// Static-linked Apple (<c>__Internal</c>) bootstrap entry point for iOS / MacCatalyst
    /// where <c>libferroui_host_capi.a</c> is linked directly into the main app executable.
    /// </summary>
    internal static class AppleStaticBootstrap
    {
#pragma warning disable SYSLIB1054
        [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_get_api")]
        internal static extern FerroHostApi* GetApi(uint abiVersion);
#pragma warning restore SYSLIB1054
    }

    /// <summary>
    /// Ensures Mono WebAssembly's <c>ManagedToNativeGenerator</c> emits every distinct
    /// interp-to-native (<c>wasm_m2n_invoke.g.h</c>) trampoline signature used by the
    /// <see cref="FerroHostApi"/> unmanaged function-pointer table (slots 1..74).
    /// Methods are never invoked directly; hot paths dispatch through <see cref="FerroHostApi"/>.
    /// </summary>
    internal static class WasmInteropSignatures
    {
#pragma warning disable SYSLIB1054
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_renderer_create")]
        internal static extern int Sig_IIII(uint a0, void* a1, ulong* a2);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_event_loop_wake")]
        internal static extern int Sig_IL(ulong a0);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_window_set_opacity")]
        internal static extern int Sig_ILF(ulong a0, float a1);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_window_set_size")]
        internal static extern int Sig_ILFF(ulong a0, float a1, float a2);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_window_set_ime_rect")]
        internal static extern int Sig_ILFFFF(ulong a0, float a1, float a2, float a3, float a4);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_geometry_hit_test")]
        internal static extern int Sig_ILFFFI(ulong a0, float a1, float a2, float a3, uint* a4);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_window_point_to_screen")]
        internal static extern int Sig_ILFFII(ulong a0, float a1, float a2, int* a3, int* a4);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_target_hit_test_point")]
        internal static extern int Sig_ILFFIII(ulong a0, float a1, float a2, void* a3, uint a4, uint* a5);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_window_set_state")]
        internal static extern int Sig_ILI(ulong a0, uint a1);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_window_create")]
        internal static extern int Sig_ILII(ulong a0, void* a1, ulong* a2);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_target_resize")]
        internal static extern int Sig_ILIIF(ulong a0, uint a1, uint a2, float a3);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_target_create_offscreen")]
        internal static extern int Sig_ILIIFI(ulong a0, uint a1, uint a2, float a3, ulong* a4);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_text_measure_utf8")]
        internal static extern int Sig_ILIIFIIIIFI(ulong a0, byte* a1, uint a2, float a3, uint a4, uint a5, byte* a6, uint a7, float a8, void* a9);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_glyph_run_create_utf8")]
        internal static extern int Sig_ILIIFIIIII(ulong a0, byte* a1, uint a2, float a3, uint a4, uint a5, byte* a6, uint a7, ulong* a8);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_screens_enumerate")]
        internal static extern int Sig_ILIII(ulong a0, void* a1, uint a2, uint* a3);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_target_set_raw_handle")]
        internal static extern int Sig_ILIIIF(ulong a0, void* a1, uint a2, uint a3, float a4);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_target_create_for_raw_handle")]
        internal static extern int Sig_ILIIIFI(ulong a0, void* a1, uint a2, uint a3, float a4, ulong* a5);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_event_loop_pump")]
        internal static extern int Sig_ILIIII(ulong a0, uint a1, byte* a2, uint a3, uint* a4);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_target_read_pixels_rgba")]
        internal static extern int Sig_ILIIIII(ulong a0, byte* a1, uint a2, uint* a3, uint* a4, uint* a5);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_window_set_custom_cursor_rgba")]
        internal static extern int Sig_ILIIIIII(ulong a0, uint a1, uint a2, int a3, int a4, byte* a5, uint a6);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_window_set_parent")]
        internal static extern int Sig_ILL(ulong a0, ulong a1);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_compositor_render_frame")]
        internal static extern int Sig_ILLDI(ulong a0, ulong a1, double a2, void* a3);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_glyph_run_create_positioned")]
        internal static extern int Sig_ILLFIIIIFFI(ulong a0, ulong a1, float a2, ushort* a3, float* a4, float* a5, uint a6, float a7, float a8, ulong* a9);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_target_create_for_window")]
        internal static extern int Sig_ILLI(ulong a0, ulong a1, ulong* a2);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_compositor_submit_ring")]
        internal static extern int Sig_ILLII(ulong a0, ulong a1, byte* a2, uint a3);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_compositor_submit_and_render_ring")]
        internal static extern int Sig_ILLIIDI(ulong a0, ulong a1, byte* a2, uint a3, double a4, void* a5);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_animation_start_scalar")]
        internal static extern int Sig_ILLIIFFDI(ulong a0, ulong a1, uint a2, uint a3, float a4, float a5, double a6, uint a7);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_animation_start_spring")]
        internal static extern int Sig_ILLIIFFFFFF(ulong a0, ulong a1, uint a2, uint a3, float a4, float a5, float a6, float a7, float a8, float a9);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_async_result_read")]
        internal static extern int Sig_ILLIII(ulong a0, ulong a1, byte* a2, uint a3, uint* a4);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_event_loop_post_user_event")]
        internal static extern int Sig_ILLL(ulong a0, ulong a1, ulong a2);
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ferro_host_geometry_combine")]
        internal static extern int Sig_ILLLII(ulong a0, ulong a1, ulong a2, uint a3, ulong* a4);
#pragma warning restore SYSLIB1054
    }
}

/// <summary>
/// Resolves, loads, and validates the native <c>ferroui_host_capi</c> library.
/// Supports explicit paths, <c>FERROUI_HOST_LIB_PATH</c>, RID-specific <c>runtimes/&lt;rid&gt;/native</c>,
/// adjacent application directory, and default OS native library search paths.
/// </summary>
public static unsafe class FerroHostLibraryLoader
{
    public const string EnvVarPath = "FERROUI_HOST_LIB_PATH";

    private static readonly object s_gate = new();
    private static bool s_resolverRegistered;
    private static bool s_attemptedAutoLoad;
    private static nint s_libraryHandle;
    private static bool s_ownsLibraryHandle;
    private static FerroHostApi* s_api;
    private static string? s_loadedPath;
    private static string? s_lastLoadError;

    /// <summary>
    /// Returns <see langword="true"/> if the native library is loaded (or can be automatically loaded)
    /// and passes ABI version + struct size validation. Never throws.
    /// </summary>
    public static bool IsAvailable => TryGetApi(out _);

    /// <summary>
    /// Returns the path from which <c>ferroui_host_capi</c> was loaded, if known.
    /// </summary>
    public static string? LoadedLibraryPath => s_loadedPath;

    /// <summary>
    /// Returns the most recent library load failure reason, if any.
    /// </summary>
    public static string? LastLoadError => s_lastLoadError;

    /// <summary>
    /// Returns the validated <see cref="FerroHostApi"/> table pointer, throwing if unavailable.
    /// </summary>
    public static FerroHostApi* Api
    {
        get
        {
            if (TryGetApi(out FerroHostApi* api))
            {
                return api;
            }
            throw new DllNotFoundException(
                s_lastLoadError ?? $"Unable to load native library '{FerroHostNative.LibraryName}'.");
        }
    }

    /// <summary>
    /// Returns compiled native capabilities, or <see cref="FerroHostCapabilities.None"/> if unavailable.
    /// </summary>
    public static FerroHostCapabilities Capabilities
        => TryGetApi(out FerroHostApi* api)
            ? (FerroHostCapabilities)api->Capabilities()
            : FerroHostCapabilities.None;

    /// <summary>
    /// Explicitly loads <c>ferroui_host_capi</c> from a specific file path.
    /// </summary>
    public static bool TryLoad(string libraryPath, out string? error)
    {
        if (string.IsNullOrWhiteSpace(libraryPath))
        {
            error = "Library path must not be null or empty.";
            return false;
        }

        lock (s_gate)
        {
            EnsureDllImportResolverRegisteredLocked();
            if (TryLoadFromPathLocked(libraryPath, out error))
            {
                s_attemptedAutoLoad = true;
                s_lastLoadError = null;
                return true;
            }

            s_lastLoadError = error;
            return false;
        }
    }

    /// <summary>
    /// Attempts to obtain the validated <see cref="FerroHostApi"/> pointer without throwing.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.DynamicDependency(
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.NonPublicMethods,
        typeof(FerroHostNative.WasmInteropSignatures))]
    public static bool TryGetApi(out FerroHostApi* api)
    {
        FerroHostApi* cached = s_api;
        if (cached != null)
        {
            api = cached;
            return true;
        }

        lock (s_gate)
        {
            if (s_api != null)
            {
                api = s_api;
                return true;
            }

            if (s_attemptedAutoLoad)
            {
                api = null;
                return false;
            }

            s_attemptedAutoLoad = true;
            EnsureDllImportResolverRegisteredLocked();

            // 1. Explicit environment variable override
            string? envPath = Environment.GetEnvironmentVariable(EnvVarPath);
            if (!string.IsNullOrWhiteSpace(envPath))
            {
                if (TryLoadFromPathLocked(envPath, out string? envErr))
                {
                    api = s_api;
                    return true;
                }
                s_lastLoadError = $"FERROUI_HOST_LIB_PATH='{envPath}' failed: {envErr}";
                api = null;
                return false;
            }

            // 2. RID-specific runtimes/<rid>/native/<file> and adjacent AppContext.BaseDirectory
            foreach (string candidate in EnumerateCandidatePaths())
            {
                if (File.Exists(candidate) && TryLoadFromPathLocked(candidate, out _))
                {
                    api = s_api;
                    return true;
                }
            }

            // 3. Standard OS library search via NativeLibrary.TryLoad
            if (!OperatingSystem.IsBrowser())
            {
                try
                {
                    if (NativeLibrary.TryLoad(
                            FerroHostNative.LibraryName,
                            typeof(FerroHostLibraryLoader).Assembly,
                            DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.SafeDirectories,
                            out nint handle)
                        || (OperatingSystem.IsAndroid() && NativeLibrary.TryLoad("libferroui_host_capi.so", out handle))
                        || (OperatingSystem.IsIOS() && NativeLibrary.TryLoad("@rpath/ferroui_host_capi.framework/ferroui_host_capi", out handle)))
                    {
                        if (BindHandleLocked(handle, FerroHostNative.LibraryName, ownsHandle: true, out string? bindErr))
                        {
                            api = s_api;
                            return true;
                        }
                        NativeLibrary.Free(handle);
                        s_lastLoadError = bindErr;
                        api = null;
                        return false;
                    }
                }
                catch (PlatformNotSupportedException)
                {
                    // Static-linked or restricted targets (e.g., iOS/WASM) fall through below.
                }

                // 3b. Static-linked main program symbol table (iOS, MacCatalyst, NativeAOT static linking).
                if (OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst())
                {
                    try
                    {
                        FerroHostApi* staticApi = FerroHostNative.AppleStaticBootstrap.GetApi(FerroHostConstants.AbiVersion);
                        if (ValidateApiTable(staticApi, out _))
                        {
                            s_api = staticApi;
                            s_loadedPath = "__Internal";
                            s_lastLoadError = null;
                            api = staticApi;
                            return true;
                        }
                    }
                    catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
                    {
                    }

                    try
                    {
                        nint mainHandle = NativeLibrary.GetMainProgramHandle();
                        if (mainHandle != nint.Zero &&
                            BindHandleLocked(mainHandle, "<main>", ownsHandle: false, out _))
                        {
                            api = s_api;
                            return true;
                        }
                    }
                    catch (PlatformNotSupportedException)
                    {
                    }
                }
            }

            // 4. Fallback to LibraryImport bootstrap (respects custom resolvers / static linkers / WASM emscripten)
            try
            {
                FerroHostApi* p = FerroHostNative.GetApi(FerroHostConstants.AbiVersion);
                if (ValidateApiTable(p, out string? validateErr))
                {
                    s_api = p;
                    s_loadedPath = FerroHostNative.LibraryName;
                    s_lastLoadError = null;
                    api = p;
                    return true;
                }
                s_lastLoadError = validateErr;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or PlatformNotSupportedException)
            {
                s_lastLoadError = ex.Message;
            }

            if (OperatingSystem.IsBrowser())
            {
                try
                {
                    FerroHostApi* internalApi = FerroHostNative.AppleStaticBootstrap.GetApi(FerroHostConstants.AbiVersion);
                    if (ValidateApiTable(internalApi, out string? internalErr))
                    {
                        s_api = internalApi;
                        s_loadedPath = "__Internal";
                        s_lastLoadError = null;
                        api = internalApi;
                        return true;
                    }
                    s_lastLoadError = internalErr;
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or PlatformNotSupportedException)
                {
                }
            }

            api = null;
            return false;
        }
    }

    /// <summary>
    /// Reads the calling thread's last native diagnostic message from <c>last_error_utf8</c>.
    /// </summary>
    public static string GetLastError(FerroHostApi* api = null)
    {
        if (api == null && !TryGetApi(out api))
        {
            return s_lastLoadError ?? string.Empty;
        }

        Span<byte> stackBuf = stackalloc byte[512];
        uint required;
        fixed (byte* ptr = stackBuf)
        {
            required = api->LastErrorUtf8(ptr, (uint)stackBuf.Length);
        }

        if (required == 0)
        {
            return string.Empty;
        }

        if (required <= (uint)stackBuf.Length)
        {
            return Encoding.UTF8.GetString(stackBuf[..(int)required]);
        }

        byte[] heapBuf = new byte[required];
        fixed (byte* ptr = heapBuf)
        {
            uint written = api->LastErrorUtf8(ptr, (uint)heapBuf.Length);
            int len = (int)Math.Min(written, (uint)heapBuf.Length);
            return Encoding.UTF8.GetString(heapBuf, 0, len);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ThrowIfFailed(FerroHostStatus status, FerroHostApi* api, string operation)
    {
        if (status != FerroHostStatus.Ok)
        {
            ThrowFailed(status, api, operation);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFailed(FerroHostStatus status, FerroHostApi* api, string operation)
    {
        string detail = GetLastError(api);
        throw new FerroHostException(status, operation, detail);
    }

    internal static void EnsureDllImportResolverRegistered()
    {
        if (s_resolverRegistered)
        {
            return;
        }

        lock (s_gate)
        {
            EnsureDllImportResolverRegisteredLocked();
        }
    }

    private static void EnsureDllImportResolverRegisteredLocked()
    {
        if (s_resolverRegistered)
        {
            return;
        }

        s_resolverRegistered = true;
        if (OperatingSystem.IsBrowser())
        {
            return;
        }
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(FerroHostNative).Assembly, ResolveDllImport);
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
        {
            // A resolver was already registered for this assembly by the host or unsupported on platform.
        }
    }

    private static nint ResolveDllImport(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, FerroHostNative.LibraryName, StringComparison.Ordinal))
        {
            return nint.Zero;
        }

        if (s_libraryHandle != nint.Zero)
        {
            return s_libraryHandle;
        }

        string? envPath = Environment.GetEnvironmentVariable(EnvVarPath);
        if (!string.IsNullOrWhiteSpace(envPath) && NativeLibrary.TryLoad(envPath, out nint envHandle))
        {
            return envHandle;
        }

        foreach (string candidate in EnumerateCandidatePaths())
        {
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out nint handle))
            {
                return handle;
            }
        }

        return nint.Zero;
    }

    private static bool TryLoadFromPathLocked(string path, out string? error)
    {
        if (!NativeLibrary.TryLoad(path, out nint handle))
        {
            error = $"NativeLibrary.TryLoad failed for '{path}'.";
            return false;
        }

        if (!BindHandleLocked(handle, path, ownsHandle: true, out error))
        {
            NativeLibrary.Free(handle);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Resets cached probe/load state so subsequent <see cref="TryGetApi"/> or <see cref="TryLoad"/> calls
    /// re-probe environment variables and search paths. Intended for test fixtures and dynamic reload scenarios.
    /// </summary>
    public static void Reset()
    {
        lock (s_gate)
        {
            s_api = null;
            s_loadedPath = null;
            s_lastLoadError = null;
            s_attemptedAutoLoad = false;
            nint oldHandle = s_libraryHandle;
            bool owned = s_ownsLibraryHandle;
            s_libraryHandle = nint.Zero;
            s_ownsLibraryHandle = false;
            if (oldHandle != nint.Zero && owned)
            {
                NativeLibrary.Free(oldHandle);
            }
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when the loaded <see cref="FerroHostApi"/> table includes
    /// the additive function slot at 1-based <paramref name="oneBasedSlotIndex"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasSlot(FerroHostApi* api, int oneBasedSlotIndex)
        => api != null && api->StructSize >= (uint)(8 + oneBasedSlotIndex * sizeof(nint));

    /// <summary>
    /// Returns <see langword="true"/> when the loaded <see cref="FerroHostApi"/> table includes
    /// the additive extension slots (slots 52..61) introduced in the full integration ABI.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasExtendedSlots(FerroHostApi* api)
        => HasSlot(api, 61);

    private static bool BindHandleLocked(nint handle, string sourcePath, bool ownsHandle, out string? error)
    {
        if (!NativeLibrary.TryGetExport(handle, "ferro_host_get_api", out nint exportPtr))
        {
            error = $"Export 'ferro_host_get_api' not found in '{sourcePath}'.";
            return false;
        }

        var getApi = (delegate* unmanaged[Cdecl]<uint, FerroHostApi*>)exportPtr;
        FerroHostApi* table = getApi(FerroHostConstants.AbiVersion);
        if (!ValidateApiTable(table, out error))
        {
            return false;
        }

        nint previousHandle = s_libraryHandle;
        bool previousOwned = s_ownsLibraryHandle;
        s_libraryHandle = handle;
        s_ownsLibraryHandle = ownsHandle;
        s_api = table;
        s_loadedPath = sourcePath;
        s_lastLoadError = null;
        if (previousHandle != nint.Zero && previousOwned && previousHandle != handle)
        {
            NativeLibrary.Free(previousHandle);
        }
        error = null;
        return true;
    }

    private static bool ValidateApiTable(FerroHostApi* table, out string? error)
    {
        if (table == null)
        {
            error = $"ferro_host_get_api({FerroHostConstants.AbiVersion}) returned null (ABI mismatch).";
            return false;
        }

        if (table->AbiVersion != FerroHostConstants.AbiVersion)
        {
            error = $"ABI version mismatch: expected {FerroHostConstants.AbiVersion}, got {table->AbiVersion}.";
            return false;
        }

        // Minimum v1.0 table: 2x uint32 header + 51 function pointers.
        uint minV1Size = (uint)(8 + 51 * sizeof(nint));
        if (table->StructSize < minV1Size)
        {
            error = $"FerroHostApi struct size mismatch: expected >= {minV1Size}, got {table->StructSize}.";
            return false;
        }

        if (table->Capabilities == null || table->ReleaseAny == null || table->LastErrorUtf8 == null)
        {
            error = "FerroHostApi table contains null core function pointers.";
            return false;
        }

        error = null;
        return true;
    }

    private static string[] EnumerateCandidatePaths()
    {
        string fileName = GetPlatformLibraryFileName();
        string rid = GetCurrentRid();
        string baseDir = AppContext.BaseDirectory;
        string? muslRid = OperatingSystem.IsLinux()
            ? $"linux-musl-{GetArchToken()}"
            : null;

        if (muslRid != null)
        {
            return
            [
                Path.Combine(baseDir, "runtimes", rid, "native", fileName),
                Path.Combine(baseDir, "runtimes", muslRid, "native", fileName),
                Path.Combine(baseDir, fileName),
                Path.Combine(Environment.CurrentDirectory, "runtimes", rid, "native", fileName),
                Path.Combine(Environment.CurrentDirectory, "runtimes", muslRid, "native", fileName),
                Path.Combine(Environment.CurrentDirectory, fileName),
            ];
        }

        return
        [
            Path.Combine(baseDir, "runtimes", rid, "native", fileName),
            Path.Combine(baseDir, fileName),
            Path.Combine(Environment.CurrentDirectory, "runtimes", rid, "native", fileName),
            Path.Combine(Environment.CurrentDirectory, fileName),
        ];
    }

    private static string GetPlatformLibraryFileName()
    {
        if (OperatingSystem.IsWindows())
        {
            return "ferroui_host_capi.dll";
        }
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst())
        {
            return "libferroui_host_capi.dylib";
        }
        return "libferroui_host_capi.so";
    }

    private static string GetArchToken() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "arm64",
        Architecture.X86 => "x86",
        Architecture.Arm => "arm",
        Architecture.Wasm => "wasm",
        _ => "x64",
    };

    private static string GetCurrentRid()
    {
        string os = OperatingSystem.IsWindows()
            ? "win"
            : OperatingSystem.IsMacOS()
                ? "osx"
                : OperatingSystem.IsAndroid()
                    ? "android"
                    : OperatingSystem.IsIOS()
                        ? "ios"
                        : OperatingSystem.IsMacCatalyst()
                            ? "maccatalyst"
                            : OperatingSystem.IsBrowser()
                                ? "browser"
                                : "linux";

        return $"{os}-{GetArchToken()}";
    }
}
