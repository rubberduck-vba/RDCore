# 2.3.1.1 Execution Session

An _execution session_ ([IRuntimeSession](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IRuntimeSession.html))
holds the _state_ of the execution engine: the symbols the workspace defines, their storage, the objects, and the call stack. The environment
host composes a session for a project, and runs a program in it from an _entry point_
([**RD-VBAL §2.3.1** Composition Root](rd-vbal.2.3.1.composition-root.md)).

## Stopping and stepping

|Member|Description|
|---|---|
|`CallStack`|The activations of the running program, innermost first; each holds the statement it is at.|
|`Halt`|Whether the program has been stopped, and why: an `End` statement, or a break (a `Stop` statement, or one asked for from outside) ([ISessionHalt](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.ISessionHalt.html)).|
|`Halt.Gate`|Holds a stopped program where it is until it is resumed or abandoned ([IExecutionGate](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IExecutionGate.html)). A program run without a gate cannot be resumed: a `Stop` unwinds it.|

In `Break` mode, a stopped program can be stepped into, over and out of
([**RD-VBAL §2.3.2** Mode / State](rd-vbal.2.3.2.mode-state.md), [Where a program stops](rd-vbal.3.5.4.execution.md#where-a-program-stops)).

The services an execution session is rooted at are described in
[**RD-VBAL §2.3.1.2** Session Services](rd-vbal.2.3.1.2.session-services.md).
