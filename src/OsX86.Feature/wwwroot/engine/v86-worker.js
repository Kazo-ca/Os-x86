// Os-x86 engine worker: hosts v86 in a Web Worker (milestone 0, work items 2, 6a and 11; plan section
// 1.1, decision D3, trials E1/E5/E14). Started by v86-host.js; the C# side (V86Engine) speaks the
// protocol below through it. v86 (../v86/libv86.js, vendored with its patches) is loaded with
// importScripts after the "init" message, with zstd-seekable.js, disk.js, vga-text.js and
// vga-display.js next to this file (vga-text.js: the only reader of v86's internal VGA fields,
// decision 218 A; vga-display.js draws the guest screen on the attached canvas, ADR 0002).
// Everything the guest boots comes from the image payload in the OPFS (the only storage fast
// enough for a VM, trial E2), read with a SyncAccessHandle, which only exists in a worker: the
// kernel and the initramfs are decompressed whole, the disks are read by frames on demand
// (disk.js) and written through a copy-on-write layer; the published image is never modified.
//
// Protocol: every message to the C# side is a JSON string; messages from it are JSON strings too
// (v86-host.js passes them through). The "init" and "attach-canvas" messages come from the host
// module itself as objects.
//
//   host -> worker
//     {type:"start", options:{kind:"linux"|"dos", kernel?:source, initrd?:source,
//                             disks?:{hda:{source, layer:{mode:"discard"}|{mode:"persistent", path, metadata}}, hdb?:...},
//                             cmdline, memoryMiB, vgaMemoryMiB, virtioConsole, cacheMiB, keyboard?, network?}}
//         source = {path, offset, size} (raw bytes) or {path, offset, size, rawSize, blockSize} (seekable zstd)
//                  or {inline:<base64>} (a small disk made by the C# side, e.g. the program disk of a DOS run)
//         keyboard: true lets "keys" reach the guest's PS/2 keyboard (the DOS way, 215 A); otherwise refused
//         network: true gives the guest a virtio-net card whose frames travel in "net" messages (work
//                  item 12, 161 A). Never a relay_url: v86 then has no network adapter of its own, so
//                  the guest reaches nothing but the private switch of the host (trial E6).
//     {type:"stop"} {type:"pause"} {type:"resume"} {type:"query-state"}
//     {type:"write", channel:"serial0"|"virtio0".."virtio3", data:<base64>}
//     {type:"read-screen"}                             the VGA text screen (trial E14)
//     {type:"keys", codes:[0..255,...]}                PS/2 scancodes (set 1) for the keyboard, when the start allowed it
//                                                      or a screen turned its input on
//     {type:"screen-input", enabled}                   the screen session (ADR 0002) turns the window's input on or off
//     {type:"pointer", action:"down"|"move"|"up"|"cancel"|"wheel", kind, id, x, y, buttons, wheelX, wheelY}
//                                                      one pointer event of the screen, in guest pixels; becomes PS/2
//                                                      movements and clicks, and VMware absolute positions
//     {type:"query-disks"}                             the disk and cache counters
//     {type:"disk-benchmark", disk, sequentialMiB, randomReads}   reads outside the guest, for the measures
//     {type:"net", frames:[<base64>,...]}              Ethernet frames for the guest's card, in order
//   worker -> host
//     {type:"ready"}                                   v86 loaded, the worker accepts commands
//     {type:"state", state, reason?}                   stopped | starting | running | paused | stopping
//     {type:"error", code, message, fatal}             fatal: the engine is stopped afterwards
//     {type:"console", channel, data:<base64>}         bytes the guest wrote on that port
//     {type:"screen-size", cols, rows, bpp}            VGA mode change (bpp 0 = text mode)
//     {type:"screen", cols, rows, lines:[...], attributes:<base64>, cursor:{row, col, visible}|null,
//      blink, graphical, source:"vga"|"events"}        answer to read-screen (vga-text.js)
//     {type:"disks", disks:{hda:{...}}, cache:{...}, decoder:{...}}   answer to query-disks
//     {type:"benchmark", disk, sequential:{...}, random:{...}}        answer to disk-benchmark
//     {type:"event", name}                             v86 events (emulator-ready, emulator-started, ...)
//     {type:"net", frames:[<base64>,...]}              Ethernet frames the guest's card sent, in order
//
// Error codes: invalid-state, opfs-unavailable, image-not-found, image-read-failed, image-corrupt,
// disk-io-failed, quota-exceeded, layer-locked, layer-mismatch, format-unsupported,
// engine-version-mismatch, v86-load-failed, v86-init-failed, download-error, protocol,
// worker-error (set by the host).
"use strict";

