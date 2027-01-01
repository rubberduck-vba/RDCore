using RDCore.Forms.Model;
using RDCore.Forms.Porting;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Immutable;

namespace RDCore.Symbols;

// what the form's document must allow for: the code sets a property of a control, or of the form where Control is null and IsOfAnyObject is not true. An index
// that the code computes, or that it does not write, is null. IsOfAnyObject: the code does not show which object it is, and Class is its class where it says it.
internal readonly record struct FormCodeChange(string Property, string? Control = null, int? Index = null, bool IsOfAnyObject = false, string? Class = null);

// what code does with the order of the controls, and what it sets that the controls of a container have from it.
internal sealed partial class FormPortCode
{
    private const string OrderMethod = "ZOrder";
    private const string LoadStatement = "Load";

    // the reasons of the one warning about which control is on top, by the form's library.
    private const string OrderOfVisualBasic = "OrderOfVisualBasic";
    private const string OrderOfMSForms = "OrderOfMSForms";

    // Visual Basic's own parts of a font, which the objects it declares have beside Font.
    private static readonly HashSet<string> FontParts = new(StringComparer.OrdinalIgnoreCase)
        { "FontName", "FontSize", "FontBold", "FontItalic", "FontUnderline", "FontStrikethru" };

    private static readonly string[] Inherited = [Properties.BackColor.Name, Properties.ForeColor.Name, Properties.RightToLeft.Name];

    // the layer of a control, by what the library shows over what in a container: a control of a higher layer is always over one of a lower one.
    private int LayerOf(FormControlDescriptor control) => LayerOf(control.Class.Name);

    private int LayerOf(string? name) => (_map.Library == FormsPortMap.VB6.Library, name) switch
    {
        (true, "Label" or "Image" or "Shape" or "Line") => 0,
        (true, _) => 1,
        (false, "ListBox") => 2,
        (false, "Frame" or "MultiPage") => 1,
        _ => 0,
    };

    // ZOrder moves a control within its layer in both libraries, and over or under all the others of its container in RDForms. Nothing is said where the
    // container has no control of a layer that the call can reach.
    private FormCodeUse? OrderUse(MemberAccessExpressionNode access)
    {
        if (!string.Equals(access.Member.IdentifierName, OrderMethod, StringComparison.OrdinalIgnoreCase) || ReceiverOf(access) is not { } control
            || PlacedOf(control) == Placed.Form || !MayBeOfTheForm(control))
        {
            return null;
        }

        var toBack = ArgumentsOf(access) is not [var position, ..] || position is MissingArgumentNode ? 0 : NumberOf(GivenBy(position));
        var (named, of) = (NamedControl(control), ClassOf(control));
        if (!Containers().Any(held => held.Any(one
            => (named is { } known ? known.Found.Contains(one) : of is null || PortedClassOf(one.Class.Library, one.Class.Name ?? "") == of)
                && held.Any(other => LayerOf(other) > LayerOf(one) ? toBack is null or 0 : LayerOf(other) < LayerOf(one) && toBack is null or not 0))))
        {
            return null;
        }

        var said = (named is { } shown ? shown.Found[0].Name : (CalleeOf(control) as SimpleNameExpressionNode)?.IdentifierName) is { } name
            ? $"{name}.{OrderMethod}" : OrderMethod;
        return OrderUse(access.Member, OrderMethod, said, control, isKnown: PlacedOf(control) != Placed.Unknown);
    }

    // a control that Controls.Add makes: over all the others in RDForms, and under those of its layer in Visual Basic. In Microsoft Forms, one of a higher layer
    // stays over it.
    private FormCodeUse? AddUse(MemberAccessExpressionNode access)
    {
        if (!string.Equals(access.Member.IdentifierName, AddMethod, StringComparison.OrdinalIgnoreCase) || ReceiverOf(access) is not { } collection
            || !IsControls(collection) || !MayBeControlsOfTheForm(collection))
        {
            return null;
        }

        var progId = ArgumentsOf(access) is [var first, ..] ? TextOf(first) : null;
        var made = progId is null ? null : _map.ProgIdOf(progId);
        var others = OwnerOf(collection) is { } owner && NamedControl(owner) is { } box ? box.Found.SelectMany(held => held.Children) : _designer?.Controls ?? [];
        var isStacked = _map.Library == FormsPortMap.VB6.Library
            ? made is null || ComponentClasses.ByTypeName(made) is not { HasExtent: false }
            : made is not null && LayerOf(made.Split('.')[^1]) is var layer && others.Any(other => LayerOf(other) > layer);
        return isStacked
            ? OrderUse(access.Member, AddMethod, $"{ControlsCollection}.{AddMethod}", OwnerOf(collection),
                isKnown: IsOfControlsOfTheForm(collection) || PlacedOf(OwnerOf(collection)) != Placed.Unknown)
            : null;
    }

