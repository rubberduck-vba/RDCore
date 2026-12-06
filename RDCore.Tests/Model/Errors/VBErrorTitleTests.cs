using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Model.Errors;

/// <summary>
/// An error's <em>title</em>: which of <strong>RD-VBAL §2.6</strong>'s four families raised it, as a
/// reader sees it above the message. The title says what kind of thing went wrong — "Run-time error" —
/// and the error's own description says what it was: "Division by zero".
/// </summary>
[TestClass]
public sealed class VBErrorTitleTests
{
    private static readonly SourceLocation Location = new(new Uri("file:///c:/ws/Mod1.bas"), SourceRange.Empty);

    [TestMethod]
    public void AnErrorTheRuntimeSemanticsReport_IsARunTimeError()
    {
        var error = VBRuntimeErrorInfo.For(VBRuntimeErrorId.DivisionByZero, Location, "verbose");

        Assert.AreEqual("Run-time error", error.ToDiagnosticTitle());
        Assert.AreEqual("Division by zero", error.Description, "the title is the category; the description is the error");
    }

    [TestMethod]
    public void AnErrorTheWorkspaceRaised_IsAnApplicationError()
    {
        var error = VBApplicationErrorInfo.Raised(513, Location, "verbose");

        Assert.AreEqual("Application error", error.ToDiagnosticTitle());
    }

    [TestMethod]
    public void AParserError_IsASyntaxError()
    {
        var error = VBSyntaxErrorInfo.For(VBCompileErrorId.SyntaxError, Location, "verbose");

        Assert.AreEqual("Syntax error", error.ToDiagnosticTitle());
    }

    [TestMethod]
    public void ASemanticError_IsACompileError()
    {
        var error = VBCompileErrorInfo.For(VBCompileErrorId.LabelNotDefined, Location, "verbose");

        Assert.AreEqual("Compile error", error.ToDiagnosticTitle());
    }

    [TestMethod]
    public void ACompileError_IsACompileError_WhateverItsNumber()
    {
        // VBA's "Compile error: Syntax error": the static semantics raise compile errors numbered below the parser's own range too.
        var error = VBCompileErrorInfo.For(VBCompileErrorId.SyntaxError, Location, "verbose");

        Assert.AreEqual("Compile error", error.ToDiagnosticTitle());
        Assert.AreEqual("Syntax error", error.Description);
    }

    [TestMethod]
    public void ATitle_IsFoundThroughACarrierDeclaredMoreGenerally()
    {
        // an error travels the interpreter in carriers declared as IVBRaisableError: its title is its own family's, not the carrier's.
        IVBRaisableError raised = VBApplicationErrorInfo.Raised(513, Location, "verbose");

        Assert.AreEqual("Application error", raised.AsErrorInfo.ToDiagnosticTitle());
    }
}
