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

// where the code of a project has to change for a form to work once it is ported: the place, and the name as it is written there.
internal readonly record struct FormCodeUse(Uri Document, SourceRange Range, string Written);

// the code FormsPortMap has an entry for, in the form's module and in the others: a type, a member or a ProgID of the form's library, and a procedure that
// handles an event whose handlers port to another name, other parameters or another unit. A name is taken for what it is bound to; one that is bound to
// nothing, as a late-bound member is, may be the form's and counts. In another module, what is shown to be another form's does not.
internal sealed class FormPortCode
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

    private FormPortCode(FormsPortMap map, ILookup<SemanticId, (VBClassModuleSymbol Class, Symbol Member)> described, RenameContext context, RenameModule module, Uri form, FormDescriptor? designer)
    {
        (_map, _described, _context, _module, _form, _designer) = (map, described, context, module, form, designer);
        _isForm = module.Module.AbsoluteUri == form.AbsoluteUri;
        _members = map.Members.Select(member => member.LegacyName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _valued = (designer?.AllControls() ?? []).Where(HasPortedValue).Select(control => control.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _parents = module.Syntax.WrittenParents();
        // a module that writes none of the names is not analyzed.
        _bindings = new(() => NameOccurrences.BindingsOf(context, module));
    }

    // the uses in the order of the modules, and of the text of each. designer is null when the form's controls could not be read: their names are not known.
    public static IReadOnlyList<FormCodeUse> UsesOf(
        FormsPortMap map, Uri form, FormDescriptor? designer, IReadOnlyList<ParsedModule> modules, WorkspaceComposition composition)
    {
        var context = new RenameContext(composition.Resolver, composition.ScopeTree,
            [.. modules.Select(module => new RenameModule(module.Uri, module.Parse.SyntaxTree!, string.Empty, module.Parse.Designer))]);

        // a member of a library's class is declared by no scope: it is found by what a name is bound to. Several classes have it: the class and its default
        // interface (CheckBox, _CheckBox), and those of one name in two libraries (VB.CheckBox, MSForms.CheckBox), which the object's own class tells apart.
        var described = (composition.Symbols ?? []).OfType<VBClassModuleSymbol>().Where(type => type.GetProperty(SymbolProperties.Library) is not null)
            .SelectMany(type => type.Members.Select(member => (Class: type, Member: (Symbol)member))).ToLookup(each => each.Member.SemanticId);
        return [.. context.Modules.SelectMany(module => new FormPortCode(map, described, context, module, form, designer).Uses()
            .Distinct().OrderBy(use => use.Document.AbsoluteUri, StringComparer.Ordinal).ThenBy(use => use.Range.Start))];
    }

    // a control whose own value, when the code names the control for it (Check1 = 1), ports to others.
    private bool HasPortedValue(FormControlDescriptor control)
        => control.Class is { Library: { } library, Name: { } name } && library == _map.Library && _map.MemberOf(name, ValueMember)?.Value is not null;

    private IEnumerable<FormCodeUse> Uses()
    {
        foreach (var node in _module.Syntax.WrittenDescendants())
        {
            switch (node)
            {
                case MemberDeclarationNode procedure when _isForm && procedure.MemberKind.IsProcedure() && IsPortedHandler(procedure.Name):
                    yield return Use(procedure.NameRange ?? procedure.SourceLocation.Range, node, procedure.Name);
                    break;

                case AsTypeExpressionNode type when IsPortedType(type.TypeName, type.QualifierName, node):
                    yield return Use(node, Qualified(type.TypeName, type.QualifierName));
                    break;

                case NewExpressionNode { TypeExpression: var created } when TypeNameOf(created) is var (name, library) && IsPortedType(name, library, node):
                    yield return Use(created, Qualified(name, library));
                    break;

                case TypeOfIsExpressionNode { TypeExpression: var tested } when TypeNameOf(tested) is var (name, library) && IsPortedType(name, library, node):
                    yield return Use(tested, Qualified(name, library));
                    break;

                case SimpleNameExpressionNode name when !IsMemberName(name):
                    if (IsPortedMember(name, name.IdentifierName, receiver: null) || IsPortedValue(name, name.IdentifierName))
                    {
                        yield return Use(name, name.IdentifierName);
                    }

                    break;

                case MemberAccessExpressionNode access:
                    if (IsPortedMember(access, access.Member.IdentifierName, ReceiverOf(access)) || IsPortedValue(access, access.Member.IdentifierName))
                    {
                        yield return Use(access.Member, access.Member.IdentifierName);
                    }

                    break;

                case DictionaryAccessExpressionNode access when IsPortedValue(access, access.Member.IdentifierName):
                    yield return Use(access.Member, access.Member.IdentifierName);
                    break;

                case LiteralExpressionNode { StaticValue: VBStringValue { Value: var text } }
                    when _map.ProgIdOf(text) is not null || string.Equals(text, _map.FormWindowClass, StringComparison.OrdinalIgnoreCase):
                    yield return Use(node, $"\"{text}\"");
                    break;

                case IndexExpressionNode call when IsComputed(call, call.Callee, call.Arguments) is { } written:
                    yield return Use(node, written);
                    break;

                case CallStatementNode call when IsComputed(call, call.Callee, call.Arguments) is { } written:
                    yield return Use(node, written);
                    break;

                case UnbuiltExpressionTriviaNode unbuilt:
                    foreach (var name in unbuilt.Names.Where(name => _members.Contains(name.Name)))
                    {
                        yield return Use(name.Range, node, name.Name);
                    }

                    break;
            }
        }
    }

    private static FormCodeUse Use(SyntaxNode node, string written) => Use(node.SourceLocation.Range, node, written);

    private static FormCodeUse Use(SourceRange range, SyntaxNode node, string written) => new(node.SourceLocation.Uri, range, written);

    private static string Qualified(string name, string? library) => library is null ? name : $"{library}.{name}";

    // the procedure handles an event of the form, or of one of its controls, by its name (MS-VBAL §5.3.1.8); of any object, when the controls are not known.
    private bool IsPortedHandler(string procedure)
        => _designer is null
            ? procedure.LastIndexOf('_') is > 0 and var at && _map.Events.Any(raised => procedure.AsSpan(at + 1).Equals(raised.LegacyName, StringComparison.OrdinalIgnoreCase))
            : _designer.AllControls().Select(control => (control.Name, Class: control.Class.Name))
            .Append((Name: _designer.Class.Name ?? string.Empty, Class: _designer.Class.Name))
            .Any(source => source is { Name.Length: > 0, Class: { } type }
                && procedure.StartsWith($"{source.Name}_", StringComparison.OrdinalIgnoreCase)
                && (_map.EventOf(type, procedure[(source.Name.Length + 1)..]) is not null || _map.HandlerObjectOf(source.Name) is not null));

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

    // an object that is declared as a class of another library, or of the project, and not as a form's, is no control of the form.
    private bool IsOfAnotherClass(ExpressionNode? receiver)
        => receiver is not null && SymbolOf(CalleeOf(receiver)) is { } symbol
            && (symbol.GetProperty(SymbolProperties.DesignerControl)
                ? !IsOfTheForm(symbol)
                : symbol is ITypedSymbol { ResolvedType: VBClassType { Symbol: var type } } && !IsOfLibrary(type) && type.Uri.AbsoluteUri != _form.AbsoluteUri);

    private static ExpressionNode CalleeOf(ExpressionNode expression) => expression is IndexExpressionNode index ? CalleeOf(index.Callee) : expression;

    // in a module that is not the form's: its own members, its own controls, and another form or its controls, named as such.
    private bool IsOfAnotherForm(ExpressionNode? receiver)
    {
        if (receiver is null or InstanceExpressionNode)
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
            return TextOf(arguments[0]) is null ? $"{ControlsCollection}.{AddMethod}" : null;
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
