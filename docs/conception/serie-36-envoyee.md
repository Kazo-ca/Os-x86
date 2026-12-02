# Série 36 — BoxedWine sur Kazo 3.6.1 (326 à 329)

Posée le 2026-12-01 par la session BoxedWine du chantier 13b (PR Kazo-ca/Os-App-BoxedWine#3), après l'épinglage de Kazo 3.6.1 et l'essai complet dans un vrai Kazo. Rien n'est accepté par défaut.

## 326. Sous-module d'Os-x86 et version de Kazo

Le `j0/base` d'Os-x86 épinglait encore Kazo 3.5.2 quand la question a été posée, et la PR Kazo-ca/Os-x86#21, qui le passe à 3.6.1, n'était pas fusionnée.

- A) Garder le sous-module sur l'ancien commit et accepter en CI une version mineure plus ancienne, avec un avertissement. Une petite PR déplace ensuite le sous-module et rend la CI stricte. ✨(Recommandé)
- B) Attendre la fusion d'Os-x86 et pointer le sous-module sur son commit avant de fusionner la PR de BoxedWine.
- C) Garder la règle souple pour de bon.
- D) Autre : (Spécifiez)

## 327. L'hôte de développement de l'essai va-t-il dans le dépôt ?

Il a servi aux deux essais (Kazo, Feature Os-x86, BoxedWine, packs servis en local), mais n'est pas commité. Il ne se construit qu'en Release : en Debug, BoxedWine et Os-x86 prendraient Kazo dans deux sous-modules différents.

- A) L'ajouter dans une PR à part (`src/BoxedWine.Os`, hors de la solution, Release seulement), avec une page « Essayer BoxedWine » dans les docs. ✨(Recommandé)
- B) Ne pas l'ajouter ; l'essai reste décrit dans les docs.
- C) Autre : (Spécifiez)

## 328. La recette linux-base d'Os-x86 ne se reconstruit plus

Alpine ne sert plus les paquets épinglés (`linux-virt 6.18.64-r0`, `busybox 1.37.0-r31`). Le pack Wine de l'essai a été refait depuis l'étape `slim`, sur des images antérieures.

## 329. Automatise-t-on l'essai de bout en bout de BoxedWine ?

Les deux essais ont été faits à la main dans le navigateur.

- A) Plus tard, avec l'hôte de 327 A : un test `e2e` Playwright (double-clic, sortie, Ctrl+C), lancé la nuit et à la demande avec le pack Wine, comme les tests `guest` d'Os-x86. ✨(Recommandé)
- B) Rien d'automatisé au jalon 0.
- C) Autre : (Spécifiez)

## Réponses

- 326 et 328 : réglées par la fusion de Kazo-ca/Os-x86#21 (accordée par toi le 2026-12-01), avant que la question te parvienne. La PR #21 épingle Kazo 3.6.1 et réépingle les paquets Alpine (`linux-virt 6.18.66-r0`, `busybox 1.37.0-r32`). La PR BoxedWine #3 a alors pointé le sous-module sur ce commit, avec une CI stricte (même version, même commit de Kazo), ce qui revient à 326 B.
- 327 et 329 : réponse du 2026-12-01, tes mots : « ok, recommandés ». **A** pour les deux.
