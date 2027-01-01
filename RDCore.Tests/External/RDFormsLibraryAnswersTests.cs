using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.Forms.Libraries;
using RDCore.Forms.Model;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Pictures;
using System.Globalization;
using FormDefinition = RDCore.External.Forms.FormDefinition;

namespace RDCore.Tests.External;

/// <summary>
/// RDForms describes a library for programs. What it declares, an object answers: every member of every class is used on a live object, as a program uses it, and
/// none gives error 438 or an internal error. A member that is not answered is on <see cref="RDFormsLibraryGaps"/>, and a new one that is not fails here.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class RDFormsLibraryAnswersTests
{
    private const int VisualBasicError = unchecked((int)0x800A0000);

    // no such member (DISP_E_UNKNOWNNAME, DISP_E_MEMBERNOTFOUND), not implemented (E_NOTIMPL), and error 438 itself: what a program sees as error 438, or as
    // a member the platform does not have.
    private static readonly int[] NotAnswered =
        [unchecked((int)0x80020006), unchecked((int)0x80020003), unchecked((int)0x80004001), VisualBasicError | 438];

    private static readonly LibraryDescription Library = RDFormsLibraries.Instance.TryGet(RDFormsLibraries.RDForms, out var library)
        ? library
        : throw new InvalidOperationException("RDForms has no description of its library.");

    public TestContext TestContext { get; set; } = null!;

    private static ClassDescription Described(string className) => Library.Classes.Single(declared => declared.Name == className);

    private static bool IsOnDisk(string className) => className is "DriveListBox" or "DirListBox" or "FileListBox";

    // the two objects a program has without a form, which the program's session answers itself.
    private static bool IsTheSessions(string className) => className is "Screen" or "DataObject";

    // a class each, but the ones with no object here, which the list says.
    public static IEnumerable<object[]> Classes
        => Library.Classes.Where(declared => !RDFormsLibraryGaps.NoObject.ContainsKey(declared.Name) && !IsOnDisk(declared.Name) && !IsTheSessions(declared.Name))
            .Select(declared => new object[] { declared.Name });

    [TestMethod]
    [DynamicData(nameof(Classes))]
    public void EveryMemberAClassDeclares_IsAnsweredByItsObject(string className) => Walk(className);

    // the three lists read the machine's drives and folders, which nothing stands in for: an integration test.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("DriveListBox")]
    [DataRow("DirListBox")]
    [DataRow("FileListBox")]
    public void EveryMemberAFileListDeclares_IsAnsweredByItsObject_OnTheRealFileSystem(string className) => Walk(className);

    [TestMethod]
    [DataRow("Screen", "RDForms.Screen")]
    [DataRow("DataObject", "RDForms.Clipboard")]
    public async Task EveryMemberOfAnObjectOfTheSessions_IsAnswered(string className, string given)
    {
        var forms = Substitute.For<IFormHost>();
        forms.GetScreenSize(Arg.Any<bool>()).Returns(new ScreenSize(1920, 1080));
        forms.GetClipboardText(Arg.Any<bool>()).Returns("text");
        var members = Described(className).Members.Where(IsNamedByCode).ToList();
        var lines = members.SelectMany(member =>
        {
            var arguments = string.Join(", ", member.Parameters.TakeWhile(parameter => !parameter.IsOptional).Select(parameter => parameter.Type == "String" ? "\"a\"" : "1"));
            var call = $"{given}.{member.Name}";
            return new[]
            {
                member.Kind is MemberKind.PropertyLet ? $"{call} = 1" : member.Kind is MemberKind.PropertyGet || member.Type is not null ? $"v = {call}({arguments})" : $"{call} {arguments}",
                $"Debug.Print \"{member.Name}|\" & Err.Number",
                "Err.Clear",
            };
        });
        var source = string.Join("\r\n", ["Attribute VB_Name = \"Program\"", "Public Sub Main()", "Dim v As Variant", "On Error Resume Next", .. lines, "End Sub", ""]);

        var printed = await ModuleWorkspace.RunAsync([], source, new ModuleWorkspace.WorkspaceLibraries(["RDForms"],
            RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform, Outside: MachineExternal.World with { Forms = forms }));

        var failures = printed.Select(line => line.Trim().Split('|')).Where(said => said[1] != "0").ToList();
        TestContext.WriteLine($"{className}: {members.Select(member => member.Name).Distinct().Count()} declared, {failures.Count} not answered");
        Assert.HasCount(members.Count, printed);
        var news = failures.Where(said => !RDFormsLibraryGaps.Has(className, said[0])).Select(said => $"{className}.{said[0]}: error {said[1]}").ToList();
        Assert.IsEmpty(news, $"declared for programs, and not answered:\n{string.Join('\n', news)}");
    }

    private void Walk(string className)
    {
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var form = host.Create(new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty)
        {
            Kind = FormDesignerKind.RDForms,
            Caption = "Form1",
            DesignerText = $"<Form xmlns=\"https://rubberduckvba.ca/schemas/2026.1/rdforms\" Name=\"Form1\" Width=\"300\" Height=\"200\">\n{DocumentOf(className)}\n</Form>\n",
        });
        try
        {
            // the dialogs a control shows are the system's: each is answered as it is asked for, with its Cancel button.
            RDFormsAutomationServer.HandleOf(form).Form.ShowCommonDialog = (_, _, _) => Task.FromResult(false);
            if (ObjectOf(host.Server, form, className) is not { } walked)
            {
                Assert.Inconclusive($"no object of {className} is given to a program yet");
                return;
            }

            var program = new Program(host.Server, walked);
            var members = Described(className).Members.Where(IsNamedByCode).GroupBy(member => member.Name, StringComparer.OrdinalIgnoreCase)
                .Where(accessors => !RDFormsLibraryGaps.IsNotCalled(className, accessors.Key))
                // properties first: a method can take out what they read.
                .OrderBy(accessors => accessors.Any(member => member.Kind is MemberKind.Method)).ToList();
            Assert.IsNotEmpty(members, $"{className} declares no member to walk");

            var failures = members.Select(accessors => (accessors.Key, Said: program.Use([.. accessors])))
                .Where(member => member.Said is not null).ToDictionary(member => member.Key, member => member.Said!, StringComparer.OrdinalIgnoreCase);

            TestContext.WriteLine($"{className}: {members.Count} declared, {members.Count - failures.Count} answered, {failures.Count} not");
            var news = failures.Where(failure => !RDFormsLibraryGaps.Has(className, failure.Key)).Select(failure => $"{className}.{failure.Key}: {failure.Value}").ToList();
            Assert.IsEmpty(news, $"declared for programs, and not answered:\n{string.Join('\n', news)}");
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // a name that starts with an underscore is no name of the language, but for the enumerator, which For Each reads.
    private static bool IsNamedByCode(MemberDescription member) => member.Name[0] != '_' || member.DispId is -4;

    private static string DocumentOf(string className)
        => className == "Page" || className == "Pages" ? "  <MultiPage Name=\"Control1\"><Page Name=\"Page1\" /><Page Name=\"Page2\" /></MultiPage>"
            : className == "Controls" ? "  <Frame Name=\"Control1\"><Label Name=\"Label1\" /></Frame>"
            : className == "MultiPage" ? "  <MultiPage Name=\"Control1\"><Page Name=\"Page1\" /></MultiPage>"
            : ComponentClasses.All.Any(modelled => modelled.ClassName == className && modelled.Kind != ComponentKind.Root) ? $"  <{className} Name=\"Control1\" />"
            : ItemsOf(className) is { } items ? $"  <{items.Control} Name=\"Control1\" />"
            : "  <TextBox Name=\"Control1\" />";

    // the control and the property that give a collection of the class, or whose collection has items of it.
    private static (string Control, string Property, bool IsItem)? ItemsOf(string className)
        => (from control in ComponentClasses.All
            from property in control.Methods
            where property is { IsProperty: true, Parameters.Count: 0 }
            from items in Library.Classes
            where items.Name == property.Value!.TypeName
            let item = items.Members.FirstOrDefault(member => member.Name == "Item")?.Type
            where items.Name == className || item == className
            select ((string, string, bool)?)(control.ClassName, property.Name, item == className)).FirstOrDefault();

    // null for an object that a program is not given yet, where the list says so.
    private static object? ObjectOf(RDFormsAutomationServer server, object form, string className)
    {
        try
        {
            return GivenObject(server, form, className);
        }
        catch (AutomationException refused) when (NotAnswered.Contains(refused.HResult) && RDFormsLibraryGaps.NotGivenYet.Contains(className))
        {
            return null;
        }
    }

    private static object GivenObject(RDFormsAutomationServer server, object form, string className)
    {
        object Get(object target, string member, params object?[] arguments)
            => server.Invoke(target, member, AutomationInvocation.Get, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture)!;
        void Call(object target, string member, params object?[] arguments)
            => _ = server.Invoke(target, member, AutomationInvocation.Method, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);

        if (className == "Form")
        {
            return form;
        }

        var control = Get(form, "Control1");
        if (className is not ("Page" or "Pages" or "Controls") && ItemsOf(className) is { } items)
        {
            var collection = Get(control, items.Property);
            if (((RDFormsItems)collection).Items.Class.Add is { } add)
            {
                Call(collection, "Add", [.. add.Parameters.Take(2).Select(parameter => parameter.TypeName == "Picture" ? PictureOf() : (object)"a")]);
            }
            else
            {
                Call(control, "AddItem", "a");
            }

            return items.IsItem ? Get(collection, "Item", 0) : collection;
        }

        if (className is "ListBox" or "ComboBox")
        {
            Call(control, "AddItem", "a");
            Call(control, "AddItem", "b");
        }

        return className switch
        {
            "Page" => Get(Get(control, "Pages"), "Item", 0),
            "Pages" or "Font" or "Controls" or "Margin" => Get(control, className),
            _ => control,
        };
    }

    private static SessionObjectReference PictureOf()
        => new("picture", Substitute.For<ISessionObjectHost>())
        {
            Picture = new SessionPicture(TestPictureFiles.Gif(7, 5), 7, 5, IsNew: false),
        };

    // what a program does with a member of the object: it reads a property, and assigns it the value it just read where the class says that it can; and it calls
    // a method with an argument for each parameter that is not optional.
    private sealed class Program(RDFormsAutomationServer server, object target)
    {
        // what went wrong, or null.
        public string? Use(MemberDescription[] accessors)
        {
            if (accessors.FirstOrDefault(member => member.Kind is MemberKind.Method) is { } method)
            {
                return Try(method, AutomationInvocation.Method, GivenTo(method.Parameters), out _);
            }

            var get = accessors.FirstOrDefault(member => member.Kind is MemberKind.PropertyGet);
            object? read = null;
            if (get is not null)
            {
                if (Try(get, AutomationInvocation.Get, GivenTo(get.Parameters), out read) is { } failure)
                {
                    return $"read, {failure}";
                }

                // an object is of the class the library declares, which is what completion and a typed variable go by.
                if (Library.Classes.Any(declared => declared.Name == get.Type && declared.Name is not ("Control" or "Font")) && server.Owns(read!)
                    && server.ClassNameOf(read!) is var given && given != $"{RDFormsLibraries.RDForms}.{get.Type}")
                {
                    return $"read, a {given} where the class declares a {get.Type}";
                }
            }

            var isObject = read is not null && (server.Owns(read) || RDFormsValues.IsNothing(read));
            var assigned = accessors.FirstOrDefault(member => member.Kind == (isObject ? MemberKind.PropertySet : MemberKind.PropertyLet))
                ?? accessors.FirstOrDefault(member => member.Kind is MemberKind.PropertyLet or MemberKind.PropertySet);
            return assigned is not null
                && Try(assigned, assigned.Kind is MemberKind.PropertySet ? AutomationInvocation.Set : AutomationInvocation.Let,
                    [.. GivenTo(assigned.Parameters.SkipLast(1)), read], out _) is { } refused ? $"assigned, {refused}" : null;
        }

        private static object?[] GivenTo(IEnumerable<ParameterDescription> parameters)
            => [.. parameters.TakeWhile(parameter => !parameter.IsOptional && !parameter.IsParamArray).Select(parameter => parameter.Type switch
            {
                "String" => "a",
                "Single" => 0f,
                "Double" => 0d,
                "Integer" => (short)0,
                "Boolean" => false,
                _ => (object)0,
            })];

        private string? Try(MemberDescription member, AutomationInvocation invocation, object?[] arguments, out object? result)
        {
            result = null;
            try
            {
                result = server.Invoke(target, member.Name, invocation, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);
                return null;
            }
            catch (AutomationException refused)
            {
                // any other error is the member's own answer: a control that is not shown takes no focus.
                return NotAnswered.Contains(refused.HResult) ? $"{refused.HResult:X8} {refused.Message}"
                    : invocation is AutomationInvocation.Method || RDFormsLibraryGaps.IsRefusedOnPurpose(member.Name, refused.HResult) ? null
                    : $"{refused.HResult:X8} {refused.Message}";
            }
            catch (Exception failure) when (failure is not UnitTestAssertException)
            {
                return $"internal, {failure.GetType().Name}: {failure.Message}";
            }
        }
    }
}
