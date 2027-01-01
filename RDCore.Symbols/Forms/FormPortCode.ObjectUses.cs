using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Directives;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Semantics;

namespace RDCore.Symbols;

// what the code does with a control or a variable it names alone: an object is read for its default member's value only where a value is asked for
// (MS-VBAL §5.5.1.2.13). The port writes the value's own member only there.
internal sealed partial class FormPortCode
{
    private enum ObjectUse
    {
        // what gets the object is not known to read its value, and may.
        Unknown,

        // the object itself is given, tested or kept.
        Object,

        Value,
    }

    // used is the whole expression that is the object. A place that is not listed is not known.
    private ObjectUse UseOf(SyntaxNode used) => _parents[used] switch
    {
        MemberAccessExpressionNode or DictionaryAccessExpressionNode or ArrayExpressionNode or TypeOfIsExpressionNode or WithStatementNode or ForEachStatementNode => ObjectUse.Object,
        VBBinaryOperatorExpressionNode { Token: var token } when string.Equals(token, Tokens.CompareIsOp, StringComparison.OrdinalIgnoreCase) => ObjectUse.Object,

        // parentheses are an operator: they read the value, whatever it is given to (MS-VBAL §5.6.6).
        VBOperatorExpression => ObjectUse.Value,
        AssignmentStatementNode { Kind: AssignmentKind.Set } => ObjectUse.Object,
        AssignmentStatementNode let => ReferenceEquals(let.Target, used) ? ObjectUse.Value : UseByALet(let),
        CallStatementNode { Callee: var callee } when ReferenceEquals(callee, used) => ObjectUse.Object,
        CallStatementNode or IndexExpressionNode or NamedArgumentNode or KeywordStatementNode { Token: Tokens.RaiseEvent } => UseOfAnArgument((ExpressionNode)used),

        // a condition, a selector, a bound, or what is printed.
        IfBlockStatementNode or ElseIfBlockStatementNode or InlineIfStatementNode or DebugAssertStatementNode
            or DoWhileLoopStatementNode or DoUntilLoopStatementNode or DoLoopWhileStatementNode or DoLoopUntilStatementNode or WhileWendStatementNode
            or SelectCaseStatementNode or CaseRangeClauseNode or ForStatementNode or RedimDimensionNode
            or PrintOutputItemNode or PrintSpcClauseNode or PrintTabClauseNode or MidStatementNode or ErrorStatementNode => ObjectUse.Value,
        _ => ObjectUse.Unknown,
    };

    // MS-VBAL §5.4.3.8: a Let takes the value, but where MS-VBA gives the object itself: to a property whose Property Let takes an object or a Variant, and to
    // a member that is found as the code runs (RD-VBAL §5.4.3.8). A control of the form's library keeps no object: its Value and its List take the value.
    private ObjectUse UseByALet(AssignmentStatementNode let)
    {
        // h!k is h("k").
        var (target, isIndexed) = let.Target switch
        {
            IndexExpressionNode index => (index.Callee, true),
            DictionaryAccessExpressionNode keyed when ReceiverOf(keyed) is { } owner => (owner, true),
            _ => (let.Target, false),
        };

        // Me!Text1 and Me("Text1") are the control.
        if (isIndexed && IsTheForm(target))
        {
            return ObjectUse.Value;
        }

        return _facts.Value(target) switch
        {
            null or { Classification: ExpressionClassification.UnboundMember or ExpressionClassification.Unknown } => ObjectUse.Unknown,

            // the name of a Property Get in its own code is its result.
            { LetValueType: { } taken } when !IsTheResultOfItsProcedure(target) => UseByAPropertyLet(SymbolOf(target), taken),
            { DeclaredType: VBArrayType { ItemType: var element } } when isIndexed => UseByWhatHolds(element, isIndexed: false),
            { DeclaredType: var held } => UseByWhatHolds(held, isIndexed),
        };
    }

    // a target that holds an object is assigned through the object's default member (RD-VBAL §5.4.3.8), given the arguments of an indexed one: h("k") = list is
    // h.Item("k") = list. Which member it is, an Object and the object in a Variant say as the code runs.
    private ObjectUse UseByWhatHolds(VBType? held, bool isIndexed) => held switch
    {
        null or VBObjectType or VBUnknownType => ObjectUse.Unknown,
        VBVariantType => isIndexed ? ObjectUse.Unknown : ObjectUse.Value,
        VBClassType type => PropertyBinding.Bind(CurrentTypes.Of(_context.Resolver, type)?.DefaultAccessors ?? [], PropertyUse.LetTarget)
            is VBPropertyLetMemberSymbol { Parameters: [.., var value] } property ? UseByAPropertyLet(property, value.ResolvedType) : ObjectUse.Unknown,
        _ => ObjectUse.Value,
    };

