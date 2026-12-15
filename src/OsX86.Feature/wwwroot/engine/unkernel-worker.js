// Os-x86 unkernel worker: runs the vendored unkernel (Linux compiled to WebAssembly, aarch64
// programs through its JIT) in a module Web Worker (Kazo Droid work item 2, ADR 0001, ADR 0005).
// Started by unkernel-host.js; the C# side (UnkernelEngine) speaks the protocol below through it.
//
// The kernel runs inline in this worker (createKernel without its own worker): unkernel then takes
// disk objects, so the distribution image is read straight from the Os-x86 image store in the OPFS
// (osx86/images/<image>/<version>/image.bin, a range of it), never copied to unkernel's own
// storage. Its other processors are threads unkernel starts from here when the page is
// cross-origin isolated; elsewhere the guest gets one processor and the C# side is told why.
//
// Protocol: messages to the C# side are JSON strings; messages from it are JSON strings too
// (unkernel-host.js passes them through). "init" comes from the host module as an object.
//
//   host -> worker
//     {type:"start", options:{variant:"default"|"android", cpus, memoryMiB, distro:source, gpu, cmdlineAppend?, network}}
//         network: the guest gets a card whose connections leave as net-* messages (unkernel-net.js, ADR 0004)
//         source = {path, offset, size}: uncompressed bytes of an OPFS file (the image payload)
//     {type:"stop"} {type:"query-state"}
//     {type:"write", channel:"serial0", data:<base64>}            the kernel console (hvc0 in the guest)
//     {type:"pty-open", pty, program?, args:[...], cols, rows}   a program on a new pty (login shell when no program)
//     {type:"pty-write", pty, data:<base64>} {type:"pty-resize", pty, cols, rows}
//     {type:"pty-kill", pty}                                     SIGHUP to the program
//     {type:"pty-close", pty}                                    hang the session up
//     {type:"pause"} {type:"resume"}                             refused: unkernel cannot pause
//     {type:"net-..."}                                           answers of the relay, to unkernel-net.js
//   worker -> host
//     {type:"ready"}                                   the SDK is loaded, the worker accepts commands
//     {type:"state", state, reason?}                   stopped | starting | running | stopping
//     {type:"error", code, message, fatal}             fatal: the engine is stopped afterwards
//     {type:"console", channel:"serial0", data}        what the kernel console printed
//     {type:"pty-opened", pty}
//     {type:"pty-output", pty, data:<base64>}
//     {type:"net-..."}                                 the guest's lookups and connections (unkernel-net.js)
//     {type:"pty-exit", pty, exitCode|null, code?, message?}   code: the session failed (pty-failed)
//
// Error codes: invalid-state, opfs-unavailable, image-not-found, image-read-failed, image-corrupt,
// jspi-unavailable, unkernel-load-failed, unkernel-boot-failed, cpus-limited (not fatal),
// pty-failed, protocol, worker-error (set by the host).

import { relayBackend } from "./unkernel-net.js";

const STATES = { stopped: "stopped", starting: "starting", running: "running", stopping: "stopping" };
const MEMORY_MIB = { min: 64, max: 4096 };
const MAX_CPUS = 4;
const MAX_PTYS = 32;
const MAX_TERMINAL = 1000;
const MAX_WRITE_BASE64_LENGTH = 2 * 1024 * 1024;
const CONSOLE_FLUSH_MS = 4;
const SECTOR = 512;

let sdk = null; // the vendored SDK module (web.mjs)
let kernels = null; // variant -> URL of its kernel
let vm = null;
let state = STATES.stopped;
let generation = 0; // incremented by every start and stop, to drop stale callbacks
let consoleChunks = [];
let consoleTimer = null;
const ptys = new Map(); // id -> Pty of the SDK
let net = null; // the relay backend of the running guest, when it has a network

function send(message) {
  postMessage(JSON.stringify(message));
}

function setState(next, reason) {
  state = next;
  send({ type: "state", state: next, reason: reason || null });
}

function fail(code, message, fatal) {
  send({ type: "error", code, message: String(message), fatal: !!fatal });
}

class EngineError extends Error {
  constructor(code, message) {
    super(message);
    this.code = code;
  }
}

