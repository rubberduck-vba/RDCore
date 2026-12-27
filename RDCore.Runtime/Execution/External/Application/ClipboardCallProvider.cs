using RDCore.External.Forms;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Flow;
using RDCore.Runtime.Semantics.Conversion;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using static RDCore.Runtime.Execution.External.Application.GlobalObjects;

namespace RDCore.Runtime.Execution.External.Application;

/// <summary>
/// Runs RDForms' <c>Clipboard</c>, an <c>RDForms.DataObject</c>, and Visual Basic 6.0's, a <c>VB.Clipboard</c>, and their members for text: <c>SetText</c>,
/// <c>GetText</c>, <c>GetFormat</c> and <c>Clear</c>.
/// </summary>
/// <remarks>
/// A VB6 project names VB's object, with an RDForms form or without: its language references <c>VB</c> before RDForms. The two are one clipboard. VB's takes a
/// format as VB6 does, a String that is a number included; RDForms' keeps a String for the name of a kind of data of the program's own.
/// <para>
/// The form host reads and writes the clipboard: error 429 when it has no RDForms, and 521 when another program holds the clipboard. A program that runs
/// unattended has a clipboard in memory, never the system's. Another kind of data than text, and every other member, raises error 438.
/// </para>
/// </remarks>
/// <param name="session">The session whose program asks.</param>
public sealed class ClipboardCallProvider(IRuntimeSession session) : IExternalCallProvider, IExternalObjectOwner
{
    /// <summary>
    /// The form host that reads and writes the clipboard: <see cref="UnavailableFormHost.Instance"/> unless it is set.
    /// </summary>
    public IFormHost Forms { get; init; } = UnavailableFormHost.Instance;

    private const string MemberPrefix = "RDForms.DataObject.";
    private const string VisualBasicMemberPrefix = "VB.Clipboard.";

    // the format of text, vbCFText, and those of what the clipboard can hold and RDForms does not read yet: a bitmap, a DIB and files.
    private const short Text = 1;
    private static readonly short[] NotRead = [2, 8, 15];

    // VB6's formats of text that are not read yet: vbCFRTF and vbCFLink.
    private static readonly short[] NotReadOfVisualBasic = [-16639, -16640];

    /// <inheritdoc/>
    public bool CanDispatch(ExternalCallRequest request)
        => !request.IsCreation
            && request.Member.GetProperty(SymbolProperties.ExternalTarget) is { } key
            && (IsGlobal(key) || (key.StartsWith(MemberPrefix, StringComparison.Ordinal) || key.StartsWith(VisualBasicMemberPrefix, StringComparison.Ordinal))
                && IsOf<SessionClipboard>(session, request));

    private static bool IsGlobal(string? key) => key is PolicedCallSites.Clipboard or PolicedCallSites.VisualBasicClipboard;

    // whether a member is one of VB's object, not of RDForms'.
    private static bool IsVisualBasic(ExternalCallRequest request)
        => request.Member.GetProperty(SymbolProperties.ExternalTarget)?.StartsWith(VisualBasicMemberPrefix, StringComparison.Ordinal) == true;

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        var key = request.Member.GetProperty(SymbolProperties.ExternalTarget)!;
        if (IsGlobal(key))
        {
            return key == PolicedCallSites.VisualBasicClipboard
                ? Instance(session, resolver, this, SessionClipboard.Of(session, visualBasic: true), "VB", "Clipboard")
                : Instance(session, resolver, this, SessionClipboard.Of(session, visualBasic: false), "RDForms", "DataObject");
        }

