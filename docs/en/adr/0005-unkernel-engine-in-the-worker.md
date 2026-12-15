> [Version française](../../fr/adr/0005-unkernel-engine-in-the-worker.md)

# ADR 0005 — The unkernel engine: kernel in the worker, terminal sessions, stored images

**Status:** proposed on 2026-12-09 (Kazo Droid work item 2, branch
`android/2-unkernel-engine`). It details [ADR 0001](0001-second-engine-unkernel.md) and changes
one point of it (§2, see decision 4).

## Context

- ADR 0001 adds `UnkernelEngine` next to `V86Engine`. Work item 2 builds it.
- The unkernel 0.3.0 SDK (`createKernel`) can run the kernel in its own worker, or "inline" in
  the thread that calls it. Inline, it takes disk objects (`{size, readOnly, read(offset, views)}`)
  instead of its own files in the OPFS.
- The SDK cannot pause. It opens terminal sessions (`spawn` → pty: output, write, size, signal,
  end with an exit code). It says how many processors it could give (`stats().cpuLimit`): more
  than one only when the page is cross-origin isolated.
- The trial of 2026-12-09 (Chromium 158) boots Alpine 3.24 aarch64 from a disk read in the Os-x86
  OPFS, with the kernel inline in our worker: the prompt comes in under one second, with
  2 processors on an isolated page and 1 otherwise.
- v86 images are zstd "seekable" entries read by the decoder of `v86.wasm`. unkernel has no such
  decoder.

## Decision

1. **The kernel runs inline in the Os-x86 worker** (`unkernel-worker.js`, a module worker started
   by `unkernel-host.js`). The distribution (`distro`) is a read-only disk read **in place** from
   the image's `image.bin` (OPFS, `File.slice`), never copied into unkernel's own storage. One
   guest per worker, as with v86.
2. **The manifest names exactly one known engine.** `engine` is `{"v86": "<version>"}` or
   `{"unkernel": "<version>"}`. No known engine, or both: the manifest is refused
   (`ManifestInvalid`, decision 169). Any other unknown key is ignored. The "same major version"
   rule applies to each engine.
3. **`boot` section of an unkernel image:** `{"kind": "unkernel", "variant": "default" |
   "android", "disks": {"distro": "<entry>"}, "memoryMiB": …}`. The `distro` entry is **stored
   uncompressed** (no `rawSize` or `blockSize`). `pack-image.py` writes it with
   `--engine unkernel=<version> --stored <entry>`, and then needs no zstd. No persistent write
   layer and no data disk: they come with work item 3.
4. **The options stay in `EngineStartOptions`** (a change to ADR 0001 §2). It gains `Engine`
   (`EngineKind.V86` by default) and an `Unkernel` part (`UnkernelStartOptions`: variant,
   processors, distribution, GPU, kernel command line addition). The v86 fields stay where they
   are and are refused for unkernel. Moving them into a `V86StartOptions` would change every v86
   caller for no gain today. It will be done in its own PR if a third engine comes.
5. **A common `WorkerEngine` base.** `V86Engine` and `UnkernelEngine` share the state machine,
   the worker channel, the errors and the stop. Each keeps only what is its own.
6. **Terminal sessions: `IPtyEngine`.** An engine that can open ptys says so (`OpenPtyAsync` →
   `IEnginePty`: output, write, size, signal, exit code). For a VM with no agent whose profile has
   no serial console, `x86 shell` opens a pty session (login shell) instead of the serial
   fallback. Ctrl+C is the byte 0x03 given to the guest's line discipline. The kernel console
   (`serial0`) keeps the boot messages. At most 32 sessions per VM.
7. **No pause.** `IEngine.PauseAsync` and `ResumeAsync` fail with `pause-unsupported`
   (`WorkerEngine.SupportsPause` is false for unkernel). The grace period stops the VM.
8. **Memory budget** (ADR 0001 §4): guest memory + 64 MiB + 16 MiB per processor. Memory is
   64 to 4096 MiB, processors 1 to 4.
9. **Processors:** one by default. When the browser gives fewer than asked, the worker says so
   with a non-fatal `cpus-limited` error and the VM starts anyway.
10. **No JSPI:** the worker answers `jspi-unavailable`, and `Ix86` throws
    `X86ErrorCodes.EngineUnavailable` with the reason.
11. **Connection-level network, no screen yet:** with `EngineStartOptions.Network`, the worker
    gives the kernel the `relayBackend` of `unkernel-net.js` (work item 4, ADR 0004);
    `UnkernelEngine` implements `IConnectionNetworkEngine` and passes `net-*` messages through
    untouched both ways, and `VmInstance` plugs it into the user's network at start. The keyboard
    option stays refused; the screen comes with work item 5 (ADR 0002).
12. **Built-in profile `alpine-aarch64`** (256 MiB, no agent, no serial console) and recipe
    `images/alpine-aarch64/build-alpine-aarch64.py`. The recipe takes `alpine.erofs` from the
    unkernel release, pinned by size and SHA-256, and packs it. Kazo hosts no image (ADR 0003).

## Consequences

- The `guest` test `X86ShellUnkernelGuestTests` does what a user does. It downloads the pack from
  a local origin, boots the VM and opens `x86 shell` (pty, `uname -m` = `aarch64`, Ctrl+C,
  `exit 5`, one `wget` the window allows and one it refuses, through the test relay). It also
  checks the stop after the grace period.
- Work item 3 (image import) reads the format of 2 and 3. Work item 5 adds the screen.
- An unkernel image cannot use zstd frames until unkernel has a decoder. Its size in the OPFS is
  therefore its raw size.

## Rejected options

- **The kernel in unkernel's own worker:** the distribution would have to be copied into
  unkernel's storage (a duplicate in the OPFS) or passed to it by messages, and the consoles
  would take one more hop.
- **Decompressing `distro` at start:** a copy the size of the image, in memory or in the OPFS, at
  every start.
- **An aarch64 Os-x86 agent:** the SDK's ptys already give the shell, signals and exit code
  (ADR 0001 §7).
