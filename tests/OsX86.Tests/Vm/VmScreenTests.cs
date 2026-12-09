using OsX86.Interface;
using OsX86.Vm;
using static OsX86.Tests.Vm.VmTestRig;

namespace OsX86.Tests.Vm;

/// <summary>The screen session of a VM (ADR 0002): one per VM, an application of the VM, the input and the sound passed to the engine.</summary>
[Trait("Category", "unit")]
public sealed class VmScreenTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task Opening_the_screen_starts_the_vm_and_passes_the_input_to_the_engine()
    {
        await using var rig = new VmTestRig();
        VmInstance vm = await rig.CreateAsync();
        var service = new X86Service(rig.Manager, User);

        await using IVmScreen screen = await service.OpenScreenAsync(vm.Id, new ScreenOptions { Width = 1080, Height = 1920, Density = 320 }, None);

        Assert.Equal(VmState.Running, vm.State);
        Assert.Equal(1, vm.Applications);
        Assert.True(vm.HasScreen);
        FakeEngine engine = rig.Engines.Last;
        Assert.True(engine.ScreenInputOn);
        Assert.True(screen.IsInputReady);
        Assert.Equal(vm.Id, screen.VmId);
        Assert.Equal(engine.ScreenCapabilities, screen.Capabilities);
        var canvas = new object();
        await screen.AttachAsync(canvas, None);
        Assert.Same(canvas, engine.Canvas);

        var pointer = new PointerInput { Action = PointerAction.Down, Kind = PointerKind.Touch, X = 10, Y = 20, Buttons = PointerButtons.Primary };
        await screen.SendPointerAsync(pointer, None);
        await screen.SendKeyAsync(new KeyInput(SystemKeys.Back, true), None);
        await screen.ResizeAsync(720, 1280, 240, None);
        await screen.DetachAsync(None);

        Assert.Null(engine.Canvas);
        Assert.Equal<object>([(1080, 1920, 320), ScreenSound.Default, pointer, new KeyInput(SystemKeys.Back, true), (720, 1280, 240)], engine.ScreenInputs);
    }

    [Fact]
    public async Task A_vm_has_one_screen_at_a_time()
    {
        await using var rig = new VmTestRig();
        VmInstance vm = await rig.CreateAsync();

        IVmScreen first = await vm.OpenScreenAsync(new ScreenOptions(), None);
        X86Exception busy = await Assert.ThrowsAsync<X86Exception>(async () => await vm.OpenScreenAsync(new ScreenOptions(), None));
        Assert.Equal(X86ErrorCodes.ScreenBusy, busy.Code);
        Assert.Equal(1, vm.Applications);

        await first.DisposeAsync();
        await first.DisposeAsync(); // idempotent
        Assert.True(first.Closed.IsCompletedSuccessfully);
        Assert.False(vm.HasScreen);
        Assert.False(rig.Engines.Last.ScreenInputOn);
        await using IVmScreen second = await vm.OpenScreenAsync(new ScreenOptions(), None);
        Assert.Equal(1, vm.Applications);
    }

    [Fact]
    public async Task The_screen_is_an_application_of_the_vm()
    {
        await using var rig = new VmTestRig();
        VmInstance vm = await rig.CreateAsync();
        IVmScreen screen = await vm.OpenScreenAsync(new ScreenOptions(), None);

        await screen.DisposeAsync();

        Assert.Equal(0, vm.Applications);
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => vm.State == VmState.Stopped, "the stop after the grace");
    }

    [Fact]
    public async Task The_mode_follows_the_guest_text_cells_becoming_9x16_pixels()
    {
        await using var rig = new VmTestRig();
        VmInstance vm = await rig.CreateAsync();
        rig.Engines.Configure = engine => engine.ScreenDensity = 160;
        await using IVmScreen screen = await vm.OpenScreenAsync(new ScreenOptions(), None);
        var changes = new List<ScreenModeChangedEventArgs>();
        screen.ModeChanged += (_, e) => changes.Add(e);
        Assert.Equal(ScreenMode.Unknown, screen.Mode);

        FakeEngine engine = rig.Engines.Last;
        engine.RaiseScreenSize(80, 25, 0);
        engine.RaiseScreenSize(80, 25, 0); // the same mode again: no event
        engine.RaiseScreenSize(1024, 768, 32);

        Assert.Equal(new ScreenMode(720, 400, true, 80, 25, 160), changes[0].Current);
        Assert.Equal(ScreenMode.Unknown, changes[0].Previous);
        Assert.Equal(new ScreenMode(1024, 768, false, 0, 0, 160), screen.Mode);
        Assert.Equal(2, changes.Count);
    }

    [Fact]
    public async Task A_screen_opened_late_gets_the_mode_the_guest_already_set()
    {
        await using var rig = new VmTestRig();
        VmInstance vm = await rig.CreateAsync();
        await vm.HoldAsync(None);
        rig.Engines.Last.RaiseScreenSize(640, 480, 8);

        await using IVmScreen screen = await vm.OpenScreenAsync(new ScreenOptions(), None);

        Assert.Equal(new ScreenMode(640, 480, false, 0, 0, 0), screen.Mode);
    }

    [Fact]
    public async Task Input_ready_is_raised_once_when_the_guest_opens_its_input()
    {
        await using var rig = new VmTestRig();
        rig.Engines.Configure = engine => engine.LateInput = true;
        VmInstance vm = await rig.CreateAsync();
        await using IVmScreen screen = await vm.OpenScreenAsync(new ScreenOptions(), None);
        int raised = 0;
        screen.InputReady += (_, _) => raised++;
        Assert.False(screen.IsInputReady);

        rig.Engines.Last.MakeInputReady();
        rig.Engines.Last.MakeInputReady();

        Assert.True(screen.IsInputReady);
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task The_sound_is_kept_per_vm_for_the_next_screen()
    {
        await using var rig = new VmTestRig();
        VmInstance vm = await rig.CreateAsync();
        var quiet = new ScreenSound(0.25, Muted: true);
        await using (IVmScreen screen = await vm.OpenScreenAsync(new ScreenOptions(), None))
        {
            Assert.Equal(ScreenSound.Default, screen.Sound);
            await screen.SetSoundAsync(quiet, None);
            Assert.Equal(quiet, screen.Sound);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await screen.SetSoundAsync(new ScreenSound(1.5, false), None));
        }

        await using IVmScreen again = await vm.OpenScreenAsync(new ScreenOptions(), None);
        Assert.Equal(quiet, again.Sound);
        Assert.Equal(quiet, rig.Engines.Last.ScreenInputs.OfType<ScreenSound>().Last()); // applied to the engine when the screen opens
    }

    [Fact]
    public async Task A_vm_that_stops_closes_its_screen()
    {
        await using var rig = new VmTestRig();
        VmInstance vm = await rig.CreateAsync();
        IVmScreen screen = await vm.OpenScreenAsync(new ScreenOptions(), None);

        await vm.StopAsync(force: true, None);

        await screen.Closed.WaitAsync(Soon);
        Assert.False(vm.HasScreen);
        X86Exception closed = await Assert.ThrowsAsync<X86Exception>(async () => await screen.SendKeyAsync(new KeyInput("KeyA", true), None));
        Assert.Equal(X86ErrorCodes.ScreenClosed, closed.Code);
        await screen.DisposeAsync();
        await screen.DetachAsync(None); // a no-op once closed
        await using IVmScreen next = await vm.OpenScreenAsync(new ScreenOptions(), None); // the VM starts again for a new screen
        Assert.Equal(VmState.Running, vm.State);
    }

    [Fact]
    public async Task Invalid_options_and_input_are_refused_before_reaching_the_engine()
    {
        await using var rig = new VmTestRig();
        VmInstance vm = await rig.CreateAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await vm.OpenScreenAsync(new ScreenOptions { Width = 100 }, None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await vm.OpenScreenAsync(new ScreenOptions { Width = 9000, Height = 10 }, None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await vm.OpenScreenAsync(new ScreenOptions { Density = 10 }, None));
        Assert.Equal(VmState.Stopped, vm.State); // nothing started for a refused screen

        await using IVmScreen screen = await vm.OpenScreenAsync(new ScreenOptions(), None);
        int before = rig.Engines.Last.ScreenInputs.Count;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await screen.SendPointerAsync(new PointerInput { Action = PointerAction.Move, X = double.NaN }, None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await screen.SendPointerAsync(new PointerInput { Action = PointerAction.Down, PointerId = 12 }, None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await screen.SendPointerAsync(new PointerInput { Action = PointerAction.Wheel, WheelY = 1e9 }, None));
        await Assert.ThrowsAsync<ArgumentException>(async () => await screen.SendKeyAsync(new KeyInput("Key A", true), None));
        await Assert.ThrowsAsync<ArgumentException>(async () => await screen.SendKeyAsync(new KeyInput("", true), None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await screen.ResizeAsync(-1, 10, 0, None));
        Assert.Equal(before, rig.Engines.Last.ScreenInputs.Count);
    }

    [Fact]
    public async Task Another_users_vm_has_no_screen_for_the_caller()
    {
        await using var rig = new VmTestRig();
        VmInstance theirs = await rig.CreateAsync("theirs", user: OtherUser);
        var service = new X86Service(rig.Manager, User);

        X86Exception error = await Assert.ThrowsAsync<X86Exception>(async () => await service.OpenScreenAsync(theirs.Id, new ScreenOptions(), None));

        Assert.Equal(X86ErrorCodes.VmNotFound, error.Code);
        Assert.Equal(VmState.Stopped, theirs.State);
    }
}
