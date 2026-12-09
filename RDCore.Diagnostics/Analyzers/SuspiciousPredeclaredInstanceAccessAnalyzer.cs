using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Flags;
using RDCore.SDK.Server.ProtocolExtensions;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC00410</c>: the code of a class module names the default instance of the class (<strong>MS-VBAL §5.2.4.1.2</strong>): <c>Factory.Init</c> in the
/// class <c>Factory</c>. The object that runs the code is <c>Me</c>, which is the default instance only when the code was called on it.
/// </summary>
/// <remarks>
/// The host binds the name to the default instance variable, which the global scope declares (<see cref="StaticSymbol.GlobalUri"/>); the class itself, named as
/// a type (<c>New Factory</c>, <c>As Factory</c>), is bound to the class module. Naming the default instance beside <c>Me</c> in the expressions of one
/// statement, or giving it to <c>TypeName</c>, is done on purpose and is not a finding.
/// </remarks>
internal sealed class SuspiciousPredeclaredInstanceAccessAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.SuspiciousPredeclaredInstanceAccess.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        if (context is not { Semantics: { Class: { } flags } semantics } || !flags.HasFlag(ClassModuleSemanticFlags.DefaultInstance))
        {
            return [];
        }

        var name = SymbolUri.ModuleNameOf(semantics.Module);
        var facts = semantics.Procedures.SelectMany(procedure => procedure.Expressions).ToList();
        var named = facts.Where(fact => IsTheDefaultInstance(fact.Binding, name)).ToList();
        var intended = context.ParseResult.SyntaxTree is { } tree && named.Count > 0 ? IntendedUses(tree, facts, named) : [];
        return named
            .Where(fact => !intended.Contains(fact.Node))
            .OrderBy(fact => fact.Location.Range.Start)
            .Select(fact => new AnalyzerFinding(
                RDCoreDiagnosticId.SuspiciousPredeclaredInstanceAccess.ToCode(),
                fact.Location.Range,
                DiagnosticSeverity.Warning,
                AnalyzerMessages.Format(RDCoreDiagnosticsResources.SuspiciousPredeclaredInstanceAccess_Message, name)));
    }

    private const string TypeName = "Information.TypeName";

    // The uses that mean the default instance: it is named beside Me (compared to it, wired to it, passed with it) in the expressions of its statement,
    // or it is given to the library's TypeName. The statement is the nearest one that holds the name, and its expressions are its own children, not
    // those of the statements it guards: the condition of an If, not its body.
    private static HashSet<SyntaxNodeId> IntendedUses(ModuleNode tree, List<ExpressionFactDto> facts, List<ExpressionFactDto> named)
    {
        var parents = tree.WrittenParents();
        var nodes = tree.Descendants().ToDictionary(node => node.Identity);
        var typeNames = facts.Where(IsTheLibrarysTypeName).Select(fact => fact.Node).ToHashSet();
        var intended = new HashSet<SyntaxNodeId>();
        foreach (var fact in named)
        {
            if (!nodes.TryGetValue(fact.Node, out var each))
            {
                continue;
            }

            var isGivenToTypeName = false;
            while (parents.TryGetValue(each, out var holder))
            {
                if (holder is ExpressionNode)
                {
                    isGivenToTypeName |= typeNames.Contains(holder.Identity);
                    each = holder;
                    continue;
                }

                if (isGivenToTypeName || holder.Children.OfType<ExpressionNode>().Any(IsOrHoldsMe))
                {
                    intended.Add(fact.Node);
                }

                break;
            }
        }

        return intended;
    }

    private static bool IsOrHoldsMe(ExpressionNode expression)
        => expression is InstanceExpressionNode || expression.Descendants().Any(node => node is InstanceExpressionNode);

    private static bool IsTheLibrarysTypeName(ExpressionFactDto fact)
        => fact is { Binding: { } binding } && fact.Flags.HasFlag(ValueExpressionSemanticFlags.BoundToLibrary | ValueExpressionSemanticFlags.ProcedureCall)
            && string.Equals(StdLibSymbolReader.QualifiedNameOf(binding), TypeName, StringComparison.OrdinalIgnoreCase);

    private static bool IsTheDefaultInstance(Uri? binding, string className)
        => binding is not null
            && Uri.Compare(binding, StaticSymbol.GlobalUri, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0
            && string.Equals(SymbolUri.NameOf(binding), className, StringComparison.OrdinalIgnoreCase);
}
