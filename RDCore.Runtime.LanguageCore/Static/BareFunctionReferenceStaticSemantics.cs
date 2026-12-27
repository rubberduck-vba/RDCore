using RDCore.SDK.Model;
using RDCore.SDK.Semantics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Static.Abstract;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.6.2.1, §5.3.1.11
// A function or a Property Get named without an argument list, where its value is taken, is invoked with an empty argument list (MS-VBAL §5.6.2.1),
// which gives a parameter that is neither Optional nor a ParamArray nothing (§5.3.1.11): "Argument not optional" when it compiles, in any module (MS-VBA
// and VB6, observed for a function of the library). The name of a function or a Property Get in its own body is its result (§5.6.2.1).
// What names a procedure without taking its value is not checked here: the callee of a call, checked with its arguments; the target of an assignment
// and an element of an Erase statement (StatementOperandChecks); the operand of AddressOf; the type of a New or of a TypeOf; the name of a member, after
// its "." or "!"; a label, an event, and a variable a statement writes to.
internal static class BareFunctionReferenceStaticSemantics
{
    public static IEnumerable<VBCompileErrorInfo> Errors(StaticEvaluationContext context, StatementNode statement)
    {
        var notTaken = new HashSet<ExpressionNode>(NotTakenOperandsOf(statement), ReferenceEqualityComparer.Instance);
        var errors = new List<VBCompileErrorInfo>();
        foreach (var operand in statement.Inputs.OfType<ExpressionNode>())
        {
            Visit(context, operand, !notTaken.Contains(operand), errors);
        }

        // a ReDim's bounds are not operands of the statement, and are read all the same: only the name of a property with no value is looked for there.
        foreach (var bound in BoundsOf(statement))
        {
            Visit(context, bound, isTaken: true, errors, onlyOwnProperty: true);
        }

        return errors;
    }

    private static IEnumerable<ExpressionNode> BoundsOf(StatementNode statement) => statement is RedimDeclarationNode redim
        ? redim.Children.OfType<RedimBoundsNode>().SelectMany(bounds => bounds.Dimensions)
            .SelectMany(dimension => new[] { dimension.LowerBound, dimension.UpperBound }).OfType<ExpressionNode>()
        : [];

    // the operands of a statement that name what the statement does something to, rather than a value it takes.
    private static IEnumerable<ExpressionNode> NotTakenOperandsOf(StatementNode statement) => statement switch
    {
        AssignmentStatementNode assignment => [assignment.Target],
        CallStatementNode call => [call.Callee],
        ForStatementNode loop => new[] { loop.ControlExpression, loop.NextExpression }.OfType<ExpressionNode>(),
        ForEachStatementNode loop => new[] { loop.ControlExpression, loop.NextExpression }.OfType<ExpressionNode>(),
        MidStatementNode mid => [mid.Target],
        RedimDeclarationNode redim => [redim.Target],
        _ when statement.JumpTargets() is { IsEmpty: false } targets => targets,
        KeywordStatementNode { Token: Tokens.Erase } erase => erase.Inputs.OfType<ExpressionNode>(),
        KeywordStatementNode { Token: Tokens.RaiseEvent, Inputs: [ExpressionNode raised, ..] } => [raised],
        _ => StatementStaticSemanticsEvaluator.ReadIntoBy(statement),
    };

    private static void Visit(
        StaticEvaluationContext context, ExpressionNode expression, bool isTaken, List<VBCompileErrorInfo> errors, bool onlyOwnProperty = false)
    {
        // the callee of an index expression is not taken by itself: its value is read when the index expression's is.
        var read = expression is IndexExpressionNode indexed ? indexed.Callee : expression;
        if (isTaken && OwnPropertyReadError(context, read) is { } unreadable)
        {
            errors.Add(unreadable);
        }
        else if (isTaken && !onlyOwnProperty && expression is SimpleNameExpressionNode or MemberAccessExpressionNode && ErrorOf(context, expression) is { } error)
        {
            errors.Add(error);
        }

        switch (expression)
        {
            // the member is a name, and the object it is a member of is a value.
            case MemberAccessExpressionNode access:
                // MS-VBA compiles `Kind.KindA` in Property Let Kind where its own module declares the Enum Kind (recorded in Excel, of a class): the name
                // qualifies the Enum there rather than reading the property. A module's name, or another module's Enum, is refused.
                if (access.Owner is { } owner && !(OwnPropertyReadError(context, owner) is not null && NamesAnEnumOfTheModule(context, owner)))
                {
                    Visit(context, owner, isTaken: true, errors, onlyOwnProperty);
                }
                break;
            // so is the name after the "!" of a dictionary access (MS-VBAL §5.6.14), which is the String the default member is given.
            case DictionaryAccessExpressionNode dictionary:
                if (dictionary.Owner is { } dictionaryOwner)
                {
                    Visit(context, dictionaryOwner, isTaken: true, errors, onlyOwnProperty);
                }
                break;
            case IndexExpressionNode index:
                Visit(context, index.Callee, isTaken: false, errors, onlyOwnProperty);
                foreach (var argument in index.Arguments)
                {
                    Visit(context, argument, isTaken: true, errors, onlyOwnProperty);
                }
                break;
            case AddressOfExpressionNode addressOf:
                Visit(context, addressOf.Target, isTaken: false, errors, onlyOwnProperty);
                break;
            // the type a New or a TypeOf names is not evaluated.
            case NewExpressionNode:
                break;
            case TypeOfIsExpressionNode typeOf:
                Visit(context, typeOf.Operand, isTaken: true, errors, onlyOwnProperty);
                break;
            default:
                foreach (var operand in expression.Inputs.OfType<ExpressionNode>())
                {
                    Visit(context, operand, isTaken: true, errors, onlyOwnProperty);
                }
                break;
        }
    }

