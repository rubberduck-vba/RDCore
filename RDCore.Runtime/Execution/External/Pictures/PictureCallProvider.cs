using RDCore.External.Automation;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics.Conversion;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Runtime.Stdole;
using RDCore.SDK.Semantics;
using RDCore.SDK.Workspace.Pictures;

namespace RDCore.Runtime.Execution.External.Pictures;

/// <summary>
/// Runs <c>LoadPicture</c> and <c>SavePicture</c> (stdole's, of <c>StdFunctions</c>, and Visual Basic 6.0's, of <c>VB.Global</c>: one implementation) and the
/// members of the <c>stdole.StdPicture</c> objects they make, which the platform holds itself: a picture is its file, read through the session's file channels.
/// </summary>
/// <remarks>
/// <para>
/// A picture is what its file's header says it is (<see cref="PictureHeader"/>): its <c>Type</c>, and its <c>Width</c> and <c>Height</c> in HIMETRIC units. An
/// icon or a cursor is its image of the size asked for, or its first. A PNG is a bitmap that keeps its alpha channel, and an icon's or a cursor's image stored as
/// a PNG loads as any other: RD-VBA additions, where MS-VBA raises 481.
/// </para>
/// <para>
/// <c>Handle</c>, the default member, is a value that tells one picture from another, and 0 for none: there is no graphics device behind it to hand to a
/// <c>Declare</c>d procedure.
/// </para>
/// </remarks>
/// <param name="session">The session whose pictures these are, and whose file channels read and write them.</param>
public sealed class PictureCallProvider(IRuntimeSession session) : IExternalCallProvider, IExternalObjectOwner
{
    private const string Library = "stdole";
    private const string ClassName = "StdPicture";

    private static readonly HashSet<string> LoadKeys = ["stdole.StdFunctions.LoadPicture/method", "VB.Global.LoadPicture/method"];
    private static readonly HashSet<string> SaveKeys = ["stdole.StdFunctions.SavePicture/method", "VB.Global.SavePicture/method"];

    // what an icon is loaded at when no size is asked for: the system's icon size.
    private const int IconSide = 32;

    // Visual Basic 6.0's sizes (LoadPictureSizeConstants): the system's small and large icons, the shell's, and the size X and Y say.
    private const int SmallIconSide = 16;
    private const int CustomSize = 4;

    // what MS-VBA raises for hPal on a picture with no palette (E_FAIL).
    private const int Failed = unchecked((int)0x80004005);

    private int _handles;

    // LoadPicture reads a file, SavePicture writes one; a picture's own members reach nothing outside the session.
    public ExecutionCategory CategoryOf(ExternalCallRequest request)
        => request.Member.GetProperty(SymbolProperties.ExternalTarget) is not { } key ? ExecutionCategory.Workspace
            : LoadKeys.Contains(key) ? ExecutionCategory.FileSystemRead
            : SaveKeys.Contains(key) ? ExecutionCategory.FileSystemWrite
            : ExecutionCategory.Workspace;

    /// <inheritdoc/>
    public bool CanDispatch(ExternalCallRequest request)
        => request.IsCreation
            ? IsStdPicture(request.Creates!)
            : request.Member.GetProperty(SymbolProperties.ExternalTarget) is { } key && (LoadKeys.Contains(key) || SaveKeys.Contains(key) || PictureOf(request) is not null);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        if (request.IsCreation)
        {
            return Create(request, resolver);
        }

