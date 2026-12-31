using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Pictures;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// The pictures of a Visual Basic 6.0 program's forms, hosted by RDForms, headless. A control takes a picture of the program's (<c>LoadPicture</c>), gives the
/// program its own picture back, and reads an empty picture once given <c>Nothing</c>; a picture set in the form's designer is read, given on and saved.
/// </summary>
// the active form is the UI thread's, which every RDForms window shares: a row that shows a form runs alone.
[TestClass]
[DoNotParallelize]
public sealed class VisualBasicFormPictureTests
{
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), $"rdcore-vb-form-pictures-{Guid.NewGuid():N}");

    [ClassInitialize]
    public static void WritePictures(TestContext _)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(Path.Combine(Folder, "pic.gif"), TestPictureFiles.Gif(7, 5));
        File.WriteAllBytes(Path.Combine(Folder, "other.gif"), TestPictureFiles.Gif(3, 4));
        File.WriteAllBytes(Path.Combine(Folder, "source.bmp"), Bitmap);
        File.WriteAllBytes(Path.Combine(Folder, "source.ico"), Icon);
    }

    private static readonly byte[] Bitmap = TestPictureFiles.Bitmap(6, 4);
    private static readonly byte[] Icon = TestPictureFiles.Icon(1, 16);

    // Form8's .frx: the form's Icon, then Image2's Picture.
    private static readonly byte[] Companion = [.. TestPictureFiles.FrxRecord(Icon), .. TestPictureFiles.FrxRecord(Bitmap)];

    // Form8, with an Icon of its own, Image2, an Image with a picture, and Image1, Image3 and Picture1, with none.
    private static readonly string Form8 = "VERSION 5.00\r\n"
        + "Begin VB.Form Form8 \r\n"
        + "   Caption         =   \"Form8\"\r\n"
        + "   ClientHeight    =   3195\r\n"
        + "   ClientWidth     =   4680\r\n"
        + "   Icon            =   \"Form8.frx\":0000\r\n"
        + "   Begin VB.Image Image1 \r\n"
        + "      Height          =   1500\r\n"
        + "   End\r\n"
        + "   Begin VB.Image Image2 \r\n"
        + $"      Picture         =   \"Form8.frx\":{12 + Icon.Length:X4}\r\n"
        + "   End\r\n"
        + "   Begin VB.Image Image3 \r\n"
        + "      Height          =   1500\r\n"
        + "   End\r\n"
        + "   Begin VB.PictureBox Picture1 \r\n"
        + "      TabIndex        =   0\r\n"
        + "   End\r\n"
        + "End\r\n"
        + "Attribute VB_Name = \"Form8\"\r\n"
        + "Attribute VB_GlobalNameSpace = False\r\n"
        + "Attribute VB_Creatable = False\r\n"
        + "Attribute VB_PredeclaredId = True\r\n"
        + "Attribute VB_Exposed = False\r\n"
        + "Option Explicit\r\n";

    [ClassCleanup]
    public static void DeletePictures() => Directory.Delete(Folder, recursive: true);

    // Form6, with Picture1, a PictureBox, Image1, an Image, and Label1, a Label, whose Picture is RDForms' own.
    private const string Form6 = "VERSION 5.00\r\n"
        + "Begin VB.Form Form6 \r\n"
        + "   Caption         =   \"Form6\"\r\n"
        + "   ClientHeight    =   3195\r\n"
        + "   ClientWidth     =   4680\r\n"
        + "   Begin VB.PictureBox Picture1 \r\n"
        + "      Height          =   1500\r\n"
        + "      Left            =   120\r\n"
        + "      TabIndex        =   0\r\n"
        + "      Top             =   120\r\n"
        + "      Width           =   1500\r\n"
        + "   End\r\n"
        + "   Begin VB.Image Image1 \r\n"
        + "      Height          =   1500\r\n"
        + "      Left            =   2400\r\n"
        + "      Top             =   120\r\n"
        + "      Width           =   1500\r\n"
        + "   End\r\n"
        + "   Begin VB.Label Label1 \r\n"
        + "      Caption         =   \"Label1\"\r\n"
        + "      Height          =   500\r\n"
        + "      Left            =   120\r\n"
        + "      TabIndex        =   1\r\n"
        + "      Top             =   2000\r\n"
        + "      Width           =   1500\r\n"
        + "   End\r\n"
        + "End\r\n"
        + "Attribute VB_Name = \"Form6\"\r\n"
        + "Attribute VB_GlobalNameSpace = False\r\n"
        + "Attribute VB_Creatable = False\r\n"
        + "Attribute VB_PredeclaredId = True\r\n"
        + "Attribute VB_Exposed = False\r\n"
        + "Option Explicit\r\n";

    private static string Program(string[] body, string form) => string.Join("\r\n",
    [
        "Attribute VB_Name = \"Program\"",
        "Option Explicit",
        $"Private Const D As String = \"{Folder}{Path.DirectorySeparatorChar}\"",
        "Public Sub Main()",
        "    Dim p As StdPicture, q As StdPicture",
        "    On Error Resume Next",
        $"    {form}.Show",
        "    DoEvents",
        .. body.Select(line => "    " + line),
        $"    Unload {form}",
        "End Sub",
        string.Empty,
    ]);

    private static ModuleWorkspace.WorkspaceLibraries Libraries
        => new ModuleWorkspace.WorkspaceLibraries([], VisualBasicFormLifecycleTests.Shipped) with { Outside = VisualBasicFormLifecycleTests.RDFormsWorld() };

    private static Task<string[]> RunAsync(params string[] body) => RunOnAsync("Form6", Form6, default, body);

    // a program of Form8, whose designer keeps pictures in its .frx.
    private static Task<string[]> RunWithDesignerPicturesAsync(params string[] body) => RunOnAsync("Form8", Form8, Companion, body);

    private static async Task<string[]> RunOnAsync(string name, string form, ReadOnlyMemory<byte> companion, string[] body)
    {
        var printed = await ModuleWorkspace.RunAsync(
            [], Program(body, name), Libraries, [(name, form, FormDesigner.Read(form, companion)!)], SupportedLanguages.VB6);
        return [.. printed.Where(line => !line.StartsWith("Resize ", StringComparison.Ordinal) && line != "Paint")];
    }

    [TestMethod]
    public async Task APictureSetInTheDesigner_IsReadAndGivenToAnotherControl()
    {
        var printed = await RunWithDesignerPicturesAsync(
            "Set p = Form8.Image2.Picture",
            "Debug.Print Err.Number & \" \" & (TypeOf p Is StdPicture) & \" \" & (TypeOf p Is Picture) & \" \" & (TypeOf p Is IPicture)",
            "Set Form8.Image1.Picture = Form8.Image2.Picture",
            "Debug.Print Err.Number & \" \" & (Form8.Image1.Picture Is Form8.Image2.Picture)",
            "Set Form8.Image3.DragIcon = Form8.Image2.Picture",
            "Debug.Print Err.Number & \" \" & (Form8.Image3.DragIcon Is Form8.Image2.Picture)",
            "Debug.Print Err.Number & \" \" & Form8.Icon.Type",
            "Debug.Print (Form8.Image1.Picture Is Nothing) & \" \" & TypeName(Form8.Image1.Picture)",
            "Debug.Print Form8.Picture1.Picture = 0");

        CollectionAssert.AreEqual(new[] { "0 True True False", "0 True", "0 True", "0 3", "False Picture", "True" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    public async Task SavePicture_OfAPictureOfTheFile_WritesTheFileLoadPictureWouldSave()
    {
        var printed = await RunWithDesignerPicturesAsync(
            "SavePicture Form8.Image2.Picture, D & \"designed.bmp\"",
            "SavePicture LoadPicture(D & \"source.bmp\"), D & \"loaded.bmp\"",
            "SavePicture Form8.Icon, D & \"designed.ico\"",
            "SavePicture LoadPicture(D & \"source.ico\"), D & \"loaded.ico\"",
            "Debug.Print Err.Number",
            "SavePicture Form8.Image3.Picture, D & \"none.bmp\"",
            "Debug.Print Err.Number");

        CollectionAssert.AreEqual(new[] { "0", "380" }, printed, string.Join(" | ", printed));
        CollectionAssert.AreEqual(Saved("loaded.bmp"), Saved("designed.bmp"));
        CollectionAssert.AreEqual(Saved("loaded.ico"), Saved("designed.ico"));
    }

    private static byte[] Saved(string name) => File.ReadAllBytes(Path.Combine(Folder, name));

    [TestMethod]
    [DataRow("Form6.Picture1", DisplayName = "a PictureBox")]
    [DataRow("Form6.Image1", DisplayName = "an Image")]
    [DataRow("Form6.Label1", DisplayName = "a Label")]
    [DataRow("Form6", DisplayName = "the form")]
    public async Task APictureSetToAControl_IsTheProgramsOwnPictureWhenItIsReadBack(string target)
    {
        var printed = await RunAsync(
            "Set p = LoadPicture(D & \"pic.gif\")",
            $"Set {target}.Picture = p",
            $"Debug.Print Err.Number & \" \" & ({target}.Picture Is p)");

        CollectionAssert.AreEqual(new[] { "0 True" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    public async Task APictureLetToAControl_IsTakenAsASetIs()
    {
        var printed = await RunAsync(
            "Set p = LoadPicture(D & \"pic.gif\")",
            "Form6.Picture1.Picture = p",
            "Debug.Print Err.Number & \" \" & (Form6.Picture1.Picture Is p)");

        CollectionAssert.AreEqual(new[] { "0 True" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    public async Task AnotherPicture_ReplacesTheFirst()
    {
        var printed = await RunAsync(
            "Set p = LoadPicture(D & \"pic.gif\")",
            "Set q = LoadPicture(D & \"other.gif\")",
            "Set Form6.Picture1.Picture = p",
            "Set Form6.Picture1.Picture = q",
            "Debug.Print Err.Number & \" \" & (Form6.Picture1.Picture Is q) & \" \" & (Form6.Picture1.Picture Is p)");

        CollectionAssert.AreEqual(new[] { "0 True False" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    [DataRow("Form6.Picture1", DisplayName = "a PictureBox")]
    [DataRow("Form6.Image1", DisplayName = "an Image")]
    [DataRow("Form6.Label1", DisplayName = "a Label")]
    [DataRow("Form6", DisplayName = "the form")]
    public async Task Nothing_TakesThePictureAway(string target)
    {
        var printed = await RunAsync(
            "Set p = LoadPicture(D & \"pic.gif\")",
            $"Set {target}.Picture = p",
            $"Set {target}.Picture = Nothing",
            $"Debug.Print Err.Number & \" \" & ({target}.Picture Is p)");

        CollectionAssert.AreEqual(new[] { "0 False" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    public async Task AnObjectThatIsNoPicture_IsATypeMismatch()
    {
        var printed = await RunAsync("Set Form6.Picture1.Picture = New Collection", "Debug.Print Err.Number");

        CollectionAssert.AreEqual(new[] { "13" }, printed, string.Join(" | ", printed));
    }

    // a Label's Picture is RDForms' own, which the Visual Basic library does not declare: the program reads it late bound, as a Variant.
    [TestMethod]
    public async Task APictureReadLateBound_IsAnEmptyPicture_WhereThePropertyHoldsNone()
    {
        var printed = await RunAsync(
            "Debug.Print TypeName(Form6.Label1.Picture) & \" \" & (Form6.Label1.Picture Is Nothing)",
            "Set p = LoadPicture(D & \"pic.gif\")",
            "Set Form6.Label1.Picture = p",
            "Set Form6.Label1.Picture = Nothing",
            "Debug.Print Err.Number & \" \" & TypeName(Form6.Label1.Picture)");

        CollectionAssert.AreEqual(new[] { "Picture False", "0 Picture" }, printed, string.Join(" | ", printed));
    }
}
