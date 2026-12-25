using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using static RDCore.Runtime.Execution.External.Application.GlobalObjects;
using static RDCore.SDK.Runtime.Libraries.MemberKind;

namespace RDCore.Runtime.Execution.External.Application;

/// <summary>
/// Runs Visual Basic 6.0's <c>Screen</c> (of <c>VB.Global</c>) and the members of the one object it is, which the platform holds itself.
/// </summary>
/// <remarks>
/// <para>
/// <c>Width</c> and <c>Height</c> are the primary screen's size in twips, which the form host reads: error 429 when it has no RDForms.
/// <c>TwipsPerPixelX</c> and <c>TwipsPerPixelY</c> are 15 and ask no host. <c>MousePointer</c> keeps the pointer the program assigns, 0 to 15 or 99,
/// and changes none on the screen. Every other member raises error 438.
/// </para>
/// </remarks>
/// <param name="session">The session whose program asks.</param>
public sealed class ScreenCallProvider(IRuntimeSession session) : IExternalCallProvider, IExternalObjectOwner
{
    /// <summary>
    /// The form host that reads the screen's size: <see cref="UnavailableFormHost.Instance"/> unless it is set.
    /// </summary>
    public IFormHost Forms { get; init; } = UnavailableFormHost.Instance;

    private const string Library = "VB";
    private const string ClassName = "Screen";
    private const string GlobalKey = "VB.Global.Screen/get";
    private const string MemberPrefix = "VB.Screen.";

    // RDForms' pixel is 1/96 inch at any scaling.
    private const double TwipsPerPixel = 15;

    /// <inheritdoc/>
    public bool CanDispatch(ExternalCallRequest request)
        => !request.IsCreation
            && request.Member.GetProperty(SymbolProperties.ExternalTarget) is { } key
            && (key == GlobalKey || key.StartsWith(MemberPrefix, StringComparison.Ordinal) && IsScreen(request));

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        var key = request.Member.GetProperty(SymbolProperties.ExternalTarget)!;
        return key == GlobalKey
            ? Instance(session, resolver, this, SessionScreen.Of(session), Library, ClassName)
            : Member(request, resolver, key);
    }

    /// <inheritdoc/>
    public void Release(object handle) => GlobalObjects.Release(handle);

    private RuntimeSemanticsEvaluationResult Member(ExternalCallRequest request, IRuntimeSymbolResolver resolver, string key)
    {
        if (!LibrarySymbolReader.TryParseExternalTarget(key, out var target))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var screen = SessionScreen.Of(session);
        var name = target.Member;
        return (name.ToUpperInvariant(), target.Kind) switch
        {
            ("WIDTH", PropertyGet) => Side(request, size => size.Width),
            ("HEIGHT", PropertyGet) => Side(request, size => size.Height),
            ("TWIPSPERPIXELX" or "TWIPSPERPIXELY", PropertyGet) => Success(new VBSingleValue((float)TwipsPerPixel)),
            ("MOUSEPOINTER", PropertyGet) => Success(new VBIntegerValue(screen.MousePointer)),
            ("MOUSEPOINTER", PropertyLet) => PointerAssigned(request, resolver, screen),
            _ => Error(VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, request, $"Screen.{name} is not implemented"),
        };
    }

    // a side of the screen, in twips. The host is asked with the turn given up, as for a call of a form: it can be handling an event of this session.
    private RuntimeSemanticsEvaluationResult Side(ExternalCallRequest request, Func<ScreenSize, double> side)
    {
        var unattended = session.RunsUnattended;
        try
        {
            ScreenSize size;
            using (session.Turn.Yield())
            {
                size = Forms.GetScreenSize(unattended);
            }

            return Success(new VBSingleValue((float)(side(size) * TwipsPerPixel)));
        }
        catch (AutomationException failure)
        {
            return RuntimeSemanticsEvaluationResult.Error(AutomationErrors.ToError(failure, request.CallSite, request.Describe(), creating: true));
        }
    }

    // VB6 keeps vbDefault (0) to vbSizeAll (15), and vbCustom (99): any other value is 380, and changes nothing.
    private static RuntimeSemanticsEvaluationResult PointerAssigned(ExternalCallRequest request, IRuntimeSymbolResolver resolver, SessionScreen screen)
    {
        var refused = false;
        var assigned = Assigned(request, resolver, value =>
        {
            if (value is VBIntegerValue { Value: var pointer } && pointer is >= 0 and <= 15 or 99)
            {
                screen.MousePointer = pointer;
            }
            else
            {
                refused = true;
            }
        });
        return refused ? Error(VBRuntimeErrorId.InvalidPropertyValue, request, "the mouse pointer is 0 to 15, or 99") : assigned;
    }

    private bool IsScreen(ExternalCallRequest request)
        => request.Arguments is [VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var receiver }, ..]
            && session.ExternalObjects.TryGet(receiver, out var owner, out var handle) && owner is ScreenCallProvider && handle is SessionScreen;
}
