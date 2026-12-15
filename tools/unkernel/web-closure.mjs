// Lists the files the browser entry of unkernel's SDK loads: web.mjs and every module it imports
// with a relative specifier, statically or dynamically, transitively (dist/_chunks/core.mjs, ...).
// Node's chunks (node:* imports) are never reached from web.mjs. One path per line, relative to DIST.
//
//   node tools/unkernel/web-closure.mjs DIST [ENTRY]
import { existsSync, readFileSync } from "node:fs";
import { dirname, join, normalize } from "node:path";

const [dist, entry = "web.mjs"] = process.argv.slice(2);
if (!dist) {
  console.error("usage: web-closure.mjs DIST [ENTRY]");
  process.exit(2);
}

// from "./x.mjs", import "./x.mjs", import("./x.mjs"): only relative module specifiers.
const SPECIFIER = /(?:\bfrom\s*|\bimport\s*\(?\s*)["'](\.{1,2}\/[^"']+\.mjs)["']/g;

const seen = new Set();
const pending = [entry];
while (pending.length > 0) {
  const file = pending.pop();
  if (seen.has(file)) {
    continue;
  }
  const path = join(dist, file);
  if (!existsSync(path)) {
    console.error(`web-closure: ${file} is imported but not in ${dist}`);
    process.exit(1);
  }
  seen.add(file);
  for (const match of readFileSync(path, "utf8").matchAll(SPECIFIER)) {
    const target = normalize(join(dirname(file), match[1]));
    if (target.startsWith("..")) {
      console.error(`web-closure: ${file} imports ${match[1]}, outside ${dist}`);
      process.exit(1);
    }
    pending.push(target);
  }
}
console.log([...seen].sort().join("\n"));
