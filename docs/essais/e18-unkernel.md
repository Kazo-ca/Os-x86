# Essai E18 — unkernel : programmes x86 par qemu-user face à v86

Date : 2026-12-15. Code jetable dans `essais/e18-unkernel/` (chantier 2 de Kazo Droid, [plan Android](../fr/plan-android.md) A1 : « l'essai E18 devient la mesure du chantier 2 » ; ligne E18 des [études prévues](../conception/etudes-prevues.md)).

## But

Savoir ce que coûte un programme x86 (i386 et x86-64) dans unkernel, qui n'exécute que de l'aarch64, face au même programme i386 dans v86, et donc si unkernel peut porter le palier x64 d'Os-x86.

## Ce qui a été mesuré

- **unkernel :** le noyau `default.wasm` construit depuis le fork wasmdroid (`Aditya1404Sal/unkernel`, `wasmdroid/v3` @167b7b6), celui que la Feature vendorise. L'image est l'Alpine aarch64 de test (`alpine-aarch64`). Le banc tourne par le CLI d'unkernel sous Node 26.15 (le même V8 que Chrome), avec 1 Gio et un processeur. Les programmes arrivent par `--mount` (9p) :
  - le busybox aarch64 de l'image, comme repère ;
  - `qemu-i386` et `qemu-x86_64` 10.0.13 (Debian 13, binaires aarch64 statiques), qui lancent le busybox statique i386 ou x86-64 d'Alpine 3.24 (1.37.0-r31).
- **v86 :** la v86 vendorisée dans la Feature, sous le même Node 26.15, avec 512 Mio. L'image est l'Alpine de test i386 (`alpine-test`, 3.22.8). Le même busybox statique i386 est ajouté à l'initramfs.
- **Hôte :** les deux busybox x86 lancés directement, comme repère.
- **Charges** (`bench.sh`, temps lu dans `/proc/uptime` de l'invité, à 10 ms près) :
  - `start20` : 20 lancements de `true` (coût de démarrage d'un programme) ;
  - `sha256-16M` : `dd` de 16 Mio de zéros dans `sha256sum` ;
  - `awk-3M` : une boucle `awk` de 3 millions de tours (interpréteur, arithmétique) ;
  - `gzip-8M` : `gzip -1` de 8 Mio aléatoires.
- **Machine :** conteneur Linux, Intel Xeon à 2,3 GHz, 4 cœurs. Pendant la mesure d'unkernel, un banc v86 tournait aussi pendant quelques minutes, sur un autre cœur. Les mesures de v86 ont été refaites seules, deux fois, et sont stables à 10 % près.

## Résultats (secondes)

| Charge | Hôte x86-64 | Hôte i386 | v86 i386 | unkernel aarch64 | unkernel qemu-i386 | unkernel qemu-x86_64 |
|---|---|---|---|---|---|---|
| `start20` | 0,00 | 0,01 | 0,22-0,32 | 0,02 | 2,46 | 2,24 |
| `sha256-16M` | 0,08 | 0,09 | 1,43-1,55 | 0,42 | 5,41 | 3,37 |
| `awk-3M` | 1,06 | 1,77 | 47,3-50,5 | 27,0 | 555,6 | 279,0 |
| `gzip-8M` | 0,23 | 0,28 | 4,54-4,98 | 2,49 | 26,9 | 14,5 |

Prompt de v86 en 4,5 à 5,1 s. unkernel atteint son prompt en moins d'une seconde (0,9 s jusqu'à l'arrêt d'un démarrage vide sous Node ; 1,0 s dans Kazo, test `guest`).

## Conclusions

1. **Un programme aarch64 dans unkernel va 1,8 à 3,6 fois plus vite que l'i386 dans v86.** Le JIT d'unkernel fait mieux que celui de v86 sur toutes les charges.
2. **Un programme x86 par qemu-user dans unkernel est bien plus lent que dans v86** : de 2 à 6 fois en x86-64, de 4 à 11 fois en i386. C'est une traduction sur une traduction : qemu traduit le x86 en aarch64, que le JIT d'unkernel traduit ensuite en wasm. Chaque lancement coûte environ 0,1 s de plus.
3. **x86-64 va deux fois plus vite que i386 sous qemu** (plus de registres, moins de travail de traduction).
4. **Pour le palier x64 :** un petit outil x86-64 en ligne de commande reste utilisable, mais rien de lourd ne l'est. On ne peut pas en faire le moteur principal d'un programme x86 interactif. Les programmes aarch64 natifs (Alpine, Debian, Android) sont le vrai terrain d'unkernel.
5. **box64** n'a pas été mesuré. Il demande la glibc (image Debian d'unkernel), alors que l'image de test est Alpine (musl). C'est à refaire si un palier x64 sur Debian est envisagé.

## Limites

- Node et non Chrome : c'est le même V8 et le même JIT wasm, mais sans worker ni JSPI côté page.
- Un seul processeur invité, sans SMP.
- Un seul programme (busybox) : peu de calcul en virgule flottante et rien de graphique.
