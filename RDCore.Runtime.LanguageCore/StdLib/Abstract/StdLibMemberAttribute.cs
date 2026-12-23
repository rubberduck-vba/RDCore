namespace RDCore.Runtime.LanguageCore.StdLib.Abstract;

/// <summary>
/// Declares what a standard-library member looks like to VBA source, where its C# signature cannot
/// say so on its own.
/// </summary>
/// <remarks>
/// Everything this attribute carries has a default drawn from the signature, so it is needed only
/// where the signature and the VBA declaration genuinely diverge - a name C# cannot spell, an
/// accessor kind a signature cannot express, or a return type that is a class or an enumeration
/// rather than an intrinsic. A member without it is a <c>Sub</c> or <c>Function</c> of the same name.
/// </remarks>
/// <param name="name">
/// The member's name in VBA source, when it differs from the name of the method declaring it.
/// </param>
[AttributeUsage(AttributeTargets.Method)]
public sealed class StdLibMemberAttribute(string? name = null) : Attribute
{
    /// <summary>
    /// The member's name in VBA source, or <c>null</c> to use the name of the method declaring it.
    /// </summary>
    /// <remarks>
    /// Needed where a VBA name is not a C# identifier, or where two members differ only in ways C#
    /// overload resolution cannot see. Both happen at once in the <c>$</c>-suffixed pairs
    /// (<strong>MS-VBAL §6.1.2.3.1</strong>): <c>Hex</c> and <c>Hex$</c> take the same argument and
    /// differ only in return type, so they are two differently-named methods, one of which says here
    /// what it is really called.
    /// </remarks>
    public string? Name { get; } = name;

    /// <summary>
    /// Which kind of member this is, for the kinds a signature cannot express.
    /// <see cref="StdLibMemberKind.Procedure"/> by default.
    /// </summary>
    public StdLibMemberKind Kind { get; init; } = StdLibMemberKind.Procedure;

    /// <summary>
    /// The type VBA source sees this member return, when that is a standard-library class, an
    /// enumeration or <c>LongPtr</c> rather than the type of the value the signature states.
    /// </summary>
    /// <remarks>
    /// An interface carrying <see cref="StdLibClassAttribute"/> - the class whose instance is
    /// returned - an enumeration carrying <see cref="StdLibEnumAttribute"/>, or
    /// <see cref="StdLibLongPtr"/>. The signature's own
    /// <see cref="Shared.RuntimeSemanticsEvaluationResult{TValue}"/> still states the value an
    /// implementation produces: a <see cref="Model.Values.Intrinsic.VBObjectValue"/> for a class, a
    /// <see cref="Model.Values.Intrinsic.VBLongValue"/> for an enumeration, and either integer a
    /// <c>LongPtr</c> is, a <see cref="Model.Values.Abstract.VBNumericTypedValue"/>; this states what
    /// the declared type is called. <c>null</c> - the default - takes the declared type from the
    /// signature.
    /// </remarks>
    public Type? ReturnType { get; init; }

    /// <summary>
    /// What <see cref="UserMemId"/> is when the member states none.
    /// </summary>
    public const int NoUserMemId = int.MinValue;

    /// <summary>
    /// The member's <c>VB_UserMemId</c>: <see cref="Model.WellKnownDispIds.Value"/> (<c>0</c>) for the default member of its class,
    /// <see cref="Model.WellKnownDispIds.NewEnum"/> (<c>-4</c>) for its enumeration member. <see cref="NoUserMemId"/>, the default, for neither.
    /// </summary>
    /// <remarks>
    /// The attribute of a workspace class module says the same thing in source (<c>Attribute Item.VB_UserMemId = 0</c>), and is what the symbols of that
    /// are stamped with: this is the library's own way to say it, so that a <c>Collection</c> is found enumerable the way a class of the workspace is.
    /// </remarks>
    public int UserMemId { get; init; } = NoUserMemId;

    /// <summary>
    /// Whether the member is hidden: it resolves like any other, and is left out of a completion list.
    /// </summary>
    public bool IsHidden { get; init; }

    /// <summary>
    /// Whether the member is the <c>$</c> form of the member of its module named without the <c>$</c>: functionally identical to it, except that it returns
    /// a <c>String</c> rather than a <c>Variant</c> (<strong>MS-VBAL §6.1.2</strong>, <c>Left$</c> of <c>Left</c>). The other member's symbol states it
    /// (<see cref="SDK.Model.Symbols.Abstract.SymbolProperties.StringForm"/>). Not set on a form the specification describes otherwise (<c>Date$</c>).
    /// </summary>
    public bool IsStringForm { get; init; }
}