const STATES = { stopped: "stopped", starting: "starting", running: "running", paused: "paused", stopping: "stopping" };
const VIRTIO_PORTS = 4;
const VIRTIO_CHUNK = 1024;
const SERIAL_FLUSH_MS = 4;
const MAX_WRITE_BASE64_LENGTH = 2 * 1024 * 1024; // one write command carries at most ~1.5 MiB
const MEMORY_MIB = { min: 16, max: 4096, default: 128 };
const VGA_MIB = { min: 1, max: 64, default: 2 };
const CACHE_MIB = { min: 2, max: 512, default: 32 };
const DISK_NAMES = ["hda", "hdb"];
const BOOT_KINDS = ["linux", "dos"];
const MAX_TEXT_COLUMNS = 256;
const MAX_TEXT_ROWS = 128;
const MAX_SCANCODES = 256; // one "keys" message
const BENCHMARK_MAX_MIB = 1024;
const BENCHMARK_MAX_READS = 100000;
const NET_MAX_FRAME = 1514; // 1500 bytes of payload and the Ethernet header (no tag, no jumbo frame)
const NET_MAX_BATCH = 64; // frames in one "net" message
const POINTER_MAX = 8192; // the largest guest position of a pointer event
const WHEEL_MAX_STEPS = 7; // what one PS/2 wheel packet can carry

let urls = null;
let emulator = null;
let state = STATES.stopped;
let generation = 0; // incremented by every start and stop, to drop stale v86 events
let pausing = false; // a pause is in progress: the next emulator-stopped is not a crash
let display = null; // the OsX86VgaDisplay.Display drawing on the attached canvas (created by init)
let screenInput = false; // a screen session turned the window's input on (ADR 0002)
let pointer = { x: 0, y: 0, buttons: 0, known: false }; // the last pointer position and buttons sent to the guest
let lastScreenSize = null;
let serialBuffer = [];
let serialFlushTimer = null;
let decoderPromise = null; // the zstd decoder (disk.js), created once from v86.wasm
let frameCache = null; // the frame cache of the running guest
let disks = new Map(); // name -> V86Disk of the running guest
let textScreen = { cols: 80, rows: 25, cells: new Uint16Array(80 * 25) };
let keyboardEnabled = false; // set by the start options: only the DOS way sends keys (215 A)
let networkEnabled = false; // set by the start options: the guest has the virtio-net card (work item 12)
let netBatch = []; // frames of the guest's card waiting for the end of the current task
let netFlushScheduled = false;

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

const errorCode = (error, fallback) => (error && typeof error.code === "string" ? error.code : fallback);

// --- base64 (binary payloads inside JSON) ---------------------------------------------------

function toBase64(bytes) {
  let binary = "";
  for (let index = 0; index < bytes.length; index += 0x8000) {
    binary += String.fromCharCode.apply(null, bytes.subarray(index, index + 0x8000));
  }
  return btoa(binary);
}

function fromBase64(text) {
  const binary = atob(text);
  const bytes = new Uint8Array(binary.length);
  for (let index = 0; index < binary.length; index++) {
    bytes[index] = binary.charCodeAt(index);
  }
  return bytes;
}

// --- console ports ---------------------------------------------------------------------------

function flushSerial() {
  serialFlushTimer = null;
  if (serialBuffer.length === 0) {
    return;
  }
  const bytes = Uint8Array.from(serialBuffer);
  serialBuffer = [];
  send({ type: "console", channel: "serial0", data: toBase64(bytes) });
}

