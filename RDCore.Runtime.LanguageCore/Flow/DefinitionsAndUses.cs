using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Flags;
using System.Collections.Immutable;


namespace RDCore.Runtime.LanguageCore.Flow;

/// <summary>
/// Where each variable of a procedure body may be given a value, and where its value may be read: what the data-flow analyses of the body
/// (<see cref="LiveVariables"/>, <see cref="ReachingDefinitions"/>) are made of.
/// </summary>
/// <remarks>
/// <para>
/// A variable is what an expression the static pass bound names, when it is classified as one (<see cref="ExpressionClassification.Variable"/>): a local, a parameter,
/// a field, an implicitly declared name. The result of the procedure (an assignment to the name of a function or a property getter, <strong>MS-VBAL §5.3.1</strong>)
/// is one too, which is only written.
/// </para>
/// <para>
/// The definitions are those of the statements, not what their text looks like: an assignment, the control variable of a loop, <c>ReDim</c>, <c>Erase</c>, a
/// <c>Mid</c> statement, <c>Input #</c>, <c>Line Input #</c>, <c>Get #</c>, and <em>every argument a procedure may take by reference</em>, since the procedure may write
/// to it (<see cref="ValueExpressionSemanticFlags.PassedAsArgument"/>: an argument written <c>ByVal</c>, or in parentheses, is evaluated and passed by value, and is
/// none). A write to a part of a variable (an element, a member of a <c>Type</c>) is a definition that leaves the rest of its value as it was
/// (<see cref="VariableDefinition.IsComplete"/>); a member of an object is the object's to write, and a read of the variable that holds it.
/// </para>
/// <para>
/// Every variable also has a definition at the start of the activation (<see cref="VariableDefinitionKind.Entry"/>): its argument, its initial value, or the value it
/// has there.
/// </para>
/// </remarks>
public sealed class DefinitionsAndUses
{
    private readonly ImmutableArray<ImmutableArray<VariableDefinition>> _definitionsAt;
    private readonly ILookup<int, VariableUse> _usesAt;
    private readonly Finder _finder;

    private DefinitionsAndUses(
        InstructionList instructions, ImmutableArray<VariableDefinition> definitions, ImmutableArray<VariableUse> uses,
        ImmutableHashSet<SemanticId> outliveTheActivation, Finder finder)
    {
        _finder = finder;
        Instructions = instructions;
        Definitions = definitions;
        Uses = uses;
        OutliveTheActivation = outliveTheActivation;
        Variables = [.. definitions.Select(definition => definition.Variable)];
        // from the start of the activation, -1, to the exit, one past the last instruction.
        var definitionsAt = definitions.ToLookup(definition => definition.Offset);
        _definitionsAt = [.. Enumerable.Range(-1, instructions.Items.Length + 2).Select(offset => definitionsAt[offset].ToImmutableArray())];
        _usesAt = uses.ToLookup(use => use.Offset);
    }

    /// <summary>
    /// The instructions the offsets are of.
    /// </summary>
    public InstructionList Instructions { get; }

    /// <summary>
    /// Every definition, those at the start of the activation first.
    /// </summary>
    public ImmutableArray<VariableDefinition> Definitions { get; }

    /// <summary>
    /// Every use.
    /// </summary>
    public ImmutableArray<VariableUse> Uses { get; }

    /// <summary>
    /// Every variable the body names.
    /// </summary>
    public ImmutableHashSet<SemanticId> Variables { get; }

    /// <summary>
    /// The variables whose value may be read once the activation ends: a <c>ByRef</c> parameter (its argument is the caller's), a field or a global, a <c>Static</c>
    /// local, and the result of the procedure.
    /// </summary>
    public ImmutableHashSet<SemanticId> OutliveTheActivation { get; }

    /// <summary>
    /// The definitions of the instruction at <paramref name="offset"/>; <c>-1</c> for those at the start of the activation.
    /// </summary>
    /// <param name="offset">The offset of an instruction.</param>
    public ImmutableArray<VariableDefinition> DefinitionsAt(int offset) => _definitionsAt[offset + 1];

    /// <summary>
    /// The uses of the instruction at <paramref name="offset"/>.
    /// </summary>
    /// <param name="offset">The offset of an instruction.</param>
    public IEnumerable<VariableUse> UsesAt(int offset) => _usesAt[offset];

