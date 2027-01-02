using Microsoft.Extensions.Logging.Abstractions;
using RDCore.Runtime.Support.Build;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Runtime.Pictures;
using System.IO.Abstractions.TestingHelpers;
using System.Text;

namespace RDCore.Tests.Cli;

/// <summary>
/// The pictures that a program's forms name by the path of a file: read from the folder of each form's project when it runs from its source, and carried by a
/// program that was built.
/// </summary>
[TestClass]
public sealed class ProgramPicturesTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-program-pictures");
    private static readonly string Library = Path.Combine(Path.GetTempPath(), "rdcore-program-pictures-lib");
    private static readonly byte[] Png = TestPictureFiles.Png(4, 4);
    private static readonly byte[] Other = TestPictureFiles.Png(6, 6);

    [ClassInitialize]
    public static void RegisterTheFormReader(TestContext _) => FormDesigner.Register(RDCore.Forms.Xaml.FormXamlDocumentReader.Instance);

    private static MockFileSystem Files() => new(new Dictionary<string, MockFileData>
    {
        [Path.Combine(Root, "assets", "logo.png")] = new(Png),
        [Path.Combine(Library, "assets", "logo.png")] = new(Other),
    });

    private static FormDescriptor Form(string picture)
        => FormDesigner.Read("Form1.rdform", "Attribute VB_Name = \"Form1\"\r\nOption Explicit\r\n", Encoding.UTF8.GetBytes(
            $"""<Form xmlns="https://rubberduckvba.ca/schemas/2026.1/rdforms" Name="Form1" Width="100" Height="100"><Image Name="imgLogo" Picture="{picture}" /></Form>"""),
            out _)!;

    private static EnvironmentSessionProvider Composed(MockFileSystem fileSystem, IReadOnlyList<ProgramPicture>? pictures = null)
    {
        var provider = new EnvironmentSessionProvider(RuntimeEnvironmentProfile.Default, fileSystem, NullLogger<EnvironmentSessionProvider>.Instance)
        {
            Pictures = pictures,
        };
        provider.Compose(new RDCoreProject(), SymbolUri.Root(Root));
        return provider;
    }

    private static Uri ModuleOf(string root, string name = "Form1") => SymbolUri.Module(root, name);

    [TestMethod]
    public void AFormRunFromItsSource_HasThePicturesOfItsOwnProjectsFolder()
    {
        using var provider = Composed(Files());

        CollectionAssert.AreEqual(Png, provider.Image.FormPictures!(ModuleOf(Root), Form("assets/logo.png")).Single().Content);
        CollectionAssert.AreEqual(Other, provider.Image.FormPictures!(ModuleOf(Library), Form("assets/logo.png")).Single().Content);
        Assert.IsEmpty(provider.Image.FormPictures!(ModuleOf(Root), Form("assets/none.png")));
    }

    // the source is there, and is not read: a built program has what its build read, and nothing else.
    [TestMethod]
    public void AFormOfABuiltProgram_HasThePicturesTheProgramCarries_AndReadsNoFile()
    {
        using var provider = Composed(Files(), [new ProgramPicture([ModuleOf(Root).AbsoluteUri], "assets/logo.png", Other)]);

        CollectionAssert.AreEqual(Other, provider.Image.FormPictures!(ModuleOf(Root), Form("assets/logo.png")).Single().Content);
        Assert.IsEmpty(provider.Image.FormPictures!(ModuleOf(Root, "Form2"), Form("assets/logo.png")));
    }

    [TestMethod]
    public void TheFormsOfAProgram_GiveEachFileOnce_AndTheProjectsAreToldApart()
    {
        using var provider = Composed(Files());
        provider.Image.DefineForm(ModuleOf(Root), Form("assets/logo.png"));
        provider.Image.DefineForm(ModuleOf(Root, "Form2"), Form("assets/logo.png"));
        provider.Image.DefineForm(ModuleOf(Library), Form("assets/logo.png"));

        var pictures = ProgramPictures.Of(Files(), provider.Image, out var problems);

        Assert.IsEmpty(problems);
        Assert.HasCount(2, pictures);
        var own = pictures.Single(picture => picture.Forms.Contains(ModuleOf(Root).AbsoluteUri));
        CollectionAssert.AreEquivalent(new[] { ModuleOf(Root).AbsoluteUri, ModuleOf(Root, "Form2").AbsoluteUri }, own.Forms.ToArray());
        CollectionAssert.AreEqual(Png, own.Content);
        CollectionAssert.AreEqual(Other, pictures.Single(picture => picture != own).Content);
    }

    // a path keeps the letters it is written with: it is looked up by them.
    [TestMethod]
    public void ThePicturesOfAProgram_AreReadBackFromItsImage()
    {
        var picture = new ProgramPicture([ModuleOf(Root).AbsoluteUri], "Assets/Logo.png", Png);

        var read = PlatformJson.Deserialize<ProgramPicture>(PlatformJson.Serialize(picture));

        CollectionAssert.AreEqual(picture.Forms.ToArray(), read.Forms.ToArray());
        Assert.AreEqual(picture.Path, read.Path);
        CollectionAssert.AreEqual(picture.Content, read.Content);
    }
}
