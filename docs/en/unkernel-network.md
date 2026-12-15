> [Version française](../fr/reseau-unkernel.md)

# The network of unkernel guests (work item 4 of the Android plan)

This document describes how an unkernel guest (Linux in wasm, the Android of Kazo Droid) reaches the network. The decision is [ADR 0004](adr/0004-unkernel-guest-network.md); the network of v86 VMs is described in [`network.md`](network.md).

## What it does

unkernel keeps the guest's TCP/IP stack and asks a "network backend" for every name lookup and every connection. Os-x86 provides that backend: every request goes through the same gateway as v86 VMs (identity per flow, rules, permission window, limits, journal), then through the Kazo relay (Kazo ADR 0255). No Wisp server, no `fetch`, no socket in the worker.

- **DNS through the gateway.** A lookup does not leave: the guest gets a stable fake address in `198.18.0.0/15` (4096 names at most, the least recently used is forgotten). The connection to that address is decided and opened **by name** (`connectByName`), so rules on names work and the relay does the real resolution.
- **A typed IPv4 address** is returned as is and decided as an address.
- **Without a relay** (`UnavailableRelay`), no name resolves: the guest gets `SERVFAIL`; there is no internet without a server.
- **Reserved addresses refused** without a window: `0/8`, `127/8`, `169.254/16`, `224/3`, and an unknown fake address (reason `reserved`). Allowed ports stay those of `NetworkLimits` (80 and 443).
- **No UDP** (ADR 0004 §5): a datagram is refused and journaled (`udp/53 (dns)` or `udp`); the guest gets "port unreachable".
- **No private switch in V1**: an unkernel guest does not see the user's v86 VMs.
- **Shared limits**: 4 flows per identity, and the per-user limit counts v86 and unkernel flows together; 300 s idle, 120 s decision at most.
- **Journal**: flow opened, refused (at most one entry per minute for the same host, port and reason) and closed with its bytes and duration; reasons `idle`, `vm-stopped`, `relay`, `ended`, `reset`.

## Architecture

| Piece | Role |
|---|---|
| `src/OsX86.Feature/wwwroot/engine/unkernel-net.js` | `relayBackend(post)`: the `NetBackend` given to unkernel's `NetStack` in the worker (`connect`, `lookup`, `udp`, `close`). Writes cut into 256 KiB chunks, `buffered` goes down on each `net-drain`. |
| `src/OsX86/Engine/IConnectionNetworkEngine.cs` | What a connection-level engine exposes: the `NetworkMessageReceived` event and `PostNetworkMessageAsync`. Work item 2's `UnkernelEngine` will implement it. |
| `src/OsX86/Network/RelayNetworkBridge.cs` | Reads and writes the `net-*` messages (JSON, bytes in base64), keeps the order, applies pause and resume, 256 connections and 1 MiB per message at most; a malformed message is ignored. |
| `src/OsX86/Network/RelayNetworkBackend.cs` | The C# backend of one VM: `Lookup`, `ConnectAsync` (decision, relay, journal), `RefuseDatagram`, `Tick`, `GuestFlow`. |
| `UserNetwork.AttachConnections` | Attaches an unkernel VM to the user's network; a VM cannot be attached twice, in either form. |
| `VmInstance.ConnectNetworkAsync` | When the engine implements `IConnectionNetworkEngine`, the VM is attached through the bridge, without the agent. |

## Protocol between the worker and the host

Plain objects; the worker passes them to C# as JSON strings. Bytes are base64.

| Direction | Message | Meaning |
|---|---|---|
| worker → host | `{type:"net-lookup", id, name}` | name lookup (A record) |
| | `{type:"net-connect", id, host, port}` | TCP connection (`host`: what the lookup gave, or an IPv4) |
| | `{type:"net-data", id, data}` | bytes sent by the guest |
| | `{type:"net-end", id}` | the guest finished sending (FIN) |
| | `{type:"net-destroy", id}` | the guest aborts: no more messages for that connection |
| | `{type:"net-pause", id}`, `{type:"net-resume", id}` | stop or restart the bytes towards the guest |
| | `{type:"net-udp", host, port}` | datagram: refused and journaled |
| host → worker | `{type:"net-lookup", id, addresses}` or `{…, error:"ENOTFOUND"\|"ESERVFAIL"}` | lookup answer |
| | `{type:"net-open", id}` | connection allowed and opened by the relay |
| | `{type:"net-data", id, data}` | bytes for the guest |
| | `{type:"net-end", id}` | the destination finished sending |
| | `{type:"net-drain", id, bytes}` | the relay took these bytes |
| | `{type:"net-close", id, error}` | last message of a connection; `error` null when clean |

## Key decisions

- No new ADR: ADR 0004 covers the work item (reserved number 0007 is not used).
- RFC 1918 private addresses are not refused by the backend, as with the v86 gateway: the relay and the rules decide.
- The bridge depends on an interface, not on the unkernel engine, so it moves in parallel with work item 2.

## Tests

- `tests/OsX86.Tests/Network/RelayNetworkBackendTests.cs`: lookup then connection by name, refusal, rule on a name, no relay, reserved addresses and ports, invalid names, full table, limit shared with v86, idle and stop, unanswered window, datagram, reset.
- `tests/OsX86.Tests/Network/RelayNetworkBridgeTests.cs`: protocol in order, refusal and UDP, `destroy`, pause and resume, malformed messages, attachment through a fake engine.
- `tests/OsX86.Tests/Network/unkernel-net-tests.mjs` under Node 22 (`UnkernelNetScriptTests`, skipped locally without Node, required in CI).
- **Not verified**: the work item's end test (a web page opens in the guest; "Deny" blocks) waits for work item 2's unkernel engine.

## Task list

- [x] C# backend `RelayNetworkBackend` (DNS by fake addresses, decision, relay, journal, limits)
- [x] `RelayNetworkBridge` bridge and `IConnectionNetworkEngine` interface
- [x] JS backend `unkernel-net.js` for the worker
- [x] Wiring in `VmInstance` and `UserNetwork`
- [x] `unit` tests (C# and Node)
- [ ] End-to-end test in an unkernel guest (after work item 2)
