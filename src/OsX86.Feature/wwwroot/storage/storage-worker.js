// Os-x86 storage worker: downloads, verifies and stores images in the origin private file
// system (milestone 0, work item 3; decisions 203 A, 177 A, E11; trials E2 and E3). Started by
// storage-host.js; the C# side (ImageStore) speaks the protocol below through it. Everything
// that needs a FileSystemSyncAccessHandle lives here, because that handle only exists in a
// dedicated worker. The C# side owns the decisions (it validates the manifest and computes the
// resume plan); this worker executes: fetch with cache "no-store", SHA-256 per chunk with
// SubtleCrypto compared to the manifest, write at the chunk's offset, flush, then record the
// chunk as verified in the resume state. A cut costs at most the chunk in progress.
//
// Protocol: every message is a JSON string; every command carries an `id` that its answers
// repeat. `progress` messages may precede the final answer of a download or a verification.
//
//   host -> worker
//     {type:"fetch-manifest", id, url, sha256}                      -> manifest | error
//     {type:"read-state", id, image, version}                       -> state
//     {type:"download", id, image, version, baseUrl, manifest, metadata, chunks:[i...], reset, parallelism}
//                                                                   -> progress*, done | error
//     {type:"cancel", id, target}                                   -> (the target ends with error "cancelled")
//     {type:"list", id}                                             -> images
//     {type:"delete", id, image, version}                           -> done
//     {type:"estimate", id}                                         -> estimate
//     {type:"read-manifest", id, image, version}                    -> manifest
//     {type:"verify", id, image, version, manifest}                 -> progress*, verified
//     {type:"list-layers", id, set}                                 -> layers (work item 6a)
//     {type:"create-data-disk", id, set, size, metadata}            -> disk {bytes, created} (Kazo Droid 3)
//     {command:"<json>", file:File} with the commands that read a pack the user brought (ADR 0003):
//       {type:"read-pack", id}                                      -> manifest | error pack-invalid
//       {type:"import", id, image, version, user?, manifest, metadata}
//                                                                   -> progress*, done | error
//     `user` (32 hex digits) on read-state, read-manifest, delete, list, verify and import names a
//     personal repository, osx86/users/<user>/images/; without it the shared osx86/images/.
//     {type:"delete-layers", id, set}                               -> done | error locked
//   worker -> host
//     {type:"ready", opfs, locks}                                   posted once at startup
//     {type:"manifest", id, text}
//     {type:"state", id, state:{manifestSha256, verified:[i...], complete} | null}
//     {type:"progress", id, bytesVerified, bytesTotal, chunksVerified, chunksTotal, bytesPerSecond}
//     {type:"done", id, bytesOnDisk}
//     {type:"images", id, images:[{image, version, size, bytesOnDisk, complete, format, engine}], repositoryBytes}
//     {type:"estimate", id, usage, quota, repositoryBytes}
//     {type:"disk", id, bytes, created}
//     {type:"verified", id, chunksTotal, bad:[i...]}
//     {type:"layers", id, layers:[{disk, bytes, inUse, metadata}]}  bytes null while an engine holds the layer
//     {type:"error", id?, code, message}                            without id: the worker itself failed
//
// Error codes: opfs-unavailable, manifest-fetch-failed, manifest-integrity, manifest-invalid,
// chunk-integrity, network, http, write-failed, quota-exceeded, locked, not-found, cancelled,
// protocol, worker-error, pack-invalid.
//
// OPFS layout (StorageLayout.cs is the reference): osx86/images/<image>/<version>/ holds
// manifest.json (the published manifest), image.bin (the chunks concatenated), download.json
// and download.1.json (the resume state, written alternately with a sequence number so a torn
// write never loses the other copy) and image.meta.json (the versioned metadata, "complete"
// once every chunk is verified).
//
// Lock: one writer per image version (E11). navigator.locks.request(), waited for 2 s at most
// then "locked", held for the whole download, verification or deletion; a page reload or a
// crash releases it.
// Without the Web Locks API, the exclusivity of createSyncAccessHandle() on image.bin is the
// guard. flush(): after every chunk before the state records it, every 5 s while a file is
// open for writing (177 A), and at close.
"use strict";

