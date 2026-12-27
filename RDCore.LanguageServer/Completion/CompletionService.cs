using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Folding;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Services.Completion;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Completion;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Commands;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using ProjectModules = System.Collections.Generic.IReadOnlyList<(System.Uri Uri, RDCore.SDK.Model.AST.Declarations.ModuleNode Module)>;

namespace RDCore.LanguageServer.Completion;

/// <summary>
/// What can be written at a position of a module (<strong>LSP 3.17</strong> §Completion Request): the names a list offers there, of a document the server holds, or
/// of a module a client supplies.
/// </summary>
internal interface ICompletionService
{
    /// <summary>
    /// The completion list at a position of a document the server holds.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="position">The position of the cursor, in the text of the document.</param>
    /// <param name="token">A token that cancels the request.</param>
    /// <param name="triggerCharacter">
    /// The character that had the client ask, when one did (<strong>LSP 3.17</strong> <c>CompletionContext.triggerCharacter</c>): a <c>,</c>, a <c>(</c> or a
    /// space asks for the list of an argument whose parameter is an <c>Enum</c> or, for a space, of the word a statement cannot end at, and is answered nothing
    /// elsewhere (<see cref="ArgumentTriggerCharacters"/>);
    /// a <c>@</c> asks for the annotations legal where it starts an annotation, and is answered nothing elsewhere (<see cref="AnnotationTriggerCharacter"/>).
    /// </param>
    /// <param name="insertReplace">
    /// Whether the client takes an item's edit as an insert range and a replace range (<strong>LSP 3.17</strong> <c>insertReplaceSupport</c>): each item is then
    /// given both, the replaced one to the end of the word the cursor is in (<see cref="CompletionCandidates.ListOf"/>).
    /// </param>
    /// <param name="items">
    /// What the client says of the completion items it takes (<strong>LSP 3.17</strong> <c>completionItem</c>): a client that takes snippets is offered the
    /// keywords that start a block as the block (<see cref="CompletionSnippets"/>).
    /// </param>
    /// <returns>The list; empty for a document the server does not hold, and where nothing is written - in a comment, in a string literal.</returns>
    Task<CompletionList> CompleteDocumentAsync(Uri documentUri, Position position, CancellationToken token, string? triggerCharacter = null,
        bool insertReplace = false, CompletionItemCapabilityOptions? items = null);

    /// <summary>
    /// The completion list at a position of a module a client supplies, which stands for the module of the workspace by its name.
    /// </summary>
    /// <param name="moduleName">The module's programmatic name.</param>
    /// <param name="source">The source of the module.</param>
    /// <param name="position">The position of the cursor, in <paramref name="source"/>.</param>
    /// <param name="token">A token that cancels the request.</param>
    /// <param name="triggerCharacter">The character that had the client ask, as <see cref="CompleteDocumentAsync"/> has it.</param>
    Task<CompletionList> CompleteFragmentAsync(string moduleName, string source, Position position, CancellationToken token, string? triggerCharacter = null);

    /// <summary>
    /// The completion list of the arguments of a client's command that is being typed at its prompt, as its verb describes them (<see cref="VerbDescriptor"/>).
    /// </summary>
    /// <param name="moduleName">The module's programmatic name: what the command acts on.</param>
    /// <param name="source">The source of the module, whose lines a line number names and whose procedure an expression is evaluated in.</param>
    /// <param name="command">The verb, and what is typed after it.</param>
    /// <param name="token">A token that cancels the request.</param>
    Task<CompletionList> CompleteCommandAsync(string moduleName, string source, SessionCommandCompletion command, CancellationToken token);

    /// <summary>
    /// What the call being written at a position of a document the server holds takes (<strong>LSP 3.17</strong> §Signature Help): the signature of what is
    /// called, the parameter the argument at the cursor is given to, and what both do.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="position">The position of the cursor, in the text of the document.</param>
    /// <param name="token">A token that cancels the request.</param>
    /// <returns>The signature help; <see langword="null"/> where no call is being written, or what is called is no procedure the workspace has.</returns>
    Task<SignatureHelp?> SignatureHelpDocumentAsync(Uri documentUri, Position position, CancellationToken token);

    /// <summary>
    /// What the call being written at a position of a module a client supplies takes, the module standing for the module of the workspace by its name.
    /// </summary>
    /// <param name="moduleName">The module's programmatic name.</param>
    /// <param name="source">The source of the module.</param>
    /// <param name="position">The position of the cursor, in <paramref name="source"/>.</param>
    /// <param name="token">A token that cancels the request.</param>
    Task<SignatureHelp?> SignatureHelpFragmentAsync(string moduleName, string source, Position position, CancellationToken token);

    /// <summary>
    /// The characters that have a client ask for a list before a name is started: after the <c>(</c> of an argument list, after a <c>,</c>, and the space
    /// that follows either or the name of a call statement. The list is answered for an argument whose parameter is an <c>Enum</c>, and for a space after a word
    /// the statement cannot end at and goes on with a short list (<c>As</c>, <c>New</c>, <c>Exit</c>, <c>On Error</c>: <see cref="CompletionRules.IsWordRequired"/>);
    /// a client that asks after any other is answered nothing, as it is not in the middle of a name.
    /// </summary>
    static IReadOnlyCollection<string> ArgumentTriggerCharacters { get; } = ["(", ",", " "];

    /// <summary>
    /// The character that has a client ask for the annotations legal where it is typed: the <c>@</c> right after the <c>'</c> that starts a comment
    /// (<see cref="AnnotationSite"/>). Typed anywhere else, it is answered nothing: it is the type hint of a <c>Currency</c> (<c>x@</c>), or text.
    /// </summary>
    static string AnnotationTriggerCharacter => "@";
}

