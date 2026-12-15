#!/usr/bin/env bash
# Builds unkernel from source for Os-x86 (Kazo Droid work item 2, ADR 0001, ADR 0005; Benoit's
# answer Q1 = A): the wasmdroid fork of unkernel, pinned below, gives both kernel variants.
#
# Outputs, in OUT (default: build/unkernel under the repository root, gitignored):
#   web.mjs, _chunks/*.mjs   the MIT SDK: browser entry and the chunks it imports (pnpm build)
#   default.wasm   the bundle of the default kernel (UP kernel, SMP patch, base initramfs, data disk template)
#   android.wasm   the same with arch/wasm/configs/android.config (binder, SELinux, ...)
#   virgl.mjs, virgl.wasm   the guest GL renderer (virglrenderer built with emscripten)
#   LICENSE, LICENSE-MIT, THIRD-PARTY.md   the fork's notices
#   build.json     what was built: commits, toolchain versions, SHA-256 of every output
# tools/unkernel/vendor-unkernel.py then copies them into src/OsX86.Feature/wwwroot/unkernel.
#
# The steps are those of the fork's own release workflow (.github/workflows/release.yml at the
# pinned commit), for both variants; its tests are not run here (Os-x86's guest tests boot the
# result). Needs Linux, clang/lld/llvm 22, cmake, ninja, flex, bison, bc, m4, e2fsprogs, patch,
# meson, pkg-config, zstd, git, curl, Zig 0.16 and Node >= 24 with pnpm (the fork's setup.sh --check
# lists what is missing). Takes hours on a small machine: the patched wasm-ld alone is about an
# hour on 2 cores; the GitHub workflow unkernel-build.yml runs this script.
#
#   tools/unkernel/build-unkernel.sh [OUT]
#
# Environment: UNKERNEL_SRC=dir reuses a clone (it must be at the pinned commit, unchanged),
# UNKERNEL_WORK=dir where the clone goes (default build/unkernel-work), JOBS=n.
set -euo pipefail

# The fork of wasmdroid (Aditya1404Sal/unkernel, branch wasmdroid/v3): pithings/unkernel 0.3.0
# with the android kernel variant and its patches.
FORK_URL="https://github.com/Aditya1404Sal/unkernel.git"
FORK_BRANCH="wasmdroid/v3"
FORK_COMMIT="167b7b6"

root="$(cd "$(dirname "$0")/../.." && pwd)"
# Absolute paths: the build runs inside the clone.
out="$(realpath -m "${1:-$root/build/unkernel}")"
work="$(realpath -m "${UNKERNEL_WORK:-$root/build/unkernel-work}")"
src="$(realpath -m "${UNKERNEL_SRC:-$work/unkernel}")"

say() { printf '\n== %s (%s)\n' "$*" "$(date -u +%H:%M:%S)"; }

say "source: $FORK_URL $FORK_BRANCH @ $FORK_COMMIT"
if [ ! -d "$src/.git" ]; then
	# init + fetch rather than clone: a restored cache of vendor/toolchain may already be there.
	mkdir -p "$src"
	git -C "$src" init -q
	git -C "$src" remote add origin "$FORK_URL"
	git -C "$src" fetch -q origin "$FORK_BRANCH"
fi
git -C "$src" checkout -q --detach "$FORK_COMMIT"
commit="$(git -C "$src" rev-parse HEAD)"
case "$commit" in "$FORK_COMMIT"*) ;; *) echo "build-unkernel.sh: $src is at $commit, not $FORK_COMMIT" >&2; exit 1 ;; esac
if [ -n "$(git -C "$src" status --porcelain --untracked-files=no)" ]; then
	echo "build-unkernel.sh: $src has local changes" >&2
	exit 1
fi

cd "$src"
./setup.sh --check

say "patched wasm-ld"
kernel/build.sh toolchain

