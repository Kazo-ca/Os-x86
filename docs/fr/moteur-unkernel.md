> [English version](../en/unkernel-engine.md)

# Le moteur unkernel

Chantier 2 de Kazo Droid (série `android/base`, branche `android/2-unkernel-engine`),
[ADR 0001](adr/0001-second-engine-unkernel.md) et [ADR 0005](adr/0005-unkernel-engine-in-the-worker.md).
unkernel est un vrai noyau Linux compilé en WebAssembly. Les programmes aarch64 de l'invité
passent par son JIT. Os-x86 le fait tourner comme second moteur, à côté de v86
([`moteur.md`](moteur.md)), derrière la même interface `IEngine`. Ce chantier livre le moteur, son
worker, les sessions terminal, le format d'image, une image Alpine aarch64 et les tests.

## Où sont les choses

| Chemin | Contenu |
| --- | --- |
| `src/OsX86/Engine/WorkerEngine.cs` | La base commune de `V86Engine` et `UnkernelEngine` : machine à états, canal du worker, erreurs, arrêt, `SupportsPause` |
| `src/OsX86/Engine/EngineKind.cs` | `EngineKind` (`V86`, `Unkernel`) et leurs noms dans les manifestes (`v86`, `unkernel`) |
| `src/OsX86/Engine/IPtyEngine.cs` | `IPtyEngine`, `EnginePtyOptions`, `IEnginePty` : les sessions terminal d'un moteur |
| `src/OsX86/Engine/Unkernel/` | `UnkernelEngine`, `UnkernelStartOptions`, `UnkernelPty`, le protocole (`UnkernelProtocol`) |
| `src/OsX86.Feature/wwwroot/engine/unkernel-host.js` | Le module importé par le C# : crée le worker et relaie les messages |
| `src/OsX86.Feature/wwwroot/engine/unkernel-worker.js` | Le worker : charge le SDK, démarre le noyau en ligne, lit la distribution dans l'OPFS, ouvre les pty |
| `src/OsX86.Feature/wwwroot/unkernel/` | unkernel vendorisé : le SDK (`web.mjs` et `_chunks/`), les noyaux `default.wasm` et `android.wasm`, le rendu GL (`virgl.mjs`, `virgl.wasm`), les licences et `VENDOR.json` (voir [Vendoring](#vendoring)) |
| `tools/unkernel/` | `build-unkernel.sh` (construction depuis le fork), `vendor-unkernel.py` (copie et `--check`), `web-closure.mjs`, `describe-build.mjs` ; workflow `unkernel-build.yml` |
| `src/OsX86/Vm/VmConsoles.cs` | `PtyVmConsole` : une session pty derrière `IVmConsole` |
| `images/alpine-aarch64/` | La recette de l'image Alpine aarch64 |
| `tests/OsX86.Tests/Engine/UnkernelEngineTests.cs` | Tests `unit` (worker simulé) |
| `tests/OsX86.Tests/Vm/X86ShellUnkernelGuestTests.cs` | Test `guest` (vrai navigateur, vrai unkernel) |

## Comment ça marche

```
C# (UnkernelEngine) ──JSON──> JsEngineWorkerChannel ──import──> unkernel-host.js ──postMessage──> unkernel-worker.js
                    <──JSON── OnWorkerMessage <──────────── callback <──────────── postMessage <──┘
                                                                                     │
                                         createKernel (en ligne) ◄───────────────────┘
                                           ├─ disque wda : distribution lue dans osx86/images/<image>/<version>/image.bin
                                           ├─ console du noyau → serial0
                                           └─ spawn → pty (sessions terminal)
```

- **`unkernel-host.js`** crée un worker de type module et lui envoie `init` avec l'adresse du SDK
  (`../unkernel/web.mjs`) et des noyaux par variante (`default.wasm`, `android.wasm`). Toutes les
  adresses doivent être de la même origine.
- **`unkernel-worker.js`** importe le SDK une fois. Une commande qui arrive pendant le
  chargement attend la fin de `init`. `start` vérifie JSPI (`checkSupport`), ouvre le fichier
  de l'image dans l'OPFS et en donne la plage `distro` au noyau comme disque en lecture seule
  (`File.slice`, rien n'est copié). Il appelle ensuite `createKernel` en ligne. La sortie de la
  console du noyau part par paquets de 4 ms. La fin du noyau met le moteur à l'arrêt.
- **Le protocole** est décrit en tête de `unkernel-worker.js`. Ses commandes sont `start`, `stop`,
  `query-state`, `write` (console du noyau), `pty-open`, `pty-write`, `pty-resize`, `pty-kill` et
  `pty-close`. `pause` et `resume` sont refusées. Ses messages sont `ready`, `state`, `error`,
  `console`, `pty-opened`, `pty-output` et `pty-exit` (avec le code de sortie).

### Sessions terminal

`UnkernelEngine` implémente `IPtyEngine`. `OpenPtyAsync` lance un programme, ou le shell de
connexion, sur un nouveau pty (80 × 25 par défaut, au plus 1000 × 1000). La session donne sa
sortie (`ReadOutputAsync`), accepte des octets, change de taille, reçoit SIGHUP (`KillAsync`) et
finit avec un code de sortie (`Exited`). Le worker tient au plus 32 sessions. Toutes finissent
quand le moteur s'arrête.

Quand la VM n'a pas d'agent et que son profil n'a pas de console série, `VmInstance.OpenConsoleAsync`
ouvre une session pty (`PtyVmConsole`, `IsSerial` faux). `x86 shell` relaie alors le terminal
ligne par ligne comme avec l'agent. Ctrl+C est l'octet 0x03, que la discipline de ligne de
l'invité transforme en SIGINT, et `exit 5` rend 5.

### Images

Une image unkernel nomme son moteur : `"engine": {"unkernel": "0.3.0"}`. Son démarrage est
décrit ainsi :

```json
"boot": {"kind": "unkernel", "variant": "default", "disks": {"distro": "rootfs"}, "memoryMiB": 256}
```

L'entrée `distro` est stockée sans compression, puisqu'unkernel lit ses secteurs directement.
`ImageBoot.CreateStartOptions` vérifie la version majeure du moteur, le type `unkernel`, la
variante, l'unique disque `distro` et l'absence de compression. Il refuse aussi une couche
d'écriture persistante (le disque de données vient du chantier 3). Le format de paquetage est
dans [`images.md`](images.md#images-du-moteur-unkernel).

### Mémoire, processeurs, navigateur

- **Budget** : mémoire de l'invité + 64 Mio + 16 Mio par processeur. Il est compté dans la
  limite de mémoire des VM ([`vm.md`](vm.md)). Un démarrage qui dépasse la limite est refusé, la
  VM ne démarre pas.
- **Processeurs** : 1 par défaut, 4 au plus (2 sur téléphone, ADR 0001 §6). Si la page n'est pas
  isolée cross-origin, unkernel n'en donne qu'un. Le worker envoie alors l'erreur non fatale
  `cpus-limited`.
- **JSPI** : sans JSPI (Chrome et Edge 137+, Firefox 153+, Safari 27+), le worker répond
  `jspi-unavailable` et `Ix86` lève `X86ErrorCodes.EngineUnavailable`. Les VM v86 ne changent pas.
- **Pas de pause** : `PauseAsync` et `ResumeAsync` lèvent `EngineException` avec le code
  `pause-unsupported`.

## Image Alpine aarch64

```sh
python -I images/alpine-aarch64/build-alpine-aarch64.py
```

La recette télécharge `alpine.erofs` (Alpine 3.24.4 aarch64) de la publication
`v0.3.0-261208-e33fa0c` d'unkernel. Elle vérifie sa taille (4 046 848 octets) et son SHA-256,
puis le paque dans `images/build/alpine-aarch64/pack` avec
`--engine unkernel=0.3.0 --stored rootfs`. Cette recette n'a pas besoin de zstd. Le profil livré
`alpine-aarch64` (256 Mio, sans agent, sans console série) démarre cette image. Kazo ne l'héberge
pas (ADR 0003) : l'usager la construit et l'apporte (import au chantier 3).

## Vendoring

unkernel est **construit depuis ses sources**, à partir du fork de wasmdroid
(`Aditya1404Sal/unkernel`, branche `wasmdroid/v3`, commit `167b7b6`), le seul qui a la variante
`android` du noyau (réponse de Benoit à la Q1 : A).

1. `tools/unkernel/build-unkernel.sh` suit le workflow de publication du fork. Il construit le
   wasm-ld patché (LLVM 22), kwemu, les noyaux UP et SMP de chaque variante (`default`, puis
   `android` avec `arch/wasm/configs/android.config`), le disque de données, l'initramfs de base,
   le rendu GL et le SDK. Il télécharge d'abord les entrées épinglées que le fork ne retrouve plus
   (le busybox-static retiré du CDN d'Alpine, pris sur le miroir de kernel.org avec le même
   SHA-256). Il écrit `build.json` : commits, outils, SHA-256 de chaque fichier.
2. Le workflow **unkernel build** (`unkernel-build.yml`) le lance à la main ou sur un push qui
   change `tools/unkernel/` sur une branche `android/*`. Le premier build a pris 55 minutes sur
   GitHub Actions ; le wasm-ld patché reste ensuite en cache. L'artefact `unkernel` contient le
   résultat.
3. `python3 -I tools/unkernel/vendor-unkernel.py DOSSIER` vérifie ce résultat contre `build.json`
   et le copie dans `wwwroot/unkernel/` avec `VENDOR.json`. Ce fichier donne la licence
   « MIT AND GPL-2.0-only », la licence de chaque partie et les sources des parties GPL : le fork
   au commit donné, Linux `7595a62d45e` avec `kernel/patches/linux`, LLVM avec
   `kernel/patches/llvm`.
4. La CI lance `vendor-unkernel.py --check` : les octets doivent être ceux de `VENDOR.json`, les
   avis doivent être présents et les fichiers statiques de la Feature doivent rester sous 64 Mio
   (31 Mio avec unkernel).

La Feature et sa fiche du Store passent donc sous « MIT AND GPL-2.0-only » (`store/store.json`).

## Tests

- **`unit`** : `UnkernelEngineTests` couvre les options, le budget, la commande `start`, l'absence
  de pause, le cycle de vie d'un pty, ses échecs, l'arrêt, le champ `engine` du manifeste, le
  démarrage d'une image unkernel et ses refus, avec un worker simulé (`SimulatedWorkerChannel`).
  `PackImageTests` couvre `--engine` et `--stored`.
- **`guest`** : `X86ShellUnkernelGuestTests` fait `x86 vm create --profile alpine-aarch64`, puis
  `x86 shell`. Le paquet est téléchargé d'une origine locale dans l'OPFS, la VM démarre, et
  `echo arch-$(uname -m)` répond `aarch64`. Ctrl+C interrompt `sleep 600` (statut 130), `exit 5`
  rend 5, et la VM s'arrête après le délai de grâce. Le test est sauté si le paquet n'est pas
  construit ou si unkernel n'est pas vendorisé. `OSX86_UNKERNEL_DIR` peut désigner un autre dossier
  qui contient `web.mjs` et `default.wasm`. Le job `guest` de la CI construit l'image et lance le test. Mesure du 2026-12-09 (Chromium 158, sans isolation) :
  téléchargement et démarrage jusqu'à l'invite en 0,9 s, Ctrl+C jusqu'à l'invite en 50 ms.

## Limites

- Le réseau passe par le relais (chantier 4, ADR 0004 : messages `net-*`, `IConnectionNetworkEngine`).
  Ni écran (chantier 5, ADR 0002), ni disque de données ou import d'image (chantier 3).
- Les programmes x86 passent par qemu-user, ce qui coûte cher. D'après l'[essai E18](../essais/e18-unkernel.md), un busybox x86-64 est de 2 à 6 fois plus lent que le même busybox i386 dans v86, et un i386 de 4 à 11 fois. Un programme aarch64 va de 1,8 à 3,6 fois plus vite que dans v86. box64 (glibc, Debian) n'a pas été mesuré.

## Liste des tâches

- [x] Vérifier les risques du plan §6 : noyau en ligne dans notre worker, disque lu dans l'OPFS, JSPI détectable, processeurs selon l'isolation
- [x] `WorkerEngine`, `EngineKind`, `UnkernelStartOptions`, `IPtyEngine`
- [x] `UnkernelEngine`, `UnkernelPty`, protocole, budget, JSPI → `EngineUnavailable`
- [x] Manifeste à un seul moteur, section `boot` `unkernel`, `pack-image.py --engine --stored`
- [x] `unkernel-worker.js`, `unkernel-host.js`
- [x] `PtyVmConsole` et `x86 shell` sur un pty
- [x] Profil et recette `alpine-aarch64`
- [x] Tests `unit` et `guest`
- [x] Vendoring du SDK, des noyaux et du rendu GL (outil `tools/unkernel/`, `VENDOR.json`, licences, « MIT AND GPL-2.0-only »)
- [x] Banc x86-64 face à v86 ([E18](../essais/e18-unkernel.md))
