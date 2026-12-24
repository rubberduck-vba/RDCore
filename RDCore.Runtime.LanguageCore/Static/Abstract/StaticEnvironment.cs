using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;

namespace RDCore.Runtime.LanguageCore.Static.Abstract;

// MS-VBAL §5.6.16.8, §2.2
public sealed record class StaticEnvironment(bool Is64Bit)
{
    public VBType PointerType => IntrinsicVBTypes.LongPtrOf(Is64Bit);

    // a library the project does not reference is never a name the code can use: only the facts for tooling read it.
    public SDK.Runtime.Libraries.ILibrarySource? Libraries { get; init; }

    // every member the module at an address declares, Private ones too, which no scope outside the module holds: the session's, when the pass runs in one.
    public Func<Uri, IReadOnlyList<VBTypeMemberSymbol>>? MembersOf { get; init; }
}
