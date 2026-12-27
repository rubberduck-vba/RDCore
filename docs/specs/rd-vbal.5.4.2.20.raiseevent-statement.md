# 5.4.2.20 RaiseEvent Statement

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.4.2.20** RaiseEvent Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/3795fff1-ce8a-40f7-8d2c-b1e2c1a251c4).

## Syntax

|AST node|Instruction kind|Notes|
|---|---|---|
|[KeywordStatementNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Statements.KeywordStatementNode.html) (`Token`: `RaiseEvent`)|`Simple`|No dedicated node type; see [**RD-VBAL §3.4.2** Simple Statements](rd-vbal.3.4.2.simple-statements.md). The first input is the event's name, a `SimpleNameExpressionNode` that is not evaluated; the rest are the event arguments.|

## Static Semantics

`StatementStaticSemanticsEvaluator` checks that:

- the event is one the enclosing class module declares ([**RD-VBAL §5.2.4.3**](rd-vbal.5.2.4.class-module-declarations.md)), reported as [VBC09322](../diagnostics/vbc09322.md) otherwise. A standard module declares no events, so a `RaiseEvent` written in one names none;
- the arguments are compatible with the event's parameter list, reported as [VBC09323](../diagnostics/vbc09323.md): there are as many as it requires and no more than it has, and a `ByVal` argument can be Let-coerced to a parameter that is neither a class nor `Object`.

The event name is not a variable and is never resolved as one: it is not an undefined name under `Option Explicit`. Each argument is an expression like any other, and is evaluated by the expression rules.

The grammar of the statement is `event-argument = expression`: an argument cannot be written with `ByVal`. The keyword is valid
only in the argument list of an external procedure's invocation ([**RD-VBAL §5.6.13.1**](rd-vbal.5.6.13.index-expressions.md)),
which a `RaiseEvent` never is, so it is a syntax error ([VBC00001](../diagnostics/vbc00001.md)) at the parser, and not a
compile error. The tree keeps it all the same, as a `ByValArgumentExpressionNode`.

Compatibility follows the static rules for each mapped parameter of procedure invocation
([**RD-VBAL §5.3.1.11**](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md)):

|Parameter|Takes|
|---|---|
|`ByVal`, of a type that is neither a class nor `Object`|An argument that can be Let-coerced to its type.|
|`ByVal`, a specific class or `Object`|An object of a specific class or `Object`, or a `Variant`.|
|`ByRef`, of a type that is not a class, `Object` or `Variant`|A variable of exactly its declared type.|
|`ByRef`, a specific class or `Object`|An object of a specific class or `Object`.|
|`ByRef`, `Variant`|An argument of any type.|
|An array parameter|An array of its element type, any two `Enum`s being one. An array of another is [VBC09362](../diagnostics/vbc09362.md), as in **MS-VBA**.|

An `Enum` is the declared type `Long` ([**RD-VBAL §5.2.3.4**](rd-vbal.5.2.3.module-declarations.md#5234-enum-declarations)),
so a variable of an `Enum` is of exactly the declared type of a `ByRef` parameter declared `Long` or as another `Enum`, and
a `Long` variable of one declared as an `Enum`. A `LongPtr` is the type it is an alias of
([**RD-VBAL §2.4.1**](rd-vbal.2.4.1.intrinsic-types.md#longptr)): `LongLong` in a 64-bit environment, `Long` in a 32-bit one.

> [!NOTE]
> **Interpretation.** The static text asks for an exact type match of a `ByRef` parameter without saying what the argument is.
> The runtime semantics of the same section is that an argument that is a value (a literal, an operator's result) is Let-assigned to
> a new local variable, and only one that is a variable is referred to. The exact type is therefore required of a variable:
> `RaiseEvent Bump(5)` is valid for `ByRef Count As Long`, and `RaiseEvent Bump(anInteger)` is not. A member access that names a
> field is a variable too, and is taken for a value for now: it is not checked, unless it is an array given to an array parameter.

## Runtime Semantics

`RaiseEvent` invokes the procedures that handle the event of the object whose code it is written in, which is `Me`. Which procedures those are is what the object's `WithEvents` variables' assignments have attached ([**RD-VBAL §5.4.3.9**](rd-vbal.5.4.3.9.set-statement.md)): the handlers of each variable that currently holds the object, named `VariableName_EventName` ([**RD-VBAL §5.3.1.8**](rd-vbal.5.3.1.8.event-handler-declarations.md)).

- The handlers run in the order their variables were assigned. Assigning a `WithEvents` variable again moves it to the end of that order, so that the variable assigned most recently is the last to handle an event raised afterwards.
- The arguments are evaluated once, left to right, whatever the number of handlers ([Arguments of a RaiseEvent](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md#arguments-of-a-raiseevent)), and passed positionally with the rules of procedure invocation ([**RD-VBAL §5.3.1.11**](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md)). A `ByRef` event parameter whose argument is a variable is aliased to it, so what one handler leaves in it is what the next handler starts with, and what the raiser finds in the variable afterwards. An object variable of another type than a class or `Object` parameter is not aliased: see [**RD-VBAL §5.3.1.11**](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md#an-object-variable-of-another-type).
- An event nothing handles, and a source nothing is attached to, is not an error: `RaiseEvent` does nothing.
- An object handles no event once its `Class_Terminate` has run and it is being destroyed. An event raised by the `Class_Terminate` of an object that one of its variables held is not handled by it (recorded in Excel).
- An error a handler leaves unhandled ends the program: no later handler runs, and neither does the rest of the raising procedure (observed in Excel and in VB6). An `On Error` statement around the `RaiseEvent`, or in any caller, does not catch it: the handler needs its own ([**RD-VBAL §5.3.1.8**](rd-vbal.5.3.1.8.event-handler-declarations.md#runtime-semantics)). An error in evaluating an argument is the statement's.

A `ByRef` parameter whose argument is not a variable (`RaiseEvent Bump(5)`) has no variable to leave a value in, so the raiser
cannot see what a handler did to it. The handlers can: it is given a location of its own for the duration of the statement,
so that what one handler leaves in the parameter is what the next starts with. The location is freed when the statement
ends, and the next `RaiseEvent` starts from its argument again. The location holds what a handler leaves in it as a variable does, an object or an array of
objects included, and lets go of it when it is freed.
