> [English version](../en/screen.md)

# La session d'écran d'une VM (`IVmScreen`, chantier 5 d'Android)

`Ix86.OpenScreenAsync(vmId, ScreenOptions, ct)` ouvre l'écran d'une VM pour une app : affichage
dans un `<canvas>` de l'app, pointeur, clavier, molette, son. Le contrat est générique (ADR
[0002](adr/0002-generic-screen-session.md)) : Kazo Droid s'en sert pour Android sur unkernel, et
BoxedWine le reprendra au jalon 2 pour les programmes Windows graphiques.

## Où sont les choses

| Fichier | Rôle |
| --- | --- |
| `src/OsX86.Interface/VmScreen.cs` | Le contrat : `IVmScreen`, `ScreenOptions`, `ScreenMode`, `ScreenCapabilities`, `PointerInput`, `KeyInput`, `SystemKeys`, `ScreenSound` |
| `src/OsX86/Vm/VmScreen.cs`, `VmInstance.Screen.cs` | La session : une par VM, application de la VM, fermée quand la VM s'arrête |
| `src/OsX86/Engine/IScreenEngine.cs` | Ce qu'un moteur offre à une session d'écran |
| `src/OsX86/Engine/V86/V86Engine.Screen.cs`, `Ps2KeyMap.cs` | L'écran de v86 : entrées vers le worker, touches en scancodes PS/2 du jeu 1 |
| `src/OsX86.Feature/wwwroot/engine/vga-display.js` | Le dessin dans le worker : couches graphiques de v86, écran texte en cellules de 9×16 |
| `src/OsX86.Feature/wwwroot/engine/vga-text.js` | Seul lecteur des champs internes de v86 (218 A) : cellules texte et couches graphiques |

## Le contrat

- **Une session par VM.** Une seconde ouverture rend `X86Exception` `screen-busy`. La session est
  une application de la VM (166 A) : l'ouvrir démarre la VM au besoin, la fermer (`DisposeAsync`)
  laisse le délai de grâce l'arrêter.
- **Permission** : `x86.vm.use`, comme les autres opérations sur une VM ; seules les VM de
  l'usager appelant sont visibles (190 A), une autre rend `vm-not-found`.
- **Affichage** : `AttachAsync(canvas)` donne un `<canvas>` (transféré au worker en
  `OffscreenCanvas`), `DetachAsync` le reprend. `ResizeAsync(largeur, hauteur, densité)` demande
  une taille ; `ScreenOptions` peut en donner une dès l'ouverture (0 = l'invité décide).
- **Mode** : `Mode` (`ScreenMode` : pixels, mode texte, colonnes et lignes, densité) suit
  l'invité ; `ModeChanged` est levé à chaque changement, une session ouverte tard reçoit le mode
  déjà en place.
- **Entrées** : `SendPointerAsync(PointerInput)` (souris, toucher ou stylet, identifiant 0 à 9,
  boutons, molette), `SendKeyAsync(KeyInput)` (nom de touche du DOM comme `KeyA`, ou touche
  système de `SystemKeys` : retour, accueil, applications récentes, menu, marche, volume).
  `InputReady` est levé une fois quand l'invité accepte les entrées ; avant, elles sont ignorées.
  Une entrée invalide est refusée par `ArgumentException` avant d'atteindre le moteur.
- **Son** : `SetSoundAsync(ScreenSound)` (volume 0 à 1, muet) est gardé par VM et réappliqué à la
  session suivante.
- **Capacités** : `Capabilities` dit ce que le moteur sait faire (`Display2D`, `Gpu`, `Sound`,
  `Touch`, `RelativeMouse`, `Resize`) ; une app adapte son interface sans connaître le moteur.
- **Fin** : `Closed` se termine quand la session est fermée ou que la VM s'arrête ; une opération
  sur une session fermée rend `screen-closed`.

## L'écran de v86

v86 tourne dans un worker, sans écran du DOM. `vga-display.js` dessine lui-même :

- **graphique** : `vga-text.js` enveloppe une fois l'adaptateur d'écran de v86 pour recevoir les
  couches que `screen_fill_buffer()` produit, et `vga-display.js` les pose sur le canvas
  (`putImageData`) aux mêmes places que l'adaptateur de v86, toutes les 33 ms ;
- **texte** : les cellules (caractère CP437, attribut) sont dessinées en 9×16 avec la palette VGA
  et le curseur clignotant, toutes les 100 ms, seulement quand elles changent.

Capacités : `Display2D | RelativeMouse`. v86 n'a pas d'`AudioContext` dans un worker (pas de son)
et ne change pas de taille sur demande : `ResizeAsync` et `SetSoundAsync` valident puis ne font
rien. Le pointeur devient des messages `mouse-delta`, `mouse-absolute` (pointeur VMware) et
`mouse-click`, la molette des crans `mouse-wheel` (7 au plus par message). Les touches sont
traduites en C# en scancodes du jeu 1 (`Ps2KeyMap`) et passent par la commande `keys` du worker.

Protocole du worker : `screen-input` (`enabled`) ouvre ou ferme les entrées de l'écran, `pointer`
(`action`, `kind`, `id`, `x`, `y`, `buttons`, `wheelX`, `wheelY`) porte le pointeur. Les entrées
sont ignorées par le worker tant qu'une session ne les a pas ouvertes.

## Ce qui attend

- L'écran d'unkernel (GPU virgl sur WebGL2, toucher, son, taille demandée) arrive avec le moteur
  unkernel (chantier 2) ; le test final est une app de test qui affiche l'écran d'une VM unkernel.
- L'entrée standard d'un programme (`ProgramRunOptions`) attend les réponses aux questions Q1 et Q2
  posées à Benoit le 2026-12-09.

## Tests

- `unit` : `VmScreenTests` (session, une par VM, mode, son, arrêt, refus), `V86ScreenTests`
  (scancodes, entrées après `screen-input`, capacités, mode gardé), `FeatureServiceTests`
  (permission `x86.vm.use`).
- Node (`disk-tests.js`) : enveloppe des couches de v86, dessin du texte, place des couches.

## Tâches

- [x] Contrat `IVmScreen` dans `Ix86`, codes `screen-busy` et `screen-closed`
- [x] Session par VM, application de la VM, son gardé par VM
- [x] Écran de v86 : entrées, scancodes, dessin graphique et texte dans le worker
- [ ] Entrée standard dans `ProgramRunOptions` (attend Q1 et Q2)
- [ ] Écran d'unkernel (attend le chantier 2)
