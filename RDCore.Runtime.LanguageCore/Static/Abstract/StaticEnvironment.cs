using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;

namespace RDCore.Runtime.LanguageCore.Static.Abstract;

// MS-VBAL §5.6.16.8, §2.2
public sealed record class StaticEnvironment(bool Is64Bit)
{
    public VBType PointerType => Is64Bit ? VBLongPtrType_x64.TypeInfo : VBLongPtrType_x86.TypeInfo;

    // a library the project does not reference is never a name the code can use: only the facts for tooling read it.
    public SDK.Runtime.Libraries.ILibrarySource? Libraries { get; init; }

    // the language of the project the code is in, as its environment has it; none where the caller has no project (the checks of RD-VBA's own, the default).
    public SDK.Workspace.SupportedLanguage? Language { get; init; }

    // where vb6.exe and MS-VBA disagree, a VB6 project follows vb6.exe and any other follows MS-VBA (RD-VBAL: "VB6 differs from MS-VBA").
    public bool IsVB6 => Language is { } language && language.Id == SDK.Workspace.SupportedLanguages.VB6.Id;
}
