> [Version française](../../fr/adr/0003-images-brought-by-the-user.md)

# ADR 0003 — Images brought by the user

**Status:** proposed on 2026-12-08. The principle is decided (A3 of the
[Android plan](../android-plan.md)); the place of publication waits for the answer to **Q8**.

## Context

- The Android pack weighs about 1 GB: the Android kernel and the GL renderer (wasm), plus
  `android.erofs` (900 MB). That is far beyond a `.kazoapp` package (64 MiB) and a Kazo file
  (128 MiB, Kazo ADR 0245).
- The Os-x86 v86 images are downloaded by the storage worker, from R2 (decision 202), with a
  manifest, a SHA-256 per 32 MiB chunk and resume (work item 3).
- Decision A3: for Android, Kazo hosts nothing and the OS downloads nothing. The app gives a link,
  the user downloads the file with their browser, then picks it at start.
- Decision 128 already allows importing a personal image; an admin imports a shared image (124.4).
- The image holds GPL code (kernel, BusyBox, LineageOS) and the F-Droid apps, each under its own
  licence. Whoever publishes the image must publish the corresponding sources.

## Decision

1. **Format**: an `.x86pack` file (stored zip, no compression) that holds `manifest.json` (format 1
   of work item 3, plus `engine: "unkernel"`), the image's files and their checksums. The manifest
   gives the name, the version, the engine, the kernel variant, the advised memory and the address
   of the sources.
2. **`Ix86.ImportImageAsync(object file, ImageScope scope, IProgress<ImportProgress>?,
   CancellationToken)`**, where `file` is the browser `File` picked in the app's window
   (`<input type="file">`). The storage worker:
   - reads and validates the manifest first, and refuses an unknown format, engine or size without
     writing anything (decision 169);
   - checks the OPFS quota before starting;
   - copies as a stream to `osx86/images/<image>/<version>/`, with the SHA-256 of each chunk;
   - on failure or cancel, deletes the partial folder (no resume: the file is local, starting over
     is fast).
3. **Scope**: `ImageScope.Personal` for the user (decision 128), `ImageScope.Shared` for an
   authenticated admin (124.4).
4. **No download by the OS**: the app shows the link and the size; Os-x86 never reads an address
   for this type of image.
5. **Sources**: the link's page also gives the corresponding sources and the list of licences, as
   for our v86 images (plan of 2026-11-11, §12).

## Q8 — Who builds and publishes the Android pack?

> The pack is built from the pinned unkernel fork (Linux, root, loop mounts, about 1.1 GB of
> inputs). A GitHub release accepts a file up to 2 GiB, and a download by hand needs no CORS.

- **A) ✨(Recommended)** The **app repository's** CI builds the pack and publishes it in its GitHub
  releases, with the sources. The app and its pack go together, and the app's link points to its
  own release.
- **B)** The **Os-x86** CI builds and publishes it, next to the recipes of its other images. All
  images are in one place, but Os-x86 would carry an Android image that nothing else uses.
- **C)** Nobody publishes it: the app explains how to build it yourself. We have no source duty,
  but almost nobody will be able to use it.
- **Other:** (specify)

## Consequences

- Work item 3 adds the import to `ImageStore`, next to the download.
- An update of the pack is a new file to download. The app compares the imported manifest's version
  with the one it expects and says so (decision 127: update or cancel).
- The pack can also serve other brought images (an aarch64 Debian, for example).
