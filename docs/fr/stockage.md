> [English version](../en/storage.md)

# Le stockage : manifeste d'images, téléchargement vérifié, dépôt OPFS

Jalon 0, chantier 3 (`j0/3-storage`). Le stockage est la pièce qui fait entrer une image dans le
navigateur et l'y garde : un manifeste publié à côté de morceaux de 32 Mio, un Web Worker qui
les télécharge, les vérifie (SHA-256) et les écrit dans l'origin private file system (OPFS), un
dépôt d'images par identifiant et version, un état de reprise, un verrou d'écriture, et la
structure des formats versionnés de la section 13 du plan. Décisions 169, 177 A, 188, 202 A,
203 A, E11 ; essais [E2](../essais/e2-stockage.md) (OPFS) et [E3](../essais/e3-distribution.md)
(distribution), dont ce chantier industrialise le code. Les recettes qui produisent les images et
leurs manifestes sont le chantier 4 ; l'ouverture d'une image par le moteur et les couches
d'écriture des disques, le chantier 6a (voir « Couches d'écriture » plus bas et [`moteur.md`](moteur.md)).

## Où sont les choses

| Chemin | Contenu |
| --- | --- |
| `src/OsX86/Storage/` | `ImageManifest` (lecteur et validateur), `StorageLayout` (noms et chemins OPFS), `StoredObjectMetadata` (formats versionnés), `ResumePlan`, `DownloadStateMachine` et `DownloadProgress`, `ImageStore` (la façade), `ImageCatalog` et `KnownImage` (les images connues, chantier 6b), `IStorageWorkerChannel` et `JsStorageWorkerChannel` (l'interop JS), le protocole, les exceptions |
| `src/OsX86.Feature/wwwroot/storage/` | `storage-host.js` (module importé par le C#, crée le worker) et `storage-worker.js` (téléchargement, SHA-256, OPFS, verrou) |
| `tests/OsX86.Tests/Storage/` | tests `unit` (manifeste, métadonnées, plan de reprise, machine d'état, `ImageStore` contre un worker simulé, canal JS contre un `IJSRuntime` factice) et test `guest` (`ImageDownloadTests`, `storage.html`, `ChunkImageServer`) ; `ImageCatalogTests` (chantier 6b) |

Comme pour le moteur, les fichiers de `wwwroot/` sont servis sous `_content/OsX86.Feature/`.

## Le manifeste (`manifest.json`)

Le schéma fait foi pour les recettes du chantier 4 comme pour ce lecteur. Format 1 :

```json
{
  "format": 1,
  "image": "alpine-test",
  "version": "1.0.0",
  "engine": { "v86": "0.5.473" },
  "size": 838860800,
  "chunkSize": 33554432,
  "chunks": [ { "sha256": "<64 hex minuscules>" }, { "sha256": "..." } ],
  "files": { "kernel": { "offset": 0, "size": 12345 }, "initramfs": { "offset": 12345, "size": 678 } }
}
```

- `format` : entier, le numéro de format ; cette version ne lit que le format 1. Un autre numéro
  refuse l'image en le disant (`format-unsupported`) **sans rien écrire** (décision 169). Un ajout
  de champ compatible n'incrémente pas le numéro : les champs inconnus sont ignorés.
- `image` : identifiant en minuscules, chiffres et tirets (1 à 64 caractères) ; `version` :
  version sémantique. Ce sont aussi les noms des dossiers OPFS.
- `engine` : les versions de moteur pour lesquelles l'image est construite, `v86` au moins. Le
  lecteur l'expose ; la règle « même version majeure » (169) est appliquée par
  `ImageBoot.CreateStartOptions` depuis le chantier 6a, avant toute lecture ou écriture.
- `size` : taille de la charge utile en octets (au plus 100 000 morceaux de 64 Mio) ; `chunkSize` :
  taille de chaque morceau sauf le dernier (64 Kio à 64 Mio, parce que le worker garde un morceau
  en mémoire par flux parallèle ; les recettes utilisent 32 Mio, la bonne taille d'après E3).
- `chunks` : un SHA-256 en hex minuscules par morceau, dans l'ordre, exactement
  `ceil(size / chunkSize)` entrées (100 000 au plus : cinq chiffres dans les noms). Les morceaux
  sont les fichiers `chunk-00000.bin`, `chunk-00001.bin`, … à côté du manifeste.
- `files` : les fichiers logiques de la charge utile (`kernel`, `initramfs`, `rootfs`, …) avec
  leur position et leur taille ; peut être vide.

Les recettes du chantier 4 (`pack-image.py`) ajoutent des champs facultatifs que ce lecteur
ignore sans erreur, comme tout champ inconnu : `rawSize` et `blockSize` (la charge utile est un
flux zstd « seekable » d'une image disque brute ext4, attachée en `hda`) et un `sha256` par
entrée de `files`. Le dépôt stocke les morceaux tels quels ; la décompression n'est pas de son
ressort.

`ImageManifest.Parse(texte)` valide tout cela ; `ImageManifest.Parse(octets, sha256Attendu)` compare
d'abord l'empreinte au SHA-256 que le C# connaît (décision 203 A : le manifeste est la racine de
confiance, l'appelant doit connaître son empreinte) et refuse l'image (`manifest-integrity`) si
elle diffère. Le manifeste lui-même est borné à 1 Mio (le worker refuse d'en lire plus), doit
être de l'UTF-8 valide sans marque d'ordre des octets, et une clé en double dans `files` ou
`engine` le rend invalide.

## Comment ça marche

```
C# (ImageStore) ──JSON──> JsStorageWorkerChannel ──import──> storage-host.js ──postMessage──> storage-worker.js
                <──JSON── [JSInvokable] OnWorkerMessage <──── callback <──── postMessage <────┘  (fetch, SubtleCrypto, OPFS)
```

Le C# décide, le worker exécute. `ImageStore.DownloadAsync(source, progression)` :

1. **`fetch-manifest`** : le worker récupère `manifest.json` (`cache: 'no-store'`, sans
   identifiants), le hache avec `SubtleCrypto` et compare à l'empreinte attendue ; le C# refait la
   comparaison et valide le manifeste. Rien n'est écrit tant que le manifeste n'est pas accepté.
2. **`read-state`** : le worker lit ce qu'il y a déjà dans l'OPFS pour cette image et cette
   version (état de reprise, métadonnées). Le C# calcule le **plan de reprise** (`ResumePlan`) :
   les morceaux vérifiés sont gardés, les autres sont demandés dans l'ordre ; un état qui appartient
   à un autre manifeste (empreinte différente) ou qui nomme un morceau hors du manifeste est jeté
   (`reset`) et tout est repris.
3. **`download`** : le worker prend le verrou de l'image, écrit la copie locale du manifeste et les
   métadonnées, ouvre `image.bin` avec un `FileSystemSyncAccessHandle` (taille fixée à `size`),
   puis, pour chaque morceau demandé, `fetch` le fichier `chunk-NNNNN.bin` dans un tampon
   préalloué, le hache (`SubtleCrypto.digest('SHA-256')`, 1,1 à 1,25 Go/s d'après E3 ; le SHA-256
   de .NET interprété ferait 35 Mo/s), compare au manifeste, l'écrit à sa position, `flush()`, et
   seulement alors l'ajoute à l'état de reprise. Les messages `progress` donnent les octets et les
   morceaux vérifiés, le total, et le débit reçu sur les cinq dernières secondes. Quand tous les
   morceaux sont vérifiés, les métadonnées passent à `complete: true` et le worker répond `done`.

Deux morceaux à la fois par défaut (`ImageSource.Parallelism`, 1 à 4). E3 a mesuré un seul flux ;
un second couvre la latence de la requête suivante sans doubler la mémoire (un tampon de
32 Mio par flux). Le vrai hébergement R2 n'a pas été mesuré (202 A) : à ajuster quand il le sera.

### Reprise, réessais, annulation

- **Erreur réseau ou 5xx** (aussi 408 et 429) : le morceau est réessayé avec un délai croissant
  (500 ms, 1 s, 2 s, … 30 s au plus, avec une gigue), 8 tentatives ; au-delà, le téléchargement
  échoue avec `network`. Une coupure coûte au plus le morceau en cours (E3). Un serveur qui ne
  répond plus coûte une tentative après 30 s sans octet (chaque `fetch` a son propre
  `AbortController`, interrompu par ce chien de garde ou par l'annulation). Un 404 ou un 403
  échoue tout de suite (`http`).
- **Empreinte fausse** : le morceau est redemandé jusqu'à trois fois, puis `chunk-integrity`.
- **Rechargement de la page, fermeture du navigateur, plantage** : l'état de reprise est dans
  l'OPFS (`download.json` et `download.1.json`, écrits en alternance avec un numéro de séquence :
  l'empreinte du manifeste et les index vérifiés ; une écriture déchirée n'abîme qu'une copie, la
  plus récente valide est lue), écrit après le `flush()` du morceau, donc il ne nomme jamais un
  morceau qui n'est pas sur le disque. Un `image.bin` absent ou d'une autre taille que celle du
  manifeste invalide l'état : tout est repris. Au téléchargement suivant, le plan ne demande que
  les morceaux manquants.
- **Annulation** : le jeton du C# envoie `cancel` ; le worker interrompt les `fetch` en cours,
  ferme le fichier, libère le verrou et répond `cancelled` (le C# attend cet accusé jusqu'à 5 s
  pour que le verrou soit libre quand l'appelant reprend la main). Les morceaux vérifiés restent.
- **Quota** : un `QuotaExceededError` du navigateur devient `quota-exceeded`.

`DownloadPhase` et `DownloadStateMachine` nomment les phases (`FetchingManifest`, `Planning`,
`Downloading`, `Completed`, `Failed`, `Cancelled`) et les transitions permises ; rien ne peut avoir
été écrit avant `Downloading`.

## Le dépôt dans l'OPFS

```
osx86/
  images/
    <image>/
      <version>/
        manifest.json     la copie du manifeste publié
        image.bin         les morceaux concaténés (la charge utile)
        download.json     l'état de reprise : {"format":1,"seq":3,"manifestSha256":"…","verified":[0,1,2]}
        download.1.json   sa copie alternée (le numéro de séquence le plus haut fait foi)
        image.meta.json   les métadonnées versionnées (voir plus bas), complete:true à la fin
```

`ImageStore` : `ListAsync` (chaque version avec sa taille, son occupation réelle, `Complete`,
son format et ses versions de moteur ; `IsSupported` dit si cette version d'Os-x86 peut
l'ouvrir), `DeleteAsync` (refusé par `locked` pendant un téléchargement), `EstimateAsync`
(`navigator.storage.estimate()` : usage et quota de l'origine, plus l'occupation du dépôt),
`ReadManifestAsync` (la copie locale, validée et épinglée à l'empreinte que l'état de reprise a
enregistrée : un format inconnu ou une copie modifiée est refusée), `VerifyAsync` (relecture et
hachage de chaque morceau sur place sous le verrou, 1 s pour 800 Mio d'après E3), et
`ImageStore.Locate(manifeste, "kernel")` qui rend le chemin OPFS de `image.bin` avec la position et
la taille du fichier logique. Depuis le chantier 6a, le manifeste lit aussi `rawSize` et
`blockSize` de chaque fichier (`ImageFileEntry.IsCompressed`) et la section `boot`
(`ImageBootSection` : `kind`, `cmdline`, `disks`, `readyMarker`, `prompt`, `memoryMiB`), et le
moteur lit le noyau, l'initramfs et les disques à leur position dans `image.bin`, sans extraction.

### Couches d'écriture (chantier 6a)

Les écritures d'un disque ne touchent jamais `image.bin` : elles vont dans une couche par disque,
`osx86/layers/<ensemble>/<disque>.layer`, avec ses métadonnées versionnées
`<disque>.layer.meta.json` (`StoredObjectMetadata.ForLayer`, type `layer`). Le moteur les écrit
(format décrit dans [`moteur.md`](moteur.md)) ; le stockage les mesure et les supprime :

- `ImageStore.ListLayersAsync(ensemble)` : une `StoredLayer` par disque (taille, métadonnées) ; une
  couche qu'un moteur tient ouverte est rendue avec `InUse` et sans taille (le moteur la donne).
- `ImageStore.DeleteLayersAsync(ensemble)` : supprime l'ensemble sous le verrou
  `osx86:layer:osx86/layers/<ensemble>` que le moteur prend aussi ; `locked` tant qu'un moteur
  tourne dessus.
- `StorageLayout.LayerDirectory` et `LayerPath` donnent les chemins ; le nom d'ensemble suit la
  règle des identifiants d'image.
- Depuis le chantier 6b, **une VM a son ensemble** : `vm-<32 chiffres hexadécimaux de son GUID>`,
  rangé avec elle dans le registre (`VmRecord.LayerSet`) et supprimé par `x86 vm remove`
  ([VM](vm.md#linux-base-par-défaut-chantier-6b)).

### État de chaque usager (chantier 8, 287 A)

Kazo 3.5 ne laisse ni la commande (l'enfant `ca.kazo.x86.cli`) ni le service `Ix86` atteindre le
dossier privé `~/.config/ca.kazo.x86/` de l'usager. L'état de chaque usager est donc dans l'OPFS de
la Feature, à côté des disques qu'il décrit :

```
osx86/
  users/
    <32 chiffres hexadécimaux de l'identifiant stable de l'usager>/
      registry.json          le registre des VM et les profils importés (format 1, voir vm.md)
      network-rules.json     les règles réseau (chantier 12)
      network-journal.json   le journal réseau (chantier 12)
  .kazoos-marker             le marqueur de l'ADR 0250 de Kazo, qui couvre tout osx86/
```

- `ImageStore.ReadUserFileAsync` et `WriteUserFileAsync`, par les messages `read-user-file`
  (réponse `text`, `null` quand le fichier n'existe pas) et `write-user-file` du worker ;
  `UserStateStore` en fait le magasin du registre (`IVmRegistryStore`) et du réseau
  (`INetworkStore`), et rend toute erreur du worker en `storage-failed`.
- Le worker n'accepte qu'un identifiant de 32 chiffres hexadécimaux (pas le GUID vide), un nom
  `[a-z][a-z0-9-]*.json` et un document JSON entier d'au plus 4 Mio ; un verrou par fichier
  (`osx86:user:<usager>/<nom>`).
- **Écriture journalisée** : le texte entier va d'abord dans `<nom>.tmp`, puis dans `<nom>`, puis
  le `.tmp` est effacé. Une écriture coupée (quota, onglet fermé) laisse soit l'ancien fichier
  intact, soit un `.tmp` complet ; la lecture prend le fichier s'il est un JSON entier, sinon le
  `.tmp`. Vérifié dans un vrai navigateur (`UserFileStorageTests`, test `guest`).
- **Isolation** : c'est le code d'Os-x86 qui sépare les usagers, comme pour les couches ; la
  commande passe l'usager qui la lance, le service `Caller.UserId`. Tout code de la page peut
  parler au worker : c'est la limite connue de l'OPFS, une origine pour toute la machine.
- Une éviction efface l'état avec les disques ; la commande le dit une fois (289 A) et `x86 vm list`
  repart vide, sans erreur. Ces fichiers ne sont pas visibles dans l'Explorateur.

## Catalogue des images connues (chantier 6b)

L'origine des images est une **configuration**, jamais une adresse écrite dans le code :
l'hébergement (R2, Pages) n'est pas encore décidé. `ImageCatalog` liste, pour chaque version
d'image que l'app sait télécharger, l'adresse de son manifeste publié et l'empreinte SHA-256 que ce
manifeste doit avoir (203 A : l'empreinte vient de la configuration, jamais de l'origine) :

```json
{"format": 1, "images": [
  {"image": "linux-base", "version": "0.1.0",
   "manifestUrl": "images/build/linux-base/pack/manifest.json",
   "manifestSha256": "d5c9c8f0…"}
]}
```

- `ImageCatalog.Parse(texte, adresseDeBase)` lit ce format 1 (propriétés inconnues ignorées,
  commentaires et virgules finales acceptés, 256 Kio au plus) ; un autre format est refusé
  (`format-unsupported`), une entrée invalide ou en double aussi (`manifest-invalid`, qui nomme le
  problème). L'adresse doit finir par `/manifest.json` ; relative, elle est résolue contre
  l'adresse de la page, puisqu'un worker résoudrait une adresse relative contre son propre script.
- `SourceOf(image, version)` rend l'`ImageSource` du téléchargement (dossier du manifeste,
  empreinte), avec la règle de `ImageSource` : https, http seulement en boucle locale.
- `StoreBootImageSource` (couche VM) s'en sert : image complète dans le dépôt, utilisée telle
  quelle ; absente ou partielle, téléchargée depuis l'origine du catalogue (reprise comprise) ;
  absente du catalogue, `image-unavailable`.

**Source locale.** L'hôte de développement `OsX86.Os` sert chaque pack construit dans
`images/build/<image>/pack/` au même chemin (manifeste et morceaux seulement, jamais publiés), et la build inscrit l'empreinte du `manifest.sha256` du pack en métadonnée
d'assemblée (`OsX86.DevPack`). Au démarrage, `DevImages` lit chaque manifeste, le vérifie contre
cette empreinte et en fait le catalogue. `-p:OsX86DevImages=false` les retire. Les tests `guest`
font de même avec un serveur statique local (`StaticFileServer`). Le catalogue de production
viendra avec l'hébergement des images.

### Verrou d'écriture (E11) et `flush()` (177 A)

Un seul écrivain par version d'image : le worker demande `navigator.locks.request("osx86:image:<image>@<version>")`
et le garde pendant tout le téléchargement ou la suppression ; un second écrivain attend 2 s au
plus (le temps que le navigateur rende le verrou d'un worker tué par un rechargement) puis reçoit
`locked` au lieu d'attendre indéfiniment. Le verrou est libéré par le navigateur si la page est fermée ou
plante, sans fichier de verrou ni échéance à gérer : c'est pourquoi il est préféré à un fichier de
verrou. Sans l'API Web Locks (le worker le dit dans `ready`), l'exclusivité de
`createSyncAccessHandle()` sur `image.bin` joue le même rôle : le second ouvreur échoue, traduit en
`locked`. La vérification prend le même verrou, pour ne pas lire sous un téléchargement. Le
worker ouvre `image.bin` avant d'écrire quoi que ce soit d'autre, et réessaie cinq fois à 200 ms
quand le navigateur n'a pas encore rendu le handle d'un worker terminé (rechargement de page).

`flush()` : après chaque morceau avant que l'état le nomme, toutes les 5 s tant qu'un fichier
est ouvert en écriture (classe `WritableFile` du worker, prête pour les disques des prochains
chantiers), et à la fermeture.

## Formats versionnés (plan, section 13)

Chaque objet stocké porte un fichier de métadonnées à côté de lui, aujourd'hui `image.meta.json`,
demain le même fichier à côté de chaque disque, couche et point de restauration
(`StoredObjectKind` : `image`, `disk`, `layer`, `restore-point`). Format 1 :

```json
{ "format": 1, "kind": "image", "image": "alpine-test", "imageVersion": "1.0.0",
  "engine": { "v86": "0.5.473" }, "created": "2026-11-12T10:00:00+00:00", "complete": true }
```

`StoredObjectMetadata.Parse` refuse un `format` inconnu en le disant, sans écrire (169). Les
migrations de la décision 188 (lire le format majeur précédent, convertir après un point de
restauration) viendront avec le premier changement de format ; ce chantier pose la structure et le
lecteur. L'état de reprise porte aussi son `format`.

### Ce qui n'est pas protégé

Comme le dit la section 13 du plan : une réinitialisation d'usine de Kazo efface l'OPFS ; Safari
efface le stockage d'une origine après sept jours sans interaction (E10) ; le JavaScript d'une app
Kazo de la même origine peut lire et écrire le même OPFS (D61.1, 182) ; et aucun navigateur
n'accorde `persist()` sans geste de l'usager (E2), donc une image peut être évincée par le
navigateur : `EstimateAsync` sert à l'afficher, la persistance et l'avertissement d'éviction
relèvent de l'ADR 0250 de Kazo et du chantier 8.

## Images apportées par l'usager (Kazo Droid, chantier 3, ADR 0003)

Série `android/base`, branche `android/3-image-import`. Une image qu'Os-x86 ne télécharge pas
(le paquet Android, environ 900 Mo) : l'usager la télécharge lui-même depuis le lien de l'app, puis
la choisit dans une fenêtre (`<input type="file">`). Os-x86 la copie dans son dépôt, en la
vérifiant morceau par morceau. [ADR 0003](adr/0003-images-brought-by-the-user.md).

### Le fichier `.x86pack`

Un zip **stocké** (sans compression, zip64 permis) qui contient le dossier d'un paquet tel que
`pack-image.py` l'écrit : `manifest.json` (format 1, voir plus haut), puis `chunk-00000.bin`,
`chunk-00001.bin`, … et d'autres fichiers (licences, sources, notes) que l'import ignore. Le
moteur se dit dans `engine` comme pour une image v86 : `{"unkernel": "<version>"}` au lieu de
`{"v86": "<version>"}`. Un manifeste qui ne nomme aucun des deux moteurs, ou les deux, est refusé
(décision 169). L'outil `images/tools/make-x86pack.py <dossier> <sortie.x86pack>` vérifie chaque
morceau contre son SHA-256 avant d'écrire le zip ([`images.md`](images.md#paquet-x86pack-adr-0003)).

Une image `unkernel` ne démarre pas sur v86 : `ImageBoot.CreateStartOptions` répond
`boot-unsupported` (le moteur unkernel est le chantier 2).

### Comment ça marche

`Ix86.ImportImageAsync(object file, ImageScope scope, IProgress<ImportProgress>?, CancellationToken)`,
où `file` est un `IJSObjectReference` vers le `File` (ou le `Blob`) choisi. Le `File` passe au
worker par clonage structuré (`storage-host.js`, `postWithFile`) : une référence, pas une copie de
ses octets.

1. `read-pack` : le worker lit la fin du fichier (le répertoire central du zip, zip64 compris),
   refuse une entrée compressée, chiffrée ou en double, lit `manifest.json` (CRC-32 vérifié) et le
   rend. Rien n'est écrit. Un fichier qui n'est pas un zip répond `pack-invalid`.
2. Le C# valide le manifeste (`ImageManifest.Parse`). Un format, un moteur ou une taille inconnus
   sont refusés sans rien écrire.
3. `read-state` : si la même version est déjà complète avec le même manifeste, l'import s'arrête
   là et rend l'image (rien n'est recopié).
4. `estimate` : il faut au moins la taille de l'image plus 4 Mio de libre dans le quota du site,
   sinon `quota-exceeded`, sans rien écrire. Un navigateur qui ne donne pas son quota laisse
   passer ; les écritures diront alors `quota-exceeded`.
5. `import` : sous le verrou de la version, le worker efface un dossier précédent, vérifie que
   chaque morceau est dans le zip avec la bonne taille, puis lit chaque morceau (une tranche du
   `File`, jamais plus d'un morceau en mémoire), calcule son SHA-256, le compare au manifeste et
   l'écrit dans `image.bin`. Il écrit enfin l'état (tous les morceaux vérifiés) et les métadonnées
   complètes : l'image importée a les mêmes fichiers qu'une image téléchargée, et `verify`,
   `read-manifest` et le démarrage s'en servent de la même façon.
6. En cas d'échec ou d'annulation, le dossier partiel est effacé (pas de reprise : le fichier est
   local, recommencer est rapide). Un morceau altéré répond `chunk-integrity` et nomme le morceau.

La progression : `ReadingManifest`, puis `Copying` (octets copiés et vérifiés sur le total), puis
`Completed`. Le résultat est un `ImageSummary` (identifiant, version, moteur, taille, portée).

### Portées

| Portée | Dossier | Qui |
| --- | --- | --- |
| `Personal` | `osx86/users/<usager>/images/<image>/<version>/` | l'usager de l'app appelante (décision 128), dans ses propres droits |
| `Shared` | `osx86/images/<image>/<version>/` | un admin authentifié (124.4) |

Par `Ix86`, une app a besoin de la permission `x86.vm.use`. Pour l'instant (question 1 du
chantier, réponse A de Benoit le 2026-12-15), `Ix86` n'accepte que `Personal` ; `Shared` répond
`admin-required`, parce qu'un service de Feature ne peut pas ouvrir l'authentification de Kazo
(ADR 0247 de Kazo). L'import partagé viendra par la page d'admin ou la commande d'admin. Le
`user` du protocole (32 chiffres hexadécimaux) choisit le dépôt personnel pour `read-state`,
`read-manifest`, `delete`, `list`, `verify` et `import` ; le verrou d'une image personnelle porte
aussi l'usager.

`Ix86.GetImagesAsync(CancellationToken)` (question 2 du chantier, réponse A) liste les images que
l'appelant peut démarrer : ses images personnelles, puis les images partagées, chaque groupe trié
par identifiant puis version. Il faut aussi `x86.vm.use`. Une image incomplète (import en cours),
d'un ancien format ou d'un moteur inconnu n'est pas listée, ni les images personnelles d'un autre
usager (décision 128). Sans dépôt d'images, la réponse est `storage-failed`.

Codes d'erreur d'`Ix86` : `image-invalid` (paquet ou manifeste invalide), `unsupported-format`,
`image-integrity` (fichier altéré), `storage-full` (quota), `admin-required`, `storage-failed`.

### Disque de données d'une VM

Une VM unkernel (Android) écrit dans son propre disque, pas dans une couche au-dessus de l'image :
`osx86/layers/<jeu>/data.layer`, dans le jeu de couches de la VM. Il est donc compté par
`list-layers` et effacé avec la VM par `delete-layers`. Ses métadonnées disent `kind: "disk"`.
`ImageStore.CreateDataDiskAsync(jeu, manifeste, taille)` le crée vide à sa taille (1 Mio à 64 Gio,
multiple de 512 ; le quota est vérifié avant) et rend un `DataDisk` (jeu, octets, créé ou non,
chemin). Un disque déjà là est rendu tel quel, avec ses données, quelle que soit la taille
demandée. Le moteur unkernel (chantier 2) ouvre ce chemin au démarrage de la VM.

### Mesures

Import d'un `.x86pack` de 1 Gio (33 morceaux de 32 Mio) dans Chromium sans tête, sur la machine
de développement : 5,2 à 5,5 s, vérification comprise (environ 190 Mio/s). Le même fichier avec un
octet changé au milieu est refusé au 17e morceau (`chunk-integrity`) et ne laisse rien.

## Erreurs

`StorageException` avec un code de `StorageErrorCodes` : `opfs-unavailable`,
`manifest-fetch-failed`, `manifest-integrity`, `manifest-invalid`, `format-unsupported`,
`chunk-integrity`, `network`, `http`, `write-failed`, `quota-exceeded`, `locked`, `not-found`,
`protocol`, `worker-error`, `disposed`, `pack-invalid` (ADR 0003). Une annulation est une `OperationCanceledException`. Une
erreur du worker hors de toute requête (plantage, message mal formé) est remontée par
`UnroutedErrorReported` et fait échouer les requêtes en attente.

## Tests

- `dotnet test --filter Category=unit` : le manifeste (validation champ par champ, formats
  inconnus, empreintes), les métadonnées, le plan de reprise, la machine d'état, `ImageStore`
  contre `SimulatedStorageWorkerChannel` (téléchargement complet, reprise, remise à zéro,
  refus avant toute écriture, erreurs, annulation, liste, suppression, estimation,
  vérification), `JsStorageWorkerChannel` contre un `IJSRuntime` factice.
- `dotnet test --filter Category=guest` : `ImageDownloadTests` ouvre
  `tests/OsX86.Tests/Storage/storage.html` dans un Chromium sans tête ; `ChunkImageServer` sert
  une image de 800 Mio générée à la volée (motif déterministe, jamais sur le disque, jamais
  commise ; `OSX86_STORAGE_TEST_MIB` pour changer la taille) et simule, comme E3, deux 503 et
  trois connexions coupées après 20 Mio. L'image se télécharge, se vérifie sur place, est listée
  et comptée dans l'estimation ; un second worker est refusé par le verrou ; après un
  rechargement de la page en plein téléchargement, l'état de reprise ne nomme que des morceaux
  servis et le téléchargement suivant ne demande que les manquants. Mesuré sur la machine de
  développement : 800 Mio en 7 s avec les pannes, reprise de 22 morceaux sur 26 en 3,7 s. Hors de
  la suite `unit` ; la CI le lance sur les chemins du moteur et du stockage, chaque nuit et à la
  demande (`guest-tests.yml`).
- `ImageStoreImportTests` (`unit`) : l'import contre le worker simulé (ordre des commandes,
  portée personnelle, image déjà complète, quota, manifeste refusé, erreurs, annulation), le
  disque de données, le moteur `unkernel`. `FeatureServiceTests` : la permission, `Shared`
  refusé, les codes d'erreur d'`Ix86`.
- `ImageImportTests` (`guest`) : un `.x86pack` de 1 Gio écrit par `TestPacks` (zip stocké de
  .NET, octets pseudo-aléatoires, jamais commis ; `OSX86_IMPORT_TEST_MIB` pour changer la taille)
  est choisi dans `storage.html` par Playwright, importé, vérifié et listé ; le même fichier
  altéré d'un octet est refusé et le dossier effacé ; un fichier qui n'est pas un zip répond
  `pack-invalid` ; l'import personnel va sous le dossier de l'usager ; un paquet refait par
  `make-x86pack.py` s'importe aussi. Un second test crée le disque de données d'une VM, le
  retrouve intact et le voit partir avec `delete-layers`.
- À la main : servir la racine du dépôt et ouvrir `tests/OsX86.Tests/Storage/storage.html`.

## Décisions prises dans ce chantier

- Le C# décide, le worker exécute : la validation du manifeste et le plan de reprise sont en C#
  (testables sans navigateur) ; le worker ne télécharge que la liste qu'on lui donne et revérifie
  les noms avant de créer un dossier.
- Verrou par `navigator.locks` (attente bornée à 2 s), libéré par le navigateur, plutôt qu'un
  fichier de verrou avec échéance ; repli sur l'exclusivité du `SyncAccessHandle`.
- Deux morceaux en parallèle par défaut, quatre au plus ; à remesurer sur R2.
- Une seule charge utile `image.bin` par version plus un plan des fichiers logiques, plutôt qu'un
  fichier OPFS par fichier logique : l'écriture reste séquentielle par morceau et la position d'un
  fichier vient du manifeste.
- `storage-worker.js` tient en un fichier d'environ 1 000 lignes (dont 60 de protocole en tête) : un
  worker se charge par URL, et le couper en deux aurait ajouté un `importScripts` et un second
  téléchargement pour séparer ce qui ne se réutilise pas ailleurs.
- Non vérifié ici : Firefox et Safari (E3 a vu Firefox se comporter comme Chrome sur le
  téléchargement ; Safari n'a pas de Mac pour le mesurer), le vrai R2 (origine à obtenir, 202 A),
  le chargement du module sous Kazo (chantier 8).
