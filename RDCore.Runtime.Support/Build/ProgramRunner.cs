using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using System.Globalization;

namespace RDCore.Runtime.Support.Build;

// what rdc run runs a loaded workspace with, and a built program its replayed image, so that the two run, print and exit alike.
internal static class ProgramRunner
{
    public const int Completed = 0;

    public const int Failed = 1;

    // no entry point, or code that does not load.
    public const int Refused = 2;

    // the builder's codes (RDCoreDiagnosticId, in RDCore.Diagnostics, which a program does not ship): each refusal ends with its code, which names the page
    // that documents it.
    public static readonly RDCoreDiagnosticCode NoEntryPoint = new(RDCoreDiagnosticCode.CorePrefix, 30001);

    public static readonly RDCoreDiagnosticCode AmbiguousEntryPoint = new(RDCoreDiagnosticCode.CorePrefix, 30002);

    // the entry point of the project's modules, as the session defined them (ProgramEntryPoint.Of); null, with what rdc says of it, when it has none. A run
    // of one module's file (startModule) starts where that module would start as a project of its own: its script, else its Sub Main. The file names the
    // module, so no other module's procedure answers to it, and a library is still not run.
    public static (string Module, VBTypeMemberSymbol Procedure)? EntryPointOf(IRuntimeSession session, IEnumerable<string> modules, ProjectBuild? build,
        out string? refusal, string? startModule = null)
    {
        if (startModule is not null)
        {
            (modules, build) = ([startModule], (build ?? new ProjectBuild()) with { EntryPoint = null });
        }

        var resolved = Resolve(session, modules, build);
        refusal = resolved.Refusal switch
        {
            null => null,
            ProgramEntryPointRefusal.Ambiguous => Refusal(AmbiguousEntryPoint, string.Format(CultureInfo.CurrentCulture, AmbiguityOf(resolved.Candidates),
                string.Join(", ", resolved.Candidates.Select(candidate => candidate.Name)))),
            ProgramEntryPointRefusal.Library => Refusal(NoEntryPoint, Resources.Build_LibraryNotRun),
            _ when build?.EntryPoint is { Length: > 0 } named => Refusal(NoEntryPoint,
                string.Format(CultureInfo.CurrentCulture, Resources.Build_NamedEntryPointNotFound, named)),
            _ => Refusal(NoEntryPoint, Resources.Build_NoEntryPoint),
        };
        return resolved.IsFound ? (resolved.Module.Name, resolved.Procedure) : null;
    }

    // the entry point of the modules of those names, as the session defined them, under that build section: what a run starts at, and a debug launch too.
    public static ProgramEntryPointResolution Resolve(IRuntimeSession session, IEnumerable<string> modules, ProjectBuild? build)
        => ProgramEntryPoint.Of(build, modules
            .Select(name => session.Symbols.TryGetModule(name, out var module) ? module : null)
            .OfType<VBModuleSymbol>()
            .Select(module => (module, session.Symbols.MembersOf(module.Uri).OfType<VBTypeMemberSymbol>())));

    // each candidate is named as the build section names it, a script as Module.(Script): several scripts are run by their file, and a script and a
    // procedure that the build section's entry point both names are told apart by their module.
    private static string AmbiguityOf(IReadOnlyList<ProgramEntryPointCandidate> candidates)
        => candidates.All(candidate => candidate.IsScript) ? Resources.Build_AmbiguousScripts
            : candidates.Any(candidate => candidate.IsScript) ? Resources.Build_AmbiguousScriptOrProcedure
            : Resources.Build_AmbiguousEntryPoint;

    private static string Refusal(RDCoreDiagnosticCode code, string message) => string.Format(CultureInfo.CurrentCulture, Resources.Build_Refusal, message, code);

    // Command$: an argument that is empty or holds whitespace is quoted, so that each is still one argument.
    public static string CommandLineOf(IReadOnlyList<string> arguments)
        => string.Join(' ', arguments.Select(argument => argument.Length == 0 || argument.AsSpan().IndexOfAny(' ', '\t') >= 0 ? $"\"{argument}\"" : argument));

