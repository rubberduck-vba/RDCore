using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using RDCore.SDK.Workspace;

namespace RDCore.Tests.Runtime.Execution;

[TestClass]
public sealed class ProgramImageTests
{
    private static readonly Uri ModuleA = new("file:///c:/ws/#A");
    private static readonly Uri ModuleB = new("file:///c:/ws/#B");

    private static SemanticId Procedure(string module, string name) => new(new Uri($"file:///c:/ws/#{module}.{name}"));

    // the body of a procedure with no statements, lowered as any body is.
    private static InstructionList Body() => InstructionListLowering.Lower(new StatementBlock([])).InstructionList;

    private static KeyValuePair<SemanticId, InstructionList> Entry(string module, string name) => new(Procedure(module, name), Body());

    private sealed class Provider(params Symbol[] symbols) : ISymbolProvider
    {
        public IEnumerable<Symbol> ProvideSymbols() => symbols;
    }

    private static IRuntimeSession Session(params Symbol[] symbols)
        => RuntimeSessionComposer.Compose(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false), [], [new Provider(symbols)]);

    // MS-VBAL §5.2.1.4: a Public variable of a module that is Option Private Module is counted over the project, and one of a module that is not has no count.
    private static VBStandardModuleSymbol Shared(bool isPrivate)
        => new(TestUri.WorkspaceRoot(), TestUri.WorkspaceRoot(), "Shared") { Directives = ModuleDirectives.None with { PrivateModule = isPrivate } };

    private static VBModuleFieldVariableMemberSymbol PublicVariable(VBModuleSymbol module, string name)
        => new(module.WorkspaceRoot, module.Uri, name, ScopeKind.Module, VBLongType.TypeInfo, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public);

    private static ModuleSemanticModel ModelOf(VBModuleSymbol module, params Symbol[] publicVariables)
        => new(module.Uri, [], [])
        {
            Declarations =
            [
                .. publicVariables.Select(variable => new DeclarationFact(variable.SemanticId, variable.Name, DeclarationKind.Variable, AccessModifier.Public,
                    IsImplicit: false, new SourceLocation(module.Uri, SourceRange.Empty), References: null)),
            ],
        };

    // each declaration, and whether it is counted.
    private static string Counted(ProgramImage image, IRuntimeSession session)
        => string.Join(", ", image.ModelsAcrossProject(session).SelectMany(model => model.Declarations)
            .Select(declaration => $"{declaration.Name}: {(declaration.References is null ? "not counted" : "counted")}"));

    [TestMethod]
    public void TheCountOfTheProject_IsMadeAgain_WhenASymbolChanges()
    {
        var module = Shared(isPrivate: false);
        var total = PublicVariable(module, "Total");
        var session = Session(module, total);
        var image = new ProgramImage();
        image.Semantics.Store(ModelOf(module, total));
        Assert.AreEqual("Total: not counted", Counted(image, session));

        Assert.IsTrue(session.Symbols.TryUndefine(module, module.ScopeKind));
        var closed = Shared(isPrivate: true);
        Assert.IsTrue(session.Symbols.TryDefine(closed, closed.ScopeKind));

        Assert.AreEqual("Total: counted", Counted(image, session));
    }

    [TestMethod]
    public void TheCountOfTheProject_IsMadeAgain_WhenAModelIsStored()
    {
        var module = Shared(isPrivate: true);
        var (total, other) = (PublicVariable(module, "Total"), PublicVariable(module, "Other"));
        var session = Session(module, total, other);
        var image = new ProgramImage();
        image.Semantics.Store(ModelOf(module, total));
        Assert.AreEqual("Total: counted", Counted(image, session));

        image.Semantics.Store(ModelOf(module, total, other));

        Assert.AreEqual("Total: counted, Other: counted", Counted(image, session));
    }

    // the session keeps the variable the module declared before: a member of the program is one its code declares now.
    [TestMethod]
    public void TheCountOfTheProject_IsMadeAgain_WhenWhatAModuleDeclaresChanges()
    {
        var module = Shared(isPrivate: false);
        var total = PublicVariable(module, "Total");
        var main = new VBProcedureMemberSymbol(module.WorkspaceRoot, module.Uri, ProgramEntryPoint.Name, ScopeKind.Module, SymbolKindExt.Procedure,
            VBVoidType.TypeInfo, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public);
        var session = Session(module, main, total);
        var image = new ProgramImage();
        image.Semantics.Store(ModelOf(module, total));
        Assert.AreEqual("Total: counted", Counted(image, session), "a Public variable of a program");

        image.Declare(module.Uri, [main.Uri.ToString()]);

        Assert.AreEqual("Total: not counted", Counted(image, session));
    }

    [TestMethod]
    public void TheCountOfTheProject_IsOfTheSessionAskedAbout()
    {
        var (open, closed) = (Shared(isPrivate: false), Shared(isPrivate: true));
        var total = PublicVariable(open, "Total");
        var (first, second) = (Session(open, total), Session(closed, total));
        Assert.AreEqual(((SessionSymbols)first.Symbols).Version, ((SessionSymbols)second.Symbols).Version, "nothing but the session tells them apart");
        var image = new ProgramImage();
        image.Semantics.Store(ModelOf(open, total));

        Assert.AreEqual("Total: not counted", Counted(image, first));
        Assert.AreEqual("Total: counted", Counted(image, second));
    }

    [TestMethod]
    public void TheCountOfTheProject_IsMadeAtEachCall_WhenTheSessionsSymbolsDoNotSayWhenTheyChange()
    {
        var symbols = Substitute.For<ISessionSymbols>();
        symbols.ScopeOf(Arg.Any<Uri>()).Returns((LexicalScope?)null);
        var session = Substitute.For<IRuntimeSession>();
        session.Symbols.Returns(symbols);
        var image = new ProgramImage();

        _ = image.ModelsAcrossProject(session);
        _ = image.ModelsAcrossProject(session);

        symbols.Received(2).ScopeOf(StaticSymbol.GlobalUri);
    }

    [TestMethod]
    public void AProcedure_IsFoundByTheSymbolItIsTheBodyOf_AndByNothingElse()
    {
        var image = new ProgramImage();
        image.Load(ModuleA, [Entry("A", "Run")]);

        Assert.IsTrue(image.ContainsKey(Procedure("A", "Run")));
        Assert.IsFalse(image.ContainsKey(Procedure("A", "Other")));
        Assert.IsFalse(image.ContainsKey(Procedure("B", "Run")), "the same name in another module is another procedure");
    }

    [TestMethod]
    public void LoadingAModuleAgain_ReplacesWhatItHadBefore()
    {
        var image = new ProgramImage();
        image.Load(ModuleA, [Entry("A", "Old"), Entry("A", "Kept")]);

        image.Load(ModuleA, [Entry("A", "Kept"), Entry("A", "New")]);

        Assert.IsFalse(image.ContainsKey(Procedure("A", "Old")), "a procedure the module no longer declares is gone");
        Assert.IsTrue(image.ContainsKey(Procedure("A", "Kept")));
        Assert.IsTrue(image.ContainsKey(Procedure("A", "New")));
        Assert.AreEqual(2, image.Count);
    }

    [TestMethod]
    public void LoadingAModule_LeavesTheOthersAlone()
    {
        var image = new ProgramImage();
        image.Load(ModuleA, [Entry("A", "Run")]);
        image.Load(ModuleB, [Entry("B", "Run")]);

        image.Load(ModuleA, []);

        Assert.IsFalse(image.ContainsKey(Procedure("A", "Run")));
        Assert.IsTrue(image.ContainsKey(Procedure("B", "Run")));
    }

    [TestMethod]
    public void UnloadingAModule_RemovesItsProcedures_AndReportsWhetherThereWereAny()
    {
        var image = new ProgramImage();
        image.Load(ModuleA, [Entry("A", "Run")]);

        Assert.IsTrue(image.Unload(ModuleA));
        Assert.AreEqual(0, image.Count);
        Assert.IsFalse(image.IsLoaded(ModuleA));
        Assert.IsFalse(image.Unload(ModuleA));
    }
}
