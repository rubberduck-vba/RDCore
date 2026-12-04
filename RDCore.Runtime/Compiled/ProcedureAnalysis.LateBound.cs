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
    // the call, made as MemberCallWith makes the call of a member bound early. Not when an argument is named (the member found may name its parameters
    // otherwise) or left out (it may declare another default), nor when the shape gives a ParamArray or an object. Each argument is one whose evaluation
    // raises nothing (RaisesNothing): compiled code evaluates the arguments before it finds the member, as MS-VBA does, and the interpreter raises 91 or
    // 438 before it evaluates them, so an argument that raises an error on Nothing would raise another error in each.
    private CallStep? LateBoundCallOf(BoundMember call, int result, int offset, CallUse use, ScalarKind? resultKind)
    {
        if (call is not { Owner: BoundVariable variable } || ObjectSlotOf(variable, receiver: true) is not { } receiver
            || LateBoundMemberOf(call.Access.Member.IdentifierName) is not { } member || !CalledAs(member, use)
            || RuntimeProcedureInvoker.GetParameters(member) is not [{ Name: Tokens.Me }, .. var parameters]
            || call.Arguments?.Arguments.Any(argument => argument is NamedArgumentNode) == true
            || (call.Arguments is { } index ? BoundArgumentsOf(member, index) : parameters.Length == 0 ? ImmutableArray<BoundArgument>.Empty : null)
                is not { } arguments
            || !arguments.All(RaisesNothing))
        {
            return null;
        }

        return MemberCallWith(call with { Member = member, BoundArguments = arguments }, result, offset, use, resultKind, receiver);
    }

    // a variable named bare or a literal, given by reference when it is of the parameter's very type (a late-bound call is not refused before the program
    // runs for another), or by value to a Variant, to a parameter of its own type, or of a whole number it widens to (Widens). Nothing else of an object.
    private bool RaisesNothing(BoundArgument argument)
    {
        var taken = argument.Parameter.ResolvedType;
        return argument is { Value: BoundVariable or BoundLiteral, Elements.IsDefaultOrEmpty: true } && !IsObjectType(taken)
            && DeclaredTypeOf(argument.Value) is { } given && argument.Passing switch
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
