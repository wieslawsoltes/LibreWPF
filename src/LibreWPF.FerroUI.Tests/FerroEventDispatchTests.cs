using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using FerroUI.Host.Interop;
using LibreWPF.Hosting;
using ProGPU.Wpf.Interop;
using Xunit;

namespace LibreWPF.FerroUI.Tests;

[Collection("HostRegistrySerial")]
public sealed class FerroEventDispatchTests
{
    [Fact]
    public void EventRingDispatch_RoutesAllWindowInputImeAndLifecycleEventsAccurately()
    {
        const ulong winHandle = 0x0000_0001_0000_0007UL;
        var sourceWindow = new FakeSourceWindow();
        var registrar = new FakeWindowActivationRegistrar();
        using var regToken = PortableWpfServiceRegistry.RegisterWindowActivationService(registrar);

        using var pump = new FerroWpfDispatcherPump(eventLoop: null, ownsEventLoop: false);
        using var host = FerroWpfWindowHost.CreateSynthetic(
            winHandle,
            pump,
            new LibreWpfWindowCreateOptions { Title = "Test", Width = 640, Height = 480, SourceWindow = sourceWindow });

        var resizes = new List<LibreWpfResizeEvent>();
        var moves = new List<(int X, int Y)>();
        var scales = new List<LibreWpfScaleChangedEvent>();
        var focuses = new List<bool>();
        var closeReasons = new List<uint>();
        var redraws = new List<LibreWpfRedrawEvent>();
        var states = new List<(LibreWpfWindowState State, bool Occluded)>();
        var inputs = new List<LibreWpfHostInputEvent>();
        var imes = new List<LibreWpfImeEvent>();
        var userEvents = new List<(ulong Tag, ulong Payload)>();
        bool destroyed = false;

        host.Resized += e => resizes.Add(e);
        host.Moved += (x, y) => moves.Add((x, y));
        host.ScaleFactorChanged += e => scales.Add(e);
        host.FocusedChanged += f => focuses.Add(f);
        host.CloseRequested += r => closeReasons.Add(r);
        host.RedrawRequested += r => redraws.Add(r);
        host.WindowStateChanged += (s, o) => states.Add((s, o));
        host.InputReceived += e => inputs.Add(e);
        host.ImeReceived += e => imes.Add(e);
        host.Destroyed += () => destroyed = true;
        pump.UserEventReceived += (t, p) => userEvents.Add((t, p));

        // Build an 'FHE1' event ring with every key event kind.
        // FerroUI modifiers: Alt=1, Control=2, Shift=4, Meta=8.
        const uint ferroCtrlShift = 2u | 4u; // Control + Shift
        const uint ferroAltMeta = 1u | 8u;   // Alt + Meta

        FerroHostEventRecord[] records =
        [
            new() { Kind = FerroHostEventKind.Resized, Window = winHandle, F32_0 = 1024f, F32_1 = 768f, I32_0 = 2048, I32_1 = 1536, Flags = 1u },
            new() { Kind = FerroHostEventKind.Moved, Window = winHandle, I32_0 = 120, I32_1 = 240 },
            new() { Kind = FerroHostEventKind.ScaleFactorChanged, Window = winHandle, U64_0 = BitConverter.DoubleToUInt64Bits(2.0), F32_0 = 1024f, F32_1 = 768f, F32_2 = 2.0f },
            new() { Kind = FerroHostEventKind.Focused, Window = winHandle, Flags = 1u },
            new() { Kind = FerroHostEventKind.RedrawRequested, Window = winHandle, F32_0 = 10f, F32_1 = 20f, F32_2 = 300f, F32_3 = 200f },
            new() { Kind = FerroHostEventKind.WindowStateChanged, Window = winHandle, Flags = (uint)FerroHostWindowState.Maximized, I32_0 = 0 },
            new() { Kind = FerroHostEventKind.Key, Window = winHandle, TimestampMs = 1000, Flags = 1u | (ferroCtrlShift << 4), I32_0 = 65, I32_1 = 30, U64_1 = 42 },
            MakeTextRecord(FerroHostEventKind.TextInput, winHandle, 0u, 0, 0, "Cześć!"),
            new() { Kind = FerroHostEventKind.PointerMoved, Window = winHandle, TimestampMs = 1010, F32_0 = 150.5f, F32_1 = 250.25f, Flags = ferroAltMeta, U64_0 = 1, I32_0 = 0 },
            new() { Kind = FerroHostEventKind.PointerButton, Window = winHandle, TimestampMs = 1020, F32_0 = 150.5f, F32_1 = 250.25f, Flags = 1u | (ferroCtrlShift << 4), I32_0 = 0, U64_0 = 1 },
            new() { Kind = FerroHostEventKind.PointerWheel, Window = winHandle, TimestampMs = 1030, F32_0 = 150.5f, F32_1 = 250.25f, F32_2 = 0f, F32_3 = -3.0f, Flags = 2u, U64_0 = 1 },
            MakeTextRecord(FerroHostEventKind.Ime, winHandle, (uint)FerroHostImeKind.Preedit, 1, 3, "nihao"),
            MakeTextRecord(FerroHostEventKind.Ime, winHandle, (uint)FerroHostImeKind.Commit, -1, -1, "你好"),
            new() { Kind = FerroHostEventKind.UserEvent, Window = winHandle, U64_0 = 0xCAFEu, U64_1 = 0xBEEFu },
            new() { Kind = FerroHostEventKind.CloseRequested, Window = winHandle, Flags = 2u },
            new() { Kind = FerroHostEventKind.Destroyed, Window = winHandle },
        ];

        byte[] ring = BuildEventRing(records);
        int dispatched = pump.ProcessEventRing(ring);
        Assert.Equal(records.Length, dispatched);

        // Verify window state & metrics updates
        Assert.Single(resizes);
        Assert.Equal(1024f, resizes[0].LogicalWidth);
        Assert.Equal(2048, resizes[0].PhysicalWidth);
        Assert.Single(moves);
        Assert.Equal((120, 240), moves[0]);
        Assert.Equal((120.0, 240.0), (sourceWindow.LastLeft, sourceWindow.LastTop));
        Assert.Single(scales);
        Assert.Equal(2.0, scales[0].ScaleFactor);
        Assert.Equal(2.0, host.ScaleFactor);
        Assert.Equal([true], focuses);
        Assert.True(registrar.LastActivationState);
        Assert.Single(redraws);
        Assert.Equal(300f, redraws[0].DirtyWidth);
        Assert.Single(states);
        Assert.Equal(LibreWpfWindowState.Maximized, states[0].State);
        Assert.Equal([2u], closeReasons);
        Assert.True(registrar.CloseInvoked);
        Assert.True(destroyed);

        // Verify input + Alt<->Shift modifier bit remapping!
        Assert.Equal(5, inputs.Count); // Key, TextInput, PointerMoved, PointerButton, PointerWheel
        Assert.Equal(LibreWpfHostInputEventKind.KeyDown, inputs[0].Kind);
        Assert.Equal(LibreWpfHostModifiers.Control | LibreWpfHostModifiers.Shift, inputs[0].Modifiers);
        Assert.Equal(65, inputs[0].Key);

        Assert.Equal(LibreWpfHostInputEventKind.TextInput, inputs[1].Kind);
        Assert.Equal("Cześć!", inputs[1].Text);

        Assert.Equal(LibreWpfHostInputEventKind.PointerMove, inputs[2].Kind);
        Assert.Equal(LibreWpfHostModifiers.Alt | LibreWpfHostModifiers.Super, inputs[2].Modifiers);

        Assert.Equal(LibreWpfHostInputEventKind.PointerDown, inputs[3].Kind);
        Assert.Equal(0, inputs[3].Button);
        Assert.Equal(LibreWpfHostModifiers.Control | LibreWpfHostModifiers.Shift, inputs[3].Modifiers);

        Assert.Equal(LibreWpfHostInputEventKind.PointerWheel, inputs[4].Kind);
        Assert.Equal(-3.0, inputs[4].DeltaY);

        // Verify IME events & commit forwarding
        Assert.Equal(2, imes.Count);
        Assert.Equal(LibreWpfImeEventKind.Preedit, imes[0].Kind);
        Assert.Equal("nihao", imes[0].Text);
        Assert.Equal((1, 3), (imes[0].CursorStart, imes[0].CursorEnd));
        Assert.Equal(LibreWpfImeEventKind.Commit, imes[1].Kind);
        Assert.Equal("你好", imes[1].Text);

        // Verify UserEvent routing
        Assert.Single(userEvents);
        Assert.Equal((0xCAFEUL, 0xBEEFUL), userEvents[0]);

        // Verify PortableWpfServiceRegistry native pointer & legacy input forwarding!
        Assert.Equal(3, registrar.NativePointerEvents.Count); // Move, Down, Wheel
        Assert.Equal(PortablePointerEventKind.Down, registrar.NativePointerEvents[1].Kind);
        Assert.Equal(0, registrar.NativePointerEvents[1].Button);
        Assert.True(registrar.PortableInputEvents.Count >= 1 + "Cześć!".Length + "你好".Length);
    }

