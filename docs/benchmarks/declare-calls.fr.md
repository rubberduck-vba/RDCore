# Bancs d'essai : appels Declare
<sup>_This document is available in [English](declare-calls.md)_</sup>

---
Du code VBA qui appelle des fonctions natives de `kernel32` par des instructions `Declare`, un cas pour chaque façon dont un argument passe au code
natif : aucun argument, un scalaire par référence, un `String` par valeur, et deux tableaux de `Byte` passés `As Any`. Chaque cas chronomètre une
boucle d'appels comme un tout.

La source est le module [`DeclareCases.bas`](https://github.com/rubberduck-vba/RDCore/blob/main/RDCore.CLI/Bench/Declare/DeclareCases.bas), intégré
à `rdc`. Ces cas ne sont mesurés que lors de l'exécution de référence, sur Excel 64 bits (voir [Mesurer MS-VBA](index.fr.md#mesurer-ms-vba)), et
leurs badges donnent la date de cette exécution plutôt qu'un chiffre à jour. Chaque badge donne le temps de RD-VBA en multiple de celui de MS-VBA
([comment les chiffres sont mesurés](../performance.fr.md#comment-les-chiffres-sont-mesurés)).

## Comment les cas s'exécutent

RD-VBA exécute les cas à partir du programme `Program.bas`, qui prend le nombre d'exécutions sur la ligne de commande :

[!code-vb[](../../RDCore.CLI/Bench/Declare/Program.bas#Main)]

MS-VBA exécute `RunDeclareCases` à partir d'un classeur dans Excel. Chaque cas prépare ses arguments, fait un appel non chronométré dont il vérifie le
résultat, puis chronomètre sa boucle d'appels. Une vérification qui échoue lève l'erreur 5, et l'exécution de référence n'écrit alors aucun chiffre.
Les déclarations et les cas sont sous `#If Win64 Then` : sur Excel 32 bits, le module n'a aucun cas, et `rdc bench-msvba` laisse la section telle
qu'elle est.

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#RunDeclareCases)]

## Déclarations

Le module déclare les fonctions qu'il appelle, et le compteur où il lit ses temps, en microsecondes :

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#Declarations)]

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#Since)]

## Cas

L'exécution de référence fait confiance à `kernel32` : RD-VBA l'appelle donc dans son propre processus, comme MS-VBA
([De confiance, dans le processus](#de-confiance-dans-le-processus)). Les badges donnent ces chiffres. Avec une bibliothèque à laquelle la politique
d'exécution ne fait pas confiance, RD-VBA l'appelle plutôt dans un processus distinct : ses chiffres sont sous [Dans l'hôte externe](#dans-lhôte-externe).

| Cas | Appel | Appels par exécution | RD-VBA ÷ MS-VBA |
|---|---|---|---|
| `Declare.NoArguments` | `GetTickCount64()` | 1 000 | ![Declare.NoArguments](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Declare.NoArguments.json) |
| `Declare.ByRefScalar` | `QueryPerformanceCounter C`, un `Currency` par référence | 1 000 | ![Declare.ByRefScalar](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Declare.ByRefScalar.json) |
| `Declare.StringArgument` | `lstrlenA(S)`, un `String` de 64 caractères par valeur | 1 000 | ![Declare.StringArgument](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Declare.StringArgument.json) |
| `Declare.ByteArray16` | `RtlMoveMemory A(0), B(0), 16`, deux tableaux de 16 octets | 1 000 | ![Declare.ByteArray16](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Declare.ByteArray16.json) |
| `Declare.ByteArray4096` | `RtlMoveMemory A(0), B(0), 4096`, deux tableaux de 4 096 octets | 100 | ![Declare.ByteArray4096](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Declare.ByteArray4096.json) |

### NoArguments

Aucun argument et un résultat scalaire : ce que coûte n'importe quel appel.

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#NoArguments)]

### ByRefScalar

Un `Currency` passé par référence, que la fonction écrit.

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#ByRefScalar)]

### StringArgument

Un `String` passé par valeur à une fonction ANSI, comme le code VBA en passe un. Les deux moteurs convertissent le texte en ANSI pour l'appel et le
réécrivent après; les deux étapes font partie du chiffre.

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#StringArgument)]

### ByteArray16 et ByteArray4096

Deux tableaux de `Byte` passés `As Any` par leur premier élément : la fonction lit l'un (`Source`) et écrit l'autre (`Destination`). RD-VBA passe
chaque tableau en entier, quel que soit l'argument de longueur : chaque cas a donc des tableaux de sa taille exacte.

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#ByteArray)]

## De confiance, dans le processus

Une bibliothèque à laquelle la politique d'exécution fait confiance est appelée dans le propre processus de RD-VBA, sans l'hôte externe, quand le code
du programme et ses `Declare` le permettent ([**RD-VBAL §2.3.4** Trusted libraries](../specs/rd-vbal.2.3.4.external-host.md#trusted-libraries)). Le
module de ces cas le permet. L'exécution de référence fait confiance à `kernel32` dans le fichier `platform-settings.json` de la plateforme, et il en va
de même de qui exécute les cas pour comparer :

```json
{ "Configuration": { "Environment": { "ExecutionPolicy": { "LibraryImports": { "TrustedLibraries": [ "kernel32" ] } } } } }
```

Les badges donnent ces chiffres, mesurés le 2026-12-18 au commit `23988b4ed`, sur Windows 64 bits, lors de l'exécution de référence des cas Declare
(Excel 64 bits).

| Cas | MS-VBA, µs par appel | De confiance, µs par appel | De confiance ÷ MS-VBA |
|---|---|---|---|
| `Declare.NoArguments` | 1,16 | 4,66 | 4,0x |
| `Declare.ByRefScalar` | 1,19 | 6,99 | 5,9x |
| `Declare.StringArgument` | 1,40 | 8,99 | 6,4x |
| `Declare.ByteArray16` | 1,23 | 18,3 | 14,8x |
| `Declare.ByteArray4096` | 1,28 | 16,8 | 13,1x |

Dans le processus, l'aller-retour disparaît, et il reste le travail autour de l'appel natif. Les deux cas de tableaux prennent de 17 à 18 µs par appel,
soit de 8 à 14 µs de plus que les cas scalaires (de 4,7 à 9,0 µs), quelle que soit la taille du tableau : ce que coûte le passage d'un tableau.

## Dans l'hôte externe

Avec une bibliothèque à laquelle la politique d'exécution ne fait pas confiance, RD-VBA fait chaque appel natif dans un processus distinct,
l'[hôte externe](../specs/rd-vbal.2.3.4.external-host.md), et lui passe l'appel et son résultat par un canal nommé. MS-VBA appelle la DLL dans son
propre processus. Chaque appel à l'hôte externe fait un aller-retour entre les deux processus, qui coûte à lui seul environ 52 µs sur les 12 cœurs de la
machine de référence. Dans les cas avec des arguments scalaires et dans ByteArray16, cet aller-retour fait l'essentiel de l'appel, et le ratio mesure
le passage entre les processus plus que la fonction native. Dans ByteArray4096, les octets des tableaux vont aussi vers l'hôte externe et en reviennent.

Ces chiffres n'ont pas de badge. Ils ont été mesurés le 2026-12-18 au commit `23988b4ed`, sur Windows 64 bits, lors d'une exécution des cas Declare qui
leur est propre : la colonne MS-VBA est celle de cette exécution.

| Cas | MS-VBA, µs par appel | Hôte externe, µs par appel | Hôte externe ÷ MS-VBA |
|---|---|---|---|
| `Declare.NoArguments` | 1,25 | 66,3 | 53x |
| `Declare.ByRefScalar` | 1,23 | 107 | 88x |
| `Declare.StringArgument` | 1,41 | 60,2 | 43x |
| `Declare.ByteArray16` | 1,18 | 78,9 | 67x |
| `Declare.ByteArray4096` | 1,22 | 84,2 | 69x |

## Voir aussi

- [Bancs d'essai](index.fr.md)
- [Performance](../performance.fr.md#appels-declare)

---
[ACCUEIL](../index.fr.md) • [HOME](../index.md) | ℹ️ [BIENVENUE](../introduction.fr.md) • [WELCOME](../introduction.md) | 🧩 [BÂTISSONS](../getting-started.fr.md) • [BUILD](../getting-started.md) | [**RD-VBAL**](/RDCore/specs/rd-vbal.html) | [SDK](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.html) | 🌐 [rubberduckvba.ca](https://rubberduckvba.ca)

---
