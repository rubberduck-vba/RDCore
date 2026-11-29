using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Runtime.Execution.External.Extensions;

// the provider of one extension library in one session, which its factory makes as the session's pipeline is composed. The extension's code is not the
// platform's: what it throws is an internal error of the call it was asked, and the session goes on. A provider its factory could not make answers no call,
// and a provider that throws when it is asked whether it answers one does not answer it.
internal sealed class ExtensionLibraryCallProvider : IExternalCallProvider
{
    private readonly IRuntimeSession _session;
    private readonly string _library;
    private readonly IExternalCallProvider? _provider;

    public ExtensionLibraryCallProvider(IRuntimeSession session, LoadedExtensionLibrary library, IExtensionRuntime runtime)
    {
        _session = session;
        _library = library.Library.Name;
        try
        {
            _provider = library.Factory.Create(session, runtime);
        }
        catch (Exception exception) when (IsTheExtensions(exception))
        {
            _provider = null;
        }
    }

    public bool CanDispatch(ExternalCallRequest request)
    {
        try
        {
            return _provider?.CanDispatch(request) == true;
        }
        catch (Exception exception) when (IsTheExtensions(exception))
        {
            return false;
        }
    }

    // a provider says the category of its calls as any provider does; one that throws asking says nothing, and its call is the workspace's.
    public ExecutionCategory CategoryOf(ExternalCallRequest request)
    {
        try
        {
            return _provider?.CategoryOf(request) ?? ExecutionCategory.Workspace;
        }
        catch (Exception exception) when (IsTheExtensions(exception))
        {
            return ExecutionCategory.Workspace;
        }
    }

    public bool CategoryDependsOnArguments(VBTypeMemberSymbol member)
    {
        try
        {
            return _provider?.CategoryDependsOnArguments(member) == true;
        }
        catch (Exception exception) when (IsTheExtensions(exception))
        {
            return false;
        }
    }

    public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        // where the call is written, which a request made through the one binding of a library's procedure does not carry: the activation that makes the
        // call is located at it while the library runs.
        if (request.CallSite == default && (_session.CallStack.Current as CallStackFrame)?.CurrentLocation is { } at)
        {
            request = request with { CallSite = at };
        }

        try
        {
            return _provider!.Dispatch(request, resolver);
        }
        catch (Exception exception) when (IsTheExtensions(exception))
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.InternalError, request.CallSite,
                $"{request.Describe()} failed in the library '{_library}': {exception.Message}"));
        }
    }

    // what a process cannot go on after is not the extension's to answer for.
    private static bool IsTheExtensions(Exception exception) => exception is not (OutOfMemoryException or InsufficientExecutionStackException);
}
