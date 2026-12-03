# Série 37 — Expéditeur marqué, code de l'ADR 0253 (340 à 345)

Posée le 2026-12-02 par la session Kazo du chantier 27 (branche `feature/27-marked-sender`, tirée de `feature/base` 7c270b9c), avant tout code. Elle compare l'ADR 0253 (2026-11-11) avec le code actuel. Rien n'est accepté par défaut.

Déjà en place, sans question : `IFeatureServiceContext.Caller` (ADR 0262), `UserEventAuthor.SenderAppId` (ADR 0254), `Notification.SourceAppId`. Décidé sans question par la session : `TerminalExecutionContext.Sender` reprend celui du contexte de l'app ; le codec des workers (ADR 0070) transporte l'expéditeur ; `AppIntentDelivery.SenderAppId` devient un alias de `Sender.AppId` ; aucun code de permission n'est touché.

## 340. Où met-on l'expéditeur, alors qu'un lancement simple n'a pas d'intent ?

L'ADR dit que l'app lit son expéditeur dans `IAppExecutionContext.Intent?.Sender`, mais `Intent` vaut null pour un lancement simple, et `WindowAppBase.LaunchIntent` s'en sert. Donner un intent à chaque lancement changerait ce que les apps voient.

- A) Un `IAppExecutionContext.Sender` toujours rempli par l'OS au lancement, et `AppIntentDelivery.Sender` pour chaque intent livré (au lancement ou à une app déjà ouverte par `IntentReceived`). `Intent` reste null pour un lancement simple. ✨(Recommandé)
- B) Chaque lancement porte un intent (`launch-app` ou `open-file`) avec son `Sender` ; `Intent` n'est plus jamais null.
- C) Autre : (Spécifiez)

## 341. Comment l'OS sait-il qu'un lancement de l'explorateur ou du bureau est `Desktop` et pas `App` ?

L'explorateur et le bureau sont des apps qui passent par le SDK (`Intents.OpenFileAsync`, `Intents.LaunchAsync`). L'expéditeur est fixé par l'OS, et le répartiteur ne connaît que `CallerAppId`.

- A) L'OS garde la liste de ses apps de surface (`org.kazoos.desktop`, `org.kazoos.file-explorer`) : une demande qui vient d'elles est `Desktop` avec leur id, toute autre est `App`. ✨(Recommandé)
- B) Toute demande par le SDK est `App` ; seuls le menu Démarrer, la barre des tâches, l'écran mobile et le démarrage du bureau sont `Desktop`.
- C) Un paramètre « geste de l'usager » sur l'appel du SDK, fourni par l'appelant, donc falsifiable.
- D) Autre : (Spécifiez)

## 342. Quel `AppId` pour un lancement `Desktop` venu de l'hôte, et pour un lancement `System` ?

Le code utilise déjà `org.kazoos.shell` comme expéditeur des intents de l'hôte (`DesktopSurfaceHost`, `FileContextMenuLauncher.ShellAppId`).

- A) `Desktop:org.kazoos.shell` pour le menu Démarrer, la barre des tâches, l'écran mobile et le démarrage du bureau ; `System:org.kazoos.system` pour le démarrage automatique, les services, l'activation d'une app web et le lien `?autolaunch=`. ✨(Recommandé)
- B) `Desktop:org.kazoos.desktop` pour tout ce qui vient de l'hôte ; `System` avec l'id de l'app lancée.
- C) Autre : (Spécifiez)

## 343. Journalise-t-on dans syslog chaque commande tapée au terminal ?

Linux n'écrit pas chaque exec dans syslog (c'est le rôle d'auditd). Os-x86 veut savoir qui a lancé un programme ; `./x.exe` passe par un lancement avec programme (ADR 0251).

- A) Chaque lancement, sauf une commande (app `Terminal`) lancée par un shell sans programme : les fenêtres, les services et `./x.exe` sont journalisés, `ls` ne l'est pas. ✨(Recommandé)
- B) Chaque lancement, commandes comprises.
- C) Seulement les fenêtres et les services.
- D) Autre : (Spécifiez)

## 344. Quel expéditeur pour les commandes d'un `ExecuteCommandIntent` ?

Une app peut exécuter une ligne de commande dans un shell non interactif (ADR 0050), qui tourne dans son processus.

- A) `Shell` avec l'id de l'app qui a demandé. ✨(Recommandé)
- B) `App` avec l'id de l'app qui a demandé ; `Shell` réservé au terminal interactif.
- C) Autre : (Spécifiez)

## 345. Ajoute-t-on la sorte d'expéditeur au journal de l'usager ?

Le journal de l'usager (ADR 0254) garde déjà l'id de l'app expéditrice (propriété `sender`). Sans la sorte, le journal d'Os-x86 ne distingue pas `Desktop:org.kazoos.shell` d'un lancement par une app.

- A) Oui, une propriété `sender-kind` à côté de `sender`, en minuscules (`app`, `shell`, `desktop`, `notification`, `system`). ✨(Recommandé)
- B) Non, l'id seulement.
- C) Autre : (Spécifiez)

## Réponses

Réponse du 2026-12-02, tes mots : « ok, recommandés ».

- 340 à 345 : **A** partout. L'ADR d'ajustement (0291 si libre) les consigne.
