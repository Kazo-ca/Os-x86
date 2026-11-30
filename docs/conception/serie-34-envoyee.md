# Série 34 — Route du shell vers les apps à capacité d'exécution (312 à 318)

Posée le 2026-11-30 par la session Kazo, avant le code de l'ADR 0251. Rien n'est accepté par défaut.

## 312. `ProgramHost` : dans ce chantier ou dans celui de l'ADR 0252 ?

L'étape 2 de la route demande d'abord à l'app qui a démarré le shell si elle prend le programme (251 A). Les deux ADR comptent ce contrat dans leurs conséquences. Dans Kazo, seul le Terminal le fournira, au chantier 0252. Sans lui, la route passe à l'étape 3 ; rien d'autre dans 0251 n'en dépend.

- A) Le contrat et l'étape 2 sont livrés ici et testés avec un hôte de test. Le chantier 0252 le fournit dans le Terminal et ajoute ses membres à la session plein écran. ✨(Recommandé)
- B) Tout est livré avec 0252. D'ici là, la route saute l'étape 2.
- C) L'étape 2 est livrée ici, mais le contrat reste interne à l'OS. 0252 le rend public dans le SDK.
- D) Autre : (Spécifiez)

## 313. Comment une app refuse-t-elle un programme ?

L'ADR dit « avant sa première fenêtre », par `AppLaunchResult.Refused`. Ce type est interne à l'OS, pas au SDK. De plus, le code d'une app fenêtrée ne tourne qu'une fois sa fenêtre ouverte. Une commande, elle, peut refuser avant sa première sortie.

- A) Le SDK donne le programme reçu et une méthode pour le refuser avec une raison (`KazoProgram.Current`, `KazoProgram.RefuseAsync`). Une commande refuse avant sa première sortie. Une app fenêtrée refuse pendant son initialisation : sa fenêtre peut apparaître un instant, puis l'OS la ferme et le shell passe au candidat suivant. ✨(Recommandé)
- B) Comme A, mais la fenêtre reste cachée jusqu'à la fin de l'initialisation (10 s au plus). Aucune fenêtre n'apparaît en cas de refus, mais le gestionnaire de fenêtres doit changer.
- C) Seules les commandes peuvent refuser. Une app fenêtrée affiche elle-même son erreur, et le shell ne passe pas au candidat suivant.
- D) Autre : (Spécifiez)

## 314. Comment choisir l'app par défaut de l'action `execute` ?

Une association par défaut ne vise aujourd'hui que `open` ou `edit`, et seulement une app fenêtrée : la commande `x86` ne pourrait jamais être choisie. `xdg-mime default` n'écrit que `open`. L'ADR veut s'en servir aussi pour `execute`, sans dire ce que devient `open`.

- A) `xdg-mime default` règle `open` et `execute`, pour celles de ces actions que l'app déclare pour ce type. Les Paramètres montrent les deux séparément. Une commande est acceptée pour `execute` seulement. ✨(Recommandé)
- B) `xdg-mime default` ne règle toujours que `open`. Une option `--action execute`, propre à Kazo, règle l'autre.
- C) `xdg-mime` ne change pas. `execute` se choisit dans les Paramètres ou par « Toujours utiliser cette app ».
- D) Autre : (Spécifiez)

## 315. Que fait le shell si « Ouvrir avec » est annulée ou ne peut pas s'afficher ?

Avec plusieurs candidats et sans app par défaut, l'ADR ouvre cette fenêtre, jamais une question au terminal. La fenêtre dépend de celle de l'app hôte, et un shell lancé par un script ou un service peut ne pas en avoir. L'ADR ne dit rien non plus d'une annulation. Dans tous les cas, « Ouvrir avec » devra aussi montrer les commandes candidates.

- A) Annulée : rien n'est lancé, code 126. Impossible à afficher : code 126, avec sur la sortie d'erreur la liste des candidats et la commande pour en choisir un par défaut. ✨(Recommandé)
- B) Annulée : code 130, comme Ctrl+C. Impossible à afficher : comme A.
- C) Annulée : code 126. Impossible à afficher : le premier candidat par ordre d'identifiant est lancé.
- D) Autre : (Spécifiez)

## 316. Que faire d'un format reconnu quand aucune app ne l'exécute ?

L'ADR dit qu'un `.bat` n'est « jamais » lu comme un script du shell. Mais sans candidat, et tant que le catalogue du Store ne liste pas les formats (242 A), elle revient au comportement actuel. Un `.bat` qui a le bit d'exécution serait alors exécuté par `hsh`.

- A) Si un détecteur a reconnu le format, le fichier n'est jamais lu comme un script : « cannot execute binary file », code 126. Le message « Aucune application n'ouvre les fichiers .bat » viendra avec le catalogue (242 A). Sans détecteur, rien ne change. ✨(Recommandé)
- B) Le comportement actuel s'applique, même à un format reconnu : un `.bat` qui a le bit d'exécution est lu par `hsh`.
- C) Comme A, mais avec le message « Aucune application n'ouvre les fichiers .bat » dès maintenant (change 242 A).
- D) Autre : (Spécifiez)

## 317. Dans quel ordre interroger les détecteurs de format ?

L'ADR dit « dans l'ordre d'installation », et le premier qui répond décide. Mais le catalogue trie les apps par identifiant et ne garde pas cet ordre. Cela ne compte que si deux Features reconnaissent le même fichier.

- A) L'ordre des identifiants, comme dans le reste du catalogue : il est le même sur toutes les machines. ✨(Recommandé)
- B) L'ordre d'installation : l'OS enregistre la date d'installation de chaque Feature.
- C) Tous les détecteurs sont interrogés. Si leurs types diffèrent, le programme est refusé (126, journal).
- D) Autre : (Spécifiez)

## 318. Faut-il protéger les scripts du shell ?

La route passe avant le bit d'exécution et avant la lecture du script. Sans détecteur, le type vient de l'extension, et un candidat unique est choisi sans question. Une app qui déclare `execute` pour `.sh` recevrait donc chaque `./script.sh` à la place du shell, sans que l'usager l'ait choisi.

- A) Les fichiers qui commencent par `#!` et ceux en `.sh`, `.bash` ou `.hsh` restent toujours au shell. Le validateur refuse `execute` sur ces extensions et sur les types MIME de script shell. ✨(Recommandé)
- B) Seuls les fichiers qui commencent par `#!` restent toujours au shell.
- C) Aucune protection : la route s'applique comme dans l'ADR.
- D) Autre : (Spécifiez)

## Réponses

Réponse du 2026-11-30, commune aux séries 33 et 34. Tes mots : « 317. b » puis « Pour le reste je suis d'accord avec tes recommendations ».

- 312 à 316 et 318 : **A**.
- 317 : **B**, et non la recommandation.

### Cas limites de 317 B

Ta réponse ne les couvre pas. La session Kazo les a réglés d'après le comportement actuel du code, et l'ADR Kazo 0289 les décrit. Les dates vont dans la section `[installed]` de `/etc/kazoos/features.config`.

- Une mise à jour ou un retour à une version antérieure garde la première date. Une Feature installée avant cette version de Kazo n'a pas de date, et une mise à jour ne lui en donne pas.
- Si la date ne peut pas être écrite, l'installation échoue.
- Retirer le paquet efface la date ; le réinstaller en donne une nouvelle.
- Une désinstallation par `apps.config` garde la date.
- Les Features intégrées à l'hôte n'ont pas de date et passent en premier.
- Viennent ensuite, par identifiant, celles dont la date manque ou est illisible (une date illisible ajoute un avertissement au journal système), puis les Features datées.
- À date égale, l'identifiant départage.
