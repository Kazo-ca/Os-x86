> [Version française](../fr/plan-android.md)

# Plan: Android in Kazo OS through Os-x86

Proposed and approved on 2026-12-08. This plan follows the evaluation of
[wasmdroid](https://github.com/Aditya1404Sal/wasmdroid), which runs Android 17 (LineageOS 24) in a
browser tab. It contains **no code**. All its questions are answered (section 1). The ADRs are in
[`adr/`](adr/README.md).

## 1. Decisions (2026-12-08)

| # | Question | Answer |
| --- | --- | --- |
| A1 | How to bring Android into Kazo OS | **A**: unkernel becomes a second `IEngine` of Os-x86. A separate Android app uses it through `Ix86`, like BoxedWine. |
| A2 | Next step | **B**: the plan and the ADRs straight away, without a measurement trial first. |
| A3 | Hosting the images (about 1.5 GB) | **B**: Kazo hosts nothing and the OS downloads nothing. The app gives the download link, and the user picks the downloaded file at first start. |
| A4 (Q4) | Shipping unkernel's wasm kernel (GPL-2.0) | **B**: the kernel (`default` and `android` variants) and the GL renderer are vendored in the Feature, which becomes "MIT AND GPL-2.0-only". |
| A5 (Q5) | After the first start | **A**: a snapshot is kept in the VM's OPFS at shutdown and resumed at the next start; it is dropped when the engine or the image changes. |
| A6 (Q6) | Order against the Os-x86 milestones | **A**: work items 2 to 5 run in parallel with milestones 0 and 1. The generic screen session is defined here, and BoxedWine takes it at J2. |
| A7 (Q7) | The app's name | **A**: **Kazo Droid**, identifier `ca.kazo.droid`, repository `Kazo-ca/Os-App-Droid` ("Android" is a Google trademark). |
| A8 (Q8) | Who builds and publishes the pack | **A**: the Os-App-Droid CI, in its GitHub releases, with the corresponding sources. |

**A1 replaces decision 294 A** of 2026-11-18 ([series 26](../conception/serie-26-envoyee.md)):
unkernel is no longer only watched. Trial E18 ([planned studies](../conception/etudes-prevues.md))
becomes the measurement of work item 2.

**What changed since decision 294**:

- unkernel now runs aarch64 programs, no longer riscv64.
- x86-64 and i386 programs run through box64 (Debian) and qemu-user (Alpine).
- The Android variant exists.
- Its worker mode is still marked "experimental" (unkernel README, 2026-12-08).

## 2. What we take

**wasmdroid** (MIT repository, created 2026-12-06) is built on **unkernel** (the fork
`Aditya1404Sal/unkernel`, branch `wasmdroid/v3`, from `pithings/unkernel`):

- a real Linux 7.x kernel compiled to WebAssembly. Only the programs' code is emulated: aarch64
  (arm64) code, translated to wasm by a JIT;
- an Android variant of the kernel (binder, BPF, touch screen);
- Android's OpenGL ES drawing through Mesa's virgl driver, replayed on WebGL2 by virglrenderer
  compiled to wasm;
- a JavaScript SDK (`js/`) and a page (`web/`) under the **MIT** licence. The kernel, the emulator
  and their patches are under **GPL-2.0**;
- the Android page (`web/src/android*.ts`, MIT): start, touch screen, Back, Home and Recents
  buttons, APK install through `cmd package install`, and saving the session as a snapshot.

**Limits found** (wasmdroid and unkernel READMEs, 2026-12-08):

- **Browsers:** Chrome or Edge on a computer, or Chrome on Android. JSPI is required. No iPhone or
  iPad.
- **Memory:** about 3 GB for the tab with 4 CPUs (2 GiB for the guest, `MEMORY_MIB = 2048`).
- **Image:** a 900 MB `android.erofs` system image.
- **Start:** a cold boot takes about a minute. wasmdroid's "already booted" snapshot is made with
  tools that are not published.
- **Apps:** arm64 only, with the image's seven F-Droid apps. No Google Play.
- **Network:** TCP only, through a Wisp server.

**What unkernel also brings to Os-x86**: aarch64 Alpine and Debian at wasm speed, and Linux x86-64
programs through box64 or qemu-user. It is a candidate for the "Linux x86-64 on an engine chosen
after a bench" step (decision 4, plan of 2026-11-11 §3.4). It runs neither Windows nor DOS: those
programs stay on v86.

## 3. Architecture

| Piece | Role for Android |
| --- | --- |
| **Kazo OS** | No change planned (see section 5). |
| **Os-x86** (`ca.kazo.x86`) | Adds the unkernel engine ([ADR 0001](adr/0001-second-engine-unkernel.md)), a generic screen session in `Ix86` ([ADR 0002](adr/0002-generic-screen-session.md)), importing an image from the user's computer ([ADR 0003](adr/0003-images-brought-by-the-user.md)) and the network of unkernel guests through the relay ([ADR 0004](adr/0004-unkernel-guest-network.md)). Keeps its rules: per-user VMs, memory budget, `x86:vm-manager` role, admin pages, journal. Still **no VM window** (decision 106). |
| **`Os-x86.Interface`** | Stays generic: it names neither Android nor Wine (decision 29 C). It gains the screen session and a program's standard input. |
| **Kazo Droid** (`ca.kazo.droid`, repository `Kazo-ca/Os-App-Droid`, A7) | An ordinary Kazo app, like BoxedWine. It shows Android's screen in its window, with touch, keyboard, sound and the Back, Home and Recents buttons. It guides the first start ("download here, then pick the file"). It installs `.apk` files (double-click in the File Explorer, through an association). It depends on Os-x86 (required dependency, Kazo ADR 0248). |
| **Android pack** | A file the user downloads. It holds `android.erofs` and a manifest with the checksums. The Android kernel and the GL renderer are in the Feature (A4). It is built by the Os-App-Droid CI and published in its releases with the sources (A8). |

**First start:**

1. The user opens the app. Os-x86 is a required dependency, so `Ix86` is there.
2. No Android pack is in the OPFS: the app shows the download link and a "Pick the downloaded file"
   button.
3. Os-x86 imports the file into its image store (ADR 0003). The manifest is validated before
   anything is written, and the SHA-256 is checked per chunk.
4. The app creates its Android VM through `Ix86` (profile `android`), starts it and opens a screen
   session (ADR 0002).
5. Os-x86 starts unkernel in a Web Worker, with the image read-only and the VM's data disk in the
   OPFS. The network goes through the relay when the Kazo server is there (ADR 0004).
6. Android's home screen shows after about a minute from cold. At shutdown a snapshot is kept:
   later starts resume it in a few seconds (A5).

## 4. Work items (Os-x86 series `android/base`, then the app's repository)

ADRs come before code: this plan and ADRs 0001 to 0004 are work item 1. One work item = one
thread, one `android/<n>-<topic>` branch, one PR to `android/base`.

| # | Work item | Repository | Content | Demonstration |
| --- | --- | --- | --- | --- |
| 1 | Plan and ADRs | Os-x86 | This document, ADRs 0001 to 0004 | Review |
| 2 | unkernel engine | Os-x86 | MIT SDK, kernel (`default` and `android` variants) and GL renderer vendored and pinned in the Feature, with their sources and the "MIT AND GPL-2.0-only" notice (A4, a tool like `tools/v86/`); Feature package size checked (64 MiB at most); `UnkernelEngine : IEngine`, worker, consoles, states, memory budget, JSPI detection; aarch64 Alpine test image; the measurements of trial E18. x64 step bench: an x86-64 program through qemu-user or box64, compared with v86. | `x86 shell` on an unkernel Alpine VM; `guest` test |
| 3 | Image import | Os-x86 | Import of a `File` picked by the user into `osx86/images/` (streamed read, SHA-256 per chunk, quota checked first, start over on failure), `unkernel` pack type in the manifest, per-VM data disk in the OPFS | 1 GB import checked; an altered file refused |
| 4 | Network | Os-x86 | unkernel's network wired to the Os-x86 gateway: identity per flow, rules, permission window, journal, Kazo relay (Kazo ADR 0255) | A web page in the guest; "Refuse" blocks |
| 5 | Screen session | Os-x86 | `Ix86.OpenScreenAsync`: canvas, GPU (virgl on WebGL2), touch, keyboard, wheel, per-VM sound volume and mute, size and density; a program's standard input (for `cmd package install`) | A test app shows the screen of an unkernel VM |
| 6 | New repository `Kazo-ca/Os-App-Droid` | App | Repository created from the user's PC (a cloud thread cannot create one), `Os-AppTemplate` model, Kazo OS submodule, unkernel fork submodule | Green CI |
| 7 | Android pack | App (A8) | CI that builds `android.erofs` from the pinned fork (Linux, root, loop mounts), then publishes the pack and its corresponding sources (GPL: kernel, BusyBox, LineageOS, F-Droid apps) | Pack published and verifiable |
| 8 | Kazo Droid app | App | Window, first-start wizard, screen, touch, buttons, sound, `.apk` install, a clear message in unsupported browsers | Android to its home screen in Kazo OS; an APK installed by double-click |
| 9 | Snapshot (A5) | Os-x86 and app | unkernel's `vm.snapshot` in the VM's OPFS, restored at start, dropped when the engine or the image changes (like v86's saved state, plan §13) | Second start in a few seconds |
| 10 | Store | App and Os-AppMarketPlace | Listing, README = Store listing, "Try it" link, publication | App in the Store |

Work items 2 to 5 can run in parallel after work item 1. Work item 8 depends on 3, 5 and 7. Work items
2 to 5 run in parallel with Os-x86 milestones 0 and 1 (A6).

## 5. Kazo OS: no ADR needed for now

- **The 900 MB file** does not go through the Kazo file system (128 MiB at most per file, Kazo
  ADR 0245). Os-x86 reads it straight from the browser's file picker and writes it to its OPFS,
  where it already stores its downloaded images.
- **The app's dependency on Os-x86** already exists (Kazo ADR 0248).
- **The `.apk` association** is declared in the app's manifest, with no Kazo change.
- **Later, maybe**: lot 3 of the Os-x86 plan foresees Kazo ADRs for sound (19) and for held
  keyboard and captured mouse (20). Android's touch screen does not need a captured mouse, and
  per-VM sound is done in Os-x86 (trial E5).

## 6. Risks to check in work item 2

- **unkernel's worker mode.** Disks and network are given to the worker as descriptions
  (`{ kind: "data" }`, `{ kind: "wisp" }`), not objects. Os-x86 must supply its own OPFS disks
  (per-user and per-VM paths) and its own network. If the SDK does not allow it, two ways: a small
  patch to the fork, published, or a bridge through a `MessagePort`.
- **Memory.** Kazo OS (Blazor) and a 2 GiB Android VM share the tab. The Os-x86 memory budget
  (decision 165 A) must refuse a start that does not fit, instead of letting the tab crash.
- **Cross-origin isolation.** Several CPUs need `SharedArrayBuffer`. Kazo OS has it (COOP
  `same-origin`, COEP `credentialless`), but not on `localhost` without a service worker. Without
  it, the VM runs on one CPU.
- **Young projects.** wasmdroid is two days old and unkernel less than a month. We pin an exact
  commit, and every update is a PR of its own, as for v86.
- **Licences.** The Feature becomes "MIT AND GPL-2.0-only" (A4): the licence notice and the
  kernel's sources come with every version of the Feature, in the Store too. The sources of the
  image's GPL parts are published next to the pack (ADR 0003).
- **Feature size.** The kernel, its Android variant and the GL renderer must fit with the rest in
  64 MiB compressed. To measure in work item 2.
- **Trademarks.** "Android" is a Google trademark, and "LineageOS" the name of a project that
  protects it. Hence the name Kazo Droid (A7).

## 7. Questions

All asked and answered on 2026-12-08 (A1 to A8, section 1). Work item 1 is done when this PR is
merged into `android/base`.
