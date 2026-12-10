using RDCore.LanguageServer.Symbols;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Workspace;

namespace RDCore.LanguageServer.Debugging;

// the name of a module a client defines in the session beside the project: the REPL's module, or a lone file a debugger runs.
internal static class SessionModuleNames
{
    // why a session module may not have the name, or null. The project, the projects and libraries it references and its procedural modules are matched in one
    // tier (MS-VBAL §5.6.10): a module of the client's own named VBA, or after the project, would make that name match twice, and VBA.Len, or any name
    // qualified by it, invalid.
    public static string? Refusal(this IReferencedLibraryService libraries, string moduleName)
        => IsTaken(libraries, moduleName) ? string.Format(DebuggerMessages.SessionModuleNameIsTaken, moduleName) : null;

    // the name of the project, and of every library it has (the standard library, the ones it references, and the ones they depend on).
    private static bool IsTaken(IReferencedLibraryService libraries, string moduleName)
        => string.Equals(moduleName, libraries.ProjectName ?? RDCoreProject.DefaultName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(moduleName, StandardLibrary.LibraryName, StringComparison.OrdinalIgnoreCase)
            || libraries.Libraries.Priorities.ContainsKey(moduleName);
}
