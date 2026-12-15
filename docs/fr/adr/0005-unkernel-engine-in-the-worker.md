> [English version](../../en/adr/0005-unkernel-engine-in-the-worker.md)

# ADR 0005 — Le moteur unkernel : noyau dans le worker, sessions terminal, images stockées

**Statut :** proposée le 2026-12-09 (chantier 2 de Kazo Droid, branche
`android/2-unkernel-engine`). Elle précise l'[ADR 0001](0001-second-engine-unkernel.md) et en
change un point (§2, voir la décision 4).

## Contexte

- L'ADR 0001 ajoute `UnkernelEngine` à côté de `V86Engine`. Le chantier 2 la met en œuvre.
- Le SDK d'unkernel 0.3.0 (`createKernel`) peut faire tourner le noyau dans son propre worker, ou
  « en ligne » dans le thread qui l'appelle. En ligne, il accepte des objets disque
  (`{size, readOnly, read(offset, vues)}`) au lieu de ses propres fichiers dans l'OPFS.
- Le SDK n'a pas de pause. Il ouvre des sessions de terminal (`spawn` → pty : sortie, écriture,
  taille, signal, fin avec code de sortie). Il dit combien de processeurs il a pu donner
  (`stats().cpuLimit`) : plus d'un seulement quand la page est isolée cross-origin.
- L'essai du 2026-12-09 (Chromium 158) démarre Alpine 3.24 aarch64 depuis un disque lu dans
  l'OPFS d'Os-x86, noyau en ligne dans notre worker : l'invite arrive en moins d'une seconde,
  2 processeurs sur une page isolée, 1 sinon.
- Les images v86 sont des entrées zstd « seekable » lues par le décodeur de `v86.wasm`. unkernel
  n'a pas ce décodeur.

## Décision

1. **Le noyau tourne en ligne dans le worker d'Os-x86** (`unkernel-worker.js`, module worker
   démarré par `unkernel-host.js`). La distribution (`distro`) est un disque en lecture seule
   lu **sur place** dans le fichier `image.bin` de l'image (OPFS, `File.slice`), sans copie dans
   le stockage d'unkernel. Un seul invité par worker, comme v86.
2. **Le manifeste nomme exactement un moteur connu.** `engine` est `{"v86": "<version>"}` ou
   `{"unkernel": "<version>"}`. Aucun moteur connu, ou les deux : le manifeste est refusé
   (`ManifestInvalid`, décision 169). Une autre clé inconnue est ignorée. La règle « même version
   majeure » s'applique à chaque moteur.
3. **Section `boot` d'une image unkernel :** `{"kind": "unkernel", "variant": "default" |
   "android", "disks": {"distro": "<entrée>"}, "memoryMiB": …}`. L'entrée `distro` est **stockée
   sans compression** (pas de `rawSize` ni de `blockSize`). `pack-image.py` l'écrit avec
   `--engine unkernel=<version> --stored <entrée>`, et n'a alors pas besoin de zstd. Pas de
   couche d'écriture persistante ni de disque de données : ils viennent avec le chantier 3.
4. **Les options restent dans `EngineStartOptions`** (écart à l'ADR 0001 §2). Elle reçoit
   `Engine` (`EngineKind.V86` par défaut) et une partie `Unkernel` (`UnkernelStartOptions` :
   variante, processeurs, distribution, GPU, ajout à la ligne de commande). Les champs propres à
   v86 restent à leur place et sont refusés pour unkernel. Les sortir dans un
   `V86StartOptions` toucherait tous les appelants de v86 pour rien aujourd'hui. Ce sera fait
   par une PR à part si un troisième moteur arrive.
5. **Une base commune `WorkerEngine`.** `V86Engine` et `UnkernelEngine` partagent la machine à
   états, le canal du worker, les erreurs et l'arrêt. Chacun ne garde que ce qui lui est propre.
6. **Sessions terminal : `IPtyEngine`.** Un moteur qui sait ouvrir des pty l'annonce
   (`OpenPtyAsync` → `IEnginePty` : sortie, écriture, taille, signal, code de sortie). Pour une
   VM sans agent dont le profil n'a pas de console série, `x86 shell` ouvre une session pty
   (shell de connexion) au lieu du repli série. Ctrl+C est l'octet 0x03 donné à la discipline de
   ligne de l'invité. La console du noyau (`serial0`) garde les messages de démarrage. Au plus
   32 sessions par VM.
7. **Pas de pause.** `IEngine.PauseAsync` et `ResumeAsync` échouent avec `pause-unsupported`
   (`WorkerEngine.SupportsPause` vaut faux pour unkernel). Le délai de grâce arrête la VM.
8. **Budget de mémoire** (ADR 0001 §4) : mémoire de l'invité + 64 Mio + 16 Mio par processeur.
   La mémoire va de 64 à 4096 Mio, les processeurs de 1 à 4.
9. **Processeurs :** un par défaut. Si le navigateur en donne moins que demandé, le worker le dit
   par une erreur non fatale `cpus-limited` et la VM démarre quand même.
10. **JSPI absent** : le worker répond `jspi-unavailable`, et `Ix86` lève
    `X86ErrorCodes.EngineUnavailable` avec la raison.
11. **Réseau par connexions, pas encore d'écran** : avec `EngineStartOptions.Network`, le worker
    donne au noyau le backend `relayBackend` de `unkernel-net.js` (chantier 4, ADR 0004) ;
    `UnkernelEngine` implémente `IConnectionNetworkEngine` et passe les messages `net-*` tels
    quels dans les deux sens, et `VmInstance` le branche au réseau de l'usager au démarrage.
    L'option de clavier reste refusée ; l'écran vient du chantier 5 (ADR 0002).
12. **Profil livré `alpine-aarch64`** (256 Mio, sans agent, sans console série) et recette
    `images/alpine-aarch64/build-alpine-aarch64.py`. La recette prend `alpine.erofs` de la
    publication d'unkernel, épinglé par taille et SHA-256, et le paque. Kazo n'héberge pas
    l'image (ADR 0003).

## Conséquences

- Le test `guest` `X86ShellUnkernelGuestTests` fait ce que fait un usager. Il télécharge le
  paquet d'une origine locale, démarre la VM et ouvre `x86 shell` (pty, `uname -m` = `aarch64`,
  Ctrl+C, `exit 5`, un `wget` permis par la fenêtre et un autre refusé, par le relais de test).
  Il vérifie aussi l'arrêt après le délai.
- Le chantier 3 (import d'image) lit le format décrit en 2 et 3. Le chantier 5 ajoute l'écran.
- Une image unkernel ne peut pas utiliser de trames zstd tant qu'unkernel n'a pas de
  décodeur. Sa taille dans l'OPFS est donc sa taille brute.

## Options écartées

- **Le noyau dans le worker propre d'unkernel** : il faudrait copier la distribution dans le
  stockage d'unkernel (doublon dans l'OPFS) ou la lui passer par messages, et les consoles
  feraient un saut de plus.
- **Décompresser `distro` au démarrage** : une copie de la taille de l'image en mémoire ou dans
  l'OPFS à chaque démarrage.
- **Un agent Os-x86 aarch64** : les pty du SDK donnent déjà le shell, les signaux et le code de
  sortie (ADR 0001 §7).
