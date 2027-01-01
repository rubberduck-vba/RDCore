# 5.3.1.8 Event Handler Declarations

This section corresponds to [**MS-VBAL §5.3.1.8** Event Handler Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/ddbb1c98-db2b-4d32-85f3-362c66fc04e0).

## Static Semantics

A procedure of a class module handles an event when its name is `VariableName_EventName`: `VariableName` is a `WithEvents` variable of the same class module ([**RD-VBAL §5.2.3.1.2**](rd-vbal.5.2.3.module-declarations.md)) and `EventName` an event of the class that is the variable's declared type ([**RD-VBAL §5.2.4.3**](rd-vbal.5.2.4.class-module-declarations.md)).

[VBClassModuleSymbol](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.VBClassModuleSymbol.html) answers both sides of it: `WithEventsVariables` are the variables flagged with the `WithEvents` symbol property, and `FindEventHandler(variable, event)` is the procedure named for the variable and the event. It is the same naming that implements an interface member ([**RD-VBAL §5.3.1.9**](rd-vbal.5.3.1.9.implemented-name-declarations.md)) and a lifecycle handler ([**RD-VBAL §5.3.1.10**](rd-vbal.5.3.1.10.lifecycle-handler-declarations.md)), and the only name a handler has: nothing calls it by name.

A handler is invalid when it is not a subroutine, or when its parameter list is not compatible with the event's:
the same number of parameters, each of the same type and parameter mechanism. The parameters may differ in name, and in
whether the mechanism is written out, and none is `Optional`. `ClassModuleEventSemantics`
reports it as [VBC09326](../diagnostics/vbc09326.md). It decides by the name alone: a procedure that only begins with a
`WithEvents` variable's name and an underscore is no handler, and neither is one named for a variable that is not
`WithEvents`; neither is checked.

A form handles events by the same naming:

|Event|Handler|Parameters|
|---|---|---|
|Of a control|`ControlName_EventName`|The event's|
|Of a control array|`ArrayName_EventName`|`Index As Integer`, then the event's|
|Of a UserForm|`UserForm_EventName`|The event's|
|Of a Visual Basic 6.0 form|`Form_EventName`, `MDIForm_EventName`|The event's|

**Empty handlers.** An invalid handler whose body is empty is accepted, as in MS-VBA and Visual Basic 6.0; MS-VBAL has no such exception. Empty means nothing at
all: a comment, a `Dim` or a `Const` is enough for the handler to be refused. What an excluded `#If` branch holds does not count. An empty handler that is
`Public` is refused when the code of its module calls it. An accepted one that is `Private` and that nothing calls is reported as
[RDC00407](../diagnostics/rdc00407.md).

> [!NOTE]
> **Not implemented.** The types of the parameters are not compared for a control of a library other than `VB`, `MSForms` and `RDForms`, nor for the mouse and key events of a `WithEvents` variable of such a class: those that take two `Integer`s first and pass a parameter `ByVal`. Visual Basic 6.0 declares these events with other types than the type library does (a `ListView`'s `x` is a `Single`). The number of parameters is compared, and the handler gets each argument as the type it declares.

An `Enum`'s name in an `<as-type>` clause means the declared type `Long`, so an `Enum` and `Long`, or two `Enum`s, are
the same type here: a handler whose parameter is declared `Long` handles an event whose parameter is an `Enum`
([**RD-VBAL §5.2.3.4**](rd-vbal.5.2.3.module-declarations.md#5234-enum-declarations)).

## Runtime Semantics

A handler is invoked by `RaiseEvent` ([**RD-VBAL §5.4.2.20**](rd-vbal.5.4.2.20.raiseevent-statement.md)) on the object that holds the event's source in the `WithEvents` variable, with that object as its target: its `Me` is the object that owns the variable, not the source.

An event never calls a handler that does not match it. The code that raised the event goes on, and a form whose `QueryClose`, `QueryUnload` or `Unload` handler does not match is unloaded.

An error that a handler leaves unhandled ends the program with that error, whatever `On Error` statement is in effect in the code that raised the event or called what raised it (observed in Excel and in VB6). An `On Error` statement around the `RaiseEvent`, or in any caller, does not catch it: the handler needs an `On Error` statement of its own. The same holds for an event of an automation server's object, of a form or its controls, and of a font, and when the event comes during a `DoEvents`. No `Class_Terminate` runs.

A form's `Initialize` is not an event in this sense: an error it leaves unhandled is the error of the statement that made the form. The form is then not loaded, and the next reference to the form by its name makes another instance.

An event of an automation server's object runs its handlers with the arguments the server passes. What the handlers leave in a `ByRef` parameter is what the server finds in its argument when the last one returns:

|Parameter|What the server finds|
|---|---|
|A number, a `Boolean`, a `Date`, a `String`, an enumeration|The value, as the type the server passed.|
|An object|The object the parameter refers to, or `Nothing`.|
|A `Variant`|The value, with the type it has in the `Variant`.|
|A parameter that still holds what the server passed, unless it holds an array|The argument as the server passed it: nothing is written.|

A value the server cannot be given, such as a `Dictionary` of the platform's own, leaves its argument as the server passed it. The program's output tells the error (13, _Type mismatch_), and the other parameters are written.

> [!NOTE]
> **Not implemented.** A parameter that is an array (`Parts() As Long`) gives nothing back to the server. When the server's `Variant` argument holds a reference to a variable, a value a handler leaves replaces the `Variant`, and the variable is unchanged.