function onSerialByte(byte) {
  serialBuffer.push(byte);
  if (serialBuffer.length >= 4096) {
    flushSerial();
  } else if (serialFlushTimer === null) {
    serialFlushTimer = setTimeout(flushSerial, SERIAL_FLUSH_MS);
  }
}

function writeToGuest(channel, data) {
  if (!emulator || (state !== STATES.running && state !== STATES.paused && state !== STATES.starting)) {
    fail("invalid-state", `cannot write to ${channel}: the engine is ${state}`, false);
    return;
  }
  const match = /^virtio([0-3])$/.exec(channel);
  if (channel !== "serial0" && !match) {
    fail("protocol", `unknown console channel ${channel}`, false);
    return;
  }
  if (data.length > MAX_WRITE_BASE64_LENGTH) {
    fail("protocol", `a write of ${data.length} base64 characters is more than the engine accepts in one message`, false);
    return;
  }
  let bytes;
  try {
    bytes = fromBase64(data);
  } catch (error) {
    fail("protocol", `the write data is not base64: ${error}`, false);
    return;
  }
  if (channel === "serial0") {
    emulator.serial_send_bytes(0, bytes);
    return;
  }
  const event = `virtio-console${match[1]}-input-bytes`;
  for (let index = 0; index < bytes.length; index += VIRTIO_CHUNK) {
    emulator.bus.send(event, bytes.subarray(index, Math.min(index + VIRTIO_CHUNK, bytes.length)));
  }
}

// --- network card (work item 12) ----------------------------------------------------------------

function flushNet() {
  netFlushScheduled = false;
  if (netBatch.length === 0) {
    return;
  }
  const frames = netBatch;
  netBatch = [];
  send({ type: "net", frames });
}

/** A frame of the guest's card: kept for the end of the current task, so a burst is one message. */
function onNetFrame(frame) {
  if (!(frame instanceof Uint8Array) || frame.length === 0 || frame.length > NET_MAX_FRAME) {
    return; // nothing the private network carries
  }
  netBatch.push(toBase64(frame)); // copied now: v86 may reuse its buffer
  if (netBatch.length >= NET_MAX_BATCH) {
    flushNet();
  } else if (!netFlushScheduled) {
    netFlushScheduled = true;
    queueMicrotask(flushNet);
  }
}

/** Frames of the host for the guest's card. */
function receiveFrames(frames) {
  if (!networkEnabled) {
    fail("invalid-state", "this guest has no network card (the start options did not ask for one)", false);
    return;
  }
  if (!emulator || (state !== STATES.running && state !== STATES.paused)) {
    return; // a frame for a guest that stopped is dropped, like a cable pulled out
  }
  if (!Array.isArray(frames) || frames.length > NET_MAX_BATCH * 4) {
    fail("protocol", "net takes an array of base64 frames", false);
    return;
  }
  for (const text of frames) {
    let bytes;
    try {
      bytes = fromBase64(String(text));
    } catch (error) {
      fail("protocol", `a network frame is not base64: ${error}`, false);
      return;
    }
    if (bytes.length > 0 && bytes.length <= NET_MAX_FRAME) {
      emulator.bus.send("net0-receive", bytes);
    }
  }
}

// --- display bridge ----------------------------------------------------------------------------

function applyScreenSize(size) {
  lastScreenSize = size;
  send({ type: "screen-size", cols: size[0], rows: size[1], bpp: size[2] });
  if (size[2] === 0) {
    resizeTextScreen(size[0], size[1]);
  }
  if (display) {
    display.setSize(size); // text: 9x16 cells; graphical: the mode's own size (vga-display.js)
  }
}

/** The VGA text screen, kept from v86's screen-put-char events (the way trial E14 read DOS). */
function resizeTextScreen(cols, rows) {
  const width = Math.min(MAX_TEXT_COLUMNS, Math.max(1, cols | 0));
  const height = Math.min(MAX_TEXT_ROWS, Math.max(1, rows | 0));
  if (textScreen.cols !== width || textScreen.rows !== height) {
    textScreen = { cols: width, rows: height, cells: new Uint16Array(width * height) };
  }
}

