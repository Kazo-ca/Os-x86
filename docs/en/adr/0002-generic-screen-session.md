> [Version française](../../fr/adr/0002-generic-screen-session.md)

# ADR 0002 — A generic screen session in `Ix86`

**Status:** accepted on 2026-12-08, for the Android app of the [Android plan](../android-plan.md).
It will also serve BoxedWine at milestone J2 (graphical Linux and DOS).

## Context

- Os-x86 opens **no VM window** (decision 106). The client app shows the screen: BoxedWine for
  graphical Windows, Linux and DOS (plan of 2026-11-11, §1.1).
- `IEngine.AttachDisplayAsync` already transfers a `canvas` to the worker as an `OffscreenCanvas`,
  but `Ix86` only exposes text consoles today.
- Android's screen goes through virgl: drawing happens on WebGL2, in the worker. Input is a touch
  screen (evdev `tablet`), plus the keyboard, the wheel, and the Back, Home and Recents keys. Sound
  comes in PCM chunks.
- `Os-x86.Interface` names neither Wine (decision 29 C) nor Android.

## Decision

1. **`Ix86.OpenScreenAsync(Guid vmId, ScreenOptions options, CancellationToken)`** returns an
   `IVmScreen`, bound to the calling user (decision 190 A). One open screen per VM; a second call
   returns a new error, `X86ErrorCodes.ScreenBusy` (`screen-busy`).
2. **`IVmScreen`**:
   - `AttachAsync(object canvas)` and `DetachAsync()`: the app window's canvas, drawn by the
     worker (2D or WebGL2 depending on the engine);
   - `ResizeAsync(width, height, dpi)`;
   - `SendPointerAsync(PointerInput)`: press, drag, release, cancel, wheel; in guest screen
     coordinates; `Kind` = touch, mouse or pen;
   - `SendKeyAsync(KeyInput)`: a DOM key code (`KeyboardEvent.code`), translated by the engine;
     system keys (Back, Home, Recents, Menu) are named Linux codes, without the word "Android";
   - `Sound`: volume from 0 to 1 and mute, per VM (decision 133); sound only starts after a user
     gesture in the window, as the browser requires;
   - `ModeChanged` (size, text or graphics) and `InputReady` (the guest opened its keyboard or
     touch screen) events.
3. **A program's standard input**: `ProgramRunOptions` (of `Ix86.RunProgramAsync`) takes an input
   `Stream`. That is what `cmd package install -S <size>` needs, as it reads the APK from its
   standard input. The app never reads the whole file into memory.
4. **Permissions**: opening a VM's screen needs the same rights as starting it. The screen of
   another user's VM is never reachable.
5. **Public API**: the new types go into `PublicAPI.Unshipped.txt` of `Os-x86.Interface`.

## Consequences

- BoxedWine can reuse `IVmScreen` at milestone J2, instead of a contract of its own.
- The app's window stays in charge of its keys: it decides what it sends to the guest. Held
  keyboard and captured mouse (lot 3, ADR 20 of the Os-x86 plan) are still to do in Kazo.
- For v86, work item 5 only implements 2D display. The GPU concerns unkernel only.

## Rejected options

- **An Android-specific contract** (`IAndroid`): it would break rule 29 C and would not serve
  BoxedWine.
- **A screen window opened by Os-x86**: against decision 106.
