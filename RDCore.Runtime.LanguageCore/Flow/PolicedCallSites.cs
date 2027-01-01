using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Runtime;
using RDCore.SDK.Semantics;

namespace RDCore.Runtime.LanguageCore.Flow;

/// <summary>
/// A place in a procedure that reaches outside the program by what its code binds to, with no evaluation: what an execution policy decides before the run.
/// </summary>
/// <param name="Location">Where the procedure reaches it.</param>
/// <param name="Name">What it reaches, as the program names it: the member called, or the statement.</param>
/// <param name="Categories">
/// The categories it falls in. More than one where which one depends on the run: an <c>Open</c> for <c>Binary</c> or <c>Random</c> with <c>Access Read</c>
/// reads a file that is there and writes one that is not.
/// </param>
/// <param name="Target">
/// What a policy's rules for libraries and members match: a <c>Declare</c>'s library and entry point (<see cref="ExecutionTarget.Of(VBTypeMemberSymbol)"/>);
/// none for any other place, which its category's rule decides.
/// </param>
public sealed record PolicedCallSite(SourceLocation Location, string Name, IReadOnlyList<ExecutionCategory> Categories, ExecutionTarget? Target = null);

/// <summary>
/// The places of a procedure that reach outside the program by what its code binds to: a call of a <c>Declare</c>d procedure, a call of a standard-library
/// member whose declaration states a category, <c>Clipboard</c> (RDForms' or VB6's), an <c>Open</c> statement by its mode and access, and a <c>Name</c> statement.
/// </summary>
/// <remarks>
/// A call decided by its arguments or by what it is called on is not here: <c>CreateObject</c>, <c>GetObject</c>, <c>CallByName</c>, a late-bound member, a
/// member of a library the platform implements in a provider of its own (all but <c>Clipboard</c>), and a <c>New</c> of a library's class, which is the
/// policy's only where no provider of the platform answers it. A <c>Registry</c> member is listed as <c>Registry</c>; whether the settings are kept there is the environment's to say.
/// </remarks>
public static class PolicedCallSites
{
    /// <summary>
    /// The places of the procedure that reach outside the program, each once, in the order of its instructions.
    /// </summary>
    /// <param name="instructions">The procedure's lowered body.</param>
    /// <param name="model">What the static pass found out about the procedure: what each expression binds to.</param>
    /// <param name="scopes">The scopes of the workspace, which declare what a binding names.</param>
    public static IEnumerable<PolicedCallSite> Of(InstructionList instructions, ProcedureSemanticModel model, ScopeTree scopes)
    {
        foreach (var instruction in instructions.Items)
        {
            switch (instruction.Node)
            {
                case OpenStatementNode open:
                    yield return new(open.SourceLocation, $"Open For {open.Mode ?? VBFileMode.Random}", CategoriesOfOpen(open.Mode, open.Access));
                    break;

                case KeywordStatementNode { Token: Tokens.Name } name:
                    yield return new(name.SourceLocation, "Name", [CategoryOfName]);
                    break;
            }

            if (instruction.Node is not { } statement)
            {
                continue;
            }

            // a call is in several of the statement's expressions (the call and its callee): each member once.
            var reached = new HashSet<SemanticId>();
            foreach (var node in FlowSymbols.ExpressionsOf(statement))
            {
                if (model.Expressions.TryGetValue(node.Identity, out var fact) && fact is { Error: null, Binding: { } binding } && reached.Add(binding)
                    && CategoryOf(binding, scopes) is ({ } member, var category, var target))
                {
                    yield return new(node.SourceLocation, member, [category], target);
                }
            }
        }
    }

    /// <summary>
    /// What RDForms' <c>Clipboard</c> is known by (<see cref="SymbolProperties.ExternalTarget"/>). Its members are those of any <c>RDForms.DataObject</c>, so
    /// the name is what says before the run that a program reaches the clipboard.
    /// </summary>
    public const string Clipboard = "RDForms.Globals.Clipboard/get";

    /// <summary>
    /// What Visual Basic 6.0's <c>Clipboard</c> is known by, the same clipboard: the one a VB6 project names, with an RDForms form or without.
    /// </summary>
    public const string VisualBasicClipboard = "VB.Global.Clipboard/get";

    /// <summary>
    /// The category of a <c>Name</c> statement, which renames a file: <see cref="ExecutionCategory.FileSystemWrite"/>, before the run and when it runs.
    /// </summary>
    public const ExecutionCategory CategoryOfName = ExecutionCategory.FileSystemWrite;

    /// <summary>
    /// The categories an <c>Open</c> statement falls in by its mode and access (<strong>MS-VBAL §5.4.5.1</strong>), before the run and when it runs: a file
    /// opened for <c>Input</c> is read; one opened for <c>Binary</c> or <c>Random</c> with <c>Access Read</c> is read where it is there and written where it
    /// is not, which it creates; any other is written.
    /// </summary>
    /// <param name="mode">The statement's mode; none is <c>Random</c>.</param>
    /// <param name="access">The statement's access, if it states one.</param>
    /// <returns>
    /// One category, or <see cref="ExecutionCategory.FileSystemRead"/> then <see cref="ExecutionCategory.FileSystemWrite"/> where whether the file is there
    /// decides: the first where it is, the second where it is not.
    /// </returns>
    public static IReadOnlyList<ExecutionCategory> CategoriesOfOpen(VBFileMode? mode, VBFileAccessMode? access)
        => mode switch
        {
            VBFileMode.Input => [ExecutionCategory.FileSystemRead],
            VBFileMode.Binary or VBFileMode.Random or null when access is VBFileAccessMode.Read
                => [ExecutionCategory.FileSystemRead, ExecutionCategory.FileSystemWrite],
            _ => [ExecutionCategory.FileSystemWrite],
        };

    // a Declare'd procedure is a library import, which reaches its library's entry point, but one the session answers itself
    // (SessionAddressSites.GivesArrayAddress); a standard-library member is what its declaration states (StdLibSymbolProperties.Category).
    private static (string Member, ExecutionCategory Category, ExecutionTarget? Target)? CategoryOf(SemanticId binding, ScopeTree scopes)
        => scopes.SymbolOf(binding) switch
        {
            VBTypeMemberSymbol import when import is VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol
                && !SessionAddressSites.GivesArrayAddress(import)
                => (import.Name, ExecutionCategory.LibraryImports, ExecutionTarget.Of(import)),
            { } member when StdLibSymbolReader.QualifiedNameOf(binding.Uri) is { } qualified
                && member.GetProperty(StdLibSymbolProperties.Category) is not ExecutionCategory.Workspace and var category => (qualified, category, null),
            { } member when member.GetProperty(SymbolProperties.ExternalTarget) is Clipboard or VisualBasicClipboard => (member.Name, ExecutionCategory.Clipboard, null),
            _ => null,
        };
}
