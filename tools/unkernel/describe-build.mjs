// Writes build.json next to the outputs of build-unkernel.sh: what was built from what, and the
// SHA-256 of every output (vendor-unkernel.py copies it into VENDOR.json).
//
//   node tools/unkernel/describe-build.mjs OUT SRC URL BRANCH
import { createHash } from "node:crypto";
import { execFileSync } from "node:child_process";
import { readdirSync, readFileSync, statSync, writeFileSync } from "node:fs";
import { join, sep } from "node:path";

const [out, src, url, branch] = process.argv.slice(2);
if (!out || !src || !url || !branch) {
  console.error("usage: describe-build.mjs OUT SRC URL BRANCH");
  process.exit(2);
}

const run = (file, args, cwd) => execFileSync(file, args, { cwd, encoding: "utf8" }).trim();
const sha256 = (path) => createHash("sha256").update(readFileSync(path)).digest("hex");
const buildScript = readFileSync(join(src, "kernel", "build.sh"), "utf8");
const pin = (name) => (buildScript.match(new RegExp(`^${name}=(\\S+)`, "m")) || [])[1] || null;
const pkg = JSON.parse(readFileSync(join(src, "package.json"), "utf8"));

// Every file under OUT, by its path relative to OUT with / separators (_chunks/core.mjs).
const files = {};
for (const name of readdirSync(out, { recursive: true }).map(String).sort()) {
  if (statSync(join(out, name)).isFile()) {
    files[name.split(sep).join("/")] = sha256(join(out, name));
  }
}

const description = {
  name: "unkernel",
  version: pkg.version,
  license: pkg.license,
  source: { repository: url, branch, commit: run("git", ["rev-parse", "HEAD"], src) },
  linux: { base: pin("LINUX_BASE"), patches: "kernel/patches/linux" },
  llvm: { commit: pin("LLVM_COMMIT"), patches: "kernel/patches/llvm" },
  variants: { default: "kw_defconfig", android: "kw_defconfig + arch/wasm/configs/android.config" },
  toolchain: {
    clang: run("clang", ["--version"]).split("\n")[0],
    zig: run("zig", ["version"]),
    node: process.version,
  },
  files,
};
writeFileSync(join(out, "build.json"), JSON.stringify(description, null, 2) + "\n");
