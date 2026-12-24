using RDCore.SDK.Model;
using RDCore.SDK.Semantics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using System.Collections.Immutable;
using RDCore.SDK;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.3.1.11
// a ParamArray holds values the call collected, not a caller's variable: there is nothing for a reference parameter to be a second name for.
public static class ParamArrayStaticSemantics
{
    public static VBCompileErrorInfo? ArgumentsError(
        StaticEvaluationContext context, VBTypeMemberSymbol member, ImmutableArray<VBParameterSymbol> parameters, IEnumerable<ExpressionNode> arguments)
    {
        // a library project's members, and a Declare's, are implemented outside the session: they take a ParamArray as what it is. A referenced source
        // project's are VBA code (MS-VBAL §4.1), as the project's own are.
        if (member is VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol
            || member.GetProperty(SymbolProperties.ExternalTarget) is not null || SymbolProperties.IsOfALibraryProject(member))
        {
            return null;
        }

        var own = MemberParameters.WithoutMe(parameters);
        var position = 0;
        foreach (var argument in arguments)
        {
            VBParameterSymbol? parameter;
            ExpressionNode value;
            if (argument is NamedArgumentNode named)
            {
                parameter = own.FirstOrDefault(candidate => string.Equals(candidate.Name, named.Name, StringComparison.OrdinalIgnoreCase));
                value = named.Value;
            }
            else
            {
                parameter = position < own.Length ? own[position] : null;
                value = argument;
                if (parameter is not ParamArrayParameterSymbol)
                {
                    position++;
                }
            }

            if (parameter is null or ParamArrayParameterSymbol
                || parameter.ParameterKind is not (ParameterKind.ImplicitByRef or ParameterKind.ExplicitByRef)
                || Unparenthesized(value) is not SimpleNameExpressionNode name
                || context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol is not ParamArrayParameterSymbol paramArray)
            {
                continue;
            }

            return VBCompileErrorInfo.For(VBCompileErrorId.InvalidParamArrayUse, value.SourceLocation,
                string.Format(Exceptions.VBCompileError_InvalidParamArrayUse_ByRef_Verbose, paramArray.Name, parameter.Name));
        }

        return null;
    }

    // a member of an object bound late: its parameters are not known, and MS-VBA refuses a ParamArray written as an argument of it all the same, whatever
    // the object is (observed in Excel). In parentheses it is a value, which it takes.
    public static VBCompileErrorInfo? LateBoundArgumentsError(StaticEvaluationContext context, ExpressionNode callee, IEnumerable<ExpressionNode> arguments)
    {
        if (!ObjectVariableArgumentStaticSemantics.IsCalledLate(context, callee))
        {
            return null;
        }

        foreach (var argument in arguments)
        {
            var value = argument is NamedArgumentNode named ? named.Value : argument;
            if (value is SimpleNameExpressionNode name
                && context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol is ParamArrayParameterSymbol paramArray)
            {
                return VBCompileErrorInfo.For(VBCompileErrorId.InvalidParamArrayUse, value.SourceLocation,
                    string.Format(Exceptions.VBCompileError_InvalidParamArrayUse_LateBound_Verbose, paramArray.Name));
            }
        }

        return null;
    }

    // `ReDim p(5)`, `ReDim Preserve p(5)`, `Erase p`: a ParamArray has the dimensions of the arguments the call collected, which MS-VBA refuses to change
    // ("Invalid ParamArray use", observed in Excel), where another array assigned to it runs (MS-VBAL §5.3.1.5: a resizable array).
    public static VBCompileErrorInfo? DimensionsError(StaticEvaluationContext context, ExpressionNode target, string statement)
        => target is SimpleNameExpressionNode name
            && context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol is ParamArrayParameterSymbol paramArray
            ? VBCompileErrorInfo.For(VBCompileErrorId.InvalidParamArrayUse, target.SourceLocation,
                string.Format(Exceptions.VBCompileError_InvalidParamArrayUse_Dimensions_Verbose, statement, paramArray.Name))
            : null;

    // `(p)` is `p` let-coerced (MS-VBAL §5.6.6), which MS-VBA refuses all the same.
    private static ExpressionNode Unparenthesized(ExpressionNode expression)
    {
        while (expression is VBUnaryOperatorExpressionNode { Token: OperatorSymbolNames.UnaryLetCoerceOp } parenthesized)
        {
            expression = parenthesized.Operand;
        }

        return expression;
    }
}
