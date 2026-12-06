using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Directives;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Refactoring;
using System.Collections.Immutable;

namespace RDCore.LanguageServer.Services.Refactoring.GenerateFromUse;

/// <summary>
/// What is generated from its use.
/// </summary>
internal enum GenerateFromUseShape
{
    /// <summary>
    /// A local variable, declared with a <c>Dim</c> before the first statement of its procedure.
    /// </summary>
    Variable,

    /// <summary>
    /// A <c>Sub</c> or a <c>Function</c>, in the calling module.
    /// </summary>
    Procedure,

    /// <summary>
    /// A <c>Sub</c>, a <c>Function</c> or a pair of property accessors, in the standard module it is accessed on, or in the module of the class of the
    /// object it is accessed on.
    /// </summary>
    Member,
}

/// <summary>
/// Why what the code uses is not generated.
/// </summary>
internal enum GenerateFromUseRefusalKind
{
    /// <summary>
    /// The object the member is accessed on may be of more than one class of the project.
    /// </summary>
    SeveralClasses,

    /// <summary>
    /// A type hint or a <c>ByRef</c> argument says <c>Integer</c>, which <c>RDC00201</c> reports.
    /// </summary>
    Integer,

    /// <summary>
    /// The module's last procedure, or the end of its declarations, is in a branch of an <c>#If</c> block.
    /// </summary>
    Conditional,

    /// <summary>
    /// A class implements the module's name: its members are the implementing class's to say.
    /// </summary>
    Implemented,

    /// <summary>
    /// A member of the module is used in a way none of its shapes is written from: assigned with an index, or a Type, or called with a missing argument.
    /// </summary>
    MemberNotWritten,

    /// <summary>
    /// A use writes the default member a bang access calls (<c>Item</c>) out, and does not pass it one <c>String</c>, which a bang access does.
    /// </summary>
    DefaultMember,

    /// <summary>
    /// A project that references the module's makes an object of it with <c>New</c>, which a class not creatable (<c>VB_Creatable = False</c>) does not let
    /// it do (MS-VBAL §5.2.4.1.1).
    /// </summary>
    NotCreatable,

    /// <summary>
    /// The module's name is longer than a module's name is (MS-VBAL §4.2).
    /// </summary>
    NameTooLong,

    /// <summary>
    /// The module's file exists.
    /// </summary>
    FileExists,

    /// <summary>
    /// The client does not say it creates files and tells the server it did.
    /// </summary>
    NoFileCreation,

    /// <summary>
    /// The member's module is not one of the project: a library's, or another project's, which the action does not write.
    /// </summary>
    ReferencedModule,
}

/// <summary>
/// Why what the code uses is not generated.
/// </summary>
/// <param name="Kind">Why.</param>
/// <param name="Classes">
/// The classes, for <see cref="GenerateFromUseRefusalKind.SeveralClasses"/>; the modules, for <see cref="GenerateFromUseRefusalKind.ReferencedModule"/>; empty
/// otherwise.
/// </param>
/// <param name="Member">The member of a module that is refused for it; <see langword="null"/> otherwise.</param>
/// <param name="Keyword">The keyword of that member, as it would be written; <see langword="null"/> otherwise.</param>
/// <param name="Where">The use that refuses it, in the document it is written in; <see langword="null"/> when no use does.</param>
internal sealed record class GenerateFromUseRefusal(
    GenerateFromUseRefusalKind Kind, ImmutableArray<string> Classes = default, string? Member = null, string? Keyword = null,
    (Uri Document, SourcePosition At)? Where = null);

/// <summary>
/// The edits of one module.
/// </summary>
/// <param name="Module">The module.</param>
/// <param name="Edits">The edits, in the text of the module.</param>
internal sealed record class GenerateFromUseEdit(RenameModule Module, IReadOnlyList<RefactorTextEdit> Edits);