    private ObjectUse UseByAPropertyLet(Symbol? property, VBType taken) => taken switch
    {
        VBClassType or VBObjectType => ObjectUse.Object,
        VBVariantType when property is null || !(IsOfLibrary(property) || StoresAValue(property)) => ObjectUse.Unknown,
        _ => ObjectUse.Value,
    };

    // the properties of other libraries that are known to keep the value of an object they are given, and not the object.
    private bool StoresAValue(Symbol property)
        => _described[property.SemanticId].Any(each => (each.Class.GetProperty(SymbolProperties.Library), each.Class.Name) is ("Excel", "Range") or ("Scripting", "Dictionary"));

    private bool IsTheResultOfItsProcedure(ExpressionNode target)
        => target is SimpleNameExpressionNode name && ProcedureOf(name) is { MemberKind: MemberKind.Function or MemberKind.PropertyGet } procedure
            && string.Equals(procedure.Name, name.IdentifierName, StringComparison.OrdinalIgnoreCase);

    private ObjectUse UseOfAnArgument(ExpressionNode argument)
    {
        var (callee, parameter) = ParameterGiven(argument);
        if (callee is null)
        {
            return ObjectUse.Unknown;
        }

        // the subscript of an array, and the name or the index of a control of the form.
        if (parameter is null)
        {
            return IsControls(callee) || SymbolOf(callee) is ITypedSymbol { ResolvedType: VBArrayType }
                ? ObjectUse.Value
                : ObjectUse.Unknown;
        }

        if (parameter.ResolvedType is VBObjectType or VBClassType)
        {
            return ObjectUse.Object;
        }

        var procedure = SymbolOf(callee)!;
        return ObjectGivenToTheLibrary.IsReadForItsValue(procedure, parameter) switch
        {
            true => ObjectUse.Value,

            // not written as the value: an IIf takes a variable that holds Nothing, whose value is an error.
            false => !ObjectGivenToTheLibrary.GivesBackItsArgument(procedure) || UseOf(CallOf(argument)) == ObjectUse.Object ? ObjectUse.Object : ObjectUse.Unknown,

            // what AddItem takes is data.
            null when IsOfLibrary(procedure) => ObjectUse.Value,
            null => MayBeReadForItsValue(parameter) ? ObjectUse.Unknown : ObjectUse.Object,
        };
    }

    private SyntaxNode CallOf(ExpressionNode argument) => _parents[argument] is NamedArgumentNode named ? _parents[named] : _parents[argument];

    // whether the code of the procedure may read the value of an object given to its parameter. The procedure that runs is not known for an event, nor for a
    // member of a class that another one implements; an item of a ParamArray is read through the variable of a loop.
    private bool MayBeReadForItsValue(VBParameterSymbol parameter)
    {
        var module = NameOccurrences.ModuleOf(parameter.Uri).AbsoluteUri;
        if (parameter is ParamArrayParameterSymbol || NameOccurrences.SymbolOf(_context, new SemanticId(parameter.ParentUri)) is null or VBEventMemberSymbol
            || _project.Readers.Value.FirstOrDefault(reader => reader._module.Module.AbsoluteUri == module) is not { } declaring || declaring.IsImplemented())
        {
            return true;
        }

        // a procedure that calls itself gives the parameter nothing else.
        if (!declaring._followed.Add(parameter.SemanticId))
        {
            return false;
        }

        try
        {
            return declaring._names.Value[parameter.Name].Any(name => !declaring.IsMemberName(name) && declaring._bindings.Value(name) == parameter.SemanticId
                && declaring.UseOf(name) != ObjectUse.Object);
        }
        finally
        {
            declaring._followed.Remove(parameter.SemanticId);
        }
    }

    private bool IsImplemented()
        => NameOccurrences.SymbolOf(_context, new SemanticId(_module.Module)) is VBClassModuleSymbol type
            && _project.Readers.Value.Any(reader => reader._module.Syntax.Children.OfType<ImplementsDirectiveNode>().Any(implemented
                => implemented.NameExpression is ExpressionNode name && TypeNameOf(name) is var (named, _)
                    && string.Equals(named, type.Name, StringComparison.OrdinalIgnoreCase)));

    // the parameters whose uses are being looked at.
    private readonly HashSet<SemanticId> _followed = [];
}
