# Série 35 — Le Terminal affiche un programme invité (330 à 339)

Posée le 2026-12-01 par la session Kazo du chantier 26, avant le code de l'ADR Kazo 0252. Branche de départ : `feature/base` 30b13d20, avec l'ADR 0251 (PR #646). Rien n'est accepté par défaut.

## Écarts relevés entre l'ADR et le code

1. La console Wine arrive en octets VT, pas en cellules : `IVmConsole` (213 A, voie pty). Seule la voie VGA de DOS (chantier 11) produit des cellules. `IFullScreenTerminalSession` ne sait ni écrire des octets ni lire le clavier en octets.
2. `Os-x86.Interface` (0.1.0-alpha) n'est pas publié sur nuget.org.
3. `Ix86.RunProgramAsync` ne lance que les programmes console Windows. DOS, Linux, les programmes graphiques et le 64 bits lèvent `ProgramNotSupported`.
4. L'émulateur VT que BoxedWine réutilise (322 A) et `boxedwine setup.exe` au Terminal (325 A) ne sont pas dans l'ADR.
5. Points laissés ouverts : la double forme de Tab, la place du bouton « Arrêter » et de l'indicateur « Échap », l'image plus petite ou plus grande que la fenêtre, l'ouverture d'un onglet « session Os-x86 ».

## 330. Comment un programme qui parle en séquences VT atteint-il l'écran ?

- A) Un mode « flux » de la session plein écran (`Options.Stream`) : octets écrits tels quels dans xterm.js, clavier lu en octets (`ReadInputAsync`), Ctrl+C compris, taille et `Resize` comme aujourd'hui, pas d'écran alternatif imposé. Les cellules restent pour DOS. ✨(Recommandé)
- B) Un émulateur VT en C# qui convertit le flux en trames à cellules.
- C) Un mode flux interne au Terminal seulement ; `x86 shell` reste en mode ligne.
- D) Autre : (Spécifiez)

## 331. Où est l'émulateur VT que BoxedWine réutilise (322 A) ?

- A) Un composant public `KazoVtConsole` dans `Kazo.Os.AppSdk.Terminal` : xterm.js sans shell. ✨(Recommandé)
- B) BoxedWine embarque son propre xterm.js.
- C) Plus tard : issue `TODO`.
- D) Autre : (Spécifiez)

## 332. `boxedwine setup.exe` au Terminal (325 A) : comment la console y arrive-t-elle ?

- A) Une app fenêtrée lancée depuis un shell qui a un terminal reçoit la session en mode flux (`KazoConsole.Terminal`, `null` sinon). ✨(Recommandé)
- B) Seul `./setup.exe`, par l'hôte de programmes, s'affiche dans le Terminal.
- C) Plus tard : issue `TODO`.
- D) Autre : (Spécifiez)

## 333. Comment Kazo référence-t-il `Os-x86.Interface` ?

- A) Attendre sa publication sur nuget.org.
- B) Un paquet local commité dans un flux du dépôt Kazo, construit depuis un commit nommé d'Os-x86 ; nuget.org ensuite. ✨(Recommandé)
- C) Un sous-module Os-x86 dans Kazo, avec `ProjectReference`.
- D) Une copie du code source des contrats.
- E) Autre : (Spécifiez)

## 334. Quels programmes le Terminal exécute-t-il lui-même ?

Le choix A s'écarte de l'ADR, qui prévoit B.

- A) Ce que `RunProgramAsync` accepte (console Windows aujourd'hui). `ProgramNotSupported` avant tout démarrage, un programme graphique, une contradiction ou un type inconnu : l'hôte répond `null` et la route passe à l'étape suivante. ✨(Recommandé)
- B) À la lettre de l'ADR : graphique vers `OpenFileAsync`, contradiction en code 126 par le Terminal.
- C) Comme A, plus DOS et Linux par `OpenConsoleAsync` dans une VM du bon type.
- D) Autre : (Spécifiez)

## 335. Comment ouvre-t-on un onglet « session Os-x86 » ?

- A) Un menu sur le bouton « + » liste les VM de l'usager ; console en mode flux, onglet au nom de la VM, fermer l'onglet ferme la console. ✨(Recommandé)
- B) Pas d'interface ici : `x86 shell`, avec une issue `TODO`.
- C) Une option `terminal --x86 <vm>`, sans menu.
- D) Autre : (Spécifiez)

## 336. Tab comme touche nommée : comment livrer « les deux formes » ?

- A) `TerminalKey.Tab` pour les sessions qui posent `Options`, le caractère `"\t"` pour les autres ; dépréciation ensuite. ✨(Recommandé)
- B) Toujours `Key = Tab` avec `Text = "\t"`.
- C) Deux événements par appui.
- D) Autre : (Spécifiez)

## 337. Où montrer le bouton « Arrêter » et l'indicateur « Échap » ?

Le Terminal n'a pas de barre d'état, et son panneau sert aussi dans l'éditeur de code.

- A) Dans le panneau, en haut à droite (marche aussi dans l'éditeur de code). ✨(Recommandé)
- B) Dans la barre d'onglets du Terminal ; rien dans l'éditeur de code.
- C) Un bouton dans la barre d'onglets, sans indicateur.
- D) Autre : (Spécifiez)

## 338. Image et fenêtre de tailles différentes : on coupe ou on centre ?

- A) Plus petite : centrée sur fond noir. Plus grande : coupée, coin haut gauche gardé. Sous `MinimumViewport` : ligne d'avertissement en bas. ✨(Recommandé)
- B) Toujours en haut à gauche.
- C) Centrée, et coupée au centre.
- D) Autre : (Spécifiez)

## 339. Jusqu'où vérifier dans ce chantier ?

- A) Tests unitaires avec un faux `Ix86`, Playwright sans Os-x86 ; essai réel côté Os-x86 après une version publiée de Kazo. ✨(Recommandé)
- B) Comme A, plus un essai réel local non commité avant la PR.
- C) Comme B, plus un E2E Playwright avec Os-x86 dans Kazo.
- D) Autre : (Spécifiez)

## Réponses

Réponse du 2026-12-01. Tes mots : « 337. pas de button arreter. Comme dans un terminal on peut faire ctrl+c ou fermer le terminal. » puis « pour le reste je suis daccord avec tes recommendations ».

- 330 à 336, 338 et 339 : **A**.
- 337 : **Autre**. Pas de bouton « Arrêter » : comme dans un terminal, on arrête le programme par Ctrl+C ou en fermant le terminal. L'indicateur « Échap », dont ta réponse ne parle pas, est lu comme couvert par « le reste » : dans le panneau, en haut à droite. La session pose une question de plus si ce point ou la fermeture du terminal pendant un programme demande un choix.
- 334 A et 337 s'écartent de l'ADR 0252 : ils iront dans une ADR d'ajustement.
