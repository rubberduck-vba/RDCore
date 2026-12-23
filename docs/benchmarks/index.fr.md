# Bancs d'essai
<sup>_This document is available in [English](index.md)_</sup>

---
`rdc bench` chronomètre un ensemble de modules VBA intégré à `rdc` : le corpus. Chaque cas est une `Public Sub Bench*()` de l'un de ses modules
standard, et ses modules de classe contiennent ce qu'appellent les cas. Les pages ci-dessous donnent la source de chaque cas, telle qu'elle s'exécute.
Son chiffre, et la façon dont les chiffres sont mesurés, sont à la page [Performance](../performance.fr.md).

## Les groupes

| Groupe | Module | Ce que mesurent ses cas |
|---|---|---|
| [Appels](calls.fr.md) | `Calls.bas` | Des appels à une procédure, aux membres d'un objet et à la bibliothèque standard |
| [Instructions](statements.fr.md) | `Statements.bas` | `Set`, l'affectation d'un membre et d'un champ, `Select Case`, des conditions, l'instruction `Mid$`, `On Error Resume Next` |
| [Tableaux](arrays.fr.md) | `Arrays.bas` | Chaque élément d'un tableau de `Long` et de tableaux `Variant` à deux dimensions |
| [Chaînes](strings.fr.md) | `Strings.bas` | L'affectation, la concaténation et la comparaison, et des chaînes passées à une procédure |
| [Calcul numérique](numeric.fr.md) | `Numeric.bas` | De l'arithmétique sur des opérandes typés et `Variant` |
| [Variables et paramètres](variables-and-parameters.fr.md) | `Slots.bas` | Des paramètres et des variables locales, une variable de module, une variable locale `Static` |
| [Bibliothèque standard](standard-library.fr.md) | `StdLib.bas` | Une fonction de la bibliothèque standard par cas |
| [Automatisation d'Excel](excel-automation.fr.md) | `ExcelCases.bas` | Des cellules d'une feuille lues et écrites, en bloc et cellule par cellule |
| [Appels Declare](declare-calls.fr.md) | `DeclareCases.bas` | Des fonctions natives appelées par `Declare`, un cas pour chaque façon dont un argument passe |

Les cas d'automatisation d'Excel et les cas Declare ne font pas partie du corpus : ils ne sont
mesurés que lors de l'exécution de référence (voir [Mesurer MS-VBA](#mesurer-ms-vba)), les cas Declare sur Excel 64 bits.

## Exécuter les bancs d'essai

Une fois `rdc` installé (voir [Démarrer avec RDCore](../getting-started.fr.md)), cette commande exécute chaque cas du corpus :

```
rdc bench
```

| Option | Ce qu'elle fait |
|---|---|
| `--runs <n>`, `-r <n>` | Exécute chaque cas `n` fois (3 par défaut). |
| `--filter <texte>`, `-f <texte>` | N'exécute que les cas dont le nom `Module.Procedure` contient le texte, par exemple `--filter Strings.` La ligne `indent` (le shell qui indente un programme de 5 000 lignes, la plus rapide de 10 exécutions) s'exécute quand son nom, `Indent.Program`, contient le texte. |
| `--list`, `-l` | Liste les cas sans les exécuter. |
| `--engine <moteur>`, `-e <moteur>` | Exécute les cas avec `Compiled` ou `Interpreter`, au lieu du moteur d'exécution configuré. |
| `--no-warm-up` | Chronomètre chaque cas dès sa première exécution. |

Avant ses exécutions chronométrées, chaque cas est exécuté sans chronomètre jusqu'à ce que .NET ait fini d'optimiser le code qu'il appelle : au moins
31 fois, puis jusqu'à ce que le compilateur JIT n'ait rien compilé pendant 250 ms, pendant 5 secondes au plus. D'ici là, une exécution peut prendre
plusieurs fois plus de temps que les suivantes. La ligne `warm-up` du rapport donne le nombre
d'exécutions non chronométrées de l'ensemble des cas, ou `none` avec `--no-warm-up`.

Le temps d'une exécution est la durée de l'appel de la procédure du cas, lue dans l'exécution juste avant l'appel et juste après son retour, comme le classeur Excel chronomètre l'appel dans MS-VBA. Le démarrage et la fin de l'exécution n'y sont pas. Les chiffres de référence du 2026-12-17 chronométraient encore l'exécution entière.

Pour chaque cas, le rapport donne son exécution la plus rapide et sa médiane, ce qu'a alloué son exécution la plus rapide, et les collectes de
mémoire de chaque génération faites pendant qu'elle s'exécutait. Avant les cas, il donne le temps qu'a pris le corpus pour être analysé
syntaxiquement, chargé et analysé, et le coût fixe d'une exécution : ce qu'alloue une exécution d'une `Sub` vide, la plus petite d'au moins cinq
exécutions. La colonne `net` de chaque cas est ce qu'a alloué son exécution la plus rapide, moins ce coût fixe, ou 0
quand elle n'a pas alloué plus que ce coût.

L'exécution de référence garde la plus rapide de sept exécutions, comme le fait `rdc bench --runs 7`. Les temps sur une autre machine diffèrent de
ceux de la machine de référence : comparez donc des exécutions faites sur la même machine, soit deux compilations de `rdc`, soit votre code avant et
après une modification.

`rdc bench <chemin>` chronomètre les `Public Sub Bench*()` des modules standard d'un espace de travail plutôt que le corpus (voir
[Le _shell_ et les commandes rdc](../rdc.fr.md)).

