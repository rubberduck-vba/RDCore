using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Directives;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Refactoring;

namespace RDCore.LanguageServer.Services.Refactoring.FactoryMethod;

/// <summary>
/// Why a factory method is not written.
/// </summary>
internal enum FactoryMethodRefusalKind
{
    /// <summary>
    /// The class already declares a member of the factory's name.
    /// </summary>
    NameTaken,

    /// <summary>
    /// A name the factory would declare, a parameter or its local, is one the module sees declared already, which the factory would hide
    /// (<strong>MS-VBAL §5.6.10</strong>), or one another of its names takes.
    /// </summary>
    NameClash,

    /// <summary>
    /// Where the factory would be written is in a branch of an <c>#If</c> block (<strong>MS-VBAL §3.4</strong>), where it would be compiled only when that
    /// branch is live.
    /// </summary>
    Conditional,
}

/// <summary>
/// The factory method a class module is offered, and the edit that writes it, or why it is not written.
/// </summary>
/// <param name="ClassName">The name of the class.</param>
/// <param name="Target">Where the attribute the factory is offered at is written.</param>
/// <param name="Injected">The properties the factory sets on the new object, in the order the class declares them, each from a parameter named after
/// it with <c>Value</c> after it.</param>
/// <param name="Edit">The edit that writes the factory, unindented; <see langword="null"/> when it is not written.</param>
/// <param name="Refusal">Why it is not written; <see langword="null"/> when it is.</param>
/// <param name="Clash">The name declared already that the refusal names; <see langword="null"/> when there is none.</param>
internal sealed record class FactoryMethodPlan(
    string ClassName, SourceRange Target, IReadOnlyList<string> Injected, RefactorTextEdit? Edit, FactoryMethodRefusalKind? Refusal, string? Clash = null);

/// <summary>
/// Add Factory Method: a <c>Public Function Create</c> for a class module that has a default instance (<c>VB_PredeclaredId</c>,
/// <strong>MS-VBAL §5.2.4.1.2</strong>), which creates a new object of the class, sets its <c>Public</c> writable properties from its parameters and
/// returns it.
/// </summary>
/// <remarks>
/// <para>
/// Each <c>Public</c> writable property of the class is a <c>ByVal</c> parameter of its type: a <c>Property Let</c> or <c>Property Set</c> that takes only the
/// value, or a <c>Public</c> variable. The parameter is named after the property with <c>Value</c> after it, and the new object is held in a local named
/// <c>result</c>. The new object's property is set from the parameter with <c>Set</c> for an object type and with a plain assignment otherwise. The factory
/// is refused when the module sees one of those names declared already, which the factory would hide (<strong>MS-VBAL §5.6.10</strong>), or when two of
/// them are the same.
/// </para>
/// <para>
/// The function returns the interface the class implements when its module has exactly one <c>Implements</c> directive, and the class otherwise. It is
/// written before the module's first procedure, or at the end of its declarations when it has none. It sets nothing on <c>Me</c> or on a variable of the
/// module: the factory runs on the default instance, whose state every use of the default instance shares.
/// </para>
/// </remarks>
internal static class FactoryMethod
{
    /// <summary>
    /// The name of the factory method.
    /// </summary>
    public const string Name = "Create";

    // the local the new object is held in.
    private const string Local = "result";

    private static readonly MemberKind[] Procedures =
        [MemberKind.Procedure, MemberKind.Function, MemberKind.PropertyGet, MemberKind.PropertyLet, MemberKind.PropertySet];