const errorCode = (error, fallback) => (error instanceof EngineError ? error.code : fallback);
const errorText = (error) => (error && error.message ? error.message : String(error));

// --- base64 ----------------------------------------------------------------------------------

function toBase64(bytes) {
  let binary = "";
  for (let index = 0; index < bytes.length; index += 0x8000) {
    binary += String.fromCharCode.apply(null, bytes.subarray(index, index + 0x8000));
  }
  return btoa(binary);
}

function fromBase64(text) {
  if (typeof text !== "string" || text.length > MAX_WRITE_BASE64_LENGTH) {
    throw new EngineError("protocol", "data must be base64 of at most 1.5 MiB");
  }
  const binary = atob(text);
  const bytes = new Uint8Array(binary.length);
  for (let index = 0; index < binary.length; index++) {
    bytes[index] = binary.charCodeAt(index);
  }
  return bytes;
}

// --- the kernel console ----------------------------------------------------------------------

function flushConsole() {
  if (consoleTimer !== null) {
    clearTimeout(consoleTimer);
    consoleTimer = null;
  }
  if (consoleChunks.length === 0) {
    return;
  }
  const total = consoleChunks.reduce((sum, chunk) => sum + chunk.length, 0);
  const bytes = new Uint8Array(total);
  let offset = 0;
  for (const chunk of consoleChunks) {
    bytes.set(chunk, offset);
    offset += chunk.length;
  }
  consoleChunks = [];
  send({ type: "console", channel: "serial0", data: toBase64(bytes) });
}

function onConsole(bytes) {
  consoleChunks.push(new Uint8Array(bytes)); // a copy: the SDK may reuse its buffer
  if (consoleTimer === null) {
    consoleTimer = setTimeout(flushConsole, CONSOLE_FLUSH_MS);
  }
}

// --- the distribution image: a read-only disk over the image store -------------------------

async function opfsFile(path) {
  if (typeof path !== "string" || path.length === 0 || path.startsWith("/") || path.split("/").some((part) => part === "" || part === "." || part === "..")) {
    throw new EngineError("protocol", `not an OPFS path: ${path}`);
  }
  let directory;
  try {
    directory = await navigator.storage.getDirectory();
  } catch (error) {
    throw new EngineError("opfs-unavailable", `the OPFS is not available: ${errorText(error)}`);
  }
  const parts = path.split("/");
  try {
    for (const part of parts.slice(0, -1)) {
      directory = await directory.getDirectoryHandle(part);
    }
    return await (await directory.getFileHandle(parts[parts.length - 1])).getFile();
  } catch (error) {
    throw new EngineError("image-not-found", `${path}: ${errorText(error)}`);
  }
}

/**
 * The distribution as an unkernel BlockDevice: the range [offset, offset + size) of an OPFS file,
 * read with File.slice (no SyncAccessHandle: the image store may hold one on the payload while it
 * verifies or downloads another version, and a read-only reader needs no lock).
 */
async function distroDisk(source) {
  if (!source || typeof source !== "object" || source.inline !== undefined || source.rawSize !== undefined) {
    throw new EngineError("protocol", "the distribution must be an uncompressed range of an OPFS file");
  }
  const file = await opfsFile(source.path);
  const offset = Number(source.offset || 0);
  const size = source.size === undefined || source.size === null ? file.size - offset : Number(source.size);
  if (!Number.isSafeInteger(offset) || !Number.isSafeInteger(size) || offset < 0 || size <= 0 || offset + size > file.size) {
    throw new EngineError("image-corrupt", `${source.path}: the range ${offset}+${size} is not inside the file (${file.size} bytes)`);
  }
  if (size % SECTOR !== 0) {
    throw new EngineError("image-corrupt", `${source.path}: the distribution is ${size} bytes, not a whole number of sectors`);
  }
  return {
    size,
    readOnly: true,
    flags: sdk.F_RO,
    async read(at, views) {
      let position = at;
      for (const view of views) {
        if (position < 0 || position + view.byteLength > size) {
          throw new EngineError("image-read-failed", `read outside the distribution at ${position}`);
        }
        const bytes = new Uint8Array(await file.slice(offset + position, offset + position + view.byteLength).arrayBuffer());
        view.set(bytes);
        position += view.byteLength;
      }
    },
    write() {
      throw new EngineError("image-read-failed", "the distribution is read only");
    },
  };
}

