# Série 39 — Kazo 3.7.0 : `feature/base` dans `main` (360 à 366)

Posée le 2026-12-08 par la session Kazo du chantier 29, après étude et avant tout changement. `feature/base` (206714af) a 52 commits d'avance sur `main` (3.6.1), pour 333 fichiers ; `main` a 4 commits d'avance (correctif 3.6.1) ; la fusion d'essai donne deux conflits simples (manifeste du Terminal, `TestDefinitions.cs`). La version se publie par `build/Versions.props` et la fusion dans `main` (`release.yml` : tag, release GitHub, 42 paquets `Kazo.Os.*` sur nuget.org, image du serveur).

## 360. Numéro de version

Le SDK gagne de l'API publique sans rien retirer.

- A) 3.7.0, version stable. ✨(Recommandé)
- B) 3.7.0-preview.1 d'abord par `beta`, puis 3.7.0.
- C) 4.0.0.
- D) Autre : (Spécifiez)

## 361. Forme de la PR

- A) Chantier `feature/29-main-sync-and-release-3-7-0` depuis `feature/base` : fusion de `main` (3.6.1), conflits réglés, version 3.7.0 complète ; PR vers `feature/base`, puis PR `feature/base` → `main`. ✨(Recommandé)
- B) Trois PR : synchro de `main` dans `feature/base`, `feature/base` → `main`, puis `release/3.7.0` → `main`.
- C) Branche `release/3.7.0` depuis `main` qui fusionne `feature/base`, PR directe vers `main`.
- D) Autre : (Spécifiez)

## 362. Les 132 échecs unitaires locaux

Ils n'arrivent qu'en local sous Windows ; la CI Linux de `feature/base` est verte.

- A) Comparaison nom par nom avec `main` ; ceux qui échouent aussi sur `main` sont nommés dans la PR comme préexistants. ✨(Recommandé)
- B) A, plus une issue TODO pour les comprendre et les corriger plus tard.
- C) Les corriger avant la version.
- D) Autre : (Spécifiez)

## 363. Publication

- A) Automatique : la fusion dans `main` suffit ; la session vérifie le run de `release.yml`. ✨(Recommandé)
- B) Fusionner sans changer la version, publier plus tard par une PR `release/3.7.0`.
- C) Autre : (Spécifiez)

## 364. La branche `beta`

Elle est restée à 3.6.0-preview.1, avec 25 commits de retard sur `main`.

- A) Ne pas y toucher, issue TODO « resynchroniser beta après 3.7.0 ». ✨(Recommandé)
- B) Après la sortie, PR `main` → `beta` qui passe `beta` à 3.8.0-preview.1 (publie une préversion sur nuget.org).
- C) Autre : (Spécifiez)

## 365. `OsX86.Interface.dll` dans le paquet du Terminal

Le paquet `Kazo.Os.Apps.Terminal` embarque la version `0.1.0-alpha.e4b774d`, prise du flux local (333 B).

- A) La garder et le noter dans la PR et la mémoire ; le flux local partira quand Os-x86 publiera son paquet. ✨(Recommandé)
- B) Reconstruire le paquet du flux local depuis le dernier commit d'Os-x86.
- C) Attendre qu'Os-x86 publie `Os-x86.Interface` sur nuget.org.
- D) Autre : (Spécifiez)

## 366. `features.md`

Les 10 lignes des Features (ADR 0246 à 0255) sont codées mais encore « En cours de développement ».

- A) Les déplacer toutes dans une sous-section « Fonctionnalités installables (Features) » de « Fonctionnalités disponibles » ; le paragraphe sur Os-x86 et le tableau des apps portées restent en développement. ✨(Recommandé)
- B) Ne déplacer que les 6 nouvelles (0249, 0251 à 0255).
- C) Autre : (Spécifiez)

## Réponses

Réponse du 2026-12-08, tes mots : « 361. Je fusionne vers main avec une PR, mais feature/base c'est toi qui la gère. 362. b 364. b pour le reste je suis d'accord avec tes recommendations ».

- 360 **A**, 361 **A** (la PR vers `feature/base` est fusionnée de notre côté ; tu fusionnes la PR vers `main`), 362 **B**, 363 **A**, 364 **B**, 365 **A**, 366 **A**.
