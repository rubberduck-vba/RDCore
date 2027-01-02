using RDCore.Forms.Porting;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;
using MemberDeclarationNode = RDCore.SDK.Model.AST.Declarations.MemberDeclarationNode;

namespace RDCore.Symbols;

// the procedures of the project's own that a handler gives the object that held a parameter's value: a helper that filters the KeyAscii of each TextBox, an
// event of a class that passes it on, a member of an interface. RDForms has the value itself, passed by reference, so each takes the value too:
// ByVal key As MSForms.ReturnInteger is key As Integer, and what sets it still reaches the control. One moves with the handlers that call it, or stays with them.
internal sealed partial class FormPortCode
{
    // a procedure, or an event of a class of the project, some of whose parameters RDForms gives other values.
    private abstract record Moving(FormPortCode Reader, MemberDeclarationNode Procedure, Symbol? Symbol)
    {
        public IReadOnlyList<ParameterDeclarationNode> Declared { get; } = [.. Procedure.HeaderChildren.OfType<ParameterDeclarationNode>()];

        // the names the code gives the parameters that held their value in an object, and are that value in RDForms.
        public abstract HashSet<string> Unwrapped { get; }

        // the parameters that RDForms gives another value than the legacy library: code that calls the procedure must give that value too.
        public abstract HashSet<string> Changed { get; }
    }

