# Chantier 8e (j0/8e-kazo-370) : note de passation (2026-12-13)

PR `j0/8e-kazo-370` → `j0/base`. Suite du chantier 8d ([note](chantier-8d-kazo-361.md)), décidée par
368 A : Kazo 3.7.0 est publiée le 2026-12-10 (étiquette `v3.7.0`, commit `fac45197`, 46 paquets
`Kazo.Os.*` sur nuget.org). Os-x86 l'épingle, puis BoxedWine ; viennent ensuite les chantiers 10
et 11 (shell), puis 12 et 7.

## Ce qui change

- **Kazo 3.7.0** épinglé : sous-module `external/KazoOs` sur `v3.7.0` (avant : `v3.6.1`). Le
  manifeste de la Feature et de ses enfants demande le SDK `3.7.0` (régénéré par la build).
- **ASP.NET Core 10.0.16** : `Kazo.Os.Ecosystem.Host` 3.7.0 demande
  `Microsoft.AspNetCore.Components.WebAssembly` ≥ 10.0.16 (commit Kazo `d0484159`). Avec 10.0.14,
  la build échoue en NU1605 (version inférieure). `Microsoft.AspNetCore.Components.WebAssembly`, son
  `DevServer` et `Microsoft.JSInterop` passent donc de 10.0.14 à 10.0.16. Ce changement corrige aussi
  l'alerte GHSA-rqwp-67g9-2w53 (CVE-2026-136568, publiée le 2026-12-10), qui rend la CI de
  `j0/base` rouge depuis le 2026-12-11 : NU1903 sur `Microsoft.Extensions.Validation` 10.0.14, en
  erreur à cause de `-warnaserror`.
- **Image `linux-base`** : Alpine a remplacé le paquet épinglé pendant la PR (la CI des images
  échouait à la vérification des noms après `apk fetch`). `linux-virt` passe de 6.18.66-r0 à
  6.18.67-r0 (`images/linux-base/Dockerfile`, `images.md`), comme aux chantiers 8b et 8d ;
  `busybox` 1.37.0-r32 et `musl` 1.2.6-r3 ne changent pas. `wine` part de cette image.
- **Pas de nouvelle API utilisée** : Os-x86 ne branche ni la route du shell, ni le relais, ni les
  rôles. Ce sera le travail des chantiers 10, 11, 12 et 7.
- **Docs** : `README.md`, `features.md` et le changelog (fr, en) parlent de 3.7.0. La colonne
  « Chantier » des deux lignes « En cours » qui attendaient les ADR Kazo 0251, 0252 et 0255 dit
  maintenant que ces ADR sont publiées dans 3.7.0. La note du chantier 8d renvoie ici.

## API publique de Kazo entre 3.6.1 et 3.7.0

Comparaison des `PublicAPI.Shipped.txt` entre `v3.6.1` et `v3.7.0` : 1 052 lignes ajoutées et une
seule retirée, `Kazo.Os.Platform.Core.Roles.FeatureOperationTickets.Issue(...)`. Os-x86 ne l'utilise
pas, et `Platform.Core` n'est pas un paquet du SDK.

- `AppSdk` (380 lignes ajoutées) :
  - ADR 0251 : `KazoShellProgram`, `ProgramLaunch`, `ProgramDetail`, `FormatDetection`,
    `IKazoShellProgramHost` ;
  - ADR 0252 : `TerminalKey` (F1 à F12, Insert, Tab, Break), `TerminalCell`, `TerminalColor`,
    `TerminalCellStyle`, `TerminalScreenFrame.FromCells`, `TerminalSessionOptions`, et des membres
    par défaut sur `IFullScreenTerminalSession` ;
  - ADR 0254 : `KazoUserEvent`, `KazoUserEventEntry`, `KazoUserEventFilter`, `UserEvents` ;
  - ADR 0255 : `KazoRelayIdentities`, `KazoRelayIdentityDecision`, `KazoRelayAuditEntry`,
    `IAppNetworkGateway`.
- `App.Abstractions` (110 lignes ajoutées) :
  - ADR 0251 : `FormatDetector`, `AppFormatDetectorManifest`, `FileHandlerActions` ;
  - ADR 0253 : `KazoIntentSender`, `KazoIntentSenderKind` ;
  - pages de réglages : `SettingsPage`, `SettingsPageOptions`, `ShowSettingsPageIntent` ;
  - la permission `events.write`.
- `AppSdk.Terminal` (84 lignes ajoutées) : `KazoVtConsole`, `ITerminalConsoleStream`,
  `ITerminalTabProvider`, `TerminalConsoleTab`, `TerminalTabChoice`, et
  `TerminalPanel.ProgramHost` et `TerminalTabs.ProgramHost` et `TabProvider`.

Tout est ajouté : la build `-warnaserror` passe sans changer de code, Release comme Debug.

## Le paquet `Kazo.Os.Apps.Terminal` et `OsX86.Interface`

