using RDCore.Forms.Libraries;
using RDCore.Forms.Model;
using RDCore.Forms.Porting;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Immutable;
using System.Globalization;

namespace RDCore.Symbols;

// what the port says of a member, a value, a class or a string it leaves as it is written: the map's row of the name decides, whichever way the code names it.
internal sealed partial class FormPortCode
{
    // the class of MSForms whose objects the code makes for itself: it is of no form.
    private const string DataObject = "DataObject";

    // a member the code writes after its object, or alone. read is how the code reads it, null where the code gives it a value.
    private FormCodeWarning WarningOf(ExpressionNode node, string name, ExpressionNode? receiver, string? read)
    {
        var isKnown = PlacedOf(receiver) != Placed.Unknown;
        if (_bindings.Value(node) is not { } binding)
        {
            // a control of the form whose library has no description, such as ComctlLib's, says its class in the designer.
            var named = receiver is not null && PlacedOf(receiver) == Placed.Control ? ClassOf(receiver) : null;
            return WarningOf(name, named is not null && IsPorted(_map.MemberOf(named, name)) ? named : null, isKnown, read);
        }

        var of = PortedClassesOf(binding, name).FirstOrDefault();
        var warning = WarningOf(name, of ?? FormClass, isKnown, read);
        // RDForms' library declares a member under its new name only, and a form's own class is closed: the compiler refuses the old one, where it leaves a
        // control's to the run.
        return of is null && _map.MemberOf(FormClass, name)!.IsRenamed ? warning with { Effect = FormCodeEffect.DoesNotCompile } : warning;
    }

    // a member of the map: of is the class it is a member of, null where nothing says it, and isKnown whether its object is shown to be the form's.
    private FormCodeWarning WarningOf(string name, string? of, bool isKnown, string? read)
    {
        MemberPort[] rows = of is null
            ? [.. _map.Members.Where(port => string.Equals(port.LegacyName, name, StringComparison.OrdinalIgnoreCase) && IsPorted(port))]
            : [_map.MemberOf(of, name)!];
        // every control has a member of the extender; one of a class says nothing of the others.
        var row = rows.FirstOrDefault(port => port.LegacyClass == FormsPortMap.ExtenderClass)
            ?? rows.FirstOrDefault(port => !IsMissing(port, of ?? port.LegacyClass)) ?? rows[0];
        var isMissing = IsMissing(row, of ?? row.LegacyClass);
        if (row is { Unit: not PortUnit.None, IsRenamed: false } && !isMissing)
        {
            return LengthWarning(row.LegacyName, read, isKnown);
        }

        var warning = WarningOf(row, of);
        if (row.LegacyClass == FormsPortMap.ExtenderClass && warning.Reason == "Renamed")
        {
            return isKnown ? warning : warning with { Reason = "RenamedIf", IsOfAnUnknownObject = true };
        }

        if (of is not null)
        {
            return isKnown ? warning : OfAClass(warning, of) with { IsOfAnUnknownObject = true };
        }

        // the classes RDForms has the same for are said together, and those it has another name for after them.
        var said = rows.GroupBy(port => (port.RDFormsName, IsMissing(port, port.LegacyClass))).OrderByDescending(alike => alike.Contains(row))
            .Select(alike => OfAClass(WarningOf(alike.First(), of: null), string.Join('/', alike.Select(port => port.LegacyClass)))).ToList();
        var others = said.Skip(1).Select(other => $" {other.Text}");
        return said[0] with { Arguments = [said[0].Arguments[0], said[0].Arguments[1] + string.Concat(others)], IsOfAnUnknownObject = !isKnown };
    }

    // what a row of the map says of its member: of is the class the code uses it on, null where nothing says it.
    private FormCodeWarning WarningOf(MemberPort row, string? of) => row switch
    {
        { Diagnostic.Kind: PortDiagnosticKind.AcceleratorAssignment } => new(FormCodeEffect.Fails, "Accelerator"),
        _ when IsMissing(row, of ?? row.LegacyClass) => new(FormCodeEffect.Fails, "NotInRDForms", of is null ? row.LegacyName : $"{of}.{row.LegacyName}"),
        { IsRenamed: true, Value: { } values } => new(FormCodeEffect.Fails, "RenamedValues", row.LegacyName, row.RDFormsName, ValuesOf(values)),
        { Value: { } values } => new(FormCodeEffect.AnotherResult, "Values", row.LegacyName, ValuesOf(values)),
        // the inside of a UserForm is in the unit of its scale in RDForms, pixels.
        { Unit: not PortUnit.None } => new(FormCodeEffect.Fails, "Renamed", row.LegacyName, FormLengths.Converted(_map.LegacyUnit, row.RDFormsName).Converted),
        _ => new(FormCodeEffect.Fails, "Renamed", row.LegacyName, row.RDFormsName),
    };

