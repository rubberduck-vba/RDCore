# Bancs d'essai : tableaux
<sup>_This document is available in [English](arrays.md)_</sup>

---
Chaque élément d'un tableau écrit, puis lu. Chaque tableau des trois premiers cas a 30 000 éléments (`Size`) : 300 × 100 pour les tableaux à deux dimensions. `BenchRecordArray` a `Size` enregistrements, écrits et lus en deux boucles. `BenchRecordCopy` a deux tableaux de `Size` enregistrements et `BenchRecordElementArgument` un seul, chacun traité en une seule boucle. `BenchObjectArray` a 1 000 objets et 100 passes.

La source est le module [`Arrays.bas`](https://github.com/rubberduck-vba/RDCore/blob/main/RDCore.CLI/Bench/Corpus/Arrays.bas) du corpus intégré à `rdc`. Chaque badge donne le temps de RD-VBA en multiple de celui de MS-VBA ([comment les chiffres sont mesurés](../performance.fr.md#comment-les-chiffres-sont-mesurés)).

## Déclarations

Le module déclare la taille et un type défini par l'utilisateur :

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#Declarations)]

## Cas

### BenchArrayFillAndSum

Écrire, puis lire, chaque élément d'un tableau de `Long`.

![Arrays.BenchArrayFillAndSum](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchArrayFillAndSum.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchArrayFillAndSum)]

### BenchVariantArray2D

Un tableau `Variant` à deux dimensions, chaque élément doublé.

![Arrays.BenchVariantArray2D](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchVariantArray2D.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchVariantArray2D)]

### BenchVariantHeldArray2D

La même chose, le tableau contenu dans un `Variant`, comme le donne `V = Range(...).Value`.

![Arrays.BenchVariantHeldArray2D](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchVariantHeldArray2D.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchVariantHeldArray2D)]

### BenchRecordArray

Les champs d'enregistrements dans un tableau : `Size` enregistrements `OrderLine`, chaque ligne remplie, puis totalisée à partir de ses propres champs.
`OrderLine` est dans les [déclarations](#déclarations) du module.

![Arrays.BenchRecordArray](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchRecordArray.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchRecordArray)]

### BenchRecordCopy

Des enregistrements copiés en entier : chaque ligne d'une commande copiée dans un second tableau, puis de celui-ci dans une variable d'enregistrement, qui est recopiée dans le premier tableau.

Le chiffre alloué est le stockage propre des tableaux : un tableau d'enregistrements reçoit ses octets à l'écriture de son premier élément, là où MS-VBA les reçoit au `ReDim`.

![Arrays.BenchRecordCopy](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchRecordCopy.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchRecordCopy)]

### BenchRecordElementArgument

Un enregistrement d'un tableau passé par référence : chaque ligne d'une commande donnée à une procédure qui écrit l'un de ses champs.

![Arrays.BenchRecordElementArgument](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchRecordElementArgument.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchRecordElementArgument)]

### BenchObjectArray

Les champs d'objets dans un tableau : 1 000 objets, puis 100 passes qui lisent deux champs de chacun.
Il lit `X` et `Y` de [`Point`](statements.fr.md#point).

![Arrays.BenchObjectArray](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchObjectArray.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchObjectArray)]

### BenchArrayElementByRef

Un élément d'un tableau passé par référence : chacun des `Size` éléments d'un tableau de `Long` donné à une procédure qui ajoute un à son paramètre, en 10 passes, puis les éléments additionnés.

![Arrays.BenchArrayElementByRef](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchArrayElementByRef.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchArrayElementByRef)]

## Voir aussi

- [Bancs d'essai](index.fr.md)
- [Performance](../performance.fr.md)

---
[ACCUEIL](../index.fr.md) • [HOME](../index.md) | ℹ️ [BIENVENUE](../introduction.fr.md) • [WELCOME](../introduction.md) | 🧩 [BÂTISSONS](../getting-started.fr.md) • [BUILD](../getting-started.md) | [**RD-VBAL**](/RDCore/specs/rd-vbal.html) | [SDK](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.html) | 🌐 [rubberduckvba.ca](https://rubberduckvba.ca)

---
