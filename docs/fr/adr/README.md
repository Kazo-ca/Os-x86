> [English version](../../en/adr/README.md)

# ADR d'Os-x86

Les décisions d'architecture propres à Os-x86. Celles qui changent Kazo OS sont des ADR du dépôt
[Kazo-ca/Os](https://github.com/Kazo-ca/Os/tree/main/doc/fr/wasm/dev/adr). Le registre des
décisions numérotées de la conception est dans [`../../conception/`](../../conception/).

| ADR | Titre | Statut |
| --- | --- | --- |
| [0001](0001-second-engine-unkernel.md) | Un second moteur : unkernel | Acceptée (Q4 : B) |
| [0002](0002-generic-screen-session.md) | Une session d'écran générique dans `Ix86` | Acceptée |
| [0003](0003-images-brought-by-the-user.md) | Images apportées par l'usager | Acceptée (Q8 : A) |
| [0004](0004-unkernel-guest-network.md) | Le réseau des invités unkernel | Acceptée |
| [0005](0005-unkernel-engine-in-the-worker.md) | Le moteur unkernel : noyau dans le worker, sessions terminal, images stockées | Proposée (chantier 2) |

Prochain numéro libre : **0009** (0006 à 0008 sont réservés aux chantiers 3 à 5 de Kazo Droid).
