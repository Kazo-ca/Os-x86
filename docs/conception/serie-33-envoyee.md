# Série 33 — BoxedWine minimal, chantier 13 (320 à 325)

Écrite par la session BoxedWine dans la PR Kazo-ca/Os-App-BoxedWine#2 (fusionnée le 2026-11-24) et posée ici le 2026-11-30. Rien n'est accepté par défaut. La PR applique déjà la recommandation des questions 320, 322, 323 et 325 ; une autre réponse demandera un correctif. Pour 321 et 324, rien n'est fait dans Kazo ni sur la description du dépôt.

Vérifié dans le code le 2026-11-30 : les deux défauts de la question 321 sont encore dans Kazo 3.6.0 et dans `feature/base` (`4b23686a`). L'option A de 321 disait « version 3.5.3 » ; elle dit maintenant 3.6.1, parce que Kazo 3.6.0 est publiée depuis.

## 320. Contrats d'Os-x86 dans BoxedWine.

Os-x86 ne publie pas encore le paquet `Os-x86.Interface`. La PR applique A.
- A) Sous-module `external/Os-x86` épinglé sur un commit de son `j0/base`, référence au projet `OsX86.Interface` ; passage au paquet NuGet à la première publication d'Os-x86. ✨(Recommandé)
- B) Publier dès maintenant une préversion d'`Os-x86.Interface` sur nuget.org depuis Os-x86, et la référencer en paquet.
- C) Copier les sources des contrats dans ce dépôt.
- D) Autre : (Spécifiez)

## 321. Les deux défauts de Kazo (générateur de manifeste, registre paresseux) ?

Sans correctif, BoxedWine ne se lance pas dans Kazo (défaut 2). Précédents : 291 B et 293 A.
- A) Issue et correctif dans Kazo pour les deux, version 3.6.1, épinglage de BoxedWine et d'Os-x86 ; d'ici là, le contournement du générateur reste ici et la dépendance reste obligatoire. ✨(Recommandé)
- B) Même correctif, et en attendant déclarer la dépendance facultative (BoxedWine se lance, mais l'installer n'installe plus Os-x86, contraire à 72.10 et à l'ADR 0248).
- C) Autre : (Spécifiez)

## 322. Console de BoxedWine au jalon 0 ?

Aujourd'hui en mode ligne (texte, ligne tapée, Ctrl+C), comme `x86 run`.
- A) Mode ligne au jalon 0 ; émulateur VT quand l'ADR 0252 en donne un au Terminal, réutilisé par BoxedWine. ✨(Recommandé)
- B) Vendoriser xterm.js (MIT) dans BoxedWine dès maintenant.
- C) Autre : (Spécifiez)

## 323. Tutoriel : avant le programme demandé, et vouvoiement ?

Au premier lancement, il s'ouvre avant le programme, qui attend sa fermeture ; textes en vouvoiement, comme l'interface de Kazo.
- A) Garder ainsi. ✨(Recommandé)
- B) Lancer le programme tout de suite et afficher le tutoriel par-dessus.
- C) Tutoiement dans BoxedWine.
- D) Autre : (Spécifiez)

## 324. Nouvelle description du dépôt GitHub (aujourd'hui « BoxedWine implementation for HackerOs ») ?

C'est un réglage du dépôt : rien n'est changé avant ta réponse. Os-App-AI a une description française.
- A) « BoxedWine : application de Kazo OS qui lance les programmes Windows et DOS avec Os-x86 » ✨(Recommandé)
- B) « BoxedWine: the Kazo OS app that runs Windows and DOS programs with Os-x86 »
- C) Les deux, séparées par « / ».
- D) Autre : (Spécifiez)

## 325. `boxedwine setup.exe` au Terminal (163 A : console dans le terminal) ?

Le Terminal attend la fermeture de la fenêtre, mais la console est dans la fenêtre.
- A) Au jalon 0, console dans la fenêtre ; console au Terminal quand l'ADR 0252 permet au Terminal d'exécuter lui-même le programme par `Ix86` (route de l'ADR 0251 §4). ✨(Recommandé)
- B) Relayer aussi la sortie aux flux du shell dès maintenant (mode ligne), en plus de la fenêtre.
- C) Autre : (Spécifiez)

## Réponses

Réponse du 2026-11-30, commune aux séries 33 et 34. Tes mots : « 317. b » puis « Pour le reste je suis d'accord avec tes recommendations ».

- 320 à 325 : **A** partout.
- 321 : l'issue et le correctif se font dans la session Kazo, version 3.6.1, avant le code de l'ADR 0251. Cet ordre vient de la session d'origine, pas de ta réponse.
- 324 : la description du dépôt est changée le 2026-11-30.
