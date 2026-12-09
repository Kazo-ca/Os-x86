> [English version](../../en/adr/0003-images-brought-by-the-user.md)

# ADR 0003 — Images apportées par l'usager

**Statut :** acceptée le 2026-12-08 (A3 et A8 du [plan Android](../plan-android.md) ; Q8 : A).

## Contexte

- Le paquet Android pèse environ 900 Mo : `android.erofs`. Le noyau Android et le rendu GL sont
  dans la Feature (ADR 0001, Q4 : B). C'est bien au-delà d'un paquet `.kazoapp` (64 Mio) et d'un fichier de
  Kazo (128 Mio, ADR 0245 de Kazo).
- Les images v86 d'Os-x86 sont téléchargées par le worker de stockage, depuis R2 (décision 202),
  avec un manifeste, un SHA-256 par morceau de 32 Mio et une reprise (chantier 3).
- Décision A3 : pour Android, Kazo n'héberge rien et l'OS ne télécharge rien. L'app donne un lien,
  l'usager télécharge le fichier avec son navigateur, puis le choisit au démarrage.
- La décision 128 permet déjà d'importer une image personnelle ; un admin importe une image
  partagée (124.4).
- L'image contient du code GPL (noyau, BusyBox, LineageOS) et les apps F-Droid, chacune sous sa
  licence. Qui publie l'image doit publier les sources correspondantes.

## Décision

1. **Format** : un fichier `.x86pack` (zip stocké, sans compression) qui contient
   `manifest.json` (format 1 du chantier 3, plus `engine: "unkernel"`), les fichiers de l'image et
   leurs empreintes. Le manifeste donne le nom, la version, le moteur, la variante du noyau, la
   mémoire conseillée et l'adresse des sources.
2. **`Ix86.ImportImageAsync(object file, ImageScope scope, IProgress<ImportProgress>?,
   CancellationToken)`**, où `file` est le `File` du navigateur choisi dans la fenêtre de l'app
   (`<input type="file">`). Le worker de stockage :
   - lit et valide d'abord le manifeste, et refuse sans rien écrire un format, un moteur ou une
     taille inconnus (décision 169) ;
   - vérifie le quota de l'OPFS avant de commencer ;
   - copie en flux vers `osx86/images/<image>/<version>/`, avec le SHA-256 de chaque morceau ;
   - en cas d'échec ou d'annulation, efface le dossier partiel (pas de reprise : le fichier est
     local, recommencer est rapide).
3. **Portée** : `ImageScope.Personal` pour l'usager (décision 128), `ImageScope.Shared` pour un
   admin authentifié (124.4).
4. **Aucun téléchargement par l'OS** : l'app affiche le lien et la taille ; Os-x86 ne lit jamais
   d'adresse pour ce type d'image.
5. **Sources** : la page du lien donne aussi les sources correspondantes et la liste des
   licences, comme pour nos images v86 (plan du 2026-11-11, §12).

## Q8 — Qui construit et publie le paquet Android ? Réponse : A

> Le paquet est construit depuis le fork unkernel épinglé (Linux, root, montages en boucle,
> environ 1,1 Go d'entrées). Une release GitHub accepte un fichier jusqu'à 2 Gio, et le
> téléchargement à la main n'a pas besoin de CORS.

- **A) Retenu le 2026-12-08.** La CI du **dépôt de l'app** (`Kazo-ca/Os-App-Droid`) construit le paquet et le publie dans ses
  releases GitHub, avec les sources. L'app et son paquet vont ensemble, et le lien de l'app
  pointe sur sa propre release.
- **B)** La CI d'**Os-x86** le construit et le publie, à côté des recettes de ses autres images.
  Toutes les images sont au même endroit, mais Os-x86 porterait une image Android que rien
  d'autre n'utilise.
- **C)** Personne ne le publie : l'app explique comment le construire soi-même. Il n'y a aucune
  obligation de sources pour nous, mais presque personne ne pourra s'en servir.
- **Autre :** (précise)

## Conséquences

- Le chantier 3 ajoute l'import à `ImageStore`, à côté du téléchargement.
- Une mise à jour du paquet est un nouveau fichier à télécharger. L'app compare la version du
  manifeste importé à celle qu'elle attend et le dit (décision 127 : mettre à jour ou annuler).
- Le paquet peut aussi servir à d'autres images apportées (une Debian aarch64, par exemple).