const ROOT = "osx86";
const IMAGES = "images";
const USERS = "users";
const MANIFEST_FILE = "manifest.json";
const PAYLOAD_FILE = "image.bin";
const STATE_FILES = ["download.json", "download.1.json"];
const METADATA_FILE = "image.meta.json";
const STATE_FORMAT = 1;
const MAX_MANIFEST_BYTES = 1024 * 1024;
const MAX_TEXT_BYTES = 1024 * 1024;
const MIN_CHUNK_SIZE = 64 * 1024;
const MAX_CHUNK_SIZE = 64 * 1024 * 1024;
const MAX_CHUNKS = 100000;
const MAX_PARALLELISM = 4;
const MAX_ATTEMPTS = 8;
const MAX_HASH_ATTEMPTS = 3;
const RETRY_BASE_MS = 500;
const RETRY_MAX_MS = 30000;
const IDLE_TIMEOUT_MS = 30000;
const FLUSH_INTERVAL_MS = 5000;
const PROGRESS_INTERVAL_MS = 200;
const SPEED_WINDOW_MS = 5000;
const OPEN_RETRIES = 5;
const OPEN_RETRY_MS = 200;
const LOCK_WAIT_MS = 2000;
const IMAGE_ID = /^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$/;
const VERSION = /^(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$/;
const HEX64 = /^[0-9a-f]{64}$/;
const MAX_NAME = 64;

const cancellable = new Map(); // request id -> AbortController of a download or a verification

class StorageError extends Error {
  constructor(code, message) {
    super(message);
    this.code = code;
  }
}

function send(message) {
  postMessage(JSON.stringify(message));
}

function fail(id, error) {
  const code = error instanceof StorageError ? error.code : "worker-error";
  const message = error && error.message ? error.message : String(error);
  send(id === undefined ? { type: "error", code, message } : { type: "error", id, code, message });
}

/** Sleeps, or resolves early when the signal aborts (the caller checks the signal afterwards). */
function sleep(ms, signal) {
  return new Promise((resolve) => {
    const timer = setTimeout(done, ms);
    function done() {
      clearTimeout(timer);
      if (signal) {
        signal.removeEventListener("abort", done);
      }
      resolve();
    }
    if (signal) {
      signal.addEventListener("abort", done, { once: true });
    }
  });
}

function hex(buffer) {
  const bytes = new Uint8Array(buffer);
  let text = "";
  for (let index = 0; index < bytes.length; index++) {
    text += bytes[index].toString(16).padStart(2, "0");
  }
  return text;
}

async function sha256(bytes) {
  return hex(await crypto.subtle.digest("SHA-256", bytes));
}

const cancelled = () => new StorageError("cancelled", "the operation was cancelled");

// --- names and OPFS ------------------------------------------------------------------------------

function opfsAvailable() {
  return !!(self.navigator && navigator.storage && typeof navigator.storage.getDirectory === "function"
    && typeof FileSystemFileHandle !== "undefined" && typeof FileSystemFileHandle.prototype.createSyncAccessHandle === "function");
}

function checkNames(image, version) {
  if (typeof image !== "string" || image.length > MAX_NAME || !IMAGE_ID.test(image)) {
    throw new StorageError("protocol", `'${image}' is not an image identifier`);
  }
  if (typeof version !== "string" || version.length > MAX_NAME || !VERSION.test(version)) {
    throw new StorageError("protocol", `'${version}' is not a semantic version`);
  }
}

function opfsError(error, context) {
  if (error instanceof StorageError) {
    return error;
  }
  const name = error && error.name;
  if (name === "QuotaExceededError") {
    return new StorageError("quota-exceeded", `${context}: the browser refused the write for lack of storage quota`);
  }
  if (name === "NoModificationAllowedError" || name === "InvalidModificationError") {
    return new StorageError("locked", `${context}: another writer holds the file`);
  }
  if (name === "NotFoundError") {
    return new StorageError("not-found", `${context}: not found`);
  }
  if (name === "SecurityError" || name === "NotAllowedError") {
    return new StorageError("opfs-unavailable", `${context}: the origin private file system is not allowed here (${name})`);
  }
  return new StorageError("write-failed", `${context}: ${error && error.message ? error.message : error}`);
}

const isGone = (error) => error && (error.name === "NotFoundError" || error.name === "NoModificationAllowedError" || error.name === "InvalidModificationError");

async function getDirectory(parts, create) {
  if (!opfsAvailable()) {
    throw new StorageError("opfs-unavailable", "the origin private file system is not available in this worker");
  }
  let directory;
  try {
    directory = await navigator.storage.getDirectory();
  } catch (error) {
    throw opfsError(error, "opfs root");
  }
  for (const part of parts) {
    try {
      directory = await directory.getDirectoryHandle(part, { create: !!create });
    } catch (error) {
      throw opfsError(error, parts.join("/"));
    }
  }
  return directory;
}

/**
 * The path of a repository (ADR 0003 §3): the shared one, osx86/images, or the personal one of a
 * user, osx86/users/<user>/images (decision 128: the image stays in the user's rights). `user` is
 * absent for the shared repository, else the 32 hexadecimal digits of the user's stable identifier.
 */
function repositoryParts(user) {
  if (user === undefined || user === null) {
    return [ROOT, IMAGES];
  }
  checkUser(user);
  return [ROOT, USERS, user, IMAGES];
}

function checkUser(user) {
  if (typeof user !== "string" || !/^[0-9a-f]{32}$/.test(user) || /^0{32}$/.test(user)) {
    throw new StorageError("protocol", "invalid user identifier");
  }
}

const imagesDirectory = (create, user) => getDirectory(repositoryParts(user), create);

async function imageDirectory(image, version, create, user) {
  checkNames(image, version);
  return getDirectory([...repositoryParts(user), image, version], create);
}

/** The text of a small file, or null when it does not exist (or is being removed or written by someone else). */
async function readText(directory, name) {
  let file;
  try {
    file = await (await directory.getFileHandle(name)).getFile();
  } catch (error) {
    if (isGone(error)) {
      return null;
    }
    throw opfsError(error, name);
  }
  if (file.size > MAX_TEXT_BYTES) {
    throw new StorageError("manifest-invalid", `${name} is ${file.size} bytes, more than the ${MAX_TEXT_BYTES} accepted`);
  }
  return file.text();
}

function writeText(directory, name, text) {
  return withSyncHandle(directory, name, true, (handle) => {
    const bytes = new TextEncoder().encode(text);
    handle.truncate(0);
    handle.write(bytes, { at: 0 });
    handle.flush();
  });
}

/** Opens a sync access handle, retrying a few times while the browser releases one a terminated worker held. */
async function openSyncHandle(directory, name, create) {
  for (let attempt = 1; ; attempt++) {
    try {
      return await (await directory.getFileHandle(name, { create: !!create })).createSyncAccessHandle();
    } catch (error) {
      if (!(error && error.name === "NoModificationAllowedError") || attempt >= OPEN_RETRIES) {
        throw opfsError(error, name);
      }
      await sleep(OPEN_RETRY_MS);
    }
  }
}

async function withSyncHandle(directory, name, create, action) {
  const handle = await openSyncHandle(directory, name, create);
  try {
    return await action(handle);
  } catch (error) {
    throw opfsError(error, name);
  } finally {
    handle.close();
  }
}

async function removeIfPresent(directory, name) {
  try {
    await directory.removeEntry(name, { recursive: true });
  } catch (error) {
    if (!error || error.name !== "NotFoundError") {
      throw opfsError(error, name);
    }
  }
}

/** The bytes of a directory; entries that vanish or are locked meanwhile count for nothing. */
async function directoryBytes(directory) {
  let total = 0;
  for await (const [, handle] of directory) {
    try {
      total += handle.kind === "file" ? (await handle.getFile()).size : await directoryBytes(handle);
    } catch (error) {
      if (!isGone(error)) {
        throw opfsError(error, "directory size");
      }
    }
  }
  return total;
}

/** A file open for writing with a sync access handle, flushed every 5 s while dirty and at close (177 A). */
class WritableFile {
  constructor(handle, name) {
    this.handle = handle;
    this.name = name;
    this.dirty = false;
    this.flushError = null;
    this.timer = setInterval(() => {
      try {
        this.flush();
      } catch (error) {
        this.flushError = error; // rethrown by the next write, flush or close, with the request's id
      }
    }, FLUSH_INTERVAL_MS);
  }

  static async open(directory, name) {
    return new WritableFile(await openSyncHandle(directory, name, true), name);
  }

  size() {
    return this.handle.getSize();
  }

  rethrowFlushError() {
    if (this.flushError) {
      const error = this.flushError;
      this.flushError = null;
      throw error;
    }
  }

  truncate(size) {
    this.rethrowFlushError();
    try {
      this.handle.truncate(size);
      this.dirty = true;
    } catch (error) {
      throw opfsError(error, this.name);
    }
  }

  write(bytes, at) {
    this.rethrowFlushError();
    try {
      const written = this.handle.write(bytes, { at });
      if (written !== bytes.length) {
        throw new StorageError("write-failed", `${this.name}: wrote ${written} of ${bytes.length} bytes at ${at}`);
      }
      this.dirty = true;
    } catch (error) {
      throw opfsError(error, this.name);
    }
  }

  flush() {
    this.rethrowFlushError();
    if (!this.dirty) {
      return;
    }
    try {
      this.handle.flush();
      this.dirty = false;
    } catch (error) {
      throw opfsError(error, this.name);
    }
  }

  close() {
    clearInterval(this.timer);
    try {
      this.flush();
    } finally {
      this.handle.close();
    }
  }
}

// --- lock (E11: one writer per image version) ------------------------------------------------------

function locksAvailable() {
  return !!(self.navigator && navigator.locks && typeof navigator.locks.request === "function");
}

function withImageLock(image, version, action, user) {
  const owner = user ? `${user}/` : ""; // a personal image has its own lock: two users may import the same name
  return withNamedLock(`osx86:image:${owner}${image}@${version}`, `${image} ${version}: another operation holds the lock`, action);
}

async function withNamedLock(name, lockedMessage, action) {
  if (!locksAvailable()) {
    return action(); // createSyncAccessHandle() is exclusive: the second writer fails with "locked"
  }
  // Waits a little rather than failing at once: the browser releases the lock of a worker killed by
  // a page reload asynchronously. A lock that is really held still answers "locked" within 2 s.
  const waiting = new AbortController();
  const timer = setTimeout(() => waiting.abort(), LOCK_WAIT_MS);
  let acquired = false;
  try {
    return await navigator.locks.request(name, { signal: waiting.signal }, () => {
      acquired = true;
      clearTimeout(timer);
      return action();
    });
  } catch (error) {
    if (!acquired && error && error.name === "AbortError") {
      throw new StorageError("locked", lockedMessage);
    }
    throw error;
  } finally {
    clearTimeout(timer);
  }
}

// --- write layers of the engine disks (work item 6a) ----------------------------------------------
// osx86/layers/<set>/<disk>.layer with <disk>.layer.meta.json next to it, written by the engine
// worker (disk.js) under the lock "osx86:layer:osx86/layers/<set>". This worker only measures and
// deletes them; a layer in use by a running engine is reported "inUse" and is not deleted.

const LAYERS = "layers";
const LAYER_EXTENSION = ".layer";
const LAYER_METADATA_SUFFIX = ".meta.json";

function checkLayerSet(set) {
  if (typeof set !== "string" || set.length > MAX_NAME || !IMAGE_ID.test(set)) {
    throw new StorageError("protocol", "invalid layer set name");
  }
}

const layerLockName = (set) => `osx86:layer:${ROOT}/${LAYERS}/${set}`;

async function listLayers(set) {
  checkLayerSet(set);
  let directory;
  try {
    directory = await getDirectory([ROOT, LAYERS, set], false);
  } catch (error) {
    if (error.code === "not-found") {
      return [];
    }
    throw error;
  }
  const layers = [];
  for await (const [name, handle] of directory) {
    if (handle.kind !== "file" || !name.endsWith(LAYER_EXTENSION)) {
      continue;
    }
    const disk = name.slice(0, -LAYER_EXTENSION.length);
    let bytes = null;
    let inUse = false;
    try {
      bytes = (await handle.getFile()).size;
    } catch (error) {
      if (!error || error.name !== "NoModificationAllowedError") {
        throw opfsError(error, name);
      }
      inUse = true; // a running engine holds its sync access handle; it reports the size itself
    }
    layers.push({ disk, bytes, inUse, metadata: await readText(directory, name + LAYER_METADATA_SUFFIX) });
  }
  return layers;
}

async function deleteLayers(set) {
  checkLayerSet(set);
  await withNamedLock(layerLockName(set), `${set}: a running engine writes these layers`, async () => {
    let root;
    try {
      root = await getDirectory([ROOT, LAYERS], false);
      await root.removeEntry(set, { recursive: true });
    } catch (error) {
      if (error && (error.name === "NotFoundError" || error.code === "not-found")) {
        return;
      }
      if (error && error.name === "NoModificationAllowedError") {
        throw new StorageError("locked", `${set}: a running engine writes these layers`);
      }
      throw opfsError(error, set);
    }
  });
}

// --- data disk of a VM (Kazo Droid work item 3) ---------------------------------------------------
// osx86/layers/<set>/data.layer: the writable disk of an unkernel VM (Android's /data), next to the
// write layers of the same VM so that deleting the VM deletes it (delete-layers) and list-layers
// counts it. Its metadata says kind "disk". Created empty at its full size (the OPFS keeps a
// truncated file sparse in practice, but the quota counts its size: the C# side checks it first);
// an existing disk is never touched, so creating it is idempotent and keeps the user's data.

const DATA_DISK = "data";
const MAX_DATA_DISK_BYTES = 64 * 1024 * 1024 * 1024;

async function createDataDisk(command) {
  checkLayerSet(command.set);
  if (!Number.isSafeInteger(command.size) || command.size < 1024 * 1024 || command.size > MAX_DATA_DISK_BYTES || command.size % 512 !== 0) {
    throw new StorageError("protocol", "a data disk is 1 MiB to 64 GiB, a multiple of 512 bytes");
  }
  if (typeof command.metadata !== "string" || command.metadata.length > MAX_TEXT_BYTES) {
    throw new StorageError("protocol", "create-data-disk needs a metadata text");
  }
  const name = DATA_DISK + LAYER_EXTENSION;
  return withNamedLock(layerLockName(command.set), `${command.set}: a running engine writes these layers`, async () => {
    const directory = await getDirectory([ROOT, LAYERS, command.set], true);
    try {
      const existing = await directory.getFileHandle(name);
      return { bytes: (await existing.getFile()).size, created: false };
    } catch (error) {
      if (!error || error.name !== "NotFoundError") {
        throw opfsError(error, name);
      }
    }
    let succeeded = false;
    try {
      await withSyncHandle(directory, name, true, async (handle) => {
        handle.truncate(command.size);
        handle.flush();
      });
      await writeText(directory, name + LAYER_METADATA_SUFFIX, command.metadata);
      succeeded = true;
    } finally {
      if (!succeeded) {
        await directory.removeEntry(name).catch(() => {});
        await directory.removeEntry(name + LAYER_METADATA_SUFFIX).catch(() => {});
      }
    }
    return { bytes: command.size, created: true };
  });
}

// --- manifests and state --------------------------------------------------------------------------

/** The checks the C# validator makes that matter here (bounds of what this worker allocates and names). */
function parseManifestText(text) {
  if (typeof text !== "string" || text.length > MAX_MANIFEST_BYTES) {
    throw new StorageError("manifest-invalid", "the manifest is missing or too large");
  }
  let manifest;
  try {
    manifest = JSON.parse(text);
  } catch (error) {
    throw new StorageError("manifest-invalid", `the manifest is not JSON: ${error.message}`);
  }
  if (!manifest || typeof manifest !== "object" || !Array.isArray(manifest.chunks)
    || !Number.isSafeInteger(manifest.size) || manifest.size < 1
    || !Number.isSafeInteger(manifest.chunkSize) || manifest.chunkSize < MIN_CHUNK_SIZE || manifest.chunkSize > MAX_CHUNK_SIZE
    || manifest.chunks.length > MAX_CHUNKS
    || manifest.chunks.length !== Math.ceil(manifest.size / manifest.chunkSize)
    || !manifest.chunks.every((chunk) => chunk && typeof chunk.sha256 === "string" && HEX64.test(chunk.sha256))) {
    throw new StorageError("manifest-invalid", "the manifest has no consistent size, chunkSize and chunks");
  }
  return manifest;
}

const chunkFileName = (index) => `chunk-${String(index).padStart(5, "0")}.bin`;
const chunkLength = (manifest, index) => Math.min(manifest.chunkSize, manifest.size - index * manifest.chunkSize);
const FETCH_OPTIONS = { cache: "no-store", credentials: "omit", referrerPolicy: "no-referrer" };

/** Reads a response body into a new buffer, refusing more than `limit` bytes before they are kept. */
async function readBounded(response, limit, what) {
  const declared = Number(response.headers.get("content-length"));
  if (Number.isFinite(declared) && declared > limit) {
    throw new StorageError("manifest-fetch-failed", `${what}: ${declared} bytes, more than the ${limit} accepted`);
  }
  if (!response.body) {
    return new Uint8Array(await response.arrayBuffer()).subarray(0, limit + 1);
  }
  const reader = response.body.getReader();
  const parts = [];
  let received = 0;
  try {
    for (;;) {
      const { done, value } = await reader.read();
      if (done) {
        break;
      }
      received += value.length;
      if (received > limit) {
        throw new StorageError("manifest-fetch-failed", `${what}: more than the ${limit} bytes accepted`);
      }
      parts.push(value);
    }
  } finally {
    reader.cancel().catch(() => {});
  }
  const bytes = new Uint8Array(received);
  let offset = 0;
  for (const part of parts) {
    bytes.set(part, offset);
    offset += part.length;
  }
  return bytes;
}

async function fetchManifest(id, url, expected) {
  if (typeof expected !== "string" || !HEX64.test(expected)) {
    throw new StorageError("protocol", "fetch-manifest needs a lowercase hex sha256");
  }
  let response;
  try {
    response = await fetch(String(url), FETCH_OPTIONS);
  } catch (error) {
    throw new StorageError("manifest-fetch-failed", `${url}: ${error.message}`);
  }
  if (!response.ok) {
    throw new StorageError("manifest-fetch-failed", `${url}: HTTP ${response.status}`);
  }
  const bytes = await readBounded(response, MAX_MANIFEST_BYTES, String(url));
  if (bytes.length > MAX_MANIFEST_BYTES) {
    throw new StorageError("manifest-fetch-failed", `${url}: more than the ${MAX_MANIFEST_BYTES} bytes accepted`);
  }
  const actual = await sha256(bytes);
  if (actual !== expected) {
    throw new StorageError("manifest-integrity", `the manifest hashes to ${actual}, not to the expected ${expected}: the image is refused`);
  }
  let text;
  try {
    text = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(bytes); // a BOM stays in the text: the C# side refuses it as invalid JSON
  } catch (error) {
    throw new StorageError("manifest-invalid", `the manifest is not UTF-8: ${error.message}`);
  }
  send({ type: "manifest", id, text });
}

function parseJsonOrNull(text) {
  if (text === null) {
    return null;
  }
  try {
    const value = JSON.parse(text);
    return value && typeof value === "object" ? value : null;
  } catch (error) {
    return null;
  }
}

function parseState(text) {
  const state = parseJsonOrNull(text);
  if (!state || state.format !== STATE_FORMAT || typeof state.manifestSha256 !== "string" || !HEX64.test(state.manifestSha256)
    || !Number.isSafeInteger(state.seq) || state.seq < 0
    || !Array.isArray(state.verified) || !state.verified.every((index) => Number.isSafeInteger(index) && index >= 0)) {
    return null;
  }
  return state;
}

/** The valid resume state with the highest sequence number among the two alternating files (a torn write spoils one at most). */
async function readStoredState(directory) {
  let best = null;
  for (const name of STATE_FILES) {
    const state = parseState(await readText(directory, name));
    if (state && (!best || state.seq > best.seq)) {
      best = state;
    }
  }
  return best;
}

async function readState(id, image, version, user) {
  let directory;
  try {
    directory = await imageDirectory(image, version, false, user);
  } catch (error) {
    if (error.code === "not-found") {
      send({ type: "state", id, state: null });
      return;
    }
    throw error;
  }
  const metadata = parseJsonOrNull(await readText(directory, METADATA_FILE));
  const state = await readStoredState(directory);
  if (metadata === null && state === null) {
    send({ type: "state", id, state: null });
    return;
  }
  send({
    type: "state",
    id,
    state: {
      manifestSha256: state ? state.manifestSha256 : null,
      verified: state ? state.verified : null,
      complete: !!(metadata && metadata.complete === true),
    },
  });
}

// --- download --------------------------------------------------------------------------------------

function retryDelay(attempt) {
  return Math.min(RETRY_MAX_MS, RETRY_BASE_MS * 2 ** (attempt - 1)) + Math.floor(Math.random() * 250);
}

class ChunkFetchError extends Error {
  constructor(code, message, retryable) {
    super(message);
    this.code = code;
    this.retryable = retryable;
  }
}

/**
 * Fetches one chunk into `target` (exactly `length` bytes), reporting every piece received to
 * `onBytes`. Its own AbortController follows the job's signal and an idle watchdog: a server
 * that stalls for 30 s costs a retry, not a hang. Rejects with a ChunkFetchError (retryable or
 * not) or with "cancelled".
 */
async function fetchChunk(url, length, target, jobSignal, onBytes) {
  const attempt = new AbortController();
  const onAbort = () => attempt.abort();
  jobSignal.addEventListener("abort", onAbort, { once: true });
  let watchdog = setTimeout(onAbort, IDLE_TIMEOUT_MS);
  const rearm = () => {
    clearTimeout(watchdog);
    watchdog = setTimeout(onAbort, IDLE_TIMEOUT_MS);
  };
  const translate = (error, received) => {
    if (jobSignal.aborted) {
      return cancelled();
    }
    if (error instanceof ChunkFetchError) {
      return error;
    }
    if (error && error.name === "AbortError") {
      return new ChunkFetchError("network", `${url}: no data for ${IDLE_TIMEOUT_MS / 1000} s after ${received} bytes`, true);
    }
    return new ChunkFetchError("network", `${url}: ${error && error.message ? error.message : error} after ${received} bytes`, true);
  };
  let reader = null;
  let received = 0;
  try {
    if (jobSignal.aborted) {
      throw cancelled();
    }
    let response;
    try {
      response = await fetch(url, { ...FETCH_OPTIONS, signal: attempt.signal });
    } catch (error) {
      throw translate(error, 0);
    }
    if (!response.ok) {
      const retryable = response.status >= 500 || response.status === 429 || response.status === 408;
      throw new ChunkFetchError(retryable ? "network" : "http", `${url}: HTTP ${response.status}`, retryable);
    }
    if (!response.body) {
      throw new ChunkFetchError("network", `${url}: no body`, true);
    }
    reader = response.body.getReader();
    try {
      for (;;) {
        const { done, value } = await reader.read();
        if (done) {
          break;
        }
        rearm();
        if (received + value.length > length) {
          throw new ChunkFetchError("network", `${url}: more than the ${length} bytes expected`, true);
        }
        target.set(value, received);
        received += value.length;
        onBytes(value.length);
      }
    } catch (error) {
      throw translate(error, received);
    }
    if (received !== length) {
      throw new ChunkFetchError("network", `${url}: received ${received} of ${length} bytes`, true);
    }
  } finally {
    clearTimeout(watchdog);
    jobSignal.removeEventListener("abort", onAbort);
    if (reader) {
      reader.cancel().catch(() => {});
    }
  }
}

class Download {
  constructor(id, command, manifest, directory, controller) {
    this.id = id;
    this.command = command;
    this.manifest = manifest;
    this.directory = directory;
    this.controller = controller;
    this.verified = new Set();
    this.state = null;
    this.payload = null;
    this.samples = [];
    this.startedAt = performance.now();
    this.lastProgress = 0;
    this.stateWrite = Promise.resolve();
  }

  get chunksTotal() {
    return this.manifest.chunks.length;
  }

  get bytesVerified() {
    let total = 0;
    for (const index of this.verified) {
      total += chunkLength(this.manifest, index);
    }
    return total;
  }

  /** Bytes received over the last five seconds (or since the start), whatever became of them. */
  bytesPerSecond() {
    const now = performance.now();
    while (this.samples.length > 0 && now - this.samples[0].at > SPEED_WINDOW_MS) {
      this.samples.shift();
    }
    if (this.samples.length === 0) {
      return 0;
    }
    const bytes = this.samples.reduce((sum, sample) => sum + sample.bytes, 0);
    const span = Math.max(100, Math.min(SPEED_WINDOW_MS, now - this.startedAt));
    return (bytes * 1000) / span;
  }

  received(bytes) {
    this.samples.push({ at: performance.now(), bytes });
    this.progress(false);
  }

  progress(force) {
    const now = performance.now();
    if (!force && now - this.lastProgress < PROGRESS_INTERVAL_MS) {
      return;
    }
    this.lastProgress = now;
    send({
      type: "progress",
      id: this.id,
      bytesVerified: this.bytesVerified,
      bytesTotal: this.manifest.size,
      chunksVerified: this.verified.size,
      chunksTotal: this.chunksTotal,
      bytesPerSecond: Math.round(this.bytesPerSecond()),
    });
  }

  throwIfCancelled() {
    if (this.controller.signal.aborted) {
      throw cancelled();
    }
  }

  /**
   * Opens the payload first (the exclusive handle is the guard without Web Locks), then settles
   * the files around it: a reset or a payload of the wrong size discards the previous state, the
   * manifest copy and the metadata are (re)written, and the state file is written once so the
   * next attempt sees a consistent set.
   */
  async prepare(manifestSha256) {
    const { command, directory } = this;
    this.payload = await WritableFile.open(directory, PAYLOAD_FILE);
    if (command.reset) {
      for (const name of STATE_FILES) {
        await removeIfPresent(directory, name);
      }
      await removeIfPresent(directory, METADATA_FILE);
      this.payload.truncate(0);
    }
    const stored = command.reset ? null : await readStoredState(directory);
    const sizeMatches = this.payload.size() === this.manifest.size;
    if (stored && stored.manifestSha256 === manifestSha256 && sizeMatches) {
      for (const index of stored.verified) {
        if (index < this.chunksTotal) {
          this.verified.add(index);
        }
      }
    }
    if (!sizeMatches) {
      this.payload.truncate(this.manifest.size);
      this.payload.flush();
    }
    if ((await readText(directory, MANIFEST_FILE)) !== command.manifest) {
      await writeText(directory, MANIFEST_FILE, command.manifest);
    }
    const metadata = parseJsonOrNull(await readText(directory, METADATA_FILE));
    if (!metadata || metadata.complete !== true || this.verified.size !== this.chunksTotal) {
      await writeText(directory, METADATA_FILE, command.metadata);
    }
    this.state = { format: STATE_FORMAT, manifestSha256, seq: stored ? stored.seq : 0, verified: [] };
    await this.recordVerified(null);
  }

  /** Writes the state, alternating between the two files, one write at a time and in order. */
  async recordVerified(index) {
    if (index !== null) {
      this.verified.add(index);
    }
    this.state.seq++;
    this.state.verified = [...this.verified].sort((a, b) => a - b);
    const text = JSON.stringify(this.state);
    const name = STATE_FILES[this.state.seq % STATE_FILES.length];
    this.stateWrite = this.stateWrite.then(() => writeText(this.directory, name, text));
    await this.stateWrite;
  }

  async fetchOne(index, buffer) {
    const length = chunkLength(this.manifest, index);
    const url = new URL(chunkFileName(index), this.command.baseUrl).href;
    const expected = this.manifest.chunks[index].sha256;
    const target = buffer.subarray(0, length);
    let attempt = 0;
    let hashAttempts = 0;
    for (;;) {
      this.throwIfCancelled();
      attempt++;
      try {
        await fetchChunk(url, length, target, this.controller.signal, (bytes) => this.received(bytes));
        const actual = await sha256(target);
        if (actual !== expected) {
          hashAttempts++;
          if (hashAttempts >= MAX_HASH_ATTEMPTS) {
            throw new StorageError("chunk-integrity", `${chunkFileName(index)} hashes to ${actual}, not to ${expected}, after ${hashAttempts} attempts`);
          }
          throw new ChunkFetchError("chunk-integrity", `${chunkFileName(index)} hashes to ${actual}, not to ${expected}`, true);
        }
        return;
      } catch (error) {
        if (!(error instanceof ChunkFetchError) || !error.retryable || attempt >= MAX_ATTEMPTS) {
          throw error instanceof ChunkFetchError ? new StorageError(error.code, `${error.message} (attempt ${attempt} of ${MAX_ATTEMPTS})`) : error;
        }
        await sleep(retryDelay(attempt), this.controller.signal);
      }
    }
  }

  async runSlot(queue, buffer) {
    for (;;) {
      const index = queue.shift();
      if (index === undefined) {
        return;
      }
      await this.fetchOne(index, buffer);
      this.throwIfCancelled();
      this.payload.write(buffer.subarray(0, chunkLength(this.manifest, index)), index * this.manifest.chunkSize);
      this.payload.flush();
      await this.recordVerified(index);
      this.progress(false);
    }
  }

  async run() {
    const queue = this.command.chunks.filter((index) => !this.verified.has(index));
    const slots = Math.max(1, Math.min(queue.length, this.command.parallelism));
    this.progress(true);
    const workers = [];
    try {
      const bufferSize = Math.min(this.manifest.chunkSize, this.manifest.size);
      for (let slot = 0; slot < slots; slot++) {
        workers.push(this.runSlot(queue, new Uint8Array(bufferSize)));
      }
      await Promise.all(workers);
    } catch (error) {
      this.controller.abort();
      await Promise.allSettled(workers);
      throw error;
    }
  }

  async complete() {
    const payload = this.payload;
    this.payload = null;
    payload.close();
    if (this.verified.size !== this.chunksTotal) {
      throw new StorageError("protocol", `${this.verified.size} of ${this.chunksTotal} chunks verified: the download command did not list every missing chunk`);
    }
    const metadata = parseJsonOrNull(await readText(this.directory, METADATA_FILE)) || parseJsonOrNull(this.command.metadata) || {};
    metadata.complete = true;
    await writeText(this.directory, METADATA_FILE, JSON.stringify(metadata));
    this.progress(true);
    send({ type: "done", id: this.id, bytesOnDisk: await directoryBytes(this.directory) });
  }

  async close() {
    const payload = this.payload;
    this.payload = null;
    if (payload) {
      try {
        payload.close();
      } catch (error) {
        // The chunks the state names are already flushed; a failed last flush loses nothing recorded.
      }
    }
    await this.stateWrite.catch(() => {});
  }
}

function validateDownloadCommand(command) {
  checkNames(command.image, command.version);
  if (typeof command.baseUrl !== "string" || typeof command.metadata !== "string" || command.metadata.length > MAX_TEXT_BYTES
    || !Array.isArray(command.chunks)) {
    throw new StorageError("protocol", "download needs baseUrl, manifest, metadata and chunks");
  }
  let base;
  try {
    base = new URL(command.baseUrl);
  } catch (error) {
    throw new StorageError("protocol", "baseUrl is not a URL");
  }
  if ((base.protocol !== "https:" && base.protocol !== "http:") || !base.pathname.endsWith("/")) {
    throw new StorageError("protocol", "baseUrl must be an http(s) directory ending with '/'");
  }
  const manifest = parseManifestText(command.manifest);
  if (manifest.image !== command.image || manifest.version !== command.version) {
    throw new StorageError("protocol", "the manifest does not describe the image of the command");
  }
  if (!command.chunks.every((index) => Number.isSafeInteger(index) && index >= 0 && index < manifest.chunks.length)) {
    throw new StorageError("protocol", "a chunk index is outside the manifest");
  }
  command.chunks = [...new Set(command.chunks)];
  command.parallelism = Math.max(1, Math.min(MAX_PARALLELISM, Number(command.parallelism) || 1));
  return manifest;
}

async function download(id, command) {
  const controller = new AbortController();
  cancellable.set(id, controller); // before the first await, so an early cancel is not lost
  try {
    const manifest = validateDownloadCommand(command);
    const manifestSha256 = await sha256(new TextEncoder().encode(command.manifest));
    await withImageLock(command.image, command.version, async () => {
      const directory = await imageDirectory(command.image, command.version, true);
      const job = new Download(id, command, manifest, directory, controller);
      try {
        await job.prepare(manifestSha256);
        job.throwIfCancelled();
        await job.run();
        job.throwIfCancelled();
        await job.complete();
      } finally {
        await job.close();
      }
    });
  } finally {
    cancellable.delete(id);
  }
}

// --- repository ------------------------------------------------------------------------------------

async function listImages(user) {
  const images = [];
  let repositoryBytes = 0;
  let root;
  try {
    root = await imagesDirectory(false, user);
  } catch (error) {
    if (error.code === "not-found") {
      return { images, repositoryBytes };
    }
    throw error;
  }
  for await (const [image, imageHandle] of root) {
    if (imageHandle.kind !== "directory" || !IMAGE_ID.test(image)) {
      continue;
    }
    for await (const [version, versionHandle] of imageHandle) {
      if (versionHandle.kind !== "directory" || !VERSION.test(version)) {
        continue;
      }
      const entry = await describeImage(image, version, versionHandle);
      if (entry) {
        repositoryBytes += entry.bytesOnDisk;
        images.push(entry);
      }
    }
  }
  return { images, repositoryBytes };
}

/** One version directory as the list reports it; null when it vanished meanwhile (a concurrent delete). */
async function describeImage(image, version, directory) {
  try {
    const metadata = parseJsonOrNull(await readText(directory, METADATA_FILE));
    const manifest = parseJsonOrNull(await readText(directory, MANIFEST_FILE));
    return {
      image,
      version,
      size: manifest && Number.isSafeInteger(manifest.size) ? manifest.size : 0,
      bytesOnDisk: await directoryBytes(directory),
      complete: !!(metadata && metadata.complete === true),
      format: metadata && Number.isSafeInteger(metadata.format) ? metadata.format : 0,
      engine: metadata && metadata.engine && typeof metadata.engine === "object" ? metadata.engine : null,
    };
  } catch (error) {
    if (error.code === "not-found") {
      return null;
    }
    throw error;
  }
}

async function deleteImage(image, version, user) {
  checkNames(image, version);
  await withImageLock(image, version, () => removeVersion(image, version, user), user);
}

/** Removes one version directory, then its image directory when it became empty. The caller holds the lock. */
async function removeVersion(image, version, user) {
  let root;
  let imageHandle;
  try {
    root = await imagesDirectory(false, user);
    imageHandle = await root.getDirectoryHandle(image);
    await imageHandle.removeEntry(version, { recursive: true });
  } catch (error) {
    if (error && (error.name === "NotFoundError" || error.code === "not-found")) {
      return;
    }
    throw opfsError(error, `${image}/${version}`);
  }
  try {
    await root.removeEntry(image); // not recursive: fails harmlessly when another version appeared meanwhile
  } catch (error) {
    if (!isGone(error)) {
      throw opfsError(error, image);
    }
  }
}

// --- import of an image pack the user brings (ADR 0003) -------------------------------------------
// A .x86pack is a zip without compression (method 0, "stored") holding manifest.json (format 1, the
// manifest of a download) and the chunks chunk-00000.bin, chunk-00001.bin, ... of the image: the
// directory an image recipe publishes, zipped as it is. Other entries (licences, sources) are
// ignored. Zip64 is read, so a pack may pass 4 GiB. The worker reads the File in slices: one chunk
// in memory at a time. "read-pack" answers the manifest text, which the C# side validates before
// anything is written (decision 169); "import" copies the chunks, each one hashed and compared to
// the manifest, into the version directory, and erases that directory on any failure or
// cancellation (no resume: the file is local, starting again is quick).

const PACK_MANIFEST = "manifest.json";
const PACK_MAX_ENTRIES = MAX_CHUNKS + 1024;
const PACK_MAX_DIRECTORY_BYTES = 64 * 1024 * 1024;
const ZIP_EOCD = 0x06054b50;
const ZIP64_LOCATOR = 0x07064b50;
const ZIP64_EOCD = 0x06064b50;
const ZIP_CENTRAL = 0x02014b50;
const ZIP_LOCAL = 0x04034b50;
const ZIP_EOCD_MAX_SEARCH = 22 + 65535;

const packError = (message) => new StorageError("pack-invalid", `the file is not an image pack: ${message}`);

function checkPackFile(file) {
  if (typeof Blob === "undefined" || !(file instanceof Blob)) {
    throw new StorageError("protocol", "read-pack and import need the File the user chose");
  }
}

/** Reads `length` bytes of the file at `offset`; a file that changed or vanished since it was chosen is reported as such. */
async function readSlice(file, offset, length) {
  if (offset < 0 || length < 0 || offset + length > file.size) {
    throw packError(`a range (${offset}, ${length} bytes) goes past the end of the file (${file.size} bytes)`);
  }
  try {
    return new Uint8Array(await file.slice(offset, offset + length).arrayBuffer());
  } catch (error) {
    throw new StorageError("pack-invalid", `the file can no longer be read (moved, changed or removed since it was chosen): ${error && error.message ? error.message : error}`);
  }
}

function view(bytes) {
  return new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
}

/** A 64-bit little-endian field as a safe integer; anything past 2^53 is refused. */
function uint64(dataView, at) {
  const value = dataView.getBigUint64(at, true);
  if (value > BigInt(Number.MAX_SAFE_INTEGER)) {
    throw packError("a zip64 field is too large");
  }
  return Number(value);
}

/** Where the central directory is and how many entries it has: the end record, or its zip64 form. */
async function readEndOfDirectory(file) {
  if (file.size < 22) {
    throw packError("too short to be a zip");
  }
  const tailLength = Math.min(file.size, ZIP_EOCD_MAX_SEARCH);
  const tailOffset = file.size - tailLength;
  const tail = await readSlice(file, tailOffset, tailLength);
  const tailView = view(tail);
  let at = -1;
  for (let index = tail.length - 22; index >= 0; index--) {
    if (tailView.getUint32(index, true) === ZIP_EOCD && index + 22 + tailView.getUint16(index + 20, true) === tail.length) {
      at = index;
      break;
    }
  }
  if (at < 0) {
    throw packError("no end of central directory (not a zip)");
  }
  if (tailView.getUint16(at + 4, true) !== 0 || tailView.getUint16(at + 6, true) !== 0) {
    throw packError("a zip split over several files");
  }
  let entries = tailView.getUint16(at + 10, true);
  let directorySize = tailView.getUint32(at + 12, true);
  let directoryOffset = tailView.getUint32(at + 16, true);
  if (entries === 0xffff || directorySize === 0xffffffff || directoryOffset === 0xffffffff) {
    const locatorAt = at - 20;
    if (locatorAt < 0 || tailView.getUint32(locatorAt, true) !== ZIP64_LOCATOR) {
      throw packError("a zip64 end record is announced but missing");
    }
    const recordOffset = uint64(tailView, locatorAt + 8);
    const record = view(await readSlice(file, recordOffset, 56));
    if (record.getUint32(0, true) !== ZIP64_EOCD) {
      throw packError("the zip64 end record is damaged");
    }
    entries = uint64(record, 32);
    directorySize = uint64(record, 40);
    directoryOffset = uint64(record, 48);
  }
  if (entries > PACK_MAX_ENTRIES || directorySize > PACK_MAX_DIRECTORY_BYTES) {
    throw packError(`a central directory of ${entries} entries and ${directorySize} bytes, more than accepted`);
  }
  return { entries, directorySize, directoryOffset };
}

/** The sizes and local offsets a zip64 extra field replaces, in the order of the specification. */
function readZip64Extra(directoryView, extraAt, extraLength, entry) {
  let at = extraAt;
  const end = extraAt + extraLength;
  while (at + 4 <= end) {
    const id = directoryView.getUint16(at, true);
    const length = directoryView.getUint16(at + 2, true);
    if (at + 4 + length > end) {
      throw packError("a damaged extra field");
    }
    if (id === 0x0001) {
      let field = at + 4;
      for (const key of ["size", "compressedSize", "localOffset"]) {
        if (entry[key] === 0xffffffff) {
          if (field + 8 > at + 4 + length) {
            throw packError("a zip64 field is missing");
          }
          entry[key] = uint64(directoryView, field);
          field += 8;
        }
      }
    }
    at += 4 + length;
  }
}

/**
 * The entries of a pack, by name: size and local header offset, each one checked to be stored
 * without compression or encryption and to lie inside the file.
 */
async function readPackDirectory(file) {
  checkPackFile(file);
  const { entries, directorySize, directoryOffset } = await readEndOfDirectory(file);
  const directory = await readSlice(file, directoryOffset, directorySize);
  const directoryView = view(directory);
  const decoder = new TextDecoder("utf-8", { fatal: true });
  const byName = new Map();
  let at = 0;
  for (let index = 0; index < entries; index++) {
    if (at + 46 > directory.length || directoryView.getUint32(at, true) !== ZIP_CENTRAL) {
      throw packError("the central directory is damaged");
    }
    const flags = directoryView.getUint16(at + 8, true);
    const method = directoryView.getUint16(at + 10, true);
    const entry = {
      crc32: directoryView.getUint32(at + 16, true),
      compressedSize: directoryView.getUint32(at + 20, true),
      size: directoryView.getUint32(at + 24, true),
      localOffset: directoryView.getUint32(at + 42, true),
    };
    const nameLength = directoryView.getUint16(at + 28, true);
    const extraLength = directoryView.getUint16(at + 30, true);
    const commentLength = directoryView.getUint16(at + 32, true);
    const nameAt = at + 46;
    if (nameAt + nameLength + extraLength + commentLength > directory.length) {
      throw packError("the central directory is damaged");
    }
    let name;
    try {
      name = decoder.decode(directory.subarray(nameAt, nameAt + nameLength));
    } catch (error) {
      throw packError("an entry name is not UTF-8");
    }
    readZip64Extra(directoryView, nameAt + nameLength, extraLength, entry);
    at = nameAt + nameLength + extraLength + commentLength;
    if (name.endsWith("/")) {
      continue; // a directory entry
    }
    if (flags & 0x0001) {
      throw packError(`${name} is encrypted`);
    }
    if (method !== 0 || entry.compressedSize !== entry.size) {
      throw packError(`${name} is compressed; a pack stores its entries without compression (zip -0)`);
    }
    if (entry.localOffset + 30 + entry.size > file.size) {
      throw packError(`${name} goes past the end of the file`);
    }
    if (byName.has(name)) {
      throw packError(`${name} appears twice`);
    }
    byName.set(name, entry);
  }
  return byName;
}

/** Where the bytes of an entry start: after its local header, whose name and extra lengths may differ from the central ones. */
async function entryDataOffset(file, name, entry) {
  const local = view(await readSlice(file, entry.localOffset, 30));
  if (local.getUint32(0, true) !== ZIP_LOCAL) {
    throw packError(`the local header of ${name} is damaged`);
  }
  const start = entry.localOffset + 30 + local.getUint16(26, true) + local.getUint16(28, true);
  if (start + entry.size > file.size) {
    throw packError(`${name} goes past the end of the file`);
  }
  return start;
}

let crcTable = null;

/** The CRC-32 of the zip format, for the manifest (the chunks have their SHA-256). */
function crc32(bytes) {
  if (!crcTable) {
    crcTable = new Uint32Array(256);
    for (let n = 0; n < 256; n++) {
      let c = n;
      for (let k = 0; k < 8; k++) {
        c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
      }
      crcTable[n] = c >>> 0;
    }
  }
  let crc = 0xffffffff;
  for (let index = 0; index < bytes.length; index++) {
    crc = crcTable[(crc ^ bytes[index]) & 0xff] ^ (crc >>> 8);
  }
  return (crc ^ 0xffffffff) >>> 0;
}

/** The manifest text of a pack, its CRC-32 checked; the C# side validates its content. */
async function readPackManifestText(file, byName) {
  const entry = byName.get(PACK_MANIFEST);
  if (!entry) {
    throw packError(`no ${PACK_MANIFEST}`);
  }
  if (entry.size > MAX_MANIFEST_BYTES) {
    throw packError(`${PACK_MANIFEST} is ${entry.size} bytes, more than the ${MAX_MANIFEST_BYTES} accepted`);
  }
  const bytes = await readSlice(file, await entryDataOffset(file, PACK_MANIFEST, entry), entry.size);
  if (crc32(bytes) !== entry.crc32) {
    throw packError(`${PACK_MANIFEST} is damaged (its CRC-32 does not match)`);
  }
  try {
    return new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(bytes);
  } catch (error) {
    throw new StorageError("manifest-invalid", `${PACK_MANIFEST} is not UTF-8: ${error.message}`);
  }
}

async function readPackManifest(file) {
  return readPackManifestText(file, await readPackDirectory(file));
}

function validateImportCommand(command) {
  checkNames(command.image, command.version);
  if (command.user !== undefined && command.user !== null) {
    checkUser(command.user);
  }
  if (typeof command.metadata !== "string" || command.metadata.length > MAX_TEXT_BYTES) {
    throw new StorageError("protocol", "import needs a manifest and a metadata text");
  }
  checkPackFile(command.file);
  const manifest = parseManifestText(command.manifest);
  if (manifest.image !== command.image || manifest.version !== command.version) {
    throw new StorageError("protocol", "the manifest does not describe the image of the command");
  }
  return manifest;
}

/** Copies the chunks of a pack into a fresh version directory; see the section comment. */
class PackImport {
  constructor(id, command, manifest, directory, controller) {
    this.id = id;
    this.command = command;
    this.manifest = manifest;
    this.directory = directory;
    this.controller = controller;
    this.payload = null;
    this.bytesVerified = 0;
    this.chunksVerified = 0;
    this.startedAt = performance.now();
    this.lastProgress = 0;
  }

  progress(force) {
    const now = performance.now();
    if (!force && now - this.lastProgress < PROGRESS_INTERVAL_MS) {
      return;
    }
    this.lastProgress = now;
    const seconds = Math.max(0.1, (now - this.startedAt) / 1000);
    send({
      type: "progress",
      id: this.id,
      bytesVerified: this.bytesVerified,
      bytesTotal: this.manifest.size,
      chunksVerified: this.chunksVerified,
      chunksTotal: this.manifest.chunks.length,
      bytesPerSecond: Math.round(this.bytesVerified / seconds),
    });
  }

  throwIfCancelled() {
    if (this.controller.signal.aborted) {
      throw cancelled();
    }
  }

  /** Every chunk entry the manifest needs, with the right size, found before anything is written. */
  async locateChunks(byName) {
    const file = this.command.file;
    const offsets = [];
    for (let index = 0; index < this.manifest.chunks.length; index++) {
      const name = chunkFileName(index);
      const entry = byName.get(name);
      if (!entry) {
        throw packError(`${name} is missing`);
      }
      const length = chunkLength(this.manifest, index);
      if (entry.size !== length) {
        throw packError(`${name} is ${entry.size} bytes; the manifest gives ${length}`);
      }
      offsets.push(await entryDataOffset(file, name, entry));
      this.throwIfCancelled();
    }
    return offsets;
  }

  async run(offsets, manifestSha256) {
    const { directory, manifest, command } = this;
    await writeText(directory, MANIFEST_FILE, command.manifest);
    await writeText(directory, METADATA_FILE, command.metadata);
    this.payload = await WritableFile.open(directory, PAYLOAD_FILE);
    this.payload.truncate(manifest.size);
    this.progress(true);
    for (let index = 0; index < manifest.chunks.length; index++) {
      this.throwIfCancelled();
      const length = chunkLength(manifest, index);
      const bytes = await readSlice(command.file, offsets[index], length);
      const actual = await sha256(bytes);
      if (actual !== manifest.chunks[index].sha256) {
        throw new StorageError("chunk-integrity", `${chunkFileName(index)} hashes to ${actual}, not to ${manifest.chunks[index].sha256}: the file is altered or damaged, the import is refused`);
      }
      this.throwIfCancelled();
      this.payload.write(bytes, index * manifest.chunkSize);
      this.bytesVerified += length;
      this.chunksVerified++;
      this.progress(false);
    }
    const payload = this.payload;
    this.payload = null;
    payload.close();
    // The same files a complete download leaves: the state names every chunk verified, so
    // read-manifest checks the manifest and a later download of that version finds it complete.
    const verified = manifest.chunks.map((chunk, index) => index);
    await writeText(directory, STATE_FILES[1], JSON.stringify({ format: STATE_FORMAT, manifestSha256, seq: 1, verified }));
    const metadata = parseJsonOrNull(command.metadata) || {};
    metadata.complete = true;
    await writeText(directory, METADATA_FILE, JSON.stringify(metadata));
    this.progress(true);
  }

  close() {
    const payload = this.payload;
    this.payload = null;
    if (payload) {
      try {
        payload.close();
      } catch (error) {
        // The directory is erased next: a failed last flush loses nothing.
      }
    }
  }
}

async function importPack(id, command) {
  const controller = new AbortController();
  cancellable.set(id, controller); // before the first await, so an early cancel is not lost
  try {
    const manifest = validateImportCommand(command);
    const manifestSha256 = await sha256(new TextEncoder().encode(command.manifest));
    const byName = await readPackDirectory(command.file);
    if ((await readPackManifestText(command.file, byName)) !== command.manifest) {
      throw packError(`${PACK_MANIFEST} is not the manifest that was checked (the file changed)`);
    }
    await withImageLock(command.image, command.version, async () => {
      // A previous version directory (an import cut by a reload, an older copy) is replaced whole.
      await removeVersion(command.image, command.version, command.user);
      const directory = await imageDirectory(command.image, command.version, true, command.user);
      const job = new PackImport(id, command, manifest, directory, controller);
      let succeeded = false;
      try {
        const offsets = await job.locateChunks(byName);
        await job.run(offsets, manifestSha256);
        succeeded = true;
      } finally {
        job.close();
        if (!succeeded) {
          await removeVersion(command.image, command.version, command.user).catch(() => {});
        }
      }
      send({ type: "done", id, bytesOnDisk: await directoryBytes(directory) });
    }, command.user);
  } finally {
    cancellable.delete(id);
  }
}

// --- the state of each user (work item 8, decision 287 A) -----------------------------------------
// osx86/users/<user>/<name>.json: the VM registry and the network documents of one user, next to the
// disks. <user> is the stable identifier Kazo gives (32 hexadecimal digits); the C# code passes the
// user it acts for, and this worker accepts nothing else than such a directory and a plain .json name.

const MAX_USER_FILE_BYTES = 4 * 1024 * 1024;

function checkUserFile(user, name) {
  checkUser(user);
  if (typeof name !== "string" || name.length > MAX_NAME || !/^[a-z][a-z0-9-]*\.json$/.test(name)) {
    throw new StorageError("protocol", "invalid user file name");
  }
}

const userFileLock = (user, name) => `osx86:user:${user}/${name}`;

// A write is journaled: the whole text goes to <name>.tmp first, then to <name>, then the .tmp is
// removed. A write cut anywhere (quota, worker or page killed) leaves either the old <name> intact
// or a complete .tmp; a read prefers a <name> that is a whole JSON document, else the .tmp. Every
// writer of these files is this worker, under the lock of the file.
const JOURNAL_SUFFIX = ".tmp";

const isJson = (text) => {
  try {
    JSON.parse(text);
    return true;
  } catch {
    return false;
  }
};

/** The text of a file, or null when it does not exist. */
async function readSmallFile(directory, name, context) {
  let file;
  try {
    file = await (await directory.getFileHandle(name)).getFile();
  } catch (error) {
    if (error && error.name === "NotFoundError") {
      return null;
    }
    throw opfsError(error, context);
  }
  if (file.size > MAX_USER_FILE_BYTES) {
    throw new StorageError("write-failed", `${context} is ${file.size} bytes, more than the ${MAX_USER_FILE_BYTES} accepted`);
  }
  return file.text();
}

/** Writes a whole file, checking that every byte was written. */
function writeWholeFile(directory, name, bytes) {
  return withSyncHandle(directory, name, true, (handle) => {
    handle.truncate(0);
    const written = handle.write(bytes, { at: 0 });
    if (written !== bytes.length) {
      throw new StorageError("write-failed", `${name}: ${written} of ${bytes.length} bytes written`);
    }
    handle.flush();
  });
}

/** The text of a file of a user, or null when the user or the file does not exist yet. */
async function readUserFile(user, name) {
  checkUserFile(user, name);
  let directory;
  try {
    directory = await getDirectory([ROOT, USERS, user], false);
  } catch (error) {
    if (error.code === "not-found") {
      return null;
    }
    throw error;
  }
  const context = `${USERS}/${user}/${name}`;
  return withNamedLock(userFileLock(user, name), `${context}: another operation holds the lock`, async () => {
    const text = await readSmallFile(directory, name, context);
    if (text !== null && isJson(text)) {
      return text;
    }
    // A write was cut while it replaced <name>: its journal holds the whole new text.
    const journal = await readSmallFile(directory, name + JOURNAL_SUFFIX, context + JOURNAL_SUFFIX);
    if (journal !== null && isJson(journal)) {
      return journal;
    }
    return text; // null, or a damaged document the C# code reports as such
  });
}

/** Replaces a file of a user (a JSON document), creating its directory; journaled, see above. */
async function writeUserFile(user, name, text) {
  checkUserFile(user, name);
  if (typeof text !== "string" || !isJson(text)) {
    throw new StorageError("protocol", "a user file is a whole JSON document");
  }
  const bytes = new TextEncoder().encode(text);
  if (bytes.length > MAX_USER_FILE_BYTES) {
    throw new StorageError("write-failed", `${name} would be ${bytes.length} bytes, more than the ${MAX_USER_FILE_BYTES} accepted`);
  }
  const directory = await getDirectory([ROOT, USERS, user], true);
  await withNamedLock(userFileLock(user, name), `${USERS}/${user}/${name}: another operation holds the lock`, async () => {
    await writeWholeFile(directory, name + JOURNAL_SUFFIX, bytes);
    await writeWholeFile(directory, name, bytes);
    await removeIfPresent(directory, name + JOURNAL_SUFFIX);
  });
}

// --- ADR 0250 of Kazo: the marker and the bytes of the feature (work item 8) ----------------------

const MARKER_FILE = ".kazoos-marker";
const MAX_MARKER_BYTES = 1024;

/** Writes the marker Kazo checks at each boot, osx86/.kazoos-marker, replacing any previous one. */
async function writeMarker(text) {
  if (typeof text !== "string" || text.length === 0 || text.length > MAX_MARKER_BYTES) {
    throw new StorageError("protocol", "invalid marker text");
  }
  const directory = await getDirectory([ROOT], true);
  let access;
  try {
    const handle = await directory.getFileHandle(MARKER_FILE, { create: true });
    access = await handle.createSyncAccessHandle();
    const bytes = new TextEncoder().encode(text);
    access.truncate(0);
    access.write(bytes, { at: 0 });
    access.flush();
  } catch (error) {
    throw opfsError(error, `${ROOT}/${MARKER_FILE}`);
  } finally {
    if (access) {
      access.close();
    }
  }
}

/** The bytes of every file under osx86/; a file a running engine holds is left out (it reports itself). */
async function treeBytes(directory) {
  let total = 0;
  for await (const [, handle] of directory) {
    if (handle.kind === "directory") {
      total += await treeBytes(handle);
      continue;
    }
    try {
      total += (await handle.getFile()).size;
    } catch (error) {
      if (!error || error.name !== "NoModificationAllowedError") {
        throw opfsError(error, handle.name);
      }
    }
  }
  return total;
}

async function featureBytes() {
  try {
    return await treeBytes(await getDirectory([ROOT], false));
  } catch (error) {
    if (error.code === "not-found") {
      return 0;
    }
    throw error;
  }
}

async function estimate() {
  const { repositoryBytes } = await listImages();
  let usage = 0;
  let quota = 0;
  if (navigator.storage && typeof navigator.storage.estimate === "function") {
    const result = await navigator.storage.estimate();
    usage = Number(result.usage) || 0;
    quota = Number(result.quota) || 0;
  }
  return { usage, quota, repositoryBytes, featureBytes: await featureBytes() };
}

/** The local manifest copy, pinned to the hash the resume state recorded when the download accepted it. */
async function readManifest(image, version, user) {
  const directory = await imageDirectory(image, version, false, user);
  const text = await readText(directory, MANIFEST_FILE);
  if (text === null) {
    throw new StorageError("not-found", `${image} ${version}: no manifest in the repository`);
  }
  if (text.length > MAX_MANIFEST_BYTES) {
    throw new StorageError("manifest-invalid", `${image} ${version}: the stored manifest is too large`);
  }
  const state = await readStoredState(directory);
  if (state && state.manifestSha256 !== (await sha256(new TextEncoder().encode(text)))) {
    throw new StorageError("manifest-integrity", `${image} ${version}: the stored manifest is not the one the download verified`);
  }
  return text;
}

async function verify(id, command) {
  checkNames(command.image, command.version);
  const manifest = parseManifestText(command.manifest);
  const controller = new AbortController();
  cancellable.set(id, controller);
  try {
    return await withImageLock(command.image, command.version, async () => {
      const directory = await imageDirectory(command.image, command.version, false, command.user);
      return withSyncHandle(directory, PAYLOAD_FILE, false, async (handle) => {
        const buffer = new Uint8Array(Math.min(manifest.chunkSize, manifest.size));
        const bad = [];
        let lastProgress = 0;
        let bytesVerified = 0;
        const report = () => send({ type: "progress", id, bytesVerified, bytesTotal: manifest.size, chunksVerified: manifest.chunks.length - bad.length, chunksTotal: manifest.chunks.length, bytesPerSecond: 0 });
        for (let index = 0; index < manifest.chunks.length; index++) {
          if (controller.signal.aborted) {
            throw cancelled();
          }
          const length = chunkLength(manifest, index);
          const target = buffer.subarray(0, length);
          const read = handle.read(target, { at: index * manifest.chunkSize });
          if (read !== length || (await sha256(target)) !== manifest.chunks[index].sha256) {
            bad.push(index);
          } else {
            bytesVerified += length;
          }
          if (performance.now() - lastProgress > PROGRESS_INTERVAL_MS) {
            lastProgress = performance.now();
            report();
          }
        }
        report();
        return { chunksTotal: manifest.chunks.length, bad };
      });
    }, command.user);
  } finally {
    cancellable.delete(id);
  }
}

// --- dispatch --------------------------------------------------------------------------------------

async function handle(message) {
  const id = message.id;
  switch (message.type) {
    case "fetch-manifest":
      await fetchManifest(id, message.url, message.sha256);
      break;
    case "read-state":
      await readState(id, message.image, message.version, message.user);
      break;
    case "download":
      await download(id, message); // answers "done" itself once the metadata is marked complete
      break;
    case "cancel": {
      const controller = cancellable.get(message.target);
      if (controller) {
        controller.abort();
      }
      break;
    }
    case "list": {
      const { images, repositoryBytes } = await listImages(message.user);
      send({ type: "images", id, images, repositoryBytes });
      break;
    }
    case "delete":
      await deleteImage(message.image, message.version, message.user);
      send({ type: "done", id });
      break;
    case "list-layers":
      send({ type: "layers", id, layers: await listLayers(message.set) });
      break;
    case "delete-layers":
      await deleteLayers(message.set);
      send({ type: "done", id });
      break;
    case "create-data-disk":
      send({ type: "disk", id, ...(await createDataDisk(message)) });
      break;
    case "estimate":
      send({ type: "estimate", id, ...(await estimate()) });
      break;
    case "write-marker":
      await writeMarker(message.text);
      send({ type: "done", id });
      break;
    case "read-user-file":
      send({ type: "text", id, text: await readUserFile(message.user, message.name) });
      break;
    case "write-user-file":
      await writeUserFile(message.user, message.name, message.text);
      send({ type: "done", id });
      break;
    case "read-manifest":
      send({ type: "manifest", id, text: await readManifest(message.image, message.version, message.user) });
      break;
    case "verify":
      send({ type: "verified", id, ...(await verify(id, message)) });
      break;
    case "read-pack":
      send({ type: "manifest", id, text: await readPackManifest(message.file) });
      break;
    case "import":
      await importPack(id, message); // answers "done" itself once the metadata is marked complete
      break;
    default:
      throw new StorageError("protocol", `unknown message type ${message.type}`);
  }
}

onmessage = async (event) => {
  let message;
  // A command that carries a file (ADR 0003: read-pack, import) comes as {command, file}: the File
  // itself, never its bytes, so a pack of gigabytes is read in slices here.
  const data = event.data;
  const file = data && typeof data === "object" && typeof data.command === "string" ? data.file : undefined;
  try {
    message = JSON.parse(String(file === undefined ? data : data.command));
  } catch (error) {
    fail(undefined, new StorageError("protocol", `not a JSON message: ${error.message}`));
    return;
  }
  if (!message || typeof message.type !== "string" || !Number.isSafeInteger(message.id)) {
    fail(undefined, new StorageError("protocol", "message without a type or an id"));
    return;
  }
  message.file = file; // only from the structured message: a JSON command never names a file
  try {
    await handle(message);
  } catch (error) {
    fail(message.id, error);
  }
};

self.onunhandledrejection = (event) => {
  event.preventDefault();
  fail(undefined, event.reason);
};

send({ type: "ready", opfs: opfsAvailable(), locks: locksAvailable() });