function putChar(event) {
  const row = event[0];
  const col = event[1];
  if (row >= 0 && row < textScreen.rows && col >= 0 && col < textScreen.cols) {
    textScreen.cells[row * textScreen.cols + col] = event[2] & 0xff;
  }
}

function readScreen() {
  return Object.assign({ type: "screen" }, self.OsX86VgaText.read(emulator, textScreen));
}

/** Sends PS/2 scancodes to the guest keyboard (set 1, as v86's keyboard_send_scancodes takes them). */
function sendKeys(codes) {
  if (!keyboardEnabled && !screenInput) {
    fail("invalid-state", "the keyboard of this guest is not enabled (only the DOS way and an open screen send keys)", false);
    return;
  }
  if (!emulator || state !== STATES.running) {
    fail("invalid-state", `cannot send keys: the engine is ${state}`, false);
    return;
  }
  if (!Array.isArray(codes) || codes.length === 0 || codes.length > MAX_SCANCODES || !codes.every((code) => Number.isInteger(code) && code >= 0 && code <= 255)) {
    fail("protocol", `keys takes 1 to ${MAX_SCANCODES} scancodes from 0 to 255`, false);
    return;
  }
  emulator.keyboard_send_scancodes(codes);
}

/** Turns the input of a screen session on or off; off releases the buttons the guest thinks are held. */
function setScreenInput(enabled) {
  screenInput = enabled === true;
  if (!screenInput && emulator && pointer.buttons !== 0) {
    emulator.bus.send("mouse-click", [false, false, false]);
  }
  pointer = { x: 0, y: 0, buttons: 0, known: false };
}

function finite(value, max) {
  const number = Number(value);
  return Number.isFinite(number) ? Math.max(-max, Math.min(max, number)) : 0;
}

/**
 * One pointer event of the screen (ADR 0002). v86's PS/2 mouse is relative: a position becomes the
 * movement since the last one (y grows upwards in PS/2). The same position also goes out as an
 * absolute one, which a guest with the VMware pointer driver follows exactly. A touch or a pen is
 * the main button. Dropped while no screen turned the input on, or while the guest is not running.
 */
function sendPointer(message) {
  if (!screenInput || !emulator || state !== STATES.running) {
    return;
  }
  const bus = emulator.bus;
  const action = String(message.action || "");
  if (action === "wheel") {
    const steps = finite(message.wheelY, 100);
    if (steps !== 0) {
      const count = Math.min(WHEEL_MAX_STEPS, Math.max(1, Math.round(Math.abs(steps))));
      bus.send("mouse-wheel", [steps > 0 ? -count : count, 0]); // v86: positive = up the page
    }
    return;
  }
  if (!["down", "move", "up", "cancel"].includes(action)) {
    fail("protocol", `unknown pointer action ${action}`, false);
    return;
  }
  const x = Math.max(0, finite(message.x, POINTER_MAX));
  const y = Math.max(0, finite(message.y, POINTER_MAX));
  if (pointer.known && (x !== pointer.x || y !== pointer.y)) {
    bus.send("mouse-delta", [x - pointer.x, -(y - pointer.y)]);
  }
  const pixels = display ? display.pixels() : null;
  if (pixels) {
    bus.send("mouse-absolute", [Math.min(x, pixels[0]), Math.min(y, pixels[1]), pixels[0], pixels[1]]);
  }
  pointer.x = x;
  pointer.y = y;
  pointer.known = true;
  const buttons = action === "cancel" ? 0 : Number(message.buttons) & 7;
  if (buttons !== pointer.buttons) {
    pointer.buttons = buttons;
    bus.send("mouse-click", [(buttons & 1) !== 0, (buttons & 4) !== 0, (buttons & 2) !== 0]); // left, middle, right
  }
}

// --- image sources and disks -------------------------------------------------------------------

function clamp(value, range) {
  const number = Number(value);
  if (!Number.isFinite(number) || number <= 0) {
    return range.default;
  }
  return Math.min(range.max, Math.max(range.min, Math.floor(number)));
}

