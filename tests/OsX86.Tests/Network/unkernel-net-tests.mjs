// Unit tests of the network backend of an unkernel guest (src/OsX86.Feature/wwwroot/engine/unkernel-net.js,
// ADR 0004 of Os-x86), run by Node from UnkernelNetScriptTests.cs (category unit). The C# side is
// replaced by a list of the messages the backend posts and the answers the test gives it.
//
//   node unkernel-net-tests.mjs <repository root>
//
// Prints "ok <name>" or "not ok <name>: <error>" per test and exits 1 when one fails.

import assert from "node:assert/strict";
import path from "node:path";
import { pathToFileURL } from "node:url";

const repository = process.argv[2];
if (!repository) {
  console.error("usage: node unkernel-net-tests.mjs <repository root>");
  process.exit(2);
}

const { relayBackend } = await import(pathToFileURL(path.join(repository, "src", "OsX86.Feature", "wwwroot", "engine", "unkernel-net.js")).href);

function rig() {
  const posted = [];
  const net = relayBackend((message) => posted.push(JSON.parse(JSON.stringify(message))));
  return { posted, net };
}

function recorder() {
  const events = [];
  return {
    events,
    handlers: {
      onConnect: () => events.push(["connect"]),
      onData: (data) => events.push(["data", Buffer.from(data).toString("latin1")]),
      onEnd: () => events.push(["end"]),
      onDrain: () => events.push(["drain"]),
      onClose: (error) => events.push(["close", error ? error.code : null]),
    },
  };
}

const b64 = (text) => Buffer.from(text, "latin1").toString("base64");
const tests = [];
const test = (name, body) => tests.push({ name, body });

test("a lookup is answered by the host, a not found name rejects with ENOTFOUND", async () => {
  const { posted, net } = rig();
  const found = net.backend.lookup("example.test");
  const missing = net.backend.lookup("bad_name");
  assert.deepEqual(posted, [
    { type: "net-lookup", id: 1, name: "example.test" },
    { type: "net-lookup", id: 2, name: "bad_name" },
  ]);
  assert.equal(net.receive({ type: "net-lookup", id: 1, addresses: ["198.18.0.1", 7] }), true);
  net.receive({ type: "net-lookup", id: 2, error: "ENOTFOUND" });
  assert.deepEqual(await found, ["198.18.0.1"]);
  await assert.rejects(missing, (error) => error.code === "ENOTFOUND");
});

test("a lookup the host cannot answer is a SERVFAIL", async () => {
  const { net } = rig();
  const pending = net.backend.lookup("example.test");
  net.receive({ type: "net-lookup", id: 1, error: "ESERVFAIL" });
  await assert.rejects(pending, (error) => error.code === "ESERVFAIL");
});

test("a connection carries its bytes both ways, its ends and its drain", () => {
  const { posted, net } = rig();
  const { events, handlers } = recorder();
  const connection = net.backend.connect({ host: "198.18.0.1", port: 80 }, handlers);
  connection.write(new Uint8Array(Buffer.from("GET / HTTP/1.0\r\n\r\n", "latin1")));
  assert.equal(connection.buffered, 18);
  connection.end();
  connection.end(); // once
  assert.deepEqual(posted, [
    { type: "net-connect", id: 1, host: "198.18.0.1", port: 80 },
    { type: "net-data", id: 1, data: b64("GET / HTTP/1.0\r\n\r\n") },
    { type: "net-end", id: 1 },
  ]);

  net.receive({ type: "net-open", id: 1 });
  net.receive({ type: "net-drain", id: 1, bytes: 18 });
  net.receive({ type: "net-data", id: 1, data: b64("HTTP/1.0 200 OK\r\n") });
  net.receive({ type: "net-end", id: 1 });
  net.receive({ type: "net-close", id: 1, error: null });
  net.receive({ type: "net-data", id: 1, data: b64("late") }); // after the close: nothing
  assert.equal(connection.buffered, 0);
  assert.deepEqual(events, [["connect"], ["drain"], ["data", "HTTP/1.0 200 OK\r\n"], ["end"], ["close", null]]);
});

test("a refused connection closes with an error and a big write is cut in chunks", () => {
  const { posted, net } = rig();
  const { events, handlers } = recorder();
  const connection = net.backend.connect({ host: "203.0.113.9", port: 443 }, handlers);
  connection.write(new Uint8Array(600 * 1024));
  assert.equal(posted.filter((message) => message.type === "net-data").length, 3);
  net.receive({ type: "net-close", id: 1, error: "The connection to 203.0.113.9:443 was refused (prompt)." });
  assert.deepEqual(events, [["close", "ECONNREFUSED"]]);
  connection.write(new Uint8Array(4)); // closed: nothing posted
  assert.equal(posted.length, 4);
});

test("destroy, pause and resume are posted; no event follows a destroy", () => {
  const { posted, net } = rig();
  const { events, handlers } = recorder();
  const connection = net.backend.connect({ host: "203.0.113.9", port: 80 }, handlers);
  connection.pause();
  connection.resume();
  connection.destroy();
  connection.destroy();
  connection.pause();
  net.receive({ type: "net-open", id: 1 });
  assert.deepEqual(posted.map((message) => message.type), ["net-connect", "net-pause", "net-resume", "net-destroy"]);
  assert.deepEqual(events, []);
});

test("UDP is refused at once with ECONNREFUSED and reported to the host", () => {
  const { posted, net } = rig();
  const { events, handlers } = recorder();
  const socket = net.backend.udp({ host: "198.18.0.1", port: 123 }, handlers);
  socket.send(new Uint8Array(4));
  socket.close();
  assert.deepEqual(posted, [{ type: "net-udp", host: "198.18.0.1", port: 123 }]);
  assert.deepEqual(events, [["close", "ECONNREFUSED"]]);
});

test("close ends every connection and lookup, and nothing new goes out", async () => {
  const { posted, net } = rig();
  const { events, handlers } = recorder();
  net.backend.connect({ host: "203.0.113.9", port: 80 }, handlers);
  const pending = net.backend.lookup("example.test");
  net.backend.close();
  await assert.rejects(pending, (error) => error.code === "ESERVFAIL");
  await assert.rejects(net.backend.lookup("other.test"), (error) => error.code === "ESERVFAIL");
  const late = recorder();
  net.backend.connect({ host: "203.0.113.9", port: 80 }, late.handlers);
  await new Promise((resolve) => setTimeout(resolve, 0));
  assert.deepEqual(events, [["close", "ENETDOWN"]]);
  assert.deepEqual(late.events, [["close", "ENETDOWN"]]);
  assert.equal(posted.length, 2);
});

test("messages that are not the backend's are left to the worker", () => {
  const { net } = rig();
  assert.equal(net.receive({ type: "state" }), false);
  assert.equal(net.receive(null), false);
  assert.equal(net.receive({ type: "net-open", id: 99 }), true); // unknown id: ignored
});

let failed = 0;
for (const { name, body } of tests) {
  try {
    await body();
    console.log(`ok ${name}`);
  } catch (error) {
    failed++;
    console.log(`not ok ${name}: ${error && error.stack ? error.stack : error}`);
  }
}
console.log(`${tests.length - failed} passed, ${failed} failed`);
process.exit(failed === 0 ? 0 : 1);
