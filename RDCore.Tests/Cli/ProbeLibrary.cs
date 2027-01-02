using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.External;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Platform;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Model.Symbols;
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
/// RD-VBA compares it, looks at the stack, fails, and holds a run until the test lets it go.
/// </summary>
internal sealed class ProbeLibrary : IExtensionLibraryFactory
{
    public const string Name = "Probe";

    // the module's procedures, as the extension's library description declares them, and the interfaces a class of a program implements: IHook, whose
    // Check a host calls as a hook, and IMarker, which has no member.
    public static readonly LibraryDescription Description = new()
    {
        Name = Name,
        Classes =
        [
            new ClassDescription
            {
                Name = "IHook",
                Members = [new MemberDescription { Name = "Check", Kind = MemberKind.Method, Type = "Object", Parameters = [Text("Name")] }],
            },
            new ClassDescription { Name = "IMarker" },
            new ClassDescription
            {
                Name = "Point",
                Members =
                [
                    new MemberDescription { Name = "Label", Kind = MemberKind.PropertyGet, Type = "String" },
                    new MemberDescription { Name = "Size", Kind = MemberKind.PropertyGet, Type = "Long" },
                    new MemberDescription { Name = "Move", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Next", Kind = MemberKind.PropertyGet, Type = "Point" },
                ],
            },
        ],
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
                    new MemberDescription { Name = "MakePoint", Kind = MemberKind.Method, Type = "Point", Parameters = [Text("Label")] },
                    new MemberDescription { Name = "Trace", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Tally", Kind = MemberKind.Method, Type = "Long" },
                    new MemberDescription { Name = "Refuse", Kind = MemberKind.Method, Type = "Long" },
                    new MemberDescription { Name = "Quiet", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Unanswered", Kind = MemberKind.Method },
                    new MemberDescription { Name = "CallBack", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Matches", Kind = MemberKind.Method, Parameters = [Text("Left"), Text("Right")] },
                    new MemberDescription { Name = "Measure", Kind = MemberKind.Method, Type = "Long", Parameters = FiveOf(new() { Name = "B", Type = "Long", IsByVal = true }) },
                    new MemberDescription { Name = "Note", Kind = MemberKind.Method, Parameters = FiveOf(Text("B")) },
                ],
            },
        ],
    };

    // the calls of Probe.Tally, Probe.Quiet and Probe.Unanswered made so far, which Tally returns, its own call counted.
    public int Counted { get; private set; }

    // the calls of Probe.Mark made so far.
    public int Marked { get; private set; }

    // the depth of the stack at each call of Probe.Trace, which looks at every activation on it, as a debugger's view of the stack or an error's trace does.
    public List<int> Traced { get; } = [];

    // what a call of Probe.CallBack does, and one of Probe.MakePoint before it makes the point: nothing when omitted. What it throws is an error of the call, but for an exception a process can't go on after,
    // which the platform lets go by.
    public Action? CalledBack { get; set; }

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

    // the libraries of a platform that has no extensions: there are none to offer or load.
    public static ExtensionLibraries None()
    {
        var provider = Substitute.For<IExtensionsProvider>();
        provider.Discover().Returns([]);
        return new ExtensionLibraries(provider, Options.Create(new SdkAppOptions()), Substitute.For<IPlatformEnvironment>(),
            new System.IO.Abstractions.TestingHelpers.MockFileSystem(), NullLogger<ExtensionLibraries>.Instance);
    }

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
        var provider = Substitute.For<IExtensionsProvider>();
        provider.Discover().Returns([ManifestOf(title, title, string.Empty, hashes: null)]);
        var environment = Substitute.For<IPlatformEnvironment>();
        environment.Resolve(Arg.Any<string>()).Returns(Path.GetDirectoryName(folder)!);
        return new ExtensionLibraries(provider, Options.Create(new SdkAppOptions()), environment, descriptions, NullLogger<ExtensionLibraries>.Instance);
    }

