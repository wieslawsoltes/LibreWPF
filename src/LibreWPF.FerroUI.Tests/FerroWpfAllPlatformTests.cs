using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FerroUI.Host.Interop;
using LibreWPF.FerroUI;
using LibreWPF.Hosting;
using Xunit;

namespace LibreWPF.FerroUI.Tests;

public sealed class FerroWpfAllPlatformTests
{
    [Fact]
    public void AbiV13StructSizesMatchNativeHeader()
    {
        Assert.Equal(48, Unsafe.SizeOf<FerroHostInsets>());
        Assert.Equal(32, Unsafe.SizeOf<FerroHostTextInputOptions>());
        Assert.Equal(32, Unsafe.SizeOf<FerroHostThemeInfo>());
        Assert.Equal(96, Unsafe.SizeOf<FerroHostEventRecord>());
        Assert.Equal(120, Unsafe.SizeOf<FerroHostUiQuad>());
    }

    [Fact]
    public void DispatcherPumpInjectsAndRoutesV13MobileBrowserEvents()
    {
        using var pump = new FerroWpfDispatcherPump(eventLoop: null, ownsEventLoop: false);

        float topInset = 0f;
        bool paneOpen = false;
        uint backPhase = 0u;
        ulong asyncReqId = 0UL;
        bool isDark = false;

        pump.InsetsChanged += (_, _, t, _, _, _) => topInset = t;
        pump.InputPaneChanged += (_, open, _, _, _, _) => paneOpen = open;
        pump.BackRequested += (_, phase, _, _, _, _) => backPhase = phase;
        pump.AsyncResultReceived += (reqId, _, _) => asyncReqId = reqId;
        pump.ThemeChanged += (dark, _) => isDark = dark;

        FerroHostEventRecord[] records =
        [
            new() { Kind = FerroHostEventKind.InsetsChanged, Window = 1, F32_1 = 48f, Flags = 1u },
            new() { Kind = FerroHostEventKind.InputPaneChanged, Window = 1, Flags = 1u, F32_3 = 310f },
            new() { Kind = FerroHostEventKind.BackRequested, Window = 1, Flags = 2u },
            new() { Kind = FerroHostEventKind.AsyncResult, U64_0 = 77UL, I32_0 = 0, I32_1 = 24 },
            new() { Kind = FerroHostEventKind.ThemeChanged, Flags = 1u },
        ];
        pump.InjectEvents(records);

        Assert.Equal(48f, topInset);
        Assert.True(paneOpen);
        Assert.Equal(2u, backPhase);
        Assert.Equal(77UL, asyncReqId);
        Assert.True(isDark);
    }

    [Fact]
    public void RecordingCompositionTargetSupportsSetRawHandleAndReadback()
    {
        using var target = FerroWpfCompositionTarget.CreateRecordingTarget(640, 480, 2f);
        var handles = new FerroHostRawHandles
        {
            WindowKind = FerroHostRawWindowKind.AndroidNdk,
            DisplayKind = FerroHostRawDisplayKind.Android,
            WindowPtr = 0x1234UL,
        };
        target.SetRawHandle(in handles, 1080, 2400, 3f);
        Assert.Equal(1080u, target.PixelWidth);
        Assert.Equal(2400u, target.PixelHeight);
        Assert.Equal(3f, target.ScaleFactor);

        byte[] empty = target.ReadPixelsRgba(out uint w, out uint h, out uint stride);
        Assert.Empty(empty);
        Assert.Equal(0u, w);
        Assert.Equal(0u, h);
        Assert.Equal(0u, stride);
    }
}
