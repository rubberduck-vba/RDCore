using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Runtime.Shared;
using System.Reflection;

namespace RDCore.Tests.Runtime.StdLib;

/// <summary>
/// Every member of the standard library's declarations is invoked by the call generated for it, which is the only way the dispatcher invokes one: a member
/// the generator writes no call for (one that returns no result, or takes a C# argument by reference) fails here rather than when a program calls it.
/// </summary>
[TestClass]
public sealed class StdLibInvokersTests
{
    private static IEnumerable<(Type Declaration, MethodInfo Method)> Members()
        => typeof(IStdConversionModule).Assembly.GetExportedTypes()
            .Where(type => type.IsInterface && type.Namespace == typeof(IStdConversionModule).Namespace && type.Name.StartsWith("IStd"))
            .SelectMany(type => type.GetMethods().Select(method => (type, method)));

    [TestMethod]
    public void EveryMember_HasAnInvoker()
    {
        var members = Members().ToArray();

        var missing = members.Where(member => StdLibInvokers.For(StdLibSymbolReader.ExternalTargetOf(member.Declaration, member.Method)) is null)
            .Select(member => StdLibSymbolReader.ExternalTargetOf(member.Declaration, member.Method))
            .ToArray();

        Assert.IsNotEmpty(members);
        Assert.IsEmpty(missing, string.Join(", ", missing));
    }

    [TestMethod]
    public void AKeyNoMemberHas_HasNoInvoker()
        => Assert.IsNull(StdLibInvokers.For("IStdConversionModule.CLng/7"));
}