    // the probe's extension published into extensions as a platform installs one, in the folder title: the tests' assembly, which holds the factory, the
    // library's description, and a manifest that names the assembly and the hash of every file of the folder, as the platform checks them.
    public static string Publish(string extensions, string title)
    {
        var folder = Directory.CreateDirectory(Path.Combine(extensions, title)).FullName;
        var assembly = Path.GetFileName(typeof(ProbeLibrary).Assembly.Location);
        File.Copy(typeof(ProbeLibrary).Assembly.Location, Path.Combine(folder, assembly));
        File.WriteAllText(Path.Combine(folder, Name + ".json"), LibraryJson.Write(Description));
        var hashes = ExtensionFileHashes.Of(folder);
        var manifest = ManifestOf(title, assembly, hashes[assembly], hashes);
        File.WriteAllText(Path.Combine(folder, new SdkAppOptions().Platform.Extensions.Manifest), System.Text.Json.JsonSerializer.Serialize(manifest));
        return folder;
    }

    // the manifest of the probe's extension, whose file is name and whose files are those hashes list.
    private static ExtensionInfo ManifestOf(string title, string name, string fileHash, IReadOnlyDictionary<string, string>? hashes) => new()
    {
        Name = name,
        Title = title,
        Version = new Version(1, 0),
        Publisher = "RDCore.Tests",
        PublisherWebUrl = "https://rubberduckvba.ca",
        Description = "The extension of the tests.",
        FileHash = fileHash,
        FileHashes = hashes,
        Capabilities = [],
        SdkVersion = ExtensionManifestValidationService.SdkVersion,
        Libraries = [new ExtensionLibrary(Name, Name + ".json", Path.GetFileName(typeof(ProbeLibrary).Assembly.Location), typeof(ProbeLibrary).FullName!)],
    };

    // the title of the extension that provides the probe.
    public const string Extension = "Probes";

    public IExternalCallProvider Create(IRuntimeSession session, IExtensionRuntime runtime) => new Provider(this, session, runtime);

    private static ParameterDescription Text(string name) => new() { Name = name, Type = "String", IsByVal = true };

    // five parameters passed by value, second the second of them: what Measure and Note take.
    private static System.Collections.Immutable.ImmutableArray<ParameterDescription> FiveOf(ParameterDescription second) =>
    [
        new() { Name = "A", Type = "Long", IsByVal = true }, second, new() { Name = "C", Type = "Variant", IsByVal = true },
        new() { Name = "D", Type = "Double", IsByVal = true }, new() { Name = "E", Type = "Variant", IsByVal = true },
    ];

    // what an object of the library's Point class is to its provider: its label, and the point after it, which has none.
    private sealed record class Point(string Label, Point? Next);

    // the Probe module's members, and those of a Point, which a call of Move fails, as a call the probe does not expect does.
    private sealed class Provider(ProbeLibrary library, IRuntimeSession session, IExtensionRuntime runtime) : IExternalCallProvider, IExternalObjectOwner
    {
        // a point holds nothing to let go of when its last reference does.
        public void Release(object handle)
        {
        }

        public bool CanDispatch(ExternalCallRequest request)
            => request.Member.GetProperty(SymbolProperties.ExternalTarget) is { } target
                && (target.StartsWith($"{Name}.Probe.", StringComparison.Ordinal) || target.StartsWith($"{Name}.Point.", StringComparison.Ordinal));

        public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
        {
            if (request.Member.GetProperty(SymbolProperties.ExternalTarget)!.StartsWith($"{Name}.Point.", StringComparison.Ordinal))
            {
                var point = request.Arguments is [VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var receiver }, ..]
                    && session.ExternalObjects.TryGet(receiver, out var owner, out var handle) && ReferenceEquals(owner, this)
                    ? (Point)handle
                    : throw new InvalidOperationException("the probe was given an object that is not its own");
                return request.Member.Name switch
                {
                    "Label" => RuntimeSemanticsEvaluationResult.Success(new VBStringValue(point.Label)),
                    "Size" => RuntimeSemanticsEvaluationResult.Success(new VBLongValue(point.Label.Length)),
                    "Next" => point.Next is { } next ? ObjectOf(resolver, next) :RuntimeSemanticsEvaluationResult.Success(VBObjectValue.Nothing),
                    _ => throw new InvalidOperationException("the probe failed"),
                };
            }

