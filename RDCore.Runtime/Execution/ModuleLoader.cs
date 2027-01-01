using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using RDCore.Runtime.LanguageCore.Flow;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.Precompiler;
using RDCore.Runtime.Semantics.Statements;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Platform;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Flags;
using RDCore.SDK.Semantics.Flow;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK.Workspace.Forms;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Execution;

/// <summary>
/// Loads a parsed module into a session's <see cref="ProgramImage"/>: lowers each procedure it declares to the instructions
/// the interpreter runs, and keys it by the symbol it is the body of.
/// </summary>
/// <remarks>
/// The module's symbols are defined in the session already, which is what the bodies are keyed by and what a constant
/// expression is reduced against.
/// <para>
/// <strong>MS-VBAL §3.4.2</strong>: an excluded <c>#If</c> branch is logically removed before the rest of the language
/// ever sees it. The parser leaves both branches' statements in the body as siblings and records the directives apart, so
/// the only thing that relates a statement to its branch is its source position — which is what a dead range is, and what
/// lowering is given.
/// </para>
/// <para>
/// <strong>MS-VBAL §5.2.3.3 / §5.4.3.2</strong>: a <c>Const</c> statically evaluates to a value and is substituted at its
/// use sites, so the session gives it no storage; reducing its expression is done here, once, because a constant
/// expression yields the same value however many times it is written.
/// </para>
/// </remarks>
/// <param name="session">The session the module is loaded into.</param>
/// <param name="image">The code of the session.</param>
/// <param name="errorDetails">Records the details of the errors the expression evaluator raises.</param>
public sealed class ModuleLoader(IRuntimeSession session, ProgramImage image, IErrorDetailsRecorder errorDetails)
{
    /// <summary>
    /// Whether the module's static semantics are evaluated and kept in the image (<see cref="ProgramImage.Semantics"/>), along with what they find wrong with
    /// its code. <see langword="true"/> unless it is set otherwise.
    /// </summary>
    /// <remarks>
    /// Code known to have nothing wrong with it (a module of a composed program, loaded once already against the same declarations) is loaded to run and for
    /// nothing else: its procedures are lowered and loaded, and what its directives, constants and declared sizes evaluate to is reported, since those are
    /// evaluated either way. The image then has no semantic model of the module.
    /// </remarks>
    public bool Checks { get; init; } = true;

    /// <summary>
    /// Lowers the procedures of <paramref name="module"/> and loads them, replacing what was loaded for it before.
    /// </summary>
    /// <param name="module">The module's symbol, as the session has it.</param>
    /// <param name="parseResult">The parsed module.</param>
    /// <returns>
    /// The descriptions of the errors lowering found. A module that has any is not loaded at all, and what was loaded
    /// for it before stays: there is no telling which of its procedures the program would have run.
    /// </returns>
    /// <remarks>
    /// The module is loaded on a thread whose stack has room for the deepest expression RD-VBA reads (<see cref="LargeStackThread"/>): its static semantics
    /// and its lowering recurse once or more for each level of an expression.
    /// </remarks>
    public ImmutableArray<string> Load(Symbol module, ModuleParseResult parseResult)
        => LargeStackThread.Run(() => LoadCore(module, parseResult, from: null));