    [Fact]
    public void RemapFerroModifiers_MapsAltAndShiftDistinctly()
    {
        Assert.Equal(LibreWpfHostModifiers.Alt, FerroWpfWindowHost.RemapFerroModifiers(1u));
        Assert.Equal(LibreWpfHostModifiers.Control, FerroWpfWindowHost.RemapFerroModifiers(2u));
        Assert.Equal(LibreWpfHostModifiers.Shift, FerroWpfWindowHost.RemapFerroModifiers(4u));
        Assert.Equal(LibreWpfHostModifiers.Super, FerroWpfWindowHost.RemapFerroModifiers(8u));
        Assert.Equal(
            LibreWpfHostModifiers.Alt | LibreWpfHostModifiers.Shift | LibreWpfHostModifiers.Control | LibreWpfHostModifiers.Super,
            FerroWpfWindowHost.RemapFerroModifiers(0xFu));
    }

    private static FerroHostEventRecord MakeTextRecord(
        FerroHostEventKind kind,
        ulong window,
        uint flags,
        int i32_0,
        int i32_1,
        string text)
    {
        var rec = new FerroHostEventRecord
        {
            Kind = kind,
            Window = window,
            Flags = flags,
            I32_0 = i32_0,
            I32_1 = i32_1,
        };
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        int len = Math.Min(bytes.Length, 28);
        rec.TextLen = (uint)len;
        Span<byte> dest = rec.TextUtf8;
        bytes.AsSpan(0, len).CopyTo(dest);
        return rec;
    }