function decoder() {
  if (!decoderPromise) {
    decoderPromise = self.OsX86Disk.ZstdDecoder.create(urls.wasmUrl).catch((error) => {
      decoderPromise = null; // the next start tries again
      throw error;
    });
  }
  return decoderPromise;
}

function checkStartOptions(options) {
  // The form of work item 2 (whole files by path) is a source without offset and size.
  if (!options.kernel && typeof options.kernelPath === "string") {
    options.kernel = { path: options.kernelPath };
  }
  if (!options.initrd && typeof options.initrdPath === "string") {
    options.initrd = { path: options.initrdPath };
  }
  const kind = options.kind === undefined ? "linux" : options.kind;
  if (!BOOT_KINDS.includes(kind)) {
    throw new EngineError("protocol", `unknown boot kind ${kind}`);
  }
  if (kind === "linux" && (!options.kernel || !options.initrd)) {
    throw new EngineError("protocol", "a linux boot needs a kernel and an initrd");
  }
  const diskOptions = options.disks && typeof options.disks === "object" ? options.disks : {};
  for (const name of Object.keys(diskOptions)) {
    if (!DISK_NAMES.includes(name)) {
      throw new EngineError("protocol", `unknown disk ${name} (${DISK_NAMES.join(", ")})`);
    }
    const disk = diskOptions[name];
    self.OsX86Disk.checkSource(disk && disk.source, name);
    const layer = disk.layer || {};
    if (layer.mode === "persistent") {
      if (typeof layer.path !== "string" || typeof layer.metadata !== "string") {
        throw new EngineError("protocol", `${name}: a persistent layer needs a path and its metadata`);
      }
    } else if (layer.mode !== undefined && layer.mode !== "discard") {
      throw new EngineError("protocol", `${name}: unknown layer mode ${layer.mode}`);
    }
  }
  if (kind === "dos" && Object.keys(diskOptions).length === 0) {
    throw new EngineError("protocol", "a dos boot needs a disk");
  }
  return { kind, diskOptions };
}

/** Opens what the start options name: the kernel and initrd whole, the disks on their layers. */
async function openImage(options, kind, diskOptions) {
  const sources = [options.kernel, options.initrd, ...Object.values(diskOptions).map((disk) => disk.source)];
  const needsDecoder = sources.some((source) => source && source.rawSize !== undefined && source.rawSize !== null);
  const zstd = needsDecoder ? await decoder() : null;
  const cache = new self.OsX86Disk.FrameCache(clamp(options.cacheMiB, CACHE_MIB) * 1024 * 1024);
  const files = new Map();
  const opened = new Map();
  try {
    let kernel = null;
    let initrd = null;
    if (kind === "linux") {
      kernel = (await self.OsX86Disk.openEntry(options.kernel, "kernel", files, zstd, cache)).readAll();
      initrd = (await self.OsX86Disk.openEntry(options.initrd, "initrd", files, zstd, cache)).readAll();
    }
    for (const name of Object.keys(diskOptions)) {
      const disk = diskOptions[name];
      const base = await self.OsX86Disk.openEntry(disk.source, name, files, zstd, cache);
      const layer = disk.layer && disk.layer.mode === "persistent"
        ? await self.OsX86Disk.WriteLayer.open(disk.layer.path, base.rawSize, disk.layer.metadata)
        : new self.OsX86Disk.MemoryWriteLayer(base.rawSize);
      opened.set(name, new self.OsX86Disk.V86Disk(name, base, layer));
    }
    return { kernel, initrd, disks: opened, cache, files };
  } catch (error) {
    for (const disk of opened.values()) {
      disk.close();
    }
    for (const file of files.values()) {
      file.close();
    }
    throw error;
  }
}

