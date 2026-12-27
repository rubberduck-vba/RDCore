using RDCore.External.Forms;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using System.Runtime.CompilerServices;
using static RDCore.Runtime.Execution.External.Application.GlobalObjects;
using static RDCore.SDK.Runtime.Libraries.MemberKind;

namespace RDCore.Runtime.Execution.External.Application;

/// <summary>
/// Runs Visual Basic 6.0's <c>Screen</c> (of <c>VB.Global</c>) and RDForms' (of <c>RDForms.Globals</c>), and the members of the two objects, which the platform
/// holds itself.
/// </summary>
/// <remarks>
/// <para>
/// <c>Width</c> and <c>Height</c> are the primary screen's size, which the form host reads: a <c>Single</c>, in twips, of VB's object, and a <c>Double</c>, in
/// pixels, of RDForms'. Error 429 when the host has no RDForms. <c>TwipsPerPixelX</c> and <c>TwipsPerPixelY</c> ask no host: 15 of VB's, and 1 of RDForms', so
/// that <c>Width / TwipsPerPixelX</c> is a number of pixels of either. <c>MousePointer</c>
/// keeps the pointer the program assigns to either object, 0 to 15 or 99, and changes none on the screen. Every other member raises error 438.
/// </para>
/// </remarks>
/// <param name="session">The session whose program asks.</param>
public sealed class ScreenCallProvider(IRuntimeSession session) : IExternalCallProvider, IExternalObjectOwner
{
    /// <summary>
    /// The form host that reads the screen's size: <see cref="UnavailableFormHost.Instance"/> unless it is set.
    /// </summary>
    public IFormHost Forms { get; init; } = UnavailableFormHost.Instance;

    private const string ClassName = "Screen";
    private const string MemberPrefix = "RDForms.Screen.";
    private const string VisualBasicMemberPrefix = "VB.Screen.";
    private const string Global = "RDForms.Globals.Screen/get";
    private const string VisualBasicGlobal = "VB.Global.Screen/get";

    // RDForms' pixel is 1/96 inch at any scaling.
    private const double TwipsPerPixel = 15;

    /// <inheritdoc/>
    public bool CanDispatch(ExternalCallRequest request)
        => !request.IsCreation
            && request.Member.GetProperty(SymbolProperties.ExternalTarget) is { } key
            && (key is Global or VisualBasicGlobal
                || (key.StartsWith(MemberPrefix, StringComparison.Ordinal) || IsVisualBasic(key)) && IsOf<SessionScreen>(session, request));

    // whether a member is one of VB's object, not of RDForms'.
    private static bool IsVisualBasic(string key) => key.StartsWith(VisualBasicMemberPrefix, StringComparison.Ordinal);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        var key = request.Member.GetProperty(SymbolProperties.ExternalTarget)!;
        return key switch
        {
            VisualBasicGlobal => Instance(session, resolver, this, SessionScreen.Of(session, visualBasic: true), "VB", ClassName),
            Global => Instance(session, resolver, this, SessionScreen.Of(session, visualBasic: false), "RDForms", ClassName),
            _ => Member(request, resolver, key),
        };
    }

    /// <inheritdoc/>
    public void Release(object handle) => GlobalObjects.Release(handle);

    private RuntimeSemanticsEvaluationResult Member(ExternalCallRequest request, IRuntimeSymbolResolver resolver, string key)
    {
        if (!LibrarySymbolReader.TryParseExternalTarget(key, out var target))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var pointer = SessionScreen.PointerOf(session);
        var isVisualBasic = IsVisualBasic(key);
        var name = target.Member;
        return (name.ToUpperInvariant(), target.Kind) switch
        {
            ("WIDTH", PropertyGet) => Side(request, size => size.Width, isVisualBasic),
            ("HEIGHT", PropertyGet) => Side(request, size => size.Height, isVisualBasic),
            ("TWIPSPERPIXELX" or "TWIPSPERPIXELY", PropertyGet) => Success(new VBSingleValue(isVisualBasic ? (float)TwipsPerPixel : 1)),
            ("MOUSEPOINTER", PropertyGet) => Success(new VBIntegerValue(pointer.Value)),
            ("MOUSEPOINTER", PropertyLet) => PointerAssigned(request, resolver, pointer),
            _ => Error(VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, request, $"Screen.{name} is not implemented"),
        };
    }

    // a side of the screen, in the unit of the lengths of the object's library.
    private RuntimeSemanticsEvaluationResult Side(ExternalCallRequest request, Func<ScreenSize, double> side, bool isVisualBasic)
        => AskHost(session, request, unattended =>
        {
            var pixels = side(Forms.GetScreenSize(unattended));
            return isVisualBasic ? new VBSingleValue((float)(pixels * TwipsPerPixel)) : new VBDoubleValue(pixels);
        });

    // VB6 keeps vbDefault (0) to vbSizeAll (15), and vbCustom (99): any other value is 380, and changes nothing.
    private static RuntimeSemanticsEvaluationResult PointerAssigned(ExternalCallRequest request, IRuntimeSymbolResolver resolver, StrongBox<short> kept)
    {
        var refused = false;
        var assigned = Assigned(request, resolver, value =>
        {
            if (value is VBIntegerValue { Value: var pointer } && pointer is >= 0 and <= 15 or 99)
            {
                kept.Value = pointer;
            }
            else
            {
                refused = true;
            }
        });
        return refused ? Error(VBRuntimeErrorId.InvalidPropertyValue, request, "the mouse pointer is 0 to 15, or 99") : assigned;
    }
}