    // a procedure of the project's own, or an event of one of its classes, whose parameters are declared as objects that hold a value.
    private sealed record Taker(FormPortCode Reader, MemberDeclarationNode Procedure, Symbol? Symbol, 
        IReadOnlyList<(ParameterDeclarationNode Parameter, string Type)> Values) : Moving(Reader, Procedure, Symbol)
    {
        public override HashSet<string> Unwrapped { get; } = Values.Select(value => value.Parameter.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        public override HashSet<string> Changed => Unwrapped;
    }

    // each parameter that the procedure declares as an object that holds a value, with the type RDForms has for it.
    private IReadOnlyList<(ParameterDeclarationNode Parameter, string Type)> ValuesTakenBy(MemberDeclarationNode procedure)
        => [.. procedure.HeaderChildren.OfType<ParameterDeclarationNode>().Select(parameter => (parameter, Type: ValueTypeOf(parameter)))
            .Where(each => each.Type is not null).Select(each => (each.parameter, each.Type!))];

    private string? ValueTypeOf(ParameterDeclarationNode parameter)
        => parameter.Children.OfType<AsTypeExpressionNode>().FirstOrDefault() is { } type && IsPortedType(type.TypeName, type.QualifierName, type)
            && TypeOf(type.TypeName, type.QualifierName) is { Kind: TypePortKind.Parameter } port ? port.RDFormsName : null;

    // the procedures and the events of the project that take such an object and move with each other: a member of an interface with the procedures that implement
    // it, and an event of a class with its handlers. A handler of a control's event is none, and neither is what may be the handler of a control that is not
    // known, nor a member of what another project declares.
    private static List<List<Taker>> TakersOf(IReadOnlyList<FormPortCode> readers, IReadOnlySet<MemberDeclarationNode> handlers)
    {
        var groups = new Dictionary<SemanticId, List<Taker>>();
        foreach (var reader in readers)
        {
            IReadOnlyDictionary<SemanticId, DeclarationBinding>? bindings = null;
            foreach (var procedure in reader._module.Syntax.Children.OfType<MemberDeclarationNode>().Where(procedure
                => procedure.MemberKind is MemberKind.Procedure or MemberKind.Function or MemberKind.Event && !handlers.Contains(procedure)))
            {
                if (reader.ValuesTakenBy(procedure) is not { Count: > 0 } values || NameOccurrences.DeclaredBy(reader._context, reader._module, procedure) is not { } symbol)
                {
                    continue;
                }

                bindings ??= reader.BindingsOfMembers();
                var binding = bindings.GetValueOrDefault(symbol.SemanticId);
                if (binding is null ? reader.IsNamedForAnEvent(procedure) : binding is not { Bound: not null, BoundLibrary: null })
                {
                    continue;
                }

                var key = binding?.Bound ?? symbol.SemanticId;
                if (!groups.TryGetValue(key, out var group))
                {
                    groups[key] = group = [];
                }

                group.Add(new(reader, procedure, symbol, values));
            }
        }

        return [.. groups.Values];
    }

    // what each member of the class handles or implements.
    private IReadOnlyDictionary<SemanticId, DeclarationBinding> BindingsOfMembers()
        => NameOccurrences.SymbolOf(_context, new SemanticId(_module.Module)) is VBClassModuleSymbol type
            ? MemberRoles.BindingsOf(type, _context.Resolver, _module.Designer)
            : ImmutableDictionary<SemanticId, DeclarationBinding>.Empty;

    // a procedure named as a handler of an event of the library is.
    private bool IsNamedForAnEvent(MemberDeclarationNode procedure)
        => procedure.MemberKind == MemberKind.Procedure && procedure.Name.LastIndexOf('_') is > 0 and var at
            && _map.Events.Any(port => string.Equals(port.LegacyName, procedure.Name[(at + 1)..], StringComparison.OrdinalIgnoreCase));

    // whether the members of a group take the value: none uses the object itself, and each call gives a parameter of a procedure that moves too. While a form of
    // the library is left, its handlers may be the ones that call them: a group that nothing is seen to call stays, and so does one with a member in that form.
    private static bool CanTakeValues(IReadOnlyList<Taker> group, IReadOnlyList<Moving> moving, IReadOnlyList<FormPortCode> readers)
        => group.All(taker => (taker.Reader._project.IsWhole || taker.Reader._own is null) && taker.Procedure.HeaderAlternatives.IsDefaultOrEmpty
                && taker.Values.All(value => value.Parameter is { IsOptional: false, IsParamArray: false, IsArray: false })
                && taker.Reader.ValueEdits(taker, moving) is not null && IsGivenValues(taker, moving, readers))
            && (group[0].Reader._project.IsWhole || group.Any(taker => readers.Any(reader => reader.NamesOf(taker).Any())));

    // the uses of a procedure that takes the value: its parameters, declared as RDForms' handlers declare theirs, and each use of one.
    private static void TakeValues(Taker taker, IReadOnlyList<Moving> moving, HandlerMoves moves)
    {
        var edits = taker.Reader.ValueEdits(taker, moving)!;
        foreach (var (parameter, type) in taker.Values)
        {
            moves.Parameters.Add(parameter);
            edits.Add(ParameterEdit(parameter, parameter.ParameterKind == ParameterKind.ExplicitByRef ? $"{Tokens.ByRef} " : "", type));
        }

        var procedure = taker.Procedure;
        moves.Procedures[procedure] = new(procedure.SourceLocation.Uri, procedure.NameRange ?? procedure.SourceLocation.Range, procedure.Name, edits);
    }

    // a parameter's declaration, from the keyword before its name.
    private static FormCodeEdit ParameterEdit(ParameterDeclarationNode written, string passing, string type)
    {
        var range = written.SourceLocation.Range;
        var start = written.PassingRange?.Start is { } keyword && keyword.CompareTo(range.Start) < 0 ? keyword : range.Start;
        return new(written.SourceLocation.Uri, new SourceRange(start, range.End), "", "", $"{passing}{written.Name} As {type}");
    }

    // the event a RaiseEvent raises, and what it gives it; none for any other statement.
    private static (SimpleNameExpressionNode Raised, ImmutableArray<ExpressionNode> Arguments)? RaisedBy(SyntaxNode statement)
        => statement is KeywordStatementNode { Token: Tokens.RaiseEvent, Inputs: [SimpleNameExpressionNode raised, .. var given] }
            ? (raised, [.. given.OfType<ExpressionNode>()]) : null;
}
