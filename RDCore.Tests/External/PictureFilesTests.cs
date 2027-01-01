using RDCore.External.Forms.RDForms;
using RDCore.Forms.Model;
using RDCore.Forms.Xaml;
using RDCore.SDK.Workspace.Pictures;
using RDCore.Tests.Runtime.Pictures;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using System.Globalization;
using System.IO.Abstractions;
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

    // what a form that names one picture is given for it.
    private static byte[]? Read(PictureFiles files, string path, out string? problem)
    {
        (byte[]? content, string? said) = (null, null);
        _ = files.Read(open =>
        {
            content = open(path, out said);
            return FormXaml.Read(Document(path));
        });
        problem = said;
        return content;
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

        var content = Read(files, "big.png", out _);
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

            Assert.IsNull(Read(files, "held.png", out var problem));

            Assert.AreEqual(string.Format(CultureInfo.InvariantCulture, ExternalMessagesIn(culture), "held.png"), problem);
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    [TestMethod]
    [DataRow("empty.png", DisplayName = "the file itself")]
    [DataRow("link.png", DisplayName = "what a link leads to")]
    public void AFileWithNoLength_IsNotOpened_AndTheProblemNamesIt(string path)
    {
        var onDisk = Files(("empty.png", new MockFileData([])));
        _ = onDisk.File.CreateSymbolicLink(Path.Combine(Folder, "link.png"), Path.Combine(Folder, "empty.png"));
        var opened = Substitute.For<IFile>();
        opened.Exists(Arg.Any<string>()).Returns(true);

        Assert.IsNull(Read(new PictureFiles(With(onDisk, opened), Folder), path, out var problem));

        Assert.Contains(path, problem!);
        opened.DidNotReceiveWithAnyArgs().Open(default!, default, default, default);
    }

    // a file that is a link to one of the project is read as any other.
    [TestMethod]
    public void ALinkToAFile_IsThePictureOfThatFile()
    {
        var fileSystem = Files(("logo.png", new MockFileData(Png)));
        _ = fileSystem.File.CreateSymbolicLink(Path.Combine(Folder, "link.png"), Path.Combine(Folder, "logo.png"));
        var opened = Substitute.For<IFile>();
        opened.Exists(Arg.Any<string>()).Returns(true);
        opened.GetAttributes(Arg.Any<string>()).Returns(FileAttributes.ReparsePoint);
        opened.Open(Path.Combine(Folder, "link.png"), FileMode.Open, FileAccess.Read, Arg.Any<FileShare>())
            .Returns(_ => fileSystem.File.OpenRead(Path.Combine(Folder, "logo.png")));

        CollectionAssert.AreEqual(Png, Read(new PictureFiles(With(fileSystem, opened), Folder), "link.png", out _));
    }

    [TestMethod]
    [DataRow(typeof(IOException))]
    [DataRow(typeof(UnauthorizedAccessException))]
    [DataRow(typeof(NotSupportedException))]
    public void AFileThatFailsToOpen_IsNoPicture_WhateverTheReason(Type failure)
    {
        var opened = Substitute.For<IFile>();
        opened.Exists(Arg.Any<string>()).Returns(true);
        opened.Open(default!, default, default, default).ThrowsForAnyArgs((Exception)Activator.CreateInstance(failure)!);

        var files = new PictureFiles(With(Files(("logo.png", new MockFileData(Png))), opened), Folder);

        Assert.IsEmpty(files.PicturesOf(Document("logo.png"), out var problems));
        Assert.Contains("logo.png", problems.Single());
    }

    // the files of one file system, opened by another.
    private static IFileSystem With(MockFileSystem files, IFile opened)
    {
        var fileSystem = Substitute.For<IFileSystem>();
        fileSystem.File.Returns(opened);
        fileSystem.FileInfo.Returns(files.FileInfo);
        fileSystem.Directory.Returns(files.Directory);
        fileSystem.Path.Returns(files.Path);
        return fileSystem;
    }

    private static string ExternalMessagesIn(string culture)
        => RDCore.External.ExternalMessages.ResourceManager.GetString("PictureUnreadable", CultureInfo.GetCultureInfo(culture))!;

    // the next reading is given the same array, which the drawn form does not decode again; a file that changed is read again.
    [TestMethod]
    public void AFile_IsReadAgainOnlyOnceItChanges()
    {
        var fileSystem = Files(("logo.png", new MockFileData(Png)));
        var files = new PictureFiles(fileSystem, Folder);

        var first = Read(files, "logo.png", out _);
        var second = Read(files, "logo.png", out _);
        fileSystem.File.WriteAllBytes(Path.Combine(Folder, "logo.png"), TestPictureFiles.Png(9, 9));
        fileSystem.File.SetLastWriteTimeUtc(Path.Combine(Folder, "logo.png"), new DateTime(2040, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var changed = Read(files, "logo.png", out _);

        Assert.AreSame(first, second);
        CollectionAssert.AreEqual(TestPictureFiles.Png(9, 9), changed);
    }

    // what was kept of a file is not shown once the file is gone.
    [TestMethod]
    public void AFileThatIsDeleted_IsNoPictureAnymore()
    {
        var fileSystem = Files(("logo.png", new MockFileData(Png)));
        var files = new PictureFiles(fileSystem, Folder);
        Assert.IsNotNull(Read(files, "logo.png", out _));

        fileSystem.File.Delete(Path.Combine(Folder, "logo.png"));

        Assert.IsNull(Read(files, "logo.png", out var problem));
        Assert.IsNotNull(problem);
    }

    // ---- whether the files changed since ----

    private static readonly DateTime Written = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static MockFileData Picture(byte[] content, int day = 0) => new(content) { LastWriteTime = Written.AddDays(day) };

    // what is at the path when the form is read, and what is there later; null for no file.
    private static IEnumerable<object?[]> Changes =>
    [
        ["the same file", Picture(Png), Picture(Png), false],
        ["written again, as long", Picture(Png), Picture(Png, day: 1), true],
        ["longer, of the same time", Picture(Png), Picture([.. Png, 0]), true],
        ["gone", Picture(Png), null, true],
        ["there, and was not", null, Picture(Png), true],
        ["still not there", null, null, false],
        ["still empty", Picture([]), Picture([]), false],
        ["no longer empty, of the same time", Picture([]), Picture(Png), true],
    ];

    [TestMethod]
    [DynamicData(nameof(Changes))]
    public void AFile_HasChanged_OnceTheFormWouldShowAnother(string change, MockFileData? before, MockFileData? after, bool expected)
    {
        var fileSystem = before is null ? Files() : Files(("logo.png", before));
        var files = new PictureFiles(fileSystem, Folder);
        _ = Read(files, "logo.png", out _);

        var file = Path.Combine(Folder, "logo.png");
        fileSystem.RemoveFile(file);
        if (after is not null)
        {
            fileSystem.AddFile(file, after);
        }

        Assert.AreEqual(expected, files.HasChanged(), change);
        _ = Read(files, "logo.png", out _);
        Assert.IsFalse(files.HasChanged(), "once it is read again");
    }

    [TestMethod]
    public void AFileThatCouldNotBeRead_HasChanged()
    {
        var files = new PictureFiles(Files(("held.png", new MockFileData(Png) { AllowedFileShare = FileShare.None })), Folder);
        _ = Read(files, "held.png", out _);

        Assert.IsTrue(files.HasChanged());
    }

    // the time and the length of a link are its own.
    [TestMethod]
    public void ALink_HasChanged()
    {
        var file = Path.Combine(Folder, "logo.png");
        var fileSystem = Files(("logo.png", Picture(Png)));
        var files = new PictureFiles(fileSystem, Folder);
        _ = Read(files, "logo.png", out _);

        fileSystem.GetFile(file).Attributes |= FileAttributes.ReparsePoint;

        Assert.IsTrue(files.HasChanged());
    }

    // a designer that shows the text already gives the reading it has, and asks for no file.
    [TestMethod]
    public void AFormThatIsNotReadAgain_StillHasItsFiles()
    {
        var fileSystem = Files(("logo.png", Picture(Png)));
        var files = new PictureFiles(fileSystem, Folder);
        FormXamlRead ReadLogo(FormPictureOpener open) => FormXaml.Read(Document("logo.png"), open);
        var shown = files.Read(ReadLogo);

        Assert.AreSame(shown, files.Read(_ => shown));
        fileSystem.RemoveFile(Path.Combine(Folder, "logo.png"));

        Assert.IsTrue(files.HasChanged());
    }

    [TestMethod]
    public void AFormThatNamesNoPicture_HasNoFilesThatChange_WhateverTheFormBeforeItNamed()
    {
        var fileSystem = Files(("logo.png", Picture(Png)));
        var files = new PictureFiles(fileSystem, Folder);
        _ = Read(files, "logo.png", out _);

        _ = files.Read(_ => FormXaml.Read(Document("logo.png")));
        fileSystem.RemoveFile(Path.Combine(Folder, "logo.png"));

        Assert.IsFalse(files.HasChanged());
    }

    // it is only asked its time and its length.
    [TestMethod]
    public void WhetherAFileChanged_IsAskedWithoutOpeningIt()
    {
        var onDisk = Files(("logo.png", Picture(Png)));
        var opened = Substitute.For<IFile>();
        opened.Exists(Arg.Any<string>()).Returns(true);
        opened.GetLastWriteTimeUtc(Arg.Any<string>()).Returns(Written);
        opened.Open(default!, default, default, default).ReturnsForAnyArgs(_ => onDisk.File.OpenRead(Path.Combine(Folder, "logo.png")));
        var files = new PictureFiles(With(onDisk, opened), Folder);
        Assert.IsNotNull(Read(files, "logo.png", out _));
        opened.ClearReceivedCalls();

        Assert.IsFalse(files.HasChanged());

        opened.DidNotReceiveWithAnyArgs().Open(default!, default, default, default);
    }
}
