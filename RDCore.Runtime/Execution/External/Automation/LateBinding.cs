using RDCore.External.Automation;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using System.Collections.Concurrent;

namespace RDCore.Runtime.Execution.External.Automation;

/// <summary>
/// The objects of a server that no referenced library declares the class of - what <c>CreateObject</c> and <c>GetObject</c> give for a class the project does
/// not reference - and their members, which a program reaches by name, as <strong>MS-VBA</strong> does: through what the object answers to (<c>IDispatch</c>),
/// whatever a type library says of it.
/// </summary>
/// <remarks>
/// <para>
/// Such an object is an instance of a class of its own name (<c>Dictionary</c>), which declares no member: a member is made for each name it is asked for, the
/// first time it is, and is a member of a library like any other - one whose external target names it - so that it is called, given its arguments and
/// returns as every member of an object a server holds does (<see cref="AutomationCallProvider"/>). Its arguments are its <c>ParamArray</c> - and the value an
/// assignment gives it a <c>Variant</c> after them - and what it returns a <c>Variant</c>.
/// </para>
/// <para>
/// An argument that is a variable is passed by reference, as MS-VBA passes it: the elements of a param array are the variables they are given
/// (<strong>MS-VBAL §5.3.1.5</strong>), which the server is given as the types they are declared, and what it writes into one is the variable's.
/// </para>
/// </remarks>
internal static class LateBinding
{
    /// <summary>The name of the library the classes of the late-bound objects are of, which no project references.</summary>
    public const string LibraryName = "LateBound";

    /// <summary>The name a late-bound object's default member is called by: its dispatch identifier, <c>DISPID_VALUE</c>.</summary>
    public const string DefaultMemberName = "[DISPID=0]";

    /// <summary>The name a late-bound object's enumeration member is called by: <c>DISPID_NEWENUM</c>.</summary>
    public const string EnumerationMemberName = "[DISPID=-4]";

    // how a name says that it is a dispatch identifier, which a server takes for the member of that number.
    private const string IdentifierPrefix = "[DISPID=";