/// <summary>
/// What is generated from a use: its shape, its name, the edits that write it, or why it is refused.
/// </summary>
/// <param name="Shape">What is generated.</param>
/// <param name="Name">The name, as the code writes it.</param>
/// <param name="Written">
/// The type of a <see cref="GenerateFromUseShape.Variable"/>; the keyword of a procedure or a member: <c>Sub</c>, <c>Function</c> or <c>Property</c>.
/// </param>
/// <param name="ClassName">
/// The module of a <see cref="GenerateFromUseShape.Member"/>, a class or a standard module; <see langword="null"/> otherwise, and when it is not one module of
/// the project.
/// </param>
/// <param name="Edits">The edits of each module; empty when it is refused.</param>
/// <param name="Refusal">Why it is refused; <see langword="null"/> when it is not.</param>
internal sealed record class GenerateFromUsePlan(
    GenerateFromUseShape Shape, string Name, string Written, string? ClassName, IReadOnlyList<GenerateFromUseEdit> Edits, GenerateFromUseRefusal? Refusal);

/// <summary>
/// Generate From Use (<see cref="RefactoringKinds.GenerateFromUse"/>, RD-VBAL §2.4.4): what a compile error says the code uses and nothing declares, written
/// from the way the code uses it (<see cref="DeferredSymbolFact"/>, <see cref="DeferredMemberFact"/>).
/// </summary>
/// <remarks>
/// <para>
/// A variable that is not defined (<c>Option Explicit</c>) is declared with a <c>Dim</c> before the first statement of its procedure, of the type of its
/// type hint, or else of the <c>Def</c><em>Type</em> directive that covers its name, or else the type its uses give it, or else <c>Variant</c>. Neither it
/// nor a <c>Sub</c> or <c>Function</c> is written under the name of a module of the project or of a type its module sees (<strong>MS-VBAL §5.6.10</strong>):
/// it would shadow the module or the type. A document module is such a module: RD-VBA hosts no document, so its name is reported not defined.
/// </para>
/// <para>
/// A <c>Sub</c> or <c>Function</c> that is not defined is written after the calling procedure, <c>Private</c> unless a standard module calls it and another
/// module calls it too. A member a module of the project does not have, a class or a standard module the code names, is written <c>Public</c> in that
/// module, after its last procedure: a pair of property accessors when it is assigned to, otherwise a procedure. A procedure whose value no use discards
/// is a <c>Function</c>: of the type its uses give it, or else <c>Object</c> when it is <c>Set</c> or accessed a member of, or else <c>Boolean</c> when it
/// is a condition, or else <c>Variant</c>.
/// </para>
/// <para>
/// Its parameters are the arguments of its first call: each named as the variable passed, or as the named argument, or else by its position
/// (<c>secondValue</c>), and of the argument's type. One is <c>ByRef</c> when the argument is a variable the caller reads after the call, or an array or a
/// record, and <c>ByVal</c> otherwise. Its body raises error 5, with a comment that says it is to be written.
/// </para>
/// <para>
/// A code action raises no diagnostic the code does not have: an <c>Integer</c> that <c>RDC00201</c> would report is written <c>Long</c>, unless a type
/// hint or a <c>ByRef</c> argument says <c>Integer</c>, when the action is refused. The parameters of a stub are the exceptions: <c>RDC01013</c> reports
/// each one and <c>RDC01023</c> each <c>ByRef</c> one until the body is written, since both findings are true of a body that does not use them yet.
/// </para>
/// </remarks>
internal static partial class GenerateFromUsePlanner
{
    private static readonly string[] Ordinals =
        ["first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth", "eleventh", "twelfth"];

