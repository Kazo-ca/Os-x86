#!/bin/sh
# E18: downloads the x86 programs of the bench into a directory ($1, default ./bench) and checks
# each SHA-256 before extracting. Needs curl, dpkg-deb and GNU tar.
set -eu
out=${1:-bench}; dl=$out/download
mkdir -p "$dl"
get() { # FILE SHA256 URL
	[ -f "$dl/$1" ] || { curl -sSfL -o "$dl/$1.part" "$3" && mv "$dl/$1.part" "$dl/$1"; }
	echo "$2  $dl/$1" | sha256sum -c -
}
get qemu-user.deb c73711af02b97cd5e2667e735d9c06890c57165517110ca4e646c95a7083158d \
	https://deb.debian.org/debian/pool/main/q/qemu/qemu-user_10.0.13+ds-0+deb13u1_arm64.deb
get busybox-static-x86.apk 26d45cc895b3fa99ba7500d0860c3934a363e74e464eeb5fc623f08147c33cfd \
	https://mirrors.edge.kernel.org/alpine/v3.24/main/x86/busybox-static-1.37.0-r31.apk
get busybox-static-x86_64.apk b0d6cfc585d7fdd12df359cc5d38d5e45894e9e9e78c4059eb41577d022ec734 \
	https://mirrors.edge.kernel.org/alpine/v3.24/main/x86_64/busybox-static-1.37.0-r31.apk
x=$out/extract
mkdir -p "$x"
dpkg-deb -x "$dl/qemu-user.deb" "$x/deb"
cp "$x/deb/usr/bin/qemu-i386" "$x/deb/usr/bin/qemu-x86_64" "$out/"
for a in x86 x86_64; do mkdir -p "$x/$a"; tar -xzif "$dl/busybox-static-$a.apk" -C "$x/$a" 2>/dev/null || true; done
cp "$x/x86/bin/busybox.static" "$out/busybox-i386"
cp "$x/x86_64/bin/busybox.static" "$out/busybox-x86_64"
cp "$(dirname "$0")/bench.sh" "$out/"
ls -l "$out"