    /// <summary>
    /// The variable, or the part of one, that an expression of the instruction at <paramref name="offset"/> names; <see langword="null"/> when it names none: a
    /// call, an element of a collection, a member of an object.
    /// </summary>
    /// <param name="offset">The offset of an instruction.</param>
    /// <param name="expression">The expression.</param>
    public VariablePart? PartOf(int offset, ExpressionNode expression)
        => _finder.PartOf(Instructions.Items[offset], expression) is ({ }, { } variable, var path) ? new VariablePart(variable, path) : null;

    // the step from an array to the element an index expression names (VariablePart.Path).
    internal string? ElementOf(IndexExpressionNode index) => _finder.ElementOf(index);

    /// <summary>
    /// Whether the instruction at <paramref name="offset"/> may run code of the project, which may write any variable it can see: it calls something other than a
    /// function of the standard library; it calls one that lets the project's code run, or that is given an object, whose default member may be the project's;
    /// it raises an event; it is a <c>Set</c>, which may release an object; or it enumerates an object of a class that is not of the standard library.
    /// </summary>
    /// <param name="offset">The offset of an instruction.</param>
    public bool MayRunProjectCode(int offset) => _finder.RunsProjectCode.Contains(offset);

    /// <summary>
    /// The additions of the body (<c>+</c>), each with the offset of its instruction, an operation before those that are its operands.
    /// </summary>
    internal IReadOnlyList<(int Offset, VBBinaryOperatorExpressionNode Addition)> Additions => _finder.Additions;

    /// <summary>
    /// Finds the definitions and uses of a procedure body.
    /// </summary>
    /// <param name="instructions">The lowered body.</param>
    /// <param name="model">What the static pass found out about its expressions: what each one is bound to.</param>
    /// <param name="scopes">The scopes of the workspace, which tell what kind of variable each binding is.</param>
    public static DefinitionsAndUses Of(InstructionList instructions, ProcedureSemanticModel model, ScopeTree scopes)
        => new Finder(instructions, model, scopes).Find();

    // these, with each use at one of the places a write as well, that may give the variable a value as an argument passed by reference may.
    internal DefinitionsAndUses WithFilled(IReadOnlySet<SourceRange> places)
        => places.Count == 0 ? this : new(Instructions, [.. Definitions, .. Uses.Where(use => places.Contains(use.Expression.SourceLocation.Range))
            .Select(use => new VariableDefinition(use.Variable, use.Offset, VariableDefinitionKind.ByRefArgument, IsComplete: false, use.Expression))],
            Uses, OutliveTheActivation, _finder);

    private sealed class Finder(InstructionList instructions, ProcedureSemanticModel model, ScopeTree scopes)
    {
        private readonly List<VariableDefinition> _definitions = [];
        private readonly List<VariableUse> _uses = [];

        // the instructions that may run code of another procedure.
        private readonly List<(int Offset, SyntaxNode Statement)> _runsCode = [];

        public HashSet<int> RunsProjectCode { get; } = [];

        public List<(int Offset, VBBinaryOperatorExpressionNode Addition)> Additions { get; } = [];

        // the names the instruction being visited reads.
        private Dictionary<SimpleNameExpressionNode, SemanticId> _collected = [];

        public DefinitionsAndUses Find()
        {
            foreach (var instruction in instructions.Items)
            {
                Visit(instruction);
            }

            var variables = _definitions.Select(definition => definition.Variable).Concat(_uses.Select(use => use.Variable)).Distinct().ToArray();

            // code that runs in another procedure - a call, a property, an event handler, a Class_Initialize or Class_Terminate - may read what it can see of this
            // one's: its fields and globals, and its Static locals (a recursive call). Each instruction that may run some reads all of them.
            var seenByCallees = variables.Where(SeenByCallees).ToArray();
            foreach (var (offset, statement) in _runsCode)
            {
                _uses.AddRange(seenByCallees.Select(variable => new VariableUse(variable, offset, statement)));
            }

            var entries = variables.Select(variable => new VariableDefinition(variable, -1, VariableDefinitionKind.Entry, IsComplete: true, Expression: null));
            return new DefinitionsAndUses(instructions, [.. entries, .. _definitions], [.. _uses], [.. variables.Where(OutlivesTheActivation)], this);
        }

        private bool SeenByCallees(SemanticId variable)
            => variable != model.Procedure && SymbolOf(variable) is not VBLocalVariableSymbol { IsStatic: false };

