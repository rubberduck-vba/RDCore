using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Workspace;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC11033</c>: an Enum member named <c>Date</c>, <c>DoEvents</c> or <c>CDec</c>, which <strong>MS-VBAL §3.3.5.2</strong> reserves and MS-VBA compiles.
/// <c>RDC11034</c>: a name <strong>MS-VBAL §3.3.5.2</strong> allows and MS-VBA refuses: a reserved type identifier that is no reserved name (<c>Long</c>,
/// <c>Integer</c>, <c>Variant</c>) or <c>Local</c> as the name of anything but a member of a user-defined type, a module's own name included (its
/// <c>VB_Name</c>, <strong>MS-VBAL §4.2</strong>), <c>Me</c> as a member of a user-defined type, <c>Name</c> as an Enum member.
/// <c>RDC11054</c>: a module named with a reserved identifier (<c>Shared</c>, <c>Circle</c>), which <strong>MS-VBAL §4.2</strong> says a module's name
/// should not be, and Office VBA's editor refuses to rename a module to or import it with (observed in Excel).
/// </summary>
/// <remarks>
/// RD-VBA compiles each of them. A name written in brackets is a foreign name (<strong>MS-VBAL §3.3.5.3</strong>), which both compile, and is not reported;
/// a procedure named in brackets is a syntax error in both (<strong>MS-VBAL §5.3.1.3</strong>).
/// </remarks>
internal sealed class DeclarationNameDivergenceAnalyzer : SyntaxTreeAnalyzer
{
    public override IReadOnlyList<RDCoreDiagnosticCode> Codes =>
        [RDCoreDiagnosticId.NameRefusedByMSVBA.ToCode(), RDCoreDiagnosticId.ReservedNameAcceptedByMSVBA.ToCode(),
            RDCoreDiagnosticId.ModuleNamedWithAReservedIdentifier.ToCode()];

    private static readonly HashSet<string> EnumMemberNamesTheSpecificationReserves = new(StringComparer.OrdinalIgnoreCase) { "Date", "DoEvents", "CDec" };

    // the reserved type identifiers that are no reserved name (Date and String are both), and Local, which is no reserved identifier at all: MS-VBA refuses
    // each as the name of anything but a member of a user-defined type.
    private static bool IsRefusedByMSVBAButAsATypeMember(string name)
        => VBIdentifier.IsReserved(name) && !VBIdentifier.IsReservedIdentifier(name) || string.Equals(name, "Local", StringComparison.OrdinalIgnoreCase);

    // a module of no project has a name no other module of a project sees, and no project's author renames it: its own name is left out.
    public override IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
        => context.BelongsToNoProject && context.ParseResult.SyntaxTree is { } module ? MembersOf(module) : base.Analyze(context);

    protected override IEnumerable<AnalyzerFinding> Analyze(ModuleNode module) => OwnNameOf(module).Concat(MembersOf(module));

    private static IEnumerable<AnalyzerFinding> OwnNameOf(ModuleNode module)
    {
        // the module's own name (MS-VBAL §4.2): its VB_Name, or its file's when it says none. MS-VBA refuses to rename or import a module so named.
        var said = module.GetDeclaredNameDirective();
        var moduleName = module.GetDeclaredName() ?? ModuleName.FromFileName(module.SourceLocation.Uri.IsAbsoluteUri
            ? module.SourceLocation.Uri.LocalPath
            : module.SourceLocation.Uri.OriginalString);
        if (VBIdentifier.IsReservedIdentifier(moduleName))
        {
            yield return Finding(RDCoreDiagnosticId.ModuleNamedWithAReservedIdentifier, said?.SourceLocation.Range ?? new SourceRange(0, 0, 0, 0),
                RDCoreDiagnosticsResources.ModuleNamedWithAReservedIdentifier_Message, moduleName);
        }
        else if (IsRefusedByMSVBAButAsATypeMember(moduleName))
        {
            yield return Finding(RDCoreDiagnosticId.NameRefusedByMSVBA, said?.SourceLocation.Range ?? new SourceRange(0, 0, 0, 0),
                RDCoreDiagnosticsResources.NameRefusedByMSVBA_ModuleMessage, moduleName);
        }
    }

    private static IEnumerable<AnalyzerFinding> MembersOf(ModuleNode module)
    {
        foreach (var node in module.Descendants())
        {
            var (name, range, kind) = node switch
            {
                ConstantDeclarationNode constant => (constant.Name, constant.NameRange, constant.ConstKind == ConstKind.EnumMember ? Kind.EnumMember : Kind.Other),
                VariableDeclarationNode variable => (variable.Name, variable.NameRange, Kind.Other),
                ParameterDeclarationNode parameter => (parameter.Name, parameter.NameRange, Kind.Other),
                MemberDeclarationNode member => (member.Name, member.NameRange, member.MemberKind == MemberKind.UserDefinedTypeField ? Kind.TypeMember : Kind.Other),
                _ => (string.Empty, (SourceRange?)null, Kind.Other),
            };

            if (range is not { } written || IsBracketed(name, written))
            {
                continue;
            }

            if (kind == Kind.EnumMember && EnumMemberNamesTheSpecificationReserves.Contains(name))
            {
                yield return Finding(RDCoreDiagnosticId.ReservedNameAcceptedByMSVBA, written, RDCoreDiagnosticsResources.ReservedNameAcceptedByMSVBA_Message, name);
            }
            else if (IsRefusedByMSVBA(name, kind))
            {
                yield return Finding(RDCoreDiagnosticId.NameRefusedByMSVBA, written, RDCoreDiagnosticsResources.NameRefusedByMSVBA_Message, name);
            }
        }
    }

    private static bool IsRefusedByMSVBA(string name, Kind kind) => kind switch
    {
        Kind.TypeMember => string.Equals(name, "Me", StringComparison.OrdinalIgnoreCase),
        Kind.EnumMember => string.Equals(name, "Name", StringComparison.OrdinalIgnoreCase) || IsRefusedByMSVBAButAsATypeMember(name),
        _ => IsRefusedByMSVBAButAsATypeMember(name),
    };

    // whether a name written without brackets, of an Enum member or of a member of a user-defined type, is reported here.
    internal static bool ReportsMember(string name, bool enumMember)
        => enumMember ? EnumMemberNamesTheSpecificationReserves.Contains(name) || IsRefusedByMSVBA(name, Kind.EnumMember) : IsRefusedByMSVBA(name, Kind.TypeMember);

    // the brackets are no part of the name the tree keeps, and are written around it; a type-declaration character (Long&) is one character more.
    internal static bool IsBracketed(string name, SourceRange written)
        => written.Start.Line == written.End.Line && written.End.Character - written.Start.Character >= name.Length + 2;

    private static AnalyzerFinding Finding(RDCoreDiagnosticId id, SourceRange range, string message, string name)
        => new(id.ToCode(), range, DiagnosticSeverity.Warning, AnalyzerMessages.Format(message, name));

    private enum Kind
    {
        Other,
        EnumMember,
        TypeMember,
    }
}