    /// <summary>
    /// Loads <paramref name="module"/> as <see cref="Load"/> does, unless the code the image has for it was loaded by this method from the same
    /// <paramref name="source"/>, and no symbol of the session has changed since.
    /// </summary>
    /// <param name="module">The module's symbol, as the session has it.</param>
    /// <param name="parseResult">The parsed module.</param>
    /// <param name="source">The text <paramref name="parseResult"/> was read from: the same text is the same parse.</param>
    /// <returns>As <see cref="Load"/>; none when nothing was loaded.</returns>
    /// <remarks>
    /// The code that stays is the same <see cref="InstructionList"/> of each procedure, so what was compiled for it stays too. Any other load of the module,
    /// and an unload of it, ends that. Symbols that do not say when they change are loaded against at each call.
    /// </remarks>
    public ImmutableArray<string> LoadUnlessLoaded(Symbol module, ModuleParseResult parseResult, string source)
    {
        if (session.Symbols is not SessionSymbols symbols)
        {
            return Load(module, parseResult);
        }

        // the version is the one before the load: a symbol changed while it runs makes the next call load again.
        var from = (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))), symbols.Version);
        if (!image.IsLoadedFrom(module.Uri, from))
        {
            return LargeStackThread.Run(() => LoadCore(module, parseResult, from));
        }

        // the code stays, and the module's variables may have been defined since it was loaded (ModuleUnloader.TryRestore).
        SizeFixedSizeArrays(image.MembersOf(session, module.Uri));
        return [];
    }

    private ImmutableArray<string> LoadCore(Symbol module, ModuleParseResult parseResult, (string Request, int Version)? from)
    {
        if (parseResult.SyntaxTree is not { } syntaxTree)
        {
            return [];
        }

        image.ForgetLoadedFrom(module.Uri);

        // a form is created from what its designer declares when the program first uses it, whether or not its code loads: Form1.Show shows a form with no code. A
        // UserForm, a Visual Basic 6.0 form and an RDForms form each have a form host; another ActiveX designer's form has none, and neither has a UserForm whose
        // designer data was not read (FormDescriptor.IsMissingState): its descriptor is there for the language server, and a form made from no state would show blank.
        image.DefineForm(
            module.Uri,
            parseResult.Designer is { IsMissingState: false } and ({ Kind: FormDesignerKind.MSForms } or { HasVisualBasic6FormModel: true }) ? parseResult.Designer : null);

        // composed before anything is lowered, because lowering needs its expression evaluator to decide
        // which #If branches are live. The invoker looks a body up at call time, so the image it holds is this same one.
        var pipeline = RuntimeExecutionPipeline.CreateForLoad(session, image, errorDetails);

        // the scope is the module's, which names its project: the project's own #Const is bound and resolved from it
        // (ProjectConditionalConstants.ValueOf); the module's own are found in the trivia, and shadow them.
        var precompiled = PrecompilerLiveBranchEvaluator.Evaluate(
            session, pipeline.Expressions, new RuntimeEvaluationContext(module.Uri), parseResult.PrecompilerTrivia);
        var deadRanges = precompiled.DeadBranches;
        // and what they are on every platform, whichever this session runs on: where a Declare and a call of it are compiled.
        var platforms = PrecompilerLiveBranchEvaluator.CompiledPlatformsOf(
            session, pipeline.Expressions, new RuntimeEvaluationContext(module.Uri), parseResult.PrecompilerTrivia);
        var written = syntaxTree;
        // MS-VBAL §3.4: what the excluded branches say - their names, their Declares, their annotations - is read from the module as written, which a module
        // read from its live lines (ModuleParseResult.First) still has; the code compiled is the chosen parse's.
        var asWritten = parseResult.First?.SyntaxTree ?? written;
        syntaxTree = WithLiveHeaders(syntaxTree, deadRanges);

        var members = image.MembersOf(session, module.Uri);
        // what a constant's value raises when it is evaluated statically is a compile error of the module (MS-VBA: Overflow, Division by zero).
        var constantErrors = pipeline.Expressions.FoldConstants(session, ConstantsOf(session, syntaxTree, module, members));

        SizeFixedSizeArrays(members);

        // the sizes the declarations are written with - a String * n's length, a bound that names a constant - are reduced now that the constants are.
        var sizeErrors = DeclaredSizeStaticSemantics.Check(session, new ArrayBoundEvaluator(pipeline.Expressions, pipeline.LetCoercion), module,
            syntaxTree.Children.Select(node => (node, node is MemberDeclarationNode declaration && FindMember(members, declaration) is { } member ? member.Uri : module.Uri)),
            members, deadRanges);

        // the structure of the #If blocks, whatever they evaluated to: what says that a name declared in each branch of one is declared once.
        var blocks = ConditionalCompilationBlocks.Of(parseResult.PrecompilerTrivia);
        var options = new InstructionLoweringOptions(deadRanges, IsReleaseBuild: !session.IsDebugBuild(), Language: session.Environment.Language,
            DropsDebugStatements: session.Environment.ReleaseDropsDebugStatements,
            DrawsOnMe: GraphicsStatementStaticSemantics.DrawsOnMe(parseResult.Designer));
        var procedures = new List<KeyValuePair<SemanticId, InstructionList>>();
        var procedureModels = ImmutableArray.CreateBuilder<ProcedureSemanticModel>();
        // the parameter each argument of a call of the module's own procedures is given, which the count of what the argument names follows.
        var arguments = new ArgumentParameters();
        var sweepable = new List<(VBTypeMemberSymbol Procedure, InstructionList Body)>();
        var swept = new HashSet<SemanticId>();
        var headerErrors = ImmutableArray.CreateBuilder<VBCompileErrorInfo>();
        var haltedErrors = ImmutableArray.CreateBuilder<VBCompileErrorInfo>();
        // the categories the environment's execution policy halts, which the module's code is checked for (HaltedIn).
        var halted = Checks ? HaltedCategories() : [];
        var unanalyzedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // the subtypes of the module's Variant locals: the one that reaches each read that has one, which is all the sweep trusts of a read (ModuleSweep), and
        // those the writes of each give it.
        var readSubtypes = ImmutableDictionary.CreateBuilder<SyntaxNodeId, VBType>();
        var assignedSubtypes = ImmutableDictionary.CreateBuilder<SemanticId, VariantSubtypes>();
        // which additions of each procedure concatenate on every path the code takes to them.
        var concatenations = new Dictionary<SemanticId, ImmutableDictionary<SyntaxNodeId, bool>>();
        var analyzed = new List<VariantSubtypeAnalysis.Procedure>();
        foreach (var member in written.Children.OfType<MemberDeclarationNode>())
        {
            // a procedure written once in each #If branch is the one of the live branch, and a header written once in each around one body is the live
            // header's (MS-VBAL §3.4), as MS-VBA compiles it: a declaration whose every header is in a dead branch has no code, and its dead copy is not the
            // body of the procedure the live one declares.
            if (LiveHeaderOf(member, members, deadRanges) is not ({ } declaration, { } procedure))
            {
                if (HeaderlessBodyErrorOf(member, deadRanges) is { } headerless)
                {
                    headerErrors.Add(headerless);
                }

                continue;
            }

            // MS-VBAL §3.4: the main parse reads the header of the closing statement's kind (SplitHeaderScanner), so an End Function written under a live Sub
            // header is the written declaration a Function's. MS-VBA says "Expected End Sub" of it.
            if (declaration.MemberKind is MemberKind.Procedure && member.MemberKind is MemberKind.Function && member.EndRange is { } end)
            {
                headerErrors.Add(VBCompileErrorInfo.For(VBCompileErrorId.ExpectedEndSub, member.SourceLocation with { Range = end },
                    VBCompileErrorInfo.GetErrorString(VBCompileErrorId.ExpectedEndSub)));
            }

            var body = new StatementBlock([.. declaration.Children]);
            // the declaration as it is written, whatever header is live: its End statement is on its last line.
            var lowering = InstructionListLowering.Lower(body, options, declaration.MemberKind, member.SourceLocation);
            procedures.Add(new(procedure.SemanticId, lowering.InstructionList));
            if (!Checks)
            {
                continue;
            }

            // the static pass is told what the session defines, so what is wrong with an expression is found out along with what is wrong with the
            // structure of the body.
            var scope = session.Symbols.ScopeOf(procedure.Uri);
            StaticEvaluationContext? context = scope is null ? null : new StaticEvaluationContext(session.Symbols.Resolver, scope,
                Environment: new StaticEnvironment(session.Environment.Is64Bit) { Libraries = session.Libraries, MembersOf = session.Symbols.MembersOf }) { Arguments = arguments };
            var semantics = options.StaticSemantics(blocks);
            var model = FixedLengthStaticSemantics.WithLengths(
                StatementStaticSemanticsEvaluator.Analyze(procedure.SemanticId, body, semantics, declaration.MemberKind, context), body, context, semantics);

            // a declaration of the module that a procedure not fully analyzed does not name is referred to by the rest of the module alone. The procedure is
            // taken as it is written, each of its #If branches with it.
            if (!model.IsFullyAnalyzed)
            {
                unanalyzedNames.UnionWith(DeclarationUsage.NamesIn(member));
            }

            // the code paths are those of the lowered body, which only the loader has next to what the static pass found out about it.
            // the For Each control variables followed are the procedure's automatic locals: what nothing but its own code assigns.
            IReadOnlySet<SemanticId> automaticLocals = declaration.IsStatic || scope is null
                ? new HashSet<SemanticId>()
                : scope.Declarations.OfType<VBLocalVariableSymbol>().Where(local => local is { IsStatic: false } and not VBParameterSymbol)
                    .Select(local => local.SemanticId).ToHashSet();
            var accesses = DefinitionsAndUses.Of(lowering.InstructionList, model, session.Symbols.Scopes);
            var (initialValueReads, unreadAssignments) = VariableFlowAnalysis.Of(
                model, lowering.InstructionList, session.Symbols.Scopes, automaticLocals, arguments.FilledByDeclares, accesses);
            IReadOnlySet<SemanticId> variantLocals = scope is null
                ? new HashSet<SemanticId>()
                : scope.Declarations.OfType<VBLocalVariableSymbol>()
                    .Where(local => automaticLocals.Contains(local.SemanticId) && local.ResolvedType is VBVariantType)
                    .Select(local => local.SemanticId).ToHashSet();
            analyzed.Add(new(model, accesses, variantLocals, automaticLocals));
            procedureModels.Add(model with
            {
                InitialValueReads = initialValueReads,
                UnreadAssignments = unreadAssignments,
                // a body that has no statement has its End statement all the same.
                ReturnValue = ReturnValueAnalysis.Of(declaration, model, lowering.InstructionList) is { } returned
                    ? returned with { IsEmpty = lowering.InstructionList.Items.Length == 1 }
                    : null,
                EmptiedControlReads = ForEachControlAnalysis.Of(model, lowering.InstructionList, automaticLocals),
                JumpsIntoLoops = JumpIntoLoopAnalysis.Of(lowering.InstructionList),
                LeavesErrorsUnhandled = UnhandledErrorsAnalysis.Of(lowering.InstructionList, model),
            });
            haltedErrors.AddRange(HaltedIn(lowering.InstructionList, model, halted));
            // a declaration that repeats another resolves to the symbol of the first, whose code is the one the session has: the repeat is an error of
            // the declarations, and its code is not evaluated for it.
            if (model.IsValid && swept.Add(procedure.SemanticId))
            {
                sweepable.Add((procedure, lowering.InstructionList));
            }
        }

        if (!Checks)
        {
            return Loaded(module, procedures, [.. precompiled.Errors, .. headerErrors, .. constantErrors, .. sizeErrors], parseResult, deadRanges, from);
        }

        // what a Private variable of the module may hold is what every procedure of it gives it.
        foreach (var (index, variants) in VariantSubtypeAnalysis.OfModule(analyzed, session.Symbols.Scopes).Index())
        {
            procedureModels[index] = procedureModels[index] with { VariantReads = variants.Reads };
            readSubtypes.AddRange(variants.ReadSubtypes);
            assignedSubtypes.AddRange(variants.Assigned);
            if (analyzed[index].Model is { IsValid: true, Procedure: var procedure })
            {
                concatenations.TryAdd(procedure, variants.Concatenations);
            }
        }

        // what the expressions of the module's own declarations refer to: a constant of the module is referred to by those as well as by its procedures.
        var moduleScope = session.Symbols.ScopeOf(module.Uri);
        var declarationFacts = moduleScope is null
            ? null
            : ModuleDeclarationStaticSemantics.Analyze(syntaxTree.Children, new StaticEvaluationContext(session.Symbols.Resolver, moduleScope,
                Environment: new StaticEnvironment(session.Environment.Is64Bit) { Libraries = session.Libraries }),
                new StaticSemanticsOptions(deadRanges, session.Environment.Language, blocks));

        // a module is valid when what it declares is, as well as every procedure of it. The types it declares are asked to be names that resolve: its code is
        // only sent once everything the workspace and its references declare is defined, which is what a name that is declared after the one that uses it needs.
        var declarationErrors = precompiled.Errors
            .AddRange(ModuleNameStaticSemantics.CheckReferences(syntaxTree, module, session.Symbols.Scopes.Global))
            .AddRange(headerErrors)
            .AddRange(haltedErrors)
            .AddRange(constantErrors)
            .AddRange(sizeErrors)
            .AddRange(DeclarationStaticSemanticsEvaluator.CheckSyntax(syntaxTree, blocks, new StaticSemanticsOptions(deadRanges)))
            .AddRange(DeclarationStaticSemanticsEvaluator.CheckObjectModuleOnly(syntaxTree, module, new StaticSemanticsOptions(deadRanges)))
            .AddRange(DeclarationStaticSemanticsEvaluator.CheckDesigner(
                syntaxTree, parseResult.Designer, session.Symbols.Resolver, module, new StaticSemanticsOptions(deadRanges)))
            .AddRange(ReservedNameStaticSemantics.CheckSyntax(syntaxTree, new StaticSemanticsOptions(deadRanges)))
            .AddRange(DeclarationStaticSemanticsEvaluator.Evaluate(module, members, session.Symbols.Resolver, DeclarationRules.DeclaredTypes));
        var declared = DeclarationUsage.DeclaredBy(members).ToList();
        var document = module is VBClassModuleSymbol documentClass ? DocumentModuleFact.Of(documentClass, session.Symbols.Resolver) : null;
        var excludedBranchNames = ExcludedBranchNames.Of(asWritten, deadRanges);
        // MS-VBAL §3.4, §5.2.4.2: the classes named by an Implements directive of a branch that is not compiled: interfaces still, whose members are not
        // taken for those of a class nothing implements.
        var excludedImplements = asWritten.GetExcludedImplementedInterfaceNames();
        var implementedInExcludedBranches = excludedImplements
            .Select(name => VBProjectSymbol.ResolveWrittenType(session.Symbols.Resolver, name, module.Uri).Symbol)
            .OfType<VBClassModuleSymbol>()
            .Select(found => found.Uri.AbsoluteUri)
            .ToHashSet(StringComparer.Ordinal);
        var byRefArguments = DeclarationUsage.ArgumentsOf(declared, procedureModels, arguments);
        IReadOnlyDictionary<SemanticId, DeclarationBinding>? bindings = null;
        if (module is VBClassModuleSymbol classModule)
        {
            // the roles of a class read its Implements as written: a procedure for a directive of a branch that is not compiled is still an implementation.
            bindings = MemberRoles.BindingsOf(classModule with { ExcludedImplementedInterfaceNames = excludedImplements }, session.Symbols.Resolver,
                parseResult.Designer, document);
            declarationErrors = declarationErrors.AddRange(ClassModuleEventSemantics.CheckHandlers(
                classModule, session.Symbols.Resolver, parseResult.Designer, handler => IsRefused(handler, written, members, parseResult.Trivia, deadRanges, procedureModels)));
        }

        var moduleModel = new ModuleSemanticModel(module.Uri, declarationErrors, procedureModels.ToImmutable())
        {
            Is64Bit = session.Environment.Is64Bit,
            // a language that has no such directive has no fact to state about it.
            OptionExplicit = session.Environment.Language is { HasOptionExplicit: false } ? null : module is VBModuleSymbol { Directives.Explicit: true },
            // the module's, as ModuleAssembly gave them to its symbol.
            Directives = module is VBModuleSymbol { Directives: var directives } ? directives : null,
            Declarations = DeclarationUsage.Of(
                declared, procedureModels, bindings,
                symbol => DeclarationShadowing.Of(symbol, session.Symbols.Resolver, session.Symbols.Scopes, module.Uri), byRefArguments, declarationFacts,
                excludedBranchNames,
                symbol => StatementsCompiledOn(asWritten, symbol.Name, platforms), namesInUnanalyzedCode: unanalyzedNames)
                .Select(fact => assignedSubtypes.TryGetValue(fact.Symbol, out var subtypes) ? fact with { AssignedSubtypes = subtypes } : fact)
                .ToImmutableArray(),
            Language = session.Environment.Language?.Id,
            Class = module is VBClassModuleSymbol declaredClass ? ClassFlagsOf(declaredClass, members) : null,
            Document = document,
            Classes = ClassFacts.Of(syntaxTree, procedureModels, declared),
            DocumentModules = DocumentModuleNames.Of(session.Symbols.Resolver, session.Symbols.Scopes.Global, module.Uri),
            UndefinedConditionalConstants = PrecompilerLiveBranchEvaluator.UndefinedConstantsOf(session, module.Uri, parseResult.PrecompilerTrivia),
            ProjectConditionalConstants = ProjectConditionalConstants.FactsOf(session, module.Uri),
            Win64OnlySetOnWindows = session.Environment.Win64OnlySetOnWindows,
            Expressions = (declarationFacts ?? ModuleDeclarationFacts.None).Expressions,
        };

        // kept whether or not the module loads: what is wrong with a module is what is asked after. What the language core states about the code is found out by
        // evaluating it, which only a procedure with nothing wrong with it can be, and takes longer than anything above: the model is stored now, and the
        // facts are added to it when they are ready. The evaluation is given what it needs of the session as it is at this moment, because it is not done here.
        var sweep = sweepable.Count == 0
            ? null
            : ModuleSweep.Prepare(session, syntaxTree.SourceLocation.Uri, sweepable, errorDetails, syntaxTree, module.Uri,
                readSubtypes.ToImmutable(), moduleModel.Procedures, concatenations);
        // and each member with the declarations its annotations are above, which an extension may call it from outside the project by
        // (SemanticModelStore.AcrossProject).
        image.Semantics.Store(moduleModel, sweep is null ? null : sweep.Evaluate, declarationFacts, excludedBranchNames, platforms,
            LateBoundNames.Of(syntaxTree, moduleModel.Procedures), unanalyzedNames, byRefArguments,
            AnnotatedMembersOf(parseResult.First ?? parseResult, asWritten, members), implementedInExcludedBranches);

        return Loaded(module, procedures, moduleModel.CompileErrors, parseResult, deadRanges, from);
    }

    // the places of a procedure the environment's execution policy halts, known from its bound code before the run (RD-VBAL §2.6.2): a compile error each,
    // so the program does not start. An Open for Binary or Random with Access Read is one only where the policy halts both what it reads and what it writes.
    // A settings member reaches the registry only where the environment keeps its settings there, and its own settings file otherwise.
    // A Declare is halted by the strictest rule that matches its library and entry point, which the error names by its key.
    // Where the policy halts no category and no rule of a library or member halts, which is most environments, no procedure is looked at for it.
    private IEnumerable<VBCompileErrorInfo> HaltedIn(InstructionList body, ProcedureSemanticModel model, HashSet<ExecutionCategory> halted)
    {
        if (halted.Count == 0)
        {
            yield break;
        }

        var policy = session.Environment.ExecutionPolicy;
        var registry = StdLib.StdLibDispatcher.KeepsSettingsInRegistry(session.Environment);
        foreach (var site in PolicedCallSites.Of(body, model, session.Symbols.Scopes))
        {
            var halting = new List<string>(site.Categories.Count);
            foreach (var category in site.Categories.Select(category => StdLib.StdLibDispatcher.CategoryOf(category, registry)))
            {
                if (!halted.Contains(category) || policy.RuleFor(category, site.Target, null, out var key).Mode is not ExecutionPolicyMode.Halt)
                {
                    break;
                }

                halting.Add(key is null ? category.ToString() : $"{category} ({key})");
            }

            if (halting.Count == site.Categories.Count)
            {
                yield return VBCompileErrorInfo.For(VBCompileErrorId.BlockedByExecutionPolicy, site.Location,
                    string.Format(Exceptions.VBCompileError_BlockedByExecutionPolicy_Verbose, site.Name, string.Join(", ", halting)));
            }
        }
    }

    // the categories some call of which the policy halts: by the category's rule, or by a rule of one of its libraries or members.
    private HashSet<ExecutionCategory> HaltedCategories()
    {
        var policy = session.Environment.ExecutionPolicy;
        return policy.IsPassThrough ? []
            : [.. Enum.GetValues<ExecutionCategory>().Where(category => policy.StrictestMode(category) is ExecutionPolicyMode.Halt)];
    }

    // the module's procedures loaded, when nothing is wrong with its code, and what is wrong with it.
    private ImmutableArray<string> Loaded(
        Symbol module, List<KeyValuePair<SemanticId, InstructionList>> procedures, IEnumerable<VBCompileErrorInfo> compileErrors, ModuleParseResult parseResult,
        ImmutableArray<SDK.Model.Source.SourceLocation> deadRanges, (string Request, int Version)? from)
    {
        // what the error is, and the detail that says which of the module's statements it is about. A module with a syntax error is not loaded either, so that a
        // run of it is refused before any of it runs (RD-VBAL 2.6.1): what the parser could not read is no code - a statement it read up to the error, an
        // expression kept as text - and the statements around it would run without it. The syntax errors are the parser's, which the module's model does not
        // repeat. One in a branch of a #If that is excluded is in no code of the module: the branch is not compiled, and is no part of the run.
        //
        // A block that a dead branch opens and does not close is reported where its end was expected, which can be live (the End Sub after the #End If). The
        // parser reads every branch, and the live statements after the branch are in that block: the tree is not the code MS-VBA compiles, which runs them.
        // RD-VBA refuses the run, and says why (RD-VBAL 2.6.1).
        var errors = compileErrors.Select(error => (error.Description, error.Verbose))
            .Concat(parseResult.SyntaxErrors.Where(error => !IsDead(error.Location, deadRanges))
                .Select(error => error.StatementStart is { } statement && IsDead(error.Location with { Range = new(statement, statement) }, deadRanges)
                    ? (error.Description, Verbose: Exceptions.VBCompileError_BlockNotClosedInItsBranch_Verbose)
                    : (error.Description, error.Verbose)))
            .Select(error => string.IsNullOrEmpty(error.Verbose) || error.Verbose == error.Description
                ? error.Description
                : $"{error.Description}: {error.Verbose}").ToImmutableArray();

        if (errors.IsEmpty)
        {
            image.Load(module.Uri, procedures, from);
        }

        return errors;
    }

    // A module-level array is allocated when its symbol is defined, which is before anything could reduce the constant expressions
    // its bounds are: it has no dimensions then. Now it can, and an array that is still without them is given the ones it was
    // declared with. (A variable of a class is allocated with each object, when the code is running.)
    private void SizeFixedSizeArrays(IReadOnlyList<VBTypeMemberSymbol> members)
    {
        if (session.Symbols.Defaults is not { } defaults)
        {
            return;
        }

        foreach (var member in members)
        {
            if (member.ScopeKind is not ScopeKind.Module
                || member is not ITypedSymbol { ResolvedType: var type }
                || !session.Symbols.Resolver.TryGetAddress(member, out var address)
                || !session.Symbols.Resolver.TryRead(address, out var handle))
            {
                continue;
            }

            switch (type)
            {
                case VBFixedSizeArrayType when member.TryGetProperty(SymbolProperties.ArrayBounds, out _)
                    && type.CreateValue(handle!) is VBArrayValue { IsInitialized: false }
                    && defaults.DefaultValueOf(member) is VBArrayValue { IsInitialized: true } sized:
                    handle!.SetValue(session.Symbols.Resolver, SymbolAddressTable.BoxedValue(sized));
                    (session.Symbols as SessionSymbols)?.StartsAs(member, sized);
                    break;

                // a record whose fixed-size array field is still without its elements is given the fields it starts with: nothing has run that
                // assigned it. It is allocated again, for its elements are in it (VBUserDefinedTypeLayout): the storage it was given had none in that
                // field. A record that has them, its module loaded again at an edit, keeps its values and its address.
                case VBUserDefinedType record when HasFixedSizeArrayField(session.Symbols.Resolver, record, [])
                    && type.CreateValue(handle!) is VBUserDefinedTypeValue current && LacksElements(current)
                    && defaults.DefaultValueOf(member) is VBUserDefinedTypeValue sized:
                    _ = session.Symbols.Resolver.TryAllocate(member, sized, out _);
                    break;
            }
        }

        // what an edit of the bounds is told by, when a program next starts (SessionSymbols.ApplyEditedSizes).
        (session.Symbols as SessionSymbols)?.NoteSizes(members);
    }

    // MS-VBAL §5.2.4.1.2, §5.2.3.1: whether the class has a default instance, and whether its objects - the default instance among them - hold state: a variable
    // the class declares at module level, of which each object has a distinct one, or a Static local of one of its members, which MS-VBA gives each object
    // its own of too (observed in Excel), where MS-VBAL gives a static local module extent.
    private static ClassModuleSemanticFlags ClassFlagsOf(VBClassModuleSymbol classModule, IReadOnlyList<VBTypeMemberSymbol> members)
        => (classModule.GetProperty(SymbolProperties.PredeclaredId) ? ClassModuleSemanticFlags.DefaultInstance : ClassModuleSemanticFlags.None)
            | (members.Any(member => member is VBModuleFieldVariableMemberSymbol
                || MemberLocals.Of(member).Any(local => local is VBLocalVariableSymbol { IsStatic: true }))
                ? ClassModuleSemanticFlags.Stateful
                : ClassModuleSemanticFlags.None)
            // MS-VBAL §5.2.4.1.1: VB_Exposed = True makes the class accessible to the projects that reference this one.
            | (classModule.Directives.Exposed ? ClassModuleSemanticFlags.Exposed : ClassModuleSemanticFlags.None);

    // directly, or in a record that is a field of it. A type that holds itself is not one MS-VBA compiles, and is looked into once. The fields are the type's
    // as the session has it now (CurrentTypes).
    private static bool HasFixedSizeArrayField(IRuntimeSymbolResolver resolver, VBUserDefinedType declared, HashSet<VBUserDefinedType> seen)
        => CurrentTypes.Of(resolver, declared) is var record && seen.Add(record) && record.Fields().Any(field => field.ResolvedType switch
        {
            VBFixedSizeArrayType => true,
            VBUserDefinedType nested => HasFixedSizeArrayField(resolver, nested, seen),
            _ => false,
        });

    // whether a fixed-size array field of the record, or of a record field of it, is without its elements.
    private static bool LacksElements(VBUserDefinedTypeValue record)
        => record.TypeInfo is VBUserDefinedType declared
            && declared.Fields().Select((field, at) => (field.ResolvedType, Held: record.StoredFieldAt(at))).Any(field => field switch
            {
                (VBFixedSizeArrayType, not VBArrayValue { IsInitialized: true }) => true,
                (_, VBUserDefinedTypeValue nested) => LacksElements(nested),
                _ => false,
            });

    // Excel and VB6 refuse a handler that does not match its event when there is anything in it, and an empty one that is Public when the module calls it.
    private static bool IsRefused(
        VBTypeMemberSymbol handler, ModuleNode written, IReadOnlyList<VBTypeMemberSymbol> members, ImmutableArray<SyntaxNode> trivia,
        ImmutableArray<SDK.Model.Source.SourceLocation> deadRanges, IEnumerable<ProcedureSemanticModel> procedures)
    {
        var declaration = written.Children.OfType<MemberDeclarationNode>().Select(member => LiveHeaderOf(member, members, deadRanges))
            .FirstOrDefault(live => live.Procedure?.SemanticId == handler.SemanticId).Declaration;
        return declaration is not null
            && (!ClassModuleEventSemantics.IsEmptyHandler(declaration, trivia, new StaticSemanticsOptions(deadRanges))
                || handler.AccessModifier is AccessModifier.Public or AccessModifier.Implicit
                    && procedures.Any(procedure => procedure.Expressions.Values.Any(expression => expression.Binding == handler.SemanticId)));
    }

    // the first header of a declaration that is in no dead branch and declares a procedure the session defines, with the body; none when there is none.
    private static (MemberDeclarationNode? Declaration, VBTypeMemberSymbol? Procedure) LiveHeaderOf(
        MemberDeclarationNode written, IReadOnlyList<VBTypeMemberSymbol> members, ImmutableArray<SDK.Model.Source.SourceLocation> deadRanges)
    {
        foreach (var header in written.WithEachHeader())
        {
            if (IsDead(header.SourceLocation, deadRanges))
            {
                continue;
            }

            if (FindMember(members, header) is { } procedure)
            {
                return (header, procedure);
            }
        }

        return default;
    }

    // MS-VBAL §5.2.3.5: the platforms each statement of a Declare is compiled on, in the order they are written: a procedure declared once in each #If
    // branch is one procedure. Not known when a condition one of them depends on is not.
    private static ImmutableArray<CompiledPlatforms>? StatementsCompiledOn(ModuleNode written, string name, ModulePlatforms platforms)
    {
        var statements = ImmutableArray.CreateBuilder<CompiledPlatforms>();
        foreach (var statement in written.Children.OfType<ExternalMemberDeclarationNode>()
            .Where(statement => string.Equals(statement.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            if (platforms.At(statement.SourceLocation) is not { } compiled)
            {
                return null;
            }

            statements.Add(compiled);
        }

        return statements.ToImmutable();
    }

    // the module as the constants compile it: each procedure with the header of its live branch, and a procedure whose every header is dead as it is written.
    private static ModuleNode WithLiveHeaders(ModuleNode syntaxTree, ImmutableArray<SDK.Model.Source.SourceLocation> deadRanges)
        => syntaxTree.Children.Any(node => node is MemberDeclarationNode { HeaderAlternatives.IsDefaultOrEmpty: false })
            ? syntaxTree with
            {
                Children = [.. syntaxTree.Children.Select(node => node is MemberDeclarationNode written
                    ? written.WithEachHeader().FirstOrDefault(header => !IsDead(header.SourceLocation, deadRanges)) ?? written
                    : node)],
            }
            : syntaxTree;

    // MS-VBA: a procedure whose every header is in a dead branch leaves the statements of its body that are live outside any procedure, and its closing
    // statement too when it is live: "Invalid outside procedure", at the first of them (recorded in Excel).
    private static VBCompileErrorInfo? HeaderlessBodyErrorOf(MemberDeclarationNode written, ImmutableArray<SDK.Model.Source.SourceLocation> deadRanges)
    {
        if (written is ExternalMemberDeclarationNode || written.WithEachHeader().Any(header => !IsDead(header.SourceLocation, deadRanges)))
        {
            return null;
        }

        var end = written.SourceLocation with { Range = new SDK.Model.Source.SourceRange(written.SourceLocation.Range.End, written.SourceLocation.Range.End) };
        var location = written.Children.SkipWhile(child => child is ParameterDeclarationNode or AsTypeExpressionNode)
            .FirstOrDefault(child => !IsDead(child.SourceLocation, deadRanges))?.SourceLocation
            ?? (IsDead(end, deadRanges) ? null : end);
        return location is { } at
            ? VBCompileErrorInfo.For(VBCompileErrorId.InvalidOutsideProcedure, at, Exceptions.VBCompileError_HeaderInDeadBranchesOnly_Verbose)
            : null;
    }

    // what starts at a location is dead when a dead branch of its own file contains it.
    private static bool IsDead(SDK.Model.Source.SourceLocation location, ImmutableArray<SDK.Model.Source.SourceLocation> deadRanges)
        => deadRanges.Any(dead => dead.Uri == location.Uri
            && location.Range.Start.CompareTo(dead.Range.Start) >= 0 && location.Range.Start.CompareTo(dead.Range.End) <= 0);

    // each member with its declarations in the tree the parser made, whose lines its annotations are above: a member declared in two branches of a #If has
    // both. What each annotation binds to is known when the platform's catalogue asks (AnnotatedMembers.EntryPoints).
    private static AnnotatedMembers? AnnotatedMembersOf(ModuleParseResult parse, SyntaxNode written, IReadOnlyList<VBTypeMemberSymbol> members)
    {
        if (!parse.Trivia.OfType<AnnotationTriviaNode>().Any())
        {
            return null;
        }

        ImmutableArray<(SemanticId, SyntaxNode)> declared = [.. written.Children.OfType<MemberDeclarationNode>()
            .Select(declaration => (Member: FindMember(members, declaration), Declaration: declaration))
            .Where(found => found.Member is not null)
            .Select(found => (found.Member!.SemanticId, (SyntaxNode)found.Declaration))];
        return declared.IsEmpty ? null : new AnnotatedMembers(parse, declared);
    }

    // a name is not enough: the accessors of a property share one, and the declaration says which it is.

    private static VBTypeMemberSymbol? FindMember(IReadOnlyList<VBTypeMemberSymbol> members, MemberDeclarationNode declaration)
        => declaration.Name is { Length: > 0 } name
            ? members.FirstOrDefault(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase) && KindOf(member) == declaration.MemberKind)
            : null;

    private static MemberKind? KindOf(VBTypeMemberSymbol member) => member switch
    {
        VBPropertyGetMemberSymbol => MemberKind.PropertyGet,
        VBPropertyLetMemberSymbol => MemberKind.PropertyLet,
        VBPropertySetMemberSymbol => MemberKind.PropertySet,
        VBFunctionMemberSymbol => MemberKind.Function,
        VBProcedureMemberSymbol => MemberKind.Procedure,
        _ => null,
    };

    // every Const this module declares, module-level and procedure-local, and every Enum member whose value is written, as the session knows them.
    // The AST names them; the session symbols are what carry the expression to reduce and the identity
    // the folded value is keyed by. A constant declared by another module is not here — it is folded on
    // first use instead, and still only once.
    private static IEnumerable<Symbol> ConstantsOf(
        IRuntimeSession session, ModuleNode syntaxTree, Symbol module, IReadOnlyList<VBTypeMemberSymbol> members)
    {
        foreach (var declaration in syntaxTree.Children.OfType<ConstantDeclarationNode>())
        {
            if (session.Symbols.TryResolveValue(declaration.Name, module, out var constant))
            {
                yield return constant;
            }
        }

        foreach (var member in members)
        {
            foreach (var enumMember in ConstantExpressionStaticSemantics.EnumMembersWithAValue(session.Symbols.Resolver, member))
            {
                yield return enumMember;
            }

            foreach (var local in MemberLocals.Of(member).OfType<VBLocalConstantSymbol>())
            {
                yield return local;
            }
        }
    }
}
