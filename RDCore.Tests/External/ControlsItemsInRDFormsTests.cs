using NSubstitute;
using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.External.Native;
using RDCore.Forms.Xaml;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Stdole;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Pictures;
using RDCore.Tests.Workspace.Forms;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;

namespace RDCore.Tests.External;

/// <summary>
/// The items of a form's <c>Controls</c>, on each kind of form that RDForms hosts, a VB6 form and an RDForms form: a value given to one without <c>Set</c> goes to its default member
/// (<strong>MS-VBAL §5.4.3.8</strong>), and one that is removed takes what the form held for it.
/// </summary>
[TestClass]
public sealed class ControlsItemsInRDFormsTests
{
    private const string FormName = "View";

    // Text1, CheckBox1, and Nobody, which has no default member: a control array on the VB6 form, an ImageList on the RDForms form.
    private const string VisualBasicDesigner =
        "VERSION 5.00\r\nBegin VB.Form View \r\n   Caption         =   \"View\"\r\n   ClientHeight    =   3195\r\n   ClientWidth     =   4680\r\n"
        + "   Begin VB.TextBox Text1 \r\n      TabIndex        =   0\r\n   End\r\n"
        + "   Begin VB.CheckBox CheckBox1 \r\n      TabIndex        =   1\r\n   End\r\n"
        + "   Begin VB.TextBox Nobody \r\n      Index           =   0\r\n      TabIndex        =   2\r\n   End\r\n"
        + "End\r\nAttribute VB_Name = \"View\"\r\nAttribute VB_PredeclaredId = True\r\n";

    internal const string RDFormsDesigner =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"2\" Name=\"View\" Caption=\"View\">\n"
        + "  <TextBox Name=\"Text1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"20\" TabIndex=\"0\" />\n"
        + "  <CheckBox Name=\"CheckBox1\" Left=\"8\" Top=\"40\" Width=\"81\" Height=\"20\" TabIndex=\"1\" />\n"
        + "  <ImageList Name=\"Nobody\" />\n"
        + "</Form>\n";

    // the form of a kind, with its code, and the project's libraries and language. A UserForm's controls are added, in the order of the others'.
    internal static ((string, string, FormDescriptor) Form, ModuleWorkspace.WorkspaceLibraries Libraries, SupportedLanguage Language) Of(
        FormDesignerKind kind, params string[] code)
    {
        var written = string.Join("\r\n", ["Option Explicit", .. code, ""]);
        var libraries = new ModuleWorkspace.WorkspaceLibraries([], VisualBasicFormLifecycleTests.Shipped, Outside: VisualBasicFormLifecycleTests.RDFormsWorld());
        return kind == FormDesignerKind.VisualBasic6
            ? ((FormName, VisualBasicDesigner + written, FormDesigner.Read(VisualBasicDesigner)!), libraries, SupportedLanguages.VB6)
            : ((FormName, "Attribute VB_Name = \"View\"\r\nAttribute VB_PredeclaredId = True\r\n" + written, FormXamlDocumentReader.DescriptorOf(RDFormsDesigner)),
                libraries, SupportedLanguages.VB6);
    }