// --- lifecycle ---------------------------------------------------------------------------------

function checkStartOptions(options) {
  const variant = options.variant === undefined ? "default" : options.variant;
  if (!Object.prototype.hasOwnProperty.call(kernels, variant)) {
    throw new EngineError("unkernel-load-failed", `this Feature has no kernel ${variant}`);
  }
  const cpus = Number(options.cpus || 1);
  const memoryMiB = Number(options.memoryMiB);
  if (!Number.isInteger(cpus) || cpus < 1 || cpus > MAX_CPUS) {
    throw new EngineError("protocol", `cpus must be between 1 and ${MAX_CPUS}`);
  }
  if (!Number.isInteger(memoryMiB) || memoryMiB < MEMORY_MIB.min || memoryMiB > MEMORY_MIB.max) {
    throw new EngineError("protocol", `memoryMiB must be between ${MEMORY_MIB.min} and ${MEMORY_MIB.max}`);
  }
  const append = options.cmdlineAppend === undefined || options.cmdlineAppend === null ? null : String(options.cmdlineAppend);
  if (append !== null && /[\r\n]/.test(append)) {
    throw new EngineError("protocol", "cmdlineAppend must be one line");
  }
  return { variant, cpus, memoryMiB, append, gpu: !!options.gpu, network: !!options.network };
}

async function start(options) {
  if (state !== STATES.stopped) {
    fail("invalid-state", `cannot start: the engine is ${state}`, false);
    return;
  }
  if (!sdk) {
    fail("invalid-state", "cannot start: the worker is not initialised", false);
    return;
  }
  let checked;
  try {
    checked = checkStartOptions(options);
  } catch (error) {
    fail(errorCode(error, "protocol"), errorText(error), false);
    return;
  }
  const myGeneration = ++generation;
  let relay = null; // this start's network, closed if the start fails or is overtaken
  setState(STATES.starting);
  try {
    const support = await sdk.checkSupport();
    if (!support.jspi || !support.ok) {
      throw new EngineError("jspi-unavailable", support.problems && support.problems.length ? support.problems.join("; ") : "this browser has no JavaScript Promise Integration");
    }
    const distro = await distroDisk(options.distro);
    relay = checked.network ? relayBackend((message) => send(message)) : null;
    net = relay;
    const created = await sdk.createKernel({
      kernel: kernels[checked.variant],
      distro,
      memoryMiB: checked.memoryMiB,
      cpus: checked.cpus,
      cmdline: checked.append || undefined,
      net: relay ? relay.backend : undefined,
      log: () => {}, // the SDK's own diagnostics stay out of the guest console
    });
    if (myGeneration !== generation) {
      await created.stop({ reason: "stopped during start" }).catch(() => {});
      closeNet(relay);
      return;
    }
    vm = created;
    vm.onOutput((bytes) => {
      if (myGeneration === generation) {
        onConsole(bytes);
      }
    });
    vm.exited.then((result) => onExited(myGeneration, result), (error) => onExited(myGeneration, { reason: errorText(error) }));
    const limit = vm.stats().cpuLimit;
    if (limit) {
      fail("cpus-limited", `the guest got fewer processors than the ${limit.requested} asked for (${limit.reason})`, false);
    }
    if (checked.gpu) {
      fail("unkernel-boot-failed", "the guest GPU comes with the screen session (work item 5); the VM runs without it", false);
    }
    setState(STATES.running);
  } catch (error) {
    closeNet(relay);
    if (myGeneration !== generation) {
      return;
    }
    vm = null;
    const code = errorCode(error, error instanceof WebAssembly.CompileError || error instanceof WebAssembly.LinkError ? "unkernel-load-failed" : "unkernel-boot-failed");
    fail(code, errorText(error), true);
    setState(STATES.stopped, "start-failed");
  }
}