    // the map has a row too for a member that is the same in RDForms (a ComboBox's Value), where another class's of the name is not: nothing is said of it.
    private bool IsPorted(MemberPort? port)
        => port is { IsRenamed: true } or { Unit: not PortUnit.None } or { Value: not null } or { Diagnostic: not null }
            || (port is not null && IsMissing(port, port.LegacyClass));

    // what holds only if the object is of a class, or of one of several.
    private static FormCodeWarning OfAClass(FormCodeWarning warning, string classes)
        => new(warning.Effect, "OfAClass", classes, warning.Text);

    // RDForms' class of the name has no such member, whatever its library declares: the map's row is of a member it does not have yet.
    private bool IsMissing(MemberPort port, string of)
        => ModelOf(of) is { } model && model.Property(port.RDFormsName) is null && model.Method(port.RDFormsName) is null;

    // RDForms' class of a control or of a form of the legacy library; none for one the model has no class of, as the extender.
    private ComponentClass? ModelOf(string legacyClass)
        => TypeOf(legacyClass, library: null) is { } type ? ComponentClasses.ByTypeName(type.RDFormsName) : null;

    // 0 = False, 1 = True, 2 = Null.
    private static string ValuesOf(ValuePort port)
        => string.Join(", ", port.Values.Select(value => $"{Written(value.Key)} = {Written(value.Value)}"));

    private static string Written(object value) => value is DBNull ? "Null" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    // a control the code names for its value: named is the whole access, and node what the use is at. Where its object is not known the warning is still the
    // ported form's own: a later port has no control of it.
    private FormCodeUse ValueUse(SyntaxNode named, SyntaxNode node, string control, bool isKnown)
    {
        var port = _valued[control];
        if (isKnown && ValueEdits(named, port.Value!) is { } written)
        {
            return Use(node, control, written);
        }

        var warning = new FormCodeWarning(FormCodeEffect.AnotherResult, "Values", control, ValuesOf(port.Value!));
        return Use(node, control, [], isKnown ? warning : OfAClass(warning, port.LegacyClass));
    }

    // a class of the library, written again where the port knows how, and otherwise as it is: no object of the ported form is of it.
    private FormCodeUse TypeUse(SyntaxNode node, string name, string? library, FormCodeEffect effect)
        // a test of the class of one of VB's two scroll bars, which are one class of RDForms, would find the other too.
        => effect == FormCodeEffect.AnotherResult && TypeOf(name, library) is { Orientation: { } orientation } bar
            ? Use(node, Qualified(name, library), [], new(effect, "ScrollBarClass", Qualified(name, library), bar.RDFormsName, orientation.ToString("D")))
            : TypeEdits(node, name, library) is { } edits
            ? Use(node, Qualified(name, library), edits)
            : Use(node, Qualified(name, library), [], TypeWarning(name, library, effect));

    private FormCodeWarning? TypeWarning(string name, string? library, FormCodeEffect effect)
    {
        var written = Qualified(name, library);
        return TypeOf(name, library) switch
        {
            // a parameter of a control's handler, where the .frx that names the controls is missing.
            { Kind: TypePortKind.Parameter } when _designer is { IsMissingState: true } => null,
            { Kind: TypePortKind.Parameter } value => new(FormCodeEffect.Fails, "Renamed", written, value.RDFormsName),
            { Kind: TypePortKind.Class } type when !IsRightAsItIs(type, library)
                => new(effect, type.RDFormsName == ComponentClasses.Form.TypeName ? "ClassOfTheForm" : "ClassOfAControl", written, type.RDFormsName),
            _ => null,
        };
    }

    // a project that references MSForms finds RDForms' class of an unqualified name first.
    private bool IsRightAsItIs(TypePort type, string? library)
        => _map.Library != FormsPortMap.VB6.Library
            && (type.LegacyName == DataObject || (library is null && type.RDFormsName == $"{RDFormsLibraries.RDForms}.{type.LegacyName}"));

