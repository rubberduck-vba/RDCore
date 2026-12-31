using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Services.Refactoring.ExtractMethod;
using RDCore.LanguageServer.Services.Refactoring.MoveMember;
using RDCore.LanguageServer.Server.Handlers.Document;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Workspace;
using System.IO.Abstractions;

namespace RDCore.LanguageServer.Refactoring;

/// <summary>
/// Serves <c>textDocument/codeAction</c> and <c>codeAction/resolve</c> (<strong>LSP 3.17</strong> §Code Action Request) with what the
/// <see cref="CodeActionService"/> offers, for the client as it initialized.
/// </summary>
internal sealed class CodeActionHandler(
    RenameService rename, IWorkspaceDocumentService documents, IFileSystem fileSystem, ExtractMethodService extractMethod, MoveMemberService moveMember,
    IPlatformClientCapabilitiesService clientCapabilities, OmniSharp.Extensions.JsonRpc.ISerializer serializer, IProjectFileService? projectFiles = null,
    ILibrarySource? libraries = null, EncapsulateFieldService? encapsulateField = null, ImplementInterfaceService? implementInterface = null,
    MoveCloserToUsageService? closerToUsage = null, ParameterReorderService? parameterReorder = null, InlineMemberService? inlineMember = null,
    FactoryMethodService? factoryMethod = null, DeclareAsClassService? declareAsClass = null, GenerateFromUseService? generateFromUse = null)
    : CodeActionHandlerBase
{
    /// <summary>
    /// The kind of the action that renames a symbol (<see cref="RefactoringKinds.Rename"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorRename = new(RefactoringKinds.Rename);

    /// <summary>
    /// The kind of the action that extracts the statements of a selection as a procedure (<see cref="RefactoringKinds.ExtractMethod"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorExtractMethod = new(RefactoringKinds.ExtractMethod);

    /// <summary>
    /// The kind of the action that converts a <c>GoSub</c> routine to a procedure (<see cref="RefactoringKinds.ConvertGoSub"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorConvertGoSub = new(RefactoringKinds.ConvertGoSub);

    /// <summary>
    /// The kind of the action that removes a parameter (<see cref="RefactoringKinds.RemoveParameter"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorRemoveParameter = new(RefactoringKinds.RemoveParameter);

    /// <summary>
    /// The kind of the action that reorders the parameters of a procedure (<see cref="RefactoringKinds.ReorderParameters"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorReorderParameters = new(RefactoringKinds.ReorderParameters);

    /// <summary>
    /// The kind of the action that inlines the calls of a member (<see cref="RefactoringKinds.InlineMember"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorInlineMember = new(RefactoringKinds.InlineMember);

    /// <summary>
    /// The kind of the action that moves a procedure above the one before it (<see cref="RefactoringKinds.MoveMemberUp"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorMoveMemberUp = new(RefactoringKinds.MoveMemberUp);

    /// <summary>
    /// The kind of the action that moves a procedure below the one after it (<see cref="RefactoringKinds.MoveMemberDown"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorMoveMemberDown = new(RefactoringKinds.MoveMemberDown);

    /// <summary>
    /// The kind of the action that sorts the procedures of a document: a source action (<see cref="RefactoringKinds.SortMembers"/>).
    /// </summary>
    public static readonly CodeActionKind SourceSortMembers = new(RefactoringKinds.SortMembers);

    /// <summary>
    /// The kind of the action that encapsulates a field behind properties (<see cref="RefactoringKinds.EncapsulateField"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorEncapsulateField = new(RefactoringKinds.EncapsulateField);

    /// <summary>
    /// The kind of the action that writes the procedures an <c>Implements</c> directive or a <c>WithEvents</c> variable calls for
    /// (<see cref="RefactoringKinds.ImplementInterface"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorImplementInterface = new(RefactoringKinds.ImplementInterface);

    /// <summary>
    /// The kind of the action that writes the factory method of a class module that has a default instance (<see cref="RefactoringKinds.AddFactoryMethod"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorAddFactoryMethod = new(RefactoringKinds.AddFactoryMethod);

    /// <summary>
    /// The kind of the action that moves the declaration of a variable closer to its usage (<see cref="RefactoringKinds.MoveCloserToUsage"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorMoveCloserToUsage = new(RefactoringKinds.MoveCloserToUsage);

    /// <summary>
    /// The kind of the action that declares a local as the class of its objects (<see cref="RefactoringKinds.DeclareAsClass"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorDeclareAsClass = new(RefactoringKinds.DeclareAsClass);

    /// <summary>
    /// The kind of the action that writes what a compile error says the code uses and nothing declares (<see cref="RefactoringKinds.GenerateFromUse"/>).
    /// </summary>
    public static readonly CodeActionKind RefactorGenerateFromUse = new(RefactoringKinds.GenerateFromUse);

    /// <summary>
    /// The kind of the action that imports a VB6 project: a source action of the whole workspace (<see cref="RefactoringKinds.ImportProject"/>).
    /// </summary>
    public static readonly CodeActionKind SourceImportProject = new(RefactoringKinds.ImportProject);

    /// <summary>
    /// The kind of the action that ports a form to RDForms: a source action of a <c>.frm</c> document (<see cref="RefactoringKinds.PortForm"/>).
    /// </summary>
    public static readonly CodeActionKind SourcePortForm = new(RefactoringKinds.PortForm);

    private readonly CodeActionService _actions = new(rename, documents, fileSystem, extractMethod, moveMember, clientCapabilities, serializer, projectFiles, libraries, encapsulateField, implementInterface,
        closerToUsage, parameterReorder, inlineMember, factoryMethod, declareAsClass, generateFromUse);

    // what the client said it can do, as it initialized: a rename's edits are sent in the form it applies.
    private ClientCapabilities? _client;

    public override async Task<CommandOrCodeActionContainer?> Handle(CodeActionParams request, CancellationToken cancellationToken)
        => new CommandOrCodeActionContainer((await _actions.ActionsAsync(request, _client, cancellationToken)).Select(action => new CommandOrCodeAction(action)));

    public override Task<CodeAction> Handle(CodeAction request, CancellationToken cancellationToken) => _actions.ResolveAsync(request, _client, cancellationToken);

    // the documents a client asks for actions on: the modules, the documents of the RDForms forms, whose findings have fixes, and the project file, whose fixes
    // change the project (a client selects a document by its own selector when the registration has none, and its own does not select the project file).
    internal static readonly TextDocumentSelector Selector = new(FormDocumentSelector.With(SupportedLanguageSelectors.DocumentSelector).Append(new TextDocumentFilter { Pattern = $"**/{ProjectFile.FileName}" }));

    protected override CodeActionRegistrationOptions CreateRegistrationOptions(CodeActionCapability capability, ClientCapabilities clientCapabilities)
    {
        _client = clientCapabilities;
        return new()
        {
            DocumentSelector = Selector,
            CodeActionKinds = new Container<CodeActionKind>(
                CodeActionKind.QuickFix, RefactorRename, RefactorExtractMethod, RefactorConvertGoSub, RefactorRemoveParameter, RefactorReorderParameters,
                RefactorInlineMember, RefactorMoveMemberUp, RefactorMoveMemberDown,
                SourceSortMembers, RefactorEncapsulateField, RefactorImplementInterface, RefactorAddFactoryMethod, RefactorMoveCloserToUsage, RefactorDeclareAsClass,
                RefactorGenerateFromUse, SourceImportProject, SourcePortForm),
            ResolveProvider = true,
        };
    }
}
