> [English version](../../en/adr/0002-generic-screen-session.md)

# ADR 0002 — Une session d'écran générique dans `Ix86`

**Statut :** acceptée le 2026-12-08, pour l'app Android du [plan Android](../plan-android.md).
Elle servira aussi à BoxedWine au jalon J2 (Linux et DOS graphiques).

## Contexte

- Os-x86 n'ouvre **aucune fenêtre de VM** (décision 106). C'est l'app cliente qui affiche :
  BoxedWine pour Windows, Linux et DOS graphiques (plan du 2026-11-11, §1.1).
- `IEngine.AttachDisplayAsync` transfère déjà un `canvas` au worker comme `OffscreenCanvas`,
  mais `Ix86` n'expose aujourd'hui que des consoles texte.
- L'écran d'Android passe par virgl : le rendu se fait sur WebGL2, dans le worker. L'entrée est
  un écran tactile (evdev `tablet`), plus le clavier, la molette, et les touches Retour, Accueil
  et Récents. Le son arrive en morceaux PCM.
- `Os-x86.Interface` ne nomme ni Wine (décision 29 C) ni Android.

## Décision

1. **`Ix86.OpenScreenAsync(Guid vmId, ScreenOptions options, CancellationToken)`** rend un
   `IVmScreen`, lié à l'usager appelant (décision 190 A). Un seul écran ouvert par VM ; un
   second appel rend une nouvelle erreur, `X86ErrorCodes.ScreenBusy` (`screen-busy`).
2. **`IVmScreen`** :
   - `AttachAsync(object canvas)` et `DetachAsync()` : le canevas de la fenêtre de l'app, rendu
     par le worker (2D ou WebGL2 selon le moteur) ;
   - `ResizeAsync(width, height, dpi)` ;
   - `SendPointerAsync(PointerInput)` : appuyer, glisser, relâcher, annuler, molette ; en
     coordonnées de l'écran invité ; `Kind` = toucher, souris ou stylet ;
   - `SendKeyAsync(KeyInput)` : un code de touche DOM (`KeyboardEvent.code`), traduit par le
     moteur ; les touches système (Retour, Accueil, Récents, Menu) sont des codes Linux
     nommés, sans mot « Android » ;
   - `Sound` : volume de 0 à 1 et muet, par VM (décision 133) ; le son ne commence qu'après un
     geste de l'usager dans la fenêtre, comme le veut le navigateur ;
   - événements `ModeChanged` (taille, texte ou graphique) et `InputReady` (l'invité a ouvert son
     clavier ou son écran tactile).
3. **L'entrée standard d'un programme** : `ProgramRunOptions` (de `Ix86.RunProgramAsync`)
   accepte un `Stream` d'entrée. C'est ce
   qu'il faut pour `cmd package install -S <taille>`, qui lit l'APK sur son entrée standard.
   L'app ne lit jamais le fichier en entier en mémoire.
4. **Permissions** : ouvrir l'écran d'une VM demande les mêmes droits que la démarrer. L'écran
   d'une VM d'un autre usager n'est jamais accessible.
5. **API publique** : les nouveaux types vont dans `PublicAPI.Unshipped.txt` d'`Os-x86.Interface`.

## Conséquences

- BoxedWine pourra réutiliser `IVmScreen` au jalon J2, au lieu d'un contrat à lui.
- La fenêtre de l'app reste maîtresse de ses touches : elle décide ce qu'elle envoie à l'invité.
  Le clavier tenu et la souris capturée (lot 3, ADR 20 du plan Os-x86) restent à faire dans
  Kazo.
- Pour v86, le chantier 5 n'implémente que l'affichage 2D. Le GPU ne concerne qu'unkernel.

## Options écartées

- **Un contrat propre à Android** (`IAndroid`) : il casserait la règle 29 C et ne servirait pas
  à BoxedWine.
- **Une fenêtre d'écran ouverte par Os-x86** : contraire à la décision 106.