    /// <summary>
    /// The plan of the use at a range: the range of the compile error that says the name is not defined, or the member not found.
    /// </summary>
    /// <param name="context">The workspace, bound.</param>
    /// <param name="source">The module the use is written in.</param>
    /// <param name="range">The range, in the text of the module.</param>
    /// <param name="parseOf">The parse of a module of the workspace.</param>
    /// <param name="integerReported">Whether <c>RDC00201</c> reports a declaration <c>As Integer</c>.</param>
    /// <param name="todo">The comment written in a generated body, in the language of the user interface.</param>
    /// <returns>The plan; <see langword="null"/> where nothing at the range is generated.</returns>
    public static GenerateFromUsePlan? Plan(
        RenameContext context, RenameModule source, SourceRange range, Func<RenameModule, ModuleParseResult?> parseOf, bool integerReported, string todo)
    {
        var position = range.Start;
        if (source.Syntax.Children.OfType<MemberDeclarationNode>()
                .FirstOrDefault(member => member is not ExternalMemberDeclarationNode && Contains(member.SourceLocation.Range, position)) is not { } procedure
            || parseOf(source) is not { } parse)
        {
            return null;
        }

        var scope = NameOccurrences.ScopeOf(context, source, position);
        var (model, _) = NameCandidates.Analyze(context, source, procedure, scope);
        var planner = new Planner(context, source, parse, procedure, scope, parseOf, integerReported, todo);
        if (model.DeferredSymbols.FirstOrDefault(fact => fact.Uses.Any(use => Contains(use.Location.Range, position))) is { } symbol)
        {
            return symbol.Uses.Any(use => use.Kind is DeferredUseKind.Call)
                ? planner.Procedure(symbol)
                : symbol.Variable is null ? planner.Variable(symbol) : null;
        }

        // the innermost access the range is in whose member is one the class does not say it has.
        return procedure.Descendants().OfType<MemberAccessExpressionNode>()
            .Where(access => access.Owner is SimpleNameExpressionNode or InstanceExpressionNode && Contains(access.SourceLocation.Range, position))
            .OrderByDescending(access => access.SourceLocation.Range.Start)
            .Select(access => (Access: access, Fact: model.DeferredMembers.FirstOrDefault(fact
                => fact.Uses.Any(use => use.Location.Range == access.Member.SourceLocation.Range))))
            .FirstOrDefault(found => found.Fact is not null) is ({ } at, { } member)
            ? planner.Member(member, at.Owner!)
            : null;
    }

