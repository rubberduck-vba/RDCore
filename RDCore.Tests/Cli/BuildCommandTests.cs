using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Build;
using RDCore.Runtime.Composer;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.CLI.App.Commands;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.Diagnostics;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Build;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.StdLib;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli.Repl;
using System.IO.Abstractions.TestingHelpers;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdc build</c>: a workspace built into a program (its assembly, its debugging information, its runtime configuration, its executable and the runtime it
/// runs on), and the program run from its assembly as the interpreter runs the workspace.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class BuildCommandTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-build-ws");
    private static readonly string Platform = Path.Combine(Path.GetTempPath(), "rdcore-build-platform");
    // rdc's runtime folder: the platform's root, where rdc is, beside the platform's notices.
    private static readonly string Runtime = Platform;
    private static readonly string Host = Path.Combine(Path.GetTempPath(), "rdcore-build-dotnet", "packs", "Microsoft.NETCore.App.Host.win-x64", "10.0.11",
        "runtimes", "win-x64", "native", "apphost.exe");
    // a macOS runtime's host is a Mach-O, which rdc build signs: the host of the Microsoft.NETCore.App.Host.osx-arm64 package, which the tests' project
    // copies beside them.
    private static readonly string MacHost = Path.Combine(Path.GetTempPath(), "rdcore-build-dotnet", "packs", "Microsoft.NETCore.App.Host.osx-arm64", "11.0.0",
        "runtimes", "osx-arm64", "native", "apphost");
    private static readonly Lazy<byte[]> AppleSiliconHost = new(() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Cli", "Data", "osx-arm64", "apphost")));
    private static readonly string Output = Path.Combine(Path.GetTempPath(), "rdcore-build-out");

    private static string Module(string name, params string[] body) => $"Attribute VB_Name = \"{name}\"\r\nOption Explicit\r\n{string.Join("\r\n", body)}\r\n";

    private static readonly string Program = Module("Program",
        "Public Sub Main()",
        "    Debug.Print Twice(21)",
        "    Debug.Print Total(100)",
        "End Sub",
        "Private Function Twice(ByVal N As Long) As Long",
        "    Twice = N * 2",
        "End Function",
        "Private Function Total(ByVal Count As Long) As Double",
        "    Dim I As Long",
        "    For I = 1 To Count",
        "        Total = Total + I",
        "    Next",
        "End Function");

    // an application host as small as one can be: the placeholder, between what comes before it and after it.
    private static readonly byte[] FakeHost = [.. "MZ-before-"u8, .. AppHost.Placeholder, .. new byte[AppHost.SlotLength - AppHost.Placeholder.Length], .. "-after"u8];

    private static readonly Lazy<byte[]> SupportAssembly = new(() => File.ReadAllBytes(typeof(BuiltProgram).Assembly.Location));
    private static readonly Lazy<byte[]> RuntimeAssembly = new(() => File.ReadAllBytes(typeof(RDCore.Runtime.Execution.RuntimeExecutionPipeline).Assembly.Location));

    private static MockFileSystem Files(params (string Path, string Source)[] modules)
    {
        var fileSystem = new MockFileSystem();
        fileSystem.Directory.CreateDirectory(Root);
        foreach (var (path, source) in modules)
        {
            fileSystem.File.WriteAllText(Path.Combine(Root, path), source);
        }

        // the runtime a program runs on: the support it calls and an assembly the support references, their resources in French, and rdc's runtime
        // configuration; beside them, what is rdc's own and no program's.
        fileSystem.Directory.CreateDirectory(Path.Combine(Runtime, "fr"));
        fileSystem.File.WriteAllBytes(Path.Combine(Runtime, "RDCore.Runtime.Support.dll"), SupportAssembly.Value);
        fileSystem.File.WriteAllBytes(Path.Combine(Runtime, "RDCore.Runtime.dll"), RuntimeAssembly.Value);
        fileSystem.File.WriteAllText(Path.Combine(Runtime, "fr", "RDCore.Runtime.Support.resources.dll"), "les ressources");
        fileSystem.File.WriteAllText(Path.Combine(Runtime, "fr", "rdc.resources.dll"), "les ressources de rdc");
        fileSystem.File.WriteAllText(Path.Combine(Runtime, "rdc.dll"), "rdc");
        fileSystem.File.WriteAllText(Path.Combine(Runtime, "RDCore.Parsing.dll"), "the parser");
        fileSystem.File.WriteAllText(Path.Combine(Runtime, "rdc.runtimeconfig.json"), "{ \"runtimeOptions\": { \"tfm\": \"net11.0\" } }");
        fileSystem.Directory.CreateDirectory(Path.GetDirectoryName(Host)!);
        fileSystem.File.WriteAllBytes(Host, FakeHost);
        fileSystem.Directory.CreateDirectory(Path.GetDirectoryName(MacHost)!);
        fileSystem.File.WriteAllBytes(MacHost, AppleSiliconHost.Value);

        // the package the support is built on, and one of rdc's that no program runs on; the platform's notices, as its release writes them.
        fileSystem.File.WriteAllBytes(Path.Combine(Runtime, "RDCore.SDK.dll"), SdkAssembly.Value);
        fileSystem.File.WriteAllText(Path.Combine(Runtime, "Antlr4.Runtime.dll"), "the parser's runtime");
        fileSystem.File.WriteAllText(Path.Combine(Platform, "NOTICE.md"), PlatformNotice);
        fileSystem.File.WriteAllText(Path.Combine(Platform, "LICENSE-GPLv3.md"), PlatformLicense);
        fileSystem.File.WriteAllText(Path.Combine(Platform, "THIRD-PARTY-NOTICES.json"), PlatformThirdPartyNotices);
        return fileSystem;
    }

    private static readonly Lazy<byte[]> SdkAssembly = new(() => File.ReadAllBytes(typeof(RDCore.SDK.Model.Symbols.Abstract.Symbol).Assembly.Location));

    private const string PlatformNotice = "# Notice\n\nYour projects are yours.\n";
    private const string PlatformLicense = "# GNU General Public License\n\nVersion 3, 29 June 2007\n";
    // as the release reads them: lines joined by \n, with no line ending at the end.
    private const string SdkLicense = "MIT License\n\nCopyright (c) 2026 the SDK's authors\n\nPermission is hereby granted, free of charge.";
    private const string ParserLicense = "Copyright (c) 2013 the parser's authors\n\nRedistribution and use in source and binary forms are permitted.";
    private const string HostLicense = "The MIT License (MIT)\n\nCopyright (c) .NET Foundation and Contributors";
    private const string HostNotice = ".NET Runtime uses third-party libraries or other resources.";

    // the data a release writes beside its THIRD-PARTY-NOTICES.txt (tools/release/New-ThirdPartyNotices.ps1 -DataFile).
    private static readonly string PlatformThirdPartyNotices = System.Text.Json.JsonSerializer.Serialize(new
    {
        schema = 1,
        packages = new object[]
        {
            new { package = "Antlr4.Runtime", version = "4.6.6", license = "BSD-3-Clause (override)", copyright = "-", projectUrl = "https://github.com/tunnelvisionlabs/antlr4cs", assemblies = new[] { "Antlr4.Runtime" } },
            new { package = "RDCore.SDK", version = "0.1.2-alpha", license = "MIT", copyright = "Copyright (c) 2026 the SDK's authors", projectUrl = "https://github.com/rubberduck-vba/RDCore.SDK", assemblies = new[] { "RDCore.SDK", "RDCore.SDK.Protocol" } },
        },
        texts = new object[]
        {
            new { kind = "license", title = "BSD-3-Clause", packages = new[] { "Antlr4.Runtime 4.6.6" }, sources = new[] { "tools/release/licenses/Antlr4.Runtime-4.6.6.txt (override)" }, text = ParserLicense },
            new { kind = "license", title = "MIT", packages = new[] { "RDCore.SDK 0.1.2-alpha" }, sources = new[] { "LICENSE shipped in the package" }, text = SdkLicense },
            new { kind = "license", title = "MIT", packages = new[] { "Microsoft.NETCore.App.Host.win-x64 10.0.11" }, sources = new[] { "tools/release/licenses/dotnet-runtime-LICENSE.txt" }, text = HostLicense },
        },
        applicationHost = new
        {
            license = "MIT",
            copyright = "Copyright (c) .NET Foundation and Contributors",
            projectUrl = "https://github.com/dotnet/runtime",
            texts = new object[]
            {
                new { kind = "license", title = "MIT", source = "tools/release/licenses/dotnet-runtime-LICENSE.txt", text = HostLicense },
                new { kind = "notice", title = "THIRD-PARTY-NOTICES.TXT", source = "tools/release/licenses/dotnet-runtime-THIRD-PARTY-NOTICES.txt", text = HostNotice },
            },
        },
    });

    private static (BuildCommand Command, List<(MessageKind Kind, string Text)> Messages) Command(MockFileSystem fileSystem, AppOptions settings)
        => Command(fileSystem, settings: settings, hasHost: true);

    private static (BuildCommand Command, List<(MessageKind Kind, string Text)> Messages) Command(MockFileSystem fileSystem, bool hasHost = true,
        RDCore.SDK.Runtime.Libraries.ILibrarySource? libraries = null, AppOptions? settings = null, IOptions<SdkAppOptions>? workspace = null,
        RDCore.SDK.Extensibility.Libraries.ExtensionLibraries? extensions = null, RDCore.SDK.Platform.IPlatformEnvironment? platform = null,
        RuntimeEnvironmentProfile? environment = null)
    {
        var messages = new List<(MessageKind, string)>();
        var writer = Substitute.For<IConsoleMessageWriter>();
        writer.When(w => w.WriteMessage(Arg.Any<ConsoleMessageBuilder>())).Do(call =>
        {
            var message = call.Arg<ConsoleMessageBuilder>();
            messages.Add((message.Kind, string.Concat(message.Parts.OfType<ConsoleMessageBodyPart>().Select(part => part.Body))));
        });
        var runner = new BenchRunner(environment ?? RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
            libraries ?? new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, string.Empty), workspace);
        return (Build(writer, fileSystem, runner, new ProgramOutput(fileSystem, Runtime),
            runtime => !hasHost ? null : MacOSSignature.IsNeeded(runtime) ? MacHost : Host, settings, extensions, platform), messages);
    }

    // rdc build over the settings, the extensions and the platform it has when it is given none of its own: rdc's defaults, no extension, and the
    // platform this process is rooted in.
    private static BuildCommand Build(IConsoleMessageWriter writer, System.IO.Abstractions.IFileSystem fileSystem, BenchRunner runner,
        ProgramOutput? output = null, Func<string, string?>? hosts = null, AppOptions? settings = null,
        RDCore.SDK.Extensibility.Libraries.ExtensionLibraries? extensions = null, RDCore.SDK.Platform.IPlatformEnvironment? platform = null)
        => new(writer, fileSystem, TestProjectFileLoader.Of(fileSystem), runner, Options.Create(settings ?? new AppOptions()),
            extensions ?? ProbeLibrary.None(), platform ?? RDCore.SDK.Platform.PlatformEnvironment.Default, Options.Create(new SdkAppOptions()),
            output, hosts);

    [TestMethod]
    public void TheApplicationHost_IsPatchedWithThePathOfTheAssembly_TheRestOfThePlaceholderZeros()
    {
        var patched = AppHost.Patch(FakeHost, "Hello.dll");

        Assert.HasCount(FakeHost.Length, patched);
        var at = "MZ-before-"u8.Length;
        Assert.AreEqual("Hello.dll", Encoding.UTF8.GetString(patched, at, "Hello.dll".Length));
        Assert.IsTrue(patched.AsSpan(at + "Hello.dll".Length, AppHost.Placeholder.Length - "Hello.dll".Length).IndexOfAnyExcept((byte)0) < 0, "the rest of the placeholder is zeros");
        Assert.IsTrue(patched.AsSpan(patched.Length - "-after"u8.Length).SequenceEqual("-after"u8), "what follows the slot is the host's");
    }

    [TestMethod]
    public void AHostWithoutAPlaceholder_IsRefused()
        => Assert.ThrowsExactly<InvalidDataException>(() => AppHost.Patch("MZ no placeholder"u8, "Hello.dll"));

    [TestMethod]
    public void APathLongerThanTheSlot_IsRefused()
        => Assert.ThrowsExactly<ArgumentException>(() => AppHost.Patch(FakeHost, new string('x', AppHost.SlotLength + 1)));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AWorkspace_IsBuiltIntoItsAssembly_ItsDebuggingInformation_ItsExecutable_AndTheRuntime()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Program));
        var (command, messages) = Command(fileSystem);

        var exit = await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output, "--runtime", "win-x64"], CancellationToken.None);

        Assert.AreEqual(0, exit, string.Join("; ", messages.Select(message => message.Text)));
        foreach (var file in new[] { "Hello.dll", "Hello.pdb", "Hello.exe", "Hello.runtimeconfig.json", "RDCore.Runtime.Support.dll", "RDCore.Runtime.dll",
            Path.Combine("fr", "RDCore.Runtime.Support.resources.dll") })
        {
            Assert.IsTrue(fileSystem.File.Exists(Path.Combine(Output, file)), file);
        }

        foreach (var file in new[] { "rdc.dll", "RDCore.Parsing.dll", Path.Combine("fr", "rdc.resources.dll") })
        {
            Assert.IsFalse(fileSystem.File.Exists(Path.Combine(Output, file)), file);
        }

        Assert.AreEqual(fileSystem.File.ReadAllText(Path.Combine(Runtime, "rdc.runtimeconfig.json")), fileSystem.File.ReadAllText(Path.Combine(Output, "Hello.runtimeconfig.json")));
        CollectionAssert.AreEqual(AppHost.Patch(FakeHost, "Hello.dll"), fileSystem.File.ReadAllBytes(Path.Combine(Output, "Hello.exe")));
        Assert.Contains(message => message.Kind == MessageKind.Information && message.Text.Contains("3 ", StringComparison.Ordinal), messages);
    }

    // a file that is no folder's project is a project of its own, named as MS-VBA names a new one, and what is built of it is named after the file: rdc.bas
    // is refused for the name rdc, an assembly of the runtime the program runs on, where VBAProject, its project's name, is not taken.
    [TestMethod]
    public async Task ALoneFile_IsBuiltUnderItsOwnName_AndNotItsProjects()
    {
        var fileSystem = Files(("rdc.bas", Program));
        var (command, messages) = Command(fileSystem);

        var exit = await command.ExecuteAsync([Path.Combine(Root, "rdc.bas"), "--output", Output], CancellationToken.None);

        Assert.AreEqual(1, exit, string.Join("; ", messages.Select(message => message.Text)));
        var refusal = string.Format(System.Globalization.CultureInfo.CurrentCulture, RDCore.CLI.Resources.Build_NameTaken, "rdc");
        Assert.Contains(message => message.Text == refusal, messages);
    }

    // the host of the runtime built for, whatever the runtime the build runs on: on a Mac, the runtime a build is for by default is a macOS one.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AWorkspaceBuiltForMacOS_HasTheHostOfItsRuntime_PatchedAndSigned()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Program));
        var (command, messages) = Command(fileSystem);

        var exit = await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output, "--runtime", "osx-arm64"], CancellationToken.None);

        Assert.AreEqual(0, exit, string.Join("; ", messages.Select(message => message.Text)));
        CollectionAssert.AreEqual(MacOSSignature.Sign(AppHost.Patch(AppleSiliconHost.Value, "Hello.dll"), "Hello"),
            fileSystem.File.ReadAllBytes(Path.Combine(Output, "Hello")));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ABuiltProgram_CarriesTheNotice_TheLicenses_AndTheThirdPartyNoticesOfWhatItRunsOn_AndNoParser()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Program));
        var (command, messages) = Command(fileSystem);

        var exit = await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output, "--runtime", "win-x64"], CancellationToken.None);

        Assert.AreEqual(0, exit, string.Join("; ", messages.Select(message => message.Text)));
        Assert.DoesNotContain(message => message.Kind == MessageKind.Warning, messages);
        Assert.AreEqual(PlatformNotice, fileSystem.File.ReadAllText(Path.Combine(Output, "NOTICE.md")));
        Assert.AreEqual(PlatformLicense, fileSystem.File.ReadAllText(Path.Combine(Output, "LICENSE-GPLv3.md")));
        Assert.AreEqual($"{SdkLicense}\n", fileSystem.File.ReadAllText(Path.Combine(Output, "LICENSE-MIT.md")));
        foreach (var file in new[] { "RDCore.SDK.dll", "RDCore.Runtime.Support.dll" })
        {
            Assert.IsTrue(fileSystem.File.Exists(Path.Combine(Output, file)), file);
        }

        foreach (var file in new[] { "RDCore.Parsing.dll", "Antlr4.Runtime.dll", "THIRD-PARTY-NOTICES.json" })
        {
            Assert.IsFalse(fileSystem.File.Exists(Path.Combine(Output, file)), file);
        }

        // the packages the program's folder holds, and its executable; not the parser's, which it does not hold.
        var notices = fileSystem.File.ReadAllText(Path.Combine(Output, "THIRD-PARTY-NOTICES.txt"));
        Assert.Contains("RDCore.SDK", notices);
        Assert.Contains("0.1.2-alpha", notices);
        Assert.Contains(SdkLicense.TrimEnd(), notices);
        Assert.Contains("Microsoft.NETCore.App.Host.win-x64", notices);
        Assert.Contains("10.0.11", notices);
        Assert.Contains("Hello.exe", notices);
        Assert.Contains(HostLicense.TrimEnd(), notices);
        Assert.Contains(HostNotice.TrimEnd(), notices);
        Assert.DoesNotContain("Antlr4.Runtime", notices);
        Assert.DoesNotContain(ParserLicense.TrimEnd(), notices);
    }

    [TestMethod]
    public async Task ABuiltProgramWithoutAnExecutable_CarriesNoNoticeOfTheApplicationHost()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Program));
        var (command, messages) = Command(fileSystem, hasHost: false);

        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output, "--runtime", "linux-x64"], CancellationToken.None));

        var notices = fileSystem.File.ReadAllText(Path.Combine(Output, "THIRD-PARTY-NOTICES.txt"));
        Assert.Contains(SdkLicense.TrimEnd(), notices);
        Assert.DoesNotContain("Microsoft.NETCore.App.Host", notices);
        Assert.DoesNotContain(HostNotice.TrimEnd(), notices);
    }

    [TestMethod]
    public async Task AnRdcWithoutTheNotices_BuildsTheProgram_AndWarnsOfWhatItsFolderLacks()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Program));
        fileSystem.File.Delete(Path.Combine(Platform, "THIRD-PARTY-NOTICES.json"));
        fileSystem.File.Delete(Path.Combine(Platform, "NOTICE.md"));
        var (command, messages) = Command(fileSystem);

        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output, "--runtime", "win-x64"], CancellationToken.None));

        Assert.IsTrue(fileSystem.File.Exists(Path.Combine(Output, "LICENSE-GPLv3.md")));
        var warning = messages.Single(message => message.Kind == MessageKind.Warning).Text;
        foreach (var file in new[] { "NOTICE.md", "LICENSE-MIT.md", "THIRD-PARTY-NOTICES.txt" })
        {
            Assert.IsFalse(fileSystem.File.Exists(Path.Combine(Output, file)), file);
            Assert.Contains(file, warning);
        }

        Assert.DoesNotContain("LICENSE-GPLv3.md", warning);
    }

    // a Visual Basic 6.0 form that the program does not use: the project has it, and the program's folder holds what hosts it.
    private static readonly string VisualBasicForm = string.Join("\r\n",
        "VERSION 5.00",
        "Begin VB.Form Form1 ",
        "   Caption         =   \"Form1\"",
        "   ClientHeight    =   3195",
        "End",
        "Attribute VB_Name = \"Form1\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
        string.Empty);

    // a project of the program and the form.
    private static MockFileSystem WithAVisualBasicForm(MockFileSystem fileSystem)
    {
        fileSystem.File.WriteAllText(Path.Combine(Root, "Form1.frm"), VisualBasicForm);
        fileSystem.File.WriteAllText(Path.Combine(Root, ProjectFile.FileName),
            """{ "Version": "1.1", "ProjectInfo": { "Name": "Hello", "Modules": [ "Program.bas", "Form1.frm" ] } }""");
        return fileSystem;
    }

    private const string NativeLicense = "Copyright (c) 2026 the drawing library's authors\n\nPermission is hereby granted.";

    // rdc's runtime folder as a build of it lays it out: the forms host and the RDForms model it references, the host's resources in French, and rdc's deps.json, by
    // which the host depends on a package that ships a native library for two runtime identifiers. A publish of rdc for win-x64 has that identifier's beside rdc;
    // a portable one has each identifier's under runtimes/.
    private static MockFileSystem WithTheFormsHost(MockFileSystem fileSystem, bool published)
    {
        foreach (var name in new[] { BuiltProgram.FormsAssembly, "RDCore.Forms" })
        {
            fileSystem.File.WriteAllBytes(Path.Combine(Runtime, $"{name}.dll"), File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, $"{name}.dll")));
        }

        fileSystem.File.WriteAllText(Path.Combine(Runtime, "fr", $"{BuiltProgram.FormsAssembly}.resources.dll"), "les ressources des formulaires");
        string[] natives = published ? ["libdraw.dll"] : ["runtimes/win-x64/native/libdraw.dll", "runtimes/linux-x64/native/libdraw.so"];
        foreach (var native in natives)
        {
            fileSystem.Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Runtime, native))!);
            fileSystem.File.WriteAllText(Path.Combine(Runtime, native), "the drawing library");
        }

        var assets = published
            ? """ "native": { "runtimes/win-x64/native/libdraw.dll": { "fileVersion": "0.0.0.0", "localPath": "libdraw.dll" } } """
            : """
              "runtimeTargets": {
                "runtimes/win-x64/native/libdraw.dll": { "rid": "win-x64", "assetType": "native", "localPath": "runtimes/win-x64/native/libdraw.dll" },
                "runtimes/linux-x64/native/libdraw.so": { "rid": "linux-x64", "assetType": "native", "localPath": "runtimes/linux-x64/native/libdraw.so" } }
              """;
        var target = published ? ".NETCoreApp,Version=v10.0/win-x64" : ".NETCoreApp,Version=v10.0";
        fileSystem.File.WriteAllText(Path.Combine(Runtime, "rdc.deps.json"), $$"""
            { "runtimeTarget": { "name": "{{target}}" }, "targets": { "{{target}}": {
                "RDCore.External.Forms/1.0.0": { "dependencies": { "RDCore.Forms": "0.1.0" }, "runtime": { "RDCore.External.Forms.dll": {} } },
                "RDCore.Forms/0.1.0": { "dependencies": { "Draw.NativeAssets": "1.0.0" }, "runtime": { "lib/net10.0/RDCore.Forms.dll": {} } },
                "Draw.NativeAssets/1.0.0": { {{assets}} } } } }
            """);

        // the package of the native library, as the release lists it: it ships no assembly.
        var data = System.Text.Json.Nodes.JsonNode.Parse(PlatformThirdPartyNotices)!;
        data["packages"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""
            { "package": "Draw.NativeAssets", "version": "1.0.0", "license": "MIT", "copyright": "-", "projectUrl": "https://example.invalid/draw",
              "assemblies": [], "natives": [ "libdraw.dll", "libdraw.so" ] }
            """));
        data["texts"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            kind = "license", title = "MIT", packages = new[] { "Draw.NativeAssets 1.0.0" }, sources = new[] { "LICENSE shipped in the package" }, text = NativeLicense,
        })));
        fileSystem.File.WriteAllText(Path.Combine(Platform, "THIRD-PARTY-NOTICES.json"), data.ToJsonString());
        return fileSystem;
    }

    private static readonly string[] FormsFiles = [$"{BuiltProgram.FormsAssembly}.dll", "RDCore.Forms.dll", Path.Combine("fr", $"{BuiltProgram.FormsAssembly}.resources.dll")];

    [TestMethod]
    [DataRow(false, DisplayName = "a portable rdc")]
    [DataRow(true, DisplayName = "rdc published for win-x64")]
    public async Task ABuiltProgramWithAVisualBasicForm_CarriesTheFormsHost_TheNativeLibrariesOfItsRuntime_AndTheirNotices(bool published)
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = WithTheFormsHost(WithAVisualBasicForm(Files(("Program.bas", Program))), published);
        var (command, messages) = Command(fileSystem);

        var exit = await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output, "--runtime", "win-x64"], CancellationToken.None);

        Assert.AreEqual(0, exit, string.Join("; ", messages.Select(message => message.Text)));
        foreach (var file in FormsFiles.Append("libdraw.dll"))
        {
            Assert.IsTrue(fileSystem.File.Exists(Path.Combine(Output, file)), file);
        }

        Assert.IsFalse(fileSystem.File.Exists(Path.Combine(Output, "libdraw.so")), "the native library of another runtime");
        Assert.IsFalse(fileSystem.Directory.Exists(Path.Combine(Output, "runtimes")), "a native library is beside the program");
        var notices = fileSystem.File.ReadAllText(Path.Combine(Output, "THIRD-PARTY-NOTICES.txt"));
        Assert.Contains("Draw.NativeAssets", notices);
        Assert.Contains(NativeLicense, notices);
    }

    // the picture is the program's: it is in its assembly. One that is not there is no program.
    [TestMethod]
    [DataRow(true, DisplayName = "its picture is there")]
    [DataRow(false, DisplayName = "its picture is not there")]
    public async Task AProgramWithAFormThatNamesAPicture_CarriesIt_OrIsNotBuilt(bool isThere)
    {
        CompiledExecutionTests.RequirePayloads();
        // rdc registers the reader of RDForms documents as it starts.
        RDCore.SDK.Workspace.Forms.FormDesigner.Register(RDCore.Forms.Xaml.FormXamlDocumentReader.Instance);
        var picture = RDCore.Tests.Runtime.Pictures.TestPictureFiles.Icon(1, 16);
        var fileSystem = WithTheFormsHost(Files(("Program.bas", Program), ("Form1.rdform", Module("Form1")), ("Form1.xaml",
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/2026.1/rdforms\" Name=\"Form1\" Width=\"100\" Height=\"100\" Icon=\"assets/app.ico\" />")), published: false);
        fileSystem.File.WriteAllText(Path.Combine(Root, ProjectFile.FileName),
            """{ "Version": "1.1", "ProjectInfo": { "Name": "Hello", "Modules": [ "Program.bas", "Form1.rdform" ] } }""");
        if (isThere)
        {
            fileSystem.AddFile(Path.Combine(Root, "assets", "app.ico"), new MockFileData(picture));
        }

        var (command, messages) = Command(fileSystem);

        var exit = await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output, "--runtime", "win-x64"], CancellationToken.None);

        var said = string.Join("; ", messages.Select(message => message.Text));
        Assert.AreEqual(isThere ? 0 : 1, exit, said);
        if (!isThere)
        {
            Assert.Contains("assets/app.ico", said);
            Assert.IsFalse(fileSystem.File.Exists(Path.Combine(Output, "Hello.dll")));
            return;
        }

        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var image = BuiltProgram.ImageOf(context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Hello.dll")))));
            CollectionAssert.AreEqual(picture, image.Pictures.Single().Content);
        }
        finally
        {
            context.Unload();
        }
    }

    [TestMethod]
    public async Task ABuiltProgramForARuntimeRdcIsNotPublishedFor_CarriesNoNativeLibraryOfAnother()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = WithTheFormsHost(WithAVisualBasicForm(Files(("Program.bas", Program))), published: true);
        var (command, messages) = Command(fileSystem);

        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output, "--runtime", "linux-x64"], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        Assert.IsTrue(fileSystem.File.Exists(Path.Combine(Output, $"{BuiltProgram.FormsAssembly}.dll")));
        Assert.IsFalse(fileSystem.File.Exists(Path.Combine(Output, "libdraw.dll")));
        Assert.DoesNotContain("Draw.NativeAssets", fileSystem.File.ReadAllText(Path.Combine(Output, "THIRD-PARTY-NOTICES.txt")));
    }

    // the same folder built again once the project has no form: what the earlier build copied of RDForms is not left there.
    [TestMethod]
    public async Task ABuiltProgramWithNoVisualBasicForm_CarriesNothingOfRDForms_NorWhatAnEarlierBuildOfItsFolderCopied()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = WithTheFormsHost(WithAVisualBasicForm(Files(("Program.bas", Program))), published: false);
        var (command, messages) = Command(fileSystem);
        string[] build = [Root, "--name", "Hello", "--output", Output, "--runtime", "win-x64"];
        Assert.AreEqual(0, await command.ExecuteAsync(build, CancellationToken.None), string.Join("; ", messages.Select(message => message.Text)));
        Assert.IsTrue(fileSystem.File.Exists(Path.Combine(Output, "libdraw.dll")), "the earlier build copied the native library");

        fileSystem.File.Delete(Path.Combine(Root, "Form1.frm"));
        fileSystem.File.Delete(Path.Combine(Root, ProjectFile.FileName));
        Assert.AreEqual(0, await command.ExecuteAsync(build, CancellationToken.None), string.Join("; ", messages.Select(message => message.Text)));

        foreach (var file in FormsFiles.Append("libdraw.dll"))
        {
            Assert.IsFalse(fileSystem.File.Exists(Path.Combine(Output, file)), file);
        }

        Assert.IsTrue(fileSystem.File.Exists(Path.Combine(Output, "RDCore.Runtime.Support.dll")));
        Assert.IsTrue(fileSystem.File.Exists(Path.Combine(Output, "fr", "RDCore.Runtime.Support.resources.dll")));
        Assert.DoesNotContain("Draw.NativeAssets", fileSystem.File.ReadAllText(Path.Combine(Output, "THIRD-PARTY-NOTICES.txt")));
    }

    [TestMethod]
    public async Task TheBuiltAssembly_RunsTheProgram_ItsProceduresTheCodeTheyWereBuiltTo()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Program));
        var (command, messages) = Command(fileSystem);
        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Hello.dll"))));
            Assert.IsNotNull(assembly.EntryPoint, "the assembly is an executable one");
            Assert.AreEqual("Main", assembly.EntryPoint.Name);

            var output = new StringWriter();
            var error = new StringWriter();
            var exit = await BuiltProgram.RunAsync(assembly, [], output, error, CancellationToken.None);

            Assert.AreEqual(0, exit, error.ToString());
            CollectionAssert.AreEqual(new[] { "42", "5050" }, output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).ToArray());
        }
        finally
        {
            context.Unload();
        }
    }

    // a number is written by the regional settings the workspace is configured with, in the program built of it as in rdc run.
    [TestMethod]
    public async Task TheBuiltProgram_WritesNumbersByTheRegionalSettingsItWasBuiltWith()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Module("Program", "Public Sub Main()", "    Debug.Print CStr(1.5)", "End Sub")));
        var configured = RDCore.SDK.Runtime.RegionalSettings.Default with { DecimalSymbol = ",", DigitGroupingSymbol = " " };
        Assert.AreNotEqual(RDCore.SDK.Runtime.RegionalSettings.Default.DecimalSymbol, configured.DecimalSymbol);
        var regional = RuntimeEnvironmentProfile.Default with { RegionalSettings = configured };
        var (command, messages) = Command(fileSystem, environment: regional);
        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Regional", "--output", Output], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Regional.dll"))));
            var output = new StringWriter();
            var error = new StringWriter();

            var exit = await BuiltProgram.RunAsync(assembly, [], output, error, CancellationToken.None);

            Assert.AreEqual(0, exit, error.ToString());
            Assert.AreEqual($"1{configured.DecimalSymbol}5", output.ToString().Trim());
        }
        finally
        {
            context.Unload();
        }
    }

    // a Declare call is refused (error 70) where the policy the program was built with refuses library imports, or where the platform settings file of the
    // folder it runs in does, by its policy or by its switch: the stricter of the two, which neither loosens. A folder with no such file leaves the build's policy as it is. A rule of the
    // folder's for the library or its entry point decides as the platform's own does; one the policy finds wrong is written to the program's error output,
    // once, and the rest of the policy decides.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(null, null, false, null, DisplayName = "built allowing, no settings file")]
    [DataRow(null, """ "ExecutionPolicy": { "LibraryImports": { "Mode": "Block" } } """, true, null, DisplayName = "built allowing, the folder blocking")]
    [DataRow(null, """ "AllowDllImports": false """, true, null, DisplayName = "built allowing, the folder's AllowDllImports off")]
    [DataRow("Block", null, true, null, DisplayName = "built blocking, no settings file")]
    [DataRow("Block", """ "ExecutionPolicy": { "LibraryImports": { "Mode": "Allow", "Audit": "All" } } """, true, null,
        DisplayName = "built blocking, the folder allowing and recording")]
    [DataRow(null, """ "ExecutionPolicy": { "LibraryImports": { "Rules": { "no-such-library-quack!GetQuack": { "Mode": "Block" } } } } """, true, null,
        DisplayName = "built allowing, the folder blocking the entry point")]
    [DataRow(null, """ "ExecutionPolicy": { "LibraryImports": { "Mode": "Block", "Rules": { "no-such-library-quack": { "Mode": "Allow" } } } } """, true,
        "'no-such-library-quack' of LibraryImports",
        DisplayName = "built allowing, the folder blocking, its rule for the library less strict")]
    public async Task TheBuiltProgram_RunsUnderTheStricterOfItsBuildsPolicy_AndThePolicyOfItsFolder(
        string? built, string? deployed, bool refused, string? wrong)
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Module("Program",
            "Private Declare PtrSafe Function GetQuack Lib \"no-such-library-quack\" () As Long",
            "Public Sub Main()",
            "    On Error Resume Next",
            "    Dim n As Long",
            "    n = GetQuack()",
            "    Debug.Print Err.Number = 70",
            "End Sub")));
        var policy = built is null ? ExecutionPolicy.Default : ExecutionPolicy.Default with { LibraryImports = new(Enum.Parse<ExecutionPolicyMode>(built)) };
        var (command, messages) = Command(fileSystem, environment: RuntimeEnvironmentProfile.Default with { Policy = policy });
        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Policed", "--output", Output], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        // the platform settings file of the folder the program runs in, on the disk: the configuration reads it there.
        var folder = Directory.CreateTempSubdirectory("rdcore-built-policy-").FullName;
        var settings = Path.Combine(folder, "platform-settings.json");
        if (deployed is not null)
        {
            File.WriteAllText(settings, $$"""{ "Configuration": { "Environment": { {{deployed}} } } }""");
        }

        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Policed.dll"))));
            var output = new StringWriter();
            var error = new StringWriter();

            var exit = await BuiltProgram.RunAsync(assembly, [], output, error, CancellationToken.None, settings: settings);

            Assert.AreEqual(0, exit, error.ToString());
            Assert.AreEqual(refused ? "True" : "False", output.ToString().Trim());
            var written = error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.HasCount(wrong is null ? 0 : 1, written, error.ToString());
            if (wrong is not null)
            {
                Assert.Contains(wrong, written[0]);
            }
        }
        finally
        {
            context.Unload();
            Directory.Delete(folder, recursive: true);
        }
    }

    // a settings file of the folder that can't be used: the program doesn't run, and says which file on its error stream.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("{ \"Configuration\": ", DisplayName = "not JSON")]
    [DataRow("""{ "Configuration": { "Environment": { "ExecutionPolicy": { "LibraryImports": { "Rules": { "kernel32": { "Mod": "Block" } } } } } } }""",
        DisplayName = "a field a rule doesn't have")]
    public async Task TheBuiltProgram_WhoseFoldersSettingsFileIsRefused_DoesNotRun(string content)
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Module("Program", "Public Sub Main()", "    Debug.Print \"ran\"", "End Sub")));
        var (command, messages) = Command(fileSystem);
        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Refused", "--output", Output], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        var folder = Directory.CreateTempSubdirectory("rdcore-built-refused-").FullName;
        var settings = Path.Combine(folder, "platform-settings.json");
        File.WriteAllText(settings, content);
        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Refused.dll"))));
            var output = new StringWriter();
            var error = new StringWriter();

            var exit = await BuiltProgram.RunAsync(assembly, [], output, error, CancellationToken.None, settings: settings);

            Assert.AreEqual(2, exit, error.ToString());
            Assert.AreEqual(string.Empty, output.ToString());
            Assert.Contains(settings, error.ToString());
        }
        finally
        {
            context.Unload();
            Directory.Delete(folder, recursive: true);
        }
    }

    // what a built program is told of a trusted library it keeps in the external host goes to its error stream: what it prints, which a script may read,
    // is its own.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheBuiltProgram_IsToldOfATrustedLibraryItKeepsInTheExternalHost_OnItsErrorStream()
    {
        CompiledExecutionTests.RequirePayloads();
        var library = OperatingSystem.IsWindows() ? "ucrtbase" : OperatingSystem.IsMacOS() ? "libc.dylib" : "libc.so.6";
        var entryPoint = OperatingSystem.IsWindows() ? "_getpid" : "getpid";
        var fileSystem = Files(("Program.bas", Module("Program",
            $"Private Declare PtrSafe Function ProcessId Lib \"{library}\" Alias \"{entryPoint}\" () As Long",
            "Public Sub Main()",
            "    Debug.Print ProcessId",
            "End Sub",
            "Private Sub NeverCalled()",
            "    Dim x As Long",
            "    Debug.Print VarPtr(x)",
            "End Sub")));
        var policy = new SdkExecutionPolicyOptions { LibraryImports = new() { TrustedLibraries = [library] } }.ToPolicy();
        var (command, messages) = Command(fileSystem, environment: RuntimeEnvironmentProfile.Default with { Policy = policy });
        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Told", "--output", Output], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        var folder = Directory.CreateTempSubdirectory("rdcore-built-notice-").FullName;
        var settings = Path.Combine(folder, "platform-settings.json");
        File.WriteAllText(settings, $$"""
            { "Configuration": { "Environment": { "ExecutionPolicy": { "LibraryImports": { "TrustedLibraries": [ "{{library}}" ] } } } } }
            """);
        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Told.dll"))));
            var output = new StringWriter();
            var error = new StringWriter();

            var exit = await BuiltProgram.RunAsync(assembly, [], output, error, CancellationToken.None, settings: settings);

            Assert.AreEqual(0, exit, error.ToString());
            Assert.IsTrue(int.TryParse(output.ToString().Trim(), out _), $"the output is the program's alone: {output}");
            StringAssert.Contains(error.ToString(), library);
            StringAssert.Contains(error.ToString(), "VarPtr");
        }
        finally
        {
            context.Unload();
            Directory.Delete(folder, recursive: true);
        }
    }

    // a program built before its policy was recorded runs under what its image says of library imports and automation, as it did, and under nothing else; a
    // program built since records its policy alone.
    [TestMethod]
    public void AProgramsImage_RecordsTheBuildsPolicy_AndOneBuiltBeforeItWasRecorded_RunsUnderItsSwitches()
    {
        var policy = ExecutionPolicy.Default with { ProcessLaunch = new(ExecutionPolicyMode.Halt, ExecutionAuditLevel.All) };
        var json = RDCore.SDK.Platform.Protocol.PlatformJson.Serialize(BuiltEnvironment.Of(RuntimeEnvironmentProfile.Default with { Policy = policy }));
        var recorded = RDCore.SDK.Platform.Protocol.PlatformJson.Deserialize<BuiltEnvironment>(json);
        Assert.AreEqual(policy, recorded.BuildPolicy);
        Assert.IsNull(recorded.AllowDllImports);
        Assert.IsNull(recorded.AllowAutomation);

        var older = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        older.Remove(nameof(BuiltEnvironment.Policy));
        older[nameof(BuiltEnvironment.AllowDllImports)] = false;
        older[nameof(BuiltEnvironment.AllowAutomation)] = true;
        var switched = RDCore.SDK.Platform.Protocol.PlatformJson.Deserialize<BuiltEnvironment>(older.ToJsonString()).BuildPolicy;
        Assert.AreEqual(ExecutionPolicy.Default with { LibraryImports = new(ExecutionPolicyMode.Block) }, switched);
    }

    // RD-VBAL §2.2.3.2: the built program runs what rdc run runs, the code of the project the project references with it, from the definitions it replays.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheBuiltProgramOfAProjectThatReferencesAProject_RunsTheReferencedProjectsCode()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files();
        ReferencedProjectRunTests.WriteNavalWorkspace(fileSystem, Root);
        var (command, messages) = Command(fileSystem);
        Assert.AreEqual(0, await command.ExecuteAsync([Path.Combine(Root, "NavalConsole"), "--name", "Naval", "--output", Output], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Naval.dll"))));
            var output = new StringWriter();
            var error = new StringWriter();

            var exit = await BuiltProgram.RunAsync(assembly, [], output, error, CancellationToken.None);

            Assert.AreEqual(0, exit, error.ToString());
            CollectionAssert.AreEqual(ReferencedProjectRunTests.Printed,
                output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).ToArray());
        }
        finally
        {
            context.Unload();
        }
    }

    // MS-VBAL §4.1: the built program binds the code of the project it references against that project's own references, as rdc run does: the program's
    // folder holds the descriptions of the libraries only that project references, and the program's session is composed with them.
    [TestMethod]
    public async Task TheBuiltProgramOfAProjectThatReferencesAProject_BindsItsCodeAgainstThatProjectsOwnReferences()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = ProjectOwnReferenceTests.Workspace(Root, fileSystem: Files());

        var (exit, output, error) = await BuildAndRunFromAsync(
            fileSystem, ProjectOwnReferenceTests.Libraries, Path.Combine(Root, "NavalConsole"), Output, "Naval", "--output", Output);

        Assert.AreEqual(0, exit, error);
        CollectionAssert.AreEqual(ProjectOwnReferenceTests.Printed, output, string.Join("|", output));
    }

    // a Stop between two lines it prints, each a call that compiled code runs.
    private static readonly string Stops = Module("Program",
        "Public Sub Main()",
        "    Debug.Print Twice(21)",
        "    Stop",
        "    Debug.Print Total(100)",
        "End Sub",
        "Private Function Twice(ByVal N As Long) As Long",
        "    Twice = N * 2",
        "End Function",
        "Private Function Total(ByVal Count As Long) As Double",
        "    Dim I As Long",
        "    For I = 1 To Count",
        "        Total = Total + I",
        "    Next",
        "End Function");

    // the workspace built with args, then its assembly run: the exit code, what the program printed, and what it said on standard error.
    private static Task<(int Exit, string[] Output, string Error)> BuildAndRunAsync(MockFileSystem fileSystem, string folder, params string[] args)
        => BuildAndRunAsync(fileSystem, null, folder, args);

    private static Task<(int Exit, string[] Output, string Error)> BuildAndRunAsync(MockFileSystem fileSystem,
        RDCore.SDK.Runtime.Libraries.ILibrarySource? libraries, string folder, params string[] args)
        => BuildAndRunNamedAsync(fileSystem, libraries, folder, "Hello", args);

    // the program built under name: its executable is name in the test's folder.
    private static Task<(int Exit, string[] Output, string Error)> BuildAndRunNamedAsync(MockFileSystem fileSystem,
        RDCore.SDK.Runtime.Libraries.ILibrarySource? libraries, string folder, string name, params string[] args)
        => BuildAndRunFromAsync(fileSystem, libraries, Root, folder, name, args);

    // the program rdc build makes of from, the workspace's folder or a module file, built under name.
    private static Task<(int Exit, string[] Output, string Error)> BuildAndRunFromAsync(MockFileSystem fileSystem,
        RDCore.SDK.Runtime.Libraries.ILibrarySource? libraries, string from, string folder, string name, params string[] args)
        => BuildAndRunInAsync(fileSystem, libraries, null, from, folder, name, args);

    // a workspace that allows blocks in a module file: its options, and its program built and run.
    private static readonly IOptions<SdkAppOptions> BlocksAllowed = Options.Create(new SdkAppOptions { Workspace = FileLevelStatementsOn.Options() });

    private static Task<(int Exit, string[] Output, string Error)> BuildAndRunWithBlocksAsync(MockFileSystem fileSystem, string folder)
        => BuildAndRunInAsync(fileSystem, null, BlocksAllowed, Root, folder, "Hello", []);

    private static async Task<(int Exit, string[] Output, string Error)> BuildAndRunInAsync(MockFileSystem fileSystem,
        RDCore.SDK.Runtime.Libraries.ILibrarySource? libraries, IOptions<SdkAppOptions>? workspace, string from, string folder, string name, string[] args)
    {
        var (command, messages) = Command(fileSystem, libraries: libraries, workspace: workspace);
        Assert.AreEqual(0, await command.ExecuteAsync([from, "--name", name, .. args], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(folder, $"{name}.dll"))));
            var output = new StringWriter();
            var error = new StringWriter();
            // the libraries the program reads from its own folder: the one it was built to, and not the folder the test runs it from.
            var own = new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, Path.Combine(folder, BuiltProgram.LibrariesFolder));
            var exit = await BuiltProgram.RunAsync(assembly, [], output, error, CancellationToken.None, libraries: own);
            return (exit, output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).ToArray(),
                error.ToString());
        }
        finally
        {
            context.Unload();
        }
    }

    // the workspace is no folder of the disk the program runs on: what its build read of each module is the program's, and its sources are not read again.
    [TestMethod]
    public async Task TheBuiltProgram_RunsWhereItsWorkspaceIsNot_ItsClassModuleAClass()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(
            ("Program.bas", Module("Program",
                "Public Sub Main()",
                "    Dim C As New Counter",
                "    C.Add 2",
                "    C.Add 3",
                "    Debug.Print C.Total",
                "End Sub")),
            ("Counter.cls", ModuleWorkspace.ClassModule("Counter", "Option Explicit",
                "Public Total As Long",
                "Public Sub Add(ByVal N As Long)",
                "    Total = Total + N",
                "End Sub")));
        Assert.IsFalse(Directory.Exists(Root), "the workspace is not on the disk");

        var run = await BuildAndRunAsync(fileSystem, Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime));

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "5" }, run.Output);
    }

    // compiled code of the saved program adds to a Collection and removes from it.
    [TestMethod]
    public async Task TheBuiltProgram_AddsToACollection_AndRemovesFromIt()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(
            ("Program.bas", Module("Program",
                "Public Sub Main()",
                "    Dim C As Collection, I As Long, S As String",
                "    Set C = New Collection",
                "    For I = 1 To 12",
                "        S = \"k\" & I",
                "        C.Add I, S",
                "    Next",
                "    C.Add C, , 1",
                "    C.Remove 1",
                "    C.Remove \"K2\"",
                "    Debug.Print C.Count & \" \" & C(\"K12\") & \" \" & C(2)",
                "End Sub")));

        var run = await BuildAndRunAsync(fileSystem, Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime));

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "11 12 3" }, run.Output);
    }

    // a script of a project builds into a program of the project that starts at that script: the other script's code does not run, its procedures are
    // there to call.
    [TestMethod]
    [DataRow("Backup.vbs", "backup", "undone", DisplayName = "the first script of the project")]
    [DataRow("Restore.vbs", "restore", "saved", DisplayName = "the second script of the project")]
    public async Task TheBuiltProgramOfAScriptOfAProject_StartsAtThatScript(string file, string first, string second)
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(
            ("Backup.vbs", "Debug.Print \"backup\"\r\nUndo\r\nSub Save()\r\nDebug.Print \"saved\"\r\nEnd Sub\r\n"),
            ("Restore.vbs", "Debug.Print \"restore\"\r\nSave\r\nSub Undo()\r\nDebug.Print \"undone\"\r\nEnd Sub\r\n"));
        fileSystem.File.WriteAllText(Path.Combine(Root, ".rdproj"), """
            { "Version": "0.1.0", "ProjectInfo": { "Name": "Tools", "Modules": [ { "RelativeUri": "Backup.vbs" }, { "RelativeUri": "Restore.vbs" } ] } }
            """);
        var shipped = RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform;

        var built = await BuildAndRunFromAsync(
            fileSystem, shipped, Path.Combine(Root, file), Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime), "Tools");

        Assert.AreEqual(0, built.Exit, built.Error);
        CollectionAssert.AreEqual(new[] { first, second }, built.Output, built.Error);
    }

    // the workspace is no folder of the disk the program runs on: a script's Class and Module blocks are modules of the program its build makes, each read
    // from the file as the build read it, and the program prints what rdc run prints.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheBuiltProgramOfAScript_RunsWhereItsWorkspaceIsNot_ItsBlocksAClassAndAModule()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Bank.vbs", string.Join("\r\n",
            "Set first = New Account", "first.Deposit Helpers.Twice(20)", "Debug.Print first.Balance",
            "Class Account", "Private total", "Public Sub Deposit(amount)", "total = total + amount", "End Sub",
            "Public Property Get Balance()", "Balance = total", "End Property", "End Class",
            "Module Helpers", "Public Function Twice(value)", "Twice = value * 2", "End Function", "End Module") + "\r\n"));
        fileSystem.File.WriteAllText(Path.Combine(Root, ".rdproj"), """
            { "Version": "0.1.0", "ProjectInfo": { "Name": "Bank", "Modules": [ { "RelativeUri": "Bank.vbs" } ] } }
            """);
        var shipped = RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform;
        Assert.IsFalse(Directory.Exists(Root), "the workspace is not on the disk");
        var run = await RunAsync(fileSystem, shipped, Root);
        Assert.AreEqual(0, run.Exit, run.Error);

        var built = await BuildAndRunAsync(fileSystem, shipped, Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime));

        Assert.AreEqual(0, built.Exit, built.Error);
        CollectionAssert.AreEqual(new[] { "40" }, built.Output, built.Error);
        CollectionAssert.AreEqual(run.Output, built.Output, built.Error);
    }

    // the workspace is not a folder on the disk the program runs on: the libraries its project references are in the program's folder, each with the
    // libraries it depends on, and a library's constant has the same value in the program as in rdc run - no object of the library is created, so no COM
    // library is asked for.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheBuiltProgram_RunsWhereItsWorkspaceIsNot_ItsReferencedLibrariesInItsOwnFolder()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Module("Program", "Public Sub Main()", "    Debug.Print MSForms.fmMousePointerCustom", "End Sub")));
        fileSystem.File.WriteAllText(Path.Combine(Root, ".rdproj"), """
            { "Version": "0.1.0", "ProjectInfo": { "Name": "LibraryProbe", "Modules": [ { "RelativeUri": "Program.bas" } ],
              "References": [ { "Name": "MSForms" } ] } }
            """);
        var shipped = RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform;
        Assert.IsFalse(Directory.Exists(Root), "the workspace is not on the disk");
        var run = await RunAsync(fileSystem, shipped, Root);
        Assert.AreEqual(0, run.Exit, run.Error);

        var built = await BuildAndRunAsync(fileSystem, shipped, Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime));

        Assert.AreEqual(0, built.Exit, built.Error);
        CollectionAssert.AreEqual(new[] { "99" }, built.Output, built.Error);
        CollectionAssert.AreEqual(run.Output, built.Output, built.Error);
        var symbols = Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime, BuiltProgram.LibrariesFolder);
        CollectionAssert.IsSubsetOf(new[] { "MSForms.json", "stdole.json" },
            fileSystem.Directory.GetFiles(symbols).Select(Path.GetFileName).ToArray(), "the program's folder holds the libraries its project references, and theirs");
    }

    // a project that references the library of an extension of the platform: the build copies the extension's folder, as it is, into the program's
    // Extensions folder, and names the extension and its library in the program, which calls the library's provider. A program that finds the library
    // missing is refused, naming it.
    [TestMethod]
    public async Task TheBuiltProgram_CallsTheLibraryOfAnExtension_WhoseFolderItsBuildCopied()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Module("Program", "Public Sub Main()", "    Debug.Print Probe.SameText(\"duck\", \"duck\")", "End Sub")));
        fileSystem.File.WriteAllText(Path.Combine(Root, ".rdproj"), $$"""
            { "Version": "1.3", "ProjectInfo": { "Name": "Hello", "Modules": [ { "RelativeUri": "Program.bas" } ],
              "References": [ { "Name": "{{ProbeLibrary.Name}}" } ] } }
            """);
        var extensions = ProbeLibrary.Installed();
        var title = extensions.Factories.Single().Extension;
        var installed = Path.Combine(Platform, "Extensions");
        string[] files = ["extension.manifest.json", "Probe.json", Path.Combine("fr", "Probes.resources.dll")];
        foreach (var file in files)
        {
            fileSystem.AddFile(Path.Combine(installed, title, file), new MockFileData($"the extension's {file}"));
        }

        var platform = Substitute.For<RDCore.SDK.Platform.IPlatformEnvironment>();
        platform.Resolve(Arg.Any<string>()).Returns(installed);
        var libraries = new RDCore.SDK.Runtime.Libraries.CompositeLibrarySource(
            new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, string.Empty), extensions);
        var (command, messages) = Command(fileSystem, libraries: libraries, extensions: extensions, platform: platform);

        Assert.AreEqual(0, await command.ExecuteAsync([Root], CancellationToken.None), string.Join("; ", messages.Select(message => message.Text)));

        var folder = Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime);
        foreach (var file in files)
        {
            Assert.AreEqual($"the extension's {file}", fileSystem.File.ReadAllText(Path.Combine(folder, "Extensions", title, file)), file);
        }

        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(folder, "Hello.dll"))));
            var image = BuiltProgram.ImageOf(assembly);
            CollectionAssert.AreEqual(new[] { title }, image.Extensions.ToArray());
            CollectionAssert.AreEqual(new[] { ProbeLibrary.Name }, image.ExtensionLibraries.ToArray());

            var own = new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, Path.Combine(folder, BuiltProgram.LibrariesFolder));
            var output = new StringWriter();
            var error = new StringWriter();
            var exit = await BuiltProgram.RunAsync(assembly, [], output, error, CancellationToken.None, libraries: own,
                extensions: extensions.Factories);
            Assert.AreEqual(0, exit, error.ToString());
            Assert.AreEqual("True", output.ToString().Trim(), error.ToString());

            var missing = new StringWriter();
            Assert.AreEqual(ProgramRunner.Refused, await BuiltProgram.RunAsync(assembly, [], new StringWriter(), missing, CancellationToken.None,
                libraries: own, extensions: []));
            StringAssert.Contains(missing.ToString(), $"'{ProbeLibrary.Name}'");
        }
        finally
        {
            context.Unload();
        }
    }

    // a Release build is written to its own folder, and its program ends at a Stop, as an End ends it: Debug.Print is kept.
    [TestMethod]
    public async Task AReleaseBuild_IsWrittenToItsOwnFolder_AndItsProgramEndsAtAStop()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Stops));

        var run = await BuildAndRunAsync(fileSystem, Path.Combine(Root, "bin", "Release", AppHost.CurrentRuntime), "-c", "Release");

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "42" }, run.Output);
        Assert.AreEqual(string.Empty, run.Error);
    }

    // a LongPtr field of a class's record, behind its Property Get and Let (the shape of a weak reference's Address): compiled by the build,
    // in either configuration, and run.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Debug")]
    [DataRow("Release")]
    public async Task ALongPtrFieldBehindItsProperties_IsBuiltCompiled_AndRuns(string configuration)
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(
            ("Program.bas", Module("Program",
                "Public Sub Main()",
                "    Dim R As New Reference",
                "    R.Address = 4096",
                "    R.Address = R.Address + 8",
                "    Debug.Print R.Address; R.Size()",
                "End Sub")),
            ("Reference.cls", ModuleWorkspace.ClassModule("Reference", "Option Explicit",
                "Private Type TReference", "    Address As LongPtr", "End Type",
                "Private this As TReference",
                "Public Property Get Address() As LongPtr",
                "    Address = this.Address",
                "End Property",
                "Public Property Let Address(ByVal value As LongPtr)",
                "    this.Address = value",
                "End Property",
                "Public Function Size() As Long",
                "    Size = LenB(this.Address)",
                "End Function")));

        var run = await BuildAndRunAsync(fileSystem, Path.Combine(Root, "bin", configuration, AppHost.CurrentRuntime), "-c", configuration);

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { $"4104  {(Environment.Is64BitProcess ? 8 : 4)}" }, run.Output);

        var runner = new BenchRunner(RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
            new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, string.Empty));
        var workspace = await ProgramWorkspace.LoadAsync(fileSystem, TestProjectFileLoader.Of(fileSystem), Root, CancellationToken.None);
        var built = await runner.BuildAsync(workspace, new ProgramAssemblyBuilder(new System.Reflection.AssemblyName("Hello")),
            runner.Environment with { Configuration = Enum.Parse<RDCore.SDK.Runtime.Abstract.Execution.VBBuildConfiguration>(configuration) },
            CancellationToken.None);
        using (built.Provider)
        {
            var address = built.Procedures.Where(procedure => procedure.Module == "Reference" && procedure.Compilation.Procedure.Name == "Address").ToList();
            Assert.HasCount(2, address, "the Property Get and the Property Let");
            Assert.IsTrue(address.TrueForAll(procedure => procedure.Compilation.IsCompiled), string.Join("; ", address.Select(procedure => procedure.Compilation)));
        }
    }

    // a debug build has a debugger to stop for: with none attached, its program is interrupted there, and the run fails.
    [TestMethod]
    public async Task ADebugBuild_IsWrittenToItsOwnFolder_AndItsProgramIsInterruptedAtAStop()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Stops));

        var run = await BuildAndRunAsync(fileSystem, Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime));

        Assert.AreEqual(ProgramRunner.Failed, run.Exit);
        CollectionAssert.AreEqual(new[] { "42" }, run.Output);
        Assert.Contains("Interrupted", run.Error);
    }

    [TestMethod]
    public async Task Run_OfAProgramThatEnds_ExitsWith0()
    {
        var fileSystem = Files(("Program.bas", Module("Program",
            "Public Sub Main()",
            "    Debug.Print \"before\"",
            "    End",
            "    Debug.Print \"after\"",
            "End Sub")));

        var run = await RunAsync(fileSystem, Root);

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "before" }, run.Output);
        Assert.AreEqual(string.Empty, run.Error);
    }

    [TestMethod]
    public async Task Run_InRelease_EndsTheProgramAtAStop()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Stops));

        var run = await RunAsync(fileSystem, "-c", "Release", Root);

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "42" }, run.Output);
    }

    [TestMethod]
    public async Task TheDebuggingInformation_MapsTheCodeOfAProcedure_ToTheLinesOfItsModule()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Program));
        var (command, _) = Command(fileSystem);
        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output], CancellationToken.None));

        using var provider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Hello.pdb"))));
        var pdb = provider.GetMetadataReader();
        var document = pdb.GetDocument(Assert.ContainsSingle(pdb.Documents));
        Assert.AreEqual(Path.Combine(Root, "Program.bas"), pdb.GetString(document.Name));
        Assert.AreEqual(ProgramAssemblyBuilder.Language, pdb.GetGuid(document.Language));
        CollectionAssert.AreEqual(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Program)), pdb.GetBlobBytes(document.Hash));

        // the line of "Twice = N * 2", one-based, is among the lines the code of the procedures is mapped to.
        var lines = pdb.MethodDebugInformation.SelectMany(handle => pdb.GetMethodDebugInformation(handle).GetSequencePoints())
            .Where(point => !point.IsHidden).Select(point => point.StartLine).ToHashSet();
        var twice = Program.Split("\r\n").ToList().IndexOf("    Twice = N * 2") + 1;
        Assert.Contains(twice, lines);

        using var pe = new PEReader(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Hello.dll"))));
        var codeView = pe.ReadDebugDirectory().Single(entry => entry.Type == DebugDirectoryEntryType.CodeView);
        Assert.AreEqual("Hello.pdb", pe.ReadCodeViewDebugDirectoryData(codeView).Path);
    }

    [TestMethod]
    public async Task WithNoApplicationHostForThePlatform_TheProgramIsWrittenWithoutAnExecutable_AndSaysHowToRunIt()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Program));
        var (command, messages) = Command(fileSystem, hasHost: false);

        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output, "--runtime", "linux-x64"], CancellationToken.None));

        Assert.IsTrue(fileSystem.File.Exists(Path.Combine(Output, "Hello.dll")));
        Assert.IsFalse(fileSystem.File.Exists(Path.Combine(Output, "Hello")));
        Assert.Contains(message => message.Kind == MessageKind.Warning && message.Text.Contains("dotnet Hello.dll", StringComparison.Ordinal), messages);
    }

    [TestMethod]
    public async Task AWorkspaceWithoutSubMain_IsNotBuilt()
    {
        var fileSystem = Files(("Program.bas", Module("Program", "Public Sub NotMain()", "End Sub")));
        var (command, messages) = Command(fileSystem);

        Assert.AreEqual(1, await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output], CancellationToken.None));

        Assert.Contains(message => message.Kind == MessageKind.Error, messages);
        Assert.IsFalse(fileSystem.File.Exists(Path.Combine(Output, "Hello.dll")));
    }

    // ---- rdc run ----

    private static Task<(int Exit, string[] Output, string Error)> RunAsync(MockFileSystem fileSystem, params string[] args)
        => RunAsync(fileSystem, new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, string.Empty), new ScriptedKeys(interactive: false), args);

    private static Task<(int Exit, string[] Output, string Error)> RunAsync(
        MockFileSystem fileSystem, RDCore.SDK.Runtime.Libraries.ILibrarySource libraries, params string[] args)
        => RunAsync(fileSystem, libraries, new ScriptedKeys(interactive: false), args);

    private static Task<(int Exit, string[] Output, string Error)> RunAsync(MockFileSystem fileSystem, ScriptedKeys keys, params string[] args)
        => RunAsync(fileSystem, new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, string.Empty), keys, args);

    private static Task<(int Exit, string[] Output, string Error)> RunAsync(MockFileSystem fileSystem, ScriptedKeys keys, AppOptions settings, params string[] args)
        => RunAsync(fileSystem, new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, string.Empty), keys, settings, args);

    private static Task<(int Exit, string[] Output, string Error)> RunAsync(
        MockFileSystem fileSystem, RDCore.SDK.Runtime.Libraries.ILibrarySource libraries, ScriptedKeys keys, params string[] args)
        => RunAsync(fileSystem, libraries, keys, new AppOptions(), args);

    // the console's keys are the test's: a script piped to rdc, which the dialogs read a line at a time.
    private static Task<(int Exit, string[] Output, string Error)> RunAsync(
        MockFileSystem fileSystem, RDCore.SDK.Runtime.Libraries.ILibrarySource libraries, ScriptedKeys keys, AppOptions settings, params string[] args)
        => RunInAsync(fileSystem, libraries, keys, settings, null, args);

    // rdc run in a workspace that allows blocks in a module file.
    private static Task<(int Exit, string[] Output, string Error)> RunWithBlocksAsync(MockFileSystem fileSystem, params string[] args)
        => RunInAsync(fileSystem, new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, string.Empty), new ScriptedKeys(interactive: false),
            new AppOptions(), BlocksAllowed, args);

    private static async Task<(int Exit, string[] Output, string Error)> RunInAsync(MockFileSystem fileSystem,
        RDCore.SDK.Runtime.Libraries.ILibrarySource libraries, ScriptedKeys keys, AppOptions settings, IOptions<SdkAppOptions>? workspace, string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var runner = new BenchRunner(
            RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance, libraries, workspace);
        var command = new RunCommand(fileSystem, TestProjectFileLoader.Of(fileSystem), runner, Substitute.For<IErrorDetailsRecorder>(), output, error, keys,
            Options.Create(settings));
        var exit = await command.ExecuteAsync(args, CancellationToken.None);
        return (exit, output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).ToArray(), error.ToString());
    }

    // a project that references Microsoft Forms, with a UserForm and a program that names the form's members without reaching the form: what the form's
    // designer declares is read as the language server reads it, the companion file with it.
    private static async Task<(int Exit, string[] Output, string Error)> RunWithUserFormAsync(string form, string frm, byte[]? frx, string uses)
    {
        var fileSystem = Files(
            ("Program.bas", Module("Program", "Public Sub Main()", $"    If False Then {uses}", "    Debug.Print \"ran\"", "End Sub")),
            ($"{form}.frm", frm));
        if (frx is not null)
        {
            fileSystem.File.WriteAllBytes(Path.Combine(Root, $"{form}.frx"), frx);
        }

        fileSystem.File.WriteAllText(Path.Combine(Root, ".rdproj"), $$"""
            { "Version": "0.1.0", "ProjectInfo": { "Name": "FormProbe", "Modules": [ { "RelativeUri": "Program.bas" }, { "RelativeUri": "{{form}}.frm" } ],
              "References": [ { "Name": "MSForms" } ] } }
            """);
        var shipped = RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform;
        return await RunAsync(fileSystem, shipped, Root);
    }

    // a program that names a class of the VB library, which a Visual Basic 6.0 project has and an RD-VBA one does not, in a project imported from sourceProject.
    private static async Task<(int Exit, string[] Output, string Error)> RunImportedAsync(string? sourceProject)
    {
        var fileSystem = Files(("Program.bas", Module("Program", "Public Sub Main()", "    Dim t As VB.Timer", "    Debug.Print \"ran\"", "End Sub")));
        var source = sourceProject is null ? string.Empty : $", \"SourceProject\": \"{sourceProject}\"";
        fileSystem.File.WriteAllText(Path.Combine(Root, ".rdproj"), $$"""
            { "Version": "0.1.0", "ProjectInfo": { "Name": "Probe", "Modules": [ { "RelativeUri": "Program.bas" } ]{{source}} } }
            """);
        var shipped = RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform;
        return await RunAsync(fileSystem, shipped, Root);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task Run_OfAProjectImportedFromAVbp_RunsItAsVisualBasic6()
    {
        var (exit, output, error) = await RunImportedAsync("Probe.vbp");

        Assert.AreEqual(0, exit, error);
        CollectionAssert.AreEqual(new[] { "ran" }, output, error);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheBuiltProgram_OfAProjectImportedFromAVbp_RunsAsVisualBasic6()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Module("Program", "Public Sub Main()", "    Dim t As VB.Timer", "    Debug.Print \"ran\"", "End Sub")));
        fileSystem.File.WriteAllText(Path.Combine(Root, ".rdproj"), """
            { "Version": "0.1.0", "ProjectInfo": { "Name": "Probe", "Modules": [ { "RelativeUri": "Program.bas" } ], "SourceProject": "Probe.vbp" } }
            """);
        var shipped = RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform;

        var built = await BuildAndRunAsync(fileSystem, shipped, Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime));

        Assert.AreEqual(0, built.Exit, built.Error);
        CollectionAssert.AreEqual(new[] { "ran" }, built.Output, built.Error);
    }

    // the unit of VB.Screen is in the project the program was built of, which it has with it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Pixels", "1")]
    [DataRow("Twips", "15")]
    public async Task TheBuiltProgram_ReadsTheScreenInTheUnitOfItsProject(string unit, string twipsPerPixel)
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Module("Program", "Public Sub Main()", "    Debug.Print Screen.TwipsPerPixelX", "End Sub")),
            ("Form2.rdform", "Attribute VB_Name = \"Form2\"\r\n"),
            ("Form2.xaml", "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form2\" Caption=\"Ported\" />\n"));
        fileSystem.File.WriteAllText(Path.Combine(Root, ".rdproj"), $$"""
            { "Version": "1.5", "ProjectInfo": { "Name": "Probe", "SourceProject": "Probe.vbp", "ScreenUnit": "{{unit}}",
                "Modules": [ { "RelativeUri": "Program.bas" }, { "RelativeUri": "Form2.rdform" } ] } }
            """);
        var shipped = RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform;

        var built = await BuildAndRunAsync(fileSystem, shipped, Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime));

        Assert.AreEqual(0, built.Exit, built.Error);
        CollectionAssert.AreEqual(new[] { twipsPerPixel }, built.Output, built.Error);
    }

    // RDForms' Units is the platform's to compute: a program with no form calls it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheBuiltProgram_WithNoForm_ConvertsAnRDFormsUnit()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Module("Program", "Public Sub Main()", "    Debug.Print RDForms.Units.TwipsToPixels(150)", "End Sub")));
        fileSystem.File.WriteAllText(Path.Combine(Root, ".rdproj"), """
            { "Version": "0.1.0", "ProjectInfo": { "Name": "Probe", "Modules": [ { "RelativeUri": "Program.bas" } ], "References": [ { "Name": "RDForms" } ] } }
            """);
        var shipped = RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform;

        var built = await BuildAndRunAsync(fileSystem, shipped, Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime));

        Assert.AreEqual(0, built.Exit, built.Error);
        CollectionAssert.AreEqual(new[] { "10" }, built.Output, built.Error);
    }

    [TestMethod]
    [DataRow(null, DisplayName = "a project that was not imported")]
    [DataRow("Probe.xlsm", DisplayName = "a project imported from anything but a .vbp")]
    public async Task Run_OfAnyOtherProject_RunsItInTheLanguageOfTheSetting(string? sourceProject)
    {
        var (exit, _, error) = await RunImportedAsync(sourceProject);

        Assert.AreEqual(ProgramRunner.Refused, exit);
        StringAssert.Contains(error, "VB.Timer");
    }

    // a Visual Basic 6.0 program that prints where App says it is: its folder, the name of its executable, its title, and whether it already ran.
    private static MockFileSystem PrintsApp()
    {
        var fileSystem = Files(("Program.bas", Module("Program", "Public Sub Main()",
            "    Debug.Print App.Path", "    Debug.Print App.EXEName", "    Debug.Print App.Title", "    Debug.Print App.PrevInstance", "End Sub")));
        fileSystem.File.WriteAllText(Path.Combine(Root, ".rdproj"), """
            { "Version": "0.1.0", "ProjectInfo": { "Name": "Probe", "Modules": [ { "RelativeUri": "Program.bas" } ], "SourceProject": "Probe.vbp" } }
            """);
        return fileSystem;
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task Run_App_IsTheWorkspaceProject()
    {
        var shipped = RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform;

        var (exit, output, error) = await RunAsync(PrintsApp(), shipped, Root);

        Assert.AreEqual(0, exit, error);
        CollectionAssert.AreEqual(new[] { Root, "Probe", "Probe", "False" }, output, error);
    }

    // the program runs from the test's folder, which holds no executable of its name: it runs as its assembly does with dotnet, from that folder. Its name
    // is this test's own: another program of the same executable running is a previous instance (App.PrevInstance).
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheBuiltProgram_App_IsItsExecutable()
    {
        CompiledExecutionTests.RequirePayloads();
        var shipped = RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform;
        var name = $"Probe{Guid.NewGuid():N}";

        var built = await BuildAndRunNamedAsync(PrintsApp(), shipped, Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime), name);

        Assert.AreEqual(0, built.Exit, built.Error);
        CollectionAssert.AreEqual(new[] { Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), name, "Probe", "False" }, built.Output, built.Error);
    }

    [TestMethod]
    public void TheBuiltProgram_InstanceName_IsTheSameForOneExecutable_WithoutSeparators()
    {
        var executable = Path.Combine(Path.GetTempPath(), "Hello", "Hello.exe");

        var name = BuiltProgram.InstanceName(executable);

        Assert.AreEqual(name, BuiltProgram.InstanceName(Path.Combine(Path.GetTempPath(), "Hello", ".", "Hello.exe")));
        Assert.AreNotEqual(name, BuiltProgram.InstanceName(Path.Combine(Path.GetTempPath(), "Other", "Hello.exe")));
        Assert.AreEqual(-1, name.IndexOfAny(['/', '\\'], @"Local\".Length), name);
    }

    // the workspace is no folder of the disk the program runs on: the form's designer, its companion file with it, is what the build read, and the form the
    // program loads has the controls that file describes, as rdc run's has.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [Ignore("a UserForm's controls are native MSForms controls, which need the MSForms COM library registered on the machine; the row runs once RDForms hosts the form")]
    public async Task TheBuiltProgram_RunsWhereItsWorkspaceIsNot_ItsUserFormTheControlsItsCompanionFileDescribes()
    {
        CompiledExecutionTests.RequirePayloads();
        var (_, frm, _) = UnattendedRunTests.ExampleView(string.Empty);
        var fileSystem = Files(
            ("Program.bas", Module("Program", "Public Sub Main()", "    Debug.Print ExampleView.Controls.Count; ExampleView.AmountBox.Name", "    Unload ExampleView", "End Sub")),
            ("ExampleView.frm", frm));
        fileSystem.File.WriteAllBytes(Path.Combine(Root, "ExampleView.frx"), UnattendedRunTests.Fixture("ExampleView.frx"));
        fileSystem.File.WriteAllText(Path.Combine(Root, ".rdproj"), """
            { "Version": "0.1.0", "ProjectInfo": { "Name": "FormProbe", "Modules": [ { "RelativeUri": "Program.bas" }, { "RelativeUri": "ExampleView.frm" } ],
              "References": [ { "Name": "MSForms" } ] } }
            """);
        var shipped = RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform;
        Assert.IsFalse(Directory.Exists(Root), "the workspace is not on the disk");
        var run = await RunAsync(fileSystem, shipped, Root);
        Assert.AreEqual(0, run.Exit, run.Error);

        var built = await BuildAndRunAsync(fileSystem, shipped, Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime));

        Assert.AreEqual(0, built.Exit, built.Error);
        CollectionAssert.AreEqual(run.Output, built.Output, built.Error);
        var symbols = Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime, BuiltProgram.LibrariesFolder);
        CollectionAssert.IsSubsetOf(new[] { "MSForms.json", "stdole.json" },
            fileSystem.Directory.GetFiles(symbols).Select(Path.GetFileName).ToArray(), "the program's folder holds the libraries its project references");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task Run_OfAProjectWithAUserForm_WithNoCompanionFile_LoadsWhatItsDesignerDeclares()
    {
        var frm = string.Join("\r\n",
            "VERSION 5.00",
            "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Form1 ",
            "   Caption         =   \"Form1\"",
            "   ClientHeight    =   3000",
            "   ClientLeft      =   120",
            "   ClientTop       =   465",
            "   ClientWidth     =   4000",
            "   StartUpPosition =   1  'CenterOwner",
            "End",
            "Attribute VB_Name = \"Form1\"",
            "Attribute VB_GlobalNameSpace = False",
            "Attribute VB_Creatable = False",
            "Attribute VB_PredeclaredId = True",
            "Attribute VB_Exposed = False",
            "Option Explicit",
            "Public Sub Probe()",
            "    Debug.Print Me.InsideWidth; Me.Controls.Count",
            "    Me.Caption = \"probe\"",
            "End Sub",
            string.Empty);

        var run = await RunWithUserFormAsync("Form1", frm, frx: null, "Debug.Print Form1.Controls.Count: Form1.Caption = \"probe\": Form1.Show");

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "ran" }, run.Output, run.Error);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task Run_OfAProjectWithAUserForm_AndItsCompanionFile_LoadsWhatItsDesignerDeclares()
    {
        var (_, frm, _) = UnattendedRunTests.ExampleView("Public Sub Probe()\r\n    Debug.Print Me.InsideWidth; Me.InsideHeight\r\nEnd Sub\r\n");

        var run = await RunWithUserFormAsync("ExampleView", frm, UnattendedRunTests.Fixture("ExampleView.frx"),
            "Debug.Print ExampleView.InsideWidth; ExampleView.Controls.Count; ExampleView.AmountBox.Name: ExampleView.Show");

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "ran" }, run.Output, run.Error);
    }

    [TestMethod]
    public async Task Run_RunsTheEntryPoint_AsTheBuiltProgramDoes()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Program));

        var run = await RunAsync(fileSystem, Root);

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "42", "5050" }, run.Output);
        Assert.AreEqual(string.Empty, run.Error);
    }

    [TestMethod]
    public async Task Run_OfAProgramARunTimeErrorStops_ExitsWith1_TheErrorOnStandardError()
    {
        var fileSystem = Files(("Program.bas", Module("Program",
            "Public Sub Main()",
            "    Debug.Print \"before\"",
            "    Err.Raise 5",
            "End Sub")));

        var run = await RunAsync(fileSystem, Root);

        Assert.AreEqual(ProgramRunner.Failed, run.Exit);
        CollectionAssert.AreEqual(new[] { "before" }, run.Output, "what it printed before the error is written");
        Assert.Contains("'5'", run.Error, "the VBA error number is in the message");
        Assert.Contains("Main:5", run.Error, "where it stopped: the line of the Err.Raise");
    }

    private static readonly string CallsADeclare = Module("Program",
        $"Private Declare PtrSafe Function CAbs Lib \"{CompiledMemberEntryTests.CLibrary}\" Alias \"abs\" (ByVal N As Long) As Long",
        "Public Sub Main()",
        "    Debug.Print CAbs(-42)",
        "End Sub");

    // the outside world of rdc run is the machine's, as the built program's is: a Declare calls the function its library exports, on every platform.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task Run_CallsTheFunctionADeclareNames_InTheNativeLibraryOfTheMachine()
    {
        var run = await RunAsync(Files(("Program.bas", CallsADeclare)), Root);

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "42" }, run.Output);
    }

    // a class only a server has: ADO's, which every Windows machine has.
    private static readonly string CreatesAConnection = Module("Program",
        "Public Sub Main()",
        "    Dim C As Object",
        "    Set C = CreateObject(\"ADODB.Connection\")",
        "    Debug.Print C.State",
        "End Sub");

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task Run_CreatesAnObjectOfAnAutomationServerOfTheMachine_OnWindows()
    {
        var run = await RunAsync(Files(("Program.bas", CreatesAConnection)), Root);

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "0" }, run.Output);
    }

    // off Windows there is no COM: no automation server of the machine makes the object.
    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    public async Task Run_CreatesNoObjectOfAnAutomationServer_ElsewhereThanOnWindows()
    {
        var run = await RunAsync(Files(("Program.bas", CreatesAConnection)), Root);

        Assert.AreEqual(ProgramRunner.Failed, run.Exit);
        Assert.Contains("'429'", run.Error);
    }

    private static readonly string AsksAndAsksAgain = Module("Program",
        "Public Sub Main()",
        "    Debug.Print \"name: \" & InputBox(\"Your name?\")",
        "    Debug.Print \"again: \" & MsgBox(\"Play again?\", vbYesNo)",
        "End Sub");

    // a console application: its project's build section says so (format 1.2), and its console is its user interface.
    private static MockFileSystem ConsoleApplication(MockFileSystem fileSystem)
    {
        fileSystem.File.WriteAllText(Path.Combine(Root, ProjectFile.FileName),
            """{ "Version": "1.2", "ProjectInfo": { "Name": "P", "Modules": [ "Program.bas" ], "build": { "outputType": "ConsoleApplication" } } }""");
        return fileSystem;
    }

    // the dialogs of a console application's run are asked at the console, as the shell asks them, on every operating system: the text typed is the
    // InputBox's, and the button named the MsgBox's.
    [TestMethod]
    public async Task Run_OfAConsoleApplication_AsksItsDialogsAtTheConsole()
    {
        var keys = new ScriptedKeys(interactive: false).Lines("Ducky", "No");

        var run = await RunAsync(ConsoleApplication(Files(("Program.bas", AsksAndAsksAgain))), keys, Root);

        Assert.AreEqual(0, run.Exit, run.Error);
        Assert.IsTrue(run.Output.Any(line => line.Contains("Your name?", StringComparison.Ordinal)), "the InputBox is shown at the console");
        CollectionAssert.AreEqual(new[] { "name: Ducky", $"again: {(int)VBMsgBoxResult.VBNo}" },
            run.Output.Where(line => line.StartsWith("name: ", StringComparison.Ordinal) || line.StartsWith("again: ", StringComparison.Ordinal)).ToArray(),
            string.Join(" | ", run.Output));
    }

    // a machine with no dialogs of its own asks a console application's at the console, whatever the settings ask for.
    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    public async Task Run_OfAConsoleApplication_AsksItsDialogsAtTheConsole_WhenTheSettingsAskForNativeDialogsTheMachineHasNot()
    {
        var keys = new ScriptedKeys(interactive: false).Lines("Ducky", "No");

        var run = await RunAsync(ConsoleApplication(Files(("Program.bas", AsksAndAsksAgain))), keys, new AppOptions { NativeDialogs = true }, Root);

        Assert.AreEqual(0, run.Exit, run.Error);
        Assert.IsTrue(run.Output.Any(line => line.Contains("Your name?", StringComparison.Ordinal)), "the InputBox is shown at the console");
        CollectionAssert.AreEqual(new[] { "name: Ducky", $"again: {(int)VBMsgBoxResult.VBNo}" },
            run.Output.Where(line => line.StartsWith("name: ", StringComparison.Ordinal) || line.StartsWith("again: ", StringComparison.Ordinal)).ToArray(),
            string.Join(" | ", run.Output));
    }

    // the grid of who answers a program's dialogs: by its kind, whether the settings ask for the machine's own (native), and whether the machine is Windows,
    // which alone has them. RDForms' dialogs, or the console's for a console application, unless native asks for Windows' on Windows.
    private const string RDFormsApplication = "RDForms application";
    private const string ConsoleApp = "console application";

    private static DialogSource Expected(string kind, bool native, bool windows)
        => native && windows ? DialogSource.Machine : kind == ConsoleApp ? DialogSource.Console : DialogSource.Forms;

    [TestMethod]
    [DataRow(RDFormsApplication, false, true, DisplayName = "an RDForms application on Windows")]
    [DataRow(RDFormsApplication, false, false, DisplayName = "an RDForms application elsewhere")]
    [DataRow(RDFormsApplication, true, true, DisplayName = "an RDForms application whose settings ask for native dialogs, on Windows")]
    [DataRow(RDFormsApplication, true, false, DisplayName = "an RDForms application whose settings ask for native dialogs, elsewhere")]
    [DataRow(ConsoleApp, false, true, DisplayName = "a console application on Windows")]
    [DataRow(ConsoleApp, false, false, DisplayName = "a console application elsewhere")]
    [DataRow(ConsoleApp, true, true, DisplayName = "a console application whose settings ask for native dialogs, on Windows")]
    [DataRow(ConsoleApp, true, false, DisplayName = "a console application whose settings ask for native dialogs, elsewhere")]
    public void TheDialogsOfAProgramRdcRuns_AreChosenByItsKind_TheSettings_AndTheMachine(string kind, bool native, bool windows)
    {
        var build = new ProjectBuild { OutputType = kind == ConsoleApp ? ProjectOutputType.ConsoleApplication : ProjectOutputType.Application };

        Assert.AreEqual(Expected(kind, native, windows), ProgramDialogs.SourceOf(build, native, windows));
    }

    // the program keeps what its project and the settings said when it was built, and its dialogs are chosen from them where it runs, as rdc run chooses.
    [TestMethod]
    [DataRow(RDFormsApplication, false, DisplayName = "an RDForms application")]
    [DataRow(RDFormsApplication, true, DisplayName = "an RDForms application whose settings ask for native dialogs")]
    [DataRow(ConsoleApp, false, DisplayName = "a console application")]
    [DataRow(ConsoleApp, true, DisplayName = "a console application whose settings ask for native dialogs")]
    public async Task TheDialogsOfABuiltProgram_AreChosenAsRdcRunChoosesThem(string kind, bool native)
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", AsksAndAsksAgain));
        if (kind == ConsoleApp)
        {
            ConsoleApplication(fileSystem);
        }

        var (command, messages) = Command(fileSystem, new AppOptions { NativeDialogs = native });
        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Hello.dll"))));
            var image = BuiltProgram.ImageOf(assembly);

            Assert.AreEqual(native, image.NativeDialogs, "the settings are kept");
            Assert.AreEqual(kind == ConsoleApp, ProgramDialogs.IsConsole(image.Project.Build), "the project's build section is kept");
            Assert.AreEqual(Expected(kind, native, windows: true), ProgramDialogs.SourceOf(image.Project.Build, image.NativeDialogs, windows: true),
                "on Windows");
            Assert.AreEqual(Expected(kind, native, windows: false), ProgramDialogs.SourceOf(image.Project.Build, image.NativeDialogs, windows: false),
                "elsewhere");
        }
        finally
        {
            context.Unload();
        }
    }

    // the machine's own dialogs are Windows', shown only when the settings ask for them.
    [TestMethod]
    [DataRow(true, true, true, DisplayName = "asked for, on Windows")]
    [DataRow(false, true, false, DisplayName = "not asked for, on Windows")]
    [DataRow(true, false, false, DisplayName = "asked for, elsewhere")]
    [DataRow(false, false, false, DisplayName = "not asked for, elsewhere")]
    public void TheMachinesOwnDialogs_AreShownOnlyOnWindowsWhenAskedFor(bool native, bool windows, bool shown)
        => Assert.AreEqual(shown, ProgramDialogs.ShowsNative(native, windows));

    // the project says what its user interface is: a console application's is its console, and any other program is an RDForms application.
    [TestMethod]
    [DataRow(ProjectOutputType.ConsoleApplication, true, DisplayName = "a console application")]
    [DataRow(ProjectOutputType.Application, false, DisplayName = "an RDForms application")]
    public void AProjectsBuildSection_SaysWhetherItIsAConsoleApplication(ProjectOutputType output, bool console)
        => Assert.AreEqual(console, ProgramDialogs.IsConsole(new ProjectBuild { OutputType = output }));

    [TestMethod]
    public void AProjectWithNoBuildSection_IsAnRDFormsApplication()
    {
        Assert.IsFalse(ProgramDialogs.IsConsole(null));
        Assert.AreEqual(DialogSource.Forms, ProgramDialogs.SourceOf(null, native: false, windows: true));
    }

    // a program rdc builds of a console application asks its dialogs as rdc run does: at the console, on every operating system.
    [TestMethod]
    public async Task TheBuiltProgram_OfAConsoleApplication_AsksItsDialogsAtTheConsole()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = ConsoleApplication(Files(("Program.bas", AsksAndAsksAgain)));
        var (command, messages) = Command(fileSystem);
        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Hello.dll"))));
            var output = new StringWriter();
            var error = new StringWriter();

            var exit = await BuiltProgram.RunAsync(assembly, [], output, error, CancellationToken.None, new ScriptedKeys(interactive: false).Lines("Ducky", "No"));

            Assert.AreEqual(0, exit, error.ToString());
            var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).ToArray();
            Assert.IsTrue(lines.Any(line => line.Contains("Your name?", StringComparison.Ordinal)), "the InputBox is shown at the console");
            CollectionAssert.AreEqual(new[] { "name: Ducky", $"again: {(int)VBMsgBoxResult.VBNo}" },
                lines.Where(line => line.StartsWith("name: ", StringComparison.Ordinal) || line.StartsWith("again: ", StringComparison.Ordinal)).ToArray(),
                string.Join(" | ", lines));
        }
        finally
        {
            context.Unload();
        }
    }

    private static readonly string SaysItsCommandThenAsks = Module("Program",
        "Public Sub Main()",
        "    Debug.Print \"command: \" & Command$",
        "    Debug.Print \"name: \" & InputBox(\"Your name?\")",
        "End Sub");

    // --unattended among a built program's arguments: the runtime honors it, and the first dialog fails the run with VBR50001 before the console is read,
    // wherever it runs. The switch is still the program's: Command$ shows it.
    [TestMethod]
    public async Task TheBuiltProgram_RunWithUnattended_FailsAtItsFirstDialog_AndCommandStillShowsTheSwitch()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", SaysItsCommandThenAsks));
        var (command, messages) = Command(fileSystem);
        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Hello.dll"))));
            var output = new StringWriter();
            var error = new StringWriter();
            var keys = new ScriptedKeys(interactive: false).Lines("Ducky");

            var exit = await BuiltProgram.RunAsync(assembly, ["one", "--unattended"], output, error, CancellationToken.None, keys);

            Assert.AreEqual(ProgramRunner.Failed, exit);
            Assert.Contains("50001", error.ToString());
            var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).ToArray();
            CollectionAssert.AreEqual(new[] { "command: one --unattended" }, lines.Where(line => line.StartsWith("command: ", StringComparison.Ordinal)).ToArray(),
                string.Join(" | ", lines));
            Assert.IsFalse(lines.Any(line => line.StartsWith("name: ", StringComparison.Ordinal)), string.Join(" | ", lines));
            Assert.AreEqual("Ducky", keys.ReadLine(CancellationToken.None), "the console is not read");
        }
        finally
        {
            context.Unload();
        }
    }

    // a run that is unattended has nobody to answer a dialog, wherever it runs: the first one fails it with VBR50001, and the console is not read.
    [TestMethod]
    public async Task Run_Unattended_FailsAtItsFirstDialog_WithoutReadingTheConsole()
    {
        var keys = new ScriptedKeys(interactive: false).Lines("Ducky", "No");

        var run = await RunAsync(Files(("Program.bas", AsksAndAsksAgain)), keys, "--unattended", Root);

        Assert.AreEqual(ProgramRunner.Failed, run.Exit);
        Assert.Contains("50001", run.Error);
        Assert.IsFalse(run.Output.Any(line => line.StartsWith("name: ", StringComparison.Ordinal)), string.Join(" | ", run.Output));
        Assert.AreEqual("Ducky", keys.ReadLine(CancellationToken.None), "the console is not read");
    }

    // an exit code is a byte on Linux: an error number is said on standard error, and the exit code is 1 whatever it is.
    private static readonly string RaisesAnObjectError = Module("Program",
        "Public Sub Main()",
        "    Err.Raise vbObjectError + 513, , \"Out of widgets\"",
        "End Sub");

    [TestMethod]
    public async Task Run_OfAnErrorWhoseNumberIsNoByte_ExitsWith1_ItsNumberAndDescriptionOnStandardError()
    {
        var fileSystem = Files(("Program.bas", RaisesAnObjectError));

        var run = await RunAsync(fileSystem, Root);

        Assert.AreEqual(ProgramRunner.Failed, run.Exit);
        Assert.Contains("'-2147220991'", run.Error);
        Assert.Contains("Out of widgets", run.Error);
    }

    [TestMethod]
    public async Task TheBuiltProgram_OfAnErrorWhoseNumberIsNoByte_ExitsWith1_AsRunDoes()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", RaisesAnObjectError));
        var (command, messages) = Command(fileSystem);
        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Hello.dll"))));
            var error = new StringWriter();

            var exit = await BuiltProgram.RunAsync(assembly, [], new StringWriter(), error, CancellationToken.None);

            Assert.AreEqual(ProgramRunner.Failed, exit);
            Assert.Contains("'-2147220991'", error.ToString());
            Assert.Contains("Out of widgets", error.ToString());
        }
        finally
        {
            context.Unload();
        }
    }

    private static readonly string Echo = Module("Program",
        "Public Sub Main(ParamArray Args())",
        "    Dim I As Long",
        "    Debug.Print UBound(Args)",
        "    For I = 0 To UBound(Args)",
        "        Debug.Print TypeName(Args(I)) & \":\" & Args(I)",
        "    Next",
        "    Debug.Print \"[\" & Command$ & \"]\"",
        "End Sub");

    [TestMethod]
    public async Task Run_PassesWhatFollowsTheSeparator_ToTheParamArrayOfMain_AndToCommand()
    {
        var fileSystem = Files(("Program.bas", Echo));

        var run = await RunAsync(fileSystem, Root, "--", "one", "two words", "--unattended");

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "2", "String:one", "String:two words", "String:--unattended", "[one \"two words\" --unattended]" }, run.Output);
    }

    [TestMethod]
    public async Task Run_PassesWhatFollowsThePath_ToTheParamArrayOfMain_AndToCommand()
    {
        var fileSystem = Files(("Program.bas", Echo));

        var run = await RunAsync(fileSystem, "-c", "Release", Root, "--seed", "42");

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "1", "String:--seed", "String:42", "[--seed 42]" }, run.Output);
    }

    // a run that is unattended tells the program so, as a built program's command line does: --unattended is first on its command line.
    [TestMethod]
    public async Task Run_Unattended_GivesTheProgramTheSwitch_InCommandAndToMain()
    {
        var fileSystem = Files(("Program.bas", Echo));

        var run = await RunAsync(fileSystem, "--unattended", Root, "--seed", "42");

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "2", "String:--unattended", "String:--seed", "String:42", "[--unattended --seed 42]" }, run.Output);
    }

    // the switch is on the program's command line once, where the program's own arguments already have it.
    [TestMethod]
    public async Task Run_Unattended_GivesTheProgramTheSwitchOnce()
    {
        var fileSystem = Files(("Program.bas", Echo));

        var run = await RunAsync(fileSystem, "--unattended", Root, "x", "--unattended");

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "1", "String:x", "String:--unattended", "[x --unattended]" }, run.Output);
    }

    [TestMethod]
    public async Task Run_WithNoPathAndNoSeparator_RefusesAnOptionItDoesNotKnow()
    {
        var fileSystem = Files(("Program.bas", Echo));

        var run = await RunAsync(fileSystem, "--seed", "42");

        Assert.AreEqual(ProgramRunner.Refused, run.Exit);
        Assert.IsEmpty(run.Output);
    }

    [TestMethod]
    public async Task Run_WithNoArguments_GivesMainAParamArrayWithNoElements_AndAnEmptyCommand()
    {
        var fileSystem = Files(("Program.bas", Echo));

        var run = await RunAsync(fileSystem, Root);

        Assert.AreEqual(0, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "-1", "[]" }, run.Output);
    }

    [TestMethod]
    public void TheCommandLine_QuotesAnArgumentThatIsEmptyOrHoldsASpace()
        => Assert.AreEqual("a \"b c\" \"\" \"d\te\"", ProgramRunner.CommandLineOf(["a", "b c", "", "d\te"]));

    // what is written, and whether it was written while the program ran: the program runs on a thread of its own, and its result is written once it is over.
    private sealed class ThreadRecordingWriter : StringWriter
    {
        public List<(string Line, bool WhileRunning)> Lines { get; } = [];

        public override void WriteLine(string? value) => Lines.Add((value ?? string.Empty, Thread.CurrentThread.Name == "RDCore program"));

        public override Task WriteLineAsync(string? value)
        {
            WriteLine(value);
            return Task.CompletedTask;
        }
    }

    [TestMethod]
    public async Task Run_WritesEachLine_AsTheProgramPrintsIt_AndTheLineItLeavesOpen_WhenItEnds()
    {
        var fileSystem = Files(("Program.bas", Module("Program",
            "Public Sub Main()",
            "    Debug.Print \"first\"",
            "    Debug.Print \"second\"",
            "    Debug.Print \"open\";",
            "End Sub")));
        var output = new ThreadRecordingWriter();
        var runner = new BenchRunner(RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
            new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, string.Empty));
        var command = new RunCommand(fileSystem, TestProjectFileLoader.Of(fileSystem), runner, Substitute.For<IErrorDetailsRecorder>(), output, new StringWriter());

        Assert.AreEqual(0, await command.ExecuteAsync([Root], CancellationToken.None));

        CollectionAssert.AreEqual(new[] { ("first", true), ("second", true), ("open", false) }, output.Lines.Select(line => (line.Line.Trim(), line.WhileRunning)).ToArray());
    }

    [TestMethod]
    public async Task TheBuiltProgram_PassesTheArgumentsItIsStartedWith_AsRunDoes()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", Echo));
        var (command, messages) = Command(fileSystem);
        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Hello.dll"))));
            var output = new StringWriter();
            var error = new StringWriter();

            var exit = await BuiltProgram.RunAsync(assembly, ["one", "two words"], output, error, CancellationToken.None);

            Assert.AreEqual(0, exit, error.ToString());
            CollectionAssert.AreEqual(new[] { "1", "String:one", "String:two words", "[one \"two words\"]" },
                output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).ToArray());
        }
        finally
        {
            context.Unload();
        }
    }

    [TestMethod]
    public async Task TheBuiltProgram_CallsTheFunctionADeclareNames_AsRunDoes()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Program.bas", CallsADeclare));
        var (command, messages) = Command(fileSystem);
        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--name", "Hello", "--output", Output], CancellationToken.None),
            string.Join("; ", messages.Select(message => message.Text)));

        var context = new AssemblyLoadContext("built program", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(fileSystem.File.ReadAllBytes(Path.Combine(Output, "Hello.dll"))));
            var output = new StringWriter();
            var error = new StringWriter();

            var exit = await BuiltProgram.RunAsync(assembly, [], output, error, CancellationToken.None);

            Assert.AreEqual(0, exit, error.ToString());
            CollectionAssert.AreEqual(new[] { "42" },
                output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).ToArray());
        }
        finally
        {
            context.Unload();
        }
    }

    // the program built into a folder of its own and started there, as its user starts it: the folder holds no rdc, and the program's own executable makes its
    // calls to the outside world, run as its external host.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [OSCondition(OperatingSystems.Windows)]
    public async Task TheBuiltProgram_StartedInItsOwnFolder_CallsTheFunctionADeclareNames()
        => await StartedInItsOwnFolder_PrintsAsync(CallsADeclare, "42");

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [OSCondition(OperatingSystems.Windows)]
    public async Task TheBuiltProgram_StartedInItsOwnFolder_CreatesAnObjectOfAnAutomationServerOfTheMachine()
        => await StartedInItsOwnFolder_PrintsAsync(CreatesAConnection, "0");

    private static async Task StartedInItsOwnFolder_PrintsAsync(string program, string printed)
    {
        CompiledExecutionTests.RequirePayloads();
        var workspace = Directory.CreateTempSubdirectory("rdcore-build-ws-");
        var folder = Path.Combine(workspace.FullName, "out");
        try
        {
            File.WriteAllText(Path.Combine(workspace.FullName, "Program.bas"), program);
            var fileSystem = new System.IO.Abstractions.FileSystem();
            var writer = Substitute.For<IConsoleMessageWriter>();
            var runner = new BenchRunner(RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
                new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, string.Empty));
            var command = Build(writer, fileSystem, runner);
            Assert.AreEqual(0, await command.ExecuteAsync([workspace.FullName, "--name", "Hello", "--output", folder], CancellationToken.None));
            Assert.IsFalse(File.Exists(Path.Combine(folder, "rdc.exe")), "the program's folder holds no rdc");

            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(folder, "Hello.exe"))
            {
                RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder,
            };
            using var process = System.Diagnostics.Process.Start(start)!;
            var output = await process.StandardOutput.ReadToEndAsync();
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            Assert.AreEqual(0, process.ExitCode, error);
            Assert.AreEqual(printed, output.Trim());
        }
        finally
        {
            await DeleteAsync(workspace);
        }
    }

    // a program that references the library of an extension, built into a folder of its own and started there: it finds the extension in the folder its
    // build copied, checks it and loads it as the platform does, and its call compares as the calling module does (MS-VBAL §5.6.9.5). Without the
    // extension's folder it does not run, and its error names the library.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [OSCondition(OperatingSystems.Windows)]
    public async Task TheBuiltProgram_StartedInItsOwnFolder_LoadsTheLibraryOfAnExtensionItsBuildCopied_AndDoesNotRunWithoutIt()
    {
        CompiledExecutionTests.RequirePayloads();
        var workspace = Directory.CreateTempSubdirectory("rdcore-build-ext-");
        var folder = Path.Combine(workspace.FullName, "out");
        try
        {
            File.WriteAllText(Path.Combine(workspace.FullName, "Program.bas"),
                Module("Program", "Option Compare Text", "Public Sub Main()", "    Debug.Print Probe.SameText(\"duck\", \"DUCK\")", "End Sub"));
            File.WriteAllText(Path.Combine(workspace.FullName, ".rdproj"), $$"""
                { "Version": "1.3", "ProjectInfo": { "Name": "Hello", "Modules": [ { "RelativeUri": "Program.bas" } ],
                  "References": [ { "Name": "{{ProbeLibrary.Name}}" } ] } }
                """);
            var extensions = ProbeLibrary.Installed();
            var title = extensions.Factories.Single().Extension;
            var installed = Path.Combine(workspace.FullName, "platform", "Extensions");
            ProbeLibrary.Publish(installed, title);
            var platform = Substitute.For<RDCore.SDK.Platform.IPlatformEnvironment>();
            platform.Resolve(Arg.Any<string>()).Returns(installed);

            var fileSystem = new System.IO.Abstractions.FileSystem();
            var libraries = new RDCore.SDK.Runtime.Libraries.CompositeLibrarySource(
                new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, string.Empty), extensions);
            var runner = new BenchRunner(RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
                libraries);
            var command = Build(Substitute.For<IConsoleMessageWriter>(), fileSystem, runner, extensions: extensions, platform: platform);
            Assert.AreEqual(0, await command.ExecuteAsync([workspace.FullName, "--name", "Hello", "--output", folder], CancellationToken.None));

            // the extension's folder is moved out before the program first runs, so that no process has held it.
            var copied = Path.Combine(folder, "Extensions", title);
            var kept = Path.Combine(workspace.FullName, "kept");
            Directory.Move(copied, kept);
            var refused = await StartAsync(folder);
            Assert.AreEqual(ProgramRunner.Refused, refused.Exit, refused.Error);
            StringAssert.Contains(refused.Error, $"'{ProbeLibrary.Name}'");

            Directory.Move(kept, copied);
            var run = await StartAsync(folder);
            Assert.AreEqual(0, run.Exit, run.Error);
            Assert.AreEqual("True", run.Output.Trim(), run.Error);
        }
        finally
        {
            await DeleteAsync(workspace);
        }
    }

    // the program in folder, started there as its user starts it, with no platform root in its environment.
    private static async Task<(int Exit, string Output, string Error)> StartAsync(string folder)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(folder, "Hello.exe"))
        {
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder,
        };
        start.Environment.Remove(RDCore.SDK.Platform.PlatformEnvironment.RootEnvironmentVariable);
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output, error);
    }

    private static readonly string ProgramForm = string.Join("\r\n",
        "VERSION 5.00",
        "Begin VB.Form Form1 ",
        "   Caption         =   \"Form1\"",
        "   ClientHeight    =   3195",
        "   Begin VB.TextBox Text1 ",
        "      TabIndex        =   0",
        "      Text            =   \"Text1\"",
        "   End",
        "End",
        "Attribute VB_Name = \"Form1\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
        "Private Sub Form_Load()",
        "    Debug.Print \"Load\"",
        "End Sub",
        "Private Sub Form_Unload(Cancel As Integer)",
        "    Debug.Print \"Unload\"",
        "End Sub",
        string.Empty);

    // what a built program runs on is copied from the folder that holds the assembly it calls into as a file: rdc's own folder when it is there, as in rdc's
    // build output, and the runtime folder beside rdc otherwise, when rdc is one file and holds that assembly in it.
    [TestMethod]
    [DataRow(true, DisplayName = "the assembly a file beside rdc")]
    [DataRow(false, DisplayName = "rdc one file, its runtime folder beside it")]
    public void WhatABuiltProgramRunsOn_IsCopiedFromTheFolderThatHoldsItsAssemblyAsAFile(bool besideRdc)
    {
        var fileSystem = new MockFileSystem();
        var rdc = fileSystem.Path.Combine(fileSystem.Path.GetTempPath(), "platform");
        var runtime = fileSystem.Path.Combine(rdc, ProgramOutput.ShippedRuntimeFolder);
        fileSystem.AddFile(fileSystem.Path.Combine(rdc, "rdc.exe"), new MockFileData([1]));
        fileSystem.AddFile(fileSystem.Path.Combine(runtime, $"{ProgramOutput.SupportName}.dll"), new MockFileData([1]));
        if (besideRdc)
        {
            fileSystem.AddFile(fileSystem.Path.Combine(rdc, $"{ProgramOutput.SupportName}.dll"), new MockFileData([1]));
        }

        Assert.AreEqual(besideRdc ? rdc : runtime, ProgramOutput.RuntimeFolderOf(fileSystem, rdc));
    }

    // a program with a Visual Basic 6.0 form, built into a folder of its own and started there, unattended, with no platform root in its environment or with
    // one that names a folder that is not there: its folder is its root, and the form is loaded by its external host, which is its own executable. What it
    // runs on is copied from rdc's own folder, as from an rdc whose assemblies are files, or from a folder of a platform beside rdc, as from the runtime
    // folder a single-file rdc ships (ProgramOutput.ShippedRuntimeFolder).
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow(false, false, DisplayName = "no root in its environment, built from rdc's folder")]
    [DataRow(true, true, DisplayName = "a root in its environment that is not there, built from a runtime folder of a platform")]
    public async Task TheBuiltProgramWithAForm_StartedInItsOwnFolder_RunsOnWhatTheFolderHolds(bool givenAnotherRoot, bool fromShippedRuntime)
    {
        CompiledExecutionTests.RequirePayloads();
        var workspace = Directory.CreateTempSubdirectory("rdcore-build-forms-");
        var folder = Path.Combine(workspace.FullName, "out");
        try
        {
            File.WriteAllText(Path.Combine(workspace.FullName, "Form1.frm"), ProgramForm);
            File.WriteAllText(Path.Combine(workspace.FullName, "Program.bas"), Module("Program", "Public Sub Main()", "    Dim f As Form1",
                "    Set f = New Form1", "    Load f", "    f.Text1.Text = \"probe\"",
                "    Debug.Print f.Text1.Text", "    Unload f", "    Debug.Print \"end\"",
                "End Sub"));
            File.WriteAllText(Path.Combine(workspace.FullName, ".rdproj"), """
                { "Version": "0.1.0", "ProjectInfo": { "Name": "Hello", "Modules": [ { "RelativeUri": "Program.bas" }, { "RelativeUri": "Form1.frm" } ],
                  "References": [ { "Name": "VB" }, { "Name": "VBRUN" } ] } }
                """);
            var fileSystem = new System.IO.Abstractions.FileSystem();
            var writer = Substitute.For<IConsoleMessageWriter>();
            var runner = new BenchRunner(RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
                RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform);
            // the test platform root holds the components this test run built, as a runtime folder of a platform holds what rdc was published with.
            var platform = RDCore.Tests.Client.TestPlatformRoot.Directory;
            var shipped = fromShippedRuntime ? new ProgramOutput(fileSystem, platform, platform) : null;
            var command = Build(writer, fileSystem, runner, shipped);
            Assert.AreEqual(0, await command.ExecuteAsync([workspace.FullName, "--name", "Hello", "--output", folder], CancellationToken.None));
            Assert.IsFalse(File.Exists(Path.Combine(folder, "rdc.exe")), "the program's folder holds no rdc");
            Assert.IsFalse(File.Exists(Path.Combine(folder, RDCore.SDK.Platform.PlatformManifest.FileName)), "the program's folder holds no platform");

            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(folder, "Hello.exe"))
            {
                ArgumentList = { "--unattended" },
                RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder,
            };
            start.Environment.Remove(RDCore.SDK.Platform.PlatformEnvironment.RootEnvironmentVariable);
            if (givenAnotherRoot)
            {
                start.Environment[RDCore.SDK.Platform.PlatformEnvironment.RootEnvironmentVariable] = Path.Combine(workspace.FullName, "no-platform");
            }

            using var process = System.Diagnostics.Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var printed = (await output).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

            var context = $"{string.Join("\n", printed)}\n{error}";
            Assert.AreEqual(0, process.ExitCode, context);
            CollectionAssert.AreEqual(new[] { "Load", "probe", "Unload", "end" }, printed, context);
            Assert.IsFalse(Directory.Exists(Path.Combine(workspace.FullName, "no-platform")), "the program writes nothing under the root it was not given");
        }
        finally
        {
            await DeleteAsync(workspace);
        }
    }

    // Windows lets go of a folder a moment after the programs that ran from it end; a temporary folder it still holds after the last attempt is left in place.
    private static async Task DeleteAsync(DirectoryInfo folder)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                folder.Delete(recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // the test's assertions are made before it cleans up, and a folder that stays fails nothing: the wait changes only whether one is left behind.
                await Task.Delay(250);
            }
        }
    }

    [TestMethod]
    public async Task Run_OfAWorkspaceWithoutSubMain_ExitsWith2()
    {
        var fileSystem = Files(("Program.bas", Module("Program", "Public Sub NotMain()", "End Sub")));

        var run = await RunAsync(fileSystem, Root);

        Assert.AreEqual(ProgramRunner.Refused, run.Exit);
        Assert.Contains(RDCore.Runtime.Support.Resources.Build_NoEntryPoint, run.Error);
        Assert.Contains("(RDC30001)", run.Error);
    }

    [TestMethod]
    public async Task Run_OfAWorkspaceWithTwoSubMain_ExitsWith2_NamingEachAsModuleDotProcedure()
    {
        var fileSystem = Files(("One.bas", Module("One", "Public Sub Main()", "End Sub")), ("Two.bas", Module("Two", "Public Sub Main()", "End Sub")));

        var run = await RunAsync(fileSystem, Root);

        Assert.AreEqual(ProgramRunner.Refused, run.Exit);
        Assert.Contains(string.Format(System.Globalization.CultureInfo.CurrentCulture, RDCore.Runtime.Support.Resources.Build_AmbiguousEntryPoint,
            "One.Main, Two.Main"), run.Error);
        Assert.Contains("(RDC30002)", run.Error);
    }

    [TestMethod]
    public async Task Build_OfAWorkspaceWithoutSubMain_IsRefused_WithItsCode()
    {
        var fileSystem = Files(("Program.bas", Module("Program", "Public Sub NotMain()", "End Sub")));
        var (command, messages) = Command(fileSystem);

        Assert.AreEqual(1, await command.ExecuteAsync([Root, "--output", Output], CancellationToken.None));

        Assert.Contains(message => message.Kind == MessageKind.Error && message.Text.Contains("(RDC30001)", StringComparison.Ordinal), messages);
    }

    [TestMethod]
    public void TheBuildersCodes_AreTheCodesTheDiagnosticsDocument()
    {
        Assert.AreEqual(RDCoreDiagnosticId.NoEntryPoint.ToDiagnosticCode(), ProgramRunner.NoEntryPoint.ToString());
        Assert.AreEqual(RDCoreDiagnosticId.AmbiguousEntryPoint.ToDiagnosticCode(), ProgramRunner.AmbiguousEntryPoint.ToString());
    }

    [TestMethod]
    public async Task Run_OfAModuleThatDoesNotParse_ExitsWith2()
    {
        var fileSystem = Files(("Program.bas", Module("Program", "Public Sub Main()", "    If Then", "End Sub")));

        var run = await RunAsync(fileSystem, Root);

        Assert.AreEqual(ProgramRunner.Refused, run.Exit);
        Assert.IsEmpty(run.Output);
    }

    // two modules that each declare a Sub Main, and a project file whose build section says which one the program starts at, or that it is a library.
    private static MockFileSystem TwoMains(string build)
    {
        var fileSystem = Files(("One.bas", Module("One", "Public Sub Main()", "    Debug.Print \"one\"", "End Sub")),
            ("Two.bas", Module("Two", "Public Sub Main()", "    Debug.Print \"two\"", "End Sub")));
        fileSystem.File.WriteAllText(Path.Combine(Root, ProjectFile.FileName),
            $$"""{ "Version": "1.1", "ProjectInfo": { "Name": "P", "Modules": [ "One.bas", "Two.bas" ], "build": {{build}} } }""");
        return fileSystem;
    }

    [TestMethod]
    public async Task Run_StartsAtTheEntryPointTheProjectsBuildSectionNames()
    {
        var run = await RunAsync(TwoMains("""{ "entryPoint": "Two.Main" }"""), Root);

        Assert.AreEqual(ProgramRunner.Completed, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "two" }, run.Output);
    }

    [TestMethod]
    public async Task Build_StartsTheProgramAtTheEntryPointTheProjectsBuildSectionNames()
    {
        var run = await BuildAndRunAsync(TwoMains("""{ "entryPoint": "Two.Main" }"""), Path.Combine(Root, "bin", "Debug", AppHost.CurrentRuntime));

        Assert.AreEqual(ProgramRunner.Completed, run.Exit, run.Error);
        CollectionAssert.AreEqual(new[] { "two" }, run.Output);
    }

    [TestMethod]
    public async Task Run_OfALibrary_ExitsWith2_WhateverItsModulesDeclare()
    {
        var run = await RunAsync(TwoMains("""{ "outputType": "Library", "entryPoint": "Two.Main" }"""), Root);

        Assert.AreEqual(ProgramRunner.Refused, run.Exit);
        Assert.IsEmpty(run.Output);
        Assert.Contains(RDCore.Runtime.Support.Resources.Build_LibraryNotRun, run.Error);
        Assert.Contains("(RDC30001)", run.Error);
    }

    [TestMethod]
    public async Task Run_OfAnEntryPointTheBuildSectionNames_ThatNoModuleDeclares_ExitsWith2_NamingIt()
    {
        var run = await RunAsync(TwoMains("""{ "entryPoint": "Two.Start" }"""), Root);

        Assert.AreEqual(ProgramRunner.Refused, run.Exit);
        Assert.IsEmpty(run.Output);
        Assert.Contains("Two.Start", run.Error);
        Assert.Contains("(RDC30001)", run.Error);
    }

    [TestMethod]
    public async Task AProgramNamedForAnAssemblyOfTheRuntime_IsNotBuilt()
    {
        var fileSystem = Files(("Program.bas", Program));
        var (command, messages) = Command(fileSystem);

        Assert.AreEqual(1, await command.ExecuteAsync([Root, "--name", "RDCore.Runtime", "--output", Output], CancellationToken.None));

        Assert.Contains(message => message.Kind == MessageKind.Error && message.Text.Contains("RDCore.Runtime", StringComparison.Ordinal), messages);
    }
}
