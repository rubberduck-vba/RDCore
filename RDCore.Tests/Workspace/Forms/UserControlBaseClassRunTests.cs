using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// What a UserControl's code calls by the name of its base class (<c>UserControl.BackColor</c>, <c>With UserControl</c>): the base class's member, on the
/// control, whatever the control declares by that name. The platform hosts no UserControl: a <c>VB</c> library of the tests answers its base class's members.
/// The interpreter runs a <c>With UserControl</c> block in a compiled run too. A control of the designer can't be created, which is error 429 however the
/// control is reached.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class UserControlBaseClassRunTests
{
    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    // Ctl has a Text1 in its designer, and declares a BackColor, a Cls, a Property Let of Tag and of Ambient, and a Property Get Items of its own.
    // `|` ends a line of the statements.
    private static string Control(string statements)
        => Lines(["VERSION 5.00", "Begin VB.UserControl Ctl ", "   ClientHeight    =   500",
            "   Begin VB.TextBox Text1 ", "      Height          =   375", "   End", "End", "Attribute VB_Name = \"Ctl\"", "Option Explicit",
            "Private BackColor As Long",
            "Public Sub Cls()", "Debug.Print \"own Cls\"", "End Sub",
            "Public Property Let Tag(ByVal Value As Long)", "Debug.Print \"own Tag\"", "End Property",
            "Public Property Let Ambient(ByVal Value As Long)", "Debug.Print \"own Ambient\"", "End Property",
            "Public Property Get Items() As Object", "Debug.Print \"own Items\"", "End Property",
            "Public Sub Probe()", .. statements.Split('|'), "End Sub"]);

    [TestMethod]
    [DataRow("BackColor = 5|UserControl.BackColor = 255|Debug.Print BackColor|Debug.Print UserControl.BackColor", new[] { "5", "255" },
        DisplayName = "let and read")]
    [DataRow("With UserControl|.BackColor = 7|Debug.Print .BackColor|End With|Debug.Print BackColor|Debug.Print UserControl.BackColor",
        new[] { "7", "0", "7" }, DisplayName = "let and read in a With block")]
    [DataRow("Cls|UserControl.Cls|UserControl.Size 3, 4|Debug.Print UserControl.Log", new[] { "own Cls", "Cls Size:3:4" }, DisplayName = "called")]
    [DataRow("With UserControl|.Cls|.Size 3, 4|Debug.Print .Log|End With", new[] { "Cls Size:3:4" }, DisplayName = "called in a With block")]
    [DataRow("Tag = 1|UserControl.Tag = 2|With UserControl|.Tag = 3|End With|Debug.Print UserControl.Log", new[] { "own Tag", "Tag:2 Tag:3" },
        DisplayName = "a property the control declares a Let of")]
    [DataRow("Set UserControl.Font = Nothing|With UserControl|Set .Font = Nothing|End With|Debug.Print UserControl.Log", new[] { "Font Font" },
        DisplayName = "Set")]
    [DataRow("ForeColor = 6|Set Font = Nothing|Debug.Print UserControl.Log", new[] { "ForeColor:6 Font" }, DisplayName = "Let and Set by the bare name")]
    [DataRow("UserControl.Line (1, 2)-(3, 4)|With UserControl|.Line (1, 2)-(3, 4)|End With|Debug.Print UserControl.Log", new[] { "Line Line" },
        DisplayName = "a graphics statement")]
    [DataRow("On Error Resume Next|With UserControl|.Ambient = 1|End With|Debug.Print Err.Number", new[] { "424" },
        DisplayName = "a Let of a property the base class has no Let of, and the control has")]
    [DataRow("On Error Resume Next|With UserControl|.Items(1) = 5|End With|Debug.Print Err.Number", new[] { "91" },
        DisplayName = "a Let through what a property returns, which the control declares too")]
    [DataRow("Dim o As Object|On Error Resume Next|Set o = Text1|Debug.Print Err.Number|Err.Clear|Set o = UserControl.Text1|Debug.Print Err.Number",
        new[] { "429", "429" }, DisplayName = "a control of the designer")]
    [DataRow("Dim o As Object|On Error Resume Next|With UserControl|Set o = .Text1|Debug.Print Err.Number|Err.Clear|.Text1.Text = \"a\"" +
        "|Debug.Print Err.Number|End With",
        new[] { "429", "429" }, DisplayName = "a control of the designer in a With block")]
    [DataRow("Debug.Print UserControl!Text1|Debug.Print UserControl(\"Text1\")", new[] { "item Text1", "item Text1" }, DisplayName = "the default member")]
    [DataRow("Debug.Print UserControl Is Nothing|Debug.Print UserControl Is Me", new[] { "False", "True" }, DisplayName = "compared by Is")]
    [DataRow("With Me|.Cls|End With|Debug.Print UserControl.Log", new[] { "own Cls", "" }, DisplayName = "a With block of Me")]
    public async Task AMemberOfTheBaseClass_IsCalledOnTheControl_AndTheControlsOwnIsNot(string statements, string[] expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            using var running = CompiledExecution.Running(engine);
            var source = Control(statements);

            var printed = await ModuleWorkspace.RunAsync(
                [], Lines("Attribute VB_Name = \"Program\"", "Public Sub Main()", "Dim c As New Ctl", "c.Probe", "End Sub"),
                BaseClassLibrary.Libraries, [("Ctl", source, FormDesigner.Read(source)!)]);

            CollectionAssert.AreEqual(expected, printed, $"{engine}: {string.Join(" | ", printed)}");
        }
    }

    // the VB library, whose UserControl keeps its BackColor and a Log of its other calls, for each session.
    private sealed class BaseClassLibrary : IExtensionLibraryFactory
    {
        private const string Name = "VB";

        private static readonly LibraryDescription Description = new()
        {
            Name = Name,
            Classes =
            [
                new ClassDescription
                {
                    Name = "UserControl",
                    Members =
                    [
                        new MemberDescription { Name = "BackColor", Kind = MemberKind.PropertyGet, Type = "Long" },
                        new MemberDescription { Name = "BackColor", Kind = MemberKind.PropertyLet, Parameters = [Value("Value", "Long")] },
                        new MemberDescription { Name = "Tag", Kind = MemberKind.PropertyLet, Parameters = [Value("Value", "Long")] },
                        new MemberDescription { Name = "ForeColor", Kind = MemberKind.PropertyGet, Type = "Long" },
                        new MemberDescription { Name = "ForeColor", Kind = MemberKind.PropertyLet, Parameters = [Value("Value", "Long")] },
                        new MemberDescription { Name = "Font", Kind = MemberKind.PropertyGet, Type = "Object" },
                        new MemberDescription { Name = "Font", Kind = MemberKind.PropertySet, Parameters = [Value("Value", "Object")] },
                        // a value and an object that are assigned through, with no Let: Ambient holds no object, and Items holds Nothing.
                        new MemberDescription { Name = "Ambient", Kind = MemberKind.PropertyGet, Type = "Variant" },
                        new MemberDescription { Name = "Items", Kind = MemberKind.PropertyGet, Type = "Object" },
                        new MemberDescription { Name = "Log", Kind = MemberKind.PropertyGet, Type = "String" },
                        new MemberDescription { Name = "_Default", Kind = MemberKind.PropertyGet, Type = "String", DispId = 0,
                            Parameters = [Value("Name", "String")] },
                        new MemberDescription { Name = "Cls", Kind = MemberKind.Method },
                        new MemberDescription
                        {
                            Name = "Line",
                            Kind = MemberKind.Method,
                            Parameters =
                            [
                                Value("Flags", "Integer"), Value("X1", "Single"), Value("Y1", "Single"), Value("X2", "Single"), Value("Y2", "Single"),
                                Value("Color", "Long"),
                            ],
                        },
                        new MemberDescription { Name = "Size", Kind = MemberKind.Method, Parameters = [Value("Width", "Long"), Value("Height", "Long")] },
                    ],
                },
                new ClassDescription
                {
                    Name = "TextBox",
                    Members =
                    [
                        new MemberDescription { Name = "Text", Kind = MemberKind.PropertyGet, Type = "String" },
                        new MemberDescription { Name = "Text", Kind = MemberKind.PropertyLet, Parameters = [Value("Value", "String")] },
                    ],
                },
            ],
        };

        public static ModuleWorkspace.WorkspaceLibraries Libraries => new(
            [Name], new InMemoryLibrarySource(Description), Outside: MachineExternal.World with
            {
                Forms = NoUserControls(),
                ExtensionLibraries =
                [
                    new LoadedExtensionLibrary(
                        "Tests", new ExtensionLibrary(Name, "A library of the tests.", "RDCore.Tests.dll", nameof(BaseClassLibrary)), new BaseClassLibrary()),
                ],
            });

        // a form host that hosts Visual Basic 6.0 forms, and no UserControl: REGDB_E_CLASSNOTREG, which is error 429.
        private static IFormHost NoUserControls()
        {
            var forms = Substitute.For<IFormHost>();
            forms.HostsVisualBasic6Forms.Returns(true);
            forms.When(host => host.Create(Arg.Any<FormDefinition>())).Do(_ => throw new AutomationException(unchecked((int)0x80040154)));
            return forms;
        }

        private static ParameterDescription Value(string name, string type) => new() { Name = name, Type = type, IsByVal = true };

        public IExternalCallProvider Create(IRuntimeSession session, IExtensionRuntime runtime) => new Provider();

        private sealed class Provider : IExternalCallProvider
        {
            private readonly List<string> _log = [];
            private int _backColor;

            public bool CanDispatch(ExternalCallRequest request)
                => request.Member.GetProperty(SymbolProperties.ExternalTarget)?.StartsWith($"{Name}.UserControl.", StringComparison.Ordinal) == true;

            // the first argument is the object the member is called on.
            public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
            {
                switch (request.Member)
                {
                    case VBPropertyGetMemberSymbol { Name: "BackColor" }:
                        return RuntimeSemanticsEvaluationResult.Success(new VBLongValue(_backColor));

                    case VBPropertyGetMemberSymbol { Name: "Ambient" }:
                        return RuntimeSemanticsEvaluationResult.Success(new VBLongValue(1));

                    case VBPropertyGetMemberSymbol { Name: "Items" }:
                        return RuntimeSemanticsEvaluationResult.Success(VBObjectValue.Nothing);

                    case VBPropertyGetMemberSymbol { Name: "Log" }:
                        return RuntimeSemanticsEvaluationResult.Success(new VBStringValue(string.Join(" ", _log)));

                    case VBPropertyGetMemberSymbol { Name: "_Default" }:
                        return RuntimeSemanticsEvaluationResult.Success(new VBStringValue($"item {request.Arguments[1].BoxedValue}"));

                    case VBPropertyLetMemberSymbol { Name: "BackColor" }:
                        _backColor = Convert.ToInt32(request.Arguments[1].BoxedValue);
                        break;

                    case VBPropertySetMemberSymbol or { Name: "Line" }:
                        _log.Add(request.Member.Name);
                        break;

                    default:
                        _log.Add(string.Join(":", request.Arguments.Skip(1).Select(argument => argument.BoxedValue).Prepend(request.Member.Name)));
                        break;
                }

                return RuntimeSemanticsEvaluationResult.Success(new VBEmptyValue());
            }
        }
    }
}
