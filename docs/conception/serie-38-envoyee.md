# Série 38 — Relais d'une Feature, code de l'ADR 0255 (350 à 359)

Posée le 2026-12-07 par la session Kazo du chantier 28 (branche `feature/28-relay-feature-identities`, tirée de `feature/base` ab2bf0bc), avant tout code. Elle compare l'ADR 0255 (2026-11-11) avec le code actuel. Rien n'est accepté par défaut.

## 350. Qui vérifie « réservé aux Features » ?

Le serveur ne voit que le compte, l'appareil (jeton) et l'`appId` ; il ne peut pas savoir qu'une app est une Feature. L'ADR 0233 fait déjà confiance à l'OS de l'appareil pour émettre les accords.

- A) L'OS vérifie « Feature + `network.real.access` » (`AppNetworkGateway`, SDK) ; le serveur exige l'accord de l'app avant d'accepter une identité, pour un flux comme pour un enregistrement. ✨(Recommandé)
- B) Comme A, plus une liste `IdentityApps` dans la config du serveur (par défaut `ca.kazo.x86`).
- C) Autre : (Spécifiez)

## 351. Par quelle API une Feature envoie-t-elle une décision ?

L'ADR ne nomme que `FlowIdentity` et `KazoRelayAudit.ReadAsync`, et dit que `RealNetworkGrantReconciler` réémet les identités à chaque synchro, ce qui suppose que l'OS les garde. Os-x86 garde déjà ses règles par préfixe (D23) : deux sources de vérité.

- A) SDK `KazoRelayIdentities.DecideAsync(...)` et `RevokeAsync(...)` (Features seulement), envoyés tout de suite à `POST /api/proxy/grants` ; l'OS ne garde rien, le réconciliateur ne touche pas aux identités, la Feature renvoie ses règles sur `4004`. ADR d'ajustement 0292. ✨(Recommandé)
- B) Comme l'ADR : l'OS garde les décisions et le réconciliateur les réémet.
- C) Autre : (Spécifiez)

## 352. Où le serveur range-t-il les enregistrements d'identité ?

Dans le domaine de synchro `grants`, l'OS les lirait comme des accords `network.real.access` ordinaires (un `Deny` aurait l'air d'un accord). Le serveur crée sa base avec `EnsureCreated` : une nouvelle table n'apparaît pas dans une base existante.

- A) Table `SyncRecords`, domaine réservé au serveur `proxy-identities`, que l'OS ne peut ni tirer ni pousser ; révision par identité, aucun changement de schéma ; l'OS lit les décisions par `GET /api/proxy/audit`. ✨(Recommandé)
- B) Domaine `grants`, capacité `network.real.access.identity` ignorée par l'OS au tirage.
- C) Une nouvelle table, avec migration.
- D) Autre : (Spécifiez)

## 353. Durées `Session` et `ProgramEnd` : date limite obligatoire et plafonnée ?

- A) Obligatoire pour les deux, plafonnée par le serveur à 24 h après l'envoi ; `Always` n'a pas de date. ✨(Recommandé)
- B) Obligatoire, sans plafond.
- C) `Session` plafonnée à 24 h, `ProgramEnd` sans plafond.
- D) Autre : (Spécifiez)

## 354. IPv6 refusé (174 A) : un nom qui a des adresses IPv4 et IPv6 ?

- A) Une IPv6 littérale est refusée (`4003`) ; pour un nom, le relais ne garde que les réponses IPv4 et refuse (`4003`) s'il n'y en a aucune. ✨(Recommandé)
- B) Tout nom qui a une réponse AAAA est refusé.
- C) Autre : (Spécifiez)

## 355. UDP pour un flux avec identité

- A) Bloquer UDP 53 seulement ; le reste suit la politique des apps (par défaut, seul 123 est ouvert). ✨(Recommandé)
- B) TCP seulement : tout UDP refusé.
- C) Autre : (Spécifiez)

## 356. Clé du compteur `MaxStreams` par identité (2 par défaut)

- A) Par appareil, app et identité, en mémoire comme le compteur de l'appareil. ✨(Recommandé)
- B) Par compte, app et identité, tous appareils confondus.
- C) Autre : (Spécifiez)

## 357. Portée `host:port` d'une décision

- A) Nom exact sans tenir compte de la casse, comparé à l'hôte de la demande (nom ou IP littérale), port exact ; `Any` couvre tout ; au plus 64 entrées. ✨(Recommandé)
- B) Comme A, plus des jokers `*.example.com`.
- C) Autre : (Spécifiez)

## 358. Codes d'erreur d'un refus

La Feature doit distinguer « refusé » et « pas encore décidé » pour ouvrir sa fenêtre.

- A) `ProxyErrorCode.IdentityDenied` et `IdentityUndecided` dans la raison de fermeture ; `KazoNetworkError.RelayIdentityDenied` et `RelayIdentityUndecided` au SDK. ✨(Recommandé)
- B) Seulement les codes de fermeture `4003` et `4004`.
- C) Autre : (Spécifiez)

## 359. Qui écrit dans le journal de l'usager ?

- A) Kazo fournit seulement `GET /api/proxy/audit` et `KazoRelayAudit.ReadAsync` (Features, accord de l'app requis, 7 jours, 1000 entrées) ; Os-x86 écrit ce qu'il veut dans le journal de l'usager. ✨(Recommandé)
- B) Kazo copie lui-même les refus d'identité dans le journal de l'usager.
- C) Autre : (Spécifiez)

## Réponses

Réponse du 2026-12-07, tes mots : « ok, toutes en A ».

- 350 à 359 : **A** partout. L'ADR d'ajustement Kazo 0292 les consigne (351 et 352 s'écartent du texte de l'ADR 0255).