    private static byte[] BuildEventRing(ReadOnlySpan<FerroHostEventRecord> records)
    {
        int totalBytes = 16 + records.Length * 96;
        byte[] buffer = new byte[totalBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), FerroHostConstants.EventRingMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), FerroHostConstants.EventRingVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8, 4), (uint)records.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(12, 4), (uint)totalBytes);

        for (int i = 0; i < records.Length; i++)
        {
            FerroHostEventRecord r = records[i];
            MemoryMarshal.Write(buffer.AsSpan(16 + i * 96, 96), in r);
        }

        return buffer;
    }

    private sealed class FakeSourceWindow : IPortableWindowLocationSink
    {
        public double LastLeft { get; private set; }
        public double LastTop { get; private set; }

        public void OnPortableWindowLocationChanged(double left, double top)
        {
            LastLeft = left;
            LastTop = top;
        }
    }

    private sealed class FakeWindowActivationRegistrar :
        IPortableWindowActivationServiceRegistrar,
        IPortableNativePointerInputService
    {
        public PortableWpfServiceKey ServiceKey => PortableWpfServiceKey.PresentationFramework;
        public bool LastActivationState { get; private set; }
        public bool CloseInvoked { get; private set; }
        public List<PortableWindowInputEvent> PortableInputEvents { get; } = new();
        public List<PortablePointerInput> NativePointerEvents { get; } = new();

        public void Register(PortableWindowActivationCallbacks callbacks) { }
        public bool TryIsCurrentApplicationMainWindow(object window, out bool isMainWindow) { isMainWindow = true; return true; }
        public bool TryCloseWindow(object window, out PortableWindowCloseResult result)
        {
            CloseInvoked = true;
            result = PortableWindowCloseResult.Closed;
            return true;
        }
        public bool TrySetActivationState(object window, bool isActive) { LastActivationState = isActive; return true; }
        public bool TryBeginInvokeInput(object window, Action callback) { callback(); return true; }
        public bool TryProcessInputEvent(object window, PortableWindowInputEvent input) { PortableInputEvents.Add(input); return true; }
        public bool TryFlushDispatcherOperations(object window, string markerPriorityName, TimeSpan? timeout) => true;
        public bool TryProcessDragDropEvent(object window, int dragDropEventKind, string[] files, string? text, double x, double y, int allowedEffects, int acceptedEffect, out int result)
        {
            result = 0;
            return false;
        }
        public void Clear() { }

        public bool TryProcessNativePointerInputEvent(object window, PortablePointerInput input, int shortcutModifiers, out bool handled)
        {
            NativePointerEvents.Add(input);
            handled = true;
            return true;
        }

        public bool TryProcessPresentationSourceNativePointerInputEvent(object presentationSource, PortablePointerInput input, int shortcutModifiers, out bool handled)
        {
            NativePointerEvents.Add(input);
            handled = true;
            return true;
        }
    }
}
