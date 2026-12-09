> [Version française](../../fr/adr/0004-unkernel-guest-network.md)

# ADR 0004 — The network of unkernel guests

**Status:** accepted on 2026-12-08, for the [Android plan](../android-plan.md).

## Context

- v86 VMs have an Ethernet card plugged into the Os-x86 private switch. Their connections go out
  through the gateway, which applies the rules, the permission window, the limits and the journal,
  then through the Kazo relay with an identity per flow (work item 12, decisions 161 A and 174 A,
  Kazo ADR 0255).
- unkernel has its own TCP/IP stack (Linux's). It goes out at the connection level, not the frame
  level: an object with `connect` and `lookup` (and `udp`) carries the guest's TCP and DNS. The SDK
  provides `wispBackend` and `policyBackend`, which reads the requested name (SNI or `Host`)
  before each connection.

## Decision

1. **A `RelayNetworkBackend`** on the worker side: each guest `connect(host, port)` becomes a
   request to the Os-x86 gateway, which decides (rules, permission window, limits) then opens an
   `IRelayStream` through the Kazo relay. The flow's identity is the VM's (an Android VM has no
   prefix).
2. **DNS**: `lookup` goes through the gateway (the same resolver as v86 VMs). Without a relay, a
   name does not resolve.
3. **The checked name is the one connected to** (`connectByName`), so a rule on a name cannot be
   bypassed with another address.
4. **No Kazo server, no internet**: the VM starts without network and the app says so. No public
   Wisp server is used.
5. **UDP**: refused in V1, as in wasmdroid.
6. **No private switch** for these VMs in V1: they do not see the v86 VMs. A bridge may come later,
   with TUN on the unkernel side.

## Consequences

- Work item 4 depends on the Kazo relay of ADR 0255. Until it is coded, Os-x86 has
  `UnavailableRelay`, and the tests use `LocalTestRelay`.
- The Os-x86 network journal shows Android's flows like those of the other VMs.
