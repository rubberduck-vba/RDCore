using System.Reflection;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// What each member of the standard library reaches outside the program (RD-VBAL §2.6.3), which the execution policy decides its calls by, and the rule
/// that keeps the members that reach outside it off every path compiled code calls without the pipeline.
/// </summary>
[TestClass]
public sealed class ExecutionPolicyCategoryTests
{
    private static readonly Uri Root = TestUri.WorkspaceRoot();

    private static readonly IReadOnlyList<VBTypeMemberSymbol> Library = [.. new StdLibSymbolReader(Root).Read().OfType<VBTypeMemberSymbol>()];

    // the category the library's dispatcher gives a call of the member named, settings kept where inRegistry says.
    private static ExecutionCategory CategoryOf(string name, bool inRegistry = true)
        => new StdLibDispatcher(new Dictionary<Type, object>()) { SettingsInRegistry = inRegistry }
            .CategoryOf(new ExternalCallRequest(Library.Single(member => member.Name == name), []));

    [TestMethod]
    [DataRow("Shell", ExecutionCategory.ProcessLaunch)]
    [DataRow("SendKeys", ExecutionCategory.Keystrokes)]
    [DataRow("AppActivate", ExecutionCategory.Keystrokes)]
    [DataRow("Environ", ExecutionCategory.Environment)]
    [DataRow("Environ$", ExecutionCategory.Environment)]
    [DataRow("SaveSetting", ExecutionCategory.Registry)]
    [DataRow("GetSetting", ExecutionCategory.Registry)]
    [DataRow("GetAllSettings", ExecutionCategory.Registry)]
    [DataRow("DeleteSetting", ExecutionCategory.Registry)]
    [DataRow("Dir", ExecutionCategory.FileSystemRead)]
    [DataRow("FileLen", ExecutionCategory.FileSystemRead)]
    [DataRow("FileDateTime", ExecutionCategory.FileSystemRead)]
    [DataRow("GetAttr", ExecutionCategory.FileSystemRead)]
    [DataRow("Kill", ExecutionCategory.FileSystemWrite)]
    [DataRow("FileCopy", ExecutionCategory.FileSystemWrite)]
    [DataRow("MkDir", ExecutionCategory.FileSystemWrite)]
    [DataRow("RmDir", ExecutionCategory.FileSystemWrite)]
    [DataRow("SetAttr", ExecutionCategory.FileSystemWrite)]
    // what reaches nothing outside the session: the session's own directory, a script no platform runs, a sound, the program's own events.
    [DataRow("ChDir", ExecutionCategory.Workspace)]
    [DataRow("CurDir", ExecutionCategory.Workspace)]
    [DataRow("MacScript", ExecutionCategory.Workspace)]
    [DataRow("Beep", ExecutionCategory.Workspace)]
    [DataRow("Reset", ExecutionCategory.Workspace)]
    [DataRow("DoEvents", ExecutionCategory.Workspace)]
    [DataRow("Mid$", ExecutionCategory.Workspace)]
    public void AMemberOfTheLibrary_IsOfTheCategoryOfWhatItReaches(string name, ExecutionCategory category)
        => Assert.AreEqual(category, CategoryOf(name));

    // with the workspace application settings (the default), the settings members write the workspace's own file.
    [TestMethod]
    [DataRow("SaveSetting")]
    [DataRow("GetSetting")]
    [DataRow("GetAllSettings")]
    [DataRow("DeleteSetting")]
    public void ASettingsMember_ReachesTheRegistry_OnlyWhereTheSettingsAreKeptThere(string name)
    {
        Assert.AreEqual(ExecutionCategory.Workspace, CategoryOf(name, inRegistry: false));
        Assert.AreEqual(ExecutionCategory.Registry, CategoryOf(name, inRegistry: true));
    }

    // compiled code calls a typed form (StdLibIntrinsicAttribute) with no request, and the functions their declarations say it calls (StdLibCompiledAttribute) on a path the pipeline sees once per
    // member, where a call made again after a hand-over would be decided twice: a member that reaches outside the session is neither. Nor is any
    // member of Err, whose number, description and source compiled code reads where the session holds them.
    [TestMethod]
    public void NoMemberThatReachesOutsideTheSession_IsCalledByCompiledCodeWithoutThePipeline()
    {
        var marked = typeof(StdLibCategoryAttribute).Assembly.GetTypes()
            .Where(type => type.IsInterface && type.Namespace == typeof(IStdInteractionModule).Namespace)
            .SelectMany(type => type.GetMethods().Where(method => method.GetCustomAttribute<StdLibCategoryAttribute>() is not null)
                .Select(method => (Type: type, Method: method)))
            .ToList();

        var typedForms = typeof(StdLibDispatcher).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
            .SelectMany(method => method.GetCustomAttributes<StdLibIntrinsicAttribute>())
            .Select(form => (form.Module, form.Member))
            .ToHashSet();

        var called = typeof(StdLibCompiledAttribute).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods().Select(method => (Type: type, Method: method)))
            .Where(each => (each.Method.GetCustomAttribute<StdLibCompiledAttribute>() ?? each.Type.GetCustomAttribute<StdLibCompiledAttribute>())
                is { Result: not StdLibResult.Interpreted })
            .ToHashSet();

        Assert.IsGreaterThanOrEqualTo(18, marked.Count, "the marked members");
        Assert.IsGreaterThanOrEqualTo(30, typedForms.Count, "the typed forms");
        Assert.IsGreaterThanOrEqualTo(30, called.Count, "the functions compiled code calls");
        foreach (var (type, method) in marked)
        {
            Assert.DoesNotContain((type, method.Name), typedForms, $"{type.Name}.{method.Name} has a typed form");
            Assert.DoesNotContain((type, method), called, $"{type.Name}.{method.Name} is declared as one compiled code calls");
        }

        Assert.IsEmpty(marked.Where(member => member.Type == typeof(IStdErrClass)), "a member of Err");
    }
}
