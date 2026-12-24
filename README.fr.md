# RDCore
<sup>_This document is available in [English](./README.md)_</sup>

![VIVAT CUCUMIS](./assets/vivat-cucumis-stonecore.png)
<h6 align='center'>V I V A T ❤️ C U C U M I S ™</h6>
<p align='center'><small><a href='https://rubberduckvba.ca'>rubberduckvba.ca</a></small></p>
<hr/>

## Aperçu

RDCore est la plateforme de langage qui prolonge [Rubberduck VBA](https://rubberduckvba.ca) : une implémentation des sémantiques statique et d'exécution de MS-VBAL, offerte à tout éditeur par le _Language Server Protocol_. Sans arguments, `rdc` est un _shell_ RD-VBA interactif qui exécute ce que vous tapez; avec un _workspace_, il charge, analyse, résout et exécute un projet VBA. La spécification [RD-VBAL](https://rubberduck-vba.github.io/RDCore/specs/rd-vbal.html) décrit comment RDCore implémente le langage.

Le serveur de langage répond aux requêtes _diagnostics_ (pull et push), _completion_, _signature help_, _hover_, _inlay hints_, _semantic tokens_, _document_ et _workspace symbols_, _folding_ et _selection ranges_, _definition_, _declaration_, _type definition_ et _implementation_, _references_ et _highlights_, _call_ et _type hierarchy_, _inline values_, _rename_, _linked editing_ et _code actions_.

[![Build and Test](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml/badge.svg)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml)
[![Coverage](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml)

| Projet | Rôle | Couverture |
|---|---|---|
| **RDCore.Runtime** | Sémantiques d'exécution RD-VBA + bibliothèque standard | [![RDCore.Runtime](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.Runtime.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.Runtime.LanguageCore** | Le coeur de langage : la liaison des noms, la sémantique statique, le jeu d'instructions et les déclarations de la bibliothèque standard | [![RDCore.Runtime.LanguageCore](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.Runtime.LanguageCore.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.Runtime.Support** | La session dans laquelle un programme s'exécute, et l'exécuteur que partagent `rdc run` et un programme compilé | [![RDCore.Runtime.Support](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.Runtime.Support.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.External** | Abstractions du monde extérieur : serveurs d'automation, bibliothèques natives | [![RDCore.External](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.External.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.External.Windows** | Le monde extérieur sous Windows : automation COM, BSTR/VARIANT et ordinaux des appels natifs | [![RDCore.External.Windows](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.External.Windows.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.ParseServer** | Serveur de parsing sans état, autour de RDCore.Parsing | [![RDCore.ParseServer](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.ParseServer.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.Parsing** | Le parser VBA : grammaire, arbres syntaxiques | [![RDCore.Parsing](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.Parsing.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.Symbols** | Symboles du workspace, bâtis des arbres syntaxiques | [![RDCore.Symbols](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.Symbols.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.CLI** | Client CLI / hôte d'environnement | [![RDCore.CLI](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-rdc.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.LanguageServer** | Coordonnateur de la plateforme | [![RDCore.LanguageServer](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.LanguageServer.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |
| **RDCore.Diagnostics** | Extension d'inspection de base | [![RDCore.Diagnostics](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/rubberduck-vba/RDCore/badges/coverage-RDCore.Diagnostics.json)](https://github.com/rubberduck-vba/RDCore/actions/workflows/build.yml) |

## Installation

RDCore est publié en [préversions](https://github.com/rubberduck-vba/RDCore/releases) **alpha**, pour évaluation. Il exige le [_runtime_ .NET 11](https://dotnet.microsoft.com/download/dotnet/11.0).

1. Téléchargez dans un dossier vide l'archive de votre système, car les noms de fichiers sont les mêmes à chaque version : `rdcore-win-x64.zip` pour Windows, ou un `.tar.gz` pour Linux et macOS. Extrayez-la dans un nouveau dossier vide. Sa version est le `platformVersion` de `rdcore.json`.
1. Dans son dossier `RDCore.CLI`, exécutez `.\rdc install` (Windows) ou `./rdc install` (Linux et macOS). La commande installe la plateforme pour votre compte d'utilisateur et ajoute `rdc` à votre PATH.

[Démarrer avec RDCore](https://rubberduck-vba.github.io/RDCore/getting-started.fr.html) couvre chaque système, et la suite.

## Compiler à partir des sources

À partir de la racine du dépôt, avec le SDK .NET 11 :

```
dotnet build RDCore.slnx
dotnet test RDCore.slnx
```

`PlatformPublish.ps1` assemble l'arborescence de la plateforme que livre une version : voir [Compiler la plateforme à partir des sources](https://rubberduck-vba.github.io/RDCore/building-on-rdcore.fr.html).

## Documentation

- [Introduction](https://rubberduck-vba.github.io/RDCore/introduction.fr.html)
- [Démarrer](https://rubberduck-vba.github.io/RDCore/getting-started.fr.html)
- [Shell](https://rubberduck-vba.github.io/RDCore/rdc.fr.html)
- [Projets VB6](https://rubberduck-vba.github.io/RDCore/vb6-projects.fr.html)
- [HexIDE](https://rubberduck-vba.github.io/RDCore/hexide.fr.html)
- [Modifier et continuer](https://rubberduck-vba.github.io/RDCore/edit-and-continue.fr.html)
- [Diagnostics](https://rubberduck-vba.github.io/RDCore/diagnostics/index.html)
- Contributeurs : [Bâtir sur RDCore](https://rubberduck-vba.github.io/RDCore/building-on-rdcore.fr.html), [RD-VBAL](https://rubberduck-vba.github.io/RDCore/specs/rd-vbal.html), [SDK](https://rubberduck-vba.github.io/RDCore.SDK/)

> [!NOTE]
> La version française des documents techniques, lorsque disponible, utilise les termes originaux _en anglais_ qui conservent la précision de leur signification, plutôt qu'une traduction approximative qui pourrait facilement être plus confondante qu'utile.

## Voir aussi

- [La documentation de RDCore](https://rubberduck-vba.github.io/RDCore/index.fr.html)
- [Bancs d'essai](https://rubberduck-vba.github.io/RDCore/performance.fr.html) : le temps que prend RD-VBA pour exécuter le corpus de `rdc bench`, comparé à MS-VBA dans Excel
- [RDCore.SDK](https://github.com/rubberduck-vba/RDCore.SDK) : le modèle du langage et l'infrastructure commune sur lesquels reposent chaque composant et chaque extension de RDCore
- [RDCore.SDK.Protocols](https://github.com/rubberduck-vba/RDCore.SDK.Protocols) : ce dont un client de la plateforme a besoin, et rien d'autre
- [RDCore.Forms](https://github.com/rubberduck-vba/RDCore.Forms) : RDForms, la bibliothèque de formulaires avec laquelle le _runtime_ affiche les formulaires
- [RDCore.UnitTesting](https://github.com/rubberduck-vba/RDCore.UnitTesting) : l'extension de tests unitaires
- [RDCore.Web](https://github.com/rubberduck-vba/RDCore.Web) : l'hébergement web de RD-VBA, au moyen d'ASP.NET Core
- [RDCore.HexIDE](https://github.com/rubberduck-vba/RDCore.HexIDE) : le module d'extension qui intègre RDCore à HexIDE
- [HexIDE](https://github.com/hexide-io/HexIDE) : l'environnement de développement pour les développeurs VB que RDCore.HexIDE étend
- [RDCore.VSCode](https://github.com/rubberduck-vba/RDCore.VSCode) : l'extension pour Visual Studio Code
- [RDCore.Demo.NavalBattle](https://github.com/rubberduck-vba/RDCore.Demo.NavalBattle) : le jeu de démonstration, écrit en RD-VBA
- [Code de conduite](CODE_OF_CONDUCT.fr.md)
- [Contribuer](CONTRIBUTING.md) : ouvert aux individus selon le [CLA](CLA.fr.md); les contributions corporatives sont prévues

> [!IMPORTANT]
> **Licence :** tout ce que contient ce dépôt est distribué sous la licence **GPLv3 ou toute version ultérieure** ([LICENSE-GPLv3.md](LICENSE-GPLv3.md)) : l'implémentation du _runtime_ RDCore demeure ainsi open source. Il est construit sur les paquets [RDCore.SDK](https://github.com/rubberduck-vba/RDCore.SDK), distribués sous la licence **MIT**. Vos projets vous appartiennent : le code VBA et RD-VBA que vous écrivez, et tout ce que RDCore en construit, sont à vous, sous la licence de votre choix (voir [NOTICE.md](NOTICE.md)).

<hr/>
<p align='center'><img alt='Logo™ 9562-7303 Québec inc.' src='./assets/vector-ducky.svg' style='width:200px; align:center;' /></p>
<h6 align='center'>V I V A T ❤️ C U C U M I S ™</h6>
<p align='center' style='font-size:8pt;'>
<small>© Copyright <strong>9562-7303 Québec inc.</strong> (2026)<br/><em>Seul, &quot;Rubberduck&quot; est utilisé pour fins de référence au projet open-source legacy <strong>utilisé publiquement ainsi depuis 2015</strong> et sans lien ni affiliation avec tout tiers détenteur d'une marque semblable dans quelque juridiction que ce soit.<br/>&quot;Rubberduck VBA&quot;, &quot;RDCore&quot; et &quot;VIVAT CUCUMIS&quot; sont des marques de commerce revendiquées par 9562-7303 Québec inc. (en attente); Toutes les marques appartiennent à leur détenteur respectif.<br/>RDCore n'est pas un produit de Microsoft et n'est pas affilié à Microsoft, ni directement, ni indirectement.</em><br/><br/><em>If used alone, &quot;Rubberduck&quot; is used as a reference to the legacy open-source project <strong>the same way it has been used publicly since 2015</strong> and without any links or affiliation with any third-party trademark holders of a similar trademark in any jurisdiction.<br/>&quot;Rubberduck VBA&quot;, &quot;RDCore&quot; and &quot;VIVAT CUCUMIS&quot; are trademarks claimed by 9562-7303 Québec inc. (pending). All trademarks belong to their respective owners.<br/>RDCore is not a Microsoft product and is not affiliated with Microsoft, directly or indirectly.</em></small>
</p>
