#!/bin/sh
# E18: runs bench.sh in unkernel's Alpine aarch64 under Node (the unkernel CLI of the fork build,
# same V8 as Chrome), natively and through qemu-i386 and qemu-x86_64.
# Usage: run-unkernel.sh CLI.mjs KERNEL.wasm alpine.erofs BENCHDIR
set -eu
in='for i in 1 2 3 4 5 6 7 8 9 10; do [ -e /mnt/b/bench.sh ] && break; sleep 1; done; cd /mnt/b; TAG=uk-aarch64-native sh bench.sh busybox; TAG=uk-qemu-i386 sh bench.sh ./qemu-i386 ./busybox-i386; TAG=uk-qemu-x86_64 sh bench.sh ./qemu-x86_64 ./busybox-x86_64; poweroff'
node "$1" --kernel "$2" --distro "$3" --no-net --mem 1024 --mount "$(realpath "$4"):/mnt/b:ro" \
	--timeout 1800 --input "$in
" 2>&1 | tr -d '\r' | grep -a '^E18'
