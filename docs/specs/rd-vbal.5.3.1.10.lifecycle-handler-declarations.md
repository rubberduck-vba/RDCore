# 5.3.1.10 Lifecycle Handler Declarations

This section corresponds to [**MS-VBAL §5.3.1.10** Lifecycle Handler Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/62bbe63e-379c-4dc0-8648-7d9050a2f396).

## The `Class` interface

Every class module implicitly implements the `Class` interface, which has two members: `Initialize` and `Terminate`. A class handles them the way it handles the member of any interface it implements, with a procedure named `InterfaceName_MemberName`: `Class_Initialize` and `Class_Terminate`.

The interface is implicit: the class has no `Implements Class` directive, and the class module symbol's `ImplementedInterfaceNames` does not have it. It is nevertheless one of the `ImplementedInterfaces` of the class module symbol, the first, and one of the class type's `SuperTypes`, like any interface the class implements. Whatever lists the interfaces of a class module, such as an editor building the dropdowns of its code pane from the module's symbol, finds `Class` there, with its members, and needs no rule of its own for it.

The rule that a class implements every member of an interface it implements ([**MS-VBAL §5.3.1.9**](rd-vbal.5.3.1.9.implemented-name-declarations.md)) holds for `Class` as for any interface, with no exception. Each member of the interface has an implementation of its own, which is empty (the `DefaultImplementation` symbol property), and a class that writes no handler implements the member with that one. A class that handles neither event is therefore in no breach, and dispatching the member to it runs nothing. Only the language gives an interface member an implementation; no source syntax does.

The one thing that sets `Class` apart is that no name refers to it: it is not declared to the scope tree and is not a workspace symbol.

A handler is never called by name. Raising an event dispatches the interface member to whatever the object's class implements it with ([**MS-VBAL §5.3.1.9**](rd-vbal.5.3.1.9.implemented-name-declarations.md)), with the object as the target. A class that does not handle an event raises nothing.

## `Initialize`

`Class_Initialize` runs once for each object created, before a reference to the object is returned by the operation that created it:

|Creation|Status|
|---|---|
|The `New` operator|Implemented|
|The first reference to a variable declared `As New`, and to a predeclared default instance|Implemented|
|The `CreateObject` function|Not applicable: it creates an object of a server or of the standard library, never of a class of the workspace|

An error the handler leaves unhandled is the error of the creating operation. The object is let go of, and its `Class_Terminate` does not run (recorded in
Excel). With `Set` and `New`, the variable keeps what it held. A variable declared `As New` and a default instance are `Nothing` again, and the next
reference creates another object, whose `Class_Initialize` runs.

## `Terminate`

`Class_Terminate` runs when an object loses its last reference, while the object is still whole. It runs at most once per object, and never for an object whose `Class_Initialize` failed. A handler that gives the object a reference again prevents its destruction; the object is destroyed, without `Terminate` running a second time, when it next loses its last one.

An error the handler leaves unhandled ends the program, as **MS-VBA** has it: it is an unhandled run-time error whatever `On Error` is in effect where the object was let go of (`On Error Resume Next`, or a handler of the code that let go of it), and whatever let go of it: a `Set`, a reassignment, a local at the end of its procedure, an `Erase`. The program stops as soon as what released the reference is over (recorded in Excel). An error the handler handles itself is no error to anything, and `Err` is clear when it returns.

An `End` in the handler ends the program there ([**RD-VBAL §5.4.2.22**](rd-vbal.5.4.2.22.end-statement.md)).

A reference is held by the variable, array element or `Variant` that stores it. It is released:

- when the holder is assigned another object or `Nothing`, or an array is erased;
- when a local variable's procedure returns, the objects held by its local arrays and Variants included;
- when an object is destroyed: its fields, and the `Static` locals of its members, let go of what they hold;
- when a `Collection` is destroyed: it lets go of its members.

A module-level variable and a `Static` variable of a procedural module live for the program: an object that only they hold is not terminated
before the session ends. An object that nothing keeps, such as one made by `New` for an argument that the callee does not store, is let go of
when its statement is over.

## Automatic instantiation

A variable declared `As New`, and the predeclared instance of a class module whose `VB_PredeclaredId` attribute is `True`, is never `Nothing` when it is referred to: the reference creates the object. This is also so after the variable is set to `Nothing`, so that `Is Nothing` of such a variable is never `True`, and a member call on it is never error 91.

See [**RD-VBAL §2.4.2** Non-intrinsic Types](rd-vbal.2.4.2.non-intrinsic-types.md).
