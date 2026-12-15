> [English version](../en/README.md)

# Documentation d'Os-x86

| Document | Contenu |
| --- | --- |
| [`features.md`](features.md) | Les fonctionnalités : disponibles, en cours, prévues |
| [`changelog.md`](changelog.md) | Les changements par version |
| [`images.md`](images.md) | Les images invitées : recettes (linux-base, Alpine de test, FreeDOS), format de paquetage et manifeste, test d'image, sources et licences, publication, tailles |
| [`agent.md`](agent.md) | L'agent invité et son client C# : protocole (JSON par ligne, événements), cycle de vie d'un lancement (cgroup), consoles par pty multiplexées, délais, mesures, garanties et limites |
| [`programmes.md`](programmes.md) | Les préfixes, la détection du type d'un programme et les types MIME, `x86 detect`, `x86 prefix`, `x86 run`, la session Wine d'un préfixe, ce qu'`Ix86` ajoute ; les programmes DOS dans le terminal (VM FreeDOS, écran, clavier et accords, mode graphique) |
| [`reseau.md`](reseau.md) | Le réseau privé : commutateur par usager, plan d'adresses, espace réseau par préfixe et nftables, passerelle et relais (identité par flux), règles et fenêtre de permission, limites, journal, `x86 rules`, ce qui attend les ADR Kazo 0255 et 0246 |
| [`reseau-unkernel.md`](reseau-unkernel.md) | Le réseau des invités unkernel (chantier 4 du plan Android) : backend réseau du worker, DNS par adresses factices et décision par le nom, pont `net-*` vers la passerelle et le relais, pas d'UDP, limites partagées avec v86 |
| [`vm.md`](vm.md) | Les VM : registre par usager, cycle de vie et délai de grâce, limite de mémoire, surveillance de l'agent, profils `.x86profile`, commandes `x86 vm`, `x86 shell`, `x86 profile` et leurs codes de sortie, ce qu'`Ix86` expose |
| [`stockage.md`](stockage.md) | Le stockage : manifeste d'images, téléchargement vérifié, dépôt OPFS, couches d'écriture, état de chaque usager, catalogue des images connues ; images apportées par l'usager (`.x86pack`, ADR 0003) et disque de données d'une VM |
| [`ecran.md`](ecran.md) | La session d'écran d'une VM (`IVmScreen`) : contrat, une session par VM, pointeur, clavier, son, capacités ; l'écran de v86 dessiné dans le worker |
| [`moteur.md`](moteur.md) | Le moteur v86 dans un Web Worker : `IEngine`, protocole, v86 vendorisé et correctifs, image Alpine de test, tests, sources et licences |
| [`moteur-unkernel.md`](moteur-unkernel.md) | Le moteur unkernel (Linux compilé en WebAssembly, programmes aarch64) : `UnkernelEngine`, worker et protocole, sessions pty, image Alpine aarch64, budget, tests, limites |
| [`plan-android.md`](plan-android.md) | Le plan d'Android dans Kazo OS : unkernel comme second moteur, app Kazo Droid, image apportée par l'usager, chantiers et questions ouvertes |
| [`adr/`](adr/README.md) | Les ADR propres à Os-x86 (0001 à 0005 : moteur unkernel, session d'écran, images apportées, réseau d'unkernel, mise en œuvre du moteur unkernel) |
| [`../conception/`](../conception/) | La conception : plan approuvé, registre des décisions, séries de questions, ordre du jalon 0 (français seulement) |
| [`../essais/`](../essais/) | Les rapports des prototypes de mesure (français seulement) |

Chaque PR qui livre, change ou prévoit une fonctionnalité met à jour `features.md` et `changelog.md` dans les deux langues ; un changement de l'API publique met à jour `src/OsX86.Interface/PublicAPI.Unshipped.txt`.

## Version de Kazo OS

Le sous-module `external/KazoOs` est épinglé sur l'étiquette **`v3.7.0`** de Kazo OS (avant : `v3.6.1` au chantier 8d, `v3.5.2` au chantier 8c, `v3.5.1` au chantier 8b, `v3.5.0` au chantier 8, `v3.4.0` depuis le chantier 1c, `v3.2.1` avant lui, décision 220 A ; 3.5.0 apporte les ADR 0246, 0247, 0248, 0250 et 0283 dont le chantier 8 a besoin ; 3.5.1 corrige le lancement des enfants d'une Feature, Kazo-ca/Os#621, chantier 8b ; 3.5.2 démarre à la connexion les services d'une Feature pas encore chargée, Kazo-ca/Os#625, chantier 8c ; 3.6.1 corrige les dépendances des Features dans les deux catalogues réduits, Kazo-ca/Os#642, chantier 8d, décision 321 A ; 3.7.0 passe les paquets ASP.NET Core en 10.0.16, Kazo-ca/Os#664, avis GHSA-rqwp-67g9-2w53 qui bloquait toute restauration NuGet, Kazo Droid, décision 3 A). Son `wasm2/KazoOs/build/Versions.props` donne la version de tous les paquets `Kazo.Os.*` du dépôt et le `sdkCompatibility.minimumVersion` du manifeste de `OsX86.Feature`.

Règle de suivi (décision 266 A, 2026-11-15) : le dépôt suit les préliminaires de Kazo OS qui apportent une ADR de la série d'Os-x86 (`vX.Y.Z-preview.N`), puis la version stable dès sa publication sur nuget.org ; 3.4.0 a été publiée le jour même de la décision, le dépôt est donc passé directement de `v3.2.1` à `v3.4.0`. Changer de version, c'est déplacer le sous-module sur une autre étiquette (`git -C external/KazoOs checkout v<version>`) par une PR à part. La CI (`.github/scripts/check-kazoos-submodule.sh`) refuse un sous-module modifié ou qui n'est pas exactement sur l'étiquette `v<KazoOsVersion>` ; une étiquette préliminaire est acceptée telle quelle, puisque la version lue dans `Versions.props` en porte le suffixe.

Un build `Debug` réécrit des manifestes générés dans le sous-module : avant de pousser, `git -C external/KazoOs checkout -- .` les remet à l'état de l'étiquette.