say "kwemu (UP and SMP)"
zig build -Dkwemu-jit=true -Dcpu=baseline
zig build -Dkwemu-jit=true -Dkwemu-atomics=true -Dcpu=baseline --prefix vendor/build/kwemu-smp
export KWEMU="$src/zig-out/lib/libkwemu.a" KWEMU_SMP="$src/vendor/build/kwemu-smp/lib/libkwemu.a"
export KW_RELEASE=1 # the base initramfs without the test programs

say "pinned downloads"
# The fork's fetch_verified (kernel/tools/env.sh) reuses a file already in vendor/downloads with
# the pinned SHA-256, so the inputs that fail there are fetched here first:
#  - Alpine's CDN keeps only the latest revision of a package, so the busybox-static the base
#    initramfs pins (guest/base/pins.sh) disappears from it; kernel.org's Alpine mirror keeps it;
#  - git.kernel.org answers 403 to bursts of snapshot requests (erofs-utils, guest/tools/pins.sh),
#    which curl --retry does not retry.
# seed FILE SHA256 URL... : the first URL that gives the pinned bytes, a few rounds apart.
seed() {
	local file="vendor/downloads/$1" sum="$2" round url
	shift 2
	mkdir -p vendor/downloads
	for round in 1 2 3 4; do
		for url in "$@"; do
			if [ -f "$file" ] && echo "$sum  $file" | sha256sum -c --status; then
				return 0
			fi
			curl -fsSL --retry 3 -o "$file.part" "$url" && mv "$file.part" "$file" || rm -f "$file.part"
		done
		sleep $((round * 15))
	done
	echo "build-unkernel.sh: no copy of $1 with SHA-256 $sum" >&2
	return 1
}
. guest/base/pins.sh
seed "$BUSYBOX_STATIC_APK" "$BUSYBOX_STATIC_SHA256" "$BUSYBOX_STATIC_URL" \
	"https://mirrors.edge.kernel.org/alpine/v$BUSYBOX_ALPINE/main/aarch64/$BUSYBOX_STATIC_APK"
. guest/tools/pins.sh
seed "erofs-utils-$EROFS_UTILS_VERSION.tar.gz" "$EROFS_UTILS_SHA256" "$EROFS_UTILS_URL"
seed "lz4-$LZ4_VERSION.tar.gz" "$LZ4_SHA256" "$LZ4_URL"
seed "zstd-$ZSTD_VERSION.tar.gz" "$ZSTD_SHA256" "$ZSTD_URL"

say "npm dependencies"
pnpm install --frozen-lockfile

say "default kernel"
for step in kernel smp datadisk base; do
	kernel/build.sh "$step"
done

say "android kernel"
# The fork's documented recipe (.agents/kernel/config.md, The android variant): same tree,
# android.config merged last, its own build root.
for step in kernel smp datadisk base; do
	KW_BUILD="$src/vendor/build-android" KW_EXTRA_CONFIG=android.config kernel/build.sh "$step"
done

say "GL renderer"
gl/wasm/build.sh

say "SDK"
UNKERNEL_VK=/nonexistent pnpm build

say "outputs in $out"
rm -rf "$out.tmp"
mkdir -p "$out.tmp"
# web.mjs and the chunks it imports (dist/_chunks/core.mjs, ...), not the Node ones.
node "$root/tools/unkernel/web-closure.mjs" dist >"$out.tmp.list"
while IFS= read -r file; do
	mkdir -p "$out.tmp/$(dirname "$file")"
	cp "dist/$file" "$out.tmp/$file"
done <"$out.tmp.list"
rm -f "$out.tmp.list"
cp vendor/build/bundle/unkernel.wasm "$out.tmp/default.wasm"
cp vendor/build-android/bundle/unkernel.wasm "$out.tmp/android.wasm"
cp vendor/build/gl-wasm/virgl.mjs vendor/build/gl-wasm/virgl.wasm "$out.tmp/"
cp LICENSE LICENSE-MIT THIRD-PARTY.md "$out.tmp/"
node "$root/tools/unkernel/describe-build.mjs" "$out.tmp" "$src" "$FORK_URL" "$FORK_BRANCH"
rm -rf "$out"
mv "$out.tmp" "$out"
say "done"
ls -l "$out"
cat "$out/build.json"
