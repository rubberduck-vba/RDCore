using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.External;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Platform;
using RDCore.SDK.Server.Configuration;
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
    public static readonly LibraryDescription Description = new()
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
        [Name], new InMemoryLibrarySource(Description), Outside: MachineExternal.World with { ExtensionLibraries = Loaded });

    // the extension's library, as the platform loads it, which a host gives its machines.
    public IReadOnlyList<LoadedExtensionLibrary> Loaded
        => [new LoadedExtensionLibrary(Extension, new ExtensionLibrary(Name, "A library of the tests.", "RDCore.Tests.dll", nameof(ProbeLibrary)), this)];

    // the probe as the platform's libraries offer an extension's library and load its factory: the extension's folder is the one of the tests' assembly,
    // which holds the factory, and which the platform loads again in a load context of the extension's own. The extension's description of the library is
    // read from a file system of its own, so that nothing is written beside the tests' assembly, which a load context holds open.
    public static ExtensionLibraries Installed()
    {
        var assembly = typeof(ProbeLibrary).Assembly.Location;
        var folder = Path.GetDirectoryName(assembly)!;
        var title = Path.GetFileName(folder);
        var descriptions = new System.IO.Abstractions.TestingHelpers.MockFileSystem(new Dictionary<string, System.IO.Abstractions.TestingHelpers.MockFileData>
        {
            [Path.Combine(folder, Name + ".json")] = new(LibraryJson.Write(Description)),
        });
        var library = new ExtensionLibrary(Name, Name + ".json", Path.GetFileName(assembly), typeof(ProbeLibrary).FullName!);
        var provider = Substitute.For<IExtensionsProvider>();
        provider.Discover().Returns([new ExtensionInfo
        {
            Name = title,
            Title = title,
            Version = new Version(1, 0),
            Publisher = "RDCore.Tests",
            PublisherWebUrl = "https://rubberduckvba.ca",
            Description = "The extension of the tests.",
            FileHash = string.Empty,
            Capabilities = [],
            SdkVersion = ExtensionManifestValidationService.SdkVersion,
            Libraries = [library],
        }]);
        var environment = Substitute.For<IPlatformEnvironment>();
        environment.Resolve(Arg.Any<string>()).Returns(Path.GetDirectoryName(folder)!);
        return new ExtensionLibraries(provider, Options.Create(new SdkAppOptions()), environment, descriptions, NullLogger<ExtensionLibraries>.Instance);
    }

    // the title of the extension that provides the probe.
    public const string Extension = "Probes";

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