function closeDisks(reason) {
  const open = disks;
  disks = new Map();
  const files = new Set();
  for (const disk of open.values()) {
    if (disk.base.file) {
      files.add(disk.base.file); // an inline disk has no payload file
    }
    try {
      disk.close(); // flushes the layer (177 A) and releases its lock
    } catch (error) {
      fail(errorCode(error, "disk-io-failed"), `${disk.name}: ${error && error.message ? error.message : error} (${reason})`, false);
    }
  }
  for (const file of files) {
    file.close();
  }
  if (frameCache) {
    frameCache.clear();
  }
}

function flushDisks() {
  for (const disk of disks.values()) {
    try {
      disk.flush();
    } catch (error) {
      fail(errorCode(error, "disk-io-failed"), `${disk.name}: ${error && error.message ? error.message : error}`, false);
    }
  }
}

async function diskStats() {
  const result = { type: "disks", disks: {}, cache: frameCache ? frameCache.stats() : null, decoder: null };
  for (const [name, disk] of disks) {
    result.disks[name] = disk.stats();
  }
  if (decoderPromise) {
    try {
      result.decoder = (await decoderPromise).stats();
    } catch (error) {
      result.decoder = null;
    }
  }
  return result;
}

/** Reads a disk outside the guest, for the measures of the work item (sequential then random 4 KiB). */
function benchmark(message) {
  const disk = disks.get(String(message.disk || "hda"));
  if (!disk) {
    throw new EngineError("invalid-state", `no disk ${message.disk || "hda"} is open`);
  }
  const sequentialBytes = Math.min(disk.byteLength, clamp(message.sequentialMiB, { min: 1, max: BENCHMARK_MAX_MIB, default: 64 }) * 1024 * 1024);
  const randomReads = clamp(message.randomReads, { min: 1, max: BENCHMARK_MAX_READS, default: 2000 });
  const chunk = 1024 * 1024;
  let started = performance.now();
  for (let offset = 0; offset < sequentialBytes; offset += chunk) {
    disk.read(offset, Math.min(chunk, sequentialBytes - offset));
  }
  const sequentialMs = performance.now() - started;
  const blocks = Math.floor(disk.byteLength / 4096);
  let seed = 0x2545f491;
  started = performance.now();
  for (let index = 0; index < randomReads; index++) {
    seed = (Math.imul(seed, 1103515245) + 12345) >>> 0;
    disk.read((seed % blocks) * 4096, 4096);
  }
  const randomMs = performance.now() - started;
  return {
    type: "benchmark",
    disk: disk.name,
    sequential: { bytes: sequentialBytes, ms: Math.round(sequentialMs), mbPerSecond: Math.round((sequentialBytes / 1e6 / (sequentialMs / 1000)) * 10) / 10 },
    random: { reads: randomReads, ms: Math.round(randomMs), readsPerSecond: Math.round(randomReads / (randomMs / 1000)) },
  };
}

// --- lifecycle -----------------------------------------------------------------------------------

function buildConfig(options, kind, image) {
  const memoryMiB = clamp(options.memoryMiB, MEMORY_MIB);
  const vgaMiB = clamp(options.vgaMemoryMiB, VGA_MIB);
  const config = {
    wasm_path: urls.wasmUrl,
    bios: { url: urls.biosUrl },
    vga_bios: { url: urls.vgaBiosUrl },
    memory_size: memoryMiB * 1024 * 1024,
    vga_memory_size: vgaMiB * 1024 * 1024,
    autostart: true,
    disable_keyboard: true,
    disable_mouse: true,
    disable_speaker: true,
  };
  if (kind === "linux") {
    config.bzimage = { buffer: image.kernel };
    config.initrd = { buffer: image.initrd };
    config.cmdline = options.cmdline || "console=ttyS0";
  }
  for (const [name, disk] of image.disks) {
    config[name] = disk;
  }
  if (options.virtioConsole !== false) {
    config.virtio_console = true;
  }
  if (options.network === true) {
    // No relay_url, on purpose: v86 creates no adapter (fetch, inbrowser, wisp, WebSocket) and the
    // frames go only through the bus, to the host (trial E6, decision 174 A).
    config.net_device = { type: "virtio" };
  }
  return config;
}

