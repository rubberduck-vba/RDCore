using RDCore.External;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Cli;

/// <summary>
/// A library an extension of the tests provides (<see cref="IExtensionLibraryFactory"/>): its <c>Probe</c> module reports what it is told, compares text as
/// RD-VBA compares it, fails, and holds a run until the test lets it go.
/// </summary>
internal sealed class ProbeLibrary : IExtensionLibraryFactory
{
    public const string Name = "Probe";

    // the module's procedures, as the extension's library description declares them.
    private static readonly LibraryDescription Description = new()
    {
        Name = Name,
        Modules =
        [
            new ModuleDescription
            {
                Name = "Probe",
                Members =
                [
                    new MemberDescription { Name = "Mark", Kind = MemberKind.Method, Parameters = [Text("Message")] },
                    new MemberDescription { Name = "SameText", Kind = MemberKind.Method, Type = "Boolean", Parameters = [Text("Left"), Text("Right")] },
                    new MemberDescription { Name = "Boom", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Hold", Kind = MemberKind.Method },
                ],
            },
        ],
    };

    // a call of Probe.Hold is made, and waits for Release.
    public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // what lets a call of Probe.Hold return: the call holds the thread of the run that made it, as a library's call does.
    public ManualResetEventSlim Release { get; } = new();

    // the libraries a workspace that references the probe is run with: its description, and the extension's library in the world outside.
    public ModuleWorkspace.WorkspaceLibraries Libraries => new(
        [Name], new InMemoryLibrarySource(Description),
        Outside: MachineExternal.World with
        {
            ExtensionLibraries =
            [
                new LoadedExtensionLibrary("Probes", new ExtensionLibrary(Name, "A library of the tests.", "RDCore.Tests.dll", nameof(ProbeLibrary)), this),
            ],
        });

    public IExternalCallProvider Create(IRuntimeSession session, IExtensionRuntime runtime) => new Provider(this, runtime);

    private static ParameterDescription Text(string name) => new() { Name = name, Type = "String", IsByVal = true };

    private sealed class Provider(ProbeLibrary library, IExtensionRuntime runtime) : IExternalCallProvider
    {
        public bool CanDispatch(ExternalCallRequest request)
            => request.Member.GetProperty(SymbolProperties.ExternalTarget) is { } target && target.StartsWith($"{Name}.Probe.", StringComparison.Ordinal);

        public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
        {
            switch (request.Member.Name)
            {
                case "Mark":
                    runtime.Report("Passed", TextOf(request.Arguments[0]), request.CallSite);
                    return RuntimeSemanticsEvaluationResult.Success(new VBEmptyValue());

                case "SameText":
                    return runtime.Compare.Equal(new VBStringValue(TextOf(request.Arguments[0])), new VBStringValue(TextOf(request.Arguments[1])));

                case "Hold":
                    library.Held.TrySetResult();
                    library.Release.Wait();
                    return RuntimeSemanticsEvaluationResult.Success(new VBEmptyValue());

                default:
                    throw new InvalidOperationException("the probe failed");
            }
        }

        private static string TextOf(IRuntimeValue argument)
            => (argument is VBRuntimeVariantValue { WrappedValue: { } wrapped } ? wrapped.RuntimeValue.BoxedValue : argument.BoxedValue) as string
                ?? string.Empty;
    }
}
