# Jalon 0 — où on en est (2026-12-08)

**Repris le 2026-11-14**, après une pause du 12 au 14 novembre. Les sessions de travail tournent sur Opus 5.5 ; Fable est réservé aux analyses.

Résumé simple, tenu à jour à chaque fusion. Le détail est dans [jalon-0-execution.md](jalon-0-execution.md).

## Fait

**Conception** : terminée. 262 décisions numérotées, 17 séries de questions répondues, plan et registre validés.

**Kazo (dépôt Kazo-ca/Os, série `feature/base`)**
- 13 ADR écrites et fusionnées (les trois premières renumérotées 0260 à 0262 par Kazo, les autres 0246 à 0255), plus l'ajustement 0256.
- Code de l'ADR 0260 (ex-0243), le type d'app « Feature » : fusionné (PR #449).
- Catalogue du Store avec le champ `kind` (256 B) : documentation fusionnée (Os-AppMarketPlace #20), code fusionné avec #450.
- Code de l'ADR 0261 (ex-0244), bibliothèques partagées, avec l'ADR d'ajustement 0256 (série 17) : fusionné (PR #450), avec le code du champ `kind`.
- Code de l'ADR 0262 (ex-0245), services des Features et `GetServiceAsync<T>()` : fusionné (PR #541).
- Code de l'ADR 0246, permissions déclarées par un fournisseur : fusionné (PR #570, série 19).
- Code de l'ADR 0248, résolution des dépendances par le Store et kazopkg : fusionné (PR #588, série 20).
- Code de l'ADR 0250, persistance et éviction du stockage : fusionné (PR #594, série 21).
- Code de l'ADR 0247, rôles déclarés par une Feature, avec l'ajustement 0283 (`KazoUser.IsInRole`) : fusionné (PR #604, séries 22 et 23). Issue de suivi : Kazo-ca/Os#607.
- Kazo 3.5.0 publiée le 2026-11-17 (Kazo #613 puis #615) : code des ADR 0246, 0248, 0250, 0247 et 0283, plus les fournisseurs de fichiers tiers (ADR 0282, 0284). C'est la version que le chantier 8 épinglera.
- Kazo 3.5.1 publiée le 2026-11-18 : correctif de l'issue #621 (enfants de Feature non lançables), PR #622 dans `main` et #623 dans `feature/base` (292 B).
- Kazo 3.5.2 publiée le 2026-11-18 : correctif de l'issue #625, les services automatiques du catalogue démarrent à la connexion même si leur code n'est pas chargé, `kazowebd` passe en manuel, une Feature règle ses services (ADR 0286, 295 C) ; PR #629 dans `main` et #630 dans `feature/base`. TODO Kazo : #626 (onglet Services de System Monitor), #627 (service fourni par une app), #628 (apps de démarrage).
- Code de l'ADR 0249, section « Fonctionnalités » des Paramètres, avec l'ADR d'ajustement 0285 : fusionné dans `feature/base` (PR #617) le 2026-11-17  ; [série 24](serie-24-envoyee.md) répondue le 2026-11-20 (283 B demande un correctif, 284 à 286 A).
- Code de l'ADR 0254, événements par usager (journal personnel, 137 ; séries [28](serie-28-envoyee.md) à [30](serie-30-envoyee.md)) : fusionné dans `feature/base` (PR #631) le 2026-11-24. TODO Kazo : #632 (protection du journal).
- Correctif 283 B (chantier 23), désactiver une Feature sans la désinstaller ([série 32](serie-32-envoyee.md)) : fusionné dans `feature/base` (PR #641) le 2026-11-30. Son ADR 0287 doit devenir 0288 : `todo-wins/base` a fusionné une autre ADR 0287 avant elle.
- Kazo 3.6.0 publiée le 2026-11-25 depuis `main`, sans le code des ADR 0249 et 0254 ni le correctif 283 B.
- Synchro de `main` (3.6.0) dans `feature/base`, avec l'ADR 0287 du correctif 283 B renumérotée 0288 : fusionnée (PR #644, commit de fusion) le 2026-12-01.
- Correctif 321 A ([série 33](serie-33-envoyee.md), issue #642, dépendances des Features dans les deux catalogues réduits) : fusionné dans `main` (PR #643, version 3.6.1) et dans `feature/base` (PR #645) le 2026-12-01. La publication de la 3.6.1 suit la vérification de `main`.
- Code de l'ADR 0251, route du shell vers les apps à capacité d'exécution ([série 34](serie-34-envoyee.md), 312 à 316 et 318 A, 317 B), avec l'ADR d'ajustement 0289 : fusionné dans `feature/base` (PR #646) le 2026-12-01. La route n'a été essayée ni dans un navigateur, ni dans un vrai worker, ni avec BoxedWine.
- Code de l'ADR 0252, le Terminal affiche un programme invité ([série 35](serie-35-envoyee.md), 330 à 336, 338 et 339 A, 337 sans bouton « Arrêter »), avec l'ADR d'ajustement 0290 : fusionné dans `feature/base` (PR #647) le 2026-12-02. Mode flux, `KazoVtConsole`, `KazoConsole.Terminal`, `X86ProgramHost`, onglets par VM ; `Os-x86.Interface` pris d'un flux local (`wasm2/KazoOs/local-feed/`, commit Os-x86 `e4b774d`). Pas encore essayé avec Os-x86 ni BoxedWine.
- Code de l'ADR 0253, expéditeur marqué ([série 37](serie-37-envoyee.md), 340 à 345 A), avec l'ADR d'ajustement 0291 : fusionné dans `feature/base` (PR #648, commit `ab2bf0bc`) le 2026-12-07. `IAppExecutionContext.Sender`, `AppIntentDelivery.Sender`, ligne syslog `apps: launched`, propriété `sender-kind` du journal de l'usager.
- Code de l'ADR 0255, relais des identités et décisions d'une Feature ([série 38](serie-38-envoyee.md), 350 à 359 A), avec l'ADR d'ajustement 0292 : fusionné dans `feature/base` (PR #649, commit `206714af`) le 2026-12-08. `FlowIdentity`, codes de fermeture `4004` et `4003`, `POST /api/proxy/grants`, domaine `proxy-identities`, `KazoRelayIdentities.DecideAsync` et `RevokeAsync`, `KazoRelayAudit.ReadAsync`. Tests unitaires et E2E : aucun échec nouveau par rapport à `feature/base`.
- **Kazo 3.7.0** publiée le 2026-12-10 ([série 39](serie-39-envoyee.md)) : chantier 29 (PR #650 dans `feature/base`, commit `db2162df`), puis PR #652 `feature/base` → `main` fusionnée par toi (commit `fac45197`, tag `v3.7.0`). Release GitHub, 46 paquets `Kazo.Os.*` sur nuget.org, image `ghcr.io/kazo-ca/kazoos-server:3.7.0`. Elle contient le code des ADR 0249 et 0251 à 0255. Tests : aucun échec propre à la branche ; échecs communs avec `main` suivis dans l'issue Kazo #651 ; `TrimmedPublish` reste à passer sous Linux. La PR Kazo #660 (ADR 0293, icônes des types de fichier) est entrée dans `main` juste après : prochain ADR libre 0294.
- Tout ce code est dans `main` de Kazo et publié en `v3.4.0-preview.2` à `.4`.

**BoxedWine (dépôt Kazo-ca/Os-App-BoxedWine, série `j0/base`)**
- Chantier 13, BoxedWine minimal (associations `.exe`, `.com`, `.bat`, `.cmd`, `.msi`, lancement par `Ix86`, console, tutoriel, `BoxedWine.Lib`, licence MIT) : fusionné (PR #2) le 2026-11-24. L'app ne se lançait pas dans Kazo 3.5.2, à cause d'un défaut de Kazo (question 321, [série 33](serie-33-envoyee.md)) ; corrigé par Kazo 3.6.1 (chantier 13b). Sa démonstration par le terminal (`./setup.exe`) attend le code Kazo de l'ADR 0251.
- Chantier 13b, Kazo 3.6.1 épinglé (321 A), sous-module Os-x86 sur `6f4c3558` (même Kazo des deux côtés, contrôle de CI strict), contournement `build/FeaturePermissions.targets` retiré : fusionné (PR #3) le 2026-12-01. **BoxedWine se lance dans Kazo 3.6.1** avec la dépendance obligatoire ; double-clic sur `setup.exe` : sortie et code 7 ; Ctrl+C sur `osx86-hello --wait` : code 58. [Série 36](serie-36-envoyee.md) : hôte de l'essai dans le dépôt par une PR à part (327 A), essai automatisé plus tard (329 A, issue #4).
- Chantier 13c, hôte de développement `src/BoxedWine.Os` (Kazo 3.6.1, Feature Os-x86 du sous-module, packs servis depuis `external/Os-x86/images/build`), construit en CI, page « Essayer BoxedWine » (fr, en) : fusionné (PR #5) le 2026-12-01.

**Os-x86 (dépôt Kazo-ca/Os-x86, série `j0/base`)**
- Chantier 8d, Kazo 3.6.1 épinglé (321 A), sans changement de code ; `linux-virt` 6.18.66-r0 et `busybox` 1.37.0-r32, les versions épinglées n'étant plus sur le miroir Alpine ; délai donné au testhost pour écrire la couverture en CI : fusionné (PR #21) le 2026-12-01.
- Chantier 8c, Kazo 3.5.2 épinglé ; le service `ca.kazo.x86.host` démarre seul à la connexion, test `X86HostTests`, limite retirée de la doc : fusionné (PR #20) le 2026-11-18.
- Chantier 8b, Kazo 3.5.1 épinglé, contournement de #621 retiré, `linux-virt` 6.18.64-r0 ; limite du service à la connexion documentée (293 A) : fusionné (PR #19) le 2026-11-18.
- Chantier 8, la commande `x86` devient la Feature `ca.kazo.x86` (Kazo 3.5.0 épinglé, permissions et rôle `x86:vm-manager` déclarés, `Ix86` résolu par `GetServiceAsync`, état par usager dans l'OPFS, enfant de service `ca.kazo.x86.host`, avertissement d'éviction localisé ; [série 25](serie-25-envoyee.md)) : fusionné (PR #18) le 2026-11-18.
- Chantier 1, squelette : solution, projets, hôte de développement, CI, identifiant `ca.kazo.x86`.
- Chantier 2, moteur : v86 vendorisé dans un Web Worker, console série, ports virtio-console, `IEngine`.
- Chantier 3, stockage : manifeste d'image, téléchargement vérifié par morceaux de 32 Mio avec reprise, dépôt dans l'OPFS, verrou, formats versionnés.
- Chantier 4, images : outil de paquetage zstd, recettes `linux-base` (Debian i386, 73 Mo), Alpine de test (15 Mo), FreeDOS (17 Mo), durcissement et son test, publication préparée.
- Chantier 5, agent : agent invité en C statique dans l'image, client C# du protocole, consoles, tests dans l'image Alpine.
- Chantier 1c, Kazo épinglé sur `v3.4.0` stable (266 A) : fusionné (PR #10).
- Chantier 10b, une ligne tapée arrive toujours au programme Windows (console Wine en mode brut à l'ouverture) : fusionné (PR #17).
- Chantier 12, réseau privé entre VM, espace réseau par préfixe, règles, limites et journal, `x86 rules`, scénario de la fenêtre avec un relais de test : fusionné (PR #16).
- Chantier 11, programmes DOS texte au terminal par `x86 run` (VM FreeDOS sans agent, touche jusqu'à l'écran 48 ms) : fusionné (PR #15).
- Chantier 10, préfixes, détection du type de programme, `x86 detect`, `x86 run` avec console, code de sortie et Ctrl+C (premier `x86 run` 37 s téléchargement compris, second 3,4 s) : fusionné (PR #14).
- Chantier 9, image Wine (WineHQ 11.0 i386, Mono, Gecko, bouteille gabarit, préchargement ; premier programme 13 à 17 s après l'invite ; 349 Mio) : fusionné (PR #12).
- Chantier 6c, connexion de l'agent qui accepte une réponse tardive, tests VM stables : fusionné (PR #13).
- Chantier 6b, `linux-base` image par défaut de `x86 vm create` et `x86 shell`, source d'images configurable, couche d'écriture par VM : fusionné (PR #11).
- Chantier 6, registre des VM par usager, cycle de vie, budget de mémoire, profils `.x86profile`, `x86 vm`, `x86 shell` par l'agent : fusionné (PR #9).
- Chantier 6a, disque `hda` depuis l'OPFS : `linux-base` démarre avec son agent (22 contrôles sur 22), couche d'écriture, FreeDOS démarre : fusionné (PR #8).

## En cours

- **Kazo 3.6.1** : publiée le 2026-12-01 ; Os-x86 et BoxedWine l'épinglent (voir « Fait »).
  - L'issue Kazo #642 reste ouverte : la PR ne la ferme pas d'elle-même.
- **Kazo `beta` en 3.8.0-preview.1** (364 B) : PR Kazo-ca/Os#675 (`main` → `beta`), CI en cours, à fusionner par toi ; elle publie une préversion sur nuget.org.

## Reste à faire

**Os-x86, étape a (Linux)**
- Chantier 7, pages d'administration et rôle (débloqué : Kazo 3.7.0).

**Os-x86, étape b (Windows et DOS console)**
- Chantier 10, suite : `./hello.exe` tapé dans le shell de Kazo (débloqué : Kazo 3.7.0).
- Chantier 11, suite : programme DOS tapé dans le shell de Kazo (débloqué : Kazo 3.7.0).
- Chantier 12, suite : relais réel de Kazo et fenêtre de permission (débloqué : Kazo 3.7.0).

**Kazo** : le code des ADR 0249 et 0251 à 0255, un chantier par ADR, dans l'ordre 0249 (fait, dans `feature/base`, avec son correctif 283 B), 0254 (fait, dans `feature/base`), 0251 (fait, dans `feature/base`), 0252 (fait, dans `feature/base`), 0253 (fait, dans `feature/base`), 0255 (fait, dans `feature/base`) : tout est publié dans Kazo 3.7.0.

**À régler par toi**
- Activer GitHub Pages sur Os-x86 (source « GitHub Actions ») et la variable `OSX86_PUBLISH_PAGES=true`.
- Fournir l'origine R2 et les secrets `OSX86_R2_*` quand les vraies images seront prêtes.

## Démonstration de fin de jalon 0

`x86 shell` ouvre un shell depuis le terminal ; `./hello.exe` écrit dans le terminal ; un programme DOS texte tourne ; une connexion réseau ouvre la fenêtre de permission ; un admin voit la page VM des Paramètres.
