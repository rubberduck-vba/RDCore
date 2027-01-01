using RDCore.External.Forms;
using RDCore.External.Protocol;

namespace RDCore.Tests.External;

/// <summary>
/// The request that asks an external host for a form: what of the form's definition it carries.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class FormCreateParamsTests
{
    [TestMethod]
    public void TheCodePageOfAForm_IsKept()
    {
        var form = new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty) { AnsiCodePage = 1251 };

        Assert.AreEqual(1251, FormCreateParams.Of(form, handlingEvent: 0).ToDefinition().AnsiCodePage);
    }

    [TestMethod]
    public void ThePicturesOfAForm_AreKept()
    {
        var picture = new FormPicture("assets/logo.png", [1, 2, 3]);

        var form = new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty) { Pictures = [picture] };

        Assert.AreSame(picture, FormCreateParams.Of(form, handlingEvent: 0).ToDefinition().Pictures.Single());
    }

    [TestMethod]
    public void ARequestThatSaysNoCodePage_IsForAFormInWindows1252()
        => Assert.AreEqual(1252, new FormCreateParams().ToDefinition().AnsiCodePage);
}