    /// <summary>
    /// The factory method of a class module at a range, and the edit that writes it; or <see langword="null"/> when the range is on neither the
    /// <c>VB_PredeclaredId</c> nor the <c>VB_Name</c> attribute, or the class has no default instance.
    /// </summary>
    /// <param name="context">The workspace, bound.</param>
    /// <param name="module">The class module.</param>
    /// <param name="parse">Its parse, of the text <paramref name="context"/> has of it.</param>
    /// <param name="range">The range: on the line of the attribute.</param>
    public static FactoryMethodPlan? Plan(RenameContext context, RenameModule module, ModuleParseResult parse, SourceRange range)
    {
        if (parse.SyntaxTree is not { } tree
            || NameOccurrences.SymbolOf(context, new SemanticId(module.Module)) is not VBClassModuleSymbol { IsDocument: false } type
            || !type.GetProperty(SymbolProperties.PredeclaredId)
            || tree.Children.OfType<AttributeDirectiveNode>().FirstOrDefault(attribute => IsOfferedAt(attribute) && OnItsLines(attribute.SourceLocation.Range,
                range))
                is not { } target)
        {
            return null;
        }

        var injected = WritableProperties(type).Select(property => property with { Parameter = $"{property.Name}Value" }).ToArray();
        var names = injected.Select(property => property.Name).ToArray();
        if (type.Members.FirstOrDefault(member => string.Equals(member.Name, Name, StringComparison.OrdinalIgnoreCase)) is { } declared)
        {
            return new FactoryMethodPlan(type.Name, target.SourceLocation.Range, names, null, FactoryMethodRefusalKind.NameTaken, declared.Name);
        }

        if (ClashOf([.. injected.Select(property => property.Parameter), Local], NameOccurrences.ScopeOf(context, module, target.SourceLocation.Range.Start))
            is { } clash)
        {
            return new FactoryMethodPlan(type.Name, target.SourceLocation.Range, names, null, FactoryMethodRefusalKind.NameClash, clash);
        }

        var text = TextLines.Of(module.Source);
        var directives = tree.Children.OfType<ImplementsDirectiveNode>().Where(directive => directive.NameExpression is not null).ToArray();
        var returned = directives is [var only] ? text.Of(only.NameExpression!.SourceLocation.Range).Trim() : type.Name;
        var written = Written(type.Name, returned, injected, text.NewLine);

        var first = tree.Children.OfType<MemberDeclarationNode>()
            .Where(member => member is not ExternalMemberDeclarationNode && Procedures.Contains(member.MemberKind))
            .Select(member => MemberEdits.Extent(parse, module.Source, member))
            .FirstOrDefault();
        var edit = first switch
        {
            null => DeclarationEdits.Insert(parse, module.Source, written),
            { IsConditional: true } => null,
            _ => MemberEdits.InsertBefore(module.Source, first, written),
        };

        return edit is null
            ? new FactoryMethodPlan(type.Name, target.SourceLocation.Range, names, null, FactoryMethodRefusalKind.Conditional)
            : new FactoryMethodPlan(type.Name, target.SourceLocation.Range, names, edit, null);
    }

    // a property the factory sets, and the parameter it is set from.
    private sealed record class Property(string Name, string TypeName, bool IsObject, string Parameter = "");

    private static bool IsOfferedAt(AttributeDirectiveNode attribute)
        => attribute.Name.Equals("VB_PredeclaredId", StringComparison.OrdinalIgnoreCase)
            || attribute.Name.Equals("VB_Name", StringComparison.OrdinalIgnoreCase);

    private static bool OnItsLines(SourceRange written, SourceRange range) => range.Start.Line >= written.Start.Line && range.Start.Line <= written.End.Line;

    // the properties of the class code outside it can set, once each, in the order the class declares them: a Let or a Set that takes only the value, or a
    // Public variable.
    private static IReadOnlyList<Property> WritableProperties(VBClassModuleSymbol type)
    {
        var properties = new List<Property>();
        foreach (var member in type.Members.OrderBy(member => member.SelectionRange.Start.Line).ThenBy(member => member.SelectionRange.Start.Character))
        {
            VBType? carried = member switch
            {
                VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol when member.AccessModifier is AccessModifier.Public or AccessModifier.Implicit
                    && ((VBProcedureMemberSymbol)member).Parameters.Where(parameter => parameter.Name != "Me").ToArray() is [var value]
                    => value.ResolvedType,
                VBModuleFieldVariableMemberSymbol or VBInstanceFieldVariableMemberSymbol
                    when member.AccessModifier is AccessModifier.Public => member.ResolvedType,
                _ => null,
            };

            if (carried is null or VBArrayType
                || properties.Any(known => string.Equals(known.Name, member.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            properties.Add(new Property(member.Name, NameOfType(carried), carried is VBClassType or VBObjectType));
        }

        return properties;
    }

    private static string NameOfType(VBType type) => type switch
    {
        VBFixedStringType => "String",
        _ => type.Name,
    };

    // the first name the factory would declare that it cannot: one the module sees declared (MS-VBAL §5.6.10), as it is declared; one another of its names
    // takes; or one VBA does not accept.
    private static string? ClashOf(IReadOnlyList<string> names, LexicalScope scope)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (scope.SelfAndAncestors().SelectMany(each => each.DeclaredAs(name)).FirstOrDefault() is { } declared)
            {
                return declared.Name;
            }

            if (!taken.Add(name) || NewNames.ValidityOf(name) is not NewNameValidity.Valid)
            {
                return name;
            }
        }

        return null;
    }

    private static string Written(string className, string returned, IReadOnlyList<Property> injected, string newLine)
    {
        const string local = Local;
        var parameters = string.Join(", ", injected.Select(property => $"ByVal {property.Parameter} As {property.TypeName}"));
        return string.Join(newLine,
        [
            $"Public Function {Name}({parameters}) As {returned}",
            $"Dim {local} As {className}",
            $"Set {local} = New {className}",
            .. injected.Select(property => $"{(property.IsObject ? "Set " : string.Empty)}{local}.{property.Name} = {property.Parameter}"),
            $"Set {Name} = {local}",
            "End Function",
        ]);
    }
}