        var key = request.Member.GetProperty(SymbolProperties.ExternalTarget)!;
        try
        {
            return LoadKeys.Contains(key) ? Load(request, resolver, visualBasic: key.StartsWith("VB.", StringComparison.Ordinal))
                : SaveKeys.Contains(key) ? Save(request, resolver)
                : Member(request, resolver, key);
        }
        catch (AutomationException failure)
        {
            return RuntimeSemanticsEvaluationResult.Error(AutomationErrors.ToError(failure, request.CallSite, request.Describe()));
        }
    }

    /// <inheritdoc/>
    public void Release(object handle)
    {
        // a picture is its bytes, which the collector takes back with the object.
    }

    private static bool IsStdPicture(VBClassModuleSymbol classModule)
        => classModule.Name.Equals(ClassName, StringComparison.OrdinalIgnoreCase)
            && Library.Equals(classModule.GetProperty(SymbolProperties.Library), StringComparison.OrdinalIgnoreCase);

    // New StdPicture: an object that holds no picture.
    private RuntimeSemanticsEvaluationResult Create(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        if (request.Arguments is not [var created] || IdentityOf(created, resolver) is not { } identity)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        session.ExternalObjects.Bind(identity, this, StdPictureObject.CreateNew());
        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    // stdole's LoadPicture([FileName], [widthDesired], [heightDesired], [flags]) and Visual Basic 6.0's LoadPicture([FileName], [Size], [ColorDepth], [X], [Y]).
    // flags and ColorDepth change nothing a program can read.
    private RuntimeSemanticsEvaluationResult Load(ExternalCallRequest request, IRuntimeSymbolResolver resolver, bool visualBasic)
    {
        var arguments = Arguments(request, resolver);
        var name = arguments.Length > 0 ? Variant(arguments[0]) : null;

        // no file name is a picture of nothing.
        if (name is null or VBMissingValue or VBEmptyValue)
        {
            return Made(StdPictureObject.CreateEmpty(), resolver);
        }

        if (name is VBNullValue)
        {
            return Error(VBRuntimeErrorId.TypeMismatch, request, "a file name is no Null");
        }

        if (ValueConversions.ToText(name, session.Environment.Culture, session.Environment.Regional) is not { IsSuccess: true, Value: VBStringValue { Value: var text } })
        {
            return Error(VBRuntimeErrorId.TypeMismatch, request, "a file name is a String");
        }

        if (string.IsNullOrEmpty(text))
        {
            return Made(StdPictureObject.CreateEmpty(), resolver);
        }

        var regional = session.Environment.Regional;
        var (width, height) = visualBasic ? VisualBasicSize(arguments, regional) : (Whole(arguments, 1, regional), Whole(arguments, 2, regional));
        if (ReadFile(text, request, out var bytes) is { } refused)
        {
            return refused;
        }

        return StdPictureObject.TryLoad(bytes, width, height, NextHandle, out var picture) switch
        {
            StdPictureLoadFailure.None => Made(picture!, resolver),
            StdPictureLoadFailure.InvalidPicture => Error(VBRuntimeErrorId.InvalidPicture, request, $"'{text}' is not a picture LoadPicture reads"),
            StdPictureLoadFailure.CutShort => throw new AutomationException(
                (int)StdPictureLoadFailure.CutShort, string.Format(System.Globalization.CultureInfo.CurrentCulture, Exceptions.VBLoadPicture_CutShort_Verbose, request.Describe())),
            var failure => throw new AutomationException(
                (int)failure, string.Format(System.Globalization.CultureInfo.CurrentCulture, Exceptions.VBLoadPicture_MetafileStatesNoSize_Verbose, request.Describe())),
        };
    }

    private RuntimeSemanticsEvaluationResult? ReadFile(string path, ExternalCallRequest request, out byte[] bytes)
    {
        bytes = [];
        if (NoFileNamed(path, request) is { } unnamed)
        {
            return unnamed;
        }

        var error = session.Files.TryReadAll(path, out bytes);
        return error is { } code ? RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(code, request.CallSite, $"{request.Describe()}: '{path}'")) : null;
    }

    // a name ending in a separator is a path that reaches no file, and a pattern names none: to load and to save alike.
    private static RuntimeSemanticsEvaluationResult? NoFileNamed(string path, ExternalCallRequest request)
    {
        if (path.EndsWith('\\') || path.EndsWith('/'))
        {
            return Error(VBRuntimeErrorId.PathNotFound, request, $"'{path}' names a folder");
        }

        return path.IndexOfAny(['*', '?']) >= 0
            ? Error(VBRuntimeErrorId.PathOrFileAccessError, request, $"'{path}' is a pattern")
            : null;
    }

    // Size: the system's small icon or its large one, the shell's (the same sizes here), or X by Y; nothing is the size stdole's LoadPicture takes for none.
    private static (int Width, int Height) VisualBasicSize(VBTypedValue?[] arguments, RegionalSettings regional)
    {
        if (arguments.Length < 2 || Variant(arguments[1]) is null or VBMissingValue or VBEmptyValue)
        {
            return (0, 0);
        }

        return Whole(arguments, 1, regional) switch
        {
            0 or 2 => (SmallIconSide, SmallIconSide),
            CustomSize => (Whole(arguments, 3, regional), Whole(arguments, 4, regional)),
            _ => (IconSide, IconSide),
        };
    }

    private RuntimeSemanticsEvaluationResult Made(StdPictureObject picture, IRuntimeSymbolResolver resolver)
    {
        if (ServerObjects.Current(resolver, Library, ClassName) is not { } classModule)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var identity = session.Objects.CreateObject();
        session.Symbols.CreateInstance(identity, classModule);
        session.ExternalObjects.Bind(identity, this, picture);
        return RuntimeSemanticsEvaluationResult.Success(new VBObjectValue(identity));
    }

    private int NextHandle() => ++_handles;

    // SavePicture Picture, FileName.
    private RuntimeSemanticsEvaluationResult Save(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        var arguments = Arguments(request, resolver);
        var picture = arguments.Length > 0 ? PictureAt(arguments[0]) : null;
        if (picture is null || picture is { Format: null, IsNew: false })
        {
            return Error(VBRuntimeErrorId.InvalidPropertyValue, request, "there is no picture to save");
        }

        var path = arguments.Length > 1 && arguments[1] is VBStringValue { Value: var text } ? text ?? string.Empty : string.Empty;
        if (path.Length == 0)
        {
            return Error(VBRuntimeErrorId.FileNotFound, request, "no file name");
        }

        if (NoFileNamed(path, request) is { } unnamed)
        {
            return unnamed;
        }

        if (SavedPicture.BytesOf(picture) is not { } bytes)
        {
            return Error(VBRuntimeErrorId.ObjectDoesntSupportThisAction, request, $"saving a picture of the format {picture.Format} is not implemented");
        }

        return session.Files.TryWriteAll(path, bytes) is { } code
            ? RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(code, request.CallSite, $"{request.Describe()}: '{path}'"))
            : RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    // Handle, hPal, Type, Width and Height.
    private RuntimeSemanticsEvaluationResult Member(ExternalCallRequest request, IRuntimeSymbolResolver resolver, string key)
    {
        var picture = PictureOf(request)!;
        if (!LibrarySymbolReader.TryParseExternalTarget(key, out var target))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var name = target.Member;
        return (name.ToUpperInvariant(), target.Kind) switch
        {
            ("HANDLE", MemberKind.PropertyGet) => Success(new VBLongValue(picture.Handle)),
            ("TYPE", MemberKind.PropertyGet) => Success(new VBIntegerValue(picture.Type)),
            ("WIDTH", MemberKind.PropertyGet) => Success(new VBLongValue(picture.Width)),
            ("HEIGHT", MemberKind.PropertyGet) => Success(new VBLongValue(picture.Height)),
            ("HPAL", MemberKind.PropertyGet) when picture.HasPalette => Success(new VBLongValue(picture.Palette)),
            ("HPAL", MemberKind.PropertyLet) when picture.HasPalette => SetPalette(picture, request, resolver),
            // a picture that is not a bitmap has no palette, to read or to assign: the method fails.
            ("HPAL", _) => throw new AutomationException(Failed, "Method 'hPal' of object 'Picture' failed"),
            _ => Error(VBRuntimeErrorId.ObjectDoesntSupportThisAction, request, $"{name} is not implemented for a picture"),
        };
    }

    private RuntimeSemanticsEvaluationResult SetPalette(StdPictureObject picture, ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        picture.Palette = Arguments(request, resolver) is [_, VBLongValue { Value: var value }, ..] ? value : 0;
        return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
    }

    // the picture the receiver of a member's call is, when it is one of these.
    private StdPictureObject? PictureOf(ExternalCallRequest request)
        => request.Arguments is [VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var receiver }, ..]
            && session.ExternalObjects.TryGet(receiver, out var owner, out var handle) && ReferenceEquals(owner, this)
            ? handle as StdPictureObject
            : null;

    // the picture an argument is: one of these, or one a server holds (a form's file's), made here from what the server says it pictures.
    private StdPictureObject? PictureAt(VBTypedValue? argument)
    {
        if (argument is not VBObjectValue value || value.IsNothing() || !session.ExternalObjects.TryGet(value.Value, out var owner, out var handle))
        {
            return null;
        }

        if (ReferenceEquals(owner, this))
        {
            return handle as StdPictureObject;
        }

        if (owner is not IAutomationServer server)
        {
            return null;
        }

        SessionPicture? content;
        using (session.Turn.Yield())
        {
            content = server.PictureOf(handle);
        }

        if (content is null)
        {
            return null;
        }

        return content.Bytes.Length == 0 ? StdPictureObject.CreateEmpty()
            : StdPictureObject.TryLoad(content.Bytes, content.Width, content.Height, NextHandle, out var picture) is StdPictureLoadFailure.None ? picture
            : null;
    }

    private static VBRuntimeObjectId? IdentityOf(IRuntimeValue argument, IRuntimeSymbolResolver resolver)
        => Read(argument, VBObjectType.TypeInfo, resolver) is VBObjectValue value && !value.IsNothing() ? value.Value : null;

    // the arguments as the types their parameters declare, which the caller Let-coerced them to. A procedure of a module has no receiver to skip.
    private static VBTypedValue?[] Arguments(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        var parameters = MemberParameters.Of(request.Member);
        return [.. request.Arguments.Select((argument, index) => index < parameters.Length ? Read(argument, parameters[index].ResolvedType, resolver) : null)];
    }

    // an argument as the type its parameter declares; one passed by reference is the variable it names. A member of an enumeration is a Long (MS-VBAL §5.2.3.4).
    private static VBTypedValue? Read(IRuntimeValue argument, VBType declared, IRuntimeSymbolResolver resolver)
    {
        while (argument is VBRuntimeReference reference && resolver.TryRead(reference, declared, out var cell))
        {
            argument = cell.Value;
        }

        return declared is VBEnumType
            ? new VBLongValue(Convert.ToInt32(argument.BoxedValue, System.Globalization.CultureInfo.InvariantCulture))
            : declared.CreateValue(new ValueBindingHandle(argument));
    }

    private static VBTypedValue? Variant(VBTypedValue? value) => value is VBVariantValue { TypedValue: var wrapped } ? wrapped : value;

    // a whole-number argument, 0 when it is omitted or is not a number.
    private static int Whole(VBTypedValue?[] arguments, int index, RegionalSettings regional)
        => index < arguments.Length && Variant(arguments[index]) is { } value and not (VBMissingValue or VBEmptyValue)
            && ValueConversions.ToNumeric(value, VBLongType.TypeInfo, regional) is { IsSuccess: true, Value: VBLongValue { Value: var whole } }
            ? whole
            : 0;

    private static RuntimeSemanticsEvaluationResult Success(VBTypedValue value) => RuntimeSemanticsEvaluationResult.Success(value);

    private static RuntimeSemanticsEvaluationResult Error(VBRuntimeErrorId error, ExternalCallRequest request, string detail)
        => RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(error, request.CallSite, $"{request.Describe()}: {detail}"));
}
