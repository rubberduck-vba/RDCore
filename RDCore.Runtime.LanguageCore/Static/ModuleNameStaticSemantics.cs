using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Runtime.StdLib;
using System.Collections.Immutable;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §4.2: a module's name SHOULD NOT be a reserved-identifier (§3.3.5.2), which is a diagnostic and no refusal: such a module loads and runs, and
// the analyzers warn of it (RDC11054; RDC11034 for a reserved-type-identifier that is no reserved-name, such as Long).
public static class ModuleNameStaticSemantics
{
    // MS-VBAL §4.2: a module's name might not be the project name of a project that its project references. A library is referenced as a project is
    // (§4.1), and the standard library is the project VBA: each is a project symbol of the global scope, tagged with its name. MS-VBA refuses to rename a
    // module to such a name ("Name conflicts with existing module, project, or object library"). A module named as its own project keeps the name, which
    // its project symbol is not tagged with (WorkspaceSymbolResolver). The module of a referenced project, whose own references the session does not
    // have, is checked against the standard library alone, which every project references.
    public static ImmutableArray<VBCompileErrorInfo> CheckReferences(ModuleNode module, Symbol symbol, LexicalScope global)
    {
        var ownLibrary = symbol.GetProperty(SymbolProperties.Library);
        bool Conflicts(Symbol declared) => declared is VBProjectSymbol && declared.GetProperty(SymbolProperties.Library) is { } library
            && (ownLibrary is null || library == StandardLibrary.LibraryName);
        if (!global.DeclaredAs(symbol.Name).Any(Conflicts))
        {
            return [];
        }

        return [VBCompileErrorInfo.For(VBCompileErrorId.NameConflictsWithModuleProjectOrLibrary, LocationOf(module),
            string.Format(Exceptions.VBCompileError_NameConflictsWithModuleProjectOrLibrary_Verbose, symbol.Name))];
    }

    // MS-VBAL §4.2: every module of a project has a name no other module of it has, case aside. Of the modules that share one, none is the module of that
    // name, and none loads: the program is invalid, and loading one would pick it by the order the project lists them in. MS-VBA refuses to rename a
    // module to a name another has ("Name conflicts with existing module, project, or object library"), and names one it imports so another way (Dup1).
    public static IReadOnlySet<string> NamesTakenTwice(IEnumerable<string> names)
        => names.GroupBy(name => name, StringComparer.OrdinalIgnoreCase).Where(group => group.Skip(1).Any())
            .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // the error of a module whose name another module of its project has (NamesTakenTwice).
    public static VBCompileErrorInfo NameTaken(ModuleNode module, string name) => NameTaken(LocationOf(module), name);

    // the same error, where the module's name is written: a block's module is named in its header, and a VB_Name inside it names nothing.
    public static VBCompileErrorInfo NameTaken(SourceLocation location, string name)
        => VBCompileErrorInfo.For(VBCompileErrorId.NameConflictsWithModuleProjectOrLibrary, location,
            string.Format(Exceptions.VBCompileError_ModuleNameTaken_Verbose, name));

    // the name is reported where the module says it, and at the start of the module when its file says it.
    private static SourceLocation LocationOf(ModuleNode module)
        => module.GetDeclaredNameDirective()?.Location ?? new SourceLocation(module.SourceLocation.Uri, new SourceRange(0, 0, 0, 0));
}
