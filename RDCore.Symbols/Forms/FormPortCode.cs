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
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Immutable;

namespace RDCore.Symbols;

// where the code of a project has to change for a form to work once it is ported: the place, the name as it is written there, and the edits that change it;
// none when the port does not rewrite it, and an empty list when what is written stands, with a warning where RDForms does it differently.
internal sealed record class FormCodeUse(Uri Document, SourceRange Range, string Written, IReadOnlyList<FormCodeEdit>? Edits, FormCodeWarning? Warning = null);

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
    // the reasons that hold only if an object, which the port of the form does not know, is the form's.
    public static readonly string[] OfAnUnknownObject = ["LengthGiven", "LengthRead", "LengthInAScale"];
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

    // what a control with a value is worth where the code names the control alone: VB describes it as a hidden _Default.
    private const string ValueMember = "Value";

    private readonly FormsPortMap _map;
    private readonly ILookup<SemanticId, (VBClassModuleSymbol Class, Symbol Member)> _described;
    private readonly RenameContext _context;
    private readonly RenameModule _module;
    private readonly bool _isForm;
    private readonly Uri _form;
    private readonly FormDescriptor? _designer;
    private readonly IReadOnlySet<string> _members;
    private readonly IReadOnlySet<string> _valued;
    private readonly IReadOnlyDictionary<SyntaxNode, SyntaxNode> _parents;
    private readonly Lazy<Func<ExpressionNode, SemanticId?>> _bindings;
    private readonly string[] _lines;
    private readonly Lazy<FormScale> _scale;

    // the line ending of the form's file, which a procedure the port writes there ends its lines with.
    private readonly string _newLine;

    // whether a map row's NeverRaisedWhen holds for the control of a name (a ListBox of MSForms whose MultiSelect is not 0 raises no Click): its handler
    // of that event never ran, and is renamed <name>_Legacy, called by nothing.
    private readonly Func<string, EventSuppression, bool> _suppresses;

    // the module read for a form of its own, which is not the one that is ported; none for a module of another kind.
    private readonly FormPortCode? _own;

    private FormPortCode(FormsPortMap map, ILookup<SemanticId, (VBClassModuleSymbol Class, Symbol Member)> described, RenameContext context,
        RenameModule module, Uri form, FormDescriptor? designer, string text, Lazy<FormScale> scale, Func<string, EventSuppression, bool> suppresses)
    {
        (_map, _described, _context, _module, _form, _designer, _scale, _suppresses) = (map, described, context, module, form, designer, scale, suppresses);
        _isForm = module.Module.AbsoluteUri == form.AbsoluteUri;
        _lines = _isForm && text.Length > 0 ? [.. text.Split('\n').Select(line => line.TrimEnd('\r'))] : [];
        _newLine = text.Contains('\n') && !text.Contains("\r\n", StringComparison.Ordinal) ? "\n" : "\r\n";
        _members = map.Members.Select(member => member.LegacyName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _valued = (designer?.AllControls() ?? []).Where(HasPortedValue).Select(control => control.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _parents = module.Syntax.WrittenParents();
        // a module that writes none of the names is not analyzed.
        _bindings = new(() => NameOccurrences.BindingsOf(context, module));
        _own = !_isForm && module.Designer is { } its
            ? new FormPortCode(map, described, context, module, module.Module, its, string.Empty, scale, (_, _) => false)
            : null;
    }

    // the uses in the order of the modules, and of the text of each. text is the form's file; designed, the scale its designer gives its controls. Code that
    // sets a scale makes the factor of a control's lengths unknown: they are not rewritten then. designer is null when the form's controls could not be read:
    // their names are not known. suppresses tells whether a map row's NeverRaisedWhen holds for the form's control of a name; none does where it is not given.
    public static IReadOnlyList<FormCodeUse> UsesOf(FormsPortMap map, Uri form, FormDescriptor? designer, string text, FormScale designed,
        IReadOnlyList<ParsedModule> modules, WorkspaceComposition composition, Func<string, EventSuppression, bool>? suppresses = null)
    {
        var context = new RenameContext(composition.Resolver, composition.ScopeTree,
            [.. modules.Select(module => new RenameModule(module.Uri, module.Parse.SyntaxTree!, string.Empty, module.Parse.Designer))]);

        // a member of a library's class is declared by no scope: it is found by what a name is bound to. Several classes have it: the class and its default
        // interface (CheckBox, _CheckBox), and those of one name in two libraries (VB.CheckBox, MSForms.CheckBox), which the object's own class tells apart.
        var described = (composition.Symbols ?? []).OfType<VBClassModuleSymbol>().Where(type => type.GetProperty(SymbolProperties.Library) is not null)
            .SelectMany(type => type.Members.Select(member => (Class: type, Member: (Symbol)member))).ToLookup(each => each.Member.SemanticId);
        FormPortCode[] readers = [];
        // any module may set the scale: they are read for it once, when the first length that depends on it is.
        var scale = new Lazy<FormScale>(() => designed != FormScale.Other && readers.Any(reader => reader.ChangesTheScale()) ? FormScale.Other : designed);
        readers = [.. context.Modules.Select(module => new FormPortCode(map, described, context, module, form, designer, text, scale, suppresses ?? ((_, _) => false)))];
        var moves = readers.FirstOrDefault(reader => reader._isForm)?.MovesOfHandlers() ?? HandlerMoves.None;
        var uses = readers.SelectMany(reader => reader.Uses(moves)).ToList();
        var order = context.Modules.Select(module => module.Document.AbsoluteUri).ToList();
        return [.. uses.DistinctBy(use => (use.Document.AbsoluteUri, use.Range, use.Written))
            .OrderBy(use => order.IndexOf(use.Document.AbsoluteUri)).ThenBy(use => use.Range.Start)];
    }

    // a control whose own value, when the code names the control for it (Check1 = 1), ports to others.
    private bool HasPortedValue(FormControlDescriptor control)
        => control.Class is { Library: { } library, Name: { } name } && library == _map.Library && _map.MemberOf(name, ValueMember)?.Value is not null;

    private IEnumerable<FormCodeUse> Uses(HandlerMoves moves)
    {
        foreach (var node in _module.Syntax.WrittenDescendants())
        {
            switch (node)
            {
                case MemberDeclarationNode procedure when _isForm && moves.Procedures.TryGetValue(procedure, out var moved):
                    foreach (var use in moved)
                    {
                        yield return use;
                    }

                    break;

                case MemberDeclarationNode procedure when _isForm && procedure.MemberKind.IsProcedure() && IsPortedHandler(procedure.Name):
                    yield return Use(procedure.NameRange ?? procedure.SourceLocation.Range, node, procedure.Name);
                    break;

                // the declaration of a handler's parameter that the port writes again, as the handler's own use does.
                case AsTypeExpressionNode type when _parents[type] is ParameterDeclarationNode declared && moves.Parameters.Contains(declared):
                    break;

                case AsTypeExpressionNode type when IsPortedType(type.TypeName, type.QualifierName, node) && !IsOfItsOwnForm(type):
                    yield return Use(node, Qualified(type.TypeName, type.QualifierName), TypeEdits(node, type.TypeName));
                    break;

                case NewExpressionNode { TypeExpression: var created } when TypeNameOf(created) is var (name, library) && IsPortedType(name, library, node):
                    yield return Use(created, Qualified(name, library), TypeEdits(created, name));
                    break;

                case TypeOfIsExpressionNode { TypeExpression: var tested, Operand: var operand } when TypeNameOf(tested) is var (name, library)
                    && IsPortedType(name, library, node) && _own?.PlacedOf(operand) is null or Placed.Unknown:
                    yield return Use(tested, Qualified(name, library), TypeEdits(tested, name));
                    break;

                case SimpleNameExpressionNode name when !IsMemberName(name):
                    if ((RenamedUse(name, name, receiver: null, moves) ?? MemberUse(name, name, receiver: null)) is { } own)
                    {
                        yield return own;
                    }

                    break;

                case MemberAccessExpressionNode access:
                    if ((RenamedUse(access, access.Member, ReceiverOf(access), moves) ?? MemberUse(access, access.Member, ReceiverOf(access))) is { } used)
                    {
                        yield return used;
                    }

                    break;

                case DictionaryAccessExpressionNode access when IsPortedValue(access, access.Member.IdentifierName):
                    yield return Use(access.Member, access.Member.IdentifierName);
                    break;

                // a VB6 ProgID names the RDForms class of its name to the form host: only Controls.Add's is written again, where it makes a control of the form.
                case LiteralExpressionNode { StaticValue: VBStringValue { Value: var text } } literal when _map.ProgIdOf(text) is { } progId:
                    if (_map.Library != FormsPortMap.VB6.Library)
                    {
                        yield return Use(node, $"\"{text}\"");
                    }
                    else if (IsAddedToTheForm(literal))
                    {
                        yield return Use(node, $"\"{text}\"", [new(node.SourceLocation.Uri, node.SourceLocation.Range, "", "", $"\"{progId}\"")]);
                    }

                    break;

                case LiteralExpressionNode { StaticValue: VBStringValue { Value: var window } }
                    when string.Equals(window, _map.FormWindowClass, StringComparison.OrdinalIgnoreCase):
                    yield return Use(node, $"\"{window}\"");
                    break;

                // a handler the port renames, named by a string (CallByName Me, "Check1_Click"): what the string names is not known.
                case LiteralExpressionNode { StaticValue: VBStringValue { Value: var named } } when moves.OldNames.ContainsKey(named):
                    yield return Use(node, $"\"{named}\"");
                    break;

                case IndexExpressionNode call when IsComputed(call, call.Callee, call.Arguments) is { } written:
                    yield return Use(node, written);
                    break;

                case CallStatementNode call when IsComputed(call, call.Callee, call.Arguments) is { } written:
                    yield return Use(node, written);
                    break;

                case UnbuiltExpressionTriviaNode unbuilt:
                    foreach (var name in unbuilt.Names.Where(name => _members.Contains(name.Name) || moves.OldNames.ContainsKey(name.Name)))
                    {
                        yield return Use(name.Range, node, name.Name);
                    }

                    break;
            }
        }
    }

    private static FormCodeUse Use(SyntaxNode node, string written, IReadOnlyList<FormCodeEdit>? edits = null, FormCodeWarning? warning = null)
        => new(node.SourceLocation.Uri, node.SourceLocation.Range, written, edits, warning);

    private static FormCodeUse Use(SourceRange range, SyntaxNode node, string written) => new(node.SourceLocation.Uri, range, written, null);

    private static string Qualified(string name, string? library) => library is null ? name : $"{library}.{name}";

    // the procedure handles an event of the form, or of one of its controls, by its name (MS-VBAL §5.3.1.8); of any object, when the controls are not known:
    // no designer, or a UserForm without its .frx, whose designer has no controls.
    private bool IsPortedHandler(string procedure)
        => _designer is null or { IsMissingState: true }
            ? procedure.LastIndexOf('_') is > 0 and var at && _map.Events.Any(raised
                => ChangesItsHandler(raised) && procedure.AsSpan(at + 1).Equals(raised.LegacyName, StringComparison.OrdinalIgnoreCase))
            : SourcesOf(procedure).Any(source => _map.HandlerObjectOf(source.Name) is not null
                || (_map.EventOf(source.Class, procedure[(source.Name.Length + 1)..]) is { } handled && ChangesItsHandler(handled)));

    // RDForms raises a mouse event's X and Y in twips, and a form's in its scale, as a VB6 form's code expects them.
    private bool ChangesItsHandler(EventPort handled)
        => _map.LegacyUnit != LegacyUnit.Twips || handled.IsRenamed || handled.Parameters.Any(parameter => parameter.IsAdded);

    private static (string Name, string? Library)? TypeNameOf(ExpressionNode type) => type switch
    {
        SimpleNameExpressionNode name => (name.IdentifierName, null),
        MemberAccessExpressionNode { Owner: SimpleNameExpressionNode library } access => (access.Member.IdentifierName, library.IdentifierName),
        _ => null,
    };

    private bool IsPortedType(string name, string? library, SyntaxNode node)
        => _map.TypeOf(name) is not null
            && (library is not null
                ? string.Equals(library, _map.Library, StringComparison.OrdinalIgnoreCase)
                : _context.Resolver.ResolveType(name, ScopeKind.Local, ScopeOf(node)).Symbol is not { } type || IsOfLibrary(type));

    private Uri ScopeOf(SyntaxNode node) => NameOccurrences.ScopeOf(_context, _module, node.SourceLocation.Range.Start).Uri;

    private bool IsPortedMember(ExpressionNode node, string name, ExpressionNode? receiver)
    {
        if (!_members.Contains(name))
        {
            return false;
        }

        if (_bindings.Value(node) is not { } binding)
        {
            return MayBeOfTheForm(receiver);
        }

        if (_described.Contains(binding))
        {
            return _described[binding].Any(each => IsOfLibrary(each.Class) && _map.MemberOf(each.Class.Name, name) is not null) && MayBeOfTheForm(receiver);
        }

        // a member that a form's class has of the library's, such as its Left, is the form's own.
        return NameOccurrences.SymbolOf(_context, binding) is { } own && IsAFormsMember(own) && IsOfTheForm(own) && _map.MemberOf(FormClass, name) is not null;
    }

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
                : symbol is ITypedSymbol { ResolvedType: VBClassType { Symbol: var type } } && !IsOfLibrary(type) && type.Uri.AbsoluteUri != _form.AbsoluteUri);

    private static ExpressionNode CalleeOf(ExpressionNode expression) => expression is IndexExpressionNode index ? CalleeOf(index.Callee) : expression;

    // in a module that is not the form's: its own members, its own controls, and another form or its controls, named as such.
    private bool IsOfAnotherForm(ExpressionNode? receiver)
    {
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

    // the control is used for its value: named where its object is not what is asked for.
    private bool IsPortedValue(ExpressionNode node, string name)
    {
        if (!_valued.Contains(name)
            || (SymbolOf(node) is { } symbol && !(symbol.GetProperty(SymbolProperties.DesignerControl) && IsOfTheForm(symbol))))
        {
            return false;
        }

        SyntaxNode used = node;
        while (_parents[used] is IndexExpressionNode element && ReferenceEquals(element.Callee, used))
        {
            used = element;
        }

        return IsUsedForItsValue(used);
    }

    private bool IsUsedForItsValue(SyntaxNode used) => _parents[used] switch
    {
        MemberAccessExpressionNode access => !ReferenceEquals(access.Owner, used),
        WithStatementNode with => !ReferenceEquals(with.WithExpression, used),
        AssignmentStatementNode assignment => assignment.Kind != AssignmentKind.Set,
        _ => true,
    };

    // a member or a class named by a value the code computes, or by a string: CallByName's member, the class Controls.Add makes, and the value of
    // a control found by its name (Controls("Check1") = 1).
    private string? IsComputed(SyntaxNode call, ExpressionNode callee, ImmutableArray<ExpressionNode> arguments)
    {
        var name = callee switch
        {
            SimpleNameExpressionNode simple => simple.IdentifierName,
            MemberAccessExpressionNode access => access.Member.IdentifierName,
            _ => null,
        };
        if (string.Equals(name, CallByName, StringComparison.OrdinalIgnoreCase) && arguments.Length > 1)
        {
            return TextOf(arguments[1]) is { } member && !_members.Contains(member) ? null : CallByName;
        }

        if (string.Equals(name, AddMethod, StringComparison.OrdinalIgnoreCase) && arguments.Length > 0
            && callee is MemberAccessExpressionNode { } added && ReceiverOf(added) is { } collection && IsControls(collection))
        {
            return TextOf(arguments[0]) is null && _map.Library != FormsPortMap.VB6.Library ? $"{ControlsCollection}.{AddMethod}" : null;
        }

        return IsControls(callee) && arguments is [var key] && TextOf(key) is { } control && _valued.Contains(control) && IsUsedForItsValue(call)
            ? control
            : null;
    }

    private static bool IsControls(ExpressionNode expression) => expression switch
    {
        SimpleNameExpressionNode name => string.Equals(name.IdentifierName, ControlsCollection, StringComparison.OrdinalIgnoreCase),
        MemberAccessExpressionNode access => string.Equals(access.Member.IdentifierName, ControlsCollection, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static string? TextOf(ExpressionNode argument)
        => (argument is NamedArgumentNode named ? named.Value : argument) is LiteralExpressionNode { StaticValue: VBStringValue text } ? text.Value : null;

    // the object a member is of: what is before its dot, or the object of the With block it is in; none for the module's own.
    private ExpressionNode? ReceiverOf(MemberAccessExpressionNode access)
    {
        if (access.Owner is { } owner)
        {
            return owner;
        }

        SyntaxNode within = access;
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
