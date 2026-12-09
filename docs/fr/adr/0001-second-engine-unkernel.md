> [English version](../../en/adr/0001-second-engine-unkernel.md)

# ADR 0001 — Un second moteur : unkernel

**Statut :** acceptée le 2026-12-08 (A1 et A4 du [plan Android](../plan-android.md) ; Q4 : B).

## Contexte

- Os-x86 fait tourner ses VM avec v86 (PC x86 32 bits, BSD-2) derrière l'abstraction `IEngine`
  (décision 3), pensée pour accepter un autre moteur (décision 4, palier x64).
- unkernel (`pithings/unkernel`, et le fork `Aditya1404Sal/unkernel` de wasmdroid) est un vrai
  noyau Linux 7.x compilé en wasm. Les programmes aarch64 sont émulés par un JIT. Il démarre
  Alpine et Debian, Android avec sa variante, et les programmes x86-64 et i386 par box64 ou
  qemu-user.
- Licences : noyau, émulateur et correctifs sous GPL-2.0 (`unkernel.wasm`, avec BusyBox) ; SDK
  JavaScript et page sous MIT. Le paquet npm est « MIT AND GPL-2.0-only ». Os-x86 est MIT et ses
  images portent déjà un noyau Linux GPL-2.0, publié avec ses sources (plan du 2026-11-11, §12).
- Le SDK demande JSPI : Chrome et Edge 137+, Firefox 153+, Safari 27+. La variante Android ne
  marche que dans Chrome et Edge (README de wasmdroid).

## Décision

1. **`UnkernelEngine` implémente `IEngine`** à côté de `V86Engine`. Il vit dans
   `src/OsX86/Engine/Unkernel/`, avec un worker `unkernel-worker.js` dans
   `src/OsX86.Feature/wwwroot/engine/`.
2. **Les options de démarrage deviennent propres à chaque moteur.** `EngineStartOptions` garde un
   tronc commun (mémoire, consoles, réseau, affichage). Une partie `V86StartOptions` reprend ce
   qui est propre à v86 (BIOS, IDE, VGA, scancodes). Une partie `UnkernelStartOptions` décrit le
   noyau (variante `default` ou `android`), le nombre de processeurs, l'image `distro` en lecture
   seule, le disque de données, le GPU, la ligne de commande et l'écran. Le manifeste d'image
   nomme son moteur (`engine: "v86"` ou `"unkernel"`) ; un moteur absent ou inconnu est refusé
   sans rien écrire (décision 169).
3. **Le SDK MIT est vendorisé et épinglé** comme v86 (`tools/unkernel/`, `VENDOR.json` avec
   empreintes). Chaque mise à jour se fait par une PR à part.
4. **Le budget de mémoire** (décision 165 A) compte la mémoire de l'invité plus une marge par
   processeur. Un démarrage qui ne tient pas est refusé avec `VmMemoryBudgetExceededException`.
5. **JSPI absent** : `Ix86.StartVmAsync` échoue avec `X86ErrorCodes.EngineUnavailable` et une
   raison lisible (« ce navigateur n'a pas JSPI »). Les VM v86 ne sont pas touchées.
6. **Un processeur par défaut** ; plusieurs seulement quand la page est isolée cross-origin
   (`crossOriginIsolated`), jusqu'à 4 sur ordinateur et 2 sur téléphone, comme la page
   d'unkernel.
7. **Pas d'agent Os-x86 dans ces invités.** L'agent invité est un programme i386 (chantier 5).
   Sur unkernel, les programmes et les consoles passent par le serveur de terminaux du noyau
   (`kwbox tty`, `exec` et `spawn` du SDK), derrière la même interface `IVmConsole`.
8. **Le noyau est vendorisé dans la Feature** (Q4 : B). `unkernel.wasm`, sa variante Android
   et le rendu GL (`virgl.wasm`) sont dans `src/OsX86.Feature/wwwroot/unkernel/`, avec leur
   `LICENSE` (GPL-2.0), `THIRD-PARTY.md` et l'adresse exacte de leurs sources (commit du fork).
   Le paquet de la Feature est publié sous « MIT AND GPL-2.0-only », et sa fiche du Store le dit.
   Le reste du dépôt reste MIT.
9. **Ni Windows ni DOS** sur ce moteur : la détection d'un programme (décision 162) continue de
   les envoyer vers v86.

## Q4 — Comment livrer le noyau wasm (GPL-2.0) ? Réponse : B

> `unkernel.wasm` (et sa variante Android) est un programme GPL-2.0. Le SDK MIT le charge et
> appelle ses fonctions exportées. Os-x86 est MIT.

- **A) (Recommandé, non retenu)** Le noyau est un **fichier d'image**, jamais dans le paquet `.kazoapp`
  d'Os-x86. Il est livré dans le paquet d'image (pour Android : le paquet que l'usager
  télécharge, ADR 0003 ; pour Alpine : l'image de test), avec ses sources au même endroit. Le
  dépôt Os-x86 ne contient que le SDK MIT. C'est la même règle que pour le noyau Linux de nos
  images v86.
- **B) Retenu le 2026-12-08.** Le noyau est vendorisé dans la Feature, qui devient « MIT AND GPL-2.0-only » comme le
  paquet npm. C'est plus simple à livrer, mais toute la Feature est publiée sous une licence
  mixte, et l'avis de licence et l'offre de sources doivent la suivre dans le Store.
- **C)** Un projet séparé `OsX86.Engine.Unkernel` sous GPL-2.0, chargé comme bibliothèque
  partagée (ADR 0261 de Kazo). Les licences restent bien séparées, mais il faut un paquet de plus
  et une dépendance de plus.
- **Autre :** (précise)

## Conséquences

- Os-x86 a deux moteurs, et la CI teste les deux : test `guest` Alpine aarch64 en plus d'Alpine
  i386.
- Le palier « Linux x86-64 » (plan §3.4) peut être mesuré au chantier 2. Choisir unkernel pour ce
  palier sera une décision à part, après le banc.
- `Ix86` ne change pas pour ce moteur seul. La session d'écran est l'ADR 0002.

## Options écartées

- **Une Feature à part pour unkernel** (choix B ou C de la question A1) : la gestion des VM, des
  images, du réseau, des rôles et de l'administration serait faite deux fois.
- **L'iframe de la page wasmdroid** (choix C de la question A1) : rien n'est partagé.
