> [Version française](../fr/moteur-unkernel.md)

# The unkernel engine

Kazo Droid work item 2 (series `android/base`, branch `android/2-unkernel-engine`),
[ADR 0001](adr/0001-second-engine-unkernel.md) and [ADR 0005](adr/0005-unkernel-engine-in-the-worker.md).
unkernel is a real Linux kernel compiled to WebAssembly. The guest's aarch64 programs go through
its JIT. Os-x86 runs it as a second engine, next to v86 ([`engine.md`](engine.md)), behind the same
`IEngine` interface. This work item delivers the engine, its worker, terminal sessions, the image
format, an Alpine aarch64 image and the tests.

## Where things are

| Path | Content |
| --- | --- |
| `src/OsX86/Engine/WorkerEngine.cs` | The common base of `V86Engine` and `UnkernelEngine`: state machine, worker channel, errors, stop, `SupportsPause` |
| `src/OsX86/Engine/EngineKind.cs` | `EngineKind` (`V86`, `Unkernel`) and their names in manifests (`v86`, `unkernel`) |
| `src/OsX86/Engine/IPtyEngine.cs` | `IPtyEngine`, `EnginePtyOptions`, `IEnginePty`: the terminal sessions of an engine |
| `src/OsX86/Engine/Unkernel/` | `UnkernelEngine`, `UnkernelStartOptions`, `UnkernelPty`, the protocol (`UnkernelProtocol`) |
| `src/OsX86.Feature/wwwroot/engine/unkernel-host.js` | The module the C# imports: creates the worker and relays messages |
| `src/OsX86.Feature/wwwroot/engine/unkernel-worker.js` | The worker: loads the SDK, starts the kernel inline, reads the distribution from the OPFS, opens ptys |
| `src/OsX86.Feature/wwwroot/unkernel/` | Vendored unkernel: the SDK (`web.mjs` and `_chunks/`), the `default.wasm` and `android.wasm` kernels, the GL renderer (`virgl.mjs`, `virgl.wasm`), the licenses and `VENDOR.json` (see [Vendoring](#vendoring)) |
| `tools/unkernel/` | `build-unkernel.sh` (build from the fork), `vendor-unkernel.py` (copy and `--check`), `web-closure.mjs`, `describe-build.mjs`; workflow `unkernel-build.yml` |
| `src/OsX86/Vm/VmConsoles.cs` | `PtyVmConsole`: a pty session behind `IVmConsole` |
| `images/alpine-aarch64/` | The recipe of the Alpine aarch64 image |
| `tests/OsX86.Tests/Engine/UnkernelEngineTests.cs` | `unit` tests (simulated worker) |
| `tests/OsX86.Tests/Vm/X86ShellUnkernelGuestTests.cs` | `guest` test (real browser, real unkernel) |

## How it works

```
C# (UnkernelEngine) ──JSON──> JsEngineWorkerChannel ──import──> unkernel-host.js ──postMessage──> unkernel-worker.js
                    <──JSON── OnWorkerMessage <──────────── callback <──────────── postMessage <──┘
                                                                                     │
                                         createKernel (inline) ◄─────────────────────┘
                                           ├─ disk wda: distribution read from osx86/images/<image>/<version>/image.bin
                                           ├─ kernel console → serial0
                                           └─ spawn → pty (terminal sessions)
```

- **`unkernel-host.js`** creates a module worker and sends it `init` with the address of the SDK
  (`../unkernel/web.mjs`) and of the kernels by variant (`default.wasm`, `android.wasm`). Every
  address must be of the same origin.
- **`unkernel-worker.js`** imports the SDK once. A command that arrives while it loads waits for
  `init` to finish. `start` checks JSPI (`checkSupport`), opens the image file in the OPFS and
  gives its `distro` range to the kernel as a read-only disk (`File.slice`, nothing is copied).
  It then calls `createKernel` inline. The kernel console output is sent in 4 ms batches. When
  the kernel ends, the engine is stopped.
- **The protocol** is described at the top of `unkernel-worker.js`. Its commands are `start`,
  `stop`, `query-state`, `write` (kernel console), `pty-open`, `pty-write`, `pty-resize`,
  `pty-kill` and `pty-close`. `pause` and `resume` are refused. Its messages are `ready`,
  `state`, `error`, `console`, `pty-opened`, `pty-output` and `pty-exit` (with the exit code).

### Terminal sessions

`UnkernelEngine` implements `IPtyEngine`. `OpenPtyAsync` runs a program, or the login shell, on a
new pty (80 × 25 by default, at most 1000 × 1000). The session gives its output
(`ReadOutputAsync`), takes bytes, changes size, receives SIGHUP (`KillAsync`) and ends with an
exit code (`Exited`). The worker holds at most 32 sessions. They all end when the engine stops.

When the VM has no agent and its profile has no serial console, `VmInstance.OpenConsoleAsync`
opens a pty session (`PtyVmConsole`, `IsSerial` false). `x86 shell` then relays the terminal line
by line, as with the agent. Ctrl+C is the byte 0x03, which the guest's line discipline turns into
SIGINT, and `exit 5` gives 5.

### Images

An unkernel image names its engine: `"engine": {"unkernel": "0.3.0"}`. Its start is described
like this:

```json
"boot": {"kind": "unkernel", "variant": "default", "disks": {"distro": "rootfs"}, "memoryMiB": 256}
```

The `distro` entry is stored uncompressed, since unkernel reads its sectors directly.
`ImageBoot.CreateStartOptions` checks the engine's major version, the `unkernel` kind, the
variant, the single `distro` disk and the lack of compression. It also refuses a persistent write
layer (the data disk comes with work item 3). The packing format is in
[`images.md`](images.md#images-of-the-unkernel-engine).

### Memory, processors, browser

- **Budget:** guest memory + 64 MiB + 16 MiB per processor. It counts toward the memory limit of
  VMs ([`vm.md`](vm.md)). A start over the limit is refused, and the VM does not start.
- **Processors:** 1 by default, 4 at most (2 on a phone, ADR 0001 §6). When the page is not
  cross-origin isolated, unkernel gives only one. The worker then sends the non-fatal error
  `cpus-limited`.
- **JSPI:** without JSPI (Chrome and Edge 137+, Firefox 153+, Safari 27+), the worker answers
  `jspi-unavailable` and `Ix86` throws `X86ErrorCodes.EngineUnavailable`. v86 VMs are unchanged.
- **No pause:** `PauseAsync` and `ResumeAsync` throw `EngineException` with the code
  `pause-unsupported`.

## Alpine aarch64 image

```sh
python -I images/alpine-aarch64/build-alpine-aarch64.py
```

The recipe downloads `alpine.erofs` (Alpine 3.24.4 aarch64) from the unkernel release
`v0.3.0-261208-e33fa0c`. It checks its size (4,046,848 bytes) and SHA-256, then packs it into
`images/build/alpine-aarch64/pack` with `--engine unkernel=0.3.0 --stored rootfs`. This recipe
needs no zstd. The built-in profile `alpine-aarch64` (256 MiB, no agent, no serial console) boots
this image. Kazo does not host it (ADR 0003): the user builds it and brings it in (import in work
item 3).

## Vendoring

unkernel is **built from source**, from the wasmdroid fork (`Aditya1404Sal/unkernel`, branch
`wasmdroid/v3`, commit `167b7b6`), the only one with the `android` kernel variant (Benoit's answer
to Q1: A).

1. `tools/unkernel/build-unkernel.sh` follows the fork's release workflow. It builds the patched
   wasm-ld (LLVM 22), kwemu, the UP and SMP kernels of each variant (`default`, then `android`
   with `arch/wasm/configs/android.config`), the data disk, the base initramfs, the GL renderer
   and the SDK. It first downloads the pinned inputs the fork can no longer find (the
   busybox-static removed from Alpine's CDN, taken from kernel.org's mirror with the same
   SHA-256). It writes `build.json`: commits, tools, SHA-256 of every file.
2. The **unkernel build** workflow (`unkernel-build.yml`) runs it by hand, or on a push that
   changes `tools/unkernel/` on an `android/*` branch. The first build took 55 minutes on GitHub
   Actions; the patched wasm-ld then stays cached. The `unkernel` artifact holds the result.
3. `python3 -I tools/unkernel/vendor-unkernel.py DIR` checks that result against `build.json` and
   copies it into `wwwroot/unkernel/` with `VENDOR.json`. That file gives the license
   "MIT AND GPL-2.0-only", the license of each part and the sources of the GPL parts: the fork at
   the given commit, Linux `7595a62d45e` with `kernel/patches/linux`, LLVM with
   `kernel/patches/llvm`.
4. CI runs `vendor-unkernel.py --check`: the bytes must be those of `VENDOR.json`, the notices
   must be there, and the Feature's static files must stay under 64 MiB (31 MiB with unkernel).

The Feature and its Store listing therefore move to "MIT AND GPL-2.0-only" (`store/store.json`).

## Tests

- **`unit`:** `UnkernelEngineTests` covers the options, the budget, the `start` command, the lack
  of pause, the life of a pty, its failures, the stop, the manifest `engine` field, the start of
  an unkernel image and its refusals, with a simulated worker (`SimulatedWorkerChannel`).
  `PackImageTests` covers `--engine` and `--stored`.
- **`guest`:** `X86ShellUnkernelGuestTests` runs `x86 vm create --profile alpine-aarch64`, then
  `x86 shell`. The pack is downloaded from a local origin into the OPFS, the VM boots, and
  `echo arch-$(uname -m)` answers `aarch64`. Ctrl+C interrupts `sleep 600` (status 130), `exit 5`
  gives 5, and the VM stops after the grace period. The test is skipped when the pack is not
  built or unkernel is not vendored. `OSX86_UNKERNEL_DIR` can name another directory that holds
  `web.mjs` and `default.wasm`. CI's `guest` job builds the image and runs the test. Measured on 2026-12-09 (Chromium 158, not isolated): download and
  boot to the prompt in 0.9 s, Ctrl+C to the prompt in 50 ms.

## Limits

- The network goes through the relay (work item 4, ADR 0004: `net-*` messages,
  `IConnectionNetworkEngine`). No screen (work item 5, ADR 0002), no data disk or image import
  (work item 3).
- x86 programs go through qemu-user, which costs a lot. Per [trial E18](../essais/e18-unkernel.md) (French), an x86-64 busybox is 2 to 6 times slower than the same i386 busybox in v86, and an i386 one 4 to 11 times. An aarch64 program runs 1.8 to 3.6 times faster than in v86. box64 (glibc, Debian) was not measured.

## Task list

- [x] Check the risks of plan §6: kernel inline in our worker, disk read from the OPFS, JSPI detectable, processors depending on isolation
- [x] `WorkerEngine`, `EngineKind`, `UnkernelStartOptions`, `IPtyEngine`
- [x] `UnkernelEngine`, `UnkernelPty`, protocol, budget, no JSPI → `EngineUnavailable`
- [x] One-engine manifest, `unkernel` boot section, `pack-image.py --engine --stored`
- [x] `unkernel-worker.js`, `unkernel-host.js`
- [x] `PtyVmConsole` and `x86 shell` on a pty
- [x] `alpine-aarch64` profile and recipe
- [x] `unit` and `guest` tests
- [x] Vendoring of the SDK, kernels and GL renderer (`tools/unkernel/` tool, `VENDOR.json`, licenses, "MIT AND GPL-2.0-only")
- [x] x86-64 bench against v86 ([E18](../essais/e18-unkernel.md), French)
