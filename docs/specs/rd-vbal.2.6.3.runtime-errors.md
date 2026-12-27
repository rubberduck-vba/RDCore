# 2.6.3 Runtime Errors

A **runtime error** is raised by the runtime semantics layer and left unhandled by workspace code. Examples are a subscript out of range, a type-mismatch coercion, and division by zero.

|||
|---|---|
|Code family|`VBR`; the numeric portion matches the corresponding MS-VBA run-time error code|
|Title|_Run-time error_|
|Raised by|the runtime semantics layer|
|Source metadata|[VBRuntimeErrorInfo](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Errors.VBRuntimeErrorInfo.html); its `ErrorId` is the MS-VBA run-time error number (`VBRuntimeErrorId` in the language core names each one)|
|Severity|`Error`|

Regardless of the error message content, RD-VBA must still raise the MS-VBA equivalent error code in the relevant contexts (e.g. `VBR00461` `MethodOrDataMemberNotFound`, whose message uses the term "data member"; see [**RD-VBAL §2.4.2** Non-intrinsic Types](rd-vbal.2.4.2.non-intrinsic-types.md)).

`InternalError` is never reported for a language-level condition that a well-formed program meets; such a condition raises a run-time error.

On a run-time error, the interactive shell renders an icon, the title with the program's own line number, the diagnostic code and description, `Err.Source`, and the stack trace; see [**RD-VBAL §2.0.2** Client/Server Capabilities](rd-vbal.2.0.2.client-server-capabilities.md).

## Run-time Errors Reported Before the Code Runs

A run-time error that an instruction raises *whenever it runs* is a fact about the code, and is reported as a diagnostic of the runtime phase without the program
being run: `Dim n As Byte` then `n = 5678` is `VBR00006` (*Overflow*) on the assignment, in an editor and in the shell's `ANALYZE`. The environment host finds it by
evaluating every instruction of every procedure once, through the runtime semantics, and states it only when nothing the instruction did was assumed (a variable,
a call it does not make, the state of the library or of the outside world, the state another instruction left behind); see
[**RD-VBAL §2.6.4** Rubberduck Core Diagnostics](rd-vbal.2.6.4.rubberduck-core-diagnostics.md). An error the code raises for itself is not reported: `Error 5` is
what the statement is there to do.

## Run-time Errors Referenced by Statement Semantics

|Error|`VBRuntimeErrorId`|Raised when|See|
|---|---|---|---|
|13|`TypeMismatch`|`For Each` over anything other than an array or an object (a scalar)|[**RD-VBAL §5.4.2.4** For Each Statement](rd-vbal.5.4.2.4.for-each-statement.md)|
|92, "For loop not initialized"|`ForLoopNotInitialized`|a `ForNext` or `ForEachNext` with no stored loop state (a `GoTo` landing directly on the closer), or a `For Each` over an array that was never dimensioned|[**RD-VBAL §5.4.2.3** For Statement](rd-vbal.5.4.2.3.for-statement.md), [**RD-VBAL §5.4.2.4** For Each Statement](rd-vbal.5.4.2.4.for-each-statement.md)|
|424|`ObjectRequired`|`For Each` over `Nothing`|[**RD-VBAL §5.4.2.4** For Each Statement](rd-vbal.5.4.2.4.for-each-statement.md)|
|438|`ObjectDoesntSupportThisPropertyOrMethod`|`For Each` over a live object with no `VB_UserMemId = -4` member|[**RD-VBAL §5.4.2.4** For Each Statement](rd-vbal.5.4.2.4.for-each-statement.md)|
|451|`PropertyLetNotDefinedPropertyGetDidNotReturnObject`|`For Each` over an object whose `VB_UserMemId = -4` member returns `Nothing`|[**RD-VBAL §5.4.2.4** For Each Statement](rd-vbal.5.4.2.4.for-each-statement.md)|

The verbose message for `ForLoopNotInitialized` is the resx entry `VBForLoopNotInitialized_Verbose` when a `Next` closer runs without its opener, and `VBForEach_ArrayNotInitialized_Verbose` when a `For Each` enumerates a never-dimensioned array; both are provided in both languages.

## Run-time Errors Raised by the Execution Policy

