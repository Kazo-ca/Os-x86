#!/usr/bin/env python3
"""Makes an image pack a user brings to Os-x86 (ADR 0003): a .x86pack.

A .x86pack is a zip without compression ("stored", zip64 when needed) holding the directory of a
pack as pack-image.py writes it: manifest.json first, then the chunks chunk-00000.bin,
chunk-00001.bin, ... in order, then the other files of the directory (licences, sources, notes),
which the import ignores. Every chunk is checked against its SHA-256 in the manifest before the
pack is written, so a pack this tool makes always imports. Os-x86 reads it in the browser,
validates the manifest before writing anything, and checks every chunk again while it copies.

    python -I images/tools/make-x86pack.py <pack directory> <output.x86pack>
"""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
import zipfile
from pathlib import Path

MANIFEST = "manifest.json"


def chunk_name(index: int) -> str:
    return f"chunk-{index:05d}.bin"


def check(pack: Path) -> dict:
    """Reads the manifest and checks every chunk it lists; raises ValueError on the first problem."""
    manifest_path = pack / MANIFEST
    if not manifest_path.is_file():
        raise ValueError(f"{pack}: no {MANIFEST}")
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    if manifest.get("format") != 1:
        raise ValueError(f"{MANIFEST}: format {manifest.get('format')!r}; Os-x86 reads format 1")
    engine = manifest.get("engine")
    if not isinstance(engine, dict) or (("v86" in engine) == ("unkernel" in engine)):
        raise ValueError(f"{MANIFEST}: 'engine' must name 'v86' or 'unkernel' (one of them)")
    size, chunk_size, chunks = manifest["size"], manifest["chunkSize"], manifest["chunks"]
    if len(chunks) != -(-size // chunk_size):
        raise ValueError(f"{MANIFEST}: {len(chunks)} chunks for {size} bytes in chunks of {chunk_size}")
    for index, chunk in enumerate(chunks):
        path = pack / chunk_name(index)
        expected_length = min(chunk_size, size - index * chunk_size)
        if not path.is_file() or path.stat().st_size != expected_length:
            raise ValueError(f"{path.name}: missing or not {expected_length} bytes")
        digest = hashlib.sha256()
        with path.open("rb") as stream:
            for block in iter(lambda: stream.read(1 << 20), b""):
                digest.update(block)
        if digest.hexdigest() != chunk["sha256"]:
            raise ValueError(f"{path.name}: SHA-256 {digest.hexdigest()}, the manifest gives {chunk['sha256']}")
    return manifest


def write(pack: Path, manifest: dict, output: Path) -> None:
    chunks = [chunk_name(index) for index in range(len(manifest["chunks"]))]
    listed = {MANIFEST, *chunks}
    others = sorted(path for path in pack.rglob("*") if path.is_file() and path.relative_to(pack).as_posix() not in listed)
    temporary = output.with_name(output.name + ".part")
    with zipfile.ZipFile(temporary, "w", compression=zipfile.ZIP_STORED, allowZip64=True) as archive:
        for name in [MANIFEST, *chunks]:
            archive.write(pack / name, name)
        for path in others:
            archive.write(path, path.relative_to(pack).as_posix())
    temporary.replace(output)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("pack", type=Path, help="the pack directory (manifest.json and the chunks)")
    parser.add_argument("output", type=Path, help="the .x86pack to write")
    args = parser.parse_args()
    if args.output.suffix != ".x86pack":
        print("the output must end with .x86pack", file=sys.stderr)
        return 2
    try:
        manifest = check(args.pack)
    except (ValueError, KeyError, json.JSONDecodeError) as error:
        print(f"refused: {error}", file=sys.stderr)
        return 1
    write(args.pack, manifest, args.output)
    print(f"{args.output}: {manifest['image']} {manifest['version']}, {manifest['size']} bytes in {len(manifest['chunks'])} chunks")
    return 0


if __name__ == "__main__":
    sys.exit(main())
