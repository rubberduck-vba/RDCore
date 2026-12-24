# Benchmarks
<sup>_Ce document est disponible en [français](index.fr.md)_</sup>

---
`rdc bench` times a set of VBA modules built into `rdc`: the corpus. Each case is a `Public Sub Bench*()` of one of its standard modules, and its class
modules hold what the cases call. The pages below give each case's source, as it runs. Its figure, and how the figures are measured, are on the
[Performance](../performance.md) page.

## The groups

| Group | Module | What its cases measure |
|---|---|---|
| [Calls](calls.md) | `Calls.bas` | Calls to a procedure, to the members of an object, and to the standard library |
| [Statements](statements.md) | `Statements.bas` | `Set`, member and field assignments, `Select Case`, conditions, the `Mid$` statement, `On Error Resume Next` |
| [Arrays](arrays.md) | `Arrays.bas` | Every element of a `Long` array, and of 2-D `Variant` arrays |
| [Strings](strings.md) | `Strings.bas` | Assignment, concatenation and comparison, and strings given to a procedure |
| [Numeric](numeric.md) | `Numeric.bas` | Arithmetic over typed and `Variant` operands |
| [Variables and parameters](variables-and-parameters.md) | `Slots.bas` | Parameters and locals, a module variable, a `Static` local |
| [Standard library](standard-library.md) | `StdLib.bas` | One function of the standard library a case |
| [Excel automation](excel-automation.md) | `ExcelCases.bas` | Cells of a sheet read and written, as a block and cell by cell |
| [Declare calls](declare-calls.md) | `DeclareCases.bas` | Native functions called through `Declare`, one case for each way an argument crosses |

The Excel automation and Declare cases are not part of the corpus: they are measured in the reference run only (see
[Measuring MS-VBA](#measuring-ms-vba)), the Declare cases on 64-bit Excel.

## Running the benchmarks

With `rdc` installed (see [Getting started with RDCore](../getting-started.md)), this runs every case of the corpus:

```
rdc bench
```

| Option | What it does |
|---|---|
| `--runs <n>`, `-r <n>` | Runs each case `n` times (3 by default). |
| `--filter <text>`, `-f <text>` | Runs only the cases whose `Module.Procedure` name contains the text, such as `--filter Strings.` The `indent` row (the shell indenting a program of 5,000 lines, the fastest of 10 runs) runs when its name, `Indent.Program`, contains the text. |
| `--list`, `-l` | Lists the cases without running them. |
| `--engine <engine>`, `-e <engine>` | Runs the cases with `Compiled` or `Interpreter`, instead of the configured execution engine. |
| `--no-warm-up` | Times each case from its first run. |

Before its timed runs, each case is run untimed until .NET has finished optimizing the code it calls: at least 31 times, then until the JIT compiler
has compiled nothing for 250 ms, for 5 seconds at the most. Until then a run can take several times as long as the runs after it. The report's
`warm-up` line gives how many untimed runs were made over all the cases, or `none` with `--no-warm-up`.

A run's time is the time of the call of the case's procedure, read inside the run just before the call and just after it returns, as the Excel harness times the call in MS-VBA. The run's own start and end are not in it. The reference figures of 2026-12-17 still timed the whole run.

For each case, the report gives its fastest and its median run, what its fastest run allocated, and the garbage collections of each generation made
while it ran. Before the cases, it gives how long the corpus took to parse, load and analyze, and the fixed cost of a run: what a run of an empty
`Sub` allocates, the smallest of at least five runs. Each case's `net` column is what its fastest run allocated less that fixed cost, or 0 when it
allocated no more than that.

The reference run keeps the fastest of seven runs, as `rdc bench --runs 7` does. Times on another machine differ from the reference machine's, so
compare runs made on the same machine: two builds of `rdc`, or your code before and after a change.

`rdc bench <path>` times the `Public Sub Bench*()` of a workspace's standard modules instead of the corpus (see
[The shell and the rdc commands](../rdc.md)).

## Measuring MS-VBA

The reference run measures MS-VBA and RD-VBA on the same machine, with `rdc bench-msvba`. It needs Windows, Excel, and Excel's "Trust access to the
VBA project object model" setting (File > Options > Trust Center > Trust Center Settings > Macro Settings).

```
rdc bench-msvba
```

It runs three sections in MS-VBA, in a hidden Excel, and in RD-VBA: the corpus (`corpus`), the Excel automation cases (`excel`) and the Declare cases
(`declare`). Each section runs in alternated rounds of its own: MS-VBA first in odd rounds, RD-VBA first in even rounds. RD-VBA warms each case of
the corpus up as `rdc bench` does; MS-VBA runs it twice untimed first, since it compiles a procedure once, the first time it is called. The command
keeps the fastest run of each case on each side, over all the rounds, and writes the figures to `msvba.json`. Nothing is written unless every case
has a figure on both sides.

The Declare section is skipped, with a warning, and the file keeps the figures it has for it, in two cases: Excel is 32-bit, or the platform's execution
policy does not let RD-VBA call `kernel32` in process, because the library is not trusted or a rule refuses the call. The command does not set the policy:
[Declare calls](declare-calls.md#trusted-in-process) gives the settings.

With its two figures, `msvba` and `rdvba`, the command writes for each case how far apart the rounds of each side were, `msvbaSpread` and `rdvbaSpread`:
the fastest run of the slowest round divided by that of the fastest round, to two decimals. A spread of 1 means that the rounds gave the same time, or
that there was only one. After writing the file, the command lists the cases with a spread over 1.15 on either side.

| Option | What it does |
|---|---|
| `--out <file>`, `-o <file>` | Writes the figures to that file instead of `msvba.json`. |
| `--only <sections>` | Runs only the sections named, separated by commas (`corpus`, `excel`, `declare`), and rewrites them in the existing file, which keeps its other sections as they are. The file must exist. |
| `--rounds <n>` | Runs `n` rounds of the corpus and of the Declare cases (5 by default). |
| `--excel-rounds <n>` | Runs `n` rounds of the Excel automation cases (3 by default). |
| `--runs <n>`, `-r <n>` | Runs each case of the corpus and each Declare case `n` times a round (7 by default). |
| `--excel-runs <n>` | Runs each Excel automation case `n` times a round (5 by default). |

Each section of the file has its own stamp: the commit of `rdc`, the date, the Excel, the machine, and a `method` line that says how its rounds were
run. The corpus's stamp is the file's `reference`, and its figures are `cases`; `excel` and `declare` each hold a `reference` and `cases` of their own.
The site's MS-VBA figures come from `RDCore.CLI/Bench/Reference/msvba.json`. Its corpus section has the cases of the built-in corpus, each with a figure
on both sides, and no merge publishes figures until it does: a case added, renamed or removed needs the corpus section run again (`--only corpus`) at a
commit that has the corpus's cases, which replaces the section's figures.

## See also

- [Performance](../performance.md)
- [The shell and the rdc commands](../rdc.md)

---
[ACCUEIL](../index.fr.md) • [HOME](../index.md) | ℹ️ [BIENVENUE](../introduction.fr.md) • [WELCOME](../introduction.md) | 🧩 [BÂTISSONS](../getting-started.fr.md) • [BUILD](../getting-started.md) | [**RD-VBAL**](/RDCore/specs/rd-vbal.html) | [SDK](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.html) | 🌐 [rubberduckvba.ca](https://rubberduckvba.ca)

---