    // MS-VBAL §5.3.1.7: a property with no Property Get has no value to read. Inside its own Property Let or Property Set its name is the property, and
    // reading it is an invalid use of the property (MS-VBA, recorded in Excel).
    private static VBCompileErrorInfo? OwnPropertyReadError(StaticEvaluationContext context, ExpressionNode expression)
    {
        // a script reads the name as Empty: a module of a VBScript project, or a .vbs file of any project, and a class one declares.
        if (context.Language?.Id == SupportedLanguages.VBScript.Id
            || SupportedLanguages.VBScript.IsSourceFile(RDCoreDocument.FileOf(context.Scope.Uri.AbsolutePath)))
        {
            return null;
        }

        var name = expression switch
        {
            // a local or a parameter of the name is what the name is there.
            SimpleNameExpressionNode simple when context.Resolver.ResolveValue(simple, ScopeKind.Local, context.Scope.Uri).Symbol is IVBPropertyMemberSymbol
                => simple.IdentifierName,
            MemberAccessExpressionNode { Owner: not null } access => access.Member.IdentifierName,
            _ => null,
        };
        if (name is null)
        {
            return null;
        }

        var declared = context.Scope.SelfAndAncestors().SelectMany(scope => scope.DeclaredAs(name)).OfType<VBTypeMemberSymbol>().ToArray();
        var own = declared.FirstOrDefault(member => member is VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol
            && member.Uri.AbsoluteUri == context.Scope.Uri.AbsoluteUri);
        if (own is null || declared.Any(member => member is VBPropertyGetMemberSymbol && member.ParentUri.AbsoluteUri == own.ParentUri.AbsoluteUri))
        {
            return null;
        }

        // through Me a Private member is not found at all; another object, even of this class, is not the property the code is in.
        var isTheProperty = expression switch
        {
            MemberAccessExpressionNode { Owner: InstanceExpressionNode } => own.AccessModifier != AccessModifier.Private,
            MemberAccessExpressionNode { Owner: { } owner } => context.NamespaceOf(owner) is { } qualifier && qualifier.Uri.AbsoluteUri == own.ParentUri.AbsoluteUri,
            _ => true,
        };
        return isTheProperty ? VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfProperty, expression.SourceLocation, name) : null;
    }

    // the Enum's name written alone, or behind a module's: the caller has found it to be read as the property, and so a module written before it is the property's.
    private static bool NamesAnEnumOfTheModule(StaticEvaluationContext context, ExpressionNode expression)
    {
        var name = expression switch
        {
            SimpleNameExpressionNode simple => simple.IdentifierName,
            MemberAccessExpressionNode { Owner: not InstanceExpressionNode } access => access.Member.IdentifierName,
            _ => null,
        };
        return name is not null && context.Scope.Parent?.DeclaredAs(name).Any(declared => declared is VBEnumMemberSymbol) == true;
    }

    private static VBCompileErrorInfo? ErrorOf(StaticEvaluationContext context, ExpressionNode expression)
    {
        if (ObjectValueStaticSemantics.MemberOfCallee(context, expression) is not VBReturningMemberSymbol procedure
            || procedure is not (VBFunctionMemberSymbol or VBPropertyGetMemberSymbol)
            // a reserved name of the library written alone is a syntax error of its own (ReservedNameStaticSemantics.CheckSyntax), and the only one.
            || expression is SimpleNameExpressionNode name && ReservedNameStaticSemantics.IsReservedFunctionOfTheLibrary(name, procedure)
            || expression is SimpleNameExpressionNode && procedure.Uri.AbsoluteUri == context.Scope.Uri.AbsoluteUri)
        {
            return null;
        }

        return procedure.Parameters.FirstOrDefault(parameter => !parameter.IsImplicitMe
            && !parameter.IsOptional && parameter is not ParamArrayParameterSymbol) is { } required
            ? VBCompileErrorInfo.For(VBCompileErrorId.ArgumentNotOptional, expression.SourceLocation,
                string.Format(Exceptions.VBCompileError_NamedWithoutItsArguments_Verbose, procedure.Name, required.Name))
            : null;
    }
}