function onExited(myGeneration, result) {
  if (myGeneration !== generation) {
    return;
  }
  flushConsole();
  endAllPtys();
  closeNet(net);
  vm = null;
  generation++;
  setState(STATES.stopped, result && result.reason ? String(result.reason) : "guest-exited");
}

// Closes a guest's network: its open connections end, later ones fail with ENETDOWN.
function closeNet(relay) {
  if (!relay) {
    return;
  }
  if (net === relay) {
    net = null;
  }
  try {
    relay.backend.close();
  } catch {
    // already closed
  }
}

async function stop() {
  if (state === STATES.stopped) {
    setState(STATES.stopped, "already-stopped");
    return;
  }
  const running = vm;
  generation++;
  setState(STATES.stopping);
  endAllPtys();
  const relay = net;
  vm = null;
  if (running) {
    try {
      await running.stop({ reason: "stop" });
    } catch (error) {
      fail("worker-error", `the kernel did not stop cleanly: ${errorText(error)}`, false);
    }
  }
  closeNet(relay);
  flushConsole();
  setState(STATES.stopped, "stopped");
}

function writeConsole(channel, data) {
  if (channel !== "serial0") {
    throw new EngineError("protocol", `unkernel has no console ${channel}`);
  }
  if (state !== STATES.running || !vm) {
    throw new EngineError("invalid-state", `cannot write: the engine is ${state}`);
  }
  vm.write(fromBase64(data));
}

// --- terminal sessions -------------------------------------------------------------------------

function ptyId(message) {
  const id = Number(message.pty);
  if (!Number.isSafeInteger(id) || id <= 0) {
    throw new EngineError("protocol", "pty must be a positive integer");
  }
  return id;
}

function terminalSize(message) {
  const cols = Number(message.cols);
  const rows = Number(message.rows);
  if (!Number.isInteger(cols) || !Number.isInteger(rows) || cols < 1 || rows < 1 || cols > MAX_TERMINAL || rows > MAX_TERMINAL) {
    throw new EngineError("protocol", `cols and rows must be between 1 and ${MAX_TERMINAL}`);
  }
  return { cols, rows };
}

function exitCodeOf(end) {
  if (!end) {
    return null;
  }
  if (end.type === "exit") {
    return end.code;
  }
  if (end.type === "signal") {
    return 128 + end.signal;
  }
  return null; // closed by the host, or lost with the kernel
}

async function openPty(message) {
  const id = ptyId(message);
  if (state !== STATES.running || !vm) {
    send({ type: "pty-exit", pty: id, exitCode: null, code: "pty-failed", message: `cannot open a terminal: the engine is ${state}` });
    return;
  }
  if (ptys.has(id) || ptys.size >= MAX_PTYS) {
    send({ type: "pty-exit", pty: id, exitCode: null, code: "pty-failed", message: ptys.has(id) ? `terminal ${id} is already open` : `at most ${MAX_PTYS} terminals` });
    return;
  }
  const { cols, rows } = terminalSize(message);
  const program = message.program === undefined || message.program === null ? undefined : String(message.program);
  const args = Array.isArray(message.args) ? message.args.map(String) : [];
  const myGeneration = generation;
  let pty;
  try {
    pty = await vm.spawn(program, program === undefined ? undefined : args, { cols, rows });
  } catch (error) {
    send({ type: "pty-exit", pty: id, exitCode: null, code: "pty-failed", message: errorText(error) });
    return;
  }
  if (myGeneration !== generation) {
    pty.close().catch(() => {});
    send({ type: "pty-exit", pty: id, exitCode: null });
    return;
  }
  ptys.set(id, pty);
  send({ type: "pty-opened", pty: id });
  pump(id, pty);
}

async function pump(id, pty) {
  try {
    const reader = pty.output.getReader();
    for (;;) {
      const { value, done } = await reader.read();
      if (done) {
        break;
      }
      if (value && value.length > 0 && ptys.get(id) === pty) {
        send({ type: "pty-output", pty: id, data: toBase64(value) });
      }
    }
    const end = await pty.ended;
    if (ptys.get(id) === pty) {
      ptys.delete(id);
      send({ type: "pty-exit", pty: id, exitCode: exitCodeOf(end) });
    }
  } catch (error) {
    if (ptys.get(id) === pty) {
      ptys.delete(id);
      send({ type: "pty-exit", pty: id, exitCode: null, code: "pty-failed", message: errorText(error) });
    }
  }
}

