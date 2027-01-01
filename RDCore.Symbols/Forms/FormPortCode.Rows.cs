using RDCore.Forms.Porting;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Types;
using StandardLibrary = RDCore.SDK.Runtime.StdLib.StandardLibrary;

namespace RDCore.Symbols;

// the List and the Column of a ListBox or a ComboBox of MSForms that the code gives no index, which are every row of the list: an array, given or read. RDForms
// has the rows of List under another name, ItemsSource, and its List takes the index of a row; it has no Column, whose array has the columns first. VB6 has neither.
internal sealed partial class FormPortCode
{
    private const string ListMember = "List";
    private const string ColumnMember = "Column";
    private const string RowsMember = "ItemsSource";

    private static readonly string[] ListClasses = ["ListBox", "ComboBox"];

    // the functions of VBA that return a Variant, always with an array in it. Array is one after the library's name, and a keyword alone.
    private static readonly string[] ArrayFunctions = ["Array", "Filter", "Split"];

    private FormCodeUse? RowsUse(MemberAccessExpressionNode access)
    {
        var name = access.Member.IdentifierName;
        var isList = string.Equals(name, ListMember, StringComparison.OrdinalIgnoreCase);
        if (_map.Library == FormsPortMap.VB6.Library || !(isList || string.Equals(name, ColumnMember, StringComparison.OrdinalIgnoreCase))
            || ReceiverOf(access) is not { } receiver || (ArgumentsOf(access) is { } given && given.Any(argument => argument is not MissingArgumentNode))
            || !MayBeOfTheForm(receiver)
            || (_bindings.Value(access) is { } binding && !_described[binding].Any(each => ListClasses.Contains(PortedClassOf(each.Class)))))
        {
            return null;
        }

        var (of, isKnown) = (ClassOfTheList(receiver), PlacedOf(receiver) != Placed.Unknown);

        // where nothing says the class, a Column that is read may be a Range's, a number: only one that is assigned is taken for a list's.
        if (of is null ? !isList && !(_parents[access] is AssignmentStatementNode let && ReferenceEquals(let.Target, access)) : !ListClasses.Contains(of))
        {
            return null;
        }

        if (isList && of is not null && IsShownToBeTheForms(receiver))
        {
            return Use(access.Member, name, [new(access.Member.SourceLocation.Uri, access.Member.SourceLocation.Range, "", "", RowsMember)],
                _parents[access] is AssignmentStatementNode { Kind: not AssignmentKind.Set } filled && ReferenceEquals(filled.Target, access) && !IsAnArray(filled.Value)
                    ? new(FormCodeEffect.Fails, "RowsGiven", RowsMember) { Unknown = "UnknownArray" } : null);
        }

        var warning = new FormCodeWarning(FormCodeEffect.Fails, isList ? "RowsOfAList" : "ColumnsOfAList", RowsMember);
        return Use(access.Member, name, [], of is not null && isKnown ? warning
            : OfAnObject(OfAClass(warning, of ?? string.Join('/', ListClasses)), receiver, isKnown) with { IsOfAnUnknownObject = !isKnown });
    }

    // whether the code shows that a value is an array: its type, Array, one of VBA's functions, or the rows of another list.
    private bool IsAnArray(ExpressionNode value)
    {
        if (value is ArrayExpressionNode || _facts.Value(value)?.DeclaredType is VBArrayType)
        {
            return true;
        }

        var named = value is IndexExpressionNode call ? call.Callee : value;
        return named is MemberAccessExpressionNode rows && string.Equals(rows.Member.IdentifierName, ListMember, StringComparison.OrdinalIgnoreCase)
            && ReceiverOf(rows) is { } list && ListClasses.Contains(ClassOfTheList(list))
            ? RowsUse(rows) is not null
            : SymbolOf(named) is { } function && IsOf(StandardLibrary.LibraryName, function) && ArrayFunctions.Contains(function.Name, StringComparer.OrdinalIgnoreCase);
    }

    // the class of what may be a list; none where nothing says it, as for an item of Controls whose name the code computes.
    private string? ClassOfTheList(ExpressionNode list)
    {
        var key = list switch
        {
            DictionaryAccessExpressionNode keyed => keyed.Member.IdentifierName,
            IndexExpressionNode { Callee: var callee, Arguments: var arguments } when IsControls(
                callee is MemberAccessExpressionNode item && string.Equals(item.Member.IdentifierName, ItemMethod, StringComparison.OrdinalIgnoreCase)
                    && ReceiverOf(item) is { } controls ? controls : callee)
                => arguments is [var index] ? TextOf(index) ?? string.Empty : string.Empty,
            _ => null,
        };
        return key is null ? ClassOf(list)
            : ControlsNamed(key).FirstOrDefault() is { Class.Name: { } type } control ? PortedClassOf(control.Class.Library, type) : null;
    }
}
