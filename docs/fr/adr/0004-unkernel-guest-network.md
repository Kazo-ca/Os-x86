> [English version](../../en/adr/0004-unkernel-guest-network.md)

# ADR 0004 — Le réseau des invités unkernel

**Statut :** proposée le 2026-12-08, pour le [plan Android](../plan-android.md).

## Contexte

- Les VM v86 ont une carte Ethernet branchée sur le commutateur privé d'Os-x86. Leurs
  connexions sortent par la passerelle, qui applique les règles, la fenêtre de permission, les
  limites et le journal, puis par le relais de Kazo avec une identité par flux (chantier 12,
  décisions 161 A et 174 A, ADR 0255 de Kazo).
- unkernel a sa propre pile TCP/IP (celle de Linux). Il sort au niveau des connexions, pas des
  trames : un objet avec `connect` et `lookup` (et `udp`) porte le TCP et le DNS de l'invité. Le
  SDK fournit `wispBackend` et `policyBackend`, qui lit le nom demandé (SNI ou `Host`) avant
  chaque connexion.

## Décision

1. **Un `RelayNetworkBackend`** côté worker : chaque `connect(host, port)` de l'invité devient une
   demande à la passerelle d'Os-x86, qui décide (règles, fenêtre de permission, limites) puis
   ouvre un `IRelayStream` par le relais de Kazo. L'identité du flux est celle de la VM (une VM
   Android n'a pas de préfixe).
2. **DNS** : `lookup` passe par la passerelle (le même résolveur que les VM v86). Sans relais, un
   nom ne se résout pas.
3. **Le nom vérifié est celui qu'on connecte** (`connectByName`), pour qu'une règle sur un nom ne
   soit pas contournée par une autre adresse.
4. **Pas de serveur Kazo, pas d'internet** : la VM démarre sans réseau et l'app le dit. Aucun
   serveur Wisp public n'est utilisé.
5. **UDP** : refusé en V1, comme dans wasmdroid.
6. **Pas de commutateur privé** pour ces VM en V1 : elles ne voient pas les VM v86. Un pont pourra
   venir plus tard, avec TUN côté unkernel.

## Conséquences

- Le chantier 4 dépend du relais de Kazo de l'ADR 0255. Tant qu'il n'est pas codé, Os-x86 a
  `UnavailableRelay`, et les tests utilisent `LocalTestRelay`.
- Le journal réseau d'Os-x86 montre les flux d'Android comme ceux des autres VM.
