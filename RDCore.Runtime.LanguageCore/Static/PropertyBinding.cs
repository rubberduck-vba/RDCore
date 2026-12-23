using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;

namespace RDCore.Runtime.LanguageCore.Static;

/// <summary>
/// What a property access is used for, which decides the accessor it calls.
/// </summary>
public enum PropertyUse
{
    /// <summary>
    /// The access is read as a value, <c>x = c.Value</c> (MS-VBAL §5.6.2.1).
    /// </summary>
    Read,

    /// <summary>
    /// The access is the target of a Let statement, <c>c.Value = 1</c> (MS-VBAL §5.4.3.8).
    /// </summary>
    LetTarget,

    /// <summary>
    /// The access is the target of a Set statement, <c>Set c.Value = o</c> (MS-VBAL §5.4.3.9).
    /// </summary>
    SetTarget,
}

/// <summary>
/// The one binding of a property access to the member it calls, from how the access is used: a read calls the Property Get, the target of a Let statement
/// the Property Let, the target of a Set statement the Property Set (MS-VBAL §5.6.2.1, §5.4.3.8, §5.4.3.9). The members a name stands for are all
/// that module or class declares of it (MS-VBAL §5.3.1.7), and their accessors are told apart by what they are, never by where they are declared.
/// </summary>
public static class PropertyBinding
{
    /// <summary>
    /// The member of <paramref name="named"/> that an access of <paramref name="use"/> calls or assigns: the Property Get, a function, a subroutine or a
    /// variable for a <see cref="PropertyUse.Read"/>, the Property Let for a <see cref="PropertyUse.LetTarget"/>, the Property Set for a
    /// <see cref="PropertyUse.SetTarget"/>. Where the name declares no accessor for the use, the access is made through what the name declares otherwise:
    /// the member itself, which is what a Let or a Set of a public variable assigns, then what the Property Get returns (MS-VBAL §5.4.3.8, §5.4.3.9).
    /// A Let never calls a Property Set, nor a Set a Property Let. What can be read is a Property Get, a Function, a constant (these are returning
    /// members), a Sub or a variable: an access never binds any other member of the name, an Event for one.
    /// </summary>
    /// <typeparam name="T">The type of the members.</typeparam>
    /// <param name="named">The members one name stands for in one module or class.</param>
    /// <param name="use">What the access is used for.</param>
    /// <returns>The member, or <see langword="null"/> when <paramref name="named"/> holds none an access binds (it is empty, or holds an Event only).</returns>
    public static T? Bind<T>(IEnumerable<T> named, PropertyUse use) where T : Symbol
    {
        T? reader = null, let = null, set = null;
        foreach (var member in named)
        {
            switch (member)
            {
                case VBEventMemberSymbol:
                    break;
                case VBPropertyLetMemberSymbol:
                    let ??= member;
                    break;
                case VBPropertySetMemberSymbol:
                    set ??= member;
                    break;
                case VBReturningMemberSymbol or VBProcedureMemberSymbol or { Kind: SymbolKindExt.Field or SymbolKindExt.Variable }:
                    reader ??= member;
                    break;
            }
        }

        return use switch
        {
            PropertyUse.LetTarget => let ?? reader,
            PropertyUse.SetTarget => set ?? reader,
            _ => reader ?? let ?? set,
        };
    }

    /// <summary>
    /// The member an assignment of <paramref name="use"/> writes through: the Property Let or the Property Set it calls, or the variable it stores into.
    /// <see langword="null"/> where the name declares neither, where what is assigned is the default member of what a Property Get returns, or is refused.
    /// </summary>
    /// <typeparam name="T">The type of the members.</typeparam>
    /// <param name="named">The members one name stands for in one module or class.</param>
    /// <param name="use">What the access is used for: a <see cref="PropertyUse.LetTarget"/> or a <see cref="PropertyUse.SetTarget"/>.</param>
    public static T? Assigned<T>(IEnumerable<T> named, PropertyUse use) where T : Symbol
        => Bind(named, use) is { } bound
            && (bound is VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol || bound.Kind == SymbolKindExt.Field) ? bound : null;

    /// <summary>
    /// Whether an assignment of <paramref name="use"/> has no accessor to call, on a property that cannot be read either: a Let of a property that has only
    /// a Property Set, or a Set of one that has only a Property Let (MS-VBAL §5.4.3.8, §5.4.3.9).
    /// </summary>
    /// <typeparam name="T">The type of the members.</typeparam>
    /// <param name="named">The members one name stands for in one module or class.</param>
    /// <param name="use">What the access is used for: a <see cref="PropertyUse.LetTarget"/> or a <see cref="PropertyUse.SetTarget"/>.</param>
    public static bool HasOnlyTheOtherAccessor<T>(IEnumerable<T> named, PropertyUse use) where T : Symbol
        => use is PropertyUse.LetTarget or PropertyUse.SetTarget
            && Bind(named, use) is null
            && Bind(named, PropertyUse.Read) is VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol;

    /// <summary>
    /// The procedure a call or a read of the name invokes: a Sub, a Function or a Property Get, which <see cref="Bind{T}"/> gives for a
    /// <see cref="PropertyUse.Read"/>. <see langword="null"/> where the name declares none: nothing but the accessors that assign, which a read does not
    /// call, or a variable, which it does not invoke.
    /// </summary>
    /// <typeparam name="T">The type of the members.</typeparam>
    /// <param name="named">The members one name stands for in one module or class.</param>
    public static T? Invoked<T>(IEnumerable<T> named) where T : Symbol
        => Bind(named, PropertyUse.Read)
            is (VBPropertyGetMemberSymbol or VBFunctionMemberSymbol
                or (VBProcedureMemberSymbol and not (VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol))) and var invoked
            ? invoked
            : null;
}
