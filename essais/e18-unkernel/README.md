# Essai E18 — banc x86 dans unkernel face à v86 (prototype jetable)

Mesure du chantier 2 de Kazo Droid ([plan Android](../../docs/fr/plan-android.md), A1) : un même
busybox statique i386 (Alpine 3.24, 1.37.0) dans v86 et, dans unkernel (Alpine aarch64), par
qemu-user (`qemu-i386`, `qemu-x86_64` de Debian 13, binaires aarch64 statiques), avec le busybox
aarch64 de l'image comme repère. Résultats : [`docs/essais/e18-unkernel.md`](../../docs/essais/e18-unkernel.md).
Code jetable, ne pas réutiliser tel quel.

## Relancer (Linux, Node 26, Python 3)

1. `sh fetch.sh bench` : télécharge et vérifie (SHA-256) qemu-user et les deux busybox statiques.
2. unkernel : `python3 -I images/alpine-aarch64/build-alpine-aarch64.py` (racine du dépôt), puis
   `sh run-unkernel.sh <unkernel>/dist/cli.mjs src/OsX86.Feature/wwwroot/unkernel/default.wasm images/build/alpine-aarch64/alpine.erofs bench`
   (`cli.mjs` vient d'une construction du fork, `tools/unkernel/build-unkernel.sh`).
3. v86 : `python3 -I images/alpine-test/build-alpine-test.py`, puis
   `python3 -I cpio.py bench.cpio bench/busybox-i386 bench/bench.sh && gzip -n bench.cpio`,
   `cat images/build/alpine-test/initramfs-osx86 bench.cpio.gz > initrd-bench` et
   `node run-v86.cjs src/OsX86.Feature/wwwroot/v86 images/build/alpine-test/vmlinuz-virt initrd-bench`.

Chaque ligne `E18 <moteur> <charge> <secondes>` vient de `/proc/uptime` de l'invité (10 ms).
