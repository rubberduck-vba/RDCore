using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using System.Collections.Immutable;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a late-bound call of a member of an object (MS-VBAL §5.6.12): one of an object variable of the activation declared As Object.
// The member is the one of its name the object's class has, found when the call is made as the interpreter finds it (RuntimeExpressionEvaluator
// .InvocableMemberOf, CompiledActivation.InvokedOf). The call is compiled for the shape of the first member of that name a class of the workspace has, and
// is made when the member found takes it (CompiledActivation.Takes); an object of any other class is the interpreter's.
internal sealed partial class ProcedureAnalysis
{
    // the call, made as MemberCallWith makes the call of a member bound early: the arguments evaluated before the member is found, as MS-VBA evaluates
    // them before it raises 91 or 438 (observed in Excel). Not when an argument is named (the member found may name its parameters otherwise) or left out
    // (it may declare another default), nor when the shape gives a ParamArray or an object. Each argument is given as its parameter takes it with no
    // coercion that can raise an error (CoercesWithoutError): compiled code coerces it before it finds the member, and the member found coerces it after.
    private CallStep? LateBoundCallOf(BoundMember call, int result, int offset, CallUse use, ScalarKind? resultKind)
    {
        if (call is not { Owner: BoundVariable variable } || ObjectSlotOf(variable, receiver: true) is not { } receiver
            || ResolvedLateBound(call) is not { Member: { } member } resolved || !CalledAs(member, use))
        {
            return null;
        }

        return MemberCallWith(resolved, result, offset, use, resultKind, receiver);
    }

    // the call with the member it is compiled for and its arguments bound for it, as a call bound early has them, which a call inside an argument is found
    // in (CallsInside); none when compiled code leaves it to the interpreter.
    private BoundMember? ResolvedLateBound(BoundMember call)
    {
        if (LateBoundMemberOf(call.Access.Member.IdentifierName) is not { } member
            || RuntimeProcedureInvoker.GetParameters(member) is not [{ Name: Tokens.Me }, .. var parameters]
            || call.Arguments?.Arguments.Any(argument => argument is NamedArgumentNode) == true
            || (call.Arguments is { } index ? BoundArgumentsOf(member, index) : parameters.Length == 0 ? ImmutableArray<BoundArgument>.Empty : null)
                is not { } arguments
            || !arguments.All(CoercesWithoutError) || !EvaluatedInOrder(arguments))
        {
            return null;
        }

        return call with { Member = member, BoundArguments = arguments };
    }

    // whether compiled code evaluates the arguments as MS-VBA evaluates those of a late-bound call: left to right, the first error ending it (observed in
    // Excel). Compiled code makes the calls among them first and evaluates the rest right to left (ArgumentOrder), which is the same order when no more
    // than one argument evaluates more than a variable or a literal, and one that calls follows only literals.
    private static bool EvaluatedInOrder(ImmutableArray<BoundArgument> arguments)
    {
        var evaluated = -1;
        for (var i = 0; i < arguments.Length; i++)
        {
            if (arguments[i].Value is not (BoundVariable or BoundLiteral))
            {
                if (evaluated >= 0)
                {
                    return false;
                }

                evaluated = i;
            }
        }

        return evaluated < 0 || !ArgumentOrder.ContainsCall(arguments[evaluated].Value!)
            || arguments.Take(evaluated).All(static argument => argument.Value is BoundLiteral);
    }

    // a variable named bare given by reference when it is of the parameter's very type (a late-bound call is not refused before the program runs for
    // another), or a value given to a Variant, to a parameter of its own type, or of a whole number it widens to (Widens). Nothing else of an object.
    private bool CoercesWithoutError(BoundArgument argument)
    {
        var taken = argument.Parameter.ResolvedType;
        return argument is { Value: { } value, Elements.IsDefaultOrEmpty: true } && !IsObjectType(taken)
            && DeclaredTypeOf(value) is { } given && argument.Passing switch
            {
                ArgumentPassing.Reference => argument.Value is BoundVariable && Equals(given, taken),
                ArgumentPassing.Value => taken is VBVariantType || Equals(given, taken)
                    || ScalarKinds.Of(given) is { } from && ScalarKinds.Of(taken) is { } to && Widens(from, to),
                _ => false,
            };
    }

    // the first Sub, Function or Property Get of its name a class of the workspace has, as code of the procedure's project sees the class (MS-VBAL §5.3.1.1).
    private VBTypeMemberSymbol? LateBoundMemberOf(string name)
    {
        var context = new RuntimeEvaluationContext(_procedure.Uri);
        return _session.Symbols.Scopes.Global.Declarations.OfType<VBClassModuleSymbol>()
            .Where(classModule => !SymbolProperties.IsOfALibraryProject(classModule) && !LateBinding.IsLateBound(classModule))
            .Select(classModule => RuntimeExpressionEvaluator.InvocableMemberOf(_session, context, classModule, name))
            .FirstOrDefault(member => member is VBProcedureMemberSymbol or VBFunctionMemberSymbol or VBPropertyGetMemberSymbol && IsWorkspaceProcedure(member));
    }
}