    public static async Task<int> RunAsync(EnvironmentSessionProvider provider, VBTypeMemberSymbol entryPoint, IReadOnlyList<string> arguments,
        IErrorDetailsRecorder errorDetails, TextWriter output, TextWriter error, bool unattended, CancellationToken token, TimeProvider? clock = null)
    {
        // an exception of the forms' windows, in this process, ends the run: its token is cancelled, and the run says why. One that comes once the run is
        // ending, or over, is not why it ends.
        var gate = new Lock();
        Exception? failure = null;
        var over = false;
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var listening = provider.Outside.InProcessFormsFailure?.Invoke(failed =>
        {
            lock (gate)
            {
                if (!over && !ending.IsCancellationRequested)
                {
                    failure = failed;
                    // this is the windows' thread, which runs none of what the cancellation wakes.
                    _ = ending.CancelAsync();
                }
            }
        });

        bool WindowsFailed()
        {
            lock (gate)
            {
                return failure is not null;
            }
        }

        int? exit = null;
        try
        {
            var outside = provider.Outside with { CommandLine = CommandLineOf(arguments) };
            var pipeline = RuntimeExecutionPipeline.Create(provider.Session, provider.Image, errorDetails, ending.Token, outside: outside);
            var running = RunToExitAsync(provider, pipeline, entryPoint, arguments, errorDetails, output, error, unattended, WindowsFailed, ending.Token);
            if (await IsOverAsync(running, clock ?? TimeProvider.System, ending.Token, pipeline.Ended))
            {
                exit = await running;
            }
        }
        finally
        {
            lock (gate)
            {
                over = true;
            }
        }

        if (failure is null && exit is { } code)
        {
            return code;
        }

        await error.WriteLineAsync(failure is null
            ? string.Format(CultureInfo.CurrentCulture, Resources.Run_CallNotStopped, ProgramExecution.StopWait.TotalSeconds)
            : string.Format(CultureInfo.CurrentCulture, Resources.Run_WindowsFailed, failure.GetType().Name, failure.Message));
        return Failed;
    }

    // waits for the run to be over: as long as it takes, and once it is stopped, or ended itself with a handler in progress, no longer than a debugger waits
    // for one. A call that nothing ends, the program's or a handler's, would keep the process for ever.
    private static async Task<bool> IsOverAsync(Task running, TimeProvider clock, CancellationToken stop, CancellationToken ended)
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopping = stop.UnsafeRegister(static each => ((TaskCompletionSource)each!).TrySetResult(), stopped);
        using var ending = ended.UnsafeRegister(static each => ((TaskCompletionSource)each!).TrySetResult(), stopped);
        return await Task.WhenAny(running, stopped.Task) == running
            || await Task.WhenAny(running, Task.Delay(ProgramExecution.StopWait, clock, CancellationToken.None)) == running;
    }

    // the run, and what it says of how it ended: nothing of that once the windows ended it (windowsFailed), which the caller says instead.
    private static async Task<int> RunToExitAsync(EnvironmentSessionProvider provider, RuntimeExecutionPipeline pipeline, VBTypeMemberSymbol entryPoint,
        IReadOnlyList<string> arguments, IErrorDetailsRecorder errorDetails, TextWriter output, TextWriter error, bool unattended, Func<bool> windowsFailed,
        CancellationToken token)
    {
        var result = await provider.Execution.RunAsync(pipeline, entryPoint, arguments, output.WriteLine, token, unattended);

        // what it printed last and left open, with no line break after it.
        foreach (var line in result.Output)
        {
            await output.WriteLineAsync(line);
        }

        if (windowsFailed())
        {
            return Failed;
        }

        // an End ends the program, and so does a Stop in a release build (RD-VBAL §5.4.2.11): it ended, and no error ended it. A program that said the code
        // its process ends with as it ended (WScript.Quit) ends with that one.
        if (result.Outcome is ExecutionOutcome.Completed or ExecutionOutcome.Halted)
        {
            // a program that ends normally lets go of what its module variables hold, and what the Terminate of an object says is the program's output; an
            // End lets go of nothing (SessionWipe.End), and the error one leaves unhandled ends the process as an error does.
            if (result.Outcome is ExecutionOutcome.Completed)
            {
                var released = await provider.ReleaseAsync(errorDetails, token);
                foreach (var line in released.Output)
                {
                    await output.WriteLineAsync(line);
                }

                if (released.Outcome is ExecutionOutcome.RuntimeError)
                {
                    await error.WriteLineAsync(string.Format(CultureInfo.CurrentCulture, Resources.Run_RuntimeError,
                        released.ErrorTitle, released.ErrorNumber, released.ErrorMessage, released.ErrorCode));
                    return Failed;
                }
            }

            return result.Outcome is ExecutionOutcome.Halted ? result.ExitCode : Completed;
        }

        // the error's VBA number is in the message and never in the exit code, which is 1 whatever the error: a process's exit code is a byte on Linux,
        // where 1004 or vbObjectError + n would wrap.
        await error.WriteLineAsync(result.Outcome is ExecutionOutcome.RuntimeError
            ? string.Format(CultureInfo.CurrentCulture, Resources.Run_RuntimeError, result.ErrorTitle, result.ErrorNumber, result.ErrorMessage, result.ErrorCode)
            : $"{result.Outcome} {result.ErrorMessage}".Trim());

        // what the error says beyond its description, under it: which form was still loaded, for a run nobody attends.
        if (result.ErrorVerbose is { } verbose)
        {
            await error.WriteLineAsync($"  {verbose}");
        }

        foreach (var frame in result.StackTrace)
        {
            await error.WriteLineAsync(frame.Line < 0 ? $"    {frame.Procedure}" : $"    {frame.Procedure}:{frame.Line + 1}");
        }

        return Failed;
    }
}
