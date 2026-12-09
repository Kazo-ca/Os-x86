> [Version française](../fr/ecran.md)

# The screen session of a VM (`IVmScreen`, Android work item 5)

`Ix86.OpenScreenAsync(vmId, ScreenOptions, ct)` opens the screen of a VM for an app: display in a
`<canvas>` of the app, pointer, keyboard, wheel, sound. The contract is generic (ADR
[0002](adr/0002-generic-screen-session.md)): Kazo Droid uses it for Android on unkernel, and
BoxedWine will reuse it at milestone 2 for graphical Windows programs.

## Where things are

| File | Role |
| --- | --- |
| `src/OsX86.Interface/VmScreen.cs` | The contract: `IVmScreen`, `ScreenOptions`, `ScreenMode`, `ScreenCapabilities`, `PointerInput`, `KeyInput`, `SystemKeys`, `ScreenSound` |
| `src/OsX86/Vm/VmScreen.cs`, `VmInstance.Screen.cs` | The session: one per VM, an application of the VM, closed when the VM stops |
| `src/OsX86/Engine/IScreenEngine.cs` | What an engine offers to a screen session |
| `src/OsX86/Engine/V86/V86Engine.Screen.cs`, `Ps2KeyMap.cs` | The v86 screen: input to the worker, keys as PS/2 set 1 scancodes |
| `src/OsX86.Feature/wwwroot/engine/vga-display.js` | Drawing in the worker: v86 graphical layers, text screen in 9×16 cells |
| `src/OsX86.Feature/wwwroot/engine/vga-text.js` | The only reader of v86 internal fields (218 A): text cells and graphical layers |

## The contract

- **One session per VM.** A second open gives `X86Exception` `screen-busy`. The session is an
  application of the VM (166 A): opening it starts the VM if needed, closing it (`DisposeAsync`)
  lets the grace delay stop it.
- **Permission**: `x86.vm.use`, like the other VM operations; only the calling user's VMs are
  visible (190 A), another one gives `vm-not-found`.
- **Display**: `AttachAsync(canvas)` gives a `<canvas>` (transferred to the worker as an
  `OffscreenCanvas`), `DetachAsync` takes it back. `ResizeAsync(width, height, density)` asks for a
  size; `ScreenOptions` can give one at open time (0 = the guest decides).
- **Mode**: `Mode` (`ScreenMode`: pixels, text mode, columns and rows, density) follows the guest;
  `ModeChanged` is raised on each change, a session opened late gets the mode already in place.
- **Input**: `SendPointerAsync(PointerInput)` (mouse, touch or pen, id 0 to 9, buttons, wheel),
  `SendKeyAsync(KeyInput)` (DOM key name such as `KeyA`, or a system key from `SystemKeys`: back,
  home, recent apps, menu, power, volume). `InputReady` is raised once when the guest accepts
  input; before that, input is dropped. Invalid input is refused with `ArgumentException` before
  it reaches the engine.
- **Sound**: `SetSoundAsync(ScreenSound)` (volume 0 to 1, muted) is kept per VM and applied again
  to the next session.
- **Capabilities**: `Capabilities` says what the engine can do (`Display2D`, `Gpu`, `Sound`,
  `Touch`, `RelativeMouse`, `Resize`); an app adapts its interface without knowing the engine.
- **End**: `Closed` completes when the session is closed or the VM stops; an operation on a
  closed session gives `screen-closed`.

## The v86 screen

v86 runs in a worker, with no DOM screen. `vga-display.js` draws by itself:

- **graphics**: `vga-text.js` wraps the v86 screen adapter once to receive the layers that
  `screen_fill_buffer()` produces, and `vga-display.js` puts them on the canvas (`putImageData`)
  at the same places as the v86 adapter, every 33 ms;
- **text**: the cells (CP437 character, attribute) are drawn in 9×16 with the VGA palette and the
  blinking cursor, every 100 ms, only when they change.

Capabilities: `Display2D | RelativeMouse`. v86 has no `AudioContext` in a worker (no sound) and
does not resize on request: `ResizeAsync` and `SetSoundAsync` validate, then do nothing. The
pointer becomes `mouse-delta`, `mouse-absolute` (VMware pointer) and `mouse-click` messages, the
wheel `mouse-wheel` steps (7 at most per message). Keys are translated in C# into set 1 scancodes
(`Ps2KeyMap`) and go through the worker's `keys` command.

Worker protocol: `screen-input` (`enabled`) opens or closes the screen input, `pointer`
(`action`, `kind`, `id`, `x`, `y`, `buttons`, `wheelX`, `wheelY`) carries the pointer. The worker
drops input as long as no session opened it.

## What waits

- The unkernel screen (virgl GPU on WebGL2, touch, sound, requested size) comes with the unkernel
  engine (work item 2); the final test is a test app that shows the screen of an unkernel VM.
- Standard input of a program (`ProgramRunOptions`) waits for the answers to questions Q1 and Q2
  asked to Benoit on 2026-12-09.

## Tests

- `unit`: `VmScreenTests` (session, one per VM, mode, sound, stop, refusals), `V86ScreenTests`
  (scancodes, input after `screen-input`, capabilities, kept mode), `FeatureServiceTests`
  (`x86.vm.use` permission).
- Node (`disk-tests.js`): wrapping of the v86 layers, text drawing, layer placement.

## Tasks

- [x] `IVmScreen` contract in `Ix86`, codes `screen-busy` and `screen-closed`
- [x] Session per VM, application of the VM, sound kept per VM
- [x] v86 screen: input, scancodes, graphics and text drawing in the worker
- [ ] Standard input in `ProgramRunOptions` (waits for Q1 and Q2)
- [ ] unkernel screen (waits for work item 2)
