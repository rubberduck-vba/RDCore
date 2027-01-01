using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Cli;
using System.IO.Abstractions;

namespace RDCore.Tests.Runtime.Libraries;

/// <summary>
/// The descriptions of libraries that ship with the platform (<c>Symbols/</c> of the repository, deployed to the <c>Symbols</c> folder of the platform) are
/// what a project that references <c>Excel</c> or <c>Scripting</c> is checked against, on a machine that has neither.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §2.3.1.2 References")]
public sealed class ShippedLibrariesTests
{
    /// <summary>The <c>Symbols</c> folder of the repository, where the descriptions that ship are.</summary>
    internal static string Symbols
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RDCore.slnx")))
            {
                directory = directory.Parent;
            }

            Assert.IsNotNull(directory, "the repository root, where RDCore.slnx is");
            return Path.Combine(directory.FullName, "Symbols");
        }
    }

    private static DirectoryLibrarySource Source => new(new FileSystem(), Symbols);

    /// <summary>
    /// The libraries the platform's apps read, as they compose them: the RDForms package's <c>VB</c>, then the <c>Symbols</c> folder.
    /// </summary>
    internal static ILibrarySource Platform => RDCore.Symbols.PlatformLibraries.With(Source);

    // the names of the libraries: DAO.json and DAO.dao2535.json are both of DAO.
    private static string[] Shipped
        => [.. Directory.GetFiles(Symbols, "*" + DirectoryLibrarySource.Extension).Select(DirectoryLibrarySource.LibraryNameOf).Distinct(StringComparer.OrdinalIgnoreCase).Order()];

    private static LibraryIdentity[] ShippedNames => [.. Shipped.Select(name => new LibraryIdentity(name))];

    // the libraries the platform defines itself, which no type library describes: a project references one by its name.
    private static readonly string[] PlatformDefined = ["RDJson"];

    [TestMethod]
    public void TheLibrariesTheProjectsAskedFor_Ship()
    {
        foreach (var name in new[] { "Excel", "Access", "Word", "ADODB", "Scripting" })
        {
            CollectionAssert.Contains(Shipped, name);
        }
    }

    [TestMethod]
    public void TheLibrariesThePlatformDefines_Ship_StateNoTypeLibrary_AndLoadByName()
    {
        foreach (var name in PlatformDefined)
        {
            Assert.IsTrue(Source.TryGet(name, out var description), name);
            Assert.IsNull(description.Origin, name);
            var libraries = ReferencedLibraries.Load(Source, [new LibraryIdentity(name)], ["VBA"]);
            Assert.IsEmpty(libraries.Problems, $"{name}: {string.Join("; ", libraries.Problems.Select(problem => $"{problem.Name}: {problem.Kind}"))}");
            CollectionAssert.Contains(libraries.Libraries.Select(library => library.Name).ToArray(), name);
        }
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public void EveryDescriptionThatShips_IsReadable_AndIsTheLibraryItsFileIsNamedFor()
    {
        foreach (var name in Shipped)
        {
            Assert.IsTrue(Source.TryGet(name, out var description), name);
            Assert.AreEqual(name, description.Name);
            Assert.IsNotEmpty(description.Classes.Concat<object>(description.Enums).ToArray(), $"{name} declares something");
        }
    }

    // MS-VBAL §5.3.1.11: an object parameter that is left out is given Nothing, which is no literal: a number for its default is let-coerced to an object, error 13.
    [TestMethod]
    public void AnOptionalObjectParameter_OfOfficeOrWord_StatesNoDefault()
    {
        LibraryDescription[] libraries = [.. new[] { "Office", "Word" }.Select(name =>
        {
            Assert.IsTrue(Source.TryGet(name, out var description), name);
            return description;
        })];
        var classes = libraries.SelectMany(library => library.Classes.SelectMany(declared => new[] { declared.Name, $"{library.Name}.{declared.Name}" }))
            .Append("Object").ToHashSet(StringComparer.OrdinalIgnoreCase);

        var optional = libraries.SelectMany(library => library.Classes)
            .SelectMany(declared => declared.Members.SelectMany(member => member.Parameters
                .Where(parameter => parameter.IsOptional && classes.Contains(parameter.Type))
                .Select(parameter => (Name: $"{declared.Name}.{member.Name}({parameter.Name})", parameter.DefaultValue))))
            .ToArray();

        CollectionAssert.Contains(optional.Select(parameter => parameter.Name).ToArray(), "CustomXMLPart.AddNode(NextSibling)");
        var stated = optional.Where(parameter => parameter.DefaultValue is not null).Select(parameter => $"{parameter.Name} = {parameter.DefaultValue}").ToArray();
        Assert.IsEmpty(stated, string.Join("; ", stated));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public void ALibraryThatShips_IsFoundByItsTypeLibrarysGuid_AsAVbpReferencesIt()
    {
        ILibrarySource source = Source;
        CollectionAssert.AreEquivalent(Shipped, source.Names.ToArray());

        Assert.IsTrue(source.TryGetByGuid(new Guid("420B2830-E718-11CF-893D-00A0C9054228"), out var scripting));
        Assert.AreEqual("Scripting", scripting.Name);
        Assert.IsFalse(source.TryGetByGuid(Guid.NewGuid(), out _));
    }

    // every file, the qualified ones (DAO.dao350.json) too, is the description a reference of its type library's identity and version finds, and loads.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public void EveryDescriptionThatShips_IsFoundByTheIdentityOfItsTypeLibrary_AndLoads()
    {
        ILibrarySource source = Source;
        var files = Directory.GetFiles(Symbols, "*" + DirectoryLibrarySource.Extension);
        CollectionAssert.Contains(files.Select(Path.GetFileName).ToArray(), "DAO.dao350.json");

        foreach (var file in files)
        {
            var identity = LibraryIdentity.Of(LibraryJson.Read(File.ReadAllText(file)));
            if (PlatformDefined.Contains(identity.Name, StringComparer.OrdinalIgnoreCase))
            {
                Assert.IsNull(identity.Guid, $"{Path.GetFileName(file)} is the platform's own, made from no type library");
            }
            else
            {
                Assert.IsNotNull(identity.Guid, $"{Path.GetFileName(file)} states the type library it was made from");
            }

            Assert.IsTrue(source.TryGet(identity, out var found), identity.ToString());
            Assert.AreEqual(identity, LibraryIdentity.Of(found), Path.GetFileName(file));
            var libraries = ReferencedLibraries.Load(source, [identity], ["VBA"]);
            Assert.IsEmpty(libraries.Problems, $"{identity}: {string.Join("; ", libraries.Problems.Select(problem => $"{problem.Name}: {problem.Kind} {string.Join(", ", problem.Related)}"))}");
        }
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public void TheLibrariesThatShip_AreLoadedTogether_EachWithEveryLibraryItDependsOn_AndNoneDependsOnItself()
    {
        var libraries = ReferencedLibraries.Load(Source, ShippedNames, ["VBA"]);

        Assert.IsEmpty(libraries.Problems, string.Join("; ", libraries.Problems.Select(problem => $"{problem.Name}: {problem.Kind} {string.Join(" -> ", problem.Related)}")));
        CollectionAssert.AreEquivalent(Shipped, libraries.Libraries.Select(library => library.Name).ToArray());

        // each library comes after the ones it depends on.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var library in libraries.Libraries)
        {
            Assert.IsTrue(library.DependsOn.All(dependency => seen.Contains(dependency.Name)), library.Name);
            seen.Add(library.Name);
        }
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public void TheSymbolsOfEveryLibraryThatShips_AreRead()
    {
        var libraries = ReferencedLibraries.Load(Source, ShippedNames, ["VBA"]);

        var symbols = new LibrarySymbolProvider(new Uri("file:///c:/ws/"), libraries, true).ProvideSymbols().ToArray();

        foreach (var library in libraries.Libraries)
        {
            Assert.IsTrue(symbols.OfType<VBProjectSymbol>().Any(project => project.Name == library.Name), library.Name);
            // a class, and the default interface it names, each a type name of the library; but for the Visual Basic 6.0 library's Global, a module of it.
            var modules = symbols.OfType<VBStandardModuleSymbol>()
                .Where(module => module.GetProperty(SymbolProperties.Library) == library.Name)
                .Select(module => module.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var classes = library.Classes.Where(declared => !(declared.IsApplication && modules.Contains(declared.Name))).ToArray();
            var named = classes.Select(declared => declared.Name)
                .Concat(classes.Select(declared => declared.DefaultInterface).OfType<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            Assert.AreEqual(named, symbols.OfType<VBClassModuleSymbol>().Count(symbol => symbol.GetProperty(SymbolProperties.Library) == library.Name), library.Name);
        }
    }

    // VBA's Object Browser hides them, but a program can declare a variable as a class's default interface, and as stdole's IUnknown (MVVM does both).
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AClassesDefaultInterface_AndIUnknown_AreTypeNames()
    {
        var code = Program(
            "Public Sub Use(ByVal Cancel As MSForms.IReturnBoolean, ByVal Punk As stdole.IUnknown, ByVal map As Scripting.IDictionary, ByVal sheet As Excel._Worksheet)",
            "Cancel.Value = True",
            "Debug.Print map.Count",
            "End Sub");

        var errors = await ModuleWorkspace.LoadErrorsAsync([], code, new ModuleWorkspace.WorkspaceLibraries(["MSForms", "stdole", "Scripting", "Excel"], Source));

        Assert.IsEmpty(errors, string.Join("; ", errors));
    }

    // an object of the class is one of its default interface, and the other way: they are one interface, as QueryInterface has it. Any object is an IUnknown.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task AnObject_IsSetToItsClassesDefaultInterface_AndBack_AndToIUnknown()
    {
        var code = "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\n" + string.Join("\r\n",
            "Dim map As Scripting.IDictionary", "Set map = New Scripting.Dictionary", "map.Add \"a\", 1",
            "Dim same As Scripting.Dictionary", "Set same = map", "Debug.Print same.Count", "Debug.Print same Is map",
            "Dim punk As stdole.IUnknown", "Set punk = map", "Debug.Print TypeName(punk)", "Set punk = New Collection", "Debug.Print TypeName(punk)") + "\r\nEnd Sub\r\n";

        var printed = await ModuleWorkspace.RunAsync([], code, new ModuleWorkspace.WorkspaceLibraries(["Scripting", "stdole"], Source));

        CollectionAssert.AreEqual(new[] { "1", "True", "Dictionary", "Collection" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    public void AClassesDefaultInterface_HasItsMembers_AndTheClassImplementsIt()
    {
        var libraries = ReferencedLibraries.Load(Source, ["MSForms"], ["VBA"]);

        var classes = new LibrarySymbolProvider(new Uri("file:///c:/ws/"), libraries, true).ProvideSymbols().OfType<VBClassModuleSymbol>()
            .Where(symbol => symbol.GetProperty(SymbolProperties.Library) == "MSForms")
            .ToArray();
        var returnBoolean = classes.Single(symbol => symbol.Name == "ReturnBoolean");
        var defaultInterface = classes.Single(symbol => symbol.Name == "IReturnBoolean");

        Assert.AreEqual("ReturnBoolean", defaultInterface.GetProperty(SymbolProperties.DefaultInterfaceOf));
        Assert.IsFalse(defaultInterface.GetProperty(SymbolProperties.Creatable));
        CollectionAssert.AreEqual(returnBoolean.Members.Select(member => member.Name).ToArray(), defaultInterface.Members.Select(member => member.Name).ToArray());
        Assert.IsTrue(returnBoolean.ImplementedInterfaces.Any(implemented => implemented.Uri.AbsoluteUri == defaultInterface.Uri.AbsoluteUri),
            string.Join(", ", returnBoolean.ImplementedInterfaces.Select(implemented => implemented.Name)));
    }

    // the default member of each class that holds controls: the name in Controls("Text1") is that of a control, and the one in MultiPage1.Pages("Page1")
    // is not: a UserForm's page is no control of the form.
    [TestMethod]
    public void MSForms_SaysWhichMembersGiveControlsByName()
    {
        Assert.IsTrue(Source.TryGet("MSForms", out var forms));

        CollectionAssert.AreEquivalent(
            new[] { "UserForm.Controls", "UserForm2.Controls", "Frame.Controls", "Frame2.Controls", "Page.Controls" },
            forms.Classes.SelectMany(declared => declared.Members.Where(member => member is { GivesControlsByName: true, Kind: MemberKind.PropertyGet, DispId: 0 })
                .Select(member => $"{declared.Name}.{member.Name}")).ToArray());
    }

    [TestMethod]
    public void TheScriptingDictionary_IsCreatableByItsProgId_AndHasTheDefaultMemberItHas()
    {
        Assert.IsTrue(Source.TryGet("Scripting", out var scripting));

        var dictionary = scripting.Classes.Single(declared => declared.Name == "Dictionary");
        Assert.IsTrue(dictionary.IsCreatable);
        Assert.AreEqual("Scripting.Dictionary", dictionary.ProgId);
        Assert.AreEqual(MemberKind.PropertyGet, dictionary.Members.First(member => member.Name == "Item").Kind, "a property is read before it is assigned");
        Assert.IsTrue(dictionary.Members.Any(member => member.DispId == -4), "For Each over it");
        CollectionAssert.IsSubsetOf(new[] { "Add", "Exists", "Remove", "RemoveAll", "Count", "Keys", "Items" }, dictionary.Members.Select(member => member.Name).ToArray());
    }

    private static string Program(params string[] lines)
        => $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n{string.Join("\r\n", lines)}\r\nPublic Sub Main()\r\nEnd Sub\r\n";

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AProjectThatReferencesExcel_CanNameItsTypes_AndOneThatDoesNotCannot()
    {
        var code = Program(
            "Public Function Sheet(ByVal app As Excel.Application) As Excel.Worksheet",
            "Dim book As Workbook",
            "Dim area As Range",
            "Dim direction As XlDirection",
            "End Function");

        var referenced = await ModuleWorkspace.LoadErrorsAsync([], code, new ModuleWorkspace.WorkspaceLibraries(["Excel"], Source));
        var unreferenced = await ModuleWorkspace.LoadErrorsAsync([], code, new ModuleWorkspace.WorkspaceLibraries([], Source));

        Assert.IsEmpty(referenced, string.Join("; ", referenced));
        Assert.IsNotEmpty(unreferenced, "without the reference, none of those names is a type");
        StringAssert.Contains(unreferenced[0], "Excel");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheApplicationOfAHost_IsNotAGlobalOfAProject_ThatReferencesItsLibrary()
    {
        // code extracted from a project that ran inside Excel names its application implicitly; here, a project says which object it is talking to.
        var errors = await ModuleWorkspace.LoadErrorsAsync(
            [], Program("Public Sub Use()", "Application.Cursor = 1", "End Sub"), new ModuleWorkspace.WorkspaceLibraries(["Excel"], Source));

        Assert.HasCount(1, errors);
        StringAssert.Contains(errors[0], "Application");
    }

    // whether each compiles is what MS-VBA says (16.0, 64-bit). The type library flags the interface of each class that is refused as nonextensible.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Worksheet", false)]
    [DataRow("Range", true)]
    [DataRow("Collection", true)]
    [DataRow("Scripting.FileSystemObject", false)]
    [DataRow("Scripting.TextStream", false)]
    [DataRow("Scripting.Dictionary", true)]
    public async Task AMemberTheClassDoesNotDeclare_CompilesOnAVariableOfTheClass_OnlyWhenItIsExtensible(string declared, bool compiles)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync(
            [], Program("Public Sub Use()", $"Dim o As {declared}", "Debug.Print o.Nope", "End Sub"), new ModuleWorkspace.WorkspaceLibraries(["Excel", "Scripting"], Source));

        Assert.HasCount(compiles ? 0 : 1, errors, string.Join("; ", errors));
        if (!compiles)
        {
            StringAssert.Contains(errors[0], "Nope");
        }
    }

    [TestMethod]
    public async Task ADictionaryIsNew_WhenTheProjectReferencesTheScriptingLibrary()
    {
        var code = Program("Public Sub Use()", "Dim map As Scripting.Dictionary", "Set map = New Scripting.Dictionary", "map.Add \"a\", 1", "End Sub");

        var referenced = await ModuleWorkspace.LoadErrorsAsync([], code, new ModuleWorkspace.WorkspaceLibraries(["Scripting"], Source));

        Assert.IsEmpty(referenced, string.Join("; ", referenced));
    }
}