function attachListeners(instance, myGeneration) {
  const live = () => emulator === instance && myGeneration === generation;
  for (const name of ["emulator-ready", "emulator-loaded"]) {
    instance.add_listener(name, () => live() && send({ type: "event", name }));
  }
  instance.add_listener("emulator-started", () => {
    if (!live()) {
      return;
    }
    send({ type: "event", name: "emulator-started" });
    if (state === STATES.starting || state === STATES.paused) {
      setState(STATES.running);
    }
  });
  instance.add_listener("emulator-stopped", () => {
    if (!live()) {
      return;
    }
    send({ type: "event", name: "emulator-stopped" });
    if (state === STATES.running && !pausing) {
      // v86 stopped on its own (guest halt, internal error): the engine is no longer running.
      destroyEmulator("emulator-stopped");
    }
  });
  instance.add_listener("download-error", (detail) => {
    if (!live()) {
      return;
    }
    fail("download-error", `v86 could not load a file: ${detail && detail.file_name ? detail.file_name : JSON.stringify(detail)}`, true);
    destroyEmulator("download-error");
  });
  instance.add_listener("serial0-output-byte", (byte) => live() && onSerialByte(byte));
  for (let port = 0; port < VIRTIO_PORTS; port++) {
    instance.add_listener(`virtio-console${port}-output-bytes`, (bytes) => {
      if (live()) {
        send({ type: "console", channel: `virtio${port}`, data: toBase64(bytes) });
      }
    });
  }
  if (networkEnabled) {
    instance.add_listener("net0-send", (frame) => live() && onNetFrame(frame));
  }
  instance.add_listener("screen-set-size", (size) => live() && applyScreenSize(size));
  instance.add_listener("screen-put-char", (event) => live() && putChar(event));
}

async function start(options) {
  if (!urls || typeof V86 !== "function") {
    fail("v86-load-failed", "v86 is not loaded in the worker (no init message)", true);
    return;
  }
  if (state !== STATES.stopped) {
    fail("invalid-state", `cannot start: the engine is ${state}`, false);
    return;
  }
  let kind;
  let diskOptions;
  try {
    ({ kind, diskOptions } = checkStartOptions(options));
  } catch (error) {
    fail(errorCode(error, "protocol"), error.message || error, false);
    return;
  }
  const myGeneration = ++generation;
  setState(STATES.starting);
  let image;
  try {
    image = await openImage(options, kind, diskOptions);
  } catch (error) {
    if (myGeneration === generation) {
      fail(errorCode(error, "image-read-failed"), error.message || error, true);
      setState(STATES.stopped, "start-failed");
    }
    return;
  }
  if (myGeneration !== generation) {
    for (const disk of image.disks.values()) {
      disk.close();
    }
    for (const file of image.files.values()) {
      file.close();
    }
    return; // stopped while the image was being read
  }
  disks = image.disks;
  frameCache = image.cache;
  if (disks.size === 0) {
    for (const file of image.files.values()) {
      file.close(); // the kernel and initrd are in memory: the payload is not needed any more
    }
  }
  try {
    textScreen.cells.fill(0);
    keyboardEnabled = options.keyboard === true;
    networkEnabled = options.network === true;
    netBatch = [];
    const instance = new V86(buildConfig(options, kind, image));
    emulator = instance;
    setScreenInput(false);
    if (display) {
      display.setEmulator(instance);
    }
    attachListeners(instance, myGeneration);
  } catch (error) {
    emulator = null;
    closeDisks("start-failed");
    fail("v86-init-failed", error && error.message ? error.message : error, true);
    setState(STATES.stopped, "start-failed");
  }
}

function destroyEmulator(reason) {
  const instance = emulator;
  emulator = null;
  generation++;
  setScreenInput(false);
  lastScreenSize = null;
  if (display) {
    display.setEmulator(null);
  }
  flushSerial();
  if (instance) {
    try {
      instance.destroy();
    } catch (error) {
      // destroy() is best effort once the loop has stopped; the state is what matters.
    }
  }
  closeDisks(reason);
  setState(STATES.stopped, reason);
}

