using RDCore.Forms.Libraries;
using RDCore.Forms.Model;
using RDCore.Forms.Porting;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Symbols;

// what a name of the library means once the form is ported. In the form's own file, every name of it is RDForms'. With no other form of the library left in the
// project, the library is gone from it, and every name is RDForms' in every module.
internal sealed partial class FormPortCode
{
    // what the readers of a project share. IsWhole: no form of the library is left but the one that is ported. Scale: the one of the lengths of an object that
    // may be a control of any ported form. Valued: the names declared as a class whose value is another in RDForms. Readers: one for each module.
    private sealed record class PortedProject(bool IsWhole, Lazy<FormScale> Scale, Lazy<HashSet<string>> Valued, Lazy<IReadOnlyList<FormPortCode>> Readers)
    {
        // what a module is read by for a form of its own, which is not ported.
        public static readonly PortedProject Mixed = new(false, new(() => FormScale.Other), new(() => []), new(() => []));
    }

    // whether the names of the library in the module are RDForms' once the form is ported.
    private bool IsOfRDForms => _project.IsWhole || (_isForm && !ReferenceEquals(_project, PortedProject.Mixed));

    // a form that could not be read may be one of the library too.
    private static bool IsWholeOnce(FormsPortMap map, Uri form, IReadOnlyList<RenameModule> modules)
    {
        var kind = map.Library == FormsPortMap.VB6.Library ? FormDesignerKind.VisualBasic6 : FormDesignerKind.MSForms;
        return modules.All(module => module.Module.AbsoluteUri == form.AbsoluteUri
            || (module.Designer is { } designer ? designer.Kind != kind : !module.Document.AbsolutePath.EndsWith(".frm", StringComparison.OrdinalIgnoreCase)));
    }

    // a form that is RDForms' already, and whose controls VB6 did not place in twips: which form an object is of, its class does not say.
    private static bool HasAFormInAnotherScale(FormsPortMap map, Uri form, IReadOnlyList<RenameModule> modules)
        => map.Library == FormsPortMap.VB6.Library && modules.Any(module => module.Module.AbsoluteUri != form.AbsoluteUri
            && module.Designer is { Kind: FormDesignerKind.RDForms, Properties: var properties }
            && !(Enum.TryParse<ScaleMode>(properties.GetValueOrDefault(ScaleModeMember), out var scale) && scale == ScaleMode.Twip));

    private static VBClassType? ClassTypeOf(Symbol? symbol) => (symbol as ITypedSymbol)?.ResolvedType switch
    {
        VBClassType type => type,
        VBArrayType { ItemType: VBClassType type } => type,
        _ => null,
    };

    // whether the class the project's code declares the symbol as is RDForms' once the form is ported, which its members, its lengths and its value follow.
    private bool IsWrittenAgain(Symbol? symbol)
        => IsDeclaredAsAClass(symbol) && (_project.IsWhole || (!ReferenceEquals(_project, PortedProject.Mixed) && IsOfTheForm(symbol!)));

    // a declaration of the project's code, of a class of the library that a form or a control is of.
    private bool IsDeclaredAsAClass(Symbol? symbol)
        => ClassTypeOf(symbol) is { Symbol: var type } && PortedClassOf(type) is not null
            && TypeOf(type.Name, type.GetProperty(SymbolProperties.Library)) is { Kind: TypePortKind.Class } port && !IsADataObject(port)
            && !symbol!.GetProperty(SymbolProperties.DesignerControl) && !IsAFormsMember(symbol) && NameOccurrences.IsOfAModule(_context, symbol);

    private bool IsOfAClassWrittenAgain(ExpressionNode? expression)
        => expression is not null && IsWrittenAgain(SymbolOf(CalleeOf(expression)));

    // an object that the code makes itself, by New or by a declaration As New: RDForms makes none of its classes so.
    private bool IsMadeByNew(SyntaxNode written) => written is AsTypeExpressionNode { AsAutoObject: true } || _parents[written] is NewExpressionNode;

    // a name after the library's and a dot that is not a class's in a declaration, a New or a TypeOf: an enumeration, or a constant of one, which RDForms
    // declares by the same name.
    private FormCodeUse? LibraryUse(MemberAccessExpressionNode access)
    {
        if (!IsOfRDForms || access.Owner is not SimpleNameExpressionNode library || !IsTheLibrary(library.IdentifierName)
            || (SymbolOf(library) is { } own && NameOccurrences.IsOfAModule(_context, own)))
        {
            return null;
        }

        var name = access.Member.IdentifierName;
        return RDFormsLibraries.Instance.TryGet(RDFormsLibraries.RDForms, out var description)
            && description.Enums.Any(declared => IsNamed(declared.Name) || declared.Members.Any(member => IsNamed(member.Name)))
                ? Use(access, Qualified(name, _map.Library), [new(library.SourceLocation.Uri, library.SourceLocation.Range, "", "", RDFormsLibraries.RDForms)])
                : Use(access, Qualified(name, _map.Library), [], NotOfRDForms(name, FormCodeEffect.Fails));

        bool IsNamed(string declared) => string.Equals(declared, name, StringComparison.OrdinalIgnoreCase);
    }

    private FormCodeWarning NotOfRDForms(string name, FormCodeEffect effect) => new(effect, "NotOfRDForms", Qualified(name, _map.Library));

    // Microsoft Forms, which a project whose forms are all ported has no more. VB's own library stays: a Visual Basic project has other names of it.
    private bool IsTheLibrary(string? name)
        => _map.Library != FormsPortMap.VB6.Library && string.Equals(name, _map.Library, StringComparison.OrdinalIgnoreCase);

    // whether the module names the library still once the edits are made: after its name, or by a type of it that RDForms has none of the name of.
    private bool NamesTheLibrary(IReadOnlyList<FormCodeEdit> edits)
    {
        return _module.Syntax.WrittenDescendants().Any(node => node switch
        {
            AsTypeExpressionNode type => IsOne(type.TypeName, type.QualifierName, type),
            NewExpressionNode { TypeExpression: SimpleNameExpressionNode made } => IsOne(made.IdentifierName, null, made),
            TypeOfIsExpressionNode { TypeExpression: SimpleNameExpressionNode tested } => IsOne(tested.IdentifierName, null, tested),
            SimpleNameExpressionNode name => IsTheLibrary(name.IdentifierName) && !IsMemberName(name) && !IsReplaced(name.SourceLocation.Range),
            _ => false,
        });

        bool IsOne(string name, string? library, SyntaxNode written)
            => (library is null ? IsPortedType(name, library, written) : IsTheLibrary(library)) && !IsReplaced(TypeRange(written) ?? written.SourceLocation.Range);

        bool IsReplaced(SourceRange range) => edits.Any(edit => edit.Instead is not null && edit.Document.AbsoluteUri == _module.Document.AbsoluteUri
            && edit.Range.Start <= range.Start && range.End <= edit.Range.End);
    }
}
