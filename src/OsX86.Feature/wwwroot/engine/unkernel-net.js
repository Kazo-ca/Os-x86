// Os-x86 network backend of an unkernel guest (ADR 0004, work item 4 of the Android plan). unkernel
// keeps the guest's own TCP/IP stack and asks a "NetBackend" for each lookup and connection
// (connect, lookup, udp: unkernel's js/core/net.ts). This backend runs in the unkernel worker and
// sends every request to the C# side (RelayNetworkBridge over RelayNetworkBackend), which decides it
// with the rules, the permission window and the limits of the user, opens it through the relay of
// Kazo with the VM's identity, and writes the journal. No Wisp server, no fetch, no socket here.
//
// Protocol: plain objects; the worker passes them to the C# side as JSON strings (and back). Bytes
// are base64.
//
//   worker -> host
//     {type:"net-lookup", id, name}                 the guest's DNS asks for a name (A record)
//     {type:"net-connect", id, host, port}          a TCP connection (host: what lookup gave, or an IPv4)
//     {type:"net-data", id, data:<base64>}          bytes the guest sent
//     {type:"net-end", id}                          the guest finished sending (its FIN)
//     {type:"net-destroy", id}                      the guest aborted: no event follows
//     {type:"net-pause", id} {type:"net-resume", id}  stop or restart the bytes towards the guest
//     {type:"net-udp", host, port}                  a datagram flow: refused (ADR 0004 §5), journaled
//   host -> worker
//     {type:"net-lookup", id, addresses:[...]} | {type:"net-lookup", id, error:"ENOTFOUND"|"ESERVFAIL"}
//     {type:"net-open", id}                         allowed and opened by the relay
//     {type:"net-data", id, data:<base64>}          bytes for the guest
//     {type:"net-end", id}                          the destination finished sending
//     {type:"net-drain", id, bytes}                 the relay took these bytes ("buffered" goes down)
//     {type:"net-close", id, error}                 last message of a connection; error null when clean
//
// Usage in the worker (work item 2):
//   const net = relayBackend((message) => postToHost(JSON.stringify(message)));
//   ... net.backend is the NetBackend given to unkernel's NetStack;
//   ... every message of the host whose type starts with "net-" goes to net.receive(message).

const DATA_CHUNK = 256 * 1024; // the C# side accepts 1 MiB per message: stay well below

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

function codedError(message, code) {
  const error = new Error(message);
  if (code) {
    error.code = code;
  }
  return error;
}

/**
 * The NetBackend of an unkernel guest, carried to the C# side.
 * @param {(message: object) => void} post  sends one message to the C# side, in order
 * @returns {{backend: object, receive: (message: object) => boolean}}
 */
export function relayBackend(post) {
  let nextId = 1;
  let closed = false;
  const connections = new Map();
  const lookups = new Map();

  function connect(addr, events) {
    const id = nextId++;
    const connection = { events, buffered: 0, done: false, ended: false };
    if (closed) {
      connection.done = true;
      queueMicrotask(() => events.onClose(codedError("the VM's network is closed", "ENETDOWN")));
    } else {
      connections.set(id, connection);
      post({ type: "net-connect", id, host: String(addr.host), port: addr.port | 0 });
    }

    return {
      write(data) {
        if (connection.done || !data || data.length === 0) {
          return;
        }
        for (let offset = 0; offset < data.length; offset += DATA_CHUNK) {
          const chunk = data.subarray(offset, Math.min(offset + DATA_CHUNK, data.length));
          connection.buffered += chunk.length;
          post({ type: "net-data", id, data: toBase64(chunk) });
        }
      },
      end() {
        if (!connection.done && !connection.ended) {
          connection.ended = true;
          post({ type: "net-end", id });
        }
      },
      destroy() {
        if (connection.done) {
          return;
        }
        connection.done = true;
        connections.delete(id);
        post({ type: "net-destroy", id });
      },
      pause() {
        if (!connection.done) {
          post({ type: "net-pause", id });
        }
      },
      resume() {
        if (!connection.done) {
          post({ type: "net-resume", id });
        }
      },
      get buffered() {
        return connection.buffered;
      },
    };
  }

  function udp(addr, events) {
    // UDP never leaves (ADR 0004 §5); DNS does not come here (NetStack answers it with lookup()).
    // The host journals the attempt; the guest gets ICMP port unreachable.
    if (!closed) {
      post({ type: "net-udp", host: String(addr.host), port: addr.port | 0 });
    }
    events.onClose(codedError("UDP does not leave an Os-x86 VM", "ECONNREFUSED"));
    return { send() {}, close() {} };
  }

  function lookup(name) {
    if (closed) {
      return Promise.reject(codedError("the VM's network is closed", "ESERVFAIL"));
    }
    return new Promise((resolve, reject) => {
      const id = nextId++;
      lookups.set(id, { resolve, reject });
      post({ type: "net-lookup", id, name: String(name) });
    });
  }

  function close() {
    if (closed) {
      return;
    }
    closed = true;
    for (const [id, connection] of connections) {
      connection.done = true;
      connections.delete(id);
      connection.events.onClose(codedError("the VM's network is closed", "ENETDOWN"));
    }
    for (const [id, pending] of lookups) {
      lookups.delete(id);
      pending.reject(codedError("the VM's network is closed", "ESERVFAIL"));
    }
  }

  /** A message of the C# side; false when it is not one of this backend's. */
  function receive(message) {
    if (!message || typeof message.type !== "string" || !message.type.startsWith("net-")) {
      return false;
    }

    if (message.type === "net-lookup") {
      const pending = lookups.get(message.id);
      if (pending) {
        lookups.delete(message.id);
        if (Array.isArray(message.addresses)) {
          pending.resolve(message.addresses.filter((address) => typeof address === "string"));
        } else {
          pending.reject(codedError(`lookup failed: ${message.error}`, message.error === "ENOTFOUND" ? "ENOTFOUND" : "ESERVFAIL"));
        }
      }
      return true;
    }

    const connection = connections.get(message.id);
    if (!connection) {
      return true; // a connection the guest already destroyed
    }

    switch (message.type) {
      case "net-open":
        connection.events.onConnect();
        break;
      case "net-data":
        if (typeof message.data === "string") {
          connection.events.onData(fromBase64(message.data));
        }
        break;
      case "net-end":
        connection.events.onEnd();
        break;
      case "net-drain":
        connection.buffered = Math.max(0, connection.buffered - (message.bytes | 0));
        connection.events.onDrain();
        break;
      case "net-close":
        connection.done = true;
        connections.delete(message.id);
        connection.events.onClose(message.error ? codedError(String(message.error), "ECONNREFUSED") : null);
        break;
      default:
        break;
    }
    return true;
  }

  return { backend: { connect, udp, lookup, close }, receive };
}