    // an element of an array of controls that the code loads: Visual Basic's alone.
    private FormCodeUse? LoadUse(CallStatementNode call)
        => call is { Callee: SimpleNameExpressionNode load, Arguments: [IndexExpressionNode element] }
            && string.Equals(load.IdentifierName, LoadStatement, StringComparison.OrdinalIgnoreCase) && MayBeOfTheForm(element)
            && NamedControl(element) is { Found: [var loaded, ..] } && loaded.Class.Name is { } of && ModelOf(of) is { HasExtent: true }
                ? OrderUse(load, LoadStatement, $"{LoadStatement} {loaded.Name}", element, isKnown: true) : null;

    private FormCodeUse OrderUse(SyntaxNode at, string written, string said, ExpressionNode? of, bool isKnown)
    {
        var warning = new FormCodeWarning(FormCodeEffect.AnotherResult, _map.Library == FormsPortMap.VB6.Library ? OrderOfVisualBasic : OrderOfMSForms, said)
            { IsOfAnUnknownObject = !isKnown };
        return Use(at, written, [], isKnown ? warning : OfAnObject(warning, of, isKnown: false));
    }

    private static bool IsOfTheOrder(FormCodeUse use) => use.Warning?.Reason is OrderOfVisualBasic or OrderOfMSForms;

    // the controls the designer puts in each container: the pages of a MultiPage are not stacked, and a control nobody sees covers nothing.
    private IEnumerable<IReadOnlyList<FormControlDescriptor>> Containers()
        => (_designer?.AllControls() ?? []).Select(container => container.Children).Prepend(_designer?.Controls ?? [])
            .Select(held => (IReadOnlyList<FormControlDescriptor>)[.. held.Where(control => control.Class.Name is not (null or "Page" or "Timer" or "Menu"))]);

    private double? NumberOf(ExpressionNode value)
        => value is LiteralExpressionNode literal ? FormLengths.WholeOf(literal) is { } number ? (double)number : null
            : _facts.Value(value)?.ConstantValue is VBNumericTypedValue constant ? constant.AsDouble : null;

    // the Align that the code gives a control which a Frame or a PictureBox holds. Visual Basic aligns to the edges of a form alone, and leaves it where it is:
    // the line stays, and does as little in RDForms. Dock would place the control at an edge of what holds it.
    private FormCodeUse? AlignUse(MemberAccessExpressionNode access)
    {
        if (!IsSet(access) || !string.Equals(access.Member.IdentifierName, Properties.Align.Name, StringComparison.OrdinalIgnoreCase)
            || ReceiverOf(access) is not { } control || PlacedOf(control) != Placed.Control || !IsPortedMember(access, access.Member.IdentifierName, control))
        {
            return null;
        }

        return IsInAContainer(control) switch
        {
            true => Use(access.Member, access.Member.IdentifierName, []),
            false => null,
            null => Use(access.Member, access.Member.IdentifierName, [], new(FormCodeEffect.AnotherResult, "AlignMayBeInAContainer")),
        };
    }

    // whether a Frame or a PictureBox holds the control, which has an Align: null where the code does not say which one it is, and one is held so.
    private bool? IsInAContainer(ExpressionNode control)
    {
        var held = (_designer?.AllControls() ?? []).Except(_designer?.Controls ?? []).Where(IsAligned).ToList();
        return NamedControl(control) is { } named ? named.Found.Any(held.Contains) : held.Count > 0 ? null : false;
    }

    private bool IsAligned(FormControlDescriptor control)
        => control.Class is { Library: { } library, Name: { } name } && PortedClassOf(library, name) is { } of
            && _map.MemberOf(of, Properties.Align.Name) is not null;