        // whether the statement may run code of another procedure: a call of any kind, an event raised, an object created, or released by a Set, a collection
        // enumerated, a value given to or taken from an object.
        private bool RunsCode(StatementNode statement)
            => statement is CallStatementNode or ForEachStatementNode or KeywordStatementNode { Token: Tokens.RaiseEvent } or AssignmentStatementNode { Kind: AssignmentKind.Set }
               || RunsDefaultMember(statement)
               || ExpressionsOf(statement).SelectMany(expression => (IEnumerable<SyntaxNode>)[expression, .. FlowSymbols.ExpressionsOf(expression)])
                   .Any(RunsCode);

        // MS-VBAL §5.4.3.8, §5.6.2.3: a Let-assignment to an object, or of one, is of its default member. The class of the object alone says so: the fact of a
        // plain name has no flag for it.
        private bool RunsDefaultMember(StatementNode statement)
            => statement is AssignmentStatementNode { Kind: not AssignmentKind.Set } assignment
               && ((ExpressionNode[])[assignment.Target, assignment.Value])
                   .Any(expression => TypeOf(expression) is VBObjectType or VBClassType && !IsOfTheLibrary(expression));

        private bool RunsCode(SyntaxNode node)
            => node is NewExpressionNode
               || model.Expressions.TryGetValue(node.Identity, out var fact)
                  && (fact.Classification is ExpressionClassification.Function or ExpressionClassification.Property or ExpressionClassification.Subroutine
                          or ExpressionClassification.UnboundMember
                      || (fact.Flags & (ValueExpressionSemanticFlags.ProcedureCall | ValueExpressionSemanticFlags.LateBound | ValueExpressionSemanticFlags.DefaultMember
                          | ValueExpressionSemanticFlags.DictionaryAccess)) != 0);

        // whether a statement that runs code may run the project's (MayRunProjectCode). A Set may release an object, whose Class_Terminate then runs.
        private bool MayRunProjectCode(StatementNode statement) => statement switch
        {
            KeywordStatementNode { Token: Tokens.RaiseEvent } or AssignmentStatementNode { Kind: AssignmentKind.Set } => true,
            CallStatementNode { Callee: not IndexExpressionNode } call when !CallsTheLibrary(call.Callee, call.Arguments) => true,
            ForEachStatementNode loop when TypeOf(loop.CollectionExpression) is not VBArrayType && !IsOfTheLibrary(loop.CollectionExpression) => true,
            _ => RunsDefaultMember(statement)
                || ExpressionsOf(statement).SelectMany(expression => (IEnumerable<SyntaxNode>)[expression, .. FlowSymbols.ExpressionsOf(expression)])
                .Any(node => RunsCode(node) && !IsOwnResult(node) && !CallsTheLibrary(node, node is IndexExpressionNode index ? index.Arguments : [])),
        };

        // the name of the function in its own body, which is its result (MS-VBAL §5.3.1): a call of itself has arguments, or is a Call statement.
        private bool IsOwnResult(SyntaxNode node)
            => node is SimpleNameExpressionNode && model.Expressions.TryGetValue(node.Identity, out var fact) && fact.Binding == model.Procedure;

        // a member of a class of the library takes an object as it is; a function may take the value of its default member.
        private bool CallsTheLibrary(SyntaxNode called, ImmutableArray<ExpressionNode> arguments)
            => model.Expressions.TryGetValue(called.Identity, out var fact) && fact.Binding is { } binding
               && StdLibSymbolReader.QualifiedNameOf(binding.Uri) is { } name
               && name.ToUpperInvariant() is not ("INTERACTION.CALLBYNAME" or "INTERACTION.DOEVENTS" or "INTERACTION.MSGBOX" or "INTERACTION.INPUTBOX")
               && (name.StartsWith("COLLECTION.", StringComparison.OrdinalIgnoreCase) || !arguments.Any(argument => TypeOf(argument is NamedArgumentNode named ? named.Value : argument) is VBObjectType or VBClassType));

        // an object of a class of the library, which enumerates its own elements.
        private bool IsOfTheLibrary(ExpressionNode expression)
            => TypeOf(expression) is VBClassType { Symbol.Uri: var type } && StdLibSymbolReader.QualifiedNameOf(type) is not null;