            switch (request.Member.Name)
            {
                case "MakePoint":
                    library.CalledBack?.Invoke();
                    return ObjectOf(resolver, new Point(TextOf(request.Arguments[0]), new Point("next", null)));

                case "Mark":
                    library.Marked++;
                    runtime.Report("Passed", TextOf(request.Arguments[0]), request.CallSite);
                    return RuntimeSemanticsEvaluationResult.Success(new VBEmptyValue());

                case "SameText":
                    return runtime.Compare.Equal(new VBStringValue(TextOf(request.Arguments[0])), new VBStringValue(TextOf(request.Arguments[1])));

                case "Trace":
                    library.Traced.Add(session.CallStack.Frames.Count());
                    return RuntimeSemanticsEvaluationResult.Success(new VBEmptyValue());

                case "Hold":
                    library.Held.TrySetResult();
                    library.Release.Wait();
                    return RuntimeSemanticsEvaluationResult.Success(new VBEmptyValue());

                case "CallBack":
                    library.CalledBack?.Invoke();
                    return RuntimeSemanticsEvaluationResult.Success(new VBEmptyValue());

                case "Tally":
                    library.Counted++;
                    return RuntimeSemanticsEvaluationResult.Success(new VBLongValue(library.Counted));

                // a Function that counts its call and fails it: error 5.
                case "Refuse":
                    library.Counted++;
                    return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.InvalidProcedureCallOrArgument, request.CallSite, "refused"));

                // a Sub that counts its call.
                case "Quiet":
                    library.Counted++;
                    return RuntimeSemanticsEvaluationResult.Success(new VBEmptyValue());

                // a Sub that counts its call and answers it with no value and no error: an internal error of the library's
                // (RuntimeSemanticsEvaluationResult.IsInternalError).
                case "Unanswered":
                    library.Counted++;
                    return RuntimeSemanticsEvaluationResult.Success(null!);

                // a Function and a Sub that count their call and report the five arguments they are given, in order; the Function returns the count.
                case "Measure" or "Note":
                    library.Counted++;
                    runtime.Report("Passed", string.Join("/", request.Arguments.Select(argument => Convert.ToString(
                            (argument is VBRuntimeVariantValue { WrappedValue: { } held } ? held.RuntimeValue : argument).BoxedValue, System.Globalization.CultureInfo.InvariantCulture))), request.CallSite);
                    return RuntimeSemanticsEvaluationResult.Success(request.Member.Name == "Measure" ? new VBLongValue(library.Counted) : new VBEmptyValue());

                // a Sub that reports whether its two texts are equal, compared through the session's operator as SameText compares them.
                case "Matches":
                    var equal = runtime.Compare.Equal(new VBStringValue(TextOf(request.Arguments[0])), new VBStringValue(TextOf(request.Arguments[1])));
                    runtime.Report("Passed", (equal.Result?.RuntimeValue.BoxedValue is { } boxed && Convert.ToInt64(boxed) != 0).ToString(), request.CallSite);
                    return RuntimeSemanticsEvaluationResult.Success(new VBEmptyValue());

                default:
                    throw new InvalidOperationException("the probe failed");
            }
        }

        // a new object of the session, of the library's Point class, bound to the point: the library makes its objects as a provider does. The class is
        // found by its name, since a member of Point that returns a Point names a class that was being read, which no type resolves to.
        private RuntimeSemanticsEvaluationResult ObjectOf(IRuntimeSymbolResolver resolver, Point point)
        {
            var declared = VBProjectSymbol.ResolveQualifiedType(resolver, Name, nameof(Point), StaticSymbol.GlobalUri).Symbol as VBClassModuleSymbol
                ?? throw new InvalidOperationException("the probe's session has no Point class");
            var identity = session.Objects.CreateObject();
            session.Symbols.CreateInstance(identity, declared);
            session.ExternalObjects.Bind(identity, this, point);
            return RuntimeSemanticsEvaluationResult.Success(new VBObjectValue(identity));
        }

        private static string TextOf(IRuntimeValue argument)
            => (argument is VBRuntimeVariantValue { WrappedValue: { } wrapped } ? wrapped.RuntimeValue.BoxedValue : argument.BoxedValue) as string
                ?? string.Empty;
    }
}
