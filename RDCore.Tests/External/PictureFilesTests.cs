using RDCore.External.Forms.RDForms;
using RDCore.SDK.Workspace.Pictures;
using RDCore.Tests.Runtime.Pictures;
using System.Globalization;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.External;

/// <summary>
/// The pictures that a form names by the path of a file of its project: which file is opened, what is said of one that is not, and what is read again.
/// </summary>
[TestClass]
public sealed class PictureFilesTests
{
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "rdcore-pictures-ws");
    private static readonly byte[] Png = TestPictureFiles.Png(4, 4);

    private static string Document(string picture)
        => $"""<Form xmlns="https://rubberduckvba.ca/schemas/2026.1/rdforms" Name="Form1" Width="100" Height="100"><Image Name="imgLogo" Picture="{picture}" /></Form>""";

    private static MockFileSystem Files(params (string Path, MockFileData Content)[] files)
    {
        var fileSystem = new MockFileSystem();
        fileSystem.AddDirectory(Folder);
        foreach (var (path, content) in files)
        {
            fileSystem.AddFile(Path.Combine(Folder, path), content);
        }

        return fileSystem;
    }

    [TestMethod]
    [DataRow("assets/logo.png", DisplayName = "as its file is written")]
    [DataRow("assets\\logo.png", DisplayName = "with a backslash")]
    public void APictureOfTheProject_IsTheContentOfItsFile_UnderThePathTheFormWrites(string path)
    {
        var files = new PictureFiles(Files((Path.Combine("assets", "logo.png"), new MockFileData(Png))), Folder);

        var picture = files.PicturesOf(Document(path), out var problems).Single();

        Assert.IsEmpty(problems);
        Assert.AreEqual(path, picture.Path);
        CollectionAssert.AreEqual(Png, picture.Content);
    }

    // the files refused are there: what is refused is the path.
    [TestMethod]
    [DataRow("assets/none.png", DisplayName = "no such file")]
    [DataRow("../logo.png", DisplayName = "out of the folder")]
    [DataRow("//host/logo.png", DisplayName = "another machine")]
    [DataRow("/logo.png", DisplayName = "from the root")]
    [DataRow("https://host/logo.png", DisplayName = "a web address")]
    public void APathThatNamesNoFileOfTheProject_IsNoPicture_AndTheProblemNamesIt(string path)
    {
        var files = new PictureFiles(Files((Path.Combine("..", "logo.png"), new MockFileData(Png)), ("logo.png", new MockFileData(Png))), Folder);

        var pictures = files.PicturesOf(Document(path), out var problems);

        Assert.IsEmpty(pictures);
        Assert.Contains(path, problems.Single());
        Assert.Contains("imgLogo.Picture", problems.Single());
    }

    [TestMethod]
    public void AFileOverTheLimit_IsRefused_AndNoMoreOfItIsReadThanTellsSo()
    {
        var files = new PictureFiles(Files(("big.png", new MockFileData([.. Png, .. new byte[PictureHeader.MaxBytes + 100]]))), Folder);

        var content = files.NewReading()("big.png", out _);
        _ = files.PicturesOf(Document("big.png"), out var problems);

        Assert.AreEqual(PictureHeader.MaxBytes + 1, content!.Length);
        Assert.Contains("big.png", problems.Single());
    }

    [TestMethod]
    [DataRow("en")]
    [DataRow("fr")]
    public void AFileThatCannotBeRead_IsNoPicture_AndTheProblemNamesIt_InTheReadersLanguage(string culture)
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            var files = new PictureFiles(Files(("held.png", new MockFileData(Png) { AllowedFileShare = FileShare.None })), Folder);

            Assert.IsNull(files.NewReading()("held.png", out var problem));

            Assert.AreEqual(string.Format(CultureInfo.InvariantCulture, ExternalMessagesIn(culture), "held.png"), problem);
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    private static string ExternalMessagesIn(string culture)
        => RDCore.External.ExternalMessages.ResourceManager.GetString("PictureUnreadable", CultureInfo.GetCultureInfo(culture))!;

    // the next reading is given the same array, which the drawn form does not decode again; a file that changed is read again.
    [TestMethod]
    public void AFile_IsReadAgainOnlyOnceItChanges()
    {
        var fileSystem = Files(("logo.png", new MockFileData(Png)));
        var files = new PictureFiles(fileSystem, Folder);

        var first = files.NewReading()("logo.png", out _);
        var second = files.NewReading()("logo.png", out _);
        fileSystem.File.WriteAllBytes(Path.Combine(Folder, "logo.png"), TestPictureFiles.Png(9, 9));
        fileSystem.File.SetLastWriteTimeUtc(Path.Combine(Folder, "logo.png"), new DateTime(2040, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var changed = files.NewReading()("logo.png", out _);

        Assert.AreSame(first, second);
        CollectionAssert.AreEqual(TestPictureFiles.Png(9, 9), changed);
    }

    // what was kept of a file is not shown once the file is gone.
    [TestMethod]
    public void AFileThatIsDeleted_IsNoPictureAnymore()
    {
        var fileSystem = Files(("logo.png", new MockFileData(Png)));
        var files = new PictureFiles(fileSystem, Folder);
        Assert.IsNotNull(files.NewReading()("logo.png", out _));

        fileSystem.File.Delete(Path.Combine(Folder, "logo.png"));

        Assert.IsNull(files.NewReading()("logo.png", out var problem));
        Assert.IsNotNull(problem);
    }

    [TestMethod]
    [DataRow(".rdproj", "", DisplayName = "the folder of the project file above the form")]
    [DataRow("Old.vbp", "", DisplayName = "the folder of a Visual Basic 6.0 project")]
    [DataRow(null, "src", DisplayName = "no project file: the form's own folder")]
    public void TheProjectsFolder_OfAForm_IsTheNearestWithAProjectFile(string? projectFile, string expected)
    {
        var fileSystem = Files((Path.Combine("src", "Form1.xaml"), new MockFileData("")));
        if (projectFile is not null)
        {
            fileSystem.AddFile(Path.Combine(Folder, projectFile), new MockFileData(""));
        }

        var folder = PictureFiles.ProjectFolderOf(fileSystem, new Uri(Path.Combine(Folder, "src", "Form1.xaml")));

        Assert.IsTrue(RDCore.SDK.Workspace.WorkspacePaths.Same(Path.Combine(Folder, expected), folder!), folder);
    }

    [TestMethod]
    public void ADocumentThatIsNoFile_HasNoProjectFolder()
        => Assert.IsNull(PictureFiles.ProjectFolderOf(new MockFileSystem(), new Uri("untitled:Form1.xaml")));
}