    private bool IsSet(ExpressionNode node) => _parents[node] is AssignmentStatementNode set && ReferenceEquals(set.Target, node);

    // what the module's code sets on the form or on its controls that the form's document allows for.
    private IEnumerable<FormCodeChange> ChangesToTheForm()
    {
        foreach (var node in _module.Syntax.WrittenDescendants())
        {
            var (name, receiver, value) = node switch
            {
                MemberAccessExpressionNode access => (access.Member.IdentifierName, ReceiverOf(access), (ExpressionNode)access),
                SimpleNameExpressionNode simple when !IsMemberName(simple) && _isForm
                    && (SymbolOf(simple) is not { } symbol || (IsAFormsMember(symbol) && IsOfTheForm(symbol))) => (simple.IdentifierName, null, simple),
                IndexExpressionNode call when CalleeName(call.Callee) is CallByName && call.Arguments is [var target, var member, ..]
                    => (TextOf(member), GivenBy(target), null),
                CallStatementNode call when CalleeName(call.Callee) is CallByName && call.Arguments is [var target, var member, ..]
                    => (TextOf(member), GivenBy(target), null),
                _ => ((string?)null, (ExpressionNode?)null, (ExpressionNode?)null),
            };
            if (PropertyOf(name) is { } property && (value is null || (ReferenceEquals(property, Properties.Font.Name) ? MayChangeAFont(value) : IsSet(value)))
                && ObjectOf(property, receiver) is { } change)
            {
                yield return change;
            }
        }

        static string? PropertyOf(string? name) => name is null ? null
            : FontParts.Contains(name) ? Properties.Font.Name
            : Inherited.Append(Properties.Font.Name).Append(Properties.Align.Name).FirstOrDefault(each => string.Equals(each, name, StringComparison.OrdinalIgnoreCase));

        static string? CalleeName(ExpressionNode callee) => callee switch
        {
            SimpleNameExpressionNode name when string.Equals(name.IdentifierName, CallByName, StringComparison.OrdinalIgnoreCase) => CallByName,
            MemberAccessExpressionNode { Member.IdentifierName: var name } when string.Equals(name, CallByName, StringComparison.OrdinalIgnoreCase) => CallByName,
            _ => null,
        };
    }

    // a font's parts are set through the object: all that is known not to change it is a read of one of them, or of it as a value given to another Font.
    private bool MayChangeAFont(ExpressionNode font)
        => IsSet(font) || _parents[font] switch
        {
            MemberAccessExpressionNode part when ReferenceEquals(part.Owner, font) => IsSet(part),
            AssignmentStatementNode { Target: var target } => MemberNameOf(target).Name?.IdentifierName is not { } given
                || !string.Equals(given, Properties.Font.Name, StringComparison.OrdinalIgnoreCase),
            _ => !IsAPartOfAFont(font),
        };

    private static bool IsAPartOfAFont(ExpressionNode font)
        => font is MemberAccessExpressionNode { Member.IdentifierName: var name } && FontParts.Contains(name)
            || font is SimpleNameExpressionNode { IdentifierName: var alone } && FontParts.Contains(alone);

    // the object whose property is set; none for what is not the form's. One that nothing says the class of counts where a name holds it: what an expression
    // gives, such as a cell of a worksheet, is not taken for a control.
    private FormCodeChange? ObjectOf(string property, ExpressionNode? receiver)
    {
        if (receiver is null or InstanceExpressionNode)
        {
            return _isForm ? new(property) : null;
        }

        if (!MayBeOfTheForm(receiver))
        {
            return null;
        }

        if (NamedControl(receiver) is { } control)
        {
            return new(property, control.Found[0].Name, control.Index is LiteralExpressionNode literal && FormLengths.WholeOf(literal) is { } index ? (int)index : null);
        }

        return PlacedOf(receiver) switch
        {
            Placed.Form => new(property),
            Placed.Control => new(property, IsOfAnyObject: true, Class: ClassOf(receiver)),
            _ => receiver is SimpleNameExpressionNode && property != Properties.Align.Name ? new(property, IsOfAnyObject: true) : null,
        };
    }
}