function withPty(message, action) {
  const id = ptyId(message);
  const pty = ptys.get(id);
  if (pty) {
    action(pty, id);
  }
  // A session that already ended: its pty-exit is on its way, the command is moot.
}

function endAllPtys() {
  for (const [id, pty] of ptys) {
    ptys.delete(id);
    pty.close().catch(() => {});
    send({ type: "pty-exit", pty: id, exitCode: null });
  }
}

// --- messages ----------------------------------------------------------------------------------

async function init(config) {
  if (sdk) {
    fail("protocol", "the worker is already initialised", false);
    return;
  }
  const candidate = config && typeof config === "object" ? config : {};
  const resolved = {};
  try {
    const sameOrigin = (name, value) => {
      const url = new URL(String(value), self.location.href);
      if (url.origin !== self.location.origin) {
        throw new Error(`${name} must be served from this origin`);
      }
      return url;
    };
    const sdkUrl = sameOrigin("sdkUrl", candidate.sdkUrl);
    for (const [variant, value] of Object.entries(candidate.kernels || {})) {
      resolved[variant] = sameOrigin(`the kernel ${variant}`, value);
    }
    if (!resolved.default) {
      throw new Error("the default kernel is missing");
    }
    sdk = await import(sdkUrl.href);
  } catch (error) {
    fail("unkernel-load-failed", errorText(error), true);
    return;
  }
  kernels = resolved;
  send({ type: "ready" });
}

// The host module posts init right after creating the worker, and the C# side may post start
// before the SDK has loaded: every command waits for init to finish first (it does not throw).
let initialised = null;

onmessage = async (event) => {
  let message = event.data;
  const fromHostModule = typeof message !== "string";
  if (typeof message === "string") {
    try {
      message = JSON.parse(message);
    } catch (error) {
      fail("protocol", `not a JSON message: ${error}`, false);
      return;
    }
  }
  if (!message || typeof message.type !== "string") {
    fail("protocol", "message without a type", false);
    return;
  }
  if (message.type !== "init" && initialised) {
    await initialised;
  }
  try {
    switch (message.type) {
      case "init":
        if (!fromHostModule) {
          fail("protocol", "init is not a protocol command", false);
          break;
        }
        if (initialised) {
          fail("protocol", "the worker is already initialised", false);
          break;
        }
        initialised = init(message.unkernel);
        await initialised;
        break;
      case "start":
        await start(message.options || {});
        break;
      case "stop":
        await stop();
        break;
      case "pause":
      case "resume":
        fail("invalid-state", "unkernel cannot pause a guest", false);
        break;
      case "query-state":
        send({ type: "state", state, reason: "query" });
        break;
      case "write":
        writeConsole(String(message.channel), message.data);
        break;
      case "pty-open":
        await openPty(message);
        break;
      case "pty-write":
        withPty(message, (pty, id) => pty.write(fromBase64(message.data)).catch((error) => fail("pty-failed", `terminal ${id}: ${errorText(error)}`, false)));
        break;
      case "pty-resize":
        withPty(message, (pty) => {
          const { cols, rows } = terminalSize(message);
          pty.resize(cols, rows);
        });
        break;
      case "pty-kill":
        withPty(message, (pty) => pty.kill("SIGHUP"));
        break;
      case "pty-close":
        withPty(message, (pty, id) => {
          ptys.delete(id);
          pty.close().catch(() => {});
          send({ type: "pty-exit", pty: id, exitCode: null });
        });
        break;
      case "attach-canvas":
      case "detach-canvas":
        break; // the screen of an unkernel guest comes with work item 5
      default:
        if (message.type.startsWith("net-")) {
          // An answer for a guest that is gone (or never had a network) is dropped.
          if (net) {
            net.receive(message);
          }
          break;
        }
        fail("protocol", `unknown message type ${message.type}`, false);
    }
  } catch (error) {
    fail(errorCode(error, "worker-error"), errorText(error), false);
  }
};