Kazo 3.7.0 embarque `OsX86.Interface.dll` dans le paquet du Terminal (`lib/net10.0`, à côté de
`Kazo.Os.Apps.Terminal.dll`). Cette copie est prise du flux local `wasm2/KazoOs/local-feed`, paquet
`Os-x86.Interface` `0.1.0-alpha.e4b774d` (réponse 333 B, ADR 0290 de Kazo). L'hôte `OsX86.Os`
référence à la fois ce paquet et `OsX86.Feature`, qui passe par `OsX86` jusqu'au projet
`OsX86.Interface`. Les deux fichiers ont le même nom d'assembly et la même version (0.1.0.0).

Constat, **non réglé dans ce chantier** :

- La build ne signale rien (0 avertissement), mais **en Release** (paquets nuget.org, ce que
  construisent la CI et le Store), c'est **la copie du paquet du Terminal** qui finit dans
  `src/OsX86.Os/bin/Release/net10.0/OsX86.Interface.dll`, et donc dans le `_framework` de l'hôte. Le
  projet `OsX86.Interface` d'Os-x86 n'y arrive pas. En Debug (sources du sous-module), c'est
  l'inverse : la copie du projet gagne. Les tests prennent la copie du projet dans les deux cas.
- Aujourd'hui, c'est sans effet : le commit `e4b774d` d'Os-x86 est un ancêtre de `j0/base`, et
  `src/OsX86.Interface` n'a pas changé depuis. Les deux copies viennent du même code source.
- Le risque : dès qu'un chantier changera `Ix86` ou ses types (le chantier 10 avec la route du shell,
  par exemple), l'hôte de développement chargera encore l'ancien contrat du Terminal. On aurait alors
  un `MissingMethodException` ou un `TypeLoadException` dans l'hôte, alors que les tests passent.
- Pistes, à décider plus tard :
  - Os-x86 publie `Os-x86.Interface` sur nuget.org, et Kazo le prend comme vraie dépendance ;
  - l'hôte retire la copie du Terminal au profit de celle du projet (une cible MSBuild) ;
  - Kazo met à jour son flux local à chaque changement du contrat.

## Vérifié

- `dotnet build OsX86.sln -c Release -warnaserror` (paquets nuget.org 3.7.0, audit NuGet actif) :
  0 avertissement, 0 erreur. Sur `j0/base` (3.6.1), la même commande échoue aujourd'hui en NU1903.
- Tests `unit` (`Category!=guest`), Release, comparés nom par nom avec `j0/base` (build refaite avec
  `-p:NuGetAudit=false` pour contourner NU1903) :
  - 918 réussis et 4 ignorés des deux côtés ;
  - les mêmes noms, aucun résultat changé ;
  - les 4 ignorés sont les `PackedManifestsTests`, qui demandent des images construites ;
  - couverture des lignes : 89,57 % des deux côtés (seuil 80 %).
- Même build et mêmes tests en Debug, contre les sources du sous-module (le Terminal y restaure
  `Os-x86.Interface` depuis le `local-feed` du sous-module) : 0 avertissement ; 918 réussis et
  4 ignorés, les mêmes noms qu'en Release.
- Hôte de développement Release sur Kazo 3.7.0, session invitée neuve, dans le Terminal de 3.7.0 :
  - `systemctl status ca.kazo.x86.host` montre `active (running)` depuis la connexion ;
  - `x86 --version` répond `Os-x86 0.1.0` ;
  - la console du navigateur ne montre que les 404 des fichiers facultatifs de l'hôte
    (`version.json`, `whats-new.json`, `kazoos-host.json`).

## Pas prouvé par ces essais

- La Feature installée par kazopkg ou le Store n'a pas été essayée dans un navigateur.
- Le Terminal de 3.7.0 déclare une dépendance facultative à `ca.kazo.x86` (permissions
  `x86.programs.launch` et `x86.vm.use`) et apporte `X86ProgramHost` et `X86TabProvider`. Avec la
  Feature présente dans l'hôte, ces classes appellent désormais `Ix86`. Ce chemin n'a pas été essayé
  ici (339 A : essai réel prévu dans Os-x86 après une version de Kazo, c'est-à-dire aux chantiers 10
  et 11).
- Les tests `guest` : la CI les lance.
- L'image avec le nouveau `linux-virt` n'a pas été construite en local : la CI des images la
  construit et l'essaie.

## Piège

Comme en 8d : `git -C external/KazoOs config core.longpaths true` avant de changer d'étiquette, et
`dotnet restore --no-http-cache` si une restauration faite pendant la publication de Kazo a gardé
« introuvable » dans le cache. En plus, en 3.7.0, une version d'ASP.NET Core plus basse que celle
qu'exige Kazo bloque la build en NU1605 : aligner les paquets ASP.NET d'Os-x86 sur ceux de
`Kazo.Os.Ecosystem.Host`.
