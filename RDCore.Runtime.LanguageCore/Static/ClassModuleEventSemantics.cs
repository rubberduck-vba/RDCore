using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Directives;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Immutable;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.2.4.3, §5.2.3.1.2, §5.3.1.8
// an event name has no underscore because an underscore ends the variable's name in a handler's name.
public static class ClassModuleEventSemantics
{
    public static ImmutableArray<VBCompileErrorInfo> Evaluate(VBClassModuleSymbol module, ISymbolResolver? resolver = null)
    {
        var errors = ImmutableArray.CreateBuilder<VBCompileErrorInfo>();

        CheckEvents(module, errors);

        // MS-VBAL §5.2.3.1.2 constrains the WithEvents variables the code declares. A form's designer declares its controls, of any control class, one with
        // no events (a Line, a Shape) included.
        foreach (var variable in module.WithEventsVariables.Where(variable => !variable.GetProperty(SymbolProperties.DesignerControl)))
        {
            CheckWithEventsType(module, variable, resolver, errors);
        }

        return errors.ToImmutable();
    }

    private static SourceLocation LocationOf(VBTypeMemberSymbol member) => new(member.ParentUri, member.SelectionRange);

    private static void CheckEvents(VBClassModuleSymbol module, ImmutableArray<VBCompileErrorInfo>.Builder errors)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var declared in module.Events)
        {
            if (declared.Name.Contains('_'))
            {
                errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.InvalidEventName, LocationOf(declared),
                    $"The name of event '{declared.Name}' contains an underscore (MS-VBAL §5.2.4.3)."));
            }

            if (!seen.Add(declared.Name))
            {
                errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.DuplicateDeclaration, LocationOf(declared),
                    $"Event '{declared.Name}' is declared more than once in this class module (MS-VBAL §5.2.4.3)."));
            }
        }
    }

    private static void CheckWithEventsType(
        VBClassModuleSymbol module, VBTypeMemberSymbol variable, ISymbolResolver? resolver, ImmutableArray<VBCompileErrorInfo>.Builder errors)
    {
        var type = variable.ResolvedType;
        if (type is VBUnknownType)
        {
            return;
        }

        if (type is not VBClassType declared)
        {
            errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.InvalidWithEventsType, LocationOf(variable),
                $"'{variable.Name}' is declared As {type.Name}, which is not a specific class (MS-VBAL §5.2.3.1.2)."));
            return;
        }

        var source = (resolver is null ? null : VBProjectSymbol.ResolveClass(resolver, declared.Symbol)) ?? declared.Symbol;

        // a Uri's fragment is where a symbol's identity lives, and Uri equality ignores it.
        if (source.Uri.AbsoluteUri == module.Uri.AbsoluteUri)
        {
            errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.InvalidWithEventsType, LocationOf(variable),
                $"'{variable.Name}' is declared As {source.Name}, the class of the module that contains it (MS-VBAL §5.2.3.1.2)."));
            return;
        }

        if (!source.Events.Any())
        {
            errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.InvalidWithEventsType, LocationOf(variable),
                $"'{variable.Name}' is declared As {source.Name}, which has no events (MS-VBAL §5.2.3.1.2)."));
        }
    }

    // MS-VBAL §5.3.1.8: the handlers that do not match their event, of those `isRefused` says the engines refuse. One with nothing in it is compiled, and never
    // called (Excel and VB6): the static pass says it is dead code (DeclarationRole.UnmatchedEventHandler).
    internal static ImmutableArray<VBCompileErrorInfo> CheckHandlers(
        VBClassModuleSymbol module, ISymbolResolver resolver, FormDescriptor? designer, Func<VBTypeMemberSymbol, bool> isRefused)
        => [.. HandlersIn(module, resolver, designer)
            .Where(handler => handler.Mismatch is not null && isRefused(handler.Procedure))
            .Select(handler => VBCompileErrorInfo.For(VBCompileErrorId.InvalidEventHandler, LocationOf(handler.Procedure),
                $"'{handler.Procedure.Name}' handles event '{handler.Handled.Name}' of '{handler.Source.Name}', and {handler.Mismatch} (MS-VBAL §5.3.1.8)."))];

    // a procedure named for an event of a WithEvents variable, of a form's control or of the form itself. Source: what its name begins with; Declaring: the
    // class whose handlers they are; Mismatch: why the event does not call it, null when it does.
    internal readonly record struct NamedHandler(
        VBTypeMemberSymbol Procedure, Symbol Source, VBEventMemberSymbol Handled, VBClassModuleSymbol Declaring, string? Mismatch);

    // isDead: where the branches of the module that are not compiled are (MS-VBAL §3.4), a variable or a procedure that is only in them is none; null
    // reads every declaration.
    internal static IEnumerable<NamedHandler> HandlersIn(
        VBClassModuleSymbol module, ISymbolResolver resolver, FormDescriptor? designer, Func<SourceLocation, bool>? isDead = null)
    {
        var variables = Compiled(module.WithEventsVariables, isDead);
        var members = Compiled(module.Members, isDead);
        // a UserForm's control raises the events of the extender it is wrapped in too (Enter, Exit, BeforeUpdate, AfterUpdate)
        var extender = designer is null ? null : FormClasses.ExtenderOf(designer, resolver, module.Uri);
        foreach (var variable in variables)
        {
            // the events of a control array are those of its controls' class, each given the control's index first
            var array = FormControlArray.ElementOf(variable.ResolvedType);
            if ((array ?? variable.ResolvedType) is not VBClassType declared)
            {
                continue;
            }

            // a Uri's fragment is where a symbol's identity lives, and Uri equality ignores it.
            var source = VBProjectSymbol.ResolveClass(resolver, declared.Symbol) ?? declared.Symbol;
            if (source.Uri.AbsoluteUri == module.Uri.AbsoluteUri)
            {
                continue;
            }

            var isControl = variable.GetProperty(SymbolProperties.DesignerControl);
            foreach (var handled in FormControlExtender.EventsOf(variable, source, extender))
            {
                var byCount = IsComparedByCount(source) && (isControl || IsAMouseOrKeyEvent(handled));
                var required = array is not null ? MemberRoles.WithIndex(handled) : handled.Parameters;
                foreach (var candidate in NamedFor(members, variable.Name, handled))
                {
                    yield return new(candidate, variable, handled, source, Mismatch(candidate, required, byCount));
                }
            }
        }

        // a form handles its own events by procedures named for the class its designer hosts, whatever its name: UserForm_EventName for the events of the
        // Microsoft Forms UserForm and of the VBA form object (FormObject), Form_EventName for those of a Visual Basic 6.0 Form.
        if (designer is null || FormClasses.HandlerPrefixOf(designer) is not { } prefix)
        {
            yield break;
        }

        foreach (var form in FormClasses.Of(designer, resolver, module.Uri, module.WorkspaceRoot))
        {
            foreach (var handled in form.Events)
            {
                foreach (var candidate in NamedFor(members, prefix, handled))
                {
                    yield return new(candidate, form, handled, form, Mismatch(candidate, handled.Parameters));
                }
            }
        }
    }

    private static IEnumerable<VBTypeMemberSymbol> Compiled(IEnumerable<VBTypeMemberSymbol> members, Func<SourceLocation, bool>? isDead)
        => isDead is null ? members : [.. members.Select(member => member.LiveDeclaration(isDead)).OfType<VBTypeMemberSymbol>()];

    private static IEnumerable<VBTypeMemberSymbol> NamedFor(IEnumerable<VBTypeMemberSymbol> members, string prefix, VBEventMemberSymbol handled)
        => members.Where(member => IsProcedure(member)
            && string.Equals(member.Name, $"{prefix}_{handled.Name}", StringComparison.OrdinalIgnoreCase));

    // the procedure of a class that an event raised by the object of a WithEvents variable calls: the one the check binds to it, by the same comparison.
    internal static VBProcedureMemberSymbol? HandlerOf(
        VBClassModuleSymbol type, VBTypeMemberSymbol variable, VBEventMemberSymbol raised, ISymbolResolver resolver)
    {
        if (type.FindEventHandler(variable, raised) is not { } handler)
        {
            return null;
        }

        var source = variable.ResolvedType is VBClassType declared ? VBProjectSymbol.ResolveClass(resolver, declared.Symbol) ?? declared.Symbol : null;
        var handled = source?.FindEvent(raised.Name) ?? raised;
        return Matches(handler, handled.Parameters, source is not null && IsComparedByCount(source) && IsAMouseOrKeyEvent(handled)) ? handler : null;
    }

    // the call of a form's code that an event makes: the name of the event procedure, and what its parameters are compared with (Matches). What runs a form's
    // handlers and what looks for them in the editor both ask here.
    internal readonly record struct FormEventCall(string Name, ImmutableArray<VBParameterSymbol> Required, bool ByCount)
    {
        // the procedure the event calls, among the members of the form's code: the first of the event procedure's name, when it matches the event, as the static
        // check compares them. An event calls no other, as the hint RDC00407 says.
        public VBProcedureMemberSymbol? In(IEnumerable<VBTypeMemberSymbol> members)
        {
            var name = Name;
            return members.OfType<VBProcedureMemberSymbol>().FirstOrDefault(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase)) is { } handler
                && Matches(handler, Required, ByCount) ? handler : null;
        }
    }

    // an event of a control: the controls of a control array share one handler, which is given the index of the control that raised it first.
    internal static FormEventCall CallOf(string control, VBClassModuleSymbol controlClass, VBEventMemberSymbol raised, bool isArray)
        => new($"{control}_{raised.Name}", isArray ? MemberRoles.WithIndex(raised) : raised.Parameters, IsComparedByCount(controlClass));

    // an event of the form itself, whose handlers are named after its class (Form_Load, UserForm_Click).
    internal static FormEventCall CallOf(string prefix, string name, ImmutableArray<VBParameterSymbol> required) => new($"{prefix}_{name}", required, ByCount: false);

    // VB6 declares the mouse and key events of another library's control otherwise than its type library describes them (a ListView's positions are Singles,
    // passed by reference), and nothing here knows how: only the number of parameters is compared. Any event of such a control on a form is, and the mouse
    // and key events of a WithEvents variable of its class.
    internal static bool IsComparedByCount(VBClassModuleSymbol source)
        => SymbolProperties.IsOfALibraryProject(source)
            && source.GetProperty(SymbolProperties.Library)?.ToUpperInvariant() is not ("VB" or "MSFORMS" or "RDFORMS");

    // as the type library of a control describes one: two Integers first, the button or the key and the shift state, and a parameter passed by value. The
    // button of Excel's Chart is a Long.
    internal static bool IsAMouseOrKeyEvent(VBEventMemberSymbol handled)
        => handled.Parameters is [{ ResolvedType: VBIntegerType }, { ResolvedType: VBIntegerType }, ..]
            && handled.Parameters.Any(parameter => parameter.ParameterKind is ParameterKind.ExplicitByVal or ParameterKind.ImplicitByVal);

    // whether a procedure has nothing in it, which is what the engines leave unchecked: no statement and no declaration of the code compiled, and no comment on
    // a line of its own between its header and its End.
    internal static bool IsEmptyHandler(MemberDeclarationNode declaration, IEnumerable<SyntaxNode> trivia, StaticSemanticsOptions options)
    {
        if (declaration.Children.Any(child => child is not (ParameterDeclarationNode or AsTypeExpressionNode or AttributeDirectiveNode)
            && !options.IsDeadAt(child.SourceLocation)))
        {
            return false;
        }

        var (uri, range) = (declaration.SourceLocation.Uri, declaration.SourceLocation.Range);
        var header = (declaration.ParameterListRange?.End ?? declaration.NameRange?.End ?? range.Start).Line;
        var end = declaration.EndRange?.Start ?? range.End;
        return !trivia.OfType<CommentTriviaNode>().Any(comment => comment.SourceLocation.Uri == uri
            && comment.SourceLocation.Range.Start.Line > header && comment.SourceLocation.Range.Start < end
            && !options.IsDeadAt(comment.SourceLocation));
    }

    // MS-VBAL §5.3.1.8
    internal static bool Matches(VBTypeMemberSymbol candidate, ImmutableArray<VBParameterSymbol> required, bool byCount = false)
        => Mismatch(candidate, required, byCount) is null;

    private static string? Mismatch(VBTypeMemberSymbol candidate, ImmutableArray<VBParameterSymbol> required, bool byCount = false)
    {
        if (!IsSubroutine(candidate))
        {
            return "an event handler must be a subroutine";
        }

        var declared = MemberParameters.WithoutMe(MemberParameters.Of(candidate));
        var reason = byCount && declared.Length == MemberParameters.WithoutMe(required).Length ? null : ParameterLists.Incompatibility(declared, required);
        if (reason is null && declared.FirstOrDefault(parameter => parameter.IsOptional) is { } optional)
        {
            reason = $"parameter {declared.IndexOf(optional) + 1} is Optional";
        }

        return reason is null ? null : $"its parameter list is not compatible with the event's: {reason}";
    }

    private static bool IsProcedure(VBTypeMemberSymbol member) => member is VBProcedureMemberSymbol or VBFunctionMemberSymbol;

    // Property Let and Property Set derive from the subroutine's symbol, but are not subroutines.
    private static bool IsSubroutine(VBTypeMemberSymbol member)
        => member is VBProcedureMemberSymbol and not (VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol);

}
