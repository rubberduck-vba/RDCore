using RDCore.Forms.Libraries;
using RDCore.Forms.Model;
using RDCore.Forms.Porting;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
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
            return OfAnObject(WarningOf(name, named is not null && IsPorted(_map.MemberOf(named, name)) ? named : null, isKnown, read), receiver, isKnown);
        }

        var of = PortedClassesOf(binding, name).FirstOrDefault();
        var warning = OfAnObject(WarningOf(name, of ?? FormClass, isKnown, read), receiver, isKnown);
        // RDForms' library declares a member under its new name only, and a form's own class is closed: the compiler refuses the old one, where it leaves a
        // control's to the run.
        return of is null && _map.MemberOf(FormClass, name)!.IsRenamed ? warning with { Effect = FormCodeEffect.DoesNotCompile } : warning;
    }

    // why the port cannot write the line: it does not know what the object is, or, for one of the form's, of which class.
    private static FormCodeWarning OfAnObject(FormCodeWarning warning, ExpressionNode? receiver, bool isKnown)
        => isKnown && warning.Reason != "OfAClass" ? warning
            : warning with { Unknown = isKnown ? "UnknownClass" : "UnknownObject", Object = Written(receiver) };

    // an object as the code names it, where a name does.
    private static string Written(ExpressionNode? receiver) => receiver switch
    {
        SimpleNameExpressionNode name => name.IdentifierName,
        MemberAccessExpressionNode { Owner: null, Member: var member } => $".{member.IdentifierName}",
        MemberAccessExpressionNode { Owner: SimpleNameExpressionNode owner, Member: var member } => $"{owner.IdentifierName}.{member.IdentifierName}",
        _ => FormPorter.Format("AnObject"),
    };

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
            return warning with { IsOfAnUnknownObject = !isKnown };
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
        // RDForms' controls take the name, which docks nothing on a form that is ported.
        { LegacyName: var name } when row.RDFormsName == Properties.Dock.Name => new(FormCodeEffect.AnotherResult, "Renamed", name, row.RDFormsName),
        // the inside of a UserForm is in the unit of its scale in RDForms, pixels.
        { Unit: not PortUnit.None } => new(FormCodeEffect.Fails, "Renamed", row.LegacyName, FormLengths.Converted(_map.LegacyUnit, row.RDFormsName).Converted),
        _ => new(FormCodeEffect.Fails, "Renamed", row.LegacyName, row.RDFormsName),
    };

    // the map has a row too for a member that is the same in RDForms (a ComboBox's Value), where another class's of the name is not: nothing is said of it.
    private bool IsPorted(MemberPort? port)
        => port is { IsRenamed: true } or { Unit: not PortUnit.None } or { Value: not null } or { Diagnostic: not null }
            || (port is not null && IsMissing(port, port.LegacyClass));

    // what holds only of an object of a class, or of one of several.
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
    private FormCodeUse? ValueUse(SyntaxNode named, SyntaxNode node, string control, MemberPort port, ExpressionNode? receiver, bool isKnown)
    {
        if (DefaultCollections.TryGetValue(port.LegacyClass, out var items))
        {
            return CollectionUse(named, node, control, port, items, receiver, isKnown);
        }

        var element = ElementOf(named);
        var use = UseOf(element);
        var end = element.SourceLocation.Range.End;
        if (isKnown && use == ObjectUse.Value
            && (port.Value is { } values ? ValueEdits(named, values) : [new(element.SourceLocation.Uri, new SourceRange(end, end), "", $".{port.RDFormsName}")]) is { } written)
        {
            return Use(node, control, written);
        }

        return LeftUse(node, control, port, receiver, isKnown, use, port.Value is { } others
            ? new(FormCodeEffect.AnotherResult, "Values", control, ValuesOf(others))
            : new(FormCodeEffect.AnotherResult, "Renamed", $"{control}.{port.LegacyName}", $"{control}.{port.RDFormsName}"));
    }

    // a MultiPage or a TabStrip that the code names alone: an item of it is one of its Pages or its Tabs, which RDForms gives by that name only, and its value
    // is the collection itself, where RDForms gives the selected index.
    private FormCodeUse? CollectionUse(
        SyntaxNode named, SyntaxNode node, string control, MemberPort port, string items, ExpressionNode? receiver, bool isKnown)
    {
        // an element of an array of them, and what a function returns for its arguments, is a control too.
        var one = named is SimpleNameExpressionNode or MemberAccessExpressionNode && SymbolOf((ExpressionNode)named) is { } symbol
            && (symbol is ITypedSymbol { ResolvedType: VBArrayType } || ParametersOf(symbol).Any())
            && _parents[named] is IndexExpressionNode given && ReferenceEquals(given.Callee, named) ? given : named;
        var isIndexed = _parents[one] is DictionaryAccessExpressionNode || !ReferenceEquals(ElementOf(one), one);
        if (isIndexed && isKnown)
        {
            var end = one.SourceLocation.Range.End;
            return Use(node, control, [new(one.SourceLocation.Uri, new SourceRange(end, end), "", $".{items}")]);
        }

        return LeftUse(node, control, port, receiver, isKnown, isIndexed ? ObjectUse.Value : UseOf(one),
            new(FormCodeEffect.AnotherResult, "DefaultMember", control, items, port.RDFormsName));
    }

    // a control that stays as the code names it, with the warning unless the object itself is what is used.
    private FormCodeUse? LeftUse(SyntaxNode node, string control, MemberPort port, ExpressionNode? receiver, bool isKnown, ObjectUse use, FormCodeWarning warning)
        => use == ObjectUse.Object ? null
            : Use(node, control, [], !isKnown ? OfAnObject(OfAClass(warning, port.LegacyClass), receiver, isKnown: false)
                : use == ObjectUse.Unknown ? OfAnUnknownUse(warning, control) : warning);

    // why the port leaves the object as it is: it does not know whether what gets it reads its value.
    private static FormCodeWarning OfAnUnknownUse(FormCodeWarning warning, string name) => warning with { Unknown = "UnknownUse", Object = name };

    // a variable of a class of the library, named alone for its value: RDForms' class gives another one, or the same one with other values.
    private FormCodeUse? ValueUseOfAVariable(ExpressionNode node, SimpleNameExpressionNode name)
    {
        if (!_project.Valued.Value.Contains(name.IdentifierName) || !IsOfAClassWrittenAgain(node) || ClassOf(node) is not { } of
            || PortOfTheValue(of) is not { } port)
        {
            return null;
        }

        return ValueUse(node, name, name.IdentifierName, port, receiver: null, isKnown: true);
    }

    // the names that the module declares as a class whose value, where the code names a variable of it alone, is another in RDForms.
    private IEnumerable<string> VariablesNamedForAValue()
        => _module.Syntax.WrittenDescendants().OfType<AsTypeExpressionNode>()
            .Where(type => TypeOf(type.TypeName, type.QualifierName) is { Kind: TypePortKind.Class, LegacyName: var name }
                && PortOfTheValue(name) is not null)
            .Select(type => _parents[type] switch
            {
                VariableDeclarationNode variable => variable.Name,
                ParameterDeclarationNode parameter => parameter.Name,
                MemberDeclarationNode member => member.Name,
                _ => null,
            }).OfType<string>();

    // a class of the library, written again where the port knows how, and otherwise as it is: no object of the ported form is of it. Nothing is said of one that
    // the module writes for controls of a form of its own.
    private FormCodeUse? TypeUse(SyntaxNode node, string name, string? library, FormCodeEffect effect, bool isOfItsOwnForm)
    {
        if (KeptClassUse(node, name, library, effect, isOfItsOwnForm) is { } kept)
        {
            return kept;
        }

        // a test of the class of one of VB's two scroll bars, which are one class of RDForms, would find the other too.
        return isOfItsOwnForm ? null
            : effect == FormCodeEffect.AnotherResult && TypeOf(name, library) is { Orientation: { } orientation } bar
            ? Use(node, Qualified(name, library), [], new(effect, "ScrollBarClass", Qualified(name, library), bar.RDFormsName, orientation.ToString("D")))
            : TypeEdits(node, name, library) is { } edits
            ? Use(node, Qualified(name, library), edits, IsMadeByNew(node) ? TypeWarning(node, name, library, effect) : null)
            : Use(node, Qualified(name, library), [], TypeWarning(node, name, library, effect));
    }

    // a class of MSForms that the code names alone, and goes on meaning: RDForms' class of the name is found first once the project has a ported form, so the name
    // is written after its library.
    private FormCodeUse? KeptClassUse(SyntaxNode node, string name, string? library, FormCodeEffect effect, bool isOfItsOwnForm)
    {
        if (IsOfRDForms || library is not null || _map.Library == FormsPortMap.VB6.Library || TypeOf(name, library) is not { Kind: TypePortKind.Class }
            || !RDFormsLibraries.Instance.TryGet(RDFormsLibraries.RDForms, out var description)
            || !description.Classes.Any(declared => string.Equals(declared.Name, name, StringComparison.OrdinalIgnoreCase))
            || _context.Resolver.ResolveType(name, ScopeKind.Local, ScopeOf(node)).Symbol is not { } found || !IsOfLibrary(found))
        {
            return null;
        }

        return TypeRange(node) is { } range && QualifierOfLibrary(_map.Library, ScopeOf(node)) is { } qualifier
            ? Use(node, name, [new(node.SourceLocation.Uri, range, qualifier, "")], isOfItsOwnForm ? null : TypeWarning(node, name, _map.Library, effect))
            : Use(node, name, [], new(effect, "NameOfTheLibrary", name, _map.Library));
    }

    private FormCodeWarning? TypeWarning(SyntaxNode node, string name, string? library, FormCodeEffect effect)
    {
        var written = Qualified(name, library);
        return TypeOf(name, library) switch
        {
            // a parameter of a control's handler, where the .frx that names the controls is missing.
            { Kind: TypePortKind.Parameter } when _designer is { IsMissingState: true } => null,
            { Kind: TypePortKind.Parameter } value => new(FormCodeEffect.Fails, "Renamed", written, value.RDFormsName),
            { Kind: TypePortKind.Class } type when IsOfRDForms && IsADataObject(type) => new(effect, "DataObjectMadeByNew", type.RDFormsName),
            { Kind: TypePortKind.Class } type when !IsADataObject(type) && IsMadeByNew(node) => new(effect, "NotMadeByNew", type.RDFormsName),
            { Kind: TypePortKind.Class } type when !IsRightAsItIs(type, library)
                => new(effect, type.RDFormsName == ComponentClasses.Form.TypeName ? "ClassOfTheForm"
                    : effect == FormCodeEffect.Fails ? "ClassNotPorted" : "ClassOfAControl", written, type.RDFormsName),
            null when IsOfRDForms && IsTheLibrary(library) => NotOfRDForms(name, effect),
            _ => null,
        };
    }

    // a project that references MSForms finds RDForms' class of an unqualified name first.
    private bool IsRightAsItIs(TypePort type, string? library)
        => _map.Library != FormsPortMap.VB6.Library
            && (type.LegacyName == DataObject || (library is null && type.RDFormsName == $"{RDFormsLibraries.RDForms}.{type.LegacyName}"));

    private bool IsADataObject(TypePort type) => _map.Library != FormsPortMap.VB6.Library && type.LegacyName == DataObject;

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
            && IsControls(collection) && MayBeControlsOfTheForm(collection))
        {
            var progIds = _map.Types.Select(type => $"Forms.{type.LegacyName}.1").Where(progId => _map.ProgIdOf(progId) is not null);
            return Use(call, $"{ControlsCollection}.{AddMethod}", [],
                new(FormCodeEffect.Fails, "ComputedName", $"{ControlsCollection}.{AddMethod}", string.Join(", ", progIds)));
        }

        // Controls.Item("Check1") is Controls("Check1").
        var controls = callee is MemberAccessExpressionNode item && string.Equals(name, ItemMethod, StringComparison.OrdinalIgnoreCase)
            && ReceiverOf(item) is { } indexed && IsControls(indexed) ? indexed : callee;
        return IsControls(controls) && arguments is [var key] && TextOf(key) is { } control && _valued.ContainsKey(control) && MayBeControlsOfTheForm(controls)
            ? ValueUse(call, call, control, _valued[control], OwnerOf(controls), IsOfControlsOfTheForm(controls))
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
            return Use(call, CallByName, [], new(FormCodeEffect.AnotherResult, "ComputedName", CallByName, string.Join(", ", _members.Concat(ButtonNames.Keys))));
        }

        if (ButtonNames.TryGetValue(member, out var held) && MayBeAButtonOfTheForm(target))
        {
            return Use(call, CallByName, [], WarningOfAButton(member, held, target));
        }

        if (string.Equals(member, Properties.Align.Name, StringComparison.OrdinalIgnoreCase) && IsInAContainer(target) == true)
        {
            return null;
        }

        var of = ClassOf(target);
        if (!_members.Contains(member) || (of is not null && !IsPorted(_map.MemberOf(of, member)))
            || (_ends.Contains(member) && IsAFramedLine(target) == false))
        {
            return null;
        }

        var read = isGiven || string.Equals(member, MoveMethod, StringComparison.OrdinalIgnoreCase) ? null : FormPorter.Format("AValue");
        var isKnown = PlacedOf(target) != Placed.Unknown;
        return Use(call, CallByName, [], OfAnObject(WarningOf(member, of, isKnown, read), target, isKnown));
    }

    // the class of the form, or of a control it names or a variable holds; none where the code does not say it, as for one declared As Control.
    private string? ClassOf(ExpressionNode target)
        => IsTheForm(target) ? FormClass
            : SymbolOf(CalleeOf(target)) is { } control && control.GetProperty(SymbolProperties.DesignerControl) && IsOfTheForm(control)
                && ControlsNamed(control.Name).FirstOrDefault() is { Class: { Name: { } name } type } ? PortedClassOf(type.Library, name)
            : ClassTypeOf(SymbolOf(CalleeOf(target)))?.Symbol is { } declared && declared.Name != FormsPortMap.ExtenderClass
                && PlacedOf(target) != Placed.Unknown ? PortedClassOf(declared)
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
