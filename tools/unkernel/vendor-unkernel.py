#!/usr/bin/env python3
"""Vendors unkernel into src/OsX86.Feature/wwwroot/unkernel (Kazo Droid work item 2, ADR 0005).

unkernel is built from source by tools/unkernel/build-unkernel.sh (the wasmdroid fork pinned
there, Benoit's answer Q1 = A): this script takes its output directory, checks it against the
build.json the build wrote, copies the files the engine loads into the Feature and writes
VENDOR.json (provenance, the sources of the GPL parts and the SHA-256 of every file).

    python -I tools/unkernel/vendor-unkernel.py BUILD_DIR   # copy a build into the Feature
    python -I tools/unkernel/vendor-unkernel.py --check     # check the vendored files (CI)

--check rebuilds nothing: it verifies that every file of wwwroot/unkernel is the one VENDOR.json
names, that the notices are there, and that the Feature's static files stay within the Store's
64 MiB. Standard library only; no network access.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import shutil
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WWWROOT = ROOT / "src" / "OsX86.Feature" / "wwwroot"
TARGET = WWWROOT / "unkernel"

# What the engine loads (unkernel-host.js and unkernel-worker.js), and the notices that go with it.
# The SDK's chunks (_chunks/*.mjs, the modules web.mjs imports) come in addition, as the build lists them.
ENGINE_FILES = ["web.mjs", "default.wasm", "android.wasm", "virgl.mjs", "virgl.wasm"]
CHUNKS = "_chunks/"
NOTICE_FILES = ["LICENSE", "LICENSE-MIT", "THIRD-PARTY.md"]
VENDOR = "VENDOR.json"
LICENSE = "MIT AND GPL-2.0-only"

# The Store refuses a Feature whose static files are larger than this.
MAX_FEATURE_BYTES = 64 * 1024 * 1024
# A single vendored file larger than this is a wrong input, not a kernel.
MAX_FILE_BYTES = 40 * 1024 * 1024


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def fail(message: str) -> None:
    print(f"vendor-unkernel: {message}", file=sys.stderr)
    sys.exit(1)


def read_json(path: Path) -> dict:
    try:
        value = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        fail(f"cannot read {path}: {error}")
    if not isinstance(value, dict):
        fail(f"{path} is not a JSON object")
    return value


def vendor(build: Path) -> None:
    description = read_json(build / "build.json")
    built = description.get("files")
    if not isinstance(built, dict):
        fail("build.json has no files")
    chunks = sorted(name for name in built if isinstance(name, str) and name.startswith(CHUNKS) and name.endswith(".mjs") and "/" not in name[len(CHUNKS):])
    names = ENGINE_FILES + NOTICE_FILES + chunks
    for name in names:
        path = build / name
        if not path.is_file():
            fail(f"the build has no {name}")
        if path.stat().st_size > MAX_FILE_BYTES:
            fail(f"{name} is larger than {MAX_FILE_BYTES} bytes")
        if built.get(name) != sha256(path):
            fail(f"{name} is not the file build.json describes")

    source = description.get("source") or {}
    vendor_json = {
        "name": "unkernel",
        "version": description.get("version"),
        "license": LICENSE,
        "licenses": {
            "web.mjs, _chunks/*.mjs": "MIT (LICENSE-MIT): the SDK",
            "default.wasm, android.wasm": "GPL-2.0-only (LICENSE): Linux 7.3 with unkernel's patches and kwemu (GPL-2.0-or-later), BusyBox in the base initramfs (GPL-2.0); THIRD-PARTY.md",
            "virgl.mjs, virgl.wasm": "GPL-2.0-or-later as a whole (unkernel's glue), virglrenderer, Emscripten and musl parts MIT; THIRD-PARTY.md",
        },
        "sources": {
            "repository": source.get("repository"),
            "branch": source.get("branch"),
            "commit": source.get("commit"),
            "linux": description.get("linux"),
            "llvm": description.get("llvm"),
            "built_by": "tools/unkernel/build-unkernel.sh",
        },
        "variants": description.get("variants"),
        "toolchain": description.get("toolchain"),
        "files": {name: built[name] for name in sorted(names)},
    }

    staging = TARGET.with_name("unkernel.tmp")
    if staging.exists():
        shutil.rmtree(staging)
    staging.mkdir(parents=True)
    for name in names:
        (staging / name).parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(build / name, staging / name)
    (staging / VENDOR).write_text(json.dumps(vendor_json, indent=2) + "\n", encoding="utf-8")
    if TARGET.exists():
        shutil.rmtree(TARGET)
    staging.rename(TARGET)
    check()
    print(f"vendored unkernel {vendor_json['version']} ({source.get('commit')}) into {TARGET.relative_to(ROOT)}")


def check() -> None:
    if not TARGET.is_dir():
        fail(f"{TARGET.relative_to(ROOT)} does not exist: run tools/unkernel/build-unkernel.sh, then this script with its output")
    description = read_json(TARGET / VENDOR)
    if description.get("license") != LICENSE:
        fail(f"VENDOR.json does not say {LICENSE}")
    files = description.get("files")
    if not isinstance(files, dict):
        fail("VENDOR.json has no files")
    expected = set(ENGINE_FILES + NOTICE_FILES)
    extra = {name for name in files if name not in expected}
    if not expected.issubset(files) or any(not (name.startswith(CHUNKS) and name.endswith(".mjs")) for name in extra):
        fail("VENDOR.json lists other files than the engine files, the SDK's chunks and the notices")
    present = sorted(path.relative_to(TARGET).as_posix() for path in TARGET.rglob("*") if path.is_file())
    if present != sorted(list(files) + [VENDOR]):
        fail(f"wwwroot/unkernel holds {present}, not what VENDOR.json lists")
    for name, expected in files.items():
        if sha256(TARGET / name) != expected:
            fail(f"{name} differs from VENDOR.json")
    total = sum(path.stat().st_size for path in WWWROOT.rglob("*") if path.is_file())
    if total > MAX_FEATURE_BYTES:
        fail(f"the Feature's static files take {total} bytes, more than {MAX_FEATURE_BYTES}")
    print(f"unkernel vendored files OK; the Feature's static files take {total / 1048576:.1f} MiB of {MAX_FEATURE_BYTES // 1048576}")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("build", nargs="?", type=Path, help="the output directory of build-unkernel.sh")
    parser.add_argument("--check", action="store_true", help="check the vendored files only")
    arguments = parser.parse_args()
    if arguments.check:
        check()
    elif arguments.build is None:
        parser.error("give the build directory, or --check")
    else:
        vendor(arguments.build.resolve())


if __name__ == "__main__":
    main()