    // a member or a class named by a string or by a value the code computes: CallByName's member, the class Controls.Add makes, and the value of a control
    // found by its name (Controls("Check1") = 1).
    private FormCodeUse? NamedUse(SyntaxNode call, ExpressionNode callee, ImmutableArray<ExpressionNode> arguments)
    {
        var name = callee switch
        {
            SimpleNameExpressionNode simple => simple.IdentifierName,
            MemberAccessExpressionNode access => access.Member.IdentifierName,
            _ => null,
        };
        if (string.Equals(name, CallByName, StringComparison.OrdinalIgnoreCase) && arguments.Length > 1)
        {
            return CalledByName(call, GivenBy(arguments[0]), TextOf(arguments[1]), arguments.Length > 2 && IsLetOrSet(GivenBy(arguments[2])));
        }

        if (string.Equals(name, AddMethod, StringComparison.OrdinalIgnoreCase) && arguments.Length > 0 && TextOf(arguments[0]) is null
            && _map.Library != FormsPortMap.VB6.Library && callee is MemberAccessExpressionNode added && ReceiverOf(added) is { } collection
            && IsControls(collection) && MayBeOfTheForm(OwnerOf(collection)))
        {
            var progIds = _map.Types.Select(type => $"Forms.{type.LegacyName}.1").Where(progId => _map.ProgIdOf(progId) is not null);
            return Use(call, $"{ControlsCollection}.{AddMethod}", [],
                new(FormCodeEffect.Fails, "ComputedName", $"{ControlsCollection}.{AddMethod}", string.Join(", ", progIds)));
        }

        return IsControls(callee) && arguments is [var key] && TextOf(key) is { } control && _valued.ContainsKey(control) && IsUsedForItsValue(call)
            && MayBeOfTheForm(OwnerOf(callee))
            ? ValueUse(call, call, control, IsTheForm(OwnerOf(callee)))
            : null;
    }

    private FormCodeUse? CalledByName(SyntaxNode call, ExpressionNode target, string? member, bool isGiven)
    {
        if (!MayBeOfTheForm(target))
        {
            return null;
        }

        if (member is null)
        {
            return Use(call, CallByName, [], new(FormCodeEffect.AnotherResult, "ComputedName", CallByName, string.Join(", ", _members)));
        }

        var of = ClassOf(target);
        if (!_members.Contains(member) || (of is not null && !IsPorted(_map.MemberOf(of, member)))
            || (_ends.Contains(member) && IsAFramedLine(target) == false))
        {
            return null;
        }

        var read = isGiven || string.Equals(member, MoveMethod, StringComparison.OrdinalIgnoreCase) ? null : FormPorter.Format("AValue");
        return Use(call, CallByName, [], WarningOf(member, of, PlacedOf(target) != Placed.Unknown, read));
    }

    // the class of the form, or of a control it names; none where the code does not say it.
    private string? ClassOf(ExpressionNode target)
        => IsTheForm(target) ? FormClass
            : SymbolOf(CalleeOf(target)) is { } control && control.GetProperty(SymbolProperties.DesignerControl) && IsOfTheForm(control)
                && ControlsNamed(control.Name).FirstOrDefault() is { Class: { Name: { } name } type } ? PortedClassOf(type.Library, name)
            : null;

    private IEnumerable<FormControlDescriptor> ControlsNamed(string name)
        => (_designer?.AllControls() ?? []).Where(control => string.Equals(control.Name, name, StringComparison.OrdinalIgnoreCase));

    // the text is what TypeName gives for a scroll bar the form has, and gives no more: the two classes of VB's scroll bars are one in RDForms.
    private FormCodeWarning? WarningOfAScrollBarsName(string text)
        => _map.TypeOf(text) is { Orientation: { } orientation } bar && string.Equals(bar.LegacyName, text, StringComparison.OrdinalIgnoreCase)
            && (_designer?.AllControls() ?? []).Any(control => control.Class.Name is { } name && PortedClassOf(control.Class.Library, name) == bar.LegacyName)
            ? new(FormCodeEffect.AnotherResult, "ScrollBarName", bar.LegacyName, ComponentClasses.ScrollBar.ClassName, orientation.ToString("D"))
            : null;

    private static ExpressionNode GivenBy(ExpressionNode argument) => argument is NamedArgumentNode named ? named.Value : argument;

    // VbLet (4) or VbSet (8) (MS-VBAL §6.1.1.4).
    private static bool IsLetOrSet(ExpressionNode kind) => kind switch
    {
        LiteralExpressionNode { StaticValue: VBIntegerValue { Value: 4 or 8 } } => true,
        SimpleNameExpressionNode { IdentifierName: var name } => IsLetOrSet(name),
        MemberAccessExpressionNode { Member.IdentifierName: var name } => IsLetOrSet(name),
        _ => false,
    };

    private static bool IsLetOrSet(string constant)
        => string.Equals(constant, "VbLet", StringComparison.OrdinalIgnoreCase) || string.Equals(constant, "VbSet", StringComparison.OrdinalIgnoreCase);
}
