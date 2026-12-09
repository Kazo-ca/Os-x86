> [English version](../en/unkernel-network.md)

# Le réseau des invités unkernel (chantier 4 du plan Android)

Ce document décrit comment un invité unkernel (Linux en wasm, Android de Kazo Droid) sort sur le réseau. La décision est l'[ADR 0004](adr/0004-unkernel-guest-network.md) ; le réseau des VM v86 est décrit dans [`reseau.md`](reseau.md).

## Ce que fait la fonction

unkernel garde la pile TCP/IP de l'invité et demande à un « backend réseau » chaque recherche de nom et chaque connexion. Os-x86 fournit ce backend : chaque demande passe par la même passerelle que les VM v86 (identité par flux, règles, fenêtre de permission, limites, journal), puis par le relais de Kazo (ADR Kazo 0255). Aucun serveur Wisp, aucun `fetch`, aucune socket dans le worker.

- **DNS par la passerelle.** Une recherche de nom ne sort pas : l'invité reçoit une adresse factice stable dans `198.18.0.0/15` (4096 noms au plus, le moins récemment utilisé est oublié). La connexion vers cette adresse est décidée et ouverte **par le nom** (`connectByName`), donc les règles par nom marchent et le relais fait la vraie résolution.
- **Une adresse IPv4 tapée** est rendue telle quelle et décidée comme adresse.
- **Sans relais** (`UnavailableRelay`), aucun nom ne se résout : l'invité reçoit `SERVFAIL`, il n'y a pas d'internet sans serveur.
- **Adresses réservées refusées** sans fenêtre : `0/8`, `127/8`, `169.254/16`, `224/3`, et une adresse factice inconnue (raison `reserved`). Les ports permis restent ceux de `NetworkLimits` (80 et 443).
- **Pas d'UDP** (ADR 0004 §5) : un datagramme est refusé et journalisé (`udp/53 (dns)` ou `udp`), l'invité reçoit « port inaccessible ».
- **Pas de commutateur privé en V1** : un invité unkernel ne voit pas les VM v86 de l'usager.
- **Limites partagées** : 4 flux par identité, et la limite par usager compte ensemble les flux des VM v86 et ceux des VM unkernel ; inactivité de 300 s, décision de 120 s au plus.
- **Journal** : flux ouvert, refusé (au plus une entrée par minute pour un même hôte, port et raison) et fermé avec ses octets et sa durée ; raisons `idle`, `vm-stopped`, `relay`, `ended`, `reset`.

## Architecture

| Pièce | Rôle |
|---|---|
| `src/OsX86.Feature/wwwroot/engine/unkernel-net.js` | `relayBackend(post)` : le `NetBackend` donné à la `NetStack` d'unkernel dans le worker (`connect`, `lookup`, `udp`, `close`). Écritures découpées en morceaux de 256 Kio, `buffered` qui baisse à chaque `net-drain`. |
| `src/OsX86/Engine/IConnectionNetworkEngine.cs` | Ce qu'un moteur à connexions expose : l'événement `NetworkMessageReceived` et `PostNetworkMessageAsync`. Le `UnkernelEngine` du chantier 2 l'implémentera. |
| `src/OsX86/Network/RelayNetworkBridge.cs` | Lit et écrit les messages `net-*` (JSON, octets en base64), garde l'ordre, applique la pause et la reprise, 256 connexions et 1 Mio par message au plus ; un message mal formé est ignoré. |
| `src/OsX86/Network/RelayNetworkBackend.cs` | Le backend côté C# d'une VM : `Lookup`, `ConnectAsync` (décision, relais, journal), `RefuseDatagram`, `Tick`, `GuestFlow`. |
| `UserNetwork.AttachConnections` | Branche une VM unkernel sur le réseau de l'usager ; une VM ne peut pas être branchée deux fois, sous l'une ou l'autre forme. |
| `VmInstance.ConnectNetworkAsync` | Si le moteur implémente `IConnectionNetworkEngine`, la VM est branchée par le pont, sans passer par l'agent. |

## Protocole entre le worker et l'hôte

Objets simples ; le worker les passe au C# en chaînes JSON. Les octets sont en base64.

| Sens | Message | Sens du message |
|---|---|---|
| worker → hôte | `{type:"net-lookup", id, name}` | recherche d'un nom (enregistrement A) |
| | `{type:"net-connect", id, host, port}` | connexion TCP (`host` : ce que la recherche a rendu, ou une IPv4) |
| | `{type:"net-data", id, data}` | octets envoyés par l'invité |
| | `{type:"net-end", id}` | l'invité a fini d'envoyer (FIN) |
| | `{type:"net-destroy", id}` | l'invité abandonne : plus aucun message pour cette connexion |
| | `{type:"net-pause", id}`, `{type:"net-resume", id}` | arrêter ou reprendre les octets vers l'invité |
| | `{type:"net-udp", host, port}` | datagramme : refusé et journalisé |
| hôte → worker | `{type:"net-lookup", id, addresses}` ou `{…, error:"ENOTFOUND"\|"ESERVFAIL"}` | réponse à une recherche |
| | `{type:"net-open", id}` | connexion permise et ouverte par le relais |
| | `{type:"net-data", id, data}` | octets pour l'invité |
| | `{type:"net-end", id}` | la destination a fini d'envoyer |
| | `{type:"net-drain", id, bytes}` | le relais a pris ces octets |
| | `{type:"net-close", id, error}` | dernier message d'une connexion ; `error` nul si propre |

## Décisions clés

- Aucune nouvelle ADR : l'ADR 0004 couvre le chantier (le numéro 0007 réservé n'est pas utilisé).
- Les adresses privées RFC 1918 ne sont pas refusées par le backend, comme pour la passerelle v86 : c'est le relais et les règles qui décident.
- Le pont dépend d'une interface et non du moteur unkernel, pour avancer en parallèle du chantier 2.

## Tests

- `tests/OsX86.Tests/Network/RelayNetworkBackendTests.cs` : recherche puis connexion par le nom, refus, règle sur un nom, sans relais, adresses réservées et ports, noms invalides, table pleine, limite partagée avec v86, inactivité et arrêt, fenêtre sans réponse, datagramme, reset.
- `tests/OsX86.Tests/Network/RelayNetworkBridgeTests.cs` : protocole dans l'ordre, refus et UDP, `destroy`, pause et reprise, messages mal formés, branchement par un faux moteur.
- `tests/OsX86.Tests/Network/unkernel-net-tests.mjs` sous Node 22 (`UnkernelNetScriptTests`, sauté en local sans Node, exigé en CI).
- **Non vérifié** : le test de fin du chantier (une page web s'ouvre dans l'invité ; « Refuser » bloque) attend le moteur unkernel du chantier 2.

## Liste des tâches

- [x] Backend C# `RelayNetworkBackend` (DNS par adresses factices, décision, relais, journal, limites)
- [x] Pont `RelayNetworkBridge` et interface `IConnectionNetworkEngine`
- [x] Backend JS `unkernel-net.js` pour le worker
- [x] Branchement dans `VmInstance` et `UserNetwork`
- [x] Tests `unit` (C# et Node)
- [ ] Test de bout en bout dans un invité unkernel (après le chantier 2)
