# Benchmarks: arrays
<sup>_Ce document est disponible en [français](arrays.fr.md)_</sup>

---
Every element of an array written, then read. Each array of the first three cases has 30,000 elements (`Size`): 300 × 100 for the 2-D arrays. `BenchRecordArray` has `Size` records, written and read in two loops. `BenchRecordCopy` has two arrays of `Size` records and `BenchRecordElementArgument` has one, each handled in a single loop. `BenchObjectArray` has 1,000 objects and 100 passes.

The source is the module [`Arrays.bas`](https://github.com/rubberduck-vba/RDCore/blob/main/RDCore.CLI/Bench/Corpus/Arrays.bas) of the corpus built into `rdc`. Each badge gives RD-VBA's time as a multiple of MS-VBA's ([how the figures are measured](../performance.md#how-the-figures-are-measured)).

## Declarations

The module declares the size and a user-defined type:

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#Declarations)]

## Cases

### BenchArrayFillAndSum

Writing, then reading, every element of a `Long` array.

![Arrays.BenchArrayFillAndSum](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchArrayFillAndSum.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchArrayFillAndSum)]

### BenchVariantArray2D

A 2-D `Variant` array, every element doubled.

![Arrays.BenchVariantArray2D](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchVariantArray2D.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchVariantArray2D)]

### BenchVariantHeldArray2D

The same, with the array held in a `Variant`, as `V = Range(...).Value` gives it.

![Arrays.BenchVariantHeldArray2D](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchVariantHeldArray2D.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchVariantHeldArray2D)]

### BenchRecordArray

The fields of records in an array: `Size` records of `OrderLine`, every line filled, then totalled from its own fields.
`OrderLine` is in the [declarations](#declarations) of the module.

![Arrays.BenchRecordArray](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchRecordArray.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchRecordArray)]

### BenchRecordCopy

Records copied whole: each line of an order copied into a second array, then out of it into a record variable, which is copied back into the first array.

The allocated figure is the arrays' own storage: an array of records gets its bytes when its first element is written, where MS-VBA gets them at `ReDim`.

![Arrays.BenchRecordCopy](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchRecordCopy.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchRecordCopy)]

### BenchRecordElementArgument

A record of an array passed by reference: each line of an order given to a procedure that writes one of its fields.

![Arrays.BenchRecordElementArgument](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchRecordElementArgument.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchRecordElementArgument)]

### BenchObjectArray

The fields of objects in an array: 1,000 objects, and 100 passes that read two fields of each.
It reads `X` and `Y` of [`Point`](statements.md#point).

![Arrays.BenchObjectArray](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchObjectArray.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchObjectArray)]

### BenchArrayElementByRef

An element of an array passed by reference: each of the `Size` elements of a `Long` array given to a procedure that adds one to its parameter, in 10 passes, then the elements summed.

![Arrays.BenchArrayElementByRef](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Arrays.BenchArrayElementByRef.json)

[!code-vb[](../../RDCore.CLI/Bench/Corpus/Arrays.bas#BenchArrayElementByRef)]

## See also

- [Benchmarks](index.md)
- [Performance](../performance.md)

---
[ACCUEIL](../index.fr.md) • [HOME](../index.md) | ℹ️ [BIENVENUE](../introduction.fr.md) • [WELCOME](../introduction.md) | 🧩 [BÂTISSONS](../getting-started.fr.md) • [BUILD](../getting-started.md) | [**RD-VBAL**](/RDCore/specs/rd-vbal.html) | [SDK](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.html) | 🌐 [rubberduckvba.ca](https://rubberduckvba.ca)

---
