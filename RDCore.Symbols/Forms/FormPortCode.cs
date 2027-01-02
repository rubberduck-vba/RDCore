using RDCore.Forms.Libraries;
using RDCore.Forms.Porting;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Semantics;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Immutable;

namespace RDCore.Symbols;

// where the code of a project names what RDForms may do differently once a form is ported: the place, the name as it is written there, and the edits that
// change it; none when what is written stands, with a warning where RDForms does it differently.
internal sealed record class FormCodeUse(Uri Document, SourceRange Range, string Written, IReadOnlyList<FormCodeEdit> Edits, FormCodeWarning? Warning = null)
{
    public FormCodeReach Reach { get; init; }
}

// where the code that a use is rewritten to is right: in each project that has the ported form, in one whose forms are all ported, and in one whose Screen is
// in the same unit.
internal enum FormCodeReach
{
    TheForm,
    AnyForm,
    TheScreen,
}

// what a line the port leaves does with RDForms.
internal enum FormCodeEffect
{
    DoesNotCompile,
    Fails,
    AnotherResult,
    NeverRuns,
}

// what the reader is told about a line the port leaves: Reason is a key of FormPortMessages, and Arguments are what its text names.
internal sealed record class FormCodeWarning(FormCodeEffect Effect, string Reason, params string[] Arguments)
{
    // what the code of a warning ends with where it holds only if an object, which the port of the form does not know, is the form's, and the port of the form
    // the code is in finds the line again, or writes it again as it does one that reads the screen: not one of a control's name, which only the port of the
    // control's own form knows, nor one of Show, which the port of a form whose ShowModal is False does not look for.
    public const string UnknownObject = ".unknownObject";

    // a line of lengths of the screen and of a form the code does not name: each port finds it again, until every form is ported.
    public const string MixedWithTheScreen = "MixedWithTheScreen";

    public bool IsOfAnUnknownObject { get; init; }

    // the key of a text that is said after the reason's, where two things hold of the line, and what it names.
    public string? Also { get; init; }

    public string[] AlsoArguments { get; init; } = [];

    // it holds only for a control of a ported form, in code that may be given another library's control as well.
    public bool IsOfAPortedFormOnly { get; init; }

    // the key of what is said before the reason where the port does not know the object, or its class, and what the code writes it as.
    public string? Unknown { get; init; }

    public string Object { get; init; } = string.Empty;

    // what is shown: what the line does and why, after the condition where there is one.
    public string Message
    {
        get
        {
            var said = FormPorter.Format($"Effect{Effect}", Unknown is { } unknown ? FormPorter.Format(unknown, Object, Text) : Text);
            return IsOfAPortedFormOnly ? FormPorter.Format("OfAPortedFormOnly", said) : said;
        }
    }

    public string Text => FormPorter.Format(Reason, Arguments) + (Also is { } also ? " " + FormPorter.Format(also, AlsoArguments) : string.Empty);

    public string Code => FormPorter.Code(Reason) + (IsOfAnUnknownObject ? UnknownObject : string.Empty);
}

// the scale the positions and sizes of a form's controls are written in: twips, pixels as RDForms has them, or one the port does not convert.
internal enum FormScale
{
    Twips,
    Pixels,
    Other,
}

// text written before and after a range of a document, or in place of it.
internal readonly record struct FormCodeEdit(Uri Document, SourceRange Range, string Before, string After, string? Instead = null);

// the code FormsPortMap has an entry for, in the form's module and in the others: a type, a member or a ProgID of the form's library, and a procedure that
// handles an event whose handlers port to another name, other parameters or another unit. A name is taken for what it is bound to; one that is bound to
// nothing, as a late-bound member is, may be the form's and counts. In another module, what is shown to be another form's does not.
internal sealed partial class FormPortCode
{
    // VBA.Interaction.CallByName, whose second argument names the member (MS-VBAL §6.1.2.8.1.1).
    private const string CallByName = "CallByName";
    private const string ControlsCollection = "Controls";
    private const string AddMethod = "Add";
    private const string ItemMethod = "Item";

    // the reason of a warning about shlwapi's ConnectToConnectionPoint, which connects the events of a control of MSForms by the identifier of an interface.
    private const string ConnectedEvents = "ConnectedEvents";
    private const string ConnectingFunction = "ConnectToConnectionPoint";
    private const string ConnectingOrdinal = "#168";

    // what a control with a value is worth where the code names the control alone: VB describes it as a hidden _Default.
    private const string ValueMember = "Value";

