// Os-x86 unkernel host: the main-thread side of the unkernel engine (Kazo Droid work item 2, ADR 0005).
//
// Imported by the C# side (JsEngineWorkerChannel, through JsEngineFactory.UnkernelModulePath) as
// ./_content/OsX86.Feature/engine/unkernel-host.js, like v86-host.js for v86. createHost() starts
// the module worker that runs unkernel (unkernel-worker.js) and relays messages both ways without
// looking at them: the C# side and the worker speak the JSON protocol described at the top of
// unkernel-worker.js. The vendored SDK and kernels are ../unkernel/ next to this module
// (wwwroot/unkernel/VENDOR.json says where they come from).

/**
 * @typedef {Object} DotNetCallback
 * @property {(method: string, ...args: any[]) => Promise<any>} invokeMethodAsync
 */

/** The kernels the Feature vendors, by variant (ADR 0001 §8). */
const KERNELS = { default: "default.wasm", android: "android.wasm" };

/**
 * Starts the engine worker.
 * @param {DotNetCallback} callback  Receives every worker message as `OnWorkerMessage(json)`.
 * @param {{ workerUrl?: string, unkernelUrl?: string }} [options]  Overrides for tests; by default
 *   the worker is ./unkernel-worker.js and unkernel is ../unkernel/ next to this module.
 */
export function createHost(callback, options) {
  return new UnkernelHost(callback, options || {});
}

function sameOrigin(url, name) {
  if (url.origin !== new URL(import.meta.url).origin) {
    throw new Error(`${name} must be served from the origin of the engine module`);
  }
  return url;
}

class UnkernelHost {
  constructor(callback, options) {
    const base = import.meta.url;
    const unkernel = sameOrigin(new URL(options.unkernelUrl || "../unkernel/", base), "unkernelUrl").href;
    const workerUrl = sameOrigin(new URL(options.workerUrl || "./unkernel-worker.js", base), "workerUrl");
    this.callback = callback;
    this.worker = new Worker(workerUrl, { type: "module", name: "os-x86-unkernel" });
    this.worker.onmessage = (event) => this.deliver(event.data);
    this.worker.onerror = (event) => {
      const message = event && event.message ? event.message : "worker error";
      this.deliver(JSON.stringify({ type: "error", code: "worker-error", message, fatal: true }));
    };
    const kernels = {};
    for (const [variant, file] of Object.entries(KERNELS)) {
      kernels[variant] = unkernel + file;
    }
    this.worker.postMessage({ type: "init", unkernel: { sdkUrl: unkernel + "web.mjs", kernels } });
  }

  /** Forwards a protocol message (a JSON string built by the C# side) to the worker. */
  post(json) {
    this.worker.postMessage(json);
  }

  /** The screen of an unkernel guest comes with work item 5: the canvas stays with the page. */
  attachCanvas(canvas) {
    if (!canvas) {
      throw new Error("attachCanvas expects a canvas element");
    }
  }

  detachCanvas() {}

  /** Kills the worker and its kernel at once (no clean stop; send the stop message first). */
  dispose() {
    this.worker.terminate();
  }

  deliver(json) {
    try {
      const result = this.callback.invokeMethodAsync("OnWorkerMessage", json);
      if (result && typeof result.catch === "function") {
        result.catch((error) => console.error("Os-x86 unkernel: the host rejected a worker message", error));
      }
    } catch (error) {
      console.error("Os-x86 unkernel: the host callback threw", error);
    }
  }
}
