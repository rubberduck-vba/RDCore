# RDCore
<sup>_Ce document est disponible en [français](./README.fr.md)_</sup>

![VIVAT CUCUMIS](./assets/vivat-cucumis-stonecore.png)
<h6 align='center'>V I V A T ❤️ C U C U M I S ™</h6>
<p align='center'><small><a href='https://rubberduckvba.ca'>rubberduckvba.ca</a></small></p>
<hr/>

## Overview

RDCore is the language platform that carries [Rubberduck VBA](https://rubberduckvba.ca) forward: an implementation of the MS-VBAL static and runtime semantics, served to any editor over the Language Server Protocol. `rdc` with no arguments is an interactive RD-VBA shell that runs what you type; with a workspace, it loads, parses, resolves and runs a VBA project. The [RD-VBAL](https://rubberduck-vba.github.io/RDCore/specs/rd-vbal.html) specification describes how RDCore implements the language.

The language server answers diagnostics (pull and push), completion, signature help, hover, inlay hints, semantic tokens, document and workspace symbols, folding and selection ranges, go to definition, declaration, type definition and implementation, references and highlights, call and type hierarchy, inline values, rename, linked editing and code actions.

[![Build and Test](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml/badge.svg)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml)
[![Coverage](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml)

| Project | Role | Coverage |
|---|---|---|
| **RDCore.Runtime** | RD-VBA runtime semantics + standard library | [![RDCore.Runtime](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.Runtime.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.Runtime.LanguageCore** | The language core: name binding, static semantics, the instruction set, and the standard library's declarations | [![RDCore.Runtime.LanguageCore](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.Runtime.LanguageCore.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.Runtime.Support** | The session a program runs in, and the runner `rdc run` and a built program share | [![RDCore.Runtime.Support](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.Runtime.Support.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.External** | Outside world abstractions: automation servers, native libraries | [![RDCore.External](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.External.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.External.Windows** | Outside world on Windows: COM automation, BSTR/VARIANT and ordinals for native calls | [![RDCore.External.Windows](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.External.Windows.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.ParseServer** | Stateless parsing server, around RDCore.Parsing | [![RDCore.ParseServer](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.ParseServer.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.Parsing** | The VBA parser: grammar, syntax trees | [![RDCore.Parsing](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.Parsing.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.Symbols** | Workspace symbols built from syntax trees | [![RDCore.Symbols](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.Symbols.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.CLI** | CLI client / environment host | [![RDCore.CLI](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-rdc.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.LanguageServer** | Platform coordinator | [![RDCore.LanguageServer](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.LanguageServer.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.Diagnostics** | Core diagnostics extension | [![RDCore.Diagnostics](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.Diagnostics.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |

## Installation

RDCore is published as **alpha** [prereleases](https://github.com/rubberduck-vba/RDCore/releases), for evaluation. It needs the [.NET 11 runtime](https://dotnet.microsoft.com/download/dotnet/11.0).

1. Download the archive for your system into an empty folder, as every release uses the same file names: `rdcore-win-x64.zip` for Windows, or a `.tar.gz` for Linux and macOS. Extract it into a new, empty folder. Its version is the `platformVersion` in `rdcore.json`.
1. In its `RDCore.CLI` folder, run `.\rdc install` (Windows) or `./rdc install` (Linux and macOS). It installs the platform for your user account and puts `rdc` on your PATH.

[Getting started](https://rubberduck-vba.github.io/RDCore/getting-started.html) covers each system, and what to do next.

## Building from source

From the repository root, with the .NET 11 SDK:

```
dotnet build RDCore.slnx
dotnet test RDCore.slnx
```

`PlatformPublish.ps1` assembles the platform tree that a release ships: see [Building the platform from source](https://rubberduck-vba.github.io/RDCore/building-on-rdcore.html#building-the-platform-from-source).

## Documentation

- [Introduction](https://rubberduck-vba.github.io/RDCore/introduction.html)
- [Getting started](https://rubberduck-vba.github.io/RDCore/getting-started.html)
- [Shell](https://rubberduck-vba.github.io/RDCore/rdc.html)
- [VB6 projects](https://rubberduck-vba.github.io/RDCore/vb6-projects.html)
- [HexIDE](https://rubberduck-vba.github.io/RDCore/hexide.html)
- [Edit & Continue](https://rubberduck-vba.github.io/RDCore/edit-and-continue.html)
- [Diagnostics](https://rubberduck-vba.github.io/RDCore/diagnostics/index.html)
- Contributors: [Building on RDCore](https://rubberduck-vba.github.io/RDCore/building-on-rdcore.html), [RD-VBAL](https://rubberduck-vba.github.io/RDCore/specs/rd-vbal.html), [SDK](https://rubberduck-vba.github.io/RDCore.SDK/)

## See also

- [The RDCore documentation](https://rubberduck-vba.github.io/RDCore/)
- [Benchmarks](https://rubberduck-vba.github.io/RDCore/performance.html): the time RD-VBA takes to run the `rdc bench` corpus, against MS-VBA in Excel
- [RDCore.SDK](https://github.com/rubberduck-vba/RDCore.SDK): the language model and platform plumbing that every RDCore component and extension builds on
- [RDCore.SDK.Protocols](https://github.com/rubberduck-vba/RDCore.SDK.Protocols): what a client of the platform needs, and nothing else
- [RDCore.Forms](https://github.com/rubberduck-vba/RDCore.Forms): RDForms, the form toolkit the runtime shows forms with
- [RDCore.UnitTesting](https://github.com/rubberduck-vba/RDCore.UnitTesting): the unit-testing extension
- [RDCore.Web](https://github.com/rubberduck-vba/RDCore.Web): RD-VBA web hosting, through ASP.NET Core
- [RDCore.HexIDE](https://github.com/rubberduck-vba/RDCore.HexIDE): the add-in that brings RDCore into HexIDE
- [HexIDE](https://github.com/hexide-io/HexIDE): the IDE for VB developers that RDCore.HexIDE extends
- [RDCore.VSCode](https://github.com/rubberduck-vba/RDCore.VSCode): the Visual Studio Code extension
- [RDCore.Demo.NavalBattle](https://github.com/rubberduck-vba/RDCore.Demo.NavalBattle): the demo game, written in RD-VBA
- [Code of Conduct](CODE_OF_CONDUCT.md)
- [Contributing](CONTRIBUTING.md): open to individuals under the [CLA](CLA.md); corporate contributions are planned

> [!IMPORTANT]
> **License:** everything in this repository is licensed under the **GPLv3 or later** ([LICENSE-GPLv3.md](LICENSE-GPLv3.md)), so the RDCore runtime implementation remains open source. It builds on the [RDCore.SDK](https://github.com/rubberduck-vba/RDCore.SDK) packages, licensed under the **MIT** license. Your projects are yours: the VBA and RD-VBA code you write, and whatever RDCore builds from it, belong to you, to license as you please (see [NOTICE.md](NOTICE.md)).

<hr/>
<p align='center'><img alt='Logo™ 9562-7303 Québec inc.' src='./assets/vector-ducky.svg' style='width:200px; align:center;' /></p>
<h6 align='center'>V I V A T ❤️ C U C U M I S ™</h6>
<p align='center' style='font-size:8pt;'>
<small>© Copyright <strong>9562-7303 Québec inc.</strong> (2026)<br/><em>Seul, &quot;Rubberduck&quot; est utilisé pour fins de référence au projet open-source legacy <strong>utilisé publiquement ainsi depuis 2015</strong> et sans lien ni affiliation avec tout tiers détenteur d'une marque semblable dans quelque juridiction que ce soit.<br/>&quot;Rubberduck VBA&quot;, &quot;RDCore&quot; et &quot;VIVAT CUCUMIS&quot; sont des marques de commerce revendiquées par 9562-7303 Québec inc. (en attente); Toutes les marques appartiennent à leur détenteur respectif.<br/>RDCore n'est pas un produit de Microsoft et n'est pas affilié à Microsoft, ni directement, ni indirectement.</em><br/><br/><em>If used alone, &quot;Rubberduck&quot; is used as a reference to the legacy open-source project <strong>the same way it has been used publicly since 2015</strong> and without any links or affiliation with any third-party trademark holders of a similar trademark in any jurisdiction.<br/>&quot;Rubberduck VBA&quot;, &quot;RDCore&quot; and &quot;VIVAT CUCUMIS&quot; are trademarks claimed by 9562-7303 Québec inc. (pending). All trademarks belong to their respective owners.<br/>RDCore is not a Microsoft product and is not affiliated with Microsoft, directly or indirectly.</em></small>
</p>