    // the controls of MSForms whose default member is not a value: MultiPage1(0) is MultiPage1.Pages(0), and MS-VBA compiles no MultiPage1 = 1.
    private static readonly Dictionary<string, string> DefaultCollections = new(StringComparer.OrdinalIgnoreCase) { ["MultiPage"] = "Pages", ["TabStrip"] = "Tabs" };

    private readonly FormsPortMap _map;
    private readonly ILookup<SemanticId, (VBClassModuleSymbol Class, Symbol Member)> _described;
    private readonly RenameContext _context;
    private readonly RenameModule _module;
    private readonly bool _isForm;
    private readonly Uri _form;
    private readonly FormDescriptor? _designer;
    private readonly IReadOnlySet<string> _members;

    // the ends of a Line, which are in the scale of what holds it, in VB6 and in RDForms; and the form's Lines whose ends are in twips in VB6 and in pixels in
    // RDForms, as a Frame, which holds them, has no scale.
    private readonly HashSet<string> _ends;
    private readonly HashSet<FormControlDescriptor> _framedLines;

    // the form's controls that the code can name for their value, where it ports to others: the row of each one's value.
    private readonly IReadOnlyDictionary<string, MemberPort> _valued;
    private readonly IReadOnlyDictionary<SyntaxNode, SyntaxNode> _parents;
    private readonly Lazy<Func<ExpressionNode, SemanticId?>> _bindings;
    private readonly Lazy<Func<ExpressionNode, ExpressionFact?>> _facts;

    // what the module's code does with the parameters of its procedures.
    private readonly Lazy<IReadOnlyDictionary<SemanticId, DeclarationFact>> _parameters;

    // every name the module writes, by its text.
    private readonly Lazy<ILookup<string, SimpleNameExpressionNode>> _names;
    private readonly string[] _lines;
    private readonly Lazy<FormScale> _scale;

    // the line ending of the module's file, or of the form's where its text is not known, which a procedure the port writes there ends its lines with.
    private readonly Lazy<string> _newLine;

    // whether a map row's NeverRaisedWhen holds for the control of a name (a ListBox of MSForms whose MultiSelect is not 0 raises no Click): its handler
    // of that event never ran, and is renamed <name>_Legacy, called by nothing.
    private readonly Func<string, EventSuppression, bool> _suppresses;

    // the comments of the modules: one in a handler is enough for it not to be empty.
    private IEnumerable<SyntaxNode> Trivia { get; init; } = [];

    // the WithEvents variables of the module whose handlers get RDForms' events once the form is ported.
    private readonly Lazy<IReadOnlyList<(string Name, string Class, bool IsRDForms)>> _held;

    // the module read for a form of its own, which is not the one that is ported; none for a module of another kind.
    private readonly FormPortCode? _own;

    // what is known of the project once the form is ported.
    private readonly PortedProject _project;

