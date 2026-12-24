# RDCore.Runtime.Hosting

[![NuGet](https://img.shields.io/nuget/vpre/RDCore.Runtime.Hosting)](https://www.nuget.org/packages/RDCore.Runtime.Hosting)

<sup>_This document is available in [English](README.md)_</sup>

Ce avec quoi un hôte exécute un programme RD-VBA : la composition que `rdc compose` a écrite, chargée sans analyseur, et les machines qui l'exécutent. Il implémente le contrat d'hébergement de l'environnement d'exécution de [RDCore.SDK](https://www.nuget.org/packages/RDCore.SDK) (`RDCore.SDK.Runtime.Hosting`).

**Ceci est une préalpha.** L'API et le format de la composition peuvent changer, et une plateforme ne lit que les compositions de son propre format.

## Composer un programme

`rdc compose` analyse un espace de travail, lie et définit ses symboles, et écrit ce qu'il a défini dans un fichier de composition : `bin/<configuration>/<projet>.rdcomposition`, ou le fichier que nomme `--output`. Les descriptions des bibliothèques que le projet référence vont dans le dossier `Symbols` à côté. Un module qui ne s'analyse pas ou ne se charge pas est signalé, et rien n'est écrit.

```powershell
rdc compose C:\Projects\NavalBattle --configuration Release
```

Déployez le fichier de composition et son dossier `Symbols` avec l'hôte. Les fichiers source ne sont pas nécessaires.

## L'exécuter

```csharp
await using var program = await ComposedProgramFile.LoadAsync(@"bin\Release\NavalBattle.rdcomposition");
await using var machine = await program.CreateMachineAsync(cancellationToken);
var result = await machine.InvokeAsync(new ProgramInvocation("Program", "Total", arguments), cancellationToken);
```

| Membre | Ce qu'il fait |
|---|---|
| `ComposedProgramFile.LoadAsync` | Lit la composition. Lève `InvalidDataException` pour un fichier qui n'en est pas une, ou pour une composition d'un autre format. |
| `IComposedProgram.Documents` | Les fichiers du programme, chacun avec l'analyse de ses lignes actives, tels qu'ils étaient quand le programme a été composé. Ce qu'écrit une branche `#If` inactive, comme une procédure ou une annotation, n'est que dans le `First` de l'analyse, celle du texte tel qu'il est écrit. |
| `IComposedProgram.CreateMachineAsync` | Crée une machine : une session d'exécution qui lui est propre, composée à partir de la composition. Les machines peuvent être créées en parallèle, et s'exécuter en même temps, chacune sur son propre fil d'exécution. |
| `IProgramMachine.InvokeAsync` | Exécute une procédure par son nom, avec ses arguments et son résultat en JSON. Une procédure d'une classe dont `VB_PredeclaredId` est `True` s'exécute sur l'instance par défaut de la classe, qui garde son état d'une invocation à l'autre jusqu'à ce que le programme lui affecte `Nothing` ou que la machine soit réinitialisée. Une procédure de tout autre module de classe s'exécute sur un nouvel objet de la classe : son `Class_Initialize` s'exécute avant la procédure, et son `Class_Terminate` après le retour de la procédure. Une erreur non gérée ou une instruction `End` termine l'exécution, et la fin de l'exécution libère l'objet. Une machine exécute une invocation à la fois. Une invocation annulée se termine par `Interrupted`, et une instruction `End` par `Halted`. |
| `IProgramMachine.ResetAsync` | Remet la session de la machine dans l'état où le programme a été composé. |
| `IProgramMachine.DisposeAsync` | Libère la session de la machine, une fois terminée l'invocation en cours, s'il y en a une. Elle peut être appelée plus d'une fois. |

Disposer le programme ne dispose aucune de ses machines.

## Bibliothèques d'extensions

Un projet peut référencer une bibliothèque que fournit une extension de la plateforme. `rdc compose` écrit sa description dans `Symbols` avec les autres, et la composition la nomme, mais son code n'est pas dans la composition : l'hôte le donne. `ComposedProgramOptions.ExtensionLibraries` liste chaque bibliothèque avec la fabrique qui crée son fournisseur dans la session de chaque machine (`LoadedExtensionLibrary`, de RDCore.SDK). `LoadAsync` lève `InvalidOperationException`, en nommant la bibliothèque, pour une composition qui nomme une bibliothèque que l'hôte ne donne pas.

Un appel d'une invocation (`ProgramCall`) peut nommer un module standard d'une telle bibliothèque comme `Library.Module`, et un crochet (`ProgramHookCall`) une interface de la bibliothèque comme `Library.Interface` : une classe du programme qui l'implémente s'exécute comme crochet. Un objet d'une classe de la bibliothèque devient, dans un résultat, un objet JSON des `Public Property Get` que décrit sa bibliothèque, et `Nothing` devient `null`. Seule la bibliothèque crée ses objets : un argument JSON n'en devient jamais un.

## Le monde extérieur

Une machine crée ses formulaires, les objets des serveurs d'automatisation et ses appels natifs dans un hôte externe, un processus démarré la première fois qu'une machine en a besoin. `ComposedProgramOptions.ExternalHost` nomme son exécutable : `rdc`, exécuté en mode externe comme `rdc run` exécute un programme, ou l'hôte lui-même. C'est le `rdc` à côté des assemblys de l'hôte lorsqu'il n'est pas donné.

Un hôte qui ne déploie aucun `rdc` est son propre hôte externe, comme l'est un programme compilé. Son `Main` s'exécute comme hôte externe quand il a été démarré comme tel, et nomme son propre exécutable :

```csharp
public static int Main(string[] args)
{
    if (ProgramExternalHost.IsThisProcess)
    {
        return ProgramExternalHost.Run(args);
    }

    var options = new ComposedProgramOptions { ExternalHost = ProgramExternalHost.Executable };
    // load the program with the options, and run the host
}
```

`ProgramExternalHost.Executable` est `null` pour un hôte exécuté avec `dotnet`, dont l'exécutable ne peut pas s'exécuter comme hôte externe : ses machines démarrent alors le `rdc` à côté des assemblys de l'hôte. Les formulaires sont créés dans RDForms sur tous les systèmes d'exploitation. Les serveurs d'automatisation et les appels natifs ne fonctionnent que sous Windows.

## Licence

GPL-3.0-or-later. Le paquet ne contient aucun analyseur : un hôte qui le référence exécute un programme à partir de sa composition seule.
