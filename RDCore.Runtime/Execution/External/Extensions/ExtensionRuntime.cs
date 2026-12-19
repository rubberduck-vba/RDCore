using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Execution.Hosting.Json;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.Runtime.Semantics.Operators;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;

namespace RDCore.Runtime.Execution.External.Extensions;

// what the provider of one extension library reaches of RD-VBA in one session: the operators and the Let-coercion of the pipeline that runs, so that a
// library compares and coerces exactly as the code that calls it does, and the objects of the session that the library's own objects are. A pipeline is
// composed for each run of the session, and gives them as it is.
internal sealed class ExtensionRuntime(IRuntimeSession session, string library) : IExtensionRuntime, IExtensionComparison, IExtensionJson, IExternalObjectOwner
{
    // the operands a library gives are values and not code: each is a literal of the library's, at no place in the program.
    private static readonly SourceLocation Origin = new(new Uri("rdcore-extension:///" + nameof(ExtensionRuntime)), SourceRange.Empty);

    // each object of the library that is an object of the session, by its handle (the same object by reference), with what it holds.
    private readonly Dictionary<object, Wrapped> _wrapped = new(ReferenceEqualityComparer.Instance);

    private IOperatorRuntimeSemanticsProvider _operators = default!;
    private ILetCoercionRuntimeSemanticsProvider _letCoercion = default!;

    public void Use(IOperatorRuntimeSemanticsProvider operators, ILetCoercionRuntimeSemanticsProvider letCoercion)
        => (_operators, _letCoercion) = (operators, letCoercion);

    public IExtensionComparison Compare => this;

    // MS-VBAL §5.6.9.5: the operator reads the Option Compare of the frame that runs, the procedure that made the library's call.
    public RuntimeSemanticsEvaluationResult Equal(VBTypedValue left, VBTypedValue right)
        => _operators.EvaluateBinaryOperator(session, Tokens.CompareEqualOp, ValueLetCoercion.Literal(left, Origin), left, right);

    // MS-VBAL §5.6.9.7.
    public RuntimeSemanticsEvaluationResult Is(VBTypedValue left, VBTypedValue right)
        => _operators.EvaluateBinaryOperator(session, Tokens.CompareIsOp, ValueLetCoercion.Literal(left, Origin), left, right);

    public RuntimeSemanticsEvaluationResult LetCoerce(VBTypedValue value, VBType type) => ValueLetCoercion.Coerce(_letCoercion, session, value, type, Origin);

    public VBObjectValue Wrap(object handle, string className, Action<object>? released = null)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (_wrapped.TryGetValue(handle, out var wrapped))
        {
            return new VBObjectValue(wrapped.Identity);
        }

        // the library's class of that name, as the composition has it: qualified by the library, never a class of the workspace or of another library.
        var resolved = VBProjectSymbol.ResolveQualifiedType(session.Symbols.Resolver, library, className, StaticSymbol.GlobalUri);
        if (resolved.Symbol is not VBClassModuleSymbol classModule)
        {
            throw new ArgumentException($"'{className}' is not a class of the library '{library}'.", nameof(className));
        }

