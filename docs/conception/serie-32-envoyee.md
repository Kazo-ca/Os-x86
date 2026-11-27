# Série 32 — Désactiver une Feature sans la désinstaller (306 à 311)

Posée le 2026-11-20 dans la session Kazo, avant le code du correctif 283 B (série 24). L'ADR d'ajustement porte le numéro 0287. Rien n'est accepté par défaut.

Aujourd'hui, « désactiver » une Feature dans « Fonctionnalités installées », c'est la désinstaller au sens de l'ADR 0048 : la Feature est inscrite dans `/etc/kazoos/apps.config`, ses enfants et les apps qui en dépendent sont arrêtés et cachés, et le paquet reste sur le disque. Avec 283 B, « désactivée » devient un état distinct : la Feature reste « installée » pour le Store et pour `kazopkg`.

## 306. Qui peut désactiver, et pour qui ?

- A) ✨(Recommandé) Un administrateur seulement, pour toute la machine. L'état va dans un document système, `/etc/kazoos/features.config`, et l'administrateur s'authentifie comme pour la ligne d'installation actuelle.
- B) Un administrateur pour la machine, et chaque usager pour lui-même (`~/.config/kazoos/features.config`), comme les deux couches d'`apps.config`.
- C) Chaque usager pour lui-même seulement.
- D) Autre : (Spécifiez)

## 307. Les processus en cours d'une Feature qu'on désactive

Il s'agit des services démarrés, des enfants, des pages ouvertes dans les Paramètres et des commandes.

- A) ✨(Recommandé) Ils sont arrêtés comme à la désinstallation : arrêt propre, puis forcé après le délai de grâce (ADR 0097 §5), avec la liste des processus montrée avant de confirmer. Réactiver relance les services en mode automatique (ADR 0286), sans attendre une nouvelle connexion.
- B) Même arrêt, mais réactiver ne relance rien : les services repartent à la prochaine connexion.
- C) On les laisse tourner jusqu'à la fin de la session ; seuls les nouveaux lancements sont refusés.
- D) Autre : (Spécifiez)

## 308. Les apps qui dépendent de la Feature

Par exemple, BoxedWine dépend de `ca.kazo.x86`.

- A) ✨(Recommandé) Elles sont désactivées avec elle, cachées et arrêtées. On les liste avant de confirmer, comme pour une désinstallation (ADR 0248 §3), et réactiver la Feature les remet aussi en service. Le calcul de cascade existe déjà.
- B) Elles restent visibles, mais refusent de démarrer avec le message « Os-x86 est désactivée ».
- C) On refuse de désactiver la Feature tant qu'une app installée en dépend.
- D) Autre : (Spécifiez)

## 309. Une commande au terminal

- A) ✨(Recommandé) Oui : `sudo kazopkg disable <id>` et `sudo kazopkg enable <id>`, avec la même confirmation que dans les Paramètres. `kazopkg list` et `kazopkg info` montrent l'état « désactivée ».
- B) Non : on le fait par les Paramètres seulement.
- C) Autre : (Spécifiez)

## 310. Une mise à jour d'une Feature désactivée (Store ou `kazopkg update`)

- A) ✨(Recommandé) La mise à jour s'installe, et la Feature reste désactivée.
- B) La mise à jour la réactive.
- C) La mise à jour est refusée tant que la Feature est désactivée.
- D) Autre : (Spécifiez)

## 311. Les boutons de la carte d'une Feature dans « Fonctionnalités installées »

- A) ✨(Recommandé) *Activer* ou *Désactiver*, *Détails* et *Ouvrir dans le Store*. Pour la retirer, la page rappelle d'utiliser le Store ou `sudo kazopkg remove --system <id>`, comme aujourd'hui. Une Feature déjà inscrite dans `apps.config` reste montrée « désinstallée », avec *Réinstaller*.
- B) Les mêmes, plus un bouton *Désinstaller* dans la page.
- C) Autre : (Spécifiez)

## Réponses

Réponse du 2026-11-20, donnée dans la session Kazo. Tes mots : « ok, recommandés ».

- 306 à 311 : **A** partout. Le code est dans la PR Kazo-ca/Os#641 (chantier 23, ADR 0287), vers `feature/base`.