    /// <summary>
    /// Whether <paramref name="name"/> is one a member of a library can have, so that everything that reads which member a call is made to reads this one:
    /// it has no <c>.</c>, which separates the parts of the member's key (<see cref="LibrarySymbolReader.TryParseExternalTarget"/>), and no null character,
    /// which ends a name given to a server. A dispatch identifier is no name, but for <see cref="DefaultMemberName"/> and <see cref="EnumerationMemberName"/>.
    /// </summary>
    /// <param name="name">The name a call reaches a member by.</param>
    public static bool IsAMembersName(string name)
        => name.Length > 0 && name.AsSpan().IndexOfAny('.', '\0') < 0
            && (name is DefaultMemberName or EnumerationMemberName || !name.StartsWith(IdentifierPrefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// How many classes, and how many members, are kept once made: the names a program gives at run time (<c>CallByName</c>, the classes its servers answer
    /// with) are the program's input, and a process that runs for weeks must not grow with them. Past it, a class or a member is made for each call.
    /// </summary>
    internal const int Capacity = 4096;

    private static readonly Uri Root = new("rdcore://late-bound/");
    private static readonly ConcurrentDictionary<string, VBClassModuleSymbol> Classes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<(string Library, string Class, string Member, AutomationInvocation Invocation), VBTypeMemberSymbol> Members = new();

    // the class of an object held with no class of its own, which ServerObjects.ClassOf knows it by: always the one, however many others are made.
    private static readonly VBClassModuleSymbol ObjectClass = MakeClass(Tokens.Object);

    /// <summary>
    /// The class of the late-bound objects of a name: the one the server gives the object's class, without its library, or <c>Object</c> when it gives none.
    /// </summary>
    public static VBClassModuleSymbol ClassNamed(string? serverName)
    {
        var name = serverName is { Length: > 0 } ? serverName[(serverName.LastIndexOf('.') + 1)..] : Tokens.Object;
        return string.Equals(name, Tokens.Object, StringComparison.OrdinalIgnoreCase) ? ObjectClass : Kept(Classes, name, MakeClass);
    }

    private static VBClassModuleSymbol MakeClass(string name)
        => (VBClassModuleSymbol)new VBClassModuleSymbol(Root, new VBProjectSymbol(Root, LibraryName).Uri, name)
            .With(SymbolProperties.Library, LibraryName)
            // what the object answers to is what the server says, whatever the class declares.
            .With(SymbolProperties.Extensible, true);

    // the one made for a key the first time it is asked for, while fewer than Capacity are kept; past that, one made for this call.
    private static TValue Kept<TKey, TValue>(ConcurrentDictionary<TKey, TValue> made, TKey key, Func<TKey, TValue> make) where TKey : notnull
        => made.TryGetValue(key, out var kept) ? kept : made.Count < Capacity ? made.GetOrAdd(key, make) : make(key);

    /// <summary>
    /// Whether <paramref name="classModule"/> is the class of late-bound objects, whose members are reached by name.
    /// </summary>
    public static bool IsLateBound(VBClassModuleSymbol classModule) => classModule.GetProperty(SymbolProperties.Library) == LibraryName;

    /// <summary>
    /// Whether the object <paramref name="identity"/> is a late-bound one.
    /// </summary>
    public static bool IsLateBound(IRuntimeSession session, SDK.Model.Values.Runtime.VBRuntimeObjectId identity)
        => session.Symbols.TryGetInstance(identity, out var instance) && IsLateBound(instance.ClassModule);

    /// <summary>
    /// The member of a late-bound class a name reaches, the way it is reached: read or called (<see cref="AutomationInvocation.Get"/>), or assigned
    /// (<see cref="AutomationInvocation.Let"/>, <see cref="AutomationInvocation.Set"/>).
    /// </summary>
    /// <param name="classModule">The late-bound class.</param>
    /// <param name="name">The member's name, or <see cref="DefaultMemberName"/>, <see cref="EnumerationMemberName"/>.</param>
    /// <param name="invocation">How it is reached.</param>
    public static VBTypeMemberSymbol MemberOf(VBClassModuleSymbol classModule, string name, AutomationInvocation invocation)
        // kept whatever the case of the name, which is not the same member for a name no member can have: [dispid=0] is refused and [DISPID=0] is not.
        => IsAMembersName(name)
            ? Kept(Members, (LibraryOf(classModule), classModule.Name, name.ToUpperInvariant(), invocation), _ => Make(classModule, name, invocation, []))
            : Make(classModule, name, invocation, []);

    private static readonly ConcurrentDictionary<(string Library, string Class, string Member, AutomationInvocation Invocation, string Names), VBTypeMemberSymbol> Named = new();

    // the library a class is of: a late-bound one's is LibraryName, which no project references.
    private static string LibraryOf(VBClassModuleSymbol classModule) => classModule.GetProperty(SymbolProperties.Library) is { Length: > 0 } library ? library : LibraryName;

    /// <summary>
    /// Whether the object <paramref name="identity"/>, of <paramref name="classModule"/>, is one a server holds, whose members it answers to by their names. An
    /// object of a class of the workspace is none, which is asked first: it costs nothing.
    /// </summary>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="classModule">The object's class.</param>
    /// <param name="identity">The object.</param>
    public static bool IsHeldByAServer(IRuntimeSession session, VBClassModuleSymbol classModule, SDK.Model.Values.Runtime.VBRuntimeObjectId identity)
        => SymbolProperties.IsOfALibraryProject(classModule) && session.ExternalObjects.TryGet(identity, out var owner, out _) && owner is IAutomationServer;

    /// <summary>
    /// Whether <paramref name="member"/>, a member of a late-bound class, is of a class a library declares, which an object of it is reached through by name:
    /// the execution policy matches its rules for that class (RD-VBAL §2.6.3).
    /// </summary>
    /// <param name="member">A member of a late-bound class (<see cref="IsLateBoundMember"/>).</param>
    public static bool KnowsItsClass(VBTypeMemberSymbol member)
        => LibrarySymbolReader.TryParseExternalTarget(member.GetProperty(SymbolProperties.ExternalTarget), out var target) && target.Library != LibraryName;

    /// <summary>
    /// Whether <paramref name="member"/> is a member of a late-bound class, which a call reaches by name.
    /// </summary>
    /// <param name="member">The member a call is bound to.</param>
    public static bool IsLateBoundMember(VBTypeMemberSymbol member) => member.GetProperty(SymbolProperties.Library) == LibraryName;

    /// <summary>
    /// <paramref name="member"/> as a call with arguments named <paramref name="names"/> sees it: after the arguments that are not named, one parameter for
    /// each name, whose name the server is told (<see cref="ArgumentNamesOf"/>).
    /// </summary>
    /// <param name="member">A member of a late-bound class (<see cref="IsLateBoundMember"/>).</param>
    /// <param name="names">The names the call's arguments are given, in the order they are written.</param>
    public static VBTypeMemberSymbol WithArgumentNames(VBTypeMemberSymbol member, IReadOnlyList<string> names)
    {
        var invocation = member switch
        {
            VBPropertyLetMemberSymbol => AutomationInvocation.Let,
            VBPropertySetMemberSymbol => AutomationInvocation.Set,
            _ => AutomationInvocation.Get,
        };

        // `Library.Class.Member/kind` (Make): the library of the class, or LateBound. The key of a name no member can have may not read back, and its call is
        // refused by the name, whatever its class: its member is not kept (MemberOf).
        if (!IsAMembersName(member.Name)
            || !LibrarySymbolReader.TryParseExternalTarget(member.GetProperty(SymbolProperties.ExternalTarget), out var target))
        {
            return Make(ObjectClass, member.Name, invocation, names);
        }

        var progId = member.GetProperty(SymbolProperties.ProgId);
        return Kept(Named, (target.Library, target.Owner, member.Name.ToUpperInvariant(), invocation, string.Join(",", names).ToUpperInvariant()),
            _ => Make(target.Library == LibraryName ? ClassNamed(target.Owner) : ClassOf(target.Library, target.Owner, progId), member.Name, invocation, names));
    }

    // a class of a library as the member of an object of it names it, which is all Make reads of one.
    private static VBClassModuleSymbol ClassOf(string library, string name, string? progId)
    {
        var classModule = (VBClassModuleSymbol)new VBClassModuleSymbol(Root, new VBProjectSymbol(Root, library).Uri, name)
            .With(SymbolProperties.Library, library);
        return progId is { Length: > 0 } ? (VBClassModuleSymbol)classModule.With(SymbolProperties.ProgId, progId) : classModule;
    }

    /// <summary>
    /// The names of the arguments of a call to <paramref name="member"/> that are named: the parameters after its <c>ParamArray</c>, less an assigned value.
    /// </summary>
    /// <param name="member">A member of a late-bound class (<see cref="IsLateBoundMember"/>); one with no named arguments has none.</param>
    /// <param name="parameters">The parameters of <paramref name="member"/>.</param>
    public static IReadOnlyList<string> ArgumentNamesOf(VBTypeMemberSymbol member, System.Collections.Immutable.ImmutableArray<VBParameterSymbol> parameters)
    {
        var after = parameters.SkipWhile(parameter => parameter is not ParamArrayParameterSymbol).Skip(1).ToList();
        if (member is VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol && after.Count > 0)
        {
            after.RemoveAt(after.Count - 1);
        }

        return [.. after.Select(parameter => parameter.Name)];
    }

    private static VBTypeMemberSymbol Make(VBClassModuleSymbol classModule, string name, AutomationInvocation invocation, IReadOnlyList<string> names)
    {
        Symbol member = invocation switch
        {
            AutomationInvocation.Let => new VBPropertyLetMemberSymbol(
                Root, classModule.Uri, name, ScopeKind.Instance, SymbolKindExt.Property, VBVoidType.TypeInfo, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public),
            AutomationInvocation.Set => new VBPropertySetMemberSymbol(
                Root, classModule.Uri, name, ScopeKind.Instance, SymbolKindExt.Property, VBVoidType.TypeInfo, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public),
            _ => new VBFunctionMemberSymbol(
                Root, classModule.Uri, name, ScopeKind.Instance, SymbolKindExt.Function, VBVariantType.TypeInfo, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public),
        };

        // an assignment's value is the last argument of the accessor, after what the property is indexed by: which source cannot declare after a ParamArray,
        // and DISPATCH_PROPERTYPUT takes in that order.
        System.Collections.Immutable.ImmutableArray<VBParameterSymbol> parameters =
        [
            VBParameterSymbol.ImplicitMe(Root, member.Uri, SourceRange.Empty),
            // a param array has no parameter mechanism, and its elements are ByRef: what MS-VBA gives a server for a variable is the variable (MS-VBAL §5.3.1.5).
            new ParamArrayParameterSymbol(Root, member.Uri, "Arguments", SourceRange.Empty, SourceRange.Empty, ParameterKind.ImplicitByRef),
            // a named argument is the variable it is given, as an element of the param array is.
            .. names.Select(named => new VBParameterSymbol(Root, member.Uri, named, SourceRange.Empty, SourceRange.Empty, ParameterKind.ImplicitByRef, VBVariantType.TypeInfo)),
            .. invocation is AutomationInvocation.Let or AutomationInvocation.Set
                ? [new VBParameterSymbol(Root, member.Uri, "Value", SourceRange.Empty, SourceRange.Empty, ParameterKind.ExplicitByVal, VBVariantType.TypeInfo)]
                : System.Collections.Immutable.ImmutableArray<VBParameterSymbol>.Empty,
        ];

        member = member switch
        {
            VBReturningMemberSymbol returning => returning with { Parameters = parameters },
            VBProcedureMemberSymbol procedure => procedure with { Parameters = parameters },
            _ => member,
        };

        // an object of a class a library declares is reached by name too, and its member keeps the class's library and ProgID for the execution policy's
        // rules; the member itself is of the late-bound ones (IsLateBoundMember).
        if (classModule.GetProperty(SymbolProperties.ProgId) is { Length: > 0 } progId)
        {
            member = member.With(SymbolProperties.ProgId, progId);
        }

        member = member.With(SymbolProperties.Library, LibraryName)
            .With(SymbolProperties.ExternalTarget, $"{LibraryOf(classModule)}.{classModule.Name}.{name}/{invocation switch
            {
                AutomationInvocation.Let => "let",
                AutomationInvocation.Set => "set",
                _ => "get",
            }}");

        // the default member and the enumerator are found by the identifiers they carry, as those of a class of a library are.
        return (VBTypeMemberSymbol)(name switch
        {
            DefaultMemberName => member.With(SymbolProperties.UserMemId, WellKnownDispIds.Value),
            EnumerationMemberName => member.With(SymbolProperties.UserMemId, WellKnownDispIds.NewEnum),
            _ => member,
        });
    }
}
