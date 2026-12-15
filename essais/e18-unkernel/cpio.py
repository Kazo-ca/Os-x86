"""Writes a newc cpio (uncompressed) holding /bench and the given files, for appending to an initramfs."""
import sys, os
out, files = sys.argv[1], sys.argv[2:]
def entry(f, name, mode, data):
    name_b = name.encode() + b"\0"
    hdr = "070701" + "".join("%08X" % v for v in (0, mode, 0, 0, 1, 0, len(data), 0, 0, 0, 0, len(name_b), 0))
    f.write(hdr.encode() + name_b); f.write(b"\0" * ((4 - (110 + len(name_b)) % 4) % 4))
    f.write(data); f.write(b"\0" * ((4 - len(data) % 4) % 4))
with open(out, "wb") as f:
    entry(f, "bench", 0o40755, b"")
    for p in files:
        entry(f, "bench/" + os.path.basename(p), 0o100755, open(p, "rb").read())
    entry(f, "TRAILER!!!", 0, b"")
