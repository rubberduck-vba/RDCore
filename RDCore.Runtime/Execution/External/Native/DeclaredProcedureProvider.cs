using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.SDK;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using System.Globalization;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Runtime;

namespace RDCore.Runtime.Execution.External.Native;

/// <summary>
/// Calls the procedures of native libraries that <c>Declare</c> statements name (<strong>MS-VBAL §5.2.3.5</strong>).
/// </summary>
/// <remarks>
/// <para>
/// "An external procedure is invoked and arguments passed as if the external procedure was a procedure defined in the VBA language": the arguments are bound as
/// they are for any procedure, and what is left to this is to say how each is handed to the function, the way MS-VBA hands it, which is the implementation-defined part:
/// </para>
/// <list type="bullet">
/// <item>a number is passed as the number it is - an <c>Integer</c> as 16 bits, a <c>Long</c> as 32, a <c>LongPtr</c> as a pointer, a <c>Boolean</c> as a
/// <c>VARIANT_BOOL</c>, a <c>Currency</c> as its scaled 64 bits, a <c>Date</c> as its serial number;</item>
/// <item>a <c>ByVal String</c> is a pointer to a copy of it in the ANSI code page of the environment, which the function may write to, and what it wrote is
/// the variable's when it returns - that is what makes <c>GetWindowText hwnd, buffer, 255</c> work;</item>
/// <item>a <c>ByRef String</c> is a pointer to a <c>BSTR</c> of ANSI characters, and a <c>String</c> a function returns is one;</item>
/// <item>anything else <c>ByRef</c> is a pointer to the value, and what the function left there is the variable's; an element of an array is where it is in
/// the array, among the elements around it: in the array itself when the call is made in the process that runs the program and the array holds its elements
/// as bytes, laid out as MS-VBA lays them out, and otherwise in a copy of the array, which the array is given back. So is a record, and a field where it is
/// in the record; and a <c>ByRef</c> parameter of the program's own is the element or the field it was given;</item>
/// <item>an <c>As Any</c> parameter takes whatever the argument is, the way it would be passed to a parameter of its own type;</item>
/// <item>a <c>Variant</c> given to an <c>As Any</c> parameter without <c>ByVal</c> is the address of a <c>VARIANT</c>: its type, and its data 8 bytes in. The
/// variable is what the function left there when that is not what it was given, and is not assigned otherwise;</item>
/// <item>an argument written <c>ByVal</c> is passed by value, to a <c>ByRef</c> parameter too, <c>As Any</c> or not: <c>CopyMemory L, ByVal "abcd", 4</c>
/// copies the characters of an ANSI copy of the <c>String</c>, and <c>CopyMemory L, ByVal p, 4</c> the four bytes at the address <c>p</c>;</item>
/// <item>a <c>Single</c>, a <c>Double</c> or a <c>Date</c> passed by value to an <c>As Any</c> parameter is an integer of the same bits, which a calling
/// convention passes where it passes an integer;</item>
/// <item>a <c>Variant</c> is a <c>VARIANT</c>.</item>
/// </list>
/// <para>
/// The call itself is made by what the session was composed with (<see cref="INativeLibraryHost"/>) - the external host, a process of its own. After every call
/// <c>Err.LastDllError</c> is the system error code the function left. A library that is not there is error 53, "File not found", and a function the library does
/// not export is error 453, "Can't find DLL entry point". A function that takes down the process that called it - which MS-VBA would not survive - is error 49,
/// "Bad DLL calling convention": what a native function does to its caller when it is declared wrongly.
/// </para>
/// <para>
/// An array is never passed: a parameter that is one is error 48, naming it, before its argument is evaluated (<see cref="NativeRefusals"/>).
/// An object is not passed, and neither is a procedure's address (<c>AddressOf</c>): a <c>Declare</c> that takes one cannot be run, and says so.
/// </para>
/// <para>
/// Whether a program may call one at all is the policy over library imports (the rule of <c>LibraryImports</c> in
/// <c>RuntimeEnvironmentProfile.ExecutionPolicy</c>), which every such call passes before it reaches this.
/// </para>
/// </remarks>
/// <param name="session">The session whose programs make the calls.</param>
/// <param name="world">What makes the calls: its <see cref="ExternalWorld.Libraries"/>, or for a library the policy trusts, its
/// <see cref="ExternalWorld.InProcessLibraries"/> where the host allows them.</param>
/// <param name="bodies">Every procedure's lowered body: what decides whether the session's trusted libraries may run in process.</param>
public sealed class DeclaredProcedureProvider(IRuntimeSession session, ExternalWorld world, IReadOnlyDictionary<SemanticId, InstructionList> bodies)
    : IExternalCallProvider
{
    /// <inheritdoc/>
    public bool CanDispatch(ExternalCallRequest request) => request.IsLibraryImport;

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        // the external host has no address in the memory of this process.
        var libraries = LibrariesOf(request);
        var pinned = ReferenceEquals(libraries, world.InProcessLibraries) ? new List<PinnedElement>() : null;
        try
        {
            return MakeCall(request, resolver, libraries, pinned);
        }
        finally
        {
            foreach (var element in pinned ?? [])
            {
                element.Release();
            }
        }
    }

    // makes the call in the process libraries is; pinned takes each element of an array given where it is, none given so when it is null.
    private RuntimeSemanticsEvaluationResult MakeCall(ExternalCallRequest request, IRuntimeSymbolResolver resolver, INativeLibraryHost libraries,
        List<PinnedElement>? pinned)
    {
        var member = request.Member;
        // as written: the binder looks the entry point up by its case.
        var entryPoint = ExecutionTarget.EntryPointOf(member) ?? member.Name;

        var parameters = MemberParameters.Of(member);
        var arguments = new NativeArgument[parameters.Length];
        var takeBacks = new Action<ExternalValue>?[parameters.Length];
        var places = new List<(object Holder, int Offset)>?[parameters.Length];
        var pointerWidth = session.Environment.Is64Bit ? 8 : 4;
        var storage = session.Storage as Memory.SessionStorage;
        var elsewhere = !ReferenceEquals(libraries, world.InProcessLibraries);
        if (DescribeAll() is { } notDescribed)
        {
            return notDescribed;
        }

        // an array pinned for one argument can be in the copy of a record another one is given: a record's array field named through a With block (.A(0))
        // does not say which record it is in. The copy given back would undo what the function wrote in the array, so both are given in copies.
        if (pinned is { Count: > 0 } && IsPinnedAndCopied(pinned, places))
        {
            foreach (var element in pinned)
            {
                element.Release();
            }

            pinned.Clear();
            pinned = null;
            if (DescribeAll() is { } notCopied)
            {
                return notCopied;
            }
        }

        // only a place in an array's or a record's data can share a block.
        if (Array.Exists(places, static place => place is not null))
        {
            ShareBlocks(arguments, takeBacks, places);
        }

        var declared = member is VBExternalFunctionMemberSymbol { ResolvedType: var type } ? type : VBVoidType.TypeInfo;
        if (SlotOf(declared) is not { } returns)
        {
            return Failed(VBRuntimeErrorId.ArgumentNotForExternalHost, Exceptions.VBDeclare_ResultNotReturned_Verbose, request.Describe(),
                declared.Name);
        }

        // in address mode, native code sees what the session holds where it was given addresses, and the session what native code wrote there.
        var images = session.Storage is Memory.SessionStorage { GivesProcessAddresses: true } addressed ? addressed : null;
        images?.SyncBeforeNative();
        NativeCallResult result;
        try
        {
            result = libraries.Call(new NativeCallParams
            {
                Library = request.Library!,
                EntryPoint = entryPoint,
                Returns = returns,
                Arguments = arguments,
                AnsiCodePage = session.Environment.AnsiCodePage,
            });
        }
        catch (ExternalHostStoppedException)
        {
            return Failed(VBRuntimeErrorId.BaddDllCallingConvention, Exceptions.VBDeclare_HostStopped_Verbose, request.Describe());
        }
        finally
        {
            images?.SyncAfterNative();
        }

        switch (result.Lookup)
        {
            case NativeLookup.NoLibrary:
                return Failed(VBRuntimeErrorId.FileNotFound, Exceptions.VBDeclare_LibraryNotFound_Verbose, request.Describe(), request.Library!);
            case NativeLookup.NoOutsideWorld:
                return Failed(VBRuntimeErrorId.FileNotFound, Exceptions.VBDeclare_NoOutsideWorld_Verbose, request.Describe(), request.Library!);
            case NativeLookup.NoEntryPoint:
                return Failed(VBRuntimeErrorId.SpecifiedDllFunctionNotFound, Exceptions.VBDeclare_EntryPointNotFound_Verbose, request.Describe(), request.Library!, entryPoint);
            case NativeLookup.Unsupported:
                return Failed(VBRuntimeErrorId.ErrorInLoadingDll, Exceptions.VBDeclare_NotCalled_Verbose, request.Describe(), request.Library!);
        }

        session.Errors.RecordDllError(result.LastDllError);

        // what the function left in an argument that names a variable is the variable's, as the type the variable is declared.
        string? notHeld = null;
        for (var index = 0; index < arguments.Length && index < result.Written.Length; index++)
        {
            if (!arguments[index].WritesBack || takeBacks[index] is not { } takeBack)
            {
                continue;
            }

            // a VARIANT the function did not write to has no bytes (NativeSlot.VariantImage). One it left as no value of the language leaves its variable
            // as it was: the call was made, so the other arguments are taken back before that is an error.
            if (arguments[index].Slot is NativeSlot.VariantImage)
            {
                if (result.Written[index].Bytes is null)
                {
                    continue;
                }

                if (NativeValues.VariantOf(result.Written[index], pointerWidth) is null)
                {
                    notHeld ??= parameters[index].Name;
                    continue;
                }
            }

            takeBack(result.Written[index]);
        }

        if (notHeld is not null)
        {
            return Failed(VBRuntimeErrorId.InvalidProcedureCallOrArgument, Exceptions.VBDeclare_VariantNotHeld_Verbose, request.Describe(), notHeld);
        }

        return RuntimeSemanticsEvaluationResult.Success(
            declared is VBVoidType ? VBVoidValue.Void : NativeValues.Typed(ExternalValues.FromWire(result.Returned, NoObject), declared));

        RuntimeSemanticsEvaluationResult Failed(VBRuntimeErrorId error, string verbose, params object[] parts)
            => RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(error, request.CallSite, string.Format(CultureInfo.CurrentCulture, verbose, parts)));

        // describes each argument, in the array or the record it is a place in when pinned is not null; when one cannot be passed, what the call is instead.
        RuntimeSemanticsEvaluationResult? DescribeAll()
        {
            for (var index = 0; index < parameters.Length; index++)
            {
                var argument = index < request.Arguments.Length ? request.Arguments[index] : VBEmptyValue.Empty.RuntimeValue;
                if (!TryDescribe(parameters[index], argument, resolver, storage, pointerWidth, pinned, out arguments[index], out takeBacks[index],
                    out places[index], out var byValueNumber, out var typed, out var givenByValue))
                {
                    return Failed(VBRuntimeErrorId.ArgumentNotForExternalHost,
                        givenByValue ? Exceptions.VBDeclare_ValueNotPassed_Verbose : Exceptions.VBDeclare_ArgumentNotPassed_Verbose,
                        request.Describe(), parameters[index].Name, typed is null ? parameters[index].ResolvedType.Name : TypeNameOf(typed));
                }

                // the program's own addresses mean nothing to a library in another process: it would read its own memory there.
                if (elsewhere && byValueNumber is { } number && SessionTrustedLibraries.Of(session).WasGiven(number))
                {
                    return Failed(VBRuntimeErrorId.ArgumentNotForExternalHost, Exceptions.VBDeclare_AddressInExternalHost_Verbose,
                        request.Describe(), request.Library!, parameters[index].Name);
                }
            }

            return null;
        }
    }

    // the type of a value as the language names it: what a Variant holds rather than Variant, and an array with its parentheses.
    private static string TypeNameOf(VBTypedValue value) => value switch
    {
        VBVariantValue { TypedValue: var held } => TypeNameOf(held),
        VBArrayValue array => $"{array.ItemType.Name}()",
        _ => value.TypeInfo.Name,
    };

    // whether an array an element of which is pinned is also in the copy another argument is given.
    private static bool IsPinnedAndCopied(List<PinnedElement> pinned, List<(object Holder, int Offset)>?[] places)
    {
        foreach (var copy in places)
        {
            foreach (var (holder, _) in copy ?? [])
            {
                foreach (var element in pinned)
                {
                    if (element.IsIn(holder))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    // whether a call of the Declare may be made in the process that runs the program, as far as what never changes in a session says: the host allows it, and
    // the execution policy trusts its library and function. Whether the session's trusted libraries run there is decided at its first trusted call
    // (TryBindInProcess).
    internal bool MayCallInProcess(VBTypeMemberSymbol member)
        => world.InProcessLibraries is not null && ExecutionTarget.Of(member) is { } target && session.Environment.ExecutionPolicy.Trusts(target);

    /// <summary>
    /// The function a call of a <c>Declare</c> makes, found in the process that runs the program for compiled code to call it there with its arguments as
    /// words (<see cref="NativeFunction"/>): only where an interpreted call would be made there too (<see cref="LibrariesOf"/>, which decides it as the
    /// interpreter's first trusted call does, and says a trusted library kept out once a session).
    /// </summary>
    /// <param name="request">The call, without its arguments.</param>
    /// <param name="returns">What the function returns, as <see cref="SlotOf"/> says of its declared type.</param>
    /// <param name="takes">What each argument is passed as, as <see cref="TryDescribe"/> describes it, an address as a pointer.</param>
    /// <returns>The function; <see langword="null"/> when the call is made in the external host, or the host has no such function: the interpreter makes it,
    /// and raises what it raises.</returns>
    internal NativeFunction? TryBindInProcess(ExternalCallRequest request, NativeSlot returns, NativeSlot[] takes)
    {
        if (world.InProcessLibraries is not { } inProcess || !ReferenceEquals(LibrariesOf(request), inProcess))
        {
            return null;
        }

        return inProcess.TryBind(request.Library!, ExecutionTarget.EntryPointOf(request.Member) ?? request.Member.Name, returns, takes);
    }

    // the process a call is made in: the one that runs the program for a library the execution policy trusts, a function of it the policy has not withdrawn,
    // where the host allows it and the session has no reason to keep it out (SessionTrustedLibraries.WhyExternal: the profile's bitness, an address of its
    // own, what it declares that the settings do not trust or the policy refuses); the external host for any other call. A trusted library kept out is said
    // once a session, and what the settings do not trust once.
    private INativeLibraryHost LibrariesOf(ExternalCallRequest request)
    {
        if (world.InProcessLibraries is not { } inProcess || ExecutionTarget.Of(request.Member) is not { } target
            || !session.Environment.ExecutionPolicy.Trusts(target))
        {
            return world.Libraries;
        }

        var trusted = SessionTrustedLibraries.Of(session);
        var notice = trusted.Decide(session, bodies) switch
        {
            null => null,
            (TrustedDeclareHostReason.OtherBitness, _) => string.Format(CultureInfo.CurrentCulture, Exceptions.VBDeclare_TrustedInExternalHost_Notice,
                target.Library, session.Environment.Is64Bit ? 64 : 32, Environment.Is64BitProcess ? 64 : 32),
            (TrustedDeclareHostReason.GivesAnAddress, var site) => string.Format(CultureInfo.CurrentCulture,
                Exceptions.VBDeclare_TrustedGivesAddresses_Notice, target.Library, site),
            (TrustedDeclareHostReason.UntrustedLibraryDeclared, var untrusted) => string.Format(CultureInfo.CurrentCulture,
                Exceptions.VBDeclare_TrustedChainNotTrusted_Notice, untrusted),
            (var other, _) => throw new System.Diagnostics.UnreachableException($"no notice for {other}"),
        };
        if (notice is null)
        {
            return inProcess;
        }

        if (trusted.IsFirstNotice(notice))
        {
            if (world.Notices is { } notices)
            {
                notices.WriteLine(notice);
            }
            else
            {
                session.Output.Write(notice);
                session.Output.WriteLine();
            }
        }

        return world.Libraries;
    }

    // places in one variable's data are places in one block, as MS-VBA passes each where it is: two elements of one array, two fields of one record, a
    // record and a field of it, a field of a record inside it, an element and a field of another element. The function copies between them in the copy of
    // the outermost variable any of them is in, given to the first of them, and what it left there is taken back once, through that one.
    private static void ShareBlocks(NativeArgument[] arguments, Action<ExternalValue>?[] takeBacks, List<(object Holder, int Offset)>?[] places)
    {
        // for each place, the first argument whose copy is of the outermost variable it is in, and where it is in that copy.
        var roots = new (int Root, int At)?[arguments.Length];
        for (var index = 0; index < arguments.Length; index++)
        {
            if (places[index] is not [var (holder, _), ..])
            {
                continue;
            }

            for (var other = 0; other < arguments.Length; other++)
            {
                if (At(other, holder) is { } at && (roots[index] is not { } best || Outside(other, best.Root)))
                {
                    roots[index] = (other, at);
                }
            }
        }

        for (var root = 0; root < arguments.Length; root++)
        {
            if (Sharing(roots, root) is not { } sharing)
            {
                continue;
            }

            var (copy, takeBack) = (arguments[root], takeBacks[root]);
            foreach (var index in sharing)
            {
                var offset = roots[index]!.Value.At + arguments[index].Offset;
                (arguments[index], takeBacks[index]) = index == sharing[0]
                    ? (copy with { Offset = offset }, takeBack)
                    : (arguments[index] with { Record = null, RecordOf = sharing[0], Offset = offset, WritesBack = false }, null);
            }
        }

        // how many bytes into an argument's copy a record or an array is, if it is in it.
        int? At(int index, object holder)
        {
            for (var place = 0; place < (places[index]?.Count ?? 0); place++)
            {
                if (ReferenceEquals(places[index]![place].Holder, holder))
                {
                    return places[index]![place].Offset;
                }
            }

            return null;
        }

        // whether one argument's variable holds the other's, and is not the same.
        bool Outside(int outer, int inner) => At(outer, places[inner]![0].Holder) is not null && At(inner, places[outer]![0].Holder) is null;
    }

    // the arguments whose places are in the copy of one root, in order; none when fewer than two are, which share nothing.
    private static int[]? Sharing((int Root, int At)?[] roots, int root)
    {
        var count = 0;
        foreach (var placed in roots)
        {
            count += placed?.Root == root ? 1 : 0;
        }

        if (count < 2)
        {
            return null;
        }

        var sharing = new int[count];
        for (var (index, next) = (0, 0); index < roots.Length; index++)
        {
            if (roots[index]?.Root == root)
            {
                sharing[next++] = index;
            }
        }

        return sharing;
    }

    // how an argument is handed to the function, and what takes back into the variable it names, if it names one, what the function left in it; and, for a
    // place in an array's or a record's data, the records and arrays its copy holds; and, for a number as wide as a pointer passed by value, which an
    // address may be, the number (a LongPtr; a LongLong where pointers are 64-bit, a Long where they are 32-bit); and the value the parameter is given, and
    // whether an As Any parameter is given it by value, which is what an argument that is not described is refused as. A place given where it is in its array
    // or record is added to pinned, which is null for a call made in another process.
    private static bool TryDescribe(VBParameterSymbol parameter, IRuntimeValue argument, IRuntimeSymbolResolver resolver, Memory.SessionStorage? storage,
        int pointerWidth, List<PinnedElement>? pinned, out NativeArgument described, out Action<ExternalValue>? takeBack,
        out List<(object Holder, int Offset)>? places, out long? byValueNumber, out VBTypedValue? typed, out bool givenByValue)
    {
        described = new NativeArgument();
        takeBack = null;
        places = null;
        byValueNumber = null;
        givenByValue = false;

        // a ByRef parameter is given the address of what its argument names: a variable, or the temporary a value written without ByVal is passed in
        // (RuntimeExpressionEvaluator.PassToDeclare). A value that names nothing was written ByVal, and is passed by value, as a ByVal parameter of its type
        // takes it.
        var byReference = RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind) && argument is VBRuntimeReference;

        // the variable an argument names, when it names one: what the function writes to is written to it.
        IBindingHandle? variable = null;
        VBType? referenced = null;
        VBArrayElementLocation? element = null;
        RecordFieldBinding? field = null;
        object? block = null;
        VBUserDefinedTypeValue? inRecord = null;
        var within = 0;
        while (argument is VBRuntimeReference reference && resolver.TryRead(reference, parameter.ResolvedType, out var cell))
        {
            if (cell is PlaceInVariableBinding inVariable)
            {
                block ??= inVariable.Block;
                cell = inVariable.Place;
            }

            variable = cell;
            referenced ??= reference.DeclaredType;
            element ??= reference.Element;
            field ??= cell as RecordFieldBinding;

            // a ByRef parameter of the program's own that was given an element or a field is bound at its address, which is all that says so.
            if (byReference && element is null && inRecord is null && storage is not null
                && storage.TryFindPlace(reference.Value, out var holder, out var flatIndex, out within))
            {
                inRecord = holder as VBUserDefinedTypeValue;
                element = holder is VBArrayValue elements ? new VBArrayElementLocation(elements, NativeRecords.SubscriptsOf(elements, flatIndex)) : null;
            }

            argument = cell.Value;
        }

        // a record a ByRef parameter names is a variable to the call, and can be an element of an array, or inside one: a field of it is in that array.
        if ((block as VBUserDefinedTypeValue ?? (block is null && element is null ? field?.Record : null)) is { } named
            && storage?.ArrayHeldIn(named.Block) is { } around)
        {
            block = around;
        }

        var declared = parameter.ResolvedType;

        // As Any: the argument is passed the way a parameter of its own type would take it - the declared type of the variable it names, or what a value is.
        // A Variant given a variable of another type is a Variant that holds the variable's value, of its type (MS-VBAL §5.3.1.11).
        var given = byReference && declared is VBUnknownType ? argument as VBRuntimeVariantValue : null;
        typed = declared switch
        {
            VBUnknownType when given is not null => given.WrappedValue,
            VBUnknownType => (referenced is null ? null : DeclaredValues.Of(referenced, argument)) ?? NativeValues.TypedOf(argument),
            VBVariantType when referenced is not null => new VBVariantValue(DeclaredValues.Of(referenced, argument)),
            _ => DeclaredValues.Of(declared, argument),
        };
        if (typed is VBVariantValue { TypedValue: var held } && declared is VBUnknownType)
        {
            typed = held;
        }

        if (typed is null)
        {
            return false;
        }

        givenByValue = !byReference && declared is VBUnknownType;

        // an element of an array is passed where it is in the array's data: the function is given its address, and what it writes there and after it is the
        // array's elements afterwards (MS-VBA, recorded in Excel: RtlMoveMemory buf(0), src(0), 4 fills all four). A Variant parameter takes the element as a
        // VARIANT of its own, and an array of strings, Variant values or objects passes its element as a variable of its own.
        // In the process that runs the program the address is in the array itself, and so is that of a field of an element: every place of one array one call is
        // given is in the array, or every one is in one copy (ShareBlocks). The same goes for a record a variable holds, and the places in it.
        if (pinned is not null && byReference && declared is not VBVariantType
            && InPlace(element, inRecord, within, field, block, pointerWidth) is { } inPlace)
        {
            pinned.Add(inPlace);
            described = new NativeArgument { Slot = NativeSlot.Pointer, Value = ExternalValues.ToWire(inPlace.Address, NoHandle) };
            return true;
        }

        if (element is { } location && byReference && declared is not VBVariantType && IsAtInCopy(within, location.Array.ItemType)
            && NativeRecords.TryDescribeElements(location, pointerWidth, (subscripts, value) => WriteElement(resolver, location.Array, subscripts, value),
                out var data, out var offset, out var takeData, out var elementPlaces))
        {
            offset += within;
            InVariable(block, location.Array, resolver, pointerWidth, ref data, ref offset, ref takeData, ref elementPlaces);
            described = new NativeArgument { Slot = NativeSlot.Record, ByReference = true, Record = data, Offset = offset, WritesBack = true };
            takeBack = takeData;
            places = elementPlaces;
            return true;
        }

        // a place in a record a variable holds, or the whole of it, is passed where it is in the record, whatever number of ByRef parameters it was given to
        // before.
        if (inRecord is not null && byReference && declared is not VBVariantType && IsAtInCopy(within, inRecord.TypeInfo)
            && NativeRecords.TryDescribe(inRecord, pointerWidth, out var whole, out var takeWhole, out var wholePlaces))
        {
            described = new NativeArgument { Slot = NativeSlot.Record, ByReference = true, Record = whole, Offset = within, WritesBack = true };
            takeBack = takeWhole;
            places = wholePlaces;
            return true;
        }

        // a field of a record given to As Any is passed where it is in the record: the function is given its address in a copy of the record, and what it
        // writes there and after it is the record's fields afterwards (MS-VBA, observed in Excel: RtlMoveMemory r.A, src, 8 writes r.A and r.X).
        if (field is { } place && byReference && declared is VBUnknownType
            && NativeRecords.TryDescribeField(place.Record, place.Index, pointerWidth, out var fields, out var fieldOffset, out var takeFields,
                out var fieldPlaces))
        {
            InVariable(block, place.Record, resolver, pointerWidth, ref fields, ref fieldOffset, ref takeFields, ref fieldPlaces);
            described = new NativeArgument { Slot = NativeSlot.Record, ByReference = true, Record = fields, Offset = fieldOffset, WritesBack = true };
            takeBack = takeFields;
            places = fieldPlaces;
            return true;
        }

        // a Variant given to As Any is the address of its VARIANT, as VarPtr gives it (MS-VBA, observed in Excel), whatever holds it: a variable, an element
        // of an array, the result variable of a function. One that refers to a variable of another type is a copy, which is not written back to it.
        if (given is not null)
        {
            if (NativeValues.VariantImageOf(typed, pointerWidth) is not { } image)
            {
                return false;
            }

            described = new NativeArgument
            {
                Slot = NativeSlot.VariantImage, ByReference = true, Value = image,
                WritesBack = variable is not null and not VariantReferenceBindingHandle { DeclaredType: not VBVariantType },
            };
            takeBack = variable is null
                ? null
                : written => variable.SetValue(resolver, new VBVariantValue(NativeValues.VariantOf(written, pointerWidth)!).RuntimeValue);
            return true;
        }

        // a user-defined type is passed by its address, the address of a copy of it the function may write to; what it wrote is the variable's fields
        // afterwards. MS-VBA passes one no other way.
        if (typed is VBUserDefinedTypeValue record)
        {
            if (!byReference || !NativeRecords.TryDescribe(record, pointerWidth, out var layout, out var takeRecordBack, out var recordPlaces))
            {
                return false;
            }

            described = new NativeArgument { Slot = NativeSlot.Record, ByReference = true, Record = layout, WritesBack = true };
            takeBack = takeRecordBack;
            places = recordPlaces;
            return true;
        }

        // what the function left in a variable's argument is the variable's, as the type the variable is declared.
        Action<ExternalValue>? Into(VBType variableType)
            => variable is null ? null : written => variable.SetValue(resolver, NativeValues.Typed(ExternalValues.FromWire(written, NoObject), variableType).RuntimeValue);

        if (declared is VBVariantType)
        {
            object? automation;
            try
            {
                automation = AutomationMarshaller.ToAutomation(typed, _ => null);
            }
            catch (AutomationException)
            {
                return false;
            }

            described = new NativeArgument
            {
                Slot = NativeSlot.Variant, ByReference = byReference, Value = ExternalValues.ToWire(automation, NoHandle), WritesBack = byReference && variable is not null,
            };
            takeBack = Into(referenced ?? VBVariantType.TypeInfo);
            return true;
        }

        // vbNullString is "a string whose value is zero" to the function: a null pointer, which a zero-length string is not.
        if (typed is VBStringValue { IsNullString: true } && !byReference)
        {
            described = new NativeArgument { Slot = NativeSlot.Pointer, Value = ExternalValues.ToWire(0L, NoHandle) };
            return true;
        }

        if (typed is VBStringValue text)
        {
            described = new NativeArgument
            {
                Slot = byReference ? NativeSlot.AnsiBstr : NativeSlot.AnsiBuffer, ByReference = byReference, Value = ExternalValues.ToWire(text.Value, NoHandle),
                WritesBack = variable is not null,
            };
            takeBack = Into(VBStringType.TypeInfo);
            return true;
        }

        if ((givenByValue ? NativeValues.ByValueAsAny(typed, pointerWidth) : NativeValues.Scalar(typed)) is not var (slot, value))
        {
            return false;
        }

        if (!byReference && (typed is VBLongPtrValue || (pointerWidth == 8 ? typed is VBLongLongValue : typed is VBLongValue)))
        {
            byValueNumber = Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        described = new NativeArgument
        {
            Slot = slot, ByReference = byReference, Value = ExternalValues.ToWire(value, NoHandle), WritesBack = byReference && variable is not null,
        };
        takeBack = Into(typed.TypeInfo);
        return true;
    }

    // whether a place so many bytes into a record of the type, as MS-VBA lays it out in memory, is as many into the copy of it a function is given. The two
    // differ only by a fixed-length String, whose characters are 2 bytes each in memory and 1 in the copy: what comes after it is elsewhere.
    private static bool IsAtInCopy(int within, VBType type)
    {
        return within == 0 || !HoldsFixedString(type);

        static bool HoldsFixedString(VBType? type) => type switch
        {
            VBFixedStringType => true,
            VBFixedSizeArrayType array => HoldsFixedString(array.ItemType),
            VBUserDefinedType record => record.Fields().Any(field => HoldsFixedString(field.ResolvedType)),
            _ => false,
        };
    }

    // an element of an array, or a place in an element that is a record, pinned where it is in the bytes the array holds its elements as; or a place in a
    // record a variable holds (inRecord, or the field's), in the record's. within: how far into the element or the record the place is. None when those are
    // not the elements or the record as MS-VBA lays them out (Strings, Variants, objects, Decimals, records that hold one or an array), nor when the array
    // is a field of a record a variable holds: MS-VBA has it inside the record, where the function can reach the record's other fields.
    private static PinnedElement? InPlace(VBArrayElementLocation? element, VBUserDefinedTypeValue? inRecord, int within, RecordFieldBinding? field,
        object? block, int pointerWidth)
    {
        if (element is { } location && block is null)
        {
            var array = location.Array;
            var index = array.IndexOf(location.Subscripts);
            if (array.ElementEncoding is not RecordFieldEncoding.None)
            {
                return RecordShape.WidthOf(array.ElementEncoding) == VBUserDefinedTypeLayout.WidthOf(array.ItemType, pointerWidth)
                    && array.CellAt(index) is BlockBytesCell cell
                        ? new PinnedElement(cell.Block, cell.Offset, cell.Encoding)
                        : null;
            }

            return FirstRecordInPlace(array, pointerWidth) is { } start && array.TryGetRecordAt(index, out var record)
                && ReferenceEquals(record.Block, start.Block)
                ? new PinnedElement(record.Block, record.ByteOffset + within, RecordFieldEncoding.None, start.Shape)
                : null;
        }

        if (inRecord is not null)
        {
            return InRecord(inRecord, within, pointerWidth);
        }

        if (field is not { Record: var holder })
        {
            return null;
        }

        var offset = holder.Shape.Fields[field.Index].Offset;
        if (block is not VBArrayValue records)
        {
            return InRecord(holder, offset, pointerWidth);
        }

        return FirstRecordInPlace(records, pointerWidth) is { } first && ReferenceEquals(holder.Block, first.Block)
            ? new PinnedElement(holder.Block, holder.ByteOffset + offset, RecordFieldEncoding.None, first.Shape)
            : null;
    }

    // a place so many bytes into a record that a variable holds, or that is inside one: pinned when the bytes of the whole variable are the record as MS-VBA
    // lays it out, so that every place in one variable is pinned or none is.
    private static PinnedElement? InRecord(VBUserDefinedTypeValue record, int offset, int pointerWidth)
        => record.Block.Shape is { } whole && whole.IsLaidOutAs(VBUserDefinedTypeLayout.Of(whole.Type, pointerWidth))
            ? new PinnedElement(record.Block, record.ByteOffset + offset, RecordFieldEncoding.None, whole)
            : null;

    // the first element of an array of records whose block is its elements as MS-VBA lays them out, end to end; none of any other array.
    private static VBUserDefinedTypeValue? FirstRecordInPlace(VBArrayValue array, int pointerWidth)
        => array.TryGetRecordAt(0, out var first) && first.ByteOffset == 0 && first.Block.Bytes.Length == array.Length * first.Shape.ByteSize
            && first.Shape.IsLaidOutAs(VBUserDefinedTypeLayout.Of(first, pointerWidth))
                ? first
                : null;

    // a place in a block (a record or an array a variable holds, or a resizable array's elements) is passed in the copy of the block, where the place is in it
    // (PlaceInVariableBinding): what the function writes past the place is the block's. A block that cannot be described (one that holds an object, or a
    // resizable array) leaves the place in the copy of its own record or array.
    private static void InVariable(object? block, object holder, IRuntimeSymbolResolver resolver, int pointerWidth, ref NativeRecord copy, ref int offset,
        ref Action<ExternalValue> takeBack, ref List<(object Holder, int Offset)> places)
    {
        NativeRecord whole;
        Action<ExternalValue> takeWhole;
        List<(object Holder, int Offset)> held;
        switch (block)
        {
            case VBUserDefinedTypeValue record when NativeRecords.TryDescribe(record, pointerWidth, out whole, out takeWhole, out held):
                break;
            case VBArrayValue array
                when NativeRecords.TryDescribeElements(new VBArrayElementLocation(array, [.. array.Dimensions.Select(bounds => bounds.LowerBound)]),
                    pointerWidth, (subscripts, value) => WriteElement(resolver, array, subscripts, value), out whole, out _, out takeWhole, out held):
                break;
            default:
                return;
        }

        var at = held.FindIndex(place => ReferenceEquals(place.Holder, holder));
        if (at >= 0)
        {
            (copy, offset, takeBack, places) = (whole, held[at].Offset + offset, takeWhole, held);
        }
    }

    // what the function left in an element is the element's: assigned to its cell, as an assignment to the element is.
    private static void WriteElement(IRuntimeSymbolResolver resolver, VBArrayValue array, int[] subscripts, VBTypedValue value)
    {
        if (array.GetElementHandle(subscripts) is { } cell && cell.BindingCapabilities.HasFlag(BindingCapabilities.SetValue))
        {
            cell.SetValue(resolver, value.RuntimeValue);
            return;
        }

        array.TrySetElement(new ValueBindingHandle(value.RuntimeValue), subscripts);
    }

    // what a function declared to return a type returns, natively: compiled code passes a number as what a function of its type returns
    // (ProcedureAnalysis.Declares.cs).
    internal static NativeSlot? SlotOf(VBType declared) => declared switch
    {
        VBVoidType => NativeSlot.Void,
        VBByteType => NativeSlot.Byte,
        VBIntegerType or VBBooleanType => NativeSlot.Int16,
        VBLongType or VBEnumType => NativeSlot.Int32,
        VBLongLongType or VBCurrencyType => NativeSlot.Int64,
        VBLongPtrType_x64 or VBLongPtrType_x86 => NativeSlot.Pointer,
        VBSingleType => NativeSlot.Single,
        VBDoubleType or VBDateType => NativeSlot.Double,
        VBStringType => NativeSlot.AnsiBstr,
        VBVariantType => NativeSlot.Variant,
        _ => null,
    };

    // what a number passed by value to an As Any parameter is passed as, of what a parameter of its own type takes it as: a Single, a Double or a Date as an
    // integer of the same bits, which goes in an integer register or on the stack, never in a floating-point register (MS-VBA, observed in Excel, 64-bit). A
    // Single is as wide as the stack's slot, its upper bits 0. Where pointers are 32 bits every argument is on the stack, as wide as the number.
    internal static NativeSlot AsAnyByValue(NativeSlot slot, int pointerWidth) => slot switch
    {
        NativeSlot.Single => pointerWidth == 8 ? NativeSlot.Int64 : NativeSlot.Int32,
        NativeSlot.Double => NativeSlot.Int64,
        _ => slot,
    };

    // what a native call passes is values, never objects: there is no handle for one, either way.
    private static long NoHandle(object value) => throw new AutomationException(unchecked((int)0x80020005), Exceptions.VBDeclare_ObjectNotPassed_Verbose);

    private static object NoObject(long handle) => throw new AutomationException(unchecked((int)0x80020005), Exceptions.VBDeclare_ObjectNotPassed_Verbose);
}