async function stop() {
  if (state === STATES.stopped) {
    setState(STATES.stopped, "already-stopped");
    return;
  }
  if (state === STATES.stopping) {
    return;
  }
  const instance = emulator;
  setState(STATES.stopping);
  generation++; // the listeners of this instance go quiet from here on
  if (instance) {
    try {
      await instance.stop();
    } catch (error) {
      // the loop may already be stopped (paused engine); fall through to destroy
    }
  }
  if (emulator === instance) {
    destroyEmulator("stopped");
  }
}

async function pause() {
  if (state !== STATES.running || !emulator) {
    fail("invalid-state", `cannot pause: the engine is ${state}`, false);
    return;
  }
  const instance = emulator;
  pausing = true;
  try {
    await instance.stop();
  } finally {
    pausing = false;
  }
  if (emulator === instance && state === STATES.running) {
    flushSerial();
    flushDisks();
    setState(STATES.paused);
  }
}

function resume() {
  if (state !== STATES.paused || !emulator) {
    fail("invalid-state", `cannot resume: the engine is ${state}`, false);
    return;
  }
  emulator.run(); // emulator-started reports "running"
}

function init(v86Urls) {
  if (urls) {
    fail("protocol", "the worker is already initialised", false);
    return;
  }
  const candidate = v86Urls && typeof v86Urls === "object" ? v86Urls : {};
  for (const key of ["libUrl", "wasmUrl", "biosUrl", "vgaBiosUrl"]) {
    let url;
    try {
      url = new URL(String(candidate[key]), self.location.href);
    } catch (error) {
      fail("v86-load-failed", `${key} is not a URL`, true);
      return;
    }
    if (url.origin !== self.location.origin) {
      fail("v86-load-failed", `${key} must be served from this origin`, true);
      return;
    }
  }
  try {
    importScripts(
      new URL("./zstd-seekable.js", self.location.href).href,
      new URL("./disk.js", self.location.href).href,
      new URL("./vga-text.js", self.location.href).href,
      new URL("./vga-display.js", self.location.href).href,
      candidate.libUrl);
  } catch (error) {
    fail("v86-load-failed", `${candidate.libUrl}: ${error && error.message ? error.message : error}`, true);
    return;
  }
  urls = candidate;
  display = new self.OsX86VgaDisplay.Display();
  send({ type: "ready" });
}

onmessage = async (event) => {
  let message = event.data;
  const fromHostModule = typeof message !== "string"; // "init" and the canvas come from v86-host.js as objects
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
  try {
    switch (message.type) {
      case "init":
        if (!fromHostModule) {
          fail("protocol", "init is not a protocol command", false);
          break;
        }
        init(message.v86);
        break;
      case "start":
        await start(message.options || {});
        break;
      case "stop":
        await stop();
        break;
      case "pause":
        await pause();
        break;
      case "resume":
        resume();
        break;
      case "query-state":
        send({ type: "state", state, reason: "query" });
        break;
      case "write":
        writeToGuest(String(message.channel), String(message.data || ""));
        break;
      case "read-screen":
        send(readScreen());
        break;
      case "keys":
        sendKeys(message.codes);
        break;
      case "screen-input":
        setScreenInput(message.enabled === true);
        break;
      case "pointer":
        sendPointer(message);
        break;
      case "net":
        receiveFrames(message.frames);
        break;
      case "query-disks":
        send(await diskStats());
        break;
      case "disk-benchmark":
        send(benchmark(message));
        break;
      case "attach-canvas":
        if (!fromHostModule) {
          fail("protocol", "attach-canvas is not a protocol command", false);
          break;
        }
        if (display) {
          display.attach(message.canvas);
          display.setEmulator(emulator);
          if (lastScreenSize) {
            display.setSize(lastScreenSize);
          }
        }
        break;
      case "detach-canvas":
        if (display) {
          display.detach();
        }
        break;
      default:
        fail("protocol", `unknown message type ${message.type}`, false);
    }
  } catch (error) {
    fail(errorCode(error, "worker-error"), error && error.stack && !error.code ? error.stack : error.message || error, false);
  }
};