        private void Visit(Instruction instruction)
        {
            _collected = [];

            // a loop's closer has no statement of its own: it advances the control variable its opener names.
            switch (instruction.Kind)
            {
                case InstructionKind.ForNext when OpenerOf(instruction) is ForStatementNode loop:
                    Write(instruction, loop.ControlExpression, VariableDefinitionKind.LoopControl, complete: true, reads: true);
                    return;
                case InstructionKind.ForEachNext when OpenerOf(instruction) is ForEachStatementNode loop:
                    // past the last element, nothing is assigned; the enumerator of an object runs its own code for the next one.
                    Write(instruction, loop.ControlExpression, VariableDefinitionKind.LoopControl, complete: false, reads: false);
                    _runsCode.Add((instruction.Offset, loop));
                    if (MayRunProjectCode(loop))
                    {
                        RunsProjectCode.Add(instruction.Offset);
                    }

                    return;
            }

            if (instruction.Node is not { } statement)
            {
                return;
            }

            var names = _collected;
            var notRead = new HashSet<SimpleNameExpressionNode>();
            foreach (var expression in ExpressionsOf(statement))
            {
                Collect(instruction, expression, names, statement);
            }

            foreach (var (target, kind, complete, reads) in WritesOf(instruction, statement))
            {
                if (Write(instruction, target, kind, complete, reads) is { } root)
                {
                    notRead.Add(root);
                }
            }

            foreach (var (name, variable) in names.Where(name => !notRead.Contains(name.Key)))
            {
                _uses.Add(new VariableUse(variable, instruction.Offset, name));
            }

            if (RunsCode(statement))
            {
                _runsCode.Add((instruction.Offset, statement));
                if (MayRunProjectCode(statement))
                {
                    RunsProjectCode.Add(instruction.Offset);
                }
            }
        }

        private StatementNode? OpenerOf(Instruction closer)
            => closer.Matching is { } opener ? instructions.Items[opener].Node : null;

        // what a statement evaluates: its own expressions, which are its children (the blocks it guards are instructions of their own), and the target of a ReDim, which is not one.
        private static IEnumerable<SyntaxNode> ExpressionsOf(StatementNode statement)
            => statement is RedimDeclarationNode redim ? [redim.Target, .. redim.Children] : statement.Children;

        private static IEnumerable<(ExpressionNode Target, VariableDefinitionKind Kind, bool Complete, bool Reads)> WritesOf(Instruction instruction, StatementNode statement)
        {
            switch (statement)
            {
                case AssignmentStatementNode assignment:
                    yield return (assignment.Target, VariableDefinitionKind.Assignment, true, false);
                    break;
                case ForStatementNode loop when instruction.Kind is InstructionKind.ForOpener:
                    yield return (loop.ControlExpression, VariableDefinitionKind.LoopControl, true, false);
                    break;
                case ForEachStatementNode loop when instruction.Kind is InstructionKind.ForEachOpener:
                    // a collection with no element assigns nothing.
                    yield return (loop.ControlExpression, VariableDefinitionKind.LoopControl, false, false);
                    break;
                case MidStatementNode mid:
                    yield return (mid.Target, VariableDefinitionKind.PartialWrite, false, true);
                    break;
                case RedimDeclarationNode redim:
                    // ReDim Preserve keeps the elements that are still in bounds.
                    yield return (redim.Target, VariableDefinitionKind.Redimension, !redim.IsPreserve, redim.IsPreserve);
                    break;
                case KeywordStatementNode { Token: Tokens.Erase } erase:
                    foreach (var operand in erase.Inputs.OfType<ExpressionNode>())
                    {
                        yield return (operand, VariableDefinitionKind.Redimension, true, false);
                    }

                    break;
                case KeywordStatementNode { Token: Tokens.Input } input:
                    foreach (var variable in input.Inputs.Skip(1).OfType<ExpressionNode>())
                    {
                        yield return (variable, VariableDefinitionKind.FileInput, true, false);
                    }

                    break;
                case KeywordStatementNode { Token: Tokens.LineInput or Tokens.Get } read when read.Inputs.Length > 1 && read.Inputs[^1] is ExpressionNode variable:
                    yield return (variable, VariableDefinitionKind.FileInput, true, false);
                    break;
            }
        }