    private static string Program(params string[] main)
        => string.Join("\r\n", ["Attribute VB_Name = \"Program\"", "Option Explicit", "Public Sub Main()", .. main, "End Sub", ""]);

    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6, VBExecutionEngine.Compiled)]
    [DataRow(FormDesignerKind.VisualBasic6, VBExecutionEngine.Interpreter)]
    [DataRow(FormDesignerKind.RDForms, VBExecutionEngine.Compiled)]
    [DataRow(FormDesignerKind.RDForms, VBExecutionEngine.Interpreter)]
    public async Task AValueGivenToAControl_ThroughItsForm_IsItsDefaultMembers(FormDesignerKind kind, VBExecutionEngine engine)
    {
        var box = kind == FormDesignerKind.VisualBasic6 ? "vbChecked" : "True";
        var (form, libraries, language) = Of(kind,
            "Public Sub Give()", "    Dim i As Long, late As Object",
            "    i = 1: Me.Controls(\"Text\" & i) = \"by name\": Debug.Print Me.Controls(\"Text1\")",
            "    Me.Controls(0) = \"by index\": Debug.Print Me.Controls(\"Text1\")",
            "    Me.Controls.Item(\"Text1\") = \"by Item\": Debug.Print Me!Text1",
            "    Set late = Me: late.Controls(\"Text1\") = \"late\": Debug.Print late.Controls(\"Text1\")",
            "    Set late = Me.Controls: late(\"Text1\") = \"\": Debug.Print Len(Me!Text1)",
            $"    Me.Controls(\"CheckBox1\") = {box}: Debug.Print Me.Controls(\"CheckBox1\").Value = {box}",
            "    On Error Resume Next",
            "    Me.Controls(\"Nobody\") = \"a\": Debug.Print Err.Number",
            "End Sub");
        string[] printed = [];
        await ModuleWorkspace.InspectAsync([], Program("View.Give", "Unload View"), (_, result, _) =>
        {
            printed = [.. result.Output.Select(line => line.Trim()), .. result.ErrorMessage is { Length: > 0 } message ? new[] { message } : []];
            return Task.CompletedTask;
        }, libraries: libraries, language: language, engine: engine, forms: [form]);

        Assert.AreEqual("by name | by index | by Item | late | 0 | True | 438", string.Join(" | ", printed));
    }

    // an element of a control array, late bound through its form and through the array.
    [TestMethod]
    public void AValueGivenToAnElementOfAControlArray_IsItsDefaultMembers()
    {
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var form = host.Create(new FormDefinition(FormName, ReadOnlyMemory<byte>.Empty) { Kind = FormDesignerKind.VisualBasic6, DesignerText = VisualBasicDesigner });
        try
        {
            Let(host, form, "Nobody", (short)0, "through the form");
            Assert.AreEqual("through the form", Read());

            Let(host, Get(host, form, "Nobody")!, "[DISPID=0]", (short)0, "through the array");
            Assert.AreEqual("through the array", Read());
        }
        finally
        {
            host.Destroy(form);
        }

        object? Read() => Get(host, Get(host, form, "Nobody", (short)0)!, "Text");
    }

    // a program that adds and removes controls would keep every picture and font it gave them, for as long as the form is there.
    [TestMethod]
    [DataRow(FormDesignerKind.RDForms, "RDForms.Image", "Picture")]
    [DataRow(FormDesignerKind.RDForms, "RDForms.TextBox", "Font")]
    public void AControlThatIsRemoved_LetsGoOfWhatTheProgramGaveIt(FormDesignerKind kind, string progId, string property)
    {
        var session = Substitute.For<ISessionObjectHost>();
        var given = new SessionObjectReference("given", session)
        {
            Picture = property == "Picture" ? new SessionPicture(TestPictureFiles.Gif(7, 5), 7, 5, IsNew: false) : null,
            Font = property == "Font" ? SessionFont.Of(new StdFontObject()) : null,
        };
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var form = host.Create(new FormDefinition(FormName, ReadOnlyMemory<byte>.Empty) { Kind = kind, DesignerText = RDFormsDesigner });
        try
        {
            var controls = Get(host, form, "Controls")!;
            var added = host.Server.Invoke(controls, "Add", AutomationInvocation.Method, [progId, "Added"], [false, false], CultureInfo.InvariantCulture)!;
            _ = host.Server.Invoke(added, property, AutomationInvocation.Set, [given], [false], CultureInfo.InvariantCulture);
            session.DidNotReceive().Release("given", Arg.Any<int>());

            _ = host.Server.Invoke(controls, "Remove", AutomationInvocation.Method, ["Added"], [false], CultureInfo.InvariantCulture);

            session.Received(1).Release("given", 1);
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // an external host holds what it hands over until the session lets go of it, and the form with its collection: a program that makes forms would keep them all.
    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6)]
    [DataRow(FormDesignerKind.RDForms)]
    public async Task AFormsControls_AreHeldAsLongAsTheForm_AndLetGoOfWithIt(FormDesignerKind kind)
    {
        var (automation, forms) = RDFormsHosting.Compose(UnavailableAutomationServer.Instance, UnavailableFormHost.Instance,
            ProgramCoercion.Of, new FormsOptions { Headless = true });
        var released = new ConcurrentQueue<object>();
        using var external = ExternalHosts.InThisProcess(Releases.Of(automation, released), forms);
        var servers = new RemoteAutomationServer(external);
        var (form, libraries, language) = Of(kind);
        string[] printed = [];
        await ModuleWorkspace.InspectAsync([], Program(
            "Dim f As View", "Set f = New View", "Debug.Print Len(f.Caption) > 0", "Unload f", "Set f = Nothing"), (_, result, _) =>
        {
            printed = [.. result.Output.Select(line => line.Trim()), result.ErrorMessage ?? ""];
            return Task.CompletedTask;
        }, libraries: libraries with { Outside = new ExternalWorld(servers, UnavailableNativeLibraryHost.Instance) { Forms = servers, Host = external } },
            language: language, forms: [form]);

        Assert.AreEqual("True", string.Join(" ", printed).Trim());
        Assert.AreEqual(1, released.OfType<RDFormsControls>().Count(), "the form's Controls, let go of");
    }

    // an automation server that says what is let go of.
    public class Releases : DispatchProxy
    {
        private IAutomationServer _server = null!;
        private ConcurrentQueue<object> _released = null!;

        internal static IAutomationServer Of(IAutomationServer server, ConcurrentQueue<object> released)
        {
            var proxy = Create<IAutomationServer, Releases>();
            ((Releases)(object)proxy)._server = server;
            ((Releases)(object)proxy)._released = released;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            if (method!.Name == "Release")
            {
                _released.Enqueue(arguments![0]!);
            }

            return method.Invoke(_server, BindingFlags.DoNotWrapExceptions, null, arguments, null);
        }
    }

    private static object? Get(RDFormsFormHost host, object target, string member, params object?[] arguments)
        => host.Server.Invoke(target, member, AutomationInvocation.Get, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

    private static void Let(RDFormsFormHost host, object target, string member, params object?[] arguments)
        => host.Server.Invoke(target, member, AutomationInvocation.Let, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);
}