        var identity = session.Objects.CreateObject();
        session.Symbols.CreateInstance(identity, classModule);
        session.ExternalObjects.Bind(identity, this, handle);
        _wrapped[handle] = new Wrapped(identity, released);
        return new VBObjectValue(identity);
    }

    public bool TryUnwrap<T>(IRuntimeValue value, [NotNullWhen(true)] out T? handle) where T : class
    {
        handle = value is IRuntimeValue<VBRuntimeObjectId> { StoredValue: var identity }
            && session.ExternalObjects.TryGet(identity, out var owner, out var bound) && ReferenceEquals(owner, this)
                ? bound as T
                : null;
        return handle is not null;
    }

    public VBTypedValue Hold(object handle, VBTypedValue value)
    {
        if (!_wrapped.TryGetValue(handle, out var wrapped))
        {
            throw new InvalidOperationException($"No object of the session is made for this handle of the library '{library}'.");
        }

        var kept = value;
        while (kept is VBVariantValue variant)
        {
            kept = variant.TypedValue;
        }

        if (kept is VBMissingValue)
        {
            return VBEmptyValue.Empty;
        }

        // a reference of its own, whose holder names the holding object: the held object's holders list it as the library's object, and it is dropped alone.
        if (kept is VBObjectValue held && !held.IsNothing())
        {
            var holder = new ValueBindingHandle(new VBRuntimeValue<VBRuntimeObjectId>(wrapped.Identity));
            session.Objects.AddRef(held.Value, holder);
            wrapped.Held.Add((held.Value, holder));
        }

        return kept;
    }

    public RuntimeSemanticsEvaluationResult Error(int number, SourceLocation location, string verbose)
        => RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For((VBRuntimeErrorId)number, location, verbose));

    // an error of the library's own, as Err.Raise raises one: with no description given, it has RD-VBA's for the number (Application-defined or object-defined
    // error for one it does not describe), and with no source, the project's name (SessionErrorState.Raise).
    public RuntimeSemanticsEvaluationResult Error(int number, string? description, string? source, SourceLocation location, string verbose)
        => RuntimeSemanticsEvaluationResult.Error(VBApplicationErrorInfo.Raised(number, location, verbose, description) with { Source = source });

    public IExtensionJson Json => this;

    // RDJson's own conversions (JsonValues), as JsonValue.Serialize and JsonValue.Deserialize make them.
    public IVBRaisableError? ToJson(VBTypedValue value, bool typedLeaves, SourceLocation site, out JsonNode? json)
        => new JsonValues(session, session.Symbols.Resolver, site: site, typed: typedLeaves).ToJson(value, out json);

    public RuntimeSemanticsEvaluationResult FromJson(JsonNode? json, VBType declared, SourceLocation site)
        => Converted(new JsonValues(session, session.Symbols.Resolver, site: site).FromJson(json, declared, out var value), value);

    public RuntimeSemanticsEvaluationResult FromJson(JsonNode? json, VBObjectValue into, VBTypedValue? options, SourceLocation site)
        => Converted(new JsonValues(session, session.Symbols.Resolver, JsonCallProvider.RulesOf(session, options), site).FromJson(json, into, out var value),
            value);

    private static RuntimeSemanticsEvaluationResult Converted(IVBRaisableError? error, VBTypedValue? value)
        => error is null ? RuntimeSemanticsEvaluationResult.Success(value!) : RuntimeSemanticsEvaluationResult.Error(error);

    // the session let the object of a handle go: what it held is let go of, and then the library is told. The session tells an owner with the turn given up
    // (SessionExternalObjects), and the last reference to an object of the program runs its Class_Terminate, which is RD-VBA code: it runs with the turn, as
    // the handlers of an event raised during the call that gave it up do, so that no handler of another thread's event runs beside it.
    public void Release(object handle)
    {
        if (!_wrapped.Remove(handle, out var wrapped))
        {
            return;
        }

        if (wrapped.Held.Count > 0)
        {
            void LetGo()
            {
                foreach (var (held, holder) in wrapped.Held)
                {
                    session.ReleaseReference(held, holder);
                }
            }

            if (session.Turn.ServeOfTheCallingThread is { } serve)
            {
                session.Turn.RunEvent(LetGo, serve);
            }
            else
            {
                session.Turn.RunEvent(LetGo);
            }
        }

        wrapped.Released?.Invoke(handle);
    }

    private sealed record class Wrapped(VBRuntimeObjectId Identity, Action<object>? Released)
    {
        public List<(VBRuntimeObjectId Held, IBindingHandle Holder)> Held { get; } = [];
    }

    public void Report(string kind, string? message, SourceLocation callSite)
    {
        if (SessionRunReports.Of(session) is not { } reports)
        {
            return;
        }

        // a location is in a document, and the module written there is the module of the procedure that makes the call: the activation the library runs on,
        // which compiled code may be running with no frame made of it (RuntimeCallStack.CurrentProcedure).
        var running = session.CallStack is RuntimeCallStack stack ? stack.CurrentProcedure : (session.CallStack.Current as CallStackFrame)?.Procedure;
        var module = running is WorkspaceSymbol { DocumentUri: { } document } procedure
            && callSite.Uri is { } uri && document == uri
                ? SymbolUri.ModuleNameOf(procedure.Uri)
                : string.Empty;
        reports.Add(new RunReport
        {
            Library = library,
            Kind = kind,
            Message = message,
            ModuleName = module,
            Line = callSite.Range.Start.Line,
            Character = callSite.Range.Start.Character,
        });
    }
}
