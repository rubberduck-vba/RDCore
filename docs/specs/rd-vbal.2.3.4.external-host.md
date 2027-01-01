# 2.3.4 External Host

The _external host_ is the process that makes a program's calls to the outside world: the functions of native libraries that `Declare` statements name,
and the objects of automation servers, the forms among them. Code the platform did not write runs in that process, so a failure of that code takes down
the external host and leaves the environment host, and the program's session, running. The program then gets a run-time error it can handle.

The external host is the `rdc` executable, run in external mode. A built program is its own external host: it starts its own executable in that mode
([building a program](../rdc.md#building-a-program)).

## What crosses

| Crosses to the external host | Stays in the environment host |
|---|---|
| A `Declare`d procedure call: its description and its arguments, and what came of it on the way back. The function runs in the external host. | The program, its session, and every value it holds. |
| Every call to an object of an automation server, and each object's release. The object lives in the external host, and the session holds a handle to it. | The libraries of the platform's extensions, each in a load context of its own. |
| A form's creation, display and calls, since a form is an object of an automation server. A `MsgBox` or `InputBox` shown while forms are hosted goes there too, beside the forms, and so does `DoEvents`. | `MsgBox` and `InputBox` otherwise, and `Beep`, `AppActivate`, `SendKeys` and `Shell`. |
| From the external host back: an event a server raises, a server's call to an object of the session through its stand-in, and the release of that stand-in. | |

A value crosses as one of the kinds of `ExternalValueKind`: each intrinsic type, an array with its bounds, an object of the external host by its handle,
and an object of the session by its identity. A value of any other kind is refused.

A record that a `Declare`d function is given the address of, and the data of an array one of whose elements it is given, cross as the values of
their fields or elements, except where they hold numbers of a fixed width side by side: an array of `Byte`, `Integer`, `Long`, `LongLong`, `Single`, `Double`,
`Currency`, `Date`, `Boolean` or an `Enum` type crosses as its bytes, as MS-VBA holds them in memory.

An address `VarPtr` or `StrPtr` returned is an address of the program's session, which means nothing in the external host. Passing one by value, as a number as wide
as a pointer, to a function there is [`VBR50004`](../diagnostics/vbr50004.md), and the function isn't called.

## The channel

The calls go over a [`CallChannel`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Platform.Channels.CallChannel.html) of their own, on a
named pipe that the external host opens before it reports that it is up: `<platform pipe>.Calls`. On Linux the pipe is a Unix domain socket. The
connection that started the process carries nothing else.

- Each frame holds the kind, the number of the call it is or answers, the method's name, and a JSON payload. The methods are named
  `rdcore/external/<area>/<call>`: `automation`, `session`, `forms` and `native`.
- A caller waits for its answer. An event or a call back to the session is answered on the thread that waits for it, so a handler's own calls to the
  server are made from the thread the server raised the event on.
- Every call pays a round trip between the two processes, which costs most of a call with scalar arguments
  ([Declare calls](../benchmarks/declare-calls.md#cases)).

## Starting and stopping

| Event | What happens |
|---|---|
| A program starts, and declares a function that is called in the external host, or its project references a library and is not a console application | The external host is started in the background while the program runs. A call made before it is up waits for it. Later runs of the session do not start it ahead of a call, except after an edit that gives the program its first such `Declare`. |
| A workspace is opened, and no program runs | No external host is started. |
| A call needs the external host and none is running | The call starts one and waits for it to come up. Each process is a numbered _incarnation_, and a handle names the incarnation that holds its object. |
| The environment host stops | It asks the external host to stop, and waits for it up to 5 seconds. |
| The process that runs the program ends while the external host starts: an `rdc` command, a built program or the environment host | The start is given up and its process is ended. Nothing waits for it to come up. |
| A run is ended while it waits for a call | The call has half a second to return. The run then stops waiting, and the external host that makes the call is stopped ([below](#when-a-run-is-ended-during-a-call)). |

The environment host starts the external host through a
[`ChildConnection`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Client.Connection.ChildConnection.html), with no restart: a process that
stopped took its objects with it, and the next call that needs one starts a new incarnation. The external host logs to `RDCore.ExternalHost.log`.

## When a run is ended during a call

A call to code the platform did not write may never return: a query in a deadlock, a server that waits on a dialog nobody sees. Nothing can interrupt it
from outside its process, so ending the run ends the external host that makes the call.

- A run is ended by the debugger's Stop. A pause and a breakpoint end no call. `Ctrl+C` in `rdc run` ends neither the run nor a call.
- The call may be one that a handler of an event makes, also while the program waits at a stop, or for its forms once its own code is over. It has the same
  half second, and nothing more of the handler runs. The run is over once its handlers are.
- A program that a handler ends while another handler is in a call ends that call the same way: with an `End` statement, or with an error the
  handler leaves unhandled. It ends as that handler ended it, with that error if there was one.
- A run whose request is cancelled while a handler of an event is in progress clears the program's variables, as an `End` statement does. The debugger's Stop
  clears them in any case.
- A call that returns within half a second leaves the external host running. The run ends as it does outside any call.
- Otherwise the run ends with no run-time error, whatever `On Error` statement is in effect, and nothing more of the program runs, a handler of an event the call
  raised included. The external host is asked to stop, and is terminated if it is still running about ten seconds later. The next call starts a new
  incarnation meanwhile.
- The external host loses every object it held, those of the other sessions of the environment host included: their next use of one is error 462, and
  their next call to the outside world goes to the new incarnation. A call another session has in progress fails at once: error 462 for a call to an
  object, 49 for a `Declare`d procedure.
- Automation calls are made one at a time. A run whose call waits behind another session's stops waiting for it, and the external host stays. Its call is still
  made in its turn, with nobody to take the result. An object it creates is held until the external host stops.
- A run that is ended doesn't wait for its objects to be released: the external host releases them after the call in progress.
- Only the external host is ended. An application that has its own process, such as an Excel the program started with `CreateObject`, is left running.
  It loses its references without being told to quit, and one with no window may stay open.

A call into an extension's library runs in the process that runs the program, without the external host. Ending the run cancels the token the call was given,
and a run that then ends with the library's error ends as interrupted, with no run-time error.

These calls are not ended, and the run ends once they return. Under a debugger, a run that is not over after 5 seconds is said to be still stopping, and ends
when the call returns. A program that a handler ended is still running under a debugger until then, and can be stopped. With `rdc run` or a built program, the
process ends 5 seconds after a handler ended the program, or an exception in the windows of its forms did, if the call has not returned. It says why on standard
error, and its exit code is 1.

- A call that acts on a form's window (the `forms` methods of the channel). The `Show` of a modal form ends all the same: the end of the run hides the form.
  A member call on a form object is a call to an object, and is ended.
- A call to a function of a [trusted library](#trusted-libraries) that runs in process.
- A call that shows a `CommonDialog`'s dialog (`ShowOpen`, `ShowSave`), when the form is in the program's own process: only the user closes the dialog. When the
  form is in the external host, the call is ended, and the dialog closes with the process.
- A call made by a watch, or by a statement typed at a stop.
- A call made by a run that a host makes of a program's procedures (a test run, a request to a composed program), when that run is cancelled.

## When it stops or cannot start

| Situation | Run-time error |
|---|---|
| The external host stops during a `Declare`d procedure call | 49, "Bad DLL calling convention", which says the external host stopped. |
| The external host cannot be started, for a `Declare`d procedure call | 53, "File not found": the library cannot be reached. |
| The external host stops during a call to an object | 462, "The remote server machine does not exist or is unavailable", as MS-VBA raises for an out-of-process server that stopped. |
| A call to an object that a stopped incarnation held | 462. The object is gone, and a new incarnation never takes it for one of its own. |
| The external host cannot be started, for `CreateObject`, `GetObject` or `New` | 429, "ActiveX component can't create object". |

The session survives each of these, and the program's next call to the outside world starts a new incarnation.

## Trusted libraries

A library the execution policy trusts (`Environment.ExecutionPolicy.LibraryImports.TrustedLibraries` in `platform-settings.json`) runs in the process
that runs the program, without the external host. Its calls skip the round trip between the two processes. Only the platform's settings file grants it.

> [!IMPORTANT]
> **A trusted library runs inside RDCore's own process.** If one of its functions crashes, or is declared wrongly, the whole run ends at once, as it does in VBA and VB6. Your code cannot trap it, and anything the program has not saved is lost. In VS Code, the debugging session ends and the environment host starts again. Trust only a library whose declarations you know are correct.

|Where the program runs|Trusted libraries|
|---|---|
|`rdc run`, a built program|In process.|
|A debug launch or attach from VS Code: an environment host started for that one program|In process.|
|The language server's own environment host: the REPL and other clients of a session|In the external host.|
|A composed program|In the external host, under the stricter of its composition's policy and its host's.|

A session decides once, at its first call to a trusted library, and keeps the decision. Its trusted libraries stay in the external host when:

|Reason|Why|
|---|---|
|The program's profile is 32-bit in a 64-bit process, or the reverse.|A program written for the other bitness declares its handles another width.|
|The project's code uses `VarPtr`, `StrPtr`, `ObjPtr`, [`ArrPtr`](rd-vbal.6.1.2.13.hidden-module.md#arrptr) or `AddressOf`, or an `LSet` copies a record that holds an object, wherever it is written; or a run of the session gave out such an address before then.|These give addresses in the session's own memory, which native code in RDCore's process cannot use.|
|The project declares, called or not, a library the settings do not trust, a function of a trusted one whose trust they withdraw (`UntrustedFunctions`), or a function the execution policy refuses.|A handle a library gives out is valid only in the process that loaded it, and the program may give it to another library. The `Declare` of `ArrPtr` loads no library, and doesn't count.|

The run says why once: in its output, or on the error stream of a built program. A function the policy refuses never runs: its call raises the policy's
error where it is reached, on every host ([**RD-VBAL §2.6.3**](rd-vbal.2.6.3.runtime-errors.md#run-time-errors-raised-by-the-execution-policy)).

In a session whose trusted libraries run in process, code added while the program runs gives no address in the session's own memory: a watch, a hover, a debug console
statement or a breakpoint condition that uses one of the functions above is not evaluated, and says so. An edit that adds one, or a `Declare` of what the
settings do not trust or the policy refuses, applies when the program runs again. A run of code that holds one, or that declares something the settings do
not trust or the policy refuses (a statement typed at the prompt of an attached session), is not started in that session.

## Implementation

|Type or member|Role|
|---|---|
|`ExternalHost`|The environment host's side: starts an incarnation when a call needs one, and stops it with the environment host.|
|`RunCalls`, `CallsInProgress`|The calls a run makes to the external host, and the ones in progress: which call a run that is ended waits for, its own or another's.|
|`ExternalHostProcess`|Starts `rdc` in external mode through a `ChildConnection`, and connects to its calls pipe.|
|`ExternalHostApp`|The external host's side: opens the calls pipe, and serves the automation servers and the native libraries on it.|
|`RemoteNativeLibraryHost`, `RemoteAutomationServer`|What the runtime's `ExternalWorld` calls: each sends its calls to the external host.|
|`NativeRecords`, `NativeCallService`|The record a `Declare`d function is given: laid out by the runtime, copied in and back out by the external host.|
|`ExternalProtocol`|The methods of the channel, and the name of the calls pipe.|
|[`CallChannel`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Platform.Channels.CallChannel.html)|The channel: framed calls and answers in both directions over one stream.|
