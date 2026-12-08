> [Version française](../../fr/adr/0001-second-engine-unkernel.md)

# ADR 0001 — A second engine: unkernel

**Status:** accepted on 2026-12-08 (A1 and A4 of the [Android plan](../android-plan.md); Q4: B).

## Context

- Os-x86 runs its VMs with v86 (32-bit x86 PC, BSD-2) behind the `IEngine` abstraction
  (decision 3), designed to take another engine (decision 4, x64 step).
- unkernel (`pithings/unkernel`, and wasmdroid's fork `Aditya1404Sal/unkernel`) is a real Linux
  7.x kernel compiled to wasm. aarch64 programs are emulated by a JIT. It boots Alpine and Debian,
  Android with its variant, and x86-64 and i386 programs through box64 or qemu-user.
- Licences: kernel, emulator and patches under GPL-2.0 (`unkernel.wasm`, with BusyBox);
  JavaScript SDK and page under MIT. The npm package is "MIT AND GPL-2.0-only". Os-x86 is MIT and
  its images already carry a GPL-2.0 Linux kernel, published with its sources (plan of
  2026-11-11, §12).
- The SDK needs JSPI: Chrome and Edge 137+, Firefox 153+, Safari 27+. The Android variant only
  works in Chrome and Edge (wasmdroid README).

## Decision

1. **`UnkernelEngine` implements `IEngine`** next to `V86Engine`. It lives in
   `src/OsX86/Engine/Unkernel/`, with an `unkernel-worker.js` worker in
   `src/OsX86.Feature/wwwroot/engine/`.
2. **Start options become specific to each engine.** `EngineStartOptions` keeps a common core
   (memory, consoles, network, display). A `V86StartOptions` part takes what is specific to v86
   (BIOS, IDE, VGA, scancodes). An `UnkernelStartOptions` part describes the kernel (`default` or
   `android` variant), the CPU count, the read-only `distro` image, the data disk, the GPU, the
   command line and the screen. The image manifest names its engine (`engine: "v86"` or
   `"unkernel"`); a missing or unknown engine is refused without writing anything (decision 169).
3. **The MIT SDK is vendored and pinned** like v86 (`tools/unkernel/`, `VENDOR.json` with
   checksums). Every update is a PR of its own.
4. **The memory budget** (decision 165 A) counts the guest's memory plus a margin per CPU. A start
   that does not fit is refused with `VmMemoryBudgetExceededException`.
5. **No JSPI**: `Ix86.StartVmAsync` fails with `X86ErrorCodes.EngineUnavailable` and a readable
   reason ("this browser has no JSPI"). v86 VMs are not affected.
6. **One CPU by default**; several only when the page is cross-origin isolated
   (`crossOriginIsolated`), up to 4 on a computer and 2 on a phone, like unkernel's page.
7. **No Os-x86 agent in these guests.** The guest agent is an i386 program (work item 5). On
   unkernel, programs and consoles go through the kernel's terminal server (`kwbox tty`, the SDK's
   `exec` and `spawn`), behind the same `IVmConsole` interface.
8. **The kernel is vendored in the Feature** (Q4: B). `unkernel.wasm`, its Android variant and
   the GL renderer (`virgl.wasm`) are in `src/OsX86.Feature/wwwroot/unkernel/`, with their
   `LICENSE` (GPL-2.0), `THIRD-PARTY.md` and the exact address of their sources (fork commit).
   The Feature package is published under "MIT AND GPL-2.0-only", and its Store listing says so.
   The rest of the repository stays MIT.
9. **Neither Windows nor DOS** on this engine: program detection (decision 162) keeps sending them
   to v86.

## Q4 — How to ship the wasm kernel (GPL-2.0)? Answer: B

> `unkernel.wasm` (and its Android variant) is a GPL-2.0 program. The MIT SDK loads it and calls
> its exported functions. Os-x86 is MIT.

- **A) (Recommended, not chosen)** The kernel is an **image file**, never in the Os-x86 `.kazoapp` package.
  It ships in the image pack (for Android: the pack the user downloads, ADR 0003; for Alpine: the
  test image), with its sources in the same place. The Os-x86 repository holds only the MIT SDK.
  It is the same rule as for the Linux kernel of our v86 images.
- **B) Chosen on 2026-12-08.** The kernel is vendored in the Feature, which becomes "MIT AND GPL-2.0-only" like the npm
  package. Simpler to ship, but the whole Feature is published under a mixed licence, and the
  licence notice and the source offer must follow it in the Store.
- **C)** A separate `OsX86.Engine.Unkernel` project under GPL-2.0, loaded as a shared library
  (Kazo ADR 0261). The licences stay well apart, but it takes one more package and one more
  dependency.
- **Other:** (specify)

## Consequences

- Os-x86 has two engines, and CI tests both: an aarch64 Alpine `guest` test on top of i386 Alpine.
- The "Linux x86-64" step (plan §3.4) can be measured in work item 2. Choosing unkernel for that
  step will be a separate decision, after the bench.
- `Ix86` does not change for this engine alone. The screen session is ADR 0002.

## Rejected options

- **A separate Feature for unkernel** (choice B or C of question A1): VM, image, network, role and
  administration management would be done twice.
- **An iframe of the wasmdroid page** (choice C of question A1): nothing is shared.
