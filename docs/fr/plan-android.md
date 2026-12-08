> [English version](../en/android-plan.md)

# Plan : Android dans Kazo OS par Os-x86

Proposé le 2026-12-08. Ce plan fait suite à l'évaluation de
[wasmdroid](https://github.com/Aditya1404Sal/wasmdroid), qui fait tourner Android 17 (LineageOS 24)
dans un onglet. Il ne contient **aucun code**. Les choix encore ouverts sont posés à l'usager dans
la conversation, et rappelés à la [section 7](#7-questions-ouvertes). Les ADR proposées sont dans
[`adr/`](adr/README.md).

## 1. Décisions déjà prises (2026-12-08)

| # | Question | Réponse |
| --- | --- | --- |
| A1 | Comment brancher Android dans Kazo OS | **A** : unkernel devient un second moteur `IEngine` d'Os-x86. Une app Android à part l'utilise par `Ix86`, comme BoxedWine. |
| A2 | Prochaine étape | **B** : directement le plan et les ADR, sans essai de mesure préalable. |
| A3 | Hébergement des images (environ 1,5 Go) | **B** : Kazo n'héberge rien et l'OS ne télécharge rien. L'app donne le lien de téléchargement, et l'usager choisit le fichier téléchargé au premier démarrage. |

**A1 remplace la décision 294 A** du 2026-11-18 ([série 26](../conception/serie-26-envoyee.md)) :
unkernel n'est plus seulement en veille. L'essai E18
([études prévues](../conception/etudes-prevues.md)) devient la mesure du chantier 2.

**Ce qui a changé depuis la décision 294** :

- unkernel exécute maintenant des programmes aarch64, et non plus riscv64.
- Les programmes x86-64 et i386 tournent par box64 (Debian) et qemu-user (Alpine).
- La variante Android existe.
- Son mode worker est encore marqué « expérimental » (README d'unkernel, 2026-12-08).

## 2. Ce qu'on reprend

**wasmdroid** (dépôt MIT, créé le 2026-12-06) repose sur **unkernel** (le fork
`Aditya1404Sal/unkernel`, branche `wasmdroid/v3`, d'après `pithings/unkernel`) :

- un vrai noyau Linux 7.x compilé en WebAssembly. Seul le code des programmes est émulé : du code
  aarch64 (arm64), traduit en wasm par un JIT ;
- une variante du noyau pour Android (binder, BPF, écran tactile) ;
- le rendu OpenGL ES d'Android par le pilote virgl de Mesa, rejoué sur WebGL2 par virglrenderer
  compilé en wasm ;
- un SDK JavaScript (`js/`) et une page (`web/`) sous licence **MIT**. Le noyau, l'émulateur et
  leurs correctifs sont sous **GPL-2.0** ;
- la page Android (`web/src/android*.ts`, MIT) : démarrage, écran tactile, boutons Retour,
  Accueil et Récents, installation d'un APK par `cmd package install`, et sauvegarde de la
  session par instantané.

**Limites constatées** (README de wasmdroid et d'unkernel, 2026-12-08) :

- **Navigateurs :** Chrome ou Edge sur ordinateur, ou Chrome sur Android. JSPI est nécessaire.
  Pas d'iPhone ni d'iPad.
- **Mémoire :** environ 3 Go pour l'onglet avec 4 processeurs (2 Gio pour l'invité,
  `MEMORY_MIB = 2048`).
- **Image :** une image système `android.erofs` de 900 Mo.
- **Démarrage :** un démarrage à froid prend environ une minute. L'instantané « déjà démarré » de
  wasmdroid est fait avec des outils qui ne sont pas publiés.
- **Apps :** arm64 seulement, avec les sept apps F-Droid de l'image. Pas de Google Play.
- **Réseau :** TCP seulement, par un serveur Wisp.

**Ce que unkernel apporte en plus à Os-x86** : Alpine et Debian aarch64 à vitesse wasm, et les
programmes Linux x86-64 par box64 ou qemu-user. C'est un candidat pour le palier « Linux x86-64
sur un moteur choisi après banc d'essai » (décision 4, plan du 2026-11-11 §3.4). Il ne fait
tourner ni Windows ni DOS : ces programmes restent sur v86.

## 3. Architecture

| Pièce | Rôle pour Android |
| --- | --- |
| **Kazo OS** | Aucun changement prévu (voir la section 5). |
| **Os-x86** (`ca.kazo.x86`) | Ajoute le moteur unkernel ([ADR 0001](adr/0001-second-engine-unkernel.md)), une session d'écran générique dans `Ix86` ([ADR 0002](adr/0002-generic-screen-session.md)), l'import d'une image depuis l'ordinateur de l'usager ([ADR 0003](adr/0003-images-brought-by-the-user.md)) et le réseau des invités unkernel par le relais ([ADR 0004](adr/0004-unkernel-guest-network.md)). Garde ses règles : VM par usager, budget de mémoire, rôle `x86:vm-manager`, pages d'administration, journal. Toujours **aucune fenêtre de VM** (décision 106). |
| **`Os-x86.Interface`** | Reste générique : il ne nomme ni Android ni Wine (décision 29 C). Il gagne la session d'écran et l'entrée standard d'un programme. |
| **App Android** (nom à choisir, Q7) | Une app Kazo ordinaire, comme BoxedWine. Elle affiche l'écran d'Android dans sa fenêtre, avec le toucher, le clavier, le son et les boutons Retour, Accueil et Récents. Elle guide le premier démarrage (« télécharger ici, puis choisir le fichier »). Elle installe les `.apk` (double-clic dans l'Explorateur, par association). Elle dépend d'Os-x86 (dépendance obligatoire, ADR 0248 de Kazo). |
| **Paquet Android** | Un fichier téléchargé par l'usager. Il contient le noyau Android d'unkernel (wasm), le rendu GL (wasm), `android.erofs` et un manifeste avec les empreintes. Il est construit par une CI et publié avec les sources (Q8). |

**Flux du premier démarrage :**

1. L'usager ouvre l'app. Os-x86 est une dépendance obligatoire, donc `Ix86` est là.
2. Aucun paquet Android n'est dans l'OPFS : l'app affiche le lien de téléchargement et un bouton
   « Choisir le fichier téléchargé ».
3. Os-x86 importe le fichier dans son dépôt d'images (ADR 0003). Le manifeste est validé avant
   toute écriture, et le SHA-256 est vérifié par morceau.
4. L'app crée sa VM Android par `Ix86` (profil `android`), la démarre et ouvre une session
   d'écran (ADR 0002).
5. Os-x86 démarre unkernel dans un Web Worker, avec l'image en lecture seule et le disque de
   données de la VM dans l'OPFS. Le réseau passe par le relais quand le serveur Kazo est là
   (ADR 0004).
6. L'écran d'accueil d'Android s'affiche après environ une minute à froid. Les démarrages
   suivants dépendent de Q5 (instantané, ou démarrage à froid à chaque fois).

## 4. Chantiers (série `android/base` d'Os-x86, puis le dépôt de l'app)

Les ADR passent avant le code : ce plan et les ADR 0001 à 0004 sont le chantier 1. Un chantier =
un fil, une branche `android/<n>-<sujet>`, une PR vers `android/base`.

| # | Chantier | Dépôt | Contenu | Démonstration |
| --- | --- | --- | --- | --- |
| 1 | Plan et ADR | Os-x86 | Ce document, ADR 0001 à 0004 | Revue |
| 2 | Moteur unkernel | Os-x86 | SDK MIT vendorisé et épinglé (outil comme `tools/v86/`), `UnkernelEngine : IEngine`, worker, consoles, états, budget de mémoire, détection de JSPI ; image Alpine aarch64 de test ; mesures de l'essai E18. Banc du palier x64 : un programme x86-64 par qemu-user ou box64, comparé à v86. | `x86 shell` sur une VM unkernel Alpine ; test `guest` |
| 3 | Import d'image | Os-x86 | Import d'un `File` choisi par l'usager vers `osx86/images/` (lecture en flux, SHA-256 par morceau, quota vérifié avant, recommencer en cas d'échec), type de paquet `unkernel` dans le manifeste, disque de données par VM dans l'OPFS | Import de 1 Go vérifié ; refus d'un fichier altéré |
| 4 | Réseau | Os-x86 | Réseau d'unkernel branché sur la passerelle d'Os-x86 : identité par flux, règles, fenêtre de permission, journal, relais de Kazo (ADR 0255 de Kazo) | Une page web dans l'invité ; « Refuser » bloque |
| 5 | Session d'écran | Os-x86 | `Ix86.OpenScreenAsync` : canevas, GPU (virgl sur WebGL2), toucher, clavier, molette, son avec volume et muet par VM, taille et densité ; entrée standard d'un programme (pour `cmd package install`) | Une app de test affiche l'écran d'une VM unkernel |
| 6 | Nouveau dépôt de l'app | App | Dépôt créé depuis le PC de l'usager (un fil cloud ne peut pas créer de dépôt), modèle `Os-AppTemplate`, sous-module Kazo OS, sous-module du fork unkernel | CI verte |
| 7 | Paquet Android | App (selon Q8) | CI qui construit le noyau Android, le rendu GL et `android.erofs` depuis le fork épinglé (Linux, root, montages en boucle), puis publie le paquet et les sources correspondantes (GPL : noyau, BusyBox, LineageOS, apps F-Droid) | Paquet publié et vérifiable |
| 8 | App Android | App | Fenêtre, assistant du premier démarrage, écran, toucher, boutons, son, installation des `.apk`, message clair dans les navigateurs non pris en charge | Android jusqu'à l'écran d'accueil dans Kazo OS ; un APK installé par double-clic |
| 9 | Instantané (selon Q5) | Os-x86 et app | `vm.snapshot` d'unkernel dans l'OPFS de la VM, restauré au démarrage, jeté quand le moteur ou l'image change (comme l'état de veille de v86, plan §13) | Second démarrage en quelques secondes |
| 10 | Store | App et Os-AppMarketPlace | Fiche, README = fiche du Store, lien « Essayer », publication | App dans le Store |

Les chantiers 2 à 5 peuvent avancer en parallèle après le chantier 1. Le chantier 8 dépend de 3,
5 et 7. L'ordre face aux jalons d'Os-x86 est la Q6.

## 5. Kazo OS : aucune ADR nécessaire pour l'instant

- **Le fichier de 900 Mo** ne passe pas par le système de fichiers de Kazo (128 Mio au plus par
  fichier, ADR 0245 de Kazo). Os-x86 le lit directement depuis le sélecteur de fichiers du
  navigateur et l'écrit dans son OPFS, là où il dépose déjà ses images téléchargées.
- **La dépendance de l'app envers Os-x86** existe déjà (ADR 0248 de Kazo).
- **L'association `.apk`** se déclare dans le manifeste de l'app, sans changement de Kazo.
- **Plus tard, peut-être** : le lot 3 du plan d'Os-x86 prévoit des ADR de Kazo pour le son (19)
  et pour le clavier tenu et la souris capturée (20). L'écran tactile d'Android n'exige pas de
  capturer la souris, et le son par VM se fait dans Os-x86 (essai E5).

## 6. Risques à vérifier au chantier 2

- **Mode worker d'unkernel.** Les disques et le réseau sont donnés au worker sous forme de
  descriptions (`{ kind: "data" }`, `{ kind: "wisp" }`), pas d'objets. Os-x86 doit fournir ses
  propres disques OPFS (chemins par usager et par VM) et son propre réseau. Si le SDK ne le
  permet pas, deux voies : un petit correctif du fork, publié, ou un pont par `MessagePort`.
- **Mémoire.** Kazo OS (Blazor) et une VM Android de 2 Gio partagent l'onglet. Le budget de
  mémoire d'Os-x86 (décision 165 A) doit refuser un démarrage qui ne tient pas, au lieu de
  laisser l'onglet tomber.
- **Isolation cross-origin.** Plusieurs processeurs demandent `SharedArrayBuffer`. Kazo OS l'a
  (COOP `same-origin`, COEP `credentialless`), mais pas sur `localhost` sans service worker.
  Sans elle, la VM tourne sur un seul processeur.
- **Jeunesse du projet.** wasmdroid a deux jours et unkernel moins d'un mois. On épingle un commit
  précis, et chaque mise à jour se fait par une PR à part, comme pour v86.
- **Licences.** Voir l'ADR 0001 (Q4) et l'obligation de publier les sources des parties GPL à
  côté du paquet (ADR 0003).
- **Marques.** « Android » est une marque de Google, et « LineageOS » le nom d'un projet qui le
  protège. Le nom de l'app est la Q7.

## 7. Questions ouvertes

Posées dans la conversation le 2026-12-08, avec leur contexte, leurs choix et leurs conséquences.
Rien de ce qui dépend des réponses n'est commencé.

- **Q4** : comment livrer le noyau wasm (GPL-2.0) d'unkernel, à côté d'Os-x86 qui est MIT
  (ADR 0001).
- **Q5** : démarrer à froid à chaque fois, ou garder un instantané après le premier démarrage
  (chantier 9).
- **Q6** : l'ordre des chantiers face aux jalons J1 et J2 d'Os-x86.
- **Q7** : le nom, l'identifiant et le dépôt de l'app.
- **Q8** : qui construit et publie le paquet Android que l'usager télécharge (ADR 0003).
