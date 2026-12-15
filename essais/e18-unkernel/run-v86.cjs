// E18: boots the Alpine test image of Os-x86 in v86 under Node and runs bench.sh with the same
// static i386 busybox, appended to the initramfs as /bench (see README.md).
// Usage: node run-v86.cjs V86DIR vmlinuz-virt initrd-bench
const fs = require("fs");
const path = require("path");
const [v86Dir, kernel, initrd] = process.argv.slice(2);
const { V86 } = require(path.resolve(v86Dir, "libv86.js"));
const buf = p => { const b = fs.readFileSync(p); return b.buffer.slice(b.byteOffset, b.byteOffset + b.length); };
const e = new V86({
  wasm_path: path.resolve(v86Dir, "v86.wasm"), memory_size: 512 * 1024 * 1024,
  bios: { buffer: buf(path.join(v86Dir, "seabios.bin")) }, vga_bios: { buffer: buf(path.join(v86Dir, "vgabios.bin")) },
  bzimage: { buffer: buf(kernel) }, initrd: { buffer: buf(initrd) },
  cmdline: "console=ttyS0 tsc=reliable mitigations=off quiet", autostart: true, disable_speaker: true,
});
const t0 = Date.now(); let out = "", sent = false;
e.add_listener("serial0-output-byte", b => {
  const c = String.fromCharCode(b); out += c;
  if (!sent && /[#$] $/.test(out)) {
    sent = true; console.log("E18 v86 prompt-ms " + (Date.now() - t0));
    e.serial0_send("cd /bench; AWK=\"./busybox-i386 awk\" TAG=v86-i386 sh bench.sh ./busybox-i386; echo E18-D''ONE\n");
  }
  if (/\nE18-DONE\r?\n$/.test(out)) {
    for (const line of out.replace(/\r/g, "").split("\n")) if (/^E18 v86-/.test(line)) console.log(line);
    e.stop(); process.exit(0);
  }
});
setTimeout(() => { console.log("timeout"); process.exit(1); }, 1500000);
