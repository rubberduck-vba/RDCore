using RDCore.External;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Cli;

// what a call of Shelf.Wait that its cancellation ended does then, as a library may.
public enum WaitEnd
{
    // it returns, as if the server had answered.
    Returns,

    // it raises a run-time error of its own.
    RaisesAnError,

    // it throws what its wait threw (an OperationCanceledException).
    Throws,
}

/// <summary>
/// A library of the tests whose objects are its own (<see cref="IExtensionRuntime.Wrap"/>): a <c>Box</c> holds what it is packed with and has a label,
/// the <c>Shelf</c> module packs, opens and labels boxes, and the library is told of each box the session lets go.
/// </summary>
internal sealed class ShelfLibrary : IExtensionLibraryFactory
{
    public const string Name = "Shelf";

    // the text a member runs as a command, which is meant to be a constant (Shelf.Run, Box.Run).
    private static readonly ParameterDescription Sql = new() { Name = "Sql", Type = "String", IsByVal = true, IsConstant = true };

    private static readonly LibraryDescription Description = new()
    {
        Name = Name,
        Classes =
        [
            new ClassDescription
            {
                Name = "Box",
                Members =
                [
                    new MemberDescription { Name = "Label", Kind = MemberKind.PropertyGet, Type = "String" },
                    new MemberDescription { Name = "Content", Kind = MemberKind.PropertyGet, Type = "Variant" },
                    // declared, and not answered by the provider: a read of it is error 438.
                    new MemberDescription { Name = "Weight", Kind = MemberKind.PropertyGet, Type = "Long" },
                    new MemberDescription { Name = "Shake", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Run", Kind = MemberKind.Method, Parameters = [Sql] },
                    new MemberDescription { Name = "Stack", Kind = MemberKind.Method, Parameters = [new() { Name = "Below", Type = "Box", IsByVal = true }] },
                    // writes 9 into the variable it is given.
                    new MemberDescription { Name = "Count", Kind = MemberKind.Method, Parameters = [new() { Name = "Into", Type = "Long" }] },
                    new MemberDescription { Name = "Owner", Kind = MemberKind.PropertyLet, Parameters = [new() { Name = "Value", Type = "Object", IsByVal = true }] },
                ],
            },
        ],
        Modules =
        [
            new ModuleDescription
            {
                Name = "Shelf",
                Members =
                [
                    new MemberDescription
                    {
                        Name = "Labelled", Kind = MemberKind.Method, Type = "Box", Parameters = [new() { Name = "Label", Type = "String", IsByVal = true }],
                    },
                    new MemberDescription { Name = "Pack", Kind = MemberKind.Method, Type = "Box", Parameters = [new() { Name = "Item", IsByVal = true }] },
                    new MemberDescription { Name = "Open", Kind = MemberKind.Method, Type = "Variant", Parameters = [new() { Name = "Item", IsByVal = true }] },
                    new MemberDescription
                    {
                        Name = "Takes", Kind = MemberKind.Method, Type = "Boolean", Parameters = [new() { Name = "Item", Type = "Object", IsByVal = true }],
                    },
                    new MemberDescription { Name = "Same", Kind = MemberKind.Method, Type = "Box" },
                    new MemberDescription { Name = "Twin", Kind = MemberKind.Method, Type = "Box" },
                    new MemberDescription { Name = "Crate", Kind = MemberKind.Method, Type = "Object" },
                    new MemberDescription { Name = "Witness", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Run", Kind = MemberKind.Method, Parameters = [Sql] },
                    new MemberDescription { Name = "Break", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Spin", Kind = MemberKind.Method, Type = "Boolean" },
                    new MemberDescription { Name = "Wait", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Waited", Kind = MemberKind.Method, Type = "Boolean" },
                    new MemberDescription
                    {
                        Name = "AsText", Kind = MemberKind.Method, Type = "String", Parameters = [new() { Name = "Json", Type = "String", IsByVal = true }],
                    },
                    new MemberDescription
                    {
                        Name = "Fail", Kind = MemberKind.Method,
                        Parameters =
                        [
                            new() { Name = "Number", Type = "Long", IsByVal = true },
                            new() { Name = "Description", IsByVal = true, IsOptional = true },
                            new() { Name = "Source", IsByVal = true, IsOptional = true },
                        ],
                    },
                    new MemberDescription { Name = "Json", Kind = MemberKind.Method, Type = "String", Parameters = [new() { Name = "Value", IsByVal = true }] },
                    new MemberDescription
                    {
                        Name = "Typed", Kind = MemberKind.Method, Type = "Variant", Parameters = [new() { Name = "Value", IsByVal = true }],
                    },
                    new MemberDescription
                    {
                        Name = "Fill", Kind = MemberKind.Method, Type = "Object",
                        Parameters = [new() { Name = "Into", Type = "Object", IsByVal = true }, new() { Name = "Json", Type = "String", IsByVal = true }],
                    },
                ],
            },
        ],
    };

    // the one box Shelf.Same gives every time.
    private readonly Box _same = new("same", VBEmptyValue.Empty);

    // the boxes the session let go of, as the library is told of them.
    public List<object> Released { get; } = [];

    // the member each call of Box.Stack and of Box.Owner made, in order.
    public List<string> Taken { get; } = [];

    // for each call of Shelf.Witness, whether the thread that made it ran an event of the program: code that runs with the turn while the program gave it up.
    public List<bool> Witnessed { get; } = [];

    // the cancellation each call of Shelf.Spin was given (ExternalCallRequest.Cancellation).
    public List<CancellationToken> Given { get; } = [];

    // a call of Shelf.Spin was made: where a test stops the run.
    public TaskCompletionSource Spun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // the program was resumed: Shelf.Spin answers False from then on, whatever it is given.
    public bool Resumed { get; set; }

    // whether a call of Shelf.Wait waits, as a query on a server that does not answer does; until it is set, it returns at once.
    public bool Holds { get; set; }

    // a call of Shelf.Wait waits: where a test pauses or ends the run.
    public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // what the call of Shelf.Wait that waited was given to wait on (ExternalCallRequest.Cancellation).
    public CancellationToken WaitedOn { get; private set; }

    // how the call of Shelf.Wait that waited ended: true when its cancellation ended it, false when the test let it go (Let).
    public bool? WaitCancelled { get; private set; }

    // what a call of Shelf.Wait that its cancellation ended does then, as a library may: return, raise an error, or throw what its wait threw.
    public WaitEnd OnCancelled { get; set; }

    // the test's own end of the wait of Shelf.Wait: the server answers. Set when the test is over, so that a call nothing cancels does not keep the run.
    public ManualResetEventSlim Let { get; } = new();

    public ModuleWorkspace.WorkspaceLibraries Libraries => new(
        [Name], new InMemoryLibrarySource(Description),
        Outside: MachineExternal.World with
        {
            ExtensionLibraries =
            [
                new LoadedExtensionLibrary("Shelves", new ExtensionLibrary(Name, "A library of the tests.", "RDCore.Tests.dll", nameof(ShelfLibrary)), this),
            ],
        });

    public IExternalCallProvider Create(IRuntimeSession session, IExtensionRuntime runtime) => new Provider(this, session, runtime);

    // a box is a record: two boxes of the same label and content are equal, and are two objects all the same.
    private sealed record class Box(string Label, VBTypedValue Content)
    {
        public VBTypedValue Content { get; set; } = Content;
    }

    private sealed class Provider(ShelfLibrary library, IRuntimeSession session, IExtensionRuntime runtime) : IExternalCallProvider
    {
        public bool CanDispatch(ExternalCallRequest request)
            => LibrarySymbolReader.TryParseExternalTarget(request.Member.GetProperty(SymbolProperties.ExternalTarget), out var target) && target.Is(Name);

        public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
        {
            var call = new ExtensionCall(request, resolver, runtime);
            return (call.Target!.Owner, call.Target.Member) switch
            {
                ("Shelf", "Labelled") => Wrapped(new Box(Text(call, 0), VBEmptyValue.Empty)),
                ("Shelf", "Pack") => Packed(call.Value(0) ?? VBEmptyValue.Empty),
                ("Shelf", "Open") => call.TryHandle<Box>(0, out var box) ? Success(box.Content) : call.InvalidArgument("the item is not a box"),
                ("Shelf", "Takes") => Success(new VBBooleanValue(call.Value(0) is VBObjectValue)),
                ("Shelf", "Same") => Wrapped(library._same),
                ("Shelf", "Twin") => Wrapped(new Box("twin", VBEmptyValue.Empty)),
                ("Shelf", "Crate") => Success(runtime.Wrap(new object(), "Crate")),
                ("Shelf", "Witness") => Witness(),
                ("Shelf", "Run") => Success(VBEmptyValue.Empty),
                ("Shelf", "Break") => Break(call),
                ("Shelf", "Spin") => Spin(request),
                ("Shelf", "Wait") => Wait(call, request),
                ("Shelf", "Waited") => Wait(call, request) is { IsSuccess: false } failed ? failed : Success(VBBooleanValue.True),
                ("Shelf", "AsText")
                    => runtime.Json.FromJson(System.Text.Json.Nodes.JsonNode.Parse(Text(call, 0)), VBStringType.TypeInfo, request.CallSite),
                ("Shelf", "Fail") => runtime.Error(Number(call, 0), Optional(call, 1), Optional(call, 2), request.CallSite, "the shelf failed"),
                ("Shelf", "Json") => runtime.Json.ToJson(call.Value(0) ?? VBEmptyValue.Empty, typedLeaves: false, request.CallSite, out var json) is { } error
                    ? RuntimeSemanticsEvaluationResult.Error(error)
                    : Success(new VBStringValue(json?.ToJsonString() ?? "null")),
                ("Shelf", "Typed") => runtime.Json.ToJson(call.Value(0) ?? VBEmptyValue.Empty, typedLeaves: true, request.CallSite, out var typed) is { } failed
                    ? RuntimeSemanticsEvaluationResult.Error(failed)
                    : runtime.Json.FromJson(typed, VBVariantType.TypeInfo, request.CallSite),
                ("Shelf", "Fill") => call.Value(0) is VBObjectValue into
                    ? runtime.Json.FromJson(System.Text.Json.Nodes.JsonNode.Parse(Text(call, 1)), into, options: null, request.CallSite)
                    : call.InvalidArgument("no object to fill"),
                ("Box", var member) when call.Receiver is { } receiver && runtime.TryUnwrap<Box>(receiver, out var self) => member switch
                {
                    "Label" => Success(new VBStringValue(self.Label)),
                    "Content" => Success(self.Content),
                    "Run" => Success(VBEmptyValue.Empty),
                    "Count" => Count(request.Arguments[1], resolver),
                    "Stack" or "Owner" => Take(member),
                    _ => call.NotSupported(),
                },
                _ => call.NotSupported(),
            };
        }

        private static RuntimeSemanticsEvaluationResult Count(IRuntimeValue into, IRuntimeSymbolResolver resolver)
        {
            if (into is VBRuntimeReference reference && resolver.TryRead(reference, VBLongType.TypeInfo, out var variable))
            {
                variable.SetValue(resolver, new VBLongValue(9).RuntimeValue);
            }

            return Success(VBEmptyValue.Empty);
        }

        // a call that waits on the run as a library's does: True for as long as it is given a cancellation to wait on.
        private RuntimeSemanticsEvaluationResult Spin(ExternalCallRequest request)
        {
            library.Given.Add(request.Cancellation);
            library.Spun.TrySetResult();
            return Success(new VBBooleanValue(request.Cancellation.CanBeCanceled && !library.Resumed));
        }

        // a call that waits on a server as a library's does, until its cancellation is cancelled or the server answers (Let).
        private RuntimeSemanticsEvaluationResult Wait(ExtensionCall call, ExternalCallRequest request)
        {
            if (!library.Holds)
            {
                return Success(VBEmptyValue.Empty);
            }

            library.WaitedOn = request.Cancellation;
            library.Waiting.TrySetResult();
            try
            {
                library.Let.Wait(request.Cancellation);
            }
            catch (OperationCanceledException) when (request.Cancellation.IsCancellationRequested)
            {
                library.WaitCancelled = true;
                if (library.OnCancelled is WaitEnd.Throws)
                {
                    throw;
                }

                return library.OnCancelled is WaitEnd.RaisesAnError ? call.InvalidArgument("the query was cancelled") : Success(VBEmptyValue.Empty);
            }

            library.WaitCancelled = false;
            return Success(VBEmptyValue.Empty);
        }

        private RuntimeSemanticsEvaluationResult Take(string member)
        {
            library.Taken.Add(member);
            return Success(VBEmptyValue.Empty);
        }

        private RuntimeSemanticsEvaluationResult Witness()
        {
            library.Witnessed.Add(session.Turn.RunsAnEventOfTheProgram);
            return Success(VBEmptyValue.Empty);
        }

        // what a library does on the run's deadline: the program breaks where it called, and no handler of it runs.
        private RuntimeSemanticsEvaluationResult Break(ExtensionCall call)
        {
            session.Halt.Request(RuntimeHaltKind.Break);
            return call.InvalidArgument("the run's deadline passed");
        }

        private RuntimeSemanticsEvaluationResult Wrapped(Box box) => Success(runtime.Wrap(box, "Box", library.Released.Add));

        // what a box is packed with is kept for it: the box is made first, and then holds its content.
        private RuntimeSemanticsEvaluationResult Packed(VBTypedValue item)
        {
            var box = new Box("packed", VBEmptyValue.Empty);
            var wrapped = runtime.Wrap(box, "Box", library.Released.Add);
            box.Content = runtime.Hold(box, item);
            return Success(wrapped);
        }

        private static int Number(ExtensionCall call, int position)
            => call.Coerce(position, VBLongType.TypeInfo) is { IsSuccess: true, Result: VBLongValue number } ? number.Value : 0;

        // an Optional Variant left out holds no text: the runtime gives its own description or source.
        private static string? Optional(ExtensionCall call, int position)
            => call.Value(position) is VBStringValue text ? text.Value : null;

        private static string Text(ExtensionCall call, int position)
            => call.Coerce(position, VBStringType.TypeInfo) is { IsSuccess: true, Result: VBStringValue text } ? text.Value : string.Empty;

        private static RuntimeSemanticsEvaluationResult Success(VBTypedValue value) => RuntimeSemanticsEvaluationResult.Success(value);
    }
}
