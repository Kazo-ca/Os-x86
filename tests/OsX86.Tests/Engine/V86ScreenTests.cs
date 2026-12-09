using System.Text.Json;
using OsX86.Engine;
using OsX86.Engine.V86;
using OsX86.Interface;

namespace OsX86.Tests.Engine;

/// <summary>The screen of the v86 engine (ADR 0002): PS/2 keys from browser key names, pointer commands, input turned on by a screen.</summary>
[Trait("Category", "unit")]
public sealed class V86ScreenTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private static EngineStartOptions Linux => new() { KernelPath = "a/k", InitrdPath = "a/i" };

    [Theory]
    [InlineData("KeyA", true, new byte[] { 0x1E })]
    [InlineData("KeyA", false, new byte[] { 0x9E })]
    [InlineData("Digit0", true, new byte[] { 0x0B })]
    [InlineData("Space", true, new byte[] { 0x39 })]
    [InlineData("Numpad0", true, new byte[] { 0x52 })]
    [InlineData("F12", true, new byte[] { 0x58 })]
    [InlineData("ArrowUp", true, new byte[] { 0xE0, 0x48 })]
    [InlineData("ArrowUp", false, new byte[] { 0xE0, 0xC8 })]
    [InlineData("ControlRight", false, new byte[] { 0xE0, 0x9D })]
    [InlineData(SystemKeys.Back, true, new byte[] { 0xE0, 0x6A })]
    [InlineData(SystemKeys.Home, false, new byte[] { 0xE0, 0xB2 })]
    [InlineData("Pause", true, new byte[] { 0xE1, 0x1D, 0x45, 0xE1, 0x9D, 0xC5 })]
    [InlineData("Pause", false, new byte[0])]
    [InlineData(SystemKeys.Recents, true, new byte[0])]
    [InlineData("NoSuchKey", true, new byte[0])]
    public void Browser_key_names_become_set_1_scancodes(string code, bool pressed, byte[] expected)
    {
        Assert.Equal(expected, Ps2KeyMap.Translate(new KeyInput(code, pressed)));
    }

    [Fact]
    public async Task Keys_and_pointer_reach_the_worker_only_once_a_screen_turned_the_input_on()
    {
        var worker = new SimulatedWorkerChannel();
        await using var engine = new V86Engine(worker);
        await Assert.ThrowsAsync<EngineStateException>(async () => await engine.SendKeyAsync(new KeyInput("KeyA", true), None));
        await engine.StartAsync(Linux, None);
        int ready = 0;
        engine.ScreenInputReady += (_, _) => ready++;

        await engine.SendKeyAsync(new KeyInput("KeyA", true), None); // dropped: no screen yet
        Assert.False(engine.IsScreenInputReady);
        await engine.SetScreenInputAsync(true, None);
        await engine.SetScreenInputAsync(true, None);
        await engine.SendKeyAsync(new KeyInput("KeyA", true), None);
        await engine.SendKeyAsync(new KeyInput(SystemKeys.Recents, true), None); // no PS/2 code: nothing posted
        await engine.SendPointerAsync(new PointerInput { Action = PointerAction.Down, Kind = PointerKind.Touch, X = 12.5, Y = 30, Buttons = PointerButtons.Primary }, None);

        Assert.True(engine.IsScreenInputReady);
        Assert.Equal(1, ready);
        Assert.Equal(["start", "screen-input", "screen-input", "keys", "pointer"], worker.PostedTypes);
        using JsonDocument pointer = JsonDocument.Parse(worker.Posted[^1]);
        Assert.Equal("down", pointer.RootElement.GetProperty("action").GetString());
        Assert.Equal("touch", pointer.RootElement.GetProperty("kind").GetString());
        Assert.Equal(12.5, pointer.RootElement.GetProperty("x").GetDouble());
        Assert.Equal(1, pointer.RootElement.GetProperty("buttons").GetInt32());
        using JsonDocument input = JsonDocument.Parse(worker.Posted[1]);
        Assert.True(input.RootElement.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task The_v86_screen_is_2d_with_a_relative_mouse_no_sound_and_no_resize()
    {
        var worker = new SimulatedWorkerChannel();
        await using var engine = new V86Engine(worker);
        await engine.StartAsync(Linux, None);

        Assert.Equal(ScreenCapabilities.Display2D | ScreenCapabilities.RelativeMouse, engine.ScreenCapabilities);
        await engine.ResizeScreenAsync(800, 600, 96, None);
        await engine.SetSoundAsync(new ScreenSound(0.5, false), None);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await engine.SetSoundAsync(new ScreenSound(-1, false), None));
        Assert.Equal(["start"], worker.PostedTypes);
        Assert.Equal(0, engine.ScreenDensity);
    }

    [Fact]
    public async Task The_engine_remembers_the_last_mode_until_it_stops()
    {
        var worker = new SimulatedWorkerChannel();
        await using var engine = new V86Engine(worker);
        await engine.StartAsync(Linux, None);
        Assert.Null(engine.CurrentScreenSize);
        await engine.SetScreenInputAsync(true, None);

        await worker.SendRawAsync("""{"type":"screen-size","cols":80,"rows":25,"bpp":0}""");
        Assert.Equal((80, 25, true), (engine.CurrentScreenSize!.Columns, engine.CurrentScreenSize.Rows, engine.CurrentScreenSize.IsText));

        await engine.StopAsync(None);
        Assert.Null(engine.CurrentScreenSize);
        Assert.False(engine.IsScreenInputReady);
    }
}
