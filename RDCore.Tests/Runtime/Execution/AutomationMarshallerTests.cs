using RDCore.Runtime.Execution.External.Automation;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using System.Runtime.InteropServices;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// The values of the language as an automation server is given them.
/// </summary>
[TestClass]
public sealed class AutomationMarshallerTests
{
    // a server's event can declare a parameter of a class of a library that is not referenced: the object it holds is one to the server all the same, as the
    // object the server passed there was one to the program.
    [TestMethod]
    public void AnObjectDeclaredOfAClassNobodyHas_IsGivenToTheServerAsTheObjectItIs()
    {
        var handle = new object();
        var passed = AutomationMarshaller.FromAutomation(handle, new VBUnresolvedType("Other.Thing"), (_, _) => new VBObjectValue(new VBRuntimeObjectId()));
        var held = new VBUnresolvedType("Other.Thing").CreateValue(new ValueBindingHandle(passed.RuntimeValue));

        Assert.AreSame(handle, AutomationMarshaller.ToAutomation(held, identity => identity == ((VBObjectValue)passed).Value ? handle : null));
    }

    // a server that leaves Nothing in a String it was given leaves no text there, and not the name of what stands for Nothing.
    [TestMethod]
    public void NothingGivenBackForAString_IsAnEmptyString()
    {
#pragma warning disable CA1416
        var value = AutomationMarshaller.FromAutomation(new DispatchWrapper(null), VBStringType.TypeInfo, (_, _) => VBObjectValue.Nothing);
#pragma warning restore CA1416

        Assert.AreEqual(string.Empty, Assert.IsInstanceOfType<VBStringValue>(value).Value);
    }

    // and Nothing left there is Nothing to the server, whatever the platform.
    [TestMethod]
    public void NothingDeclaredOfAClassNobodyHas_IsGivenToTheServerAsNothing()
    {
        var held = new VBUnresolvedType("Other.Thing").CreateValue(new ValueBindingHandle(VBObjectValue.Nothing.RuntimeValue));

#pragma warning disable CA1416
        Assert.IsNull(Assert.IsInstanceOfType<DispatchWrapper>(AutomationMarshaller.ToAutomation(held, _ => null)).WrappedObject);
#pragma warning restore CA1416
    }
}