        // the names of variables an expression reads, and the arguments it may pass by reference: the names a member access is written with are its owner's to resolve.
        private void Collect(Instruction instruction, SyntaxNode node, Dictionary<SimpleNameExpressionNode, SemanticId> names, SyntaxNode? parent)
        {
            if (node is SimpleNameExpressionNode name && !IsMemberName(name, parent) && VariableOf(name, asTarget: false, IsCalled(name, parent)) is { } variable)
            {
                names[name] = variable;
            }

            if (node is VBBinaryOperatorExpressionNode { Token: Tokens.AdditionOp } addition)
            {
                Additions.Add((instruction.Offset, addition));
            }

            // a field named through its module or through Me is the field: told by the name of the member.
            if (node is MemberAccessExpressionNode access && QualifiedVariableOf(access) is { } qualified)
            {
                names[access.Member] = qualified;
            }

            // a member written relative to a With block on a Type reads the variable the block names.
            if (node is MemberAccessExpressionNode { Owner: null } && WithOf(instruction) is var (with, block) && IsUserDefined(block.WithExpression)
                && PartOf(with, block.WithExpression) is (not null, { } held, _))
            {
                _uses.Add(new VariableUse(held, instruction.Offset, node));
            }

            foreach (var child in node.Children)
            {
                Collect(instruction, child, names, node);
            }

            // once the names it is written with are collected: the variable it passes is read as well. The array of an element that is passed is not
            // written here: the element's own write is a partial write of it, since the callee may assign the element and cannot replace the array through it.
            if (node is ExpressionNode expression && model.Expressions.TryGetValue(node.Identity, out var fact) && fact.Flags.HasFlag(ValueExpressionSemanticFlags.PassedAsArgument)
                && !IsArrayOfAPassedElement(expression, parent))
            {
                Write(instruction, expression, VariableDefinitionKind.ByRefArgument, complete: false, reads: true);
            }
        }

        private bool IsArrayOfAPassedElement(ExpressionNode expression, SyntaxNode? parent)
            => parent is IndexExpressionNode index && ReferenceEquals(index.Callee, expression)
                && model.Expressions.TryGetValue(index.Identity, out var element) && element.Flags.HasFlag(ValueExpressionSemanticFlags.PassedAsArgument);

        // records the definition a write to the target is, when it is a write to a variable; returns the name of the variable when the write replaces it without reading it.
        private SimpleNameExpressionNode? Write(Instruction instruction, ExpressionNode target, VariableDefinitionKind kind, bool complete, bool reads)
        {
            if (PartOf(instruction, target) is not ({ } name, { } variable, var path))
            {
                return null;
            }

            var whole = path.IsEmpty;
            var isComplete = complete && whole;
            _definitions.Add(new VariableDefinition(variable, instruction.Offset, whole ? kind : VariableDefinitionKind.PartialWrite, isComplete, target)
            {
                Path = path,
                ReplacesPart = complete,
            });
            if (reads || !isComplete)
            {
                // the rest of the value is kept, or what is passed is read: the name stays the use it was collected as. What was not collected from this instruction
                // is a use of its own: the counter a loop's closer advances, the variable a With block names for the member written here.
                if ((reads || !whole) && !_collected.ContainsKey(name))
                {
                    _uses.Add(new VariableUse(variable, instruction.Offset, name));
                }

                return null;
            }

            return name;
        }

        // the variable an assignable expression names, and the part of it that it is, none for all of it: an element of an array, a member of a Type, is a part.
        public (SimpleNameExpressionNode? Name, SemanticId? Variable, ImmutableArray<string?> Path) PartOf(Instruction instruction, ExpressionNode target)
        {
            // what is written through is told by the type of the expression it is written through: an element of an array of Types is a Type, a member of a Type an array.
            switch (target)
            {
                case SimpleNameExpressionNode name when VariableOf(name, asTarget: true, isCalled: false) is { } variable:
                    return (name, variable, []);
                case MemberAccessExpressionNode access when QualifiedVariableOf(access) is { } variable:
                    return (access.Member, variable, []);
                case IndexExpressionNode index when HoldsElements(index.Callee) && PartOf(instruction, index.Callee) is ({ } name, { } variable, var array):
                    return (name, variable, array.Add(ElementOf(index)));
                case MemberAccessExpressionNode { Owner: { } owner } access when IsUserDefined(owner)
                                                                    && PartOf(instruction, owner) is ({ } name, { } variable, var record):
                    return (name, variable, record.Add(FieldOf(access)));
                case MemberAccessExpressionNode { Owner: null } access when WithOf(instruction) is var (with, block) && IsUserDefined(block.WithExpression)
                                                                    && PartOf(with, block.WithExpression) is ({ } name, { } variable, var record):
                    // a member of the Type the With block is of is written through the variable the block names - which is resolved where the block is, whose own
                    // enclosing block is the outer one: a With nested in another is resolved outwards.
                    return (name, variable, record.Add(FieldOf(access)));
                default:
                    return (null, null, []);
            }
        }