    private FormPortCode(FormsPortMap map, ILookup<SemanticId, (VBClassModuleSymbol Class, Symbol Member)> described, RenameContext context,
        RenameModule module, Uri form, FormDescriptor? designer, string text, Lazy<FormScale> scale, Func<string, EventSuppression, bool> suppresses,
        PortedProject project, Func<Uri, string?>? textOf, FormPortUnit unit, Func<Uri, string?> mixedBy)
    {
        _project = project;
        (_map, _described, _context, _module, _form, _designer, _scale, _suppresses) = (map, described, context, module, form, designer, scale, suppresses);
        (_unit, _mixedBy) = (unit, mixedBy);
        _isForm = module.Module.AbsoluteUri == form.AbsoluteUri;
        _lines = _isForm && text.Length > 0 ? [.. text.Split('\n').Select(line => line.TrimEnd('\r'))] : [];
        _newLine = new(() => (_isForm ? null : textOf?.Invoke(module.Document)) is var own && (own ?? text) is var written && written.Contains('\n')
            && !written.Contains("\r\n", StringComparison.Ordinal) ? "\n" : "\r\n");
        _ends = map.Members.Where(IsAnEnd).Select(member => member.LegacyName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _framedLines = new(FramedLines(), ReferenceEqualityComparer.Instance);
        // the end of a Line is ported where the form has one in a Frame: any other keeps its value.
        _members = map.Members.Where(member => IsPorted(member) && (!IsAnEnd(member) || _framedLines.Count > 0)).Select(member => member.LegacyName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _valued = (designer?.AllControls() ?? []).Where(HasPortedValue).GroupBy(control => control.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(array => array.Key, array => PortOfTheValue(array.First().Class.Name!)!, StringComparer.OrdinalIgnoreCase);
        _parents = module.Syntax.WrittenParents();
        // a module that writes none of the names is not analyzed.
        _bindings = new(() => NameOccurrences.BindingsOf(context, module));
        _facts = new(() => NameOccurrences.FactsIn(context, module));
        _parameters = new(() => NameOccurrences.ParametersOf(context, module));
        _names = new(() => module.Syntax.WrittenDescendants().OfType<SimpleNameExpressionNode>()
            .ToLookup(name => name.IdentifierName, StringComparer.OrdinalIgnoreCase));
        _held = new(() => [.. HeldObjects()]);
        _own = !_isForm && module.Designer is { } its
            ? new FormPortCode(map, described, context, module, module.Module, its, string.Empty, scale, (_, _) => false, PortedProject.Mixed, textOf,
                unit, mixedBy)
            : null;
    }

    // the uses in the order of the modules, and of the text of each. text is the form's file; designed, the scale its designer gives its controls. Code that
    // sets a scale makes the factor of a control's lengths unknown: they are not rewritten then. designer is null when the form's controls could not be read:
    // their names are not known. suppresses tells whether a map row's NeverRaisedWhen holds for the form's control of a name; none does where it is not given.
    // textOf gives the text of another module by its document. isUnnamed: the library is MSForms, and no code of the project names it once the edits are made.
    // changes: what the code sets that the form's document allows for.
    // unit is what the project's Screen is in once the form is ported: twips where it is not given. mixedBy names what is not in that unit then, for the
    // projects that list a document, and gives none where all of them are.
    public static IReadOnlyList<FormCodeUse> UsesOf(FormsPortMap map, Uri form, FormDescriptor? designer, string text, FormScale designed,
        IReadOnlyList<ParsedModule> modules, WorkspaceComposition composition, Func<string, EventSuppression, bool>? suppresses = null,
        FormPortUnit? unit = null, Func<Uri, string?>? mixedBy = null)
        => UsesOf(map, form, designer, text, designed, modules, composition, suppresses, textOf: null, unit, mixedBy, out _, out _);

    public static IReadOnlyList<FormCodeUse> UsesOf(FormsPortMap map, Uri form, FormDescriptor? designer, string text, FormScale designed,
        IReadOnlyList<ParsedModule> modules, WorkspaceComposition composition, Func<string, EventSuppression, bool>? suppresses,
        Func<Uri, string?>? textOf, FormPortUnit? unit, Func<Uri, string?>? mixedBy,
        out bool isUnnamed, out IReadOnlyList<FormCodeChange> changes)
    {
        var (context, described) = ReadIn(composition, modules);
        FormPortCode[] readers = [];
        // any module may set the scale: they are read for it once, when the first length that depends on it is. No length of MSForms does: each is in the
        // library's unit, as one of a VB6 form whose scale is twips.
        var scale = new Lazy<FormScale>(() => map.Members.All(member => member.Unit != PortUnit.ContainerLength) ? FormScale.Twips
            : designed != FormScale.Other && readers.Any(reader => reader.ChangesTheScale()) ? FormScale.Other : designed);
        var project = new PortedProject(IsWholeOnce(map, form, context.Modules),
            new(() => HasAFormInAnotherScale(map, form, context.Modules) ? FormScale.Other : scale.Value),
            new(() => readers.SelectMany(reader => reader.VariablesNamedForAValue()).ToHashSet(StringComparer.OrdinalIgnoreCase)),
            new(() => readers));
        readers = [.. context.Modules.Select(module
            => new FormPortCode(map, described, context, module, form, designer, text, scale, suppresses ?? ((_, _) => false), project, textOf,
                unit ?? new(ProjectScreenUnit.Twips), mixedBy ?? (_ => null))
            {
                Trivia = modules.SelectMany(each => each.Parse.Trivia),
            })];
        var moves = readers.Any(reader => reader._isForm) ? MovesOfHandlers(readers) : HandlerMoves.None;
        var order = context.Modules.Select(module => module.Document.AbsoluteUri).ToList();
        var found = readers.SelectMany(reader => reader.Uses(moves)).DistinctBy(use => (use.Document.AbsoluteUri, use.Range, use.Written))
            .OrderBy(use => order.IndexOf(use.Document.AbsoluteUri)).ThenBy(use => use.Range.Start).ToList();
        // a constant of the library that is written as RDForms' value has no name to write again; and the calls that connect events are said once.
        var replaced = found.SelectMany(use => use.Edits).Where(edit => edit.Instead is not null).ToList();
        var connected = found.Find(use => use.Warning?.Reason == ConnectedEvents);
        // which control is on top is said once too, with each call that changes it: at a control that is the form's, or else where the port of another form does
        // not say what the object is.
        var stacked = found.Where(IsOfTheOrder).ToList();
        var told = stacked.OrderBy(use => use.Warning!.IsOfAnUnknownObject)
            .ThenBy(use => context.Modules.Any(module => module.Document == use.Document && module.Module.AbsoluteUri != form.AbsoluteUri && module.Designer is not null))
            .FirstOrDefault();
        IReadOnlyList<FormCodeUse> uses = [.. found.Where(use => !(use.Edits is [{ Instead: not null } own] && replaced.Any(edit => IsWithin(own, edit)))
            && (use.Warning?.Reason != ConnectedEvents || ReferenceEquals(use, connected)) && (!IsOfTheOrder(use) || ReferenceEquals(use, told)))
            .Select(use => !ReferenceEquals(use, told) ? use
                : use with { Warning = use.Warning! with { Arguments = [string.Join(", ", stacked.SelectMany(each => each.Warning!.Arguments).Distinct())] } })];
        var edits = uses.SelectMany(use => use.Edits).ToList();
        isUnnamed = project.IsWhole && map.Library != FormsPortMap.VB6.Library && !readers.Any(reader => reader.NamesTheLibrary(edits));
        changes = [.. readers.SelectMany(reader => reader.ChangesToTheForm()).Distinct()];
        return uses;

        static bool IsWithin(FormCodeEdit edit, FormCodeEdit outer) => edit.Range != outer.Range && edit.Document.AbsoluteUri == outer.Document.AbsoluteUri
            && outer.Range.Start <= edit.Range.Start && edit.Range.End <= outer.Range.End;
    }

    private static (RenameContext Context, ILookup<SemanticId, (VBClassModuleSymbol Class, Symbol Member)> Described) ReadIn(
        WorkspaceComposition composition, IEnumerable<ParsedModule> modules)
        // a member of a library's class is declared by no scope: it is found by what a name is bound to. Several classes have it: the class and its default
        // interface (CheckBox, _CheckBox), and those of one name in two libraries (VB.CheckBox, MSForms.CheckBox), which the object's own class tells apart.
        => (new RenameContext(composition.Resolver, composition.ScopeTree,
                [.. modules.Select(module => new RenameModule(module.Uri, module.Parse.SyntaxTree!, string.Empty, module.Parse.Designer))]),
            (composition.Symbols ?? []).OfType<VBClassModuleSymbol>().Where(type => type.GetProperty(SymbolProperties.Library) is not null)
                .SelectMany(type => type.Members.Select(member => (Class: type, Member: (Symbol)member))).ToLookup(each => each.Member.SemanticId));

    // a control whose own value, when the code names the control for it (Check1 = 1), ports to others, or to a member of another name.
    private bool HasPortedValue(FormControlDescriptor control)
        => control.Class is { Library: { } library, Name: { } name } && library == _map.Library && PortOfTheValue(name) is not null;

    // what the value of a control named alone ports to, whether the code names the control itself or a variable of its class; none where nothing changes.
    private MemberPort? PortOfTheValue(string legacyClass)
        => _map.MemberOf(legacyClass, ValueMember) is { } port && (port.Value is not null || port.IsRenamed) ? port : null;

    private IEnumerable<FormCodeUse> Uses(HandlerMoves moves)
    {
        _positions = moves.Reads;
        foreach (var node in _module.Syntax.WrittenDescendants())
        {
            switch (node)
            {
                case MemberDeclarationNode procedure when moves.Procedures.TryGetValue(procedure, out var moved):
                    yield return moved with { Reach = FormCodeReach.AnyForm };
                    break;

                // the declaration of a handler's parameter, which the handler's own use writes again or warns about, or the port of its own form does.
                case AsTypeExpressionNode type when _parents[type] is ParameterDeclarationNode declared
                    && (moves.Parameters.Contains(declared) || (ValueTypeOf(declared) is not null && IsOfAHandlerOfItsOwnForm(declared))):
                    break;

                case AsTypeExpressionNode type when IsPortedType(type.TypeName, type.QualifierName, node)
                    || (IsOfRDForms && IsTheLibrary(type.QualifierName)):
                    if (TypeUse(node, type.TypeName, type.QualifierName, FormCodeEffect.Fails, !_project.IsWhole && IsOfItsOwnForm(type)) is { } clause)
                    {
                        yield return clause with { Reach = FormCodeReach.AnyForm };
                    }

                    break;

                case NewExpressionNode { TypeExpression: var made } when TypeNameOf(made) is var (name, library) && IsPortedType(name, library, node)
                    && TypeUse(made, name, library, FormCodeEffect.Fails, isOfItsOwnForm: false) is { } created:
                    yield return created with { Reach = FormCodeReach.AnyForm };
                    break;

                case AsTypeExpressionNode { QualifierName: null } type when ScreenUse(type, type.TypeName, isType: true) is { } screen:
                    yield return screen;
                    break;

                case TypeOfIsExpressionNode { TypeExpression: var tested, Operand: var operand } when TypeNameOf(tested) is var (name, library)
                    && IsPortedType(name, library, node):
                    var isOfItsOwnForm = !_project.IsWhole && _own?.PlacedOf(operand) is Placed.Form or Placed.Control;
                    if (TypeUse(tested, name, library, FormCodeEffect.AnotherResult, isOfItsOwnForm) is { } test)
                    {
                        yield return test with { Reach = FormCodeReach.AnyForm };
                    }

                    break;

                // X or Y of a mouse handler, which RDForms gives in pixels.
                case SimpleNameExpressionNode position when moves.Reads.TryGetValue(position, out var converted):
                    yield return Use(position, position.IdentifierName, Stands(position) ? [] : [converted]);
                    break;

                case SimpleNameExpressionNode name when !IsMemberName(name):
                    if ((ScreenUse(name) ?? NameUse(name) ?? RenamedUse(name, name, receiver: null, moves) ?? MemberUse(name, name, receiver: null)) is { } own)
                    {
                        yield return own with { Reach = ReachOf(name) };
                    }

                    break;

                case MemberAccessExpressionNode access:
                    if ((ScreenLengthUse(access) ?? RenamedUse(access, access.Member, ReceiverOf(access), moves) ?? ParentUse(access) ?? ButtonUse(access) ?? OrderUse(access) ?? AddUse(access) ?? AlignUse(access)
                        ?? MemberUse(access, access.Member, ReceiverOf(access)) ?? RowsUse(access) ?? LibraryUse(access)) is { } used)
                    {
                        yield return used.Reach == FormCodeReach.TheScreen ? used : used with { Reach = ReachOf(ReceiverOf(access)) };
                    }

                    break;

                case DictionaryAccessExpressionNode access when IsPortedValue(access, access.Member.IdentifierName, ReceiverOf(access))
                    && ValueUse(access, access.Member, access.Member.IdentifierName, _valued[access.Member.IdentifierName],
                        ReceiverOf(access), IsTheForm(ReceiverOf(access))) is { } keyed:
                    yield return keyed;
                    break;

                // a ProgID is written again where Controls.Add makes a control of the form of it. A VB6 one names the RDForms class of its name to the form host: any
                // other stands, and a scroll bar's too, which says which way the bar goes, as the name of RDForms' one class does not.
                case LiteralExpressionNode { StaticValue: VBStringValue { Value: var text } } literal when _map.ProgIdOf(text) is { } progId:
                    var addedTo = CollectionAddedTo(literal, out var added);
                    var isAdded = addedTo is not null;
                    var isOfVisualBasic = _map.Library == FormsPortMap.VB6.Library;
                    var hasAScale = isOfVisualBasic && isAdded && HasAScale(progId);
                    if (isAdded && IsOfControlsOfTheForm(addedTo!) && (!isOfVisualBasic || (_isForm && _map.TypeOf(text)?.Orientation is null)))
                    {
                        var inTwips = hasAScale ? TwipsOfAnAddedControl(literal, added) : null;
                        FormCodeEdit written = new(node.SourceLocation.Uri, node.SourceLocation.Range, "", "", $"\"{progId}\"");
                        yield return Use(node, $"\"{text}\"", inTwips is { } scaled ? [written, scaled] : [written],
                            !isOfVisualBasic ? AddWarning(added) : hasAScale && inTwips is null ? new(FormCodeEffect.AnotherResult, "AddedScale") : null);
                    }
                    else if (hasAScale && MayBeControlsOfTheForm(addedTo!))
                    {
                        yield return Use(node, $"\"{text}\"", [],
                            new(FormCodeEffect.AnotherResult, "AddedScale") { IsOfAnUnknownObject = !IsOfControlsOfTheForm(addedTo!) });
                    }
                    else if (!isOfVisualBasic && (!isAdded || MayBeControlsOfTheForm(addedTo!)))
                    {
                        yield return Use(node, $"\"{text}\"", [], new(FormCodeEffect.Fails, "Renamed", text, progId));
                    }

                    break;

                case LiteralExpressionNode { StaticValue: VBStringValue { Value: var window } }
                    when string.Equals(window, _map.FormWindowClass, StringComparison.OrdinalIgnoreCase):
                    yield return Use(node, $"\"{window}\"", [], new(FormCodeEffect.AnotherResult, "WindowClass", window));
                    break;

                case LiteralExpressionNode { StaticValue: VBStringValue { Value: var bar } } when WarningOfAScrollBarsName(bar) is { } told:
                    yield return Use(node, $"\"{bar}\"", [], told);
                    break;

                // a handler the port renames, named by a string (CallByName Me, "Check1_Click"): what the string names is not known. In another module that has
                // a procedure of that name, as every UserForm may have a UserForm_Initialize, it is taken for the module's own. One that is printed names
                // nothing.
                case LiteralExpressionNode { StaticValue: VBStringValue { Value: var named } } when moves.OldNames.ContainsKey(named)
                    && _parents[node] is not PrintOutputItemNode && (NewNameOf(named, moves) is not null || !Declares(named)):
                    yield return Use(node, $"\"{named}\"", [], Renamed(named, moves));
                    break;

                case ExternalMemberDeclarationNode connecting when IsOfRDForms && ConnectsEvents(connecting):
                    yield return Use(node, connecting.Name, [], new(FormCodeEffect.NeverRuns, ConnectedEvents, connecting.Name));
                    break;

                case LiteralExpressionNode number when NumberUse(number) is { } length:
                    yield return length;
                    break;

                case GraphicsMethodStatementNode drawn when ScaleUse(drawn) is { } reset:
                    yield return reset;
                    break;

                case IndexExpressionNode call when NamedUse(call, call.Callee, call.Arguments) is { } named:
                    yield return named;
                    break;

                case CallStatementNode call when (NamedUse(call, call.Callee, call.Arguments) ?? ShowUse(call) ?? LoadUse(call)) is { } called:
                    yield return called;
                    break;
            }
        }
    }

    private FormCodeReach ReachOf(ExpressionNode? read) => IsOfAClassWrittenAgain(read) ? FormCodeReach.AnyForm : FormCodeReach.TheForm;

    // shlwapi exports the function by its ordinal alone, so a Declare has the ordinal as its Alias, and any name.
    private bool ConnectsEvents(ExternalMemberDeclarationNode declared)
        => _map.Library != FormsPortMap.VB6.Library
            && string.Equals(Path.GetFileNameWithoutExtension(declared.Library), "shlwapi", StringComparison.OrdinalIgnoreCase)
            && (declared.Alias == ConnectingOrdinal || string.Equals(declared.Alias ?? declared.Name, ConnectingFunction, StringComparison.OrdinalIgnoreCase));

    private static FormCodeUse Use(SyntaxNode node, string written, IReadOnlyList<FormCodeEdit> edits, FormCodeWarning? warning = null)
        => new(node.SourceLocation.Uri, node.SourceLocation.Range, written, edits, warning);

    private static string Qualified(string name, string? library) => library is null ? name : $"{library}.{name}";

    private static (string Name, string? Library)? TypeNameOf(ExpressionNode type) => type switch
    {
        SimpleNameExpressionNode name => (name.IdentifierName, null),
        MemberAccessExpressionNode { Owner: SimpleNameExpressionNode library } access => (access.Member.IdentifierName, library.IdentifierName),
        _ => null,
    };

    private bool IsPortedType(string name, string? library, SyntaxNode node)
        => TypeOf(name, library) is not null
            && (library is not null || _context.Resolver.ResolveType(name, ScopeKind.Local, ScopeOf(node)).Symbol is not { } type || PortedClassOf(type) is not null);

    // the map's type of a name the code writes, after its library or alone: VB6's map has a common control, the ProgressBar, of two other libraries.
    private TypePort? TypeOf(string name, string? library)
        => library is not null ? _map.TypeOf($"{library}.{name}")
            : _map.TypeOf(name) ?? _map.Types.FirstOrDefault(type => string.Equals(type.LegacyName, name, StringComparison.OrdinalIgnoreCase));

    // the name the map has a class by: its own library's alone, and another's after its library. None for a class it does not port.
    private string? PortedClassOf(string? library, string name)
        => library is null || TypeOf(name, library) is not { } type ? null
            : Qualified(type.LegacyName, type.LegacyLibrary == _map.Library ? null : type.LegacyLibrary);

    private string? PortedClassOf(Symbol type) => PortedClassOf(type.GetProperty(SymbolProperties.Library), type.Name);

    private Uri ScopeOf(SyntaxNode node) => NameOccurrences.ScopeOf(_context, _module, node.SourceLocation.Range.Start).Uri;

    private bool IsPortedMember(ExpressionNode node, string name, ExpressionNode? receiver)
    {
        // what is said of a Screen that is not VB's stands for its lengths.
        if (!_members.Contains(name) || (_ends.Contains(name) && IsAFramedLine(receiver) == false)
            || (receiver is SimpleNameExpressionNode screen && IsAScreenWithNoVB(screen, screen.IdentifierName)))
        {
            return false;
        }

        // a name written alone that is bound to nothing is a variable that is not declared, unless the form has a member of the name.
        if (_bindings.Value(node) is not { } binding)
        {
            return (receiver is not null || IsPorted(_map.MemberOf(FormClass, name))) && MayBeOfTheForm(receiver);
        }

        if (_described.Contains(binding))
        {
            return PortedClassesOf(binding, name).Any() && MayBeOfTheForm(receiver);
        }

        // a member that a form's class has of the library's, such as its Left, is the form's own.
        return NameOccurrences.SymbolOf(_context, binding) is { } own && IsAFormsMember(own) && IsOfTheForm(own) && IsPorted(_map.MemberOf(FormClass, name));
    }

    private static bool IsAnEnd(MemberPort member) => member.Unit == PortUnit.ContainerScaleLength;

    // the Lines of the form that are in a control with no scale of its own.
    private IEnumerable<FormControlDescriptor> FramedLines()
        => (_designer?.AllControls() ?? [])
            .Where(control => control.Class.Name is not null && ModelOf(ClassOf(control.Class))?.Property(ScaleModeMember) is null)
            .SelectMany(container => container.Children)
            .Where(held => held.Class.Name is not null && _ends.Any(end => _map.MemberOf(ClassOf(held.Class), end) is { } member && IsAnEnd(member)));

    // whether the object is a Line in a Frame, for a control of the form that the code names; none where that is not known, or where only some elements of a
    // control array are.
    private bool? IsAFramedLine(ExpressionNode? receiver)
        => receiver is not null && SymbolOf(CalleeOf(receiver)) is { } control && control.GetProperty(SymbolProperties.DesignerControl) && IsOfTheForm(control)
            && ControlsNamed(control.Name).Select(_framedLines.Contains).Distinct().ToList() is [var isFramed]
            ? isFramed
            : null;

    // the classes a member is of that the map ports it for. The map gives a member of every control to a class it has no member of: one it does not port, as
    // VB's Screen, is not a control, and its Width stands.
    private IEnumerable<string> PortedClassesOf(SemanticId member, string name)
        => _described[member].Select(each => PortedClassOf(each.Class)).OfType<string>().Where(of => IsPorted(_map.MemberOf(of, name)));

    private bool MayBeOfTheForm(ExpressionNode? receiver) => !IsOfAnotherClass(receiver) && (_isForm || !IsOfAnotherForm(receiver));

    private string FormClass => _map.Library == FormDesigner.MSFormsLibrary ? "UserForm" : "Form";

    private static bool IsAFormsMember(Symbol symbol)
        => symbol.GetProperty(SymbolProperties.ExternalTarget) is not null && !symbol.GetProperty(SymbolProperties.DesignerControl)
            && symbol.GetProperty(SymbolProperties.Library) is null;

    // an object that is declared as a class of another library, or of the project, and not as a form's, is not a control of the form.
    private bool IsOfAnotherClass(ExpressionNode? receiver)
        => receiver is not null && SymbolOf(CalleeOf(receiver)) is { } symbol
            && (symbol.GetProperty(SymbolProperties.DesignerControl)
                ? !IsOfTheForm(symbol)
                : IsDeclaredAsRDForms(symbol) || (symbol is ITypedSymbol { ResolvedType: VBClassType { Symbol: var type } } && !IsOfLibrary(type)
                    && PortedClassOf(type) is null && type.Uri.AbsoluteUri != _form.AbsoluteUri));

    // declared As RDForms.Form in a project that has no RDForms form yet, and so not its library: the port of another project that lists the module wrote it.
    private static bool IsDeclaredAsRDForms(Symbol? symbol)
        => (symbol as ITypedSymbol)?.ResolvedType switch
        {
            VBUnresolvedType type => IsOne(type),
            VBArrayType { ItemType: VBUnresolvedType type } => IsOne(type),
            _ => false,
        };

    private static bool IsOne(VBUnresolvedType type) => type.DeclaredName.StartsWith($"{RDFormsLibraries.RDForms}.", StringComparison.OrdinalIgnoreCase);

    private static ExpressionNode CalleeOf(ExpressionNode expression) => expression is IndexExpressionNode index ? CalleeOf(index.Callee) : expression;

    // in a module that is not the form's: its own members, its own controls, and another form or its controls, named as such.
    private bool IsOfAnotherForm(ExpressionNode? receiver)
    {
        if (receiver is not null && IsOfAClassWrittenAgain(receiver))
        {
            return false;
        }

        if (receiver is null or InstanceExpressionNode || _own?.PlacedOf(receiver) is Placed.Form or Placed.Control)
        {
            return true;
        }

        return SymbolOf(CalleeOf(receiver)) switch
        {
            VBClassModuleSymbol type => type.Uri.AbsoluteUri != _form.AbsoluteUri,
            VBPredeclaredInstanceSymbol { ClassModule: var type } => type.Uri.AbsoluteUri != _form.AbsoluteUri,
            ITypedSymbol { ResolvedType: VBClassType { Symbol: var type } } when type.GetProperty(SymbolProperties.Library) is null
                => type.Uri.AbsoluteUri != _form.AbsoluteUri,
            { } control when control.GetProperty(SymbolProperties.DesignerControl) => !IsOfTheForm(control),
            _ => false,
        };
    }

    // the name is a control's that the form has, alone or after an object that is the form or may be.
    private bool IsPortedValue(ExpressionNode node, string name, ExpressionNode? receiver)
        => _valued.ContainsKey(name) && MayBeOfTheForm(receiver)
            && (SymbolOf(node) is not { } symbol || (symbol.GetProperty(SymbolProperties.DesignerControl) && IsOfTheForm(symbol)));

    // the element of an array of controls whose name the node is, or the node.
    private SyntaxNode ElementOf(SyntaxNode node)
    {
        while (_parents[node] is IndexExpressionNode element && ReferenceEquals(element.Callee, node))
        {
            node = element;
        }

        return node;
    }

    private bool IsControls(ExpressionNode expression) => IsAVariableOfControls(expression) || expression switch
    {
        SimpleNameExpressionNode name => string.Equals(name.IdentifierName, ControlsCollection, StringComparison.OrdinalIgnoreCase),
        MemberAccessExpressionNode access => string.Equals(access.Member.IdentifierName, ControlsCollection, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    // a variable that holds the Controls of a ported form, by the class it is declared as.
    private bool IsAVariableOfControls(ExpressionNode expression)
        => IsOfAClassWrittenAgain(expression) && ClassTypeOf(SymbolOf(CalleeOf(expression)))?.Symbol.Name == ControlsCollection;

    private static string? TextOf(ExpressionNode argument)
        => GivenBy(argument) is LiteralExpressionNode { StaticValue: VBStringValue text } ? text.Value : null;

    // the object a member is of: what is before its dot, or the object of the With block it is in; none for the module's own.
    private ExpressionNode? ReceiverOf(MemberAccessExpressionNode access) => access.Owner ?? WithObjectOf(access);

    private ExpressionNode? ReceiverOf(DictionaryAccessExpressionNode access) => access.Owner ?? WithObjectOf(access);

    private ExpressionNode? WithObjectOf(SyntaxNode within)
    {
        while (_parents.TryGetValue(within, out var outer))
        {
            if (outer is WithStatementNode with && !ReferenceEquals(with.WithExpression, within))
            {
                return with.WithExpression;
            }

            within = outer;
        }

        return null;
    }

    private bool IsMemberName(SimpleNameExpressionNode name) => _parents[name] switch
    {
        MemberAccessExpressionNode access => ReferenceEquals(access.Member, name),
        DictionaryAccessExpressionNode access => ReferenceEquals(access.Member, name),
        _ => false,
    };

    private bool IsOfLibrary(Symbol symbol)
        => string.Equals(symbol.GetProperty(SymbolProperties.Library), _map.Library, StringComparison.OrdinalIgnoreCase);

    private bool IsOfTheForm(Symbol symbol) => NameOccurrences.ModuleOf(symbol.Uri).AbsoluteUri == _form.AbsoluteUri;

    private Symbol? SymbolOf(ExpressionNode node)
        => _bindings.Value(node) is not { } binding ? null
            : _described[binding].Select(each => each.Member).OrderByDescending(IsOfLibrary).FirstOrDefault() ?? NameOccurrences.SymbolOf(_context, binding);
}