## Mesurer MS-VBA

L'exécution de référence mesure MS-VBA et RD-VBA sur la même machine, avec `rdc bench-msvba`. Elle exige Windows, Excel et le paramètre « Accès
approuvé au modèle d'objet du projet VBA » d'Excel (Fichier > Options > Centre de gestion de la confidentialité > Paramètres du Centre de gestion de
la confidentialité > Paramètres des macros).

```
rdc bench-msvba
```

La commande exécute trois sections dans MS-VBA, dans un Excel masqué, et dans RD-VBA : le corpus (`corpus`), les cas d'automatisation d'Excel
(`excel`) et les cas Declare (`declare`). Chaque section s'exécute en rondes alternées qui lui sont propres : MS-VBA en premier dans les rondes
impaires, RD-VBA en premier dans les rondes paires. RD-VBA réchauffe chaque cas du corpus comme le fait `rdc bench`; MS-VBA l'exécute d'abord deux
fois sans chronomètre, puisqu'il compile une procédure une seule fois, au premier appel. La commande garde l'exécution la plus rapide de chaque cas de
chaque côté, sur l'ensemble des rondes, et écrit les chiffres dans `msvba.json`. Rien n'est écrit à moins que chaque cas ait un chiffre des deux
côtés.

La section Declare est sautée, avec un avertissement, et le fichier conserve les chiffres qu'il a pour elle, dans deux cas : Excel est en 32 bits, ou la
politique d'exécution de la plateforme ne permet pas à RD-VBA d'appeler `kernel32` dans son processus, parce que la bibliothèque n'est pas de confiance
ou qu'une règle refuse l'appel. La commande n'établit pas la politique : [Appels Declare](declare-calls.fr.md#de-confiance-dans-le-processus) donne les
paramètres.

Avec ses deux chiffres, `msvba` et `rdvba`, la commande écrit pour chaque cas l'écart entre les rondes de chaque côté, `msvbaSpread` et `rdvbaSpread` :
l'exécution la plus rapide de la ronde la plus lente divisée par celle de la ronde la plus rapide, à deux décimales. Un écart de 1 veut dire que les
rondes ont donné le même temps, ou qu'il n'y en avait qu'une. Après avoir écrit le fichier, la commande liste les cas dont l'écart dépasse 1,15 d'un
côté ou de l'autre.

| Option | Ce qu'elle fait |
|---|---|
| `--out <fichier>`, `-o <fichier>` | Écrit les chiffres dans ce fichier au lieu de `msvba.json`. |
| `--only <sections>` | N'exécute que les sections nommées, séparées par des virgules (`corpus`, `excel`, `declare`), et les réécrit dans le fichier existant, qui conserve ses autres sections telles quelles. Le fichier doit exister. |
| `--rounds <n>` | Exécute `n` rondes du corpus et des cas Declare (5 par défaut). |
| `--excel-rounds <n>` | Exécute `n` rondes des cas d'automatisation d'Excel (3 par défaut). |
| `--runs <n>`, `-r <n>` | Exécute chaque cas du corpus et chaque cas Declare `n` fois par ronde (7 par défaut). |
| `--excel-runs <n>` | Exécute chaque cas d'automatisation d'Excel `n` fois par ronde (5 par défaut). |

Chaque section du fichier a son propre en-tête : le commit de `rdc`, la date, l'Excel, la machine, et une ligne `method` qui dit comment ses rondes ont
été exécutées. L'en-tête du corpus est la `reference` du fichier, et ses chiffres sont `cases`; `excel` et `declare` ont chacune leurs propres
`reference` et `cases`. Les chiffres de MS-VBA du site viennent de `RDCore.CLI/Bench/Reference/msvba.json`. Sa section du corpus a les cas du corpus
intégré, chacun avec un chiffre des deux côtés, et aucune fusion ne publie de chiffres tant que ce n'est pas le cas : un cas ajouté,
renommé ou retiré demande d'exécuter de nouveau la section du corpus (`--only corpus`) à un commit qui a les cas du corpus, ce qui remplace les chiffres
de la section.

## Voir aussi

- [Performance](../performance.fr.md)
- [Le _shell_ et les commandes rdc](../rdc.fr.md)

---
[ACCUEIL](../index.fr.md) • [HOME](../index.md) | ℹ️ [BIENVENUE](../introduction.fr.md) • [WELCOME](../introduction.md) | 🧩 [BÂTISSONS](../getting-started.fr.md) • [BUILD](../getting-started.md) | [**RD-VBAL**](/RDCore/specs/rd-vbal.html) | [SDK](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.html) | 🌐 [rubberduckvba.ca](https://rubberduckvba.ca)

---
