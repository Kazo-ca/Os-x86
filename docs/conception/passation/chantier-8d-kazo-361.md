# Chantier 8d (j0/8d-kazo-361) : note de passation (2026-12-01)

PR `j0/8d-kazo-361` → `j0/base`. Suite du chantier 8c ([note](chantier-8c-kazo-352.md)), décidée par
321 A : Kazo publie 3.6.1 avec le correctif de Kazo-ca/Os#642 (PR Kazo #643), puis Os-x86 et
BoxedWine l'épinglent, chacun par sa PR.

## Ce qui change

- **Kazo 3.6.1** épinglé : sous-module `external/KazoOs` sur `v3.6.1` (avant : `v3.5.2`). Le
  manifeste de la Feature et de ses enfants demande le SDK `3.6.1` (généré par la build).
- **Notes de version lues** :
  - 3.6.0 n'apporte qu'un outil de test (le banc `build/app-e2e` ouvre aussi une app dans le shell
    mobile, ADR 0281 de Kazo). Elle est publiée depuis `main`, sans le code des ADR 0249 et 0254 ;
    Os-x86 n'en a pas besoin.
  - 3.6.1 corrige #642 : une app qui dépend d'une Feature se construit et se lance dans les deux
    catalogues réduits, et le générateur de manifeste accepte les permissions de la Feature
    (KOSAPP0009) quand l'app déclare la dépendance.
- **Pas de changement de code** : aucune API qu'Os-x86 utilise ne change entre 3.5.2 et 3.6.1, et
  `ca.kazo.x86` n'a pas de dépendance. Le correctif sert surtout à BoxedWine, qui dépend de
  `ca.kazo.x86`.
- **Docs** : `README.md`, `features.md` et le changelog (fr, en) parlent de 3.6.1 ; la note du
  chantier 8c renvoie ici.

## Vérifié

- `dotnet build OsX86.sln -c Release -warnaserror` (paquets nuget.org 3.6.1) : 0 avertissement.
- Tests `unit` (`Category!=guest`) : 921 réussis, 1 ignoré ; couverture des lignes de 89,56 %
  (seuil 80 %). Même résultat en Debug, contre les sources du sous-module.
- `X86HostTests` et `FeatureChildLaunchTests` (le vrai registre paresseux de Kazo trouve
  `ca.kazo.x86.cli` et `ca.kazo.x86.host` avec leur Feature) : 8 réussis.
- Hôte de développement sur Kazo 3.6.1, session invitée neuve :
  - `systemctl status ca.kazo.x86.host`, première commande tapée, montre `active (running)` depuis la
    connexion ;
  - `x86 --version` répond ensuite `Os-x86 0.1.0`.

## Pas prouvé par ces essais

- La Feature installée par kazopkg ou le Store n'a pas été essayée dans un navigateur.
- Le cas de #642 (une app qui dépend de `ca.kazo.x86`) se vérifie du côté de BoxedWine, pas ici.
- Les tests `guest` : la CI les lance.

## Piège

Les paquets `Kazo.Os.*` d'une version arrivent sur nuget.org les uns après les autres, pendant le
workflow `release.yml` de Kazo. Une restauration faite trop tôt garde « introuvable » dans le cache
HTTP de NuGet : relancer avec `dotnet restore --no-http-cache`. Le sous-module de Kazo a aussi des
chemins trop longs pour Windows : `git -C external/KazoOs config core.longpaths true` avant de
changer d'étiquette.
