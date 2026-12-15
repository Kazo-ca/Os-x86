#!/usr/bin/env python3
"""Builds the Alpine aarch64 test image of the unkernel engine (Kazo Droid work item 2, ADR 0005).

The image is the Alpine distribution that unkernel publishes for its own kernel: an erofs file
system (label kwroot, aarch64 programs) taken from the GitHub release of the unkernel version
vendored in src/OsX86.Feature/wwwroot/unkernel/, verified against the SHA-256 pinned below (the
value of that release's distros.json). Nothing is rebuilt: the file is packed as it is, stored
uncompressed, because the kernel reads it at random through its block device.

Output (git-ignored, never committed): images/build/alpine-aarch64/
    alpine.erofs    the distribution, byte for byte from the release
    pack/           the published form: chunk-NNNNN.bin, manifest.json (format 1, engine unkernel),
                    manifest.sha256, sources.json; made by images/tools/pack-image.py

Run from the repository root with an isolated interpreter (standard library only; the pack tool
needs zstd only for compressed entries, and this image has none):

    python -I images/alpine-aarch64/build-alpine-aarch64.py [--download-dir DIR] [--output-dir DIR]

The download goes to an empty directory of its own (default images/alpine-aarch64/download,
git-ignored) and is treated as untrusted: it is hashed, size-checked and never executed.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import subprocess
import sys
import urllib.request
from pathlib import Path

# The unkernel release whose kernel is vendored (wwwroot/unkernel/VENDOR.json): its distros.json
# (abi 6) lists the images that kernel boots. An image of another abi does not boot.
UNKERNEL_VERSION = "0.3.0"
UNKERNEL_RELEASE = "v0.3.0-261208-e33fa0c"
RELEASE_URL = f"https://github.com/pithings/unkernel/releases/download/{UNKERNEL_RELEASE}/"
DISTRO_FILE = "alpine.erofs"
DISTRO_SIZE = 4046848
DISTRO_SHA256 = "dc82c43f120ba8e0ff9444dc80da489519c8e97fcd9c979b99630e12f297046a"
DISTRO_IMAGE = "alpine-3.24.4-aec4c39d8fbadfdc"
ALPINE_VERSION = "3.24.4"
USER_AGENT = "os-x86-build-alpine-aarch64"

HERE = Path(__file__).resolve().parent
REPO_ROOT = HERE.parents[1]
PACK_TOOL = REPO_ROOT / "images" / "tools" / "pack-image.py"
IMAGE_ID = "alpine-aarch64"
IMAGE_VERSION = "0.1.0"
DEFAULT_DOWNLOAD = HERE / "download"
DEFAULT_OUTPUT = REPO_ROOT / "images" / "build" / IMAGE_ID
CHUNK = 1024 * 1024
SOURCES = {
    "components": [
        {"name": "alpine-aarch64 (unkernel distro image)", "license": "various (Alpine packages: GPL-2.0-only busybox, MIT musl, ...)",
         "origin": f"{RELEASE_URL}{DISTRO_FILE}", "recipe": "https://github.com/pithings/unkernel/tree/main/distros",
         "packages": "https://pkgs.alpinelinux.org/packages?branch=v3.24&arch=aarch64"},
    ],
    "note": "The erofs file is unkernel's published Alpine image; the sources of its packages are those of the "
            f"Alpine {ALPINE_VERSION} release (aports), and unkernel's distros/ recipe says how it was assembled.",
}


def download(url: str, destination: Path, expected_sha256: str, expected_size: int) -> None:
    """Downloads url to destination, hashing while writing; refuses another size or SHA-256. The
    file only gets its final name once verified."""
    print(f"  download {url}")
    request = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    partial = destination.with_name(destination.name + ".part")
    digest = hashlib.sha256()
    received = 0
    with urllib.request.urlopen(request, timeout=300) as response, partial.open("wb") as out:
        for chunk in iter(lambda: response.read(CHUNK), b""):
            received += len(chunk)
            if received > expected_size:
                out.close()
                partial.unlink()
                raise SystemExit(f"{destination.name}: more than {expected_size} bytes received, download refused")
            digest.update(chunk)
            out.write(chunk)
    actual = digest.hexdigest()
    if received != expected_size or actual != expected_sha256:
        partial.unlink()
        raise SystemExit(f"{destination.name}: {received} bytes with SHA-256 {actual}; expected {expected_size} bytes with {expected_sha256}")
    os.replace(partial, destination)


def pack(output: Path) -> None:
    """Runs images/tools/pack-image.py: one stored entry, engine unkernel."""
    pack_dir = output / "pack"
    pack_dir.mkdir(exist_ok=True)
    boot = {"kind": "unkernel", "variant": "default", "disks": {"distro": "rootfs"}, "memoryMiB": 256}
    build = {
        "recipe": "images/alpine-aarch64/build-alpine-aarch64.py",
        "alpine": ALPINE_VERSION,
        "architecture": "aarch64",
        "unkernel": UNKERNEL_RELEASE,
        "distro": {"file": DISTRO_FILE, "image": DISTRO_IMAGE, "size": DISTRO_SIZE, "sha256": DISTRO_SHA256},
    }
    (pack_dir / "boot.json").write_text(json.dumps(boot, indent=2) + "\n", encoding="utf-8", newline="\n")
    (pack_dir / "build.json").write_text(json.dumps(build, indent=2) + "\n", encoding="utf-8", newline="\n")
    sources = dict(SOURCES, image=IMAGE_ID, version=IMAGE_VERSION)
    (pack_dir / "sources.json").write_text(json.dumps(sources, indent=2) + "\n", encoding="utf-8", newline="\n")
    command = [sys.executable, "-I", str(PACK_TOOL), "pack", "--image", IMAGE_ID, "--version", IMAGE_VERSION,
               "--engine", f"unkernel={UNKERNEL_VERSION}", "--stored", "rootfs", "--entry", f"rootfs={output / DISTRO_FILE}",
               "--boot-json", str(pack_dir / "boot.json"), "--build-json", str(pack_dir / "build.json"),
               "--output", str(pack_dir)]
    subprocess.run(command, check=True)
    subprocess.run([sys.executable, "-I", str(PACK_TOOL), "check", str(pack_dir)], check=True)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--download-dir", type=Path, default=DEFAULT_DOWNLOAD,
                        help="empty directory that receives the download (default: images/alpine-aarch64/download, git-ignored)")
    parser.add_argument("--output-dir", type=Path, default=DEFAULT_OUTPUT,
                        help="where the image goes (default: images/build/alpine-aarch64, git-ignored)")
    args = parser.parse_args()
    download_dir = args.download_dir.resolve()
    output = args.output_dir.resolve()
    download_dir.mkdir(parents=True, exist_ok=True)
    if any(download_dir.iterdir()):
        raise SystemExit(f"{download_dir} is not empty: the download directory must be an empty directory of its own")
    try:
        downloaded = download_dir / DISTRO_FILE
        download(RELEASE_URL + DISTRO_FILE, downloaded, DISTRO_SHA256, DISTRO_SIZE)
        output.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(downloaded, output / DISTRO_FILE)
        pack(output)
        print(f"Built {IMAGE_ID} {IMAGE_VERSION} (Alpine {ALPINE_VERSION} aarch64, unkernel {UNKERNEL_RELEASE}) in {output}")
        return 0
    finally:
        shutil.rmtree(download_dir, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