/// <inheritdoc cref="ICompletionService"/>
/// <remarks>
/// <para>
/// Code that is being typed seldom parses: <c>x = Widget.</c> is a syntax error until the member is written. What is known for sure is the text of the line before
/// the cursor (<see cref="CompletionSite"/>), and the rest of the module, which the line is taken out of before it is parsed - so that what the module declares
/// is known whatever the line is. The line goes back in as the one thing the list needs of it: for a member access, an assignment of the expression the member is
/// accessed on, which the static semantics give the type of, and the type its members.
/// </para>
/// <para>
/// The module is composed with the workspace's other modules and the libraries the project references, in their place, as the symbols of the workspace are
/// (<see cref="WorkspaceSymbolResolver"/>); nothing of it is sent to the environment host, whose model is of the code that is loaded and not of the code being typed.
/// </para>
/// <para>
/// An <c>Object</c> or a <c>Variant</c> has no members known when the code is written. For a variable of one, the list offers the members of the classes the module
/// <c>Set</c>s it to an object of, when <c>CreateObject</c> creates it with a constant identifier (<see cref="ObjectClassInference"/>) - read from the library's
/// description when the project does not reference it, without the workspace being composed with it. That is a fact for the list only: the member stays late-bound.
/// </para>
/// <para>
/// A member the procedure accesses on a name that its type does not say it has (of a class of the project, of a type nothing declares, an <c>Object</c> or
/// a <c>Variant</c>, or a name nothing declares) is offered too, marked as inferred from the code's use of it (RD-VBAL §2.4.4): the static pass of the
/// procedure states it (<see cref="DeferredMemberFact"/>), as it does for Generate From Use, which writes the member.
/// </para>
/// </remarks>
internal sealed class CompletionService(
    IWorkspaceDocumentService documents,
    IParsingClientService parsing,
    IReferencedProjectService referencedProjects,
    IReferencedLibraryService referencedLibraries,
    ILibrarySource librarySource,
    ClientVerbRegistry verbs,
    IOptions<SdkAppOptions> options,
    ILogger<CompletionService> logger,
    IWorkspaceProjects workspaceProjects,
    WorkspaceCompositionCache? compositions = null,
    PlatformAnnotations? annotations = null) : ICompletionService
{
    // the name the expression a member is accessed on is assigned to, in the line that stands for the one being typed: a name no module declares.
    private const string Probe = "RDCoreCompletionProbe";

    // the workspace as each list composed it last: a name typed on the same line is completed in the same composition.
    private readonly WorkspaceCompositionCache _compositions = compositions ?? new();

    // the parse of a fragment with the designer of its document: the very same parse for the same two, which is what makes it the same composition.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ModuleParseResult, Tuple<FormDescriptor, ModuleParseResult>> _designed = [];

    private static readonly CompletionList Empty = new(isIncomplete: false);

    public async Task<CompletionList> CompleteDocumentAsync(Uri documentUri, Position position, CancellationToken token, string? triggerCharacter = null,
        bool insertReplace = false, CompletionItemCapabilityOptions? items = null)
    {
        if (!documents.TryGetDocument(documentUri, out var document))
        {
            return Empty;
        }

        // a program of the platform's BASIC is the body of a module's one procedure: its lines are lines of that module further down.
        var isProgram = BasicProgramText.IsProgram(document.Id.Uri.GetFileSystemPath());
        var source = ParsingClientService.ModuleSourceOf(document);
        var line = isProgram ? position.Line + BasicProgramText.HeaderLines : position.Line;

        var moduleName = (parsing.TryGetCached(documentUri, out var cached) ? (cached.First ?? cached).SyntaxTree?.GetDeclaredName() : null) ?? document.Name;
        var answer = await CompleteAsync(documentUri, moduleName, ParsingClientService.ModuleTypeOf(document), source, line, position, token,
            IsArgumentTrigger(triggerCharacter), insertReplace, items, triggerCharacter == ICompletionService.AnnotationTriggerCharacter);
        return AnsweredTo(triggerCharacter, answer);
    }

    public async Task<CompletionList> CompleteFragmentAsync(
        string moduleName, string source, Position position, CancellationToken token, string? triggerCharacter = null)
    {
        var moduleUri = SymbolUri.Module(documents.WorkspaceRoot, moduleName);
        var kind = ModuleKinds.Of((RDCoreModule?)null, source);
        var answer = await CompleteAsync(moduleUri, moduleName, kind, source, position.Line, position, token, IsArgumentTrigger(triggerCharacter),
            annotationTrigger: triggerCharacter == ICompletionService.AnnotationTriggerCharacter);
        return AnsweredTo(triggerCharacter, answer);
    }

    // a client that asked for a list because a character was typed, and is answered no item, takes that as the whole list: VS Code closes the session at
    // the next letter and starts no other for it. An incomplete list is asked for again as the word grows.
    private static CompletionList AnsweredTo(string? triggerCharacter, CompletionList list)
        => triggerCharacter is not null && !list.Items.Any() ? new CompletionList(isIncomplete: true) : list;

    public async Task<CompletionList> CompleteCommandAsync(string moduleName, string source, SessionCommandCompletion command, CancellationToken token)
    {
        // a verb the client did not register is one nothing is known of: its arguments are offered nothing.
        if (!verbs.TryGet(command.Verb, out var verb))
        {
            return Empty;
        }

        var items = new List<CompletionItem>();
        foreach (var site in VerbCompletion.Read(verb, command.Arguments))
        {
            switch (site.Argument.Kind)
            {
                case VerbArgumentKind.Keyword or VerbArgumentKind.Choice:
                    items.AddRange(site.Argument.Values.Select((value, index) => new CompletionItem
                    {
                        Label = value.Value,
                        Kind = site.Argument.Kind == VerbArgumentKind.Keyword ? CompletionItemKind.Keyword : CompletionItemKind.EnumMember,
                        Detail = value.Description,
                        SortText = $"1{index:D4}",
                    }));
                    break;

                case VerbArgumentKind.LineNumber:
                    items.AddRange((await NumberedLinesAsync(moduleName, source, site.Argument.LineFilter, token)).Select((line, index) => new CompletionItem
                    {
                        Label = line.Number,
                        Kind = CompletionItemKind.Value,
                        Detail = line.Statement,
                        SortText = $"0{index:D6}",
                    }));
                    break;

                case VerbArgumentKind.Expression:
                    items.AddRange(await CompleteExpressionAsync(moduleName, source, site.Typed, site.EvaluatedAt, token));
                    break;

                // a key is completed a part at a time, as a member is: the client asks again after each `.`, for what is in the section before it.
                case VerbArgumentKind.Setting:
                    items.AddRange(VerbCompletion.SettingPartsAfter(site.Argument.Settings, site.Typed).Select((part, index) => new CompletionItem
                    {
                        Label = part.Part,
                        Kind = part.Setting is null ? CompletionItemKind.Module : CompletionItemKind.Property,
                        Detail = part.Setting?.Description,
                        SortText = $"0{index:D4}",
                    }));
                    break;

                case VerbArgumentKind.SettingValue when site.Setting is { } setting:
                    items.AddRange(setting.Choices.Select((choice, index) => new CompletionItem
                    {
                        Label = choice,
                        Kind = CompletionItemKind.EnumMember,
                        SortText = $"0{index:D4}",
                    }));
                    break;
            }
        }

        return new CompletionList(items.DistinctBy(item => item.Label, StringComparer.OrdinalIgnoreCase), isIncomplete: false);
    }

    // the numbered lines of the program, or the ones a block that spans more than one line starts at: the blocks are what the module's folding ranges say they are,
    // read off the program as it is, which need not be a program that parses without error.
    private async Task<IReadOnlyList<(string Number, string Statement)>> NumberedLinesAsync(string moduleName, string source, VerbLineFilter filter, CancellationToken token)
    {
        var lines = source.Split('\n');
        var numbered = CompletionPlacement.NumberedLinePositionsOf(lines);
        if (filter is not VerbLineFilter.BlockStarts)
        {
            return [.. numbered.Select(line => (line.Number, line.Statement))];
        }

        var parse = await parsing.ParseFragmentAsync(SymbolUri.Module(documents.WorkspaceRoot, moduleName), source, token);
        if (parse.SyntaxTree is not { } module)
        {
            return [];
        }

        var blocks = FoldingRangeProjector.Project(module).Where(range => range.Kind is null).Select(range => range.StartLine).ToHashSet();
        return [.. numbered.Where(line => blocks.Contains(line.Line)).Select(line => (line.Number, line.Statement))];
    }

    // the name of the procedure an expression evaluated in the module is completed in: it is the module's scope, and no name of it.
    private const string ModuleScope = "RDCoreCompletionScope";

    // an expression of a command is completed where it is evaluated (VerbArgument.EvaluatedAt): as the operand of a statement written just before the line it is
    // evaluated at - in that line's procedure and blocks, where the program waits - or, at no line the module has, in a procedure of its own added to the module,
    // where the names are the module's and the project's.
    private async Task<IEnumerable<CompletionItem>> CompleteExpressionAsync(string moduleName, string source, string expression, string? line, CancellationToken token)
    {
        const string Statement = "Debug.Print ";
        var lines = source.Split('\n').ToList();
        var at = line is null ? -1 : CompletionPlacement.LineLabelled(lines, line);
        if (at < 0)
        {
            at = lines.Count;
            lines.AddRange([$"Private Sub {ModuleScope}()\r", string.Empty, "End Sub\r"]);
            at++;
        }

        lines.Insert(at, Statement + expression + "\r");
        var list = await CompleteFragmentAsync(moduleName, string.Join('\n', lines), new Position(at, Statement.Length + expression.Length), token);
        return list.Items.Where(item => item.Label != ModuleScope);
    }

    private static bool IsArgumentTrigger(string? triggerCharacter)
        => triggerCharacter is not null && ICompletionService.ArgumentTriggerCharacters.Contains(triggerCharacter);

    // line is the line of the module's source; requested is the position as the client asked, in its own document, which the edits of the items are written
    // in (a program's lines are further down in its module).
    private async Task<CompletionList> CompleteAsync(
        Uri address, string moduleName, ModuleType kind, string source, int line, Position requested, CancellationToken token, bool argumentTrigger = false,
        bool insertReplace = false, CompletionItemCapabilityOptions? items = null, bool annotationTrigger = false)
    {
        var character = requested.Character;
        var lines = source.Split('\n');
        if (line < 0 || line >= lines.Length)
        {
            return Empty;
        }

        // an annotation's name is written right after the ' that starts a comment: what is offered there is the annotations legal where it is, and a @ typed
        // anywhere else asks for nothing.
        var typed = lines[line][..Math.Min(character, lines[line].TrimEnd('\r').Length)];
        if (AnnotationSite.Read(typed) is { ArgumentIndex: null } annotation)
        {
            return await AnnotationsAsync(address, kind, lines, line, annotation, requested, insertReplace, token);
        }

        if (annotationTrigger)
        {
            return Empty;
        }

        // a statement is read off its logical line: its physical lines are joined where a line continuation ends one.
        var logical = LogicalLine.At(lines, line, character);
        var before = logical.Before;
        var context = CompletionSite.Read(before);
        if (context.Kind == CompletionSiteKind.None)
        {
            return Empty;
        }

        // a name in a directive's condition, or in a #Const's value, is a conditional-compilation constant (MS-VBAL 5.6.10): those of the module, of its
        // project and the predefined ones are offered, and nothing else. No workspace is composed for it.
        if (context.Kind == CompletionSiteKind.ConditionalConstant)
        {
            return CompletionCandidates.ListOf(context.Prefix, [], CompletionCandidates.ConditionalConstants(lines, ProjectConstantsOf(address)), requested,
                insertReplace ? logical.After : null);
        }

        // a name that starts an argument of a call being written: what its parameter is declared as decides what the list offers first. A member is written in
        // an argument too, which an array is given to (UBound(r.Slots)).
        var call = context.Kind is CompletionSiteKind.Name or CompletionSiteKind.Member ? SignatureSite.Read(before) : null;
        var argument = context.Kind == CompletionSiteKind.Name ? call : null;

        // asked for by a character typed, a list is only of where an argument's value starts, or of where a space follows a word the statement cannot end at, and
        // goes on with one of a short list (As, New, Exit, On Error): anywhere else - a space after an operand - it would offer nothing, or the whole list at each
        // space, and the workspace is not composed for it. A comma or a ( is never the second.
        var required = argumentTrigger && before.EndsWith(' ') && CompletionRules.IsWordRequired(context);
        if (argumentTrigger && !required && argument?.IsWhereAValueStarts(before) != true)
        {
            return Empty;
        }

        // where the line is - in which procedure, in which blocks - is read off the lines as they are, which need not parse.
        var placement = CompletionPlacement.Read(lines, line);

        // a snippet is written with the line's own line end, and with its indentation for a client that does not add it: read before the line is taken out.
        var lineEnd = lines[line].EndsWith('\r') ? "\r\n" : line + 1 < lines.Length ? "\n" : string.Empty;
        var snippets = context.Kind == CompletionSiteKind.Name
            ? CompletionSnippets.For(items, options.Value.Formatting.ToOptions(), lines[line].TrimEnd('\r'), lineEnd)
            : null;

        // the line is taken out, and only what the list needs of it goes back in: what a member is accessed on - the one being completed, or the one whose
        // member is called.
        var qualifier = context.Kind == CompletionSiteKind.Member ? context.Qualifier : argument is { IsMemberAccess: true } ? argument.Qualifier : string.Empty;
        if (await ComposeAsync(address, moduleName, kind, lines, logical, line, qualifier, token) is not { } composed)
        {
            return Empty;
        }

        var (composition, module, workspaceRoot, moduleUri, completedKind, project) = composed;
        var tree = composition.ScopeTree;
        var origin = CompletionCandidates.OriginAt(tree, moduleUri, new SourcePosition(line, character), module.SourceLocation.Uri);
        var candidates = context.Kind switch
        {
            CompletionSiteKind.Name => CompletionRules.At(tree, composition.Resolver, origin, context, placement,
                new CompletionLanguage(completedKind.IsClass(), options.Value.Workspace.SupportedLanguage.HasBarePrint), snippets),
            CompletionSiteKind.Type or CompletionSiteKind.NewType => TypesOf(composition, origin, context),
            _ => MembersOf(composition, workspaceRoot, moduleUri, origin, context, module, project, line),
        };

        // a member call's procedure is found in the composition with its qualifier put back in the line, which a member completed in its argument takes instead.
        var signature = call is not null && (argument is not null || !call.IsMemberAccess)
            ? SignatureDescription.OfCall(ProcedureAt(call, composition, workspaceRoot, moduleUri, origin, module, project, line), composition.Resolver)
            : null;

        // after a named argument, every argument is named (MS-VBAL 5.6.13.1): nothing but the names of the parameters left is written where one starts.
        var namesOnly = argument is { NamesBefore.Count: > 0 } && argument.ArgumentName is null && argument.IsWhereAnArgumentStarts(context.Prefix);
        var names = signature is not null && argument is not null
            ? CompletionCandidates.NamedArgumentGroup(signature, argument, context.Prefix, logical.After)
            : new CompletionGroup([], IsSelectedWhenNothingIsTyped: false);

        // an argument an array is given to (of LBound, of UBound, of a parameter declared as an array) is offered the names it can be given, and no other.
        var written = context.Kind == CompletionSiteKind.Member
            ? before[^Math.Min(before.Length, context.Qualifier.Length + 1 + context.Prefix.Length)..]
            : context.Prefix;
        var arrays = call is null
            ? null
            : CompletionArrayArgument.Of(call, signature?.ActiveParameterOf(call.ArgumentIndex, call.ArgumentName) is { } given ? signature.Parameters[given] : null, written);

        // the constants of the Enum the argument's parameter is declared as come first, by name, the first of them selected: what is most likely to be written
        // there (MsgBox "Hello", vbYesNo).
        IReadOnlyList<CompletionCandidate> constants = !namesOnly && signature is not null && argument is not null
            && signature.ActiveParameterOf(argument.ArgumentIndex, argument.ArgumentName) is { } active
            && signature.Parameters[active].Type is VBEnumType constantsOf
                ? CompletionCandidates.ConstantsOf(tree, constantsOf)
                : [];
        // a ( , or space asks for a list where what is most likely written there is in a tier of its own: not a whole list at each comma, where the names rank
        // after the rest. Where a word is required, the list is short and all of it is what can be written.
        if (argumentTrigger && !required && constants.Count == 0 && (names.Candidates.Count == 0 || names.RanksAfterTheOthers))
        {
            return Empty;
        }

        // the name a qualifier is assigned to in the line that stands for the one typed is no name of the module.
        IReadOnlyList<CompletionCandidate> others = namesOnly
            ? []
            : [.. candidates.Where(candidate => !string.Equals(candidate.Label, Probe, StringComparison.OrdinalIgnoreCase))];

        // what an array argument is offered ranks in tiers of its own, local arrays first; nothing else is offered there.
        IReadOnlyList<CompletionGroup> arrayTiers = arrays?.GroupsOf(others, composition.Resolver) ?? [];
        var list = CompletionCandidates.ListOf(context.Prefix, [new(constants), names, .. arrayTiers],
            arrays is null ? others : [], requested, insertReplace ? logical.After : null);
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug("💡 {module} {line}:{character} ({kind} '{prefix}'): {constants} constant(s) and {names} name(s) {where}, {count} item(s) of {all} candidate(s).",
                moduleName, line, character, context.Kind, context.Prefix, constants.Count, names.Candidates.Count, names.RanksAfterTheOthers ? "last" : "first",
                list.Items.Count(), candidates.Count);
        }

        return list;
    }

    // the annotations legal where the one being typed is: the module is parsed with its line made an annotation of its own, and what that annotation binds
    // to is what any annotation written there binds to (AnnotationCompletion.PlaceOf). A document of blocks is several modules, the block's kind its own.
    private async Task<CompletionList> AnnotationsAsync(
        Uri address, ModuleType kind, string[] lines, int line, AnnotationSite site, Position requested, bool insertReplace, CancellationToken token)
    {
        var catalogue = annotations?.Catalogue;
        if (catalogue is null || !catalogue.Declarations.Any())
        {
            return Empty;
        }

        var probed = (string[])lines.Clone();
        probed[line] = AnnotationCompletion.ProbeLine(lines[line], site);
        var parse = await parsing.ParseFragmentAsync(address, string.Join('\n', probed), token);
        if (parse.SyntaxTree is null)
        {
            return Empty;
        }

        // a form's designer is read with the document, which the parse of a fragment of its text does not read: the document's own parse has it.
        if (parsing.TryGetCached(address, out var cached) && cached.Designer is { } designer)
        {
            parse = parse with { Designer = designer };
        }

        if (AnnotationCompletion.PlaceOf(new RDCoreDocument(address, parse), kind, site, line) is not { } place)
        {
            return Empty;
        }

        var after = insertReplace ? lines[line].TrimEnd('\r')[Math.Min(requested.Character, lines[line].TrimEnd('\r').Length)..] : null;
        return CompletionCandidates.ListOf(site.Name, [],
            AnnotationCompletion.CandidatesAt(catalogue, place, System.Globalization.CultureInfo.CurrentUICulture), requested, after);
    }

    public async Task<SignatureHelp?> SignatureHelpDocumentAsync(Uri documentUri, Position position, CancellationToken token)
    {
        if (!documents.TryGetDocument(documentUri, out var document))
        {
            return null;
        }

        var isProgram = BasicProgramText.IsProgram(document.Id.Uri.GetFileSystemPath());
        var source = ParsingClientService.ModuleSourceOf(document);
        var line = isProgram ? position.Line + BasicProgramText.HeaderLines : position.Line;

        var moduleName = (parsing.TryGetCached(documentUri, out var cached) ? (cached.First ?? cached).SyntaxTree?.GetDeclaredName() : null) ?? document.Name;
        return await SignatureHelpAsync(documentUri, moduleName, ParsingClientService.ModuleTypeOf(document), source, line, position.Character, token);
    }

    public Task<SignatureHelp?> SignatureHelpFragmentAsync(string moduleName, string source, Position position, CancellationToken token)
    {
        var moduleUri = SymbolUri.Module(documents.WorkspaceRoot, moduleName);
        var kind = ModuleKinds.Of((RDCoreModule?)null, source);
        return SignatureHelpAsync(moduleUri, moduleName, kind, source, position.Line, position.Character, token);
    }

    // the call being written, as its procedure is found: a name in the scope of the line, or a member of what its qualifier is - as a completion list after the
    // qualifier's dot would offer it.
    private async Task<SignatureHelp?> SignatureHelpAsync(Uri address, string moduleName, ModuleType kind, string source, int line, int character, CancellationToken token)
    {
        var lines = source.Split('\n');
        if (line < 0 || line >= lines.Length)
        {
            return null;
        }

        // the arguments of an annotation are a call's to what the annotation takes, as its extension declares it.
        if (AnnotationSite.Read(lines[line][..Math.Min(character, lines[line].TrimEnd('\r').Length)]) is { ArgumentIndex: { } index } annotation)
        {
            return AnnotationSignatureOf(annotation.Name, index);
        }

        var logical = LogicalLine.At(lines, line, character);
        if (SignatureSite.Read(logical.Before) is not { } site
            || await ComposeAsync(address, moduleName, kind, lines, logical, line, site.IsMemberAccess ? site.Qualifier : string.Empty, token) is not { } composed)
        {
            return null;
        }

        var (composition, module, workspaceRoot, moduleUri, _, project) = composed;
        var origin = CompletionCandidates.OriginAt(composition.ScopeTree, moduleUri, new SourcePosition(line, character), module.SourceLocation.Uri);
        var procedure = ProcedureAt(site, composition, workspaceRoot, moduleUri, origin, module, project, line);
        if (SignatureDescription.OfCall(procedure, composition.Resolver) is not { } signature)
        {
            return null;
        }

        var active = signature.ActiveParameterOf(site.ArgumentIndex, site.ArgumentName);
        return new SignatureHelp
        {
            Signatures = new Container<SignatureInformation>(signature.ToSignatureInformation(active)),
            ActiveSignature = 0,
            ActiveParameter = active,
        };
    }

    // the signature of an annotation of the catalogue, the argument being written given to its parameter; null for an annotation no extension declares.
    private SignatureHelp? AnnotationSignatureOf(string name, int argumentIndex)
    {
        if (annotations?.Catalogue is not { } catalogue || catalogue.Find(name) is not { } declared)
        {
            return null;
        }

        var signature = AnnotationCompletion.SignatureOf(catalogue, declared, System.Globalization.CultureInfo.CurrentUICulture);
        var active = signature.ActiveParameterOf(argumentIndex);
        return new SignatureHelp
        {
            Signatures = new Container<SignatureInformation>(signature.ToSignatureInformation(active)),
            ActiveSignature = 0,
            ActiveParameter = active,
        };
    }

    // what the call being written calls: a name in the scope of the line, or a member of what its qualifier is - as a completion list after the qualifier's
    // dot would offer it. The composition is the one with the qualifier put back in the line (ComposeAsync).
    private SDK.Model.Symbols.Abstract.Symbol? ProcedureAt(
        SignatureSite site, WorkspaceComposition composition, Uri workspaceRoot, Uri moduleUri, Uri origin, ModuleNode module, ProjectModules project,
        int line)
        => site.IsMemberAccess
            ? MembersOf(
                composition, workspaceRoot, moduleUri, origin, new CompletionSite(CompletionSiteKind.Member, Qualifier: site.Qualifier), module, project, line)
                .FirstOrDefault(candidate => string.Equals(candidate.Label, site.Name, StringComparison.OrdinalIgnoreCase))?.Symbol
            : composition.Resolver.ResolveValue(site.Name, SDK.Model.Symbols.Abstract.ScopeKind.Global, origin).Symbol;

    // the module with the logical line taken out - and, for a member access, put back as an assignment of what the member is accessed on, in the physical line
    // of the position - parsed and composed with the workspace; nothing when the module cannot be parsed even so. The lines keep their count, so a position
    // in the module is where it was. A document of blocks is several modules: the one completed is the module the line is in, a block's or the document's
    // own, and the others are composed with it.
    private async Task<(WorkspaceComposition Composition, ModuleNode Module, Uri WorkspaceRoot, Uri ModuleUri, ModuleType Kind, ProjectModules Project)?>
        ComposeAsync(
        Uri address, string moduleName, ModuleType kind, string[] lines, LogicalLine logical, int line, string qualifier, CancellationToken token)
    {
        for (var index = logical.FirstLine; index <= logical.LastLine; index++)
        {
            var terminator = lines[index].EndsWith('\r') ? "\r" : string.Empty;
            lines[index] = (index == line && qualifier.Length > 0 ? $"{Probe} = {qualifier}" : string.Empty) + terminator;
        }

        var parse = await parsing.ParseFragmentAsync(address, string.Join('\n', lines), token);
        if (parse.SyntaxTree is null)
        {
            return null;
        }

        // a form's controls are declared by its designer, which the parse of a fragment of its text does not read: the document's own parse has it.
        if (parsing.TryGetCached(address, out var cached) && cached.Designer is { } designer)
        {
            parse = WithDesigner(parse, designer);
        }

        // a document of no project's (a lone one, or one of a server with no workspace) is a project of its own: no module of the workspace is composed
        // with it. A fragment the shell completes is of the workspace.
        var isOwnProject = documents.WorkspaceRoot.Length == 0 || documents.IsLone(address);

        // any other document is completed in the project that loaded it, and so is a line typed at a prompt: the primary project's. A project of its own has
        // the document's address for a root, and references libraries only, as the host's analysis of it does.
        var root = isOwnProject ? string.Empty : documents.TryGetDocument(address, out var holder) ? holder.WorkspaceRoot : documents.WorkspaceRoot;
        var workspaceRoot = isOwnProject ? SymbolUri.RootOf(address, null) : SymbolUri.Root(root);
        var its = ParsedModules.Of(workspaceRoot, address, parse, moduleName, kind);
        var completed = its.FirstOrDefault(module => module.Range is { } range && line >= range.Start.Line && line <= range.End.Line) ?? its[0];
        if (completed.Parse.SyntaxTree is not { } syntaxTree)
        {
            return null;
        }

        // a project's names are bound among what it references, libraries and projects of the workspace, as the host's analysis of it binds them: of the
        // modules assembled, the document's among them, each symbol written in its module's document.
        IReadOnlyList<ModulePart> mine = [.. ParsedModules.PartsOf(address, parse, moduleName, kind)];
        var (assembled, _) = ParsedModule.Assemble(workspaceRoot, [.. isOwnProject ? [] : OtherParts(root, address, mine), .. mine]);
        var composition = referencedProjects.Compose(workspaceRoot, root, assembled, _compositions, token);

        // what the module's names are Set to, and what its procedures are passed, is written anywhere in the project: in the module as it is being written.
        ProjectModules project = [(completed.Uri, syntaxTree), .. assembled
            .Where(other => other.Uri.AbsoluteUri != completed.Uri.AbsoluteUri && other.Parse.SyntaxTree is not null)
            .Select(other => (other.Uri, other.Parse.SyntaxTree!))];
        return (composition, syntaxTree, workspaceRoot, completed.Uri, completed.Kind, project);
    }

    // the names of the conditional-compilation constants the .rdproj of the document's project defines, and the command line's for the primary project;
    // a document of no project's has none.
    private IEnumerable<string> ProjectConstantsOf(Uri address)
    {
        if (documents.WorkspaceRoot.Length == 0 || documents.IsLone(address))
        {
            return [];
        }

        var root = documents.TryGetDocument(address, out var holder) ? holder.WorkspaceRoot : documents.WorkspaceRoot;
        var project = workspaceProjects.Projects.FirstOrDefault(each => WorkspacePaths.Same(each.Root, root));
        if (project is null)
        {
            return [];
        }

        var info = project.Project.ProjectInfo;
        return (WorkspacePaths.Same(root, documents.WorkspaceRoot) ? options.Value.Workspace.WithDefines(info) : info).PrecompilerConstants.Keys;
    }

    private ModuleParseResult WithDesigner(ModuleParseResult parse, FormDescriptor designer)
    {
        lock (_designed)
        {
            if (_designed.TryGetValue(parse, out var designed) && ReferenceEquals(designed.Item1, designer))
            {
                return designed.Item2;
            }

            var withDesigner = parse with { Designer = designer };
            _designed.AddOrUpdate(parse, Tuple.Create(designer, withDesigner));
            return withDesigner;
        }
    }

    // the modules the workspace's other documents are the text of, each block of a document one of them, as the symbol sync assembles them. One named as one of
    // the completed document's is a second module of that name, and the completed document's is the one completed.
    private IEnumerable<ModulePart> OtherParts(string root, Uri completed, IReadOnlyList<ModulePart> mine)
    {
        foreach (var document in documents.GetProjectDocuments(root))
        {
            var uri = document.Id.Uri.ToUri();
            if (uri == completed || !parsing.TryGetCached(uri, out var parse) || parse.SyntaxTree is null)
            {
                continue;
            }

            foreach (var part in ParsedModules.PartsOf(uri, parse.First ?? parse, document.Name, ParsingClientService.ModuleTypeOf(document)))
            {
                if (!mine.Any(own => string.Equals(own.Name, part.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    yield return part;
                }
            }
        }
    }

    private static IReadOnlyList<CompletionCandidate> TypesOf(WorkspaceComposition composition, Uri origin, CompletionSite context)
    {
        var creatable = context.Kind == CompletionSiteKind.NewType;
        if (context.Qualifier.Length == 0)
        {
            return CompletionCandidates.Types(composition.ScopeTree, composition.Resolver, origin, creatable);
        }

        return CompletionCandidates.NamespaceOf(composition.Resolver, origin, context.Qualifier, typeContext: true) is { } owner
            ? CompletionCandidates.TypesOf(composition.ScopeTree, owner, origin, creatable)
            : [];
    }

    // the static semantics of the qualifier, of the With blocks around the line and of what the project Sets the qualifier to recurse once for each level of
    // each of them: they run on a large-stack thread, one for the list.
    private IReadOnlyList<CompletionCandidate> MembersOf(
        WorkspaceComposition composition, Uri workspaceRoot, Uri moduleUri, Uri origin, CompletionSite context, ModuleNode module, ProjectModules project,
        int line)
    {
        if (!LargeStackThread.IsCurrent)
        {
            return LargeStackThread.Run(() => MembersOf(composition, workspaceRoot, moduleUri, origin, context, module, project, line));
        }

        var scope = composition.ScopeTree.ScopeFor(origin);
        var site = new MemberSite(composition, workspaceRoot, moduleUri, module, project, scope,
            new StaticEnvironment(options.Value.Environment.Is64Bit) { Libraries = librarySource });

        // the object of the With blocks the line is in, outermost first: the expression of a nested one can start with a `.` of its own.
        (ExpressionNode Expression, VBType? Outer)? innermost = null;
        VBType? with = null;
        foreach (var block in module.Descendants().OfType<WithStatementNode>().Where(node => Spans(node, line)))
        {
            innermost = (block.WithExpression, with);
            with = TypeOf(site, block.WithExpression, with);
        }

        if (context.Qualifier.Length == 0)
        {
            return innermost is { } block ? MembersOfValue(site, block.Expression, block.Outer, with) : [];
        }

        if (CompletionCandidates.NamespaceOf(composition.Resolver, origin, context.Qualifier, typeContext: false) is { } owner)
        {
            return [.. CompletionCandidates.MembersOf(composition.ScopeTree, owner, origin), .. ControlsThrough(composition, moduleUri, origin, owner)];
        }

        // Debug is written only as the Debug.Print and Debug.Assert statements, never as a value the probe could be assigned: its members are its class's.
        if (composition.Resolver.ResolveValue(context.Qualifier, SDK.Model.Symbols.Abstract.ScopeKind.Global, origin).Symbol is VBPredeclaredInstanceSymbol debug
            && StandardLibrary.IsDebugObject(debug))
        {
            return CompletionCandidates.MembersOf(VBClassType.Of(debug.ClassModule));
        }

        var probe = module.Descendants().OfType<AssignmentStatementNode>().FirstOrDefault(node => node.SourceLocation.Range.Start.Line == line);
        return probe is not null ? MembersOfValue(site, probe.Value, with, TypeOf(site, probe.Value, with)) : [];
    }

    // where the members are listed: the composed workspace, the module being completed and the project's modules, and the scope of the line.
    private sealed record class MemberSite(
        WorkspaceComposition Composition, Uri WorkspaceRoot, Uri ModuleUri, ModuleNode Module, ProjectModules Project, LexicalScope Scope,
        StaticEnvironment Environment);

    // the members of the value of an expression, as its type gives them (KnownMembersOf); and the members the procedure accesses on it that its type does not
    // say it has (UsedMembersOf), each once.
    private IReadOnlyList<CompletionCandidate> MembersOfValue(MemberSite site, ExpressionNode expression, VBType? with, VBType? type)
    {
        var known = KnownMembersOf(site, expression, with, type);
        var used = UsedMembersOf(site, expression)
            .Where(candidate => !known.Any(member => string.Equals(member.Label, candidate.Label, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return used.Count == 0 ? known : [.. known, .. used];
    }

    // the members a procedure accesses on a name that its type does not say it has (DeferredMemberFact), the static pass of the procedure the name is written
    // in states: after `c.Pack 3`, `c.` offers Pack, whether c is of a class of the project that has no Pack, of a type nothing declares, an Object, or a
    // name nothing declares. Each is marked as inferred, from the code's use of it; Generate From Use writes it from the same facts.
    private static IEnumerable<CompletionCandidate> UsedMembersOf(MemberSite site, ExpressionNode expression)
    {
        if (expression is not SimpleNameExpressionNode name
            || site.Module.Children.OfType<MemberDeclarationNode>().FirstOrDefault(member => member is not ExternalMemberDeclarationNode
                && member.SourceLocation.Range.Start <= name.SourceLocation.Range.Start
                && name.SourceLocation.Range.End <= member.SourceLocation.Range.End) is not { } procedure)
        {
            return [];
        }

        var model = StatementStaticSemanticsEvaluator.Analyze(
            new SDK.Model.Symbols.Abstract.SemanticId(site.Scope.Uri), new StatementBlock([.. procedure.Children]), default, procedure.MemberKind,
            new StaticEvaluationContext(site.Composition.Resolver, site.Scope, Environment: site.Environment));
        return model.DeferredMembers
            .Where(fact => string.Equals(fact.Receiver, name.IdentifierName, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(fact => fact.Member, StringComparer.OrdinalIgnoreCase)
            .Select(fact => new CompletionCandidate(fact.Member,
                fact.Uses.Any(use => use.Kind is DeferredUseKind.Call) ? CompletionItemKind.Method : CompletionItemKind.Property, null, null, null, 0)
            {
                IsInferred = true,
            });
    }

    // the members of the value of an expression: those of its declared type; or, when that is an Object or a Variant, which has none known when the code is
    // written, those of every class the project Sets it to an object of (ObjectClassInference), each marked as inferred - a fact for the list, which changes
    // nothing of what the expression is.
    private IReadOnlyList<CompletionCandidate> KnownMembersOf(MemberSite site, ExpressionNode expression, VBType? with, VBType? type)
    {
        var context = new StaticEvaluationContext(site.Composition.Resolver, site.Scope, EnclosingWithTargetType: with, Environment: site.Environment);

        // a name nothing declares under Option Explicit is a compile error, and has no type: it is a variable of the procedure all the same.
        var isUndeclared = type is null && expression is SimpleNameExpressionNode name
            && site.Composition.Resolver.ResolveValue(name, SDK.Model.Symbols.Abstract.ScopeKind.Local, site.Scope.Uri).Symbol is null;
        if (!isUndeclared && type is not (VBObjectType or VBVariantType))
        {
            if (type is null)
            {
                return [];
            }

            // a type is read as the composition has it now: what the members of a class of the workspace return is bound by then, and a class a library names
            // before it reads it is the class of that name (CurrentTypes).
            type = CurrentTypes.Of(site.Composition.Resolver, type);

            // a UserForm's control is its class and the extender it is wrapped in: Left, SetFocus, Visible (FormControlExtender). The form the control is of
            // says which, whichever module it is reached from.
            return ObjectValueStaticSemantics.DesignerControlOf(context, expression) is { } control
                && site.Composition.DesignerOf(control.ParentUri) is { } designer
                && FormClasses.ExtenderOf(designer, site.Composition.Resolver, site.ModuleUri) is { } extender
                ? [.. CompletionCandidates.MembersOf(type).Concat(CompletionCandidates.MembersOf(VBClassType.Of(extender)))
                    .DistinctBy(candidate => candidate.Label, StringComparer.OrdinalIgnoreCase)]
                : [.. CompletionCandidates.MembersOf(type),
                    .. ControlsThrough(site.Composition, site.ModuleUri, site.Scope.Uri, (type as VBClassType)?.Symbol)];
        }

        return ObjectClassInference.InferredMembersOf(context, expression, site.Composition.ScopeTree, site.Project,
            library => referencedLibraries.DescribedSymbolsOf(site.WorkspaceRoot, library));
    }

    // the controls of the module's designer that the name of its base class reaches besides the members of the class, as the resolver binds them
    // (RD-VBAL §5.6.12): none through any other class.
    private static IEnumerable<CompletionCandidate> ControlsThrough(
        WorkspaceComposition composition, Uri moduleUri, Uri origin, SDK.Model.Symbols.Abstract.Symbol? baseClass)
        => baseClass is not VBClassModuleSymbol ? []
            : composition.ScopeTree.Global.DeclaredAs(SymbolUri.ModuleNameOf(moduleUri)).OfType<VBClassModuleSymbol>()
                .SelectMany(module => CompletionCandidates.MembersOf(VBClassType.Of(module)))
                .Where(member => composition.Resolver.ResolveMember(baseClass, member.Label, origin).Symbol
                    ?.GetProperty(SDK.Model.Symbols.Abstract.SymbolProperties.DesignerControl) is true);

    // a block that the line is inside of: between its first line and its last.
    private static bool Spans(SyntaxNode node, int line) => node.SourceLocation.Range.Start.Line < line && line < node.SourceLocation.Range.End.Line;

    // the declared type of an expression, as the static semantics give it; nothing for an expression they find an error in.
    private static VBType? TypeOf(MemberSite site, ExpressionNode expression, VBType? with)
    {
        var context = new StaticEvaluationContext(site.Composition.Resolver, site.Scope, EnclosingWithTargetType: with, Environment: site.Environment);
        var result = ExpressionStaticSemanticsEvaluator.EvaluateReceiver(context, expression);
        return result.IsSuccess ? result.Result : null;
    }
}