        if (!LibrarySymbolReader.TryParseExternalTarget(key, out var target))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        return target.Member.ToUpperInvariant() switch
        {
            "CLEAR" => Written(request, null),
            "GETFORMAT" => GetFormat(request),
            "GETTEXT" => RefusedFormat(request, 1) ?? AskHost(session, request,
                unattended => new VBStringValue(Forms.GetClipboardText(unattended) ?? string.Empty)),
            "SETTEXT" => RefusedFormat(request, 2) ?? SetText(request, resolver),
            _ => NotImplemented(request, target.Member),
        };
    }

    // naming the object reaches nothing yet; every member of it reaches the clipboard.
    /// <inheritdoc/>
    public ExecutionCategory CategoryOf(ExternalCallRequest request)
        => IsGlobal(request.Member.GetProperty(SymbolProperties.ExternalTarget)) ? ExecutionCategory.Workspace : ExecutionCategory.Clipboard;

    /// <inheritdoc/>
    public void Release(object handle) => GlobalObjects.Release(handle);

    // a kind of data that is not read is not said to be missing.
    private RuntimeSemanticsEvaluationResult GetFormat(ExternalCallRequest request)
        => ReadFormat(request, Given(request, 1), out var format) is { } refused ? refused
            : format == Text ? AskHost(session, request, unattended => new VBBooleanValue(Forms.ClipboardHasText(unattended)))
            : NotRead.Contains(format) || IsNotReadOfVisualBasic(request, format) ? NotImplemented(request, $"the format {format}")
            : Success(new VBBooleanValue(false));

    // the text ends at its first Chr$(0), as in Visual Basic 6.0: what follows it is not on the clipboard.
    private RuntimeSemanticsEvaluationResult SetText(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        if (request.Arguments.Length < 2
            || Read(request.Arguments[1], VBStringType.TypeInfo, resolver) is not VBStringValue { Value: var text })
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var given = text ?? string.Empty;
        return Written(request, given.IndexOf('\0') is var end and >= 0 ? given[..end] : given);
    }

    private RuntimeSemanticsEvaluationResult Written(ExternalCallRequest request, string? text) => AskHost(session, request, unattended =>
    {
        Forms.SetClipboardText(text, unattended);
        return VBVoidValue.Void;
    });

    // what refuses the optional format of GetText and SetText; null when the call is for text, which it is with no format.
    private RuntimeSemanticsEvaluationResult? RefusedFormat(ExternalCallRequest request, int index)
        => Given(request, index) is not { } given || given is VBMissingValue ? null
            // VB6's GetText and SetText raise 13 for Null. Its GetFormat raises 94, as Null becomes an Integer.
            : given is VBNullValue && IsVisualBasic(request) ? Error(VBRuntimeErrorId.TypeMismatch, request, "a format is an Integer")
            : ReadFormat(request, given, out var format) is { } refused ? refused
            : format == Text ? null
            : IsNotReadOfVisualBasic(request, format) ? NotImplemented(request, $"the format {format}")
            : Error(VBRuntimeErrorId.InvalidClipboardFormat, request, $"{format} is not a format of text");

    private static bool IsNotReadOfVisualBasic(ExternalCallRequest request, short format) => NotReadOfVisualBasic.Contains(format) && IsVisualBasic(request);

    // a format as the Integer it is, and what refuses it. A String is the name of a kind of data of the program's own, on RDForms' object.
    private RuntimeSemanticsEvaluationResult? ReadFormat(ExternalCallRequest request, VBTypedValue? given, out short format)
    {
        format = 0;
        if (given is VBStringValue { Value: var name } && !IsVisualBasic(request))
        {
            return NotImplemented(request, $"the format \"{name}\"");
        }

        var converted = given is null ? ValueConversionResult.NotApplicable : ValueConversions.ToNumeric(given, VBIntegerType.TypeInfo, session.Environment.Regional);
        if (converted is not { IsSuccess: true, Value: VBIntegerValue { Value: var number } })
        {
            return Error(converted.Error ?? VBRuntimeErrorId.TypeMismatch, request, "a format is an Integer");
        }

        format = number;
        return null;
    }

    // the value of a format, a Variant, or the Integer that VB's GetFormat declares; null for one that is not there.
    private static VBTypedValue? Given(ExternalCallRequest request, int index)
        => index >= request.Arguments.Length ? null
            : request.Arguments[index] is VBRuntimeVariantValue { WrappedValue: var value } ? value
            : VBIntegerType.TypeInfo.CreateValue(new ValueBindingHandle(request.Arguments[index]));

    private static RuntimeSemanticsEvaluationResult NotImplemented(ExternalCallRequest request, string what)
        => Error(VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, request, $"{what} is not implemented for the clipboard");
}
