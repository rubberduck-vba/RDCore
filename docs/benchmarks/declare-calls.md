# Benchmarks: Declare calls
<sup>_Ce document est disponible en [français](declare-calls.fr.md)_</sup>

---
VBA code that calls native functions of `kernel32` through `Declare` statements, one case for each way an argument crosses to native code: no
argument, a scalar by reference, a `String` by value, and two `Byte` arrays passed `As Any`. Each case times a loop of calls as a whole.

The source is the module [`DeclareCases.bas`](https://github.com/rubberduck-vba/RDCore/blob/main/RDCore.CLI/Bench/Declare/DeclareCases.bas), embedded
in `rdc`. These cases are measured in the reference run only, on 64-bit Excel (see [Measuring MS-VBA](index.md#measuring-ms-vba)), and their badges
give the date of that run instead of a live figure. Each badge gives RD-VBA's time as a multiple of MS-VBA's
([how the figures are measured](../performance.md#how-the-figures-are-measured)).

## How the cases run

RD-VBA runs the cases from the program `Program.bas`, which gives the number of runs from the command line:

[!code-vb[](../../RDCore.CLI/Bench/Declare/Program.bas#Main)]

MS-VBA runs `RunDeclareCases` from a workbook in Excel. Each case sets up its arguments, makes one untimed call and checks its result, then times its
loop of calls. A check that fails raises error 5, and the reference run then writes no figure. The declarations and the cases are under
`#If Win64 Then`: on 32-bit Excel the module has no case, and `rdc bench-msvba` leaves the section as it is.

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#RunDeclareCases)]

## Declarations

The module declares the functions it calls, and the counter its times are read from, in microseconds:

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#Declarations)]

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#Since)]

## Cases

RD-VBA makes each native call in a separate process, the [external host](../specs/rd-vbal.2.3.4.external-host.md), and passes the call and its result to it
over a named pipe. MS-VBA calls the DLL in its own process. Every call in RD-VBA makes a round trip between the two processes, about 0.2 ms. In the
cases with scalar arguments and in ByteArray16, that round trip is most of the call, and the ratio measures the crossing more than the native function.
In ByteArray4096, most of the time goes to copying each of its elements to the external host and back.

| Case | Call | Calls a run | RD-VBA ÷ MS-VBA |
|---|---|---|---|
| `Declare.NoArguments` | `GetTickCount64()` | 1,000 | ![Declare.NoArguments](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Declare.NoArguments.json) |
| `Declare.ByRefScalar` | `QueryPerformanceCounter C`, a `Currency` by reference | 1,000 | ![Declare.ByRefScalar](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Declare.ByRefScalar.json) |
| `Declare.StringArgument` | `lstrlenA(S)`, a `String` of 64 characters by value | 1,000 | ![Declare.StringArgument](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Declare.StringArgument.json) |
| `Declare.ByteArray16` | `RtlMoveMemory A(0), B(0), 16`, two arrays of 16 bytes | 1,000 | ![Declare.ByteArray16](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Declare.ByteArray16.json) |
| `Declare.ByteArray4096` | `RtlMoveMemory A(0), B(0), 4096`, two arrays of 4,096 bytes | 100 | ![Declare.ByteArray4096](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/bench-Declare.ByteArray4096.json) |

### NoArguments

No argument and a scalar result: what any call costs.

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#NoArguments)]

### ByRefScalar

A `Currency` passed by reference, which the function writes.

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#ByRefScalar)]

### StringArgument

A `String` passed by value to an ANSI function, as VBA code passes one. Both engines convert the text to ANSI for the call and write it back after
it, and both steps are in the figure.

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#StringArgument)]

### ByteArray16 and ByteArray4096

Two `Byte` arrays passed `As Any` by their first element: the function reads one (`Source`) and writes the other (`Destination`). RD-VBA passes each
array whole, whatever the length argument says, so each case has arrays of exactly its size.

[!code-vb[](../../RDCore.CLI/Bench/Declare/DeclareCases.bas#ByteArray)]

## See also

- [Benchmarks](index.md)
- [Performance](../performance.md#declare-calls)

---
[ACCUEIL](../index.fr.md) • [HOME](../index.md) | ℹ️ [BIENVENUE](../introduction.fr.md) • [WELCOME](../introduction.md) | 🧩 [BÂTISSONS](../getting-started.fr.md) • [BUILD](../getting-started.md) | [**RD-VBAL**](/RDCore/specs/rd-vbal.html) | [SDK](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.html) | 🌐 [rubberduckvba.ca](https://rubberduckvba.ca)

---