    private sealed partial class Planner(
        RenameContext context, RenameModule source, ModuleParseResult parse, MemberDeclarationNode procedure, LexicalScope scope,
        Func<RenameModule, ModuleParseResult?> parseOf, bool integerReported, string todo)
    {
        private readonly StaticEvaluationContext _evaluation = new(context.Resolver, scope, Environment: context.Environment);
        private readonly string _newLine = TextLines.Of(source.Source).NewLine;

        public GenerateFromUsePlan? Variable(DeferredSymbolFact symbol)
        {
            if (NameAt(symbol.Location.Range) is not { } name || IsDeclared(context, source, name.IdentifierName))
            {
                return null;
            }

            // the first node of the body, past the declaration's parameters and return type, which the Dim goes before.
            var first = procedure.Children
                .Where(child => child is not (ParameterDeclarationNode or AsTypeExpressionNode))
                .OrderBy(child => child.SourceLocation.Range.Start)
                .FirstOrDefault();
            if (first is null || first.SourceLocation.Range.Start.Line <= procedure.SourceLocation.Range.Start.Line)
            {
                return null;
            }

            var hinted = !string.IsNullOrEmpty(name.TypeHint) && IntrinsicVBTypes.TryResolveTypeHint(name.TypeHint, out var hint) ? hint.Name : null;
            if (hinted is not null && IsReportedInteger(hinted))
            {
                return Refused(GenerateFromUseShape.Variable, name.IdentifierName, hinted, null, new(GenerateFromUseRefusalKind.Integer));
            }

            var type = hinted
                ?? Declarable(TypeDefDirectiveNode.Covering(source.Syntax.Children.OfType<TypeDefDirectiveNode>(), name.IdentifierName)?.TypeName)
                ?? Declarable(symbol.Resolved)
                ?? VBTypeNames.VBVariant;
            var line = first.SourceLocation.Range.Start.Line;
            var at = new SourcePosition(line, 0);
            var edits = new List<RefactorTextEdit>
            {
                new()
                {
                    Range = new SourceRange(at, at),
                    NewText = $"{TextLines.Of(source.Source).IndentOf(line)}Dim {name.IdentifierName} As {type}{_newLine}",
                },
            };

            // a type character the As clause now says is obsolete (RDC00307): each use is written without it.
            foreach (var use in symbol.Uses.Select(use => NameAt(use.Location.Range)).OfType<SimpleNameExpressionNode>()
                .Where(use => !string.IsNullOrEmpty(use.TypeHint)))
            {
                var end = use.SourceLocation.Range.End;
                if (end.Line == use.SourceLocation.Range.Start.Line
                    && end.Character - use.SourceLocation.Range.Start.Character == use.IdentifierName.Length + use.TypeHint!.Length)
                {
                    edits.Add(new RefactorTextEdit { Range = new SourceRange(new SourcePosition(end.Line, end.Character - use.TypeHint.Length), end) });
                }
            }

            return new(GenerateFromUseShape.Variable, name.IdentifierName, type, null, [new(source, edits)], null);
        }

        public GenerateFromUsePlan? Procedure(DeferredSymbolFact symbol)
        {
            if (NameAt(symbol.Location.Range) is not { } name || IsDeclared(context, source, name.IdentifierName))
            {
                return null;
            }

            var calls = CallsOf(symbol.Uses.Where(use => use.Kind is DeferredUseKind.Call).Select(use => use.Location.Range));
            if (calls is null)
            {
                return null;
            }

            var isFunction = calls.Any(call => call.Use is not CallUse.Discarded);
            var keyword = isFunction ? "Function" : "Sub";
            var returned = isFunction ? ReturnTypeOf(symbol.Resolved, calls, accessed: false, condition: false) : null;
            if (returned is { Refusal: { } refused })
            {
                return Refused(GenerateFromUseShape.Procedure, name.IdentifierName, keyword, null, refused);
            }

            if (ParametersOf(calls[0].Arguments, name.IdentifierName) is not { } parameters)
            {
                return null;
            }

            if (parameters.Refusal is { } refusal)
            {
                return Refused(GenerateFromUseShape.Procedure, name.IdentifierName, keyword, null, refusal);
            }

            var access = !IsClass(source) && CalledElsewhere(name.IdentifierName) ? "Public" : "Private";
            var text = Stub(access, keyword, name.IdentifierName, parameters.Written, returned?.Type);
            return Inserted(GenerateFromUseShape.Procedure, name.IdentifierName, keyword, null, source, parse, text);
        }

        public GenerateFromUsePlan? Member(DeferredMemberFact member, ExpressionNode receiver)
        {
            var modules = receiver is SimpleNameExpressionNode name ? ModulesOf(name) : ThisClass();
            if (modules.Count == 0)
            {
                return null;
            }

            var memberName = member.Member;
            if (modules.All(each => each.Module is null))
            {
                return ShapeOf(memberName, [new(this, member)]) is { } written
                    ? Refused(GenerateFromUseShape.Member, memberName, written.Keyword, null,
                        new(GenerateFromUseRefusalKind.ReferencedModule, [.. modules.Select(each => each.Name)]))
                    : null;
            }

            // the classes the object may be of that the project has: one of a library is not written, and is not said either.
            var target = modules.Where(each => each.Module is not null).ToList();
            var uses = member.Uses;
            var assigned = uses.Any(use => use.Kind is DeferredUseKind.Let or DeferredUseKind.Set);
            if (target.Count > 1)
            {
                return Refused(GenerateFromUseShape.Member, memberName, assigned ? "Property" : "Function", null,
                    new(GenerateFromUseRefusalKind.SeveralClasses, [.. target.Select(each => each.Name)]));
            }

            var (className, module) = (target[0].Name, target[0].Module!);
            if (parseOf(module) is not { } targetParse || ShapeOf(memberName, [new(this, member)]) is not { } shape)
            {
                return null;
            }

            if (shape.Refusal is { } refused)
            {
                return Refused(GenerateFromUseShape.Member, memberName, shape.Keyword, className, refused);
            }

            // a member of a module the code has: a pair of property accessors is written as stubs, as a procedure is.
            var text = shape.Keyword == "Property"
                ? string.Join(_newLine + _newLine,
                    string.Join(_newLine, [$"Public Property Get {memberName}() As {shape.Type}", .. Body(), "End Property"]),
                    string.Join(_newLine, [$"Public Property {shape.Setter} {memberName}(ByVal value As {shape.Type})", .. Body(), "End Property"]))
                : Stub("Public", shape.Keyword, memberName, shape.Parameters, shape.Type);
            return Inserted(GenerateFromUseShape.Member, memberName, shape.Keyword, className, module, targetParse, text);
        }

        // ---- calls ----

        private enum CallUse
        {
            // a call statement: its value, if any, is discarded.
            Discarded,

            // the value an assignment gives its target.
            Assigned,

            // the object a Set assignment gives its target.
            SetTo,

            // the condition of an If, an ElseIf or a loop.
            Condition,

            // any other expression.
            Expression,
        }

        private sealed record class Call(CallUse Use, ImmutableArray<ExpressionNode> Arguments);

        // how each call at a range is used, with its arguments, in the order they are written; null when one is the target of an assignment, which an
        // indexed property or an array would be.
        private IReadOnlyList<Call>? CallsOf(IEnumerable<SourceRange> ranges)
        {
            var nodes = procedure.Descendants().ToList();
            var calls = new List<Call>();
            foreach (var range in ranges)
            {
                if (nodes.OfType<CallStatementNode>().FirstOrDefault(call => IsCallee(call.Callee, range)) is { } statement)
                {
                    calls.Add(new(CallUse.Discarded, statement.Arguments));
                    continue;
                }

                if (nodes.OfType<IndexExpressionNode>().FirstOrDefault(index => IsCallee(index.Callee, range)) is not { } index)
                {
                    // a member called with no argument list: `Set x = o.Make`, or a statement `o.Run`.
                    calls.Add(new(CallUse.Expression, []));
                    continue;
                }

                if (nodes.OfType<AssignmentStatementNode>().FirstOrDefault(assignment => assignment.Target.Identity == index.Identity) is not null)
                {
                    return null;
                }

                var use = nodes.OfType<AssignmentStatementNode>().FirstOrDefault(assignment => assignment.Value.Identity == index.Identity) is { } into
                    ? into.Kind is AssignmentKind.Set ? CallUse.SetTo : CallUse.Assigned
                    : ConditionsOf(nodes).Any(condition => condition.Identity == index.Identity) ? CallUse.Condition : CallUse.Expression;
                calls.Add(new(use, index.Arguments));
            }

            return calls;
        }

        private static bool IsCallee(ExpressionNode callee, SourceRange range) => callee switch
        {
            SimpleNameExpressionNode name => name.SourceLocation.Range == range,
            MemberAccessExpressionNode access => access.Member.SourceLocation.Range == range,
            _ => false,
        };

        private static IEnumerable<ExpressionNode> ConditionsOf(IEnumerable<SyntaxNode> nodes) => nodes.Select(node => node switch
        {
            IfBlockStatementNode block => block.ConditionExpression,
            ElseIfBlockStatementNode block => block.ConditionExpression,
            InlineIfStatementNode inline => inline.ConditionExpression,
            DoWhileLoopStatementNode loop => loop.ConditionExpression,
            DoUntilLoopStatementNode loop => loop.ConditionExpression,
            DoLoopWhileStatementNode loop => loop.ConditionExpression,
            DoLoopUntilStatementNode loop => loop.ConditionExpression,
            WhileWendStatementNode loop => loop.ConditionExpression,
            _ => null,
        }).OfType<ExpressionNode>();

        // a member read with no argument list as a condition: `If o.IsDone Then`.
        private bool ReadInCondition(IEnumerable<DeferredUseFact> uses)
        {
            var conditions = ConditionsOf(procedure.Descendants()).OfType<MemberAccessExpressionNode>()
                .Select(access => access.Member.SourceLocation.Range).ToHashSet();
            return uses.Any(use => use.Kind is DeferredUseKind.Read && conditions.Contains(use.Location.Range));
        }

        private sealed record class Returned(string? Type, GenerateFromUseRefusal? Refusal);

        // the type a Function returns: the one its uses give it, or else Object when its value is Set or accessed a member of, or else Boolean when it is a
        // condition, or else Variant.
        private Returned ReturnTypeOf(string? resolved, IReadOnlyList<Call> calls, bool accessed, bool condition)
            => new(Declarable(resolved)
                ?? (accessed || calls.Any(call => call.Use is CallUse.SetTo) ? VBTypeNames.VBObject
                    : condition || calls.Any(call => call.Use is CallUse.Condition) ? VBTypeNames.VBBoolean
                    : VBTypeNames.VBVariant), null);

        // ---- parameters ----

        private sealed record class Parameters(IReadOnlyList<string> Written, GenerateFromUseRefusal? Refusal);

        // the parameters of the arguments of a call; null when one of them is missing, which only an Optional parameter could be.
        private Parameters? ParametersOf(ImmutableArray<ExpressionNode> arguments, string procedureName)
        {
            // an empty argument list, `F()`, is parsed as one missing argument.
            if (arguments is [MissingArgumentNode])
            {
                arguments = [];
            }

            if (arguments.Length > Ordinals.Length || arguments.Any(argument => argument is MissingArgumentNode))
            {
                return null;
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { procedureName };
            var written = new List<string>();
            for (var index = 0; index < arguments.Length; index++)
            {
                var (named, value) = arguments[index] is NamedArgumentNode argument ? (argument.Name, argument.Value) : ((string?)null, arguments[index]);
                var variable = value is SimpleNameExpressionNode simple ? VariableOf(simple) : null;
                var name = named
                    ?? (value is SimpleNameExpressionNode passed && variable is not Passed.Module && BreaksNoNamingRule(passed.IdentifierName)
                        ? passed.IdentifierName
                        : null);
                if (name is null || !names.Add(name))
                {
                    name = $"{Ordinals[index]}Value";
                    if (!names.Add(name))
                    {
                        return null;
                    }
                }

                var type = TypeOf(value);
                var isArray = type is VBArrayType;
                var byReference = isArray || type is VBUserDefinedType || (variable is not null && ReadAfter((SimpleNameExpressionNode)value));
                var typeName = NameOfType(type is VBArrayType { ItemType: var item } ? item : type);
                if (IsReportedInteger(typeName))
                {
                    if (byReference)
                    {
                        return new([], new(GenerateFromUseRefusalKind.Integer));
                    }

                    typeName = VBTypeNames.VBLong;
                }

                written.Add($"{(byReference ? "ByRef" : "ByVal")} {name}{(isArray ? "()" : string.Empty)} As {typeName}");
            }

            return new(written, null);
        }

        // what a name passed as an argument is: a variable of the procedure, of the module (or a global one), or a name nothing declares.
        private enum Passed
        {
            Local,
            Module,
            Undeclared,
        }

        private Passed? VariableOf(SimpleNameExpressionNode name)
            => RenameBinding.SymbolAt(context, source.Module, name.SourceLocation.Range.Start, source.Document)?.Symbol switch
            {
                VBLocalVariableSymbol => Passed.Local,
                VBModuleFieldVariableMemberSymbol or VBInstanceFieldVariableMemberSymbol => Passed.Module,
                null => Passed.Undeclared,
                _ => null,
            };

        // whether the caller reads the variable after the call that passes it: written after it, or in a loop the call is in.
        private bool ReadAfter(SimpleNameExpressionNode argument)
        {
            var written = procedure.Descendants().ToList();
            var targets = written.OfType<AssignmentStatementNode>().Select(assignment => assignment.Target.Identity).ToHashSet();
            var loops = written.Where(IsLoop).Where(loop => Contains(loop.SourceLocation.Range, argument.SourceLocation.Range.Start)).ToList();
            return written.OfType<SimpleNameExpressionNode>()
                .Where(name => name.Identity != argument.Identity && !targets.Contains(name.Identity)
                    && string.Equals(name.IdentifierName, argument.IdentifierName, StringComparison.OrdinalIgnoreCase)
                    && SameSymbol(name, argument))
                .Any(name => name.SourceLocation.Range.Start > argument.SourceLocation.Range.End
                    || loops.Any(loop => Contains(loop.SourceLocation.Range, name.SourceLocation.Range.Start)));
        }

        private bool SameSymbol(SimpleNameExpressionNode name, SimpleNameExpressionNode argument)
            => RenameBinding.SymbolAt(context, source.Module, name.SourceLocation.Range.Start, source.Document)?.Symbol?.SemanticId
                == RenameBinding.SymbolAt(context, source.Module, argument.SourceLocation.Range.Start, source.Document)?.Symbol?.SemanticId;

        private static bool IsLoop(SyntaxNode node) => node is ForStatementNode or ForEachStatementNode or DoLoopStatementNode or DoWhileLoopStatementNode
            or DoUntilLoopStatementNode or DoLoopWhileStatementNode or DoLoopUntilStatementNode or WhileWendStatementNode;

        // a name it writes breaks none of the rules RDC01001 reports a name of: at least three characters, a vowel and a consonant, no digit at the end.
        private static bool BreaksNoNamingRule(string name)
            => name.Length >= 3 && !char.IsDigit(name[^1])
                && name.Any(IsVowel) && name.Any(character => char.IsLetter(character) && !IsVowel(character));

        private static bool IsVowel(char character)
            => "aeiou".Contains(char.ToLowerInvariant(character.ToString().Normalize(System.Text.NormalizationForm.FormD)[0]));

        private VBType? TypeOf(ExpressionNode value)
        {
            var facts = new ExpressionFactCollector();
            ExpressionStaticSemanticsEvaluator.Evaluate(_evaluation with { Facts = facts, Bindings = null }, value);
            return facts.TryGet(value.Identity, out var fact) ? fact.DeclaredType : null;
        }

        private static string NameOfType(VBType? type) => type switch
        {
            null or VBUnknownType or VBVariantType => VBTypeNames.VBVariant,
            VBClassType classType => NameCandidates.ClassNameOf(classType),
            VBFixedStringType => VBTypeNames.VBString,
            _ => type.Name,
        };

        // ---- the target ----

        // the modules a member accessed on the receiver is written in: the standard module it names, or else the class of its object, its declared class or
        // the classes the code Sets it to (a class reached through its default instance is the class of that object). A module the project does not have, a
        // library's or another project's, has its name and no module.
        private List<(string Name, RenameModule? Module)> ModulesOf(SimpleNameExpressionNode receiver)
        {
            var received = RenameBinding.SymbolAt(context, source.Module, receiver.SourceLocation.Range.Start, source.Document)?.Symbol;
            if (received is VBStandardModuleSymbol standard)
            {
                return [(standard.Name, context.Modules.FirstOrDefault(module => module.Module.AbsoluteUri == standard.SemanticId.Uri.AbsoluteUri))];
            }

            ImmutableArray<VBClassType> classes = received switch
            {
                ITypedSymbol { ResolvedType: VBClassType declared } => [declared],
                ITypedSymbol { ResolvedType: VBObjectType or VBVariantType } => ObjectClassInference.CandidateClassesOf(
                    _evaluation, receiver, context.ScopeTree, [.. context.Modules.Select(each => (each.Module, each.Syntax))], described: null),
                _ => [],
            };

            return [.. classes
                .Select(each => (each.Name, Module: context.Modules.FirstOrDefault(module
                    => IsClass(module) && module.Module.AbsoluteUri == each.Symbol.SemanticId.Uri.AbsoluteUri)))
                .DistinctBy(each => each.Module?.Key ?? each.Name)];
        }

        // the class whose code names Me (MS-VBAL §5.6.11).
        private List<(string Name, RenameModule? Module)> ThisClass()
            => NameOccurrences.SymbolOf(context, new SemanticId(source.Module)) is VBClassModuleSymbol self ? [(self.Name, source)] : [];

        private bool IsClass(RenameModule module) => NameOccurrences.SymbolOf(context, new SemanticId(module.Module)) is VBClassModuleSymbol;

        // whether another module calls the procedure: a name it calls that binds to nothing.
        private bool CalledElsewhere(string name)
            => context.Modules.Where(module => module.Key != source.Key).Any(module => module.Syntax.Descendants()
                .Select(node => node switch
                {
                    CallStatementNode { Callee: SimpleNameExpressionNode callee } => callee,
                    IndexExpressionNode { Callee: SimpleNameExpressionNode callee } => callee,
                    _ => null,
                })
                .OfType<SimpleNameExpressionNode>()
                .Any(callee => string.Equals(callee.IdentifierName, name, StringComparison.OrdinalIgnoreCase)
                    && RenameBinding.SymbolAt(context, module.Module, callee.SourceLocation.Range.Start, module.Document) is null));

        // ---- writing ----

        private IReadOnlyList<string> Body() => [$"    Err.Raise 5 '{todo}"];

        private string Stub(string access, string keyword, string name, IReadOnlyList<string> parameters, string? returned)
        {
            var asClause = returned is null ? string.Empty : $" As {returned}";
            return string.Join(_newLine, [$"{access} {keyword} {name}({string.Join(", ", parameters)}){asClause}", .. Body(), $"End {keyword}"]);
        }

        // the member written after the module's last procedure that is in no branch of an #If block, or else at the end of its declarations.
        private static GenerateFromUsePlan Inserted(
            GenerateFromUseShape shape, string name, string keyword, string? className, RenameModule module, ModuleParseResult parse, string text)
        {
            var last = module.Syntax.Children.OfType<MemberDeclarationNode>()
                .Where(member => member is not ExternalMemberDeclarationNode)
                .Select(member => MemberEdits.Extent(parse, module.Source, member))
                .LastOrDefault();
            var edit = last is { IsConditional: false }
                ? MemberEdits.InsertAfter(module.Source, last, text)
                // after the declarations, the procedure is set apart from them by a blank line, as it is from the procedure before it.
                : last is null ? DeclarationEdits.Insert(parse, module.Source, TextLines.Of(module.Source).NewLine + text) : null;
            return edit is null
                ? Refused(shape, name, keyword, className, new(GenerateFromUseRefusalKind.Conditional))
                : new(shape, name, keyword, className, [new(module, [edit])], null);
        }

        private static GenerateFromUsePlan Refused(GenerateFromUseShape shape, string name, string written, string? className, GenerateFromUseRefusal refusal)
            => new(shape, name, written, className, [], refusal);

        // ---- types ----

        // a type that is written where nothing forces it: Long for an Integer that RDC00201 reports, and Long would only widen.
        private string? Declarable(string? type) => type is not null && IsReportedInteger(type) ? VBTypeNames.VBLong : type;

        private bool IsReportedInteger(string type) => integerReported && string.Equals(type, VBTypeNames.VBInteger, StringComparison.OrdinalIgnoreCase);

        private SimpleNameExpressionNode? NameAt(SourceRange range)
            => procedure.Descendants().OfType<SimpleNameExpressionNode>().FirstOrDefault(name => name.SourceLocation.Range == range);
    }

    private static bool Contains(SourceRange range, SourcePosition position) => range.Start <= position && position <= range.End;
}
