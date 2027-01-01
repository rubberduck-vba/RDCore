using RDCore.Forms.Model;
using RDCore.Forms.Porting;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Immutable;
using StandardLibrary = RDCore.SDK.Runtime.StdLib.StandardLibrary;

namespace RDCore.Symbols;

// the Default and the Cancel of a button, which no button has in RDForms: the form names its default button and its cancel button. cmdOK.Default = True is
// Me.DefaultButtonName = "cmdOK", where the code shows which button of which form it is.
internal sealed partial class FormPortCode
{
    private const string ButtonClass = "CommandButton";

    // the form's property that holds the name of the button, by the button's own that says it is the one.
    private static readonly IReadOnlyDictionary<string, string> ButtonNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [Properties.Default.Name] = Properties.DefaultButtonName.Name,
        [Properties.Cancel.Name] = Properties.CancelButtonName.Name,
    };

    // a button of the form: what the code names the form by, null where that can be written once only, and an expression of the button's name.
    private readonly record struct FormsButton(string? Form, string Name);

    private FormCodeUse? ButtonUse(MemberAccessExpressionNode access)
    {
        var name = access.Member.IdentifierName;
        if (!ButtonNames.TryGetValue(name, out var held) || ReceiverOf(access) is not { } button || ArgumentsOf(access) is not null
            || !IsAButtonsMember(access) || !MayBeAButtonOfTheForm(button))
        {
            return null;
        }

        var found = ButtonOf(access, button);
        return found is { } known && ButtonEdits(access, known, held) is { } edits
            ? Use(access.Member, name, edits)
            : Use(access.Member, name, [], WarningOfAButton(name, held, button));
    }

    private FormCodeWarning WarningOfAButton(string name, string held, ExpressionNode button)
    {
        var isKnown = PlacedOf(button) != Placed.Unknown;
        var warning = new FormCodeWarning(FormCodeEffect.AnotherResult, "ButtonOfTheForm", name, held) { IsOfAnUnknownObject = !isKnown };
        return isKnown ? warning : OfAnObject(warning, button, isKnown: false);
    }

    // Microsoft Forms declares the two on the extender, which every control has.
    private bool IsAButtonsMember(MemberAccessExpressionNode access)
        => _bindings.Value(access) is not { } binding
            || _described[binding].Any(each => PortedClassOf(each.Class) is ButtonClass or FormsPortMap.ExtenderClass);

    private bool MayBeAButtonOfTheForm(ExpressionNode button)
        => PlacedOf(button) != Placed.Form && MayBeOfTheForm(button)
            && (NamedControl(button) is { } control ? control.Found.Any(IsAButton) : ClassOf(button) is null or ButtonClass);

    private bool IsAButton(FormControlDescriptor control)
        => control.Class is { Library: var library, Name: { } name } && PortedClassOf(library, name) == ButtonClass;

    // a control of the form that the code names: cmdOK, Me.cmdOK, Me!cmdOK, Controls("cmdOK") or cmd(1). Form is what is written before it, none where it is the
    // module's own, and IsHeld where that is the object of the With block At is in.
    private (IReadOnlyList<FormControlDescriptor> Found, ExpressionNode? Index, ExpressionNode? Form, bool IsHeld, ExpressionNode At)? NamedControl(
        ExpressionNode control)
    {
        var (named, index) = control is IndexExpressionNode { Arguments: [var at] } element ? (element.Callee, at) : (control, null);
        var text = index is not null && IsControls(named) && !IsAVariableOfControls(named) ? TextOf(index) : null;
        if (text is not null)
        {
            index = null;
        }
        else if (named is not DictionaryAccessExpressionNode
            && !(SymbolOf(named) is { } symbol && symbol.GetProperty(SymbolProperties.DesignerControl) && IsOfTheForm(symbol)))
        {
            return null;
        }

        (string? Name, ExpressionNode? Form, bool IsHeld) found = named switch
        {
            SimpleNameExpressionNode name when _isForm => (text ?? name.IdentifierName, null, false),
            MemberAccessExpressionNode access when PlacedOf(ReceiverOf(access)) == Placed.Form => (text ?? access.Member.IdentifierName, access.Owner, access.Owner is null),
            DictionaryAccessExpressionNode keyed when PlacedOf(ReceiverOf(keyed)) == Placed.Form => (keyed.Member.IdentifierName, keyed.Owner, keyed.Owner is null),
            _ => default,
        };
        return found.Name is not null && ControlsNamed(found.Name).ToList() is { Count: > 0 } controls
            ? (controls, index, found.Form, found.IsHeld, named) : null;
    }

    // the button that a member is of, where the code shows it: one the designer declares, or one that a variable of the form's module holds, which is only
    // ever given the form's own.
    private FormsButton? ButtonOf(MemberAccessExpressionNode access, ExpressionNode button)
    {
        // the block holds the button it was given: what names it may mean another one since.
        var held = access.Owner is null ? WithAround(access) : null;
        if (NamedControl(button) is not { } control)
        {
            return IsOnlyGiven(button, IsAButtonOfItsOwn)
                ? new(Tokens.Me, held is null ? $"{((SimpleNameExpressionNode)button).IdentifierName}.Name" : ".Name") : null;
        }

        if (!control.Found.All(IsAButton) || NameOf(control.Found, control.Index, isHeld: held is not null) is not { } name)
        {
            return null;
        }

        var around = control.IsHeld ? WithAround(control.At) : null;
        var isSelf = control.Form is null && !control.IsHeld;
        return held is null
            ? new(isSelf ? Tokens.Me : control.IsHeld ? string.Empty : FormNamed(control.Form, since: null), name)
            : (isSelf ? Tokens.Me : around is null ? FormNamed(control.Form, held) : FormNamed(around.WithExpression, around)) is { } form ? new(form, name) : null;
    }

    private WithStatementNode? WithAround(SyntaxNode node)
    {
        var within = node;
        while (_parents.TryGetValue(within, out var outer))
        {
            if (outer is WithStatementNode with && !ReferenceEquals(with.WithExpression, within))
            {
                return with;
            }

            within = outer;
        }

        return null;
    }

    // what names a form, and can be written again (IsTheSameAgain). since is the block that keeps the form it was given, in which a variable must still hold it:
    // a module's or an instance's may be given another by what the block calls, or by a Set of Module.name.
    private string? FormNamed(ExpressionNode? form, WithStatementNode? since) => form switch
    {
        InstanceExpressionNode => Tokens.Me,
        SimpleNameExpressionNode name when NameUse(name) is null && IsTheSameAgain(name) && (since is null || SymbolOf(name) is VBPredeclaredInstanceSymbol
            || SymbolOf(name) is not (VBModuleFieldVariableMemberSymbol or VBInstanceFieldVariableMemberSymbol)
            && OccurrencesOf(name.IdentifierName, since).All(use => _parents[use] is MemberAccessExpressionNode or DictionaryAccessExpressionNode or WithStatementNode))
            => name.IdentifierName,
        _ => null,
    };

    // the name of a button as RDForms' form has it: "cmdOK", or "cmd(1)" for an element of an array.
    private string? NameOf(IReadOnlyList<FormControlDescriptor> controls, ExpressionNode? index, bool isHeld)
    {
        var name = controls[0].Name;
        var isArray = controls.Any(control => control.Index is not null);
        return index switch
        {
            null => isArray ? null : $"\"{name}\"",
            _ when !isArray => null,
            LiteralExpressionNode literal when FormLengths.WholeOf(literal) is { } number => $"\"{name}({number})\"",
            SimpleNameExpressionNode variable when !isHeld && IsAVariable(SymbolOf(variable)) && NameUse(variable) is null
                => $"\"{name}(\" & {(IsWhole(variable) ? variable.IdentifierName : $"CInt({variable.IdentifierName})")} & \")\"",
            _ => null,
        };

        bool IsWhole(ExpressionNode variable) => (SymbolOf(variable) as ITypedSymbol)?.ResolvedType is VBByteType or VBIntegerType or VBLongType;
    }

    // a button of the form the code runs in, and not an element of an array, whose Name does not say which one it is. Another instance of the form, which the
    // form's own name gives, has other buttons.
    private bool IsAButtonOfItsOwn(ExpressionNode given)
    {
        if (given is LiteralExpressionNode { StaticValue: VBNothingValue } || IsOnlyGiven(given, IsAButtonOfItsOwn))
        {
            return true;
        }

        if (given is IndexExpressionNode { Callee: MemberAccessExpressionNode { Member.IdentifierName: var called } added, Arguments: [var progId, ..] }
            && string.Equals(called, AddMethod, StringComparison.OrdinalIgnoreCase) && ReceiverOf(added) is { } collection)
        {
            return IsControls(collection) && !IsAVariableOfControls(collection) && OwnerOf(collection) is null or InstanceExpressionNode
                && TextOf(progId) is { } text && _map.ProgIdOf(text) == ComponentClasses.CommandButton.TypeName;
        }

        return NamedControl(given) is { Index: null } control && control.Found.All(each => IsAButton(each) && each.Index is null)
            && (control.Form ?? (control.IsHeld ? WithObjectOf(control.At) : null)) is null or InstanceExpressionNode;
    }

    // what the code does with the property, done with the form's name of its button; none for what is neither a Let of it nor a read.
    private IReadOnlyList<FormCodeEdit>? ButtonEdits(MemberAccessExpressionNode access, FormsButton button, string held)
    {
        var (document, range) = (access.SourceLocation.Uri, access.SourceLocation.Range);
        // a form that the code names before the button stays as it is written, with what is rewritten in it.
        var owner = access.Owner is { } written && NamedControl(written) is { Form: { } form } ? form : null;
        var place = owner is null ? range : new SourceRange(owner.SourceLocation.Range.End, range.End);
        if (place.Start.Line != place.End.Line)
        {
            return null;
        }

        var target = owner is null ? $"{button.Form}.{held}" : $".{held}";
        if (_parents[access] is not AssignmentStatementNode let || !ReferenceEquals(let.Target, access))
        {
            var isACondition = _parents[access] switch
            {
                IfBlockStatementNode block => ReferenceEquals(block.ConditionExpression, access),
                ElseIfBlockStatementNode block => ReferenceEquals(block.ConditionExpression, access),
                InlineIfStatementNode inline => ReferenceEquals(inline.ConditionExpression, access),
                _ => false,
            };
            var (open, close) = isACondition ? ("", "") : ("(", ")");
            return owner is null ? [new(document, place, "", "", $"{open}{target} = {button.Name}{close}")]
                : [new(document, range, open, ""), new(document, place, "", "", $"{target} = {button.Name}{close}")];
        }

        if (let.Kind is not (AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet))
        {
            return null;
        }

        var (isTrue, given) = let.Value switch
        {
            LiteralExpressionNode { StaticValue: VBBooleanValue flag } => (flag.Value.StoredValue != 0, true),
            LiteralExpressionNode literal when FormLengths.WholeOf(literal) is { } number => (number != 0, true),
            _ => (false, false),
        };
        FormCodeEdit named = new(document, place, "", "", target);
        var value = let.Value.SourceLocation;
        if (isTrue)
        {
            return [named, new(value.Uri, value.Range, "", "", button.Name)];
        }

        // a button that is no longer the one leaves the form with none, and any other leaves the form's as it is.
        if (button.Form is null || ConditionalValue(ScopeOf(access)) is not { } choose)
        {
            return null;
        }

        var current = $"{button.Form}.{held}";
        var cleared = $"{choose}({current} = {button.Name}, \"\", {current})";
        if (given)
        {
            return [named, new(value.Uri, value.Range, "", "", cleared)];
        }

        var (converted, end) = _facts.Value(let.Value)?.DeclaredType is VBBooleanType ? ("", "") : ("CBool(", ")");
        return [named, new(value.Uri, value.Range, $"{choose}({converted}", $"{end}, {button.Name}, {cleared})")];
    }

    // IIf, after its library where something nearer has its name; none where the library's name is hidden too.
    private string? ConditionalValue(Uri scope)
    {
        const string Choose = "IIf";
        return Means(Choose, scope, named => IsOf(StandardLibrary.LibraryName, named)) ? Choose
            : QualifierOfLibrary(StandardLibrary.LibraryName, scope) is { } qualifier ? $"{qualifier}{Choose}"
            : null;
    }
}