The environment's execution policy (`Environment.ExecutionPolicy` in `platform-settings.json`, see [**RD-VBAL §2.3.3** Configuration](rd-vbal.2.3.3.configuration.md)) gives each category of what a program reaches outside itself a mode. A call, or an `Open` or `Name` statement, of a category whose mode is `Block` raises error 70 ([`VBR00070`](../diagnostics/vbr00070.md), `PermissionDenied`), which a handler can trap. One whose mode is `Halt` stops the program with [`VBR50003`](../diagnostics/vbr50003.md), which no handler catches; where the bound code states the category before the run (a `Declare` called, a standard-library member, `Clipboard`, `Open`, `Name`), the module does not load ([`VBC08001`](../diagnostics/vbc08001.md)), and the program does not start. A late-bound call, `CreateObject`, `GetObject` and `New` of a library's class stay with the run: the category of what they create depends on the providers the run has. The message names the call and the category, or the key of the [rule](#rules-for-libraries-entry-points-and-classes) that refused it. Every category is `Allow` by default. The same rule holds in the interpreter and in compiled code.

|Category|What it covers|
|---|---|
|`LibraryImports`|A call of a `Declare` procedure.|
|`Automation`|A call on an object of an automation server; the platform's own libraries and forms are not in it.|
|`ProcessLaunch`|`Shell`.|
|`Keystrokes`|`SendKeys`, `AppActivate`.|
|`FileSystemRead`|`Dir`, `FileLen`, `FileDateTime`, `GetAttr`, `Open ... For Input`, `Open ... For Binary` or `For Random` with `Access Read` of a file that is there, `LoadPicture`; a `FileSystemObject` call that reads the file system: `DriveExists`, `FileExists`, `FolderExists`, `GetDrive`, `GetFile`, `GetFolder`, `GetSpecialFolder`, `GetFileVersion`, a file's or folder's `Attributes`, dates, `Size` and `Type`, a drive's properties, a folder's files or subfolders and the drives counted, indexed or enumerated (`For Each`), `OpenTextFile` for reading without `Create`, a file's `OpenAsTextStream` for reading.|
|`FileSystemWrite`|`Kill`, `FileCopy`, `MkDir`, `RmDir`, `SetAttr`, any other `Open` (it creates a file that is not there), `Name`, `SavePicture`; a `FileSystemObject` call that changes the file system: `CreateFolder`, `CreateTextFile`, `DeleteFile`, `DeleteFolder`, `CopyFile`, `CopyFolder`, `MoveFile`, `MoveFolder`, a file's or folder's `Delete`, `Copy` and `Move`, its `Name` or `Attributes` set, a drive's `VolumeName` set, a folder's `CreateTextFile`, the `Add` of a folder's subfolders, `OpenTextFile` for writing or appending, or with `Create` set, a file's `OpenAsTextStream` for writing or appending.|
|`Registry`|`SaveSetting`, `GetSetting`, `GetAllSettings`, `DeleteSetting` where the settings are kept in the Windows Registry (`LegacyRegistrySettings`, on Windows). Elsewhere they read and write the workspace's own settings file, which no category covers.|
|`Environment`|`Environ`, `Environ$`.|
|`Network`|A call of a library's member that reaches a server over the network: a web service, a database server. A server on the same machine, reached through a local socket, counts. The library says which of its members do.|
|`Clipboard`|A call of a member of `Clipboard`, RDForms' or Visual Basic 6.0's, which reads, writes or empties the system's clipboard. On a UserForm: `Copy`, `Cut`, `Paste` and `CanPaste` of the form, a Frame, a Page or a control, `Copy` and `Cut` of its `Controls`, and `GetFromClipboard` and `PutInClipboard` of the `DataObject` an event gives. A `DataObject` the program creates is in `Automation`.|

What reaches nothing outside the session is never refused: the rest of the standard library, `Err`, `ChDir` and `CurDir`, and a `FileSystemObject`'s path functions (`BuildPath`, `GetFileName`, `GetParentFolderName`).

### Rules for Libraries, Entry Points and Classes

Each of `LibraryImports` and `Automation` can hold rules for what its calls reach, under `Rules`, each keyed by what it names. Keys are compared without regard to case.

|Category|Key|Matches|
|---|---|---|
|`LibraryImports`|A library, by its file: `kernel32` or `kernel32.dll`.|Every `Declare` of the library, whatever folder its `Lib` names.|
|`LibraryImports`|A library and an entry point: `kernel32!VirtualAlloc`.|A `Declare` of the entry point: its `Alias` where it has one, its name otherwise.|
|`Automation`|A library, or a library and a class: `IWshRuntimeLibrary`, `IWshRuntimeLibrary.WshShell`.|`New` of the library's classes, and calls of their members.|
|`Automation`|A ProgID, or its first parts: `WScript.Shell`, `Excel`.|`CreateObject` and `GetObject` of the ProgID, `New` of the class that has it, and calls of its members. `Excel.Application` also matches `Excel.Application.16`.|

A rule sets `Mode`, `Audit` or both; a field it leaves out is that of the rule it is under: its library's, or its category's. A call is decided by the strictest of its category's rule and of every rule that matches it. A module that calls a `Declare` whose library or entry point a rule halts does not load ([`VBC08001`](../diagnostics/vbc08001.md)); a rule that blocks it raises error 70 when the call runs, and an `Automation` rule is applied when the call runs.

```json
{ "Configuration": { "Environment": { "ExecutionPolicy": {
  "LibraryImports": { "Mode": "Allow", "Rules": { "kernel32!VirtualAlloc": { "Mode": "Halt" }, "user32": { "Mode": "Block" } } },
  "Automation": { "Mode": "Allow", "Rules": { "WScript.Shell": { "Mode": "Block" }, "IWshRuntimeLibrary": { "Mode": "Block" } } }
} } } }
```

A rule is at least as strict as the rule it is under. Each of these refuses the whole file, and no code runs ([**RD-VBAL §2.3.3** Configuration](rd-vbal.2.3.3.configuration.md#a-platform-settings-file-that-cant-be-used)), unless nothing is written in it (`null`, `{}` or `[]`):

- a field a rule does not have, such as `"kernel32": { "Mod": "Block" }`;
- a `Mode` or an `Audit` that is not one of its values;
- a rule that holds rules of its own;
- a category, a rule or a list of the wrong shape, such as `"TrustedLibraries": "mylib"`;
- a stricter `Mode` under a key that names no library, or under a category other than `LibraryImports` and `Automation`;
- a stricter `Mode` with an `Audit` that records less than the rule it is under;
- a key of `UntrustedFunctions` that names no library.

Anything else that is wrong with a rule leaves the policy no less strict than the file. It is reported when the platform starts, as a warning in its log; a built program writes it to its error output.

|Rule|What applies|
|---|---|
|Less strict than the rule it is under|The rule it is under.|
|Under a key that names no library, or a category other than `LibraryImports` and `Automation`, and no stricter than the category|Nothing: the rule is left out.|
|With neither `Mode` nor `Audit`, such as `"kernel32": {}`|Nothing: the rule is left out.|
|Two keys that name one library (`kernel32`, `kernel32.dll`)|One rule, the stricter of the two.|

A key cannot hold a drive-letter path, because the settings read each `:` as a level: name a library by its file. The file is refused otherwise.

`CreateObject` and `GetObject` are matched by their ProgID only, wherever the program runs. To cover an object a program can create both ways, write the ProgID's key and the library's key, as the example does. The two are separate rules and the stricter decides: under `IWshRuntimeLibrary` set to `Block`, a rule `WScript.Shell` that only sets `Audit` does not let `New IWshRuntimeLibrary.WshShell` through. The platform cannot see this when it reads the settings, since it knows no library then.

A call of a member bound late is decided by the category alone, and no rule matches it, unless the session holds the object as an instance of a class a referenced library declares. Whether a member is bound late depends on the declared type of the expression it is reached through, not on what made the object: a member of an object `CreateObject` or `GetObject` gave, or of what such a member returns, is bound late when that expression is declared `Object` or `Variant`, when the call is made with `CallByName`, or when the object's class does not declare the member. A member bound late is called by its name with its arguments as they are written, and the server decides whether it takes them.

The session holds an object as a class when `New` made it, or when it first reached the session as a value declared as that class: the result of a member, an argument of an event, or a variable a server wrote it into. An object the session already held keeps the class it was first held as. The rules for that library and class then match the calls made by name: under `Excel.Range` set to `Block`, with `ws` declared `As Excel.Worksheet`, `o.Value` raises error 70 with `o` declared `As Object` and set to `ws.Range("A1")`, as `r.Value` does with `r` declared `As Excel.Range`, and so do `o.Value = 1` and `CallByName(o, "Value", VbGet)`. An object `CreateObject` or `GetObject` gave, and one that first reached the session as a value declared `Object` or `Variant` (what `Worksheets(1)` returns), are held with no class and have none to match.

A member a library's class declares, reached through an expression declared as that class, is matched by the rules for its library and class, whether it is read, called, assigned or reached as the default member: under `Excel` set to `Block`, with `wb` declared `As Excel.Workbook` and set to `GetObject("C:\Data\Book.xlsx")`, `wb.Save` raises error 70. To keep a program from a server's objects altogether, set the mode of `Automation` itself to `Block` or `Halt`.

A library the platform implements itself is in no `Automation` rule: its calls are decided by their own categories, so a rule for it is never reached.

## Published Run-time Errors

|Code|Error|
|---|---|
|[`VBR-0001`](../diagnostics/vbr-0001.md)|Application-defined or object-defined error|
|[`VBR00003`](../diagnostics/vbr00003.md)|Return without GoSub|
|[`VBR00005`](../diagnostics/vbr00005.md)|Invalid procedure call or argument|
|[`VBR00006`](../diagnostics/vbr00006.md)|Overflow|
|[`VBR00007`](../diagnostics/vbr00007.md)|Out of memory|
|[`VBR00009`](../diagnostics/vbr00009.md)|Subscript out of range|
|[`VBR00010`](../diagnostics/vbr00010.md)|This array is fixed or temporarily locked|
|[`VBR00011`](../diagnostics/vbr00011.md)|Division by zero|
|[`VBR00013`](../diagnostics/vbr00013.md)|Type mismatch|
|[`VBR00014`](../diagnostics/vbr00014.md)|Out of string space|
|[`VBR00016`](../diagnostics/vbr00016.md)|Expression too complex|
|[`VBR00017`](../diagnostics/vbr00017.md)|Can't perform requested operation|
|[`VBR00018`](../diagnostics/vbr00018.md)|User interrupt occurred|
|[`VBR00020`](../diagnostics/vbr00020.md)|Resume without error|
|[`VBR00028`](../diagnostics/vbr00028.md)|Out of stack space|
|[`VBR00035`](../diagnostics/vbr00035.md)|Sub or Function not defined|
|[`VBR00047`](../diagnostics/vbr00047.md)|Too many DLL application clients|
|[`VBR00048`](../diagnostics/vbr00048.md)|Error in loading DLL|
|[`VBR00049`](../diagnostics/vbr00049.md)|Bad DLL calling convention|
|[`VBR00051`](../diagnostics/vbr00051.md)|Internal error|
|[`VBR00052`](../diagnostics/vbr00052.md)|Bad file name or number|
|[`VBR00053`](../diagnostics/vbr00053.md)|File not found|
|[`VBR00054`](../diagnostics/vbr00054.md)|Bad file mode|
|[`VBR00055`](../diagnostics/vbr00055.md)|File already open|
|[`VBR00057`](../diagnostics/vbr00057.md)|Device I/O error|
|[`VBR00058`](../diagnostics/vbr00058.md)|File already exists|
|[`VBR00059`](../diagnostics/vbr00059.md)|Bad record length|
|[`VBR00061`](../diagnostics/vbr00061.md)|Disk full|
|[`VBR00062`](../diagnostics/vbr00062.md)|Input past end of file|
|[`VBR00063`](../diagnostics/vbr00063.md)|Bad record number|
|[`VBR00067`](../diagnostics/vbr00067.md)|Too many files|
|[`VBR00068`](../diagnostics/vbr00068.md)|Device unavailable|
|[`VBR00070`](../diagnostics/vbr00070.md)|Permission denied|
|[`VBR00071`](../diagnostics/vbr00071.md)|Disk not ready|
|[`VBR00074`](../diagnostics/vbr00074.md)|Can't rename with different drive|
|[`VBR00075`](../diagnostics/vbr00075.md)|Path/File access error|
|[`VBR00076`](../diagnostics/vbr00076.md)|Path not found|
|[`VBR00091`](../diagnostics/vbr00091.md)|Object variable or With block variable not set|
|[`VBR00092`](../diagnostics/vbr00092.md)|For loop not initialized|
|[`VBR00093`](../diagnostics/vbr00093.md)|Invalid pattern string|
|[`VBR00094`](../diagnostics/vbr00094.md)|Invalid use of Null|
|[`VBR00096`](../diagnostics/vbr00096.md)|Unable to sink events of object because the object is already firing events to the maximum number of event receivers that it supports|
|[`VBR00097`](../diagnostics/vbr00097.md)|Can not call friend function on object which is not an instance of defining class|
|[`VBR00098`](../diagnostics/vbr00098.md)|A property or method call cannot include a reference to a private object, either as an argument or as a return value|
|[`VBR00321`](../diagnostics/vbr00321.md)|Invalid file format|
|[`VBR00322`](../diagnostics/vbr00322.md)|Can't create necessary temporary file|
|[`VBR00325`](../diagnostics/vbr00325.md)|Invalid format in resource file|
|[`VBR00361`](../diagnostics/vbr00361.md)|Can't load or unload this object|
|[`VBR00364`](../diagnostics/vbr00364.md)|Object was unloaded|
|[`VBR00380`](../diagnostics/vbr00380.md)|Invalid property value|
|[`VBR00381`](../diagnostics/vbr00381.md)|Invalid property array index|
|[`VBR00382`](../diagnostics/vbr00382.md)|Set not supported at runtime|
|[`VBR00383`](../diagnostics/vbr00383.md)|Set not supported (read-only property)|
|[`VBR00385`](../diagnostics/vbr00385.md)|Need property array index|
|[`VBR00387`](../diagnostics/vbr00387.md)|Set not permitted|
|[`VBR00393`](../diagnostics/vbr00393.md)|Get not supported at runtime|
|[`VBR00394`](../diagnostics/vbr00394.md)|Get not supported (write-only property)|
|[`VBR00401`](../diagnostics/vbr00401.md)|Can't show non-modal form when modal form is displayed|
|[`VBR00402`](../diagnostics/vbr00402.md)|Must close or hide topmost modal form first|
|[`VBR00405`](../diagnostics/vbr00405.md)|Unable to show modal form within this context|
|[`VBR00422`](../diagnostics/vbr00422.md)|Property not found|
|[`VBR00423`](../diagnostics/vbr00423.md)|Property or method not found|
|[`VBR00424`](../diagnostics/vbr00424.md)|Object required|
|[`VBR00429`](../diagnostics/vbr00429.md)|ActiveX component can't create object|
|[`VBR00430`](../diagnostics/vbr00430.md)|Class does not support Automation or does not support expected interface|
|[`VBR00432`](../diagnostics/vbr00432.md)|File name or class name not found during Automation operation|
|[`VBR00438`](../diagnostics/vbr00438.md)|Object doesn't support this property or method|
|[`VBR00440`](../diagnostics/vbr00440.md)|Automation error|
|[`VBR00442`](../diagnostics/vbr00442.md)|Connection to type library or object library for remote process has been lost. Press OK for dialog to remove reference.|
|[`VBR00443`](../diagnostics/vbr00443.md)|Automation object does not have a default value|
|[`VBR00445`](../diagnostics/vbr00445.md)|Object doesn't support this action|
|[`VBR00446`](../diagnostics/vbr00446.md)|Object doesn't support named arguments|
|[`VBR00447`](../diagnostics/vbr00447.md)|Object doesn't support current locale setting|
|[`VBR00448`](../diagnostics/vbr00448.md)|Named argument not found|
|[`VBR00449`](../diagnostics/vbr00449.md)|Argument not optional|
|[`VBR00450`](../diagnostics/vbr00450.md)|Wrong number of arguments or invalid property assignment|
|[`VBR00451`](../diagnostics/vbr00451.md)|Property let procedure not defined and property get procedure did not return an object|
|[`VBR00452`](../diagnostics/vbr00452.md)|Invalid ordinal|
|[`VBR00453`](../diagnostics/vbr00453.md)|Specified DLL function not found|
|[`VBR00454`](../diagnostics/vbr00454.md)|Code resource not found|
|[`VBR00455`](../diagnostics/vbr00455.md)|Code resource lock error|
|[`VBR00457`](../diagnostics/vbr00457.md)|This key is already associated with an element of this collection|
|[`VBR00458`](../diagnostics/vbr00458.md)|Variable uses an Automation type not supported in Visual Basic|
|[`VBR00459`](../diagnostics/vbr00459.md)|Object or class does not support the set of events|
|[`VBR00460`](../diagnostics/vbr00460.md)|Invalid clipboard format|
|[`VBR00461`](../diagnostics/vbr00461.md)|Method or data member not found|
|[`VBR00462`](../diagnostics/vbr00462.md)|The remote server machine does not exist or is unavailable|
|[`VBR00463`](../diagnostics/vbr00463.md)|Class not registered on local machine|
|[`VBR00481`](../diagnostics/vbr00481.md)|Invalid picture|
|[`VBR00482`](../diagnostics/vbr00482.md)|Printer error|
|[`VBR00521`](../diagnostics/vbr00521.md)|Can't open Clipboard|
|[`VBR00735`](../diagnostics/vbr00735.md)|Can't save file to TEMP|
|[`VBR00744`](../diagnostics/vbr00744.md)|Search text not found|
|[`VBR00746`](../diagnostics/vbr00746.md)|Replacements too long|

## RD-VBA's Own Run-time Errors

RD-VBA raises a few run-time errors that MS-VBA has no number for. They are numbered in a block of their own, `VBR50000` to `VBR50999`, which no MS-VBA
run-time error uses.

The family of an error follows whoever raised it: `VBR` for the runtime, `VBA` for a program (see [Application Errors](#application-errors)). So a program's
own `Err.Raise 50001` is the application error `VBA50001`, and it is never the runtime's `VBR50001`. An error of this block that is untrappable is never
read by a program's code, whose handler it doesn't reach.

|Code|Description|
|---|---|
|[`VBR50001`](../diagnostics/vbr50001.md)|Nobody to answer: a program run unattended opens a dialog or leaves a form loaded, or the client that shows its dialogs declines one. Untrappable.|
|[`VBR50002`](../diagnostics/vbr50002.md)|Unusable dialog answer: the client that shows a program's dialogs answers one with what it can't be answered with (a button the `MsgBox` doesn't have), or can't be reached. Untrappable.|
|[`VBR50003`](../diagnostics/vbr50003.md)|Blocked by the execution policy: a call or a statement of a category the execution policy halts. The program stops at it. Untrappable.|
|[`VBR50004`](../diagnostics/vbr50004.md)|Argument that a library in another process can't use: a `Declare`d function in the [external host](rd-vbal.2.3.4.external-host.md) is passed, by value and as wide as a pointer, a number `VarPtr` or `StrPtr` returned in the session. Raised for a library in any process when an `As Any` parameter is given, by value, a value that isn't passed that way, or when a `Declare` has an argument or a result no library function can be given or return ([**RD-VBAL §5.2.3.5**](rd-vbal.5.2.3.module-declarations.md#5235-external-procedure-declaration)). The function isn't called.|

## Application Errors

An **application error** is a custom run-time error explicitly raised from workspace source code with `Error` or `Err.Raise`; see [**RD-VBAL §5.4.4.3** Error Statement](rd-vbal.5.4.4.3.error-statement.md) and [**RD-VBAL §6.1.3.2** Err Class](rd-vbal.6.1.3.2.err-class.md). MS-VBAL does not distinguish an application error from a semantic run-time error.

|||
|---|---|
|Code family|`VBA`, a pseudo-code; the numeric portion matches the application-supplied error code|
|Title|_Application error_|
|Raised by|workspace source code (`Error` or `Err.Raise`)|
|Source metadata|[VBApplicationErrorInfo](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Errors.VBApplicationErrorInfo.html)|
|Severity|`Error`|

RDCore removes the need for the `vbObjectError` constant by internally representing run-time errors and application errors as different error metadata types; see [**RD-VBAL §1.1.4** Core Diagnostics](rd-vbal.1.1.4.core-diagnostics.md).
