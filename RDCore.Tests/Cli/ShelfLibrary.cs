using RDCore.External;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Cli;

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
                    new MemberDescription { Name = "Shake", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Run", Kind = MemberKind.Method, Parameters = [Sql] },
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
                    new MemberDescription { Name = "Same", Kind = MemberKind.Method, Type = "Box" },
                    new MemberDescription { Name = "Twin", Kind = MemberKind.Method, Type = "Box" },
                    new MemberDescription { Name = "Crate", Kind = MemberKind.Method, Type = "Object" },
                    new MemberDescription { Name = "Witness", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Run", Kind = MemberKind.Method, Parameters = [Sql] },
                    new MemberDescription { Name = "Break", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Spin", Kind = MemberKind.Method, Type = "Boolean" },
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

    // for each call of Shelf.Witness, whether the thread that made it ran an event of the program: code that runs with the turn while the program gave it up.
    public List<bool> Witnessed { get; } = [];

    // the cancellation each call of Shelf.Spin was given (ExternalCallRequest.Cancellation).
    public List<CancellationToken> Given { get; } = [];

    // a call of Shelf.Spin was made: where a test stops the run.
    public TaskCompletionSource Spun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // the program was resumed: Shelf.Spin answers False from then on, whatever it is given.
    public bool Resumed { get; set; }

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
                ("Shelf", "Same") => Wrapped(library._same),
                ("Shelf", "Twin") => Wrapped(new Box("twin", VBEmptyValue.Empty)),
                ("Shelf", "Crate") => Success(runtime.Wrap(new object(), "Crate")),
                ("Shelf", "Witness") => Witness(),
                ("Shelf", "Run") => Success(VBEmptyValue.Empty),
                ("Shelf", "Break") => Break(call),
                ("Shelf", "Spin") => Spin(request),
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
                    _ => call.NotSupported(),
                },
                _ => call.NotSupported(),
            };
        }

        // a call that waits on the run as a library's does: True for as long as it is given a cancellation to wait on.
        private RuntimeSemanticsEvaluationResult Spin(ExternalCallRequest request)
        {
            library.Given.Add(request.Cancellation);
            library.Spun.TrySetResult();
            return Success(new VBBooleanValue(request.Cancellation.CanBeCanceled && !library.Resumed));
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