        private static string FieldOf(MemberAccessExpressionNode access) => $".{access.Member.IdentifierName.ToUpperInvariant()}";

        // an element by its subscripts, rounded as an index is (MS-VBAL §5.5.1.2.1.1); none when one of them is not a constant: it may be any element.
        public string? ElementOf(IndexExpressionNode index)
        {
            var subscripts = index.Arguments.Select(SubscriptOf).ToArray();
            return subscripts.Length > 0 && subscripts.All(subscript => subscript is not null)
                ? $"({string.Join(',', subscripts.Select(subscript => Math.Round(subscript!.Value, MidpointRounding.ToEven)))})"
                : null;
        }

        private double? SubscriptOf(ExpressionNode subscript) => subscript switch
        {
            LiteralExpressionNode { StaticValue: VBNumericTypedValue literal } => literal.AsDouble,
            VBUnaryOperatorExpressionNode { Token: Tokens.NegationOp } negation => -SubscriptOf(negation.Operand),
            _ => model.Expressions.TryGetValue(subscript.Identity, out var fact) && fact.ConstantValue is VBNumericTypedValue constant ? constant.AsDouble : null,
        };

        // the With instruction a With-relative member of the instruction is relative to, and its statement.
        private (Instruction With, WithStatementNode Block)? WithOf(Instruction instruction)
            => instruction.EnclosingWith is { } offset && instructions.Items[offset] is { Node: WithStatementNode block } with ? (with, block) : null;

        private static bool IsMemberName(SimpleNameExpressionNode name, SyntaxNode? parent)
            => parent is MemberAccessExpressionNode access && ReferenceEquals(access.Member, name)
               || parent is DictionaryAccessExpressionNode dictionary && ReferenceEquals(dictionary.Member, name);

        // the callee of an index expression or of a call statement is a call: of the function itself, when it is the function's name.
        private static bool IsCalled(SimpleNameExpressionNode name, SyntaxNode? parent)
            => parent is IndexExpressionNode index && ReferenceEquals(index.Callee, name)
               || parent is CallStatementNode call && ReferenceEquals(call.Callee, name);

        private SemanticId? VariableOf(SimpleNameExpressionNode name, bool asTarget, bool isCalled)
        {
            if (!model.Expressions.TryGetValue(name.Identity, out var fact) || fact.Binding is not { } binding)
            {
                return null;
            }

            if (fact.Classification is ExpressionClassification.Variable)
            {
                return binding;
            }

            // the name of the function is its result, written to or read, unless it is called (MS-VBAL §5.3.1): a bare name is the result variable.
            return binding == model.Procedure && (asTarget || !isCalled) ? binding : null;
        }

        // the field a member access names through its own module (`Main.field`, `VBAProject.Main.field`) or through the instance it is of (`Me.field`). Through any
        // other object it is the field of that object, which is another variable.
        private SemanticId? QualifiedVariableOf(MemberAccessExpressionNode access)
            => access.Owner is { } owner
               && (owner is InstanceExpressionNode || model.Expressions.TryGetValue(owner.Identity, out var qualifier) && qualifier.Classification is ExpressionClassification.Namespace)
               && model.Expressions.TryGetValue(access.Identity, out var fact) && fact.Classification is ExpressionClassification.Variable
                ? fact.Binding
                : null;

        private VBType? TypeOf(ExpressionNode expression) => model.Expressions.TryGetValue(expression.Identity, out var fact) ? fact.DeclaredType : null;

        // an array, or a Variant that may hold one, has elements to write; an object's default member is the object's to write.
        private bool HoldsElements(ExpressionNode expression) => TypeOf(expression) is null or VBArrayType or VBVariantType;

        private bool IsUserDefined(ExpressionNode expression) => TypeOf(expression) is VBUserDefinedType;

        private bool OutlivesTheActivation(SemanticId variable)
        {
            if (variable == model.Procedure)
            {
                return true;
            }

            return SymbolOf(variable) switch
            {
                // the elements of a ParamArray are the caller's variables (MS-VBAL §5.3.1.11).
                ParamArrayParameterSymbol => true,
                VBParameterSymbol parameter => parameter.ParameterKind is ParameterKind.ImplicitByRef or ParameterKind.ExplicitByRef,
                VBLocalVariableSymbol local => local.IsStatic,
                // a field, a global, or what is not known: its value is someone else's to read.
                _ => true,
            };
        }

        private Symbol? SymbolOf(SemanticId id) => FlowSymbols.SymbolOf(scopes, id);
    }
}
